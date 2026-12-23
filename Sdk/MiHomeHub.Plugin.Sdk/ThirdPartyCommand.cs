// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Plugin.Sdk;

/// <summary>标准化的设备动作；插件内部翻译成品牌自己的报文。</summary>
public enum ThirdPartyCommandKind
{
    Power,
    Mode,
    TargetTemp,
    FanLevel,

    /// <summary>空调扩展位：节能 / 强劲 / 睡眠 / 随身感（值 1 开、0 关）。</summary>
    AcEco,
    AcTurbo,
    AcSleep,
    AcFollowMe,

    /// <summary>启动 / 暂停（洗衣机、干衣机、扫地机开始清扫）：值 1 启动、0 暂停。</summary>
    Start,

    /// <summary>暂停（扫地机）：与 Start 的 0 分开，避免「暂停」被理解成关机。</summary>
    Pause,

    /// <summary>回充。</summary>
    Charge,

    /// <summary>找机（让设备响一声）。</summary>
    FindMe,

    /// <summary>扫地机吸力档：值是设备原始档位码。</summary>
    VacuumFan,

    /// <summary>扫地机水量档：值是设备原始档位码。</summary>
    VacuumWater,

    /// <summary>扫地机拖布模式：值是设备原始档位码。</summary>
    VacuumMop,

    /// <summary>扫地机勿扰：1 开启、0 关闭。</summary>
    VacuumDnd,

    /// <summary>扫地机清洁模式（0 边扫边拖 / 1 拖地 / 2 扫地），由插件翻译成吸力 + 水量。</summary>
    VacuumCleanMode,

    /// <summary>蒸烤箱开火：模式 + 温度 + 时长一次下发。</summary>
    Cook,

    /// <summary>洗衣机 / 干衣机面板上先选好的参数（程序号 / 水温或干衣强度 / 脱水或干燥度 / 水位）。</summary>
    ApplianceProgram,
    ApplianceParam1,
    ApplianceParam2,
    ApplianceWaterLevel,

    /// <summary>洗衣机 / 干衣机按自定义参数启动：<see cref="ThirdPartyCommand.Mode"/> 程序号、Temperature 水温、Minutes 脱水。</summary>
    StartParams,
}

/// <summary>一条写指令；值统一用 double，布尔按 0/1 解释。</summary>
public readonly record struct ThirdPartyCommand(
    ThirdPartyCommandKind Kind,
    double Value,
    int? Mode = null,
    int? Temperature = null,
    int? Minutes = null);