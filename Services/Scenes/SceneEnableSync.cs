// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;

namespace MiHomeHub.Services.Scenes;

/// <summary>
/// 场景 / 自动化启停态与云端对齐的节奏与合并规则。
///
/// 抽出来的部分：多久同步一次、什么情况下跳过、云端 map 怎么合并回本地（正在切换的那几条要跳过，
/// 否则会把乐观态打回去）。取 map 与写界面仍留在 MainViewModel——前者是网络调用，后者是 UI 线程。
/// 这几条规则错了不会报错，只会出现「刚点开还亮着、半秒后又弹回去」之类的怪象。
/// </summary>
public sealed class SceneEnableSync
{
    private readonly TimeSpan _minInterval;
    private DateTime _lastUtc = DateTime.MinValue;

    public SceneEnableSync(TimeSpan minInterval)
    {
        _minInterval = minInterval;
    }

    /// <summary>一次同步是否还在进行中（防止并发两拍叠在一起）。</summary>
    public bool InFlight { get; private set; }

    /// <summary>上次成功同步的时间（UTC），失败不推进。</summary>
    public DateTime LastSyncUtc => _lastUtc;

    /// <summary>
    /// 这一拍要不要去拉启停态：未登录、两条列表都空、上一拍未完成都跳过；
    /// force=true（切到智能页 / 从托盘恢复）不受最小间隔限制。
    /// </summary>
    public bool ShouldRun(bool loggedIn, int sceneCount, int automationCount, bool force, DateTime nowUtc)
    {
        if (!loggedIn) return false;
        if (sceneCount + automationCount == 0) return false;
        if (InFlight) return false;
        return force || nowUtc - _lastUtc >= _minInterval;
    }

    public void Begin() => InFlight = true;

    /// <summary>同步成功：推进时间戳并释放进行中标记。</summary>
    public void Complete(DateTime nowUtc)
    {
        _lastUtc = nowUtc;
        InFlight = false;
    }

    /// <summary>同步失败 / 提前返回：释放标记，但不推进时间戳，下一拍还会再试。</summary>
    public void Abort() => InFlight = false;

    /// <summary>
    /// 把云端的 sceneId→enable 合并回本地场景对象；正在切换中的跳过（本地乐观态优先）。
    /// 返回实际改动的条数。
    /// </summary>
    public static int ApplyEnableMap(
        IReadOnlyList<MijiaScene> scenes,
        IReadOnlyDictionary<string, bool> map,
        IReadOnlySet<string>? toggling = null)
    {
        var changed = 0;
        foreach (var scene in scenes)
        {
            if (toggling != null && toggling.Contains(scene.SceneId)) continue;
            if (!map.TryGetValue(scene.SceneId, out var enable) || scene.Enable == enable) continue;
            scene.Enable = enable;
            changed++;
        }
        return changed;
    }
}
