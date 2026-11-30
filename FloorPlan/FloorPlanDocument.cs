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
