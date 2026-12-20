// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Models;

/// <summary>
/// 桌面组件的统一尺寸标准（唯一出处）。
///
/// 只统**宽度**：设备 / 媒体 / 空调 / 监控分区与数据大卡一律同一档，
/// 空气小卡 = (大卡宽 − 卡间距) / 2，两张小卡并排、中间留一个卡间距，正好与大卡同宽。
/// 高度不进标准，按各自内容决定（设备按行、媒体/空调按内容、监控按 16:9、数据大卡按 2:1）。
///
/// 这一档只是**默认宽**：桌面上四周都能拖，四条边与四个角各带对应的缩放光标，
/// 拖出来的尺寸自己记住（上下限见文件末尾那组 <c>Card/Compact</c> 常量），
/// 点「恢复默认大小」回到这一档，所以桌面上不会再出现被动过的 300 / 320 混排。
///
/// <para>
/// 默认宽 440：分区左右边框 2 + 内容区左右内距 24 之后剩 414，
/// 正好放得下两张最小宽 200 的设备卡并排（每张 207），
/// 所以设备分区默认宽度就能排两列，而不是永远只有一列。
/// </para>
/// </summary>
public static class DesktopCardSize
{
    /// <summary>卡片之间的间距（DIP），与 <c>DesktopHost.GroupGapDip</c> 同值。</summary>
    public const double Gap = 12;

    /// <summary>大卡默认宽度（DIP）：设备 / 媒体 / 空调 / 监控 / 数据大卡。</summary>
    public const double BigWidth = 440;

    // ───────── 四周拖拽的尺寸上下限 ─────────
    // 大卡：半宽 200 起（两列并排的最小单位），800 封顶；高度 150（仍是带曲线的档）到 600。
    // 小卡（空气小卡 / 切成小卡的大卡）：150×90 到 400×240。
    // 窗口里的缩放会话与模型读档共用这一份数字，拖到头就停住，不会「拖到 1200、重开又缩回来」。

    /// <summary>大卡宽度下限（DIP）。</summary>
    public const double CardMinWidth = 200;

    /// <summary>大卡宽度上限（DIP）。</summary>
    public const double CardMaxWidth = 800;

    /// <summary>大卡高度下限（DIP）：低于 150 就不再显示曲线，仍算大卡档。</summary>
    public const double CardMinHeight = 150;

    /// <summary>大卡高度上限（DIP）。</summary>
    public const double CardMaxHeight = 600;

    /// <summary>小卡宽度下限（DIP）。</summary>
    public const double CompactMinWidth = 150;

    /// <summary>小卡宽度上限（DIP）：最多拉到大卡那一档，再宽就不像小卡了。</summary>
    public const double CompactMaxWidth = 400;

    /// <summary>小卡高度下限（DIP）。</summary>
    public const double CompactMinHeight = 90;

    /// <summary>小卡高度上限（DIP）。</summary>
    public const double CompactMaxHeight = 240;

    /// <summary>空气小卡宽度（DIP）：与大卡同宽的半格再减一个间距。</summary>
    public static double SmallWidth => (BigWidth - Gap) / 2;

    /// <summary>数据大卡默认高度（DIP，2:1 附近）。高度可手动加高，下限就是这一档。</summary>
    public const double BigHeight = 200;

    /// <summary>空气小卡高度（DIP）：数据大卡的一半，只读当前读数。</summary>
    public const double SmallHeight = 100;

    /// <summary>监控分区首次落位时的高度估算（DIP）：画面 16:9 + 身份行 + 内距。</summary>
    public const double CameraSpotHeight = 280;

    /// <summary>空调分区首次落位时的高度估算（DIP）：身份行 + 温度环 + 模式 + 风速。</summary>
    public const double AcSpotHeight = 340;

    /// <summary>
    /// 全屋灯光分区的默认高度（DIP）：大约四行两列灯光卡；灯多了默认就在面板内部滚动，
    /// 也可以像其它分区一样在桌面上继续拉高。
    /// </summary>
    public const double LightsDefaultHeight = 440;
}