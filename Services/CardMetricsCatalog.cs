// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 卡片「外显参数」：卡片副标题上显示哪几项规格读数，按设备类型（spec_type 大类）分组配置。
/// 插座默认外显功率而不是温度；其余设备沿用温度 + 湿度。用户可在设备详情的高级设置里
/// 一键把某个读数加进卡片或移出，设置写回 app.json 的 cardMetrics，对同类设备一起生效。
/// </summary>
public static class CardMetricsCatalog
{
    /// <summary>可外显的读数属性短名：只读、数值型，且确实有展示意义的指标。
    /// 插座用 electric-power（float，单位 watt）看瞬时功率；power-consumption 是累计用电量，按度展示。</summary>
    private static readonly HashSet<string> MetricNames = new(StringComparer.Ordinal)
    {
        "temperature", "relative-humidity", "humidity", "pm2.5", "pm10", "pm1", "illuminance",
        "co2", "tvoc", "hcho", "noise", "dust", "tds-in", "tds-out", "air-quality", "water-level",
        "electric-power", "power-consumption", "voltage", "electric-current",
        "download-speed", "upload-speed", "connected-device-number",
        "occupancy", "contact-state",
        "smoke-state", "leak", "door-state", "gas-status"
    };

    /// <summary>标准指标键 → MIoT 规格里可能出现的短名别名。</summary>
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["relative-humidity"] = new[] { "humidity" },
        ["pm2.5"] = new[] { "pm2.5-density" },
        ["pm10"] = new[] { "pm10-density" },
        ["pm1"] = new[] { "pm1-density" },
        ["co2"] = new[] { "co2-density" },
        ["tvoc"] = new[] { "tvoc-density", "voc-density", "etvoc-density" },
        ["hcho"] = new[] { "hcho-density", "formaldehyde-density", "formaldehyde" },
        ["noise"] = new[] { "noise-decibel", "noise" },
        ["dust"] = new[] { "dust-density", "dust" },
        ["electric-power"] = new[] { "power", "surge-power", "active-power" },
        ["voltage"] = new[] { "electric-voltage" },
        ["electric-current"] = new[] { "current" },
        ["power-consumption"] = new[] { "energy-consumption", "power-consume", "electricity-consumption" },
        // 人体传感器 / 人在传感器的光照度在米家标准里叫 illumination（人体传感器品类模板），
        // 少数三方机型用 light-level / light-intensity，都归到同一个「照度」指标
        ["illuminance"] = new[] { "illumination", "light-level", "light-intensity", "lux" },
        // 有人 / 无人是状态量不是数值读数：人在传感器报 occupancy-status / presence，
        // 人体传感器报 motion-detected / motion-state，两边都归到同一个「有人状态」指标，
        // 用户在卡片上点亮一次，换哪台同类的传感器都生效
        ["occupancy"] = new[]
        {
            "occupancy-status", "presence", "presence-status", "human-presence",
            "human-presence-status", "person-presence", "has-person", "someone-exists",
            "person-exists", "motion-detected", "motion-state", "motion", "motion-status",
            "movement", "move", "has-motion"
        },
        // 水浸 / 烟雾 / 燃气：同样是状态量，各家短名不一样，统一到三个标准键
        ["leak"] = new[]
        {
            "submersion-state", "water-leak", "water-leak-state", "leak-state",
            "leak-detected", "flooding", "water-immersion", "immersion-state"
        },
        ["smoke-state"] = new[] { "smoke", "smoke-detected", "smoke-alarm" },
        ["gas-status"] = new[] { "gas-state", "gas-leak", "gas-leak-state", "gas-alarm" }
    };

    /// <summary>「有人 / 无人」状态指标的标准键（卡片外显与详情读数卡共用）。</summary>
    public const string PresenceMetric = "occupancy";

    /// <summary>「接触状态」指标的标准键：门窗传感器用 true = 贴合（关闭）、false = 分开（打开）。</summary>
    public const string ContactMetric = "contact-state";

    /// <summary>水浸 / 烟雾 / 燃气的状态指标键（卡片上一句中文，不做数值格式化）。</summary>
    public static readonly string[] SafetyStateMetrics = { "leak", "smoke-state", "gas-status" };

    /// <summary>这个标准键是不是状态量（bool / 枚举），卡片显示一句中文而不是数字。</summary>
    public static bool IsStateMetric(string name) =>
        name is PresenceMetric or ContactMetric or "leak" or "smoke-state" or "gas-status";

    /// <summary>慢速读数：每 4 拍读一次（温湿度、耗材），其余外显字段跟普通轮询一拍读一次。</summary>
    private static readonly HashSet<string> SlowNames = new(StringComparer.Ordinal)
    {
        "temperature", "relative-humidity", "humidity"
    };

    /// <summary>插座默认外显功率（electric-power，单位 watt）。</summary>
    private static readonly string[] SocketDefaults = { "electric-power" };

    /// <summary>人体 / 人在传感器默认外显照度：这类设备没有温湿度，卡片上最有用的是光照。</summary>
    private static readonly string[] BodySensorDefaults = { "illuminance" };

    /// <summary>路由器默认外显实时网速与已连接设备数：不用点开详情就能看到家里网络在跑什么。</summary>
    private static readonly string[] RouterDefaults = { "download-speed", "upload-speed", "connected-device-number" };

    /// <summary>
    /// 只有事件、没有可读属性的人体传感器：规格里没有「有人 / 无人」可读项，
    /// 给它一张虚拟的读数卡当外显开关用（siid/piid 为 0，不参与属性轮询）。
    /// </summary>
    private static readonly SpecPropertyDef PresenceEventProp = new()
    {
        Siid = 0,
        Piid = 0,
        Name = "occupancy",
        Desc = "有人/无人",
        ServiceName = "motion-sensor",
        ServiceDesc = "人体感应",
        Format = "bool",
        Readable = true
    };

    /// <summary>门窗传感器默认外显「接触状态 + 光照」：开合是主信息，明暗是 2 代新加的。</summary>
    private static readonly string[] ContactSensorDefaults = { ContactMetric, "illuminance" };

    /// <summary>水浸 / 烟雾 / 燃气传感器：卡片默认只显示状态，这类设备没有别的读数。</summary>
    private static readonly string[] SubmersionDefaults = { "leak" };
    private static readonly string[] SmokeDefaults = { "smoke-state" };
    private static readonly string[] GasDefaults = { "gas-status" };

    /// <summary>spec_type 里属于水浸 / 烟雾 / 燃气报警器的类型名。</summary>
    private static readonly HashSet<string> SubmersionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "submersion-sensor", "water-leak-sensor", "leak-sensor", "flood-sensor"
    };

    private static readonly HashSet<string> SmokeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "smoke-sensor", "smoke-alarm", "smoke-detector"
    };

    private static readonly HashSet<string> GasTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "gas-sensor", "combustible-gas-sensor", "gas-alarm", "carbon-monoxide-sensor"
    };

    /// <summary>其余类型沿用原来的温度 + 湿度。</summary>
    private static readonly string[] GenericDefaults = { "temperature", "relative-humidity" };

    /// <summary>spec_type 里属于「人体 / 人在传感器」的大类名：卡片默认与详情状态卡都按它识别。</summary>
    private static readonly HashSet<string> BodySensorTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "motion-sensor", "occupancy-sensor", "presence-sensor",
        "human-presence-sensor", "body-sensor", "human-body-sensor"
    };

    public static bool IsBodySensorType(string typeKey) => BodySensorTypes.Contains(typeKey);

    /// <summary>spec_type 里属于「门窗 / 门磁传感器」的大类名。</summary>
    private static readonly HashSet<string> ContactSensorTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "magnet-sensor", "contact-sensor", "door-sensor", "window-sensor"
    };

    public static bool IsContactSensorType(string typeKey) => ContactSensorTypes.Contains(typeKey);

    public static bool IsSubmersionSensorType(string typeKey) => SubmersionTypes.Contains(typeKey);
    public static bool IsSmokeSensorType(string typeKey) => SmokeTypes.Contains(typeKey);
    public static bool IsGasSensorType(string typeKey) => GasTypes.Contains(typeKey);

    /// <summary>
    /// 带屏中控 / 家庭面板：规格里的「功耗参数」是整机或所在回路的总功率，
    /// 不是被控那几路灯的负载功率，不能按插座那样当设备耗电展示、更不能并进全屋用电。
    /// </summary>
    public static bool IsControlPanel(MijiaDevice d)
    {
        if (TypeKey(d) == "control-panel") return true;
        // 老缓存里没解析出品类时兜底：小米中控屏 / 家庭面板的型号都在 xiaomi.controller.* 下
        return d.Model?.StartsWith("xiaomi.controller.", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>是否属于用电类读数：功率、累计电量、电压、电流（含厂商别名）。</summary>
    public static bool IsPowerMetric(string name) => name is
        "electric-power" or "power" or "surge-power" or "active-power"
        or "power-consumption" or "energy-consumption" or "power-consume" or "electricity-consumption"
        or "voltage" or "electric-voltage" or "electric-current" or "current";

    /// <summary>spec_type 大类归一化：插座/开关代际叫法不同，但属于同一类设备。</summary>
    public static string TypeKey(MijiaDevice d)
    {
        // 图标已按型号把第三方插座（大类被报成 switch）认回 socket 时，类型也跟着归到插座：
        // 否则卡片默认外显仍落在温湿度，功率读数永远上不了卡片
        if (d.IconKey == "socket") return "outlet";
        var category = d.CategoryName;
        if (string.IsNullOrEmpty(category)) return d.IconKey;
        return category switch
        {
            "smart-outlet" => "outlet",
            "multi-switch" or "switch-button" or "scene-switch" => "switch",
            _ => category
        };
    }

    public static bool IsSocketType(string typeKey) => typeKey == "outlet";

    /// <summary>类型的中文名，只用于面板标题，未知类型回落「同类设备」。</summary>
    public static string TypeLabel(MijiaDevice d) => TypeKey(d) switch
    {
        "outlet" => "插座",
        "switch" => "开关",
        "light" => "灯",
        "air-conditioner" => "空调",
        "curtain" => "窗帘",
        "window-opener" => "开窗器",
        "fan" => "风扇",
        "camera" => "摄像头",
        "bath-heater" => "浴霸",
        "router" => "路由器",
        "sensor_ht" => "温湿度传感器",
        "motion-sensor" or "body-sensor" or "human-body-sensor" => "人体传感器",
        "occupancy-sensor" or "presence-sensor" or "human-presence-sensor" => "人在传感器",
        "magnet-sensor" or "contact-sensor" or "door-sensor" or "window-sensor" => "门窗传感器",
        "submersion-sensor" or "water-leak-sensor" or "leak-sensor" or "flood-sensor" => "水浸传感器",
        "smoke-sensor" or "smoke-alarm" or "smoke-detector" => "烟雾传感器",
        "gas-sensor" or "combustible-gas-sensor" or "gas-alarm" or "carbon-monoxide-sensor" => "燃气传感器",
        "sensor" => "传感器",
        "humidifier" => "加湿器",
        "purifier" => "净化器",
        "vacuum" => "扫地机",
        "waterheater" => "热水器",
        "kettle" => "电水壶",
        "fish-tank" => "鱼缸",
        "speaker" => "音箱",
        "television" => "电视",
        "control-panel" => "中控屏",
        _ => "同类设备"
    };

    /// <summary>该类型的默认外显字段（用户没手动调过时用）。</summary>
    public static string[] Defaults(MijiaDevice d) =>
        d.IsRouter ? RouterDefaults
        : d.IsContactSensor ? ContactSensorDefaults
        : d.IsBodySensor ? BodySensorDefaults
        : Defaults(TypeKey(d));

    public static string[] Defaults(string typeKey) =>
        typeKey == "router" ? RouterDefaults
        : IsSocketType(typeKey) ? SocketDefaults
        : IsContactSensorType(typeKey) ? ContactSensorDefaults
        : IsBodySensorType(typeKey) ? BodySensorDefaults
        : IsSubmersionSensorType(typeKey) ? SubmersionDefaults
        : IsSmokeSensorType(typeKey) ? SmokeDefaults
        : IsGasSensorType(typeKey) ? GasDefaults
        : GenericDefaults;

    /// <summary>该类型当前生效的外显字段：用户配置优先，没配过用默认。</summary>
    public static IReadOnlyList<string> EffectiveNames(MijiaDevice d) =>
        AppSettingsStore.CardMetrics.TryGetValue(TypeKey(d), out var names)
            ? names
            : Defaults(d);

    /// <summary>按类型键取当前生效的外显字段（设置项改完要按类型回写时用）。</summary>
    public static IReadOnlyList<string> EffectiveNames(string typeKey) =>
        AppSettingsStore.CardMetrics.TryGetValue(typeKey, out var names)
            ? names
            : Defaults(typeKey);

    /// <summary>当前生效外显字段对应的规格属性（同名字段取第一个可读项）。</summary>
    public static List<SpecPropertyDef> SelectedProps(MijiaDevice d)
    {
        var spec = d.Spec;
        if (spec == null) return new List<SpecPropertyDef>();
        var list = new List<SpecPropertyDef>();
        foreach (var name in EffectiveNames(d))
        {
            if (IsControlPanel(d) && IsPowerMetric(name)) continue;
            var p = FindSelectedMetric(d, name);
            if (p == null) continue;
            // 照度是传感器读数：个别机型在 access 里多写了 write，不能因此把它从卡片/轮询里剔除；
            // 门窗传感器的光照只有弱 / 强两档（带 value-list），同样要让它上卡片
            // 有人 / 无人、开合、漏水、烟雾、燃气这些状态量（bool 或枚举），不管带不带值表都要读
            if (IsStateMetric(name))
                list.Add(p);
            else if (p.IsNumeric && (p.Options.Count == 0 || IsIlluminance(p.Name)) &&
                     (!p.Writable || IsIlluminance(p.Name)))
                list.Add(p);
        }
        return list;
    }

    /// <summary>把规格短名归一到外显配置使用的标准键；不在指标表内返回 null。</summary>
    public static string? StandardMetricName(string name) => StandardName(name);

    /// <summary>
    /// 规格属性 → 外显配置的标准键：先按短名归一，再按候选里的状态指标认——
    /// 燃气报警器的状态属性在规格里就叫 status，光看属性名归不到 gas-status。
    /// </summary>
    public static string MetricKeyFor(MijiaDevice d, SpecPropertyDef p)
    {
        var standard = StandardMetricName(p.Name);
        if (standard != null) return standard;
        if (d.Spec is { } spec)
            foreach (var name in SafetyStateMetrics)
                if (ReferenceEquals(FindSelectedMetric(spec, name), p)) return name;
        return p.Name;
    }

    /// <summary>普通轮询每拍要读的外显字段（不含温度/湿度这类慢速读数）。</summary>
    public static List<SpecPropertyDef> FastProps(MijiaDevice d) =>
        SelectedProps(d).Where(p => !SlowNames.Contains(p.Name)).ToList();

    /// <summary>高级设置里可选的读数项：只读数值、非枚举、且有展示意义。</summary>
    public static List<SpecPropertyDef> Candidates(MijiaDevice d)
    {
        var spec = d.Spec;
        if (spec == null) return new List<SpecPropertyDef>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<SpecPropertyDef>();
        foreach (var p in spec.Properties)
        {
            // 只读的实测值才算读数；可写的是保护阈值/目标值，不能混进读数卡。
            // 照度例外：少数规格把 illumination 标成可写，但它本质仍是传感器读数。
            // 门窗传感器的光照是弱 / 强档位（value-list），也要铺成读数卡
            if ((p.Writable && !IsIlluminance(p.Name)) || !p.Readable) continue;
            if (!p.IsNumeric && !(d.IsContactSensor && IsContactMetric(p.Name))) continue;
            if (p.Options.Count > 0 && !IsIlluminance(p.Name)) continue;
            var standard = StandardName(p.Name);
            if (standard == null) continue;
            // 有人 / 无人是状态量，不走数值读数这一套，下面单独铺一项
            if (standard == PresenceMetric) continue;
            // 接触状态同样单独铺在最前面
            if (standard == ContactMetric) continue;
            // 中控屏的「功耗参数」测的是整机/回路总功率，不是某一路灯的负载，别铺成设备耗电
            if (IsControlPanel(d) && IsPowerMetric(standard)) continue;
            // 温度/湿度只认环境类服务：插座的机身温度、浴霸的 PTC 进风温度不是房间读数；
            // 电水壶例外，kettle 服务里的 temperature 就是水温；鱼缸的 fish-tank 服务同理
            if (standard is "temperature" or "relative-humidity" or "humidity" && !p.IsAmbientService &&
                !IsKettleWaterTemp(d, p) && !IsFishTankWaterTemp(d, p))
                continue;
            // 同一指标只在读数卡里出现一次（power / electric-power 这类别名并存时不重复铺卡）；
            // 打包属性里的功率/电压共用同一个 siid.piid，但指标不同，都要保留
            if (!seenNames.Add(standard)) continue;
            list.Add(p);
        }

        // 人体 / 人在传感器：有人 / 无人是状态量（bool 或枚举），铺在最前面——
        // 一张卡片上看得到「有人」，比照度更直接。专用存在状态优先，没有时才用移动状态
        // （移动状态只在人体 / 人在传感器上算「有人」，别给摄像头的移动侦测也铺一张）
        var presence = spec.FindPresenceState() ?? (d.IsBodySensor ? spec.FindMotionState() : null);
        // 只有事件、没有可读状态的红外人体传感器：用一张虚拟读数卡当外显开关，
        // 值由云端移动事件推算（最近两分钟内有移动就是「有人」）
        if (presence == null && d.IsEventOnlySensor) presence = PresenceEventProp;
        if (presence is { } presenceProp) list.Insert(0, presenceProp);

        // 门窗传感器：接触状态（已打开 / 已关闭）排在最前，紧跟光照
        if (d.IsContactSensor && spec.FindContactState() is { } contactProp && !list.Contains(contactProp))
            list.Insert(0, contactProp);

        // 水浸 / 烟雾 / 燃气：状态量也铺在最前（这类设备通常没有别的读数，
        // 卡片上一眼看到「漏水 / 正常」「报警 / 正常」「漏气报警」）
        var safetyPrefix = new List<SpecPropertyDef>();
        foreach (var stateName in SafetyStateMetrics)
            if (FindSelectedMetric(spec, stateName) is { } stateProp &&
                !list.Contains(stateProp) && !safetyPrefix.Contains(stateProp))
                safetyPrefix.Add(stateProp);
        if (safetyPrefix.Count > 0) list.InsertRange(0, safetyPrefix);
        return list;
    }

    /// <summary>
    /// 按设备取外显属性：电水壶的温度在 kettle 服务里，是水温而不是室温，单独放行；
    /// 其余仍按规格的环境类服务认。
    /// </summary>
    public static SpecPropertyDef? FindSelectedMetric(MijiaDevice d, string name)
    {
        if (d.Spec is not { } spec) return null;
        if (name == "temperature" && d.IsKettle)
            return spec.FindKettleTemperature() ?? FindSelectedMetric(spec, name);
        if (name == "temperature" && d.IsFishTank)
            return spec.FindAquariumTemperature() ?? FindSelectedMetric(spec, name);
        return FindSelectedMetric(spec, name);
    }

    /// <summary>这一项是不是电水壶的水温（kettle 服务里的 temperature）。</summary>
    public static bool IsKettleWaterTemp(MijiaDevice d, SpecPropertyDef p) =>
        d.IsKettle && ReferenceEquals(p, d.Spec?.FindKettleTemperature());

    /// <summary>这一项是不是智能鱼缸的水温（fish-tank 服务里的 temperature）。</summary>
    public static bool IsFishTankWaterTemp(MijiaDevice d, SpecPropertyDef p) =>
        d.IsFishTank && ReferenceEquals(p, d.Spec?.FindAquariumTemperature());

    /// <summary>按标准键找属性，先认标准名，再认 `-density` 等厂商别名；温度/湿度只认环境服务。</summary>
    public static SpecPropertyDef? FindSelectedMetric(DeviceSpec spec, string name)
    {
        if (name == PresenceMetric)
            return spec.FindPresenceState() ?? spec.FindMotionState();
        if (name == ContactMetric)
            return spec.FindContactState();
        if (name is "leak" or "smoke-state")
            return FindStateProp(spec, name);
        if (name == "gas-status")
            return FindGasStatusProp(spec);
        if (name is "temperature" or "relative-humidity" or "humidity")
            return spec.FindAmbientMetric(name);
        return spec.FindMetric(name) ??
            spec.Properties.FirstOrDefault(x => x.Readable && !x.Writable && x.IsNumeric &&
                Aliases.TryGetValue(name, out var aliases) && aliases.Contains(x.Name));
    }

    /// <summary>水浸 / 烟雾这类 bool 状态：按标准名 + 厂商别名找可读项。</summary>
    private static SpecPropertyDef? FindStateProp(DeviceSpec spec, string name)
    {
        var aliases = Aliases.TryGetValue(name, out var list) ? list : Array.Empty<string>();
        return spec.Properties.FirstOrDefault(x => x.Readable && (x.Name == name || aliases.Contains(x.Name)));
    }

    /// <summary>
    /// 燃气报警器的状态：多数规格叫 status（枚举：预热 / 正常 / 自检 / 寿命到期 / 故障 / 泄漏报警），
    /// 少数叫 gas-state / gas-leak；按选项文案认，避免把别的设备的 status 误当燃气状态。
    /// </summary>
    private static SpecPropertyDef? FindGasStatusProp(DeviceSpec spec)
    {
        var aliases = Aliases["gas-status"];
        var named = spec.Properties.FirstOrDefault(x =>
            x.Readable && (x.Name == "gas-status" || aliases.Contains(x.Name)));
        if (named != null) return named;
        return spec.Properties.FirstOrDefault(x =>
            x.Readable && x.Options.Count > 0 &&
            x.Options.Any(o => o.Label.Contains("泄漏", StringComparison.Ordinal) ||
                               o.Label.Contains("漏气", StringComparison.Ordinal) ||
                               o.Label.Contains("leak", StringComparison.OrdinalIgnoreCase)) &&
            (x.ServiceName.Contains("gas", StringComparison.OrdinalIgnoreCase) ||
             x.Desc.Contains("燃气", StringComparison.Ordinal) ||
             x.Desc.Contains("天然气", StringComparison.Ordinal)));
    }

    /// <summary>这个属性是不是「有人 / 无人」状态（bool 或枚举，不是数值读数）。</summary>
    public static bool IsPresenceMetric(string name) => StandardName(name) == PresenceMetric;

    /// <summary>该属性是否承载有人 / 无人状态（卡片外显与轮询按它放行非数值属性）。</summary>
    public static bool IsPresenceProp(SpecPropertyDef p) => IsPresenceMetric(p.Name);

    /// <summary>有人 / 无人状态值 → 卡片文案；没读到值返回空串。</summary>
    public static string FormatPresence(SpecPropertyDef p, object? raw) =>
        raw == null ? "" : PresenceIsOn(p, raw) ? "有人" : "无人";

    /// <summary>
    /// 状态值 → 有人与否：bool 直接认；数值枚举按选项文案认「有人 / 存在」；
    /// 文案认不出时非 0 视为有人（多数规格 1 = 有人）。
    /// </summary>
    public static bool PresenceIsOn(SpecPropertyDef p, object raw)
    {
        if (raw is bool b) return b;
        var value = raw switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)Math.Round(d),
            float f => (int)Math.Round(f),
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0
        };
        if (p.Options.Count > 0)
        {
            var label = p.Options.FirstOrDefault(o => o.Value == value)?.Label ?? "";
            if (label.Contains("有人", StringComparison.Ordinal) ||
                label.Contains("存在", StringComparison.Ordinal) ||
                label.Contains("presence", StringComparison.OrdinalIgnoreCase))
                return true;
            if (label.Contains("无人", StringComparison.Ordinal) ||
                label.Contains("none", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return value > 0;
    }

    /// <summary>这个属性是不是「接触状态」（门窗开合，bool 或枚举）。</summary>
    public static bool IsContactMetric(string name) => StandardName(name) == ContactMetric;

    /// <summary>接触状态 → 卡片文案：true = 磁铁贴合（门窗关闭）。</summary>
    public static string FormatContact(bool closed) => closed ? "已关闭" : "已打开";

    /// <summary>状态指标在详情读数卡上的标题（规格里的 desc 常是「Status / State」，看不出是什么）。</summary>
    public static string StateMetricTitle(string name) => name switch
    {
        "leak" => "漏水状态",
        "smoke-state" => "烟雾状态",
        "gas-status" => "燃气状态",
        _ => ""
    };

    /// <summary>是不是水浸 / 烟雾 / 燃气的状态指标。</summary>
    public static bool IsSafetyStateMetric(string name) => name is "leak" or "smoke-state" or "gas-status";

    /// <summary>
    /// 状态指标值 → 卡片文案：漏水 / 正常、报警 / 正常、漏气报警 / 正常……
    /// metricKey 用外显配置里的标准键（燃气报警器的属性名往往就叫 status，不能靠属性名认）。
    /// </summary>
    public static string FormatStateText(string metricKey, SpecPropertyDef p, object? raw)
    {
        if (raw == null) return "";
        if (metricKey == PresenceMetric) return PresenceIsOn(p, raw) ? "有人" : "无人";
        if (metricKey == ContactMetric) return FormatContact(ContactIsClosed(p, raw));

        var on = raw is bool b ? b : ToNumber(raw) > 0;
        return metricKey switch
        {
            // 部分燃气报警器直接报 leak，文案要说「漏气」而不是「漏水」
            "leak" => on ? (IsGasLike(p) ? "漏气" : "漏水") : "正常",
            "smoke-state" => on ? "报警" : "正常",
            "gas-status" => GasStatusText(p, raw),
            _ => ""
        };
    }

    /// <summary>
    /// 安全状态是否处于报警：漏水 / 漏气、烟雾报警、燃气泄漏报警才算，正常 / 预热 / 自检 / 寿命到期 / 故障不算。
    /// <paramref name="alarmText"/> 给弹窗用的一句中文（检测到漏水 / 检测到烟雾 / 检测到燃气泄漏）。
    /// </summary>
    public static bool TryGetSafetyAlarm(string metricKey, SpecPropertyDef p, object? raw, out string alarmText)
    {
        alarmText = "";
        if (raw == null) return false;
        var on = raw is bool b ? b : ToNumber(raw) > 0;
        switch (metricKey)
        {
            case "leak":
                if (!on) return false;
                alarmText = IsGasLike(p) ? "检测到漏气" : "检测到漏水";
                return true;
            case "smoke-state":
                if (!on) return false;
                alarmText = "检测到烟雾";
                return true;
            case "gas-status":
                var text = GasStatusText(p, raw);
                if (text.Contains("漏", StringComparison.Ordinal) || text == "报警")
                {
                    alarmText = "检测到燃气泄漏";
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>这条状态是不是燃气类（靠服务名 / 中文描述认，避免把燃气报警写成漏水）。</summary>
    private static bool IsGasLike(SpecPropertyDef p) =>
        p.ServiceName.Contains("gas", StringComparison.OrdinalIgnoreCase) ||
        p.ServiceDesc.Contains("燃气", StringComparison.Ordinal) ||
        p.Desc.Contains("燃气", StringComparison.Ordinal) ||
        p.Desc.Contains("天然气", StringComparison.Ordinal);

    /// <summary>
    /// 燃气报警器状态枚举 → 短文案（卡片 Tag 放得下）：
    /// 预热 / 正常 / 自检 / 寿命到期 / 故障 / 漏气报警。
    /// </summary>
    private static string GasStatusText(SpecPropertyDef p, object raw)
    {
        var value = (int)Math.Round(ToNumber(raw));
        var label = p.Options.FirstOrDefault(o => o.Value == value)?.Label ?? "";
        if (label.Length == 0) return value > 0 ? "报警" : "正常";
        if (label.Contains("泄漏", StringComparison.Ordinal) ||
            label.Contains("漏气", StringComparison.Ordinal) ||
            label.Contains("leak", StringComparison.OrdinalIgnoreCase)) return "漏气报警";
        if (label.Contains("寿命", StringComparison.Ordinal)) return "寿命到期";
        if (label.Contains("故障", StringComparison.Ordinal) ||
            label.Contains("error", StringComparison.OrdinalIgnoreCase)) return "故障";
        if (label.Contains("自检", StringComparison.Ordinal)) return "自检";
        if (label.Contains("预热", StringComparison.Ordinal) ||
            label.Contains("preheat", StringComparison.OrdinalIgnoreCase)) return "预热";
        if (label.Contains("正常", StringComparison.Ordinal) ||
            label.Contains("normal", StringComparison.OrdinalIgnoreCase)) return "正常";
        return label;
    }

    /// <summary>
    /// 接触状态值 → 是否关闭。bool 直接认（true = 磁铁贴合）；
    /// 数值枚举按选项文案认「关 / 闭合」，认不出时按米家约定 1 = 贴合。
    /// </summary>
    public static bool ContactIsClosed(SpecPropertyDef p, object raw)
    {
        if (raw is bool b) return b;
        var value = (int)Math.Round(ToNumber(raw));
        if (p.Options.Count > 0)
        {
            var label = p.Options.FirstOrDefault(o => o.Value == value)?.Label ?? "";
            if (label.Contains("关", StringComparison.Ordinal) ||
                label.Contains("闭合", StringComparison.Ordinal) ||
                label.Contains("close", StringComparison.OrdinalIgnoreCase) ||
                label.Contains("contact", StringComparison.OrdinalIgnoreCase))
                return true;
            if (label.Contains("开", StringComparison.Ordinal) ||
                label.Contains("open", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return value > 0;
    }

    /// <summary>照度档位 → 卡片文案：规格只给「弱 / 强」时补成「弱光 / 强光」。</summary>
    public static string FormatLightLevel(SpecPropertyDef p, double raw)
    {
        var value = p.Decode(raw);
        var option = p.Options.FirstOrDefault(o => o.Value == (int)Math.Round(value));
        if (option == null) return $"{FormatNumber(value)}{UnitOf(p)}";
        return option.Label.EndsWith("光", StringComparison.Ordinal) ? option.Label : $"{option.Label}光";
    }

    /// <summary>
    /// 把原始读数（可能是 bool 或数字）格式化成卡片文案。
    /// 接触状态是布尔量，先认它；其余仍走数值格式化。
    /// <paramref name="ratio"/> 只作用在网速上（倍率设置中心里的网速倍率），其他指标原样显示。
    /// </summary>
    public static string FormatRaw(SpecPropertyDef p, object? raw, double ratio = 1)
    {
        if (raw == null) return "";
        if (IsContactMetric(p.Name)) return FormatContact(ContactIsClosed(p, raw));
        return FormatValue(p, ToNumber(raw), ratio);
    }

    /// <summary>原始读数折成展示值（含规格自带的 ValueScale），给需要缓存原值再按倍率重排的地方用。</summary>
    public static double RawValue(SpecPropertyDef p, object? raw) => p.Decode(ToNumber(raw)) * p.ValueScale;

    /// <summary>原始读数 → 数值（bool 按 0 / 1 折算，字符串按不变文化解析）。</summary>
    private static double ToNumber(object? raw) => raw switch
    {
        bool b => b ? 1 : 0,
        int i => i,
        long l => l,
        double d => d,
        float f => f,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0
    };

    /// <summary>把规格短名归一到卡片配置使用的标准键；不在指标表内返回 null。</summary>
    private static string? StandardName(string name)
    {
        if (MetricNames.Contains(name)) return name;
        foreach (var (standard, aliases) in Aliases)
        {
            if (aliases.Contains(name)) return standard;
        }
        return null;
    }

    /// <summary>面板上的候选标题：属性中文名 + 单位（如「功耗 W」）。</summary>
    public static string DisplayLabel(SpecPropertyDef p)
    {
        var unit = UnitOf(p);
        return string.IsNullOrEmpty(unit) ? p.Desc : $"{p.Desc} · {unit}";
    }

    /// <summary>单位：规格给的英文键已在 DeviceSpecService 归一化，这里只兜底；个别机型写 none 也当没写。</summary>
    private static string UnitOf(SpecPropertyDef p)
    {
        var unit = p.Unit.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : p.Unit;
        return p.Name switch
        {
            "power-consumption" or "energy-consumption" =>
                unit.Length > 0 ? unit : "度",
            "electric-power" or "power" or "surge-power" =>
                unit.Length > 0 ? unit : "W",
            "download-speed" or "upload-speed" => unit.Length > 0 ? unit : "KB/s",
            "connected-device-number" => unit.Length > 0 ? unit : "台",
            "voltage" or "electric-voltage" => unit.Length > 0 ? unit : "V",
            "electric-current" or "current" => unit.Length > 0 ? unit : "A",
            "pm2.5" or "pm2.5-density" or "pm10" or "pm10-density" or "pm1" or "pm1-density" =>
                unit.Length > 0 ? unit : "µg/m³",
            "co2" or "co2-density" => unit.Length > 0 ? unit : "ppm",
            "hcho" or "hcho-density" => unit.Length > 0 ? unit : "mg/m³",
            "noise" or "noise-decibel" => unit.Length > 0 ? unit : "dB",
            "tvoc" or "tvoc-density" or "voc-density" => unit,
            // 人体传感器的照度常不写单位（或写成 none），统一补 lx
            "illuminance" or "illumination" or "light-level" or "light-intensity" or "lux" =>
                unit.Length > 0 ? unit : "lx",
            _ => unit
        };
    }

    /// <summary>照度读数是否属于这一项（人体传感器标准名 illumination + 三方别名）。</summary>
    public static bool IsIlluminance(string name) => name is
        "illuminance" or "illumination" or "light-level" or "light-intensity" or "lux";

    /// <summary>温度的原值可能是 0.1℃（超过 60 视为已放大）。</summary>
    public static double NormalizeTemperature(double v) => v > 60 ? v / 10 : v;

    /// <summary>湿度的原值可能是 0.1%（超过 100 视为已放大）。</summary>
    public static double NormalizeHumidity(double v) => v > 100 ? v / 10 : v;

    /// <summary>
    /// 电压的原值可能按 mV / 0.01V 上报，而规格单位却写 V：
    /// 227691 要读成 227.691V、2276 要读成 227.6V。市电不会到 1000V，
    /// 所以超过 1000 就按 10 的幂折回；已经在 1000 以内的原值不动。
    /// </summary>
    public static double NormalizeVoltage(double v)
    {
        var value = Math.Abs(v);
        while (value >= 1000)
        {
            v /= 10;
            value /= 10;
        }
        return v;
    }

    /// <summary>把轮询读到的原始值格式化成卡片副标题里的一段文字。</summary>
    public static string FormatValue(SpecPropertyDef p, double raw) => FormatValue(p, raw, 1);

    /// <summary>
    /// 把轮询读到的原始值格式化成卡片副标题里的一段文字。
    /// <paramref name="ratio"/> 只作用在网速上：网速倍率改过以后，卡片和详情用同一个系数重排。
    /// </summary>
    public static string FormatValue(SpecPropertyDef p, double raw, double ratio)
    {
        // 规格编码值先折算成展示值：耗电量 0.01 度计数器、mA、mV、kW 都在 ValueScale 里；
        // 打包属性（文光汇 v9wh 的 5.1）先按 bit 段取出功率/电压再乘倍率
        var value = p.Decode(raw) * p.ValueScale;
        switch (p.Name)
        {
            case "temperature":
            case "target-temperature":
                return $"{NormalizeTemperature(raw):0.#}℃";
            case "relative-humidity":
            case "humidity":
                return $"{NormalizeHumidity(raw):0.#}%";
            case "electric-power":
            case "power":
            case "surge-power":
            {
                // 功率倍率（kW / 0.01W 定点数）已经在 ValueScale 里折算好，这里只负责排版
                var watts = value;
                return watts >= 1000 ? $"{watts:0}W" : $"{watts:0.#}W";
            }
            case "power-consumption":
            case "energy-consumption":
                return value >= 100 ? $"{value:0}度" : $"{value:0.##}度";
            case "voltage":
            case "electric-voltage":
                return $"{FormatNumber(NormalizeVoltage(value))}V";
            case "electric-current":
            case "current":
                return value >= 1 ? $"{FormatNumber(value)}A" : $"{TrimTrailingZeros(value, 3)}A";
            // 路由器的下载 / 上传速度：固件按 KB/s 上报，过 1 兆再折成 MB/s；倍率在这之后乘
            case "download-speed":
            case "upload-speed":
                return FormatSpeed(value * ratio);
            case "connected-device-number":
                return $"{value:0} 台";
            // 甲醛等小数读数常低于 0.1（如 0.003 mg/m³）；一位小数会被抹成 0。
            // 保留有效小数，去掉末尾的 0，例如 0.003、0.05、1.2；整数仍显示整数。
            case "hcho":
            case "hcho-density":
                return $"{TrimTrailingZeros(value, 3)}{UnitOf(p)}";
            // 照度多为整数（0–12000 lx），读数直接取整；个位数的小数只保留一位，避免「0lx」。
            // 门窗传感器 2 代只报弱 / 强两档（带 value-list），按档位文案显示，不显示成「1 lx」
            case "illuminance":
            case "illumination":
            case "light-level":
            case "light-intensity":
            case "lux":
                return p.Options.Count > 0
                    ? FormatLightLevel(p, raw)
                    : $"{FormatNumber(value)}{UnitOf(p)}";
        }
        return $"{FormatNumber(value)}{UnitOf(p)}";
    }

    /// <summary>网速改按 MB/s 显示的门槛：1 兆 = 1024 KB/s。</summary>
    public const double SpeedMegabyteThreshold = 1024;

    /// <summary>
    /// 路由器实时网速：固件按 KB/s 上报，低于 1 兆照原值显示；过 1 兆换成 MB/s，
    /// 换算仍按 KB 的 1024 进制（5241 → 5.12 MB/s），不按十进制 1000 折算。
    /// </summary>
    public static string FormatSpeed(double kbps) =>
        kbps >= SpeedMegabyteThreshold
            ? $"{TrimTrailingZeros(kbps / 1024, 2)} MB/s"
            : $"{TrimTrailingZeros(kbps, 2)} KB/s";

    /// <summary>
    /// 卡片读数标签的展示文字：路由器的下载 / 上传两枚标签只差数字，分不出方向，
    /// 前面各加一枚 ↓ / ↑。详情读数卡有标题兜底，不套这一层。
    /// </summary>
    public static string TagText(string metricKey, string text) => metricKey switch
    {
        "download-speed" => $"↓ {text}",
        "upload-speed" => $"↑ {text}",
        _ => text
    };

    /// <summary>通用读数：一位小数；末尾是 0 就按整数显示。</summary>
    private static string FormatNumber(double value) =>
        Math.Abs(value) >= 1000 ? $"{value:0}" : $"{value:0.#}";

    /// <summary>去掉固定小数位格式末尾的 0 和多余小数点，避免出现 0.0030 / 1.20 这类尾巴。</summary>
    private static string TrimTrailingZeros(double value, int decimals) =>
        value.ToString($"0.{"".PadRight(decimals, '0')}", CultureInfo.InvariantCulture)
             .TrimEnd('0').TrimEnd('.');
}
