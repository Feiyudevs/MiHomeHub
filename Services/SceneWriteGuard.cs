// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 场景写入的护栏：草稿与云端现状的冲突检测、行为级查重、写后回读比对。
/// 对应公开项目 zzx-mijia-app-cli（src/scenes.js / src/manual-settings.js）里被实测过的三条做法：
/// 1) 保存前把打开面板时拿到的原始报文与云端最新报文比对，不一致就拒绝覆盖（用户可能在米家 App 里改过）；
/// 2) 新建前按「行为指纹」查重（忽略名字与卡片编号，只比触发 / 条件 / 动作 / 生效时段）；
/// 3) 保存后回读整条对象逐段比对，如实报告服务端有没有丢字段。
/// </summary>
public static class SceneWriteGuard
{
    /// <summary>这些字段由服务端 / 接口层回填，不参与「内容是否被改过」的判断。</summary>
    private static readonly HashSet<string> VolatileKeys = new(StringComparer.Ordinal)
    {
        "update_time", "app_version", "edit_from", "owner_uid", "home_id"
    };

    /// <summary>行为指纹里忽略的易变 / 展示字段（卡片编号、随机 sa_id、设备显示名等）。</summary>
    private static readonly HashSet<string> BehaviorNoiseKeys = new(StringComparer.Ordinal)
    {
        "device_name", "uid", "model", "name", "sc_id", "sa_id", "protocol_type", "value_operation",
        "data_ver", "option_ids", "from", "order", "id", "group_id", "std_sa_id", "std_sc_id",
        "extra", "nested_scene_info", "need_fill", "payload"
    };

    private static readonly string[] ComparedSections =
    {
        "name", "enable", "enable_consist", "room_id", "icon_url",
        "common_use", "common_used_room_ids", "common_used_roomIds", "enable_push",
        "scene_action", "scene_else_action", "scene_condition", "scene_trigger", "timewindow"
    };

    /// <summary>把可能是 JSON 字符串的字段展开成节点（云端偶尔把 section 序列化成字符串）。</summary>
    public static JsonNode? Section(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            var text = s.Trim();
            if (text.StartsWith('{') || text.StartsWith('['))
            {
                try { return JsonNode.Parse(text); } catch { }
            }
        }
        return node;
    }

    /// <summary>稳定序列化：对象键按字典序排列，字符串形式的 JSON 先展开，null 与缺失都记作 null。</summary>
    public static string Canonical(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteCanonical(sb, Section(node));
        return sb.ToString();
    }

    private static void WriteCanonical(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':');
                    WriteCanonical(sb, kv.Value);
                }
                sb.Append('}');
                break;
            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteCanonical(sb, arr[i]);
                }
                sb.Append(']');
                break;
            default:
                sb.Append(node.ToJsonString());
                break;
        }
    }

    /// <summary>整条报文的「内容指纹」：去掉服务端回填字段后稳定序列化。</summary>
    public static string StrictFingerprint(JsonObject raw)
    {
        var clone = (JsonObject)raw.DeepClone();
        foreach (var key in VolatileKeys) clone.Remove(key);
        return Canonical(clone);
    }

    // ===== 行为指纹 / 查重 =====

    /// <summary>一条场景 / 自动化的「行为」：触发、条件（含且/或）、动作、否则分支、生效时段。</summary>
    public static string BehaviorFingerprint(JsonObject raw)
    {
        var project = new JsonObject
        {
            ["trigger"] = ProjectSection(raw["scene_trigger"]),
            ["condition"] = ProjectSection(raw["scene_condition"]),
            ["action"] = ProjectSection(raw["scene_action"]),
            ["else"] = ProjectSection(raw["scene_else_action"]),
            ["timewindow"] = ProjectSection(raw["timewindow"])
        };
        return Canonical(project);
    }

    private static JsonNode? ProjectSection(JsonNode? node)
    {
        var section = Section(node);
        if (section is null) return null;
        return StripNoise(section);
    }

    private static JsonNode? StripNoise(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (BehaviorNoiseKeys.Contains(kv.Key)) continue;
                    result[kv.Key] = StripNoise(Section(kv.Value));
                }
                // extra_json 只留设备身份（did）与子筛选，不比较 voice_alias / device_name
                if (result.ContainsKey("extra_json"))
                {
                    var extra = result["extra_json"] as JsonObject;
                    var slim = new JsonObject();
                    if (extra?["did"] is not null) slim["did"] = extra["did"]!.DeepClone();
                    if (extra?["sub_props"] is not null) slim["sub_props"] = StripNoise(extra["sub_props"]);
                    if (extra?["voice_alias"] is not null) slim["voice_alias"] = StripNoise(extra["voice_alias"]);
                    result["extra_json"] = slim;
                }
                return result;
            }
            case JsonArray arr:
            {
                var result = new JsonArray();
                foreach (var item in arr) result.Add(StripNoise(item));
                return result;
            }
            default:
                return node.DeepClone();
        }
    }

    /// <summary>在已有场景里找「行为完全相同」的一条（同类别、忽略名字 / 卡片编号 / 展示名）；没有返回 null。</summary>
    public static MijiaScene? FindBehaviorDuplicate(
        IEnumerable<MijiaScene> scenes, JsonObject candidate, bool automation, string? excludeSceneId = null)
    {
        var target = BehaviorFingerprint(candidate);
        foreach (var scene in scenes)
        {
            if (scene.IsAutomation != automation) continue;
            if (scene.Raw is null) continue;
            if (!string.IsNullOrEmpty(excludeSceneId) && scene.SceneId == excludeSceneId) continue;
            if (BehaviorFingerprint(scene.Raw) == target) return scene;
        }
        return null;
    }

    // ===== 保存前冲突检测 / 保存后回读 =====

    /// <summary>
    /// 保存前核对：云端当前报文与 <paramref name="expectedRaw"/>（打开面板 / 拉列表时的那份）是否一致。
    /// 一致或云端暂时读不到返回 null；被别处改过返回给用户看的原因。
    /// </summary>
    public static async Task<string?> CheckConflictAsync(
        MijiaClient client, string homeId, string sceneId, JsonObject expectedRaw)
    {
        JsonObject? fresh;
        try { fresh = await client.GetSceneRawFromCloudAsync(homeId, sceneId).ConfigureAwait(false); }
        catch { return null; }
        if (fresh is null) return null;

        return StrictFingerprint(expectedRaw) == StrictFingerprint(fresh)
            ? null
            : "这条场景在别处被改过（可能是在米家 App 或其他设备上），为避免覆盖你的新改动，请关闭面板重新打开后再改";
    }

    /// <summary>保存后回读比对，返回差异段名列表（空表示一致）；读不到返回 null。</summary>
    public static async Task<List<string>?> ReadBackDiffAsync(
        MijiaClient client, string homeId, string sceneId, JsonObject submitted)
    {
        JsonObject? fresh;
        try { fresh = await client.GetSceneRawFromCloudAsync(homeId, sceneId).ConfigureAwait(false); }
        catch { return null; }
        if (fresh is null) return null;

        var diffs = new List<string>();
        foreach (var key in ComparedSections)
        {
            if (key == "common_used_roomIds" && !submitted.ContainsKey(key) && !fresh.ContainsKey(key)) continue;
            var expected = submitted.ContainsKey(key) ? Section(submitted[key]) : null;
            var actual = fresh.ContainsKey(key) ? Section(fresh[key]) : null;

            // 行为段按语义比对：云端会重新生成随机 sa_id、调整字典序 / order 等，
            // 这些不是用户关心的差异，逐字节比会把正常保存误报成「回读不一致」
            var behavior = key is "scene_action" or "scene_else_action" or "scene_condition" or "scene_trigger";
            if (behavior)
            {
                if (Canonical(StripNoise(expected)) != Canonical(StripNoise(actual))) diffs.Add(key);
            }
            else if (Canonical(expected) != Canonical(actual))
            {
                diffs.Add(key);
            }
        }
        return diffs;
    }

    /// <summary>把差异段名翻成人话给日志 / 工具结果用。</summary>
    public static string DescribeDiff(IReadOnlyList<string> diffs)
    {
        if (diffs.Count == 0) return "回读一致";
        var labels = diffs.Select(d => d switch
        {
            "scene_action" => "执行动作",
            "scene_else_action" => "否则分支",
            "scene_condition" => "状态条件",
            "scene_trigger" => "触发条件",
            "timewindow" => "生效时段",
            "common_use" => "全屋页显示",
            "common_used_roomIds" or "common_used_room_ids" => "房间页显示",
            "enable_push" => "执行通知",
            "icon_url" => "图标",
            "name" => "名称",
            "enable" => "启用状态",
            _ => d
        });
        return "回读与提交不一致：" + string.Join("、", labels);
    }
}