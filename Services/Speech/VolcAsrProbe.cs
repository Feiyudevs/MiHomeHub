// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Speech;

/// <summary>语音识别连通性测试结果：ok + 一句给人看的话（成功带耗时）。</summary>
public sealed record SpeechTestResult(bool Ok, string Message);

/// <summary>
/// 用设置页上的凭证走一遍真实握手：建连 → 首包 → 一小段静音 → 尾包，
/// 等服务端回一帧结果或错误。不碰麦克风，不影响正在进行的语音输入。
/// </summary>
public static class VolcAsrProbe
{
    /// <summary>静音 PCM 每包 200ms（16k / 16bit / 单声道），和会话的分包一致。</summary>
    private const int ChunkBytes = 16000 * 2 / 5;

    /// <summary>发 5 包（1 秒）静音就收尾，够服务端判完鉴权与开通状态。</summary>
    private const int SilenceChunks = 5;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(6);

    public static async Task<SpeechTestResult> TestAsync(SpeechConfig config, CancellationToken ct = default)
    {
        if (config is null || !config.IsConfigured)
            return new SpeechTestResult(false, "先填 Access Token");

        using var ws = new ClientWebSocket();
        VolcAsrProtocol.ApplyHeaders(ws, config);

        var watch = Stopwatch.StartNew();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await ws.ConnectAsync(new Uri(config.Url), connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SpeechTestResult(false, "连接超时，检查网络后再试");
        }
        catch (WebSocketException ex)
        {
            return new SpeechTestResult(false, DescribeConnectError(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SpeechTestResult(false, $"连不上云识别：{ex.Message}");
        }

        try
        {
            using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            replyCts.CancelAfter(ReplyTimeout);
            var token = replyCts.Token;

            await SendAsync(ws, VolcAsrProtocol.FullClientRequest(VolcAsrProtocol.BuildStartRequest()), token)
                .ConfigureAwait(false);

            var silence = new byte[ChunkBytes];
            var sequence = VolcAsrProtocol.FirstAudioSequence;
            for (var i = 0; i < SilenceChunks; i++)
            {
                await SendAsync(ws, VolcAsrProtocol.AudioPacket(sequence++, silence, isLast: false), token)
                    .ConfigureAwait(false);
            }
            await SendAsync(ws, VolcAsrProtocol.AudioPacket(sequence, ReadOnlySpan<byte>.Empty, isLast: true), token)
                .ConfigureAwait(false);

            var buffer = new byte[64 * 1024];
            using var frame = new MemoryStream();
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var reason = ws.CloseStatusDescription;
                    return new SpeechTestResult(false,
                        string.IsNullOrWhiteSpace(reason) ? "云识别提前关闭了连接" : $"云识别拒绝了连接：{reason}");
                }

                frame.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;

                var parsed = VolcAsrProtocol.Parse(frame.ToArray());
                frame.SetLength(0);
                if (parsed is null) continue;

                if (parsed.Type == VolcAsrProtocol.TypeError)
                    return new SpeechTestResult(false,
                        VolcAsrProtocol.FriendlyError(parsed.ErrorCode, parsed.ErrorMessage));

                if (parsed.Type != VolcAsrProtocol.TypeServer) continue;

                watch.Stop();
                return new SpeechTestResult(true, $"连接成功 · {FormatCost(watch.ElapsedMilliseconds)}");
            }

            return new SpeechTestResult(false, "云识别提前关闭了连接");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SpeechTestResult(false, "测试超时：服务端没有返回结果");
        }
        catch (WebSocketException ex)
        {
            return new SpeechTestResult(false, $"连接中断：{ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SpeechTestResult(false, $"测试失败：{ex.Message}");
        }
    }

    private static Task SendAsync(ClientWebSocket ws, byte[] payload, CancellationToken ct) =>
        ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, ct);

    private static string DescribeConnectError(WebSocketException ex)
    {
        var status = (ex.InnerException as HttpRequestException)?.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return "鉴权失败：检查 Access Token 是否正确";
        return status is { } code
            ? $"云识别拒绝连接（HTTP {(int)code}），检查凭证与引擎是否已开通"
            : $"连不上云识别：{ex.Message}";
    }

    private static string FormatCost(long ms) => ms >= 1000 ? $"{ms / 1000.0:0.0} s" : $"{ms} ms";
}