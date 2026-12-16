// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>一条场景 / 自动化在某次改动后的完整快照：整条原始报文，外加当时的名称与启停态。</summary>
public sealed class SceneVersion
{
    /// <summary>记下这一版的时刻（unix 毫秒）。</summary>
    public long SavedAt { get; set; }

    public string Name { get; set; } = "";

    public bool Enable { get; set; }

    /// <summary>这一版是怎么来的：保存前 / 保存后 / 换设备。</summary>
    public string Source { get; set; } = "";

    /// <summary>整条原始报文（与编辑接口原样回传用的是同一份结构）。</summary>
    public string Raw { get; set; } = "";

    [JsonIgnore]
    public DateTime LocalTime => DateTimeOffset.FromUnixTimeMilliseconds(SavedAt).LocalDateTime;
}

/// <summary>
/// 场景 / 自动化的本地版本轨：每次改动前后各留一版，<see cref="Track.Index"/> 指向云端现在这一版，
/// 退回上一版就是把游标往回挪一格再写回云端，连点几次就一路往前退。
/// <para>
/// 落盘在 <c>config\scene-versions.json</c>，每条对象最多留 5 版。
/// 只存本地：云端没有版本接口，也不该把整份场景定义再往别处传。
/// </para>
/// </summary>
public static class SceneVersionStore
{
    private const int MaxVersions = 5;

    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "scene-versions.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly object Gate = new();

    private static Dictionary<string, SceneVersionTrack>? _items;

    /// <summary>
    /// 记一次改动：<paramref name="before"/> 是改之前的报文、<paramref name="after"/> 是保存成功后云端的内容。
    /// 新建（scene_id 为 0）不记——没有「上一版」可言。
    /// </summary>
    public static void Capture(MijiaScene scene, JsonObject before, JsonObject? after, string source)
    {
        if (string.IsNullOrEmpty(scene.HomeId) || string.IsNullOrEmpty(scene.SceneId) || scene.SceneId == "0")
            return;

        var beforeRaw = before.ToJsonString();
        if (beforeRaw.Length == 0) return;
        var afterRaw = after?.ToJsonString();

        lock (Gate)
        {
            var items = Load();
            var track = GetTrack(items, scene.HomeId, scene.SceneId);

            // 第一次记：这一版就是改之前的样子
            if (track.Items.Count == 0)
                track.Items.Add(VersionOf(scene, beforeRaw, source));
            else if (track.Items[track.Index].Raw != beforeRaw)
            {
                // 云端内容和游标那一版对不上（别的实例 / 米家 App 改过）：先记下真实内容
                track.Items.Add(VersionOf(scene, beforeRaw, source));
                track.Index = track.Items.Count - 1;
            }

            if (afterRaw is { Length: > 0 } && afterRaw != beforeRaw)
            {
                // 保存成功：把新内容接在后面，游标指过去；之前退回后残留的「未来」版本一并丢掉
                if (track.Index < track.Items.Count - 1)
                    track.Items.RemoveRange(track.Index + 1, track.Items.Count - track.Index - 1);
                track.Items.Add(VersionOf(scene, afterRaw, source));
                track.Index = track.Items.Count - 1;
            }

            Trim(track);
            Save(items);
        }
    }

    /// <summary>退回时要写回的那一版（游标前一格）；已经是第一版时返回 null。</summary>
    public static SceneVersion? Previous(string homeId, string sceneId)
    {
        if (string.IsNullOrEmpty(homeId) || string.IsNullOrEmpty(sceneId)) return null;
        lock (Gate)
        {
            var track = FindTrack(Load(), homeId, sceneId);
            return track is { Index: > 0 } ? track.Items[track.Index - 1] : null;
        }
    }

    /// <summary>有没有可退回的版本（右键菜单据此决定要不要露出来）。</summary>
    public static bool Has(string homeId, string sceneId) => Previous(homeId, sceneId) is not null;

    /// <summary>写回成功之后把游标挪到退回的那一版。</summary>
    public static void MarkRestored(string homeId, string sceneId)
    {
        lock (Gate)
        {
            var items = Load();
            var track = FindTrack(items, homeId, sceneId);
            if (track is not { Index: > 0 }) return;
            track.Index--;
            Save(items);
        }
    }

    /// <summary>还能退几版，日志与提示用。</summary>
    public static int Remaining(string homeId, string sceneId)
    {
        lock (Gate)
        {
            return FindTrack(Load(), homeId, sceneId)?.Index ?? 0;
        }
    }

    private static SceneVersion VersionOf(MijiaScene scene, string raw, string source)
    {
        // 名称以报文里的为准：保存那次 body 已经被改成新名字，scene 对象上还是旧的
        var node = JsonNode.Parse(raw) as JsonObject;
        var name = node?["name"]?.ToString();
        return new SceneVersion
        {
            SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Name = string.IsNullOrEmpty(name) ? scene.Name : name,
            Enable = node?["enable"] is JsonValue value && value.TryGetValue<bool>(out var enable)
                ? enable
                : scene.Enable,
            Source = source,
            Raw = raw,
        };
    }

    /// <summary>只留最近 5 版：从头砍，游标跟着前移。</summary>
    private static void Trim(SceneVersionTrack track)
    {
        var extra = track.Items.Count - MaxVersions;
        if (extra <= 0) return;
        track.Items.RemoveRange(0, extra);
        track.Index = Math.Max(0, track.Index - extra);
    }

    private static Dictionary<string, SceneVersionTrack> Load()
    {
        if (_items is not null) return _items;

        var items = new Dictionary<string, SceneVersionTrack>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FilePath))
            {
                var document = JsonSerializer.Deserialize<SceneVersionDocument>(File.ReadAllText(FilePath), Json);
                foreach (var pair in document?.Items ?? new Dictionary<string, SceneVersionTrack>())
                {
                    if (pair.Value is { Items.Count: > 0 })
                    {
                        pair.Value.Index = Math.Clamp(pair.Value.Index, 0, pair.Value.Items.Count - 1);
                        items[pair.Key] = pair.Value;
                    }
                }
            }
        }
        catch
        {
            // 文件写坏了就从空开始：历史版本不该拦着程序启动
        }

        _items = items;
        return items;
    }

    private static void Save(Dictionary<string, SceneVersionTrack> items)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new SceneVersionDocument { Items = items }, Json));
            File.Move(temp, FilePath, true);
        }
        catch (IOException)
        {
            // 写不进去就只在内存里留着，这次会话里仍能退回
        }
    }

    private static string Key(string homeId, string sceneId) => homeId + "|" + sceneId;

    private static SceneVersionTrack? FindTrack(Dictionary<string, SceneVersionTrack> items, string homeId, string sceneId)
        => items.TryGetValue(Key(homeId, sceneId), out var track) ? track : null;

    private static SceneVersionTrack GetTrack(Dictionary<string, SceneVersionTrack> items, string homeId, string sceneId)
    {
        var key = Key(homeId, sceneId);
        if (items.TryGetValue(key, out var track)) return track;
        track = new SceneVersionTrack();
        items[key] = track;
        return track;
    }

    /// <summary>一条对象的版本轨：快照列表 + 指向云端当前内容的游标。</summary>
    public sealed class SceneVersionTrack
    {
        public int Index { get; set; }

        public List<SceneVersion> Items { get; set; } = new();
    }

    /// <summary>落盘用的外层结构：键是「homeId|sceneId」。</summary>
    private sealed class SceneVersionDocument
    {
        public Dictionary<string, SceneVersionTrack> Items { get; set; } = new(StringComparer.Ordinal);
    }
}
