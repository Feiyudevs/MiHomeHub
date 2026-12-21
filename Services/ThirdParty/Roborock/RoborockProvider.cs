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

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 石头（Roborock）品牌实现：云端只做登录与设备清单，控制全部走局域网 58867。
/// <para>
/// 凭据全部落在 <see cref="ThirdPartyCredentialStore"/> 的 <c>roborock</c> 段：
/// token / rriot 三把密钥用于云端拉清单，<c>localKey</c> 用于本地加解密，IP 只是缓存、每次扫描刷新；
/// 账号与密码同样存在这里（整块加密），只用于下次打开设置页时回填输入框。
/// </para>
/// <para>
/// 与格力 / 美的不同，石头设备靠云端清单才「知道有哪些设备」：没登录时列表为空，
/// 登录后离线也能继续本地控制（localKey 不依赖网络）。设备 IP 用 UDP 58866 的被动广播补齐，
/// 因为云端 v3 清单不带局域网地址。
/// </para>
/// </summary>
internal sealed class RoborockProvider : IThirdPartyProvider, IDisposable
{
    public const string Prefix = "roborock:";
    private const string Brand = "roborock";

    /// <summary>状态回读最短间隔：扫地机常驻在线，15 秒一拍既不丢事件也不压固件。</summary>
    private const int MinReadIntervalMs = 15_000;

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
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>能力表（耗材 / 勿扰 / 固件能力位）：读一次缓存十分钟，不跟着每秒状态轮询。</summary>
        public VacuumCapability? Capability { get; set; }

        /// <summary>能力表上次读取时刻（<see cref="Environment.TickCount64"/>）。</summary>
        public long CapabilityAt { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public RoborockProvider()
    {
        LoadStoredDevices();
    }

    public string DidPrefix => Prefix;

    public IReadOnlyList<ThirdPartyDevice> Devices =>
        _entries.Values
            .OrderBy(e => e.Info.Name, StringComparer.Ordinal)
            .Select(e => new ThirdPartyDevice
            {
                Brand = Brand,
                Id = e.Info.Duid,
                Name = BrandName(e.Info.Name),
                Model = ModelName(e.Info.Model),
                Category = "vacuum",
                Ip = e.Ip,
                Port = RoborockProtocol.Port,
                Firmware = string.IsNullOrWhiteSpace(e.Info.Pv) ? "本地协议" : e.Info.Pv,
                Cipher = e.Info.Pv == RoborockProtocol.VersionL01 ? "L01(AES-256-GCM)" : "1.0(AES-128-ECB)",
                Controllable = true,
                Note = e.Ip.Length == 0 ? "等局域网发现 IP" : "",
            })
            .ToList();

    /// <summary>登录用的账号（邮箱或手机号，只回显，不含 token）。</summary>
    public static string Account
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load(Brand);
            return map.TryGetValue("email", out var account) ? account : "";
        }
    }

    /// <summary>上次密码登录成功时保存的密码：跟着整块凭据一起加密落盘，只用于回填输入框。</summary>
    public static string Password
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load(Brand);
            return map.TryGetValue("password", out var password) ? password : "";
        }
    }

    /// <summary>发邮箱验证码：区域由云端客户端自己挑，这里只负责转发。</summary>
    public static Task SendEmailCodeAsync(string email, CancellationToken ct) =>
        RoborockCloudClient.SendEmailCodeAsync(email, ct);

    /// <summary>验证码登录 → 拉家庭与设备清单 → 全部落盘；返回设备数。</summary>
    public async Task<int> LoginWithCodeAsync(string account, string code, CancellationToken ct)
    {
        var region = await RoborockCloudClient.GetRegionAsync(account, ct);
        var user = await RoborockCloudClient.LoginWithCodeAsync(region, account, code, ct);
        return await CompleteLoginAsync(account, null, user, ct);
    }

    /// <summary>账号 + 密码登录（手机号或邮箱都行）→ 拉家庭与设备清单 → 全部落盘。</summary>
    public async Task<int> LoginWithPasswordAsync(string account, string password, CancellationToken ct)
    {
        var user = await RoborockCloudClient.LoginWithPasswordAsync(account, password, ct);
        return await CompleteLoginAsync(account, password, user, ct);
    }

    /// <summary>登录成功后的收尾：家庭 id、设备清单、凭据落盘、内存设备表刷新。</summary>
    private async Task<int> CompleteLoginAsync(
        string account, string? password, RoborockUserData user, CancellationToken ct)
    {
        var baseUrl = user.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl))
            baseUrl = (await RoborockCloudClient.GetRegionAsync(account, ct)).BaseUrl;
        var homeId = await RoborockCloudClient.GetHomeIdAsync(baseUrl, user.Token, account, ct);
        var devices = await RoborockCloudClient.GetDevicesAsync(user, homeId, ct);

        var map = ThirdPartyCredentialStore.Load(Brand);
        // 键名沿用 email：老版本存过这个键，改成 account 会让已登录用户丢账号回显
        map["email"] = account;
        // 只有密码登录成功才覆盖密码；验证码登录传 null，保留之前存下的密码
        if (!string.IsNullOrEmpty(password)) map["password"] = password;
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

        var devices = await RoborockCloudClient.GetDevicesAsync(user, homeId, ct);
        SaveDevices(map, devices);
        ThirdPartyCredentialStore.Save(Brand, map);
        ReplaceEntries(devices);
        return devices.Count;
    }

    /// <summary>扫描局域网补齐 / 刷新 IP；云清单里的设备才会被更新。</summary>
    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            if (_entries.IsEmpty)
            {
                // 有 token 但本地没有设备：说明上次同步失败（或登录时清单没解析出来），先自愈一次
                try
                {
                    await SyncDevicesAsync(ct);
                }
                catch (Exception ex) when (ex is RoborockCloudException or HttpRequestException or TaskCanceledException)
                {
                    // token 过期 / 网络不通：保留现状，等用户重新登录
                }
                if (_entries.IsEmpty) LoadStoredDevices();
            }
            if (_entries.IsEmpty) return 0;

            var found = await ListenAsync(TimeSpan.FromSeconds(3), ct);
            if (found.Count == 0) return _entries.Values.Count(e => e.Ip.Length > 0);

            var map = ThirdPartyCredentialStore.Load(Brand);
            var changed = false;
            foreach (var (duid, ip) in found)
            {
                if (!_entries.TryGetValue(duid, out var entry)) continue;   // 不在账号里的设备不接
                if (entry.Ip == ip) continue;
                entry.Ip = ip;
                map[$"ip:{duid}"] = ip;
                changed = true;
            }
            if (changed) ThirdPartyCredentialStore.Save(Brand, map);
            return _entries.Values.Count(e => e.Ip.Length > 0);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry)) return null;

        await entry.Gate.WaitAsync(ct);
        try
        {
            var now = Environment.TickCount64;
            if (entry.Snapshot != null && now - entry.LastReadAt < MinReadIntervalMs) return entry.Snapshot;

            if (entry.Ip.Length == 0)
            {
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
                return snapshot;
            }
            catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or System.IO.IOException)
            {
                entry.Client.Dispose();
                entry.Client = null;
                entry.Failures++;
                // 偶发丢包保留上一份快照；连续两次才判离线，下一次轮询重连
                if (entry.Failures < 2 && entry.Snapshot != null) return entry.Snapshot;
                var offline = new DeviceSnapshot { Online = false };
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
                entry.LastReadAt = 0;   // 下发后立刻回读，界面不用等满一个节拍
            }
            catch (Exception ex) when (ex is RoborockLocalException or TimeoutException or System.IO.IOException)
            {
                entry.Client.Dispose();
                entry.Client = null;
                entry.Failures++;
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
            _entries[duid] = new Entry
            {
                Info = new RoborockCloudDevice(
                    duid,
                    map.TryGetValue($"name:{duid}", out var name) ? name : "石头扫地机",
                    localKey,
                    map.TryGetValue($"model:{duid}", out var model) ? model : "",
                    map.TryGetValue($"pv:{duid}", out var pv) ? pv : "",
                    true,
                    null),
                Ip = map.TryGetValue($"ip:{duid}", out var savedIp) ? savedIp : "",
            };
        }
    }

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
                || key.StartsWith("ip:", StringComparison.Ordinal))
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
    internal static string BrandName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "石头扫地机";
        if (trimmed.StartsWith("石头", StringComparison.Ordinal)
            || trimmed.StartsWith("roborock", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return $"石头 {trimmed}";
    }

    private static string ModelName(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "扫地机";
        var name = model.Trim();
        return name.StartsWith("roborock.", StringComparison.OrdinalIgnoreCase) ? name["roborock.".Length..] : name;
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
        {
            entry.Client?.Dispose();
            entry.Gate.Dispose();
        }
        _scanGate.Dispose();
    }
}
