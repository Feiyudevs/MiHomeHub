// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
#if MIHOME_WIN_MF
using System.Runtime.InteropServices;
using Vortice.MediaFoundation;
#endif

namespace MiHomeHub.Services.CameraMedia;

/// <summary>录像里的一帧声音：编码后的数据 + 起始位置与时长（都按采样率计）。</summary>
public readonly record struct CameraAudioFrame(byte[] Data, long Dts, int Duration);

/// <summary>
/// 录像的声音编码器：把 16k 单声道 PCM 编成能直接装进 MP4 的格式。
/// Windows 上交给系统自带的 AAC 编码器（Media Foundation），机器上不用装 ffmpeg；
/// 别的平台暂时没有实现，录像继续用 MP4 + 同名 WAV 两个文件。
/// </summary>
public interface ICameraAudioEncoder : IDisposable
{
    /// <summary>输出的采样率，也就是 MP4 音频轨的 timescale。</summary>
    int SampleRate { get; }

    /// <summary>声道数。</summary>
    int ChannelCount { get; }

    /// <summary>码率（bit/s），写进 esds 的码率字段。</summary>
    int Bitrate { get; }

    /// <summary>写进 mp4a/esds 的解码参数（AudioSpecificConfig）。</summary>
    byte[] AudioSpecificConfig { get; }

    /// <summary>喂一段 PCM（16bit 单声道小端），把编好的帧追加到 output。</summary>
    void Encode(byte[] pcm, List<CameraAudioFrame> output);

    /// <summary>收尾：把编码器内部还压着的帧取出来。</summary>
    void Drain(List<CameraAudioFrame> output);
}

public static class CameraAudioEncoderFactory
{
    /// <summary>按当前平台准备一个声音编码器；没有可用实现时返回 null（调用方继续用 WAV）。</summary>
    public static ICameraAudioEncoder? TryCreate(int sampleRate, out string error)
    {
        error = "";
        if (OperatingSystem.IsMacOS())
            return MacAacEncoder.TryCreate(sampleRate, out error);
#if MIHOME_WIN_MF
        return CameraAacEncoder.TryCreate(sampleRate, out error);
#else
        return null;
#endif
    }
}

#if MIHOME_WIN_MF

/// <summary>
/// Windows 自带的 AAC 编码器（Media Foundation 的音频编码 MFT），免 ffmpeg：
/// 16k 单声道 PCM 进去，裸 AAC 帧出来，直接塞进录好的 MP4。
/// 只在音频线程上用，编码器实例不做跨线程共享。
/// </summary>
internal sealed class CameraAacEncoder : ICameraAudioEncoder
{
    /// <summary>MF_E_TRANSFORM_NEED_MORE_INPUT：编码器还在攒数据，当前没有新帧。</summary>
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);

    private const uint MftEnumFlagSyncMft = 0x1;
    private const uint MftEnumFlagSortAndFilter = 0x40;

    private readonly object _lock = new();
    private IMFTransform? _mft;
    private readonly int _rate;
    private readonly int _bitrate;
    private int _outputBufferSize = 64 * 1024;
    private long _inSamples;
    private long _nextDts;
    private bool _draining;
    private bool _disposed;

    public CameraAacEncoder(IMFTransform mft, int sampleRate)
    {
        _mft = mft;
        _rate = sampleRate > 0 ? sampleRate : CameraAudioSource.SampleRate;
        // 16k 单声道，32kbps 对讲级别的声音足够，长了也不占地方
        _bitrate = Math.Clamp(_rate * 2, 16000, 64000);
    }

    public int SampleRate => _rate;
    public int ChannelCount => 1;
    public int Bitrate => _bitrate;
    public byte[] AudioSpecificConfig { get; private set; } = Array.Empty<byte>();

    /// <summary>找系统 AAC 编码器并配置好 16k 单声道；失败返回 null，调用方回退 WAV。</summary>
    public static CameraAacEncoder? TryCreate(int sampleRate, out string error)
    {
        error = "";
        CameraAacEncoder? encoder = null;
        try
        {
            EnsureComInitialized();

            var activates = MediaFactory.MFTEnumEx(
                TransformCategoryGuids.AudioEncoder,
                MftEnumFlagSyncMft | MftEnumFlagSortAndFilter,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Pcm },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Aac });

            try
            {
                IMFActivate? activate = null;
                foreach (var candidate in activates)
                {
                    activate = candidate;
                    break;
                }
                if (activate == null)
                {
                    error = "系统里没有找到 AAC 编码器";
                    return null;
                }

                var mft = activate.ActivateObject<IMFTransform>();
                if (mft == null)
                {
                    error = "AAC 编码器没能启动";
                    return null;
                }

                encoder = new CameraAacEncoder(mft, sampleRate);
                if (!encoder.Configure(out error))
                {
                    encoder.Dispose();
                    return null;
                }
                return encoder;
            }
            finally
            {
                activates.Dispose();
            }
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            encoder?.Dispose();
            return null;
        }
    }

    private bool Configure(out string error)
    {
        error = "";
        try
        {
            var outputType = MediaFactory.MFCreateMediaType();
            outputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            outputType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
            outputType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)_rate);
            outputType.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)ChannelCount);
            outputType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            outputType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(_bitrate / 8));
            // 0 = 裸 AAC：MP4 的 mp4a 要的是这个，不要 ADTS 头
            outputType.Set(MediaTypeAttributeKeys.AacPayloadType, 0u);
            // 0x29 = AAC-LC
            outputType.Set(MediaTypeAttributeKeys.AacAudioProfileLevelIndication, 0x29u);

            try
            {
                _mft!.SetOutputType(0, outputType, 0);
            }
            catch
            {
                // 少数机器的编码器不接受构造出来的类型，退回到它自己列出的可选项
                if (!TrySetFirstSupportedOutputType())
                {
                    error = "AAC 编码器不接受 16k 单声道输出";
                    return false;
                }
            }

            var inputType = MediaFactory.MFCreateMediaType();
            inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            inputType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Pcm);
            inputType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)_rate);
            inputType.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)ChannelCount);
            inputType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            inputType.Set(MediaTypeAttributeKeys.AudioBlockAlignment, 2u);
            inputType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(_rate * 2));
            inputType.Set(MediaTypeAttributeKeys.AllSamplesIndependent, 1u);
            inputType.Set(MediaTypeAttributeKeys.FixedSizeSamples, 1u);
            _mft!.SetInputType(0, inputType, 0);

            AudioSpecificConfig = ReadAudioSpecificConfig();
            _outputBufferSize = Math.Max(_mft.GetOutputStreamInfo(0).Size, 16 * 1024);

            _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    private bool TrySetFirstSupportedOutputType()
    {
        for (var i = 0; ; i++)
        {
            IMFMediaType? type = null;
            try { type = _mft!.GetOutputAvailableType(0, i); }
            catch { return false; }
            if (type == null) return false;

            try
            {
                var rate = type.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond);
                var channels = type.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels);
                if (rate != _rate || channels != ChannelCount) continue;
                _mft!.SetOutputType(0, type, 0);
                return true;
            }
            catch
            {
                // 这一项不合适，接着看下一项
            }
            finally
            {
                type.Dispose();
            }
        }
    }

    /// <summary>编码器会把 AudioSpecificConfig 放在输出类型的 UserData 里（前面 12 字节是 WAVEFORMATEX 扩展头）。</summary>
    private byte[] ReadAudioSpecificConfig()
    {
        try
        {
            var current = _mft!.GetOutputCurrentType(0);
            if (current != null)
            {
                var blob = current.GetBlob(MediaTypeAttributeKeys.UserData);
                if (blob is { Length: >= 14 }) return blob[^2..];
            }
        }
        catch
        {
            // 读不到就按 16k 单声道 AAC-LC 的标准值兜底
        }
        return new byte[] { 0x14, 0x08 };
    }

    public void Encode(byte[] pcm, List<CameraAudioFrame> output)
    {
        if (pcm.Length < 2) return;
        var mft = _mft;
        if (mft == null) return;

        var count = pcm.Length & ~1;
        IMFSample? sample = null;
        try
        {
            sample = MediaFactory.MFCreateSample();
            var buffer = MediaFactory.MFCreateMemoryBuffer(count);
            buffer.Lock(out var ptr, out _, out _);
            Marshal.Copy(pcm, 0, ptr, count);
            buffer.Unlock();
            buffer.CurrentLength = count;
            sample.AddBuffer(buffer);
            buffer.Dispose();

            sample.SampleTime = _inSamples * 10_000_000L / _rate;
            sample.SampleDuration = (count / 2) * 10_000_000L / _rate;
            _inSamples += count / 2;

            mft.ProcessInput(0, sample, 0);
            PullFrames(output);
        }
        catch
        {
            // 单包编码失败就丢掉这一包，画面继续录
        }
        finally
        {
            sample?.Dispose();
        }
    }

    public void Drain(List<CameraAudioFrame> output)
    {
        if (_draining) return;
        _draining = true;
        var mft = _mft;
        if (mft == null) return;
        try
        {
            mft.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            PullFrames(output);
        }
        catch
        {
            // 收尾取不出剩余帧就算了，已经写进去的照样能播
        }
    }

    private void PullFrames(List<CameraAudioFrame> output)
    {
        var mft = _mft;
        if (mft == null) return;

        while (true)
        {
            var provided = MediaFactory.MFCreateSample();
            var buffer = MediaFactory.MFCreateMemoryBuffer(_outputBufferSize);
            buffer.CurrentLength = 0;
            provided.AddBuffer(buffer);
            buffer.Dispose();

            var dataBuffer = new OutputDataBuffer { StreamID = 0, Sample = provided };
            var result = mft.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);
            if (result.Failure || result.Code == NeedMoreInput)
            {
                provided.Dispose();
                return;
            }

            var produced = dataBuffer.Sample;
            if (produced == null)
            {
                provided.Dispose();
                return;
            }
            if (produced.NativePointer != provided.NativePointer) provided.Dispose();

            try
            {
                ReadFrame(produced, output);
            }
            finally
            {
                produced.Dispose();
            }
        }
    }

    private void ReadFrame(IMFSample sample, List<CameraAudioFrame> output)
    {
        var duration = (int)(sample.SampleDuration * _rate / 10_000_000L);
        if (duration <= 0) duration = 1024;

        var contiguous = sample.ConvertToContiguousBuffer();
        byte[] data;
        try
        {
            contiguous.Lock(out var ptr, out _, out var length);
            try
            {
                if (length <= 0) return;
                data = new byte[length];
                Marshal.Copy(ptr, data, 0, length);
            }
            finally
            {
                contiguous.Unlock();
            }
        }
        finally
        {
            contiguous.Dispose();
        }

        output.Add(new CameraAudioFrame(data, _nextDts, duration));
        _nextDts += duration;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        var mft = _mft;
        _mft = null;
        if (mft == null) return;
        try { mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { /* 流可能已断：结束通知失败不影响释放 */ }
        try { mft.Dispose(); } catch { /* 编码器已在异常路径释放过：重复释放忽略 */ }
    }

    /// <summary>Media Foundation 的 COM 接口要求调用线程先初始化 COM，平台本身也要 MFStartup；重复调用无害。</summary>
    private static void EnsureComInitialized()
    {
        try { CoInitializeEx(IntPtr.Zero, 0x2 /* COINIT_MULTITHREADED */); } catch { /* 已初始化过（S_FALSE）：继续用现有 apartment */ }

        lock (MfLock)
        {
            if (MfStarted) return;
            try
            {
                MediaFactory.MFStartup();
                MfStarted = true;
            }
            catch
            {
                // 起不来也继续试：多数机器的编码器不依赖这一步
            }
        }
    }

    private static bool MfStarted;
    private static readonly object MfLock = new();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
}

#endif

