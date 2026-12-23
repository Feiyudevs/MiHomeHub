// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 智能页「联动」：只在本机判断设备状态（状态轮询每拍顺带读触发属性），
/// 条件从「不满足 → 满足」的边沿触发动作，不经过米家云端自动化。
/// 米家自动化里选不到的云云设备（x. 前缀）也能参与。
/// </summary>
public partial class MainViewModel
{
    private readonly Dictionary<string, bool> _linkageLastMatch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _linkageFiring = new(StringComparer.Ordinal);

    /// <summary>规则保存 / 开关后清掉上一条状态，下一次轮询只重新取基线，不误触发。</summary>
    internal void ResetLinkageBaseline(string timerId) => _linkageLastMatch.Remove(timerId);

    private string ResolveDeviceTargetDid(string did) =>
        _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did))?.TargetDid ?? did;

    private IEnumerable<HomeTimer> ActiveLinkages() =>
        EnsureTimerRunner().Timers.Where(t =>
            t.Mode == HomeTimerMode.Condition && t.Enabled && t.Trigger is { IsUsable: true });

    /// <summary>把联动触发属性并进这一拍的状态读取清单，确保条件值每拍都新鲜。</summary>
    private void AppendLinkageQueryKeys(List<(string Did, int Siid, int Piid)> query)
    {
        var rules = ActiveLinkages().ToList();
        if (rules.Count == 0) return;
        var have = new HashSet<(string, int, int)>(query);
        foreach (var rule in rules)
        {
            var trigger = rule.Trigger!;
            var key = (ResolveDeviceTargetDid(trigger.Did), trigger.Siid, trigger.Piid);
            if (have.Add(key)) query.Add(key);
        }
    }

    /// <summary>在每拍状态回填后由 UI 线程调用：判断条件边沿并触发动作。</summary>
    private void EvaluateLinkage(IReadOnlyDictionary<(string Did, int Siid, int Piid), object?> map)
    {
        foreach (var rule in ActiveLinkages().ToList())
        {
            var trigger = rule.Trigger!;
            var key = (ResolveDeviceTargetDid(trigger.Did), trigger.Siid, trigger.Piid);
            if (!map.TryGetValue(key, out var raw) || raw == null) continue;

            var match = trigger.Matches(raw);
            if (!_linkageLastMatch.TryGetValue(rule.Id, out var prev))
            {
                // 第一拍只记基线，避免软件刚启动就误触发
                _linkageLastMatch[rule.Id] = match;
                continue;
            }
            if (prev == match) continue;
            _linkageLastMatch[rule.Id] = match;
            if (!match) continue;
            if (_linkageFiring.Contains(rule.Id)) continue;
            _linkageFiring.Add(rule.Id);
            _ = RunLinkageAsync(rule);
        }
    }

    private async Task RunLinkageAsync(HomeTimer rule)
    {
        try
        {
            if (_client == null || !IsLoggedIn)
            {
                Log($"联动「{rule.DisplayName}」条件满足，但当前未登录米家，本次已跳过");
                return;
            }

            var ok = 0;
            var fail = 0;
            foreach (var action in rule.Actions)
            {
                if (action.IsDelay)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(action.DelaySeconds, 1, 86_400)));
                    ok++;
                    continue;
                }

                try
                {
                    await ExecuteTimerActionAsync(action);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    Log($"联动「{rule.DisplayName}」：{action.SummaryText} 执行失败：{ex.Message}");
                }

                await Task.Delay(80);
            }

            EnsureTimerRunner().MarkLinkageRan(rule, DateTimeOffset.Now.ToUnixTimeSeconds());
            Log(fail == 0
                ? $"联动「{rule.DisplayName}」已触发：{ok} 项动作"
                : $"联动「{rule.DisplayName}」执行完成：{ok} 项成功、{fail} 项失败");

            var toastKind = fail == 0 ? HotkeyToastKind.Done : ok > 0 ? HotkeyToastKind.Warn : HotkeyToastKind.Failed;
            var body = fail == 0
                ? rule.ActionSummary
                : ok > 0 ? $"{ok} 项成功、{fail} 项失败" : $"{fail} 项动作都没有执行成功";
            HotkeyToast.Show($"联动 · {rule.DisplayName}", body, toastKind, HotkeyToastGlyph.Clock);
        }
        catch (Exception ex)
        {
            Log($"联动「{rule.DisplayName}」执行失败：{ex.Message}");
        }
        finally
        {
            _linkageFiring.Remove(rule.Id);
        }
    }
}