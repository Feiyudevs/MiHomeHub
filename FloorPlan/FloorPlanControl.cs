// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 3D 视图里点控制器弹出的快捷面板要显示什么、能下发什么。
/// 由宿主按绑定的真机规格与当前状态拼好一帧推给网页，网页只负责按这份描述铺控件；
/// 换品类只改宿主这份描述，不在网页里按图标写死开关。
/// </summary>
public sealed class FloorPlanDeviceControl
{
    /// <summary>面板形态：light / ac / curtain / fan / airPurifier / bathHeater / waterHeater / airer / power / status。</summary>
    public string Kind { get; set; } = "power";

    /// <summary>点位是否绑定了真机；未绑定时网页只做本地演示，不下发。</summary>
    public bool Bound { get; set; }

    public bool Online { get; set; }

    /// <summary>电源开关当前态；null 表示这个品类不在这张面板上给总开关。</summary>
    public bool? Power { get; set; }

    /// <summary>总开关对应的设备属性坐标（0 表示不走属性 / 动作型开关），用于自定义面板时判重。</summary>
    public int PowerSiid { get; set; }
    public int PowerPiid { get; set; }

    /// <summary>滑杆（亮度、色温、无级风速…），按键值 = Key。</summary>
    public List<FloorPlanControlSlider>? Sliders { get; set; }

    /// <summary>步进器（空调温度、水温、取暖温度…），按键值 = Key。</summary>
    public List<FloorPlanControlSlider>? Steppers { get; set; }

    /// <summary>选项 Chip（模式、风速档位、档位…），按键值 = Key。</summary>
    public List<FloorPlanControlChips>? Chips { get; set; }

    /// <summary>多选功能键（浴霸的取暖 / 吹风 / 换气…），按键值 = Key。</summary>
    public List<FloorPlanControlFunction>? Functions { get; set; }

    /// <summary>一次性动作键（晾衣架升 / 停 / 降…），按键值 = Key。</summary>
    public List<FloorPlanControlAction>? Actions { get; set; }

    /// <summary>面板底部补一句说明（只读品类、离线提示等）。</summary>
    public string? StatusText { get; set; }
}

public sealed class FloorPlanControlSlider
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double Value { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Step { get; set; } = 1;
    public string? Unit { get; set; }

    /// <summary>对应设备规格里的属性坐标（0 表示不对应具体属性），用于自定义面板时判重。</summary>
    public int Siid { get; set; }
    public int Piid { get; set; }
}

public sealed class FloorPlanControlChips
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Value { get; set; }
    public List<FloorPlanControlOption> Options { get; set; } = new();

    /// <summary>对应设备规格里的属性坐标（0 表示不对应具体属性），用于自定义面板时判重。</summary>
    public int Siid { get; set; }
    public int Piid { get; set; }
}

public sealed class FloorPlanControlOption
{
    public int Value { get; set; }
    public string Label { get; set; } = "";
}

public sealed class FloorPlanControlFunction
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public bool On { get; set; }

    /// <summary>对应设备规格里的属性坐标（0 表示不对应具体属性），用于自定义面板时判重。</summary>
    public int Siid { get; set; }
    public int Piid { get; set; }
}

public sealed class FloorPlanControlAction
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
}