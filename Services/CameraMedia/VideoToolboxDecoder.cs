// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// macOS 的内置解码：HEVC / H.264 都交给系统 VideoToolbox（macOS 10.13 起内置，
/// 有硬件解码器时走硬解，没有就自动落到系统软件解），输出 NV12 / BGRA 后在内存里转成 BGRA。
///
/// 和 Windows 那份的区别只在「谁来解」：拆 fMP4、喂采样、取帧的接口完全一致，
/// 所以上层画面控件、截图、录像都不用改。全程不依赖 ffmpeg、外置播放器或浏览器。
/// </summary>
internal sealed class VideoToolboxDecoder : IDisposable
{
    // 系统框架按绝对路径加载，用户机器上不用装任何东西
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";
    private const string VideoToolbox = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";

    private static readonly bool Debug = Environment.GetEnvironmentVariable("CAM_DEBUG") == "1";

    // ── CoreFoundation ───────────────────────────────────────
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr obj);

    // ── CoreMedia ────────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential)]
    internal struct CMTime
    {
        public long Value;
        public int Timescale;
        public uint Flags;
        public long Epoch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMSampleTimingInfo
    {
        public CMTime Duration;
        public CMTime PresentationTimeStamp;
        public CMTime DecodeTimeStamp;
    }

    [DllImport(CoreMedia)]
    private static extern int CMVideoFormatDescriptionCreateFromH264ParameterSets(
        IntPtr allocator, int parameterSetCount, IntPtr parameterSetPointers, IntPtr parameterSetSizes,
        int nalUnitHeaderLength, out IntPtr formatDescriptionOut);

    [DllImport(CoreMedia)]
    private static extern int CMVideoFormatDescriptionCreateFromHEVCParameterSets(
        IntPtr allocator, int parameterSetCount, IntPtr parameterSetPointers, IntPtr parameterSetSizes,
        int nalUnitHeaderLength, IntPtr extensions, out IntPtr formatDescriptionOut);

    [DllImport(CoreMedia)]
    private static extern int CMBlockBufferCreateWithMemoryBlock(IntPtr allocator, IntPtr memoryBlock,
        nint blockLength, IntPtr blockAllocator, IntPtr customBlockSource, nint offsetToData, nint dataLength,
        uint flags, out IntPtr blockBufferOut);

    [DllImport(CoreMedia)]
    private static extern int CMSampleBufferCreateReady(IntPtr allocator, IntPtr dataBuffer,
        IntPtr formatDescription, nint sampleCount, nint sampleTimingEntryCount,
        ref CMSampleTimingInfo sampleTimingArray, nint sampleSizeEntryCount, ref nint sampleSizeArray,
        out IntPtr sampleBufferOut);

    // ── VideoToolbox ─────────────────────────────────────────
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FrameOutputCallback(IntPtr refCon, IntPtr sourceFrameRefCon, int status,
        uint infoFlags, IntPtr imageBuffer, CMTime pts, CMTime duration);

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputCallbackRecord
    {
        public IntPtr Callback;
        public IntPtr RefCon;
    }

    [DllImport(VideoToolbox)]
    private static extern int VTDecompressionSessionCreate(IntPtr allocator, IntPtr formatDescription,
        IntPtr decoderSpecification, IntPtr imageBufferAttributes, ref OutputCallbackRecord outputCallback,
        out IntPtr sessionOut);

    [DllImport(VideoToolbox)]
    private static extern int VTDecompressionSessionDecodeFrame(IntPtr session, IntPtr sampleBuffer,
        uint decodeFlags, IntPtr sourceFrameRefCon, IntPtr infoFlagsOut);

    [DllImport(VideoToolbox)]
    private static extern int VTDecompressionSessionWaitForAsynchronousFrames(IntPtr session);

    [DllImport(VideoToolbox)]
    private static extern void VTDecompressionSessionInvalidate(IntPtr session);

    // ── CoreVideo：取像素 ────────────────────────────────────
    [DllImport(CoreVideo)] private static extern int CVPixelBufferLockBaseAddress(IntPtr buffer, ulong flags);
    [DllImport(CoreVideo)] private static extern int CVPixelBufferUnlockBaseAddress(IntPtr buffer, ulong flags);
    [DllImport(CoreVideo)] private static extern IntPtr CVPixelBufferGetBaseAddress(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern nint CVPixelBufferGetBytesPerRow(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern nint CVPixelBufferGetWidth(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern nint CVPixelBufferGetHeight(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern uint CVPixelBufferGetPixelFormatType(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern nint CVPixelBufferGetPlaneCount(IntPtr buffer);
    [DllImport(CoreVideo)] private static extern IntPtr CVPixelBufferGetBaseAddressOfPlane(IntPtr buffer, nint plane);
    [DllImport(CoreVideo)] private static extern nint CVPixelBufferGetBytesPerRowOfPlane(IntPtr buffer, nint plane);

    private const uint PixelFormat420v = 0x34323076; // '420v' 双平面 limited range（VideoToolbox 默认）
    private const uint PixelFormat420f = 0x34323066; // '420f' 双平面 full range
    private const uint PixelFormatBgra = 0x42475241; // 'BGRA'

    private const uint TimeFlagsValid = 1;

    // ── 状态 ─────────────────────────────────────────────────
    private readonly Fmp4LiveSource.VideoCodec _codec;
    private readonly int _nalLength;
    private readonly List<IntPtr> _parameterSets = new();
    private readonly List<int> _parameterSetSizes = new();
    private readonly FrameOutputCallback _output;
    private IntPtr _format;
    private IntPtr _session;
    private IntPtr _sampleBytes;
    private int _sampleBytesCapacity;
    private byte[] _avcc = new byte[1 << 16];

    /// <summary>kCFAllocatorNull：采样数据那块内存是我们自己管的，系统只读不释放。</summary>
    private static readonly IntPtr NullAllocator = ResolveNullAllocator();

    private static IntPtr ResolveNullAllocator()
    {
        try
        {
            var handle = NativeLibrary.Load(CoreFoundation);
            var symbol = NativeLibrary.GetExport(handle, "kCFAllocatorNull");
            return Marshal.ReadIntPtr(symbol);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private readonly object _frameLock = new();
    /// <summary>最近解出来、还没被取走的那一帧。</summary>
    private byte[]? _pending;
    /// <summary>_pending 里是不是真的有一帧新画面（缓冲存在 ≠ 有新帧，这个标志才是唯一判据）。</summary>
    private bool _pendingReady;
    /// <summary>调用方换下来的旧缓冲，留给下一次回调直接写，别每帧新建。</summary>
    private byte[]? _spare;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _lastStatus;
    private int _frames;
    private int _width;
    private int _height;

    /// <summary>系统回调次数（理论上喂一包出一帧，和喂进去的包数一一对应）。</summary>
    private int _callbacks;
    /// <summary>喂进去的采样包数。</summary>
    private int _packets;

    public VideoToolboxDecoder(Fmp4LiveSource.VideoCodec codec, byte[] annexBParameterSets, int nalLength,
        int width, int height)
    {
        _codec = codec;
        _nalLength = nalLength is >= 1 and <= 4 ? nalLength : 4;
        _width = width;
        _height = height;

        // 回调是系统在解码线程上同步打回来的，委托必须一直活着，否则 GC 一收就成野指针
        _output = OnFrame;

        foreach (var nal in SplitAnnexB(annexBParameterSets))
        {
            var copy = Marshal.AllocHGlobal(nal.Length);
            Marshal.Copy(nal, 0, copy, nal.Length);
            _parameterSets.Add(copy);
            _parameterSetSizes.Add(nal.Length);
        }
    }

    public int Width => _width;
    public int Height => _height;

    public bool Open(out string error)
    {
        error = "";
        if (_parameterSets.Count == 0)
        {
            error = "画面流里没有参数集（VPS/SPS/PPS），无法建立解码器";
            return false;
        }

        if (NullAllocator == IntPtr.Zero)
        {
            // 拿不到这个分配器，系统会把我们复用的采样内存当成自己的去释放，后面必崩
            error = "系统 CoreFoundation 接口不可用";
            return false;
        }

        try
        {
            if (!BuildFormatDescription(out error)) return false;
            if (!BuildSession(out error)) return false;

            if (Debug)
                Console.WriteLine($"[vt] 就绪 {(_codec == Fmp4LiveSource.VideoCodec.Hevc ? "HEVC" : "H.264")} {_width}x{_height}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Dispose();
            return false;
        }
    }

    private bool BuildFormatDescription(out string error)
    {
        error = "";
        var count = _parameterSets.Count;

        // 系统接口要「参数集指针数组 + 每个的长度」，两块放非托管内存，调用完即放
        var pointers = Marshal.AllocHGlobal(IntPtr.Size * count);
        var sizes = Marshal.AllocHGlobal(IntPtr.Size * count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                Marshal.WriteIntPtr(pointers, i * IntPtr.Size, _parameterSets[i]);
                Marshal.WriteIntPtr(sizes, i * IntPtr.Size, (IntPtr)_parameterSetSizes[i]);
            }

            var ret = _codec == Fmp4LiveSource.VideoCodec.Hevc
                ? CMVideoFormatDescriptionCreateFromHEVCParameterSets(IntPtr.Zero, count, pointers, sizes,
                    _nalLength, IntPtr.Zero, out _format)
                : CMVideoFormatDescriptionCreateFromH264ParameterSets(IntPtr.Zero, count, pointers, sizes,
                    _nalLength, out _format);

            if (ret != 0 || _format == IntPtr.Zero)
            {
                _format = IntPtr.Zero;
                error = $"建立画面描述失败（{ret}）：这台摄像机的参数集系统解不了";
                return false;
            }

            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(pointers);
            Marshal.FreeHGlobal(sizes);
        }
    }

    private bool BuildSession(out string error)
    {
        error = "";
        var record = new OutputCallbackRecord
        {
            Callback = Marshal.GetFunctionPointerForDelegate(_output),
            RefCon = IntPtr.Zero,
        };

        // 目标像素格式留给系统自己定（默认双平面 420v）：省掉整张 CFDictionary，
        // 拿到 NV12 后在托管侧转 BGRA，和 Windows 那条路的转换参数一致。
        var ret = VTDecompressionSessionCreate(IntPtr.Zero, _format, IntPtr.Zero, IntPtr.Zero,
            ref record, out _session);
        if (ret != 0 || _session == IntPtr.Zero)
        {
            _session = IntPtr.Zero;
            error = $"创建解码会话失败（{ret}）：系统没有可用的解码器";
            return false;
        }

        return true;
    }

    /// <summary>喂一帧（Annex B）。系统同步解完就把画面写进待取缓冲。</summary>
    public void Feed(byte[] annexB, long dts, long duration, int timescale)
    {
        if (_session == IntPtr.Zero) return;

        _packets++;
        var length = BuildLengthPrefixed(annexB);
        if (length < _nalLength + 1) return;

        if (!EnsureSampleCapacity(length)) return;
        Marshal.Copy(_avcc, 0, _sampleBytes, length);

        // 采样数据就是我们这块非托管内存：交给系统只读引用，不复制、不由系统释放
        var ret = CMBlockBufferCreateWithMemoryBlock(IntPtr.Zero, _sampleBytes, _sampleBytesCapacity,
            NullAllocator, IntPtr.Zero, 0, length, 0, out var block);
        if (ret != 0 || block == IntPtr.Zero)
        {
            if (Debug) Console.WriteLine($"[vt] 采样缓冲创建失败 {ret}");
            return;
        }

        var scale = timescale > 0 ? timescale : 90000;
        var timing = new CMSampleTimingInfo
        {
            Duration = new CMTime { Value = duration > 0 ? duration : 1, Timescale = scale, Flags = TimeFlagsValid },
            PresentationTimeStamp = new CMTime { Value = dts, Timescale = scale, Flags = TimeFlagsValid },
            // 解码时间戳留空（Flags = 0 即 invalid），交给系统自己排
            DecodeTimeStamp = new CMTime { Timescale = scale, Flags = 0 },
        };

        var sampleSize = (nint)length;
        ret = CMSampleBufferCreateReady(IntPtr.Zero, block, _format, 1, 1, ref timing, 1,
            ref sampleSize, out var sample);
        // 采样缓冲已经持有 block buffer，这里可以立刻放掉自己那份引用
        CFRelease(block);
        if (ret != 0 || sample == IntPtr.Zero)
        {
            if (Debug) Console.WriteLine($"[vt] 采样缓冲创建失败 {ret}");
            return;
        }

        try
        {
            ret = VTDecompressionSessionDecodeFrame(_session, sample, 0, IntPtr.Zero, IntPtr.Zero);
            if (ret != 0 && Debug) Console.WriteLine($"[vt] 解码返回 {ret}（{ret + 12000:X}）");
        }
        finally
        {
            CFRelease(sample);
        }
    }

    /// <summary>
    /// 拿最近一帧 BGRA；没有新帧返回 false。尺寸以真正解出来的画面为准。
    /// 和调用方交换缓冲，不额外拷一遍整帧。
    /// </summary>
    public bool TryTakeFrame(ref byte[] bgra)
    {
        lock (_frameLock)
        {
            if (!_pendingReady || _pending == null) return false;

            var frame = _pending;
            _pending = null;
            _pendingReady = false;

            // 调用方手里那块缓冲换下来回收，下一次回调直接往里写
            _spare = bgra.Length >= frame.Length ? bgra : null;
            bgra = frame;

            if (_pendingWidth != _width || _pendingHeight != _height)
            {
                _width = _pendingWidth;
                _height = _pendingHeight;
            }
            _frames++;
            return true;
        }
    }

    /// <summary>最后一次解码失败的系统错误码 / 已出帧数，给日志和自检用。</summary>
    public int LastStatus => _lastStatus;
    public int DecodedFrames => _frames;
    public int CallbackCount => _callbacks;
    public int PacketCount => _packets;

    // ── 回调：系统解好一帧就到这里 ───────────────────────────
    private void OnFrame(IntPtr refCon, IntPtr source, int status, uint infoFlags, IntPtr imageBuffer,
        CMTime pts, CMTime duration)
    {
        _callbacks++;

        if (status != 0)
        {
            _lastStatus = status;
            if (Debug) Console.WriteLine($"[vt] 出帧失败 status={status} flags={infoFlags}");
            return;
        }
        if (imageBuffer == IntPtr.Zero) return;

        var w = (int)CVPixelBufferGetWidth(imageBuffer);
        var h = (int)CVPixelBufferGetHeight(imageBuffer);
        if (w <= 0 || h <= 0) return;

        if (CVPixelBufferLockBaseAddress(imageBuffer, 1) != 0) return; // 1 = 只读
        try
        {
            var format = CVPixelBufferGetPixelFormatType(imageBuffer);
            var planes = (int)CVPixelBufferGetPlaneCount(imageBuffer);
            var need = w * h * 4;

            lock (_frameLock)
            {
                // 写进回收来的那块；没有就新开一块。写坏了不换上去，宁可丢这一帧。
                var dst = _spare;
                if (dst == null || dst.Length < need) dst = new byte[need];
                var spare = _spare;
                _spare = null;

                if (format == PixelFormatBgra)
                {
                    var basePtr = CVPixelBufferGetBaseAddress(imageBuffer);
                    if (basePtr == IntPtr.Zero) { _spare = spare; return; }
                    var stride = (int)CVPixelBufferGetBytesPerRow(imageBuffer);
                    if (!CopyBgra(basePtr, stride, dst, w, h)) { _spare = spare; return; }
                }
                else if ((format == PixelFormat420v || format == PixelFormat420f) && planes == 2)
                {
                    var yPtr = CVPixelBufferGetBaseAddressOfPlane(imageBuffer, 0);
                    var uvPtr = CVPixelBufferGetBaseAddressOfPlane(imageBuffer, 1);
                    if (yPtr == IntPtr.Zero || uvPtr == IntPtr.Zero) { _spare = spare; return; }
                    var yStride = (int)CVPixelBufferGetBytesPerRowOfPlane(imageBuffer, 0);
                    var uvStride = (int)CVPixelBufferGetBytesPerRowOfPlane(imageBuffer, 1);
                    ConvertNv12(yPtr, yStride, uvPtr, uvStride, dst, w, h, format == PixelFormat420f);
                }
                else
                {
                    if (Debug && _frames < 5)
                        Console.WriteLine($"[vt] 暂不支持的像素格式 0x{format:X8} planes={planes}");
                    _lastStatus = -1;
                    _spare = spare;
                    return;
                }

                // 整帧转完再挂上去：半张图绝对不能被取走
                _pending = dst;
                _pendingReady = true;
                _pendingWidth = w;
                _pendingHeight = h;
                if (Debug && _frames < 5)
                    Console.WriteLine($"[vt] frame {_frames} {w}x{h} fmt=0x{format:X8}");
            }
        }
        finally
        {
            CVPixelBufferUnlockBaseAddress(imageBuffer, 1);
        }
    }

    /// <summary>BGRA 输出：行跨度对得上就整块拷，对不上按行拷。</summary>
    private static unsafe bool CopyBgra(IntPtr src, int stride, byte[] dst, int w, int h)
    {
        var rowBytes = w * 4;
        if (stride < rowBytes) return false;

        fixed (byte* d = dst)
        {
            var s = (byte*)src;
            if (stride == rowBytes)
            {
                Buffer.MemoryCopy(s, d, (long)rowBytes * h, (long)rowBytes * h);
                return true;
            }

            for (var y = 0; y < h; y++)
                Buffer.MemoryCopy(s + (long)y * stride, d + (long)y * rowBytes, rowBytes, rowBytes);
        }
        return true;
    }

    /// <summary>NV12（Y 平面 + 交错的 CbCr）转 BGRA；BT.709 limited / full range 两套系数。</summary>
    private static unsafe void ConvertNv12(IntPtr yPlane, int yStride, IntPtr uvPlane, int uvStride,
        byte[] dst, int w, int h, bool fullRange)
    {
        var dstStride = w * 4;
        var yBase = (byte*)yPlane;
        var uvBase = (byte*)uvPlane;
        fixed (byte* d = dst)
        {
            var d0 = d;

            // 按横条分给线程：1080 行逐行 Parallel.For 每次都要调度一遍，开销比转换本身还大
            var bands = Math.Min(16, Math.Max(1, h / 32));
            var rowsPerBand = (h + bands - 1) / bands;
            Parallel.For(0, bands, band =>
            {
                var yStart = band * rowsPerBand;
                var yEnd = Math.Min(h, yStart + rowsPerBand);
                for (var y = yStart; y < yEnd; y++)
                {
                    var rowY = yBase + (long)y * yStride;
                    var rowUv = uvBase + (long)(y >> 1) * uvStride;
                    var rowD = d0 + (long)y * dstStride;
                    for (var x = 0; x < w; x++)
                    {
                        var yy = rowY[x];
                        var u = rowUv[(x >> 1) * 2] - 128;
                        var v = rowUv[(x >> 1) * 2 + 1] - 128;

                        int r, g, b;
                        if (fullRange)
                        {
                            r = (int)(yy + 1.5748 * v);
                            g = (int)(yy - 0.1873 * u - 0.4681 * v);
                            b = (int)(yy + 1.8556 * u);
                        }
                        else
                        {
                            var l = yy - 16;
                            r = (298 * l + 409 * v + 128) >> 8;
                            g = (298 * l - 100 * u - 208 * v + 128) >> 8;
                            b = (298 * l + 516 * u + 128) >> 8;
                        }

                        var o = x * 4;
                        rowD[o] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                        rowD[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                        rowD[o + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        rowD[o + 3] = 255;
                    }
                }
            });
        }
    }

    // ── Annex B → 长度前缀 ───────────────────────────────────
    /// <summary>把 Annex B 直接写成系统要的长度前缀形式，返回有效字节数（缓冲复用，不每帧新建）。</summary>
    private int BuildLengthPrefixed(byte[] annexB)
    {
        var p = 0;
        var outPos = 0;

        while (p + 3 <= annexB.Length)
        {
            if (!(annexB[p] == 0 && annexB[p + 1] == 0 && annexB[p + 2] == 1))
            {
                p++;
                continue;
            }

            var start = p + 3;
            if (start >= annexB.Length) break;

            var next = start;
            while (next + 3 <= annexB.Length)
            {
                if (annexB[next] == 0 && annexB[next + 1] == 0 && annexB[next + 2] == 1) break;
                next++;
            }

            var end = Math.Min(next, annexB.Length);
            // 起始码前面可能垫的 00 是上一段的 trailing_zero_8bits，不该算进这个 NAL
            while (end > start && annexB[end - 1] == 0) end--;

            var len = end - start;
            if (len <= 0)
            {
                p = next;
                continue;
            }

            if (outPos + _nalLength + len > _avcc.Length)
                Array.Resize(ref _avcc, Math.Max(_avcc.Length * 2, outPos + _nalLength + len));

            switch (_nalLength)
            {
                case 1:
                    _avcc[outPos] = (byte)len;
                    break;
                case 2:
                    _avcc[outPos] = (byte)(len >> 8);
                    _avcc[outPos + 1] = (byte)len;
                    break;
                case 3:
                    _avcc[outPos] = (byte)(len >> 16);
                    _avcc[outPos + 1] = (byte)(len >> 8);
                    _avcc[outPos + 2] = (byte)len;
                    break;
                default:
                    _avcc[outPos] = (byte)(len >> 24);
                    _avcc[outPos + 1] = (byte)(len >> 16);
                    _avcc[outPos + 2] = (byte)(len >> 8);
                    _avcc[outPos + 3] = (byte)len;
                    break;
            }

            Buffer.BlockCopy(annexB, start, _avcc, outPos + _nalLength, len);
            outPos += _nalLength + len;
            p = next;
        }

        return outPos;
    }

    private bool EnsureSampleCapacity(int bytes)
    {
        if (_sampleBytes != IntPtr.Zero && _sampleBytesCapacity >= bytes) return true;

        try { if (_sampleBytes != IntPtr.Zero) Marshal.FreeHGlobal(_sampleBytes); } catch { }
        _sampleBytes = IntPtr.Zero;
        _sampleBytesCapacity = 0;

        var capacity = Math.Max(bytes, 1 << 16);
        _sampleBytes = Marshal.AllocHGlobal(capacity);
        if (_sampleBytes == IntPtr.Zero) return false;
        _sampleBytesCapacity = capacity;
        return true;
    }

    /// <summary>按起始码切出裸 NAL（参数集用，每路只有一次，不做复用优化）。</summary>
    private static List<byte[]> SplitAnnexB(byte[] data)
    {
        var nals = new List<byte[]>();
        var p = 0;
        while (p + 3 <= data.Length)
        {
            if (!(data[p] == 0 && data[p + 1] == 0 && data[p + 2] == 1))
            {
                p++;
                continue;
            }

            var start = p + 3;
            if (start >= data.Length) break;

            var next = start;
            while (next + 3 <= data.Length)
            {
                if (data[next] == 0 && data[next + 1] == 0 && data[next + 2] == 1) break;
                next++;
            }

            var end = Math.Min(next, data.Length);
            while (end > start && data[end - 1] == 0) end--;

            if (end > start)
            {
                var nal = new byte[end - start];
                Buffer.BlockCopy(data, start, nal, 0, nal.Length);
                nals.Add(nal);
            }
            p = next;
        }
        return nals;
    }

    public void Dispose()
    {
        try
        {
            if (_session != IntPtr.Zero)
            {
                VTDecompressionSessionWaitForAsynchronousFrames(_session);
                VTDecompressionSessionInvalidate(_session);
                CFRelease(_session);
            }
        }
        catch { }
        _session = IntPtr.Zero;

        lock (_frameLock)
        {
            _pending = null;
            _pendingReady = false;
            _spare = null;
        }

        try { if (_format != IntPtr.Zero) CFRelease(_format); } catch { }
        _format = IntPtr.Zero;


        try { if (_sampleBytes != IntPtr.Zero) Marshal.FreeHGlobal(_sampleBytes); } catch { }
        _sampleBytes = IntPtr.Zero;

        foreach (var set in _parameterSets)
        {
            try { Marshal.FreeHGlobal(set); } catch { }
        }
        _parameterSets.Clear();
        _parameterSetSizes.Clear();
    }
}
