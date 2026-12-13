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
using MiHomeHub.ViewModels;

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

    // 底部按钮条的排版尺寸（Button.PlayerIc 的样式值，用文字宽度推每一颗键占多宽）
    private const double StripSpacing = 10;
    private const double PillPaddingX = 18;   // Padding="9,0"
    private const double PillGap = 5;         // 图标与文字之间
    private const double PillBorder = 2;
    private const double PillSlack = 3;       // 字宽取整的余量
    private const double DividerWidth = 1;
    private const double WinGroupWidth = 106; // 3 × 34 + 2 × 2
    private const double BottomBarPadX = 20;  // 底部按钮条左右留白（与 XAML 里的 Margin 对齐）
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

    /// <summary>告警迷你窗的自动关闭计时；0 秒（常驻）或用户动手后为 null。</summary>
    private DispatcherTimer? _alertCloseTimer;

    public CameraPlayerWindow()
    {
        InitializeComponent();

        // 顶栏之外，画面和空白处按住也能拖窗（按钮 / 云台键 / 回看内容自己处理，不抢）
        WindowDragSurface.Attach(this);

        // 顶栏「收进更多」要判断的那几颗：槽位按显示顺序放，右边先让位
        _slots = new[] { SlotLens, SlotPtz, SlotSd, SlotCloud, SlotSnap, SlotRec, SlotTalk, SlotDesktop };
        _slotRows = new[] { MoreLens, MorePtz, MoreSd, MoreCloud, MoreSnap, MoreRec, MoreTalk, MoreDesktop };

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

        // 迷你窗到点自己收掉；用户先动手（点画面、拖窗、点查看详情）就不再替他关
        AddHandler(PointerPressedEvent, OnAlertPointerPressed, RoutingStrategies.Tunnel, true);
        Closed += (_, _) => StopAlertAutoClose();
    }

    /// <summary>
    /// 底部按钮条一行放不下时，把靠右的摄像头功能键收进「更多」：镜头 / 云台先留，
    /// 对讲、录像、截图这些先让位。宽度按每颗键的文字实时算，不写死窗口断点。
    /// </summary>
    private void UpdateActionOverflow()
    {
        EnsureMetrics();
        if (_slotWidths is null || ClientSize.Width <= 0) return;

        var vm = DataContext as ViewModels.CameraPlayerVm;
        // 回看模式按钮条只有云 / SD / 刷新 / 实时，不再算实时键的收放
        if (vm?.IsReview == true)
        {
            (MoreButton.Flyout as Flyout)?.Hide();
            MoreButton.IsVisible = false;
            UpdateTitleWidth();
            return;
        }

        var talk = vm?.TalkSupported == true;
        var available = new[] { true, true, true, true, true, true, talk, true };
        // 按钮条在窗口底部居中，可用宽度就是窗宽减两端留白，和标题各占各的
        var budget = ClientSize.Width - BottomBarPadX * 2;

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

        UpdateTitleWidth();
    }

    /// <summary>顶栏右侧只剩窗口三键：标题把剩下的宽度吃完，超了自动省略号。</summary>
    private void UpdateTitleWidth()
    {
        var captionWidth = WinCaptionGroup.IsVisible ? DividerWidth + StripSpacing + WinGroupWidth : 0;
        var titleMax = ClientSize.Width
                       - RowMarginLeft - RowMarginRight
                       - (MacLights.IsVisible ? MacLightsWidth + 10 : 0)
                       - TitleIconSize - IconTitleGap - TitleActionGap
                       - BadgeReserve - captionWidth;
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
        // 窗口三键还在顶栏，不在这一条里，宽度不再算进来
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
            Pill("桌面", 12),               // 添加到桌面监控卡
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
            RaiseAfterInput();
            return;
        }

        // 最小化过的窗在 Avalonia 里 IsVisible 仍是 true：点「放大」要把它从任务栏叫回来
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 双击大屏某一格、或在卡片上点「放大」时，这一下鼠标是落在原来那扇窗上的：
    /// 新窗 Show 出来以后，系统还会把原窗再拉回前台，看起来就是闪一下又被盖回去。
    /// 等这一轮输入处理完再把新窗顶到最前（Topmost 点一下才能越过系统的前台限制）。
    /// </summary>
    private void RaiseAfterInput()
    {
        Dispatcher.UIThread.Post(RaiseNow, DispatcherPriority.Background);

        // 大屏那一格是能拖着走的，按下时系统还在它自己的移动循环里：
        // 再补一次，等那个循环彻底结束之后再把这扇窗顶上最前
        var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            RaiseNow();
        };
        retry.Start();
    }

    private void RaiseNow()
    {
        if (!IsVisible) return;
        var top = Topmost;
        Topmost = true;
        Topmost = false;
        Topmost = top;
        Activate();
    }

    /// <summary>
    /// 告警直接弹出的迷你窗：只留画面、一行事件信息和「查看详情」，比平时那扇小一大圈，
    /// 落点按设置里的屏 / 角 / 边距。已经开着（用户可能自己拉大过）就不再改尺寸，只叫到前面。
    /// </summary>
    public void ShowAlert(CameraAlertNotice notice)
    {
        if (DataContext is CameraPlayerVm vm)
        {
            vm.AlertHead = notice.Head;
            vm.AlertBody = notice.Body;
            vm.AlertDetail = notice.Detail;
            vm.IsAlertMini = true;
        }

        if (!IsVisible)
        {
            // 先放开最小尺寸再收窗口，不然会被 XAML 里的 760×500 顶住
            MinWidth = 320;
            MinHeight = 236;
            Width = 380;
            Height = 288;
            // 迷你态不要那圈大边距，画面尽量占满
            StageBorder.Margin = new Thickness(10, 2, 10, 10);
            PopupPlacement.PlaceAtCorner(this, Width, Height,
                AppSettingsStore.CameraAlertScreen, AppSettingsStore.CameraAlertCorner,
                AppSettingsStore.CameraAlertOffsetX, AppSettingsStore.CameraAlertOffsetY);
            Show();
            RaiseAfterInput();
            StartAlertAutoClose();
            return;
        }

        BringToFront();
        // 同一条提示已经在场（用户没动它）：重新计时，别让上一次的倒计时提前收掉这条
        StartAlertAutoClose();
    }

    /// <summary>
    /// 迷你窗按设置里的消失方式到点自动收掉：0 秒（常驻）不计时，
    /// 消息卡和小窗共用同一套秒数（跟随通用 / 自定义都算在 <see cref="AppSettingsStore.EffectiveCameraAlertDismissSeconds"/> 里）。
    /// </summary>
    private void StartAlertAutoClose()
    {
        StopAlertAutoClose();

        var seconds = AppSettingsStore.EffectiveCameraAlertDismissSeconds;
        if (seconds <= 0) return;

        _alertCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _alertCloseTimer.Tick += (_, _) =>
        {
            StopAlertAutoClose();
            // 已经点「查看详情」切进回看 / 放大成正常窗：那会儿它已经不是一条提示了，不收
            if (DataContext is CameraPlayerVm vm && !vm.IsAlertMini) return;
            Close();
        };
        _alertCloseTimer.Start();
    }

    private void StopAlertAutoClose()
    {
        _alertCloseTimer?.Stop();
        _alertCloseTimer = null;
    }

    /// <summary>用户按到窗里任何地方（画面、标题、查看详情、拖窗）：这条提示交给他，停掉自动关闭。</summary>
    private void OnAlertPointerPressed(object? sender, PointerPressedEventArgs e) => StopAlertAutoClose();

    /// <summary>
    /// 设置里改了屏幕 / 角落 / 边距：迷你窗当场挪到新落点。
    /// 正常大小的播放窗、已经点进回看的窗都不动 —— 这组设置只管「提示小窗」。
    /// </summary>
    public void ApplyAlertPlacement()
    {
        if (DataContext is not CameraPlayerVm vm || !vm.IsAlertMini) return;
        PopupPlacement.PlaceAtCorner(this, Width, Height,
            AppSettingsStore.CameraAlertScreen, AppSettingsStore.CameraAlertCorner,
            AppSettingsStore.CameraAlertOffsetX, AppSettingsStore.CameraAlertOffsetY);
    }

    /// <summary>已经开着这扇窗：只叫到前面，不动尺寸和位置（重复告警不重开）。</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>迷你窗点「查看详情」：退回正常尺寸的窗，回看内容交给宿主切。</summary>
    private void OnAlertDetailClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraPlayerVm vm) return;
        var detail = vm.AlertDetail;
        vm.AlertDetail = null;

        // 回看是大界面：先退出迷你态、把窗和边距恢复成常开那套，再切内容
        vm.IsAlertMini = false;
        MinWidth = 760;
        MinHeight = 500;
        Width = 1040;
        Height = 660;
        StageBorder.Margin = new Thickness(20, 0, 20, 12);
        // 迷你窗已经开着，ShowCentered 只负责唤起不会重新落位：这里先把大窗摆回该屏正中
        PopupPlacement.CenterOnScreen(this, Width, Height);

        if (detail != null) detail();
        else ShowCentered();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        // 最大化铺满工作区时最外圈那 1px 自绘描边要收掉，否则屏幕边上会多一条线
        if (WinFrame is not null) WinFrame.IsVisible = !maximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

    /// <summary>顶栏双击铺满 / 还原；按住拖动由整窗的 WindowDragSurface 负责。</summary>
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
