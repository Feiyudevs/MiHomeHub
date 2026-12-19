// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 首页「数据看板」里的体脂秤卡片：最近一次称重的体重 / 体脂率 / BMI，和近 30 天的体重曲线。
/// 数据来自米家 eco 接口（和米家 App 的「历史记录」同一份），半小时补拉一次；本地不伪造历史。
/// </summary>
public partial class MainViewModel
{
    private ScaleHistory _scaleHistory = ScaleHistory.Empty;
    private DateTime _scaleFetchAt = DateTime.MinValue;
    private bool _scaleBusy;
    private bool _applyingScale;

    [ObservableProperty] private bool _hasScale;
    [ObservableProperty] private IReadOnlyList<OptionItem> _scaleSources = Array.Empty<OptionItem>();
    [ObservableProperty] private string _selectedScaleMember = AppSettingsStore.GetTrendSource("scale");
    [ObservableProperty] private string _selectedScaleRange = NormalizeScaleRange(AppSettingsStore.GetTrendSource("scaleRange"));

    /// <summary>体重卡能查的范围：30 天 / 90 天 / 半年 / 1 年，数据一次拉满一年，切换只是换窗口。</summary>
    public IReadOnlyList<OptionItem> ScaleRangeOptions { get; } = new List<OptionItem>
    {
        new() { Label = "30 天", Value = "30" },
        new() { Label = "90 天", Value = "90" },
        new() { Label = "半年", Value = "180" },
        new() { Label = "1 年", Value = "365" }
    };

    [ObservableProperty] private string _scaleTrendValue = "—";
    [ObservableProperty] private string _scaleTrendNote = "";
    [ObservableProperty] private string _scaleTrendMeta = "";
    [ObservableProperty] private string _scaleTrendDelta = "";
    [ObservableProperty] private bool _hasScaleDelta;
    [ObservableProperty] private IReadOnlyList<double> _scaleTrendSeries = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<string> _scaleTrendLabels = Array.Empty<string>();

    /// <summary>点阵每一格的下沿 / 上沿：一格横轴压了多次称重时，画出这一段的波动范围。</summary>
    [ObservableProperty] private IReadOnlyList<double> _scaleTrendLows = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<double> _scaleTrendHighs = Array.Empty<double>();

    /// <summary>带身体成分的那几格：曲线上多套一圈，标出「这次有详情」。</summary>
    [ObservableProperty] private IReadOnlyList<int> _scaleMarkedIndices = Array.Empty<int>();

    /// <summary>最近一次称重有没有身体成分；有才在卡上挂「成分 N 项」的标注。</summary>
    [ObservableProperty] private bool _hasScaleComposition;
    [ObservableProperty] private string _scaleCompositionChip = "";

    /// <summary>有没有真实称重记录：空数据和示例数据时，卡上的「查看详情」不出现。</summary>
    [ObservableProperty] private bool _hasScaleData;

    /// <summary>称重详情浮层：这一次称重的全部身体成分。</summary>
    [ObservableProperty] private bool _isScaleDetailOpen;
    [ObservableProperty] private string _scaleDetailWeight = "";
    [ObservableProperty] private string _scaleDetailTime = "";
    [ObservableProperty] private string _scaleDetailBadge = "";

    /// <summary>体重下方那枚状态（标准 / 偏高 / 偏低…），跟 BMI 走；读不到 BMI 就不挂。</summary>
    [ObservableProperty] private string _scaleDetailStatus = "";
    [ObservableProperty] private bool _hasScaleDetailStatus;
    [ObservableProperty] private bool _scaleDetailStatusGood;
    [ObservableProperty] private bool _scaleDetailStatusWarn;
    [ObservableProperty] private bool _scaleDetailStatusLow;

    /// <summary>「相比上次下降 0.3kg」这类变化说明；第一次称重写「首次记录」。</summary>
    [ObservableProperty] private string _scaleDetailDelta = "";

    /// <summary>BMI / 体脂率两项单独一行大字，和米家报告的头部两宫格对应。</summary>
    [ObservableProperty] private IReadOnlyList<ScaleMetricItem> _scaleDetailKeyMetrics = Array.Empty<ScaleMetricItem>();

    /// <summary>人体成分组成：体水分、脂肪、骨量、蛋白质这些重量项。</summary>
    [ObservableProperty] private IReadOnlyList<ScaleMetricItem> _scaleDetailComposition = Array.Empty<ScaleMetricItem>();

    /// <summary>其余健康指标（内脏脂肪、基础代谢、肌肉率、身体年龄等）。</summary>
    [ObservableProperty] private IReadOnlyList<ScaleMetricItem> _scaleDetailMetrics = Array.Empty<ScaleMetricItem>();

    /// <summary>身体类型参考图的九格（按 BMI × 体脂率铺），当前这格高亮。</summary>
    [ObservableProperty] private IReadOnlyList<ScaleBodyTypeCell> _scaleDetailBodyTypes = Array.Empty<ScaleBodyTypeCell>();

    /// <summary>参考图下面那句：这次落在哪一型，没测体脂就说暂不判断。</summary>
    [ObservableProperty] private string _scaleDetailBodyTypeNote = "";

    /// <summary>底部那行说明：平时讲成分什么时候才有，导出后就换成导出结果。</summary>
    [ObservableProperty] private string _scaleDetailHint = ScaleDetailDefaultHint;
    private const string ScaleDetailDefaultHint = "成分只在光脚上秤、测到阻抗的那次才有；穿袜或只称重只有体重和 BMI。";

    /// <summary>详情浮层顶部的记录条：默认列出全部称重（由旧到新），可切到只看带身体成分的那几次。</summary>
    [ObservableProperty] private IReadOnlyList<ScaleDetailRecordItem> _scaleDetailRecords = Array.Empty<ScaleDetailRecordItem>();

    [ObservableProperty] private bool _scaleDetailOnlyComposed;
    [ObservableProperty] private string _scaleDetailListTitle = "最近称重";

    /// <summary>这批记录里至少有一次带成分；一条都没有时把「只看有成分」置灰。</summary>
    [ObservableProperty] private bool _hasScaleCompositionRecords;

    /// <summary>本次打开时拉到的全部记录（已按时间倒序）；左侧清单按筛选从这里取。</summary>
    private List<ScaleDetailRecordItem> _scaleDetailAll = new();
    [ObservableProperty] private string _scaleTrendRange = "";
    [ObservableProperty] private string _scaleTrendPlaceholder = "正在读取称重记录…";
    [ObservableProperty] private bool _showScaleChart;
    [ObservableProperty] private bool _canPickScaleMember;

    partial void OnHasScaleChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPickScaleRange));
        RaiseTrendRowFlags();
    }

    private static string NormalizeScaleRange(string? raw) =>
        raw is "30" or "90" or "180" or "365" ? raw : "30";

    private int ScaleRangeDays =>
        int.TryParse(SelectedScaleRange, out var days) ? days : 30;

    private static string ScaleWindowText(int days) => days switch
    {
        365 => "近 1 年",
        180 => "近半年",
        _ => $"近 {days} 天"
    };

    partial void OnSelectedScaleRangeChanged(string value)
    {
        AppSettingsStore.SetTrendSource("scaleRange", NormalizeScaleRange(value));
        if (IsTrendPreview)
        {
            ApplyPreviewData();
            return;
        }
        // 预览卡没有真实记录：换范围重画示例曲线，别把卡刷成「还没有称重记录」
        if (IsScalePreview) ApplyScalePreview();
        else ApplyScaleData();
    }

    /// <summary>家里有没有体脂秤（规格是 scale 类设备）。</summary>
    internal static bool IsScaleDevice(MijiaDevice d) =>
        d.SpecType.Contains(":scale:", StringComparison.OrdinalIgnoreCase)
        || d.Model.StartsWith("yunmai.scales", StringComparison.OrdinalIgnoreCase);

    partial void OnSelectedScaleMemberChanged(string value)
    {
        if (_applyingScale) return;
        AppSettingsStore.SetTrendSource("scale", value);
        ApplyScaleData();
    }

    /// <summary>
    /// 半小时补拉一次（称重不是高频数据，没必要跟着设备轮询跑）。
    /// 由 <see cref="RefreshTrendCards"/> 顺手唤起，失败静默——卡片保留上一次的读数。
    /// </summary>
    private async Task EnsureScaleHistoryAsync(bool force = false)
    {
        if (_client is not { } client || _scaleBusy) return;
        if (!force && (DateTime.Now - _scaleFetchAt).TotalMinutes < 30) return;
        if (string.IsNullOrEmpty(client.UserId)) return;

        var device = TrendDevices.FirstOrDefault(IsScaleDevice);
        if (device is null) return;

        _scaleBusy = true;
        try
        {
            var history = await ScaleHistoryService.LoadAsync(client, device.TargetDid, device.Model, days: 365);
            _scaleHistory = history;
            _scaleFetchAt = DateTime.Now;
            ApplyScaleData();
        }
        catch
        {
            // 云端暂时不通就保留上一次的记录，不把卡片刷成空；没拿到过数据时给一句能看懂的话
            _scaleFetchAt = DateTime.Now;
            if (!_scaleHistory.HasAny && !ShowScaleChart)
                ScaleTrendPlaceholder = "暂时读不到称重记录";
        }
        finally
        {
            _scaleBusy = false;
        }
    }

    /// <summary>把拉到的记录摊到卡片上：成员下拉、最近一次读数、近 30 天曲线。</summary>
    private void ApplyScaleData()
    {
        _applyingScale = true;
        try
        {
            var members = _scaleHistory.Members;
            ScaleSources = members
                .Select(m => new OptionItem
                {
                    Label = string.IsNullOrWhiteSpace(m.Name) ? "成员" : m.Name,
                    Value = m.AccountId,
                    Meta = m.IsPrimary ? "主账号" : null
                })
                .ToList();

            var current = members.FirstOrDefault(m => m.AccountId == SelectedScaleMember)
                          ?? members.FirstOrDefault(m => m.IsPrimary)
                          ?? members.FirstOrDefault();

            SelectedScaleMember = current?.AccountId ?? "";
            CanPickScaleMember = members.Count > 1;

            var records = _scaleHistory.Records
                .Where(r => r.AccountId == SelectedScaleMember)
                .OrderBy(r => r.Time)
                .ToList();

            if (records.Count == 0)
            {
                ScaleTrendValue = "—";
                ScaleTrendNote = "";
                ScaleTrendMeta = "";
                ScaleTrendDelta = "";
                HasScaleDelta = false;
                ScaleTrendSeries = Array.Empty<double>();
                ScaleTrendLabels = Array.Empty<string>();
                ScaleTrendLows = Array.Empty<double>();
                ScaleTrendHighs = Array.Empty<double>();
                ScaleMarkedIndices = Array.Empty<int>();
                ScaleTrendRange = "";
                HasScaleComposition = false;
                ScaleCompositionChip = "";
                HasScaleData = false;
                ShowScaleChart = false;
                ScaleTrendPlaceholder = "还没有称重记录";
                return;
            }

            var latest = records[^1];
            ScaleTrendValue = $"{latest.WeightKg:0.0}";
            ScaleTrendNote = TimeText(latest.Time);
            ScaleTrendMeta = latest.HasComposition
                ? $"体脂 {latest.BodyFatPercent:0.0}% · BMI {latest.Bmi:0.0}"
                : (latest.Bmi > 0 ? $"仅体重 · BMI {latest.Bmi:0.0}" : "仅体重");

            // 最近这次带身体成分就挂一枚常显小标：成分只在悬停才看的说明里太容易被漏掉
            HasScaleComposition = latest.CompositionCount > 0;
            ScaleCompositionChip = HasScaleComposition ? $"成分 {latest.CompositionCount} 项" : "";
            HasScaleData = true;

            // 一天只留最后一次：同一天翻来覆去上秤，不该在图上叠出一串锯齿
            var daily = records
                .GroupBy(r => r.Time.Date)
                .Select(g => g.Last())
                .OrderBy(r => r.Time)
                .ToList();

            // 用户选的跨度先按今天取；这一段没记录就把窗口整体后推到最近一次称重，
            // 点数还不够画就把跨度放大——两个月没上秤时，别只剩一张空坐标轴
            var filter = FitScaleWindow(daily, DateTime.Today, ScaleRangeDays);
            var inWindow = daily
                .Where(r => r.Time.Date >= filter.Start && r.Time.Date <= filter.End)
                .ToList();

            // 窗口里只有一段有记录（例如一年只称了两个月）时，横轴收口到首尾称重日：
            // 按整年铺格子会把点全挤到右边，左边一大块空白，看着像卡没铺满
            var window = filter;
            if (inWindow.Count > 0)
            {
                var first = inWindow[0].Time.Date;
                var last = inWindow[^1].Time.Date;
                if ((first - filter.Start).Days >= TrimGapDays || (filter.End - last).Days >= TrimGapDays)
                    window = new ScaleWindow(first, last, (last - first).Days + 1);
            }

            ScaleTrendSeries = ScaleBuckets(inWindow, window, out var lows, out var highs, out var labels, out var marked);
            ScaleTrendLows = lows;
            ScaleTrendHighs = highs;
            ScaleTrendLabels = labels;
            ScaleMarkedIndices = marked;
            ShowScaleChart = inWindow.Count >= 3;
            ScaleTrendPlaceholder = ShowScaleChart
                ? ""
                : $"已记录 {inWindow.Count} 天 · 攒够 3 天后出曲线";

            var min = inWindow.Count > 0 ? inWindow.Min(r => r.WeightKg) : 0;
            var max = inWindow.Count > 0 ? inWindow.Max(r => r.WeightKg) : 0;
            ScaleTrendRange = inWindow.Count >= 2
                ? $"{ScaleRangeText(window, filter)} {min:0.0}–{max:0.0}kg"
                : "";

            if (records.Count >= 2)
            {
                var delta = latest.WeightKg - records[^2].WeightKg;
                ScaleTrendDelta = $"较上次 {delta:+0.0;-0.0;0.0}kg";
                HasScaleDelta = Math.Abs(delta) >= 0.05;
            }
            else
            {
                ScaleTrendDelta = "";
                HasScaleDelta = false;
            }
        }
        finally
        {
            _applyingScale = false;
        }
    }

    /// <summary>实际画出来的那一截：起点、终点、跨度（天）。</summary>
    private readonly record struct ScaleWindow(DateTime Start, DateTime End, int Span);

    /// <summary>可放大的跨度档位，和下拉里的 30 / 90 / 半年 / 1 年对齐。</summary>
    private static readonly int[] ScaleLadder = { 30, 90, 180, 365 };

    /// <summary>一张卡最多铺这么多个点：再多点就叠在一起了，只有超了才让一格横轴代表几天。</summary>
    private const int ScaleMaxBuckets = 30;

    /// <summary>
    /// 让选中的跨度落到真的有称重的那几天上：先按今天取窗；不足 3 天记录就把窗口整体后推到
    /// 最近一次称重；还不够画就往上放大跨度。返回的窗口就是图上实际画的那一段。
    /// </summary>
    private static ScaleWindow FitScaleWindow(IReadOnlyList<ScaleRecord> daily, DateTime today, int preferred)
    {
        var last = daily[^1].Time.Date;
        var span = preferred;
        var end = today;

        if (CountScaleDays(daily, today, span) < 3 && last < today) end = last;

        var count = CountScaleDays(daily, end, span);
        if (count < 3)
        {
            // 只有真的能多出称重日才放大：一年只称过两次，撑成一年也只是两个点
            foreach (var bigger in ScaleLadder)
            {
                if (bigger <= preferred) continue;
                if (CountScaleDays(daily, end, bigger) >= 3) { span = bigger; break; }
            }
        }

        return new ScaleWindow(end.Date.AddDays(-(span - 1)), end.Date, span);
    }

    private static int CountScaleDays(IReadOnlyList<ScaleRecord> daily, DateTime end, int span)
    {
        var start = end.Date.AddDays(-(span - 1));
        var count = 0;
        foreach (var r in daily)
            if (r.Time.Date >= start && r.Time.Date <= end.Date) count++;
        return count;
    }

    /// <summary>
    /// 把窗口里的称重日摊到横轴上：称重日放得下就一天一格，一点落在一个真实的称重日；
    /// 只有多到会挤在一起（超过 <see cref="ScaleMaxBuckets"/> 个点）才按固定天数合并，
    /// 均值做点、区间最低到最高做短竖线。
    /// </summary>
    private static double[] ScaleBuckets(IReadOnlyList<ScaleRecord> daily, ScaleWindow window,
        out double[] lows, out double[] highs, out string[] labels, out int[] marked)
    {
        var span = Math.Max(1, window.Span);

        var inWindow = new List<ScaleRecord>();
        foreach (var r in daily)
        {
            if (r.Time.Date < window.Start || r.Time.Date > window.End) continue;
            inWindow.Add(r);
        }

        var bucketDays = ResolveBucketDays(inWindow, window, span);
        var count = Math.Max(1, (int)Math.Ceiling(span / (double)bucketDays));

        var slots = new List<ScaleRecord>?[count];
        foreach (var r in inWindow)
        {
            var idx = (r.Time.Date - window.Start).Days / bucketDays;
            idx = Math.Clamp(idx, 0, count - 1);
            (slots[idx] ??= new List<ScaleRecord>()).Add(r);
        }

        var averages = new double[count];
        lows = new double[count];
        highs = new double[count];
        labels = new string[count];
        var marks = new List<int>();
        Array.Fill(averages, double.NaN);
        Array.Fill(lows, double.NaN);
        Array.Fill(highs, double.NaN);

        var thisYear = DateTime.Now.Year;
        string DayText(DateTime d) => d.Year == thisYear ? d.ToString("M/d") : d.ToString("yyyy/M/d");

        for (var i = 0; i < count; i++)
        {
            var slot = slots[i];
            if (slot is null)
            {
                // 空格也要有标签：悬停到这片空白时，气泡写的是它代表的那几天
                var from = window.Start.AddDays(i * (double)bucketDays);
                var to = window.Start.AddDays(Math.Min(span, (i + 1) * (double)bucketDays) - 1);
                labels[i] = from == to ? DayText(from) : $"{DayText(from)}–{DayText(to)}";
                continue;
            }

            // 有称重的格子按真实称重日标：一格只压到一天时，别硬写成「8/5–8/6」这两天一段
            var firstDay = slot[0].Time.Date;
            var lastDay = slot[^1].Time.Date;
            labels[i] = firstDay == lastDay ? DayText(firstDay) : $"{DayText(firstDay)}–{DayText(lastDay)}";

            // 这一格里只要有一次是光脚测到成分的，就把这一格标出来
            if (slot.Any(r => r.HasComposition)) marks.Add(i);

            var sum = 0.0;
            var lo = double.MaxValue;
            var hi = double.MinValue;
            foreach (var r in slot)
            {
                sum += r.WeightKg;
                if (r.WeightKg < lo) lo = r.WeightKg;
                if (r.WeightKg > hi) hi = r.WeightKg;
            }
            averages[i] = sum / slot.Count;
            lows[i] = lo;
            highs[i] = hi;
        }

        marked = marks.ToArray();
        return averages;
    }

    /// <summary>
    /// 一格横轴压几天：称重日不超过 <see cref="ScaleMaxBuckets"/> 就一天一格，
    /// 点落在真实称重日上，横轴空着也认；真挤了才从小到大试最小合并天数，刚好压进上限就停。
    /// </summary>
    private static int ResolveBucketDays(IReadOnlyList<ScaleRecord> days, ScaleWindow window, int span)
    {
        var offsets = new List<int>(days.Count);
        foreach (var r in days)
        {
            var offset = (r.Time.Date - window.Start).Days;
            if (offset < 0 || offset >= span || offsets.Contains(offset)) continue;
            offsets.Add(offset);
        }
        if (offsets.Count <= ScaleMaxBuckets) return 1;

        var occupied = new HashSet<int>();
        for (var bucketDays = 2; bucketDays < span; bucketDays++)
        {
            occupied.Clear();
            foreach (var offset in offsets) occupied.Add(offset / bucketDays);
            if (occupied.Count <= ScaleMaxBuckets) return bucketDays;
        }
        return span;
    }

    /// <summary>
    /// 卡片右侧的窗口说明：请求的那段从头到尾都有记录就写「近 30 天」，
    /// 后推或收口过就写实际画出来的日期段，别让「近 1 年」指着一个两个月的横轴。
    /// </summary>
    private static string ScaleRangeText(ScaleWindow window, ScaleWindow filter) =>
        window.Start == filter.Start && window.End == filter.End && filter.End.Date == DateTime.Today
            ? ScaleWindowText(window.Span)
            : DateRangeText(window.Start, window.End);

    /// <summary>日期段：同年只写 M/d，跨年给起点补上年份。</summary>
    private static string DateRangeText(DateTime start, DateTime end)
    {
        var head = start.Year == DateTime.Now.Year ? start.ToString("M/d") : start.ToString("yyyy/M/d");
        return $"{head}–{end:M/d}";
    }

    private static string TimeText(DateTime time)
    {
        var now = DateTime.Now;
        if (time.Date == now.Date) return $"今天 {time:HH:mm} 称重";
        if (time.Date == now.Date.AddDays(-1)) return $"昨天 {time:HH:mm} 称重";
        if ((now.Date - time.Date).TotalDays < 7) return $"{time:MM-dd HH:mm} 称重";
        return $"{time:MM-dd} 称重";
    }

    /// <summary>
    /// 打开「称重详情」：日期胶囊从左到右按时间由旧到新排，最新的在最右边并默认选中。
    /// 清单默认列出全部称重（含只有体重的那几次），点「只看有成分」才筛到带身体成分的。
    /// </summary>
    [RelayCommand]
    private void OpenScaleDetail()
    {
        var all = _scaleHistory.Records
            .Where(r => r.AccountId == SelectedScaleMember)
            .OrderBy(r => r.Time)
            .TakeLast(60)
            .Select(r => ScaleDetailRecordItem.From(r, DateTime.Now))
            .ToList();
        if (all.Count == 0) return;

        _scaleDetailAll = new List<ScaleDetailRecordItem>();
        ScaleDetailOnlyComposed = false;
        _scaleDetailAll = all;
        ScaleDetailHint = ScaleDetailDefaultHint;
        HasScaleCompositionRecords = all.Any(r => r.HasComposition);
        RebuildDetailList(keep: null);
        IsScaleDetailOpen = true;
    }

    partial void OnScaleDetailOnlyComposedChanged(bool value)
    {
        if (_scaleDetailAll.Count == 0) return;
        RebuildDetailList(ScaleDetailRecords.FirstOrDefault(r => r.IsSelected));
    }

    /// <summary>
    /// 按当前筛选重建左侧清单（由旧到新）；<paramref name="keep"/> 还在清单里就继续选中它，
    /// 否则落到最新的那条上。
    /// </summary>
    private void RebuildDetailList(ScaleDetailRecordItem? keep)
    {
        // 一条成分记录都没有时，「只看有成分」没有意义：按全部列出，标题也照实写
        var onlyComposed = ScaleDetailOnlyComposed && _scaleDetailAll.Any(r => r.HasComposition);
        var filtered = onlyComposed
            ? _scaleDetailAll.Where(r => r.HasComposition).ToList()
            : new List<ScaleDetailRecordItem>(_scaleDetailAll);

        ScaleDetailRecords = filtered;
        ScaleDetailListTitle = onlyComposed
            ? $"有成分的称重 · {filtered.Count} 次"
            : $"最近称重 · {filtered.Count} 次";

        var target = keep is not null && filtered.Contains(keep) ? keep : filtered[^1];
        SelectDetail(target);
    }

    /// <summary>左侧记录清单里点了某一天：右侧整块换成那次的读数。</summary>
    [RelayCommand]
    private void SelectScaleDetailRecord(ScaleDetailRecordItem? item)
    {
        if (item is null) return;
        SelectDetail(item);
    }

    private void SelectDetail(ScaleDetailRecordItem item)
    {
        foreach (var record in ScaleDetailRecords)
            record.IsSelected = ReferenceEquals(record, item);

        var scale = item.Record;
        var member = _scaleHistory.Members.FirstOrDefault(m => m.AccountId == scale.AccountId);
        ScaleDetailWeight = $"{scale.WeightKg:0.0}";
        ScaleDetailTime = string.IsNullOrWhiteSpace(member?.Name)
            ? $"{scale.Time:yyyy-MM-dd HH:mm} 称重"
            : $"{member.Name} · {scale.Time:yyyy-MM-dd HH:mm} 称重";
        ScaleDetailBadge = scale.CompositionCount > 0
            ? $"光脚测量 · {scale.CompositionCount} 项成分"
            : "仅体重";

        var status = BmiStatus(scale.Bmi);
        ScaleDetailStatus = status?.Text ?? "";
        HasScaleDetailStatus = status is not null;
        ScaleDetailStatusGood = status?.Tone == "good";
        ScaleDetailStatusWarn = status?.Tone == "warn";
        ScaleDetailStatusLow = status?.Tone == "low";
        ScaleDetailDelta = BuildScaleDelta(scale);

        var groups = BuildScaleMetrics(scale);
        ScaleDetailKeyMetrics = groups.Key;
        ScaleDetailComposition = groups.Composition;
        ScaleDetailMetrics = groups.Health;

        var (cells, note) = BuildBodyType(scale);
        ScaleDetailBodyTypes = cells;
        ScaleDetailBodyTypeNote = note;
    }

    /// <summary>参考图的九宫格，按「BMI 从高到低 × 体脂率从低到高」铺；两轴都读得到才高亮。</summary>
    private static readonly string[,] BodyTypeNames =
    {
        { "运动员型", "偏胖", "肥胖" },
        { "肌肉型", "健康型", "偏胖" },
        { "苗条肌肉型", "苗条型", "隐形肥胖" }
    };

    private static (IReadOnlyList<ScaleBodyTypeCell> Cells, string Note) BuildBodyType(ScaleRecord r)
    {
        var row = r.Bmi <= 0 ? -1 : r.Bmi >= 24 ? 0 : r.Bmi >= 18.5 ? 1 : 2;
        var column = r.BodyFatPercent <= 0 ? -1 : r.BodyFatPercent < 10 ? 0 : r.BodyFatPercent <= 20 ? 1 : 2;

        var cells = new List<ScaleBodyTypeCell>(9);
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                cells.Add(new ScaleBodyTypeCell
                {
                    Name = BodyTypeNames[i, j],
                    IsCurrent = i == row && j == column
                });
            }
        }

        // 只称了体重的那次没有体脂率，横轴定不下来，就不硬指一格
        var note = row < 0 || column < 0
            ? "这次没测体脂，身体类型暂不判断"
            : $"这次属于「{BodyTypeNames[row, column]}」";
        return (cells, note);
    }

    /// <summary>相比这次之前那次称重的变化；第一次称重就照实写「首次记录」。</summary>
    private string BuildScaleDelta(ScaleRecord scale)
    {
        var same = _scaleHistory.Records
            .Where(r => r.AccountId == scale.AccountId)
            .OrderBy(r => r.Time)
            .ToList();

        var index = -1;
        for (var i = 0; i < same.Count; i++)
        {
            if (same[i].Time != scale.Time) continue;
            index = i;
            break;
        }
        if (index <= 0) return "首次记录";

        var previous = same[index - 1];
        var diff = scale.WeightKg - previous.WeightKg;
        if (Math.Abs(diff) < 0.05) return "与上次持平";

        var days = (scale.Time.Date - previous.Time.Date).Days;
        var when = days <= 1 ? "上次" : $"{days} 天前";
        return $"相比{when}{(diff > 0 ? "上升" : "下降")} {Math.Abs(diff):0.0}kg";
    }

    /// <summary>体重状态：按中国成人 BMI 分段给一句，和米家报告上那枚小标同一个意思。</summary>
    private static ScaleStatus? BmiStatus(double bmi) => bmi switch
    {
        <= 0 => null,
        < 18.5 => new ScaleStatus("偏低", "low"),
        < 24 => new ScaleStatus("标准", "good"),
        < 28 => new ScaleStatus("偏高", "warn"),
        _ => new ScaleStatus("肥胖", "warn")
    };

    /// <summary>内脏脂肪等级：9 级以内算标准，10–14 偏高，15 级以上提醒一下。</summary>
    private static ScaleStatus? VisceralStatus(double level) => level switch
    {
        <= 0 => null,
        <= 9 => new ScaleStatus("标准", "good"),
        <= 14 => new ScaleStatus("偏高", "warn"),
        _ => new ScaleStatus("警惕", "warn")
    };

    /// <summary>卡片右下角那枚状态文字，色调只有 good / warn / low 三档。</summary>
    private readonly record struct ScaleStatus(string Text, string Tone);

    [RelayCommand]
    private void CloseScaleDetail() => IsScaleDetailOpen = false;

    /// <summary>导出时的默认文件名：体重记录-成员-日期.csv，成员名里的非法字符换成下划线。</summary>
    public string ScaleCsvSuggestedName()
    {
        var member = _scaleHistory.Members.FirstOrDefault(m => m.AccountId == SelectedScaleMember);
        var name = string.IsNullOrWhiteSpace(member?.Name) ? "成员" : member.Name.Trim();
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        return $"体重记录-{name}-{DateTime.Now:yyyyMMdd}.csv";
    }

    /// <summary>
    /// 把当前成员的称重记录写成 CSV：界面挑好保存位置后调用。
    /// 带 BOM 的 UTF-8，Excel 直接双击打开不会乱码；只读云端已有记录，不写任何数据。
    /// </summary>
    public void ExportScaleCsv(string path)
    {
        try
        {
            File.WriteAllText(path, BuildScaleCsv(), new UTF8Encoding(true));
            ScaleDetailHint = "已导出：" + Path.GetFileName(path);
            Log($"已导出称重记录：{path}");
            RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            ScaleDetailHint = "导出失败：" + ex.GetBaseException().Message;
            Log("导出称重记录失败：" + ex.GetBaseException().Message);
        }
    }

    private string BuildScaleCsv()
    {
        var member = _scaleHistory.Members.FirstOrDefault(m => m.AccountId == SelectedScaleMember);
        var name = string.IsNullOrWhiteSpace(member?.Name) ? "成员" : member.Name.Trim();

        var sb = new StringBuilder();
        sb.AppendLine("成员,称重时间,体重(kg),BMI,体脂率(%),内脏脂肪(级),基础代谢(kcal),骨骼肌率(%),肌肉量(kg),体水分(%),蛋白质(%),骨量(kg),脂肪量(kg),去脂体重(kg),身体年龄(岁),腰臀比,标准体重(kg),水分量(kg),蛋白质重量(kg),骨骼肌指数");

        // 按界面的顺序由新到旧；「只看有成分」只是浏览用的筛选，导出仍给全部记录，别把仅体重的行悄悄丢掉
        var records = _scaleHistory.Records
            .Where(r => r.AccountId == SelectedScaleMember)
            .OrderByDescending(r => r.Time);

        foreach (var r in records)
        {
            string[] cells =
            {
                name,
                r.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                ScaleCsvNumber(r.WeightKg, "0.0"),
                ScaleCsvNumber(r.Bmi, "0.0"),
                ScaleCsvNumber(r.BodyFatPercent, "0.0"),
                ScaleCsvNumber(r.VisceralFatLevel, "0"),
                ScaleCsvNumber(r.BasalMetabolism, "0"),
                ScaleCsvNumber(r.SkeletalMusclePercent, "0.0"),
                ScaleCsvNumber(r.MuscleMassKg, "0.0"),
                ScaleCsvNumber(r.BodyWaterPercent, "0.0"),
                ScaleCsvNumber(r.ProteinPercent, "0.0"),
                ScaleCsvNumber(r.BoneMassKg, "0.0"),
                ScaleCsvNumber(r.FatMassKg, "0.0"),
                ScaleCsvNumber(r.FatFreeMassKg, "0.0"),
                ScaleCsvNumber(r.BodyAge, "0"),
                ScaleCsvNumber(r.WaistHipRatio, "0.00"),
                ScaleCsvNumber(r.StandardWeightKg, "0.0"),
                ScaleCsvNumber(r.WaterMassKg, "0.0"),
                ScaleCsvNumber(r.ProteinMassKg, "0.0"),
                ScaleCsvNumber(r.SkeletalMuscleIndex, "0.0")
            };
            sb.AppendLine(string.Join(",", cells.Select(ScaleCsvCell)));
        }

        return sb.ToString();
    }

    /// <summary>这次没测到的项留空，不拿 0 冒充读数；小数点固定用「.」，别跟着系统语言变逗号。</summary>
    private static string ScaleCsvNumber(double value, string format) =>
        value > 0 ? value.ToString(format, CultureInfo.InvariantCulture) : "";

    private static string ScaleCsvCell(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    /// <summary>
    /// 按米家报告的读法分三组：带状态的三项（BMI / 体脂率 / 内脏脂肪）、人体成分组成（几项重量）、其余健康指标。
    /// 没测到的项留「—」并变淡，不拿 0 冒充读数。
    /// </summary>
    private static (IReadOnlyList<ScaleMetricItem> Key, IReadOnlyList<ScaleMetricItem> Composition, IReadOnlyList<ScaleMetricItem> Health)
        BuildScaleMetrics(ScaleRecord r)
    {
        static ScaleMetricItem M(string label, double value, string unit, string format,
            bool key = false, ScaleStatus? status = null) =>
            value > 0
                ? new ScaleMetricItem
                {
                    Label = label,
                    Value = value.ToString(format, CultureInfo.InvariantCulture),
                    Unit = unit,
                    IsKey = key,
                    Status = status?.Text ?? "",
                    StatusGood = status?.Tone == "good",
                    StatusWarn = status?.Tone == "warn",
                    StatusLow = status?.Tone == "low"
                }
                : new ScaleMetricItem { Label = label, Value = "—", IsKey = key, IsEmpty = true };

        // 能按通用标准判定状态的三项并成一行，别再各占一张大卡留半张空白
        var key = new List<ScaleMetricItem>
        {
            M("BMI", r.Bmi, "", "0.0", key: true, status: BmiStatus(r.Bmi)),
            M("体脂率", r.BodyFatPercent, "%", "0.0", key: true),
            M("内脏脂肪等级", r.VisceralFatLevel, "级", "0", key: true, status: VisceralStatus(r.VisceralFatLevel))
        };

        var composition = new List<ScaleMetricItem>
        {
            M("体水分量", r.WaterMassKg, "kg", "0.0"),
            M("脂肪量", r.FatMassKg, "kg", "0.0"),
            M("骨量", r.BoneMassKg, "kg", "0.0"),
            M("蛋白质重量", r.ProteinMassKg, "kg", "0.0"),
            M("肌肉量", r.MuscleMassKg, "kg", "0.0"),
            M("去脂体重", r.FatFreeMassKg, "kg", "0.0")
        };

        var health = new List<ScaleMetricItem>
        {
            M("基础代谢率", r.BasalMetabolism, "kcal", "0"),
            M("骨骼肌率", r.SkeletalMusclePercent, "%", "0.0"),
            M("体水分率", r.BodyWaterPercent, "%", "0.0"),
            M("蛋白质率", r.ProteinPercent, "%", "0.0"),
            M("身体年龄", r.BodyAge, "岁", "0"),
            M("腰臀比", r.WaistHipRatio, "", "0.00"),
            M("标准体重", r.StandardWeightKg, "kg", "0.0"),
            M("骨骼肌指数", r.SkeletalMuscleIndex, "", "0.0")
        };

        return (key, composition, health);
    }

    /// <summary>退出登录 / 切账号：清掉上一账号的称重记录，别让卡片停在别人的体重上。</summary>
    private void ResetScaleHistory()
    {
        _scaleHistory = ScaleHistory.Empty;
        _scaleFetchAt = DateTime.MinValue;
        _scaleBusy = false;
        IsScaleDetailOpen = false;
        ScaleDetailRecords = Array.Empty<ScaleDetailRecordItem>();
        _scaleDetailAll = new List<ScaleDetailRecordItem>();
        HasScaleCompositionRecords = false;
        ApplyScaleData();
    }
}
