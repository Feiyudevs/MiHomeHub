// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 本机记住的米家账号列表，落在 data/accounts.json。
/// 与 auth.json 同一套本机加密（DPAPI / 本机密钥 AES），列表里每个账号都是一份等价凭证，
/// 所以绝不退回明文；加密不可用时这次不落盘，内存里照样能切。
/// <para>
/// <see cref="ActiveUid"/> 表示正在使用的账号，设备缓存按它分文件，切号后不会把上一个账号的
/// 设备列表当成秒开数据铺出来。
/// </para>
/// </summary>
public static class AccountStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "accounts.json");
    private static readonly object Gate = new();

    /// <summary>当前生效的账号 uid；空串表示未登录。由 MijiaAuth 在读取 / 保存凭证时同步。</summary>
    public static string ActiveUid { get; set; } = "";

    public static List<AccountRecord> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<AccountRecord>();
                var text = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(text) || !SecretStore.IsProtected(text)) return new List<AccountRecord>();

                var json = SecretStore.Unprotect(text);
                if (json is null) return new List<AccountRecord>();

                var list = JsonSerializer.Deserialize<List<AccountRecord>>(json) ?? new List<AccountRecord>();
                return list
                    .Where(r => !string.IsNullOrWhiteSpace(r.Auth?.UserId))
                    .ToList();
            }
            catch (Exception ex)
            {
                // 列表读不回来就当只有一个正在用的账号，不影响本次运行
                RuntimeDiagnostics.Note($"[accounts] 读取账号列表失败: {ex.GetType().Name}: {ex.Message}");
                return new List<AccountRecord>();
            }
        }
    }

    public static void Save(IReadOnlyList<AccountRecord> records)
    {
        lock (Gate)
        {
            try
            {
                if (records.Count == 0)
                {
                    if (File.Exists(FilePath)) File.Delete(FilePath);
                    return;
                }

                var json = JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true });
                var protectedText = SecretStore.Protect(json);
                if (protectedText is null)
                {
                    RuntimeDiagnostics.Note("[accounts] 加密存储不可用，本次不保存账号列表（避免明文保存凭证）");
                    return;
                }

                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(FilePath, protectedText);
                if (OperatingSystem.IsMacOS())
                {
                    // 与 auth.json 同口径：只给当前用户读写
                    try { File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
            }
            catch (Exception ex)
            {
                RuntimeDiagnostics.Note($"[accounts] 保存账号列表失败: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>从列表里删掉一个账号；退出登录时调用，删完一个不剩就连文件一起清掉。</summary>
    public static void Remove(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        var list = Load();
        if (list.RemoveAll(r => string.Equals(r.Uid, uid, StringComparison.Ordinal)
                                || string.Equals(r.Auth?.UserId, uid, StringComparison.Ordinal)) > 0)
            Save(list);
    }

    /// <summary>设备缓存用的文件名后缀；uid 只留安全字符，异常字符统一换成下划线。</summary>
    public static string SafeUid(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return "";
        foreach (var ch in Path.GetInvalidFileNameChars())
            uid = uid.Replace(ch, '_');
        return uid.Replace('/', '_').Replace('\\', '_');
    }
}
