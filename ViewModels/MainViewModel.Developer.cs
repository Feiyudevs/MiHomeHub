// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 开发模式切换后的统一收口：第三方设备、水电燃气 / 电网卡、快捷键系统入口、
/// 数据看板与桌面数据卡一起跟随显隐，避免某个新功能在关闭开发模式后还留着入口。
/// 以后新增开发功能，除了在目录里标 DeveloperOnly，也要在这里补上对应的清理 / 恢复。
/// </summary>
public partial class MainViewModel
{
    private void ApplyDeveloperFeaturesVisibility(bool visible)
    {
        ApplyDeveloperVisibilityToThirdParty(visible);
        OnUtilitiesDeveloperVisibilityChanged(visible);
        RefreshFeatureDots();
        RefreshDeveloperTrendCards();
        DesktopHost.RefreshDeveloperFeatures();

        if (!visible)
        {
            CloseUserDataImport();
            AlertInbox.RemoveDeveloperOnly();
            ResetHotkeyEditor();
            CloseHotkeyEditorRequested?.Invoke();
        }
        else
        {
            EnsureBuiltinHotkeyCards();
        }
        RebuildHotkeyItems();
        PersistHotkeys();
    }
}