// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 隐私锁定的密码窗：锁定期间不铺任何遮罩，只有真的要打开主界面时才弹这一块。
/// 顶层小卡、居中、不进全屏，输对密码交给 <see cref="PrivacyLock.Unlock"/> 恢复界面。
/// </summary>
public partial class PrivacyLockWindow : Window
{
    private readonly Screen? _screen;
    private bool _allowClose;

    /// <summary>XAML 设计器 / 反序列化用的无参构造。</summary>
    public PrivacyLockWindow()
    {
        InitializeComponent();
        Closing += OnClosing;
    }

    public PrivacyLockWindow(Screen? screen) : this()
    {
        _screen = screen;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        CenterOnScreen();
        Dispatcher.UIThread.Post(FocusPassword, DispatcherPriority.Loaded);
    }

    /// <summary>把密码窗摆到指定屏正中（没给屏就摆主屏正中）。</summary>
    private void CenterOnScreen()
    {
        try
        {
            var screens = Screens;
            var screen = _screen ?? screens.Primary;
            if (screen is null) return;
            var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
            var width = (int)(Width * scaling);
            var height = (int)(Height * scaling);
            Position = new PixelPoint(
                screen.Bounds.X + Math.Max(0, (screen.Bounds.Width - width) / 2),
                screen.Bounds.Y + Math.Max(0, (screen.Bounds.Height - height) / 2));
        }
        catch (Exception error)
        {
            DesktopLog.Write($"[privacy-lock] center failed: {error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>把密码窗叫到最前并选中已输入的内容，接着打字即可。</summary>
    public void FocusPassword()
    {
        try
        {
            PasswordBox.Focus();
            PasswordBox.SelectAll();
        }
        catch
        {
            // 窗口还没完成布局时 Focus 可能落空，下次激活会再试
        }
    }

    /// <summary>解锁成功后由 <see cref="PrivacyLock"/> 调用来真正关窗。</summary>
    public void CloseForUnlock() => CloseWith(true);

    /// <summary>进程退出：放行关闭。</summary>
    public void CloseForShutdown() => CloseWith(true);

    private void CloseWith(bool allow)
    {
        _allowClose = allow;
        try
        {
            if (IsVisible) Close();
        }
        catch (Exception error)
        {
            DesktopLog.Write($"[privacy-lock] close prompt failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            _allowClose = true;
            return;
        }

        // 锁定期间关不掉（Alt+F4 / 系统关闭）：要退出只能用下面的「退出应用」
        e.Cancel = true;
    }

    /// <summary>按住卡片就能拖走，弹窗不会钉死在屏幕正中。</summary>
    private void OnCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        try { BeginMoveDrag(e); } catch { /* 某些窗口状态下不允许拖动，忽略 */ }
    }

    private void OnUnlockClick(object? sender, RoutedEventArgs e) => Submit();

    /// <summary>重新输入时把上次的错误提示收掉，别一直红着。</summary>
    private void OnPasswordChanged(object? sender, TextChangedEventArgs e) => ErrorText.Text = "";

    /// <summary>退出应用：忘了密码时的出口。退出只结束进程，不会解开任何东西。</summary>
    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is MainWindow main)
        {
            main.ExitApplication();
            return;
        }
        Environment.Exit(0);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Submit();
    }

    private void Submit()
    {
        var password = PasswordBox.Text ?? "";
        if (password.Length == 0)
        {
            ShowError("请输入密码");
            return;
        }

        // 解锁成功时 PrivacyLock 会把这一扇关掉，这里不用再收
        if (PrivacyLock.Unlock(password)) return;

        ShowError("密码不正确");
        PasswordBox.SelectAll();
        PasswordBox.Focus();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        Card.Opacity = 0.96;
        DispatcherTimer.RunOnce(() => Card.Opacity = 1, TimeSpan.FromMilliseconds(160));
    }
}
