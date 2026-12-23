// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>读取链接的结果：Ok=false 时 Error 是能直接给用户看的原因；Ok=true 时 Json 是给模型的正文。</summary>
public sealed record WebLinkReadResult(bool Ok, string Error, string Json)
{
    public static WebLinkReadResult Fail(string error) => new(false, error, "");
    public static WebLinkReadResult Success(string json) => new(true, "", json);
}

/// <summary>
/// 通用「读链接」：普通网页返回标题、简介与正文纯文本；GitHub 仓库返回简介、语言、Star、顶层文件与 README，
/// 目录链接列出文件，文件链接返回正文。只读，带超时与大小上限，只允许公网 http / https 地址。
/// </summary>
public static partial class WebLinkReader
{
    private const int MaxHtmlBytes = 1024 * 1024;
    private const int MaxFileBytes = 512 * 1024;
    private const int MaxTextChars = 6000;
    private const int MaxReadmeChars = 6000;
    private const int MaxListEntries = 60;
    private const string ShortUserAgent = "MiHomeHub/1.1.8";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) MiHomeHub/1.1.8";

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HttpClient Http = CreateHttp();

    private static readonly Regex ScriptStyleRegex = new(
        @"<(script|style|noscript|svg|template)\b[^>]*>[\s\S]*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CommentRegex = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    private static readonly Regex HeadRegex = new(@"<head\b[^>]*>[\s\S]*?</head\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ChromeRegex = new(
        @"<(nav|header|footer|aside|form|iframe)\b[^>]*>[\s\S]*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ArticleRegex = new(
        @"<article\b[^>]*>([\s\S]*?)</article\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MainRegex = new(
        @"<main\b[^>]*>([\s\S]*?)</main\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TitleRegex = new(
        @"<title\b[^>]*>([\s\S]*?)</title\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MetaRegex = new(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BlockBreakRegex = new(
        @"</?(p|div|br|hr|li|ul|ol|tr|td|th|h[1-6]|section|article|header|footer|main|aside|table|blockquote|pre|dd|dt)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"[ \t\f\v\u00A0]{2,}", RegexOptions.Compiled);
    private static readonly Regex CharsetMetaRegex = new(
        @"charset\s*=\s*[""']?([A-Za-z0-9_\-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            MaxAutomaticRedirections = 5,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "text/html,application/xhtml+xml,application/json;q=0.9,text/plain;q=0.8,*/*;q=0.5");
        return client;
    }

    /// <summary>读一个链接：GitHub 走仓库 / 目录 / 文件解析，其余当普通网页读取。</summary>
    public static async Task<WebLinkReadResult> ReadAsync(string? input, CancellationToken ct = default)
    {
        var raw = NormalizeInput(input, out var inputError);
        if (raw.Length == 0) return WebLinkReadResult.Fail(inputError);

        if (AiSkillStore.TryParseGitHubUrl(raw, out var git, out _))
            return await ReadGitHubAsync(git, ct).ConfigureAwait(false);

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return WebLinkReadResult.Fail("只支持 http / https 链接");
        if (!IsPublicHost(uri.Host))
            return WebLinkReadResult.Fail("只支持读取公网链接，本机或内网地址不行");

        return await ReadWebPageAsync(uri, ct).ConfigureAwait(false);
    }

    /// <summary>把用户直接贴出来的写法补齐协议：github.com/... 或 example.com/... 自动补 https；owner/repo 原样交给 GitHub 解析。</summary>
    internal static string NormalizeInput(string? input, out string error)
    {
        error = "";
        var raw = (input ?? "").Trim().Trim('"', '\'', '<', '>', '“', '”', '‘', '’');
        if (raw.Length == 0)
        {
            error = "缺少 url";
            return "";
        }

        if (raw.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("www.github.com/", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
            return "https://" + raw;

        if (!raw.Contains("://", StringComparison.Ordinal) && !raw.Contains(' '))
        {
            var firstSlash = raw.IndexOf('/');
            var head = firstSlash >= 0 ? raw[..firstSlash] : raw;
            if (head.Contains('.'))
                return "https://" + raw;
        }
        return raw;
    }

    /// <summary>只放行公网主机：本机、内网、链路本地地址一律拒绝，避免被页面里的文字诱导去读本地服务。</summary>
    internal static bool IsPublicHost(string host)
    {
        var h = (host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
        if (h.Length == 0) return false;
        if (h == "localhost" || h.EndsWith(".localhost", StringComparison.Ordinal) || h.EndsWith(".local", StringComparison.Ordinal))
            return false;
        if (!IPAddress.TryParse(h, out var ip)) return true;

        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return false;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] is 0 or 10 or 127) return false;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] >= 224) return false;
            return true;
        }

        var v6 = ip.GetAddressBytes();
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
        if (v6.Length == 16 && v6[0] == 0xfe && (v6[1] & 0xc0) == 0x80) return false;
        if (v6.Length == 16 && v6[0] == 0xfc) return false;
        if (v6.Length == 16 && v6[0] == 0xfd) return false;
        return true;
    }

    // ───────────────────────── GitHub ─────────────────────────

    private static async Task<WebLinkReadResult> ReadGitHubAsync(GitHubSkillRef target, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(target.Path) && target.IsFile)
                return await ReadGitHubFileAsync(target, ct).ConfigureAwait(false);

            JsonObject? repoInfo = null;
            if (string.IsNullOrWhiteSpace(target.Ref) && string.IsNullOrWhiteSpace(target.Path))
                repoInfo = await FetchRepoInfoAsync(target.Owner, target.Repo, ct).ConfigureAwait(false);

            var branch = target.Ref;
            if (string.IsNullOrWhiteSpace(branch))
                branch = repoInfo?["default_branch"]?.ToString();
            if (string.IsNullOrWhiteSpace(branch))
                branch = await AiSkillStore.ResolveDefaultBranchAsync(target.Owner, target.Repo, ct).ConfigureAwait(false);
            branch ??= "main";

            return string.IsNullOrWhiteSpace(target.Path)
                ? await ReadGitHubRepoAsync(target, branch, repoInfo, ct).ConfigureAwait(false)
                : await ReadGitHubDirAsync(target, branch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return WebLinkReadResult.Fail("读取超时，检查网络后再试");
        }
        catch (HttpRequestException ex)
        {
            return WebLinkReadResult.Fail($"连不上链接：{ex.Message}");
        }
    }

    private static async Task<JsonObject?> FetchRepoInfoAsync(string owner, string repo, CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";
        if (await GetGitHubJsonAsync(url, ct).ConfigureAwait(false) is not JsonObject obj) return null;

        var info = new JsonObject
        {
            ["repo"] = $"{owner}/{repo}",
            ["url"] = $"https://github.com/{owner}/{repo}",
        };
        CopyString(obj, "description", info);
        CopyString(obj, "language", info);
        CopyString(obj, "homepage", info);
        CopyString(obj, "default_branch", info);
        CopyString(obj, "pushed_at", info);
        if (obj["stargazers_count"] is JsonValue stars && stars.TryGetValue<int>(out var starCount)) info["stars"] = starCount;
        if (obj["forks_count"] is JsonValue forks && forks.TryGetValue<int>(out var forkCount)) info["forks"] = forkCount;
        if (obj["archived"] is JsonValue archived && archived.TryGetValue<bool>(out var isArchived)) info["archived"] = isArchived;
        if (obj["topics"] is JsonArray topics)
        {
            var list = new JsonArray();
            foreach (var topic in topics.Take(10))
            {
                var text = topic?.ToString() ?? "";
                if (text.Length > 0) list.Add(text);
            }
            info["topics"] = list;
        }
        return info;
    }

    private static void CopyString(JsonObject source, string key, JsonObject target)
    {
        var text = (source[key]?.ToString() ?? "").Trim();
        if (text.Length > 0) target[key] = text;
    }

    private static async Task<WebLinkReadResult> ReadGitHubRepoAsync(
        GitHubSkillRef target, string branch, JsonObject? info, CancellationToken ct)
    {
        var repoSlug = $"{target.Owner}/{target.Repo}";
        var htmlUrl = $"https://github.com/{repoSlug}";

        // GitHub API 不可用 / 限流：退回仓库网页，读标题、简介与 README 区
        if (info is null)
        {
            var page = await FetchAsync(new Uri(htmlUrl), ct).ConfigureAwait(false);
            if (!page.Ok) return WebLinkReadResult.Fail(page.Error);
            ExtractHtml(page.Text, out var title, out var description, out var content);
            return WebLinkReadResult.Success(new JsonObject
            {
                ["kind"] = "github_repo",
                ["repo"] = repoSlug,
                ["url"] = htmlUrl,
                ["title"] = title,
                ["description"] = description,
                ["readme"] = Truncate(content, MaxReadmeChars).Text,
                ["note"] = "GitHub API 暂时不可用，以下是仓库网页上能读到的内容",
                ["hint"] = "以上是仓库信息和 README 正文；直接结合这些内容回答用户，没写到的不要编。用户只是问项目用途时，不要调 install_skill。",
            }.ToJsonString(Json));
        }

        var result = (JsonObject)info.DeepClone();
        result["kind"] = "github_repo";
        result["default_branch"] = branch;

        var contents = await FetchContentsNodeAsync(target.Owner, target.Repo, "", branch, ct).ConfigureAwait(false);
        if (contents is JsonArray entries)
        {
            result["files_total"] = entries.Count;
            result["files"] = SummarizeEntries(entries);
        }

        var readme = await FetchReadmeAsync(target.Owner, target.Repo, branch, "", ct).ConfigureAwait(false);
        if (readme.Length > 0)
        {
            var cut = Truncate(readme, MaxReadmeChars);
            result["readme"] = cut.Text;
            result["readme_truncated"] = cut.Truncated;
        }
        else
        {
            result["readme"] = "";
        }

        result["hint"] = "以上是仓库信息与 README；直接结合这些内容回答用户，没写到的不要编。用户只是问项目用途时，不要调 install_skill。";
        return WebLinkReadResult.Success(result.ToJsonString(Json));
    }

    private static async Task<WebLinkReadResult> ReadGitHubDirAsync(
        GitHubSkillRef target, string branch, CancellationToken ct)
    {
        var path = (target.Path ?? "").Trim('/');
        var htmlUrl = $"https://github.com/{target.Owner}/{target.Repo}/tree/{branch}/{path}";
        var node = await FetchContentsNodeAsync(target.Owner, target.Repo, path, branch, ct).ConfigureAwait(false);

        // 树链接实际指向的是文件：按文件读
        if (node is JsonObject single && single["type"]?.ToString() == "file")
            return await ReadGitHubFileAsync(target with { IsFile = true }, ct).ConfigureAwait(false);

        if (node is JsonArray entries)
        {
            var result = new JsonObject
            {
                ["kind"] = "github_dir",
                ["repo"] = $"{target.Owner}/{target.Repo}",
                ["path"] = path,
                ["ref"] = branch,
                ["url"] = htmlUrl,
                ["files_total"] = entries.Count,
                ["entries"] = SummarizeEntries(entries),
            };
            var readme = await FetchReadmeAsync(target.Owner, target.Repo, branch, path, ct).ConfigureAwait(false);
            if (readme.Length > 0)
            {
                var cut = Truncate(readme, MaxReadmeChars);
                result["readme"] = cut.Text;
                result["readme_truncated"] = cut.Truncated;
            }
            return WebLinkReadResult.Success(result.ToJsonString(Json));
        }

        // API 不可用或路径不存在：退回网页读一段文字，至少能看看目录页有什么
        var page = await FetchAsync(new Uri(htmlUrl), ct).ConfigureAwait(false);
        if (!page.Ok) return WebLinkReadResult.Fail(page.Error);
        ExtractHtml(page.Text, out var title, out var description, out var content);
        if (content.Length == 0) return WebLinkReadResult.Fail($"GitHub 上没找到这个目录：{target.Owner}/{target.Repo}/{path}");
        return WebLinkReadResult.Success(new JsonObject
        {
            ["kind"] = "github_dir",
            ["repo"] = $"{target.Owner}/{target.Repo}",
            ["path"] = path,
            ["ref"] = branch,
            ["url"] = htmlUrl,
            ["title"] = title,
            ["description"] = description,
            ["content"] = Truncate(content, MaxTextChars).Text,
            ["note"] = "GitHub API 暂时不可用，以下是目录网页上能读到的文字",
        }.ToJsonString(Json));
    }

    private static async Task<WebLinkReadResult> ReadGitHubFileAsync(GitHubSkillRef target, CancellationToken ct)
    {
        var path = (target.Path ?? "").Trim('/');
        var branch = target.Ref;
        if (string.IsNullOrWhiteSpace(branch))
            branch = await AiSkillStore.ResolveDefaultBranchAsync(target.Owner, target.Repo, ct).ConfigureAwait(false);
        branch ??= "main";

        var (bytes, error) = await AiSkillStore.DownloadRawFileAsync(
            target.Owner, target.Repo, branch, path, MaxFileBytes, ct).ConfigureAwait(false);
        if (bytes is null)
            return WebLinkReadResult.Fail(string.IsNullOrWhiteSpace(error) ? "文件读不到" : error);

        var result = new JsonObject
        {
            ["kind"] = "github_file",
            ["repo"] = $"{target.Owner}/{target.Repo}",
            ["path"] = path,
            ["ref"] = branch,
            ["url"] = $"https://github.com/{target.Owner}/{target.Repo}/blob/{branch}/{path}",
        };
        if (LooksBinary(bytes))
        {
            result["binary"] = true;
            result["content"] = "（这是二进制文件，读不出文本内容）";
            return WebLinkReadResult.Success(result.ToJsonString(Json));
        }

        var cut = Truncate(DecodeText(bytes), MaxTextChars);
        result["content"] = cut.Text;
        result["truncated"] = cut.Truncated;
        return WebLinkReadResult.Success(result.ToJsonString(Json));
    }

    private static async Task<JsonNode?> FetchContentsNodeAsync(
        string owner, string repo, string path, string branch, CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents";
        if (path.Length > 0)
            url += "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        if (!string.IsNullOrWhiteSpace(branch))
            url += "?ref=" + Uri.EscapeDataString(branch);
        return await GetGitHubJsonAsync(url, ct).ConfigureAwait(false);
    }

    private static JsonArray SummarizeEntries(JsonArray entries)
    {
        var list = new JsonArray();
        foreach (var node in entries.Take(MaxListEntries))
        {
            if (node is not JsonObject item) continue;
            var name = item["name"]?.ToString() ?? "";
            if (name.Length == 0) continue;
            var type = item["type"]?.ToString() ?? "";
            var row = new JsonObject { ["name"] = name, ["type"] = type };
            if (type == "file" && item["size"] is JsonValue size && size.TryGetValue<long>(out var bytes))
                row["size"] = bytes;
            list.Add(row);
        }
        return list;
    }

    private static async Task<string> FetchReadmeAsync(
        string owner, string repo, string branch, string dir, CancellationToken ct)
    {
        var path = dir.Length > 0 ? $"{dir}/README.md" : "README.md";
        var (bytes, _) = await AiSkillStore.DownloadRawFileAsync(owner, repo, branch, path, MaxFileBytes, ct)
            .ConfigureAwait(false);
        if (bytes is { Length: > 0 } && !LooksBinary(bytes))
            return DecodeText(bytes);

        // 根目录再试一次 GitHub 的 /readme 接口：能兼容 README.rst / readme.md 等不同命名
        if (dir.Length == 0)
        {
            var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/readme" +
                      $"?ref={Uri.EscapeDataString(branch)}";
            if (await GetGitHubJsonAsync(url, ct).ConfigureAwait(false) is JsonObject obj
                && obj["encoding"]?.ToString() == "base64"
                && obj["content"]?.ToString() is { Length: > 0 } raw)
            {
                try
                {
                    var decoded = Convert.FromBase64String(raw.Replace("\n", "").Replace("\r", ""));
                    if (!LooksBinary(decoded)) return DecodeText(decoded);
                }
                catch
                {
                    /* 返回内容不是合法 base64：当没有 README 处理 */
                }
            }
        }
        return "";
    }

    private static async Task<JsonNode?> GetGitHubJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(ShortUserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return JsonNode.Parse(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            /* 限流、超时或返回不是 JSON：交给调用方走网页兜底 */
            return null;
        }
    }

    // ───────────────────────── 普通网页 ─────────────────────────

    private sealed record FetchedPage(bool Ok, string Error, string FinalUrl, string ContentType, string Text, string Charset);

    private static async Task<WebLinkReadResult> ReadWebPageAsync(Uri uri, CancellationToken ct)
    {
        var page = await FetchAsync(uri, ct).ConfigureAwait(false);
        if (!page.Ok) return WebLinkReadResult.Fail(page.Error);

        var contentType = page.ContentType;
        if (contentType.Length > 0 && !IsTextLike(contentType))
            return WebLinkReadResult.Fail($"这个链接不是网页内容（{contentType}），读不了");

        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase)
            || (contentType.Length == 0 && !LooksLikeHtml(page.Text)))
        {
            var cut = Truncate(page.Text.Trim(), MaxTextChars);
            return WebLinkReadResult.Success(new JsonObject
            {
                ["kind"] = "web_page",
                ["url"] = page.FinalUrl,
                ["title"] = "",
                ["description"] = "",
                ["content"] = cut.Text,
                ["truncated"] = cut.Truncated,
            }.ToJsonString(Json));
        }

        ExtractHtml(page.Text, out var title, out var description, out var content);
        var body = Truncate(content, MaxTextChars);
        var result = new JsonObject
        {
            ["kind"] = "web_page",
            ["url"] = page.FinalUrl,
            ["title"] = title,
            ["description"] = description,
            ["content"] = body.Text,
            ["truncated"] = body.Truncated,
        };
        if (content.Length == 0)
            result["note"] = "页面正文提取为空：可能需要登录，或内容由脚本动态加载，读不到正文";
        return WebLinkReadResult.Success(result.ToJsonString(Json));
    }

    private static async Task<FetchedPage> FetchAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return new FetchedPage(false, $"网页返回 HTTP {(int)res.StatusCode}", "", "", "", "");

            var contentType = (res.Content.Headers.ContentType?.MediaType ?? "").Trim();
            if (contentType.Length > 0 && !IsTextLike(contentType))
                return new FetchedPage(false, $"这个链接不是网页内容（{contentType}），读不了", "", contentType, "", "");

            if (res.Content.Headers.ContentLength is { } length && length > MaxHtmlBytes)
                return new FetchedPage(false, "页面太大，读不了", "", contentType, "", "");

            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var bytes = await ReadLimitedAsync(stream, MaxHtmlBytes, cts.Token).ConfigureAwait(false);
            if (bytes is null)
                return new FetchedPage(false, "页面太大，读不了", "", contentType, "", "");

            var charset = res.Content.Headers.ContentType?.CharSet ?? "";
            var text = DecodeText(bytes, charset);
            var finalUrl = (res.RequestMessage?.RequestUri ?? uri).ToString();
            return new FetchedPage(true, "", finalUrl, contentType, text, charset);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new FetchedPage(false, "读取超时，检查网络后再试", "", "", "", "");
        }
        catch (HttpRequestException ex)
        {
            return new FetchedPage(false, $"连不上链接：{ex.Message}", "", "", "", "");
        }
        catch (Exception ex)
        {
            return new FetchedPage(false, $"读取失败：{ex.Message}", "", "", "", "");
        }
    }

    private static bool IsTextLike(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("html", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeHtml(string text)
    {
        var head = (text ?? "").TrimStart();
        if (head.StartsWith('<')) return true;
        return head.Contains("<html", StringComparison.OrdinalIgnoreCase)
            || head.Contains("<body", StringComparison.OrdinalIgnoreCase)
            || head.Contains("<div", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    // ───────────────────────── 文本解码与 HTML 正文提取 ─────────────────────────

    internal static string DecodeText(byte[] bytes, string? charset = null)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        var name = (charset ?? "").Trim().Trim('"', '\'');
        if (name.Length == 0)
        {
            var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
            var match = CharsetMetaRegex.Match(head);
            if (match.Success) name = match.Groups[1].Value;
        }
        if (name.Length > 0 && !name.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return Encoding.GetEncoding(name).GetString(bytes);
            }
            catch
            {
                /* 本机没注册该编码（如 GBK）时退回 UTF-8，至少不会报错 */
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    internal static bool LooksBinary(byte[] bytes)
    {
        var limit = Math.Min(bytes.Length, 1024);
        for (var i = 0; i < limit; i++)
            if (bytes[i] == 0) return true;
        return false;
    }

    /// <summary>把 HTML 整理成标题、简介与正文纯文本：去掉脚本 / 样式 / 导航，优先取 article / main 里的内容。</summary>
    internal static void ExtractHtml(string? html, out string title, out string description, out string content)
    {
        title = "";
        description = "";
        content = "";
        if (string.IsNullOrWhiteSpace(html)) return;

        var source = CommentRegex.Replace(html, " ");
        var titleMatch = TitleRegex.Match(source);
        if (titleMatch.Success)
            title = CleanLine(WebUtility.HtmlDecode(TagRegex.Replace(titleMatch.Groups[1].Value, " ")));

        foreach (Match meta in MetaRegex.Matches(source))
        {
            var tag = meta.Value;
            var key = (ReadAttr(tag, "name") ?? ReadAttr(tag, "property") ?? "").Trim().ToLowerInvariant();
            if (key is not ("description" or "og:description")) continue;
            var value = CleanLine(WebUtility.HtmlDecode(ReadAttr(tag, "content") ?? ""));
            if (value.Length == 0) continue;
            description = value;
            break;
        }

        var cleaned = ScriptStyleRegex.Replace(source, " ");
        cleaned = HeadRegex.Replace(cleaned, " ");
        cleaned = ChromeRegex.Replace(cleaned, " ");

        // 优先正文容器：<article> 优于 <main>（GitHub 仓库页的 main 包含文件列表，README 在 article 里）
        var articleMatch = ArticleRegex.Match(cleaned);
        if (articleMatch.Success)
        {
            var articleText = HtmlToText(articleMatch.Groups[1].Value);
            if (articleText.Length >= 40)
            {
                content = articleText;
                return;
            }
        }
        var mainMatch = MainRegex.Match(cleaned);
        if (mainMatch.Success)
        {
            var mainText = HtmlToText(mainMatch.Groups[1].Value);
            if (mainText.Length >= 60)
            {
                content = mainText;
                return;
            }
        }
        content = HtmlToText(cleaned);
    }

    private static string HtmlToText(string html)
    {
        var text = BlockBreakRegex.Replace(html, "\n");
        text = TagRegex.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n')
            .Select(CleanLine)
            .Where(line => line.Length > 0);
        return string.Join("\n", lines).Trim();
    }

    private static string CleanLine(string text)
    {
        var line = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Replace('\u00A0', ' ');
        return MultiSpaceRegex.Replace(line, " ").Trim();
    }

    private static string? ReadAttr(string tag, string name)
    {
        var match = Regex.Match(
            tag,
            @"(?:^|\s)" + name + @"\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
            RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        if (match.Groups[1].Success) return match.Groups[1].Value;
        if (match.Groups[2].Success) return match.Groups[2].Value;
        return match.Groups[3].Value;
    }

    internal static (string Text, bool Truncated) Truncate(string text, int maxChars)
    {
        var value = text ?? "";
        if (value.Length <= maxChars) return (value, false);
        return (value[..maxChars] + "\n…（内容太长，已截断）", true);
    }
}