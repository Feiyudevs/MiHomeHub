// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MiHomeHub.Services;

/// <summary>
/// 新功能小红点：入口角上点一枚红点提示「有新东西」，用户真正点开对应功能后记下已读并持久化，下次启动不再亮。
/// 每个新功能用自己的 key（见 <see cref="Keys"/>）：入口绑定 <see cref="IsVisible"/>，点开入口时调用 <see cref="MarkSeen"/>。
/// 只记在本机 config/feature-dots.json（纯查看提示，不随备份迁移）。
/// </summary>
public static class FeatureDotStore
{
    /// <summary>各个新功能的小红点 key。</summary>
    public static class Keys
    {
        /// <summary>第三方（局域网直连设备 + 水电燃气）。</summary>
        public const string ThirdParty = "thirdparty";

        /// <summary>AI 小爱管家。</summary>
        public const string AiButler = "ai-butler";

        /// <summary>3D Home 户型。</summary>
        public const string Home3D = "home-3d";
    }

    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "feature-dots.json");
    private static readonly object Gate = new();
    private static HashSet<string>? _seen;

    /// <summary>某个功能的小红点是否还亮着（还没点开过）。</summary>
    public static bool IsVisible(string key) => !Seen.Contains(key);

    /// <summary>记下某个功能已经点开过：小红点熄灭并写盘，下次启动不再亮。</summary>
    public static bool MarkSeen(string key)
    {
        bool added;
        lock (Gate)
        {
            added = Seen.Add(key);
            if (added) Save();
        }
        if (added) Changed?.Invoke(key);
        return added;
    }

    /// <summary>某个功能的小红点被记下已读时通知界面刷新，参数为变化的 key。</summary>
    public static event Action<string>? Changed;

    private static HashSet<string> Seen
    {
        get
        {
            lock (Gate)
            {
                return _seen ??= Load();
            }
        }
    }

    private static HashSet<string> Load()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(FilePath)) return set;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (doc.RootElement.TryGetProperty("seen", out var seen) && seen.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in seen.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } key)
                        set.Add(key);
            }
        }
        catch (Exception) { /* 配置损坏时按未读处理，下次点开会重新写盘 */ }
        return set;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            var keys = _seen!.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new { seen = keys }));
        }
        catch (Exception) { /* 只影响小红点记忆，写盘失败不阻塞操作 */ }
    }
}