// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 统一回看窗的宿主：一台摄像头一扇，云回看和 SD 卡共用。
/// 打开 SD 模式前先收掉同一台的实时窗，因为摄像机同一时刻只允许一条会话。
/// </summary>
public static class CameraReviewHost
{
    private static readonly Dictionary<string, CameraReviewWindow> Windows = new(StringComparer.Ordinal);

    public static bool IsOpenFor(string? did) => did is { Length: > 0 } && Windows.ContainsKey(did);

    public static int Count => Windows.Count;

    /// <paramref name="focusEvent">非空时打开云回看后自动定位到这条事件并播放。</paramref>
    public static void Open(MijiaDevice device, Action<string> log, CameraReviewMode mode,
        CameraCloudEvent? focusEvent = null)
    {
        if (string.IsNullOrEmpty(device.Did) || !device.IsCamera) return;

        if (mode == CameraReviewMode.Sd)
            CameraPlayerHost.CloseFor(device.Did);

        if (Windows.TryGetValue(device.Did, out var existing))
        {
            if (mode == CameraReviewMode.Sd)
                existing.SwitchTo(CameraReviewMode.Sd);
            else
                existing.SwitchTo(CameraReviewMode.Cloud);
            // 已开着回看窗：也要把这条事件跳过去
            if (focusEvent != null && existing.DataContext is CameraReviewVm reviewVm)
                reviewVm.FocusCloudEvent(focusEvent);
            existing.ShowCentered();
            return;
        }

        var did = device.Did;
        var vm = new CameraReviewVm(device, log, mode, focusEvent);
        var window = new CameraReviewWindow { DataContext = vm };
        Windows[did] = window;

        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(did, out var current) && ReferenceEquals(current, window))
                Windows.Remove(did);
            vm.Dispose();
        };

        window.ShowCentered((Windows.Count - 1) * 28);
        log($"{device.Name} 回看窗口已打开（{(mode == CameraReviewMode.Cloud ? "云回看" : "SD 卡")}）");
    }

    public static void CloseFor(string? did)
    {
        if (did is not { Length: > 0 }) return;
        if (Windows.TryGetValue(did, out var window)) window.Close();
    }

    public static void StopAllForShutdown()
    {
        foreach (var window in new List<CameraReviewWindow>(Windows.Values)) window.Close();
        Windows.Clear();
    }
}
