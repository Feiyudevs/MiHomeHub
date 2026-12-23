// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.Models;

/// <summary>
/// 电暖器 / 暖风机首屏的常用控制（标准 heater 服务）：目标温度加减与模式。
/// 以前只有高级设置里一条滑杆，温度没法直接加减；量程各型号不同（踢脚线 16–28℃），不能写死。
/// </summary>
public sealed class HeaterControlSchema
{
    public bool Valid => HasTargetTemp || HasModes;

    /// <summary>目标温度：siid / piid 与量程。</summary>
    public bool HasTargetTemp { get; set; }
    public int TempSiid { get; set; }
    public int TempPiid { get; set; }
    public double TempMin { get; set; } = 16;
    public double TempMax { get; set; } = 28;
    public double TempStep { get; set; } = 1;

    /// <summary>模式（恒温 / 低功率 / 高功率…），按规格值表铺分段按钮。</summary>
    public bool HasModes => ModePiid > 0 && Modes.Count > 0;
    public int ModeSiid { get; set; }
    public int ModePiid { get; set; }
    public List<AcOptionItem> Modes { get; } = new();

    /// <summary>模式超过 4 档时改用下拉。</summary>
    public bool ModeUsePicker => Modes.Count > 4;

    /// <summary>4 档以内仍用分段按钮，点一下就能切。</summary>
    public bool ModeUseButtons => Modes.Count is > 0 and <= 4;

    /// <summary>下拉项（OptionPicker 只要 Label + Value，与分段按钮共用同一份值）。</summary>
    public List<OptionItem> PickerOptions { get; } = new();

    /// <summary>首屏面板已经覆盖的属性：高级设置里不再重复一条滑杆 / 下拉。</summary>
    public bool Covers(SpecPropertyDef p) =>
        (HasTargetTemp && p.Siid == TempSiid && p.Piid == TempPiid) ||
        (HasModes && p.Siid == ModeSiid && p.Piid == ModePiid);
}