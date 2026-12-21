// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 扫地机能力表的补读：耗材 / 勿扰 / 固件能力位这三条都不随状态变化，
/// 首次（及每 10 分钟）读一遍就够，缓存交给调用方保管。
/// <para>
/// 每条命令单独兜底：固件不支持其中某一条时只缺那一项，其余照常读，
/// 也不把异常抛给状态回读——一条诊断性命令不该让整台设备看起来离线。
/// </para>
/// </summary>
internal static class RoborockCapabilityReader
{
    /// <summary>能力表缓存时长：耗材按小时变、勿扰按天变，十分钟一拍足够。</summary>
    public const int RefreshIntervalMs = 10 * 60 * 1000;

    /// <summary>把能读到的扩展项补进能力表，最后按结果重拼一行能力清单。</summary>
    public static async Task FillAsync(RoborockLocalClient client, VacuumCapability capability, CancellationToken ct)
    {
        try
        {
            capability.Consumables = RoborockStatus.ParseConsumables(await client.GetConsumableAsync(ct));
        }
        catch (Exception ex) when (IsOptionalFailure(ex))
        {
            // 老固件没有 get_consumable：这一项空着，界面上不出现耗材卡
        }

        try
        {
            RoborockStatus.ApplyDndTimer(capability, await client.GetDndTimerAsync(ct));
        }
        catch (Exception ex) when (IsOptionalFailure(ex))
        {
            // 没有勿扰能力的机型：不开这一行，不留一个点不动的开关
        }

        try
        {
            RoborockStatus.ApplyInitStatus(capability, await client.GetInitStatusAsync(ct));
        }
        catch (Exception ex) when (IsOptionalFailure(ex))
        {
            // 能力位只是排障用的摘要，读不到就不显示
        }
    }

    /// <summary>可选命令的失败口径：设备拒绝 / 超时 / 连接断开都只算这一项缺失；取消要照常抛出。</summary>
    private static bool IsOptionalFailure(Exception ex) =>
        ex is RoborockLocalException or TimeoutException or System.IO.IOException;
}
