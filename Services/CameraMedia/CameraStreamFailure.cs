// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Net.Http;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>根据这次取流请求返回的错误定位失败阶段。</summary>
public enum CameraStreamFaultKind
{
    /// <summary>当前请求没有返回明确的失败原因。</summary>
    None,

    /// <summary>鉴权 / 云端接口报错：登录态过期，或取流组件版本落后于摄像机的新协议。</summary>
    Auth,

    /// <summary>本地 TCP / UDP 地址不可达或端口拒绝连接。</summary>
    NoPort,

    /// <summary>摄像机没有回包，或握手中途断开。</summary>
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

    /// <summary>会话已经建到摄像机，它却没往里推流：电池机在休眠，或另一路客户端把会话占着。</summary>
    NoMedia,

    /// <summary>这台设备的旧版通道只会在同一个局域网里应答。</summary>
    LocalOnly,

    /// <summary>米家开流请求返回通用的 RPC 错误，没有给出登录或权限错误码。</summary>
    RpcRejected,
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
        "连不上摄像机，请确认设备在线。如果米家 App 正在播放这台摄像机，请关闭画面后重试。";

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

    // 本机 HTTP 服务尚未就绪时，同一路可以补登记重试，改摄像机的传输线路没有帮助。
    private bool SourceUnavailable { get; init; }
    private bool SourceRequestInterrupted { get; init; }
    private bool AuthRejected { get; init; }
    internal CameraStreamFaultKind Fault => AuthRejected ? CameraStreamFaultKind.Auth : GuessFault(Raw);
    internal bool CanRetryBatteryRpc => Fault == CameraStreamFaultKind.RpcRejected;
    // 刚唤醒时视频主机可能还没向服务器报到。单纯没有中继节点则继续原有换路逻辑。
    internal bool CanWaitForBatteryWake => CanRetryBatteryRpc
        || (Fault == CameraStreamFaultKind.CloudOffline && Raw.Contains("no device at servers", StringComparison.OrdinalIgnoreCase));
    internal bool IsV6Legacy => !AuthRejected && Raw?.Contains("xiaomi/legacy: v6 ", StringComparison.OrdinalIgnoreCase) == true;
    internal bool V6AddressFailure => IsV6Legacy && (Raw.Contains("v6 connect:", StringComparison.OrdinalIgnoreCase)
        || Raw.Contains("v6 requires LAN", StringComparison.OrdinalIgnoreCase));

    // HTTP 读取中断也可能只是摄像机没回包。仅在画面源已换端口或已退出时才据此补登记。
    internal bool CanRefreshSource(bool endpointChanged)
        => Kind == CameraStreamFailureKind.StreamMissing || SourceUnavailable
            || (endpointChanged && SourceRequestInterrupted);

    /// <summary>只有摄像机传输失败才尝试换路。云端鉴权和本机画面源是所有线路共用的。</summary>
    internal bool CanSwitchFromLan => Retryable && !SourceUnavailable && GuessFault(Raw) is
        CameraStreamFaultKind.None or CameraStreamFaultKind.NoPort or CameraStreamFaultKind.NoReply
        or CameraStreamFaultKind.ControlSilent or CameraStreamFaultKind.NoMedia or CameraStreamFaultKind.SessionTaken;

    /// <summary>打洞先握手成功后，仍可能在控制或首帧阶段断开，此时还可以单独试一次中继。</summary>
    internal bool CanTryRelay => Retryable && !SourceUnavailable &&
        (CanSwitchFromLan || GuessFault(Raw) is CameraStreamFaultKind.PunchTimeout or CameraStreamFaultKind.Remote)
        && !Raw.Contains("relay: no candidates", StringComparison.OrdinalIgnoreCase);

    internal bool CanRecoverOnNetworkChange => V6AddressFailure || CanSwitchFromLan || CanTryRelay || Fault is
        CameraStreamFaultKind.CloudOffline or CameraStreamFaultKind.CloudNoServers or CameraStreamFaultKind.CloudBlocked;

    /// <summary>已经接通却没视频时才值得换档。握手超时、音轨失败和缓冲积压都不说明清晰度有误。</summary>
    internal bool CanTryAnotherQuality => Kind == CameraStreamFailureKind.FirstFrame;

    /// <summary>把 HTTP 状态码和画面源的响应体翻成一句用户能照着做的话。</summary>
    public static CameraStreamFailure Classify(int status, string body)
    {
        var raw = (body ?? "").Trim();

        // 画面源的报错统一带 "streams: " 前缀，界面上不留
        var detail = raw.StartsWith("streams: ", StringComparison.Ordinal) ? raw["streams: ".Length..] : raw;
        // Windows 的错误原因常跟在一长串地址后面，打洞和中继的结果也可能合并到同一行。
        // 匹配完整响应，只有展示给用户的片段才截断。
        var lower = detail.ToLowerInvariant();

        if (status is 401 or 403 || IsAuthFailure(lower))
            return new CameraStreamFailure(CameraStreamFailureKind.Other, "摄像机验证失败，请检查米家账号和设备权限。", raw)
                { AuthRejected = true };

        if (lower.Contains("rpc response code error"))
            return new(CameraStreamFailureKind.Other, "米家没有接受本次开流请求。", raw);

        // 老固件协商到 TUTK 后单独报告失败阶段，避免把开流错误误报为编码不兼容。
        if (lower.Contains("xiaomi/legacy: v6 "))
        {
            if (lower.Contains("v6 requires lan"))
                return new(CameraStreamFailureKind.Other, "这台摄像机的旧版直播需要电脑和摄像机在同一局域网。", raw);
            if (lower.Contains("v6 missing authorization"))
                return new(CameraStreamFailureKind.Other, "未取得这台摄像机的播放授权，请在米家中确认观看权限。", raw);
            if (lower.Contains("v6 unsupported sd playback"))
                return new(CameraStreamFailureKind.Unsupported, "这台摄像机的旧版连接暂不支持 SD 卡回看。", raw);
            var message = lower.Contains("v6 connect:")
                ? "未连上这台摄像机，请确认电脑和摄像机在同一局域网。"
                : "这台摄像机的旧版连接没有传回可播放的画面，请在米家中确认能否观看。";
            var retry = lower.Contains("timeout") || lower.Contains("eof") || IsUnreachable(lower);
            return new(retry ? CameraStreamFailureKind.Transient : CameraStreamFailureKind.Other, message, raw);
        }

        if (lower.Contains("no audio"))
            return new(CameraStreamFailureKind.AudioProbe,
                "摄像机的声音通道一直没就绪，画面就一起放弃了。再点一次「打开实时画面」；反复这样说明它的音频拖住了画面。",
                raw);

        if (lower.Contains("probe: no video") || lower.Contains("probe: i/o timeout")
            || lower.Contains("probe: cs2: read udp") && lower.Contains("timeout")
            || lower.Contains("read media") && lower.Contains("timeout"))
            return new(CameraStreamFailureKind.FirstFrame, FirstFrameText, raw);

        if (lower.Contains("stream not found") || lower.Contains("no stream"))
            return new(CameraStreamFailureKind.StreamMissing,
                "程序里没有这台摄像机的画面配置（设备列表刚刷新过就会这样）。退出设备详情再进来重试。",
                raw);

        // 画面源自己没加载起来（刚升级完、重启时正好在改写配置）会回 "unsupported scheme"，
        // 不是机型不支持：这种重试一次多半就好，别让用户被告知「机型不支持」。
        if (lower.Contains("unsupported scheme"))
            return new(CameraStreamFailureKind.Transient,
                "内置画面源没有正常启动（刚升级完常见）。再点一次打开；还这样就重启一下程序。", raw)
                { SourceUnavailable = true };

        if (lower.Contains("unknown model") || lower.Contains("unsupported model"))
            return new(CameraStreamFailureKind.Unsupported, "当前播放组件暂不支持这款摄像机。", raw);

        if (lower.Contains("unsupported"))
            return new(CameraStreamFailureKind.Unsupported,
                "这台摄像机的画面格式还不在支持范围内。", raw);

        // TUTK 远程通道的目录 / 打洞 / 中继失败：网络侧握手，再试或换线路有机会通。
        if (lower.Contains("tutk: remote"))
        {
            if (lower.Contains("invalid uid"))
                return new(CameraStreamFailureKind.Other, "这台摄像机的远程连接标识不受支持。", raw);
            if (lower.Contains("denied") || lower.Contains("asleep") || lower.Contains("offline"))
                return new(CameraStreamFailureKind.Other, "摄像机暂时拒绝了这次远程连接，请先在米家 App 确认能否观看。", raw);
            return new(CameraStreamFailureKind.Transient, TransientText, raw);
        }

        if (IsUnreachable(lower) || IsRelayHandshakeFailure(lower)
            || lower.Contains("cs2: closed by camera")
            || lower.Contains("pop buffer is full")
            || lower.Contains("timed out")
            || lower.Contains("timeout")
            // 云端接口自己超时 / 连接被掐：再问一次往往就回来了，不能一次就当设备不在线
            || lower.Contains("deadline exceeded")
            || lower.Contains("wsarecv")
            || lower.Contains("wsasend")
            // 控制通道 0x100 没等到应答：多数是链路抖动 / 中继还没把设备带进来，
            // 再握一次往往就好，不能当成配置错误直接放弃。
            || lower.Contains("can't send command")
            || lower.Contains("forcibly closed")
            || lower.Contains("connection reset")
            || lower.Contains("broken pipe")
            || lower.Contains("eof"))
            return new(CameraStreamFailureKind.Transient, TransientText, raw);

        if (detail.Length > 120) detail = detail[..120];
        var suffix = detail.Length == 0 ? $"HTTP {status}" : $"HTTP {status}：{detail}";
        return new(CameraStreamFailureKind.Other, $"画面源报错（{suffix}）。", raw);
    }

    private static bool IsAuthFailure(string text) =>
        text.Contains("rpc handshake")
        || text.Contains("auth error") || text.Contains("auth:") || text.Contains("unauthorized")
        || text.Contains("invalid token") || text.Contains("token expired") || text.Contains("forbidden")
        || text.Contains("rpc response code error") && text.Contains("permission denied");

    private static bool IsUnreachable(string text) =>
        text.Contains("connection refused") || text.Contains("actively refused")
        || text.Contains("unreachable") || text.Contains("no route to host")
        || text.Contains("network is down") || text.Contains("host is down")
        || text.Contains("connectex:") || text.Contains("wsaeconnrefused")
        || text.Contains("wsaenetunreach") || text.Contains("wsaehostunreach")
        || text.Contains("无法访问的主机") || text.Contains("无法访问的网络") || text.Contains("积极拒绝");

    private static bool IsRelayHandshakeFailure(string text) =>
        text.Contains("relay: no hello ack") || text.Contains("relay: no session port")
        || text.Contains("relay: camera did not join");

    /// <summary>
    /// 从一段报文里认出断在哪一段。画面源把失败原因塞在 HTTP 响应体里，
    /// 「这次失败」的原文比日志文件更可靠——日志文件里可能还留着别的设备的旧报错。
    /// 认不出返回 None。
    /// </summary>
    public static CameraStreamFaultKind GuessFault(string? text)
    {
        if (string.IsNullOrEmpty(text)) return CameraStreamFaultKind.None;
        var lower = text.ToLowerInvariant();

        if (IsAuthFailure(lower)) return CameraStreamFaultKind.Auth;
        if (lower.Contains("rpc response code error")) return CameraStreamFaultKind.RpcRejected;

        // 取密钥、信令或登录请求里的 dial tcp 等错误，不能归给摄像机的局域网地址。
        if (lower.Contains("miss_get_vendor") || lower.Contains("api.io.mi.com")
            || lower.Contains("account.xiaomi.com") || lower.Contains("/device/devicepass"))
            return CameraStreamFaultKind.CloudBlocked;

        // TUTK 远程：目录、会合、打洞、中继各自失败原因不同，不能一律算成只支持局域网。
        if (lower.Contains("tutk: remote"))
        {
            if (lower.Contains("punch timeout")) return CameraStreamFaultKind.PunchTimeout;
            if (lower.Contains("directory timeout")) return CameraStreamFaultKind.CloudBlocked;
            if (lower.Contains("offline") || lower.Contains("asleep")) return CameraStreamFaultKind.CloudOffline;
            return CameraStreamFaultKind.Remote;
        }

        // 老固件（TUTK / legacy）只在局域网里应答：外网无论打洞还是中继都到不了它；
        // TUTK 远程已在上方单独分流，其余 tutk: 报错仍按局域网通道处理，不触发换路。
        if (lower.Contains("tutk:") || lower.Contains("xiaomi/legacy") ||
            lower.Contains("legacy: ") || lower.Contains("vendor=tutk"))
            return CameraStreamFaultKind.LocalOnly;

        // 会话已经建到摄像机，它却没往里推流：电池机在休眠，或另一路客户端占着会话。
        // 这几句都出现在「链路已经通了」之后，不能当成网络连不上。
        if (lower.Contains("read media") || lower.Contains("probe: i/o timeout") ||
            lower.Contains("probe: cs2: read udp") && lower.Contains("timeout") ||
            lower.Contains("probe: no video") || lower.Contains("pop buffer is full"))
            return CameraStreamFaultKind.NoMedia;

        // 打洞超时是「云里认得设备、两边没打穿」，比中继没有候选更能说明设备本身在线
        if (lower.Contains("punch timeout"))
            return CameraStreamFaultKind.PunchTimeout;

        // 先认最具体的那几句：它们都含 "cs2"，放到后面会被笼统归成「打洞没成」，
        // 而处置完全不一样——设备没连上云、本机连不上云、打洞失败、会话被抢。
        if (lower.Contains("no device at servers") || lower.Contains("relay: no candidates"))
            return CameraStreamFaultKind.CloudOffline;
        if (lower.Contains("can't send command"))
            return CameraStreamFaultKind.ControlSilent;
        if (lower.Contains("cloud: tcp dial") || lower.Contains("no servers answered"))
            return CameraStreamFaultKind.CloudBlocked;
        if (lower.Contains("no p2p servers") || lower.Contains("no servers resolved")
            || lower.Contains("no p2p_servers") || lower.Contains("bad p2p_id")
            || lower.Contains("no usable servers") || lower.Contains("relay: no servers") || lower.Contains("relay: bad p2p servers")
            || lower.Contains("relay-media did not answer"))
            return CameraStreamFaultKind.CloudNoServers;
        if (lower.Contains("closed by camera") || lower.Contains("unexpected channel"))
            return CameraStreamFaultKind.SessionTaken;
        if (IsRelayHandshakeFailure(lower) || lower.Contains("cs2: cloud: read:"))
            return CameraStreamFaultKind.Remote;
        if (IsUnreachable(lower) || lower.Contains("dial tcp"))
            return CameraStreamFaultKind.NoPort;
        if (lower.Contains("i/o timeout") || lower.Contains("forcibly closed") ||
            lower.Contains("connection reset") || lower.Contains("broken pipe") || lower.Contains("eof"))
            return CameraStreamFaultKind.NoReply;

        return CameraStreamFaultKind.None;
    }

    /// <summary>连接层面的异常（请求发不出去、等回应超时）也归到值得重试的一类。</summary>
    public static CameraStreamFailure FromException(Exception ex)
    {
        var message = ex.GetBaseException().Message;
        var lower = message.ToLowerInvariant();
        // 本地 HTTP 超时在中文系统上常只剩「已中止 I/O 操作」，不能依赖英文异常文本。
        // 主动停止由调用方按取消标志单独处理。
        if (ex is OperationCanceledException or TimeoutException or IOException
            || ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded }
            || lower.Contains("timeout") || lower.Contains("timed out") || lower.Contains("canceled")
            || lower.Contains("response ended prematurely") || lower.Contains("unexpected end of")
            || lower.Contains("wsarecv"))
            return new(CameraStreamFailureKind.Transient, TransientText, message)
            {
                SourceUnavailable = ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError },
                SourceRequestInterrupted = ex is OperationCanceledException or TimeoutException or IOException
                    or HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded },
            };

        return new(CameraStreamFailureKind.Other, $"读取画面流失败：{message}", message);
    }
}
