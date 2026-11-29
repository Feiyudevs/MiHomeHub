// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 桌面组件的统一尺寸标准（唯一出处）。
///
/// 只统**宽度**：设备 / 媒体 / 空调 / 监控分区与数据大卡一律
/// <see cref="BigWidth"/> = 400 DIP，空气小卡 = (400 − 12) / 2 = 194 DIP，
/// 两张小卡并排、中间留一个卡间距，正好与外框同宽。高度不进标准，按各自内容决定
/// （设备按行、媒体/空调按内容、监控按 16:9、数据大卡按 2:1）。
///
/// 宽度不再支持手动拉伸：分区窗、数据卡都锁死在这一档，避免桌面上出现 300 / 320 / 400 混排。
/// 改这里的数字前先确认每一档内容都还放得下（小卡内距、数据卡版式都按这些值算）。
/// </summary>
public static class DesktopCardSize
{
    /// <summary>卡片之间的间距（DIP），与 <c>DesktopHost.GroupGapDip</c> 同值。</summary>
    public const double Gap = 12;

    /// <summary>大卡统一宽度（DIP）：设备 / 媒体 / 空调 / 监控 / 数据大卡。</summary>
    public const double BigWidth = 400;

    /// <summary>数据大卡默认高度（DIP，2:1）。高度可手动加高，下限就是这一档。</summary>
    public const double BigHeight = 200;

    /// <summary>
    /// 空气小卡宽度（DIP）：(400 − 12) / 2 = 194。
    /// 两张并排 194 + 12 + 194 = 400，与大卡左右边缘严丝合缝。
    /// </summary>
    public const double SmallWidth = (BigWidth - Gap) / 2;

    /// <summary>空气小卡高度（DIP）：数据大卡的一半，只读当前读数。</summary>
    public const double SmallHeight = 100;

    /// <summary>监控分区首次落位时的高度估算（DIP）：400 宽 → 画面 376 × 211 + 身份行 + 内距。</summary>
    public const double CameraSpotHeight = 280;

    /// <summary>空调分区首次落位时的高度估算（DIP）：身份行 + 温度环 + 模式 + 风速。</summary>
    public const double AcSpotHeight = 340;
}
