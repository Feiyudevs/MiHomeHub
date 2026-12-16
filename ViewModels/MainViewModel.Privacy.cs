// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 隐私锁定在设置页的状态文案。密码本身不存在这里，读写都走 <see cref="PrivacyLockStore"/>。
/// </summary>
public partial class MainViewModel
{
    /// <summary>是否已设密码（= 隐私锁定开着）：设置页据此切换按钮，托盘菜单据此决定露不露入口。</summary>
    [ObservableProperty]
    private bool _privacyLockConfigured = PrivacyLockStore.IsConfigured;

    [ObservableProperty]
    private string _privacyLockHint = DescribePrivacyLock();

    /// <summary>设置 / 修改 / 关闭密码之后调一次，把设置页与托盘菜单的状态对齐。</summary>
    public void RefreshPrivacyLock()
    {
        PrivacyLockConfigured = PrivacyLockStore.IsConfigured;
        PrivacyLockHint = DescribePrivacyLock();
    }

    private static string DescribePrivacyLock() => PrivacyLockStore.IsConfigured
        ? "已开启 · 锁定后收起主界面、桌面组件与托盘菜单，打开主界面时输密码"
        : "设定密码后一键收起主界面、桌面组件与托盘菜单，再打开时输密码";
}
