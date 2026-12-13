// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.ViewModels;

/// <summary>托盘菜单左侧「常用设备」卡的对接层。</summary>
public partial class MainViewModel
{
    private TrayQuickVm? _quick;

    /// <summary>
    /// 托盘「常用设备」清单：托盘菜单窗口绑定它。首次访问才建（要挂设备列表监听，
    /// 静默启动时主界面内容树还没搭起来，没必要一开机就订阅）。
    /// </summary>
    public TrayQuickVm Quick => _quick ??= new TrayQuickVm(this);
}
