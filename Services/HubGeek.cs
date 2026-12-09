// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 「米家自动化极客版」入口。
///
/// 极客版是**设备自己托管**的网页，不是云服务：登录页只填 6 位一次性登录码。端口按设备类型分两种：
///   · 独立中枢网关（xiaomi.gateway.hub1 等）：网页在 80 端口，实时通道 8082；
///   · 内置中枢网关的路由器（BE6500 Pro / BE10000 Pro / 全屋路由 Pro 主路由 …）：
///     80 端口是路由器后台，极客版挪到 8086，米家 App 的「中枢功能」页里显示的也是 IP:8086。
/// 所以端口由设备类型决定，会变的只有 IP：
///   1. 云端设备列表带 localip → 直接用；
///   2. 没带 → 用本机默认网关（内置中枢的路由器本身就是家里那个网关）；
///   3. 还不行 / 不在同一网段 → 在当前网段的 /24 里扫一遍（80 与 8086 都扫），认页面内容兜底；
///   4. 再不行 → 用户手填一次，记在 app.json 里。
/// 登录码由设备下发、米家 App 显示、几分钟就失效，没有对外接口，程序取不到也替不了。
/// </summary>
public static class HubGeek
{
    /// <summary>独立中枢网关的极客版端口：固定 80，浏览器直接 http://IP 即可。</summary>
    public const int WebPort = 80;

    /// <summary>内置中枢网关的路由器：极客版在 8086（80 被路由器后台占着）。</summary>
    public const int RouterWebPort = 8086;

    /// <summary>独立中枢网关极客版的实时通道（WebSocket）端口；局域网内直连不用管。</summary>
    public const int WebSocketPort = 8082;

    /// <summary>按设备类型给默认端口：独立网关 80，内置中枢的路由器 8086。</summary>
    public static int DefaultPort(bool onRouter) => onRouter ? RouterWebPort : WebPort;

    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    /// <summary>把用户填的地址收敛成「IP」或「IP:端口」；认不出返回空串。</summary>
    public static string NormalizeAddress(string? address)
    {
        var host = HostOf(address);
        if (host.Length == 0) return "";
        var port = PortOf(address);
        return port is > 0 and not WebPort ? $"{host}:{port}" : host;
    }

    /// <summary>地址里的裸 IP（丢掉协议、路径与端口）；认不出返回空串。
    /// 必须写满四段：只写三段时 IPAddress 会按老式写法当 192.168.31 → 192.168.0.31，那就指到别的机器上了。</summary>
    public static string HostOf(string? address)
    {
        var raw = (address ?? "").Trim();
        if (raw.Length == 0) return "";
        if (raw.Contains("://", StringComparison.Ordinal))
            raw = raw[(raw.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var host = raw.Split('/')[0].Split(':')[0].Trim();
        var parts = host.Split('.');
        if (parts.Length != 4) return "";
        foreach (var part in parts)
        {
            if (!byte.TryParse(part, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                return "";
        }
        return IPAddress.TryParse(host, out var addr) && addr.AddressFamily == AddressFamily.InterNetwork
            ? addr.ToString()
            : "";
    }

    /// <summary>地址里写明的端口；没写返回 0（调用方按设备类型给默认值）。</summary>
    public static int PortOf(string? address)
    {
        var raw = (address ?? "").Trim();
        if (raw.Contains("://", StringComparison.Ordinal))
            raw = raw[(raw.IndexOf("://", StringComparison.Ordinal) + 3)..];
        raw = raw.Split('/')[0].Trim();
        var parts = raw.Split(':');
        return parts.Length > 1 && ushort.TryParse(parts[1], out var port) && port > 0 ? port : 0;
    }

    /// <summary>把「IP + 端口」拼成界面上显示的一串；80 端口不写更干净。</summary>
    public static string Qualify(string? host, int port)
    {
        var bare = HostOf(host);
        if (bare.Length == 0) return "";
        return port is <= 0 or WebPort ? bare : $"{bare}:{port}";
    }

    /// <summary>拼极客版网页地址；地址为空返回空串。地址里没写端口时按 80 处理（浏览器默认）。</summary>
    public static string BuildUrl(string? address)
    {
        var normalized = NormalizeAddress(address);
        return normalized.Length == 0 ? "" : $"http://{normalized}";
    }

    /// <summary>用默认浏览器打开（极客版是网页编辑器，必须浏览器环境）。</summary>
    public static bool Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>探测结论：认到极客版页面 / 同一网络里这台没有内置中枢 / 根本连不上（多半不在同一个网络）。</summary>
    public enum GeekProbeStatus
    {
        Unreachable,
        NoHub,
        Found
    }

    /// <summary>一次探测的结果：状态 + 命中的端口（只有 <see cref="GeekProbeStatus.Found"/> 时端口才有效）。</summary>
    public readonly record struct GeekProbeResult(GeekProbeStatus Status, int Port)
    {
        public bool IsHub => Status == GeekProbeStatus.Found;
    }

    /// <summary>
    /// 探这台设备有没有极客版网页：先认路由器常用的 8086，再认独立网关的 80。
    /// 只要有一个端口应答但页面不是极客版，就判定「同一网络里这台没有内置中枢」；
    /// 两个端口都不应答（超时 / 拒绝），说明电脑多半不在这台设备的网络上，判不出来。
    /// </summary>
    public static async Task<GeekProbeResult> ProbeAsync(string? ip, CancellationToken ct = default)
    {
        var host = HostOf(ip);
        if (host.Length == 0) return new GeekProbeResult(GeekProbeStatus.Unreachable, 0);

        var answered = false;
        foreach (var port in new[] { RouterWebPort, WebPort })
        {
            if (!await IsPortOpenAsync(host, port, 800, ct).ConfigureAwait(false)) continue;
            answered = true;
            if (await LooksLikeGeekAsync(host, port, ct).ConfigureAwait(false))
                return new GeekProbeResult(GeekProbeStatus.Found, port);
        }
        return answered
            ? new GeekProbeResult(GeekProbeStatus.NoHub, 0)
            : new GeekProbeResult(GeekProbeStatus.Unreachable, 0);
    }

    /// <summary>只要端口：认到极客版页面返回端口，其余情况返回 0。</summary>
    public static async Task<int> DetectAsync(string? ip, CancellationToken ct = default)
        => (await ProbeAsync(ip, ct).ConfigureAwait(false)).Port;

    /// <summary>
    /// 在当前电脑所在网段的 /24 里找极客版网页。
    /// 先并发探端口（快），对开着的再取首页确认是不是极客版，避免把路由器管理页认成网关。
    /// 两个端口都探：独立网关在 80，内置中枢的路由器在 8086；找到的地址带端口（80 省略）。
    /// </summary>
    public static async Task<string?> FindAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var prefixes = LocalSubnets();
        if (prefixes.Count == 0) return null;

        var gates = new SemaphoreSlim(48);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hits = new List<string>();
        var tasks = new List<Task>();

        foreach (var prefix in prefixes)
        {
            for (var host = 1; host <= 254 && !cts.IsCancellationRequested; host++)
            {
                var ip = $"{prefix}.{host}";
                tasks.Add(Task.Run(async () =>
                {
                    await gates.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        if (await ProbeHostAsync(ip, cts.Token).ConfigureAwait(false) is { } found)
                        {
                            lock (hits) hits.Add(found);
                        }
                    }
                    catch
                    {
                        // 单个地址失败不影响整轮扫描
                    }
                    finally
                    {
                        gates.Release();
                    }
                }, cts.Token));
            }
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消就把已有结果带回去
        }

        lock (hits)
        {
            return hits.OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
        }
    }

    /// <summary>单台主机：8086 与 80 各探一次，命中返回带端口的地址。</summary>
    private static async Task<string?> ProbeHostAsync(string ip, CancellationToken ct)
    {
        foreach (var port in new[] { RouterWebPort, WebPort })
        {
            if (!await IsPortOpenAsync(ip, port, 350, ct).ConfigureAwait(false)) continue;
            if (await LooksLikeGeekAsync(ip, port, ct).ConfigureAwait(false)) return Qualify(ip, port);
        }
        return null;
    }

    private static async Task<bool> IsPortOpenAsync(string ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var client = new TcpClient();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(IPAddress.Parse(ip), port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>首页里认「极客版」字样的几个可靠特征；路由器后台 / 其他网页不会同时命中。</summary>
    private static async Task<bool> LooksLikeGeekAsync(string ip, int port, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync($"http://{Qualify(ip, port)}/", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (body.Length == 0 || body.Length > 1_000_000) return false;
            return body.Contains("极客", StringComparison.Ordinal)
                || body.Contains("登录码", StringComparison.Ordinal)
                || body.Contains("geek", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>本机默认网关：内置中枢的路由器就是家里这个网关，云端没给 localip 时靠它。</summary>
    public static string LocalGatewayIp()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var gw in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = gw.Address.ToString();
                    if (ip is "0.0.0.0" or "255.255.255.255") continue;
                    if (!IsPrivate(ip)) continue;
                    return ip;
                }
            }
        }
        catch
        {
            // 网卡信息读不到就当做没有
        }
        return "";
    }

    /// <summary>本机的私有 IPv4 网段前缀（如 192.168.31），最多取 3 个，避免虚拟网卡太多扫不完。</summary>
    private static List<string> LocalSubnets()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (!IsPrivate(ip)) continue;
                    var prefix = ip[..ip.LastIndexOf('.')];
                    if (prefix == "127.0.0") continue;
                    if (!result.Contains(prefix)) result.Add(prefix);
                }
            }
        }
        catch
        {
            // 网卡信息读不到就当做没有候选
        }
        return result.Take(3).ToList();
    }

    private static bool IsPrivate(string ip)
    {
        var parts = ip.Split('.');
        if (parts.Length != 4 || !byte.TryParse(parts[0], out var a) || !byte.TryParse(parts[1], out var b))
            return false;
        return a == 10 || (a == 172 && b >= 16 && b <= 31) || (a == 192 && b == 168);
    }
}
