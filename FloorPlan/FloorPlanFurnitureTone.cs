using SkiaSharp;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 家具统一配色：3D 预览按这一套出图，不再沿用户型里存的家具原色，
/// 避免同一个家在两个方案里一套偏黄、一套偏灰。整套家具收在近中性灰里只留一丝冷调，
/// 家电保持冷白；电视、灯具这类本身就该是深色的不在这里指定。
/// </summary>
public static class FloorPlanFurnitureTone
{
    /// <summary>柜体、桌面、床架这类大面积木作。</summary>
    public static readonly SKColor WoodLight = new(0x97, 0x9D, 0xA8);

    /// <summary>床头板、椅背、桌腿这类深一档的木作。</summary>
    public static readonly SKColor Wood = new(0x86, 0x8C, 0x96);

    /// <summary>抽屉面、柜门面板。</summary>
    public static readonly SKColor Panel = new(0xA8, 0xAE, 0xB8);

    /// <summary>沙发、椅面、凳面的织物主色。</summary>
    public static readonly SKColor Fabric = new(0x7C, 0x83, 0x8E);

    /// <summary>更浅的织物：坐垫、靠包。</summary>
    public static readonly SKColor FabricLight = new(0x92, 0x98, 0xA2);

    /// <summary>床品：浅一档的灰。</summary>
    public static readonly SKColor Bedding = new(0x9D, 0xA3, 0xAD);

    /// <summary>地毯。</summary>
    public static readonly SKColor Rug = new(0x87, 0x8D, 0x96);

    /// <summary>冰箱、洗衣机、马桶、淋浴房、空调这类白色家电与洁具。</summary>
    public static readonly SKColor Appliance = new(0xDD, 0xE5, 0xEC);

    /// <summary>窗帘布面。</summary>
    public static readonly SKColor Curtain = new(0xBE, 0xC3, 0xCB);

    /// <summary>花盆、花盆压边。</summary>
    public static readonly SKColor Pot = new(0x97, 0x9D, 0xA8);

    /// <summary>这件家具在家具色板里对应的颜色；返回 null 表示沿用渲染器自己的深色 / 材质色。</summary>
    public static SKColor? For(FurnitureKind kind) => kind switch
    {
        FurnitureKind.Bed => Wood,
        FurnitureKind.Nightstand => WoodLight,
        FurnitureKind.Dresser => WoodLight,
        FurnitureKind.Wardrobe => WoodLight,
        FurnitureKind.Sideboard => WoodLight,
        FurnitureKind.ShoeCabinet => WoodLight,
        FurnitureKind.CoffeeTable => WoodLight,
        FurnitureKind.TvCabinet => WoodLight,
        FurnitureKind.DiningTable => WoodLight,
        FurnitureKind.RoundDiningTable => WoodLight,
        FurnitureKind.Desk => WoodLight,
        FurnitureKind.ComputerDesk => WoodLight,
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
