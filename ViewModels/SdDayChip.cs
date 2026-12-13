// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.ViewModels;

/// <summary>SD 回看时间轴上方日期横条里的一格：点哪天看哪天。</summary>
public sealed partial class SdDayChip : ObservableObject
{
    public SdDayChip(DateTime date) => Date = date.Date;

    public DateTime Date { get; }
    public string Label => $"{Date.Month}/{Date.Day}";

    [ObservableProperty] private bool _isSelected;
}
