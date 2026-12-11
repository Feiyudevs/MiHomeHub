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
}

/// <summary>内置画面源拒绝出流时，这次失败属于哪一类。</summary>
public enum CameraStreamFailureKind
{
    None,

    /// <summary>握手超时、连接被对端掐断、本地缓冲积压：再握一次手往往就过去了。</summary>
    Transient,

    /// <summary>音轨探测超时：画面源在等一条迟迟不来的音轨，整条流都不肯出。</summary>
    AudioProbe,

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

    /// <summary>只有「换一次握手可能就好了」的才值得自动重试，配置类错误重试多少次都一样。</summary>
    public bool Retryable => Kind is CameraStreamFailureKind.Transient;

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
            || lower.Contains("forcibly closed")
            || lower.Contains("connection reset")
            || lower.Contains("broken pipe")
            || lower.Contains("eof"))
            return new(CameraStreamFailureKind.Transient, TransientText, raw);

        var suffix = detail.Length == 0 ? $"HTTP {status}" : $"HTTP {status}：{detail}";
        return new(CameraStreamFailureKind.Other, $"画面源报错（{suffix}）。", raw);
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
