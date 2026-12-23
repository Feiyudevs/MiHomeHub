// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 石头（Roborock）品牌实现：云端做登录与设备清单；扫地机控制走局域网 58867，
/// 洗地机（<c>roborock.wetdryvac</c>，A01 协议）不走本地协议，只展示云端 <c>deviceStatus</c> 里的状态与电量。
/// <para>
/// 凭据全部落在 <see cref="ThirdPartyCredentialStore"/> 的 <c>roborock</c> 段：
/// token / rriot 三把密钥用于云端拉清单，<c>localKey</c> 用于本地加解密，IP 只是缓存、每次扫描刷新；
/// 登录邮箱也存在这里（整块加密），只用于下次打开设置页时回填输入框。
/// </para>
/// <para>
/// 与格力 / 美的不同，石头设备靠云端清单才「知道有哪些设备」：没登录时列表为空，
/// 登录后离线也能继续本地控制（localKey 不依赖网络）。设备 IP 用 UDP 58866 的被动广播补齐，
/// 因为云端 v3 清单不带局域网地址。
/// </para>
/// </summary>
internal sealed class RoborockProvider : IThirdPartyProvider, IThirdPartyAiPanelSource, IDisposable
{
    public const string Prefix = "roborock:";
    private const string Brand = "roborock";

    /// <summary>状态回读最短间隔：扫地机常驻在线，15 秒一拍既不丢事件也不压固件。</summary>
    private const int MinReadIntervalMs = 15_000;

    /// <summary>缺状态快照时云端自愈同步的最小间隔：5 分钟内不重复打石头云。</summary>
    private const int SyncRetryMs = 5 * 60_000;

    /// <summary>登录态检查间隔：token 到期时主动打一拍云接口确认，把「过期了要重新授权」摆到界面上。</summary>
    private const int AuthCheckIntervalMs = 10 * 60_000;

    private long _lastSyncAt = -SyncRetryMs;
    private long _lastAuthCheckAt = -AuthCheckIntervalMs;
    private int _authExpired;
    private volatile string _authMessage = "";

    /// <summary>石头云端登录态是否已过期（token 失效 / 未授权）：界面据此提示重新授权。</summary>
    public bool AuthExpired => Volatile.Read(ref _authExpired) == 1;

    public string AuthMessage => _authMessage;

    /// <summary>登录态变化（过期 / 重新登录恢复）：在后台线程触发，订阅方自己切回 UI 线程。</summary>
    public event Action? AuthStateChanged;

    private void SetAuthState(bool expired, string message)
    {
        var wasExpired = AuthExpired;
        var wasMessage = _authMessage;
        Volatile.Write(ref _authExpired, expired ? 1 : 0);
        _authMessage = message;
        if (wasExpired != expired || wasMessage != message) AuthStateChanged?.Invoke();
    }

    /// <summary>设备从没设过勿扰时段时用的默认窗口（22:00–08:00）：官方 App 的默认值。</summary>
    private const int DefaultDndStartHour = 22;
    private const int DefaultDndEndHour = 8;

    private sealed class Entry
    {
        public required RoborockCloudDevice Info { get; set; }
        public string Ip { get; set; } = "";
        public RoborockLocalClient? Client { get; set; }
        public DeviceSnapshot? Snapshot { get; set; }
        public long LastReadAt { get; set; }
        public int Failures { get; set; }

        /// <summary>最近一次本地读取失败的原因：离线时给设置页清单当备注，不再只丢一句「设备离线」。</summary>
        public string LastError { get; set; } = "";
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>能力表（耗材 / 勿扰 / 固件能力位）：读一次缓存十分钟，不跟着每秒状态轮询。</summary>
        public VacuumCapability? Capability { get; set; }

        /// <summary>能力表上次读取时刻（<see cref="Environment.TickCount64"/>）。</summary>
        public long CapabilityAt { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceSpec> _aiSpecs = new(StringComparer.OrdinalIgnoreCase);

    // 详情里手动点「AI 优化」才生成，不在扫描时批量请求模型
    public bool WantsAiPanel(ThirdPartyDevice device) => false;

    public string? AiPanelUnavailableReason(ThirdPartyDevice device)
    {
        var duid = device.Id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? device.Id[Prefix.Length..] : device.Id;
        if (!_entries.TryGetValue(duid, out var entry)) return "还没读取到这台设备的协议字段，稍后再试";
        if (IsWetDryVac(entry)) return "石头洗地机暂未接入可优化的协议字段";
        if (!RoborockCategories.IsSupported(entry.Info.Category, entry.Info.Model))
            return "这个石头品类暂未接入可优化的协议字段";
        if (entry.Capability == null && entry.Snapshot?.Vacuum == null)
            return "还没读取到这台扫地机的状态，稍后再试";
        return null;
    }

    public ThirdPartyProtocolSheet? BuildAiSheet(ThirdPartyDevice device)
    {
        var duid = device.Id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? device.Id[Prefix.Length..] : device.Id;
        if (!_entries.TryGetValue(duid, out var entry)) return null;
        var capability = entry.Capability ?? entry.Snapshot?.Vacuum;
        if (capability == null) return null;
        return ThirdPartyStandardAiPanels.Vacuum(
            device, ThirdPartyProjection.BrandLabel("roborock"), capability, entry.Snapshot);
    }

    public DeviceSpec? ApplyAiPanel(ThirdPartyDevice device, ThirdPartyAiPanelPlan plan)
    {
        var sheet = BuildAiSheet(device);
        if (sheet == null) return null;
        var spec = ThirdPartyAiSpecBuilder.Build(sheet, plan);
        if (spec == null) return null;
        _aiSpecs[device.Id] = spec;
        return spec;
    }

    public DeviceSpec? AiSpecFor(string deviceId) =>
        _aiSpecs.TryGetValue(deviceId, out var spec) ? spec : null;

    public bool HasAiPanel(ThirdPartyDevice device) => _aiSpecs.ContainsKey(device.Id);

    public void ResetAiPanels() => _aiSpecs.Clear();
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    /// <summary>连接失败后后台重新找 IP 的窗口：官方实现按 8 秒听完一轮广播，3 秒窗口容易漏。</summary>
    private static readonly TimeSpan RediscoverWindow = TimeSpan.FromSeconds(8);

    /// <summary>后台重发现最短间隔：设备真的离线时别每拍都开 8 秒 UDP 监听。</summary>
    private const long RediscoverMinIntervalMs = 30_000;

    private long _lastRediscoveryAt = -RediscoverMinIntervalMs;
    private int _rediscoveryRunning;
    private volatile bool _disposed;

    public RoborockProvider()
    {
        LoadStoredDevices();
    }

    public string DidPrefix => Prefix;

    public IReadOnlyList<ThirdPartyDevice> Devices =>
        _entries.Values
            .OrderBy(e => e.Info.Name, StringComparer.Ordinal)
            .Select(e =>
            {
                // 扫地机 / 洗地机已接协议；洗衣机 / 割草机等云端认得出品类但协议未接入，只识别品类
                var semantic = RoborockCategories.Semantic(e.Info.Category, e.Info.Model);
                var wetDry = semantic == RoborockCategories.FloorWasher;
                var vacuum = semantic == "vacuum";
                var supported = vacuum || wetDry;
                return new ThirdPartyDevice
                {
                    Brand = Brand,
                    Id = e.Info.Duid,
                    Name = BrandName(e.Info.Name, RoborockCategories.DisplayNameOf(semantic)),
                    Model = ModelName(e.Info.Model, semantic),
                    // 洗地机（A01）是另一套协议：单独归到 mopping-machine，绝不套扫地机的本地 58867 与面板
                    Category = semantic,
                    TypeName = RoborockCategories.TypeNameOf(semantic),
                    Ip = vacuum ? e.Ip : "",
                    Port = vacuum ? RoborockProtocol.Port : 0,
                    Firmware = string.IsNullOrWhiteSpace(e.Info.Pv)
                        ? (vacuum ? "本地协议" : wetDry ? "A01" : "云端")
                        : e.Info.Pv,
                    Cipher = wetDry
                        ? "A01 云端"
                        : !supported
                            ? "云端"
                            : e.Info.Pv == RoborockProtocol.VersionL01 ? "L01(AES-256-GCM)" : "1.0(AES-128-ECB)",
                    Controllable = true,
                    Note = !supported
                        ? "仅识别品类"
                        : wetDry || e.Ip.Length > 0
                            ? (e.Failures >= 2 && e.LastError.Length > 0 ? $"本地连接失败：{e.LastError}" : "")
                            : "等局域网发现 IP",
                };
            })
            .ToList();

    /// <summary>登录用的邮箱（只回显，不含 token）。</summary>
    public static string Account
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load(Brand);
            return map.TryGetValue("email", out var account) ? account : "";
        }
    }

    /// <summary>手工填的 IP（广播被路由器挡住时的兜底），和格力 / 美的共用设置页的「手工 IP」输入框。</summary>
    public static IReadOnlyList<string> ManualHosts()
    {
        var map = ThirdPartyCredentialStore.Load(Brand);
        if (!map.TryGetValue("hosts", out var raw) || string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static void SetManualHosts(IEnumerable<string> hosts)
    {
        var map = ThirdPartyCredentialStore.Load(Brand);
        map["hosts"] = string.Join(",", hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()));
        ThirdPartyCredentialStore.Save(Brand, map);
    }

    /// <summary>发邮箱验证码：区域由云端客户端自己挑，这里只负责转发。</summary>
    public static Task SendEmailCodeAsync(string email, CancellationToken ct) =>
        RoborockCloudClient.SendEmailCodeAsync(email, ct);

    /// <summary>邮箱验证码登录 → 拉家庭与设备清单 → 全部落盘；返回设备数。</summary>
    public async Task<int> LoginWithCodeAsync(string account, string code, CancellationToken ct)
    {
        var region = await RoborockCloudClient.GetRegionAsync(account, ct);
        var user = await RoborockCloudClient.LoginWithCodeAsync(region, account, code, ct);
        return await CompleteLoginAsync(account, user, ct);
    }

    /// <summary>登录成功后的收尾：家庭 id、设备清单、凭据落盘、内存设备表刷新。</summary>
    private async Task<int> CompleteLoginAsync(
        string account, RoborockUserData user, CancellationToken ct)
    {
        var baseUrl = user.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl))
            baseUrl = (await RoborockCloudClient.GetRegionAsync(account, ct)).BaseUrl;
        var homeId = await RoborockCloudClient.GetHomeIdAsync(baseUrl, user.Token, account, ct);
        var devices = await RoborockCloudClient.GetDevicesAsync(user, homeId, ct);

        var map = ThirdPartyCredentialStore.Load(Brand);
        // 键名沿用 email：老版本存过这个键，改成 account 会让已登录用户丢账号回显
        map["email"] = account;
        map.Remove("password");   // 老版本存过密码，现在只走邮箱验证码登录，顺手清掉
        map["token"] = user.Token;
        map["u"] = user.U;
        map["s"] = user.S;
        map["h"] = user.H;
        map["a"] = user.A;
        map["home_id"] = homeId.ToString();
        map["base"] = baseUrl;
        SaveDevices(map, devices);
        ThirdPartyCredentialStore.Save(Brand, map);

        ReplaceEntries(devices);
        // 重新登录成功：登录态恢复，撤掉过期提示
        SetAuthState(false, "");
        return devices.Count;
    }

    /// <summary>
    /// 用已保存的 token 重新拉一次设备清单（不需要再登录、不消耗验证码配额）。
    /// 登录时清单解析出错、或账号里新增了设备，都靠它自愈。
    /// </summary>
    public async Task<int> SyncDevicesAsync(CancellationToken ct)
    {
        var map = ThirdPartyCredentialStore.Load(Brand);
        if (!map.TryGetValue("token", out var token) || token.Length == 0) return 0;
        if (!int.TryParse(map.GetValueOrDefault("home_id"), out var homeId) || homeId <= 0) return 0;

        var baseUrl = map.TryGetValue("base", out var savedBase) && savedBase.Length > 0
            ? savedBase
            : "https://cniot.roborock.com";
        var user = new RoborockUserData
        {
            Token = token,
            U = map.GetValueOrDefault("u", ""),
            S = map.GetValueOrDefault("s", ""),
            H = map.GetValueOrDefault("h", ""),
            A = map.GetValueOrDefault("a", ""),
            BaseUrl = baseUrl,
        };
        if (!user.IsComplete) return 0;

        List<RoborockCloudDevice> devices;
        try
        {
            devices = await RoborockCloudClient.GetDevicesAsync(user, homeId, ct);
        }
        catch (RoborockCloudException ex) when (ex.IsAuthExpired)
        {
            SetAuthState(true, "石头登录已过期，重新登录后恢复");
            throw;
        }
        SaveDevices(map, devices);
        ThirdPartyCredentialStore.Save(Brand, map);
        ReplaceEntries(devices);
        SetAuthState(false, "");
        return devices.Count;
    }

    /// <summary>
    /// 轻量检查石头云端登录态（不重建设备表）：token 过期时把过期标记立起来，界面提示重新授权。
    /// 网络抖动等非鉴权失败不算过期，保留现状。
    /// </summary>
    public async Task CheckAuthAsync(CancellationToken ct, bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now - _lastAuthCheckAt < AuthCheckIntervalMs) return;
        _lastAuthCheckAt = now;

        var map = ThirdPartyCredentialStore.Load(Brand);
        if (!map.TryGetValue("token", out var token) || token.Length == 0)
        {
            SetAuthState(false, "");
            return;
        }
        if (!int.TryParse(map.GetValueOrDefault("home_id"), out var homeId) || homeId <= 0) return;

        var user = new RoborockUserData
        {
            Token = token,
            U = map.GetValueOrDefault("u", ""),
            S = map.GetValueOrDefault("s", ""),
            H = map.GetValueOrDefault("h", ""),
            A = map.GetValueOrDefault("a", ""),
            BaseUrl = map.TryGetValue("base", out var savedBase) && savedBase.Length > 0
                ? savedBase
                : "https://cniot.roborock.com",
        };
        if (!user.IsComplete) return;

        try
        {
            await RoborockCloudClient.GetDevicesAsync(user, homeId, ct);
            SetAuthState(false, "");
        }
        catch (RoborockCloudException ex) when (ex.IsAuthExpired)
        {
            SetAuthState(true, "石头登录已过期，重新登录后恢复");
        }
        catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
        {
            // 网络不通 / 云暂时不可达不算登录失效，保留下一次再查
        }
    }

    /// <summary>扫描局域网补齐 / 刷新 IP；云清单里的设备才会被更新。</summary>
    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            var now = Environment.TickCount64;
            // 登录态巡检：token 到期时主动确认一次，界面才能提示「重新授权」而不是静默残缺
            await CheckAuthAsync(ct);
            // 有 token 但本地设备为空（上次同步失败），或设备还没落过云端状态快照（老版本缓存 / 账号里新加了设备）：
            // 静默同步一次，不用重新登录
            var missingStatus = _entries.Values.Any(e => e.Info.Status == null);
            if (_entries.IsEmpty || (missingStatus && now - _lastSyncAt >= SyncRetryMs))
            {
                _lastSyncAt = now;
                try
                {
                    await SyncDevicesAsync(ct);
                }
                catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
                {
                    // token 过期时 SyncDevicesAsync 已立起过期标记；网络不通等其它失败保留现状
                }
                if (_entries.IsEmpty) LoadStoredDevices();
            }
            if (_entries.IsEmpty) return 0;
            // 账号里只有洗地机 / 洗衣机 / 割草机时不必等 UDP 广播：只有扫地机走局域网 58867
            if (!_entries.Values.Any(e => RoborockCategories.Semantic(e.Info.Category, e.Info.Model) == "vacuum")) return 0;

            var found = await ListenAsync(TimeSpan.FromSeconds(3), ct);
            if (found.Count > 0) await ApplyFoundIpsAsync(found, ct);
            // 广播没听到 / 设备换了 IP 时，手工 IP 直接握手确认（设置页「手工 IP」对扫地机同样生效）
            await ProbeManualHostsAsync(ManualHosts(), ct);
            return _entries.Values.Count(e => e.Ip.Length > 0);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>把 UDP 广播听到的 duid → IP 写回设备表和凭据库；换地址时顺手断开旧客户端。</summary>
    private async Task<bool> ApplyFoundIpsAsync(Dictionary<string, string> found, CancellationToken ct)
    {
        var map = ThirdPartyCredentialStore.Load(Brand);
        var changed = false;
        foreach (var (duid, ip) in found)
        {
            if (!_entries.TryGetValue(duid, out var entry)) continue;   // 不在账号里的设备不接
            // 洗地机 / 洗衣机 / 割草机不发局域网广播，也不该记 IP
            if (RoborockCategories.Semantic(entry.Info.Category, entry.Info.Model) != "vacuum") continue;
            if (await ApplyIpAsync(entry, ip, ct))
            {
                map[$"ip:{duid}"] = ip;
                changed = true;
            }
        }
        if (changed) ThirdPartyCredentialStore.Save(Brand, map);
        return changed;
    }

    /// <summary>换掉一台设备的局域网地址：旧连接必须丢掉，失败计数清零让下一拍立刻用新地址重连。</summary>
    private static async Task<bool> ApplyIpAsync(Entry entry, string ip, CancellationToken ct)
    {
        if (string.Equals(entry.Ip, ip, StringComparison.Ordinal)) return false;
        await entry.Gate.WaitAsync(ct);
        try
        {
            if (string.Equals(entry.Ip, ip, StringComparison.Ordinal)) return false;
            entry.Ip = ip;
            entry.Client?.Dispose();
            entry.Client = null;
            entry.LastReadAt = 0;
            entry.Failures = 0;
            entry.LastError = "";
            return true;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 手工 IP 兜底：只处理还没拿到 IP 或最近连接失败的扫地机，逐个地址用设备自己的 localKey 握手 + get_status 确认，
    /// 确认是这台设备才改地址（别的石头设备也会应答握手，但用错密钥解不开回包）。
    /// </summary>
    private async Task ProbeManualHostsAsync(IReadOnlyList<string> hosts, CancellationToken ct)
    {
        if (hosts.Count == 0) return;
        foreach (var entry in _entries.Values)
        {
            if (RoborockCategories.Semantic(entry.Info.Category, entry.Info.Model) != "vacuum") continue;
            if (entry.Ip.Length > 0 && entry.Failures == 0) continue;

            foreach (var host in hosts)
            {
                if (!IPAddress.TryParse(host, out _)) continue;
                if (string.Equals(host, entry.Ip, StringComparison.Ordinal)) continue;
                if (!await ConfirmHostAsync(entry, host, ct)) continue;

                if (await ApplyIpAsync(entry, host, ct))
                {
                    var map = ThirdPartyCredentialStore.Load(Brand);
                    map[$"ip:{entry.Info.Duid}"] = host;
                    ThirdPartyCredentialStore.Save(Brand, map);
                }
                break;
            }
        }
    }

    private static async Task<bool> ConfirmHostAsync(Entry entry, string host, CancellationToken ct)
    {
        await entry.Gate.WaitAsync(ct);
        try
        {
            using var probe = new RoborockLocalClient(host, entry.Info.LocalKey, entry.Info.Pv);
            await probe.GetStatusAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or System.IO.IOException
                                       or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 连接失败 / 没发现 IP 时在后台补一轮局域网发现，不阻塞轮询；同一时间只跑一轮，30 秒内不重复。
    /// </summary>
    private void RequestRediscovery()
    {
        if (_disposed) return;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastRediscoveryAt) < RediscoverMinIntervalMs) return;
        if (Interlocked.CompareExchange(ref _rediscoveryRunning, 1, 0) != 0) return;
        Volatile.Write(ref _lastRediscoveryAt, now);
        _ = Task.Run(async () =>
        {
            try
            {
                await RediscoverAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                /* 后台重发现失败不影响轮询：下一拍连接失败还会再补一次 */
            }
            finally
            {
                Interlocked.Exchange(ref _rediscoveryRunning, 0);
            }
        });
    }

    private async Task RediscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            if (!_entries.Values.Any(NeedsRediscovery)) return;
            var found = await ListenAsync(RediscoverWindow, ct);
            if (found.Count > 0) await ApplyFoundIpsAsync(found, ct);
            await ProbeManualHostsAsync(ManualHosts(), ct);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private static bool NeedsRediscovery(Entry entry) =>
        RoborockCategories.Semantic(entry.Info.Category, entry.Info.Model) == "vacuum"
        && (entry.Ip.Length == 0 || entry.Failures > 0);

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry)) return null;
        // 只识别品类的设备（洗衣机 / 割草机等）：不连本地也不问云端，直接给在线空快照
        if (!RoborockCategories.IsSupported(entry.Info.Category, entry.Info.Model))
            return new DeviceSnapshot { Online = true };

        await entry.Gate.WaitAsync(ct);
        try
        {
            var now = Environment.TickCount64;
            if (entry.Snapshot != null && now - entry.LastReadAt < MinReadIntervalMs) return entry.Snapshot;

            if (IsWetDryVac(entry))
            {
                // 洗地机（A01）不走本地 58867：云端 deviceStatus 里的 DP 表就是全部可读状态
                var dyad = RoborockDyadStatus.FromCloudStatus(entry.Info.Status, entry.Info.Online);
                entry.Snapshot = dyad;
                entry.LastReadAt = now;
                return dyad;
            }

            if (entry.Ip.Length == 0)
            {
                RequestRediscovery();
                // 没有局域网 IP 时先用云端清单里的 deviceStatus 撑起卡片（电量 / 状态），
                // 动作类命令仍然要求局域网，调用方会拿到明确报错
                if (entry.Info.Status != null) return RoborockStatus.FromCloudStatus(entry.Info.Status);
                throw new RoborockLocalException("还没发现这台扫地机的局域网 IP（确认与电脑同网段）");
            }

            entry.Client ??= new RoborockLocalClient(entry.Ip, entry.Info.LocalKey, entry.Info.Pv);
            try
            {
                var result = await entry.Client.GetStatusAsync(ct);
                var snapshot = RoborockStatus.FromGetStatus(result);
                await AttachCapabilityAsync(entry, snapshot, ct);
                entry.Snapshot = snapshot;
                entry.LastReadAt = now;
                entry.Failures = 0;
                entry.LastError = "";
                return snapshot;
            }
            catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or System.IO.IOException
                                           or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                entry.Client.Dispose();
                entry.Client = null;
                entry.Failures++;
                entry.LastError = ex.Message;
                // 失败也按最小读取间隔节流：偶发丢包保留上一份快照，连续两次才判离线
                entry.LastReadAt = now;
                // 连接失败最常见的原因是设备 IP 变了（DHCP 重新分配）：不等 5 分钟的例行扫描，
                // 后台马上再听一轮 UDP 广播 / 用手工 IP 确认，换到新地址后下一拍就能接上
                RequestRediscovery();
                if (entry.Failures < 2)
                {
                    if (entry.Snapshot != null) return entry.Snapshot;
                    entry.Snapshot = new DeviceSnapshot { Online = true };
                    return entry.Snapshot;
                }
                // 离线快照写清原因并清掉旧状态：否则界面会同时挂着「离线」和上一次的「充电中 / 100%」。
                // 判离线后按最小读取间隔再重连，别每一拍都去撞一台连不上的设备
                var offline = new DeviceSnapshot { Online = false, Running = false, Status = "设备离线" };
                entry.Snapshot = offline;
                return offline;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 切换清洁模式：官方那三档其实对应「吸力 + 水量」的不同组合，
    /// 只补和目标不一致的那一条，已经对上的不重复下发（少一条可能被拒的命令）。
    /// 能力表里没有的那一项直接跳过，不给老机型发它不认识的档位。
    /// </summary>
    private static async Task ApplyCleanModeAsync(Entry entry, int mode, CancellationToken ct)
    {
        var client = entry.Client!;
        var fan = entry.Snapshot?.FanLevel ?? VacuumCleanModes.FanStandard;
        var water = entry.Snapshot?.WaterLevel ?? VacuumCleanModes.WaterMedium;
        var canFan = entry.Capability?.HasFan ?? true;
        var canWater = entry.Capability?.HasWater ?? true;

        switch (mode)
        {
            case VacuumCleanModes.Sweep:
                if (canFan && fan == VacuumCleanModes.FanMopOnly)
                {
                    await client.SetFanPowerAsync(VacuumCleanModes.FanStandard, ct);
                    fan = VacuumCleanModes.FanStandard;
                }
                if (canWater && water != VacuumCleanModes.WaterOff)
                {
                    await client.SetWaterBoxModeAsync(VacuumCleanModes.WaterOff, ct);
                    water = VacuumCleanModes.WaterOff;
                }
                break;
            case VacuumCleanModes.Mop:
                // 拖地＝关吸尘：设备用吸力 105 表达「只拖不吸」
                if (canFan && fan != VacuumCleanModes.FanMopOnly)
                {
                    await client.SetFanPowerAsync(VacuumCleanModes.FanMopOnly, ct);
                    fan = VacuumCleanModes.FanMopOnly;
                }
                if (canWater && water == VacuumCleanModes.WaterOff)
                {
                    await client.SetWaterBoxModeAsync(VacuumCleanModes.WaterMedium, ct);
                    water = VacuumCleanModes.WaterMedium;
                }
                break;
            default:
                // 边扫边拖：两条都被关掉过的话恢复成默认档
                if (canFan && fan == VacuumCleanModes.FanMopOnly)
                {
                    await client.SetFanPowerAsync(VacuumCleanModes.FanStandard, ct);
                    fan = VacuumCleanModes.FanStandard;
                }
                if (canWater && water == VacuumCleanModes.WaterOff)
                {
                    await client.SetWaterBoxModeAsync(VacuumCleanModes.WaterMedium, ct);
                    water = VacuumCleanModes.WaterMedium;
                }
                break;
        }

        ApplyLevelOptimistic(entry, fan, water);
    }

    /// <summary>
    /// 把能力表挂到快照上：吸力 / 水量 / 拖布从状态回包里就能认出来，
    /// 勿扰、耗材与固件能力位要额外几条命令，读一次缓存十分钟。
    /// 状态里能认出的项每拍都覆盖——换了模式、拔了水箱这类变化不必等缓存过期。
    /// </summary>
    private static async Task AttachCapabilityAsync(Entry entry, DeviceSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Vacuum is not { } detected) return;

        var capability = entry.Capability ?? detected;
        capability.HasFan = detected.HasFan;
        capability.HasWater = detected.HasWater;
        capability.HasMop = detected.HasMop;
        capability.HasDock = detected.HasDock;
        capability.HasDry = detected.HasDry;

        var now = Environment.TickCount64;
        if (entry.Capability == null || now - entry.CapabilityAt >= RoborockCapabilityReader.RefreshIntervalMs)
        {
            await RoborockCapabilityReader.FillAsync(entry.Client!, capability, ct);
            entry.Capability = capability;
            entry.CapabilityAt = now;
        }
        RoborockStatus.Describe(capability);
        snapshot.Vacuum = capability;
    }

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
            throw new RoborockLocalException($"未知的石头设备：{deviceId}");
        if (!RoborockCategories.IsSupported(entry.Info.Category, entry.Info.Model))
            throw new NotSupportedException(
                $"{RoborockCategories.TypeNameOf(RoborockCategories.Semantic(entry.Info.Category, entry.Info.Model))}暂不支持远程控制，当前仅识别设备类型");
        if (IsWetDryVac(entry))
            throw new NotSupportedException("石头洗地机暂不支持远程控制，当前只展示状态与电量");
        if (entry.Ip.Length == 0)
            throw new RoborockLocalException("还没发现这台扫地机的局域网 IP（确认与电脑同网段）");

        await entry.Gate.WaitAsync(ct);
        try
        {
            entry.Client ??= new RoborockLocalClient(entry.Ip, entry.Info.LocalKey, entry.Info.Pv);
            try
            {
                switch (command.Kind)
                {
                    case ThirdPartyCommandKind.Start when command.Value >= 0.5:
                        await entry.Client.StartAsync(ct);
                        ApplyOptimistic(entry, true, "清扫中");
                        break;
                    case ThirdPartyCommandKind.Start:
                    case ThirdPartyCommandKind.Pause:
                        await entry.Client.PauseAsync(ct);
                        ApplyOptimistic(entry, false, "已暂停");
                        break;
                    case ThirdPartyCommandKind.Charge:
                        await entry.Client.ChargeAsync(ct);
                        ApplyOptimistic(entry, false, "回充中");
                        break;
                    case ThirdPartyCommandKind.FindMe:
                        await entry.Client.FindMeAsync(ct);
                        break;
                    case ThirdPartyCommandKind.VacuumFan:
                        await entry.Client.SetFanPowerAsync((int)command.Value, ct);
                        ApplyLevelOptimistic(entry, fan: (int)command.Value);
                        break;
                    case ThirdPartyCommandKind.VacuumWater:
                        await entry.Client.SetWaterBoxModeAsync((int)command.Value, ct);
                        ApplyLevelOptimistic(entry, water: (int)command.Value);
                        break;
                    case ThirdPartyCommandKind.VacuumMop:
                        await entry.Client.SetMopModeAsync((int)command.Value, ct);
                        ApplyLevelOptimistic(entry, mop: (int)command.Value);
                        break;
                    case ThirdPartyCommandKind.VacuumDnd when command.Value >= 0.5:
                        await entry.Client.SetDndTimerAsync(
                            entry.Capability?.DndStartHour ?? DefaultDndStartHour,
                            entry.Capability?.DndStartMinute ?? 0,
                            entry.Capability?.DndEndHour ?? DefaultDndEndHour,
                            entry.Capability?.DndEndMinute ?? 0, ct);
                        ApplyDndOptimistic(entry, true);
                        break;
                    case ThirdPartyCommandKind.VacuumDnd:
                        await entry.Client.CloseDndTimerAsync(ct);
                        ApplyDndOptimistic(entry, false);
                        break;
                    case ThirdPartyCommandKind.VacuumCleanMode:
                        await ApplyCleanModeAsync(entry, (int)command.Value, ct);
                        break;
                    default:
                        throw new RoborockLocalException($"扫地机不支持的命令：{command.Kind}");
                }
                entry.Failures = 0;
                entry.LastError = "";
                entry.LastReadAt = 0;   // 下发后立刻回读，界面不用等满一个节拍
            }
            catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or System.IO.IOException
                                           or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                entry.Client.Dispose();
                entry.Client = null;
                entry.Failures++;
                entry.LastError = ex.Message;
                RequestRediscovery();
                throw;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>下发成功后先按本地意图更新快照，下一拍轮询会以设备真实状态覆盖。</summary>
    private static void ApplyOptimistic(Entry entry, bool running, string status)
    {
        var current = entry.Snapshot;
        entry.Snapshot = current == null
            ? new DeviceSnapshot
            {
                Online = true,
                Running = running,
                Status = status,
                Raw = new Dictionary<string, object?>(StringComparer.Ordinal),
            }
            : CopyWith(current, running, status, current.FanLevel, current.WaterLevel, current.MopMode);
        entry.LastReadAt = Environment.TickCount64;
    }

    /// <summary>
    /// 档位下发成功后先按本地选择更新快照，界面不用等一拍才跳。
    /// 只改被点的那一项，电量 / 状态 / 能力表整份带走，不能让别的项闪没。
    /// </summary>
    private static void ApplyLevelOptimistic(Entry entry, int? fan = null, int? water = null, int? mop = null)
    {
        var current = entry.Snapshot;
        if (current == null) return;
        entry.Snapshot = CopyWith(current, current.Running, current.Status,
            fan ?? current.FanLevel, water ?? current.WaterLevel, mop ?? current.MopMode);
        entry.LastReadAt = Environment.TickCount64;
    }

    /// <summary>勿扰开关的本地意图：能力表跟着改，下一拍再以设备回包校正。</summary>
    private static void ApplyDndOptimistic(Entry entry, bool enabled)
    {
        if (entry.Capability is { } capability) capability.DndEnabled = enabled;
        // 勿扰状态只在能力表里，作废缓存让下一拍重读，避免显示与设备不一致
        entry.CapabilityAt = 0;
        entry.LastReadAt = Environment.TickCount64;
    }

    /// <summary>快照是只读记录：改一两个字段时整份复制，避免为了一个档位丢掉能力表。</summary>
    private static DeviceSnapshot CopyWith(DeviceSnapshot source, bool? running, string? status,
        int? fan, int? water, int? mop) => new()
    {
        Online = source.Online,
        Running = running,
        Status = status,
        BatteryPercent = source.BatteryPercent,
        FanLevel = fan,
        WaterLevel = water,
        MopMode = mop,
        Vacuum = source.Vacuum,
        Raw = source.Raw,
    };

    private bool TryGetEntry(string deviceId, out Entry entry)
    {
        entry = null!;
        var duid = deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceId[Prefix.Length..]
            : deviceId;
        return duid.Length > 0 && _entries.TryGetValue(duid, out entry);
    }

    /// <summary>把凭据库里的设备清单装进内存（重启后不用先登录）。</summary>
    private void LoadStoredDevices()
    {
        var map = ThirdPartyCredentialStore.Load(Brand);
        if (!map.TryGetValue("devices", out var raw) || string.IsNullOrWhiteSpace(raw)) return;

        foreach (var duid in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!map.TryGetValue($"key:{duid}", out var localKey) || localKey.Length == 0) continue;
            var model = map.TryGetValue($"model:{duid}", out var savedModel) ? savedModel : "";
            // 老版本只存过型号：按 roborock.wetdryvac. 前缀反推品类，已登录用户的洗地机不用重新登录
            var category = RoborockCategories.Normalize(
                map.TryGetValue($"cat:{duid}", out var savedCat) ? savedCat : "", model);
            _entries[duid] = new Entry
            {
                Info = new RoborockCloudDevice(
                    duid,
                    map.TryGetValue($"name:{duid}", out var name) ? name : "",
                    localKey,
                    model,
                    map.TryGetValue($"pv:{duid}", out var pv) ? pv : "",
                    true,
                    ParseStatus(map.TryGetValue($"status:{duid}", out var statusJson) ? statusJson : ""),
                    category),
                Ip = map.TryGetValue($"ip:{duid}", out var savedIp) ? savedIp : "",
            };
        }
    }

    /// <summary>状态快照是整份 JSON 落盘的；损坏 / 空串按「没有状态」处理，不影响设备出现。</summary>
    private static JsonObject? ParseStatus(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsWetDryVac(Entry entry) =>
        RoborockCategories.IsWetDryVac(entry.Info.Category, entry.Info.Model);

    private void ReplaceEntries(IReadOnlyList<RoborockCloudDevice> devices)
    {
        foreach (var entry in _entries.Values)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            entry.Gate.Dispose();
        }
        _entries.Clear();

        var map = ThirdPartyCredentialStore.Load(Brand);
        foreach (var device in devices)
        {
            var ip = map.TryGetValue($"ip:{device.Duid}", out var savedIp) ? savedIp : "";
            _entries[device.Duid] = new Entry { Info = device, Ip = ip };
        }
    }

    /// <summary>设备清单落盘：只覆盖账号字段，保留 IP 缓存。</summary>
    private static void SaveDevices(Dictionary<string, string> map, IReadOnlyList<RoborockCloudDevice> devices)
    {
        map["devices"] = string.Join(",", devices.Select(d => d.Duid));
        foreach (var device in devices)
        {
            map[$"key:{device.Duid}"] = device.LocalKey;
            map[$"name:{device.Duid}"] = device.Name;
            map[$"model:{device.Duid}"] = device.Model;
            map[$"pv:{device.Duid}"] = device.Pv;
            map[$"cat:{device.Duid}"] = device.Category;
            map[$"status:{device.Duid}"] = device.Status?.ToJsonString() ?? "";
        }
        // 账号里已经不存在的设备：把它的键一起清掉，别留在凭据文件里
        var keep = devices.Select(d => d.Duid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in map.Keys.ToList())
        {
            var colon = key.IndexOf(':');
            if (colon <= 0) continue;
            var duid = key[(colon + 1)..];
            if (key.StartsWith("key:", StringComparison.Ordinal) || key.StartsWith("name:", StringComparison.Ordinal)
                || key.StartsWith("model:", StringComparison.Ordinal) || key.StartsWith("pv:", StringComparison.Ordinal)
                || key.StartsWith("ip:", StringComparison.Ordinal) || key.StartsWith("cat:", StringComparison.Ordinal)
                || key.StartsWith("status:", StringComparison.Ordinal))
            {
                if (!keep.Contains(duid)) map.Remove(key);
            }
        }
    }

    /// <summary>被动监听 UDP 58866 的广播，拿到 duid → IP（设备自己会定期广播）。</summary>
    public static Task<Dictionary<string, string>> DiscoverIpsAsync(TimeSpan window, CancellationToken ct) =>
        ListenAsync(window, ct);

    private static async Task<Dictionary<string, string>> ListenAsync(TimeSpan window, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, RoborockProtocol.BroadcastPort));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(window);
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // 网卡切换 / 端口不可达：继续收下一包
                    continue;
                }

                var plain = RoborockProtocol.TryDecryptBroadcast(result.Buffer);
                if (plain == null || plain.Length == 0) continue;
                try
                {
                    var json = JsonNode.Parse(Encoding.UTF8.GetString(plain)) as JsonObject;
                    var duid = Str(json, "duid");
                    var ip = Str(json, "ip");
                    if (duid.Length > 0 && IPAddress.TryParse(ip, out _)) found[duid] = ip;
                }
                catch (JsonException)
                {
                    // 广播里偶尔混进别的应用的 UDP 包，解不开就丢
                }
            }
        }
        catch (SocketException)
        {
            // 58866 被别的实例占着：跳过这一轮，IP 继续用上次存下的
        }
        return found;
    }

    private static string Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>
    /// 石头云端下发的设备名往往只有型号（如「P20 Pro」），卡片 / 抽屉标题里补上品牌前缀，
    /// 和「美的空调」保持同一种写法；用户自己起过带品牌的名字就不重复叠加。
    /// </summary>
    internal static string BrandName(string? name, bool wetDry = false) =>
        BrandName(name, wetDry ? "石头洗地机" : "石头扫地机");

    private static string BrandName(string? name, string fallback)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return fallback;
        if (trimmed.StartsWith("石头", StringComparison.Ordinal)
            || trimmed.StartsWith("roborock", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return $"石头 {trimmed}";
    }

    private static string ModelName(string model, string semantic = "vacuum")
    {
        if (string.IsNullOrWhiteSpace(model)) return RoborockCategories.TypeNameOf(semantic);
        var name = model.Trim();
        return name.StartsWith("roborock.", StringComparison.OrdinalIgnoreCase) ? name["roborock.".Length..] : name;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var entry in _entries.Values)
        {
            entry.Client?.Dispose();
            entry.Gate.Dispose();
        }
        _scanGate.Dispose();
    }
}
