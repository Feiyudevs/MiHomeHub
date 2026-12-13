// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// SD 卡回看窗的宿主：一台摄像头一扇；打开前先关掉同一台的实时窗，
/// 因为摄像机同一时刻只允许一条 P2P 会话（回看会把直播踢掉）。
/// </summary>
public static class CameraSdHost
{
    private static readonly Dictionary<string, CameraSdWindow> Windows = new(StringComparer.Ordinal);

    public static bool IsOpenFor(string? did) => did is { Length: > 0 } && Windows.ContainsKey(did);

    public static void Open(MijiaDevice device, Action<string> log)
    {
        if (string.IsNullOrEmpty(device.Did) || !device.IsCamera) return;

        if (Windows.TryGetValue(device.Did, out var existing))
        {
            existing.ShowCentered();
            return;
        }

        // 回看和直播不能并行；实时窗开着就先收掉，避免两边抢同一条会话。
        CameraPlayerHost.CloseFor(device.Did);

        var did = device.Did;
        var vm = new CameraSdVm(device, log);
        var window = new CameraSdWindow { DataContext = vm };
        Windows[did] = window;

        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(did, out var current) && ReferenceEquals(current, window))
                Windows.Remove(did);
            vm.Dispose();
        };

        window.ShowCentered((Windows.Count - 1) * 28);
        log($"{device.Name} SD 卡回看窗口已打开");
    }

    public static void StopAllForShutdown()
    {
        foreach (var window in new List<CameraSdWindow>(Windows.Values)) window.Close();
        Windows.Clear();
    }
}
