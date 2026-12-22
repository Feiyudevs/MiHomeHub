// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace MiHomeHub.Services.WebDav;

/// <summary>远端目录里的一个文件条目。</summary>
public sealed class WebDavEntry
{
    public required string Name { get; init; }

    public long Size { get; init; }

    public DateTimeOffset LastModified { get; init; }
}

/// <summary>
/// 轻量 WebDAV 客户端：只用 HttpClient 实现 MKCOL / PROPFIND / PUT / GET / DELETE + Basic Auth，
/// 不依赖第三方库，兼容坚果云、AList 与自建 WebDAV。
/// </summary>
public sealed class WebDavClient : IDisposable
{
    private static readonly HttpClient SharedHttp = CreateHttp();

    private readonly Uri _baseUri;
    private readonly string? _authorization;

    public WebDavClient(string url, string username, string password)
    {
        var trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException("请先填写 WebDAV 地址");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("地址需以 http:// 或 https:// 开头");

        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith('/')) builder.Path += "/";
        _baseUri = builder.Uri;

        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes((username ?? "") + ":" + (password ?? "")));
            _authorization = "Basic " + token;
        }
    }

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public void Dispose()
    {
        // HttpClient 共用静态实例，这里不释放；保留 IDisposable 方便 using 写法。
    }

    public Task TestConnectionAsync(string directory, CancellationToken ct = default)
        => EnsureDirectoryAsync(directory, ct);

    /// <summary>逐级创建远端目录；已存在（405 / 301 / 200）视为成功。</summary>
    public async Task EnsureDirectoryAsync(string directory, CancellationToken ct = default)
    {
        var segments = SplitPath(directory);
        for (var i = 1; i <= segments.Count; i++)
        {
            var path = string.Join("/", segments.Take(i));
            using var request = NewRequest(new HttpMethod("MKCOL"), path, isDirectory: true);
            using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) continue;

            var code = (int)response.StatusCode;
            // 405 = 已经存在；部分服务端对已存在目录回 301/302 或 200
            if (code is 405 or 301 or 302) continue;
            throw await CreateHttpErrorAsync("创建远端目录", response, ct).ConfigureAwait(false);
        }
    }

    /// <summary>列目录文件（不递归、跳过子目录）；目录不存在时返回空列表。</summary>
    public async Task<IReadOnlyList<WebDavEntry>> ListEntriesAsync(string directory, CancellationToken ct = default)
    {
        var path = string.Join("/", SplitPath(directory));
        using var request = NewRequest(new HttpMethod("PROPFIND"), path, isDirectory: true);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        request.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
            "<d:displayname/><d:getcontentlength/><d:getlastmodified/><d:resourcetype/>" +
            "</d:prop></d:propfind>",
            Encoding.UTF8, "application/xml");

        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return Array.Empty<WebDavEntry>();
        if (!response.IsSuccessStatusCode)
            throw await CreateHttpErrorAsync("读取远端目录", response, ct).ConfigureAwait(false);

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseEntries(xml);
    }

    private static IReadOnlyList<WebDavEntry> ParseEntries(string xml)
    {
        var result = new List<WebDavEntry>();
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            throw new InvalidDataException("WebDAV 返回的目录列表格式不正确");
        }

        foreach (var response in doc.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            var href = response.Descendants().FirstOrDefault(e => e.Name.LocalName == "href")?.Value?.Trim();
            if (string.IsNullOrEmpty(href)) continue;

            var isCollection = response.Descendants().Any(e => e.Name.LocalName == "collection");
            if (isCollection) continue;

            var trimmed = href.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            var rawName = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
            if (rawName.Length == 0 || rawName == "." || rawName == "..") continue;
            string name;
            try
            {
                name = Uri.UnescapeDataString(rawName);
            }
            catch
            {
                name = rawName;
            }

            var sizeText = response.Descendants().FirstOrDefault(e => e.Name.LocalName == "getcontentlength")?.Value?.Trim();
            long.TryParse(sizeText, NumberStyles.Any, CultureInfo.InvariantCulture, out var size);

            var modifiedText = response.Descendants().FirstOrDefault(e => e.Name.LocalName == "getlastmodified")?.Value?.Trim();
            var modified = DateTimeOffset.MinValue;
            if (!string.IsNullOrEmpty(modifiedText) &&
                DateTimeOffset.TryParse(modifiedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
                modified = parsed;

            result.Add(new WebDavEntry { Name = name, Size = size, LastModified = modified });
        }
        return result;
    }

    public async Task PutAsync(string remotePath, byte[] bytes, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Put, remotePath, isDirectory: false);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await CreateHttpErrorAsync("上传备份", response, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> GetBytesAsync(string remotePath, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Get, remotePath, isDirectory: false);
        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await CreateHttpErrorAsync("下载备份", response, ct).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Delete, remotePath, isDirectory: false);
        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await CreateHttpErrorAsync("删除远端备份", response, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string relativePath, bool isDirectory)
    {
        var uri = BuildUri(relativePath, isDirectory);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.UserAgent.ParseAdd("MiHomeHub/1.0");
        if (_authorization is not null && _authorization.Length > 0)
            request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        return request;
    }

    private Uri BuildUri(string relativePath, bool isDirectory)
    {
        var segments = SplitPath(relativePath);
        var encoded = string.Join("/", segments.Select(Uri.EscapeDataString));
        if (isDirectory && encoded.Length > 0) encoded += "/";
        return new Uri(_baseUri, encoded);
    }

    private static List<string> SplitPath(string? path)
        => (path ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

    private static async Task<IOException> CreateHttpErrorAsync(string action, HttpResponseMessage response, CancellationToken ct)
    {
        var code = (int)response.StatusCode;
        var detail = response.ReasonPhrase ?? "";
        if (code is 401 or 403)
            detail = "账号或密码不被接受";
        else if (code == 404)
            detail = "远端路径不存在";
        else if (code == 409)
            detail = "远端目录不存在";
        else if (code == 507)
            detail = "WebDAV 空间不足";

        // 有些服务端会把错误原因写在响应正文里，截一小段给用户看
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            body = body.Trim();
            if (body.Length > 0 && body.Length < 300 && !body.StartsWith('<') && detail.Length == 0)
                detail = body;
        }
        catch
        {
            // 读不到响应正文不影响错误提示
        }

        var message = detail.Length > 0 ? $"{action}失败（HTTP {code}）：{detail}" : $"{action}失败（HTTP {code}）";
        return new IOException(message);
    }
}
