// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services.Scenes;

/// <summary>
/// 一台设备在「本机」留下的引用：快捷键、桌面组件、本机定时、设备偏好、灯组成员关系。
/// 场景报文由 <see cref="DeviceReplaceEngine"/> 管，这里只负责读本机存储并给出可勾选项。
/// </summary>
public sealed class LocalReplaceFindings
{
    public List<LocalReplaceItem> Items { get; } = new();

    /// <summary>读不到 / 改不了的地方，直接摊给用户，不能装作全换干净了。</summary>
    public List<string> Notes { get; } = new();

    public bool HasAnything => Items.Count > 0;
}

public static class DeviceReplaceLocal
{
    /// <summary>
    /// 扫一遍本机引用。<paramref name="map"/> 用来判断本机定时里的属性能不能搬过去；
    /// 传 null 时按「能换」处理（只做展示）。
    /// </summary>
    public static LocalReplaceFindings Collect(
        string oldDid,
        string oldName,
        IReadOnlyList<MijiaDevice> devices,
        DeviceReplaceMapping? map)
    {
        var findings = new LocalReplaceFindings();
        if (string.IsNullOrEmpty(oldDid)) return findings;

        CollectHotkeys(findings, oldDid, oldName);
        CollectDesktop(findings, oldDid, oldName);
        CollectTimers(findings, oldDid, map);
        CollectPreferences(findings, oldDid, map);
        CollectGroups(findings, oldDid, devices);

        findings.Notes.Add("米家里的设备固件定时、小爱同学训练、第三方平台联动读不到也改不了，替换后请自己确认一眼");
        return findings;
    }

    private static void CollectHotkeys(LocalReplaceFindings findings, string oldDid, string oldName)
    {
        HotkeyStoreData data;
        try { data = HotkeyStore.Load(); } catch { return; }

        foreach (var binding in data.Items)
        {
            var steps = binding.Steps
                .Where(s => s.Type == HotkeyTargetType.Device && string.Equals(s.Id, oldDid, StringComparison.Ordinal))
                .ToList();
            if (steps.Count == 0) continue;

            var title = string.IsNullOrWhiteSpace(binding.Title)
                ? steps[0].Name
                : binding.Title;
            findings.Items.Add(new LocalReplaceItem
            {
                Kind = "hotkey",
                TargetId = binding.Id,
                Title = string.IsNullOrWhiteSpace(title) ? "未命名快捷键" : title,
                Detail = $"{steps.Count} 步控制「{oldName}」"
            });
        }
    }

    private static void CollectDesktop(LocalReplaceFindings findings, string oldDid, string oldName)
    {
        DesktopLayout layout;
        try { layout = DesktopGroupStore.Load(); } catch { return; }

        foreach (var group in layout.Groups)
        {
            var inDevices = group.Dids.Contains(oldDid, StringComparer.Ordinal);
            var isCamera = string.Equals(group.CameraDid, oldDid, StringComparison.Ordinal);
            if (!inDevices && !isCamera) continue;

            findings.Items.Add(new LocalReplaceItem
            {
                Kind = "desktop",
                TargetId = group.Id,
                Title = string.IsNullOrWhiteSpace(group.Name) ? "桌面分区" : group.Name,
                Detail = isCamera ? $"监控卡正看着「{oldName}」" : $"分区里有「{oldName}」的设备卡"
            });
        }
    }

    private static void CollectTimers(LocalReplaceFindings findings, string oldDid, DeviceReplaceMapping? map)
    {
        List<HomeTimer> timers;
        try { timers = TimerStore.Load(); } catch { return; }

        foreach (var timer in timers)
        {
            var actions = timer.Actions
                .Where(a => string.Equals(a.Did, oldDid, StringComparison.Ordinal))
                .ToList();
            if (actions.Count == 0) continue;

            var blocker = "";
            if (map != null)
            {
                foreach (var action in actions)
                {
                    if (!map.TryMapProp(action.Siid, action.Piid, out _, out _))
                    {
                        blocker = $"属性 {action.PropName}（{action.Siid}.{action.Piid}）在新设备上没有对应项";
                        break;
                    }

                    var complaint = map.CheckPropWrite(action.Siid, action.Piid,
                        System.Text.Json.Nodes.JsonValue.Create(action.ToValue()));
                    if (complaint == null) continue;
                    blocker = complaint;
                    break;
                }
            }

            findings.Items.Add(new LocalReplaceItem
            {
                Kind = "timer",
                TargetId = timer.Id,
                Title = timer.DisplayName,
                Detail = blocker.Length > 0
                    ? $"{actions.Count} 个动作 · {blocker}，这条定时不能自动改"
                    : $"{actions.Count} 个动作指向这台设备",
                CanApply = blocker.Length == 0
            });
        }
    }

    private static void CollectPreferences(LocalReplaceFindings findings, string oldDid, DeviceReplaceMapping? map)
    {
        if (!AppSettingsStore.HasDeviceReferences(oldDid)) return;

        var sameModel = map == null || map.IsIdentity;
        findings.Items.Add(new LocalReplaceItem
        {
            Kind = "pref",
            Title = "本机设备偏好",
            Detail = sameModel
                ? "自定义名称、房间、灯光范围、摄像头与桌面设置会一起迁到新设备"
                : "自定义名称、房间、摄像头设置会迁过去；灯光范围、子通道名称这类跟型号绑定的项保持不动",
            // 跨型号时只迁安全项，仍然可执行
            CanApply = true
        });
    }

    private static void CollectGroups(LocalReplaceFindings findings, string oldDid, IReadOnlyList<MijiaDevice> devices)
    {
        foreach (var group in devices.Where(d => d.IsGroup))
        {
            if (!group.GroupMembers.Contains(oldDid, StringComparer.Ordinal)) continue;

            findings.Items.Add(new LocalReplaceItem
            {
                Kind = "group",
                TargetId = group.Did,
                Title = group.Name,
                Detail = "这台设备在灯组里；替换不会改组，请到米家 App 把它从组里换掉",
                CanApply = false
            });
        }
    }

    /// <summary>本机引用里出现过的设备 did：给「旧设备候选」补上那些没写进场景、只在本机用到的设备。</summary>
    public static IReadOnlyCollection<string> ReferencedDids()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var binding in HotkeyStore.Load().Items)
                foreach (var step in binding.Steps)
                    if (step.Type == HotkeyTargetType.Device && !string.IsNullOrEmpty(step.Id))
                        set.Add(step.Id);
        }
        catch { /* 快捷键配置读不出来就跳过这一路引用 */ }

        try
        {
            foreach (var group in DesktopGroupStore.Load().Groups)
            {
                foreach (var did in group.Dids)
                    if (!string.IsNullOrEmpty(did)) set.Add(did);
                if (!string.IsNullOrEmpty(group.CameraDid)) set.Add(group.CameraDid);
            }
        }
        catch { /* 桌面分区配置读不出来就跳过这一路引用 */ }

        try
        {
            foreach (var timer in TimerStore.Load())
                foreach (var action in timer.Actions)
                    if (!string.IsNullOrEmpty(action.Did)) set.Add(action.Did);
        }
        catch { /* 定时任务读不出来就跳过这一路引用 */ }

        foreach (var did in AppSettingsStore.ReferencedDeviceDids())
            if (!string.IsNullOrEmpty(did)) set.Add(did);

        return set;
    }
}
