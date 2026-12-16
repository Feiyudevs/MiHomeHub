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

    /// <summary>
    /// 每一路画面当前用的码流档位：流名 → 择优记录。
    ///
    /// 小米画面源的 miss 协议用 0~5 表示档位，但哪一档是主码流各机型不一样：老机型高清在 2，
    /// 新的 3K / 4K 搬到了 3，母婴看护版（chuangmi.camera.066a01，主码流 2880×1620）这种
    /// 连 3 都只给子码流（1280×720）。写死一档必然有机型拿不到最高清，所以开播时按
    /// <see cref="QualityCandidates"/> 逐档试、量真正解出来的画面尺寸，量到最高清那一档就定稿，
    /// 定稿结果按流名和型号记进 quality.json，下次不再白试。
    /// <para>
    /// 摄像机把主码流让给别的会话（米家 App、另一扇窗）时只会回 640×360 这类子码流，
    /// 这种低清结论不落盘，过一会儿按最高档再要一次，不把一路画面整场钉在低清。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, QualityRecord> Quality = new(StringComparer.Ordinal);

    /// <summary>同型号已经量出来的档位：账号里新加的同款摄像头直接从这一档起步。</summary>
    private static readonly Dictionary<string, QualityRecord> QualityByModel = new(StringComparer.Ordinal);

    private static bool _qualityLoaded;

    /// <summary>试档顺序：高清大多在 3，少数机型（母婴看护版这类）在 2，老机型只支持 1/0；0 让摄像机自己定。</summary>
    private static readonly string[] QualityCandidates = ["3", "2", "1", "0"];

    /// <summary>按型号从内嵌档案里取该机真正支持的档位；取不到时用通用顺序。</summary>
    private static Dictionary<string, string[]>? _profileQualities;

    /// <summary>没人试过时的起始档位。</summary>
    private const string PreferredQuality = "3";

    /// <summary>
    /// 面积到这里就算主码流（1080p 及以上）：定稿，不再往下试。
    /// 子码流都在这条线以下（848×480、1280×720），量到这种才继续往上试档 —— 
    /// 门槛定得太高（比如要求量到 3K 才算）会让 1080p 机和门锁猫眼白试好几轮。
    /// </summary>
    private const long MainTierArea = 2_000_000;

    /// <summary>
    /// 量到 720p 就先认这一档，不再为了「也许还有更大的」继续往下换：
    /// 主码流被别的会话占着时摄像机只会回子码流，拿面积一路往下试，最后反而会把整台钉在低档。
    /// </summary>
    private const long GoodEnoughArea = 921_600;

    /// <summary>
    /// 连 720p 都没量到（640×360 这类子码流）时的重试节奏：
    /// 摄像机多半只是把主码流让给了别的会话（米家 App、另一扇窗），过一会儿再按最高档要一次。
    /// 间隔逐次翻倍，最多试这么多次就不再纠缠，免得一直「正在连接」。
    /// </summary>
    private static readonly int[] LowQualityRetryDelaysMs = [8_000, 30_000, 120_000];

    /// <summary>电池供电的摄像机 / 门锁猫眼：一轮择优最多试这么多档，免得反复把它叫醒。</summary>
    private const int BatteryCandidateRounds = 3;

    private sealed class QualityRecord
    {
        /// <summary>这一路当前写进画面源配置的档位。</summary>
        public string Current = PreferredQuality;

        /// <summary>已经试过的档位，不重复试。</summary>
        public readonly HashSet<string> Tried = new(StringComparer.Ordinal);

        /// <summary>试过的档里量到的最大画面，定稿就回到那一档。</summary>
        public long BestArea;
        public string BestQuality = "";
        public int BestWidth;
        public int BestHeight;

        /// <summary>本轮不再换档（进程内的止损，别一直「正在连接」）。</summary>
        public bool Decided;

        /// <summary>结论可落盘：下次启动直接按这一档开播。只有量到主码流的结论才允许落盘。</summary>
        public bool Persisted;

        /// <summary>定稿在低清档后，下一次重新要最高档的时刻与已重试次数。</summary>
        public long RetryAt;
        public int Retries;

        /// <summary>这一轮只是「再要一次最高档」的重试，量完就收，不再把各档重跑一遍。</summary>
        public bool RetryRound;
    }

    private sealed record StreamEntry
    {
        public string Model { get; init; } = "";
        public string Ip { get; init; } = "";
        /// <summary>这一路对应的设备 did：流名可能带镜头后缀，源地址里的 did 仍要写设备自己的。</summary>
        public string Did { get; init; } = "";
        /// <summary>这一路是双摄设备的第二颗镜头（源地址带 channel=2）。</summary>
        public bool Second { get; init; }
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
    /// 画面源里的流名：双摄的两颗镜头各占一路，第二颗加后缀。
    /// 两路是两条独立的 P2P 会话，大屏上才能同屏铺开、不用来回切。
    /// </summary>
    public static string StreamName(string did, bool second)
        => second ? did + SecondSuffix : did;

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

    /// <summary>
    /// 这台摄像头的声音在当前机器上能不能接上。
    /// x6a（家庭屏 6）这类设备要靠画面源主动发 cmdAudioStart 才会出音轨。
    /// Windows / macOS 两个平台内置的都是打过这条补丁的本地构建（见 Assets/camera），所以都能接。
    /// </summary>
    public static bool AudioAvailableFor(MijiaDevice device) => true;

    /// <summary>内置版本号，改资源时同步改这里，旧 exe 会被替换。</summary>
    private static readonly string Version = OperatingSystem.IsMacOS()
        ? "1.9.15-x6a-audio2-talk3-cloud9-zoom1-v6lan1"
        : "1.9.15-x6a-audio1-ptz1-talk3-sd4-cloud12-zoom1-v6lan1";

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
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(did)) return false;
        var name = StreamName(did, second);

        var baseUrl = BaseUrl;
        if (baseUrl.Length > 0)
        {
            try
            {
                using var resp = await Http.GetAsync($"{baseUrl}/api/streams?src={Uri.EscapeDataString(name)}", ct)
                    .ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("producers", out var producers)
                        && producers.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var producer in producers.EnumerateArray())
                        {
                            if (producer.ValueKind != JsonValueKind.Object) continue;
                            // 媒体真正的对端地址：直连就是摄像机自己的内网地址，
                            // 中继或打洞到公网时是外网地址。有它就以它为准。
                            if (producer.TryGetProperty("remote_addr", out var remote)
                                && remote.ValueKind == JsonValueKind.String
                                && remote.GetString() is { Length: > 0 } peer
                                && TryPeerIp(peer, out var peerIp))
                                return IsLanAddress(peerIp, localIp);
                            if (!producer.TryGetProperty("url", out var url)) continue;
                            var target = url.GetString() ?? "";
                            // 配置里带会话令牌，只取 @ 后面的地址部分，日志里不打整串
                            return IsLanTarget(target, localIp);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 超时按「接口没给答案」处理，落到配置兜底
            }
            catch
            {
                // 同上
            }
        }

        // 动态登记未必已写回磁盘。使用准确的流名，避免把同一设备另一颗镜头的线路当成当前线路。
        lock (Gate)
            return _baseUrl == baseUrl && Configured.TryGetValue(name, out var source)
                   && IsLanTarget(source, localIp);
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
                if (string.IsNullOrEmpty(c.Did) || string.IsNullOrEmpty(c.LocalIp)) continue;
                var entry = new StreamEntry
                {
                    Did = c.Did,
                    Model = c.CameraStreamModel,
                    Ip = RecentAddressLocked(c.Did, c.LocalIp) ?? c.LocalIp,
                    VideoOnly = c.IsCameraVideoOnly,
                    StartAudio = c.IsCameraAudioStart,
                    QualityProbe = c.SupportsQualityProbe,
                    Battery = c.IsBatteryCamera,
                };
                Streams[StreamName(c.Did, false)] = entry;
                if (IsDualLens(c)) Streams[StreamName(c.Did, true)] = entry with { Second = true };
            }
        }
    }

    /// <summary>这台要不要当双摄处理：用户选择 ?? 型号默认（和大屏、切换键同一套判断）。</summary>
    public static bool IsDualLens(MijiaDevice device)
        => device.IsCamera &&
           (AppSettingsStore.GetCameraDualLensChoice(device.Did) ?? device.IsCameraDualLensDefault);

    /// <summary>
    /// 确保画面源在跑，并把这台摄像机的流登记进去。返回可直接播放的 api 根地址。
    /// 失败时给出可读原因，界面直接显示。
    /// </summary>
    public static Task<(bool ok, string baseUrl, string error)> EnsureAsync(
        MijiaDevice device, CancellationToken ct = default, bool secondLens = false,
        Action<bool>? onWaking = null)
        => EnsureCoreAsync(device, ct, secondLens, reconnect: false, onWaking: onWaking);

    /// <summary>重连时重新读取本机端口、补回丢失的登记，并保留仍有其他窗口观看的流。</summary>
    internal static Task<(bool ok, string baseUrl, string error)> EnsureLiveReconnectAsync(
        MijiaDevice device, CancellationToken ct, bool secondLens = false,
        CameraOpenHistory missedFrames = default, Action<bool>? onWaking = null)
        => EnsureCoreAsync(device, ct, secondLens, reconnect: true, missedFrames: missedFrames, onWaking: onWaking);

    private static async Task<(bool ok, string baseUrl, string error)> EnsureCoreAsync(
        MijiaDevice device, CancellationToken ct, bool secondLens, bool reconnect,
        CameraOpenHistory missedFrames = default, Action<bool>? onWaking = null)
    {
        ct.ThrowIfCancellationRequested();
        var host = MijiaAuth.LoadOrEmpty();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        var ip = device.LocalIp;

        // 这一路刚在别处刷新过地址（局域网地址过期，已经向云端要过新的）：
        // 别再拿设备对象上那份旧的去连，否则下一次打开又打在没人应答的地址上
        string? refreshed;
        lock (Gate) refreshed = RecentAddressLocked(device.Did, ip);
        if (!string.IsNullOrEmpty(refreshed))
        {
            ip = refreshed;
            if (!string.Equals(device.LocalIp, refreshed, StringComparison.Ordinal)) device.LocalIp = refreshed;
        }

        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token))
            return (false, "", "还没有米家登录态：先在设置里扫码登录一次，画面源要用它去局域网握手。");
        if (AppSettingsStore.CameraLanOnly && (!OnSameLan(ip) || ProbeRoute != null))
            return (false, "", LocalNetworkRequired);
        // 外网设备不一定上报本地地址。占位地址只用于拼接 URL，实际地址由云端提供。
        if (string.IsNullOrEmpty(ip)) ip = "0.0.0.0";

        var name = StreamName(device.Did, secondLens);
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
                Model = device.CameraStreamModel,
                Ip = ip,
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
            return (false, baseUrl, "内置画面源没有在 8 秒内就绪：端口可能被占用或被安全软件拦了，稍后重试。");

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
            await CameraWake.EnsureAwakeAsync(device, ct, host, onWaking).ConfigureAwait(false);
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
        var host = MijiaAuth.LoadOrEmpty();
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
    /// 失败原因直接给界面，不抛异常。
    /// </summary>
    public static async Task<string?> MoveAsync(string did, int operation, CancellationToken ct = default)
    {
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return "画面源还没起来";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/xiaomi/motor?src={Uri.EscapeDataString(did)}&operation={operation}");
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
    /// 给带变焦镜头的摄像头设光学 / 混合变焦倍率（value = 倍率 ×10，10 = 1 倍）。
    /// 命令走这一路流已经握住的 P2P 会话，画面没播就发不了；没有变焦镜头的摄像头收到也只是忽略。
    /// 失败原因直接给界面，不抛异常。
    /// </summary>
    public static async Task<string?> ZoomAsync(string did, int value, CancellationToken ct = default)
    {
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return "画面源还没起来";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/xiaomi/zoom?src={Uri.EscapeDataString(did)}&value={value}");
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
        string did, oldIp, baseUrl, uid;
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
            }
            else if (Streams.TryGetValue(streamName, out var live) && !Playbacks.ContainsKey(PlaybackStreamName(live.Did)))
            {
                did = live.Did;
                oldIp = live.Ip;
            }
            else return "";

            baseUrl = _baseUrl;
            uid = _uid;
            // 另一颗镜头刚更新过地址就复用。同一台一分钟内只查一次。
            fresh = RecentAddressLocked(did, oldIp);
            fetch = !LastAddressRefresh.TryGetValue(did, out var stamp) || Environment.TickCount64 - stamp >= 60_000;
            if (fetch) LastAddressRefresh[did] = Environment.TickCount64;
        }

        if (fetch) fresh = ReadDeviceAddress(did, uid, ct);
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
            var auth = MijiaAuth.LoadOrEmpty();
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

    private static string NetSignature()
    {
        var locals = CameraNetDiagnostics.LocalIPv4();
        if (locals.Count == 0) return "";
        return string.Join("|", locals.Select(l => l.Ip).OrderBy(ip => ip, StringComparer.Ordinal));
    }

    private static CameraLiveRoute? ChooseRouteLocked(string name, string did, string ip,
        bool forceCloud = false, bool forceRelay = false)
    {
        var fallback = IsCloudFallbackLocked(name);
        return CameraLiveRouting.Select(AppSettingsStore.CameraLanOnly, OnSameLan(ip),
            forceCloud || fallback, forceRelay || (!forceCloud && fallback && RelayFallback.Contains(name)),
            RelayAvailableLocked(did), ProbeRoute);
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
        lock (Gate)
        {
            if (Playbacks.TryGetValue(streamName, out var playback))
                streamName = StreamName(playback.Did, false);
            ClearFallbackLocked(streamName);
        }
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
        var name = StreamName(entry.Did, entry.Second);
        var sb = new StringBuilder();
        sb.Append("xiaomi://").Append(uid).Append(":cn@").Append(entry.Ip)
            .Append("?did=").Append(entry.Did).Append("&model=").Append(entry.Model);
        if (localRetry && !OnSameLan(entry.Ip)) return null;
        var route = localRetry
            ? CameraLiveRouting.Select(AppSettingsStore.CameraLanOnly, sameLan: true)
            : ChooseRouteLocked(name, entry.Did, entry.Ip, forceCloud, forceRelay);
        if (route == null) return null;
        sb.Append(route.Value.Query());
        // 码流档位：一律显式写，值由「按实测画面择优」定下来。
        // 不写就是画面源默认的 2，新机型上那是子码流，画面糊成 480p / 720p。
        sb.Append("&subtype=").Append(QualityFor(name));
        sb.Append(LiveLensQuery(entry.Second, AppSettingsStore.GetCameraLens(entry.Did),
            entry.VideoOnly, entry.StartAudio));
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

            if (root.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in devices.EnumerateObject())
                {
                    var rec = ReadRecord(item.Value);
                    if (rec != null) Quality[item.Name] = rec;
                }
            }
            if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in models.EnumerateObject())
                {
                    var rec = ReadRecord(item.Value);
                    // 只认「这个型号量到过主码流」的记录；子码流的旧记录不能再扩散给同款设备
                    if (rec is { Persisted: true }) QualityByModel[item.Name] = rec;
                }
            }

            // 老版本是平铺的 {"did":"2"}：只当成「这台先从 2 起步」，仍然要重新择优，
            // 不然当年被网络抖动钉在子码流上的机型永远翻不了身。
            foreach (var item in root.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || Quality.ContainsKey(item.Name)) continue;
                Quality[item.Name] = new QualityRecord { Current = item.Value.GetString() ?? PreferredQuality };
            }
        }
        catch
        {
            // 记录读不出来就全档重走一遍，最多第一次慢一点
        }
    }

    private static QualityRecord? ReadRecord(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty("q", out var q)) return null;
        var quality = q.GetString();
        if (string.IsNullOrEmpty(quality)) return null;

        var rec = new QualityRecord { Current = quality, BestQuality = quality };
        rec.Tried.Add(quality);
        if (el.TryGetProperty("w", out var w) && w.ValueKind == JsonValueKind.Number) rec.BestWidth = w.GetInt32();
        if (el.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.Number) rec.BestHeight = h.GetInt32();
        rec.BestArea = (long)rec.BestWidth * rec.BestHeight;
        // 只有「量到至少 720p 并定稿」的结论才认：旧版本把 480p 子码流也钉死过，
        // 那种记录继续信下去会让这台永远停在低档，这次启动重新按最高档试一遍。
        if (rec.BestArea >= GoodEnoughArea &&
            el.TryGetProperty("decided", out var d) && d.ValueKind == JsonValueKind.True)
        {
            rec.Persisted = true;
            rec.Decided = true;
        }
        return rec;
    }

    private static void SaveQualityLocked()
    {
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "camera");
            Directory.CreateDirectory(dir);

            var root = new JsonObject();
            var devices = new JsonObject();
            foreach (var (name, rec) in Quality)
            {
                if (rec.Persisted) devices[name] = WriteRecord(rec);
            }
            var models = new JsonObject();
            foreach (var (model, rec) in QualityByModel)
            {
                if (rec.Persisted && rec.BestArea > 0) models[model] = WriteRecord(rec);
            }
            root["devices"] = devices;
            root["models"] = models;

            File.WriteAllText(QualityFile, root.ToJsonString(), new UTF8Encoding(false));
        }
        catch
        {
            // 记不下来最多下次多试几档，不阻塞播放
        }
    }

    private static JsonObject WriteRecord(QualityRecord rec) => new()
    {
        ["q"] = rec.Current,
        ["w"] = rec.BestWidth,
        ["h"] = rec.BestHeight,
        ["decided"] = rec.Persisted,
    };

    /// <summary>加载内嵌的机型档位表：型号 → 支持的档位（从高到低）。</summary>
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

    /// <summary>这一路该试哪些档位：有型号档案就只试它支持的，避免盲发 3 档黑屏。</summary>
    private static string[] CandidatesFor(StreamEntry entry)
        => entry.Model.Length > 0 && ProfileQualities().TryGetValue(entry.Model, out var values) && values.Length > 0
            ? values
            : QualityCandidates;

    /// <summary>这一路的起始档位：型号档案里支持的最高档。</summary>
    private static string DefaultQualityFor(string model)
        => model.Length > 0 && ProfileQualities().TryGetValue(model, out var values) && values.Length > 0
            ? values[0]
            : PreferredQuality;

    /// <summary>这一路当前的码流档位（流名，双摄带镜头后缀那一路各自记）。</summary>
    public static string QualityFor(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return PreferredQuality;
        lock (Gate)
        {
            EnsureQualityLoadedLocked();
            return RecordForLocked(streamName).Current;
        }
    }

    /// <summary>同型号已经量到过的最大画面；没有档案记录就是 0。</summary>
    private static long KnownModelBestLocked(StreamEntry entry)
        => entry.Model.Length > 0 && QualityByModel.TryGetValue(entry.Model, out var known) ? known.BestArea : 0;

    /// <summary>
    /// 这一路还在择优中：调用方（解码器）要为它继续试下一档。
    /// 没在画面源登记过的流（SD 回看那一路）不受档位管，直接算定稿。
    /// </summary>
    public static bool NeedsQualityProbe(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            EnsureQualityLoadedLocked();
            // SD 回看那一路没在画面源登记；触屏音箱、家庭屏这类不吃档位参数，也别去试
            if (!Streams.TryGetValue(streamName, out var entry) || !entry.QualityProbe) return false;
            return !RecordForLocked(streamName).Decided;
        }
    }

    /// <summary>
    /// 把这一档的结果交给择优机：<paramref name="width"/> × <paramref name="height"/> 是真正解出来的画面尺寸，
    /// 这一档没打通或迟迟没出画面就传 0。量到主码流、或者各档都试过，就定稿（最佳档不是最后试的那档时换回去）。
    /// 返回 true = 已经换到下一档、画面源配置改好了，调用方要重开这一路。
    /// </summary>
    public static bool NoteQualityResult(string streamName, int width, int height)
    {
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            EnsureQualityLoadedLocked();
            if (!Streams.TryGetValue(streamName, out var entry)) return false;
            var rec = RecordForLocked(streamName);
            if (rec.Decided) return false;

            rec.Tried.Add(rec.Current);
            var area = (long)Math.Max(0, width) * Math.Max(0, height);
            if (area > rec.BestArea)
            {
                rec.BestArea = area;
                rec.BestQuality = rec.Current;
                rec.BestWidth = width;
                rec.BestHeight = height;
            }

            var seen = area > 0 ? $"{width}×{height}" : "没出画面";
            // 机型档案里量到过更大的画面：别停在眼前这一档，接着试到追上那个尺寸为止
            var knownBest = KnownModelBestLocked(entry);
            if (area >= Math.Max(MainTierArea, knownBest))
            {
                SettleLocked(streamName, rec, entry, "已到最高档");
                return false;
            }
            // 重试轮只是再要一次最高档，量完就收：各档上一轮已经试过了
            if (rec.RetryRound)
            {
                SettleLocked(streamName, rec, entry, "重试最高档");
                return false;
            }
            // 720p 且机型也没量到过更大的：这台机器给到这就是上限，认下来
            if (area >= GoodEnoughArea && knownBest <= area)
            {
                SettleLocked(streamName, rec, entry, "已是高清");
                return false;
            }

            string? next = null;
            // 电池机每唤醒一次要十几秒、也费电：一轮择优最多试三档就收尾，不把 0~3 全跑一遍
            var candidates = CandidatesFor(entry);
            var rounds = entry.Battery ? Math.Min(BatteryCandidateRounds, candidates.Length) : candidates.Length;
            if (rec.Tried.Count < rounds)
            {
                foreach (var candidate in candidates)
                {
                    if (rec.Tried.Contains(candidate)) continue;
                    next = candidate;
                    break;
                }
            }
            if (next == null)
            {
                var capped = entry.Battery && rec.Tried.Count < candidates.Length;
                SettleLocked(streamName, rec, entry, capped ? "电池机只试三档" : "各档都试过");
                return false;
            }

            var from = rec.Current;
            rec.Current = next;
            ApplyQualityLocked(entry);
            CameraOpenLog.Write($"清晰度择优 {entry.Did}（{entry.Model}）：{from} 档 {seen}，改试 {next} 档");
            return true;
        }
    }

    /// <summary>择优没跑完也不等了（首帧太慢 / 总预算用完）：按目前量到的最好一档收尾。</summary>
    public static void SettleQuality(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return;
        lock (Gate)
        {
            EnsureQualityLoadedLocked();
            if (!Streams.TryGetValue(streamName, out var entry)) return;
            var rec = RecordForLocked(streamName);
            if (rec.Decided) return;
            SettleLocked(streamName, rec, entry, "择优超时");
        }
    }

    /// <summary>
    /// 定稿在低清档的重试到点了：调用方（解码器）按最高档重开这一路，再向摄像机要一次高清。
    /// 主码流被别的会话占着时摄像机只会回子码流，过一会儿再要是唯一能把高清拿回来的办法。
    /// </summary>
    public static bool TakeLowQualityRetry(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            EnsureQualityLoadedLocked();
            if (!Streams.TryGetValue(streamName, out var entry) || !entry.QualityProbe) return false;
            if (!Quality.TryGetValue(streamName, out var rec)) return false;
            if (rec.RetryAt == 0 || Environment.TickCount64 < rec.RetryAt) return false;
            rec.RetryAt = 0;
            return true;
        }
    }

    /// <summary>
    /// 定稿：把最佳档写回配置，再决定这个结论能不能落盘钉死。
    /// 只认「各档都试过、并且量到至少 720p」的结论：640×360 这类子码流多半是主码流被别的会话占着，
    /// 钉死会让这台（和按型号扩散的同款）永远停在低清，这种结论只在低清档上排一次重试。
    /// </summary>
    private static void SettleLocked(string streamName, QualityRecord rec, StreamEntry entry, string reason)
    {
        rec.Decided = true;
        rec.RetryRound = false;

        if (rec.BestArea > 0 && rec.BestQuality.Length > 0 && rec.BestQuality != rec.Current)
        {
            rec.Current = rec.BestQuality;
            ApplyQualityLocked(entry);
        }
        else if (rec.BestArea == 0)
        {
            // 全程没量到画面：没有任何证据说明低档更好，回这台机型的最高档，
            // 别把这一路留在最后试的那一档（往往是列表里最低的 0 档）
            var top = CandidatesFor(entry)[0];
            if (top != rec.Current)
            {
                rec.Current = top;
                ApplyQualityLocked(entry);
            }
        }

        // 预算用完的收尾不算结论：那一轮各档没试完，落盘会把没试到的高清档永远挡掉。
        // 各档都试过、也量到至少 720p 的结论可以落盘（这台机器的上限就是这一档）；
        // 连 720p 都没到的先不落盘，下面另排重试，下次启动也重新按最高档试。
        var conclusive = reason is "各档都试过" or "已是高清" or "已到最高档" or "重试最高档" or "电池机只试三档";
        rec.Persisted = conclusive && rec.BestArea >= GoodEnoughArea;

        // 连 720p 都没量到（640×360 这类子码流）：摄像机多半只是把主码流让给了别的会话。
        // 这一轮先按最好的一档播着，过一会儿再按最高档要一次，不把这一路钉死在低清。
        // 电池机唤醒一次很贵、也不适合频繁重连，不参与这种重试。
        if (rec.BestArea < GoodEnoughArea
            && reason != "择优超时"
            && !entry.Battery
            && entry.QualityProbe
            && rec.Retries < LowQualityRetryDelaysMs.Length)
        {
            rec.RetryAt = Environment.TickCount64 + LowQualityRetryDelaysMs[rec.Retries];
            rec.Retries++;
            rec.RetryRound = true;
            var top = CandidatesFor(entry)[0];
            if (top != rec.Current)
            {
                rec.Current = top;
                ApplyQualityLocked(entry);
            }
            rec.Tried.Clear();
            CameraOpenLog.Write($"清晰度暂定低清 {entry.Did}（{entry.Model}）：{rec.Retries} 次后重试最高档");
        }

        if (rec.BestArea > 0)
        {
            // 同型号的档案只往上记：这台这次量到的小尺寸（可能只是主码流被别人占着）
            // 不能把同款已经量到的更清晰结果覆盖掉，否则同款下一台就跟着降档。
            if (rec.Persisted && entry.QualityProbe && rec.BestArea >= KnownModelBestLocked(entry))
            {
                QualityByModel[entry.Model] = new QualityRecord
                {
                    Current = rec.Current,
                    BestArea = rec.BestArea,
                    BestQuality = rec.BestQuality,
                    BestWidth = rec.BestWidth,
                    BestHeight = rec.BestHeight,
                    Persisted = true,
                };
            }
            SaveQualityLocked();
        }

        var seen = rec.BestArea > 0 ? $"{rec.BestWidth}×{rec.BestHeight}" : "全程没出画面";
        var note = rec.Persisted ? "" : "，先不落盘，下次接着试";
        CameraOpenLog.Write($"清晰度定稿 {entry.Did}（{entry.Model}）：用 {rec.Current} 档（{seen}，{reason}）{note}");
    }

    /// <summary>
    /// 这一路当前的档位记录：新流先按同型号已量到的那一档起步，
    /// 但「同款量过」只当参考，这台自己量一次才算数（同一个型号的几台机器画质可能不一样）。
    /// </summary>
    private static QualityRecord RecordForLocked(string streamName)
    {
        if (Quality.TryGetValue(streamName, out var existing))
        {
            // 旧版本可能给老机型记过 3 档；档案说它不支持就拉回最高支持档，
            // 否则这条坏记录会一直把画面挡在黑屏。
            if (Streams.TryGetValue(streamName, out var current))
            {
                var supported = CandidatesFor(current);
                if (!supported.Contains(existing.Current)) existing.Current = supported[0];
            }
            return existing;
        }

        var rec = new QualityRecord();
        if (Streams.TryGetValue(streamName, out var entry))
        {
            rec.Current = DefaultQualityFor(entry.Model);
            if (entry.Model.Length > 0 && QualityByModel.TryGetValue(entry.Model, out var known))
            {
                var supported = CandidatesFor(entry);
                rec.Current = supported.Contains(known.Current) ? known.Current : supported[0];
            }
        }
        Quality[streamName] = rec;
        return rec;
    }

    /// <summary>把这一路的档位写进画面源配置（换档 / 定稿用），旧会话随之放掉。</summary>
    private static void ApplyQualityLocked(StreamEntry entry)
    {
        if (_baseUrl.Length == 0 || _uid.Length == 0) return;
        // 换档不能把已经改走云端的那一路又写回局域网直连：下一格画面马上又要在那儿超时
        ReplaceStreamLocked(entry, StreamUrl(entry, _uid));
    }

    /// <summary>用同名 PUT 原子替换，避免在 DELETE 和 PUT 之间丢掉并发请求。</summary>
    private static bool ReplaceStreamLocked(StreamEntry entry, string? src, bool reuseActive = false,
        CancellationToken ct = default)
    {
        var name = StreamName(entry.Did, entry.Second);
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
            var name = StreamName(entry.Did, entry.Second);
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

    private static async Task<bool> WaitReadyAsync(string baseUrl, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            while (true)
            {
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

