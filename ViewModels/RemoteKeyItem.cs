// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 抽屉「旋钮按键 / 遥控按键」里的一颗虚拟键。
/// 它不代表任何可写属性，只说明这一键在当前手势下绑了几条自动化。
/// </summary>
public sealed partial class RemoteKeyItem : ObservableObject
{
    /// <summary>在设备按键表里的位置（0 起），下发时按它回查规格。</summary>
    public required int Index { get; init; }

    /// <summary>规格里这一键的名字：按键一 / 按键二 …</summary>
    public required string Name { get; init; }

    /// <summary>这一键在当前手势下绑了几条自动化。</summary>
    [ObservableProperty] private int _boundCount;

    /// <summary>键面第二行：当前手势 + 条数，没绑就直说。</summary>
    [ObservableProperty] private string _subText = "未绑定";

    [ObservableProperty] private string _tooltip = "";

    [ObservableProperty] private bool _isBusy;

    /// <summary>换手势 / 场景刷新后重算这一键的说明。</summary>
    public void SetBinding(string gestureLabel, int count, IReadOnlyList<string> otherGestures)
    {
        BoundCount = count;
        if (count > 0)
        {
            SubText = $"{gestureLabel} · {count} 条";
            Tooltip = $"{Name}：按一次「{gestureLabel}」，执行 {count} 条自动化";
        }
        else if (otherGestures.Count > 0)
        {
            // 这一键不是没绑，只是绑在别的手势上：直接说出来，省得以为点了没反应
            SubText = $"只有{string.Join("/", otherGestures)}";
            Tooltip = $"{Name}：这一键绑的是{string.Join("、", otherGestures)}，切换上方手势再按";
        }
        else
        {
            SubText = "未绑定";
            Tooltip = $"{Name}：米家里还没在这一键上绑自动化";
        }
    }
}
