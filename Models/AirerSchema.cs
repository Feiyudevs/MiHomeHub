// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 晾衣架的升降控制（按设备规格解析）：motor-control 的 siid/piid 与升 / 降 / 停三个取值，
/// 外加可选的当前位置与设定高度。
/// 取值各型号顺序不同——hyd 是 0 暂停 / 1 上升 / 2 下降，杜亚是 0 升高 / 1 降低 / 2 暂停，
/// 写死 1 升 2 降会让其中一批型号的「下降」按钮把衣架升上去。
/// </summary>
public sealed class AirerControlSchema
{
    public bool Valid { get; set; }

    public int MotorSiid { get; set; }
    public int MotorPiid { get; set; }

    public int UpValue { get; set; } = 1;
    public int DownValue { get; set; } = 2;
    public int PauseValue { get; set; }

    /// <summary>当前位置是百分比（0–100）；只报「上限位 / 中间 / 下限位」三档的型号为 false。</summary>
    public bool HasPosition { get; set; }
    public int PositionSiid { get; set; }
    public int PositionPiid { get; set; }

    /// <summary>设定高度（target-position，可写）：写到几电机就走到几；没有这项能力时为 false。</summary>
    public bool HasTarget { get; set; }
    public int TargetSiid { get; set; }
    public int TargetPiid { get; set; }
    public double TargetMin { get; set; }
    public double TargetMax { get; set; } = 100;
}
