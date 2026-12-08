// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;

namespace MiHomeHub.Services;

/// <summary>
/// 一块显示器：边界、工作区、是否主屏、有效缩放（坐标单位随平台：Windows 物理像素，macOS 逻辑点）。
/// 两个平台的实现都产出这一种描述，所以它留在共享层，不随 Windows 实现搬进 Services/Windows。
/// </summary>
internal readonly struct MonitorInfo
{
    public MonitorInfo(string deviceName, PixelRect bounds, PixelRect workArea, bool isPrimary, double scaling)
    {
        DeviceName = deviceName;
        Bounds = bounds;
        WorkArea = workArea;
        IsPrimary = isPrimary;
        Scaling = scaling;
    }

    public string DeviceName { get; }
    public PixelRect Bounds { get; }
    public PixelRect WorkArea { get; }
    public bool IsPrimary { get; }
    public double Scaling { get; }

    /// <summary>身份签名：设备名认「哪块屏」，边界用来区分同型号的两块屏。</summary>
    public string Signature => $"{DeviceName}|{Bounds.X},{Bounds.Y},{Bounds.Width},{Bounds.Height}";
}
