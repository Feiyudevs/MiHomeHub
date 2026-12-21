// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.DeviceState;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 家电工作完成提醒：电饭煲 / 压力锅 / 电热水壶 / 养生壶 / 蒸烤箱 / 微波炉 / 空气炸锅 /
/// 洗衣机 / 干衣机 / 洗碗机 / 电磁炉，以及第三方品牌接入的美的洗衣机 / 干衣机 / 蒸烤箱。
/// 轮询读到设备从「工作中」转为「已完成」或回到「待机」时弹桌面提示，点一下打开设备详情；
/// 暂停、关机、故障、预约等待和首次读到状态都不提醒，保温 / 降温这类收尾阶段不重复弹。
/// </summary>
public partial class MainViewModel
{
    private readonly ApplianceCompletionTracker _applianceCompletion = new();

    /// <summary>每拍回填家电工作状态并做「工作 → 完成」的边沿判定。</summary>
    private void ApplyApplianceWork(MijiaDevice d, Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (d.ApplianceWorkSchema is { Valid: true })
            d.ApplyApplianceWorkStates(map);

        // 第三方家电（美的洗衣机 / 干衣机 / 蒸烤箱）没有规格，状态由 ThirdPartyHub 贴回 ApplianceStatusText / ApplianceRunning
        if (!d.IsAppliance && d.ApplianceWorkSchema is not { Valid: true }) return;

        if (!_applianceCompletion.Observe(d.Did, d.AppliancePhase)) return;
        RaiseApplianceDone(d);
    }

    private void RaiseApplianceDone(MijiaDevice device)
    {
        // 轮询回填时设备表可能已换代，按 did 取当前实例
        var d = _allDevices.FirstOrDefault(x => x.Did == device.Did) ?? device;
        var status = d.ApplianceStatusText;
        Log($"{d.Name} 工作完成" + (string.IsNullOrWhiteSpace(status) ? "" : $"（{status}）"));
        var body = string.IsNullOrWhiteSpace(status)
            ? "已完成 · 点这里查看详情"
            : $"{status} · 点这里查看详情";
        HotkeyToast.Show($"{d.Name} · 已完成", body, HotkeyToastKind.Done,
            HotkeyToastGlyph.Device, () => OpenDrawer(d));
    }
}