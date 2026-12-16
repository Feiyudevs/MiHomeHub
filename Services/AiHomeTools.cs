// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一次对话开始时拍下的家庭快照：只放设备、场景这类展示用对象，状态仍按需现读。</summary>
public sealed record AiHomeSnapshot(
    string HomeName,
    IReadOnlyList<MijiaDevice> Devices,
    IReadOnlyList<MijiaScene> Scenes)
{
    /// <summary>界面上选中的家庭 id：新建场景要落在同一个家庭里，不能一律取第一个。</summary>
    public string HomeId { get; init; } = "";

    public static AiHomeSnapshot Empty { get; } = new("", [], []);
}

/// <summary>工具执行需要的东西：快照 + 云端客户端 + 日志出口。</summary>
public sealed class AiToolContext
{
    public required AiHomeSnapshot Snapshot { get; init; }
    public required Func<MijiaClient?> Client { get; init; }
    public Action<string>? Log { get; init; }

    /// <summary>改了场景之后让主界面重拉列表；没接线时跳过（工具结果照样返回）。</summary>
    public Func<Task>? Refresh { get; init; }
}

/// <summary>
/// P0 的只读工具集：列房间、列设备、读一台设备的当前状态、列场景与自动化。
/// <para>
/// 所有参数只收「名字」，did / siid / piid 一律本地解析——模型永远不碰硬件标识，
/// 换模型、加设备都不用改提示词。写入类工具（P1）在同名的 <c>AiHomeTools.Write.cs</c> 里，
/// 那层先把指令结成待确认计划，用户点了才下发。
/// </para>
/// </summary>
public static partial class AiHomeTools
{
    /// <summary>一次最多回多少台设备，够模型判断就够了，再多纯烧 token。</summary>
    private const int MaxDeviceRows = 60;

    /// <summary>读状态最多读多少条属性。</summary>
    private const int MaxStateProps = 14;

    /// <summary>批量读状态一次最多几台，够覆盖一层楼，再多就该先按房间缩小。</summary>
    private const int MaxBatchDevices = 12;

    /// <summary>中文不转义，省 token 也方便模型读。</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>按优先级挑常用属性：先开关与环境读数，再档位与电量。</summary>
    private static readonly string[] StatePropPriority =
    [
        "on", "brightness", "color-temperature", "mode", "target-temperature", "current-temperature",
        "temperature", "relative-humidity", "humidity", "position", "fan-level", "speed-level",
        "battery-level", "battery", "charging-state", "contact-state", "motion-state", "door-state",
    ];

    public static IReadOnlyList<AiToolSpec> Specs { get; } =
    [
        new("list_rooms", "列出当前家庭的房间及每个房间的设备数量、在线数量。",
            """
            {"type":"object","properties":{}}
            """),
        new("list_devices", "列出设备。可按房间或类型过滤；类型用中文，如 灯、空调、窗帘、开关、摄像头、传感器。",
            """
            {"type":"object","properties":{"room":{"type":"string","description":"房间名，可省略"},"type":{"type":"string","description":"设备类型，可省略"}}}
            """),
        new("get_device_state", "读一台设备的当前属性值。name 用设备名或「房间+设备名」。重名时会把候选返回给你，据此再问用户。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"设备名"}},"required":["name"]}
            """),
        new("get_device_controls", "列出这台设备能写哪些属性：开关、档位、色温、预热这类，带量程与可选值；自带动作（开始预热、自清洁）另列在 actions 里。开关类属性会标 canToggle=true，表示场景动作里 value 传 \"toggle\" 就能开→关、关→开。用来拼场景动作、触发设备动作或判断能不能控制。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"设备名"}},"required":["name"]}
            """),
        new("get_device_states", "一次读多台设备的开关与读数，最多 12 台。问「哪些灯开着」「哪些在运行」时先用 list_devices 缩小候选，再调它批量读。",
            """
            {"type":"object","properties":{"names":{"type":"array","items":{"type":"string"},"description":"设备名列表，最多 12 个"}},"required":["names"]}
            """),
        new("list_scenes", "列出场景与自动化，含启停状态、触发条件与动作摘要。kind 可选 scene（手动场景）或 automation（自动化）。",
            """
            {"type":"object","properties":{"kind":{"type":"string","enum":["scene","automation"]}}}
            """),
    ];

    public static async Task<AiToolResult> ExecuteAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct = default)
    {
        try
        {
            return call.Name switch
            {
                "list_rooms" => ListRooms(call, ctx),
                "list_devices" => ListDevices(call, ctx),
                "get_device_state" => await GetDeviceStateAsync(call, ctx, ct).ConfigureAwait(false),
                "get_device_controls" => await GetDeviceControlsAsync(call, ctx, ct).ConfigureAwait(false),
                "get_device_states" => await GetDeviceStatesAsync(call, ctx, ct).ConfigureAwait(false),
                "list_scenes" => ListScenes(call, ctx),
                _ => AiToolResult.Fail(call, $"没有这个工具：{call.Name}"),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 工具失败要把原因回给模型，让它自己换参数或向用户解释
            return AiToolResult.Fail(call, $"调用失败：{ex.Message}");
        }
    }

    // ===== list_rooms =====

    private static AiToolResult ListRooms(AiToolCall call, AiToolContext ctx)
    {
        var rows = new JsonArray();
        foreach (var group in ctx.Snapshot.Devices
                     .GroupBy(d => string.IsNullOrWhiteSpace(d.RoomName) ? "未分配房间" : d.RoomName)
                     .OrderBy(g => g.Key, StringComparer.CurrentCulture))
        {
            rows.Add(new JsonObject
            {
                ["room"] = group.Key,
                ["count"] = group.Count(),
                ["online"] = group.Count(d => d.IsOnline),
            });
        }
        return new AiToolResult(call.Id, call.Name, true, rows.ToJsonString(Json));
    }

    // ===== list_devices =====

    private static AiToolResult ListDevices(AiToolCall call, AiToolContext ctx)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var room = ReadString(args, "room");
        var type = ReadString(args, "type");

        var devices = ctx.Snapshot.Devices.AsEnumerable();
        if (room.Length > 0)
            devices = devices.Where(d => Contains(d.RoomName, room));
        if (type.Length > 0)
            devices = devices.Where(d => Contains(TypeLabel(d), type));

        var list = devices.OrderBy(d => d.RoomName, StringComparer.CurrentCulture)
                          .ThenBy(d => d.Name, StringComparer.CurrentCulture)
                          .ToList();

        var rows = new JsonArray();
        foreach (var device in list.Take(MaxDeviceRows))
        {
            rows.Add(new JsonObject
            {
                ["name"] = device.Name,
                ["room"] = device.RoomName,
                ["type"] = TypeLabel(device),
                ["online"] = device.IsOnline,
                ["state"] = CompactState(device),
            });
        }

        var result = new JsonObject
        {
            ["total"] = list.Count,
            ["devices"] = rows,
        };
        if (list.Count > MaxDeviceRows) result["truncated"] = true;
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== get_device_state =====

    private static async Task<AiToolResult> GetDeviceStateAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiToolResult.Fail(call, "缺少 name");

        var matches = ResolveDevices(ctx.Snapshot.Devices, name);
        if (matches.Count == 0)
        {
            var nearby = ctx.Snapshot.Devices
                .OrderBy(d => d.Name, StringComparer.CurrentCulture)
                .Take(8)
                .Select(d => $"{d.RoomName}·{d.Name}")
                .ToList();
            return AiToolResult.Fail(call,
                new JsonObject
                {
                    ["error"] = $"没找到「{name}」",
                    ["hint"] = "按下面的设备名再试一次，或直接问用户是哪一台",
                    ["devices"] = new JsonArray(nearby.Select(n => (JsonNode?)n).ToArray()),
                }.ToJsonString(Json));
        }

        if (matches.Count > 1)
        {
            return AiToolResult.Fail(call,
                new JsonObject
                {
                    ["error"] = $"「{name}」匹配到 {matches.Count} 台",
                    ["candidates"] = new JsonArray(matches.Select(d => (JsonNode?)$"{d.RoomName}·{d.Name}").ToArray()),
                }.ToJsonString(Json));
        }

        var device = matches[0];
        var client = ctx.Client();
        if (client is null) return AiToolResult.Fail(call, "还没登录米家");

        DeviceSpec? spec = null;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex)
        {
            // 规格拿不到就只回设备本身的信息，不把整次调用判失败
            ctx.Log?.Invoke($"读取设备规格失败：{ex.Message}");
        }

        var props = PickProps(spec).ToList();
        var values = props.Count > 0
            ? await client.GetPropsAsync(device.Did, props.Select(p => (p.Siid, p.Piid)).ToArray()).ConfigureAwait(false)
            : new Dictionary<int, object?>();

        var propRows = new JsonArray();
        foreach (var prop in props)
        {
            values.TryGetValue(prop.Siid * 1000 + prop.Piid, out var raw);
            propRows.Add(new JsonObject
            {
                ["name"] = prop.Desc,
                ["value"] = FormatValue(prop, raw),
                ["unit"] = prop.Unit,
                ["readable"] = prop.Readable,
                ["writable"] = prop.Writable,
                ["range"] = prop.HasRange ? $"{prop.Min}-{prop.Max}" : null,
                ["options"] = prop.Options.Count > 0
                    ? new JsonArray(prop.Options.Select(o => (JsonNode?)$"{o.Label}({o.Value})").ToArray())
                    : null,
            });
        }

        var result = new JsonObject
        {
            ["name"] = device.Name,
            ["room"] = device.RoomName,
            ["type"] = TypeLabel(device),
            ["online"] = device.IsOnline,
            ["model"] = device.Model,
            ["props"] = propRows,
            ["actions"] = spec is null
                ? null
                : new JsonArray(spec.Actions.Take(10).Select(a => (JsonNode?)$"{a.Desc}({a.Siid}.{a.Aiid})").ToArray()),
        };
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== get_device_controls（能写什么） =====

    private static async Task<AiToolResult> GetDeviceControlsAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiToolResult.Fail(call, "缺少 name");

        var matches = ResolveDevices(ctx.Snapshot.Devices, name);
        if (matches.Count == 0) return AiToolResult.Fail(call, $"没找到「{name}」，先用 list_devices 看看设备名");
        if (matches.Count > 1)
            return AiToolResult.Fail(call,
                $"「{name}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(d => $"{d.RoomName}·{d.Name}"))}");

        var device = matches[0];
        var client = ctx.Client();
        if (client is null) return AiToolResult.Fail(call, "还没登录米家");

        DeviceSpec? spec;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex) { return AiToolResult.Fail(call, $"读不到规格：{ex.Message}"); }
        if (spec is null) return AiToolResult.Fail(call, $"读不到 {device.Name} 的规格");

        var rows = new JsonArray();
        var writable = spec.Properties
            .Where(p => p.Writable)
            // 开关类排最前，其次枚举，再数值；纯计数类基本没人拿来写
            .OrderByDescending(p => p.IsBool)
            .ThenByDescending(p => p.Options.Count > 0)
            .Take(20);

        foreach (var prop in writable)
        {
            var row = new JsonObject
            {
                ["name"] = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc,
                ["kind"] = prop.IsBool ? "开关" : prop.Options.Count > 0 ? "枚举" : prop.Format == "string" ? "文本" : "数值",
                ["unit"] = string.IsNullOrWhiteSpace(prop.Unit) ? null : prop.Unit,
            };
            if (prop.HasRange) row["range"] = $"{prop.Min}-{prop.Max}";
            if (prop.Step > 1) row["step"] = prop.Step;
            if (prop.IsBool && FindToggleActionForProp(spec, prop) is not null) row["canToggle"] = true;
            if (prop.Options.Count > 0)
                row["options"] = new JsonArray(prop.Options.Select(o => (JsonNode?)o.Label).ToArray());
            rows.Add(row);
        }

        var result = new JsonObject
        {
            ["name"] = device.Name,
            ["room"] = device.RoomName,
            ["type"] = TypeLabel(device),
            ["online"] = device.IsOnline,
            ["controls"] = rows,
        };
        // 自带动作（开始预热、自清洁…）没法从属性看出来，单独列一份给 run_device_action 选
        if (spec.Actions.Count > 0)
            result["actions"] = new JsonArray(spec.Actions
                .Take(20)
                .Select(a => (JsonNode?)(string.IsNullOrWhiteSpace(a.Desc) ? a.Name : a.Desc))
                .ToArray());
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    // ===== get_device_states（批量读，一次最多 12 台） =====

    private static async Task<AiToolResult> GetDeviceStatesAsync(AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var names = ReadStringArray(args, "names");
        if (names.Count == 0) return AiToolResult.Fail(call, "缺少 names");

        var client = ctx.Client();
        if (client is null) return AiToolResult.Fail(call, "还没登录米家");

        var rows = new JsonArray();
        var skipped = new JsonArray();
        foreach (var name in names.Take(MaxBatchDevices))
        {
            ct.ThrowIfCancellationRequested();
            var matches = ResolveDevices(ctx.Snapshot.Devices, name);
            if (matches.Count != 1)
            {
                skipped.Add(matches.Count == 0
                    ? $"没找到「{name}」"
                    : $"「{name}」匹配到 {matches.Count} 台，名字要更具体");
                continue;
            }

            var device = matches[0];
            rows.Add(new JsonObject
            {
                ["name"] = device.Name,
                ["room"] = device.RoomName,
                ["online"] = device.IsOnline,
                ["values"] = await ReadKeyValuesAsync(client, device).ConfigureAwait(false),
            });
        }

        var result = new JsonObject
        {
            ["count"] = rows.Count,
            ["devices"] = rows,
        };
        if (skipped.Count > 0) result["skipped"] = skipped;
        if (names.Count > MaxBatchDevices) result["truncated"] = true;
        return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
    }

    /// <summary>批量读时每台只回前几条常用属性，避免一次吐十几台的全量属性。</summary>
    private static async Task<JsonObject> ReadKeyValuesAsync(MijiaClient client, MijiaDevice device)
    {
        var values = new JsonObject();
        DeviceSpec? spec = null;
        try
        {
            spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false);
        }
        catch
        {
            // 规格拿不到就只回设备名与在线状态
        }

        var props = PickProps(spec).Take(8).ToList();
        if (props.Count == 0) return values;

        var raw = await client.GetPropsAsync(device.Did, props.Select(p => (p.Siid, p.Piid)).ToArray()).ConfigureAwait(false);
        foreach (var prop in props)
        {
            raw.TryGetValue(prop.Siid * 1000 + prop.Piid, out var value);
            var text = FormatValue(prop, value);
            values[prop.Desc] = string.IsNullOrWhiteSpace(prop.Unit) ? text : $"{text}{prop.Unit}";
        }

        return values;
    }

    /// <summary>挑属性：先按固定优先级找常用项，不够再补其它可读项。</summary>
    private static IEnumerable<SpecPropertyDef> PickProps(DeviceSpec? spec)
    {
        if (spec is null) return [];

        var picked = new List<SpecPropertyDef>();
        foreach (var name in StatePropPriority)
        {
            var prop = spec.Properties.FirstOrDefault(p =>
                p.Readable && string.Equals(p.Name, name, StringComparison.Ordinal));
            if (prop is not null && !picked.Contains(prop)) picked.Add(prop);
            if (picked.Count >= MaxStateProps) break;
        }

        foreach (var prop in spec.Properties.Where(p => p.Readable && !picked.Contains(p)))
        {
            picked.Add(prop);
            if (picked.Count >= MaxStateProps) break;
        }

        return picked;
    }

    private static string FormatValue(SpecPropertyDef prop, object? raw)
    {
        if (raw is null) return "未知";
        if (raw is bool b) return b ? "开" : "关";
        if (raw is int or double)
        {
            var number = Convert.ToDouble(raw);
            if (prop.Options.Count > 0)
            {
                var option = prop.Options.FirstOrDefault(o => Math.Abs(o.Value - number) < 0.001);
                if (option is not null) return option.Label;
            }
            var scale = prop.ValueScale is > 0 and not 1 ? prop.ValueScale : 1;
            var shown = number * scale;
            return Math.Abs(shown - Math.Round(shown)) < 0.01
                ? Math.Round(shown).ToString("0")
                : shown.ToString("0.#");
        }
        return raw.ToString() ?? "";
    }

    // ===== list_scenes =====

    private static AiToolResult ListScenes(AiToolCall call, AiToolContext ctx)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var kind = ReadString(args, "kind");
        var scenes = ctx.Snapshot.Scenes.AsEnumerable();
        if (kind == "scene") scenes = scenes.Where(s => !s.IsAutomation);
        else if (kind == "automation") scenes = scenes.Where(s => s.IsAutomation);

        var rows = new JsonArray();
        foreach (var scene in scenes)
        {
            rows.Add(new JsonObject
            {
                ["name"] = scene.Name,
                ["kind"] = scene.IsAutomation ? "automation" : "scene",
                ["enabled"] = scene.Enable,
                ["trigger"] = scene.IsAutomation ? scene.TriggerSummary : null,
                ["actions"] = scene.ActionSummary,
                ["actionCount"] = scene.ActionCount,
            });
        }
        return new AiToolResult(call.Id, call.Name, true, rows.ToJsonString(Json));
    }

    // ===== 公共小工具 =====

    /// <summary>按名字找设备：完全相同 → 包含关系 → 房间+名字；返回多种命中时交给调用方反问。</summary>
    public static List<MijiaDevice> ResolveDevices(IReadOnlyList<MijiaDevice> devices, string query)
    {
        var key = Clean(query);
        if (key.Length == 0) return [];

        var exact = devices.Where(d => Clean(d.Name) == key).ToList();
        if (exact.Count > 0) return exact;

        var combined = devices.Where(d => Clean(d.RoomName + d.Name) == key
                                          || Clean(d.RoomName + "·" + d.Name) == key).ToList();
        if (combined.Count > 0) return combined;

        var partial = devices.Where(d => Clean(d.Name).Contains(key, StringComparison.Ordinal)
                                         || Clean(d.RoomName + d.Name).Contains(key, StringComparison.Ordinal)).ToList();
        return partial;
    }

    /// <summary>设备类型的中文说法，只认大类，别把型号当类型。</summary>
    public static string TypeLabel(MijiaDevice device)
    {
        if (device.IsLight) return "灯";
        if (device.IsAc) return "空调";
        if (device.IsCurtain) return "窗帘";
        if (device.IsCamera) return "摄像头";
        if (device.IsBathHeater) return "浴霸";
        if (device.IsAirer) return "晾衣架";
        if (device.IsKettle) return "电水壶";
        if (device.IsWaterHeater) return "热水器";
        if (device.IsFan) return "风扇";
        if (device.IsSwitchDevice) return "开关";
        if (device.IsPresenceLike) return "传感器";
        return "设备";
    }

    /// <summary>卡片上那行读数，没有再退回在线状态。</summary>
    private static string CompactState(MijiaDevice device)
    {
        if (!device.IsOnline) return "离线";
        return string.IsNullOrWhiteSpace(device.MetricsText) ? "在线" : device.MetricsText;
    }

    private static JsonObject ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            // 模型拼坏的参数当空对象处理，必填项检查会给出明确错误
            return new JsonObject();
        }
    }

    private static string ReadString(JsonObject args, string name)
        => args.TryGetPropertyValue(name, out var node) && node is JsonValue value
            && value.TryGetValue<string>(out var text)
            ? text.Trim()
            : "";

    private static List<string> ReadStringArray(JsonObject args, string name)
    {
        var list = new List<string>();
        if (!args.TryGetPropertyValue(name, out var node) || node is not JsonArray array) return list;
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
                list.Add(text.Trim());
        }
        return list;
    }

    private static bool Contains(string source, string keyword)
        => source.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private static string Clean(string? text)
        => (text ?? "").Replace(" ", "", StringComparison.Ordinal).Trim();
}
