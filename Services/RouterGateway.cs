// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>路由器下挂的一台接入设备（云端 device_list 的一条）。</summary>
public sealed record RouterClientInfo(
    string? Name,
    string? Ip,
    string? Mac,
    bool Online,
    int? Signal,
    string? Band,
    string? Connection,
    string? Company,
    string? Model,
    string? IconUrl);

/// <summary>
/// 一次路由器读取的结果：接入设备清单 + 机型信息。
/// <paramref name="HasList"/> 为 false 时清单没读到，界面只按 <paramref name="OnlineCount"/> 显示台数。
/// </summary>
public sealed record RouterGatewayReport(
    IReadOnlyList<RouterClientInfo> Clients,
    bool HasList,
    int? OnlineCount,
    int? TotalCount,
    string? Hardware,
    string? Firmware,
    string? DisplayName,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 小米路由器云端只读接口：init_info / status / device_list / admin/deviceList。
/// 手机米家 App 的「接入设备」就是这几条接口给的，安卓 / 米家真正在线的那几台也以
/// device_list 里 online 为真的条目为准 —— 数组里还混着历史终端，数数组长度会多出一截。
/// 所有型号共用同一组路径，差异只在字段与固件口径上，所以这里全部按「有就读、没有就跳过」处理。
/// </summary>
public static class RouterGateway
{
    private const string InitPath = "/appgateway/third/miwifi/app/r/api/xqsystem/init_info";
    private const string StatusPath = "/appgateway/third/miwifi/app/r/api/misystem/status";
    private const string ClientsPath = "/appgateway/third/miwifi/app/s/api/device_list";
    private const string RoutersPath = "/appgateway/third/miwifi/app/s/admin/deviceList";

    /// <summary>厂商.router.型号：米家路由器 / Redmi 路由器 / 第三方路由都按这一段认，不看具体型号表。</summary>
    public static bool Supports(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var parts = model.Trim().Split('.');
        return parts.Length == 3 && parts[0].Length > 0 && parts[1].Equals("router", StringComparison.OrdinalIgnoreCase)
               && parts[2].Length > 0;
    }

    /// <summary>路由器的云端网关标识：did 是 miwifi.&lt;id&gt;，有的账号只在 partnerId 里带。</summary>
    public static string? RouterId(MijiaDevice device)
    {
        var did = device.Did ?? "";
        if (did.StartsWith("miwifi.", StringComparison.OrdinalIgnoreCase))
        {
            var id = did["miwifi.".Length..].Trim();
            if (id.Length > 0 && id.Length <= 256) return id;
        }
        return null;
    }

    public static async Task<RouterGatewayReport> LoadAsync(MijiaClient client, MijiaDevice device)
    {
        var warnings = new List<string>();
        var id = RouterId(device);
        if (id == null)
        {
            return new RouterGatewayReport(Array.Empty<RouterClientInfo>(), false, null, null, null, null, null,
                new[] { "这台设备没有可用的路由器标识，读不到接入设备。" });
        }
        if (!device.IsOnline)
        {
            return new RouterGatewayReport(Array.Empty<RouterClientInfo>(), false, null, null, null, null, null,
                new[] { "路由器离线，接入设备稍后再看。" });
        }

        // 三个接口互不依赖，一起发；任何一个失败都不影响其它两个
        var initTask = TryReadAsync(client, InitPath,
            new { method = "POST", @params = new { deviceId = id } }, "网络状态", warnings, optional: true);
        var statusTask = TryReadAsync(client, StatusPath,
            new { method = "GET", @params = new { deviceId = id } }, "运行状态", warnings, optional: true);
        var clientsTask = ReadClientsAsync(client, id, warnings);
        await Task.WhenAll(initTask, statusTask, clientsTask).ConfigureAwait(false);

        var init = initTask.Result;
        // 云端偶尔会返回同一账号下另一台路由器的状态，标识对不上就整段丢掉
        if (init is { } initRoot && initRoot.TryGetProperty("routerId", out var rid) &&
            rid.ValueKind == JsonValueKind.String &&
            !string.Equals(rid.GetString(), id, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("网络状态对不上这台路由器，已忽略。");
            init = null;
        }

        var status = statusTask.Result;
        var clientsRoot = clientsTask.Result;

        var routers = await TryReadAsync(client, RoutersPath,
            new { method = "GET", @params = new { deviceId = id } }, "路由器信息", warnings, optional: true).ConfigureAwait(false);

        var clients = clientsRoot is { } listRoot ? DecodeClients(listRoot) : Array.Empty<RouterClientInfo>();
        var hasList = clientsRoot is { } lr && FindDevices(lr) is not null;

        int? online = hasList ? clients.Count(c => c.Online) : null;
        int? total = hasList ? clients.Count : null;
        if (!hasList)
        {
            // 老固件可能只给一个数字：status.count.online / all
            var count = status is { } s && s.TryGetProperty("count", out var c) ? c : default;
            if (count.ValueKind == JsonValueKind.Object)
            {
                if (Int(count, "online") is { } on) online = on;
                if (Int(count, "all") is { } all) total = all;
            }
        }

        var gateway = routers is { } r ? FindGateway(r, id) : null;
        var hardware = Text(init, "hardware") ?? Text(gateway, "hardware");
        var firmware = Text(init, "romversion") ?? Text(init, "romVersion") ?? Text(gateway, "romVersion");
        var displayName = Text(init, "displayName") ?? Text(gateway, "displayName");

        return new RouterGatewayReport(clients, hasList, online, total, hardware, firmware, displayName, warnings);
    }

    /// <summary>
    /// 接入设备清单：新固件认 v=2 + refresh=1（拿实时在线状态），老固件只认最简参数，
    /// 先按新的要一次，拿不到清单再用旧的参数重试一次，都不行就记一条提示。
    /// </summary>
    private static async Task<JsonElement?> ReadClientsAsync(MijiaClient client, string id, List<string> warnings)
    {
        var fresh = await TryReadAsync(client, ClientsPath,
            new
            {
                method = "GET",
                @params = new { deviceId = id, routerID = id, locale = "zh_CN", v = "2", refresh = "1" }
            }, "接入设备", warnings, optional: true).ConfigureAwait(false);
        if (fresh is { } f && FindDevices(f) is not null) return f;

        var plain = await TryReadAsync(client, ClientsPath,
            new { method = "GET", @params = new { deviceId = id, routerID = id } },
            "接入设备", warnings, optional: true).ConfigureAwait(false);
        if (plain is { } p && FindDevices(p) is not null) return p;
        if (fresh is not null || plain is not null) return fresh ?? plain;

        warnings.Add("路由器没有返回接入设备清单，只显示台数。");
        return null;
    }

    /// <summary>不同固件把接入设备放在 devices / list / clientList 里，按顺序认。</summary>
    private static JsonElement? FindDevices(JsonElement root)
    {
        foreach (var name in new[] { "devices", "list", "clientList", "deviceList" })
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array) return value;
        }
        return null;
    }

    /// <summary>把 device_list / deviceList 的 devices 数组解成界面用的接入设备列表。</summary>
    internal static IReadOnlyList<RouterClientInfo> DecodeClients(JsonElement root)
    {
        if (FindDevices(root) is not { } array) return Array.Empty<RouterClientInfo>();

        var result = new List<RouterClientInfo>();
        foreach (var item in array.EnumerateArray())
        {
            if (result.Count >= 64) break;
            if (item.ValueKind != JsonValueKind.Object) continue;

            var mac = Text(item, "mac") ?? Text(item, "macAddress") ?? Text(item, "MAC");
            var name = Text(item, "name") ?? Text(item, "originName") ?? Text(item, "nickname") ??
                       Text(item, "hostname");
            var ip = Text(item, "ip") ?? Text(item, "ipv4") ?? Text(item, "address");
            var online = Flag(item, "online") ?? Flag(item, "isOnline") ?? Flag(item, "state") ?? false;
            var signal = Int(item, "signal") ?? Int(item, "rssi");
            var connection = Text(item, "connectionType") ?? Text(item, "connection");
            var company = Text(item, "company") ?? Text(item, "vendor") ?? Text(item, "manufacturer");
            var model = Text(item, "model") ?? Text(item, "deviceModel") ?? Text(item, "productModel");
            var icon = UrlText(item, "iconUrl") ?? UrlText(item, "bigIconUrl") ?? UrlText(item, "icon") ??
                       UrlText(item, "bigIcon") ?? UrlText(item, "logoUrl");
            var band = BandOf(item, connection);

            // 没名字、没 MAC、也没 IP 的行是垃圾数据，不铺到界面上
            if (name == null && mac == null && ip == null) continue;

            result.Add(new RouterClientInfo(name, ip, mac, online, signal, band, connection, company, model, icon));
        }
        return result;
    }

    /// <summary>
    /// 接入方式：真机的 wifiprotocol 常年是空串，可靠来源是 events[].text 里的
    /// 「2.4GHz接入 / 5GHz接入 / 有线接入」，按事件时间取最新一条；认不出频段再退回
    /// connectionType 是否标明有线。非 WiFi 的老数据写着 wireless=false 也按有线处理。
    /// </summary>
    private static string? BandOf(JsonElement item, string? connection)
    {
        if (item.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
        {
            string? latest = null;
            long latestTime = -1;
            foreach (var ev in events.EnumerateArray())
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                var label = Text(ev, "text");
                if (label == null) continue;
                var mapped = label.Contains("2.4GHz", StringComparison.OrdinalIgnoreCase) ? "2.4G"
                    : label.Contains("5GHz", StringComparison.OrdinalIgnoreCase) ? "5G"
                    : IsWired(label) ? "有线"
                    : null;
                if (mapped == null) continue;
                var time = ev.TryGetProperty("originatedTime", out var t) && t.ValueKind == JsonValueKind.Number
                    ? t.GetInt64()
                    : 0;
                if (time >= latestTime)
                {
                    latestTime = time;
                    latest = mapped;
                }
            }
            if (latest != null) return latest;
        }

        if (IsWired(connection)) return "有线";

        // 老数据：wireless=false 就是网线接的
        if (Flag(item, "wireless") == false) return "有线";

        var protocol = Text(item, "wifiprotocol");
        if (protocol == null) return null;
        if (IsWired(protocol)) return "有线";
        if (protocol.Contains("5", StringComparison.Ordinal)) return "5G";
        if (protocol.Contains("2.4", StringComparison.Ordinal)) return "2.4G";
        return null;
    }

    private static bool IsWired(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var lower = label.ToLowerInvariant();
        return label.Contains("有线") || label.Contains("网线") || label.Contains("以太") ||
               lower.Contains("ethernet") || lower.Contains("wired") || lower is "lan" or "cable";
    }

    private static JsonElement? FindGateway(JsonElement root, string id)
    {
        if (!root.TryGetProperty("deviceList", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var rowId = Text(row, "id") ?? Text(row, "did");
            if (string.Equals(rowId, id, StringComparison.OrdinalIgnoreCase)) return row;
        }
        return null;
    }

    /// <summary>读一条只读接口；失败只在确实需要时记一条提示，不打断其它读取。</summary>
    private static async Task<JsonElement?> TryReadAsync(MijiaClient client, string path, object data, string label,
        List<string> warnings, bool optional)
    {
        try
        {
            var raw = await client.RequestRawAsync(path, data).ConfigureAwait(false);
            if (!CodeOk(raw, out var message))
            {
                if (!optional) warnings.Add($"{label}暂不可用：{message}");
                return null;
            }
            // 有的固件把业务字段包在 result 里
            if (raw.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object) return result;
            return raw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!optional) warnings.Add($"{label}读取失败：{ex.Message}");
            return null;
        }
    }

    private static bool CodeOk(JsonElement root, out string message)
    {
        message = "";
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("code", out var code)) return true;
        var value = code.ValueKind switch
        {
            JsonValueKind.Number => code.TryGetInt32(out var n) ? n : -1,
            JsonValueKind.String => int.TryParse(code.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsed) ? parsed : -1,
            _ => 0
        };
        if (value == 0) return true;
        message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? $"代码 {value}"
            : $"代码 {value}";
        return false;
    }

    private static string? Text(JsonElement? root, string name)
    {
        if (root is not { } r || r.ValueKind != JsonValueKind.Object) return null;
        return Text(r, name);
    }

    private static string? Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 120 || text.Any(char.IsControl)) return null;
        return text;
    }

    /// <summary>只放行 http(s) 图，云端给的相对地址 / data URL 一律丢掉。</summary>
    private static string? UrlText(JsonElement root, string name)
    {
        var text = Text(root, name);
        if (text == null || text.Length > 512) return null;
        return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? text
            : null;
    }

    private static bool? Flag(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var n) => n != 0,
            JsonValueKind.String => value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "1" or "true" or "on" or "online" => true,
                "0" or "false" or "off" or "offline" => false,
                _ => null
            },
            _ => null
        };
    }

    private static int? Int(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }
}
