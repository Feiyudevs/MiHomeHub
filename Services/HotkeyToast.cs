// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>toast 表达的结果类型：决定图标、状态徽标与进度条的配色。</summary>
public enum HotkeyToastKind
{
    /// <summary>设备 / 自动化被打开。</summary>
    On,
    /// <summary>设备 / 自动化被关闭。</summary>
    Off,
    /// <summary>场景已执行、多步全部完成。</summary>
    Done,
    /// <summary>只完成了一部分（有离线 / 目标不可用 / 失败）。</summary>
    Warn,
    /// <summary>压根没执行（未登录、没有控制卡片、全部失败）。</summary>
    Failed,
    /// <summary>新告警事件（摄像头云端提醒），用琥珀色区别于执行结果。</summary>
    Alert
}

/// <summary>toast 左侧图标：快捷键用闪电，定时任务用时钟，摄像头事件用相机。</summary>
public enum HotkeyToastGlyph
{
    Bolt,
    Clock,
    Camera
}

/// <summary>
/// 桌面 toast 的单例：快捷键与定时任务共用同一个无边框窗口，连续触发只替换文案并重置计时，
/// 不会叠出一串窗口。上浮淡入 → 停留 5s（底部进度条同步收回）→ 下沉淡出 → 隐藏；
/// 用户也可以在设置里改成常驻，直到点 × 或被下一条顶替才消失。
/// </summary>
public static class HotkeyToast
{
    /// <summary>自动消失模式的停留时长，也是底部进度条走完的时间。</summary>
    private const int HoldMs = 5000;

    /// <summary>进度条刷新间隔。</summary>
    private const int TickMs = 40;

    private static HotkeyToastWindow? _window;
    private static CancellationTokenSource? _cts;

    /// <summary>
    /// 显示一条执行结果；任意线程可调，内部会切到 UI 线程。
    /// <paramref name="onClick"/> 非空时卡片可点：点一下收起提示并执行回调（如打开对应摄像头画面）。
    /// </summary>
    /// <paramref name="persistentOverride"/> 非空时覆盖全局消失方式（摄像头告警有自己的独立设置）。</paramref>
    /// <paramref name="thumbnail"/> 可选缩略图（摄像头告警的事件截图）。</paramref>
    public static void Show(string head, string body, HotkeyToastKind kind = HotkeyToastKind.Done,
        HotkeyToastGlyph glyph = HotkeyToastGlyph.Bolt, Action? onClick = null, bool? persistentOverride = null,
        Bitmap? thumbnail = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Show(head, body, kind, glyph, onClick, persistentOverride, thumbnail));
            return;
        }

        ShowCore(head, body, kind, glyph, onClick, persistentOverride, thumbnail);
    }

    /// <summary>点可点击的提示时调用：立刻收起，避免动画倒计时把刚打开的窗盖住。</summary>
    private static void Dismiss()
    {
        _cts?.Cancel();
        _window?.Hide();
    }

    private static async void ShowCore(string head, string body, HotkeyToastKind kind,
        HotkeyToastGlyph glyph, Action? onClick, bool? persistentOverride, Bitmap? thumbnail)
    {
        try
        {
            var window = EnsureWindow();

            // 上一条还在淡入/停留/淡出：直接取消，让位给新文案
            _cts?.Cancel();
            var cts = new CancellationTokenSource();
            _cts = cts;

            // 常驻模式：摄像头告警优先用自己独立设置（-1 = 跟随全局），其余提示用全局
            var persistent = persistentOverride ?? !AppSettingsStore.ToastAutoDismiss;
            window.SetContent(head, body, kind, glyph, onClick, Dismiss, persistent, thumbnail);
            window.ResetMotion();
            window.Opacity = 0;
            if (!window.IsVisible) window.Show();
            window.Topmost = true;

            // 先按实测尺寸贴到右下角，再开始淡入：SizeToContent 的高度要等布局跑完才是真的，
            // 用估算值摆会让卡片第一帧落在偏上 / 偏中的位置，等淡入到一半再跳回角落。
            window.PositionBottomRight();
            await Dispatcher.UIThread.InvokeAsync(window.PositionBottomRight, DispatcherPriority.Loaded);

            const int enterSteps = 7;
            for (var i = 1; i <= enterSteps; i++)
            {
                if (cts.IsCancellationRequested) return;
                var t = i / (double)enterSteps;
                window.Opacity = t;
                window.SetLift(t);
                await Task.Delay(22, cts.Token);
            }

            // 常驻模式：淡入后就这么挂着，不倒计时也不淡出；下一条 toast 会取消本轮，
            // 点 × 会 Dismiss 隐藏。被取消时下面的退场循环会自然跳过。
            if (persistent) return;

            var elapsed = 0;
            while (elapsed < HoldMs)
            {
                await Task.Delay(TickMs, cts.Token);
                elapsed += TickMs;
                window.SetProgress(1 - elapsed / (double)HoldMs);
            }

            const int exitSteps = 6;
            for (var i = exitSteps - 1; i >= 0; i--)
            {
                if (cts.IsCancellationRequested) return;
                var t = i / (double)exitSteps;
                window.Opacity = t;
                window.SetLift(t);
                await Task.Delay(28, cts.Token);
            }

            if (!cts.IsCancellationRequested) window.Hide();
        }
        catch (OperationCanceledException)
        {
            // 被下一条 toast 顶掉，属于正常路径
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"提示 toast 显示失败：{ex.Message}");
        }
    }

    private static HotkeyToastWindow EnsureWindow()
    {
        if (_window != null) return _window;

        _window = new HotkeyToastWindow();
        _window.Closed += (_, _) => _window = null;
        return _window;
    }
}
