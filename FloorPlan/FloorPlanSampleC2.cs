using System.Collections.Generic;
using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 紫荆国际 C2，建筑面积约 116㎡：三房两厅两卫双阳台。
/// 尺寸按图纸标注：面宽 10.6m，进深 12.1m；所有墙体剖切到 1.05m，阳台栏板 0.45m。
/// </summary>
public static partial class FloorPlanSamples
{
    private const double CutWall = 1.05;
    private const double Rail = 0.45;

    public static FloorPlanScene CreateZiJingC2()
    {
        var scene = new FloorPlanScene
        {
            Name = "紫荆国际 C2",
            Subtitle = "116㎡ 三房两厅两卫",
            MinX = -1.3,
            MinY = -1.3,
            Width = 11.9,
            Depth = 13.4,
            WallHeight = CutWall,
            FastGlass = true
        };

        // ---------- 地面分区 ----------
        Room(scene, "kitchen", "厨房", 0, 0, 3.0, 3.2, C(0xB7C3C0), FloorPattern.Tile);
        Room(scene, "dining", "餐厅", 3.0, 0, 5.9, 3.2, C(0xC8B398), FloorPattern.Wood);
        Room(scene, "foyer", "玄关", 0, 3.2, 5.9, 6.6, C(0xC3B096), FloorPattern.Wood);
        Room(scene, "hall", null, 5.9, 3.6, 6.7, 6.6, C(0xC3B096), FloorPattern.Wood);
        Room(scene, "second", "次卧", 5.9, 0, 9.3, 3.6, C(0xCBB69A), FloorPattern.Wood);
        Room(scene, "guest_bath", "次卫", 6.7, 3.6, 9.0, 5.1, C(0xA8B7BB), FloorPattern.Tile);
        Room(scene, "utility", "家政", 9.0, 3.6, 10.6, 5.1, C(0xB4BCB8), FloorPattern.Tile);
        Room(scene, "master_bath", "主卫", 7.3, 5.1, 9.2, 6.6, C(0xA8B7BB), FloorPattern.Tile);
        Room(scene, "bath_hall", null, 6.7, 5.1, 7.3, 6.6, C(0xC3B096), FloorPattern.Wood);
        Room(scene, "dressing", "衣帽间", 9.2, 5.1, 10.6, 6.6, C(0xBFAE96), FloorPattern.Wood);
        Room(scene, "master", "主卧", 7.3, 6.6, 10.6, 10.3, C(0xCAB499), FloorPattern.Wood);
        Room(scene, "study", "书房", 0, 6.6, 3.2, 10.3, C(0xC6B094), FloorPattern.Wood);
        Room(scene, "living", "客厅", 3.2, 6.6, 6.5, 10.3, C(0xCDB79A), FloorPattern.Wood);
        Room(scene, "master_hall", null, 6.5, 6.6, 7.3, 8.2, C(0xC3B096), FloorPattern.Wood);
        Room(scene, "storage", "储物", 6.5, 8.2, 7.3, 10.3, C(0xB9AA92), FloorPattern.Wood);
        Room(scene, "ac_platform", null, 6.5, 10.3, 7.3, 12.1, C(0xAEB4B4), FloorPattern.Tile, false);
        Room(scene, "top_balcony", "餐厅阳台", 3.0, -1.3, 5.9, 0, C(0xAEB9B7), FloorPattern.Tile);
        Room(scene, "left_balcony", "生活阳台", -1.3, 3.2, 0, 4.8, C(0xAEB9B7), FloorPattern.Tile);
        Room(scene, "living_balcony", "客厅阳台", 3.2, 10.3, 6.5, 12.1, C(0xB0BAB8), FloorPattern.Tile);
        Room(scene, "study_bay", null, 0, 10.3, 3.2, 11.0, C(0xC0AC93), FloorPattern.Wood, false);
        Room(scene, "master_bay", null, 7.3, 10.3, 10.6, 11.0, C(0xC0AC93), FloorPattern.Wood, false);
        Room(scene, "side_bay", null, 9.3, 0.6, 10.6, 3.2, C(0xC0AC93), FloorPattern.Wood, false);

        // ---------- 外墙 / 阳台栏板 ----------
        WallX(scene, 0, 0, 3.0);                 // 厨房北墙
        WallX(scene, 0, 3.0, 3.25);              // 餐厅阳台门垛
        WallX(scene, 0, 5.65, 5.9);
        WallX(scene, 0, 5.9, 9.3);               // 次卧北墙
        WallY(scene, 0, 0, 3.2);                 // 厨房西墙
        WallY(scene, 0, 3.2, 3.4);               // 生活阳台门垛
        WallY(scene, 0, 4.3, 4.8);               // 生活阳台通往玄关的门洞
        WallY(scene, 0, 4.8, 4.9);               // 入户门垛
        WallY(scene, 0, 5.8, 6.6);               // 玄关西墙
        WallX(scene, 3.2, 0, 0.2);               // 厨房通往生活阳台的门洞
        WallX(scene, 3.2, 1.0, 3.0);
        WallY(scene, 3.0, 0, 2.1);               // 厨房 / 餐厅半开隔断
        WallY(scene, 5.9, 0, 3.6);               // 餐厅 / 次卧
        WallX(scene, 3.6, 5.9, 6.0);             // 次卧门洞
        WallX(scene, 3.6, 6.7, 9.3);
        WallX(scene, 6.6, 0, 3.2);               // 书房北墙
        WallY(scene, 3.2, 6.6, 6.8);             // 书房 / 客厅门洞
        WallY(scene, 3.2, 7.7, 10.3);
        WallY(scene, 9.3, 0, 0.8);               // 次卧东侧飘窗洞口
        WallY(scene, 9.3, 3.0, 3.6);
        WallX(scene, 0.6, 9.3, 10.6);            // 东侧飘窗外沿
        WallY(scene, 10.6, 0.6, 3.2, 0.75);
        WallX(scene, 3.2, 9.3, 10.6, 0.75);

        WallY(scene, 6.7, 3.6, 4.2);             // 次卫
        WallY(scene, 6.7, 5.0, 5.1);
        WallX(scene, 5.1, 6.7, 9.0);
        WallY(scene, 9.0, 3.6, 4.1);             // 次卫通往家政区
        WallY(scene, 9.0, 4.8, 5.1);
        WallX(scene, 3.6, 9.3, 10.6);            // 家政区
        WallX(scene, 5.1, 9.0, 10.6);
        WallY(scene, 7.3, 5.1, 5.6);             // 主卫门洞
        WallY(scene, 7.3, 6.4, 6.6);
        WallY(scene, 9.2, 5.1, 6.6);
        WallX(scene, 6.6, 7.3, 9.4);             // 主卫 / 衣帽间 / 主卧
        WallX(scene, 6.6, 10.4, 10.6);
        WallY(scene, 7.3, 6.6, 7.0);             // 主卧门洞
        WallY(scene, 7.3, 7.9, 10.3);
        WallX(scene, 8.2, 6.5, 6.9);             // 客厅旁储物间
        WallX(scene, 8.2, 7.25, 7.3);
        WallY(scene, 6.5, 8.2, 10.3);
        WallY(scene, 10.6, 3.2, 10.3);           // 东外墙

        // 底部三个飘窗 / 客厅阳台
        WallX(scene, 10.3, 0, 0.3);
        WallX(scene, 10.3, 2.9, 3.2);
        WallX(scene, 10.3, 3.2, 3.4);
        WallX(scene, 10.3, 6.3, 6.5);
        WallX(scene, 10.3, 6.5, 7.3);
        WallX(scene, 10.3, 7.3, 7.5);
        WallX(scene, 10.3, 10.4, 10.6);
        WallX(scene, 11.0, 0, 3.2, Rail);
        WallX(scene, 11.0, 7.3, 10.6, Rail);
        WallX(scene, 12.1, 3.2, 6.5, Rail);
        WallY(scene, 0, 10.3, 11.0, Rail);
        WallY(scene, 3.2, 10.3, 12.1, Rail);
        WallY(scene, 6.5, 10.3, 12.1, Rail);
        WallY(scene, 7.3, 10.3, 11.0, Rail);
        WallY(scene, 10.6, 10.3, 11.0, Rail);

        // 顶部餐厅阳台 / 西侧生活阳台
        WallX(scene, -1.3, 3.0, 5.9, Rail);
        WallY(scene, 3.0, -1.3, 0, Rail);
        WallY(scene, 5.9, -1.3, 0, Rail);
        WallX(scene, 3.2, -1.3, 0, Rail);
        WallX(scene, 4.8, -1.3, 0, Rail);
        WallY(scene, -1.3, 3.2, 4.8, Rail);

        // ---------- 厨房 ----------
        F(scene, FurnitureKind.KitchenCounter, 0.15, 0.15, 2.55, 0.60, 0.90, color: C(0xB9B3A6));
        F(scene, FurnitureKind.KitchenCounter, 0.15, 0.75, 0.58, 1.70, 0.90, color: C(0xB9B3A6));
        F(scene, FurnitureKind.Fridge, 2.35, 2.55, 0.55, 0.58, 1.65, color: C(0xD7D9D6));
        F(scene, FurnitureKind.PendantLamp, 1.45, 1.35, 0.30, 0.30, 0.15, 2.20, C(0x2B2E33));

        // ---------- 餐厅 ----------
        F(scene, FurnitureKind.Rug, 3.65, 0.85, 1.95, 1.65, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.DiningTable, 4.15, 1.15, 1.15, 0.75, 0.74, color: C(0x8A6748));
        F(scene, FurnitureKind.Stool, 3.75, 1.22, 0.35, 0.35, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.Stool, 5.35, 1.22, 0.35, 0.35, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.Stool, 4.22, 1.98, 0.35, 0.35, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.Stool, 4.92, 1.98, 0.35, 0.35, 0.45, color: C(0x6F523A));
        F(scene, FurnitureKind.Dresser, 5.58, 0.40, 0.28, 1.45, 0.82, color: C(0x8A6748));
        F(scene, FurnitureKind.PendantLamp, 4.60, 1.55, 0.34, 0.34, 0.16, 2.25, C(0x2B2E33));
        F(scene, FurnitureKind.Curtain, 3.18, 0.06, 0.48, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 5.24, 0.06, 0.48, 0.06, 0.95, 0.10, C(0xE8DFD0));

        // ---------- 玄关 ----------
        F(scene, FurnitureKind.Rug, 0.85, 4.55, 2.20, 1.55, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Dresser, 0.15, 5.72, 0.32, 0.72, 0.95, color: C(0x8A6748));
        F(scene, FurnitureKind.Dresser, 5.55, 4.15, 0.28, 1.05, 0.82, color: C(0x8A6748));
        F(scene, FurnitureKind.PendantLamp, 3.00, 4.90, 0.32, 0.32, 0.15, 2.20, C(0x2B2E33));

        // ---------- 客厅 ----------
        F(scene, FurnitureKind.Rug, 3.55, 7.10, 2.65, 2.40, 0.01, color: C(0x8D7C68));
        F(scene, FurnitureKind.Sofa, 5.42, 7.25, 1.05, 1.95, 0.80, color: C(0x8C8F86), flipped: true);
        F(scene, FurnitureKind.CoffeeTable, 4.35, 7.85, 0.85, 0.55, 0.38, color: C(0x7A5C44));
        F(scene, FurnitureKind.TvCabinet, 3.22, 7.30, 0.35, 1.70, 0.38, color: C(0x6E523C));
        F(scene, FurnitureKind.Tv, 3.24, 7.45, 0.05, 1.35, 0.55, 0.40, C(0x1A1D22));
        F(scene, FurnitureKind.FloorLamp, 3.40, 9.55, 0.28, 0.28, 1.55, color: C(0x2B2E33));
        F(scene, FurnitureKind.Chair, 3.80, 9.45, 0.40, 0.40, 0.45, color: C(0x6F6252));
        F(scene, FurnitureKind.PendantLamp, 4.80, 8.50, 0.36, 0.36, 0.17, 2.25, C(0x2B2E33));
        F(scene, FurnitureKind.Curtain, 3.30, 10.18, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 5.90, 10.18, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));

        // ---------- 书房 / 次卧 ----------
        F(scene, FurnitureKind.Rug, 0.35, 7.25, 2.40, 2.25, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 0.25, 8.15, 1.15, 1.85, 0.52, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 1.50, 8.20, 0.32, 0.32, 0.48, color: C(0x8E6E50));
        F(scene, FurnitureKind.Desk, 1.65, 6.78, 1.35, 0.55, 0.74, color: C(0x8A6748));
        F(scene, FurnitureKind.Monitor, 1.95, 6.83, 0.50, 0.05, 0.36, 0.74, C(0x1D2126));
        F(scene, FurnitureKind.Chair, 2.15, 7.55, 0.40, 0.40, 0.46, color: C(0x5E5F5A));
        F(scene, FurnitureKind.Bookshelf, 0.18, 6.85, 0.28, 1.15, 1.45, color: C(0x7A5C44));
        F(scene, FurnitureKind.PendantLamp, 1.55, 8.10, 0.32, 0.32, 0.16, 2.20, C(0x2B2E33));
        F(scene, FurnitureKind.Curtain, 0.12, 7.15, 0.06, 0.80, 0.95, 0.10, C(0xE8DFD0));

        F(scene, FurnitureKind.Rug, 6.60, 0.80, 2.30, 2.10, 0.01, color: C(0x8B7A66));
        F(scene, FurnitureKind.Bed, 7.15, 0.50, 1.55, 1.95, 0.52, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 6.72, 0.52, 0.32, 0.32, 0.48, color: C(0x8E6E50));
        F(scene, FurnitureKind.Nightstand, 8.78, 0.52, 0.32, 0.32, 0.48, color: C(0x8E6E50));
        F(scene, FurnitureKind.Dresser, 6.00, 0.30, 0.35, 1.80, 1.55, color: C(0x7A5C44));
        F(scene, FurnitureKind.Shelf, 9.38, 0.85, 1.10, 2.00, 0.42, color: C(0xD9D2C6));
        F(scene, FurnitureKind.TableLamp, 9.85, 1.15, 0.16, 0.16, 0.30, 0.42, C(0xC9A46A));
        F(scene, FurnitureKind.PendantLamp, 7.90, 1.70, 0.34, 0.34, 0.16, 2.20, C(0x2B2E33));
        F(scene, FurnitureKind.Curtain, 6.25, 0.08, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 8.80, 0.08, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));

        // ---------- 主卧 ----------
        F(scene, FurnitureKind.Rug, 7.75, 7.35, 2.50, 2.20, 0.01, color: C(0x8D7C68));
        F(scene, FurnitureKind.Bed, 8.15, 7.00, 1.80, 2.00, 0.55, color: C(0x8B6B4F));
        F(scene, FurnitureKind.Nightstand, 7.72, 7.05, 0.36, 0.36, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.Nightstand, 10.02, 7.05, 0.36, 0.36, 0.50, color: C(0x8E6E50));
        F(scene, FurnitureKind.Dresser, 7.38, 8.35, 0.35, 1.75, 1.55, color: C(0x7A5C44));
        F(scene, FurnitureKind.Shelf, 8.25, 9.25, 1.60, 0.40, 0.42, color: C(0xD9D2C6));
        F(scene, FurnitureKind.Shelf, 7.45, 10.35, 3.00, 0.55, 0.42, color: C(0xD9D2C6));
        F(scene, FurnitureKind.Curtain, 7.45, 10.28, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.Curtain, 10.00, 10.28, 0.50, 0.06, 0.95, 0.10, C(0xE8DFD0));
        F(scene, FurnitureKind.FloorLamp, 7.60, 9.90, 0.30, 0.30, 1.40, color: C(0x2B2E33));
        F(scene, FurnitureKind.PendantLamp, 8.95, 8.10, 0.38, 0.38, 0.17, 2.25, C(0x2B2E33));

        // ---------- 次卫 / 主卫 / 家政 / 衣帽间 ----------
        F(scene, FurnitureKind.Toilet, 6.85, 3.68, 0.42, 0.50, 0.72, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Vanity, 7.45, 3.68, 0.60, 0.45, 0.82, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Shower, 8.20, 3.65, 0.75, 0.85, 0.06, color: C(0xDDE2E2));
        F(scene, FurnitureKind.Mirror, 7.50, 3.66, 0.55, 0.04, 0.45, 0.95, C(0x9FC4D6));

        F(scene, FurnitureKind.Toilet, 7.42, 5.20, 0.42, 0.50, 0.72, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Vanity, 8.00, 5.18, 0.62, 0.45, 0.82, color: C(0xE4E6E4));
        F(scene, FurnitureKind.Shower, 8.55, 5.90, 0.60, 0.60, 0.06, color: C(0xDDE2E2));
        F(scene, FurnitureKind.Mirror, 8.05, 5.15, 0.55, 0.04, 0.45, 0.95, C(0x9FC4D6));

        F(scene, FurnitureKind.WashingMachine, 9.15, 3.72, 0.55, 0.55, 0.85, color: C(0xD7D9D6));
        F(scene, FurnitureKind.Dresser, 9.85, 3.70, 0.55, 0.80, 0.85, color: C(0xB9B3A6));

        F(scene, FurnitureKind.Dresser, 10.22, 5.20, 0.32, 1.15, 1.50, color: C(0x7A5C44));
        F(scene, FurnitureKind.Dresser, 9.35, 5.15, 1.00, 0.32, 1.50, color: C(0x7A5C44));

        // ---------- 储物间 ----------
        F(scene, FurnitureKind.Dresser, 6.58, 8.35, 0.60, 0.90, 1.55, color: C(0x7A5C44));
        F(scene, FurnitureKind.Shelf, 6.58, 9.42, 0.60, 0.70, 0.42, 0.60, C(0xD9D2C6));
        F(scene, FurnitureKind.Dresser, 6.55, 10.55, 0.65, 0.55, 0.65, color: C(0xB4BCB8));

        // ---------- 阳台 ----------
        F(scene, FurnitureKind.CoffeeTable, 4.45, -0.95, 0.60, 0.50, 0.36, color: C(0x7A5C44));
        F(scene, FurnitureKind.Shelf, 3.15, -1.15, 0.55, 0.45, 0.40, color: C(0xD9D2C6));

        F(scene, FurnitureKind.WashingMachine, -1.15, 3.95, 0.55, 0.55, 0.85, color: C(0xD7D9D6));
        F(scene, FurnitureKind.Dresser, -1.15, 3.35, 0.55, 0.45, 0.85, color: C(0xB9B3A6));

        F(scene, FurnitureKind.Chair, 3.60, 11.00, 0.45, 0.45, 0.45, color: C(0x6F6252));
        F(scene, FurnitureKind.Chair, 5.40, 11.00, 0.45, 0.45, 0.45, color: C(0x6F6252));
        F(scene, FurnitureKind.CoffeeTable, 4.45, 10.90, 0.55, 0.45, 0.35, color: C(0x7A5C44));
        F(scene, FurnitureKind.Shelf, 0.20, 10.35, 2.70, 0.55, 0.42, color: C(0xD9D2C6));

        // ---------- 设备点位：按本机设备清单挑选代表性的 14 个 ----------
        Device(scene, "entry_light", "玄关射灯", DeviceIconKind.Light, 3.00, 5.00, 1.85, "foyer", true);
        Device(scene, "dining_light", "餐厅吊灯", DeviceIconKind.Light, 4.60, 1.55, 1.90, "dining", true);
        Device(scene, "kitchen_light", "厨房射灯", DeviceIconKind.Light, 1.40, 1.20, 1.90, "kitchen", false);
        Device(scene, "living_light", "客厅射灯", DeviceIconKind.Light, 4.80, 8.50, 1.90, "living", true);
        Device(scene, "living_ac", "客厅空调", DeviceIconKind.Ac, 6.24, 7.00, 1.25, "living", false);
        Device(scene, "living_curtain", "客厅窗帘", DeviceIconKind.Curtain, 5.95, 10.18, 1.20, "living", true);
        Device(scene, "master_light", "主卧吸顶灯", DeviceIconKind.Light, 8.95, 8.10, 1.90, "master", true);
        Device(scene, "master_ac", "主卧空调", DeviceIconKind.Ac, 10.24, 7.25, 1.25, "master", false);
        Device(scene, "master_curtain", "主卧布帘", DeviceIconKind.Curtain, 9.80, 10.25, 1.20, "master", false);
        Device(scene, "second_light", "次卧吸顶灯", DeviceIconKind.Light, 7.90, 1.70, 1.90, "second", false);
        Device(scene, "study_light", "书房吸顶灯", DeviceIconKind.Light, 1.55, 8.10, 1.90, "study", true);
        Device(scene, "study_ac", "书房空调", DeviceIconKind.Ac, 2.95, 6.95, 1.25, "study", false);
        Device(scene, "study_camera", "摄像机", DeviceIconKind.Camera, 2.90, 7.95, 1.40, "study", true);
        Device(scene, "master_bath_heater", "主卫浴霸", DeviceIconKind.BathHeater, 8.20, 5.90, 1.70, "master_bath", false);

        return scene;
    }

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
        double thickness = 0.085)
    {
        if (x1 - x0 > 0.004)
        {
            scene.Walls.Add(new WallSpec(true, y, x0, x1, thickness, height, WallMaterial.Glass));
        }
    }

    private static void WallY(
        FloorPlanScene scene,
        double x,
        double y0,
        double y1,
        double height = CutWall,
        double thickness = 0.085)
    {
        if (y1 - y0 > 0.004)
        {
            scene.Walls.Add(new WallSpec(false, x, y0, y1, thickness, height, WallMaterial.Glass));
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
