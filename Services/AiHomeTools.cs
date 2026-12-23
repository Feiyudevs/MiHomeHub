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

    /// <summary>
    /// 开着「监控显示所有家庭」时拉进来的其他家庭摄像头（带家庭名）：
    /// 只给「看画面」工具用，不进设备清单，也不参与控制。
    /// </summary>
    public IReadOnlyList<(MijiaDevice Device, string HomeName)> ExtraCameras { get; init; } = [];

    public static AiHomeSnapshot Empty { get; } = new("", [], []);
}

/// <summary>工具执行需要的东西：快照 + 云端客户端 + 日志出口。</summary>
public sealed class AiToolContext
{
    public required AiHomeSnapshot Snapshot { get; set; }
    public required Func<MijiaClient?> Client { get; init; }
    public Action<string>? Log { get; init; }

    /// <summary>改了场景之后让主界面重拉列表；没接线时跳过（工具结果照样返回）。</summary>
    public Func<Task>? Refresh { get; init; }

    /// <summary>用户这一轮的原话：用来核对「用户点名了几台设备，动作里却漏了一台」。</summary>
    public string UserText { get; init; } = "";

    /// <summary>
    /// 抓一帧摄像头当前画面（交给宿主真正去连流 / 抠当前帧）；
    /// 没接线时抓帧工具直接汇报不可用，免得模型自己编画面。
    /// </summary>
    public Func<MijiaDevice, CancellationToken, Task<(string? Path, string? Error)>>? CaptureCamera { get; init; }

    /// <summary>
    /// 转摄像头云台（宿主负责借正在播的会话或临时起流，转完可按需要抓一帧）；
    /// 没接线时转镜头工具直接汇报不可用。
    /// </summary>
    public Func<MijiaDevice, CameraPtzMoveRequest, bool, CancellationToken, Task<CameraPtzMoveResult>>? MoveCameraPtz { get; init; }

    /// <summary>当前模型能不能收图片：不支持时抓了帧也看不了，工具提前拒绝。</summary>
    public bool SupportsVision { get; init; } = true;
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
        new("get_device_triggers", "列出这台设备能做自动化触发/状态条件的项：状态变化（开关、模式、门磁…及可选值）、设备事件（单击、开锁…及可筛选的参数）和数值项 numbers（来自米家官方场景卡片：温度、湿度等，带 range 量程、operators 可用比较符、as_condition 能否当条件、sustained 能否带持续时长，可能为空）。建自动化的 trigger 或 conditions 前先查它，按设备实际有的项来：没有事件的设备往往有开关/模式状态可以用，数值阈值必须用 numbers 里列出的项。",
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
        new("audit_home", "给全屋做体检：统计设备在线数，找出离线设备、低电量/耗材、引用了不存在或离线设备的场景/自动化、空动作场景、内容重复的场景、停用的自动化、从未出现在场景里的灯。只读本地快照不读实时属性；focus 可选 devices 或 scenes 只看一类。",
            """
            {"type":"object","properties":{"focus":{"type":"string","enum":["devices","scenes"]}}}
            """),
        new("diagnose_device", "排查一台设备的故障：返回是否在线、当前读数（在线且已登录时）、同房间其他设备的在线情况、电量/耗材、引用它的场景，以及按可能性排好序的排查步骤。用户说某设备不亮、没反应、离线、控制不了时先调它。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"设备名，可用完整名或房间+名字"}},"required":["name"]}
            """),
        new("lookup_device_model", "按照片或铭牌上认出的设备型号 / 名称反查米家规格与可写属性：先在你家设备清单里找同型号或同名设备（返回真实名称、房间、在线状态、可写属性与自带动作），找不到再按 MIoT 型号查米家公开规格库（返回品类、可写属性与自带动作）。只读。用户发设备照片、铭牌、包装盒问「这是什么设备 / 什么型号 / 能控制什么」，或从设备详情页点「问 AI」问某台设备时先调它。model 传型号原文（如 lumi.acpartner.mcn02、xiaomi.aircondition.xxx）；query 可传中文名称或品类（如 空调、吸顶灯）。两个至少传一个。",
            """
            {"type":"object","properties":{"model":{"type":"string","description":"型号编码原文，如 lumi.acpartner.mcn02"},"query":{"type":"string","description":"设备名称或品类，如 空调、吸顶灯，可省略"}}}
            """),
        new("capture_camera_frame", "抓一台摄像头当前的实时画面给 AI 看，返回画面里能看到的图片（附在下一轮消息里）。只读。用户问「看看门口摄像头现在什么情况」「门口有人吗」「孩子房间现在怎么样」这类要看摄像头画面的问题时调它。name 传摄像头设备名（清单里的名字，如 门口摄像头）；不知道是哪台就先 list_devices 找摄像头。正在播放的画面直接抓当前帧；没在播放时会临时连一次实时流抓第一帧（约几秒后自动停）。摄像头离线、当前模型不支持识图或抓不到画面时会返回原因，照实告诉用户，不要猜画面内容。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"摄像头设备名，如 门口摄像头"}},"required":["name"]}
            """),
        new("ptz_camera", "远程转动带云台的摄像头：left 左 / right 右 / up 上 / down 下。amount=max 转到该方向尽头（最左/最右/最上/最下），medium 转一段，small 挪一点（默认）；用户说了具体角度时改传 angle（水平角度，度）或 elevation（仰角，度）。用户说「把书房摄像头转到最左边」「往右转一点」「镜头抬高点」「转到右边看看情况」时调它。转完会抓一张转完后的当前画面随下一条消息附上（当前模型支持识图时）：有图就等拿到图再回答画面内容，只描述确实看得到的东西。摄像头离线、这台没云台/转不动或抓不到画面时按返回原因如实说明。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"摄像头设备名，如 书房摄像头"},"direction":{"type":"string","enum":["left","right","up","down"],"description":"往哪边转"},"amount":{"type":"string","enum":["small","medium","max"],"description":"转多少：small 挪一点（默认）、medium 转一段、max 转到该方向尽头"},"angle":{"type":"number","description":"可选：目标水平角度（度）"},"elevation":{"type":"number","description":"可选：目标仰角（度）"}},"required":["name"]}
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
                "get_device_triggers" => await GetDeviceTriggersAsync(call, ctx, ct).ConfigureAwait(false),
                "get_device_states" => await GetDeviceStatesAsync(call, ctx, ct).ConfigureAwait(false),
                "list_scenes" => ListScenes(call, ctx),
                "audit_home" => AuditHomeTool(call, ctx),
                "diagnose_device" => await DiagnoseDeviceAsync(call, ctx, ct).ConfigureAwait(false),
                "lookup_device_model" => await LookupDeviceModelAsync(call, ctx, ct).ConfigureAwait(false),
                "capture_camera_frame" => await CaptureCameraFrameAsync(call, ctx, ct).ConfigureAwait(false),
                "ptz_camera" => await MoveCameraPtzAsync(call, ctx, ct).ConfigureAwait(false),
                "read_link" => await ReadLinkToolAsync(call, ct).ConfigureAwait(false),
                "list_skills" => ListSkillsTool(call),
                "search_skill" => await SearchSkillToolAsync(call, ct).ConfigureAwait(false),
                "load_skill" => LoadSkillTool(call),
                "read_skill_file" => ReadSkillFileTool(call),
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
        {
            // 房间按现有房间名和同义叫法解析（「主卧室」→「主卧」），解析不出来再退回字面包含
            var matchedRooms = ResolveRooms(ctx.Snapshot.Devices, room);
            devices = matchedRooms.Count > 0
                ? devices.Where(d => matchedRooms.Contains(RoomKey(d.RoomName), StringComparer.Ordinal))
                : devices.Where(d => Contains(d.RoomName, room));
        }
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

        var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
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

        var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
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
            var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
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
        => ResolveDevices(devices, query, null);

    /// <summary>
    /// 按名字找设备，userText 是用户原话（可选）：
    /// ① query 里带房间（「书房的吸顶灯」「书房主灯」「主卧室的灯带」）时，先把候选收进该房间，再去掉房间名比设备名；
    /// ② query 只说了灯型（「吸顶灯」）而命中多台时，用用户原话里提到的房间消歧；
    /// ③ 都命中不了再退到同义叫法（顶灯 ↔ 吸顶灯、射灯 ↔ 追光灯）。
    /// </summary>
    public static List<MijiaDevice> ResolveDevices(IReadOnlyList<MijiaDevice> devices, string query, string? userText)
    {
        var key = NormalizeQuery(query);
        if (key.Length == 0) return [];

        // ① 话里点名了房间：只在该房间的设备里找，名字比对时把房间拿掉（「书房的吸顶灯」→ 房间 书房 + 吸顶灯）
        var (rooms, rest) = SplitRoomInText(devices, query);
        if (rooms.Count > 0 && rest.Length > 0)
        {
            var scoped = devices.Where(d => rooms.Contains(RoomKey(d.RoomName), StringComparer.Ordinal)).ToList();
            var scopedHits = MatchByName(scoped, rest);
            if (scopedHits.Count > 0) return scopedHits;
        }

        var hits = MatchByName(devices, key);
        if (hits.Count > 0 && userText is { Length: > 0 })
        {
            // ② 只说了灯型，用户原话里点过房间（如原话「书房的吸顶灯加追光灯」，模型传「吸顶灯」「追光灯」）：按房间收窄
            var (hintRooms, _) = SplitRoomInText(devices, userText);
            if (hintRooms.Count > 0)
            {
                var narrowed = hits.Where(d => hintRooms.Contains(RoomKey(d.RoomName), StringComparer.Ordinal)).ToList();
                if (narrowed.Count > 0) return narrowed;
            }
        }
        return hits;
    }

    /// <summary>在给定范围内按名字比设备，逐级收紧：全名 → 去掉房间前缀的裸名 → 房间+名字 → 包含 → 同义叫法。</summary>
    private static List<MijiaDevice> MatchByName(IReadOnlyList<MijiaDevice> devices, string key)
    {
        var list = devices.ToList();
        if (key.Length == 0 || list.Count == 0) return [];

        var hits = list.Where(d => NormalizeQuery(d.Name) == key).ToList();
        if (hits.Count > 0) return hits;

        hits = list.Where(d => BareDeviceName(d) == key).ToList();
        if (hits.Count > 0) return hits;

        hits = list.Where(d => NormalizeQuery(d.RoomName + d.Name) == key).ToList();
        if (hits.Count > 0) return hits;

        hits = list.Where(d => NormalizeQuery(d.Name).Contains(key, StringComparison.Ordinal)
                               || BareDeviceName(d).Contains(key, StringComparison.Ordinal)
                               || NormalizeQuery(d.RoomName + d.Name).Contains(key, StringComparison.Ordinal)).ToList();
        if (hits.Count > 0) return hits;

        // 同义叫法兜底：顶灯 ↔ 吸顶灯、射灯 ↔ 追光灯、灯条 ↔ 灯带，仅当上面都没命中时才试
        var aliasKey = CanonicalAlias(key);
        if (aliasKey.Length == 0) return [];
        return list.Where(d => CanonicalAlias(d.Name).Contains(aliasKey, StringComparison.Ordinal)
                               || CanonicalAlias(d.RoomName + d.Name).Contains(aliasKey, StringComparison.Ordinal)).ToList();
    }

    /// <summary>同义灯型分组：同组里的叫法归成同一个占位符再比对，避免「顶灯」对不上「吸顶灯」。</summary>
    private static readonly string[][] DeviceAliasGroups =
    [
        ["吸顶灯", "顶灯", "主灯", "吊灯", "大灯"],
        ["追光灯", "射灯", "筒灯", "轨道灯", "聚光灯"],
        ["灯带", "灯条", "氛围灯", "线性灯"],
        ["台灯", "桌灯", "阅读灯"],
        ["落地灯", "立灯"],
    ];

    /// <summary>房间同义分组：用户嘴里的「主卧室 / 厕所」要能对上清单里的「主卧 / 卫生间」。</summary>
    private static readonly string[][] RoomAliasGroups =
    [
        ["主卧室", "主卧", "主人房"],
        ["次卧室", "次卧", "客卧", "客房", "侧卧"],
        ["主卫生间", "主卫"],
        ["客卫生间", "客卫", "公卫"],
        ["卫生间", "洗手间", "厕所", "浴室", "卫浴", "洗浴间"],
        ["客厅", "大厅", "起居室", "会客厅", "客餐"],
        ["餐厅", "饭厅"],
        ["玄关", "门厅", "入户"],
        ["阳台", "露台"],
        ["书房", "工作室", "读书房"],
        ["儿童房", "小孩房", "宝宝房"],
        ["厨房", "灶间"],
        ["衣帽间", "更衣室"],
        ["走廊", "过道"],
    ];

    private static (string Word, string Token)[] BuildAliasTokens()
    {
        var list = new List<(string Word, string Token)>();
        for (var i = 0; i < DeviceAliasGroups.Length; i++)
            foreach (var word in DeviceAliasGroups[i]) list.Add((word, $"#d{i}"));
        for (var i = 0; i < RoomAliasGroups.Length; i++)
            foreach (var word in RoomAliasGroups[i]) list.Add((word, $"#r{i}"));
        // 长的先换，避免「主卫生间」被「卫生间」截胡、「吸顶灯」被「顶灯」拆开
        return list.OrderByDescending(x => x.Word.Length).ThenBy(x => x.Token, StringComparer.Ordinal).ToArray();
    }

    private static readonly Lazy<(string Word, string Token)[]> AliasTokens = new(BuildAliasTokens);

    /// <summary>把同义叫法替换成统一占位符（长的先换，避免「吸顶灯」里的「顶灯」被二次替换）。</summary>
    internal static string CanonicalAlias(string? text)
    {
        var result = Clean(text);
        foreach (var (word, token) in AliasTokens.Value)
        {
            if (result.Contains(word, StringComparison.Ordinal))
                result = result.Replace(word, token, StringComparison.Ordinal);
        }
        return result;
    }

    /// <summary>房间名原样（去空格）；空串表示未分配房间。</summary>
    private static string RoomKey(string? room) => (room ?? "").Trim();

    /// <summary>设备裸名：设备名带了房间前缀时去掉（「书房吸顶灯」→「吸顶灯」），否则就是原名。</summary>
    private static string BareDeviceName(MijiaDevice device)
    {
        var name = NormalizeQuery(device.Name);
        var room = NormalizeQuery(RoomKey(device.RoomName));
        if (room.Length >= 2 && name.StartsWith(room, StringComparison.Ordinal) && name.Length > room.Length)
        {
            var bare = TrimConnectors(name[room.Length..]);
            if (bare.Length > 0) return bare;
        }
        return name;
    }

    /// <summary>按现有房间名与房间同义叫法，找出「用户说的房间」对应哪些真实房间名。</summary>
    public static List<string> ResolveRooms(IReadOnlyList<MijiaDevice> devices, string? query)
    {
        var key = NormalizeQuery(query);
        if (key.Length == 0) return [];

        var rooms = devices.Select(d => RoomKey(d.RoomName))
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (rooms.Count == 0) return [];

        var exact = rooms.Where(r => NormalizeQuery(r) == key).ToList();
        if (exact.Count > 0) return exact;

        var aliasKey = CanonicalAlias(key);
        var alias = rooms.Where(r => CanonicalAlias(r) == aliasKey).ToList();
        if (alias.Count > 0) return alias;

        if (key.Length < 2) return [];

        // 现有房间名更长（「客餐厅」包含「餐厅」）；含同义叫法也算（「客餐厅」的规范形含「客厅」）
        var longer = rooms.Where(r => NormalizeQuery(r).Contains(key, StringComparison.Ordinal)
                                      || CanonicalAlias(r).Contains(aliasKey, StringComparison.Ordinal)).ToList();
        if (longer.Count > 0) return longer;

        // 用户说得更长（「书房那边」「主卧室里」）
        return rooms.Where(r => key.Contains(NormalizeQuery(r), StringComparison.Ordinal)
                                || key.Contains(CanonicalAlias(r), StringComparison.Ordinal)).ToList();
    }

    /// <summary>
    /// 从一句话里认出提到的房间（比对现有房间名和同义叫法），并返回去掉房间部分后剩下的内容。
    /// 例：「书房的吸顶灯」→ 房间 [书房]，剩下「吸顶灯」；「主卧室灯带」→ 房间 [主卧]，剩下「灯带」。
    /// </summary>
    internal static (List<string> Rooms, string Remainder) SplitRoomInText(IReadOnlyList<MijiaDevice> devices, string? text)
    {
        var norm = NormalizeQuery(text);
        if (norm.Length == 0) return ([], "");

        var rooms = devices.Select(d => RoomKey(d.RoomName))
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (rooms.Count == 0) return ([], norm);

        // 逐个现有房间打分：4 全句就是房间名；3 全句是同义叫法；2 句子里出现了房间名或其同义叫法；1 句子里说的是现有房间名的一部分
        var bestRank = 0;
        var matches = new List<(string Room, string Token)>();
        foreach (var room in rooms)
        {
            var r = NormalizeQuery(room);
            if (r.Length == 0) continue;

            int rank;
            string token;
            if (r == norm)
            {
                rank = 4;
                token = norm;
            }
            else if (CanonicalAlias(room) == CanonicalAlias(norm))
            {
                rank = 3;
                token = norm;
            }
            else if ((token = RoomTokenIn(norm, room)!) is not null)
            {
                rank = 2;
            }
            else if (norm.Length >= 2 && r.Contains(norm, StringComparison.Ordinal))
            {
                rank = 1;
                token = norm;
            }
            else
            {
                continue;
            }

            if (rank > bestRank)
            {
                bestRank = rank;
                matches.Clear();
            }
            if (rank == bestRank) matches.Add((room, token));
        }

        if (matches.Count == 0) return ([], norm);

        var foundRooms = matches.Select(m => m.Room).Distinct(StringComparer.Ordinal).ToList();
        var rest = norm;
        foreach (var token in matches.Select(m => m.Token).Distinct(StringComparer.Ordinal).OrderByDescending(t => t.Length))
        {
            var at = rest.IndexOf(token, StringComparison.Ordinal);
            if (at >= 0) rest = rest.Remove(at, token.Length);
        }
        return (foundRooms, TrimConnectors(rest));
    }

    /// <summary>句子里出现的「这个房间」的字面说法：房间名本身，或它所在同义组的其他叫法；没出现返回 null。</summary>
    private static string? RoomTokenIn(string norm, string room)
    {
        var candidates = new List<string> { NormalizeQuery(room) };
        var canonical = CanonicalAlias(room);
        var group = AliasGroupIndex(canonical, 'r');
        if (group >= 0 && group < RoomAliasGroups.Length)
            candidates.AddRange(RoomAliasGroups[group]);

        foreach (var word in candidates.Where(w => w.Length > 0).Distinct(StringComparer.Ordinal).OrderByDescending(w => w.Length))
        {
            if (norm.Contains(word, StringComparison.Ordinal)) return word;
        }
        return null;
    }

    private static int AliasGroupIndex(string canonical, char kind)
    {
        var marker = "#" + kind;
        var at = canonical.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return -1;
        var start = at + 2;
        var end = start;
        while (end < canonical.Length && char.IsDigit(canonical[end])) end++;
        return end > start && int.TryParse(canonical.AsSpan(start, end - start), out var index) ? index : -1;
    }

    /// <summary>去掉查询里的口语虚词与空白：「书房的吸顶灯」→「书房吸顶灯」。</summary>
    private static string NormalizeQuery(string? text)
        => Clean(text).Replace("的", "", StringComparison.Ordinal);

    /// <summary>去掉房间名两边残留的连接字：「书房里」「在书房」→ 只剩设备部分。</summary>
    private static string TrimConnectors(string text)
    {
        const string connectors = "里中内边那头些在从到把将给拿的了着";
        return text.Trim(connectors.ToCharArray());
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
