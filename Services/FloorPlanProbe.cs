using System;
using System.IO;
using Avalonia;
using MiHomeHub.FloorPlan;

namespace MiHomeHub.Services;

/// <summary>2.5D 户型离屏样张：只渲染 PNG，不创建窗口，用于快速检查布局与家具。</summary>
internal static class FloorPlanProbe
{
    public static void Run(string[] args)
    {
        var index = Array.FindIndex(args, a =>
            string.Equals(a, "--floorplan-probe", StringComparison.OrdinalIgnoreCase));
        var output = index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : Path.Combine(Path.GetTempPath(), "mihomehub-floorplan.png");

        Program.BuildAvaloniaApp().SetupWithoutStarting();

        var scene = FloorPlanSamples.CreateZiJingC2();
        var renderer = new FloorPlanRenderer();

        var directory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var stem = Path.Combine(
            directory ?? string.Empty,
            Path.GetFileNameWithoutExtension(output));

        for (var orientation = 0; orientation < 4; orientation++)
        {
            var result = renderer.Render(
                scene,
                new Size(1420, 860),
                1.5,
                FloorPlanThemes.All[orientation % FloorPlanThemes.All.Count],
                orientation,
                1);
            var file = $"{stem}-{orientation * 90}.png";
            result.Image.Save(file);
            Console.WriteLine($"floorplan probe -> {file}");
        }

        var zoomed = renderer.Render(
            scene, new Size(1420, 860), 1.5, FloorPlanThemes.All[0], 0, 1.8);
        var zoomFile = $"{stem}-zoom.png";
        zoomed.Image.Save(zoomFile);
        Console.WriteLine($"floorplan probe -> {zoomFile}");
    }
}
