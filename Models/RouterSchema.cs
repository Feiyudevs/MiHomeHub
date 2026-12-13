// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>路由器「常用」里的一个开关：WiFi / 访客 WiFi / 指示灯 / 双频合一。</summary>
public sealed partial class RouterSwitchState : ObservableObject
{
    public required string Label { get; init; }
    public int Siid { get; init; }
    public int Piid { get; init; }
    public MijiaDevice? Device { get; init; }

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isBusy;

    /// <summary>至少回读成功过一次。没回读成功时开关停在中间态，不假装关闭。</summary>
    [ObservableProperty] private bool _isKnown;

    public bool IsUnknown => !IsKnown;

    public string TipText => IsKnown ? "开 / 关" : "状态未回读，点一下尝试控制";

    partial void OnIsKnownChanged(bool value)
    {
        OnPropertyChanged(nameof(IsUnknown));
        OnPropertyChanged(nameof(TipText));
    }
}

/// <summary>
/// 从路由器 MIoT 规格解析出的常用开关与连接信息。
/// 不同型号会少一些服务 / 属性（没有访客 WiFi、没有指示灯、没有双频合一），
/// 这里全部按规格生成，不写死 siid/piid；缺失的项不铺行。
/// </summary>
public sealed partial class RouterSchema : ObservableObject
{
    public List<RouterSwitchState> Switches { get; } = new();
    public bool HasSwitches => Switches.Count > 0;

    public SpecPropertyDef? ConnectionProp { get; private set; }
    public SpecPropertyDef? IpProp { get; private set; }
    public SpecPropertyDef? OnlineTimeProp { get; private set; }
    public SpecPropertyDef? WifiNameProp { get; private set; }
    public SpecPropertyDef? ChannelProp { get; private set; }
    public SpecPropertyDef? StatusProp { get; private set; }
    public SpecPropertyDef? FaultProp { get; private set; }

    public bool HasInfo =>
        ConnectionProp != null || IpProp != null || OnlineTimeProp != null ||
        WifiNameProp != null || ChannelProp != null || StatusProp != null || FaultProp != null;

    public bool Valid => HasSwitches || HasInfo;

    [ObservableProperty] private string _connectionText = "—";
    [ObservableProperty] private string _ipText = "—";
    [ObservableProperty] private string _onlineTimeText = "—";
    [ObservableProperty] private string _wifiNameText = "—";
    [ObservableProperty] private string _channelText = "—";
    [ObservableProperty] private string _runStateText = "—";

    /// <summary>至少读到过一项连接信息；一项都没读到时界面直说「暂未上报」，不铺一排「—」。</summary>
    [ObservableProperty] private bool _hasInfoValue;

    /// <summary>所有常用开关都没回读成功：界面提示一句，别让人对着中间的滑块猜。</summary>
    [ObservableProperty] private bool _allSwitchesUnknown;

    // 没读到的行直接收起，不再铺一排「—」
    public bool HasConnection => ConnectionText != "—";
    public bool HasIp => IpText != "—";
    public bool HasOnlineTime => OnlineTimeText != "—";
    public bool HasWifiName => WifiNameText != "—";
    public bool HasChannel => ChannelText != "—";
    public bool HasRunState => RunStateText != "—";

    partial void OnConnectionTextChanged(string value) => OnPropertyChanged(nameof(HasConnection));
    partial void OnIpTextChanged(string value) => OnPropertyChanged(nameof(HasIp));
    partial void OnOnlineTimeTextChanged(string value) => OnPropertyChanged(nameof(HasOnlineTime));
    partial void OnWifiNameTextChanged(string value) => OnPropertyChanged(nameof(HasWifiName));
    partial void OnChannelTextChanged(string value) => OnPropertyChanged(nameof(HasChannel));
    partial void OnRunStateTextChanged(string value) => OnPropertyChanged(nameof(HasRunState));

    private bool _statusKnown;
    private bool _faultKnown;
    private int _statusValue;
    private int _faultValue;

    // 云端读到的值优先；云端没有时用本地 Web 接口兜底，避免整张卡都是「—」
    private string? _mijiaIp;
    private string? _mijiaWifi;

    /// <summary>打开抽屉 / 轮询时要读的属性（同一属性只读一次）。</summary>
    public IEnumerable<(int Siid, int Piid)> PollKeys()
    {
        var seen = new HashSet<(int, int)>();
        foreach (var s in Switches)
            if (seen.Add((s.Siid, s.Piid))) yield return (s.Siid, s.Piid);

        foreach (var p in new[] { ConnectionProp, IpProp, OnlineTimeProp, WifiNameProp, ChannelProp, StatusProp, FaultProp })
            if (p != null && seen.Add((p.Siid, p.Piid))) yield return (p.Siid, p.Piid);
    }

    /// <summary>已在专用面板里出现、且不需要留在高级设置里的属性。</summary>
    private readonly HashSet<(int Siid, int Piid)> _covered = new();
    private void Cover(SpecPropertyDef? p)
    {
        if (p != null) _covered.Add((p.Siid, p.Piid));
    }

    public bool Covers(SpecPropertyDef p) => _covered.Contains((p.Siid, p.Piid));

    /// <summary>回填一轮读取结果：开关只认 bool，信息行只认能解析的值，没读到的保持原样。</summary>
    public void Apply(MijiaDevice device, Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var did = device.TargetDid;
        var gotInfo = false;

        foreach (var s in Switches)
        {
            if (!map.TryGetValue((did, s.Siid, s.Piid), out var raw) || raw == null) continue;
            var on = raw is true;
            if (s.IsOn != on) s.IsOn = on;
            s.IsKnown = true;
        }

        if (IpProp != null && map.TryGetValue((did, IpProp.Siid, IpProp.Piid), out var ip) &&
            ip is string ipText && !string.IsNullOrWhiteSpace(ipText))
        {
            _mijiaIp = ipText.Trim();
            IpText = _mijiaIp;
            gotInfo = true;
        }

        if (OnlineTimeProp != null && map.TryGetValue((did, OnlineTimeProp.Siid, OnlineTimeProp.Piid), out var online) &&
            online != null)
        {
            OnlineTimeText = FormatOnlineTime((int)Math.Round(ToDouble(online)));
            gotInfo = true;
        }

        if (WifiNameProp != null && map.TryGetValue((did, WifiNameProp.Siid, WifiNameProp.Piid), out var ssid) &&
            ssid is string ssidText && !string.IsNullOrWhiteSpace(ssidText))
        {
            _mijiaWifi = ssidText.Trim();
            WifiNameText = _mijiaWifi;
            gotInfo = true;
        }

        if (ChannelProp != null && map.TryGetValue((did, ChannelProp.Siid, ChannelProp.Piid), out var channel) &&
            channel != null)
        {
            ChannelText = ((int)Math.Round(ToDouble(channel))).ToString(CultureInfo.InvariantCulture);
            gotInfo = true;
        }

        if (ConnectionProp != null && map.TryGetValue((did, ConnectionProp.Siid, ConnectionProp.Piid), out var conn) &&
            conn != null)
        {
            ConnectionText = ConnectionLabel(ConnectionProp, conn);
            gotInfo = true;
        }

        if (StatusProp != null && map.TryGetValue((did, StatusProp.Siid, StatusProp.Piid), out var status) &&
            status != null)
        {
            _statusValue = (int)Math.Round(ToDouble(status));
            _statusKnown = true;
            UpdateRunState();
            gotInfo = true;
        }

        if (FaultProp != null && map.TryGetValue((did, FaultProp.Siid, FaultProp.Piid), out var fault) &&
            fault != null)
        {
            _faultValue = (int)Math.Round(ToDouble(fault));
            _faultKnown = true;
            UpdateRunState();
            gotInfo = true;
        }

        if (gotInfo) HasInfoValue = true;
        RefreshSwitchKnowledge();
    }

    /// <summary>开关回读状态变化后刷新「全部未知」提示。</summary>
    public void RefreshSwitchKnowledge() =>
        AllSwitchesUnknown = Switches.Count > 0 && Switches.All(s => !s.IsKnown);

    private void UpdateRunState()
    {
        if (_faultKnown && _faultValue != 0)
        {
            RunStateText = "有故障";
            return;
        }
        if (!_statusKnown && !_faultKnown)
        {
            RunStateText = "—";
            return;
        }
        // 路由器的 status 只有空闲 / 繁忙两档；对用户来说「正常 / 繁忙」比「空闲」更好懂
        RunStateText = _statusKnown && _statusValue == 2 ? "繁忙" : "正常";
    }

    /// <summary>
    /// 本地 Web 接口读到的兜底信息：云端一项都读不到时，
    /// 至少把局域网地址和 WiFi 名称铺上，不整张卡都是「—」。
    /// </summary>
    public void ApplyLocal(string? ip, string? wifiName, bool reachable)
    {
        if (!reachable) return;

        var localIp = string.IsNullOrWhiteSpace(ip) ? null : ip.Trim();
        var localWifi = string.IsNullOrWhiteSpace(wifiName) ? null : wifiName.Trim();

        if (_mijiaIp == null && localIp != null) IpText = localIp;
        if (_mijiaWifi == null && localWifi != null) WifiNameText = localWifi;
        HasInfoValue = true;
    }

    /// <summary>上网方式：优先用规格里的中文选项名，认不出时按常见取值兜底。</summary>
    private static string ConnectionLabel(SpecPropertyDef prop, object raw)
    {
        var value = (int)Math.Round(ToDouble(raw));
        var option = prop.Options.FirstOrDefault(o => o.Value == value);
        if (option != null && !string.IsNullOrWhiteSpace(option.Label)) return option.Label;
        return value switch
        {
            1 => "自动",
            2 => "PPPoE",
            3 => "静态 IP",
            _ => value.ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>在线时长（规格单位是分钟）→「3 天 4 小时 / 2 小时 13 分 / 45 分钟」。</summary>
    public static string FormatOnlineTime(int minutes)
    {
        if (minutes < 0) return "—";
        if (minutes < 60) return $"{minutes} 分钟";
        if (minutes < 1440)
        {
            var hours = minutes / 60;
            var rest = minutes % 60;
            return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分";
        }
        var days = minutes / 1440;
        var dayHours = minutes % 1440 / 60;
        return dayHours == 0 ? $"{days} 天" : $"{days} 天 {dayHours} 小时";
    }

    private static double ToDouble(object? v) => v switch
    {
        double d => d,
        int i => i,
        long l => l,
        float f => f,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0
    };

    private static bool IsWifiService(string name) =>
        name.Equals("wifi", StringComparison.OrdinalIgnoreCase) ||
        (name.Contains("wifi", StringComparison.OrdinalIgnoreCase) &&
         !name.Contains("guest", StringComparison.OrdinalIgnoreCase) &&
         !name.Contains("indicator", StringComparison.OrdinalIgnoreCase));

    private static bool IsGuestWifiService(string name) =>
        name.Contains("guest", StringComparison.OrdinalIgnoreCase);

    private static bool IsIndicatorService(string name) =>
        name.Contains("indicator", StringComparison.OrdinalIgnoreCase);

    /// <summary>按规格生成路由器面板模型；不是路由器或规格里没有任何可用项时返回 null。</summary>
    public static RouterSchema? Build(MijiaDevice device, DeviceSpec spec)
    {
        if (!device.IsRouter) return null;

        var schema = new RouterSchema();

        var wifiOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn && IsWifiService(p.ServiceName));
        var guestOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn && IsGuestWifiService(p.ServiceName));
        var indicatorOn = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.IsOn && IsIndicatorService(p.ServiceName));
        var bandCombine = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.Name == "wifi-band-combine");

        if (wifiOn != null)
        {
            schema.Switches.Add(NewSwitch(device, "WiFi", wifiOn));
            schema.Cover(wifiOn);
        }
        if (guestOn != null)
        {
            schema.Switches.Add(NewSwitch(device, "访客 WiFi", guestOn));
            schema.Cover(guestOn);
        }
        if (indicatorOn != null)
        {
            schema.Switches.Add(NewSwitch(device, "指示灯", indicatorOn));
            schema.Cover(indicatorOn);
        }
        if (bandCombine != null)
        {
            schema.Switches.Add(NewSwitch(device, "双频合一", bandCombine));
            schema.Cover(bandCombine);
        }

        // 主路由服务里的状态字段；个别型号把 IP 放在别的服务，按名字兜底
        static bool InRouterService(SpecPropertyDef p) =>
            p.ServiceName.Equals("router", StringComparison.OrdinalIgnoreCase);

        schema.ConnectionProp = spec.Properties.FirstOrDefault(p => p.Name == "network-connection-type") ??
                               spec.Properties.FirstOrDefault(p => InRouterService(p) && p.Name.Contains("connection-type"));
        schema.IpProp = spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "ip-address");
        schema.OnlineTimeProp = spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "online-time");
        schema.StatusProp = spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "status" && InRouterService(p)) ??
                            spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "status");
        schema.FaultProp = spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "fault" && InRouterService(p)) ??
                           spec.Properties.FirstOrDefault(p => p.Readable && p.Name == "fault");

        // WiFi 名称 / 信道是可写配置：面板里只读展示，但高级设置仍保留可编辑行
        schema.WifiNameProp = spec.Properties.FirstOrDefault(p =>
            p.Readable && p.Name == "wifi-ssid" && IsWifiService(p.ServiceName));
        schema.ChannelProp = spec.Properties.FirstOrDefault(p =>
            p.Readable && p.Name == "wifi-channel" && IsWifiService(p.ServiceName));

        schema.Cover(schema.ConnectionProp);
        schema.Cover(schema.IpProp);
        schema.Cover(schema.OnlineTimeProp);
        schema.Cover(schema.StatusProp);
        schema.Cover(schema.FaultProp);

        schema.RefreshSwitchKnowledge();
        return schema.Valid ? schema : null;
    }

    private static RouterSwitchState NewSwitch(MijiaDevice device, string label, SpecPropertyDef prop) => new()
    {
        Label = label,
        Siid = prop.Siid,
        Piid = prop.Piid,
        Device = device
    };
}
