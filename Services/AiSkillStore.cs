// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>一份已安装的提示型技能：SKILL.md 的说明正文 + 同目录附带的参考资料。</summary>
public sealed class AiSkill
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Body { get; init; }
    public required string Directory { get; init; }
    public string Source { get; init; } = "";
    public bool Enabled { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public DateTime InstalledAt { get; init; }
}

/// <summary>从 GitHub 拉下来、还没写入本机的技能预览（等用户在确认卡上点「安装」）。</summary>
public sealed class AiSkillInstallPreview
{
    public bool Ok { get; private init; }
    public string Error { get; private init; } = "";
    public string Name { get; private init; } = "";
    public string Description { get; private init; } = "";
    public string Body { get; private init; } = "";
    public string SourceUrl { get; private init; } = "";
    public string FolderHint { get; private init; } = "";
    public IReadOnlyDictionary<string, byte[]> Files { get; private init; } = new Dictionary<string, byte[]>();
    public IReadOnlyList<string> Candidates { get; private init; } = [];

    public int FileCount => Files.Count;

    public static AiSkillInstallPreview Fail(string error, IReadOnlyList<string>? candidates = null) => new()
    {
        Ok = false,
        Error = error,
        Candidates = candidates ?? [],
    };

    public static AiSkillInstallPreview Success(string name, string description, string body, string sourceUrl,
        string folderHint, IReadOnlyDictionary<string, byte[]> files) => new()
    {
        Ok = true,
        Name = name,
        Description = description,
        Body = body,
        SourceUrl = sourceUrl,
        FolderHint = folderHint,
        Files = files,
    };
}

/// <summary>解析出来的 GitHub 指向：仓库、可选分支与仓库内路径。</summary>
internal sealed record GitHubSkillRef(string Owner, string Repo, string? Ref, string? Path, bool IsFile);

/// <summary>
/// 提示型技能（SKILL.md）的本机仓库：放在数据目录的 skills 子目录，元数据（启停、来源）记在 data\ai.db 的 ai_skills 表。
/// 只读取文字说明与参考文件，不执行技能里的脚本或命令。
/// </summary>
public static partial class AiSkillStore
{
    private const string SkillFileName = "SKILL.md";
    private const int MaxSkillMdBytes = 512 * 1024;
    private const int MaxSkillFileBytes = 1024 * 1024;
    private const int MaxSkillTotalBytes = 8 * 1024 * 1024;
    private const int MaxSkillFiles = 200;
    private const int MaxZipBytes = 30 * 1024 * 1024;
    private const int MaxReadFileBytes = 64 * 1024;
    private const int MaxDescriptionChars = 400;
    private const string UserAgent = "MiHomeHub/1.1.8";

    private static readonly object Gate = new();
    private static readonly HttpClient Http = CreateHttp();
    private static List<AiSkill>? _cache;
    private static string? _overrideRoot;

    /// <summary>测试用：把技能根目录指到临时目录。生产环境不设置，落在数据目录 skills 下。</summary>
    internal static string? OverrideRoot
    {
        get => _overrideRoot;
        set
        {
            lock (Gate)
            {
                _overrideRoot = value;
                _cache = null;
            }
        }
    }

    private static string RootDir => _overrideRoot ?? Path.Combine(AppPaths.DataDir, "skills");

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>全部已安装的技能（含停用的），按名称排序。</summary>
    public static IReadOnlyList<AiSkill> All()
    {
        lock (Gate)
        {
            EnsureLoadedLocked();
            return _cache!.OrderBy(s => s.Name, StringComparer.CurrentCulture).ToList();
        }
    }

    /// <summary>已启用的技能。</summary>
    public static IReadOnlyList<AiSkill> Enabled() => All().Where(s => s.Enabled).ToList();

    /// <summary>重新扫描技能目录并同步 ai_skills 表。</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _cache = null;
            EnsureLoadedLocked();
        }
    }

    /// <summary>按技能 id 或显示名称查找（先精确匹配，不猜）。</summary>
    public static bool TryFind(string? key, out AiSkill skill)
    {
        skill = null!;
        var query = (key ?? "").Trim();
        if (query.Length == 0) return false;
        lock (Gate)
        {
            EnsureLoadedLocked();
            var hit = _cache!.FirstOrDefault(s => string.Equals(s.Id, query, StringComparison.OrdinalIgnoreCase))
                      ?? _cache!.FirstOrDefault(s => string.Equals(s.Name, query, StringComparison.OrdinalIgnoreCase));
            if (hit is null) return false;
            skill = hit;
            return true;
        }
    }

    /// <summary>启停一个技能；写库失败返回 false，调用方负责把界面开关拨回去。</summary>
    public static bool SetEnabled(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            EnsureLoadedLocked();
            var skill = _cache!.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (skill is null) return false;
            try
            {
                using var conn = AiDatabase.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO ai_skills(id, enabled) VALUES($id, $enabled)
                    ON CONFLICT(id) DO UPDATE SET enabled = excluded.enabled
                    """;
                cmd.Parameters.AddWithValue("$id", skill.Id);
                cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                return false;
            }
            _cache = null;
            EnsureLoadedLocked();
            return true;
        }
    }

    /// <summary>移除一个技能（删除它的文件夹与库里的记录）。</summary>
    public static bool Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            EnsureLoadedLocked();
            var skill = _cache!.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (skill is null) return false;
            var root = Path.GetFullPath(RootDir);
            var dir = Path.GetFullPath(skill.Directory);
            if (!IsUnderDirectory(dir, root)) return false;
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
                return false;
            }
            try
            {
                using var conn = AiDatabase.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM ai_skills WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", skill.Id);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                /* 库删不掉不致命：下次扫描按缺失目录清掉记录 */
            }
            _cache = null;
            EnsureLoadedLocked();
            return true;
        }
    }

    /// <summary>读取技能目录里的附带文本文件（只允许技能目录内的相对路径）。</summary>
    public static bool TryReadSkillFile(AiSkill skill, string? relativePath, out string content, out string error)
    {
        content = "";
        error = "";
        var rel = (relativePath ?? "").Trim().Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0)
        {
            error = "缺少文件路径";
            return false;
        }
        if (string.Equals(rel, SkillFileName, StringComparison.OrdinalIgnoreCase))
        {
            error = "SKILL.md 请用 load_skill 读取";
            return false;
        }
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".."))
        {
            error = "文件路径不合法";
            return false;
        }
        var root = Path.GetFullPath(skill.Directory);
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!IsUnderDirectory(full, root))
        {
            error = "文件路径不合法";
            return false;
        }
        if (!File.Exists(full))
        {
            error = $"技能「{skill.Name}」里没有这个文件：{rel}";
            return false;
        }
        try
        {
            var info = new FileInfo(full);
            if (info.Length > MaxReadFileBytes * 4)
            {
                error = "文件太大，读不了";
                return false;
            }
            var bytes = File.ReadAllBytes(full);
            var probe = Math.Min(bytes.Length, 512);
            for (var i = 0; i < probe; i++)
            {
                if (bytes[i] != 0) continue;
                error = "这是二进制文件，没法按文本读取";
                return false;
            }
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Length > MaxReadFileBytes)
                text = text[..MaxReadFileBytes] + "\n…（已截断）";
            content = text;
            return true;
        }
        catch (Exception ex)
        {
            error = $"读取失败：{ex.Message}";
            return false;
        }
    }

    // ───────────────────────── GitHub 获取与安装 ─────────────────────────

    /// <summary>
    /// 从 GitHub 下载并解析一个技能，只读不写盘。成功返回待确认的预览；
    /// 仓库里有多个技能或链接不对时返回错误与候选技能路径。
    /// </summary>
    public static async Task<AiSkillInstallPreview> FetchFromGitHubAsync(string? url, string? pathHint, CancellationToken ct = default)
    {
        if (!TryParseGitHubUrl(url, out var target, out var parseError))
            return AiSkillInstallPreview.Fail(parseError);

        var hint = (pathHint ?? "").Trim().Replace('\\', '/').Trim('/');
        if (hint.Length == 0 && target.Path is { Length: > 0 } targetPath) hint = targetPath;

        if (target.IsFile)
        {
            var filePath = (target.Path ?? "").Trim('/');
            var slash = filePath.LastIndexOf('/');
            var fileName = slash >= 0 ? filePath[(slash + 1)..] : filePath;
            if (!string.Equals(fileName, SkillFileName, StringComparison.OrdinalIgnoreCase))
                return AiSkillInstallPreview.Fail("链接指向的不是 SKILL.md，请换成仓库或技能目录的链接");
            hint = slash >= 0 ? filePath[..slash] : "";
        }

        string? branch = string.IsNullOrWhiteSpace(target.Ref)
            ? await ResolveDefaultBranchAsync(target.Owner, target.Repo, ct).ConfigureAwait(false)
            : target.Ref;

        try
        {
            // 优先走 GitHub 树接口只挑目标技能目录里的文件，别把整个仓库压缩包拖下来（国内 codeload 往往很慢）
            var treePreview = await TryFetchViaTreeAsync(target, hint, branch, ct).ConfigureAwait(false);
            if (treePreview is not null) return treePreview;

            // 兜底：树接口不可用（限流 / 截断 / 老 API）时下载仓库 zipball 自己拆
            var lastError = "";
            var refs = string.IsNullOrWhiteSpace(branch) ? new[] { "main", "master" } : new[] { branch };
            byte[]? zip = null;
            foreach (var candidateRef in refs)
            {
                var (bytes, error, notFound) = await TryDownloadZipAsync(target.Owner, target.Repo, candidateRef, ct).ConfigureAwait(false);
                if (bytes is not null)
                {
                    zip = bytes;
                    branch = candidateRef;
                    break;
                }
                lastError = error;
                if (!notFound) break;
                if (!string.IsNullOrWhiteSpace(target.Ref) || refs.Length == 1) break;
            }
            if (zip is null)
                return AiSkillInstallPreview.Fail(lastError.Length > 0 ? lastError : "下载 GitHub 仓库失败");

            return ExtractSkillFromZip(zip, target, hint, branch ?? "main");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AiSkillInstallPreview.Fail($"下载技能失败：{ex.Message}");
        }
    }

    /// <summary>把预览里的技能文件写入本机技能目录并登记；同名技能视为更新，保留原 id。</summary>
    public static AiSkill? Install(AiSkillInstallPreview preview, out string error)
    {
        error = "";
        if (preview is null || !preview.Ok)
        {
            error = preview?.Error ?? "没有可安装的技能";
            return null;
        }
        if (!preview.Files.Keys.Any(k => string.Equals(k, SkillFileName, StringComparison.OrdinalIgnoreCase)))
        {
            error = "技能压缩包里缺少 SKILL.md";
            return null;
        }

        lock (Gate)
        {
            EnsureLoadedLocked();
            var existing = _cache!;
            var wantName = preview.Name.Trim();
            if (wantName.Length == 0) wantName = preview.FolderHint.Trim();
            if (wantName.Length == 0) wantName = "skill";

            var same = existing.FirstOrDefault(s => string.Equals(s.Name, wantName, StringComparison.OrdinalIgnoreCase));
            string id;
            if (same is not null)
            {
                id = same.Id;
            }
            else
            {
                id = MakeSlug(wantName);
                if (id.Length == 0) id = MakeSlug(preview.FolderHint);
                if (id.Length == 0) id = "skill-" + ShortHash(preview.SourceUrl + "|" + wantName);
                var baseId = id;
                for (var n = 2; existing.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)); n++)
                    id = $"{baseId}-{n}";
            }

            var root = Path.GetFullPath(RootDir);
            var finalDir = Path.GetFullPath(Path.Combine(root, id));
            var tempDir = Path.GetFullPath(Path.Combine(root, ".tmp-" + Guid.NewGuid().ToString("N")));
            try
            {
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(tempDir);
                foreach (var (rel, bytes) in preview.Files)
                {
                    if (!IsSafeRelativePath(rel)) continue;
                    var dest = Path.GetFullPath(Path.Combine(tempDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!IsUnderDirectory(dest, tempDir)) continue;
                    var parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.WriteAllBytes(dest, bytes);
                }
                if (Directory.Exists(finalDir)) Directory.Delete(finalDir, recursive: true);
                Directory.Move(tempDir, finalDir);
            }
            catch (Exception ex)
            {
                error = $"写入技能目录失败：{ex.Message}";
                TryDeleteDirectory(tempDir);
                return null;
            }

            var now = DateTime.Now;
            if (!TryUpsertRow(id, wantName, preview.Description, preview.SourceUrl, true, now))
            {
                /* 库写失败不致命：技能已在盘上，下次加载按默认启用处理 */
            }
            _cache = null;
            EnsureLoadedLocked();
            var installed = _cache!.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (installed is null)
            {
                error = "技能文件已写入，但重新读取失败";
                return null;
            }
            return installed;
        }
    }

    internal static AiSkillInstallPreview ExtractSkillFromZip(byte[] zipBytes, GitHubSkillRef target, string hint, string branch)
    {
        List<(string Relative, ZipArchiveEntry Entry)> files = new();
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项
                var full = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (full.Length == 0 || full.EndsWith('/')) continue;
                files.Add((full, entry));
            }
            if (files.Count == 0) return AiSkillInstallPreview.Fail("仓库压缩包是空的");

            // GitHub 的 zipball 所有文件都套在一层 "{repo}-{ref}/" 目录下，先剥掉它
            var first = files[0].Relative;
            var slash = first.IndexOf('/');
            var commonRoot = slash > 0 ? first[..(slash + 1)] : "";
            if (commonRoot.Length > 0 && !files.All(f => f.Relative.StartsWith(commonRoot, StringComparison.Ordinal)))
                commonRoot = "";
            if (commonRoot.Length > 0)
                files = files.Select(f => (Relative: f.Relative[commonRoot.Length..], Entry: f.Entry)).Where(f => f.Relative.Length > 0).ToList();

            var candidates = files
                .Where(f => IsRootSkillFile(f.Relative))
                .Select(f => DirOf(f.Relative))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var (selected, pickFailure) = PickSkillDirectory(candidates, target, hint);
            if (pickFailure is not null) return pickFailure;
            selected ??= "";

            var prefix = selected.Length == 0 ? "" : selected + "/";
            var skillEntry = files.FirstOrDefault(f =>
                string.Equals(f.Relative, prefix + SkillFileName, StringComparison.OrdinalIgnoreCase));
            if (skillEntry.Entry is null)
                return AiSkillInstallPreview.Fail("这个目录里没有可读取的 SKILL.md");
            if (skillEntry.Entry.Length > MaxSkillMdBytes)
                return AiSkillInstallPreview.Fail("SKILL.md 太大（超过 512KB），装不了");

            string skillMdText;
            byte[] skillMdBytes;
            using (var s = skillEntry.Entry.Open())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                skillMdBytes = ms.ToArray();
                skillMdText = DecodeText(skillMdBytes);
            }

            var extracted = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            var seenCount = 0;
            foreach (var (rel, entry) in files)
            {
                if (prefix.Length > 0 && !rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var local = rel[prefix.Length..];
                if (local.Length == 0 || !IsSafeRelativePath(local)) continue;
                if (local.Equals(SkillFileName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (entry.Length > MaxSkillFileBytes) continue;
                    if (seenCount >= MaxSkillFiles) break;
                    if (totalBytes + entry.Length > MaxSkillTotalBytes) continue;
                    using var es = entry.Open();
                    using var ms = new MemoryStream();
                    es.CopyTo(ms);
                    var bytes = ms.ToArray();
                    if (bytes.Length > MaxSkillFileBytes) continue;
                    if (totalBytes + bytes.Length > MaxSkillTotalBytes) continue;
                    extracted[local] = bytes;
                    totalBytes += bytes.Length;
                    seenCount++;
                }
                catch
                {
                    /* 单个坏文件跳过，不影响整份技能安装 */
                }
            }

            return BuildPreview(target, branch, selected, skillMdText, skillMdBytes, extracted);
        }
        catch (InvalidDataException)
        {
            return AiSkillInstallPreview.Fail("下载到的不是有效的压缩包，可能仓库太大或网络被拦了");
        }
    }

    private sealed record TreeBlob(string Path, long Size);

    private static (string? Selected, AiSkillInstallPreview? Failure) PickSkillDirectory(
        IReadOnlyList<string> candidates, GitHubSkillRef target, string hint)
    {
        if (candidates.Count == 0)
            return (null, AiSkillInstallPreview.Fail("这个仓库里没有找到 SKILL.md，不是提示型技能仓库"));
        if (target.IsFile)
        {
            var hit = candidates.FirstOrDefault(d => string.Equals(d, hint, StringComparison.OrdinalIgnoreCase));
            return hit is null
                ? (null, AiSkillInstallPreview.Fail("链接指向的 SKILL.md 不在这个仓库里", candidates.Take(30).ToList()))
                : (hit, null);
        }
        if (hint.Length > 0)
        {
            var matches = candidates.Where(d => HintMatchesDir(d, hint)).ToList();
            if (matches.Count == 1) return (matches[0], null);
            if (matches.Count == 0)
                return (null, AiSkillInstallPreview.Fail($"仓库里没找到匹配「{hint}」的技能", candidates.Take(30).ToList()));
            return (null, AiSkillInstallPreview.Fail($"「{hint}」对应到 {matches.Count} 个技能，请再指定具体路径", matches.Take(30).ToList()));
        }
        if (candidates.Contains("", StringComparer.Ordinal)) return ("", null);
        if (candidates.Count == 1) return (candidates[0], null);
        return (null, AiSkillInstallPreview.Fail($"仓库里有 {candidates.Count} 个技能，需要先选定一个", candidates.Take(30).ToList()));
    }

    private static AiSkillInstallPreview BuildPreview(GitHubSkillRef target, string branch, string selected,
        string skillMdText, byte[] skillMdBytes, IReadOnlyDictionary<string, byte[]> extraFiles)
    {
        TryParseSkillDocument(skillMdText, out var name, out var description, out var body);
        var folderHint = selected.Length == 0 ? target.Repo : selected.Split('/').Last();
        if (name.Length == 0) name = folderHint;
        if (description.Length == 0) description = DeriveDescription(body, name);

        var extracted = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [SkillFileName] = skillMdBytes,
        };
        foreach (var (rel, bytes) in extraFiles) extracted[rel] = bytes;

        var repoUrl = $"https://github.com/{target.Owner}/{target.Repo}";
        var sourceUrl = selected.Length == 0 ? repoUrl : $"{repoUrl}/tree/{branch}/{selected}";
        return AiSkillInstallPreview.Success(name, description, body, sourceUrl, folderHint, extracted);
    }

    /// <summary>树接口流程：先只列文件清单挑出技能目录，再逐个下载目录里的文件。返回 null 表示走不通、让调用方退回 zipball。</summary>
    private static async Task<AiSkillInstallPreview?> TryFetchViaTreeAsync(
        GitHubSkillRef target, string hint, string? knownBranch, CancellationToken ct)
    {
        var branches = string.IsNullOrWhiteSpace(knownBranch) ? new[] { "main", "master" } : new[] { knownBranch };
        foreach (var branch in branches)
        {
            var (blobs, truncated) = await FetchTreeAsync(target.Owner, target.Repo, branch, ct).ConfigureAwait(false);
            if (blobs is null) continue;
            if (truncated) return null;

            var candidates = blobs
                .Where(b => string.Equals(LastSegment(b.Path), SkillFileName, StringComparison.OrdinalIgnoreCase))
                .Select(b => DirOf(b.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var (selected, pickFailure) = PickSkillDirectory(candidates, target, hint);
            if (pickFailure is not null) return pickFailure;
            selected ??= "";

            var prefix = selected.Length == 0 ? "" : selected + "/";
            var skillMdBlob = blobs.FirstOrDefault(b =>
                string.Equals(b.Path, prefix + SkillFileName, StringComparison.OrdinalIgnoreCase));
            if (skillMdBlob is null) return AiSkillInstallPreview.Fail("这个目录里没有可读取的 SKILL.md");
            if (skillMdBlob.Size > MaxSkillMdBytes) return AiSkillInstallPreview.Fail("SKILL.md 太大（超过 512KB），装不了");

            var (skillBytes, mdError) = await DownloadRawFileAsync(
                target.Owner, target.Repo, branch, skillMdBlob.Path, MaxSkillMdBytes, ct).ConfigureAwait(false);
            if (skillBytes is null) return AiSkillInstallPreview.Fail($"下载 SKILL.md 失败：{mdError}");
            var skillMdText = DecodeText(skillBytes);

            var others = blobs
                .Where(b => b.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && b.Path.Length > prefix.Length)
                .Where(b => !string.Equals(b.Path, skillMdBlob.Path, StringComparison.OrdinalIgnoreCase))
                .Select(b => new TreeBlob(b.Path[prefix.Length..], b.Size))
                .Where(b => IsSafeRelativePath(b.Path) && b.Size <= MaxSkillFileBytes)
                .OrderBy(b => b.Size)
                .Take(MaxSkillFiles - 1)
                .ToList();

            var extracted = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = skillBytes.Length;
            var sync = new object();
            using var gate = new SemaphoreSlim(6);
            var downloads = others.Select(async blob =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    lock (sync)
                    {
                        if (totalBytes + blob.Size > MaxSkillTotalBytes) return;
                    }
                    var (bytes, _) = await DownloadRawFileAsync(
                        target.Owner, target.Repo, branch, prefix + blob.Path, MaxSkillFileBytes, ct).ConfigureAwait(false);
                    if (bytes is null) return;
                    lock (sync)
                    {
                        if (totalBytes + bytes.Length > MaxSkillTotalBytes) return;
                        extracted[blob.Path] = bytes;
                        totalBytes += bytes.Length;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    /* 单个文件下载失败跳过，不影响整份技能安装 */
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            await Task.WhenAll(downloads).ConfigureAwait(false);

            return BuildPreview(target, branch, selected, skillMdText, skillBytes, extracted);
        }
        return null;
    }

    private static async Task<(IReadOnlyList<TreeBlob>? Blobs, bool Truncated)> FetchTreeAsync(
        string owner, string repo, string refName, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/git/trees/{Uri.EscapeDataString(refName)}?recursive=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return (null, false);
            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
            if (!root.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array) return (null, false);
            var blobs = new List<TreeBlob>();
            foreach (var item in tree.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "blob") continue;
                if (!item.TryGetProperty("path", out var p) || p.GetString() is not { Length: > 0 } path) continue;
                var size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                blobs.Add(new TreeBlob(path, size));
            }
            return (blobs, truncated);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, false);
        }
        catch
        {
            return (null, false);
        }
    }

    internal static async Task<(byte[]? Bytes, string Error)> DownloadRawFileAsync(
        string owner, string repo, string refName, string path, int maxBytes, CancellationToken ct)
    {
        var refPath = string.Join("/", refName.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var pathPart = string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var ownerRepo = $"{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";

        // 国内网络直连 raw.githubusercontent.com 经常超时，先走 jsDelivr 镜像，再退 GitHub API 和 raw 原站
        var (mirrorBytes, _) = await DownloadBinaryAsync(
            $"https://cdn.jsdelivr.net/gh/{ownerRepo}@{refPath}/{pathPart}", maxBytes, null, ct).ConfigureAwait(false);
        if (mirrorBytes is not null) return (mirrorBytes, "");

        var apiUrl = $"https://api.github.com/repos/{ownerRepo}/contents/{pathPart}?ref={Uri.EscapeDataString(refName)}";
        var (apiBytes, _, apiMissing) = await DownloadGitHubApiContentAsync(apiUrl, maxBytes, ct).ConfigureAwait(false);
        if (apiBytes is not null) return (apiBytes, "");
        if (apiMissing) return (null, "文件不存在");

        var (rawBytes, rawError) = await DownloadBinaryAsync(
            $"https://raw.githubusercontent.com/{ownerRepo}/{refPath}/{pathPart}", maxBytes, "application/octet-stream", ct).ConfigureAwait(false);
        if (rawBytes is not null) return (rawBytes, "");
        return (null, rawError);
    }

    private static async Task<(byte[]? Bytes, string Error)> DownloadBinaryAsync(
        string url, int maxBytes, string? accept, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            if (accept is not null) req.Headers.Accept.ParseAdd(accept);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound) return (null, "文件不存在");
            if (!res.IsSuccessStatusCode) return (null, $"HTTP {(int)res.StatusCode}");
            if (res.Content.Headers.ContentLength is { } length && length > maxBytes) return (null, "文件太大");
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                if (ms.Length + read > maxBytes) return (null, "文件太大");
                ms.Write(buffer, 0, read);
            }
            return (ms.ToArray(), "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (null, "下载超时");
        }
        catch (HttpRequestException ex)
        {
            return (null, ex.Message);
        }
        catch
        {
            return (null, "下载失败");
        }
    }

    private static async Task<(byte[]? Bytes, string Error, bool Missing)> DownloadGitHubApiContentAsync(
        string apiUrl, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound) return (null, "文件不存在", true);
            if (!res.IsSuccessStatusCode) return (null, $"HTTP {(int)res.StatusCode}", false);
            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "返回格式不对", false);
            if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                return (null, "返回内容为空", false);
            var encoding = root.TryGetProperty("encoding", out var enc) ? enc.GetString() : null;
            if (!string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase)) return (null, "返回编码不支持", false);
            var raw = content.GetString() ?? "";
            var cleaned = raw.Replace("\n", "").Replace("\r", "");
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(cleaned);
            }
            catch
            {
                return (null, "内容解码失败", false);
            }
            if (bytes.Length > maxBytes) return (null, "文件太大", false);
            return (bytes, "", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, "下载失败", false);
        }
    }

    private static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static bool IsRootSkillFile(string relative)
    {
        var slash = relative.LastIndexOf('/');
        var file = slash >= 0 ? relative[(slash + 1)..] : relative;
        return string.Equals(file, SkillFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static string DirOf(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash > 0 ? relative[..slash] : "";
    }

    private static bool HintMatchesDir(string dir, string hint)
    {
        if (string.Equals(dir, hint, StringComparison.OrdinalIgnoreCase)) return true;
        if (dir.Length > 0 && dir.EndsWith("/" + hint, StringComparison.OrdinalIgnoreCase)) return true;
        if (dir.Length == 0) return false;
        var leaf = dir[(dir.LastIndexOf('/') + 1)..];
        return string.Equals(leaf, hint, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<string?> ResolveDefaultBranchAsync(string owner, string repo, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("default_branch", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            /* GitHub API 不可用或限流时退回 main / master 探测 */
            return null;
        }
    }

    private static async Task<(byte[]? Zip, string Error, bool NotFound)> TryDownloadZipAsync(
        string owner, string repo, string refName, CancellationToken ct)
    {
        var refPath = string.Join("/", refName.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var url = $"https://codeload.github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/zip/{refPath}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound)
                return (null, "仓库或分支不存在（也可能是私有仓库）", true);
            if (!res.IsSuccessStatusCode)
                return (null, $"下载失败：HTTP {(int)res.StatusCode}", false);
            if (res.Content.Headers.ContentLength is > MaxZipBytes)
                return (null, "仓库压缩包超过 30MB，下载不了", false);
            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (ms.Length + read > MaxZipBytes)
                    return (null, "仓库压缩包超过 30MB，下载不了", false);
                ms.Write(buffer, 0, read);
            }
            return (ms.ToArray(), "", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (null, "下载超时，检查网络后再试", false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"连不上 GitHub：{ex.Message}", false);
        }
    }

    // ───────────────────────── 解析：链接 / SKILL.md ─────────────────────────

    internal static bool TryParseGitHubUrl(string? input, out GitHubSkillRef target, out string error)
    {
        target = null!;
        error = "";
        var raw = (input ?? "").Trim().Trim('"', '\'', '<', '>');
        if (raw.Length == 0)
        {
            error = "缺少 GitHub 链接";
            return false;
        }

        if (raw.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("www.github.com/", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw;

        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var host = uri.Host.ToLowerInvariant();
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.UnescapeDataString)
                .ToArray();
            if (host is "github.com" or "www.github.com")
                return TryParseGitHubSegments(segments, out target, out error);
            if (host == "raw.githubusercontent.com")
            {
                if (segments.Length < 4)
                {
                    error = "raw 链接不完整";
                    return false;
                }
                var owner = segments[0];
                var repo = TrimGit(segments[1]);
                var refName = segments[2];
                var path = string.Join("/", segments.Skip(3)).Trim('/');
                if (!ValidOwnerRepo(owner, repo) || !IsSafeRelativePath(path))
                {
                    error = "链接里的仓库或路径不合法";
                    return false;
                }
                target = new GitHubSkillRef(owner, repo, refName, path, true);
                return true;
            }
            error = "只支持 GitHub 链接（github.com 或 raw.githubusercontent.com）";
            return false;
        }

        // 不是完整 URL：允许 owner/repo、owner/repo/tree/main/skills/xxx 这类简写
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .ToArray();
        if (parts.Length >= 4 && parts[2].ToLowerInvariant() is "tree" or "blob")
            return TryParseGitHubSegments(parts, out target, out error);
        if (parts.Length >= 2)
        {
            var owner = parts[0];
            var repo = TrimGit(parts[1]);
            var path = parts.Length > 2 ? string.Join("/", parts.Skip(2)).Trim('/') : null;
            if (!ValidOwnerRepo(owner, repo) || (path is not null && !IsSafeRelativePath(path)))
            {
                error = "GitHub 仓库或路径不合法";
                return false;
            }
            target = new GitHubSkillRef(owner, repo, null, string.IsNullOrWhiteSpace(path) ? null : path, false);
            return true;
        }
        error = "没认出 GitHub 地址，请给仓库链接（如 https://github.com/owner/repo）或 owner/repo";
        return false;
    }

    private static bool TryParseGitHubSegments(string[] segments, out GitHubSkillRef target, out string error)
    {
        target = null!;
        error = "";
        if (segments.Length < 2)
        {
            error = "GitHub 链接里缺少仓库名";
            return false;
        }
        var owner = segments[0];
        var repo = TrimGit(segments[1]);
        if (!ValidOwnerRepo(owner, repo))
        {
            error = "GitHub 仓库名不合法";
            return false;
        }
        if (segments.Length == 2)
        {
            target = new GitHubSkillRef(owner, repo, null, null, false);
            return true;
        }
        var kind = segments[2].ToLowerInvariant();
        if (kind is not ("tree" or "blob") || segments.Length < 4)
        {
            error = "没认出 GitHub 链接，请给仓库、技能目录或 SKILL.md 的链接";
            return false;
        }
        var refName = segments[3];
        var path = segments.Length > 4 ? string.Join("/", segments.Skip(4)).Trim('/') : null;
        if (string.IsNullOrWhiteSpace(refName) || (path is not null && !IsSafeRelativePath(path)))
        {
            error = "GitHub 链接里的分支或路径不合法";
            return false;
        }
        target = new GitHubSkillRef(owner, repo, refName, string.IsNullOrWhiteSpace(path) ? null : path, kind == "blob");
        return true;
    }

    private static string TrimGit(string repo)
        => repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;

    private static bool ValidOwnerRepo(string owner, string repo)
    {
        static bool Valid(string s) => s.Length > 0 && s is not ("." or "..") && Regex.IsMatch(s, "^[A-Za-z0-9._-]+$");
        return Valid(owner) && Valid(repo);
    }

    internal static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Replace('\\', '/').Trim();
        if (p.StartsWith('/') || p.Contains('\0')) return false;
        foreach (var seg in p.Split('/'))
            if (seg is "" or "." or "..") return false;
        return true;
    }

    /// <summary>解析 SKILL.md：frontmatter 里的 name / description，正文其余部分作为技能说明。</summary>
    internal static bool TryParseSkillDocument(string? raw, out string name, out string description, out string body)
    {
        name = "";
        description = "";
        body = "";
        var text = (raw ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];

        var lines = text.Split('\n').ToList();
        var contentStart = 0;
        if (lines.Count > 0 && lines[0].Trim() == "---")
        {
            var end = -1;
            for (var i = 1; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    end = i;
                    break;
                }
            }
            if (end > 0)
            {
                ParseFrontmatter(lines.GetRange(1, end - 1), ref name, ref description);
                contentStart = end + 1;
            }
        }

        body = string.Join("\n", lines.Skip(contentStart)).Trim('\n').Trim();
        name = NormalizeInline(name, 64);
        description = NormalizeInline(description, MaxDescriptionChars);
        if (description.Length == 0) description = DeriveDescription(body, name);
        return true;
    }

    private static void ParseFrontmatter(List<string> lines, ref string name, ref string description)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            if (key is not ("name" or "description")) continue;
            var value = line[(colon + 1)..].Trim();
            if (value is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                var block = new List<string>();
                var j = i + 1;
                for (; j < lines.Count; j++)
                {
                    var next = lines[j];
                    if (next.Length > 0 && !char.IsWhiteSpace(next[0])) break;
                    block.Add(next);
                }
                var nonEmpty = block.Where(b => b.Trim().Length > 0).ToList();
                var minIndent = nonEmpty.Count == 0 ? 0 : nonEmpty.Min(b => b.Length - b.TrimStart().Length);
                var cleaned = block.Select(b => b.Length >= minIndent ? b[minIndent..] : b).ToList();
                value = value.StartsWith('>')
                    ? string.Join(" ", cleaned.Select(c => c.Trim()).Where(c => c.Length > 0))
                    : string.Join("\n", cleaned).Trim();
                i = j - 1;
            }
            else
            {
                value = Unquote(value);
            }
            if (key == "name") name = value;
            else description = value;
        }
    }

    private static string Unquote(string value)
    {
        var v = value.Trim();
        if (v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')))
        {
            var inner = v[1..^1];
            return v[0] == '"'
                ? inner.Replace("\\\"", "\"").Replace("\\\\", "\\").Replace("\\n", " ")
                : inner.Replace("''", "'");
        }
        return v;
    }

    private static string NormalizeInline(string? text, int max)
    {
        var t = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
        return t.Length > max ? t[..max].TrimEnd() + "…" : t;
    }

    private static string DeriveDescription(string body, string name)
    {
        foreach (var line in (body ?? "").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("```", StringComparison.Ordinal)
                || trimmed.StartsWith("<!--", StringComparison.Ordinal)) continue;
            trimmed = Regex.Replace(trimmed, @"\[([^\]]+)\]\([^)]+\)", "$1");
            trimmed = trimmed.TrimStart('-', '*', '>', ' ').Trim();
            if (trimmed.Length == 0) continue;
            return trimmed.Length > 160 ? trimmed[..160] + "…" : trimmed;
        }
        return name;
    }

    // ───────────────────────── 本机扫描与库同步 ─────────────────────────

    private sealed record SkillRow(string Source, bool Enabled, DateTime InstalledAt);

    private static void EnsureLoadedLocked()
    {
        if (_cache is not null) return;
        _cache = LoadFromDiskLocked();
    }

    private static List<AiSkill> LoadFromDiskLocked()
    {
        var list = new List<AiSkill>();
        var root = RootDir;
        if (!Directory.Exists(root)) return list;

        var rows = ReadRows();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var folder = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(folder) || folder.StartsWith('.')) continue;
                var skillPath = Path.Combine(dir, SkillFileName);
                if (!File.Exists(skillPath)) continue;

                string text;
                try
                {
                    var info = new FileInfo(skillPath);
                    if (info.Length > MaxSkillMdBytes) continue;
                    text = DecodeText(File.ReadAllBytes(skillPath));
                }
                catch
                {
                    continue;
                }
                TryParseSkillDocument(text, out var name, out var description, out var body);
                if (name.Length == 0) name = folder;
                if (description.Length == 0) description = DeriveDescription(body, name);

                SkillRow? row = null;
                rows?.TryGetValue(folder, out row);
                var enabled = row?.Enabled ?? true;
                var source = row?.Source ?? "";
                var installedAt = row?.InstalledAt ?? DateTime.Now;
                if (row is null) TryUpsertRow(folder, name, description, source, enabled, installedAt);

                seen.Add(folder);
                list.Add(new AiSkill
                {
                    Id = folder,
                    Name = name,
                    Description = description,
                    Body = body,
                    Directory = dir,
                    Source = source,
                    Enabled = enabled,
                    Files = EnumerateSkillFiles(dir),
                    InstalledAt = installedAt,
                });
            }
        }
        catch
        {
            /* 技能目录读不了时按已加载的部分返回，不阻断对话 */
        }

        if (rows is { Count: > 0 })
        {
            foreach (var orphan in rows.Keys.Where(id => !seen.Contains(id)).ToList())
                TryDeleteRow(orphan);
        }
        return list;
    }

    private static Dictionary<string, SkillRow>? ReadRows()
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, source, enabled, installed_at FROM ai_skills";
            using var reader = cmd.ExecuteReader();
            var dict = new Dictionary<string, SkillRow>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var source = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var enabled = reader.GetInt64(2) != 0;
                var ticks = reader.GetInt64(3);
                var at = ticks > 0 ? DateTimeOffset.FromUnixTimeSeconds(ticks).LocalDateTime : DateTime.Now;
                dict[reader.GetString(0)] = new SkillRow(source, enabled, at);
            }
            return dict;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryUpsertRow(string id, string name, string description, string source, bool enabled, DateTime at)
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ai_skills(id, name, description, source, enabled, installed_at)
                VALUES($id, $name, $description, $source, $enabled, $at)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    description = excluded.description,
                    source = CASE WHEN excluded.source <> '' THEN excluded.source ELSE ai_skills.source END,
                    enabled = excluded.enabled,
                    installed_at = CASE WHEN $at > 0 THEN excluded.installed_at ELSE ai_skills.installed_at END
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$description", description);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$at", new DateTimeOffset(at).ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteRow(string id)
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM ai_skills WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            /* 清理孤立记录失败不影响使用 */
        }
    }

    private static IReadOnlyList<string> EnumerateSkillFiles(string dir)
    {
        try
        {
            var root = Path.GetFullPath(dir);
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                .Where(rel => !string.Equals(rel, SkillFileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(rel => rel, StringComparer.Ordinal)
                .Take(MaxSkillFiles)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string DecodeText(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static string MakeSlug(string? text)
    {
        var s = (text ?? "").Trim().ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch < 128 && char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is '-' or '_' or ' ' or '.') sb.Append('-');
        }
        var slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length > 40 ? slug[..40].Trim('-') : slug;
    }

    private static string ShortHash(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    private static bool IsUnderDirectory(string full, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, comparison) && full.Length > prefix.Length;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            /* 临时目录清不掉不影响使用 */
        }
    }
}