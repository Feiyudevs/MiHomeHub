// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 隐私锁定：设了密码之后，整个应用（主界面、桌面组件、托盘菜单、独立画面窗）先收起来，
/// 下次要打开主界面时弹一个密码窗，输入正确密码才恢复。
/// <para>
/// 锁定本身不铺任何遮罩：屏幕保持原样，桌面和其它程序照常用，只是本软件的东西都收掉了。
/// 密码问在「要进主界面」这一刻（托盘、快捷键、桌面双击、第二实例都落到 <see cref="ShowPrompt"/>）。
/// </para>
/// </summary>
public static class PrivacyLock
{
    /// <summary>主窗口：只在 UI 线程上写；读的地方（ShowMainWindow 之类）也都在 UI 线程。</summary>
    private static Window? _main;

    private static PrivacyLockWindow? _prompt;
    private static bool _locked;
    private static bool _handlerInstalled;
    private static bool _applied;

    /// <summary>锁定前可见、被我们收起来的窗口；解锁时按原样放回。</summary>
    private static List<Window> _hidden = new();

    private static bool _mainWasVisible;
    private static WindowState _mainWasState = WindowState.Normal;

    /// <summary>解锁成功（窗口已经恢复）。App 用它把主界面带出来。</summary>
    public static event Action? Unlocked;

    /// <summary>隐私锁定是否可用（已设密码）。</summary>
    public static bool IsEnabled => PrivacyLockStore.IsConfigured;

    /// <summary>当前是否处于锁定状态。低层钩子线程也会读，所以用 volatile。</summary>
    public static bool IsLocked => Volatile.Read(ref _locked);

    /// <summary>App 建好主窗后调用一次：登记主窗，并挂上「锁定期间新窗口一律关掉」的兜底。</summary>
    public static void Attach(Window main)
    {
        _main = main;
        if (_handlerInstalled) return;
        _handlerInstalled = true;

        Window.WindowOpenedEvent.AddClassHandler<Window>(
            static (window, _) => OnWindowOpened(window),
            RoutingStrategies.Direct | RoutingStrategies.Bubble);
    }

    /// <summary>锁定。要求已设密码；重复调用无副作用。任意线程可调。</summary>
    public static void Lock()
    {
        if (!IsEnabled || IsLocked) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Lock);
            return;
        }

        // 闸门先落，再当场收窗：启动时这一步发生在主窗 Opened 里（托盘图标已由 SetupTray 建好），
        // 当场收掉能少露一帧界面内容；锁定本身不铺任何遮罩，屏幕保持桌面原样。
        _locked = true;
        DesktopLog.Write("[privacy-lock] lock");
        ApplyLock();
    }

    /// <summary>输入密码解锁；密码不对返回 false，密码窗留在原处。</summary>
    public static bool Unlock(string password)
    {
        if (!IsLocked) return true;
        if (!PrivacyLockStore.Verify(password)) return false;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            var ok = true;
            Dispatcher.UIThread.Invoke(() => ok = Restore());
            return ok;
        }
        return Restore();
    }

    /// <summary>
    /// 要进主界面：开着锁就弹密码窗（已经开着就只叫到前面），没锁就什么都不做。
    /// 托盘左右键、快捷键、桌面双击、第二实例都走这里。
    /// </summary>
    public static void ShowPrompt()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ShowPrompt);
            return;
        }
        if (!IsLocked) return;

        if (_prompt is { } opened)
        {
            try
            {
                if (!opened.IsVisible) opened.Show();
                opened.Activate();
                opened.FocusPassword();
            }
            catch (Exception ex)
            {
                DesktopLog.Write($"[privacy-lock] prompt focus failed: {ex.GetType().Name}: {ex.Message}");
            }
            return;
        }

        var main = _main ?? Lifetime?.MainWindow;
        Screen? screen = null;
        try
        {
            screen = main?.Screens.ScreenFromPoint(TrayMenuWindow.CursorPosition()) ?? main?.Screens.Primary;
        }
        catch
        {
            // 拿不到屏信息就交给窗口自己居中
        }

        try
        {
            var prompt = new PrivacyLockWindow(screen);
            prompt.Closed += (_, _) =>
            {
                if (ReferenceEquals(_prompt, prompt)) _prompt = null;
            };
            _prompt = prompt;
            prompt.Show();
            prompt.Activate();
            prompt.FocusPassword();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[privacy-lock] prompt failed: {ex.GetType().Name}: {ex.Message}");
            _prompt = null;
        }
    }

    /// <summary>进程退出前放行密码窗的关闭，否则它会拦下系统关闭流程。</summary>
    public static void Shutdown()
    {
        _locked = false;
        _applied = false;
        if (_prompt is { } prompt)
        {
            try { prompt.CloseForShutdown(); } catch { /* 退出途中关不掉也无所谓，进程马上就没了 */ }
            _prompt = null;
        }
        _hidden.Clear();
        _main = null;
    }

    private static void ApplyLock()
    {
        if (!IsLocked || _applied) return;

        var main = _main ?? Lifetime?.MainWindow;
        if (main is null)
        {
            // 没有主窗（安装界面之类）就不锁；也不会把标志位留着，免得后面一直拦东西
            _locked = false;
            return;
        }
        _main = main;
        _applied = true;

        _mainWasVisible = main.IsVisible && main.WindowState != WindowState.Minimized;
        _mainWasState = main.WindowState;

        // 把所有看得见的东西收走：主界面、监控窗、托盘菜单、各种弹窗
        var opened = Lifetime?.Windows;
        _hidden = opened is null
            ? new List<Window>()
            : opened.Where(w => w != main && w is not PrivacyLockWindow && w.IsVisible).ToList();
        foreach (var window in _hidden)
        {
            try { window.Hide(); } catch { /* 单扇收不掉不影响整体锁定 */ }
        }

        try { main.Hide(); } catch { /* 主窗收不掉也要保持锁定 */ }

        // 桌面组件是独立的一套窗（不在 lifetime 的 Windows 里），走它自己的收起逻辑；
        // 总开关保持原样，解锁后按开关放回
        try { DesktopHost.HideAll(); } catch (Exception ex) { DesktopLog.Write($"[privacy-lock] hide desktop failed: {ex.Message}"); }
    }

    private static bool Restore()
    {
        _locked = false;
        _applied = false;

        if (_prompt is { } prompt)
        {
            _prompt = null;
            try { prompt.CloseForUnlock(); } catch { /* 关不掉就留着，下面还会再清一次 */ }
        }
        DesktopLog.Write("[privacy-lock] unlock");

        // 桌面组件按总开关放回（锁定只是把它收起来，没改用户的开关）
        try
        {
            if (DesktopHost.Enabled) DesktopHost.ShowAll();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[privacy-lock] restore desktop failed: {ex.Message}");
        }

        // 其它独立窗：锁之前看得见的原样放回；期间被业务关掉的就不管了
        foreach (var window in _hidden)
        {
            try
            {
                if (!window.IsVisible) window.Show();
            }
            catch
            {
                // 窗口已经销毁：跳过即可
            }
        }
        _hidden.Clear();

        var main = _main ?? Lifetime?.MainWindow;
        if (main is not null && _mainWasVisible)
        {
            try
            {
                if (!main.IsVisible) main.Show();
                if (_mainWasState == WindowState.Minimized) main.WindowState = WindowState.Minimized;
                else
                {
                    main.WindowState = _mainWasState;
                    main.Activate();
                }
            }
            catch (Exception ex)
            {
                DesktopLog.Write($"[privacy-lock] restore main failed: {ex.Message}");
            }
        }

        // 解锁成功总要回到主界面：锁着的时候应用是被收起来的，用户输密码就是为了进来
        try { Unlocked?.Invoke(); } catch (Exception ex) { DesktopLog.Write($"[privacy-lock] unlock callback failed: {ex.Message}"); }
        return true;
    }

    private static void OnWindowOpened(Window window)
    {
        if (!IsLocked) return;
        if (window is PrivacyLockWindow) return;

        // 锁着的时候冒出来的新窗（告警、语音、快捷键气泡……）一律关掉；
        // 排到后面一拍是因为窗口还在自己的 Opened 关联逻辑里，当场 Close 容易撞重入
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLocked || window is PrivacyLockWindow) return;
            try
            {
                if (window.IsVisible) window.Close();
            }
            catch
            {
                // 已经关掉 / 还没真正打开：忽略
            }
        }, DispatcherPriority.Background);
    }

    private static IClassicDesktopStyleApplicationLifetime? Lifetime =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
}
