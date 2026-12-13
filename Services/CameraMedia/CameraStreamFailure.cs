// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>画面源日志里最近一次失败断在哪一段：比 HTTP 状态码更接近真相。</summary>
public enum CameraStreamFaultKind
{
    /// <summary>日志里没有可用的失败记录。</summary>
    None,

    /// <summary>鉴权 / 云端接口报错：登录态过期，或取流组件版本落后于摄像机的新协议。</summary>
    Auth,

    /// <summary>TCP 根本没连上：拨号超时、端口被拒、地址不可达。</summary>
    NoPort,

    /// <summary>TCP 连上了，但摄像机一个包都没回，或者握到一半被掐断。</summary>
    NoReply,

    /// <summary>不在摄像机那个局域网里，云端信令 / 打洞没打通（对称 NAT、公司代理、VPN）。</summary>
    Remote,

    /// <summary>云端问了一圈，没有一台信令服务器认识这台摄像机：它自己没挂在设备云上。</summary>
    CloudOffline,

    /// <summary>本机连不上小米云的信令服务器：出站被拦、代理 / VPN、DNS 被劫持。</summary>
    CloudBlocked,

    /// <summary>云端信令通了，两边都发了包，但没打穿：对称 NAT / 运营商级 NAT 的典型样子。</summary>
    PunchTimeout,

    /// <summary>云端没给出可用的信令或中转服务器：接口侧的事，跟用户网络无关。</summary>
    CloudNoServers,

    /// <summary>会话建起来了又被摄像机放掉：多客户端抢同一路，或设备进休眠。</summary>
    SessionTaken,

    /// <summary>会话接上了，摄像机却不应控制通道（中继那条路才会见到）。</summary>
    ControlSilent,
}

/// <summary>内置画面源拒绝出流时，这次失败属于哪一类。</summary>
public enum CameraStreamFailureKind
{
    None,

    /// <summary>握手超时、连接被对端掐断、本地缓冲积压：再握一次手往往就过去了。</summary>
    Transient,

    /// <summary>音轨探测超时：画面源在等一条迟迟不来的音轨，整条流都不肯出。</summary>
    AudioProbe,

    /// <summary>连上摄像机了，但一直没等到第一帧：会话建立了却不出流。</summary>
    FirstFrame,

    /// <summary>画面已经跑起来又断掉：卡住不动、或者数据流直接没了。</summary>
    Stalled,

    /// <summary>画面源的配置里没有这一路。</summary>
    StreamMissing,

    /// <summary>型号或编码不在画面源支持范围内。</summary>
    Unsupported,

    Other,
}

/// <summary>
/// 一次取流失败：给界面看的一句话、值不值得重试、画面源的原始报错（进日志，不上界面）。
///
/// 之前这里把 HTTP 状态码原样抛给界面，用户只能看到「500 (Internal Server Error)」，
/// 真正的原因（握手超时 / 音轨没起来 / 设备把连接掐了）全丢在响应体里没人读，
/// 于是「监控打不开」只能靠猜。
/// </summary>
public readonly record struct CameraStreamFailure(CameraStreamFailureKind Kind, string Text, string Raw)
{
    public static readonly CameraStreamFailure None = new(CameraStreamFailureKind.None, "", "");

    /// <summary>握手类失败的通用说法：绝大多数「打不开画面」都是这一句能盖住的。</summary>
    public const string TransientText =
        "连不上摄像机：这次握手没成功。先确认它在线；不在同一个网络时，观看方式要选「局域网 + 云端」。米家 App 里正看着这台的话，先退出来。";

    /// <summary>会话建立了却一直不出画面：多数是上一次会话没放干净，重开一次往往就好。</summary>
    public const string FirstFrameText =
        "连上摄像机了，但它一直没出画面。多半是上一次会话还没放干净，正在重连。";

    /// <summary>播着播着断了：网络抖动、摄像机休眠，或者被别的客户端抢走了会话。</summary>
    public const string StalledText =
        "画面卡住了：摄像机的数据断了一截。正在重连。";

    /// <summary>只有「换一次握手可能就好了」的才值得自动重试，配置类错误重试多少次都一样。</summary>
    public bool Retryable => Kind is CameraStreamFailureKind.Transient
        or CameraStreamFailureKind.FirstFrame
        or CameraStreamFailureKind.Stalled;

    /// <summary>把 HTTP 状态码和画面源的响应体翻成一句用户能照着做的话。</summary>
    public static CameraStreamFailure Classify(int status, string body)
    {
        var raw = (body ?? "").Trim();

        // 画面源的报错统一带 "streams: " 前缀，界面上不留
        var detail = raw.StartsWith("streams: ", StringComparison.Ordinal) ? raw["streams: ".Length..] : raw;
        if (detail.Length > 120) detail = detail[..120];
        var lower = detail.ToLowerInvariant();

        if (lower.Contains("no audio"))
            return new(CameraStreamFailureKind.AudioProbe,
                "摄像机的声音通道一直没就绪，画面就一起放弃了。再点一次「打开实时画面」；反复这样说明它的音频拖住了画面。",
                raw);

        if (lower.Contains("stream not found") || lower.Contains("no stream"))
            return new(CameraStreamFailureKind.StreamMissing,
                "程序里没有这台摄像机的画面配置（设备列表刚刷新过就会这样）。退出设备详情再进来重试。",
                raw);

        // 画面源自己没加载起来（刚升级完、重启时正好在改写配置）会回 "unsupported scheme"，
        // 不是机型不支持：这种重试一次多半就好，别让用户被告知「机型不支持」。
        if (lower.Contains("unsupported scheme"))
            return new(CameraStreamFailureKind.Transient,
                "内置画面源没有正常启动（刚升级完常见）。再点一次打开；还这样就重启一下程序。", raw);

        if (lower.Contains("unknown model") || lower.Contains("unsupported"))
            return new(CameraStreamFailureKind.Unsupported,
                "这台摄像机的画面格式还不在支持范围内。", raw);

        if (lower.Contains("pop buffer is full")
            || lower.Contains("i/o timeout")
            || lower.Contains("timed out")
            || lower.Contains("timeout")
            // 控制通道 0x100 没等到应答：多数是链路抖动 / 中继还没把设备带进来，
            // 再握一次往往就好，不能当成配置错误直接放弃。
            || lower.Contains("can't send command")
            || lower.Contains("forcibly closed")
            || lower.Contains("connection reset")
            || lower.Contains("broken pipe")
            || lower.Contains("eof"))
            return new(CameraStreamFailureKind.Transient, TransientText, raw);

        var suffix = detail.Length == 0 ? $"HTTP {status}" : $"HTTP {status}：{detail}";
        return new(CameraStreamFailureKind.Other, $"画面源报错（{suffix}）。", raw);
    }

    /// <summary>
    /// 从一段报文里认出断在哪一段。画面源把失败原因塞在 HTTP 响应体里，
    /// 「这次失败」的原文比日志文件更可靠——日志文件里可能还留着别的设备的旧报错。
    /// 认不出返回 None。
    /// </summary>
    public static CameraStreamFaultKind GuessFault(string? text)
    {
        if (string.IsNullOrEmpty(text)) return CameraStreamFaultKind.None;
        var lower = text.ToLowerInvariant();

        // 先认最具体的那几句：它们都含 "cs2"，放到后面会被笼统归成「打洞没成」，
        // 而处置完全不一样——设备没连上云、本机连不上云、打洞失败、会话被抢。
        if (lower.Contains("no device at servers") || lower.Contains("no servers answered")
            || lower.Contains("relay: no candidates"))
            return CameraStreamFaultKind.CloudOffline;
        if (lower.Contains("can't send command"))
            return CameraStreamFaultKind.ControlSilent;
        if (lower.Contains("cloud: tcp dial"))
            return CameraStreamFaultKind.CloudBlocked;
        if (lower.Contains("punch timeout"))
            return CameraStreamFaultKind.PunchTimeout;
        if (lower.Contains("no p2p servers") || lower.Contains("no servers resolved")
            || lower.Contains("no usable servers") || lower.Contains("relay: no servers")
            || lower.Contains("relay-media did not answer"))
            return CameraStreamFaultKind.CloudNoServers;
        if (lower.Contains("closed by camera") || lower.Contains("unexpected channel"))
            return CameraStreamFaultKind.SessionTaken;

        return CameraStreamFaultKind.None;
    }

    /// <summary>连接层面的异常（请求发不出去、等回应超时）也归到值得重试的一类。</summary>
    public static CameraStreamFailure FromException(Exception ex)
    {
        var message = ex.GetBaseException().Message;
        var lower = message.ToLowerInvariant();
        if (lower.Contains("timeout") || lower.Contains("timed out") || lower.Contains("canceled"))
            return new(CameraStreamFailureKind.Transient, TransientText, message);

        return new(CameraStreamFailureKind.Other, $"读取画面流失败：{message}", message);
    }
}
