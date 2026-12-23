// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraAudioReconnectTests
{
    [Fact]
    public async Task AudioResumesWithNewPayloadTypeAfterSourceDropsConnection()
    {
        using var server = new FakeAudioRtspServer();
        using var source = new CameraAudioSource();
        var payloads = 0;
        source.Pcm += _ => Interlocked.Increment(ref payloads);

        var streamName = "audio-reconnect-" + Guid.NewGuid().ToString("N");
        var error = "";
        var started = await Task.Run(() => source.Start(server.Url, streamName, out error));
        Assert.True(started, error);

        // 第一条连接：按 PCMA / 负载类型 8 收包
        await WaitUntil(() => Volatile.Read(ref payloads) >= 2, 4000);
        Assert.Equal(CameraAudioCodec.Pcma, source.Codec);

        // 画面源把连接掐掉，第二条连接换了编码与负载类型（PCMU / 0）
        server.DropFirstSession();
        await WaitUntil(() => server.Sessions >= 2, 5000);
        await WaitUntil(() => Volatile.Read(ref payloads) >= 5, 5000);
        Assert.True(source.IsRunning);
        Assert.Equal(CameraAudioCodec.Pcmu, source.Codec);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(30);
        }
        Assert.True(condition(), "等待条件超时");
    }

    /// <summary>只够 CameraAudioSource 用的最小 RTSP 音频服务：第一条连接发完几个包就断，第二条换负载类型继续发。</summary>
    private sealed class FakeAudioRtspServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ManualResetEventSlim _dropFirst = new(false);
        private readonly List<TcpClient> _clients = new();
        private int _sessions;

        public FakeAudioRtspServer()
        {
            _listener.Start();
            Url = $"rtsp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = AcceptLoop();
        }

        public string Url { get; }
        public int Sessions => Volatile.Read(ref _sessions);

        /// <summary>放行第一条连接：模拟画面源重开流时把旧音频连接掐掉。</summary>
        public void DropFirstSession() => _dropFirst.Set();

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    return;
                }

                var session = Interlocked.Increment(ref _sessions);
                lock (_clients) _clients.Add(client);
                _ = HandleAsync(client, session);
            }
        }

        private async Task HandleAsync(TcpClient client, int session)
        {
            try
            {
                using var stream = client.GetStream();
                var pending = new StringBuilder();
                var buffer = new byte[2048];
                while (!_cts.IsCancellationRequested)
                {
                    var head = await ReadRequestAsync(stream, pending, buffer, _cts.Token);
                    if (head == null) return;

                    if (head.StartsWith("DESCRIBE", StringComparison.Ordinal))
                    {
                        // 第一条连接 PCMA(8)，第二条 PCMU(0)：验证重连会按新 SDP 重新协商
                        var (sdp, pt) = session == 1
                            ? ("m=audio 0 RTP/AVP 8\r\na=rtpmap:8 PCMA/8000\r\na=control:trackID=1\r\n", 8)
                            : ("m=audio 0 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\na=control:trackID=1\r\n", 0);
                        var body = Encoding.ASCII.GetBytes("v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=fake\r\nt=0 0\r\n" + sdp);
                        var header = Encoding.ASCII.GetBytes(
                            $"RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Type: application/sdp\r\nContent-Length: {body.Length}\r\n\r\n");
                        await stream.WriteAsync(header, _cts.Token);
                        await stream.WriteAsync(body, _cts.Token);
                    }
                    else if (head.StartsWith("SETUP", StringComparison.Ordinal))
                    {
                        var resp = Encoding.ASCII.GetBytes(
                            "RTSP/1.0 200 OK\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\nSession: 12345678;timeout=60\r\n\r\n");
                        await stream.WriteAsync(resp, _cts.Token);
                    }
                    else if (head.StartsWith("PLAY", StringComparison.Ordinal))
                    {
                        var resp = Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 3\r\nSession: 12345678\r\n\r\n");
                        await stream.WriteAsync(resp, _cts.Token);
                        var payloadType = (byte)(session == 1 ? 8 : 0);
                        for (var i = 0; i < 3 && !_cts.IsCancellationRequested; i++)
                        {
                            await stream.WriteAsync(BuildPacket(payloadType, i), _cts.Token);
                            await Task.Delay(40, _cts.Token);
                        }
                        if (session == 1)
                        {
                            // 模拟画面源重开流后把旧的音频连接掐掉
                            await Task.Run(() => _dropFirst.Wait(4000, _cts.Token), _cts.Token);
                            client.Close();
                            return;
                        }
                    }
                }
            }
            catch
            {
                // 测试收尾时连接被关
            }
        }

        private static byte[] BuildPacket(byte payloadType, int sequence)
        {
            const int payloadLength = 160;
            var packet = new byte[4 + 12 + payloadLength];
            packet[0] = 0x24;
            packet[1] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)(12 + payloadLength));
            packet[4] = 0x80;
            packet[5] = (byte)payloadType;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), (ushort)sequence);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), (uint)(sequence * 160));
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), 0x11223344);
            packet.AsSpan(16, payloadLength).Fill(0xD5);
            return packet;
        }

        private static async Task<string?> ReadRequestAsync(NetworkStream stream, StringBuilder pending, byte[] buffer, CancellationToken token)
        {
            while (true)
            {
                var at = pending.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (at >= 0)
                {
                    var head = pending.ToString(0, at + 4);
                    pending.Remove(0, at + 4);
                    return head;
                }
                var n = await stream.ReadAsync(buffer, token);
                if (n <= 0) return null;
                pending.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }
        }

        public void Dispose()
        {
            _dropFirst.Set();
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* 已停 */ }
            lock (_clients)
            {
                foreach (var client in _clients) client.Close();
                _clients.Clear();
            }
            _cts.Dispose();
        }
    }
}