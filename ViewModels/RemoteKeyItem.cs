// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;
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

    /// <summary>云端（米家 App 建的）自动化里，这一键任何手势都没绑：这时才可能只是绑在网关极客版里。</summary>
    [ObservableProperty] private bool _isCloudUnbound;

    /// <summary>键面第二行：当前手势 + 条数，没绑就直说。</summary>
    [ObservableProperty] private string _subText = "未绑定";

    [ObservableProperty] private string _tooltip = "";

    [ObservableProperty] private bool _isBusy;

    /// <summary>按下去之后的临时结果（执行中 / 已执行 2 项 / 条件不满足…），过一会儿自动退回 <see cref="SubText"/>。</summary>
    [ObservableProperty] private string? _flashText;

    /// <summary>键面第二行真正显示的内容：有结果先说结果，说完回到绑定条数。</summary>
    public string StatusText => string.IsNullOrEmpty(FlashText) ? SubText : FlashText;

    partial void OnFlashTextChanged(string? value) => OnPropertyChanged(nameof(StatusText));

    partial void OnSubTextChanged(string value) => OnPropertyChanged(nameof(StatusText));

    private int _flashSeq;

    /// <summary>
    /// 在键面上说一句结果。<paramref name="holdMs"/> 为 0 表示一直留着，等下一次再说。
    /// </summary>
    public void Flash(string text, int holdMs = 3600)
    {
        var seq = ++_flashSeq;
        FlashText = text;
        if (holdMs > 0) _ = ClearLaterAsync(seq, holdMs);
    }

    private async Task ClearLaterAsync(int seq, int holdMs)
    {
        await Task.Delay(holdMs);
        if (seq != _flashSeq) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (seq == _flashSeq) FlashText = null;
        });
    }

    /// <summary>换手势 / 场景刷新后重算这一键的说明。</summary>
    /// <param name="mayBeGatewayLocal">
    /// 家里有中枢网关：这一键云端查不到自动化时，可能只是绑在网关「自动化极客版」里（只在网关本地跑），
    /// 这时不能说死「未绑定」。
    /// </param>
    public void SetBinding(
        string gestureLabel, int count, IReadOnlyList<string> otherGestures, bool mayBeGatewayLocal = false)
    {
        BoundCount = count;
        IsCloudUnbound = count == 0 && otherGestures.Count == 0;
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
        else if (mayBeGatewayLocal)
        {
            // 极客版的自动化存在网关本地，云端列表里根本没有：只能说云端没有，不能替用户下结论
            SubText = "云端未绑";
            Tooltip = $"{Name}：米家云端的自动化里没有这一键；" +
                      "如果是在网关「自动化极客版」里绑的，这里读不到，也没法替你按";
        }
        else
        {
            SubText = "未绑定";
            Tooltip = $"{Name}：米家里还没在这一键上绑自动化";
        }
    }
}
