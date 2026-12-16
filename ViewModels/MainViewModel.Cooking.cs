// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 电饭煲 / 压力锅 / 电热水壶 / 养生壶的常用控制：
/// 模式选择、开始 / 停止、目标温度与保温温度、自动保温 / 除氯 / 速冷等开关。
/// 参数与量程全部来自设备规格（<see cref="CookingControlSchema"/>），不写死 siid/piid。
/// </summary>
public partial class MainViewModel
{
    /// <summary>模式：可写就直接下发；不可写（不少电饭煲的 cook-mode 只读）就记住选择，开始烹饪时作为入参带上。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetCookingMode(int mode)
    {
        if (_client == null || DrawerDevice is not { } d) return;
        if (d.CookingSchema is not { HasModes: true } s) return;
        if (!s.Modes.Any(o => o.Value == mode)) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }

        var label = AcOptionLabel(s.Modes, mode, "模式");
        d.CookingMode = mode;
        if (!s.ModeWritable)
        {
            Log($"{d.Name} · {s.ModeTitle} → {label}");
            return;
        }

        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, s.ModeSiid, s.ModePiid, mode);
            Log($"{d.Name} · {s.ModeTitle} → {label}");
        }
        catch (Exception ex)
        {
            Log($"设置{s.ModeTitle}失败：{ex.Message}");
        }
    }

    /// <summary>开始烹饪 / 开始烧水：按规格声明的入参顺序组装模式、温度与开关。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartCooking()
    {
        if (_client == null || DrawerDevice is not { } d || d.Spec is not { } spec) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (d.CookingSchema is not { HasStart: true } s) return;

        object?[]? input = null;
        if (s.StartInputs.Count > 0)
        {
            var args = new object?[s.StartInputs.Count];
            for (var i = 0; i < s.StartInputs.Count; i++)
            {
                var p = spec.FindProp(s.StartSiid, s.StartInputs[i]);
                if (p == null)
                {
                    Log($"{d.Name} 规格缺少动作入参，指令未下发");
                    return;
                }
                args[i] = CookingInputValue(d, s, p);
            }
            input = args;
        }

        try
        {
            await _client.RunActionWithParamsAsync(d.TargetDid, s.StartSiid, s.StartAiid, input);
            Log($"{d.Name} → {s.StartLabel}");
        }
        catch (Exception ex)
        {
            Log($"{d.Name} · {s.StartLabel}失败：{ex.Message}");
        }
    }

    /// <summary>停止烹饪 / 停止加热（无入参动作）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CancelCooking()
    {
        if (_client == null || DrawerDevice is not { } d) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (d.CookingSchema is not { HasCancel: true } s) return;

        try
        {
            await _client.RunActionAsync(d.TargetDid, s.CancelSiid, s.CancelAiid);
            Log($"{d.Name} → {s.CancelLabel}");
        }
        catch (Exception ex)
        {
            Log($"{d.Name} · {s.CancelLabel}失败：{ex.Message}");
        }
    }

    /// <summary>面板上的 bool 开关（自动保温 / 除氯 / 速冷……）：先翻本地态，下发失败再翻回来。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleCookingToggle(CookingToggleItem? toggle)
    {
        if (toggle == null || _client == null || DrawerDevice is not { } d) return;
        if (d.CookingSchema is not { } s || !s.Toggles.Contains(toggle)) return;

        var on = toggle.IsOn;
        if (!d.IsOnline)
        {
            toggle.IsOn = !on;
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (toggle.IsBusy) return;
        toggle.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, toggle.Siid, toggle.Piid, on);
            Log($"{d.Name} · {toggle.Label} → {(on ? "开" : "关")}");
        }
        catch (Exception ex)
        {
            toggle.IsOn = !on;
            Log($"设置 {d.Name} · {toggle.Label} 失败：{ex.Message}");
        }
        finally
        {
            toggle.IsBusy = false;
        }
    }

    /// <summary>目标温度 / 保温温度：步进器写进来的绝对值在这里按规格步长与量程校准并立即下发。</summary>
    private async Task ApplyCookingTempAsync(MijiaDevice d, bool keepWarm, double target)
    {
        if (d.CookingSchema is not { } s) return;

        var has = keepWarm ? s.HasKeepWarmTemp : s.HasTargetTemp;
        if (_client == null || !d.IsOnline || !has)
        {
            Log("设备离线或缺少温度参数，指令未下发");
            d.RefreshCookingTempInputs();
            return;
        }

        var siid = keepWarm ? s.KeepWarmTempSiid : s.TargetTempSiid;
        var piid = keepWarm ? s.KeepWarmTempPiid : s.TargetTempPiid;
        var min = keepWarm ? s.KeepWarmTempMin : s.TargetTempMin;
        var max = keepWarm ? s.KeepWarmTempMax : s.TargetTempMax;
        var step = keepWarm ? s.KeepWarmTempStep : s.TargetTempStep;
        if (step <= 0) step = 1;
        var label = keepWarm ? s.KeepWarmTempLabel : s.TargetTempLabel;

        var next = Math.Clamp(Math.Round(target / step) * step, min, max);
        var current = keepWarm ? d.CookingKeepWarmTemp : d.CookingTargetTemp;
        if (Math.Abs(next - current) < 0.001) return;

        if (keepWarm) d.CookingKeepWarmTemp = next;
        else d.CookingTargetTemp = next;

        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetPropAsync(d.TargetDid, siid, piid, (int)Math.Round(next));
            Log($"{d.Name} · {label} → {next:0.#}℃");
        }
        catch (Exception ex)
        {
            if (keepWarm) d.CookingKeepWarmTemp = current;
            else d.CookingTargetTemp = current;
            d.RefreshCookingTempInputs();
            Log($"设置{label}失败：{ex.Message}");
        }
    }

    /// <summary>启动动作某个入参的取值：按入参属性名对应面板上已选定的模式 / 温度 / 开关。</summary>
    private static object CookingInputValue(MijiaDevice d, CookingControlSchema s, SpecPropertyDef p)
    {
        if (p.Name == "mode-id") return d.CookingModeId;

        if (p.IsBool)
        {
            var toggle = s.Toggles.FirstOrDefault(t => t.Siid == p.Siid && t.Piid == p.Piid);
            return toggle?.IsOn ?? false;
        }

        var isModeProp = s.HasModes && p.Siid == s.ModeSiid && p.Piid == s.ModePiid;
        if (isModeProp || (p.Options.Count > 0 && p.Name is "cook-mode" or "mode" or "cook-type"))
        {
            var mode = d.CookingMode;
            if (s.HasModes && s.Modes.All(o => o.Value != mode))
                mode = s.Modes.Count > 0 ? s.Modes[0].Value : 0;
            return mode;
        }

        if (p.Name == "target-temperature")
            return CookingNumber(p, d.CookingTargetTemp);

        if (p.Name.Contains("keep-warm", StringComparison.Ordinal) &&
            p.Name.Contains("temp", StringComparison.Ordinal))
            return CookingNumber(p, d.CookingKeepWarmTemp);

        return 0;
    }

    /// <summary>入参数值按目标属性自己的量程裁一刀，并转成规格声明的整数 / 浮点类型。</summary>
    private static object CookingNumber(SpecPropertyDef p, double value)
    {
        if (p.HasRange) value = Math.Clamp(value, p.Min, p.Max);
        return p.Format is "float" or "double" ? value : (int)Math.Round(value);
    }
}