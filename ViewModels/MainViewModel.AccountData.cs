// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 账号级功能的总刷新：登录、切号、退出后统一把快捷键、本地定时 / 联动、桌面组件与 3D Home
/// 切到当前账号（未登录就是空态），并让视图层丢掉上一个账号的户型窗口。
/// </summary>
public partial class MainViewModel
{
    /// <summary>构造末尾才把快捷键 / 定时装载好；在那之前的首次初始化不需要重复刷新。</summary>
    private bool _accountFeaturesReady;

    /// <summary>账号上下文版本号：每次切号 / 退出 / 登录都会 +1，主窗口据此重建 3D Home 工作区。</summary>
    public int AccountSessionVersion { get; private set; }

    internal void ReloadAccountScopedFeatures()
    {
        if (!_accountFeaturesReady) return;

        if (AccountScopedData.HasAccount)
        {
            // 未登录时另存的户型方案先并进当前账号，再清 guest 目录
            AccountScopedData.AdoptGuestFloorPlans();
            AccountScopedData.DeleteGuest();
        }

        // 3D Home 默认选中的方案名属于上一个账号：清掉，重新进入时按当前账号的文件回落
        AppSettingsStore.SetFloorPlanPlan("");
        FloorPlanBaseImageStore.ReloadForAccount();

        ReloadHotkeysForAccount();
        ReloadTimersForAccount();

        DesktopHost.ReloadForAccount();
        SyncDesktopWidgetsEnabledFromHost();

        // AI 管家：取消在途回答并换掉旧设备上下文，未登录时写入工具会被 _client 为空挡下
        AiChat.OnAccountChanged();

        AccountSessionVersion++;
        OnPropertyChanged(nameof(AccountSessionVersion));
    }
}