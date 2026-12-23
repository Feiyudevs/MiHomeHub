// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 人体 / 人在传感器的状态回填：有人无人、照度、设备自报的无人时长。
/// 详情抽屉与轮询共用这一份口径，设备实例上留最近活动时刻，换抽屉再打开也能接着算。
/// </summary>
public partial class MainViewModel
{
    /// <summary>把这一拍读到的传感器值回填到设备上；没有可读项时什么都不做。</summary>
    private void ApplySensorState(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (d.IsContactSensor)
        {
            ApplyContactState(d, map);
            return;
        }
        if (!d.IsBodySensor) return;
        var spec = d.Spec;
        if (spec == null) return;

        var did = d.TargetDid;
        bool? active = null;
        double? idleMinutes = null;
        double? activeMinutes = null;
        double? lux = null;

        var presence = spec.FindPresenceState();
        var motion = spec.FindMotionState();
        var idleProp = spec.FindNoMotionDuration();
        var activeProp = spec.FindSomeoneDuration();
        var luxProp = spec.FindIllumination();

        // 「有人/无人」优先认专用状态属性；没有时用移动状态；再没有就按无人时长反推
        if (presence != null &&
            map.TryGetValue((did, presence.Siid, presence.Piid), out var pv) && pv != null)
        {
            active = StateIsOn(presence, pv);
        }
        else if (motion != null &&
                 map.TryGetValue((did, motion.Siid, motion.Piid), out var mv) && mv != null)
        {
            active = StateIsOn(motion, mv);
        }

        if (idleProp != null &&
            map.TryGetValue((did, idleProp.Siid, idleProp.Piid), out var iv) && iv != null)
        {
            idleMinutes = IdleMinutesOf(idleProp, iv);
            active ??= idleMinutes <= 0;
        }

        if (activeProp != null &&
            map.TryGetValue((did, activeProp.Siid, activeProp.Piid), out var av) && av != null)
            activeMinutes = Math.Max(0, ToDouble(av));

        if (luxProp != null &&
            map.TryGetValue((did, luxProp.Siid, luxProp.Piid), out var lv) && lv != null)
            lux = ToDouble(lv);

        if (active == null && idleMinutes == null && activeMinutes == null && lux == null) return;
        d.ApplySensorReading(active, lux, idleMinutes, activeMinutes, DateTime.Now);
    }

    /// <summary>状态值 → 有人与否：bool 直接认；数值枚举按选中项文案认「有人」，认不出时非 0 视为有人。</summary>
    private static bool StateIsOn(SpecPropertyDef prop, object raw) =>
        CardMetricsCatalog.PresenceIsOn(prop, raw);

    /// <summary>
    /// 门窗传感器：接触状态（true 贴合 / 门窗关闭）与光照。
    /// 2 代的光照只报弱 / 强两档（规格里带 value-list），按档位文案显示；
    /// 直接报 lux 的机型仍按 lx 显示。
    /// </summary>
    private void ApplyContactState(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (d.Spec is not { } spec) return;
        var did = d.TargetDid;

        bool? closed = null;
        if (spec.FindContactState() is { } contact &&
            map.TryGetValue((did, contact.Siid, contact.Piid), out var cv) && cv != null)
            closed = ContactIsClosed(contact, cv);

        string? lightText = null;
        string? lightLevel = null;
        if (spec.FindIllumination() is { } light &&
            map.TryGetValue((did, light.Siid, light.Piid), out var lv) && lv != null)
        {
            var raw = ToDouble(lv);
            if (light.Options.Count > 0)
            {
                lightText = CardMetricsCatalog.FormatLightLevel(light, raw);
            }
            else
            {
                lightText = $"{raw:0} lx";
                lightLevel = MijiaDevice.LuxLevel(raw);
            }
        }

        if (closed == null && lightText == null) return;
        d.ApplyContactReading(closed, lightText, lightLevel, DateTime.Now);
    }

    /// <summary>
    /// 接触状态值 → 是否关闭。bool 直接认（true = 磁铁贴合）；
    /// 数值枚举按选项文案认「关 / 闭合」，认不出时按米家约定 1 = 贴合。
    /// </summary>
    private static bool ContactIsClosed(SpecPropertyDef prop, object raw) =>
        CardMetricsCatalog.ContactIsClosed(prop, raw);

    /// <summary>
    /// 无人时长 → 分钟数。这个属性常带枚举选项（1 分钟 / 3 分钟 / 5 分钟 / 10 分钟），
    /// 设备回的是选项值而不是分钟本身，必须按选项文案里的数字折算，否则「3 分钟」会被读成 2。
    /// </summary>
    private static double IdleMinutesOf(SpecPropertyDef prop, object raw)
    {
        var value = ToDouble(raw);
        if (prop.Options.Count == 0) return Math.Max(0, value);
        var option = prop.Options.FirstOrDefault(o => o.Value == (int)Math.Round(value));
        if (option == null) return Math.Max(0, value);
        var digits = new string(option.Label.Where(char.IsDigit).ToArray());
        return digits.Length > 0 && double.TryParse(digits, out var minutes) ? minutes : Math.Max(0, value);
    }

    // ===== 只有事件的人体传感器：从云端事件记录推「有人 / 无人」 =====

    /// <summary>最近一次移动事件过后，仍算「有人」的保持时长（秒）。</summary>
    /// <remarks>红外传感器没人动就不再上报，保持两分钟，人还在房间但没动时不会立刻跳成「无人」。</remarks>
    private const int MotionHoldSeconds = 120;

    /// <summary>每台设备上次查事件记录的时刻（TickCount64），事件日志按 20 秒节流。</summary>
    private readonly Dictionary<string, long> _sensorEventPollAt = new(StringComparer.Ordinal);

    /// <summary>
    /// 规格里只有「检测到移动」事件、没有可读状态的人体传感器（第三方红外传感器常见）：
    /// 每隔 20 秒查一次云端事件记录，最近两分钟内有移动就算「有人」，否则「无人」。
    /// 卡片读数与详情状态卡共用这一份推算结果。
    /// </summary>
    private async Task PollSensorEventsAsync(bool force = false)
    {
        if (_client is not { } client || !IsLoggedIn) return;
        var nowMs = Environment.TickCount64;
        foreach (var d in _allDevices)
        {
            if (IsDeletedDevice(d) || !d.IsOnline || !d.IsEventOnlySensor) continue;
            if (!force && _sensorEventPollAt.TryGetValue(d.TargetDid, out var lastAt) && nowMs - lastAt < 20_000)
                continue;
            _sensorEventPollAt[d.TargetDid] = nowMs;

            bool ok;
            long? latest;
            try
            {
                (ok, latest) = await client.GetLatestDeviceEventAsync(d.TargetDid, d.MotionEventKey, 900);
            }
            catch
            {
                continue; // 查失败保持上一次状态，不能拿「无人」覆盖已知的有人
            }
            if (!ok) continue;

            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (latest ?? 0);
            ApplyEventPresence(d, latest != null && age <= MotionHoldSeconds);
        }
    }

    /// <summary>事件推算出的有人状态回填到设备，并同步卡片读数与详情读数卡。</summary>
    private void ApplyEventPresence(MijiaDevice d, bool active)
    {
        d.ApplySensorReading(active, null, null, null, DateTime.Now);
        UpdateSensorPresenceText(d);
    }

    /// <summary>
    /// 「有人 / 无人」写进卡片外显缓存并当场重拼副标题（不等下一拍），
    /// 详情抽屉开着时读数卡的值一起刷新。
    /// </summary>
    private void UpdateSensorPresenceText(MijiaDevice d)
    {
        var text = d.SensorActive ? "有人" : "无人";
        var key = CardMetricsCatalog.PresenceMetric;
        // 只在这个读数确实配在卡片上时才写缓存，免得没勾选时又写又删
        if (CardMetricsCatalog.EffectiveNames(d).Contains(key) &&
            (!d.CardMetricTexts.TryGetValue(key, out var old) || old != text))
        {
            d.CardMetricTexts[key] = text;
            RebuildCardSubtitle(d);
        }
        if (ReferenceEquals(d, DrawerDevice))
            foreach (var tile in DrawerMetricTiles)
                if (CardMetricsCatalog.IsPresenceProp(tile.Def))
                    tile.ValueText = text;
    }
}
