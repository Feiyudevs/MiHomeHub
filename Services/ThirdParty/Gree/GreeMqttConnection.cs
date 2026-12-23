// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>
/// 格力云 MQTT 最小客户端（MQTT 3.1.1 + TLS，端口 1984）。
/// <para>
/// 只做这台设备用得到的几件事：CONNECT / SUBSCRIBE / PUBLISH QoS1 / PINGREQ 与收包分发。
/// 对照 davo22/homeassistant-gree-cloud 的 <c>mqtt_client.py</c>：broker 用 Gree 自签证书，
/// 客户端不校验证书；用户名是 uid，密码是登录 token，clientId 形如 <c>app_&lt;16hex&gt;</c>。
/// </para>
/// </summary>
internal sealed class GreeMqttConnection : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string _password;
    private readonly string _clientId;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _gate = new();

    private TcpClient? _tcp;
    private SslStream? _stream;
    private CancellationTokenSource? _loopCts;
    private Task? _readTask;
    private Task? _pingTask;
    private int _nextPacketId;
    private volatile bool _connected;

    public event Action<string, string>? MessageReceived;
    public event Action? Disconnected;

    public bool IsConnected => _connected;

    public GreeMqttConnection(string host, int port, string username, string password)
    {
        _host = host;
        _port = port;
        _username = username;
        _password = password;
        _clientId = "app_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        await _connectGate.WaitAsync(ct);
        try
        {
            if (_connected && _stream != null) return;

            CloseCurrent();
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await tcp.ConnectAsync(_host, _port, connectCts.Token);

                var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                    (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _host,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    EnabledSslProtocols = SslProtocols.None,
                }, connectCts.Token);

                // MQTT 3.1.1 CONNECT：clean session + username + password，keepalive 60 秒
                var payload = new MemoryStream();
                WriteString(payload, _clientId);
                WriteString(payload, _username);
                WriteString(payload, _password);
                var variable = new MemoryStream();
                WriteString(variable, "MQTT");
                variable.WriteByte(0x04);   // protocol level 3.1.1
                variable.WriteByte(0xC2);   // clean session | username | password
                variable.WriteByte(0x00);
                variable.WriteByte(0x3C);   // keepalive = 60s
                var body = Concat(variable.ToArray(), payload.ToArray());
                var packet = BuildPacket(0x10, body);

                await ssl.WriteAsync(packet, connectCts.Token);
                await ssl.FlushAsync(connectCts.Token);

                var (type, _, ack) = await ReadPacketAsync(ssl, connectCts.Token);
                if (type != 0x20 || ack.Length < 2)
                    throw new GreeCloudException($"格力云 MQTT 握手失败（回包类型 0x{type:X2}）");
                if (ack[1] != 0)
                    throw new GreeCloudException($"格力云 MQTT 拒绝连接（返回码 {ack[1]}）");

                _tcp = tcp;
                _stream = ssl;
                _connected = true;
                _loopCts = new CancellationTokenSource();
                var token = _loopCts.Token;
                _readTask = Task.Run(() => ReadLoopAsync(ssl, token));
                _pingTask = Task.Run(() => PingLoopAsync(token));
            }
            catch
            {
                try { tcp.Close(); } catch { /* 建连失败直接丢弃，不影响重试 */ }
                throw;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task SubscribeAsync(IEnumerable<string> topics, CancellationToken ct)
    {
        var stream = _stream;
        if (!_connected || stream == null) throw new GreeCloudException("格力云 MQTT 尚未连接");
        var id = NextPacketId();
        var body = new MemoryStream();
        body.WriteByte((byte)(id >> 8));
        body.WriteByte((byte)id);
        foreach (var topic in topics)
        {
            WriteString(body, topic);
            body.WriteByte(1);   // QoS 1
        }
        await WriteRawAsync(BuildPacket(0x82, body.ToArray()), ct);
    }

    public async Task PublishAsync(string topic, string payload, CancellationToken ct)
    {
        if (!_connected) throw new GreeCloudException("格力云 MQTT 尚未连接");
        var id = NextPacketId();
        var body = new MemoryStream();
        WriteString(body, topic);
        body.WriteByte((byte)(id >> 8));
        body.WriteByte((byte)id);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        body.Write(payloadBytes, 0, payloadBytes.Length);
        // PUBLISH + QoS1
        await WriteRawAsync(BuildPacket(0x32, body.ToArray()), ct);
    }

    private async Task WriteRawAsync(byte[] packet, CancellationToken ct)
    {
        var stream = _stream;
        if (stream == null) throw new GreeCloudException("格力云 MQTT 尚未连接");
        try
        {
            await _writeGate.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(packet, ct);
                await stream.FlushAsync(ct);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            CloseCurrent();
            throw new GreeCloudException("格力云 MQTT 连接已断开", ex);
        }
    }

    private async Task ReadLoopAsync(SslStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (type, flags, body) = await ReadPacketAsync(stream, ct);
                var kind = type & 0xF0;
                if (kind == 0x30)
                {
                    // PUBLISH
                    var qos = (flags >> 1) & 0x03;
                    var pos = 0;
                    var topic = ReadString(body, ref pos, out var ok);
                    if (!ok) continue;
                    if (qos > 0)
                    {
                        if (pos + 2 > body.Length) continue;
                        var pid = (body[pos] << 8) | body[pos + 1];
                        pos += 2;
                        if (qos == 1)
                        {
                            var ack = new byte[] { 0x40, 0x02, (byte)(pid >> 8), (byte)pid };
                            try
                            {
                                await _writeGate.WaitAsync(ct);
                                try { await stream.WriteAsync(ack, ct); await stream.FlushAsync(ct); }
                                finally { _writeGate.Release(); }
                            }
                            catch { /* 回 PUBACK 失败不挡收包，连接随后会自然断开重连 */ }
                        }
                    }
                    var payload = Encoding.UTF8.GetString(body, pos, body.Length - pos);
                    try { MessageReceived?.Invoke(topic, payload); }
                    catch { /* 单条消息解析失败不影响后续消息 */ }
                }
                // PINGRESP / PUBACK / SUBACK 不需要处理
            }
        }
        catch (OperationCanceledException) { /* 主动断开 */ }
        catch
        {
            // 连接异常：走 finally 置断开并通知上层重连
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _connected = false;
                try { Disconnected?.Invoke(); }
                catch { /* 订阅方异常不影响连接清理 */ }
            }
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                if (!_connected) return;
                await WriteRawAsync(new byte[] { 0xC0, 0x00 }, ct);
            }
        }
        catch (OperationCanceledException) { /* 连接结束 */ }
        catch
        {
            // 心跳失败：关闭连接让读循环退出，上层重连
            CloseCurrent();
        }
    }

    public void CloseCurrent()
    {
        _connected = false;
        var cts = _loopCts;
        _loopCts = null;
        try { cts?.Cancel(); } catch { /* 已释放 */ }
        try { cts?.Dispose(); } catch { /* 已释放 */ }
        var stream = _stream;
        _stream = null;
        try { stream?.Dispose(); } catch { /* 已释放 */ }
        var tcp = _tcp;
        _tcp = null;
        try { tcp?.Close(); } catch { /* 已释放 */ }
    }

    private int NextPacketId()
    {
        var id = Interlocked.Increment(ref _nextPacketId) & 0xFFFF;
        if (id == 0) id = Interlocked.Increment(ref _nextPacketId) & 0xFFFF;
        return id;
    }

    private static byte[] BuildPacket(byte firstByte, byte[] body)
    {
        var output = new MemoryStream();
        output.WriteByte(firstByte);
        var len = body.Length;
        do
        {
            var digit = (byte)(len % 128);
            len /= 128;
            if (len > 0) digit |= 0x80;
            output.WriteByte(digit);
        } while (len > 0);
        output.Write(body, 0, body.Length);
        return output.ToArray();
    }

    private static async Task<(byte Type, byte Flags, byte[] Body)> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[1];
        await stream.ReadExactlyAsync(header, ct);
        var multiplier = 1;
        var remaining = 0;
        for (var i = 0; i < 4; i++)
        {
            var b = new byte[1];
            await stream.ReadExactlyAsync(b, ct);
            remaining += (b[0] & 0x7F) * multiplier;
            if ((b[0] & 0x80) == 0) break;
            multiplier *= 128;
        }
        var body = remaining > 0 ? new byte[remaining] : Array.Empty<byte>();
        if (remaining > 0) await stream.ReadExactlyAsync(body, ct);
        return ((byte)(header[0] >> 4), (byte)(header[0] & 0x0F), body);
    }

    private static void WriteString(Stream target, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        target.WriteByte((byte)(bytes.Length >> 8));
        target.WriteByte((byte)(bytes.Length & 0xFF));
        target.Write(bytes, 0, bytes.Length);
    }

    private static string ReadString(byte[] body, ref int pos, out bool ok)
    {
        ok = false;
        if (pos + 2 > body.Length) return "";
        var len = (body[pos] << 8) | body[pos + 1];
        pos += 2;
        if (pos + len > body.Length) return "";
        var text = Encoding.UTF8.GetString(body, pos, len);
        pos += len;
        ok = true;
        return text;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    public void Dispose()
    {
        CloseCurrent();
        _connectGate.Dispose();
        _writeGate.Dispose();
    }
}