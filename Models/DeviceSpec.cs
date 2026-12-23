// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MiHomeHub.Models;

/// <summary>通用规格属性的控件形态，由 format / value-list / value-range 决定。</summary>
public enum SpecControlKind
{
    /// <summary>bool 属性 → 开关。</summary>
    Toggle,

    /// <summary>带 value-range 的数值 → 滑杆。</summary>
    Slider,

    /// <summary>带 value-list 的数值 → 下拉。</summary>
    Choice,

    /// <summary>无法编辑的属性（只读值、无范围的数值、字符串）→ 只读展示。</summary>
    Value
}

public sealed class SpecOptionDef
{
    public required int Value { get; init; }

    /// <summary>展示用标签：中文 comment 优先，英文标签已按词表中文化。</summary>
    public required string Label { get; init; }

    /// <summary>
    /// 规格原文标签（未中文化、未清理括号）。浴霸这类按语义挑档位的设备要同时认
    /// 「制热 / Heat」两种写法，只靠中文化后的标签会把英文规格机型的模式认丢。
    /// </summary>
    public string RawLabel { get; init; } = "";
}

/// <summary>规格里的一个属性（已展平，带所属服务信息）。</summary>
public sealed class SpecPropertyDef
{
    public int Siid { get; init; }
    public int Piid { get; init; }

    /// <summary>属性短名（urn 第 4 段），如 on / brightness / target-temperature。</summary>
    public required string Name { get; init; }

    /// <summary>展示名：云端中文 description，缺失时退回短名。</summary>
    public required string Desc { get; init; }

    /// <summary>未做括号/长度清理的原始展示名，供悬停气泡展示完整含义；为空时回落 <see cref="Desc"/>。</summary>
    public string RawDesc { get; init; } = "";

    /// <summary>所属服务的短名与中文名，用于分组标题。</summary>
    public required string ServiceName { get; init; }
    public required string ServiceDesc { get; init; }

    /// <summary>
    /// 规格自己给的服务名原文（如净水器的「复合滤芯 PPC」「RO400G反渗透滤芯」）：
    /// 一机多芯时属性描述全一样，只有它分得清是哪一支。
    /// </summary>
    public string ServiceLabel { get; init; } = "";

    /// <summary>bool / int / uint8 / uint16 / uint32 / float / string …</summary>
    public required string Format { get; init; }

    public bool Readable { get; init; }
    public bool Writable { get; init; }

    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; } = 1;
    public bool HasRange { get; init; }

    /// <summary>档位 / 数字模式这类小整数范围：用胶囊步进器加减或手输，不铺滑杆。</summary>
    public bool PreferStepper { get; init; }

    public List<SpecOptionDef> Options { get; init; } = new();

    /// <summary>
    /// 值表里至少有一档写了人话（不是回落的纯数字）。路由器这类规格常只声明一档空名字的
    /// 枚举（加密强度只有 0），画成胶囊/下拉也选不出别的，调用方据此把这些项收起来。
    /// </summary>
    public bool HasReadableOptions => Options.Any(o =>
        !string.Equals(o.Label, o.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));

    /// <summary>
    /// RGB 颜色属性（unit=rgb 或 color 的 24 位值域）：界面给色块 + 调色盘，
    /// 不再铺一条 0–16777215 的滑杆。
    /// </summary>
    public bool IsColor { get; init; }

    /// <summary>
    /// 这台设备的规格里读不出可用的档位名，界面不铺这一行（目前只有路由器会这样标记）。
    /// 保留属性本身：场景/自动化仍能按数值下发。
    /// </summary>
    public bool HideFromPanel { get; set; }

    /// <summary>展示单位，规格未给出时按属性名兜底（温度 °C、湿度 % 等）。</summary>
    public string Unit { get; init; } = "";

    /// <summary>
    /// 耗电量计数器的单位倍率：规格描述写「单位:0,01Kwh」的为 0.01、写「单位:1Wh」的为 0.001，
    /// 其余计数器按度（1）。值本身是整数计数器，不乘这个倍率就会把 62 度的月用电读成 61921 度。
    /// 非耗电量属性恒为 1。个别第三方型号的单位说明不可信，解析后再按型号校准。
    /// </summary>
    public double UnitScale { get; set; } = 1;

    /// <summary>
    /// 原始值到展示值的倍率：电流 mA→A、电压 mV→V、功率 kW→W、耗电量计数器→度。
    /// 展示与卡片读数都要乘它；写入类属性不受影响（这些计量属性都是只读）。
    /// </summary>
    public double ValueScale { get; set; } = 1;

    /// <summary>
    /// 打包属性里的 bit 段（按 uint32 从低位 0 起算）：文光汇这类插座把功率/电压塞进一个
    /// 32 位 data 属性，高 20 位是功率、低 12 位是电压；非打包属性为 -1。
    /// </summary>
    public int BitHigh { get; init; } = -1;
    public int BitLow { get; init; } = -1;

    public bool IsPacked => BitHigh >= 0 && BitLow >= 0 && BitHigh >= BitLow && BitHigh < 32;

    /// <summary>取出打包属性里的原始读数；普通属性原样返回。</summary>
    public double Decode(double raw)
    {
        if (!IsPacked) return raw;
        var value = raw <= 0 ? 0u : raw >= uint.MaxValue ? uint.MaxValue : (uint)Math.Round(raw);
        var width = BitHigh - BitLow + 1;
        var mask = width >= 32 ? uint.MaxValue : (uint)((1UL << width) - 1);
        return (value >> BitLow) & mask;
    }

    public bool IsOn => Name == "on" || Name.StartsWith("on-", StringComparison.Ordinal);

    public bool IsBool => Format == "bool";

    public bool IsNumeric => Format is "int" or "uint8" or "uint16" or "uint32" or "int8"
        or "int16" or "int32" or "int64" or "uint64" or "float" or "double";

    public bool IsText => Format == "string";

    /// <summary>电量类属性的短名（不同机型/代际的叫法）。</summary>
    public bool IsBatteryName => Name is "battery" or "battery-level" or "charge-progress"
        or "charge-level" or "battery-percentage";

    /// <summary>值域像百分比：量程落在 2–100。用来区分「电量状态量（0 低 / 1 正常）」。</summary>
    public bool LooksPercent => HasRange && Max <= 100 && Max > 1;

    public SpecControlKind Kind
    {
        get
        {
            if (IsBool) return SpecControlKind.Toggle;
            if (!IsNumeric) return SpecControlKind.Value;
            if (Options.Count > 0) return SpecControlKind.Choice;
            if (HasRange) return SpecControlKind.Slider;
            return SpecControlKind.Value;
        }
    }

    public bool InSwitchService => ServiceName is "switch" or "outlet";

    /// <summary>
    /// 环境类服务：只有这里的温度/湿度才是房间环境读数。
    /// 插座的 temperature 在 switch 服务里、浴霸的在 PTC 服务里，都是机身/进风温度，
    /// 不能混进全屋环境。
    /// </summary>
    public bool IsAmbientService => ServiceName is "environment" or "temperature-humidity-sensor"
        or "air-quality-monitor" or "air-quality"
        || ServiceName.Contains("sensor", StringComparison.Ordinal)
        || ServiceName.Contains("monitor", StringComparison.Ordinal)
        || ServiceName.Contains("environment", StringComparison.Ordinal);
}

/// <summary>规格里的一个动作。P0 只展示无入参动作。</summary>
public sealed class SpecActionDef
{
    public int Siid { get; init; }
    public int Aiid { get; init; }
    public required string Name { get; init; }

    /// <summary>所属服务的短名（video-doorbell / p2p-stream 等）。</summary>
    public string ServiceName { get; init; } = "";

    public required string Desc { get; init; }
    public required string ServiceDesc { get; init; }
    public int InputCount { get; init; }

    /// <summary>
    /// 入参属性 piid（同一服务内），顺序就是下发时 in 数组的顺序。
    /// 必须保留顺序和类型：小爱文本指令的第二个入参在规格里有的型号是 bool、有的是 uint8，
    /// 传错类型整条动作会被云端按「值错误」拒掉。
    /// </summary>
    public List<int> Inputs { get; init; } = new();
}

/// <summary>规格里的一个事件。arguments 是同一服务里作为出参的属性 piid 列表。</summary>
public sealed class SpecEventDef
{
    public int Siid { get; init; }
    public int Eiid { get; init; }

    /// <summary>事件短名（urn 第 4 段），如 lock-event。</summary>
    public required string Name { get; init; }

    /// <summary>所属服务的短名（switch-sensor / rotate-sensor 等），用来区分按键协议。</summary>
    public required string ServiceName { get; init; }

    /// <summary>展示名：中文 comment 优先，缺失时退回英文 description。</summary>
    public required string Desc { get; init; }

    public required string ServiceDesc { get; init; }

    /// <summary>出参属性（同服务的 piid），逐个对应触发源里的筛选键 prop.&lt;model&gt;.&lt;siid&gt;.&lt;piid&gt;。</summary>
    public List<int> ArgPiids { get; init; } = new();

    public string Key => $"event.{Siid}.{Eiid}";
}

/// <summary>一台设备（按 spec_type 共享）的完整规格。</summary>
public sealed class DeviceSpec
{
    /// <summary>这份规格是不是 AI 按第三方设备真实协议字段生成的优化面板（只挂到详情，不改设备核心语义）。</summary>
    public bool AiGenerated { get; set; }

    public List<SpecPropertyDef> Properties { get; } = new();
    public List<SpecActionDef> Actions { get; } = new();

    /// <summary>可做触发条件的事件（门锁的开锁、门铃、低电量等都在这里）。</summary>
    public List<SpecEventDef> Events { get; } = new();

    /// <summary>
    /// 规格里出现过的服务短名（switch-sensor / scene / inching 等）。
    /// 用来区分「墙上的按键面板」和「单路通断模块」——两者设备大类都叫 switch。
    /// </summary>
    public HashSet<string> Services { get; } = new(StringComparer.Ordinal);

    public bool HasService(string name) => Services.Contains(name);

    /// <summary>
    /// 设备带摄像头：摄像机/可视门铃会声明 p2p-stream，门锁猫眼还会带 video-doorbell；
    /// 少数机型用 camera 服务名。新一代门锁（小米智能门锁 4 Pro 双摄版等）把镜头单独挂在
    /// door-lock-camera 服务里，只认带「实时画面」属性的那种——只有录像没有直播的锁不算。
    /// 规格里没有这些服务的（如触屏音箱）只能按型号认。
    /// </summary>
    public bool HasCamera =>
        HasService("p2p-stream") || HasService("video-doorbell") || HasService("camera") ||
        Properties.Any(p => p.ServiceName == "door-lock-camera" && p.Name == "live-video-streaming");

    /// <summary>
    /// 靠电池供电：规格里有 battery 服务，或带百分比型的电量属性（battery-level / charge-progress，
    /// 值域落在 2–100）。0/1 的「低电 / 正常」这类状态量不算，免得把插电设备误认成电池设备。
    /// </summary>
    public bool HasBattery =>
        HasService("battery") || Properties.Any(p => p.IsBatteryName && p.LooksPercent);

    public bool Valid => Properties.Count > 0 || Actions.Count > 0 || Events.Count > 0;

    public SpecPropertyDef? FindProp(int siid, int piid) =>
        Properties.FirstOrDefault(p => p.Siid == siid && p.Piid == piid);

    public SpecEventDef? FindEvent(int siid, int eiid) =>
        Events.FirstOrDefault(e => e.Siid == siid && e.Eiid == eiid);

    // ===== 热水器「使用记录」：usage-report 服务 =====
    //
    // 米家热水器品类模板把每次用水的记录放在 usage-report 服务：属性 water-consumption（升）/
    // gas-consumption（m³）/ used-time（分钟）/ temperature，外加一条 usage-record 事件。
    // 早期生态链机型（如 zimi.waterheater.h01）用的是自己的叫法 single-water / single-gas，
    // 事件键也恰好落在 7.1。两套都要认，否则换了型号整台机器就被当成「没有水表气表」。

    /// <summary>「单次用水」属性：标准模板 water-consumption，老机型 single-water，单位都是升。</summary>
    public SpecPropertyDef? UsageWaterProp =>
        FindProp("single-water") ?? FindProp("water-consumption") ?? FindProp("water-used");

    /// <summary>「单次用气」属性：标准模板 gas-consumption（m³），老机型 single-gas（按 0.001 m³ 上报）。</summary>
    public SpecPropertyDef? UsageGasProp =>
        FindProp("single-gas") ?? FindProp("gas-consumption") ?? FindProp("gas-used");

    /// <summary>用气原始值折算成 m³ 的倍率。</summary>
    public double UsageGasToM3
    {
        get
        {
            if (UsageGasProp is not { } p) return 0.001;
            var unit = p.Unit ?? "";
            if (unit.Contains("m³") || unit.Contains("立方米")) return 1;
            if (unit is "L" || unit.Contains("升")) return 0.001;
            // 规格没写单位就按量程步长判：0.001 步长是按 m³ 上报，整数步长是按升上报
            if (p.HasRange && p.Step is > 0 and <= 0.001) return 1;
            return 0.001;
        }
    }

    /// <summary>一条使用记录的事件（usage-record）；没有就退回服务里的第一条多参事件。</summary>
    public SpecEventDef? UsageRecordEvent =>
        Events.FirstOrDefault(e => e.ServiceName == "usage-report" &&
                                   e.Name.Contains("usage-record", StringComparison.Ordinal))
        ?? Events.FirstOrDefault(e => e.ServiceName == "usage-report" && e.ArgPiids.Count >= 2);

    /// <summary>云端查询使用记录用的键 siid.eiid；规格里没有 usage-report 记录事件时为空。</summary>
    public string? UsageRecordEventKey =>
        UsageRecordEvent is { } evt ? $"{evt.Siid}.{evt.Eiid}" : null;

    /// <summary>这台机器的规格里有没有可查的「使用记录」入口（换型号后不再靠猜 7.1）。</summary>
    public bool HasUsageRecords => UsageRecordEvent is not null;

    /// <summary>使用记录事件每个出参对应的属性（按 piid 顺序），解析不到的项不返回。</summary>
    public List<SpecPropertyDef> UsageRecordArgs
    {
        get
        {
            var list = new List<SpecPropertyDef>();
            if (UsageRecordEvent is not { } evt) return list;
            foreach (var piid in evt.ArgPiids)
                if (Properties.FirstOrDefault(p => p.Siid == evt.Siid && p.Piid == piid) is { } prop)
                    list.Add(prop);
            return list;
        }
    }

    /// <summary>水流量：老机型叫 discharge-water（按 0.1 单位上报），标准模板叫 water-flow（L/min）。</summary>
    public SpecPropertyDef? WaterFlowProp => FindProp("discharge-water") ?? FindProp("water-flow");

    /// <summary>进水温度：老机型叫 input-water-temp，标准模板叫 input-water-temperature。</summary>
    public SpecPropertyDef? InputWaterTempProp =>
        FindProp("input-water-temp") ?? FindProp("input-water-temperature");

    /// <summary>
    /// 净水器累计制水量：老机型叫 cumu-flow-out（按毫升上报），较新的型号叫
    /// accumulated-pure-water-output（规格里多按升，个别按毫升），RO 机型还有 ro-flow-total（升）。
    /// 2024 年后的机型（如 1200G Pro / n1200g / q1200）改用 water-use-details 服务里的
    /// pure-water-output（按毫升上报），不认这个名字整台净水器就被当成没有水表。
    /// </summary>
    public SpecPropertyDef? CumuOutProp =>
        FindProp("cumu-flow-out") ?? FindProp("accumulated-pure-water-output")
        ?? FindProp("ro-flow-total") ?? FindProp("pure-water-output");

    /// <summary>多键开关的每一路可写 on；无线按键/遥控器没有可写 on，结果为空。</summary>
    public List<SpecPropertyDef> OnChannels =>
        Properties.Where(p => p.Writable && p.IsBool && p.IsOn && p.InSwitchService).ToList();

    /// <summary>
    /// 窗帘电机通道：同一台设备可能有两个 curtain 服务（布帘 / 纱帘各一路），
    /// 靠 siid 区分。普通单电机窗帘只有一条，siid 通常是 2。
    /// 规格里没有服务名时按 motor-control 属性兜底，避免第三方型号整台窗帘消失。
    /// </summary>
    public IReadOnlyList<CurtainMotorDef> CurtainMotors
    {
        get
        {
            var motors = Properties
                .Where(p => string.Equals(p.ServiceName, "curtain", StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Siid)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var motor = g.FirstOrDefault(p => p.Name == "motor-control")
                                ?? g.FirstOrDefault(p => p.Writable && p.Name.Contains("motor-control", StringComparison.Ordinal));
                    var current = g.FirstOrDefault(p => p.Readable && p.Name == "current-position")
                                  ?? g.FirstOrDefault(p => p.Readable && p.Name.Contains("current-position", StringComparison.Ordinal));
                    var target = g.FirstOrDefault(p => p.Writable && p.Name == "target-position")
                                 ?? g.FirstOrDefault(p => p.Writable && p.Name.Contains("target-position", StringComparison.Ordinal));
                    return new CurtainMotorDef(g.Key, motor?.Piid ?? 1, current?.Piid ?? 3,
                        target?.Piid ?? 0, g.First().ServiceDesc);
                })
                .ToList();

            if (motors.Count == 0)
            {
                var motor = Properties.FirstOrDefault(p => p.Writable && p.Name == "motor-control");
                if (motor != null)
                    motors.Add(new CurtainMotorDef(motor.Siid, motor.Piid, 3, 0, motor.ServiceDesc));
            }

            return motors;
        }
    }

    /// <summary>窗帘电机在规格里的 siid / piid；没有规格时为空，由设备侧回落到 siid=2。</summary>
    public sealed record CurtainMotorDef(
        int Siid,
        int MotorPiid,
        int CurrentPositionPiid,
        int TargetPositionPiid,
        string Label);

    /// <summary>可写 on（不限服务），用于给非开关设备补一个电源开关。</summary>
    public SpecPropertyDef? AnyWritableOn =>
        Properties.FirstOrDefault(p => p.Writable && p.IsBool && p.IsOn);

    /// <summary>
    /// 「添加动作」里可写属性的顺序：总开关 → 其它开关 → 常用控制（亮度 / 色温 / 模式 / 风速 / 温度…）
    /// → 其余布尔项 → 其它设置项。同名属性出现在多个服务里时，带开关的服务排在前面，
    /// 真正的总开关服务（switch / outlet）最前；同分保持规格里的原始顺序。
    /// </summary>
    public List<SpecPropertyDef> ActionWritableProperties()
    {
        var writable = Properties
            .Where(p => p.Writable && (p.IsBool || p.IsNumeric || p.IsText))
            .ToList();

        // 服务重要度：0 = 真总开关服务；1 = 带可写开关的服务；2 = 其余
        var serviceRank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in writable.Where(p => p.IsBool && p.IsOn))
        {
            var rank = p.InSwitchService ? 0 : 1;
            if (!serviceRank.TryGetValue(p.ServiceName, out var old) || rank < old)
                serviceRank[p.ServiceName] = rank;
        }

        return writable
            .Select((p, index) => (Prop: p, Index: index))
            .OrderBy(x => ActionPropRank(x.Prop))
            .ThenBy(x => serviceRank.TryGetValue(x.Prop.ServiceName, out var r) ? r : 2)
            .ThenBy(x => x.Index)
            .Select(x => x.Prop)
            .ToList();
    }

    /// <summary>动作属性的重要度：0 总开关/分路开关、1 常用控制、2 其它开关、3 其它设置。</summary>
    private static int ActionPropRank(SpecPropertyDef p)
    {
        if (p.IsBool && p.IsOn) return 0;
        if (IsCommonActionProp(p)) return 1;
        if (p.IsBool) return 2;
        return 3;
    }

    /// <summary>「加进自动化里最常写」的一批属性（空调温度、灯亮度色温、窗帘开合、音量都在内）。</summary>
    private static readonly string[] CommonActionNames =
    {
        "brightness", "color-temperature", "color-temp", "color", "mode",
        "target-temperature", "temperature", "fan-speed", "fan-level", "wind-speed",
        "speed", "swing", "horizontal-swing", "vertical-swing", "position",
        "volume", "mute", "scene", "humidity", "target-humidity"
    };

    private static bool IsCommonActionProp(SpecPropertyDef p)
    {
        if (CommonActionNames.Contains(p.Name)) return true;
        var desc = p.Desc;
        return desc.Contains("亮度") || desc.Contains("色温") || desc.Contains("模式")
            || desc.Contains("风速") || desc.Contains("温度") || desc.Contains("音量")
            || desc.Contains("开合") || desc.Contains("湿度");
    }

    public SpecPropertyDef? FindMetric(string name)
    {
        var p = Properties.FirstOrDefault(x => x.Readable && x.Name == name);
        if (p != null) return p;
        if (MetricAliases.TryGetValue(name, out var aliases))
            // 别名只认只读读数：插座规格里的「功率阈值」也常叫 power，不能被当成实时功率
            return Properties.FirstOrDefault(x => x.Readable && !x.Writable && aliases.Contains(x.Name));
        return null;
    }

    /// <summary>
    /// 只认环境类服务里的温度/湿度。设备自己的机身温度（插座过温保护、浴霸进风）虽然也叫
    /// temperature，但属于 switch / ptc-bath-heater 服务，不是房间环境读数。
    /// </summary>
    public SpecPropertyDef? FindAmbientMetric(string name)
    {
        var p = Properties.FirstOrDefault(x => x.Readable && x.IsAmbientService && x.Name == name);
        if (p != null) return p;
        if (MetricAliases.TryGetValue(name, out var aliases))
            return Properties.FirstOrDefault(x => x.Readable && !x.Writable && x.IsAmbientService &&
                aliases.Contains(x.Name));
        return null;
    }

    /// <summary>
    /// 电水壶的当前水温：kettle 服务里的 temperature。水壶的温度是水温而不是室温，
    /// 走不了 <see cref="FindAmbientMetric"/>，由卡片外显与轮询单独放行。
    /// 个别第三方水壶把服务名写成 heat-kettle 之类，按只读 temperature 兜底。
    /// </summary>
    public SpecPropertyDef? FindKettleTemperature() =>
        Properties.FirstOrDefault(p => p.Readable && p.Name == "temperature" &&
            p.ServiceName.Contains("kettle", StringComparison.OrdinalIgnoreCase))
        ?? Properties.FirstOrDefault(p => p.Readable && !p.Writable && p.Name == "temperature");

    /// <summary>
    /// 智能鱼缸的当前水温：fish-tank 服务里的 temperature（米家鱼缸 m100 的 siid=2 / piid=4）。
    /// 鱼缸服务不是环境类服务，走不了 <see cref="FindAmbientMetric"/>；它也不是室温，
    /// 由卡片外显、详情读数卡和轮询单独放行。
    /// </summary>
    public SpecPropertyDef? FindAquariumTemperature() =>
        Properties.FirstOrDefault(p => p.Readable && p.Name == "temperature" &&
            (p.ServiceName.Contains("fish-tank", StringComparison.OrdinalIgnoreCase) ||
             p.ServiceName.Contains("fishbowl", StringComparison.OrdinalIgnoreCase) ||
             p.ServiceName.Contains("aquarium", StringComparison.OrdinalIgnoreCase)))
        ?? Properties.FirstOrDefault(p => p.Readable && !p.Writable && p.Name == "temperature" &&
            p.ServiceName.Contains("tank", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 同一指标在不同厂商规格里的短名别名。米家标准名常带 `-density` 后缀
    /// （如 pm2.5-density、hcho-density），这里统一归到卡片与轮询使用的标准键。
    /// </summary>
    private static readonly Dictionary<string, string[]> MetricAliases = new(StringComparer.Ordinal)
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
        // 人体传感器 / 人在传感器的照度在米家人体传感器品类模板里叫 illumination
        ["illuminance"] = new[] { "illumination", "light-level", "light-intensity", "lux" }
    };

    /// <summary>照度属性：人体传感器用 illumination，少数三方机型用 light-level。</summary>
    public SpecPropertyDef? FindIllumination() => FindMetric("illuminance");

    /// <summary>
    /// 接触状态属性：门窗 / 门磁类设备的核心读数（contact-state）。
    /// 米家约定 true 表示磁铁贴合（门窗关闭），false 表示磁铁分开（门窗打开）。
    /// </summary>
    public SpecPropertyDef? FindContactState() => Properties.FirstOrDefault(p =>
        p.Readable && (p.IsBool || p.IsNumeric) &&
        p.Name is "contact-state" or "contact" or "door-state" or "window-state"
            or "is-open" or "open-state" or "open-closed");

    /// <summary>"有人/无人" 状态属性：人在传感器用 occupancy-status / presence，部分人体传感器也给一个 bool。</summary>
    public SpecPropertyDef? FindPresenceState() => Properties.FirstOrDefault(p =>
        p.Readable && (p.IsBool || p.IsNumeric) &&
        p.Name is "occupancy-status" or "occupancy" or "presence" or "presence-status"
            or "human-presence" or "human-presence-status" or "person-presence"
            or "has-person" or "someone-exists" or "person-exists");

    /// <summary>移动状态属性：多数人体传感器用 motion-detected / motion-state。</summary>
    public SpecPropertyDef? FindMotionState() => Properties.FirstOrDefault(p =>
        p.Readable && (p.IsBool || p.IsNumeric) &&
        p.Name is "motion-detected" or "motion-state" or "motion" or "motion-status"
            or "movement" or "move" or "has-motion");

    /// <summary>无人持续时间属性：到达设定时长后上报分钟数，有人移动时上报 0。</summary>
    public SpecPropertyDef? FindNoMotionDuration() => Properties.FirstOrDefault(p =>
        p.Readable && p.IsNumeric &&
        p.Name is "no-motion-duration" or "no-one-duration" or "no-person-duration"
            or "no-motion-time" or "no-one-time" or "unoccupied-duration"
            or "absence-duration" or "empty-duration");

    /// <summary>有人持续时间属性（人在传感器会报，单位分钟）。</summary>
    public SpecPropertyDef? FindSomeoneDuration() => Properties.FirstOrDefault(p =>
        p.Readable && p.IsNumeric &&
        p.Name is "has-someone-duration" or "someone-duration" or "has-person-duration"
            or "presence-duration" or "occupied-duration");

    public SpecPropertyDef? FindProp(string name) =>
        Properties.FirstOrDefault(x => x.Readable && x.Name == name);

    /// <summary>
    /// 耗材余量：滤芯/刷头 life-level 与电量（0–100 百分比）。
    /// 电量属性名各机型不统一，且同名不同义：净烟机 P2 的 battery-level 是
    /// 「0 低电量 / 1 正常」的状态量，真正的百分比在 charge-progress（1–100 percentage）。
    /// 所以电量只认值域落在 2–100 的属性，枚举/状态量一律不算，否则「正常」会被显示成 1%。
    /// </summary>
    public IEnumerable<SpecPropertyDef> ConsumableProps =>
        Properties.Where(p => p.Readable && p.IsNumeric && p.Options.Count == 0 &&
            (p.Name.Contains("life-level", StringComparison.Ordinal) ||
             (p.IsBatteryName && p.LooksPercent)));

    /// <summary>音箱音量属性：speaker 服务的 volume，可读可写、0–100。</summary>
    public SpecPropertyDef? SpeakerVolume =>
        Properties.FirstOrDefault(p => p.Readable && p.Writable && p.IsNumeric && p.Name == "volume");

    /// <summary>播放状态属性：play-control 服务的 playing-state（0 停止 / 1 播放中 / 2 暂停）。
    /// 音箱的 MIoT 规格里只有这个状态枚举，没有任何「曲目文本」属性 —— 歌名拿不到，界面就只报状态。</summary>
    public SpecPropertyDef? PlayingState =>
        Properties.FirstOrDefault(p => p.Readable && p.IsNumeric && p.Name == "playing-state");

    public SpecActionDef? FindAction(params string[] names) =>
        Actions.FirstOrDefault(a => names.Contains(a.Name, StringComparer.Ordinal));

    /// <summary>动作的第 index 个入参属性（in 里放的是同一服务的 piid），解析不到返回 null。</summary>
    public SpecPropertyDef? ActionInput(SpecActionDef action, int index) =>
        index >= 0 && index < action.Inputs.Count
            ? Properties.FirstOrDefault(p => p.Siid == action.Siid && p.Piid == action.Inputs[index])
            : null;

    /// <summary>
    /// 某一路开关的工作模式属性（switch.mode）。只认值表里带无线 / 凌动的，
    /// 避免把别的同名 mode（比如指示灯模式）当成按键模式。
    /// </summary>
    public SpecPropertyDef? FindSwitchMode(int siid) =>
        Properties.FirstOrDefault(p => p.Siid == siid && p.Name == "mode" && p.Options.Any(o =>
            o.RawLabel.Contains("wireless", StringComparison.OrdinalIgnoreCase) ||
            o.Label.Contains("无线", StringComparison.Ordinal) ||
            o.Label.Contains("凌动", StringComparison.Ordinal)));

    /// <summary>某一路的「翻转」动作（凌动按键按一次）：没有就返回 null。</summary>
    public SpecActionDef? FindToggleAction(int siid) =>
        Actions.FirstOrDefault(a => a.Siid == siid && a.Name == "toggle");

    /// <summary>
    /// 开机动作：红外遥控器类设备没有可写 on 属性，电源只能靠 turn-on / power-on 动作。
    /// </summary>
    public SpecActionDef? PowerOnAction => FindAction("turn-on", "power-on");

    /// <summary>关机动作，与 <see cref="PowerOnAction"/> 成对出现。</summary>
    public SpecActionDef? PowerOffAction => FindAction("turn-off", "power-off");
}
