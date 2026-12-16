using System;
using System.IO;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 3D 网页画布顶部让出一条给原生顶栏，这块原本是一条深灰底。
/// 这里照抄网页当前真正生效的背景（白天是内联的 #3D639F + 暗角；夜里是
/// styles.css 的竖向渐变 + 顶部暗幕），把它续到窗口最上沿——
/// 看起来就是网页天色从顶栏后面透出来，而不是被一条硬边切断。
/// 只画静止的背景，不碰 3D 场景；页面尺寸 / 昼夜 / 换方案时重画一次，
/// 接缝按网页首行像素对齐。
/// </summary>
public static class FloorPlanWebBackdrop
{
    /// <summary>WebView 顶部让位高度：原生顶栏一行胶囊 + 上下各 12px 呼吸。</summary>
    public const double TopInset = 64;

    /// <summary>多铺 1.5px，压住 DevicePixel 取整在接缝处可能露出的一条细线。</summary>
    public const double Overlap = 1.5;

    /// <summary>顶栏区域总高（含接缝重叠）。</summary>
    public const double BandHeight = TopInset + Overlap;

    /// <summary>
    /// 让位区最下沿那一行的实际颜色（底色叠完暗角之后）。
    /// 网页子窗口内缩了 1px 让出窗体描边，这 1px 露的是 WebView 自己的垫色；
    /// 垫色必须取这个值，否则白天会在接缝上方多出一条纯底色的亮线——
    /// 看着就是「两层分割线」，而网页里的分隔线只有底下那一条。
    /// 白天 = #3D639F 叠 rgba(8,20,42,.3) 椭圆暗角，按整条宽度取均值；
    /// 夜里 = #0D1728 叠顶部暗幕 0.26 + 椭圆暗角。
    /// </summary>
    public static readonly Avalonia.Media.Color SeamDay = Avalonia.Media.Color.FromRgb(0x34, 0x56, 0x89);

    public static readonly Avalonia.Media.Color SeamNight = Avalonia.Media.Color.FromRgb(0x09, 0x11, 0x1F);

    /// <summary>
    /// 底边让位带的底色：网页最下沿渐隐到它，Avalonia 侧那条圆角让位带也是它，
    /// 两边同色，卡片圆角的接缝才看不出来。
    ///
    /// 这个值必须按网页**真正渲染出来**的最下面一行取，不能照抄 CSS 里那条渐变的末档：
    /// 3D 画布不透明，CSS 的 body 渐变和暗角根本露不出来，真正决定底色的只有场景里的地台。
    /// 夜景实测 #141D34 上下、白天实测 #35578D 上下（两张实机截图逐行取样，剔除界面元素）。
    /// 之前两个数都是按 CSS 推算的（#3B4A75 / #597197），比画面亮三四十级，
    /// 底边就成了显眼的一条浅色横带，带子上沿那道坡看着就是一条分割线。
    /// 宁可取得比画面略深一点（边缘微微压暗看着像内阴影），也别取浅——浅了就是亮条。
    /// 昼夜配色或场景地台颜色变了，这两个数要跟着重新取样。
    /// </summary>
    public const string BandNightHex = "#151D35";

    public const string BandDayHex = "#34568D";

    public static readonly Avalonia.Media.Color BandNight = Avalonia.Media.Color.Parse(BandNightHex);

    public static readonly Avalonia.Media.Color BandDay = Avalonia.Media.Color.Parse(BandDayHex);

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
        // 网页首行对应控件 y=TopInset，所有渐变仍按网页自己的坐标系算。
        // 底部多画 2px 让出图：矩形自身的抗锯齿边被位图裁掉，最后一行才是
        // 铺满的半透明暗角；否则末行只剩底色的纯 #3D639F，接缝处会多出一条亮线。
        canvas.Translate(0, (float)TopInset);
        var rect = new SKRect(0, (float)-TopInset, (float)width, (float)Overlap + 2);

        if (night)
        {
            // CSS 层叠顺序和绘制顺序相反：先画底层，后画的压在上面。
            // 夜景 body 是一条从深海军蓝到钴蓝的竖向渐变，让位区在页面顶边之上，
            // 渐变被 clamp 在最顶端的 #0D1728，所以底色由 TopBleedBase 铺纯色。
            // .vignette 夜景：顶部一条 30% 高的暗幕 + 以页面顶边为中心的椭圆暗角。
            DrawRadial(canvas, rect, width * 0.50, 0, width * 1.30, pageHeight * 0.66, new SKColor(3, 7, 16), 0.20f, 0.72f, fadeOut: true);
            DrawTopFade(canvas, rect, pageHeight, new SKColor(3, 7, 16), 0.26f, 0.30f);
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
