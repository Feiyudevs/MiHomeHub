// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;

namespace MiHomeHub.Services;

/// <summary>
/// 全局 UI 缩放：小屏、或系统放大显示（比如 Mac 的「更大文字」、Windows 1080p + 150%）时，
/// 整窗按一档比例缩小，让 1280×800 的设计版面完整落进工作区。
///
/// 做法是「设计坐标 × 因子」：窗口尺寸、最小尺寸、投影留白、圆角都按同一因子换算，
/// 内容层由 LayoutTransformControl 等比缩放 —— 字号 / 间距 / 图标一起变小，版式本身不走样。
/// 比逐个页面写断点重排便宜得多（工程里有 400+ 处字号、1400+ 处尺寸字面量），
/// 也比「只把窗口夹小、内容被裁」强：横向不会切掉半张卡。
///
/// 因子只取整档 1.0 / 0.95 / 0.9 / 0.85 / 0.8：分数比例下小字容易发毛，
/// 固定档位既好复现，也方便以后在设置里直接给用户挑一档。
/// </summary>
public static class UiMetrics
{
    /// <summary>
    /// 设计基准足迹（DIP）：卡片 + 两侧投影留白。只用于「这块屏放不放得下」的档位判断，
    /// 不再等于实际窗口尺寸（投影已由独立影子窗承载）。
    /// </summary>
    public const double DesignWindowWidth = 1280d;
    public const double DesignWindowHeight = 800d;

    /// <summary>设计基准最小窗口（DIP）：<c>MainWindow.axaml</c> 里的 MinWidth / MinHeight（正文，不含留白）。</summary>
    public const double DesignMinWidth = 980d;
    public const double DesignMinHeight = 620d;

    /// <summary>设计基准投影留白 / 卡片圆角（DIP）。</summary>
    public const double DesignShadowMargin = 34d;
    public const double DesignCornerRadius = 20d;

    /// <summary>设计基准卡片（DIP）：实际窗口客户区，<c>MainWindow.axaml</c> 的 Width / Height。</summary>
    public const double DesignCardWidth = DesignWindowWidth - DesignShadowMargin * 2;
    public const double DesignCardHeight = DesignWindowHeight - DesignShadowMargin * 2;

    /// <summary>工作区四周留的余量（DIP）：贴满会顶到菜单栏 / Dock / 任务栏。</summary>
    private const double WorkMargin = 12d;

    /// <summary>可用档位，从大到小。全放不下时取最后一档（0.8），再小就靠最大化 + 内容滚动兜底。</summary>
    private static readonly double[] Steps = { 1.0, 0.95, 0.9, 0.85, 0.8 };

    /// <summary>当前生效的因子，1.0 = 原始设计尺寸。只在主窗启动 / 换屏时刷新。</summary>
    public static double Factor { get; private set; } = 1.0;

    /// <summary>是否真的在缩放（<c>false</c> 时主窗完全维持老尺寸）。</summary>
    public static bool IsScaled => Factor < 0.999;

    /// <summary>记下当前生效的因子（主窗落地时调用，供其它窗口按同一套空间换算）。</summary>
    public static void Set(double factor) => Factor = Snap(factor);

    /// <summary>
    /// 按工作区挑一档：取「能完整放下设计足迹（卡片 + 投影）」的最大档，都放不下就落到最小档。
    /// 工作区无效（热插拔瞬态）时维持 1.0，交给调用方跳过。
    /// </summary>
    public static double Resolve(double workWidth, double workHeight)
    {
        var manual = ManualFactor();
        if (manual > 0) return Snap(manual);

        if (workWidth <= 0 || workHeight <= 0) return 1.0;
        var w = workWidth - WorkMargin;
        var h = workHeight - WorkMargin;
        foreach (var f in Steps)
            if (DesignWindowWidth * f <= w && DesignWindowHeight * f <= h) return f;
        return Steps[^1];
    }

    /// <summary>把任意比例吸到最近的档位（等距时取小的一档，宁可略微缩小也不裁内容）。</summary>
    public static double Snap(double factor)
    {
        if (double.IsNaN(factor) || double.IsInfinity(factor) || factor <= 0) return 1.0;
        var best = Steps[0];
        var bestDelta = double.MaxValue;
        foreach (var step in Steps)
        {
            var delta = Math.Abs(step - factor);
            if (delta < bestDelta - 0.0001) { best = step; bestDelta = delta; }
        }
        return best;
    }

    /// <summary>
    /// 手动指定一档：环境变量 <c>MIHOMEHUB_UI_SCALE</c> 优先（联调 / 临时验证用，写 <c>auto</c> 或删掉即回自动），
    /// 其次读 app.json 的 <c>uiScale</c>（缺省 auto）。
    /// 返回 0 表示没有手动值，走自动推导。
    /// </summary>
    private static double ManualFactor()
    {
        var fromEnv = Parse(Environment.GetEnvironmentVariable("MIHOMEHUB_UI_SCALE"));
        if (fromEnv > 0) return fromEnv;
        var fromSettings = Parse(AppSettingsStore.UiScale);
        return fromSettings > 0 ? fromSettings : 0d;
    }

    private static double Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0d;
        text = text.Trim();
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase)) return 0d;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
               && value > 0.5 && value <= 1.0
            ? value
            : 0d;
    }
}
