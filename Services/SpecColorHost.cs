// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 通用规格面板里的取色入口：颜色属性点一下打开现有 HSV 调色盘。
/// 抽屉可能挂在主窗口，也可能挂在桌面分区的控制弹窗里，所以按当前激活窗口当 owner，
/// 不写死主窗口，弹窗不会跑到别的窗口后面。
/// </summary>
public static class SpecColorHost
{
    public static async Task<string?> PickAsync(string initialHex)
    {
        var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var owner = lifetime?.Windows.FirstOrDefault(w => w.IsActive)
                    ?? lifetime?.Windows.FirstOrDefault(w => w.IsVisible)
                    ?? lifetime?.MainWindow;
        if (owner == null) return null;
        return await ColorPickerWindow.PickAsync(owner, initialHex);
    }
}
