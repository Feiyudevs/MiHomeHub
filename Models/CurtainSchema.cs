// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>
/// 一台电机（总控 / 左帘 / 右帘 / 前帘 / 后帘 / 布帘 / 纱帘）的可动画状态。
/// 单机窗帘用 <see cref="MijiaDevice"/> 自己实现；多电机窗帘每个分控一条
/// <see cref="CurtainChannel"/>，动画与停稳逻辑共用同一套接口。
/// </summary>
public interface ICurtainMotorState
{
    /// <summary>动画与停稳记录的键：单机是 did，多电机是 did#通道，互不打断。</summary>
    string MotorKey { get; }

    double CurtainPosition { get; set; }
    int CurtainMotion { get; set; }
    bool CurtainPositionInitialized { get; set; }
    double CurtainTarget { get; set; }
    double CurtainTravelSeconds { get; }

    long CurtainHoldUntilMs { get; set; }
    int CurtainHoldTarget { get; set; }
    double CurtainHoldBase { get; set; }
    bool CurtainHoldPaused { get; set; }

    bool IsOn { get; set; }
}

/// <summary>服务描述里的方向：左右分控、前后双排、布帘纱帘都靠它区分。</summary>
public enum CurtainChannelKind
{
    None,
    Main,
    Left,
    Right,
    Front,
    Rear,
    Drape,
    Lace
}

/// <summary>
/// 多电机窗帘的一个分控电机：米家标准里左右分控 / 布帘纱帘是「总控 + 两个分控」
/// 三个 curtain 服务，靠服务描述区分；厂商也可能前后双排用同样的三服务写法。
/// 位置、动画、停稳都按通道各记一份，点左帘不会把右帘的画面也拖走。
/// </summary>
public sealed partial class CurtainChannel : ObservableObject, ICurtainMotorState
{
    /// <summary>通道键（left / right / front / rear / drape / lace / main / ch2）：同一台设备内唯一。</summary>
    public required string Key { get; init; }

    /// <summary>通道名：左帘 / 右帘 / 前帘 / 后帘 / 布帘 / 纱帘 / 总控。</summary>
    public required string Label { get; init; }

    public required CurtainChannelKind Kind { get; init; }

    /// <summary>所属服务 siid。</summary>
    public int Siid { get; init; }

    /// <summary>是否是总控服务：有总控时整体按键只发总控，分控行单独控制。</summary>
    public bool IsPrimary { get; init; }

    /// <summary>归属设备：动画节奏取设备自己的时长，状态变化回推整机聚合。</summary>
    public MijiaDevice Owner { get; init; } = null!;

    // ===== 电机指令 =====
    public int MotorSiid { get; init; }
    public int MotorPiid { get; init; }
    public int OpenValue { get; init; } = 1;
    public int CloseValue { get; init; } = 2;
    public int PauseValue { get; init; }
    public bool HasMotor { get; init; }

    // ===== 位置 / 设定位置 =====
    public int PositionSiid { get; init; }
    public int PositionPiid { get; init; }
    public bool HasPosition { get; init; }

    public int TargetSiid { get; init; }
    public int TargetPiid { get; init; }
    public bool HasTarget { get; init; }
    public double TargetMin { get; init; }
    public double TargetMax { get; init; } = 100;

    [ObservableProperty] private double _curtainPosition;
    [ObservableProperty] private int _curtainMotion;
    [ObservableProperty] private double _curtainTarget;
    [ObservableProperty] private bool _isOn;

    public bool PositionInitialized { get; set; }
    public long HoldUntilMs { get; set; }
    public int HoldTarget { get; set; }
    public double HoldBase { get; set; }
    public bool HoldPaused { get; set; }

    // 动画面板沿用 PositionInitialized / Hold* 这套短名，动画与停稳走接口上的统一名；
    // 两边指的是同一份状态，用显式实现接上，避免同一个字段存在两套真值。
    bool ICurtainMotorState.CurtainPositionInitialized
    {
        get => PositionInitialized;
        set => PositionInitialized = value;
    }

    long ICurtainMotorState.CurtainHoldUntilMs
    {
        get => HoldUntilMs;
        set => HoldUntilMs = value;
    }

    int ICurtainMotorState.CurtainHoldTarget
    {
        get => HoldTarget;
        set => HoldTarget = value;
    }

    double ICurtainMotorState.CurtainHoldBase
    {
        get => HoldBase;
        set => HoldBase = value;
    }

    bool ICurtainMotorState.CurtainHoldPaused
    {
        get => HoldPaused;
        set => HoldPaused = value;
    }

    public string MotorKey => $"{Owner.TargetDid}#{Key}";
    public double CurtainTravelSeconds => Owner.CurtainTravelSeconds;

    /// <summary>滑杆标题：「左帘位置」「布帘位置」。</summary>
    public string HeaderText => $"{Label}位置";

    /// <summary>当前开合度读数，用于通道标题右侧。</summary>
    public string PositionText => $"{CurtainPosition:0}%";

    /// <summary>通道自己的状态文案：打开中 / 关闭中 / 已暂停 / 已打开 / 已关闭 / 半开。</summary>
    public string StateText => CurtainMotion switch
    {
        1 => "打开中",
        2 => "关闭中",
        3 => "已暂停",
        _ => CurtainPosition >= 99 ? "已打开"
            : CurtainPosition <= MijiaDevice.CurtainClosedMaxPosition ? "已关闭" : "半开",
    };

    public string OpenLabel => $"打开{Label}";
    public string PauseLabel => $"停止{Label}";
    public string CloseLabel => $"关闭{Label}";

    public bool CanSetPosition => HasTarget && TargetSiid > 0 && TargetPiid > 0;

    public string FormatPosition(int? value) => value is { } v ? $"{v}%" : "--";

    partial void OnCurtainPositionChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(StateText));
        IsOn = value > MijiaDevice.CurtainClosedMaxPosition;
        Owner.NotifyCurtainChannelChanged(this);
    }

    partial void OnCurtainMotionChanged(int value) => OnPropertyChanged(nameof(StateText));

    partial void OnCurtainTargetChanged(double value) => Owner.RaiseCurtainChannelTargetEdited(this);
}

/// <summary>
/// 主位置之外还要一起读 / 一起写的一路位置属性（siid / piid 与量程）。
/// 易慧家这类系统窗把每扇窗的 current-position-a / target-position-a 放在各自的参数服务里，
/// 整窗的开度要几路一起写、读数取平均。
/// </summary>
public sealed class CurtainPositionRef
{
    public int Siid { get; init; }
    public int Piid { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = 100;
}

/// <summary>
/// 窗帘电机的控制参数（按设备规格解析）：电机指令、当前位置与设定位置的真实 siid/piid 与开合值。
/// 各型号布局差别很大——米家 1S 一类把 motor-control 放在 curtain 服务的 2/2、
/// 当前位置放在 2/6，平头熊 crus6 则是 2/1 与 2/3；以前写死 2/1、2/3 会把指令写到
/// 只读的 fault 上，云端直接拒收，界面看起来就是「怎么点都不动」。
///
/// 多电机窗帘（左右分控 / 前后双排 / 布帘纱帘）在标准里是三个 curtain 服务：
/// 一个总控 + 两个分控。这里除了保留单机字段（总控优先），还带一份分控清单；
/// 分控的电机、位置、设定位置都按各自服务解析。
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

    /// <summary>
    /// 主设定位置之外还要一起写的几路 target-position：易慧家这类系统窗一机带一两扇窗，
    /// 开度分别写在 param-set-a / param-set-b 里，拖一次滑条要几路一起下发。
    /// </summary>
    public List<CurtainPositionRef> ExtraTargets { get; } = new();

    /// <summary>主位置之外还要一起读的几路 current-position，整机开度取它们的平均值。</summary>
    public List<CurtainPositionRef> ExtraPositions { get; } = new();

    /// <summary>所有要一起写的设定位置（主设定位置在前）。</summary>
    public IEnumerable<CurtainPositionRef> TargetRefs
    {
        get
        {
            if (HasTarget && TargetSiid > 0 && TargetPiid > 0)
                yield return new CurtainPositionRef
                {
                    Siid = TargetSiid, Piid = TargetPiid, Min = TargetMin, Max = TargetMax
                };
            foreach (var t in ExtraTargets) yield return t;
        }
    }

    /// <summary>所有要一起读的当前位置（主位置在前）。</summary>
    public IEnumerable<CurtainPositionRef> PositionRefs
    {
        get
        {
            if (HasPosition && PositionSiid > 0 && PositionPiid > 0)
                yield return new CurtainPositionRef { Siid = PositionSiid, Piid = PositionPiid };
            foreach (var p in ExtraPositions) yield return p;
        }
    }

    /// <summary>分控电机（含总控）。单机窗帘为空。</summary>
    public List<CurtainChannel> Channels { get; } = new();

    /// <summary>多电机窗帘：至少两个分控电机。</summary>
    public bool IsMultiMotor => Channels.Count > 1;

    /// <summary>有总控服务：整体按钮只发总控，两个分控各自单独控。</summary>
    public bool HasPrimary => Channels.Any(c => c.IsPrimary);

    /// <summary>面板上要逐条铺出来的分控：有总控时不含总控，没有总控时两条都要铺。</summary>
    public IReadOnlyList<CurtainChannel> SubChannels =>
        HasPrimary ? Channels.Where(c => !c.IsPrimary).ToList() : Channels;

    // ===== 通道名识别 =====

    /// <summary>从服务描述 / 服务名 / 属性名里认方向；认不出返回 None。</summary>
    public static CurtainChannelKind Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return CurtainChannelKind.None;
        var t = text.ToLowerInvariant();
        if (t.Contains("left") || t.Contains("左")) return CurtainChannelKind.Left;
        if (t.Contains("right") || t.Contains("右")) return CurtainChannelKind.Right;
        if (t.Contains("front") || t.Contains("前")) return CurtainChannelKind.Front;
        if (t.Contains("rear") || t.Contains("back") || t.Contains("后")) return CurtainChannelKind.Rear;
        if (t.Contains("drape") || t.Contains("布")) return CurtainChannelKind.Drape;
        if (t.Contains("lace") || t.Contains("sheer") || t.Contains("纱")) return CurtainChannelKind.Lace;
        if (t.Contains("total") || t.Contains("main") || t.Contains("总控")) return CurtainChannelKind.Main;
        return CurtainChannelKind.None;
    }

    public static string LabelOf(CurtainChannelKind kind, int index) => kind switch
    {
        CurtainChannelKind.Main => "总控",
        CurtainChannelKind.Left => "左帘",
        CurtainChannelKind.Right => "右帘",
        CurtainChannelKind.Front => "前帘",
        CurtainChannelKind.Rear => "后帘",
        CurtainChannelKind.Drape => "布帘",
        CurtainChannelKind.Lace => "纱帘",
        _ => index == 0 ? "窗帘" : $"第{index + 1}帘",
    };

    public static string KeyOf(CurtainChannelKind kind, int index) => kind switch
    {
        CurtainChannelKind.Main => "main",
        CurtainChannelKind.Left => "left",
        CurtainChannelKind.Right => "right",
        CurtainChannelKind.Front => "front",
        CurtainChannelKind.Rear => "rear",
        CurtainChannelKind.Drape => "drape",
        CurtainChannelKind.Lace => "lace",
        _ => $"ch{index + 1}",
    };
}
