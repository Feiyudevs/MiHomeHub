// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiHomeHub.FloorPlan;

namespace MiHomeHub.Services.FloorPlanAi;

/// <summary>一次校验的结果：通过时 <see cref="Draft"/> 是吸附对齐后的户型骨架。</summary>
public sealed record FloorPlanValidation(bool Ok, FloorPlanDraft? Draft, string Error)
{
    public static FloorPlanValidation Fail(string error) => new(false, null, error);
    public static FloorPlanValidation Pass(FloorPlanDraft draft) => new(true, draft, "");
}

/// <summary>AI 认出的一份户型骨架：坐标已移到左上角为原点，墙端点已吸附对齐。</summary>
public sealed class FloorPlanDraft
{
    public string Name { get; set; } = "";
    public double Width { get; set; }
    public double Depth { get; set; }
    public double WallHeight { get; set; } = 2.7;
    public List<FloorPlanDocument.WallDto> Walls { get; } = new();
    public List<FloorPlanDocument.RoomDto> Rooms { get; } = new();

    /// <summary>转成可保存 / 可编辑的户型文档。</summary>
    public FloorPlanDocument ToDocument()
    {
        var doc = new FloorPlanDocument
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "AI 户型" : Name.Trim(),
            MinX = 0,
            MinY = 0,
            Width = Math.Round(Width, 3),
            Depth = Math.Round(Depth, 3),
            WallHeight = WallHeight,
            // 生成的方案不带底图：不沿用「最近一次底图」，免得旧方案底图垫在新户型下面
            UseRecentBaseImage = false,
        };
        doc.Walls.AddRange(Walls);
        doc.Rooms.AddRange(Rooms);
        return doc;
    }

    /// <summary>
    /// 把草稿写回已有文档：只替换墙、门窗和房间（同名房间沿用原配色 / Id），
    /// 方案名、家具和设备点位保留；新户型范围外的家具 / 设备一并清掉，避免留在墙外。
    /// 返回被清掉的家具与设备数量。
    /// </summary>
    public (int RemovedFurniture, int RemovedDevices) ApplyTo(FloorPlanDocument doc)
    {
        var oldByName = new Dictionary<string, FloorPlanDocument.RoomDto>(StringComparer.Ordinal);
        foreach (var r in doc.Rooms)
        {
            var key = (r.Name ?? "").Trim();
            if (key.Length > 0 && !oldByName.ContainsKey(key)) oldByName[key] = r;
        }

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var matched = new bool[Rooms.Count];
        for (var i = 0; i < Rooms.Count; i++)
        {
            var room = Rooms[i];
            var key = (room.Name ?? "").Trim();
            if (!oldByName.TryGetValue(key, out var old)) continue;
            if (!string.IsNullOrWhiteSpace(old.Id) && !usedIds.Add(old.Id)) continue;
            room.Id = string.IsNullOrWhiteSpace(old.Id) ? room.Id : old.Id;
            usedIds.Add(room.Id);
            room.FloorColor = old.FloorColor ?? room.FloorColor;
            room.Pattern = string.IsNullOrWhiteSpace(old.Pattern) ? room.Pattern : old.Pattern;
            room.ShowLabel = old.ShowLabel;
            matched[i] = true;
        }
        var seq = 1;
        for (var i = 0; i < Rooms.Count; i++)
        {
            if (matched[i]) continue;
            string id;
            do { id = $"ai_room_{seq++}"; } while (!usedIds.Add(id));
            Rooms[i].Id = id;
        }

        doc.MinX = 0;
        doc.MinY = 0;
        doc.Width = Math.Round(Width, 3);
        doc.Depth = Math.Round(Depth, 3);
        doc.WallHeight = WallHeight;
        doc.Walls = Walls.ToList();
        doc.Rooms = Rooms.ToList();

        // 新范围外的家具 / 设备不再留在户型里；挂靠的控制器和房间引用顺手清掉
        var maxX = doc.Width + 0.25;
        var maxY = doc.Depth + 0.25;
        var removedFurniture = doc.Furniture.RemoveAll(f =>
        {
            var cx = f.X + f.W / 2;
            var cy = f.Y + f.D / 2;
            return cx < -0.25 || cx > maxX || cy < -0.25 || cy > maxY;
        });
        var removedDevices = doc.Devices.RemoveAll(d => d.X < -0.25 || d.X > maxX || d.Y < -0.25 || d.Y > maxY);

        var roomIds = new HashSet<string>(doc.Rooms.Select(r => r.Id), StringComparer.Ordinal);
        var deviceIds = new HashSet<string>(doc.Devices.Select(d => d.Id), StringComparer.Ordinal);
        foreach (var d in doc.Devices)
        {
            if (!string.IsNullOrEmpty(d.RoomId) && !roomIds.Contains(d.RoomId)) d.RoomId = "";
        }
        foreach (var f in doc.Furniture)
        {
            if (!string.IsNullOrEmpty(f.DeviceId) && !deviceIds.Contains(f.DeviceId)) f.DeviceId = null;
        }
        return (removedFurniture, removedDevices);
    }
}

/// <summary>
/// 校验模型给出的户型骨架 JSON，并把几何整理成能直接进编辑器的样子：
/// 字段/尺寸校验 → 坐标吸附（5cm 聚类）→ 端点往墙线补齐 → 合并共线重叠墙 → 移到原点 → 闭合校验（围出房间）→ 给房间配名字。
/// 校验不通过时返回一句能直接回给模型看的中文错误。
/// </summary>
public static class FloorPlanValidator
{
    /// <summary>围出来的房间面积下限（㎡）：再小当噪声。</summary>
    public const double MinRoomArea = 2.0;

    /// <summary>坐标吸附容差（米）：5cm 内的坐标视为同一条线。</summary>
    private const double SnapTolerance = 0.05;

    /// <summary>墙端点向最近墙线补齐的容差（米）。</summary>
    private const double ExtendTolerance = 0.12;

    private const string UnclosedError =
        "墙没有围成任何闭合房间：外墙要首尾相接围成闭环，墙端点坐标要和其他墙对齐，内墙两端要正好接在其他墙上";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static FloorPlanValidation Validate(string? argumentsJson)
    {
        var json = StripFence(argumentsJson);
        if (json.Length == 0) return FloorPlanValidation.Fail("参数是空的");

        PlanArg? arg;
        try
        {
            arg = JsonSerializer.Deserialize<PlanArg>(json, JsonOpts);
        }
        catch (JsonException ex)
        {
            return FloorPlanValidation.Fail($"参数不是合法 JSON：{ex.Message}");
        }
        if (arg?.Walls is null || arg.Walls.Count == 0) return FloorPlanValidation.Fail("walls 不能为空");
        if (arg.Walls.Count > 200) return FloorPlanValidation.Fail("墙体超过 200 段，请简化");

        var wallHeight = Math.Clamp(arg.WallHeight ?? 2.7, 2.2, 4.5);

        // ---- 1. 原始墙体：必填字段与基本范围 ----
        var raws = new List<RawWall>(arg.Walls.Count);
        for (var i = 0; i < arg.Walls.Count; i++)
        {
            var w = arg.Walls[i];
            var label = $"第 {i + 1} 面墙";
            if (w is null) return FloorPlanValidation.Fail($"{label}是空对象");
            if (w.AlongX is null) return FloorPlanValidation.Fail($"{label}缺少 along_x（横墙 true，竖墙 false）");
            if (w.At is null || w.From is null || w.To is null) return FloorPlanValidation.Fail($"{label}缺少 at / from / to");

            var at = w.At.Value;
            var from = w.From.Value;
            var to = w.To.Value;
            if (!IsFinite(at) || !IsFinite(from) || !IsFinite(to)) return FloorPlanValidation.Fail($"{label}坐标不是有效数字");
            if (from > to) (from, to) = (to, from);
            if (to - from < 0.2) return FloorPlanValidation.Fail($"{label}太短（from 到 to 要大于 0.2 米）");
            if (Math.Abs(at) > 200 || Math.Abs(from) > 200 || Math.Abs(to) > 200)
                return FloorPlanValidation.Fail($"{label}坐标超出合理范围");

            var raw = new RawWall
            {
                AlongX = w.AlongX.Value,
                At = at,
                From = from,
                To = to,
                Thickness = w.Thickness is { } t ? Math.Clamp(t, 0.05, 0.5) : 0.12,
                Height = wallHeight,
            };
            if (w.Openings is not null)
            {
                foreach (var oa in w.Openings)
                {
                    if (ParseOpening(oa, from, to, wallHeight) is { } ro) raw.Openings.Add(ro);
                }
            }
            raws.Add(raw);
        }

        // ---- 2. 坐标吸附：所有 X / Y 坐标各自按 5cm 聚类，同一个簇用同一个代表值 ----
        var xs = new List<double>();
        var ys = new List<double>();
        foreach (var w in raws)
        {
            if (w.AlongX) { xs.Add(w.From); xs.Add(w.To); ys.Add(w.At); }
            else { ys.Add(w.From); ys.Add(w.To); xs.Add(w.At); }
            var along = w.AlongX ? xs : ys;
            foreach (var o in w.Openings) { along.Add(o.From); along.Add(o.To); }
        }
        var xMap = BuildSnapMap(xs, SnapTolerance);
        var yMap = BuildSnapMap(ys, SnapTolerance);

        var walls = new List<FloorPlanDocument.WallDto>(raws.Count);
        foreach (var w in raws)
        {
            var mapAlong = w.AlongX ? xMap : yMap;
            var mapAt = w.AlongX ? yMap : xMap;
            var dto = new FloorPlanDocument.WallDto
            {
                AlongX = w.AlongX,
                At = mapAt[w.At],
                From = mapAlong[w.From],
                To = mapAlong[w.To],
                Thickness = Math.Round(w.Thickness, 3),
                Height = w.Height,
                // 生成的一律是实墙：不写材质的话 WallDto 默认 Glass，3D 里会变一圈玻璃
                Material = "Solid",
            };
            if (dto.To - dto.From < 0.2) continue;
            foreach (var o in w.Openings)
            {
                var of = mapAlong[o.From];
                var ot = mapAlong[o.To];
                of = Math.Max(of, dto.From);
                ot = Math.Min(ot, dto.To);
                if (ot - of < 0.2) continue;
                dto.Openings.Add(new FloorPlanDocument.OpeningDto
                {
                    From = of,
                    To = ot,
                    Sill = o.Sill,
                    Top = o.Top,
                    Kind = o.Kind,
                    Category = o.Category,
                    WindowStyle = o.WindowStyle,
                    HingeAtEnd = o.HingeAtEnd,
                    Side = o.Side,
                });
            }
            walls.Add(dto);
        }
        if (walls.Count < 4) return FloorPlanValidation.Fail("有效墙体不足 4 面，围不出房间");

        // ---- 3. 端点往墙线补齐 → 合并共线重叠墙 ----
        ExtendEndpoints(walls);
        walls = MergeAndClean(walls);
        if (walls.Count < 4) return FloorPlanValidation.Fail("合并后有效墙体不足 4 面，围不出房间");

        // ---- 4. 移到左上角原点，算总宽深 ----
        var minX = walls.Min(w => w.AlongX ? w.From : w.At);
        var maxX = walls.Max(w => w.AlongX ? w.To : w.At);
        var minY = walls.Min(w => w.AlongX ? w.At : w.From);
        var maxY = walls.Max(w => w.AlongX ? w.At : w.To);
        var width = maxX - minX;
        var depth = maxY - minY;
        if (width < 1.5 || depth < 1.5) return FloorPlanValidation.Fail("户型尺寸太小（不足 1.5 米），请检查坐标单位是不是米");
        if (width > 60 || depth > 60) return FloorPlanValidation.Fail("户型尺寸超过 60 米，请检查坐标是不是换算错了");

        foreach (var w in walls)
        {
            if (w.AlongX)
            {
                w.At = Rnd(w.At - minY);
                w.From = Rnd(w.From - minX);
                w.To = Rnd(w.To - minX);
                foreach (var o in w.Openings) { o.From = Rnd(o.From - minX); o.To = Rnd(o.To - minX); }
            }
            else
            {
                w.At = Rnd(w.At - minX);
                w.From = Rnd(w.From - minY);
                w.To = Rnd(w.To - minY);
                foreach (var o in w.Openings) { o.From = Rnd(o.From - minY); o.To = Rnd(o.To - minY); }
            }
        }

        // ---- 5. 闭合校验 + 反推房间多边形 ----
        var regions = FloorPlanDocument.WallEnclosedRegions(walls, MinRoomArea);
        if (regions.Count == 0) return FloorPlanValidation.Fail(UnclosedError);

        // ---- 6. 房间名：模型给的名字 + 房间内一点，点在多边形内才算数 ----
        var hints = new List<(string Name, double X, double Y)>();
        foreach (var r in arg.Rooms ?? new List<RoomArg?>())
        {
            if (r is null) continue;
            var name = (r.Name ?? "").Trim();
            if (name.Length == 0) continue;
            if (name.Length > 16) name = name[..16];
            if (r.LabelX is null || r.LabelY is null) continue;
            hints.Add((name, r.LabelX.Value - minX, r.LabelY.Value - minY));
        }

        var named = new string?[regions.Count];
        var labelPos = new (double X, double Y)?[regions.Count];
        var used = new bool[hints.Count];

        for (var i = 0; i < regions.Count; i++)
        {
            for (var h = 0; h < hints.Count; h++)
            {
                if (used[h] || !PointInPolygon(hints[h].X, hints[h].Y, regions[i])) continue;
                used[h] = true;
                named[i] = hints[h].Name;
                labelPos[i] = (hints[h].X, hints[h].Y);
                break;
            }
        }

        // 没落在任何区域里的名字：分给它最近的、还没有名字的区域（2.5 米内）
        var centers = regions.Select(Centroid).ToArray();
        for (var h = 0; h < hints.Count; h++)
        {
            if (used[h]) continue;
            var best = -1;
            var bestDist = 2.5;
            for (var i = 0; i < regions.Count; i++)
            {
                if (named[i] is not null) continue;
                var d = Math.Sqrt(Math.Pow(centers[i].X - hints[h].X, 2) + Math.Pow(centers[i].Y - hints[h].Y, 2));
                if (d < bestDist) { bestDist = d; best = i; }
            }
            if (best < 0) continue;
            used[h] = true;
            named[best] = hints[h].Name;
            labelPos[best] = centers[best];
        }

        var draft = new FloorPlanDraft
        {
            Name = (arg.Name ?? "").Trim(),
            Width = Rnd(width),
            Depth = Rnd(depth),
            WallHeight = wallHeight,
        };
        draft.Walls.AddRange(walls);

        var tileWords = new[] { "厨房", "卫生", "浴室", "厕所", "阳台", "洗衣" };
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (region.Length < 3) continue;
            var name = named[i] ?? "";
            var pos = labelPos[i] ?? centers[i];
            var room = new FloorPlanDocument.RoomDto
            {
                Id = $"ai_room_{i + 1}",
                Name = name,
                ShowLabel = name.Length > 0,
                Pattern = tileWords.Any(t => name.Contains(t, StringComparison.Ordinal)) ? "Tile" : "Wood",
                FloorColor = FloorPlanDocument.RoomColorPalette[draft.Rooms.Count % FloorPlanDocument.RoomColorPalette.Length],
                LabelX = Rnd(pos.X),
                LabelY = Rnd(pos.Y),
            };
            foreach (var p in region)
                room.Polygon.Add(new FloorPlanDocument.PointDto(Rnd(p.X), Rnd(p.Y)));
            draft.Rooms.Add(room);
        }

        return FloorPlanValidation.Pass(draft);
    }

    // ---------- 解析 DTO ----------

    private sealed class PlanArg
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("width")] public double? Width { get; set; }
        [JsonPropertyName("depth")] public double? Depth { get; set; }
        [JsonPropertyName("wall_height")] public double? WallHeight { get; set; }
        [JsonPropertyName("walls")] public List<WallArg?>? Walls { get; set; }
        [JsonPropertyName("rooms")] public List<RoomArg?>? Rooms { get; set; }
    }

    private sealed class WallArg
    {
        [JsonPropertyName("along_x")] public bool? AlongX { get; set; }
        [JsonPropertyName("at")] public double? At { get; set; }
        [JsonPropertyName("from")] public double? From { get; set; }
        [JsonPropertyName("to")] public double? To { get; set; }
        [JsonPropertyName("thickness")] public double? Thickness { get; set; }
        [JsonPropertyName("height")] public double? Height { get; set; }
        [JsonPropertyName("material")] public string? Material { get; set; }
        [JsonPropertyName("openings")] public List<OpeningArg?>? Openings { get; set; }
    }

    private sealed class OpeningArg
    {
        [JsonPropertyName("from")] public double? From { get; set; }
        [JsonPropertyName("to")] public double? To { get; set; }
        [JsonPropertyName("sill")] public double? Sill { get; set; }
        [JsonPropertyName("top")] public double? Top { get; set; }
        [JsonPropertyName("kind")] public string? Kind { get; set; }
        [JsonPropertyName("category")] public string? Category { get; set; }
        [JsonPropertyName("window_style")] public string? WindowStyle { get; set; }
        [JsonPropertyName("hinge_at_end")] public bool? HingeAtEnd { get; set; }
        [JsonPropertyName("side")] public int? Side { get; set; }
    }

    private sealed class RoomArg
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("label_x")] public double? LabelX { get; set; }
        [JsonPropertyName("label_y")] public double? LabelY { get; set; }
    }

    private sealed class RawWall
    {
        public bool AlongX;
        public double At;
        public double From;
        public double To;
        public double Thickness;
        public double Height;
        public readonly List<RawOpening> Openings = new();
    }

    private sealed class RawOpening
    {
        public double From;
        public double To;
        public double Sill;
        public double Top;
        public string Kind = "Door";
        public string? Category;
        public string? WindowStyle;
        public bool HingeAtEnd;
        public int Side = 1;
    }

    // ---------- 洞口 ----------

    private static RawOpening? ParseOpening(OpeningArg? o, double wallFrom, double wallTo, double wallHeight)
    {
        if (o?.From is null || o.To is null) return null;
        var of = o.From.Value;
        var ot = o.To.Value;
        if (!IsFinite(of) || !IsFinite(ot)) return null;
        if (of > ot) (of, ot) = (ot, of);
        if (ot <= wallFrom || of >= wallTo) return null;
        of = Math.Max(of, wallFrom);
        ot = Math.Min(ot, wallTo);
        if (ot - of < 0.2) return null;

        var kind = (o.Kind ?? "").Trim();
        var cat = (o.Category ?? "").Trim();
        var isWindow = kind.Equals("Window", StringComparison.OrdinalIgnoreCase)
                       || (kind.Length == 0 && cat.Equals("Window", StringComparison.OrdinalIgnoreCase));

        if (!isWindow)
        {
            var top = Math.Clamp(o.Top ?? 2.05, 1.8, Math.Max(1.8, wallHeight - 0.05));
            var isMain = cat.Equals("MainDoor", StringComparison.OrdinalIgnoreCase);
            return new RawOpening
            {
                From = of,
                To = ot,
                Sill = 0,
                Top = top,
                Kind = "Door",
                Category = isMain ? FloorPlanDocument.OpeningDto.CategoryMainDoor : FloorPlanDocument.OpeningDto.CategoryInnerDoor,
                Side = o.Side is < 0 ? -1 : 1,
                HingeAtEnd = o.HingeAtEnd ?? false,
            };
        }

        var style = NormalizeWindowStyle(o.WindowStyle);
        var sill = o.Sill ?? (style == FloorPlanDocument.OpeningDto.WindowStyleFloor ? 0
            : style == FloorPlanDocument.OpeningDto.WindowStyleBay ? 0.45 : 0.9);
        sill = Math.Clamp(sill, 0, Math.Max(0, wallHeight - 0.5));
        var topDefault = style == FloorPlanDocument.OpeningDto.WindowStyleFloor ? Math.Min(2.4, wallHeight)
            : style == FloorPlanDocument.OpeningDto.WindowStyleBay ? 2.25 : 2.2;
        var winTop = Math.Clamp(o.Top ?? topDefault, sill + 0.3, wallHeight);
        style ??= sill <= 0.02 ? FloorPlanDocument.OpeningDto.WindowStyleFloor : FloorPlanDocument.OpeningDto.WindowStyleNormal;

        return new RawOpening
        {
            From = of,
            To = ot,
            Sill = Rnd(sill),
            Top = Rnd(winTop),
            Kind = "Window",
            Category = FloorPlanDocument.OpeningDto.CategoryWindow,
            WindowStyle = style,
        };
    }

    private static string? NormalizeWindowStyle(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "bay" => FloorPlanDocument.OpeningDto.WindowStyleBay,
            "floor" => FloorPlanDocument.OpeningDto.WindowStyleFloor,
            "normal" => FloorPlanDocument.OpeningDto.WindowStyleNormal,
            _ => null,
        };
    }

    // ---------- 几何整理 ----------

    private static Dictionary<double, double> BuildSnapMap(IEnumerable<double> values, double tolerance)
    {
        var sorted = values.Distinct().OrderBy(v => v).ToList();
        var map = new Dictionary<double, double>();
        var i = 0;
        while (i < sorted.Count)
        {
            var start = sorted[i];
            var j = i;
            double sum = 0;
            while (j < sorted.Count && sorted[j] - start <= tolerance)
            {
                sum += sorted[j];
                j++;
            }
            var rep = Math.Round(sum / (j - i), 2);
            for (var k = i; k < j; k++) map[sorted[k]] = rep;
            i = j;
        }
        return map;
    }

    private static void ExtendEndpoints(List<FloorPlanDocument.WallDto> walls)
    {
        // 只在垂直墙的墙线上找：横墙端点找竖墙的 X 线，竖墙端点找横墙的 Y 线
        var xLines = walls.Where(w => !w.AlongX).Select(w => w.At).ToList();
        var yLines = walls.Where(w => w.AlongX).Select(w => w.At).ToList();

        foreach (var w in walls)
        {
            if (w.AlongX)
            {
                var from = PullToLine(w.From, xLines, ExtendTolerance);
                var to = PullToLine(w.To, xLines, ExtendTolerance);
                if (to - from >= 0.2) { w.From = from; w.To = to; }
            }
            else
            {
                var from = PullToLine(w.From, yLines, ExtendTolerance);
                var to = PullToLine(w.To, yLines, ExtendTolerance);
                if (to - from >= 0.2) { w.From = from; w.To = to; }
            }
        }
    }

    private static double PullToLine(double value, IReadOnlyList<double> lines, double tolerance)
    {
        double best = value, bestDist = double.MaxValue;
        foreach (var line in lines)
        {
            var d = Math.Abs(line - value);
            if (d < 1e-4) continue;   // 自己就在这条线上，不算
            if (d < bestDist) { bestDist = d; best = line; }
        }
        return bestDist <= tolerance ? best : value;
    }

    private static List<FloorPlanDocument.WallDto> MergeAndClean(List<FloorPlanDocument.WallDto> walls)
    {
        var merged = new List<FloorPlanDocument.WallDto>();
        foreach (var group in walls.GroupBy(w => (w.AlongX, AtKey: Math.Round(w.At, 4))))
        {
            FloorPlanDocument.WallDto? cur = null;
            foreach (var w in group.OrderBy(w => w.From).ThenBy(w => w.To))
            {
                if (cur is not null && w.From <= cur.To + 0.02 + 1e-6)
                {
                    if (w.To > cur.To) cur.To = w.To;
                    if (w.Thickness > cur.Thickness) cur.Thickness = w.Thickness;
                    cur.Openings.AddRange(w.Openings);
                }
                else
                {
                    cur = w;
                    merged.Add(cur);
                }
            }
        }

        merged.Sort((a, b) =>
        {
            var c = a.AlongX.CompareTo(b.AlongX);
            if (c != 0) return c;
            c = a.At.CompareTo(b.At);
            return c != 0 ? c : a.From.CompareTo(b.From);
        });

        foreach (var w in merged)
        {
            var kept = new List<FloorPlanDocument.OpeningDto>();
            foreach (var o in w.Openings.OrderBy(o => o.From))
            {
                o.From = Math.Max(o.From, w.From);
                o.To = Math.Min(o.To, w.To);
                if (o.To - o.From < 0.2) continue;
                var dup = kept.Any(k =>
                    string.Equals(k.Kind, o.Kind, StringComparison.OrdinalIgnoreCase) &&
                    Math.Min(k.To, o.To) - Math.Max(k.From, o.From) > 0.05);
                if (!dup) kept.Add(o);
            }
            w.Openings.Clear();
            w.Openings.AddRange(kept);
        }

        return merged;
    }

    // ---------- 多边形工具 ----------

    private static bool PointInPolygon(double x, double y, IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var xi = poly[i].X;
            var yi = poly[i].Y;
            var xj = poly[j].X;
            var yj = poly[j].Y;
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }

    private static (double X, double Y) Centroid(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        double a = 0, cx = 0, cy = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            var cross = p.X * q.Y - q.X * p.Y;
            a += cross;
            cx += (p.X + q.X) * cross;
            cy += (p.Y + q.Y) * cross;
        }
        if (Math.Abs(a) > 1e-6)
        {
            var px = cx / (3 * a);
            var py = cy / (3 * a);
            if (PointInPolygon(px, py, poly)) return (px, py);
        }
        return (poly.Average(p => p.X), poly.Average(p => p.Y));
    }

    // ---------- 小工具 ----------

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static double Rnd(double v) => Math.Round(v, 3);

    private static string StripFence(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstBreak = s.IndexOf('\n');
            if (firstBreak >= 0) s = s[(firstBreak + 1)..];
            var fenceEnd = s.LastIndexOf("```", StringComparison.Ordinal);
            if (fenceEnd >= 0) s = s[..fenceEnd];
            s = s.Trim();
        }
        return s;
    }
}