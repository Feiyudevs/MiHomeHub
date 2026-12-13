// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services;

/// <summary>窗口位置与大小持久化在 %APPDATA%\Feiyu\MiHomeHub\window.json，与 theme.json 同目录。</summary>
public static class WindowPlacementStore
{
    private static readonly string Dir = AppPaths.ConfigDir;
    private static readonly string FilePath = Path.Combine(Dir, "window.json");

    public sealed class Placement
    {
        public int X { get; set; }
        public int Y { get; set; }

        /// <summary>窗口（卡片）尺寸，**设计口径**（未乘界面缩放因子），这样换缩放档后还原不会越缩越小。</summary>
        public double Width { get; set; }
        public double Height { get; set; }

        /// <summary>
        /// 保存时生效的界面缩放因子（1.0 = 设计尺寸）。老版本文件没有这个字段（默认 0），
        /// 那时因子恒为 1，Width/Height 本来就是设计尺寸，按 1 读。
        /// </summary>
        public double Scale { get; set; }

        /// <summary>保存时所在显示器的签名；这块屏被关掉时坐标先留着，等它回来落回原位。</summary>
        public string ScreenSig { get; set; } = "";

        /// <summary>
        /// 布局口径版本。0 = 旧版（Width/Height 含两侧 34 DIP 投影留白），2 = 卡片尺寸。
        /// 迁移时只减一次，避免同一份老数据在每次启动都被再减一圈。
        /// </summary>
        public int LayoutVersion { get; set; }

        /// <summary>
        /// 旧版坐标记的是「含投影留白的外层左上角」，新版窗口左上角就是卡片左上角。
        /// 只在本次加载的内存对象上置位，供主窗把落点补回 34 DIP；不写进文件。
        /// </summary>
        [JsonIgnore]
        public bool NeedsOriginShift { get; set; }
    }

    public static Placement? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var p = JsonSerializer.Deserialize<Placement>(File.ReadAllText(FilePath));
            if (p is null) return null;
            // 尺寸离谱的历史布局直接丢弃：macOS 上把这种尺寸喂给平台会一路放大，
            // 最后 backing store 分配失败把进程带走（用户报「点绿键进全屏就闪退」）。
            if (!WindowSizeLimits.IsSane(p.Width, p.Height))
            {
                CrashLog.Write("window-placement", new InvalidOperationException(
                    $"丢弃离谱的窗口布局：{p.Width}x{p.Height}"));
                return null;
            }

            // 旧版 Windows 存的是「卡片 + 两侧投影留白」的外层尺寸；现在窗口本身就是卡片。
            // macOS 从来没有这圈留白，尺寸保持不变。
            // 迁移完立刻回写，带着新版本号，崩溃也不会在下次启动重复减。
            if (p.LayoutVersion < 2)
            {
                if (OperatingSystem.IsWindows())
                {
                    var margin = UiMetrics.DesignShadowMargin * 2;
                    p.Width = Math.Max(UiMetrics.DesignMinWidth, p.Width - margin);
                    p.Height = Math.Max(UiMetrics.DesignMinHeight, p.Height - margin);
                    // 旧坐标是含留白的外层左上角；新版窗口左上角就是卡片，落点要向右下补回留白。
                    p.NeedsOriginShift = true;
                }
                p.LayoutVersion = 2;
                Save(p.X, p.Y, p.Width, p.Height, p.ScreenSig, p.Scale);
            }
            return p;
        }
        catch
        {
            // 文件损坏时回落到默认尺寸
            return null;
        }
    }

    /// <param name="width">**设计口径**的窗口宽（调用方已除掉界面缩放因子）。</param>
    /// <param name="height">**设计口径**的窗口高。</param>
    /// <param name="scale">保存时生效的界面缩放因子，仅供排查 / 老数据判断。</param>
    public static void Save(int x, int y, double width, double height, string screenSig, double scale = 1)
    {
        if (double.IsNaN(width) || width <= 0 || double.IsNaN(height) || height <= 0) return;
        // 离谱的尺寸不落盘：否则下次启动会被原样喂回平台，重新滚雪球
        if (!WindowSizeLimits.IsSane(width, height)) return;
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Placement
            {
                X = x,
                Y = y,
                Width = width,
                Height = height,
                Scale = scale > 0 ? scale : 1,
                ScreenSig = screenSig,
                LayoutVersion = 2
            }));
        }
        catch
        {
            // 写入失败不影响本次运行
        }
    }
}
