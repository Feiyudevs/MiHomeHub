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
        light ? new SKColor(0xE9, 0xEE, 0xF5) : new SKColor(0xD3, 0xDA, 0xE3);

    private static SKColor BodyAlt(bool light) =>
        light ? new SKColor(0xDA, 0xE1, 0xEB) : new SKColor(0xBD, 0xC6, 0xD2);

    private static SKColor Line(bool light) =>
        light ? new SKColor(0x7E, 0x8B, 0x9C) : new SKColor(0x9A, 0xA6, 0xB6);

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
            case "Chair":
                using (var p = Fill(alt)) using (var s = Stroke(line, 1.5f))
                {
                    c.DrawCircle(32, 34, 12, p);
                    c.DrawCircle(32, 34, 12, s);
                }
                if (kind == "Chair")
                    Round(c, 20, 16, 24, 7, 3.5f, body, line, 1.3f);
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

            case "Fridge":
                Round(c, 20, 10, 24, 44, 5, body, line);
                using (var s = Stroke(line, 1.4f)) c.DrawLine(20, 28, 44, 28, s);
                using (var s = Stroke(line, 1.4f)) c.DrawLine(38, 16, 38, 24, s);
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
                // 岛台：一块外挑台面 + 两把吧凳，和靠墙橱柜区分开
                Round(c, 8, 16, 48, 24, 4, body, line);
                Round(c, 12, 22, 40, 12, 3, alt);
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