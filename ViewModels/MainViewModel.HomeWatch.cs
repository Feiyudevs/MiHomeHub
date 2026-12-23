// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 主动巡检：跟着状态轮询节拍做一次轻量检查（只读本地设备表，不额外请求云端）。
/// 发现离线设备或低电量/耗材偏低时走右下角提示 toast，同时收进消息中心；每天最多首次提醒一次，
/// 之后只有问题清单变化且距上次提醒超过 6 小时才再打扰。点提示直接让 AI 助手生成今天的简报。
/// </summary>
public partial class MainViewModel
{
    // 提醒记录落盘，重启后沿用：当天弹过就不再因为重启重复弹
    private HomeWatchStore.State _homeWatch = HomeWatchStore.Load();

    /// <summary>巡检间隔：正常轮询每拍都会调用，真正检查按 10 分钟节流，避免白算。</summary>
    private DateTime _homeWatchCheckedAt = DateTime.MinValue;
    private const int HomeWatchCheckMinutes = 10;

    private void HomeWatchTick()
    {
        // 开发者模式关闭时，主动巡检与 AI 简报入口一起隐藏，也不再后台弹提醒
        if (!DeveloperEntriesVisible) return;
        // 功能开关：关掉「主动巡检提醒」后不做后台巡检、不弹提醒（手动问体检仍然可用）
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.ProactiveWatch)) return;
        if (!IsLoggedIn || _pollTick < 2 || _allDevices.Count == 0) return;

        var now = DateTime.Now;
        if (now - _homeWatchCheckedAt < TimeSpan.FromMinutes(HomeWatchCheckMinutes)) return;
        _homeWatchCheckedAt = now;

        var findings = HomeAudit.WatchDevices(_allDevices.Where(d => !IsDeletedDevice(d)).ToList());
        if (findings.Count == 0) return;

        var today = now.ToString("yyyy-MM-dd");
        var signature = string.Join("|", findings.Select(f => f.Title));
        var firstToday = _homeWatch.Day != today;
        var changed = _homeWatch.Signature != signature;
        if (!firstToday && !(changed && now - _homeWatch.NotifiedAt >= TimeSpan.FromHours(6))) return;

        var head = string.Join("；", findings.Take(2).Select(f => f.Title));
        var more = findings.Count > 2 ? $"等 {findings.Count} 项" : "";
        HotkeyToast.Show(
            $"家庭巡检 · {now:HH:mm}",
            $"{head}{more}。点一下让 AI 生成今天的家庭简报",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Device,
            OpenHomeWatchBrief,
            developerOnly: true);
        Log($"[巡检] {head}（共 {findings.Count} 项）");

        _homeWatch = new HomeWatchStore.State { Day = today, Signature = signature, NotifiedAt = now };
        HomeWatchStore.Save(_homeWatch);
    }

    /// <summary>点巡检提示（或消息中心里的那条）：打开 AI 助手，直接生成今天的家庭简报。</summary>
    private void OpenHomeWatchBrief()
    {
        if (!DeveloperEntriesVisible) return;
        OpenAiChat();
        _ = AiChat.AskTextAsync("生成今天的家庭简报");
    }
}
