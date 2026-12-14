// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 云汀样板间，约 96㎡：三房两厅一卫，LDK 一体、南向景观阳台。
/// 这是给所有用户看的通用演示户型，和任何真实住址无关：
/// 面宽 9.4m、进深 10.2m，墙体剖切到 1.05m，阳台栏板 0.45m。
/// </summary>
public static partial class FloorPlanSamples
{
    private const double CutWall = 1.05;
    private const double Rail = 0.45;

    public static FloorPlanScene CreateShowroom()
    {
        var scene = new FloorPlanScene
        {
            Name = "云汀样板间",
            Subtitle = "96㎡ 三房两厅一卫",
            MinX = -0.9,
            MinY = -0.9,
            Width = 11.2,
            Depth = 13.2,
            WallHeight = CutWall,
            FastGlass = true
        };

        // ---------- 地面分区 ----------
        Room(scene, "master", "主卧", 0, 0, 3.8, 3.8, C(0xCBB69B), FloorPattern.Wood);
        Room(scene, "second", "次卧", 3.8, 0, 7.2, 3.8, C(0xC9B095), FloorPattern.Wood);
        Room(scene, "corridor", "", 0, 3.8, 7.2, 5.0, C(0xC6B093), FloorPattern.Wood, false);
        Room(scene, "kitchen", "厨房", 7.2, 0, 9.4, 2.8, C(0xB4C2C4), FloorPattern.Tile);
        Room(scene, "foyer", "玄关", 7.2, 2.8, 9.4, 5.0, C(0xC6B093), FloorPattern.Wood);
        Room(scene, "bath", "卫生间", 0, 5.0, 3.4, 7.2, C(0xA9B9BD), FloorPattern.Tile);
        Room(scene, "kids", "儿童房", 0, 7.2, 3.4, 10.2, C(0xCDB89A), FloorPattern.Wood);
        Room(scene, "living", "客厅", 3.4, 5.0, 7.2, 10.2, C(0xD0BA9D), FloorPattern.Wood);
        Room(scene, "dining", "餐厅", 7.2, 5.0, 9.4, 10.2, C(0xCBB396), FloorPattern.Wood);
        Room(scene, "balcony", "阳台", 3.4, 10.2, 7.2, 11.4, C(0xAFBAB8), FloorPattern.Tile);

        // ---------- 外墙 ----------
        WallX(scene, 0, 0, 9.4);                  // 北外墙
        WallY(scene, 0, 0, 10.2);                 // 西外墙
        WallY(scene, 9.4, 0, 10.2, openings: new[] // 东外墙 + 入户门
        {
            new OpeningSpec(3.3, 4.2, 0, 2.10, OpeningKind.Door, IsMainDoor: true)
        });
        WallX(scene, 10.2, 0, 3.8);               // 南外墙（儿童房一侧到客厅门垛）
        WallX(scene, 10.2, 6.8, 9.4);             // 南外墙（客厅门垛到餐厅）

        // ---------- 内墙：北侧两间卧室 ----------
        WallY(scene, 3.8, 0, 3.8);                // 主卧 / 次卧
        WallX(scene, 3.8, 0, 3.8, openings: Door(1.2, 2.1));      // 主卧南墙
        WallX(scene, 3.8, 3.8, 7.2, openings: Door(4.6, 5.5));    // 次卧南墙

        // ---------- 内墙：厨房 / 玄关 ----------
        WallX(scene, 2.8, 7.2, 9.4, openings: Door(7.5, 8.4));    // 厨房南墙
        WallY(scene, 7.2, 0, 2.8);                // 厨房 / 次卧
        WallY(scene, 7.2, 2.8, 3.8);              // 玄关 / 次卧

        // ---------- 内墙：卫生间 / 儿童房 ----------
        WallX(scene, 5.0, 0, 3.4, openings: Door(1.4, 2.2));      // 卫生间北墙
        WallY(scene, 3.4, 5.0, 7.2);              // 卫生间 / 客厅
        WallX(scene, 7.2, 0, 3.4);                // 卫生间 / 儿童房
        WallY(scene, 3.4, 7.2, 10.2, openings: Door(8.2, 9.1));   // 儿童房 / 客厅

        // ---------- 内墙：客厅 / 餐厅之间只留两段短垛 ----------
        WallY(scene, 7.2, 5.0, 5.4);
        WallY(scene, 7.2, 8.8, 10.2);

        // ---------- 阳台栏板 ----------
        WallX(scene, 11.4, 3.4, 7.2, Rail);
        WallY(scene, 3.4, 10.2, 11.4, Rail);
        WallY(scene, 7.2, 10.2, 11.4, Rail);

        // ---------- 主卧 ----------
        F(scene, FurnitureKind.Rug, 0.45, 0.55, 2.75, 2.45, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 1.05, 0.28, 1.75, 2.00, 0.55, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 0.62, 0.34, 0.36, 0.36, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.Nightstand, 2.88, 0.34, 0.36, 0.36, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.Wardrobe, 0.05, 1.55, 0.32, 1.45, 1.55, color: C(0x7A5C44));
        F(scene, FurnitureKind.Dresser, 3.46, 1.85, 0.30, 1.20, 0.86, color: C(0x8A6748), flipped: true);
        F(scene, FurnitureKind.Curtain, 1.15, 0.06, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 2.55, 0.06, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.FloorLamp, 3.45, 3.35, 0.28, 0.28, 1.45, color: C(0x2B2E33));
        F(scene, FurnitureKind.PendantLamp, 1.95, 1.65, 0.36, 0.36, 0.17, 2.25, C(0x2B2E33));

        // ---------- 次卧 ----------
        F(scene, FurnitureKind.Rug, 4.15, 0.55, 2.55, 2.30, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 4.85, 0.28, 1.50, 1.95, 0.52, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 4.42, 0.34, 0.34, 0.34, 0.48, color: C(0x8E6E50));
        F(scene, FurnitureKind.Nightstand, 6.48, 0.34, 0.34, 0.34, 0.48, color: C(0x8E6E50));
        F(scene, FurnitureKind.Wardrobe, 6.86, 1.45, 0.30, 1.30, 1.50, color: C(0x7A5C44), flipped: true);
        F(scene, FurnitureKind.Bookshelf, 3.86, 2.55, 0.28, 0.90, 1.40, color: C(0x7A5C44));
        F(scene, FurnitureKind.Curtain, 4.35, 0.06, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 6.15, 0.06, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.PendantLamp, 5.50, 1.70, 0.34, 0.34, 0.16, 2.25, C(0x2B2E33));

        // ---------- 儿童房 ----------
        F(scene, FurnitureKind.Rug, 0.35, 7.30, 2.40, 2.10, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 0.28, 7.35, 1.10, 1.85, 0.50, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 1.50, 7.38, 0.32, 0.32, 0.46, color: C(0x8E6E50));
        F(scene, FurnitureKind.Desk, 1.85, 9.48, 1.15, 0.50, 0.72, color: C(0x8A6748), flipped: true);
        F(scene, FurnitureKind.Monitor, 2.05, 9.50, 0.50, 0.05, 0.36, 0.72, C(0x1D2126), flipped: true);
        F(scene, FurnitureKind.Chair, 2.10, 9.05, 0.40, 0.40, 0.45, color: C(0x5E5F5A));
        F(scene, FurnitureKind.Bookshelf, 3.08, 7.30, 0.28, 0.80, 1.45, color: C(0x7A5C44), flipped: true);
        F(scene, FurnitureKind.Curtain, 0.45, 10.14, 0.45, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 1.75, 10.14, 0.45, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.PendantLamp, 1.70, 8.75, 0.32, 0.32, 0.16, 2.20, C(0x2B2E33));

        // ---------- 厨房 ----------
        F(scene, FurnitureKind.KitchenCounter, 8.05, 0.15, 1.20, 0.58, 0.90, color: C(0xB9B3A6));
        F(scene, FurnitureKind.KitchenCounter, 8.78, 0.80, 0.55, 1.45, 0.90, color: C(0xB9B3A6), flipped: true);
        F(scene, FurnitureKind.Fridge, 7.28, 0.15, 0.62, 0.68, 1.65, color: C(0xD7D9D6));
        F(scene, FurnitureKind.PendantLamp, 8.25, 1.25, 0.30, 0.30, 0.15, 2.20, C(0x2B2E33));

        // ---------- 玄关 ----------
        F(scene, FurnitureKind.Rug, 7.55, 3.35, 1.05, 1.15, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Dresser, 9.05, 4.38, 0.30, 0.62, 1.05, color: C(0x8A6748), flipped: true);
        F(scene, FurnitureKind.Plant, 7.28, 3.40, 0.28, 0.28, 0.75, color: C(0x5E7D5A));
        F(scene, FurnitureKind.PendantLamp, 8.15, 3.85, 0.30, 0.30, 0.15, 2.20, C(0x2B2E33));

        // ---------- 客厅 ----------
        F(scene, FurnitureKind.Rug, 4.15, 6.15, 2.55, 2.35, 0.01, color: C(0x8D7C68));
        F(scene, FurnitureKind.TvCabinet, 3.52, 6.40, 0.32, 1.75, 0.38, color: C(0x6E523C));
        F(scene, FurnitureKind.Tv, 3.55, 6.52, 0.05, 1.35, 0.55, 0.40, C(0x1A1D22));
        F(scene, FurnitureKind.Sofa, 6.02, 6.15, 0.95, 1.95, 0.78, color: C(0x8C8F86), flipped: true);
        F(scene, FurnitureKind.CoffeeTable, 4.90, 6.80, 0.55, 0.85, 0.38, color: C(0x7A5C44));
        F(scene, FurnitureKind.FloorLamp, 6.78, 8.35, 0.28, 0.28, 1.55, color: C(0x2B2E33));
        F(scene, FurnitureKind.Curtain, 4.35, 10.14, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 5.75, 10.14, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.PendantLamp, 5.20, 7.25, 0.36, 0.36, 0.17, 2.25, C(0x2B2E33));

        // ---------- 餐厅 ----------
        F(scene, FurnitureKind.Rug, 7.28, 5.28, 2.00, 2.00, 0.01, color: C(0x8B7A66));
        // 圆餐桌一张，四把餐椅跟着桌子一起出（不放椅子时只留台面）
        F(scene, FurnitureKind.RoundDiningTable, 7.60, 5.70, 1.10, 1.10, 0.74, color: C(0x8A6748));
        // 岛台放在餐厅南侧，吧凳朝餐桌，把餐厅到南墙这一段用起来
        F(scene, FurnitureKind.KitchenIsland, 7.45, 8.50, 1.50, 0.80, 0.90, color: C(0xB9B3A6), flipped: true);
        F(scene, FurnitureKind.Dresser, 9.06, 7.00, 0.30, 1.55, 0.88, color: C(0x8A6748), flipped: true);
        F(scene, FurnitureKind.TableLamp, 9.06, 7.15, 0.14, 0.14, 0.30, 0.88, C(0xC9A46A));
        F(scene, FurnitureKind.Plant, 7.35, 9.55, 0.32, 0.32, 0.80, color: C(0x5E7D5A));
        F(scene, FurnitureKind.Plant, 9.00, 9.55, 0.32, 0.32, 0.80, color: C(0x5E7D5A));
        F(scene, FurnitureKind.PendantLamp, 8.15, 6.18, 0.34, 0.34, 0.17, 2.25, C(0x2B2E33));

        // ---------- 卫生间 ----------
        F(scene, FurnitureKind.Toilet, 0.30, 5.28, 0.42, 0.55, 0.72, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Vanity, 0.06, 6.25, 0.55, 0.90, 0.82, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Mirror, 0.05, 6.42, 0.04, 0.65, 0.85, 1.15, C(0x9FC4D6));
        F(scene, FurnitureKind.Shower, 2.45, 5.12, 0.90, 0.90, 0.06, color: C(0xDDE2E2));
        F(scene, FurnitureKind.WashingMachine, 2.75, 6.55, 0.55, 0.55, 0.85, color: C(0xD7D9D6), flipped: true);
        F(scene, FurnitureKind.PendantLamp, 1.70, 6.10, 0.32, 0.32, 0.16, 2.30, C(0x2B2E33));

        // ---------- 阳台 ----------
        F(scene, FurnitureKind.Chair, 4.35, 10.75, 0.42, 0.42, 0.45, color: C(0x6F6252));
        F(scene, FurnitureKind.Chair, 5.85, 10.75, 0.42, 0.42, 0.45, color: C(0x6F6252));
        F(scene, FurnitureKind.CoffeeTable, 5.00, 10.70, 0.50, 0.40, 0.35, color: C(0x7A5C44));
        F(scene, FurnitureKind.Plant, 3.62, 10.35, 0.30, 0.30, 0.75, color: C(0x5E7D5A));
        F(scene, FurnitureKind.Plant, 6.82, 10.35, 0.30, 0.30, 0.75, color: C(0x5E7D5A));

        // ---------- 设备点位 ----------
        Device(scene, "entry_light", "玄关灯", DeviceIconKind.Light, 8.15, 3.85, 1.90, "foyer", true);
        Device(scene, "kitchen_light", "厨房灯", DeviceIconKind.Light, 8.25, 1.25, 1.90, "kitchen", false);
        Device(scene, "dining_light", "餐厅灯", DeviceIconKind.Light, 8.10, 5.90, 1.90, "dining", true);
        Device(scene, "living_light", "客厅灯", DeviceIconKind.Light, 5.30, 7.55, 1.90, "living", true);
        Device(scene, "living_ac", "客厅空调", DeviceIconKind.Ac, 3.52, 5.45, 1.25, "living", false);
        Device(scene, "living_curtain", "客厅窗帘", DeviceIconKind.Curtain, 5.30, 10.18, 1.20, "living", true);
        Device(scene, "master_light", "主卧灯", DeviceIconKind.Light, 1.95, 1.65, 1.90, "master", true);
        Device(scene, "master_ac", "主卧空调", DeviceIconKind.Ac, 3.70, 1.15, 1.25, "master", false);
        Device(scene, "master_curtain", "主卧窗帘", DeviceIconKind.Curtain, 1.90, 0.06, 1.20, "master", false);
        Device(scene, "second_light", "次卧灯", DeviceIconKind.Light, 5.50, 1.70, 1.90, "second", false);
        Device(scene, "second_curtain", "次卧窗帘", DeviceIconKind.Curtain, 5.50, 0.06, 1.20, "second", true);
        Device(scene, "kids_light", "儿童房灯", DeviceIconKind.Light, 1.70, 8.75, 1.90, "kids", true);
        Device(scene, "bath_heater", "卫生间暖风", DeviceIconKind.BathHeater, 1.70, 6.10, 1.75, "bath", false);
        Device(scene, "entry_camera", "玄关摄像头", DeviceIconKind.Camera, 9.28, 4.35, 2.00, "foyer", true);

        return scene;
    }

    /// <summary>室内门洞：0.9m 左右的净宽、2.05m 高，3D 里会带着门套和门扇一起出来。</summary>
    private static OpeningSpec[] Door(double from, double to) => new[]
    {
        new OpeningSpec(from, to, 0, 2.05, OpeningKind.Door)
    };

    private static void Room(
        FloorPlanScene scene,
        string id,
        string? name,
        double x0,
        double y0,
        double x1,
        double y1,
        SKColor color,
        FloorPattern pattern,
        bool showLabel = true)
    {
        scene.Rooms.Add(new RoomSpec(
            id,
            name ?? id,
            Rect(x0, y0, x1, y1),
            color,
            pattern,
            showLabel && name is not null));
    }

    private static void WallX(
        FloorPlanScene scene,
        double y,
        double x0,
        double x1,
        double height = CutWall,
        double thickness = 0.085,
        OpeningSpec[]? openings = null)
    {
        if (x1 - x0 > 0.004)
        {
            scene.Walls.Add(new WallSpec(true, y, x0, x1, thickness, height, WallMaterial.Glass, openings));
        }
    }

    private static void WallY(
        FloorPlanScene scene,
        double x,
        double y0,
        double y1,
        double height = CutWall,
        double thickness = 0.085,
        OpeningSpec[]? openings = null)
    {
        if (y1 - y0 > 0.004)
        {
            scene.Walls.Add(new WallSpec(false, x, y0, y1, thickness, height, WallMaterial.Glass, openings));
        }
    }

    private static void Device(
        FloorPlanScene scene,
        string id,
        string name,
        DeviceIconKind icon,
        double x,
        double y,
        double z,
        string roomId,
        bool isOn)
    {
        scene.Devices.Add(new DeviceSpec
        {
            Id = id,
            Name = name,
            Icon = icon,
            X = x,
            Y = y,
            Z = z,
            RoomId = roomId,
            IsOn = isOn
        });
    }
}
