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

        // 传 --floorplan-doc <方案.json> 就直接出这份方案的样张：排查用户手上的户型，不用非得开窗口
        var docIndex = Array.FindIndex(args, a =>
            string.Equals(a, "--floorplan-doc", StringComparison.OrdinalIgnoreCase));
        var docPath = docIndex >= 0 && docIndex + 1 < args.Length && !args[docIndex + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[docIndex + 1]
            : null;

        Program.BuildAvaloniaApp().SetupWithoutStarting();

        var scene = docPath is null
            ? FloorPlanSamples.CreateZiJingC2()
            : FloorPlanDocument.Load(docPath).ToScene();

        var renderer = new FloorPlanRenderer();

        var directory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var stem = Path.Combine(
            directory ?? string.Empty,
            Path.GetFileNameWithoutExtension(output));

        // --floorplan-angle / --floorplan-zoom / --floorplan-theme：只出一张，方便放大排查具体机位
        double? onlyAngle = ArgValue(args, "--floorplan-angle") is { } a && double.TryParse(a, out var av) ? av : null;
        if (onlyAngle is { } angle)
        {
            var zoom = ArgValue(args, "--floorplan-zoom") is { } z && double.TryParse(z, out var zv) ? zv : 1;
            var theme = ArgValue(args, "--floorplan-theme") is { } t && int.TryParse(t, out var tv) ? tv : 0;
            // --floorplan-focus x,y：把某个世界坐标点挪到画面中心，模拟总览里放大拖到某个房间的机位
            (double X, double Y)? focus = null;
            var focusParts = ArgValue(args, "--floorplan-focus")?.Split(',');
            if (focusParts is { Length: 2 } &&
                double.TryParse(focusParts[0], out var fx) && double.TryParse(focusParts[1], out var fy))
            {
                focus = (fx, fy);
            }

            var focusWeight = ArgValue(args, "--floorplan-focus-weight") is { } w && double.TryParse(w, out var wv) ? wv : 1;
            // 门扇开关：总览里「显示门」取消后是同一套渲染，只是 hideDoors=true
            var hideDoors = args.Any(x => string.Equals(x, "--floorplan-hidedoors", StringComparison.OrdinalIgnoreCase));
            var result = renderer.Render(
                scene, new Size(1420, 860), 1.5, FloorPlanThemes.All[theme % FloorPlanThemes.All.Count], angle, zoom,
                focus, focusWeight, hideDoors: hideDoors);
            var file = $"{stem}-{angle:0}-{zoom:0.0}.png";
            result.Image.Save(file);
            Console.WriteLine($"floorplan probe -> {file}");
            return;
        }

        for (var orientation = 0; orientation < 4; orientation++)
        {
            var result = renderer.Render(
                scene,
                new Size(1420, 860),
                1.5,
                FloorPlanThemes.All[orientation % FloorPlanThemes.All.Count],
                orientation * 90);
            var file = $"{stem}-{orientation * 90}.png";
            result.Image.Save(file);
            Console.WriteLine($"floorplan probe -> {file}");
        }

        var zoomed = renderer.Render(
            scene, new Size(1420, 860), 1.5, FloorPlanThemes.All[0], 0, 1.8);
        var zoomFile = $"{stem}-zoom.png";
        zoomed.Image.Save(zoomFile);
        Console.WriteLine($"floorplan probe -> {zoomFile}");

        // 45° 中间角也出一张：拖动旋转经过这个角度时最容易暴露前后关系 / 立面切换的问题
        var mid = renderer.Render(
            scene, new Size(1420, 860), 1.5, FloorPlanThemes.All[0], 45);
        var midFile = $"{stem}-45.png";
        mid.Image.Save(midFile);
        Console.WriteLine($"floorplan probe -> {midFile}");
    }

    private static string? ArgValue(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : null;
    }
}
