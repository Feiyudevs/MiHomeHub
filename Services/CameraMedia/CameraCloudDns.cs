// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云端取流这条路通不通：只解析域名，不连服务器，不改任何网络设置。
///
/// 本程序自己的云接口是 api.mijia.tech，内置画面源的云端信令是 api.io.mi.com，
/// 两个域名是分开解析的。小米路由器的「安全防火墙 / 摄像头安全防护」会把后者
/// 指到 127.8.0.1（路由器自己），于是出现「首页、设备列表全都正常，
/// 画面怎么都打不开，自动改走云端也没用」——因为两套接口根本不是同一个域名。
/// 这里把这种解析结果认出来，好让失败原因说的是实话，而不是「请刷新设备列表」。
/// </summary>
internal static class CameraCloudDns
{
    /// <summary>内置画面源云端信令用的域名（注意不是本程序的 api.mijia.tech）。</summary>
    public const string CloudHost = "api.io.mi.com";

    public enum Status
    {
        /// <summary>没探到（解析超时 / 取网卡失败）：不臆断，按能用处理。</summary>
        Unknown,

        /// <summary>解析正常。</summary>
        Ok,

        /// <summary>解析到回环 / 内网 / 黑洞地址：域名被路由器劫持了。</summary>
        Hijacked,

        /// <summary>解析到代理 / VPN 的假地址（198.18/15）：能解析但这条路走不通。</summary>
        Proxy,
    }

    public readonly record struct Result(Status Status, string Ip)
    {
        public static readonly Result Unknown = new(Status.Unknown, "");

        /// <summary>云端这一路还值不值得试。代理 / VPN 的假地址照试不误：TUN 会把流量接走，
        /// 很多机器上这样反而能通，只是写进日志备查。</summary>
        public bool CloudUsable => Status is not Status.Hijacked;

        /// <summary>写进 camera.log 的一段（探不出东西时留空，不占日志）。</summary>
        public string Log => Status switch
        {
            Status.Ok => CloudHost + "=" + Ip,
            Status.Hijacked => $"云端域名被劫持 {CloudHost}={Ip}（路由器安全防火墙）",
            Status.Proxy => $"云端域名被代理接管 {CloudHost}={Ip}",
            _ => "",
        };

        /// <summary>给用户看的一句：把「解析成了什么」摆出来，别让他自己去猜。</summary>
        public string Text => Status switch
        {
            Status.Hijacked => $"路由器把 {CloudHost} 解析成了 {Ip}",
            Status.Proxy => $"代理把 {CloudHost} 指到了 {Ip}",
            _ => "",
        };
    }

    private static readonly object Gate = new();
    private static Result _cached = Result.Unknown;
    private static long _cachedAt;
    private static bool _probed;

    /// <summary>一分钟内只解析一次：大屏几路同时失败时不要一起打 DNS。</summary>
    public static Result Probe(bool force = false)
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (!force && _probed && now - _cachedAt < 60_000) return _cached;
        }

        var result = Resolve();
        lock (Gate)
        {
            _cached = result;
            _cachedAt = Environment.TickCount64;
            _probed = true;
        }
        return result;
    }

    private static Result Resolve()
    {
        IPAddress[] addresses;
        try
        {
            // Dns 没有超时参数：本机 DNS 被指到一个不回的服务器时会挂很久，
            // 排障用的一次解析不能拖住取流那一侧
            var task = Task.Run(() => Dns.GetHostAddresses(CloudHost));
            if (!task.Wait(TimeSpan.FromSeconds(2)) || task.Result.Length == 0) return Result.Unknown;
            addresses = task.Result;
        }
        catch
        {
            // 解析不出来（离线、域名被拦成 NXDOMAIN）也算「探不到」，交给失败原因那一侧说
            return Result.Unknown;
        }

        foreach (var address in addresses)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) continue;
            var status = Classify(address);
            if (status == Status.Ok) continue;
            return new Result(status, address.ToString());
        }

        return addresses.Length > 0 ? new Result(Status.Ok, addresses[0].ToString()) : Result.Unknown;
    }

    internal static Status Classify(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4) return Status.Ok;

        // 127.0.0.0/8：解析到本机回环。小米路由器就是把自己的 127.8.0.1 填给被拦的域名
        if (b[0] == 127) return Status.Hijacked;
        // 0.0.0.0 / 169.254：黑洞地址或没拿到 DHCP 的自配地址
        if (b[0] == 0 || (b[0] == 169 && b[1] == 254)) return Status.Hijacked;
        // 内网地址：api.io.mi.com 从来不在内网，这种结果一定是被转发设备改写过的
        if (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
            return Status.Hijacked;
        // 代理 / VPN 的 TUN 假地址：能解析出来，但连过去只会超时
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return Status.Proxy;

        return Status.Ok;
    }
}
