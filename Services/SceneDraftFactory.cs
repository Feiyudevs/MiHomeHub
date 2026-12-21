// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 新建场景 / 自动化用的空白报文骨架。
/// AppSceneService/Edit 要求整条对象原样回传（缺字段会被服务端当成结构异常），
/// 所以这里按 2026-11 探针实测到的完整字段生成，再把动作 / 触发条件 / 条件清空。
/// <c>scene_id = "0"</c> 是服务端约定的「新建」标记（探针实测可新建成功）。
/// </summary>
internal static class SceneDraftFactory
{
    /// <summary>造一条空白场景（<paramref name="automation"/> = true 时是「如果…就…」）。</summary>
    public static MijiaScene CreateBlank(MijiaHome home, bool automation, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var uid = home.Uid.ToString();

        var raw = new JsonObject
        {
            ["scene_id"] = "0",
            ["uid"] = uid,
            ["home_id"] = home.Id,
            ["name"] = name,
            ["template_id"] = "0",
            // type 与「手动 / 自动化」无关（服务端这个字段语义不稳定），一律 0
            ["type"] = 0,
            ["local_dev"] = "",
            ["enable"] = true,
            ["enable_push"] = false,
            ["common_use"] = false,
            ["timespan"] = null,
            ["scene_trigger"] = automation
                // 自动化的触发条件由用户在面板里添加（保存前有校验）
                ? new JsonObject
                {
                    ["express"] = 1,
                    ["triggers"] = new JsonArray()
                }
                // 手动场景必须带「手动触发」节点，否则云端报
                // -101002000 "scene trigger not exist"（2026-11-08 --create-probe 实锤）
                : new JsonObject
                {
                    ["express"] = 1,
                    ["triggers"] = new JsonArray(BuildUserTrigger())
                },
            ["scene_condition"] = new JsonObject
            {
                ["express"] = 0,
                ["conditions"] = new JsonArray()
            },
            ["scene_action"] = new JsonObject
            {
                ["mode"] = 1,
                ["actions"] = new JsonArray()
            },
            ["value_format"] = 1,
            // 生效时间段：from == to 且全零 = 不限时间（与 MijiaScene.TimeWindowText 的判定一致）
            ["timewindow"] = new JsonObject
            {
                ["from"] = "0 0 0 * * * *",
                ["to"] = "0 0 0 * * * *",
                ["filter"] = "",
                ["extra"] = "",
                ["time_zone"] = TimeZoneId()
            },
            ["create_time"] = now,
            ["update_time"] = now,
            ["sub_usIds"] = new JsonArray(),
            ["no_record_log"] = false,
            ["parent_usId"] = "0",
            ["scene_id_v1"] = "0",
            ["room_id"] = "0",
            ["common_used_roomIds"] = new JsonArray(),
            ["tags"] = new JsonObject(),
            ["extra"] = null,
            ["icon_url"] = "",
            ["enable_consist"] = false,
            ["scene_version"] = 0,
            ["temporary"] = false,
            ["data_type"] = 0,
            ["hm_extra_info"] = null,
            ["scene_else_action"] = null
        };

        return new MijiaScene
        {
            SceneId = "0",
            Name = name,
            Enable = true,
            RoomId = "0",
            CreateTime = now,
            UpdateTime = now,
            HomeId = home.Id,
            IsAutomation = automation,
            Raw = raw
        };
    }

    /// <summary>
    /// 造一条设备写属性动作（set_properties）。
    /// <paramref name="write"/> 是 <c>{did, siid, piid, value}</c> 节点，由界面上的值控件就地改写。
    /// 多键开关在设备列表里可能选到 .sN 子设备：报文统一写父 did + 通道 siid，
    /// 和本应用逐路下发（<see cref="MijiaClient.SetChannelAsync"/>）走同一套口径。
    /// </summary>
    public static JsonObject BuildDevicePropAction(
        MijiaDevice device, SpecPropertyDef prop, JsonObject write, int order, int saId = 0)
    {
        // 通道子设备（Did = 父.sN）统一落到父 did：payload 和 value 两处都写同一个，
        // 云端按 value 里的 did 定位设备，只改一处会对不上
        var targetDid = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
        var value = (JsonObject)write.DeepClone();
        value["did"] = targetDid;

        return new JsonObject
        {
            ["group_id"] = 0,
            ["id"] = order,
            ["order"] = order,
            ["type"] = 0,
            ["name"] = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc,
            ["payload"] = "",
            ["payload_json"] = new JsonObject
            {
                ["command"] = "set_properties",
                ["delay_time"] = 0,
                ["device_name"] = device.Name,
                ["did"] = targetDid,
                ["model"] = device.Model,
                ["uid"] = device.Uid.ToString(),
                ["value"] = new JsonArray(value)
            },
            ["protocol_type"] = 2,
            // from=1 + 非零 sa_id 是云端唯一接受的组合（2026-11-08 --create-probe 实锤：
            // from=0/3 或 sa_id=0 都报 -101004004 "scene action sa_id or from invalid"）。
            // sa_id 是 int32 且不查重，给个随机大数避开真实报文里的 4–5 位小号。
            ["sa_id"] = saId > 0 ? saId : NextSaId(),
            ["from"] = 1,
            ["device_group_id"] = 0,
            ["nested_scene_info"] = null,
            ["std_sa_id"] = "",
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0
        };
    }

    /// <summary>
    /// 造一条设备动作（command=action）：不写属性，直接调设备规格里的 siid/aiid。
    /// 灯的「切换」就走这里——设备按当前状态翻转，开着就关、关着就开，
    /// 所以一条手动场景也能同时管开和关。传了 <paramref name="saId"/>（官方卡片）就用卡片的。
    /// </summary>
    public static JsonObject BuildDeviceAction(MijiaDevice device, SpecActionDef action, int order, int saId = 0)
    {
        var targetDid = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
        var actionName = string.IsNullOrWhiteSpace(action.Desc) ? action.Name : action.Desc;

        return new JsonObject
        {
            ["group_id"] = 0,
            ["id"] = order,
            ["order"] = order,
            ["type"] = 0,
            ["name"] = actionName,
            ["payload"] = "",
            ["payload_json"] = new JsonObject
            {
                ["command"] = "action",
                ["delay_time"] = 0,
                ["device_name"] = device.Name,
                ["did"] = targetDid,
                ["model"] = device.Model,
                ["uid"] = device.Uid.ToString(),
                // 设备动作的 value 是对象，不是 set_properties 那种数组；无入参也要给空 in
                ["value"] = new JsonObject
                {
                    ["did"] = targetDid,
                    ["siid"] = action.Siid,
                    ["aiid"] = action.Aiid,
                    ["in"] = new JsonArray(),
                },
            },
            ["protocol_type"] = 2,
            ["sa_id"] = saId > 0 ? saId : NextSaId(),
            ["from"] = 1,
            ["device_group_id"] = 0,
            ["nested_scene_info"] = null,
            ["std_sa_id"] = "",
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0,
        };
    }

    /// <summary>
    /// 造一条「执行另一条场景」动作（type=2）。
    /// 结构按真实报文（scene-probe/04-scene-list.json 里「执行 “回家”」那条）：
    /// payload_json 只带 delay_time + scene_id，nested_scene_info 补场景名供展示。
    /// </summary>
    public static JsonObject BuildRunSceneAction(MijiaScene target, int order)
    {
        return new JsonObject
        {
            ["group_id"] = 0,
            ["id"] = order,
            ["order"] = order,
            ["type"] = 2,
            ["name"] = $"执行 “{target.Name}”",
            ["payload"] = "",
            ["payload_json"] = new JsonObject
            {
                ["delay_time"] = 0,
                ["scene_id"] = target.SceneId
            },
            ["protocol_type"] = 2,
            ["sa_id"] = 0,
            ["from"] = 0,
            ["device_group_id"] = 0,
            ["nested_scene_info"] = new JsonObject
            {
                ["scene_name"] = target.Name,
                ["icon"] = ""
            },
            ["std_sa_id"] = "",
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0
        };
    }

    /// <summary>
    /// 造一条「播报文字」动作（type=0、command=tts）。
    /// 结构对齐解析口径：payload_json.value 是 JsonArray，第 0 项是文字。
    /// </summary>
    public static JsonObject BuildTtsAction(MijiaDevice speaker, string text, int order)
    {
        var targetDid = string.IsNullOrEmpty(speaker.TargetDid) ? speaker.Did : speaker.TargetDid;
        return new JsonObject
        {
            ["group_id"] = 0,
            ["id"] = order,
            ["order"] = order,
            ["type"] = 0,
            ["name"] = speaker.Name,
            ["payload"] = "",
            ["payload_json"] = new JsonObject
            {
                ["command"] = "tts",
                ["delay_time"] = 0,
                ["device_name"] = speaker.Name,
                ["did"] = targetDid,
                ["model"] = speaker.Model,
                ["uid"] = speaker.Uid.ToString(),
                ["value"] = new JsonArray(JsonValue.Create(text))
            },
            ["protocol_type"] = 2,
            ["sa_id"] = 0,
            ["from"] = 0,
            ["device_group_id"] = 0,
            ["nested_scene_info"] = null,
            ["std_sa_id"] = "",
            ["option_ids"] = new JsonArray(),
            ["data_ver"] = 0
        };
    }

    /// <summary>造一条「发送手机通知」动作（type=1，title / desc 走 payload_json）。</summary>
    public static JsonObject BuildNotifyAction(string title, string desc, int order) => new()
    {
        ["group_id"] = 0,
        ["id"] = order,
        ["order"] = order,
        ["type"] = 1,
        ["name"] = "发送手机通知",
        ["payload"] = "",
        ["payload_json"] = new JsonObject
        {
            ["delay_time"] = 0,
            ["title"] = title,
            ["desc"] = desc
        },
        ["protocol_type"] = 2,
        ["sa_id"] = 0,
        ["from"] = 0,
        ["device_group_id"] = 0,
        ["nested_scene_info"] = null,
        ["std_sa_id"] = "",
        ["option_ids"] = new JsonArray(),
        ["data_ver"] = 0
    };

    /// <summary>米家云端用的时区名：国内固定 Asia/Shanghai，其它地区退回本机时区 id。</summary>
    private static string TimeZoneId()
    {
        try
        {
            return TimeZoneInfo.Local.BaseUtcOffset == TimeSpan.FromHours(8)
                ? "Asia/Shanghai"
                : TimeZoneInfo.Local.Id;
        }
        catch
        {
            return "Asia/Shanghai";
        }
    }

    private static readonly Random _rng = new();

    /// <summary>动作的 sa_id：云端只校验非零（int32），给随机大数避开真实报文里的小号。</summary>
    private static int NextSaId() => _rng.Next(65536, int.MaxValue);

    /// <summary>
    /// 手动触发节点（src=user）。结构照抄真实报文（scene-probe/04-scene-list.json「欢迎场景」）：
    /// sc_id=1、from=0、value_json=null、extra_json.voice_alias。
    /// </summary>
    public static JsonObject BuildUserTrigger() => new()
    {
        ["id"] = 1,
        ["order"] = 1,
        ["src"] = "user",
        ["key"] = "user.click",
        ["extra"] = "",
        ["name"] = "",
        ["value"] = "",
        ["value_type"] = 5,
        ["extra_json"] = new JsonObject
        {
            ["voice_alias"] = new JsonObject { ["alias"] = new JsonArray(), ["use_title"] = 1 }
        },
        ["value_json"] = null,
        ["protocol_type"] = 2,
        ["sc_id"] = 1,
        ["from"] = 0,
        ["value_operation"] = 0,
        ["std_sc_id"] = "",
        ["duration"] = 0,
        ["option_ids"] = new JsonArray(),
        ["data_ver"] = 0
    };

    // ===================================================================
    // 手动场景设置：小爱别名、全屋 / 房间页显示、执行结果通知、米家预设图标
    // 字段与坑对齐 zzx-mijia-app-cli src/manual-settings.js：
    //   必须带 app_version=19、edit_from=1、value_format=1，否则房间页会被服务端静默丢掉。
    // ===================================================================

    public sealed record ManualSceneSettings(
        IReadOnlyList<string>? Aliases = null,
        bool? WholeHome = null,
        IReadOnlyList<string>? RoomIds = null,
        bool? EnablePush = null,
        string? IconKey = null);

    private const string SceneIconBase = "https://cnbj1.fds.api.xiaomi.com/scenetemplate/user_scene/";

    /// <summary>米家场景预设图标（与米家 App 场景页同一套文件名）。</summary>
    public static IReadOnlyList<(string Key, string Label, string Url)> PresetSceneIcons { get; } = new[]
    {
        ("default", "默认", ""),
        ("home", "首页", SceneIconBase + "b_home.png"),
        ("door", "门", SceneIconBase + "e_door.png"),
        ("lighton", "开灯", SceneIconBase + "q_lighton.png"),
        ("lightoff", "关灯", SceneIconBase + "t_lightoff.png"),
        ("sun", "太阳", SceneIconBase + "v_sun.png"),
        ("moon", "月亮", SceneIconBase + "p_moon.png"),
        ("night", "夜间", SceneIconBase + "s_moonover.png"),
        ("video", "视频", SceneIconBase + "x_video.png"),
        ("rice", "电饭煲", SceneIconBase + "j_rice.png"),
        ("music", "音乐", SceneIconBase + "i_music.png"),
        ("book", "阅读", SceneIconBase + "ze_book.png"),
        ("curtain", "窗帘", SceneIconBase + "w_curtainclose.png"),
        ("clouds", "云朵", SceneIconBase + "za_clouds.png"),
        ("time", "时间", SceneIconBase + "r_time.png"),
        ("device", "设备", SceneIconBase + "h_device.png"),
        ("batch", "批量", SceneIconBase + "a_batch.png"),
        ("automation", "自动化", SceneIconBase + "m_automation.png"),
    };

    /// <summary>图标 key / 中文标签 / 空串 → 规范 key；不认识的返回 null。</summary>
    public static string? NormalizeIconKey(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "default";
        foreach (var icon in PresetSceneIcons)
        {
            if (string.Equals(icon.Key, text, StringComparison.OrdinalIgnoreCase)
                || icon.Label == text)
                return icon.Key;
        }
        return null;
    }

    public static string IconUrlOf(string key)
    {
        var norm = NormalizeIconKey(key) ?? "default";
        return PresetSceneIcons.First(i => i.Key == norm).Url;
    }

    public static string? IconKeyOfUrl(string? url)
    {
        var target = (url ?? "").Trim();
        if (target.Length == 0) return "default";
        foreach (var icon in PresetSceneIcons)
            if (icon.Url.Length > 0 && string.Equals(icon.Url, target, StringComparison.OrdinalIgnoreCase))
                return icon.Key;
        return null;
    }

    /// <summary>唤醒词后的短语：去掉开头的「小爱同学」与标点，空白返回空串。</summary>
    public static string NormalizeAlias(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.StartsWith("小爱同学", StringComparison.Ordinal))
            text = text["小爱同学".Length..].TrimStart('，', ',', '、', '。', '！', '!', ' ');
        return text.Trim();
    }

    private static JsonObject? AsObj(JsonNode? node)
    {
        if (node is JsonObject obj) return obj;
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && s.TrimStart().StartsWith('{'))
        {
            try { return JsonNode.Parse(s) as JsonObject; } catch { }
        }
        return null;
    }

    /// <summary>从场景原始报文读出手动场景设置（图标不在预设里时 IconKey 为 null）。</summary>
    public static ManualSceneSettings ReadManualSettings(JsonObject raw)
    {
        var aliases = new List<string>();
        var group = raw["scene_trigger"] is JsonObject g ? g : AsObj(raw["scene_trigger"]);
        var trigger = group?["triggers"] is JsonArray arr && arr.Count > 0 ? arr[0] as JsonObject : null;
        if (trigger is not null)
        {
            var extra = AsObj(trigger["extra_json"]);
            var voice = AsObj(extra?["voice_alias"]);
            if (voice?["alias"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    var text = item?.ToString() ?? "";
                    if (text.Length > 0) aliases.Add(text);
                }
            }
        }

        var roomIds = new List<string>();
        if (raw["common_used_roomIds"] is JsonArray rooms)
            foreach (var item in rooms)
            {
                var id = item?.ToString() ?? "";
                if (id.Length > 0) roomIds.Add(id);
            }

        var wholeHome = raw["common_use"] is JsonValue wh && wh.TryGetValue<bool>(out var whb) && whb;
        // 没写 enable_push 时返回 null（米家默认开），别当成显式关掉
        var push = raw["enable_push"] is JsonValue ep && ep.TryGetValue<bool>(out var epb) ? epb : (bool?)null;
        var iconKey = IconKeyOfUrl(raw["icon_url"]?.ToString());

        return new ManualSceneSettings(aliases, wholeHome, roomIds, push, iconKey);
    }

    /// <summary>
    /// 这条场景在本软件里执行后要不要弹结果通知：读米家「执行结果通知」开关，
    /// 手动场景没写这一项时按米家默认（开）；自动化没有这项设置，不弹。
    /// </summary>
    public static bool WantsRunPush(MijiaScene scene)
    {
        if (scene.IsAutomation) return false;
        if (scene.Raw is not { } raw) return true;
        return ReadManualSettings(raw).EnablePush != false;
    }

    /// <summary>
    /// 把手动场景设置写进编辑报文（就地修改 <paramref name="body"/>）。
    /// 成功返回 null；参数有问题返回给用户 / 模型看的原因，且不改报文。
    /// </summary>
    public static string? ApplyManualSettings(JsonObject body, MijiaHome home, ManualSceneSettings settings)
    {
        // 先全部校验，再落字段，免得改了一半
        var group = body["scene_trigger"] is JsonObject g ? g : AsObj(body["scene_trigger"]);
        var triggers = group?["triggers"] as JsonArray;
        var trigger = triggers is { Count: 1 } ? triggers[0] as JsonObject : null;
        if (trigger is null || trigger["src"]?.ToString() != "user" || trigger["key"]?.ToString() != "user.click")
            return "只有「手动点击」的手动场景才能设置语音别名与显示位置";

        List<string>? aliases = null;
        if (settings.Aliases is not null)
        {
            aliases = settings.Aliases
                .Select(NormalizeAlias)
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (settings.Aliases.Any(a => !string.IsNullOrEmpty(a))
                && settings.Aliases.Any(a => !string.IsNullOrEmpty(a) && NormalizeAlias(a).Length == 0))
                return "语音别名不能只填唤醒词或空字符串";
            if (aliases.Any(a => a.Any(c => c < 0x20)))
                return "语音别名里有控制字符";
        }

        List<string>? roomIds = null;
        if (settings.RoomIds is not null)
        {
            roomIds = settings.RoomIds
                .Select(r => (r ?? "").Trim())
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();
            if (roomIds.Any(id => !long.TryParse(id, out var n) || n <= 0))
                return "房间 ID 必须是正整数";
            if (home.Rooms.Count > 0 && roomIds.Any(id => home.Rooms.All(r => r.Id != id)))
                return "显示房间不在当前家庭里，请从现有房间中选";
        }

        string? iconUrl = null;
        if (settings.IconKey is not null)
        {
            var key = NormalizeIconKey(settings.IconKey);
            if (key is null)
                return $"不认识的图标「{settings.IconKey}」，可选：{string.Join("、", PresetSceneIcons.Select(i => i.Key))}";
            iconUrl = IconUrlOf(key);
        }

        if (settings.WholeHome is { } whole) body["common_use"] = whole;
        if (roomIds is not null)
        {
            var arr = new JsonArray();
            foreach (var id in roomIds) arr.Add(JsonValue.Create(id));
            body["common_used_roomIds"] = arr;
        }
        if (settings.EnablePush is { } push) body["enable_push"] = push;
        if (iconUrl is not null) body["icon_url"] = iconUrl;

        if (aliases is not null)
        {
            var extra = AsObj(trigger["extra_json"]) ?? new JsonObject();
            var voice = AsObj(extra["voice_alias"]) ?? new JsonObject { ["use_title"] = 1 };
            var aliasArray = new JsonArray();
            foreach (var a in aliases) aliasArray.Add(JsonValue.Create(a));
            voice["alias"] = aliasArray;
            if (!voice.ContainsKey("use_title")) voice["use_title"] = 1;
            extra["voice_alias"] = voice;
            trigger["extra_json"] = extra;
        }

        // 房间页显示依赖这组接口级字段，缺了会被服务端静默丢掉
        body["app_version"] = 19;
        body["edit_from"] = 1;
        body["value_format"] = 1;
        return null;
    }
}
