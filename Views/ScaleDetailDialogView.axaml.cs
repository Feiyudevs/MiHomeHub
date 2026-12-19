// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class ScaleDetailDialogView : UserControl
{
    /// <summary>两端箭头一次挪多宽：大约四块记录胶囊，翻完还能看见上一块对位。</summary>
    private const double StripStep = 360;

    /// <summary>翻页动画时长：够看得见滑动，又不至于等。</summary>
    private const double StripAnimMs = 220;

    /// <summary>记录条两端淡出的宽度：被裁掉的那块不再是一刀切，而是化进背景。</summary>
    private const double StripFade = 26;

    private DispatcherTimer? _stripTimer;
    private readonly Stopwatch _stripWatch = new();
    private double _stripFrom;
    private double _stripTo;

    /// <summary>上一次算出来的渐隐状态，避免每次滚动都重建画刷。</summary>
    private (bool Left, bool Right, int Viewport) _fadeState;

    /// <summary>清单重建后（打开或切筛选）要把选中的那块滚进可视区，等布局给出宽高再算。</summary>
    private MainViewModel? _vm;
    private bool _pendingReveal;

    public ScaleDetailDialogView()
    {
        InitializeComponent();

        // 记录条是一行横向胶囊，默认没有横向滚动条：滚轮上下滚也转成左右翻
        ScaleRecordStrip.AddHandler(PointerWheelChangedEvent, OnRecordStripWheel, RoutingStrategies.Tunnel);

        // 内容宽度 / 视口宽度 / 滚动位置一变，就重算箭头能不能点、两侧要不要淡出
        ScaleRecordStrip.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ExtentProperty
                || e.Property == ScrollViewer.ViewportProperty
                || e.Property == ScrollViewer.OffsetProperty)
            {
                UpdateStripChrome();
                if (e.Property != ScrollViewer.OffsetProperty) TryRevealSelected();
            }
        };

        Loaded += (_, _) =>
        {
            UpdateStripChrome();
            TryRevealSelected();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
        ScheduleRevealSelected();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsScaleDetailOpen))
        {
            if (_vm?.IsScaleDetailOpen == true) ScheduleRevealSelected();
            else _pendingReveal = false;
        }
        else if (e.PropertyName == nameof(MainViewModel.ScaleDetailRecords))
        {
            if (_vm?.IsScaleDetailOpen == true) ScheduleRevealSelected();
        }
    }

    private void ScheduleRevealSelected()
    {
        _pendingReveal = true;
        Dispatcher.UIThread.Post(TryRevealSelected, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 清单由旧到新排，默认选中的是最新那条（最右边）：打开或切筛选后把它滚进视野，
    /// 一上来看到的就是最近一次称重，而不是停在最旧那一头。
    /// </summary>
    private void TryRevealSelected()
    {
        if (!_pendingReveal) return;
        if (_vm is not { IsScaleDetailOpen: true }) { _pendingReveal = false; return; }

        var viewport = ScaleRecordStrip.Viewport.Width;
        var extent = ScaleRecordStrip.Extent.Width;
        if (viewport <= 0 || extent <= 0) return;

        var records = _vm.ScaleDetailRecords;
        var index = -1;
        for (var i = records.Count - 1; i >= 0; i--)
        {
            if (records[i].IsSelected) { index = i; break; }
        }
        if (index < 0) { _pendingReveal = false; return; }

        if (ScaleRecordItems.ContainerFromIndex(index) is not Control container || container.Bounds.Width <= 0)
            return;

        var pos = container.TranslatePoint(new Point(0, 0), ScaleRecordStrip);
        if (pos is null) return;

        var max = Math.Max(0, extent - viewport);
        var current = ScaleRecordStrip.Offset.X;
        var target = current;
        if (pos.Value.X < 0)
            target = current + pos.Value.X;
        else if (pos.Value.X + container.Bounds.Width > viewport)
            target = current + pos.Value.X + container.Bounds.Width - viewport;
        target = Math.Clamp(target, 0, max);

        _pendingReveal = false;
        if (Math.Abs(target - current) < 0.5)
        {
            UpdateStripChrome();
            return;
        }
        StopStripAnimation();
        ScaleRecordStrip.Offset = new Vector(target, ScaleRecordStrip.Offset.Y);
        UpdateStripChrome();
    }

    private void UpdateStripChrome()
    {
        UpdateStripNav();
        UpdateStripFade();
    }

    /// <summary>
    /// 两端箭头按能不能再翻决定亮不亮。箭头本身一直占位、不跟着内容藏，
    /// 否则「藏起来刚好塞得下、露出来又溢出」会来回抖。
    /// </summary>
    private void UpdateStripNav()
    {
        var max = Math.Max(0, ScaleRecordStrip.Extent.Width - ScaleRecordStrip.Viewport.Width);
        StripLeft.IsEnabled = ScaleRecordStrip.Offset.X > 0.5;
        StripRight.IsEnabled = max > 1 && ScaleRecordStrip.Offset.X < max - 0.5;
    }

    /// <summary>
    /// 还有没露出来的那一侧，边缘做一段透明渐变：半块胶囊滚到边上化进背景，
    /// 不再是硬切一条直口。整排都露出来了就撤掉蒙版。
    /// </summary>
    private void UpdateStripFade()
    {
        var viewport = ScaleRecordStrip.Viewport.Width;
        var extent = ScaleRecordStrip.Extent.Width;
        if (viewport <= 0 || extent <= 0)
        {
            ClearFade();
            return;
        }

        var hasLeft = ScaleRecordStrip.Offset.X > 0.5;
        var hasRight = ScaleRecordStrip.Offset.X + viewport < extent - 0.5;
        if (!hasLeft && !hasRight)
        {
            ClearFade();
            return;
        }

        var state = (hasLeft, hasRight, (int)Math.Round(viewport, 0));
        if (state == _fadeState && ScaleRecordStrip.OpacityMask is not null) return;
        _fadeState = state;

        var fade = Math.Min(StripFade, viewport / 3);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(viewport, 0, RelativeUnit.Absolute),
        };

        if (hasLeft)
        {
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            brush.GradientStops.Add(new GradientStop(Colors.White, fade / viewport));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 0));
        }

        if (hasRight)
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 1 - fade / viewport));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 1));
        }

        ScaleRecordStrip.OpacityMask = brush;
    }

    private void ClearFade()
    {
        if (ScaleRecordStrip.OpacityMask is null) return;
        ScaleRecordStrip.OpacityMask = null;
        _fadeState = default;
    }

    private void OnStripLeft(object? sender, RoutedEventArgs e) => ScrollStrip(-StripStep);

    private void OnStripRight(object? sender, RoutedEventArgs e) => ScrollStrip(StripStep);

    private void ScrollStrip(double delta)
    {
        var max = Math.Max(0, ScaleRecordStrip.Extent.Width - ScaleRecordStrip.Viewport.Width);
        AnimateStripTo(Math.Clamp(ScaleRecordStrip.Offset.X + delta, 0, max));
    }

    /// <summary>翻页走一段缓出动画，不是一下子跳过去。</summary>
    private void AnimateStripTo(double target)
    {
        StopStripAnimation();

        var from = ScaleRecordStrip.Offset.X;
        if (Math.Abs(target - from) < 0.5)
        {
            UpdateStripChrome();
            return;
        }

        _stripFrom = from;
        _stripTo = target;
        _stripWatch.Restart();

        _stripTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            var t = Math.Clamp(_stripWatch.Elapsed.TotalMilliseconds / StripAnimMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);

            ScaleRecordStrip.Offset = new Vector(
                _stripFrom + (_stripTo - _stripFrom) * eased,
                ScaleRecordStrip.Offset.Y);
            UpdateStripChrome();

            if (t < 1) return;
            StopStripAnimation();
        });
        _stripTimer.Start();
    }

    private void StopStripAnimation()
    {
        _stripTimer?.Stop();
        _stripTimer = null;
        _stripWatch.Reset();
    }

    /// <summary>滚轮在记录条上直接左右翻；翻页动画进行中被滚轮打断就顺着滚轮走。</summary>
    private void OnRecordStripWheel(object? sender, PointerWheelEventArgs e)
    {
        var delta = Math.Abs(e.Delta.Y) > 0.01 ? e.Delta.Y : e.Delta.X;
        if (Math.Abs(delta) < 0.01) return;

        var max = Math.Max(0, ScaleRecordStrip.Extent.Width - ScaleRecordStrip.Viewport.Width);
        if (max <= 0) return;

        StopStripAnimation();
        var x = Math.Clamp(ScaleRecordStrip.Offset.X - delta * 70, 0, max);
        ScaleRecordStrip.Offset = new Vector(x, ScaleRecordStrip.Offset.Y);
        UpdateStripChrome();
        e.Handled = true;
    }

    /// <summary>导出称重记录：挑好保存位置后交给 VM 写 CSV，写完在资源管理器里选中文件。</summary>
    private async void OnExportCsv(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出称重记录",
            SuggestedFileName = vm.ScaleCsvSuggestedName(),
            DefaultExtension = "csv",
            ShowOverwritePrompt = true,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("CSV 表格") { Patterns = new[] { "*.csv" } },
            },
        });
        if (file is null) return;

        var path = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            vm.Log("导出位置只支持本机文件夹");
            return;
        }
        vm.ExportScaleCsv(path);
    }
}
