// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 窗帘电机的控制参数（按设备规格解析）：电机指令、当前位置与设定位置的真实 siid/piid 与开合值。
/// 各型号布局差别很大——米家 1S 一类把 motor-control 放在 curtain 服务的 2/2、
/// 当前位置放在 2/6，平头熊 crus6 则是 2/1 与 2/3；以前写死 2/1、2/3 会把指令写到
/// 只读的 fault 上，云端直接拒收，界面看起来就是「怎么点都不动」。
/// </summary>
public sealed class CurtainControlSchema
{
    /// <summary>电机指令（motor-control）：siid / piid 与开、关、停三个取值。</summary>
    public int MotorSiid { get; set; } = 2;
    public int MotorPiid { get; set; } = 1;
    public int OpenValue { get; set; } = 1;
    public int CloseValue { get; set; } = 2;
    public int PauseValue { get; set; }

    /// <summary>当前位置：siid / piid；规格里没有位置属性时为 false。</summary>
    public int PositionSiid { get; set; } = 2;
    public int PositionPiid { get; set; } = 3;
    public bool HasPosition { get; set; }

    /// <summary>设定位置（target-position，可写）：写到几，电机就走到几；没有这项能力时为 false。</summary>
    public int TargetSiid { get; set; } = 2;
    public int TargetPiid { get; set; } = 2;
    public bool HasTarget { get; set; }
    public double TargetMin { get; set; }
    public double TargetMax { get; set; } = 100;

    /// <summary>规格里确实解析到了 motor-control，可以按这份布局下发。</summary>
    public bool HasMotor { get; set; }
}
