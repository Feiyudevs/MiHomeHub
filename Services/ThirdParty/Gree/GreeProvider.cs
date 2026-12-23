// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>
/// 格力品牌实现：零账号、纯局域网。
/// <para>
/// 现场踩过的硬件怪癖都收在这里（调研文档 3.4）：
/// 半度用 <c>SetTem + Add0.5 × 0.5</c>；静音是三态、真正开的值是 2；
/// 风速命令必须同时带 <c>Quiet:0, Tur:0</c>，否则固件不做互斥、最低档会一直留着静音。
/// </para>
/// <para>
/// 状态读取按 30 秒节流（±20% 抖动由调用方节拍决定，这里只做下限），失败两次判离线、
/// 再失败走 5 秒 → 300 秒退避重绑，不放弃。
/// </para>
/// </summary>
internal sealed class GreeProvider : IThirdPartyProvider, IThirdPartyAiPanelSource, IDisposable
{
    public const string Prefix = "gree:";

    /// <summary>状态回读的最短间隔：格力的 Wi-Fi 模块承受不了更密的轮询。</summary>
    private const int MinReadIntervalMs = 30_000;

    /// <summary>轮询读状态等回包的上限：设备休眠时别让一次读拖到 5 秒。</summary>
    private const int PollReadTimeoutMs = 3_000;

    /// <summary>局域网下发等设备回包的上限：超时马上改走云端兜底，不把点击晾在原地 5 秒。</summary>
    private const int LocalWriteTimeoutMs = 2_500;

    /// <summary>
    /// 请求的字段：够界面用，又不至于让老固件因为不认识某个字段整包丢弃。
    /// <c>Add0.5</c> 不是所有机型都认，读失败会自动退到 <see cref="CoreColumns"/> 并记住。
    /// </summary>
    private static readonly string[] StatusColumns =
    {
        "Pow", "Mod", "SetTem", "Add0.5", "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig",
    };

    private static readonly string[] CoreColumns =
    {
        "Pow", "Mod", "SetTem", "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig",
    };

    private readonly GreeClient _client = new();
    private readonly GreeCloudService _cloud = new();
    private readonly ConcurrentDictionary<string, GreeEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastReadAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceSpec> _aiSpecs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public string DidPrefix => Prefix;

    // 详情里手动点「AI 优化」才生成，不在扫描时批量请求模型
    public bool WantsAiPanel(ThirdPartyDevice device) => false;

    public string? AiPanelUnavailableReason(ThirdPartyDevice device)
    {
        if (!IsAc(device.Category)) return "这个格力品类暂未接入可优化的协议字段";
        var mac = device.Id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? device.Id[Prefix.Length..] : device.Id;
        if (!TryGetEntry(mac, out _) && !_cloud.Knows(GreeClient.CanonicalMac(mac)))
            return "还没读取到这台设备的协议字段，稍后再试";
        return null;
    }

    public ThirdPartyProtocolSheet? BuildAiSheet(ThirdPartyDevice device)
    {
        var mac = device.Id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? device.Id[Prefix.Length..] : device.Id;
        DeviceSnapshot? snapshot = null;
        if (TryGetEntry(mac, out var entry)) _snapshots.TryGetValue(entry.Info.Mac, out snapshot);
        return ThirdPartyStandardAiPanels.Ac(
            device,
            "gree",
            ThirdPartyProjection.BrandLabel("gree"),
            ThirdPartyProjection.BuildAcSchema("gree"),
            includeIndoorTemp: false,
            includeMideaExtras: false,
            snapshot);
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

    private static bool IsAc(string? category) =>
        string.Equals(category, "air-conditioner", StringComparison.OrdinalIgnoreCase)
        || string.Equals(category, "ac", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get
        {
            // 局域网设备与云端设备按 MAC 合并：同一台机器两边都有时以云端的名字 / 型号为准，
            // 并标 CloudOwned 让 Hub 直接认领；只在云端（UDP 7000 被固件关掉）的设备也照样出行
            var cloud = new Dictionary<string, GreeCloudDeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in _cloud.Devices) cloud[info.Mac] = info;

            var list = new List<ThirdPartyDevice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _entries.Values.OrderBy(x => x.Info.Name, StringComparer.Ordinal))
            {
                var mac = e.Info.Mac;
                seen.Add(mac);
                cloud.TryGetValue(mac, out var info);
                var cloudName = info?.Name ?? "";
                var model = !string.IsNullOrWhiteSpace(info?.Model) ? info!.Model : e.Info.Model;
                list.Add(new ThirdPartyDevice
                {
                    Brand = "gree",
                    Id = mac,
                    Name = string.IsNullOrWhiteSpace(cloudName)
                        ? (string.IsNullOrWhiteSpace(e.Info.Name) ? "格力空调" : e.Info.Name)
                        : cloudName,
                    Model = model,
                    Ip = e.Info.Ip,
                    Port = e.Info.Port,
                    Firmware = e.Info.Ver,
                    Cipher = e.Cipher == GreeCipherKind.V2 ? "v2" : "v1",
                    CloudOwned = info != null,
                    CloudName = cloudName,
                    RoomName = info?.RoomName ?? "",
                });
            }

            foreach (var info in _cloud.Devices)
            {
                if (!seen.Add(info.Mac)) continue;
                list.Add(new ThirdPartyDevice
                {
                    Brand = "gree",
                    Id = info.Mac,
                    Name = string.IsNullOrWhiteSpace(info.Name) ? "格力空调" : info.Name,
                    Model = info.Model,
                    Ip = "",
                    Port = 0,
                    Firmware = info.Version,
                    Cipher = "云端",
                    CloudOwned = true,
                    CloudName = info.Name,
                    RoomName = info.RoomName,
                });
            }
            return list;
        }
    }

    // ===== 格力云账号（可选兜底通道：Gree+ 账号密码） =====

    public static string CloudAccount => Cred("cloud_account");
    public static string CloudPassword => Cred("cloud_password");
    public static string CloudRegionKey
    {
        get
        {
            var key = Cred("cloud_region");
            return string.IsNullOrWhiteSpace(key) ? "cn" : key;
        }
    }
    public static GreeCloudRegion CloudRegion => GreeCloudRegion.Resolve(CloudRegionKey);

    private static string Cred(string key)
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        return map.TryGetValue(key, out var value) ? value : "";
    }

    /// <summary>验证 Gree+ 账号并保存凭据；返回账号下的云端设备数。</summary>
    public static async Task<(int Count, string Detail)> AuthorizeCloudAsync(
        string account, string password, string regionKey, CancellationToken ct)
    {
        var region = GreeCloudRegion.Resolve(regionKey);
        using var api = new GreeCloudApi(region);
        await api.LoginAsync(account.Trim(), password, ct);
        var devices = await api.GetAllDevicesAsync(ct);

        var map = ThirdPartyCredentialStore.Load("gree");
        map["cloud_account"] = account.Trim();
        map["cloud_password"] = password;
        map["cloud_region"] = region.Key;
        ThirdPartyCredentialStore.Save("gree", map);
        return (devices.Count, devices.Count == 0
            ? "登录成功；账号下暂时没有空调设备"
            : $"登录成功，云端 {devices.Count} 台设备已接入");
    }

    /// <summary>手工填的 IP（广播被路由器挡住时的兜底），存在受保护的凭据文件里。</summary>
    public static IReadOnlyList<string> ManualHosts()
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        if (!map.TryGetValue("hosts", out var raw) || string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static void SetManualHosts(IEnumerable<string> hosts)
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        map["hosts"] = string.Join(",", hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()));
        ThirdPartyCredentialStore.Save("gree", map);
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            // 扫描窗口 3 秒：调研验收要求「3 秒内列出全部设备」
            var found = await _client.ScanAsync(TimeSpan.FromSeconds(3), ManualHosts());
            foreach (var scan in found) _entries[scan.Mac] = _client.GetOrAddEntry(scan);

            // 云端清单：没配账号直接跳过；网络失败沿用上一次的云设备，不影响局域网结果
            try
            {
                await _cloud.RefreshAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 格力云不可达 / 登录过期：局域网照常工作，下一轮再刷
            }

            var union = new HashSet<string>(_entries.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var info in _cloud.Devices) union.Add(info.Mac);
            return union.Count;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
        {
            // 局域网表里没有：可能是纯云端设备（固件关了 UDP 7000 或本轮广播没扫到）
            var cloudMac = GreeClient.CanonicalMac(deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                ? deviceId[Prefix.Length..]
                : deviceId);
            if (cloudMac.Length > 0 && _cloud.Knows(cloudMac))
                return await _cloud.ReadAsync(cloudMac, ct);
            return null;
        }

        var now = Environment.TickCount64;
        if (_lastReadAt.TryGetValue(entry.Info.Mac, out var last) && now - last < MinReadIntervalMs
            && _snapshots.TryGetValue(entry.Info.Mac, out var cached))
            return cached;

        // 轮询读让位给用户指令：指令正在下发（锁被占）就直接用上一份快照，不排队占着设备
        if (entry.Gate.CurrentCount == 0)
            return SnapshotOf(entry.Info.Mac);

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        entry.PollReadCts = pollCts;
        try
        {
            if (!entry.Bound) await BindAsync(entry, ct);
            Dictionary<string, object?> values;
            if (entry.SupportsHalfDegree)
            {
                try
                {
                    values = await _client.ReadStatusAsync(entry, StatusColumns, PollReadTimeoutMs, pollCts.Token);
                }
                catch (GreeProtocolException)
                {
                    // 老固件不认 Add0.5：本轮会话内改用核心字段，不再每次白打一遍失败请求
                    entry.SupportsHalfDegree = false;
                    values = await _client.ReadStatusAsync(entry, CoreColumns, PollReadTimeoutMs, pollCts.Token);
                }
            }
            else
            {
                values = await _client.ReadStatusAsync(entry, CoreColumns, PollReadTimeoutMs, pollCts.Token);
            }
            var snapshot = MapSnapshot(values);
            entry.Failures = 0;
            _snapshots[entry.Info.Mac] = snapshot;
            _lastReadAt[entry.Info.Mac] = now;
            return snapshot;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 被用户指令掐掉的慢读：不算失败，保留上一份快照等下一拍再读
            return SnapshotOf(entry.Info.Mac);
        }
        catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
        {
            // 局域网不通（新版固件关闭 UDP 7000 / 休眠）：账号下有这台就走格力云兜底
            if (_cloud.Knows(entry.Info.Mac))
            {
                try
                {
                    var cloudSnapshot = await _cloud.ReadAsync(entry.Info.Mac, ct);
                    if (cloudSnapshot != null)
                    {
                        entry.Failures = 0;
                        entry.Bound = false;   // 局域网留着下次再试，云端先顶上
                        _snapshots[entry.Info.Mac] = cloudSnapshot;
                        _lastReadAt[entry.Info.Mac] = now;
                        return cloudSnapshot;
                    }
                }
                catch (Exception cloudEx) when ((cloudEx is TimeoutException or GreeCloudException
                                                   or System.IO.IOException or System.Net.Sockets.SocketException)
                                                  && !ct.IsCancellationRequested)
                {
                    // 云端也不通：走下面原有的离线判定
                }
            }

            entry.Failures++;
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重绑一次；首拍失败先按原状态，连续两次失败才判离线
            _lastReadAt[entry.Info.Mac] = now;
            if (entry.Failures >= 2)
            {
                entry.Bound = false;
                entry.NextBindAtMs = now + BackoffMs(entry.Failures);
                var offline = new DeviceSnapshot { Online = false };
                _snapshots[entry.Info.Mac] = offline;
                return offline;
            }
            if (_snapshots.TryGetValue(entry.Info.Mac, out var last2)) return last2;
            var transient = new DeviceSnapshot { Online = true };
            _snapshots[entry.Info.Mac] = transient;
            return transient;
        }
        finally
        {
            if (ReferenceEquals(entry.PollReadCts, pollCts)) entry.PollReadCts = null;
        }
    }

    private DeviceSnapshot SnapshotOf(string mac) =>
        _snapshots.TryGetValue(mac, out var cached) ? cached : new DeviceSnapshot { Online = true };

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
        {
            // 纯云端设备（局域网表里没有）：直接走格力云
            var cloudMac = GreeClient.CanonicalMac(deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                ? deviceId[Prefix.Length..]
                : deviceId);
            if (cloudMac.Length > 0 && _cloud.Knows(cloudMac))
            {
                try
                {
                    await _cloud.WriteAsync(cloudMac, command, ct);
                    return;
                }
                catch (Exception ex) when (ex is TimeoutException or GreeCloudException
                                               or System.IO.IOException or System.Net.Sockets.SocketException)
                {
                    throw new GreeProtocolException($"格力云下发失败：{ex.Message}");
                }
            }
            throw new GreeProtocolException($"未知的格力设备：{deviceId}");
        }

        try
        {
            await WriteLocalAsync(entry, command, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or GreeProtocolException or System.IO.IOException
                                       or System.Net.Sockets.SocketException)
        {
            if (!_cloud.Knows(entry.Info.Mac)) throw;

            // 局域网没送出去（固件关了 UDP 7000 / 模块休眠）：账号下有这台就改走云端
            try
            {
                await _cloud.WriteAsync(entry.Info.Mac, command, ct);
                entry.Failures = 0;
                ApplyOptimistic(entry, command);
                _lastReadAt[entry.Info.Mac] = 0;
                return;
            }
            catch (Exception cloudEx) when (cloudEx is TimeoutException or GreeCloudException
                                               or System.IO.IOException or System.Net.Sockets.SocketException)
            {
                throw new GreeProtocolException($"格力设备未响应（局域网与云端都失败）：{cloudEx.Message}");
            }
        }
    }

    private async Task WriteLocalAsync(GreeEntry entry, ThirdPartyCommand command, CancellationToken ct)
    {
        // 正在跑的那次轮询读先让位：掐掉它立刻释放设备锁，点击不用排在慢读后面
        entry.PollReadCts?.Cancel();
        if (!entry.Bound) await BindAsync(entry, ct);

        var options = new List<string>();
        var values = new List<object>();
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
                options.Add("Pow");
                values.Add(command.Value >= 0.5 ? 1 : 0);
                break;

            case ThirdPartyCommandKind.Mode:
                options.Add("Mod");
                values.Add((int)Math.Round(command.Value));
                break;

            case ThirdPartyCommandKind.TargetTemp:
            {
                // 半度：SetTem 取整，Add0.5 表示小数位；不用 TemRec 位（那批固件上它不表示半度）。
                // 老固件不认 Add0.5 时会整包拒，下面捕获后去掉它重发一次并记住
                var clamped = Math.Clamp(command.Value, 16, 30);
                var whole = (int)Math.Floor(clamped);
                var half = clamped - whole >= 0.5 ? 1 : 0;
                options.Add("SetTem");
                values.Add(whole);
                if (entry.SupportsHalfDegree)
                {
                    options.Add("Add0.5");
                    values.Add(half);
                }
                break;
            }

            case ThirdPartyCommandKind.FanLevel:
                // 风速必须同时带 Quiet:0 / Tur:0，固件不做互斥
                options.Add("WdSpd");
                values.Add((int)Math.Clamp(command.Value, 0, 5));
                options.Add("Quiet");
                values.Add(0);
                options.Add("Tur");
                values.Add(0);
                break;

            default:
                throw new GreeProtocolException($"不支持的命令：{command.Kind}");
        }

        try
        {
            try
            {
                await _client.SendCommandAsync(entry, options, values, LocalWriteTimeoutMs);
            }
            catch (GreeProtocolException) when (command.Kind == ThirdPartyCommandKind.TargetTemp
                                                && entry.SupportsHalfDegree)
            {
                // 设备拒了带 Add0.5 的包：按整度重发一次，本次会话不再带该字段
                entry.SupportsHalfDegree = false;
                var retryOptions = new List<string> { "SetTem" };
                var retryValues = new List<object> { (int)Math.Floor(Math.Clamp(command.Value, 16, 30)) };
                await _client.SendCommandAsync(entry, retryOptions, retryValues, LocalWriteTimeoutMs);
            }
            entry.Failures = 0;
            ApplyOptimistic(entry, command);
            _lastReadAt[entry.Info.Mac] = 0;   // 下发后下一次轮询立刻回读，不等满 30 秒
        }
        catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
        {
            entry.Failures++;
            if (entry.Failures >= 2)
            {
                entry.Bound = false;
                entry.NextBindAtMs = Environment.TickCount64 + BackoffMs(entry.Failures);
            }
            throw new GreeProtocolException($"格力设备未响应：{ex.Message}");
        }
    }

    private async Task BindAsync(GreeEntry entry, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (entry.NextBindAtMs > now)
            throw new GreeProtocolException("设备绑定退避中，稍后自动重试");

        ct.ThrowIfCancellationRequested();
        try
        {
            await _client.BindAsync(entry);
        }
        catch (GreeProtocolException)
        {
            entry.NextBindAtMs = now + BackoffMs(entry.Failures + 1);
            throw;
        }
    }

    /// <summary>绑定失败退避：5 秒起步翻倍，封顶 300 秒；永不放弃（设备拔电再上电会自动恢复）。</summary>
    private static long BackoffMs(int failures)
    {
        var seconds = Math.Min(300, 5 * (1 << Math.Clamp(failures - 1, 0, 6)));
        return seconds * 1000L;
    }

    private bool TryGetEntry(string deviceId, out GreeEntry entry)
    {
        entry = null!;
        // Hub 传进来的是去掉前缀的 MAC，但探针 / 手工调用可能带前缀，两种都认
        var raw = deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceId[Prefix.Length..]
            : deviceId;
        var mac = GreeClient.CanonicalMac(raw);
        if (mac.Length == 0 || !_entries.TryGetValue(mac, out var found)) return false;
        entry = found;
        return true;
    }

    private static DeviceSnapshot MapSnapshot(Dictionary<string, object?> values)
    {
        object? Get(string key) => values.TryGetValue(key, out var v) ? v : null;
        int? Int(string key) => Get(key) is { } v ? Convert.ToInt32(v) : null;
        bool? Bool(string key)
        {
            var raw = Int(key);
            return raw.HasValue ? raw.Value != 0 : null;
        }

        var setTem = Int("SetTem");
        var half = Bool("Add0.5") == true;
        double? target = setTem.HasValue ? setTem.Value + (half ? 0.5 : 0) : null;

        return new DeviceSnapshot
        {
            Online = true,
            Power = Bool("Pow"),
            Mode = Int("Mod"),
            TargetTemp = target,
            FanLevel = Int("WdSpd"),
            Quiet = Int("Quiet") is { } q ? q == 2 : null,
            Turbo = Bool("Tur"),
            Light = Bool("Lig"),
            Raw = values,
        };
    }

    /// <summary>下发成功后先按本地意图更新快照，界面不用等下一拍轮询才亮。</summary>
    private void ApplyOptimistic(GreeEntry entry, ThirdPartyCommand command)
    {
        var current = _snapshots.TryGetValue(entry.Info.Mac, out var s) ? s : new DeviceSnapshot();
        _snapshots[entry.Info.Mac] = new DeviceSnapshot
        {
            Online = true,
            Power = command.Kind == ThirdPartyCommandKind.Power ? command.Value >= 0.5 : current.Power,
            Mode = command.Kind == ThirdPartyCommandKind.Mode ? (int)Math.Round(command.Value) : current.Mode,
            TargetTemp = command.Kind == ThirdPartyCommandKind.TargetTemp ? command.Value : current.TargetTemp,
            FanLevel = command.Kind == ThirdPartyCommandKind.FanLevel ? (int)Math.Round(command.Value) : current.FanLevel,
            CurrentTemp = current.CurrentTemp,
            Quiet = current.Quiet,
            Turbo = current.Turbo,
            Light = current.Light,
            Raw = current.Raw,
        };
    }

    public void Dispose()
    {
        _cloud.Dispose();
        _client.Dispose();
        _scanGate.Dispose();
    }
}
