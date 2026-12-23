// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.Plugins;
using MiHomeHub.Services.ThirdParty.Ai;
using MiHomeHub.Services.ThirdParty.Gree;
using MiHomeHub.Services.ThirdParty.Haier;
using MiHomeHub.Services.ThirdParty.Midea;
using MiHomeHub.Services.ThirdParty.Roborock;
using MiHomeHub.Services.ThirdParty.Tuya;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方设备的统一入口：品牌客户端在这里注册，界面与米家客户端只认识这一层。
/// <para>
/// 关键决策（调研文档 1.2）：第三方设备<b>不另建模型</b>，而是在内存里投影成
/// <see cref="MijiaDevice"/>——did 带品牌前缀、spec_type 借用米家同品类写法、
/// 空调面板直接注入本地 <see cref="AcControlSchema"/>。这样列表、搜索、排序、拖拽、
/// 卡片、抽屉、场景全部零改动，代价只是语义借用。
/// </para>
/// <para>
/// 写路径由 <see cref="MijiaClient"/> 按 did 前缀分流到这里，读路径由轮询把
/// 第三方设备的键并进同一张 map；两边都不碰云端接口。
/// </para>
/// </summary>
public sealed class ThirdPartyHub
{
    // 静态字段按文本顺序初始化：这张表必须排在 Instance 之前（构造函数里会投影缓存设备并查它）
    private const string IdentificationOnlyPrefix = "支持：仅识别品类（暂未接入状态读取）";

    /// <summary>只识别品类、还没接入读取协议的品类（美的型号码 + 石头洗衣机 / 割草机等）：没有读数，也不给控件。</summary>
    private static readonly HashSet<string> IdentificationOnlyCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "lamp", "bathroom-heater", "dishwasher", "kitchen-cooler", "air-detector", "microwave",
        "steam-oven", "counter-oven", "range-hood", "robot-vacuum", "smart-toilet", "boiler",
        "heat-pump", "air-purifier", "top-washer", "water-heater", "pressure-cooker",
        "water-purifier", "air-circulator", "humidifier", "dehumidifier", "midea-device",
        "washing-machine", "mower", "roborock-device", "haier-device",
    };

    /// <summary>
    /// 局域网零配置发现的品牌：整个广播域里的设备都会回应，扫到的可能是别人家 / 隔壁房间的。
    /// 这些品牌必须用户确认「添加」或由已登录的账号档案自动认领（CloudOwned）才进设备列表。
    /// 内置品牌固定这两家，社区插件按 manifest 的 confirmation 声明动态加入。
    /// </summary>
    private static readonly string[] BuiltinConfirmationBrands = { "gree", "midea" };

    private static readonly HashSet<string> ConfirmationBrands =
        new(BuiltinConfirmationBrands, StringComparer.OrdinalIgnoreCase);

    public static ThirdPartyHub Instance { get; } = new();

    /// <summary>投影设备在线位变化（did 带品牌前缀，true = 恢复在线）：界面据此把卡片挪进 / 挪出离线区。</summary>
    public event Action<string, bool>? ProjectionOnlineChanged;

    /// <summary>石头登录态变化（过期 / 重新登录恢复）：抽屉与设置页据此显示或撤掉「重新授权」提示。</summary>
    public event Action? RoborockAuthChanged;

    // 本地约定的键位（与投影注入的 AcSchema 一致），翻译集中在这里
    private const int PowerSiid = ThirdPartyProjection.PowerSiid;
    private const int PowerPiid = ThirdPartyProjection.PowerPiid;
    private const int ModeSiid = ThirdPartyProjection.ModeSiid;
    private const int ModePiid = ThirdPartyProjection.ModePiid;
    private const int TempSiid = ThirdPartyProjection.TempSiid;
    private const int TempPiid = ThirdPartyProjection.TempPiid;
    private const int FanSiid = ThirdPartyProjection.FanSiid;
    private const int FanPiid = ThirdPartyProjection.FanPiid;

    private readonly List<IThirdPartyProvider> _providers = new();
    private readonly object _lock = new();

    /// <summary>did → 投影出来的设备实例：重扫时复用同一实例，卡片绑定不会断。</summary>
    private readonly Dictionary<string, MijiaDevice> _projections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// did → 本会话最近一次回读得到的在线位：移除后重新接入 / 重建投影时按真实状态起跳，
    /// 不再让新投影默认「在线」闪一下、下一拍又掉回离线。
    /// </summary>
    private readonly Dictionary<string, bool> _lastOnline = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>第三方回读失败日志节流：同一台设备 60 秒内只记一条，免得离线时刷屏。</summary>
    private readonly ConcurrentDictionary<string, long> _lastReadFailLog = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>上次扫到 / 同步到的设备缓存：启动先把卡片铺出来，扫描回来后再用实时结果刷新。</summary>
    private List<ThirdPartyDeviceCache.Entry> _cachedDevices = new();

    /// <summary>米家云端清单里认出来的设备身份（用来隐藏第三方云里同一台设备的重复投影）。</summary>
    private volatile MijiaThirdPartyDedupe.Identity _mijiaIdentity = MijiaThirdPartyDedupe.Identity.Empty;

    private ThirdPartyHub()
    {
        // 品牌顺序决定设置页清单顺序：格力零配置，美的 V2 直连、V3 需 token，
        // 石头要先用石头 App 的邮箱登录一次，之后本地控制不再依赖云端
        _providers.Add(new GreeProvider());
        _providers.Add(new MideaProvider());
        _providers.Add(new RoborockProvider());
        foreach (var roborock in _providers.OfType<RoborockProvider>())
            roborock.AuthStateChanged += () => RoborockAuthChanged?.Invoke();
        // 涂鸦（智能生活 / Tuya Smart）：云端拿清单与功能点，读写走 OpenAPI
        _providers.Add(new TuyaProvider());
        // 海尔：手机号 + 密码（或刷新令牌）走官方云，WebSocket 长连接下发，全品类先接空调
        _providers.Add(new HaierProvider());
        // 社区品牌插件（plugins 目录）：加载失败只跳过自己，不影响内置品牌
        LoadPlugins();

        // 缓存里读回来的设备先投影一遍：首页 / 第三方页首屏直接有卡，不用等局域网扫完
        _cachedDevices = ThirdPartyDeviceCache.Load();
        // 美的设备按上次缓存地址备用：本次启动还没扫到它时，读取 / 控制按需单播补扫
        foreach (var midea in _providers.OfType<MideaProvider>())
            midea.SeedCachedDevices(_cachedDevices);
        if (_cachedDevices.Count > 0)
        {
            // 老缓存里的美的设备按当前型号码表重新识别一遍：新版本补了品类后不用等重新扫描才变过来
            var refreshed = false;
            foreach (var cached in _cachedDevices)
                if (MideaProvider.RefreshCachedCatalog(cached.Device)) refreshed = true;
            if (refreshed) ThirdPartyDeviceCache.Save(_cachedDevices);
            BuildProjection("");
        }
    }

    /// <summary>
    /// 同步米家云端的设备清单：第三方账号同样绑定进米家的设备（如石头通过米家「其他平台」接入）
    /// 会在米家清单和第三方云清单里各出现一次，靠米家这边的身份线索认出同一台，第三方入口不再重复投影。
    /// </summary>
    public void SetMijiaDevices(IEnumerable<MijiaDevice> devices)
    {
        _mijiaIdentity = MijiaThirdPartyDedupe.Build(devices, Handles);
        var shadowed = ShadowedDids();
        if (shadowed.Count == 0) return;
        // 之前已经投影过的重复设备一并摘掉，ProjectionsFor / BuildProjection 不会再把它带回来
        lock (_lock)
        {
            foreach (var did in shadowed) _projections.Remove(did);
        }
    }

    /// <summary>这台第三方 did 是不是已被米家里的同一台设备覆盖（重复的不再上屏）。</summary>
    public bool IsShadowedDuplicate(string? did) =>
        !string.IsNullOrEmpty(did) && Handles(did) && ShadowedDids().Contains(did);

    private HashSet<string> ShadowedDids()
    {
        var identity = _mijiaIdentity;
        if (identity.IsEmpty) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return MijiaThirdPartyDedupe.FindShadowed(RawKnownDevices().Select(x => x.Device), identity);
    }

    /// <summary>全部已知第三方设备（含已被米家同一台设备覆盖的重复项）。</summary>
    private List<(IThirdPartyProvider Provider, ThirdPartyDevice Device)> RawKnownDevices()
    {
        var list = new List<(IThirdPartyProvider, ThirdPartyDevice)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            foreach (var provider in _providers)
            {
                foreach (var device in provider.Devices)
                    if (seen.Add(device.Did)) list.Add((provider, device));
            }
            foreach (var cached in _cachedDevices)
            {
                if (!seen.Add(cached.Device.Did)) continue;
                var provider = ProviderFor(cached.Device.Did);
                if (provider != null) list.Add((provider, cached.Device));
            }
        }
        return list;
    }

    /// <summary>全部已知第三方设备：品牌客户端手里的实时清单优先，缓存里还没被扫回来的接在后面；已被米家同一台设备覆盖的跳过。</summary>
    private List<(IThirdPartyProvider Provider, ThirdPartyDevice Device)> AllKnownDevices()
    {
        var raw = RawKnownDevices();
        var identity = _mijiaIdentity;
        if (identity.IsEmpty) return raw;
        var shadowed = MijiaThirdPartyDedupe.FindShadowed(raw.Select(x => x.Device), identity);
        return shadowed.Count == 0 ? raw : raw.Where(x => !shadowed.Contains(x.Device.Did)).ToList();
    }

    /// <summary>是否配置过任何第三方品牌（目前格力零配置，恒为真）。</summary>
    public bool Enabled => _providers.Count > 0;

    /// <summary>did 是不是第三方设备（写路径分流只认这个）。</summary>
    public bool Handles(string? did) =>
        !string.IsNullOrEmpty(did) && _providers.Any(p => did.StartsWith(p.DidPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>加载 plugins 目录下的社区插件并替换旧的插件提供者；内置品牌不受影响。</summary>
    private void LoadPlugins()
    {
        IReadOnlyList<LoadedPlugin> plugins;
        try
        {
            plugins = PluginRuntime.Reload();
        }
        catch (Exception ex)
        {
            // 插件加载异常不能拖跨内置品牌
            RuntimeDiagnostics.Note($"plugin reload failed: {ex.Message}");
            plugins = Array.Empty<LoadedPlugin>();
        }

        lock (_lock)
        {
            _providers.RemoveAll(p => p is PluginProviderAdapter);
            foreach (var plugin in plugins)
            {
                if (string.IsNullOrEmpty(plugin.Provider.DidPrefix)) continue;
                // 插件前缀与内置品牌冲突时让内置优先，跳过该插件
                if (_providers.Any(p => string.Equals(p.DidPrefix, plugin.Provider.DidPrefix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _providers.Add(plugin.Provider);
            }

            ConfirmationBrands.Clear();
            foreach (var builtin in BuiltinConfirmationBrands) ConfirmationBrands.Add(builtin);
            foreach (var plugin in plugins)
                if (plugin.Confirmation) ConfirmationBrands.Add(plugin.Id);
        }
    }

    /// <summary>卸载全部插件提供者并释放插件程序集（安装 / 更新 / 卸载前调用，释放 dll 文件占用）。</summary>
    public void UnloadPlugins()
    {
        lock (_lock) _providers.RemoveAll(p => p is PluginProviderAdapter);
        PluginRuntime.UnloadAll();
        // 可回收 AssemblyLoadContext 只有在 GC 回收后才真正释放文件句柄，否则 Windows 上旧版本目录删不掉
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// 安装 / 更新 / 卸载插件后重载插件提供者：重新加载程序集、摘掉已不在的插件投影并刷新设备缓存。
    /// 调用方随后重新投影并扫描即可。
    /// </summary>
    public void ReloadPlugins()
    {
        LoadPlugins();
        lock (_lock)
        {
            foreach (var did in _projections.Keys.ToList())
                if (!Handles(did)) _projections.Remove(did);
        }
        RefreshCache();
    }

    /// <summary>扫描全部品牌；单个品牌失败不影响其他品牌，扫完把结果写回本机缓存。</summary>
    public async Task<int> DiscoverAllAsync(CancellationToken ct)
    {
        var total = 0;
        var succeeded = new HashSet<IThirdPartyProvider>();
        foreach (var provider in _providers)
        {
            var discovered = false;
            try
            {
                total += await provider.DiscoverAsync(ct);
                succeeded.Add(provider);
                discovered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 品牌扫描失败（网卡不可用 / 设备休眠）只影响它自己，下一次轮询再扫
            }

            // 扫到设备后统一跑 AI 面板：先把上次手动优化保存的面板恢复回来（不依赖模型配置），
            // 再对本轮扫到且愿意走 AI 的品牌自动补全；缓存命中时不会重复请求模型
            if (provider is IThirdPartyAiPanelSource source && provider.Devices.Count > 0)
            {
                try
                {
                    // 只给已接入的设备处理：待确认 / 被忽略的邻居设备不白耗模型调用
                    var approved = new Ledger();
                    var devices = provider.Devices.Where(approved.IsApproved).ToList();
                    if (devices.Count > 0)
                    {
                        ThirdPartyAiPanelService.RestoreApplied(source, devices);
                        if (discovered)
                            await ThirdPartyAiPanelService.EnhanceAsync(provider, devices, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 单品牌 AI 面板失败只回退到规则面板，下一次扫描再试
                }
            }
        }
        UpdateCache(succeeded);
        return total;
    }

    /// <summary>
    /// 当前已接设备里「需要 AI 生成面板」与「已经套用 AI 面板」的数量：
    /// 接入设置里的生成结果提示与按钮文案用，品牌无关。
    /// </summary>
    public (int Generated, int Eligible) AiPanelSummary()
    {
        var ledger = new Ledger();
        var generated = 0;
        var eligible = 0;
        foreach (var provider in _providers)
        {
            if (provider is not IThirdPartyAiPanelSource source) continue;
            foreach (var device in provider.Devices)
            {
                try
                {
                    if (!ledger.IsApproved(device) || !source.WantsAiPanel(device)) continue;
                    eligible++;
                    if (source.HasAiPanel(device)) generated++;
                }
                catch
                {
                    // 单台设备状态取不到不影响整个汇总
                }
            }
        }
        return (generated, eligible);
    }

    /// <summary>关掉 AI 面板开关时，把各品牌已经套用 AI 面板的设备退回规则面板。</summary>
    public void ResetAiPanels()
    {
        foreach (var provider in _providers)
        {
            if (provider is IThirdPartyAiPanelSource source)
            {
                try
                {
                    source.ResetAiPanels();
                }
                catch
                {
                    // 单个品牌退回失败不影响其他品牌
                }
            }
        }
    }

    /// <summary>
    /// 单台第三方设备的「AI 优化」：只按这台设备当前拿到的协议字段重排控制面板，
    /// 跳过缓存重新请模型生成并原地应用；不支持 AI 面板的品牌 / 品类会返回原因。
    /// </summary>
    public async Task<ThirdPartyAiOptimizeResult> OptimizeDeviceAsync(string did, CancellationToken ct = default)
    {
        var provider = ProviderFor(did);
        if (provider is null) return new(false, "没有找到这台第三方设备");
        var id = DeviceIdOf(did, provider.DidPrefix);
        var device = provider.Devices.FirstOrDefault(d =>
                         string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
                     ?? _cachedDevices.FirstOrDefault(c =>
                         string.Equals(c.Device.Did, did, StringComparison.OrdinalIgnoreCase))?.Device;
        if (device is null) return new(false, "没有找到这台第三方设备");
        if (!new Ledger().IsApproved(device)) return new(false, "这台设备还没确认接入");
        return await ThirdPartyAiPanelService.OptimizeAsync(provider, device, ct).ConfigureAwait(false);
    }

    /// <summary>这台第三方设备当前是否有可优化的协议字段（用来决定详情底部显示不显示 AI 优化入口）。</summary>
    public bool CanOptimizeDevice(string did)
    {
        var provider = ProviderFor(did);
        if (provider is not Ai.IThirdPartyAiPanelSource source) return false;
        var id = DeviceIdOf(did, provider.DidPrefix);
        var device = provider.Devices.FirstOrDefault(d =>
                         string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
                     ?? _cachedDevices.FirstOrDefault(c =>
                         string.Equals(c.Device.Did, did, StringComparison.OrdinalIgnoreCase))?.Device;
        if (device is null) return false;
        try
        {
            return source.AiPanelUnavailableReason(device) is null;
        }
        catch
        {
            /* 协议字段还没准备好或读取异常时先不露入口，下次打开抽屉再算 */
            return false;
        }
    }

    /// <summary>
    /// 扫描后更新缓存：实时扫到的写进去并刷新时间戳。
    /// 涂鸦云端清单扫成功就以它为准（账号里删掉的设备同步消失）；
    /// 局域网品牌没回广播可能只是设备休眠 / 关机，沿用上次缓存，超过有效期自动过期。
    /// </summary>
    private void UpdateCache(HashSet<IThirdPartyProvider> succeeded)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var next = new List<ThirdPartyDeviceCache.Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ledger = new Ledger();
        void Add(ThirdPartyDevice device, long seenAt)
        {
            if (string.IsNullOrEmpty(device.Id) || !seen.Add(device.Did)) return;
            next.Add(new ThirdPartyDeviceCache.Entry { Device = device, LastSeenUnix = seenAt });
        }

        foreach (var provider in _providers)
        {
            // 只缓存已确认接入的设备：没确认 / 忽略的别人家设备不落盘，下次启动也不会再冒出来；
            // 已被米家里同一台设备覆盖的重复项也不落盘
            foreach (var device in provider.Devices)
                if (ledger.IsApproved(device) && !IsShadowedByMijia(device)) Add(device, now);
            if (provider is TuyaProvider && succeeded.Contains(provider)) continue;
            foreach (var cached in _cachedDevices)
            {
                if (cached.Device.Did.StartsWith(provider.DidPrefix, StringComparison.OrdinalIgnoreCase)
                    && ledger.IsApproved(cached.Device) && !IsShadowedByMijia(cached.Device))
                    Add(cached.Device, cached.LastSeenUnix);
            }
        }

        // 一台都不剩时也要把空清单写回去，别把旧缓存留在盘上
        _cachedDevices = next;
        ThirdPartyDeviceCache.Save(next);
    }

    // 接入选择的一次性快照：allow / ignore 来自各品牌凭据文件，云档案设备号来自美居账号档案。
    // 每次操作现读一份（品牌与设备数量都很小），免得跨会话改了设置这边还拿着旧的。
    private sealed class Ledger
    {
        private readonly Dictionary<string, (HashSet<string> Allow, HashSet<string> Ignore, HashSet<string> Removed)> _decisions =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _cloudOwned = MideaProvider.CloudOwnedIds();

        public Ledger()
        {
            foreach (var brand in ConfirmationBrands)
            {
                var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in ThirdPartyCredentialStore.Load(brand))
                {
                    if (value != "1") continue;
                    if (key.StartsWith("allow:", StringComparison.Ordinal)) allow.Add(key[6..]);
                    else if (key.StartsWith("ignore:", StringComparison.Ordinal)) ignore.Add(key[7..]);
                    else if (key.StartsWith("removed:", StringComparison.Ordinal)) removed.Add(key[8..]);
                }
                _decisions[brand] = (allow, ignore, removed);
            }
        }

        // 账号档案里有的就是自己账号下的设备：自动认领，不用在「发现新设备」里手动挑
        // （美居、格力云账号；格力云与局域网同 MAC 时 CloudOwned 置位，一并认领）
        public bool IsCloudOwned(ThirdPartyDevice device) =>
            device.CloudOwned
            || (string.Equals(device.Brand, "midea", StringComparison.OrdinalIgnoreCase)
                && _cloudOwned.Contains(device.Id));

        public bool IsApproved(ThirdPartyDevice device)
        {
            if (!ConfirmationBrands.Contains(device.Brand)) return true;
            if (_decisions.TryGetValue(device.Brand, out var d))
            {
                // 用户点过「忽略」或「移除」就按用户的来：账号档案里的自动认领不能把移除过的设备又拉回来
                if (d.Ignore.Contains(device.Id) || d.Removed.Contains(device.Id)) return false;
                if (d.Allow.Contains(device.Id)) return true;
            }
            return IsCloudOwned(device);
        }

        public bool IsIgnored(ThirdPartyDevice device) =>
            ConfirmationBrands.Contains(device.Brand)
            && _decisions.TryGetValue(device.Brand, out var d) && d.Ignore.Contains(device.Id);

        public bool IsPending(ThirdPartyDevice device) =>
            ConfirmationBrands.Contains(device.Brand) && !IsApproved(device) && !IsIgnored(device);
    }

    /// <summary>把已知第三方设备投影成 <see cref="MijiaDevice"/>；同一 did 始终返回同一实例。</summary>
    public List<MijiaDevice> BuildProjection(string homeId)
    {
        var list = new List<MijiaDevice>();
        var ledger = new Ledger();
        foreach (var (provider, device) in AllKnownDevices())
        {
            // 局域网扫到但没确认接入的设备（大概率是邻居 / 同层别人家的）不投影进列表
            if (!ledger.IsApproved(device)) continue;
            // 缺授权（美的 V3 没 token）的设备不进列表：宁可不显示，也不给一张点不动的卡
            if (!device.Controllable) continue;

            lock (_lock)
            {
                // 缓存里恢复出来的旧投影按当时识别到的品类建；新版本补了型号码表（如美的 0xD9 认回洗衣机）或云端改正品类后，
                // 设备品类和投影对不上就按新品类重建，不然旧卡片会一直停在「仅识别品类」、面板也挂不出来
                var expectedCategory = ThirdPartyProjection.NormalizeCategory(device.Category);
                if (_projections.TryGetValue(device.Did, out var existing)
                    && !string.Equals(existing.CategoryName, expectedCategory, StringComparison.OrdinalIgnoreCase))
                {
                    _projections.Remove(device.Did);
                }
                if (!_projections.TryGetValue(device.Did, out var projected))
                {
                    projected = ThirdPartyProjection.Create(device, homeId);
                    // 本会话回过读的设备按最后一次真实在线位起跳：新投影默认在线，离线设备会先闪一下「在线」再掉线
                    if (_lastOnline.TryGetValue(device.Did, out var knownOnline)) projected.IsOnline = knownOnline;
                    _projections[device.Did] = projected;
                }
                // 涂鸦空调的模式 / 温度 / 风速键位来自功能点表，投影时按布局注入一次
                if (provider is TuyaProvider tuya)
                {
                    if (projected.AcSchema is null &&
                        tuya.AcSchemaFor(device.Id) is { Valid: true } schema)
                        projected.AcSchema = schema;
                    // 合成规格直接挂上：抽屉打开就有控件，不再去云端 / 公开规格站空跑一次
                    if (projected.Spec is null && tuya.SpecFor(device.Id) is { Valid: true } spec)
                        projected.ApplySpec(spec);
                    // AI 面板生成完成后会换上新的合成规格：引用变了就重新挂到投影设备上
                    else if (tuya.SpecFor(device.Id) is { Valid: true } refreshed &&
                             !ReferenceEquals(projected.Spec, refreshed))
                        projected.ApplySpec(refreshed);
                    // 协议能力（调试）：功能点表 + 最近一拍的值，抽屉里那一块直接读这里
                    var (feature, detail) = tuya.ProtocolDebugFor(device.Id);
                    projected.ApplyProtocolInfo(feature, detail);
                }
                else
                {
                    // 美的净饮设备（0xED）：本地合成规格直接挂上，抽屉打开就有开关 / 童锁 / TDS / 滤芯等控件
                    if (provider is MideaProvider midea
                        && midea.WaterSpecFor(device.Id) is { Valid: true } waterSpec
                        && !ReferenceEquals(projected.Spec, waterSpec))
                        projected.ApplySpec(waterSpec);
                    // 海尔非空调：按数字模型合成的规格直接挂上（空调返回 null，走下面的 AI 面板）
                    if (provider is IThirdPartyMiotBridge bridge &&
                        !(provider is Ai.IThirdPartyAiPanelSource aiCheck && aiCheck.AiSpecFor(device.Id) is { Valid: true }) &&
                        bridge.SpecFor(device.Id) is { Valid: true } bridgeSpec &&
                        !ReferenceEquals(projected.Spec, bridgeSpec))
                        projected.ApplySpec(bridgeSpec);
                    if (provider is HaierProvider haier)
                    {
                        // 协议能力（调试）：数字模型的属性与当前值，没对上专用面板也能对照排查
                        var (feature, detail) = haier.ProtocolDebugFor(device.Id);
                        projected.ApplyProtocolInfo(feature, detail);
                    }
                    if (provider is Ai.IThirdPartyAiPanelSource aiSource &&
                        aiSource.AiSpecFor(device.Id) is { Valid: true } aiSpec &&
                        !ReferenceEquals(projected.Spec, aiSpec))
                    {
                        // 非涂鸦品牌：AI 优化面板只换详情页 Spec，不重算本地注入的空调 / 扫地机能力
                        projected.ApplyAiSpec(aiSpec);
                    }
                }
                // 名称与型号跟随设备自报；IP 不进界面
                // CloudName 也要一起更新：主界面套本机改名时会用 CloudName 回填显示名（ApplyNameOverrides），
                // 只改 Name 不换 CloudName，下一拍就会被旧名字（如老缓存里的「美的空调 1134」）盖回去
                if (!string.IsNullOrWhiteSpace(device.Name) && !string.Equals(projected.CloudName, device.Name, StringComparison.Ordinal))
                    projected.CloudName = device.Name;
                if (!string.IsNullOrWhiteSpace(device.Name) && projected.Name != device.Name)
                    projected.SetDisplayName(device.Name);
                // 只识别品类的设备即便没有读数也没轮询：抽屉调试区提前贴一行说明，能看出是「暂未接入」而不是坏了
                if ((provider is MideaProvider or RoborockProvider) && !projected.HasDebugInfo && projected.Spec is null
                    && CapabilityTextOf(projected.CategoryName) is { Length: > 0 } identification
                    && identification.StartsWith(IdentificationOnlyPrefix, StringComparison.Ordinal))
                    projected.ApplyProtocolInfo(identification, "");
                // 云端档案（真实型号 / 图片）随时可能补齐：每次投影都同步一份，卡片与设置页立刻跟上
                if (projected.ThirdPartyMarketModel != device.MarketModel)
                    projected.ThirdPartyMarketModel = device.MarketModel;
                if (projected.ThirdPartyIconUrl != device.IconUrl)
                    projected.ThirdPartyIconUrl = device.IconUrl;
                if (projected.ThirdPartyCategory != device.Category)
                    projected.ThirdPartyCategory = device.Category;
                projected.HomeId = homeId;
                list.Add(projected);
            }
        }
        // 已取消接入 / 取消授权的设备从投影表里摘掉，换家庭重载时 ProjectionsFor 不会再把它带回来
        lock (_lock)
        {
            var keep = new HashSet<string>(list.Select(d => d.Did), StringComparer.OrdinalIgnoreCase);
            foreach (var did in _projections.Keys.Where(k => !keep.Contains(k)).ToList())
                _projections.Remove(did);
        }
        return list;
    }

    /// <summary>设置页「已接入」清单：只列确认接入过的设备（名称 / 型号 / IP / 加密代次 / 在线位）；传 brand 时只列该品牌。</summary>
    public List<ThirdPartyDeviceInfo> DevicesForDisplay(string? brand = null)
    {
        var list = new List<ThirdPartyDeviceInfo>();
        var ledger = new Ledger();
        lock (_lock)
        {
            foreach (var (_, device) in AllKnownDevices())
            {
                if (!ledger.IsApproved(device)) continue;
                if (!string.IsNullOrEmpty(brand)
                    && !string.Equals(device.Brand, brand, StringComparison.OrdinalIgnoreCase))
                    continue;
                // 缺授权（如美的 V3 没美居 token）的设备根本不参与读取，不能标成离线；界面上单独显示「需授权」
                var needsAuth = !device.Controllable
                    && !string.Equals(device.Brand, "haier", StringComparison.OrdinalIgnoreCase);
                var online = !needsAuth
                    && (_projections.TryGetValue(device.Did, out var projected)
                        ? projected.IsOnline
                        : true);
                var brandLabel = ThirdPartyProjection.BrandLabel(device.Brand);
                var cipher = string.IsNullOrEmpty(device.Cipher) ? "未知加密" : device.Cipher;
                // 登录过品牌云时优先显示真实市售型号，局域网协议只有类型码
                var model = !string.IsNullOrWhiteSpace(device.MarketModel)
                    ? device.MarketModel
                    : string.IsNullOrWhiteSpace(device.Model)
                        ? (device.Category switch
                        {
                            "vacuum" => "扫地机",
                            "mopping-machine" => "洗地机",
                            "refrigerator" => "冰箱",
                            "washer" => "洗衣机",
                            "dryer" => "干衣机",
                            "oven" => "蒸烤箱",
                            "washing-machine" => "洗衣机",
                            "mower" => "割草机",
                            _ => string.Equals(device.Brand, "gree", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(device.Brand, "haier", StringComparison.OrdinalIgnoreCase)
                                ? "空调"
                                : string.IsNullOrWhiteSpace(device.TypeName) ? "设备" : device.TypeName,
                        })
                        : device.Model;
                var note = string.IsNullOrWhiteSpace(device.Note) ? "" : $" · {device.Note}";
                // 云端档案里的房间名（客厅 / 主卧）：自己账号下的设备用来一眼认出来
                var room = string.IsNullOrWhiteSpace(device.RoomName) ? "" : $" · {device.RoomName}";
                // 纯云端接入的设备（涂鸦 / 石头洗地机 / 格力云兜底 / 海尔）没有可显示的局域网地址：
                // 详情写「品类 + 云端」，不要留空白分隔符
                if (string.Equals(device.Brand, "tuya", StringComparison.OrdinalIgnoreCase))
                {
                    var product = model.StartsWith("tuya.", StringComparison.OrdinalIgnoreCase)
                        ? model[5..] : "";
                    if (string.IsNullOrWhiteSpace(product)) product = device.TypeName;
                    var label = string.IsNullOrWhiteSpace(product) ? brandLabel : $"{brandLabel} {product}";
                    list.Add(new ThirdPartyDeviceInfo(device.Name, $"{label} · {cipher}{note}", online, device.Brand, device.Id));
                    continue;
                }
                if (device.Port == 0)
                {
                    list.Add(new ThirdPartyDeviceInfo(device.Name, $"{brandLabel} {model}{room} · {cipher}{note}", online, device.Brand, device.Id));
                    continue;
                }
                list.Add(new ThirdPartyDeviceInfo(
                    device.Name,
                    $"{brandLabel} {model}{room} · {device.Ip} · {cipher}{note}",
                    online,
                    device.Brand,
                    device.Id,
                    ConfirmationBrands.Contains(device.Brand),
                    needsAuth));
            }
        }
        return list;
    }

    /// <summary>
    /// 设置页「发现新设备」清单：局域网扫到、还没确认接入的设备（格力 / 美的）。
    /// 不连它们也不读状态，只给用来辨认的信息：品类 / 产品型号、房间、IP、编号。
    /// </summary>
    public List<ThirdPartyPendingInfo> PendingDevicesForDisplay(string? brand = null)
    {
        var list = new List<ThirdPartyPendingInfo>();
        var ledger = new Ledger();
        lock (_lock)
        {
            foreach (var (_, device) in AllKnownDevices())
            {
                if (!ledger.IsPending(device)) continue;
                if (!string.IsNullOrEmpty(brand)
                    && !string.Equals(device.Brand, brand, StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(new ThirdPartyPendingInfo(device.Name, PendingDetailOf(device), device.Brand, device.Id));
            }
        }
        return list;
    }

    /// <summary>待确认设备的副标题：品牌 + 产品型号（云端档案有才有）· 房间 · IP · 加密代次 · 备注。</summary>
    private static string PendingDetailOf(ThirdPartyDevice device)
    {
        var brandLabel = ThirdPartyProjection.BrandLabel(device.Brand);
        var model = !string.IsNullOrWhiteSpace(device.MarketModel)
            ? device.MarketModel
            : !string.IsNullOrWhiteSpace(device.Model) ? device.Model : device.TypeName;
        var parts = new List<string>();
        var head = string.Join(" ", new[] { brandLabel, model }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (head.Length > 0) parts.Add(head);
        if (!string.IsNullOrWhiteSpace(device.RoomName)) parts.Add(device.RoomName);
        if (!string.IsNullOrWhiteSpace(device.Ip)) parts.Add($"IP {device.Ip}");
        if (!string.IsNullOrWhiteSpace(device.Cipher)) parts.Add(device.Cipher);
        if (!string.IsNullOrWhiteSpace(device.Note)) parts.Add(device.Note);
        return string.Join(" · ", parts);
    }

    /// <summary>扫到但还没确认接入的设备总数（格力 / 美的），给主页提示与扫描状态行报数。</summary>
    public int PendingCount()
    {
        var ledger = new Ledger();
        lock (_lock)
            return AllKnownDevices().Count(d => ledger.IsPending(d.Device));
    }

    /// <summary>用户确认「这台是我的」：写入 allow 选择，退出待确认清单、投影成设备卡。</summary>
    public void ApproveDevice(string brand, string id) => SaveDecision(brand, id, "allow");

    /// <summary>用户点「忽略」：记住这台，之后再扫到也不再列进待确认清单。</summary>
    public void IgnoreDevice(string brand, string id)
    {
        SaveDecision(brand, id, "ignore");
        DropProjection(brand, id);
    }

    /// <summary>
    /// 把已接入的设备移出列表：清掉 allow 选择并记一笔 removed（优先于账号档案的自动认领，
    /// 否则美居账号下的设备点「移除」后还会被自动重新接入），回到「发现新设备」里可以重新添加或忽略。
    /// </summary>
    public void RemoveApprovedDevice(string brand, string id)
    {
        if (!ConfirmationBrands.Contains(brand)) return;
        var map = ThirdPartyCredentialStore.Load(brand);
        map.Remove($"allow:{id}");
        map.Remove($"ignore:{id}");
        map[$"removed:{id}"] = "1";
        ThirdPartyCredentialStore.Save(brand, map);
        DropProjection(brand, id);
    }

    private static void SaveDecision(string brand, string id, string decision)
    {
        var map = ThirdPartyCredentialStore.Load(brand);
        map.Remove($"allow:{id}");
        map.Remove($"ignore:{id}");
        map.Remove($"removed:{id}");
        map[$"{decision}:{id}"] = "1";
        ThirdPartyCredentialStore.Save(brand, map);
    }

    private void DropProjection(string brand, string id)
    {
        lock (_lock) _projections.Remove($"{brand}:{id}");
    }

    /// <summary>按最新接入选择重写本机缓存：添加 / 忽略 / 移除后立刻落盘，重启不用等下一次扫描。</summary>
    public void RefreshCache() => UpdateCache(new HashSet<IThirdPartyProvider>(_providers));

    /// <summary>
    /// 取当前全部第三方投影，并挂到给定家庭下（同一局域网内，换家庭看到的还是这几台）。
    /// 云端设备重载后用它把第三方那一段补回列表，不用等下一次扫描。
    /// </summary>
    public List<MijiaDevice> ProjectionsFor(string homeId)
    {
        var shadowed = ShadowedDids();
        lock (_lock)
        {
            foreach (var did in shadowed) _projections.Remove(did);
            var list = new List<MijiaDevice>(_projections.Count);
            foreach (var dev in _projections.Values)
            {
                dev.HomeId = homeId;
                list.Add(dev);
            }
            return list;
        }
    }

    private bool IsShadowedByMijia(ThirdPartyDevice device) =>
        ShadowedDids().Contains(device.Did);

    /// <summary>
    /// 读一组第三方设备的键，写进与米家同一张 map。只读被点名的键，不多问设备。
    /// 同一台设备一次轮询只发一条 status（品牌客户端内部 30 秒节流）。
    /// </summary>
    public async Task FillStateMapAsync(
        Dictionary<(string Did, int Siid, int Piid), object?> map,
        IReadOnlyList<(string Did, int Siid, int Piid)> keys,
        CancellationToken ct)
    {
        foreach (var group in keys.GroupBy(k => k.Did, StringComparer.OrdinalIgnoreCase))
        {
            var provider = ProviderFor(group.Key);
            if (provider == null) continue;

            // 按键位表读写的品牌（涂鸦）：键是本地合成的，固定动作表覆盖不了
            if (provider is IThirdPartyMiotBridge bridge)
            {
                try
                {
                    await bridge.FillStateMapAsync(map, group.ToList(), ct);
                    // 顺带把这拍的功能点表与当前值贴到抽屉的「协议能力（调试）」
                    if (provider is TuyaProvider tuya)
                        SetProtocolInfo(group.Key, tuya.ProtocolDebugFor(DeviceIdOf(group.Key, provider.DidPrefix)));
                    else if (provider is HaierProvider haier)
                    {
                        var id = DeviceIdOf(group.Key, provider.DidPrefix);
                        SetProjectionOnline(group.Key, haier.IsOnlineFor(id));
                        SetProtocolInfo(group.Key, haier.ProtocolDebugFor(id));
                        // 冰箱没有米家规格，运行状态卡（冷藏 / 冷冻温度摘要）由品牌客户端按属性算好贴上来
                        if (haier.ApplianceSummaryFor(id) is { } summary)
                            ApplyApplianceState(group.Key, summary.Running, summary.Status, summary.RemainingMinutes);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 单台读取失败：这一拍缺这几项，下一拍再读
                }
                continue;
            }

            DeviceSnapshot? snapshot;
            try
            {
                snapshot = await provider.ReadAsync(DeviceIdOf(group.Key, provider.DidPrefix), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单台读取失败：让这一拍缺这几项，下一拍再读，不阻塞其他设备
                continue;
            }
            if (snapshot == null) continue;

            SetProjectionOnline(group.Key, snapshot.Online);
            // 家电（洗衣机 / 干衣机 / 蒸烤箱）的运行状态与剩余时间随同一拍贴到投影设备上
            if (snapshot.Status != null || snapshot.Running != null)
                ApplyApplianceState(group.Key, snapshot);
            // 扫地机：能力表挂一次，吸力 / 水量 / 拖布 / 勿扰 / 耗材随这一拍回填
            if (snapshot.Vacuum != null) ApplyVacuumState(group.Key, snapshot);
            // 空调与家电：能力清单 + 原始字段统一进抽屉「协议能力（调试）」（涂鸦走上面的功能点表）
            else SetProtocolInfo(group.Key, snapshot);
            foreach (var key in group)
            {
                object? value = (key.Siid, key.Piid) switch
                {
                    (PowerSiid, PowerPiid) => snapshot.Power,
                    (ModeSiid, ModePiid) => snapshot.Mode,
                    (TempSiid, TempPiid) => snapshot.TargetTemp,
                    (FanSiid, FanPiid) => snapshot.FanLevel,
                    (ThirdPartyProjection.VacuumBatterySiid, ThirdPartyProjection.VacuumBatteryPiid)
                        => snapshot.BatteryPercent,
                    _ => provider is MideaProvider midea
                        ? MideaWaterSpec.ValueOf(snapshot, key.Siid, key.Piid)
                          ?? ExtraAiValue(snapshot, key.Siid, key.Piid)
                        : ExtraAiValue(snapshot, key.Siid, key.Piid),
                };
                if (value != null) map[key] = value;
                // 离线快照读不到电量：写 -1 表示「未知」，让界面把上一次的 100% 清掉，别和「离线」并排挂着
                else if (!snapshot.Online
                         && key.Siid == ThirdPartyProjection.VacuumBatterySiid
                         && key.Piid == ThirdPartyProjection.VacuumBatteryPiid)
                    map[key] = -1;
            }
        }
    }

    /// <summary>
    /// 把米家语义的一次属性写翻译成品牌命令并等它完成。
    /// 没有对应能力时抛 <see cref="NotSupportedException"/>，调用方应当明确报错，
    /// 而不是静默成功（调研红线：协议能力变化不能被「设备离线」掩盖）。
    /// </summary>
    public async Task WriteAsync(string did, int siid, int piid, object? value, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        // 美的：先确保设备表里有这台（缓存里恢复的设备 / 刚换 IP / 刚醒来自动补扫一次），
        // 否则后面的净饮 / 空调分支会被判成不支持
        if (provider is MideaProvider mideaPending)
            await mideaPending.EnsureDiscoveredAsync(did, ct);
        // 按键位表读写的品牌（涂鸦）：siid/piid 本身就是它自己的绑定，不再翻成固定动作
        if (provider is IThirdPartyMiotBridge bridge)
        {
            await bridge.WritePropAsync(DeviceIdOf(did, provider.DidPrefix), siid, piid, value, ct);
            return;
        }
        // 美的净饮设备（0xED）：开关 / 童锁 / 冲洗 / 加热 / 保温 / 目标温度按本地规格的键位翻成 ED 命令
        if (provider is MideaProvider midea && midea.IsWaterPurifier(did)
            && MideaWaterSpec.TryMapWrite(siid, piid, out var waterKind))
        {
            await midea.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
                new ThirdPartyCommand(waterKind, ToDouble(value)), ct);
            return;
        }

        var kind = (siid, piid) switch
        {
            (PowerSiid, PowerPiid) => ThirdPartyCommandKind.Power,
            (ModeSiid, ModePiid) => ThirdPartyCommandKind.Mode,
            (TempSiid, TempPiid) => ThirdPartyCommandKind.TargetTemp,
            (FanSiid, FanPiid) when provider is Roborock.RoborockProvider => ThirdPartyCommandKind.VacuumFan,
            (FanSiid, FanPiid) => ThirdPartyCommandKind.FanLevel,
            (Ai.ThirdPartyAiFields.AcExtraSiid, Ai.ThirdPartyAiFields.AcEcoPiid) => ThirdPartyCommandKind.AcEco,
            (Ai.ThirdPartyAiFields.AcExtraSiid, Ai.ThirdPartyAiFields.AcTurboPiid) => ThirdPartyCommandKind.AcTurbo,
            (Ai.ThirdPartyAiFields.AcExtraSiid, Ai.ThirdPartyAiFields.AcSleepPiid) => ThirdPartyCommandKind.AcSleep,
            (Ai.ThirdPartyAiFields.AcExtraSiid, Ai.ThirdPartyAiFields.AcFollowMePiid) => ThirdPartyCommandKind.AcFollowMe,
            (Ai.ThirdPartyAiFields.VacuumExtraSiid, Ai.ThirdPartyAiFields.VacuumWaterPiid)
                when provider is Roborock.RoborockProvider => ThirdPartyCommandKind.VacuumWater,
            (Ai.ThirdPartyAiFields.VacuumExtraSiid, Ai.ThirdPartyAiFields.VacuumMopPiid)
                when provider is Roborock.RoborockProvider => ThirdPartyCommandKind.VacuumMop,
            (Ai.ThirdPartyAiFields.VacuumExtraSiid, Ai.ThirdPartyAiFields.VacuumDndPiid)
                when provider is Roborock.RoborockProvider => ThirdPartyCommandKind.VacuumDnd,
            (Ai.ThirdPartyAiFields.ApplianceExtraSiid, Ai.ThirdPartyAiFields.ApplianceRunPiid)
                when provider is Midea.MideaProvider => ThirdPartyCommandKind.Start,
            (Ai.ThirdPartyAiFields.ApplianceExtraSiid, Ai.ThirdPartyAiFields.ApplianceProgramPiid)
                when provider is Midea.MideaProvider => ThirdPartyCommandKind.ApplianceProgram,
            (Ai.ThirdPartyAiFields.ApplianceExtraSiid, Ai.ThirdPartyAiFields.ApplianceParam1Piid)
                when provider is Midea.MideaProvider => ThirdPartyCommandKind.ApplianceParam1,
            (Ai.ThirdPartyAiFields.ApplianceExtraSiid, Ai.ThirdPartyAiFields.ApplianceParam2Piid)
                when provider is Midea.MideaProvider => ThirdPartyCommandKind.ApplianceParam2,
            (Ai.ThirdPartyAiFields.ApplianceExtraSiid, Ai.ThirdPartyAiFields.ApplianceWaterLevelPiid)
                when provider is Midea.MideaProvider => ThirdPartyCommandKind.ApplianceWaterLevel,
            _ => (ThirdPartyCommandKind?)null,
        };
        if (kind == null)
            throw new NotSupportedException($"第三方设备暂不支持下发 siid={siid} piid={piid}");
        await provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(kind.Value, ToDouble(value)), ct);
    }

    /// <summary>非涂鸦品牌 AI 面板的扩展读数：只从真实快照 / 原始字段取，没有就返回 null。</summary>
    private static object? ExtraAiValue(DeviceSnapshot snapshot, int siid, int piid)
    {
        if (siid == Ai.ThirdPartyAiFields.AcExtraSiid)
        {
            switch (piid)
            {
                case Ai.ThirdPartyAiFields.AcEcoPiid: return RawValue(snapshot.Raw, "eco");
                case Ai.ThirdPartyAiFields.AcTurboPiid: return RawValue(snapshot.Raw, "turbo");
                case Ai.ThirdPartyAiFields.AcSleepPiid: return RawValue(snapshot.Raw, "sleep");
                case Ai.ThirdPartyAiFields.AcFollowMePiid: return RawValue(snapshot.Raw, "followMe");
                case Ai.ThirdPartyAiFields.IndoorTempPiid:
                    return RawValue(snapshot.Raw, "indoor") ?? snapshot.CurrentTemp;
                case Ai.ThirdPartyAiFields.OutdoorTempPiid: return RawValue(snapshot.Raw, "outdoor");
            }
        }
        if (siid == Ai.ThirdPartyAiFields.VacuumExtraSiid)
        {
            switch (piid)
            {
                case Ai.ThirdPartyAiFields.VacuumWaterPiid: return snapshot.WaterLevel;
                case Ai.ThirdPartyAiFields.VacuumMopPiid: return snapshot.MopMode;
                case Ai.ThirdPartyAiFields.VacuumDndPiid:
                    return snapshot.Vacuum is { HasDnd: true } dnd ? dnd.DndEnabled : null;
            }
        }
        if (siid == Ai.ThirdPartyAiFields.ApplianceExtraSiid)
        {
            switch (piid)
            {
                case Ai.ThirdPartyAiFields.ApplianceRunPiid: return snapshot.Running;
                case Ai.ThirdPartyAiFields.ApplianceStatusPiid: return snapshot.Status;
                case Ai.ThirdPartyAiFields.ApplianceRemainingPiid: return snapshot.RemainingMinutes;
                case Ai.ThirdPartyAiFields.ApplianceProgramPiid: return RawValue(snapshot.Raw, "program");
                case Ai.ThirdPartyAiFields.ApplianceParam1Piid:
                    return RawValue(snapshot.Raw, "waterTemp") ?? RawValue(snapshot.Raw, "intensity");
                case Ai.ThirdPartyAiFields.ApplianceParam2Piid:
                    return RawValue(snapshot.Raw, "spin");
                case Ai.ThirdPartyAiFields.ApplianceWaterLevelPiid: return RawValue(snapshot.Raw, "waterLevel");
                case Ai.ThirdPartyAiFields.ApplianceDoorPiid: return RawValue(snapshot.Raw, "door");
                case Ai.ThirdPartyAiFields.ApplianceCurrentTempPiid: return snapshot.CurrentTemp;
            }
        }
        return null;
    }

    private static object? RawValue(IReadOnlyDictionary<string, object?>? raw, string key) =>
        raw != null && raw.TryGetValue(key, out var value) ? value : null;

    /// <summary>读一组键对应的第三方快照（探针 / 单点读取用）。</summary>
    public async Task<DeviceSnapshot?> ReadAsync(string did, CancellationToken ct)
    {
        var provider = ProviderFor(did);
        return provider == null ? null : await provider.ReadAsync(DeviceIdOf(did, provider.DidPrefix), ct);
    }

    /// <summary>喂食计划：把涂鸦 meal_plan 原始 DP 解成结构化条目；解不出时给空列表，原始值仍在调试区。</summary>
    public (List<TuyaFeederPlanItem> Items, string Raw) TuyaFeederPlanFor(string did)
    {
        if (ProviderFor(did) is not TuyaProvider tuya) return (new(), "");
        var raw = tuya.MealPlanFor(DeviceIdOf(did, tuya.DidPrefix));
        return (TuyaFeederPlan.ParseItems(raw), raw);
    }

    /// <summary>这台涂鸦喂食器能不能改喂食计划（功能点表里有 meal_plan）。</summary>
    public bool TuyaCanEditFeederPlan(string did) =>
        ProviderFor(did) is TuyaProvider tuya && tuya.CanEditMealPlan(DeviceIdOf(did, tuya.DidPrefix));

    /// <summary>保存喂食计划：编码成 meal_plan 原始 DP 下发，返回实际发出的 base64。</summary>
    public async Task<string> WriteTuyaFeederPlanAsync(
        string did, IReadOnlyCollection<TuyaFeederPlanItem> items, CancellationToken ct)
    {
        if (ProviderFor(did) is not TuyaProvider tuya)
            throw new NotSupportedException("这台设备不是涂鸦设备");
        var raw = TuyaFeederPlan.Encode(items);
        await tuya.WriteMealPlanAsync(DeviceIdOf(did, tuya.DidPrefix), raw, ct);
        return raw;
    }

    /// <summary>保存后强制回读一次云端状态里的 meal_plan 原始值（核对设备是否已生效）。</summary>
    public async Task<string> RefreshTuyaFeederPlanAsync(string did, CancellationToken ct)
    {
        if (ProviderFor(did) is not TuyaProvider tuya) return "";
        return await tuya.RefreshMealPlanAsync(DeviceIdOf(did, tuya.DidPrefix), ct);
    }

    /// <summary>
    /// 喂食记录：读涂鸦云设备日志里近 7 天的出粮上报（需要项目开通「设备日志」权限）。
    /// 云端只保留 7 天，更早的记录由 <see cref="FeederHistoryStore"/> 在本机存档。
    /// </summary>
    public Task<TuyaProvider.FeedHistoryResult> ReadTuyaFeederHistoryAsync(
        string did, CancellationToken ct)
    {
        if (ProviderFor(did) is not TuyaProvider tuya)
            return Task.FromResult(new TuyaProvider.FeedHistoryResult(false, "这台设备不是涂鸦设备", new()));
        return tuya.ReadFeedHistoryAsync(DeviceIdOf(did, tuya.DidPrefix), ct);
    }

    /// <summary>家电启动 / 暂停（洗衣机、干衣机）：值由品牌客户端翻译成各自的命令体。</summary>
    public Task SetApplianceStartAsync(string did, bool start, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(ThirdPartyCommandKind.Start, start ? 1 : 0), ct);
    }

    /// <summary>美居账号登录：只给已发现的 v3 设备换 token，返回成功 / 总数 / 失败原因。</summary>
    public Task<(int Ok, int Total, string Detail)> AuthorizeMideaAsync(
        string account, string password, CancellationToken ct)
    {
        var provider = _providers.OfType<MideaProvider>().FirstOrDefault()
            ?? throw new NotSupportedException("没有注册美的客户端");
        return provider.AuthorizeCloudAsync(account, password, ct);
    }

    /// <summary>美居登录过的账号（只回显，不含密码）。</summary>
    public string MideaAccount => MideaProvider.Account;

    /// <summary>美居账号下的设备台数（最近一次登录拉到的云端设备清单）。</summary>
    public int MideaCloudDeviceCount => MideaProvider.CloudDeviceCount();

    /// <summary>美居上次登录成功保存的密码（加密落盘，只用于回填输入框）。</summary>
    public string MideaPassword => MideaProvider.Password;

    // ===== 格力云兜底（Gree+ 账号） =====

    public string GreeCloudAccount => GreeProvider.CloudAccount;
    public string GreeCloudPassword => GreeProvider.CloudPassword;
    public string GreeCloudRegionKey => GreeProvider.CloudRegionKey;

    /// <summary>验证 Gree+ 账号并保存；返回账号下云端设备数。</summary>
    public Task<(int Count, string Detail)> AuthorizeGreeCloudAsync(
        string account, string password, string regionKey, CancellationToken ct) =>
        GreeProvider.AuthorizeCloudAsync(account, password, regionKey, ct);

    // ===== 海尔云（手机号 + 密码 / 刷新令牌） =====

    public string HaierAccount => HaierProvider.Account;
    public string HaierPassword => HaierProvider.Password;
    public string HaierTokenClientId => HaierProvider.TokenClientId;
    public string HaierRefreshToken => HaierProvider.RefreshToken;
    public string HaierAppSource => HaierProvider.AppSource;

    /// <summary>海尔手机号 + 密码登录并保存令牌；返回账号下设备数。</summary>
    public Task<(int Count, string Detail)> AuthorizeHaierAsync(
        string phone, string password, CancellationToken ct) =>
        HaierProvider.AuthorizePhoneAsync(phone, password, ct);

    /// <summary>海尔多端刷新令牌登录（抓包或已登录设备的备用方式）。</summary>
    public Task<(int Count, string Detail)> AuthorizeHaierTokenAsync(
        string clientId, string refreshToken, string appSource, CancellationToken ct) =>
        HaierProvider.AuthorizeTokenAsync(clientId, refreshToken, appSource, ct);

    /// <summary>石头登录过的账号（邮箱或手机号，只回显，不含 token）。</summary>
    public string RoborockAccount => RoborockProvider.Account;

    /// <summary>石头云端登录态是否已过期（token 失效）：界面据此提示重新授权。</summary>
    public bool RoborockAuthExpired =>
        _providers.OfType<RoborockProvider>().FirstOrDefault()?.AuthExpired ?? false;

    /// <summary>检查一次石头云端登录态（有 10 分钟节流；force 忽略节流）。</summary>
    public Task CheckRoborockAuthAsync(CancellationToken ct, bool force = false) =>
        _providers.OfType<RoborockProvider>().FirstOrDefault()?.CheckAuthAsync(ct, force) ?? Task.CompletedTask;

    /// <summary>涂鸦云项目保存过的 Access ID（只回显，不含 Secret）。</summary>
    public string TuyaAccount => TuyaProvider.Account;

    /// <summary>涂鸦云项目的 Secret（加密落盘，只用于回填输入框）。</summary>
    public string TuyaSecret => TuyaProvider.Secret;

    /// <summary>上次选的涂鸦区域缩写（cn / us / eu / in / sg / ue / we）。</summary>
    public string TuyaRegionKey => TuyaProvider.RegionKey;

    /// <summary>授权过的「智能生活」App 账号 UID。</summary>
    public string TuyaAppUid => TuyaProvider.AppUid;

    /// <summary>
    /// 保存涂鸦云凭据并验证一次：能列出设备才算连通；返回设备数与一句结果说明。
    /// 设备清单按 App 账号 → 家庭 → 家庭设备拿，所以要连 UID 一起存。
    /// </summary>
    public Task<(int Count, string Detail)> AuthorizeTuyaAsync(
        string clientId, string secret, TuyaRegion region, string appUid, CancellationToken ct)
    {
        var provider = _providers.OfType<TuyaProvider>().FirstOrDefault()
            ?? throw new NotSupportedException("没有注册涂鸦客户端");
        return provider.LoginAsync(clientId, secret, region, appUid, ct);
    }

    /// <summary>涂鸦设备的合成规格：规格服务按 did 来问，命中就跳过云端与公开规格站。</summary>
    public DeviceSpec? SpecFor(string? did)
    {
        var provider = ProviderFor(did);
        if (provider is MideaProvider midea)
            return midea.WaterSpecFor(DeviceIdOf(did!, provider.DidPrefix));
        return provider is IThirdPartyMiotBridge bridge
            ? bridge.SpecFor(DeviceIdOf(did!, provider.DidPrefix))
            : null;
    }

    /// <summary>发送石头邮箱验证码：先按邮箱问区域服务器，再让云发信。</summary>
    public Task SendRoborockCodeAsync(string email, CancellationToken ct) =>
        RoborockProvider.SendEmailCodeAsync(email, ct);

    /// <summary>石头邮箱验证码登录，返回同步到的设备数。</summary>
    public Task<int> LoginRoborockWithCodeAsync(string account, string code, CancellationToken ct)
    {
        var provider = _providers.OfType<RoborockProvider>().FirstOrDefault()
            ?? throw new NotSupportedException("没有注册石头客户端");
        return provider.LoginWithCodeAsync(account, code, ct);
    }

    /// <summary>扫地机动作：开始 / 暂停 / 回充 / 找机（翻译在品牌客户端里做）。</summary>
    public Task SetVacuumActionAsync(string did, ThirdPartyCommandKind kind, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix), new ThirdPartyCommand(kind, 1), ct);
    }

    /// <summary>
    /// 扫地机档位（吸力 / 水量 / 拖布 / 勿扰）：值就是设备原始码，原样下发，不做跨档翻译。
    /// </summary>
    public Task SetVacuumOptionAsync(string did, ThirdPartyCommandKind kind, int value, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix), new ThirdPartyCommand(kind, value), ct);
    }

    /// <summary>蒸烤箱开火：模式原始码 + 温度 + 分钟，一次下发。</summary>
    public Task SetOvenCookAsync(string did, int modeRaw, int temperature, int minutes, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(ThirdPartyCommandKind.Cook, 1, modeRaw, temperature, minutes), ct);
    }

    /// <summary>美的燃气热水器：目标水温（温度值）与零冷水 / 单次零冷水 / 水量增压开关（1 开 / 0 关）。</summary>
    public Task SetWaterHeaterOptionAsync(string did, ThirdPartyCommandKind kind, double value, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(kind, value), ct);
    }

    /// <summary>洗衣机 / 干衣机改一组面板参数（不启动）：程序 + 档位，位置由品牌客户端按品类决定。</summary>
    public Task SetApplianceParamsAsync(
        string did, int? program, int? param1, int? param2, int? waterLevel, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(ThirdPartyCommandKind.ApplianceParams, 1, program, param1, param2, waterLevel),
            ct);
    }

    /// <summary>洗衣机 / 干衣机按自定义参数启动：程序号 + 档位（洗衣机可带水位），位置由品牌客户端按品类决定。</summary>
    public Task SetApplianceStartWithParamsAsync(
        string did, int program, int param1, int param2, int? waterLevel, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(ThirdPartyCommandKind.StartParams, 1, program, param1, param2, waterLevel), ct);
    }

    private IThirdPartyProvider? ProviderFor(string? did)
    {
        if (string.IsNullOrEmpty(did)) return null;
        lock (_lock)
            return _providers.FirstOrDefault(p => did.StartsWith(p.DidPrefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string DeviceIdOf(string did, string prefix) =>
        did.Length > prefix.Length ? did[prefix.Length..] : "";

    private static double ToDouble(object? value) => value switch
    {
        bool b => b ? 1 : 0,
        int i => i,
        long l => l,
        double d => d,
        float f => f,
        string s when double.TryParse(s, out var parsed) => parsed,
        _ => 0,
    };

    private void SetProjectionOnline(string did, bool online)
    {
        var changed = false;
        lock (_lock)
        {
            _lastOnline[did] = online;
            if (_projections.TryGetValue(did, out var dev) && dev.IsOnline != online)
            {
                dev.SetOnlineFromPoll(online);
                changed = true;
            }
        }
        if (changed) ProjectionOnlineChanged?.Invoke(did, online);
    }

    /// <summary>协议能力摘要贴到投影设备（抽屉调试区只读文本）；投影还没建出来时忽略。</summary>
    private void SetProtocolInfo(string did, (string Feature, string Detail) info)
    {
        lock (_lock)
        {
            if (_projections.TryGetValue(did, out var dev))
                dev.ApplyProtocolInfo(info.Feature, info.Detail);
        }
    }

    /// <summary>
    /// 空调与家电的协议能力摘要：能力清单一行 + 最近一拍的原始字段一行，
    /// 和涂鸦功能点表、扫地机能力位共用抽屉里同一块「协议能力（调试）」。
    /// 扫地机品类没有这里的能力清单（它有自己的能力表），直接跳过。
    /// </summary>
    private void SetProtocolInfo(string did, DeviceSnapshot snapshot)
    {
        lock (_lock)
        {
            if (!_projections.TryGetValue(did, out var dev)) return;
            var feature = snapshot.CapabilityText.Length > 0
                ? snapshot.CapabilityText
                : CapabilityTextOf(dev.CategoryName);
            if (feature.Length == 0) return;
            dev.ApplyProtocolInfo(feature, FormatRaw(snapshot));
        }
    }

    /// <summary>按品类给一行「支持：…」；扫地机有自己的能力表、涂鸦有功能点表，不走这里。</summary>
    internal static string CapabilityTextOf(string category) => category switch
    {
        "air-conditioner" => "支持：开关 · 模式 · 目标温度 · 风速",
        "washer" => "支持：开关 · 调程序 / 水温 / 脱水 / 水位 · 启动 / 暂停 · 状态回读",
        "dryer" => "支持：开关 · 调程序 / 干燥度 · 启动 / 暂停 · 状态回读",
        "oven" => "支持：开关 · 模式 / 温度 / 时长开火 · 状态与腔温回读",
        "refrigerator" => "支持：冷藏 / 冷冻温度 · 门状态 · 运行模式 · 能耗回读（只读）",
        "water-heater" => "支持：开关 · 目标水温 · 零冷水 / 单次零冷水 / 水量增压 · 状态回读",
        "mopping-machine" => "支持：状态 · 电量回读（云端）",
        _ when IdentificationOnlyCategories.Contains(category) => IdentificationOnlyPrefix,
        _ => "",
    };

    /// <summary>家电状态贴到投影设备：状态文案、剩余分钟数与是否在运行（原始字段走「协议能力（调试）」）。</summary>
    private void ApplyApplianceState(string did, DeviceSnapshot snapshot)
    {
        lock (_lock)
        {
            if (!_projections.TryGetValue(did, out var dev)) return;
            if (snapshot.Drums is { Count: > 0 } drums)
            {
                // 复式洗衣机（0xD9）：三个桶的状态都交给设备，界面按当前选中的桶切换
                dev.DuplexBucketChanged = bucket => SelectMideaDuplexBucket(did, bucket);
                dev.ApplyDuplexDrums(drums, snapshot.SelectedBucket ?? drums[0].Bucket);
                if (dev.IsMideaWaterHeater) dev.ApplyMideaHeaterState(snapshot.Raw);
                else if (dev.IsMideaFridge) dev.ApplyMideaFridgeState(snapshot.Raw);
                return;
            }
            dev.ApplyApplianceState(snapshot.Running == true, snapshot.Status ?? "",
                snapshot.RemainingMinutes);
            if (dev.CanStartWithParams) ApplyWasherParamDefaults(dev, snapshot.Raw);
            if (dev.IsMideaWaterHeater) dev.ApplyMideaHeaterState(snapshot.Raw);
            else if (dev.IsMideaFridge) dev.ApplyMideaFridgeState(snapshot.Raw);
        }
    }

    /// <summary>复式洗衣机切桶：把选中桶同步给品牌客户端，后续开关 / 启停 / 调参数都发给这个桶。</summary>
    private void SelectMideaDuplexBucket(string did, int bucket)
    {
        if (ProviderFor(did) is MideaProvider midea)
            midea.SelectDuplexBucket(DeviceIdOf(did, midea.DidPrefix), bucket);
    }

    /// <summary>合成品类（海尔冰箱这类没有米家规格的）直接给状态文案。</summary>
    private void ApplyApplianceState(string did, bool running, string status, int? remainingMinutes)
    {
        lock (_lock)
        {
            if (!_projections.TryGetValue(did, out var dev)) return;
            dev.ApplyApplianceState(running, status, remainingMinutes);
        }
    }

    /// <summary>
    /// 扫地机能力与状态贴到投影设备：能力表只挂一次（决定吸力 / 水量 / 拖布 / 勿扰哪几行出现），
    /// 档位、勿扰与耗材每拍回填。设备不支持的项一律不出现，不留点不动的控件。
    /// </summary>
    private void ApplyVacuumState(string did, DeviceSnapshot snapshot)
    {
        if (snapshot.Vacuum is not { } capability) return;
        lock (_lock)
        {
            if (!_projections.TryGetValue(did, out var dev)) return;
            dev.ApplyVacuumCapability(capability.HasFan, capability.HasWater, capability.HasMop, capability.HasDnd);
            dev.ApplyVacuumInfo(capability.FeatureText, capability.Detail);
            dev.ApplyVacuumState(snapshot.FanLevel ?? -1, snapshot.WaterLevel ?? -1, snapshot.MopMode ?? -1,
                capability.DndEnabled, DndWindowText(capability));
            dev.ApplyVacuumConsumables(ConsumableItems(capability));
        }
    }

    /// <summary>勿扰时段文案：没读到过时段时留空，界面只显示开关，不编一个假时段。</summary>
    private static string DndWindowText(VacuumCapability capability) =>
        capability.HasDnd
            ? $"{capability.DndStartHour:00}:{capability.DndStartMinute:00}–{capability.DndEndHour:00}:{capability.DndEndMinute:00}"
            : "";

    /// <summary>
    /// 耗材寿命行：复用米家耗材行的模型（名字 / 进度条宽度 / 百分比），一件一行；
    /// 一件都没读到时给空列表，界面上不出现这一块。
    /// </summary>
    private static IReadOnlyList<ConsumableItem> ConsumableItems(VacuumCapability capability) =>
        capability.Consumables
            .Select(c => new ConsumableItem
            {
                DeviceName = "",
                Desc = c.Name,
                ValueText = $"{c.Percent}%",
                Percent = c.Percent,
                IsLow = c.Percent <= 20,
            })
            .ToList();

    /// <summary>洗涤参数面板的初值：取设备上报的程序 / 两个档位，用户改过之后不再覆盖。</summary>
    private static void ApplyWasherParamDefaults(MijiaDevice dev, IReadOnlyDictionary<string, object?> raw)
    {
        var dryer = dev.UsesDryerParamLayout;
        dev.ApplyWasherParams(
            RawInt(raw, "program"),
            RawInt(raw, dryer ? "intensity" : "waterTemp"),
            RawInt(raw, dryer ? "dryness" : "spin"),
            RawInt(raw, "waterLevel"));
    }

    private static int RawInt(IReadOnlyDictionary<string, object?> raw, string key) =>
        raw.TryGetValue(key, out var value) && value is not null ? Convert.ToInt32(value) : -1;

    /// <summary>把快照拼成一行「字段=值」，给抽屉「协议能力（调试）」的原始字段行看。</summary>
    private static string FormatRaw(DeviceSnapshot snapshot)
    {
        var parts = new List<string>();
        if (snapshot.Power is { } power) parts.Add($"power={(power ? 1 : 0)}");
        if (snapshot.Running is { } running) parts.Add($"running={(running ? 1 : 0)}");
        foreach (var (key, value) in snapshot.Raw)
        {
            if (value is null) continue;
            parts.Add($"{key}={value}");
        }
        return string.Join("  ", parts);
    }
}
