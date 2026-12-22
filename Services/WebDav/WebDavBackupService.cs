// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.Profile;

namespace MiHomeHub.Services.WebDav;

public sealed record WebDavBackupResult(bool Success, string Message);

/// <summary>远端备份列表的一项。</summary>
public sealed class WebDavRemoteBackup
{
    public required string Name { get; init; }

    public string DeviceName { get; init; } = "";

    public DateTime Time { get; init; }

    public long Size { get; init; }

    public bool Manual { get; init; }

    public string DisplayDevice => DeviceName.Length > 0 ? DeviceName : "未命名设备";

    public string DisplayTime => Time == default ? "时间未知" : Time.ToString("yyyy-MM-dd HH:mm");

    public string DisplaySize => WebDavBackupService.FormatSize(Size);

    public string DisplayKind => Manual ? "手动" : "自动";

    public string Subtitle => $"{DisplayTime} · {DisplaySize}";
}

/// <summary>选中远端备份后解析出来的本地缓存与分类信息。</summary>
public sealed class WebDavInspectResult
{
    public required string RemoteName { get; init; }

    public required string LocalPath { get; init; }

    public required UserDataPackageInfo Package { get; init; }
}

/// <summary>WebDAV 备份、列表、还原与清理；所有配置读写都走 <see cref="WebDavBackupStore"/>。</summary>
public static class WebDavBackupService
{
    public static string ValidateConfig(WebDavBackupConfig config, bool requireUrl = true)
    {
        var url = (config.Url ?? "").Trim();
        if (url.Length == 0) return requireUrl ? "请先填写 WebDAV 地址" : "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "地址需以 http:// 或 https:// 开头";
        if (config.KeepCount < 0) return "保留备份数量需为非负整数";
        return "";
    }

    public static async Task TestConnectionAsync(WebDavBackupConfig config, CancellationToken ct = default)
    {
        var error = ValidateConfig(config);
        if (error.Length > 0) throw new InvalidOperationException(error);

        using var client = new WebDavClient(config.Url, config.Username, config.Password);
        await client.TestConnectionAsync(WebDavBackupStore.NormalizeRemoteDir(config.RemoteDir), ct)
            .ConfigureAwait(false);
    }

    /// <summary>手动备份一次：按当前勾选分类打包上传，上传成功后按设备分组清理旧备份。</summary>
    public static async Task<WebDavBackupResult> BackupAsync(WebDavBackupConfig config, CancellationToken ct = default)
    {
        string? tempZip = null;
        try
        {
            var error = ValidateConfig(config);
            if (error.Length > 0) return new WebDavBackupResult(false, "备份失败：" + error);

            var categories = config.SelectedCategories();
            if (categories.Count == 0)
                return new WebDavBackupResult(false, "备份失败：至少选择一个备份内容");

            var cacheDir = Path.Combine(AppPaths.Dir, "cache", "webdav");
            Directory.CreateDirectory(cacheDir);
            tempZip = Path.Combine(cacheDir, "backup-" + Guid.NewGuid().ToString("N") + ".zip");

            var now = DateTime.Now;
            var device = WebDavBackupStore.SanitizeDeviceName(config.DeviceName);
            var selectedLoginUids = config.LoginAccountSelection.Count > 0
                ? config.LoginAccountSelection.Where(pair => pair.Value).Select(pair => pair.Key).ToHashSet()
                : null;
            UserDataPackage.Export(tempZip, categories, device, selectedLoginUids);
            var bytes = await File.ReadAllBytesAsync(tempZip, ct).ConfigureAwait(false);
            if (bytes.Length == 0) throw new InvalidOperationException("没有可备份的数据，请检查备份内容");

            using var client = new WebDavClient(config.Url, config.Username, config.Password);
            var dir = WebDavBackupStore.NormalizeRemoteDir(config.RemoteDir);
            await client.EnsureDirectoryAsync(dir, ct).ConfigureAwait(false);

            var fileName = WebDavBackupStore.BuildManualFileName(now, device);
            await client.PutAsync(WebDavBackupStore.CombineRemotePath(dir, fileName), bytes, ct).ConfigureAwait(false);

            if (config.KeepCount > 0)
                await PruneAsync(client, dir, device, config.KeepCount, ct).ConfigureAwait(false);

            config.LastBackupAt = now.ToString("yyyy-MM-dd HH:mm");
            config.LastBackupSuccess = true;
            config.LastBackupMessage = "备份成功 · " + FormatSize(bytes.Length);
            SaveQuietly(config);
            return new WebDavBackupResult(true, config.LastBackupMessage);
        }
        catch (Exception ex)
        {
            var message = "备份失败：" + ex.Message;
            config.LastBackupAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            config.LastBackupSuccess = false;
            config.LastBackupMessage = message;
            SaveQuietly(config);
            return new WebDavBackupResult(false, message);
        }
        finally
        {
            TryDelete(tempZip);
        }
    }

    /// <summary>
    /// 按设备名分组挑出超出保留数量的旧备份：只清理当前设备分组（空设备名是独立分组），
    /// keep &lt;= 0 表示不限制。返回按最旧到次新的待删除文件名。
    /// </summary>
    internal static List<string> SelectExpiredBackups(IEnumerable<string> names, string? deviceName, int keep)
    {
        if (keep <= 0) return new List<string>();
        var currentDevice = WebDavBackupStore.SanitizeDeviceName(deviceName);
        return names
            .Where(WebDavBackupStore.IsBackupFileName)
            .Where(name => string.Equals(
                WebDavBackupStore.ParseDeviceName(name), currentDevice, StringComparison.Ordinal))
            .Select(name => (Name: name, Time: WebDavBackupStore.ParseFileTime(name) ?? DateTime.MinValue))
            .OrderByDescending(x => x.Time)
            .ThenByDescending(x => x.Name, StringComparer.Ordinal)
            .Skip(keep)
            .Select(x => x.Name)
            .Reverse()
            .ToList();
    }

    private static async Task PruneAsync(WebDavClient client, string dir, string currentDevice, int keep,
        CancellationToken ct)
    {
        try
        {
            var entries = await client.ListEntriesAsync(dir, ct).ConfigureAwait(false);
            var expired = SelectExpiredBackups(entries.Select(e => e.Name), currentDevice, keep);
            foreach (var name in expired)
            {
                try
                {
                    await client.DeleteAsync(
                        WebDavBackupStore.CombineRemotePath(dir, name), ct).ConfigureAwait(false);
                }
                catch
                {
                    // 清理旧备份失败不影响本次备份结果
                }
            }
        }
        catch
        {
            // 列出远端目录失败也不影响本次上传
        }
    }

    public static async Task<List<WebDavRemoteBackup>> ListRemoteBackupsAsync(WebDavBackupConfig config,
        CancellationToken ct = default)
    {
        var error = ValidateConfig(config);
        if (error.Length > 0) throw new InvalidOperationException(error);

        using var client = new WebDavClient(config.Url, config.Username, config.Password);
        var dir = WebDavBackupStore.NormalizeRemoteDir(config.RemoteDir);
        var entries = await client.ListEntriesAsync(dir, ct).ConfigureAwait(false);

        return entries
            .Where(e => WebDavBackupStore.IsBackupFileName(e.Name))
            .Select(e =>
            {
                var nameTime = WebDavBackupStore.ParseFileTime(e.Name);
                var time = nameTime ?? (e.LastModified == DateTimeOffset.MinValue ? default : e.LastModified.LocalDateTime);
                return new WebDavRemoteBackup
                {
                    Name = e.Name,
                    DeviceName = WebDavBackupStore.ParseDeviceName(e.Name),
                    Time = time,
                    Size = e.Size,
                    Manual = IsManualFileName(e.Name),
                };
            })
            .OrderByDescending(b => b.Time)
            .ThenByDescending(b => b.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsManualFileName(string name)
        => WebDavBackupStore.ParseFileTime(name) is not null &&
           WebDavBackupStore.HasManualTime(name);

    /// <summary>下载到本机缓存并解析清单，不改动本机数据。</summary>
    public static async Task<WebDavInspectResult> InspectRemoteAsync(WebDavBackupConfig config, string remoteName,
        CancellationToken ct = default)
    {
        ValidateRemoteName(remoteName);
        var error = ValidateConfig(config);
        if (error.Length > 0) throw new InvalidOperationException(error);

        using var client = new WebDavClient(config.Url, config.Username, config.Password);
        var dir = WebDavBackupStore.NormalizeRemoteDir(config.RemoteDir);
        var bytes = await client.GetBytesAsync(WebDavBackupStore.CombineRemotePath(dir, remoteName), ct)
            .ConfigureAwait(false);
        if (bytes.Length == 0) throw new InvalidDataException("远端备份文件是空的");

        var cacheDir = Path.Combine(AppPaths.Dir, "cache", "webdav");
        Directory.CreateDirectory(cacheDir);
        var localPath = Path.Combine(cacheDir, "inspect-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await File.WriteAllBytesAsync(localPath, bytes, ct).ConfigureAwait(false);
            var package = UserDataPackage.Inspect(localPath);
            return new WebDavInspectResult
            {
                RemoteName = remoteName,
                LocalPath = localPath,
                Package = package,
            };
        }
        catch
        {
            TryDelete(localPath);
            throw;
        }
    }

    public static UserDataImportResult Restore(
        WebDavInspectResult inspect, IEnumerable<UserDataCategory> categories,
        IReadOnlyCollection<string>? selectedLoginUids = null)
        => UserDataPackage.Import(inspect.LocalPath, categories, selectedLoginUids);

    public static async Task DeleteRemoteAsync(WebDavBackupConfig config, string remoteName,
        CancellationToken ct = default)
    {
        ValidateRemoteName(remoteName);
        var error = ValidateConfig(config);
        if (error.Length > 0) throw new InvalidOperationException(error);

        using var client = new WebDavClient(config.Url, config.Username, config.Password);
        var dir = WebDavBackupStore.NormalizeRemoteDir(config.RemoteDir);
        await client.DeleteAsync(WebDavBackupStore.CombineRemotePath(dir, remoteName), ct).ConfigureAwait(false);
    }

    public static void DeleteLocalCache(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 缓存文件删不掉留给后续清理，不影响界面
        }
    }

    private static void ValidateRemoteName(string remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName))
            throw new ArgumentException("远端备份文件名不能为空");
        if (remoteName.Contains('/') || remoteName.Contains('\\') || remoteName.Contains(".."))
            throw new ArgumentException("远端备份文件名不合法");
    }

    private static void SaveQuietly(WebDavBackupConfig config)
    {
        try { WebDavBackupStore.Save(config); }
        catch { /* 结果记录写不进去不影响本次备份返回 */ }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 临时文件删不掉留给系统清理 */ }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.##") + " MB";
    }
}
