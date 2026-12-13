// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 回看左栏按小时折叠的一块：事件模式里装这一小时的事件，全天模式里装这一小时的录像片段。
/// 展开/收起交给外部决定，好让同一列里同时只开一块。
/// </summary>
public sealed partial class SdHourGroup : ObservableObject
{
    private readonly Action<SdHourGroup> _onToggle;

    public SdHourGroup(int hour, string summary, Action<SdHourGroup> onToggle)
    {
        Hour = hour;
        Summary = summary;
        _onToggle = onToggle;
    }

    public int Hour { get; }
    public string HourText => $"{Hour:00}:00";
    public string Summary { get; }
    public ObservableCollection<SdEventItem> Events { get; } = new();
    public ObservableCollection<SdClipItem> Clips { get; } = new();

    [ObservableProperty] private bool _isExpanded;

    [RelayCommand]
    private void Toggle() => _onToggle(this);
}

/// <summary>全天网格里的一段录像：起点时刻 + 时长。</summary>
public sealed partial class SdClipItem : ObservableObject
{
    public SdClipItem(CameraSdFile file) => File = file;

    public CameraSdFile File { get; }
    public string TimeText => File.LocalStart.ToString("HH:mm:ss");
    public string DurationText => TimeSpan.FromSeconds(File.Duration).ToString(@"m\:ss");

    [ObservableProperty] private bool _isSelected;
}
