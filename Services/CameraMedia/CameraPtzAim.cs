// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 把云台转到指定角度：先用 operation 6 读当前角度，再按方向一步一步走，
/// 每走一小串就重新读角度纠偏，直到两个轴都落到容差内。
/// 实测 xiaomi.camera.069a03 不认 operation 13 的绝对定位，但认 1–4 的步进与 6 的角度回传，
/// 所以这里做的是闭环步进；步长从实际位移里学，换型号也能收敛。
/// </summary>
public static class CameraPtzAim
{
    private const double PanTolerance = 1.25;
    private const double TiltTolerance = 2.8;

    /// <summary>转到目标角度；成功返回 null，失败返回原因。<paramref name="source"/> 是画面源里正在播的流名。</summary>
    public static async Task<string?> MoveToAsync(
        string source, double targetAngle, double targetElevation,
        Action<double, double>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(source)) return "没有摄像头";

        var (first, error) = await CameraGo2Rtc.ReadPtzPositionAsync(source, 800, ct).ConfigureAwait(false);
        if (first == null) return error ?? "读取云台角度失败";
        var pos = first.Value;
        progress?.Invoke(pos.Angle, pos.Elevation);

        // 实测步长：左右每步约 2°，上下每步约 11°；跑偏了按实测位移重新校准
        var panStep = 2.04;
        var tiltStep = 11.0;
        var stuck = 0;

        for (var round = 0; round < 60; round++)
        {
            ct.ThrowIfCancellationRequested();
            var dAngle = targetAngle - pos.Angle;
            var dElevation = targetElevation - pos.Elevation;
            if (Math.Abs(dAngle) <= PanTolerance && Math.Abs(dElevation) <= TiltTolerance) return null;

            // 左（1）角度变大、右（2）角度变小；上（3）仰角变大、下（4）仰角变小
            var movePan = Math.Abs(dAngle) > PanTolerance;
            var op = movePan
                ? (dAngle > 0 ? 1 : 2)
                : (dElevation > 0 ? 3 : 4);
            var delta = Math.Abs(movePan ? dAngle : dElevation);
            var step = movePan ? panStep : tiltStep;

            // 一次最多连走 4 步（和按住方向键一个节奏），之后必须重新读角度
            var steps = Math.Clamp((int)Math.Round(delta / Math.Max(step, 0.5)), 1, 4);
            var before = pos;

            for (var i = 0; i < steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                var moveError = await CameraGo2Rtc.MoveAsync(source, op, ct).ConfigureAwait(false);
                if (moveError != null) return moveError;
                if (i + 1 < steps) await Task.Delay(420, ct).ConfigureAwait(false);
            }

            // 等电机走稳再读；读不到就原样把失败原因交出去
            await Task.Delay(650 + (steps - 1) * 300, ct).ConfigureAwait(false);
            var (next, readError) = await CameraGo2Rtc.ReadPtzPositionAsync(source, 800, ct).ConfigureAwait(false);
            if (next == null) return readError ?? "读取云台角度失败";
            pos = next.Value;
            progress?.Invoke(pos.Angle, pos.Elevation);

            if (movePan)
            {
                var moved = Math.Abs(pos.Angle - before.Angle);
                if (moved > 0.3) { panStep = moved / steps; stuck = 0; }
                else stuck++;
            }
            else
            {
                var moved = Math.Abs(pos.Elevation - before.Elevation);
                if (moved > 0.3) { tiltStep = moved / steps; stuck = 0; }
                else stuck++;
            }

            if (stuck >= 3) return "云台转不动了";
        }

        return "云台没能转到目标角度";
    }
}