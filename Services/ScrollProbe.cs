// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 首页滚动卡顿的进程内取证（命令行 <c>--scroll-probe</c>）。
///
/// <para>
/// 拖动滚动条时 offset 每帧都在变，肉眼分不清慢在「重新排版 / 新建卡片」还是「渲染」。
/// 这里由程序自己逐帧推进 offset（和拖滑块产生的是同一个 Offset 变化），用渲染帧回调量
/// 每帧间隔：帧间隔贴着 16.7ms 说明渲染跟得上，问题在布局；一帧几十上百毫秒则可以直接
/// 看到掉帧幅度。同时统计这轮里新建 / 复用了几张卡片。
/// </para>
/// <para>
/// 加 <c>--scroll-probe-noshadow</c> 关掉卡片投影再测一轮，用来把渲染层的开销和布局区分开。
/// 结果写到 <c>%APPDATA%\Feiyu\MiHomeHub\scroll-probe.log</c>，跑完直接退出进程。
/// </para>
/// </summary>
internal static class ScrollProbe
{
    private const int WarmupFrames = 20;
    private const int SampleFrames = 150;
    private const int MaxWaitLoadMs = 25_000;

    public static async Task<int> RunAsync(bool noShadow, bool slow, bool noMask)
    {
        if (noShadow)
        {
            CardShadowScope.Apply(false);
            DesktopLog.Write("[scroll-probe] 已关闭卡片投影");
        }

        var vm = new MainViewModel();
        var window = new MainWindow(deferInitialContent: false) { DataContext = vm };
        window.Show();

        // 等首页真正铺满卡片：登录态 / 设备列表都是异步来的
        var waited = 0;
        while (waited < MaxWaitLoadMs && (vm.ShowSkeleton || vm.HomeGroups.Count == 0))
        {
            await Task.Delay(100);
            waited += 100;
        }

        // 入场动画（80ms 窗口 + 各索引延迟）跑完再开始量，别把动画算成卡顿
        await Task.Delay(1500);

        var home = window.GetVisualDescendants().OfType<HomeView>().FirstOrDefault();
        var scroll = home?.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is null)
        {
            Write($"FAIL 找不到首页 ScrollViewer（loaded={vm.HomeGroups.Count} 组，waited={waited}ms）");
            return 1;
        }

        var viewportHeight = scroll.Viewport.Height;
        var extentHeight = scroll.Extent.Height;
        if (viewportHeight <= 1 || extentHeight <= viewportHeight + 1)
        {
            Write($"SKIP 内容不够长，滚不起来（viewport={viewportHeight:F0} extent={extentHeight:F0}）");
            return 1;
        }

        // 顶部渐隐是一层蒙版：把 Carousel 整棵内容离屏渲染再贴 mask，滚动时每帧都要重来一次。
        if (noMask && home?.GetVisualAncestors().OfType<Carousel>().FirstOrDefault() is { } carousel)
        {
            carousel.OpacityMask = null;
            await Task.Delay(300);
        }

        var beforeCreated = VirtualizingAdaptiveGridPanel.StatCreated;
        var beforeReused = VirtualizingAdaptiveGridPanel.StatReused;

        var frames = new List<double>(SampleFrames);
        var sw = Stopwatch.StartNew();
        long lastTicks = 0;
        var index = 0;
        var y = scroll.Offset.Y;
        // 每帧推进四分之一屏：比手拖略快，能把「跨行建卡」这条路径压出来。
        // --scroll-probe-slow 改成每帧 8px：只平移、基本不跨行，用来分辨「整屏每帧重绘」和「只有跨行才贵」。
        var step = slow ? 8 : viewportHeight * 0.25;
        var maxOffset = Math.Max(0, extentHeight - viewportHeight);
        var done = new TaskCompletionSource();

        void Tick(TimeSpan _)
        {
            var now = sw.ElapsedTicks;
            if (lastTicks > 0)
                frames.Add((now - lastTicks) * 1000.0 / Stopwatch.Frequency);
            lastTicks = now;

            if (++index > WarmupFrames + SampleFrames)
            {
                done.TrySetResult();
                return;
            }

            y += step;
            if (y > maxOffset) y = 0;
            scroll.Offset = new Vector(0, y);

            window.RequestAnimationFrame(Tick);
        }

        window.RequestAnimationFrame(Tick);
        await done.Task;

        // 丢掉前几帧：第一帧带着上一次静止时的排版
        if (frames.Count > WarmupFrames)
            frames.RemoveRange(0, WarmupFrames);

        var sorted = frames.OrderBy(f => f).ToList();
        double Pick(double q) => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Round(q * (sorted.Count - 1)), 0, sorted.Count - 1)];
        var over33 = sorted.Count(f => f > 33.4);
        var over50 = sorted.Count(f => f > 50);
        var avg = sorted.Count == 0 ? 0 : sorted.Average();

        var model = $"shadow={(noShadow ? "off" : "on")} step={(slow ? "slow" : "fast")} mask={(noMask ? "off" : "on")} " +
                    $"groups={vm.HomeGroups.Count} " +
                    $"items={vm.HomeGroups.Sum(g => g.Items.Count)} extent={extentHeight:F0} viewport={viewportHeight:F0}";
        var result = $"{model}\nframes={sorted.Count} avg={avg:F1}ms p50={Pick(0.5):F1} p90={Pick(0.9):F1} " +
                     $"p99={Pick(0.99):F1} max={sorted.LastOrDefault():F1} >33ms={over33} >50ms={over50} " +
                     $"created={VirtualizingAdaptiveGridPanel.StatCreated - beforeCreated} " +
                     $"reused={VirtualizingAdaptiveGridPanel.StatReused - beforeReused}";

        Write(result);
        return 0;
    }

    private static void Write(string text)
    {
        Console.WriteLine("[scroll-probe] " + text.Replace("\n", "\n[scroll-probe] "));
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDir);
            File.AppendAllText(Path.Combine(AppPaths.DiagnosticsDir, "scroll-probe.log"),
                $"{DateTime.Now:HH:mm:ss} {text}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响结论，控制台也有一份
        }
    }
}
