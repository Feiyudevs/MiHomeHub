// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiHomeHub.Services;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 户型文档：FloorPlanScene 的可持久化形态，支持保存为 JSON、
/// 从内置样张生成以及描图底图信息记录。编辑器直接读写本模型。
/// </summary>
public sealed class FloorPlanDocument
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string Name { get; set; } = "我的户型";
    public string Subtitle { get; set; } = "";

    /// <summary>户型边界（米）。仅决定 2.5D 视野与底座范围。</summary>
    public double MinX { get; set; }
    public double MinY { get; set; }
    public double Width { get; set; } = 8;
    public double Depth { get; set; } = 8;
    public double WallHeight { get; set; } = 2.7;
    public bool FastGlass { get; set; } = true;

    /// <summary>描图底图：相对路径或绝对路径，绘制在户型之下。</summary>
    public string? BaseImage { get; set; }
    public double BaseImageOpacity { get; set; } = 0.45;
    public double BaseImageScale { get; set; } = 1;
    public double BaseImageOffsetX { get; set; }
    public double BaseImageOffsetY { get; set; }

    public List<RoomDto> Rooms { get; set; } = new();
    public List<WallDto> Walls { get; set; } = new();
    public List<FurnitureDto> Furniture { get; set; } = new();
    public List<DeviceDto> Devices { get; set; } = new();

    public sealed class PointDto
    {
        public double X { get; set; }
        public double Y { get; set; }

        public PointDto() { }
        public PointDto(double x, double y) { X = x; Y = y; }
    }

    public sealed class RoomDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<PointDto> Polygon { get; set; } = new();
        public string? FloorColor { get; set; }
        public string Pattern { get; set; } = "Wood";
        public bool ShowLabel { get; set; } = true;
    }

    public sealed class OpeningDto
    {
        public double From { get; set; }
        public double To { get; set; }
        public double Sill { get; set; }
        public double Top { get; set; }
        public string Kind { get; set; } = "Door";
        /// <summary>门扇合页是否在洞口靠 To 的一端；false 表示合页在 From 端。</summary>
        public bool HingeAtEnd { get; set; }
        /// <summary>门扇朝墙的哪一侧开：+1 为墙法线正方向，-1 为反向。</summary>
        public int Side { get; set; } = 1;
    }

    public sealed class WallDto
    {
        public bool AlongX { get; set; }
        public double At { get; set; }
        public double From { get; set; }
        public double To { get; set; }
        public double Thickness { get; set; } = 0.08;
        public double Height { get; set; } = 2.7;
        public string Material { get; set; } = "Glass";
        public List<OpeningDto> Openings { get; set; } = new();
    }

    public sealed class FurnitureDto
    {
        public string Kind { get; set; } = "Bed";
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double D { get; set; }
        public double H { get; set; }
        public double Z { get; set; }
        public string? Color { get; set; }
        public double Rotation { get; set; }
    }

    public sealed class DeviceDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Icon { get; set; } = "Light";
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; } = 2.4;
        public string RoomId { get; set; } = "";
        public bool IsOn { get; set; }
    }

    // ---------- 场景往返转换 ----------

    public static FloorPlanDocument FromScene(FloorPlanScene scene)
    {
        var doc = new FloorPlanDocument
        {
            Name = scene.Name,
            Subtitle = scene.Subtitle,
            MinX = scene.MinX,
            MinY = scene.MinY,
            Width = scene.Width,
            Depth = scene.Depth,
            WallHeight = scene.WallHeight,
            FastGlass = scene.FastGlass
        };

        foreach (var room in scene.Rooms)
        {
            var dto = new RoomDto
            {
                Id = room.Id,
                Name = room.Name,
                Pattern = room.Pattern.ToString(),
                ShowLabel = room.ShowLabel,
                FloorColor = ColorToHex(room.FloorColor)
            };
            foreach (var p in room.Polygon) dto.Polygon.Add(new PointDto(p.X, p.Y));
            doc.Rooms.Add(dto);
        }

        foreach (var wall in scene.Walls)
        {
            var dto = new WallDto
            {
                AlongX = wall.AlongX,
                At = wall.At,
                From = wall.From,
                To = wall.To,
                Thickness = wall.Thickness,
                Height = wall.Height,
                Material = wall.Material.ToString()
            };
            foreach (var o in wall.OpeningList)
                dto.Openings.Add(new OpeningDto
                {
                    From = o.From, To = o.To, Sill = o.Sill, Top = o.Top,
                    Kind = o.Kind.ToString()
                });
            doc.Walls.Add(dto);
        }

        foreach (var f in scene.Furniture)
            doc.Furniture.Add(new FurnitureDto
            {
                Kind = f.Kind.ToString(),
                X = f.X, Y = f.Y, W = f.W, D = f.D, H = f.H, Z = f.Z,
                Color = f.Color is null ? null : ColorToHex(f.Color.Value),
                Rotation = f.Rotation
            });

        foreach (var d in scene.Devices)
            doc.Devices.Add(new DeviceDto
            {
                Id = d.Id, Name = d.Name, Icon = d.Icon.ToString(),
                X = d.X, Y = d.Y, Z = d.Z, RoomId = d.RoomId, IsOn = d.IsOn
            });

        return doc;
    }

    /// <summary>
    /// 用墙线围出的封闭区域（还没画房间时当作地板）。做法：把每段墙当成一条「不可穿越的边」，
    /// 在墙坐标切出的网格上从外面做一次漫水，进不去的格子就是屋里。
    /// 返回的是贴着墙线内侧的轮廓，所以地板不会跑到墙外面去。
    /// </summary>
    public static List<PointDto[]> WallEnclosedRegions(
        IReadOnlyList<WallDto>? walls,
        double minArea = 1.0)
    {
        var regions = new List<PointDto[]>();
        if (walls is null || walls.Count < 4) return regions;

        // 网格线：把所有墙的坐标取成竖线 / 横线（同一条线合并），再各自向外留一格当“外面”
        var xRaw = new List<double>();
        var yRaw = new List<double>();
        foreach (var w in walls)
        {
            if (w.AlongX)
            {
                xRaw.Add(Math.Min(w.From, w.To));
                xRaw.Add(Math.Max(w.From, w.To));
                yRaw.Add(w.At);
            }
            else
            {
                yRaw.Add(Math.Min(w.From, w.To));
                yRaw.Add(Math.Max(w.From, w.To));
                xRaw.Add(w.At);
            }
        }

        var xLines = WallAxisLines(xRaw);
        var yLines = WallAxisLines(yRaw);
        if (xLines.Count < 3 || yLines.Count < 3) return regions;

        const double margin = 1.5;
        xLines.Insert(0, xLines[0] - margin);
        xLines.Add(xLines[^1] + margin);
        yLines.Insert(0, yLines[0] - margin);
        yLines.Add(yLines[^1] + margin);

        var nx = xLines.Count - 1;
        var ny = yLines.Count - 1;

        // 格与格之间的通道：blockV 跨横线（上下相邻），blockH 跨竖线（左右相邻）
        var blockV = new bool[nx, ny + 1];
        var blockH = new bool[nx + 1, ny];

        foreach (var w in walls)
        {
            if (w.AlongX)
            {
                var j = NearestLine(yLines, w.At);
                if (j < 0) continue;
                var a = Math.Min(w.From, w.To);
                var b = Math.Max(w.From, w.To);
                for (var i = 0; i < nx; i++)
                {
                    if (Math.Min(b, xLines[i + 1]) - Math.Max(a, xLines[i]) > 1e-4) blockV[i, j] = true;
                }
            }
            else
            {
                var i = NearestLine(xLines, w.At);
                if (i < 0) continue;
                var a = Math.Min(w.From, w.To);
                var b = Math.Max(w.From, w.To);
                for (var j = 0; j < ny; j++)
                {
                    if (Math.Min(b, yLines[j + 1]) - Math.Max(a, yLines[j]) > 1e-4) blockH[i, j] = true;
                }
            }
        }

        // 从边界往里漫水：漫到的都是屋外（墙有缺口时会漏进去，那时就不铺地板）
        var outside = new bool[nx, ny];
        var queue = new Queue<(int I, int J)>();
        void Push(int i, int j)
        {
            if (i < 0 || j < 0 || i >= nx || j >= ny || outside[i, j]) return;
            outside[i, j] = true;
            queue.Enqueue((i, j));
        }

        for (var i = 0; i < nx; i++)
        {
            Push(i, 0);
            Push(i, ny - 1);
        }

        for (var j = 0; j < ny; j++)
        {
            Push(0, j);
            Push(nx - 1, j);
        }

        while (queue.Count > 0)
        {
            var (i, j) = queue.Dequeue();
            if (!blockH[i + 1, j]) Push(i + 1, j);
            if (!blockH[i, j]) Push(i - 1, j);
            if (!blockV[i, j + 1]) Push(i, j + 1);
            if (!blockV[i, j]) Push(i, j - 1);
        }

        var inside = new bool[nx, ny];
        var cellCount = 0;
        for (var i = 0; i < nx; i++)
        for (var j = 0; j < ny; j++)
        {
            if (outside[i, j]) continue;
            inside[i, j] = true;
            cellCount++;
        }

        if (cellCount == 0) return regions;

        // 沿着屋里格子的边界走一圈：每个屋格贡献「外侧那几条边」，首尾相接就是轮廓
        var starts = new Dictionary<(int, int), List<(int X, int Y)>>();
        void Edge((int X, int Y) from, (int X, int Y) to)
        {
            if (!starts.TryGetValue(from, out var list))
            {
                list = new List<(int, int)>();
                starts[from] = list;
            }

            list.Add(to);
        }

        for (var i = 0; i < nx; i++)
        for (var j = 0; j < ny; j++)
        {
            if (!inside[i, j]) continue;
            if (j == 0 || !inside[i, j - 1]) Edge((i + 1, j), (i, j));
            if (i == nx - 1 || !inside[i + 1, j]) Edge((i + 1, j + 1), (i + 1, j));
            if (j == ny - 1 || !inside[i, j + 1]) Edge((i, j + 1), (i + 1, j + 1));
            if (i == 0 || !inside[i - 1, j]) Edge((i, j), (i, j + 1));
        }

        var used = new HashSet<((int X, int Y) From, (int X, int Y) To)>();
        foreach (var (start, ends) in starts)
        {
            foreach (var firstTo in ends)
            {
                if (used.Contains((start, firstTo))) continue;

                var loop = new List<(int X, int Y)> { start };
                var from = start;
                var to = firstTo;
                while (true)
                {
                    if (!used.Add((from, to))) break;
                    loop.Add(to);
                    if (to == start) break;
                    if (!starts.TryGetValue(to, out var nexts)) break;

                    (int X, int Y)? chosen = null;
                    foreach (var n in nexts)
                    {
                        if (used.Contains((to, n))) continue;
                        chosen = n;
                        break;
                    }

                    if (chosen is null) break;
                    from = to;
                    to = chosen.Value;
                }

                if (loop.Count < 5) continue; // 一个矩形格子至少 5 个点（首尾重复一次）
                var pts = SimplifyLoop(loop, xLines, yLines);
                if (pts.Count < 4) continue;
                if (Math.Abs(Area(pts)) / 2 < minArea) continue; // Area 返回的是两倍面积
                regions.Add(pts.ToArray());
            }
        }

        return regions;
    }

    private static List<double> WallAxisLines(List<double> raw)
    {
        raw.Sort();
        var lines = new List<double>();
        foreach (var v in raw)
        {
            if (lines.Count == 0 || Math.Abs(lines[^1] - v) > 1e-3) lines.Add(v);
        }

        return lines;
    }

    private static int NearestLine(List<double> lines, double value)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (Math.Abs(lines[i] - value) <= 1e-3) return i;
        }

        return -1;
    }

    /// <summary>轮廓转成米制坐标，并把同一条直线上的中间点去掉。</summary>
    private static List<PointDto> SimplifyLoop(
        List<(int X, int Y)> loop,
        List<double> xLines,
        List<double> yLines)
    {
        var pts = new List<PointDto>(loop.Count);
        foreach (var (x, y) in loop)
        {
            var px = new PointDto(
                Math.Round(xLines[Math.Clamp(x, 0, xLines.Count - 1)], 4),
                Math.Round(yLines[Math.Clamp(y, 0, yLines.Count - 1)], 4));
            if (pts.Count > 0 && Math.Abs(pts[^1].X - px.X) < 1e-6 && Math.Abs(pts[^1].Y - px.Y) < 1e-6) continue;
            pts.Add(px);
        }

        if (pts.Count > 1
            && Math.Abs(pts[0].X - pts[^1].X) < 1e-6
            && Math.Abs(pts[0].Y - pts[^1].Y) < 1e-6)
        {
            pts.RemoveAt(pts.Count - 1);
        }

        var simple = new List<PointDto>();
        for (var i = 0; i < pts.Count; i++)
        {
            var prev = pts[(i - 1 + pts.Count) % pts.Count];
            var next = pts[(i + 1) % pts.Count];
            var collinearX = Math.Abs(prev.Y - pts[i].Y) < 1e-6 && Math.Abs(next.Y - pts[i].Y) < 1e-6;
            var collinearY = Math.Abs(prev.X - pts[i].X) < 1e-6 && Math.Abs(next.X - pts[i].X) < 1e-6;
            if (collinearX || collinearY) continue;
            simple.Add(pts[i]);
        }

        return simple;
    }

    /// <summary>鞋带公式的两倍面积（正负代表绕向）。</summary>
    private static double Area(List<PointDto> pts)
    {
        double sum = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return sum;
    }

    public FloorPlanScene ToScene()
    {
        var scene = new FloorPlanScene
        {
            Name = Name,
            Subtitle = string.IsNullOrWhiteSpace(Subtitle) ? $"{Width * Depth:0}㎡" : Subtitle,
            MinX = MinX,
            MinY = MinY,
            Width = Width,
            Depth = Depth,
            WallHeight = WallHeight,
            FastGlass = FastGlass
        };

        foreach (var room in Rooms)
        {
            var poly = new Point2[room.Polygon.Count];
            for (var i = 0; i < room.Polygon.Count; i++)
                poly[i] = new Point2(room.Polygon[i].X, room.Polygon[i].Y);
            scene.Rooms.Add(new RoomSpec(
                room.Id,
                room.Name,
                poly,
                HexToColor(room.FloorColor) ?? new SKColor(0xC9, 0xCE, 0xD4),
                ParseEnum(room.Pattern, FloorPattern.Wood),
                room.ShowLabel));
        }

        foreach (var wall in Walls)
        {
            var openings = new OpeningSpec[wall.Openings.Count];
            for (var i = 0; i < wall.Openings.Count; i++)
            {
                var o = wall.Openings[i];
                openings[i] = new OpeningSpec(
                    o.From, o.To, o.Sill, o.Top, ParseEnum(o.Kind, OpeningKind.Door));
            }
            scene.Walls.Add(new WallSpec(
                wall.AlongX, wall.At, wall.From, wall.To,
                wall.Thickness, wall.Height,
                ParseEnum(wall.Material, WallMaterial.Glass),
                openings.Length == 0 ? null : openings));
        }

        foreach (var f in Furniture)
            scene.Furniture.Add(new FurnitureSpec(
                ParseEnum(f.Kind, FurnitureKind.Bed),
                f.X, f.Y, f.W, f.D, f.H, f.Z,
                f.Color is null ? null : HexToColor(f.Color),
                f.Rotation));

        foreach (var d in Devices)
            scene.Devices.Add(new DeviceSpec
            {
                Id = d.Id, Name = d.Name,
                Icon = ParseEnum(d.Icon, DeviceIconKind.Light),
                X = d.X, Y = d.Y, Z = d.Z, RoomId = d.RoomId, IsOn = d.IsOn
            });

        // 只画了围墙、还没建房间：把墙围出来的封闭区域铺成地板（贴着墙线内侧，不会跑到墙外）
        if (scene.Rooms.Count == 0)
        {
            var index = 0;
            foreach (var region in WallEnclosedRegions(Walls))
            {
                var poly = new Point2[region.Length];
                for (var i = 0; i < region.Length; i++)
                {
                    poly[i] = new Point2(region[i].X, region[i].Y);
                }

                index++;
                scene.Rooms.Add(new RoomSpec(
                    $"wall_floor_{index}",
                    "",
                    poly,
                    new SKColor(0xBF, 0xB7, 0xA8),   // 比样张地板压暗一档，整片铺开时不会发白
                    FloorPattern.Wood,
                    false));
            }
        }

        return scene;
    }

    // ---------- 序列化 ----------

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static FloorPlanDocument FromJson(string json) =>
        JsonSerializer.Deserialize<FloorPlanDocument>(json, JsonOpts)
        ?? throw new InvalidDataException("户型文件内容无效");

    public static string DefaultPath => Path.Combine(AppPaths.Dir, "floorplan.json");

    /// <summary>多方案目录：每个方案一个 json，便于来回切换。</summary>
    public static string PlansDir => Path.Combine(AppPaths.Dir, "floorplans");

    public static string PlanPath(string name) =>
        Path.Combine(PlansDir, SanitizeFileName(name) + ".json");

    public static string SanitizeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder();
        foreach (var ch in (name ?? "").Trim())
        {
            if (Array.IndexOf(bad, ch) >= 0) continue;
            sb.Append(ch);
        }
        var s = sb.ToString();
        return string.IsNullOrWhiteSpace(s) ? "户型" : s;
    }

    /// <summary>列出已保存方案（按文件名排序）。</summary>
    public static IReadOnlyList<(string Name, string Path)> ListPlans()
    {
        var list = new List<(string, string)>();
        try
        {
            if (!Directory.Exists(PlansDir)) return list;
            foreach (var file in Directory.GetFiles(PlansDir, "*.json"))
            {
                list.Add((Path.GetFileNameWithoutExtension(file), file));
            }
        }
        catch { }
        list.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return list;
    }

    /// <summary>把文档写入方案目录，返回落盘路径。</summary>
    public string SaveAsPlan(string name)
    {
        var path = PlanPath(name);
        Name = string.IsNullOrWhiteSpace(name) ? Name : name;
        Save(path);
        return path;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToJson());
    }

    public static FloorPlanDocument Load(string path) => FromJson(File.ReadAllText(path));

    /// <summary>读取默认户型文件；不存在时从内置样张生成一份。</summary>
    public static FloorPlanDocument LoadDefault()
    {
        var path = DefaultPath;
        if (File.Exists(path))
        {
            try { return Load(path); }
            catch { /* 文件损坏则重新生成 */ }
        }
        var doc = FromScene(FloorPlanSamples.CreateZiJingC2());
        try { doc.Save(path); } catch { /* 首次生成失败不阻塞 */ }
        return doc;
    }

    /// <summary>空户型：给定尺寸，无房间。</summary>
    public static FloorPlanDocument CreateBlank(double width = 10, double depth = 9) => new()
    {
        Name = "新户型",
        Subtitle = $"{width * depth:0}㎡",
        Width = width,
        Depth = depth
    };

    // ---------- 颜色与枚举工具 ----------

    public static string ColorToHex(SKColor color) =>
        $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";

    public static SKColor? HexToColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return null;
        try
        {
            return new SKColor(
                Convert.ToByte(s[..2], 16),
                Convert.ToByte(s[2..4], 16),
                Convert.ToByte(s[4..6], 16));
        }
        catch { return null; }
    }

    private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum
    {
        if (value is not null && Enum.TryParse<T>(value, ignoreCase: true, out var parsed))
            return parsed;
        return fallback;
    }
}
