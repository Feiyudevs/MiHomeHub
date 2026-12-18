// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// AI 面板的窗口壳：内容全部由 <see cref="AiChatVm"/> 驱动，
/// 这里只负责摆放、拖拽、把新消息滚到底、回车发送与 Esc 收起。
/// </summary>
public partial class AiChatWindow : Window
{
    private const string MaxData = "M0,0 L10,0 L10,10 L0,10 Z";
    private const string RestoreData = "M0,3 L7,3 L7,10 L0,10 Z M3,3 L3,0 L10,0 L10,7 L7,7";

    /// <summary>上次拖到哪儿；存盘，跨重启也接着用。</summary>
    private static PixelPoint? _lastPosition;

    /// <summary>上次的窗口尺寸，留到首次显示前再套（那时候屏幕信息才一定拿得到）。</summary>
    private Size? _savedSize;

    private readonly AiChatVm _vm;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    /// <summary>模板里的标题栏：双击它等于最大化 / 还原。</summary>
    private Panel? _titleBar;

    public AiChatWindow(AiChatVm vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        // 要在首次 Show 前套上图标：任务栏按钮建好后再换会留下空白
        WindowIconHelper.Apply(this);
        vm.Messages.CollectionChanged += OnMessagesChanged;
        vm.Streamed += ScrollToEnd;
        vm.CloseRequested += Close;
        vm.SpeechHintNudge += OnSpeechHintNudge;
        vm.VisionHintNudge += OnVisionHintNudge;
        vm.FocusInputRequested += OnFocusInputRequested;
        vm.Draw.SaveAsRequested += OnDrawSaveAs;
        vm.PropertyChanged += OnVmPropertyChanged;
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
            if (WindowState != WindowState.Normal) return;
            _lastPosition = e.Point;
            RestartSaveTimer();
        };
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal) RestartSaveTimer();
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
            vm.FocusInputRequested -= OnFocusInputRequested;
            vm.Draw.SaveAsRequested -= OnDrawSaveAs;
            vm.PropertyChanged -= OnVmPropertyChanged;

            if (_titleBar is not null) _titleBar.DoubleTapped -= OnTitleBarDoubleTapped;

            // 收起面板时退出记录页：下次打开回到对话，而不是停在记录列表
            if (vm.IsHistoryOpen) vm.IsHistoryOpen = false;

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

    private static string StatePath => Path.Combine(AppPaths.ConfigDir, "ai-panel.json");

    private void SavePanelState()
    {
        // 最大化 / 最小化时的几何不是用户想要的常态，不覆盖上次的常态位置和尺寸
        if (WindowState != WindowState.Normal) return;
        if (_lastPosition is not { } p) return;
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            var pin = _vm.IsPinned ? "true" : "false";
            var w = (int)Math.Round(ClientSize.Width);
            var h = (int)Math.Round(ClientSize.Height);
            File.WriteAllText(StatePath, $"{{\"x\":{p.X},\"y\":{p.Y},\"w\":{w},\"h\":{h},\"pin\":{pin}}}");
        }
        catch
        {
            // 位置存不下不是大事，下次回默认位
        }
    }

    private static (PixelPoint? Pos, Size? Size, bool? Pin) LoadPanelState()
    {
        try
        {
            if (!File.Exists(StatePath)) return (null, null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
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

            bool? pin = doc.RootElement.TryGetProperty("pin", out var p)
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
        MaxGlyph.Data = Geometry.Parse(WindowState == WindowState.Maximized ? RestoreData : MaxData);
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaxGlyph();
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

    /// <summary>气泡的「编辑」把话塞进输入框之后，光标跟过去。</summary>
    private void OnFocusInputRequested()
        => Dispatcher.UIThread.Post(() => InputBox.Focus(), DispatcherPriority.Loaded);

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

    /// <summary>绘图提示词同理：回车出图，Shift+Enter 换行。</summary>
    private void OnDrawPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        _vm.Draw.GenerateCommand.Execute(null);
    }

    /// <summary>另存为：弹系统保存框，写完把路径记到结果上。</summary>
    private async Task OnDrawSaveAs(DrawResultItem item)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "保存图片",
                SuggestedFileName = $"绘图-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                DefaultExtension = "png",
                FileTypeChoices =
                [
                    new Avalonia.Platform.Storage.FilePickerFileType("PNG 图片")
                    {
                        Patterns = ["*.png"],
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
            _vm.Draw.ErrorText = $"保存失败：{ex.Message}";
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

        if (_vm.IsDrawMode)
        {
            _vm.ShowChatCommand.Execute(null);
            return;
        }

        Close();
    }
}
