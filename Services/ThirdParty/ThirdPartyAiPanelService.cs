// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方设备 AI 面板生成的总调度：任何品牌只要实现 <see cref="IThirdPartyAiPanelSource"/>，
/// 扫描完设备后都会走同一条「取协议字段表 → 查缓存 → 调对话模型 → 校验 → 回写设备规格」流程。
/// </summary>
/// <summary>单台第三方设备「AI 优化」的结果：成功时面板已经原地刷新。</summary>
public sealed record ThirdPartyAiOptimizeResult(bool Ok, string Message);

internal static class ThirdPartyAiPanelService
{
    private const int MaxConcurrency = 3;
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);

    /// <summary>同一签名刚失败过就先别再打模型，避免每拍扫描都空耗一次请求。</summary>
    private static readonly ConcurrentDictionary<string, DateTimeOffset> FailedUntil =
        new(StringComparer.Ordinal);

    public static void ResetFailures() => FailedUntil.Clear();

    /// <summary>
    /// 把上次手动「AI 优化」并保存过的面板挂回设备：只读本机 SQLite 缓存，不请求模型，
    /// 扫描失败或模型暂不可用也照样恢复。功能开关关闭时不恢复。
    /// </summary>
    public static int RestoreApplied(IThirdPartyAiPanelSource source, IEnumerable<ThirdPartyDevice> devices)
    {
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.ThirdPartyAiPanel)) return 0;
        var restored = 0;
        foreach (var device in devices)
        {
            try
            {
                if (source.HasAiPanel(device)) continue;
                if (!ThirdPartyAiPanelStore.TryGetAppliedKey(device.Did, out var key)) continue;
                if (!ThirdPartyAiPanelStore.TryLoad(key, out var plan) || plan is null) continue;
                if (source.ApplyAiPanel(device, plan) is not null) restored++;
            }
            catch
            {
                // 单台恢复失败不影响其他设备，面板退回规则控件
            }
        }
        return restored;
    }

    public static async Task<int> EnhanceAsync(
        IThirdPartyProvider provider,
        IEnumerable<ThirdPartyDevice> devices,
        CancellationToken ct)
    {
        if (provider is not IThirdPartyAiPanelSource source) return 0;
        if (!ThirdPartyAiPanelPlanner.Available) return 0;

        var jobs = new List<Job>();
        var byKey = new Dictionary<string, Job>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            if (!source.WantsAiPanel(device)) continue;
            ThirdPartyProtocolSheet? sheet;
            try
            {
                sheet = source.BuildAiSheet(device);
            }
            catch
            {
                // 单台设备字段表取不到不影响其他设备
                continue;
            }
            if (sheet is null || sheet.Fields.Count == 0) continue;

            var key = ThirdPartyAiPanelKey.Of(sheet);
            if (!byKey.TryGetValue(key, out var job))
            {
                job = new Job(key, sheet);
                byKey[key] = job;
                jobs.Add(job);
            }
            job.Devices.Add(device);
        }

        if (jobs.Count == 0) return 0;

        using var gate = new SemaphoreSlim(MaxConcurrency);
        var tasks = jobs.Select(async job =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var plan = await ResolvePlanAsync(job, ct).ConfigureAwait(false);
                if (plan is null) return 0;

                var applied = 0;
                foreach (var device in job.Devices)
                {
                    try
                    {
                        if (source.ApplyAiPanel(device, plan) is not null) applied++;
                    }
                    catch
                    {
                        // 单台回写规格失败：这台继续用原来的规则面板
                    }
                }
                return applied;
            }
            finally
            {
                gate.Release();
            }
        });

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).Sum();
    }

    /// <summary>
    /// 单台设备「AI 优化」：跳过同签名缓存，直接按这台设备的协议字段请模型重排面板并原地应用。
    /// 和「问 AI」不同，这里不打开对话，也不会动其他设备的控制面板。
    /// </summary>
    public static async Task<ThirdPartyAiOptimizeResult> OptimizeAsync(
        IThirdPartyProvider provider,
        ThirdPartyDevice device,
        CancellationToken ct)
    {
        if (provider is not IThirdPartyAiPanelSource source)
            return new(false, "这个品牌暂未接入可优化的协议字段");
        if (!AiConfigStore.IsConfigured)
            return new(false, "先在 AI 小爱管家设置里配置对话模型");
        if (!ThirdPartyAiPanelPlanner.Available)
            return new(false, "AI 生成第三方控制面板已在设置里关闭");

        var blocked = source.AiPanelUnavailableReason(device);
        if (blocked is not null) return new(false, blocked);

        ThirdPartyProtocolSheet? sheet;
        try
        {
            sheet = source.BuildAiSheet(device);
        }
        catch
        {
            // 字段表解析异常按没拿到处理
            sheet = null;
        }
        if (sheet is null || sheet.Fields.Count == 0)
            return new(false, "还没读取到这台设备的协议字段，稍后再试");

        var key = ThirdPartyAiPanelKey.Of(sheet);
        FailedUntil.TryRemove(key, out _);

        ThirdPartyAiPanelPlan? plan;
        try
        {
            plan = await ThirdPartyAiPanelPlanner.GenerateAsync(sheet, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(false, "AI 优化已取消");
        }
        catch (Exception ex)
        {
            return new(false, $"AI 优化失败：{ex.Message}");
        }

        if (plan is null) return new(false, "模型没有返回可用方案，已保留原面板");

        ThirdPartyAiPanelStore.Save(key, sheet, plan);

        DeviceSpec? spec;
        try
        {
            spec = source.ApplyAiPanel(device, plan);
        }
        catch
        {
            // 回写规格失败时保留旧面板
            spec = null;
        }
        if (spec is null) return new(false, "AI 方案已生成，但没能应用回设备");

        // 保存「这台设备已套用哪份方案」：重启后按它把面板自动挂回去
        ThirdPartyAiPanelStore.MarkApplied(device.Did, key);

        var message = string.IsNullOrWhiteSpace(plan.Summary)
            ? $"已按 AI 方案优化 {plan.Items.Count} 项控制"
            : $"已优化 {plan.Items.Count} 项：{plan.Summary.Trim()}";
        return new(true, message);
    }

    private static async Task<ThirdPartyAiPanelPlan?> ResolvePlanAsync(Job job, CancellationToken ct)
    {
        if (ThirdPartyAiPanelStore.TryLoad(job.Key, out var cached) && cached is not null)
            return cached;

        if (FailedUntil.TryGetValue(job.Key, out var until) && DateTimeOffset.UtcNow < until)
            return null;

        ThirdPartyAiPanelPlan? plan;
        try
        {
            plan = await ThirdPartyAiPanelPlanner.GenerateAsync(job.Sheet, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // 模型调用 / 解析出现意外异常：按一次失败处理，面板继续用规则控件
            plan = null;
        }

        if (plan is null)
        {
            FailedUntil[job.Key] = DateTimeOffset.UtcNow + FailureTtl;
            return null;
        }

        FailedUntil.TryRemove(job.Key, out _);
        ThirdPartyAiPanelStore.Save(job.Key, job.Sheet, plan);
        return plan;
    }

    private sealed class Job(string key, ThirdPartyProtocolSheet sheet)
    {
        public string Key { get; } = key;
        public ThirdPartyProtocolSheet Sheet { get; } = sheet;
        public List<ThirdPartyDevice> Devices { get; } = new();
    }
}