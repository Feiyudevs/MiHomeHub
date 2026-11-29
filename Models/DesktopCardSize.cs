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
/// 档位按屏幕选：宽屏 400（<see cref="WideBigWidth"/>），1440 逻辑宽这类小屏走
/// <see cref="NarrowBigWidth"/> = 336 —— 1440 的工作区左右各留 24、卡间距 12，
/// (1440 − 48 − 36) / 4 = 339，336 刚好能排下 4 列，而 400 只能排 3 列。
/// 选档在桌面组件启动时按当前屏工作区算一次（<see cref="ApplyForWorkArea"/>），
/// 未调用时保持 400，Windows 侧行为与之前完全一致。
/// </para>
/// </summary>
public static class DesktopCardSize
{
    /// <summary>卡片之间的间距（DIP），与 <c>DesktopHost.GroupGapDip</c> 同值。</summary>
    public const double Gap = 12;

    /// <summary>宽屏大卡宽度（DIP）：设备 / 媒体 / 空调 / 监控 / 数据大卡。</summary>
    public const double WideBigWidth = 400;

    /// <summary>
    /// 小屏大卡宽度（DIP）：(1440 − 2×24 边距 − 3×12 间距) / 4 = 339，取 336 留一点余量。
    /// 内容侧同步收窄内距与下拉宽度（见 DataCardView），保证标题行不挤。
    /// </summary>
    public const double NarrowBigWidth = 336;

    /// <summary>工作区逻辑宽低于这个值就认为排不下 4 张 400 的卡，切到窄档。</summary>
    private const double NarrowWorkWidth = 1520;

    // ───────── 四周拖拽的尺寸上下限 ─────────
    // 大卡：半宽 200 起（两列并排的最小单位），4 倍宽 800 封顶；高度 150（仍是带曲线的档）到 600。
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

    private static double _bigWidth = WideBigWidth;

    /// <summary>当前生效的大卡宽度（DIP）。</summary>
    public static double BigWidth => _bigWidth;

    /// <summary>空气小卡宽度（DIP）：与大卡同宽的半格再减一个间距。</summary>
    public static double SmallWidth => (_bigWidth - Gap) / 2;

    /// <summary>当前是否窄档（小屏）。需要按档位微调版式的地方用它判断。</summary>
    public static bool IsNarrow => _bigWidth < WideBigWidth - 0.5;

    /// <summary>数据大卡默认高度（DIP，2:1）。高度可手动加高，下限就是这一档。</summary>
    public const double BigHeight = 200;

    /// <summary>空气小卡高度（DIP）：数据大卡的一半，只读当前读数。</summary>
    public const double SmallHeight = 100;

    /// <summary>监控分区首次落位时的高度估算（DIP）：400 宽 → 画面 376 × 211 + 身份行 + 内距。</summary>
    public const double CameraSpotHeight = 280;

    /// <summary>空调分区首次落位时的高度估算（DIP）：身份行 + 温度环 + 模式 + 风速。</summary>
    public const double AcSpotHeight = 340;

    /// <summary>
    /// 按工作区逻辑宽度选一档。传 0 或无效值时维持宽屏档（拿不到屏信息就当大屏，宁可卡片大一点也不挤坏版式）。
    /// 只在桌面组件启动时调用一次；运行中换屏不重建窗口，不跟着改档。
    /// </summary>
    public static void ApplyForWorkArea(double workWidthDip)
    {
        if (workWidthDip <= 0)
        {
            _bigWidth = WideBigWidth;
            return;
        }
        _bigWidth = workWidthDip < NarrowWorkWidth ? NarrowBigWidth : WideBigWidth;
    }

    /// <summary>回到宽屏档（重置 / 测试用）。</summary>
    public static void Reset() => _bigWidth = WideBigWidth;
}
