// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Concentus.Enums;
using Concentus.Structs;
using NAudio.Wave;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 一次「点击对讲」：麦克风 → G.711 A-law / 8k 或 Opus / 48k → 内置画面源的
/// <c>/api/xiaomi/speaker</c>，由画面源把音频写进摄像头已经握住的那条 P2P 会话。
///
/// 对讲是双向的：上行只控制本机麦克风，摄像头的实时音轨继续从 RTSP 播放；
/// 外放时摄像头麦克风会收到本机喇叭的声音，形成声学回声，建议戴耳机。
/// 对讲由界面开关控制，点一下开始、再点一下结束，不再沿用按住式交互。
/// </summary>
public sealed class CameraTalkSession : IDisposable
{
    private const int InputRate = 16000;
    private const int OutputRate = 8000;
    private const int FrameMs = 40;
    private const uint CodecPCMA = 1027;
    private const uint CodecPCM = 1024;
    private const uint CodecOPUS = 1032;
    private const int OpusRate = 48000;
    /// <summary>48k / 16bit / 双声道，40ms 的字节数（960 帧 × 4 字节）。</summary>
    private const int OpusFrameBytes = OpusRate * 2 * 2 * FrameMs / 1000; // 7680
    private const int OpusSamples = OpusRate * FrameMs / 1000; // 1920 每声道
    /// <summary>16k / 16bit / 单声道，40ms 的字节数。</summary>
    private const int InputFrameBytes = InputRate * 2 * FrameMs / 1000; // 1280
    /// <summary>8k / 8bit（A-law），40ms 的字节数。</summary>
    private const int OutputFrameBytes = OutputRate * FrameMs / 1000; // 320

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly ConcurrentDictionary<string, CameraTalkSession> Active = new(StringComparer.Ordinal);

    private readonly string _streamName;
    private readonly string _baseUrl;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly List<byte> _carry = new(InputFrameBytes * 2);
    private readonly List<byte> _opusCarry = new(OpusFrameBytes * 2);
    private readonly object _carryGate = new();

    private IWaveIn? _waveIn;
    private MacAudioInput? _macIn;
    private Task? _upload;
    private uint _wireCodec = CodecPCMA;
    private OpusEncoder _opusEncoder;
    private int _stopped;
    private int _failed;
    private int _gotAudio;
    private int _stopRequested;

    /// <summary>用户已经松开 / 界面已经收回这一路：启动还没走完时用来及时收尾。</summary>
    public bool StopRequested => Volatile.Read(ref _stopRequested) != 0;

    public CameraTalkSession(string streamName, string baseUrl, Action<string>? log = null)
    {
        _streamName = streamName;
        _baseUrl = baseUrl.TrimEnd('/');
        _log = log;
    }

    /// <summary>启动过程中被松开时返回这个值：界面不弹错误，安静收回。</summary>
    public const string TalkCanceled = "对讲已取消";

    /// <summary>已经收到过麦克风数据（界面用来判断「按了没反应」是不是权限问题）。</summary>
    public bool HasAudio => Volatile.Read(ref _gotAudio) != 0;

    /// <summary>同一台设备的另一处开始说话，把这一路顶掉：界面要把按钮收回去。</summary>
    public event Action? Preempted;

    /// <summary>上传或麦克风中途出错，参数是给用户看的一句话。</summary>
    public event Action<string>? Failed;

    /// <summary>
    /// 开始说话：先让摄像头把喇叭打开（画面源会等设备就绪），再开麦克风、
    /// 把 40ms 一帧的音频持续 POST 给画面源。返回空串表示成功。
    /// </summary>
    public async Task<string> StartAsync()
    {
        // 同一台设备只允许一处说话：新按下的顶掉旧的，旧界面通过 Preempted 收回按钮
        StopActive(_streamName);

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            return "当前系统不支持摄像头对讲";

        try
        {
            using (var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                var url = $"{_baseUrl}/api/xiaomi/speaker?src={Uri.EscapeDataString(_streamName)}&action=start";
                using var resp = await Http.PostAsync(url, null, startCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    var text = await ErrorTextAsync(resp, startCts.Token).ConfigureAwait(false);
                    await StopSpeakerAsync().ConfigureAwait(false);
                    return "摄像头没有打开喇叭：" + text;
                }

                // start 会回报设备扬声器认的 wire codec：PCMA/PCM/OPUS
                try
                {
                    var body = await resp.Content.ReadAsStringAsync(startCts.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("codec", out var codec) &&
                        codec.TryGetUInt32(out var value))
                    {
                        _wireCodec = value;
                    }
                }
                catch
                {
                    // 老画面源没有 codec 字段：按 PCMA 走
                }
            }

            if (StopRequested)
            {
                await StopSpeakerAsync().ConfigureAwait(false);
                return TalkCanceled;
            }

            var micError = StartMic();
            if (micError.Length > 0)
            {
                await StopSpeakerAsync().ConfigureAwait(false);
                return micError;
            }

            // 点击后马上又点了结束：喇叭打开 / 麦克风起来这段时间里用户已经取消
            if (StopRequested)
            {
                StopMic();
                await StopSpeakerAsync().ConfigureAwait(false);
                return TalkCanceled;
            }

            Active[_streamName] = this;
            if (StopRequested)
            {
                Active.TryRemove(_streamName, out _);
                StopMic();
                await StopSpeakerAsync().ConfigureAwait(false);
                return TalkCanceled;
            }

            _upload = Task.Run(() => UploadAsync(_cts.Token));
            return "";
        }
        catch (OperationCanceledException)
        {
            await StopSpeakerAsync().ConfigureAwait(false);
            return "摄像头没有响应对讲请求";
        }
        catch (Exception ex)
        {
            await StopSpeakerAsync().ConfigureAwait(false);
            return "对讲没打开：" + ex.GetBaseException().Message;
        }
    }

    /// <summary>松开 / 停流 / 关窗：停麦克风，结束上传，通知画面源收喇叭。</summary>
    public void Stop()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        try { _cts.Cancel(); } catch { /* 已经取消过：重复取消没有副作用 */ }
        _frames.Writer.TryComplete();
        StopMic();

        // 上传请求的收尾由 HttpContent 的取消完成；这里不阻塞 UI
        _ = _upload?.ContinueWith(_ => { }, TaskScheduler.Default);
        _ = StopSpeakerAsync();

        if (Active.TryGetValue(_streamName, out var running) && ReferenceEquals(running, this))
            Active.TryRemove(_streamName, out _);
    }

    public void Dispose() => Stop();

    /// <summary>把同一路正在说话的会话停掉（换窗口 / 另一处按下时用）。</summary>
    public static void StopActive(string streamName)
    {
        if (string.IsNullOrEmpty(streamName)) return;
        if (!Active.TryGetValue(streamName, out var running)) return;
        running.Preempted?.Invoke();
        running.Stop();
    }

    // ===== 麦克风 =====

    private string StartMic()
    {
        // 摄像头扬声器认 Opus 时走 48k 双声道；认 PCMA/PCM 时走 16k 单声道。
        if (_wireCodec == CodecOPUS) return StartOpusMic();
        return StartPcmaMic();
    }

    private string StartPcmaMic()
    {
        if (OperatingSystem.IsWindows())
        {
            var device = PickInputDevice(out var deviceName);
            if (device < 0)
            {
                return deviceName.Length > 0
                    ? $"没有找到实体麦克风：当前只有「{deviceName}」这类虚拟声卡，请在系统声音设置里启用麦克风"
                    : "没有找到可用的麦克风";
            }

            // 有些 USB / 蓝牙麦克风只给双声道；先按单声道开，失败再按双声道开并在回调里混成单声道。
            Exception? last = null;
            foreach (var channels in new[] { 1, 2 })
            {
                WaveInEvent? wave = null;
                try
                {
                    wave = new WaveInEvent
                    {
                        DeviceNumber = device,
                        WaveFormat = new WaveFormat(InputRate, 16, channels),
                        BufferMilliseconds = FrameMs,
                        NumberOfBuffers = 3,
                    };
                    var ch = channels;
                    wave.DataAvailable += (_, e) => OnPcm16k(e.Buffer, e.BytesRecorded, ch);
                    wave.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception != null && Volatile.Read(ref _stopped) == 0)
                            Fail("麦克风中断：" + e.Exception.Message);
                    };
                    wave.StartRecording();
                    _waveIn = wave;
                    _log?.Invoke($"对讲麦克风：{deviceName} (#{device}) {channels}ch {InputRate}Hz");
                    return "";
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { wave?.Dispose(); } catch { /* 麦克风没起来，释放半成品失败就交给进程退出 */ }
                }
            }

            return "打不开麦克风：" + (last?.GetBaseException().Message ?? "设备不支持 16k 录音");
        }

        var mac = new MacAudioInput();
        if (!mac.Start(out var error))
        {
            mac.Dispose();
            return "打不开麦克风：" + error;
        }
        mac.Pcm += (buffer, count) => OnPcm16k(buffer, count, 1);
        _macIn = mac;
        return "";
    }

    /// <summary>
    /// 摄像头扬声器是 OPUS/48000/2 时，直接采 48k 双声道，40ms 一帧编码。
    /// 摄像头不接收 8k A-law，喂过去只会是一片噪音。
    /// </summary>
    private string StartOpusMic()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "当前系统还不支持这台摄像机的 Opus 对讲";
        }

        var device = PickInputDevice(out var deviceName);
        if (device < 0)
        {
            return deviceName.Length > 0
                ? $"没有找到实体麦克风：当前只有「{deviceName}」这类虚拟声卡，请在系统声音设置里启用麦克风"
                : "没有找到可用的麦克风";
        }

        Exception? last = null;
        foreach (var channels in new[] { 2, 1 })
        {
            WaveInEvent? wave = null;
            try
            {
                wave = new WaveInEvent
                {
                    DeviceNumber = device,
                    WaveFormat = new WaveFormat(OpusRate, 16, channels),
                    BufferMilliseconds = FrameMs,
                    NumberOfBuffers = 3,
                };
                var ch = channels;
                wave.DataAvailable += (_, e) => OnPcm48k(e.Buffer, e.BytesRecorded, ch);
                wave.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null && Volatile.Read(ref _stopped) == 0)
                        Fail("麦克风中断：" + e.Exception.Message);
                };
                _opusEncoder = new OpusEncoder(OpusRate, 2, OpusApplication.OPUS_APPLICATION_VOIP)
                {
                    Bitrate = 32000,
                    UseVBR = true,
                    Complexity = 5,
                };
                wave.StartRecording();
                _waveIn = wave;
                _log?.Invoke($"对讲麦克风：{deviceName} (#{device}) {channels}ch {OpusRate}Hz → Opus");
                return "";
            }
            catch (Exception ex)
            {
                last = ex;
                try { wave?.Dispose(); } catch { /* 麦克风没起来，释放半成品失败就交给进程退出 */ }
            }
        }

        return "打不开麦克风：" + (last?.GetBaseException().Message ?? "设备不支持 48k 录音");
    }

    /// <summary>
    /// 挑一个实体麦克风。Windows 的默认「通信」设备经常是 VB-Cable / 远程虚拟声卡，
    /// 直接开默认设备会把虚拟声卡里的声音当成对讲，听起来就是一片噪音。
    /// 返回 -1 且 name 非空表示只有虚拟声卡，name 为空表示没有录音设备。
    /// </summary>
    private static int PickInputDevice(out string name)
    {
        name = "";
        var best = -1;
        var bestScore = int.MinValue;
        var firstVirtual = "";
        try
        {
            var count = WaveInEvent.DeviceCount;
            for (var i = 0; i < count; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                var product = caps.ProductName ?? "";
                if (IsVirtualMic(product))
                {
                    if (firstVirtual.Length == 0) firstVirtual = product;
                    continue;
                }

                var lower = product.ToLowerInvariant();
                var score = 10;
                if (lower.Contains("麦克风") || lower.Contains("microphone")) score += 100;
                if (lower.Contains("阵列") || lower.Contains("array")) score += 20;
                if (caps.Channels == 1) score += 10;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                    name = product;
                }
            }
        }
        catch
        {
            // 枚举失败就当作没有设备，交给界面提示
        }

        if (best < 0) name = firstVirtual;
        return best;
    }

    private static bool IsVirtualMic(string name)
    {
        var lower = name.ToLowerInvariant();
        foreach (var key in new[]
                 {
                     "cable", "vb-audio", "virtual", "虚拟", "stereo mix", "立体声混音",
                     "loopback", "what u hear", "wave out", "uu远程", "remote audio",
                 })
        {
            if (lower.Contains(key)) return true;
        }
        return false;
    }

    private void StopMic()
    {
        var wave = _waveIn;
        _waveIn = null;
        if (wave != null)
        {
            try { wave.StopRecording(); } catch { /* 麦克风已经停了或没开起来，停止失败忽略 */ }
            try { wave.Dispose(); } catch { /* 停止设备时抛异常也不影响松开对讲 */ }
        }

        var mac = _macIn;
        _macIn = null;
        try { mac?.Dispose(); } catch { /* mac 输入已释放时重复释放会抛，忽略 */ }

        lock (_carryGate)
        {
            _carry.Clear();
            _opusCarry.Clear();
        }
    }

    private void OnPcm16k(byte[] buffer, int count, int channels)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        Volatile.Write(ref _gotAudio, 1);

        lock (_carryGate)
        {
            if (channels <= 1)
            {
                FeedMono(buffer, count);
            }
            else
            {
                // 双声道按帧取 L/R 平均，混成单声道后再走 2:1 降采样
                var frames = count / 4;
                if (frames <= 0) return;
                var mono = new byte[frames * 2];
                for (var i = 0; i < frames; i++)
                {
                    var l = BitConverter.ToInt16(buffer, i * 4);
                    var r = BitConverter.ToInt16(buffer, i * 4 + 2);
                    var v = (short)((l + r) / 2);
                    mono[i * 2] = (byte)v;
                    mono[i * 2 + 1] = (byte)(v >> 8);
                }
                FeedMono(mono, mono.Length);
            }
        }
    }

    private void OnPcm48k(byte[] buffer, int count, int channels)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        Volatile.Write(ref _gotAudio, 1);

        lock (_carryGate)
        {
            var bytesPerFrame = 2 * channels;
            var frames = count / bytesPerFrame;
            if (frames <= 0) return;

            // 统一成 48k/16bit/双声道
            var stereo = new byte[frames * 4];
            for (var i = 0; i < frames; i++)
            {
                var l = BitConverter.ToInt16(buffer, i * bytesPerFrame);
                var r = channels > 1 ? BitConverter.ToInt16(buffer, i * bytesPerFrame + 2) : l;
                stereo[i * 4] = (byte)l;
                stereo[i * 4 + 1] = (byte)(l >> 8);
                stereo[i * 4 + 2] = (byte)r;
                stereo[i * 4 + 3] = (byte)(r >> 8);
            }
            for (var i = 0; i < stereo.Length; i++) _opusCarry.Add(stereo[i]);

            while (_opusCarry.Count >= OpusFrameBytes)
            {
                var chunk = new byte[OpusFrameBytes];
                _opusCarry.CopyTo(0, chunk, 0, OpusFrameBytes);
                _opusCarry.RemoveRange(0, OpusFrameBytes);

                var pcm = new short[OpusFrameBytes / 2];
                Buffer.BlockCopy(chunk, 0, pcm, 0, chunk.Length);
                var packet = new byte[4000];
                var n = _opusEncoder.Encode(pcm, 0, OpusSamples, packet, 0, packet.Length);
                if (n <= 0) continue;

                // 帧格式：[uint16 小端长度][Opus 包]
                var framed = new byte[2 + n];
                framed[0] = (byte)n;
                framed[1] = (byte)(n >> 8);
                Buffer.BlockCopy(packet, 0, framed, 2, n);
                _frames.Writer.TryWrite(framed);
            }
        }
    }

    private void FeedMono(byte[] buffer, int count)
    {
        for (var i = 0; i < count; i++) _carry.Add(buffer[i]);
        while (_carry.Count >= InputFrameBytes)
        {
            var chunk = new byte[InputFrameBytes];
            _carry.CopyTo(0, chunk, 0, InputFrameBytes);
            _carry.RemoveRange(0, InputFrameBytes);
            _frames.Writer.TryWrite(EncodeFrame(chunk));
        }
    }

    /// <summary>16k PCM16 → 8k（两点平均，顺便压一点高频）→ A-law。</summary>
    private static byte[] EncodeFrame(byte[] pcm16k)
    {
        var alaw = new byte[OutputFrameBytes];
        for (var i = 0; i < OutputFrameBytes; i++)
        {
            var a = BitConverter.ToInt16(pcm16k, i * 4);
            var b = BitConverter.ToInt16(pcm16k, i * 4 + 2);
            alaw[i] = ALaw.Encode((short)((a + b) / 2));
        }
        return alaw;
    }

    // ===== 上传 =====

    private async Task UploadAsync(CancellationToken ct)
    {
        try
        {
            var url = $"{_baseUrl}/api/xiaomi/speaker?src={Uri.EscapeDataString(_streamName)}&action=write";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new TalkFrameContent(_frames.Reader),
            };
            req.Headers.ExpectContinue = false;

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await ErrorTextAsync(resp, ct).ConfigureAwait(false);
                Fail("对讲中断：" + text);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户松开 / 停流：正常收尾
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _stopped) == 0)
                Fail("对讲中断：" + ex.GetBaseException().Message);
        }
    }

    private async Task StopSpeakerAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var url = $"{_baseUrl}/api/xiaomi/speaker?src={Uri.EscapeDataString(_streamName)}&action=stop";
            using var resp = await Http.PostAsync(url, null, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 画面源可能已经退出；拆会话不该影响界面
        }
    }

    private void Fail(string message)
    {
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        Stop();
        Failed?.Invoke(message);
    }

    private static async Task<string> ErrorTextAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        catch
        {
            // 读不到正文就退回状态码
        }
        return $"HTTP {(int)resp.StatusCode}";
    }

    /// <summary>把通道里的 40ms 帧持续写进请求体；请求体一断，画面源就收喇叭。</summary>
    private sealed class TalkFrameContent : HttpContent
    {
        private readonly ChannelReader<byte[]> _reader;

        public TalkFrameContent(ChannelReader<byte[]> reader)
        {
            _reader = reader;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            // 摄像头扬声器按 40ms 一帧消费；麦克风回调偶尔会成串到达，这里按节拍发，
            // 避免把几帧一口气灌进去被设备当成噪声。
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long sent = 0;
            await foreach (var frame in _reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var wait = sent * FrameMs - clock.ElapsedMilliseconds;
                if (wait > 1 && wait < FrameMs * 4)
                    await Task.Delay((int)wait, cancellationToken).ConfigureAwait(false);
                else if (wait < -FrameMs * 4)
                {
                    // 已经落后太多（界面卡顿/断点）：从现在重新对齐，不再补发旧音频
                    sent = 0;
                    clock.Restart();
                }

                await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                sent++;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

/// <summary>G.711 A-law 编码（摄像头扬声器认的 PCMA）。</summary>
internal static class ALaw
{
    private static readonly short[] SegEnd = { 0xFF, 0x1FF, 0x3FF, 0x7FF, 0xFFF, 0x1FFF, 0x3FFF, 0x7FFF };

    public static byte Encode(short pcm)
    {
        var mask = pcm >= 0 ? 0xD5 : 0x55;
        var value = pcm >= 0 ? pcm : -pcm - 1;
        if (value > 0x7FFF) value = 0x7FFF;

        var seg = 0;
        while (seg < SegEnd.Length && value > SegEnd[seg]) seg++;

        int aval;
        if (seg >= 8)
        {
            aval = 0x7F ^ mask;
        }
        else
        {
            aval = seg << 4;
            aval |= seg < 2 ? (value >> 4) & 0x0F : (value >> (seg + 3)) & 0x0F;
            aval ^= mask;
        }
        return (byte)aval;
    }
}
