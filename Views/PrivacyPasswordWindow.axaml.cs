// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>隐私锁定密码弹窗的三种用途。</summary>
public enum PrivacyPasswordMode
{
    /// <summary>第一次设置密码（开启隐私锁定）。</summary>
    Create,

    /// <summary>改密码：先验当前密码，再收新密码。</summary>
    Change,

    /// <summary>关闭隐私锁定：验完当前密码就删掉记录。</summary>
    Disable,
}

/// <summary>
/// 设置 / 修改 / 关闭隐私锁定密码。只负责收集与校验，写盘交给 <see cref="PrivacyLockStore"/>。
/// </summary>
public partial class PrivacyPasswordWindow : Window
{
    private readonly PrivacyPasswordMode _mode;

    public PrivacyPasswordWindow() : this(PrivacyPasswordMode.Create)
    {
    }

    public PrivacyPasswordWindow(PrivacyPasswordMode mode)
    {
        InitializeComponent();
        _mode = mode;
        ApplyMode();

        Opened += (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                var first = _mode == PrivacyPasswordMode.Create ? NewBox : CurrentBox;
                first.Focus();
            }, DispatcherPriority.Loaded);
        };
    }

    /// <summary>以模态窗打开，成功返回 true。</summary>
    public static Task<bool> ShowAsync(Window owner, PrivacyPasswordMode mode) =>
        new PrivacyPasswordWindow(mode).ShowDialog<bool>(owner);

    private void ApplyMode()
    {
        switch (_mode)
        {
            case PrivacyPasswordMode.Create:
                CurrentRow.IsVisible = false;
                Dialog.Title = "设置密码";
                Dialog.Subtitle = $"锁定后凭这个密码解锁（{PrivacyLockStore.MinLength}~{PrivacyLockStore.MaxLength} 位）";
                PrimaryButton.Content = "开启";
                break;
            case PrivacyPasswordMode.Change:
                CurrentRow.IsVisible = true;
                Dialog.Title = "修改密码";
                Dialog.Subtitle = "先验证当前密码";
                PrimaryButton.Content = "保存";
                break;
            case PrivacyPasswordMode.Disable:
                CurrentRow.IsVisible = true;
                NewRow.IsVisible = false;
                ConfirmRow.IsVisible = false;
                Dialog.Title = "关闭隐私锁定";
                Dialog.Subtitle = "关闭后锁定将不再生效";
                PrimaryButton.Content = "关闭";
                break;
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Submit();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(false);
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Submit();
    }

    private void Submit()
    {
        var current = CurrentBox.Text ?? "";

        if (_mode != PrivacyPasswordMode.Create && !PrivacyLockStore.Verify(current))
        {
            Fail("当前密码不正确");
            return;
        }

        if (_mode == PrivacyPasswordMode.Disable)
        {
            PrivacyLockStore.Clear();
            Close(true);
            return;
        }

        var next = NewBox.Text ?? "";
        if (!PrivacyLockStore.IsAcceptable(next))
        {
            Fail($"密码需为 {PrivacyLockStore.MinLength}~{PrivacyLockStore.MaxLength} 位");
            return;
        }
        if (!string.Equals(next, ConfirmBox.Text ?? "", StringComparison.Ordinal))
        {
            Fail("两次输入的密码不一致");
            return;
        }

        if (!PrivacyLockStore.SetPassword(next))
        {
            Fail("保存失败，请重试");
            return;
        }

        Close(true);
    }

    private void Fail(string message)
    {
        StatusText.Text = message;
        NewBox.SelectAll();
        ConfirmBox.SelectAll();
        (NewRow.IsVisible ? NewBox : CurrentBox).Focus();
    }
}
