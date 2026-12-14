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

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly HttpClient HttpPlayback = new() { Timeout = TimeSpan.FromSeconds(15) };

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
    /// 新来一台不在其中才需要重启画面源；设备换了局域网地址、或用户改了观看方式，
    /// 靠这里对比出地址变了，就地换掉那一路，不用重启。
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
    /// <see cref="QualityCandidates"/> 逐档试、量真正解出来的画面尺寸，到了主码流就定稿，
    /// 定稿结果按流名和型号记进 quality.json，下次不再白试。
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

    /// <summary>各档都只量到子码流时，要连量满这么多轮才认这台真的只有这么高（不落盘前每轮都重看）。</summary>
    private const int SubTierRounds = 3;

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

        /// <summary>结论可落盘：下次启动直接按这一档开播。</summary>
        public bool Persisted;

        /// <summary>「各档都试过但仍不到主码流」的轮数，攒满 <see cref="SubTierRounds"/> 轮才认。</summary>
        public int LowTries;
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
        /// <summary>这一路这次开流走的链路；由大屏标题栏「下次连接」写入。</summary>
        public CameraLinkMode LinkMode { get; init; } = CameraLinkMode.Auto;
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

        string uid, liveName;
        lock (Gate)
        {
            uid = _uid;
            liveName = StreamName(device.Did, false);
        }
        if (string.IsNullOrEmpty(uid))
            return (false, "", ensure.baseUrl, "画面源还没有拿到账号，稍后重试。");

        // 回看和直播不能并行：先把实时流摘掉，摄像机会立刻放掉那条会话。
        ResetStream(liveName);
        await Task.Delay(250, ct).ConfigureAwait(false);

        var name = PlaybackStreamName(device.Did);
        var sb = new StringBuilder();
        sb.Append("xiaomi://").Append(uid).Append(":cn@").Append(device.LocalIp)
            .Append("?did=").Append(device.Did)
            .Append("&model=").Append(device.Model)
            .Append("&playback=").Append(startUnix)
            .Append("&speed=").Append(Math.Clamp(speed, 1, 16))
            .Append("&channel=").Append(channel);
        // 只有视频：高倍速下设备不一定推音频，画面源等音轨会报 no audio 把整条流一起废掉。
        // 正常倍速观看时保留音频，声音由 RTSP 那条路单独接（mp4 里只有视频轨）。
        if (!withAudio) sb.Append("&audio=0");
        if (UseCloud(device.LocalIp)) sb.Append("&p2p=cloud");
        var src = sb.ToString();

        try
        {
            using (var del = await HttpPlayback.DeleteAsync(
                       $"{ensure.baseUrl}/api/streams?src={Uri.EscapeDataString(name)}", ct)
                       .ConfigureAwait(false))
            {
                // 没有旧流也继续
            }
            var url = $"{ensure.baseUrl}/api/streams?name={Uri.EscapeDataString(name)}" +
                      $"&src={Uri.EscapeDataString(src)}";
            using var resp = await HttpPlayback.PutAsync(url, null, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, "", ensure.baseUrl, $"回看流没有挂上：HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, "", ensure.baseUrl, "回看流没有挂上：" + ex.GetBaseException().Message);
        }

        return (true, name, ensure.baseUrl, "");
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
        lock (Gate) baseUrl = _baseUrl;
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
        ? "1.9.15-x6a-audio2-talk3-cloud8"
        : "1.9.15-x6a-audio1-ptz1-talk3-sd3-cloud11";

    private static string VersionStamp => Version;

    /// <summary>两个平台的内置构建都带「主动开麦」补丁。</summary>
    private static bool AudioStartSupported => true;

    public static string BaseUrl
    {
        get { lock (Gate) return _baseUrl; }
    }

    /// <summary>取流组件在数据目录里的位置：放行防火墙时要指名这个文件。</summary>
    public static string ExePath => Path.Combine(AppPaths.Dir, "camera", ExeName);

    /// <summary>
    /// 画面源日志尾部最近一次失败，按断在哪一段分三档：鉴权被拒、端口没连上、连上了不回话。
    /// 这份日志是所有摄像头共用的，所以只在刚写过（窗口内）才认，
    /// 免得拿上一次的旧错误去解释这一次打不开。
    /// </summary>
    public static (CameraStreamFaultKind Kind, string Line) RecentStreamFault(TimeSpan window)
    {
        try
        {
            var path = Path.Combine(AppPaths.LogsDir, "go2rtc.log");
            if (!File.Exists(path)) return (CameraStreamFaultKind.None, "");
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > window) return (CameraStreamFaultKind.None, "");

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var take = (int)Math.Min(fs.Length, 8192);
            if (take <= 0) return (CameraStreamFaultKind.None, "");
            fs.Seek(-take, SeekOrigin.End);

            var text = new StreamReader(fs, Encoding.UTF8).ReadToEnd();
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                // 只看报错行：日志里 INFO 的地址、端口不参与归因
                if (!line.Contains("error", StringComparison.OrdinalIgnoreCase)) continue;
                var lower = line.ToLowerInvariant();

                var kind = CameraStreamFaultKind.None;
                // 具体原因优先交给共享的识别器（同一套关键词，别在两处各养一份）
                kind = CameraStreamFailure.GuessFault(line);
                if (kind != CameraStreamFaultKind.None)
                {
                    return (kind, line.Length > 200 ? line[..200] : line);
                }
                if (lower.Contains("rpc response code error") || lower.Contains("rpc handshake")
                    || lower.Contains("auth error") || lower.Contains("auth:"))
                    kind = CameraStreamFaultKind.Auth;
                else if (lower.Contains("cs2: cloud"))
                    kind = CameraStreamFaultKind.Remote;
                // 「拨号」失败：连都没连上（被拦的出站也是长这样，所以这一档要把防火墙留在话里）
                else if (lower.Contains("dial tcp") || lower.Contains("connection refused")
                         || lower.Contains("no route to host") || lower.Contains("unreachable"))
                    kind = CameraStreamFaultKind.NoPort;
                // 「读」超时 / 对端掐断：三次握手成了，摄像机却不回包
                else if (lower.Contains("read raw") || lower.Contains("read media") || lower.Contains("read tcp")
                         || lower.Contains("i/o timeout") || lower.Contains("forcibly closed")
                         || lower.Contains("connection reset") || lower.Contains("broken pipe")
                         || lower.Contains("eof"))
                    kind = CameraStreamFaultKind.NoReply;

                if (kind == CameraStreamFaultKind.None) continue;
                return (kind, line.Length > 200 ? line[..200] : line);
            }
        }
        catch
        {
            // 日志读不到就不参与归因，按原来的网络体检说
        }
        return (CameraStreamFaultKind.None, "");
    }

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
                using var resp = await Http.GetAsync(baseUrl + "/api/streams", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty(name, out var stream)
                        && stream.TryGetProperty("producers", out var producers)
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

        // 接口里还没有这一路（刚点开、画面源还没建好）就看配置：
        // 我们写进去的 producer 地址就是设备自己的局域网地址
        return IsLanFromConfig(did, localIp);
    }

    /// <summary>从画面源配置里找这一路：`did: "xiaomi://uid:token@192.168.31.254?did=…"`。</summary>
    private static bool IsLanFromConfig(string did, string? localIp)
    {
        try
        {
            var path = Path.Combine(Path.Combine(AppPaths.Dir, "camera"), "go2rtc.yaml");
            if (!File.Exists(path)) return false;
            var marker = "did=" + did;
            foreach (var line in File.ReadLines(path))
            {
                // 令牌段（xiaomi: 下的 did: token）既没有 @ 也没有 did=，跳过
                if (!line.Contains('@', StringComparison.Ordinal)) continue;
                if (!line.Contains(marker, StringComparison.Ordinal)) continue;
                var at = line.IndexOf('@');
                return IsLanTarget("x://" + line[(at + 1)..], localIp);
            }
        }
        catch
        {
            // 配置读不到就当不是，标签不亮总好过乱亮
        }
        return false;
    }

    /// <summary>xiaomi://uid:token@192.168.31.254?did=… → 取 host，内网地址（和设备自己报的局域网地址一致）才算局域网。
    /// 只在流还没跑起来、接口没给对端地址时用：源地址带 p2p=cloud 是云端信令，主机名只是占位。</summary>
    private static bool IsLanTarget(string url, string? localIp)
    {
        if (url.Contains("p2p=cloud", StringComparison.OrdinalIgnoreCase)) return false;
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
        return IPAddress.TryParse(text[..at].Trim('[', ']'), out ip);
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
                    Model = c.Model,
                    Ip = c.LocalIp,
                    VideoOnly = c.IsCameraVideoOnly,
                    StartAudio = c.IsCameraAudioStart,
                    QualityProbe = c.SupportsQualityProbe,
                    Battery = c.IsBatteryCamera,
                };
                // 单路看（详情 / 独立窗）：按本机记的镜头选哪一颗
                Streams[StreamName(c.Did, false)] = entry with { Second = false };
                // 双摄：第二颗镜头也登记一路，大屏要用它同屏铺开；没被拉流时画面源不会去握手，不占资源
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
    public static async Task<(bool ok, string baseUrl, string error)> EnsureAsync(
        MijiaDevice device, CancellationToken ct = default, bool secondLens = false,
        CameraLinkMode linkMode = CameraLinkMode.Auto)
    {
        var host = MijiaAuth.LoadOrEmpty();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        var ip = device.LocalIp;

        // 自检探针仍在用 ForceRelay / ForceCloud 控制通道；显式中继优先于下拉里的普通模式。
        if (ForceRelay) linkMode = CameraLinkMode.Relay;

        // 这一路刚在别处刷新过地址（局域网地址过期，已经向云端要过新的）：
        // 别再拿设备对象上那份旧的去连，否则下一次打开又打在没人应答的地址上
        if (RefreshedIps.TryGetValue(device.Did, out var refreshed) && refreshed.Length > 0)
        {
            ip = refreshed;
            if (!string.Equals(device.LocalIp, refreshed, StringComparison.Ordinal)) device.LocalIp = refreshed;
        }

        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token))
            return (false, "", "还没有米家登录态：先在设置里扫码登录一次，画面源要用它去局域网握手。");
        if (string.IsNullOrEmpty(ip))
        {
            // 显式选了局域网：没有地址就是没法直连，别拿 0.0.0.0 去碰运气。
            if (linkMode == CameraLinkMode.Lan)
                return (false, "", "当前选择局域网连接，但这台摄像机还没有局域网地址：先在米家 App 里打开一次画面，让它上报地址再回来重试。");
            // 云端设备不一定有局域网地址（换了网、路由器没上报、跨城市访问）。
            // 只开局域网时确实没法看；允许云端时给个占位地址继续走 p2p=cloud，
            // 不能让「没有 LAN IP」直接变成「打不开」。
            if (linkMode == CameraLinkMode.Auto
                && AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewLan && !ForceCloud)
                return (false, "", "这台摄像机还没有局域网地址：先在米家 App 里打开一次画面，让它上报地址再回来重试。");
            ip = "0.0.0.0";
        }

        // 观看方式卡一道：只开局域网时，不在同一网络就别去云端中继。
        // 标题栏显式选了打洞 / 中继，就是用户明确要绕开这个限制。
        if (linkMode == CameraLinkMode.Lan)
        {
            if (!OnSameLan(ip))
                return (false, "",
                    "当前选择局域网连接，但这台摄像机和本机不在同一网络；要远程看，把标题栏「下次连接」改成自动、打洞或中继。");
        }
        else if (linkMode == CameraLinkMode.Auto)
        {
            var scope = CheckViewScope(ip);
            if (!scope.ok) return (false, "", scope.error);
        }

        // 电池设备（门锁、电池摄像机）平时在睡：不叫醒它，打洞包发过去没人接，
        // 中继会话建起来也没人往里推流——「云里查得到、画面怎么都打不开」多半就是它还没醒。
        if (device.IsBatteryCamera && !OnSameLan(ip))
            await CameraWake.EnsureAwakeAsync(device, ct).ConfigureAwait(false);

        string exe;
        try { exe = EnsureBinary(); }
        catch (Exception ex) { return (false, "", BinaryErrorText(ex)); }

        var name = StreamName(device.Did, secondLens);

        lock (Gate)
        {
            Streams[name] = new StreamEntry
            {
                Did = device.Did,
                Second = secondLens,
                Model = device.Model,
                Ip = ip,
                VideoOnly = device.IsCameraVideoOnly,
                StartAudio = device.IsCameraAudioStart,
                QualityProbe = device.SupportsQualityProbe,
                Battery = device.IsBatteryCamera,
                LinkMode = linkMode,
            };

            bool alive;
            try { alive = _process is { HasExited: false }; }
            catch { alive = false; }

            // 进程活着就用它的接口补流，不为了补一路重启：重启会把正在播的其余几路一起掐断，
            // 重连又要等一轮 P2P 握手，大屏上就表现为「另外两格一直正在连接」。
            if (alive)
            {
                var entry = Streams[name];
                var desired = StreamUrl(entry, uid, forceCloud: IsCloudFallbackLocked(name));
                if (!Configured.TryGetValue(name, out var current))
                {
                    if (!TryAddStreamLocked(entry, uid))
                    {
                        StopLocked();
                        alive = false;
                    }
                }
                // 设备换了局域网地址、或者观看方式从局域网改成云端（反之亦然）：这一路要按新地址重写。
                // 不重写的话画面源会一直拿旧的 IP / 通道去连，用户刷新设备列表、改成云端都不生效，
                // 看起来就是「怎么都打不开」。
                else if (!string.Equals(current, desired, StringComparison.Ordinal))
                {
                    if (!ReplaceStreamLocked(entry, desired))
                    {
                        StopLocked();
                        alive = false;
                    }
                    else
                    {
                        CameraOpenLog.Write($"画面源换了这一路的地址 {name}（设备地址或观看方式变了）");
                    }
                }
            }

            if (!alive)
            {
                try
                {
                    StartProcess(exe, uid, token);
                }
                catch (Exception ex)
                {
                    return (false, "", BinaryErrorText(ex, "启动内置画面源失败"));
                }
            }
        }

        var baseUrl = BaseUrl;
        if (!await WaitReadyAsync(baseUrl, ct).ConfigureAwait(false))
            return (false, baseUrl, "内置画面源没有在 8 秒内就绪：端口可能被占用或被安全软件拦了，稍后重试。");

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
        lock (Gate)
        {
            Configured.Clear();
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
    /// 按当前通道把这一路删掉重加一次：把画面源里可能残留的失败会话清干净。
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
            if (!Streams.TryGetValue(streamName, out var entry)) return false;
            var src = StreamUrl(entry, _uid, forceCloud: IsCloudFallbackLocked(streamName));
            return ReplaceStreamLocked(entry, src);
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

    /// <summary>
    /// 画面源已经在跑时，用它的 HTTP 接口把这一路补进配置（不重启进程）。
    /// 成功返回 true；接口不认 / 超时返回 false，调用方再退回重启。
    /// </summary>
    private static bool TryAddStreamLocked(StreamEntry entry, string uid)
    {
        var name = StreamName(entry.Did, entry.Second);
        if (_baseUrl.Length == 0) return false;
        try
        {
            var src = StreamUrl(entry, uid);
            var url = $"{_baseUrl}/api/streams?name={Uri.EscapeDataString(name)}&src={Uri.EscapeDataString(src)}";
            using var resp = Http.PutAsync(url, null).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                Configured[name] = src;
                return true;
            }

            // 有的版本在回写 config 时会报 400（尤其是 streams 还是空 map 的时候），
            // 但内存里的流其实已经加上了；以 /api/streams 的实际结果为准。
            using var check = Http.GetAsync(_baseUrl + "/api/streams").GetAwaiter().GetResult();
            if (!check.IsSuccessStatusCode) return false;
            var body = check.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty(name, out _)) return false;
            Configured[name] = src;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>自检用：强制走云端信令，不看本机是否同网段。</summary>
    public static bool ForceCloud { get; set; }

    /// <summary>
    /// 自检用：只走中继（画面源那边是 `p2p=relay`），不参与自动回退。
    /// 只给 --camera-relay-probe 这类一次性验证用，正常播放不会碰它。
    /// </summary>
    public static bool ForceRelay { get; set; }

    /// <summary>自检用：远端同时起跑中继与打洞，先到先得（`p2p_race=1`）。</summary>
    public static bool ForceRace { get; set; }

    /// <summary>
    /// 这一路能不能开：按「设置 → 设备 → 摄像头 → 观看方式」的通道选择先卡一道。
    /// 只开局域网时，人在外面（和摄像机不在同一网段）直接拒绝并说清去哪儿改，
    /// 不悄悄改走云端把画面中继出去。
    /// </summary>
    public static (bool ok, string error) CheckViewScope(string? cameraIp)
    {
        if (ForceCloud) return (true, "");
        // 还没上报地址时交给 EnsureAsync 说「先在米家 App 里打开一次」，这里不抢话
        if (string.IsNullOrEmpty(cameraIp)) return (true, "");
        if (AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewLan && !OnSameLan(cameraIp))
            return (false,
                "当前只允许局域网查看；要远程看，到设置 → 设备 → 摄像头 → 观看方式 改成「局域网 + 云端」。");
        return (true, "");
    }

    /// <summary>
    /// 局域网这一路怎么都连不上（摄像机对握手一声不吭，或者缓存地址上根本没设备）时，
    /// 把它换成云端通道再试一次。云端只是替我们问一句「摄像机现在在哪个端口」，
    /// 画面还是这台电脑和摄像机之间直连，所以同一内网里照样不出去。
    /// 不在同一网络、又选了「仅局域网」的，绝不偷偷把画面中继出去。
    /// 返回是否真的换了通道，换了才值得重试。
    /// </summary>
    public static bool TrySwitchToCloud(string streamName)
    {
        if (ForceCloud) return false;
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            if (_baseUrl.Length == 0) return false;
            if (!Streams.TryGetValue(streamName, out var entry)) return false;
            // 标题栏显式选了局域网 / 打洞 / 中继：这条链路是用户点的，不自动换。
            if (entry.LinkMode != CameraLinkMode.Auto) return false;
            // 已经在走云端的不用换；选了「仅局域网」但人就在这个内网里，仍然允许换
            // （直连不出网），只有真正远程时才遵守「仅局域网」。
            if (AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewCloud) return false;
            if (AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewLan && !OnSameLan(entry.Ip))
                return false;
            var src = StreamUrl(entry, _uid, forceCloud: true);
            if (Configured.TryGetValue(streamName, out var current)
                && string.Equals(current, src, StringComparison.Ordinal)) return false;
            if (!ReplaceStreamLocked(entry, src)) return false;
            CloudFallback[streamName] = AppSettingsStore.CameraViewScope;
            FallbackNet[streamName] = NetSignature();
            CameraOpenLog.Write($"局域网连不上 {streamName}，先改走云端通道再试一次");
            return true;
        }
    }

    /// <summary>
    /// 局域网地址过期时，向云端要一次这台摄像机现在的地址，并把这一路按新地址重写。
    /// 以前的结论是「回首页刷新一次设备列表」——把活儿丢回给用户，而他在监控大屏上没有这个入口，
    /// 只能反复点重试，每次还是打在同一个没人应答的旧地址上。
    /// 返回新地址；地址没变、拿不到或这台没登记时返回空串。
    /// </summary>
    public static string TryRefreshDeviceAddress(string did)
    {
        if (string.IsNullOrEmpty(did)) return "";

        string oldIp;
        lock (Gate)
        {
            if (!Streams.TryGetValue(StreamName(did, false), out var entry)) return "";
            oldIp = entry.Ip;
        }

        // 同一台一分钟内只问一次：大屏几路一起失败时不要一起打云端
        lock (RefreshGate)
        {
            if (LastAddressRefresh.TryGetValue(did, out var stamp)
                && Environment.TickCount64 - stamp < 60_000) return "";
            LastAddressRefresh[did] = Environment.TickCount64;
        }

        var fresh = "";
        try
        {
            var auth = MijiaAuth.LoadOrEmpty();
            if (string.IsNullOrEmpty(auth.Auth.PassToken) && string.IsNullOrEmpty(auth.Auth.ServiceToken))
                return "";

            using var client = new MijiaClient(auth);
            // 只是查个地址，不该把取流那一侧拖住：设备再多也给 8 秒
            var task = client.GetAllDevicesAsync();
            if (!task.Wait(TimeSpan.FromSeconds(8))) return "";
            foreach (var device in task.Result)
            {
                if (!string.Equals(device.Did, did, StringComparison.Ordinal)) continue;
                fresh = device.LocalIp ?? "";
                break;
            }
        }
        catch
        {
            return "";
        }

        if (fresh.Length == 0 || string.Equals(fresh, oldIp, StringComparison.Ordinal)) return "";

        lock (Gate)
        {
            // 双摄的两颗镜头都登记过：一起换，别只换正在看的那一路
            foreach (var name in new List<string>(Streams.Keys))
            {
                var entry = Streams[name];
                if (!string.Equals(entry.Did, did, StringComparison.Ordinal)) continue;
                var updated = entry with { Ip = fresh };
                Streams[name] = updated;
                if (_baseUrl.Length > 0 && _uid.Length > 0)
                    ReplaceStreamLocked(updated, StreamUrl(updated, _uid, forceCloud: IsCloudFallbackLocked(name)));
            }
            RefreshedIps[did] = fresh;
        }

        return fresh;
    }

    /// <summary>本机是否有和摄像头同网段的 IPv4：有就走局域网直连（快，不依赖云），
    /// 没有就说明人在外面，要改走云端信令 + 打洞。
    /// 代理 / VPN 的 TUN 网段（198.18/15）不参与判断——它和摄像头根本不在一个网里。
    /// </summary>
    public static bool OnSameLan(string? cameraIp)
    {
        if (!IPAddress.TryParse(cameraIp, out var cam) || cam.AddressFamily != AddressFamily.InterNetwork)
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
                    var mask = ua.IPv4Mask?.GetAddressBytes();
                    if (mask == null) continue;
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

    /// <summary>
    /// 这一路走不走云端信令：仅云端一律走云端打洞；仅局域网一律直连；
    /// 都行时同网段直连、不在同一网络才回落云端。
    /// </summary>
    private static bool UseCloud(string? cameraIp, CameraLinkMode linkMode = CameraLinkMode.Auto) => linkMode switch
    {
        CameraLinkMode.Lan => false,
        CameraLinkMode.Punch or CameraLinkMode.Relay => true,
        _ => AppSettingsStore.CameraViewScope switch
        {
            AppSettingsStore.CameraViewCloud => true,
            AppSettingsStore.CameraViewLan => false,
            _ => ForceCloud || !OnSameLan(cameraIp),
        },
    };

    /// <summary>
    /// 局域网怎么都连不上、已经改走云端的那几路：流名 → 当时的观看方式。
    /// 有了它，重开时不会又被改回局域网去白等一轮；用户一改观看方式作废，重新按他的选择来。
    /// </summary>
    private static readonly Dictionary<string, int> CloudFallback = new(StringComparer.Ordinal);

    /// <summary>刚从云端刷新到的局域网地址：did → 地址。设备对象上的 localip 是打开首页时那一份，
    /// 靠这张表盖住它，用户不用回首页刷新设备列表。</summary>
    private static readonly Dictionary<string, string> RefreshedIps = new(StringComparer.Ordinal);

    /// <summary>上次为哪台问过云端地址（did → TickCount）：一分钟内只问一次。</summary>
    private static readonly Dictionary<string, long> LastAddressRefresh = new(StringComparer.Ordinal);
    private static readonly object RefreshGate = new();

    /// <summary>这一路现在是不是「因为局域网连不上才走云端」。</summary>
    private static bool IsCloudFallbackLocked(string name)
        => CloudFallback.TryGetValue(name, out var scope) && scope == AppSettingsStore.CameraViewScope
           && NetSignatureStillSame(name);

    /// <summary>
    /// 改走云端 / 中继时本机的网卡长什么样：插上网线、拔掉网线、开关手机共享都会变。
    /// 变了就说明网络换了环境，之前「局域网连不上」这个结论不再成立，得重新直连试一次。
    /// 不加这条，插回网线后仍会一直从云端走，门锁这种只能直连的设备就再也打不开。
    /// </summary>
    private static readonly Dictionary<string, string> FallbackNet = new(StringComparer.Ordinal);

    private static string NetSignature()
    {
        var locals = CameraNetDiagnostics.LocalIPv4();
        if (locals.Count == 0) return "";
        return string.Join("|", locals.Select(l => l.Ip).OrderBy(ip => ip, StringComparer.Ordinal));
    }

    private static bool NetSignatureStillSame(string name)
        => FallbackNet.TryGetValue(name, out var net) && net == NetSignature();

    /// <summary>
    /// 打洞怎么都不通、已经改走中继的那几路：流名 → 当时的观看方式。
    /// 中继不看两边的 NAT，代价是画面绕小米云一圈，所以只在远端失败后临时用；
    /// 只活在内存里，重开程序或回到局域网就自动回到打洞 / 直连。
    /// </summary>
    private static readonly Dictionary<string, int> RelayFallback = new(StringComparer.Ordinal);

    /// <summary>这一路现在是不是「打洞没打通才改走中继」：用户一改观看方式、网络一换就作废。</summary>
    private static bool IsRelayLocked(string name)
        => RelayFallback.TryGetValue(name, out var scope) && scope == AppSettingsStore.CameraViewScope
           && NetSignatureStillSame(name);

    /// <summary>
    /// 实测中继这条路走不通的那几台：did → 本次运行不再尝试。
    /// 有的固件压根不注册中继节点（握手直接回 `relay: no candidates`），
    /// 对它们每次多试一遍就是白等十几二十秒，记住它别再试。
    /// </summary>
    private static readonly HashSet<string> RelayUnusable = new(StringComparer.Ordinal);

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
    /// 只给真正在云端的那几路兜底——同网段直连失败转中继是白绕一圈。
    /// 返回是否真的换了通道，换了才值得重开一次。
    /// </summary>
    public static bool TrySwitchToRelay(string streamName)
    {
        if (ForceRelay) return false;
        if (string.IsNullOrEmpty(streamName)) return false;
        lock (Gate)
        {
            if (_baseUrl.Length == 0) return false;
            if (!Streams.TryGetValue(streamName, out var entry)) return false;
            // 标题栏显式选了局域网 / 打洞 / 中继：尊重用户的选择，不能背着他换通道。
            if (entry.LinkMode != CameraLinkMode.Auto) return false;
            if (IsRelayLocked(streamName)) return false;
            // 这台已经被证实没有中继可用（固件不注册中继节点）：别再让它白等一轮
            if (RelayUnusable.Contains(entry.Did)) return false;
            // 人在摄像机那个局域网里：直连才是近路，中继是绕远，不换
            if (OnSameLan(entry.Ip)) return false;
            // 只给「已经在走云端」的那几路兜底：不在局域网就走云端，
            // 局域网连不上、已经改走云端的也算；同网段直连好好的时候转中继是白绕一圈。
            if (!UseCloud(entry.Ip) && !IsCloudFallbackLocked(streamName)) return false;

            var scope = AppSettingsStore.CameraViewScope;
            RelayFallback[streamName] = scope;
            // 这一路从此按「云端」记账：重连 / 换档 / 写配置时才会把中继带回来
            CloudFallback[streamName] = scope;
            FallbackNet[streamName] = NetSignature();
            var src = StreamUrl(entry, _uid, forceCloud: true);
            if (!ReplaceStreamLocked(entry, src))
            {
                RelayFallback.Remove(streamName);
                return false;
            }
            CameraOpenLog.Write($"云端打洞没打通 {streamName}，改走中继再试一次");
            return true;
        }
    }

    /// <summary>中继这次没出画面：放掉锁定，下次重开重新从打洞抽一次（打洞每轮都是新映射）。</summary>
    public static void DropRelay(string streamName)
    {
        lock (Gate) RelayFallback.Remove(streamName);
    }

    /// <summary>
    /// 中继这条路对这台设备明确走不通：把它从云端记账里放掉、记进「本次运行不再试」，
    /// 下次重开直接回打洞（或回到局域网直连），不再白等一轮十几二十秒。
    /// </summary>
    public static void GiveUpRelay(string streamName, string did, string raw)
    {
        lock (Gate)
        {
            RelayFallback.Remove(streamName);
            if (!string.IsNullOrEmpty(did)) RelayUnusable.Add(did);
        }
        CameraOpenLog.Write($"中继走不通，这台之后不再试 {streamName} 原因={raw}");
    }

    /// <summary>写进 config / 接口的一路画面源地址：令牌在 xiaomi: 段里，这里只带 uid 与局域网地址。</summary>
    private static string StreamUrl(StreamEntry entry, string uid, bool forceCloud = false)
    {
        var name = StreamName(entry.Did, entry.Second);
        var sb = new StringBuilder();
        sb.Append("xiaomi://").Append(uid).Append(":cn@").Append(entry.Ip)
            .Append("?did=").Append(entry.Did).Append("&model=").Append(entry.Model);
        // 不在摄像头那个局域网里：让画面源走云信令拿到设备公网地址再打洞，
        // 相机地址只作占位，真正连哪由云端告诉它。
        // 打洞一直不通的那几路记着改用中继，else 分支按云端重新组地址时会自动带回来。
        var linkMode = ForceRelay ? CameraLinkMode.Relay : entry.LinkMode;
        var cloud = linkMode switch
        {
            CameraLinkMode.Lan => false,
            CameraLinkMode.Punch or CameraLinkMode.Relay => true,
            _ => forceCloud || UseCloud(entry.Ip, linkMode),
        };
        // 远端实时流让中继和打洞同时起跑：中继不要求两边能打洞，先到先得；
        // 同网段直连失败后的云端兜底仍只打洞，不走中继绕远。
        // 下拉显式选了打洞 / 中继就不并发，按用户点的那一条走。
        var raceRelay = linkMode == CameraLinkMode.Auto && !ForceRelay && cloud
            && (ForceRace || (!RelayUnusable.Contains(entry.Did) && !ForceCloud
                && (AppSettingsStore.CameraViewScope == AppSettingsStore.CameraViewCloud || !OnSameLan(entry.Ip))));
        // 中继只兜「人不在摄像机那个局域网」的底：回到同一网段就该先试直连，
        // 不能因为刚才在外面打洞失败过，回到家还绕小米云一圈
        if (linkMode == CameraLinkMode.Relay
            || (linkMode == CameraLinkMode.Auto && cloud && IsRelayLocked(name) && !OnSameLan(entry.Ip)))
            sb.Append("&p2p=relay");
        else if (cloud)
        {
            sb.Append("&p2p=cloud");
            if (raceRelay) sb.Append("&p2p_race=1");
        }
        // 码流档位：一律显式写，值由「按实测画面择优」定下来。
        // 不写就是画面源默认的 2，新机型上那是子码流，画面糊成 480p / 720p。
        sb.Append("&subtype=").Append(QualityFor(name));
        // 双镜头摄像头的第二颗：画面源认 channel 参数（非 0 即切第二颗镜头）。
        // 单路看时哪颗按本机记的选择，第二路流永远固定第二颗（大屏同屏用）。
        if (entry.Second || AppSettingsStore.GetCameraLens(entry.Did)) sb.Append("&channel=2");
        // 只有视频轨的设备（多数触屏音箱）：不关音频，画面源会一直等一条不存在的音轨而超时。
        // 家庭屏 6 例外，它靠主动开麦能出音轨，见下面的 startaudio。
        if (entry.VideoOnly || (entry.StartAudio && !AudioStartSupported)) sb.Append("&audio=0");
        // 家庭屏 6：保留音频，并让画面源主动发 cmdAudioStart 把麦克风打开
        else if (entry.StartAudio) sb.Append("&startaudio=1");
        return sb.ToString();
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
                ReplaceStreamLocked(entry, StreamUrl(entry, _uid, forceCloud: IsCloudFallbackLocked(StreamName(did, false))));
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
                    if (rec != null) QualityByModel[item.Name] = rec;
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
        if (el.TryGetProperty("tries", out var t) && t.ValueKind == JsonValueKind.Number) rec.LowTries = t.GetInt32();
        if (el.TryGetProperty("decided", out var d) && d.ValueKind == JsonValueKind.True)
        {
            rec.Persisted = true;
            rec.Decided = true;
        }
        rec.BestArea = (long)rec.BestWidth * rec.BestHeight;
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
                if (rec.BestArea > 0 && (rec.Persisted || rec.LowTries > 0)) devices[name] = WriteRecord(rec);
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
        ["tries"] = rec.LowTries,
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
            if (area >= MainTierArea)
            {
                SettleLocked(streamName, rec, entry, "已到主码流");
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
    /// 定稿：把最佳档写回配置，再决定这个结论能不能落盘钉死。
    /// 量到主码流当然可以；各档都试过却只量到子码流的，先算一轮、不落盘 —— 
    /// 主码流被别的会话占着时摄像机只会回子码流，一轮就把低档钉死，画面就永久糊了。
    /// 同一个低档结果连量满 <see cref="SubTierRounds"/> 轮才认它是真的只有这么高。
    /// </summary>
    private static void SettleLocked(string streamName, QualityRecord rec, StreamEntry entry, string reason)
    {
        rec.Decided = true;

        if (reason == "各档都试过") rec.LowTries++;

        if (rec.BestArea > 0 && rec.BestQuality.Length > 0 && rec.BestQuality != rec.Current)
        {
            rec.Current = rec.BestQuality;
            ApplyQualityLocked(entry);
        }

        // 预算用完的收尾不算结论：那一轮各档没试完，落盘会把没试到的高清档永远挡掉
        rec.Persisted = reason != "择优超时" &&
                        (rec.BestArea >= MainTierArea || rec.LowTries >= SubTierRounds);

        if (rec.BestArea > 0)
        {
            if (rec.Persisted && entry.QualityProbe)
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

    /// <summary>这一路当前的档位记录：新流先按同型号已量到的结果起步，同款已经量到主码流就不再试。</summary>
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
                rec.BestArea = known.BestArea;
                rec.BestQuality = known.BestQuality;
                rec.BestWidth = known.BestWidth;
                rec.BestHeight = known.BestHeight;
                if (known.BestQuality.Length > 0) rec.Tried.Add(known.BestQuality);
                rec.LowTries = known.LowTries;
                rec.Decided = known.Persisted;
                rec.Persisted = known.Persisted;
            }
        }
        Quality[streamName] = rec;
        return rec;
    }

    /// <summary>把这一路的档位写进画面源配置（换档 / 定稿用），旧会话随之放掉。</summary>
    private static void ApplyQualityLocked(StreamEntry entry)
    {
        if (_baseUrl.Length == 0 || _uid.Length == 0) return;
        ReplaceStreamLocked(entry, StreamUrl(entry, _uid));
    }

    /// <summary>把画面源里这一路换成新的源地址（换码流档位 / 换镜头用）。</summary>
    private static bool ReplaceStreamLocked(StreamEntry entry, string src)
    {
        var name = StreamName(entry.Did, entry.Second);
        try
        {
            using (var del = Http.DeleteAsync(
                       $"{_baseUrl}/api/streams?src={Uri.EscapeDataString(name)}").GetAwaiter().GetResult())
            {
                // 删不掉也继续，PUT 会覆盖同名流
            }

            var url = $"{_baseUrl}/api/streams?name={Uri.EscapeDataString(name)}&src={Uri.EscapeDataString(src)}";
            using var resp = Http.PutAsync(url, null).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                Configured[name] = src;
                return true;
            }
        }
        catch
        {
            // 换不进去，重开时还会走到重启画面源那条路
        }
        return false;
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
        if (Streams.Count == 0)
        {
            yaml.Append("streams: {}\n");
        }
        else
        {
            yaml.Append("streams:\n");
            foreach (var entry in Streams.Values)
            {
                var name = StreamName(entry.Did, entry.Second);
                var src = StreamUrl(entry, uid, forceCloud: IsCloudFallbackLocked(name));
                yaml.Append("  ").Append(name).Append(": \"").Append(src).Append("\"\n");
                Configured[name] = src;
            }
        }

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
        for (var i = 0; i < 40; i++)
        {
            try
            {
                using var resp = await Http.GetAsync(baseUrl + "/api/streams", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch
            {
                // 还没起来，继续等
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return false;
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

