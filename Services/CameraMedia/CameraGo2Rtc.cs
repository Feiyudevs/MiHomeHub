// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 内置的本地画面源（go2rtc，MIT）。
///
/// 摄像头只肯把画面交给带小米 P2P 握手的一方，米家云端接口里没有视频数据，
/// 所以这里随程序带一份 go2rtc 做协议栈：首次用到时从程序资源里释放到数据目录，
/// 按当前账号和一个随机本机端口生成配置，起一个隐藏进程，用完即退。
/// 用户机器上不需要预装任何东西。
/// </summary>
public static class CameraGo2Rtc
{
    /// <summary>
    /// 内嵌的画面源资源名：各平台都是带音频补丁的本地构建，macOS 按芯片挑 Intel / Apple 芯片那一份。
    /// </summary>
    private static string ResourceName
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return "MiHomeHub.camera.go2rtc.exe";
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "MiHomeHub.camera.go2rtc.macos-arm64"
                : "MiHomeHub.camera.go2rtc.macos-amd64";
        }
    }

    /// <summary>释放到数据目录的文件名：Windows 要 .exe 后缀，macOS 不能带后缀才能直接执行。</summary>
    private static string ExeName => OperatingSystem.IsMacOS() ? "go2rtc" : "go2rtc.exe";

    // 只连本机画面源。系统 HTTP 代理不应参与流的登记、替换与健康检查。
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly HttpClient HttpPlayback = new(new HttpClientHandler { UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly object Gate = new();
    private static Process? _process;
    private static int _apiPort;
    private static int _rtspPort;
    private static string _baseUrl = "";
    private static bool _exitHooked;
    private static IntPtr _job;

    /// <summary>要写进画面源配置的摄像头：did → 型号 / 局域网地址。</summary>
    private static readonly Dictionary<string, StreamEntry> Streams = new(StringComparer.Ordinal);

    /// <summary>
    /// 当前进程的配置里已经有哪些流、各自写的是哪条源地址（流名 → 源地址）。
    /// 设备换了局域网地址或自动切换线路时，就地更新这一路。
    /// </summary>
    private static readonly Dictionary<string, string> Configured = new(StringComparer.Ordinal);

    /// <summary>画面源当前用来握手的账号 id，换档时要重写这一路的源地址。</summary>
    private static string _uid = "";

    // 历史最佳与本次实测分开，重开画面时不能拿旧的尺寸给本次连接定稿。
    private static readonly Dictionary<string, CameraQualitySample> Quality = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, CameraQualitySample> QualityByModel = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, CameraQualitySession> LiveQuality = new(StringComparer.Ordinal);
    private static Dictionary<string, string[]>? _profileQualities;
    private static bool _qualityLoaded;

    private sealed record StreamEntry
    {
        public string Model { get; init; } = "";
        public string Ip { get; init; } = "";
        /// <summary>这一路对应的设备 did：流名可能带镜头后缀，源地址里的 did 仍要写设备自己的。</summary>
        public string Did { get; init; } = "";
        /// <summary>室内机转发（mwc11 电池摄像机接在 mwc10 室内机后面）：源地址里的 did / model 用室内机的。</summary>
        public string RelayDid { get; init; } = "";
        /// <summary>室内机的型号（见 <see cref="RelayDid"/>）；为空表示不走室内机转发。</summary>
        public string RelayModel { get; init; } = "";
        /// <summary>室内机转发时源地址上要带的 subdid（摄像机自己的 did）。</summary>
        public string SubDid { get; init; } = "";
        /// <summary>这一路是双摄设备的第二颗镜头（源地址带 channel=2）。</summary>
        public bool Second { get; init; }
        /// <summary>
        /// 大屏拆两格时的主镜头那一路：固定播第一颗镜头，不跟设备的全局镜头选择。
        /// 流名单独带 -lens1 后缀，和单路播放的流互不打扰。
        /// </summary>
        public bool PinnedFirst { get; init; }
        /// <summary>
        /// 固定播第二颗镜头、但保留正常声音设置的一路（桌面监控卡各自选镜头时用）。
        /// 和大屏拆两格的副格（<see cref="Second"/>，关掉音轨）分开命名，互不覆盖。
        /// </summary>
        public bool PinnedSecond { get; init; }
        /// <summary>摄像头只有视频轨（大多数触屏音箱），配置里要带 audio=0。</summary>
        public bool VideoOnly { get; init; }
        /// <summary>家庭屏 6 这类设备：画面源要先主动发 cmdAudioStart，音轨才会出来。</summary>
        public bool StartAudio { get; init; }
        /// <summary>这一路要不要按实测画面择优码流档位（真摄像机 / 猫眼 / 可视门铃才需要）。</summary>
        public bool QualityProbe { get; init; }
        /// <summary>电池供电（电池摄像机、门锁猫眼）：唤醒一次很贵，择优只试前三档就收尾。</summary>
        public bool Battery { get; init; }
    }

    /// <summary>
    /// 画面源里的流名：单路播放用设备 did；大屏拆两格时两颗镜头各占一路，主镜头带 -lens1、第二颗带 -lens2，
    /// 各自固定在自己那颗镜头上，互不影响，也不跟设备全局的镜头选择打架。
    /// </summary>
    public static string StreamName(string did, bool second, bool pinnedFirst = false, bool pinnedSecond = false)
        => second ? did + SecondSuffix
            : pinnedFirst ? did + FirstSuffix
            : pinnedSecond ? did + SecondAudioSuffix
            : did;

    /// <summary>这一路流在画面源里的名字（拆两格/桌面卡固定镜头各自带后缀）。</summary>
    private static string EntryName(StreamEntry entry) =>
        StreamName(entry.Did, entry.Second, entry.PinnedFirst, entry.PinnedSecond);

    /// <summary>SD 回看专用流名：和实时流分开，切时间时只换这一路，不碰直播配置。</summary>
    public static string PlaybackStreamName(string did) => did + "-sd";

    /// <summary>
    /// 挂在画面源上的 SD 回看流：流名 → 这一路的回放参数与当前通道。
    /// 回看流不进实时流的 Streams（那里会写进配置），
    /// 但失败后要和实时流一样能改走云端：新固件的摄像机在局域网里对直连握手一声不吭，
    /// 端口只有云端问得到，回看写死直连就会一直拉不出来。
    /// </summary>
    private sealed record PlaybackEntry
    {
        public string Did { get; init; } = "";
        public string Ip { get; init; } = "";
        public string Model { get; init; } = "";
        public long StartUnix { get; init; }
        public int Speed { get; init; } = 1;
        public int Channel { get; init; }
        public bool WithAudio { get; init; }
        public required CameraLiveRoute Route { get; init; }
    }

    private static readonly Dictionary<string, PlaybackEntry> Playbacks = new(StringComparer.Ordinal);

    /// <summary>回看那一流的源地址：局域网直连，或（直连握不上手时）走云端信令。</summary>
    private static string PlaybackUrl(PlaybackEntry entry, string uid)
    {
        var sb = new StringBuilder();
        sb.Append("xiaomi://").Append(uid).Append(":cn@").Append(entry.Ip)
            .Append("?did=").Append(entry.Did)
            .Append("&model=").Append(entry.Model)
            .Append("&playback=").Append(entry.StartUnix)
            .Append("&speed=").Append(Math.Clamp(entry.Speed, 1, 16))
            .Append("&channel=").Append(entry.Channel);
        // 只有视频：高倍速下设备不一定推音频，画面源等音轨会报 no audio 把整条流一起废掉。
        // 正常倍速观看时保留音频，声音由 RTSP 那条路单独接（mp4 里只有视频轨）。
        if (!entry.WithAudio) sb.Append("&audio=0");
        sb.Append(entry.Route.Query());
        return sb.ToString();
    }

    /// <summary>重新登记和接播前都要校验，旧会话不能越过开启后的局域网限制。</summary>
    private static bool CanPlay(PlaybackEntry playback)
        => !AppSettingsStore.CameraLanOnly || (playback.Route.IsLocal() && OnSameLan(playback.Ip));

    private static bool ReplacePlaybackLocked(PlaybackEntry entry, string src)
    {
        if (!CanPlay(entry)) return false;
        return CameraStreamRegistration.PutAsync(Http, _baseUrl, PlaybackStreamName(entry.Did), src, null, default)
            .GetAwaiter().GetResult() != null;
    }

    /// <summary>
    /// 开一路 SD 回看：先确保画面源进程在跑，再摘掉这台的实时流（摄像机只允许一条会话），
    /// 最后把 playback=&lt;起始秒&gt; 的源挂到独立流名上。返回的 streamName 直接给解码器用。
    /// <paramref name="withAudio"/> 为 true 时让画面源把回放的音轨一起接出来（正常倍速观看用）；
    /// 高倍速导出时设备不推音频，必须关掉，否则画面源等音轨超时会把整条流一起废掉。
    /// </summary>
    public static async Task<(bool ok, string streamName, string baseUrl, string error)> StartPlaybackAsync(
        MijiaDevice device, long startUnix, int speed, int channel = 0, CancellationToken ct = default,
        bool withAudio = false)
    {
        if (!device.IsCamera || string.IsNullOrEmpty(device.Did))
            return (false, "", "", "这台不是摄像头，不能回看。");
        if (startUnix <= 0)
            return (false, "", "", "回看时间无效。");

        var ensure = await EnsureAsync(device, ct).ConfigureAwait(false);
        if (!ensure.ok) return (false, "", ensure.baseUrl, ensure.error);

        var liveName = StreamName(device.Did, false);
        var name = PlaybackStreamName(device.Did);
        const string changed = "画面连接已切换，请重新打开回看。";
        lock (Gate)
        {
            if (_baseUrl != ensure.baseUrl) return (false, "", "", changed);
            // 直播和回看共用摄像机的会话配额，先释放直播。
            ResetStream(liveName);
        }
        await Task.Delay(250, ct).ConfigureAwait(false);

        PlaybackEntry playback;
        string src;
        lock (Gate)
        {
            // 等待期间网络、登录账号或传输限制可能变化。按当前设备和设置重新选路。
            if (_baseUrl != ensure.baseUrl || _uid.Length == 0 || !Streams.TryGetValue(liveName, out var entry))
                return (false, "", "", changed);
            var route = ChooseRouteLocked(liveName, entry.Did, entry.Ip);
            if (route == null) return (false, "", "", LocalNetworkRequired);
            playback = new PlaybackEntry
            {
                Did = device.Did, Ip = entry.Ip, Model = entry.Model,
                StartUnix = startUnix, Speed = speed, Channel = channel,
                WithAudio = withAudio, Route = route.Value,
            };
            src = PlaybackUrl(playback, _uid);
            Playbacks[name] = playback;
        }

        var started = false;
        try
        {
            var result = await CameraStreamRegistration.PutAsync(HttpPlayback, ensure.baseUrl, name, src, null, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (_baseUrl != ensure.baseUrl || !ReferenceEquals(Playbacks.GetValueOrDefault(name), playback))
                    return (false, "", "", changed);
                if (!CanPlay(playback)) return (false, "", "", LocalNetworkRequired);
                if (result == null) return (false, "", ensure.baseUrl, "回看连接失败，请稍后重试。");
                started = true;
                return (true, name, ensure.baseUrl, "");
            }
        }
        finally
        {
            if (!started)
            {
                lock (Gate)
                {
                    if (ReferenceEquals(Playbacks.GetValueOrDefault(name), playback)) Playbacks.Remove(name);
                }
            }
        }
    }

    /// <summary>
    /// 收起这台的 SD 回看流；实时流下次打开画面时会自己补回来。
    /// 异步：画面源被杀 / 卡住时这一下最坏要等 HttpPlayback 的 15 秒超时，
    /// 同步等会把调用方的界面一起冻住（关回放窗时最容易被撞上）。
    /// </summary>
    public static async Task StopPlaybackAsync(string did)
    {
        if (string.IsNullOrEmpty(did)) return;
        var name = PlaybackStreamName(did);
        string baseUrl;
        lock (Gate)
        {
            // 这一路不再挂着：留着参数只会让下一次失败后按旧参数换通道
            Playbacks.Remove(name);
            baseUrl = _baseUrl;
        }
        if (baseUrl.Length == 0) return;
        try
        {
            using var resp = await HttpPlayback.DeleteAsync(
                $"{baseUrl}/api/streams?src={Uri.EscapeDataString(name)}").ConfigureAwait(false);
        }
        catch
        {
            // 画面源已经退出时删不掉也没关系
        }
    }

    /// <summary>
    /// 在正在播的那条 P2P 会话里直接换到下一段录像：会话、MP4 取流、音轨都不重开，
    /// 播放器接着读就是下一段（摄像机只认一条会话，另开一条会把当前这段挤掉）。
    /// 画面源没有这个接口（旧版内置 exe、macOS 那份）或这会儿没在播，返回 false，调用方整段重开。
    /// </summary>
    public static async Task<bool> ContinuePlaybackAsync(string did, long startUnix, int speed,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(did) || startUnix <= 0) return false;
        string baseUrl;
        lock (Gate)
        {
            if (!Playbacks.TryGetValue(PlaybackStreamName(did), out var playback) || !CanPlay(playback))
                return false;
            baseUrl = _baseUrl;
        }
        if (baseUrl.Length == 0) return false;

        var url = $"{baseUrl}/api/xiaomi/sdnext?src={Uri.EscapeDataString(PlaybackStreamName(did))}" +
                  $"&start={startUnix}&speed={Math.Clamp(speed, 1, 16)}&channel=0";
        try
        {
            using var resp = await HttpPlayback.GetAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 画面源没起来 / 端口变了：交给整段重开
            return false;
        }
    }

    /// <summary>第二颗镜头的流名后缀。设备 did 是数字串，不会撞上这个后缀。</summary>
    private const string SecondSuffix = "-lens2";
    /// <summary>大屏拆两格时主镜头那一路的后缀：固定第一颗镜头。</summary>
    private const string FirstSuffix = "-lens1";
    /// <summary>固定第二颗镜头、保留声音的那一路（桌面监控卡）：和拆两格关音的副格分开。</summary>
    private const string SecondAudioSuffix = "-lens2a";

    /// <summary>
    /// 这台摄像头的声音在当前机器上能不能接上。
    /// x6a（家庭屏 6）这类设备要靠画面源主动发 cmdAudioStart 才会出音轨。
    /// Windows / macOS 两个平台内置的都是打过这条补丁的本地构建（见 Assets/camera），所以都能接。
    /// </summary>
    public static bool AudioAvailableFor(MijiaDevice device) => true;

    /// <summary>内置版本号，改资源时同步改这里，旧 exe 会被替换。</summary>
    private static readonly string Version = OperatingSystem.IsMacOS()
        ? "1.9.15-x6a-audio2-talk3-cloud12-zoom1-v6lan1-ptzaim1-hub1"
        : "1.9.15-x6a-audio1-ptz1-talk3-sd4-cloud16-zoom1-v6lan1-ptzaim1-hub1-min3";

    private static string VersionStamp => Version;

    /// <summary>两个平台的内置构建都带「主动开麦」补丁。</summary>
    private static bool AudioStartSupported => true;

    public static string BaseUrl
    {
        get { lock (Gate) return _baseUrl; }
    }

    /// <summary>取流组件在数据目录里的位置：放行防火墙时要指名这个文件。</summary>
    public static string ExePath => Path.Combine(AppPaths.Dir, "camera", ExeName);


    /// <summary>声音走 RTSP 那条路：只有它带音频轨（mp4 里只有视频）。</summary>
    public static string RtspUrl
    {
        get { lock (Gate) return _rtspPort > 0 ? $"rtsp://127.0.0.1:{_rtspPort}" : ""; }
    }

    /// <summary>
    /// 这台的实时画面是不是在局域网里直连传输：看画面源对它的那一路实际连的是哪个地址。
    /// 流跑起来时接口给的是媒体真正的对端（remote_addr）：内网地址就是直连，外网才是走了云端。
    /// 源地址里带 p2p=cloud 只说明握手问了云端，不代表画面出了内网——同一内网里
    /// 云端只帮忙问一句端口，画面照样直连，这种要算局域网。
    /// 查不到这一路（没在播）按不是。
    /// </summary>
    public static async Task<bool> IsLanAsync(string did, string? localIp, bool second = false,
        CancellationToken ct = default, bool pinnedFirst = false, bool pinnedSecond = false)
    {
        if (string.IsNullOrEmpty(did)) return false;
        var name = StreamName(did, second, pinnedFirst, pinnedSecond);

        var baseUrl = BaseUrl;
        if (baseUrl.Length > 0)
        {
            var observed = await ObservedRouteAsync(did, localIp, second, ct, pinnedFirst, pinnedSecond)
                .ConfigureAwait(false);
            if (observed is { } route) return route.IsLocal();
            if (ct.IsCancellationRequested) return false;
        }

        // 动态登记未必已写回磁盘。使用准确的流名，避免把同一设备另一颗镜头的线路当成当前线路。
        lock (Gate)
            return _baseUrl == baseUrl && Configured.TryGetValue(name, out var source)
                   && IsLanTarget(source, localIp);
    }

    /// <summary>
    /// 这一路实际出画面的线路（局域网 / 打洞 / 中继）：优先看画面源对它的那一路真实协议与对端地址。
    /// 源地址里带 p2p=cloud 只说明握手问了云端，不代表画面出了内网——同一内网里云端只帮忙问一句端口，
    /// 画面照样直连，所以必须看 remote_addr / protocol 才能知道最后是哪条路赢了。
    /// </summary>
    internal static async Task<CameraLiveRoute?> ObservedRouteAsync(string did, string? localIp, bool second = false,
        CancellationToken ct = default, bool pinnedFirst = false, bool pinnedSecond = false)
    {
        if (string.IsNullOrEmpty(did)) return null;
        var name = StreamName(did, second, pinnedFirst, pinnedSecond);
        var baseUrl = BaseUrl;
        if (baseUrl.Length == 0) return null;
        try
        {
            using var resp = await Http.GetAsync($"{baseUrl}/api/streams?src={Uri.EscapeDataString(name)}", ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("producers", out var producers)
                || producers.ValueKind != JsonValueKind.Array) return null;

            foreach (var producer in producers.EnumerateArray())
            {
                if (producer.ValueKind != JsonValueKind.Object) continue;
                var protocol = producer.TryGetProperty("protocol", out var proto)
                               && proto.ValueKind == JsonValueKind.String ? proto.GetString() ?? "" : "";
                // 中继连接的协议名固定是 cs2+relay：打洞+中继同时跑时靠它区分谁赢了。
                if (protocol.Contains("relay", StringComparison.OrdinalIgnoreCase)) return CameraLiveRoute.Relay;

                if (producer.TryGetProperty("remote_addr", out var remote)
                    && remote.ValueKind == JsonValueKind.String
                    && remote.GetString() is { Length: > 0 } peer && TryPeerIp(peer, out var peerIp))
                    return IsLanAddress(peerIp, localIp) ? CameraLiveRoute.QuickLan : CameraLiveRoute.Punch;

                if (!producer.TryGetProperty("url", out var url)) continue;
                var target = url.GetString() ?? "";
                if (target.Contains("&p2p=relay", StringComparison.OrdinalIgnoreCase)) return CameraLiveRoute.Relay;
                return IsLanTarget(target, localIp) ? CameraLiveRoute.QuickLan : CameraLiveRoute.Punch;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 超时按「接口没给答案」处理
        }
        catch
        {
            // 接口没给答案时调用方自行决定怎么处理
        }
        return null;
    }

    /// <summary>xiaomi://uid:token@192.168.31.254?did=… → 取 host，内网地址（和设备自己报的局域网地址一致）才算局域网。
    /// 只在流还没跑起来、接口没给对端地址时用：源地址带 p2p=cloud 是云端信令，主机名只是占位。</summary>
    internal static bool IsLanTarget(string url, string? localIp)
    {
        if (url.Contains("p2p=cloud", StringComparison.OrdinalIgnoreCase)
            || url.Contains("p2p=relay", StringComparison.OrdinalIgnoreCase)) return false;
        var at = url.IndexOf('@');
        var host = at >= 0 ? url[(at + 1)..] : "";
        if (host.Length == 0)
        {
            var scheme = url.IndexOf("//", StringComparison.Ordinal);
            if (scheme < 0) return false;
            host = url[(scheme + 2)..];
        }
        var cut = host.IndexOfAny(new[] { '?', '/', ':' });
        if (cut >= 0) host = host[..cut];
        if (!IPAddress.TryParse(host, out var ip)) return false;
        return IsLanAddress(ip, localIp);
    }

    /// <summary>「192.168.31.254:10926」这种对端地址里取 IP（端口与 IPv6 的 %scope 都去掉）。</summary>
    internal static bool TryPeerIp(string addr, out IPAddress ip)
    {
        var pct = addr.IndexOf('%');
        var text = (pct >= 0 ? addr[..pct] : addr).Trim();
        if (IPAddress.TryParse(text.Trim('[', ']'), out var direct) && direct != null)
        {
            ip = direct;
            return true;
        }
        var at = text.LastIndexOf(':');
        if (at <= 0)
        {
            ip = IPAddress.None;
            return false;
        }
        var parsed = IPAddress.TryParse(text[..at].Trim('[', ']'), out var address);
        ip = address ?? IPAddress.None;
        return parsed;
    }

    /// <summary>这个地址是不是就在本机这一侧的网络里：摄像机自己的地址，或内网私有地址。
    /// 代理 / VPN 的 TUN 假地址（198.18/15）不算——它和摄像机根本不在一个网里。</summary>
    internal static bool IsLanAddress(IPAddress ip, string? cameraIp)
    {
        if (!string.IsNullOrEmpty(cameraIp) && ip.ToString() == cameraIp) return true;
        if (IPAddress.IsLoopback(ip)) return false;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static bool IsRunning
    {
        get
        {
            lock (Gate)
            {
                try { return _process is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    /// <summary>
    /// 先把候选摄像头登记进配置清单（只记，不起进程）：
    /// 之后无论桌面卡先播还是详情页先播，都能一次带上所有流，
    /// 不会因为「这台不在配置里」把正在播的那一路重启掉。
    /// </summary>
    public static void Prime(IEnumerable<MijiaDevice> cameras)
    {
        lock (Gate)
        {
            foreach (var c in cameras)
            {
                if (string.IsNullOrEmpty(c.Did)) continue;
                // 室内机后挂的电池摄像机自己没有 IP，取流地址要用室内机的
                var hub = CameraHubRelay.ResolveHub(c);
                var ip = hub?.LocalIp ?? c.LocalIp;
                if (string.IsNullOrEmpty(ip)) continue;
                var entry = new StreamEntry
                {
                    Did = c.Did,
                    Model = c.CameraStreamModel,
                    Ip = RecentAddressLocked(c.Did, ip) ?? ip,
                    RelayDid = hub?.Did ?? "",
                    RelayModel = hub?.Model ?? "",
                    SubDid = hub != null ? c.Did : "",
                    VideoOnly = c.IsCameraVideoOnly,
                    StartAudio = c.IsCameraAudioStart,
                    QualityProbe = c.SupportsQualityProbe,
                    Battery = c.IsBatteryCamera,
                };
                Streams[StreamName(c.Did, false)] = entry;
                if (IsDualLens(c))
                {
                    Streams[StreamName(c.Did, true)] = entry with { Second = true };
                    Streams[StreamName(c.Did, false, pinnedFirst: true)] = entry with { PinnedFirst = true };
                    Streams[StreamName(c.Did, false, pinnedSecond: true)] = entry with { PinnedSecond = true };
                }
            }
        }
    }

    /// <summary>这台要不要当双摄处理：大屏手动拆两格 || 双镜头选择 ?? 型号默认（和大屏、切换键同一套判断）。</summary>
    public static bool IsDualLens(MijiaDevice device)
    {
        if (!device.IsCamera) return false;
        if (AppSettingsStore.GetCameraWallSplitChoice(device.Did) == true) return true;
        return AppSettingsStore.GetCameraDualLensChoice(device.Did) ?? device.IsCameraDualLensDefault;
    }

    /// <summary>
    /// 监控大屏上这台要不要拆成两格：用户手动选择 ?? 型号 / 名称默认。
    /// 型号认不全，用户在大屏「布局」里打开「拆成两格」就能让任意一台按双摄铺两路。
    /// </summary>
    public static bool WallSplit(MijiaDevice device)
        => device.IsCamera &&
           (AppSettingsStore.GetCameraWallSplitChoice(device.Did) ?? device.IsCameraDualLensDefault);

    /// <summary>
    /// 确保画面源在跑，并把这台摄像机的流登记进去。返回可直接播放的 api 根地址。
    /// 失败时给出可读原因，界面直接显示。
    /// </summary>
    public static Task<(bool ok, string baseUrl, string error)> EnsureAsync(
        MijiaDevice device, CancellationToken ct = default, bool secondLens = false,
        Action<bool>? onWaking = null, bool pinnedFirst = false, bool pinnedSecond = false)
        => EnsureCoreAsync(device, ct, secondLens, reconnect: false, onWaking: onWaking, pinnedFirst: pinnedFirst,
            pinnedSecond: pinnedSecond);

    /// <summary>重连时重新读取本机端口、补回丢失的登记，并保留仍有其他窗口观看的流。</summary>
    internal static Task<(bool ok, string baseUrl, string error)> EnsureLiveReconnectAsync(
        MijiaDevice device, CancellationToken ct, bool secondLens = false,
        CameraOpenHistory missedFrames = default, Action<bool>? onWaking = null, bool pinnedFirst = false,
        bool pinnedSecond = false)
        => EnsureCoreAsync(device, ct, secondLens, reconnect: true, missedFrames: missedFrames, onWaking: onWaking,
            pinnedFirst: pinnedFirst, pinnedSecond: pinnedSecond);

    /// <summary>提前发起的唤醒可能因流程提前返回而没人 await，标记异常已观察，避免留下未处理异常。</summary>
    private static void ObserveFailure(Task task)
    {
        if (task.IsCompleted) return;
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task<(bool ok, string baseUrl, string error)> EnsureCoreAsync(
        MijiaDevice device, CancellationToken ct, bool secondLens, bool reconnect,
        CameraOpenHistory missedFrames = default, Action<bool>? onWaking = null, bool pinnedFirst = false,
        bool pinnedSecond = false)
    {
        ct.ThrowIfCancellationRequested();
        var host = MijiaAuth.LoadCurrent();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        // 室内机后挂的电池摄像机（mwc11）没有自己的 IP：地址用室内机（mwc10）的
        var hub = CameraHubRelay.ResolveHub(device);
        var ip = hub?.LocalIp ?? device.LocalIp;

        // 这一路刚在别处刷新过地址（局域网地址过期，已经向云端要过新的）：
        // 别再拿设备对象上那份旧的去连，否则下一次打开又打在没人应答的地址上
        string? refreshed;
        lock (Gate) refreshed = RecentAddressLocked(device.Did, ip);
        if (!string.IsNullOrEmpty(refreshed))
        {
            ip = refreshed;
            if (hub != null)
            {
                if (!string.Equals(hub.LocalIp, refreshed, StringComparison.Ordinal)) hub.LocalIp = refreshed;
            }
            else if (!string.Equals(device.LocalIp, refreshed, StringComparison.Ordinal)) device.LocalIp = refreshed;
        }

        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token))
        {
            CameraOpenLog.Write($"缺少米家登录凭证 did={device.Did} 有uid={!string.IsNullOrEmpty(uid)} 有passToken={!string.IsNullOrEmpty(token)}");
            return (false, "", string.IsNullOrEmpty(uid)
                ? "米家未登录：先在设置里扫码登录一次，画面源要用它去局域网握手。"
                : "登录凭证缺少局域网握手信息：请在设置里重新扫码登录一次。");
        }
        if (AppSettingsStore.CameraLanOnly && (!OnSameLan(ip) || ProbeRoute != null))
            return (false, "", LocalNetworkRequired);
        // 外网设备不一定上报本地地址。占位地址只用于拼接 URL，实际地址由云端提供。
        if (string.IsNullOrEmpty(ip)) ip = "0.0.0.0";

        var name = StreamName(device.Did, secondLens, pinnedFirst, pinnedSecond);
        // 门锁猫眼的唤醒不看选路：先把唤醒请求发出去，和画面源启动 / 端口就绪 / 流登记并行，
        // 省得等进程就绪之后才开始等云端受理与设备上线。
        Task<bool>? wakeAhead = null;
        if (!AppSettingsStore.CameraLanOnly && device.IsDoorLockCamera)
        {
            wakeAhead = CameraWake.EnsureAwakeAsync(device, ct, host, onWaking);
            ObserveFailure(wakeAhead);
        }
        string baseUrl;
        bool started;
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (reconnect && Playbacks.ContainsKey(PlaybackStreamName(device.Did)))
                return (false, "", "这台摄像机正在回看，结束回看后可重新播放。");
            Streams[name] = new StreamEntry
            {
                Did = device.Did,
                Second = secondLens,
                PinnedFirst = pinnedFirst,
                PinnedSecond = pinnedSecond && !secondLens && !pinnedFirst,
                Model = device.CameraStreamModel,
                Ip = ip,
                RelayDid = hub?.Did ?? "",
                RelayModel = hub?.Model ?? "",
                SubDid = hub != null ? device.Did : "",
                VideoOnly = device.IsCameraVideoOnly,
                StartAudio = device.IsCameraAudioStart,
                QualityProbe = device.SupportsQualityProbe,
                Battery = device.IsBatteryCamera,
            };

            started = !IsRunning;
            if (started)
            {
                try
                {
                    // 首次同时打开多路时只释放一次程序，其他路等同一个进程就绪。
                    StartProcess(EnsureBinary(), uid, token);
                }
                catch (Exception ex)
                {
                    return (false, "", BinaryErrorText(ex, "启动内置画面源失败"));
                }
            }
            baseUrl = _baseUrl;
        }

        // 先等监听端口就绪再补流。进程已创建不代表已经可以接收 PUT。
        if (!await WaitReadyAsync(baseUrl, ct).ConfigureAwait(false))
        {
            string? tail;
            lock (Gate)
            {
                if (_baseUrl != baseUrl) return (false, baseUrl, "画面源已切换，请重新连接。");
                tail = ProcessStateLocked();
                // 没就绪的进程留着只会让之后每次重试都白等：收掉它，下次重新释放（新端口、新进程）。
                StopLocked();
            }
            CameraOpenLog.Write($"画面源等待就绪超时 {baseUrl} {tail}");
            return (false, baseUrl, "内置画面源没能启动起来：可能被安全软件拦了或端口被占用，稍后重试。");
        }

        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_baseUrl != baseUrl || _uid != uid || !Streams.TryGetValue(name, out var entry))
                return (false, baseUrl, "画面源已切换，请重新连接。");
            if (reconnect && Playbacks.ContainsKey(PlaybackStreamName(device.Did)))
                return (false, "", "这台摄像机正在回看，结束回看后可重新播放。");

            var desired = StreamUrl(entry, uid);
            if (desired == null) return (false, "", LocalNetworkRequired);
            var unchanged = Configured.TryGetValue(name, out var current) && current == desired;
            if (!unchanged || (reconnect && !started))
            {
                // 有参数却没有首帧时，给尚未试过的线路一次机会，不打断其他观看者。
                var switchRoute = unchanged && missedFrames.Last.HasValue && ProbeRoute == null
                    && !AppSettingsStore.CameraLanOnly
                    && missedFrames.ShouldChangeAfterMissingFrame(CameraLiveRouting.FromSource(desired), OnSameLan(entry.Ip));
                if (switchRoute) desired = missedFrames.LastWasRemote
                    ? StreamUrl(entry, uid, localRetry: true)
                    : StreamUrl(entry, uid, forceCloud: true);
                if (desired == null) return (false, "", LocalNetworkRequired);
                // 单路登记失败只影响当前观看者，不能重启其余摄像机共用的画面源。
                if (!ReplaceStreamLocked(entry, desired, reuseActive: unchanged, ct: ct))
                    return (false, baseUrl, "这一路画面暂时没有准备好，请稍后重试。");
                if (switchRoute && Configured[name] == desired && desired != current)
                {
                    if (missedFrames.LastWasRemote) ClearFallbackLocked(name);
                    else RememberCloudLocked(name);
                    CameraOpenLog.Write($"{missedFrames.Last?.Label()}未出首帧 {name}，改用{CameraLiveRouting.Describe(desired)}");
                }
            }
        }
        // 门锁在线时猫眼仍可能休眠。两颗镜头在登记锁外等同一次唤醒，再分别握手。
        if (RequestedRoute(name) is { } route && CameraWake.ShouldWakeBeforeOpen(device, route, AppSettingsStore.CameraLanOnly))
            await (wakeAhead ?? CameraWake.EnsureAwakeAsync(device, ct, host, onWaking)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (baseUrl != BaseUrl) return (false, baseUrl, "画面源已切换，请重新连接。");
        return (true, baseUrl, "");
    }

    /// <summary>程序退出、或用户停止画面时收掉进程，不留在后台。</summary>
    public static void Stop()
    {
        lock (Gate) StopLocked();
    }

    /// <summary>
    /// 这一路的会话在画面源里握死了（连着几次都开不出来）：重启一次画面源把旧连接全清掉。
    /// 别处还有正在播的流就不动——重启会把它们一起掐断，这种情况下宁可直接报错让用户再点一次。
    /// </summary>
    public static async Task<bool> ResetIfIdleAsync(string exceptDid, CancellationToken ct = default)
    {
        var host = MijiaAuth.LoadCurrent();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token)) return false;

        string exe;
        try { exe = EnsureBinary(); }
        catch { return false; }

        string baseUrl;
        lock (Gate)
        {
            if (_process is not { HasExited: false }) return false;
            baseUrl = _baseUrl;
        }
        if (baseUrl.Length == 0) return false;

        if (!await IsIdleAsync(baseUrl, exceptDid, ct).ConfigureAwait(false)) return false;

        lock (Gate)
        {
            try
            {
                StopLocked();
                StartProcess(exe, uid, token);
            }
            catch
            {
                return false;
            }
        }

        var url = BaseUrl;
        return url.Length > 0 && await WaitReadyAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>除了 <paramref name="exceptDid"/> 这一路，没有别人挂在画面源上（没人正在看画面）。</summary>
    private static async Task<bool> IsIdleAsync(string baseUrl, string exceptDid, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(baseUrl + "/api/streams", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            foreach (var stream in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(stream.Name, exceptDid, StringComparison.Ordinal)) continue;
                if (!stream.Value.TryGetProperty("consumers", out var consumers)) continue;
                if (consumers.ValueKind == JsonValueKind.Array && consumers.GetArrayLength() > 0) return false;
            }
            return true;
        }
        catch
        {
            // 问不出来就不重启，别为了修一路把别的弄断
            return false;
        }
    }

    /// <summary>
    /// 退出登录时删掉画面源配置：go2rtc.yaml 里的流地址带着摄像机会话令牌，
    /// 留在公共电脑上等于把家里的摄像头权限白送；下次打开画面会重新生成。
    /// </summary>
    public static void ClearAccountConfig()
    {
        CameraWake.ClearAccount();
        lock (Gate)
        {
            Streams.Clear();
            CloudFallback.Clear();
            RelayFallback.Clear();
            RelayUnusable.Clear();
            RefreshedIps.Clear();
            LastAddressRefresh.Clear();
            // 先收进程再删配置：Windows 上被占用的文件删不掉，留一份带令牌的 yaml 就等于没清
            StopLocked();
            try
            {
                var dir = Path.Combine(AppPaths.Dir, "camera");
                foreach (var name in new[] { "go2rtc.yaml", "go2rtc.pid" })
                {
                    var path = Path.Combine(dir, name);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch
            {
                // 删不掉不影响退出流程
            }
        }
    }

    /// <summary>
    /// 把这一路从画面源里摘掉（同时停掉它那条 P2P 会话），下一次 EnsureAsync 会重新补回来。
    /// 摄像头偶发「上一条连接还没放掉」时，重试前先摘一次，比反复打开同一个卡住的流有效。
    /// </summary>
    public static void ResetStream(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return;
        lock (Gate)
        {
            Configured.Remove(streamName);
            if (_baseUrl.Length == 0) return;
            try
            {
                using var resp = Http.DeleteAsync(
                    $"{_baseUrl}/api/streams?src={Uri.EscapeDataString(streamName)}").GetAwaiter().GetResult();
            }
            catch
            {
                // 摘不掉也让后面的 EnsureAsync 去补，最坏是重新走一次重启
            }
        }
    }

    /// <summary>
    /// 按当前通道重新登记空闲的流，清掉残留的失败会话，保留其他窗口正在看的流。
    /// 同一路第一次打不开、再点却怎么都打不开时用它——坏会话留在画面源里，
    /// 每次新请求都会被挂回它；换一份新画面源立刻就好，这里做的是同一件事。
    /// 返回是否重建成功（不在配置里 / 画面源没起来时返回 false，调用方照旧走云端回退）。
    /// </summary>
    public static bool RebuildStream(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            if (_baseUrl.Length == 0 || _uid.Length == 0) return false;
            // 回看那一路不在实时配置里，按回放参数原样重挂一次
            if (Playbacks.TryGetValue(streamName, out var playback))
                return ReplacePlaybackLocked(playback, PlaybackUrl(playback, _uid));
            if (!Streams.TryGetValue(streamName, out var entry)
                || Playbacks.ContainsKey(PlaybackStreamName(entry.Did))) return false;
            var src = StreamUrl(entry, _uid);
            return ReplaceStreamLocked(entry, src, reuseActive: Configured.GetValueOrDefault(streamName) == src);
        }
    }

    /// <summary>
    /// 让云台摄像头走一步（1 左 / 2 右 / 3 上 / 4 下），或停下（-1001）。
    /// 命令走这一路流已经握住的 P2P 会话：摄像头只认一条会话，画面没在播就转不了。
    /// <paramref name="source"/> 是画面源里的流名（桌面卡 / 拆镜头时带后缀，不再直接用 did）。
    /// 失败原因直接给界面，不抛异常。
    /// </summary>
    public static async Task<string?> MoveAsync(string source, int operation, CancellationToken ct = default)
    {
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return "画面源还没起来";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/xiaomi/motor?src={Uri.EscapeDataString(source)}&operation={operation}");
            // 云台命令是即发即忘的，不需要等设备回 0x113：等了反而把松开时的「停」拖慢
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "画面源没响应";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// 给当前会话发一条云台电机原始命令（cmdMotorReq 0x112），并收回这段时间内设备回过来的
    /// 0x113 JSON（operation 6 查当前角度时就是 {"ret":0,"angle":..,"elevation":..}）。
    /// 和 MoveAsync 一样必须走画面已经握住的那条会话，画面没在播会返回「camera is not connected」。
    /// </summary>
    public static async Task<(List<string> Answers, string? Error)> MotorCommandAsync(
        string source, string json, int timeoutMs = 1200, CancellationToken ct = default)
    {
        var answers = new List<string>();
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return (answers, "画面源还没起来");

        try
        {
            var url = $"{baseUrl}/api/xiaomi/motorcmd?src={Uri.EscapeDataString(source)}" +
                      $"&json={Uri.EscapeDataString(json)}&timeout={Math.Clamp(timeoutMs, 100, 5000)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (answers, body.Trim());
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("answers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var s = item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText();
                    if (!string.IsNullOrWhiteSpace(s)) answers.Add(s!.Trim().Trim('\0'));
                }
            }
            return (answers, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (answers, null);
        }
        catch (OperationCanceledException)
        {
            return (answers, "画面源没响应");
        }
        catch (Exception ex)
        {
            return (answers, ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 读云台当前角度（operation 6，设备会在 0x113 里回 angle / elevation）。
    /// 没回的、解析不了的都算失败，原因直接交给界面。
    /// </summary>
    public static async Task<(CameraPtzPosition? Position, string? Error)> ReadPtzPositionAsync(
        string source, int timeoutMs = 800, CancellationToken ct = default)
    {
        var (answers, error) = await MotorCommandAsync(source, "{\"operation\":6}", timeoutMs, ct)
            .ConfigureAwait(false);
        if (error != null) return (null, error);

        for (var i = answers.Count - 1; i >= 0; i--)
        {
            try
            {
                using var doc = JsonDocument.Parse(answers[i]);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (root.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Number &&
                    ret.GetInt32() != 0) continue;
                if (!root.TryGetProperty("angle", out var angleEl) ||
                    !root.TryGetProperty("elevation", out var elevEl)) continue;
                var angle = angleEl.ValueKind == JsonValueKind.Number ? angleEl.GetDouble() : double.NaN;
                var elevation = elevEl.ValueKind == JsonValueKind.Number ? elevEl.GetDouble() : double.NaN;
                if (double.IsNaN(angle) || double.IsNaN(elevation)) continue;
                return (new CameraPtzPosition(angle, elevation), null);
            }
            catch
            {
                // 跳过一条坏包，继续往前找
            }
        }
        return (null, "这台摄像头没有回传云台角度");
    }

    /// <summary>
    /// 给带变焦镜头的摄像头设光学 / 混合变焦倍率（value = 倍率 ×10，10 = 1 倍）。
    /// 命令走这一路流已经握住的 P2P 会话，画面没播就发不了；没有变焦镜头的摄像头收到也只是忽略。
    /// 失败原因直接给界面，不抛异常。
    /// </summary>
    public static async Task<string?> ZoomAsync(string source, int value, CancellationToken ct = default)
    {
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return "画面源还没起来";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/xiaomi/zoom?src={Uri.EscapeDataString(source)}&value={value}");
            // 变焦命令同样即发即忘：不等设备回包，别把按住连发拖慢
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "画面源没响应";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }

    private static void StopLocked()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已经被系统回收，忽略
        }
        _process = null;
        _baseUrl = "";
        _apiPort = 0;
        _rtspPort = 0;
        _uid = "";
        Configured.Clear();
        LiveQuality.Clear();
        Playbacks.Clear();
    }

    /// <summary>从程序资源里释放画面源可执行文件，版本变了就覆盖。一键放行也要先有这份文件才能加规则。</summary>
    public static string EnsureBinary()
    {
        var dir = Path.Combine(AppPaths.Dir, "camera");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, ExeName);
        var stamp = Path.Combine(dir, "version.txt");

        var built = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : "";
        if (File.Exists(exe) && built == VersionStamp)
        {
            EnsureExecutable(exe);
            return exe;
        }

        // 旧的是另一个平台的可执行文件（比如仓库里带着 Windows 那份），先删掉再写
        try { if (File.Exists(exe)) File.Delete(exe); } catch { }

        var asm = typeof(CameraGo2Rtc).Assembly;
        using var stream = asm.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException("程序里没有内置的画面源资源");
        using (var file = File.Create(exe))
        {
            stream.CopyTo(file);
        }
        EnsureExecutable(exe);
        File.WriteAllText(stamp, VersionStamp);
        return exe;
    }

    /// <summary>
    /// 画面源文件的失败原因换成人话：被另一个进程攥着最常见（上一次没退干净、或另一个本程序实例在用），
    /// 系统那句英文「because it is being used by another process」直接摆给用户看不懂。
    /// </summary>
    private static string BinaryErrorText(Exception ex, string action = "释放内置画面源失败")
    {
        var inner = ex.GetBaseException();
        var msg = inner.Message ?? "";

        if (msg.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("另一个程序", StringComparison.Ordinal)
            || msg.Contains("正在使用此文件", StringComparison.Ordinal)
            || msg.Contains("另一个进程", StringComparison.Ordinal))
        {
            return "内置画面源的文件被另一个进程占着（多半是上一次没退干净，或者另一个本程序实例正在用）。先关掉那个进程，再点重试。";
        }

        if (inner is UnauthorizedAccessException
            || msg.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("拒绝访问", StringComparison.Ordinal))
        {
            return "系统不给写画面源文件：多半是被安全软件拦着，放行后点重试。";
        }

        return $"{action}：{msg}";
    }

    /// <summary>macOS 从资源里写出来的文件默认没有执行位，必须先补上，否则 Process.Start 直接 EACCES。</summary>
    private static void EnsureExecutable(string path)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                                        | UnixFileMode.OtherExecute);
        }
        catch
        {
            // 权限位改不动时让启动报错，别在这儿吞掉真实原因
        }
    }


    /// <summary>仅命令行自检使用，不写入用户设置。</summary>
    internal static CameraLiveRoute? ProbeRoute { get; set; }

    internal const string LocalNetworkRequired = "仅允许局域网传输画面，请连接摄像机所在的网络。";

    /// <summary>打开限制时结束旧的画面源，防止旧中继和已经发出的回看请求继续传输。</summary>
    internal static void OnLanOnlyChanged(bool enabled)
    {
        lock (Gate)
        {
            CloudFallback.Clear();
            RelayFallback.Clear();
            if (enabled) StopLocked();
        }
    }

    /// <summary>
    /// 局域网这一路怎么都连不上（摄像机对握手一声不吭，或者缓存地址上根本没设备）时，
    /// 在允许云端时切换到打洞和中继。只允许局域网时，不允许自动走中继。
    /// 返回是否真的换了通道，换了才值得重试。
    /// </summary>
    public static bool TrySwitchToCloud(string streamName)
    {
        if (ProbeRoute != null || AppSettingsStore.CameraLanOnly) return false;
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            if (_baseUrl.Length == 0) return false;
            // SD 回看那一路不在实时配置里：按回放参数换到云端
            if (Playbacks.TryGetValue(streamName, out var playback))
                return SwitchPlaybackToCloudLocked(playback);
            if (!Streams.TryGetValue(streamName, out var entry)
                || Playbacks.ContainsKey(PlaybackStreamName(entry.Did))) return false;
            var src = StreamUrl(entry, _uid, forceCloud: true);
            if (src == null || !src.Contains("&p2p=")) return false;
            if (Configured.TryGetValue(streamName, out var current)
                && string.Equals(current, src, StringComparison.Ordinal)) return false;
            if (!ReplaceStreamLocked(entry, src, reuseActive: true) || Configured.GetValueOrDefault(streamName) != src)
            {
                CameraOpenLog.Write($"暂未切到远程线路 {streamName}，原流在用或登记未成功");
                return false;
            }
            RememberCloudLocked(streamName);
            CameraOpenLog.Write($"切换线路 {streamName}，改用{CameraLiveRouting.Describe(src)}");
            return true;
        }
    }

    /// <summary>
    /// SD 回看那一流的云端兜底：和实时流同一套判断，只是把回放地址按 cloud 重写。
    /// 顺带把同一台摄像机的实时流也记成「直连握不上手」，下次开播不用再白等一轮局域网。
    /// </summary>
    private static bool SwitchPlaybackToCloudLocked(PlaybackEntry playback, bool relay = false)
    {
        if (relay && playback.Route is not (CameraLiveRoute.Punch or CameraLiveRoute.Race)) return false;
        if (!relay && !playback.Route.IsLocal() && playback.Route != CameraLiveRoute.Relay) return false;
        var live = StreamName(playback.Did, false);
        var route = ChooseRouteLocked(live, playback.Did, playback.Ip, forceCloud: true, forceRelay: relay);
        if (route == null || route.Value.IsLocal() || (relay && route != CameraLiveRoute.Relay)) return false;
        var updated = playback with { Route = route.Value };
        if (!ReplacePlaybackLocked(updated, PlaybackUrl(updated, _uid))) return false;
        Playbacks[PlaybackStreamName(updated.Did)] = updated;

        RememberCloudLocked(live, relay);
        CameraOpenLog.Write($"回看切换线路 {PlaybackStreamName(updated.Did)}，改用{route.Value.Label()}");
        return true;
    }

    /// <summary>
    /// 本轮自动换路仍失败时，只为出错的那一路核对地址。镜头和回看的流名不是云端的设备编号。
    /// 从缓存的远程线路起播时，即使地址没变，也给尚未试过的局域网一次机会。
    /// </summary>
    internal static string TryRecoverLan(string streamName, string observedIp, bool retryOriginal,
        CancellationToken ct)
    {
        string did, oldIp, baseUrl, uid, queryDid;
        PlaybackEntry? playback;
        bool fetch;
        string? fresh;
        lock (Gate)
        {
            if (_baseUrl.Length == 0 || ProbeRoute != null || ct.IsCancellationRequested) return "";
            if (Playbacks.TryGetValue(streamName, out playback))
            {
                did = playback.Did;
                oldIp = playback.Ip;
                queryDid = did;
            }
            else if (Streams.TryGetValue(streamName, out var live) && !Playbacks.ContainsKey(PlaybackStreamName(live.Did)))
            {
                did = live.Did;
                oldIp = live.Ip;
                // 室内机转发的摄像机查地址要查室内机的 did
                queryDid = live.SubDid.Length > 0 ? live.RelayDid : did;
            }
            else return "";

            baseUrl = _baseUrl;
            uid = _uid;
            // 另一颗镜头刚更新过地址就复用。同一台一分钟内只查一次。
            fresh = RecentAddressLocked(did, oldIp);
            fetch = !LastAddressRefresh.TryGetValue(did, out var stamp) || Environment.TickCount64 - stamp >= 60_000;
            if (fetch) LastAddressRefresh[did] = Environment.TickCount64;
        }

        if (fetch) fresh = ReadDeviceAddress(queryDid, uid, ct);
        if (ct.IsCancellationRequested) return "";
        var target = CameraLiveRouting.RecoveryAddress(observedIp, fresh, retryOriginal);
        if (target == null || !OnSameLan(target)) return "";

        lock (Gate)
        {
            // 查询期间可能换了账号、关掉小窗，或用户已经跳到另一段回看。
            if (ct.IsCancellationRequested || _baseUrl != baseUrl || _uid != uid || ProbeRoute != null) return "";
            var liveName = StreamName(did, false);
            var route = AppSettingsStore.CameraLanOnly ? CameraLiveRoute.Lan : CameraLiveRoute.QuickLan;
            if (playback != null)
            {
                if (!ReferenceEquals(Playbacks.GetValueOrDefault(streamName), playback)) return "";
                var updated = playback with { Ip = target, Route = route };
                if (!ReplacePlaybackLocked(updated, PlaybackUrl(updated, uid))) return "";
                Playbacks[streamName] = updated;
                ClearFallbackLocked(liveName);
            }
            else
            {
                if (!Streams.TryGetValue(streamName, out var current) || current.Did != did || current.Ip != oldIp
                    || Playbacks.ContainsKey(PlaybackStreamName(did))) return "";
                var updated = current with { Ip = target };
                var src = StreamUrl(updated, uid, localRetry: true);
                // 其他窗口仍在看旧会话时不改它，且不能把复用旧流算作换到了新地址。
                if (src == null || !ReplaceStreamLocked(updated, src, reuseActive: true, ct: ct)
                    || Configured.GetValueOrDefault(streamName) != src) return "";
                Streams[streamName] = updated;
                ClearFallbackLocked(streamName);
            }

            if (fresh == target && target != observedIp)
            {
                RefreshedIps[did] = (oldIp, target, Environment.TickCount64);
                ClearFallbackLocked(liveName);
                ClearFallbackLocked(StreamName(did, true));
            }
            return target;
        }
    }

    private static string? ReadDeviceAddress(string did, string uid, CancellationToken ct)
    {
        try
        {
            var auth = MijiaAuth.LoadCurrent();
            if (auth.Auth.UserId != uid || ct.IsCancellationRequested) return null;
            using var client = new MijiaClient(auth);
            var devices = client.GetAllDevicesAsync().WaitAsync(TimeSpan.FromSeconds(5), ct).GetAwaiter().GetResult();
            return devices.FirstOrDefault(device => device.Did == did)?.LocalIp;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            CameraOpenLog.Write($"核对摄像机地址失败 did={did} 原因={ex.GetType().Name}");
            return null;
        }
    }

    private static string? RecentAddressLocked(string did, string? observed)
    {
        if (!RefreshedIps.TryGetValue(did, out var cached)) return null;
        // 只能替换当时核对过的旧地址，不能覆盖设备列表后来上报的新地址。
        if (Environment.TickCount64 - cached.UpdatedAt < 60_000)
            return cached.Previous == observed ? cached.Ip : null;
        RefreshedIps.Remove(did);
        return null;
    }

    /// <summary>本机是否有和摄像头同网段的 IPv4：有就走局域网直连（快，不依赖云），
    /// 没有就说明人在外面，要改走云端信令 + 打洞。
    /// 代理 / VPN 的 TUN 网段（198.18/15）不参与判断——它和摄像头根本不在一个网里。
    /// </summary>
    public static bool OnSameLan(string? cameraIp)
    {
        if (!IPAddress.TryParse(cameraIp, out var cam) || cam.AddressFamily != AddressFamily.InterNetwork
            || cam.Equals(IPAddress.Any) || cam.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(cam))
            return false;
        var cb = cam.GetAddressBytes();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) continue;
                    var subnetMask = ua.IPv4Mask;
                    if (subnetMask == null || subnetMask.Equals(IPAddress.Any)) continue;
                    var mask = subnetMask.GetAddressBytes();
                    var same = true;
                    for (var i = 0; i < 4; i++)
                    {
                        if (((b[i] ^ cb[i]) & mask[i]) == 0) continue;
                        same = false;
                        break;
                    }
                    if (same) return true;
                }
            }
        }
        catch
        {
            // 网卡枚举失败按「不在同一网段」处理，走云端
        }
        return false;
    }

    /// <summary>摄像机直连失败时记下当时的本机网络。换网后重新尝试直连。</summary>
    private static readonly Dictionary<string, string> CloudFallback = new(StringComparer.Ordinal);
    private static readonly HashSet<string> RelayFallback = new(StringComparer.Ordinal);

    /// <summary>刚从云端刷新到的局域网地址：did → 地址。设备对象上的 localip 是打开首页时那一份，
    /// 靠这张表盖住它，用户不用回首页刷新设备列表。</summary>
    private static readonly Dictionary<string, (string Previous, string Ip, long UpdatedAt)> RefreshedIps = new(StringComparer.Ordinal);

    /// <summary>上次为哪台问过云端地址（did → TickCount）：一分钟内只问一次。</summary>
    private static readonly Dictionary<string, long> LastAddressRefresh = new(StringComparer.Ordinal);

    private static bool IsCloudFallbackLocked(string name)
        => !AppSettingsStore.CameraLanOnly && CloudFallback.TryGetValue(name, out var network)
           && network == NetSignature();

    private static void RememberCloudLocked(string name, bool relay = false)
    {
        CloudFallback[name] = NetSignature();
        if (relay) RelayFallback.Add(name);
        else RelayFallback.Remove(name);
    }

    internal static string NetSignature()
    {
        var locals = CameraNetDiagnostics.LocalIPv4();
        if (locals.Count == 0) return "";
        return string.Join("|", locals.Select(l => l.Ip).OrderBy(ip => ip, StringComparer.Ordinal));
    }

    private static CameraLiveRoute? ChooseRouteLocked(string name, string did, string ip,
        bool forceCloud = false, bool forceRelay = false)
    {
        var fallback = IsCloudFallbackLocked(name);
        // 强制切路（打洞失败转中继等）不听历史偏好，按强制参数走。
        var (preferred, skipLan) = forceCloud || forceRelay
            ? (null, false)
            : CameraRouteMemory.Lookup(did, ip);
        return CameraLiveRouting.Select(AppSettingsStore.CameraLanOnly, OnSameLan(ip),
            forceCloud || fallback || skipLan,
            forceRelay || (!forceCloud && fallback && RelayFallback.Contains(name)),
            RelayAvailableLocked(did), ProbeRoute, preferred);
    }

    /// <summary>
    /// 信令暂时没有中继候选时仅暂停一分钟。换网络后立即重新尝试。
    /// </summary>
    private static readonly Dictionary<string, (long At, string Network)> RelayUnusable = new(StringComparer.Ordinal);

    private static bool RelayAvailableLocked(string did)
    {
        if (!RelayUnusable.TryGetValue(did, out var paused)) return true;
        if (Environment.TickCount64 - paused.At < 60_000 && paused.Network == NetSignature()) return false;
        RelayUnusable.Remove(did);
        return true;
    }

    /// <summary>每次打开 HTTP 流前记录当时登记的来源，失败后不能根据本机 IP 猜测线路。</summary>
    internal static CameraLiveRoute? RequestedRoute(string streamName)
    {
        lock (Gate)
        {
            if (Playbacks.TryGetValue(streamName, out var playback)) return playback.Route;
            return Configured.TryGetValue(streamName, out var src) ? CameraLiveRouting.FromSource(src) : null;
        }
    }

    private static void ClearFallbackLocked(string name)
    {
        CloudFallback.Remove(name);
        RelayFallback.Remove(name);
    }

    /// <summary>未接通的远程线路不能让此后的每次开播都跳过直连。</summary>
    internal static void ForgetFailedRoute(string streamName)
    {
        string? did = null;
        lock (Gate)
        {
            if (Playbacks.TryGetValue(streamName, out var playback))
            {
                did = playback.Did;
                streamName = StreamName(did, false);
            }
            else if (Streams.TryGetValue(streamName, out var entry)) did = entry.Did;
            ClearFallbackLocked(streamName);
        }
        if (!string.IsNullOrEmpty(did)) CameraRouteMemory.Forget(did);
    }

    /// <summary>
    /// 中继握手明确说这条路对这台设备不成立：信令服务器没有这台设备的候选。
    /// 「没回 hello / 没分到端口 / 控制通道没应答」都只是当次网络的抖动，
    /// 不能据此把设备永久拉黑——尤其后者，原先正是中继应答被吞掉造成的假象。
    /// </summary>
    public static bool RelayHopeless(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        var lower = raw.ToLowerInvariant();
        return lower.Contains("relay: no candidates")
               || lower.Contains("relay: no p2p servers")
               || lower.Contains("relay: bad p2p servers");
    }

    /// <summary>
    /// 远端打洞没打通时，把这一路换成「中继」再试一次：中继只认信令服务器牵的线，
    /// 不要求两边都能打洞，代价是画面从摄像机绕小米云到本机。
    /// 只有允许云端、且已经尝试过云端路径的流才能再次单独尝试中继。
    /// 返回是否真的换了通道，换了才值得重开一次。
    /// </summary>
    public static bool TrySwitchToRelay(string streamName)
    {
        if (ProbeRoute != null || AppSettingsStore.CameraLanOnly)
            return false;
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            if (_baseUrl.Length == 0) return false;
            if (Playbacks.TryGetValue(streamName, out var playback))
                return SwitchPlaybackToCloudLocked(playback, relay: true);
            if (!Streams.TryGetValue(streamName, out var entry)
                || Playbacks.ContainsKey(PlaybackStreamName(entry.Did))) return false;
            // 只给「已经在走云端」的那几路兜底：不在局域网就走云端，
            // 局域网连不上、已经改走云端的也算；同网段直连好好的时候转中继是白绕一圈。
            if (!Configured.TryGetValue(streamName, out var current) || !current.Contains("&p2p=cloud")) return false;

            var src = StreamUrl(entry, _uid, forceCloud: true, forceRelay: true);
            if (src == null || !src.Contains("&p2p=relay")) return false;
            if (!ReplaceStreamLocked(entry, src, reuseActive: true) || Configured.GetValueOrDefault(streamName) != src)
                return false;
            RememberCloudLocked(streamName, relay: true);
            CameraOpenLog.Write($"云端打洞没打通 {streamName}，改走中继再试一次");
            return true;
        }
    }

    /// <summary>去掉单独中继的偏好。只有明确没有节点时才短暂跳过这台设备的中继。</summary>
    internal static void NoteRelayFailure(string streamName, string raw)
    {
        lock (Gate)
        {
            string did;
            if (Playbacks.TryGetValue(streamName, out var playback))
            {
                did = playback.Did;
                streamName = StreamName(did, false);
            }
            else if (Streams.TryGetValue(streamName, out var entry)) did = entry.Did;
            else return;
            RelayFallback.Remove(streamName);
            if (!RelayHopeless(raw)) return;
            RelayUnusable[did] = (Environment.TickCount64, NetSignature());
        }
        CameraOpenLog.Write($"暂未找到中继节点 {streamName}，一分钟或换网后再试");
    }

    /// <summary>写进 config / 接口的一路画面源地址：令牌在 xiaomi: 段里，这里只带 uid 与局域网地址。</summary>
    private static string? StreamUrl(StreamEntry entry, string uid, bool forceCloud = false, bool forceRelay = false,
        bool localRetry = false)
    {
        var name = EntryName(entry);
        var sb = new StringBuilder();
        sb.Append("xiaomi://").Append(uid).Append(":cn@").Append(entry.Ip)
            .Append("?did=").Append(entry.RelayDid.Length > 0 ? entry.RelayDid : entry.Did)
            .Append("&model=").Append(entry.RelayModel.Length > 0 ? entry.RelayModel : entry.Model);
        if (entry.SubDid.Length > 0) sb.Append("&subdid=").Append(entry.SubDid);
        if (localRetry && !OnSameLan(entry.Ip)) return null;
        var route = localRetry
            ? CameraLiveRouting.Select(AppSettingsStore.CameraLanOnly, sameLan: true)
            : ChooseRouteLocked(name, entry.Did, entry.Ip, forceCloud, forceRelay);
        if (route == null) return null;
        sb.Append(route.Value.Query());
        // 码流档位：一律显式写，值由「按实测画面择优」定下来。
        // 不写就是画面源默认的 2，新机型上那是子码流，画面糊成 480p / 720p。
        sb.Append("&subtype=").Append(QualityFor(name));
        // 固定镜头的那几路不跟设备全局的镜头选择（单路 / 独立窗切换只改那一份）
        if (entry.Second || entry.PinnedSecond)
            sb.Append(LiveLensQuery(false, true, entry.VideoOnly, entry.StartAudio));
        else
        {
            var selectedSecond = entry.PinnedFirst ? false : AppSettingsStore.GetCameraLens(entry.Did);
            sb.Append(LiveLensQuery(false, selectedSecond, entry.VideoOnly, entry.StartAudio));
        }
        return sb.ToString();
    }

    internal static string LiveLensQuery(bool fixedSecond, bool selectedSecond, bool videoOnly, bool startAudio)
    {
        // 同屏的固定副画面只收视频，避免取流组件为了等音轨而放弃已经收到的画面。
        if (fixedSecond) return "&channel=2&audio=0";

        // 单路手动切到第二颗镜头时仍沿用主会话的声音设置。家庭屏 6 还需显式开启音频。
        var channel = selectedSecond ? "&channel=2" : "";
        if (videoOnly || (startAudio && !AudioStartSupported)) return channel + "&audio=0";
        return startAudio ? channel + "&startaudio=1" : channel;
    }

    /// <summary>
    /// 换镜头（双摄摄像头）：记下选择，并把单路那一路的源地址换成另一颗镜头。
    /// 旧会话随替换停掉，调用方负责重新取流；没在播时只记选择，下次开播生效。
    /// </summary>
    public static void SetLens(string did, bool second)
    {
        if (string.IsNullOrEmpty(did)) return;
        AppSettingsStore.SetCameraLens(did, second);
        lock (Gate)
        {
            LiveQuality.Remove(StreamName(did, false));
            if (_baseUrl.Length > 0 && _uid.Length > 0 && Streams.TryGetValue(StreamName(did, false), out var entry))
                ReplaceStreamLocked(entry, StreamUrl(entry, _uid));
        }
    }

    // ── 码流档位（按实测画面择优）────────────────────────────

    private static string QualityFile => Path.Combine(Path.Combine(AppPaths.Dir, "camera"), "quality.json");

    private static void EnsureQualityLoadedLocked()
    {
        if (_qualityLoaded) return;
        _qualityLoaded = true;
        try
        {
            var path = QualityFile;
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            ReadHistory("devices", Quality);
            ReadHistory("models", QualityByModel);

            void ReadHistory(string name, Dictionary<string, CameraQualitySample> records)
            {
                if (!root.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Object) return;
                foreach (var item in items.EnumerateObject())
                {
                    var sample = CameraQualitySample.Read(item.Value);
                    if (sample.Area > 0) records[item.Name] = sample;
                }
            }
        }
        catch
        {
            // 缓存损坏时从机型推荐档开始，仍按实际解码尺寸择优。
        }
    }

    private static void SaveQualityLocked()
    {
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "camera");
            Directory.CreateDirectory(dir);

            var root = new JsonObject();
            var devices = new JsonObject();
            foreach (var (name, sample) in Quality) devices[name] = sample.Write();
            var models = new JsonObject();
            foreach (var (model, sample) in QualityByModel) models[model] = sample.Write();
            root["devices"] = devices;
            root["models"] = models;

            JsonFile.WriteAllText(QualityFile, root.ToJsonString());
        }
        catch
        {
            // 记不下来最多下次多试几档，不阻塞播放
        }
    }

    /// <summary>内嵌机型档案决定起播顺序，历史实测和本次解码结果可以补充档案。</summary>
    private static Dictionary<string, string[]> ProfileQualities()
    {
        if (_profileQualities is { } cached) return cached;
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(CameraGo2Rtc).Assembly
                .GetManifestResourceStream("MiHomeHub.camera.camera-qualities.json");
            if (stream != null)
            {
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("models", out var models) &&
                    models.ValueKind == JsonValueKind.Object)
                {
                    foreach (var item in models.EnumerateObject())
                    {
                        if (item.Value.ValueKind != JsonValueKind.Array) continue;
                        var values = item.Value.EnumerateArray()
                            .Where(v => v.ValueKind == JsonValueKind.Number)
                            .Select(v => v.GetInt32().ToString())
                            .ToArray();
                        if (values.Length > 0) map[item.Name] = values;
                    }
                }
            }
        }
        catch
        {
            // 档案读不出来就退回通用顺序，不影响开流
        }
        return _profileQualities = map;
    }

    // 单路切到第二颗镜头时也使用副镜头的实测记录，两个镜头的分辨率上限可能不同。
    private static string HistoryName(StreamEntry entry) =>
        StreamName(entry.Did,
            entry.Second || entry.PinnedSecond || (!entry.PinnedFirst && AppSettingsStore.GetCameraLens(entry.Did)));

    private static CameraQualitySession NewQualityLocked(StreamEntry entry, string? initial = null)
    {
        EnsureQualityLoadedLocked();
        var key = HistoryName(entry);
        return new CameraQualitySession(entry.Model, ProfileQualities().GetValueOrDefault(entry.Model), entry.Battery,
            Quality.GetValueOrDefault(key), key == entry.Did ? QualityByModel.GetValueOrDefault(entry.Model) : default, initial,
            _qualityMode == CameraQualityMode.Smooth);
    }

    /// <summary>监控画面取流画质：流畅 = 子码流先出画，最高 = 按实测择优主码流。</summary>
    public enum CameraQualityMode
    {
        Smooth,
        Best,
    }

    private static CameraQualityMode _qualityMode = CameraQualityMode.Best;

    /// <summary>当前取流画质。单路窗、桌面监控卡默认「最高」，监控大屏自己会切成「流畅」。</summary>
    public static CameraQualityMode QualityMode
    {
        get
        {
            lock (Gate) return _qualityMode;
        }
    }

    /// <summary>
    /// 切换取流画质。这里只换默认档与丢会话，**不动画面源里已登记的流**：
    /// 别处（单路窗、桌面监控卡、另一个大屏）可能正播着同一路，替流会把它们的画面一起打断。
    /// 真正换档由调用方重开自己的那几路完成 —— 重开时 OpenAsync 照新档位重新登记。
    /// 返回需要重开的流名。
    /// </summary>
    public static IReadOnlyList<string> SetQualityMode(CameraQualityMode mode)
    {
        lock (Gate)
        {
            if (_qualityMode == mode) return Array.Empty<string>();
            _qualityMode = mode;
            EnsureQualityLoadedLocked();
            // 没人在看的会话直接丢：下次打开就按新档起。
            // 还挂着观看者的留到它们停掉为止（EndQuality 会摘掉），绝不在这里半路换档。
            foreach (var (name, session) in LiveQuality.ToArray())
            {
                if (session.Viewers == 0) LiveQuality.Remove(name);
            }

            return Streams.Where(pair => pair.Value.QualityProbe).Select(pair => pair.Key).ToArray();
        }
    }

    public static string QualityFor(string streamName)
    {
        lock (Gate)
        {
            if (LiveQuality.TryGetValue(streamName, out var session)) return session.Current;
            if (!Streams.TryGetValue(streamName, out var entry)) return "3";
            if (!entry.QualityProbe) return ProfileQualities().GetValueOrDefault(entry.Model)?[0] ?? "3";
            return NewQualityLocked(entry).Current;
        }
    }

    internal static CameraQualitySession? BeginQuality(string name, CameraQualitySession? existing = null)
    {
        lock (Gate)
        {
            if (existing != null && ReferenceEquals(LiveQuality.GetValueOrDefault(name), existing)) return existing;
            if (!Streams.TryGetValue(name, out var entry) || !entry.QualityProbe ||
                !Configured.TryGetValue(name, out var source)) return null;
            if (!LiveQuality.TryGetValue(name, out var session))
            {
                // 同款的另一台可能刚学到新档，本次实测须对应已经登记的档位。
                var index = source.IndexOf("&subtype=", StringComparison.Ordinal);
                var tier = index < 0 ? null : source[(index + "&subtype=".Length)..].Split('&')[0];
                LiveQuality[name] = session = NewQualityLocked(entry, tier);
            }
            session.Viewers++;
            return session;
        }
    }

    internal static void EndQuality(string name, CameraQualitySession session)
    {
        lock (Gate)
        {
            if (--session.Viewers == 0 && ReferenceEquals(LiveQuality.GetValueOrDefault(name), session))
                LiveQuality.Remove(name);
        }
    }

    /// <summary>只有登记成功才重开播放连接。失效的窗口不能把旧画面尺寸记到新档位。</summary>
    internal static bool CheckQuality(string name, CameraQualitySession session, int revision,
        int width, int height, bool timedOut, CancellationToken ct)
    {
        lock (Gate)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(LiveQuality.GetValueOrDefault(name), session)
                || !Streams.TryGetValue(name, out var entry) || !entry.QualityProbe
                || Playbacks.ContainsKey(PlaybackStreamName(entry.Did))
                || !Configured.TryGetValue(name, out var source)) return false;

            bool Register(string tier)
            {
                // 只改档位，保留当前线路、镜头和音轨。不能因换档又切回失败过的局域网地址。
                var desired = WithQuality(source, tier);
                if (desired == null || (AppSettingsStore.CameraLanOnly && !CameraLiveRouting.FromSource(source).IsLocal())
                    || !ReplaceStreamLocked(entry, desired, ct: ct))
                {
                    CameraOpenLog.Write($"清晰度登记失败 {name} 保留 {session.Current} 档");
                    return false;
                }
                return true;
            }

            if (revision != session.Revision) return true;
            var now = Environment.TickCount64;
            var old = session.Current;
            var wasSettled = session.Settled;
            var previousBest = session.Best;
            var retryAt = session.RetryAt;
            var reopen = session.Observe(revision, width, height, now, timedOut, Register);
            // 流畅档不是择优结果：子码流也可能正好是 720p，不能让这一档把「历史最佳」写低，
            // 否则用户下次切「最高」会从子码流重新往上爬。
            if (!session.Smooth && session.Settled && (!wasSettled || session.Best.Area > previousBest.Area)
                && session.Best.Area >= CameraQualitySample.Hd)
            {
                var key = HistoryName(entry);
                var best = session.Best;
                var saved = Quality.GetValueOrDefault(key);
                if (best.Area > saved.Area || (best.Area == saved.Area && best.Tier != saved.Tier))
                {
                    Quality[key] = best;
                    if (key == entry.Did && entry.Model.Length > 0 && best.Area >= QualityByModel.GetValueOrDefault(entry.Model).Area)
                        QualityByModel[entry.Model] = best;
                    SaveQualityLocked();
                }
            }

            if (reopen || !wasSettled || retryAt != session.RetryAt)
            {
                var action = reopen ? "清晰度换档" : "清晰度定稿";
                var retry = session.RetryAt > 0 ? $" 等待重试={Math.Max(0, session.RetryAt - now)}ms" : "";
                CameraOpenLog.Write($"{action} {name}（{entry.Model}）原档={old} 实收={width}×{height} 当前档={session.Current}{retry}");
            }
            return reopen;
        }
    }

    internal static string? WithQuality(string source, string tier)
    {
        var index = source.IndexOf("&subtype=", StringComparison.Ordinal);
        if (index < 0) return null;
        index += "&subtype=".Length;
        var end = source.IndexOf('&', index);
        return source[..index] + tier + (end < 0 ? "" : source[end..]);
    }

    /// <summary>用同名 PUT 原子替换，避免在 DELETE 和 PUT 之间丢掉并发请求。</summary>
    private static bool ReplaceStreamLocked(StreamEntry entry, string? src, bool reuseActive = false,
        CancellationToken ct = default)
    {
        var name = EntryName(entry);
        if (_baseUrl.Length == 0 || src == null) return false;
        var existing = reuseActive ? Configured.GetValueOrDefault(name) : null;
        var registered = CameraStreamRegistration.PutAsync(Http, _baseUrl, name, src, existing, ct)
            .GetAwaiter().GetResult();
        if (registered == null) return false;
        Configured[name] = registered;
        return true;
    }

    private static void StartProcess(string exe, string uid, string token)
    {
        var dir = Path.GetDirectoryName(exe)!;
        var api = FreePort();
        var rtsp = FreePort();
        var webrtc = FreePort();

        var yaml = new StringBuilder();
        yaml.Append("api:\n  listen: \"127.0.0.1:").Append(api).Append("\"\n");
        yaml.Append("rtsp:\n  listen: \"127.0.0.1:").Append(rtsp).Append("\"\n");
        yaml.Append("webrtc:\n  listen: \"127.0.0.1:").Append(webrtc).Append("\"\n");
        yaml.Append("  candidates:\n    - \"127.0.0.1:").Append(webrtc).Append("\"\n");
        yaml.Append("xiaomi:\n  ").Append(uid).Append(": ").Append(token).Append('\n');

        // 一次把登记过的摄像头全写进去：桌面监控卡与详情页各看一台时也不用重启画面源
        Configured.Clear();
        foreach (var entry in Streams.Values)
        {
            var src = StreamUrl(entry, uid);
            if (src == null) continue;
            var name = EntryName(entry);
            if (Configured.Count == 0) yaml.Append("streams:\n");
            yaml.Append("  ").Append(name).Append(": \"").Append(src).Append("\"\n");
            Configured[name] = src;
        }
        if (Configured.Count == 0) yaml.Append("streams: {}\n");

        var configPath = Path.Combine(dir, "go2rtc.yaml");
        File.WriteAllText(configPath, yaml.ToString(), new UTF8Encoding(false));
        TryRestrict(configPath);

        var logPath = Path.Combine(AppPaths.LogsDir, "go2rtc.log");
        try { Directory.CreateDirectory(AppPaths.LogsDir); } catch { /* 写不进去就退化成不落盘 */ }
        if (File.Exists(logPath))
        {
            try
            {
                var info = new FileInfo(logPath);
                if (info.Length > 2 * 1024 * 1024) File.Delete(logPath);
            }
            catch
            {
                // 日志清不掉不影响启动
            }
        }

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(configPath);

        // 上一次没退干净的画面源会一直占着摄像机的 P2P 会话（摄像头只认一条），
        // 新的一路再握手就可能被拒。程序被强杀时 Job Object 不一定来得及收，
        // 所以每次起之前先按 pid 文件收掉上一份，两个平台都做。
        KillStale(dir);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("启动画面源进程失败");
        WritePid(dir, proc.Id);
        // 上一个实例可能还没放掉日志文件：写不进去也不能挡住启动
        StreamWriter? log = null;
        try { log = new StreamWriter(logPath, append: true) { AutoFlush = true }; }
        catch { log = null; }
        if (log != null)
        {
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
        }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => { try { log?.Dispose(); } catch { } };

        if (!_exitHooked)
        {
            _exitHooked = true;
            // 主进程无论怎么退出，内置画面源都跟着走，不给用户留后台进程。
            AppDomain.CurrentDomain.ProcessExit += (_, __) => Stop();
        }

        // 进程被强杀时 ProcessExit 不会执行，用 Job Object 兜住：句柄一关，子进程跟着结束。
        // macOS 没有 Job Object，靠进程组 + 退出时 Stop() 兜底。
        if (!OperatingSystem.IsMacOS())
        {
            try
            {
                if (_job == IntPtr.Zero)
                {
                    _job = CreateJobObject(IntPtr.Zero, null);
                    var info = new JobObjectExtendedLimitInformation();
                    info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                    SetInformationJobObject(_job, JobObjectExtendedLimitInformationClass, ref info,
                        (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>());
                }
                if (_job != IntPtr.Zero) AssignProcessToJobObject(_job, proc.Handle);
            }
            catch
            {
                // 加不进 Job 时还有 ProcessExit 兜底，不影响播放
            }
        }

        _process = proc;
        _apiPort = api;
        _rtspPort = rtsp;
        _uid = uid;
        _baseUrl = $"http://127.0.0.1:{api}";
    }

    /// <summary>上次没退干净的实例：按 pid 文件找，活着的直接收掉，免得占着端口和摄像头连接数。</summary>
    private static void KillStale(string dir)
    {
        try
        {
            var pidPath = Path.Combine(dir, "go2rtc.pid");
            if (!File.Exists(pidPath)) return;
            var text = File.ReadAllText(pidPath).Trim();
            File.Delete(pidPath);
            if (!int.TryParse(text, out var pid) || pid <= 1) return;
            if (pid == Environment.ProcessId) return;

            using var old = Process.GetProcessById(pid);
            // 只认自己释放出来的那份：同名但别的路径的进程不动
            if (IsOurBinary(old, dir))
                old.Kill(entireProcessTree: true);
        }
        catch
        {
            // 找不到 / 已经退出 / 没权限，都当没有遗留
        }
    }

    /// <summary>这个进程是不是数据目录里那份画面源（按名字 + 所在目录认，不按前缀通配）。</summary>
    private static bool IsOurBinary(Process p, string dir)
    {
        var name = Path.GetFileNameWithoutExtension(Path.Combine(dir, ExeName));
        if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var path = p.MainModule?.FileName;
            if (path == null) return true;
            return string.Equals(Path.GetDirectoryName(path), dir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 拿不到模块路径时按名字认：这个数据目录下只会有这一份
            return true;
        }
    }

    private static void WritePid(string dir, int pid)
    {
        try { File.WriteAllText(Path.Combine(dir, "go2rtc.pid"), pid.ToString()); }
        catch { }
    }

    private const int ReadyTimeoutSeconds = 15;

    /// <summary>日志里只留能判断进程状态的摘要，不带日志原文（流地址里带着会话令牌）。</summary>
    private static string ProcessStateLocked()
    {
        if (_process == null) return "进程=无";
        try
        {
            if (_process.HasExited) return $"进程=已退出 退出码={_process.ExitCode}";
        }
        catch
        {
            return "进程=已退出";
        }
        return "进程=仍在运行(" + _apiPort + ")";
    }

    private static async Task<bool> WaitReadyAsync(string baseUrl, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(ReadyTimeoutSeconds));
        try
        {
            while (true)
            {
                // 进程已经退出就别再白等满超时。
                lock (Gate)
                {
                    try
                    {
                        if (_process is not { HasExited: false }) return false;
                    }
                    catch
                    {
                        return false;
                    }
                }
                try
                {
                    // 按不存在的名字查询只做一次映射查找，不枚举其他正在开流的摄像机。
                    using var resp = await Http.GetAsync(baseUrl + "/api/streams?src=__ready__", deadline.Token)
                        .ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound) return true;
                }
                catch (HttpRequestException) { /* 进程已创建，监听端口可能还没有打开。 */ }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
                {
                    // 单次健康检查超时，剩余时间内仍可重试。
                }
                await Task.Delay(200, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>配置里带着会话令牌，只给当前账户读写。</summary>
    private static void TryRestrict(string path)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user == null) return;
            var info = new FileInfo(path);
            var acl = info.GetAccessControl();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Read | FileSystemRights.Write,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(acl);
        }
        catch
        {
            // 收紧失败不阻塞播放
        }
    }

    /// <summary>
    /// 本机能不能解 HEVC：Media Foundation 要有一个已注册的解码器，Windows 上就是那个 HEVC 组件；
    /// 显卡支持硬解只代表能加速，替代不了解码器本身（组件没装时 SourceReader 会找不到解码器）。
    /// </summary>
    public static bool HasHevcDecoder()
    {
        try
        {
            return HevcSupportProbe.IsAvailable();
        }
        catch
        {
            return false;
        }
    }

    // ===== Job Object：父进程死掉时子进程一起结束 =====
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass,
        ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>只做一件事：问系统有没有可用的 HEVC 解码器，不解帧。</summary>
internal static class HevcSupportProbe
{
    public static bool IsAvailable()
    {
        // Windows 上的 HEVC 解码能力来自那个系统组件（OEM 机器常预装，零售机要装一次）。
        // 显卡支持硬解只影响快慢，不构成「能解」：组件没装时 SourceReader 直接找不到解码器。
        return CameraVideoDecoder.CanUseSoftwareMft();
    }
}

