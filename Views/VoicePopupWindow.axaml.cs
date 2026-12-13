// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MiHomeHub.Controls;

namespace MiHomeHub.Views;

/// <summary>
/// 小爱语音指令的独立弹窗：快捷键「小爱同学」唤出，内容与标题栏浮层是同一份
/// <see cref="VoicePanelView"/>，只是外面套一扇真窗口，主界面收进托盘时也能单独用。
/// 交互：按住卡片空白处可拖动窗口，点弹窗外面任意位置或按 Esc 关闭。
/// </summary>
public partial class VoicePopupWindow : Window
{
    public VoicePopupWindow()
    {
        InitializeComponent();
        Panel.CloseRequested += (_, _) => Close();
        Opened += (_, _) =>
        {
            Panel.FocusInputOnOpen();
            Activate();
            // 等真正亮起来之后再听失焦，避免开场那一下自己把自己关掉
            Deactivated += OnDeactivated;
        };
    }

    /// <summary>点弹窗外面（桌面或其他窗口）= 失焦，直接收起，和轻量浮层一致。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible) Close();
    }

    /// <summary>
    /// 卡片空白处按下即拖动窗口。输入框、按钮、音箱选择这些要先拿到点击，
    /// 命中它们时不抢事件，光标 / 下拉才正常。
    /// </summary>
    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsInteractive(e.Source)) return;
        BeginMoveDrag(e);
    }

    private bool IsInteractive(object? source)
    {
        for (var v = source as Visual; v != null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v is TextBox or Button or OptionPicker) return true;
        }
        return false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }
}
