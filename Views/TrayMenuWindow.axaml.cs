// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 托盘菜单：透明无边框窗口承载自绘卡片，比系统原生托盘菜单更贴近应用视觉。
/// 阴影靠窗口透明边距留白，边距需要大于阴影偏移 + 扩散，否则光晕会被窗口裁掉。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private const double ShadowMargin = 20;

    private readonly MainViewModel _vm;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _slide = new();

    // 定位锚点：媒体区在打开过程中才出现/收起时要重排窗口，得拿原锚点再贴一次
    private Screen? _screen;
    private PixelPoint _anchor;

    // 点托盘图标时窗口会先失活隐藏，紧接着才收到 Clicked；用时间戳区分「关闭」和「重新打开」
    private long _hiddenAt;

    // 上一次真正弹出来的时刻：同一次右键又来一条开窗消息时靠它挡掉，避免卡片当面再开一次
    private long _openedAt;

    public event Action? ShowMainRequested;
    public event Action? OpenCameraWallRequested;
    public event Action? ToggleDesktopWidgetsRequested;
    public event Action? ToggleThemeRequested;
    public event Action? OpenSettingsRequested;
    public event Action? RestartRequested;
    public event Action? ExitRequested;

    public TrayMenuWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        Card.RenderTransform = new TransformGroup { Children = { _scale, _slide } };
        Card.RenderTransformOrigin = new RelativePoint(1, 1, RelativeUnit.Relative);

        var ease = new CubicEaseOut();
        Card.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(140), Easing = ease }
        };
        _scale.Transitions = new Transitions
        {
            new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = ease },
            new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = ease }
        };
        _slide.Transitions = new Transitions
        {
            new DoubleTransition { Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = ease }
        };
        Card.Opacity = 0;
        Deactivated += (_, _) => Dismiss();
        _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>设备/音箱数据在菜单开着时到货：媒体区从骨架换成真控件，或家里其实没音箱要收掉，窗口高度跟着重排。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.TrayMediaSlot)) return;
        if (!IsVisible || _screen is null) return;
        // 同步收尾可能在线程池回来，窗口尺寸/位置只能在 UI 线程改
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnViewModelPropertyChanged(sender, e));
            return;
        }

        if (!FitToContent()) return;
        PlaceNear(_screen, _anchor);
    }

    /// <summary>
    /// 按内容的真实尺寸量一次窗口高度。以前这里写死常量（300 / 加媒体区 94），
    /// 只要标题行、菜单项、下拉某个尺寸微变，卡片就会短一截，最后一项「退出」被甩到卡片外面的透明区域里。
    /// 现在高度跟着量出来的内容走，宽固定、只有高自由，文案折行也能算进去。
    /// </summary>
    /// <returns>高度确实变了才返回 true，调用方据此决定要不要重新贴边。</returns>
    private bool FitToContent()
    {
        // 量卡片本身（它没有外边距，DesiredSize 就是「内容 + 1px 边框」），
        // 再补上四周留给阴影的 20px 就是窗口该有的高度
        Card.Measure(new Size(Math.Max(1, Width - ShadowMargin * 2), double.PositiveInfinity));
        var needed = Card.DesiredSize.Height;
        if (!(needed > 0) || double.IsInfinity(needed)) return false;

        var target = Math.Ceiling(needed + ShadowMargin * 2);
        if (Math.Abs(target - Height) < 0.5) return false;
        Height = target;
        return true;
    }

    /// <summary>贴着托盘图标弹出；已经打开时再次触发就是收起。</summary>
    public void ToggleNearAnchor(Screen? screen, PixelPoint anchor)
    {
        if (IsVisible)
        {
            Dismiss();
            return;
        }
        if (Environment.TickCount64 - _hiddenAt < 280)
        {
            _hiddenAt = 0;
            return;
        }
        // 一次右键偶尔会来两条开窗消息（托盘区重绘、溢出区收起都会补发），
        // 刚弹出来就再收到一次的话直接丢掉，不然卡片会当着用户的面「开第二遍」
        if (Environment.TickCount64 - _openedAt < 250) return;
        Open(screen, anchor);
    }

    private void Open(Screen? screen, PixelPoint anchor)
    {
        if (screen is null) return;
        _screen = screen;
        _anchor = anchor;
        // 先刷文案（「显示/隐藏桌面组件」这类字宽不同），再按内容定高度，最后才贴边
        RefreshThemeEntry();
        RefreshDesktopEntry();
        FitToContent();
        DesktopLog.Write($"[traymenu] height={Height} media={_vm.TrayMediaSlot}");
        PlaceNear(screen, anchor);
        // 收起态必须在 Show 之前定好：上一次关闭时卡片停在展开态，
        // 先 Show 再归零的话，第一帧会按满尺寸画一遍，紧接着又缩回去重放一遍入场——看着像开了两次
        SnapToCollapsed();
        RuntimeDiagnostics.Phase("traymenu.show");
        Show();
        RuntimeDiagnostics.Phase("traymenu.activate");
        Activate();
        RuntimeDiagnostics.Phase("idle");
        _openedAt = Environment.TickCount64;
        Dispatcher.UIThread.Post(PlayAppear, DispatcherPriority.Render);
    }

    private void RefreshThemeEntry()
    {
        var light = ThemeStore.IsLight;
        ThemeText.Text = light ? "切换深色主题" : "切换浅色主题";
        SunIcon.IsVisible = !light;
        MoonIcon.IsVisible = light;
    }

    /// <summary>菜单项按此刻桌面上的真实状态显示：看得见就是「隐藏」，看不见就是「显示」。</summary>
    private void RefreshDesktopEntry()
    {
        // 总开关关着时桌面上没有分区，点它就是重新打开
        var visible = DesktopHost.WidgetsVisible;
        DesktopText.Text = visible ? "隐藏桌面组件" : "显示桌面组件";
    }

    /// <summary>
    /// 把卡片拨回收起态（透明度 0、缩放 0.94、下沉 8）。这一步要关掉过渡再写值，
    /// 否则从上次的展开值插值过去，归零这件事本身就成了一次看得见的「收起」动画。
    /// </summary>
    private void SnapToCollapsed()
    {
        var cardTransitions = Card.Transitions;
        var scaleTransitions = _scale.Transitions;
        var slideTransitions = _slide.Transitions;
        Card.Transitions = null;
        _scale.Transitions = null;
        _slide.Transitions = null;

        Card.Opacity = 0;
        _scale.ScaleX = _scale.ScaleY = 0.94;
        _slide.Y = 8;

        Card.Transitions = cardTransitions;
        _scale.Transitions = scaleTransitions;
        _slide.Transitions = slideTransitions;
    }

    /// <summary>入场：只在窗口确实还在显示时展开，期间被收起就不用再动画了。</summary>
    private void PlayAppear()
    {
        if (!IsVisible) return;
        Card.Opacity = 1;
        _scale.ScaleX = _scale.ScaleY = 1;
        _slide.Y = 0;
    }

    private void Dismiss()
    {
        if (!IsVisible) return;
        // 窗口 Hide 不会带走 Popup：下拉开着时先把它一起收起，否则会留在桌面上
        SpeakerPicker.CloseDropDown();
        Hide();
        _hiddenAt = Environment.TickCount64;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) Dismiss();
    }

    /// <summary>
    /// 菜单只该隐藏、不该关闭：窗口一旦被真正关掉（Alt+F4、系统菜单），
    /// 之后再 Show 会抛「Cannot re-show a closed window」，右键菜单就永远出不来了。
    /// 应用退出（lifetime 关闭）时放行。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
        e.Cancel = true;
        Dismiss();
    }

    private void OnShowMainClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        ShowMainRequested?.Invoke();
    }

    private void OnOpenCameraWallClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        OpenCameraWallRequested?.Invoke();
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        OpenSettingsRequested?.Invoke();
    }

    private void OnToggleDesktopClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        ToggleDesktopWidgetsRequested?.Invoke();
    }

    private void OnToggleThemeClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        ToggleThemeRequested?.Invoke();
    }

    private void OnRestartClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        RestartRequested?.Invoke();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        ExitRequested?.Invoke();
    }

    /// <summary>
    /// 贴着任务栏朝向展开：底栏时卡片落在托盘上方、右边缘靠近图标；
    /// 任务栏在其它边时按对应方向避开。最后统一收进工作区内。
    /// </summary>
    private void PlaceNear(Screen? screen, PixelPoint anchor)
    {
        if (screen is null) return;

        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var work = screen.WorkingArea;

        int cardW = (int)Math.Round((Width - ShadowMargin * 2) * scaling);
        int cardH = (int)Math.Round((Height - ShadowMargin * 2) * scaling);
        int margin = (int)Math.Round(ShadowMargin * scaling);
        int gap = (int)Math.Round(10 * scaling);

        int x, y;
        var origin = new RelativePoint(1, 1, RelativeUnit.Relative);

        if (anchor.X < work.X)
        {
            x = work.X + gap;
            y = anchor.Y - cardH / 2;
            origin = new RelativePoint(0, 0.5, RelativeUnit.Relative);
        }
        else if (anchor.X >= work.Right)
        {
            x = work.Right - gap - cardW;
            y = anchor.Y - cardH / 2;
            origin = new RelativePoint(1, 0.5, RelativeUnit.Relative);
        }
        else if (anchor.Y < work.Y)
        {
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = work.Y + gap;
            origin = new RelativePoint(1, 0, RelativeUnit.Relative);
        }
        else
        {
            var bottom = anchor.Y >= work.Bottom ? work.Bottom - gap : anchor.Y - gap;
            x = anchor.X + (int)Math.Round(16 * scaling) - cardW;
            y = bottom - cardH;
        }

        x = Math.Clamp(x, work.X + gap, Math.Max(work.X + gap, work.Right - gap - cardW));
        y = Math.Clamp(y, work.Y + gap, Math.Max(work.Y + gap, work.Bottom - gap - cardH));

        Card.RenderTransformOrigin = origin;
        Position = new PixelPoint(x - margin, y - margin);
    }

    /// <summary>当前鼠标位置（物理像素）。跨平台：Windows 走 user32，macOS 走 CoreGraphics。</summary>
    public static PixelPoint CursorPosition()
    {
        // 全限定名：本类里已有一个同名成员 CursorPosition，裸写会解析成方法组
        return MiHomeHub.Services.CursorPosition.TryGet(out var p) ? p : default;
    }
}
