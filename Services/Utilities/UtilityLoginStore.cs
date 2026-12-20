// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 记住各电网平台的登录账号（同一平台可记多个账号）；填过密码的账号把密码经 <see cref="SecretStore"/> 加密后一起落盘
/// （Windows DPAPI / macOS 本机密钥 AES-GCM），供会话失效时自动重新登录。
/// 这份文件属于登录态，只留在本机，不随跨电脑备份迁移。
/// </summary>
public sealed class UtilityLoginStore
{
    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<LoginRecord>> _items;
    private readonly JsonSerializerOptions _json = UtilityJson.CreateOptions();

    public UtilityLoginStore(string file)
    {
        _file = file;
        _items = Load(file);
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataDir, "utility-logins.json");

    public bool Has(string providerId) => GetAccounts(providerId).Count > 0;

    /// <summary>某平台记住的登录账号列表（按首次登录顺序）。</summary>
    public IReadOnlyList<string> GetAccounts(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return Array.Empty<string>();
        lock (_gate)
            return _items.TryGetValue(providerId, out var list)
                ? list.Select(r => r.Account).Where(a => !string.IsNullOrWhiteSpace(a)).ToList()
                : Array.Empty<string>();
    }

    /// <summary>兼容旧调用：取该平台第一个记住的账号。</summary>
    public string? GetAccount(string providerId) => GetAccounts(providerId).FirstOrDefault();

    public bool HasPassword(string providerId, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        lock (_gate)
        {
            if (!_items.TryGetValue(providerId, out var list)) return false;
            var record = FindRecord(list, account);
            return record is not null && !string.IsNullOrWhiteSpace(record.PasswordProtected);
        }
    }

    /// <summary>解密记住的密码；没有加密密码或本机解不开时返回 null。</summary>
    public string? GetPassword(string providerId, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        string? protectedText;
        lock (_gate)
        {
            if (!_items.TryGetValue(providerId, out var list)) return null;
            protectedText = FindRecord(list, account)?.PasswordProtected;
        }
        if (string.IsNullOrWhiteSpace(protectedText)) return null;
        return SecretStore.Unprotect(protectedText);
    }

    /// <summary>记住账号；<paramref name="password"/> 非空时同时加密保存密码，传 null 保留原有密码。</summary>
    public void Remember(string providerId, string account, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        var cleanAccount = (account ?? "").Trim();
        if (cleanAccount.Length == 0) return;
        lock (_gate)
        {
            if (!_items.TryGetValue(providerId, out var list))
            {
                list = new List<LoginRecord>();
                _items[providerId] = list;
            }

            var record = list.FirstOrDefault(r =>
                string.Equals(r.Account, cleanAccount, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                record = new LoginRecord { Account = cleanAccount };
                list.Add(record);
            }
            else
            {
                record.Account = cleanAccount;
            }

            if (!string.IsNullOrEmpty(password))
            {
                // 保护失败就不落盘密码，绝不退回明文
                var protectedPassword = SecretStore.Protect(password);
                if (protectedPassword is not null) record.PasswordProtected = protectedPassword;
            }
            SaveLocked();
        }
    }

    /// <summary>清掉某账号记住的密码，只保留账号（例如自动重登发现密码已失效）。</summary>
    public void ForgetPassword(string providerId, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        lock (_gate)
        {
            if (!_items.TryGetValue(providerId, out var list)) return;
            var record = FindRecord(list, account);
            if (record is null) return;
            record.PasswordProtected = null;
            SaveLocked();
        }
    }

    /// <summary>退出登录：清掉指定账号（不传则清掉该平台全部账号），连账号带密码一起移除。</summary>
    public void Forget(string providerId, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        lock (_gate)
        {
            if (!_items.TryGetValue(providerId, out var list)) return;
            if (string.IsNullOrWhiteSpace(account))
            {
                _items.Remove(providerId);
            }
            else
            {
                list.RemoveAll(r => string.Equals(r.Account, account.Trim(), StringComparison.OrdinalIgnoreCase));
                if (list.Count == 0) _items.Remove(providerId);
            }
            SaveLocked();
        }
    }

    private static LoginRecord? FindRecord(List<LoginRecord> list, string? account) =>
        string.IsNullOrWhiteSpace(account)
            ? list.FirstOrDefault()
            : list.FirstOrDefault(r => string.Equals(r.Account, account.Trim(), StringComparison.OrdinalIgnoreCase));

    private Dictionary<string, List<LoginRecord>> Load(string file)
    {
        var result = new Dictionary<string, List<LoginRecord>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(file)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var provider in doc.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(provider.Name)) continue;
                var list = new List<LoginRecord>();
                if (provider.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in provider.Value.EnumerateArray())
                    {
                        var item = JsonSerializer.Deserialize<LoginRecord>(element.GetRawText(), _json);
                        if (item is not null && !string.IsNullOrWhiteSpace(item.Account)) list.Add(item);
                    }
                }
                else if (provider.Value.ValueKind == JsonValueKind.Object)
                {
                    // 兼容旧格式：{ providerId: { account, passwordProtected } }
                    var item = JsonSerializer.Deserialize<LoginRecord>(provider.Value.GetRawText(), _json);
                    if (item is not null && !string.IsNullOrWhiteSpace(item.Account)) list.Add(item);
                }
                if (list.Count > 0) result[provider.Name] = list;
            }
        }
        catch
        {
            result.Clear();
        }
        return result;
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, _json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch
        {
            // 写盘失败只影响下次启动后的自动填充，不影响本次运行
        }
    }

    private sealed class LoginRecord
    {
        public string Account { get; set; } = "";
        public string? PasswordProtected { get; set; }
    }
}