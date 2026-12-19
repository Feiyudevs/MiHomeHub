// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 家具 / 设备的俯视图标：用于编辑器左栏的图形化类型网格。
/// 造型刻意贴近 3D 白模家具（圆角体块、中性灰、少量暖色），
/// 让「选什么样」与「放出来什么样」对得上。
/// </summary>
public static class PlanIconRenderer
{
    /// <summary>
    /// 所有图标在 64 画布里的统一占位：最长边一律收进这个方框。
    /// 造型本身有宽有窄、留白有多有少，统一后再进左栏，网格里每个图标看起来一样大。
    /// </summary>
    private const float IconBox = 50f;

    /// <param name="light">浅色主题下用浅底深线，深色主题下用浅色体块。</param>
    public static SKBitmap CreateFurniture(string kind, int size, bool light) =>
        Draw(size, light, c => DrawFurniture(c, kind, size, light));

    public static SKBitmap CreateDevice(string icon, int size, bool light) =>
        Draw(size, light, c => DrawDevice(c, icon, size, light));

    private static SKBitmap Draw(int size, bool light, Action<SKCanvas> body)
    {
        var bmp = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);

        // 先量出这张图真正着墨的范围，再把它居中缩放到统一占位里：
        // 床头柜这种原本只占中间一小块的，会被放大到和床、沙发同一个视觉尺寸。
        var box = Measure(body);
        var scale = box.IsEmpty ? 1f : IconBox / Math.Max(box.Width, box.Height);

        canvas.Scale(size / 64f);
        canvas.Translate(32f - box.MidX * scale, 32f - box.MidY * scale);
        canvas.Scale(scale);
        body(canvas);
        return bmp;
    }

    /// <summary>在 64 画布上试画一遍，量出非透明像素的包围盒；全空时返回空矩形。</summary>
    private static SKRect Measure(Action<SKCanvas> body)
    {
        using var probe = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(probe))
        {
            canvas.Clear(SKColors.Transparent);
            body(canvas);
        }

        var minX = 64;
        var minY = 64;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < 64; y++)
        for (var x = 0; x < 64; x++)
        {
            if (probe.GetPixel(x, y).Alpha <= 8) continue;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }

        return maxX < 0 ? SKRect.Empty : new SKRect(minX, minY, maxX + 1, maxY + 1);
    }

    // ---------- 调色 ----------

    private static SKColor Body(bool light) =>
        light ? new SKColor(0xE9, 0xEE, 0xF5) : new SKColor(0xE8, 0xEE, 0xFB, 0x26);

    private static SKColor BodyAlt(bool light) =>
        light ? new SKColor(0xDA, 0xE1, 0xEB) : new SKColor(0xE8, 0xEE, 0xFB, 0x14);

    private static SKColor Line(bool light) =>
        light ? new SKColor(0x7E, 0x8B, 0x9C) : new SKColor(0xC9, 0xD3, 0xE4);

    private static SKColor Warm(bool light) =>
        light ? new SKColor(0xE8, 0xA8, 0x5C) : new SKColor(0xFF, 0xC4, 0x6B);

    private static SKColor Soft(bool light) =>
        light ? new SKColor(0x9F, 0xB0, 0xC4, 0x55) : new SKColor(0xFF, 0xFF, 0xFF, 0x22);

    private static SKPaint Fill(SKColor color) => new() { Color = color, IsAntialias = true };

    private static SKPaint Stroke(SKColor color, float width = 1.6f) => new()
    {
        Color = color,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = width,
        IsAntialias = true
    };

    private static void Round(SKCanvas c, float x, float y, float w, float h, float r, SKColor fill, SKColor? stroke = null, float sw = 1.6f)
    {
        using var p = Fill(fill);
        using var s = stroke is null ? null : Stroke(stroke.Value, sw);
        c.DrawRoundRect(x, y, w, h, r, r, p);
        if (s is not null) c.DrawRoundRect(x, y, w, h, r, r, s);
    }

    // ---------- 家具 ----------

    private static void DrawFurniture(SKCanvas c, string kind, int size, bool light)
    {
        var body = Body(light);
        var alt = BodyAlt(light);
        var line = Line(light);
        var warm = Warm(light);

        switch (kind)
        {
            case "Bed":
                Round(c, 8, 10, 48, 46, 7, body, line);
                Round(c, 12, 14, 20, 11, 4, alt, line, 1.2f);
                Round(c, 32, 14, 20, 11, 4, alt, line, 1.2f);
                Round(c, 12, 30, 40, 22, 5, BodyAlt(light).WithAlpha(0xCC));
                break;

            case "Nightstand":
            case "Dresser":
                Round(c, 20, 20, 24, 24, 4, body, line);
                using (var l = Stroke(line, 1.3f)) c.DrawLine(32, 20, 32, 44, l);
                break;

            case "Wardrobe":
                Round(c, 16, 10, 32, 44, 4, body, line);
                using (var s = Stroke(line, 1.3f)) c.DrawLine(32, 10, 32, 54, s);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(27, 26, 27, 38, s);
                    c.DrawLine(37, 26, 37, 38, s);
                }
                break;

            case "Sideboard":
                // 餐边柜：整件柜体，中间一道开放龛，上下都是柜门
                Round(c, 8, 10, 48, 44, 5, body, line);
                using (var niche = Fill(alt)) c.DrawRect(12, 26, 40, 11, niche);
                using (var sideS = Stroke(line, 1.2f))
                {
                    c.DrawLine(12, 26, 52, 26, sideS);
                    c.DrawLine(12, 37, 52, 37, sideS);
                    c.DrawLine(32, 10, 32, 26, sideS);
                    c.DrawLine(32, 37, 32, 54, sideS);
                }
                break;

            case "ShoeCabinet":
                // 鞋柜：柜体 + 底下悬空一段放常穿鞋
                Round(c, 14, 10, 36, 36, 4, body, line);
                Round(c, 14, 46, 36, 8, 3, alt, line, 1.2f);
                using (var shoeS = Stroke(line, 1.2f)) c.DrawLine(32, 10, 32, 46, shoeS);
                break;

            case "Sofa":
                Round(c, 8, 18, 48, 26, 6, body, line);
                Round(c, 8, 12, 48, 10, 5, alt, line, 1.2f);   // 靠背
                Round(c, 6, 18, 7, 26, 3, alt, line, 1.2f);    // 扶手
                Round(c, 51, 18, 7, 26, 3, alt, line, 1.2f);
                break;

            case "CoffeeTable":
            case "DiningTable":
            case "Desk":
                Round(c, 12, 20, 40, 24, 7, alt, line);
                Round(c, 16, 24, 32, 16, 5, body);
                if (kind == "CoffeeTable")
                {
                    // 茶几：台面下压一层岩板嵌边，看得出是双层岩板几
                    using (var s = Stroke(line, 1.1f)) c.DrawLine(19, 32, 45, 32, s);
                }
                if (kind == "DiningTable")
                {
                    foreach (var (x, y) in new[] { (7f, 44f), (30f, 44f), (53f, 44f) })
                        using (var p = Fill(body)) using (var s = Stroke(line, 1.2f))
                        {
                            c.DrawCircle(x, y, 4.2f, p);
                            c.DrawCircle(x, y, 4.2f, s);
                        }
                }
                break;

            case "RoundDiningTable":
                // 圆餐桌：圆台面 + 四把餐椅沿桌沿围坐，和长条餐桌一眼分开
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.3f))
                {
                    c.DrawCircle(32, 32, 15, p);
                    c.DrawCircle(32, 32, 15, s);
                }
                using (var p = Fill(body)) using (var s = Stroke(line, 1.2f))
                    for (var i = 0; i < 4; i++)
                    {
                        var a = Math.PI / 4 + i * Math.PI / 2;
                        var cx = 32f + (float)Math.Cos(a) * 21f;
                        var cy = 32f + (float)Math.Sin(a) * 21f;
                        c.DrawCircle(cx, cy, 4.4f, p);
                        c.DrawCircle(cx, cy, 4.4f, s);
                    }
                break;

            case "Stool":
                // 餐凳 / 吧凳：圆坐面 + 一圈脚踏
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.5f))
                {
                    c.DrawCircle(32, 32, 13, p);
                    c.DrawCircle(32, 32, 13, s);
                    c.DrawCircle(32, 32, 7, s);
                }
                break;

            case "Chair":
                // 电竞椅：高靠背带两侧护翼 + 坐垫 + 五星轮脚
                Round(c, 17, 8, 30, 26, 7, alt, line, 1.4f);     // 靠背
                Round(c, 13, 14, 6, 16, 3, body, line, 1.2f);    // 左护翼
                Round(c, 45, 14, 6, 16, 3, body, line, 1.2f);    // 右护翼
                Round(c, 17, 34, 30, 12, 5, body, line, 1.4f);   // 坐垫
                using (var s = Stroke(line, 1.4f))
                {
                    c.DrawLine(32, 46, 32, 53, s);
                    c.DrawLine(20, 55, 44, 55, s);
                }
                break;

            case "BeanBag":
                // 懒人沙发：一团软豆袋 + 靠背那道弧
                using (var p = Fill(body)) using (var s = Stroke(line, 1.5f))
                {
                    c.DrawOval(new SKRect(10, 12, 54, 54), p);
                    c.DrawOval(new SKRect(10, 12, 54, 54), s);
                }
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.2f))
                {
                    c.DrawOval(new SKRect(20, 16, 44, 34), p);
                    c.DrawOval(new SKRect(20, 16, 44, 34), s);
                }
                break;

            case "PcCase":
                // 电脑主机：双面玻璃海景房机箱，里面一圈风扇灯
                Round(c, 14, 10, 36, 44, 5, new SKColor(0x3A, 0x41, 0x4D), line, 1.4f);
                Round(c, 18, 14, 28, 36, 3, new SKColor(0x55, 0x63, 0x77));
                using (var p = Fill(warm)) using (var s = Stroke(line, 1.1f))
                    for (var i = 0; i < 3; i++)
                    {
                        c.DrawCircle(32f, 21f + i * 11f, 4.2f, p);
                        c.DrawCircle(32f, 21f + i * 11f, 4.2f, s);
                    }
                break;

            case "TvCabinet":
                Round(c, 8, 24, 48, 16, 5, body, line);
                break;

            case "Tv":
            case "Monitor":
                Round(c, 12, 18, 40, 24, 4, new SKColor(0x35, 0x3C, 0x47), line, 1.3f);
                Round(c, 16, 22, 32, 16, 2, new SKColor(0x55, 0x63, 0x74));
                Round(c, 28, 42, 8, 6, 2, body, line, 1.2f);
                break;

            case "Rug":
                using (var p = Fill(Soft(light)))
                using (var s = Stroke(line, 1.3f))
                {
                    c.DrawRoundRect(10, 16, 44, 32, 8, 8, p);
                    c.DrawRoundRect(15, 21, 34, 22, 5, 5, s);
                }
                break;

            case "KitchenCounter":
                Round(c, 8, 22, 48, 20, 4, body, line);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.2f))
                {
                    c.DrawCircle(24, 32, 6, p);
                    c.DrawCircle(24, 32, 6, s);
                }
                using (var s = Stroke(line, 1.6f)) c.DrawLine(46, 28, 46, 38, s);
                break;

            case "WallCabinet":
                // 吊柜：上格收纳 + 下沿一条柜门线
                Round(c, 8, 18, 48, 28, 4, body, line);
                using (var p = Fill(alt)) c.DrawRect(13, 23, 38, 10, p);
                using (var s = Stroke(line, 1.4f)) c.DrawLine(8, 37, 56, 37, s);
                break;

            case "MirrorCabinet":
                // 镜柜：柜体 + 斜向两道高光
                Round(c, 8, 16, 48, 32, 4, body, line);
                using (var shine = Stroke(warm, 1.4f))
                {
                    c.DrawLine(20, 44, 34, 20, shine);
                    c.DrawLine(32, 44, 46, 20, shine);
                }
                break;

            case "CeilingAc":
                // 风管机：长条机箱 + 三道出风格栅
                Round(c, 4, 22, 56, 20, 4, body, line);
                using (var g = Stroke(line, 1.3f))
                {
                    c.DrawLine(10, 28, 54, 28, g);
                    c.DrawLine(10, 32, 54, 32, g);
                    c.DrawLine(10, 36, 54, 36, g);
                }
                break;

            case "LightStrip":
                // 灯带：细长条 + 中间亮线
                Round(c, 4, 27, 56, 10, 5, body, line);
                using (var glow = Stroke(warm, 2f)) c.DrawLine(9, 32, 55, 32, glow);
                break;

            case "WasherDryerStack":
                // 洗烘套装：上下两台，各一个圆舱门
                Round(c, 16, 4, 32, 56, 6, body, line);
                using (var s = Stroke(line, 1.3f))
                {
                    c.DrawLine(16, 32, 48, 32, s);
                    c.DrawCircle(32, 18, 8, s);
                    c.DrawCircle(32, 46, 8, s);
                }
                break;

            case "Dishwasher":
                // 嵌入式洗碗机：正面一块面板 + 顶控制条
                Round(c, 10, 14, 44, 36, 5, body, line);
                using (var s = Stroke(line, 1.3f)) c.DrawLine(10, 23, 54, 23, s);
                using (var s2 = Stroke(line, 1.2f)) c.DrawRoundRect(16, 28, 32, 16, 3, 3, s2);
                using (var led = Fill(warm)) c.DrawCircle(46, 19, 1.8f, led);
                break;

            case "CountertopDishwasher":
                // 桌面洗碗机：小方机 + 上盖缝
                Round(c, 12, 16, 40, 32, 8, body, line);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(12, 24, 52, 24, s);
                    c.DrawCircle(32, 37, 6, s);
                }
                break;

            case "SquatToilet":
                // 蹲便器：外沿 + 内坑
                Round(c, 12, 8, 40, 48, 8, body, line);
                using (var s = Stroke(line, 1.3f)) c.DrawOval(new SKRect(22, 20, 42, 44), s);
                break;

            case "ShowerHead":
                // 花洒：圆盘 + 手柄
                using (var s = Stroke(line, 1.5f)) c.DrawCircle(38, 22, 12, s);
                using (var s2 = Stroke(line, 2.2f)) c.DrawLine(30, 30, 22, 44, s2);
                using (var p = Fill(warm)) c.DrawCircle(38, 22, 3, p);
                break;

            case "Fridge":
                // 十字门冰箱：十字门缝，无把手
                Round(c, 20, 10, 24, 44, 5, body, line);
                using (var s = Stroke(line, 1.4f))
                {
                    c.DrawLine(20, 28, 44, 28, s);
                    c.DrawLine(32, 13, 32, 51, s);
                }
                break;

            case "Toilet":
                using (var p = Fill(body)) using (var s = Stroke(line, 1.5f))
                {
                    c.DrawOval(new SKRect(18, 24, 46, 54), p);
                    c.DrawOval(new SKRect(18, 24, 46, 54), s);
                }
                Round(c, 22, 12, 20, 12, 4, alt, line, 1.2f);
                break;

            case "Vanity":
                Round(c, 10, 24, 44, 22, 5, body, line);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.2f))
                {
                    c.DrawOval(new SKRect(24, 28, 40, 42), p);
                    c.DrawOval(new SKRect(24, 28, 40, 42), s);
                }
                break;

            case "Mirror":
                Round(c, 16, 12, 32, 40, 6, new SKColor(0x9F, 0xC4, 0xD6, 0xCC), line, 1.3f);
                using (var s = Stroke(SKColors.White.WithAlpha(0xAA), 2))
                    c.DrawLine(22, 42, 36, 18, s);
                break;

            case "Shower":
                Round(c, 12, 14, 40, 38, 6, body, line);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(12, 14, 52, 52, s);
                    c.DrawLine(52, 14, 12, 52, s);
                }
                using (var p = Fill(alt)) c.DrawCircle(32, 33, 5, p);
                break;

            case "WashingMachine":
                Round(c, 18, 18, 28, 28, 6, body, line);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.3f))
                {
                    c.DrawCircle(32, 32, 8, p);
                    c.DrawCircle(32, 32, 8, s);
                }
                break;

            case "Bookshelf":
                Round(c, 22, 8, 20, 48, 4, body, line);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(22, 24, 42, 24, s);
                    c.DrawLine(22, 40, 42, 40, s);
                    c.DrawLine(30, 8, 30, 24, s);
                    c.DrawLine(34, 24, 34, 40, s);
                }
                break;

            case "FloorLamp":
            case "TableLamp":
            case "PendantLamp":
                using (var p = Fill(warm.WithAlpha(0xCC))) c.DrawCircle(32, 26, 12, p);
                using (var s = Stroke(warm, 1.6f))
                {
                    c.DrawCircle(32, 26, 12, s);
                    c.DrawCircle(32, 26, 6, s);
                }
                using (var s = Stroke(line, 2)) c.DrawLine(32, 38, 32, 52, s);
                break;

            case "CeilingLamp":
                // 吸顶灯：贴顶薄盘，简约圆盘 + 内圈暖光边
                using (var p = Fill(warm.WithAlpha(0xCC))) c.DrawCircle(32, 32, 15, p);
                using (var s = Stroke(warm, 1.6f))
                {
                    c.DrawCircle(32, 32, 15, s);
                    c.DrawCircle(32, 32, 7, s);
                }
                break;

            case "AirConditioner":
                Round(c, 10, 26, 44, 12, 5, body, line);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(18, 32, 46, 32, s);
                break;

            case "AirConditionerFloor":
                // 立式空调：细高柜体，正面一条出风格栅，顶上留盖板
                Round(c, 22, 8, 20, 48, 6, body, line);
                Round(c, 24, 10, 16, 5, 2.5f, alt, line, 1.1f);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(26, 30, 38, 30, s);
                    c.DrawLine(26, 35, 38, 35, s);
                    c.DrawLine(26, 40, 38, 40, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(32, 48, 2.2f, p);
                break;

            case "Shelf":
                Round(c, 8, 30, 48, 6, 3, body, line, 1.2f);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(16, 24, 16, 36, s);
                    c.DrawLine(32, 24, 32, 36, s);
                    c.DrawLine(48, 24, 48, 36, s);
                }
                break;

            case "Pegboard":
                // 洞洞板：薄板 + 细边框 + 满板小孔，外圈暖色勾出可选的边框灯带
                Round(c, 10, 8, 44, 48, 4, body, line);
                Round(c, 14, 12, 36, 40, 3, BodyAlt(light), line, 1.1f);
                using (var hole = Fill(line.WithAlpha(0x99)))
                {
                    for (var gy = 0; gy < 5; gy++)
                    for (var gx = 0; gx < 4; gx++)
                        c.DrawCircle(20 + gx * 8.5f, 19 + gy * 7.5f, 1.5f, hole);
                }
                using (var glow = Stroke(warm, 1.6f))
                    c.DrawRoundRect(10, 8, 44, 48, 4, 4, glow);
                break;

            case "WallArt":
                Round(c, 14, 12, 36, 40, 4, body, line);
                using (var p = Fill(warm.WithAlpha(0x55)))
                    c.DrawRoundRect(19, 17, 26, 30, 3, 3, p);
                break;

            case "Curtain":
                using (var s = Stroke(body, 5))
                {
                    c.DrawLine(28, 10, 28, 54, s);
                    using (var s2 = Stroke(alt, 5)) c.DrawLine(38, 10, 38, 54, s2);
                }
                break;

            case "Fan":
                using (var p = Fill(body))
                {
                    for (var i = 0; i < 3; i++)
                    {
                        c.Save();
                        c.RotateDegrees(i * 120, 32, 32);
                        c.DrawOval(32, 24, 5, 11, p);
                        c.Restore();
                    }
                }
                using (var s = Stroke(line, 1.4f)) c.DrawCircle(32, 32, 15, s);
                using (var p = Fill(warm)) c.DrawCircle(32, 32, 4, p);
                break;

            case "Switch":
                Round(c, 12, 20, 40, 24, 8, body, line);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(32, 20, 32, 44, s);
                using (var p = Fill(warm))
                {
                    c.DrawRoundRect(17, 26, 10, 12, 4, 4, p);
                    c.DrawRoundRect(37, 26, 10, 12, 4, 4, p);
                }
                break;

            case "Speaker":
                Round(c, 20, 18, 24, 28, 9, body, line);
                using (var s = Stroke(line, 1.4f)) c.DrawCircle(32, 33, 7, s);
                using (var p = Fill(warm)) c.DrawCircle(32, 24, 2.2f, p);
                break;

            case "Sensor":
                using (var s = Stroke(line, 1.5f))
                {
                    c.DrawCircle(32, 32, 6, s);
                    c.DrawCircle(32, 32, 13, s);
                    c.DrawCircle(32, 32, 20, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(32, 32, 3, p);
                break;

            case "Appliance":
                Round(c, 12, 16, 40, 34, 7, body, line);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(12, 28, 52, 28, s);
                using (var p = Fill(warm)) c.DrawCircle(20, 22, 2.6f, p);
                break;

            case "KitchenIsland":
                // 岛台：外挑台面 + 坐人那侧镂空，台面底下留出腿位
                Round(c, 8, 14, 48, 18, 4, body, line);
                using (var s = Stroke(alt, 3.2f)) c.DrawLine(12, 36, 52, 36, s);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.3f))
                {
                    c.DrawCircle(20, 47, 5, p);
                    c.DrawCircle(20, 47, 5, s);
                    c.DrawCircle(44, 47, 5, p);
                    c.DrawCircle(44, 47, 5, s);
                }
                break;

            case "BathroomVanity":
                Round(c, 10, 16, 44, 32, 4, body, line);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.2f))
                {
                    c.DrawOval(new SKRect(22, 22, 42, 36), p);
                    c.DrawOval(new SKRect(22, 22, 42, 36), s);
                }
                using (var s = Stroke(line, 1.3f)) c.DrawLine(32, 36, 32, 44, s);
                break;

            case "GasWaterHeater":
                Round(c, 20, 8, 24, 36, 5, body, line);
                Round(c, 23, 12, 18, 14, 3, alt);
                using (var s = Stroke(line, 1.4f))
                {
                    c.DrawLine(27, 44, 27, 54, s);
                    c.DrawLine(37, 44, 37, 54, s);
                }
                break;

            case "ElectricWaterHeater":
                // 横桶：圆头长胶囊，和竖着的燃气热水器一眼分开
                Round(c, 6, 22, 52, 20, 10, body, line);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(16, 24, 16, 40, s);
                    c.DrawLine(48, 24, 48, 40, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(44, 32, 2.4f, p);
                break;

            case "RangeHood":
                Round(c, 12, 28, 40, 14, 3, body, line);
                Round(c, 24, 8, 16, 20, 2, alt, line, 1.2f);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(16, 36, 48, 36, s);
                break;

            case "AirPurifier":
                Round(c, 20, 10, 24, 44, 8, body, line);
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.2f))
                {
                    c.DrawOval(new SKRect(24, 14, 40, 24), p);
                    c.DrawOval(new SKRect(24, 14, 40, 24), s);
                }
                using (var s = Stroke(line, 1.1f))
                {
                    c.DrawLine(25, 32, 39, 32, s);
                    c.DrawLine(25, 38, 39, 38, s);
                    c.DrawLine(25, 44, 39, 44, s);
                }
                break;

            case "Box":
                Round(c, 14, 14, 36, 36, 4, body, line);
                break;

            case "Cylinder":
                using (var p = Fill(Soft(light))) c.DrawCircle(32, 32, 18, p);
                using (var s = Stroke(line, 1.6f))
                {
                    c.DrawCircle(32, 32, 18, s);
                    c.DrawOval(new SKRect(14, 20, 50, 30), s);
                }
                break;

            case "Sphere":
                using (var p = Fill(body)) using (var s = Stroke(line, 1.6f))
                {
                    c.DrawCircle(32, 32, 18, p);
                    c.DrawCircle(32, 32, 18, s);
                }
                using (var s = Stroke(line, 1.2f)) c.DrawOval(new SKRect(18, 22, 46, 42), s);
                break;

            case "Disc":
                using (var s = Stroke(line, 1.6f))
                {
                    c.DrawCircle(32, 32, 19, s);
                    c.DrawCircle(32, 32, 12, s);
                }
                break;

            case "RobotVacuum":
                // 扫地机基站：方底座 + 靠墙的充电条 + 停在中间的扫地机
                Round(c, 10, 12, 44, 40, 5, body, line);
                Round(c, 14, 15, 36, 9, 3, BodyAlt(light), line, 1.1f);
                using (var s = Stroke(line, 1.5f))
                {
                    c.DrawCircle(32, 37, 11, s);
                    c.DrawCircle(32, 37, 3.6f, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(32, 37, 2.2f, p);
                break;

            case "ComputerDesk":
                // 电脑桌：一条薄桌面 + 两侧升降立柱，中间一道横梁，没有抽屉
                Round(c, 10, 19, 44, 7, 2.5f, body, line);
                Round(c, 15, 26, 6, 22, 2, body, line);
                Round(c, 43, 26, 6, 22, 2, body, line);
                using (var s = Stroke(line, 1.4f)) c.DrawLine(21, 34, 43, 34, s);
                break;

            default:
                Round(c, 16, 16, 32, 32, 6, body, line);
                break;
        }
    }

    // ---------- 设备 ----------

    private static void DrawDevice(SKCanvas c, string icon, int size, bool light)
    {
        var line = Line(light);
        var warm = Warm(light);
        var body = Body(light);
        var alt = BodyAlt(light);

        switch (icon)
        {
            case "Light":
                using (var p = Fill(warm)) using (var s = Stroke(warm, 1.8f))
                {
                    c.DrawCircle(32, 32, 11, p);
                    c.DrawCircle(32, 32, 11, s);
                }
                using (var s = Stroke(warm, 2))
                {
                    foreach (var (dx, dy) in new[] { (0f, -1f), (0f, 1f), (-1f, 0f), (1f, 0f) })
                        c.DrawLine(32 + dx * 17, 32 + dy * 17, 32 + dx * 24, 32 + dy * 24, s);
                }
                break;

            case "Vacuum":
            {
                Round(c, 13, 13, 38, 38, 19, body, line);
                using (var ring = Stroke(line, 1.4f))
                using (var brush = Stroke(warm, 2.4f))
                {
                    c.DrawCircle(32, 32, 14, ring);
                    c.DrawCircle(32, 32, 6, brush);
                }
                using (var p = Fill(alt))
                    c.DrawCircle(32, 20, 3.2f, p);
                break;
            }

            case "Ac":
                Round(c, 10, 24, 44, 16, 6, body, line);
                using (var s = Stroke(line, 1.2f))
                {
                    c.DrawLine(18, 28, 46, 28, s);
                    c.DrawLine(18, 34, 40, 34, s);
                }
                using (var s = Stroke(warm, 1.8f))
                {
                    c.DrawLine(18, 46, 24, 52, s);
                    c.DrawLine(32, 46, 38, 52, s);
                }
                break;

            case "Curtain":
                using (var s = Stroke(body, 5))
                {
                    c.DrawLine(18, 14, 18, 50, s);
                    c.DrawLine(32, 14, 32, 50, s);
                    c.DrawLine(46, 14, 46, 50, s);
                }
                using (var s = Stroke(line, 1.6f)) c.DrawLine(12, 14, 52, 14, s);
                break;

            case "Camera":
                Round(c, 16, 20, 32, 24, 8, body, line);
                using (var p = Fill(new SKColor(0x2C, 0x35, 0x42))) using (var s = Stroke(line, 1.4f))
                {
                    c.DrawCircle(32, 32, 8, p);
                    c.DrawCircle(32, 32, 8, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(32, 24, 2.4f, p);
                break;

            case "BathHeater":
                Round(c, 14, 14, 36, 36, 8, body, line);
                using (var s = Stroke(warm, 2))
                {
                    c.DrawLine(24, 48, 24, 54, s);
                    c.DrawLine(32, 48, 32, 56, s);
                    c.DrawLine(40, 48, 40, 54, s);
                }
                using (var p = Fill(warm.WithAlpha(0x88))) c.DrawCircle(32, 32, 5, p);
                break;

            case "Fan":
                using (var p = Fill(body))
                {
                    for (var i = 0; i < 3; i++)
                    {
                        c.Save();
                        c.RotateDegrees(i * 120, 32, 32);
                        c.DrawOval(32, 24, 5, 11, p);
                        c.Restore();
                    }
                }
                using (var s = Stroke(line, 1.4f)) c.DrawCircle(32, 32, 15, s);
                using (var p = Fill(warm)) c.DrawCircle(32, 32, 4, p);
                break;

            case "Switch":
                Round(c, 12, 20, 40, 24, 8, body, line);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(32, 20, 32, 44, s);
                using (var p = Fill(warm))
                {
                    c.DrawRoundRect(17, 26, 10, 12, 4, 4, p);
                    c.DrawRoundRect(37, 26, 10, 12, 4, 4, p);
                }
                break;

            case "Speaker":
                Round(c, 20, 18, 24, 28, 9, body, line);
                using (var s = Stroke(line, 1.4f)) c.DrawCircle(32, 33, 7, s);
                using (var p = Fill(warm)) c.DrawCircle(32, 24, 2.2f, p);
                break;

            case "Sensor":
                using (var s = Stroke(line, 1.5f))
                {
                    c.DrawCircle(32, 32, 6, s);
                    c.DrawCircle(32, 32, 13, s);
                    c.DrawCircle(32, 32, 20, s);
                }
                using (var p = Fill(warm)) c.DrawCircle(32, 32, 3, p);
                break;

            case "Appliance":
                Round(c, 12, 16, 40, 34, 7, body, line);
                using (var s = Stroke(line, 1.2f)) c.DrawLine(12, 28, 52, 28, s);
                using (var p = Fill(warm)) c.DrawCircle(20, 22, 2.6f, p);
                break;

            case "Projector":
                // 机身 + 镜头 + 出光
                Round(c, 10, 24, 34, 18, 6, body, line);
                using (var lens = Stroke(line, 2f)) c.DrawCircle(44, 33, 5.5f, lens);
                using (var pLens = Fill(warm)) c.DrawCircle(44, 33, 2.6f, pLens);
                using (var rays = Stroke(warm, 1.6f))
                {
                    c.DrawLine(52, 27, 57, 22, rays);
                    c.DrawLine(52, 33, 58, 33, rays);
                    c.DrawLine(52, 39, 57, 44, rays);
                }
                break;

            case "Screen":
                // 挂幕：幕面 + 上沿卷轴
                using (var frame = Stroke(line, 1.4f)) c.DrawRect(12, 16, 40, 30, frame);
                using (var face = Fill(alt)) c.DrawRect(16, 20, 32, 22, face);
                Round(c, 10, 12, 44, 5, 2.5f, body, line);
                using (var stem = Stroke(line, 1.2f)) c.DrawLine(32, 46, 32, 54, stem);
                break;

            case "Computer":
                // 屏幕 + 主机
                Round(c, 12, 14, 40, 26, 5, body, line);
                using (var scr = Fill(alt)) c.DrawRect(17, 19, 30, 16, scr);
                Round(c, 14, 44, 36, 6, 3, body, line);
                using (var neck = Stroke(line, 1.3f)) c.DrawLine(32, 40, 32, 44, neck);
                break;

            case "Tv":
                Round(c, 8, 16, 48, 30, 5, body, line);
                using (var scr = Fill(alt)) c.DrawRect(13, 21, 38, 20, scr);
                using (var stand = Stroke(line, 1.4f))
                {
                    c.DrawLine(26, 52, 38, 52, stand);
                    c.DrawLine(32, 46, 32, 52, stand);
                }
                break;

            case "AirPurifier":
                // 立式机身 + 顶部出风格栅
                Round(c, 17, 12, 30, 42, 9, body, line);
                using (var grid = Stroke(line, 1.2f))
                {
                    c.DrawLine(23, 22, 41, 22, grid);
                    c.DrawLine(23, 28, 41, 28, grid);
                    c.DrawLine(23, 34, 41, 34, grid);
                }
                using (var led = Fill(warm)) c.DrawCircle(32, 43, 3.4f, led);
                break;

            case "Socket":
                // 面板 + 两个插孔 + 地线孔
                Round(c, 14, 14, 36, 36, 9, body, line);
                using (var holes = Stroke(line, 1.6f))
                {
                    c.DrawLine(27, 25, 27, 31, holes);
                    c.DrawLine(37, 25, 37, 31, holes);
                    c.DrawLine(32, 38, 32, 43, holes);
                }
                break;

            case "WaterHeater":
                // 挂墙横桶 + 中间一枚水滴 + 底部进出水管
                Round(c, 12, 20, 40, 20, 10, body, line);
                using (var pipes = Stroke(line, 1.4f))
                {
                    c.DrawLine(21, 40, 21, 51, pipes);
                    c.DrawLine(43, 40, 43, 51, pipes);
                }
                using (var drop = Fill(warm))
                {
                    using var path = new SKPath();
                    path.MoveTo(32, 25);
                    path.CubicTo(27, 31, 26, 33, 26, 34.5f);
                    path.ArcTo(new SKRect(26, 28.5f, 38, 40.5f), 180, -180, false);
                    path.CubicTo(38, 33, 37, 31, 32, 25);
                    path.Close();
                    c.DrawPath(path, drop);
                }
                break;

            case "Airer":
                // 吊顶晾衣架：顶杆 + 两根吊索 + 晾衣杆 + 三枚挂钩
                using (var rod = Stroke(line, 1.8f))
                {
                    c.DrawLine(12, 12, 52, 12, rod);
                    c.DrawLine(18, 12, 18, 24, rod);
                    c.DrawLine(46, 12, 46, 24, rod);
                }
                Round(c, 12, 22, 40, 8, 4, body, line);
                using (var hooks = Stroke(warm, 1.6f))
                {
                    c.DrawLine(21, 30, 21, 43, hooks);
                    c.DrawLine(32, 30, 32, 46, hooks);
                    c.DrawLine(43, 30, 43, 43, hooks);
                }
                break;

            case "Washer":
                // 滚筒洗衣机：机身 + 顶部控制条 + 圆形舱门
                Round(c, 14, 8, 36, 48, 7, body, line);
                using (var panel = Stroke(line, 1.2f)) c.DrawLine(14, 19, 50, 19, panel);
                using (var door = Stroke(line, 1.6f)) c.DrawCircle(32, 36, 11, door);
                using (var glass = Stroke(alt, 3f)) c.DrawCircle(32, 36, 6, glass);
                using (var led = Fill(warm)) c.DrawCircle(20, 14, 2.4f, led);
                break;

            case "Lock":
                // 门锁：锁体 + 弧形锁梁 + 锁孔
                Round(c, 16, 28, 32, 24, 7, body, line);
                using (var shackle = Stroke(line, 2f))
                {
                    using var path = new SKPath();
                    path.MoveTo(23, 28);
                    path.LineTo(23, 22);
                    path.ArcTo(new SKRect(23, 12, 41, 30), 180, -180, false);
                    path.LineTo(41, 28);
                    c.DrawPath(path, shackle);
                }
                using (var key = Fill(warm))
                {
                    c.DrawCircle(32, 37, 3.4f, key);
                    c.DrawRoundRect(30.6f, 38, 2.8f, 7, 1.2f, 1.2f, key);
                }
                break;

            default:
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.6f))
                {
                    c.DrawCircle(32, 32, 14, p);
                    c.DrawCircle(32, 32, 14, s);
                }
                break;
        }
    }
}