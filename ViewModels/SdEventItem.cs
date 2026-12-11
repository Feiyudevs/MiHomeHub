// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>SD 卡事件列表的一行：时间、类型、颜色点。</summary>
public partial class SdEventItem : ObservableObject
{
    public SdEventItem(CameraSdEvent ev)
    {
        Event = ev;
        LocalTime = DateTimeOffset.FromUnixTimeSeconds(ev.Start).LocalDateTime;
    }

    public CameraSdEvent Event { get; }
    public DateTime LocalTime { get; }
    public string TimeText => LocalTime.ToString("HH:mm:ss");
    public string TypeText => TypeName(Event.Type);
    public IBrush Accent => new SolidColorBrush(ColorFor(Event.Type));

    [ObservableProperty] private bool _isSelected;

    public static string TypeName(int type) => type switch
    {
        0 => "画面变化",
        1 => "有人",
        2 => "猫",
        3 => "狗",
        4 => "人脸",
        5 => "熟人",
        7 => "哭声",
        8 => "AI 事件",
        17 => "有人靠近",
        19 => "车辆",
        20 => "进区域",
        21 => "出区域",
        22 => "徘徊",
        _ => "事件",
    };

    public static Color ColorFor(int type) => type switch
    {
        1 or 4 or 5 or 17 => Color.Parse("#C2575B"),
        19 => Color.Parse("#B07A3C"),
        7 => Color.Parse("#9B6BC4"),
        20 or 21 or 22 => Color.Parse("#8A6A3E"),
        _ => Color.Parse("#6F8F5A"),
    };
}
