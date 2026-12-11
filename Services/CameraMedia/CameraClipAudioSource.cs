// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.Wave;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 云端片段的声音：云分片的 fMP4 里除视频轨外还有一条 AAC 音轨（track 2），
/// 画面由 <see cref="CameraVideoDecoder"/> 自己解，声音这里交给系统的 AAC 解码器：
/// Windows 走 Media Foundation（NAudio 包一层），macOS 走 AudioToolbox 的 ExtAudioFile。
/// 两边统一输出 16k / 16bit / 单声道 PCM，和实时画面的声音完全同一种格式。
/// </summary>
public sealed class CameraClipAudioSource : IDisposable
{
    private readonly string _path;
    private readonly MediaFoundationReader? _mf;
    private readonly MediaFoundationResampler? _resampler;
    private readonly ExtAudioFileReader? _mac;
    private bool _disposed;

    private CameraClipAudioSource(string path, MediaFoundationReader? mf, MediaFoundationResampler? resampler,
        ExtAudioFileReader? mac)
    {
        _path = path;
        _mf = mf;
        _resampler = resampler;
        _mac = mac;
    }

    /// <summary>
    /// 从 <paramref name="startSegment"/> 段起打开音轨，并跳到段内 <paramref name="skipSeconds"/> 秒。
    /// 音轨缺失 / 系统解不了时返回 null，画面照常播。
    /// </summary>
    public static CameraClipAudioSource? Open(CloudClip clip, int startSegment, double skipSeconds,
        out string error)
    {
        error = "";
        var path = Path.Combine(Path.GetTempPath(), "mihome-clip-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            File.WriteAllBytes(path, clip.BuildFile(startSegment));

            if (OperatingSystem.IsMacOS())
            {
                var mac = ExtAudioFileReader.Open(path, out error);
                if (mac == null)
                {
                    TryDelete(path);
                    return null;
                }
                var macSource = new CameraClipAudioSource(path, null, null, mac);
                macSource.SkipSeconds(skipSeconds);
                return macSource;
            }

            if (!OperatingSystem.IsWindows())
            {
                error = "当前系统没有内置的 AAC 解码";
                TryDelete(path);
                return null;
            }

            var reader = new MediaFoundationReader(path);
            var resampler = new MediaFoundationResampler(reader,
                new WaveFormat(CameraAudioSource.SampleRate, 16, 1));
            var source = new CameraClipAudioSource(path, reader, resampler, null);
            source.SkipSeconds(skipSeconds);
            return source;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            TryDelete(path);
            return null;
        }
    }

    /// <summary>
    /// 跳过开头若干秒。系统解码器读分段 MP4 时按时间定位并不可靠（实测会整段从头读），
    /// 干脆解码后把这段 PCM 丢掉：AAC 解码比实时快得多，跳几十秒也就零点几秒。
    /// </summary>
    private void SkipSeconds(double seconds)
    {
        if (seconds <= 0.01) return;
        var remaining = (long)(seconds * CameraAudioSource.SampleRate) * 2;
        var buffer = new byte[8000];
        while (remaining > 0)
        {
            var read = Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) return;
            remaining -= read;
        }
    }

    /// <summary>读一段 16k / 16bit / 单声道 PCM；返回 0 表示这一条音轨放完了。</summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed || count <= 0) return 0;
        if (_mac != null) return _mac.Read(buffer, offset, count);
        return _resampler?.Read(buffer, offset, count) ?? 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _resampler?.Dispose(); } catch { /* 收尾释放：失败也没有资源能再补救 */ }
        try { _mf?.Dispose(); } catch { /* 收尾释放：失败也没有资源能再补救 */ }
        try { _mac?.Dispose(); } catch { /* 收尾释放：失败也没有资源能再补救 */ }
        TryDelete(_path);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 临时音频还被别的进程占着就留给系统清理 */ }
    }
}

/// <summary>
/// macOS 上的 AAC 解码：AudioToolbox 的 ExtAudioFile 直接读 MP4 里的音轨，
/// 并通过客户端格式把输出转成 16k / 16bit / 单声道 PCM（系统自带，不用装任何东西）。
/// </summary>
internal sealed class ExtAudioFileReader : IDisposable
{
    private const string AudioToolbox =
        "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string CoreFoundation =
        "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const uint FormatLinearPcm = 0x6C70636D;   // 'lpcm'
    private const uint LinearPcmSignedInteger = 1 << 2;
    private const uint LinearPcmPacked = 1 << 3;
    private const uint PropFileDataFormat = 1;         // kExtAudioFileProperty_FileDataFormat
    private const uint PropClientDataFormat = 2;       // kExtAudioFileProperty_ClientDataFormat

    /// <summary>一次最多读这么多字节（约 0.25 秒）：调用方的缓冲也按这个量给。</summary>
    private const int MaxBytes = CameraAudioSource.SampleRate * 2 / 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBufferListOne
    {
        public uint NumberBuffers;
        public AudioBuffer Buffer;
    }

    [DllImport(AudioToolbox)]
    private static extern int ExtAudioFileOpenURL(IntPtr url, out IntPtr file);

    [DllImport(AudioToolbox)]
    private static extern int ExtAudioFileGetProperty(IntPtr file, uint propertyId, ref uint size,
        ref AudioStreamBasicDescription value);

    [DllImport(AudioToolbox)]
    private static extern int ExtAudioFileSetProperty(IntPtr file, uint propertyId, uint size,
        ref AudioStreamBasicDescription value);

    [DllImport(AudioToolbox)]
    private static extern int ExtAudioFileRead(IntPtr file, ref uint frames, IntPtr bufferList);

    [DllImport(AudioToolbox)]
    private static extern int ExtAudioFileDispose(IntPtr file);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] path,
        nint length, [MarshalAs(UnmanagedType.I1)] bool isDirectory);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr obj);

    private IntPtr _file;
    private IntPtr _bufferList;
    private IntPtr _data;
    private bool _disposed;

    public static ExtAudioFileReader? Open(string path, out string error)
    {
        error = "";
        IntPtr url = IntPtr.Zero;
        IntPtr file = IntPtr.Zero;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(path);
            url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, bytes, bytes.Length, false);
            if (url == IntPtr.Zero)
            {
                error = "音频文件路径转换失败";
                return null;
            }

            var status = ExtAudioFileOpenURL(url, out file);
            if (status != 0 || file == IntPtr.Zero)
            {
                error = $"系统打不开这条音轨（{status}）";
                return null;
            }

            var fileFormat = new AudioStreamBasicDescription();
            var size = (uint)Marshal.SizeOf<AudioStreamBasicDescription>();
            status = ExtAudioFileGetProperty(file, PropFileDataFormat, ref size, ref fileFormat);
            if (status != 0)
            {
                error = $"读不到音轨格式（{status}）";
                return null;
            }

            var client = new AudioStreamBasicDescription
            {
                SampleRate = CameraAudioSource.SampleRate,
                FormatId = FormatLinearPcm,
                FormatFlags = LinearPcmSignedInteger | LinearPcmPacked,
                BytesPerPacket = 2,
                FramesPerPacket = 1,
                BytesPerFrame = 2,
                ChannelsPerFrame = 1,
                BitsPerChannel = 16,
            };
            status = ExtAudioFileSetProperty(file, PropClientDataFormat,
                (uint)Marshal.SizeOf<AudioStreamBasicDescription>(), ref client);
            if (status != 0)
            {
                error = $"系统接不了这条音轨的输出格式（{status}）";
                return null;
            }

            var reader = new ExtAudioFileReader
            {
                _file = file,
                _bufferList = Marshal.AllocHGlobal(Marshal.SizeOf<AudioBufferListOne>()),
                _data = Marshal.AllocHGlobal(MaxBytes),
            };
            file = IntPtr.Zero;
            return reader;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return null;
        }
        finally
        {
            if (file != IntPtr.Zero) ExtAudioFileDispose(file);
            if (url != IntPtr.Zero) CFRelease(url);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed || _file == IntPtr.Zero) return 0;
        var capacity = Math.Min(count, MaxBytes);
        capacity -= capacity % 2;
        if (capacity <= 0) return 0;

        var list = new AudioBufferListOne
        {
            NumberBuffers = 1,
            Buffer = new AudioBuffer
            {
                NumberChannels = 1,
                DataByteSize = (uint)capacity,
                Data = _data,
            },
        };
        Marshal.StructureToPtr(list, _bufferList, false);

        var frames = (uint)(capacity / 2);
        var status = ExtAudioFileRead(_file, ref frames, _bufferList);
        if (status != 0 || frames == 0) return 0;

        var read = Marshal.PtrToStructure<AudioBufferListOne>(_bufferList);
        var bytes = (int)Math.Min(read.Buffer.DataByteSize, (uint)capacity);
        if (bytes <= 0) return 0;
        Marshal.Copy(_data, buffer, offset, bytes);
        return bytes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_file != IntPtr.Zero) ExtAudioFileDispose(_file); } catch { /* 原生句柄已失效时释放会抛，忽略 */ }
        _file = IntPtr.Zero;
        try { if (_bufferList != IntPtr.Zero) Marshal.FreeHGlobal(_bufferList); } catch { /* 原生内存重复释放时抛，忽略 */ }
        _bufferList = IntPtr.Zero;
        try { if (_data != IntPtr.Zero) Marshal.FreeHGlobal(_data); } catch { /* 原生内存重复释放时抛，忽略 */ }
        _data = IntPtr.Zero;
    }
}
