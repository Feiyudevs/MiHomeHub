// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Services;

/// <summary>
/// 设备 MIoT 规格解析：优先用云端下发的设备实例规格（带真实 iid），失败再退回公开规格站。
/// 按 spec_type 缓存（同型号共用一份），解析结果驱动通用属性面板与开关通道。
/// </summary>
public static class DeviceSpecService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>规格缓存上限：超出时淘汰最久未使用的条目，避免 DeviceSpec 对象只增不减。</summary>
    private static readonly int MaxSpecCache = 256;

    private static readonly ConcurrentDictionary<string, Lazy<Task<DeviceSpec?>>> Cache = new();

    /// <summary>LRU 访问顺序，用于淘汰最久未使用的规格。</summary>
    private static readonly LinkedList<string> SpecLru = new();
    private static readonly object SpecLruLock = new();

    private static void TouchSpecLru(string key)
    {
        lock (SpecLruLock)
        {
            SpecLru.Remove(key);
            SpecLru.AddLast(key);
            while (SpecLru.Count > MaxSpecCache)
            {
                var old = SpecLru.First!.Value;
                SpecLru.RemoveFirst();
                Cache.TryRemove(old, out _);
            }
        }
    }

    /// <summary>
    /// 内部配置服务（设备信息、场景键位、屏幕保护/整机设置、遥控器配对）不是日常控制项，
    /// 面板展示它们会刷出几十行字符串配置，直接整段跳过。
    /// </summary>
    private static readonly HashSet<string> InternalServices = new(StringComparer.Ordinal)
    {
        "device-information", "scene", "misc", "switch-ext", "default"
    };

    /// <summary>拉取并解析某台设备的规格；同 spec_type 的设备共用一次请求。</summary>
    public static Task<DeviceSpec?> GetAsync(MijiaClient client, MijiaDevice device)
    {
        // 涂鸦这类设备的规格是本地按功能点表合成的：did 不在米家账号里，云端与公开规格站都查不到
        if (ThirdPartyHub.Instance.SpecFor(device.Did) is { Valid: true } thirdParty)
            return Task.FromResult<DeviceSpec?>(thirdParty);

        var key = string.IsNullOrEmpty(device.SpecType) ? device.Did : device.SpecType;
        var task = Cache.GetOrAdd(key, _ => new Lazy<Task<DeviceSpec?>>(() => FetchAsync(client, device, key))).Value;
        // 每次访问都更新 LRU：热门规格留在缓存里，冷门规格优先淘汰
        TouchSpecLru(key);
        return task;
    }

    /// <summary>
    /// 按公开规格类型直接取一份规格（没有绑定具体设备）：拍照识别出型号后反查规格用。
    /// 同样进缓存，和真实设备共用 LRU；只是多一个 "miot|" 前缀，避免和按设备的缓存键撞上。
    /// </summary>
    public static Task<DeviceSpec?> GetByPublicTypeAsync(string specType)
    {
        var type = (specType ?? "").Trim();
        if (type.Length == 0) return Task.FromResult<DeviceSpec?>(null);
        var key = "miot|" + type;
        var task = Cache.GetOrAdd(key, _ => new Lazy<Task<DeviceSpec?>>(() => FetchPublicTypeAsync(type))).Value;
        TouchSpecLru(key);
        return task;
    }

    private static async Task<DeviceSpec?> FetchPublicTypeAsync(string type)
    {
        try
        {
            var url = "https://miot-spec.org/miot-spec-v2/instance?type=" + Uri.EscapeDataString(type);
            var json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var spec = ParseRoot(doc.RootElement);
            if (spec.Valid) return spec;
        }
        catch
        {
            // 404 / 网络失败按查不到处理
        }
        Cache.TryRemove("miot|" + type, out _);
        return null;
    }

    /// <summary>清空全部规格缓存；退出登录时调用，避免跨会话残留 DeviceSpec 对象。</summary>
    public static void Clear()
    {
        Cache.Clear();
        lock (SpecLruLock) SpecLru.Clear();
    }

    private static async Task<DeviceSpec?> FetchAsync(MijiaClient client, MijiaDevice device, string key)
    {
        try
        {
            // 官方中文表先就绪：首次启动会读盘/拉一次，之后同进程直接命中；
            // 最多等 3 秒，网络慢就先按现有数据解析，后台拉完下次打开再命中
            try { await MiotStdLib.EnsureLoadedAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* 标准库没就绪就按现有规格解析，后台拉完下次打开再命中 */ }
            var root = await client.GetSpecAsync(device.Did);
            var spec = ParseRoot(root);
            if (spec.Valid)
            {
                ApplyModelQuirks(spec, device);
                return spec;
            }
        }
        catch
        {
            // 设备级规格可能因离线/权限失败，继续走公开规格
        }

        // 公开规格站：先按上报的 spec_type，再试去掉尾部 ID 的写法；
        // 一些第三方设备（文光汇这类计量插座）列表里根本没有 spec_type，
        // 这时再用 model 反推公开规格地址，否则插座永远只有开关、没有电量/电压读数。
        foreach (var type in PublicSpecTypes(device))
        {
            try
            {
                var url = "https://miot-spec.org/miot-spec-v2/instance?type=" +
                          Uri.EscapeDataString(type);
                var json = await Http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(json);
                var spec = ParseRoot(doc.RootElement);
                if (spec.Valid)
                {
                    ApplyModelQuirks(spec, device);
                    return spec;
                }
            }
            catch
            {
                // 单个地址 404/网络失败继续试下一个候选
            }
        }

        // 型号兜底：像 NOVO 前后双排这类第三方型号，设备级规格拿不到、列表里又可能缺 spec_type，
        // 公开站只认带尾部 ID 的完整 urn（novo-e65:1:0000D031），只能拿型号去公开索引里反查。
        // 索引只在前面几条路全失败时才拉，且按天缓存，不影响常规设备的启动速度。
        if (!string.IsNullOrWhiteSpace(device.Model))
        {
            try
            {
                var type = await FindPublicTypeByModelAsync(device.Model);
                if (!string.IsNullOrEmpty(type))
                {
                    var url = "https://miot-spec.org/miot-spec-v2/instance?type=" +
                              Uri.EscapeDataString(type);
                    var json = await Http.GetStringAsync(url);
                    using var doc = JsonDocument.Parse(json);
                    var spec = ParseRoot(doc.RootElement);
                    if (spec.Valid)
                    {
                        ApplyModelQuirks(spec, device);
                        return spec;
                    }
                }
            }
            catch
            {
                // 索引或公开站不可用：维持旧行为，整台设备按通用面板展示
            }
        }

        Cache.TryRemove(key, out _);
        return null;
    }

    // ===== 公开规格索引（型号 → 完整实例 urn） =====

    private static readonly SemaphoreSlim PublicIndexLock = new(1, 1);
    private static Dictionary<string, string>? _publicTypeByModel;
    private static DateTime _publicIndexFetchedAt;

    private static async Task<string?> FindPublicTypeByModelAsync(string model)
    {
        var map = await LoadPublicIndexAsync().ConfigureAwait(false);
        return map.TryGetValue(model.Trim(), out var type) ? type : null;
    }

    /// <summary>
    /// 拉公开规格站的 released 实例表（约 2 MB，型号 → 完整 urn），缓存到 spec-lib 一天。
    /// 同一型号有多个版本时保留最后一条（接口按发布时间升序）。
    /// </summary>
    private static async Task<Dictionary<string, string>> LoadPublicIndexAsync()
    {
        await PublicIndexLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_publicTypeByModel is not null &&
                DateTime.UtcNow - _publicIndexFetchedAt < TimeSpan.FromHours(24))
                return _publicTypeByModel;

            var path = Path.Combine(AppPaths.Dir, "spec-lib", "public-instances.json");
            try
            {
                if (File.Exists(path) &&
                    DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromHours(24))
                {
                    var cached = ParsePublicIndex(File.ReadAllText(path));
                    if (cached.Count > 0)
                    {
                        _publicTypeByModel = cached;
                        _publicIndexFetchedAt = DateTime.UtcNow;
                        return cached;
                    }
                }
            }
            catch
            {
                // 缓存读坏了就走网络，不阻塞设备加载
            }

            var json = await Http.GetStringAsync("https://miot-spec.org/miot-spec-v2/instances?status=released")
                .ConfigureAwait(false);
            var map = ParsePublicIndex(json);
            if (map.Count > 0)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, json);
                }
                catch
                {
                    // 写不进盘不影响本次使用
                }
            }
            _publicTypeByModel = map;
            _publicIndexFetchedAt = DateTime.UtcNow;
            return map;
        }
        finally
        {
            PublicIndexLock.Release();
        }
    }

    private static Dictionary<string, string> ParsePublicIndex(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("instances", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return map;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var model = el.TryGetProperty("model", out var m) ? m.GetString() : null;
                var type = el.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(type)) continue;
                map[model.Trim()] = type;
            }
        }
        catch
        {
            // 返回格式变了就当没有索引
        }
        return map;
    }

    /// <summary>
    /// 公开规格站可尝试的地址：设备上报的 spec_type、去掉尾部 0000XXXX ID 的写法，
    /// 以及 spec_type 缺失时按 model 反推的插座类规格（厂家-型号、厂家-中段-型号，版本 1/2）。
    /// </summary>
    private static List<string> PublicSpecTypes(MijiaDevice device)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? type)
        {
            if (!string.IsNullOrWhiteSpace(type) && seen.Add(type)) list.Add(type);
        }

        var specType = device.SpecType?.Trim() ?? "";
        Add(specType);
        var parts = specType.Split(':');
        if (parts.Length >= 8) Add(string.Join(':', parts.Take(parts.Length - 1)));

        // 第三方插座常把 spec_type 大类写成 switch，甚至干脆没有 spec_type；
        // 只要图标按型号认成了 socket，就照插座去公开规格站找一份带功率 / 电压的规格
        var isSocket = device.IconKey == "socket";
        if (isSocket)
        {
            var model = (device.Model ?? "").Trim().ToLowerInvariant();
            var segs = model.Split('.');
            if (segs.Length >= 2)
            {
                var names = new List<string> { $"{segs[0]}-{segs[^1]}" };
                if (segs.Length >= 3) names.Add($"{segs[0]}-{string.Join('-', segs.Skip(1))}");
                foreach (var name in names)
                {
                    for (var version = 1; version <= 2; version++)
                        Add($"urn:miot-spec-v2:device:outlet:0000A002:{name}:{version}");
                }
            }
        }

        return list;
    }

    /// <summary>
    /// 个别第三方型号的规格单位与固件上报口径对不上，解析完按型号校准：
    /// 文光汇 v8icwf 的耗电量是 0.01Wh 计数器（1/100000 度），v9wh 是 0.01 度；
    /// 文光汇 v9wh、鑫居 v9xjw 这类同方案（giot 规格）的插座还把功率（高 20 位、0.01W）
    /// 与电压（低 12 位、0.1V）打包在 powert-set 服务的 5.1 data 里，规格只写一句「功率，电压」，
    /// 这里补两条只读读数，否则详情里永远只有开关和耗电量。
    /// </summary>
    internal static void ApplyModelQuirks(DeviceSpec spec, MijiaDevice device)
    {
        var m = (device.Model ?? "").Trim().ToLowerInvariant();
        if (m == "sixwgh.plug.v8icwf")
        {
            SetCounterScale(spec, 0.00001);
        }
        else if (m is "sixwgh.plug.v9wh" or "xjzn.plug.v9xjw")
        {
            SetCounterScale(spec, 0.01);
            if (FindPackedPowerVoltage(spec) is { } data)
            {
                AddPackedProp(spec, data, "electric-power", "功率", "W", 0.01, 31, 12);
                AddPackedProp(spec, data, "voltage", "电压", "V", 0.1, 11, 0);
            }
        }
        else if (LegacyMiioPower.Supports(m))
        {
            // 米家智能插座增强版（chuangmi.plug.v3）：规格里没有功率属性，实时功率只走旧 miIO
            // 局域网协议（get_power）。补一条虚拟功率属性（siid 0，不发云端），轮询时由
            // LegacyMiioPower 读到瓦数后按 (did, 0, 0) 填进读数表，卡片与详情读数卡照常显示。
            AddLegacySocketPowerProp(spec);
        }

        if (device.IsRouter) ApplyRouterQuirks(spec);
    }

    /// <summary>给只能走旧 miIO 协议报功率的插座补一条虚拟功率读数（只读，单位 W，原值即瓦）。</summary>
    private static void AddLegacySocketPowerProp(DeviceSpec spec)
    {
        if (spec.Properties.Any(p => p.Name == "electric-power")) return;
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 0,
            Piid = 0,
            Name = "electric-power",
            Desc = "功率",
            RawDesc = "功率",
            ServiceName = "power-consumption",
            ServiceDesc = "功率",
            ServiceLabel = "",
            Format = "float",
            Readable = true,
            Writable = false,
            Unit = "W",
            UnitScale = 1,
            ValueScale = 1
        });
    }

    /// <summary>
    /// 路由器规格的通病：加密强度 / 发射信号强度 / 接入方式只声明一档空名字的枚举（value=0），
    /// 通用面板会画成一枚写「0」的胶囊，点也没得选。这类读不出人话的项直接收起来；
    /// 能读出中文（如指示灯模式「自动」）的仍保留。
    /// </summary>
    private static void ApplyRouterQuirks(DeviceSpec spec)
    {
        foreach (var p in spec.Properties)
        {
            if (p.Name is "encrypted-strength" or "signal-strength" or "access-mode"
                && p.Options.Count > 0 && !p.HasReadableOptions)
            {
                p.HideFromPanel = true;
            }
        }
    }

    /// <summary>
    /// 打包了功率与电压的那条 data：按服务名找，别死认 siid——同方案的第三方型号
    /// 服务顺序会挪；找不到时再退回 5.1（这两个已知型号都是 5.1）。
    /// </summary>
    private static SpecPropertyDef? FindPackedPowerVoltage(DeviceSpec spec) =>
        spec.Properties.FirstOrDefault(p =>
            p.Readable && p.ServiceName == "powert-set" && p.Name == "data")
        ?? spec.FindProp(5, 1);

    private static void SetCounterScale(DeviceSpec spec, double scale)
    {
        foreach (var p in spec.Properties)
        {
            if (p.Name is "power-consumption" or "energy-consumption" or "power-consume" or "electricity-consumption")
            {
                p.UnitScale = scale;
                p.ValueScale = scale;
            }
        }
    }

    private static void AddPackedProp(DeviceSpec spec, SpecPropertyDef source,
        string name, string desc, string unit, double scale, int highBit, int lowBit)
    {
        if (spec.Properties.Any(p => p.Name == name)) return;
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = source.Siid,
            Piid = source.Piid,
            Name = name,
            Desc = desc,
            RawDesc = desc,
            ServiceName = source.ServiceName,
            ServiceDesc = source.ServiceDesc,
            ServiceLabel = source.ServiceLabel,
            Format = "uint32",
            Readable = true,
            Writable = false,
            Unit = unit,
            UnitScale = 1,
            ValueScale = scale,
            BitHigh = highBit,
            BitLow = lowBit
        });
    }

    /// <summary>兼容 getspec（{services:[…]}）和 miot-spec.org（{services:[…]}）两种外壳。</summary>
    public static DeviceSpec ParseRoot(JsonElement root)
    {
        var spec = new DeviceSpec();
        if (root.ValueKind != JsonValueKind.Object) return spec;
        if (!root.TryGetProperty("services", out var services) || services.ValueKind != JsonValueKind.Array)
            return spec;
        return Parse(services);
    }

    public static DeviceSpec Parse(JsonElement services)
    {
        var spec = new DeviceSpec();
        if (services.ValueKind != JsonValueKind.Array) return spec;

        foreach (var svc in services.EnumerateArray())
        {
            if (svc.ValueKind != JsonValueKind.Object) continue;
            if (!svc.TryGetProperty("type", out var typeEl)) continue;

            var parts = (typeEl.GetString() ?? "").Split(':');
            if (parts.Length < 5 || parts[0] != "urn" || parts[2] != "service") continue;
            var serviceName = parts[3];
            spec.Services.Add(serviceName);
            if (InternalServices.Contains(serviceName)) continue;

            var siid = svc.TryGetProperty("iid", out var siidEl) ? siidEl.GetInt32() : 0;
            if (siid <= 0) continue;
            // 中文 comment 优先（如「灯带」「布窗」「运动状态切换」）；只带英文 description 的设备
            // （chuangmi 摄像机这类贴牌机）先查短名表，再按词表翻译，翻不出来才保留英文
            var svcComment = SpecZh.RawEnglish ? null : ReadText(svc, "comment");
            var svcDescText = ReadText(svc, "description");
            var serviceDesc = SpecZh.Localize(svcComment)
                ?? MiotStdLib.Service(typeEl.GetString())
                ?? SpecZh.TranslateName(serviceName)
                ?? SpecZh.Localize(svcDescText) ?? svcDescText ?? serviceName;
            // 规格原文的服务名单独留一份：净水器一机多芯，属性描述全是「滤芯剩余寿命」，
            // 只有「复合滤芯 PPC / RO400G反渗透滤芯」这种服务名能分清谁是谁。
            var serviceLabel = !string.IsNullOrWhiteSpace(svcComment) ? svcComment.Trim()
                : (svcDescText ?? "").Trim();

            if (svc.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in props.EnumerateArray())
                {
                    var prop = ParseProperty(p, siid, serviceName, serviceDesc, serviceLabel, typeEl.GetString());
                    if (prop != null) spec.Properties.Add(prop);
                }
            }

            if (svc.TryGetProperty("actions", out var acts) && acts.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in acts.EnumerateArray())
                {
                    var action = ParseAction(a, siid, serviceName, serviceDesc);
                    if (action != null) spec.Actions.Add(action);
                }
            }

            if (svc.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in events.EnumerateArray())
                {
                    var evt = ParseEvent(e, siid, serviceName, serviceDesc);
                    if (evt != null) spec.Events.Add(evt);
                }
            }
        }
        return spec;
    }

    private static SpecEventDef? ParseEvent(JsonElement e, int siid, string serviceName, string serviceDesc)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty("type", out var t)) return null;
        var parts = (t.GetString() ?? "").Split(':');
        if (parts.Length < 5 || parts[2] != "event") return null;

        var eiid = e.TryGetProperty("iid", out var eiidEl) ? eiidEl.GetInt32() : 0;
        if (eiid <= 0) return null;

        var args = new List<int>();
        if (e.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in argsEl.EnumerateArray())
            {
                // 规格站给的是 piid 数字数组；个别设备给对象，取 iid
                if (a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var p) && p > 0) args.Add(p);
                else if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("iid", out var ai) && ai.GetInt32() > 0)
                    args.Add(ai.GetInt32());
            }
        }

        // 事件名不做 CleanLabel：中文 comment 里常有「（除钥匙）」这类关键区分信息
        var eventComment = SpecZh.RawEnglish ? null : ReadText(e, "comment");
        var desc = SpecZh.Localize(eventComment)
            ?? MiotStdLib.Event(t.GetString())
            ?? SpecZh.Localize(ReadText(e, "description")) ?? parts[3];
        return new SpecEventDef
        {
            Siid = siid,
            Eiid = eiid,
            Name = parts[3],
            ServiceName = serviceName,
            Desc = desc,
            ServiceDesc = serviceDesc,
            ArgPiids = args
        };
    }

    private static SpecPropertyDef? ParseProperty(JsonElement p, int siid, string serviceName,
        string serviceDesc, string serviceLabel, string? serviceType)
    {
        if (p.ValueKind != JsonValueKind.Object) return null;
        if (!p.TryGetProperty("type", out var t)) return null;
        var parts = (t.GetString() ?? "").Split(':');
        if (parts.Length < 5 || parts[2] != "property") return null;
        var name = parts[3];

        var piid = p.TryGetProperty("iid", out var piidEl) ? piidEl.GetInt32() : 0;
        if (piid <= 0) return null;

        var access = p.TryGetProperty("access", out var acc) && acc.ValueKind == JsonValueKind.Array
            ? acc.EnumerateArray().Select(x => x.GetString()).ToList()
            : new List<string?>();
        var readable = access.Count == 0 || access.Contains("read");
        var writable = access.Contains("write");

        var min = 0d;
        var max = 0d;
        var step = 1d;
        var hasRange = false;
        if (p.TryGetProperty("value-range", out var vr) && ReadRange(vr) is { } range)
        {
            min = range.min;
            max = range.max;
            step = range.step;
            hasRange = true;
        }

        // 中文 comment 优先；纯英文描述走短名表 / 词表翻译。CounterScale 仍用英文原文判单位，
        // 否则「耗电量（单位:1Wh）」被翻成中文后括号里的倍率说明被 CleanLabel 削掉，换算就失真。
        var comment = SpecZh.RawEnglish ? null : ReadText(p, "comment");
        var descText = ReadText(p, "description");
        // 中文 comment（机型自己的叫法）优先；没有就查官方标准库；再退短名表/词表/英文原文
        var rawDesc = SpecZh.Localize(comment)
            ?? MiotStdLib.Property(t.GetString())
            ?? SpecZh.TranslateName(name)
            ?? SpecZh.Localize(descText) ?? descText ?? name;
        // 属性描述也可能带括号技术说明和末尾数字，统一清理
        var desc = CleanLabel(rawDesc);
        var rawUnit = ReadText(p, "unit");
        var format = ReadText(p, "format") ?? "";
        var unitScale = CounterScale(rawUnit, comment ?? descText, name,
            hasRange ? max : 0, hasRange ? step : 0);
        var isCounter = name is "power-consumption" or "energy-consumption" or "power-consume"
            or "electricity-consumption";
        var valueScale = isCounter
            ? unitScale
            : UnitValueScale(name, rawUnit) * PowerUnitScale(name, rawUnit, comment ?? descText,
                hasRange ? step : 0, format);

        // 插座/浴霸等非环境服务里的 temperature 是机身温度，高级设置里别写成「温度」，
        // 免得和房间温湿度混在一起
        var displayDesc = name == "temperature" &&
                          serviceName is "switch" or "on-off-count" or "ptc-bath-heater"
            ? "设备温度"
            : desc;

        var def = new SpecPropertyDef
        {
            Siid = siid,
            Piid = piid,
            Name = name,
            Desc = displayDesc,
            RawDesc = rawDesc,
            ServiceName = serviceName,
            ServiceDesc = serviceDesc,
            ServiceLabel = serviceLabel,
            Format = ReadText(p, "format") ?? "",
            Readable = readable,
            Writable = writable,
            Unit = NormalizeUnit(rawUnit, name),
            UnitScale = unitScale,
            ValueScale = valueScale,
            Min = min,
            Max = max,
            Step = step,
            HasRange = hasRange,
            // RGB 颜色：规格写 unit=rgb，或 color 这类属性给了 24 位值域。界面走色块 + 调色盘
            IsColor = (rawUnit ?? "").Trim().Equals("rgb", StringComparison.OrdinalIgnoreCase)
                || (name is "color" or "light-color" or "rgb-color" && hasRange && max >= 0xFFFFFF)
        };

        if (p.TryGetProperty("value-list", out var vl) && vl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in vl.EnumerateArray())
            {
                if (!item.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number) continue;
                var value = v.TryGetInt32(out var iv) ? iv : (int)v.GetDouble();
                var rawLabel = (SpecZh.RawEnglish ? null : ReadText(item, "comment"))
                    ?? ReadText(item, "description") ?? "";
                var itemDesc = ReadText(item, "description");
                // 官方枚举表按英文标签查；查不到再走手写 Values 词表
                var officialLabel = MiotStdLib.Value(serviceType, name, itemDesc ?? rawLabel)
                    ?? MiotStdLib.Value(serviceType, name, rawLabel);
                // 英文标签（Auto / Not Recording / 1920_1080_20）先中文化
                var localizedLabel = officialLabel ?? SpecZh.LocalizeValue(rawLabel);
                // 清理标签：去掉括号内的技术说明和末尾的数字 ID
                var label = CleanLabel(localizedLabel);
                // 规格里没写 comment/description 时只剩值本身，而 CleanLabel 会把纯数字标签整段削空，
                // 空标签在下拉 / 分段按钮里就是一枚没有字的胶囊，回落到原始数值
                if (string.IsNullOrWhiteSpace(label)) label = value.ToString();
                def.Options.Add(new SpecOptionDef
                {
                    Value = value,
                    Label = label,
                    RawLabel = rawLabel
                });
            }
        }

        // 路由器这类把离散档位写成 value-range 的项：信道 1–14、带宽 20/40 全是滑杆，
        // 既看不出档位也不好拨准。按值域生成下拉 / 分段选项，选中即下发原值。
        if (def.Options.Count == 0 && hasRange)
            def.Options.AddRange(RangeOptions(name, min, max, step));

        return def;
    }

    /// <summary>
    /// 值域型离散档位 → 选项：WiFi 信道逐信道上屏（「信道 1」），信道带宽按 20/40 这类档位。
    /// 只认这两个明确的路由器属性，避免把亮度/色温这类连续量也切成选项。
    /// </summary>
    private static List<SpecOptionDef> RangeOptions(string name, double min, double max, double step)
    {
        var list = new List<SpecOptionDef>();
        if (name == "wifi-channel" && step == 1 && min >= 1 && max <= 64 && max >= min)
        {
            for (var v = (int)Math.Round(min); v <= (int)Math.Round(max); v++)
            {
                list.Add(new SpecOptionDef
                {
                    Value = v,
                    Label = $"信道 {v}",
                    RawLabel = v.ToString(CultureInfo.InvariantCulture)
                });
            }
            return list;
        }

        if (name == "wifi-bandwidth" && step > 0 && max >= min)
        {
            var count = (int)Math.Round((max - min) / step) + 1;
            if (count is < 2 or > 4) return list;
            for (var i = 0; i < count; i++)
            {
                var v = (int)Math.Round(min + i * step);
                list.Add(new SpecOptionDef
                {
                    Value = v,
                    Label = $"{v} MHz",
                    RawLabel = v.ToString(CultureInfo.InvariantCulture)
                });
            }
        }

        return list;
    }

    private static SpecActionDef? ParseAction(JsonElement a, int siid, string serviceName, string serviceDesc)
    {
        if (a.ValueKind != JsonValueKind.Object) return null;
        if (!a.TryGetProperty("type", out var t)) return null;
        var parts = (t.GetString() ?? "").Split(':');
        if (parts.Length < 5 || parts[2] != "action") return null;
        var aiid = a.TryGetProperty("iid", out var aiidEl) ? aiidEl.GetInt32() : 0;
        if (aiid <= 0) return null;

        var inputs = new List<int>();
        if (a.TryGetProperty("in", out var inEl) && inEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var arg in inEl.EnumerateArray())
            {
                // 规格站给的是 piid 数字；个别设备给对象，取 iid
                if (arg.ValueKind == JsonValueKind.Number && arg.TryGetInt32(out var piid) && piid > 0)
                    inputs.Add(piid);
                else if (arg.ValueKind == JsonValueKind.Object &&
                         arg.TryGetProperty("iid", out var ai) && ai.GetInt32() > 0)
                    inputs.Add(ai.GetInt32());
            }
        }

        return new SpecActionDef
        {
            Siid = siid,
            Aiid = aiid,
            Name = parts[3],
            ServiceName = serviceName,
            Desc = SpecZh.Localize(SpecZh.RawEnglish ? null : ReadText(a, "comment"))
                ?? MiotStdLib.Action(t.GetString())
                ?? SpecZh.TranslateName(parts[3])
                ?? SpecZh.Localize(ReadText(a, "description")) ?? ReadText(a, "description") ?? parts[3],
            ServiceDesc = serviceDesc,
            InputCount = inputs.Count,
            Inputs = inputs
        };
    }

    private static (double min, double max, double step)? ReadRange(JsonElement vr)
    {
        if (vr.ValueKind == JsonValueKind.Array)
        {
            var arr = vr.EnumerateArray().ToList();
            if (arr.Count < 2) return null;
            var min = AsDouble(arr[0]);
            var max = AsDouble(arr[1]);
            var step = arr.Count >= 3 ? AsDouble(arr[2]) : 1;
            return (min, max, step <= 0 ? 1 : step);
        }
        if (vr.ValueKind == JsonValueKind.Object &&
            vr.TryGetProperty("min", out var mn) && vr.TryGetProperty("max", out var mx))
        {
            var step = vr.TryGetProperty("step", out var st) ? AsDouble(st) : 1;
            return (AsDouble(mn), AsDouble(mx), step <= 0 ? 1 : step);
        }
        return null;
    }

    private static double AsDouble(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number ? e.GetDouble() : 0;

    private static string? ReadText(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var s = el.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    /// <summary>
    /// 规格里的单位是英文键（percentage / kelvin / celsius），换成界面符号。
    /// 第三方机型常把「没有单位」写成 none / null / n/a / 「-」，这些一律当没写，
    /// 否则电压就成了「650none」这种读不通的字；交回 <see cref="GuessUnit"/> 按属性名补。
    /// </summary>
    private static string NormalizeUnit(string? unit, string name)
    {
        var text = unit?.Trim() ?? "";
        if (text.Length == 0 || IsPlaceholderUnit(text)) return GuessUnit(name);

        var lower = text.ToLowerInvariant();
        // 耗电量统一按「度」展示，倍率由 ValueScale 折算（0.01 度 / 1Wh 计数器都能读对）
        if (name is "power-consumption" or "energy-consumption" or "power-consume" or "electricity-consumption")
        {
            if (lower.Contains("wh") || lower.Contains("千瓦时") || lower.Contains("度")) return "度";
        }

        return lower switch
        {
            "percentage" => "%",
            "kelvin" => "K",
            "celsius" => "℃",
            // arcdegrees 是摄像机画面翻转的角度（0 / 180），和 degrees 一样直接写度符号
            "degrees" or "degree" or "arcdegree" or "arcdegrees" or "deg" => "°",
            "seconds" => "秒",
            "minutes" => "分钟",
            "hours" => "小时",
            "days" => "天",
            "watt" or "watts" => "W",
            "kilowatt" or "kilowatts" or "kw" or "千瓦" =>
                name is "electric-power" or "power" or "surge-power" ? "W" : "kW",
            "volt" or "volts" or "mv" or "毫伏" => "V",
            "ampere" or "amperes" or "ma" or "毫安" => "A",
            "lux" => "lx",
            "勒克斯" => "lx",
            "ppm" => "ppm",
            "microgram-per-cubic-meter" => "µg/m³",
            "mg/m3" or "mg/m³" => "mg/m³",
            "db" => "dB",
            "rgb" => "",
            _ => text
        };
    }

    /// <summary>非耗电量属性里，原始值到展示值的倍率（mA→A、mV→V、kW→W）。</summary>
    private static double UnitValueScale(string name, string? unit)
    {
        var u = (unit ?? "").Trim().ToLowerInvariant();
        if (name is "electric-current" or "current" && (u == "ma" || u.Contains("毫安"))) return 0.001;
        if (name is "voltage" or "electric-voltage" && (u == "mv" || u.Contains("毫伏"))) return 0.001;
        if (name is "electric-power" or "power" or "surge-power" or "active-power"
            && IsKilowattUnit(u)) return 1000;
        // 路由器网速按固件原值（KB/s）存，展示时过 1 兆再由格式化层折成 MB/s
        return 1;
    }

    /// <summary>功率单位是不是千瓦（kw / kilowatt / 千瓦）；kWh、千瓦时是电量单位，不能算进来。</summary>
    private static bool IsKilowattUnit(string u) =>
        (u == "kw" || u is "kilowatt" or "kilowatts" || u.Contains("千瓦"))
        && !u.Contains("kwh") && !u.Contains("千瓦时");

    /// <summary>规格里表示「这个属性没有单位」的占位写法。</summary>
    private static bool IsPlaceholderUnit(string text) =>
        text.Equals("none", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("null", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("na", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("default", StringComparison.OrdinalIgnoreCase) ||
        text is "-" or "—" or "无" or "无单位";

    /// <summary>规格常不给 unit，按属性名补一个展示单位。</summary>
    private static string GuessUnit(string name) => name switch
    {
        "temperature" or "target-temperature" => "℃",
        "relative-humidity" or "humidity" or "battery-level" or "battery" or "charge-progress" => "%",
        "pm2.5" or "pm2.5-density" or "pm10" or "pm10-density" or "pm1" or "pm1-density" => "µg/m³",
        "illuminance" or "illumination" or "light-level" or "light-intensity" => "lx",
        "co2" or "co2-density" => "ppm",
        "hcho" or "hcho-density" => "mg/m³",
        "noise" or "noise-decibel" => "dB",
        "voltage" or "electric-voltage" => "V",
        "electric-current" or "current" => "A",
        "electric-power" or "power" or "surge-power" => "W",
        "power-consumption" or "energy-consumption" => "度",
        // 规格里 unit 是封闭枚举，没有速率单位，路由器固件按 KB/s 上报，这里补上
        "download-speed" or "upload-speed" => "KB/s",
        // 访客 WiFi 限速与实时网速同一口径，也按 KB/s 展示
        "max-upload-speed" or "max-download-speed" => "KB/s",
        "color-temperature" => "K",
        "brightness" => "%",
        "tds-in" or "tds-out" => "ppm",
        "filter-used-flow" or "filter-left-flow" => "L",
        "cumu-flow-out" or "cumu-flow-in" or "flow-out" or "flow-in" => "mL",
        _ => ""
    };

    /// <summary>
    /// 耗电量计数器的单位倍率。MIoT 规格把倍率写进属性描述里（「耗电量（单位:0,01Kwh）」「电量（单位：1Wh）」），
    /// 属性值只是整数计数器：不换算就会把 0.01 度读成 1 度（放 100 倍），把 1Wh 读成 1 度（放 1000 倍）。
    /// 老款墙壁插座的规格常常 unit=none、注释只写「耗电量」，倍率完全没写；这时按值域判断：
    /// 上限过百万是三位小数（0.001 度/格），上限几万是标准 0.01 度/格。
    /// 描述在 <see cref="CleanLabel"/> 前取，括号里的单位说明会被清理掉，所以只看原始描述。
    /// </summary>
    public static double CounterScale(string? unit, string? rawDesc, string name,
        double max = 0, double step = 0)
    {
        if (name is not ("power-consumption" or "energy-consumption" or "power-consume"
            or "electricity-consumption"))
            return 1;

        var text = $"{unit} {rawDesc}".ToLowerInvariant()
            .Replace('，', ',').Replace('：', ':').Replace(" ", "");

        var isKwh = text.Contains("kwh") || text.Contains("kw·h") || text.Contains("千瓦时") || text.Contains("度");
        if (isKwh)
        {
            if (text.Contains("0,001") || text.Contains("0.001")) return 0.001;
            if (text.Contains("0,01") || text.Contains("0.01")) return 0.01;
            return 1;
        }
        // 只写 Wh 没写 kWh 的是瓦时计数器
        if (text.Contains("wh") || text.Contains("瓦时")) return 0.001;

        // 规格一个字都没写：按值域兜底。上限到千万级基本是 0.001 度/格的三位定点数；
        // 65535 这类是米家标准的 0.01 度/格。
        if (max >= 1_000_000) return 0.001;
        if (max >= 10_000) return 0.01;
        if (step > 0 && step < 1 && max >= 1) return step;
        return 1;
    }

    /// <summary>
    /// 瞬时功率的隐含倍率。只有注释明确写了「0.01W / 0.1W」，或整数格式配了小于 1 的 step
    /// 才按定点数折算；不能拿值域上限猜——米家智能插座2 蓝牙网关版的值域写成 0~6553500、
    /// 实际按整数瓦上报，按上限折 0.01 会把 540W 显示成 5.4W。
    /// </summary>
    private static double PowerUnitScale(string name, string? unit, string? rawDesc,
        double step, string format)
    {
        if (name is not ("electric-power" or "power" or "surge-power" or "active-power")) return 1;
        // 千瓦的 1000 倍已在 UnitValueScale 里折算，这里不再叠 step
        if (IsKilowattUnit((unit ?? "").Trim().ToLowerInvariant())) return 1;

        var text = $"{unit} {rawDesc}".ToLowerInvariant()
            .Replace('，', ',').Replace('：', ':').Replace(" ", "");
        if (text.Contains("0,01w") || text.Contains("0.01w") || text.Contains("0,01瓦")
            || text.Contains("0.01瓦")) return 0.01;
        if (text.Contains("0,1w") || text.Contains("0.1w") || text.Contains("0,1瓦")
            || text.Contains("0.1瓦")) return 0.1;
        if (IsIntegerFormat(format) && step > 0 && step < 1) return step;
        return 1;
    }

    /// <summary>规格里的整数格式：raw 本身就是定点计数器，sub-1 的 step 才是「每格几单位」。</summary>
    private static bool IsIntegerFormat(string format) =>
        format.StartsWith("uint", StringComparison.OrdinalIgnoreCase)
        || format.StartsWith("int", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 清理值列表标签和属性描述：去掉括号内的技术说明、冒号后的详细解释、
    /// 末尾的数字 ID，以及包含"字节/bit"等技术性内容的描述，只保留用户友好的名称部分。
    /// </summary>
    private static string CleanLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return label;

        // 官方属性中文常是一整句（「画面翻转角度,用于摄像机倒装时…」），
        // 先按逗号/句号/分号截到第一个短语义，再走后面的括号与关键词清理
        var sentenceIndex = label.IndexOfAny(new[] { ',', '，', '。', '；', ';' });
        if (sentenceIndex > 0)
            label = label[..sentenceIndex];

        // 去掉第一个左括号及其后面的内容（包括全角和半角括号）
        var parenIndex = label.IndexOfAny(new[] { '(', '（' });
        if (parenIndex >= 0)
            label = label[..parenIndex];

        // 去掉冒号及其后面的内容（包括全角和半角冒号）- 用于"节律功能：字节0开关..."这种情况
        var colonIndex = label.IndexOfAny(new[] { ':', '：' });
        if (colonIndex >= 0)
            label = label[..colonIndex];

        // 如果包含技术性关键词（字节、bit、参数、配置等），只保留关键词前面的部分
        var techKeywords = new[] { "字节", "bit", "byte", "参数", "配置", "功能" };
        foreach (var keyword in techKeywords)
        {
            var techIndex = label.IndexOf(keyword, StringComparison.Ordinal);
            if (techIndex > 0)  // 只处理关键词不在开头的情况
            {
                label = label[..techIndex];
                break;
            }
        }

        // 去掉末尾单独的数字 ID（「某某 123」），但保留语义里的数字：
        // PM2.5、Lever0、848*1024 这些不能被削成 PM2.、Lever、848*
        label = label.TrimEnd();
        var lastSpace = label.LastIndexOf(' ');
        if (lastSpace > 0 && lastSpace < label.Length - 1 &&
            label[(lastSpace + 1)..].All(char.IsDigit))
            label = label[..lastSpace].TrimEnd();

        // 限制长度，超出部分用省略号
        const int maxLength = 12;
        if (label.Length > maxLength)
            label = label[..maxLength] + "…";

        return label.Trim();
    }
}
