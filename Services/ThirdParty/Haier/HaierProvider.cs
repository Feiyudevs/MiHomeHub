// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty.Haier;

/// <summary>
/// 海尔智家（haier 云）：手机号 + 密码（或刷新令牌）登录官方云，设备清单 / 数字模型快照走 HTTP，
/// 控制走 WebSocket 网关（BatchCmdReq），属性推送实时回写。
/// <para>
/// 协议对照 banto6/haier：空调原始码 0 自动 / 1 制冷 / 2 除湿 / 4 制热 / 6 送风，
/// 风速 5 自动 / 3 低风 / 2 中风 / 1 高风；多风口机型（属性含 windSpeedL/R）风速要左右一起发；
/// 关机状态下改模式要先发开机。空调之外按数字模型通用属性合成面板（<see cref="HaierSpecBuilder"/>）：
/// 热水器 / 窗帘 / 洗衣干衣洗碗机 / 冰箱复用米家对应面板，其余属性进通用控件区。
/// </para>
/// </summary>
internal sealed class HaierProvider : IThirdPartyProvider, IThirdPartyAiPanelSource, IThirdPartyMiotBridge, IDisposable
{
    private const string BrandKey = "haier";
    private const int MinReadIntervalMs = 20_000;

    private sealed class Runtime
    {
        public HaierDeviceInfo Info = new();
        public bool Detected;
        public bool Controllable;
        public bool MultiVent;
        public string Category = HaierSpecBuilder.CategoryGeneric;
        public bool Online = true;
        public int Failures;
        public long LastReadMs;
        public DeviceSnapshot? LastSnapshot;
        public readonly Dictionary<string, string> Attributes = new(StringComparer.Ordinal);
        public readonly Dictionary<string, HaierAttributeDef> Defs = new(StringComparer.Ordinal);
        public readonly List<HaierAttributeDef> DefOrder = new();
        public string DefsSignature = "";
        public HaierLayout? Layout;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private readonly object _lock = new();
    private readonly SemaphoreSlim _discoverGate = new(1, 1);
    private readonly Dictionary<string, Runtime> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceSpec> _aiSpecs = new(StringComparer.OrdinalIgnoreCase);

    private HaierCloudClient? _client;
    private HaierGateway? _gateway;
    private string _signature = "";

    public string DidPrefix => "haier:";

    // 详情里手动点「AI 优化」才生成，不在扫描时批量请求模型
    public bool WantsAiPanel(ThirdPartyDevice device) => false;

    public string? AiPanelUnavailableReason(ThirdPartyDevice device)
    {
        if (!IsAc(device.Category)) return "这个海尔品类暂未接入可优化的协议字段";
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(device.Id, out rt);
        if (rt == null) return "还没读取到这台设备的协议字段，稍后再试";
        return rt.Controllable ? null : "这个海尔品类暂未接入可优化的协议字段";
    }

    public ThirdPartyProtocolSheet? BuildAiSheet(ThirdPartyDevice device)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(device.Id, out rt);
        if (rt == null || !rt.Controllable) return null;
        string category;
        lock (rt) category = rt.Category;
        if (category != HaierSpecBuilder.CategoryAc) return null;
        return ThirdPartyStandardAiPanels.Ac(
            device,
            "haier",
            ThirdPartyProjection.BrandLabel("haier"),
            ThirdPartyProjection.BuildAcSchema("haier"),
            includeIndoorTemp: true,
            includeMideaExtras: false,
            rt.LastSnapshot);
    }

    public DeviceSpec? ApplyAiPanel(ThirdPartyDevice device, ThirdPartyAiPanelPlan plan)
    {
        var sheet = BuildAiSheet(device);
        if (sheet == null) return null;
        var spec = ThirdPartyAiSpecBuilder.Build(sheet, plan);
        if (spec == null) return null;
        _aiSpecs[device.Id] = spec;
        return spec;
    }

    public DeviceSpec? AiSpecFor(string deviceId) =>
        _aiSpecs.TryGetValue(deviceId, out var spec) ? spec : null;

    public bool HasAiPanel(ThirdPartyDevice device) => _aiSpecs.ContainsKey(device.Id);

    public void ResetAiPanels() => _aiSpecs.Clear();

    private static bool IsAc(string? category) =>
        string.Equals(category, "air-conditioner", StringComparison.OrdinalIgnoreCase)
        || string.Equals(category, "ac", StringComparison.OrdinalIgnoreCase);

    // ===== 凭据（整块加密落盘，品牌键 haier） =====

    public static string Account
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load(BrandKey);
            if (map.TryGetValue("phone", out var phone) && !string.IsNullOrWhiteSpace(phone)) return phone.Trim();
            if (map.TryGetValue("client_id", out var clientId) && !string.IsNullOrWhiteSpace(clientId)) return clientId.Trim();
            return "";
        }
    }

    public static string Password
    {
        get
        {
            var map = ThirdPartyCredentialStore.Load(BrandKey);
            return map.TryGetValue("password", out var value) ? value : "";
        }
    }

    public static string TokenClientId => Cred("client_id");
    public static string RefreshToken => Cred("refresh_token");
    public static string AppSource
    {
        get
        {
            var key = Cred("app_source");
            return string.IsNullOrWhiteSpace(key) ? "wxapp" : key;
        }
    }

    private static string Cred(string key)
    {
        var map = ThirdPartyCredentialStore.Load(BrandKey);
        return map.TryGetValue(key, out var value) ? value : "";
    }

    /// <summary>手机号 + 密码登录：验证成功后把令牌与刷新令牌写入凭据库。返回账号下设备数。</summary>
    public static async Task<(int Count, string Detail)> AuthorizePhoneAsync(
        string phone, string password, CancellationToken ct)
    {
        using var client = await HaierCloudClient.LoginWithPasswordAsync(phone, password, ct);
        var devices = await client.GetDevicesAsync(ct);

        var map = ThirdPartyCredentialStore.Load(BrandKey);
        map["phone"] = phone.Trim();
        map["password"] = password;
        map["token"] = client.Token;
        map["refresh_token"] = client.RefreshToken;
        map["expires_at"] = client.ExpiresAt.ToString();
        map["client_id"] = client.ClientId;
        map["app_source"] = client.Source.Key;
        ThirdPartyCredentialStore.Save(BrandKey, map);
        return (devices.Count, devices.Count == 0
            ? "登录成功；账号下暂时没有设备"
            : $"登录成功，云端 {devices.Count} 台设备已接入");
    }

    /// <summary>刷新令牌登录（备用：官方 App / 小程序 / 网页授权签发的 refreshToken）。</summary>
    public static async Task<(int Count, string Detail)> AuthorizeTokenAsync(
        string clientId, string refreshToken, string appSource, CancellationToken ct)
    {
        var source = HaierAppSource.Resolve(appSource);
        using var client = new HaierCloudClient(clientId.Trim(), "", refreshToken.Trim(), source, 0);
        await client.RefreshTokenAsync(force: true, ct);
        var devices = await client.GetDevicesAsync(ct);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["client_id"] = client.ClientId,
            ["app_source"] = source.Key,
            ["token"] = client.Token,
            ["refresh_token"] = client.RefreshToken,
            ["expires_at"] = client.ExpiresAt.ToString(),
        };
        ThirdPartyCredentialStore.Save(BrandKey, map);
        return (devices.Count, devices.Count == 0
            ? "登录成功；账号下暂时没有设备"
            : $"登录成功，云端 {devices.Count} 台设备已接入");
    }

    private sealed record HaierCreds(string Phone, string Password, string ClientId, string Token,
        string RefreshToken, long ExpiresAt, HaierAppSource Source, string Signature);

    private static HaierCreds LoadCreds()
    {
        var map = ThirdPartyCredentialStore.Load(BrandKey);
        string Get(string key) => map.TryGetValue(key, out var v) ? v : "";
        var phone = Get("phone").Trim();
        var password = Get("password");
        var clientId = Get("client_id").Trim();
        if (clientId.Length == 0 && phone.Length > 0) clientId = phone;
        var token = Get("token");
        var refresh = Get("refresh_token");
        long.TryParse(Get("expires_at"), out var expiresAt);
        var source = HaierAppSource.Resolve(Get("app_source"));
        var signature = $"{clientId}\n{source.Key}\n{phone}\n{password}\n{token}\n{refresh}";
        return new HaierCreds(phone, password, clientId, token, refresh, expiresAt, source, signature);
    }

    /// <summary>凭据变化（换了账号 / 退出登录）就重建会话；令牌自动续期写回后签名同步更新，不会误重置。</summary>
    private void SyncCredentials()
    {
        var creds = LoadCreds();
        lock (_lock)
        {
            if (creds.Signature == _signature) return;
            _signature = creds.Signature;
            ResetSessionLocked();
            if (string.IsNullOrWhiteSpace(creds.ClientId) || string.IsNullOrWhiteSpace(creds.Token)
                && string.IsNullOrWhiteSpace(creds.RefreshToken))
                return;
            _client = new HaierCloudClient(creds.ClientId, creds.Token, creds.RefreshToken, creds.Source, creds.ExpiresAt);
            _client.TokenRefreshed += PersistRefreshedToken;
        }
    }

    private void PersistRefreshedToken(HaierCloudClient client)
    {
        try
        {
            var map = ThirdPartyCredentialStore.Load(BrandKey);
            var storedId = map.TryGetValue("client_id", out var cid) ? cid : "";
            if (!string.Equals(storedId, client.ClientId, StringComparison.OrdinalIgnoreCase)) return;
            map["token"] = client.Token;
            map["refresh_token"] = client.RefreshToken;
            map["expires_at"] = client.ExpiresAt.ToString();
            ThirdPartyCredentialStore.Save(BrandKey, map);
            lock (_lock)
            {
                if (ReferenceEquals(_client, client))
                {
                    var creds = LoadCreds();
                    _signature = creds.Signature;
                }
            }
        }
        catch
        {
            // 写回失败只影响下次启动要重新刷新令牌，不影响本次使用
        }
    }

    private void ResetSessionLocked()
    {
        var gateway = _gateway;
        _gateway = null;
        try { gateway?.Dispose(); } catch { /* 旧连接清理 */ }
        var client = _client;
        _client = null;
        if (client != null)
        {
            client.TokenRefreshed -= PersistRefreshedToken;
            try { client.Dispose(); } catch { /* 旧客户端清理 */ }
        }
        _devices.Clear();
    }

    // ===== 设备清单 / 扫描 =====

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get
        {
            lock (_lock)
            {
                var list = new List<ThirdPartyDevice>(_devices.Count);
                foreach (var rt in _devices.Values)
                {
                    var info = rt.Info;
                    var typeName = rt.Category == HaierSpecBuilder.CategoryAc
                        ? "空调"
                        : (!string.IsNullOrWhiteSpace(info.ProductName)
                            ? info.ProductName
                            : rt.Controllable ? HaierSpecBuilder.TypeNameOf(rt.Category) : "海尔设备");
                    var name = string.IsNullOrWhiteSpace(info.DeviceName)
                        ? (rt.Controllable && rt.Category != HaierSpecBuilder.CategoryGeneric
                            ? $"海尔{HaierSpecBuilder.TypeNameOf(rt.Category)}"
                            : "海尔设备")
                        : info.DeviceName;
                    var model = !string.IsNullOrWhiteSpace(info.ProductName) ? info.ProductName : info.ProductCode;
                    var note = rt.Controllable
                        ? ""
                        : (rt.Detected ? "暂不支持该设备" : "读取设备信息失败，稍后自动重试");
                    list.Add(new ThirdPartyDevice
                    {
                        Brand = BrandKey,
                        Id = info.DeviceId,
                        Name = name,
                        Model = model,
                        Category = rt.Controllable ? rt.Category : HaierSpecBuilder.CategoryGeneric,
                        TypeName = typeName,
                        Ip = "",
                        Port = 0,
                        Cipher = "云端",
                        Controllable = rt.Controllable,
                        Note = note,
                        CloudOwned = true,
                        CloudName = name,
                    });
                }
                return list;
            }
        }
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _discoverGate.WaitAsync(ct);
        try
        {
            SyncCredentials();
            HaierCloudClient? client;
            lock (_lock) client = _client;
            if (client == null) return 0;

            try
            {
                if (client.NeedsRefresh())
                {
                    try { await client.RefreshTokenAsync(force: false, ct); }
                    catch (HaierException) { /* 续期失败仍试拉列表，失效时接口会自动再刷一次 */ }
                }
                var infos = await client.GetDevicesAsync(ct);
                var pending = UpdateDeviceList(infos);

                // 新设备 / 还没认全的设备拉一次数字模型：拿属性定义、初始值与品类
                foreach (var rt in pending)
                {
                    if (!rt.Online) continue;   // 离线设备数字模型读不到；上线后自动补认
                    try
                    {
                        var snapshot = await client.GetSnapshotAsync(rt.Info.DeviceId, ct);
                        if (snapshot.Names.Count == 0) continue;
                        lock (rt) ApplySnapshot(rt, snapshot);
                    }
                    catch (Exception ex) when ((ex is HaierException or HttpRequestException) && !ct.IsCancellationRequested)
                    {
                        // 单台失败不影响其他设备，下一轮扫描重试
                    }
                }

                EnsureGateway();
                lock (_lock) return _devices.Count;
            }
            catch (Exception ex) when ((ex is HaierException or HttpRequestException) && !ct.IsCancellationRequested)
            {
                // 云端暂时不可用：保留上一次清单，下一轮再同步
                lock (_lock) return _devices.Count;
            }
        }
        finally
        {
            _discoverGate.Release();
        }
    }

    private List<Runtime> UpdateDeviceList(List<HaierDeviceInfo> infos)
    {
        var pending = new List<Runtime>();
        lock (_lock)
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in infos)
            {
                keep.Add(info.DeviceId);
                if (!_devices.TryGetValue(info.DeviceId, out var rt))
                {
                    rt = new Runtime { Info = info, Online = info.Online };
                    _devices[info.DeviceId] = rt;
                    pending.Add(rt);
                }
                else
                {
                    rt.Info = info;
                    // 列表里的在线位只在推送没覆盖时兜底：离线通知会把它改 false
                    if (!info.Online) rt.Online = false;
                }
            }
            foreach (var id in _devices.Keys.Where(k => !keep.Contains(k)).ToList())
                _devices.Remove(id);
            // 还没认出品类 / 属性为空 / 认出了但当前翻不出面板：下一轮扫描补拉一次初始快照
            foreach (var rt in _devices.Values)
                if (!pending.Contains(rt) && rt.Online
                    && (!rt.Detected || rt.Attributes.Count == 0
                        || (rt.Layout == null && rt.Category != HaierSpecBuilder.CategoryAc)))
                    pending.Add(rt);
        }
        return pending;
    }

    private void EnsureGateway()
    {
        HaierCloudClient? client;
        bool needStart = false;
        lock (_lock)
        {
            client = _client;
            if (client == null) return;
            if (_gateway == null)
            {
                _gateway = new HaierGateway(client, DeviceIdsSnapshot, OnPushAttributes, OnPushOnline);
            }
            needStart = _devices.Values.Any(d => d.Controllable && d.Online);
            if (needStart) _gateway.Start();
        }
        _ = needStart;
    }

    private IReadOnlyList<string> DeviceIdsSnapshot()
    {
        lock (_lock) return _devices.Values.Select(d => d.Info.DeviceId).ToList();
    }

    // ===== 读 =====

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return null;
        await RefreshAsync(rt, ct);
        lock (rt) return rt.LastSnapshot ?? new DeviceSnapshot { Online = rt.Online };
    }

    /// <summary>拉一次数字模型快照（20 秒节流），回写属性与合成规格；失败两次判离线。</summary>
    private async Task RefreshAsync(Runtime rt, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref rt.LastReadMs) < MinReadIntervalMs && rt.LastSnapshot != null)
            return;

        if (!await rt.Gate.WaitAsync(2000, ct)) return;
        try
        {
            now = Environment.TickCount64;
            if (now - Interlocked.Read(ref rt.LastReadMs) < MinReadIntervalMs && rt.LastSnapshot != null)
                return;

            HaierCloudClient? client;
            lock (_lock) client = _client;
            if (client == null) return;
            try
            {
                var snap = await client.GetSnapshotAsync(rt.Info.DeviceId, ct);
                if (snap.Names.Count == 0 && snap.Values.Count == 0)
                    throw new HaierException("海尔云未返回设备属性");
                lock (rt)
                {
                    rt.Failures = 0;
                    ApplySnapshot(rt, snap);
                }
            }
            catch (Exception ex) when ((ex is HaierException or HttpRequestException) && !ct.IsCancellationRequested)
            {
                lock (rt)
                {
                    rt.Failures++;
                    // 失败也按最小读取间隔节流：离线后隔一会儿才重试一次，别每一拍都去问云端
                    if (rt.Failures >= 2)
                    {
                        rt.Online = false;
                        rt.LastSnapshot = new DeviceSnapshot { Online = false };
                    }
                    else
                    {
                        rt.LastSnapshot ??= new DeviceSnapshot { Online = rt.Online };
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref rt.LastReadMs, now);
            }
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    /// <summary>数字模型快照 → 属性值 + 属性定义 + 品类 + 合成规格（定义签名变了才重建面板）。</summary>
    private static void ApplySnapshot(Runtime rt, HaierSnapshot snap)
    {
        foreach (var (key, value) in snap.Values) rt.Attributes[key] = value;

        var sig = HaierSpecBuilder.SignatureOf(snap.Definitions);
        if (!rt.Detected || sig != rt.DefsSignature)
        {
            if (rt.DefsSignature != sig || !rt.Detected)
            {
                rt.Defs.Clear();
                rt.DefOrder.Clear();
                foreach (var def in snap.Definitions)
                {
                    rt.Defs[def.Name] = def;
                    rt.DefOrder.Add(def);
                }
                rt.DefsSignature = sig;
            }
            rt.Category = HaierSpecBuilder.DetectCategory(rt.Info, rt.Defs);
            rt.MultiVent = rt.Defs.ContainsKey("windSpeedL") || rt.Defs.ContainsKey("windSpeedR");
            if (rt.Category == HaierSpecBuilder.CategoryAc)
            {
                rt.Layout = null;
                rt.Controllable = true;
            }
            else
            {
                rt.Layout = HaierSpecBuilder.Build(snap.Definitions, rt.Category);
                rt.Controllable = rt.Layout != null;
            }
            rt.Detected = true;
        }
        rt.Online = true;
        rt.LastSnapshot = BuildSnapshot(rt);
    }

    private static DeviceSnapshot BuildSnapshot(Runtime rt)
    {
        var attrs = rt.Attributes;
        bool? BoolOf(string key)
        {
            if (!attrs.TryGetValue(key, out var v)) return null;
            v = v.Trim().ToLowerInvariant();
            if (v is "true" or "1") return true;
            if (v is "false" or "0") return false;
            return null;
        }
        int? IntOf(string key)
        {
            if (!attrs.TryGetValue(key, out var v)) return null;
            return int.TryParse(v.Trim(), out var n) ? n : null;
        }
        double? DoubleOf(string key)
        {
            if (!attrs.TryGetValue(key, out var v)) return null;
            return double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        var power = BoolOf("onOffStatus");
        var raw = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in attrs) raw[k] = v;
        return new DeviceSnapshot
        {
            Online = rt.Online,
            Power = power,
            Mode = IntOf("operationMode"),
            TargetTemp = DoubleOf("targetTemperature"),
            CurrentTemp = DoubleOf("indoorTemperature"),
            FanLevel = IntOf("windSpeed") ?? IntOf("windSpeedL"),
            Running = power,
            Raw = raw,
        };
    }

    // ===== IThirdPartyMiotBridge：合成规格 + 按键位表回读 / 下发 =====

    /// <summary>非空调设备的合成规格（空调仍走固定键位与 AI 优化面板，返回 null）。</summary>
    public DeviceSpec? SpecFor(string deviceId)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return null;
        lock (rt)
            return rt.Category == HaierSpecBuilder.CategoryAc ? null : rt.Layout?.Spec;
    }

    public async Task FillStateMapAsync(
        Dictionary<(string Did, int Siid, int Piid), object?> map,
        IReadOnlyList<(string Did, int Siid, int Piid)> keys,
        CancellationToken ct)
    {
        foreach (var group in keys.GroupBy(k => k.Did, StringComparer.OrdinalIgnoreCase))
        {
            var id = DeviceIdOf(group.Key);
            if (id.Length == 0) continue;
            Runtime? rt;
            lock (_lock) _devices.TryGetValue(id, out rt);
            if (rt == null) continue;

            try
            {
                await RefreshAsync(rt, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单台读取失败：这一拍缺这几项，下一拍再读
            }

            DeviceSnapshot? snapshot;
            HaierLayout? layout;
            string category;
            Dictionary<string, string> attrs;
            lock (rt)
            {
                snapshot = rt.LastSnapshot;
                layout = rt.Layout;
                category = rt.Category;
                attrs = new Dictionary<string, string>(rt.Attributes, StringComparer.Ordinal);
            }
            if (snapshot == null || !snapshot.Online) continue;

            foreach (var key in group)
            {
                object? value;
                if (category == HaierSpecBuilder.CategoryAc || layout == null)
                {
                    value = AcDisplayValue(snapshot, attrs, key.Siid, key.Piid);
                }
                else
                {
                    var binding = layout.Find(key.Siid, key.Piid);
                    value = binding?.ToDisplay(attrs.GetValueOrDefault(binding.ReadKey));
                }
                if (value != null) map[key] = value;
            }
        }
    }

    /// <summary>空调固定键位与 AI 面板字段（含室内温度 30/10）的回读值。</summary>
    private static object? AcDisplayValue(
        DeviceSnapshot snapshot, Dictionary<string, string> attrs, int siid, int piid)
    {
        if (siid == ThirdPartyProjection.PowerSiid && piid == ThirdPartyProjection.PowerPiid)
            return snapshot.Power;
        if (siid == ThirdPartyProjection.ModeSiid && piid == ThirdPartyProjection.ModePiid)
            return snapshot.Mode;
        if (siid == ThirdPartyProjection.TempSiid && piid == ThirdPartyProjection.TempPiid)
            return snapshot.TargetTemp;
        if (siid == ThirdPartyProjection.FanSiid && piid == ThirdPartyProjection.FanPiid)
            return snapshot.FanLevel;
        if (siid == ThirdPartyAiFields.AcExtraSiid && piid == ThirdPartyAiFields.IndoorTempPiid)
        {
            if (attrs.TryGetValue("indoorTemperature", out var raw)
                && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                return temp;
            return snapshot.CurrentTemp;
        }
        return null;
    }

    public async Task WritePropAsync(string deviceId, int siid, int piid, object? value, CancellationToken ct)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) throw new HaierException($"未知的海尔设备：{deviceId}");

        string category;
        lock (rt) category = rt.Category;

        // 空调：固定键位翻回原来的 ThirdPartyCommand，沿用既有控温 / 多风口 / 关机先开机逻辑
        if (category == HaierSpecBuilder.CategoryAc)
        {
            ThirdPartyCommand? command = (siid, piid) switch
            {
                (ThirdPartyProjection.PowerSiid, ThirdPartyProjection.PowerPiid) =>
                    new ThirdPartyCommand(ThirdPartyCommandKind.Power, value is bool b ? (b ? 1 : 0) : ToNumber(value)),
                (ThirdPartyProjection.ModeSiid, ThirdPartyProjection.ModePiid) =>
                    new ThirdPartyCommand(ThirdPartyCommandKind.Mode, ToNumber(value)),
                (ThirdPartyProjection.TempSiid, ThirdPartyProjection.TempPiid) =>
                    new ThirdPartyCommand(ThirdPartyCommandKind.TargetTemp, ToNumber(value)),
                (ThirdPartyProjection.FanSiid, ThirdPartyProjection.FanPiid) =>
                    new ThirdPartyCommand(ThirdPartyCommandKind.FanLevel, ToNumber(value)),
                _ => null,
            };
            if (command is not { } cmd) throw new HaierException($"不支持的控制项（siid={siid} piid={piid}）");
            await WriteAsync(deviceId, cmd, ct);
            return;
        }

        HaierBinding? binding;
        lock (rt) binding = rt.Layout?.Find(siid, piid);
        if (binding == null) throw new HaierException($"这台海尔设备没有对应控制项（siid={siid} piid={piid}）");
        if (!binding.Writable) throw new HaierException($"「{binding.PropName}」是只读读数，不能设置");

        await rt.Gate.WaitAsync(ct);
        try
        {
            var gateway = _gateway;
            if (gateway == null || !gateway.IsConnected)
                throw new HaierException("海尔云端连接未就绪，请稍后重试");
            await EnsureAttributesAsync(rt, deviceId, ct);
            await WriteBindingAsync(rt, gateway, binding, value, ct);

            lock (rt)
            {
                rt.Online = true;
                rt.Failures = 0;
                rt.LastSnapshot = BuildSnapshot(rt);
                Interlocked.Exchange(ref rt.LastReadMs, 0);   // 下一拍回读云端真实值
            }
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    private async Task EnsureAttributesAsync(Runtime rt, string deviceId, CancellationToken ct)
    {
        if (rt.Attributes.Count > 0) return;
        HaierCloudClient? client;
        lock (_lock) client = _client;
        if (client == null) return;
        try
        {
            var snap = await client.GetSnapshotAsync(deviceId, ct);
            if (snap.Definitions.Count > 0)
                lock (rt) ApplySnapshot(rt, snap);
        }
        catch (HaierException)
        {
            // 属性没拿到也照常下发
        }
    }

    private static async Task WriteBindingAsync(
        Runtime rt, HaierGateway gateway, HaierBinding binding, object? value, CancellationToken ct)
    {
        var deviceId = rt.Info.DeviceId;
        var attrs = rt.Attributes;

        switch (binding.WriteKind)
        {
            case HaierWriteKind.CurtainMotor:
            {
                var cmd = (int)Math.Round(ToNumber(value));
                if (cmd == 1)
                {
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["onOffStatus"] = true }, ct);
                    lock (rt) attrs["onOffStatus"] = "true";
                }
                else if (cmd == 2)
                {
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["onOffStatus"] = false }, ct);
                    lock (rt) attrs["onOffStatus"] = "false";
                }
                else
                {
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["pause"] = true }, ct);
                }
                return;
            }
            case HaierWriteKind.HeaterMode:
            {
                var idx = (int)Math.Round(ToNumber(value));
                if (idx < 0 || idx >= binding.Options.Count)
                    throw new HaierException("加热模式不在可选范围里");
                var modeValue = binding.Options[idx].Data;   // 云端 heatingMode 接受字符串
                bool? power;
                lock (rt) power = TryBool(attrs, "onOffStatus");
                if (power == true)
                {
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["heatingMode"] = modeValue }, ct);
                }
                else
                {
                    // 参考实现：关机状态下 heatingMode 不生效，先开机、等 3 秒再发模式
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["onOffStatus"] = true }, ct);
                    lock (rt) attrs["onOffStatus"] = "true";
                    try
                    {
                        await Task.Delay(3000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new HaierException("已开机，但切换加热模式被中断，请重试");
                    }
                    await gateway.SendCommandAsync(deviceId, new JsonObject { ["heatingMode"] = modeValue }, ct);
                }
                lock (rt) attrs["heatingMode"] = modeValue;
                return;
            }
        }

        var payload = binding.ToPayload(value)
            ?? throw new HaierException("这个值不是有效选项");
        var args = new JsonObject { [binding.Attr] = JsonOf(payload) };
        await gateway.SendCommandAsync(deviceId, args, ct);
        lock (rt) attrs[binding.Attr] = RawTextOf(payload);
    }

    private static JsonNode? JsonOf(object? payload)
    {
        if (payload == null) return null;
        if (payload is bool b) return JsonValue.Create(b);
        if (payload is long l) return JsonValue.Create(l);
        if (payload is int i) return JsonValue.Create(i);
        if (payload is double d) return JsonValue.Create(d);
        if (payload is string text) return JsonValue.Create(text);
        return JsonValue.Create(payload.ToString());
    }

    private static string RawTextOf(object? payload) => payload switch
    {
        bool b => b ? "true" : "false",
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        string s => s,
        _ => "",
    };

    private static double ToNumber(object? value) => value switch
    {
        bool b => b ? 1 : 0,
        int i => i,
        long l => l,
        double d => d,
        float f => f,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0,
    };

    // ===== 写（空调固定动作 / 家电启停） =====

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) throw new HaierException($"未知的海尔设备：{deviceId}");
        if (!rt.Controllable) throw new HaierException("这台海尔设备暂只支持展示，暂不能控制");

        await rt.Gate.WaitAsync(ct);
        try
        {
            var gateway = _gateway;
            if (gateway == null || !gateway.IsConnected)
                throw new HaierException("海尔云端连接未就绪，请稍后重试");
            await EnsureAttributesAsync(rt, deviceId, ct);

            bool? currentPower;
            lock (rt) currentPower = TryBool(rt.Attributes, "onOffStatus");
            switch (command.Kind)
            {
                case ThirdPartyCommandKind.Power:
                {
                    var on = command.Value >= 0.5;
                    await gateway.SendCommandAsync(deviceId,
                        new JsonObject { ["onOffStatus"] = on }, ct);
                    lock (rt) rt.Attributes["onOffStatus"] = on ? "true" : "false";
                    break;
                }
                case ThirdPartyCommandKind.Mode:
                {
                    var mode = (int)Math.Round(command.Value);
                    // 参考实现：关机时切模式必须先发一次开机，再发模式
                    if (currentPower == false)
                    {
                        await gateway.SendCommandAsync(deviceId,
                            new JsonObject { ["onOffStatus"] = true }, ct);
                        lock (rt) rt.Attributes["onOffStatus"] = "true";
                    }
                    await gateway.SendCommandAsync(deviceId,
                        new JsonObject { ["operationMode"] = mode }, ct);
                    lock (rt) rt.Attributes["operationMode"] = mode.ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case ThirdPartyCommandKind.TargetTemp:
                {
                    var temp = command.Temperature ?? command.Value;
                    var clamped = Math.Clamp(temp, 16, 30);
                    var rounded = Math.Round(clamped * 2) / 2;
                    await gateway.SendCommandAsync(deviceId,
                        new JsonObject { ["targetTemperature"] = rounded }, ct);
                    lock (rt) rt.Attributes["targetTemperature"] = rounded.ToString("0.###", CultureInfo.InvariantCulture);
                    break;
                }
                case ThirdPartyCommandKind.FanLevel:
                {
                    var level = (int)Math.Round(command.Value);
                    var args = new JsonObject();
                    bool multiVent;
                    lock (rt)
                        multiVent = rt.MultiVent || rt.Attributes.ContainsKey("windSpeedL") || rt.Attributes.ContainsKey("windSpeedR");
                    if (multiVent)
                    {
                        args["windSpeedL"] = level;
                        args["windSpeedR"] = level;
                        lock (rt)
                        {
                            rt.Attributes["windSpeedL"] = level.ToString(CultureInfo.InvariantCulture);
                            rt.Attributes["windSpeedR"] = level.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                    else
                    {
                        args["windSpeed"] = level;
                        lock (rt) rt.Attributes["windSpeed"] = level.ToString(CultureInfo.InvariantCulture);
                    }
                    await gateway.SendCommandAsync(deviceId, args, ct);
                    break;
                }
                case ThirdPartyCommandKind.Start:
                {
                    // 洗衣机 / 干衣机的启动 / 暂停：按数字模型里可写的启动 / 暂停属性下发
                    if (!TryResolveStartPayload(rt, command.Value >= 0.5, out var attr, out var payload))
                        throw new HaierException("这台海尔设备的启动 / 暂停还没对上协议，请在海尔 App 操作");
                    await gateway.SendCommandAsync(deviceId, new JsonObject { [attr] = JsonOf(payload) }, ct);
                    lock (rt) rt.Attributes[attr] = RawTextOf(payload);
                    break;
                }
                default:
                    throw new HaierException($"不支持的命令：{command.Kind}");
            }

            lock (rt)
            {
                rt.Online = true;
                rt.Failures = 0;
                rt.LastSnapshot = BuildSnapshot(rt);
                Interlocked.Exchange(ref rt.LastReadMs, 0);   // 下一拍回读云端真实值
            }
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    /// <summary>在数字模型里找启动 / 暂停属性：常见名逐个试，再按描述兜底；认不出返回 false。</summary>
    private static bool TryResolveStartPayload(
        Runtime rt, bool start, out string attr, out object? payload)
    {
        attr = "";
        payload = null;
        var candidates = start
            ? new[] { "startOrPause", "startPause", "startOrStop", "start", "startWash", "startWashing" }
            : new[] { "pause", "pauseOrStart", "startOrPause", "startPause", "start", "stop" };

        HaierAttributeDef? picked = null;
        foreach (var name in candidates)
        {
            picked = rt.Defs.Values.FirstOrDefault(d =>
                d.Writable && d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (picked != null) break;
        }
        if (picked == null && start)
            picked = rt.Defs.Values.FirstOrDefault(d =>
                d.Writable && d.Name.Contains("start", StringComparison.OrdinalIgnoreCase));
        if (picked == null && !start)
            picked = rt.Defs.Values.FirstOrDefault(d =>
                d.Writable && d.Name.Contains("pause", StringComparison.OrdinalIgnoreCase));
        if (picked == null) return false;

        attr = picked.Name;
        var isPauseAttr = picked.Name.Contains("pause", StringComparison.OrdinalIgnoreCase)
                          && !picked.Name.Contains("start", StringComparison.OrdinalIgnoreCase);
        if (picked.IsOneWayBoolCommand)
        {
            payload = picked.Options[0].ToPayload();
            return true;
        }
        if (picked.IsBinaryList)
        {
            payload = isPauseAttr ? !start : start;
            return true;
        }
        if (picked.IsList && picked.Options.Count > 0)
        {
            HaierAttributeOption? match;
            if (isPauseAttr)
                match = start ? picked.Options.FirstOrDefault(o => LooksResume(o.Desc)) : picked.Options.FirstOrDefault(o => LooksPause(o.Desc));
            else
                match = start ? picked.Options.FirstOrDefault(o => LooksStart(o.Desc)) : picked.Options.FirstOrDefault(o => LooksPause(o.Desc));
            match ??= picked.Options.FirstOrDefault(o => (start ? LooksStart(o.Desc) : LooksPause(o.Desc)));
            if (match == null) return false;
            payload = match.ToPayload();
            return true;
        }
        if (picked.Kind == HaierValueKind.Step && picked.IsNumericDataType)
        {
            payload = start ? 1 : 0;
            return true;
        }
        return false;
    }

    private static bool LooksStart(string label) =>
        label.Contains("启动") || label.Contains("开始") || label.Contains("运行") || label.Contains("洗涤");

    private static bool LooksPause(string label) =>
        label.Contains("暂停") || label.Contains("停止") || label.Contains("取消");

    private static bool LooksResume(string label) =>
        label.Contains("继续") || label.Contains("恢复") || label.Contains("启动");

    // ===== 给 ThirdPartyHub 的投影辅助：在线位 / 冰箱状态摘要 / 协议调试 =====

    public bool IsOnlineFor(string deviceId)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return false;
        lock (rt) return rt.Online;
    }

    /// <summary>冰箱状态摘要：把带「温度」读数的属性拼成一行（冷藏 / 冷冻 / 变温），其余品类返回 null。</summary>
    public (bool Running, string Status, int? RemainingMinutes)? ApplianceSummaryFor(string deviceId)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return null;
        lock (rt)
        {
            if (rt.Category != HaierSpecBuilder.CategoryRefrigerator) return null;
            var parts = new List<string>();
            foreach (var def in rt.DefOrder)
            {
                var name = def.Name;
                var desc = def.Desc;
                if (!desc.Contains("温度", StringComparison.Ordinal)
                    && !name.Contains("Temp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (desc.Contains("设定") || desc.Contains("设置")
                    || name.Contains("set", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("target", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!rt.Attributes.TryGetValue(name, out var raw)) continue;
                if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    continue;
                var label = string.IsNullOrWhiteSpace(desc) ? name : desc.Trim();
                parts.Add($"{label} {value:0.#}℃");
                if (parts.Count >= 4) break;
            }
            return parts.Count == 0 ? null : (false, string.Join(" · ", parts), null);
        }
    }

    /// <summary>
    /// 协议能力（调试）：支持的海尔属性（可写优先，中文名 + 原始属性名）与最近一拍的全部属性值，
    /// 没对上专用面板的品类也能直接看到云端下发了什么。
    /// </summary>
    public (string Feature, string Detail) ProtocolDebugFor(string deviceId)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return ("", "");
        lock (rt)
        {
            var detail = string.Join("  ", rt.Attributes.Select(kv => $"{kv.Key}={kv.Value}"));
            if (rt.Category == HaierSpecBuilder.CategoryAc)
                return ("支持：开关 · 模式 · 目标温度 · 风速", detail);
            if (rt.DefOrder.Count == 0)
                return (rt.Controllable ? "支持：按数字模型生成的属性面板" : "暂未识别出可用属性", detail);

            var writable = rt.DefOrder.Where(d => d.Writable).ToList();
            if (writable.Count > 0)
            {
                var items = writable.Take(12).Select(d => $"{d.Label}（{d.Name}）");
                var categoryText = rt.Category == HaierSpecBuilder.CategoryGeneric
                    ? ""
                    : $"品类：{HaierSpecBuilder.TypeNameOf(rt.Category)} · ";
                return ($"{categoryText}支持：{string.Join(" · ", items)}（可写 {writable.Count} 项 / 共 {rt.DefOrder.Count} 项属性）",
                    detail);
            }
            var readable = rt.DefOrder.Take(12).Select(d => $"{d.Label}（{d.Name}）");
            return ($"只读：{string.Join(" · ", readable)}（共 {rt.DefOrder.Count} 项属性）", detail);
        }
    }

    private static string DeviceIdOf(string did) =>
        did.Length > "haier:".Length ? did["haier:".Length..] : "";

    private static bool? TryBool(Dictionary<string, string> attrs, string key)
    {
        if (!attrs.TryGetValue(key, out var v)) return null;
        v = v.Trim().ToLowerInvariant();
        if (v is "true" or "1") return true;
        if (v is "false" or "0") return false;
        return null;
    }

    // ===== 网关推送 =====

    private void OnPushAttributes(string deviceId, Dictionary<string, string> values)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null || values.Count == 0) return;
        lock (rt)
        {
            foreach (var (k, v) in values) rt.Attributes[k] = v;
            rt.Online = true;
            rt.Failures = 0;
            if (rt.LastSnapshot != null && rt.Controllable)
            {
                rt.LastSnapshot = BuildSnapshot(rt);
                // 刚被推送刷新过，允许下一拍直接返回缓存省一次云请求
                Interlocked.Exchange(ref rt.LastReadMs, Environment.TickCount64);
            }
        }
    }

    private void OnPushOnline(string deviceId, bool online)
    {
        Runtime? rt;
        lock (_lock) _devices.TryGetValue(deviceId, out rt);
        if (rt == null) return;
        lock (rt)
        {
            rt.Online = online;
            if (!online)
            {
                rt.LastSnapshot = new DeviceSnapshot { Online = false };
                Interlocked.Exchange(ref rt.LastReadMs, Environment.TickCount64);
            }
            else
            {
                Interlocked.Exchange(ref rt.LastReadMs, 0);
                rt.Failures = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock) ResetSessionLocked();
        _discoverGate.Dispose();
    }
}