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
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.Services.Windows;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 看画面的独立窗：只负责摆放和窗上那几颗键，帧与解码都在它自己的
/// <see cref="ViewModels.CameraPlayerVm"/> 里。一台摄像头一扇，可以同时开好几扇，
/// 关掉详情或桌面卡都不会把这扇窗带走。
/// </summary>
public partial class CameraPlayerWindow : SurfaceWindow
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

    /// <summary>告警迷你窗的自动关闭倒计时；null 为不自动关闭（常驻或用户已经动手）。</summary>
    private DispatcherTimer? _alertCloseTimer;

    /// <summary>告警迷你窗自动关闭还剩几秒；和 <see cref="_alertCloseTimer"/> 同步走。</summary>
    private int _alertCloseRemaining;

    /// <summary>告警迷你窗在场期间重申置顶位的看护计时。</summary>
    private DispatcherTimer? _alertTopmostTimer;

    /// <summary>告警迷你窗里按下画面后的点击 / 拖动判定：没挪出阈值算点击，挪出去了才开始拖窗。</summary>
    private PointerPressedEventArgs? _alertPressArgs;
    private Point _alertPressPoint;
    private bool _alertPressMoved;
    private const double AlertDragThresholdDip = 6;

    /// <summary>这扇窗真的按迷你态摆着（不是被告警态覆盖的常开大窗）：告警那一叠只排这种。</summary>
    private bool _alertMiniStage;

    /// <summary>是不是一扇按迷你态摆着的告警窗：<see cref="CameraPlayerHost"/> 按它决定这一叠里排哪几扇。</summary>
    public bool IsAlertMiniStage => _alertMiniStage && DataContext is CameraPlayerVm { IsAlertMini: true };

    // 铺满工作区前的普通态落点 / 尺寸：最大化与还原都按这一份写回
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _hasNormalBounds;

    public CameraPlayerWindow()
    {
        InitializeComponent();
        FollowGlassTheme();

        // 空白处按住拖窗；普通态画面负责放大平移不拖窗，告警迷你态整块都能拖，拖完记住落点
        WindowDragSurface.Attach(this, _ => SaveAlertPosition(), BlockDragSource);

        // 顶栏「收进更多」要判断的那几颗：槽位按显示顺序放，右边先让位
        _slots = new[] { SlotLens, SlotPtz, SlotZoom, SlotSd, SlotCloud, SlotSnap, SlotRec, SlotTalk, SlotDesktop };
        _slotRows = new[] { MoreLens, MorePtz, MoreZoom, MoreSd, MoreCloud, MoreSnap, MoreRec, MoreTalk, MoreDesktop };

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
        AddHandler(PointerMovedEvent, OnAlertPointerMoved, RoutingStrategies.Tunnel, true);
        AddHandler(PointerReleasedEvent, OnAlertPointerReleased, RoutingStrategies.Tunnel, true);
        Closed += (_, _) =>
        {
            StopAlertAutoClose();
            StopTopmostGuard();
        };
    }

    /// <summary>
    /// 底部按钮条一行放不下时，把靠右的摄像头功能键收进「更多」：镜头 / 云台先留，
    /// 对讲、录像、截图这些先让位。宽度按每颗键的文字实时算，不写死窗口断点。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        // 带着「铺满工作区」的几何关窗，窗口再次打开会按最大化尺寸居中：先收掉再关
        if (IsSurfaceMaximized)
        {
            SetSurfaceMaximized(false);
            if (_hasNormalBounds)
            {
                Position = _normalPosition;
                Width = _normalSize.Width;
                Height = _normalSize.Height;
            }
        }
        base.OnClosed(e);
    }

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
        // 顺序与 _slots 一一对应：镜头 / 云台 / 变焦 / SD 卡 / 回看 / 截图 / 录像 / 对讲 / 桌面
        var available = new[] { true, true, true, true, true, true, true, talk, true };
        // 按钮条在窗口底部居中，可用宽度就是正文宽度减两端留白，和标题各占各的
        // （正文宽度要扣掉外壳给投影留的那圈透明边，客户区本身比卡片宽两圈）
        var budget = ClientSize.Width - ContentInset * 2 - BottomBarPadX * 2;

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
        var titleMax = ClientSize.Width - ContentInset * 2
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
            Pill("变焦", 12),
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
        // 这扇还停在告警提示态（桌面卡 / 详情里点「放大」）：先恢复成常开窗，再按大窗重新摆位
        var leftMini = ExitAlertMiniIfNeeded();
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

        if (leftMini) PopupPlacement.CenterOnScreen(this, Width, Height);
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
        // 已经是置顶的窗（告警迷你窗）不要在同一轮里落回普通层再抬起来，白闪一下
        if (!top) Topmost = false;
        Activate();
    }

    /// <summary>
    /// 告警直接弹出的迷你窗：只留画面、一行事件信息和「查看详情」，比平时那扇小一大圈，
    /// 落点按设置里的屏 / 角 / 边距，同时来的几扇按弹出顺序往外叠（见 <see cref="CameraPlayerHost.LayoutAlerts"/>）。
    /// 已经开着（用户可能自己拉大过）就不再改尺寸，只叫到前面。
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
            // 卡片按画面本身的 16:9 收：宽度用上次拖边框记住的那一档，没拖过就是 380×214
            var inset = ContentInset * 2;
            var cardWidth = AppSettingsStore.CameraAlertCardWidth;
            var cardHeight = cardWidth / AppSettingsStore.CameraAlertCardAspect;
            MinWidth = AppSettingsStore.CameraAlertCardMinWidth + inset;
            MinHeight = AppSettingsStore.CameraAlertCardMinWidth / AppSettingsStore.CameraAlertCardAspect + inset;
            Width = cardWidth + inset;
            Height = cardHeight + inset;
            // 迷你态只留外壳这一层框：画面铺满整张卡，文字压在画面上
            ApplyAlertStage(true);
            // 进告警这一叠：最新的贴角，已经开着的按序往外让一位；落点由宿主统一算，多扇不会叠在同一处
            _alertMiniStage = true;
            CameraPlayerHost.PushAlert(this);
            // 告警是打断式的提示：关掉「全屏时不提醒」后要压在别人的全屏画面（视频、游戏）之上，
            // 不置顶的话 Show 出来就被前台全屏窗盖住，等于没弹
            Show();
            // 迷你窗外框（含缩放边与透明投影留白）探进任务栏时会吃掉任务栏点击，上屏后按真实外框夹回任务栏上方
            PopupPlacement.EnsureOffTaskbar(this);
            Topmost = true;
            RaiseAfterInput();
            StartAlertAutoClose();
            RaiseAboveFullscreen();
            StartTopmostGuard();
            return;
        }

        Topmost = true;
        BringToFront();
        RaiseAboveFullscreen();
        StartTopmostGuard();
        // 同一条提示已经在场（用户没动它）：重新计时，别让上一次的倒计时提前收掉这条
        StartAlertAutoClose();
    }

    /// <summary>
    /// 迷你窗按设置里的消失方式到点自动收掉：0 秒（常驻）不计时，
    /// 但电池摄像头在常驻档下仍按 <see cref="AppSettingsStore.BatteryCameraAlertFallbackSeconds"/> 兜底，
    /// 免得一直取流耗电；消息卡和小窗共用同一套秒数（跟随通用 / 自定义都算在
    /// <see cref="AppSettingsStore.EffectiveCameraAlertDismissSeconds"/> 里）。
    /// </summary>
    private void StartAlertAutoClose()
    {
        StopAlertAutoClose();

        if (DataContext is not CameraPlayerVm vm) return;
        var seconds = AppSettingsStore.EffectiveCameraAlertDismissSecondsFor(vm.Device.IsBatteryCamera);
        if (seconds <= 0) return;

        // 每秒刷新小窗右上角的倒计时，剩到 0 再收窗
        _alertCloseRemaining = seconds;
        vm.AlertCountdown = $"{seconds} 秒后自动关闭";
        _alertCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _alertCloseTimer.Tick += (_, _) =>
        {
            // 已经点「查看详情」切进回看 / 放大成正常窗：那会儿它已经不是一条提示了，不再计时
            if (DataContext is not CameraPlayerVm { IsAlertMini: true } current)
            {
                StopAlertAutoClose();
                return;
            }
            _alertCloseRemaining--;
            if (_alertCloseRemaining > 0)
            {
                current.AlertCountdown = $"{_alertCloseRemaining} 秒后自动关闭";
                return;
            }
            StopAlertAutoClose();
            Close();
        };
        _alertCloseTimer.Start();
    }

    private void StopAlertAutoClose()
    {
        _alertCloseTimer?.Stop();
        _alertCloseTimer = null;
        _alertCloseRemaining = 0;
        if (DataContext is CameraPlayerVm vm) vm.AlertCountdown = "";
    }

    /// <summary>
    /// 前台是别的程序的全屏画面（视频、游戏）时，光有 Topmost 也露不出来：
    /// 这类窗口把整块屏幕独占住，只有把前台权接过来它才退出全屏。用户在屏幕 2 点一下主界面
    /// 就能看到小窗，走的正是同一条路——这里替用户点这一下；平时不在全屏就照旧不打断。
    /// </summary>
    private void RaiseAboveFullscreen()
    {
        if (!PlatformInfo.IsWindows || !ForegroundFullScreen.IsActive()) return;

        // 窗口刚 Show 完可能还没挂上句柄 / 还没画出来，隔一拍再补一次
        Dispatcher.UIThread.Post(TakeForegroundFromFullscreen, DispatcherPriority.Background);
        var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            TakeForegroundFromFullscreen();
        };
        retry.Start();
    }

    private void TakeForegroundFromFullscreen()
    {
        if (!IsVisible || DataContext is not CameraPlayerVm { IsAlertMini: true }) return;
        if (!ForegroundFullScreen.IsActive()) return;

        var hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (!ForegroundFullScreen.TryTakeForeground(hwnd)) return;
        Topmost = true;
        DesktopLog.Write("[alert] 前台全屏中，迷你窗已抢回前台");
    }

    /// <summary>
    /// 迷你窗在场期间盯着置顶位：Avalonia 重写窗口样式、或别的置顶窗（播放器全屏）插到上面后补一枪，
    /// 别让提示悄无声息掉到下面去。退出提示态 / 关窗就停。
    /// </summary>
    private void StartTopmostGuard()
    {
        if (!PlatformInfo.IsWindows || _alertTopmostTimer != null) return;

        _alertTopmostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _alertTopmostTimer.Tick += (_, _) =>
        {
            if (!IsVisible || DataContext is not CameraPlayerVm { IsAlertMini: true })
            {
                StopTopmostGuard();
                return;
            }
            Topmost = true;
            ForegroundFullScreen.ReassertTopmost(TryGetPlatformHandle()?.Handle ?? nint.Zero);
        };
        _alertTopmostTimer.Start();
    }

    private void StopTopmostGuard()
    {
        _alertTopmostTimer?.Stop();
        _alertTopmostTimer = null;
    }

    /// <summary>用户按到窗里任何地方（画面、标题、查看详情、拖窗）：这条提示交给他，停掉自动关闭。</summary>
    private void OnAlertPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 点告警小窗会把应用带到前台：macOS 的激活看门狗别当成「点 Dock」，只出告警内容
        AuxiliaryWindowFocus.NoteInteraction();
        StopAlertAutoClose();

        _alertPressArgs = null;
        _alertPressMoved = false;
        if (DataContext is not CameraPlayerVm { IsAlertMini: true }) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // 按钮（关闭 / 查看详情）自己处理点击，不参与拖窗与放大
        if (WindowDragSurface.IsInteractive(e.Source as Visual)) return;
        _alertPressArgs = e;
        _alertPressPoint = e.GetPosition(this);
    }

    /// <summary>
    /// 告警迷你窗按住画面挪动超过阈值才开始拖窗：不挪就是点击画面，抬手时进正常大小的实时播放。
    /// </summary>
    private void OnAlertPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_alertPressArgs == null || _alertPressMoved) return;
        if (DataContext is not CameraPlayerVm { IsAlertMini: true })
        {
            _alertPressArgs = null;
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _alertPressArgs = null;
            return;
        }

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _alertPressPoint.X) < AlertDragThresholdDip &&
            Math.Abs(p.Y - _alertPressPoint.Y) < AlertDragThresholdDip) return;

        _alertPressMoved = true;
        var pressed = _alertPressArgs;
        _alertPressArgs = null;
        var start = Position;
        BeginMoveDrag(pressed);
        // Windows 上 BeginMoveDrag 投到下一拍才进系统拖动循环，返回这一刻窗还没动；
        // 交给 WindowDragSurface 盯位置停稳后拿到最终落点再记（macOS 返回时位置已更新）。
        WindowDragSurface.NotifyIfMoved(this, start, w =>
        {
            if (w.IsVisible && w.DataContext is CameraPlayerVm { IsAlertMini: true })
                SaveAlertPosition();
        });
    }

    private void OnAlertPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pressed = _alertPressArgs;
        var moved = _alertPressMoved;
        _alertPressArgs = null;
        _alertPressMoved = false;
        if (pressed == null || moved) return;
        if (DataContext is not CameraPlayerVm { IsAlertMini: true }) return;
        if (WindowDragSurface.IsInteractive(e.Source as Visual)) return;
        MaximizeAlertToLive();
    }

    /// <summary>
    /// 点一下告警迷你窗的画面：退出迷你态，回到正常大小的实时播放窗（对讲、云台等操作栏一起回来）。
    /// 「查看详情」仍按原路进云回看。
    /// </summary>
    private void MaximizeAlertToLive()
    {
        if (DataContext is not CameraPlayerVm vm || !vm.IsAlertMini) return;
        StopAlertAutoClose();
        vm.AlertDetail = null;
        ExitAlertMiniIfNeeded();
        PopupPlacement.CenterOnScreen(this, Width, Height);
        if (vm.IsReview) vm.ShowLive();
        Activate();
    }

    /// <summary>
    /// 追加的拖拽拦截：普通播放窗里画面负责放大平移，压在画面上不拖窗；
    /// 告警迷你态的拖窗由本窗的指针处理按阈值起拖（为了区分点击放大），这里不走整窗即时拖动。
    /// </summary>
    private bool BlockDragSource(Visual? source)
    {
        if (DataContext is CameraPlayerVm { IsAlertMini: true }) return true;
        for (var v = source; v is not null and not Window; v = v.GetVisualParent())
            if (v is CameraFrameView) return true;
        return false;
    }

    /// <summary>
    /// 拖完记住告警小窗的落点：底角按底边存、顶角按顶边存（下次高度不一样时底边 / 顶边不动，
    /// 新卡片仍从这条基准往上叠）。只记迷你态，常开窗的拖动不占用告警落点。
    /// 拖过的这一扇同时成为告警那一叠的锚点，其余小窗按序重排。
    /// </summary>
    private void SaveAlertPosition()
    {
        if (DataContext is not CameraPlayerVm { IsAlertMini: true }) return;

        // 拖到任务栏上的先按真实外框挪回工作区上方，再记落点，否则下次弹出还会压在任务栏上
        PopupPlacement.EnsureOffTaskbar(this);

        var scale = RenderScaling > 0 ? RenderScaling : 1;
        var heightDip = ClientSize.Height > 1 ? ClientSize.Height : Height;
        var heightPx = (int)Math.Ceiling(Math.Max(1, heightDip) * scale);
        var bottomCorner = AppSettingsStore.CameraAlertCorner is 2 or 3;
        var referenceY = bottomCorner ? Position.Y + heightPx : Position.Y;
        AppSettingsStore.SetCameraAlertPosition(Position.X, referenceY);
        // 还按着鼠标时也会回调（中途停手）：照样重排，松手前后落点始终以这一扇为准
        CameraPlayerHost.NotifyAlertMoved(this);
    }

    /// <summary>
    /// 拖边框改迷你窗大小：锁 16:9 同比缩放，卡片宽度夹在 320～640 DIP 之间（不撑大、不缩没），
    /// 拖动的那条边跟手、对边 / 中心保持不动。
    /// </summary>
    protected override bool OnSurfaceSizing(nint hwnd, ref PixelRect outer, SurfaceResizeEdge edge)
    {
        if (!IsAlertMiniStage || edge == SurfaceResizeEdge.None) return false;
        if (!DesktopNative.GetWindowRect(hwnd, out var cur) || !DesktopNative.GetClientRect(hwnd, out var cli))
            return false;

        var scale = RenderScaling > 0 ? RenderScaling : 1;
        var insetPx = ContentInset * 2 * scale;
        var curLeft = cur.Left;
        var curTop = cur.Top;
        var curOuterW = cur.Right - cur.Left;
        var curOuterH = cur.Bottom - cur.Top;
        if (curOuterW <= 0 || curOuterH <= 0) return false;

        // 外层比客户区多出来的那一圈是系统缩放边（窗口样式清过，但 WS_THICKFRAME 的边还在）
        var frameX = curOuterW - cli.Right;
        var frameY = curOuterH - cli.Bottom;
        var curCardW = Math.Max(1d, (curOuterW - frameX - insetPx) / scale);
        var curCardH = Math.Max(1d, (curOuterH - frameY - insetPx) / scale);
        var propCardW = (outer.Width - frameX - insetPx) / scale;
        var propCardH = (outer.Height - frameY - insetPx) / scale;

        var left = edge is SurfaceResizeEdge.Left or SurfaceResizeEdge.TopLeft or SurfaceResizeEdge.BottomLeft;
        var right = edge is SurfaceResizeEdge.Right or SurfaceResizeEdge.TopRight or SurfaceResizeEdge.BottomRight;
        var top = edge is SurfaceResizeEdge.Top or SurfaceResizeEdge.TopLeft or SurfaceResizeEdge.TopRight;
        var bottom = edge is SurfaceResizeEdge.Bottom or SurfaceResizeEdge.BottomLeft or SurfaceResizeEdge.BottomRight;

        // 拖角时按鼠标动得更多的那一向定尺寸，横向拖得多就跟宽度、竖向拖得多就跟高度
        var horizontal = left || right;
        var vertical = top || bottom;
        var widthDriven = horizontal && !vertical ||
                          horizontal && vertical &&
                          Math.Abs(propCardW - curCardW) / curCardW >= Math.Abs(propCardH - curCardH) / curCardH;

        var newCardW = widthDriven
            ? AppSettingsStore.ResolveCameraAlertCardWidth(propCardW)
            : AppSettingsStore.ResolveCameraAlertCardWidth(propCardH * AppSettingsStore.CameraAlertCardAspect);
        var newCardH = newCardW / AppSettingsStore.CameraAlertCardAspect;

        var newOuterW = (int)Math.Round(newCardW * scale + insetPx + frameX);
        var newOuterH = (int)Math.Round(newCardH * scale + insetPx + frameY);
        if (newOuterW < 1 || newOuterH < 1) return false;

        int x, y;
        if (left) x = cur.Right - newOuterW;
        else if (right) x = curLeft;
        else x = curLeft + (curOuterW - newOuterW) / 2;

        if (top) y = cur.Bottom - newOuterH;
        else if (bottom) y = curTop;
        else y = curTop + (curOuterH - newOuterH) / 2;

        if (outer.X == x && outer.Y == y && outer.Width == newOuterW && outer.Height == newOuterH)
            return false;
        outer = new PixelRect(x, y, newOuterW, newOuterH);
        return true;
    }

    /// <summary>macOS 自绘缩放的同一套约束：客户区尺寸 / 原点（DIP），锁 16:9、夹宽度上下限、对边不动。</summary>
    protected override bool OnMacSurfaceSizing(ref double width, ref double height, ref double x, ref double y,
        SurfaceResizeEdge edge)
    {
        if (!IsAlertMiniStage || edge == SurfaceResizeEdge.None) return false;

        var inset = ContentInset * 2;
        var curW = Width > 1 ? Width : width;
        var curH = Height > 1 ? Height : height;
        var curX = (double)Position.X;
        var curY = (double)Position.Y;
        var curCardW = Math.Max(1d, curW - inset);
        var curCardH = Math.Max(1d, curH - inset);
        var propCardW = Math.Max(1d, width - inset);
        var propCardH = Math.Max(1d, height - inset);

        var left = edge is SurfaceResizeEdge.Left or SurfaceResizeEdge.TopLeft or SurfaceResizeEdge.BottomLeft;
        var right = edge is SurfaceResizeEdge.Right or SurfaceResizeEdge.TopRight or SurfaceResizeEdge.BottomRight;
        var top = edge is SurfaceResizeEdge.Top or SurfaceResizeEdge.TopLeft or SurfaceResizeEdge.TopRight;
        var bottom = edge is SurfaceResizeEdge.Bottom or SurfaceResizeEdge.BottomLeft or SurfaceResizeEdge.BottomRight;

        var widthDriven = (left || right) && !(top || bottom) ||
                          (left || right) && (top || bottom) &&
                          Math.Abs(propCardW - curCardW) / curCardW >= Math.Abs(propCardH - curCardH) / curCardH;

        var newCardW = widthDriven
            ? AppSettingsStore.ResolveCameraAlertCardWidth(propCardW)
            : AppSettingsStore.ResolveCameraAlertCardWidth(propCardH * AppSettingsStore.CameraAlertCardAspect);
        var newW = newCardW + inset;
        var newH = newCardW / AppSettingsStore.CameraAlertCardAspect + inset;

        if (left) x = curX + curW - newW;
        else if (right) x = curX;
        else x = curX + (curW - newW) / 2;

        if (top) y = curY + curH - newH;
        else if (bottom) y = curY;
        else y = curY + (curH - newH) / 2;

        if (Math.Abs(width - newW) < 0.01 && Math.Abs(height - newH) < 0.01 &&
            Math.Abs(x - curX) < 0.01 && Math.Abs(y - curY) < 0.01)
            return false;
        width = newW;
        height = newH;
        return true;
    }

    /// <summary>
    /// 迷你窗拖边框缩放开始 / 结束：开始就把自动关闭倒计时停掉（用户动手了），
    /// 松手把这次改过的卡片宽度记下来，顺带更新落点和其余小窗的叠放位置。
    /// </summary>
    protected override void OnResizeInteractionChanged(bool resizing)
    {
        base.OnResizeInteractionChanged(resizing);
        if (DataContext is not CameraPlayerVm { IsAlertMini: true }) return;

        if (resizing)
        {
            StopAlertAutoClose();
            return;
        }

        var inset = ContentInset * 2;
        var widthDip = ClientSize.Width > 1 ? ClientSize.Width : Width;
        var cardWidth = AppSettingsStore.ResolveCameraAlertCardWidth(widthDip - inset);
        AppSettingsStore.SetCameraAlertCardWidth(cardWidth);
        // 夹完 / 取整后把窗口尺寸对齐到精确的 16:9，下次按这个尺寸弹出
        Width = cardWidth + inset;
        Height = cardWidth / AppSettingsStore.CameraAlertCardAspect + inset;
        SaveAlertPosition();
        // 拖大后窗口底边可能探进任务栏：等这一帧尺寸真正落定后按真实外框再夹一次
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && DataContext is CameraPlayerVm { IsAlertMini: true }
                && PopupPlacement.EnsureOffTaskbar(this))
                SaveAlertPosition();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 迷你窗只留外壳这一层框：画面自己的留白、描边和圆角都收掉，直接铺到卡片边缘，
    /// 名字与事件压在画面上（见 XAML 里 IsAlertMini 那块浮层）；退出迷你态时恢复原样。
    /// </summary>
    private void ApplyAlertStage(bool mini)
    {
        StageBorder.Margin = mini ? new Thickness(0) : new Thickness(20, 0, 20, 12);
        StageBorder.BorderThickness = new Thickness(mini ? 0 : 1);
        StageBorder.CornerRadius = new CornerRadius(mini ? 0 : 16);
    }

    /// <summary>
    /// 退出告警提示态：尺寸、边距与外壳都恢复成常开窗那一套（「查看详情」整窗放大时走这里）。
    /// 返回这之前是否真的是提示态，调用方据此决定要不要重新摆位。
    /// </summary>
    private bool ExitAlertMiniIfNeeded()
    {
        if (DataContext is not CameraPlayerVm vm || !vm.IsAlertMini) return false;

        vm.IsAlertMini = false;
        _alertMiniStage = false;
        // 放大 / 走进回看之后就不算一条提示了：从告警那一叠里摘掉，其余小窗补位
        CameraPlayerHost.NotifyAlertEnded(this);
        // 提示态结束就回到普通窗的层级：常开的画面窗不该一直压在别的程序上面
        Topmost = false;
        StopTopmostGuard();
        MinWidth = 760;
        MinHeight = 500;
        Width = 1040;
        Height = 660;
        ApplyAlertStage(false);
        return true;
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
        ExitAlertMiniIfNeeded();
        // 迷你窗已经开着，ShowCentered 只负责唤起不会重新落位：这里先把大窗摆回该屏正中
        PopupPlacement.CenterOnScreen(this, Width, Height);

        if (detail != null) detail();
        else ShowCentered();
    }

    private void UpdateMaxGlyph()
    {
        var maximized = IsSurfaceMaximized;
        if (MaxGlyph is not null)
        {
            MaxGlyph.Data = Avalonia.Media.Geometry.Parse(maximized ? RestoreData : MaxData);
        }
    }

    /// <summary>顶栏双击铺满 / 还原；按住拖动由整窗的 WindowDragSurface 负责。</summary>
    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (IsSurfaceMaximized) RestoreFromWorkArea();
        else MaximizeToWorkArea();
        UpdateMaxGlyph();
    }

    /// <summary>
    /// 铺满当前屏工作区。系统最大化对外壳窗不能用：透明留白 + 缩放边换算会让卡片贴不到工作区边，
    /// 边上会露出一圈桌面。这里和主窗、监控大屏一样自己算几何，一次写完位置与尺寸。
    /// </summary>
    private void MaximizeToWorkArea()
    {
        var screen = Screens.ScreenFromWindow(this)
                     ?? Screens.ScreenFromPoint(Position)
                     ?? Screens.Primary;
        if (screen is null) return;

        var work = screen.WorkingArea;
        // 工作区为空（显示器热插拔的瞬态）时不能往下走：会把窗口塌成 0×0
        if (work.Width <= 0 || work.Height <= 0) return;

        if (!IsSurfaceMaximized && Width > 0 && Height > 0)
        {
            _normalPosition = Position;
            _normalSize = new Size(Width, Height);
            _hasNormalBounds = true;
        }

        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        // 先把系统外框压干净，再算边界：否则 Width 会按「客户区 + frame」换算，外层溢出工作区
        ApplyWindowChromeNow();
        SetSurfaceMaximized(true);
        SetSurfaceBounds(work);
        Position = work.Position;
        Width = WindowSizeLimits.ClampWidth(work.Width / scaling, MinWidth);
        Height = WindowSizeLimits.ClampHeight(work.Height / scaling, MinHeight);
    }

    /// <summary>还原：先缩回普通边界，再放回四周留白（顺序反了卡片会被工作区裁一圈）。</summary>
    private void RestoreFromWorkArea()
    {
        ApplyWindowChromeNow();
        if (_hasNormalBounds)
        {
            // 落点所在的屏决定换算比例；macOS 的落位单位是逻辑点（Scaling 恒为 1）
            var scale = Screens.ScreenFromPoint(_normalPosition)?.Scaling
                        ?? (OperatingSystem.IsMacOS() ? 1 : RenderScaling);
            if (scale <= 0) scale = 1;
            var width = WindowSizeLimits.ClampWidth(_normalSize.Width, MinWidth);
            var height = WindowSizeLimits.ClampHeight(_normalSize.Height, MinHeight);
            SetSurfaceBounds(new PixelRect(_normalPosition, new PixelSize(
                (int)Math.Round(width * scale),
                (int)Math.Round(height * scale))));
            Position = _normalPosition;
            Width = width;
            Height = height;
        }
        SetSurfaceMaximized(false);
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
    {
        CameraPtzInput.Leave(GetPtz());
        // 变焦也收掉：鼠标离开画面就停在当前倍率，不会一直变下去
        GetZoom()?.StopRepeat();
    }

    private void OnPtzPressed(object? sender, PointerPressedEventArgs e)
        => CameraPtzInput.Press(GetPtz(), sender as Border, e);

    private void OnPtzReleased(object? sender, PointerReleasedEventArgs e)
        => CameraPtzInput.Release(GetPtz(), sender as Border, e);

    private void OnPtzCaptureLost(object? sender, RoutedEventArgs e)
        => CameraPtzInput.CaptureLost(GetPtz(), sender as Border, e);

    private ViewModels.CameraPtzPad? GetPtz()
        => (DataContext as ViewModels.CameraPlayerVm)?.Ptz;

    // ===== 保存的视角：四角按钮展开底部一行，点角度胶囊闭环转回去 =====

    private void OnViewpointToggleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CameraPlayerVm vm) vm.Viewpoints.Toggle();
    }

    private async void OnViewpointSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CameraPlayerVm vm) await vm.Viewpoints.SaveAsync();
    }

    private async void OnViewpointGoClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CameraViewpointItem item } && DataContext is CameraPlayerVm vm)
            await vm.Viewpoints.GotoAsync(item);
    }

    /// <summary>删除保存的视角：先弹强确认弹窗，勾选确认后才删角度和示例图。</summary>
    private async void OnViewpointDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: CameraViewpointItem item }) return;
        if (DataContext is not CameraPlayerVm vm) return;

        var confirm = new ConfirmDeleteVm("删除保存的视角", item.Label, "云台视角 · 含画面缩略图", new[]
        {
            "保存的转动角度和画面缩略图会一并删除",
            "删除后无法恢复，需要重新保存"
        });
        if (await ConfirmDeleteWindow.AskAsync(this, confirm))
            vm.Viewpoints.Delete(item);
    }

    // ===== 物理变焦键：和云台键同一套「按住连发、松开即停」的指针处理 =====

    private void OnZoomPressed(object? sender, PointerPressedEventArgs e)
    {
        var pad = GetZoom();
        if (pad == null || sender is not Border key) return;
        if (!e.GetCurrentPoint(key).Properties.IsLeftButtonPressed) return;

        key.Classes.Add("PtzOn");
        pad.Start(key.Tag as string == "in");
        e.Pointer.Capture(key);
        e.Handled = true;
    }

    private void OnZoomReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pad = GetZoom();
        if (pad == null || sender is not Border key) return;
        key.Classes.Remove("PtzOn");
        pad.StopRepeat();
        e.Handled = true;
    }

    private void OnZoomCaptureLost(object? sender, RoutedEventArgs e)
    {
        if (sender is not Border key) return;
        key.Classes.Remove("PtzOn");
        GetZoom()?.StopRepeat();
    }

    private ViewModels.CameraZoomPad? GetZoom()
        => (DataContext as ViewModels.CameraPlayerVm)?.Zoom;
}
