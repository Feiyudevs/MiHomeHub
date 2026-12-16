// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 快捷键 / 定时任务 / 摄像头告警的桌面 toast 卡：无边框、置顶、不抢焦点。
/// 只负责「长什么样 + 动效参数」，每个窗口的落点与堆叠节奏由 <see cref="Services.HotkeyToast"/> 控制。
/// 开关状态靠图标底色、状态徽标（已开启 / 已关闭）、进度条三者同时表达，彩色一目了然。
/// </summary>
public partial class HotkeyToastWindow : Window
{
    /// <summary>定时任务用的时钟图标（24 网格，与 GeoClock 同形）。</summary>
    private static readonly Geometry ClockIcon = Geometry.Parse(
        "M12,4 A8,8 0 1 1 12,20 A8,8 0 1 1 12,4 M12,8 L12,12 L15,14");

    /// <summary>入场 / 退场时卡片纵向位移的幅度（DIP）。</summary>
    private const double LiftDip = 10;

    private readonly TranslateTransform _lift = new();
    private readonly ScaleTransform _progressScale = new();
    private readonly Geometry? _boltIcon;
    private readonly Geometry? _cameraIcon;
    private readonly Geometry? _deviceIcon;

    private Action? _onClicked;
    private Action? _dismiss;

    /// <summary>拖动开始前的窗口位置：松手时位置变了就算拖过，避免拖完误触发卡片点击。</summary>
    private PixelPoint? _dragStart;
    private bool _dragged;

    /// <summary>拖完松手：落点交给宿主记成整张提示队列的锚点。</summary>
    public event Action? DragEnded;

    public HotkeyToastWindow()
    {
        InitializeComponent();

        _boltIcon = IconPath.Data;
        _cameraIcon = Geometry.Parse(
            "M12,4.5 A7.5,7.5 0 1 1 12,19.5 A7.5,7.5 0 1 1 12,4.5 M12,9 A3,3 0 1 1 12,15 A3,3 0 1 1 12,9");
        // 离线设备用的信号图标：和 GeoWifi 同形，两段弧 + 底部圆点
        _deviceIcon = Geometry.Parse(
            "M5,11.5 A7,7 0 0 1 19,11.5 M8.5,14.5 A3.5,3.5 0 0 1 15.5,14.5 M12,17.5 m-1.2,0 a1.2,1.2 0 1 0 2.4,0 a1.2,1.2 0 1 0 -2.4,0");
        // 可点击的提示走 Card 命中；普通提示 IsHitTestVisible=false，不挡鼠标
        Card.PointerReleased += (_, _) =>
        {
            // 刚拖过窗：这次松手是拖拽收尾，不再当点击打开对应内容
            if (_dragged)
            {
                _dragged = false;
                return;
            }
            var action = _onClicked;
            if (action == null) return;
            _onClicked = null;
            _dismiss?.Invoke();
            action();
        };
        Card.PointerPressed += OnCardPointerPressed;
        CloseButton.Click += (_, _) =>
        {
            _onClicked = null;
            _dismiss?.Invoke();
        };
        Card.RenderTransform = _lift;
        ProgressFill.RenderTransform = _progressScale;
    }

    /// <summary>
    /// 卡片空白处按住拖着整窗走；关闭按钮自己处理点击，不抢。拖完位置有变化就把落点交回宿主，
    /// 同一条提示队列下次还从这里开始叠。
    /// </summary>
    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        for (var v = e.Source as Visual; v != null && !ReferenceEquals(v, this); v = v.GetVisualParent())
            if (v is Button) return;

        _dragStart = Position;
        _dragged = false;
        try
        {
            BeginMoveDrag(e);
        }
        catch (Exception ex)
        {
            // 某些窗口状态下不允许拖动，记一行就走，不挡点击
            DesktopLog.Write($"提示卡拖动失败：{ex.Message}");
            return;
        }

        if (_dragStart is { } start && Position != start)
        {
            _dragged = true;
            DragEnded?.Invoke();
        }
    }

    /// <summary>写入两行文案、开关状态与左侧图标：第一行是任务名，第二行是这次执行结果。</summary>
    /// <paramref name="onClick"/> 非空 = 这条提示可点，窗口临时放开命中测试。
    /// <paramref name="persistent"/> 常驻模式：放开命中测试让用户点 ×，隐藏倒计时进度条。
    public void SetContent(string head, string body, HotkeyToastKind kind,
        HotkeyToastGlyph glyph = HotkeyToastGlyph.Bolt, Action? onClick = null, Action? dismiss = null,
        bool persistent = false, Avalonia.Media.Imaging.Bitmap? thumbnail = null)
    {
        HeadText.Text = head;
        BodyText.Text = body;
        // 有事件截图就盖在图标位显示截图，否则回到图标
        ThumbImage.Source = thumbnail;
        ThumbBox.IsVisible = thumbnail != null;
        IconTile.IsVisible = thumbnail == null;
        IconPath.Data = glyph switch
        {
            HotkeyToastGlyph.Clock => ClockIcon,
            HotkeyToastGlyph.Camera => _cameraIcon,
            HotkeyToastGlyph.Device => _deviceIcon,
            _ => _boltIcon
        };
        StateText.Text = kind switch
        {
            HotkeyToastKind.On => "已开启",
            HotkeyToastKind.Off => "已关闭",
            HotkeyToastKind.Warn => "部分完成",
            HotkeyToastKind.Failed => "未执行",
            HotkeyToastKind.Alert => "点击查看",
            _ => "已完成"
        };

        _onClicked = onClick;
        _dismiss = dismiss;
        // 常驻要能点 × 关闭，所以和「卡片可点」一样放开命中测试
        IsHitTestVisible = onClick != null || persistent;
        CloseButton.IsVisible = persistent;
        ProgressTrack.IsVisible = !persistent;
        Card.Cursor = onClick != null ? new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) : null;

        Card.Classes.Set("alert", kind == HotkeyToastKind.Alert);
        Card.Classes.Set("on", kind == HotkeyToastKind.On);
        Card.Classes.Set("off", kind == HotkeyToastKind.Off);
        Card.Classes.Set("warn", kind == HotkeyToastKind.Warn);
        Card.Classes.Set("failed", kind == HotkeyToastKind.Failed);
    }

    /// <summary>每次新提示开始前把动效复位：卡片下沉待入场、进度条满格。</summary>
    public void ResetMotion()
    {
        _lift.Y = LiftDip;
        _progressScale.ScaleX = 1;
    }

    /// <summary>入场 / 退场位移：<paramref name="t"/> 从 0（下沉）到 1（贴齐）。</summary>
    public void SetLift(double t) => _lift.Y = LiftDip * (1 - Math.Clamp(t, 0, 1));

    /// <summary>停留倒计时进度：<paramref name="remaining"/> 从 1 收到 0。</summary>
    public void SetProgress(double remaining)
        => _progressScale.ScaleX = Math.Clamp(remaining, 0, 1);
}
