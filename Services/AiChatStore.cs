// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services;

/// <summary>确认卡里保存下来的一行：可改名的方案行与静态说明行都原样保留。</summary>
public sealed class AiStoredConfirmItem
{
    public string Kind { get; set; } = "";

    public string StaticText { get; set; } = "";

    public string Name { get; set; } = "";

    public string Detail { get; set; } = "";

    public string Error { get; set; } = "";
}

/// <summary>选择卡里保存下来的一行候选与当时的勾选状态。</summary>
public sealed class AiStoredPickOption
{
    public string Name { get; set; } = "";

    public string Label { get; set; } = "";

    public string Detail { get; set; } = "";

    public bool Selected { get; set; }
}

/// <summary>回答末尾的快捷按钮：一句指令（可再次发送）或绑定某个场景的「执行一次」。</summary>
public sealed class AiStoredAction
{
    public string Text { get; set; } = "";

    public string Command { get; set; } = "";

    public string SceneName { get; set; } = "";

    public string SceneId { get; set; } = "";

    /// <summary>还能不能再点：点过的「执行一次」只留「已执行」，不再重复下发。</summary>
    public bool Runnable { get; set; }
}

/// <summary>
/// 存档里的一行；对话与绘图共用一段会话，界面上出现过的内容原样保留，
/// 只有「正在思考」这类瞬时提示不落盘。
/// </summary>
public sealed class AiStoredMessage
{
    /// <summary>
    /// 对话：user / assistant / error / tool（工具进度）/ confirm（确认卡）/ pick（选择卡）；
    /// 绘图：draw-user（提示词）/ draw-result（出图）/ draw-error。
    /// 老版本纯绘图会话里的 user / result / error 在读取时统一换成 draw- 前缀。
    /// </summary>
    public string Kind { get; set; } = "user";

    public string Text { get; set; } = "";

    /// <summary>绘图结果的底栏小字：清晰度 · 尺寸 · 模型；对话消息为空不落盘。</summary>
    public string? Meta { get; set; }

    /// <summary>
    /// 图片在本机 files/&lt;会话 id&gt;/ 下的文件名：绘图结果、对话里发的图与抓到的画面都走这里；
    /// 图不进 JSON，回看时按名重新解码。
    /// </summary>
    public List<string>? Images { get; set; }

    /// <summary>工具进度气泡的动作名与合并次数，回看时文字已在 Text 里。</summary>
    public string? ToolLabel { get; set; }

    public int? ToolCount { get; set; }

    public bool? ToolFailed { get; set; }

    /// <summary>确认卡主按钮文字（创建 / 保存 / 执行）。</summary>
    public string? ConfirmLabel { get; set; }

    public List<AiStoredConfirmItem>? ConfirmItems { get; set; }

    /// <summary>选择卡的单选 / 多选、输入框与候选勾选结果。</summary>
    public bool? PickMulti { get; set; }

    public bool? PickAllowInput { get; set; }

    public string? PickInputHint { get; set; }

    public string? PickInputText { get; set; }

    public List<AiStoredPickOption>? PickOptions { get; set; }

    /// <summary>回答末尾的快捷按钮。</summary>
    public List<AiStoredAction>? Actions { get; set; }

    /// <summary>换图标卡完成态：换上的新图标 / 换之前的原图标在会话图片目录里的文件名。</summary>
    public string? IconAfter { get; set; }

    public string? IconBefore { get; set; }
}

/// <summary>一段对话（含其中画过的图）的存档：标题取第一句提问，归档后不删除、只收进另一栏。</summary>
public sealed class AiStoredSession
{
    public string Id { get; set; } = "";

    /// <summary>chat = 对话为主（可混有绘图），draw = 只有绘图（也用来给老存档做格式识别）。</summary>
    public string Kind { get; set; } = "chat";

    public string Title { get; set; } = "";

    /// <summary>ISO 时间，排序与展示都用它。</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public bool Archived { get; set; }

    public List<AiStoredMessage> Messages { get; set; } = new();
}

/// <summary>
/// 对话记录的持久化：统一存放在 <c>%APPDATA%\Feiyu\MiHomeHub\data\ai.db</c>（见 <see cref="AiDatabase"/>）——
/// 一段会话一行 chat_sessions，会话里的图片按 BLOB 存 chat_images。
/// 单条 upsert / 事务删除，写到一半断电由 SQLite 事务保证不会留下半截记录。
/// </summary>
public static class AiChatStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>存档 JSON 的读写：与回归测试共用同一套序列化选项。</summary>
    internal static string Serialize(AiStoredSession session) => JsonSerializer.Serialize(session, Json);

    internal static AiStoredSession? Deserialize(string json) => JsonSerializer.Deserialize<AiStoredSession>(json, Json);

    /// <summary>读出全部记录，按更新时间倒序；坏掉的记录跳过，不影响其他记录。</summary>
    public static List<AiStoredSession> Load()
    {
        var list = new List<AiStoredSession>();
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, kind, title, updated_at, archived, messages FROM chat_sessions ORDER BY updated_at DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var messages = JsonSerializer.Deserialize<List<AiStoredMessage>>(reader.GetString(5), Json);
                    if (messages is null || messages.Count == 0) continue;

                    var session = new AiStoredSession
                    {
                        Id = reader.GetString(0),
                        Kind = reader.GetString(1),
                        Title = reader.GetString(2),
                        UpdatedAt = new DateTime(reader.GetInt64(3), DateTimeKind.Local),
                        Archived = reader.GetInt64(4) != 0,
                        Messages = messages,
                    };
                    if (string.IsNullOrWhiteSpace(session.Kind)) session.Kind = "chat";

                    // 老版本一段只装对话或只装绘图：纯绘图会话里的 user / result / error 换成 draw- 前缀，
                    // 好和新版「对话与绘图共用一段」的存档区分开
                    if (string.Equals(session.Kind, "draw", StringComparison.Ordinal))
                    {
                        foreach (var message in session.Messages)
                        {
                            message.Kind = message.Kind switch
                            {
                                "user" => "draw-user",
                                "result" => "draw-result",
                                "error" => "draw-error",
                                _ => message.Kind,
                            };
                        }
                    }

                    list.Add(session);
                }
                catch
                {
                    // 单条记录坏了就当没存过
                }
            }
        }
        catch
        {
            // 库打不开，按空记录处理
        }

        return list.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    /// <summary>把一张画好的图存进这段会话的图片表，返回落盘文件名；失败返回 null（记录里就不挂这张）。</summary>
    public static string? SaveImage(string sessionId, byte[] data, string extension = "png")
    {
        if (string.IsNullOrWhiteSpace(sessionId) || data.Length == 0) return null;
        try
        {
            // 按原图格式落扩展名：SVG 存原文，回看时照样走矢量光栅化
            var ext = new string((extension ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (ext.Length == 0 || ext.Length > 5) ext = "png";
            var name = Guid.NewGuid().ToString("N")[..16] + "." + ext;

            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO chat_images(session_id, name, data) VALUES ($sid, $name, $data)";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$data", data);
            cmd.ExecuteNonQuery();
            return name;
        }
        catch
        {
            // 写不进图片表时图还在内存里能看能另存，只是回看不到这张
            return null;
        }
    }

    /// <summary>这张图是否已经落在这段会话里：重复落盘时直接复用，不再多写一份。</summary>
    public static bool HasImage(string sessionId, string name)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM chat_images WHERE session_id = $sid AND name = $name LIMIT 1";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(name));
            return cmd.ExecuteScalar() is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按会话 id + 文件名读回原图字节；图片已被清掉就返回 null。</summary>
    public static byte[]? LoadImage(string sessionId, string name)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT data FROM chat_images WHERE session_id = $sid AND name = $name LIMIT 1";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(name));
            using var reader = cmd.ExecuteReader();
            return reader.Read() && !reader.IsDBNull(0) ? reader.GetFieldValue<byte[]>(0) : null;
        }
        catch
        {
            // 读不了按缺图处理，不让整段记录打不开
            return null;
        }
    }

    /// <summary>一段对话一行：归档与删除都只动自己那一行（连带它的图片），不会牵连其他记录。</summary>
    public static bool Save(AiStoredSession session)
    {
        if (string.IsNullOrWhiteSpace(session.Id) || session.Messages.Count == 0) return false;
        try
        {
            var messages = JsonSerializer.Serialize(session.Messages, Json);
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO chat_sessions(id, kind, title, updated_at, archived, messages)
                VALUES ($id, $kind, $title, $updated, $archived, $messages)
                ON CONFLICT(id) DO UPDATE SET
                    kind = excluded.kind,
                    title = excluded.title,
                    updated_at = excluded.updated_at,
                    archived = excluded.archived,
                    messages = excluded.messages
                """;
            cmd.Parameters.AddWithValue("$id", session.Id);
            cmd.Parameters.AddWithValue("$kind", string.IsNullOrWhiteSpace(session.Kind) ? "chat" : session.Kind);
            cmd.Parameters.AddWithValue("$title", session.Title ?? "");
            cmd.Parameters.AddWithValue("$updated", session.UpdatedAt.Ticks);
            cmd.Parameters.AddWithValue("$archived", session.Archived ? 1 : 0);
            cmd.Parameters.AddWithValue("$messages", messages);
            return cmd.ExecuteNonQuery() > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        try
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM chat_sessions WHERE id = $id; DELETE FROM chat_images WHERE session_id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch
        {
            // 删不掉就留着，下次还能看到
        }
    }
}
