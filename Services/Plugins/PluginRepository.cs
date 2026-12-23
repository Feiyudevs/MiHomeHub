// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Services.Plugins;

/// <summary>一次拉取市场清单的结果。</summary>
public sealed record PluginIndexResult(PluginIndex? Index, bool FromCache, string Error);

/// <summary>
/// 插件仓库客户端：拉 GitHub 索引、下载校验、安装 / 卸载、版本比较。
/// <para>
/// 索引走 GitHub raw 主站，失败回落 jsDelivr 镜像；成功后缓存到 plugins/index-cache.json，
/// 断网时用上次缓存展示、但下载安装必须联网。
/// </para>
/// </summary>
public static class PluginRepository
{
    private static readonly string DefaultRawUrl = "https://raw.githubusercontent.com/Feiyudevs/MiHomeHub-Plugins/main/index.json";

    private static readonly string[] IndexUrls =
    {
        DefaultRawUrl,
        "https://cdn.jsdelivr.net/gh/Feiyudevs/MiHomeHub-Plugins@main/index.json",
    };

    /// <summary>联调用：环境变量 MIHOMEHUB_PLUGIN_INDEX 可把清单地址指到本地假服务（优先于 GitHub）。</summary>
    private static IEnumerable<string> EffectiveIndexUrls()
    {
        var custom = Environment.GetEnvironmentVariable("MIHOMEHUB_PLUGIN_INDEX");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            yield return custom.Trim();
            yield break;
        }
        foreach (var url in IndexUrls) yield return url;
    }

    private static readonly TimeSpan CacheFreshFor = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly string CachePath = Path.Combine(AppPaths.PluginsDir, "index-cache.json");

    /// <summary>待删除插件 id 列表（卸载时 dll 仍被加载占用，挪到下次启动清理）。</summary>
    private static readonly string PendingRemovalPath = Path.Combine(AppPaths.PluginsDir, ".pending-remove.txt");

    /// <summary>当前生效的最新索引（App 内安装 / 更新都以它为准）；未拉取过时为 null。</summary>
    public static PluginIndex? CurrentIndex { get; private set; }

    // ===== 索引 =====

    /// <summary>拉取市场索引：先看未过期的内存 / 磁盘缓存，再依次试 GitHub raw 与 jsDelivr 镜像。</summary>
    public static async Task<PluginIndexResult> FetchIndexAsync(bool force, CancellationToken ct)
    {
        if (!force && CurrentIndex is { } hot && DateTimeOffset.UtcNow - _currentAt < CacheFreshFor)
            return new(hot, true, "");

        var cached = LoadCached(out var cachedAt);
        if (!force && cached is not null && DateTimeOffset.UtcNow - cachedAt < CacheFreshFor)
        {
            CurrentIndex = cached;
            _currentAt = cachedAt;
            return new(cached, true, "");
        }

        var errors = new List<string>();
        foreach (var baseUrl in EffectiveIndexUrls())
        {
            try
            {
                // 加时间戳绕开 CDN / 代理对索引的短时缓存
                var url = $"{baseUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"{new Uri(baseUrl).Host} HTTP {(int)resp.StatusCode}");
                    continue;
                }
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var index = JsonSerializer.Deserialize<PluginIndex>(json, Json);
                if (index is null || index.Schema != 1)
                {
                    errors.Add($"{new Uri(baseUrl).Host} 清单格式不支持");
                    continue;
                }
                Normalize(index);
                SaveCache(json);
                CurrentIndex = index;
                _currentAt = DateTimeOffset.UtcNow;
                return new(index, false, "");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{new Uri(baseUrl).Host} {ex.Message}");
            }
        }

        foreach (var error in errors) RuntimeDiagnostics.Note($"plugin index: {error}");
        if (cached is not null)
        {
            CurrentIndex = cached;
            _currentAt = cachedAt;
            return new(cached, true, "当前网络不可用，显示上次缓存的清单");
        }
        var allMissing = errors.Count > 0 && errors.All(e => e.Contains("HTTP 404", StringComparison.Ordinal));
        return new(null, false, allMissing ? "社区仓库暂未上线" : "获取插件清单失败，请检查网络后重试");
    }

    private static DateTimeOffset _currentAt;

    /// <summary>启动时先用本地缓存的索引（不联网）：已下架 / 版本校验等判断在离线时也能生效。</summary>
    public static void EnsureCacheLoaded()
    {
        if (CurrentIndex is not null) return;
        var cached = LoadCached(out var cachedAt);
        if (cached is null) return;
        CurrentIndex = cached;
        _currentAt = cachedAt;
    }

    private static void Normalize(PluginIndex index)
    {
        index.Revoked ??= new();
        index.Plugins ??= new();
        foreach (var p in index.Plugins)
        {
            p.Categories ??= new();
            p.Auth ??= new();
            p.Permissions ??= new();
        }
    }

    /// <summary>索引里是否已下架该插件。</summary>
    public static bool IsRevoked(string? id) =>
        !string.IsNullOrEmpty(id) && CurrentIndex?.Revoked.Any(r => string.Equals(r, id, StringComparison.OrdinalIgnoreCase)) == true;

    private static PluginIndex? LoadCached(out DateTimeOffset writtenAt)
    {
        writtenAt = DateTimeOffset.MinValue;
        try
        {
            if (!File.Exists(CachePath)) return null;
            var json = File.ReadAllText(CachePath);
            var index = JsonSerializer.Deserialize<PluginIndex>(json, Json);
            if (index is null || index.Schema != 1) return null;
            Normalize(index);
            writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(CachePath), TimeSpan.Zero);
            return index;
        }
        catch
        {
            // 缓存损坏按没有缓存处理，重新联网拉一份
            return null;
        }
    }

    private static void SaveCache(string json)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.PluginsDir);
            File.WriteAllText(CachePath, json);
        }
        catch
        {
            // 缓存写不了不影响本次使用，下次再拉
        }
    }

    // ===== 本机已安装 =====

    /// <summary>本机所有已安装插件（每个插件取最高版本目录；待删除的跳过）。</summary>
    public static List<InstalledPlugin> Installed()
    {
        var list = new List<InstalledPlugin>();
        try
        {
            if (!Directory.Exists(AppPaths.PluginsDir)) return list;
            var pending = LoadPendingRemoval();
            foreach (var idDir in Directory.EnumerateDirectories(AppPaths.PluginsDir))
            {
                var id = Path.GetFileName(idDir);
                if (id.StartsWith('.')) continue;
                if (pending.Contains(id)) continue;
                InstalledPlugin? best = null;
                foreach (var verDir in Directory.EnumerateDirectories(idDir))
                {
                    var manifestPath = Path.Combine(verDir, "manifest.json");
                    if (!File.Exists(manifestPath)) continue;
                    try
                    {
                        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), Json);
                        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) continue;
                        if (!File.Exists(Path.Combine(verDir, manifest.Assembly))) continue;
                        var candidate = new InstalledPlugin { Manifest = manifest, Directory = verDir };
                        if (best is null || CompareVersions(manifest.Version, best.Manifest.Version) > 0)
                            best = candidate;
                    }
                    catch
                    {
                        // 单个版本目录清单损坏：跳过这个版本，其余插件照常
                    }
                }
                if (best is not null) list.Add(best);
            }
        }
        catch
        {
            // 插件目录读不了按没有插件处理
        }
        return list;
    }

    /// <summary>按 id 找本机已安装插件。</summary>
    public static InstalledPlugin? FindInstalled(string id) =>
        Installed().FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    // ===== 安装 / 卸载 =====

    /// <summary>下载并安装（或升级）索引里的一个插件；校验 SHA256 通过才解压落地。</summary>
    public static async Task InstallAsync(PluginIndexEntry entry, IProgress<string>? progress, CancellationToken ct)
    {
        if (IsRevoked(entry.Id)) throw new InvalidOperationException("该插件已被下架");
        if (string.IsNullOrWhiteSpace(entry.DownloadUrl) || string.IsNullOrWhiteSpace(entry.Sha256))
            throw new InvalidOperationException("插件清单缺少下载地址或校验值");

        Directory.CreateDirectory(AppPaths.PluginsDir);
        var root = AppPaths.PluginsDir;
        var tempZip = Path.Combine(root, $".dl-{entry.Id}-{Guid.NewGuid():N}.zip");
        var staging = Path.Combine(root, $".staging-{entry.Id}-{Guid.NewGuid():N}");
        try
        {
            progress?.Report("正在下载…");
            using (var resp = await Http.GetAsync(entry.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"下载失败：HTTP {(int)resp.StatusCode}");
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = File.Create(tempZip);
                await stream.CopyToAsync(file, ct).ConfigureAwait(false);
            }

            progress?.Report("正在校验…");
            var bytes = await File.ReadAllBytesAsync(tempZip, ct).ConfigureAwait(false);
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("校验失败：文件摘要与清单不一致，已放弃安装");

            progress?.Report("正在安装…");
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(tempZip, staging);

            var manifestPath = Path.Combine(staging, "manifest.json");
            if (!File.Exists(manifestPath))
                throw new InvalidOperationException("插件包缺少 manifest.json");
            var manifest = JsonSerializer.Deserialize<PluginManifest>(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false), Json)
                ?? throw new InvalidOperationException("插件清单无法解析");
            if (!string.Equals(manifest.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("插件包的 id 与清单不一致");
            if (string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.Assembly))
                throw new InvalidOperationException("插件清单缺少版本或程序集名");
            if (!File.Exists(Path.Combine(staging, manifest.Assembly)))
                throw new InvalidOperationException($"插件包缺少 {manifest.Assembly}");

            var idDir = Path.Combine(root, manifest.Id);
            Directory.CreateDirectory(idDir);
            var target = Path.Combine(idDir, manifest.Version);
            if (Directory.Exists(target))
            {
                try { Directory.Delete(target, recursive: true); }
                catch { /* 旧目录被占用：保留旧目录改放带序号的新目录 */ target = Path.Combine(idDir, $"{manifest.Version}-{Guid.NewGuid():N}"[..16]); }
            }
            Directory.Move(staging, target);

            // 新旧版本切换：装好新版本后尽量清掉旧版本（被加载占用的留到下次启动）
            CleanupOldVersions(manifest.Id, keepDirectory: target);
        }
        finally
        {
            TryDeleteFile(tempZip);
            if (Directory.Exists(staging)) TryDeleteDirectory(staging);
        }
    }

    /// <summary>卸载插件：删程序目录与数据目录（dll 被占用时登记到下次启动清理），并清掉它保存的凭据。</summary>
    public static void Uninstall(string id)
    {
        var dir = Path.Combine(AppPaths.PluginsDir, id);
        if (Directory.Exists(dir))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { MarkPendingRemoval(id); }
        }
        TryDeleteDirectory(Path.Combine(AppPaths.PluginDataDir, id));
        try { ThirdPartyCredentialStore.Save($"plugin:{id}", new Dictionary<string, string>()); }
        catch { /* 凭据文件写不了不影响卸载，进程内凭据已不再被引用 */ }
    }

    /// <summary>启动时清理：删掉上次残留的待删除插件、暂存目录与同类旧版本目录。</summary>
    public static void CleanupAtStartup()
    {
        try
        {
            if (!Directory.Exists(AppPaths.PluginsDir)) return;
            foreach (var pendingId in LoadPendingRemoval().ToArray())
            {
                var dir = Path.Combine(AppPaths.PluginsDir, pendingId);
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                    RemovePendingRemoval(pendingId);
                    TryDeleteDirectory(Path.Combine(AppPaths.PluginDataDir, pendingId));
                }
                catch
                {
                    // 仍然占用：留到下次启动再试
                }
            }
            foreach (var dir in Directory.EnumerateDirectories(AppPaths.PluginsDir))
            {
                // 下载 / 解压中途留下的临时目录（.dl- / .staging-）
                if (Path.GetFileName(dir).StartsWith('.')) TryDeleteDirectory(dir);
            }
        }
        catch
        {
            // 清理失败不阻塞启动
        }
        // 逐插件清掉多余版本目录
        foreach (var installed in Installed())
            CleanupOldVersions(installed.Manifest.Id, installed.Directory);
    }

    private static void CleanupOldVersions(string id, string keepDirectory)
    {
        try
        {
            var idDir = Path.Combine(AppPaths.PluginsDir, id);
            if (!Directory.Exists(idDir)) return;
            var keep = Path.GetFullPath(keepDirectory);
            foreach (var dir in Directory.EnumerateDirectories(idDir))
            {
                if (string.Equals(Path.GetFullPath(dir), keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(dir, recursive: true); }
                catch { /* 旧版本 dll 仍被占用：下次启动 CleanupAtStartup 再清 */ }
            }
        }
        catch
        {
            // 清理旧版本失败不影响新版本使用
        }
    }

    // ===== 待删除登记 =====

    private static HashSet<string> LoadPendingRemoval()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(PendingRemovalPath)) return set;
            foreach (var line in File.ReadAllLines(PendingRemovalPath))
                if (!string.IsNullOrWhiteSpace(line)) set.Add(line.Trim());
        }
        catch
        {
            // 文件读不了按没有待删除处理
        }
        return set;
    }

    private static void MarkPendingRemoval(string id)
    {
        try
        {
            var set = LoadPendingRemoval();
            if (!set.Add(id)) return;
            Directory.CreateDirectory(AppPaths.PluginsDir);
            File.WriteAllLines(PendingRemovalPath, set);
        }
        catch
        {
            // 登记失败：目录留着，下次卸载再试
        }
    }

    private static void RemovePendingRemoval(string id)
    {
        try
        {
            var set = LoadPendingRemoval();
            if (!set.Remove(id)) return;
            if (set.Count == 0) File.Delete(PendingRemovalPath);
            else File.WriteAllLines(PendingRemovalPath, set);
        }
        catch
        {
            // 登记文件清理失败无影响
        }
    }

    // ===== 版本 =====

    /// <summary>比较两个 x.y.z 版本；非法版本按 0.0.0 处理。</summary>
    public static int CompareVersions(string? a, string? b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);
        for (var i = 0; i < 3; i++)
        {
            var c = pa[i].CompareTo(pb[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>索引里的版本是否比本机已装版本新（本机没装算有新版）。</summary>
    public static bool HasUpdate(string? installedVersion, string? indexVersion) =>
        string.IsNullOrWhiteSpace(indexVersion)
        || string.IsNullOrWhiteSpace(installedVersion)
        || CompareVersions(indexVersion, installedVersion) > 0;

    private static int[] ParseVersion(string? v)
    {
        var parts = (v ?? "").Split('.');
        var result = new int[3];
        for (var i = 0; i < 3 && i < parts.Length; i++)
            int.TryParse(parts[i], out result[i]);
        return result;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 临时文件删不掉留到启动清理 */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* 被占用留到下次启动清理 */ }
    }
}