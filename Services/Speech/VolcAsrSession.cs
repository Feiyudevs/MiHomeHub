// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.Wave;

namespace MiHomeHub.Services.Speech;

/// <summary>语音识别起不来时抛它，文案直接给用户看。</summary>
public sealed class SpeechException(string message) : Exception(message);

/// <summary>
/// 一次「按住说话」：麦克风 16k/16bit/单声道 → 200ms 一包 → 豆包流式识别 2.0。
/// <para>
/// 生命周期：<see cref="StartAsync"/> 建连并发首包 → 采集线程持续送音频 →
/// <see cref="StopAsync"/> 停麦克风、发尾包、等服务端定句（最多 3 秒）。
/// 事件都在后台线程触发，界面侧自行切回 UI 线程。
/// </para>
/// </summary>
public sealed class VolcAsrSession : IDisposable
{
    private const int SampleRate = 16000;

    /// <summary>200ms 一包，官方推荐的双向流式分包。</summary>
    private const int ChunkBytes = SampleRate * 2 / 5;

    /// <summary>单次最长说 60 秒，再长就自动收尾。</summary>
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(60);

    /// <summary>全局只允许一路在听：两处界面同时按麦克风会把设备抢掉。</summary>
    private static int _active;

    private readonly SpeechConfig _config;
    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource<string?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private WaveInEvent? _mic;
    private CancellationTokenSource? _cts;
    private CancellationToken _token;
    private Channel<byte[]>? _audio;
    private Task? _sender;
    private Task? _receiver;
    private byte[] _carry = new byte[ChunkBytes * 2];
    private int _carryLength;
    private int _sequence = VolcAsrProtocol.FirstAudioSequence - 1;
    private string _definite = "";
    private string _partial = "";
    private bool _stopping;
    private bool _disposed;
    private int _completionRaised;

    public VolcAsrSession(SpeechConfig config) => _config = config;

    /// <summary>实时结果（已定句 + 未定句拼好的整句），界面用它替换输入框内容。</summary>
    public event Action<string>? PartialText;

    /// <summary>收尾：给最终文本，没听清给 null。只触发一次。</summary>
    public event Action<string?>? Completed;

    /// <summary>出错：鉴权、网络、麦克风、服务端，文案已转成人话。</summary>
    public event Action<string>? Failed;

    /// <summary>音量 0–1，给波形用。</summary>
    public event Action<float>? Level;

    public bool IsRunning { get; private set; }

    public async Task StartAsync()
    {
        if (IsRunning) return;
        if (!OperatingSystem.IsWindows())
            throw new SpeechException("语音输入目前只支持 Windows");
        if (!_config.IsConfigured)
            throw new SpeechException("语音识别还没配：设置 → AI → 语音识别里填 AppID 与 Access Token");
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new SpeechException("麦克风正在被另一处使用，先结束上一段");

        IsRunning = true;
        _cts = new CancellationTokenSource();
        _token = _cts.Token;
        _carryLength = 0;
        _audio = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

        try
        {
            ApplyHeaders();
            using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, connectTimeout.Token);
            await _ws.ConnectAsync(new Uri(_config.Url), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Release();
            throw new SpeechException("连接云识别超时，检查网络后再试");
        }
        catch (Exception ex)
        {
            Release();
            throw new SpeechException($"连不上云识别：{ex.Message}");
        }

        _receiver = Task.Run(ReceiveLoopAsync);
        await SendTextAsync(BuildStartRequest()).ConfigureAwait(false);
        StartMicrophone();
        _sender = Task.Run(SendAudioLoopAsync);
        _ = WatchdogAsync(_cts.Token);
    }

    /// <summary>停：不再采集，把尾包发出去，等服务端给最终结果。</summary>
    public async Task StopAsync()
    {
        if (!IsRunning || _stopping) return;
        _stopping = true;
        StopMicrophone();
        _audio?.Writer.TryComplete();

        try
        {
            if (_sender is not null) await _sender.ConfigureAwait(false);
            // 尾包：负数序列号 + 空 payload
            await SendAsync(VolcAsrProtocol.AudioPacket(++_sequence, ReadOnlySpan<byte>.Empty, isLast: true))
                .ConfigureAwait(false);

            var finished = await Task.WhenAny(_done.Task, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
            var text = finished == _done.Task ? _done.Task.Result : FullText();
            Complete(text);
        }
        catch (Exception ex)
        {
            Complete(FullText());
            Failed?.Invoke($"收尾失败：{ex.Message}");
        }
        finally
        {
            Release();
        }
    }

    /// <summary>直接丢掉这次识别，不触发 <see cref="Completed"/>。</summary>
    public void Abort()
    {
        if (_disposed) return;
        Release();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
        _ws.Dispose();
        _sendLock.Dispose();
    }

    private void ApplyHeaders()
    {
        var requestId = Guid.NewGuid().ToString();
        var options = _ws.Options;
        options.SetRequestHeader("X-Api-Resource-Id", _config.ResourceId);
        options.SetRequestHeader("X-Api-Request-Id", requestId);
        options.SetRequestHeader("X-Api-Connect-Id", requestId);
        options.SetRequestHeader("X-Api-Sequence", "-1");
        if (_config.AppId.Length > 0)
        {
            options.SetRequestHeader("X-Api-App-Key", _config.AppId);
            options.SetRequestHeader("X-Api-Access-Key", _config.Token);
        }
        else
        {
            options.SetRequestHeader("X-Api-Key", _config.Token);
        }
    }

    private string BuildStartRequest() => new JsonObject
    {
        ["user"] = new JsonObject { ["uid"] = VolcAsrProtocol.FreshUid() },
        ["audio"] = new JsonObject
        {
            ["format"] = "pcm",
            ["codec"] = "raw",
            ["rate"] = SampleRate,
            ["bits"] = 16,
            ["channel"] = 1,
        },
        ["request"] = new JsonObject
        {
            ["model_name"] = "bigmodel",
            ["enable_itn"] = true,
            ["enable_punc"] = true,
            ["enable_ddc"] = true,
            ["show_utterances"] = true,
            ["result_type"] = "full",
            ["enable_nonstream"] = false,
        },
    }.ToJsonString();

    private void StartMicrophone()
    {
        try
        {
            _mic = new WaveInEvent
            {
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 4,
            };
            _mic.DataAvailable += OnMicData;
            _mic.StartRecording();
        }
        catch (Exception ex)
        {
            StopMicrophone();
            Release();
            throw new SpeechException($"麦克风打不开：{ex.Message}");
        }
    }

    private void StopMicrophone()
    {
        var mic = _mic;
        _mic = null;
        if (mic is null) return;
        mic.DataAvailable -= OnMicData;
        try { mic.StopRecording(); } catch { /* 已经停了 */ }
        try { mic.Dispose(); } catch { /* 释放失败不影响收尾 */ }
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _audio is null) return;

        Append(e.Buffer, e.BytesRecorded);
        Level?.Invoke(ComputeLevel(e.Buffer, e.BytesRecorded));
    }

    /// <summary>攒够 200ms 就整包发出去：碎包会让服务端反复等，延迟也高。</summary>
    private void Append(byte[] buffer, int count)
    {
        if (_carryLength + count > _carry.Length)
            Array.Resize(ref _carry, Math.Max(_carry.Length * 2, _carryLength + count));

        Buffer.BlockCopy(buffer, 0, _carry, _carryLength, count);
        _carryLength += count;

        while (_carryLength >= ChunkBytes)
        {
            var chunk = new byte[ChunkBytes];
            Buffer.BlockCopy(_carry, 0, chunk, 0, ChunkBytes);
            _audio?.Writer.TryWrite(chunk);

            _carryLength -= ChunkBytes;
            Buffer.BlockCopy(_carry, ChunkBytes, _carry, 0, _carryLength);
        }
    }

    private static float ComputeLevel(byte[] buffer, int count)
    {
        double sum = 0;
        var samples = 0;
        for (var i = 0; i + 1 < count; i += 2)
        {
            var sample = (short)((buffer[i] & 0xFF) | (buffer[i + 1] << 8));
            sum += sample * (double)sample;
            samples++;
        }

        if (samples == 0) return 0;
        var rms = Math.Sqrt(sum / samples) / 32768.0;
        return (float)Math.Clamp(rms * 3.5, 0, 1);
    }

    private async Task SendAudioLoopAsync()
    {
        if (_audio is null) return;
        try
        {
            await foreach (var chunk in _audio.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await SendAsync(VolcAsrProtocol.AudioPacket(++_sequence, chunk, isLast: false)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 连接断了由接收侧统一报错
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var frame = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                frame.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;

                var payload = frame.ToArray();
                frame.SetLength(0);
                HandleFrame(payload);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动取消
        }
        catch (Exception ex)
        {
            if (!_done.Task.IsCompleted) Failed?.Invoke($"云识别连接中断：{ex.Message}");
        }
        finally
        {
            _done.TrySetResult(FullText());
        }
    }

    private void HandleFrame(byte[] data)
    {
        var frame = VolcAsrProtocol.Parse(data);
        if (frame is null) return;

        if (frame.Type == VolcAsrProtocol.TypeError)
        {
            _done.TrySetResult(FullText());
            Failed?.Invoke(FriendlyError(frame.ErrorCode, frame.ErrorMessage));
            _ = StopAfterErrorAsync();
            return;
        }
        if (frame.Type != VolcAsrProtocol.TypeServer || frame.Json is null) return;

        var result = frame.Json["result"] as JsonObject;
        var utterances = result?["utterances"] as JsonArray;
        if (utterances is not null)
        {
            var definite = new StringBuilder(_definite);
            var partial = new StringBuilder();
            foreach (var node in utterances)
            {
                if (node is not JsonObject utterance) continue;
                var text = utterance["text"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (utterance["definite"]?.GetValue<bool>() == true) definite.Append(text);
                else partial.Append(text);
            }

            _definite = definite.ToString();
            _partial = partial.ToString();
            PartialText?.Invoke(FullText());
        }
        else if (result?["text"]?.GetValue<string>() is { Length: > 0 } text)
        {
            _partial = text;
            PartialText?.Invoke(FullText());
        }

        if (!frame.IsLast) return;

        _done.TrySetResult(FullText());
        // 服务端说完了：发尾包之前先让 StopAsync 走完剩余流程
        if (!_stopping) _ = StopAsync();
    }

    private async Task StopAfterErrorAsync()
    {
        await Task.Delay(50).ConfigureAwait(false);
        Release();
    }

    private string FullText() => (_definite + _partial).Trim();

    private void Complete(string? text)
    {
        _done.TrySetResult(text);
        if (Interlocked.Exchange(ref _completionRaised, 1) != 0) return;
        Completed?.Invoke(string.IsNullOrWhiteSpace(text) ? null : text);
    }

    private static string FriendlyError(int code, string message) => code switch
    {
        45000001 => "识别参数有误（45000001）",
        45000002 => "没有收到有效音频（45000002）",
        45000081 => "音频包超时（45000081）",
        55000031 => "云识别忙，稍后再试",
        40000003 => "鉴权失败：检查 AppID 与 Access Token 是否匹配",
        _ => message.Length > 0 ? $"云识别错误 {code}：{message}" : $"云识别错误 {code}",
    };

    private async Task SendAsync(byte[] payload)
    {
        if (_ws.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, _token)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 发送失败不在这里炸：接收侧会拿到关闭原因
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private Task SendTextAsync(string json) => SendAsync(VolcAsrProtocol.FullClientRequest(json));

    private async Task WatchdogAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(MaxDuration, token).ConfigureAwait(false);
            await StopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private void Release()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
        StopMicrophone();
        _audio?.Writer.TryComplete();
        // 不等关闭握手：界面可能就在 UI 线程上收尾，握手会卡住整窗
        try { _ws.Abort(); } catch { /* 已经断了 */ }

        _cts?.Dispose();
        _cts = null;
        _token = CancellationToken.None;
        Interlocked.Exchange(ref _active, 0);
    }
}
