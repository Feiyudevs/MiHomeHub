// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像机画面解码：自己拆 fMP4（<see cref="Fmp4LiveSource"/>），
/// HEVC 交给随包内嵌的 libde265，H.264 交给随包内嵌的 OpenH264，
/// 取到 YUV 平面后在内存里转 BGRA。
/// 全程不落临时文件、不起第二个进程、不依赖 ffmpeg / 外置播放器 / 系统解码组件。
///
/// 之前走过的两条路都不可靠：MF 的 SourceReader 读实时 HTTP fMP4 只出两三帧就停；
/// 自己喂系统 HEVC 解码器 MFT 时，机器上枚举到的解码器一律不接受 HEVC 输入类型。
/// 智能家庭屏这类设备的摄像头是 H.264（avcC），所以另外带了一份 OpenH264。
/// </summary>
public sealed class CameraVideoDecoder : IDisposable
{
    private const string HevcDll = "libde265-0";
    private const string AvcDll = "openh264";

    // ── libde265（HEVC）──────────────────────────────────────
    [DllImport(HevcDll)] private static extern IntPtr de265_new_decoder();
    [DllImport(HevcDll)] private static extern int de265_free_decoder(IntPtr dec);
    [DllImport(HevcDll)] private static extern int de265_start_worker_threads(IntPtr dec, int n);
    [DllImport(HevcDll)] private static extern int de265_push_NAL(IntPtr dec, byte[] data, int length, long pts, IntPtr user);
    [DllImport(HevcDll)] private static extern int de265_decode(IntPtr dec, out int more);
    [DllImport(HevcDll)] private static extern IntPtr de265_get_next_picture(IntPtr dec);
    [DllImport(HevcDll)] private static extern void de265_release_next_picture(IntPtr dec);
    [DllImport(HevcDll)] private static extern int de265_get_image_width(IntPtr img, int channel);
    [DllImport(HevcDll)] private static extern int de265_get_image_height(IntPtr img, int channel);
    [DllImport(HevcDll)] private static extern IntPtr de265_get_image_plane(IntPtr img, int channel, out int stride);
    [DllImport(HevcDll)] private static extern int de265_get_chroma_format(IntPtr img);
    [DllImport(HevcDll)] private static extern int de265_get_bits_per_pixel(IntPtr img, int channel);

    // ── OpenH264（H.264）─────────────────────────────────────
    [DllImport(AvcDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WelsCreateDecoder(out IntPtr decoder);

    [DllImport(AvcDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void WelsDestroyDecoder(IntPtr decoder);

    [StructLayout(LayoutKind.Sequential)]
    private struct SVideoProperty
    {
        public uint Size;
        public int VideoBsType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SDecodingParam
    {
        public IntPtr FileNameRestructed;
        public uint CpuLoad;
        public byte TargetDqLayer;
        public int EcActiveIdc;
        public byte ParseOnly;
        public SVideoProperty VideoProperty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SSysMemBuffer
    {
        public int Width;
        public int Height;
        public int Format;
        public int Stride0;
        public int Stride1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SBufferInfo
    {
        public int BufferStatus;
        public ulong InBsTimeStamp;
        public ulong OutYuvTimeStamp;
        public SSysMemBuffer UsrData;
        public IntPtr Dst0;
        public IntPtr Dst1;
        public IntPtr Dst2;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvcInitialize(IntPtr self, ref SDecodingParam param);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int AvcDecodeNoDelay(IntPtr self, byte* src, int length, IntPtr* dst, ref SBufferInfo info);

    private readonly string _url;
    /// <summary>摄像机的局域网地址：只用于失败后的网络体检，取流本身走本地画面源。
    /// 地址过期时会就地换成云端新给的那个。</summary>
    private string _cameraIp;
    /// <summary>电池供电的摄像机：休眠时不接局域网连接，失败提示要按这个说。</summary>
    private readonly bool _batteryPowered;
    internal Func<CancellationToken, Task>? WakeBatteryCamera { get; init; }
    internal Action<CancellationToken>? BeforeRemoteOpen { get; init; }
    internal Action? BeforeQualityReopen { get; init; }
    internal CameraQualitySession? SharedQuality { get; init; }
    /// <summary>转成 BGRA 的最小帧间隔（毫秒）；大屏小格、桌面小卡这类小画面用它跳过中间帧的转换。
    /// 解码本身照常跑（预测帧不能跳），省的是 YUV→BGRA、补边和后面的整帧拷贝。0 = 每帧都转。</summary>
    internal int MinFrameIntervalMs { get; init; }
    private long _nextConvertAt;
    private bool _remoteStarted;
    internal CameraOpenHistory OpenHistory { get; private set; }
    /// <summary>这一路的 did：换码流档位要按它改画面源的源地址。</summary>
    private readonly string _did;
    private readonly bool _live;
    private CameraStreamFailure _lastFailure = CameraStreamFailure.None;
    private Fmp4LiveSource? _source;
    /// <summary>正在打开 / 正在读的那一路源：停止画面时先掐它的网络连接，解码线程可能还卡在读取上。</summary>
    private volatile Fmp4LiveSource? _activeSource;
    /// <summary>外部已经要求停下：开流重试的每一步都看它一眼，别再拿新一轮超时去白等。</summary>
    private readonly CancellationTokenSource _stop = new();
    private Fmp4LiveSource.VideoCodec _codec = Fmp4LiveSource.VideoCodec.Hevc;
    private IntPtr _hevc;
    private IntPtr _avc;
    private AvcDecodeNoDelay? _avcDecode;
    private VideoToolboxDecoder? _vt;
    private int _width;
    private int _height;
    private int _fullWidth;
    private int _fullHeight;
    private int _cropRows;
    /// <summary>上一次写进日志的裁切行数：同一条流只记一次，不刷屏。</summary>
    private int _cropLogged;
    /// <summary>上一次写进日志的缺块行数。</summary>
    private int _voidLogged;
    /// <summary>底部参考帧：只保留画面下方一段，缺块时按同一位置补回去。</summary>
    private byte[]? _patch;
    private int _patchW;
    private int _patchH;
    private int _patchRows;
    private int _patchTop;
    private bool _patchReady;
    private bool _disposed;
    private int _frameCount;
    /// <summary>被判定为损坏、没有上屏的帧数：云端录像本身坏了的那段花屏帧记在这里。</summary>
    private int _damagedFrames;
    /// <summary>色度空白占比超过这个值，说明大片区域根本没解出来，按损坏帧处理。</summary>
    private const double DamagedVoidThreshold = 0.20;
    /// <summary>非空白色度里离中性灰过远的占比超过这个值，说明整帧是随机色花屏，按损坏帧处理。</summary>
    private const double DamagedCrazyThreshold = 0.06;
    /// <summary>本次开播时间，含换路和换档，用来统计首次有效解码耗时。</summary>
    private long _openedAt;
    private CameraQualitySession? _quality;
    private int _qualityRevision;
    /// <summary>下一次去问档位机「低清重试到点了没」的时刻，省得每帧都拿锁。</summary>
    private long _qualityRetryAt;
    /// <summary>整轮择优的预算：算上每档重连，最多让用户多等这么久（只在第一次播这台时发生）。</summary>
    private const long ProbeBudgetMs = 90_000;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("CAM_DEBUG") == "1";

    public CameraVideoDecoder(string url, string? cameraIp = null, bool batteryPowered = false)
    {
        _url = url;
        _cameraIp = cameraIp ?? "";
        _batteryPowered = batteryPowered;
        var i = url.IndexOf("src=", StringComparison.Ordinal);
        if (i >= 0)
        {
            var did = url[(i + 4)..];
            var amp = did.IndexOf('&');
            _did = amp >= 0 ? did[..amp] : did;
        }
        else
        {
            _did = "";
        }
        // 云录像中转没有 src，SD 回看用独立的 -sd 流名。回看允许暂停，不能套直播时限。
        _live = _did.Length > 0 && !_did.EndsWith("-sd", StringComparison.Ordinal);
    }

    public int Width => _width;
    public int Height => _height;

    /// <summary>macOS 上系统解最后一帧的状态码（0 = 正常），排查黑屏用。</summary>
    public int LastDecoderStatus => _vt?.LastStatus ?? 0;

    /// <summary>系统回调次数 / 喂进去的包数，排查「一包多帧」用。</summary>
    public int VideoToolboxCallbacks => _vt?.CallbackCount ?? 0;
    public int PacketsFed => _vt?.PacketCount ?? 0;
    public bool IsOpen => _vt != null || _hevc != IntPtr.Zero || _avc != IntPtr.Zero;

    /// <summary>当前流的编码格式与参数集，录像封装 MP4 要用。</summary>
    public Fmp4LiveSource.VideoCodec Codec => _codec;
    public byte[]? Extradata => _source?.Extradata;
    public int Timescale => _source?.Timescale ?? 90000;

    /// <summary>原始采样（长度前缀、未转 Annex B）与合成偏移从拆包处原样转发，供录像使用。</summary>
    public event Action<byte[], long, int, bool, int>? SampleCaptured;

    /// <summary>当前走硬解：macOS 上是系统 VideoToolbox，Windows 上随包软解。</summary>
    public static bool CanUseHardware() => OperatingSystem.IsMacOS();

    /// <summary>解码能力随包内置，不依赖系统组件。macOS 上就是系统自带的 VideoToolbox。</summary>
    public static bool CanUseSoftwareMft() => true;

    /// <summary>最后一次打开失败是不是卡在本机防火墙 / 安全软件上：界面据此给出放行入口。</summary>
    public bool FirewallSuspect { get; private set; }

    /// <summary>
    /// 最近一次流结束的原因：打开阶段失败、首帧没来、播着播着断掉都在这里。
    /// 正常停止（用户点了停止）时保持 <see cref="CameraStreamFailure.None"/>。
    /// </summary>
    public CameraStreamFailure LastFailure => _stop.IsCancellationRequested ? CameraStreamFailure.None :
        _lastFailure.Kind != CameraStreamFailureKind.None ? _lastFailure : _source?.Failure ?? CameraStreamFailure.None;

    /// <summary>最后一次失败的体检结论，界面按「标题 / 说明 / 文件」三段排版。</summary>
    internal CameraNetDiagnostics.CameraDiagnosis Diagnosis { get; private set; }

    public bool Open(out string error)
    {
        error = "";
        if (_disposed || _stop.IsCancellationRequested)
        {
            error = "已停止画面";
            return false;
        }
        try
        {
            _lastFailure = CameraStreamFailure.None;
            _openedAt = Environment.TickCount64;
            if (!CameraNative.Ensure())
            {
                error = "内置解码库落盘失败";
                _lastFailure = new CameraStreamFailure(CameraStreamFailureKind.Other, error, error);
                return false;
            }

            // 首档收不到视频时就要能换档，不能等到第一次开流成功才开始探测。
            if (_live) _quality ??= SharedQuality ?? CameraGo2Rtc.BeginQuality(_did);
            var source = OpenSource(out error);
            if (source == null) return false;

            _source = source;
            _codec = source.Codec;
            AttachSource(source);

            if (PrepareDecoder(out error)) return true;
            _lastFailure = new CameraStreamFailure(CameraStreamFailureKind.Other, error, error);
            return false;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            _lastFailure = CameraStreamFailure.FromException(ex);
            Dispose();
            return false;
        }
    }

    /// <summary>
    /// 按当前这一路的编码建解码器：macOS 交给系统 VideoToolbox，Windows 用随包的 libde265 / OpenH264。
    /// 换码流档位重开时也走这里（换档后编码和尺寸都可能跟着变）。
    /// </summary>
    private bool PrepareDecoder(out string error)
    {
        error = "";
        if (OperatingSystem.IsMacOS())
        {
            // macOS：HEVC / H.264 都交给系统 VideoToolbox，随包的 dll 在这条路上用不上
            var macSize = _codec == Fmp4LiveSource.VideoCodec.Hevc
                ? HvcC.ReadSize(_source!.Extradata!)
                : AvcC.ReadSize(_source!.Extradata!);
            _width = macSize.width;
            _height = macSize.height;

            _vt = new VideoToolboxDecoder(_codec, _source.ParameterSets, _source.NalLengthSize, _width, _height);
            if (!_vt.Open(out var vtError))
            {
                _vt = null;
                error = vtError;
                return false;
            }
            if (Debug)
                Console.WriteLine($"[dec] VideoToolbox 就绪 {(_codec == Fmp4LiveSource.VideoCodec.Hevc ? "HEVC" : "H.264")} {_width}x{_height}");
            return true;
        }

        return InitSoftwareDecoder(out error);
    }

    /// <summary>按当前流的编码建软解器：HEVC 走 libde265，H.264 走 OpenH264。</summary>
    private bool InitSoftwareDecoder(out string error)
    {
        error = "";
        // 换档 / 重开时流可能换了编码或尺寸，裁切状态跟着从头算
        _fullWidth = 0;
        _fullHeight = 0;
        _cropRows = 0;
        _cropLogged = 0;
        _voidLogged = 0;
        _damagedFrames = 0;
        _patch = null;
        _patchW = 0;
        _patchH = 0;
        _patchReady = false;

        if (_avc != IntPtr.Zero)
        {
            WelsDestroyDecoder(_avc);
            _avc = IntPtr.Zero;
            _avcDecode = null;
        }
        if (_codec == Fmp4LiveSource.VideoCodec.Hevc)
        {
            if (_hevc != IntPtr.Zero)
            {
                try { de265_free_decoder(_hevc); } catch { }
                _hevc = IntPtr.Zero;
            }

            var size = HvcC.ReadSize(_source!.Extradata!);
            _width = size.width;
            _height = size.height;

            _hevc = de265_new_decoder();
            if (_hevc == IntPtr.Zero)
            {
                error = "内置解码器初始化失败";
                return false;
            }
            // 缺片 / 丢包的帧里，没解出来的区域是亮绿色。不能整帧丢掉：
            // 小米 3K 这类流只要首帧有一点缺片，后面所有帧都会被判成坏帧，
            // 整路永远出不了画面。改成下面按帧裁掉底部那条绿边。
            // 4K 机型的帧比 3K 大一倍多，两个线程软解跟不上 20fps，按核数多给几个。
            de265_start_worker_threads(_hevc, Math.Clamp(Environment.ProcessorCount / 2, 2, 6));
            if (Debug) Console.WriteLine($"[dec] libde265 就绪 {_width}x{_height}");
            return true;
        }

        if (_hevc != IntPtr.Zero)
        {
            try { de265_free_decoder(_hevc); } catch { }
            _hevc = IntPtr.Zero;
        }

        var avcSize = AvcC.ReadSize(_source!.Extradata!);
        _width = avcSize.width;
        _height = avcSize.height;

        if (!OpenAvc(out var avcError))
        {
            error = avcError;
            return false;
        }
        if (Debug) Console.WriteLine($"[dec] OpenH264 就绪 {_width}x{_height}");
        return true;
    }

    /// <summary>把一路新打开的流接上：录像取样的转发出处都在这里统一挂。</summary>
    private void AttachSource(Fmp4LiveSource source)
    {
        source.SampleCaptured += (data, dts, dur, key, cto) => SampleCaptured?.Invoke(data, dts, dur, key, cto);
    }

    /// <summary>
    /// 取流：画面源第一次不出流很常见（P2P 握手抖一下、上一条会话还没放掉），
    /// 换一次握手往往就通了，所以在这一层自动重试，界面不用感知。
    /// 直播还会在局域网没回应时换路、流登记丢失时补回一次。
    /// </summary>
    private Fmp4LiveSource? OpenSource(out string error)
    {
        error = "";
        var stop = _stop.Token;
        if (stop.IsCancellationRequested) return null;
        var maxAttempts = 3;

        // 摄像机不在本机任何一个网段里时只有云端一条路：打洞没打通就改走中继。
        // 两次都给（打洞一次、中继一次），别一次失败就把「再点一次就好了」丢回给用户。
        var locals = CameraNetDiagnostics.LocalIPv4();
        var sameSubnet = false;
        var subnetNote = "";
        if (_cameraIp.Length > 0)
        {
            sameSubnet = CameraNetDiagnostics.SameSubnet(_cameraIp, locals, out var localSummary);
            if (!sameSubnet)
            {
                // 电池机唤醒 + 云端建链本身就要十几二十秒，多留一次完整机会；
                // 普通摄像机两次就够，第三次只是让界面多转一圈
                maxAttempts = _batteryPowered ? 3 : 2;
                subnetNote = $" 本机={localSummary}";
            }
        }

        // 云端信令走的是 api.io.mi.com，不是本程序自己的 api.mijia.tech：小米路由器的
        // 安全防火墙会把前者指到 127.8.0.1。这时候云端那一路必失败，认出来就别再拿它兜底，
        // 也别让用户再白等一次握手超时。
        var cloud = CameraCloudDns.Probe();
        if (stop.IsCancellationRequested) return null;
        if (!cloud.CloudUsable)
        {
            CameraOpenLog.Write($"云端通道不可用 {DeviceTag()} {cloud.Log}");
            if (!sameSubnet) maxAttempts = 1;
        }

        // 已经回退到云端的同网段摄像机，用远端时间预算。
        var lanFirst = CameraGo2Rtc.RequestedRoute(StreamName)?.IsLocal() == true;
        var history = new CameraOpenHistory();
        var remoteBudget = _batteryPowered ? 95_000 : 75_000;
        var started = Environment.TickCount64;
        var budget = started + ((_live ? lanFirst : sameSubnet) ? 42_000 : remoteBudget);
        var last = CameraStreamFailure.None;
        var addressChecked = false;
        var waitedForWake = false;
        var rebuilt = false;
        var raceRetried = false;

        for (var attempt = 1; attempt <= maxAttempts && !stop.IsCancellationRequested; attempt++)
        {
            var attemptStarted = Environment.TickCount64;
            if (_live && attemptStarted >= budget) break;
            var route = CameraGo2Rtc.RequestedRoute(StreamName);
            // 大屏在真正请求远程握手前错峰，包括同网段转远程、重试和全部播放。
            // 在解码线程等待，不占用画面源的登记锁，也不扣掉握手本身的超时时间。
            if (!_remoteStarted && route is { } selected && !selected.IsLocal() && BeforeRemoteOpen is { } wait)
            {
                wait(stop);
                if (stop.IsCancellationRequested) break;
                _remoteStarted = true;
                var now = Environment.TickCount64;
                budget += now - attemptStarted;
                attemptStarted = now;
                route = CameraGo2Rtc.RequestedRoute(StreamName);
            }
            var probeLan = route?.IsLocal() == true;
            var waitMs = probeLan
                ? (_batteryPowered ? 12_000 : 9_000)
                : (_batteryPowered ? 45_000 : 30_000);
            // 本地发现的短时限由画面源执行。HTTP 头还要等云端授权和媒体探测，
            // 远端顺序打洞本身最多有两轮各 20 秒，不能在 30 秒时提前中止。
            var headerMs = probeLan ? 30_000 : (_batteryPowered ? 65_000 : 55_000);
            var source = new Fmp4LiveSource
            {
                HeadersTimeoutMs = _live ? (int)Math.Min(headerMs, budget - attemptStarted) : 30_000,
                OpenDeadlineMs = _live ? budget : long.MaxValue,
                TrackDecodedFrames = _live,
                FirstSampleTimeoutMs = waitMs,
                ExtradataTimeoutMs = waitMs,
            };
            _activeSource = source;
            if (stop.IsCancellationRequested)
            {
                source.Dispose();
                break;
            }
            history.Record(route);
            var requested = route?.Label() ?? "未知";
            _qualityRevision = _quality?.Revision ?? 0;
            if (source.Open(_url, out var raw) && !stop.IsCancellationRequested)
            {
                OpenHistory = history;
                CameraOpenLog.Write($"收到视频参数 {DeviceTag()} 请求={requested} "
                                    + $"耗时={Environment.TickCount64 - attemptStarted}ms 第={attempt}次");
                return source;
            }

            last = source.Failure;
            source.Dispose();
            if (stop.IsCancellationRequested) break;
            CameraOpenLog.Write($"打开画面失败（第 {attempt}/{maxAttempts} 次）{DeviceTag()} 请求={requested} 地址={_cameraIp} "
                                + $"耗时={Environment.TickCount64 - attemptStarted}ms {(last.Raw.Length > 0 ? last.Raw : raw)}");

            // 画面源重启或流被摘掉时，只补回已登记的直播。旧的回看请求不能重新占用设备。
            if (last.Kind == CameraStreamFailureKind.StreamMissing)
            {
                if (!_live || rebuilt || stop.IsCancellationRequested || !CameraGo2Rtc.RebuildStream(StreamName)) break;
                rebuilt = true;
                attempt--;
                continue;
            }

            // 电池机的控制器在线时，视频主机仍可能在启动。每轮只等一次，明确的鉴权失败立即返回。
            if (_live && !waitedForWake && _batteryPowered && last.CanWaitForBatteryWake
                && WakeBatteryCamera is { } wakeBattery && !AppSettingsStore.CameraLanOnly)
            {
                waitedForWake = true;
                CameraOpenLog.Write($"电池机等待视频主机就绪后重试一次 {DeviceTag()} 阶段={last.Fault}");
                wakeBattery(stop).GetAwaiter().GetResult();
                if (stop.WaitHandle.WaitOne(last.CanRetryBatteryRpc ? 1_000 : 2_500)) break;
                attempt--;
                continue;
            }

            if (last.CanTryAnotherQuality && AdvanceTier(false))
            {
                stop.WaitHandle.WaitOne(600);
                attempt--;
                continue;
            }

            // 局域网握手无应答时，先换允许的线路。原路重建和查 IP 都可能再拖数秒。
            if (route == CameraLiveRoute.Relay && CameraGo2Rtc.ProbeRoute == null)
                CameraGo2Rtc.NoteRelayFailure(StreamName, last.Raw);
            if (history.ShouldTryCloud(last) && cloud.CloudUsable
                && !stop.IsCancellationRequested && CameraGo2Rtc.TrySwitchToCloud(StreamName))
            {
                budget = Math.Max(budget, started + remoteBudget);
                if (!waitedForWake && WakeBatteryCamera is { } wake)
                    wake(stop).GetAwaiter().GetResult();
                // 换路必须能发出下一次请求，即使当前已在原线路的最后一次重试。
                if (attempt == maxAttempts) attempt--;
                continue;
            }

            if (stop.IsCancellationRequested) break;
            // 即使本次从上次成功的远程线路起播，也先尝试独立中继，再核对本地地址。
            if (history.ShouldTryRelay(last) && CameraGo2Rtc.TrySwitchToRelay(StreamName))
            {
                budget += 30_000;
                stop.WaitHandle.WaitOne(300);
                attempt--;
                continue;
            }

            if (!addressChecked && history.ShouldCheckAddress(sameSubnet, last))
            {
                addressChecked = true;
                var fresh = CameraGo2Rtc.TryRecoverLan(StreamName, _cameraIp, !history.TriedLan, stop);
                if (fresh.Length > 0)
                {
                    CameraOpenLog.Write(fresh == _cameraIp
                        ? $"远程线路失败，重新尝试局域网 {DeviceTag()}"
                        : $"设备地址已更新，重新直连 {DeviceTag()} {_cameraIp} → {fresh}");
                    _cameraIp = fresh;
                    // 远程握手可能刚用完整轮时限，给新地址留一次有界的直连机会。
                    budget = Math.Max(budget, Environment.TickCount64 + 12_000);
                    attempt--;
                    continue;
                }
            }

            // 剩下的是旧会话卡住或暂时无法换路的情况，按当前通道重建一次。
            if (stop.IsCancellationRequested) break;
            if (!rebuilt && attempt == 1 && last.Kind == CameraStreamFailureKind.Transient
                && !(history.LastWasRemote && last.CanTryRelay)
                && CameraGo2Rtc.RebuildStream(StreamName))
            {
                rebuilt = true;
                stop.WaitHandle.WaitOne(300);
                attempt--;
                continue;
            }

            // 两种远程连接都试过了，只有可能尚未醒来的电池机再等一轮。
            if (route == CameraLiveRoute.Relay && CameraGo2Rtc.ProbeRoute == null)
            {
                if (_live && _batteryPowered && last.Retryable && attempt < maxAttempts && Environment.TickCount64 < budget
                    && CameraGo2Rtc.RebuildStream(StreamName))
                {
                    stop.WaitHandle.WaitOne(3_000);
                    continue;
                }
                // 打洞和中继都是裸 UDP 握手，一次丢包就会两条同时失败。预算还够时
                // 清掉旧偏好，重建一份新的打洞+中继同时再试一轮，而不是干等一次就放弃。
                if (_live && !raceRetried && last.Retryable && last.CanTryRelay
                    && Environment.TickCount64 + 32_000 < budget)
                {
                    CameraGo2Rtc.ForgetFailedRoute(StreamName);
                    if (CameraGo2Rtc.RebuildStream(StreamName)
                        && CameraGo2Rtc.RequestedRoute(StreamName) is { } rebuiltRoute
                        && !rebuiltRoute.IsLocal())
                    {
                        raceRetried = true;
                        CameraOpenLog.Write($"远程线路未接通，重建打洞+中继再试一轮 {DeviceTag()}");
                        stop.WaitHandle.WaitOne(800);
                        attempt--;
                        continue;
                    }
                }
                break;
            }

            var retry = last.Retryable && attempt < maxAttempts && Environment.TickCount64 < budget;
            if (!retry) break;

            if (Debug) Console.WriteLine($"[dec] 第 {attempt} 次取流失败，重试：{last.Raw}");
            // 电池机每次重试前多留一点：它不是网络抖，是还没醒透
            stop.WaitHandle.WaitOne(_batteryPowered ? 3_000 : attempt * 600);
        }

        if (stop.IsCancellationRequested)
        {
            error = "已停止画面";
            return null;
        }

        _lastFailure = last;
        if (history.TriedRemote) CameraGo2Rtc.ForgetFailedRoute(StreamName);
        var diagnosis = CameraNetDiagnostics.Describe(_cameraIp, last, _batteryPowered, history)
            .WithConnectionInfo(history, last);
        Diagnosis = diagnosis;
        FirewallSuspect = diagnosis.FirewallSuspect;
        error = diagnosis.Text;
        if (!stop.IsCancellationRequested)
            CameraOpenLog.Write($"取流最终失败 {DeviceTag()} 末次请求={history.Last?.Label() ?? "未知"} "
                + $"直连={history.TriedLan} 远程={history.TriedRemote} 仅局域网={AppSettingsStore.CameraLanOnly} "
                + $"{diagnosis.Log}{subnetNote} 原因={last.Raw}");
        return null;
    }

    /// <summary>日志里用来对上设备：src= 后面那段 did。</summary>
    private string DeviceTag() => StreamName.Length > 0 ? "did=" + StreamName : "";

    /// <summary>这一路在画面源里的流名（取流地址的 src 参数）。</summary>
    private string StreamName
    {
        get
        {
            var i = _url.IndexOf("src=", StringComparison.Ordinal);
            if (i < 0) return "";
            var name = _url[(i + 4)..];
            var amp = name.IndexOf('&');
            return amp >= 0 ? name[..amp] : name;
        }
    }

    private bool OpenAvc(out string error)
    {
        error = "";
        var ret = WelsCreateDecoder(out _avc);
        if (ret != 0 || _avc == IntPtr.Zero)
        {
            _avc = IntPtr.Zero;
            error = "内置 H.264 解码器创建失败";
            return false;
        }

        try
        {
            // ISVCDecoder 没有虚析构，vtable 从 Initialize 开始：
            // 0 = Initialize，1 = Uninitialize，2 = DecodeFrame，3 = DecodeFrameNoDelay
            var vtable = Marshal.ReadIntPtr(_avc);
            var init = Marshal.GetDelegateForFunctionPointer<AvcInitialize>(Marshal.ReadIntPtr(vtable, 0));
            _avcDecode = Marshal.GetDelegateForFunctionPointer<AvcDecodeNoDelay>(
                Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));

            var param = new SDecodingParam
            {
                // 0xFF = 解所有 DQ 层；AVC 流实际只有一层
                TargetDqLayer = 0xFF,
                // ERROR_CON_SLICE_COPY
                EcActiveIdc = 2,
                VideoProperty = new SVideoProperty
                {
                    Size = (uint)Marshal.SizeOf<SVideoProperty>(),
                    VideoBsType = 0, // VIDEO_BITSTREAM_AVC
                },
            };

            if (init(_avc, ref param) != 0)
            {
                error = "内置 H.264 解码器初始化失败";
                WelsDestroyDecoder(_avc);
                _avc = IntPtr.Zero;
                _avcDecode = null;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            try { WelsDestroyDecoder(_avc); } catch { }
            _avc = IntPtr.Zero;
            _avcDecode = null;
            return false;
        }
    }

    /// <summary>
    /// 取一帧，转成 BGRA 写进 <paramref name="bgra"/>。
    /// 画面尺寸以真正解出来的帧为准：参数集里写的尺寸可能和首帧不一致（门锁猫眼就是
    /// 1920×1088 → 1536×1536），所以这里按需换一块更大的缓冲，再写回去给调用方。
    /// 返回 false 表示流结束或已被取消。
    /// </summary>
    public bool TryReadFrame(ref byte[] bgra, CancellationToken ct)
    {
        // 每轮按当前解码器分派，试档后编码可能在 H.264 和 HEVC 之间切换。
        while (!ct.IsCancellationRequested && !_stop.IsCancellationRequested && _source != null)
        {
            var decoded = false;
            if (_vt != null)
            {
                if (_vt.TryTakeFrame(ref bgra))
                {
                    _width = _vt.Width;
                    _height = _vt.Height;
                    _frameCount++;
                    decoded = true;
                }
            }
            else if (_hevc != IntPtr.Zero)
            {
                decoded = TakePicture(ref bgra);
            }

            if (!decoded)
            {
                if (!_source.TryReadPacket(out var packet))
                {
                    if (ct.IsCancellationRequested || _stop.IsCancellationRequested) return false;
                    var failure = _source.Failure;
                    if (_live) CameraOpenLog.Write($"直播读取中断 {DeviceTag()} 原因={failure.Raw}");
                    if (failure.CanTryAnotherQuality && AdvanceTier(false) && ReopenAtCurrentTier()) continue;
                    return false;
                }

                if (ct.IsCancellationRequested || _stop.IsCancellationRequested) return false;
                if (packet.ResetDecoder && !ResetLiveDecoder()) return false;

                if (_vt != null)
                {
                    _vt.Feed(packet.Data, packet.Dts, packet.Duration, _source.Timescale);
                    continue;
                }
                if (_codec == Fmp4LiveSource.VideoCodec.Hevc)
                {
                    if (_hevc == IntPtr.Zero) return false;
                    FeedAnnexB(packet.Data);
                    continue;
                }
                if (!DecodeAvc(packet.Data, ref bgra)) continue;
            }

            if (ct.IsCancellationRequested || _stop.IsCancellationRequested) return false;
            if (AdvanceTier(true))
            {
                if (!ReopenAtCurrentTier()) return false;
                continue;
            }

            if (_live)
            {
                _source.MarkFrameDecoded();
                if (_frameCount == 1)
                    CameraOpenLog.Write($"首帧解码成功 {DeviceTag()} {_width}×{_height} 总耗时={Environment.TickCount64 - _openedAt}ms");
            }
            return true;
        }

        return false;
    }

    /// <summary>只重建解码器，保留原视频连接和录制订阅。当前关键帧已经补齐参数集。</summary>
    private bool ResetLiveDecoder()
    {
        string error;
        try
        {
            _vt?.Dispose();
            _vt = null;
            if (PrepareDecoder(out error))
            {
                CameraOpenLog.Write($"画面停滞，已在关键帧重建解码器 {DeviceTag()}");
                return true;
            }
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
        }
        _lastFailure = new CameraStreamFailure(CameraStreamFailureKind.Stalled,
            CameraStreamFailure.StalledText, $"关键帧恢复失败：{error}");
        return false;
    }

    // 实测首帧，播放期间每秒检查一次。录制中的文件不能中途更换编码参数或尺寸。
    private bool AdvanceTier(bool measured, bool finish = false)
    {
        if (_quality == null || _stop.IsCancellationRequested || SampleCaptured != null) return false;
        var now = Environment.TickCount64;
        if (measured && _frameCount > 1 && now < _qualityRetryAt) return false;
        _qualityRetryAt = now + 1_000;
        // 解码器为了遮盖坏行可能裁了几行，档位对应原始画幅。
        var w = _fullWidth > 0 ? _fullWidth : _width;
        var h = _fullHeight > 0 ? _fullHeight : _height;
        return CameraGo2Rtc.CheckQuality(_did, _quality, _qualityRevision, measured ? w : 0, measured ? h : 0,
            finish || now - _openedAt > ProbeBudgetMs, _stop.Token);
    }

    /// <summary>换档后重开这一路：流和解码器都按新档重建，界面继续停在「正在连接」。</summary>
    private bool ReopenAtCurrentTier()
    {
        BeforeQualityReopen?.Invoke();
        try { _source?.Dispose(); } catch { /* 这次即将重新取流，旧连接已中断也能继续 */ }
        _source = null;
        try { _vt?.Dispose(); } catch { /* 旧 mac 解码器释放失败也不影响按新档重建 */ }
        _vt = null;
        _frameCount = 0;

        if (Debug) Console.WriteLine($"[dec] 换档重开 did={_did} subtype={CameraGo2Rtc.QualityFor(_did)}");

        var source = OpenSource(out var error);
        if (source == null && !_stop.IsCancellationRequested && _lastFailure.Fault != CameraStreamFaultKind.Auth
            && AdvanceTier(false, finish: true))
        {
            // 试探档位打不开时，恢复刚才确实能播放的档位，仅补开一次。
            source = OpenSource(out error);
        }
        if (source == null)
        {
            if (Debug) Console.WriteLine($"[dec] 换档后打不开：{error}");
            return false;
        }

        _lastFailure = CameraStreamFailure.None;
        _codec = source.Codec;
        _source = source;
        AttachSource(source);

        if (!PrepareDecoder(out var initError))
        {
            if (Debug) Console.WriteLine($"[dec] 换档后解码器没起来：{initError}");
            _lastFailure = new CameraStreamFailure(CameraStreamFailureKind.Other, initError, initError);
            source.Dispose();
            _source = null;
            return false;
        }

        return true;
    }

    /// <summary>把一帧的 Annex B 数据拆成单个 NAL 推进解码器，再跑一次解码。</summary>
    private void FeedAnnexB(byte[] data)
    {
        var search = 0;
        while (true)
        {
            var code = FindStartCode(data, search, out _, out var nalStart);
            if (code < 0) break;

            var next = FindStartCode(data, nalStart, out var nextCodeStart, out _);
            var end = next >= 0 ? nextCodeStart : data.Length;
            // 4 字节起始码前面那个 0 不属于上一个 NAL；尾部填充 0 也一起裁掉
            while (end > nalStart && data[end - 1] == 0) end--;

            if (end > nalStart)
            {
                var len = end - nalStart;
                // push 只认裸 NAL，必须从 start 拷出来，不能把整包从 0 位置传进去
                var nal = new byte[len];
                Buffer.BlockCopy(data, nalStart, nal, 0, len);
                var push = de265_push_NAL(_hevc, nal, len, 0, IntPtr.Zero);
                if (Debug && _frameCount < 1)
                    Console.WriteLine($"[dec] push nal type={(nal[0] >> 1) & 0x3F} len={len} ret={push}");
            }

            if (next < 0) break;
            search = next;
        }

        // 一个访问单元推完后跑解码，直到解码器说“还要更多输入”
        for (var guard = 0; guard < 64; guard++)
        {
            var err = de265_decode(_hevc, out var more);
            // 8 = DE265_ERROR_WAITING_FOR_INPUT_DATA，属于正常“还得再喂数据”
            if (err == 8) break;
            // 1000 以上是警告（PPS/SPS 头不规范等），libde265 仍会继续解；
            // 当成硬错误会吃掉整段云端录像，表现为一帧都不出。
            if (err >= 1000) continue;
            if (err != 0)
            {
                if (Debug) Console.WriteLine($"[dec] decode err {err}");
                break;
            }
            if (more == 0) break;
        }
    }

    /// <summary>找 Annex B 起始码；codeStart 是起始码第一个 0，nalStart 是 NAL 头。</summary>
    internal static int FindStartCode(byte[] data, int from, out int codeStart, out int nalStart)
    {
        codeStart = -1;
        nalStart = -1;
        for (var p = from; p + 3 <= data.Length; p++)
        {
            if (data[p] != 0 || data[p + 1] != 0 || data[p + 2] != 1) continue;
            codeStart = p > from && data[p - 1] == 0 ? p - 1 : p;
            nalStart = p + 3;
            return p;
        }
        return -1;
    }

    /// <summary>OpenH264 解一个访问单元；有画面就转成 BGRA 并返回 true。</summary>
    private unsafe bool DecodeAvc(byte[] annexB, ref byte[] bgra)
    {
        if (_avc == IntPtr.Zero || _avcDecode == null) return false;

        var dst = stackalloc IntPtr[3];
        dst[0] = dst[1] = dst[2] = IntPtr.Zero;
        var info = new SBufferInfo();

        int state;
        fixed (byte* src = annexB)
        {
            state = _avcDecode(_avc, src, annexB.Length, dst, ref info);
        }

        if (state != 0)
        {
            if (Debug) Console.WriteLine($"[dec] avc decode state {state}");
            return false;
        }
        if (info.BufferStatus != 1) return false;
        if (dst[0] == IntPtr.Zero) return false;

        var w = info.UsrData.Width;
        var h = info.UsrData.Height;
        if (w <= 0 || h <= 0) return false;

        var yStride = info.UsrData.Stride0;
        var uvStride = info.UsrData.Stride1;
        if (yStride <= 0 || uvStride <= 0) return false;

        // 降帧的小画面：这一帧已经解完（参考帧照常更新），只是不转 BGRA 不上屏。
        if (MinFrameIntervalMs > 0 && _frameCount > 0 && Environment.TickCount64 < _nextConvertAt)
            return false;

        var need = w * h * 4;
        if (bgra.Length < need) bgra = new byte[need];

        ConvertYuv420((byte*)dst[0], yStride, (byte*)dst[1], uvStride, (byte*)dst[2], uvStride,
            bgra, w, h);

        // AVC 丢包时 OpenH264 也可能留下同样的空行，走同一套补/裁
        if (w != _fullWidth || h != _fullHeight)
        {
            _fullWidth = w;
            _fullHeight = h;
            _cropRows = 0;
        }
        h -= RepairBottomArtifact(bgra, w, h);
        if (w != _width || h != _height) { _width = w; _height = h; }

        if (Debug && _frameCount < 5)
            Console.WriteLine($"[dec] avc frame {_frameCount} {w}x{h} y={yStride} uv={uvStride}");
        _frameCount++;
        if (MinFrameIntervalMs > 0) _nextConvertAt = Environment.TickCount64 + MinFrameIntervalMs;
        return true;
    }

    /// <summary>取一张已经解好的画面并转换；没有就返回 false。</summary>
    private unsafe bool TakePicture(ref byte[] bgra)
    {
        var img = de265_get_next_picture(_hevc);
        if (img == IntPtr.Zero) return false;

        try
        {
            // 降帧的小画面：没到节拍的整帧只释放、不转换（参考帧已经解完，不影响后续解码）。
            if (MinFrameIntervalMs > 0 && _frameCount > 0 && Environment.TickCount64 < _nextConvertAt)
                return false;

            var w = de265_get_image_width(img, 0);
            var h = de265_get_image_height(img, 0);
            if (w <= 0 || h <= 0) return false;
            if (de265_get_chroma_format(img) != 1 || de265_get_bits_per_pixel(img, 0) != 8) return false;

            var yPlane = de265_get_image_plane(img, 0, out var yStride);
            var uPlane = de265_get_image_plane(img, 1, out var uStride);
            var vPlane = de265_get_image_plane(img, 2, out var vStride);
            if (yPlane == IntPtr.Zero || uPlane == IntPtr.Zero || vPlane == IntPtr.Zero) return false;

            MeasurePlanes(uPlane, uStride, vPlane, vStride, w, h, out var voidRatio, out var crazyRatio);

            // 云端录像本身损坏时，libde265 会把坏片放大成整帧随机色马赛克，后面每一帧都跟着坏。
            // 这种帧不覆盖上一帧画面，保留上一张继续走时间轴，比露一片马赛克好看。首帧没有历史可留，照常出图。
            if (_frameCount > 0 && (voidRatio >= DamagedVoidThreshold || crazyRatio >= DamagedCrazyThreshold))
            {
                _damagedFrames++;
                if (Debug) Console.WriteLine($"[dec] 跳过损坏帧 #{_frameCount} void={voidRatio:F3} crazy={crazyRatio:F3}");
                // 直播继续等下一帧，旧像素不能刷新停滞计时。回看仍按原采样推进时间轴。
                if (_live) return false;
                _frameCount++;
                return true;
            }

            // 首帧尺寸可能比参数集里的大：不扩缓冲就会写越界（AccessViolation）
            var need = w * h * 4;
            if (bgra.Length < need) bgra = new byte[need];

            ConvertYuv420((byte*)yPlane, yStride, (byte*)uPlane, uStride, (byte*)vPlane, vStride, bgra, w, h);

            // 丢包时没解出来的底部会留在 YUV 全 0（转出来是一片亮绿）。
            // 全宽的细绿边直接裁；半宽或缺得多的块不裁（裁了画面会跳），按上一帧补齐。
            if (w != _fullWidth || h != _fullHeight)
            {
                _fullWidth = w;
                _fullHeight = h;
                _cropRows = 0;
            }
            h -= RepairBottomArtifact(bgra, w, h);

            if (w != _width || h != _height) { _width = w; _height = h; }

            if (Debug && _frameCount < 5)
                Console.WriteLine($"[dec] frame {_frameCount} {w}x{h} y={yStride} u={uStride} v={vStride}");
            _frameCount++;
            if (MinFrameIntervalMs > 0) _nextConvertAt = Environment.TickCount64 + MinFrameIntervalMs;
            return true;
        }
        finally
        {
            de265_release_next_picture(_hevc);
        }
    }

    /// <summary>被判定为损坏、没有上屏的帧数（云端录像本身坏掉的那段花屏帧）。</summary>
    public int DamagedFrames => _damagedFrames;

    /// <summary>
    /// 转 BGRA 之前按色度平面统计：空白区域占比（U/V 都是 0）、离群色度占比（离中性灰过远的非空白采样点）。
    /// 随机色花屏的色度值接近均匀分布，离群占比会明显高于真实画面；大片没解出来的区域则空白占比很高。
    /// 隔行隔列抽样（约为全扫的 1/4）：缺块和整帧花屏都是大面积特征，抽样统计足够稳，省掉每帧上百万次判断。
    /// </summary>
    private static unsafe void MeasurePlanes(IntPtr uPlane, int uStride, IntPtr vPlane, int vStride, int w, int h, out double voidRatio, out double crazyRatio)
    {
        var cw = (w + 1) / 2;
        var ch = (h + 1) / 2;
        long voids = 0, crazy = 0, total = 0;
        var u = (byte*)uPlane;
        var v = (byte*)vPlane;
        const int step = 2;
        for (var row = 0; row < ch; row += step)
        {
            var ur = u + row * uStride;
            var vr = v + row * vStride;
            for (var col = 0; col < cw; col += step)
            {
                total++;
                var uu = ur[col];
                var vv = vr[col];
                if (uu == 0 && vv == 0) { voids++; continue; }
                var du = Math.Abs(uu - 128);
                var dv = Math.Abs(vv - 128);
                if (du * du + dv * dv > 4900) crazy++;
            }
        }
        voidRatio = total == 0 ? 0 : (double)voids / total;
        crazyRatio = total == 0 ? 0 : (double)crazy / total;
    }

    /// <summary>
    /// 丢包时没解出来的底部会留在 YUV 全 0（转出来正好是 <c>0,135,0</c> 的亮绿）。
    /// 全宽、不高的绿边直接裁掉；半宽的缺块或很高的缺块不裁——裁了画面会上下跳，
    /// 改用上一帧同一位置的像素补回去，没有历史就沿用缺块上方最后一行。
    /// 返回要裁掉的行数（0 = 保持整幅画面）。
    /// </summary>
    private int RepairBottomArtifact(byte[] bgra, int w, int h)
    {
        var band = FindBottomVoidBand(bgra, w, h, out var fullRowRatio);

        if (band > 0)
        {
            // 全宽的空行是编码器没填的整行，裁掉最干净；半宽的块裁了会丢掉旁边的真实画面
            if (fullRowRatio >= 0.9 && band <= Math.Max(4, h / 6))
            {
                if (band > _cropRows) _cropRows = band;
            }
            else
            {
                PatchVoidRows(bgra, w, h, h - band);
            }
        }

        var crop = Math.Min(_cropRows, Math.Max(0, h - 2));
        if (crop > 0)
        {
            // 已经按老办法裁过一条的流：裁切之外新长出来的缺块也要补掉
            var visible = h - crop;
            var bandTop = h - band;
            if (band > 0 && bandTop < visible)
                PatchVoidRows(bgra, w, h, bandTop, visible);
        }

        RememberCleanBottom(bgra, w, h, h - crop);

        if (band > 0 && (band != _voidLogged || crop != _cropLogged))
        {
            _voidLogged = band;
            _cropLogged = crop;
            CameraOpenLog.Write(crop > 0
                ? $"{DeviceTag()} 画面尺寸 {w}x{h}，底部绿边裁掉 {crop} 行"
                : $"{DeviceTag()} 画面尺寸 {w}x{h}，底部缺块 {band} 行，已按上一帧补齐");
        }

        return crop;
    }

    /// <summary>
    /// 从画面底部往上找连续的空像素行，返回缺块高度；<paramref name="fullRowRatio"/> 是全宽行占缺块的比例。
    /// 绿边不一定正好贴着最底：下面可能还有几行黑边，所以允许中间断两三行。
    /// </summary>
    private static int FindBottomVoidBand(byte[] bgra, int w, int h, out double fullRowRatio)
    {
        fullRowRatio = 0;
        var step = 8;
        var samples = Math.Max(1, (w + step - 1) / step);
        var maxScan = h;
        var top = h;
        var gap = 0;
        var greenRows = 0;
        var fullRows = 0;

        int RowVoidCount(int y)
        {
            var row = y * w * 4;
            var count = 0;
            for (var x = 0; x < w; x += step)
                if (IsDecoderVoid(bgra, row + x * 4)) count++;
            return count;
        }

        for (var y = h - 1; y >= h - maxScan && y >= 0; y--)
        {
            var fraction = (double)RowVoidCount(y) / samples;
            if (fraction < 0.2)
            {
                if (++gap > 3) break;
                continue;
            }

            gap = 0;
            top = y;
            greenRows++;
            if (fraction >= 0.9) fullRows++;
        }

        var band = h - top;
        if (band < 2) return 0;
        fullRowRatio = greenRows == 0 ? 0 : (double)fullRows / band;
        return band;
    }

    /// <summary>解码器没写过的像素：YUV 全 0 → BGRA 就是 0,135,0 的纯绿。</summary>
    private static bool IsDecoderVoid(byte[] p, int i)
        => p[i] <= 10 && p[i + 1] >= 118 && p[i + 1] <= 152 && p[i + 2] <= 10;

    /// <summary>把一段里的空像素补掉：优先用上一帧同位置，其次沿用缺块上方最后一行。</summary>
    private void PatchVoidRows(byte[] bgra, int w, int h, int from, int toExclusive = -1)
    {
        if (toExclusive < 0) toExclusive = h;
        if (from >= toExclusive) return;

        EnsurePatch(w, h);
        var rowBytes = w * 4;
        var fallbackTop = Math.Max(0, from - 1);
        var fallbackRow = fallbackTop * rowBytes;
        var history = _patchReady;

        for (var y = from; y < toExclusive; y++)
        {
            var row = y * rowBytes;
            var patchRow = (y - _patchTop) * rowBytes;
            var useHistory = history && y >= _patchTop && y < _patchTop + _patchRows;

            for (var x = 0; x < w; x++)
            {
                var i = row + x * 4;
                if (!IsDecoderVoid(bgra, i)) continue;

                if (useHistory)
                {
                    var j = patchRow + x * 4;
                    if (!IsDecoderVoid(_patch!, j))
                    {
                        bgra[i] = _patch![j];
                        bgra[i + 1] = _patch[j + 1];
                        bgra[i + 2] = _patch[j + 2];
                        bgra[i + 3] = 255;
                        continue;
                    }
                }
                else if (history && y < _patchTop)
                {
                    // 缺块比参考条还高（整帧都空）：用参考条顶行往上顶着，别留一片黑
                    var j = x * 4;
                    if (!IsDecoderVoid(_patch!, j))
                    {
                        bgra[i] = _patch![j];
                        bgra[i + 1] = _patch[j + 1];
                        bgra[i + 2] = _patch[j + 2];
                        bgra[i + 3] = 255;
                        continue;
                    }
                }

                if (y > fallbackTop)
                {
                    var k = fallbackRow + x * 4;
                    if (!IsDecoderVoid(bgra, k))
                    {
                        bgra[i] = bgra[k];
                        bgra[i + 1] = bgra[k + 1];
                        bgra[i + 2] = bgra[k + 2];
                        bgra[i + 3] = 255;
                        continue;
                    }
                }

                // 整帧都缺（极少见）时至少别再是绿色
                bgra[i] = 0;
                bgra[i + 1] = 0;
                bgra[i + 2] = 0;
                bgra[i + 3] = 255;
            }
        }
    }

    /// <summary>参考帧按条存：只留画面下方一段，3K 一路约 6MB，不跟整帧一起涨。</summary>
    private void EnsurePatch(int w, int h)
    {
        var rows = Math.Min(h, Math.Max(64, h / 3));
        if (_patch != null && _patchW == w && _patchH == h && _patchRows == rows) return;

        _patch = new byte[w * rows * 4];
        _patchW = w;
        _patchH = h;
        _patchRows = rows;
        _patchTop = h - rows;
        _patchReady = false;
    }

    /// <summary>把这一帧底部还没裁掉的部分留作下一帧的参考。</summary>
    private void RememberCleanBottom(byte[] bgra, int w, int h, int visibleH)
    {
        EnsurePatch(w, h);
        var rowBytes = w * 4;
        var top = Math.Max(_patchTop, 0);
        var bottom = Math.Min(visibleH, h);
        if (bottom <= top)
        {
            _patchReady = false;
            return;
        }

        Buffer.BlockCopy(bgra, top * rowBytes, _patch!, (top - _patchTop) * rowBytes,
            (bottom - top) * rowBytes);
        _patchReady = true;
    }

    /// <summary>BT.709 limited range 的 4:2:0 8bit → BGRA，按行并行；4 像素一组走 SIMD，数学和逐像素版本完全一致。</summary>
    private static unsafe void ConvertYuv420(byte* yPlane, int yStride, byte* uPlane, int uStride,
        byte* vPlane, int vStride, byte[] bgra, int w, int h)
    {
        var dstStride = w * 4;
        fixed (byte* dst = bgra)
        {
            var d0 = dst;
            Parallel.For(0, h, y =>
            {
                var rowY = yPlane + y * yStride;
                var rowU = uPlane + (y >> 1) * uStride;
                var rowV = vPlane + (y >> 1) * vStride;
                var rowD = d0 + y * dstStride;
                var x = 0;

                // 4 像素 = 2 对色度采样（4:2:0 每 2 像素共用一组 U/V），正好落进一个 128 位向量
                var c298 = Vector128.Create(298);
                var c409 = Vector128.Create(409);
                var c100 = Vector128.Create(100);
                var c208 = Vector128.Create(208);
                var c516 = Vector128.Create(516);
                var c128 = Vector128.Create(128);
                var c255 = Vector128.Create(255);
                var zero = Vector128<int>.Zero;
                // Narrow 之后的字节顺序是 b0..b3 g0..g3 r0..r3 255×4，按 BGRA 交错
                var bgraOrder = Vector128.Create((byte)0, 4, 8, 15, 1, 5, 9, 15,
                    2, 6, 10, 15, 3, 7, 11, 15);
                for (; x + 3 < w; x += 4)
                {
                    var yv = Vector128.Create(rowY[x] - 16, rowY[x + 1] - 16,
                        rowY[x + 2] - 16, rowY[x + 3] - 16);
                    var c = x >> 1;
                    var u0 = rowU[c] - 128;
                    var u1 = rowU[c + 1] - 128;
                    var v0 = rowV[c] - 128;
                    var v1 = rowV[c + 1] - 128;
                    var uv = Vector128.Create(u0, u0, u1, u1);
                    var vv = Vector128.Create(v0, v0, v1, v1);

                    var r = Vector128.ShiftRightArithmetic(c298 * yv + c409 * vv + c128, 8);
                    var g = Vector128.ShiftRightArithmetic(c298 * yv - c100 * uv - c208 * vv + c128, 8);
                    var b = Vector128.ShiftRightArithmetic(c298 * yv + c516 * uv + c128, 8);
                    r = Vector128.Min(Vector128.Max(r, zero), c255);
                    g = Vector128.Min(Vector128.Max(g, zero), c255);
                    b = Vector128.Min(Vector128.Max(b, zero), c255);

                    // 无符号窄化：int → ushort → byte（有符号版本在大值上有饱和歧义，这里先按 uint 看）
                    var bg = Vector128.Narrow(Vector128.AsUInt32(b), Vector128.AsUInt32(g));
                    var ra = Vector128.Narrow(Vector128.AsUInt32(r), Vector128.Create(255u));
                    var bytes = Vector128.Narrow(bg, ra);
                    *(Vector128<byte>*)(rowD + x * 4) = Vector128.Shuffle(bytes, bgraOrder);
                }
                for (; x < w; x++)
                {
                    var yy = rowY[x] - 16;
                    var u = rowU[x >> 1] - 128;
                    var v = rowV[x >> 1] - 128;
                    var r = Clip((298 * yy + 409 * v + 128) >> 8);
                    var g = Clip((298 * yy - 100 * u - 208 * v + 128) >> 8);
                    var b = Clip((298 * yy + 516 * u + 128) >> 8);
                    var o = x * 4;
                    rowD[o] = (byte)b;
                    rowD[o + 1] = (byte)g;
                    rowD[o + 2] = (byte)r;
                    rowD[o + 3] = 255;
                }
            });
        }
    }

    private static int Clip(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    /// <summary>
    /// 让这一路立刻停下来（停止画面 / 关窗）：断开正在进行的网络读取和开流握手，
    /// 解码线程不必再等到超时才回来。
    /// 原生解码器不在这里释放——解码线程还用着它，跨线程 free 会在原生层崩，留给线程自己收尾。
    /// </summary>
    public void Abort()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { /* 解码线程已完成释放 */ return; }
        try { _activeSource?.Abort(); } catch { /* 连接已经断开：重复中断没有副作用 */ }
        try { _source?.Abort(); } catch { /* 同上 */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_quality != null && SharedQuality == null) CameraGo2Rtc.EndQuality(_did, _quality);
        _lastFailure = LastFailure;
        if (!ReferenceEquals(_activeSource, _source)) _activeSource?.Dispose();
        _activeSource = null;
        try { _source?.Dispose(); } catch { }
        try { _vt?.Dispose(); } catch { }
        try { if (_hevc != IntPtr.Zero) de265_free_decoder(_hevc); } catch { }
        try { if (_avc != IntPtr.Zero) WelsDestroyDecoder(_avc); } catch { }
        _source = null;
        _vt = null;
        _hevc = IntPtr.Zero;
        _avc = IntPtr.Zero;
        _avcDecode = null;
        _stop.Dispose();
    }
}

/// <summary>从 hvcC 参数集里读 SPS，拿初始画面尺寸（最终以真正解出来的画面为准）。</summary>
internal static class HvcC
{
    public static (int width, int height) ReadSize(byte[] hvcC)
    {
        try
        {
            if (hvcC.Length < 23) return (1920, 1088);

            var p = 22;
            var arrays = hvcC[p++];
            for (var i = 0; i < arrays; i++)
            {
                var nalType = hvcC[p++] & 0x3F;
                var count = ReadU16(hvcC, p); p += 2;
                for (var j = 0; j < count; j++)
                {
                    var len = ReadU16(hvcC, p); p += 2;
                    if (nalType == 33 /* SPS */ && len > 0 && p + len <= hvcC.Length)
                        return ParseSps(hvcC, p, len);
                    p += len;
                }
            }
        }
        catch
        {
            // 参数集不规范时退回默认
        }
        return (1920, 1088);
    }

    private static (int width, int height) ParseSps(byte[] data, int offset, int length)
    {
        var bits = new BitReader(data, offset, length);
        bits.Skip(16);                        // NAL 头
        bits.Skip(4);                         // sps_video_parameter_set_id
        var maxSubLayers = bits.ReadUe();
        bits.Skip(1);                         // sps_temporal_id_nesting_flag
        bits.Skip(96);                        // profile_tier_level 通用部分
        if (maxSubLayers > 0) return (1920, 1088);
        bits.ReadUe();                        // sps_seq_parameter_set_id
        var chroma = bits.ReadUe();
        if (chroma == 3) bits.Skip(1);
        var w = bits.ReadUe();
        var h = bits.ReadUe();
        if (bits.ReadFlag())
        {
            var left = bits.ReadUe();
            var right = bits.ReadUe();
            var top = bits.ReadUe();
            var bottom = bits.ReadUe();
            var subW = chroma is 1 or 2 ? 2 : 1;
            var subH = chroma == 1 ? 2 : 1;
            w -= (left + right) * subW;
            h -= (top + bottom) * subH;
        }
        return (w, h);
    }

    private static int ReadU16(byte[] b, int p) => (b[p] << 8) | b[p + 1];

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private readonly int _end;
        private int _pos;

        public BitReader(byte[] data, int offset, int length)
        {
            _data = data;
            _pos = offset * 8;
            _end = (offset + length) * 8;
        }

        public bool ReadFlag() => ReadBit() != 0;

        public int ReadBit()
        {
            if (_pos >= _end) throw new InvalidOperationException("参数集越界");
            var bit = (_data[_pos >> 3] >> (7 - (_pos & 7))) & 1;
            _pos++;
            return bit;
        }

        public void Skip(int n) => _pos += n;

        public int ReadUe()
        {
            var zeros = 0;
            while (ReadBit() == 0)
            {
                if (++zeros > 16) throw new InvalidOperationException("参数集异常");
            }
            var value = 1;
            for (var i = 0; i < zeros; i++) value = (value << 1) | ReadBit();
            return value - 1;
        }
    }
}

/// <summary>从 avcC 参数集里读 SPS，拿初始画面尺寸（最终以真正解出来的画面为准）。</summary>
internal static class AvcC
{
    public static (int width, int height) ReadSize(byte[] avcC)
    {
        try
        {
            if (avcC.Length < 7) return (1920, 1088);

            var p = 6;
            var spsCount = avcC[5] & 0x1F;
            for (var i = 0; i < spsCount; i++)
            {
                if (p + 2 > avcC.Length) break;
                var len = (avcC[p] << 8) | avcC[p + 1]; p += 2;
                if (len <= 0 || p + len > avcC.Length) break;

                var size = ParseSps(avcC, p, len);
                if (size.width > 0 && size.height > 0) return size;
                p += len;
            }
        }
        catch
        {
            // 参数集不规范时退回默认
        }
        return (1920, 1088);
    }

    private static (int width, int height) ParseSps(byte[] data, int offset, int length)
    {
        var rbsp = ToRbsp(data, offset, length);
        var bits = new BitReader(rbsp);

        bits.Skip(8);                         // NAL 头
        var profile = bits.ReadBits(8);
        bits.Skip(8);                         // constraint_set_flags
        bits.Skip(8);                         // level_idc
        bits.ReadUe();                        // seq_parameter_set_id

        var chroma = 1;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = bits.ReadUe();
            if (chroma == 3) bits.Skip(1);
            bits.ReadUe();                    // bit_depth_luma_minus8
            bits.ReadUe();                    // bit_depth_chroma_minus8
            bits.Skip(1);                     // qpprime_y_zero_transform_bypass_flag

            // 带缩放矩阵的 SPS 很少见，解析成本高，直接退回默认尺寸
            if (bits.ReadFlag()) return (0, 0);
        }

        bits.ReadUe();                        // log2_max_frame_num_minus4

        var pocType = bits.ReadUe();
        if (pocType == 0)
        {
            bits.ReadUe();                    // log2_max_pic_order_cnt_lsb_minus4
        }
        else if (pocType == 1)
        {
            bits.Skip(1);                     // delta_pic_order_always_zero_flag
            bits.ReadSe();                    // offset_for_non_ref_pic
            bits.ReadSe();                    // offset_for_top_to_bottom_field
            var cycle = bits.ReadUe();
            for (var i = 0; i < cycle; i++) bits.ReadSe();
        }

        bits.ReadUe();                        // max_num_ref_frames
        bits.Skip(1);                         // gaps_in_frame_num_value_allowed_flag

        var widthMbs = bits.ReadUe() + 1;
        var heightMapUnits = bits.ReadUe() + 1;
        var frameMbsOnly = bits.ReadFlag();
        if (!frameMbsOnly) bits.Skip(1);      // mb_adaptive_frame_field_flag
        bits.Skip(1);                         // direct_8x8_inference_flag

        var cropLeft = 0;
        var cropRight = 0;
        var cropTop = 0;
        var cropBottom = 0;
        if (bits.ReadFlag())
        {
            cropLeft = bits.ReadUe();
            cropRight = bits.ReadUe();
            cropTop = bits.ReadUe();
            cropBottom = bits.ReadUe();
        }

        var subW = chroma is 1 or 2 ? 2 : 1;
        var subH = chroma == 1 ? 2 : 1;
        var w = widthMbs * 16 - (cropLeft + cropRight) * subW;
        var h = (frameMbsOnly ? 1 : 2) * heightMapUnits * 16 - (cropTop + cropBottom) * subH;
        return (w, h);
    }

    /// <summary>去掉防竞争字节（00 00 03 → 00 00），得到 RBSP。</summary>
    private static byte[] ToRbsp(byte[] data, int offset, int length)
    {
        var output = new byte[length];
        var n = 0;
        var zeros = 0;
        for (var i = 0; i < length; i++)
        {
            var b = data[offset + i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            output[n++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        if (n == output.Length) return output;
        Array.Resize(ref output, n);
        return output;
    }

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private readonly int _end;
        private int _pos;

        public BitReader(byte[] data)
        {
            _data = data;
            _pos = 0;
            _end = data.Length * 8;
        }

        public bool ReadFlag() => ReadBit() != 0;

        public int ReadBit()
        {
            if (_pos >= _end) throw new InvalidOperationException("参数集越界");
            var bit = (_data[_pos >> 3] >> (7 - (_pos & 7))) & 1;
            _pos++;
            return bit;
        }

        public void Skip(int n) => _pos += n;

        public int ReadBits(int n)
        {
            var value = 0;
            for (var i = 0; i < n; i++) value = (value << 1) | ReadBit();
            return value;
        }

        public int ReadUe()
        {
            var zeros = 0;
            while (ReadBit() == 0)
            {
                if (++zeros > 16) throw new InvalidOperationException("参数集异常");
            }
            var value = 1;
            for (var i = 0; i < zeros; i++) value = (value << 1) | ReadBit();
            return value - 1;
        }

        public int ReadSe()
        {
            var code = ReadUe();
            return (code & 1) != 0 ? (code + 1) / 2 : -(code / 2);
        }
    }
}
