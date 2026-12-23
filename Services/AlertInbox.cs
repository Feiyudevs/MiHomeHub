// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Services;

/// <summary>消息中心里的一条告警消息（来源于弹过的告警提示卡）。</summary>
public sealed partial class AlertMessage : ObservableObject
{
    public long Id { get; init; }
    public string Head { get; init; } = "";
    public string Body { get; init; } = "";
    public string TimeText { get; init; } = "";
    public DateTime Time { get; init; }
    public HotkeyToastGlyph Glyph { get; init; }

    /// <summary>开发模式专属告警（如 AI 主动巡检）：开发模式关闭时从消息中心一并清掉。</summary>
    public bool DeveloperOnly { get; init; }

    /// <summary>点击后要去的动作（打开设备详情 / 摄像头回看 / 离线清单），没有就不可跳转。</summary>
    public Action? Jump { get; init; }

    public bool HasJump => Jump is not null;

    [ObservableProperty] private bool _unread = true;
}

/// <summary>
/// 告警消息盒子：所有弹过的告警提示（摄像头、传感器、离线提醒）都会留一条在这里，
/// 直到用户点已读或关闭。标题栏铃铛、托盘悬停列表、托盘红点都看这一份数据。
/// </summary>
public static class AlertInbox
{
    /// <summary>最多留这么多条，老的先顶掉，避免常驻进程越攒越多。</summary>
    private const int MaxItems = 100;

    private static long _nextId;

    public static ObservableCollection<AlertMessage> Items { get; } = new();

    /// <summary>未读数 / 列表变化时通知界面刷新红点与托盘角标。</summary>
    public static event Action? Changed;

    /// <summary>用户点了某条消息的跳转：托盘悬停列表先收起再跳。</summary>
    public static event Action? Jumped;

    public static bool HasUnread
    {
        get
        {
            foreach (var item in Items)
                if (item.Unread) return true;
            return false;
        }
    }

    public static int UnreadCount
    {
        get
        {
            var n = 0;
            foreach (var item in Items)
                if (item.Unread) n++;
            return n;
        }
    }

    /// <summary>记一条告警消息（任意线程可调）。</summary>
    public static void Add(string head, string body, HotkeyToastGlyph glyph, Action? jump, bool developerOnly = false)
    {
        if (developerOnly && !DeveloperFeatures.Visible) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Add(head, body, glyph, jump, developerOnly));
            return;
        }

        var now = DateTime.Now;
        var item = new AlertMessage
        {
            Id = ++_nextId,
            Head = head,
            Body = body,
            Time = now,
            TimeText = now.ToString("HH:mm"),
            Glyph = glyph,
            Jump = jump,
            DeveloperOnly = developerOnly
        };
        Items.Insert(0, item);
        while (Items.Count > MaxItems) Items.RemoveAt(Items.Count - 1);
        Changed?.Invoke();
    }

    public static void MarkRead(AlertMessage item)
    {
        if (!item.Unread) return;
        item.Unread = false;
        Changed?.Invoke();
    }

    public static void MarkAllRead()
    {
        var any = false;
        foreach (var item in Items)
        {
            if (!item.Unread) continue;
            item.Unread = false;
            any = true;
        }
        if (any) Changed?.Invoke();
    }

    public static void Close(AlertMessage item)
    {
        if (!Items.Remove(item)) return;
        Changed?.Invoke();
    }

    public static void CloseAll()
    {
        if (Items.Count == 0) return;
        Items.Clear();
        Changed?.Invoke();
    }

    /// <summary>开发模式关闭：把只属于开发功能的告警消息（如 AI 巡检）从消息中心移除。</summary>
    public static void RemoveDeveloperOnly()
    {
        if (DeveloperFeatures.Visible || Items.Count == 0) return;
        var removed = false;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!Items[i].DeveloperOnly) continue;
            Items.RemoveAt(i);
            removed = true;
        }
        if (removed) Changed?.Invoke();
    }

    /// <summary>点消息本体：能跳转的先标已读再执行跳转动作。</summary>
    public static void JumpTo(AlertMessage item)
    {
        var jump = item.Jump;
        if (jump is null) return;
        MarkRead(item);
        Jumped?.Invoke();
        try
        {
            jump();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"告警消息跳转失败：{ex.GetType().Name}: {ex.Message}");
        }
    }
}