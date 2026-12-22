// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MiHomeHub.Services.Profile;

namespace MiHomeHub.Services.WebDav;

/// <summary>WebDAV 云备份配置；密码只在内存里是明文，落盘时交给 <see cref="SecretStore"/> 加密。</summary>
public sealed class WebDavBackupConfig
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";

    [JsonPropertyName("username")] public string Username { get; set; } = "";

    /// <summary>应用密码明文；只在内存里保存，落盘与备份包分别走加密 / 明文字段。</summary>
    [JsonIgnore] public string Password { get; set; } = "";

    [JsonPropertyName("remoteDir")] public string RemoteDir { get; set; } = WebDavBackupStore.DefaultRemoteDir;

    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = "";

    /// <summary>保留备份数量；0 或留空表示不限制。</summary>
    [JsonPropertyName("keepCount")] public int KeepCount { get; set; }

    /// <summary>备份内容分类的稳定 key，对应 <see cref="UserDataCategoryInfo.Key"/>。</summary>
    [JsonPropertyName("selectedCategories")] public List<string> SelectedCategoryKeys { get; set; } =
        WebDavBackupStore.DefaultSelectedCategoryKeys();

    /// <summary>登录信息分类里各账号是否勾选（uid → 是否备份/还原）；没有记录时按全选处理。</summary>
    [JsonPropertyName("loginAccountSelection")] public Dictionary<string, bool> LoginAccountSelection { get; set; } =
        new(StringComparer.Ordinal);

    [JsonPropertyName("lastBackupAt")] public string LastBackupAt { get; set; } = "";

    [JsonPropertyName("lastBackupSuccess")] public bool LastBackupSuccess { get; set; }

    [JsonPropertyName("lastBackupMessage")] public string LastBackupMessage { get; set; } = "";

    /// <summary>当前勾选的分类；未知 key 直接忽略，空列表按默认（除 WebDAV 设置外全选）处理。</summary>
    public HashSet<UserDataCategory> SelectedCategories()
    {
        var keys = new HashSet<string>(SelectedCategoryKeys ?? new List<string>(), StringComparer.Ordinal);
        if (keys.Count == 0)
            return UserDataCategoryInfo.All
                .Where(i => i.Category != UserDataCategory.WebDav && i.Category != UserDataCategory.Login)
                .Select(i => i.Category)
                .ToHashSet();

        return UserDataCategoryInfo.All
            .Where(i => keys.Contains(i.Key))
            .Select(i => i.Category)
            .ToHashSet();
    }

    public void SetSelectedCategories(IEnumerable<UserDataCategory> categories)
    {
        var selected = new HashSet<UserDataCategory>(categories);
        SelectedCategoryKeys = UserDataCategoryInfo.All
            .Where(i => selected.Contains(i.Category))
            .Select(i => i.Key)
            .ToList();
    }
}

/// <summary>
/// 云端备份配置的读写：<c>config/webdav-backup.json</c> 用 <see cref="SecretStore"/> 保护密码；
/// 备份包里的 <c>profile/webdav-backup.json</c> 为了换机可还原，密码按 Sesame-F 约定以明文保存。
/// </summary>
public static class WebDavBackupStore
{
    public const string DefaultRemoteDir = "MiHomeHub";

    private const string FileNamePrefix = "mihomehub-backup-";
    private const string FileNameSuffix = ".zip";

    private static readonly Regex InvalidDeviceChars = new(@"[\\/:*?""<>|\x00-\x1f]+", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex FilePattern = new(
        @"^mihomehub-backup-(\d{4}-\d{2}-\d{2})(?:_(\d{6}))?(?:-(.+))?\.zip$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions JsonRead = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions JsonWrite = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object Gate = new();

    /// <summary>测试里替换配置落点，正式运行始终为 null。</summary>
    internal static string? OverridePath { get; set; }

    public static string ConfigPath => OverridePath ?? Path.Combine(AppPaths.ConfigDir, "webdav-backup.json");

    /// <summary>存储文件里的形态：密码只保存密文，其余字段与内存配置一致。</summary>
    private sealed class StoredFile
    {
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("passwordProtected")] public string? PasswordProtected { get; set; }
        [JsonPropertyName("remoteDir")] public string? RemoteDir { get; set; }
        [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }
        [JsonPropertyName("keepCount")] public int? KeepCount { get; set; }
        [JsonPropertyName("selectedCategories")] public List<string>? SelectedCategories { get; set; }
        [JsonPropertyName("loginAccountSelection")] public Dictionary<string, bool>? LoginAccountSelection { get; set; }
        [JsonPropertyName("lastBackupAt")] public string? LastBackupAt { get; set; }
        [JsonPropertyName("lastBackupSuccess")] public bool? LastBackupSuccess { get; set; }
        [JsonPropertyName("lastBackupMessage")] public string? LastBackupMessage { get; set; }
    }

    /// <summary>备份包里的形态：密码明文，方便新机器直接恢复连接。</summary>
    private sealed class PackageFile
    {
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("password")] public string? Password { get; set; }
        [JsonPropertyName("remoteDir")] public string? RemoteDir { get; set; }
        [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }
        [JsonPropertyName("keepCount")] public int? KeepCount { get; set; }
        [JsonPropertyName("selectedCategories")] public List<string>? SelectedCategories { get; set; }
        [JsonPropertyName("loginAccountSelection")] public Dictionary<string, bool>? LoginAccountSelection { get; set; }
    }

    public static List<string> DefaultSelectedCategoryKeys() => UserDataCategoryInfo.All
        .Where(i => i.Category != UserDataCategory.WebDav && i.Category != UserDataCategory.Login)
        .Select(i => i.Key)
        .ToList();

    public static WebDavBackupConfig Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(ConfigPath)) return new WebDavBackupConfig();
                var stored = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(ConfigPath, Encoding.UTF8), JsonRead);
                if (stored is null) return new WebDavBackupConfig();

                return new WebDavBackupConfig
                {
                    Url = stored.Url ?? "",
                    Username = stored.Username ?? "",
                    Password = UnprotectPassword(stored.PasswordProtected),
                    RemoteDir = stored.RemoteDir ?? DefaultRemoteDir,
                    DeviceName = stored.DeviceName ?? "",
                    KeepCount = Math.Max(0, stored.KeepCount ?? 0),
                    SelectedCategoryKeys = stored.SelectedCategories is { Count: > 0 }
                        ? stored.SelectedCategories
                        : DefaultSelectedCategoryKeys(),
                    LoginAccountSelection = stored.LoginAccountSelection ?? new Dictionary<string, bool>(StringComparer.Ordinal),
                    LastBackupAt = stored.LastBackupAt ?? "",
                    LastBackupSuccess = stored.LastBackupSuccess ?? false,
                    LastBackupMessage = stored.LastBackupMessage ?? "",
                };
            }
            catch
            {
                // 配置文件损坏时按未配置处理，不阻塞应用启动与界面打开
                return new WebDavBackupConfig();
            }
        }
    }

    public static void Save(WebDavBackupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (Gate)
        {
            var stored = new StoredFile
            {
                Url = config.Url?.Trim() ?? "",
                Username = config.Username?.Trim() ?? "",
                PasswordProtected = ProtectPassword(config.Password),
                RemoteDir = config.RemoteDir?.Trim() ?? DefaultRemoteDir,
                DeviceName = config.DeviceName ?? "",
                KeepCount = Math.Max(0, config.KeepCount),
                SelectedCategories = config.SelectedCategoryKeys ?? DefaultSelectedCategoryKeys(),
                LoginAccountSelection = config.LoginAccountSelection ?? new Dictionary<string, bool>(StringComparer.Ordinal),
                LastBackupAt = config.LastBackupAt ?? "",
                LastBackupSuccess = config.LastBackupSuccess,
                LastBackupMessage = config.LastBackupMessage ?? "",
            };
            JsonFile.WriteAllText(ConfigPath, JsonSerializer.Serialize(stored, JsonWrite));
        }
    }

    /// <summary>导出给备份包的内容：不含最近备份结果字段，密码明文。</summary>
    public static byte[] BuildPackageJsonBytes()
    {
        var config = Load();
        var package = new PackageFile
        {
            Url = config.Url,
            Username = config.Username,
            Password = config.Password,
            RemoteDir = config.RemoteDir,
            DeviceName = config.DeviceName,
            KeepCount = config.KeepCount,
            SelectedCategories = config.SelectedCategoryKeys,
            LoginAccountSelection = config.LoginAccountSelection,
        };
        var json = JsonSerializer.Serialize(package, JsonWrite);
        return new UTF8Encoding(false).GetBytes(json);
    }

    /// <summary>把备份包里的 WebDAV 设置写回本机，并把密码重新加密落盘。</summary>
    public static void ImportPackageBytes(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0) return;
        var package = JsonSerializer.Deserialize<PackageFile>(Encoding.UTF8.GetString(bytes), JsonRead);
        if (package is null) return;

        var config = new WebDavBackupConfig
        {
            Url = package.Url ?? "",
            Username = package.Username ?? "",
            Password = package.Password ?? "",
            RemoteDir = package.RemoteDir ?? DefaultRemoteDir,
            DeviceName = package.DeviceName ?? "",
            KeepCount = Math.Max(0, package.KeepCount ?? 0),
            SelectedCategoryKeys = package.SelectedCategories is { Count: > 0 }
                ? package.SelectedCategories
                : DefaultSelectedCategoryKeys(),
            LoginAccountSelection = package.LoginAccountSelection ?? new Dictionary<string, bool>(StringComparer.Ordinal),
        };
        Save(config);
    }

    private static string ProtectPassword(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return SecretStore.Protect(plain) ?? plain;
    }

    private static string UnprotectPassword(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!SecretStore.IsProtected(stored)) return stored;
        return SecretStore.Unprotect(stored) ?? "";
    }

    /// <summary>设备名用于文件名：去掉路径和系统非法字符，空格换 -，最长 24 字符。</summary>
    public static string SanitizeDeviceName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var value = InvalidDeviceChars.Replace(raw.Trim(), "_");
        value = Spaces.Replace(value, "-");
        value = value.Trim('.', '-');
        if (value.Length > 24) value = value[..24].Trim('.', '-');
        return value;
    }

    public static string NormalizeRemoteDir(string? raw)
    {
        if (raw is null) return DefaultRemoteDir;
        return raw.Trim().Trim('/', '\\');
    }

    public static string CombineRemotePath(string dir, string name)
    {
        var normalizedDir = NormalizeRemoteDir(dir);
        var fileName = name.Trim('/', '\\');
        return normalizedDir.Length == 0 ? fileName : normalizedDir + "/" + fileName;
    }

    public static string BuildManualFileName(DateTime now, string? deviceName)
    {
        var device = SanitizeDeviceName(deviceName);
        var suffix = device.Length > 0 ? "-" + device : "";
        return $"{FileNamePrefix}{now:yyyy-MM-dd_HHmmss}{suffix}{FileNameSuffix}";
    }

    public static bool IsBackupFileName(string? name)
        => !string.IsNullOrEmpty(name) && FilePattern.IsMatch(name);

    /// <summary>从文件名解析设备名；没有设备名（旧备份或默认空设备名）返回空串。</summary>
    public static string ParseDeviceName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return "";
        var match = FilePattern.Match(fileName);
        return match.Success ? match.Groups[3].Value : "";
    }

    /// <summary>文件名里是否带时分秒（手动备份）；自动备份只有日期。</summary>
    public static bool HasManualTime(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        var match = FilePattern.Match(fileName);
        return match.Success && match.Groups[2].Value.Length > 0;
    }

    /// <summary>从文件名解析备份时间；解析失败返回 null。</summary>
    public static DateTime? ParseFileTime(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var match = FilePattern.Match(fileName);
        if (!match.Success) return null;

        var date = match.Groups[1].Value;
        var time = match.Groups[2].Value;
        var text = time.Length > 0 ? date + "_" + time : date;
        var format = time.Length > 0 ? "yyyy-MM-dd_HHmmss" : "yyyy-MM-dd";
        return DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var parsed) ? parsed : null;
    }
}
