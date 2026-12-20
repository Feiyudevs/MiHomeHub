// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 把「点一下无线按键」当成一次真实按键：找出绑在这个键单击上的自动化，
/// 本地判定它的状态条件，然后执行「执行」或「否则」那一支的动作。
///
/// 为什么不直接调云端触发：AppSceneService 没有「手动触发某条自动化」的接口，
/// 自动化的触发只来自事件 / 定时。所以这里复刻服务端的判定与下发，
/// 只对 set_properties 这类可拆的动作生效，播报 / 执行其他场景一律跳过。
/// </summary>
public static class SwitchKeyRunner
{
    /// <summary>单击事件的 eiid（米家规格里 1=单击、2=双击、3=长按）。</summary>
    public const int SingleClickEiid = 1;

    /// <summary>
    /// 这一路按键对应的「开关传感器」siid：规格里 switch 服务与 switch-sensor 服务一一对应、
    /// 都按 siid 升序排列（双键 2/3 对 14/15，四键 2–5 对 14–17）。
    /// </summary>
    public static int? ResolveSensorSiid(MijiaDevice device, SwitchChannelState channel)
    {
        var spec = device.Spec;
        if (spec == null) return null;

        var sensorSiids = spec.Events
            .Select(e => e.Siid)
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        if (sensorSiids.Count == 0) return null;

        var index = device.Channels.IndexOf(channel);
        if (index < 0) return null;
        return index < sensorSiids.Count ? sensorSiids[index] : null;
    }

    /// <summary>这一路按键的「开关传感器」服务里，值等于该键单击事件的触发键。</summary>
    public static string? ClickKey(MijiaDevice device, SwitchChannelState channel)
    {
        var siid = ResolveSensorSiid(device, channel);
        return siid is { } s ? $"event.{s}.{SingleClickEiid}" : null;
    }

    /// <summary>找出触发条件里点名的就是这一路单击的自动化。</summary>
    public static List<MijiaScene> FindAutomations(IEnumerable<MijiaScene> scenes, MijiaDevice device, string clickKey)
    {
        var did = device.TargetDid ?? device.Did;
        return scenes
            .Where(s => s.IsAutomation && s.SceneId is { Length: > 0 })
            .Where(s => s.Triggers.Any(t =>
                string.Equals(t.Src, "device", StringComparison.Ordinal)
                && MijiaScene.SameDid(t.DeviceDid, did)
                && string.Equals(t.Key, clickKey, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>
    /// 旋钮开关 / 无线遥控的某个键、某种手势绑了哪些自动化。
    /// 两种触发写法都认：统一 button-event（键和手势在 sub_props 里），
    /// 以及每个键一条 switch-sensor 事件（事件本身就区分键和手势）。
    /// </summary>
    public static List<MijiaScene> FindRemoteAutomations(
        IEnumerable<MijiaScene> scenes, MijiaDevice device, MijiaDevice.RemoteKeyDef key, int gesture)
    {
        var did = device.TargetDid ?? device.Did;
        var triggerKey = device.RemoteTriggerKey(key, gesture);
        if (string.IsNullOrEmpty(triggerKey)) return new List<MijiaScene>();

        return scenes
            .Where(s => s.IsAutomation && s.SceneId is { Length: > 0 })
            .Where(s => s.Triggers.Any(t => IsRemoteTrigger(t, did, triggerKey!, device, key, gesture)))
            .ToList();
    }

    private static bool IsRemoteTrigger(
        SceneTrigger trigger, string did, string triggerKey, MijiaDevice device,
        MijiaDevice.RemoteKeyDef key, int gesture)
    {
        if (!string.Equals(trigger.Src, "device", StringComparison.Ordinal)) return false;
        if (!MijiaScene.SameDid(trigger.DeviceDid, did)) return false;
        if (!string.Equals(trigger.Key, triggerKey, StringComparison.Ordinal)) return false;

        if (key.Protocol == MijiaDevice.RemoteKeyProtocol.ButtonEvent)
        {
            // 统一事件：event-type = 手势，button-type = 哪个键
            int? boundGesture = null;
            int? boundButton = null;
            foreach (var prop in trigger.SubProps)
            {
                if (prop.Siid != key.Siid) continue;
                if (prop.Piid == device.RemoteEventTypePiid && int.TryParse(prop.Value, out var g))
                    boundGesture = g;
                else if (key.ButtonPiid > 0 && prop.Piid == key.ButtonPiid && int.TryParse(prop.Value, out var b))
                    boundButton = b;
            }
            if (boundGesture != gesture) return false;
            return key.ButtonPiid <= 0 || boundButton == key.ButtonValue;
        }

        // 传感器事件：事件号已经区分好键与手势；一个服务里用 button-type 分多键的还要核对一下
        if (key.ButtonPiid <= 0) return true;
        foreach (var prop in trigger.SubProps)
        {
            if (prop.Siid != key.Siid || prop.Piid != key.ButtonPiid) continue;
            return int.TryParse(prop.Value, out var bound) && bound == key.ButtonValue;
        }
        return false;
    }

    /// <summary>自动化的状态条件是否成立（没有条件就是成立）。</summary>
    public static async Task<bool> ConditionsMetAsync(MijiaClient client, MijiaScene scene)
    {
        if (scene.Raw?["scene_condition"] is not JsonObject group) return true;
        if (group["conditions"] is not JsonArray conditions || conditions.Count == 0) return true;

        // express：0 = 全部满足（且），1 = 任一满足（或）；2 是本应用旧写法，按「或」兼容
        var or = (int?)group["express"] is 1 or 2;

        var pending = new List<(object? Expected, (string Did, int Siid, int Piid) Target)>();

        foreach (var node in conditions.OfType<JsonObject>())
        {
            if (!string.Equals(node["src"]?.ToString(), "device", StringComparison.Ordinal)) continue;
            if (!TryParsePropKey(node["key"]?.ToString(), out var siid, out var piid)) continue;

            var did = node["extra_json"]?["did"]?.ToString();
            if (string.IsNullOrWhiteSpace(did)) continue;

            pending.Add((ReadJsonValue(node["value_json"]), (did!, siid, piid)));
        }

        if (pending.Count == 0) return true;

        // 一次读完所有条件涉及的属性，避免一条条件一次网络请求
        var values = await client.ReadPropsAsync(
            pending.Select(p => p.Target).Distinct().ToList());

        bool Met((object? Expected, (string Did, int Siid, int Piid) Target) item)
        {
            return values.TryGetValue(item.Target, out var actual) && LooseEquals(item.Expected, actual);
        }

        return or ? pending.Any(Met) : pending.All(Met);
    }

    /// <summary>
    /// 执行一支动作（「执行」或「否则」）。返回实际下发条数与跳过的动作数。
    /// 认三种动作：set_properties 属性写、command=action 的设备动作（灯开关 / 窗帘开合 / 空调模式）、
    /// 执行另一条场景（有 runScene 回调时）。播报 / 全屋批量命令跳过并计数。
    /// </summary>
    public static async Task<(int Applied, int Skipped, List<string> Errors)> ApplyAsync(
        MijiaClient client, SceneActionGroup? group, Func<string, Task>? runScene = null)
    {
        var applied = 0;
        var skipped = 0;
        var errors = new List<string>();
        if (group == null) return (0, 0, errors);

        foreach (var action in group.Actions.OrderBy(a => a.Order))
        {
            var payload = action.Payload;
            var command = payload?.Command;
            var isSetProps = string.IsNullOrEmpty(command)
                             || string.Equals(command, "set_properties", StringComparison.Ordinal)
                             || string.Equals(command, "set_prop", StringComparison.Ordinal);

            if (payload?.DelayTime > 0)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(payload.DelayTime, 3600)));

            // 1) 设备动作：只给 siid + aiid，不写属性（灯的「开 / 关」、窗帘开合都在这条路上）
            if (action.ActionRef is { } call)
            {
                if (string.IsNullOrWhiteSpace(call.Did))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    await client.RunActionWithParamsAsync(call.Did!, call.Siid, call.Aiid, call.Input);
                    applied++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{action.DisplayText}（{ex.Message}）");
                }
                continue;
            }

            // 2) 执行另一条场景：场景本身能单独跑，交给回调按 scene_id 找出来执行
            if (payload != null && !string.IsNullOrWhiteSpace(payload.SceneId))
            {
                if (runScene == null)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    await runScene(payload.SceneId!);
                    applied++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{action.DisplayText}（{ex.Message}）");
                }
                continue;
            }

            // 3) 属性写
            if (!isSetProps || payload == null || action.Writes.Count == 0)
            {
                skipped++;
                continue;
            }

            foreach (var write in action.Writes)
            {
                var did = write.Did ?? payload.Did;
                if (string.IsNullOrWhiteSpace(did)) { skipped++; continue; }
                var value = ReadJsonValue(write.Raw) is { } v ? ToClr(v) : null;
                if (value == null) { skipped++; continue; }

                try
                {
                    await client.SetPropAsync(did!, write.Siid, write.Piid, value);
                    applied++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{write.Describe()}（{ex.Message}）");
                }
            }
        }

        return (applied, skipped, errors);
    }

    // ===== 报文解析 =====

    /// <summary>prop.&lt;siid&gt;.&lt;piid&gt; 或 prop.&lt;model&gt;.&lt;siid&gt;.&lt;piid&gt; 取后两段。</summary>
    private static bool TryParsePropKey(string? key, out int siid, out int piid)
    {
        siid = piid = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;
        return int.TryParse(parts[^2], out siid) && int.TryParse(parts[^1], out piid);
    }

    private static JsonElement? ReadJsonValue(JsonNode? node) => node switch
    {
        JsonValue v => v.GetValue<JsonElement>() is var el ? el : null,
        _ => null
    };

    private static object? ReadJsonValue(JsonElement? element)
    {
        if (element is not { } el) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l
                : el.TryGetDouble(out var d) ? d : null,
            JsonValueKind.String => el.GetString(),
            _ => null
        };
    }

    private static object? ToClr(object value) => value;

    /// <summary>云端回读值与报文期望值的宽松比较：数值按 double 比，bool 严格，字符串不分大小写。</summary>
    private static bool LooseEquals(object? expected, object? actual)
    {
        if (expected == null || actual == null) return false;

        if (expected is bool eb)
        {
            return actual switch
            {
                bool ab => ab == eb,
                int i => (i != 0) == eb,
                long l => (l != 0) == eb,
                double d => (Math.Abs(d) > 0.0001) == eb,
                string s => bool.TryParse(s, out var sb) ? sb == eb : (s == "1") == eb,
                _ => false
            };
        }

        if (expected is string es)
            return string.Equals(es, actual.ToString(), StringComparison.OrdinalIgnoreCase);

        if (expected is long or double or int)
        {
            var en = Convert.ToDouble(expected);
            var an = actual switch
            {
                bool ab => ab ? 1 : 0,
                string s => double.TryParse(s, out var sd) ? sd : double.NaN,
                _ => Convert.ToDouble(actual)
            };
            return !double.IsNaN(an) && Math.Abs(en - an) < 0.0001;
        }

        return string.Equals(expected.ToString(), actual.ToString(), StringComparison.Ordinal);
    }
}
