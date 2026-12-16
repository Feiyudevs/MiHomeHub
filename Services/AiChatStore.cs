// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services;

/// <summary>存档里的一行问答；只留能重看的内容，工具进度这类过程不留。</summary>
public sealed class AiStoredMessage
{
    /// <summary>user / assistant / error。</summary>
    public string Kind { get; set; } = "user";

    public string Text { get; set; } = "";
}

/// <summary>一段对话的存档：标题取第一句提问，归档后不删除、只收进另一栏。</summary>
public sealed class AiStoredSession
{
    public string Id { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>ISO 时间，排序与展示都用它。</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public bool Archived { get; set; }

    public List<AiStoredMessage> Messages { get; set; } = new();
}

/// <summary>
/// 对话记录的落盘：整份列表存成一个 JSON，写盘先落临时文件再替换，写一半断电也不会把旧记录冲掉。
/// </summary>
public static class AiChatStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Dir => Path.Combine(AppPaths.ConfigDir, "ai-chats");

    private static string PathOf(string id) => Path.Combine(Dir, $"{id}.json");

    /// <summary>读出全部记录，按更新时间倒序；坏掉的文件跳过，不影响其他记录。</summary>
    public static List<AiStoredSession> Load()
    {
        var list = new List<AiStoredSession>();
        try
        {
            if (!Directory.Exists(Dir)) return list;
            foreach (var file in Directory.EnumerateFiles(Dir, "*.json"))
            {
                try
                {
                    var session = JsonSerializer.Deserialize<AiStoredSession>(File.ReadAllText(file), Json);
                    if (session is null || session.Messages.Count == 0) continue;
                    if (string.IsNullOrWhiteSpace(session.Id)) session.Id = Path.GetFileNameWithoutExtension(file);
                    list.Add(session);
                }
                catch
                {
                    // 单个文件坏了就当没存过
                }
            }
        }
        catch
        {
            // 目录读不了，按空记录处理
        }

        return list.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    /// <summary>一段对话一个文件：归档与删除都只动自己那一份，不会牵连其他记录。</summary>
    public static bool Save(AiStoredSession session)
    {
        if (string.IsNullOrWhiteSpace(session.Id) || session.Messages.Count == 0) return false;
        try
        {
            Directory.CreateDirectory(Dir);
            var path = PathOf(session.Id);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(session, Json));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Delete(string id)
    {
        try
        {
            var path = PathOf(id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉就留着，下次还能看到
        }
    }
}
