// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 复式洗衣机（美的 0xD9）参数即时下发：面板上选了程序 / 水温 / 脱水 / 水位，
/// 停手 250ms 就把最新一组参数发给当前选中的桶，手机 App 立刻能看到，不用等「开始」。
/// </summary>
public partial class MainViewModel
{
    private CancellationTokenSource? _duplexParamCommitCts;

    private void ScheduleDuplexParamCommit(MijiaDevice device)
    {
        if (!device.IsDuplexWasher || !device.IsOnline || !device.IsOn) return;
        if (device.ApplianceRunning || device.AppliancePaused || device.IsBusy) return;
        if (device.IsApplyingDuplexView) return;
        _duplexParamCommitCts?.Cancel();
        _duplexParamCommitCts?.Dispose();
        _duplexParamCommitCts = new CancellationTokenSource();
        _ = CommitDuplexParamsAfterDelayAsync(device, _duplexParamCommitCts.Token);
    }

    private async Task CommitDuplexParamsAfterDelayAsync(MijiaDevice device, CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (ct.IsCancellationRequested || !ReferenceEquals(_detailDevice, device)) return;
        if (!device.IsDuplexWasher || !device.IsOnline || !device.IsOn) return;
        if (device.ApplianceRunning || device.AppliancePaused || device.IsBusy) return;

        device.IsBusy = true;
        try
        {
            await ThirdPartyHub.Instance.SetApplianceParamsAsync(
                device.TargetDid,
                device.WasherProgramInput,
                device.WasherParam1Input,
                device.IsWasherParam2Visible ? device.WasherParam2Input : null,
                device.IsWasherWaterLevelVisible ? device.WasherWaterLevelInput : null,
                ct);
            device.MarkWasherParamsSent();
        }
        catch (OperationCanceledException)
        {
            /* 又改了下一项，这一拍作废 */
        }
        catch (Exception ex)
        {
            Log($"控制 {device.Name} 失败：{ex.Message}");
        }
        finally
        {
            device.IsBusy = false;
        }
    }
}