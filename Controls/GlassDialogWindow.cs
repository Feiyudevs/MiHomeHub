// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using MiHomeHub.Services;

namespace MiHomeHub.Controls;

/// <summary>
/// 毛玻璃主题下承载可拖动弹窗的独立小窗：用 SurfaceWindow 的原生磨砂宿主（HostBackdrop）拿真实实时模糊，
/// 拖动时背后的画面跟着糊；弹窗关闭前由主窗以模态方式持有（ShowDialog），父窗口点不动。
/// 内容由调用方塞进 <see cref="SurfaceWindow.SurfaceContent"/>（整棵弹窗视图搬进窗口，绑定与状态原样保留）。
/// </summary>
internal sealed class GlassDialogWindow : SurfaceWindow
{
    // 当前打开着的玻璃弹窗栈：嵌套弹窗要挂在最上面那扇弹窗上，而不是被它禁用的主窗上
    private static readonly List<GlassDialogWindow> OpenWindows = new();

    public static void Register(GlassDialogWindow window)
    {
        if (!OpenWindows.Contains(window)) OpenWindows.Add(window);
    }

    public static void Unregister(GlassDialogWindow window) => OpenWindows.Remove(window);

    /// <summary>新弹窗的宿主：最上层还开着的玻璃弹窗，没有就退回主窗。</summary>
    public static Window PickOwner(Window fallback)
    {
        for (var i = OpenWindows.Count - 1; i >= 0; i--)
        {
            var window = OpenWindows[i];
            if (window.IsVisible) return window;
        }
        return fallback;
    }

    public GlassDialogWindow()
    {
        UseGlassBackdrop = ThemeStore.Glass;
        UseShadowHost = true;
        ShadowMargin = 34;
        SurfaceCornerRadius = 24;
        ShowInTaskbar = false;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;

        // 必须在 Show 之前就套上玻璃画刷和半透明外壳色：宿主窗要等 OnOpened 才挂上原生磨砂，
        // 晚一步第一帧会先按实色深底画出来，看起来就是「弹窗闪一下才变毛玻璃」
        if (UseGlassBackdrop)
        {
            GlassBrushScope.Apply(this, true);
            // 比主窗的 #33101018 更实一档：弹窗正文多、又常压在亮色桌面上，太透会整窗发紫、白字对比度掉下来
            ShellBackground = new SolidColorBrush(Color.Parse("#C70D0F14"));
        }

        // 弹窗正文沿用主窗那套样式（气泡 / 胶囊 / 列表行都在里面）
        Styles.Add(new StyleInclude(new Uri("avares://MiHomeHub/"))
        {
            Source = new Uri("avares://MiHomeHub/Themes/MainWindowStyles.axaml")
        });
    }

    protected override void OnGlassBackdropChanged(bool active)
    {
        base.OnGlassBackdropChanged(active);
        // 宿主收起 / 切回实色主题：把预置的半透明外壳交还 BgBrush，免得没有磨砂时透出桌面
        if (!active) ShellBackground = null;
    }

    private int _centerAttempts;
    private bool _opened;
    private bool _recenterQueued;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _opened = true;
        _centerAttempts = 0;
        ScheduleCenter();
    }

    /// <summary>
    /// 内容高度变了（展开 / 收起、列表加载完）窗口跟着 SizeToContent 改尺寸：
    /// 不重新居中就会停在旧左上角，看上去立刻歪掉。多次尺寸变化合并到同一帧里重算。
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (!_opened || !IsVisible) return;
        QueueRecenter();
    }

    private void QueueRecenter()
    {
        if (_recenterQueued) return;
        _recenterQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _recenterQueued = false;
            if (!IsVisible) return;
            if (ClientSize.Width < 4 || ClientSize.Height < 4) return;
            PositionOnOwner();
        }, DispatcherPriority.Render);
    }

    /// <summary>SizeToContent 的高度要等一两帧才定稿：量到真实尺寸后再居中，并多跟两帧校准。</summary>
    private void ScheduleCenter()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) return;
            if (ClientSize.Width < 4 || ClientSize.Height < 4)
            {
                if (++_centerAttempts < 8) ScheduleCenter();
                return;
            }
            PositionOnOwner();
            if (++_centerAttempts < 4) ScheduleCenter();
        }, DispatcherPriority.Render);
    }

    private void PositionOnOwner()
    {
        if (Owner is not { } owner || !owner.IsVisible) return;
        try
        {
            var ownerScale = owner.RenderScaling <= 0 ? 1d : owner.RenderScaling;
            var origin = owner.PointToScreen(new Point(0, 0));
            var ownerWidth = owner.ClientSize.Width * ownerScale;
            var ownerHeight = owner.ClientSize.Height * ownerScale;

            var scale = RenderScaling <= 0 ? 1d : RenderScaling;
            var width = ClientSize.Width * scale;
            var height = ClientSize.Height * scale;
            if (width < 2 || height < 2) return;

            var x = origin.X + (int)Math.Round((ownerWidth - width) / 2);
            var y = origin.Y + (int)Math.Round((ownerHeight - height) / 2);

            if (Screens.ScreenFromWindow(owner) is { } screen)
            {
                var wa = screen.WorkingArea;
                if (width <= wa.Width) x = Math.Clamp(x, wa.X, wa.Right - (int)Math.Round(width));
                if (height <= wa.Height) y = Math.Clamp(y, wa.Y, wa.Bottom - (int)Math.Round(height));
            }

            Position = new PixelPoint(x, y);
        }
        catch
        {
            /* 窗口还没有句柄 / 屏幕信息不可用时保持当前落点 */
        }
    }
}