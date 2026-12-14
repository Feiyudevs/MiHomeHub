// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;
using MiHomeHub.Services;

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

    /// <summary>真机某一路窗帘电机的开合度；设备或电机不存在时返回 null。</summary>
    public int? GetCurtainPosition(string did, int siid)
    {
        var device = FindDeviceByDid(did);
        if (device is null) return null;
        return device.GetCurtainPosition(siid > 0 ? siid : device.PrimaryCurtainSiid);
    }

    /// <summary>
    /// 户型窗帘按电机下发：一个帘层可以绑一台或多台电机，逐台发同一个动作。
    /// 打开 / 关闭先乐观回填开合度，轮询回来再按真机校准；暂停不动本地位置。
    /// </summary>
    public async Task<bool> SetCurtainMotorsAsync(
        IReadOnlyList<CurtainMotorRef> motors,
        CurtainMotorAction action)
    {
        if (_client == null || motors.Count == 0) return false;

        var ok = true;
        foreach (var motor in motors.DistinctBy(m => m.Key))
        {
            var device = FindDeviceByDid(motor.Did);
            if (device is null)
            {
                Log($"户型窗帘：设备 {motor.Did} 不在当前账号，已跳过");
                ok = false;
                continue;
            }

            if (!device.IsOnline)
            {
                Log($"{device.Name} 离线，窗帘指令未下发");
                ok = false;
                continue;
            }

            if (device.IsBusy && action != CurtainMotorAction.Pause) continue;
            var ownBusy = false;
            if (!device.IsBusy)
            {
                device.IsBusy = true;
                ownBusy = true;
            }
            device.PendingUntilMs = Environment.TickCount64 + CurtainSettleMs;
            try
            {
                var siid = motor.Siid > 0 ? motor.Siid : device.PrimaryCurtainSiid;
                // 多电机按通道自己的 siid/piid 下发，单机走整机 schema，避免左右帘串控
                if (device.FindCurtainChannel(siid) is { HasMotor: true } channel)
                    await _client.SetCurtainMotorAsync(device.TargetDid, (int)action, channel);
                else
                    await _client.SetCurtainMotorAsync(device.TargetDid, (int)action, device.CurtainSchema);
                if (action == CurtainMotorAction.Open) device.SetCurtainPosition(siid, 100);
                else if (action == CurtainMotorAction.Close) device.SetCurtainPosition(siid, 0);
                Log($"户型 · {device.Name} 窗帘 siid={siid} → {action}");
            }
            catch (Exception ex)
            {
                Log($"户型窗帘控制失败（{device.Name}）：{ex.Message}");
                ok = false;
            }
            finally
            {
                if (ownBusy) device.IsBusy = false;
            }
        }

        UpdateStats();
        return ok;
    }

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
            device.PendingUntilMs = Environment.TickCount64 +
                (device.IsCurtain ? CurtainSettleMs : SuppressMs);
            try
            {
                if (device.Channels.Count == 1)
                {
                    var ch = device.Channels[0];
                    await _client.SetChannelAsync(ch, on);
                    ch.IsOn = on;
                    device.SyncOnFromChannels();
                }
                else if (device.IsCurtainLike)
                {
                    var siid = device.PrimaryCurtainSiid;
                    if (device.FindCurtainChannel(siid) is { HasMotor: true } channel)
                        await _client.SetCurtainMotorAsync(device.TargetDid,
                            on ? MijiaClient.CurtainOpen : MijiaClient.CurtainClose, channel);
                    else
                        await _client.SetCurtainAsync(device.TargetDid, on, device.CurtainSchema);
                    device.SetCurtainPosition(siid, on ? 100 : 0);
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
