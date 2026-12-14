using System;
using System.IO;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 3D 网页画布顶部让出 84px 给原生顶栏，这块原本是一条深灰底。
/// 这里照抄网页当前真正生效的背景（白天是内联的 #31538b + 暗角；夜里是
/// styles.css 的三层径向光晕 + 更重的暗角），把它续到窗口最上沿——
/// 看起来就是网页天色从顶栏后面透出来，而不是被一条硬边切断。
/// 只画静止的背景，不碰 3D 场景；页面尺寸 / 昼夜 / 换方案时重画一次，
/// 接缝按网页首行像素对齐。
/// </summary>
internal static class FloorPlanWebBackdrop
{
    /// <summary>WebView 顶部让位高度（和 FloorPlanOverviewView 里的 Margin 保持一致）。</summary>
    public const double TopInset = 84;

    /// <summary>多铺 1.5px，压住 DevicePixel 取整在接缝处可能露出的一条细线。</summary>
    public const double Overlap = 1.5;

    /// <summary>顶栏区域总高（含接缝重叠）。</summary>
    public const double BandHeight = TopInset + Overlap;

    // CSS radial-gradient(ellipse at 50% 52%, ...) 的默认尺寸是 farthest-corner，
    // 椭圆长短轴按盒子比例缩放，刚好兜住最远角：sqrt(0.5² + 0.52²)。
    private const float VignetteRadiusRatio = 0.7214f;

    public static Bitmap Render(double width, double pageHeight, bool night, double renderScaling)
    {
        var scale = Math.Clamp(renderScaling <= 0 ? 1 : renderScaling, 1, 2);
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(BandHeight * scale));

        using var bitmap = new SKBitmap(new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        // 只画半透明叠加层：底色交给 TopBleedBase 单独铺，昼夜切换时底色可以按网页的
        // 0.45s 节奏过渡，径向光晕和暗角则跟网页一样瞬间切换。
        canvas.Clear(SKColors.Transparent);

        canvas.Save();
        canvas.Scale((float)scale);
        // 网页首行对应控件 y=84，所有渐变仍按网页自己的坐标系算
        canvas.Translate(0, (float)TopInset);
        var rect = new SKRect(0, (float)-TopInset, (float)width, (float)Overlap);

        if (night)
        {
            // CSS 层叠顺序和绘制顺序相反：先画底层，后画的压在上面。
            // 夜景 body 是一条从纯黑到深钴蓝的竖向渐变；让位区在页面顶边之上，
            // 渐变被 clamp 在最顶端的 #010204，所以底色由 TopBleedBase 铺纯色。
            // 两团冷光都在页面中下部，顶栏这条根本够不到，仍按 CSS 原样补上，
            // 以后让位区加高也不会突然缺一层。
            DrawRadial(canvas, rect, width * 0.50, pageHeight * 1.04, width * 1.20, pageHeight * 0.74, new SKColor(86, 128, 198), 0.60f, 0.74f, fadeOut: true);
            DrawRadial(canvas, rect, width * 0.50, pageHeight * 0.63, width * 0.78, pageHeight * 0.46, new SKColor(96, 138, 206), 0.34f, 0.70f, fadeOut: true);

            // .vignette 夜景：顶部一条 34% 高的黑幕 + 以页面顶边为中心的椭圆黑角。
            // 页面顶行实测接近纯黑，旧版按 50% 中心的暗角算，和网页差了一整条。
            DrawRadial(canvas, rect, width * 0.50, 0, width * 1.30, pageHeight * 0.70, new SKColor(0, 0, 0), 0.50f, 0.70f, fadeOut: true);
            DrawTopFade(canvas, rect, pageHeight, new SKColor(0, 0, 0), 0.55f, 0.34f);
        }
        else
        {
            DrawVignette(canvas, rect, width, pageHeight, new SKColor(8, 20, 42), 0.30f, 0.44f);
        }

        canvas.Restore();

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(data.ToArray());
        return new Bitmap(stream);
    }

    private static void DrawVignette(
        SKCanvas canvas,
        SKRect rect,
        double width,
        double height,
        SKColor color,
        float maxAlpha,
        float stopStart)
    {
        DrawRadial(
            canvas,
            rect,
            width * 0.5,
            height * 0.52,
            width * VignetteRadiusRatio,
            height * VignetteRadiusRatio,
            color,
            maxAlpha,
            stopStart,
            fadeOut: false);
    }

    /// <summary>
    /// CSS 的 linear-gradient(to bottom, rgba(color,maxAlpha) 0%, transparent stop)。
    /// 让位区在页面顶边之上，y&lt;0 会被 Clamp 到第一档颜色（和浏览器一致）。
    /// </summary>
    private static void DrawTopFade(
        SKCanvas canvas,
        SKRect rect,
        double height,
        SKColor color,
        float maxAlpha,
        float stop)
    {
        var colors = new[]
        {
            color.WithAlpha((byte)Math.Round(maxAlpha * 255)),
            color.WithAlpha(0),
            color.WithAlpha(0),
        };
        var positions = new[] { 0f, stop, 1f };
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(0, (float)height),
            colors,
            positions,
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        canvas.DrawRect(rect, paint);
    }

    /// <summary>
    /// 画一层 CSS 的 radial-gradient(椭圆)：单位圆径向渐变 + 缩放矩阵。
    /// fadeOut=true 对应 "rgba(color) → transparent"（中心亮、边缘透明）；
    /// false 对应 "transparent → rgba(color)"（中心透明、边缘暗，即暗角）。
    /// </summary>
    private static void DrawRadial(
        SKCanvas canvas,
        SKRect rect,
        double centerX,
        double centerY,
        double radiusX,
        double radiusY,
        SKColor color,
        float maxAlpha,
        float stopStart,
        bool fadeOut)
    {
        var solid = color.WithAlpha((byte)Math.Round(maxAlpha * 255));
        var clear = color.WithAlpha(0);
        var colors = fadeOut
            ? new[] { solid, clear, clear }
            : new[] { clear, clear, solid };
        var positions = new[] { 0f, stopStart, 1f };
        var matrix = SKMatrix.CreateScaleTranslation(
            (float)radiusX,
            (float)radiusY,
            (float)centerX,
            (float)centerY);

        using var shader = SKShader.CreateRadialGradient(
            new SKPoint(0, 0), 1f, colors, positions, SKShaderTileMode.Clamp, matrix);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        canvas.DrawRect(rect, paint);
    }
}
