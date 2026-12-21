// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 消息中心：标题栏铃铛浮层与托盘悬停列表共用 <see cref="AlertInbox"/> 的同一份告警消息。
/// 红点看「有没有未读」，未读数清零（全部已读 / 单条已读 / 关闭）红点就灭。
/// </summary>
public partial class MainViewModel
{
    public ObservableCollection<AlertMessage> AlertMessages => AlertInbox.Items;

    /// <summary>有未读告警消息：标题栏铃铛与托盘图标亮红点。</summary>
    [ObservableProperty] private bool _hasUnreadAlerts;

    /// <summary>消息列表为空：两个入口都显示「暂无消息」。</summary>
    [ObservableProperty] private bool _isAlertInboxEmpty = true;

    /// <summary>标题栏铃铛浮层是否展开。</summary>
    [ObservableProperty] private bool _isAlertCenterOpen;

    public void InitAlertInbox()
    {
        AlertInbox.Changed += SyncAlertInbox;
        SyncAlertInbox();
    }

    private void SyncAlertInbox()
    {
        HasUnreadAlerts = AlertInbox.HasUnread;
        IsAlertInboxEmpty = AlertInbox.Items.Count == 0;
    }

    [RelayCommand]
    private void ToggleAlertCenter()
    {
        IsAlertCenterOpen = !IsAlertCenterOpen;
        if (!IsAlertCenterOpen) return;
        IsHomeOpen = false;
        IsVoiceOpen = false;
        IsMusicOpen = false;
    }

    [RelayCommand]
    private void CloseAlertCenter() => IsAlertCenterOpen = false;

    [RelayCommand]
    private void MarkAllAlertsRead() => AlertInbox.MarkAllRead();

    [RelayCommand]
    private void MarkAlertRead(AlertMessage? item)
    {
        if (item is not null) AlertInbox.MarkRead(item);
    }

    [RelayCommand]
    private void CloseAlert(AlertMessage? item)
    {
        if (item is not null) AlertInbox.Close(item);
    }

    [RelayCommand]
    private void CloseAllAlerts() => AlertInbox.CloseAll();

    [RelayCommand]
    private void JumpAlert(AlertMessage? item)
    {
        if (item is null) return;
        IsAlertCenterOpen = false;
        AlertInbox.JumpTo(item);
    }
}