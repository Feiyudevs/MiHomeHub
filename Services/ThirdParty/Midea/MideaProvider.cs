// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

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
internal sealed class MideaProvider : IThirdPartyProvider, IThirdPartyAiPanelSource, IDisposable
{
    public const string Prefix = "midea:";

    private const int MinReadIntervalMs = 30_000;
    /// <summary>电源指令刚下发后的一小段确认窗口：期间查询不认 30 秒缓存，每次都问设备真实状态。</summary>
    private const int PowerConfirmWindowMs = 6_000;
    /// <summary>启动 / 暂停后最多等设备进入目标运行态（并回读出刚下发的程序）的时长。</summary>
    private const int StartSettleMs = 6_000;
    /// <summary>启停确认的查询间隔。</summary>
    private const int StartSettlePollMs = 450;
    /// <summary>启停后的确认窗口：期间轮询读路径不认 30 秒缓存，每次都问设备。</summary>
    private const int StartFreshWindowMs = 8_000;

    private sealed class Entry
    {
        public required MideaScanResult Info { get; set; }
        public MideaClient? Client { get; set; }
        public DeviceSnapshot? Snapshot { get; set; }
        public MideaAcState? State { get; set; }

        /// <summary>家电状态（洗衣机 / 干衣机 / 蒸烤箱）；空调为 null。</summary>
        public MideaApplianceState? Appliance { get; set; }

        /// <summary>燃气热水器状态（0xE3）；其余设备为 null。</summary>
        public MideaWaterHeaterState? WaterHeater { get; set; }

        /// <summary>净饮设备状态（0xED）；其余设备为 null。</summary>
        public MideaWaterState? Water { get; set; }

        /// <summary>设备自报子类型（0xA0 学到）；净饮设备靠它选查询类型与规格，0 表示未知。</summary>
        public int Subtype { get; set; }

        /// <summary>这台燃气热水器只认老协议整包设置（新协议 0x14 试过一次不通后记住）。</summary>
        public bool WaterHeaterLegacy { get; set; }

        /// <summary>设备自报的协议版本；家电必须用它组帧，0 表示还没学到。</summary>
        public byte ProtocolVersion { get; set; }

        /// <summary>面板上改过但还没随「启动」下发的洗涤参数（设备只接受带参数启动，不能单独写参数）。</summary>
        public byte[]? PendingWashData { get; set; }

        /// <summary>复式洗衣机（0xD9）三个桶各自的状态：da 小筒 / db 大筒 / dc 干衣筒。</summary>
        public Dictionary<MideaDuplexBucket, MideaDuplexBucketState>? DuplexStates { get; set; }

        /// <summary>界面当前选中的复式洗衣机桶；所有开关 / 启停 / 参数指令都发给这个桶。</summary>
        public MideaDuplexBucket DuplexBucket { get; set; } = MideaDuplexBucket.MainWasher;

        /// <summary>普通洗衣机 / 干衣机在面板上改过、还没随「启动」下发的程序 / 档位 / 水位（选中时不发指令，启动时一起发）。</summary>
        public PendingApplianceParams? PendingParams { get; set; }

        /// <summary>轮询读在跑时的取消源：用户下发指令前先把它掐掉，指令不用排在慢读后面。</summary>
        public CancellationTokenSource? PollReadCts { get; set; }

        public long LastReadAt { get; set; }
        public int Failures { get; set; }

        /// <summary>到这个时刻（TickCount64）之前不认 30 秒读缓存：电源刚下发，等设备状态跟上时每次都问设备。</summary>
        public long ForceFreshUntilMs { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class PendingApplianceParams
    {
        public int? Program { get; set; }
        public int? Param1 { get; set; }
        public int? Param2 { get; set; }
        public int? WaterLevel { get; set; }
    }

    private readonly ConcurrentDictionary<long, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, DeviceSpec> _aiSpecs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _cloudAuthGate = new(1, 1);

    /// <summary>上次发现到的设备地址：缓存里恢复的设备本轮还没扫到时，先单播问一下这个地址。</summary>
    private readonly ConcurrentDictionary<long, string> _knownHosts = new();

    /// <summary>按需补扫的节流时间戳：读轮询别对一台离线设备每拍都扫一遍。</summary>
    private readonly ConcurrentDictionary<long, long> _lastRediscoverAt = new();

    /// <summary>回读失败日志节流：同一台设备 60 秒内只记一条（带失败原因，排障时能直接看出卡在哪一步）。</summary>
    private readonly ConcurrentDictionary<long, long> _lastReadFailLog = new();

    private void LogReadFailure(Entry entry, Exception ex)
    {
        var id = entry.Info.DeviceId;
        var now = Environment.TickCount64;
        if (_lastReadFailLog.TryGetValue(id, out var last) && now - last < 60_000) return;
        _lastReadFailLog[id] = now;
        DesktopLog.Write($"midea read fail: device={id} type=0x{entry.Info.DeviceType:X2} " +
            $"ip={entry.Info.Ip}:{entry.Info.Port} failures={entry.Failures} " +
            $"err={ex.GetType().Name}: {ex.Message}");
    }

    private const int RediscoverMinIntervalMs = 15_000;
    /// <summary>用户指令触发的补扫间隔：一次没扫到就等一会儿再扫，别在两次点击之间连着扫两遍。</summary>
    private const int RediscoverForceGapMs = 1_500;
    private static long RediscoverGap(bool force) => force ? RediscoverForceGapMs : RediscoverMinIntervalMs;
    private static readonly TimeSpan RediscoverWindow = TimeSpan.FromMilliseconds(1200);

    public string DidPrefix => Prefix;

    /// <summary>
    /// 把缓存里记过的美的设备地址记下来：启动后设备还没被广播扫到、或缓存里 IP 还能连上时，
    /// 控制 / 读取按这个地址单播补扫一次，不用等下一轮 5 分钟扫描。
    /// </summary>
    public void SeedCachedDevices(IEnumerable<ThirdPartyDeviceCache.Entry> cached)
    {
        foreach (var item in cached)
        {
            var device = item.Device;
            if (!string.Equals(device.Brand, "midea", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(device.Ip) || !long.TryParse(device.Id, out var id)) continue;
            _knownHosts[id] = device.Ip;
        }
    }

    /// <summary>确保设备表里有这台设备：缓存里恢复的设备在控制前可按需补扫；返回是否已找到。</summary>
    public async Task<bool> EnsureDiscoveredAsync(string deviceId, CancellationToken ct)
        => await EnsureEntryAsync(deviceId, force: true, ct) != null;

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get
        {
            // 一次读凭据文件即可：每读一台都解一遍 DPAPI 太浪费。
            // 云端档案（真实型号 / 图片）跟密钥存在同一张表里，这里一次解出来一起用。
            var map = ThirdPartyCredentialStore.Load("midea");
            var keys = CloudKeysFrom(map);
            var owned = CloudOwnedIdsFrom(map);
            return _entries.Values
                .OrderBy(e => e.Info.Name, StringComparer.Ordinal)
                .Select(e =>
                {
                    var catalog = MideaDeviceCatalog.Of(e.Info.DeviceType);
                    // 只识别品类的电器不发任何报文：V3 没授权 token 也照样列出来
                    var controllable = catalog.Support == MideaSupport.ReadOnly || CanControl(e.Info, keys);
                    var id = e.Info.DeviceId.ToString();
                    var cloudName = MapOf(map, "name", e.Info.DeviceId);
                    var room = MapOf(map, "room", e.Info.DeviceId);
                    return new ThirdPartyDevice
                    {
                        Brand = "midea",
                        Id = id,
                        // 美居里给设备起的名字（客厅空调）比「美的空调 0033」好认，登录后优先用它
                        Name = !string.IsNullOrWhiteSpace(cloudName) ? cloudName : FriendlyName(e.Info),
                        Model = catalog.TypeName,
                        TypeName = catalog.TypeName,
                        Category = catalog.Category,
                        Ip = e.Info.Ip,
                        Port = e.Info.Port,
                        Firmware = $"v{e.Info.Version}",
                        Cipher = e.Info.Version == 3 ? "v3(AES-256-CBC)" : $"v{e.Info.Version}",
                        Controllable = controllable,
                        Note = catalog.Support == MideaSupport.ReadOnly
                            ? "仅识别品类"
                            : e.Info.Version == 3 && !CanControl(e.Info, keys) ? "需登录美居" : "",
                        MarketModel = MapOf(map, "model", e.Info.DeviceId),
                        CloudName = cloudName,
                        RoomName = room,
                        CloudOwned = owned.Contains(id),
                        IconUrl = MapOf(map, "pic", e.Info.DeviceId),
                    };
                })
                .ToList();
        }
    }


    // 美的只在详情里手动点「AI 优化」时生成，不在扫描阶段批量消耗模型调用
    public bool WantsAiPanel(ThirdPartyDevice device) => false;

    public string? AiPanelUnavailableReason(ThirdPartyDevice device)
    {
        if (!long.TryParse(device.Id, out var id) || !_entries.TryGetValue(id, out var entry))
            return "还没读取到这台设备的协议字段，稍后再试";
        var catalog = MideaDeviceCatalog.Of(entry.Info.DeviceType);
        var isAc = string.Equals(catalog.Category, "air-conditioner", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(catalog.Category, "ac", StringComparison.OrdinalIgnoreCase);
        if (isAc)
            return catalog.Support == MideaSupport.ReadOnly ? "这个美的品类暂未接入可优化的协议字段" : null;
        if (catalog.Support == MideaSupport.Appliance
            && MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) is not null)
            return null;
        return "这个美的品类暂未接入可优化的协议字段";
    }

    public ThirdPartyProtocolSheet? BuildAiSheet(ThirdPartyDevice device)
    {
        if (!long.TryParse(device.Id, out var id) || !_entries.TryGetValue(id, out var entry)) return null;
        var catalog = MideaDeviceCatalog.Of(entry.Info.DeviceType);
        var isAc = string.Equals(catalog.Category, "air-conditioner", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(catalog.Category, "ac", StringComparison.OrdinalIgnoreCase);
        if (isAc && catalog.Support != MideaSupport.ReadOnly)
        {
            return ThirdPartyStandardAiPanels.Ac(
                device,
                "midea",
                ThirdPartyProjection.BrandLabel("midea"),
                ThirdPartyProjection.BuildAcSchema("midea"),
                includeIndoorTemp: true,
                includeMideaExtras: true,
                entry.Snapshot);
        }
        if (catalog.Support == MideaSupport.Appliance
            && MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) is not null)
        {
            return ThirdPartyStandardAiPanels.Appliance(
                device, ThirdPartyProjection.BrandLabel("midea"), entry.Snapshot);
        }
        return null;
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

    /// <summary>净饮设备（0xED）的本地合成规格；不是净饮设备或还没读到状态时返回 null。</summary>
    public DeviceSpec? WaterSpecFor(string deviceId) =>
        IsWaterPurifier(deviceId) && TryGetEntry(deviceId, out var entry)
            ? MideaWaterSpec.SpecFor(entry.Subtype)
            : null;

    public bool IsWaterPurifier(string deviceId) =>
        TryGetEntry(deviceId, out var entry)
        && entry.Info.DeviceType == (int)MideaDeviceType.WaterPurifier;

    public bool HasAiPanel(ThirdPartyDevice device) => _aiSpecs.ContainsKey(device.Id);

    public void ResetAiPanels() => _aiSpecs.Clear();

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

    /// <summary>V3 的 token / key：优先取凭据库里按设备号存的首选一对；没有就返回 null。</summary>
    public static (byte[]? Token, byte[]? Key) CloudKeyOf(long deviceId)
    {
        var keys = CloudKeys();
        return keys.TryGetValue(deviceId, out var pair) ? pair : (null, null);
    }

    /// <summary>
    /// 这台 V3 设备的全部候选密钥（首选云密钥在前，公共密钥对永远兜底在后）。
    /// 美居云端按两种 udpid 可能下发两对、甚至只对得上公共密钥对，握手失败时要逐对再试，
    /// 只拿第一对会让部分洗衣机 / 干衣机一直握手失败，界面上永远显示离线。
    /// </summary>
    public static List<(byte[] Token, byte[] Key)> CloudKeyCandidates(long deviceId)
    {
        var map = ThirdPartyCredentialStore.Load("midea");
        var list = new List<(byte[] Token, byte[] Key)>();
        void Add(string tokenHex, string keyHex)
        {
            var token = MideaCrypto.FromHex(tokenHex);
            var key = MideaCrypto.FromHex(keyHex);
            if (token.Length == 0 || key.Length == 0) return;
            foreach (var existing in list)
                if (existing.Token.AsSpan().SequenceEqual(token) && existing.Key.AsSpan().SequenceEqual(key))
                    return;
            list.Add((token, key));
        }

        if (map.TryGetValue($"token:{deviceId}", out var primaryToken)
            && map.TryGetValue($"key:{deviceId}", out var primaryKey))
            Add(primaryToken, primaryKey);
        if (map.TryGetValue($"cand:{deviceId}", out var cand))
        {
            foreach (var item in cand.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var sep = item.IndexOf('|');
                if (sep > 0) Add(item[..sep], item[(sep + 1)..]);
            }
        }
        var (defaultToken, defaultKey) = MideaCloudClient.DefaultPair();
        Add(MideaCrypto.ToHex(defaultToken), MideaCrypto.ToHex(defaultKey));
        return list;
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

    /// <summary>
    /// 美居账号档案里的设备号集合：登录后拉到过档案的设备就是这张账号下的自己的设备，
    /// 局域网里扫到的邻居 / 同层设备不会出现在档案里，用它自动认领、不用用户手动挑。
    /// </summary>
    public static HashSet<string> CloudOwnedIds()
        => CloudOwnedIdsFrom(ThirdPartyCredentialStore.Load("midea"));

    private static HashSet<string> CloudOwnedIdsFrom(Dictionary<string, string> map)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in map)
        {
            if (key.StartsWith("owned:", StringComparison.Ordinal)) ids.Add(key[6..]);
            else if (key.StartsWith("model:", StringComparison.Ordinal)) ids.Add(key[6..]);
            else if (key.StartsWith("room:", StringComparison.Ordinal)) ids.Add(key[5..]);
            else if (key.StartsWith("name:", StringComparison.Ordinal)) ids.Add(key[5..]);
        }
        return ids;
    }


    /// <summary>账号档案里的设备台数（最近一次登录从美居云端拉到的清单条数）。</summary>
    public static int CloudDeviceCount()
    {
        var map = ThirdPartyCredentialStore.Load("midea");
        var count = 0;
        foreach (var (key, _) in map)
            if (key.StartsWith("owned:", StringComparison.Ordinal)) count++;
        return count;
    }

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
        => SaveCloudKeys(deviceId, new[] { (token, key) });

    /// <summary>把一对首选密钥与全部候选一起落盘：<c>token/key</c> 是首选，<c>cand</c> 留作握手失败时逐对重试。</summary>
    private static void SaveCloudKeys(long deviceId, IReadOnlyList<(byte[] Token, byte[] Key)> candidates)
    {
        if (candidates.Count == 0) return;
        var map = ThirdPartyCredentialStore.Load("midea");
        map[$"token:{deviceId}"] = MideaCrypto.ToHex(candidates[0].Token);
        map[$"key:{deviceId}"] = MideaCrypto.ToHex(candidates[0].Key);
        map[$"cand:{deviceId}"] = string.Join(";", candidates.Select(c =>
            $"{MideaCrypto.ToHex(c.Token)}|{MideaCrypto.ToHex(c.Key)}"));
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
                var candidates = await cloud.GetTokenCandidatesAsync(entry.Info.DeviceId, ct);
                if (candidates.Count == 0)
                {
                    detail = "云端没有返回密钥";
                    continue;
                }
                SaveCloudKeys(entry.Info.DeviceId, candidates);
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

        var map = ThirdPartyCredentialStore.Load("midea");
        ClearCatalog(map);
        if (list.Count == 0)
        {
            // 账号下确实一台都没有：旧档案不能留着，否则换账号后还挂着上一张账号的型号
            ThirdPartyCredentialStore.Save("midea", map);
            return;
        }

        foreach (var appliance in list)
        {
            var id = appliance.ApplianceCode;
            // owned 标记 = 这张美居账号名下确实有这台设备，局域网扫到即自动认领
            map[$"owned:{id}"] = "1";
            if (!string.IsNullOrWhiteSpace(appliance.Name))
                map[$"name:{id}"] = appliance.Name.Trim();

            if (!string.IsNullOrWhiteSpace(appliance.ProductModel))
                map[$"model:{id}"] = appliance.ProductModel;

            if (!string.IsNullOrWhiteSpace(appliance.RoomName))
                map[$"room:{id}"] = appliance.RoomName;

            if (!string.IsNullOrWhiteSpace(appliance.ImageUrl))
                map[$"pic:{id}"] = appliance.ImageUrl!;
        }
        ThirdPartyCredentialStore.Save("midea", map);

        var withModel = list.Count(a => !string.IsNullOrWhiteSpace(a.ProductModel));
        DesktopLog.Write($"midea catalog: devices={list.Count} model={withModel} image={list.Count(a => a.ImageUrl != null)}");
    }

    /// <summary>档案类字段整组清掉（换账号 / 账号里删过设备时旧档案不能残留），密钥与接入选择不动。</summary>
    private static void ClearCatalog(Dictionary<string, string> map)
    {
        var stale = map.Keys.Where(k =>
            k.StartsWith("owned:", StringComparison.Ordinal)
            || k.StartsWith("name:", StringComparison.Ordinal)
            || k.StartsWith("model:", StringComparison.Ordinal)
            || k.StartsWith("room:", StringComparison.Ordinal)
            || k.StartsWith("pic:", StringComparison.Ordinal)).ToList();
        foreach (var key in stale) map.Remove(key);
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        int foundCount;
        await _scanGate.WaitAsync(ct);
        try
        {
            var found = await MideaDiscovery.ScanAsync(TimeSpan.FromSeconds(3), ManualHosts(), ct);
            ApplyScanResults(found);
            foundCount = found.Count;
        }
        finally
        {
            _scanGate.Release();
        }
        // 扫到还没密钥的 v3 设备就自动用本机已登录的美居账号换一次密钥：登录一次就够，不用再回设置页手动授权
        await AutoAuthorizeMissingV3Async(ct);
        return foundCount;
    }

    private void ApplyScanResults(IReadOnlyList<MideaScanResult> found)
    {
        foreach (var hit in found)
        {
            _knownHosts[hit.DeviceId] = hit.Ip;
            if (_entries.TryGetValue(hit.DeviceId, out var existing))
            {
                if (existing.Info != hit)
                {
                    // IP 会变：地址换了旧连接必然失效，直接丢掉重连
                    if (existing.Info.Ip != hit.Ip || existing.Info.Port != hit.Port)
                    {
                        existing.Client?.Dispose();
                        existing.Client = null;
                    }
                    existing.Info = hit;
                }
            }
            else
            {
                _entries.TryAdd(hit.DeviceId, new Entry { Info = hit });
            }
        }
    }

    /// <summary>
    /// 缓存里恢复出来的设备在本次启动还没被广播扫到（刚启动、设备休眠 / 刚通电、IP 变了）时，
    /// 按上次地址 + 手工 IP 单播补扫一次；扫到就放进设备表，扫不到返回 null。
    /// <paramref name="force"/> 为用户指令触发（每次点击都补扫），读轮询受节流保护。
    /// </summary>
    private async Task<Entry?> EnsureEntryAsync(string deviceId, bool force, CancellationToken ct)
    {
        if (TryGetEntry(deviceId, out var entry)) return entry;
        var raw = deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceId[Prefix.Length..]
            : deviceId;
        if (!long.TryParse(raw, out var id)) return null;

        var now = Environment.TickCount64;
        if (_lastRediscoverAt.TryGetValue(id, out var last) && now - last < RediscoverGap(force))
            return null;

        try
        {
            await _scanGate.WaitAsync(ct);
            try
            {
                if (_entries.TryGetValue(id, out entry)) return entry;
                var current = Environment.TickCount64;
                if (_lastRediscoverAt.TryGetValue(id, out var lastAt) && current - lastAt < RediscoverGap(force))
                    return null;
                _lastRediscoverAt[id] = current;

                var hosts = new List<string>(ManualHosts());
                if (_knownHosts.TryGetValue(id, out var knownIp) && !string.IsNullOrWhiteSpace(knownIp))
                    hosts.Insert(0, knownIp);
                // 只等这一台的回包：收到就返回（同网段一般几十毫秒），不用白等满 1.2 秒窗口
                var found = await MideaDiscovery.ScanAsync(RediscoverWindow, hosts, ct, stopOnDeviceId: id);
                ApplyScanResults(found);
            }
            finally
            {
                _scanGate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 补扫失败（网卡没就绪 / 无回包）按未发现处理，由调用方给离线原因
            DesktopLog.Write($"midea rediscover: device={id}: {ex.Message}");
        }
        return _entries.TryGetValue(id, out entry) ? entry : null;
    }

    /// <summary>
    /// 已登录过美居（本机存着账号密码）时，自动给新扫到但还没密钥的 v3 设备补授权。
    /// 没有待补的设备不碰云端，不拖慢平时扫描。
    /// </summary>
    private async Task AutoAuthorizeMissingV3Async(CancellationToken ct)
    {
        if (!HasMissingV3Authorization()) return;
        await _cloudAuthGate.WaitAsync(ct);
        try
        {
            if (!HasMissingV3Authorization()) return;
            var map = ThirdPartyCredentialStore.Load("midea");
            if (!map.TryGetValue("account", out var account) || string.IsNullOrWhiteSpace(account)) return;
            if (!map.TryGetValue("password", out var password) || string.IsNullOrWhiteSpace(password)) return;

            using var cloud = new MideaCloudClient();
            try
            {
                await cloud.LoginAsync(account, password, ct);
            }
            catch (Exception ex) when (ex is MideaCloudException or TimeoutException)
            {
                DesktopLog.Write($"midea auto auth: login failed: {ex.Message}");
                return;
            }

            foreach (var entry in _entries.Values.Where(NeedsV3Authorization).ToList())
            {
                try
                {
                    var candidates = await cloud.GetTokenCandidatesAsync(entry.Info.DeviceId, ct);
                    if (candidates.Count == 0) continue;
                    SaveCloudKeys(entry.Info.DeviceId, candidates);
                    entry.Client?.Dispose();
                    entry.Client = null;
                    entry.Failures = 0;
                    DesktopLog.Write($"midea auto auth: device={entry.Info.DeviceId} ok");
                }
                catch (Exception ex) when (ex is MideaCloudException or TimeoutException)
                {
                    DesktopLog.Write($"midea auto auth: device={entry.Info.DeviceId}: {ex.Message}");
                }
            }
        }
        finally
        {
            _cloudAuthGate.Release();
        }
    }

    private bool HasMissingV3Authorization() => _entries.Values.Any(NeedsV3Authorization);

    private static bool NeedsV3Authorization(Entry entry) =>
        entry.Info.Version == 3
        && MideaDeviceCatalog.Of(entry.Info.DeviceType).Support != MideaSupport.ReadOnly
        && !CanControl(entry.Info);

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
        {
            // 缓存里还挂着、本轮却还没扫到：先补扫一次；仍然找不到就按离线算，别让卡片假装在线还能点
            entry = await EnsureEntryAsync(deviceId, force: false, ct);
            if (entry == null)
            {
                var missId = long.TryParse(deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                    ? deviceId[Prefix.Length..] : deviceId, out var parsed) ? parsed : 0;
                if (missId > 0)
                {
                    var now = Environment.TickCount64;
                    if (!_lastReadFailLog.TryGetValue(missId, out var lastMiss) || now - lastMiss >= 60_000)
                    {
                        _lastReadFailLog[missId] = now;
                        _knownHosts.TryGetValue(missId, out var known);
                        DesktopLog.Write($"midea read fail: device={missId} 局域网未发现（上次地址 {known ?? "无"}，可能已换 IP 或休眠）");
                    }
                }
                return new DeviceSnapshot { Online = false };
            }
        }
        // 只识别品类的电器没有接协议：不发报文、不判离线，卡片上认出是什么就够了
        if (MideaDeviceCatalog.IsIdentificationOnly(entry.Info.DeviceType))
            return entry.Snapshot ??= new DeviceSnapshot { Online = true };
        if (!CanControl(entry.Info))
            throw new MideaProtocolException("这台美的设备是 V3 协议，需要美居账号 token 才能读取状态");

        // 轮询读让位给用户指令：指令正在下发（锁被占）就直接用上一份快照，不排队占着设备
        if (entry.Gate.CurrentCount == 0)
            return entry.Snapshot ?? new DeviceSnapshot { Online = true };

        await entry.Gate.WaitAsync(ct);
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        entry.PollReadCts = pollCts;
        try
        {
            var now = Environment.TickCount64;
            // 电源刚下发后的确认窗口里不认缓存：每次都问一下设备，拿到真实状态
            if (entry.Snapshot != null && now >= entry.ForceFreshUntilMs && now - entry.LastReadAt < MinReadIntervalMs)
                return entry.Snapshot;

            // 空调 / 冰箱 / 家电是三套命令体：按发现回包里的型号码分流。
            // 0xCA 是冰箱不是空调，拿空调 0x41 查询帧去问它永远收不到回包，会被一直判离线
            if (entry.Info.DeviceType == (int)MideaDeviceType.Refrigerator)
                return await ReadFridgeCoreAsync(entry, pollCts.Token);
            if (entry.Info.DeviceType == (int)MideaDeviceType.GasWaterHeater)
                return await ReadWaterHeaterCoreAsync(entry, pollCts.Token);
            if (entry.Info.DeviceType == (int)MideaDeviceType.WaterPurifier)
                return await ReadWaterCoreAsync(entry, pollCts.Token);
            return MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) switch
            {
                MideaApplianceKind.DuplexWasher => await ReadDuplexCoreAsync(entry, pollCts.Token),
                { } kind => await ReadApplianceCoreAsync(entry, kind, pollCts.Token),
                _ => await ReadCoreAsync(entry, pollCts.Token),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 被用户指令掐掉的慢读：断掉这条连接（半截帧不能复用），保留上一份快照，不计离线
            entry.Client?.Dispose();
            entry.Client = null;
            return entry.Snapshot ?? new DeviceSnapshot { Online = true };
        }
        finally
        {
            if (ReferenceEquals(entry.PollReadCts, pollCts)) entry.PollReadCts = null;
            entry.Gate.Release();
        }
    }

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
        {
            // 缓存里恢复的设备还没被扫到（刚启动 / 设备刚醒 / 换了 IP）：按上次地址补扫一次再发
            entry = await EnsureEntryAsync(deviceId, force: true, ct);
            if (entry == null)
                throw new MideaProtocolException("未在局域网发现这台美的设备，可能已离线或休眠，请确认设备通电后重新扫描");
        }
        // 只识别品类的电器没有控制协议：明确说不支持，不能掉进空调分支瞎发 0x40 报文
        var catalog = MideaDeviceCatalog.Of(entry.Info.DeviceType);
        if (catalog.Support == MideaSupport.ReadOnly)
            throw new NotSupportedException($"{catalog.TypeName}暂不支持远程控制，当前仅识别设备类型");
        if (!CanControl(entry.Info))
            throw new MideaProtocolException("这台美的设备是 V3 协议，需要美居账号 token 才能控制");

        // 正在跑的那次轮询读先让位：掐掉它立刻释放设备锁，点击不用排在慢读后面
        entry.PollReadCts?.Cancel();

        await entry.Gate.WaitAsync(ct);
        try
        {
            if (entry.Info.DeviceType == (int)MideaDeviceType.GasWaterHeater)
            {
                await WriteWaterHeaterCoreAsync(entry, command, ct);
                entry.Failures = 0; // 指令已成功送达：此前偶发回读失败不应累计成离线
                return;
            }
            if (entry.Info.DeviceType == (int)MideaDeviceType.WaterPurifier)
            {
                await WriteWaterCoreAsync(entry, command, ct);
                entry.Failures = 0;
                return;
            }
            if (MideaApplianceKindOf.FromDeviceType(entry.Info.DeviceType) is { } kind)
            {
                try
                {
                    await WriteApplianceCoreAsync(entry, kind, command, ct);
                }
                catch
                {
                    // 没等到回包不等于设备没执行（刚通电时控制回包可能超时 / 丢）：别让失败前的旧快照顶着，
                    // 接下来几秒读路径不认缓存，每次都问设备真实状态，免得设备已经开着、界面还停在关着
                    if (command.Kind is ThirdPartyCommandKind.Power or ThirdPartyCommandKind.Start or ThirdPartyCommandKind.StartParams)
                    {
                        entry.LastReadAt = 0;
                        entry.ForceFreshUntilMs = Environment.TickCount64
                            + (command.Kind == ThirdPartyCommandKind.Power ? PowerConfirmWindowMs : StartFreshWindowMs);
                    }
                    throw;
                }
                entry.Failures = 0; // 指令已成功送达：此前偶发回读失败不应累计成离线
                return;
            }
            if (entry.Info.DeviceType == (int)MideaDeviceType.Refrigerator)
                throw new NotSupportedException("美的冰箱暂不支持远程控制，当前只展示状态");

            // 控制报文是全量状态：手头没有近 30 秒的缓存状态时才先读一次，读不到就别下发（避免把没动的字段写成 0）
            if (entry.State is null || Environment.TickCount64 - entry.LastReadAt >= MinReadIntervalMs)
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
                case ThirdPartyCommandKind.AcEco:
                    state.Eco = command.Value >= 0.5;
                    break;
                case ThirdPartyCommandKind.AcTurbo:
                    state.Turbo = command.Value >= 0.5;
                    break;
                case ThirdPartyCommandKind.AcSleep:
                    state.Sleep = command.Value >= 0.5;
                    break;
                case ThirdPartyCommandKind.AcFollowMe:
                    state.FollowMe = command.Value >= 0.5;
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

    /// <summary>
    /// 复式洗衣机（0xD9，如美的可爱多三筒）读状态：大筒、小筒、干衣筒各发一帧查询。
    /// 大筒是界面主状态，读不到算失败；另两个桶读不到时沿用上一次读到的状态（首次则占位），
    /// 保证界面始终能选三个桶。
    /// </summary>
    private async Task<DeviceSnapshot> ReadDuplexCoreAsync(Entry entry, CancellationToken ct, bool force = false)
    {
        try
        {
            entry.Client ??= await ConnectDuplexAsync(entry, ct);
            var client = entry.Client;

            var mainFields = await QueryDuplexBucketAsync(client, MideaDuplexBucket.MainWasher, required: true, ct)
                ?? throw new MideaProtocolException("复式洗衣机状态回包解析失败");
            var states = new Dictionary<MideaDuplexBucket, MideaDuplexBucketState>
            {
                [MideaDuplexBucket.MainWasher] = MideaDuplexCommand.ParseBucketState(MideaDuplexBucket.MainWasher, mainFields),
            };
            foreach (var bucket in new[] { MideaDuplexBucket.SmallWasher, MideaDuplexBucket.Dryer })
            {
                var fields = await QueryDuplexBucketAsync(client, bucket, required: false, ct);
                if (fields != null) states[bucket] = MideaDuplexCommand.ParseBucketState(bucket, fields);
            }
            // 小筒 / 干衣筒这一拍没回：沿用上一拍，别让桶选择闪空
            if (entry.DuplexStates is { } previous)
                foreach (var (bucket, state) in previous)
                    states.TryAdd(bucket, state);
            foreach (var bucket in new[] { MideaDuplexBucket.SmallWasher, MideaDuplexBucket.Dryer })
                states.TryAdd(bucket, DuplexPlaceholder(bucket));
            entry.DuplexStates = states;
            entry.Appliance = DuplexMainState(states[MideaDuplexBucket.MainWasher]);
            entry.Snapshot = DuplexSnapshot(entry);
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            entry.Failures++;
            LogReadFailure(entry, ex);
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重新连一次，别每一拍都去撞一台连不上的设备
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            // 偶发丢包保留上一份快照；启动后第一拍失败也先不判死，连续失败两次才判离线
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    /// <summary>
    /// 查一个桶并等对应的回包：设备可能插播别的桶的状态上报，所以按桶类型核对，最多再多读两帧。
    /// 非必需桶超时 / 回包不对时返回 null，不拖垮整次读取。
    /// </summary>
    private static async Task<Dictionary<byte, byte[]>?> QueryDuplexBucketAsync(
        MideaClient client, MideaDuplexBucket bucket, bool required, CancellationToken ct)
    {
        var frame = MideaDuplexCommand.BuildQuery(bucket);
        try
        {
            var reply = await client.SendFrameAsync(frame, $"duplex-query-{bucket.ToString().ToLowerInvariant()}", ct);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (MideaDuplexCommand.TryParseReply(reply, out _, out var replyBucket, out var fields)
                    && replyBucket == bucket)
                    return fields;
                reply = await client.ReadFrameAsync(ct);
            }
        }
        catch (Exception ex) when (!required && (ex is TimeoutException || ex is MideaProtocolException))
        {
            return null;
        }
        if (required) throw new MideaProtocolException($"复式洗衣机 {bucket} 状态回包解析失败");
        return null;
    }

    /// <summary>复式洗衣机连接：协议脚本组帧写死协议版本 0，不需要（也不依赖）0xA0 学版本。</summary>
    private static async Task<MideaClient> ConnectDuplexAsync(Entry entry, CancellationToken ct)
        => await ConnectWithCandidatesAsync(entry.Info, ct);

    private static readonly MideaDuplexBucket[] DuplexBucketOrder =
    {
        MideaDuplexBucket.MainWasher, MideaDuplexBucket.SmallWasher, MideaDuplexBucket.Dryer,
    };

    private static string DuplexBucketName(MideaDuplexBucket bucket) => bucket switch
    {
        MideaDuplexBucket.SmallWasher => "小筒",
        MideaDuplexBucket.Dryer => "干衣筒",
        _ => "大筒",
    };

    private static MideaDuplexBucketState DuplexPlaceholder(MideaDuplexBucket bucket) => new()
    {
        Bucket = bucket,
        StatusText = "待机",
        Location = MideaDuplexCommand.LocationOf(bucket),
    };

    private static MideaDuplexBucketState DuplexStateOf(Entry entry, MideaDuplexBucket bucket)
    {
        if (entry.DuplexStates != null && entry.DuplexStates.TryGetValue(bucket, out var state)) return state;
        entry.DuplexStates ??= new Dictionary<MideaDuplexBucket, MideaDuplexBucketState>();
        state = DuplexPlaceholder(bucket);
        entry.DuplexStates[bucket] = state;
        return state;
    }

    /// <summary>把单桶解析结果转成旧的 MideaApplianceState（兼容只读这条链路的代码与 AI 摘要）。</summary>
    private static MideaApplianceState DuplexMainState(MideaDuplexBucketState bucket)
    {
        var state = new MideaApplianceState
        {
            Power = bucket.Power,
            Running = bucket.Running,
            Progress = bucket.Progress,
            RemainingMinutes = bucket.RemainMinutes,
            StatusText = bucket.StatusText,
        };
        if (bucket.Program >= 0) state.Extras["program"] = bucket.Program;
        if (bucket.WaterLevel >= 0) state.Extras["waterLevel"] = bucket.WaterLevel;
        if (bucket.WaterTemp >= 0) state.Extras["waterTemp"] = bucket.WaterTemp;
        if (bucket.Spin >= 0) state.Extras["spin"] = bucket.Spin;
        if (bucket.Intensity >= 0) state.Extras["intensity"] = bucket.Intensity;
        state.Extras["error"] = bucket.Error;
        state.Extras["location"] = bucket.Location;
        state.Extras["runningStatus"] = bucket.RunningStatus;
        return state;
    }

    /// <summary>复式洗衣机快照：顶层是当前选中桶的状态，Drums 带齐三个桶给界面做桶选择。</summary>
    private static DeviceSnapshot DuplexSnapshot(Entry entry)
    {
        var states = entry.DuplexStates ?? new Dictionary<MideaDuplexBucket, MideaDuplexBucketState>();
        if (!states.TryGetValue(entry.DuplexBucket, out var current)) current = DuplexPlaceholder(entry.DuplexBucket);
        var state = DuplexMainState(current);
        var baseSnapshot = ToApplianceSnapshot(state);

        var drums = new List<ApplianceDrumSnapshot>(3);
        foreach (var bucket in DuplexBucketOrder)
        {
            var b = states.TryGetValue(bucket, out var found) ? found : DuplexPlaceholder(bucket);
            var isDryer = bucket == MideaDuplexBucket.Dryer;
            drums.Add(new ApplianceDrumSnapshot
            {
                Bucket = (int)bucket,
                Name = DuplexBucketName(bucket),
                Power = b.Power,
                Running = b.Running,
                Paused = b.Paused,
                Status = b.StatusText,
                RemainingMinutes = b.RemainMinutes,
                Progress = b.Progress,
                Program = b.Program,
                Param1 = isDryer ? b.Intensity : b.WaterTemp,
                Param2 = isDryer ? -1 : b.Spin,
                WaterLevel = isDryer ? -1 : b.WaterLevel,
                HasParam1 = true,
                HasParam2 = !isDryer,
                HasWaterLevel = !isDryer,
            });
        }

        var raw = new Dictionary<string, object?>(baseSnapshot.Raw, StringComparer.Ordinal)
        {
            ["duplex"] = 1,
            ["bucket"] = (int)entry.DuplexBucket,
        };
        return new DeviceSnapshot
        {
            Online = true,
            Power = state.Power,
            Running = state.Running,
            RemainingMinutes = state.RemainingMinutes,
            Status = state.StatusText,
            Raw = raw,
            Drums = drums,
            SelectedBucket = (int)entry.DuplexBucket,
        };
    }

    /// <summary>界面切桶：只切当前作用的桶并重建快照，不额外发报文。</summary>
    public void SelectDuplexBucket(string deviceId, int bucket)
    {
        if (bucket is not ((int)MideaDuplexBucket.MainWasher or (int)MideaDuplexBucket.SmallWasher or (int)MideaDuplexBucket.Dryer))
            return;
        if (!TryGetEntry(deviceId, out var entry)) return;
        var next = (MideaDuplexBucket)bucket;
        if (entry.DuplexBucket == next) return;
        entry.DuplexBucket = next;
        if (entry.DuplexStates != null)
        {
            entry.Appliance = DuplexMainState(DuplexStateOf(entry, next));
            entry.Snapshot = DuplexSnapshot(entry);
        }
    }

    /// <summary>
    /// 复式洗衣机开关 / 启停 / 按参数启动 / 调参数：全部发往当前选中的桶，
    /// 每帧只带要改的字段 TLV，不带 0xFF 占位。改参数立即下发（和手机 App 选程序即生效一致），
    /// 不再等「启动」一起发。
    /// </summary>
    private async Task WriteDuplexCoreAsync(Entry entry, ThirdPartyCommand command, CancellationToken ct)
    {
        var bucket = entry.DuplexBucket;
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
            {
                var power = command.Value >= 0.5;
                await SendDuplexControlAsync(entry, bucket, "duplex-power", ct,
                    (MideaDuplexCommand.TagPower, (byte)(power ? 1 : 0)));
                var state = DuplexStateOf(entry, bucket);
                state.Power = power;
                if (!power)
                {
                    state.Running = false;
                    state.Paused = false;
                    state.StatusText = "已关机";
                }
                else if (state.StatusText == "已关机" || state.StatusText.Length == 0)
                {
                    state.StatusText = "待机";
                }
                entry.Appliance = DuplexMainState(state);
                entry.Snapshot = DuplexSnapshot(entry);
                break;
            }

            case ThirdPartyCommandKind.Start:
            {
                var start = command.Value >= 0.5;
                var state = DuplexStateOf(entry, bucket);
                var resuming = state.Paused;
                // 暂停后继续只是恢复运行，不顺带重发参数；待机启动时把面板当前参数补发一遍
                if (start && !resuming)
                {
                    var fields = MideaDuplexCommand.ParamFields(bucket, state.Program,
                        bucket == MideaDuplexBucket.Dryer ? state.Intensity : state.WaterTemp,
                        state.Spin, state.WaterLevel);
                    if (fields.Length > 0) await SendDuplexControlAsync(entry, bucket, "duplex-params", ct, fields);
                }
                await SendDuplexControlAsync(entry, bucket, "duplex-start", ct,
                    (MideaDuplexCommand.TagControlStatus, (byte)(start ? 1 : 0)));
                if (start)
                {
                    state.Power = true;
                    state.Running = true;
                    state.Paused = false;
                    state.StatusText = "运行中";
                }
                else
                {
                    state.Running = false;
                    state.Paused = true;
                    state.StatusText = "已暂停";
                }
                entry.Appliance = DuplexMainState(state);
                entry.Snapshot = DuplexSnapshot(entry);
                break;
            }

            case ThirdPartyCommandKind.StartParams:
            {
                var state = DuplexStateOf(entry, bucket);
                var program = command.Mode ?? state.Program;
                var param1 = command.Temperature ?? (bucket == MideaDuplexBucket.Dryer ? state.Intensity : state.WaterTemp);
                var param2 = command.Minutes ?? state.Spin;
                var waterLevel = command.WaterLevel ?? state.WaterLevel;
                var fields = MideaDuplexCommand.ParamFields(bucket, program, param1, param2, waterLevel);
                await SendDuplexControlAsync(entry, bucket, "duplex-start-params", ct, fields);
                await SendDuplexControlAsync(entry, bucket, "duplex-start-control", ct,
                    (MideaDuplexCommand.TagControlStatus, 1));
                ApplyDuplexParamsToBucket(state, bucket, program, param1, param2, waterLevel);
                state.Power = true;
                state.Running = true;
                state.Paused = false;
                state.StatusText = "运行中";
                entry.Appliance = DuplexMainState(state);
                entry.Snapshot = DuplexSnapshot(entry);
                break;
            }

            case ThirdPartyCommandKind.ApplianceParams:
            case ThirdPartyCommandKind.ApplianceProgram:
            case ThirdPartyCommandKind.ApplianceParam1:
            case ThirdPartyCommandKind.ApplianceParam2:
            case ThirdPartyCommandKind.ApplianceWaterLevel:
            {
                await ApplyDuplexParamAsync(entry, bucket, command, ct);
                break;
            }

            default:
                throw new MideaProtocolException($"复式洗衣机不支持的命令：{command.Kind}");
        }
    }

    /// <summary>面板改参数：按当前桶的标签表立即下发，并就地回写最新值（不等 30 秒轮询）。</summary>
    private async Task ApplyDuplexParamAsync(
        Entry entry, MideaDuplexBucket bucket, ThirdPartyCommand command, CancellationToken ct)
    {
        var state = DuplexStateOf(entry, bucket);
        var value = (int)Math.Round(command.Value);
        int? program = null, param1 = null, param2 = null, waterLevel = null;
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.ApplianceParams:
                program = command.Mode;
                param1 = command.Temperature;
                param2 = command.Minutes;
                waterLevel = command.WaterLevel;
                break;
            case ThirdPartyCommandKind.ApplianceProgram:
                program = value;
                break;
            case ThirdPartyCommandKind.ApplianceParam1:
                param1 = value;
                break;
            case ThirdPartyCommandKind.ApplianceParam2:
                param2 = value;
                break;
            case ThirdPartyCommandKind.ApplianceWaterLevel:
                waterLevel = value;
                break;
        }

        var fields = new List<(byte Tag, byte Value)>();
        if (program is { } p) fields.Add((MideaDuplexCommand.TagProgram, (byte)Math.Clamp(p, 0, 255)));
        if (bucket == MideaDuplexBucket.Dryer)
        {
            if (param1 is { } intensity) fields.Add((MideaDuplexCommand.IntensityTag(bucket), (byte)Math.Clamp(intensity, 0, 255)));
        }
        else
        {
            if (param1 is { } temp) fields.Add((MideaDuplexCommand.TemperatureTag(bucket), (byte)Math.Clamp(temp, 0, 255)));
            if (param2 is { } spin) fields.Add((MideaDuplexCommand.SpinTag(bucket), (byte)Math.Clamp(spin, 0, 255)));
            if (waterLevel is { } level) fields.Add((MideaDuplexCommand.WaterLevelTag(bucket), (byte)Math.Clamp(level, 0, 255)));
        }
        if (fields.Count == 0) return;

        await SendDuplexControlAsync(entry, bucket, "duplex-param", ct, fields.ToArray());
        ApplyDuplexParamsToBucket(state, bucket,
            program ?? state.Program,
            param1 ?? (bucket == MideaDuplexBucket.Dryer ? state.Intensity : state.WaterTemp),
            param2 ?? state.Spin,
            waterLevel ?? state.WaterLevel);
        entry.Appliance = DuplexMainState(state);
        entry.Snapshot = DuplexSnapshot(entry);
    }

    private static void ApplyDuplexParamsToBucket(
        MideaDuplexBucketState state, MideaDuplexBucket bucket, int program, int? param1, int? param2, int? waterLevel)
    {
        if (program >= 0) state.Program = program;
        if (bucket == MideaDuplexBucket.Dryer)
        {
            if (param1 is >= 0) state.Intensity = param1.Value;
            return;
        }
        if (param1 is >= 0) state.WaterTemp = param1.Value;
        if (param2 is >= 0) state.Spin = param2.Value;
        if (waterLevel is >= 0) state.WaterLevel = waterLevel.Value;
    }

    private static async Task SendDuplexControlAsync(
        Entry entry, MideaDuplexBucket bucket, string phase, CancellationToken ct,
        params (byte Tag, byte Value)[] fields)
    {
        entry.Client ??= await ConnectDuplexAsync(entry, ct);
        var frame = MideaDuplexCommand.BuildControl(bucket, fields);
        await entry.Client.SendFrameAsync(frame, phase, ct);
    }

    /// <summary>问一次家电状态：连上先学协议版本，再按品类发查询，只解析不写进条目（由调用方决定落下还是继续等）。</summary>
    private async Task<MideaApplianceState> QueryApplianceStateAsync(
        Entry entry, MideaApplianceKind kind, CancellationToken ct)
    {
        entry.Client ??= await ConnectApplianceAsync(entry, ct);

        var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType, MideaFrameType.Query,
            MideaApplianceCommand.QueryBody(kind), entry.ProtocolVersion, appendMessageIdCrc: false);
        var reply = await entry.Client.SendFrameAsync(frame, "appliance-query", ct);

        // 控制指令刚发完时设备可能先吐来上一帧 ACK / 主动上报，不能把它当查询失败把设备判离线；
        // 最多丢几帧，等到真正的状态回包再解析。
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (MideaFrame.TryParseAppliance(reply, out _, out var payload)
                && MideaApplianceCommand.TryParseState(kind, payload, out var parsed))
                return parsed;
            if (attempt == 3) break;
            reply = await entry.Client.ReadFrameAsync(ct);
        }
        throw new MideaProtocolException("状态回包解析失败");
    }

    /// <summary>把读到的家电状态落进条目与快照。</summary>
    private DeviceSnapshot PublishApplianceState(Entry entry, MideaApplianceKind kind, MideaApplianceState state)
    {
        // 回读一律照设备实际报回来的算：不拿目标态盖住真实状态
        entry.Appliance = state;
        entry.Snapshot = ApplianceSnapshot(entry, kind, state);
        entry.LastReadAt = Environment.TickCount64;
        entry.Failures = 0;
        return entry.Snapshot;
    }

    /// <summary>
    /// 启动 / 暂停后等设备真正切到目标运行态（并回读出刚下发的程序）：
    /// 洗衣机点完启动要过一两秒才进运行态，中间几拍状态回包还会先报待机 / 旧程序，
    /// 半路拍的旧状态会把面板与状态卡打回原样。最多等 <see cref="StartSettleMs"/>，等不到就按最后读到的真实状态落定。
    /// </summary>
    private async Task SettleApplianceAfterStartAsync(
        Entry entry, MideaApplianceKind kind, bool expectRunning, int? expectedProgram, CancellationToken ct)
    {
        // 接下来几拍的轮询也不认 30 秒缓存：每次都问设备，读完就能对上
        entry.ForceFreshUntilMs = Environment.TickCount64 + StartFreshWindowMs;
        var deadline = Environment.TickCount64 + StartSettleMs;
        MideaApplianceState? last = null;
        var polls = 0;
        while (true)
        {
            await Task.Delay(StartSettlePollMs, ct);
            polls++;
            try
            {
                var state = await QueryApplianceStateAsync(entry, kind, ct);
                last = state;
                var switched = expectRunning
                    ? state.Running || state.StatusText is "已暂停" or "已完成" or "故障"
                    : !state.Running;
                // 设备可能把某些程序归一成另一个编号：运行态切过去后再多看两拍程序，仍对不上就认运行态
                var programOk = expectedProgram is null
                    || ExtraNullable(state, "program") == expectedProgram || polls >= 4;
                if (switched && programOk)
                {
                    PublishApplianceState(entry, kind, state);
                    return;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
            {
                entry.Client?.Dispose();
                entry.Client = null;
                // 这一拍没读到：下一拍再试，不把已经发出的启停指令当失败
            }
            if (Environment.TickCount64 >= deadline) break;
        }
        if (last != null)
        {
            PublishApplianceState(entry, kind, last);
            return;
        }
        // 一直没读到：别让旧快照顶着 30 秒，下一拍轮询立刻去问设备
        entry.LastReadAt = 0;
    }

    /// <summary>家电（洗衣机 / 干衣机 / 蒸烤箱）读状态：连上先学协议版本，再按品类发查询。</summary>
    private async Task<DeviceSnapshot> ReadApplianceCoreAsync(
        Entry entry, MideaApplianceKind kind, CancellationToken ct, bool force = false, bool countFailure = true)
    {
        try
        {
            var state = await QueryApplianceStateAsync(entry, kind, ct);
            return PublishApplianceState(entry, kind, state);
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            if (!countFailure)
            {
                // 指令后的回读失败只是「这一拍没读到」，不计入离线失败次数、不动快照，也不节流下一拍轮询
                throw;
            }
            entry.Failures++;
            LogReadFailure(entry, ex);
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重新连一次，别每一拍都去撞一台连不上的设备
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            // 偶发丢包保留上一份快照；启动后第一拍失败也先不判死，连续失败两次才判离线
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    /// <summary>家电开关与启动 / 暂停：body 里 0xFF 表示「这项不改」，设备按全量状态理解。</summary>
    private async Task WriteApplianceCoreAsync(
        Entry entry, MideaApplianceKind kind, ThirdPartyCommand command, CancellationToken ct)
    {
        if (kind == MideaApplianceKind.DuplexWasher)
        {
            await WriteDuplexCoreAsync(entry, command, ct);
            return;
        }

        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
            {
                var power = command.Value >= 0.5;
                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                if (kind == MideaApplianceKind.SteamOven && !power
                    && entry.Appliance is { Power: true, StatusCode: 3 or 6 })
                {
                    // 工作中 / 暂停时直接发关机设备不会停火，先发待机（停火）再关机
                    await SendApplianceControlAsync(entry, kind,
                        MideaApplianceCommand.OvenStopBody(), "appliance-stop", ct);
                    await Task.Delay(300, ct);
                }
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaApplianceCommand.PowerFrameType(kind),
                    MideaApplianceCommand.PowerBody(kind, power), entry.ProtocolVersion,
                    appendMessageIdCrc: false);
                await entry.Client.SendFrameAsync(frame, "appliance-power", ct);
                // 指令回包到了就算送达：不在这里再等 350ms 加一次完整状态查询才返回（连点第二下不用排在后面）。
                // 不改写快照里的电源态：设备真实状态由调用方紧接着的回读确认，窗口内读路径不认缓存、每次都问设备
                entry.ForceFreshUntilMs = Environment.TickCount64 + PowerConfirmWindowMs;
                break;
            }

            case ThirdPartyCommandKind.ApplianceParams:
            case ThirdPartyCommandKind.ApplianceProgram:
            case ThirdPartyCommandKind.ApplianceParam1:
            case ThirdPartyCommandKind.ApplianceParam2:
            case ThirdPartyCommandKind.ApplianceWaterLevel:
            {
                // 选程序 / 档位只记在本机，不发指令（设备收一条响一声）；等点启动时和数据一起下发
                StageApplianceParams(entry, command.Kind, command);
                break;
            }

            case ThirdPartyCommandKind.Start:
            {
                if (kind == MideaApplianceKind.SteamOven)
                    throw new MideaProtocolException("蒸烤箱暂不支持启动 / 暂停");

                var start = command.Value >= 0.5;
                var state = await EnsureApplianceStateAsync(entry, kind, ct);
                if (state.WashData.Length < 8)
                    throw new MideaProtocolException("还没有读到洗涤参数，先等一次状态刷新再操作");

                var pending = entry.PendingParams;
                var program = pending?.Program ?? ExtraInt(state, "program", 0);
                var param1 = pending?.Param1 ?? ExtraNullable(state, kind == MideaApplianceKind.Washer ? "waterTemp" : "intensity");
                // 暂停后继续只是恢复运行：参数仅限启动前设置，继续时不能顺手改程序
                var resuming = !state.Running && state.StatusText.Contains("暂停");
                var flushPending = start && pending is not null && !resuming;
                if (flushPending)
                {
                    // 用户先在面板上改了程序 / 档位：先发参数体再发启停（和 DB 一样，不能只发启停把程序丢掉）
                    var paramBody = kind == MideaApplianceKind.Washer
                        ? MideaApplianceCommand.ParamBody(MideaApplianceKind.Washer,
                            pending.Program ?? ExtraNullable(state, "program"),
                            pending.Param1 ?? ExtraNullable(state, "waterTemp"),
                            pending.Param2 ?? ExtraNullable(state, "spin"),
                            pending.WaterLevel ?? ExtraNullable(state, "waterLevel"))
                        : MideaApplianceCommand.ParamBody(MideaApplianceKind.Dryer,
                            pending.Program ?? ExtraNullable(state, "program"),
                            pending.Param1 ?? ExtraNullable(state, "intensity"), null);
                    entry.Client ??= await ConnectApplianceAsync(entry, ct);
                    await SendApplianceControlAsync(entry, kind, paramBody, "appliance-params", ct);
                    await Task.Delay(250, ct);
                }

                byte[] body;
                if (kind == MideaApplianceKind.Washer)
                {
                    var flags = state.WashData.Length > 10 ? state.WashData[10] : (byte)0;
                    body = MideaApplianceCommand.WasherStartBody(start, flags);
                }
                else
                {
                    body = MideaApplianceCommand.DryerStartBody(start, program, param1 ?? DrynessOf(state));
                }

                entry.Client ??= await ConnectApplianceAsync(entry, ct);
                var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
                    MideaFrameType.Control, body, entry.ProtocolVersion, appendMessageIdCrc: false);
                await entry.Client.SendFrameAsync(frame, "appliance-start", ct);
                var expectProgram = flushPending && start ? pending?.Program : null;
                if (flushPending) entry.PendingParams = null;
                await SettleApplianceAfterStartAsync(entry, kind, start, expectProgram, ct);
                break;
            }

            case ThirdPartyCommandKind.StartParams:
            {
                if (kind == MideaApplianceKind.SteamOven)
                    throw new MideaProtocolException("蒸烤箱不支持按洗涤参数启动");

                var state = await EnsureApplianceStateAsync(entry, kind, ct);
                if (state.WashData.Length < 8)
                    throw new MideaProtocolException("还没有读到洗涤参数，先等一次状态刷新");
                if (!state.Power)
                    throw new MideaProtocolException("设备已关机，先开机再启动");

                var pending = entry.PendingParams;
                var program = command.Mode ?? pending?.Program ?? ExtraInt(state, "program", 0);
                entry.Client ??= await ConnectApplianceAsync(entry, ct);

                if (kind == MideaApplianceKind.Washer)
                {
                    // 洗衣机的参数与启停分两帧：先写参数体，再发带当前功能标志位的启停体
                    var paramBody = MideaApplianceCommand.ParamBody(MideaApplianceKind.Washer,
                        program,
                        command.Temperature ?? pending?.Param1 ?? ExtraNullable(state, "waterTemp"),
                        command.Minutes ?? pending?.Param2 ?? ExtraNullable(state, "spin"),
                        command.WaterLevel ?? pending?.WaterLevel ?? ExtraNullable(state, "waterLevel"));
                    await SendApplianceControlAsync(entry, kind, paramBody, "appliance-params", ct);
                    await Task.Delay(250, ct);
                    var flags = state.WashData.Length > 10 ? state.WashData[10] : (byte)0;
                    await SendApplianceControlAsync(entry, kind,
                        MideaApplianceCommand.WasherStartBody(true, flags), "appliance-start-params", ct);
                }
                else
                {
                    var dryness = command.Temperature ?? pending?.Param1 ?? DrynessOf(state);
                    if (dryness is { } d && d is not (2 or 3))
                        throw new MideaProtocolException("干衣机干燥度只支持 2（即穿）/ 3（储藏）");
                    var paramBody = MideaApplianceCommand.ParamBody(MideaApplianceKind.Dryer, program, dryness, null);
                    await SendApplianceControlAsync(entry, kind, paramBody, "appliance-params", ct);
                    await Task.Delay(250, ct);
                    await SendApplianceControlAsync(entry, kind,
                        MideaApplianceCommand.DryerStartBody(true, program, dryness), "appliance-start-params", ct);
                }

                entry.PendingParams = null;
                await SettleApplianceAfterStartAsync(entry, kind, true, program, ct);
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
                    entry.ProtocolVersion, appendMessageIdCrc: false);
                var reply = await entry.Client.SendFrameAsync(frame, "appliance-cook", ct);
                _ = reply;
                await Task.Delay(500, ct);
                await RefreshApplianceAsync(entry, kind, ct);
                if (entry.Appliance is { Running: false })
                {
                    // 有些机型状态更新慢半拍，再等一次再判定
                    await Task.Delay(800, ct);
                    await RefreshApplianceAsync(entry, kind, ct);
                    if (entry.Appliance is { Running: false })
                        throw new MideaProtocolException("设备没有开始烹饪：模式与温度不匹配（纯蒸一般不超过 100℃）");
                }
                break;
            }

            default:
                throw new MideaProtocolException($"家电不支持的命令：{command.Kind}");
        }
    }

    /// <summary>
    /// 面板改参数只记在本机，不发任何报文（设备收到参数指令会响一声）；点启动时由 Start / StartParams
    /// 和启停一起下发。程序、水温 / 干燥度、脱水、水位按命令种类归位。
    /// </summary>
    private static void StageApplianceParams(Entry entry, ThirdPartyCommandKind kind, ThirdPartyCommand command)
    {
        var pending = entry.PendingParams ??= new PendingApplianceParams();
        if (kind == ThirdPartyCommandKind.ApplianceParams)
        {
            if (command.Mode is { } program) pending.Program = program;
            if (command.Temperature is { } param1) pending.Param1 = param1;
            if (command.Minutes is { } param2) pending.Param2 = param2;
            if (command.WaterLevel is { } waterLevel) pending.WaterLevel = waterLevel;
            return;
        }

        var value = (int)Math.Round(command.Value);
        switch (kind)
        {
            case ThirdPartyCommandKind.ApplianceProgram:
                pending.Program = value;
                break;
            case ThirdPartyCommandKind.ApplianceParam1:
                pending.Param1 = value;
                break;
            case ThirdPartyCommandKind.ApplianceParam2:
                pending.Param2 = value;
                break;
            case ThirdPartyCommandKind.ApplianceWaterLevel:
                pending.WaterLevel = value;
                break;
        }
    }

    private async Task<MideaApplianceState> EnsureApplianceStateAsync(
        Entry entry, MideaApplianceKind kind, CancellationToken ct)
    {
        if (entry.Appliance is null)
            await ReadApplianceCoreAsync(entry, kind, ct, force: true);
        return entry.Appliance ?? throw new MideaProtocolException("还没有读到洗涤参数，先等一次状态刷新");
    }

    private static async Task SendApplianceControlAsync(
        Entry entry, MideaApplianceKind kind, byte[] body, string phase, CancellationToken ct)
    {
        entry.Client ??= await ConnectApplianceAsync(entry, ct);
        var frame = MideaFrame.Build((MideaDeviceType)entry.Info.DeviceType,
            MideaFrameType.Control, body, entry.ProtocolVersion, appendMessageIdCrc: false);
        await entry.Client.SendFrameAsync(frame, phase, ct);
    }

    private async Task RefreshApplianceAsync(
        Entry entry, MideaApplianceKind kind, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await ReadApplianceCoreAsync(entry, kind, ct, force: false, countFailure: false);
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
            {
                /* 指令已发出；回读偶发失败留给下一拍轮询校正，不把成功的写当成失败，也不计入离线 */
                if (attempt == 0) await Task.Delay(450, ct);
            }
        }
    }

    private static int? ExtraNullable(MideaApplianceState state, string key) =>
        state.Extras.TryGetValue(key, out var value) && value is int number && number is >= 0 and <= 254
            ? number
            : null;

    private static int ExtraInt(MideaApplianceState state, string key, int fallback) =>
        ExtraNullable(state, key) ?? fallback;

    private static int DrynessOf(MideaApplianceState state) =>
        ExtraNullable(state, "intensity") is 2 or 3 ? ExtraNullable(state, "intensity")!.Value : 2;

    private static DeviceSnapshot ApplianceSnapshot(
        Entry entry, MideaApplianceKind kind, MideaApplianceState state)
    {
        var snapshot = ToApplianceSnapshot(state);
        var data = entry.PendingWashData ?? state.WashData;
        if (data.Length > 0 && snapshot.Raw is Dictionary<string, object?> raw)
            ApplyWashDataToRaw(kind, data, raw);
        if (entry.PendingParams is { } pending && snapshot.Raw is Dictionary<string, object?> raw2)
            ApplyPendingParamsToRaw(kind, pending, raw2);
        return snapshot;
    }

    /// <summary>待启动的程序 / 档位也写回原始字段：面板与调试区显示的值和用户选的一致。</summary>
    private static void ApplyPendingParamsToRaw(
        MideaApplianceKind kind, PendingApplianceParams pending, Dictionary<string, object?> raw)
    {
        if (pending.Program is { } program) raw["program"] = program;
        if (kind == MideaApplianceKind.Dryer)
        {
            if (pending.Param1 is { } dryness) raw["intensity"] = dryness;
            return;
        }
        if (pending.Param1 is { } waterTemp) raw["waterTemp"] = waterTemp;
        if (pending.Param2 is { } spin) raw["spin"] = spin;
        if (pending.WaterLevel is { } waterLevel) raw["waterLevel"] = waterLevel;
    }

    /// <summary>把洗涤参数块里的档位写回原始字段，面板读数与待启动参数保持一致。</summary>
    private static void ApplyWashDataToRaw(
        MideaApplianceKind kind, ReadOnlySpan<byte> data, Dictionary<string, object?> raw)
    {
        if (kind == MideaApplianceKind.DuplexWasher)
        {
            // 复式洗衣机的待下发参数块是 [程序, 水温档, 脱水档, 水位档]，0xFF 表示水位不改
            if (data.Length > 0) raw["program"] = (int)data[0];
            if (data.Length > 1) raw["waterTemp"] = (int)data[1];
            if (data.Length > 2) raw["spin"] = (int)data[2];
            if (data.Length > 3 && data[3] != 0xFF) raw["waterLevel"] = (int)data[3];
            return;
        }
        if (data.Length > 1) raw["program"] = data[1];
        if (kind == MideaApplianceKind.Washer)
        {
            if (data.Length > 2) raw["waterLevel"] = data[2];
            if (data.Length > 4) raw["waterTemp"] = data[4];
            if (data.Length > 5) raw["spin"] = data[5];
        }
        else if (kind == MideaApplianceKind.Dryer)
        {
            if (data.Length > 6) raw["intensity"] = data[6];
            if (data.Length > 7) raw["dryness"] = data[7];
        }
    }

    /// <summary>家电连接：V3 先握手，再学设备自报的协议版本（家电组帧必须用它）。</summary>
    private static async Task<MideaClient> ConnectApplianceAsync(Entry entry, CancellationToken ct)
    {
        var client = await ConnectWithCandidatesAsync(entry.Info, ct);
        try
        {
            await client.LearnProtocolVersionAsync((byte)entry.Info.DeviceType, ct);
            entry.ProtocolVersion = client.ProtocolVersion;
            if (client.Subtype != 0) entry.Subtype = client.Subtype;
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>燃气热水器（0xE3）读状态：先学协议版本，再发 [0x01, 0x01] 查询。</summary>
    private async Task<DeviceSnapshot> ReadWaterHeaterCoreAsync(
        Entry entry, CancellationToken ct, bool force = false, bool countFailure = true)
    {
        try
        {
            entry.Client ??= await ConnectApplianceAsync(entry, ct);

            var frame = MideaFrame.Build(MideaDeviceType.GasWaterHeater, MideaFrameType.Query,
                MideaWaterHeaterCommand.QueryBody(), entry.ProtocolVersion, appendMessageIdCrc: false);
            var reply = await entry.Client.SendFrameAsync(frame, "heater-query", ct);

            // 指令回包 / 主动上报可能先到：最多丢几帧，等到真正的状态报文再解析
            MideaWaterHeaterState? state = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (MideaFrame.TryParseAppliance(reply, out _, out var payload)
                    && MideaWaterHeaterCommand.TryParseState(payload, out var parsed))
                {
                    state = parsed;
                    break;
                }
                if (attempt == 3) break;
                reply = await entry.Client.ReadFrameAsync(ct);
            }
            if (state is null)
                throw new MideaProtocolException("状态回包解析失败");

            entry.WaterHeater = state;
            entry.Snapshot = WaterHeaterSnapshot(state);
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            if (!countFailure)
            {
                // 指令后的回读失败只是「这一拍没读到」，不计入离线失败次数、不动快照
                throw;
            }
            entry.Failures++;
            LogReadFailure(entry, ex);
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重新连一次，别每一拍都去撞一台连不上的设备
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    private static DeviceSnapshot WaterHeaterSnapshot(MideaWaterHeaterState state) => new()
    {
        Online = true,
        Power = state.Power,
        TargetTemp = state.TargetTemp,
        CurrentTemp = state.CurrentTemp,
        Status = state.StatusText,
        Raw = MideaWaterHeaterCommand.ToRaw(state),
    };

    /// <summary>
    /// 净饮设备（0xED）读状态：先学协议版本与子类型，按子类型问一条或三条 body_type，
    /// 各帧字段合并成一份状态。某条查询设备不回（有些机型只认其中一种查询）就断线重连再问下一条，
    /// 只要有一条解析成功就算读到。
    /// </summary>
    private async Task<DeviceSnapshot> ReadWaterCoreAsync(
        Entry entry, CancellationToken ct, bool force = false, bool countFailure = true)
    {
        try
        {
            var state = entry.Water ?? new MideaWaterState();
            var parsed = 0;
            if (entry.Client is null)
            {
                entry.Client = await ConnectApplianceAsync(entry, ct);
                if (entry.Client.Subtype != 0) entry.Subtype = entry.Client.Subtype;
            }
            state.Subtype = entry.Subtype;
            var types = MideaWaterCommand.QueryBodyTypes(entry.Subtype);
            for (var i = 0; i < types.Count; i++)
            {
                var bodyType = types[i];
                var frame = MideaFrame.Build(MideaDeviceType.WaterPurifier, MideaFrameType.Query,
                    MideaWaterCommand.QueryBody(bodyType), entry.ProtocolVersion, appendMessageIdCrc: false);
                try
                {
                    using var qcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    qcts.CancelAfter(i == types.Count - 1 ? 4000 : 2000);
                    var reply = await entry.Client!.SendFrameAsync(frame, $"water-query-{bodyType:X2}", qcts.Token);
                    for (var attempt = 0; attempt < 4; attempt++)
                    {
                        if (MideaFrame.TryParseAppliance(reply, out _, out var payload)
                            && MideaWaterCommand.TryApplyResponse(payload, state))
                        {
                            parsed++;
                            break;
                        }
                        if (attempt == 3) break;
                        reply = await entry.Client.ReadFrameAsync(qcts.Token);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 这一条查询限时内没回包：半截帧不能复用，断开重连再问下一条
                    entry.Client?.Dispose();
                    entry.Client = null;
                }
                catch (TimeoutException)
                {
                    entry.Client?.Dispose();
                    entry.Client = null;
                }
                if (i < types.Count - 1 && entry.Client is null)
                {
                    entry.Client = await ConnectApplianceAsync(entry, ct);
                    if (entry.Client.Subtype != 0) entry.Subtype = entry.Client.Subtype;
                    state.Subtype = entry.Subtype;
                }
            }
            if (parsed == 0) throw new MideaProtocolException("状态回包解析失败");

            entry.Water = state;
            entry.Snapshot = WaterSnapshot(state);
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            if (!countFailure) throw;
            entry.Failures++;
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    private static DeviceSnapshot WaterSnapshot(MideaWaterState state) => new()
    {
        Online = true,
        Power = state.Power,
        Running = state.IsRunning,
        Status = state.StatusText,
        CapabilityText = MideaWaterSpec.CapabilityText(state.Subtype),
        Raw = MideaWaterCommand.ToRaw(state),
    };

    private async Task WriteWaterCoreAsync(Entry entry, ThirdPartyCommand command, CancellationToken ct)
    {
        var on = command.Value >= 0.5;
        byte[] body = command.Kind switch
        {
            ThirdPartyCommandKind.Power => MideaWaterCommand.PowerBody(on),
            ThirdPartyCommandKind.WaterChildLock => MideaWaterCommand.LockBody(on),
            ThirdPartyCommandKind.WaterWash => MideaWaterCommand.WashBody(on),
            ThirdPartyCommandKind.WaterHeat => MideaWaterCommand.HeatBody(on),
            ThirdPartyCommandKind.WaterKeepWarm => MideaWaterCommand.KeepWarmBody(on),
            ThirdPartyCommandKind.WaterTargetTemp => MideaWaterCommand.TargetTempBody(command.Value),
            _ => throw new NotSupportedException($"净饮设备不支持的命令：{command.Kind}"),
        };
        entry.Client ??= await ConnectApplianceAsync(entry, ct);
        if (entry.Client.Subtype != 0) entry.Subtype = entry.Client.Subtype;
        var state = entry.Water ?? new MideaWaterState();
        state.Subtype = entry.Subtype;

        var frame = MideaFrame.Build(MideaDeviceType.WaterPurifier, MideaFrameType.Control,
            body, entry.ProtocolVersion, appendMessageIdCrc: false);
        await entry.Client.SendFrameAsync(frame, "water-control", ct);

        // 先按指令改本地状态让界面立刻响应，再回读校正
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
                state.Power = on;
                break;
            case ThirdPartyCommandKind.WaterChildLock:
                state.ChildLock = on;
                break;
            case ThirdPartyCommandKind.WaterWash:
                state.Wash = on;
                break;
            case ThirdPartyCommandKind.WaterHeat:
                state.Heating = on;
                if (on) state.TargetTemp = 100;
                break;
            case ThirdPartyCommandKind.WaterKeepWarm:
                state.KeepWarm = on;
                break;
            case ThirdPartyCommandKind.WaterTargetTemp:
                state.TargetTemp = (int)Math.Round(Math.Clamp(command.Value, 40, 100));
                state.Heating = true;
                break;
        }
        entry.Water = state;
        entry.Snapshot = WaterSnapshot(state);
        await Task.Delay(350, ct);
        await RefreshWaterAsync(entry, ct);
    }

    private async Task RefreshWaterAsync(Entry entry, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await ReadWaterCoreAsync(entry, ct, force: false, countFailure: false);
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
            {
                /* 指令已发出；回读偶发失败留给下一拍轮询校正，不把成功的写当成失败 */
                if (attempt == 0) await Task.Delay(450, ct);
            }
        }
    }

    /// <summary>燃气热水器开关与参数：开关走 0x01/0x02 单发；其余参数先试新协议 0x14，
    /// 设备不认（超时或回读没生效）再按老协议 0x04 整包补发。</summary>
    private async Task WriteWaterHeaterCoreAsync(Entry entry, ThirdPartyCommand command, CancellationToken ct)
    {
        if (command.Kind == ThirdPartyCommandKind.Power)
        {
            var power = command.Value >= 0.5;
            await SendWaterHeaterControlAsync(entry, MideaWaterHeaterCommand.PowerBody(power), "heater-power", ct);
            if (entry.WaterHeater is { } current)
            {
                current.Power = power;
                entry.Snapshot = WaterHeaterSnapshot(current);
            }
            await Task.Delay(350, ct);
            await RefreshWaterHeaterAsync(entry, ct);
            return;
        }

        var state = await EnsureWaterHeaterStateAsync(entry, ct);
        byte key;
        byte newValue;
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.TargetTemp:
            {
                var target = (int)Math.Round(Math.Clamp(command.Value,
                    MideaWaterHeaterCommand.TempMin, MideaWaterHeaterCommand.TempMax));
                key = MideaWaterHeaterCommand.KeyTargetTemp;
                newValue = (byte)target;
                state.TargetTemp = target;
                break;
            }
            case ThirdPartyCommandKind.HeaterZeroColdWater:
            {
                var on = command.Value >= 0.5;
                key = MideaWaterHeaterCommand.KeyZeroColdWater;
                newValue = (byte)(on ? 1 : 0);
                state.ZeroColdWater = on;
                break;
            }
            case ThirdPartyCommandKind.HeaterZeroColdPulse:
            {
                var on = command.Value >= 0.5;
                key = MideaWaterHeaterCommand.KeyZeroColdPulse;
                newValue = (byte)(on ? 1 : 0);
                state.ZeroColdPulse = on;
                break;
            }
            case ThirdPartyCommandKind.HeaterSmartVolume:
            {
                var on = command.Value >= 0.5;
                key = MideaWaterHeaterCommand.KeySmartVolume;
                newValue = (byte)(on ? 1 : 0);
                state.SmartVolume = on;
                break;
            }
            default:
                throw new MideaProtocolException($"燃气热水器不支持的命令：{command.Kind}");
        }
        entry.Snapshot = WaterHeaterSnapshot(state);

        if (!entry.WaterHeaterLegacy)
        {
            try
            {
                await SendWaterHeaterControlAsync(entry,
                    MideaWaterHeaterCommand.NewSetBody(key, newValue), "heater-set", ct);
                await Task.Delay(350, ct);
                var fresh = await RefreshWaterHeaterAsync(entry, ct);
                if (fresh != null && WaterHeaterApplied(fresh, command.Kind, command.Value)) return;
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
            {
                entry.Client?.Dispose();
                entry.Client = null;
            }
        }

        // 老机型不认新协议：整包带回其余字段补发一次，下次直接走老协议
        await SendWaterHeaterControlAsync(entry,
            MideaWaterHeaterCommand.LegacySetBody(state), "heater-set-legacy", ct);
        entry.WaterHeaterLegacy = true;
        await Task.Delay(350, ct);
        await RefreshWaterHeaterAsync(entry, ct);
    }

    private static bool WaterHeaterApplied(MideaWaterHeaterState fresh, ThirdPartyCommandKind kind, double value) =>
        kind switch
        {
            ThirdPartyCommandKind.TargetTemp => Math.Abs(fresh.TargetTemp - Math.Clamp(value,
                MideaWaterHeaterCommand.TempMin, MideaWaterHeaterCommand.TempMax)) < 1.5,
            ThirdPartyCommandKind.HeaterZeroColdWater => fresh.ZeroColdWater == (value >= 0.5),
            ThirdPartyCommandKind.HeaterZeroColdPulse => fresh.ZeroColdPulse == (value >= 0.5),
            ThirdPartyCommandKind.HeaterSmartVolume => fresh.SmartVolume == (value >= 0.5),
            _ => true,
        };

    private async Task SendWaterHeaterControlAsync(Entry entry, byte[] body, string phase, CancellationToken ct)
    {
        entry.Client ??= await ConnectApplianceAsync(entry, ct);
        var frame = MideaFrame.Build(MideaDeviceType.GasWaterHeater, MideaFrameType.Control,
            body, entry.ProtocolVersion, appendMessageIdCrc: false);
        await entry.Client.SendFrameAsync(frame, phase, ct);
    }

    private async Task<MideaWaterHeaterState> EnsureWaterHeaterStateAsync(Entry entry, CancellationToken ct)
    {
        if (entry.WaterHeater is null)
            await ReadWaterHeaterCoreAsync(entry, ct, force: true);
        return entry.WaterHeater ?? throw new MideaProtocolException("还没有读到热水器状态，先等一次状态刷新再操作");
    }

    private async Task<MideaWaterHeaterState?> RefreshWaterHeaterAsync(Entry entry, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await ReadWaterHeaterCoreAsync(entry, ct, force: false, countFailure: false);
                return entry.WaterHeater;
            }
            catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
            {
                /* 指令已发出；回读偶发失败留给下一拍轮询校正，不把成功的写当成失败 */
                if (attempt == 0) await Task.Delay(450, ct);
            }
        }
        return entry.WaterHeater;
    }

    /// <summary>
    /// 冰箱（0xCA）读状态：先学设备自报的协议版本，再发 body_type 0x00 的查询；
    /// 只读（温度 / 门 / 能耗），不下发控制。
    /// </summary>
    private async Task<DeviceSnapshot> ReadFridgeCoreAsync(Entry entry, CancellationToken ct, bool force = false)
    {
        try
        {
            entry.Client ??= await ConnectApplianceAsync(entry, ct);

            var frame = MideaFrame.Build(MideaDeviceType.Refrigerator, MideaFrameType.Query,
                MideaFridgeCommand.QueryBody(), entry.ProtocolVersion);
            var reply = await entry.Client.SendFrameAsync(frame, "fridge-query", ct);

            if (!MideaFrame.TryParse(reply, out _, out var payload)
                || !MideaFridgeCommand.TryParseState(payload, out var state))
                throw new MideaProtocolException("状态回包解析失败");

            entry.Snapshot = new DeviceSnapshot
            {
                Online = true,
                Status = state.StatusText,
                Raw = MideaFridgeCommand.ToRaw(state),
            };
            entry.LastReadAt = Environment.TickCount64;
            entry.Failures = 0;
            return entry.Snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or MideaProtocolException or System.IO.IOException)
        {
            entry.Client?.Dispose();
            entry.Client = null;
            entry.Failures++;
            LogReadFailure(entry, ex);
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重新连一次，别每一拍都去撞一台连不上的设备
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            // 偶发丢包保留上一份快照；启动后第一拍失败也先不判死，连续失败两次才判离线
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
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
            LogReadFailure(entry, ex);
            // 失败也按最小读取间隔节流：离线后每隔 30 秒才重新连一次，别每一拍都去撞一台连不上的设备
            entry.LastReadAt = Environment.TickCount64;
            if (force) throw;
            // 偶发丢包保留上一份快照；启动后第一拍失败也先不判死，连续失败两次才判离线
            if (entry.Failures < 2)
            {
                if (entry.Snapshot != null) return entry.Snapshot;
                entry.Snapshot = new DeviceSnapshot { Online = true };
                return entry.Snapshot;
            }
            var offline = new DeviceSnapshot { Online = false };
            entry.Snapshot = offline;
            return offline;
        }
    }

    private static async Task<MideaClient> ConnectAsync(MideaScanResult info, CancellationToken ct)
        => await ConnectWithCandidatesAsync(info, ct);

    private static readonly SemaphoreSlim CloudKeyRefreshGate = new(1, 1);
    private static readonly ConcurrentDictionary<long, long> LastCloudKeyRefresh = new();

    /// <summary>
    /// V3 连接：云端按两种 udpid 可能下发多对密钥，设备只认其中一对；
    /// 逐对握手，哪对通过就用哪对并提到首选；全部不匹配时（老版本只存过一对）用已登录的美居账号重取一次。
    /// </summary>
    private static async Task<MideaClient> ConnectWithCandidatesAsync(MideaScanResult info, CancellationToken ct)
    {
        if (info.Version != 3)
            return await MideaClient.ConnectAsync(info, null, null, ct);

        var candidates = CloudKeyCandidates(info.DeviceId);
        var client = await TryCandidatesAsync(info, candidates, ct);
        if (client != null) return client;

        if (await RefreshCloudKeysAsync(info.DeviceId, ct))
        {
            client = await TryCandidatesAsync(info, CloudKeyCandidates(info.DeviceId), ct);
            if (client != null) return client;
        }
        throw new MideaProtocolException("V3 握手校验失败：token / key 与设备不匹配");
    }

    private static async Task<MideaClient?> TryCandidatesAsync(
        MideaScanResult info, IReadOnlyList<(byte[] Token, byte[] Key)> candidates, CancellationToken ct)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var (token, key) = candidates[i];
            try
            {
                var client = await MideaClient.ConnectAsync(info, token, key, ct);
                if (i > 0)
                {
                    var ordered = new List<(byte[] Token, byte[] Key)>(candidates.Count) { candidates[i] };
                    for (var j = 0; j < candidates.Count; j++)
                        if (j != i) ordered.Add(candidates[j]);
                    SaveCloudKeys(info.DeviceId, ordered);
                    DesktopLog.Write($"midea key: device={info.DeviceId} switched to candidate #{i}");
                }
                return client;
            }
            catch (Exception ex) when (IsCandidateMismatch(ex))
            {
                DesktopLog.Write($"midea key: device={info.DeviceId} candidate #{i} mismatch: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>握手失败（密钥对不上 / 握手中断）才换下一对；TCP 连不上换密钥也没用，直接抛。</summary>
    private static bool IsCandidateMismatch(Exception ex) =>
        ex is MideaProtocolException or TimeoutException
        && !ex.Message.StartsWith("连接 ", StringComparison.Ordinal);

    /// <summary>
    /// 候选密钥都不认时，用本机存的美居账号重新取一次候选（同一台设备 10 分钟内只试一次，避免反复登录）。
    /// </summary>
    private static async Task<bool> RefreshCloudKeysAsync(long deviceId, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (LastCloudKeyRefresh.TryGetValue(deviceId, out var last) && now - last < 10 * 60_000) return false;
        if (!await CloudKeyRefreshGate.WaitAsync(0, ct)) return false;
        try
        {
            if (LastCloudKeyRefresh.TryGetValue(deviceId, out last) && Environment.TickCount64 - last < 10 * 60_000) return false;
            LastCloudKeyRefresh[deviceId] = Environment.TickCount64;

            var map = ThirdPartyCredentialStore.Load("midea");
            if (!map.TryGetValue("account", out var account) || string.IsNullOrWhiteSpace(account)) return false;
            if (!map.TryGetValue("password", out var password) || string.IsNullOrWhiteSpace(password)) return false;

            using var cloud = new MideaCloudClient();
            await cloud.LoginAsync(account, password, ct);
            var fresh = await cloud.GetTokenCandidatesAsync(deviceId, ct);
            if (fresh.Count == 0) return false;
            SaveCloudKeys(deviceId, fresh);
            DesktopLog.Write($"midea key refresh: device={deviceId} candidates={fresh.Count}");
            return true;
        }
        catch (Exception ex) when (ex is MideaCloudException or TimeoutException or IOException)
        {
            DesktopLog.Write($"midea key refresh failed: device={deviceId}: {ex.Message}");
            return false;
        }
        finally
        {
            CloudKeyRefreshGate.Release();
        }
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
        var prefix = MideaDeviceCatalog.Of(info.DeviceType).Prefix;
        if (suffix.Length > 0) return $"{prefix} {suffix}";
        if (string.IsNullOrWhiteSpace(info.Name) || info.Name == "美的设备") return prefix;
        return info.Name;
    }

    /// <summary>伪 spec_type 用的大类：每类型号码由目录表给出，不再默认当空调。</summary>
    public static string CategoryOf(int deviceType) => MideaDeviceCatalog.Of(deviceType).Category;

    public static string DeviceTypeName(int deviceType) => MideaDeviceCatalog.Of(deviceType).TypeName;

    /// <summary>
    /// 旧缓存里的美的设备按当前型号码表重新识别：老版本把不认识的型号记成了「设备 0xNN」，
    /// 新版型号码表补了品类（如 0xD9 复式洗衣机）后不用等重新扫描，启动时顺手改过来。
    /// </summary>
    public static bool RefreshCachedCatalog(ThirdPartyDevice device)
    {
        if (!string.Equals(device.Brand, "midea", StringComparison.OrdinalIgnoreCase)) return false;
        if ((ParseLegacyCode(device.TypeName) ?? ParseLegacyCode(device.Model)) is not { } typeCode) return false;
        var catalog = MideaDeviceCatalog.Of(typeCode);
        if (catalog.Support == MideaSupport.ReadOnly) return false; // 表里仍只是识别品类，缓存没错
        device.Category = catalog.Category;
        device.TypeName = catalog.TypeName;
        device.Model = catalog.TypeName;
        if (device.Note == "仅识别品类") device.Note = "";
        // 旧版把不认识的型号码一律按空调起名（如「美的空调 1134」）：型号码表认出真正品类后把前缀换掉，
        // 云端没给自定义名称（CloudName 为空）时才动；用户在美居起的名字保持原样
        if (string.IsNullOrWhiteSpace(device.CloudName))
        {
            var name = device.Name?.Trim() ?? "";
            var space = name.LastIndexOf(' ');
            if (space > 0 && !name.StartsWith(catalog.Prefix, StringComparison.Ordinal))
            {
                var oldPrefix = name[..space];
                var suffix = name[(space + 1)..].Trim();
                if (suffix.Length > 0
                    && (oldPrefix.StartsWith("美的", StringComparison.Ordinal)
                        || oldPrefix.StartsWith("设备", StringComparison.Ordinal)))
                    device.Name = $"{catalog.Prefix} {suffix}";
            }
        }
        return true;
    }

    private static int? ParseLegacyCode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var at = text.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || at + 2 >= text.Length) return null;
        var hex = text[(at + 2)..];
        var end = 0;
        while (end < hex.Length && Uri.IsHexDigit(hex[end])) end++;
        if (end == 0 || end > 2) return null;
        return int.TryParse(hex[..end], System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out var code) ? code : null;
    }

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
        _cloudAuthGate.Dispose();
    }
}
