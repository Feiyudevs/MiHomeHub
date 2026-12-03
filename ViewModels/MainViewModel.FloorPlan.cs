// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 户型工作区用的真机桥：设备清单、绑定状态回读、按 did 批量下发开关。
/// 户型页只认 did，不自己持有 MijiaClient，所有控制仍走主视图模型这一条路径。
/// </summary>
public partial class MainViewModel
{
    /// <summary>全部设备（含隐藏设备）：绑定选择窗要能选到侧栏里暂时藏起来的机器。</summary>
    public IReadOnlyList<MijiaDevice> AllDeviceList => _allDevices;

    public MijiaDevice? FindDeviceByDid(string? did)
    {
        if (string.IsNullOrWhiteSpace(did)) return null;
        return _allDevices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
    }

    /// <summary>真机当前开关态；设备不在列表里返回 null（户型页据此保留方案里的旧状态）。</summary>
    public bool? GetDevicePowerState(string did) => FindDeviceByDid(did)?.IsOn;

    /// <summary>
    /// 一个户型点位可能绑多台真机：逐台下发同一个目标态，任意一台失败都算这次操作失败，
    /// 界面据此把开关翻回去并提示，免得分不清是哪台没执行。
    /// </summary>
    public async Task<bool> SetDevicesPowerAsync(IReadOnlyList<string> dids, bool on)
    {
        if (_client == null || dids.Count == 0) return false;

        var ok = true;
        foreach (var did in dids.Distinct(StringComparer.Ordinal))
        {
            var device = FindDeviceByDid(did);
            if (device is null)
            {
                Log($"户型控制：设备 {did} 不在当前账号，已跳过");
                ok = false;
                continue;
            }

            if (!device.IsOnline)
            {
                Log($"{device.Name} 离线，户型指令未下发");
                ok = false;
                continue;
            }

            if (device.IsBusy) continue;
            device.IsBusy = true;
            device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
            try
            {
                if (device.Channels.Count == 1)
                {
                    var ch = device.Channels[0];
                    await _client.SetChannelAsync(ch, on);
                    ch.IsOn = on;
                    device.SyncOnFromChannels();
                }
                else if (device.IsCurtain)
                {
                    await _client.SetCurtainAsync(device.TargetDid, on);
                    device.IsOn = on;
                }
                else
                {
                    await _client.SetPowerAsync(device, on);
                    device.IsOn = on;
                }
                Log($"户型 · {device.Name} → {(on ? "开" : "关")}");
            }
            catch (Exception ex)
            {
                Log($"户型控制失败（{device.Name}）：{ex.Message}");
                ok = false;
            }
            finally
            {
                device.IsBusy = false;
            }
        }

        UpdateStats();
        return ok;
    }
}
