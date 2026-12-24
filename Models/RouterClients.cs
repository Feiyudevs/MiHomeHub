// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;

namespace MiHomeHub.Models;

/// <summary>详情里的一行「名字 + 值」，只铺有值的行。</summary>
public sealed record RouterClientDetail(string Label, string Value);

/// <summary>
/// 路由器下挂的一台设备：列表里一行，点开看详情。
/// 名字 / IP / MAC 都可能缺，缺哪项就不铺哪一行，不拿「—」凑数。
/// </summary>
public sealed partial class RouterClientVm : ObservableObject
{
    public RouterClientVm(RouterClientInfo info)
    {
        Name = string.IsNullOrWhiteSpace(info.Name) ? "未知设备" : info.Name.Trim();
        Ip = info.Ip?.Trim();
        Mac = info.Mac?.Trim();
        IsOnline = info.Online;
        Band = info.Band;
        Signal = info.Signal;
        Company = string.IsNullOrWhiteSpace(info.Company) ? null : info.Company.Trim();
        ModelName = string.IsNullOrWhiteSpace(info.Model) ? null : info.Model.Trim();
        Connection = string.IsNullOrWhiteSpace(info.Connection) ? null : info.Connection.Trim();

        var meta = new List<string>();
        if (Ip != null) meta.Add(Ip);
        if (Company != null) meta.Add(Company);
        MetaText = string.Join(" · ", meta);

        var details = new List<RouterClientDetail>();
        if (Ip != null) details.Add(new("IP 地址", Ip));
        if (Mac != null) details.Add(new("MAC 地址", Mac));
        if (Band != null) details.Add(new("接入方式", Band == "有线" ? "网线直连" : $"{Band} WiFi"));
        if (Signal is { } dbm) details.Add(new("信号强度", $"{dbm} dBm"));
        if (ModelName != null) details.Add(new("型号", ModelName));
        if (Company != null) details.Add(new("厂商", Company));
        Details = details;
    }

    public string Name { get; }
    public string? Ip { get; }
    public string? Mac { get; }
    public string? Company { get; }
    public string? ModelName { get; }
    public string? Connection { get; }
    public int? Signal { get; }
    public bool IsOnline { get; }

    /// <summary>WiFi 频段或「有线」；认不出时为空，界面上不挂标签。</summary>
    public string? Band { get; }

    public bool HasBand => Band != null;
    public bool IsWired => Band == "有线";
    public bool Is5G => Band == "5G";
    public bool Is24G => Band == "2.4G";

    /// <summary>圆形头像里的字：中文取第一个字，英文数字取首字母。</summary>
    public string Initial => Name.Length == 0 ? "?" : Name[..1].ToUpperInvariant();

    /// <summary>列表第二行：IP · 厂商。</summary>
    public string MetaText { get; }

    public bool HasMeta => MetaText.Length > 0;

    /// <summary>离线的那几台压暗一档，在线的一眼能挑出来。</summary>
    public double RowOpacity => IsOnline ? 1 : 0.58;

    public string SignalText => Signal is { } dbm ? $"{dbm} dBm" : "";

    public IReadOnlyList<RouterClientDetail> Details { get; }
    public bool HasDetails => Details.Count > 0;

    /// <summary>点开这一台看 IP / MAC / 型号这些详情。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHint))]
    private bool _isExpanded;

    public string DetailHint => IsExpanded ? "收起" : "详情";
}

/// <summary>
/// 路由器详情的「接入设备」面板：一是台数摘要，二是可展开的设备清单。
/// 清单来自云端 device_list，读失败时只留台数并说明原因，不把整块藏掉。
/// </summary>
public sealed partial class RouterClientsPanel : ObservableObject
{
    public ObservableCollection<RouterClientVm> Items { get; } = new();

    /// <summary>清单默认铺开：点进路由器详情就想知道家里连了哪几台。</summary>
    [ObservableProperty] private bool _isExpanded = true;

    [ObservableProperty] private bool _isLoading;

    /// <summary>「10 台在线 · 共 19 台」；没读到清单时只写台数或「暂未上报」。</summary>
    [ObservableProperty] private string _summaryText = "正在读取…";

    /// <summary>读失败、只拿到台数这类说明；正常时为空。</summary>
    [ObservableProperty] private string? _noteText;

    /// <summary>已经完整读过一次清单，切回来不用再读。</summary>
    public bool Loaded { get; private set; }

    public bool HasItems => Items.Count > 0;
    public bool HasNote => !string.IsNullOrWhiteSpace(NoteText);
    public bool IsEmpty => Loaded && !IsLoading && Items.Count == 0;
    public string ToggleText => IsExpanded ? "收起" : $"查看 {Items.Count} 台";

    partial void OnNoteTextChanged(string? value) => OnPropertyChanged(nameof(HasNote));

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
    }

    public void StartLoading()
    {
        IsLoading = true;
        NoteText = null;
        if (Items.Count == 0) SummaryText = "正在读取接入设备…";
    }

    public void Apply(RouterGatewayReport report)
    {
        Items.Clear();
        foreach (var client in report.Clients.OrderByDescending(c => c.Online).ThenBy(c => c.Name))
            Items.Add(new RouterClientVm(client));

        var online = report.OnlineCount;
        var total = report.TotalCount;
        SummaryText = (online, total) switch
        {
            ({ } on, { } all) when all > on => $"{on} 台在线 · 共 {all} 台",
            ({ } on, _) => $"{on} 台在线",
            _ => "暂未上报"
        };

        NoteText = report.Warnings.Count > 0 ? string.Join("；", report.Warnings) : null;
        if (!report.HasList && total is null or 0 && online is null) NoteText ??= "路由器没有返回接入设备清单。";

        Loaded = true;
        IsLoading = false;
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ToggleText));
    }

    /// <summary>读失败：保留上一次的清单，只补一句说明。</summary>
    public void Fail(string message)
    {
        IsLoading = false;
        NoteText = message;
        if (Items.Count == 0) SummaryText = "暂未上报";
        OnPropertyChanged(nameof(IsEmpty));
    }
}
