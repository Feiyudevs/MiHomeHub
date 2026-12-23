// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>电子围栏规格里一个成员设备（设备①…设备⑭）的属性编号。</summary>
public sealed class AiniceFenceMemberDef
{
    /// <summary>设备序号：从 1 开始，按 siid 升序排。</summary>
    public int Number { get; init; }
    public int Siid { get; init; }

    /// <summary>规格里的服务名（如「设备①」），取不到时退回「设备N」。</summary>
    public string Label { get; init; } = "";

    public int OnlineStatusPiid { get; init; }
    public int OnlineDurationPiid { get; init; }
    public int OfflineDurationPiid { get; init; }
    public int OfflineIntervalPiid { get; init; }
    public int OnlineModePiid { get; init; }
    public int JoinedGroupPiid { get; init; }
    public int BtCaptureModePiid { get; init; }
    public int BindingInfoPiid { get; init; }
}

/// <summary>
/// AInice 电子围栏传感器（如 aince.sensor_occupy.bt）的「设备群」规格：
/// 一个 device-group 服务记整群状态，后面 5..18 每个 device 服务是一台成员设备。
/// 米家卡片只用 occupancy-status 报「群里有没有人在线」，具体是哪几台在线靠这些服务读。
/// </summary>
public sealed class AiniceFenceSchema
{
    public bool Valid => GroupSiid > 0 && Members.Count > 0;

    public int GroupSiid { get; private init; }
    public int GroupOnlinePiid { get; private init; }
    public int GroupOnlineDurationPiid { get; private init; }
    public int GroupOfflineDurationPiid { get; private init; }
    public int GroupBindingInfoPiid { get; private init; }

    public List<AiniceFenceMemberDef> Members { get; } = new();

    public static AiniceFenceSchema? Build(DeviceSpec spec)
    {
        var groupStatus = spec.Properties.FirstOrDefault(p =>
            p.ServiceName == "device-group" && p.Name == "online-status");
        if (groupStatus == null) return null;
        var groupSiid = groupStatus.Siid;

        var groupProps = spec.Properties.Where(p => p.Siid == groupSiid).ToList();
        var schema = new AiniceFenceSchema
        {
            GroupSiid = groupSiid,
            GroupOnlinePiid = groupStatus.Piid,
            GroupOnlineDurationPiid = groupProps.FirstOrDefault(p => p.Name == "online-duration")?.Piid ?? 0,
            GroupOfflineDurationPiid = groupProps.FirstOrDefault(p => p.Name == "offline-duration")?.Piid ?? 0,
            GroupBindingInfoPiid = groupProps.FirstOrDefault(p => p.Name == "binding-info")?.Piid ?? 0
        };

        // 成员服务：除设备群以外，同时带 online-status 与 binding-info 的服务（服务短名 device）
        var memberSiids = spec.Properties
            .Where(p => p.Siid != groupSiid && p.Name is "online-status" or "binding-info")
            .GroupBy(p => p.Siid)
            .Where(g => g.Any(p => p.Name == "online-status") && g.Any(p => p.Name == "binding-info"))
            .Select(g => g.Key)
            .OrderBy(siid => siid)
            .ToList();

        var number = 0;
        foreach (var siid in memberSiids)
        {
            number++;
            var props = spec.Properties.Where(p => p.Siid == siid).ToList();
            var statusProp = props.FirstOrDefault(p => p.Name == "online-status");
            // 服务名优先取规格原文（comment「设备①」），中文化后也只在拿不到原文时兜底
            var label = statusProp?.ServiceLabel?.Trim() ?? "";
            if (label.Length == 0) label = statusProp?.ServiceDesc?.Trim() ?? "";
            if (label.Length == 0
                || label.Equals(statusProp?.ServiceName, StringComparison.OrdinalIgnoreCase)
                || label is "device" or "Device" or "设备")
                label = $"设备{number}";
            schema.Members.Add(new AiniceFenceMemberDef
            {
                Number = number,
                Siid = siid,
                Label = label,
                OnlineStatusPiid = statusProp?.Piid ?? 0,
                OnlineDurationPiid = props.FirstOrDefault(p => p.Name == "online-duration")?.Piid ?? 0,
                OfflineDurationPiid = props.FirstOrDefault(p => p.Name == "offline-duration")?.Piid ?? 0,
                OfflineIntervalPiid = props.FirstOrDefault(p => p.Name == "offline-interval")?.Piid ?? 0,
                OnlineModePiid = props.FirstOrDefault(p => p.Name == "online-mode")?.Piid ?? 0,
                JoinedGroupPiid = props.FirstOrDefault(p => p.Name == "joined-group")?.Piid ?? 0,
                BtCaptureModePiid = props.FirstOrDefault(p => p.Name == "bt-capture-mode")?.Piid ?? 0,
                BindingInfoPiid = props.FirstOrDefault(p => p.Name == "binding-info")?.Piid ?? 0
            });
        }
        return schema.Valid ? schema : null;
    }

    /// <summary>抽屉关着也持续回读的键：设备群在线状态与各成员的在线 / 时长 / 方式 / 是否进群。</summary>
    public IEnumerable<(int Siid, int Piid)> PollKeys()
    {
        if (GroupOnlinePiid > 0) yield return (GroupSiid, GroupOnlinePiid);
        if (GroupOnlineDurationPiid > 0) yield return (GroupSiid, GroupOnlineDurationPiid);
        if (GroupOfflineDurationPiid > 0) yield return (GroupSiid, GroupOfflineDurationPiid);
        foreach (var m in Members)
        {
            if (m.OnlineStatusPiid > 0) yield return (m.Siid, m.OnlineStatusPiid);
            if (m.OnlineDurationPiid > 0) yield return (m.Siid, m.OnlineDurationPiid);
            if (m.OfflineDurationPiid > 0) yield return (m.Siid, m.OfflineDurationPiid);
            if (m.OnlineModePiid > 0) yield return (m.Siid, m.OnlineModePiid);
            if (m.JoinedGroupPiid > 0) yield return (m.Siid, m.JoinedGroupPiid);
        }
    }

    /// <summary>打开抽屉时一次读齐：在轮询键之外补上绑定信息（用来判断哪几台真的绑了设备）。</summary>
    public IEnumerable<(int Siid, int Piid)> ReadKeys()
    {
        foreach (var key in PollKeys()) yield return key;
        if (GroupBindingInfoPiid > 0) yield return (GroupSiid, GroupBindingInfoPiid);
        foreach (var m in Members)
            if (m.BindingInfoPiid > 0) yield return (m.Siid, m.BindingInfoPiid);
    }

    /// <summary>只读状态 / 时长 / 绑定信息已在「设备群」卡里展示，高级设置不再重复铺；可写配置仍留在高级设置。</summary>
    public bool Covers(SpecPropertyDef p)
    {
        if (p.Name is not ("online-status" or "online-duration" or "offline-duration" or "binding-info"))
            return false;
        if (p.Siid == GroupSiid) return true;
        return Members.Any(m => m.Siid == p.Siid);
    }

    /// <summary>时长文案对齐米家：分钟带「+」（设备按分钟计），满小时 / 天往下取整。</summary>
    public static string FormatDuration(int minutes)
    {
        if (minutes <= 0) return "刚刚";
        if (minutes < 60) return $"{minutes} 分钟+";
        if (minutes < 1440) return $"{minutes / 60} 小时+";
        return $"{minutes / 1440} 天+";
    }

    /// <summary>绑定信息是否算「已绑定」：空值、unknown、全 0 占位都不算。</summary>
    public static bool LooksBound(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || s.Equals("none", StringComparison.OrdinalIgnoreCase)
            || s.Equals("null", StringComparison.OrdinalIgnoreCase)
            || s == "-")
            return false;
        if (s.All(c => c is '0' or ' ' or '-' or ':')) return false;
        return true;
    }

    private static readonly string[] NameKeys =
    {
        "name", "deviceName", "device_name", "alias", "remark", "nickname", "nickName", "备注", "名称"
    };

    /// <summary>
    /// 绑定信息里如果带明文名称（JSON 对象里有 name / 备注 这类字段）就取出来；
    /// 多数固件是加密串，取不到返回 null，界面只显示「设备N」。
    /// </summary>
    public static string? TryExtractName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (!LooksBound(s)) return null;
        if (TryParseJson(s, out var root) && root.ValueKind == JsonValueKind.Object)
            return FindName(root);
        return null;
    }

    /// <summary>整群的绑定信息偶尔可能是一组成员条目（JSON 数组）：按序号抽出名称，抽不到返回空列表。</summary>
    public static List<string?> TryExtractNames(string? raw)
    {
        var names = new List<string?>();
        if (string.IsNullOrWhiteSpace(raw)) return names;
        var s = raw.Trim();
        if (!LooksBound(s) || !TryParseJson(s, out var root)) return names;
        var array = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    array = prop.Value;
                    break;
                }
            }
        }
        if (array.ValueKind != JsonValueKind.Array) return names;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                names.Add(CleanName(item.GetString()));
            else if (item.ValueKind == JsonValueKind.Object)
                names.Add(FindName(item));
            else
                names.Add(null);
        }
        return names;
    }

    private static bool TryParseJson(string s, out JsonElement root)
    {
        root = default;
        try
        {
            using var doc = JsonDocument.Parse(s);
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? FindName(JsonElement obj)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) continue;
            if (!NameKeys.Any(k => string.Equals(k, prop.Name, StringComparison.OrdinalIgnoreCase))) continue;
            var name = CleanName(prop.Value.GetString());
            if (name != null) return name;
        }
        return null;
    }

    private static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim();
        if (!LooksBound(s)) return null;
        return s;
    }
}

/// <summary>设备群列表里的一台成员设备：在线 / 离线、持续时长、上线判定方式与绑定信息。</summary>
public sealed partial class AiniceFenceMemberState : ObservableObject
{
    public AiniceFenceMemberState(AiniceFenceMemberDef def) => Def = def;

    public AiniceFenceMemberDef Def { get; }
    public int Number => Def.Number;
    public string Label => Def.Label;

    /// <summary>至少读到过一次这台设备的状态（没读完全群前不铺行，避免先闪 14 条空行）。</summary>
    [ObservableProperty] private bool _hasState;

    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isJoined;
    [ObservableProperty] private bool _hasBinding;
    [ObservableProperty] private int _onlineMinutes;
    [ObservableProperty] private int _offlineMinutes;
    [ObservableProperty] private int _onlineMode = -1;

    /// <summary>绑定信息里能读出的自定义名称，取不到为空。</summary>
    [ObservableProperty] private string _name = "";

    /// <summary>最近一次读到的绑定信息原文（调试 / 兜底显示用）。</summary>
    public string RawBindingInfo { get; set; } = "";

    /// <summary>进群、在线或绑定了设备才在列表里露出来；14 个槽位里没绑定的空位不占地方。</summary>
    public bool IsVisible => HasState && (IsJoined || IsOnline || HasBinding);

    public string Title => string.IsNullOrWhiteSpace(Name) || Name == Label ? Label : $"{Label} · {Name}";

    public string StatusText => !HasState ? "" : IsOnline ? "在线" : "离线";

    public string DurationText => !HasState
        ? ""
        : AiniceFenceSchema.FormatDuration(IsOnline ? OnlineMinutes : OfflineMinutes);

    /// <summary>在线时蓝牙通道视为已连接（在线判定至少走蓝牙或静态 IP）。</summary>
    public bool BtActive => IsOnline;

    /// <summary>上线判定方式为「蓝牙及静态 IP」时点亮 WiFi 图标；「仅检测蓝牙」只有蓝牙图标亮。</summary>
    public bool WifiActive => IsOnline && OnlineMode == 0;

    partial void OnHasStateChanged(bool value)
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(DurationText));
    }

    partial void OnIsOnlineChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(BtActive));
        OnPropertyChanged(nameof(WifiActive));
    }

    partial void OnOnlineModeChanged(int value) => OnPropertyChanged(nameof(WifiActive));
    partial void OnOnlineMinutesChanged(int value) => OnPropertyChanged(nameof(DurationText));
    partial void OnOfflineMinutesChanged(int value) => OnPropertyChanged(nameof(DurationText));
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(Title));
    partial void OnIsJoinedChanged(bool value) => OnPropertyChanged(nameof(IsVisible));
    partial void OnHasBindingChanged(bool value) => OnPropertyChanged(nameof(IsVisible));
}