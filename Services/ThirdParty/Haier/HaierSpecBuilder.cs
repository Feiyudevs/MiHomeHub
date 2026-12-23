// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty.Haier;

/// <summary>回写到海尔的形态特例：常规值按绑定形态转，这几个品类有各自的协议写法。</summary>
internal enum HaierWriteKind
{
    /// <summary>按绑定形态：布尔→true/false、枚举→原始 data、数值→int/double。</summary>
    Auto,

    /// <summary>电热水器洗浴温度：dataType Integer，云端接受字符串。</summary>
    NumberAsString,

    /// <summary>电热水器加热模式：heatingMode 是字符串，关机时先开机、等 3 秒再发。</summary>
    HeaterMode,

    /// <summary>窗帘电机三键：0 暂停 / 1 打开 / 2 关闭，翻成 onOffStatus / pause。</summary>
    CurtainMotor,
}

/// <summary>合成规格里一个属性与海尔数字模型属性的对应关系（回读 / 下发都走它）。</summary>
internal sealed class HaierBinding
{
    public int Siid { get; set; }
    public int Piid { get; set; }

    /// <summary>下发给云端的属性名。</summary>
    public string Attr { get; set; } = "";

    /// <summary>回读用的属性名；为空时读 <see cref="Attr"/>（电热水器目标温度读 targetTemperature，写洗浴温度）。</summary>
    public string? ReadAttr { get; set; }

    /// <summary>合成规格里的属性短名（on / target-temperature / status …）。</summary>
    public string PropName { get; set; } = "";

    public bool Writable { get; set; }
    public bool IsBool { get; set; }
    public bool IsOneWay { get; set; }
    public bool IsNumeric { get; set; }
    public bool IsInteger { get; set; }
    public bool IsChoice { get; set; }
    public bool HasRange { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Step { get; set; } = 1;
    public HaierWriteKind WriteKind { get; set; } = HaierWriteKind.Auto;

    /// <summary>枚举的原始选项（界面值是下标；写回用选项 data 的原始 JSON 类型）。</summary>
    public List<HaierAttributeOption> Options { get; set; } = new();

    public string ReadKey => ReadAttr ?? Attr;

    /// <summary>云端原始值文本 → 界面值（bool / 枚举下标 int / double）。</summary>
    public object? ToDisplay(string? raw)
    {
        if (raw is null) return null;
        raw = raw.Trim();
        if (IsBool)
        {
            var lower = raw.ToLowerInvariant();
            if (lower is "true" or "1" or "on") return true;
            if (lower is "false" or "0" or "off") return false;
            return null;
        }
        if (IsChoice)
        {
            for (var i = 0; i < Options.Count; i++)
                if (string.Equals(Options[i].Data, raw, StringComparison.OrdinalIgnoreCase)) return i;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            {
                for (var i = 0; i < Options.Count; i++)
                    if (double.TryParse(Options[i].Data, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                        && Math.Abs(d - num) < 0.0001) return i;
            }
            return null;
        }
        if (IsNumeric)
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        return null;
    }

    /// <summary>界面值 → 要写进云端命令的值；值不在选项里返回 null（宁可不发也不猜）。</summary>
    public object? ToPayload(object? display)
    {
        if (display is null) return null;
        if (IsBool)
        {
            if (IsOneWay) return Options.Count > 0 ? Options[0].ToPayload() : true;
            return display is bool b ? b : Math.Abs(ToNumber(display)) > 0.0001;
        }
        if (IsChoice)
        {
            var idx = (int)Math.Round(ToNumber(display));
            return idx >= 0 && idx < Options.Count ? Options[idx].ToPayload() : null;
        }
        if (IsNumeric)
        {
            var num = ToNumber(display);
            if (HasRange && Max > Min) num = Math.Clamp(num, Min, Max);
            if (WriteKind == HaierWriteKind.NumberAsString)
                return IsInteger || Step >= 1
                    ? ((long)Math.Round(num)).ToString(CultureInfo.InvariantCulture)
                    : num.ToString("0.###", CultureInfo.InvariantCulture);
            // 三元表达式两侧 long / double 会被提升成 double：显式装箱，保留整数类型（云端 dataType Integer 不收 45.0）
            return IsInteger ? (object)(long)Math.Round(num) : Math.Round(num, 3);
        }
        return display;
    }

    private static double ToNumber(object? value) => value switch
    {
        bool b => b ? 1 : 0,
        int i => i,
        long l => l,
        double d => d,
        float f => f,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0,
    };
}

/// <summary>一台海尔设备从数字模型翻译出来的本地形态：伪 MIoT 规格 + 绑定表。</summary>
internal sealed class HaierLayout
{
    public required DeviceSpec Spec { get; init; }
    public List<HaierBinding> Bindings { get; } = new();
    public string Category { get; init; } = HaierSpecBuilder.CategoryGeneric;

    public HaierBinding? Find(int siid, int piid) =>
        Bindings.FirstOrDefault(b => b.Siid == siid && b.Piid == piid);
}

/// <summary>
/// 海尔数字模型 → 本地 <see cref="DeviceSpec"/> 的翻译器（参考 banto6/haier 的 V1 解析规则）。
/// <para>
/// 通用规则：只读布尔→开关读数、只读枚举→状态读数、只读数值→数值读数；
/// 可写数值→滑杆、可写二值 LIST→开关、可写多项 LIST→下拉、可写单项布尔 LIST→按键（界面上当开关点一下）；
/// 其余只读文本类只在「协议能力（调试）」里展示。
/// </para>
/// <para>
/// 品类语义复用米家现有面板：热水器→water-heater（目标温度 / 加热模式 / 当前水温）、
/// 窗帘→curtain（电机三键 + 开合度）、洗衣机 / 干衣机 / 洗碗机→家电状态卡（status + left-time）、
/// 冰箱→只读状态摘要，其余属性统一进「更多控制」分组。
/// </para>
/// </summary>
internal static class HaierSpecBuilder
{
    public const string CategoryAc = "air-conditioner";
    public const string CategoryWaterHeater = "water-heater";
    public const string CategoryCurtain = "curtain";
    public const string CategoryWasher = "washer";
    public const string CategoryDryer = "dryer";
    public const string CategoryDishwasher = "dishwasher";
    public const string CategoryRefrigerator = "refrigerator";
    public const string CategoryGeneric = "haier-device";

    private const int MainSiid = 2;
    private const int ExtraSiid = 9;
    private const string ExtraService = "haier-extra";
    private const string ExtraServiceDesc = "更多控制";

    private static readonly string[] TempSetterCandidates = { "scourTargetTemp", "targetTemperature", "targetTemp" };

    /// <summary>品类中文短名（TypeName 兜底）。</summary>
    public static string TypeNameOf(string category) => category switch
    {
        CategoryAc => "空调",
        CategoryWaterHeater => "热水器",
        CategoryCurtain => "窗帘",
        CategoryWasher => "洗衣机",
        CategoryDryer => "干衣机",
        CategoryDishwasher => "洗碗机",
        CategoryRefrigerator => "冰箱",
        _ => "设备",
    };

    private static string ServiceNameOf(string category) => category switch
    {
        CategoryWaterHeater => "water-heater",
        CategoryCurtain => "curtain",
        CategoryWasher => "washer",
        CategoryDryer => "dryer",
        CategoryDishwasher => "dishwasher",
        CategoryRefrigerator => "refrigerator",
        _ => "device",
    };

    private static string ServiceDescOf(string category) =>
        category == CategoryGeneric ? "设备" : TypeNameOf(category);

    /// <summary>定义签名：属性名 / 读写标记 / 是否有值 / 取值形态 / 范围 / 选项变化时重建合成规格。</summary>
    public static string SignatureOf(IReadOnlyList<HaierAttributeDef> defs)
    {
        var sb = new StringBuilder(defs.Count * 64);
        foreach (var d in defs)
        {
            sb.Append(d.Name).Append('|')
                .Append(d.Readable ? 'r' : '-')
                .Append(d.Writable ? 'w' : '-')
                .Append(d.HasValue ? 'v' : '-')
                .Append('|').Append(d.Kind)
                .Append('|').Append(d.DataType)
                .Append('|').Append(d.Min.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(d.Max.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(d.Step.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(d.Desc)
                .Append('|');
            foreach (var o in d.Options)
                sb.Append(o.Data).Append(':').Append(o.Desc).Append(',');
            sb.Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// 认品类：空调按三要素；储水式电热水器 / 燃气热水器按特征属性；窗帘看 openDegree；
    /// 洗衣机 / 干衣机 / 洗碗机 / 冰箱按产品名与属性名关键字兜底，认不出归通用设备。
    /// </summary>
    public static string DetectCategory(HaierDeviceInfo info, IReadOnlyDictionary<string, HaierAttributeDef> defs)
    {
        var has = defs.ContainsKey;
        if (has("targetTemperature") && has("operationMode")
            && (has("windSpeed") || (has("windSpeedL") && has("windSpeedR"))))
            return CategoryAc;

        if ((has("outWaterTemp") && has("targetTemp"))
            || (has("targetTemperature") && has("currentTemperature") && has("heatingMode")
                && FindTemperatureSetter(defs) != null))
            return CategoryWaterHeater;

        if (has("openDegree")) return CategoryCurtain;

        var product = $"{info.ProductName} {info.DeviceType}".ToLowerInvariant();
        if (product.Contains("洗碗")) return CategoryDishwasher;
        if (product.Contains("干衣") || product.Contains("烘干机")) return CategoryDryer;
        if (product.Contains("洗烘") || product.Contains("洗衣机")) return CategoryWasher;
        if (product.Contains("冰箱") || product.Contains("冷柜")) return CategoryRefrigerator;
        if (product.Contains("热水器")) return CategoryWaterHeater;

        foreach (var name in defs.Keys)
        {
            var lower = name.ToLowerInvariant();
            if (lower.Contains("dishwash")) return CategoryDishwasher;
            if (lower.Contains("drycycle") || lower.Contains("drytime") || lower.Contains("drystatus")) return CategoryDryer;
            if (lower.Contains("washprog") || lower.Contains("washprogram") || lower.Contains("washstatus")) return CategoryWasher;
            if (lower.Contains("fridge") || lower.Contains("freezer") || lower.Contains("refrigerat")) return CategoryRefrigerator;
        }
        return CategoryGeneric;
    }

    private static HaierAttributeDef? FindTemperatureSetter(IReadOnlyDictionary<string, HaierAttributeDef> byName)
    {
        foreach (var name in TempSetterCandidates)
            if (byName.TryGetValue(name, out var def) && def.Writable && def.Kind == HaierValueKind.Step)
                return def;
        return null;
    }

    /// <summary>按品类合成规格；一条可用属性都翻不出来时返回 null（设备先按不可控展示）。</summary>
    public static HaierLayout? Build(IReadOnlyList<HaierAttributeDef> defs, string category)
    {
        if (defs.Count == 0) return null;
        var builder = new Builder(defs, category);
        builder.Build();
        return builder.Layout.Spec.Properties.Count > 0 ? builder.Layout : null;
    }

    private sealed class Builder
    {
        private readonly IReadOnlyList<HaierAttributeDef> _defs;
        private readonly Dictionary<int, int> _next = new() { [MainSiid] = 1, [ExtraSiid] = 1 };
        private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _consumed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HaierAttributeDef> _byName = new(StringComparer.Ordinal);
        private readonly string _category;
        private readonly string _service;
        private readonly string _serviceDesc;

        public HaierLayout Layout { get; }

        public Builder(IReadOnlyList<HaierAttributeDef> defs, string category)
        {
            _defs = defs;
            _category = category;
            foreach (var d in defs) _byName[d.Name] = d;
            Layout = new HaierLayout { Spec = new DeviceSpec(), Category = category };
            _service = ServiceNameOf(category);
            _serviceDesc = ServiceDescOf(category);
        }

        public void Build()
        {
            switch (_category)
            {
                case CategoryWaterHeater:
                    BuildWaterHeater();
                    break;
                case CategoryCurtain:
                    BuildCurtain();
                    break;
                case CategoryWasher:
                case CategoryDryer:
                case CategoryDishwasher:
                    BuildAppliance();
                    break;
                default:
                    AddPower(_service, _serviceDesc);
                    break;
            }
            BuildExtras();
        }

        private int NextPiid(int siid)
        {
            var piid = _next.GetValueOrDefault(siid, 1);
            _next[siid] = piid + 1;
            return piid;
        }

        private void AddProp(
            int siid, string service, string serviceDesc, string name, string desc, string format,
            bool writable, bool readable, string attr,
            bool isBool = false, bool isNumeric = false, bool isInteger = false, bool isChoice = false,
            bool isOneWay = false, HaierWriteKind writeKind = HaierWriteKind.Auto,
            string? readAttr = null, List<HaierAttributeOption>? bindingOptions = null,
            bool hasRange = false, double min = 0, double max = 0, double step = 1, string unit = "",
            List<SpecOptionDef>? options = null)
        {
            var finalName = name;
            if (!_usedNames.Add(finalName))
            {
                for (var i = 2; ; i++)
                {
                    var candidate = $"{name}-{i}";
                    if (_usedNames.Add(candidate)) { finalName = candidate; break; }
                }
            }
            var piid = NextPiid(siid);
            var binding = new HaierBinding
            {
                Siid = siid,
                Piid = piid,
                Attr = attr,
                ReadAttr = readAttr,
                PropName = finalName,
                Writable = writable,
                IsBool = isBool,
                IsOneWay = isOneWay,
                IsNumeric = isNumeric,
                IsInteger = isInteger,
                IsChoice = isChoice,
                HasRange = hasRange,
                Min = min,
                Max = max,
                Step = step > 0 ? step : 1,
                WriteKind = writeKind,
                Options = bindingOptions ?? new List<HaierAttributeOption>(),
            };
            Layout.Spec.Services.Add(service);
            Layout.Spec.Properties.Add(new SpecPropertyDef
            {
                Siid = siid,
                Piid = piid,
                Name = finalName,
                Desc = desc,
                RawDesc = desc,
                ServiceName = service,
                ServiceDesc = serviceDesc,
                Format = format,
                Readable = readable,
                Writable = writable,
                Min = min,
                Max = max,
                Step = step > 0 ? step : 1,
                HasRange = hasRange,
                Unit = unit,
                Options = options ?? new List<SpecOptionDef>(),
            });
            Layout.Bindings.Add(binding);
        }

        /// <summary>onOffStatus → 整机电源卡（on）。只认同一个布尔开关语义，其他形态交给通用控件。</summary>
        private void AddPower(string service, string serviceDesc)
        {
            if (!_byName.TryGetValue("onOffStatus", out var def)) return;
            if (_consumed.Contains(def.Name)) return;
            // 常规是 true/false 两项；少数机型的 onOffStatus 用 0/1 两项，也认成整机电源
            var zeroOne = def.Kind == HaierValueKind.List && def.Options.Count == 2
                          && (def.Options[0].Data.Trim() is "0" or "1")
                          && (def.Options[1].Data.Trim() is "0" or "1")
                          && def.Options[0].Data != def.Options[1].Data;
            if (!def.IsBinaryList && !def.IsOneWayBoolCommand && !zeroOne) return;
            if (!def.Writable && !def.Readable && !def.HasValue) return;
            _consumed.Add(def.Name);
            AddProp(MainSiid, service, serviceDesc, "on", "开关", "bool", def.Writable, true,
                attr: def.Name, isBool: true, isOneWay: def.IsOneWayBoolCommand, bindingOptions: def.Options);
        }

        private void BuildWaterHeater()
        {
            AddPower(_service, _serviceDesc);

            // 储水式电热水器：targetTemperature 多为只读，实际用可写的洗浴温度（scourTargetTemp）控温
            var hasHeatingMode = _byName.ContainsKey("heatingMode");
            var electricSetter = hasHeatingMode
                                 && (_byName.ContainsKey("targetTemperature") || _byName.ContainsKey("currentTemperature"))
                ? FindTemperatureSetter(_byName)
                : null;
            var isElectric = electricSetter != null;

            var target = isElectric
                ? electricSetter
                : _byName.GetValueOrDefault("targetTemp") ?? electricSetter;
            if (target != null && target.Writable && target.Kind == HaierValueKind.Step && target.IsNumericDataType)
            {
                _consumed.Add(target.Name);
                var readAttr = target.Name;
                if (isElectric && _byName.TryGetValue("targetTemperature", out var shown) && shown.Readable)
                {
                    readAttr = "targetTemperature";
                    if (!string.Equals(readAttr, target.Name, StringComparison.Ordinal)) _consumed.Add(readAttr);
                }
                var hasRange = target.Max > target.Min;
                AddProp(MainSiid, _service, _serviceDesc, "target-temperature", "目标温度",
                    target.IsInteger ? "int" : "float", true, true, attr: target.Name,
                    isNumeric: true, isInteger: target.IsInteger,
                    writeKind: isElectric ? HaierWriteKind.NumberAsString : HaierWriteKind.Auto,
                    readAttr: readAttr, hasRange: hasRange, min: target.Min, max: target.Max,
                    step: target.Step > 0 ? target.Step : 1, unit: "℃");
            }

            // 当前水温：燃气看 outWaterTemp，电热水器看 currentTemperature
            var current = isElectric
                ? _byName.GetValueOrDefault("currentTemperature") ?? _byName.GetValueOrDefault("outWaterTemp")
                : _byName.GetValueOrDefault("outWaterTemp") ?? _byName.GetValueOrDefault("currentTemperature");
            if (current != null && current.Readable)
            {
                _consumed.Add(current.Name);
                AddProp(MainSiid, _service, _serviceDesc, "temperature", "当前水温", "float",
                    false, true, attr: current.Name, isNumeric: true, unit: "℃");
            }

            // 加热模式（heatingMode）：data == "0" 是「未设置」，不作为可选模式
            if (isElectric && _byName.TryGetValue("heatingMode", out var hm) && hm.IsList)
            {
                var options = hm.Options.Where(o => !IsZeroOption(o)).ToList();
                if (options.Count > 0)
                {
                    _consumed.Add(hm.Name);
                    AddProp(MainSiid, _service, _serviceDesc, "mode", "加热模式", "uint8", true, true,
                        attr: hm.Name, isChoice: true, writeKind: HaierWriteKind.HeaterMode,
                        bindingOptions: options, options: MapOptions(options));
                }
            }
        }

        private void BuildCurtain()
        {
            if (!_byName.TryGetValue("openDegree", out var degree)) return;
            var hasOnOff = _byName.TryGetValue("onOffStatus", out var onOff);
            var hasPause = _byName.TryGetValue("pause", out var pause);
            var motorWritable = hasOnOff || hasPause || degree.Writable;

            var hasRange = degree.Kind == HaierValueKind.Step && degree.Max > degree.Min;
            var min = hasRange ? degree.Min : 0;
            var max = hasRange ? degree.Max : 100;
            var step = degree.Step > 0 ? degree.Step : 1;

            if (motorWritable)
            {
                // 三键指令：界面值 0 暂停 / 1 打开 / 2 关闭（MijiaDevice.ParseMotorValues 按 Label/RawLabel 识别）
                _consumed.Add("onOffStatus");
                _consumed.Add("pause");
                var motorOptions = new List<SpecOptionDef>
                {
                    new() { Value = 0, Label = "暂停", RawLabel = "pause" },
                    new() { Value = 1, Label = "打开", RawLabel = "open" },
                    new() { Value = 2, Label = "关闭", RawLabel = "close" },
                };
                AddProp(MainSiid, _service, _serviceDesc, "motor-control", "窗帘控制", "uint8", true, false,
                    attr: "onOffStatus", isChoice: true, writeKind: HaierWriteKind.CurtainMotor,
                    options: motorOptions);
            }

            _consumed.Add(degree.Name);
            var format = degree.Kind == HaierValueKind.Step && !degree.IsInteger ? "float" : "uint8";
            AddProp(MainSiid, _service, _serviceDesc, "current-position", "当前开合度", format, false, true,
                attr: degree.Name, isNumeric: true, isInteger: degree.IsInteger,
                hasRange: hasRange, min: min, max: max, step: step, unit: "%");
            if (degree.Writable || motorWritable)
            {
                AddProp(MainSiid, _service, _serviceDesc, "target-position", "目标开合度", format, true, true,
                    attr: degree.Name, isNumeric: true, isInteger: degree.IsInteger,
                    hasRange: true, min: min, max: max, step: step, unit: "%");
            }
        }

        private void BuildAppliance()
        {
            AddPower(_service, _serviceDesc);

            var status = PickStatusDef();
            if (status != null)
            {
                _consumed.Add(status.Name);
                AddProp(MainSiid, _service, _serviceDesc, "status", "工作状态", "uint8", false, true,
                    attr: status.Name, isChoice: true, bindingOptions: status.Options,
                    options: MapOptions(status.Options));
            }

            var left = PickLeftTimeDef();
            if (left != null)
            {
                _consumed.Add(left.Name);
                AddProp(MainSiid, _service, _serviceDesc, "left-time", "剩余时间",
                    left.IsInteger ? "int" : "float", false, true, attr: left.Name,
                    isNumeric: true, isInteger: left.IsInteger, unit: LeftTimeUnitOf(left));
            }
        }

        private HaierAttributeDef? PickStatusDef()
        {
            HaierAttributeDef? fallback = null;
            foreach (var def in _defs)
            {
                if (_consumed.Contains(def.Name)) continue;
                if (!def.Readable || def.Kind != HaierValueKind.List || def.Options.Count == 0) continue;
                if (def.Name.Equals("partitionwashstatus", StringComparison.OrdinalIgnoreCase)) continue;
                var lower = def.Name.ToLowerInvariant();
                if (lower.Contains("status") || lower.Contains("stage") || lower.Contains("phase"))
                    return def;
                if (LooksLikeWorkStatus(def)) fallback ??= def;
            }
            return fallback;
        }

        private static bool LooksLikeWorkStatus(HaierAttributeDef def)
        {
            foreach (var option in def.Options)
            {
                var label = option.Desc;
                if (label.Contains("运行") || label.Contains("洗涤") || label.Contains("漂洗")
                    || label.Contains("脱水") || label.Contains("烘干") || label.Contains("干燥")
                    || label.Contains("完成") || label.Contains("待机") || label.Contains("结束")
                    || label.Contains("工作中") || label.Contains("预约"))
                    return true;
            }
            return false;
        }

        private HaierAttributeDef? PickLeftTimeDef()
        {
            foreach (var def in _defs)
            {
                if (_consumed.Contains(def.Name)) continue;
                if (!def.Readable || def.Kind != HaierValueKind.Step) continue;
                var lower = def.Name.ToLowerInvariant();
                if (lower.Contains("total") || lower.Contains("delay") || lower.Contains("appoint")
                    || lower.Contains("book") || lower.Contains("set"))
                    continue;
                if (lower.Contains("left") || lower.Contains("remain") || lower.Contains("surplus")
                    || lower.Contains("residual") || lower.Contains("resttime") || lower.Contains("rest-time"))
                    return def;
                if (def.Desc.Contains("剩余时间", StringComparison.Ordinal)) return def;
            }
            return null;
        }

        private static string LeftTimeUnitOf(HaierAttributeDef def)
        {
            var text = $"{def.Desc} {def.Name}";
            if (text.Contains("小时") || text.Contains("hour", StringComparison.OrdinalIgnoreCase)) return "小时";
            if (text.Contains("秒") || text.Contains("second", StringComparison.OrdinalIgnoreCase)) return "秒";
            return "分钟";
        }

        /// <summary>剩余属性 -> 通用控件（布尔开关 / 可写数值 / 下拉 / 只读读数），归入「更多控制」。</summary>
        private void BuildExtras()
        {
            foreach (var def in _defs)
            {
                if (_consumed.Contains(def.Name)) continue;
                if (!def.HasValue && !def.Writable) continue;   // 参考实现同样忽略没有 value 的属性
                if (!def.Readable && !def.Writable) continue;

                var name = NextExtraName(def.Name);
                var label = string.IsNullOrWhiteSpace(def.Desc) ? def.Name : def.Desc.Trim();

                if (def.IsBinaryList || def.IsOneWayBoolCommand)
                {
                    AddProp(ExtraSiid, ExtraService, ExtraServiceDesc, name, label, "bool",
                        def.Writable, true, attr: def.Name, isBool: true,
                        isOneWay: def.IsOneWayBoolCommand, bindingOptions: def.Options);
                    continue;
                }

                if (def.Writable && def.Kind == HaierValueKind.Step && def.IsNumericDataType && def.Max > def.Min)
                {
                    AddProp(ExtraSiid, ExtraService, ExtraServiceDesc, name, label,
                        def.IsInteger ? "int" : "float", true, true, attr: def.Name,
                        isNumeric: true, isInteger: def.IsInteger, hasRange: true,
                        min: def.Min, max: def.Max, step: def.Step > 0 ? def.Step : 1, unit: GuessUnit(def));
                    continue;
                }

                if (def.IsList && def.Options.Count > 0)
                {
                    // 洗碗机 / 洗衣机的洗涤程序属性云端常标成只读，实际可写（参考实现同样强制开放）
                    var writable = def.Writable || IsWritableProgramAttr(def.Name);
                    if (!writable && !def.Readable) continue;
                    AddProp(ExtraSiid, ExtraService, ExtraServiceDesc, name, label, "uint8",
                        writable, true, attr: def.Name, isChoice: true,
                        bindingOptions: def.Options, options: MapOptions(def.Options));
                    continue;
                }

                if (def.Readable && def.Kind == HaierValueKind.Step && def.HasValue)
                {
                    AddProp(ExtraSiid, ExtraService, ExtraServiceDesc, name, label,
                        def.IsInteger ? "int" : "float", false, true, attr: def.Name,
                        isNumeric: true, isInteger: def.IsInteger, unit: GuessUnit(def));
                }
            }
        }

        private static bool IsWritableProgramAttr(string name) =>
            name.Equals("washprog", StringComparison.OrdinalIgnoreCase)
            || name.Equals("partitionwashstatus", StringComparison.OrdinalIgnoreCase)
            || name.Equals("runningmode", StringComparison.OrdinalIgnoreCase)
            || name.Equals("drycycle", StringComparison.OrdinalIgnoreCase);

        private string NextExtraName(string attr)
        {
            var chars = new StringBuilder(attr.Length + 6);
            chars.Append("haier-");
            foreach (var ch in attr)
            {
                if (ch < 128 && char.IsLetterOrDigit(ch)) chars.Append(char.ToLowerInvariant(ch));
                else chars.Append('-');
            }
            var slug = chars.ToString().Trim('-');
            if (slug.Length == 0) slug = "haier-attr";
            while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-");
            return slug;
        }

        private static List<SpecOptionDef> MapOptions(IReadOnlyList<HaierAttributeOption> options) =>
            options.Select((o, i) => new SpecOptionDef
            {
                Value = i,
                Label = string.IsNullOrWhiteSpace(o.Desc) ? o.Data : o.Desc.Trim(),
                RawLabel = o.Data,
            }).ToList();

        private static bool IsZeroOption(HaierAttributeOption option) =>
            option.Data.Trim() is "0" || option.Data.Trim() is "false";

        private static string GuessUnit(HaierAttributeDef def)
        {
            var text = $"{def.Desc} {def.Name}";
            if (text.Contains("温度") || def.Name.Contains("Temp", StringComparison.OrdinalIgnoreCase)) return "℃";
            if (text.Contains("湿度")) return "%";
            if (text.Contains("用电量") || text.Contains("耗电量") || text.Contains("电量")) return "kWh";
            if (text.Contains("用水量") || text.Contains("用气量") || text.Contains("水量")) return "L";
            if (text.Contains("功率")) return "W";
            if (text.Contains("时间") || text.Contains("时长")) return "分钟";
            return "";
        }
    }
}