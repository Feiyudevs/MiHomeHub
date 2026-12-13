// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 断流之后的重连节奏：1 秒、2 秒、4 秒、8 秒、15 秒，之后一直按 15 秒，
/// 一共给 6 次机会。加一点抖动，避免一屏多路同时断流时在同一毫秒一起重连、一起失败。
///
/// 只负责「等多久、还值不值得试」，不碰任何播放状态：
/// 界面该显示什么、什么时候放弃，仍由各自的视图模型决定。
/// </summary>
internal static class CameraReconnect
{
    private static readonly int[] StepsMs = { 1_000, 2_000, 4_000, 8_000, 15_000 };

    /// <summary>连续重连的总次数：约 40 秒的窗口，够跨过摄像头重启和 Wi-Fi 抖动。</summary>
    public const int MaxAttempts = 6;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重连还要不要等、等多久。
    /// 返回 false 表示次数已经用完，调用方该把失败原因交给用户了。
    /// </summary>
    public static bool TryNext(int attempt, out int waitMs)
    {
        waitMs = 0;
        if (attempt < 0 || attempt >= MaxAttempts) return false;

        var baseMs = StepsMs[Math.Min(attempt, StepsMs.Length - 1)];
        waitMs = baseMs + Random.Shared.Next(0, baseMs / 4 + 1);
        return true;
    }

    /// <summary>重连期间界面上的一句话。</summary>
    public static string Notice(int attempt) => attempt <= 0
        ? "画面中断，正在重连…"
        : $"画面中断，正在重连（第 {attempt + 1} 次）…";

    /// <summary>可被取消的等待：用户在等待里点了停止就立刻返回 false。</summary>
    public static bool Wait(int waitMs, CancellationToken token) => !token.WaitHandle.WaitOne(waitMs);
}
