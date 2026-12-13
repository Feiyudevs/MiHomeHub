// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>智能页「定时」列表里的一张卡：排期、下次执行、动作摘要都从模型现算。</summary>
public sealed partial class TimerCardItem : ObservableObject
{
    public required HomeTimer Timer { get; init; }

    public string Name => Timer.DisplayName;

    /// <summary>卡面副标题：排期 + 设备动作一句话。</summary>
    public string Summary => $"{HomeTimerSchedule.DescribeSchedule(Timer)} · {Timer.ActionSummary}";

    [ObservableProperty] private string _statusText = "";

    /// <summary>悬停提示：完整排期、具体下次时刻与全部设备动作。</summary>
    [ObservableProperty] private string _detailTip = "";

    /// <summary>与模型同步的启停态，驱动卡右侧的开关外观。</summary>
    [ObservableProperty] private bool _isEnabled;

    /// <summary>列表每秒刷新一次「还剩多久」，文字没变就不触发绑定。</summary>
    public void Refresh(DateTimeOffset now)
    {
        var status = HomeTimerSchedule.DescribeStatus(Timer, now);
        if (status != StatusText) StatusText = status;

        var tip = HomeTimerSchedule.DescribeDetail(Timer, now);
        if (tip != DetailTip) DetailTip = tip;

        if (IsEnabled != Timer.Enabled) IsEnabled = Timer.Enabled;
    }

    /// <summary>标题栏搜索的命中范围：名称、排期、动作摘要、状态。</summary>
    public bool Matches(string q) =>
        Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
        Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
        StatusText.Contains(q, StringComparison.OrdinalIgnoreCase);
}
