// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>
/// 灯具的控制参数（按设备规格解析）：亮度 / 色温真实的下发 siid-piid 与值域，
/// 外加「拨回可调色温」用的预设 mode 值。
/// 色温量程各型号差别很大（2700–6500、3000–6500、3000–6400、灯组 1700–7000），
/// 以前写死 2700–6500，把端点值发给量程更窄的灯时云端按越界拒收，灯就一动不动。
/// </summary>
public sealed class LightControlSchema
{
    /// <summary>亮度：siid / piid 与值域（多数灯是 light 服务的 2/2、1–100）。</summary>
    public int BrightSiid { get; set; } = 2;
    public int BrightPiid { get; set; } = 2;
    public bool HasBrightness { get; set; }
    public double BrightMin { get; set; } = 1;
    public double BrightMax { get; set; } = 100;
    public double BrightStep { get; set; } = 1;

    /// <summary>色温：siid / piid 与值域（单位 K）。没有这条属性（只有彩光的灯）时为 false。</summary>
    public int CtSiid { get; set; } = 2;
    public int CtPiid { get; set; } = 3;
    public bool HasColorTemp { get; set; }
    public double CtMin { get; set; } = 2700;
    public double CtMax { get; set; } = 6500;
    public double CtStep { get; set; } = 1;

    /// <summary>规格里是否明确给了色温上下限。没给时 CtMin/CtMax 只是 2700/6500 的兜底，不能拿来卡用户范围。</summary>
    public bool HasColorTempRange { get; set; }

    /// <summary>预设场景 mode（light 服务里可写的那条）。</summary>
    public int ModeSiid { get; set; }
    public int ModePiid { get; set; }

    /// <summary>「回到可调色温」对应的 mode 值：色温模式 / 空场景 / 无模式 / 正常模式。
    /// -1 表示该型号枚举里没有这样一档（或规格没给出），拖色温时不做拨回。</summary>
    public int ResetModeValue { get; set; } = -1;

    /// <summary>
    /// 灯具服务里所有可写的枚举项（模式、光效/律动、场景…）。
    /// 详情页的灯光面板按这些值表直接铺分段按钮，不再只把 mode 藏在「高级设置」里。
    /// </summary>
    public List<LightChoiceGroup> Choices { get; } = new();

    public bool HasChoices => Choices.Count > 0;

    public bool Valid => HasBrightness || HasColorTemp;
}

/// <summary>灯具面板里的一组枚举选项（例如「模式」：阅读 / 影院 / 夜灯）。</summary>
public sealed class LightChoiceGroup : ObservableObject
{
    public required int Siid { get; init; }
    public required int Piid { get; init; }
    public required string Title { get; init; }
    public ObservableCollection<LightChoiceOption> Options { get; } = new();

    /// <summary>选项超过 4 档时一行放不下（光效常见七八档），界面上改成下拉。</summary>
    public bool UsePicker => Options.Count > 4;

    /// <summary>下拉项：Value 直接用选项本身，选中后与分段按钮走同一条命令。</summary>
    public List<OptionItem> PickerOptions { get; } = new();

    /// <summary>当前选中的那一项，给下拉当显示值；选项选中态一变就重算。</summary>
    public object? SelectedValue => Options.FirstOrDefault(o => o.IsSelected);

    /// <summary>某一项的选中态变了（本地点选或设备回读），通知下拉刷新显示值。</summary>
    public void RaiseSelectionChanged() => OnPropertyChanged(nameof(SelectedValue));
}

/// <summary>灯具枚举项的一档；选中态跟着设备回读值走。</summary>
public sealed partial class LightChoiceOption : ObservableObject
{
    public required int Value { get; init; }
    public required string Label { get; init; }
    public required LightChoiceGroup Group { get; init; }

    [ObservableProperty] private bool _isSelected;
}

