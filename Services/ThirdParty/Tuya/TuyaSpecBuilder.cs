// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>DP 值的形态：决定「回读怎么显示」和「下发怎么写回涂鸦」。</summary>
public enum TuyaValueShape
{
    /// <summary>Boolean：开 / 关。</summary>
    Bool,

    /// <summary>整数（温度、PM2.5、计数）。</summary>
    Int,

    /// <summary>一位小数的读数：功率、按 0.1℃ 上报的温度。</summary>
    Float,

    /// <summary>亮度：涂鸦是 10–1000 的裸值，界面统一成 1–100。</summary>
    Percent,

    /// <summary>枚举：涂鸦传字符串，界面用序号（0 起）当值，写入再换回字符串。</summary>
    Enum,

    /// <summary>文本：故障描述这类只读字符串，原样展示。</summary>
    Text,
}

/// <summary>一个 DP 与本地伪 siid/piid 的对应关系。</summary>
public sealed class TuyaBinding
{
    public int Siid { get; init; }
    public int Piid { get; init; }

    /// <summary>涂鸦功能点 code，如 switch_led / bright_value / temp_set。</summary>
    public required string Code { get; init; }

    public bool Writable { get; init; }

    public TuyaValueShape Shape { get; init; }

    /// <summary>距离：亮度换算用，裸值 / 10 得到百分比。</summary>
    public double Scale { get; init; } = 1;

    /// <summary>枚举原始取值（涂鸦传的字符串），界面值是它的下标。</summary>
    public List<string> Range { get; init; } = new();

    /// <summary>枚举展示名，与 <see cref="Range"/> 等长。</summary>
    public List<string> Labels { get; init; } = new();

    /// <summary>涂鸦上报的原始值 → 界面值。</summary>
    public object? ToDisplay(JsonNode? raw)
    {
        if (raw is null) return null;
        try
        {
            switch (Shape)
            {
                case TuyaValueShape.Bool:
                    return raw.GetValueKind() == JsonValueKind.True ||
                           ToNumber(raw) is > 0 ||
                           (raw.GetValueKind() is JsonValueKind.String && raw.GetValue<string>() is "true" or "1");
                case TuyaValueShape.Enum:
                {
                    var text = raw.GetValueKind() == JsonValueKind.String
                        ? raw.GetValue<string>()
                        : raw.ToJsonString();
                    var index = Range.IndexOf(text);
                    return index >= 0 ? index : null;
                }
                case TuyaValueShape.Text:
                    return raw.GetValueKind() == JsonValueKind.String
                        ? raw.GetValue<string>()
                        : raw.ToJsonString().Trim('"');
                case TuyaValueShape.Percent:
                {
                    var number = ToNumber(raw);
                    return number is null ? null : (int)Math.Round(number.Value * Scale);
                }
                case TuyaValueShape.Float:
                {
                    var number = ToNumber(raw);
                    return number is null ? null : Math.Round(number.Value * Scale, 1);
                }
                default:
                {
                    var number = ToNumber(raw);
                    return number is null ? null : (int)Math.Round(number.Value * Scale);
                }
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>界面值 → 涂鸦要的原始值；值不在枚举里就不发（宁可不写，也不猜一个）。</summary>
    public JsonNode? ToRaw(object? display)
    {
        if (display is null) return null;
        switch (Shape)
        {
            case TuyaValueShape.Bool:
                return JsonValue.Create(display is bool b ? b : Convert.ToDouble(display) != 0);
            case TuyaValueShape.Enum:
            {
                var index = (int)Math.Round(Convert.ToDouble(display));
                return index >= 0 && index < Range.Count ? JsonValue.Create(Range[index]) : null;
            }
            case TuyaValueShape.Float:
            {
                var raw = Convert.ToDouble(display) / (Scale == 0 ? 1 : Scale);
                return JsonValue.Create(raw);
            }
            case TuyaValueShape.Percent:
                return JsonValue.Create((int)Math.Round(Convert.ToDouble(display) / Scale));
            case TuyaValueShape.Text:
                return JsonValue.Create(display.ToString() ?? "");
            default:
                return JsonValue.Create((int)Math.Round(Convert.ToDouble(display) / (Scale == 0 ? 1 : Scale)));
        }
    }

    /// <summary>
    /// 数字归一：统一走文本解析而不是 <c>GetValue&lt;double&gt;</c>——
    /// 云端与测试里传进来的可能是 int、long 或字符串，泛型取值对类型卡得很死，会直接抛。
    /// </summary>
    private static double? ToNumber(JsonNode raw) => raw.GetValueKind() switch
    {
        JsonValueKind.Number => double.TryParse(raw.ToJsonString(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null,
        JsonValueKind.String => double.TryParse(raw.GetValue<string>(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        _ => null,
    };
}

/// <summary>
/// 一台涂鸦设备翻译出来的本地形态：伪 MIoT 规格 + siid/piid 绑定表 + 卡片需要的类型信息。
/// <para>
/// 规格是<b>本地合成</b>的，不去 miot-spec.org 查：涂鸦设备没有 spec_type，
/// 云端的规格站也认不出它的 did，硬查只会拿到空规格，面板上一个控件都没有。
/// </para>
/// </summary>
public sealed class TuyaLayout
{
    public required DeviceSpec Spec { get; init; }
    public List<TuyaBinding> Bindings { get; } = new();
    public string SpecType { get; init; } = "";
    public string Category { get; init; } = "switch";

    /// <summary>可写功能点表（涂鸦 functions）：调试区「支持」那一行的来源。</summary>
    public IReadOnlyDictionary<string, TuyaSpecBuilder.TuyaFunction> Functions { get; init; } =
        new Dictionary<string, TuyaSpecBuilder.TuyaFunction>();

    /// <summary>只读状态点表（涂鸦 status）：调试区「状态」与当前值的来源。</summary>
    public IReadOnlyDictionary<string, TuyaSpecBuilder.TuyaFunction> Statuses { get; init; } =
        new Dictionary<string, TuyaSpecBuilder.TuyaFunction>();

    /// <summary>空调的本地控制参数（模式 / 温度 / 风速的键位），非空调为 null。</summary>
    public AcControlSchema? AcSchema { get; set; }

    /// <summary>面板是否由 AI 按协议字段生成（调试区会标一下）。</summary>
    public bool AiGenerated { get; init; }

    public TuyaBinding? Find(int siid, int piid) =>
        Bindings.FirstOrDefault(b => b.Siid == siid && b.Piid == piid);
}

/// <summary>
/// 涂鸦功能点 → 本地 <see cref="DeviceSpec"/> 的翻译器。
/// <para>
/// 只做「看得懂、控得住」的那几条 DP：开关、亮度、色温、模式、温度、风速、PM2.5。
/// 其余 DP 原样留在快照的 raw 里排障，不硬塞成控件——涂鸦的功能点表是厂家自定义的，
/// 猜错一个 code 就会变成一条按下去没反应的滑杆。
/// </para>
/// </summary>
public static class TuyaSpecBuilder
{
    public const string LightSpecType = ThirdPartyProjection.TuyaLightSpecType;
    public const string SwitchSpecType = ThirdPartyProjection.TuyaSwitchSpecType;
    public const string OutletSpecType = ThirdPartyProjection.TuyaOutletSpecType;
    public const string AcSpecType = ThirdPartyProjection.TuyaAcSpecType;
    public const string PurifierSpecType = ThirdPartyProjection.TuyaPurifierSpecType;
    public const string FanSpecType = ThirdPartyProjection.TuyaFanSpecType;
    public const string FeederSpecType = ThirdPartyProjection.TuyaFeederSpecType;

    /// <summary>
    /// 涂鸦品类码 → 本地归类（走 <see cref="TuyaDeviceCatalog"/>，覆盖官方标准品类表）。
    /// 认不出的品类码归到通用「涂鸦设备」，不再一律按开关处理。
    /// <para>
    /// 必须<b>幂等</b>：Provider 落库前归一化一次，<see cref="Build"/> 里还会再归一化一次，
    /// 已经归一化过的品类名也要原样认回来——灯、插座、喂食器的专用面板不能被吞掉。
    /// </para>
    /// </summary>
    public static string NormalizeCategory(string? tuyaCategory) => TuyaDeviceCatalog.Normalize(tuyaCategory);

    /// <summary>伪 spec_type：已接入的品类走原专用大类，其余品类借同名大类分流，绝不落到空调。</summary>
    public static string SpecTypeOf(string category) => category switch
    {
        "light" => LightSpecType,
        "outlet" => OutletSpecType,
        "air-conditioner" => AcSpecType,
        "air-purifier" => PurifierSpecType,
        "fan" => FanSpecType,
        "feeder" => FeederSpecType,
        "switch" => SwitchSpecType,
        _ => $"urn:miot-spec-v2:device:{category}:0000A000:tuya:1",
    };

    /// <summary>按品类与功能点表合成规格；功能点表为空时给一条最保守的开关。</summary>
    public static TuyaLayout Build(string tuyaCategory, JsonArray functions, JsonArray status)
    {
        var category = NormalizeCategory(tuyaCategory);
        var fns = ParseFunctions(functions);
        var sts = ParseFunctions(status);
        var layout = new TuyaLayout
        {
            Spec = new DeviceSpec(),
            SpecType = SpecTypeOf(category),
            Category = category,
            Functions = fns,
            Statuses = sts,
        };

        switch (category)
        {
            case "light":
                BuildLight(layout, fns, sts);
                break;
            case "air-conditioner":
                BuildAirConditioner(layout, fns, sts);
                break;
            case "air-purifier":
                BuildPurifier(layout, fns, sts);
                break;
            case "fan":
                BuildFan(layout, fns, sts);
                break;
            case "feeder":
                BuildFeeder(layout, fns, sts);
                break;
            case "switch":
            case "outlet":
                BuildSwitch(layout, fns, sts);
                break;
            default:
                // 认出来但还没做专用面板的品类（窗帘 / 热水器 / 门锁 …）：不套开关绑定、不编假控件，
                // 下面按设备自己的功能点表生成通用控件
                break;
        }

        // 已接入品类一条属性和动作都没有时，补一个总开关，至少不让卡片点不动
        if (TuyaDeviceCatalog.IsImplemented(category) && layout.Spec.Properties.Count == 0 && fns.Count > 0)
        {
            var first = fns.Values.First();
            AddProp(layout, siid: 2, piid: 1, service: "switch", serviceDesc: "开关",
                name: "on", desc: "开关", format: "bool", writable: true,
                code: first.Code, shape: TuyaValueShape.Bool);
        }

        // 专用面板没覆盖到的可写功能点也补成控件：布尔→开关、枚举→分段按钮、带量程的数值→滑杆。
        // 涂鸦的功能点表是厂家自定义的，认不出名字不等于不能用，按形态生成通用控件总比只列出来强；
        // 原始数据 / 文本类（如喂食计划）没有安全的编辑方式，只在调试区里展示，不做控件
        AddExtraControls(layout, fns);
        return layout;
    }

    /// <summary>
    /// 用 AI 生成的面板方案重建布局：只认方案里绑定到真实功能点的条目，
    /// 按 AI 给的中文名 / 分组铺控件，键位绑定沿用原功能点表，读写仍走涂鸦云 DP。
    /// 方案里没覆盖到的功能点不再自动补通用控件（否则会和 AI 分组重复）；
    /// 未校验/不合法的字段直接跳过。
    /// </summary>
    public static TuyaLayout ApplyAiPanel(TuyaLayout source, ThirdPartyAiPanelPlan plan)
    {
        var layout = new TuyaLayout
        {
            Spec = new DeviceSpec { AiGenerated = true },
            SpecType = source.SpecType,
            Category = source.Category,
            Functions = source.Functions,
            Statuses = source.Statuses,
            AiGenerated = true,
        };

        var groupServices = new Dictionary<string, (int Siid, string Name)>(StringComparer.Ordinal);
        var nextSiid = 2;
        var groupPiid = new Dictionary<int, int>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in plan.Items)
        {
            var code = (item.Field ?? "").Trim();
            if (code.Length == 0 || !seen.Add(code)) continue;

            var hasFunction = TryGet(source.Functions, code, out var fn);
            var hasStatus = TryGet(source.Statuses, code, out var st);
            if (!hasFunction && !hasStatus) continue;
            var def = hasFunction ? fn! : st!;
            // 只有校验后仍保留为可交互控件形态的字段才开放写入；
            // 无量程数值 / 文本 / 只读状态一律按读数展示，避免面板出现点不动的写入口
            var writable = hasFunction && item.Widget is "switch" or "segmented" or "slider";
            var kind = def.Type.ToLowerInvariant();
            var group = string.IsNullOrWhiteSpace(item.Group)
                ? (writable ? "控制" : "状态")
                : item.Group.Trim();

            if (!groupServices.TryGetValue(group, out var service))
            {
                var serviceName = nextSiid == 2 ? "ai-panel" : $"ai-panel-{nextSiid - 1}";
                service = (nextSiid++, serviceName);
                groupServices[group] = service;
                groupPiid[service.Siid] = 1;
            }
            var siid = service.Siid;
            var piid = groupPiid[siid]++;
            var name = UniqueName(usedNames, $"ai-{SlugOf(code)}");
            var label = string.IsNullOrWhiteSpace(item.Label) ? NameOf(code) : item.Label.Trim();

            switch (kind)
            {
                case "boolean":
                    AddProp(layout, siid, piid, service.Name, group, name, label,
                        "bool", writable, def.Code, TuyaValueShape.Bool);
                    break;
                case "enum" when def.Range.Count > 0:
                {
                    var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var option in item.Options ?? new List<ThirdPartyAiPanelOption>())
                    {
                        var value = (option?.Value ?? "").Trim();
                        if (value.Length > 0 && !string.IsNullOrWhiteSpace(option?.Label))
                            labels.TryAdd(value, option!.Label.Trim());
                    }
                    var options = new List<SpecOptionDef>(def.Range.Count);
                    for (var i = 0; i < def.Range.Count; i++)
                    {
                        var raw = def.Range[i];
                        options.Add(new SpecOptionDef
                        {
                            Value = i,
                            Label = labels.GetValueOrDefault(raw) ?? LabelOf(raw),
                            RawLabel = raw,
                        });
                    }
                    AddProp(layout, siid, piid, service.Name, group, name, label,
                        "uint8", writable, def.Code, TuyaValueShape.Enum, options: options);
                    break;
                }
                case "integer" when def.Max > def.Min:
                {
                    var scale = def.Scale > 0 ? Math.Pow(10, -def.Scale) : 1;
                    var unit = !string.IsNullOrWhiteSpace(item.Unit) ? item.Unit.Trim() : def.Unit;
                    AddProp(layout, siid, piid, service.Name, group, name, label,
                        scale < 1 ? "float" : "uint8", writable, def.Code,
                        scale < 1 ? TuyaValueShape.Float : TuyaValueShape.Int,
                        hasRange: true, min: def.Min * scale, max: def.Max * scale,
                        step: Math.Max(def.Step * scale, scale < 1 ? 0.1 : 1),
                        scale: scale, unit: unit);
                    break;
                }
                case "integer":
                {
                    // 只读 / 无量程的数值：没有安全滑杆范围，按读数展示；倍率仍按协议换算
                    var scale = def.Scale > 0 ? Math.Pow(10, -def.Scale) : 1;
                    var unit = !string.IsNullOrWhiteSpace(item.Unit) ? item.Unit.Trim() : def.Unit;
                    AddProp(layout, siid, piid, service.Name, group, name, label,
                        scale < 1 ? "float" : "uint8", writable, def.Code,
                        scale < 1 ? TuyaValueShape.Float : TuyaValueShape.Int,
                        hasRange: false, scale: scale, unit: unit);
                    break;
                }
                case "string":
                    AddProp(layout, siid, piid, service.Name, group, name, label,
                        "string", writable, def.Code, TuyaValueShape.Text);
                    break;
                // raw / 其他：调试区仍可见，面板不做控件
            }
        }

        return layout;
    }

    private static bool TryGet(
        IReadOnlyDictionary<string, TuyaFunction> map, string code, out TuyaFunction? function)
    {
        if (map.TryGetValue(code, out var value))
        {
            function = value;
            return true;
        }
        function = null;
        return false;
    }

    private static string SlugOf(string code)
    {
        var chars = code.ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-");
        return slug.Length == 0 ? "item" : slug;
    }

    private static string UniqueName(HashSet<string> used, string baseName)
    {
        if (used.Add(baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (used.Add(candidate)) return candidate;
        }
    }

    /// <summary>布局里有没有 AI 能整理成面板的字段（raw 透传块不算）。</summary>
    public static bool HasUsefulAiFields(TuyaLayout layout) =>
        layout.Functions.Values.Concat(layout.Statuses.Values).Any(IsUsefulAiField);

    /// <summary>
    /// 功能点 + 状态点表 → 通用协议字段表，交给 AI 起中文名、分组、挑控件形态。
    /// 当前值只作提示，不参与缓存签名。
    /// </summary>
    public static ThirdPartyProtocolSheet? BuildProtocolSheet(
        TuyaLayout layout,
        ThirdPartyDevice device,
        IReadOnlyDictionary<string, JsonNode?>? status)
    {
        if (!HasUsefulAiFields(layout)) return null;

        var statuses = status ?? new Dictionary<string, JsonNode?>();
        var fields = new Dictionary<string, ThirdPartyFieldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var function in layout.Functions.Values)
            fields[function.Code] = ToAiField(function, writable: true, statuses.GetValueOrDefault(function.Code));
        foreach (var state in layout.Statuses.Values)
        {
            var current = statuses.GetValueOrDefault(state.Code);
            if (fields.TryGetValue(state.Code, out var existing))
            {
                existing.CurrentValue = FormatCurrentValue(current);
                continue;
            }
            fields[state.Code] = ToAiField(state, writable: false, current);
        }

        return new ThirdPartyProtocolSheet
        {
            Brand = "tuya",
            BrandLabel = "涂鸦",
            Category = device.Category,
            TypeName = device.TypeName,
            Model = device.Model,
            DeviceName = device.Name,
            Fields = fields.Values.ToList(),
        };
    }

    private static bool IsUsefulAiField(TuyaFunction function)
    {
        var type = function.Type.ToLowerInvariant();
        return type switch
        {
            "boolean" or "integer" or "string" => true,
            "enum" => function.Range.Count > 0,
            _ => false,
        };
    }

    private static ThirdPartyFieldInfo ToAiField(
        TuyaFunction function, bool writable, JsonNode? current)
    {
        var type = function.Type.ToLowerInvariant();
        var kind = type switch
        {
            "boolean" => "bool",
            "enum" when function.Range.Count > 0 => "enum",
            "integer" => "number",
            "string" => "text",
            _ => "raw",
        };
        return new ThirdPartyFieldInfo
        {
            Key = function.Code,
            Name = function.Code,
            Kind = kind,
            Readable = true,
            Writable = writable,
            Min = function.Min,
            Max = function.Max,
            Step = function.Step,
            Scale = function.Scale,
            Unit = function.Unit,
            Options = kind == "enum" ? function.Range.ToList() : new List<string>(),
            CurrentValue = FormatCurrentValue(current),
        };
    }

    private static string FormatCurrentValue(JsonNode? raw)
    {
        if (raw is null) return "";
        var text = raw.GetValueKind() == JsonValueKind.String
            ? raw.GetValue<string>()
            : raw.ToJsonString();
        return text.Length <= 80 ? text : text[..80];
    }

    /// <summary>通用控件的伪服务号：和品类专用服务（2、3、4…）分开，抽屉里自成一「更多控制」分组。</summary>
    private const int ExtraSiid = 9;

    private static void AddExtraControls(TuyaLayout layout, Dictionary<string, TuyaFunction> fns)
    {
        var bound = layout.Bindings.Select(b => b.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var piid = 1;
        foreach (var function in fns.Values)
        {
            if (bound.Contains(function.Code)) continue;

            var type = function.Type.ToLowerInvariant();
            if (type == "boolean")
            {
                AddProp(layout, ExtraSiid, piid++, "extra-control", "更多控制",
                    NameOf(function.Code), function.Code, "bool", true,
                    function.Code, TuyaValueShape.Bool);
            }
            else if (type == "enum" && function.Range.Count > 0)
            {
                AddProp(layout, ExtraSiid, piid++, "extra-control", "更多控制",
                    NameOf(function.Code), function.Code, "uint8", true,
                    function.Code, TuyaValueShape.Enum, options: BuildOptions(function.Range));
            }
            else if (type == "integer" && function.Max > function.Min)
            {
                // 带 scale 的整数（温度、功率这类按 0.1 上报的）统一换算成小数再给滑杆
                var scale = function.Scale > 0 ? Math.Pow(10, -function.Scale) : 1;
                AddProp(layout, ExtraSiid, piid++, "extra-control", "更多控制",
                    NameOf(function.Code), function.Code, scale < 1 ? "float" : "uint8", true,
                    function.Code, scale < 1 ? TuyaValueShape.Float : TuyaValueShape.Int,
                    hasRange: true, min: function.Min * scale, max: function.Max * scale,
                    step: Math.Max(function.Step * scale, scale < 1 ? 0.1 : 1),
                    scale: scale, unit: function.Unit);
            }
            // Raw / String / 无量程的整数：没有安全的编辑方式，留给「协议能力（调试）」展示
        }
    }

    /// <summary>功能点 code → 行短名：下划线换连字符，免得和标题一模一样被当成厂商内部参数折叠掉。</summary>
    private static string NameOf(string code) => code.Replace('_', '-').ToLowerInvariant();

    /// <summary>
    /// 协议能力摘要：涂鸦的功能点表本身就是这台设备的「协议能力」，
    /// 这里排成两行只读文本（支持项 + 当前值），放进抽屉的「协议能力（调试）」，
    /// 面板上没做成控件的 DP 也能一眼看到，不用再去猜厂家自定义了哪些功能点。
    /// </summary>
    public static (string Feature, string Detail) DescribeProtocol(
        TuyaLayout layout, IReadOnlyDictionary<string, JsonNode?>? status)
    {
        var functions = layout.Functions.Values.ToList();
        var statuses = layout.Statuses.Values.ToList();
        if (functions.Count == 0 && statuses.Count == 0) return ("", "");

        var feature = functions.Count == 0
            ? ""
            : $"支持：{string.Join(" · ", functions.Select(DescribeFunction))}（{functions.Count} 项）";

        var values = statuses
            .Where(f => status != null && status.TryGetValue(f.Code, out var raw) && raw != null)
            .Select(f => $"{f.Code}={status![f.Code]!.ToJsonString().Trim('"')}")
            .ToList();
        var detail = $"{(layout.AiGenerated ? "AI 面板 · " : "")}功能表 {functions.Count + statuses.Count} 项（功能 {functions.Count} / 状态 {statuses.Count}）";
        if (values.Count > 0) detail += " · 当前值：" + string.Join(" · ", values);

        return (feature, detail);
    }

    /// <summary>一个功能点写成「code（形态）」，枚举把可选值一并列出。</summary>
    private static string DescribeFunction(TuyaFunction function)
    {
        var shape = function.Type.ToLowerInvariant() switch
        {
            "boolean" => "布尔",
            "enum" => function.Range.Count > 0 ? $"枚举：{string.Join("/", function.Range)}" : "枚举",
            "integer" => function.Max > function.Min ? $"{function.Min:0.##}–{function.Max:0.##}" : "整数",
            "string" => "文本",
            "raw" => "原始数据",
            _ => function.Type,
        };
        return shape.Length == 0 ? function.Code : $"{function.Code}（{shape}）";
    }

    private static void BuildLight(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        var on = Pick(fns, "switch_led") ?? Pick(sts, "switch_led");
        if (on != null)
            AddProp(layout, 2, 1, "light", "灯光", "on", "开关", "bool", true,
                on.Code, TuyaValueShape.Bool);

        var bright = Pick(fns, "bright_value") ?? Pick(fns, "bright_value_v2");
        if (bright != null)
        {
            // 涂鸦亮度的裸值是 10–1000：除以 10 就是百分比，写回时再乘回去
            var scale = bright.Max >= 100 ? 0.1 : 1;
            AddProp(layout, 2, 2, "light", "灯光", "brightness", "亮度", "uint8", true,
                bright.Code, TuyaValueShape.Percent, hasRange: true,
                min: scale < 1 ? 1 : bright.Min, max: scale < 1 ? 100 : bright.Max,
                step: 1, scale: scale, unit: "%");
        }

        var temp = Pick(fns, "temp_value") ?? Pick(fns, "temp_value_v2");
        if (temp != null && temp.Max > temp.Min)
            AddProp(layout, 2, 3, "light", "灯光", "color-temperature", "色温", "uint16", true,
                temp.Code, TuyaValueShape.Int, hasRange: true,
                min: temp.Min, max: temp.Max, step: Math.Max(1, temp.Step), unit: "K");
    }

    private static void BuildSwitch(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        var channels = fns.Values
            .Where(f => f.IsBool && f.Code.StartsWith("switch", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Code, StringComparer.Ordinal)
            .ToList();
        if (channels.Count == 0 && Pick(fns, "switch") is { } single) channels.Add(single);

        var siid = 2;
        foreach (var channel in channels)
        {
            var label = channels.Count == 1 ? "开关" : $"开关 {siid - 1}";
            AddProp(layout, siid, 1, layout.Category == "outlet" ? "outlet" : "switch", "开关",
                channels.Count == 1 ? "on" : $"on-{siid - 1}", label, "bool", true,
                channel.Code, TuyaValueShape.Bool);
            siid++;
        }

        // 计量插座常见的只读读数：功率 / 电压，卡片能直接显示
        AddMetric(layout, sts, "cur_power", "electric-power", "功率", "float", 3, "W", scale: 0.001);
        AddMetric(layout, sts, "cur_voltage", "voltage", "电压", "float", 4, "V", scale: 0.1);
    }

    private static void BuildAirConditioner(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        var on = Pick(fns, "switch") ?? Pick(fns, "Power");
        if (on != null)
            AddProp(layout, 2, 1, "air-conditioner", "空调", "on", "开关", "bool", true,
                on.Code, TuyaValueShape.Bool);

        var mode = Pick(fns, "mode");
        var acSchema = new AcControlSchema
        {
            Valid = true,
            ModeSiid = 2, ModePiid = 2,
            TempSiid = 2, TempPiid = 4,
            TempMin = 16, TempMax = 30, TempStep = 1,
            FanSiid = 3, FanPiid = 2,
        };

        if (mode is { Range.Count: > 0 })
        {
            AddProp(layout, 2, 2, "air-conditioner", "空调", "mode", "模式", "uint8", true,
                mode.Code, TuyaValueShape.Enum, options: BuildOptions(mode.Range));
            for (var i = 0; i < mode.Range.Count; i++)
                acSchema.Modes.Add(new AcOptionItem { Value = i, Label = LabelOf(mode.Range[i]) });
        }

        var temp = Pick(fns, "temp_set");
        if (temp != null && temp.Max > 0)
        {
            // 有的型号按 0.5℃ 上报（scale=1，裸值 160–300），换算后再给滑杆
            var scale = temp.Scale > 0 ? Math.Pow(10, -temp.Scale) : 1;
            var min = temp.Min * scale;
            var max = temp.Max * scale;
            if (min > 0) acSchema.TempMin = min;
            if (max > 0) acSchema.TempMax = max;
            var step = Math.Max(temp.Step * scale, scale < 1 ? 0.5 : 1);
            acSchema.TempStep = step;
            AddProp(layout, 2, 4, "air-conditioner", "空调", "target-temperature", "目标温度", "float", true,
                temp.Code, TuyaValueShape.Int, hasRange: true, min: min, max: max,
                step: step, unit: "℃", scale: scale);
        }

        var fan = Pick(fns, "fan_speed_enum") ?? Pick(fns, "fan_speed") ?? Pick(fns, "windspeed");
        if (fan is { Range.Count: > 0 })
        {
            AddProp(layout, 3, 2, "fan", "风速", "fan-level", "风速", "uint8", true,
                fan.Code, TuyaValueShape.Enum, options: BuildOptions(fan.Range));
            for (var i = 0; i < fan.Range.Count; i++)
                acSchema.Fans.Add(new AcOptionItem { Value = i, Label = LabelOf(fan.Range[i]) });
        }

        AddMetric(layout, sts, "temp_current", "temperature", "室内温度", "float", 1, "℃", 0.1, ambient: true);
        SetAc(layout, acSchema);
    }

    private static void BuildPurifier(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        var on = Pick(fns, "switch");
        if (on != null)
            AddProp(layout, 2, 1, "air-purifier", "净化器", "on", "开关", "bool", true,
                on.Code, TuyaValueShape.Bool);

        var mode = Pick(fns, "mode");
        if (mode is { Range.Count: > 0 })
            AddProp(layout, 2, 2, "air-purifier", "净化器", "mode", "模式", "uint8", true,
                mode.Code, TuyaValueShape.Enum, options: BuildOptions(mode.Range));

        var fan = Pick(fns, "fan_speed_enum") ?? Pick(fns, "fan_speed");
        if (fan is { Range.Count: > 0 })
            AddProp(layout, 2, 3, "air-purifier", "净化器", "fan-level", "风速", "uint8", true,
                fan.Code, TuyaValueShape.Enum, options: BuildOptions(fan.Range));

        AddMetric(layout, sts, "pm25_value", "pm2.5", "PM2.5", "uint16", 2, "μg/m³", 1, ambient: true);
        AddMetric(layout, sts, "pm25", "pm2.5", "PM2.5", "uint16", 2, "μg/m³", 1, ambient: true);
        AddMetric(layout, sts, "temp_indoor", "temperature", "室内温度", "float", 1, "℃", 0.1, ambient: true);
        AddMetric(layout, sts, "humidity", "relative-humidity", "湿度", "uint8", 1, "%", 1, ambient: true);
    }

    private static void BuildFan(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        var on = Pick(fns, "switch");
        if (on != null)
            AddProp(layout, 2, 1, "fan", "风扇", "on", "开关", "bool", true,
                on.Code, TuyaValueShape.Bool);

        var fan = Pick(fns, "fan_speed_enum") ?? Pick(fns, "fan_speed");
        if (fan is { Range.Count: > 0 })
            AddProp(layout, 2, 2, "fan", "风扇", "fan-level", "风速", "uint8", true,
                fan.Code, TuyaValueShape.Enum, options: BuildOptions(fan.Range));
    }

    /// <summary>
    /// 宠物喂食器：开关走「电源卡」，不铺 86 型按键墙（喂食器不是墙开，白色键面看着莫名其妙）；
    /// 手动出粮只列可选份数，抽屉首屏的「喂食」面板里单选份数、点「立即喂食」才下发。
    /// <para>
    /// 服务名特意不用 switch / outlet：那两者会被当成一路开关通道，抽屉里就只剩一块白键面。
    /// </para>
    /// </summary>
    private static void BuildFeeder(TuyaLayout layout, Dictionary<string, TuyaFunction> fns, Dictionary<string, TuyaFunction> sts)
    {
        const string service = "pet-feeder";
        const string serviceDesc = "喂食器";

        var on = Pick(fns, "switch") ?? Pick(fns, "Power") ?? Pick(sts, "switch");
        if (on != null)
            AddProp(layout, 2, 1, service, serviceDesc, "on", "开关", "bool", true,
                on.Code, TuyaValueShape.Bool);

        var feed = Pick(fns, "manual_feed") ?? Pick(fns, "feed_num") ?? Pick(fns, "portion");
        if (feed != null)
        {
            var min = (int)Math.Max(1, feed.Min);
            var max = feed.Max > min ? (int)feed.Max : 10;
            // 份数只列成可选项（首屏「喂食」面板里单选），选份数不下发，点「立即喂食」才出粮。
            // 上限收到 10 档：涂鸦喂食器量程常见到 20，一屏铺满反而挑不过来
            var options = Enumerable.Range(min, Math.Min(max, 10) - min + 1)
                .Select(n => new SpecOptionDef
                {
                    Value = n,
                    Label = $"{n} 份",
                    RawLabel = n.ToString(CultureInfo.InvariantCulture),
                })
                .ToList();
            AddProp(layout, 2, 2, service, serviceDesc, "manual-feed", "手动出粮", "uint8", true,
                feed.Code, TuyaValueShape.Int, options: options);
        }

        if (Pick(sts, "feed_state") is not null)
        {
            var options = new List<SpecOptionDef>
            {
                new() { Value = 0, Label = "待机中", RawLabel = "standby" },
                new() { Value = 1, Label = "喂食中", RawLabel = "feeding" },
                new() { Value = 2, Label = "喂食完成", RawLabel = "done" },
            };
            AddProp(layout, 3, 1, service, serviceDesc, "feed-state", "喂食状态", "uint8", false,
                "feed_state", TuyaValueShape.Enum, options: options);
        }

        // 电量与充电状态：喂食器大多是电池款，这两条就是「还能不能用」的全部信息
        if (Pick(sts, "battery_percentage") is { } battery)
            AddProp(layout, 3, 2, service, serviceDesc, "battery-level", "电量", "uint8", false,
                battery.Code, TuyaValueShape.Int, hasRange: true, min: 0, max: 100, step: 1, unit: "%");
        if (Pick(sts, "charge_state") is { } charge)
            AddProp(layout, 3, 3, service, serviceDesc, "charging", "充电中", "bool", false,
                charge.Code, TuyaValueShape.Bool);
    }

    /// <summary>空调的本地参数直接挂回原布局，绑定表沿用同一份。</summary>
    private static void SetAc(TuyaLayout layout, AcControlSchema schema) => layout.AcSchema = schema;    private static void AddMetric(
        TuyaLayout layout, Dictionary<string, TuyaFunction> status, string code, string name, string desc,
        string format, int piid, string unit, double scale, bool ambient = false)
    {
        if (!status.ContainsKey(code)) return;
        AddProp(layout, ambient ? 3 : 2, piid, ambient ? "environment" : "sensor", ambient ? "环境" : "读数",
            name, desc, format, false, code,
            scale == 1 && format != "float" ? TuyaValueShape.Int : TuyaValueShape.Float,
            hasRange: false, min: 0, max: 0, step: 1, unit: unit, scale: scale);
    }

    private static void AddProp(
        TuyaLayout layout, int siid, int piid, string service, string serviceDesc,
        string name, string desc, string format, bool writable, string code,
        TuyaValueShape shape, bool hasRange = false, double min = 0, double max = 0,
        double step = 1, double scale = 1, string unit = "",
        List<SpecOptionDef>? options = null)
    {
        layout.Spec.Services.Add(service);
        layout.Spec.Properties.Add(new SpecPropertyDef
        {
            Siid = siid,
            Piid = piid,
            Name = name,
            Desc = desc,
            RawDesc = desc,
            ServiceName = service,
            ServiceDesc = serviceDesc,
            Format = format,
            Readable = true,
            Writable = writable,
            Min = min,
            Max = max,
            Step = step,
            HasRange = hasRange,
            Unit = unit,
            Options = options ?? new List<SpecOptionDef>(),
        });
        layout.Bindings.Add(new TuyaBinding
        {
            Siid = siid,
            Piid = piid,
            Code = code,
            Writable = writable,
            Shape = shape,
            Scale = scale,
            Range = options?.Select(o => o.RawLabel).ToList() ?? new List<string>(),
            Labels = options?.Select(o => o.Label).ToList() ?? new List<string>(),
        });
    }

    private static List<SpecOptionDef> BuildOptions(List<string> range) =>
        range.Select((raw, index) => new SpecOptionDef
        {
            Value = index,
            Label = LabelOf(raw),
            RawLabel = raw,
        }).ToList();

    /// <summary>涂鸦枚举值的中文名；认不出就原样显示，不做音译。</summary>
    private static string LabelOf(string raw) => raw.ToLowerInvariant() switch
    {
        "cold" or "cool" => "制冷",
        "hot" or "heat" => "制热",
        "wet" or "dry" => "除湿",
        "wind" or "fan" => "送风",
        "auto" or "smart" => "自动",
        "sleep" => "睡眠",
        "normal" or "standard" => "标准",
        "strong" or "strong_wind" => "强力",
        "mid" or "middle" => "中风",
        "low" => "低风",
        "high" => "高风",
        "quiet" or "silent" => "静音",
        "manual" => "手动",
        "fresh" or "nature" => "自然风",
        "1" => "1 档",
        "2" => "2 档",
        "3" => "3 档",
        "4" => "4 档",
        "5" => "5 档",
        _ => raw,
    };

    private static TuyaFunction? Pick(Dictionary<string, TuyaFunction> map, string code) =>
        map.TryGetValue(code, out var fn) ? fn : null;

    /// <summary>功能点 / 状态点的原始定义。</summary>
    public sealed class TuyaFunction
    {
        public required string Code { get; init; }
        public string Type { get; init; } = "";
        public double Min { get; init; }
        public double Max { get; init; }
        public double Step { get; init; } = 1;
        public int Scale { get; init; }
        public string Unit { get; init; } = "";
        public List<string> Range { get; init; } = new();

        public bool IsBool => Type.Equals("Boolean", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析 functions / status 数组。涂鸦把 values 塞成<b>字符串</b>（内容才是 JSON），
    /// 个别版本又直接给对象，两种都要认。
    /// </summary>
    private static Dictionary<string, TuyaFunction> ParseFunctions(JsonArray array)
    {
        var map = new Dictionary<string, TuyaFunction>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array)
        {
            if (item is not JsonObject obj) continue;
            var code = obj["code"]?.GetValue<string>() ?? "";
            if (code.Length == 0) continue;

            var values = ParseValues(obj["values"]);
            var range = new List<string>();
            if (values?["range"] is JsonArray rangeArray)
                foreach (var value in rangeArray)
                {
                    var text = value?.GetValueKind() == JsonValueKind.String
                        ? value.GetValue<string>()
                        : value?.ToJsonString() ?? "";
                    if (text.Length > 0) range.Add(text);
                }

            map[code] = new TuyaFunction
            {
                Code = code,
                Type = obj["type"]?.GetValue<string>() ?? "",
                Min = Number(values?["min"]),
                Max = Number(values?["max"]),
                Step = Number(values?["step"]) is var s && s > 0 ? s : 1,
                Scale = (int)Number(values?["scale"]),
                Unit = values?["unit"]?.GetValue<string>() ?? "",
                Range = range,
            };
        }
        return map;
    }

    private static JsonObject? ParseValues(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonObject obj) return obj;
        if (node.GetValueKind() != JsonValueKind.String) return null;
        try
        {
            return JsonNode.Parse(node.GetValue<string>()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double Number(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.Number => node.GetValue<double>(),
        JsonValueKind.String => double.TryParse(node.GetValue<string>(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
        _ => 0,
    };
}
