// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 云回看独立窗的宿主：一台摄像头一扇，按 did 去重。
/// 窗口关掉就回收它自己的播放器和已下载片段，不影响实时画面那扇窗。
/// </summary>
public static class CameraCloudHost
{
    private static readonly Dictionary<string, CameraCloudWindow> Windows = new(StringComparer.Ordinal);

    public static bool IsOpenFor(string? did) => did is { Length: > 0 } && Windows.ContainsKey(did);

    public static int Count => Windows.Count;

    public static void Open(MijiaDevice device, Action<string> log)
    {
        if (string.IsNullOrEmpty(device.Did)) return;

        if (Windows.TryGetValue(device.Did, out var existing))
        {
            existing.ShowCentered();
            return;
        }

        var did = device.Did;
        var vm = new CameraCloudVm(device, log);
        var window = new CameraCloudWindow { DataContext = vm };
        Windows[did] = window;

        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(did, out var current) && ReferenceEquals(current, window))
                Windows.Remove(did);
            vm.Dispose();
        };

        window.ShowCentered((Windows.Count - 1) * 28);
        log($"{device.Name} 云回看窗口已打开");
    }

    public static void CloseFor(string? did)
    {
        if (did is not { Length: > 0 }) return;
        if (Windows.TryGetValue(did, out var window)) window.Close();
    }

    public static void StopAllForShutdown()
    {
        foreach (var window in new List<CameraCloudWindow>(Windows.Values)) window.Close();
        Windows.Clear();
    }
}
