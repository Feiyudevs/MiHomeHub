// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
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
    /// <summary>摄像机的局域网地址：只用于失败后的网络体检，取流本身走本地画面源。</summary>
    private readonly string _cameraIp;
    /// <summary>电池供电的摄像机：休眠时不接局域网连接，失败提示要按这个说。</summary>
    private readonly bool _batteryPowered;
    private Fmp4LiveSource? _source;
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
    private bool _eof;
    private int _frameCount;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("CAM_DEBUG") == "1";

    public CameraVideoDecoder(string url, string? cameraIp = null, bool batteryPowered = false)
    {
        _url = url;
        _cameraIp = cameraIp ?? "";
        _batteryPowered = batteryPowered;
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

    /// <summary>最后一次失败的体检结论，界面按「标题 / 说明 / 文件」三段排版。</summary>
    internal CameraNetDiagnostics.CameraDiagnosis Diagnosis { get; private set; }

    public bool Open(out string error)
    {
        error = "";
        try
        {
            if (!CameraNative.Ensure())
            {
                error = "内置解码库落盘失败";
                return false;
            }

            var source = OpenSource(out error);
            if (source == null) return false;

            _source = source;
            source.SampleCaptured += (data, dts, dur, key, cto) => SampleCaptured?.Invoke(data, dts, dur, key, cto);
            _codec = source.Codec;

            if (OperatingSystem.IsMacOS())
            {
                // macOS：HEVC / H.264 都交给系统 VideoToolbox，随包的 dll 在这条路上用不上
                var macSize = _codec == Fmp4LiveSource.VideoCodec.Hevc
                    ? HvcC.ReadSize(source.Extradata!)
                    : AvcC.ReadSize(source.Extradata!);
                _width = macSize.width;
                _height = macSize.height;

                _vt = new VideoToolboxDecoder(_codec, source.ParameterSets, source.NalLengthSize, _width, _height);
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

            if (_codec == Fmp4LiveSource.VideoCodec.Hevc)
            {
                var size = HvcC.ReadSize(source.Extradata!);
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
                de265_start_worker_threads(_hevc, 2);
                if (Debug) Console.WriteLine($"[dec] libde265 就绪 {_width}x{_height}");
            }
            else
            {
                var size = AvcC.ReadSize(source.Extradata!);
                _width = size.width;
                _height = size.height;

                if (!OpenAvc(out var avcError))
                {
                    error = avcError;
                    return false;
                }
                if (Debug) Console.WriteLine($"[dec] OpenH264 就绪 {_width}x{_height}");
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Dispose();
            return false;
        }
    }

    /// <summary>
    /// 取流：画面源第一次不出流很常见（P2P 握手抖一下、上一条会话还没放掉），
    /// 换一次握手往往就通了，所以在这一层自动重试，界面不用感知。
    /// 只有「重试可能有用」的失败才重试；配置类错误（没有这一路、型号不支持）直接报。
    /// </summary>
    private Fmp4LiveSource? OpenSource(out string error)
    {
        error = "";
        var maxAttempts = 3;

        // 摄像机不在本机任何一个网段里时，重试只是让用户多等两轮：一次就够，赶紧把原因说清楚
        var subnetNote = "";
        if (_cameraIp.Length > 0)
        {
            var locals = CameraNetDiagnostics.LocalIPv4();
            if (!CameraNetDiagnostics.SameSubnet(_cameraIp, locals, out var localSummary))
            {
                maxAttempts = 1;
                subnetNote = $" 本机={localSummary}";
            }
        }

        // 电池摄像机唤醒要十几秒（门锁实测首字节 6~20 秒），单次等 20 秒；
        // 整体给 28 秒，再久界面就是在空转，不如早点把原因交给用户
        var budget = Environment.TickCount64 + 28_000;
        CameraStreamFailure last = CameraStreamFailure.None;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var source = new Fmp4LiveSource();
            if (source.Open(_url, out var raw)) return source;

            last = source.Failure;
            source.Dispose();

            var retry = last.Retryable && attempt < maxAttempts && Environment.TickCount64 < budget;
            CameraOpenLog.Write($"打开画面失败（第 {attempt}/{maxAttempts} 次）{DeviceTag()} 地址={_cameraIp} "
                                + $"{(last.Raw.Length > 0 ? last.Raw : raw)}");
            if (!retry) break;

            if (Debug) Console.WriteLine($"[dec] 第 {attempt} 次取流失败，重试：{last.Raw}");
            Thread.Sleep(attempt * 600);
        }

        // 失败到底是地址变了、不在同一个网络，还是被会话占着：在这里分开说清楚，别让用户去猜
        var diagnosis = CameraNetDiagnostics.Describe(_cameraIp, last, _batteryPowered);
        Diagnosis = diagnosis;
        FirewallSuspect = diagnosis.FirewallSuspect;
        error = diagnosis.Text;
        CameraOpenLog.Write($"取流最终失败 {DeviceTag()} {diagnosis.Log}{subnetNote} 原因={last.Raw}");
        return null;
    }

    /// <summary>日志里用来对上设备：src= 后面那段 did。</summary>
    private string DeviceTag()
    {
        var i = _url.IndexOf("src=", StringComparison.Ordinal);
        if (i < 0) return "";
        var did = _url[(i + 4)..];
        var amp = did.IndexOf('&');
        if (amp >= 0) did = did[..amp];
        return "did=" + did;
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
    public unsafe bool TryReadFrame(ref byte[] bgra, CancellationToken ct)
    {
        if (_source == null) return false;
        if (OperatingSystem.IsMacOS()) return TryReadMacFrame(ref bgra, ct);
        if (_codec == Fmp4LiveSource.VideoCodec.Avc) return TryReadAvcFrame(ref bgra, ct);
        if (_hevc == IntPtr.Zero) return false;

        while (!ct.IsCancellationRequested)
        {
            if (TakePicture(ref bgra)) return true;
            if (_eof) return false;

            if (!_source.TryReadPacket(out var packet))
            {
                _eof = true;
                continue;
            }

            FeedAnnexB(packet.Data);
        }

        return false;
    }

    /// <summary>macOS 路径：一帧喂给 VideoToolbox，系统同步解完就把画面交出来。</summary>
    private bool TryReadMacFrame(ref byte[] bgra, CancellationToken ct)
    {
        if (_vt == null) return false;

        while (!ct.IsCancellationRequested)
        {
            var buf0 = bgra;
            if (_vt.TryTakeFrame(ref buf0))
            {
                bgra = buf0;
                SyncMacSize();
                _frameCount++;
                return true;
            }
            if (_eof) return false;

            if (!_source!.TryReadPacket(out var packet))
            {
                _eof = true;
                continue;
            }

            _vt.Feed(packet.Data, packet.Dts, packet.Duration, _source.Timescale);

            var buf = bgra;
            if (_vt.TryTakeFrame(ref buf))
            {
                bgra = buf;
                SyncMacSize();
                _frameCount++;
                return true;
            }
        }

        return false;
    }

    /// <summary>真正解出来的尺寸可能和参数集里写的差几行（1088 → 1080），上层按这个开位图。</summary>
    private void SyncMacSize()
    {
        if (_vt == null) return;
        _width = _vt.Width;
        _height = _vt.Height;
    }

    /// <summary>H.264 路径：一个采样一次 DecodeFrameNoDelay，有画面就立刻转 BGRA。</summary>
    private bool TryReadAvcFrame(ref byte[] bgra, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_eof) return false;

            if (!_source!.TryReadPacket(out var packet))
            {
                _eof = true;
                return false;
            }

            if (DecodeAvc(packet.Data, ref bgra)) return true;
        }

        return false;
    }

    /// <summary>把一帧的 Annex B 数据拆成单个 NAL 推进解码器，再跑一次解码。</summary>
    private void FeedAnnexB(byte[] data)
    {
        var p = 0;
        while (p + 3 <= data.Length)
        {
            if (!(data[p] == 0 && data[p + 1] == 0 && data[p + 2] == 1))
            {
                p++;
                continue;
            }

            p += 3;
            if (p < data.Length && data[p] == 0) p++; // 四字节起始码多出来的那个 0
            var start = p;
            if (start >= data.Length) break;

            var next = start;
            while (next + 3 <= data.Length)
            {
                if (data[next] == 0 && data[next + 1] == 0 && data[next + 2] == 1) break;
                next++;
            }

            var len = Math.Min(next, data.Length) - start;
            if (len > 0)
            {
                // push 只认裸 NAL，必须从 start 拷出来，不能把整包从 0 位置传进去
                var nal = new byte[len];
                Buffer.BlockCopy(data, start, nal, 0, len);
                de265_push_NAL(_hevc, nal, len, 0, IntPtr.Zero);
            }
            p = next;
        }

        // 一个访问单元推完后跑解码，直到解码器说“还要更多输入”
        for (var guard = 0; guard < 64; guard++)
        {
            var err = de265_decode(_hevc, out var more);
            // 8 = DE265_ERROR_WAITING_FOR_INPUT_DATA，属于正常“还得再喂数据”
            if (err == 8) break;
            if (err != 0)
            {
                if (Debug) Console.WriteLine($"[dec] decode err {err}");
                break;
            }
            if (more == 0) break;
        }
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

        if (w != _width || h != _height) { _width = w; _height = h; }

        var yStride = info.UsrData.Stride0;
        var uvStride = info.UsrData.Stride1;
        if (yStride <= 0 || uvStride <= 0) return false;

        var need = w * h * 4;
        if (bgra.Length < need) bgra = new byte[need];

        ConvertYuv420((byte*)dst[0], yStride, (byte*)dst[1], uvStride, (byte*)dst[2], uvStride,
            bgra, w, h);
        if (Debug && _frameCount < 5)
            Console.WriteLine($"[dec] avc frame {_frameCount} {w}x{h} y={yStride} uv={uvStride}");
        _frameCount++;
        return true;
    }

    /// <summary>取一张已经解好的画面并转换；没有就返回 false。</summary>
    private unsafe bool TakePicture(ref byte[] bgra)
    {
        var img = de265_get_next_picture(_hevc);
        if (img == IntPtr.Zero) return false;

        try
        {
            var w = de265_get_image_width(img, 0);
            var h = de265_get_image_height(img, 0);
            if (w <= 0 || h <= 0) return false;
            if (de265_get_chroma_format(img) != 1 || de265_get_bits_per_pixel(img, 0) != 8) return false;

            var yPlane = de265_get_image_plane(img, 0, out var yStride);
            var uPlane = de265_get_image_plane(img, 1, out var uStride);
            var vPlane = de265_get_image_plane(img, 2, out var vStride);
            if (yPlane == IntPtr.Zero || uPlane == IntPtr.Zero || vPlane == IntPtr.Zero) return false;

            // 首帧尺寸可能比参数集里的大：不扩缓冲就会写越界（AccessViolation）
            var need = w * h * 4;
            if (bgra.Length < need) bgra = new byte[need];

            ConvertYuv420((byte*)yPlane, yStride, (byte*)uPlane, uStride, (byte*)vPlane, vStride, bgra, w, h);

            // 解码空出来的底部几行是亮绿色，整帧丢会卡住整路；只把绿边裁掉。
            // 裁掉的行数按这一路见过的最大值固定下来，避免每帧高度跳 2 行、画面跟着抖。
            if (w != _fullWidth || h != _fullHeight)
            {
                _fullWidth = w;
                _fullHeight = h;
                _cropRows = 0;
            }
            var crop = BottomGreenRows(bgra, w, h);
            if (crop > _cropRows && crop <= Math.Max(4, h / 16)) _cropRows = crop;
            if (_cropRows > 0) h -= _cropRows;

            if (w != _width || h != _height) { _width = w; _height = h; }

            if (Debug && _frameCount < 5)
                Console.WriteLine($"[dec] frame {_frameCount} {w}x{h} y={yStride} u={uStride} v={vStride}");
            _frameCount++;
            return true;
        }
        finally
        {
            de265_release_next_picture(_hevc);
        }
    }

    /// <summary>
    /// 从画面底部往上找连续的绿色空行，返回要裁掉的行数。
    /// 绿边不一定正好贴着最底：它下面可能还有几行黑边，所以先往上找最近的一条绿行，再向上数连续段。
    /// </summary>
    private static int BottomGreenRows(byte[] bgra, int w, int h)
    {
        var samples = Math.Max(1, w / 4);
        var threshold = Math.Max(2, samples / 100); // 一行里 1% 的采样点是绿的就认为这行是绿边
        var maxScan = Math.Min(96, h / 4);

        int GreenCount(int y)
        {
            var offset = y * w * 4;
            var green = 0;
            for (var x = 0; x < w; x += 4)
            {
                var i = offset + x * 4;
                if (bgra[i] < 32 && bgra[i + 1] > 80 && bgra[i + 2] < 32) green++;
            }
            return green;
        }

        var lastGreen = -1;
        for (var y = h - 1; y >= h - maxScan; y--)
        {
            if (GreenCount(y) < threshold) continue;
            lastGreen = y;
            break;
        }
        if (lastGreen < 0) return 0;

        var top = lastGreen;
        var gap = 0;
        for (var y = lastGreen; y >= h - maxScan; y--)
        {
            if (GreenCount(y) >= threshold)
            {
                top = y;
                gap = 0;
            }
            else if (++gap > 2)
            {
                break;
            }
        }

        return h - top;
    }

    /// <summary>BT.709 limited range 的 4:2:0 8bit → BGRA，按行并行。</summary>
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
                for (var x = 0; x < w; x++)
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

    public void Dispose()
    {
        try { _source?.Dispose(); } catch { }
        try { _vt?.Dispose(); } catch { }
        try { if (_hevc != IntPtr.Zero) de265_free_decoder(_hevc); } catch { }
        try { if (_avc != IntPtr.Zero) WelsDestroyDecoder(_avc); } catch { }
        _source = null;
        _vt = null;
        _hevc = IntPtr.Zero;
        _avc = IntPtr.Zero;
        _avcDecode = null;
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
