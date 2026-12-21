// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Models;

/// <summary>一件耗材的剩余寿命（0–100）：扫地机的滤芯 / 刷头这类按标称寿命折算。</summary>
public sealed record DeviceConsumable(string Name, int Percent);

/// <summary>
/// 官方 App 的三种清洁模式：边扫边拖 / 拖地 / 扫地。
/// <para>
/// 协议里其实没有「模式」这个字段，它由吸力档与水量档组合而成：
/// 关水＝扫地、吸力关闭（105 仅拖地）＝拖地，其余算边扫边拖。
/// 所以界面切模式时只改这两条原始档位，读回来也按同一套规则反推，不做本地记忆。
/// </para>
/// </summary>
public static class VacuumCleanModes
{
    public const int SweepMop = 0;
    public const int Mop = 1;
    public const int Sweep = 2;

    /// <summary>吸力「关（仅拖地）」的原始码：切到拖地时就是它。</summary>
    public const int FanMopOnly = 105;

    /// <summary>水量「关水」的原始码：切到扫地时就是它。</summary>
    public const int WaterOff = 200;

    /// <summary>标准吸力 / 中等水量：从拖地或扫地切回来时补的默认档。</summary>
    public const int FanStandard = 102;
    public const int WaterMedium = 202;

    /// <summary>按真机档位反推模式：关水优先判扫地，其次吸力关闭判拖地。</summary>
    public static int FromLevels(int fan, int water) =>
        water == WaterOff ? Sweep : fan == FanMopOnly ? Mop : SweepMop;
}

/// <summary>
/// 扫地机的可调项：哪几行出现由设备回包决定（吸力 / 水量 / 拖布 / 勿扰），
/// 不支持的项整行不占位——不做「看起来能点、点了没反应」的假控件。
/// <para>
/// 选项值就是石头协议的原始档位码（101 安静 … / 200 关 … / 300 标准 …）：
/// 不做跨档归一化，读回来什么码就按同一个码下发，少一层可能出错的翻译。
/// </para>
/// </summary>
public sealed class VacuumControlSchema
{
    public bool HasFan { get; init; }
    public bool HasWater { get; init; }
    public bool HasMop { get; init; }
    public bool HasDnd { get; init; }

    /// <summary>至少有一项档位可调；全都没有时整块控制区不出现（老机型只留四个动作）。</summary>
    public bool HasOptions => HasFan || HasWater || HasMop;

    public IReadOnlyList<OptionItem> FanOptions { get; init; } = Array.Empty<OptionItem>();
    public IReadOnlyList<OptionItem> WaterOptions { get; init; } = Array.Empty<OptionItem>();
    public IReadOnlyList<OptionItem> MopOptions { get; init; } = Array.Empty<OptionItem>();

    /// <summary>按设备能力挑行：只给出真正可读可写的那几档。</summary>
    public static VacuumControlSchema Create(bool hasFan, bool hasWater, bool hasMop, bool hasDnd) => new()
    {
        HasFan = hasFan,
        HasWater = hasWater,
        HasMop = hasMop,
        HasDnd = hasDnd,
        // 石头 VacuumModes：只列日常四档。105「关（仅拖地）」不给选——
        // 那是「拖地」模式内部用的档位，摆在边扫边拖里只会自相矛盾
        FanOptions = hasFan ? Build((101, "安静"), (102, "标准"), (103, "强力"), (104, "最大")) : Array.Empty<OptionItem>(),
        // 石头 WaterModes：200 关水，201 / 202 / 203 三档水量
        WaterOptions = hasWater ? Build((200, "关水"), (201, "低"), (202, "中"), (203, "高")) : Array.Empty<OptionItem>(),
        // 石头 CleanRoutes：只列常见四种，设备不接受的档位会直接回错误，界面照实报
        MopOptions = hasMop ? Build((300, "标准"), (301, "深度"), (303, "深度+"), (304, "快速")) : Array.Empty<OptionItem>(),
    };

    private static IReadOnlyList<OptionItem> Build(params (int Value, string Label)[] items) =>
        items.Select(item => new OptionItem { Value = item.Value, Label = item.Label }).ToList();

    /// <summary>档位原始码 → 界面文字；认不出的码原样显示，不猜。</summary>
    public static string LabelOf(IReadOnlyList<OptionItem> options, int value) =>
        options.FirstOrDefault(o => o.Value is int code && code == value)?.Label ?? value.ToString();
}
