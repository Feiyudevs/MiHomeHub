// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 一条待确认的写操作：设备名已经翻译成真实的 siid / piid 与取值，<see cref="Run"/> 是点确认之后的下发。
/// <para>
/// 计划阶段只做本地校验（设备是否存在、是否在线、值是否在量程内），一个字节都不发给云端；
/// 这样模型可以一次说清几项改动，用户点一下才真的动设备。
/// </para>
/// </summary>
public sealed record AiWritePlan(
    AiToolCall Call,
    string Title,
    string? Error,
    Func<CancellationToken, Task<AiToolResult>>? Run)
{
    public bool Ok => Error is null && Run is not null;

    /// <summary>确认卡上可改名的创建项：「手动场景」或「自动化」；其余写操作为空。</summary>
    public string Kind { get; init; } = "";

    /// <summary>可改名项的默认名称（AI 起好的方案名）。</summary>
    public string EditableName { get; init; } = "";

    /// <summary>可改名项的说明行（触发条件 → 动作 / 动作列表，不含名称）。</summary>
    public string Detail { get; init; } = "";

    /// <summary>确认卡上改名后回写到计划，点创建时按新名字落库（Run 里读的就是这个名字）。</summary>
    public Action<string>? Rename { get; init; }

    public bool CanRename => Ok && EditableName.Length > 0 && Rename is not null;

    /// <summary>按确认卡上的最终名称拼出显示标题，用于执行后的工具行。</summary>
    public string TitleWithName(string name)
        => CanRename ? $"{Kind}「{name}」 · {Detail}" : Title;

    public static AiWritePlan Fail(AiToolCall call, string title, string error) =>
        new(call, title, error, null);
}

public static partial class AiHomeTools
{
    /// <summary>一轮提问最多同时改几项，防止「把全屋灯关掉」一口气铺十几条确认。</summary>
    public const int MaxWritesPerRound = 8;

    /// <summary>P1 的写入工具：单台设备控制 + 执行手动场景。改自动化留到下一层。</summary>
    public static IReadOnlyList<AiToolSpec> WriteSpecs { get; } =
    [
        new("set_power",
            "开 / 关一台设备。灯、开关、插座、风扇、晾衣架、浴霸这类整机电源；窗帘按打开 / 关闭处理。多键开关必须带 channel 键名。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"设备名，可用「房间+设备名」"},"on":{"type":"boolean","description":"true 开、false 关"},"channel":{"type":"string","description":"多键开关的键名，单路设备省略"}},"required":["name","on"]}
            """),
        new("set_light",
            "调灯：开 / 关、亮度（百分比）、色温（开尔文）。只填要改的项，量程按设备规格自动校准。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"灯的名字"},"on":{"type":"boolean","description":"true 开、false 关"},"brightness":{"type":"number","description":"亮度百分比，1–100"},"color_temp":{"type":"number","description":"色温，单位 K，如 3000 偏暖、6000 偏冷"}},"required":["name"]}
            """),
        new("set_ac",
            "调空调：开 / 关、目标温度（℃）、模式、风速。模式和风速用中文，取值受这台设备的规格限制。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"空调的名字"},"on":{"type":"boolean","description":"true 开、false 关"},"target_temp":{"type":"number","description":"目标温度，℃"},"mode":{"type":"string","description":"制冷 / 制热 / 除湿 / 送风 / 自动"},"fan_level":{"type":"string","description":"自动 / 一档 / 二档 …"}},"required":["name"]}
            """),
        new("set_curtain",
            "控制窗帘或开窗器：action 用 open / close / pause；position 用 0–100 的开合度。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"窗帘的名字"},"action":{"type":"string","enum":["open","close","pause"]},"position":{"type":"number","description":"开合度 0–100，0 全关、100 全开"}},"required":["name"]}
            """),
        new("run_scene",
            "执行一个手动场景（只能跑场景，不能跑自动化）。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"场景名"}},"required":["name"]}
            """),
        new("create_scene",
            "新建一个手动场景：点了才执行，同名也能让小爱直接执行。"
            + "用户说「以后我说某某就怎样」时用这个建同名场景（米家用场景名做语音别名），不要硬造语音指令自动化。"
            + "用户一句话里点名了几台设备（如「吸顶灯加追光灯」「A和B」），actions 里必须每台设备各有一条动作、一台都不能漏；"
            + "用户只说「书房的灯」没点名哪几盏时，先调 ask_user_select 让用户选，再把选中的设备一台不落地写进 actions。"
            + "actions 每项用 kind 区分：prop 改设备属性 {device,property,value}（先用 get_device_controls 看能写什么；开关类设备带切换动作时 value 传 \"toggle\"，"
            + "就能开→关、关→开，一条场景同时管开和关）、"
            + "toggle 单列一条切换 {device,property}、"
            + "run_scene 执行另一个场景 {scene}、tts 让音箱播报 {device,text}、notify 发手机通知 {title,desc}、delay 延时 {seconds}（作用于后面那个动作）。"
            + "可选 settings 改手动场景的米家属性：语音别名 aliases、全屋页显示 whole_home、显示房间 rooms、执行通知 enable_push、预设图标 icon。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"场景名，最多 24 字，也是语音执行时说的名字"},"actions":{"type":"array","description":"要执行的动作，按顺序","items":{"type":"object","properties":{"kind":{"type":"string","enum":["prop","toggle","run_scene","tts","notify","delay"],"description":"默认 prop；toggle 表示把开关翻转"},"device":{"type":"string","description":"kind=prop / toggle / tts 时的设备名"},"property":{"type":"string","description":"kind=prop / toggle 时要改的属性；toggle 省略时默认开关"},"value":{"description":"kind=prop 时改成什么；开关类可传 true / false，或传 \"toggle\" 表示开→关、关→开"},"scene":{"type":"string","description":"kind=run_scene 时执行的场景名"},"text":{"type":"string","description":"kind=tts 时播报的文字"},"title":{"type":"string","description":"kind=notify 的通知标题"},"desc":{"type":"string","description":"kind=notify 的通知内容"},"seconds":{"type":"number","description":"kind=delay 时等几秒，最多 3600"}}},"settings":{"type":"object","description":"可选：手动场景设置","properties":{"aliases":{"type":"array","items":{"type":"string"},"description":"小爱语音别名，如 [\"睡觉\",\"晚安\"]（不用带「小爱同学」）"},"whole_home":{"type":"boolean","description":"是否显示在全屋页"},"rooms":{"type":"array","items":{"type":"string"},"description":"显示在哪些房间页（房间名或 ID），空数组表示不显示在任何房间"},"enable_push":{"type":"boolean","description":"执行结果是否发手机通知"},"icon":{"type":"string","description":"米家预设图标 key：default/home/door/lighton/lightoff/sun/moon/night/video/rice/music/book/curtain/clouds/time/device/batch/automation"}}}},"enable":{"type":"boolean","description":"是否启用，默认 true"}},"required":["name","actions"]}
            """),
        new("create_automation",
            "新建一条自动化。trigger 可以是单个对象或数组（多条之间是「任一触发」），每项 kind=time 用 {at:\"07:30\", repeat:\"每天|工作日|周末|周一…\" 或 [\"周一\",\"周三\"]}；"
            + "kind=device 按设备自身能力三选一：设备状态 {device, property, value}（如电脑的开关变为开：{device:\"电脑\", property:\"开关\", value:\"开\"}，value 为开关的 开/关 或档位名）、"
            + "设备事件 {device, event, filters?}（如 单击、开锁；filters 为可选出参筛选 {\"操作位置\":\"门外\"}）、"
            + "数值阈值 {device, property, op:\">\"|\"<\"|\"=\", value:数值}（仅当 get_device_triggers 的 numbers 里列了该项；温度高于 28℃ 这类只能这样写）。"
            + "不确定设备支持什么触发、或设备没有事件时，先调 get_device_triggers 查它的 states / events / numbers，有状态就按状态建，别因为没事件就放弃。"
            + "可选 conditions 状态条件数组（[{device, property, value 或 op+value+[duration]}]，关系由 condition_mode 决定：all 全部满足 / any 任一满足），"
            + "else_actions 否则执行的动作数组（格式同 actions，需有 conditions），"
            + "active_window 生效时段 {from:\"22:00\", to:\"07:00\", days?:\"工作日\"|[\"周一\",\"周三\"]}（传 false 表示改回全天）。"
            + "语音指令不支持，改用 create_scene。actions 格式同 create_scene。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"自动化名，最多 24 字"},"trigger":{"description":"触发条件，单个对象或多条数组（任一触发）","oneOf":[{"type":"object"},{"type":"array","items":{"type":"object"}}],"properties":{"kind":{"type":"string","enum":["time","device"],"description":"time 定时；device 设备状态、设备事件或数值阈值"},"at":{"type":"string","description":"kind=time 时的时刻，HH:mm"},"repeat":{"description":"kind=time 时的重复：每天 / 工作日 / 周末 / 周一…周日，或数组 [\"周一\",\"周三\"]"},"device":{"type":"string","description":"kind=device 时的设备名"},"event":{"type":"string","description":"kind=device 设备事件触发时的事件名，如 单击、开锁"},"property":{"type":"string","description":"kind=device 设备状态 / 数值触发时的状态名，如 开关、模式、温度"},"op":{"type":"string","enum":[">","<","="],"description":"数值触发的比较符（温度高于 28 用 \">\"）"},"value":{"description":"状态触发时变为的值：开关传 开 / 关（或 true / false），枚举传档位名；数值触发传数值"},"filters":{"type":"object","description":"事件触发时的可选筛选，如 {\"操作位置\":\"门外\"}"}},"required":["kind"]},"conditions":{"type":"array","description":"可选：状态条件，全部满足/任一满足由 condition_mode 决定","items":{"type":"object","properties":{"device":{"type":"string"},"property":{"type":"string","description":"状态名，如 温度、开关、门磁"},"op":{"type":"string","enum":[">","<","=","in"],"description":"数值比较符；不填就是等值（开关/档位）"},"value":{"description":"数值、开关 true/false、档位名，或区间 [下界,上界]"},"duration":{"type":"number","description":"持续秒数（仅 get_device_triggers numbers 里 sustained=true 的项支持）"}}}},"condition_mode":{"type":"string","enum":["all","any"],"description":"多条状态条件的关系：all 全部满足（默认），any 任一满足"},"else_actions":{"type":"array","description":"可选：否则执行的动作，格式同 actions（需要 conditions）","items":{"type":"object"}},"active_window":{"description":"可选：生效时段 {from:\"HH:mm\", to:\"HH:mm\", days?:\"工作日\"|\"周末\"|[\"周一\",\"周三\"]}","oneOf":[{"type":"object"},{"type":"boolean"}]},"actions":{"type":"array","description":"触发后执行的动作，格式同 create_scene","items":{"type":"object","properties":{"kind":{"type":"string"},"device":{"type":"string"},"property":{"type":"string"},"value":{},"scene":{"type":"string"},"text":{"type":"string"},"title":{"type":"string"},"desc":{"type":"string"},"seconds":{"type":"number"}}}},"enable":{"type":"boolean","description":"是否启用，默认 true"}},"required":["name","trigger","actions"]}
            """),
        new("update_scene",
            "改一条已有的场景或自动化：改名、启用 / 停用、换动作、改触发条件（单条或数组，格式同 create_automation）、"
            + "改状态条件 conditions / 关系 condition_mode / 否则分支 else_actions / 生效时段 active_window（格式同 create_automation），"
            + "手动场景还能改 settings（别名 / 显示位置 / 通知 / 图标，格式同 create_scene）。只传要改的项。"
            + "actions 默认替换全部动作，append=true 时接在末尾。不能改名成已有的同名对象，也不能删除；"
            + "如果这条场景在别处（如米家 App）被改过，会拒绝覆盖并提示先刷新列表。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"要改的场景或自动化名"},"new_name":{"type":"string","description":"改叫这个新名字"},"enable":{"type":"boolean","description":"true 启用、false 停用"},"actions":{"type":"array","description":"动作，格式同 create_scene","items":{"type":"object"}},"append":{"type":"boolean","description":"true 追加到末尾，默认替换全部动作"},"trigger":{"description":"自动化的新触发条件，单个对象或数组，格式同 create_automation","oneOf":[{"type":"object"},{"type":"array","items":{"type":"object"}}]},"conditions":{"type":"array","description":"自动化的新状态条件列表，格式同 create_automation；空数组表示清空","items":{"type":"object"}},"condition_mode":{"type":"string","enum":["all","any"],"description":"状态条件关系：all 全部满足 / any 任一满足"},"else_actions":{"type":"array","description":"否则分支动作，格式同 actions；空数组表示清空","items":{"type":"object"}},"active_window":{"description":"生效时段，格式同 create_automation；传 false 表示改回全天","oneOf":[{"type":"object"},{"type":"boolean"}]},"settings":{"type":"object","description":"手动场景设置（仅手动场景可用），格式同 create_scene 的 settings"}},"required":["name"]}
            """),
        new("run_device_action",
            "触发设备自带的一个动作（不是开关），比如 开始预热、自清洁、开始烘干。先用 get_device_controls 看 actions 里有哪些动作名。",
            """
            {"type":"object","properties":{"name":{"type":"string","description":"设备名"},"action":{"type":"string","description":"动作名，如 开始预热"}},"required":["name","action"]}
            """),
        // 不放 delete_scene：删除场景 / 自动化 / 设备属于危险操作，只允许用户自己在界面上做
    ];

    /// <summary>
    /// 交互类工具：不直接改东西，只在对话里弹一张选择卡等用户选。
    /// 和写工具一样只在「允许控制设备」时下发。
    /// </summary>
    public static IReadOnlyList<AiToolSpec> InteractiveSpecs { get; } =
    [
        new("ask_user_select",
            "遇到信息不明确、要让用户拿主意时向他提问并等回答：单选（multi:false）、多选（multi:true，默认），可让用户自己输入（input:true）。"
            + "三种用法可混用：① 设备勾选：传 room + type（默认灯）由系统列出该房间全部符合条件的设备，或 devices 明确列出；"
            + "② 自定义选项：传 options（选项文字，或 {label, detail}），用于选方案 / 时间 / 取值；"
            + "③ 自由输入：只传 title + input:true。"
            + "用户已回答会返回 selected（选中的项）、input（用户自己输入的文字）、cancelled（是否取消），按结果继续；"
            + "用户只说「书房的灯」没点名哪几盏时，先用它让用户选，不要自己猜。",
            """
            {"type":"object","properties":{"title":{"type":"string","description":"给用户看的问题 / 卡片标题"},"room":{"type":"string","description":"设备勾选：房间名，列出这个房间里的全部符合类型的设备；「全屋」表示不限房间"},"type":{"type":"string","description":"设备勾选：设备类型，默认「灯」"},"devices":{"type":"array","items":{"type":"string"},"description":"设备勾选：明确要列出的设备名；给了它就不看 room/type"},"options":{"type":"array","description":"自定义选项：每条文字，或 {label, detail}；给了它就不看设备清单","items":{}},"multi":{"type":"boolean","description":"true 多选（默认），false 单选"},"input":{"type":"boolean","description":"true 时卡片带输入框，允许用户自己输入内容"},"input_hint":{"type":"string","description":"输入框提示文字，如「其他时间，如 22:30」"}}}
            """),
    ];

    public static bool IsWriteTool(string name) =>
        name is "set_power" or "set_light" or "set_ac" or "set_curtain" or "run_scene"
            or "run_device_action" or "create_scene" or "create_automation" or "update_scene";

    /// <summary>把一次写调用翻成待确认的计划；参数或设备有问题时返回带原因的失败计划，不抛异常。</summary>
    public static async Task<AiWritePlan> PlanWriteAsync(AiToolCall call, AiToolContext ctx)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");

        try
        {
            // 硬拦截：删除类的调用不管从哪来都不执行
            if (call.Name is "delete_scene" or "delete_automation" or "delete_device")
                return RefuseDelete(call);

            var client = ctx.Client();
            if (client is null) return AiWritePlan.Fail(call, name, "还没登录米家");

            if (call.Name is "create_scene" or "create_automation" or "update_scene")
                return await PlanSceneWriteAsync(call, args, ctx, client).ConfigureAwait(false);

            if (call.Name == "run_scene") return PlanRunScene(call, args, ctx, client);

            var matches = ResolveDevices(ctx.Snapshot.Devices, name, ctx.UserText);
            if (matches.Count == 0)
                return AiWritePlan.Fail(call, name,
                    $"没找到「{name}」，先用 list_devices 看一遍设备名，或问用户是哪一台");
            if (matches.Count > 1)
                return AiWritePlan.Fail(call, name,
                    $"「{name}」匹配到 {matches.Count} 台：{string.Join("、", matches.Select(DeviceLabel))}，名字要更具体");

            var device = matches[0];
            var label = DeviceLabel(device);
            if (!device.IsOnline)
                return AiWritePlan.Fail(call, label, $"{label} 当前离线，指令发不出去");
            if (device.IsLockLike)
                return AiWritePlan.Fail(call, label, "门锁只能你本人操作，AI 不代开、不代关");

            return call.Name switch
            {
                "set_power" => PlanPower(call, args, device, client),
                "set_light" => PlanLight(call, args, device, client),
                "set_ac" => PlanAc(call, args, device, client),
                "set_curtain" => PlanCurtain(call, args, device, client),
                "run_device_action" => await PlanDeviceActionAsync(call, args, device, client).ConfigureAwait(false),
                _ => AiWritePlan.Fail(call, label, $"没有这个工具：{call.Name}"),
            };
        }
        catch (Exception ex)
        {
            return AiWritePlan.Fail(call, name, $"参数解析失败：{ex.Message}");
        }
    }

    // ===== 开关 =====

    private static AiWritePlan PlanPower(AiToolCall call, JsonObject args, MijiaDevice device, MijiaClient client)
    {
        var on = ReadBool(args, "on");
        if (on is null) return AiWritePlan.Fail(call, DeviceLabel(device), "缺少 on（true / false）");

        var label = DeviceLabel(device);
        SwitchChannelState? channel = null;

        if (device.Channels.Count > 0)
        {
            var wanted = ReadString(args, "channel");
            var channels = device.Channels.ToList();
            if (wanted.Length > 0)
                channel = channels.FirstOrDefault(c => Contains(c.DisplayName, wanted) || Contains(wanted, c.DisplayName));
            else if (channels.Count == 1)
                channel = channels[0];

            if (channel is null)
                return AiWritePlan.Fail(call, label,
                    $"这台开关有 {channels.Count} 路，要指定 channel：{string.Join("、", channels.Select(c => c.DisplayName))}");
            if (channel.IsWirelessKey)
                return AiWritePlan.Fail(call, $"{label} · {channel.DisplayName}",
                    $"「{channel.DisplayName}」是无线 / 凌动按键，没有真正的通断，AI 不代按，请在界面上手动点");
        }

        var title = channel is null
            ? $"{label} · {(device.IsCurtainLike ? (on.Value ? "打开" : "关闭") : (on.Value ? "开" : "关"))}"
            : $"{label} · {channel.DisplayName} {(on.Value ? "开" : "关")}";
        var change = channel is null
            ? (device.IsCurtainLike ? (on.Value ? "已打开" : "已关闭") : $"开关 → {(on.Value ? "开" : "关")}")
            : $"{channel.DisplayName} → {(on.Value ? "开" : "关")}";

        // 只有直接写整机电源属性时才回读；多键 / 窗帘 / 红外动作没有统一的状态位
        var verify = channel is null && !device.IsCurtainLike && !device.HasActionPower && device.HasPower
            ? new Func<Task<string>>(() => ReadBackAsync(
                client, device, device.PowerSiid, device.PowerPiid, on.Value ? "开" : "关"))
            : null;

        return new AiWritePlan(call, title, null,
            Runner(call, () => WritePowerAsync(client, device, on.Value, channel), label, change, verify));
    }

    /// <summary>整机开关的统一落地：多键走通道、窗帘走电机、红外遥控走动作，其余写电源属性。</summary>
    private static async Task WritePowerAsync(MijiaClient client, MijiaDevice device, bool on, SwitchChannelState? channel)
    {
        if (channel is not null)
        {
            await client.SetChannelAsync(channel, on).ConfigureAwait(false);
            return;
        }

        if (device.IsCurtainLike)
        {
            await client.SetCurtainAsync(device.TargetDid, on, device.CurtainSchema).ConfigureAwait(false);
            return;
        }

        if (device.HasActionPower)
        {
            var (siid, aiid) = on
                ? (device.PowerOnSiid, device.PowerOnAiid)
                : (device.PowerOffSiid, device.PowerOffAiid);
            if (siid <= 0 || aiid <= 0)
                throw new InvalidOperationException("这台设备没有开机 / 关机动作");
            await client.RunActionAsync(device.TargetDid, siid, aiid).ConfigureAwait(false);
            return;
        }

        if (!device.HasPower)
            throw new InvalidOperationException("这台设备没有可写的开关，只能读状态");

        await client.SetPowerAsync(device, on).ConfigureAwait(false);
    }

    // ===== 灯 =====

    private static AiWritePlan PlanLight(AiToolCall call, JsonObject args, MijiaDevice device, MijiaClient client)
    {
        var schema = device.LightSchema;
        var label = DeviceLabel(device);
        if (!device.IsLight && schema is not { Valid: true })
            return AiWritePlan.Fail(call, label, "这不是灯，或者还没读到它的规格");

        var parts = new List<string>();
        var actions = new List<Func<Task>>();
        int? brightWritten = null;

        if (ReadBool(args, "on") is { } on)
        {
            parts.Add(on ? "开灯" : "关灯");
            actions.Add(() => WritePowerAsync(client, device, on, null));
        }

        if (ReadNumber(args, "brightness") is { } brightness)
        {
            if (schema is { HasBrightness: false })
                return AiWritePlan.Fail(call, label, "这盏灯不支持调亮度");
            var value = Snap(brightness, schema?.BrightMin ?? 1, schema?.BrightMax ?? 100, schema?.BrightStep ?? 1);
            brightWritten = (int)Math.Round(value);
            parts.Add($"亮度 {value:0}%");
            actions.Add(() => client.SetLightBrightnessAsync(device.TargetDid, brightWritten.Value, schema));
        }

        if (ReadNumber(args, "color_temp") is { } kelvin)
        {
            if (schema is { HasColorTemp: false })
                return AiWritePlan.Fail(call, label, "这盏灯不支持调色温");
            var value = Snap(kelvin, schema?.CtMin ?? 2700, schema?.CtMax ?? 6500, schema?.CtStep ?? 1);
            parts.Add($"色温 {value:0}K");
            actions.Add(async () =>
            {
                // 灯停在某个预设场景里时，色温要先把 mode 拨回可调档才写得进去
                if (schema is { ModeSiid: > 0, ResetModeValue: >= 0 })
                    await client.SetPropAsync(device.TargetDid, schema.ModeSiid, schema.ModePiid,
                        schema.ResetModeValue).ConfigureAwait(false);
                await client.SetLightColorTempAsync(device.TargetDid, (int)Math.Round(value), schema)
                            .ConfigureAwait(false);
            });
        }

        if (actions.Count == 0)
            return AiWritePlan.Fail(call, label, "没说要改什么：给 on、brightness 或 color_temp");

        var title = $"{label} · {string.Join("、", parts)}";
        var verify = brightWritten is { } bw && schema is not null
            ? new Func<Task<string>>(() => ReadBackAsync(client, device, schema.BrightSiid, schema.BrightPiid, bw.ToString()))
            : null;
        return new AiWritePlan(call, title, null,
            Runner(call, async () =>
            {
                foreach (var action in actions) await action().ConfigureAwait(false);
            }, label, string.Join("、", parts), verify));
    }

    private static AiWritePlan PlanAc(AiToolCall call, JsonObject args, MijiaDevice device, MijiaClient client)
    {
        var schema = device.AcSchema;
        var label = DeviceLabel(device);
        if (schema is not { Valid: true })
            return AiWritePlan.Fail(call, label, "这不是空调，或者还没读到它的规格");

        var parts = new List<string>();
        var actions = new List<Func<Task>>();
        int? tempWritten = null;

        if (ReadBool(args, "on") is { } on)
        {
            parts.Add(on ? "开机" : "关机");
            actions.Add(() => WritePowerAsync(client, device, on, null));
        }

        var modeText = ReadString(args, "mode");
        if (modeText.Length > 0)
        {
            var mode = schema.Modes.FirstOrDefault(m => Contains(m.Label, modeText) || Contains(modeText, m.Label));
            if (mode is null)
                return AiWritePlan.Fail(call, label,
                    $"这台空调没有「{modeText}」这个模式，可选：{string.Join("、", schema.Modes.Select(m => m.Label))}");
            parts.Add(mode.Label);
            actions.Add(() => client.SetPropAsync(device.TargetDid, schema.ModeSiid, schema.ModePiid, mode.Value));
        }

        if (ReadNumber(args, "target_temp") is { } target)
        {
            var value = Snap(target, schema.TempMin, schema.TempMax, schema.TempStep);
            tempWritten = (int)Math.Round(value);
            parts.Add($"{value:0.#}℃");
            actions.Add(() => client.SetPropAsync(device.TargetDid, schema.TempSiid, schema.TempPiid,
                tempWritten.Value));
        }

        var fanText = ReadString(args, "fan_level");
        if (fanText.Length > 0)
        {
            if (!schema.HasFanLevels)
                return AiWritePlan.Fail(call, label, "这台空调只能按「风速 +」/「风速 -」调，不支持直接选档");
            var fan = schema.Fans.FirstOrDefault(f => Contains(f.Label, fanText) || Contains(fanText, f.Label));
            if (fan is null)
                return AiWritePlan.Fail(call, label,
                    $"这台空调没有「{fanText}」这档风速，可选：{string.Join("、", schema.Fans.Select(f => f.Label))}");
            parts.Add($"风速 {fan.Label}");
            actions.Add(() => client.SetPropAsync(device.TargetDid, schema.FanSiid, schema.FanPiid, fan.Value));
        }

        if (actions.Count == 0)
            return AiWritePlan.Fail(call, label, "没说要改什么：给 on、target_temp、mode 或 fan_level");

        var title = $"{label} · {string.Join("、", parts)}";
        var verify = tempWritten is { } tw
            ? new Func<Task<string>>(() => ReadBackAsync(client, device, schema.TempSiid, schema.TempPiid, tw.ToString()))
            : null;
        return new AiWritePlan(call, title, null,
            Runner(call, async () =>
            {
                foreach (var action in actions) await action().ConfigureAwait(false);
            }, label, string.Join("、", parts), verify));
    }

    // ===== 窗帘 =====

    private static AiWritePlan PlanCurtain(AiToolCall call, JsonObject args, MijiaDevice device, MijiaClient client)
    {
        var schema = device.CurtainSchema;
        var label = DeviceLabel(device);
        if (!device.IsCurtainLike)
            return AiWritePlan.Fail(call, label, "这不是窗帘或开窗器");

        var action = ReadString(args, "action").ToLowerInvariant();
        var position = ReadNumber(args, "position");

        if (action.Length == 0 && position is null)
            return AiWritePlan.Fail(call, label, "没说做什么：给 action（open / close / pause）或 position");

        var title = label;
        var changes = new List<string>();
        var run = new List<Func<Task>>();
        int? positionWritten = null;

        switch (action)
        {
            case "open":
                title = $"{label} · 打开";
                changes.Add("已打开");
                run.Add(() => client.SetCurtainAsync(device.TargetDid, true, schema));
                break;
            case "close":
                title = $"{label} · 关闭";
                changes.Add("已关闭");
                run.Add(() => client.SetCurtainAsync(device.TargetDid, false, schema));
                break;
            case "pause":
                if (schema is not { HasMotor: true })
                    return AiWritePlan.Fail(call, label, "这台不支持暂停");
                title = $"{label} · 暂停";
                changes.Add("已暂停");
                run.Add(() => client.SetCurtainMotorAsync(device.TargetDid, MijiaClient.CurtainPause, schema));
                break;
            case "":
                break;
            default:
                return AiWritePlan.Fail(call, label, $"不认识的 action「{action}」，只用 open / close / pause");
        }

        if (position is { } pos)
        {
            if (schema is not { HasTarget: true })
                return AiWritePlan.Fail(call, label, "这台不支持指定开合度，只能打开 / 关闭 / 暂停");
            var value = (int)Math.Round(Math.Clamp(pos, 0, 100));
            positionWritten = value;
            title = $"{label} · 开到 {value}%";
            changes.Add($"开合度 → {value}%");
            run.Add(() => client.SetCurtainPositionAsync(device.TargetDid, positionWritten.Value, schema));
        }

        var verify = positionWritten is { } pw && schema is not null
            ? new Func<Task<string>>(() => ReadBackAsync(client, device, schema.TargetSiid, schema.TargetPiid, pw.ToString()))
            : null;
        return new AiWritePlan(call, title, null,
            Runner(call, async () =>
            {
                foreach (var step in run) await step().ConfigureAwait(false);
            }, label, string.Join("、", changes), verify));
    }

    // ===== 场景 =====

    private static AiWritePlan PlanRunScene(AiToolCall call, JsonObject args, AiToolContext ctx, MijiaClient client)
    {
        var name = ReadString(args, "name");
        if (name.Length == 0) return AiWritePlan.Fail(call, "场景", "缺少 name");

        var key = Clean(name);
        var scenes = ctx.Snapshot.Scenes.Where(s => !s.IsAutomation).ToList();
        var scene = scenes.FirstOrDefault(s => Clean(s.Name) == key)
                    ?? scenes.FirstOrDefault(s => Contains(s.Name, name) || Contains(name, s.Name));

        if (scene is null)
        {
            var names = scenes.Select(s => s.Name).Take(12).ToList();
            return AiWritePlan.Fail(call, $"场景「{name}」",
                names.Count == 0
                    ? "当前家庭没有手动场景"
                    : $"没找到场景「{name}」，现有场景：{string.Join("、", names)}");
        }

        var title = $"执行场景「{scene.Name}」";
        return new AiWritePlan(call, title, null,
            Runner(call, () => client.RunSceneAsync(scene), scene.Name, $"已执行「{scene.Name}」"));
    }

    // ===== 公共小工具 =====

    /// <summary>下发失败不抛给视图模型，统一折成一句能给模型看的话；<paramref name="verify"/> 负责回读。</summary>
    private static Func<CancellationToken, Task<AiToolResult>> Runner(
        AiToolCall call, Func<Task> run, string target, string change, Func<Task<string>>? verify = null) =>
        async _ =>
        {
            try
            {
                await run().ConfigureAwait(false);
                var note = verify is null ? null : await verify().ConfigureAwait(false);
                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["target"] = target,
                    ["result"] = change,
                    ["note"] = "云端已受理",
                };
                if (note is not null) result["readback"] = note;
                return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
            }
            catch (Exception ex)
            {
                return AiToolResult.Fail(call, $"{target} 没改成：{ex.Message}");
            }
        };

    /// <summary>设备动作（action）：只能按规格里列出的动作名触发，门锁类已在上游拦掉。</summary>
    private static async Task<AiWritePlan> PlanDeviceActionAsync(
        AiToolCall call, JsonObject args, MijiaDevice device, MijiaClient client)
    {
        var wanted = ReadString(args, "action");
        if (wanted.Length == 0) return AiWritePlan.Fail(call, DeviceLabel(device), "缺少 action（动作名）");

        DeviceSpec? spec;
        try { spec = await DeviceSpecService.GetAsync(client, device).ConfigureAwait(false); }
        catch (Exception ex) { return AiWritePlan.Fail(call, DeviceLabel(device), $"读不到规格：{ex.Message}"); }
        if (spec is null) return AiWritePlan.Fail(call, DeviceLabel(device), "读不到这台设备的规格");

        var actions = spec.Actions.ToList();
        var action = actions.FirstOrDefault(a => Clean(a.Desc) == Clean(wanted))
                     ?? actions.FirstOrDefault(a => Contains(a.Desc, wanted) || Contains(a.Name, wanted));
        if (action is null)
        {
            var names = actions.Select(a => a.Desc).Take(10).ToList();
            return AiWritePlan.Fail(call, DeviceLabel(device),
                names.Count == 0
                    ? "这台设备没有可触发的动作"
                    : $"没有「{wanted}」这个动作，可选：{string.Join("、", names)}");
        }

        var label = DeviceLabel(device);
        var title = $"{label} · {action.Desc}";
        return new AiWritePlan(call, title, null, async _ =>
        {
            try
            {
                var did = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
                await client.RunActionAsync(did, action.Siid, action.Aiid).ConfigureAwait(false);
                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["target"] = label,
                    ["result"] = $"已触发「{action.Desc}」",
                };
                return new AiToolResult(call.Id, call.Name, true, result.ToJsonString(Json));
            }
            catch (Exception ex)
            {
                return AiToolResult.Fail(call, $"{label} 的「{action.Desc}」没触发成功：{ex.Message}");
            }
        });
    }

    /// <summary>
    /// 下发后回读一个属性：确认设备真的变了。慢或离线就照实说，不替设备圆场。
    /// </summary>
    private static async Task<string> ReadBackAsync(
        MijiaClient client, MijiaDevice device, int siid, int piid, string expected)
    {
        try
        {
            await Task.Delay(900).ConfigureAwait(false);
            var values = await client.GetPropsAsync(device.Did, [(siid, piid)]).ConfigureAwait(false);
            values.TryGetValue(siid * 1000 + piid, out var raw);
            var actual = raw switch
            {
                null => "读不到",
                bool b => b ? "开" : "关",
                _ => raw.ToString() ?? "",
            };
            return actual == expected
                ? $"回读 {actual}（一致）"
                : $"回读 {actual}（期望 {expected}，设备可能慢或在离线边缘）";
        }
        catch (Exception ex)
        {
            return $"回读失败：{ex.Message}";
        }
    }

    /// <summary>「房间·设备名」，模型和用户看到的是同一套说法。</summary>
    private static string DeviceLabel(MijiaDevice device) =>
        string.IsNullOrWhiteSpace(device.RoomName) ? device.Name : $"{device.RoomName}·{device.Name}";

    /// <summary>按步进取整再夹进量程；设备只认区间里的整点，越界会被云端直接拒收。</summary>
    private static double Snap(double value, double min, double max, double step)
    {
        var s = step <= 0 ? 1 : step;
        var snapped = Math.Round(value / s) * s;
        return Math.Clamp(snapped, min, max);
    }

    private static bool? ReadBool(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is not JsonValue value) return null;
        if (value.TryGetValue<bool>(out var flag)) return flag;
        // 有些模型把布尔的参数拼成字符串，认得出来就别为格式错误白跑一轮
        if (value.TryGetValue<string>(out var text))
            return text.Trim().ToLowerInvariant() switch
            {
                "true" or "on" or "开" or "打开" => true,
                "false" or "off" or "关" or "关闭" => false,
                _ => null,
            };
        return null;
    }

    private static double? ReadNumber(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return number;
        if (value.TryGetValue<string>(out var text) && double.TryParse(text, out var parsed)) return parsed;
        return null;
    }
}
