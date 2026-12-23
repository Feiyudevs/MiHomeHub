// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 全局快捷键后端：Windows 走键盘钩子、macOS 走 Carbon 热键，界面只认这一套接口。
/// 接口留在共享层，两个平台的实现各自在 Services/Windows 与 Services/MacOS。
/// </summary>
internal interface IHotkeyBackend
{
    /// <summary>绑定命中（已在 UI 线程上投递）。</summary>
    event Action<HotkeyBinding>? Triggered;

    /// <summary>命中过的绑定松开（已在 UI 线程上投递）：语音输入法靠它区分短按与长按。</summary>
    event Action<HotkeyBinding>? Released;

    /// <summary>录制完成（已在 UI 线程上投递）。</summary>
    event Action<HotkeyCombo>? Captured;

    /// <summary>录制过程中修饰键变化（已在 UI 线程上投递）：界面据此「按一个显示一个」。</summary>
    event Action<HotkeyModifier>? CaptureProgress;

    /// <summary>录制被取消（Esc / 超时）。</summary>
    event Action? CaptureCancelled;

    /// <summary>钩子/tap 是否装上：装不上时快捷键整体不可用，界面据此给提示。</summary>
    bool Available { get; }

    /// <summary>
    /// 最近一次注册失败的原因：macOS 上组合被别的程序占用时最常见，界面据此提示用户换组合。
    /// 没有失败时为 null。
    /// </summary>
    string? LastRegistrationError { get; }

    /// <summary>是否正在录制组合键。</summary>
    bool Capturing { get; }

    void Initialize(bool enabled, IEnumerable<HotkeyBinding> bindings);
    void InstallHook();
    void SetBindings(bool enabled, IEnumerable<HotkeyBinding> bindings);
    void SetEnabled(bool enabled);
    void BeginCapture();
    void EndCapture();

    /// <summary>
    /// 为录制准备全局监听：返回 false 表示「全局收不到按键」（比如 macOS 缺辅助功能权限），
    /// 此时界面应退回窗口内录制，而不是直接拒绝录制。
    /// </summary>
    bool EnsureCaptureReady();
}
