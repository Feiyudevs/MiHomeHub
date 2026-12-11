// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services.DeviceCommands;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 窗帘等停稳：云端 current-position 只在电机停止后上报，运动期间读到的还是出发前的位置。
/// 这些判断错了不抛异常，只会表现为「设了 30% 又被拽回 100%」或「一直显示打开中」，
/// 所以用注入时刻把各条分支钉住。
/// </summary>
public class CurtainSettleTests
{
    private static MijiaDevice Curtain(double position)
    {
        var d = new MijiaDevice
        {
            Did = "curtain.1",
            SpecType = "urn:miot-spec-v2:device:curtain:0000A00C:test:1",
            IsOnline = true,
        };
        d.ApplyLegacyDefaults();
        d.CurtainPosition = position;
        d.CurtainTarget = position;
        return d;
    }

    [Fact]
    public void Moving_KeepsLocalTargetUntilMotorStops()
    {
        var d = Curtain(100);
        CurtainSettle.Arm(d, target: 30, paused: false, now: 1000);
        d.CurtainPosition = 30;          // 本地动画已经走到目标
        d.CurtainMotion = 2;

        // 云端还是出发前的 100：画面停在 30，继续显示关闭中
        Assert.False(CurtainSettle.Apply(d, 100, 1100));
        Assert.Equal(30, d.CurtainPosition, 3);
        Assert.Equal(2, d.CurtainMotion);

        // 电机停稳，报回 30：收口
        Assert.True(CurtainSettle.Apply(d, 30, 12000));
        Assert.Equal(30, d.CurtainPosition, 3);
        Assert.Equal(0, d.CurtainMotion);
        Assert.Equal(30, d.CurtainTarget, 3);
        Assert.Equal(0, d.CurtainHoldUntilMs);
    }

    [Fact]
    public void Moving_AcceptsStopPositionOtherThanTarget()
    {
        var d = Curtain(100);
        CurtainSettle.Arm(d, target: 30, paused: false, now: 1000);
        d.CurtainPosition = 30;
        d.CurtainMotion = 2;

        // 机械误差 / 轨道阻力停在 27：不是出发位置，就当真实停位收口
        Assert.True(CurtainSettle.Apply(d, 27, 9000));
        Assert.Equal(27, d.CurtainPosition, 3);
        Assert.Equal(0, d.CurtainMotion);
        Assert.Equal(27, d.CurtainTarget, 3);
    }

    [Fact]
    public void Pause_KeepsPausedWhenCloudStillReportsStart()
    {
        var d = Curtain(100);
        CurtainSettle.Arm(d, target: 0, paused: false, now: 1000);
        d.CurtainPosition = 40;          // 关到一半按了暂停
        d.CurtainMotion = 3;
        CurtainSettle.Arm(d, target: 40, paused: true, now: 2000);

        // 旧读数 100 回来：仍然是已暂停，不能翻成关闭中
        Assert.False(CurtainSettle.Apply(d, 100, 2100));
        Assert.Equal(40, d.CurtainPosition, 3);
        Assert.Equal(3, d.CurtainMotion);

        // 停稳报回 41：收口到真实位置
        Assert.True(CurtainSettle.Apply(d, 41, 8000));
        Assert.Equal(41, d.CurtainPosition, 3);
        Assert.Equal(0, d.CurtainMotion);
    }

    [Fact]
    public void Timeout_SettlesToWhateverCloudReports()
    {
        var d = Curtain(100);
        CurtainSettle.Arm(d, target: 30, paused: false, now: 1000);
        d.CurtainPosition = 30;

        Assert.True(CurtainSettle.Apply(d, 100, 1000 + CurtainSettle.WindowMs + 1));
        Assert.Equal(100, d.CurtainPosition, 3);   // 指令没生效就如实回弹
        Assert.Equal(0, d.CurtainMotion);
        Assert.Equal(0, d.CurtainHoldUntilMs);
    }

    [Fact]
    public void NoHold_FollowsCloudReading()
    {
        var d = Curtain(100);

        Assert.True(CurtainSettle.Apply(d, 0, 1000));
        Assert.Equal(0, d.CurtainPosition, 3);
        Assert.Equal(2, d.CurtainMotion);          // 关闭中，下一拍停稳后归零
        Assert.False(d.IsOn);

        Assert.True(CurtainSettle.Apply(d, 0, 2000));
        Assert.Equal(0, d.CurtainMotion);
    }

    [Fact]
    public void Reading_DoesNotMoveSliderWhileUserDrags()
    {
        var d = Curtain(100);
        d.CurtainTarget = 60;                      // 用户拖到 60，防抖提交还没发出

        CurtainSettle.Apply(d, 100, 2000, syncTarget: false);

        Assert.Equal(60, d.CurtainTarget, 3);      // 一拍回读不能把旋钮拽回 100
    }

    [Fact]
    public void Expire_StopsHoldingWhenNoReadingArrives()
    {
        var d = Curtain(100);
        CurtainSettle.Arm(d, target: 30, paused: false, now: 1000);
        d.CurtainMotion = 2;

        Assert.True(CurtainSettle.Expire(d, 1000 + CurtainSettle.WindowMs + 1));
        Assert.Equal(0, d.CurtainMotion);
        Assert.Equal(0, d.CurtainHoldUntilMs);
        Assert.False(CurtainSettle.Expire(d, 99999));
    }
}
