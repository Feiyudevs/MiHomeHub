// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>
/// 格力云会话：Gree+ 账号登录、设备清单、MQTT（协议 ≥ 3.2）与旧 TLS 网关（&lt; 3.2）两种云通道。
/// <para>
/// 把 davo22/homeassistant-gree-cloud 的云端能力收成一份无 UI 的实现：
/// 状态列沿用本机局域网那套字段，目标温度半度按云端字段组（SetTem / TemRec / Add0.5 / SetDeciTem）下发，
/// 下发顺序固定为「模式 → 温度 → 其他 → 电源」的云端要求（单条命令各发一次）。
/// </para>
/// </summary>
internal sealed class GreeCloudService : IDisposable
{
    private const int MqttPort = 1984;
    private const int CloudMinReadIntervalMs = 30_000;
    private const int RequestTimeoutMs = 10_000;
    private const int CommandAckTimeoutMs = 2_000;
    private const int GatewayChunkSize = 5;
    private const int GatewayCacheTtlMs = 300_000;

    // 云端状态请求的列：与参考实现的全部空调字段对齐，缺 HalfTemEn / SetDeciTem 时半度会丢
    private static readonly string[] StatusColumns =
    {
        "Pow", "Mod", "SetTem", "Add0.5", "TemRec", "SetDeciTem", "HalfTemEn", "TemUn",
        "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig", "TemSen",
    };

    private static readonly string[] GatewayProbeColumns = { "Pow", "Mod", "SetTem", "TemSen", "WdSpd" };

    private sealed class Runtime
    {
        public GreeCloudDeviceInfo Info = new();
        public string RawMac = "";
        public bool CloudOnline = true;
        public string ParentMac = "";
        public byte[] Key = Array.Empty<byte>();
        public GreeCipherKind CipherKind = GreeCipherKind.V1;
        public string Transport = "mqtt";   // "mqtt" / "gateway"
        public bool TriedOtherTransport;
        public string Addressing = "tcid";  // 子设备寻址：tcid / pack
        public string GatewayVariant = "unit";
        public int GatewayColsLimit;
        public bool GatewayWarm;
        public int Failures;
        public long LastReadMs;
        public long LastListSeenMs;
        public DeviceSnapshot? LastSnapshot;
        public TaskCompletionSource<JsonObject?>? Pending;
        public readonly Dictionary<string, object?> Raw = new(StringComparer.Ordinal);
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private readonly object _lock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _apiGate = new(1, 1);
    private readonly SemaphoreSlim _mqttGate = new(1, 1);
    private readonly SemaphoreSlim _gatewayGate = new(1, 1);
    private readonly Dictionary<string, Runtime> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (GreeCloudGatewayServer Server, long ExpiresMs)> _gatewayCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _subscribedParents = new(StringComparer.OrdinalIgnoreCase);

    private GreeCloudApi? _api;
    private GreeMqttConnection? _mqtt;
    private string _signature = "";
    private string _account = "";
    private string _password = "";
    private GreeCloudRegion _region = GreeCloudRegion.All[0];
    private volatile GreeCloudDeviceInfo[] _deviceInfos = Array.Empty<GreeCloudDeviceInfo>();

    public bool HasCredentials =>
        !string.IsNullOrEmpty(_account) && !string.IsNullOrEmpty(_password);

    public string Account => _account;
    public string RegionKey => _region.Key;

    /// <summary>同步凭据：账号 / 密码 / 区域变了就丢掉旧会话，按新账号重新登录。</summary>
    public void SyncCredentials()
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        var account = map.TryGetValue("cloud_account", out var a) ? a.Trim() : "";
        var password = map.TryGetValue("cloud_password", out var p) ? p : "";
        var region = GreeCloudRegion.Resolve(map.TryGetValue("cloud_region", out var r) ? r : null);
        var signature = $"{account}\n{password}\n{region.Key}";
        if (signature == _signature) return;

        lock (_lock)
        {
            if (signature == _signature) return;
            _signature = signature;
            _account = account;
            _password = password;
            _region = region;
            ResetSessionLocked();
        }
    }

    private void ResetSessionLocked()
    {
        foreach (var rt in _devices.Values)
        {
            try { rt.Pending?.TrySetCanceled(); } catch { /* 旧会话的等待方取消 */ }
        }
        _devices.Clear();
        _deviceInfos = Array.Empty<GreeCloudDeviceInfo>();
        _gatewayCache.Clear();
        _subscribedParents.Clear();
        var mqtt = _mqtt;
        _mqtt = null;
        try { mqtt?.Dispose(); } catch { /* 旧连接清理失败不影响重新登录 */ }
        var api = _api;
        _api = null;
        try { api?.Dispose(); } catch { /* 旧客户端清理失败不影响重新登录 */ }
    }

    /// <summary>刷新云端设备清单：登录（如需要）→ 家庭 → 设备 → 合并到运行时表。返回设备数。</summary>
    public async Task<int> RefreshAsync(CancellationToken ct)
    {
        SyncCredentials();
        if (!HasCredentials) return 0;

        await _refreshGate.WaitAsync(ct);
        try
        {
            var api = await EnsureApiAsync(ct);
            List<GreeCloudDeviceInfo> list;
            try
            {
                list = await api.GetAllDevicesAsync(ct);
            }
            catch (GreeCloudException) when (!ct.IsCancellationRequested)
            {
                // 登录态过期：重新登录后再取一次
                api = await EnsureApiAsync(ct, forceRelogin: true);
                list = await api.GetAllDevicesAsync(ct);
            }

            var now = Environment.TickCount64;
            var freshParents = new List<string>();
            lock (_lock)
            {
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var info in list)
                {
                    keep.Add(info.Mac);
                    if (!_devices.TryGetValue(info.Mac, out var rt))
                    {
                        rt = new Runtime
                        {
                            Info = info,
                            CloudOnline = info.Online,
                            Transport = UsesMqtt(info.Version) ? "mqtt" : "gateway",
                        };
                        _devices[info.Mac] = rt;
                    }
                    else
                    {
                        var keyChanged = rt.Info.Key != info.Key;
                        var wasOffline = !rt.CloudOnline;
                        rt.Info = info;
                        rt.CloudOnline = info.Online;
                        if (wasOffline && info.Online)
                        {
                            // 云端重新报在线：下一拍立刻回读一次
                            rt.Failures = 0;
                            Interlocked.Exchange(ref rt.LastReadMs, 0);
                        }
                        if (keyChanged)
                        {
                            rt.CipherKind = GreeCipherKind.V1;
                            rt.Raw.Clear();
                            rt.LastSnapshot = null;
                            rt.LastReadMs = 0;
                            rt.Transport = UsesMqtt(info.Version) ? "mqtt" : "gateway";
                            rt.TriedOtherTransport = false;
                            rt.Addressing = "tcid";
                            rt.GatewayVariant = "unit";
                        }
                    }
                    rt.RawMac = string.IsNullOrWhiteSpace(info.RawMac) ? info.Mac : info.RawMac;
                    rt.ParentMac = ResolveParentMac(info);
                    rt.Key = Encoding.ASCII.GetBytes(info.Key);
                    rt.LastListSeenMs = now;
                    freshParents.Add(rt.ParentMac);
                }
                foreach (var mac in _devices.Keys.Where(k => !keep.Contains(k)).ToList())
                {
                    if (_devices.Remove(mac, out var removed))
                        try { removed.Pending?.TrySetCanceled(); } catch { /* 列表刷新时取消等待 */ }
                }
                _deviceInfos = _devices.Values.Select(d => d.Info).ToArray();
            }

            // 已经连上 MQTT 的话，补订阅新出现的网关主题（主题共享同一 broker 连接）
            var conn = _mqtt;
            if (conn is { IsConnected: true } && freshParents.Count > 0)
                _ = SubscribeNewParentsAsync(conn, freshParents);

            return list.Count;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public IReadOnlyList<GreeCloudDeviceInfo> Devices => _deviceInfos;

    public bool Knows(string mac)
    {
        lock (_lock) return _devices.ContainsKey(GreeClient.CanonicalMac(mac));
    }

    /// <summary>云端读取状态：MQTT / 旧网关自动按协议版本选；失败一次尝试另一条通道。</summary>
    public async Task<DeviceSnapshot?> ReadAsync(string mac, CancellationToken ct)
    {
        var canonical = GreeClient.CanonicalMac(mac);
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(canonical, out rt);
        if (rt == null) return null;

        var now = Environment.TickCount64;
        if (!rt.CloudOnline)
        {
            // 云端清单里就是离线：不发请求，等下一轮清单刷新或状态推送
            Interlocked.Exchange(ref rt.LastReadMs, now);
            return new DeviceSnapshot { Online = false };
        }
        if (now - Interlocked.Read(ref rt.LastReadMs) < CloudMinReadIntervalMs && rt.LastSnapshot != null)
            return rt.LastSnapshot;
        if (rt.Failures >= 2 && now - Interlocked.Read(ref rt.LastReadMs) < 120_000)
            return rt.LastSnapshot ?? new DeviceSnapshot { Online = false };

        if (!await rt.Gate.WaitAsync(2500, ct)) return rt.LastSnapshot ?? new DeviceSnapshot { Online = false };
        try
        {
            now = Environment.TickCount64;
            if (now - Interlocked.Read(ref rt.LastReadMs) < CloudMinReadIntervalMs && rt.LastSnapshot != null)
                return rt.LastSnapshot;
            if (rt.Failures >= 2 && now - Interlocked.Read(ref rt.LastReadMs) < 120_000)
                return rt.LastSnapshot ?? new DeviceSnapshot { Online = false };

            try
            {
                var values = await RequestStatusWithFallbackAsync(rt, ct);
                rt.Failures = 0;
                rt.CloudOnline = true;
                ApplyValues(rt, values);
                var snapshot = BuildSnapshot(rt);
                rt.LastSnapshot = snapshot;
                Interlocked.Exchange(ref rt.LastReadMs, now);
                return snapshot;
            }
            catch (Exception ex) when ((ex is TimeoutException or GreeCloudException or IOException or SocketException)
                                           && !ct.IsCancellationRequested)
            {
                rt.Failures++;
                if (rt.Failures >= 2)
                {
                    var offline = new DeviceSnapshot { Online = false };
                    rt.LastSnapshot = offline;
                    Interlocked.Exchange(ref rt.LastReadMs, now);
                    return offline;
                }
                return rt.LastSnapshot ?? new DeviceSnapshot { Online = false };
            }
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    /// <summary>云端下发命令：按参考实现的顺序逐条发送（模式 → 温度 → 其他 → 电源）。</summary>
    public async Task WriteAsync(string mac, ThirdPartyCommand command, CancellationToken ct)
    {
        var canonical = GreeClient.CanonicalMac(mac);
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(canonical, out rt);
        if (rt == null) throw new GreeCloudException($"未知的格力云设备：{mac}");

        await rt.Gate.WaitAsync(ct);
        try
        {
            var (opt, p) = BuildCommand(rt, command);
            if (opt.Length == 0) throw new GreeCloudException($"不支持的命令：{command.Kind}");
            await SendCommandWithFallbackAsync(rt, opt, p, command.Kind, ct);
            ApplyOptimistic(rt, command);
            Interlocked.Exchange(ref rt.LastReadMs, 0);   // 下一次轮询立刻回读
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    private static (string[] Opt, object[] P) BuildCommand(Runtime rt, ThirdPartyCommand command)
    {
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
                return (new[] { "Pow" }, new object[] { command.Value >= 0.5 ? 1 : 0 });

            case ThirdPartyCommandKind.Mode:
                return (new[] { "Mod" }, new object[] { (int)Math.Round(command.Value) });

            case ThirdPartyCommandKind.TargetTemp:
            {
                var clamped = Math.Clamp(command.Value, 16, 30);
                var whole = (int)Math.Floor(clamped);
                var half = clamped - whole >= 0.5 ? 1 : 0;
                if (RawInt(rt.Raw, "HalfTemEn") == 1)
                {
                    // 云端半度：四个字段必须同一条命令带齐
                    return (new[] { "SetTem", "TemRec", "Add0.5", "SetDeciTem" },
                        new object[] { whole, half, half, (int)Math.Round(clamped * 10) });
                }
                if (rt.Raw.ContainsKey("SetDeciTem"))
                {
                    // 风管机线控器等：HalfTemEn=0 也按 SetDeciTem 取值，必须与 SetTem 同步，否则被忽略
                    return (new[] { "SetTem", "SetDeciTem" },
                        new object[] { whole, (int)Math.Truncate(clamped) * 10 });
                }
                return (new[] { "SetTem", "Add0.5" }, new object[] { whole, half });
            }

            case ThirdPartyCommandKind.FanLevel:
                return (new[] { "WdSpd", "Quiet", "Tur" },
                    new object[] { (int)Math.Clamp(command.Value, 0, 5), 0, 0 });

            default:
                return (Array.Empty<string>(), Array.Empty<object>());
        }
    }

    private async Task<Dictionary<string, object?>> RequestStatusWithFallbackAsync(Runtime rt, CancellationToken ct)
    {
        try
        {
            return await RequestStatusOnTransportAsync(rt, ct);
        }
        catch (Exception ex) when ((ex is TimeoutException or GreeCloudException or IOException or SocketException)
                                       && !rt.TriedOtherTransport && !ct.IsCancellationRequested)
        {
            // 版本串不代表真实通道时（旧商用控制器 / 云记录版本缺失），换另一条再试一次并记住
            rt.TriedOtherTransport = true;
            rt.Transport = rt.Transport == "gateway" ? "mqtt" : "gateway";
            rt.Addressing = "tcid";
            rt.GatewayVariant = "unit";
            return await RequestStatusOnTransportAsync(rt, ct);
        }
    }

    private async Task<Dictionary<string, object?>> RequestStatusOnTransportAsync(Runtime rt, CancellationToken ct)
    {
        if (rt.Transport == "gateway")
        {
            var data = await GatewayStatusAsync(rt, StatusColumns, ct);
            if (data.Count == 0) throw new TimeoutException("格力云网关没有返回状态");
            return data;
        }

        var command = new JsonObject { ["t"] = "status", ["cols"] = StringArray(StatusColumns) };
        var reply = await MqttRequestWithAddressingAsync(rt, command, RequestTimeoutMs, ct);
        var decoded = DecodeStatusReply(reply);
        if (decoded == null || decoded.Count == 0) throw new TimeoutException("格力云设备没有返回状态");
        return decoded;
    }

    private async Task SendCommandWithFallbackAsync(
        Runtime rt, string[] opt, object[] p, ThirdPartyCommandKind kind, CancellationToken ct)
    {
        var command = new JsonObject
        {
            ["t"] = "cmd",
            ["opt"] = StringArray(opt),
            ["p"] = ObjectArray(p),
        };

        async Task SendOnCurrentAsync()
        {
            if (rt.Transport == "gateway")
            {
                // 网关回包即确认：失败抛错，上层按需要换通道
                await GatewayRequestWithAddressingAsync(rt, command, RequestTimeoutMs, ct);
                return;
            }
            try
            {
                await MqttRequestWithAddressingAsync(rt, command, CommandAckTimeoutMs, ct);
            }
            catch (TimeoutException)
            {
                // 部分模块执行命令但不回 ack：2 秒没回执按成功处理
            }
        }

        try
        {
            await SendOnCurrentAsync();
        }
        catch (Exception ex) when ((ex is TimeoutException or GreeCloudException or IOException or SocketException)
                                       && !rt.TriedOtherTransport && !ct.IsCancellationRequested)
        {
            rt.TriedOtherTransport = true;
            rt.Transport = rt.Transport == "gateway" ? "mqtt" : "gateway";
            rt.Addressing = "tcid";
            rt.GatewayVariant = "unit";
            try
            {
                await SendOnCurrentAsync();
            }
            catch (TimeoutException) when (kind == ThirdPartyCommandKind.Power)
            {
                // 换通道后仍无 ack：电源按已受理处理，与前一条通道的容忍口径一致
            }
        }
    }

    private async Task<JsonObject?> MqttRequestWithAddressingAsync(
        Runtime rt, JsonObject command, int timeoutMs, CancellationToken ct)
    {
        try
        {
            return await MqttRequestAsync(rt, command, timeoutMs, ct);
        }
        catch (TimeoutException) when (rt.ParentMac != rt.Info.Mac)
        {
            // 子设备（商用多联机）：tcid 寻址不回应时改「包里带 mac、信封发母机」再试一次并记住
            var other = rt.Addressing == "tcid" ? "pack" : "tcid";
            var reply = await MqttRequestAsync(rt, command, timeoutMs, ct, other);
            rt.Addressing = other;
            return reply;
        }
    }

    private async Task<JsonObject?> MqttRequestAsync(
        Runtime rt, JsonObject command, int timeoutMs, CancellationToken ct, string? addressing = null)
    {
        addressing ??= rt.Addressing;
        JsonObject inner;
        string tcid;
        if (rt.ParentMac != rt.Info.Mac && addressing == "pack")
        {
            inner = (JsonObject)command.DeepClone();
            inner["mac"] = rt.Info.Mac;
            tcid = rt.ParentMac;
        }
        else
        {
            inner = (JsonObject)command.DeepClone();
            tcid = rt.Info.Mac;
        }

        var conn = await EnsureMqttAsync(ct);
        var (pack, tag) = GreeCipher.Encrypt(rt.CipherKind, rt.Key, inner.ToJsonString());
        var outer = new JsonObject
        {
            ["cid"] = RandomNumberGenerator.GetInt32(1000000000, int.MaxValue).ToString(),
            ["i"] = 0,
            ["pack"] = pack,
            ["t"] = "pack",
            ["tcid"] = tcid,
            ["uid"] = _api?.UserId ?? 0,
        };
        if (!string.IsNullOrEmpty(tag)) outer["tag"] = tag;

        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (rt) rt.Pending = tcs;
        try
        {
            await conn.PublishAsync($"request/{rt.ParentMac}", outer.ToJsonString(), ct);
            var reply = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);
            return reply;
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("格力云设备未在超时内回包");
        }
        finally
        {
            lock (rt)
            {
                if (ReferenceEquals(rt.Pending, tcs)) rt.Pending = null;
            }
        }
    }

    private async Task<GreeMqttConnection> EnsureMqttAsync(CancellationToken ct)
    {
        var existing = _mqtt;
        if (existing is { IsConnected: true })
        {
            await SubscribeMissingParentsAsync(existing, ct);
            return existing;
        }

        await _mqttGate.WaitAsync(ct);
        try
        {
            if (_mqtt is { IsConnected: true }) return _mqtt;
            var api = await EnsureApiAsync(ct);
            var conn = new GreeMqttConnection(_region.MqttHost, MqttPort, api.UserId.ToString(), api.Token);
            conn.MessageReceived += OnMqttMessage;
            conn.Disconnected += () => { lock (_lock) _subscribedParents.Clear(); };
            try
            {
                await conn.ConnectAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                conn.Dispose();
                throw new GreeCloudException($"连接格力云消息服务失败：{ex.Message}", ex);
            }
            _mqtt = conn;
            lock (_lock) _subscribedParents.Clear();
            await SubscribeMissingParentsAsync(conn, ct);
            return conn;
        }
        finally
        {
            _mqttGate.Release();
        }
    }

    private async Task SubscribeMissingParentsAsync(GreeMqttConnection conn, CancellationToken ct)
    {
        List<string> parents;
        lock (_lock) parents = _devices.Values.Select(d => d.ParentMac).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await SubscribeNewParentsAsync(conn, parents, ct);
    }

    private async Task SubscribeNewParentsAsync(GreeMqttConnection conn, IEnumerable<string> parents, CancellationToken ct = default)
    {
        var missing = new List<string>();
        lock (_lock)
        {
            foreach (var parent in parents)
                if (!string.IsNullOrEmpty(parent) && !_subscribedParents.Contains(parent) && _subscribedParents.Add(parent))
                    missing.Add(parent);
        }
        foreach (var parent in missing)
        {
            try
            {
                await conn.SubscribeAsync(new[]
                {
                    $"response/{parent}/#",
                    $"status/{parent}/#",
                    $"connect/{parent}",
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock) _subscribedParents.Remove(parent);
                if (ct.IsCancellationRequested) return;
            }
        }
    }

    private void OnMqttMessage(string topic, string payload)
    {
        var isResponse = topic.StartsWith("response/", StringComparison.OrdinalIgnoreCase);
        var isStatus = topic.StartsWith("status/", StringComparison.OrdinalIgnoreCase);
        if (!isResponse && !isStatus) return;

        JsonObject? outer;
        try { outer = JsonNode.Parse(payload) as JsonObject; }
        catch { return; }
        if (outer == null) return;
        var pack = AsString(outer["pack"]);
        if (pack.Length == 0) return;
        var tag = AsString(outer["tag"]);

        List<Runtime> candidates;
        lock (_lock)
        {
            candidates = _devices.Values
                .Where(d => topic.Contains(d.ParentMac, StringComparison.OrdinalIgnoreCase)
                            || topic.Contains(d.Info.Mac, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (candidates.Count == 0) return;

        var consumed = false;
        foreach (var rt in candidates)
        {
            var inner = TryDecrypt(rt, pack, tag);
            if (inner == null) continue;
            consumed = true;
            if (IsReplyForOtherUnit(rt, inner)) continue;

            if (isResponse)
            {
                lock (rt)
                {
                    var pending = rt.Pending;
                    if (pending != null && !pending.Task.IsCompleted)
                        pending.TrySetResult(inner);
                }
                continue;
            }

            // 状态推送：合并到原始字段并刷新缓存快照，下一拍（或卡片刷新）直接读到新值
            var data = DecodeStatusReply(inner);
            if (data is { Count: > 0 })
            {
                lock (rt)
                {
                    rt.CloudOnline = true;
                    rt.Failures = 0;
                    ApplyValues(rt, data);
                    rt.LastSnapshot = BuildSnapshot(rt);
                    Interlocked.Exchange(ref rt.LastReadMs, Environment.TickCount64);
                }
            }
        }
        _ = consumed;
    }

    /// <summary>多台内机共用母机主题时，回包带了别的子机编号就跳过。</summary>
    private bool IsReplyForOtherUnit(Runtime rt, JsonObject pack)
    {
        var cid = AsString(pack["cid"]);
        if (cid.Equals(rt.Info.Mac, StringComparison.OrdinalIgnoreCase)
            || cid.Equals(rt.ParentMac, StringComparison.OrdinalIgnoreCase))
            return false;
        List<string> siblings;
        lock (_lock)
        {
            siblings = _devices.Values
                .Where(d => d.ParentMac.Equals(rt.ParentMac, StringComparison.OrdinalIgnoreCase)
                            && d.Info.Mac != rt.Info.Mac)
                .Select(d => d.Info.Mac)
                .ToList();
        }
        if (siblings.Count == 0) return false;
        foreach (var key in new[] { "sub", "mac" })
        {
            var unit = AsString(pack[key]);
            if (unit.Length > 0 && siblings.Any(s => s.Equals(unit, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>设备密钥默认 V1（ECB）；解不开时试 V2（GCM）并记住，兼容两代模块。</summary>
    private static JsonObject? TryDecrypt(Runtime rt, string pack, string? tag)
    {
        var order = rt.CipherKind == GreeCipherKind.V1
            ? new[] { GreeCipherKind.V1, GreeCipherKind.V2 }
            : new[] { GreeCipherKind.V2, GreeCipherKind.V1 };
        foreach (var kind in order)
        {
            var json = GreeCipher.Decrypt(kind, rt.Key, pack, tag);
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                if (JsonNode.Parse(json) is JsonObject obj)
                {
                    rt.CipherKind = kind;
                    return obj;
                }
            }
            catch { /* 不是 JSON 就继续试下一种 */ }
        }
        return null;
    }

    private async Task<GreeCloudApi> EnsureApiAsync(CancellationToken ct, bool forceRelogin = false)
    {
        var current = _api;
        if (!forceRelogin && current != null && !string.IsNullOrEmpty(current.Token)) return current;

        await _apiGate.WaitAsync(ct);
        try
        {
            current = _api;
            if (!forceRelogin && current != null && !string.IsNullOrEmpty(current.Token)) return current;
            if (!HasCredentials) throw new GreeCloudException("未配置格力云账号");

            var old = _api;
            _api = null;
            try { old?.Dispose(); } catch { /* 替换旧客户端 */ }

            // 登录时把旧 MQTT 连接一起断掉：先取消等待方，再复用新 token 重连
            var mqtt = _mqtt;
            _mqtt = null;
            try { mqtt?.Dispose(); } catch { /* 旧连接清理 */ }
            lock (_lock) _subscribedParents.Clear();

            var api = new GreeCloudApi(_region);
            try
            {
                await api.LoginAsync(_account, _password, ct);
            }
            catch
            {
                api.Dispose();
                throw;
            }
            _api = api;
            return api;
        }
        finally
        {
            _apiGate.Release();
        }
    }

    // ===== 旧 TLS 网关（协议 < 3.2） =====

    private async Task<Dictionary<string, object?>> GatewayStatusAsync(Runtime rt, string[] cols, CancellationToken ct)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (rt.GatewayColsLimit <= 0)
        {
            try
            {
                var reply = await GatewayRequestWithAddressingAsync(rt,
                    new JsonObject { ["t"] = "status", ["cols"] = StringArray(cols) }, RequestTimeoutMs, ct);
                var data = DecodeStatusReply(reply);
                if (data != null && data.Count > 0)
                {
                    rt.GatewayWarm = true;
                    return data;
                }
            }
            catch (Exception ex) when ((ex is TimeoutException or IOException or SocketException)
                                           && cols.Length > GatewayChunkSize && !ct.IsCancellationRequested)
            {
                // 老控制器只认 5 列短请求：整包无响应改分片
                rt.GatewayColsLimit = GatewayChunkSize;
            }
        }

        var limit = rt.GatewayColsLimit > 0 ? rt.GatewayColsLimit : GatewayChunkSize;
        for (var i = 0; i < cols.Length; i += limit)
        {
            var chunk = cols.Skip(i).Take(limit).ToArray();
            var reply = await GatewayRequestWithAddressingAsync(rt,
                new JsonObject { ["t"] = "status", ["cols"] = StringArray(chunk) }, RequestTimeoutMs, ct);
            var data = DecodeStatusReply(reply);
            if (data != null)
                foreach (var (k, v) in data) result[k] = v;
            rt.GatewayWarm = true;
        }
        return result;
    }

    private async Task<JsonObject?> GatewayRequestWithAddressingAsync(
        Runtime rt, JsonObject command, int timeoutMs, CancellationToken ct)
    {
        var isSub = rt.ParentMac != rt.Info.Mac;
        if (!isSub)
            return await GatewaySendOnceAsync(rt.Info.Mac, rt.Info.Mac, command, rt, timeoutMs, ct);

        // 子设备：先试「直连子机地址」，不行再走「母机网关 + 包内带 mac」并记住能用的一种
        var variants = rt.GatewayVariant == "module"
            ? new[] { "module", "unit" }
            : new[] { "unit", "module" };
        Exception? last = null;
        foreach (var variant in variants)
        {
            try
            {
                JsonObject inner;
                string routeMac, tcid;
                if (variant == "unit")
                {
                    inner = (JsonObject)command.DeepClone();
                    routeMac = rt.Info.Mac;
                    tcid = rt.Info.Mac;
                }
                else
                {
                    inner = (JsonObject)command.DeepClone();
                    inner["mac"] = rt.Info.Mac;
                    routeMac = rt.ParentMac;
                    tcid = rt.ParentMac;
                }
                var reply = await GatewaySendOnceAsync(routeMac, tcid, inner, rt, timeoutMs, ct);
                rt.GatewayVariant = variant;
                return reply;
            }
            catch (Exception ex) when ((ex is TimeoutException or GreeCloudException or IOException or SocketException)
                                           && !ct.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw last is TimeoutException ? last : new TimeoutException(last?.Message ?? "格力云网关无响应");
    }

    private async Task<JsonObject?> GatewaySendOnceAsync(
        string routeMac, string tcid, JsonObject inner, Runtime rt, int timeoutMs, CancellationToken ct)
    {
        var server = await ResolveGatewayAsync(routeMac, rt, ct);
        if (server == null) throw new GreeCloudException("设备不在线（云网关无地址）");

        // 网关通道固定用 V1（ECB）+ 设备 key
        var (pack, _) = GreeCipher.Encrypt(GreeCipherKind.V1, rt.Key, inner.ToJsonString());
        var envelope = new JsonObject
        {
            ["cid"] = "app",
            ["i"] = 0,
            ["pack"] = pack,
            ["t"] = "pack",
            ["tcid"] = tcid,
            ["uid"] = _api?.UserId ?? 0,
        };
        var line = Encoding.UTF8.GetBytes(envelope.ToJsonString() + "\n");

        await _gatewayGate.WaitAsync(ct);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            using var tcp = new TcpClient { NoDelay = true };
            Stream stream = tcp.GetStream();
            try
            {
                await tcp.ConnectAsync(server.Host, server.Port, timeoutCts.Token);
                if (server.Ssl)
                {
                    var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                        (_, _, _, _) => true);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = server.Host,
                        RemoteCertificateValidationCallback = (_, _, _, _) => true,
                        EnabledSslProtocols = SslProtocols.None,
                    }, timeoutCts.Token);
                    stream = ssl;
                }

                await stream.WriteAsync(line, timeoutCts.Token);
                await stream.FlushAsync(timeoutCts.Token);

                var replyLine = await ReadLineAsync(stream, timeoutCts.Token);
                if (replyLine.Length == 0) throw new TimeoutException("格力云网关未返回数据");
                JsonObject? outer;
                try { outer = JsonNode.Parse(replyLine) as JsonObject; }
                catch { throw new GreeCloudException("格力云网关回包无法解析"); }
                if (outer == null) throw new GreeCloudException("格力云网关回包为空");
                var packReply = AsString(outer["pack"]);
                if (packReply.Length == 0) return outer;
                var tagReply = AsString(outer["tag"]);
                var innerReply = TryDecrypt(rt, packReply, tagReply);
                if (innerReply == null) throw new GreeCloudException("格力云网关回包解密失败");
                return innerReply;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ForgetGateway(routeMac);
                throw new TimeoutException("格力云网关超时");
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
            {
                ForgetGateway(routeMac);
                throw new TimeoutException($"格力云网关连接失败：{ex.Message}");
            }
            finally
            {
                try { stream.Dispose(); } catch { /* 连接清理 */ }
            }
        }
        finally
        {
            _gatewayGate.Release();
        }
    }

    private async Task<GreeCloudGatewayServer?> ResolveGatewayAsync(string mac, Runtime rt, CancellationToken ct)
    {
        var key = GreeClient.CanonicalMac(mac);
        var rawOrCanonical = string.Equals(key, rt.Info.Mac, StringComparison.OrdinalIgnoreCase)
                             && !string.IsNullOrWhiteSpace(rt.RawMac)
            ? rt.RawMac
            : mac;
        var now = Environment.TickCount64;
        lock (_lock)
        {
            if (_gatewayCache.TryGetValue(key, out var cached) && cached.ExpiresMs > now)
                return cached.Server;
        }
        var api = await EnsureApiAsync(ct);
        Dictionary<string, GreeCloudGatewayServer> online;
        try
        {
            online = await api.QueryOnlineAsync(new[] { rawOrCanonical }, ct);
        }
        catch (GreeCloudException) when (!ct.IsCancellationRequested)
        {
            api = await EnsureApiAsync(ct, forceRelogin: true);
            online = await api.QueryOnlineAsync(new[] { rawOrCanonical }, ct);
        }
        if (!online.TryGetValue(key, out var server)) return null;
        lock (_lock) _gatewayCache[key] = (server, Environment.TickCount64 + GatewayCacheTtlMs);
        return server;
    }

    private void ForgetGateway(string mac)
    {
        lock (_lock) _gatewayCache.Remove(GreeClient.CanonicalMac(mac));
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(256);
        var one = new byte[1];
        while (buffer.Count < 64 * 1024)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (read <= 0) break;
            if (one[0] == (byte)'\n') break;
            if (one[0] != (byte)'\r') buffer.Add(one[0]);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ===== 状态编解码 =====

    private static Dictionary<string, object?>? DecodeStatusReply(JsonObject? reply)
    {
        if (reply == null) return null;
        if (AsString(reply["t"]) != "dat") return null;
        if (reply["cols"] is not JsonArray cols || reply["dat"] is not JsonArray dat) return null;
        if (cols.Count == 0 || cols.Count != dat.Count) return null;
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < cols.Count; i++)
            result[AsString(cols[i])] = NormalizeValue(dat[i]);
        return result;
    }

    private static object? NormalizeValue(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s))
        {
            var text = s.Trim();
            if (text.Length == 0) return null;
            if (long.TryParse(text, out var l)) return l;
            if (double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
            return s;
        }
        if (v.TryGetValue<long>(out var lv)) return lv;
        if (v.TryGetValue<double>(out var dv)) return dv;
        if (v.TryGetValue<bool>(out var bv)) return bv ? 1L : 0L;
        return null;
    }

    private static void ApplyValues(Runtime rt, Dictionary<string, object?> values)
    {
        foreach (var (key, value) in values)
        {
            if (value == null) continue;   // 空串字段不覆盖已有好值
            rt.Raw[key] = value;
        }
        // 商用内机室温字段是 InTem（与 TemSen 同偏移）
        if (rt.Raw.TryGetValue("InTem", out var inTem) && !rt.Raw.ContainsKey("TemSen"))
            rt.Raw["TemSen"] = inTem;
    }

    private static DeviceSnapshot BuildSnapshot(Runtime rt)
    {
        var raw = rt.Raw;
        int? Int(string key)
        {
            if (!raw.TryGetValue(key, out var v) || v == null) return null;
            try { return Convert.ToInt32(v); }
            catch { return null; }
        }
        double? Double(string key)
        {
            if (!raw.TryGetValue(key, out var v) || v == null) return null;
            try { return Convert.ToDouble(v); }
            catch { return null; }
        }
        bool? BoolNum(string key)
        {
            var n = Int(key);
            return n.HasValue ? n.Value != 0 : null;
        }

        int? setTem = Int("SetTem");
        double? target = null;
        if (setTem.HasValue)
        {
            var unit = Int("TemUn") ?? 0;
            var deci = Double("SetDeciTem");
            if (unit == 0 && deci is > 0)
                target = deci.Value / 10.0;
            else
                target = setTem.Value + (BoolNum("Add0.5") == true ? 0.5 : 0);
        }

        return new DeviceSnapshot
        {
            Online = true,
            Power = BoolNum("Pow"),
            Mode = Int("Mod"),
            TargetTemp = target,
            FanLevel = Int("WdSpd"),
            CurrentTemp = Double("TemSen") is { } tem && tem > 0 ? (double?)tem : null,
            Quiet = Int("Quiet") is { } q ? q == 2 : null,
            Turbo = BoolNum("Tur"),
            Light = BoolNum("Lig"),
            Raw = new Dictionary<string, object?>(raw, StringComparer.Ordinal),
        };
    }

    private static void ApplyOptimistic(Runtime rt, ThirdPartyCommand command)
    {
        lock (rt)
        {
            switch (command.Kind)
            {
                case ThirdPartyCommandKind.Power:
                    rt.Raw["Pow"] = command.Value >= 0.5 ? 1L : 0L;
                    break;
                case ThirdPartyCommandKind.Mode:
                    rt.Raw["Mod"] = (long)Math.Round(command.Value);
                    break;
                case ThirdPartyCommandKind.TargetTemp:
                {
                    var clamped = Math.Clamp(command.Value, 16, 30);
                    var whole = (int)Math.Floor(clamped);
                    var half = clamped - whole >= 0.5 ? 1 : 0;
                    rt.Raw["SetTem"] = (long)whole;
                    rt.Raw["Add0.5"] = (long)half;
                    if (rt.Raw.ContainsKey("SetDeciTem"))
                        rt.Raw["SetDeciTem"] = (long)Math.Round(clamped * 10);
                    break;
                }
                case ThirdPartyCommandKind.FanLevel:
                    rt.Raw["WdSpd"] = (long)Math.Clamp((int)Math.Round(command.Value), 0, 5);
                    break;
            }
            rt.LastSnapshot = BuildSnapshot(rt);
        }
    }

    private static string ResolveParentMac(GreeCloudDeviceInfo info)
    {
        if (!string.IsNullOrEmpty(info.ParentMac)) return info.ParentMac;
        var mac = info.Mac;
        if (mac.EndsWith("00", StringComparison.OrdinalIgnoreCase) && mac.Length > 12)
            return mac[..^2];
        return mac;
    }

    /// <summary>协议版本（如 V3.5.0）≥ 3.2 或解析不出走 MQTT；旧版本走 TLS 网关。</summary>
    internal static bool UsesMqtt(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return true;
        var text = version.Trim().TrimStart('v', 'V');
        var parts = new List<int>();
        foreach (var chunk in text.Split('.'))
        {
            var digits = new string(chunk.TakeWhile(char.IsDigit).ToArray());
            if (digits.Length == 0) break;
            if (!int.TryParse(digits, out var n)) break;
            parts.Add(n);
        }
        if (parts.Count == 0) return true;
        var major = parts[0];
        var minor = parts.Count > 1 ? parts[1] : 0;
        return major > 3 || (major == 3 && minor >= 2);
    }

    private static int RawInt(IReadOnlyDictionary<string, object?> raw, string key)
    {
        if (!raw.TryGetValue(key, out var v) || v == null) return 0;
        try { return Convert.ToInt32(v); }
        catch { return 0; }
    }

    private static JsonArray StringArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var item in items) arr.Add(item);
        return arr;
    }

    private static JsonArray ObjectArray(IEnumerable<object> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(item switch
            {
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                string s => JsonValue.Create(s),
                _ => JsonValue.Create(item.ToString()),
            });
        }
        return arr;
    }

    private static string AsString(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<long>(out var l)) return l.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.###");
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            return v.ToJsonString().Trim('"');
        }
        return "";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            ResetSessionLocked();
        }
        _refreshGate.Dispose();
        _apiGate.Dispose();
        _mqttGate.Dispose();
        _gatewayGate.Dispose();
    }
}