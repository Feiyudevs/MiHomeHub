using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 家具统一配色：2.5D 与 3D 预览都按这一套出图，不再沿用户型里存的家具原色，
/// 避免同一个家在两个方案里一套偏黄、一套偏灰。木作收在浅灰米色里只留一点暖意，
/// 织物统一成冷蓝灰，家电保持冷白；电视、灯具这类本身就该是深色的不在这里指定。
/// </summary>
public static class FloorPlanFurnitureTone
{
    /// <summary>柜体、桌面、床架这类大面积木作。</summary>
    public static readonly SKColor WoodLight = new(0xCF, 0xC9, 0xBC);

    /// <summary>床头板、椅背、桌腿这类深一档的木作。</summary>
    public static readonly SKColor Wood = new(0xB7, 0xB0, 0xA3);

    /// <summary>抽屉面、柜门面板。</summary>
    public static readonly SKColor Panel = new(0xDC, 0xD6, 0xCB);

    /// <summary>沙发、椅面、凳面的织物主色。</summary>
    public static readonly SKColor Fabric = new(0xA9, 0xB5, 0xC4);

    /// <summary>更浅的织物：坐垫、靠包。</summary>
    public static readonly SKColor FabricLight = new(0xC4, 0xCD, 0xD8);

    /// <summary>床品：接近白的暖灰。</summary>
    public static readonly SKColor Bedding = new(0xE4, 0xE3, 0xE0);

    /// <summary>地毯。</summary>
    public static readonly SKColor Rug = new(0xBA, 0xC4, 0xD0);

    /// <summary>冰箱、洗衣机、马桶、淋浴房、空调这类白色家电与洁具。</summary>
    public static readonly SKColor Appliance = new(0xDF, 0xE6, 0xEC);

    /// <summary>窗帘布面。</summary>
    public static readonly SKColor Curtain = new(0xC9, 0xD4, 0xE2);

    /// <summary>花盆、花盆压边。</summary>
    public static readonly SKColor Pot = new(0xD5, 0xD1, 0xC8);

    /// <summary>这件家具在家具色板里对应的颜色；返回 null 表示沿用渲染器自己的深色 / 材质色。</summary>
    public static SKColor? For(FurnitureKind kind) => kind switch
    {
        FurnitureKind.Bed => Wood,
        FurnitureKind.Nightstand => WoodLight,
        FurnitureKind.Dresser => WoodLight,
        FurnitureKind.Wardrobe => WoodLight,
        FurnitureKind.CoffeeTable => WoodLight,
        FurnitureKind.TvCabinet => WoodLight,
        FurnitureKind.DiningTable => WoodLight,
        FurnitureKind.Desk => WoodLight,
        FurnitureKind.Bookshelf => WoodLight,
        FurnitureKind.KitchenCounter => WoodLight,
        FurnitureKind.KitchenIsland => WoodLight,
        FurnitureKind.BathroomVanity => WoodLight,
        FurnitureKind.Vanity => WoodLight,
        FurnitureKind.Shelf => WoodLight,
        FurnitureKind.Stool => Wood,
        FurnitureKind.Sofa => Fabric,
        FurnitureKind.Chair => Fabric,
        FurnitureKind.Rug => Rug,
        FurnitureKind.Fridge => Appliance,
        FurnitureKind.WashingMachine => Appliance,
        FurnitureKind.Toilet => Appliance,
        FurnitureKind.Shower => Appliance,
        FurnitureKind.AirConditioner => Appliance,
        FurnitureKind.AirConditionerFloor => Appliance,
        FurnitureKind.GasWaterHeater => Appliance,
        FurnitureKind.ElectricWaterHeater => Appliance,
        FurnitureKind.RangeHood => Appliance,
        FurnitureKind.AirPurifier => Appliance,
        FurnitureKind.Box => Appliance,
        FurnitureKind.Cylinder => Appliance,
        FurnitureKind.Sphere => Appliance,
        FurnitureKind.Disc => Appliance,
        FurnitureKind.Curtain => Curtain,
        FurnitureKind.Plant => Pot,
        _ => null,
    };
}
