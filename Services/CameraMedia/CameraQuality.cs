// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>历史只记录实际解出过的高清档位。是否需要检测，要由这次直播的画面决定。</summary>
internal readonly record struct CameraQualitySample(string Tier, int Width, int Height)
{
    internal long Area => (long)Width * Height;
    internal const long Hd = 1280L * 720;

    internal static CameraQualitySample Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("decided", out var decided) || decided.ValueKind != JsonValueKind.True ||
            !value.TryGetProperty("q", out var q) || q.ValueKind != JsonValueKind.String ||
            q.GetString() is not ("0" or "1" or "2" or "3" or "4" or "5") ||
            !value.TryGetProperty("w", out var w) || w.ValueKind != JsonValueKind.Number || !w.TryGetInt32(out var width) ||
            !value.TryGetProperty("h", out var h) || h.ValueKind != JsonValueKind.Number || !h.TryGetInt32(out var height) ||
            width <= 0 || height <= 0 || (long)width * height < Hd) return default;
        return new(q.GetString()!, width, height);
    }

    internal JsonObject Write() => new() { ["q"] = Tier, ["w"] = Width, ["h"] = Height, ["decided"] = true };
}

/// <summary>同名直播共用一轮实测，最后一个窗口退出后释放。由 CameraGo2Rtc 的登记锁串行调用。</summary>
internal sealed class CameraQualitySession
{
    private static readonly int[] RetryDelays = [8_000, 30_000, 120_000];
    private static readonly string[] Standard = ["3", "2", "1", "0"];
    private readonly string[] _tiers;
    private readonly bool _battery;
    private readonly long _target;
    private readonly string _retryTier;
    private readonly HashSet<string> _tried = new(StringComparer.Ordinal);
    private bool _retrying;
    private int _retries;

    internal int Viewers;
    internal string Current { get; private set; }
    internal CameraQualitySample Best { get; private set; }
    internal int Revision { get; private set; }
    internal bool Settled { get; private set; }
    internal long RetryAt { get; private set; }

    /// <summary>
    /// 用户只要流畅：这一轮不择优、也不延时往高清爬，只按机型的子码流档出画。
    /// 监控大屏默认走这条，等用户自己切「最高」再交回择优机。
    /// </summary>
    internal bool Smooth { get; }

    internal CameraQualitySession(string model, string[]? profile, bool battery,
        CameraQualitySample previous, CameraQualitySample sameModel, string? initial = null, bool smooth = false)
    {
        _battery = battery;
        Smooth = smooth;
        // 4、5 是旧版试过的档位。只允许实测过它的镜头沿用，不推广给同型号的其他设备。
        if (sameModel.Tier is "4" or "5") sameModel = default;
        _target = Math.Max(previous.Area, sameModel.Area);
        var tiers = new List<string>();
        if (previous.Area >= CameraQualitySample.Hd) tiers.Add(previous.Tier);
        if (sameModel.Area >= CameraQualitySample.Hd) tiers.Add(sameModel.Tier);

        // MISS 对 C200 / C300 的高清请求使用 3。其他老机仍从档案首档开始，
        // 实测低清时才尝试通用高清档。门锁、电池机不盲试档案外的档位。
        var recommended = profile is { Length: > 0 } ? profile : Standard;
        if (model is "chuangmi.camera.046c04" or "chuangmi.camera.72ac1") recommended = Standard;
        tiers.Add(recommended[0]);
        if (!battery) tiers.AddRange(recommended[0] == "1" ? ["2", "3"] : ["3", "2"]);
        tiers.AddRange(recommended);
        _tiers = tiers.Distinct(StringComparer.Ordinal).Take(battery ? 3 : tiers.Count).ToArray();
        Current = initial ?? _tiers[0];
        // 旧记录可能把流畅档的 720p 当成上限。延时恢复必须真正请求高清。
        var known = sameModel.Area > previous.Area ? sameModel : previous;
        _retryTier = known.Area >= CameraQualitySample.Hd && (known.Area >= 2_000_000 || known.Tier is not ("1" or "0"))
            ? known.Tier : recommended[0] == "1" ? "2" : recommended[0];

        if (smooth)
        {
            // 流畅档一律从档案里最低的那一档起：1 是多数机型的子码流，
            // 只有 0 的机型交给摄像机自己定（也是子码流）。不按历史最佳起，用户要的是先出画。
            Current = Low(recommended);
            Settled = true;
        }
    }

    /// <summary>机型档案里最省流的一档：优先显式的子码流 1，其次让摄像机自定的 0。</summary>
    internal static string Low(string[]? recommended)
    {
        var tiers = recommended is { Length: > 0 } ? recommended : Standard;
        if (tiers.Contains("1")) return "1";
        if (tiers.Contains("0")) return "0";
        return tiers[^1];
    }

    // 裁掉几行坏像素不应算作掉档。
    private bool BelowTarget(long area) => area < CameraQualitySample.Hd || area < _target * 0.95;

    /// <returns>当前 HTTP 播放连接需要按新登记的来源重开。</returns>
    internal bool Observe(int revision, int width, int height, long now, bool timedOut, Func<string, bool> register)
    {
        // 用户要的是流畅：不择优、不往高清爬，只如实记下这一档的画面尺寸。
        if (Smooth)
        {
            var smoothSample = new CameraQualitySample(Current, width, height);
            if (smoothSample.Area > Best.Area) Best = smoothSample;
            return false;
        }
        // 另一个窗口已换档，旧连接的帧不能记在新档位上。
        if (revision != Revision) return true;
        var sample = new CameraQualitySample(Current, width, height);
        if (sample.Area > Best.Area || (_retrying && sample.Area > 0 && sample.Area == Best.Area)) Best = sample;

        if (Settled)
        {
            if (sample.Area == 0) return false;
            if (!BelowTarget(sample.Area) && sample.Area >= Best.Area * 0.95)
            {
                RetryAt = 0;
                return false;
            }
            ScheduleRetry(now);
            if (RetryAt == 0 || now < RetryAt) return false;

            RetryAt = 0;
            _retries++;
            // 即使档位相同也要向画面源重新登记，才能脱离仍在推低清的旧会话。
            var tier = Best.Area >= 2_000_000 && Best.Area >= _target ? Best.Tier : _retryTier;
            if (!Switch(tier, register))
            {
                ScheduleRetry(now);
                return false;
            }
            _retrying = true;
            Settled = false;
            return true;
        }

        _tried.Add(Current);
        var tryHd = !_battery && (sample.Area < 2_000_000 || Current is "1" or "0" && sample.Area <= 1920L * 1088);
        if (!timedOut && !_retrying && (BelowTarget(sample.Area) || tryHd))
        {
            foreach (var tier in _tiers)
            {
                if (_tried.Contains(tier)) continue;
                // 已经有 720p 时只补试高清，避免继续切到流畅档。
                if (Best.Area >= CameraQualitySample.Hd && tier is "1" or "0" && tier != _retryTier) continue;
                if (Switch(tier, register)) return true;
                break; // 登记失败保留现有连接，不能把未应用的档位当成当前档。
            }
        }
        return Finish(now, register);
    }

    private bool Finish(long now, Func<string, bool> register)
    {
        Settled = true;
        _retrying = false;
        if (BelowTarget(Best.Area)) ScheduleRetry(now);
        // 更新登记不会让已连接的 HTTP 消费者自动换流，切回实测最佳档后也要通知解码器重开。
        return Best.Area > 0 && Best.Tier != Current && Switch(Best.Tier, register);
    }

    private bool Switch(string tier, Func<string, bool> register)
    {
        if (!register(tier)) return false;
        Current = tier;
        Revision++;
        return true;
    }

    private void ScheduleRetry(long now)
    {
        if (!_battery && RetryAt == 0 && _retries < RetryDelays.Length)
            RetryAt = now + RetryDelays[_retries];
    }
}
