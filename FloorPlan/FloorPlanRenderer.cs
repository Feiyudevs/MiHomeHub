using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

public sealed record FloorPlanTheme(
    string Name,
    SKColor BackgroundTop,
    SKColor BackgroundBottom,
    SKColor Ambient,
    SKColor AmbientWarm,
    SKColor FloorTint,
    SKColor WallTint,
    SKColor Lamp,
    SKColor Vignette);

public static class FloorPlanThemes
{
    public static readonly IReadOnlyList<FloorPlanTheme> All = new[]
    {
        // 夜晚：深蓝夜色，暖灯明显
        new FloorPlanTheme(
            "夜晚",
            C(0x1A2C45), C(0x05090F),
            C(0x2F5A8C), C(0xC98A4E),
            C(0xDCE6F2), C(0xDCE9FF),
            C(0xFFC46B), C(0x000000)),
        // 白天：亮蓝天空色，通透玻璃感
        new FloorPlanTheme(
            "白天",
            C(0x9FC2E0), C(0x51749A),
            C(0xD9ECFF), C(0xFFE9C4),
            C(0xFFFFFF), C(0xFFFFFF),
            C(0xFFD9A0), C(0x000000))
    };

    private static SKColor C(uint rgb) =>
        new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}

/// <summary>等距（2:1 轴测）投影。X/Y 为米，返回值是像素。</summary>
public sealed class FloorPlanProjector
{
    private const double Cos30 = 0.8660254037844386;
    private const double VerticalRatio = 0.56;

    public double Scale { get; init; }
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public double Dpi { get; init; }

    /// <summary>视角方位角（度）：0/90/180/270 是四个固定机位，动画过渡期间可以是任意中间值。</summary>
    public double Angle { get; init; }

    /// <summary>缩放倍率，以画面中心为锚，1 为全屋适屏。</summary>
    public double Zoom { get; init; } = 1;

    public double CenterX { get; init; }
    public double CenterY { get; init; }
    public double AnchorX { get; init; }
    public double AnchorY { get; init; }

    /// <summary>聚焦位移：权重 1 时把焦点世界坐标精确移到画面中心，0 时完全不起作用。</summary>
    public double ShiftX { get; init; }
    public double ShiftY { get; init; }
    public double FocusWeight { get; init; }

    /// <summary>世界坐标绕户型中心旋转 Angle 度，得到“视空间”坐标。</summary>
    public (double X, double Y) Orient(double x, double y)
    {
        if (Angle == 0)
        {
            return (x, y);
        }

        var dx = x - CenterX;
        var dy = y - CenterY;
        var rad = -Angle * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return (CenterX + dx * cos - dy * sin, CenterY + dx * sin + dy * cos);
    }

    /// <summary>视空间深度：数值越大越靠前，用于画家算法排序。</summary>
    public double ViewDepth(double x, double y, double z = 0)
    {
        var (ox, oy) = Orient(x, y);
        return ox + oy + z * 0.015;
    }

    public SKPoint Project(double x, double y, double z)
    {
        var (ox, oy) = Orient(x, y);
        var sx = OffsetX + (ox - oy) * Cos30 * Scale;
        var sy = OffsetY + ((ox + oy) * VerticalRatio - z) * Scale;

        if (Zoom != 1 || FocusWeight > 0)
        {
            sx = AnchorX + (sx - AnchorX) * Zoom + ShiftX * FocusWeight;
            sy = AnchorY + (sy - AnchorY) * Zoom + ShiftY * FocusWeight;
        }

        return new SKPoint((float)sx, (float)sy);
    }

    public Point ProjectLogical(double x, double y, double z)
    {
        var p = Project(x, y, z);
        return new Point(p.X / Dpi, p.Y / Dpi);
    }

    public static FloorPlanProjector Create(
        FloorPlanScene scene,
        int pixelWidth,
        int pixelHeight,
        double dpi,
        double angleDeg = 0,
        double zoom = 1,
        (double X, double Y)? focus = null,
        double focusWeight = 0)
    {
        const double margin = 0.16;
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;

        var centerX = scene.MinX + scene.Width / 2;
        var centerY = scene.MinY + scene.Depth / 2;

        (double X, double Y) Orient(double x, double y)
        {
            if (angleDeg == 0)
            {
                return (x, y);
            }

            var dx = x - centerX;
            var dy = y - centerY;
            var rad = -angleDeg * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            return (centerX + dx * cos - dy * sin, centerY + dx * sin + dy * cos);
        }

        foreach (var z in new[] { -0.16, scene.WallHeight })
        {
            foreach (var x in new[] { scene.MinX - margin, scene.MinX + scene.Width + margin })
            {
                foreach (var y in new[] { scene.MinY - margin, scene.MinY + scene.Depth + margin })
                {
                    var (ox, oy) = Orient(x, y);
                    var sx = (ox - oy) * Cos30;
                    var sy = (ox + oy) * VerticalRatio - z;
                    if (sx < minX) minX = sx;
                    if (sx > maxX) maxX = sx;
                    if (sy < minY) minY = sy;
                    if (sy > maxY) maxY = sy;
                }
            }
        }

        var padX = 44 * dpi;
        var padTop = 54 * dpi;
        var padBottom = 84 * dpi;
        var availW = Math.Max(1, pixelWidth - padX * 2);
        var availH = Math.Max(1, pixelHeight - padTop - padBottom);
        var scale = Math.Min(availW / (maxX - minX), availH / (maxY - minY));
        var offsetX = padX + (availW - (maxX - minX) * scale) / 2 - minX * scale;
        var offsetY = padTop + (availH - (maxY - minY) * scale) / 2 - minY * scale;

        var anchorX = padX + availW / 2;
        var anchorY = padTop + availH / 2;

        // 聚焦位移：把焦点从“普通缩放后的落点”补差值移到画面中心。
        // 位移量与缩放无关地预先算好，运行期只乘 FocusWeight，动画插值天然平滑。
        double shiftX = 0, shiftY = 0;
        if (focus is { } fp)
        {
            var (ox, oy) = Orient(fp.X, fp.Y);
            var plainX = offsetX + (ox - oy) * Cos30 * scale;
            var plainY = offsetY + (ox + oy) * VerticalRatio * scale;
            var atZoomX = anchorX + (plainX - anchorX) * zoom;
            var atZoomY = anchorY + (plainY - anchorY) * zoom;
            shiftX = anchorX - atZoomX;
            shiftY = anchorY - atZoomY;
        }

        return new FloorPlanProjector
        {
            Scale = scale,
            OffsetX = offsetX,
            OffsetY = offsetY,
            Dpi = dpi,
            Angle = angleDeg,
            Zoom = Math.Clamp(zoom, 1, 3),
            CenterX = centerX,
            CenterY = centerY,
            AnchorX = anchorX,
            AnchorY = anchorY,
            ShiftX = shiftX,
            ShiftY = shiftY,
            FocusWeight = Math.Clamp(focusWeight, 0, 1)
        };
    }
}

public sealed record FloorPlanRoomLabel(string Name, Point Position);

public sealed class FloorPlanRenderResult
{
    public required Bitmap Image { get; init; }
    public required FloorPlanProjector Projector { get; init; }
    public required IReadOnlyList<FloorPlanRoomLabel> RoomLabels { get; init; }
}

public sealed class FloorPlanRenderer
{
    private readonly record struct Box3(double X0, double Y0, double Z0, double X1, double Y1, double Z1);

    private readonly record struct DrawOp(
        double Depth,
        Action<SKCanvas, SKSurface, RenderContext> Draw);

    private sealed record RenderContext(
        FloorPlanProjector Projector,
        double Dpi,
        FloorPlanTheme Theme,
        SKImage? FrostedBackdrop = null,
        HashSet<string>? LitRooms = null);

    // 房间并集外沿（按 4cm 网格栅格化）。房间列表运行期不变，按场景引用缓存。
    private FloorPlanScene? _unionScene;
    private List<(Point2 A, Point2 B)>? _unionBoundary;

    private List<(Point2 A, Point2 B)> RoomUnionBoundary(FloorPlanScene scene)
    {
        if (ReferenceEquals(_unionScene, scene) && _unionBoundary is not null)
        {
            return _unionBoundary;
        }

        const double cell = 0.04;
        var minX = scene.Rooms.Count == 0 ? scene.MinX : scene.Rooms.Min(r => r.Polygon.Min(p => p.X)) - 0.001;
        var minY = scene.Rooms.Count == 0 ? scene.MinY : scene.Rooms.Min(r => r.Polygon.Min(p => p.Y)) - 0.001;
        var maxX = scene.Rooms.Count == 0 ? scene.MinX + scene.Width : scene.Rooms.Max(r => r.Polygon.Max(p => p.X)) + 0.001;
        var maxY = scene.Rooms.Count == 0 ? scene.MinY + scene.Depth : scene.Rooms.Max(r => r.Polygon.Max(p => p.Y)) + 0.001;
        var nx = Math.Max(1, (int)Math.Ceiling((maxX - minX) / cell));
        var ny = Math.Max(1, (int)Math.Ceiling((maxY - minY) / cell));

        var inside = new bool[nx, ny];
        for (var i = 0; i < nx; i++)
        {
            for (var j = 0; j < ny; j++)
            {
                var cx = minX + (i + 0.5) * cell;
                var cy = minY + (j + 0.5) * cell;
                foreach (var room in scene.Rooms)
                {
                    if (PointInPolygon(room.Polygon, cx, cy))
                    {
                        inside[i, j] = true;
                        break;
                    }
                }
            }
        }

        var segs = new List<(Point2 A, Point2 B)>();

        // 竖直边按列扫、水平边按行扫，把相邻同向小段合并成整条直边
        for (var i = 0; i < nx; i++)
        {
            for (var j = 0; j < ny;)
            {
                if (inside[i, j] && (i == 0 || !inside[i - 1, j]))
                {
                    var j0 = j;
                    while (j < ny && inside[i, j] && (i == 0 || !inside[i - 1, j]))
                    {
                        j++;
                    }

                    segs.Add((new Point2(minX + i * cell, minY + j0 * cell), new Point2(minX + i * cell, minY + j * cell)));
                }
                else if (inside[i, j] && (i == nx - 1 || !inside[i + 1, j]))
                {
                    var j0 = j;
                    while (j < ny && inside[i, j] && (i == nx - 1 || !inside[i + 1, j]))
                    {
                        j++;
                    }

                    segs.Add((new Point2(minX + (i + 1) * cell, minY + j0 * cell), new Point2(minX + (i + 1) * cell, minY + j * cell)));
                }
                else
                {
                    j++;
                }
            }
        }

        for (var j = 0; j < ny; j++)
        {
            for (var i = 0; i < nx;)
            {
                if (inside[i, j] && (j == 0 || !inside[i, j - 1]))
                {
                    var i0 = i;
                    while (i < nx && inside[i, j] && (j == 0 || !inside[i, j - 1]))
                    {
                        i++;
                    }

                    segs.Add((new Point2(minX + i0 * cell, minY + j * cell), new Point2(minX + i * cell, minY + j * cell)));
                }
                else if (inside[i, j] && (j == ny - 1 || !inside[i, j + 1]))
                {
                    var i0 = i;
                    while (i < nx && inside[i, j] && (j == ny - 1 || !inside[i, j + 1]))
                    {
                        i++;
                    }

                    segs.Add((new Point2(minX + i0 * cell, minY + (j + 1) * cell), new Point2(minX + i * cell, minY + (j + 1) * cell)));
                }
                else
                {
                    i++;
                }
            }
        }

        _unionScene = scene;
        _unionBoundary = segs;
        return segs;
    }

    private static bool PointInPolygon(Point2[] poly, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            if ((pi.Y > y) != (pj.Y > y) &&
                x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    public FloorPlanRenderResult Render(
        FloorPlanScene scene,
        Size size,
        double dpi,
        FloorPlanTheme theme,
        double angleDeg = 0,
        double zoom = 1,
        (double X, double Y)? focus = null,
        double focusWeight = 0)
    {
        var pixelWidth = Math.Max(320, (int)Math.Round(size.Width * dpi));
        var pixelHeight = Math.Max(240, (int)Math.Round(size.Height * dpi));
        var projector = FloorPlanProjector.Create(scene, pixelWidth, pixelHeight, dpi, angleDeg, zoom, focus, focusWeight);
        var litRooms = scene.Devices
            .Where(d => d.Icon == DeviceIconKind.Light && d.IsOn)
            .Select(d => d.RoomId)
            .ToHashSet();
        var ctx = new RenderContext(projector, dpi, theme, LitRooms: litRooms);

        var info = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("无法创建 Skia 离屏画布");
        var canvas = surface.Canvas;
        canvas.Clear(theme.BackgroundBottom);

        DrawBackground(canvas, pixelWidth, pixelHeight, theme);
        var union = RoomUnionBoundary(scene);
        DrawHouseShadow(canvas, scene, ctx);
        DrawBaseSlab(canvas, scene, ctx, union);
        DrawFloors(canvas, scene, ctx);
        DrawRoomTints(canvas, scene, ctx);
        DrawRugs(canvas, scene, ctx);
        DrawFloorShadows(canvas, scene, ctx);
        DrawLightPools(canvas, scene, ctx);

        using var frostBackdrop = scene.FastGlass ? CreateFrostedBackdrop(surface, dpi) : null;
        if (frostBackdrop is not null)
        {
            ctx = ctx with { FrostedBackdrop = frostBackdrop };
        }

        var ops = new List<DrawOp>(256);
        BuildWalls(ops, scene, ctx);
        BuildFurniture(ops, scene, ctx);
        AddLightVolumes(ops, scene, ctx);
        ops.Sort((a, b) => a.Depth.CompareTo(b.Depth));

        foreach (var op in ops)
        {
            op.Draw(canvas, surface, ctx);
        }

        DrawVignette(canvas, pixelWidth, pixelHeight, theme);

        using var image = surface.Snapshot();
        var bitmap = CreateBitmapFast(surface, pixelWidth, pixelHeight)
            ?? CreateBitmapFromSnapshot(image);

        var labels = new List<FloorPlanRoomLabel>(scene.Rooms.Count);
        foreach (var room in scene.Rooms)
        {
            if (!room.ShowLabel)
            {
                continue;
            }

            var center = Centroid(room.Polygon);
            labels.Add(new FloorPlanRoomLabel(room.Name, projector.ProjectLogical(center.X, center.Y, 0.03)));
        }

        return new FloorPlanRenderResult
        {
            Image = bitmap,
            Projector = projector,
            RoomLabels = labels
        };
    }

    /// <summary>
    /// 快路径：像素直接拷进 WriteableBitmap，不做 PNG 编码/解码。
    /// 动画期间每帧都要出一张图，走 PNG 会明显掉帧；行距/格式对不上时返回 null 走慢路径。
    /// </summary>
    private static Bitmap? CreateBitmapFast(SKSurface surface, int pixelWidth, int pixelHeight)
    {
        try
        {
            using var pixmap = surface.PeekPixels();
            if (pixmap is null || pixmap.BytesPerPixel != 4 || pixmap.ColorType != SKColorType.Bgra8888)
            {
                return null;
            }

            var writeable = new WriteableBitmap(
                new PixelSize(pixelWidth, pixelHeight),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var frame = writeable.Lock();
            if (frame.RowBytes != pixmap.RowBytes)
            {
                writeable.Dispose();
                return null;
            }

            var byteCount = (long)pixmap.RowBytes * pixelHeight;
            var buffer = new byte[byteCount];
            Marshal.Copy(pixmap.GetPixels(), buffer, 0, (int)byteCount);
            Marshal.Copy(buffer, 0, frame.Address, (int)byteCount);
            return writeable;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap CreateBitmapFromSnapshot(SKImage image)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        using var stream = new MemoryStream(data.ToArray());
        return new Bitmap(stream);
    }

    // ---------------------------------------------------------------------
    // 背景 / 底座 / 地面
    // ---------------------------------------------------------------------

    private static void DrawBackground(SKCanvas canvas, int w, int h, FloorPlanTheme theme)
    {
        using (var shader = SKShader.CreateLinearGradient(
                   new SKPoint(0, 0),
                   new SKPoint(w * 0.35f, h),
                   new[] { theme.BackgroundTop, theme.BackgroundBottom },
                   SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
        {
            canvas.DrawRect(0, 0, w, h, paint);
        }

        using (var shader = SKShader.CreateRadialGradient(
                   new SKPoint(w * 0.27f, h * 0.20f),
                   w * 0.74f,
                   new[] { theme.Ambient.WithAlpha(105), theme.Ambient.WithAlpha(0) },
                   SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
        {
            canvas.DrawRect(0, 0, w, h, paint);
        }

        using (var shader = SKShader.CreateRadialGradient(
                   new SKPoint(w * 0.52f, h * 0.90f),
                   w * 0.55f,
                   new[] { theme.AmbientWarm.WithAlpha(42), theme.AmbientWarm.WithAlpha(0) },
                   SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
        {
            canvas.DrawRect(0, 0, w, h, paint);
        }
    }

    private static void DrawHouseShadow(
        SKCanvas canvas,
        FloorPlanScene scene,
        RenderContext ctx)
    {
        // 影子跟着房间轮廓走，而不是整个包围盒，避免轮廓外多出一圈影
        using var path = new SKPath();
        foreach (var room in scene.Rooms)
        {
            var pts = room.Polygon.Select(q => ctx.Projector.Project(q.X, q.Y, 0)).ToArray();
            path.MoveTo(pts[0]);
            for (var i = 1; i < pts.Length; i++)
            {
                path.LineTo(pts[i]);
            }

            path.Close();
        }

        using (var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(23 * ctx.Dpi)))
        using (var paint = new SKPaint
               {
                   IsAntialias = true,
                   Color = new SKColor(0, 0, 0, 155),
                   MaskFilter = mask
               })
        {
            canvas.Save();
            canvas.Translate(2 * (float)ctx.Dpi, 20 * (float)ctx.Dpi);
            canvas.DrawPath(path, paint);
            canvas.Restore();
        }

        using (var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(8 * ctx.Dpi)))
        using (var paint = new SKPaint
               {
                   IsAntialias = true,
                   Color = new SKColor(0, 0, 0, 95),
                   MaskFilter = mask
               })
        {
            canvas.Save();
            canvas.Translate(1 * (float)ctx.Dpi, 7 * (float)ctx.Dpi);
            canvas.DrawPath(path, paint);
            canvas.Restore();
        }
    }

    private static void DrawBaseSlab(
        SKCanvas canvas,
        FloorPlanScene scene,
        RenderContext ctx,
        List<(Point2 A, Point2 B)> union)
    {
        var topColor = Mix(C(0xD6CFC2), ctx.Theme.FloorTint, 0.10f);
        const double bottom = -0.16;

        // 侧壁：沿房间并集外沿的每段直边画一块垂到 -0.16m 的薄壁
        var sideTop = Scale(topColor, 0.86f);
        var sideBottom = Scale(topColor, 0.62f);
        foreach (var (a, b) in union)
        {
            var p0 = P(ctx, a.X, a.Y, 0);
            var p1 = P(ctx, b.X, b.Y, 0);
            var q0 = P(ctx, a.X, a.Y, bottom);
            var q1 = P(ctx, b.X, b.Y, bottom);

            using var path = new SKPath();
            path.MoveTo(p0);
            path.LineTo(p1);
            path.LineTo(q1);
            path.LineTo(q0);
            path.Close();

            using var shader = SKShader.CreateLinearGradient(
                new SKPoint((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2),
                new SKPoint((q0.X + q1.X) / 2, (q0.Y + q1.Y) / 2),
                new[] { sideTop, sideBottom },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { IsAntialias = true, Shader = shader };
            canvas.DrawPath(path, paint);
        }

        // 顶面：每个房间轮廓从形心往外扩一点再一起填，盖住相邻房间之间的抗锯齿接缝
        const double inflate = 0.012;
        using var topPath = new SKPath();
        foreach (var room in scene.Rooms)
        {
            var c = Centroid(room.Polygon);
            var pts = room.Polygon.Select(q =>
            {
                var dx = q.X < c.X ? -inflate : inflate;
                var dy = q.Y < c.Y ? -inflate : inflate;
                return P(ctx, q.X + dx, q.Y + dy, 0);
            }).ToArray();

            topPath.MoveTo(pts[0]);
            for (var i = 1; i < pts.Length; i++)
            {
                topPath.LineTo(pts[i]);
            }

            topPath.Close();
        }

        using (var paint = new SKPaint { IsAntialias = true, Color = topColor })
        {
            canvas.DrawPath(topPath, paint);
        }
    }

    /// <summary>
    /// 开灯效果：只在灯泡下方的地板上留一团柔和的暖色光晕（裁剪在所属房间内），
    /// 不再把整间房的地面提亮；整体光感由体积光和家具染暖承担。
    /// </summary>
    private static void DrawLightPools(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var device in scene.Devices)
        {
            if (device.Icon != DeviceIconKind.Light || !device.IsOn)
            {
                continue;
            }

            var room = scene.Rooms.FirstOrDefault(r => string.Equals(r.Id, device.RoomId, StringComparison.Ordinal));
            if (room is null)
            {
                continue;
            }

            var center = P(ctx, device.X, device.Y, 0.03);
            var edge = P(ctx, device.X + 3.0, device.Y, 0.03);
            var radius = (float)Math.Sqrt(Math.Pow(edge.X - center.X, 2) + Math.Pow(edge.Y - center.Y, 2));

            using var clip = Polygon(room.Polygon.Select(q => P(ctx, q.X, q.Y, 0.02)).ToArray());
            canvas.Save();
            canvas.ClipPath(clip, SKClipOperation.Intersect, true);

            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       Math.Max(1f, radius),
                       new[]
                       {
                           ctx.Theme.Lamp.WithAlpha(150),
                           ctx.Theme.Lamp.WithAlpha(74),
                           ctx.Theme.Lamp.WithAlpha(0)
                       },
                       new[] { 0f, 0.42f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
            {
                canvas.DrawCircle(center, radius, paint);
            }

            canvas.Restore();
        }
    }

    /// <summary>
    /// 开灯房间的体积光：以灯位为中心的暖色光晕（Plus 混合）画在最上层，
    /// 灯具本身再加一个小亮核，让整间房像被灯“罩”住，而不是只亮地板。
    /// </summary>
    private static void AddLightVolumes(List<DrawOp> ops, FloorPlanScene scene, RenderContext ctx)
    {
        var lights = scene.Devices.Where(d => d.Icon == DeviceIconKind.Light && d.IsOn).ToArray();
        if (lights.Length == 0)
        {
            return;
        }

        // 画在最前（画家算法深度最大），罩在墙和家具之上
        var frontDepth = ctx.Projector.ViewDepth(scene.MinX + scene.Width, scene.MinY + scene.Depth, 0) + 4;
        var lamp = ctx.Theme.Lamp;

        foreach (var device in lights)
        {
            var d = device;
            var z = Math.Max(0.6, d.Z * 0.5);
            var center = P(ctx, d.X, d.Y, z);
            var edge = P(ctx, d.X + 3.4, d.Y, z);
            var radius = (float)Math.Sqrt(Math.Pow(edge.X - center.X, 2) + Math.Pow(edge.Y - center.Y, 2));

            ops.Add(new DrawOp(frontDepth, (canvas, _, _) =>
            {
                using var shader = SKShader.CreateRadialGradient(
                    center,
                    Math.Max(1f, radius),
                    new[] { lamp.WithAlpha(84), lamp.WithAlpha(38), lamp.WithAlpha(0) },
                    new[] { 0f, 0.4f, 1f },
                    SKShaderTileMode.Clamp);
                using var paint = new SKPaint
                {
                    IsAntialias = true,
                    Shader = shader,
                    BlendMode = SKBlendMode.Plus
                };
                canvas.DrawRect(
                    center.X - radius, center.Y - radius,
                    radius * 2, radius * 2,
                    paint);
            }));
        }
    }

    /// <summary>家具是否落在开灯的房间里（按家具中心点做房间多边形命中）。</summary>
    private static bool IsLitRoom(FloorPlanScene scene, RenderContext ctx, double x, double y)
    {
        if (ctx.LitRooms is not { } lit || lit.Count == 0)
        {
            return false;
        }

        foreach (var room in scene.Rooms)
        {
            if (lit.Contains(room.Id) && PointInPolygon(room.Polygon, x, y))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>白模灰：亮度映射到通透的中性浅灰带一点冷调，浅色件（家电/窗帘）直接给白。</summary>
    private static SKColor ModelGray(SKColor c)
    {
        var lum = 0.299f * c.Red + 0.587f * c.Green + 0.114f * c.Blue;
        if (lum > 198f)
        {
            return new SKColor(0xEC, 0xEE, 0xF0);
        }

        var g = Math.Clamp(150f + lum * 0.30f, 0, 252f);
        return new SKColor((byte)g, (byte)Math.Min(255, g + 2), (byte)Math.Min(255, g + 7));
    }

    /// <summary>开灯房间里的家具染暖：往灯光色偏移并提亮。</summary>
    private static SKColor WarmLit(SKColor c, SKColor lamp)
    {
        return new SKColor(
            (byte)Math.Clamp(c.Red * 0.66f + lamp.Red * 0.34f, 0, 255),
            (byte)Math.Clamp(c.Green * 0.72f + lamp.Green * 0.28f, 0, 255),
            (byte)Math.Clamp(c.Blue * 0.86f + lamp.Blue * 0.14f, 0, 255));
    }

    private static void DrawFloors(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var room in scene.Rooms)
        {
            var pts = room.Polygon.Select(q => P(ctx, q.X, q.Y, 0.010)).ToArray();
            using var path = Polygon(pts);
            var color = Mix(ModelGray(room.FloorColor), ctx.Theme.FloorTint, 0.10f);
            var minY = pts.Min(q => q.Y);
            var maxY = pts.Max(q => q.Y);
            var cx = pts.Average(q => q.X);

            using (var shader = SKShader.CreateLinearGradient(
                       new SKPoint(cx, minY),
                       new SKPoint(cx, maxY),
                       new[] { Scale(color, 1.05f), Scale(color, 0.90f) },
                       SKShaderTileMode.Clamp))
            using (var fill = new SKPaint { IsAntialias = true, Shader = shader })
            {
                canvas.DrawPath(path, fill);
            }

            using (var edge = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = (float)(0.8 * ctx.Dpi),
                       Color = new SKColor(255, 255, 255, 18)
                   })
            {
                canvas.DrawPath(path, edge);
            }

            canvas.Save();
            canvas.ClipPath(path, SKClipOperation.Intersect, true);
            using (var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(5 * ctx.Dpi)))
            using (var shadow = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = (float)(8 * ctx.Dpi),
                       Color = new SKColor(0, 0, 0, 38),
                       MaskFilter = mask
                   })
            {
                canvas.DrawPath(path, shadow);
            }
            canvas.Restore();

            DrawFloorPattern(canvas, room, ctx);
        }
    }

    private static void DrawFloorPattern(SKCanvas canvas, RoomSpec room, RenderContext ctx)
    {
        if (room.Pattern == FloorPattern.Carpet)
        {
            return;
        }

        var pts = room.Polygon.Select(q => P(ctx, q.X, q.Y, 0.014)).ToArray();
        using var path = Polygon(pts);
        canvas.Save();
        canvas.ClipPath(path, SKClipOperation.Intersect, true);

        var minX = room.Polygon.Min(q => q.X);
        var maxX = room.Polygon.Max(q => q.X);
        var minY = room.Polygon.Min(q => q.Y);
        var maxY = room.Polygon.Max(q => q.Y);

        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(0.55 * ctx.Dpi),
            Color = room.Pattern == FloorPattern.Wood
                ? new SKColor(0, 0, 0, 15)
                : new SKColor(255, 255, 255, 16)
        };

        if (room.Pattern == FloorPattern.Wood)
        {
            for (var y = minY + 0.32; y < maxY; y += 0.42)
            {
                canvas.DrawLine(P(ctx, minX, y, 0.014), P(ctx, maxX, y, 0.014), paint);
            }

            for (var x = minX + 1.15; x < maxX; x += 1.75)
            {
                canvas.DrawLine(P(ctx, x, minY, 0.014), P(ctx, x, maxY, 0.014), paint);
            }
        }
        else
        {
            for (var y = minY + 0.42; y < maxY; y += 0.46)
            {
                canvas.DrawLine(P(ctx, minX, y, 0.014), P(ctx, maxX, y, 0.014), paint);
            }

            for (var x = minX + 0.42; x < maxX; x += 0.46)
            {
                canvas.DrawLine(P(ctx, x, minY, 0.014), P(ctx, x, maxY, 0.014), paint);
            }
        }

        canvas.Restore();
    }

    private static void DrawRoomTints(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var room in scene.Rooms)
        {
            var pts = room.Polygon.Select(q => P(ctx, q.X, q.Y, 0.016)).ToArray();
            using var path = Polygon(pts);
            var center = Centroid(room.Polygon);
            var c = P(ctx, center.X, center.Y, 0.02);
            var color = ctx.Theme.Ambient;
            var radius = (float)(2.4 * ctx.Projector.Scale);
            using var shader = SKShader.CreateRadialGradient(
                c, radius,
                new[] { color.WithAlpha(20), color.WithAlpha(0) },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { IsAntialias = true, Shader = shader };
            canvas.DrawPath(path, paint);
        }
    }

    private static void DrawRugs(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var rug in scene.Furniture.Where(f => f.Kind == FurnitureKind.Rug))
        {
            var x0 = rug.X;
            var y0 = rug.Y;
            var x1 = rug.X + rug.W;
            var y1 = rug.Y + rug.D;
            var pts = new[]
            {
                P(ctx, x0, y0, 0.018),
                P(ctx, x1, y0, 0.018),
                P(ctx, x1, y1, 0.018),
                P(ctx, x0, y1, 0.018)
            };
            using var path = Polygon(pts);
            var color = ModelGray(rug.Color ?? C(0x8D7C68));

            // 白模地毯：颜色收进灰调，稍淡一些保持通透
            var rugGray = Scale(color, 0.96f);

            var shadowPts = pts.Select(q => new SKPoint(q.X + (float)(2 * ctx.Dpi), q.Y + (float)(4 * ctx.Dpi))).ToArray();
            using (var shadowPath = Polygon(shadowPts))
            using (var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(4 * ctx.Dpi)))
            using (var shadow = new SKPaint
                   {
                       IsAntialias = true,
                       Color = new SKColor(0, 0, 0, 45),
                       MaskFilter = mask
                   })
            {
                canvas.DrawPath(shadowPath, shadow);
            }

            using (var fill = new SKPaint { IsAntialias = true, Color = rugGray.WithAlpha(210) })
            {
                canvas.DrawPath(path, fill);
            }

            using (var edge = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = (float)(1.1 * ctx.Dpi),
                       Color = Scale(color, 1.28f).WithAlpha(210)
                   })
            {
                canvas.DrawPath(path, edge);
            }

            if (rug.W > 0.35 && rug.D > 0.35)
            {
                const double inset = 0.07;
                var inner = new[]
                {
                    P(ctx, x0 + inset, y0 + inset, 0.019),
                    P(ctx, x1 - inset, y0 + inset, 0.019),
                    P(ctx, x1 - inset, y1 - inset, 0.019),
                    P(ctx, x0 + inset, y1 - inset, 0.019)
                };
                using var innerPath = Polygon(inner);
                using var innerPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = (float)(0.7 * ctx.Dpi),
                    Color = Scale(color, 0.78f).WithAlpha(150)
                };
                canvas.DrawPath(innerPath, innerPaint);
            }
        }
    }

    private static void DrawFloorShadows(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var f in scene.Furniture)
        {
            if (!CastsFloorShadow(f))
            {
                continue;
            }

            var pts = new[]
            {
                P(ctx, f.X, f.Y, 0.002),
                P(ctx, f.X + f.W, f.Y, 0.002),
                P(ctx, f.X + f.W, f.Y + f.D, 0.002),
                P(ctx, f.X, f.Y + f.D, 0.002)
            };
            var lift = (float)((3.5 + Math.Min(f.H, 2.0) * 2.2) * ctx.Dpi);
            var shadowPts = pts.Select(q => new SKPoint(q.X + (float)(2 * ctx.Dpi), q.Y + lift)).ToArray();
            using var path = Polygon(shadowPts);
            using var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)((3.5 + f.H) * ctx.Dpi));
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(0, 0, 0, 58),
                MaskFilter = mask
            };
            canvas.DrawPath(path, paint);
        }
    }

    private static bool CastsFloorShadow(FurnitureSpec f)
    {
        if (f.Z > 0.02)
        {
            return false;
        }

        return f.Kind is not (FurnitureKind.Rug
            or FurnitureKind.Tv
            or FurnitureKind.Mirror
            or FurnitureKind.Shelf
            or FurnitureKind.WallArt
            or FurnitureKind.Curtain
            or FurnitureKind.PendantLamp
            or FurnitureKind.TableLamp
            or FurnitureKind.Monitor
            or FurnitureKind.AirConditioner);
    }

    // ---------------------------------------------------------------------
    // 墙体
    // ---------------------------------------------------------------------

    private static void BuildWalls(List<DrawOp> ops, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var wall in scene.Walls)
        {
            var openings = wall.OpeningList.OrderBy(o => o.From).ToArray();
            var cursor = wall.From;

            foreach (var opening in openings)
            {
                if (opening.From > cursor + 0.001)
                {
                    AddWallBox(ops, wall, cursor, opening.From, 0, wall.Height, ctx);
                }

                if (opening.Sill > 0.001)
                {
                    AddWallBox(ops, wall, opening.From, opening.To, 0, opening.Sill, ctx);
                }

                if (opening.Top < wall.Height - 0.001)
                {
                    AddWallBox(ops, wall, opening.From, opening.To, opening.Top, wall.Height, ctx);
                }

                if (opening.Kind == OpeningKind.Window)
                {
                    AddWindowPanel(ops, wall, opening, ctx);
                }
                else if (opening.Kind == OpeningKind.Door)
                {
                    AddDoorFrame(ops, wall, opening, ctx);
                }

                cursor = opening.To;
            }

            if (cursor < wall.To - 0.001)
            {
                AddWallBox(ops, wall, cursor, wall.To, 0, wall.Height, ctx);
            }
        }
    }

    private static void AddWallBox(
        List<DrawOp> ops,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        RenderContext ctx)
    {
        if (to - from < 0.008 || z1 - z0 < 0.008)
        {
            return;
        }

        var half = wall.Thickness / 2;
        var box = wall.AlongX
            ? new Box3(from, wall.At - half, z0, to, wall.At + half, z1)
            : new Box3(wall.At - half, from, z0, wall.At + half, to, z1);

        if (wall.Material == WallMaterial.Glass)
        {
            AddGlassPlane(ops, wall, from, to, z0, z1, ctx);
        }
        else
        {
            var color = Mix(C(0xC3B9AA), ctx.Theme.FloorTint, 0.10f);
            AddBox(ops, ctx, box, color, 1.10f, 0.90f, 0.72f);
        }
    }

    /// <summary>
    /// 单层玻璃墙：沿墙中线的垂直平面（无厚度盒体），磨砂 + 顶缘亮线，避免双层墙观感。
    /// </summary>
    private static void AddGlassPlane(
        List<DrawOp> ops,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        RenderContext ctx)
    {
        if (to - from < 0.008 || z1 - z0 < 0.008)
        {
            return;
        }

        double ax, ay, bx, by;
        if (wall.AlongX)
        {
            ax = from;
            ay = wall.At;
            bx = to;
            by = wall.At;
        }
        else
        {
            ax = wall.At;
            ay = from;
            bx = wall.At;
            by = to;
        }

        var depth = ctx.Projector.ViewDepth((ax + bx) / 2, (ay + by) / 2, (z0 + z1) / 2);
        ops.Add(new DrawOp(depth, (canvas, surface, c) =>
            DrawGlassPlane(canvas, surface, c, ax, ay, bx, by, z0, z1)));
    }

    private static void DrawGlassPlane(
        SKCanvas canvas,
        SKSurface surface,
        RenderContext ctx,
        double ax,
        double ay,
        double bx,
        double by,
        double z0,
        double z1)
    {
        var p = ctx.Projector;
        var quad = new[]
        {
            p.Project(ax, ay, z0),
            p.Project(bx, by, z0),
            p.Project(bx, by, z1),
            p.Project(ax, ay, z1)
        };

        DrawFrostedFace(canvas, surface, ctx, quad);

        using (var path = Polygon(quad))
        using (var edge = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.0 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 145)
               })
        {
            canvas.DrawPath(path, edge);
        }

        // 顶缘亮线：单层玻璃的上沿
        using (var bright = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.6 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 200)
               })
        {
            canvas.DrawLine(quad[3], quad[2], bright);
        }
    }

    private static void AddWallSolid(
        List<DrawOp> ops,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        double thickness,
        SKColor color,
        RenderContext ctx)
    {
        if (to - from < 0.004 || z1 - z0 < 0.004)
        {
            return;
        }

        var half = thickness / 2;
        var box = wall.AlongX
            ? new Box3(from, wall.At - half, z0, to, wall.At + half, z1)
            : new Box3(wall.At - half, from, z0, wall.At + half, to, z1);
        AddBox(ops, ctx, box, color, 1.08f, 0.88f, 0.72f, 0.4);
    }

    private static void AddDoorFrame(
        List<DrawOp> ops,
        WallSpec wall,
        OpeningSpec opening,
        RenderContext ctx)
    {
        var frame = C(0x6B4E36);
        var thickness = wall.Thickness + 0.025;

        AddWallSolid(ops, wall, opening.From, opening.From + 0.045, 0, opening.Top, thickness, frame, ctx);
        AddWallSolid(ops, wall, opening.To - 0.045, opening.To, 0, opening.Top, thickness, frame, ctx);
        AddWallSolid(ops, wall, opening.From, opening.To, opening.Top - 0.055, opening.Top, thickness, frame, ctx);

        // 只给卧室门做一扇打开的实门，其他两扇保持通透的门洞
        if (wall.AlongX && Math.Abs(wall.At - 2.68) < 0.02 && Math.Abs(opening.From - 2.45) < 0.02)
        {
            var x0 = opening.From + 0.025;
            var x1 = opening.From + 0.055;
            var y0 = wall.At - 0.72;
            var y1 = wall.At - 0.03;
            AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, opening.Top - 0.025), frame, 1.06f, 0.86f, 0.74f, 0.45);
            AddBox(ops, ctx, new Box3(x1, y0 + 0.06, 1.00, x1 + 0.028, y0 + 0.12, 1.06), C(0xC9A46A), 1.2f, 0.9f, 0.75f, 0.5);
        }
    }

    private static void AddWindowPanel(
        List<DrawOp> ops,
        WallSpec wall,
        OpeningSpec opening,
        RenderContext ctx)
    {
        var thickness = 0.02;
        var half = thickness / 2;
        var box = wall.AlongX
            ? new Box3(opening.From + 0.02, wall.At - half, opening.Sill + 0.02, opening.To - 0.02, wall.At + half, opening.Top - 0.02)
            : new Box3(wall.At - half, opening.From + 0.02, opening.Sill + 0.02, wall.At + half, opening.To - 0.02, opening.Top - 0.02);
        AddGlassBox(ops, ctx, box, 0.3);
    }

    // ---------------------------------------------------------------------
    // 基础绘制
    // ---------------------------------------------------------------------

    private static void DrawSolidBox(
        SKCanvas canvas,
        SKSurface? surface,
        RenderContext ctx,
        Box3 b,
        SKColor color,
        float topFactor,
        float xFactor,
        float yFactor)
    {
        var p = ctx.Projector;
        var top = new[]
        {
            p.Project(b.X0, b.Y0, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };
        var xFace = new[]
        {
            p.Project(b.X1, b.Y0, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1)
        };
        var yFace = new[]
        {
            p.Project(b.X0, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };

        FillFace(canvas, yFace, color, yFactor * 0.96f, yFactor * 0.72f, ctx.Dpi);
        FillFace(canvas, xFace, color, xFactor, xFactor * 0.78f, ctx.Dpi);
        FillFace(canvas, top, color, topFactor, topFactor * 0.93f, ctx.Dpi);

        using var edge = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(0.55 * ctx.Dpi),
            Color = new SKColor(255, 255, 255, 18)
        };
        using var topPath = Polygon(top);
        canvas.DrawPath(topPath, edge);
    }

    private static void DrawGlassBox(SKCanvas canvas, SKSurface surface, RenderContext ctx, Box3 b)
    {
        var p = ctx.Projector;
        var top = new[]
        {
            p.Project(b.X0, b.Y0, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };
        var xFace = new[]
        {
            p.Project(b.X1, b.Y0, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1)
        };
        var yFace = new[]
        {
            p.Project(b.X0, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };

        var dx = b.X1 - b.X0;
        var dy = b.Y1 - b.Y0;
        var large = dx >= dy ? yFace : xFace;
        var end = dx >= dy ? xFace : yFace;

        using (var endPath = Polygon(end))
        using (var endPaint = new SKPaint
               {
                   IsAntialias = true,
                   Color = ctx.Theme.WallTint.WithAlpha(22)
               })
        {
            canvas.DrawPath(endPath, endPaint);
        }

        DrawFrostedFace(canvas, surface, ctx, large);

        using (var topPath = Polygon(top))
        using (var topPaint = new SKPaint
               {
                   IsAntialias = true,
                   Color = ctx.Theme.WallTint.WithAlpha(58)
               })
        {
            canvas.DrawPath(topPath, topPaint);
        }

        using (var largePath = Polygon(large))
        using (var edge = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.15 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 170)
               })
        {
            canvas.DrawPath(largePath, edge);
        }

        using (var bright = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.8 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 225)
               })
        {
            canvas.DrawLine(large[2], large[3], bright);
        }

        using (var topPath = Polygon(top))
        using (var topEdge = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(0.9 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 205)
               })
        {
            canvas.DrawPath(topPath, topEdge);
        }
    }

    private static SKImage CreateFrostedBackdrop(SKSurface surface, double dpi)
    {
        using var snapshot = surface.Snapshot();
        var info = new SKImageInfo(
            snapshot.Width,
            snapshot.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using var blurred = SKSurface.Create(info)
            ?? throw new InvalidOperationException("无法创建磨砂缓存画布");
        using var filter = SKImageFilter.CreateBlur((float)(8 * dpi), (float)(8 * dpi));
        using var paint = new SKPaint { IsAntialias = true, ImageFilter = filter };
        blurred.Canvas.Clear(SKColors.Transparent);
        blurred.Canvas.DrawImage(snapshot, 0, 0, paint);
        return blurred.Snapshot();
    }

    private static void DrawFrostedFace(SKCanvas canvas, SKSurface surface, RenderContext ctx, SKPoint[] face)
    {
        using var path = Polygon(face);
        canvas.Save();
        canvas.ClipPath(path, SKClipOperation.Intersect, true);

        if (ctx.FrostedBackdrop is { } backdrop)
        {
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(backdrop, 0, 0, paint);
        }
        else
        {
            using var snapshot = surface.Snapshot();
            using var filter = SKImageFilter.CreateBlur((float)(8 * ctx.Dpi), (float)(8 * ctx.Dpi));
            using var paint = new SKPaint { IsAntialias = true, ImageFilter = filter };
            canvas.DrawImage(snapshot, 0, 0, paint);
        }

        var topY = face.Min(q => q.Y);
        var bottomY = face.Max(q => q.Y);
        var cx = face.Average(q => q.X);
        using (var shader = SKShader.CreateLinearGradient(
                   new SKPoint(cx, topY),
                   new SKPoint(cx, bottomY),
                   new[]
                   {
                       ctx.Theme.WallTint.WithAlpha(38),
                       ctx.Theme.WallTint.WithAlpha(11)
                   },
                   SKShaderTileMode.Clamp))
        using (var tint = new SKPaint { IsAntialias = true, Shader = shader })
        {
            canvas.DrawPath(path, tint);
        }

        canvas.Restore();
    }

    private static void DrawTranslucentBox(
        SKCanvas canvas,
        RenderContext ctx,
        Box3 b,
        SKColor color,
        byte alpha)
    {
        var p = ctx.Projector;
        var top = new[]
        {
            p.Project(b.X0, b.Y0, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };
        var xFace = new[]
        {
            p.Project(b.X1, b.Y0, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1)
        };
        var yFace = new[]
        {
            p.Project(b.X0, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };

        var largeIsY = (b.X1 - b.X0) >= (b.Y1 - b.Y0);
        var large = largeIsY ? yFace : xFace;

        FillFlat(canvas, xFace, color.WithAlpha((byte)(alpha * 0.70)));
        FillFlat(canvas, yFace, color.WithAlpha(alpha));
        FillFlat(canvas, top, color.WithAlpha((byte)(alpha * 0.85)));

        if (largeIsY)
        {
            using var linePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(0.45 * ctx.Dpi),
                Color = new SKColor(0, 0, 0, 24)
            };
            for (var x = b.X0 + 0.04; x < b.X1 - 0.02; x += 0.055)
            {
                canvas.DrawLine(
                    p.Project(x, b.Y1, b.Z0),
                    p.Project(x, b.Y1, b.Z1),
                    linePaint);
            }
        }

        using var edge = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(0.7 * ctx.Dpi),
            Color = color.WithAlpha((byte)Math.Min(255, alpha + 35))
        };
        using var path = Polygon(large);
        canvas.DrawPath(path, edge);
    }

    // ---------------------------------------------------------------------
    // 基础工具
    // ---------------------------------------------------------------------

    private static SKPoint P(RenderContext ctx, double x, double y, double z) =>
        ctx.Projector.Project(x, y, z);

    private static SKPath Polygon(IReadOnlyList<SKPoint> points)
    {
        var path = new SKPath();
        if (points.Count == 0)
        {
            return path;
        }

        path.MoveTo(points[0]);
        for (var i = 1; i < points.Count; i++)
        {
            path.LineTo(points[i]);
        }
        path.Close();
        return path;
    }

    private static void FillFlat(SKCanvas canvas, IReadOnlyList<SKPoint> points, SKColor color)
    {
        using var path = Polygon(points);
        using var paint = new SKPaint { IsAntialias = true, Color = color };
        canvas.DrawPath(path, paint);
    }

    private static void FillFace(
        SKCanvas canvas,
        IReadOnlyList<SKPoint> points,
        SKColor color,
        float topFactor,
        float bottomFactor,
        double dpi)
    {
        var minY = points.Min(q => q.Y);
        var maxY = points.Max(q => q.Y);
        var cx = points.Average(q => q.X);
        using var path = Polygon(points);
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(cx, minY),
            new SKPoint(cx, maxY),
            new[] { Scale(color, topFactor), Scale(color, bottomFactor) },
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        canvas.DrawPath(path, paint);
    }

    private static void AddBox(
        List<DrawOp> ops,
        RenderContext ctx,
        Box3 box,
        SKColor color,
        float top = 1.12f,
        float x = 0.92f,
        float y = 0.74f,
        double bias = 0)
    {
        var depth = DepthOf(ctx.Projector, box) + bias;
        ops.Add(new DrawOp(depth, (canvas, surface, c) =>
            DrawSolidBox(canvas, surface, c, box, color, top, x, y)));
    }

    private static void AddGlassBox(List<DrawOp> ops, RenderContext ctx, Box3 box, double bias = 0)
    {
        var depth = DepthOf(ctx.Projector, box) + bias;
        ops.Add(new DrawOp(depth, (canvas, surface, c) => DrawGlassBox(canvas, surface, c, box)));
    }

    private static void AddLine(
        List<DrawOp> ops,
        RenderContext ctx,
        double x0,
        double y0,
        double z0,
        double x1,
        double y1,
        double z1,
        SKColor color,
        double width,
        double bias = 0)
    {
        var p0 = P(ctx, x0, y0, z0);
        var p1 = P(ctx, x1, y1, z1);
        var depth = DepthOf(ctx.Projector, new Box3(
            Math.Min(x0, x1), Math.Min(y0, y1), Math.Min(z0, z1),
            Math.Max(x0, x1), Math.Max(y0, y1), Math.Max(z0, z1))) + bias;
        ops.Add(new DrawOp(depth, (canvas, _, c) =>
        {
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(width * c.Dpi),
                Color = color
            };
            canvas.DrawLine(p0, p1, paint);
        }));
    }

    private static void AddEllipse(
        List<DrawOp> ops,
        RenderContext ctx,
        double cx,
        double cy,
        double z,
        double rx,
        double ry,
        SKColor color,
        double bias = 0,
        bool strokeOnly = false,
        double strokeWidth = 0.8)
    {
        var center = P(ctx, cx, cy, z);
        var w = (float)((rx + ry) * 0.96 * ctx.Projector.Scale);
        var h = (float)((rx + ry) * 0.55 * ctx.Projector.Scale);
        var depth = ctx.Projector.ViewDepth(cx, cy, z) + bias;
        ops.Add(new DrawOp(depth, (canvas, _, _) =>
        {
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = color,
                Style = strokeOnly ? SKPaintStyle.Stroke : SKPaintStyle.Fill,
                StrokeWidth = (float)(strokeWidth * ctx.Dpi)
            };
            var rect = new SKRect(center.X - w, center.Y - h, center.X + w, center.Y + h);
            canvas.DrawOval(rect, paint);
        }));
    }

    private static void AddGlow(
        List<DrawOp> ops,
        RenderContext ctx,
        double x,
        double y,
        double z,
        double radiusMeters,
        SKColor color,
        byte alpha,
        double bias = 0.45)
    {
        var center = P(ctx, x, y, z);
        var radius = (float)(radiusMeters * ctx.Projector.Scale);
        if (radius < 1)
        {
            return;
        }

        var depth = ctx.Projector.ViewDepth(x, y, z) + bias;
        ops.Add(new DrawOp(depth, (canvas, _, c) =>
        {
            using var shader = SKShader.CreateRadialGradient(
                center, radius,
                new[] { color.WithAlpha(alpha), color.WithAlpha(0) },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Shader = shader,
                BlendMode = SKBlendMode.Plus
            };
            canvas.DrawRect(
                new SKRect(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius),
                paint);
        }));
    }

    private static void AddCustom(
        List<DrawOp> ops,
        double depth,
        Action<SKCanvas, SKSurface, RenderContext> draw)
    {
        ops.Add(new DrawOp(depth, draw));
    }

    private static double DepthOf(FloorPlanProjector projector, Box3 b)
    {
        var cx = (b.X0 + b.X1) * 0.5;
        var cy = (b.Y0 + b.Y1) * 0.5;
        var cz = (b.Z0 + b.Z1) * 0.5;
        return projector.ViewDepth(cx, cy, cz);
    }

    private static Point2 Centroid(IReadOnlyList<Point2> polygon)
    {
        double x = 0;
        double y = 0;
        foreach (var p in polygon)
        {
            x += p.X;
            y += p.Y;
        }

        return new Point2(x / polygon.Count, y / polygon.Count);
    }

    private static SKColor Scale(SKColor color, float factor)
    {
        return new SKColor(
            (byte)Math.Clamp(color.Red * factor, 0, 255),
            (byte)Math.Clamp(color.Green * factor, 0, 255),
            (byte)Math.Clamp(color.Blue * factor, 0, 255),
            color.Alpha);
    }

    private static SKColor Mix(SKColor a, SKColor b, float t)
    {
        return new SKColor(
            (byte)Math.Clamp(a.Red + (b.Red - a.Red) * t, 0, 255),
            (byte)Math.Clamp(a.Green + (b.Green - a.Green) * t, 0, 255),
            (byte)Math.Clamp(a.Blue + (b.Blue - a.Blue) * t, 0, 255),
            a.Alpha);
    }

    private static SKColor C(uint rgb) =>
        new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static void DrawVignette(SKCanvas canvas, int w, int h, FloorPlanTheme theme)
    {
        using var shader = SKShader.CreateRadialGradient(
            new SKPoint(w * 0.5f, h * 0.43f),
            Math.Max(w, h) * 0.72f,
            new[] { theme.Vignette.WithAlpha(0), theme.Vignette.WithAlpha(105) },
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        canvas.DrawRect(0, 0, w, h, paint);
    }

    // ---------------------------------------------------------------------
    // 家具（下一段补全）
    // ---------------------------------------------------------------------

    private static void BuildFurniture(List<DrawOp> ops, FloorPlanScene scene, RenderContext ctx)
    {
        foreach (var furniture in scene.Furniture)
        {
            // 白模化：材质统一收成通透中性灰 / 白；开灯房间里的家具染暖提亮
            var f = furniture;
            if (f.Color is { } raw)
            {
                var neutral = ModelGray(raw);
                f = IsLitRoom(scene, ctx, f.X + f.W / 2, f.Y + f.D / 2)
                    ? f with { Color = WarmLit(neutral, ctx.Theme.Lamp) }
                    : f with { Color = neutral };
            }

            switch (f.Kind)
            {
                // 地毯由 DrawRugs 平铺，这里跳过；绿植 / 挂画在白模里移除
                case FurnitureKind.Rug:
                case FurnitureKind.Plant:
                case FurnitureKind.WallArt:
                    break;

                // 灯具 / 屏幕 / 镜面 / 窗帘保留专门造型
                case FurnitureKind.PendantLamp:
                    BuildPendantLamp(ops, f, ctx);
                    break;
                case FurnitureKind.FloorLamp:
                    BuildFloorLamp(ops, f, ctx);
                    break;
                case FurnitureKind.TableLamp:
                    BuildTableLamp(ops, f, ctx);
                    break;
                case FurnitureKind.Tv:
                case FurnitureKind.Monitor:
                    BuildScreenPanel(ops, f, ctx);
                    break;
                case FurnitureKind.Mirror:
                    BuildMirror(ops, f, ctx);
                    break;
                case FurnitureKind.Curtain:
                    BuildCurtain(ops, f, ctx);
                    break;

                // 家具按类型走“软胶白模”：2~4 个圆角体块，灰白配色，细节收敛
                case FurnitureKind.Bed:
                    BuildClayBed(ops, f, ctx);
                    break;
                case FurnitureKind.Sofa:
                    BuildClaySofa(ops, f, ctx);
                    break;
                case FurnitureKind.CoffeeTable:
                case FurnitureKind.DiningTable:
                    BuildClayTable(ops, f, ctx);
                    break;
                case FurnitureKind.Stool:
                case FurnitureKind.Chair:
                    BuildClaySeat(ops, f, ctx);
                    break;
                case FurnitureKind.KitchenCounter:
                    BuildClayCounter(ops, f, ctx);
                    break;
                case FurnitureKind.Fridge:
                case FurnitureKind.WashingMachine:
                    BuildClayAppliance(ops, f, ctx);
                    break;
                case FurnitureKind.Toilet:
                    BuildClayToilet(ops, f, ctx);
                    break;
                case FurnitureKind.Vanity:
                    BuildClayVanity(ops, f, ctx);
                    break;
                case FurnitureKind.Shower:
                    BuildClayTray(ops, f, ctx);
                    break;
                case FurnitureKind.AirConditioner:
                    BuildClaySlim(ops, f, ctx);
                    break;
                default:
                    BuildClayCabinet(ops, f, ctx);
                    break;
            }
        }
    }

    /// <summary>圆角盒：侧面照常绘制，顶面用真正的圆角弧线路径，替代旧的四角圆盘。</summary>
    private static void AddRoundedBox(
        List<DrawOp> ops,
        RenderContext ctx,
        Box3 box,
        SKColor color,
        double round = 0.24,
        float top = 1.05f,
        float x = 0.95f,
        float y = 0.86f)
    {
        var depth = DepthOf(ctx.Projector, box);
        ops.Add(new DrawOp(depth, (canvas, _, c) =>
            DrawClayBox(canvas, c, box, color, top, x, y, round)));
    }

    private static void DrawClayBox(
        SKCanvas canvas,
        RenderContext ctx,
        Box3 b,
        SKColor color,
        float topFactor,
        float xFactor,
        float yFactor,
        double round)
    {
        var p = ctx.Projector;
        var topCorners = new[]
        {
            p.Project(b.X0, b.Y0, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };
        var xFace = new[]
        {
            p.Project(b.X1, b.Y0, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X1, b.Y0, b.Z1)
        };
        var yFace = new[]
        {
            p.Project(b.X0, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z0),
            p.Project(b.X1, b.Y1, b.Z1),
            p.Project(b.X0, b.Y1, b.Z1)
        };

        FillFace(canvas, yFace, color, yFactor * 0.96f, yFactor * 0.72f, ctx.Dpi);
        FillFace(canvas, xFace, color, xFactor, xFactor * 0.78f, ctx.Dpi);

        // 圆角顶面：半径受最短边约束，避免弧线翻卷
        var minEdgePx = Math.Min(Dist(topCorners[0], topCorners[1]),
            Math.Min(Dist(topCorners[1], topCorners[2]),
            Math.Min(Dist(topCorners[2], topCorners[3]), Dist(topCorners[3], topCorners[0]))));
        var radius = (float)Math.Min(
            Math.Min(b.X1 - b.X0, b.Y1 - b.Y0) * round * p.Scale * p.Zoom,
            minEdgePx * 0.34f);

        using var topPath = radius >= 2f
            ? RoundedQuadPath(topCorners, radius)
            : Polygon(topCorners);
        var minY = topCorners.Min(q => q.Y);
        var maxY = topCorners.Max(q => q.Y);
        var cx = topCorners.Average(q => q.X);
        using (var shader = SKShader.CreateLinearGradient(
                   new SKPoint(cx, minY),
                   new SKPoint(cx, maxY),
                   new[] { Scale(color, topFactor), Scale(color, topFactor * 0.93f) },
                   SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
        {
            canvas.DrawPath(topPath, paint);
        }

        using (var edge = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(0.55 * ctx.Dpi),
                   Color = new SKColor(255, 255, 255, 22)
               })
        {
            canvas.DrawPath(topPath, edge);
        }
    }

    private static float Dist(SKPoint a, SKPoint b) =>
        (float)Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    /// <summary>四边形圆角路径：每个角用 ArcTo 圆弧过渡，切掉尖角。</summary>
    private static SKPath RoundedQuadPath(SKPoint[] pts, float radius)
    {
        var path = new SKPath();
        static SKPoint EdgePoint(SKPoint from, SKPoint to, float dist)
        {
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            var len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f)
            {
                return from;
            }

            var t = Math.Min(dist / len, 0.5f);
            return new SKPoint(from.X + dx * t, from.Y + dy * t);
        }

        path.MoveTo(EdgePoint(pts[0], pts[1], radius));
        for (var i = 1; i <= pts.Length; i++)
        {
            var corner = pts[i % pts.Length];
            var next = pts[(i + 1) % pts.Length];
            path.ArcTo(corner, EdgePoint(corner, next, radius), radius);
        }

        path.Close();
        return path;
    }

    /// <summary>
    /// 家具的四档朝向坐标系：以包围盒中心为轴，按 0/90/180/270 顺时针把局部坐标 (u,v)
    /// 映射回世界坐标，这样靠背、床头这些不对称细节会跟着一起转。
    /// </summary>
    private readonly record struct FurnitureFrame(double Cx, double Cy, double Length, double Depth, int Angle)
    {
        public static FurnitureFrame Of(FurnitureSpec f)
        {
            var angle = ((int)Math.Round(f.Rotation / 90d) * 90) % 360;
            if (angle < 0)
            {
                angle += 360;
            }

            var sideways = angle is 90 or 270;
            return new FurnitureFrame(
                f.X + f.W / 2,
                f.Y + f.D / 2,
                sideways ? f.D : f.W,
                sideways ? f.W : f.D,
                angle);
        }

        public (double X, double Y) Map(double u, double v)
        {
            var lu = u - Length / 2;
            var lv = v - Depth / 2;
            return Angle switch
            {
                90 => (Cx - lv, Cy + lu),
                180 => (Cx - lu, Cy - lv),
                270 => (Cx + lv, Cy - lu),
                _ => (Cx + lu, Cy + lv)
            };
        }

        public Box3 Box(double u0, double v0, double z0, double u1, double v1, double z1)
        {
            var (ax, ay) = Map(u0, v0);
            var (bx, by) = Map(u1, v1);
            return new Box3(
                Math.Min(ax, bx), Math.Min(ay, by), z0,
                Math.Max(ax, bx), Math.Max(ay, by), z1);
        }
    }

    private static void BuildClayBed(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddRoundedBox(ops, ctx, fr.Box(0, 0, 0, l, d, 0.28), Scale(body, 0.96f), 0.18);
        AddRoundedBox(ops, ctx, fr.Box(0.04, 0.06, 0.28, l - 0.04, d - 0.05, 0.46), Scale(body, 1.10f), 0.20);
        AddRoundedBox(ops, ctx, fr.Box(0.08, 0.10, 0.46, l * 0.46, 0.42, 0.58), Scale(body, 1.22f), 0.32);
        AddRoundedBox(ops, ctx, fr.Box(l - l * 0.46, 0.10, 0.46, l - 0.08, 0.42, 0.58), Scale(body, 1.22f), 0.32);
        AddRoundedBox(ops, ctx, fr.Box(-0.02, -0.06, 0, l + 0.02, 0.06, 0.90), Scale(body, 0.98f), 0.30);
    }

    private static void BuildClaySofa(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        // 靠背固定贴局部 v=0 那侧，旋转时整组一起转（0/90/180/270 四档各自成一个朝向）
        AddRoundedBox(ops, ctx, fr.Box(0, 0, 0, l, d, 0.38), body, 0.18);
        AddRoundedBox(ops, ctx, fr.Box(0, 0, 0.38, l, 0.24, 0.74), Scale(body, 1.04f), 0.22);
        AddRoundedBox(ops, ctx, fr.Box(0, 0, 0, 0.18, d, 0.58), Scale(body, 1.06f), 0.24);
        AddRoundedBox(ops, ctx, fr.Box(l - 0.18, 0, 0, l, d, 0.58), Scale(body, 1.06f), 0.24);
    }

    private static void BuildClayTable(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var body = f.Color ?? C(0xC9CDD3);
        var topZ = Math.Max(0.45, f.H);

        // 餐桌是长条桌：圆角要收得很紧，不然短边一圆就成了椭圆/跑道形
        var isDining = f.Kind == FurnitureKind.DiningTable;
        var corner = isDining
            ? Math.Min(0.06, Math.Min(f.W, f.D) * 0.08)
            : Math.Min(0.30, Math.Min(f.W, f.D) * 0.5);

        AddRoundedBox(ops, ctx, new Box3(x0, y0, topZ - 0.05, x1, y1, topZ), Scale(body, 1.10f), corner);
        AddRoundedBox(
            ops, ctx,
            new Box3(x0 + f.W * 0.32, y0 + f.D * 0.32, 0, x1 - f.W * 0.32, y1 - f.D * 0.32, topZ - 0.05),
            Scale(body, 0.94f), corner * 0.8);
    }

    private static void BuildClaySeat(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var body = f.Color ?? C(0xC9CDD3);
        var isChair = f.Kind == FurnitureKind.Chair;
        var topZ = Math.Max(0.42, f.H);

        AddRoundedBox(ops, ctx, new Box3(x0, y0, topZ - 0.06, x1, y1, topZ), Scale(body, 1.10f), 0.34);
        AddRoundedBox(
            ops, ctx,
            new Box3(x0 + f.W * 0.30, y0 + f.D * 0.30, 0, x1 - f.W * 0.30, y1 - f.D * 0.30, topZ - 0.06),
            Scale(body, 0.94f), 0.26);
        if (isChair)
        {
            AddRoundedBox(ops, ctx, new Box3(x0 + 0.02, y0, topZ - 0.06, x1 - 0.02, y0 + 0.05, topZ + 0.30), Scale(body, 1.04f), 0.40);
        }
    }

    private static void BuildClayCounter(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, 0, f.X + f.W, f.Y + f.D, Math.Max(0.3, f.H - 0.04)), body, 0.16);
        AddRoundedBox(
            ops, ctx,
            new Box3(f.X - 0.015, f.Y - 0.015, Math.Max(0.3, f.H - 0.04), f.X + f.W + 0.015, f.Y + f.D + 0.015, f.H),
            Scale(body, 1.12f), 0.20);
    }

    private static void BuildClayAppliance(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEC, 0xEE, 0xF0);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H), body, 0.14);
        // 门缝细线，保持一点产品感
        AddLine(
            ops, ctx,
            f.X + 0.02, f.Y + f.D, f.Z + f.H * 0.55,
            f.X + f.W - 0.02, f.Y + f.D, f.Z + f.H * 0.55,
            Scale(body, 0.82f).WithAlpha(120), 0.7, 0.03);
    }

    private static void BuildClayToilet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEDEFF1);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, 0, f.X + f.W, f.Y + f.D, 0.38), body, 0.26);
        AddRoundedBox(ops, ctx, new Box3(f.X + 0.04, f.Y + f.D - 0.16, 0.38, f.X + f.W - 0.04, f.Y + f.D, 0.44), Scale(body, 1.02f), 0.30);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, 0.30, f.X + f.W, f.Y + 0.16, 0.70), body, 0.18);
    }

    private static void BuildClayVanity(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xE6E9EC);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, 0, f.X + f.W, f.Y + f.D, Math.Max(0.3, f.H - 0.05)), body, 0.16);
        AddRoundedBox(
            ops, ctx,
            new Box3(f.X - 0.01, f.Y - 0.01, Math.Max(0.3, f.H - 0.05), f.X + f.W + 0.01, f.Y + f.D + 0.01, f.H),
            Scale(body, 1.06f), 0.22);
    }

    private static void BuildClayTray(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = Scale(f.Color ?? C(0xDDE2E2), 1.0f);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + Math.Max(0.05, f.H)), Scale(body, 1.04f), 0.30);
    }

    private static void BuildClaySlim(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEDEFF1);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H), body, 0.38);
    }

    private static void BuildClayCabinet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        AddRoundedBox(ops, ctx, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H), body, 0.14);
        // 顶盖略浅一点，体块更有层次
        if (f.H > 0.4)
        {
            AddRoundedBox(
                ops, ctx,
                new Box3(f.X + 0.015, f.Y + 0.015, f.Z + f.H - 0.035, f.X + f.W - 0.015, f.Y + f.D - 0.015, f.Z + f.H),
                Scale(body, 1.08f), 0.24);
        }
    }

    /// <summary>
    /// 白模体块：一个圆角化的简单盒子，顶面四角补圆让轮廓圆润，不再画家具细节。
    /// </summary>
    private static void BuildSimpleMass(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xC9CDD3);
        var box = new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H);
        var top = Scale(color, 1.05f);
        AddBox(ops, ctx, box, color, 1.05f, 0.95f, 0.86f);

        if (f.H > 0.06 && f.W > 0.12 && f.D > 0.12)
        {
            var radius = (float)(Math.Min(f.W, f.D) * 0.26 * ctx.Projector.Scale * ctx.Projector.Zoom);
            if (radius > 2f)
            {
                var corners = new[]
                {
                    (f.X, f.Y),
                    (f.X + f.W, f.Y),
                    (f.X + f.W, f.Y + f.D),
                    (f.X, f.Y + f.D)
                };
                var topZ = f.Z + f.H;
                AddCustom(ops, DepthOf(ctx.Projector, box) + 0.02, (canvas, _, c) =>
                {
                    using var paint = new SKPaint { IsAntialias = true, Color = top };
                    foreach (var (cx, cy) in corners)
                    {
                        canvas.DrawCircle(P(c, cx, cy, topZ), radius, paint);
                    }
                });
            }
        }
    }

    /// <summary>屏幕类白模：细面板 + 一块深色屏面，不画电视柜细节。</summary>
    private static void BuildScreenPanel(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        AddBox(ops, ctx, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H),
            f.Color ?? C(0x1A1D22), 1.05f, 0.95f, 0.86f);
    }

    private static void BuildBed(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var wood = f.Color ?? C(0x8B6B4F);

        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, 0.26), wood, 1.10f, 0.90f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.04, 0.26, x1 - 0.03, y1 - 0.04, 0.46),
            C(0xE8E2D8), 1.06f, 0.93f, 0.84f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.55, 0.46, x1 - 0.03, y1 - 0.03, 0.56),
            C(0xD9D2C6), 1.05f, 0.92f, 0.82f);
        AddBox(ops, ctx, new Box3(x0 - 0.02, y0 - 0.06, 0, x1 + 0.02, y0 + 0.06, 0.95),
            wood, 1.10f, 0.88f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 + 0.12, y0 + 0.10, 0.46, x0 + 0.68, y0 + 0.40, 0.58),
            C(0xF2EDE4), 1.04f, 0.95f, 0.88f);
        AddBox(ops, ctx, new Box3(x1 - 0.68, y0 + 0.10, 0.46, x1 - 0.12, y0 + 0.40, 0.58),
            C(0xF2EDE4), 1.04f, 0.95f, 0.88f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y1 - 0.55, 0.56, x1 - 0.03, y1 - 0.20, 0.62),
            C(0xB9A98E), 1.06f, 0.92f, 0.82f);
        AddLine(ops, ctx, x0 + 0.05, y0 + 0.82, 0.575, x1 - 0.05, y0 + 0.82, 0.575,
            wood.WithAlpha(70), 0.8, 0.02);
    }

    private static void BuildNightstand(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x8E6E50);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.10f, 0.90f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H, x1 + 0.01, y1 + 0.01, f.H + 0.04),
            Scale(color, 1.18f), 1.08f, 0.92f, 0.78f);

        var z = f.H * 0.55;
        AddLine(ops, ctx, x1 + 0.002, y0 + 0.04, z, x1 + 0.002, y1 - 0.04, z,
            new SKColor(0, 0, 0, 55), 0.7, 0.02);
        AddBox(ops, ctx,
            new Box3(x1 - 0.005, (y0 + y1) / 2 - 0.025, z - 0.02, x1 + 0.02, (y0 + y1) / 2 + 0.025, z + 0.02),
            C(0xC9A46A), 1.2f, 0.92f, 0.76f, 0.03);
    }

    private static void BuildDresser(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x9A7A5A);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.10f, 0.90f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H, x1 + 0.01, y1 + 0.01, f.H + 0.035),
            Scale(color, 1.16f), 1.08f, 0.92f, 0.78f);

        for (var i = 0; i < 3; i++)
        {
            var z = f.H * (0.20 + i * 0.24);
            AddLine(ops, ctx, x1 + 0.002, y0 + 0.05, z, x1 + 0.002, y1 - 0.05, z,
                new SKColor(0, 0, 0, 55), 0.7, 0.02);
            AddBox(ops, ctx,
                new Box3(x1 - 0.005, (y0 + y1) / 2 - 0.025, z - 0.018, x1 + 0.018, (y0 + y1) / 2 + 0.025, z + 0.018),
                C(0xC9A46A), 1.2f, 0.92f, 0.76f, 0.03);
        }
    }

    private static void BuildSofa(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x8C8F86);
        var leg = C(0x4A382A);
        var angle = ((int)Math.Round(f.Rotation / 90d) * 90) % 360;
        if (angle < 0)
        {
            angle += 360;
        }

        var sideways = angle is 90 or 270;
        var length = sideways ? f.D : f.W;
        var depth = sideways ? f.W : f.D;
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;

        (double X, double Y) Map(double u, double v)
        {
            var lu = u - length / 2;
            var lv = v - depth / 2;
            return angle switch
            {
                90 => (cx + lv, cy + lu),
                180 => (cx - lu, cy - lv),
                270 => (cx - lv, cy - lu),
                _ => (cx + lu, cy + lv)
            };
        }

        void LocalBox(
            double u0,
            double v0,
            double z0,
            double u1,
            double v1,
            double z1,
            SKColor fill,
            float top,
            float x,
            float y,
            float alpha = 1f)
        {
            var (ax, ay) = Map(u0, v0);
            var (bx, by) = Map(u1, v1);
            AddBox(ops, ctx,
                new Box3(Math.Min(ax, bx), Math.Min(ay, by), z0, Math.Max(ax, bx), Math.Max(ay, by), z1),
                fill, top, x, y, alpha);
        }

        foreach (var (lu, lv) in new[]
                 {
                     (0.06, 0.06),
                     (length - 0.12, 0.06),
                     (0.06, depth - 0.12),
                     (length - 0.12, depth - 0.12)
                 })
        {
            LocalBox(lu, lv, 0, lu + 0.06, lv + 0.06, 0.12, leg, 1.05f, 0.86f, 0.7f);
        }

        LocalBox(0, 0, 0.12, length, depth, 0.34, color, 1.10f, 0.90f, 0.74f);
        LocalBox(0, depth - 0.18, 0.34, length, depth, 0.84, color, 1.10f, 0.90f, 0.74f);
        LocalBox(0, 0, 0.34, 0.15, depth, 0.60, color, 1.08f, 0.90f, 0.74f);
        LocalBox(length - 0.15, 0, 0.34, length, depth, 0.60, color, 1.08f, 0.90f, 0.74f);

        var mid = length / 2;
        LocalBox(0.17, 0.06, 0.34, mid - 0.03, depth - 0.22, 0.46, C(0xA6A89D), 1.06f, 0.93f, 0.84f);
        LocalBox(mid + 0.03, 0.06, 0.34, length - 0.17, depth - 0.22, 0.46, C(0xA6A89D), 1.06f, 0.93f, 0.84f);
        LocalBox(0.19, depth - 0.30, 0.46, mid - 0.05, depth - 0.18, 0.76, C(0xA6A89D), 1.06f, 0.92f, 0.82f);
        LocalBox(mid + 0.05, depth - 0.30, 0.46, length - 0.19, depth - 0.18, 0.76, C(0xA6A89D), 1.06f, 0.92f, 0.82f);
        LocalBox(0.22, depth - 0.42, 0.46, 0.60, depth - 0.26, 0.68, C(0xC9A46A), 1.10f, 0.92f, 0.82f);
        LocalBox(length - 0.60, depth - 0.42, 0.46, length - 0.22, depth - 0.26, 0.68, C(0xB9B0A2), 1.10f, 0.92f, 0.82f);
        LocalBox(length - 0.16, 0.12, 0.60, length + 0.03, depth - 0.12, 0.635, C(0xC9A46A), 1.12f, 0.92f, 0.80f);
    }

    private static void BuildCoffeeTable(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x7A5C44);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0.32, x1, y1, 0.38), color, 1.12f, 0.92f, 0.76f);
        AddBox(ops, ctx, new Box3(x0 + 0.04, y0 + 0.04, 0.10, x1 - 0.04, y1 - 0.04, 0.13),
            Scale(color, 0.85f), 1.05f, 0.86f, 0.72f);

        foreach (var (lx, ly) in new[]
                 {
                     (x0 + 0.05, y0 + 0.05),
                     (x1 - 0.10, y0 + 0.05),
                     (x0 + 0.05, y1 - 0.10),
                     (x1 - 0.10, y1 - 0.10)
                 })
        {
            AddBox(ops, ctx, new Box3(lx, ly, 0, lx + 0.05, ly + 0.05, 0.32), color, 1.04f, 0.84f, 0.70f);
        }

        AddBox(ops, ctx, new Box3(x0 + 0.18, y0 + 0.14, 0.38, x0 + 0.52, y0 + 0.34, 0.415),
            C(0xC25B4E), 1.15f, 0.92f, 0.8f);
        AddBox(ops, ctx, new Box3(x0 + 0.22, y0 + 0.16, 0.415, x0 + 0.50, y0 + 0.32, 0.435),
            C(0xE8DFD0), 1.1f, 0.94f, 0.86f);
        AddEllipse(ops, ctx, x1 - 0.25, y0 + 0.28, 0.39, 0.09, 0.07, C(0xD9D2C6), 0.03);
    }

    private static void BuildTvCabinet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x6E523C);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.10f, 0.90f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H, x1 + 0.01, y1 + 0.01, f.H + 0.03),
            Scale(color, 1.16f), 1.08f, 0.92f, 0.78f);

        for (var i = 1; i <= 2; i++)
        {
            var x = x0 + f.W * i / 3;
            AddLine(ops, ctx, x, y1 + 0.002, 0.06, x, y1 + 0.002, f.H - 0.04,
                new SKColor(0, 0, 0, 55), 0.7, 0.02);
        }

        AddBox(ops, ctx, new Box3(x0 + 0.12, y1 - 0.02, 0.51, x1 - 0.12, y1 + 0.06, 0.58),
            C(0x2A2D31), 1.15f, 0.9f, 0.78f);
    }

    private static void BuildTv(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var z0 = f.Z;
        var z1 = f.Z + f.H;

        if (f.W < f.D)
        {
            // 竖向电视：屏幕朝 +X，适合挂在客厅左墙。
            AddBox(ops, ctx, new Box3(x0, y0, z0, x1, y1, z1), C(0x1A1D22), 1.12f, 0.92f, 0.78f, 0.55);
            AddBox(ops, ctx,
                new Box3(x1, y0 + 0.04, z0 + 0.04, x1 + 0.012, y1 - 0.04, z1 - 0.04),
                C(0x0E1A24), 1.20f, 1.05f, 0.95f, 0.58);
            AddBox(ops, ctx,
                new Box3(x1 + 0.012, y1 - 0.09, z0 + 0.02, x1 + 0.020, y1 - 0.07, z0 + 0.04),
                C(0xE05A4E), 1.2f, 1.0f, 0.9f, 0.6);
            return;
        }

        AddBox(ops, ctx, new Box3(x0, y0, z0, x1, y0 + 0.05, z1), C(0x1A1D22), 1.12f, 0.92f, 0.78f, 0.55);
        AddBox(ops, ctx,
            new Box3(x0 + 0.04, y0 + 0.05, z0 + 0.04, x1 - 0.04, y0 + 0.066, z1 - 0.04),
            C(0x0E1A24), 1.20f, 1.05f, 0.95f, 0.58);
        AddBox(ops, ctx,
            new Box3(x1 - 0.07, y0 + 0.066, z0 + 0.02, x1 - 0.05, y0 + 0.074, z0 + 0.04),
            C(0xE05A4E), 1.2f, 1.0f, 0.9f, 0.6);
    }

    private static void BuildDiningTable(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x8A6748);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, f.H - 0.04, x1, y1, f.H), color, 1.12f, 0.92f, 0.76f);

        foreach (var (lx, ly) in new[]
                 {
                     (x0 + 0.06, y0 + 0.06),
                     (x1 - 0.12, y0 + 0.06),
                     (x0 + 0.06, y1 - 0.12),
                     (x1 - 0.12, y1 - 0.12)
                 })
        {
            AddBox(ops, ctx, new Box3(lx, ly, 0, lx + 0.06, ly + 0.06, f.H - 0.04),
                Scale(color, 0.88f), 1.05f, 0.86f, 0.72f);
        }

        AddBox(ops, ctx, new Box3(x0 + 0.10, y0 + 0.22, f.H, x1 - 0.10, y0 + 0.50, f.H + 0.006),
            C(0xE8DFD0), 1.10f, 0.94f, 0.86f);
        AddEllipse(ops, ctx, (x0 + x1) / 2, (y0 + y1) / 2, f.H + 0.012, 0.13, 0.09,
            C(0xD9D2C6), 0.03);
    }

    private static void BuildStool(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x6F523A);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, f.H - 0.05, x1, y1, f.H), color, 1.12f, 0.92f, 0.76f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.03, f.H, x1 - 0.03, y1 - 0.03, f.H + 0.035),
            Scale(color, 1.10f), 1.10f, 0.94f, 0.84f);

        foreach (var (lx, ly) in new[]
                 {
                     (x0 + 0.04, y0 + 0.04),
                     (x1 - 0.08, y0 + 0.04),
                     (x0 + 0.04, y1 - 0.08),
                     (x1 - 0.08, y1 - 0.08)
                 })
        {
            AddBox(ops, ctx, new Box3(lx, ly, 0, lx + 0.04, ly + 0.04, f.H - 0.05),
                Scale(color, 0.82f), 1.05f, 0.85f, 0.70f);
        }
    }

    private static void BuildChair(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x5E5F5A);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, f.H - 0.06, x1, y1, f.H), color, 1.12f, 0.92f, 0.76f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.03, f.H, x1 - 0.03, y1 - 0.03, f.H + 0.04),
            Scale(color, 1.10f), 1.10f, 0.94f, 0.84f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y1 - 0.08, f.H, x1 - 0.03, y1, f.H + 0.50),
            Scale(color, 0.95f), 1.10f, 0.90f, 0.74f);

        foreach (var (lx, ly) in new[]
                 {
                     (x0 + 0.03, y0 + 0.03),
                     (x1 - 0.07, y0 + 0.03),
                     (x0 + 0.03, y1 - 0.07),
                     (x1 - 0.07, y1 - 0.07)
                 })
        {
            AddBox(ops, ctx, new Box3(lx, ly, 0, lx + 0.04, ly + 0.04, f.H - 0.06),
                Scale(color, 0.80f), 1.05f, 0.85f, 0.70f);
        }
    }

    private static void BuildKitchenCounter(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xB9B3A6);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H - 0.06), color, 1.10f, 0.90f, 0.72f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H - 0.06, x1 + 0.01, y1 + 0.01, f.H),
            Scale(color, 1.18f), 1.10f, 0.94f, 0.82f);

        for (var x = x0 + 0.55; x < x1 - 0.05; x += 0.55)
        {
            AddLine(ops, ctx, x, y1 + 0.002, 0.06, x, y1 + 0.002, f.H - 0.12,
                new SKColor(0, 0, 0, 55), 0.7, 0.02);
            AddBox(ops, ctx, new Box3(x - 0.02, y1 + 0.002, 0.62, x + 0.02, y1 + 0.02, 0.66),
                C(0xC9A46A), 1.2f, 0.92f, 0.76f, 0.03);
        }

        var sinkX = x0 + 0.42;
        var sinkY = y0 + 0.27;
        AddEllipse(ops, ctx, sinkX, sinkY, f.H + 0.006, 0.20, 0.14, C(0x3A4448), 0.03);
        AddEllipse(ops, ctx, sinkX, sinkY, f.H + 0.007, 0.21, 0.15, C(0xD8DCDA), 0.032,
            strokeOnly: true, strokeWidth: 0.9);

        AddBox(ops, ctx, new Box3(sinkX - 0.014, y0 + 0.06, f.H, sinkX + 0.014, y0 + 0.12, f.H + 0.22),
            C(0x8C9698), 1.15f, 0.9f, 0.78f);
        AddBox(ops, ctx, new Box3(sinkX - 0.012, y0 + 0.12, f.H + 0.19, sinkX + 0.012, y0 + 0.30, f.H + 0.22),
            C(0x8C9698), 1.15f, 0.9f, 0.78f);

        var stoveX0 = x0 + 1.02;
        var stoveX1 = x0 + 1.56;
        AddBox(ops, ctx, new Box3(stoveX0, y0 + 0.06, f.H + 0.002, stoveX1, y0 + 0.48, f.H + 0.014),
            C(0x22262A), 1.18f, 0.92f, 0.80f);
        AddEllipse(ops, ctx, stoveX0 + 0.16, y0 + 0.24, f.H + 0.018, 0.10, 0.08, C(0x3A4045), 0.04);
        AddEllipse(ops, ctx, stoveX1 - 0.14, y0 + 0.24, f.H + 0.018, 0.10, 0.08, C(0x3A4045), 0.04);

        AddBox(ops, ctx, new Box3(x0 + 0.04, y0 + 0.10, f.H, x0 + 0.16, y0 + 0.42, f.H + 0.018),
            C(0x9A7A5A), 1.12f, 0.92f, 0.78f);
        AddEllipse(ops, ctx, x1 - 0.12, y0 + 0.20, f.H + 0.02, 0.07, 0.06, C(0xE8DFD0), 0.04);
        AddBox(ops, ctx, new Box3(x1 - 0.28, y0 + 0.08, f.H, x1 - 0.16, y0 + 0.20, f.H + 0.12),
            C(0xC9A46A), 1.12f, 0.92f, 0.80f);
    }

    private static void BuildFridge(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xD7D9D6);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.10f, 0.92f, 0.80f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H, x1 + 0.01, y1 + 0.01, f.H + 0.025),
            Scale(color, 1.08f), 1.08f, 0.94f, 0.82f);

        var mid = (x0 + x1) / 2;
        AddLine(ops, ctx, mid, y1 + 0.002, 0.04, mid, y1 + 0.002, f.H - 0.06,
            new SKColor(0, 0, 0, 50), 0.8, 0.02);
        AddLine(ops, ctx, x0 + 0.04, y1 + 0.002, f.H * 0.68, x1 - 0.04, y1 + 0.002, f.H * 0.68,
            new SKColor(0, 0, 0, 45), 0.8, 0.02);
        AddBox(ops, ctx, new Box3(mid + 0.06, y1 + 0.002, f.H * 0.76, mid + 0.10, y1 + 0.025, f.H * 0.93),
            C(0x9EA3A2), 1.2f, 0.92f, 0.78f, 0.03);
    }

    private static void BuildToilet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xE4E6E4);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0 + 0.02, y0, 0.28, x1 - 0.02, y0 + 0.18, 0.78),
            color, 1.10f, 0.94f, 0.84f);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.18, 0, x1 - 0.03, y1, 0.36),
            color, 1.08f, 0.92f, 0.82f);

        var cx = (x0 + x1) / 2;
        var cy = y0 + 0.40;
        AddEllipse(ops, ctx, cx, cy, 0.37, 0.17, 0.20, C(0xF6F7F5), 0.03);
        AddEllipse(ops, ctx, cx, cy, 0.378, 0.10, 0.13, C(0xC9D1D0), 0.035);
        AddEllipse(ops, ctx, cx, cy, 0.395, 0.19, 0.22, C(0xDDE2E2), 0.04, strokeOnly: true, strokeWidth: 0.9);
        AddBox(ops, ctx, new Box3(cx - 0.06, y0 + 0.06, 0.78, cx + 0.06, y0 + 0.12, 0.80),
            C(0xC9CFCE), 1.15f, 0.92f, 0.8f);
    }

    private static void BuildVanity(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xE4E6E4);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H - 0.04), color, 1.08f, 0.92f, 0.82f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H - 0.04, x1 + 0.01, y1 + 0.01, f.H),
            Scale(color, 1.12f), 1.08f, 0.94f, 0.84f);

        AddLine(ops, ctx, x0 + 0.06, y1 + 0.002, 0.06, x0 + 0.06, y1 + 0.002, f.H - 0.10,
            new SKColor(0, 0, 0, 45), 0.7, 0.02);
        AddLine(ops, ctx, x1 - 0.08, y1 + 0.002, 0.06, x1 - 0.08, y1 + 0.002, f.H - 0.10,
            new SKColor(0, 0, 0, 45), 0.7, 0.02);

        var cx = (x0 + x1) / 2;
        var cy = y0 + 0.26;
        AddEllipse(ops, ctx, cx, cy, f.H + 0.006, 0.16, 0.12, C(0xEDF1F0), 0.03);
        AddEllipse(ops, ctx, cx, cy, f.H + 0.008, 0.115, 0.085, C(0xB9C6C7), 0.035);
        AddBox(ops, ctx, new Box3(cx - 0.012, y0 + 0.05, f.H, cx + 0.012, y0 + 0.10, f.H + 0.18),
            C(0x8C9698), 1.15f, 0.9f, 0.78f);
        AddBox(ops, ctx, new Box3(cx - 0.010, y0 + 0.10, f.H + 0.15, cx + 0.010, y0 + 0.23, f.H + 0.18),
            C(0x8C9698), 1.15f, 0.9f, 0.78f);

        AddBox(ops, ctx, new Box3(x1 - 0.18, y1 + 0.01, 0.54, x1 - 0.04, y1 + 0.05, 0.66),
            C(0xE8DFD0), 1.12f, 0.94f, 0.84f);
    }

    private static void BuildMirror(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var z0 = f.Z;
        var z1 = f.Z + f.H;
        AddBox(ops, ctx, new Box3(x0, y0, z0, x1, y0 + 0.04, z1), C(0x6B4E36), 1.10f, 0.90f, 0.74f, 0.45);
        AddBox(ops, ctx,
            new Box3(x0 + 0.04, y0 + 0.04, z0 + 0.04, x1 - 0.04, y0 + 0.05, z1 - 0.04),
            f.Color ?? C(0x9FC4D6), 1.22f, 1.04f, 0.95f, 0.48);
        AddLine(ops, ctx, x0 + 0.08, y0 + 0.052, z0 + 0.10, x1 - 0.10, y0 + 0.052, z1 - 0.10,
            new SKColor(255, 255, 255, 65), 1.4, 0.5);
    }

    private static void BuildShower(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xDDE2E2);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.08f, 0.92f, 0.82f);
        AddGlassBox(ops, ctx,
            new Box3(x1 - 0.03, y0, 0, x1, y1, 2.0), 0.18);

        var cx = (x0 + x1) / 2;
        AddBox(ops, ctx, new Box3(cx - 0.08, y0 + 0.02, 1.92, cx + 0.08, y0 + 0.08, 2.0),
            C(0x8C9698), 1.16f, 0.92f, 0.78f);
        AddBox(ops, ctx, new Box3(cx - 0.02, y0 + 0.08, 1.95, cx + 0.02, y0 + 0.26, 1.98),
            C(0x8C9698), 1.16f, 0.92f, 0.78f);

        for (var i = -1; i <= 1; i++)
        {
            AddLine(ops, ctx, cx + i * 0.12, y0 + 0.26, 1.90, cx + i * 0.12, y0 + 0.26, 0.10,
                new SKColor(150, 205, 225, 55), 1.0, 0.02);
        }

        AddBox(ops, ctx, new Box3(x0 + 0.05, y1 - 0.24, 1.18, x0 + 0.30, y1 - 0.10, 1.21),
            C(0xD8DCDA), 1.1f, 0.92f, 0.8f);
        AddBox(ops, ctx, new Box3(x0 + 0.09, y1 - 0.20, 1.21, x0 + 0.14, y1 - 0.14, 1.37),
            C(0xC25B4E), 1.12f, 0.92f, 0.8f);
    }

    private static void BuildWashingMachine(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0xD7D9D6);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, f.H), color, 1.10f, 0.92f, 0.80f);
        AddBox(ops, ctx, new Box3(x0 - 0.01, y0 - 0.01, f.H, x1 + 0.01, y1 + 0.01, f.H + 0.025),
            Scale(color, 1.08f), 1.08f, 0.94f, 0.82f);
        AddLine(ops, ctx, x0 + 0.04, y1 + 0.002, f.H * 0.88, x1 - 0.04, y1 + 0.002, f.H * 0.88,
            new SKColor(0, 0, 0, 45), 0.7, 0.02);

        var center = P(ctx, (x0 + x1) / 2, y1 + 0.006, 0.45);
        var radius = (float)(0.17 * ctx.Projector.Scale);
        var depth = DepthOf(ctx.Projector, new Box3(x0, y0, 0, x1, y1, f.H)) + 0.4;
        AddCustom(ops, depth, (canvas, _, c) =>
        {
            using (var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(2.0 * c.Dpi), Color = C(0x6C7474) })
            {
                canvas.DrawCircle(center, radius, ring);
            }
            using (var glass = new SKPaint { IsAntialias = true, Color = C(0x8FA9AF) })
            {
                canvas.DrawCircle(center, radius * 0.82f, glass);
            }
            using (var inner = new SKPaint { IsAntialias = true, Color = C(0x53666C) })
            {
                canvas.DrawCircle(center, radius * 0.56f, inner);
            }
        });
    }

    private static void BuildDesk(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x8A6748);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        AddBox(ops, ctx, new Box3(x0, y0, f.H - 0.04, x1, y1, f.H), color, 1.12f, 0.92f, 0.76f);
        AddBox(ops, ctx, new Box3(x0, y0, 0.48, x0 + 0.28, y1, f.H - 0.04),
            Scale(color, 0.92f), 1.08f, 0.90f, 0.74f);

        foreach (var (lx, ly) in new[]
                 {
                     (x0 + 0.06, y0 + 0.05),
                     (x1 - 0.12, y0 + 0.05),
                     (x0 + 0.06, y1 - 0.11),
                     (x1 - 0.12, y1 - 0.11)
                 })
        {
            AddBox(ops, ctx, new Box3(lx, ly, 0, lx + 0.06, ly + 0.06, f.H - 0.04),
                Scale(color, 0.82f), 1.05f, 0.86f, 0.70f);
        }

        AddLine(ops, ctx, x1 - 0.26, y1 + 0.002, 0.52, x1 - 0.26, y1 + 0.002, 0.68,
            new SKColor(0, 0, 0, 45), 0.7, 0.02);
        AddBox(ops, ctx, new Box3(x1 - 0.28, y1 + 0.002, 0.58, x1 - 0.24, y1 + 0.022, 0.62),
            C(0xC9A46A), 1.2f, 0.92f, 0.76f, 0.03);

        AddBox(ops, ctx, new Box3(x0 + 0.34, y1 - 0.28, f.H, x0 + 0.68, y1 - 0.12, f.H + 0.014),
            C(0x2A2D31), 1.18f, 0.92f, 0.80f);
        AddBox(ops, ctx, new Box3(x0 + 0.04, y0 + 0.10, f.H, x0 + 0.24, y0 + 0.30, f.H + 0.006),
            C(0xF2EDE4), 1.10f, 0.95f, 0.88f);
        AddBox(ops, ctx, new Box3(x0 + 0.70, y1 - 0.22, f.H, x0 + 0.78, y1 - 0.14, f.H + 0.09),
            C(0xE8DFD0), 1.12f, 0.94f, 0.84f);
    }

    private static void BuildMonitor(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var z0 = f.Z;
        var z1 = f.Z + f.H;
        var cx = (x0 + x1) / 2;
        AddBox(ops, ctx, new Box3(cx - 0.10, y0 + 0.04, z0, cx + 0.10, y0 + 0.16, z0 + 0.02),
            C(0x2A2D31), 1.15f, 0.92f, 0.78f, 0.05);
        AddBox(ops, ctx, new Box3(cx - 0.02, y0 + 0.10, z0 + 0.02, cx + 0.02, y0 + 0.14, z0 + 0.09),
            C(0x2A2D31), 1.15f, 0.92f, 0.78f, 0.05);
        AddBox(ops, ctx, new Box3(x0, y0, z0 + 0.09, x1, y0 + 0.045, z1),
            C(0x1D2126), 1.15f, 0.92f, 0.80f, 0.06);
        AddBox(ops, ctx, new Box3(x0 + 0.03, y0 + 0.045, z0 + 0.12, x1 - 0.03, y0 + 0.055, z1 - 0.03),
            C(0x14212A), 1.20f, 1.05f, 0.95f, 0.08);
    }

    private static void BuildBookshelf(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x7A5C44);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var h = f.H;

        AddBox(ops, ctx, new Box3(x0, y0, 0, x0 + 0.03, y1, h), Scale(color, 0.82f), 1.08f, 0.88f, 0.72f);
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y0 + 0.03, h), Scale(color, 0.90f), 1.08f, 0.88f, 0.72f);
        AddBox(ops, ctx, new Box3(x0, y1 - 0.03, 0, x1, y1, h), Scale(color, 0.90f), 1.08f, 0.88f, 0.72f);
        AddBox(ops, ctx, new Box3(x0, y0, 0, x1, y1, 0.04), Scale(color, 0.86f), 1.08f, 0.90f, 0.74f);
        AddBox(ops, ctx, new Box3(x0, y0, h - 0.04, x1, y1, h), Scale(color, 0.94f), 1.08f, 0.90f, 0.74f);

        var shelfZ = new[] { 0.42, 0.82, 1.22, 1.62, 2.00 };
        var palette = new[] { C(0xC25B4E), C(0x4E7A9A), C(0xC9A46A), C(0x6E8B6A), C(0xB9B0A2) };

        foreach (var z in shelfZ)
        {
            AddBox(ops, ctx, new Box3(x0, y0, z, x1, y1, z + 0.03), Scale(color, 1.10f), 1.10f, 0.92f, 0.78f);

            for (var i = 0; i < 6; i++)
            {
                var by = y0 + 0.08 + i * 0.075;
                if (by > y1 - 0.12)
                {
                    break;
                }

                var bh = 0.16 + (i % 3) * 0.035;
                var bcolor = palette[(i + (int)(z * 10)) % palette.Length];
                AddBox(ops, ctx,
                    new Box3(x0 + 0.055, by, z + 0.03, x1 - 0.045, by + 0.045, z + 0.03 + bh),
                    bcolor, 1.15f, 0.94f, 0.82f);
            }
        }
    }

    private static void BuildPlant(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;
        var z0 = f.Z;
        var potColor = f.Color ?? C(0xA9714B);
        var depth = ctx.Projector.ViewDepth(cx, cy, z0) + 0.35;
        var potW = Math.Max(0.12, f.W * 0.34);
        var potD = Math.Max(0.12, f.D * 0.34);

        AddCustom(ops, depth, (canvas, surface, c) =>
        {
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - potW, cy - potD, z0, cx + potW, cy + potD, z0 + 0.24),
                potColor, 1.10f, 0.90f, 0.74f);
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - potW - 0.012, cy - potD - 0.012, z0 + 0.22, cx + potW + 0.012, cy + potD + 0.012, z0 + 0.28),
                Scale(potColor, 1.12f), 1.10f, 0.94f, 0.82f);

            var basePoint = P(c, cx, cy, z0 + 0.28);
            var scale = (float)c.Projector.Scale;
            var stems = new (double X, double Y, double W, double H)[]
            {
                (-0.13, -0.22, 0.20, 0.10),
                (0.01, -0.30, 0.22, 0.11),
                (0.15, -0.20, 0.20, 0.10),
                (-0.22, -0.06, 0.19, 0.09),
                (0.23, -0.04, 0.19, 0.09),
                (-0.04, -0.10, 0.24, 0.12),
                (0.09, -0.07, 0.22, 0.11)
            };

            using var stemPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(1.1 * c.Dpi),
                Color = C(0x3E6B45)
            };

            foreach (var s in stems)
            {
                var leaf = new SKPoint(
                    basePoint.X + (float)(s.X * scale),
                    basePoint.Y + (float)(s.Y * scale));
                canvas.DrawLine(basePoint, leaf, stemPaint);
            }

            var leafColors = new[] { C(0x4E7A4E), C(0x6E9A5E), C(0x3F6B4A), C(0x7AA56A) };
            for (var i = 0; i < stems.Length; i++)
            {
                var s = stems[i];
                var center = new SKPoint(
                    basePoint.X + (float)(s.X * scale),
                    basePoint.Y + (float)(s.Y * scale));
                var w = (float)(s.W * scale);
                var h = (float)(s.H * scale);
                using var leafPaint = new SKPaint
                {
                    IsAntialias = true,
                    Color = leafColors[i % leafColors.Length].WithAlpha(235)
                };
                canvas.DrawOval(
                    new SKRect(center.X - w, center.Y - h, center.X + w, center.Y + h),
                    leafPaint);
            }
        });
    }

    private static void BuildFloorLamp(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;
        var depth = ctx.Projector.ViewDepth(cx, cy) + 0.4;
        AddCustom(ops, depth, (canvas, surface, c) =>
        {
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.13, cy - 0.13, 0, cx + 0.13, cy + 0.13, 0.04),
                C(0x2B2E33), 1.15f, 0.92f, 0.78f);
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.02, cy - 0.02, 0.04, cx + 0.02, cy + 0.02, f.H - 0.16),
                C(0x3A3D42), 1.15f, 0.92f, 0.78f);
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.15, cy - 0.15, f.H - 0.16, cx + 0.15, cy + 0.15, f.H),
                C(0xE3CFAF), 1.12f, 0.94f, 0.84f);

            var center = P(c, cx, cy, f.H - 0.08);
            var radius = (float)(0.55 * c.Projector.Scale);
            using var shader = SKShader.CreateRadialGradient(
                center, radius,
                new[] { c.Theme.Lamp.WithAlpha(90), c.Theme.Lamp.WithAlpha(0) },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { IsAntialias = true, Shader = shader, BlendMode = SKBlendMode.Plus };
            canvas.DrawRect(
                new SKRect(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius),
                paint);
        });
    }

    private static void BuildTableLamp(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;
        var z0 = f.Z;
        var depth = ctx.Projector.ViewDepth(cx, cy, z0) + 0.25;
        AddCustom(ops, depth, (canvas, surface, c) =>
        {
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.07, cy - 0.07, z0, cx + 0.07, cy + 0.07, z0 + 0.025),
                C(0x4A382A), 1.15f, 0.92f, 0.78f);
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.012, cy - 0.012, z0 + 0.025, cx + 0.012, cy + 0.012, z0 + f.H - 0.08),
                C(0x6B5A45), 1.15f, 0.92f, 0.78f);
            DrawSolidBox(canvas, surface, c,
                new Box3(cx - 0.09, cy - 0.09, z0 + f.H - 0.08, cx + 0.09, cy + 0.09, z0 + f.H),
                C(0xE3CFAF), 1.12f, 0.94f, 0.84f);

            var center = P(c, cx, cy, z0 + f.H - 0.04);
            var radius = (float)(0.32 * c.Projector.Scale);
            using var shader = SKShader.CreateRadialGradient(
                center, radius,
                new[] { c.Theme.Lamp.WithAlpha(110), c.Theme.Lamp.WithAlpha(0) },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { IsAntialias = true, Shader = shader, BlendMode = SKBlendMode.Plus };
            canvas.DrawRect(
                new SKRect(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius),
                paint);
        });
    }

    private static void BuildPendantLamp(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var cx = f.X + f.W / 2;
        var cy = f.Y + f.D / 2;
        var shadeBottom = f.Z;
        var shadeTop = f.Z + f.H;
        var depth = ctx.Projector.ViewDepth(cx, cy) + 0.18;
        AddCustom(ops, depth, (canvas, surface, c) =>
        {
            var a = P(c, cx, cy, 2.70);
            var b = P(c, cx, cy, shadeTop);
            using (var cord = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = (float)(1.1 * c.Dpi),
                       Color = C(0x2A2D31)
                   })
            {
                canvas.DrawLine(a, b, cord);
            }

            var topL = P(c, cx - 0.045, cy, shadeTop);
            var topR = P(c, cx + 0.045, cy, shadeTop);
            var botL = P(c, cx - 0.16, cy, shadeBottom);
            var botR = P(c, cx + 0.16, cy, shadeBottom);
            using (var path = Polygon(new[] { topL, topR, botR, botL }))
            using (var fill = new SKPaint { IsAntialias = true, Color = C(0x33373D) })
            {
                canvas.DrawPath(path, fill);
            }

            var mouth = P(c, cx, cy, shadeBottom);
            var mw = (float)(0.16 * c.Projector.Scale);
            var mh = (float)(0.055 * c.Projector.Scale);
            using (var mouthPaint = new SKPaint { IsAntialias = true, Color = C(0xFFE0A8) })
            {
                canvas.DrawOval(new SKRect(mouth.X - mw, mouth.Y - mh, mouth.X + mw, mouth.Y + mh), mouthPaint);
            }

            var bulb = P(c, cx, cy, shadeBottom - 0.02);
            using (var bulbPaint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 240, 210, 240) })
            {
                canvas.DrawCircle(bulb, (float)(0.045 * c.Projector.Scale), bulbPaint);
            }

            var radius = (float)(0.32 * c.Projector.Scale);
            using var shader = SKShader.CreateRadialGradient(
                bulb, radius,
                new[] { c.Theme.Lamp.WithAlpha(75), c.Theme.Lamp.WithAlpha(0) },
                SKShaderTileMode.Clamp);
            using var glow = new SKPaint { IsAntialias = true, Shader = shader, BlendMode = SKBlendMode.Plus };
            canvas.DrawRect(new SKRect(bulb.X - radius, bulb.Y - radius, bulb.X + radius, bulb.Y + radius), glow);
        });
    }

    private static void BuildAirConditioner(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var z0 = f.Z;
        var z1 = f.Z + f.H;
        AddBox(ops, ctx, new Box3(x0, y0, z0, x1, y0 + 0.18, z1), f.Color ?? C(0xE5E7E5),
            1.12f, 0.94f, 0.84f, 0.5);
        AddLine(ops, ctx, x0 + 0.04, y0 + 0.182, z0 + 0.055, x1 - 0.04, y0 + 0.182, z0 + 0.055,
            new SKColor(0, 0, 0, 55), 0.7, 0.55);
        AddLine(ops, ctx, x0 + 0.04, y0 + 0.182, z0 + 0.095, x1 - 0.04, y0 + 0.182, z0 + 0.095,
            new SKColor(0, 0, 0, 38), 0.6, 0.55);
        AddBox(ops, ctx, new Box3(x1 - 0.08, y0 + 0.182, z0 + 0.06, x1 - 0.05, y0 + 0.20, z0 + 0.085),
            C(0x6FC7FF), 1.2f, 1.0f, 0.9f, 0.56);
    }

    private static void BuildShelf(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var color = f.Color ?? C(0x7A5C44);
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var y1 = f.Y + f.D;
        var z = f.Z;
        AddBox(ops, ctx, new Box3(x0, y0, z, x1, y1, z + f.H), color, 1.12f, 0.92f, 0.78f, 0.5);

        AddBox(ops, ctx, new Box3(x0 + 0.10, y0 + 0.05, z + f.H, x0 + 0.18, y0 + 0.14, z + f.H + 0.16),
            C(0x4E7A9A), 1.12f, 0.92f, 0.80f, 0.55);
        AddBox(ops, ctx, new Box3(x0 + 0.28, y0 + 0.06, z + f.H, x0 + 0.34, y0 + 0.13, z + f.H + 0.12),
            C(0xC25B4E), 1.12f, 0.92f, 0.80f, 0.55);
        AddBox(ops, ctx, new Box3(x0 + 0.62, y0 + 0.05, z + f.H, x0 + 0.84, y0 + 0.15, z + f.H + 0.035),
            C(0xD9D2C6), 1.12f, 0.94f, 0.84f, 0.55);
        AddEllipse(ops, ctx, x1 - 0.22, y0 + 0.12, z + f.H + 0.02, 0.06, 0.05, C(0xD9D2C6), 0.56);
    }

    private static void BuildWallArt(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var x0 = f.X;
        var y0 = f.Y;
        var x1 = f.X + f.W;
        var z0 = f.Z;
        var z1 = f.Z + f.H;
        AddBox(ops, ctx, new Box3(x0, y0, z0, x1, y0 + 0.04, z1), C(0x5C4433), 1.10f, 0.90f, 0.74f, 0.4);
        AddBox(ops, ctx,
            new Box3(x0 + 0.04, y0 + 0.04, z0 + 0.04, x1 - 0.04, y0 + 0.05, z1 - 0.04),
            f.Color ?? C(0xC9A46A), 1.18f, 1.0f, 0.9f, 0.43);
        AddBox(ops, ctx,
            new Box3(x0 + 0.10, y0 + 0.05, z0 + 0.10, x1 - 0.10, y0 + 0.056, z0 + 0.24),
            C(0x4E7A9A), 1.15f, 1.0f, 0.9f, 0.45);
    }

    private static void BuildCurtain(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var box = new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + f.H);
        var color = f.Color ?? C(0xE8DFD0);
        var depth = DepthOf(ctx.Projector, box) + 0.08;
        AddCustom(ops, depth, (canvas, _, c) =>
            DrawTranslucentBox(canvas, c, box, color, 165));
    }

}
