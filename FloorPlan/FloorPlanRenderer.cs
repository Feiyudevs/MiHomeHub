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

    /// <summary>
    /// 相机从哪一侧看：方位角 0 时看的是 +X / +Y 那两面。
    /// 盒子只能画朝镜头的那两个立面 —— 画背面立面等于把墙体整体往远离镜头的
    /// 方向挪了半个墙厚（旋转到 90/180/270 时最明显，看起来就是墙错位）。
    /// </summary>
    public bool CameraFromPositiveX
    {
        get
        {
            var rad = Angle * Math.PI / 180.0;
            return Math.Cos(rad) - Math.Sin(rad) >= 0;
        }
    }

    public bool CameraFromPositiveY
    {
        get
        {
            var rad = Angle * Math.PI / 180.0;
            return Math.Cos(rad) + Math.Sin(rad) >= 0;
        }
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

    /// <summary>
    /// 量出场景里真正有东西的范围（房间轮廓 / 墙体 / 家具 / 设备），以及最高处的高度。
    /// 文档声明的 MinX-Width 只是绘图边界，常常比内容大且不居中，不能拿来当旋转中心。
    /// </summary>
    private static (double MinX, double MinY, double MaxX, double MaxY, double Top) MeasureContent(
        FloorPlanScene scene)
    {
        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        var top = 0d;

        void Add(double x, double y, double z = 0)
        {
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z > top) top = z;
        }

        foreach (var room in scene.Rooms)
        {
            foreach (var p in room.Polygon)
            {
                Add(p.X, p.Y);
            }
        }

        foreach (var wall in scene.Walls)
        {
            var half = Math.Max(wall.Thickness, 0.02) / 2;
            var a = Math.Min(wall.From, wall.To);
            var b = Math.Max(wall.From, wall.To);
            if (wall.AlongX)
            {
                Add(a, wall.At - half, wall.Height);
                Add(b, wall.At + half, wall.Height);
            }
            else
            {
                Add(wall.At - half, a, wall.Height);
                Add(wall.At + half, b, wall.Height);
            }
        }

        foreach (var f in scene.Furniture)
        {
            // W / D 永远是世界包围盒，正反面翻转不改变占地
            Add(f.X, f.Y, f.Z + f.H);
            Add(f.X + f.W, f.Y + f.D, f.Z + f.H);
        }

        foreach (var device in scene.Devices)
        {
            Add(device.X, device.Y, device.Z);
        }

        if (minX > maxX || minY > maxY)
        {
            // 空场景：退回文档声明的边界
            minX = scene.MinX;
            minY = scene.MinY;
            maxX = scene.MinX + scene.Width;
            maxY = scene.MinY + scene.Depth;
        }

        if (top <= 0)
        {
            top = scene.WallHeight;
        }

        return (minX, minY, maxX, maxY, top);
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
        const double zBottom = -0.16;

        // 旋转中心用「实际画出来的东西」的范围，而不是文档声明的 MinX/Width。
        // 声明的画布常常比内容大一圈且不居中（新户型默认 10×9），拿它当中心的话，
        // 转到 180° 内容会甩到另一侧、越转越偏，看着就像墙在错位。
        var (contentMinX, contentMinY, contentMaxX, contentMaxY, contentTop) = MeasureContent(scene);
        var centerX = (contentMinX + contentMaxX) / 2;
        var centerY = (contentMinY + contentMaxY) / 2;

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

        // 旋转不变的外包尺寸。以前按“当前角度下的包围盒”适屏，转到 45° 时户型投影
        // 跨度只剩 2/3，算出的 scale 会比正方位大 1.26 倍，整栋房子随旋转一胀一缩，
        // 看起来就是墙在跳。这里先取“任何方位都装得下”的跨度，全程只用一套 scale。
        var spanW = contentMaxX - contentMinX + margin * 2;
        var spanD = contentMaxY - contentMinY + margin * 2;
        var maxSpan = Math.Max(spanW + spanD, Math.Sqrt(2) * Math.Max(spanW, spanD));
        var extentX = maxSpan * Cos30;
        var extentY = maxSpan * VerticalRatio + (contentTop - zBottom);

        var padX = 44 * dpi;
        var padTop = 54 * dpi;
        var padBottom = 84 * dpi;
        var availW = Math.Max(1, pixelWidth - padX * 2);
        var availH = Math.Max(1, pixelHeight - padTop - padBottom);
        var scale = Math.Min(availW / extentX, availH / extentY);

        // 场景中心在任意方位都投影到同一点（旋转后 ox-oy=0、ox+oy 不变），
        // 把它钉在可用区正中：旋转时户型只转向、不平移。
        var offsetX = padX + availW / 2;
        var offsetY = padTop + availH / 2
                      - ((centerX + centerY) * VerticalRatio - (contentTop + zBottom) / 2) * scale;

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

public sealed record FloorPlanRoomLabel(RoomSpec? Room, string Name, Point Position);

public sealed class FloorPlanRenderResult
{
    public required Bitmap Image { get; init; }
    public required FloorPlanProjector Projector { get; init; }
    public required IReadOnlyList<FloorPlanRoomLabel> RoomLabels { get; init; }
}

public sealed class FloorPlanRenderer
{
    /// <summary>
    /// 玻璃墙在深度排序里统一往前挪的距离：保证磨砂面永远画在家具之前，不会把家具抹掉。
    /// 取 6 是因为一整道 8m 长的墙，中点深度和端点差可达 ±4，留足余量才不会在某个角度漏出来。
    /// </summary>
    private const double GlassBehindFurniture = 6;

    /// <summary>窗洞顶部留给帘杆的高度：帘子不顶到层高，上面空出一条墙带。</summary>
    private const double CurtainHeadGap = 0.16;

    private readonly record struct Box3(double X0, double Y0, double Z0, double X1, double Y1, double Z1);

    private readonly record struct DrawOp(
        double Depth,
        Action<SKCanvas, SKSurface, RenderContext> Draw);

    private sealed record RenderContext(
        FloorPlanProjector Projector,
        double Dpi,
        FloorPlanTheme Theme,
        SKImage? FrostedBackdrop = null,
        HashSet<string>? LitRooms = null,
        bool Frosted = true,
        bool HideDoors = false,
        bool DarkMainDoor = false,
        float FrostedBackdropScaleX = 1,
        float FrostedBackdropScaleY = 1);

    // 房间并集外沿（按 4cm 网格栅格化）。房间列表运行期不变，按场景引用缓存。
    private FloorPlanScene? _unionScene;
    private List<(Point2 A, Point2 B)>? _unionBoundary;

    // 总览拖动旋转时每 16ms 出一帧。尺寸不变就复用同一块离屏画布 + 两张轮换位图：
    // 原来每帧新建一张 2000×1100 的位图（约 9MB），而非托管内存不会触发 GC，
    // 拖几秒就能把进程堆到几百兆；复用后每帧只做一次像素拷贝。
    private SKSurface? _frameSurface;
    private int _framePixelWidth;
    private int _framePixelHeight;
    private readonly WriteableBitmap?[] _frameTargets = new WriteableBitmap?[2];
    private int _frameTargetIndex;

    /// <summary>离开总览 / 收起工作区时释放离屏缓存，下次渲染自动按新尺寸重建。</summary>
    public void ReleaseCaches()
    {
        _frameSurface?.Dispose();
        _frameSurface = null;
        _framePixelWidth = 0;
        _framePixelHeight = 0;
        foreach (var target in _frameTargets) target?.Dispose();
        _frameTargets[0] = null;
        _frameTargets[1] = null;
        _frameTargetIndex = 0;
        _unionScene = null;
        _unionBoundary = null;
    }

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
        double focusWeight = 0,
        bool fast = false,
        bool hideDoors = false)
    {
        var pixelWidth = Math.Max(320, (int)Math.Round(size.Width * dpi));
        var pixelHeight = Math.Max(240, (int)Math.Round(size.Height * dpi));
        var projector = FloorPlanProjector.Create(scene, pixelWidth, pixelHeight, dpi, angleDeg, zoom, focus, focusWeight);
        var litRooms = scene.Devices
            .Where(d => d.Icon == DeviceIconKind.Light && d.IsOn)
            .Select(d => LightRoom(scene, d)?.Id)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToHashSet();
        // fast：拖动旋转 / 捏合期间用。磨砂底图是整屏模糊，一帧几十毫秒；
        // 拖动时改成 1/3 分辨率再放大采样，模糊观感几乎不变，但模糊的像素量只剩 1/9，
        // 玻璃墙的磨砂在旋转全程都能一直保留，不会再「一拖就关、松手才开」。
        var frosted = scene.WallBlur;
        var frostDownscale = fast ? 3 : 1;
        // hideDoors：总览里把门扇收掉，门洞直接敞开，隔着墙也能看进房间。
        // 只影响画法，不动场景数据，切回「显示门」立刻还原。
        var ctx = new RenderContext(
            projector, dpi, theme,
            LitRooms: litRooms,
            Frosted: frosted,
            HideDoors: hideDoors,
            DarkMainDoor: scene.DarkMainDoor);

        var info = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        // 尺寸不变就复用上一帧的离屏画布：拖动旋转时不再每帧分配一整张表面
        if (_frameSurface is null || _framePixelWidth != pixelWidth || _framePixelHeight != pixelHeight)
        {
            _frameSurface?.Dispose();
            _frameSurface = SKSurface.Create(info)
                ?? throw new InvalidOperationException("无法创建 Skia 离屏画布");
            _framePixelWidth = pixelWidth;
            _framePixelHeight = pixelHeight;
            // 尺寸变了，轮换的两张位图也一起换掉
            foreach (var t in _frameTargets) t?.Dispose();
            _frameTargets[0] = null;
            _frameTargets[1] = null;
            _frameTargetIndex = 0;
        }
        var surface = _frameSurface;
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

        // 关掉墙体模糊后不需要磨砂底图：省掉一次模糊，玻璃墙直接画成半透明色块
        using var frostBackdrop = frosted && scene.FastGlass ? CreateFrostedBackdrop(surface, dpi, frostDownscale) : null;
        if (frostBackdrop is not null)
        {
            // 底图可能被降采样过：记录放大回屏幕像素的系数，画玻璃面时按它采样
            ctx = ctx with
            {
                FrostedBackdrop = frostBackdrop,
                FrostedBackdropScaleX = frostBackdrop.Width == 0 ? 1f : (float)pixelWidth / frostBackdrop.Width,
                FrostedBackdropScaleY = frostBackdrop.Height == 0 ? 1f : (float)pixelHeight / frostBackdrop.Height
            };
        }

        var ops = new List<DrawOp>(256);
        BuildWalls(ops, scene, ctx);
        // 磨砂模式下墙被切成小段，顶缘亮线按整墙一笔补上；
        // 关掉磨砂时也走同一条路径，保证两种模式外观一致、切换不闪。
        AddGlassWallTops(ops, scene, ctx);
        BuildFurniture(ops, scene, ctx);
        // 稳定排序：深度相同的两块（对角墙、对称家具）必须保持构建顺序，
        // 否则 List.Sort 的不稳定实现会让它们逐帧互换前后，旋转时看着像在抖。
        ops = ops.OrderBy(o => o.Depth).ToList();

        foreach (var op in ops)
        {
            op.Draw(canvas, surface, ctx);
        }

        DrawLampGlow(canvas, scene, ctx);
        DrawVignette(canvas, pixelWidth, pixelHeight, theme);

        var bitmap = PresentFrame(surface, pixelWidth, pixelHeight);

        // 房间名只来自自由摆放的文字标签；地面区域本身不再带名字
        var labels = new List<FloorPlanRoomLabel>(scene.Labels.Count);
        foreach (var label in scene.Labels)
        {
            if (string.IsNullOrWhiteSpace(label.Text)) continue;
            labels.Add(new FloorPlanRoomLabel(
                null,
                label.Text,
                projector.ProjectLogical(label.X, label.Y, 0.03)));
        }

        return new FloorPlanRenderResult
        {
            Image = bitmap,
            Projector = projector,
            RoomLabels = labels
        };
    }

    /// <summary>
    /// 把这一帧像素写进两张轮换的 WriteableBitmap：尺寸不变时没有每帧分配，
    /// Source 引用每次切换，控件一定重新上屏。行距 / 格式对不上才退回 PNG 慢路径。
    /// </summary>
    private Bitmap PresentFrame(SKSurface surface, int pixelWidth, int pixelHeight)
    {
        using var pixmap = surface.PeekPixels();
        if (pixmap is not null && pixmap.BytesPerPixel == 4 && pixmap.ColorType == SKColorType.Bgra8888)
        {
            var slot = 1 - _frameTargetIndex;
            var target = _frameTargets[slot];
            if (target is null
                || target.PixelSize.Width != pixelWidth
                || target.PixelSize.Height != pixelHeight)
            {
                target?.Dispose();
                target = new WriteableBitmap(
                    new PixelSize(pixelWidth, pixelHeight),
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Premul);
                _frameTargets[slot] = target;
            }

            using (var frame = target.Lock())
            {
                var rowBytes = pixmap.RowBytes;
                if (frame.RowBytes == rowBytes)
                {
                    var byteCount = (long)rowBytes * pixelHeight;
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)pixmap.GetPixels(), (void*)frame.Address, byteCount, byteCount);
                    }
                }
                else
                {
                    unsafe
                    {
                        for (var y = 0; y < pixelHeight; y++)
                        {
                            Buffer.MemoryCopy(
                                (byte*)pixmap.GetPixels() + (long)y * rowBytes,
                                (byte*)frame.Address + (long)y * frame.RowBytes,
                                frame.RowBytes,
                                rowBytes);
                        }
                    }
                }
            }

            _frameTargetIndex = slot;
            return target;
        }

        using var image = surface.Snapshot();
        return CreateBitmapFromSnapshot(image);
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
        // 底座顶面跟室内地板同一个颜色：地板一直铺到外沿，底座看上去是一块实心厚板，
        // 不会出现「一块浅色顶板 + 一块更浅的板」两层叠在一起的分界线
        var topColor = new SKColor(0x9E, 0xA5, 0xB8);

        // 厚度：0.18m，斜看过去是一整块有分量的底板
        const double bottom = -0.18;

        // 先把外沿围成的整块足迹填实（和侧壁用同一条折线、同样开抗锯齿）：
        // 顶面和侧壁在交界处覆盖率互补，中间不会留下没画到的缝，脚下一圈黑线就没了
        using (var foot = FootprintPath(ctx, union))
        using (var footPaint = new SKPaint { IsAntialias = true, Color = topColor })
        {
            canvas.DrawPath(foot, footPaint);
        }

        // 侧壁：贴着外沿立起来，整条一个颜色（不再做竖向渐变）。
        // 外沿是 0.04m 网格折线，拐角处会有台阶；渐变会把每个台阶面染成不同深浅，
        // 反倒把台阶显出来。整面同色之后，台阶面融进同一条带子里，板边看起来是连续的一整圈。
        var sideColor = Scale(topColor, 0.90f);

        foreach (var (a, b) in union)
        {
            var p0 = P(ctx, a.X, a.Y, 0);
            var p1 = P(ctx, b.X, b.Y, 0);
            var q0 = P(ctx, a.X, a.Y, bottom);
            var q1 = P(ctx, b.X, b.Y, bottom);

            using var side = new SKPath();
            side.MoveTo(p0);
            side.LineTo(p1);
            side.LineTo(q1);
            side.LineTo(q0);
            side.Close();

            using var sidePaint = new SKPaint { IsAntialias = true, Color = sideColor };
            canvas.DrawPath(side, sidePaint);
        }
    }

    /// <summary>把房间并集的边接成一圈圈闭合轮廓，再投影成一块实心足迹。inflate 沿足迹质心径向外扩（米）。</summary>
    private static SKPath FootprintPath(RenderContext ctx, List<(Point2 A, Point2 B)> union, double z = 0, double inflate = 0)
    {
        var path = new SKPath { FillType = SKPathFillType.Winding };
        var used = new bool[union.Count];

        for (var s = 0; s < union.Count; s++)
        {
            if (used[s])
            {
                continue;
            }

            used[s] = true;
            var loop = new List<Point2> { union[s].A, union[s].B };
            var tail = union[s].B;

            for (var guard = 0; guard < union.Count + 2; guard++)
            {
                var next = -1;
                for (var t = 0; t < union.Count; t++)
                {
                    if (used[t])
                    {
                        continue;
                    }

                    if (SamePoint(union[t].A, tail))
                    {
                        next = t;
                        tail = union[t].B;
                        break;
                    }

                    if (SamePoint(union[t].B, tail))
                    {
                        next = t;
                        tail = union[t].A;
                        break;
                    }
                }

                if (next < 0)
                {
                    break;
                }

                used[next] = true;
                if (SamePoint(tail, loop[0]))
                {
                    break;
                }

                loop.Add(tail);
            }

            if (loop.Count < 3)
            {
                continue;
            }

            double cx = loop.Average(p => p.X);
            double cy = loop.Average(p => p.Y);
            SKPoint Extrap(Point2 p)
            {
                if (inflate <= 0)
                {
                    return P(ctx, p.X, p.Y, z);
                }

                var dx = p.X - cx;
                var dy = p.Y - cy;
                var len = Math.Sqrt(dx * dx + dy * dy);
                return len < 1e-6
                    ? P(ctx, p.X, p.Y, z)
                    : P(ctx, p.X + dx / len * inflate, p.Y + dy / len * inflate, z);
            }

            path.MoveTo(Extrap(loop[0]));
            for (var i = 1; i < loop.Count; i++)
            {
                path.LineTo(Extrap(loop[i]));
            }

            path.Close();
        }

        return path;
    }

    private static bool SamePoint(Point2 a, Point2 b)
        => Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.Y - b.Y) < 1e-6;

    /// <summary>灯光扩散半径（米）。比一间房略大：灯挂在墙角或柜子边上时，光也能铺满整间屋子。</summary>
    private const double LampGlowRadius = 3.3;

    /// <summary>灯所属房间：先按 RoomId 找，找不到再按灯位落在哪个房间里找。</summary>
    private static RoomSpec? LightRoom(FloorPlanScene scene, DeviceSpec device)
    {
        if (!string.IsNullOrEmpty(device.RoomId))
        {
            foreach (var room in scene.Rooms)
            {
                if (string.Equals(room.Id, device.RoomId, StringComparison.Ordinal))
                {
                    return room;
                }
            }
        }

        foreach (var room in scene.Rooms)
        {
            if (PointInPolygon(room.Polygon, device.X, device.Y))
            {
                return room;
            }
        }

        return null;
    }

    /// <summary>
    /// 单间房的裁剪轮廓（与地板同面）。只补抗锯齿的发丝缝，不外扩：
    /// 光斑 / 光晕一旦越过房间轮廓，就会落到隔壁、飘窗和基座外沿上，
    /// 在地板外围挂出一圈暖色块。
    /// </summary>
    private static SKPath RoomClip(RenderContext ctx, RoomSpec room, double z, double inflate)
    {
        var c = Centroid(room.Polygon);
        var pts = room.Polygon
            .Select(q => P(ctx,
                q.X + (q.X < c.X ? -inflate : inflate),
                q.Y + (q.Y < c.Y ? -inflate : inflate),
                z))
            .ToArray();
        return Polygon(pts);
    }

    /// <summary>
    /// 房间的「空气」轮廓：地面多边形按层高向上拉满（底面 + 顶面 + 每一列侧面）。
    /// 灯位在 1 米上下，投影本来就在地面轮廓上方；只裁地面轮廓的话，灯泡周围最亮的那截
    /// 会被整块裁掉，房间看着就只剩一块被染黄的地板。向上拉满后，灯周围的空气、墙脚和
    /// 家具立面都能吃到光，而水平范围仍然只在这间房里，不会漏到隔壁。
    /// </summary>
    private static SKPath RoomAirClip(FloorPlanScene scene, RenderContext ctx, RoomSpec room)
    {
        var height = Math.Max(0.4, scene.WallHeight);
        var bottom = room.Polygon.Select(q => P(ctx, q.X, q.Y, 0)).ToArray();
        var top = room.Polygon.Select(q => P(ctx, q.X, q.Y, height)).ToArray();

        var path = new SKPath { FillType = SKPathFillType.Winding };
        AddContour(path, bottom);
        AddContour(path, top);
        for (var i = 0; i < bottom.Length; i++)
        {
            var j = (i + 1) % bottom.Length;
            AddContour(path, new[] { bottom[i], bottom[j], top[j], top[i] });
        }

        return path;
    }

    /// <summary>按同一绕向把一圈点加进路径：绕向相反会被 Winding 填成洞，光斑上会出现一条挖空带。</summary>
    private static void AddContour(SKPath path, SKPoint[] pts)
    {
        if (pts.Length < 3)
        {
            return;
        }

        if (SignedArea(pts) < 0)
        {
            Array.Reverse(pts);
        }

        path.AddPoly(pts, true);
    }

    private static double SignedArea(SKPoint[] pts)
    {
        double area = 0;
        var j = pts.Length - 1;
        for (var i = 0; i < pts.Length; i++)
        {
            area += pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
            j = i;
        }

        return area * 0.5;
    }

    /// <summary>
    /// 地板光斑：灯下方的一团柔和暖光，烘焙在地面阶段，给地板一点「被照亮」的底色。
    /// 每盏灯只裁到它自己所属的房间：光不会穿过墙落到隔壁、飘窗或基座外沿上。
    /// </summary>
    private static void DrawLightPools(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        var lights = scene.Devices.Where(d => d.Icon == DeviceIconKind.Light && d.IsOn).ToArray();
        if (lights.Length == 0 || scene.Rooms.Count == 0)
        {
            return;
        }

        foreach (var device in lights)
        {
            var room = LightRoom(scene, device);
            if (room is null)
            {
                continue;
            }

            var center = P(ctx, device.X, device.Y, 0.03);
            var edge = P(ctx, device.X + 2.8, device.Y, 0.03);
            var radius = (float)Math.Sqrt(Math.Pow(edge.X - center.X, 2) + Math.Pow(edge.Y - center.Y, 2));
            if (radius < 1)
            {
                continue;
            }

            // 光斑统一用主题暖色，不跟随真机色温。
            var lamp = ctx.Theme.Lamp;

            using var clip = RoomClip(ctx, room, 0, 0.01);
            canvas.Save();
            canvas.ClipPath(clip, SKClipOperation.Intersect, true);

            // 收窄、提亮的暖色池：中心一段是明确的亮斑，向外很快衰减。
            // 铺满整间、全屋均匀加黄会像给地板刷了一层黄漆，没有一点「灯照着」的层次。
            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       radius,
                       new[]
                       {
                           lamp.WithAlpha(190),
                           lamp.WithAlpha(130),
                           lamp.WithAlpha(58),
                           lamp.WithAlpha(0)
                       },
                       new[] { 0f, 0.28f, 0.62f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint { IsAntialias = true, Shader = shader })
            {
                canvas.DrawCircle(center, radius, paint);
            }

            // 灯正下方的高光核：有它，地板才像被一盏灯点亮，而不是整块染了色。
            var hot = (float)(0.95 * ctx.Projector.Scale);
            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       hot,
                       new[] { lamp.WithAlpha(70), lamp.WithAlpha(0) },
                       new[] { 0f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint
                   {
                       IsAntialias = true,
                       Shader = shader,
                       BlendMode = SKBlendMode.Plus
                   })
            {
                canvas.DrawCircle(center, hot, paint);
            }

            canvas.Restore();
        }
    }

    /// <summary>
    /// 开灯的光晕：全部墙体和家具画完之后，在画面最上层统一叠一层暖光（Plus 混合）。
    /// 这是空气里的光，不参与前后排序。每盏灯只裁到它自己的房间：
    /// 按整屋足迹裁时，足迹外沿那一圈会挂着暖雾，房外和飘窗上会多出一圈色块。
    /// </summary>
    private static void DrawLampGlow(SKCanvas canvas, FloorPlanScene scene, RenderContext ctx)
    {
        var lights = scene.Devices.Where(d => d.Icon == DeviceIconKind.Light && d.IsOn).ToArray();
        if (lights.Length == 0)
        {
            return;
        }

        foreach (var device in lights)
        {
            var room = LightRoom(scene, device);
            if (room is null)
            {
                continue;
            }

            // 光晕颜色固定主题暖色，不跟随真机色温。
            var lamp = ctx.Theme.Lamp;
            var center = P(ctx, device.X, device.Y, BulbZ(scene, device));
            var radius = (float)(LampGlowRadius * ctx.Projector.Scale);
            if (radius < 2)
            {
                continue;
            }

            using var clip = RoomAirClip(scene, ctx, room);
            canvas.Save();
            canvas.ClipPath(clip, SKClipOperation.Intersect, true);

            // 大范围薄薄一层空气光：把整间房、墙面和家具拢进暖色里，但峰值压得很低，
            // 不能让灯泡附近鼓成一个悬空的光球。
            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       radius,
                       new[]
                       {
                           lamp.WithAlpha(58),
                           lamp.WithAlpha(36),
                           lamp.WithAlpha(13),
                           lamp.WithAlpha(0)
                       },
                       new[] { 0f, 0.2f, 0.5f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint
                   {
                       IsAntialias = true,
                       Shader = shader,
                       BlendMode = SKBlendMode.Plus
                   })
            {
                canvas.DrawRect(
                    center.X - radius, center.Y - radius,
                    radius * 2, radius * 2,
                    paint);
            }

            // 灯泡本身的高光：一小团亮核，这才是「灯亮着」的直接证据。
            // 只有大光晕时，灯位是一团模糊的暖雾；把亮核收紧到灯泡大小，才像一盏点亮的灯。
            var bulb = (float)Math.Max(10, 0.42 * ctx.Projector.Scale);
            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       bulb,
                       new[] { lamp.WithAlpha(132), lamp.WithAlpha(64), lamp.WithAlpha(0) },
                       new[] { 0f, 0.34f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint
                   {
                       IsAntialias = true,
                       Shader = shader,
                       BlendMode = SKBlendMode.Plus
                   })
            {
                canvas.DrawRect(
                    center.X - bulb, center.Y - bulb,
                    bulb * 2, bulb * 2,
                    paint);
            }

            // 灯泡白芯：最里面一小点偏白的亮，灯才不会只是一团橙色雾。
            // 往纯白混，冷白灯芯才不会染回暖黄。
            var white = Mix(lamp, SKColors.White, 0.6f);
            var spark = (float)Math.Max(4, 0.15 * ctx.Projector.Scale);
            using (var shader = SKShader.CreateRadialGradient(
                       center,
                       spark,
                       new[] { white.WithAlpha(140), white.WithAlpha(0) },
                       new[] { 0f, 1f },
                       SKShaderTileMode.Clamp))
            using (var paint = new SKPaint
                   {
                       IsAntialias = true,
                       Shader = shader,
                       BlendMode = SKBlendMode.Plus
                   })
            {
                canvas.DrawCircle(center, spark, paint);
            }

            canvas.Restore();
        }
    }

    /// <summary>灯泡的投影高度：和总览里灯位圆点（MarkerZ）对齐，光核才会正好落在图标后面。</summary>
    private static double BulbZ(FloorPlanScene scene, DeviceSpec device) =>
        Math.Max(0.55, scene.WallHeight > 0.2 ? Math.Min(device.Z, scene.WallHeight) : device.Z);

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

    /// <summary>
    /// 地板灰：照参考样张的冷调浅灰定调——比墙面和白家电沉一档，
    /// 亮色地板（#C9CED4 那一挂）不再被 <see cref="ModelGray"/> 顶成近白，
    /// 木色 / 灰色地面都收进同一条灰带，整层地板的明度才稳定。
    /// </summary>
    private static SKColor FloorGray(SKColor c)
    {
        var lum = 0.299f * c.Red + 0.587f * c.Green + 0.114f * c.Blue;
        var g = Math.Clamp(150f + (lum - 150f) * 0.24f, 146f, 186f);
        return new SKColor((byte)g, (byte)Math.Min(255, g + 4), (byte)Math.Min(255, g + 12));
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
            // 地板贴回房间轮廓本身（不再外扩）：外扩会让地板的边压在底座侧壁上方，
            // 从侧壁顶上探出一圈浅色薄边，看着像地板还有一层。外沿的缝已经由底座
            // 足迹填实兜住，这里不需要再靠外扩去补。
            const double inflate = 0;
            var c = Centroid(room.Polygon);
            var pts = room.Polygon
                .Select(q => P(ctx,
                    q.X + (q.X < c.X ? -inflate : inflate),
                    q.Y + (q.Y < c.Y ? -inflate : inflate),
                    0))
                .ToArray();
            using var path = Polygon(pts);
            // 地板统一一个颜色：地面区域只是铺底，不再按房间做冷暖差
            var color = new SKColor(0x9E, 0xA5, 0xB8);
            var minY = pts.Min(q => q.Y);
            var maxY = pts.Max(q => q.Y);
            var cx = pts.Average(q => q.X);

            using (var shader = SKShader.CreateLinearGradient(
                       new SKPoint(cx, minY),
                       new SKPoint(cx, maxY),
                       new[] { Scale(color, 1.04f), Scale(color, 0.93f) },
                       SKShaderTileMode.Clamp))
            using (var fill = new SKPaint { IsAntialias = true, Shader = shader })
            {
                canvas.DrawPath(path, fill);
            }

            // 地板不描边：这一圈细白线会在底座外沿勾出一块「薄板」的轮廓，
            // 看着就像地板是另铺上去的一层。地面和底座同色，边缘交给底座侧壁收口。

            // 地板内侧不再压一圈内阴影：沿地板轮廓画的那道黑色描边会在整块地面的四周
            // 勾出一条黑边，看上去像"地板上还有一层薄板、板边发黑"。地面和底座同色同面，
            // 边缘交给侧壁的竖向渐变收口，地面保持一整块平实的实心面。

            // 地板不画木纹 / 瓷砖网格：2.5D 里那些线会跟墙面接缝、房间虚线混在一起，
            // 地面保持一整块干净的颜色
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
            or FurnitureKind.AirConditioner
            or FurnitureKind.GasWaterHeater
            or FurnitureKind.ElectricWaterHeater
            or FurnitureKind.RangeHood);
    }

    // ---------------------------------------------------------------------
    // 墙体
    // ---------------------------------------------------------------------

    private static void BuildWalls(List<DrawOp> ops, FloorPlanScene scene, RenderContext ctx)
    {
        // 画家算法每块只有一个深度键。两道相交的墙用「中点深度」永远排不对：
        // 旋转时中点深度的先后会翻转，而磨砂玻璃面是拿「只含地板」的缓存图整块
        // 盖住自己轮廓内已画的内容——排在前面的墙一旦被排到后面，就被整段抹掉，
        // 转回来又出现。这就是墙体跳动 / 消失又显示的根因。
        // 解法：在每道墙与垂直墙的交点处把它切成互不穿插的小段再排序，
        // 任何方位下前后关系都正确，且不再随角度翻转。
        var xCuts = scene.Walls.Where(w => w.AlongX).Select(w => w.At).Distinct().OrderBy(v => v).ToArray();
        var yCuts = scene.Walls.Where(w => !w.AlongX).Select(w => w.At).Distinct().OrderBy(v => v).ToArray();
        // 一个窗帘点位只认最近的一扇窗：同一扇窗不会被两个点位重复挂帘。
        var mappedCurtains = new HashSet<string>(StringComparer.Ordinal);

        foreach (var wall in scene.Walls)
        {
            // 磨砂墙不透明、会整块盖住已画内容，必须切段才能排对前后关系；
            // 关闭模糊后墙面是半透明着色，叠在谁身上都只是变亮一点，不会"消失"，
            // 所以整道墙一次画完，彻底避开切段接缝。
            var cuts = scene.WallBlur ? (wall.AlongX ? yCuts : xCuts) : Array.Empty<double>();
            var openings = wall.OpeningList.OrderBy(o => o.From).ToArray();
            var cursor = wall.From;

            for (var index = 0; index < openings.Length; index++)
            {
                var opening = openings[index];
                var isDoor = opening.Kind == OpeningKind.Door;

                // 关掉「显示门」= 这栋房子没有门：门洞整块并回墙里。
                // 不挖洞、不补门头、也不留两侧墙垛，整面墙就是一整片连续墙面
                // （不挖洞，墙段自然连成一段，渐变按整墙归一化，不会出色差或接缝）。
                if (isDoor && ctx.HideDoors)
                {
                    continue;
                }

                if (opening.From > cursor + 0.001)
                {
                    AddWallSpan(ops, wall, cursor, opening.From, 0, wall.Height, ctx, cuts, scene);
                }

                // 门要比墙矮一截，门顶上方留出门头墙，不然门和墙一样高、看不出是门。
                // 窗洞顶直接钳到帘子顶：帘子上方到层高整段按普通墙段画（与门头墙、
                // 两侧墙同材质同渐变），不再另补平色过梁，窗帘上方看起来就是连续的墙。
                var opTop = isDoor
                    ? Math.Min(opening.Top, wall.Height * 0.86)
                    : opening.Kind == OpeningKind.Window
                        ? Math.Min(WindowTop(wall, opening), CurtainTop(wall, opening))
                        : Math.Min(opening.Top, wall.Height);
                var opSill = Math.Min(opening.Sill, Math.Max(0, opTop - 0.05));

                if (opSill > 0.001)
                {
                    AddWallSpan(ops, wall, opening.From, opening.To, 0, opSill, ctx, cuts, scene);
                }

                if (opTop < wall.Height - 0.001)
                {
                    AddWallSpan(ops, wall, opening.From, opening.To, opTop, wall.Height, ctx, cuts, scene);
                }

                if (opening.Kind == OpeningKind.Window)
                {
                    AddWindowPanel(ops, wall, opening, ctx, scene, mappedCurtains);
                }
                else if (isDoor)
                {
                    AddDoorFrame(ops, wall, opening, opSill, opTop, ctx);
                }

                cursor = opening.To;
            }

            if (cursor < wall.To - 0.001)
            {
                AddWallSpan(ops, wall, cursor, wall.To, 0, wall.Height, ctx, cuts, scene);
            }
        }
    }

    /// <summary>
    /// 把一段实墙按垂直墙交点切成小段。竖边线只在「孤立的墙端头」画：
    /// 门洞两侧、墙与墙交接处都不画 —— 那些位置墙是连着的，画出来就是一道多余的接缝线。
    /// </summary>
    private static void AddWallSpan(
        List<DrawOp> ops,
        WallSpec wall,
        double a,
        double b,
        double z0,
        double z1,
        RenderContext ctx,
        double[] cuts,
        FloorPlanScene scene)
    {
        // 墙的真实端点：只有这里才可能是竖边线
        bool IsWallEnd(double v) => Math.Abs(v - wall.From) < 1e-6 || Math.Abs(v - wall.To) < 1e-6;

        // 端头是否贴着别的墙（别的墙端点在此，或本墙端点顶在别的墙身上）：
        // 贴住就说明墙在这里连着，画竖线会变成墙中间的接缝。
        bool TouchesOtherWall(double v)
        {
            var x = wall.AlongX ? v : wall.At;
            var y = wall.AlongX ? wall.At : v;
            foreach (var o in scene.Walls)
            {
                if (ReferenceEquals(o, wall))
                {
                    continue;
                }

                if (o.AlongX)
                {
                    if (Math.Abs(o.At - y) < 0.06 &&
                        x >= Math.Min(o.From, o.To) - 0.06 && x <= Math.Max(o.From, o.To) + 0.06)
                    {
                        return true;
                    }
                }
                else if (Math.Abs(o.At - x) < 0.06 &&
                         y >= Math.Min(o.From, o.To) - 0.06 && y <= Math.Max(o.From, o.To) + 0.06)
                {
                    return true;
                }
            }

            return false;
        }

        bool CapAt(double v) => IsWallEnd(v) && !TouchesOtherWall(v);

        var start = a;
        foreach (var c in cuts)
        {
            if (c <= a + 0.02 || c >= b - 0.02)
            {
                continue;
            }

            // 切口两侧都有同墙的相邻段，磨砂面在屏幕上水平外扩 1px 盖住抗锯齿过渡带；
            // 真端头不外扩，否则斜顶边会延伸出轮廓冒出 1px 尖刺。
            AddWallBox(ops, wall, start, c, z0, z1, ctx, CapAt(start), CapAt(c),
                !IsWallEnd(start), true);
            start = c;
        }

        AddWallBox(ops, wall, start, b, z0, z1, ctx, CapAt(start), CapAt(b),
            !IsWallEnd(start), false);
    }

    private static void AddWallBox(
        List<DrawOp> ops,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        RenderContext ctx,
        bool capFrom = true,
        bool capTo = true,
        bool expandFrom = false,
        bool expandTo = false)
    {
        if (to - from < 0.008 || z1 - z0 < 0.008)
        {
            return;
        }

        if (wall.Material == WallMaterial.Glass)
        {
            AddGlassPlane(ops, wall, from, to, z0, z1, ctx);
            return;
        }

        // 切口端向外延一点点，盖住相邻小段之间的抗锯齿缝；假端面不画面帽。
        // 外延量按像素反推，低缩放下也保证屏幕上重叠 ~3px，避免露出背景形成竖黑线。
        var seam = Math.Max(0.03, 3.5 / ctx.Projector.Scale);
        var f = capFrom ? from : from - seam;
        var t = capTo ? to : to + seam;
        var half = wall.Thickness / 2;
        var box = wall.AlongX
            ? new Box3(f, wall.At - half, z0, t, wall.At + half, z1)
            : new Box3(wall.At - half, f, z0, wall.At + half, t, z1);
        // 渐变按「整道墙」的投影范围归一化，而不是每个小段各自从头渐变，
        // 否则切口处明暗重置，会在墙上留下一道道竖向暗纹。
        var gradBox = wall.AlongX
            ? new Box3(wall.From, wall.At - half, z0, wall.To, wall.At + half, z1)
            : new Box3(wall.At - half, wall.From, z0, wall.At + half, wall.To, z1);

        var color = Mix(C(0xC3B9AA), ctx.Theme.FloorTint, 0.10f);
        var mid = (from + to) / 2;
        var depth = wall.AlongX
            ? ctx.Projector.ViewDepth(mid, wall.At, (z0 + z1) / 2)
            : ctx.Projector.ViewDepth(wall.At, mid, (z0 + z1) / 2);
        ops.Add(new DrawOp(depth, (canvas, surface, c) =>
            DrawSolidBox(canvas, surface, c, box, color, 1.10f, 0.90f, 0.72f, wall.AlongX, capFrom, capTo, gradBox)));
    }

    /// <summary>
    /// 单层玻璃墙：沿墙中线的垂直平面（无厚度盒体），避免双层墙观感。
    /// 竖边线一律不画；墙顶亮线由 AddGlassWallTops 按整墙一笔画完。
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

        var p = ctx.Projector;
        var ax = wall.AlongX ? from : wall.At;
        var ay = wall.AlongX ? wall.At : from;
        var bx = wall.AlongX ? to : wall.At;
        var by = wall.AlongX ? wall.At : to;
        var line = new[]
        {
            p.Project(ax, ay, z0),
            p.Project(bx, by, z0),
            p.Project(bx, by, z1),
            p.Project(ax, ay, z1)
        };

        // 磨砂玻璃面拿「只含地板」的缓存模糊图整块盖上去（不透明），排到家具后面画就会把已画好的家具抹成一片雾，
        // 表现为柜子 / 床被切掉一截。玻璃墙是房间边界、家具永远在里面，所以磨砂时统一压到家具之前画，
        // 并用极小次序量固定相邻小段顺序（整墙亮线排其后 +0.01）。
        // 非磨砂 / 拖动中是半透明着色，用真实深度即可。
        var depth = ctx.Frosted
            ? GlassWallDepth(ctx, wall) + (from + to) * 0.5 * 1e-4 + z0 * 1e-6
            : p.ViewDepth((ax + bx) / 2, (ay + by) / 2, (z0 + z1) / 2);
        AddGlassOp(ops, ctx, wall, from, to, z0, z1, line, depth);
    }

    /// <summary>整道墙的两个端点（沿墙轴的起止），深度基准与渐变归一化都按整墙算。</summary>
    private static (double X0, double Y0, double X1, double Y1) WallEnds(WallSpec wall) =>
        wall.AlongX
            ? (wall.From, wall.At, wall.To, wall.At)
            : (wall.At, wall.From, wall.At, wall.To);

    /// <summary>
    /// 磨砂玻璃的深度基准：取「整道墙最靠后的角」再统一往前挪 GlassBehindFurniture。
    /// 墙被垂直墙切成很多小段，各段中点深度不同，短段中点可能比旁边家具还靠后，
    /// 转到某些角度就有一小段玻璃盖到家具上、把家具切掉一截；整墙基准让所有小段都稳定排在家具之前。
    /// </summary>
    private static double GlassWallDepth(RenderContext ctx, WallSpec wall)
    {
        var p = ctx.Projector;
        var (x0, y0, x1, y1) = WallEnds(wall);
        var far = Math.Max(
            Math.Max(p.ViewDepth(x0, y0, wall.Height), p.ViewDepth(x1, y1, wall.Height)),
            Math.Max(p.ViewDepth(x0, y0, 0), p.ViewDepth(x1, y1, 0)));
        return far - GlassBehindFurniture;
    }

    private static void AddGlassOp(
        List<DrawOp> ops,
        RenderContext ctx,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        SKPoint[] line,
        double depth)
    {
        var p = ctx.Projector;
        // 整道墙的投影四边形：供磨砂着色渐变归一化，切段后明暗仍连续。
        // 竖向必须按「整墙 0→层高」归一化，不能按本段 z0→z1：洞口上方那段只有十几厘米高，
        // 按自己高度铺一遍渐变就会把整条渐变压进窄条里，颜色比左右墙段深一档，
        // 洞口两侧于是各留下一条从墙顶贯到洞顶的竖暗带。
        var (x0, y0, x1, y1) = WallEnds(wall);
        var grad = new[]
        {
            p.Project(x0, y0, 0),
            p.Project(x1, y1, 0),
            p.Project(x1, y1, wall.Height),
            p.Project(x0, y0, wall.Height)
        };
        ops.Add(new DrawOp(depth, (canvas, surface, c) =>
            DrawGlassPlane(canvas, surface, c, line, grad)));
    }

    /// <summary>
    /// 玻璃面填充。磨砂时轮廓在屏幕水平方向各外扩 2px：墙端头 / 门洞两侧只要按抗锯齿收边，
    /// 就会和相邻墙的立面之间漏出 1px 背景，从墙顶贯穿到墙脚形成一列暗竖缝；
    /// 外扩后由 DrawFrostedFace 的像素对齐硬边夹回真实边界，墙不会变宽。
    /// 竖直方向不扩（顶/底边不是接缝，外扩会冒尖刺）；也不能沿墙轴在 world 里外延——
    /// 墙角处横墙沿 X、竖墙沿 Y，投影后两个外延点落在角点两侧，反而推开一条缝。
    /// 关闭磨砂时着色是半透明纯色，重叠会叠两次色冒出亮线，所以一律不扩。
    /// </summary>
    private static void DrawGlassPlane(
        SKCanvas canvas,
        SKSurface surface,
        RenderContext ctx,
        SKPoint[] line,
        SKPoint[] grad)
    {
        var cx = line.Average(q => q.X);
        // 两种模式都在屏幕水平方向各外扩 2px：外扩出去的部分交给 DrawFrostedFace 的
        // 像素对齐硬边裁掉，墙不会变宽，但能保证「相邻面共用的那条竖边」有东西可裁。
        // 关键是要裁到同一个像素格：磨砂面不透明、重叠无害；非磨砂面半透明，
        // 重叠 1px 就会叠两次色冒出一条亮竖线，留半像素抗锯齿又会叠出一条暗竖线。
        var e = 2.0f;
        var fill = line.Select(q => new SKPoint(q.X + (q.X < cx ? -e : e), q.Y)).ToArray();
        DrawFrostedFace(canvas, surface, ctx, line, fill, grad);
        // 墙脚不描高光边：贴着地板的亮线会把墙从地面上"剪"下来，像浮在半空；
        // 玻璃墙只靠磨砂面与地面的明暗差异划分边界就够。
    }

    /// <summary>
    /// 玻璃墙顶缘亮线：不管磨砂与否，都按「整道墙」一笔画完，两种模式外观一致，
    /// 松手从拖动切回磨砂时不会突然多出 / 少掉一条线。
    /// 各小段自己描会在接缝处叠出圆头亮点，带门洞的墙还会因为「不是整段」而整条不描；
    /// 单独按墙中点排深度则会在某些角度横穿近处家具。
    /// 磨砂时深度用整墙基准 +0.01（排在自己所有小段之后、仍在家具之前）；
    /// 非磨砂时取墙顶两端里更远的那个，保证不会盖到近处家具上。
    /// </summary>
    private static void AddGlassWallTops(List<DrawOp> ops, FloorPlanScene scene, RenderContext ctx)
    {
        var p = ctx.Projector;
        foreach (var wall in scene.Walls.Where(w => w.Material == WallMaterial.Glass))
        {
            var (x0, y0, x1, y1) = WallEnds(wall);
            var a = p.Project(x0, y0, wall.Height);
            var b = p.Project(x1, y1, wall.Height);
            var depth = ctx.Frosted
                ? GlassWallDepth(ctx, wall) + 0.01
                : Math.Min(p.ViewDepth(x0, y0, wall.Height), p.ViewDepth(x1, y1, wall.Height));
            ops.Add(new DrawOp(depth, (canvas, _, c) => DrawGlassTopLine(canvas, c, a, b)));
        }
    }

    private static void DrawGlassTopLine(SKCanvas canvas, RenderContext ctx, SKPoint a, SKPoint b)
    {
        using var bright = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(1.6 * ctx.Dpi),
            Color = new SKColor(255, 255, 255, 200),
            StrokeCap = SKStrokeCap.Round
        };
        canvas.DrawLine(a, b, bright);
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

    /// <summary>
    /// 门 = 一扇关着的浅色磨砂门扇，占满整个门洞，不另做门框。
    /// 门扇自己那圈细白边就是门缝，和玻璃墙切口上的竖线重合，整道墙看起来是连续的。
    /// 高度已由调用方钳到墙高。
    /// </summary>
    private static void AddDoorFrame(
        List<DrawOp> ops,
        WallSpec wall,
        OpeningSpec opening,
        double sill,
        double top,
        RenderContext ctx)
    {
        AddDoorLeaf(ops, wall, opening.From, opening.To, sill, top, ctx, opening.IsMainDoor);
    }

    private static void AddDoorLeaf(
        List<DrawOp> ops,
        WallSpec wall,
        double from,
        double to,
        double z0,
        double z1,
        RenderContext ctx,
        bool isMainDoor = false)
    {
        if (to - from < 0.02 || z1 - z0 < 0.05)
        {
            return;
        }

        var p = ctx.Projector;
        double ax, ay, bx, by;
        if (wall.AlongX)
        {
            ax = from; ay = wall.At; bx = to; by = wall.At;
        }
        else
        {
            ax = wall.At; ay = from; bx = wall.At; by = to;
        }

        // 门顶同样往上压几个像素进门头墙：盖住墙段底边抗锯齿在夜色底上留下的暗缝，
        // 不然门和墙之间会横一条黑线。深度仍按真实门顶算，不影响前后排序。
        var zT = z1 + Math.Max(0.008, 2.5 / ctx.Projector.Scale);
        var line = new[]
        {
            p.Project(ax, ay, z0),
            p.Project(bx, by, z0),
            p.Project(bx, by, zT),
            p.Project(ax, ay, zT)
        };
        // 深度取两端里更近的一个再往前一点：门扇缩在门框厚度里面，
        // 必须先于两侧门框画，门框的立面才能正确压在门扇边上
        var depth = Math.Min(
            p.ViewDepth(ax, ay, z1),
            p.ViewDepth(bx, by, z1)) - 0.001;
        ops.Add(new DrawOp(depth, (canvas, surface, c) =>
            DrawDoorLeaf(canvas, surface, c, line, isMainDoor && c.DarkMainDoor)));
    }

    private static void DrawDoorLeaf(
        SKCanvas canvas,
        SKSurface surface,
        RenderContext ctx,
        SKPoint[] line,
        bool dark = false)
    {
        // 门扇不做半透明：实心门板，跟墙面拉开层次又不至于变成白色门框。
        // 大门可选黑色：深色门板在浅色磨砂墙里一眼能认出入户门。
        var topColor = dark ? new SKColor(0x2C, 0x31, 0x38) : new SKColor(0xED, 0xF1, 0xF7);
        var bottomColor = dark ? new SKColor(0x16, 0x19, 0x1D) : new SKColor(0xCB, 0xD3, 0xE1);
        var seam = dark ? new SKColor(0x5C, 0x64, 0x70, 170) : new SKColor(0x76, 0x82, 0x94, 140);
        var handleColor = dark ? new SKColor(0xC9, 0xD0, 0xD9) : new SKColor(0x8E, 0x99, 0xA8);
        var cx = line.Average(q => q.X);
        var topY = line.Min(q => q.Y);
        var bottomY = line.Max(q => q.Y);
        using (var shader = SKShader.CreateLinearGradient(
                   new SKPoint(cx, topY),
                   new SKPoint(cx, bottomY),
                   new[] { topColor, bottomColor },
                   SKShaderTileMode.Clamp))
        using (var face = new SKPaint { IsAntialias = true, Shader = shader })
        using (var body = Polygon(line))
        {
            canvas.DrawPath(body, face);
        }

        // 门缝：一圈偏深的细线区分门扇和墙，不用白色（白色会看着像门框）
        using (var edge = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.0 * ctx.Dpi),
                   Color = seam
               })
        {
            canvas.DrawLine(line[0], line[1], edge);
            canvas.DrawLine(line[0], line[3], edge);
            canvas.DrawLine(line[1], line[2], edge);
        }

        // 门顶不描亮线：上面就是门头墙，门板与墙本身有明暗差，再描一条白线就像门框了

        // 把手：靠门框一侧的竖向短条，按像素画，避免再进深度排序
        var midY = (line[0].Y + line[3].Y) / 2;
        var hpx = (float)(Math.Min(line[0].X, line[1].X) + 6 * ctx.Dpi);
        var half = (float)(7 * ctx.Dpi);
        using var handle = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(2.2 * ctx.Dpi),
            StrokeCap = SKStrokeCap.Round,
            Color = handleColor
        };
        canvas.DrawLine(hpx, midY - half, hpx, midY + half, handle);
    }

    private static void AddWindowPanel(
        List<DrawOp> ops,
        WallSpec wall,
        OpeningSpec opening,
        RenderContext ctx,
        FloorPlanScene scene,
        HashSet<string> usedCurtains)
    {
        // 窗洞优先交给最近的窗帘点位：一个点位 = 一扇窗的一套窗帘，
        // 布帘 / 纱帘各按自己电机的开合度收拢；附近没有点位才退回原来的整幅闭合帘。
        var curtain = FindCurtainForOpening(scene, wall, opening, usedCurtains);
        var z1 = CurtainTop(wall, opening);

        if (curtain is not null)
        {
            usedCurtains.Add(curtain.Id);

            // 先画玻璃再画帘：帘子完全拉开时窗口不能变成一个空心洞。
            var top = Math.Min(WindowTop(wall, opening), z1);
            var sill = Math.Min(opening.Sill, Math.Max(0, top - 0.04));
            if (top - sill > 0.08)
            {
                const double thickness = 0.02;
                var half = thickness / 2;
                var glassBox = wall.AlongX
                    ? new Box3(opening.From + 0.02, wall.At - half, sill + 0.02,
                        opening.To - 0.02, wall.At + half, top - 0.02)
                    : new Box3(wall.At - half, opening.From + 0.02, sill + 0.02,
                        wall.At + half, opening.To - 0.02, top - 0.02);
                AddGlassBox(ops, ctx, glassBox, 0.3);
            }

            if (z1 - 0.02 < 0.25)
            {
                return;
            }

            var (a, b) = CurtainSpan(wall, opening);
            var blackout = curtain.FindCurtainLayer(CurtainLayerRole.Blackout);
            var sheer = curtain.FindCurtainLayer(CurtainLayerRole.Sheer);
            if (blackout is null && sheer is null)
            {
                AddClosedCurtain(ops, wall, opening, ctx, a, b, z1);
                return;
            }

            // 先布帘后纱帘：纱帘更靠室内，半透明叠在布帘上，两层形态一眼能分开。
            if (blackout is not null)
            {
                AddCurtainLayer(ops, wall, ctx, a, b, z1, blackout, CurtainLayerRole.Blackout);
            }

            if (sheer is not null)
            {
                AddCurtainLayer(ops, wall, ctx, a, b, z1, sheer, CurtainLayerRole.Sheer);
            }

            return;
        }

        // 没有对应窗帘点位的窗洞保持原样：一幅完全合拢的布帘，玻璃只在窗口太矮时补。
        if (z1 - 0.02 >= 0.25)
        {
            var (a, b) = CurtainSpan(wall, opening);
            AddClosedCurtain(ops, wall, opening, ctx, a, b, z1);
            return;
        }

        var fallbackTop = WindowTop(wall, opening);
        var fallbackSill = Math.Min(opening.Sill, Math.Max(0, fallbackTop - 0.04));
        {
            const double thickness = 0.02;
            var half = thickness / 2;
            var box = wall.AlongX
                ? new Box3(opening.From + 0.02, wall.At - half, fallbackSill + 0.02,
                    opening.To - 0.02, wall.At + half, fallbackTop - 0.02)
                : new Box3(wall.At - half, opening.From + 0.02, fallbackSill + 0.02,
                    wall.At + half, opening.To - 0.02, fallbackTop - 0.02);
            AddGlassBox(ops, ctx, box, 0.3);
        }
    }

    /// <summary>
    /// 找离这扇窗最近的窗帘点位。距离按点位到窗洞线段的平面距离算，
    /// 2.2m 内才算；已经挂过帘的点位跳过，避免一个点位被两扇窗重复使用。
    /// </summary>
    private static DeviceSpec? FindCurtainForOpening(
        FloorPlanScene scene,
        WallSpec wall,
        OpeningSpec opening,
        HashSet<string> used)
    {
        var (x0, y0, x1, y1) = wall.AlongX
            ? (Math.Min(opening.From, opening.To), wall.At, Math.Max(opening.From, opening.To), wall.At)
            : (wall.At, Math.Min(opening.From, opening.To), wall.At, Math.Max(opening.From, opening.To));

        var vx = x1 - x0;
        var vy = y1 - y0;
        var len2 = vx * vx + vy * vy;
        DeviceSpec? best = null;
        var bestDistance = 2.2;

        foreach (var device in scene.Devices)
        {
            if (device.Icon != DeviceIconKind.Curtain || device.CurtainLayers.Count == 0) continue;
            if (used.Contains(device.Id)) continue;

            var t = len2 <= 1e-9
                ? 0
                : Math.Clamp(((device.X - x0) * vx + (device.Y - y0) * vy) / len2, 0, 1);
            var px = x0 + vx * t;
            var py = y0 + vy * t;
            var dx = device.X - px;
            var dy = device.Y - py;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance >= bestDistance) continue;

            bestDistance = distance;
            best = device;
        }

        return best;
    }

    /// <summary>一个帘层的绘制项：布帘厚实不透明，纱帘更靠室内、更透、褶更细。</summary>
    private static void AddCurtainLayer(
        List<DrawOp> ops,
        WallSpec wall,
        RenderContext ctx,
        double a,
        double b,
        double z1,
        CurtainLayerSpec layer,
        CurtainLayerRole role)
    {
        const double z0 = 0.02;
        if (z1 - z0 < 0.25) return;

        var isSheer = role == CurtainLayerRole.Sheer;
        // 两层贴墙叠放：布帘贴墙，纱帘再往室内让 2cm 多，侧面看是两层。
        var half = isSheer ? 0.052 : 0.030;
        var box = wall.AlongX
            ? new Box3(a, wall.At - half, z0, b, wall.At + half, z1)
            : new Box3(wall.At - half, a, z0, wall.At + half, b, z1);

        // 帘子排在墙和玻璃之后；纱帘再晚一点，半透明地盖在布帘前面。
        var depth = DepthOf(ctx.Projector, box) + (isSheer ? 0.38 : 0.34);
        var percent = Math.Clamp(layer.OpenPercent, 0, 100);
        ops.Add(new DrawOp(depth, (canvas, _, c) =>
            DrawCurtainLayer(canvas, c, wall, box, a, b, z0, z1, percent, isSheer)));
    }

    /// <summary>
    /// 按开合度把一层帘分成左右两片：0 = 两片在中线合拢，100 = 收到洞口两侧。
    /// 全开时仍留一小叠褶，不然帘子会像凭空消失。
    /// </summary>
    private static void DrawCurtainLayer(
        SKCanvas canvas,
        RenderContext ctx,
        WallSpec wall,
        Box3 box,
        double a,
        double b,
        double z0,
        double z1,
        int percent,
        bool isSheer)
    {
        var width = b - a;
        if (width < 0.03) return;

        var closedHalf = width * (100 - percent) / 200.0;
        var openHalf = Math.Min(0.16, width * 0.14);
        var panel = Math.Clamp(Math.Max(closedHalf, openHalf), Math.Min(0.03, width * 0.4), width * 0.5);

        DrawCurtainPanel(canvas, ctx, wall, box, a, a + panel, z0, z1, isSheer);
        if (b - panel > a + panel + 0.005)
        {
            DrawCurtainPanel(canvas, ctx, wall, box, b - panel, b, z0, z1, isSheer);
        }
        else if (percent < 100)
        {
            // 合拢时两片在中线相接；再补一片右帘，接缝才落得准。
            DrawCurtainPanel(canvas, ctx, wall, box, b - panel, b, z0, z1, isSheer);
        }
    }

    /// <summary>画一片帘：底色 + 竖向褶皱 + 上下/左右压暗 + 帘头与下摆。</summary>
    private static void DrawCurtainPanel(
        SKCanvas canvas,
        RenderContext ctx,
        WallSpec wall,
        Box3 box,
        double panelA,
        double panelB,
        double z0,
        double z1,
        bool isSheer)
    {
        var width = panelB - panelA;
        if (width < 0.01) return;

        var p = ctx.Projector;
        var faceY = p.CameraFromPositiveY ? box.Y1 : box.Y0;
        var faceX = p.CameraFromPositiveX ? box.X1 : box.X0;
        SKPoint At(double along, double z) => wall.AlongX
            ? p.Project(along, faceY, z)
            : p.Project(faceX, along, z);

        var fabric = isSheer
            ? ctx.Theme.Name == "夜晚" ? C(0xDCEBFF) : C(0xF3F8FF)
            : ctx.Theme.Name == "夜晚" ? C(0xD7E2F0) : C(0xE4EDF8);
        var shadow = isSheer
            ? C(0xB9CCE3)
            : ctx.Theme.Name == "夜晚" ? C(0x7E93AF) : C(0x93A7BF);
        var alpha = isSheer ? (byte)118 : (byte)250;

        // 布帘 4cm 一道粗直褶，纱帘用更宽的 S 形波褶：形态和材质都能分开。
        var spacing = isSheer ? 0.052 : 0.042;
        var folds = Math.Max(2, (int)Math.Round(width / spacing));
        var screenWidth = Distance(At(panelA, z0), At(panelB, z0));
        var foldPixels = screenWidth / folds;
        var foldStep = Math.Max(1, (int)Math.Ceiling(2.4 / Math.Max(0.35, foldPixels)));
        var ridgeVisible = foldPixels >= 2.8;

        var cuts = new double[folds + 1];
        var weightSum = 0.0;
        for (var i = 1; i <= folds; i++)
        {
            var n = Math.Abs(Math.Sin(i * 12.9898 + (isSheer ? 4.17 : 0.0)) * 43758.5453);
            cuts[i] = 0.80 + 0.40 * (n - Math.Floor(n));
            weightSum += cuts[i];
        }

        var acc = 0.0;
        for (var i = 1; i <= folds; i++)
        {
            acc += cuts[i];
            cuts[i] = acc / weightSum;
        }

        // 帘顶压进上方墙段几像素，盖住墙段底边和帘顶之间的抗锯齿暗线。
        var zT = z1 + Math.Max(0.012, 4.0 / ctx.Projector.Scale);
        FillFlat(
            canvas,
            new[] { At(panelA, z0), At(panelB, z0), At(panelB, zT), At(panelA, zT) },
            fabric.WithAlpha(alpha));

        if (isSheer)
        {
            DrawSheerSLines(canvas, ctx, At, panelA, width, z0, z1, folds, cuts, foldStep);
        }
        else
        {
            using var crease = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(1.0 * ctx.Dpi),
                Color = shadow.WithAlpha(ridgeVisible ? (byte)96 : (byte)124)
            };
            for (var i = 0; i < folds; i += foldStep)
            {
                var t = panelA + width * cuts[i];
                canvas.DrawLine(At(t, z0), At(t, z1), crease);

                if (!ridgeVisible) continue;

                var t0 = panelA + width * cuts[i];
                var t1 = panelA + width * cuts[i + 1];
                var span = t1 - t0;
                var wa = t0 + span * 0.30;
                var wb = t1 - span * 0.30;
                FillFlat(
                    canvas,
                    new[] { At(wa, z0), At(wb, z0), At(wb, z1), At(wa, z1) },
                    new SKColor(255, 255, 255, 44));
            }
        }

        // 纱帘加一道很轻的横向珠光，正面看是透光的，不会和布帘混成一块。
        if (isSheer)
        {
            using var sheen = SKShader.CreateLinearGradient(
                At(panelA, z0),
                At(panelB, z0),
                new[]
                {
                    new SKColor(255, 255, 255, 0),
                    new SKColor(255, 255, 255, 38),
                    new SKColor(255, 255, 255, 0)
                },
                new[] { 0f, 0.42f, 1f },
                SKShaderTileMode.Clamp);
            using var sheenPath = Polygon(new[] { At(panelA, z0), At(panelB, z0), At(panelB, z1), At(panelA, z1) });
            using var sheenPaint = new SKPaint { IsAntialias = true, Shader = sheen };
            canvas.DrawPath(sheenPath, sheenPaint);
        }

        // 上沿压暗、下摆更暗，整片帘子才有垂感；纱帘只压一点点。
        using (var shade = SKShader.CreateLinearGradient(
                   At((panelA + panelB) * 0.5, z1),
                   At((panelA + panelB) * 0.5, z0),
                   new[]
                   {
                       new SKColor(0, 0, 0, isSheer ? (byte)10 : (byte)30),
                       new SKColor(0, 0, 0, 0),
                       new SKColor(0, 0, 0, isSheer ? (byte)16 : (byte)46)
                   },
                   new[] { 0f, 0.45f, 1f },
                   SKShaderTileMode.Clamp))
        using (var shadePath = Polygon(new[] { At(panelA, z0), At(panelB, z0), At(panelB, z1), At(panelA, z1) }))
        using (var shadePaint = new SKPaint { IsAntialias = true, Shader = shade })
        {
            canvas.DrawPath(shadePath, shadePaint);
        }

        // 左右边缘压暗，两片帘的接缝和靠墙的一侧才收得住。
        using (var edge = SKShader.CreateLinearGradient(
                   At(panelA, z0),
                   At(panelB, z0),
                   new[]
                   {
                       new SKColor(0, 0, 0, isSheer ? (byte)8 : (byte)24),
                       new SKColor(0, 0, 0, 0),
                       new SKColor(0, 0, 0, isSheer ? (byte)8 : (byte)22)
                   },
                   new[] { 0f, 0.2f, 1f },
                   SKShaderTileMode.Clamp))
        using (var edgePath = Polygon(new[] { At(panelA, z0), At(panelB, z0), At(panelB, z1), At(panelA, z1) }))
        using (var edgePaint = new SKPaint { IsAntialias = true, Shader = edge })
        {
            canvas.DrawPath(edgePath, edgePaint);
        }

        using (var head = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)((isSheer ? 1.6 : 2.4) * ctx.Dpi),
                   Color = new SKColor(0, 0, 0, isSheer ? (byte)12 : (byte)20)
               })
        {
            canvas.DrawLine(At(panelA, z1 - 0.014), At(panelB, z1 - 0.014), head);
        }

        using (var hem = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.1 * ctx.Dpi),
                   Color = Scale(fabric, 0.66f).WithAlpha(isSheer ? (byte)38 : (byte)70)
               })
        {
            if (isSheer)
            {
                // 纱帘下摆也走一条很浅的 S 波，不跟布帘一样是直边
                using var hemPath = new SKPath();
                const int hemSteps = 24;
                var waves = Math.Clamp(folds / 4, 2, 6);
                for (var s = 0; s <= hemSteps; s++)
                {
                    var u = s / (double)hemSteps;
                    var along = panelA + width * u;
                    var waveZ = z0 + 0.05 + Math.Sin(u * Math.PI * 2 * waves) * 0.008;
                    var point = At(along, waveZ);
                    if (s == 0) hemPath.MoveTo(point);
                    else hemPath.LineTo(point);
                }
                canvas.DrawPath(hemPath, hem);
            }
            else
            {
                canvas.DrawLine(At(panelA, z0 + 0.035), At(panelB, z0 + 0.035), hem);
            }
        }
    }

    /// <summary>
    /// 纱帘的 S 形波褶：每条褶线沿高度做一次正负摆动，相邻褶方向相反；
    /// 用宽一点的柔光 + 细阴影叠出波浪面，和布帘的竖直粗褶区分开。
    /// </summary>
    private static void DrawSheerSLines(
        SKCanvas canvas,
        RenderContext ctx,
        Func<double, double, SKPoint> at,
        double panelA,
        double width,
        double z0,
        double z1,
        int folds,
        double[] cuts,
        int foldStep)
    {
        var amplitude = Math.Clamp(width * 0.055, 0.012, 0.036);
        var dpi = (float)ctx.Dpi;

        using var halo = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 5.0f * dpi,
            StrokeCap = SKStrokeCap.Round,
            Color = new SKColor(0xD7, 0xE8, 0xFF, 16)
        };
        using var shadow = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.15f * dpi,
            StrokeCap = SKStrokeCap.Round,
            Color = new SKColor(0x8F, 0xAB, 0xC9, 56)
        };
        using var light = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.05f * dpi,
            StrokeCap = SKStrokeCap.Round,
            Color = new SKColor(255, 255, 255, 34)
        };

        const int segments = 12;
        for (var i = 0; i < folds; i += foldStep)
        {
            var t = panelA + width * cuts[i];
            var phase = i * Math.PI;
            using var path = BuildSheerSLine(at, t, phase, amplitude, z0, z1, panelA, panelA + width, segments);
            using var lightPath = BuildSheerSLine(at, t + 0.008, phase, amplitude * 0.9, z0, z1,
                panelA, panelA + width, segments);
            canvas.DrawPath(path, halo);
            canvas.DrawPath(path, shadow);
            canvas.DrawPath(lightPath, light);
        }
    }

    private static SKPath BuildSheerSLine(
        Func<double, double, SKPoint> at,
        double along,
        double phase,
        double amplitude,
        double z0,
        double z1,
        double min,
        double max,
        int segments)
    {
        var path = new SKPath();
        for (var s = 0; s <= segments; s++)
        {
            var u = s / (double)segments;
            var z = z1 - (z1 - z0) * u;
            var offset = amplitude * Math.Cos(Math.PI * u + phase);
            var x = Math.Clamp(along + offset, min + 0.002, max - 0.002);
            var point = at(x, z);
            if (s == 0) path.MoveTo(point);
            else path.LineTo(point);
        }

        return path;
    }

    private static double Distance(SKPoint a, SKPoint b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>窗洞顶标高：不高于墙。</summary>
    private static double WindowTop(WallSpec wall, OpeningSpec opening) =>
        Math.Min(opening.Top, wall.Height);

    /// <summary>帘子顶标高：比层高低一截，挂在洞口上方一点。</summary>
    private static double CurtainTop(WallSpec wall, OpeningSpec opening) =>
        Math.Min(wall.Height - CurtainHeadGap, opening.Top + 0.10);

    /// <summary>帘子的横向范围：洞口左右各压过一点点，夹在墙内。</summary>
    private static (double A, double B) CurtainSpan(WallSpec wall, OpeningSpec opening)
    {
        const double over = 0.06;
        var a = Math.Max(wall.From + 0.02, opening.From - over);
        var b = Math.Min(wall.To - 0.02, opening.To + over);
        if (b - a < 0.12)
        {
            var mid = (opening.From + opening.To) * 0.5;
            a = mid - 0.06;
            b = mid + 0.06;
        }

        return (a, b);
    }

    /// <summary>
    /// 窗洞的闭合窗帘。默认关闭模式：整幅帘子把洞口完全遮住，不左右分开。
    /// 帘子挂在洞口顶上（比层高低一截），下摆几乎落地，左右各压过洞口一点点。
    /// </summary>
    private static void AddClosedCurtain(
        List<DrawOp> ops,
        WallSpec wall,
        OpeningSpec opening,
        RenderContext ctx,
        double a,
        double b,
        double z1)
    {
        const double z0 = 0.02;
        if (z1 - z0 < 0.25)
        {
            return;
        }

        const double half = 0.028;
        var box = wall.AlongX
            ? new Box3(a, wall.At - half, z0, b, wall.At + half, z1)
            : new Box3(wall.At - half, a, z0, wall.At + half, b, z1);

        // 排在墙之后：帘子要盖住墙段、门槛线和窗玻璃
        var depth = DepthOf(ctx.Projector, box) + 0.3;
        ops.Add(new DrawOp(depth, (canvas, _, c) =>
            DrawClosedCurtain(canvas, c, wall, box, a, b, z0, z1)));
    }

    /// <summary>画一幅闭合窗帘：竖向褶皱靠明暗交替，顶上一条帘杆，下摆一道浅浅的收边阴影。</summary>
    private static void DrawClosedCurtain(
        SKCanvas canvas,
        RenderContext ctx,
        WallSpec wall,
        Box3 box,
        double a,
        double b,
        double z0,
        double z1)
    {
        var p = ctx.Projector;
        // 墙是玻璃，两面都看得见；褶皱画在朝向镜头的那一面
        var faceY = p.CameraFromPositiveY ? box.Y1 : box.Y0;
        var faceX = p.CameraFromPositiveX ? box.X1 : box.X0;
        var backY = p.CameraFromPositiveY ? box.Y0 : box.Y1;
        var backX = p.CameraFromPositiveX ? box.X0 : box.X1;
        SKPoint At(double t, double z) => wall.AlongX
            ? p.Project(a + (b - a) * t, faceY, z)
            : p.Project(faceX, a + (b - a) * t, z);
        SKPoint AtBack(double t, double z) => wall.AlongX
            ? p.Project(a + (b - a) * t, backY, z)
            : p.Project(backX, a + (b - a) * t, z);

        var fabric = ctx.Theme.Name == "夜晚" ? C(0xD7E2F0) : C(0xE4EDF8);
        var fabricShadow = ctx.Theme.Name == "夜晚" ? C(0x7E93AF) : C(0x93A7BF);
        // 布帘要能挡住背后的玻璃和室外，只留一点点透光，否则褶皱会被背后的亮面吃掉
        const byte alpha = 250;

        // 帘顶往上多铺几个像素压进上方墙段：墙段底边的抗锯齿半透明行落在夜色底上是暗的，
        // 帘子自己的顶边抗锯齿又盖不满它，接缝处会留一条黑线；实色帘头压上去接缝就没了。
        var zT = z1 + Math.Max(0.012, 4.0 / ctx.Projector.Scale);

        // 每 4cm 一道褶，宽度做 ±20% 的轻微随机，才不像印刷出来的条纹
        var width = b - a;
        var folds = Math.Max(3, (int)Math.Round(width / 0.04));
        // 屏幕上一道褶不到 4px 时只留底色，再叠高光会起摩尔纹
        var foldPixels = Math.Abs((At(1, z0).X - At(0, z0).X) / folds);
        // 缩远了每道褶不到 3px：隔几道画一条，帘面才不会糊成一片白
        var foldStep = Math.Max(1, (int)Math.Ceiling(2.6 / Math.Max(0.35, foldPixels)));
        var ridgeVisible = foldPixels >= 3;

        var cuts = new double[folds + 1];
        var weightSum = 0.0;
        for (var i = 1; i <= folds; i++)
        {
            var n = Math.Abs(Math.Sin(i * 12.9898) * 43758.5453);
            cuts[i] = 0.78 + 0.44 * (n - Math.Floor(n));
            weightSum += cuts[i];
        }

        var acc = 0.0;
        for (var i = 1; i <= folds; i++)
        {
            acc += cuts[i];
            cuts[i] = acc / weightSum;
        }

        // 帘体就是贴在墙面上的布，两端不补侧立面：侧立面在斜视角下会变成两块多余的竖板。
        FillFlat(canvas, new[] { At(0, z0), At(1, z0), At(1, zT), At(0, zT) }, fabric.WithAlpha(alpha));

        using (var crease = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.0 * ctx.Dpi),
                   // 缩远了线更少，就压得重一点，帘面才不是一整片白
                   Color = fabricShadow.WithAlpha(ridgeVisible ? (byte)96 : (byte)124)
               })
        {
            for (var i = 0; i < folds; i += foldStep)
            {
                // 褶沟：压一条淡蓝灰的暗线，密排的褶皱才分得开
                canvas.DrawLine(At(cuts[i], z0), At(cuts[i], z1), crease);

                if (!ridgeVisible)
                {
                    continue;
                }

                // 褶脊：每道褶中间提亮一条，布面才有鼓起来的感觉
                var t0 = cuts[i];
                var t1 = cuts[i + 1];
                var span = t1 - t0;
                var wa = t0 + span * 0.30;
                var wb = t1 - span * 0.30;
                FillFlat(
                    canvas,
                    new[] { At(wa, z0), At(wb, z0), At(wb, z1), At(wa, z1) },
                    new SKColor(255, 255, 255, 44));
            }
        }

        // 上沿压暗一点、下摆更暗，整幅帘子才有垂下来的分量
        using (var shade = SKShader.CreateLinearGradient(
                   At(0.5, z1),
                   At(0.5, z0),
                   new[]
                   {
                       new SKColor(0, 0, 0, 30),
                       new SKColor(0, 0, 0, 0),
                       new SKColor(0, 0, 0, 46)
                   },
                   new[] { 0f, 0.45f, 1f },
                   SKShaderTileMode.Clamp))
        using (var shadePath = Polygon(new[] { At(0, z0), At(1, z0), At(1, z1), At(0, z1) }))
        using (var shadePaint = new SKPaint { IsAntialias = true, Shader = shade })
        {
            canvas.DrawPath(shadePath, shadePaint);
        }

        // 左右两头也压一点暗，帘面不会整片平掉
        using (var edge = SKShader.CreateLinearGradient(
                   At(0, z0),
                   At(1, z0),
                   new[]
                   {
                       new SKColor(0, 0, 0, 24),
                       new SKColor(0, 0, 0, 0),
                       new SKColor(0, 0, 0, 22)
                   },
                   new[] { 0f, 0.2f, 1f },
                   SKShaderTileMode.Clamp))
        using (var edgePath = Polygon(new[] { At(0, z0), At(1, z0), At(1, z1), At(0, z1) }))
        using (var edgePaint = new SKPaint { IsAntialias = true, Shader = edge })
        {
            canvas.DrawPath(edgePath, edgePaint);
        }

        // 帘子挂上去的地方布会挤一下，上沿留一道很浅的暗褶
        using (var head = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(2.4 * ctx.Dpi),
                   Color = new SKColor(0, 0, 0, 20)
               })
        {
            canvas.DrawLine(At(0, z1 - 0.014), At(1, z1 - 0.014), head);
        }

        // 下摆离地那一小段是暗的，帘子才站得住
        using (var hem = new SKPaint
               {
                   IsAntialias = true,
                   Style = SKPaintStyle.Stroke,
                   StrokeWidth = (float)(1.1 * ctx.Dpi),
                   Color = Scale(fabric, 0.66f).WithAlpha(70)
               })
        {
            canvas.DrawLine(At(0, z0 + 0.035), At(1, z0 + 0.035), hem);
        }
    }

    // ---------------------------------------------------------------------
    // 基础绘制
    // ---------------------------------------------------------------------

    /// <summary>盒子朝镜头的 ±X 立面（左下、右下、右上、左上）。</summary>
    private static SKPoint[] FrontXFace(FloorPlanProjector p, Box3 b)
    {
        var x = p.CameraFromPositiveX ? b.X1 : b.X0;
        return new[]
        {
            p.Project(x, b.Y0, b.Z0),
            p.Project(x, b.Y1, b.Z0),
            p.Project(x, b.Y1, b.Z1),
            p.Project(x, b.Y0, b.Z1)
        };
    }

    private static SKPoint[] TopFace(FloorPlanProjector p, Box3 b) => new[]
    {
        p.Project(b.X0, b.Y0, b.Z1),
        p.Project(b.X1, b.Y0, b.Z1),
        p.Project(b.X1, b.Y1, b.Z1),
        p.Project(b.X0, b.Y1, b.Z1)
    };

    /// <summary>盒子朝镜头的 ±Y 立面（左下、右下、右上、左上）。</summary>
    private static SKPoint[] FrontYFace(FloorPlanProjector p, Box3 b)
    {
        var y = p.CameraFromPositiveY ? b.Y1 : b.Y0;
        return new[]
        {
            p.Project(b.X0, y, b.Z0),
            p.Project(b.X1, y, b.Z0),
            p.Project(b.X1, y, b.Z1),
            p.Project(b.X0, y, b.Z1)
        };
    }

    private static void DrawSolidBox(
        SKCanvas canvas,
        SKSurface? surface,
        RenderContext ctx,
        Box3 b,
        SKColor color,
        float topFactor,
        float xFactor,
        float yFactor,
        bool alongX = true,
        bool capFrom = true,
        bool capTo = true,
        Box3? gradBox = null)
    {
        var p = ctx.Projector;
        var top = TopFace(p, b);
        var xFace = FrontXFace(p, b);
        var yFace = FrontYFace(p, b);

        // 被切成小段的墙：渐变按「整段原始墙」的投影范围归一化，
        // 否则每小段各自从头渐变，切口处会出现明暗台阶。
        var gb = gradBox ?? b;
        var gradTop = TopFace(p, gb);
        var gradLong = alongX ? FrontYFace(p, gb) : FrontXFace(p, gb);

        // 切口那一侧的端面是「假端面」，画了会在墙中间多出一道竖缝。
        var drawXFace = !alongX || (p.CameraFromPositiveX ? capTo : capFrom);
        var drawYFace = alongX || (p.CameraFromPositiveY ? capTo : capFrom);

        if (drawYFace)
        {
            FillFace(canvas, yFace, color, yFactor * 0.96f, yFactor * 0.72f, ctx.Dpi, alongX ? gradLong : null);
        }

        if (drawXFace)
        {
            FillFace(canvas, xFace, color, xFactor, xFactor * 0.78f, ctx.Dpi, alongX ? null : gradLong);
        }

        FillFace(canvas, top, color, topFactor, topFactor * 0.93f, ctx.Dpi, gradTop);

        using var edge = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(0.55 * ctx.Dpi),
            Color = new SKColor(255, 255, 255, 18)
        };

        if (capFrom && capTo)
        {
            using var topPath = Polygon(top);
            canvas.DrawPath(topPath, edge);
        }
        else
        {
            // 顶面描边只画真端头那几条，切口边不描，避免墙顶出现分段线。
            if (alongX || capFrom)
            {
                canvas.DrawLine(top[0], top[1], edge);
            }

            if (alongX || capTo)
            {
                canvas.DrawLine(top[2], top[3], edge);
            }

            if (!alongX || capFrom)
            {
                canvas.DrawLine(top[3], top[0], edge);
            }

            if (!alongX || capTo)
            {
                canvas.DrawLine(top[1], top[2], edge);
            }
        }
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
        var xFace = FrontXFace(p, b);
        var yFace = FrontYFace(p, b);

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

    /// <summary>
    /// 出整屏磨砂底图。downscale &gt; 1 时先降采样再模糊，模糊半径同比例缩小，
    /// 放大回屏幕尺寸后观感与全分辨率几乎一致，但耗时按面积下降（3 倍降采样约省 8 成）。
    /// 拖动旋转 / 捏合每帧都要出图，靠它才能一直保留磨砂。
    /// </summary>
    private static SKImage CreateFrostedBackdrop(SKSurface surface, double dpi, int downscale = 1)
    {
        using var snapshot = surface.Snapshot();
        downscale = Math.Max(1, downscale);
        var width = Math.Max(1, (snapshot.Width + downscale - 1) / downscale);
        var height = Math.Max(1, (snapshot.Height + downscale - 1) / downscale);
        var info = new SKImageInfo(
            width,
            height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using var blurred = SKSurface.Create(info)
            ?? throw new InvalidOperationException("无法创建磨砂缓存画布");
        // 模糊半径收小：原来的 8px 把背后的房间糊成一片雾，玻璃墙看着像一块毛玻璃板；
        // 5px 还能看出墙后家具的影子，更像玻璃
        var sigma = (float)(5 * dpi / downscale);
        using var filter = SKImageFilter.CreateBlur(sigma, sigma);
        using var paint = new SKPaint { IsAntialias = true, ImageFilter = filter };
        blurred.Canvas.Clear(SKColors.Transparent);
        blurred.Canvas.DrawImage(
            snapshot,
            new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
            paint);
        return blurred.Snapshot();
    }

    private static void DrawFrostedFace(
        SKCanvas canvas,
        SKSurface surface,
        RenderContext ctx,
        SKPoint[] face,
        SKPoint[]? fillFace = null,
        SKPoint[]? gradFace = null,
        byte tintTopAlpha = 38,
        byte tintBottomAlpha = 11,
        SKColor? tintColor = null)
    {
        // fillFace：磨砂底与着色都按这个（屏幕空间水平外扩 1px 的）四边形铺，盖住相邻面之间
        // 抗锯齿 clip 的过渡带。
        var fill = fillFace ?? face;
        using var clipPath = Polygon(fill);

        // 着色渐变按整道墙的投影范围归一化，切段后仍连续，不在切口处重置明暗。
        var g = gradFace ?? face;
        var topY = g.Min(q => q.Y);
        var bottomY = g.Max(q => q.Y);
        var cx = g.Average(q => q.X);
        var tintBase = tintColor ?? ctx.Theme.WallTint;
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(cx, topY),
            new SKPoint(cx, bottomY),
            new[]
            {
                tintBase.WithAlpha(tintTopAlpha),
                tintBase.WithAlpha(tintBottomAlpha)
            },
            SKShaderTileMode.Clamp);

        canvas.Save();
        // 抗锯齿 clip：斜向顶边不能出锯齿。边界像素的半透明必须是「底图 + 着色」整体半透明，
        // 所以两者合成一个 shader 一次画完。若分两次画，后画墙面的边界像素只着色一半、
        // 提亮不足，就会留下一列比两侧暗的 1px 竖黑线；合成后相邻墙面颜色相同，接缝不可见。
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);

        // 左右切口改用像素对齐的硬边收口，抗锯齿只留给斜向的顶边 / 底边。
        // 切段后每段的左右边都是屏幕竖直线，相邻段又各外扩 2px 互相压住；若竖边也走抗锯齿，
        // 重叠带里两层半透明磨砂会互相叠色，在墙上留下一列列比两侧更亮的 1px 竖线
        // （墙面暗、背后地板亮时最明显，就是那排"白色竖线"）。硬边只管覆盖、不混合。
        var fb = clipPath.Bounds;
        float hardLeft;
        float hardRight;
        if (ctx.Frosted)
        {
            // 磨砂面不透明，相邻面重叠只是后画的盖住先画的，重叠反而能盖住缝。
            hardLeft = (float)Math.Floor(face.Min(q => q.X));
            hardRight = (float)Math.Ceiling(face.Max(q => q.X));
        }
        else
        {
            // 非磨砂是半透明着色：重叠 = 叠两次色出亮线，各留抗锯齿 = 两个半像素叠成暗线。
            // 唯一不出线的做法是让相邻面在同一个像素格上「对缝」——共用的那条竖边
            // 在同墙上投影出的 X 完全相同，四舍五入后必然得到同一个整数，
            // 于是前一段画到该像素左侧、后一段从该像素画起，不重不漏。
            hardLeft = (float)Math.Round(face.Min(q => q.X), MidpointRounding.AwayFromZero);
            hardRight = (float)Math.Round(face.Max(q => q.X), MidpointRounding.AwayFromZero);
        }

        if (hardLeft > fb.Left + 0.01f)
        {
            canvas.ClipRect(new SKRect(hardLeft, -100000f, 100000f, 100000f), SKClipOperation.Intersect, false);
        }

        if (hardRight < fb.Right - 0.01f)
        {
            canvas.ClipRect(new SKRect(-100000f, -100000f, hardRight, 100000f), SKClipOperation.Intersect, false);
        }

        if (!ctx.Frosted)
        {
            // 关闭墙体模糊：不取底图、不跑模糊，只用着色把玻璃面画实一点，
            // 观感从「磨砂玻璃」变成「干净的一块半透明玻璃」。
            var flatTop = (byte)Math.Clamp(tintTopAlpha + 26, 0, 255);
            var flatBottom = (byte)Math.Clamp(tintBottomAlpha + 14, 0, 255);
            using var flatShader = SKShader.CreateLinearGradient(
                new SKPoint(cx, topY),
                new SKPoint(cx, bottomY),
                new[]
                {
                    tintBase.WithAlpha(flatTop),
                    tintBase.WithAlpha(flatBottom)
                },
                SKShaderTileMode.Clamp);
            using var flatPaint = new SKPaint { IsAntialias = false, Shader = flatShader };
            canvas.DrawRect(clipPath.Bounds, flatPaint);
            canvas.Restore();
            return;
        }

        if (ctx.FrostedBackdrop is { } backdrop)
        {
            // 拖动期间的底图是降采样版：采样矩阵放大回屏幕像素，才和墙面对得上
            var sx = ctx.FrostedBackdropScaleX;
            var sy = ctx.FrostedBackdropScaleY;
            using var imageShader = sx > 1.001f || sy > 1.001f
                ? backdrop.ToShader(
                    SKShaderTileMode.Clamp,
                    SKShaderTileMode.Clamp,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
                    SKMatrix.CreateScale(sx, sy))
                : backdrop.ToShader();
            using var composed = SKShader.CreateCompose(imageShader, shader, SKBlendMode.SrcOver);
            using var paint = new SKPaint { IsAntialias = false, Shader = composed };
            canvas.DrawRect(clipPath.Bounds, paint);
        }
        else
        {
            // 无缓存底图（非快速玻璃模式）：现拍现模糊，退化为两遍绘制。
            using var snapshot = surface.Snapshot();
            using var imageShader = snapshot.ToShader();
            using var filter = SKImageFilter.CreateBlur((float)(5 * ctx.Dpi), (float)(5 * ctx.Dpi));
            using var blurPaint = new SKPaint { IsAntialias = false, Shader = imageShader, ImageFilter = filter };
            canvas.DrawRect(clipPath.Bounds, blurPaint);
            using var tint = new SKPaint { IsAntialias = false, Shader = shader };
            canvas.DrawRect(clipPath.Bounds, tint);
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
        var xFace = FrontXFace(p, b);
        var yFace = FrontYFace(p, b);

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
        double dpi,
        IReadOnlyList<SKPoint>? gradFrom = null)
    {
        var g = gradFrom ?? points;
        var minY = g.Min(q => q.Y);
        var maxY = g.Max(q => q.Y);
        var cx = g.Average(q => q.X);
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

            // 2.5D 是「剖切模型」：样张的墙只砌到 1.05m（WallHeight），家具也一起切。
            // 不切的话，2 米高的衣柜 / 冰箱会从墙顶上冒出来，看着像竖在屋里的一根白柱子，
            // 也就是用户说的「家具特别大」。壁挂类（Z>0）不动，它们本来就挂在墙上。
            if (scene.WallHeight > 0.6 && f.Z <= 0.05 && f.H > scene.WallHeight - 0.05)
                f = f with { H = scene.WallHeight - 0.03 };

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
                case FurnitureKind.Desk:
                    BuildClayTable(ops, f, ctx);
                    break;
                case FurnitureKind.Stool:
                case FurnitureKind.Chair:
                    BuildClaySeat(ops, f, ctx);
                    break;
                case FurnitureKind.KitchenCounter:
                case FurnitureKind.KitchenIsland:
                    BuildClayCounter(ops, f, ctx);
                    break;
                case FurnitureKind.Fridge:
                case FurnitureKind.WashingMachine:
                case FurnitureKind.AirPurifier:
                    BuildClayAppliance(ops, f, ctx);
                    break;
                case FurnitureKind.Toilet:
                    BuildClayToilet(ops, f, ctx);
                    break;
                case FurnitureKind.Vanity:
                case FurnitureKind.BathroomVanity:
                    BuildClayVanity(ops, f, ctx);
                    break;
                case FurnitureKind.Shower:
                    BuildClayTray(ops, f, ctx);
                    break;
                case FurnitureKind.AirConditioner:
                case FurnitureKind.GasWaterHeater:
                case FurnitureKind.ElectricWaterHeater:
                case FurnitureKind.RangeHood:
                    BuildClaySlim(ops, f, ctx);
                    break;
                case FurnitureKind.AirConditionerFloor:
                    BuildClayFloorAc(ops, f, ctx);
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
        float y = 0.86f,
        double bias = 0)
    {
        var depth = DepthOf(ctx.Projector, box) + bias;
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
        var xFace = FrontXFace(p, b);
        var yFace = FrontYFace(p, b);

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

    /// <summary>
    /// 四边形圆角路径：每个角用二次贝塞尔切角。
    /// 以前用 ArcTo 圆弧过渡，等距投影下顶面是扁平行四边形，两者一冲突圆弧就往外鼓，
    /// 半径稍大（枕头、床垫）就变成一圈波浪形的花瓣，看起来就是"枕头变形"。
    /// 贝塞尔切角永远落在原来的两条边之间，半径再大、角度再斜也不会外凸。
    /// </summary>
    private static SKPath RoundedQuadPath(SKPoint[] pts, float radius)
    {
        var path = new SKPath();
        var count = pts.Length;
        if (count < 3)
        {
            return Polygon(pts);
        }

        static SKPoint Towards(SKPoint from, SKPoint to, float dist)
        {
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            var len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f)
            {
                return from;
            }

            // 单条边最多吃掉一半：相邻两个角的切点刚好接上，不会交叉出尖刺
            var t = Math.Min(dist, len * 0.5f) / len;
            return new SKPoint(from.X + dx * t, from.Y + dy * t);
        }

        var enter = new SKPoint[count];
        var exit = new SKPoint[count];
        for (var i = 0; i < count; i++)
        {
            var cur = pts[i];
            enter[i] = Towards(cur, pts[(i + count - 1) % count], radius);
            exit[i] = Towards(cur, pts[(i + 1) % count], radius);
        }

        path.MoveTo(enter[0]);
        for (var i = 0; i < count; i++)
        {
            path.QuadTo(pts[i], exit[i]);
            path.LineTo(enter[(i + 1) % count]);
        }

        path.Close();
        return path;
    }

    /// <summary>
    /// 家具的正面 / 反面坐标系：W / D 取世界包围盒，只把本体宽深轴落到长边或短边，
    /// 再整体转到正面法线；靠背、床头、门板这些不对称细节都按局部 +v 为正面来画。
    /// </summary>
    private readonly record struct FurnitureFrame(double Cx, double Cy, double Length, double Depth, int Angle)
    {
        public static FurnitureFrame Of(FurnitureSpec f)
        {
            // 朝向只由「正面 / 反面」决定，W / D 是世界包围盒，不跟着翻转交换。
            var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
            return new FurnitureFrame(
                f.X + f.W / 2,
                f.Y + f.D / 2,
                orient.Width,
                orient.Depth,
                orient.Angle);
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

    /// <summary>
    /// 一件家具整体作为一次绘制：组内按「远 → 近、下 → 上」手工叠。
    /// 以前每个体块各自进深度队列，同一件家具里薄的东西（枕头、扶手、坐垫）会被
    /// 座体 / 床垫整块盖掉，转到某个角度就少一块；合成一组后内部顺序永远稳定。
    /// </summary>
    private static void AddFurnitureGroup(
        List<DrawOp> ops,
        RenderContext ctx,
        FurnitureSpec f,
        Action<SKCanvas, RenderContext> draw)
    {
        var depth = ctx.Projector.ViewDepth(f.X + f.W / 2, f.Y + f.D / 2, f.Z + f.H / 2) + 0.02;
        ops.Add(new DrawOp(depth, (canvas, _, c) => draw(canvas, c)));
    }

    private static void BuildClayBed(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        var baseH = Math.Max(0.18, f.H * 0.46);
        var mattressTop = Math.Max(baseH + 0.14, f.H - 0.08);
        var headTop = Math.Max(mattressTop + 0.30, 0.88);
        var pillowBack = 0.14;
        var pillowFront = Math.Min(d * 0.44, pillowBack + 0.30);
        var pillowTop = mattressTop + 0.13;
        const double side = 0.12;
        const double gap = 0.08;
        var pillowW = Math.Max(0.18, (l - side * 2 - gap) / 2);

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 床头板在最远侧（局部 v=0），先画，后面不会被床垫盖住
            DrawClayBox(canvas, c, fr.Box(-0.02, -0.05, 0, l + 0.02, 0.06, headTop),
                Scale(body, 0.97f), 1.05f, 0.95f, 0.86f, 0.26);

            // 床架 → 床垫 → 枕头 → 被子，从下往上、从远到近叠
            DrawClayBox(canvas, c, fr.Box(0, 0.02, 0, l, d, baseH),
                Scale(body, 0.94f), 1.02f, 0.94f, 0.84f, 0.16);
            DrawClayBox(canvas, c, fr.Box(0.05, 0.10, baseH - 0.03, l - 0.05, d - 0.04, mattressTop),
                Scale(body, 1.12f), 1.06f, 0.97f, 0.88f, 0.22);

            // 枕头：两只并排贴着床头，圆角用切角，投影再扁也不会鼓成花瓣
            DrawClayBox(canvas, c, fr.Box(side, pillowBack, mattressTop - 0.02, side + pillowW, pillowFront, pillowTop),
                Scale(body, 1.30f), 1.06f, 0.98f, 0.90f, 0.32);
            DrawClayBox(canvas, c, fr.Box(l - side - pillowW, pillowBack, mattressTop - 0.02, l - side, pillowFront, pillowTop),
                Scale(body, 1.30f), 1.06f, 0.98f, 0.90f, 0.32);

            // 床尾的被子：压在最上面，靠近镜头，最后画
            DrawClayBox(canvas, c, fr.Box(0.05, d * 0.46, mattressTop - 0.04, l - 0.05, d - 0.05, mattressTop + 0.05),
                Scale(body, 1.04f), 1.04f, 0.95f, 0.86f, 0.20);
        });
    }

    private static void BuildClaySofa(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        // 靠背固定贴局部 v=0 那侧，整组走同一个顺时针坐标系：
        // 以前沙发自己写了一套逆时针映射，转 90° 时靠背会翻到反方向，看着像跳了一下。
        // 尺寸用真实沙发的绝对比例（座面 0.38 / 扶手 0.58 / 靠背 0.74），再被家具 H 夹住：
        // 层高只有 1.05 的样张里，沙发若按 0.8 的 H 整只撑满，看起来就是一座比墙还高的方盒子。
        var arm = Math.Min(0.17, l * 0.11);
        var back = Math.Min(0.24, d * 0.26);
        var seatH = Math.Min(0.36, Math.Max(0.26, f.H * 0.48));
        var armTop = Math.Min(f.H, Math.Max(seatH + 0.14, 0.54));
        var backTop = Math.Min(f.H, Math.Max(armTop + 0.16, 0.76));
        var padTop = Math.Min(backTop - 0.02, seatH + 0.07);

        // 两块坐垫中间只留一道浅缝：不是两坨鼓起来的枕头，是「坐的地方」有分格
        var inner = Math.Max(0.2, l - arm * 2);
        var gap = 0.03;
        var pad = (inner - gap) / 2;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 座体 → 靠背 → 两块薄坐垫 → 两只扶手（最后画）：
            // 座面靠坐垫抬高一档，前面留出座体前脸，才像沙发，而不是一只掀了盖子的托盘。
            DrawClayBox(canvas, c, fr.Box(0, 0, 0, l, d, seatH),
                body, 1.02f, 0.94f, 0.84f, 0.14);
            DrawClayBox(canvas, c, fr.Box(0, 0, seatH - 0.04, l, back, backTop),
                Scale(body, 1.04f), 1.04f, 0.95f, 0.88f, 0.18);
            DrawClayBox(canvas, c, fr.Box(arm, back, seatH - 0.01, arm + pad, d - 0.02, padTop),
                Scale(body, 1.07f), 1.04f, 0.95f, 0.88f, 0.12);
            DrawClayBox(canvas, c, fr.Box(arm + pad + gap, back, seatH - 0.01, l - arm, d - 0.02, padTop),
                Scale(body, 1.07f), 1.04f, 0.95f, 0.88f, 0.12);
            // 扶手做满整个进深（从靠背背面到前沿），和靠背接成一整块，转角不留缝
            DrawClayBox(canvas, c, fr.Box(0, 0, 0, arm, d, armTop),
                Scale(body, 1.05f), 1.05f, 0.95f, 0.86f, 0.16);
            DrawClayBox(canvas, c, fr.Box(l - arm, 0, 0, l, d, armTop),
                Scale(body, 1.05f), 1.05f, 0.95f, 0.86f, 0.16);
        });
    }

    private static void BuildClayTable(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var topZ = Math.Max(0.45, f.H);

        // 餐桌是长条桌：圆角要收得很紧，不然短边一圆就成了椭圆/跑道形
        var isDining = f.Kind == FurnitureKind.DiningTable;
        var corner = isDining
            ? Math.Min(0.06, Math.Min(f.W, f.D) * 0.08)
            : Math.Min(0.30, Math.Min(f.W, f.D) * 0.5);

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 桌腿 → 桌面：桌面永远压在桌腿上
            DrawClayBox(canvas, c, new Box3(
                    f.X + f.W * 0.32, f.Y + f.D * 0.32, 0,
                    f.X + f.W * 0.68, f.Y + f.D * 0.68, topZ - 0.05),
                Scale(body, 0.94f), 1.05f, 0.95f, 0.86f, corner * 0.8);
            DrawClayBox(canvas, c, new Box3(f.X, f.Y, topZ - 0.05, f.X + f.W, f.Y + f.D, topZ),
                Scale(body, 1.10f), 1.05f, 0.95f, 0.86f, corner);
        });
    }

    private static void BuildClaySeat(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var isChair = f.Kind == FurnitureKind.Chair;
        var topZ = Math.Max(0.42, f.H);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 底座 → 座面 → 椅背（椅背固定在局部 v=0 那侧，跟着旋转走）
            DrawClayBox(canvas, c, fr.Box(l * 0.30, d * 0.30, 0, l - l * 0.30, d - d * 0.30, topZ - 0.06),
                Scale(body, 0.94f), 1.05f, 0.95f, 0.86f, 0.26);
            DrawClayBox(canvas, c, fr.Box(0, 0, topZ - 0.06, l, d, topZ),
                Scale(body, 1.10f), 1.05f, 0.95f, 0.86f, 0.34);
            if (isChair)
            {
                DrawClayBox(canvas, c, fr.Box(0.02, 0, topZ - 0.06, l - 0.02, 0.05, topZ + 0.30),
                    Scale(body, 1.04f), 1.05f, 0.95f, 0.86f, 0.40);
            }
        });
    }

    private static void BuildClayCounter(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;
        var top = Math.Max(0.3, f.H - 0.04);

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 橱柜同样是直角柜体，台面也是平直四边，不做圆角
            DrawClayBox(canvas, c, fr.Box(0, 0, 0, l, d, top), body, 1.05f, 0.95f, 0.86f, 0.0);
            DrawClayBox(canvas, c, fr.Box(-0.015, -0.015, top, l + 0.015, d + 0.015, f.H),
                Scale(body, 1.12f), 1.05f, 0.95f, 0.86f, 0.0);
            // 正面柜门按台面长度分叶，宽了加门
            if (top > 0.3)
            {
                DrawDoorPanels(canvas, c, fr, 0.05, top - 0.03,
                    FrontPanelCount(l, 0.6, 1, 6), body);
            }
        });
    }

    private static void BuildClayAppliance(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEC, 0xEE, 0xF0);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, f.Z, l, d, f.Z + f.H), body, 1.05f, 0.95f, 0.86f, 0.14);

            if (f.Kind == FurnitureKind.Fridge)
            {
                // 冰箱：上下两扇门，门缝在正面，把手靠近右侧；宽度变了只加宽门板，不加门
                DrawDrawerPanels(canvas, c, fr, f.Z + 0.03, f.Z + f.H - 0.03, 2, body);
                var handleTop = f.Z + f.H * 0.58;
                DrawClayBox(canvas, c,
                    fr.Box(l - 0.07, d + 0.010, handleTop - 0.16, l - 0.045, d + 0.020, handleTop + 0.02),
                    C(0x9AA2AA), 1.2f, 0.94f, 0.8f, 0.006);
                DrawClayBox(canvas, c,
                    fr.Box(l - 0.07, d + 0.010, f.Z + f.H * 0.20, l - 0.045, d + 0.020, f.Z + f.H * 0.38),
                    C(0x9AA2AA), 1.2f, 0.94f, 0.8f, 0.006);
            }
            else
            {
                // 洗衣机：正面一块门板 + 圆形舱门 + 底部控制条，舱门跟着朝向走
                DrawDoorPanels(canvas, c, fr, f.Z + 0.04, f.Z + f.H - 0.05, 1, body);
                DrawFrontOval(canvas, c, fr, l / 2, d + 0.012, f.Z + f.H * 0.45,
                    Math.Min(l, f.H) * 0.28, C(0x5F6A72), 1.4, false);
                DrawFrontOval(canvas, c, fr, l / 2, d + 0.012, f.Z + f.H * 0.45,
                    Math.Min(l, f.H) * 0.20, new SKColor(0x2A3138), 0.6, true);
                DrawClayBox(canvas, c,
                    fr.Box(0.05, d + 0.010, f.Z + f.H * 0.82, l - 0.05, d + 0.018, f.Z + f.H - 0.04),
                    Scale(body, 0.9f), 1.1f, 0.94f, 0.82f, 0.004);
            }
        });
    }

    private static void BuildClayToilet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEDEFF1);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, 0, l, d, 0.38), body, 1.05f, 0.95f, 0.86f, 0.26);
            DrawClayBox(canvas, c, fr.Box(0, 0, 0.30, l, Math.Min(0.16, d * 0.3), 0.70), body, 1.05f, 0.95f, 0.86f, 0.18);
            DrawClayBox(canvas, c, fr.Box(0.04, d - Math.Min(0.16, d * 0.3), 0.38, l - 0.04, d, 0.44),
                Scale(body, 1.02f), 1.05f, 0.95f, 0.86f, 0.30);
        });
    }

    private static void BuildClayVanity(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xE6E9EC);
        var fr = FurnitureFrame.Of(f);
        var top = Math.Max(0.3, f.H - 0.05);

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, 0, fr.Length, fr.Depth, top), body, 1.05f, 0.95f, 0.86f, 0.16);
            DrawClayBox(canvas, c, fr.Box(-0.01, -0.01, top, fr.Length + 0.01, fr.Depth + 0.01, f.H),
                Scale(body, 1.06f), 1.05f, 0.95f, 0.86f, 0.22);
            if (top > 0.3)
            {
                // 正面柜门一扇，朝向跟着家具走
                DrawDoorPanels(canvas, c, fr, 0.04, top - 0.03, 1, body);
            }

            // 台盆：顶面一圈浅盆 + 靠后的龙头
            var basinU = fr.Length * 0.5;
            var basinV = fr.Depth * 0.44;
            var basinRU = Math.Min(0.055, fr.Length * 0.14);
            var basinRV = Math.Min(0.045, fr.Depth * 0.16);
            var p0 = c.Projector.Project(fr.Map(basinU, basinV).X, fr.Map(basinU, basinV).Y, f.H + 0.004);
            var (ux, uy) = fr.Map(basinU + basinRU, basinV);
            var (vx, vy) = fr.Map(basinU, basinV + basinRV);
            var pu = c.Projector.Project(ux, uy, f.H + 0.004);
            var pv = c.Projector.Project(vx, vy, f.H + 0.004);
            using (var basin = new SKPaint { IsAntialias = true, Color = C(0xE9EDF0) })
                canvas.DrawOval(new SKRect(p0.X - Dist(p0, pu), p0.Y - Dist(p0, pv),
                    p0.X + Dist(p0, pu), p0.Y + Dist(p0, pv)), basin);
            using (var rim = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = (float)(0.8 * c.Dpi),
                       Color = C(0xB7C0C6)
                   })
                canvas.DrawOval(new SKRect(p0.X - Dist(p0, pu), p0.Y - Dist(p0, pv),
                    p0.X + Dist(p0, pu), p0.Y + Dist(p0, pv)), rim);
            DrawClayBox(canvas, c, fr.Box(fr.Length / 2 - 0.012, 0.05, f.H, fr.Length / 2 + 0.012, 0.16, f.H + 0.18),
                C(0x9AA2AA), 1.2f, 0.94f, 0.8f, 0.006);
        });
    }

    private static void BuildClayTray(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = Scale(f.Color ?? C(0xDDE2E2), 1.0f);
        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, new Box3(f.X, f.Y, f.Z, f.X + f.W, f.Y + f.D, f.Z + Math.Max(0.05, f.H)),
                Scale(body, 1.04f), 1.05f, 0.95f, 0.86f, 0.30);
        });
    }

    private static void BuildClaySlim(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEDEFF1);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, f.Z, l, d, f.Z + f.H),
                body, 1.05f, 0.95f, 0.86f, 0.38);
            // 挂机正面出风带：贴 +v 面，旋转后风口跟着朝房间
            var z0 = f.Z + Math.Max(0.02, f.H * 0.22);
            var z1 = z0 + Math.Max(0.04, f.H * 0.42);
            if (d > 0.02 && z1 < f.Z + f.H - 0.01)
            {
                DrawClayBox(canvas, c,
                    fr.Box(0.03, d - 0.010, z0, l - 0.03, d + 0.002, z1),
                    new SKColor(0xD3D8DD), 1.05f, 0.95f, 0.86f, 0.006);
            }
        });
    }

    /// <summary>
    /// 立式空调：细高圆角柜，正面一条出风带 + 顶上一圈浅色盖板，
    /// 和贴墙的挂机（扁薄板）一眼就能分开。
    /// </summary>
    private static void BuildClayFloorAc(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = new SKColor(0xEDEFF1);
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;
        var z0 = f.Z;
        var z1 = f.Z + f.H;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, z0, l, d, z1), body, 1.05f, 0.95f, 0.86f, 0.34);
            // 正面出风带：上三分之一处一条压深的横槽，远看像空调格栅
            var bandLo = z0 + Math.Max(0.12, f.H * 0.52);
            var bandHi = Math.Min(z1 - 0.05, bandLo + Math.Max(0.06, f.H * 0.10));
            if (bandHi > bandLo)
            {
                DrawClayBox(canvas, c, fr.Box(0.02, d - 0.012, bandLo, l - 0.02, d + 0.002, bandHi),
                    new SKColor(0xD5D9DE), 1.05f, 0.95f, 0.86f, 0.20);
            }

            // 顶部盖板略浅一档，柱体不再是根光溜溜的白棍
            DrawClayBox(canvas, c, fr.Box(0.012, 0.012, z1 - Math.Min(0.05, f.H * 0.04), l - 0.012, d - 0.012, z1),
                new SKColor(0xF7F8FA), 1.05f, 0.95f, 0.86f, 0.26);
        });
    }

    private static void BuildClayCabinet(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var body = f.Color ?? C(0xC9CDD3);
        // 衣柜 / 书架这类到顶柜只有一面有门缝，跟着旋转坐标系走才不会转完还朝着原来的墙
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            // 柜子一律直角：衣柜 / 书架 / 床头柜 / 斗柜 / 电视柜都不做圆角，轮廓干脆
            DrawClayBox(canvas, c, fr.Box(0, 0, f.Z, l, d, f.Z + f.H), body, 1.05f, 0.95f, 0.86f, 0.0);

            // 正面细节：门 / 抽屉 / 开放格都按当前长度分格，宽度变了加格，不拉长单格
            if (f.H > 0.22)
            {
                switch (f.Kind)
                {
                    case FurnitureKind.Wardrobe:
                        DrawDoorPanels(canvas, c, fr, f.Z, f.Z + f.H,
                            FrontPanelCount(l, 0.55, 1, 6), body);
                        break;
                    case FurnitureKind.TvCabinet:
                        DrawDoorPanels(canvas, c, fr, f.Z, f.Z + f.H,
                            FrontPanelCount(l, 0.7, 1, 4), body);
                        break;
                    case FurnitureKind.Dresser:
                        DrawDrawerPanels(canvas, c, fr, f.Z, f.Z + f.H, 3, body);
                        break;
                    case FurnitureKind.Nightstand:
                        DrawDrawerPanels(canvas, c, fr, f.Z, f.Z + f.H, 1, body);
                        break;
                    case FurnitureKind.Bookshelf:
                    case FurnitureKind.Shelf:
                        DrawOpenShelves(canvas, c, fr, f.Z, f.Z + f.H, body);
                        break;
                }
            }

            // 顶盖略浅一点，体块更有层次；固定排在柜体之后，旋转时不会被柜身盖掉
            if (f.H > 0.4)
            {
                DrawClayBox(canvas, c, fr.Box(0.015, 0.015, f.Z + f.H - 0.035, l - 0.015, d - 0.015, f.Z + f.H),
                    Scale(body, 1.08f), 1.05f, 0.95f, 0.86f, 0.0);
            }
        });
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

    /// <summary>门叶数量：按柜子宽度分，每 0.55 m 一扇，宽了加门、窄了减门，不把单扇门拉长。</summary>
    private static int FrontPanelCount(double length, double perPanel, int min, int max)
    {
        if (length <= 0.001)
        {
            return min;
        }
        return Math.Clamp((int)Math.Round(length / perPanel), min, max);
    }

    /// <summary>
    /// 柜门：深色衬底 + 一块块独立门板，门缝是真实间隙，不是把一张门拉伸到整面。
    /// 全部在局部坐标系里画，正面永远对着 +v，家具转到哪边门就朝哪边。
    /// </summary>
    private static void DrawDoorPanels(SKCanvas canvas, RenderContext ctx, FurnitureFrame fr,
        double z0, double z1, int leaves, SKColor body)
    {
        var l = fr.Length;
        var d = fr.Depth;
        if (z1 - z0 < 0.12 || l < 0.12) return;

        var uMargin = Math.Min(0.018, l * 0.04);
        var zMargin = Math.Min(0.022, (z1 - z0) * 0.035);
        const double gap = 0.006;
        var usable = Math.Max(0.04, l - uMargin * 2);
        leaves = Math.Clamp(leaves, 1, 8);
        var leafW = (usable - gap * (leaves - 1)) / leaves;
        if (leafW < 0.045)
        {
            leaves = 1;
            leafW = usable;
        }

        // 衬底压深：门缝里透出来的是暗色，不会和门板糊成一片
        DrawClayBox(canvas, ctx,
            fr.Box(uMargin * 0.35, d, z0 + zMargin, l - uMargin * 0.35, d + 0.0015, z1 - zMargin),
            Scale(body, 0.58f), 1.0f, 0.88f, 0.76f, 0.0);

        for (var i = 0; i < leaves; i++)
        {
            var u0 = uMargin + i * (leafW + gap);
            DrawClayBox(canvas, ctx,
                fr.Box(u0, d + 0.0015, z0 + zMargin, u0 + leafW, d + 0.010, z1 - zMargin),
                Scale(body, 1.05f), 1.04f, 0.96f, 0.86f, Math.Min(0.006, leafW * 0.06));
        }

        // 把手：每道门缝一处，短竖条；单门就靠右侧
        var handleZ = z0 + (z1 - z0) * 0.55;
        var handleHalf = Math.Min(0.055, (z1 - z0) * 0.12);
        void Handle(double u)
        {
            DrawClayBox(canvas, ctx,
                fr.Box(u - 0.006, d + 0.010, handleZ - handleHalf, u + 0.006, d + 0.019, handleZ + handleHalf),
                C(0xB9A06A), 1.2f, 0.94f, 0.78f, 0.004);
        }
        if (leaves == 1)
        {
            Handle(l - uMargin - 0.035);
        }
        else
        {
            for (var i = 1; i < leaves; i++)
                Handle(uMargin + i * leafW + (i - 0.5) * gap);
        }
    }

    /// <summary>抽屉 / 对开门家电的横向分缝，把手是每格中间一根横条。</summary>
    private static void DrawDrawerPanels(SKCanvas canvas, RenderContext ctx, FurnitureFrame fr,
        double z0, double z1, int count, SKColor body)
    {
        var l = fr.Length;
        var d = fr.Depth;
        if (z1 - z0 < 0.1 || l < 0.1) return;

        var uMargin = Math.Min(0.018, l * 0.04);
        var zMargin = Math.Min(0.018, (z1 - z0) * 0.035);
        const double gap = 0.006;
        var usableH = Math.Max(0.04, (z1 - z0) - zMargin * 2);
        count = Math.Clamp(count, 1, 6);
        var panelH = (usableH - gap * (count - 1)) / count;
        if (panelH < 0.035)
        {
            count = 1;
            panelH = usableH;
        }

        DrawClayBox(canvas, ctx,
            fr.Box(uMargin * 0.35, d, z0 + zMargin, l - uMargin * 0.35, d + 0.0015, z1 - zMargin),
            Scale(body, 0.58f), 1.0f, 0.88f, 0.76f, 0.0);

        for (var i = 0; i < count; i++)
        {
            var z = z0 + zMargin + i * (panelH + gap);
            DrawClayBox(canvas, ctx,
                fr.Box(uMargin, d + 0.0015, z, l - uMargin, d + 0.010, z + panelH),
                Scale(body, 1.05f), 1.04f, 0.96f, 0.86f, 0.006);
            var handleW = Math.Min(0.20, l * 0.34);
            var hz = z + panelH * 0.72;
            DrawClayBox(canvas, ctx,
                fr.Box(l / 2 - handleW / 2, d + 0.010, hz - 0.006, l / 2 + handleW / 2, d + 0.019, hz + 0.006),
                C(0xB9A06A), 1.2f, 0.94f, 0.78f, 0.004);
        }
    }

    /// <summary>开放书架：深色内衬 + 一层层隔板，格数按宽度分。</summary>
    private static void DrawOpenShelves(SKCanvas canvas, RenderContext ctx, FurnitureFrame fr,
        double z0, double z1, SKColor body)
    {
        var l = fr.Length;
        var d = fr.Depth;
        if (z1 - z0 < 0.15 || l < 0.1) return;

        var uMargin = Math.Min(0.016, l * 0.04);
        var zMargin = Math.Min(0.02, (z1 - z0) * 0.03);
        DrawClayBox(canvas, ctx,
            fr.Box(uMargin, d, z0 + zMargin, l - uMargin, d + 0.0015, z1 - zMargin),
            Scale(body, 0.5f), 1.0f, 0.86f, 0.74f, 0.0);

        var shelves = Math.Clamp((int)Math.Round((z1 - z0) / 0.34), 2, 6);
        for (var i = 1; i < shelves; i++)
        {
            var z = z0 + zMargin + (z1 - z0 - zMargin * 2) * i / shelves;
            DrawClayBox(canvas, ctx,
                fr.Box(uMargin, d + 0.0015, z - 0.010, l - uMargin, d + 0.030, z + 0.010),
                Scale(body, 1.05f), 1.03f, 0.95f, 0.84f, 0.004);
        }
    }

    /// <summary>正面圆形（洗衣机舱门 / 台盆）：投影后画成椭圆，跟着家具朝向走。</summary>
    private static void DrawFrontOval(SKCanvas canvas, RenderContext ctx, FurnitureFrame fr,
        double u, double v, double z, double radius, SKColor color, double strokeWidth, bool filled)
    {
        var (x, y) = fr.Map(u, v);
        var p0 = ctx.Projector.Project(x, y, z);
        var (ux, uy) = fr.Map(u + radius, v);
        var pu = ctx.Projector.Project(ux, uy, z);
        // 正面圆在竖直方向按 Z 取半径；之前误用 v 方向，投影后半径恒为 0，圆就画不出来
        var pv = ctx.Projector.Project(x, y, z + radius);
        var rx = Dist(p0, pu);
        var ry = Dist(p0, pv);
        if (rx < 0.5f || ry < 0.5f) return;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = color,
            Style = filled ? SKPaintStyle.Fill : SKPaintStyle.Stroke,
            StrokeWidth = (float)(strokeWidth * ctx.Dpi)
        };
        canvas.DrawOval(new SKRect(p0.X - rx, p0.Y - ry, p0.X + rx, p0.Y + ry), paint);
    }

    /// <summary>屏幕类白模：细面板 + 一块深色屏面，不画电视柜细节。</summary>
    private static void BuildScreenPanel(List<DrawOp> ops, FurnitureSpec f, RenderContext ctx)
    {
        var fr = FurnitureFrame.Of(f);
        var body = f.Color ?? C(0x1A1D22);
        var l = fr.Length;
        var d = fr.Depth;

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, f.Z, l, d, f.Z + f.H), body, 1.05f, 0.95f, 0.86f, 0.06);
            if (d > 0.012 && l > 0.08)
            {
                // 屏面在正面（+v）：电视 / 显示器换向后屏幕跟着转，不会还朝着原来的墙
                var insetU = Math.Min(0.035, l * 0.05);
                var insetZ = Math.Min(0.035, f.H * 0.06);
                DrawClayBox(canvas, c,
                    fr.Box(insetU, d, f.Z + insetZ, l - insetU, d + 0.006, f.Z + f.H - insetZ),
                    C(0x0E1A24), 1.2f, 1.04f, 0.95f, 0.008);
            }
        });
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
        var fr = FurnitureFrame.Of(f);
        var l = fr.Length;
        var d = Math.Max(0.02, fr.Depth);

        AddFurnitureGroup(ops, ctx, f, (canvas, c) =>
        {
            DrawClayBox(canvas, c, fr.Box(0, 0, f.Z, l, d, f.Z + f.H),
                C(0x6B4E36), 1.10f, 0.90f, 0.74f, 0.06);
            DrawClayBox(canvas, c, fr.Box(0.035, d, f.Z + 0.035, l - 0.035, d + 0.006, f.Z + f.H - 0.035),
                f.Color ?? C(0x9FC4D6), 1.22f, 1.04f, 0.95f, 0.008);
            var (ax, ay) = fr.Map(0.08, d + 0.007);
            var (bx, by) = fr.Map(l - 0.10, d + 0.007);
            using var gloss = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(1.4 * c.Dpi),
                Color = new SKColor(255, 255, 255, 65)
            };
            canvas.DrawLine(c.Projector.Project(ax, ay, f.Z + 0.10),
                c.Projector.Project(bx, by, f.Z + f.H - 0.10), gloss);
        });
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
            var radius = (float)(0.55 * Math.Clamp(f.Glow, 0.3, 3.0) * c.Projector.Scale);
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
            var radius = (float)(0.32 * Math.Clamp(f.Glow, 0.3, 3.0) * c.Projector.Scale);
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

            var radius = (float)(0.32 * Math.Clamp(f.Glow, 0.3, 3.0) * c.Projector.Scale);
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


