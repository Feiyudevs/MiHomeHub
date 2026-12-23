// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>美的电器能支持到什么程度：决定走哪套读协议、能不能下发，以及界面挂不挂空调 / 家电面板。</summary>
internal enum MideaSupport
{
    /// <summary>空调协议族（0x41 查询 / 0x40 控制）：空调、商用空调，以及沿用空调协议的除湿机。</summary>
    AirConditioner,

    /// <summary>家电协议（洗衣 / 干衣 / 蒸烤箱）：开关、启动 / 暂停、状态回读。</summary>
    Appliance,

    /// <summary>冰箱协议（body_type 0x00）：只读温度 / 门 / 能耗。</summary>
    Refrigerator,

    /// <summary>燃气热水器协议（0xE3）：开关、目标水温、零冷水 / 单次零冷水 / 水量增压。</summary>
    WaterHeater,

    /// <summary>净饮设备协议（0xED：净水器 / 管线机 / 茶吧机）：开关、童锁、冲洗 / 加热保温与 TDS、滤芯回读。</summary>
    WaterPurifier,

    /// <summary>
    /// 只识别品类与中文名：协议还没接入，不连设备、不下发，也不套空调面板。
    /// 认出来是什么电器，比给一张点不动的空调卡有用。
    /// </summary>
    ReadOnly,
}

/// <summary>一条美的型号码的识别结果。型号码来自发现回包里设备名 <c>midea_XX_...</c> 的十六进制段。</summary>
internal readonly record struct MideaDeviceTypeInfo(
    int Code,
    string Category,
    string TypeName,
    string Prefix,
    MideaSupport Support);

/// <summary>
/// 美的型号码 → 品类表（对照 midea-local 的设备目录）。未列出的型号码不再默认当空调：
/// 以前所有不认识的型号码都套空调查询帧和空调面板，水器 / 烟机 / 洗碗机这类设备永远被显示成「美的空调」还点不动。
/// </summary>
internal static class MideaDeviceCatalog
{
    /// <summary>没识别出来的型号码统一用这个品类：读不了、控不了，只显示成一张通用的美的设备卡。</summary>
    public const string GenericCategory = "midea-device";

    private static readonly Dictionary<int, MideaDeviceTypeInfo> ByCode = Build();

    public static MideaDeviceTypeInfo Of(int deviceType)
    {
        if (ByCode.TryGetValue(deviceType, out var known)) return known;
        return deviceType == 0
            ? new MideaDeviceTypeInfo(0, GenericCategory, "美的设备", "美的设备", MideaSupport.ReadOnly)
            : new MideaDeviceTypeInfo(deviceType, GenericCategory, $"设备 0x{deviceType:X2}",
                $"美的设备 0x{deviceType:X2}", MideaSupport.ReadOnly);
    }

    /// <summary>这台设备是不是只识别品类（没有读数、没有控件）。</summary>
    public static bool IsIdentificationOnly(int deviceType) => Of(deviceType).Support == MideaSupport.ReadOnly;

    private static Dictionary<int, MideaDeviceTypeInfo> Build()
    {
        var map = new Dictionary<int, MideaDeviceTypeInfo>();

        void Add(int code, string category, string typeName, MideaSupport support)
            => map[code] = new MideaDeviceTypeInfo(code, category, typeName, $"美的{typeName}", support);

        // 已接入协议：空调族 + 三大家电 + 冰箱
        Add(0xAC, "air-conditioner", "空调", MideaSupport.AirConditioner);
        Add(0xCC, "air-conditioner", "商用空调", MideaSupport.AirConditioner);
        // 除湿机（A1）与空调共用 0x41 查询 / 0x40 控制报文，沿用空调协议的读写
        Add(0xA1, "air-conditioner", "除湿机", MideaSupport.AirConditioner);
        Add(0xDB, "washer", "洗衣机", MideaSupport.Appliance);
        // 复式 / 多筒洗衣机（如美的可爱多三筒 MD11DDEX）：同样是洗衣机大类，协议走桶类型 + TLV
        Add(0xD9, "washer", "复式洗衣机", MideaSupport.Appliance);
        Add(0xDC, "dryer", "干衣机", MideaSupport.Appliance);
        Add(0xBF, "oven", "蒸烤箱", MideaSupport.Appliance);
        Add(0xCA, "refrigerator", "冰箱", MideaSupport.Refrigerator);
        Add(0xE3, "water-heater", "燃气热水器", MideaSupport.WaterHeater);

        // 只识别品类：以下型号码都能在发现阶段认出是什么电器，但协议还没接入，只展示名称与品类图
        Add(0x13, "lamp", "智能灯", MideaSupport.ReadOnly);
        Add(0x26, "bathroom-heater", "浴霸", MideaSupport.ReadOnly);
        Add(0x34, "dishwasher", "洗碗机", MideaSupport.ReadOnly);
        Add(0x40, "kitchen-cooler", "凉霸", MideaSupport.ReadOnly);
        Add(0xAD, "air-detector", "空气检测仪", MideaSupport.ReadOnly);
        Add(0xB0, "microwave", "微波炉", MideaSupport.ReadOnly);
        Add(0xB1, "steam-oven", "电蒸箱", MideaSupport.ReadOnly);
        Add(0xB3, "steam-oven", "嵌入式蒸烤箱", MideaSupport.ReadOnly);
        Add(0xB4, "counter-oven", "电烤箱", MideaSupport.ReadOnly);
        Add(0xB6, "range-hood", "抽油烟机", MideaSupport.ReadOnly);
        Add(0xB8, "robot-vacuum", "扫地机器人", MideaSupport.ReadOnly);
        Add(0xC2, "smart-toilet", "智能马桶", MideaSupport.ReadOnly);
        Add(0xC3, "boiler", "壁挂炉", MideaSupport.ReadOnly);
        Add(0xCD, "heat-pump", "空气能热水器", MideaSupport.ReadOnly);
        Add(0xCE, "air-purifier", "空气净化器", MideaSupport.ReadOnly);
        Add(0xCF, "heat-pump", "热泵采暖机", MideaSupport.ReadOnly);
        Add(0xDA, "top-washer", "波轮洗衣机", MideaSupport.ReadOnly);
        Add(0xE1, "dishwasher", "洗碗机", MideaSupport.ReadOnly);
        Add(0xE2, "water-heater", "电热水器", MideaSupport.ReadOnly);
        Add(0xE6, "water-heater", "燃气壁挂炉", MideaSupport.ReadOnly);
        Add(0xE8, "water-heater", "电热水器", MideaSupport.ReadOnly);
        Add(0xEA, "counter-oven", "电烤箱", MideaSupport.ReadOnly);
        Add(0xEC, "pressure-cooker", "电压力锅", MideaSupport.ReadOnly);
        Add(0xED, "water-purifier", "净水器", MideaSupport.WaterPurifier);
        Add(0xFA, "air-circulator", "电风扇", MideaSupport.ReadOnly);
        Add(0xFB, "humidifier", "加湿器", MideaSupport.ReadOnly);
        Add(0xFC, "air-purifier", "空气净化器", MideaSupport.ReadOnly);
        Add(0xFD, "humidifier", "加湿器", MideaSupport.ReadOnly);
        return map;
    }
}