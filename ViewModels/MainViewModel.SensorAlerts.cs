// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 水浸 / 烟雾 / 燃气传感器报警提醒：轮询读到状态从正常变成报警时弹一张提示卡并响一声，
/// 点提示打开这台设备详情；持续报警不重复弹，恢复正常后再报警才会再提醒。
/// </summary>
public partial class MainViewModel
{
    /// <summary>每台设备每种安全状态上一拍是否在报警（did|metric → 是否报警）。</summary>
    private readonly Dictionary<string, bool> _safetyAlarmState = new(StringComparer.Ordinal);

    /// <summary>
    /// 每拍回填安全状态并在「由正常转为报警」时弹提醒。
    /// 不跟卡片外显配置走：卡片上把读数关掉也照常查（DeviceStateReader 每拍都会读这三项）。
    /// </summary>
    private void ApplySafetyAlerts(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (IsDeletedDevice(d)) return;
        if (d.Spec is not { } spec) return;
        foreach (var metricKey in CardMetricsCatalog.SafetyStateMetrics)
        {
            var prop = CardMetricsCatalog.FindSelectedMetric(spec, metricKey);
            if (prop == null) continue;
            if (!map.TryGetValue((d.TargetDid, prop.Siid, prop.Piid), out var raw) || raw == null) continue;

            var alarming = CardMetricsCatalog.TryGetSafetyAlarm(metricKey, prop, raw, out var alarmText);
            var key = $"{d.TargetDid}|{metricKey}";
            var wasAlarming = _safetyAlarmState.TryGetValue(key, out var prev) && prev;
            _safetyAlarmState[key] = alarming;
            if (!alarming || wasAlarming) continue;

            RaiseSensorAlarm(d, alarmText);
        }
    }

    /// <summary>弹一条传感器报警提示：开着提示音就响一声，点提示打开对应设备详情。</summary>
    private void RaiseSensorAlarm(MijiaDevice device, string alarmText)
    {
        // 事件上报后设备表可能已换代，按 did 取当前实例
        var d = _allDevices.FirstOrDefault(x => x.Did == device.Did) ?? device;
        Log($"{d.Name}：{alarmText}");
        if (!SensorAlerts) return;

        if (SensorAlertSound) AlertSound.Play();
        HotkeyToast.Show(
            $"{d.Name} · {alarmText}",
            $"{DateTime.Now:HH:mm:ss} {alarmText}",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Sensor,
            () => OpenDrawer(d),
            AppSettingsStore.EffectiveCameraAlertDismissSeconds,
            bypassFullscreenPause: true);
    }

    /// <summary>
    /// 弹一条传感器报警示例：优先拿家里第一台水浸 / 烟雾 / 燃气传感器，没有就只展示样式。
    /// </summary>
    public void ShowDemoSensorAlert()
    {
        MijiaDevice? device = null;
        var alarmText = "检测到漏水";
        foreach (var d in _allDevices)
        {
            if (IsDeletedDevice(d)) continue;
            if (d.Spec is not { } spec) continue;
            var matched = false;
            foreach (var metricKey in CardMetricsCatalog.SafetyStateMetrics)
            {
                if (CardMetricsCatalog.FindSelectedMetric(spec, metricKey) == null) continue;
                alarmText = metricKey switch
                {
                    "smoke-state" => "检测到烟雾",
                    "gas-status" => "检测到燃气泄漏",
                    _ => "检测到漏水"
                };
                matched = true;
                break;
            }
            if (!matched) continue;
            device = d;
            break;
        }

        if (SensorAlertSound) AlertSound.Play();
        var name = device?.Name ?? "水浸传感器";
        HotkeyToast.Show(
            $"{name} · {alarmText}",
            $"{DateTime.Now:HH:mm:ss} {alarmText}",
            HotkeyToastKind.Alert,
            HotkeyToastGlyph.Sensor,
            device is { } target ? () => OpenDrawer(target) : null,
            AppSettingsStore.EffectiveCameraAlertDismissSeconds,
            bypassFullscreenPause: true);
        Log("已弹出传感器告警示例提示");
    }
}