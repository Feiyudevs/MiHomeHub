// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.Profile;

/// <summary>备份包里的登录凭证；为了让新电脑直接还原登录，包内按明文保存，界面必须提示风险。</summary>
internal sealed class LoginPortableResult
{
    public byte[]? Entry { get; init; }

    public List<UserDataManifestAccount> Accounts { get; init; } = new();
}

/// <summary>
/// 登录信息的便携备份与还原：本机 auth.json / accounts.json 是 DPAPI / 本机密钥加密的，
/// 换电脑解不开；勾选「登录信息」后把解密出的凭证放入备份包（换机可还原因而包内是明文），
/// 导入时再交给新机器的 <see cref="SecretStore"/> 重新加密落盘。
/// </summary>
internal static class UserDataLogin
{
    private static readonly JsonSerializerOptions Write = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>读取本机登录凭证并按选中的账号裁剪成可跨机器携带的 JSON，不修改本机文件。</summary>
    public static LoginPortableResult BuildPortableEntry(
        string authPath, string accountsPath, IReadOnlyCollection<string>? selectedUids = null)
    {
        var auth = ReadPlainObject(authPath);
        var accounts = ReadPlainArray(accountsPath);
        var selected = selectedUids is null ? null : new HashSet<string>(selectedUids, StringComparer.Ordinal);

        bool Include(string uid) => selected is null || selected.Contains(uid);

        var activeUid = auth is null ? "" : ReadUid(auth, "userId");
        var keptAccounts = new JsonArray();
        var metas = new List<UserDataManifestAccount>();

        if (accounts is not null)
        {
            foreach (var node in accounts)
            {
                if (node is not JsonObject record) continue;
                var uid = ReadUid(record, "uid");
                if (uid.Length == 0) uid = ReadAuthUid(record);
                if (uid.Length == 0 || !Include(uid)) continue;
                keptAccounts.Add(record.DeepClone());
                metas.Add(new UserDataManifestAccount
                {
                    Uid = uid,
                    Label = ReadLabel(record),
                    Active = uid == activeUid,
                });
            }
        }

        var includeAuth = auth is not null && (activeUid.Length == 0 ? selected is null : Include(activeUid));
        if (!includeAuth && keptAccounts.Count == 0)
            return new LoginPortableResult();

        if (includeAuth && metas.All(m => m.Uid != activeUid))
        {
            metas.Add(new UserDataManifestAccount
            {
                Uid = activeUid,
                Label = "",
                Active = true,
            });
        }

        var root = new JsonObject();
        if (includeAuth) root["auth"] = auth!.DeepClone();
        if (keptAccounts.Count > 0) root["accounts"] = keptAccounts;

        return new LoginPortableResult
        {
            Entry = Utf8.GetBytes(root.ToJsonString(Write)),
            Accounts = metas,
        };
    }

    /// <summary>
    /// 把包内明文登录信息按选中账号写回本机：accounts.json 只保留选中的账号，
    /// auth.json 仅在当前登录账号被选中时覆盖；写盘前先备份旧文件。
    /// </summary>
    public static int ImportPortableEntry(
        byte[] bytes,
        string authPath,
        string accountsPath,
        Action<string> backup,
        IReadOnlyCollection<string>? selectedUids = null)
    {
        if (bytes is null || bytes.Length == 0) return 0;

        JsonObject root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject
                   ?? throw new InvalidDataException("登录信息不是有效的 JSON 对象");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("登录信息格式不正确：" + ex.Message);
        }

        var selected = selectedUids is null ? null : new HashSet<string>(selectedUids, StringComparer.Ordinal);
        var auth = root["auth"] as JsonObject;
        var activeUid = auth is null ? "" : ReadUid(auth, "userId");
        var includeAuth = auth is not null &&
                          (activeUid.Length == 0 ? selected is null : selected is null || selected.Contains(activeUid));

        var keptAccounts = new JsonArray();
        if (root["accounts"] is JsonArray accounts)
        {
            foreach (var node in accounts)
            {
                if (node is not JsonObject record) continue;
                var uid = ReadUid(record, "uid");
                if (uid.Length == 0) uid = ReadAuthUid(record);
                if (selected is not null && !selected.Contains(uid)) continue;
                keptAccounts.Add(record.DeepClone());
            }
        }

        // 备份里的当前账号没勾选、但勾选了其它账号时，用第一个选中账号的凭证作为新的当前登录，
        // 这样新电脑只还原某个账号也能直接登录，不会停在登录页无从选择。
        JsonObject? activeAuth = includeAuth ? auth : null;
        if (activeAuth is null && keptAccounts.Count > 0 &&
            keptAccounts[0] is JsonObject firstRecord &&
            firstRecord["auth"] is JsonObject firstAuth)
        {
            activeAuth = firstAuth;
        }

        var written = 0;
        if (keptAccounts.Count > 0)
        {
            written += WriteProtected(accountsPath, keptAccounts.ToJsonString(Write), backup);
        }
        if (activeAuth is not null)
        {
            written += WriteProtected(authPath, activeAuth.ToJsonString(Write), backup);
        }
        return written;
    }

    private static int WriteProtected(string path, string plainJson, Action<string> backup)
    {
        var protectedText = SecretStore.Protect(plainJson);
        if (string.IsNullOrEmpty(protectedText))
            throw new InvalidOperationException("本机无法加密保存登录凭证，已取消还原");

        backup(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFile.WriteAllText(path, protectedText);
        if (OperatingSystem.IsMacOS())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        return 1;
    }

    private static JsonObject? ReadPlainObject(string path)
        => ReadPlainNode(path) as JsonObject;

    private static JsonArray? ReadPlainArray(string path)
        => ReadPlainNode(path) as JsonArray;

    private static JsonNode? ReadPlainNode(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text) || SecretStore.IsLegacyKeychain(text)) return null;

            string? plainText;
            if (SecretStore.IsProtected(text))
            {
                plainText = SecretStore.Unprotect(text);
                if (plainText is null) return null;
            }
            else
            {
                plainText = text;
            }

            if (string.IsNullOrWhiteSpace(plainText)) return null;
            return JsonNode.Parse(plainText);
        }
        catch
        {
            // 单个文件损坏或解不开就不带它，避免整个备份失败
            return null;
        }
    }

    private static string ReadUid(JsonObject node, string property)
    {
        try
        {
            return node[property]?.GetValue<string>()?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string ReadAuthUid(JsonObject record)
    {
        if (record["auth"] is JsonObject auth)
            return ReadUid(auth, "userId");
        return "";
    }

    private static string ReadLabel(JsonObject record)
    {
        foreach (var name in new[] { "nick", "nickName", "name" })
        {
            var value = record[name]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return "";
    }
}
