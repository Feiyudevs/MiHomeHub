// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Concentus.Structs;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>音轨编码：按画面源给的 SDP 协商结果挑一种。</summary>
public enum CameraAudioCodec
{
    None = 0,
    /// <summary>G.711 A-law（家庭屏 6、多数老款摄像机），8k 或 16k。</summary>
    Pcma,
    /// <summary>G.711 μ-law。</summary>
    Pcmu,
    /// <summary>Opus / 48k（米家智能摄像机 3 这类新款），解出来再降到 16k。</summary>
    Opus,
}

/// <summary>
/// 摄像头声音：走内置画面源的 RTSP 那条路（只有它带音频）。
///
/// 画面走的是 mp4，里头只有一条视频轨；声音是单独一条音轨，
/// mp4 装不下（要转 AAC 才能塞进去，那就要 ffmpeg）。所以这里自己当一次 RTSP 客户端：
/// DESCRIBE 拿 SDP、SETUP 要音频轨（RTP over TCP 交织）、PLAY 后在一条线程上收包，
/// 按 SDP 协商到的编码（G.711 A-law / μ-law 自己解，Opus 用纯 C# 的 Concentus 解）统一变成
/// 16k 单声道 PCM 交给播放器。全程只连本机的内置画面源，机器上不用装任何东西。
/// </summary>
public sealed class CameraAudioSource : IDisposable
{
    /// <summary>解出来交给下游的统一格式：16k / 16bit / 单声道小端。</summary>
    public const int SampleRate = 16000;

    private readonly object _connGate = new();
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private TcpClient? _tcp;
    private CancellationTokenRegistration _abort;
    private NetworkStream? _stream;
    private Thread? _reader;
    private volatile bool _running;
    private volatile bool _stopped;
    private string _session = "";
    private int _payloadType = -1;
    private OpusDecoder? _opus;
    private CameraAudioProcessor _dsp = new();
    private string _rtspUrl = "";
    private string _streamName = "";
    private CancellationToken _token;
    private long _lastPayloadTick;

    /// <summary>连着却多久收不到一个音轨包就判定断开（毫秒）：画面源重开流后旧连接常不再出音频。</summary>
    private const int ReadTimeoutMs = 5000;
    private const int StallMs = 6000;

    /// <summary>诊断用：设 MIHOMEHUB_CAM_AUDIO_RAW=1 可跳过清洗，录到设备原始声音做对比。</summary>
    private static readonly bool RawAudio = Environment.GetEnvironmentVariable("MIHOMEHUB_CAM_AUDIO_RAW") == "1";
    private static readonly bool Debug = Environment.GetEnvironmentVariable("CAM_DEBUG") == "1";

    /// <summary>这一路按 SDP 协商到的编码；还没接上是 None。</summary>
    public CameraAudioCodec Codec { get; private set; }

    /// <summary>编码自带的采样率（PCMA 可能是 8000 或 16000，Opus 固定 48000）；下游拿到的永远是 16k。</summary>
    public int ClockRate { get; private set; }

    /// <summary>
    /// 同一台设备进程内只留一条活音轨。桌面监控卡、抽屉面板、独立窗各拉一条 RTSP 音轨、
    /// 各走各的缓冲同时出声，同一份声音错开零点几秒叠在一起，听感就是回声。
    /// 后接上的那条把先前的顶掉，先前的通过 <see cref="Preempted"/> 通知主人收 UI。
    /// </summary>
    private static readonly Dictionary<string, CameraAudioSource> Active = new(StringComparer.Ordinal);
    private string? _registered;

    /// <summary>这条音轨被同一台设备的另一处播放顶掉了：声音已经停，主人要把「声音开」的界面收回去。</summary>
    public event Action? Preempted;

    /// <summary>解好的 PCM（16k / 16bit / 单声道小端）从这里出来。</summary>
    public event Action<byte[]>? Pcm;

    public bool IsRunning => _running;

    /// <summary>连上并开始收包；失败时给出可读原因，画面照常播。</summary>
    public bool Start(string rtspUrl, string streamName, out string error, CancellationToken token = default)
    {
        error = "";
        try
        {
            token.ThrowIfCancellationRequested();
            _rtspUrl = rtspUrl;
            _streamName = streamName;
            _token = token;
            // 握手卡在读写上或停在重连等待里时只关本次的套接字、唤醒等待，避免跨线程清空正在初始化的成员。
            // 开播后也保留注册，延时恢复高清时必须一并断开旧音轨。
            _abort = token.Register(AbortWait);
            if (!TryConnect(out error))
            {
                Dispose();
                return false;
            }

            CameraAudioSource? previous = null;
            var cancelled = false;
            // 旧连接的 PLAY 响应可能晚于重连。检查取消和接管音轨必须和新连接串行。
            lock (Active)
            {
                if (token.IsCancellationRequested || _stopped) cancelled = true;
                else
                {
                    Active.TryGetValue(streamName, out previous);
                    _running = true;
                    _reader = new Thread(ReadLoop)
                    {
                        IsBackground = true,
                        Name = "CameraAudio",
                    };
                    _registered = streamName;
                    _reader.Start();
                    Active[streamName] = this;
                }
            }
            if (cancelled)
            {
                error = "已取消";
                Dispose();
                return false;
            }
            // 旧线程退出也要注销，不能持锁等待它。
            if (previous != null && !ReferenceEquals(previous, this)) previous.Preempt();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Dispose();
            return false;
        }
    }

    /// <summary>
    /// 连上画面源并协商音频轨。首次连接与断线自动重连都走这里：
    /// 每次重新 DESCRIBE / SETUP / PLAY，按最新 SDP 挑编码与负载类型（画面源重开流后负载类型可能变）。
    /// </summary>
    private bool TryConnect(out string error)
    {
        error = "";
        try
        {
            if (_stopped || _token.IsCancellationRequested)
            {
                error = "已取消";
                return false;
            }
            var uri = _rtspUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(_streamName);
            var hostPort = new Uri(_rtspUrl);
            var tcp = new TcpClient();
            lock (_connGate)
            {
                if (_stopped || _token.IsCancellationRequested)
                {
                    tcp.Dispose();
                    error = "已取消";
                    return false;
                }
                _tcp = tcp;
            }
            tcp.Connect(hostPort.Host, hostPort.Port);
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            lock (_connGate) _stream = stream;

            if (Debug) Console.WriteLine($"[aud] DESCRIBE {uri}");
            var describe = Send($"DESCRIBE {uri} RTSP/1.0\r\nCSeq: 1\r\nAccept: application/sdp\r\n\r\n");
            if (Debug) Console.WriteLine($"[aud] desc: {describe[..Math.Min(40, describe.Length)]}");
            if (!describe.StartsWith("RTSP/1.0 200", StringComparison.Ordinal))
            {
                CloseConnection();
                error = "画面源不接受 RTSP 请求";
                return false;
            }

            var sdp = describe;
            var audioIndex = sdp.IndexOf("m=audio", StringComparison.Ordinal);
            if (audioIndex < 0)
            {
                CloseConnection();
                error = "这台摄像机没有音频轨";
                return false;
            }

            if (Debug) Console.WriteLine($"[aud] sdp<<{sdp.Replace("\r", " ").Replace("\n", " | ")}>>");
            if (!ParseAudioSdp(sdp, audioIndex, out var codec, out var clockRate, out var payloadType))
            {
                CloseConnection();
                error = "这台摄像机的音频编码不支持";
                return false;
            }

            var control = "trackID=1";
            var ctrlAt = sdp.IndexOf("a=control:", audioIndex, StringComparison.Ordinal);
            if (ctrlAt > 0)
            {
                var lineEnd = sdp.IndexOf('\n', ctrlAt);
                var value = sdp[(ctrlAt + "a=control:".Length)..(lineEnd < 0 ? sdp.Length : lineEnd)].Trim();
                if (value.Length > 0 && value != "*") control = value;
            }

            if (Debug) Console.WriteLine($"[aud] control={control} pt={payloadType} codec={codec}/{clockRate}");
            Thread.Sleep(120);
            var audioUri = uri + "/" + control;
            if (Debug) Console.WriteLine($"[aud] SETUP {audioUri}");
            var setup = Send($"SETUP {audioUri} RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n\r\n");
            if (Debug) Console.WriteLine($"[aud] setup: {setup[..Math.Min(40, setup.Length)]} {ReadHeaderValue(setup, "Transport")}");
            if (!setup.StartsWith("RTSP/1.0 200", StringComparison.Ordinal))
            {
                CloseConnection();
                error = "画面源拒绝了音频轨（SETUP 失败）";
                return false;
            }

            var session = ReadHeaderValue(setup, "Session");
            if (session.Length == 0)
            {
                CloseConnection();
                error = "画面源没有给出会话标识";
                return false;
            }
            var sessionId = session.Split(';')[0].Trim();

            if (Debug) Console.WriteLine($"[aud] PLAY session={sessionId}");
            var play = Send($"PLAY {uri} RTSP/1.0\r\nCSeq: 3\r\nSession: {sessionId}\r\nRange: npt=0.000-\r\n\r\n");
            if (Debug) Console.WriteLine($"[aud] play: {play[..Math.Min(40, play.Length)]}");
            if (!play.StartsWith("RTSP/1.0 200", StringComparison.Ordinal))
            {
                CloseConnection();
                error = "画面源拒绝了播放请求（PLAY 失败）";
                return false;
            }

            Codec = codec;
            ClockRate = clockRate;
            _payloadType = payloadType;
            _opus = codec == CameraAudioCodec.Opus ? new OpusDecoder(SampleRate, 1) : null;
            _dsp = new CameraAudioProcessor();
            _session = sessionId;
            _lastPayloadTick = Environment.TickCount64;
            // 画面源不再发音频包时靠读超时发现，免得线程一直干等
            stream.ReadTimeout = ReadTimeoutMs;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            CloseConnection();
            return false;
        }
    }

    /// <summary>
    /// 从 SDP 的 audio 段挑一种能解的编码。按 m=audio 列出的负载类型顺序找：
    /// 有 rtpmap 就按名字认（PCMA / PCMU / OPUS）和它标的采样率；
    /// 没有 rtpmap 时按 G.711 的固定负载类型（8 = A-law、0 = μ-law）兜底。
    /// 不能「拿第一个负载类型当 PCMA」：米家智能摄像机 3 的音轨是 Opus/48000，
    /// 把 Opus 包当 A-law 解出来就是一耳朵噪音。
    /// </summary>
    private static bool ParseAudioSdp(string sdp, int audioIndex, out CameraAudioCodec codec, out int clockRate, out int payloadType)
    {
        codec = CameraAudioCodec.None;
        clockRate = 0;
        payloadType = -1;

        var end = sdp.IndexOf("\nm=", audioIndex + 1, StringComparison.Ordinal);
        if (end < 0) end = sdp.Length;
        var section = sdp[audioIndex..end];
        var lines = section.Split('\n');

        var rtpmaps = new System.Collections.Generic.Dictionary<int, (string name, int clock)>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (!line.StartsWith("a=rtpmap:", StringComparison.OrdinalIgnoreCase)) continue;
            var value = line["a=rtpmap:".Length..].Trim();
            var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !int.TryParse(parts[0], out var pt)) continue;
            var fmt = parts[1].Split('/');
            if (fmt.Length < 2 || !int.TryParse(fmt[1], out var clock)) continue;
            rtpmaps[pt] = (fmt[0].ToUpperInvariant(), clock);
        }

        var media = lines[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // m=audio 0 RTP/AVP 96 97 → 从第 4 个字段起是负载类型
        for (var i = 3; i < media.Length; i++)
        {
            if (!int.TryParse(media[i], out var pt)) continue;
            if (rtpmaps.TryGetValue(pt, out var map))
            {
                codec = map.name switch
                {
                    "PCMA" => CameraAudioCodec.Pcma,
                    "PCMU" => CameraAudioCodec.Pcmu,
                    "OPUS" => CameraAudioCodec.Opus,
                    _ => CameraAudioCodec.None,
                };
                if (codec == CameraAudioCodec.None) continue;
                clockRate = map.clock;
                payloadType = pt;
                return true;
            }

            if (rtpmaps.Count == 0)
            {
                //  SDP 里没写 rtpmap：G.711 的负载类型是固定的，8k
                if (pt == 8) { codec = CameraAudioCodec.Pcma; clockRate = 8000; payloadType = pt; return true; }
                if (pt == 0) { codec = CameraAudioCodec.Pcmu; clockRate = 8000; payloadType = pt; return true; }
            }
        }
        return false;
    }

    /// <summary>
    /// 收包线程：先把当前连接读到断（或读到判定卡死），再自己重新协商一条音轨接着读。
    /// 画面源重开流、上游换路后旧连接常常悄悄没了声音，不重连的话只能让用户手动关了再开。
    /// </summary>
    private void ReadLoop()
    {
        var buf = new byte[4096];
        try
        {
            while (!_stopped && !_token.IsCancellationRequested)
            {
                ReadCurrent(buf);
                if (_stopped || _token.IsCancellationRequested) break;

                _running = false;
                CloseConnection();
                CameraOpenLog.Write($"声音通道断开，准备重连（{_streamName}）");
                if (!Reconnect()) break;
                _running = true;
                CameraOpenLog.Write($"声音通道已重连（{_streamName}）");
            }
        }
        finally
        {
            _running = false;
            Unregister();
        }
    }

    /// <summary>当前连接读到断开为止：EOF / 读超时 / 久无音轨包都算断开。</summary>
    private void ReadCurrent(byte[] buf)
    {
        var acc = 0;
        while (!_stopped && !_token.IsCancellationRequested)
        {
            int n;
            try
            {
                n = _stream!.Read(buf, acc, buf.Length - acc);
            }
            catch
            {
                // 读超时（不再有音频包）或套接字被关：都按断开处理，交给外层重连
                return;
            }
            if (n <= 0) return;
            acc += n;

            while (acc >= 4 && buf[0] == 0x24 /* '$' */)
            {
                var length = (buf[2] << 8) | buf[3];
                if (acc < 4 + length) break;

                if (length >= 12)
                {
                    var payload = DecodeRtp(buf, 4, length, _payloadType);
                    if (payload != null)
                    {
                        _lastPayloadTick = Environment.TickCount64;
                        // 这里出来的都是原始麦克风声音：先剪掉低频轰鸣、稳住电平，再交给播放与录音
                        if (!RawAudio) _dsp.Process(payload);
                        Pcm?.Invoke(payload);
                    }
                }

                Buffer.BlockCopy(buf, 4 + length, buf, 0, acc - 4 - length);
                acc -= 4 + length;
            }

            // 缓冲里剩的不是交织包（多半是 RTSP 的保活响应）：找下一个包头的起点重新对齐
            if (acc > 0 && buf[0] != 0x24)
            {
                var next = Array.IndexOf(buf, (byte)0x24, 0, acc);
                if (next < 0) acc = 0;
                else
                {
                    Buffer.BlockCopy(buf, next, buf, 0, acc - next);
                    acc -= next;
                }
            }

            // 一直有数据进来却解不出音轨（上游换了负载类型 / 音轨停了）：也算断开，重新协商 SDP
            if (Environment.TickCount64 - _lastPayloadTick > StallMs) return;
        }
    }

    /// <summary>断线后按退避自动重连，直到接上、被停掉、被别处顶掉或所属点播结束。</summary>
    private bool Reconnect()
    {
        int[] waits = { 300, 700, 1500, 3000 };
        for (var attempt = 0; !_stopped && !_token.IsCancellationRequested; attempt++)
        {
            if (!StillActive()) return false;
            if (_stopSignal.Wait(waits[Math.Min(attempt, waits.Length - 1)])) return false;
            if (_stopped || _token.IsCancellationRequested) return false;
            if (TryConnect(out var error))
            {
                if (Debug) Console.WriteLine($"[aud] 已重连 {_streamName}");
                return true;
            }
            if (Debug) Console.WriteLine($"[aud] 重连失败：{error}");
        }
        return false;
    }

    /// <summary>这条音轨还是这台设备当前登记的那一条：重连前确认没被别处接管。</summary>
    private bool StillActive()
    {
        lock (Active)
        {
            var key = _registered;
            return key != null && Active.TryGetValue(key, out var current) && ReferenceEquals(current, this);
        }
    }

    /// <summary>把 RTP 负载解成 16k 单声道 PCM。</summary>
    private byte[]? DecodeRtp(byte[] buf, int offset, int length, int expectedPayloadType)
    {
        var version = buf[offset] >> 6;
        if (version != 2) return null;

        var padding = (buf[offset] & 0x20) != 0;
        var extension = (buf[offset] & 0x10) != 0;
        var csrcCount = buf[offset] & 0x0F;
        var payloadType = buf[offset + 1] & 0x7F;
        if (expectedPayloadType >= 0)
        {
            if (payloadType != expectedPayloadType) return null;
        }

        var header = 12 + csrcCount * 4;
        if (extension)
        {
            if (length < header + 4) return null;
            var extWords = (buf[offset + header + 2] << 8) | buf[offset + header + 3];
            header += 4 + extWords * 4;
        }
        if (length <= header) return null;

        var payloadLength = length - header;
        if (padding)
        {
            var pad = buf[offset + length - 1];
            payloadLength -= pad;
        }
        if (payloadLength <= 0) return null;

        switch (Codec)
        {
            case CameraAudioCodec.Opus:
                return DecodeOpus(buf, offset + header, payloadLength);
            case CameraAudioCodec.Pcma:
                return From16Bit(DecodeG711(buf, offset + header, payloadLength, alaw: true), ClockRate);
            case CameraAudioCodec.Pcmu:
                return From16Bit(DecodeG711(buf, offset + header, payloadLength, alaw: false), ClockRate);
            default:
                return null;
        }
    }

    /// <summary>G.711 一个字节一个采样。</summary>
    private static short[] DecodeG711(byte[] buf, int offset, int length, bool alaw)
    {
        var samples = new short[length];
        if (alaw)
        {
            for (var i = 0; i < length; i++) samples[i] = (short)ALawToLinear((byte)(buf[offset + i] ^ 0x55));
        }
        else
        {
            for (var i = 0; i < length; i++) samples[i] = (short)MuLawToLinear((byte)~buf[offset + i]);
        }
        return samples;
    }

    /// <summary>
    /// Opus 包交给 Concentus（纯 C#，不用装任何原生库）。解码器直接要 16k 单声道输出，
    /// 一包的时长按包头算（米家这几款是 40ms），算不出来就按 40ms 试。
    /// </summary>
    private byte[]? DecodeOpus(byte[] buf, int offset, int length)
    {
        if (_opus == null) return null;
        // 一包多少个采样按包头算（米家这几款是 40ms）；算不出来就按 40ms 试
        var frameSize = OpusPacketInfo.GetNumSamples(_opus, buf, offset, length);
        if (frameSize <= 0) frameSize = SampleRate * 40 / 1000;
        if (frameSize > SampleRate * 80 / 1000) return null;
        Span<short> pcm = stackalloc short[SampleRate * 80 / 1000];
        int decoded;
        try
        {
            decoded = _opus.Decode(buf.AsSpan(offset, length), pcm, frameSize, false);
        }
        catch
        {
            // 坏包丢掉就行，下一包接着解
            return null;
        }
        if (decoded <= 0) return null;
        var bytes = new byte[decoded * 2];
        for (var i = 0; i < decoded; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), pcm[i]);
        return bytes;
    }

    /// <summary>8k 的 G.711 每个采样后面补一个「和下一个采样的中点」升到 16k；本来就是 16k 的原样转字节。</summary>
    private static byte[] From16Bit(short[] samples, int clockRate)
    {
        if (clockRate != SampleRate / 2) return ToBytes(samples, samples.Length);

        var n = samples.Length;
        var bytes = new byte[n * 4];
        for (var i = 0; i < n; i++)
        {
            var cur = samples[i];
            var next = i + 1 < n ? samples[i + 1] : cur;
            var mid = (short)((cur + next) / 2);
            var o = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(o), cur);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(o + 2), mid);
        }
        return bytes;
    }

    private static byte[] ToBytes(short[] samples, int count)
    {
        var bytes = new byte[count * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, count * 2);
        return bytes;
    }

    /// <summary>G.711 A-law → 16bit 线性。</summary>
    private static int ALawToLinear(byte a)
    {
        var t = (a & 0x0F) << 4;
        var seg = (a & 0x70) >> 4;
        t = seg switch
        {
            0 => t + 8,
            _ => (t + 0x108) << (seg - 1),
        };
        return (a & 0x80) != 0 ? t : -t;
    }

    /// <summary>G.711 μ-law → 16bit 线性。</summary>
    private static int MuLawToLinear(byte u)
    {
        var t = ~u;
        var sign = t & 0x80;
        var seg = (t & 0x70) >> 4;
        var value = ((t & 0x0F) << 3) + 0x84;
        value <<= seg;
        return sign != 0 ? 0x84 - value : value - 0x84;
    }

    private void Preempt()
    {
        // 已经被取消 / 主动停掉的那条只是还没来得及注销，不用再让主人收 UI（否则会把刚接上的新音轨又关掉）
        var wasActive = !_stopped;
        Stop();
        if (!wasActive) return;
        try { Preempted?.Invoke(); }
        catch
        {
            // 主人那边收 UI 失败不影响这边
        }
    }

    /// <summary>取消（换档 / 停播）时立刻断开当前连接并结束自动重连。</summary>
    private void AbortWait()
    {
        _stopped = true;
        _running = false;
        try { _stopSignal.Set(); } catch { /* 已释放 */ }
        CloseConnection();
    }

    private void CloseConnection()
    {
        lock (_connGate)
        {
            try { _stream?.Close(); } catch { /* 套接字可能已关 */ }
            try { _tcp?.Close(); } catch { /* 套接字可能已关 */ }
            _stream = null;
            _tcp = null;
        }
    }

    private void Unregister()
    {
        lock (Active)
        {
            var key = _registered;
            _registered = null;
            if (key != null && Active.TryGetValue(key, out var current) && ReferenceEquals(current, this))
                Active.Remove(key);
        }
    }

    private string Send(string request)
    {
        try
        {
            _stream!.Write(Encoding.ASCII.GetBytes(request));
        }
        catch (Exception ex)
        {
            throw new IOException("写 RTSP 请求失败：" + ex.Message + " / " + request.Split('\r')[0], ex);
        }

        try
        {
            return ReadResponse();
        }
        catch (Exception ex)
        {
            throw new IOException("读 RTSP 响应失败：" + ex.Message + " / " + request.Split('\r')[0], ex);
        }
    }

    /// <summary>读一段 RTSP 文本响应（含 Content-Length 指定的正文）。</summary>
    private string ReadResponse()
    {
        var sb = new StringBuilder();
        var buf = new byte[1024];
        var needBody = -1;
        while (true)
        {
            var n = _stream!.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));

            var headerEnd = sb.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0)
            {
                if (needBody < 0)
                {
                    needBody = 0;
                    foreach (var line in sb.ToString()[..headerEnd].Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            needBody = int.TryParse(line[15..].Trim(), out var v) ? v : 0;
                    }
                }

                // 正文够了就立刻收手：多读一次会把下一条请求的响应吃掉，甚至会等到对面把连接关掉
                if (sb.Length - headerEnd - 4 >= needBody) break;
            }
        }
        return sb.ToString();
    }

    private static string ReadHeaderValue(string response, string name)
    {
        foreach (var line in response.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) continue;
            return trimmed[(name.Length + 1)..].Trim();
        }
        return "";
    }

    public void Stop()
    {
        _stopped = true;
        _running = false;
        try { _abort.Dispose(); } catch { /* 已释放 */ }
        try { _stopSignal.Set(); } catch { /* 已释放 */ }
        CloseConnection();
        try
        {
            if (_reader is { IsAlive: true } reader && !ReferenceEquals(Thread.CurrentThread, reader)) reader.Join(400);
        }
        catch
        {
            // 线程已退出
        }
        _reader = null;
        Unregister();
        _session = "";
    }

    public void Dispose() => Stop();
}
