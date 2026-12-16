// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>只操作指定流。go2rtc 的 PUT 会按名称替换，先 DELETE 会让并发打开遇到 404。</summary>
internal static class CameraStreamRegistration
{
    /// <returns>登记成功的来源，或仍有其他窗口在看的原来源。失败时返回 null。</returns>
    internal static async Task<string?> PutAsync(HttpClient client, string baseUrl, string name,
        string source, string? existingSource, CancellationToken ct)
    {
        var api = baseUrl + "/api/streams";
        var key = Uri.EscapeDataString(name);
        try
        {
            if (existingSource != null)
            {
                // 本次播放的 HTTP 连接已经释放。如果还有消费者，其他窗口正在使用同一条流。
                using var check = await client.GetAsync($"{api}?src={key}", ct).ConfigureAwait(false);
                if (check.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await check.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    if (doc.RootElement.TryGetProperty("consumers", out var consumers)
                        && consumers.ValueKind == JsonValueKind.Array && consumers.GetArrayLength() > 0)
                        return existingSource;
                }
                else if (check.StatusCode != HttpStatusCode.NotFound) return null;
            }

            using var resp = await client.PutAsync($"{api}?name={key}&src={Uri.EscapeDataString(source)}",
                null, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return source;
            if (resp.StatusCode != HttpStatusCode.BadRequest) return null;

            // 内存里替换成功、配置文件回写失败也会返回 400。核对实际来源，避免误认旧流。
            using var verify = await client.GetAsync($"{api}?src={key}", ct).ConfigureAwait(false);
            if (!verify.IsSuccessStatusCode) return null;
            using var state = JsonDocument.Parse(await verify.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (state.RootElement.TryGetProperty("producers", out var producers)
                && producers.ValueKind == JsonValueKind.Array)
            {
                foreach (var producer in producers.EnumerateArray())
                    if (producer.TryGetProperty("url", out var url) && url.ValueEquals(source)) return source;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                   or JsonException or InvalidOperationException)
        {
            // 请求地址带有授权信息，只向调用方报告登记失败，由当前这一路稍后重试。
            return null;
        }
    }
}
