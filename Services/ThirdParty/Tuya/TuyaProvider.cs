// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>
/// 涂鸦（智能生活 / Tuya Smart）设备接入：云端拿清单与功能点表，读写都走涂鸦 OpenAPI。
/// <para>
/// 为什么不走局域网：灯、开关、传感器在涂鸦体系里大量是 Zigbee / 蓝牙 Mesh，根本没有
/// 6668 端口可连；设备 id 与 local_key 又要先经云端才有。统一走云是本轮唯一能在
/// 「一个账号下的全部设备」范围内成立的做法，局域网直连留到只做 Wi-Fi 设备时再补。
/// </para>
/// <para>
/// 键位是本地合成的：<see cref="TuyaSpecBuilder"/> 把功能点翻成伪 MIoT 规格，
/// 这里维护 siid/piid ↔ DP code 的绑定，读回与下发都在这一层换算。
/// </para>
/// </summary>
public sealed class TuyaProvider : IThirdPartyProvider, IThirdPartyMiotBridge, IThirdPartyAiPanelSource
{
    private const string BrandKey = "tuya";

    /// <summary>同一次轮询里重复读同一台设备时的缓存窗口：云端状态本来就慢，2 秒足够合并。</summary>
    private const long StatusCacheMs = 2_000;

    private readonly object _lock = new();
    private readonly List<ThirdPartyDevice> _devices = new();
    private readonly Dictionary<string, TuyaLayout> _layouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TuyaLayout> _baseLayouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long At, Dictionary<string, JsonNode?> Status)> _status
        = new(StringComparer.OrdinalIgnoreCase);

    private TuyaCloudClient? _cloud;

    public string DidPrefix => "tuya:";

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get { lock (_lock) return _devices.ToList(); }
    }

    /// <summary>保存过的 Access ID（只回显，不含 Secret）。</summary>
    public static string Account => ThirdPartyCredentialStore.Load(BrandKey).GetValueOrDefault("client_id", "");

    /// <summary>保存过的 Secret：设置页回填用，界面上按密码框显示。</summary>
    public static string Secret => ThirdPartyCredentialStore.Load(BrandKey).GetValueOrDefault("secret", "");

    /// <summary>上次选的区域，下拉框按它回填。</summary>
    public static string RegionKey => TuyaCloudClient.RegionKey(
        TuyaCloudClient.ParseRegion(ThirdPartyCredentialStore.Load(BrandKey).GetValueOrDefault("region", "cn")));

    /// <summary>授权过的「智能生活」App 账号 UID：只有它能把项目和用户家里的设备对上。</summary>
    public static string AppUid => ThirdPartyCredentialStore.Load(BrandKey).GetValueOrDefault("app_uid", "");

    public static bool HasCredentials =>
        Account.Length > 0 && Secret.Length > 0;

    /// <summary>
    /// 保存凭据并验证一次：能列出设备才算成功，顺便把清单灌进设备表。
    /// 返回同步到的设备数；<paramref name="detail"/> 是给界面的一句结果说明。
    /// </summary>
    public async Task<(int Count, string Detail)> LoginAsync(
        string clientId, string secret, TuyaRegion region, string appUid, CancellationToken ct)
    {
        var cloud = new TuyaCloudClient(clientId, secret, region, appUid);
        var devices = await cloud.ListDevicesAsync(ct);   // 签名 / 权限不对会在这里抛出

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["client_id"] = clientId.Trim(),
            ["secret"] = secret.Trim(),
            ["region"] = TuyaCloudClient.RegionKey(region),
            ["app_uid"] = (appUid ?? "").Trim(),
        };
        // token 与设备无关，重新登录时一并清掉，避免拿旧区域的 token 打新区域的云
        ThirdPartyCredentialStore.Save(BrandKey, map);

        lock (_lock)
        {
            _cloud = cloud;
            _layouts.Clear();
            _baseLayouts.Clear();
            _status.Clear();
        }

        await RefreshDevicesAsync(cloud, devices, ct);
        return (devices.Count, devices.Count == 0
            ? "连接成功，但这个 App 账号的家里还没有设备：用「智能生活」扫码授权后确认设备和这个账号在同一个家庭"
            : $"连接成功，共 {devices.Count} 台设备");
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        if (!HasCredentials) return 0;

        var cloud = Cloud();
        var devices = await cloud.ListDevicesAsync(ct);
        await RefreshDevicesAsync(cloud, devices, ct);
        return devices.Count;
    }

    private async Task RefreshDevicesAsync(
        TuyaCloudClient cloud, List<TuyaCloudDevice> devices, CancellationToken ct)
    {
        var fresh = new List<ThirdPartyDevice>();
        foreach (var device in devices)
        {
            if (string.IsNullOrEmpty(device.Id)) continue;
            var category = TuyaSpecBuilder.NormalizeCategory(device.Category);

            fresh.Add(new ThirdPartyDevice
            {
                Brand = BrandKey,
                Id = device.Id,
                Name = device.Name,
                // 型号带品牌前缀：图标服务查不到就走矢量图标，不会误用米家的产品图
                Model = string.IsNullOrWhiteSpace(device.ProductName) ? "tuya" : $"tuya.{device.ProductName}",
                Category = category,
                // 同一品类大类下的细分叫法（电热水器 / 燃气热水器这类）留着，卡片与设置页兜底显示用
                TypeName = TuyaDeviceCatalog.Of(device.Category).TypeName,
                Ip = device.Ip,
                Cipher = "云端",
                Controllable = true,
                Note = device.Online ? "" : "离线",
            });
        }

        lock (_lock)
        {
            _devices.Clear();
            _devices.AddRange(fresh);
            // 家庭设备列表本身就带回状态：先垫进缓存，卡片首屏不用再对每台设备发一次 /status
            var now = Environment.TickCount64;
            foreach (var device in devices)
            {
                if (device.Status.Count > 0) _status[device.Id] = (now, device.Status);
            }
            // 已经下线的设备也不再留着旧布局，避免下次上线换了功能点表还在用旧的
            foreach (var id in _layouts.Keys.Except(fresh.Select(d => d.Id), StringComparer.OrdinalIgnoreCase).ToList())
                _layouts.Remove(id);
            foreach (var id in _baseLayouts.Keys.Except(fresh.Select(d => d.Id), StringComparer.OrdinalIgnoreCase).ToList())
                _baseLayouts.Remove(id);
        }

        // 功能点表要在第一次打开面板前就位：轮询的键位是从规格里取的，规格空着就永远不读状态。
        // 只对还没缓存的设备发请求，四路并发，单台失败不阻塞清单。
        var pending = fresh.Where(d =>
        {
            lock (_lock) return !_layouts.ContainsKey(d.Id);
        }).ToList();
        using var gate = new SemaphoreSlim(4);
        var tasks = pending.Select(async device =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await EnsureLayoutAsync(device.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单台拉功能点失败：这台先只有卡，下一轮扫描再试
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        var layout = await EnsureLayoutAsync(deviceId, ct);
        if (layout == null) return null;
        var status = await StatusAsync(deviceId, ct);

        object? Value(int siid, int piid)
        {
            var binding = layout.Find(siid, piid);
            if (binding == null) return null;
            return binding.ToDisplay(status.GetValueOrDefault(binding.Code));
        }

        double? Number(int siid, int piid)
        {
            var binding = layout.Find(siid, piid);
            if (binding == null) return null;
            var display = binding.ToDisplay(status.GetValueOrDefault(binding.Code));
            return display == null ? null : Convert.ToDouble(display);
        }

        var raw = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (code, value) in status)
            raw[code] = value?.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? value.GetValue<string>()
                : value?.ToJsonString();

        return new DeviceSnapshot
        {
            Online = Devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))?.Note != "离线",
            Power = (bool?)Value(2, 1),
            Mode = (int?)Number(2, 2),
            TargetTemp = Number(2, 4),
            FanLevel = (int?)Number(3, 2),
            CurrentTemp = Number(3, 1),
            Raw = raw,
        };
    }

    public Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        // Hub 的固定动作走这里：先翻回本地键位，再交给同一个写入口
        var (siid, piid) = command.Kind switch
        {
            ThirdPartyCommandKind.Power => (2, 1),
            ThirdPartyCommandKind.Mode => (2, 2),
            ThirdPartyCommandKind.TargetTemp => (2, 4),
            ThirdPartyCommandKind.FanLevel => (3, 2),
            _ => (0, 0),
        };
        if (siid == 0)
            throw new NotSupportedException($"涂鸦设备暂不支持这个动作（{command.Kind}）");
        return WritePropAsync(deviceId, siid, piid, command.Value, ct);
    }

    public async Task WritePropAsync(string deviceId, int siid, int piid, object? value, CancellationToken ct)
    {
        var layout = await EnsureLayoutAsync(deviceId, ct)
            ?? throw new NotSupportedException("涂鸦设备功能点表还没拉到，稍后再试");
        var binding = layout.Find(siid, piid)
            ?? throw new NotSupportedException($"涂鸦设备没有对应 siid={siid} piid={piid} 的功能点");
        if (!binding.Writable)
            throw new NotSupportedException($"「{binding.Code}」是只读读数，不能写入");

        var raw = binding.ToRaw(value)
            ?? throw new NotSupportedException($"值 {value} 不在「{binding.Code}」的可选范围里");

        await Cloud().SendCommandsAsync(deviceId, new[] { (binding.Code, raw) }, ct);
        // 写完立刻读会拿到旧值：把这一拍的缓存作废，下一次轮询重新问云端
        lock (_lock) _status.Remove(deviceId);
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

            TuyaLayout? layout;
            Dictionary<string, JsonNode?> status;
            try
            {
                layout = await EnsureLayoutAsync(id, ct);
                if (layout == null) continue;
                status = await StatusAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单台读取失败：这一拍缺这几项，下一拍再读
                continue;
            }

            foreach (var key in group)
            {
                var binding = layout.Find(key.Siid, key.Piid);
                if (binding == null) continue;
                var display = binding.ToDisplay(status.GetValueOrDefault(binding.Code));
                if (display != null) map[key] = display;
            }
        }
    }

    public DeviceSpec? SpecFor(string deviceId)
    {
        lock (_lock)
            return _layouts.TryGetValue(deviceId, out var layout) ? layout.Spec : null;
    }

    public DeviceSpec? AiSpecFor(string deviceId) => SpecFor(deviceId);

    /// <summary>
    /// 没有专用面板的涂鸦品类（窗帘 / 热水器 / 传感器 …）交给 AI 按功能点表生成面板；
    /// 已经有手工面板的 7 大类保持原样，不重复生成。
    /// </summary>
    public bool WantsAiPanel(ThirdPartyDevice device) => AiPanelUnavailableReason(device) is null;

    public string? AiPanelUnavailableReason(ThirdPartyDevice device)
    {
        if (string.IsNullOrEmpty(device.Id)) return "设备信息不完整，无法 AI 优化";
        if (TuyaDeviceCatalog.IsImplemented(device.Category)) return "这台设备已有专用控制面板，无需 AI 优化";
        lock (_lock)
        {
            if (!_layouts.TryGetValue(device.Id, out var layout)) return "还没读取到这台设备的协议字段，稍后再试";
            if (!TuyaSpecBuilder.HasUsefulAiFields(layout)) return "这台设备的协议字段太少，无法生成控制面板";
        }
        return null;
    }

    public ThirdPartyProtocolSheet? BuildAiSheet(ThirdPartyDevice device)
    {
        TuyaLayout? layout;
        IReadOnlyDictionary<string, JsonNode?> status = new Dictionary<string, JsonNode?>();
        lock (_lock)
        {
            if (!_layouts.TryGetValue(device.Id, out layout)) return null;
            if (_status.TryGetValue(device.Id, out var cached)) status = cached.Status;
        }
        return TuyaSpecBuilder.BuildProtocolSheet(layout, device, status);
    }

    public DeviceSpec? ApplyAiPanel(ThirdPartyDevice device, ThirdPartyAiPanelPlan plan)
    {
        lock (_lock)
        {
            if (!_layouts.TryGetValue(device.Id, out var current)) return null;
            var source = _baseLayouts.TryGetValue(device.Id, out var baseLayout) ? baseLayout : current;
            var layout = TuyaSpecBuilder.ApplyAiPanel(source, plan);
            if (layout.Spec.Properties.Count == 0) return null;
            _layouts[device.Id] = layout;
            return layout.Spec;
        }
    }

    public bool HasAiPanel(ThirdPartyDevice device)
    {
        lock (_lock)
            return _layouts.TryGetValue(device.Id, out var layout) && layout.AiGenerated;
    }

    public void ResetAiPanels()
    {
        lock (_lock)
        {
            foreach (var id in _layouts.Keys.ToList())
            {
                if (!_layouts[id].AiGenerated) continue;
                if (_baseLayouts.TryGetValue(id, out var baseLayout)) _layouts[id] = baseLayout;
            }
        }
    }

    /// <summary>空调的本地参数（模式 / 温度 / 风速键位），投影时挂到设备上。</summary>
    public AcControlSchema? AcSchemaFor(string deviceId)
    {
        lock (_lock)
            return _layouts.TryGetValue(deviceId, out var layout) ? layout.AcSchema : null;
    }

    /// <summary>喂食计划的原始 DP（meal_plan）：解码交给 <see cref="TuyaFeederPlan"/>，这里只取缓存。</summary>
    public string MealPlanFor(string deviceId)
    {
        lock (_lock)
        {
            if (!_status.TryGetValue(deviceId, out var cached)) return "";
            if (!cached.Status.TryGetValue("meal_plan", out var raw) || raw is null) return "";
            return raw.ToJsonString().Trim('"');
        }
    }

    /// <summary>设备功能点表里有没有可写的喂食计划（meal_plan，Raw 透传型）。</summary>
    public bool CanEditMealPlan(string deviceId)
    {
        lock (_lock)
        {
            if (!_layouts.TryGetValue(deviceId, out var layout)) return false;
            return layout.Functions.ContainsKey("meal_plan");
        }
    }

    /// <summary>
    /// 下发喂食计划：meal_plan 是 Raw 透传 DP，涂鸦云端要求传 base64 字符串。
    /// 写完清掉状态缓存，下一次读就是设备新回报的计划。
    /// </summary>
    public async Task WriteMealPlanAsync(string deviceId, string rawBase64, CancellationToken ct)
    {
        var layout = await EnsureLayoutAsync(deviceId, ct)
            ?? throw new NotSupportedException("涂鸦设备功能点表还没拉到，稍后再试");
        if (!layout.Functions.ContainsKey("meal_plan"))
            throw new NotSupportedException("这台设备的功能点里没有喂食计划（meal_plan）");

        await Cloud().SendCommandsAsync(deviceId,
            new[] { ("meal_plan", (JsonNode?)JsonValue.Create(rawBase64)) }, ct);
        lock (_lock) _status.Remove(deviceId);
    }

    /// <summary>强制回读一次状态（绕过 2 秒缓存），返回最新的 meal_plan 原始值；保存计划后核对用。</summary>
    public async Task<string> RefreshMealPlanAsync(string deviceId, CancellationToken ct)
    {
        var status = await Cloud().GetStatusAsync(deviceId, ct);
        lock (_lock) _status[deviceId] = (Environment.TickCount64, status);
        return status.TryGetValue("meal_plan", out var raw) && raw is not null
            ? raw.ToJsonString().Trim('"')
            : "";
    }

    /// <summary>一次喂食记录查询的结果：云端能查到的条目（新 → 旧）。</summary>
    public sealed record FeedHistoryResult(
        bool Ok, string Message,
        List<(DateTime Time, string Text, int Portion, bool Manual)> Items);

    private const int FeedLogPageSize = 100;
    private const int FeedLogMaxPages = 10;                     // 免费版 start_row_key 翻页，最多翻 10 页（1000 条）
    private const int FeedCloudDays = 8;                        // 云日志保留近 7 天，多要 1 天兜住边界

    /// <summary>
    /// 喂食记录：设备每次出粮都会上报 feed_report（数值字符串，0 = 投食失败、1–20 = 实际份数），
    /// 手动点「立即喂食」时云端还会多记一条 manual_feed 指令上报——它和随后几秒内的
    /// feed_report 是同一次喂食，有 feed_report 时就只留 feed_report，避免一条喂食显示两行；
    /// 没有 feed_report 的机型再回退显示 manual_feed。
    /// <para>
    /// 涂鸦设备日志需要项目开通「设备日志」权限；云上只保留近 7 天（实测查更早的时间窗返回空），
    /// 窗口内用免费版 start_row_key 翻页把 7 天里的记录全部取回，更早的记录由本机存档补齐。
    /// </para>
    /// </summary>
    public async Task<FeedHistoryResult> ReadFeedHistoryAsync(string deviceId, CancellationToken ct)
    {
        var cloud = _cloud;
        if (cloud is null) return new(false, "还没连上涂鸦云", new());

        var endMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startMs = endMs - FeedCloudDays * 24L * 3600 * 1000;
        try
        {
            var raw = new List<(string Code, DateTime Time, int Portion)>();
            string? rowKey = null;
            for (var page = 0; page < FeedLogMaxPages; page++)
            {
                var result = await cloud.GetDeviceLogsPageAsync(deviceId, ["feed_report", "manual_feed"],
                    FeedLogPageSize, startMs, endMs, rowKey, ct);
                foreach (var (code, eventTime, value) in result.Logs)
                {
                    if (eventTime <= 0) continue;
                    var count = (int)Math.Round(ReadLogNumber(value) ?? 0);
                    if (count <= 0) continue;   // 0 份是投食失败，不算一条喂食
                    raw.Add((code, DateTimeOffset.FromUnixTimeMilliseconds(eventTime).LocalDateTime, count));
                }
                if (!result.HasNext) break;
                rowKey = result.NextRowKey;
            }

            var reports = raw.Where(r => r.Code.Equals("feed_report", StringComparison.OrdinalIgnoreCase)).ToList();
            var manuals = raw.Where(r => r.Code.Equals("manual_feed", StringComparison.OrdinalIgnoreCase)).ToList();
            var items = reports
                .Select(r => (r.Time, Text: $"喂食 {r.Portion} 份", r.Portion, Manual: false))
                .ToList();
            // 手动出粮的指令上报：如果随后 2 分钟内已有一条 feed_report，就是同一次喂食的回报
            foreach (var (_, time, portion) in manuals)
            {
                var backedByReport = reports.Any(r => r.Time >= time && (r.Time - time) <= TimeSpan.FromMinutes(2));
                if (!backedByReport) items.Add((time, $"手动出粮 {portion} 份", portion, true));
            }
            items = items.OrderByDescending(i => i.Time).ToList();

            return new(true, items.Count == 0 ? "近 7 天没有喂食记录" : "", items);
        }
        catch (TuyaApiException ex)
        {
            return new(false, $"读不到设备日志：{ex.Message}（需在涂鸦 IoT 平台给项目开通「设备日志」权限）", new());
        }
        catch (Exception ex)
        {
            return new(false, $"读不到喂食记录：{ex.Message}", new());
        }
    }

    /// <summary>
    /// 日志里的 DP 值：涂鸦云把数值也会塞成字符串（"1" / "true"），
    /// 直接 TryGetValue&lt;double&gt; 会全部落空——喂食记录一条都显示不出来就是这么来的。
    /// </summary>
    private static double? ReadLogNumber(JsonNode? value)
    {
        if (value is null) return null;
        return value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.Number => double.TryParse(value.ToJsonString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? number : null,
            System.Text.Json.JsonValueKind.String => double.TryParse(value.GetValue<string>().Trim(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed : null,
            _ => null,
        };
    }

    /// <summary>
    /// 协议能力摘要（功能点表 + 当前值）：还没拉到表时给两个空串，界面上就不出现调试区。
    /// 当前值取最近一次状态缓存，和面板控件读到的是同一份数据。
    /// </summary>
    public (string Feature, string Detail) ProtocolDebugFor(string deviceId)
    {
        TuyaLayout? layout;
        IReadOnlyDictionary<string, JsonNode?> status = new Dictionary<string, JsonNode?>();
        lock (_lock)
        {
            if (!_layouts.TryGetValue(deviceId, out layout)) return ("", "");
            if (_status.TryGetValue(deviceId, out var cached)) status = cached.Status;
        }
        return TuyaSpecBuilder.DescribeProtocol(layout, status);
    }

    /// <summary>布局按设备缓存：功能点表不会天天变，拉一次够用很久。</summary>
    private async Task<TuyaLayout?> EnsureLayoutAsync(string deviceId, CancellationToken ct)
    {
        lock (_lock)
            if (_layouts.TryGetValue(deviceId, out var cached)) return cached;

        var device = Devices.FirstOrDefault(d =>
            string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device == null) return null;

        var (functions, status) = await Cloud().GetSpecificationsAsync(deviceId, ct);
        var layout = TuyaSpecBuilder.Build(device.Category, functions, status);
        lock (_lock)
        {
            _baseLayouts[deviceId] = layout;
            _layouts[deviceId] = layout;
        }
        return layout;
    }

    /// <summary>状态读一次用 2 秒：轮询里同一台设备可能被卡片与抽屉各问一次。</summary>
    private async Task<Dictionary<string, JsonNode?>> StatusAsync(string deviceId, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        lock (_lock)
        {
            if (_status.TryGetValue(deviceId, out var cached) && now - cached.At < StatusCacheMs)
                return cached.Status;
        }

        var status = await Cloud().GetStatusAsync(deviceId, ct);
        lock (_lock) _status[deviceId] = (now, status);
        return status;
    }

    private TuyaCloudClient Cloud()
    {
        lock (_lock)
        {
            if (_cloud != null) return _cloud;
            var map = ThirdPartyCredentialStore.Load(BrandKey);
            var clientId = map.GetValueOrDefault("client_id", "");
            var secret = map.GetValueOrDefault("secret", "");
            if (clientId.Length == 0 || secret.Length == 0)
                throw new NotSupportedException("还没填涂鸦云的 Access ID / Secret");
            _cloud = new TuyaCloudClient(clientId, secret,
                TuyaCloudClient.ParseRegion(map.GetValueOrDefault("region", "cn")),
                map.GetValueOrDefault("app_uid", ""));
            return _cloud;
        }
    }

    private string DeviceIdOf(string did) =>
        did.Length > DidPrefix.Length ? did[DidPrefix.Length..] : "";
}
