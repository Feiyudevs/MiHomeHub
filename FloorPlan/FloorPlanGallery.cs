// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 家具体验馆：把家具 / 家电库里的全部品类按品类分区陈列，每件都按真实尺寸一比一摆出来，
/// 3D 里可以绕着看、点展签聚焦到单件。纯展示场景，不带设备点位，也不关联任何真实住址。
/// 每个展区的地面铺满自己的整格，十二格严丝合缝拼成一整块地面，不会一块块错开露底。
/// </summary>
public static partial class FloorPlanSamples
{
    /// <summary>展馆层高：和真实住宅一致，壁挂件、吊灯才有正常的安装高度。</summary>
    private const double GalleryCeiling = 2.7;

    /// <summary>每个展区顶部留给展区名的带宽（米）。</summary>
    private const double GalleryTitleBand = 1.05;

    /// <summary>算展区自然尺寸时的展品留白：够放展签，也不至于挤成一堆。</summary>
    private const double GalleryGapX = 1.20;
    private const double GalleryGapY = 1.40;

    /// <summary>展馆四周留白。</summary>
    private const double GalleryPad = 0.70;

    /// <summary>展区按 3 列 x 4 行铺开。</summary>
    private const int GalleryColumns = 3;

    private sealed class GalleryItem
    {
        public FurnitureKind Kind { get; init; }
        public string Name { get; init; } = "";
        public double W { get; init; } = 0.60;
        public double D { get; init; } = 0.60;
        public double H { get; init; } = 0.60;
        public double Z { get; init; }
        /// <summary>餐桌 / 岛台要不要一起出餐椅。</summary>
        public bool Seats { get; init; }
        /// <summary>洞洞板要不要带一圈边框灯带。</summary>
        public bool EdgeLight { get; init; }
    }

    private sealed class GallerySection
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public List<GalleryItem> Items { get; init; } = new();

        // 第一轮：按内容算出来的自然尺寸。
        public double NaturalWidth { get; set; }
        public double NaturalDepth { get; set; }

        // 第二轮：落在 3x4 网格里的整格：地面就铺这一整格，展位在格内均分。
        public double CellX { get; set; }
        public double CellY { get; set; }
        public double CellWidth { get; set; }
        public double CellDepth { get; set; }

        public int Columns { get; set; } = 2;
        public int Rows { get; set; } = 1;
    }

    public static FloorPlanScene CreateGallery()
    {
        var sections = GalleryCatalog();
        LayoutGallery(sections);

        var right = sections.Max(s => s.CellX + s.CellWidth) + GalleryPad;
        var bottom = sections.Max(s => s.CellY + s.CellDepth) + GalleryPad;
        var total = sections.Sum(s => s.Items.Count);

        var scene = new FloorPlanScene
        {
            Name = "家具体验馆",
            Subtitle = $"{total} 件家具家电",
            MinX = 0,
            MinY = 0,
            Width = right,
            Depth = bottom,
            WallHeight = GalleryCeiling,
            FastGlass = true
        };

        foreach (var section in sections)
        {
            // 展区地面铺满整格：十二块贴在一起就是一块完整的大地面，没有缝、没有锯齿边。
            // 名字改用自定义位置的标签，免得压在展品上。
            scene.Rooms.Add(new RoomSpec(
                section.Id,
                section.Name,
                Rect(section.CellX, section.CellY, section.CellX + section.CellWidth, section.CellY + section.CellDepth),
                C(0xBEC6D2),
                FloorPattern.Wood,
                ShowLabel: false));

            scene.Labels.Add(new RoomLabelSpec(
                $"{section.Id}-title",
                section.Name,
                Round(section.CellX + section.CellWidth / 2),
                Round(section.CellY + 0.46)));

            PlaceSection(scene, section);
        }

        return scene;
    }

    /// <summary>展位在整格内均分：每件落在自己那格里居中，正前方放一枚展签。</summary>
    private static void PlaceSection(FloorPlanScene scene, GallerySection section)
    {
        var bodyTop = section.CellY + GalleryTitleBand;
        var bodyHeight = section.CellDepth - GalleryTitleBand;
        var slotWidth = section.CellWidth / section.Columns;
        var slotDepth = bodyHeight / section.Rows;

        for (var index = 0; index < section.Items.Count; index++)
        {
            var item = section.Items[index];
            var column = index % section.Columns;
            var row = index / section.Columns;

            var centerX = section.CellX + (column + 0.5) * slotWidth;
            var centerZ = bodyTop + (row + 0.5) * slotDepth;

            // 展厅里所有展品统一正面朝 +Z（平面图下方、展签那一侧）：
            // 家具按品类默认朝向可能会把宽深较长的展品转到侧面，这里补一个角度把正面掰回来。
            var facing = (360 - FurnitureOrientation.Of(item.Kind, item.W, item.D, false).Angle) % 360;
            var spec = new FurnitureSpec(
                item.Kind,
                Round(centerX - item.W / 2),
                Round(centerZ - item.D / 2),
                item.W,
                item.D,
                item.H,
                item.Z,
                GalleryTone(item.Kind),
                WithSeats: item.Seats)
            {
                EdgeLight = item.EdgeLight,
                Angle = facing
            };
            scene.Furniture.Add(spec);

            // 展签落在展品正前方：俯视时一行排开，读起来像展厅里的说明牌。
            scene.Labels.Add(new RoomLabelSpec(
                $"{section.Id}-{index}",
                item.Name,
                Round(centerX),
                Round(centerZ + item.D / 2 + 0.32)));
        }
    }

    /// <summary>
    /// 两轮布局：先按内容算出每个展区要多大，取整列 / 整行最大值当成格子尺寸；
    /// 再看格子里能均匀排下几列几行。地面按格子铺，展位按格子均分，所以既不露缝也不挤。
    /// </summary>
    private static void LayoutGallery(List<GallerySection> sections)
    {
        foreach (var section in sections)
        {
            var count = section.Items.Count;
            section.Rows = Math.Min(2, count);
            section.Columns = (int)Math.Ceiling(count / (double)section.Rows);

            // 自然尺寸：每列宽取该列最宽的展品，每行深取该行最深的展品。
            var columnWidths = new double[section.Columns];
            var rowDepths = new double[section.Rows];
            for (var i = 0; i < count; i++)
            {
                var column = i % section.Columns;
                var row = i / section.Columns;
                columnWidths[column] = Math.Max(columnWidths[column], section.Items[i].W);
                rowDepths[row] = Math.Max(rowDepths[row], section.Items[i].D);
            }

            section.NaturalWidth = columnWidths.Sum(w => w + GalleryGapX);
            section.NaturalDepth = rowDepths.Sum(d => d + GalleryGapY) + GalleryTitleBand;
        }

        var rows = (int)Math.Ceiling(sections.Count / (double)GalleryColumns);
        var columnMax = new double[GalleryColumns];
        var rowMax = new double[rows];
        for (var i = 0; i < sections.Count; i++)
        {
            columnMax[i % GalleryColumns] = Math.Max(columnMax[i % GalleryColumns], sections[i].NaturalWidth);
            rowMax[i / GalleryColumns] = Math.Max(rowMax[i / GalleryColumns], sections[i].NaturalDepth);
        }

        var cursorY = GalleryPad;
        for (var row = 0; row < rows; row++)
        {
            var cursorX = GalleryPad;
            for (var column = 0; column < GalleryColumns; column++)
            {
                var index = row * GalleryColumns + column;
                if (index >= sections.Count) break;
                var section = sections[index];
                // 整格尺寸（不是内容尺寸）：地面铺满整格，十二块拼起来才是完整一块。
                section.CellX = cursorX;
                section.CellY = cursorY;
                section.CellWidth = columnMax[column];
                section.CellDepth = rowMax[row];
                cursorX += columnMax[column];
            }

            cursorY += rowMax[row];
        }
    }

    /// <summary>展品清单：按品类归并成十二个区，同类只出现一次，每件给一份常见真实尺寸。</summary>
    private static List<GallerySection> GalleryCatalog() => new()
    {
        new GallerySection
        {
            Id = "gallery-bed",
            Name = "床与卧室",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Bed, Name = "双人床", W = 1.80, D = 2.00, H = 0.55 },
                new GalleryItem { Kind = FurnitureKind.Wardrobe, Name = "衣柜", W = 1.80, D = 0.60, H = 2.10 },
                new GalleryItem { Kind = FurnitureKind.Dresser, Name = "梳妆台", W = 1.20, D = 0.45, H = 0.82 },
                new GalleryItem { Kind = FurnitureKind.Nightstand, Name = "床头柜", W = 0.45, D = 0.40, H = 0.52 },
            }
        },
        new GallerySection
        {
            Id = "gallery-table",
            Name = "桌台",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.DiningTable, Name = "长餐桌", W = 1.40, D = 0.80, H = 0.75, Seats = true },
                new GalleryItem { Kind = FurnitureKind.RoundDiningTable, Name = "圆餐桌", W = 1.10, D = 1.10, H = 0.74, Seats = true },
                new GalleryItem { Kind = FurnitureKind.Desk, Name = "书桌", W = 1.30, D = 0.60, H = 0.74 },
                new GalleryItem { Kind = FurnitureKind.ComputerDesk, Name = "电脑桌", W = 1.50, D = 0.70, H = 0.75 },
                new GalleryItem { Kind = FurnitureKind.CoffeeTable, Name = "茶几", W = 1.10, D = 0.60, H = 0.40 },
            }
        },
        new GallerySection
        {
            Id = "gallery-seat",
            Name = "坐具",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Sofa, Name = "三人沙发", W = 2.10, D = 0.90, H = 0.80 },
                new GalleryItem { Kind = FurnitureKind.BeanBag, Name = "懒人沙发", W = 0.95, D = 0.95, H = 0.75 },
                new GalleryItem { Kind = FurnitureKind.Chair, Name = "电竞椅", W = 0.58, D = 0.58, H = 1.05 },
                new GalleryItem { Kind = FurnitureKind.Stool, Name = "吧凳", W = 0.38, D = 0.38, H = 0.65 },
            }
        },
        new GallerySection
        {
            Id = "gallery-cabinet",
            Name = "橱柜与台面",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.KitchenCounter, Name = "橱柜", W = 2.40, D = 0.60, H = 0.90 },
                new GalleryItem { Kind = FurnitureKind.WallCabinet, Name = "吊柜", W = 1.20, D = 0.35, H = 0.70, Z = 1.45 },
                new GalleryItem { Kind = FurnitureKind.KitchenIsland, Name = "中岛台", W = 2.20, D = 0.80, H = 0.90, Seats = true },
            }
        },
        new GallerySection
        {
            Id = "gallery-bath",
            Name = "卫浴洁具",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Toilet, Name = "智能马桶", W = 0.40, D = 0.68, H = 0.52 },
                new GalleryItem { Kind = FurnitureKind.SquatToilet, Name = "蹲便器", W = 0.50, D = 0.70, H = 0.20 },
                new GalleryItem { Kind = FurnitureKind.Vanity, Name = "洗手台", W = 0.80, D = 0.50, H = 0.82 },
                new GalleryItem { Kind = FurnitureKind.BathroomVanity, Name = "浴室柜", W = 0.90, D = 0.50, H = 0.85 },
                new GalleryItem { Kind = FurnitureKind.Mirror, Name = "浴室镜", W = 0.60, D = 0.04, H = 0.80, Z = 1.20 },
                new GalleryItem { Kind = FurnitureKind.MirrorCabinet, Name = "镜柜", W = 0.80, D = 0.16, H = 0.70, Z = 1.35 },
                new GalleryItem { Kind = FurnitureKind.Shower, Name = "淋浴房", W = 0.90, D = 0.90, H = 2.00 },
                new GalleryItem { Kind = FurnitureKind.ShowerHead, Name = "花洒", W = 0.50, D = 0.10, H = 0.70, Z = 1.10 },
            }
        },
        new GallerySection
        {
            Id = "gallery-white",
            Name = "白色家电",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Fridge, Name = "冰箱", W = 0.70, D = 0.70, H = 1.80 },
                new GalleryItem { Kind = FurnitureKind.WashingMachine, Name = "滚筒洗衣机", W = 0.60, D = 0.60, H = 0.85 },
                new GalleryItem { Kind = FurnitureKind.WasherDryerStack, Name = "洗烘套装", W = 0.60, D = 0.65, H = 1.80 },
                new GalleryItem { Kind = FurnitureKind.Dishwasher, Name = "嵌入式洗碗机", W = 0.60, D = 0.60, H = 0.82 },
                new GalleryItem { Kind = FurnitureKind.CountertopDishwasher, Name = "台面洗碗机", W = 0.55, D = 0.50, H = 0.45 },
                new GalleryItem { Kind = FurnitureKind.RobotVacuum, Name = "扫地机基站", W = 0.36, D = 0.42, H = 0.58 },
            }
        },
        new GallerySection
        {
            Id = "gallery-light",
            Name = "灯具",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.PendantLamp, Name = "吊灯", W = 0.40, D = 0.40, H = 0.20, Z = 1.70 },
                new GalleryItem { Kind = FurnitureKind.FloorLamp, Name = "落地灯", W = 0.35, D = 0.35, H = 1.55 },
                new GalleryItem { Kind = FurnitureKind.TableLamp, Name = "台灯", W = 0.18, D = 0.18, H = 0.32 },
                new GalleryItem { Kind = FurnitureKind.LightStrip, Name = "灯带", W = 1.20, D = 0.08, H = 0.06, Z = 2.55 },
            }
        },
        new GallerySection
        {
            Id = "gallery-air",
            Name = "空调与热水",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.AirConditioner, Name = "壁挂空调", W = 0.90, D = 0.20, H = 0.30, Z = 2.20 },
                new GalleryItem { Kind = FurnitureKind.CeilingAc, Name = "风管机", W = 1.80, D = 0.60, H = 0.25, Z = 2.45 },
                new GalleryItem { Kind = FurnitureKind.AirConditionerFloor, Name = "立式空调", W = 0.45, D = 0.35, H = 1.80 },
                new GalleryItem { Kind = FurnitureKind.AirPurifier, Name = "空气净化器", W = 0.30, D = 0.30, H = 0.70 },
                new GalleryItem { Kind = FurnitureKind.RangeHood, Name = "吸油烟机", W = 0.90, D = 0.50, H = 0.60, Z = 1.55 },
                new GalleryItem { Kind = FurnitureKind.ElectricWaterHeater, Name = "电热水器", W = 0.80, D = 0.45, H = 0.45, Z = 1.80 },
                new GalleryItem { Kind = FurnitureKind.GasWaterHeater, Name = "燃气热水器", W = 0.35, D = 0.20, H = 0.60, Z = 1.60 },
            }
        },
        new GallerySection
        {
            Id = "gallery-screen",
            Name = "屏幕与主机",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Tv, Name = "壁挂电视", W = 1.44, D = 0.06, H = 0.81, Z = 1.10 },
                new GalleryItem { Kind = FurnitureKind.Monitor, Name = "显示器", W = 0.60, D = 0.05, H = 0.40, Z = 0.74 },
                new GalleryItem { Kind = FurnitureKind.PcCase, Name = "电脑主机", W = 0.45, D = 0.32, H = 0.50 },
            }
        },
        new GallerySection
        {
            Id = "gallery-soft",
            Name = "软装",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Rug, Name = "地毯", W = 2.00, D = 1.60, H = 0.01 },
                new GalleryItem { Kind = FurnitureKind.Curtain, Name = "落地窗帘", W = 1.60, D = 0.10, H = 2.40 },
                new GalleryItem { Kind = FurnitureKind.WallArt, Name = "装饰画", W = 0.80, D = 0.03, H = 0.60, Z = 1.50 },
                new GalleryItem { Kind = FurnitureKind.Plant, Name = "绿植", W = 0.35, D = 0.35, H = 0.85 },
            }
        },
        new GallerySection
        {
            Id = "gallery-storage",
            Name = "收纳柜",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Bookshelf, Name = "书架", W = 1.20, D = 0.32, H = 2.00 },
                new GalleryItem { Kind = FurnitureKind.TvCabinet, Name = "电视柜", W = 1.80, D = 0.40, H = 0.42 },
                new GalleryItem { Kind = FurnitureKind.Sideboard, Name = "餐边柜", W = 1.40, D = 0.40, H = 0.90 },
                new GalleryItem { Kind = FurnitureKind.ShoeCabinet, Name = "鞋柜", W = 1.00, D = 0.35, H = 1.10 },
                new GalleryItem { Kind = FurnitureKind.Shelf, Name = "置物架", W = 0.90, D = 0.28, H = 1.20 },
                new GalleryItem { Kind = FurnitureKind.Pegboard, Name = "洞洞板", W = 0.90, D = 0.04, H = 0.90, Z = 1.04, EdgeLight = true },
            }
        },
        new GallerySection
        {
            Id = "gallery-block",
            Name = "通用体块",
            Items =
            {
                new GalleryItem { Kind = FurnitureKind.Box, Name = "方体", W = 0.60, D = 0.60, H = 0.60 },
                new GalleryItem { Kind = FurnitureKind.Cylinder, Name = "圆柱", W = 0.50, D = 0.50, H = 0.80 },
                new GalleryItem { Kind = FurnitureKind.Sphere, Name = "球体", W = 0.50, D = 0.50, H = 0.50 },
                new GalleryItem { Kind = FurnitureKind.Disc, Name = "圆盘", W = 0.60, D = 0.60, H = 0.06 },
            }
        },
    };

    /// <summary>2D 平面图上的展品底色：木作、软装、白色家电、屏幕各有一套，缩略图不至于糊成一片。</summary>
    private static SKColor GalleryTone(FurnitureKind kind) => kind switch
    {
        FurnitureKind.Bed or FurnitureKind.Sofa or FurnitureKind.Rug
            or FurnitureKind.Chair or FurnitureKind.Stool => C(0x8C8F86),
        FurnitureKind.Tv or FurnitureKind.Monitor => C(0x1A1D22),
        FurnitureKind.Toilet or FurnitureKind.SquatToilet or FurnitureKind.Vanity
            or FurnitureKind.BathroomVanity or FurnitureKind.Mirror or FurnitureKind.MirrorCabinet
            or FurnitureKind.Shower or FurnitureKind.ShowerHead or FurnitureKind.WashingMachine
            or FurnitureKind.WasherDryerStack or FurnitureKind.Fridge or FurnitureKind.Dishwasher
            or FurnitureKind.CountertopDishwasher => C(0xE4E6E4),
        FurnitureKind.AirConditioner or FurnitureKind.AirConditionerFloor
            or FurnitureKind.CeilingAc or FurnitureKind.AirPurifier => C(0xE5E7E5),
        FurnitureKind.Plant => C(0x5E7D5A),
        FurnitureKind.GasWaterHeater or FurnitureKind.ElectricWaterHeater => C(0xD7D9D6),
        _ => C(0x8A6748),
    };

    private static double Round(double value) => Math.Round(value, 3);
}
