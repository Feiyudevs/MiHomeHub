// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 第三方设备侧边详情里的「AI 优化」：只重排当前这台设备的控制面板，不开对话、
/// 不影响其他设备；和打开小爱管家查型号规格的「问 AI」是两条独立入口。
/// </summary>
public partial class MainViewModel
{
    private const string DrawerAiOptimizeHint = "按真实协议字段重排这台设备的控制面板";

    [ObservableProperty] private bool _drawerAiOptimizeBusy;

    [ObservableProperty] private string _drawerAiOptimizeStatus = "";

    /// <summary>详情页高级设置卡片的标题：挂上 AI 优化面板后改成「AI 优化面板」。</summary>
    [ObservableProperty] private string _advancedPanelTitle = "高级设置";

    /// <summary>当前详情显示的是 AI 优化面板（标题合并「重新优化」按钮与状态行）。</summary>
    [ObservableProperty] private bool _drawerAiPanelActive;

    /// <summary>还没优化过、但这台第三方设备有可优化字段：详情底部显示 AI 优化入口。</summary>
    [ObservableProperty] private bool _showDrawerAiPrompt;

    public string DrawerAiOptimizeSummary =>
        string.IsNullOrWhiteSpace(DrawerAiOptimizeStatus) ? DrawerAiOptimizeHint : DrawerAiOptimizeStatus;

    public bool HasDrawerAiOptimizeStatus => !string.IsNullOrWhiteSpace(DrawerAiOptimizeStatus);

    public string DrawerAiOptimizeButtonText =>
        DrawerAiOptimizeBusy ? "优化中…" : DrawerAiPanelActive ? "重新优化" : "开始优化";

    public bool CanOptimizeDrawerThirdParty => !DrawerAiOptimizeBusy;

    partial void OnDrawerAiOptimizeBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimizeDrawerThirdParty));
        OnPropertyChanged(nameof(DrawerAiOptimizeButtonText));
    }

    partial void OnDrawerAiPanelActiveChanged(bool value) =>
        OnPropertyChanged(nameof(DrawerAiOptimizeButtonText));

    partial void OnDrawerAiOptimizeStatusChanged(string value)
    {
        OnPropertyChanged(nameof(DrawerAiOptimizeSummary));
        OnPropertyChanged(nameof(HasDrawerAiOptimizeStatus));
    }

    [RelayCommand]
    private async Task OptimizeDrawerThirdPartyAsync()
    {
        if (DrawerAiOptimizeBusy || DrawerDevice is not { IsThirdParty: true } device) return;

        if (!AiConfigStore.IsConfigured)
        {
            DrawerAiOptimizeStatus = "先在 AI 小爱管家设置里配置对话模型";
            return;
        }

        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.ThirdPartyAiPanel))
            AiConfigStore.SetFeature(AiFeatures.ThirdPartyAiPanel, true);

        DrawerAiOptimizeBusy = true;
        DrawerAiOptimizeStatus = "正在按协议字段让 AI 重排控制面板…";
        Log($"【AI】第三方设备优化：{device.Name}");
        try
        {
            var result = await ThirdPartyHub.Instance.OptimizeDeviceAsync(device.Did);
            if (result.Ok && ReferenceEquals(DrawerDevice, device))
            {
                // 重建投影时会把新的合成规格挂回同一台 DrawerDevice，抽屉控件原地刷新
                await RefreshThirdPartyAfterDecisionAsync(true);
                if (ReferenceEquals(DrawerDevice, device))
                {
                    BuildSpecPanel(device);
                    await LoadSpecPanelValuesAsync(device);
                }
            }
            if (ReferenceEquals(DrawerDevice, device))
                DrawerAiOptimizeStatus = result.Message;
            Log($"【AI】第三方设备优化 {device.Name}：{result.Message}");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(DrawerDevice, device))
                DrawerAiOptimizeStatus = $"AI 优化失败：{ex.Message}";
            Log($"【AI】第三方设备优化失败 {device.Name}：{ex.Message}");
        }
        finally
        {
            DrawerAiOptimizeBusy = false;
        }
    }
}