// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>扫描到的一台格力设备（协议层事实，不含界面状态）。</summary>
internal sealed class GreeScanResult
{
    public required string Mac { get; init; }
    public required string Ip { get; init; }
    public int Port { get; init; } = 7000;
    public string Name { get; init; } = "";
    public string Brand { get; init; } = "";
    public string Model { get; init; } = "";
    public string Ver { get; init; } = "";
    public string Mid { get; init; } = "";
    public GreeCipherKind Cipher { get; init; } = GreeCipherKind.V1;
}

/// <summary>一台已绑定设备的会话：密钥来自 bindok，后续状态与命令都用它。</summary>
internal sealed class GreeEntry
{
    public required GreeScanResult Info { get; set; }
    public GreeCipherKind Cipher { get; set; } = GreeCipherKind.V1;
    public byte[] Key { get; set; } = GreeCipher.GenericKeyV1;
    public bool Bound { get; set; }
    public int Failures { get; set; }
    public long NextBindAtMs { get; set; }

    /// <summary>固件是否认 <c>Add0.5</c> 字段：老机型会整包拒，本轮会话内记住，之后不再带。</summary>
    public bool SupportsHalfDegree { get; set; } = true;

    /// <summary>单连接模块：同一台设备的请求必须排队，不能并发打。</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>轮询读在跑时的取消源：用户下发指令前先掐掉它，指令不用排在慢读后面。</summary>
    public CancellationTokenSource? PollReadCts { get; set; }
}

internal sealed class GreeProtocolException : Exception
{
    public GreeProtocolException(string message) : base(message) { }
}

/// <summary>一条请求 / 回包的原始记录，探针落盘用（hex + 端点 + 阶段）。</summary>
internal sealed record GreeTrace(
    string Phase, string Endpoint, string RequestHex, string? ResponseHex, long ElapsedMs);

/// <summary>
/// 格力局域网协议客户端：<b>一个 UDP socket 管全屋</b>，按 MAC 关联每台设备的会话。
/// <para>
/// 扫描与绑定用公共密钥；绑定成功后设备下发会话密钥，状态与命令换用会话密钥。
/// 加密代次不手填：先按扫描回包能解开的代次试，绑定失败再换另一代（v1 → v2 → v1 旧信封）。
/// </para>
/// <para>
/// 所有请求串行化到每台设备的 <see cref="GreeEntry.Gate"/>：格力的 Wi-Fi 模块是单连接低算力，
/// 并发打会把模块打掉线（调研文档 1.5 的抖动要求同样是为这个）。
/// </para>
/// </summary>
internal sealed class GreeClient : IDisposable
{
    private const int DefaultPort = 7000;

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveLoop;
    private readonly ConcurrentDictionary<string, GreeEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<GreeReply>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GreeTrace> _trace = new();
    private readonly object _traceLock = new();
    private readonly object _scanLock = new();
    private volatile bool _scanning;
    private List<GreeScanResult> _scanHits = new();

    private sealed record GreeReply(JsonObject Inner, GreeCipherKind Cipher, byte[] Key, string Hex);

    public GreeClient()
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        try { _udp.Client.ReceiveBufferSize = 64 * 1024; }
        catch (SocketException) { /* 缓冲区调不大不影响收包，失败用默认值 */ }
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public IReadOnlyList<GreeTrace> Trace
    {
        get { lock (_traceLock) return _trace.ToArray(); }
    }

    public GreeEntry GetOrAddEntry(GreeScanResult scan)
    {
        var entry = _entries.GetOrAdd(scan.Mac, _ => new GreeEntry { Info = scan });
        // IP 会变：每次扫描都以最新地址为准（调研文档：不要缓存 IP）
        entry.Info = scan;
        return entry;
    }

    /// <summary>扫描局域网。窗口内收到的全部设备按 MAC 去重返回。</summary>
    public async Task<IReadOnlyList<GreeScanResult>> ScanAsync(TimeSpan window, IReadOnlyList<string> extraHosts)
    {
        var hits = new ConcurrentDictionary<string, GreeScanResult>(StringComparer.OrdinalIgnoreCase);
        lock (_scanLock) _scanHits = new List<GreeScanResult>();
        _scanning = true;
        try
        {
            var request = Encoding.UTF8.GetBytes("{\"t\":\"scan\"}");
            foreach (var endpoint in ScanDestinations(extraHosts))
            {
                try
                {
                    await _udp.SendAsync(request, endpoint, _cts.Token);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // 单块网卡不可用（虚拟网卡 / 未连接）不影响其他网卡继续广播
                }
            }

            var deadline = DateTime.UtcNow + window;
            while (DateTime.UtcNow < deadline)
            {
                CollectScanHits(hits);
                await Task.Delay(100);
            }
            CollectScanHits(hits);
            return hits.Values.OrderBy(h => h.Ip, StringComparer.Ordinal).ToList();
        }
        finally
        {
            _scanning = false;
        }
    }

    /// <summary>把扫描窗口里收到的设备并进结果表（同一 MAC 只留最后一次，IP 以最新为准）。</summary>
    private void CollectScanHits(ConcurrentDictionary<string, GreeScanResult> hits)
    {
        lock (_scanLock)
        {
            foreach (var hit in _scanHits) hits[hit.Mac] = hit;
            _scanHits.Clear();
        }
    }

    /// <summary>绑定一台设备：成功后会话密钥就位。失败抛 <see cref="GreeProtocolException"/>。</summary>
    public async Task BindAsync(GreeEntry entry, int timeoutMs = 5000)
    {
        await entry.Gate.WaitAsync();
        try
        {
            var attempts = new (GreeCipherKind Kind, bool Legacy)[]
            {
                (entry.Cipher, false),
                (entry.Cipher == GreeCipherKind.V1 ? GreeCipherKind.V2 : GreeCipherKind.V1, false),
                (GreeCipherKind.V1, true),
            };

            Exception? last = null;
            foreach (var (kind, legacy) in attempts)
            {
                try
                {
                    var inner = new JsonObject
                    {
                        ["t"] = "bind",
                        ["mac"] = entry.Info.Mac,
                        ["uid"] = 0,
                    };
                    var reply = await RequestAsync(entry, inner, GreeCipher.GenericKey(kind), kind,
                        bindOrScan: true, timeoutMs, "bind");
                    if (!string.Equals(Str(reply.Inner["t"]), "bindok", StringComparison.OrdinalIgnoreCase))
                        throw new GreeProtocolException($"绑定回包类型异常：{Str(reply.Inner["t"])}");

                    var key = Str(reply.Inner["key"]);
                    if (key.Length is not (16 or 24 or 32))
                        throw new GreeProtocolException("绑定回包没有可用的会话密钥");

                    entry.Cipher = kind;
                    entry.Key = Encoding.UTF8.GetBytes(key);
                    entry.Bound = true;
                    entry.Failures = 0;
                    return;
                }
                catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
                {
                    last = ex;
                }
            }

            entry.Bound = false;
            throw new GreeProtocolException(
                $"绑定失败（已试两代加密）：{last?.Message ?? "无回包"}");
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>读一组状态字段；返回字段名 → 值（数字按 int/long/double 原样给）。</summary>
    public async Task<Dictionary<string, object?>> ReadStatusAsync(
        GreeEntry entry, IReadOnlyList<string> columns, int timeoutMs = 5000, CancellationToken ct = default)
    {
        await entry.Gate.WaitAsync(ct);
        try
        {
            EnsureBound(entry);
            var inner = new JsonObject
            {
                ["t"] = "status",
                ["mac"] = entry.Info.Mac,
                ["cols"] = new JsonArray(columns.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
            };
            var reply = await RequestAsync(entry, inner, entry.Key, entry.Cipher, bindOrScan: false,
                timeoutMs, "status", ct);
            var type = Str(reply.Inner["t"]);
            if (!string.Equals(type, "dat", StringComparison.OrdinalIgnoreCase))
                throw new GreeProtocolException($"状态回包类型异常：{type}");
            return ParsePairs(reply.Inner, "cols", "dat");
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>下发一组字段；设备回了 <c>res</c> 才算受理。</summary>
    public async Task<Dictionary<string, object?>> SendCommandAsync(
        GreeEntry entry, IReadOnlyList<string> options, IReadOnlyList<object> values, int timeoutMs = 5000)
    {
        // 正在跑的那次轮询读先让位：掐掉它立刻释放设备锁，点击不用排在慢读后面
        entry.PollReadCts?.Cancel();
        await entry.Gate.WaitAsync();
        try
        {
            EnsureBound(entry);
            var inner = new JsonObject
            {
                ["t"] = "cmd",
                ["mac"] = entry.Info.Mac,
                ["opt"] = new JsonArray(options.Select(o => (JsonNode?)JsonValue.Create(o)).ToArray()),
                ["p"] = new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
            };
            var reply = await RequestAsync(entry, inner, entry.Key, entry.Cipher, bindOrScan: false,
                timeoutMs, "cmd");
            var type = Str(reply.Inner["t"]);
            if (!string.Equals(type, "res", StringComparison.OrdinalIgnoreCase))
                throw new GreeProtocolException($"命令回包类型异常：{type}");
            var r = reply.Inner["r"];
            if (r is JsonValue rv && rv.TryGetValue<int>(out var code) && code != 200)
                throw new GreeProtocolException($"设备拒绝指令（r={code}）");
            return ParsePairs(reply.Inner, "opt", "val");
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private void EnsureBound(GreeEntry entry)
    {
        if (!entry.Bound)
            throw new GreeProtocolException("设备尚未绑定，先执行绑定");
    }

    /// <summary>发一条加密请求并等同一台设备的回包；超时抛 <see cref="TimeoutException"/>。</summary>
    // 下发等回包时取消源：只掐「读状态」这一次请求，不影响同一连接上后续命令
    private async Task<GreeReply> RequestAsync(
        GreeEntry entry, JsonObject inner, byte[] key, GreeCipherKind kind, bool bindOrScan,
        int timeoutMs, string phase, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<GreeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[entry.Info.Mac] = tcs;

        var (pack, tag) = GreeCipher.Encrypt(kind, key, inner.ToJsonString());
        var envelope = bindOrScan
            ? new JsonObject
            {
                ["cid"] = "app",
                ["i"] = 1,
                ["t"] = "pack",
                ["uid"] = 0,
                ["tcid"] = entry.Info.Mac,
                ["pack"] = pack,
            }
            : new JsonObject
            {
                ["cid"] = "app",
                ["i"] = 0,
                ["t"] = "pack",
                ["uid"] = 0,
                ["tcid"] = entry.Info.Mac,
                ["pack"] = pack,
            };
        if (tag != null) envelope["tag"] = tag;

        var json = envelope.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(json);
        var endpoint = new IPEndPoint(IPAddress.Parse(entry.Info.Ip), entry.Info.Port);
        var started = Environment.TickCount64;

        try
        {
            await _udp.SendAsync(bytes, endpoint, _cts.Token);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _pending.TryRemove(entry.Info.Mac, out _);
            throw new GreeProtocolException($"发送失败：{ex.Message}");
        }

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, ct));
        var elapsed = Environment.TickCount64 - started;
        if (completed != tcs.Task)
        {
            _pending.TryRemove(entry.Info.Mac, out _);
            AddTrace(new GreeTrace(phase, endpoint.ToString(), Hex(bytes), null, elapsed));
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new TimeoutException($"设备 {entry.Info.Ip} 未在 {timeoutMs / 1000} 秒内响应");
        }

        var reply = tcs.Task.Result;
        AddTrace(new GreeTrace(phase, endpoint.ToString(), Hex(bytes), reply.Hex, elapsed));
        return reply;
    }

    private void AddTrace(GreeTrace trace)
    {
        lock (_traceLock)
        {
            _trace.Add(trace);
            if (_trace.Count > 200) _trace.RemoveAt(0);
        }
    }

    private static string Hex(byte[] data) =>
        data.Length <= 2048
            ? Convert.ToHexString(data)
            : Convert.ToHexString(data.AsSpan(0, 2048)) + "…";

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // 网卡切换 / ICMP 端口不可达会抛到这里：socket 仍然可用，继续收下一包
                continue;
            }
            HandleDatagram(result.Buffer, result.RemoteEndPoint);
        }
    }

    private void HandleDatagram(byte[] data, IPEndPoint remote)
    {
        if (!TryDecode(data, remote, out var inner, out var usedCipher, out var usedKey, out var hex)) return;

        // 扫描回包：还没绑定，任何解开的设备信息都先收进候选表
        var mac = CanonicalMac(Str(inner["mac"]));
        if (mac.Length == 0) mac = CanonicalMac(Str(inner["cid"]));
        if (mac.Length == 0) return;

        if (_scanning && !_pending.ContainsKey(mac))
        {
            // 扫描窗口里也会飘进轮询的 dat/res：只把「发现类」回包当设备登记，
            // 否则会用一份空名字把已有设备信息覆盖掉
            var type = Str(inner["t"]);
            var isDiscovery = type.Length == 0
                || string.Equals(type, "dev", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "scan", StringComparison.OrdinalIgnoreCase);
            if (!isDiscovery)
            {
                if (_pending.TryRemove(mac, out var pendingReply))
                    pendingReply.TrySetResult(new GreeReply(inner, usedCipher, usedKey, hex));
                return;
            }

            var info = new GreeScanResult
            {
                Mac = mac,
                Ip = remote.Address.ToString(),
                Port = remote.Port > 0 ? remote.Port : DefaultPort,
                Name = Str(inner["name"]),
                Brand = Str(inner["brand"]),
                Model = Str(inner["model"]),
                Ver = Str(inner["ver"]),
                Mid = Str(inner["mid"]),
                Cipher = usedCipher,
            };
            lock (_scanLock) _scanHits.Add(info);
        }

        if (_pending.TryRemove(mac, out var tcs))
            tcs.TrySetResult(new GreeReply(inner, usedCipher, usedKey, hex));
    }

    /// <summary>
    /// 解密一段 <c>pack</c>：先试同一 IP 已绑定设备的会话密钥，再试两代公共密钥。
    /// 用哪一组解开就说明设备是哪一代加密，不需要信 <c>ver</c> 字段。
    /// </summary>
    private bool TryDecode(byte[] data, IPEndPoint remote, out JsonObject inner, out GreeCipherKind cipher,
        out byte[] key, out string hex)
    {
        inner = new JsonObject();
        cipher = GreeCipherKind.V1;
        key = GreeCipher.GenericKeyV1;
        hex = Hex(data);

        JsonObject? outer = null;
        try
        {
            outer = JsonNode.Parse(Encoding.UTF8.GetString(data).Trim('\0', ' ')) as JsonObject;
        }
        catch
        {
            // 端口上会有别的广播噪声：不是 JSON 直接丢
            return false;
        }
        if (outer == null) return false;

        var pack = Str(outer["pack"]);
        if (pack.Length == 0) return false;
        var tag = Str(outer["tag"]);

        var candidates = new List<(GreeCipherKind Kind, byte[] Key)>();
        // 同一网段里多台设备共用 socket：先按回包来源 IP 找已绑定会话，命中就不用逐个试密钥
        var remoteIp = remote.Address.ToString();
        foreach (var entry in _entries.Values.Where(e => e.Bound && e.Info.Ip == remoteIp))
            candidates.Add((entry.Cipher, entry.Key));
        foreach (var entry in _entries.Values.Where(e => e.Bound && e.Info.Ip != remoteIp).OrderBy(e => e.Cipher))
            candidates.Add((entry.Cipher, entry.Key));
        candidates.Add((GreeCipherKind.V1, GreeCipher.GenericKeyV1));
        candidates.Add((GreeCipherKind.V2, GreeCipher.GenericKeyV2));

        foreach (var (kind, candidateKey) in candidates)
        {
            var json = GreeCipher.Decrypt(kind, candidateKey, pack, tag);
            if (json == null) continue;
            try
            {
                if (JsonNode.Parse(json) is not JsonObject parsed) continue;
                inner = parsed;
                cipher = kind;
                key = candidateKey;
                return true;
            }
            catch
            {
                // 解出来不是合法 JSON：换下一组候选
            }
        }
        return false;
    }

    /// <summary>解析 {cols,dat} / {opt,val} 这种平行数组；数量对不上就整条丢弃。</summary>
    private static Dictionary<string, object?> ParsePairs(JsonObject inner, string namesKey, string valuesKey)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (inner[namesKey] is not JsonArray names || inner[valuesKey] is not JsonArray values) return result;
        var count = Math.Min(names.Count, values.Count);
        for (var i = 0; i < count; i++)
        {
            var name = Str(names[i]);
            if (name.Length == 0) continue;
            result[name] = ReadScalar(values[i]);
        }
        return result;
    }

    private static object? ReadScalar(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<bool>(out var b)) return b;
        if (value.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>MAC 规范成小写、不带分隔符：协议里 cid / tcid 都用这种写法。</summary>
    public static string CanonicalMac(string? value) =>
        string.IsNullOrEmpty(value)
            ? ""
            : value.Replace(":", "").Replace("-", "").Replace(".", "").ToLowerInvariant();

    /// <summary>扫描目标：全局广播 + 每块 IPv4 网卡的定向广播 + 用户手工填的 IP。</summary>
    private static IEnumerable<IPEndPoint> ScanDestinations(IReadOnlyList<string> extraHosts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<IPEndPoint>();

        void Add(string ip)
        {
            if (!IPAddress.TryParse(ip, out var address)) return;
            var key = address + ":" + DefaultPort;
            if (seen.Add(key)) list.Add(new IPEndPoint(address, DefaultPort));
        }

        Add("255.255.255.255");
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (unicast.IPv4Mask is not { } mask) continue;
                    var ip = unicast.Address.GetAddressBytes();
                    var m = mask.GetAddressBytes();
                    if (m.Length != 4) continue;
                    var broadcast = new byte[4];
                    var allZero = true;
                    for (var i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(ip[i] | (m[i] ^ 0xFF));
                        if (broadcast[i] != 0) allZero = false;
                    }
                    if (allZero) continue;
                    Add(new IPAddress(broadcast).ToString());
                }
            }
        }
        catch
        {
            // 拿不到网卡表（权限/驱动异常）时只保留全局广播，不影响已连通的网段
        }

        foreach (var host in extraHosts)
        {
            if (!string.IsNullOrWhiteSpace(host)) Add(host.Trim());
        }
        return list;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp.Dispose(); }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // 重复释放 / socket 已关：无事可做
        }
        try { _receiveLoop.Wait(1000); }
        catch (AggregateException) { /* 收包循环以取消退出，这里是正常的收尾异常 */ }
        foreach (var entry in _entries.Values) entry.Gate.Dispose();
        _cts.Dispose();
    }
}
