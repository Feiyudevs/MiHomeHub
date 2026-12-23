// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 新功能小红点：入口角上的红点跟着 <see cref="FeatureDotStore"/> 亮灭，
/// 点开对应功能后熄灭并在下次启动保持熄灭；关闭开发模式时随入口一起隐藏。
/// </summary>
public partial class MainViewModel
{
    /// <summary>侧栏「第三方」（含第三方设备与水电燃气）的小红点。</summary>
    [ObservableProperty] private bool _showThirdPartyNewDot;

    /// <summary>标题栏「AI 小爱管家」胶囊的小红点。</summary>
    [ObservableProperty] private bool _showAiButlerNewDot;

    /// <summary>标题栏「3D Home」胶囊的小红点。</summary>
    [ObservableProperty] private bool _showHome3DNewDot;

    private void InitFeatureDots()
    {
        RefreshFeatureDots();
        FeatureDotStore.Changed += OnFeatureDotChanged;
    }

    private void OnFeatureDotChanged(string _) => Dispatcher.UIThread.Post(RefreshFeatureDots);

    private void RefreshFeatureDots()
    {
        var visible = DeveloperFeatures.Visible;
        ShowThirdPartyNewDot = visible && FeatureDotStore.IsVisible(FeatureDotStore.Keys.ThirdParty);
        ShowAiButlerNewDot = visible && FeatureDotStore.IsVisible(FeatureDotStore.Keys.AiButler);
        ShowHome3DNewDot = visible && FeatureDotStore.IsVisible(FeatureDotStore.Keys.Home3D);
    }

    /// <summary>进入「第三方」页：小红点记已读并熄灭。</summary>
    internal void DismissThirdPartyNewDot() => MarkFeatureSeen(FeatureDotStore.Keys.ThirdParty);

    /// <summary>打开「AI 小爱管家」：小红点记已读并熄灭。</summary>
    internal void DismissAiButlerNewDot() => MarkFeatureSeen(FeatureDotStore.Keys.AiButler);

    /// <summary>打开「3D Home」：小红点记已读并熄灭。</summary>
    internal void DismissHome3DNewDot() => MarkFeatureSeen(FeatureDotStore.Keys.Home3D);

    private void MarkFeatureSeen(string key)
    {
        if (FeatureDotStore.MarkSeen(key)) RefreshFeatureDots();
    }
}