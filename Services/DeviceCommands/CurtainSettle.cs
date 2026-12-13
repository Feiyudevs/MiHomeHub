// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Models;

namespace MiHomeHub.Services.DeviceCommands;

/// <summary>
/// 窗帘「等停稳」的口径：云端的 current-position 只在电机停止后才上报，
/// 运动过程中读回来的还是出发前的位置。下发指令后先记住目标与出发位置：
/// 回读等于出发位置就继续等，读到目标或另一个停位才收口——否则设了 30% 的窗帘
/// 会在本地动画结束后被旧读数一把拽回 100%。
///
/// 抽成纯逻辑的原因和 <see cref="CurtainAnimator"/> 一样：这些判断错了只会表现为
/// 「滑杆跳一下 / 状态一直打开中」，不抛异常，只能靠注入时刻直接断言。
/// 多电机窗帘按通道各记一份（左帘、右帘、前帘、后帘互不干扰）。
/// </summary>
public static class CurtainSettle
{
    /// <summary>等一次停稳最长 60 秒：长轨道一般 20 秒内走完，超过就当这一拍的读数作数。</summary>
    public const long WindowMs = 60_000;

    /// <summary>
    /// 下发指令时挂起等待。<paramref name="paused"/> 为 true 表示用户按了暂停：
    /// 保留原来的出发位置，读到旧位置时继续显示「已暂停」而不是翻成打开中。
    /// </summary>
    public static void Arm(ICurtainMotorState motor, int target, bool paused, long now)
    {
        var moving = motor.CurtainHoldUntilMs > now;
        if (!paused || !moving) motor.CurtainHoldBase = motor.CurtainPosition;
        motor.CurtainHoldTarget = target;
        motor.CurtainHoldPaused = paused;
        motor.CurtainHoldUntilMs = now + WindowMs;
    }

    /// <summary>取消等待（下发失败、换指令）：之后的回读按真实停位处理。</summary>
    public static void Clear(ICurtainMotorState motor)
    {
        motor.CurtainHoldUntilMs = 0;
        motor.CurtainHoldPaused = false;
    }

    /// <summary>
    /// 位置一直读不回来时的兜底：等过头就把等待收掉、状态归零，
    /// 不让「打开中」一直挂着。有读数时走 <see cref="Apply"/>，那里能收口到真实停位。
    /// </summary>
    public static bool Expire(ICurtainMotorState motor, long now)
    {
        if (motor.CurtainHoldUntilMs == 0 || now < motor.CurtainHoldUntilMs) return false;
        Clear(motor);
        if (motor.CurtainMotion is 1 or 2 or 3)
        {
            motor.CurtainMotion = 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 回读一次位置并写回画面；返回是否改动了画面状态。
    /// 等待期内：读数仍是出发位置就保持「打开中 / 关闭中 / 已暂停」；
    /// 读到目标（±1）、读到别的停位、或等过头了，才收口成真实位置。
    /// <paramref name="syncTarget"/> 为 false 时不回填滑杆——用户正拖着滑杆，
    /// 一拍回读把旋钮拽走会直接改掉他要下发的目标。
    /// </summary>
    public static bool Apply(ICurtainMotorState motor, int position, long now, bool syncTarget = true)
    {
        var prev = motor.CurtainPosition;
        var changed = false;

        if (motor.CurtainHoldUntilMs > 0)
        {
            var reached = Math.Abs(position - motor.CurtainHoldTarget) <= 1;
            var leftStart = Math.Abs(position - motor.CurtainHoldBase) > 1;
            if (!reached && !leftStart && now < motor.CurtainHoldUntilMs)
            {
                // 还在路上：云端返回的是出发前的位置，画面停在目标上、文案保持运动中
                var motion = motor.CurtainHoldPaused
                    ? 3
                    : motor.CurtainHoldTarget >= motor.CurtainHoldBase ? 1 : 2;
                if (motor.CurtainMotion != motion)
                {
                    motor.CurtainMotion = motion;
                    changed = true;
                }
                return changed;
            }

            Clear(motor);
            motor.CurtainPositionInitialized = true;
            if (Math.Abs(position - prev) >= 0.5)
            {
                motor.CurtainPosition = position;
                changed = true;
            }
            motor.CurtainMotion = 0;
            if (syncTarget) motor.CurtainTarget = position;
            var opened = position > MijiaDevice.CurtainClosedMaxPosition;
            if (motor.IsOn != opened)
            {
                motor.IsOn = opened;
                changed = true;
            }
            return true;
        }

        motor.CurtainPositionInitialized = true;
        if (Math.Abs(position - prev) >= 1)
        {
            motor.CurtainPosition = position;
            motor.CurtainMotion = position > prev ? 1 : 2;
            changed = true;
        }
        else if (motor.CurtainMotion is 1 or 2)
        {
            motor.CurtainMotion = 0;
            changed = true;
        }
        if (syncTarget) motor.CurtainTarget = position;
        var isOpen = position > MijiaDevice.CurtainClosedMaxPosition;
        if (motor.IsOn != isOpen)
        {
            motor.IsOn = isOpen;
            changed = true;
        }
        return changed;
    }
}
