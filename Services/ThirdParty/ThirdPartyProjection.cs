// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services.Plugins;
using MiHomeHub.Services.ThirdParty.Roborock;
using MiHomeHub.Services.ThirdParty.Tuya;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方设备 → 伪 <see cref="MijiaDevice"/> 的投影：列表、卡片、抽屉、场景全部复用现有实现。
/// <para>
/// 借用的是<b>语义</b>而不是米家身份：did 带品牌前缀，spec_type 只是让 IconKey / IsAc 走同一条判断，
/// 控制参数在本地注入，绝不去云端问规格（did 不在账号里，问也问不到）。
/// </para>
/// <para>
/// 这里的 siid/piid 是本地约定，<see cref="ThirdPartyHub"/> 靠它们把米家语义翻译回品牌命令，
/// 改动必须两边一起改——测试见 <c>ThirdPartyProjectionTests</c>。
/// </para>
/// <para>
/// 模式与风速的取值就是<b>品牌原始码</b>，各品牌面板各自列选项，不做跨品牌归一化：
/// 归一化会让「读回来的值」和「下发的值」多一层可能出错的翻译。
/// </para>
/// </summary>
internal static class ThirdPartyProjection
{
    /// <summary>
    /// 第三方设备的默认房间名：投影不挂在「未分配房间」里，而是自成一段，
    /// 首页按房间分组时会单独出现「第三方」一组；侧栏的房间清单不收录这个伪房间。
    /// </summary>
    public const string ThirdPartyRoomName = "第三方";

    /// <summary>伪设备的 spec_type：借用米家空调大类，让 IconKey = "ac"。</summary>
    public const string GreeAcSpecType = "urn:miot-spec-v2:device:air-conditioner:0000A0B6:gree:1";

    public const string MideaAcSpecType = "urn:miot-spec-v2:device:air-conditioner:0000A0B6:midea:1";

    /// <summary>海尔空调：同样借米家空调大类，控制模型由本地注入（Haier 原始码）。</summary>
    public const string HaierAcSpecType = "urn:miot-spec-v2:device:air-conditioner:0000A0B6:haier:1";

    /// <summary>家电借用米家同品类大类：IconKey 与抽屉面板按大类分流，不再套空调语义。</summary>
    public const string MideaWasherSpecType = "urn:miot-spec-v2:device:washer:0000A034:midea:1";

    public const string MideaDryerSpecType = "urn:miot-spec-v2:device:dryer:0000A02C:midea:1";

    public const string MideaOvenSpecType = "urn:miot-spec-v2:device:oven:0000A02B:midea:1";

    /// <summary>冰箱：借用米家 refrigerator 大类（0xCA 型号码），抽屉只出只读状态，不套空调面板。</summary>
    public const string MideaFridgeSpecType = "urn:miot-spec-v2:device:refrigerator:0000A00B:midea:1";

    /// <summary>扫地机：借用米家 vacuum 大类，卡片与抽屉按「扫地机」分流，不套空调 / 家电面板。</summary>
    public const string RoborockVacuumSpecType = "urn:miot-spec-v2:device:vacuum:0000A006:roborock:1";

    /// <summary>洗地机：借用米家 mopping-machine 大类，卡片按「洗地机」配图，抽屉只出状态卡，不套扫地机面板。</summary>
    public const string RoborockFloorWasherSpecType = "urn:miot-spec-v2:device:mopping-machine:0000A064:roborock:1";

    /// <summary>
    /// 涂鸦：没有 spec_type，规格是本地按功能点表合成的（见 <c>TuyaSpecBuilder</c>）。
    /// 这里只借米家的大类 id 让图标与面板分流走对分支。
    /// </summary>
    public const string TuyaLightSpecType = "urn:miot-spec-v2:device:light:0000A001:tuya:1";
    public const string TuyaSwitchSpecType = "urn:miot-spec-v2:device:switch:0000A003:tuya:1";
    public const string TuyaOutletSpecType = "urn:miot-spec-v2:device:outlet:0000A00A:tuya:1";
    public const string TuyaAcSpecType = "urn:miot-spec-v2:device:air-conditioner:0000A0B6:tuya:1";
    public const string TuyaPurifierSpecType = "urn:miot-spec-v2:device:air-purifier:0000A007:tuya:1";
    public const string TuyaFanSpecType = "urn:miot-spec-v2:device:fan:0000A005:tuya:1";
    public const string TuyaFeederSpecType = "urn:miot-spec-v2:device:pet-feeder:0000A03E:tuya:1";

    // 米家语义下的键位（与本地注入的 AcSchema 一致）
    public const int PowerSiid = 2;
    public const int PowerPiid = 1;
    public const int ModeSiid = 2;
    public const int ModePiid = 2;
    public const int TempSiid = 2;
    public const int TempPiid = 4;
    public const int FanSiid = 3;
    public const int FanPiid = 2;

    /// <summary>扫地机电量：借用米家 vacuum 的 battery 服务键，轮询靠它触发一次 get_status。</summary>
    public const int VacuumBatterySiid = 3;
    public const int VacuumBatteryPiid = 1;

    public static MijiaDevice Create(ThirdPartyDevice device, string homeId)
    {
        var isMidea = string.Equals(device.Brand, "midea", System.StringComparison.OrdinalIgnoreCase);
        var isRoborock = string.Equals(device.Brand, "roborock", System.StringComparison.OrdinalIgnoreCase);
        var isTuya = string.Equals(device.Brand, "tuya", System.StringComparison.OrdinalIgnoreCase);
        var isHaier = string.Equals(device.Brand, "haier", System.StringComparison.OrdinalIgnoreCase);
        // 社区插件品牌：manifest 里声明的中文名；内置品牌返回 null
        var pluginName = PluginRuntime.DisplayNameOf(device.Brand);
        var isPlugin = pluginName is not null;
        // 格力 / 早期设备沿用短品类码 ac：统一成 air-conditioner，后面所有分流（空调面板 / 伪 spec_type）只认一种写法
        var category = NormalizeCategory(device.Category);
        var isAc = category == "air-conditioner";
        var fallback = category switch
        {
            "washer" => "美的洗衣机",
            "dryer" => "美的干衣机",
            "oven" => "美的蒸烤箱",
            "refrigerator" => "美的冰箱",
            "vacuum" => "石头扫地机",
            "mopping-machine" => "石头洗地机",
            "washing-machine" => isRoborock ? "石头洗衣机" : isTuya ? "涂鸦洗衣机" : "洗衣机",
            "mower" => "石头割草机",
            _ => isPlugin
                ? (string.IsNullOrWhiteSpace(device.TypeName)
                    ? (isAc ? $"{pluginName}空调" : $"{pluginName}设备")
                    : device.TypeName)
                : isMidea
                ? (string.IsNullOrWhiteSpace(device.Model) ? "美的设备" : $"美的{device.Model}")
                : isTuya
                    ? $"涂鸦{(string.IsNullOrWhiteSpace(device.TypeName) ? TuyaDeviceCatalog.TypeNameOf(category) : device.TypeName)}"
                    : isRoborock
                        ? RoborockCategories.DisplayNameOf(category)
                        : isHaier
                            ? (isAc
                                ? "海尔空调"
                                : string.IsNullOrWhiteSpace(device.TypeName)
                                    ? "海尔设备"
                                    : device.TypeName.StartsWith("海尔", System.StringComparison.Ordinal)
                                        ? device.TypeName
                                        : $"海尔{device.TypeName}")
                            : "格力空调",
        };
        var name = string.IsNullOrWhiteSpace(device.Name) ? fallback : device.Name.Trim();
        var modelPrefix = isPlugin
            ? device.Brand.ToLowerInvariant()
            : isMidea ? "midea" : isRoborock ? "roborock" : isTuya ? "tuya" : isHaier ? "haier" : "gree";
        // 涂鸦的 Model 在 Provider 里已经带了 tuya. 前缀，这里不能再叠一层
        var model = string.IsNullOrWhiteSpace(device.Model)
            ? $"{modelPrefix}.{category}"
            : isTuya || device.Model.StartsWith(modelPrefix + ".", System.StringComparison.OrdinalIgnoreCase)
                ? device.Model
                : $"{modelPrefix}.{device.Model}";
        var dev = new MijiaDevice
        {
            Did = device.Did,
            Name = name,
            CloudName = name,
            ThirdPartyBrand = BrandLabel(device.Brand),
            // 型号带品牌前缀：图标服务按型号取图时查不到就走矢量图标，不会误用米家的产品图
            Model = model,
            SpecType = category switch
            {
                // 海尔非空调不套美的规格：走自己的伪 spec_type，面板由数字模型合成规格提供
                "washer" when !isHaier => MideaWasherSpecType,
                "dryer" when !isHaier => MideaDryerSpecType,
                "oven" when !isHaier => MideaOvenSpecType,
                "refrigerator" when !isHaier => MideaFridgeSpecType,
                "vacuum" => RoborockVacuumSpecType,
                "mopping-machine" => RoborockFloorWasherSpecType,
                "light" when isTuya => TuyaLightSpecType,
                "outlet" when isTuya => TuyaOutletSpecType,
                "air-purifier" when isTuya => TuyaPurifierSpecType,
                "fan" when isTuya => TuyaFanSpecType,
                "feeder" when isTuya => TuyaFeederSpecType,
                "switch" when isTuya => TuyaSwitchSpecType,
                "air-conditioner" => isPlugin
                    ? $"urn:miot-spec-v2:device:{category}:0000A000:{modelPrefix}:1"
                    : isMidea ? MideaAcSpecType : isTuya ? TuyaAcSpecType : isHaier ? HaierAcSpecType : GreeAcSpecType,
                // 海尔暂未接入的非空调品类：只借同名大类识别，不套空调面板
                _ when isPlugin => $"urn:miot-spec-v2:device:{category}:0000A000:{modelPrefix}:1",
                _ when isHaier => $"urn:miot-spec-v2:device:{category}:0000A000:haier:1",
                // 其余美的品类（热水器 / 烟机 / 洗碗机 / 扫地机…）：伪 spec_type 只借大类分流图标与面板，
                // 不能落到空调上——以前不认识的型号码全按空调投影，挂出整块点不动的空调面板
                _ when isMidea => $"urn:miot-spec-v2:device:{category}:0000A000:midea:1",
                // 涂鸦未做专用面板的品类：伪 spec_type 借同名大类配图与图标，不落到空调 / 开关上
                _ when isTuya => TuyaSpecBuilder.SpecTypeOf(category),
                // 石头只识别品类的设备（洗衣机 / 割草机等）：同样借同名大类，不套扫地机面板
                _ when isRoborock => $"urn:miot-spec-v2:device:{category}:0000A000:roborock:1",
                _ => GreeAcSpecType,
            },
            HomeId = homeId,
            IsOnline = true,
            RoomName = ThirdPartyRoomName,
        };
        dev.ApplyLegacyDefaults();
        // 美的燃气热水器（仅 0xE3）：抽屉走通用电源卡（siid=2 / piid=1 的整机开关映射）+ 自带调温面板；
        // 电热水器 / 壁挂炉仍未接协议，不在这里给假开关
        if (isMidea && category == "water-heater" && device.TypeName == "燃气热水器")
        {
            dev.HasPower = true;
            dev.PowerSiid = 2;
            dev.PowerPiid = 1;
        }
        // 品类图随包内置、按品类常驻内存缓存：建投影时就铺上，本机缓存出来的卡片第一帧就有图，
        // 不用等扫描回来或 LoadThirdPartyIconsAsync；开关要等规格解出通道数再按路数选图，留给那边补
        if (!string.Equals(category, "switch", System.StringComparison.OrdinalIgnoreCase))
            dev.Icon = ThirdPartyCategoryArt.Get(category);
        // 空调面板只在空调上注入；涂鸦的模式 / 温度 / 风速键位来自功能点表，由 Hub 随后按布局挂上
        if (isAc && !isTuya) dev.AcSchema = BuildAcSchema(device.Brand);
        // 扫地机 / 洗地机压根没有米家规格，电量项由投影自己挂一条，轮询回读后卡片 / 抽屉即可显示
        if (category is "vacuum" or "mopping-machine")
        {
            dev.Consumables.Add(new ConsumableState
            {
                Siid = VacuumBatterySiid,
                Piid = VacuumBatteryPiid,
                Desc = "电量",
                IsBattery = true,
            });
            dev.RefreshConsumableFlags();
        }
        return dev;
    }

    /// <summary>品类码归一：空与旧的短写 ac 都算 air-conditioner，其余原样返回。</summary>
    public static string NormalizeCategory(string? category) =>
        string.IsNullOrWhiteSpace(category) || category == "ac" ? "air-conditioner" : category;

    /// <summary>品牌码 → 界面上给用户看的中文品牌名（设置页清单与卡片角标同一套写法）。</summary>
    public static string BrandLabel(string? brand)
    {
        if (PluginRuntime.DisplayNameOf(brand) is { Length: > 0 } pluginName) return pluginName;
        return brand?.ToLowerInvariant() switch
        {
            "midea" => "美的",
            "roborock" => "石头",
            "tuya" => "涂鸦",
            "haier" => "海尔",
            _ => "格力",
        };
    }

    /// <summary>本地控制参数：取值与品牌码一致，写路径不需要再翻译一层。</summary>
    public static AcControlSchema BuildAcSchema(string brand = "gree")
    {
        var schema = new AcControlSchema
        {
            Valid = true,
            ModeSiid = ModeSiid,
            ModePiid = ModePiid,
            TempSiid = TempSiid,
            TempPiid = TempPiid,
            TempMin = 16,
            TempMax = 30,
            TempStep = 0.5,
            FanSiid = FanSiid,
            FanPiid = FanPiid,
        };

        if (string.Equals(brand, "midea", System.StringComparison.OrdinalIgnoreCase))
        {
            // 美的原始码：1 自动 / 2 制冷 / 3 除湿 / 4 制热 / 5 送风
            schema.Modes.Add(new AcOptionItem { Value = 2, Label = "制冷" });
            schema.Modes.Add(new AcOptionItem { Value = 4, Label = "制热" });
            schema.Modes.Add(new AcOptionItem { Value = 5, Label = "送风" });
            schema.Modes.Add(new AcOptionItem { Value = 3, Label = "除湿" });
            schema.Modes.Add(new AcOptionItem { Value = 1, Label = "自动" });

            // 风速在协议里是百分比，这里统一成 0 自动 + 五档
            schema.Fans.Add(new AcOptionItem { Value = 0, Label = "自动" });
            schema.Fans.Add(new AcOptionItem { Value = 1, Label = "静音" });
            schema.Fans.Add(new AcOptionItem { Value = 2, Label = "低风" });
            schema.Fans.Add(new AcOptionItem { Value = 3, Label = "中风" });
            schema.Fans.Add(new AcOptionItem { Value = 4, Label = "高风" });
            schema.Fans.Add(new AcOptionItem { Value = 5, Label = "强劲" });
            return schema;
        }

        if (string.Equals(brand, "haier", System.StringComparison.OrdinalIgnoreCase))
        {
            // 海尔原始码：0 自动 / 1 制冷 / 2 除湿 / 4 制热 / 6 送风
            schema.Modes.Add(new AcOptionItem { Value = 1, Label = "制冷" });
            schema.Modes.Add(new AcOptionItem { Value = 4, Label = "制热" });
            schema.Modes.Add(new AcOptionItem { Value = 2, Label = "除湿" });
            schema.Modes.Add(new AcOptionItem { Value = 6, Label = "送风" });
            schema.Modes.Add(new AcOptionItem { Value = 0, Label = "自动" });

            // 海尔风速原始码：5 自动 / 3 低风 / 2 中风 / 1 高风
            schema.Fans.Add(new AcOptionItem { Value = 5, Label = "自动" });
            schema.Fans.Add(new AcOptionItem { Value = 3, Label = "低风" });
            schema.Fans.Add(new AcOptionItem { Value = 2, Label = "中风" });
            schema.Fans.Add(new AcOptionItem { Value = 1, Label = "高风" });
            return schema;
        }

        // 格力原始码：0 自动 / 1 制冷 / 2 除湿 / 3 送风 / 4 制热
        schema.Modes.Add(new AcOptionItem { Value = 1, Label = "制冷" });
        schema.Modes.Add(new AcOptionItem { Value = 4, Label = "制热" });
        schema.Modes.Add(new AcOptionItem { Value = 2, Label = "除湿" });
        schema.Modes.Add(new AcOptionItem { Value = 3, Label = "送风" });
        schema.Modes.Add(new AcOptionItem { Value = 0, Label = "自动" });

        schema.Fans.Add(new AcOptionItem { Value = 0, Label = "自动" });
        for (var level = 1; level <= 5; level++)
            schema.Fans.Add(new AcOptionItem { Value = level, Label = $"{level} 档" });
        return schema;
    }
}
