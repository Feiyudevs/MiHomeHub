// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Midea;

internal sealed class MideaProtocolException : Exception
{
    public MideaProtocolException(string message) : base(message) { }
}

/// <summary>一条请求 / 回包的原始记录，探针落盘用。</summary>
internal sealed record MideaTrace(string Phase, string Endpoint, string RequestHex, string? ResponseHex, long ElapsedMs);

/// <summary>
/// 美的单台设备的 TCP 会话（调研文档 2.3）：<b>同一时刻只允许一个控制连接</b>，
/// 所以一台设备一个客户端，所有请求串行，断了重连。
/// <para>
/// V2 直接发 5A5A 报文；V3 先做一次握手拿本地密钥（消耗云端 token / key），
/// 之后把同样的 5A5A 报文塞进 8370 加密包。V3 没有 token 时构造阶段就会失败，
/// 这是账号级约束，不是实现缺口。
/// </para>
/// </summary>
internal sealed class MideaClient : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly long _deviceId;
    private byte[] _buffer = Array.Empty<byte>();
    private byte[]? _localKey;
    private int _packetId;

    private MideaClient(TcpClient tcp, string ip, int port, long deviceId, int version)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _deviceId = deviceId;
        Version = version;
        Endpoint = $"{ip}:{port}";
    }

    public string Endpoint { get; }

    public int Version { get; }

    /// <summary>设备自报的协议版本（query-appliance 学到）；空调沿用 0，家电必须用它组帧。</summary>
    public byte ProtocolVersion { get; private set; }

    /// <summary>
    /// 发一次 query-appliance（0xA0）学设备协议版本：回包帧头第 8 字节就是它。
    /// 家电（洗衣机 / 干衣机 / 蒸烤箱）用错版本时设备会直接不理，所以连上后先学一次。
    /// </summary>
    public async Task LearnProtocolVersionAsync(byte deviceType, CancellationToken ct)
    {
        var frame = MideaFrame.Build(
            (MideaDeviceType)deviceType, MideaFrameType.QueryAppliance, new byte[19]);
        var reply = await SendFrameAsync(frame, "query-appliance", ct);
        if (MideaFrame.TryReadProtocolVersion(reply, out var version)) ProtocolVersion = version;
    }

    public MideaTrace? LastTrace { get; private set; }

    public static async Task<MideaClient> ConnectAsync(
        MideaScanResult device, byte[]? token, byte[]? cloudKey, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await tcp.ConnectAsync(device.Ip, device.Port, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                tcp.Dispose();
                throw new TimeoutException($"连接 {device.Ip}:{device.Port} 超时");
            }
            catch (SocketException ex)
            {
                tcp.Dispose();
                throw new MideaProtocolException($"连接 {device.Ip}:{device.Port} 失败：{ex.Message}");
            }
        }

        var client = new MideaClient(tcp, device.Ip, device.Port, device.DeviceId, device.Version);
        try
        {
            if (device.Version == 3) await client.HandshakeAsync(token, cloudKey, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>发一帧并等一帧回包；超时按 4 秒算（设备单连接、处理慢）。</summary>
    public async Task<byte[]> SendFrameAsync(byte[] frame, string phase, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var packet = MideaPacket.Encode(_deviceId, frame);
        if (Version == 3)
        {
            if (_localKey == null) throw new MideaProtocolException("V3 会话尚未握手");
            packet = MideaV3Packet.EncodeEncrypted(_localKey, NextPacketId(), packet);
        }

        byte[]? reply = null;
        try
        {
            await _stream.WriteAsync(packet, ct);
            var responsePacket = await ReadPacketAsync(ct);
            reply = DecodeToFrame(responsePacket);
            return reply;
        }
        finally
        {
            LastTrace = new MideaTrace(phase, Endpoint, MideaCrypto.ToHex(packet),
                reply == null ? null : MideaCrypto.ToHex(reply), started.ElapsedMilliseconds);
        }
    }

    /// <summary>握手：发 token，收 64 字节，用云端 key 推出本地密钥。</summary>
    private async Task HandshakeAsync(byte[]? token, byte[]? cloudKey, CancellationToken ct)
    {
        if (token == null || token.Length == 0 || cloudKey == null || cloudKey.Length == 0)
            throw new MideaProtocolException("V3 设备需要美居账号 token 才能控制");
        if (cloudKey.Length is not (16 or 32))
            throw new MideaProtocolException($"云端 key 长度异常：{cloudKey.Length}");

        var started = Stopwatch.StartNew();
        var request = MideaV3Packet.EncodeHandshake(NextPacketId(), token);
        await _stream.WriteAsync(request, ct);
        var response = await ReadPacketAsync(ct);

        if (!MideaV3Packet.TryDecodeHandshake(response, out var payload))
            throw new MideaProtocolException("V3 握手回包格式不对");

        if (!MideaV3Packet.TryDeriveLocalKey(cloudKey, payload, out var localKey))
            throw new MideaProtocolException("V3 握手校验失败：token / key 与设备不匹配");

        _localKey = localKey;
        LastTrace = new MideaTrace("handshake", Endpoint, MideaCrypto.ToHex(request),
            MideaCrypto.ToHex(response), started.ElapsedMilliseconds);
    }

    private byte[] DecodeToFrame(byte[] packet)
    {
        if (Version == 3)
        {
            if (_localKey == null || !MideaV3Packet.TryDecodeEncrypted(packet, _localKey, out var inner))
                throw new MideaProtocolException("V3 回包解密失败");
            packet = inner;
        }

        if (!MideaPacket.TryDecode(packet, out var frame))
            throw new MideaProtocolException("5A5A 回包签名校验失败");
        return frame;
    }

    /// <summary>按包头长度从流里凑一个完整包；多余的字节留到下一次。</summary>
    private async Task<byte[]> ReadPacketAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        while (true)
        {
            var needed = PacketLength(_buffer);
            if (needed > 0 && _buffer.Length >= needed)
            {
                var packet = _buffer[..needed];
                _buffer = _buffer[needed..];
                return packet;
            }

            var chunk = new byte[4096];
            int read;
            try { read = await _stream.ReadAsync(chunk, timeout.Token); }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("设备没有回包（4 秒）");
            }
            catch (IOException ex)
            {
                throw new MideaProtocolException($"读取回包失败：{ex.Message}");
            }

            if (read <= 0) throw new MideaProtocolException("设备关闭了连接");

            var merged = new byte[_buffer.Length + read];
            _buffer.CopyTo(merged, 0);
            chunk.AsSpan(0, read).CopyTo(merged.AsSpan(_buffer.Length));
            _buffer = merged;
        }
    }

    /// <summary>返回 0 表示头还不完整；-1 表示流里没有可识别的包头。</summary>
    private int PacketLength(byte[] buffer)
    {
        if (Version == 3)
        {
            if (buffer.Length < 8) return 0;
            if (buffer[0] != 0x83 || buffer[1] != 0x70) return -1;
            return BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2, 2)) + 8;
        }

        if (buffer.Length < 6) return 0;
        if (buffer[0] != 0x5A || buffer[1] != 0x5A) return -1;
        return BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2));
    }

    private int NextPacketId() => _packetId = (_packetId + 1) & 0xFFF;

    public void Dispose()
    {
        try { _stream.Dispose(); } catch (IOException) { }
        _tcp.Dispose();
    }
}
