// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 托盘悬停弹出的告警消息列表：不抢焦点、不激活，鼠标移出图标和弹窗后自动收起；
/// 列表内容与标题栏铃铛浮层共用 <see cref="AlertCenterPanel"/>。
/// </summary>
public partial class AlertHoverWindow : Window
{
    private const double ShadowMargin = 12;

    private readonly DispatcherTimer _leaveTimer;
    private readonly DispatcherTimer _placeTimer;
    private PixelRect? _iconRect;
    private long _shownAt;

    public AlertHoverWindow()
    {
        InitializeComponent();

        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _leaveTimer.Tick += (_, _) => CheckLeave();

        // SizeToContent 在列表增减后会改高度：等布局落定再重新贴到托盘边上
        _placeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _placeTimer.Tick += (_, _) =>
        {
            _placeTimer.Stop();
            if (IsVisible) PlaceNear();
        };
        SizeChanged += (_, _) =>
        {
            if (!IsVisible) return;
            _placeTimer.Stop();
            _placeTimer.Start();
        };
    }

    /// <summary>鼠标移入托盘图标时叫出列表（或刷新悬停状态）。</summary>
    public void ShowHover(MainViewModel vm, Screen? screen, PixelPoint anchor, PixelRect? iconRect = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowHover(vm, screen, anchor, iconRect));
            return;
        }
        var wasVisible = IsVisible;
        if (!wasVisible)
        {
            // 只在真正弹出那一刻定位：鼠标在图标上移动会反复触发 Hovered，
            // 已显示时再按光标重排会让整张卡片跟着指针左右晃
            DataContext = vm;
            _iconRect = iconRect;
            _shownAt = Environment.TickCount64;
            _anchor = anchor;
            _screen = screen;
            Show();
            UpdateLayout();
            PlaceNear();
        }
        // 底色交给卡片自己的主题画刷（CardSolidBrush）：固定不闪，浅色主题下也不会
        // 变成深底配深色文字。不再每次弹出重新抓屏磨砂，背景不会再随桌面变化
        if (!_leaveTimer.IsEnabled) _leaveTimer.Start();
    }

    private Screen? _screen;
    private PixelPoint _anchor;

    /// <summary>立刻收起悬停列表（点托盘左右键、隐私锁定等场景由外面调用）。</summary>
    public void HideHover()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(HideHover);
            return;
        }
        _leaveTimer.Stop();
        _placeTimer.Stop();
        if (IsVisible) Hide();
    }

    private void CheckLeave()
    {
        if (!IsVisible)
        {
            _leaveTimer.Stop();
            return;
        }
        // 刚弹出给一小段宽限，鼠标还在从图标往列表移动的路上别急着收
        if (Environment.TickCount64 - _shownAt < 650) return;

        var cursor = TrayMenuWindow.CursorPosition();
        var onIcon = false;
        if (_iconRect is { } r)
            onIcon = cursor.X >= r.X - 4 && cursor.X <= r.Right + 4 && cursor.Y >= r.Y - 4 && cursor.Y <= r.Bottom + 4;

        var pos = Position;
        var scale = RenderScaling > 0 ? RenderScaling : 1;
        var w = (int)Math.Ceiling((Bounds.Width > 1 ? Bounds.Width : Width) * scale);
        var h = (int)Math.Ceiling((Bounds.Height > 1 ? Bounds.Height : 260) * scale);
        var onPopup = cursor.X >= pos.X && cursor.X <= pos.X + w && cursor.Y >= pos.Y && cursor.Y <= pos.Y + h;

        if (onPopup || onIcon) return;

        HideHover();
    }

    private void PlaceNear()
    {
        var screen = _screen;
        if (screen is null) return;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var work = screen.WorkingArea;
        var anchor = _anchor;

        var boundsH = Bounds.Height > 1 ? Bounds.Height : DesiredSize.Height;
        if (boundsH <= 1 || double.IsNaN(boundsH)) boundsH = 240;
        int cardW = (int)Math.Round((Width - ShadowMargin * 2) * scaling);
        int cardH = (int)Math.Round((boundsH - ShadowMargin * 2) * scaling);
        int margin = (int)Math.Round(ShadowMargin * scaling);
        int gap = (int)Math.Round(10 * scaling);

        int x, y;
        if (anchor.X < work.X)
        {
            x = work.X + gap;
            y = anchor.Y - cardH / 2;
        }
        else if (anchor.X >= work.Right)
        {
            x = work.Right - gap - cardW;
            y = anchor.Y - cardH / 2;
        }
        else if (anchor.Y < work.Y)
        {
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = work.Y + gap;
        }
        else if (anchor.Y >= work.Bottom)
        {
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = work.Bottom - gap - cardH;
        }
        else
        {
            x = anchor.X - cardW - gap;
            y = anchor.Y - cardH - gap;
        }

        x = Math.Clamp(x, work.X + gap, Math.Max(work.X + gap, work.Right - gap - cardW));
        y = Math.Clamp(y, work.Y + gap, Math.Max(work.Y + gap, work.Bottom - gap - cardH));
        Position = new PixelPoint(x - margin, y - margin);
    }
}