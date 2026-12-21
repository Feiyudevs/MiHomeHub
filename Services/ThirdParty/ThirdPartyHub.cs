// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Gree;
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
    public static ThirdPartyHub Instance { get; } = new();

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

    /// <summary>上次扫到 / 同步到的设备缓存：启动先把卡片铺出来，扫描回来后再用实时结果刷新。</summary>
    private List<ThirdPartyDeviceCache.Entry> _cachedDevices = new();

    private ThirdPartyHub()
    {
        // 品牌顺序决定设置页清单顺序：格力零配置，美的 V2 直连、V3 需 token，
        // 石头要先用石头 App 的邮箱登录一次，之后本地控制不再依赖云端
        _providers.Add(new GreeProvider());
        _providers.Add(new MideaProvider());
        _providers.Add(new RoborockProvider());
        // 涂鸦（智能生活 / Tuya Smart）：云端拿清单与功能点，读写走 OpenAPI
        _providers.Add(new TuyaProvider());

        // 缓存里读回来的设备先投影一遍：首页 / 第三方页首屏直接有卡，不用等局域网扫完
        _cachedDevices = ThirdPartyDeviceCache.Load();
        if (_cachedDevices.Count > 0) BuildProjection("");
    }

    /// <summary>全部已知第三方设备：品牌客户端手里的实时清单优先，缓存里还没被扫回来的接在后面。</summary>
    private List<(IThirdPartyProvider Provider, ThirdPartyDevice Device)> AllKnownDevices()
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

    /// <summary>是否配置过任何第三方品牌（目前格力零配置，恒为真）。</summary>
    public bool Enabled => _providers.Count > 0;

    /// <summary>did 是不是第三方设备（写路径分流只认这个）。</summary>
    public bool Handles(string? did) =>
        !string.IsNullOrEmpty(did) && _providers.Any(p => did.StartsWith(p.DidPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>扫描全部品牌；单个品牌失败不影响其他品牌，扫完把结果写回本机缓存。</summary>
    public async Task<int> DiscoverAllAsync(CancellationToken ct)
    {
        var total = 0;
        var succeeded = new HashSet<IThirdPartyProvider>();
        foreach (var provider in _providers)
        {
            try
            {
                total += await provider.DiscoverAsync(ct);
                succeeded.Add(provider);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 品牌扫描失败（网卡不可用 / 设备休眠）只影响它自己，下一次轮询再扫
            }
        }
        UpdateCache(succeeded);
        return total;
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

        void Add(ThirdPartyDevice device, long seenAt)
        {
            if (string.IsNullOrEmpty(device.Id) || !seen.Add(device.Did)) return;
            next.Add(new ThirdPartyDeviceCache.Entry { Device = device, LastSeenUnix = seenAt });
        }

        foreach (var provider in _providers)
        {
            foreach (var device in provider.Devices) Add(device, now);
            if (provider is TuyaProvider && succeeded.Contains(provider)) continue;
            foreach (var cached in _cachedDevices)
            {
                if (cached.Device.Did.StartsWith(provider.DidPrefix, StringComparison.OrdinalIgnoreCase))
                    Add(cached.Device, cached.LastSeenUnix);
            }
        }

        if (next.Count == 0) return;
        _cachedDevices = next;
        ThirdPartyDeviceCache.Save(next);
    }

    /// <summary>把已知第三方设备投影成 <see cref="MijiaDevice"/>；同一 did 始终返回同一实例。</summary>
    public List<MijiaDevice> BuildProjection(string homeId)
    {
        var list = new List<MijiaDevice>();
        foreach (var (provider, device) in AllKnownDevices())
        {
            // 缺授权（美的 V3 没 token）的设备不进列表：宁可不显示，也不给一张点不动的卡
            if (!device.Controllable) continue;

            lock (_lock)
            {
                if (!_projections.TryGetValue(device.Did, out var projected))
                {
                    projected = ThirdPartyProjection.Create(device, homeId);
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
                    // 协议能力（调试）：功能点表 + 最近一拍的值，抽屉里那一块直接读这里
                    var (feature, detail) = tuya.ProtocolDebugFor(device.Id);
                    projected.ApplyProtocolInfo(feature, detail);
                }
                // 名称与型号跟随设备自报；IP 不进界面
                if (!string.IsNullOrWhiteSpace(device.Name) && projected.Name != device.Name)
                    projected.SetDisplayName(device.Name);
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
        return list;
    }

    /// <summary>设置页的设备清单：名称、型号 / IP / 加密代次、在线位。</summary>
    public List<ThirdPartyDeviceInfo> DevicesForDisplay()
    {
        var list = new List<ThirdPartyDeviceInfo>();
        lock (_lock)
        {
            foreach (var (_, device) in AllKnownDevices())
            {
                var online = device.Controllable && (_projections.TryGetValue(device.Did, out var projected)
                    ? projected.IsOnline
                    : true);
                var brand = ThirdPartyProjection.BrandLabel(device.Brand);
                var cipher = string.IsNullOrEmpty(device.Cipher) ? "未知加密" : device.Cipher;
                // 登录过品牌云时优先显示真实市售型号，局域网协议只有类型码
                var model = !string.IsNullOrWhiteSpace(device.MarketModel)
                    ? device.MarketModel
                    : string.IsNullOrWhiteSpace(device.Model)
                        ? (device.Category == "vacuum" ? "扫地机" : "空调")
                        : device.Model;
                var note = string.IsNullOrWhiteSpace(device.Note) ? "" : $" · {device.Note}";
                // 涂鸦没有可显示的局域网地址：详情写「品类 + 云端」，不要留一段空白分隔符
                if (string.Equals(device.Brand, "tuya", StringComparison.OrdinalIgnoreCase))
                {
                    var product = model.StartsWith("tuya.", StringComparison.OrdinalIgnoreCase)
                        ? model[5..] : "";
                    var label = string.IsNullOrWhiteSpace(product) ? brand : $"{brand} {product}";
                    list.Add(new ThirdPartyDeviceInfo(device.Name, $"{label} · {cipher}{note}", online));
                    continue;
                }
                list.Add(new ThirdPartyDeviceInfo(
                    device.Name,
                    $"{brand} {model} · {device.Ip} · {cipher}{note}",
                    online));
            }
        }
        return list;
    }

    /// <summary>
    /// 取当前全部第三方投影，并挂到给定家庭下（同一局域网内，换家庭看到的还是这几台）。
    /// 云端设备重载后用它把第三方那一段补回列表，不用等下一次扫描。
    /// </summary>
    public List<MijiaDevice> ProjectionsFor(string homeId)
    {
        lock (_lock)
        {
            var list = new List<MijiaDevice>(_projections.Count);
            foreach (var dev in _projections.Values)
            {
                dev.HomeId = homeId;
                list.Add(dev);
            }
            return list;
        }
    }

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
                    _ => null,
                };
                if (value != null) map[key] = value;
            }
        }
    }

    /// <summary>
    /// 把米家语义的一次属性写翻译成品牌命令并等它完成。
    /// 没有对应能力时抛 <see cref="NotSupportedException"/>，调用方应当明确报错，
    /// 而不是静默成功（调研红线：协议能力变化不能被「设备离线」掩盖）。
    /// </summary>
    public Task WriteAsync(string did, int siid, int piid, object? value, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        // 按键位表读写的品牌（涂鸦）：siid/piid 本身就是它自己的绑定，不再翻成固定动作
        if (provider is IThirdPartyMiotBridge bridge)
            return bridge.WritePropAsync(DeviceIdOf(did, provider.DidPrefix), siid, piid, value, ct);

        var kind = (siid, piid) switch
        {
            (PowerSiid, PowerPiid) => ThirdPartyCommandKind.Power,
            (ModeSiid, ModePiid) => ThirdPartyCommandKind.Mode,
            (TempSiid, TempPiid) => ThirdPartyCommandKind.TargetTemp,
            (FanSiid, FanPiid) => ThirdPartyCommandKind.FanLevel,
            _ => (ThirdPartyCommandKind?)null,
        };
        if (kind == null)
            throw new NotSupportedException($"第三方设备暂不支持下发 siid={siid} piid={piid}（目前开放电源 / 模式 / 温度 / 风速）");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(kind.Value, ToDouble(value)), ct);
    }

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

    /// <summary>美居上次登录成功保存的密码（加密落盘，只用于回填输入框）。</summary>
    public string MideaPassword => MideaProvider.Password;

    /// <summary>石头登录过的账号（邮箱或手机号，只回显，不含 token）。</summary>
    public string RoborockAccount => RoborockProvider.Account;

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
        return provider is IThirdPartyMiotBridge bridge
            ? bridge.SpecFor(DeviceIdOf(did!, provider.DidPrefix))
            : null;
    }

    /// <summary>石头上次密码登录成功保存的密码（加密落盘，只用于回填输入框）。</summary>
    public string RoborockPassword => RoborockProvider.Password;

    /// <summary>发送石头邮箱验证码：先按邮箱问区域服务器，再让云发信。</summary>
    public Task SendRoborockCodeAsync(string email, CancellationToken ct) =>
        RoborockProvider.SendEmailCodeAsync(email, ct);

    /// <summary>石头账号 + 密码登录（手机号或邮箱），返回同步到的设备数。</summary>
    public Task<int> LoginRoborockWithPasswordAsync(string account, string password, CancellationToken ct)
    {
        var provider = _providers.OfType<RoborockProvider>().FirstOrDefault()
            ?? throw new NotSupportedException("没有注册石头客户端");
        return provider.LoginWithPasswordAsync(account, password, ct);
    }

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

    /// <summary>洗衣机 / 干衣机按自定义参数启动（试验）：程序号 + 两个档位，位置由品牌客户端按品类决定。</summary>
    public Task SetApplianceStartWithParamsAsync(
        string did, int program, int param1, int param2, CancellationToken ct)
    {
        var provider = ProviderFor(did)
            ?? throw new NotSupportedException($"没有可处理 {did} 的第三方客户端");
        return provider.WriteAsync(DeviceIdOf(did, provider.DidPrefix),
            new ThirdPartyCommand(ThirdPartyCommandKind.StartParams, 1, program, param1, param2), ct);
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
        lock (_lock)
        {
            if (_projections.TryGetValue(did, out var dev) && dev.IsOnline != online)
                dev.SetOnlineFromPoll(online);
        }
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
            var feature = CapabilityTextOf(dev.CategoryName);
            if (feature.Length == 0) return;
            dev.ApplyProtocolInfo(feature, FormatRaw(snapshot));
        }
    }

    /// <summary>按品类给一行「支持：…」；扫地机有自己的能力表、涂鸦有功能点表，不走这里。</summary>
    internal static string CapabilityTextOf(string category) => category switch
    {
        "air-conditioner" => "支持：开关 · 模式 · 目标温度 · 风速",
        "washer" => "支持：开关 · 启动 / 暂停 · 按参数启动（试验）· 状态与剩余时间回读",
        "dryer" => "支持：开关 · 启动 / 暂停 · 按参数启动（试验）· 状态与剩余时间回读",
        "oven" => "支持：开关 · 模式 / 温度 / 时长开火 · 状态与腔温回读",
        _ => "",
    };

    /// <summary>家电状态贴到投影设备：状态文案、剩余分钟数与是否在运行（原始字段走「协议能力（调试）」）。</summary>
    private void ApplyApplianceState(string did, DeviceSnapshot snapshot)
    {
        lock (_lock)
        {
            if (!_projections.TryGetValue(did, out var dev)) return;
            dev.ApplyApplianceState(snapshot.Running == true, snapshot.Status ?? "",
                snapshot.RemainingMinutes);
            if (dev.CanStartWithParams) ApplyWasherParamDefaults(dev, snapshot.Raw);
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
            RawInt(raw, dryer ? "dryness" : "spin"));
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
