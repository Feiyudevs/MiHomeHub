// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Roborock;

internal sealed class RoborockLocalException : Exception
{
    public RoborockLocalException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>一条收发记录（探针落盘用）：方向、原始十六进制、耗时。</summary>
internal sealed record RoborockTrace(string Direction, string Hex, long ElapsedMs);

/// <summary>
/// 石头本地客户端（TCP 58867）：握手协商 1.0 / L01，然后按 <c>{"id","method","params"}</c> 发 RPC。
/// <para>
/// 连接是每台设备一条、命令串行：设备固件对并发请求很敏感，而且响应只能靠请求 id 关联。
/// 握手先按云端 <c>pv</c> 提示的版本试，失败再换另一个；两代都失败才判离线。
/// </para>
/// <para>
/// 收包按字节流拼帧（协议层的 <see cref="RoborockProtocol.Parse"/> 会自己找版本串），
/// 所以半包、粘包、设备偶尔多塞的尾部字节都不会打断连接。
/// </para>
/// </summary>
internal sealed class RoborockLocalClient : IDisposable
{
    private const int ConnectTimeoutMs = 5000;
    private const int RequestTimeoutMs = 6000;

    private readonly string _ip;
    private readonly string _localKey;
    private TcpClient _tcp = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject?>> _pending = new();
    private readonly List<RoborockTrace> _trace = new();
    private readonly object _traceLock = new();
    private readonly long _startedAt = Environment.TickCount64;

    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private TaskCompletionSource<RoborockMessage>? _helloTcs;
    private string _version = RoborockProtocol.VersionV1;
    private int _connectNonce;
    private int _ackNonce;
    // 帧序号和设备固件里的随机号同一池子：握手固定用 1，普通请求不能从 1 开始数，
    // 否则会和握手帧撞号（部分固件按序号做防重放，撞号就直接丢包不回）
    private int _seq = Random.Shared.Next(100_000, 1_000_000);

    public RoborockLocalClient(string ip, string localKey, string pv)
    {
        _ip = ip;
        _localKey = localKey;
        PreferredVersion = pv == RoborockProtocol.VersionL01 ? RoborockProtocol.VersionL01 : RoborockProtocol.VersionV1;
    }

    /// <summary>云端 <c>pv</c> 给的协议版本提示：只影响先试哪一代，不影响结果。</summary>
    public string PreferredVersion { get; }

    /// <summary>本次会话实际协商成功的版本。</summary>
    public string Version => _version;

    public bool IsConnected => _stream != null && _readTask is { IsCompleted: false };

    public IReadOnlyList<RoborockTrace> Trace
    {
        get { lock (_traceLock) return _trace.ToArray(); }
    }

    /// <summary>读一次状态；返回 result 数组（<see cref="RoborockStatus"/> 负责解释）。</summary>
    public Task<JsonNode?> GetStatusAsync(CancellationToken ct) => SendAsync("get_status", null, ct);

    public Task<JsonNode?> StartAsync(CancellationToken ct) => SendAsync("app_start", null, ct);

    public Task<JsonNode?> PauseAsync(CancellationToken ct) => SendAsync("app_pause", null, ct);

    public Task<JsonNode?> ChargeAsync(CancellationToken ct) => SendAsync("app_charge", null, ct);

    public Task<JsonNode?> FindMeAsync(CancellationToken ct) => SendAsync("find_me", null, ct);

    // ---------- 能力表：这三条都是「读一次就够」的，由 Provider 缓存，不跟着每秒状态轮询 ----------

    /// <summary>能力位 / 固件版本（<c>feature_info</c>、<c>new_feature_info_str</c>）。老固件不支持会直接回错误。</summary>
    public Task<JsonNode?> GetInitStatusAsync(CancellationToken ct) => SendAsync("app_get_init_status", null, ct);

    /// <summary>耗材已用秒数（主刷 / 边刷 / 滤芯 / 传感器…）。</summary>
    public Task<JsonNode?> GetConsumableAsync(CancellationToken ct) => SendAsync("get_consumable", null, ct);

    /// <summary>勿扰时段：回包带 enabled 与起止时分。</summary>
    public Task<JsonNode?> GetDndTimerAsync(CancellationToken ct) => SendAsync("get_dnd_timer", null, ct);

    /// <summary>吸力档（<c>set_custom_mode</c>）：参数是单个原始码，不是对象。</summary>
    public Task<JsonNode?> SetFanPowerAsync(int value, CancellationToken ct) =>
        SendAsync("set_custom_mode", new JsonArray(value), ct);

    /// <summary>水量档（<c>set_water_box_custom_mode</c>）：200 关 / 201 低 / 202 中 / 203 高。</summary>
    public Task<JsonNode?> SetWaterBoxModeAsync(int value, CancellationToken ct) =>
        SendAsync("set_water_box_custom_mode", new JsonArray(value), ct);

    /// <summary>拖布模式（<c>set_mop_mode</c>）：300 标准 / 301 深度 / 303 深度+ / 304 快速。</summary>
    public Task<JsonNode?> SetMopModeAsync(int value, CancellationToken ct) =>
        SendAsync("set_mop_mode", new JsonArray(value), ct);

    /// <summary>开勿扰：四个参数按「起点时 / 起点分 / 终点时 / 终点分」排列，与官方 App 一致。</summary>
    public Task<JsonNode?> SetDndTimerAsync(int startHour, int startMinute, int endHour, int endMinute,
        CancellationToken ct) =>
        SendAsync("set_dnd_timer", new JsonArray(startHour, startMinute, endHour, endMinute), ct);

    /// <summary>关勿扰：命令本身不带参数，时段留在设备上，下次开启沿用。</summary>
    public Task<JsonNode?> CloseDndTimerAsync(CancellationToken ct) => SendAsync("close_dnd_timer", null, ct);

    /// <summary>
    /// 发一条 RPC。<c>result</c> 原样返回（<c>get_status</c> 是数组、动作类命令通常是 <c>ok</c>），
    /// 云端 / 设备给的 <c>error</c> 会转成一句可读的异常。
    /// </summary>
    public async Task<JsonNode?> SendAsync(string method, JsonArray? parameters, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureConnectedAsync(ct);

            var requestId = RoborockProtocol.NewRequestId();
            var timestamp = RoborockProtocol.Now();
            var payload = RoborockProtocol.BuildRequestPayload(requestId, method, parameters, timestamp);
            var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = tcs;
            try
            {
                await WriteFrameAsync(new RoborockMessage
                {
                    Version = _version,
                    Seq = NextSeq(),
                    // 与 python-roborock 的随机号池一致（10000–99999，L01 拿它当 nonce 派生 IV）
                    Random = Random.Shared.Next(10000, 100000),
                    Timestamp = timestamp,
                    Protocol = 4,   // GENERAL_REQUEST
                    Payload = payload,
                }, ct);

                var completed = await Task.WhenAny(tcs.Task, Task.Delay(RequestTimeoutMs, ct));
                if (completed != tcs.Task)
                {
                    throw new RoborockLocalException(
                        ct.IsCancellationRequested ? "已取消" : $"{method} 超时：{_ip} 没有回包");
                }

                var inner = await tcs.Task;
                if (inner?["error"] is JsonNode error)
                    throw new RoborockLocalException($"{method} 被设备拒绝：{error.ToJsonString()}");
                return inner?["result"];
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (IsConnected) return;
        DisposeConnection();
        // TcpClient 只能连一次：重连必须换新实例，旧的 socket 已在上面释放
        _tcp = new TcpClient();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeoutMs);
            await _tcp.Client.ConnectAsync(_ip, RoborockProtocol.Port, timeout.Token);
            _stream = _tcp.GetStream();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 外层取消（退出 / 切账号）不是设备问题，原样抛出让调用方按取消处理
            throw;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException
                                       or ArgumentException or NotSupportedException)
        {
            throw new RoborockLocalException(DescribeConnectError(_ip, RoborockProtocol.Port, ex), ex);
        }

        _cts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        await NegotiateAsync(ct);
    }

    /// <summary>握手：先试偏好版本，再试另一代。两代都不应答就断开，下一拍自动重连。</summary>
    private async Task NegotiateAsync(CancellationToken ct)
    {
        var attempts = PreferredVersion == RoborockProtocol.VersionL01
            ? new[] { RoborockProtocol.VersionL01, RoborockProtocol.VersionV1 }
            : new[] { RoborockProtocol.VersionV1, RoborockProtocol.VersionL01 };

        var errors = new List<string>();
        foreach (var version in attempts)
        {
            var nonce = Random.Shared.Next(10000, 32768);
            var tcs = new TaskCompletionSource<RoborockMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _helloTcs = tcs;
            try
            {
                await WriteFrameAsync(new RoborockMessage
                {
                    Version = version,
                    Seq = 1,
                    Random = nonce,
                    Timestamp = RoborockProtocol.Now(),
                    Protocol = 0,   // HELLO_REQUEST
                }, ct);

                var completed = await Task.WhenAny(tcs.Task, Task.Delay(RequestTimeoutMs, ct));
                if (completed != tcs.Task) throw new RoborockLocalException("握手无应答");
                var reply = await tcs.Task;
                if (reply.Protocol != 1) throw new RoborockLocalException($"握手回包协议号异常：{reply.Protocol}");

                _version = version;
                _connectNonce = nonce;
                _ackNonce = reply.Random;
                return;
            }
            catch (Exception ex) when (ex is RoborockLocalException or OperationCanceledException)
            {
                errors.Add($"{version}: {ex.Message}");
            }
            finally
            {
                _helloTcs = null;
            }
        }

        DisposeConnection();
        throw new RoborockLocalException($"握手失败（{string.Join("；", errors)}）");
    }

    private async Task WriteFrameAsync(RoborockMessage message, CancellationToken ct)
    {
        var stream = _stream ?? throw new RoborockLocalException("连接已断开");
        var frame = RoborockProtocol.BuildFrame(message, _localKey, _connectNonce, _ackNonce);
        var started = Environment.TickCount64;
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
        AddTrace(new RoborockTrace("→", Hex(frame), Environment.TickCount64 - started));
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = Array.Empty<byte>();
        var chunk = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var stream = _stream;
                if (stream == null) return;
                var read = await stream.ReadAsync(chunk, ct);
                if (read <= 0) break;
                // 原始包先记一份：解不开时探针里还能看到「设备到底回没回」，不用靠猜
                AddTrace(new RoborockTrace("←raw", Hex(chunk.AsSpan(0, read).ToArray()),
                    Environment.TickCount64 - _startedAt));

                var merged = new byte[buffer.Length + read];
                buffer.CopyTo(merged, 0);
                chunk.AsSpan(0, read).CopyTo(merged.AsSpan(buffer.Length));
                buffer = merged;

                var messages = RoborockProtocol.Parse(buffer, _localKey, _connectNonce, _ackNonce, out var consumed);
                // 收到字节却没解出帧：多半是密钥 / 代次对不上（探针里能直接看出来）
                if (messages.Count == 0 && buffer.Length > 0)
                    AddTrace(new RoborockTrace("←未出帧", Hex(buffer), 0));
                if (consumed > 0 && consumed <= buffer.Length)
                    buffer = buffer.AsSpan(consumed).ToArray();

                foreach (var message in messages) Dispatch(message);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                       or SocketException)
        {
            // 连接被设备 / 网络关掉：下面统一把等待中的请求判失败，下一拍重连
        }
        finally
        {
            FailAllPending("连接已断开");
        }
    }

    private void Dispatch(RoborockMessage message)
    {
        AddTrace(new RoborockTrace($"←p{message.Protocol}", Hex(RawPayload(message)), 0));

        if (message.Protocol == 1 && message.Payload.Length == 0)
        {
            _helloTcs?.TrySetResult(message);
            return;
        }
        // 只靠载荷认响应：部分固件把普通响应的协议号写成 1 / 其他值，但它们照样带 dps.102
        if (message.Payload.Length == 0) return;

        JsonObject? inner;
        try
        {
            var payload = JsonNode.Parse(Encoding.UTF8.GetString(message.Payload)) as JsonObject;
            inner = DataPoint(payload, "102");
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            AddTrace(new RoborockTrace("←载荷不是 JSON", ex.Message, 0));
            return;
        }
        if (inner == null)
        {
            AddTrace(new RoborockTrace("←没有 102 节点", Hex(message.Payload), 0));
            return;
        }
        if (inner?["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var requestId))
        {
            AddTrace(new RoborockTrace("←无请求号", Hex(message.Payload), 0));
            return;
        }
        if (_pending.TryRemove(requestId, out var tcs))
        {
            AddTrace(new RoborockTrace($"←匹配#{requestId}", Hex(message.Payload), 0));
            tcs.TrySetResult(inner);
            return;
        }
        // 请求已经超时 / 设备主动推送：只记一笔，别当作错误
        AddTrace(new RoborockTrace($"←未匹配#{requestId}", Hex(message.Payload), 0));
    }

    /// <summary>响应载荷是 <c>{"t":…,"dps":{"102":"{…}"}}</c>；个别固件把 102 直接写成对象。</summary>
    private static JsonObject? DataPoint(JsonObject? payload, string key)
    {
        if (payload?["dps"] is not JsonObject dps) return null;
        return dps[key] switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => JsonNode.Parse(text) as JsonObject,
            JsonObject obj => obj,
            _ => null,
        };
    }

    /// <summary>握手 / ping 帧没有载荷，只记录头，探针里能看清协商用了哪一代。</summary>
    private static byte[] RawPayload(RoborockMessage message) =>
        message.Payload.Length > 0 ? message.Payload : Encoding.ASCII.GetBytes($"proto={message.Protocol}");

    private int NextSeq() => Interlocked.Increment(ref _seq);

    private void AddTrace(RoborockTrace trace)
    {
        lock (_traceLock)
        {
            _trace.Add(trace);
            if (_trace.Count > 200) _trace.RemoveAt(0);
        }
    }

    private void FailAllPending(string reason)
    {
        foreach (var (_, tcs) in _pending)
            tcs.TrySetException(new RoborockLocalException(reason));
        _pending.Clear();
        _helloTcs?.TrySetException(new RoborockLocalException(reason));
    }

    /// <summary>
    /// 把连接失败翻成一句用户能看懂的话：超时是最常见的（设备休眠 / 换了 IP / 不在同一网段），
    /// .NET 超时只抛「The operation was canceled.」，原样展示等于没说。
    /// </summary>
    internal static string DescribeConnectError(string ip, int port, Exception ex)
    {
        if (ex is OperationCanceledException)
            return $"{ip}:{port} 无响应（等待 {ConnectTimeoutMs / 1000} 秒超时：设备可能休眠、换了 IP，或与电脑不在同一网段）";
        if (ex is SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"{ip}:{port} 拒绝连接（设备没开本地端口或地址已换给别的设备）",
                SocketError.TimedOut => $"{ip}:{port} 连接超时（设备可能休眠、换了 IP，或与电脑不在同一网段）",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable
                    => $"{ip} 网络不可达（确认电脑和扫地机在同一网段）",
                _ => $"连不上 {ip}:{port}（{socket.Message}）",
            };
        }
        return $"连不上 {ip}:{port}（{ex.Message}）";
    }

    private static string Hex(byte[] data) =>
        data.Length <= 512 ? Convert.ToHexString(data) : Convert.ToHexString(data.AsSpan(0, 512)) + "…";

    private void DisposeConnection()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* 已经取消 / 释放过：无事可做 */ }
        try { _stream?.Dispose(); }
        catch (IOException) { /* 连接已被设备关闭：释放失败不影响重连 */ }
        try { _tcp.Client.Dispose(); }
        catch (SocketException) { /* socket 已失效：同样忽略 */ }
        _stream = null;
        _cts?.Dispose();
        _cts = null;
        _readTask = null;
        _ackNonce = 0;
    }

    public void Dispose()
    {
        _gate.Wait(500);
        try
        {
            DisposeConnection();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
