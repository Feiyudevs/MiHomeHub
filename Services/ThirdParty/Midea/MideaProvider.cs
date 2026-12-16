// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 美的美居品牌实现：零账号的局域网发现 + V2 直控；V3 需要美居账号下发的一次性 token / key。
/// <para>
/// 现状边界写在明处（调研文档 2.1）：V3 设备的 token 只能由美居云端 <c>get_token</c> 取得，
/// 每台设备一对、重新配网即失效。没有 token 时设备照样能被发现，但<b>不进设备列表</b>
/// ——挂一张点不动的卡比不挂更糟。
/// </para>
/// <para>
/// 设备只允许一个 TCP 控制连接，所以每台设备一个 <see cref="MideaClient"/> 并把请求串行化；
/// 读 30 秒节流，写之前先读一次（控制报文是全量状态，不读就会把其他字段写成 0）。
/// </para>
/// </summary>
internal sealed class MideaProvider : IThirdPartyProvider, IDisposable
{
    public const string Prefix = "midea:";

    private const int MinReadIntervalMs = 30_000;

    private sealed class Entry
    {
        public required MideaScanResult Info { get; set; }
        public MideaClient? Client { get; set; }
        public DeviceSnapshot? Snapshot { get; set; }
        public MideaAcState? State { get; set; }

        /// <summary>家电状态（洗衣机 / 干衣机 / 蒸烤箱）；空调为 null。</summary>
        public MideaApplianceState? Appliance { get; set; }

        /// <summary>设备自报的协议版本；家电必须用它组帧，0 表示还没学到。</summary>
        public byte ProtocolVersion { get; set; }

        public long LastReadAt { get; set; }
        public int Failures { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<long, Entry> _entries = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public string DidPrefix => Prefix;

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get
        {
            // 一次读凭据文件即可：每读一台都解一遍 DPAPI 太浪费。
            // 云端档案（真实型号 / 图片）跟密钥存在同一张表里，这里一次解出来一起用。
            var map = ThirdPartyCredentialStore.Load("midea");
            var keys = CloudKeysFrom(map);
            return _entries.Values
                .OrderBy(e => e.Info.Name, StringComparer.Ordinal)
                .Select(e => new ThirdPartyDevice
                {
                    Brand = "midea",
                    Id = e.Info.DeviceId.ToString(),
                    Name = FriendlyName(e.Info),
                    Model = DeviceTypeName(e.Info.DeviceType),
                    Category = CategoryOf(e.Info.DeviceType),
                    Ip = e.Info.Ip,
                    Port = e.Info.Port,
                    Firmware = $"v{e.Info.Version}",
                    Cipher = e.Info.Version == 3 ? "v3(AES-256-CBC)" : $"v{e.Info.Version}",
                    Controllable = CanControl(e.Info, keys),
                    Note = e.Info.Version == 3 && !CanControl(e.Info, keys) ? "需美居授权" : "",
                    MarketModel = MapOf(map, "model", e.Info.DeviceId),
                    IconUrl = MapOf(map, "pic", e.Info.DeviceId),
                })
                .ToList();
        }
    }


    public static IReadOnlyList<string> ManualHosts()
    {
        var map = ThirdPartyCredentialStore.Load("midea");
        if (!map.TryGetValue("hosts", out var raw) || string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static void SetManualHosts(IEnumerable<string> hosts)
    {
        var map = ThirdPartyCredentialStore.Load("midea");
        map["hosts"] = string.Join(",", hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()));
        ThirdPartyCredentialStore.Save("midea", map);
    }

    /// <summary>V3 的 token / key：优先取凭据库里按设备号存的；没有就返回 null。</summary>
    public static (byte[]? Token, byte[]? Key) CloudKeyOf(long deviceId)
    {
        var keys = CloudKeys();
        return keys.TryGetValue(deviceId, out var pair) ? pair : (null, null);
    }

    /// <summary>已授权的 v3 设备密钥表；文件里除 token / key 外还有登录账号与密码（整块加密）。</summary>
    public static Dictionary<long, (byte[] Token, byte[] Key)> CloudKeys()
        => CloudKeysFrom(ThirdPartyCredentialStore.Load("midea"));

    private static Dictionary<long, (byte[] Token, byte[] Key)> CloudKeysFrom(Dictionary<string, string> map)
    {
        var result = new Dictionary<long, (byte[], byte[])>();
        foreach (var (key, tokenHex) in map)
        {
            if (!key.StartsWith("token:", StringComparison.Ordinal)) continue;
            if (!long.TryParse(key[6..], out var deviceId)) continue;
            if (!map.TryGetValue($"key:{deviceId}", out var keyHex)) continue;
            var token = MideaCrypto.FromHex(tokenHex);
            var cloudKey = MideaCrypto.FromHex(keyHex);
            if (token.Length > 0 && cloudKey.Length > 0) result[deviceId] = (token, cloudKey);
        }
        return result;
    }

    /// <summary>云端档案里的一个字段（前缀 + 设备号），没有就返回空串。</summary>
    private static string MapOf(Dictionary<string, string> map, string prefix, long deviceId)
        => map.TryGetValue($"{prefix}:{deviceId}", out var value) ? value : "";


    /// <summary>登录用的账号（只用于界面回显）。</summary>
    public static string Account
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load("midea");
            return map.TryGetValue("account", out var account) ? account : "";
        }
    }

    /// <summary>上次登录成功时保存的密码：跟着整块凭据一起加密落盘，只用于回填输入框。</summary>
    public static string Password
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load("midea");
            return map.TryGetValue("password", out var password) ? password : "";
        }
    }

    private static void SaveCloudKey(long deviceId, byte[] token, byte[] key)
    {
        var map = ThirdPartyCredentialStore.Load("midea");
        map[$"token:{deviceId}"] = MideaCrypto.ToHex(token);
        map[$"key:{deviceId}"] = MideaCrypto.ToHex(key);
        ThirdPartyCredentialStore.Save("midea", map);
    }

    /// <summary>
    /// 登录美居并把已发现的 v3 设备逐个授权：<b>每台设备一次</b>，成功一对就落盘一对，
    /// 中途失败不会丢已拿到的密钥。
    /// </summary>
    public async Task<(int Ok, int Total, string Detail)> AuthorizeCloudAsync(
        string account, string password, CancellationToken ct)
    {
        var targets = _entries.Values.Where(e => e.Info.Version == 3).ToList();

        using var cloud = new MideaCloudClient();
        try
        {
            await cloud.LoginAsync(account, password, ct);
        }
        catch (Exception ex) when (ex is MideaCloudException or TimeoutException)
        {
            // 登录没过就按登录失败报给界面，别伪装成「登录成功，0/N」
            throw new MideaCloudException(ex.Message);
        }

        var map = ThirdPartyCredentialStore.Load("midea");
        map["account"] = account;
        // 密码跟账号一起存，同样整块加密；下次打开设置页直接回填，避免重复输入
        map["password"] = password;
        ThirdPartyCredentialStore.Save("midea", map);

        // 设备档案（真实型号 / 房间 / 图片）跟密钥无关，v2 设备也要，所以先拉再判 v3
        await SaveCatalogAsync(cloud, ct);
        if (targets.Count == 0) return (0, 0, "");

        var ok = 0;
        var detail = "";
        foreach (var entry in targets)
        {
            try
            {
                var pair = await cloud.GetTokenAsync(entry.Info.DeviceId, ct);
                if (pair == null)
                {
                    detail = "云端没有返回密钥";
                    continue;
                }
                SaveCloudKey(entry.Info.DeviceId, pair.Value.Token, pair.Value.Key);
                // 老会话是按「无 token」建的，授权后换新会话下一次读更稳
                entry.Client?.Dispose();
                entry.Client = null;
                entry.Failures = 0;
                ok++;
            }
            catch (Exception ex) when (ex is MideaCloudException or TimeoutException)
            {
                // 单台取不到不影响其他设备；把原因带回界面，否则用户只能看到 0/3 猜原因
                detail = ex.Message;
            }
        }

        return (ok, targets.Count, detail);
    }

    /// <summary>
    /// 把云端设备档案落到凭据库：真实型号（卡片 / 设置页显示）、房间、以及服务端若下发的图片地址。
    /// <para>
    /// 失败只记日志：拉不到档案不影响取密钥与设备控制。
    /// </para>
    /// </summary>
    private static async Task SaveCatalogAsync(MideaCloudClient cloud, CancellationToken ct)
    {
        List<MideaCloudAppliance> list;
        try
        {
            list = await cloud.GetAppliancesAsync(ct);
        }
        catch (Exception ex) when (ex is MideaCloudException or TimeoutException)
        {
            DesktopLog.Write($"midea catalog: {ex.Message}");
            return;
        }

        // 字段清单落一份：确认官方到底有没有下发图片（现在是空，只有型号 / 类型 / 房间）
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDir);
            File.WriteAllText(Path.Combine(AppPaths.DiagnosticsDir, "midea-appliance-fields.txt"),
                $"devices={list.Count}\n" +
                $"withImage={list.Count(a => !string.IsNullOrEmpty(a.ImageUrl))}\n" +
                $"fields={string.Join(", ", cloud.LastFieldNames)}\n");
        }
        catch
        {
            // 诊断文件写不了不影响功能
        }

        if (list.Count == 0) return;

        var map = ThirdPartyCredentialStore.Load("midea");
        foreach (var appliance in list)
        {
            var id = appliance.ApplianceCode;
            if (!string.IsNullOrWhiteSpace(appliance.ProductModel))
                map[$"model:{id}"] = appliance.ProductModel;
            else
                map.Remove($"model:{id}");

            if (!string.IsNullOrWhiteSpace(appliance.RoomName))
                map[$"room:{id}"] = appliance.RoomName;

            if (!string.IsNullOrWhiteSpace(appliance.ImageUrl))
                map[$"pic:{id}"] = appliance.ImageUrl!;
        }
        ThirdPartyCredentialStore.Save("midea", map);

        var withModel = list.Count(a => !string.IsNullOrWhiteSpace(a.ProductModel));
        DesktopLog.Write($"midea catalog: devices={list.Count} model={withModel} image={list.Count(a => a.ImageUrl != null)}");
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            var found = await MideaDiscovery.ScanAsync(TimeSpan.FromSeconds(3), ManualHosts(), ct);
            foreach (var hit in found)
            {
                if (_entries.TryGetValue(hit.DeviceId, out var existing) && existing.Info != hit)
                {
                    // IP 会变：地址换了旧连接必然失效，直接丢掉重连
                    if (existing.Info.Ip != hit.Ip || existing.Info.Port != hit.Port)
                    {
                        existing.Client?.Dispose();
                        existing.Client = null;
                    }
                    existing.Info = hit;
                }
                else
                {
                    _entries.TryAdd(hit.DeviceId, new Entry { Info = hit });
                }
            }
            return found.Count;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry)) return null;
        if (!CanControl(entry.Info))
            throw new MideaProtocolException("这台美的设备是 V3 协议，需要美居账号 token 才能读取状态");

        await entry.Gate.WaitAsync(ct);
        try
        {
            var now = Environment.TickCount64;
            if (entry.Snapshot != null && now - entry.LastReadAt < MinReadIntervalMs) return entry.Snapshot;

            // 空调与家电是两套命令体：按发现回包里的型号码分流
            return MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) is { } kind
                ? await ReadApplianceCoreAsync(entry, kind, ct)
                : await ReadCoreAsync(entry, ct);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
            throw new MideaProtocolException($"未知的美的设备：{deviceId}");
        if (!CanControl(entry.Info))
            throw new MideaProtocolException("这台美的设备是 V3 协议，需要美居账号 token 才能控制");

        await entry.Gate.WaitAsync(ct);
        try
        {
            if (MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) is { } kind)
            {
                await WriteApplianceCoreAsync(entry, kind, command, ct);
                return;
            }

            // 控制报文是全量状态：先读一次，读不到就别下发，避免把没动的字段写成 0
            await ReadCoreAsync(entry, ct, force: true);
            var state = entry.State ?? throw new MideaProtocolException("没有读到当前状态，已取消下发");

            switch (command.Kind)
            {
                case ThirdPartyCommandKind.Power:
                    state.Power = command.Value >= 0.5;
                    break;
                case ThirdPartyCommandKind.Mode:
                    state.Mode = (int)Math.Round(command.Value);
                    break;
                case ThirdPartyCommandKind.TargetTemp:
                    state.TargetTemp = Math.Clamp(command.Value, 16, 30);
                    break;
                case ThirdPartyCommandKind.FanLevel:
                    state.FanRaw = FanRawOf((int)Math.Round(command.Value));
                    break;
                default:
                    throw new MideaProtocolException($"不支持的命令：{command.Kind}");
            }

            var frame = MideaFrame.Build(MideaDeviceType.AirConditioner, MideaFrameType.Control,
                MideaAcCommand.ControlBody(state));
            await entry.Client!.SendFrameAsync(frame, "control", ct);

            entry.State = state;
            entry.Snapshot = ToSnapshot(state);
            entry.LastReadAt = Environment.TickCount64;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>家电（洗衣机 / 干衣机 / 蒸烤箱）读状态：连上先学协议版本，再按品类发查询。</summary>
    private async Task<DeviceSnapshot> ReadApplianceCoreAsync(
        Entry entry, MideaApplianceKind kind, CancellationToken ct, bool force = false)
    {
        try
        {
            entry.Client ??= await ConnectApplianceAsync(entry, ct);

            var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType, MideaFrameType.Query,
                MideaApplianceCommand.QueryBody(kind), entry.ProtocolVersion);
            var reply = await entry.Client.SendFrameAsync(frame, "appliance-query", ct);

            if (!MideaFrame.TryParse(reply, out _, out var payload)
                || !MideaApplianceCommand.TryParseState(kind, payload, out var state))
                throw new MideaProtocolException("状态回包解析失败");

            entry.Appliance = state;
            entry.Snapshot = ToApplianceSnapshot(state);
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            entry.Failures++;
            if (force) throw;
            // 偶发丢包保留上一份快照；连续失败两次判离线，下一拍重连
            if (entry.Failures < 2 && entry.Snapshot != null) return entry.Snapshot;
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    /// <summary>家电开关与启动 / 暂停：body 里 0xFF 表示「这项不改」，设备按全量状态理解。</summary>
    private async Task WriteApplianceCoreAsync(
        Entry entry, MideaApplianceKind kind, ThirdPartyCommand command, CancellationToken ct)
    {
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
            {
                var power = command.Value >= 0.5;
                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaApplianceCommand.PowerFrameType(kind),
                    MideaApplianceCommand.PowerBody(kind, power), entry.ProtocolVersion);
                await entry.Client.SendFrameAsync(frame, "appliance-power", ct);
                if (entry.Appliance is { } state)
                {
                    state.Power = power;
                    state.StatusText = power ? state.StatusText : "已关机";
                    entry.Snapshot = ToApplianceSnapshot(state);
                }
                break;
            }

            case ThirdPartyCommandKind.Start:
            {
                if (kind == MideaApplianceKind.SteamOven)
                    throw new MideaProtocolException("蒸烤箱暂不支持启动 / 暂停");

                var start = command.Value >= 0.5;
                var washData = entry.Appliance?.WashData ?? Array.Empty<byte>();
                // 启动必须带上洗涤参数，否则设备会用默认程序：没读到就别发
                if (start && washData.Length == 0)
                    throw new MideaProtocolException("还没有读到洗涤参数，先等一次状态刷新再启动");

                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaFrameType.Control, MideaApplianceCommand.StartBody(start, washData),
                    entry.ProtocolVersion);
                await entry.Client.SendFrameAsync(frame, "appliance-start", ct);
                if (entry.Appliance is { } state)
                {
                    state.Running = start;
                    state.StatusText = start ? "运行中" : "已暂停";
                    entry.Snapshot = ToApplianceSnapshot(state);
                }
                break;
            }

            case ThirdPartyCommandKind.StartParams:
            {
                if (kind == MideaApplianceKind.SteamOven)
                    throw new MideaProtocolException("蒸烤箱不支持按洗涤参数启动");

                var washData = entry.Appliance?.WashData ?? Array.Empty<byte>();
                // 参数块是设备回的「当前面板程序」，必须在它基础上改，凭空构造设备不认
                if (washData.Length == 0)
                    throw new MideaProtocolException("还没有读到洗涤参数，先等一次状态刷新");

                var data = (byte[])washData.Clone();
                // 两个品类共用第 1 字节放程序号；其余两个参数位置不同（见上游 db / dc 的解析）
                if (command.Mode is { } program) data[1] = (byte)Math.Clamp(program, 0, 255);
                if (kind == MideaApplianceKind.Washer)
                {
                    if (command.Temperature is { } waterTemp) data[4] = (byte)Math.Clamp(waterTemp, 0, 255);
                    if (command.Minutes is { } spin) data[5] = (byte)Math.Clamp(spin, 0, 255);
                }
                else
                {
                    if (command.Temperature is { } intensity) data[6] = (byte)Math.Clamp(intensity, 0, 255);
                    if (command.Minutes is { } dryness) data[7] = (byte)Math.Clamp(dryness, 0, 255);
                }

                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaFrameType.Control, MideaApplianceCommand.StartBody(true, data),
                    entry.ProtocolVersion);
                await entry.Client.SendFrameAsync(frame, "appliance-start-params", ct);
                if (entry.Appliance is { } started)
                {
                    started.Running = true;
                    started.StatusText = "运行中";
                    entry.Snapshot = ToApplianceSnapshot(started);
                }
                break;
            }

            case ThirdPartyCommandKind.Cook:
            {
                if (kind != MideaApplianceKind.SteamOven)
                    throw new MideaProtocolException("只有蒸烤箱支持开火");

                var mode = command.Mode ?? 0;
                var temperature = Math.Clamp(command.Temperature ?? 100, 40, 250);
                var minutes = Math.Clamp(command.Minutes ?? 20, 1, 240);

                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaFrameType.Control,
                    MideaApplianceCommand.OvenCookBody(mode, temperature, minutes),
                    entry.ProtocolVersion);
                var reply = await entry.Client.SendFrameAsync(frame, "appliance-cook", ct);

                // 设备会用总状态回包确认（body[1] 是执行码）：明确被拒（参数越界 / 模式不支持）
                // 就直接报错，别让界面假装在加热
                if (MideaFrame.TryParse(reply, out _, out var replyPayload)
                    && replyPayload.Length > 1 && replyPayload[1] != 0)
                    throw new MideaProtocolException($"设备拒绝了这次烹饪（执行码 {replyPayload[1]}）");

                if (entry.Appliance is { } cooking)
                {
                    cooking.Power = true;
                    cooking.Running = true;
                    cooking.StatusCode = 0x03;
                    cooking.StatusText = "工作中";
                    cooking.RemainingMinutes = minutes;
                    entry.Snapshot = ToApplianceSnapshot(cooking);
                }
                break;
            }

            default:
                throw new MideaProtocolException($"家电不支持的命令：{command.Kind}");
        }
    }

    /// <summary>家电连接：V3 先握手，再学设备自报的协议版本（家电组帧必须用它）。</summary>
    private static async Task<MideaClient> ConnectApplianceAsync(Entry entry, CancellationToken ct)
    {
        var (token, key) = CloudKeyOf(entry.Info.DeviceId);
        var client = await MideaClient.ConnectAsync(entry.Info, token, key, ct);
        try
        {
            await client.LearnProtocolVersionAsync((byte)entry.Info.DeviceType, ct);
            entry.ProtocolVersion = client.ProtocolVersion;
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<DeviceSnapshot> ReadCoreAsync(Entry entry, CancellationToken ct, bool force = false)
    {
        try
        {
            entry.Client ??= await ConnectAsync(entry.Info, ct);

            var frame = MideaFrame.Build(MideaDeviceType.AirConditioner, MideaFrameType.Query,
                MideaAcCommand.QueryBody());
            var reply = await entry.Client.SendFrameAsync(frame, "query", ct);

            if (!MideaFrame.TryParse(reply, out _, out var payload)
                || !MideaAcCommand.TryParseState(payload, out var state))
                throw new MideaProtocolException("状态回包解析失败");

            entry.State = state;
            entry.Snapshot = ToSnapshot(state);
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            entry.Failures++;
            if (force) throw;
            // 偶发丢包保留上一份快照；连续失败两次判离线，下一拍重连
            if (entry.Failures < 2 && entry.Snapshot != null) return entry.Snapshot;
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    private static async Task<MideaClient> ConnectAsync(MideaScanResult info, CancellationToken ct)
    {
        var (token, key) = CloudKeyOf(info.DeviceId);
        return await MideaClient.ConnectAsync(info, token, key, ct);
    }

    private static DeviceSnapshot ToSnapshot(MideaAcState state) => new()
    {
        Online = true,
        Power = state.Power,
        Mode = state.Mode,
        TargetTemp = state.TargetTemp,
        FanLevel = FanLevelOf(state.FanRaw),
        CurrentTemp = state.IndoorTemp,
        Raw = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["mode"] = state.Mode,
            ["fanRaw"] = state.FanRaw,
            ["indoor"] = state.IndoorTemp,
            ["outdoor"] = state.OutdoorTemp,
            ["swing"] = state.SwingMode,
            ["eco"] = state.Eco,
            ["turbo"] = state.Turbo,
            ["sleep"] = state.Sleep,
            ["followMe"] = state.FollowMe,
            ["error"] = state.ErrorCode,
        },
    };

    /// <summary>家电快照：界面只用 Power / Running / Status / 剩余分钟，原始字段留给探针。</summary>
    private static DeviceSnapshot ToApplianceSnapshot(MideaApplianceState state)
    {
        var raw = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["progress"] = state.Progress,
            ["remaining"] = state.RemainingMinutes,
            ["washData"] = Convert.ToHexString(state.WashData),
            ["door"] = state.DoorOpen,
            ["statusCode"] = state.StatusCode,
        };
        foreach (var (key, value) in state.Extras) raw[key] = value;

        return new DeviceSnapshot
        {
            Online = true,
            Power = state.Power,
            CurrentTemp = state.CurrentTemp,
            Running = state.Running,
            RemainingMinutes = state.RemainingMinutes,
            Status = state.StatusText,
            Raw = raw,
        };
    }

    /// <summary>五档风速在协议里是固定百分比，界面用 0（自动）/ 1..5 档。</summary>
    public static int FanLevelOf(int raw)
    {
        if (raw == 102 || raw == 0) return 0;
        var levels = new[] { 20, 40, 60, 80, 100 };
        var best = 0;
        var distance = int.MaxValue;
        for (var i = 0; i < levels.Length; i++)
        {
            var d = Math.Abs(levels[i] - raw);
            if (d >= distance) continue;
            distance = d;
            best = i + 1;
        }
        return best;
    }

    public static int FanRawOf(int level) => level switch
    {
        <= 0 => 102,
        1 => 20,
        2 => 40,
        3 => 60,
        4 => 80,
        _ => 100,
    };

    /// <summary>V2 直接可控；V3 必须拿到 token / key；V1 连 msmart-ng 都未实现，暂不接入。</summary>
    public static bool CanControl(MideaScanResult info) => CanControl(info, CloudKeys());

    private static bool CanControl(MideaScanResult info, IReadOnlyDictionary<long, (byte[] Token, byte[] Key)> keys) => info.Version switch
    {
        2 => true,
        3 => keys.ContainsKey(info.DeviceId),
        _ => false,
    };

    public static string FriendlyName(MideaScanResult info)
    {
        var parts = info.Name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var suffix = parts.Length >= 3 ? parts[^1] : "";
        var prefix = info.DeviceType switch
        {
            0xDB => "美的洗衣机",
            0xDC => "美的干衣机",
            0xBF => "美的蒸烤箱",
            _ => "美的空调",
        };
        if (suffix.Length > 0) return $"{prefix} {suffix}";
        if (string.IsNullOrWhiteSpace(info.Name) || info.Name == "美的设备") return prefix;
        return info.Name;
    }

    /// <summary>伪 spec_type 用的大类：家电不再借用空调语义。</summary>
    public static string CategoryOf(int deviceType) => deviceType switch
    {
        0xDB => "washer",
        0xDC => "dryer",
        0xBF => "oven",
        _ => "air-conditioner",
    };

    public static string DeviceTypeName(int deviceType) => deviceType switch
    {
        0xAC => "空调",
        0xCC => "商用空调",
        0xA1 => "除湿机",
        0xFA => "风扇",
        0xFC => "净化器",
        0xFD => "加湿器",
        0xDB => "洗衣机",
        0xDC => "干衣机",
        0xBF => "蒸烤箱",
        0 => "美的设备",
        _ => $"设备 0x{deviceType:X2}",
    };

    private bool TryGetEntry(string deviceId, out Entry entry)
    {
        entry = null!;
        var raw = deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceId[Prefix.Length..]
            : deviceId;
        return long.TryParse(raw, out var id) && _entries.TryGetValue(id, out entry);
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
