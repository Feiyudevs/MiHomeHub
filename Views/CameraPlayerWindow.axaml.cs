// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;

namespace MiHomeHub.Views;

/// <summary>
/// 看画面的独立窗：只负责摆放和窗上那几颗键，帧与解码都在它自己的
/// <see cref="ViewModels.CameraPlayerVm"/> 里。一台摄像头一扇，可以同时开好几扇，
/// 关掉详情或桌面卡都不会把这扇窗带走。
/// </summary>
public partial class CameraPlayerWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    // 顶栏胶囊键的排版尺寸（Button.PlayerIc 的样式值，用文字宽度推每一颗键占多宽）
    private const double StripSpacing = 6;
    private const double PillPaddingX = 18;   // Padding="9,0"
    private const double PillGap = 5;         // 图标与文字之间
    private const double PillBorder = 2;
    private const double PillSlack = 3;       // 字宽取整的余量
    private const double DividerWidth = 1;
    private const double WinGroupWidth = 106; // 3 × 34 + 2 × 2
    private const double RowMarginLeft = 20;
    private const double RowMarginRight = 12;
    private const double TitleIconSize = 36;
    private const double IconTitleGap = 12;
    private const double TitleActionGap = 12;
    private const double BadgeReserve = 96;   // LIVE / REC 两枚小标的宽度
    private const double MinTitleWidth = 96;
    private const double MacLightsWidth = 52;

    private readonly Border[] _slots;
    private readonly Button[] _slotRows;
    private double[]? _slotWidths;
    private double _soundWidth;
    private double _stopWidth;
    private double _playWidth;
    private double _moreWidth;
    private bool _metricsReady;

    public CameraPlayerWindow()
    {
        InitializeComponent();

        // 顶栏「收进更多」要判断的那几颗：槽位按显示顺序放，右边先让位
        _slots = new[] { SlotLens, SlotPtz, SlotSd, SlotCloud, SlotSnap, SlotRec, SlotTalk };
        _slotRows = new[] { MoreLens, MorePtz, MoreSd, MoreCloud, MoreSnap, MoreRec, MoreTalk };

        // mac 上系统红绿灯被 NoChrome 一起藏了，这里亮出自绘那一组并藏掉右上角三键；
        // Windows 保持原排布（红绿灯隐藏、右上角三键照常）。
        MacWindowCaption.Apply(MacLights, WinCaptionGroup, WinCaptionDivider);
        // 系统标题栏去掉了，最大化后仍要贴满工作区，并把按钮图标换成「还原」
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            UpdateMaxGlyph();
        };

        Opened += (_, _) => UpdateActionOverflow();
        SizeChanged += (_, _) => UpdateActionOverflow();
    }

    /// <summary>
    /// 顶栏一行放不下时，把靠右的摄像头功能键收进「更多」：镜头 / 云台先留，
    /// 对讲、录像、截图这些先让位。宽度按每颗键的文字实时算，不写死窗口断点。
    /// </summary>
    private void UpdateActionOverflow()
    {
        EnsureMetrics();
        if (_slotWidths is null || ClientSize.Width <= 0) return;

        var vm = DataContext as ViewModels.CameraPlayerVm;
        // 回看模式顶栏只有云 / SD / 刷新 / 实时，不再算实时键的收放
        if (vm?.IsReview == true)
        {
            (MoreButton.Flyout as Flyout)?.Hide();
            MoreButton.IsVisible = false;
            return;
        }

        var talk = vm?.TalkSupported == true;
        var available = new[] { true, true, true, true, true, true, talk };
        var budget = ClientSize.Width
                     - RowMarginLeft - RowMarginRight
                     - (MacLights.IsVisible ? MacLightsWidth + 10 : 0)
                     - TitleIconSize - IconTitleGap - TitleActionGap
                     - BadgeReserve;

        // 先试全展开；放不下再从右往左逐颗收进「更多」
        var shown = (bool[])available.Clone();
        if (StripWidth(shown, more: false) > budget)
        {
            shown = new bool[_slots.Length];
            for (var i = 0; i < _slots.Length; i++)
            {
                if (!available[i]) continue;
                shown[i] = true;
                if (StripWidth(shown, more: true) > budget) shown[i] = false;
            }
        }

        var anyHidden = false;
        for (var i = 0; i < _slots.Length; i++)
        {
            anyHidden |= available[i] && !shown[i];
            if (_slots[i] is { } slot) slot.IsVisible = shown[i];
            if (_slotRows[i] is { } row) row.IsVisible = available[i] && !shown[i];
        }

        if (!anyHidden && MoreButton.IsVisible)
        {
            (MoreButton.Flyout as Flyout)?.Hide();
            MoreButton.IsVisible = false;
        }
        else if (anyHidden)
        {
            MoreButton.IsVisible = true;
        }

        // 剩下的宽度全给标题，超了自动省略号，保证不压到右边那排键上
        var titleMax = ClientSize.Width
                       - RowMarginLeft - RowMarginRight
                       - (MacLights.IsVisible ? MacLightsWidth + 10 : 0)
                       - TitleIconSize - IconTitleGap - TitleActionGap
                       - BadgeReserve
                       - StripWidth(shown, anyHidden);
        TitleText.MaxWidth = Math.Max(MinTitleWidth, Math.Floor(titleMax));
    }

    /// <summary>「更多」里的项点完就收起菜单：自绘行不会像 MenuItem 那样自己关。</summary>
    private void OnMoreItemClick(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(() => (MoreButton.Flyout as Flyout)?.Hide());

    /// <summary>回看里的摄像头下拉每次打开都重建候选：设备表换代后名称、房间也能跟上。</summary>
    private void OnReviewCamFlyoutOpened(object? sender, EventArgs e)
    {
        if (DataContext is ViewModels.CameraPlayerVm vm) vm.ReloadCameraPicks();
    }

    /// <summary>下拉里选了一台：点完收起菜单，换设备与重建回看内容交给宿主。</summary>
    private void OnReviewCamPick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string did }) return;
        if (DataContext is ViewModels.CameraPlayerVm vm) vm.PickCamera(did);
        Dispatcher.UIThread.Post(() => (ReviewCamButton.Flyout as Flyout)?.Hide());
    }

    private double StripWidth(bool[] shown, bool more)
    {
        if (_slotWidths is null) return 0;
        var width = _soundWidth + Math.Max(_stopWidth, _playWidth);
        var count = 2;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (!shown[i]) continue;
            width += _slotWidths[i];
            count++;
        }
        if (more)
        {
            width += _moreWidth;
            count++;
        }
        if (WinCaptionGroup.IsVisible)
        {
            width += DividerWidth + WinGroupWidth;
            count += 2;
        }
        return width + (count - 1) * StripSpacing;
    }

    /// <summary>每颗胶囊键的自然宽度只用量一次（字号与内边距由样式固定）。</summary>
    private void EnsureMetrics()
    {
        if (_metricsReady) return;
        var family = TitleText.FontFamily
                     ?? (PlatformInfo.IsMacOS ? new FontFamily("PingFang SC") : new FontFamily("Microsoft YaHei UI"));
        var face = new Typeface(family, FontStyle.Normal, FontWeight.Normal);

        double Pill(string text, double icon, double reserve = 0)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                face, 12, Brushes.White);
            return Math.Ceiling(ft.Width) + icon + PillGap + PillPaddingX + PillBorder + PillSlack + reserve;
        }

        _slotWidths = new[]
        {
            Pill("镜头", 11),
            Pill("云台", 11),
            Pill("SD 卡", 9),
            Pill("回看", 12),
            Pill("截图", 12),
            Pill("录像", 9, reserve: 14),   // 录起来后变成「00:00」
            Pill("对讲", 12, reserve: 28),  // 对讲中变成「结束对讲」
        };
        _soundWidth = Pill("声音", 13);
        _stopWidth = Pill("停止", 9);
        _playWidth = Pill("播放", 9);
        _moreWidth = Pill("更多", 12);
        _metricsReady = true;
    }

    /// <summary>
    /// 摆出来（或在已经开着的时候叫到前面）。
    /// <paramref name="cascadeDip"/>：多开的窗往后错开一点，免得几扇正好叠死在同一处。
    /// </summary>
    public void ShowCentered(double cascadeDip = 0)
    {
        UpdateActionOverflow();
        if (!IsVisible)
        {
            PopupPlacement.CenterOnScreen(this, Width, Height);
            if (cascadeDip > 0)
            {
                var scale = RenderScaling > 0 ? RenderScaling : 1;
                var shift = (int)Math.Round(cascadeDip * scale);
                Position = new PixelPoint(Position.X + shift, Position.Y + shift);
            }
            Show();
            return;
        }

        // 最小化过的窗在 Avalonia 里 IsVisible 仍是 true：点「放大」要把它从任务栏叫回来
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

    /// <summary>顶栏空白处按下就能拽着窗口走（按钮自己会吃掉点击，不会误拖）。</summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaxGlyph();
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    // ---------- macOS 红绿灯（自绘，和主窗同一套 MacLight 样式） ----------
    // 播放窗的红点就是「关掉这一扇窗」：画面、声音都跟着这一路走，Close 由宿主回收。
    private void OnMacCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMacMinClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // 绿点沿用窗口自己的最大化 / 还原；mac 上 Avalonia 的 Maximized 就是铺满工作区。
    private void OnMacZoomClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
    // ===== 云台方向键：和详情抽屉同一份 CameraPtzPad =====

    private void OnStagePointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is ViewModels.CameraPlayerVm vm) vm.Ptz.Hover = true;
    }

    private void OnStagePointerExited(object? sender, PointerEventArgs e)
        => CameraPtzInput.Leave(GetPtz());

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press(GetPtz(), sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release(GetPtz(), sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost(GetPtz(), sender as Border, e);

    private ViewModels.CameraPtzPad? GetPtz()
        => (DataContext as ViewModels.CameraPlayerVm)?.Ptz;
}
