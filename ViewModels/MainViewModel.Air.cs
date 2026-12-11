// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 首页「数据看板」里的空气小卡：PM2.5、PM10、甲醛、TVOC、二氧化碳，一项一枚。
///
/// 和温度曲线那类大卡不同，小卡只报当前一个数值，不画曲线：
/// 读数来自规格里的 pm2.5 / pm10 / hcho / tvoc / co2 属性（轮询每 4 拍读一次），
/// 家里没有任何设备能报某个指标时，那枚卡铺一份示例数据并标「预览」。
/// 卡片显隐、排序与大卡共用同一套 key（app.json 里的 trendCards / trendCardOrder）。
/// </summary>
public partial class MainViewModel
{
    public AirCardItem AirPm25 { get; } = new(AirMetrics.Pm25);
    public AirCardItem AirPm10 { get; } = new(AirMetrics.Pm10);
    public AirCardItem AirHcho { get; } = new(AirMetrics.Hcho);
    public AirCardItem AirTvoc { get; } = new(AirMetrics.Tvoc);
    public AirCardItem AirCo2 { get; } = new(AirMetrics.Co2);

    /// <summary>五枚空气小卡，刷新时统一遍历。</summary>
    private IReadOnlyList<AirCardItem> AirCardItems => new[] { AirPm25, AirPm10, AirHcho, AirTvoc, AirCo2 };

    /// <summary>首页实际铺出来的空气小卡数量（用户关掉的、没开的不算）。</summary>
    [ObservableProperty] private int _airCardCount;

    partial void OnAirCardCountChanged(int value)
    {
        // 小卡进的是和看板大卡同一张混排网格：数量变了会影响「并排快捷场景」那条合并行的去留。
        OnPropertyChanged(nameof(ShowTrendQuickRow));
        OnPropertyChanged(nameof(ShowTrendSolo));
        OnPropertyChanged(nameof(ShowQuickScenesSolo));
        OnPropertyChanged(nameof(TrendCardCount));
        OnPropertyChanged(nameof(DataBoardVisible));
    }

    /// <summary>
    /// 重算五枚小卡的读数、档位与来源。每拍跟着 <c>RefreshTrendCards</c> 走一次，
    /// 只在文字真的变了才通知界面，卡片不会整排闪烁。
    /// </summary>
    private void RefreshAirCards()
    {
        RebuildAirSources();
        foreach (var item in AirCardItems)
        {
            var metric = item.Metric;
            var source = IsTrendPreview ? null : PickAirSource(metric);
            var preview = source is null;
            var value = source is not null && source.AirReadings.TryGetValue(metric.Standard, out var reading)
                ? reading
                : metric.PreviewValue;
            var grade = AirMetrics.Grade(metric, value);

            item.IsOn = CardShown(metric.Key);
            item.IsPreview = preview;
            item.ValueText = AirMetrics.FormatValue(metric, value);
            item.GradeText = grade.Label;
            item.IsGood = grade.Tone == AirTone.Good;
            item.IsMild = grade.Tone == AirTone.Mild;
            item.IsPoor = grade.Tone == AirTone.Poor;
            // 卡上不写「示例数据」这种多余的字：示例态只是右下角空着，鼠标移入会浮出「预览」小标
            item.SourceText = preview ? "" : AirSourceLabel(source!);
            item.TipText = AirTip(item, value, grade, source);
        }

        var shown = AirCardItems.Count(item => item.IsOn);
        if (AirCardCount != shown) AirCardCount = shown;
        // 预览说明弹窗与标题标记看的是「有没有铺着的预览卡」，空气小卡也算一份
        OnPropertyChanged(nameof(HasVisibleTrendPreview));
    }

    /// <summary>
    /// 每个指标选一台设备当来源：用户在下拉里选过的那台优先（只要它还在报这个指标），
    /// 没选过或选的那台暂时没读数时自动挑——在线的优先，其次按设备类型（净化器、空气检测仪、
    /// 传感器这类专门测空气的排在普通设备前面），最后按房间 / 名称稳定排序。
    /// 气体浓度不做全屋平均——把两个房间的甲醛平均掉没有意义。
    /// </summary>
    private MijiaDevice? PickAirSource(AirMetric metric)
    {
        var candidates = TrendDevices.Where(d => d.AirReadings.ContainsKey(metric.Standard));
        var saved = AppSettingsStore.GetTrendSource(metric.Key);
        if (saved.Length > 0)
        {
            var chosen = candidates.FirstOrDefault(d => d.TargetDid == saved);
            if (chosen is not null) return chosen;
        }

        return candidates
            .OrderBy(d => d.IsOnline ? 0 : 1)
            .ThenBy(AirSourceRank)
            .ThenBy(d => d.RoomName, DeviceNameComparer)
            .ThenBy(d => d.Name, DeviceNameComparer)
            .FirstOrDefault();
    }

    /// <summary>来源候选的设备签名：设备没变就不重建列表，免得正开着的下拉每拍重播展开动画。</summary>
    private readonly Dictionary<string, string> _airSourceSignatures = new(StringComparer.Ordinal);

    /// <summary>程序内回填 SelectedSource 时不把它当成用户的选择写回配置。</summary>
    private bool _resettingAirSources;

    /// <summary>
    /// 刷新五枚小卡的来源下拉：候选 = 正在报这个指标的设备 + 用户已选中的那台
    /// （读数是一拍一拍陆续回来的，选中的那台还没回包也先留住，等它自己的读数回来接着用）。
    /// 选中的设备真的从当前家庭撤掉了才清掉记忆、回到自动挑选。
    /// </summary>
    private void RebuildAirSources()
    {
        foreach (var item in AirCardItems)
        {
            var metric = item.Metric;
            var saved = AppSettingsStore.GetTrendSource(metric.Key);

            // 设备列表还没上屏（刚启动）时不动用户的选择；上了屏才发现选的那台没了才清。
            // 打开「所有家庭的数据源」后，其他家庭的设备可能还没加载进来，这时先不清
            var pool = TrendDevices.ToList();
            if (saved.Length > 0 && pool.Count > 0 && !DataBoardAllHomes &&
                !pool.Any(d => d.TargetDid == saved))
            {
                AppSettingsStore.SetTrendSource(metric.Key, "");
                saved = "";
            }

            var candidates = pool
                .Where(d => d.AirReadings.ContainsKey(metric.Standard) || d.TargetDid == saved)
                .OrderBy(d => d.IsOnline ? 0 : 1)
                .ThenBy(AirSourceRank)
                .ThenBy(d => d.RoomName, DeviceNameComparer)
                .ThenBy(d => d.Name, DeviceNameComparer)
                .ToList();

            var signature = string.Join(",", candidates.Select(d => $"{d.TargetDid}:{d.RoomName}:{d.Name}"));
            var effective = PickAirSource(metric);
            // 下拉里显示用户选的那台（还在候选里就保留）；没选过就显示当前实际供数的那台
            var selected = saved.Length > 0 && candidates.Any(d => d.TargetDid == saved)
                ? saved
                : effective?.TargetDid ?? "";

            _resettingAirSources = true;
            try
            {
                if (!_airSourceSignatures.TryGetValue(metric.Key, out var old) || old != signature)
                {
                    _airSourceSignatures[metric.Key] = signature;
                    item.SourceOptions = BuildSources(candidates);
                }
                item.CanPickSource = !IsTrendPreview && candidates.Count > 0;
                item.SelectedSource = IsTrendPreview ? "" : selected;
            }
            finally
            {
                _resettingAirSources = false;
            }
        }
    }

    /// <summary>用户在空气小卡下拉里选了一台：写回配置并按新来源重算（程序内回填不触发）。</summary>
    private void OnAirCardItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AirCardItem.SelectedSource)) return;
        if (_resettingAirSources || sender is not AirCardItem item) return;
        AppSettingsStore.SetTrendSource(item.Key, item.SelectedSource);
        RefreshTrendCards();
    }

    private static int AirSourceRank(MijiaDevice d)
    {
        var category = d.CategoryName;
        if (category.Contains("purifier", StringComparison.OrdinalIgnoreCase)) return 0;
        if (category.Contains("air-quality", StringComparison.OrdinalIgnoreCase) ||
            category.Contains("air-monitor", StringComparison.OrdinalIgnoreCase) ||
            category.Contains("sensor", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    /// <summary>卡上那句来源：优先房间（同一个房间里有几台都能读出这个数），没分房间才写设备名。</summary>
    private static string AirSourceLabel(MijiaDevice d)
    {
        var room = (d.RoomName ?? "").Trim();
        return room.Length == 0 || room == "未分配房间" ? d.Name : room;
    }

    private static string AirTip(AirCardItem item, double value, AirGrade grade, MijiaDevice? source)
    {
        var metric = item.Metric;
        // 单位是中文（TVOC 的「指数」）就隔一个空格，避免「8指数」糊在一起
        var gap = metric.Unit.Length > 0 && !char.IsAscii(metric.Unit[0]) ? " " : "";
        var head = $"{metric.Subject} {AirMetrics.FormatValue(metric, value)}{gap}{metric.Unit} · {grade.Label}";
        if (source is null)
            return $"{head} · 示例数据，接入能检测{metric.Subject}的设备后会自动换成真实读数";

        var room = (source.RoomName ?? "").Trim();
        var where = room.Length == 0 || room == "未分配房间" ? source.Name : $"{source.Name}（{room}）";
        return $"{head} · 数据来自 {where}";
    }

    /// <summary>家里有没有能报某个空气指标的设备（编辑弹窗据此判断要不要留那句「暂无设备」）。</summary>
    private bool HasAirMetric(string standard) =>
        TrendDevices.Any(d => d.Spec?.FindMetric(standard) is not null);
}
