// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace MiHomeHub.Controls;

/// <summary>
/// 麦克风按钮手势：轻点切换录制 / 停止；按住说话，松开即结束。
/// 按下时如果还没在听就立刻开始收音，松手时按按住时长决定是保持（轻点）还是收尾（长按）。
/// 用隧道阶段挂事件，先于 Button 自身拿到按下 / 松开，避免 Click 抢焦点。
/// </summary>
public sealed class MicPressGesture
{
    /// <summary>按住超过这个时长算「按住说话」，松手即结束。</summary>
    private const int HoldThresholdMs = 350;

    private readonly Control _target;
    private readonly Func<bool> _isListening;
    private readonly Action _start;
    private readonly Action _stop;
    private bool _pressed;
    private long _pressAt;
    private bool _wasListening;
    private bool _startedOnPress;

    public MicPressGesture(Control target, Func<bool> isListening, Action start, Action stop)
    {
        _target = target;
        _isListening = isListening;
        _start = start;
        _stop = stop;

        target.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        target.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
        target.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_target).Properties.IsLeftButtonPressed) return;

        _pressed = true;
        _pressAt = Stopwatch.GetTimestamp();
        _wasListening = _isListening();
        _startedOnPress = !_wasListening;

        e.Pointer.Capture(_target);
        e.Handled = true;

        if (_startedOnPress) _start();
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        if (e.InitialPressMouseButton != MouseButton.Left && e.Pointer.Type != PointerType.Touch) return;

        _pressed = false;
        var elapsedMs = (Stopwatch.GetTimestamp() - _pressAt) * 1000.0 / Stopwatch.Frequency;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (_wasListening)
        {
            // 本来就在听：轻点或按住，松手都停止
            _stop();
            return;
        }

        // 按住超过阈值：松开即结束；轻点开始则保持收音，等下一次点击再停
        if (elapsedMs >= HoldThresholdMs) _stop();
    }

    /// <summary>按住期间被系统打断（切窗、弹出系统层等）：按松手处理，别让麦克风一直开着。</summary>
    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        if (!_startedOnPress || _wasListening) return;

        var elapsedMs = (Stopwatch.GetTimestamp() - _pressAt) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= HoldThresholdMs && _isListening()) _stop();
    }
}