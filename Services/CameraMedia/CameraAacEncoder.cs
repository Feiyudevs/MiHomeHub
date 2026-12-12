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

    /// <summary>编码过程中出过的错，正常为空；收尾时写进日志用。</summary>
    string LastError { get; }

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
/// 只在音频线程（以及开始录像那一刻）上用，编码器实例不做跨线程共享。
///
/// 不同 Windows 版本自带的这颗编码器支持的格式并不一样：有的能吃 16k 单声道，
/// 有的只列 44.1k / 48k。所以这里不去猜，按它自己列出来的输出类型挑：
/// 先试 16k，挑不到就把 16k 线性插值升到 48k / 44.1k 再喂，成片仍然是一个文件。
/// </summary>
internal sealed class CameraAacEncoder : ICameraAudioEncoder
{
    /// <summary>MF_E_TRANSFORM_NEED_MORE_INPUT：编码器还在攒数据，当前没有新帧。</summary>
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);

    private const uint MftEnumFlagSyncMft = 0x1;
    private const uint MftEnumFlagSortAndFilter = 0x40;

    private readonly object _lock = new();
    private IMFTransform? _mft;
    private readonly int _inRate;
    private readonly int _rate;
    private int _bitrate;
    private int _outputBufferSize = 64 * 1024;
    private long _inSamples;
    private long _nextDts;
    private bool _draining;
    private bool _disposed;
    private bool _configured;

    /// <summary>16k → 48k/44.1k 的线性插值：跨包带着相位和上一个采样，接缝不会出咔哒。</summary>
    private readonly bool _resampling;
    private double _pos;
    private short _prev;

    public CameraAacEncoder(IMFTransform mft, int inputRate, int outputRate)
    {
        _mft = mft;
        _inRate = inputRate > 0 ? inputRate : CameraAudioSource.SampleRate;
        _rate = outputRate > 0 ? outputRate : _inRate;
        _resampling = _rate != _inRate;
        // 系统编码器只在固定几档码率里接活：16k 用 32kbps，44.1k / 48k 用 96kbps
        _bitrate = _rate >= 32000 ? 96000 : Math.Clamp(_rate * 2, 16000, 64000);
    }

    public int SampleRate => _rate;
    public int ChannelCount => 1;
    public int Bitrate => _bitrate;
    public byte[] AudioSpecificConfig { get; private set; } = Array.Empty<byte>();

    /// <summary>编码过程中出过的错，正常为空；调用方收尾时可写进日志。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>
    /// 找系统 AAC 编码器并配成单声道：先按原采样率要，要不到再升到 48k / 44.1k；
    /// 机器上装了多个编码器时逐个试，前一个不合用不影响后一个。全都不行才返回 null，调用方回退 WAV。
    /// </summary>
    public static CameraAacEncoder? TryCreate(int sampleRate, out string error)
    {
        error = "";
        var reasons = new List<string>();
        try
        {
            EnsureComInitialized();

            using var activates = EnumerateEncoders();
            if (activates == null)
            {
                error = "系统里没有可用的 AAC 编码器";
                return null;
            }

            // 枚举出来的每一项都要在集合还活着的时候用掉
            var index = 0;
            foreach (var activate in activates)
            {
                index++;
                foreach (var rate in RatesToTry(sampleRate))
                {
                    IMFTransform? mft = null;
                    CameraAacEncoder? encoder = null;
                    try
                    {
                        mft = activate.ActivateObject<IMFTransform>();
                        if (mft == null)
                        {
                            reasons.Add($"第 {index} 个编码器没能启动");
                            break;
                        }

                        // 同一颗 MFT 换格式重配并不可靠，换一种采样率就重新激活一颗
                        encoder = new CameraAacEncoder(mft, sampleRate, rate);
                        if (encoder.Configure(out var configureError)) return encoder;
                        if (!string.IsNullOrEmpty(configureError))
                            reasons.Add($"{DescribeRate(rate)}：{configureError}");
                    }
                    catch (Exception ex)
                    {
                        reasons.Add($"第 {index} 个编码器 {DescribeRate(rate)}：{ex.GetBaseException().Message}");
                    }
                    finally
                    {
                        if (encoder != null && !encoder._configured) encoder.Dispose();
                        else if (encoder == null) mft?.Dispose();
                    }
                }
            }

            error = reasons.Count > 0 ? string.Join("；", reasons) : "AAC 编码器没能启动";
            return null;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return null;
        }
    }

    /// <summary>按原采样率优先，其次 48k（16k 正好三倍，插值最干净），再到 44.1k。</summary>
    private static IEnumerable<int> RatesToTry(int inputRate)
    {
        var seen = new List<int>();
        foreach (var rate in new[] { inputRate, 48000, 44100 })
        {
            if (rate <= 0 || seen.Contains(rate)) continue;
            seen.Add(rate);
            yield return rate;
        }
    }

    private static string DescribeRate(int rate) => rate % 1000 == 0 ? $"{rate / 1000}k" : $"{rate}Hz";

    /// <summary>先按「PCM 进 / AAC 出」筛；有些机器上这样筛不出来，再退回只按输入类型筛，逐个试。</summary>
    private static IMFActivateCollection? EnumerateEncoders()
    {
        try
        {
            var exact = MediaFactory.MFTEnumEx(
                TransformCategoryGuids.AudioEncoder,
                MftEnumFlagSyncMft | MftEnumFlagSortAndFilter,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Pcm },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Aac });
            if (HasAny(exact)) return exact;
            exact.Dispose();
        }
        catch
        {
            // 带输出类型的筛选不支持就换宽条件再找一次
        }

        try
        {
            return MediaFactory.MFTEnumEx(
                TransformCategoryGuids.AudioEncoder,
                MftEnumFlagSyncMft | MftEnumFlagSortAndFilter,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Pcm },
                null);
        }
        catch
        {
            // 连宽条件都枚举不了：按没有编码器处理
            return null;
        }
    }

    private static bool HasAny(IMFActivateCollection collection)
    {
        foreach (var unused in collection) return true;
        return false;
    }

    private bool Configure(out string error)
    {
        error = "";
        try
        {
            if (!TrySetOutputType(out error)) return false;

            _bitrate = ReadBitrate();
            AudioSpecificConfig = ReadAudioSpecificConfig();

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

            _outputBufferSize = Math.Max(_mft.GetOutputStreamInfo(0).Size, 16 * 1024);

            _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            _configured = true;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// 输出类型优先用编码器自己列的（保证它一定收）：只要单声道，先要裸 AAC（MP4 不能带 ADTS 头），
    /// 码率挑离 48kbps 最近的；一个都没有时再按经验值构造一个试试。
    /// </summary>
    private bool TrySetOutputType(out string error)
    {
        error = "";

        IMFMediaType? chosen = null;
        var chosenScore = double.MaxValue;
        try
        {
            for (var i = 0; ; i++)
            {
                IMFMediaType? type = null;
                try { type = _mft!.GetOutputAvailableType(0, i); }
                catch { break; }
                if (type == null) break;

                var keep = false;
                try
                {
                    var rate = type.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond);
                    var channels = type.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels);
                    if (rate == _rate && channels == ChannelCount)
                    {
                        var payload = TryGetUInt32(type, MediaTypeAttributeKeys.AacPayloadType);
                        var bytesPerSecond = TryGetUInt32(type, MediaTypeAttributeKeys.AudioAvgBytesPerSecond);
                        // 裸 AAC 优于 ADTS；码率离 48kbps 越近越优先，一样好就留先列出来的
                        var score = (payload == 0 ? 0 : 1000000) + Math.Abs((double)bytesPerSecond - 6000);
                        if (score < chosenScore)
                        {
                            chosenScore = score;
                            keep = true;
                        }
                    }
                }
                finally
                {
                    if (keep)
                    {
                        chosen?.Dispose();
                        chosen = type;
                    }
                    else
                    {
                        type.Dispose();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
        }

        if (chosen != null)
        {
            try
            {
                _mft!.SetOutputType(0, chosen, 0);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
            }
            finally
            {
                chosen.Dispose();
            }
        }

        // 编码器没列出可用类型（或列出来的都不收）：按经验值构造一个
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
            _mft!.SetOutputType(0, outputType, 0);
            return true;
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            error = string.IsNullOrEmpty(error) ? message : error + "；" + message;
            error = $"编码器不接受 {DescribeRate(_rate)} 单声道输出（{error}）";
            return false;
        }
    }

    private int ReadBitrate()
    {
        try
        {
            var current = _mft!.GetOutputCurrentType(0);
            if (current != null)
            {
                try
                {
                    var bytesPerSecond = current.GetUInt32(MediaTypeAttributeKeys.AudioAvgBytesPerSecond);
                    if (bytesPerSecond > 0) return (int)Math.Min(bytesPerSecond * 8, int.MaxValue);
                }
                finally
                {
                    current.Dispose();
                }
            }
        }
        catch
        {
            // 读不到就用构造时的经验值
        }

        return _bitrate;
    }

    /// <summary>编码器会把 AudioSpecificConfig 放在输出类型的 UserData 里（前面 12 字节是 WAVEFORMATEX 扩展头）。</summary>
    private byte[] ReadAudioSpecificConfig()
    {
        try
        {
            var current = _mft!.GetOutputCurrentType(0);
            if (current != null)
            {
                try
                {
                    var blob = current.GetBlob(MediaTypeAttributeKeys.UserData);
                    if (blob is { Length: >= 14 }) return blob[^2..];
                }
                finally
                {
                    current.Dispose();
                }
            }
        }
        catch
        {
            // 读不到就按采样率算一个标准值兜底
        }

        return BuildAudioSpecificConfig(_rate, ChannelCount);
    }

    /// <summary>AAC-LC 的两字节 AudioSpecificConfig：对象类型 2 + 采样率索引 + 声道数。</summary>
    private static byte[] BuildAudioSpecificConfig(int rate, int channels)
    {
        var index = rate switch
        {
            96000 => 0,
            88200 => 1,
            64000 => 2,
            48000 => 3,
            44100 => 4,
            32000 => 5,
            24000 => 6,
            22050 => 7,
            16000 => 8,
            12000 => 9,
            11025 => 10,
            8000 => 11,
            _ => 8,
        };
        var asc = (2 << 11) | (index << 7) | ((channels & 0xF) << 3);
        return new[] { (byte)(asc >> 8), (byte)asc };
    }

    public void Encode(byte[] pcm, List<CameraAudioFrame> output)
    {
        if (pcm.Length < 2) return;
        var mft = _mft;
        if (mft == null) return;

        var data = _resampling ? Resample(pcm) : pcm;
        if (data.Length < 2) return;

        var count = data.Length & ~1;
        IMFSample? sample = null;
        try
        {
            sample = MediaFactory.MFCreateSample();
            var buffer = MediaFactory.MFCreateMemoryBuffer(count);
            buffer.Lock(out var ptr, out _, out _);
            Marshal.Copy(data, 0, ptr, count);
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
        catch (Exception ex)
        {
            // 单包编码失败就丢掉这一包，画面继续录
            LastError = "编码失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            sample?.Dispose();
        }
    }

    /// <summary>把一段 16k PCM 线性插值到编码器要的采样率；跨包接着上一包最后一个采样继续。</summary>
    private byte[] Resample(byte[] pcm)
    {
        var inCount = pcm.Length / 2;
        if (inCount < 2) return Array.Empty<byte>();

        var step = (double)_inRate / _rate;
        var maxOut = (int)((inCount + 1) / step) + 4;
        var buf = new byte[maxOut * 2];
        var produced = 0;
        var pos = _pos;

        while (true)
        {
            var index = (int)Math.Floor(pos);
            var next = index + 1;
            if (next >= inCount) break;

            var a = index < 0 ? _prev : ReadInt16(pcm, index);
            var b = ReadInt16(pcm, next);
            var frac = pos - index;
            var value = (short)Math.Round(a + (b - a) * frac);
            buf[produced * 2] = (byte)value;
            buf[produced * 2 + 1] = (byte)(value >> 8);
            produced++;
            pos += step;
        }

        _pos = pos - inCount;
        _prev = ReadInt16(pcm, inCount - 1);

        if (produced == 0) return Array.Empty<byte>();
        var result = new byte[produced * 2];
        Buffer.BlockCopy(buf, 0, result, 0, result.Length);
        return result;
    }

    private static short ReadInt16(byte[] buf, int index)
        => (short)(buf[index * 2] | (buf[index * 2 + 1] << 8));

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

        var frames = SplitAdts(data);
        if (frames == null)
        {
            output.Add(new CameraAudioFrame(data, _nextDts, duration));
            _nextDts += duration;
            return;
        }

        // 一个采样里塞了几帧 ADTS 时按帧数平分时长，MP4 里每个样本正好一帧
        var per = duration / frames.Count;
        if (per <= 0) per = duration;
        foreach (var frame in frames)
        {
            output.Add(new CameraAudioFrame(frame, _nextDts, per));
            _nextDts += per;
        }
    }

    /// <summary>
    /// 少数机器的编码器只肯给 ADTS 帧（每帧前面带 7 / 9 字节头），而 MP4 的 mp4a 要的是裸 AAC，
    /// 这里按同步字认出帧头就剥掉，返回每帧的裸负载；不是 ADTS 形态返回 null。
    /// </summary>
    internal static List<byte[]>? SplitAdts(byte[] data)
    {
        if (data.Length < 7 || data[0] != 0xFF || (data[1] & 0xF0) != 0xF0) return null;

        var frames = new List<byte[]>();
        var offset = 0;
        while (offset + 7 <= data.Length && data[offset] == 0xFF && (data[offset + 1] & 0xF0) == 0xF0)
        {
            var headerLength = (data[offset + 1] & 0x01) != 0 ? 7 : 9;
            var frameLength = ((data[offset + 3] & 0x03) << 11) | (data[offset + 4] << 3) | (data[offset + 5] >> 5);
            if (frameLength <= headerLength || offset + frameLength > data.Length) break;
            var payload = new byte[frameLength - headerLength];
            Buffer.BlockCopy(data, offset + headerLength, payload, 0, payload.Length);
            frames.Add(payload);
            offset += frameLength;
        }

        // 一帧都没解析出来就当作裸 AAC：宁可原样用，也别把整帧丢掉
        return frames.Count == 0 ? null : frames;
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

    private static uint TryGetUInt32(IMFMediaType type, Guid key)
    {
        try { return type.GetUInt32(key); } catch { return 0; }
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
