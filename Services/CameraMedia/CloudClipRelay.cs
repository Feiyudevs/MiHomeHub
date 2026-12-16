// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 把一条云端录像用本机 HTTP 喂给现有解码器（<see cref="CameraVideoDecoder"/>）。
/// 只监听 127.0.0.1 的随机端口，不对外网开放；一次播放一个连接。
/// </summary>
public sealed class CloudClipRelay : IDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _serve;

    public string Url { get; private set; } = "";

    /// <summary>按段起播；返回解码器要连的地址。</summary>
    public string Start(CloudClip clip, int startSegment = 0) => Start(clip.BuildFile(startSegment));

    /// <summary>直接喂一份已经拼好的 fMP4（分组播放时每组自带初始化段）；返回解码器要连的地址。</summary>
    public string Start(byte[] bytes)
    {
        Stop();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Url = $"http://127.0.0.1:{port}/clip.mp4";
        _listener = listener;
        _cts = new CancellationTokenSource();
        _serve = Task.Run(() => ServeAsync(listener, bytes, _cts.Token));
        return Url;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { /* 已经停过：重复取消没有副作用 */ }
        try { _listener?.Stop(); } catch { /* 监听可能已被关闭，Stop 抛异常忽略 */ }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _serve = null;
        Url = "";
    }

    private static async Task ServeAsync(TcpListener listener, byte[] bytes, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(client, bytes, ct), ct);
        }
    }

    private static async Task HandleAsync(TcpClient client, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                await ReadHeadersAsync(stream, ct).ConfigureAwait(false);

                var header = "HTTP/1.1 200 OK\r\n" +
                             "Content-Type: video/mp4\r\n" +
                             $"Content-Length: {bytes.Length}\r\n" +
                             "Connection: close\r\n" +
                             "Cache-Control: no-store\r\n" +
                             "\r\n";
                var head = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(head, ct).ConfigureAwait(false);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 客户端中途关掉（暂停 / 关窗）很正常
        }
    }

    private static async Task ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[1];
        var matched = 0;
        var total = 0;
        while (total < 16 * 1024)
        {
            var n = await stream.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) break;
            total++;
            // 只认到 \r\n\r\n（请求头结束），后面的 body 一律不管
            matched = (matched, buf[0]) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0,
            };
            if (matched == 4) return;
        }
    }

    public void Dispose() => Stop();
}
