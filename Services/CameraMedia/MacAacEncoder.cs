// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// macOS 自带的 AAC 编码器（AudioToolbox 的 AudioConverter），免 ffmpeg：
/// 16k 单声道 PCM 进去，裸 AAC 帧出来，直接装进录好的 MP4。
/// 只在音频线程上用，编码器实例不做跨线程共享。
/// </summary>
internal sealed class MacAacEncoder : ICameraAudioEncoder
{
    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    private const uint FormatLinearPcm = 0x6C70636D;    // 'lpcm'
    private const uint FormatMpeg4Aac = 0x61616320;     // 'aac '
    private const uint LinearPcmSignedIntegerPacked = 0x0000000C;
    private const uint CompressionMagicCookie = 0x61636B6B; // 'ackk'
    private const uint EncodeBitRate = 0x62726174;      // 'brat'

    /// <summary>AAC 每包固定 1024 个采样。</summary>
    private const int AacFrameSamples = 1024;

    /// <summary>一次最多取多少包出来；AAC 一包只有几百字节，64 包足够。</summary>
    private const int MaxOutputPackets = 64;

    private readonly IntPtr _converter;
    private readonly int _rate;
    private int _bitrate;
    private readonly InputDataProc _inputProc;
    private byte[]? _pcm;
    private IntPtr _pcmPointer;
    private int _offset;
    private long _nextDts;
    private bool _disposed;

    private MacAacEncoder(IntPtr converter, int rate, int bitrate)
    {
        _converter = converter;
        _rate = rate;
        _bitrate = bitrate;
        // 委托要一直挂着：AudioConverter 在编码期间会反复回调这个函数
        _inputProc = FeedInput;
    }

    public int SampleRate => _rate;
    public int ChannelCount => 1;
    public int Bitrate => _bitrate;
    public byte[] AudioSpecificConfig { get; private set; } = Array.Empty<byte>();

    public string LastError { get; private set; } = "";

    /// <summary>找系统 AAC 编码器并配置好 16k 单声道；失败返回 null，调用方回退 WAV。</summary>
    public static MacAacEncoder? TryCreate(int sampleRate, out string error)
    {
        error = "";
        var rate = sampleRate > 0 ? sampleRate : CameraAudioSource.SampleRate;
        var bitrate = Math.Clamp(rate * 2, 16000, 64000);

        try
        {
            var input = new AudioStreamBasicDescription
            {
                SampleRate = rate,
                FormatID = FormatLinearPcm,
                FormatFlags = LinearPcmSignedIntegerPacked,
                BytesPerPacket = 2,
                FramesPerPacket = 1,
                BytesPerFrame = 2,
                ChannelsPerFrame = 1,
                BitsPerChannel = 16,
            };
            var output = new AudioStreamBasicDescription
            {
                SampleRate = rate,
                FormatID = FormatMpeg4Aac,
                FormatFlags = 0,
                BytesPerPacket = 0,
                FramesPerPacket = AacFrameSamples,
                BytesPerFrame = 0,
                ChannelsPerFrame = 1,
                BitsPerChannel = 0,
            };

            var status = AudioConverterNew(ref input, ref output, out var converter);
            if (status != 0 || converter == IntPtr.Zero)
            {
                error = $"系统 AAC 编码器没能启动（{status}）";
                return null;
            }

            var encoder = new MacAacEncoder(converter, rate, bitrate);
            var bitrateValue = (uint)bitrate;
            // 设不上就用系统默认码率，不影响能不能录
            if (AudioConverterSetProperty(converter, EncodeBitRate, 4, ref bitrateValue) != 0)
                encoder._bitrate = 24000;

            encoder.AudioSpecificConfig = encoder.ReadAudioSpecificConfig();
            return encoder;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return null;
        }
    }

    /// <summary>解码参数在 magic cookie 里；读不到就按 16k 单声道 AAC-LC 的标准值兜底。</summary>
    private byte[] ReadAudioSpecificConfig()
    {
        try
        {
            if (AudioConverterGetPropertyInfo(_converter, CompressionMagicCookie, out var size, out _) != 0 ||
                size == 0 || size > 256)
                return new byte[] { 0x14, 0x08 };

            var buffer = new byte[size];
            if (AudioConverterGetProperty(_converter, CompressionMagicCookie, ref size, buffer) != 0 || size == 0)
                return new byte[] { 0x14, 0x08 };

            if (size < buffer.Length) Array.Resize(ref buffer, (int)size);
            return buffer;
        }
        catch
        {
            return new byte[] { 0x14, 0x08 };
        }
    }

    public void Encode(byte[] pcm, List<CameraAudioFrame> output)
    {
        var count = pcm.Length & ~1;
        if (count < 2 || _disposed) return;

        var handle = GCHandle.Alloc(pcm, GCHandleType.Pinned);
        try
        {
            _pcm = pcm;
            _pcmPointer = handle.AddrOfPinnedObject();
            _offset = 0;
            PullFrames(output);
        }
        catch
        {
            // 单包编码失败就丢掉这一包，画面继续录
        }
        finally
        {
            _pcm = null;
            _pcmPointer = IntPtr.Zero;
            handle.Free();
        }
    }

    public void Drain(List<CameraAudioFrame> output)
    {
        if (_disposed) return;
        try
        {
            // 输入已经耗尽：再取一次，把编码器内部压着的最后一帧拿出来
            _pcm = null;
            _pcmPointer = IntPtr.Zero;
            PullFrames(output);
        }
        catch
        {
            // 取不出剩余帧就算了，已经写进去的照样能播
        }
    }

    /// <summary>AudioConverter 主动来要数据：把当前这段 PCM 的指针交出去，耗尽后回 0 包。</summary>
    private int FeedInput(IntPtr converter, ref uint ioNumberDataPackets, ref AudioBufferList ioData,
        IntPtr outDataPacketDescription, IntPtr userData)
    {
        var pcm = _pcm;
        if (pcm == null)
        {
            ioNumberDataPackets = 0;
            return 0;
        }

        var availablePackets = (uint)Math.Max(0, (pcm.Length - _offset) / 2);
        if (availablePackets == 0)
        {
            ioNumberDataPackets = 0;
            return 0;
        }

        var packets = Math.Min(ioNumberDataPackets, availablePackets);
        var bytes = (int)(packets * 2);

        ioData.mNumberBuffers = 1;
        ioData.mBuffers.mNumberChannels = 1;
        ioData.mBuffers.mDataByteSize = (uint)bytes;
        ioData.mBuffers.mData = _pcmPointer + _offset;

        _offset += bytes;
        ioNumberDataPackets = packets;
        return 0;
    }

    private void PullFrames(List<CameraAudioFrame> output)
    {
        while (true)
        {
            var buffer = new byte[32 * 1024];
            var descriptions = new AudioStreamPacketDescription[MaxOutputPackets];
            var bufferHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var descriptionHandle = GCHandle.Alloc(descriptions, GCHandleType.Pinned);
            // AudioConverter 返回的是「指向包描述数组的指针」，这里给它一块能写指针的槽位
            var descriptionSlot = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(descriptionSlot, descriptionHandle.AddrOfPinnedObject());
            try
            {
                var list = new AudioBufferList
                {
                    mNumberBuffers = 1,
                    mBuffers = new AudioBuffer
                    {
                        mNumberChannels = 1,
                        mDataByteSize = (uint)buffer.Length,
                        mData = bufferHandle.AddrOfPinnedObject(),
                    },
                };

                var packets = (uint)MaxOutputPackets;
                var status = AudioConverterFillComplexBuffer(_converter, _inputProc, IntPtr.Zero,
                    ref packets, ref list, descriptionSlot);
                if (status != 0 || packets == 0) return;

                var totalBytes = (int)list.mBuffers.mDataByteSize;
                var descriptionPointer = Marshal.ReadIntPtr(descriptionSlot);
                if (descriptionPointer == IntPtr.Zero)
                {
                    // 没给包描述时按固定帧长均分（极少见，尽量别走到这里）
                    var size = totalBytes / (int)packets;
                    for (var i = 0; i < packets && size > 0; i++)
                    {
                        var start = (int)(i * size);
                        if (start + size > totalBytes) break;
                        AppendFrame(buffer, start, size, AacFrameSamples, output);
                    }
                }
                else
                {
                    var entrySize = Marshal.SizeOf<AudioStreamPacketDescription>();
                    for (var i = 0; i < packets; i++)
                    {
                        var description = Marshal.PtrToStructure<AudioStreamPacketDescription>(
                            descriptionPointer + i * entrySize);
                        var start = (int)description.mStartOffset;
                        var size = (int)description.mDataByteSize;
                        if (start < 0 || size <= 0 || start + size > totalBytes) continue;
                        var samples = description.mVariableFramesInPacket > 0
                            ? (int)description.mVariableFramesInPacket
                            : AacFrameSamples;
                        AppendFrame(buffer, start, size, samples, output);
                    }
                }

                // 没取满说明编码器已经吐完了，等下一包 PCM
                if (packets < MaxOutputPackets) return;
            }
            finally
            {
                bufferHandle.Free();
                descriptionHandle.Free();
                Marshal.FreeHGlobal(descriptionSlot);
            }
        }
    }

    private void AppendFrame(byte[] buffer, int start, int size, int samples, List<CameraAudioFrame> output)
    {
        var data = new byte[size];
        Buffer.BlockCopy(buffer, start, data, 0, size);
        output.Add(new CameraAudioFrame(data, _nextDts, samples));
        _nextDts += samples;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { AudioConverterDispose(_converter); } catch { /* 转换器可能已失效：释放失败不影响退出 */ }
    }

    // ── AudioToolbox ────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatID;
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
        public uint mNumberChannels;
        public uint mDataByteSize;
        public IntPtr mData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBufferList
    {
        public uint mNumberBuffers;
        public AudioBuffer mBuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamPacketDescription
    {
        public long mStartOffset;
        public uint mVariableFramesInPacket;
        public uint mDataByteSize;
    }

    private delegate int InputDataProc(IntPtr converter, ref uint ioNumberDataPackets, ref AudioBufferList ioData,
        IntPtr outDataPacketDescription, IntPtr userData);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterNew(ref AudioStreamBasicDescription input,
        ref AudioStreamBasicDescription output, out IntPtr converter);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterDispose(IntPtr converter);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterSetProperty(IntPtr converter, uint propertyId, uint dataSize,
        ref uint data);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterGetPropertyInfo(IntPtr converter, uint propertyId, out uint dataSize,
        out uint writable);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterGetProperty(IntPtr converter, uint propertyId, ref uint dataSize,
        [Out] byte[] data);

    [DllImport(AudioToolbox)]
    private static extern int AudioConverterFillComplexBuffer(IntPtr converter, InputDataProc inputProc,
        IntPtr userData, ref uint ioDataPackets, ref AudioBufferList ioData, IntPtr outDataPacketDescription);
}
