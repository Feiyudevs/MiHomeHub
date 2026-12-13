// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.Models;

/// <summary>
/// 燃气 / 电热水器首屏的常用控制（按设备规格解析）：目标水温与洗浴模式。
/// 这两项以前只躺在「高级设置」的下拉里，用户每次想调水温都要先翻一层。
/// 目标温度放在 water-heater 服务里，量程各型号不同（35–65、30–60…），不能写死。
/// </summary>
public sealed class WaterHeaterControlSchema
{
    public bool Valid => HasTargetTemp || HasModes;

    /// <summary>目标水温：siid / piid 与量程。</summary>
    public bool HasTargetTemp { get; set; }
    public int TempSiid { get; set; }
    public int TempPiid { get; set; }
    public double TempMin { get; set; } = 35;
    public double TempMax { get; set; } = 60;
    public double TempStep { get; set; } = 1;

    /// <summary>洗浴模式（自定义 / AI 控温 / 儿童洗 / 厨房用…），按规格值表铺分段按钮。</summary>
    public bool HasModes => ModePiid > 0 && Modes.Count > 0;
    public int ModeSiid { get; set; }
    public int ModePiid { get; set; }
    public List<AcOptionItem> Modes { get; } = new();

    /// <summary>洗浴模式超过 4 档时一行放不下（燃气热水器常见 6 档），界面上改成下拉。</summary>
    public bool ModeUsePicker => Modes.Count > 4;

    /// <summary>4 档以内仍用分段按钮，点一下就能切。</summary>
    public bool ModeUseButtons => Modes.Count <= 4;

    /// <summary>下拉项（OptionPicker 只要 Label + Value，与分段按钮共用同一份值）。</summary>
    public List<OptionItem> PickerOptions { get; } = new();
}
