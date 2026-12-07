// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 桌面空调组件：绑定 <see cref="MainViewModel.DesktopAc"/> 这台空调，
/// 电源 / 模式 / 温度 / 风速命令直接按指定设备下发，不依赖详情抽屉当前选中的是哪台。
/// 与抽屉空调命令共用同一套 client 方法与抑制窗口，规格缺失或离线时静默提示。
/// </summary>
public partial class MainViewModel
{
    /// <summary>桌面空调切换：电源开关。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DesktopAcTogglePower()
    {
        var d = DesktopAc;
        if (_client == null || d is not { IsOnline: true })
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (!d.HasPower && !d.HasActionPower)
        {
            Log($"{d.Name} 规格里没有整机开关");
            return;
        }

        var on = !d.IsOn;
        d.IsOn = on;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            if (d.HasActionPower)
            {
                var (siid, aiid) = on
                    ? (d.PowerOnSiid, d.PowerOnAiid)
                    : (d.PowerOffSiid, d.PowerOffAiid);
                await _client.RunActionAsync(d.TargetDid, siid, aiid);
            }
            else
            {
                await _client.SetPowerAsync(d, on);
            }
            Log($"{d.Name} {(on ? "已开启" : "已关闭")}");
            // 开机后云端模式/温度/风速可能尚未回填，补一拍状态对齐
            MainRequestRefresh();
        }
        catch (Exception ex)
        {
            Log($"开关空调失败：{ex.Message}");
            d.IsOn = !on;
        }
    }

    /// <summary>桌面空调：运行模式（制冷/除湿/送风/制热…），取值来自设备规格 value-list。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DesktopAcSetMode(int mode)
    {
        var d = DesktopAc;
        if (_client == null || d is not { IsOnline: true })
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，模式未下发");
            return;
        }
        d.AcMode = mode;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcModeAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} 模式 → {AcOptionLabel(s.Modes, mode, "模式")}");
        }
        catch (Exception ex)
        {
            Log($"设置空调模式失败：{ex.Message}");
        }
    }

    /// <summary>桌面空调：目标温度直接设到指定值（滑杆松手提交）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DesktopAcSetTemp(double temp)
    {
        var d = DesktopAc;
        if (_client == null || d is not { IsOnline: true }) return;
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，温度未下发");
            return;
        }
        var next = Math.Round(Math.Clamp(temp, s.TempMin, s.TempMax) / s.TempStep) * s.TempStep;
        if (Math.Abs(next - d.AcTargetTemp) < s.TempStep / 2) return;

        d.AcTargetTemp = next;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcTargetTempAsync(d.TargetDid, s.TempSiid, s.TempPiid, next, s);
            Log($"{d.Name} 温度 → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            Log($"设置空调温度失败：{ex.Message}");
        }
    }

    /// <summary>桌面空调：风速档位（自动/一档…），取值来自设备规格 value-list。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DesktopAcSetFan(int level)
    {
        var d = DesktopAc;
        if (_client == null || d is not { IsOnline: true })
        {
            Log("空调离线或未选中，指令未下发");
            return;
        }
        if (d.AcSchema is not { Valid: true } s)
        {
            Log($"{d.Name} 缺少控制参数，风速未下发");
            return;
        }
        d.AcFanLevel = level;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetAcFanLevelAsync(d.TargetDid, s.FanSiid, s.FanPiid, level);
            Log($"{d.Name} 风速 → {AcOptionLabel(s.Fans, level, "档")}");
        }
        catch (Exception ex)
        {
            Log($"设置空调风速失败：{ex.Message}");
        }
    }

    /// <summary>桌面空调组件首次绑定 / 开机后补一拍状态（模式、温度、风速对齐云端）。</summary>
    internal void MainRequestRefresh() => RequestZoneRefresh(includeMetrics: false);

    // ===== 自动跟随 =====

    /// <summary>设备换代 / 刷新后，是否已经按「家里有没有正在运行的空调」对齐过一次卡片。</summary>
    private bool _desktopAcFollowSettled;

    /// <summary>
    /// 桌面空调卡自动跟随：别的那台空调刚开机时，如果卡片现在盯的这台没开（关机 / 离线），
    /// 就把卡片切到正在运行的那台，省得再点开换空调浮层。
    /// 只认「另一台刚开」这一件事——自己把卡片上这台关掉不会触发，避免刚按关机卡片就跳走。
    /// </summary>
    private void FollowRunningAc(MijiaDevice? running)
    {
        if (running is not { IsAc: true, IsOnline: true, IsOn: true }) return;
        if (DesktopAc is { IsOnline: true, IsOn: true }) return;      // 现在这台正在跑，不抢
        if (Equals(SelectedDesktopAcValue, running.Did)) return;

        SelectDesktopAc(running.Did);
        Log($"桌面空调自动切到正在运行的「{running.Name}」");
    }

    /// <summary>
    /// 换代后的第一拍状态回读时对齐一次：卡片盯着一台没开的，而家里已有空调在跑，就切过去。
    /// 之后交给「另一台刚开机」的即时触发，手选一台关着的空调不会被立刻抢走。
    /// </summary>
    private void SettleDesktopAcFollow()
    {
        if (_desktopAcFollowSettled) return;
        _desktopAcFollowSettled = true;
        if (DesktopAc is { IsOnline: true, IsOn: true }) return;

        var running = OrderDevices(_allDevices.Where(d => d.IsAc && d.IsOnline && d.IsOn))
            .FirstOrDefault(d => !Equals(d.Did, SelectedDesktopAcValue));
        FollowRunningAc(running);
    }

    /// <summary>写全局默认空调（与手动换空调同一条路径：落盘 + 重推绑定），候选选中态一并跟上。</summary>
    private void SelectDesktopAc(string did)
    {
        SelectedDesktopAcValue = did;
        foreach (var o in DesktopAcOptions) o.IsSelected = Equals(o.Value, did);
    }

    /// <summary>
    /// 桌面空调卡的「显示读数」：与设备详情里点亮小房子是同一份配置（按设备类型保存），
    /// 勾上的读数既上桌面卡，也上首页同类设备的卡片。
    /// </summary>
    public void ToggleDesktopAcCardMetric(string name)
    {
        if (DesktopAc is not { } d || string.IsNullOrEmpty(name)) return;
        var typeKey = CardMetricsCatalog.TypeKey(d);
        var current = CardMetricsCatalog.EffectiveNames(typeKey).ToList();
        if (!current.Remove(name)) current.Add(name);
        AppSettingsStore.SetCardMetrics(typeKey, current);
        AfterCardMetricsChanged(typeKey);
    }
}
