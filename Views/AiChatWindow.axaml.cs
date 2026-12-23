// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// AI 面板的窗口壳：内容全部由 <see cref="AiChatVm"/> 驱动，
/// 这里只负责摆放、拖拽、把新消息滚到底、回车发送与 Esc 收起。
/// </summary>
public partial class AiChatWindow : SurfaceWindow
{
    // 与 GeoMax 同一套 24 网格圆角线标：最大化 = 单方框，还原 = 两层错位方框
    private const string MaxData = "M6,3 H18 Q21,3 21,6 V18 Q21,21 18,21 H6 Q3,21 3,18 V6 Q3,3 6,3 Z";
    private const string RestoreData = "M8,8 H19 Q21,8 21,10 V19 Q21,21 19,21 H10 Q8,21 8,19 Z M4,16 V5 Q4,3 6,3 H16 Q18,3 18,5 V8";

    /// <summary>上次拖到哪儿；存盘，跨重启也接着用。</summary>
    private static PixelPoint? _lastPosition;

    /// <summary>上次的窗口尺寸，留到首次显示前再套（那时候屏幕信息才一定拿得到）。</summary>
    private Size? _savedSize;

    // 铺满工作区前的常态几何：还原时要原样放回去
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _hasNormalBounds;

    private readonly AiChatVm _vm;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    /// <summary>模板里的标题栏：双击它等于最大化 / 还原。</summary>
    private Panel? _titleBar;

    // 毛玻璃主题：历史记录侧栏露面之前先抓一块它背后的屏幕画面，排版后切出侧栏那一块糊成底
    private ScreenFrost.Shot? _histFrostShot;

    private void GrabHistoryFrost()
    {
        _histFrostShot = null;
        if (!ThemeStore.Glass || !ScreenFrost.Available) return;
        if (this is not Visual topVisual) return;
        var scale = RenderScaling;
        var origin = topVisual.PointToScreen(new Point(0, 0));
        var size = ClientSize;
        _histFrostShot = ScreenFrost.Grab(new PixelRect(
            origin.X, origin.Y,
            (int)Math.Ceiling(Math.Max(1, size.Width) * scale),
            (int)Math.Ceiling(Math.Max(1, size.Height) * scale)));
    }

    private void QueueHistoryFrost(int tries = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ThemeStore.Glass || !_vm.IsHistoryOpen) return;
            if (HistPage.Bounds.Width < 2 || HistPage.Bounds.Height < 2)
            {
                if (tries < 4) QueueHistoryFrost(tries + 1);
                return;
            }
            if (_histFrostShot is null)
            {
                // 抓不到屏时退回不透明深底，别留一层透出正文的透明板
                HistPage.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                return;
            }
            PixelPoint? origin = null;
            if (HistPage.Parent is Visual parent)
                origin = parent.PointToScreen(new Point(HistPage.Bounds.X, HistPage.Bounds.Y));
            var brush = ScreenFrost.Slice(_histFrostShot, HistPage, dim: 0.5,
                tint: Color.FromRgb(0x0E, 0x12, 0x1D), screenOrigin: origin);
            HistPage.Background = (IBrush?)brush ?? new SolidColorBrush(ScreenFrost.SolidFallback);
        }, DispatcherPriority.Render);
    }

    private void ClearHistoryFrost()
    {
        _histFrostShot = null;
        HistPage.ClearValue(Border.BackgroundProperty);
    }

    // 毛玻璃主题：输入框旁的「技能」浮层同样先抓屏、再切块糊成底（Popup 在独立 HWND 里，不能靠窗口级模糊）
    private ScreenFrost.Shot? _skillsFrostShot;

    private void GrabSkillsFrost()
    {
        _skillsFrostShot = null;
        if (!ThemeStore.Glass) return;
        if (!ScreenFrost.Available)
        {
            SkillsCard.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
            return;
        }
        // 露面前先垫实心底，避免贴图算好之前透出一帧透明板
        SkillsCard.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
        var scale = RenderScaling;
        var origin = SkillsButton.PointToScreen(new Point(0, 0));
        // 浮层贴按钮上方展开（宽 310、最高约 300 DIP）：四周多留一圈余量，贴屏幕边也能切到足够像素
        const double padLeft = 24;
        const double width = 310 + padLeft * 2;
        const double verticalSpan = 380;
        _skillsFrostShot = ScreenFrost.Grab(new PixelRect(
            (int)Math.Round(origin.X - padLeft * scale),
            (int)Math.Round(origin.Y - verticalSpan * scale),
            (int)Math.Round(width * scale),
            (int)Math.Round(verticalSpan * scale)));
    }

    private void QueueSkillsFrost(int tries = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ThemeStore.Glass || !_vm.IsSkillsMenuOpen) return;
            if (SkillsCard.Bounds.Width < 2 || SkillsCard.Bounds.Height < 2)
            {
                if (tries < 4) QueueSkillsFrost(tries + 1);
                return;
            }
            if (_skillsFrostShot is null)
            {
                SkillsCard.Background = new SolidColorBrush(ScreenFrost.SolidFallback);
                return;
            }
            var brush = ScreenFrost.Slice(_skillsFrostShot, SkillsCard, dim: 0.42,
                tint: Color.FromRgb(0x0F, 0x14, 0x22));
            SkillsCard.Background = (IBrush?)brush ?? new SolidColorBrush(ScreenFrost.SolidFallback);
        }, DispatcherPriority.Render);
    }

    private void ClearSkillsFrost()
    {
        _skillsFrostShot = null;
        SkillsCard.ClearValue(Border.BackgroundProperty);
    }

    private void OnThemeStoreChanged()
    {
        if (_vm.IsSkillsMenuOpen) _vm.IsSkillsMenuOpen = false;
        ClearSkillsFrost();
        if (ThemeStore.Glass) return;
        ClearHistoryFrost();
    }

    public AiChatWindow(AiChatVm vm)
    {
        InitializeComponent();
        SkillsPopup.PlacementTarget = SkillsButton;
        SkillsPopup.PropertyChanged += (_, e) =>
        {
            if (e.Property == Popup.IsOpenProperty && e.NewValue is true) GrabSkillsFrost();
        };
        SkillsPopup.Opened += (_, _) => QueueSkillsFrost();
        SkillsPopup.Closed += (_, _) => ClearSkillsFrost();
        FollowGlassTheme();
        _vm = vm;
        DataContext = vm;

        // 看大图的缩放 + 平移：用一个显式矩阵，避免 TransformGroup 的位移被一起缩放导致轴心漂移
        LightboxImage.RenderTransform = _lightboxTransform;

        // 要在首次 Show 前套上图标：任务栏按钮建好后再换会留下空白
        // 只套图标，不走 WindowIconHelper 的 ShowInTaskbar 延迟放行：那套会让已显示的窗口 hide/show 一次，
        // 打开时整窗闪一下；本窗一直在任务栏里，图标在首次显示时就已经就位
        Icon = WindowIconHelper.AppIcon;
        vm.Messages.CollectionChanged += OnMessagesChanged;
        vm.Streamed += ScrollToEnd;
        vm.CloseRequested += Close;
        vm.SpeechHintNudge += OnSpeechHintNudge;
        vm.VisionHintNudge += OnVisionHintNudge;
        vm.ModelHintNudge += OnModelHintNudge;
        vm.FocusInputRequested += OnFocusInputRequested;
        vm.Draw.SaveAsRequested += OnDrawSaveAs;
        vm.ImagePreviewRequested += OnIconImagePreview;
        vm.IconSaveAsRequested += OnIconSaveAs;
        vm.IconTargetPickRequested += OnIconTargetPick;
        vm.PropertyChanged += OnVmPropertyChanged;
        ThemeStore.Changed += OnThemeStoreChanged;
        // 右键「粘贴」和 Ctrl+V 都会先抛这个事件：剪贴板里是图就拦下来挂成待发图
        InputBox.PastingFromClipboard += OnInputPasting;
        // 绘图提示词框同理：粘进来的是图就挂成参考图，纯文本照旧交给输入框
        DrawPromptBox.PastingFromClipboard += OnDrawInputPasting;
        // 麦克风：轻点切换录制 / 停止；按住说话，松开结束（对话与绘图两处输入框共用）
        _ = new MicPressGesture(
            MicButton,
            () => _vm.IsDictating,
            () => _vm.StartDictationCommand.Execute(null),
            () => _vm.StopDictationCommand.Execute(null));
        _ = new MicPressGesture(
            DrawMicButton,
            () => _vm.IsDictating,
            () => _vm.StartDictationCommand.Execute(null),
            () => _vm.StopDictationCommand.Execute(null));
        Opened += (_, _) =>
        {
            HookTitleBar();
            UpdateMaxGlyph();
            InputBox.Focus();
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SavePanelState();
        };
        PositionChanged += (_, e) =>
        {
            if (IsSurfaceMaximized || WindowState != WindowState.Normal) return;
            _lastPosition = e.Point;
            RestartSaveTimer();
        };
        SizeChanged += (_, _) =>
        {
            if (!IsSurfaceMaximized && WindowState == WindowState.Normal) RestartSaveTimer();
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AiChatVm.IsPinned)) return;
            RestartSaveTimer();
        };
        Closed += (_, _) =>
        {
            vm.Messages.CollectionChanged -= OnMessagesChanged;
            vm.Streamed -= ScrollToEnd;
            vm.CloseRequested -= Close;
            vm.SpeechHintNudge -= OnSpeechHintNudge;
            vm.VisionHintNudge -= OnVisionHintNudge;
            vm.ModelHintNudge -= OnModelHintNudge;
            vm.FocusInputRequested -= OnFocusInputRequested;
            vm.Draw.SaveAsRequested -= OnDrawSaveAs;
            vm.ImagePreviewRequested -= OnIconImagePreview;
            vm.IconSaveAsRequested -= OnIconSaveAs;
            vm.IconTargetPickRequested -= OnIconTargetPick;
            vm.PropertyChanged -= OnVmPropertyChanged;
            ThemeStore.Changed -= OnThemeStoreChanged;

            if (_titleBar is not null) _titleBar.DoubleTapped -= OnTitleBarDoubleTapped;

            // 收起面板时退出记录页：下次打开回到对话，而不是停在记录列表
            if (vm.IsHistoryOpen) vm.IsHistoryOpen = false;

            CloseLightbox();
            // 关窗就收掉仍在收听的语音输入，别让麦克风留在后台
            vm.AbortDictationOnClose();
            vm.PersistNow();
            SavePanelState();
        };

        // 最大化 / 还原时换字形，窗口状态从系统改（Win+↑、任务栏菜单）也要跟上
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) UpdateMaxGlyph();
        };

        // 独立窗口不继承主窗口的主题，自己跟一份；主界面切浅色/深色时同步
        if (Application.Current is { } app)
        {
            RequestedThemeVariant = app.ActualThemeVariant;
            app.ActualThemeVariantChanged += (_, _) => RequestedThemeVariant = app.ActualThemeVariant;
        }

        var state = LoadPanelState();
        _lastPosition ??= state.Pos;
        _savedSize = state.Size;
        if (state.Pin is { } pin) vm.IsPinned = pin;
    }

    private void RestartSaveTimer()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>
    /// 窗口露面：卡片、影子全透明，玻璃宿主内容也先压着，等首帧布局落稳再同一拍亮出。
    /// 不能直接 Show 也不能做透明度淡入 —— 透明帧里能看到窗口背后的原样画面，
    /// 磨砂却是 OnOpened 才挂上的，中间几帧半透明/没磨砂叠在一起就是「打开连闪几下」。
    /// </summary>
    public override void Show()
    {
        var reveal = !IsVisible && WindowState != WindowState.Minimized;
        if (reveal)
        {
            HoldGlassHostOnShow = true;
            SnapSurfaceToEnter();
            SurfaceShadow.Opacity = 0;
        }

        base.Show();

        if (reveal)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible) return;
                // 先把正文滚到最后一条再亮出窗口：首帧就停在最新消息上，不会再从顶部跳到底闪一下
                Shell.ScrollBodyToEndNow();
                HoldGlassHostOnShow = false;
                // 卡片和宿主缩放直接回到 1.0（不播动画），磨砂内容与卡片同一拍上屏
                ResetSurfaceEntrance();
                PrimeGlassHostForShow();
                SurfaceShadow.Transitions = null;
                SurfaceShadow.Opacity = 1;
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// 拖到哪儿开哪儿；第一次打开放在屏幕右下角的工作区里，不跟主窗口绑死。
    /// 独立顶层窗：不挂 Owner，单独最小化 / 最大化，任务栏有自己的一格。
    /// </summary>
    public void ShowPanel()
    {
        if (Application.Current is { } app) RequestedThemeVariant = app.ActualThemeVariant;

        // 从任务栏或主界面入口再次唤出：先还原，再拿到前台
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        if (!IsVisible)
        {
            if (_savedSize is { } size)
            {
                ApplySavedSize(size);
                _savedSize = null;
            }

            Position = ResolveStartPosition();
            Show();
        }

        Activate();
        InputBox.Focus();

        // 首次露面滚到最后一条在 Show() 亮出前完成；带图的消息高度会晚一点撑开，再补一次
        DispatcherTimer.RunOnce(ScrollToEnd, TimeSpan.FromMilliseconds(120));
    }

    /// <summary>存档的窗口尺寸按当前屏幕可用区夹一次，换了小屏也不会整窗落在屏幕外。</summary>
    private void ApplySavedSize(Size size)
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        var scale = screen is { Scaling: > 0 } ? screen.Scaling : 1;
        var maxW = screen is null ? 1280 : screen.WorkingArea.Width / scale - 24;
        var maxH = screen is null ? 900 : screen.WorkingArea.Height / scale - 24;

        Width = Math.Clamp(size.Width, MinWidth, Math.Max(MinWidth, maxW));
        Height = Math.Clamp(size.Height, MinHeight, Math.Max(MinHeight, maxH));
    }

    private PixelPoint ResolveStartPosition()
    {
        if (_lastPosition is { } saved && Screens.ScreenFromPoint(saved) is { } savedScreen)
        {
            var area = savedScreen.WorkingArea;
            return new PixelPoint(
                Math.Clamp(saved.X, area.X, area.X + Math.Max(0, area.Width - (int)Width)),
                Math.Clamp(saved.Y, area.Y, area.Y + Math.Max(0, area.Height - (int)Height)));
        }

        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        var work = screen?.WorkingArea ?? new PixelRect(0, 0, 1280, 800);
        return new PixelPoint(
            Math.Max(work.X, work.Right - (int)Width - 48),
            Math.Max(work.Y, work.Bottom - (int)Height - 72));
    }

    private const string PanelStateMetaKey = "ai.panel_state";
    // v2 起默认不置顶；旧档只存过 pin 没存版本，里面的 true 是当年的默认值，不再沿用
    private const int PanelStateVersion = 2;

    private void SavePanelState()
    {
        // 铺满 / 最大化 / 最小化时的几何不是用户想要的常态，不覆盖上次的常态位置和尺寸
        if (IsSurfaceMaximized || WindowState != WindowState.Normal) return;
        if (_lastPosition is not { } p) return;
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

        var pin = _vm.IsPinned ? "true" : "false";
        var w = (int)Math.Round(ClientSize.Width);
        var h = (int)Math.Round(ClientSize.Height);
        // 位置存不下不是大事，下次回默认位
        AiDatabase.TrySetMeta(PanelStateMetaKey, $"{{\"v\":{PanelStateVersion},\"x\":{p.X},\"y\":{p.Y},\"w\":{w},\"h\":{h},\"pin\":{pin}}}");
    }

    private static (PixelPoint? Pos, Size? Size, bool? Pin) LoadPanelState()
    {
        try
        {
            var text = AiDatabase.TryGetMeta(PanelStateMetaKey);
            if (string.IsNullOrEmpty(text)) return (null, null, null);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);

            PixelPoint? pos = null;
            if (doc.RootElement.TryGetProperty("x", out var x) && doc.RootElement.TryGetProperty("y", out var y))
                pos = new PixelPoint(x.GetInt32(), y.GetInt32());

            Size? size = null;
            if (doc.RootElement.TryGetProperty("w", out var w) && doc.RootElement.TryGetProperty("h", out var h))
            {
                var sw = w.GetInt32();
                var sh = h.GetInt32();
                if (sw > 0 && sh > 0) size = new Size(sw, sh);
            }

            var version = doc.RootElement.TryGetProperty("v", out var v) && v.TryGetInt32(out var n) ? n : 1;
            bool? pin = version >= PanelStateVersion
                        && doc.RootElement.TryGetProperty("pin", out var p)
                        && p.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? p.GetBoolean()
                : null;

            return (pos, size, pin);
        }
        catch
        {
            // 文件坏了就当没存过
        }

        return (null, null, null);
    }

    private void HookTitleBar()
    {
        if (_titleBar is not null) return;
        _titleBar = Shell.GetVisualDescendants().OfType<Panel>().FirstOrDefault(p => p.Name == "DialogHeader");
        if (_titleBar is null) return;

        _titleBar.DoubleTapped += OnTitleBarDoubleTapped;
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        // 标题栏上压着按钮 / 下拉时不抢双击
        if (e.Source is Visual source &&
            (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;

        ToggleMaximize();
    }

    private void UpdateMaxGlyph()
    {
        if (MaxGlyph is null) return;
        MaxGlyph.Data = Geometry.Parse(IsSurfaceMaximized ? RestoreData : MaxData);
    }

    private void ToggleMaximize()
    {
        if (IsSurfaceMaximized) RestoreFromWorkArea();
        else MaximizeToWorkArea();
        UpdateMaxGlyph();
    }

    /// <summary>
    /// 铺满当前屏工作区。外壳窗不能用系统最大化（透明留白 + 缩放边换算会让卡片贴不到工作区边），
    /// 和监控独立窗一样自己算几何，一次写完位置与尺寸。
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

    /// <summary>带着「铺满工作区」的几何关窗，窗口再次打开会按最大化尺寸：先收掉再关。</summary>
    protected override void OnClosed(EventArgs e)
    {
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

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Shell.ScrollBodyToEnd();

    /// <summary>记录整行点击：在当前对话框里打开这段历史；右侧归档 / 删除钮自己吃点击，不重复触发。</summary>
    private void OnHistoryRowTapped(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AiSessionItem item }) return;
        if (e.Source is Visual source && source.GetVisualAncestors().OfType<Button>().Any()) return;
        _vm.OpenSessionCommand.Execute(item);
    }

    /// <summary>点历史侧栏左边的暗底就收起侧栏。</summary>
    private void OnHistoryScrimTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (_vm.IsHistoryOpen) _vm.ToggleHistoryCommand.Execute(null);
    }

    /// <summary>
    /// 记录页开着时输入框被整页盖住：把焦点挪到返回钮，别让用户对着看不见的输入框继续打字；
    /// 收起来再还回输入框。
    /// </summary>
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiChatVm.ShowArchived))
        {
            // 换分栏回到列表顶部，别把上一栏的滚动位置带过去
            Dispatcher.UIThread.Post(() => HistScroll.Offset = default, DispatcherPriority.Loaded);
            return;
        }

        if (e.PropertyName == nameof(AiChatVm.IsDrawMode))
        {
            // 切页把焦点带到对应的输入框：对话是聊天框，绘图是提示词
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (_vm.IsDrawMode) DrawPromptBox.Focus();
                    else InputBox.Focus();
                },
                DispatcherPriority.Loaded);
            return;
        }

        if (e.PropertyName != nameof(AiChatVm.IsHistoryOpen)) return;

        // 毛玻璃主题：历史侧栏露面之前先抓屏，等排版后把磨砂铺到侧栏上
        if (_vm.IsHistoryOpen)
        {
            GrabHistoryFrost();
            QueueHistoryFrost();
        }
        else
        {
            ClearHistoryFrost();
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_vm.IsHistoryOpen)
                {
                    HistScroll.Offset = default;
                    HistPage.Focus();
                }
                else
                {
                    InputBox.Focus();
                }
            },
            DispatcherPriority.Loaded);
    }

    private void OnSpeechHintNudge() => ShakeHint(SpeechHintBar);

    private void OnModelHintNudge() => ShakeHint(ModelHintBar);

    /// <summary>气泡的「编辑」把话塞进输入框之后，光标跟过去；技能写进输入框后同样落到末尾。</summary>
    private void OnFocusInputRequested()
        => Dispatcher.UIThread.Post(() =>
        {
            InputBox.Focus();
            InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);

    /// <summary>输入框左侧「技能」：点一下刷新并展开全部已装技能，再点收起。</summary>
    private void OnSkillsButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm.IsSkillsMenuOpen)
        {
            _vm.IsSkillsMenuOpen = false;
            return;
        }
        _vm.RefreshComposerSkills();
        _vm.IsSkillsMenuOpen = true;
    }

    /// <summary>浮层里点中一条技能：把技能名加进输入框并收起浮层。</summary>
    private void OnComposerSkillClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AiComposerSkillItem item })
            _vm.InsertComposerSkill(item);
    }

    private void OnVisionHintNudge() => ShakeHint(VisionHintBar);

    /// <summary>左右抖一下：提醒看底部那行，不再往对话里刷一条重复的红字。</summary>
    private static void ShakeHint(Visual target)
    {
        var tx = new TranslateTransform();
        target.RenderTransform = tx;
        var steps = new[] { -6.0, 6, -5, 4, -2, 0 };
        var i = 0;
        DispatcherTimer.Run(() =>
        {
            tx.X = steps[i++];
            return i < steps.Length;
        }, TimeSpan.FromMilliseconds(45));
    }

    private void ScrollToEnd() => Shell.ScrollBodyToEnd();

    /// <summary>回车发送；Shift+Enter 留给输入框自己换行。</summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        _vm.SendCommand.Execute(null);
    }

    /// <summary>放行一次文本粘贴：确认剪贴板里没图后，把这次粘贴原样还给输入框用。</summary>
    private bool _pastingPlainText;

    // ==================== 看大图 ====================

    /// <summary>看大图时由这里解码出来的位图；关掉时要释放。绘图结果那张归结果自己管，不在这里释放。</summary>
    private Bitmap? _lightboxOwned;

    private const double LightboxMinScale = 0.2;
    private const double LightboxMaxScale = 8.0;
    private double _lightboxScaleValue = 1;
    private Point _lightboxOffset;
    private bool _lightboxDragging;
    private Point _lightboxDragStart;
    private Point _lightboxOffsetStart;
    private static readonly Cursor LightboxHandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor LightboxMoveCursor = new(StandardCursorType.SizeAll);
    private readonly MatrixTransform _lightboxTransform = new();

    /// <summary>点已显示的图（待发缩略图、对话里的图、绘图结果）放大查看。</summary>
    private void OnImageTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: { } item }) return;

        Bitmap? full = item switch
        {
            AiAttachment attachment => DecodeAttachment(attachment),
            DrawResultItem result => result.Image,
            _ => null,
        };
        if (full is null) return;

        e.Handled = true;
        ShowLightbox(full, owns: item is AiAttachment);
    }

    /// <summary>搜图换图标：单击候选格子只选中，不替换。</summary>
    private void OnIconCandidateTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: AiImageOption option }) return;
        option.SelectRequested?.Invoke();
    }

    /// <summary>搜图换图标：双击候选格子放大看大图。</summary>
    private void OnIconCandidateDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: AiImageOption option }) return;
        e.Handled = true;
        option.PreviewRequested?.Invoke();
    }

    /// <summary>放大看候选图：复用看大图浮层，图归气泡持有，浮层不负责释放。</summary>
    private void OnIconImagePreview(IImage image)
    {
        if (image is Bitmap bitmap) ShowLightbox(bitmap, owns: false);
    }

    /// <summary>搜图换图标：弹出全局设备选择弹窗，从设备 / 房间 / 场景里单选一个要设成图标的对象。</summary>
    private async Task<AiIconTarget?> OnIconTargetPick(IReadOnlyList<AiIconTarget> targets, AiIconTarget? selected, CancellationToken ct)
    {
        if (targets.Count == 0) return null;
        var picker = new TargetPickerWindow();
        picker.ConfigureIconTargets(targets, selected, "点一个对象选中，确定后回到搜图卡片",
            "确定后回到搜图卡片，选一张图再确认替换");
        picker.FitTo(this);
        await picker.ShowDialog(this);
        ct.ThrowIfCancellationRequested();
        return picker.Confirmed ? picker.SelectedIconTarget : null;
    }

    /// <summary>候选图「另存为…」：弹系统保存框，把下载到的图片字节写到用户选的位置。</summary>
    private async Task<IconSaveAsResult> OnIconSaveAs(byte[] data, string ext, string suggestedName)
    {
        try
        {
            ext = ext.Length > 0 ? ext : "png";
            var typeName = ext switch
            {
                "svg" => "SVG 矢量图",
                "gif" => "GIF 图片",
                "webp" => "WebP 图片",
                "jpg" or "jpeg" => "JPEG 图片",
                _ => "PNG 图片",
            };
            var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "另存图片",
                SuggestedFileName = suggestedName,
                DefaultExtension = ext,
                FileTypeChoices =
                [
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                    {
                        Patterns = [$"*.{ext}"],
                    },
                ],
            });

            var path = file?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return IconSaveAsResult.Canceled;

            await File.WriteAllBytesAsync(path, data);
            return IconSaveAsResult.Success(path);
        }
        catch (Exception ex)
        {
            return IconSaveAsResult.Fail(ex.Message);
        }
    }

    /// <summary>缩略图只有 160 像素，放大看用原图那一份 base64 现解一张。</summary>
    private static Bitmap? DecodeAttachment(AiAttachment attachment)
    {
        try
        {
            var bytes = Convert.FromBase64String(attachment.Image.Base64);
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void ShowLightbox(Bitmap image, bool owns)
    {
        CloseLightbox();
        _lightboxOwned = owns ? image : null;
        _lightboxScaleValue = 1;
        _lightboxOffset = default;
        _lightboxDragging = false;
        LightboxImage.Cursor = LightboxHandCursor;
        ApplyLightboxTransform();
        LightboxImage.Source = image;
        Lightbox.IsVisible = true;
    }

    private void CloseLightbox()
    {
        if (!Lightbox.IsVisible) return;
        _lightboxDragging = false;
        Lightbox.IsVisible = false;
        LightboxImage.Source = null;
        LightboxImage.Cursor = LightboxHandCursor;
        ApplyLightboxTransform();
        _lightboxOwned?.Dispose();
        _lightboxOwned = null;
    }

    private void ApplyLightboxTransform()
    {
        // RenderTransformOrigin 必须写成 50%,50%（Avalonia 里 0.5,0.5 会被当成 0.5 像素的左上角原点）：
        // 绕图片中心做矩阵变换，再叠加位移：display = center + scale * (local - center) + offset
        // display = center + scale * (local - center) + offset，所以矩阵里只放缩放与位移
        var s = _lightboxScaleValue;
        _lightboxTransform.Matrix = new Matrix(
            s, 0, 0, s,
            _lightboxOffset.X,
            _lightboxOffset.Y);
        LightboxImage.Cursor = s > 1.001 ? LightboxMoveCursor : LightboxHandCursor;
    }

    /// <summary>滚轮以指针位置为中心缩放：指针下的那一点缩放前后不动。</summary>
    private void OnLightboxWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!Lightbox.IsVisible) return;
        e.Handled = true;
        if (Math.Abs(e.Delta.Y) < 1e-6) return;

        var next = Math.Clamp(_lightboxScaleValue * Math.Pow(1.15, e.Delta.Y), LightboxMinScale, LightboxMaxScale);
        if (Math.Abs(next - _lightboxScaleValue) < 1e-6) return;

        // 图片铺满 Lightbox 减去留白后的区域，转轴取它的布局中心（Lightbox 坐标系）
        var bounds = LightboxImage.Bounds;
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        var p = e.GetPosition(Lightbox) - center;
        var ratio = next / _lightboxScaleValue;
        // 缩放前后指针下的同一点保持不动：t' = p - ratio * (p - t)
        _lightboxOffset = p - (p - _lightboxOffset) * ratio;
        _lightboxScaleValue = next;
        ApplyLightboxTransform();
    }

    /// <summary>按住图片拖动平移；左键按下才接管，滚轮缩放后的位置跟着指针走。</summary>
    private void OnLightboxImagePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!Lightbox.IsVisible) return;
        if (!e.GetCurrentPoint(Lightbox).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        _lightboxDragging = true;
        _lightboxDragStart = e.GetPosition(Lightbox);
        _lightboxOffsetStart = _lightboxOffset;
        e.Pointer.Capture(LightboxImage);
        LightboxImage.Cursor = LightboxMoveCursor;
    }

    private void OnLightboxImageMoved(object? sender, PointerEventArgs e)
    {
        if (!_lightboxDragging) return;
        if (!e.GetCurrentPoint(Lightbox).Properties.IsLeftButtonPressed)
        {
            EndLightboxDrag(e);
            return;
        }

        var pos = e.GetPosition(Lightbox);
        _lightboxOffset = _lightboxOffsetStart + (pos - _lightboxDragStart);
        ApplyLightboxTransform();
        e.Handled = true;
    }

    private void OnLightboxImageReleased(object? sender, PointerReleasedEventArgs e) => EndLightboxDrag(e);

    private void OnLightboxImageCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _lightboxDragging = false;
        ApplyLightboxTransform();
    }

    private void EndLightboxDrag(PointerEventArgs e)
    {
        if (!_lightboxDragging) return;
        _lightboxDragging = false;
        e.Pointer.Capture(null);
        ApplyLightboxTransform();
        e.Handled = true;
    }

    private void OnLightboxBackdropPressed(object? sender, PointerPressedEventArgs e) => CloseLightbox();

    /// <summary>
    /// 在气泡空白处（内边距、短行右侧、段间空隙）按下也能开始拖拽选择：
    /// 把点击位置换算成最近一处文字位置，然后把指针交给文字块，后续拖拽沿用文字块自带的选择逻辑。
    /// </summary>
    private void OnBubblePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border border) return;
        if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;

        // 点在按钮 / 图片 / 输入框等交互元素上，或本来就在可选中文本上：交给它们自己处理
        for (Visual? node = e.Source as Visual; node is not null && !ReferenceEquals(node, border); node = node.GetVisualParent())
        {
            if (node is SelectableTextBlock or Button or CheckBox or TextBox or ScrollViewer or Image) return;
            if (node is Control { Cursor: not null }) return;
        }

        AiSelectableTextBlock? block = null;
        foreach (var descendant in border.GetVisualDescendants())
        {
            if (descendant is AiSelectableTextBlock found)
            {
                block = found;
                break;
            }
        }
        if (block is null || block.Bounds.Width <= 0 || block.Bounds.Height <= 0) return;

        var pos = block.HitTextPosition(e.GetPosition(block));

        block.Focus();
        block.SelectionStart = pos;
        block.SelectionEnd = pos;
        e.Pointer.Capture(block);
        e.Handled = true;
    }

    private void OnLightboxClose(object? sender, RoutedEventArgs e) => CloseLightbox();

    /// <summary>
    /// 输入框的粘贴统一先过这里：剪贴板里是图片（截图、复制的位图或复制的图片文件）就挂成待发图；
    /// 纯文本照旧交给输入框自己贴。右键菜单「粘贴」和 Ctrl+V 都会触发这个事件。
    /// </summary>
    private async void OnInputPasting(object? sender, RoutedEventArgs e)
    {
        if (_pastingPlainText) return;
        e.Handled = true;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            if (await TryAttachClipboardImageAsync(clipboard)) return;

            _pastingPlainText = true;
            try { InputBox.Paste(); }
            finally { _pastingPlainText = false; }
        }
        catch (TimeoutException)
        {
            // 剪贴板被别的程序占着，等同没粘
        }
        catch (Exception ex)
        {
            _vm.AttachImageFailed($"粘贴失败：{ex.Message}");
        }
    }

    /// <summary>剪贴板里有图就挂进待发列表并返回 true；纯文本返回 false。</summary>
    private async Task<bool> TryAttachClipboardImageAsync(IClipboard clipboard)
    {
        // 截图、网页或聊天窗口里复制的位图
        var bitmap = await clipboard.TryGetBitmapAsync();
        if (bitmap is not null)
        {
            using (bitmap)
            {
                if (!_vm.CanAddImage)
                {
                    _vm.AttachImageFailed($"一次最多发 {AiImageCodec.MaxImages} 张图");
                    return true;
                }

                using var png = new MemoryStream();
                bitmap.Save(png);
                _vm.AttachImageBytes(png.ToArray());
            }
            return true;
        }

        // 资源管理器里复制的图片文件
        var files = await clipboard.TryGetFilesAsync();
        if (files is null) return false;

        var attached = false;
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path) || !AiImageCodec.IsSupportedExtension(path)) continue;
            attached = true;
            if (!_vm.CanAddImage)
            {
                _vm.AttachImageFailed($"一次最多发 {AiImageCodec.MaxImages} 张图");
                break;
            }
            _vm.AttachImage(path);
        }
        return attached;
    }

    /// <summary>绘图提示词同理：回车出图，Shift+Enter 换行。</summary>
    private void OnDrawPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        _vm.Draw.GenerateCommand.Execute(null);
    }

    /// <summary>放行一次绘图提示词框的纯文本粘贴：确认剪贴板里没图后原样还给输入框。</summary>
    private bool _drawPastingPlainText;

    /// <summary>
    /// 绘图提示词框的粘贴统一先过这里：剪贴板里是图就挂成参考图；纯文本照旧交给输入框自己贴。
    /// Ctrl+V 与右键菜单「粘贴」都会触发这个事件。
    /// </summary>
    private async void OnDrawInputPasting(object? sender, RoutedEventArgs e)
    {
        if (_drawPastingPlainText) return;
        e.Handled = true;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            if (await TryAttachDrawClipboardImageAsync(clipboard)) return;

            _drawPastingPlainText = true;
            try { DrawPromptBox.Paste(); }
            finally { _drawPastingPlainText = false; }
        }
        catch (TimeoutException)
        {
            // 剪贴板被别的程序占着，等同没粘
        }
        catch (Exception ex)
        {
            _vm.Draw.AttachImageFailed($"粘贴失败：{ex.Message}");
        }
    }

    /// <summary>剪贴板里有图就挂成绘图参考图并返回 true；纯文本返回 false。</summary>
    private async Task<bool> TryAttachDrawClipboardImageAsync(IClipboard clipboard)
    {
        var bitmap = await clipboard.TryGetBitmapAsync();
        if (bitmap is not null)
        {
            using (bitmap)
            {
                if (!_vm.Draw.CanAddImage)
                {
                    _vm.Draw.AttachImageFailed($"一次最多传 {AiImageCodec.MaxImages} 张参考图");
                    return true;
                }

                using var png = new MemoryStream();
                bitmap.Save(png);
                _vm.Draw.AttachImageBytes(png.ToArray());
            }
            return true;
        }

        var files = await clipboard.TryGetFilesAsync();
        if (files is null) return false;

        var attached = false;
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path) || !AiImageCodec.IsSupportedExtension(path)) continue;
            attached = true;
            if (!_vm.Draw.CanAddImage)
            {
                _vm.Draw.AttachImageFailed($"一次最多传 {AiImageCodec.MaxImages} 张参考图");
                break;
            }
            _vm.Draw.AttachImage(path);
        }
        return attached;
    }

    /// <summary>绘图页选参考图：只挑图片，一次可多选，交给视图模型解码与限量。</summary>
    private async void OnDrawAttachImage(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "选参考图",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new Avalonia.Platform.Storage.FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"],
                    },
                ],
            });

            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;
                _vm.Draw.AttachImage(path);
                if (!_vm.Draw.CanAddImage) break;
            }
        }
        catch (Exception ex)
        {
            _vm.Draw.AttachImageFailed($"选图失败：{ex.Message}");
        }

        DrawPromptBox.Focus();
    }

    /// <summary>另存为：弹系统保存框，写完把路径记到结果上。</summary>
    private async Task OnDrawSaveAs(DrawResultItem item)
    {
        try
        {
            // 按原图格式落扩展名：SVG 存矢量原文，PNG / GIF / WebP 各自原样存
            var ext = item.Extension.Length > 0 ? item.Extension : "png";
            var typeName = ext switch
            {
                "svg" => "SVG 矢量图",
                "gif" => "GIF 图片",
                "webp" => "WebP 图片",
                "jpg" or "jpeg" => "JPEG 图片",
                _ => "PNG 图片",
            };
            var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "保存图片",
                SuggestedFileName = $"绘图-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}",
                DefaultExtension = ext,
                FileTypeChoices =
                [
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                    {
                        Patterns = [$"*.{ext}"],
                    },
                ],
            });

            var path = file?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return;

            await File.WriteAllBytesAsync(path, item.Data);
            item.SavedPath = path;
        }
        catch (Exception ex)
        {
            _vm.Draw.ReportError($"保存失败：{ex.Message}");
        }
    }

    /// <summary>选图：只挑图片，一次可以选多张，交给视图模型去解码与限量。</summary>
    private async void OnAttachImage(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "选一张图",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new Avalonia.Platform.Storage.FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"],
                    },
                ],
            });

            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;
                _vm.AttachImage(path);
                if (!_vm.CanAddImage) break;
            }
        }
        catch (Exception ex)
        {
            _vm.AttachImageFailed($"选图失败：{ex.Message}");
        }

        InputBox.Focus();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;

        // 正在看大图：Esc 只关大图
        if (Lightbox.IsVisible)
        {
            CloseLightbox();
            return;
        }

        // 记录页先退一层；它收起来之后再按 Esc 才关整个面板
        if (_vm.IsHistoryOpen)
        {
            _vm.IsHistoryOpen = false;
            return;
        }

        // 能力清单同理：先退回对话，再关窗
        if (_vm.IsCapabilityOpen)
        {
            _vm.CloseCapabilityCommand.Execute(null);
            return;
        }

        // 设置页同理：先退回当前工作区，再退对话，最后才关窗
        if (_vm.Config.IsConfigOpen)
        {
            _vm.Config.CloseConfigCommand.Execute(null);
            return;
        }

        // 绘图设置页同理：先退回绘图，再退对话，最后才关窗
        if (_vm.Draw.IsConfigOpen)
        {
            _vm.Draw.CloseConfigCommand.Execute(null);
            return;
        }

        // 语音设置页同理
        if (_vm.Speech.IsConfigOpen)
        {
            _vm.Speech.CloseConfigCommand.Execute(null);
            return;
        }

        // 功能开关页同理
        if (_vm.Features.IsConfigOpen)
        {
            _vm.Features.CloseConfigCommand.Execute(null);
            return;
        }

        if (_vm.IsDrawMode)
        {
            _vm.ShowChatCommand.Execute(null);
            return;
        }

        Close();
    }
}
