// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>从路由器本地 Web 接口读到的静态信息（不需要登录）。</summary>
public sealed record RouterLocalInfo(
    string Ip,
    string? Wifi24,
    string? Wifi5);

/// <summary>
/// 路由器本地 Web 接口的只读探测：init_info / fac_info 不需要 token，
/// 能补上云端读不到时的局域网地址与 WiFi 名称。
/// 只在打开路由器详情时跑一次，失败就静默放过，不影响云端链路。
/// </summary>
public static class RouterLocalProbe
{
    private const string Prefix = "miwifi.";

    // 路由器在局域网里，别让系统代理把 192.168.x.x 的请求带走
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMilliseconds(1500)
    };

    public static async Task<RouterLocalInfo?> ProbeAsync(string did, CancellationToken ct = default)
    {
        if (!did.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var routerId = did[Prefix.Length..];
        if (routerId.Length == 0) return null;

        foreach (var gateway in Gateways())
        {
            ct.ThrowIfCancellationRequested();

            using var init = await GetJsonAsync(
                $"http://{gateway}/cgi-bin/luci/api/xqsystem/init_info", ct);
            if (init == null) continue;
            if (!init.RootElement.TryGetProperty("routerId", out var id) ||
                !string.Equals(id.GetString(), routerId, StringComparison.OrdinalIgnoreCase))
                continue;

            string? wifi24 = null;
            string? wifi5 = null;
            using var fac = await GetJsonAsync(
                $"http://{gateway}/cgi-bin/luci/api/xqsystem/fac_info", ct);
            if (fac != null)
            {
                wifi24 = ReadString(fac.RootElement, "wl1_ssid");
                wifi5 = ReadString(fac.RootElement, "wl0_ssid");
            }

            return new RouterLocalInfo(gateway, wifi24, wifi5);
        }

        return null;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 64_000) return null;
            return JsonDocument.Parse(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       or JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>本机所有已启用网卡的 IPv4 网关，去重后按枚举顺序试。</summary>
    private static IEnumerable<string> Gateways()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var gw in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var text = gw.Address.ToString();
                    if (text.StartsWith("0.", StringComparison.Ordinal)) continue;
                    if (!result.Contains(text)) result.Add(text);
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 网卡信息读不到就当作没有本地回退
        }
        return result;
    }
}
