// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;

namespace MiHomeHub.Models;

/// <summary>
/// 称重详情左侧的一条记录：日期、体重，以及这次有没有身体成分。
/// 列表里只有一条处于选中态，右侧指标跟着它换。
/// </summary>
public sealed partial class ScaleDetailRecordItem : ObservableObject
{
    public ScaleRecord Record { get; init; } = null!;

    /// <summary>「今天 10:10」「昨天 09:41」「9/5 10:10」这种给人看的日期。</summary>
    public string DateText { get; init; } = "";

    /// <summary>记录条上那行短日期：今天 / 昨天 / 9/5；时间留给悬停提示。</summary>
    public string ShortDateText { get; init; } = "";

    public string WeightText { get; init; } = "";

    /// <summary>这次带回了几项成分；0 表示只称了体重。</summary>
    public int CompositionCount { get; init; }

    public bool HasComposition => CompositionCount > 0;

    public string CompositionText => HasComposition ? $"成分 {CompositionCount}" : "仅体重";

    [ObservableProperty] private bool _isSelected;

    public static ScaleDetailRecordItem From(ScaleRecord record, DateTime now)
    {
        var date = record.Time.Date == now.Date
            ? $"今天 {record.Time:HH:mm}"
            : record.Time.Date == now.Date.AddDays(-1)
                ? $"昨天 {record.Time:HH:mm}"
                : record.Time.Year == now.Year
                    ? record.Time.ToString("M/d HH:mm")
                    : record.Time.ToString("yyyy/M/d");

        var shortDate = record.Time.Date == now.Date
            ? "今天"
            : record.Time.Date == now.Date.AddDays(-1)
                ? "昨天"
                : record.Time.Year == now.Year
                    ? record.Time.ToString("M/d")
                    : record.Time.ToString("yyyy/M/d");

        return new ScaleDetailRecordItem
        {
            Record = record,
            DateText = date,
            ShortDateText = shortDate,
            WeightText = $"{record.WeightKg:0.0}",
            CompositionCount = record.CompositionCount
        };
    }
}
