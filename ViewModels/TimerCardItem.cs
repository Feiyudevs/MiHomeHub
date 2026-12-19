// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>智能页「定时」列表里的一张卡：排期、下次执行、动作摘要都从模型现算。</summary>
public sealed partial class TimerCardItem : ObservableObject
{
    public required HomeTimer Timer { get; init; }

    /// <summary>用户给这条定时设的自定义图标；null = 用默认时钟图标。</summary>
    [ObservableProperty] private CustomIcon? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;

    /// <summary>默认时钟图标的不透明度：有自定义图标时隐到 0。</summary>
    public double DefaultIconOpacity => HasCustomIcon ? 0 : 1;

    partial void OnCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(DefaultIconOpacity));
    }

    /// <summary>自定义图标变更后从存储重取。</summary>
    public void ReloadCustomIcon() =>
        CustomIcon = CustomIconStore.Get(CustomIconStore.TimerScope, Timer.Id);

    public static TimerCardItem Wrap(HomeTimer timer) => new()
    {
        Timer = timer,
        CustomIcon = CustomIconStore.Get(CustomIconStore.TimerScope, timer.Id)
    };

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
