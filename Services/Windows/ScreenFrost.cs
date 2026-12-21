// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 弹层「抓屏磨砂」：把浮层自己要盖住的那块桌面 / 页面抓下来，自己算一遍平滑模糊再铺回浮层当底。
/// <para>
/// 为什么抓屏而不是用系统模糊：窗口级 accenta/亚克力在 Win10 关透明效果、远程桌面、部分显卡上会整个失效，
/// 而且自带颗粒噪点，盖在小面积下拉上就是一层脏点。自己抓一次 + 盒式模糊，透光度、平滑度都能精确控制，
/// 也不依赖任何外部组件。
/// </para>
/// <para>
/// 时序是这套的关键：**先抓、后开**。浮层窗口一旦显示出来，抓到的那块就已经被自己盖住（重复打开时
/// 窗口缓冲里还留着上一帧的浮层），糊出来的就是「浮层叠浮层」。所以调用方在开口之前调
/// <see cref="Grab"/> 抓一块预留区域，等浮层布局完成、还没露面的那一帧再用 <see cref="Slice"/>
/// 从抓好的像素里切出浮层那一块。
/// </para>
/// </summary>
internal static class ScreenFrost
{
    /// <summary>
    /// 当前平台有没有抓屏能力。抓屏走的是 GDI，只有 Windows 有；
    /// macOS 上 <see cref="Grab"/> 一律返回 null，浮层要退回 <see cref="SolidFallback"/> 的固定底色。
    /// </summary>
    internal static bool Available => OperatingSystem.IsWindows();

    /// <summary>
    /// 抓不到屏时的固定底色：深墨玻璃的不透明等效值。
    /// <para>
    /// 浮层原来的底色是一层 65% 半透明压深，故意留出背后抓屏磨砂的画面。没有抓屏时这层半透明
    /// 只会直接透出壁纸 / 窗口，既没有模糊也压不住文字，看起来就是「一块透明板」；
    /// 这里给一支实心底，观感和 Windows 上磨砂压深后的成品对齐。
    /// </para>
    /// </summary>
    internal static readonly Color SolidFallback = Color.FromRgb(0x17, 0x1D, 0x2C);

    private const uint SrcCopy = 0x00CC0020;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);

    /// <summary>一块已经抓好的屏幕像素（物理像素、自上而下、BGRA）。</summary>
    internal sealed class Shot
    {
        internal int X;
        internal int Y;
        internal int Width;
        internal int Height;
        internal byte[] Bgra = Array.Empty<byte>();
    }

    /// <summary>抓屏幕上一块矩形（物理像素）；越界部分自动裁到虚拟桌面内，太小或抓不到返回 null。</summary>
    internal static Shot? Grab(PixelRect area)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var left = Math.Max(GetSystemMetrics(SmXVirtualScreen), area.X);
        var top = Math.Max(GetSystemMetrics(SmYVirtualScreen), area.Y);
        var right = Math.Min(GetSystemMetrics(SmXVirtualScreen) + GetSystemMetrics(SmCxVirtualScreen), area.X + area.Width);
        var bottom = Math.Min(GetSystemMetrics(SmYVirtualScreen) + GetSystemMetrics(SmCyVirtualScreen), area.Y + area.Height);

        var w = right - left;
        var h = bottom - top;
        if (w < 8 || h < 8) return null;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        var memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }
        var bmp = CreateCompatibleBitmap(screenDc, w, h);
        if (bmp == IntPtr.Zero)
        {
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }

        try
        {
            SelectObject(memDc, bmp);
            // 虚拟桌面原点可能不是 (0,0)（多屏左/上偏移）：BitBlt 的源坐标要减去原点
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, left - GetSystemMetrics(SmXVirtualScreen), top - GetSystemMetrics(SmYVirtualScreen), SrcCopy))
                return null;

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = w,
                    Height = -h,
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                },
            };

            var pixels = new byte[w * h * 4];
            if (GetDIBits(memDc, bmp, 0, (uint)h, pixels, ref info, 0) == 0) return null;

            return new Shot { X = left, Y = top, Width = w, Height = h, Bgra = pixels };
        }
        catch
        {
            return null;
        }
        finally
        {
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// <summary>
    /// 从一个已经抓好的 <paramref name="shot"/> 里切出 <paramref name="target"/> 所在那一块，
    /// 模糊 + 向 <paramref name="tint"/> 压暗，返回可以当 Background 用的画刷。
    /// 浮层有一部分落到抓取区之外（贴屏幕边、翻到上方）时只切交叠的那部分再拉伸铺满 ——
    /// 糊过之后没人看得出偏移；交叠不到三成、或根本切不出像素才返回 null，调用方保留原来的实心底。
    /// </summary>
    internal static IImageBrush? Slice(Shot? shot, Visual target, double dim = 0.45, Color tint = default,
        PixelPoint? screenOrigin = null)
    {
        if (shot is null) return null;
        if (!target.IsAttachedToVisualTree()) return null;

        var top = TopLevel.GetTopLevel(target);
        var scale = top?.RenderScaling ?? 1.0;
        // 调用方可以显式给出未受 RenderTransform 影响的屏幕坐标：例如抽屉还在滑入位移中，
        // 这时 target.PointToScreen 会把 430px 位移算进去，切出来的位置整体偏出窗口。
        var origin = screenOrigin ?? target.PointToScreen(new Point(0, 0));
        var w = (int)Math.Round(target.Bounds.Width * scale);
        var h = (int)Math.Round(target.Bounds.Height * scale);
        if (w < 4 || h < 4) return null;

        var sx = origin.X - shot.X;
        var sy = origin.Y - shot.Y;

        // 与抓取区求交：浮层贴屏幕边、或贴着弹出区边缘时，取能拿到的那一块
        var x0 = Math.Max(0, sx);
        var y0 = Math.Max(0, sy);
        var x1 = Math.Min(shot.Width, sx + w);
        var y1 = Math.Min(shot.Height, sy + h);
        var cw = x1 - x0;
        var ch = y1 - y0;
        if (cw < 8 || ch < 8) return null;
        if (cw * ch < w * h * 0.3) return null;

        var crop = new byte[cw * ch * 4];
        for (var y = 0; y < ch; y++)
        {
            var src = ((y0 + y) * shot.Width + x0) * 4;
            Buffer.BlockCopy(shot.Bgra, src, crop, y * cw * 4, cw * 4);
        }

        if (tint == default) tint = Color.FromRgb(0x10, 0x14, 0x22);
        var bitmap = Blur(crop, cw, ch, Math.Clamp(dim, 0, 0.8), tint, scale);
        return new ImageBrush(bitmap)
        {
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center,
        };
    }

    // 所有浮层统一成同一档模糊，对齐桌面组件的原生磨砂与系统亚克力：
    // D2D GaussianBlur 的标准差是 32 DIP（见 DesktopGlassFrame.GlassBlurDip），
    // 这里缩 4 倍后做 3 遍盒式模糊，盒半径按 32 DIP 折算成缩放后的像素 —— 3 遍盒模糊的
    // 等效 σ ≈ r（降采样像素），故 r ≈ 32×scale/4 = 8×scale，DPI 越高半径越大，观感不变。
    private const int DownsampleFactor = 4;
    private const int BoxPasses = 3;
    private const float TargetSigmaDip = 32f;

    /// <summary>缩小 → 多遍盒式模糊（近似高斯）→ 向 <paramref name="tint"/> 压暗 → 位图。</summary>
    private static WriteableBitmap Blur(byte[] pixels, int w, int h, double dim, Color tint, double scale)
    {
        var factor = DownsampleFactor;
        var passes = BoxPasses;
        // 3 遍盒式模糊的等效 σ ≈ r：由 (2r+1)² ≈ 4σ² 反解 r = (√(4σ²+1)−1)/2
        var sigmaSmall = TargetSigmaDip * Math.Max(1.0, scale) / factor;
        var radius = Math.Max(1, (int)Math.Round((Math.Sqrt(4 * sigmaSmall * sigmaSmall + 1) - 1) / 2));

        var sw = Math.Max(2, w / factor);
        var sh = Math.Max(2, h / factor);
        var small = new byte[sw * sh * 4];

        for (var y = 0; y < sh; y++)
        {
            var y0 = y * factor;
            var y1 = Math.Min(h, y0 + factor);
            for (var x = 0; x < sw; x++)
            {
                var x0 = x * factor;
                var x1 = Math.Min(w, x0 + factor);
                long b = 0, g = 0, r = 0, n = 0;
                for (var yy = y0; yy < y1; yy++)
                {
                    var row = yy * w * 4;
                    for (var xx = x0; xx < x1; xx++)
                    {
                        var i = row + xx * 4;
                        b += pixels[i];
                        g += pixels[i + 1];
                        r += pixels[i + 2];
                        n++;
                    }
                }
                if (n == 0) n = 1;
                var o = (y * sw + x) * 4;
                small[o] = (byte)(b / n);
                small[o + 1] = (byte)(g / n);
                small[o + 2] = (byte)(r / n);
                small[o + 3] = 255;
            }
        }

        var tmp = new byte[small.Length];
        for (var i = 0; i < passes; i++)
        {
            BlurH(small, tmp, sw, sh, radius);
            BlurV(tmp, small, sw, sh, radius);
        }

        var t = Math.Clamp(dim, 0, 0.8);
        var keep = 1.0 - t;
        for (var o = 0; o < small.Length; o += 4)
        {
            small[o] = (byte)(small[o] * keep + tint.B * t);
            small[o + 1] = (byte)(small[o + 1] * keep + tint.G * t);
            small[o + 2] = (byte)(small[o + 2] * keep + tint.R * t);
        }

        var target = new WriteableBitmap(new PixelSize(sw, sh), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = target.Lock())
        {
            for (var y = 0; y < sh; y++)
                Marshal.Copy(small, y * sw * 4, fb.Address + y * fb.RowBytes, sw * 4);
        }
        return target;
    }

    private static void BlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        var window = r * 2 + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            var sb = 0;
            var sg = 0;
            var sr = 0;
            for (var k = -r; k <= r; k++)
            {
                var i = row + Math.Clamp(k, 0, w - 1) * 4;
                sb += src[i];
                sg += src[i + 1];
                sr += src[i + 2];
            }

            for (var x = 0; x < w; x++)
            {
                var o = row + x * 4;
                dst[o] = (byte)(sb / window);
                dst[o + 1] = (byte)(sg / window);
                dst[o + 2] = (byte)(sr / window);
                dst[o + 3] = 255;

                var outX = Math.Clamp(x - r, 0, w - 1) * 4;
                var inX = Math.Clamp(x + r + 1, 0, w - 1) * 4;
                sb += src[row + inX] - src[row + outX];
                sg += src[row + inX + 1] - src[row + outX + 1];
                sr += src[row + inX + 2] - src[row + outX + 2];
            }
        }
    }

    private static void BlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        var window = r * 2 + 1;
        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            var sb = 0;
            var sg = 0;
            var sr = 0;
            for (var k = -r; k <= r; k++)
            {
                var i = Math.Clamp(k, 0, h - 1) * w * 4 + col;
                sb += src[i];
                sg += src[i + 1];
                sr += src[i + 2];
            }

            for (var y = 0; y < h; y++)
            {
                var o = y * w * 4 + col;
                dst[o] = (byte)(sb / window);
                dst[o + 1] = (byte)(sg / window);
                dst[o + 2] = (byte)(sr / window);
                dst[o + 3] = 255;

                var outY = Math.Clamp(y - r, 0, h - 1) * w * 4;
                var inY = Math.Clamp(y + r + 1, 0, h - 1) * w * 4;
                sb += src[inY + col] - src[outY + col];
                sg += src[inY + col + 1] - src[outY + col + 1];
                sr += src[inY + col + 2] - src[outY + col + 2];
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }
}
