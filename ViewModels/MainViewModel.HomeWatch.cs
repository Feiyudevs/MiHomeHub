// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 主动巡检：跟着状态轮询节拍做一次轻量检查（只读本地设备表，不额外请求云端）。
/// 发现离线设备或低电量/耗材偏低时用托盘气泡提醒；每天最多首次提醒一次，
/// 之后只有问题清单变化且距上次提醒超过 6 小时才再打扰。详情引导用户到 AI 助手看简报。
/// </summary>
public partial class MainViewModel
{
    private string _homeWatchDay = "";
    private DateTime _homeWatchNotifiedAt = DateTime.MinValue;
    private string _homeWatchSignature = "";

    /// <summary>巡检间隔：正常轮询每拍都会调用，真正检查按 10 分钟节流，避免白算。</summary>
    private DateTime _homeWatchCheckedAt = DateTime.MinValue;
    private const int HomeWatchCheckMinutes = 10;

    private void HomeWatchTick()
    {
        // 功能开关：关掉「主动巡检提醒」后不做后台巡检、不弹托盘提醒（手动问体检仍然可用）
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.ProactiveWatch)) return;
        if (!IsLoggedIn || NotifyUser is null || _pollTick < 2 || _allDevices.Count == 0) return;

        var now = DateTime.Now;
        if (now - _homeWatchCheckedAt < TimeSpan.FromMinutes(HomeWatchCheckMinutes)) return;
        _homeWatchCheckedAt = now;

        var findings = HomeAudit.WatchDevices(_allDevices);
        if (findings.Count == 0) return;

        var today = now.ToString("yyyy-MM-dd");
        var signature = string.Join("|", findings.Select(f => f.Title));
        var firstToday = _homeWatchDay != today;
        var changed = _homeWatchSignature != signature;
        if (!firstToday && !(changed && now - _homeWatchNotifiedAt >= TimeSpan.FromHours(6))) return;

        var head = string.Join("；", findings.Take(2).Select(f => f.Title));
        var more = findings.Count > 2 ? $"等 {findings.Count} 项" : "";
        NotifyUser($"家庭巡检 · {now:HH:mm}", $"{head}{more}。打开 AI 助手说「生成今天的家庭简报」看详情");
        Log($"[巡检] {head}（共 {findings.Count} 项）");

        _homeWatchDay = today;
        _homeWatchSignature = signature;
        _homeWatchNotifiedAt = now;
    }
}
