// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Haier;

/// <summary>
/// 海尔云 WebSocket 长连接网关（uws / gmsWS）：连接 → BoundDevs → 心跳 → BatchCmdReq，接收属性推送。
/// <para>
/// 对照 banto6/haier 的 <c>device_gateway.py</c>：每次重连都会换新的 agClientId（32 位 hex），
/// 下发命令必须用当前连接的 agClientId；服务端推送的 DigitalModel 是 base64(JSON) 里套 base64(zlib/gzip)。
/// 断线自动重连，只有连接就绪后才会接受指令。
/// </para>
/// </summary>
internal sealed class HaierGateway : IDisposable
{
    private readonly HaierCloudClient _client;
    private readonly Func<IReadOnlyList<string>> _deviceIds;
    private readonly Action<string, Dictionary<string, string>> _onAttributes;
    private readonly Action<string, bool> _onOnline;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _lock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private ClientWebSocket? _socket;
    private string _agClientId = "";
    private volatile bool _connected;

    public bool IsConnected => _connected;

    public HaierGateway(
        HaierCloudClient client,
        Func<IReadOnlyList<string>> deviceIds,
        Action<string, Dictionary<string, string>> onAttributes,
        Action<string, bool> onOnline)
    {
        _client = client;
        _deviceIds = deviceIds;
        _onAttributes = onAttributes;
        _onOnline = onOnline;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(() => LoopAsync(token));
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? socket = null;
            try
            {
                if (_client.NeedsRefresh())
                {
                    try { await _client.RefreshTokenAsync(force: false, ct); }
                    catch (HaierException) { /* 刷新失败仍用旧令牌试连，401 时再重登提示 */ }
                }

                var gateway = await _client.GetGatewayUrlAsync(ct);
                var agClientId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                var uri = $"{gateway}/userag?token={Uri.EscapeDataString(_client.Token)}&agClientId={agClientId}";

                socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.Zero;
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.ConnectAsync(new Uri(uri), connectCts.Token);
                }

                lock (_lock)
                {
                    _socket = socket;
                    _agClientId = agClientId;
                    _connected = true;
                }
                failures = 0;

                // 订阅这台账号下所有设备的上行推送
                var devs = new JsonArray();
                foreach (var id in _deviceIds()) devs.Add(id);
                var bound = new JsonObject
                {
                    ["agClientId"] = agClientId,
                    ["topic"] = "BoundDevs",
                    ["content"] = new JsonObject { ["devs"] = devs },
                };
                await SendTextAsync(bound.ToJsonString(), ct);

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var heartbeatTask = HeartbeatLoopAsync(agClientId, sessionCts.Token);
                try
                {
                    await ReceiveLoopAsync(socket, ct);
                }
                finally
                {
                    sessionCts.Cancel();
                    try { await heartbeatTask; } catch { /* 心跳任务随连接结束 */ }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                failures++;
                // 连不上 / 被踢：等一会儿换新 agClientId 重连
            }
            finally
            {
                _connected = false;
                lock (_lock)
                {
                    if (ReferenceEquals(_socket, socket)) _socket = null;
                }
                try { socket?.Dispose(); } catch { /* 连接清理 */ }
            }

            if (ct.IsCancellationRequested) break;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(failures <= 1 ? 5 : 15), ct);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct); }
                catch { /* 对端已关 */ }
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text) continue;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(message.ToArray());
            message.SetLength(0);
            try { HandleMessage(text); }
            catch { /* 单条推送解析失败跳过，不影响连接 */ }
        }
    }

    private void HandleMessage(string text)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(text) as JsonObject; }
        catch { return; }
        if (root == null) return;
        if (!string.Equals(AsString(root["topic"]), "GenMsgDown", StringComparison.OrdinalIgnoreCase)) return;
        if (root["content"] is not JsonObject content) return;
        var businType = AsString(content["businType"]);
        var dataRaw = AsString(content["data"]);
        if (dataRaw.Length == 0) return;
        byte[] dataBytes;
        try { dataBytes = Convert.FromBase64String(dataRaw); }
        catch { return; }

        if (string.Equals(businType, "DevOfflineNotify", StringComparison.OrdinalIgnoreCase)
            || string.Equals(businType, "DevOnlineNotify", StringComparison.OrdinalIgnoreCase))
        {
            JsonObject? info;
            try { info = JsonNode.Parse(Encoding.UTF8.GetString(dataBytes)) as JsonObject; }
            catch { return; }
            if (info == null) return;
            var online = businType.StartsWith("DevOnline", StringComparison.OrdinalIgnoreCase);
            foreach (var dev in AsArray(info["devs"]))
            {
                var id = AsString(dev);
                if (id.Length > 0) _onOnline(id, online);
            }
            return;
        }

        if (!string.Equals(businType, "DigitalModel", StringComparison.OrdinalIgnoreCase)) return;
        JsonObject? payload;
        try { payload = JsonNode.Parse(Encoding.UTF8.GetString(dataBytes)) as JsonObject; }
        catch { return; }
        if (payload == null) return;
        var deviceId = AsString(payload["dev"]);
        var argsRaw = AsString(payload["args"]);
        if (deviceId.Length == 0 || argsRaw.Length == 0) return;

        byte[] compressed;
        try { compressed = Convert.FromBase64String(argsRaw); }
        catch { return; }
        string argsText;
        try { argsText = Decompress(compressed); }
        catch { return; }
        JsonObject? args;
        try { args = JsonNode.Parse(argsText) as JsonObject; }
        catch { return; }
        if (args == null) return;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attr in AsArray(args["attributes"]))
        {
            if (attr is not JsonObject ao) continue;
            var name = AsString(ao["name"]);
            if (name.Length == 0) continue;
            if (!ao.ContainsKey("value")) continue;
            values[name] = AsString(ao["value"]);
        }
        if (values.Count > 0) _onAttributes(deviceId, values);
    }

    private static string Decompress(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
        {
            using var input = new MemoryStream(data);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return Encoding.UTF8.GetString(output.ToArray());
        }
        using var zInput = new MemoryStream(data);
        using var zlib = new ZLibStream(zInput, CompressionMode.Decompress);
        using var zOutput = new MemoryStream();
        zlib.CopyTo(zOutput);
        return Encoding.UTF8.GetString(zOutput.ToArray());
    }

    private async Task HeartbeatLoopAsync(string agClientId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                var sn = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                var beat = new JsonObject
                {
                    ["agClientId"] = agClientId,
                    ["topic"] = "HeartBeat",
                    ["content"] = new JsonObject { ["sn"] = sn, ["duration"] = 0 },
                };
                await SendTextAsync(beat.ToJsonString(), ct);
            }
        }
        catch (OperationCanceledException) { /* 连接结束 */ }
        catch
        {
            // 心跳发不出去说明连接已坏：关掉 socket 让收包循环退出并重连
            ClientWebSocket? socket;
            lock (_lock) socket = _socket;
            try { socket?.Abort(); } catch { /* 已断开 */ }
        }
    }

    /// <summary>下发一条属性命令（单个 deviceId 的 cmdArgs 字典）。</summary>
    public async Task SendCommandAsync(string deviceId, JsonObject cmdArgs, CancellationToken ct)
    {
        if (!_connected) throw new HaierException("海尔云连接未就绪，请稍后重试");
        string agClientId;
        lock (_lock) agClientId = _agClientId;
        if (agClientId.Length == 0) throw new HaierException("海尔云连接未就绪，请稍后重试");

        var trace = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sn = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var message = new JsonObject
        {
            ["agClientId"] = agClientId,
            ["topic"] = "BatchCmdReq",
            ["content"] = new JsonObject
            {
                ["trace"] = trace,
                ["sn"] = sn,
                ["data"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["sn"] = sn,
                        ["index"] = 0,
                        ["delaySeconds"] = 0,
                        ["subSn"] = sn + ":0",
                        ["deviceId"] = deviceId,
                        ["cmdArgs"] = cmdArgs.DeepClone(),
                    },
                },
            },
        };
        await SendTextAsync(message.ToJsonString(), ct);
    }

    private async Task SendTextAsync(string text, CancellationToken ct)
    {
        ClientWebSocket? socket;
        lock (_lock) socket = _socket;
        if (socket == null || socket.State != WebSocketState.Open)
            throw new HaierException("海尔云连接已断开");
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendGate.WaitAsync(ct);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            throw new HaierException("海尔云连接已断开", ex);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static IEnumerable<JsonNode?> AsArray(JsonNode? node)
    {
        if (node is JsonArray arr) return arr;
        if (node is JsonObject obj) return new JsonNode?[] { obj };
        return Array.Empty<JsonNode?>();
    }

    private static string AsString(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<long>(out var l)) return l.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.###");
            return v.ToJsonString().Trim('"');
        }
        return "";
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _agClientId = "";
        }
        _connected = false;
        try { cts?.Cancel(); } catch { /* 已释放 */ }
        ClientWebSocket? socket;
        lock (_lock)
        {
            socket = _socket;
            _socket = null;
        }
        try { socket?.Abort(); } catch { /* 已断开 */ }
        try { socket?.Dispose(); } catch { /* 已断开 */ }
        try { cts?.Dispose(); } catch { /* 已释放 */ }
    }
}