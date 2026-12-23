// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services.ThirdParty.Tuya;

/// <summary>涂鸦设备识别后的支持程度。</summary>
internal enum TuyaSupport
{
    /// <summary>已接入专用面板与读写：灯 / 插座 / 开关 / 空调 / 净化器 / 风扇 / 喂食器。</summary>
    Implemented,

    /// <summary>
    /// 只识别品类与中文名：没有专用面板，功能区按设备自己的功能点表生成通用控件，
    /// 不再一律落回「开关」——以前所有没收录的涂鸦品类都被当成开关，挂一块假的开关面板。
    /// </summary>
    IdentificationOnly,
}

/// <summary>一条涂鸦品类码的识别结果。</summary>
internal readonly record struct TuyaDeviceTypeInfo(
    string Code,
    string Category,
    string TypeName,
    TuyaSupport Support);

/// <summary>
/// 涂鸦品类码（category）→ 本地品类与中文名表，对照涂鸦官方《标准指令集》「类目 code 列表」。
/// <para>
/// 已接入专用面板的 7 个大类保持原样；其余常见品类（窗帘 / 热水器 / 洗衣机 / 冰箱 / 传感器 / 门锁 …）
/// 至少能认出是什么电器、配对应品类图，并且不再被强行当成开关或空调。
/// 认不出的品类码归到通用「涂鸦设备」，同样只识别不瞎套面板。
/// </para>
/// </summary>
internal static class TuyaDeviceCatalog
{
    /// <summary>没识别出来的品类码统一用这个品类。</summary>
    public const string GenericCategory = "tuya-device";

    private static readonly Dictionary<string, TuyaDeviceTypeInfo> ByCode = Build();
    private static readonly Dictionary<string, TuyaDeviceTypeInfo> ByCategory = BuildByCategory();

    /// <summary>品类码或已归一化的品类名 → 识别结果；必须幂等（Provider 与 Build 会各归一化一次）。</summary>
    public static TuyaDeviceTypeInfo Of(string? codeOrCategory)
    {
        var key = (codeOrCategory ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return Unknown("");
        if (ByCode.TryGetValue(key, out var known)) return known;
        if (ByCategory.TryGetValue(key, out var normalized)) return normalized;
        return Unknown(key);
    }

    public static string Normalize(string? codeOrCategory) => Of(codeOrCategory).Category;

    public static string TypeNameOf(string? codeOrCategory) => Of(codeOrCategory).TypeName;

    public static bool IsImplemented(string? codeOrCategory) => Of(codeOrCategory).Support == TuyaSupport.Implemented;

    private static TuyaDeviceTypeInfo Unknown(string code) =>
        new(code, GenericCategory, "设备", TuyaSupport.IdentificationOnly);

    private static Dictionary<string, TuyaDeviceTypeInfo> BuildByCategory()
    {
        var map = new Dictionary<string, TuyaDeviceTypeInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in ByCode.Values)
            map.TryAdd(info.Category, info);
        return map;
    }

    private static Dictionary<string, TuyaDeviceTypeInfo> Build()
    {
        var map = new Dictionary<string, TuyaDeviceTypeInfo>(StringComparer.OrdinalIgnoreCase);

        void Add(string code, string category, string typeName,
            TuyaSupport support = TuyaSupport.IdentificationOnly)
            => map[code] = new TuyaDeviceTypeInfo(code, category, typeName, support);

        const TuyaSupport Ok = TuyaSupport.Implemented;

        // ===== 已接入专用面板的品类（沿用原有行为） =====
        Add("dj", "light", "灯", Ok);
        Add("dd", "light", "灯带", Ok);
        Add("xdd", "light", "吸顶灯", Ok);
        Add("fwd", "light", "氛围灯", Ok);
        Add("fwl", "light", "氛围灯", Ok);
        Add("dc", "light", "灯串", Ok);
        Add("tgq", "light", "调光器", Ok);
        Add("tyndj", "light", "太阳能灯", Ok);
        Add("gyd", "light", "感应灯", Ok);
        Add("gydj", "light", "感应灯", Ok);
        Add("xgy", "light", "感应夜灯", Ok);
        Add("mbd", "light", "面板灯", Ok);
        Add("fsd", "light", "风扇灯", Ok);
        Add("cz", "outlet", "插座", Ok);
        Add("pc", "outlet", "排插", Ok);
        Add("dgb", "outlet", "插座", Ok);
        Add("kg", "switch", "开关", Ok);
        Add("cjkg", "switch", "场景开关", Ok);
        Add("clkg", "switch", "窗帘开关", Ok);
        Add("ckqdkg", "switch", "插卡取电开关", Ok);
        Add("tgkg", "switch", "调光开关", Ok);
        Add("fskg", "switch", "风扇开关", Ok);
        Add("kt", "air-conditioner", "空调", Ok);
        Add("kj", "air-purifier", "空气净化器", Ok);
        Add("kjy", "air-purifier", "空气净化器", Ok);
        Add("kjq", "air-purifier", "空气净化器", Ok);
        Add("fs", "fan", "风扇", Ok);
        Add("fsk", "fan", "风扇", Ok);
        Add("cwwsq", "feeder", "宠物喂食器", Ok);
        Add("cww", "feeder", "宠物喂食器", Ok);
        Add("feed", "feeder", "宠物喂食器", Ok);

        // ===== 只识别品类：窗帘 / 大家电 =====
        Add("cl", "smart-curtain", "窗帘");
        Add("rs", "water-heater", "热水器");
        Add("bgl", "boiler", "壁挂炉");
        Add("qn", "heater", "取暖器");
        Add("ntq", "hvac", "暖通器");
        Add("wk", "thermostat", "温控器");
        Add("xfj", "fresh-air", "新风机");
        Add("cs", "dehumidifier", "除湿机");
        Add("jsq", "humidifier", "加湿器");
        Add("js", "water-purifier", "净水器");
        Add("xy", "washing-machine", "洗衣机");
        Add("bx", "fridge", "冰箱");
        Add("yb", "bathroom-heater", "浴霸");
        Add("yg", "bathtub", "浴缸");
        Add("sd", "robot-vacuum", "扫地机器人");
        Add("lyj", "airer", "晾衣架");
        Add("mjj", "towel-rack", "毛巾架");
        Add("dr", "electric-blanket", "电热毯");
        Add("dbl", "fireplace", "电壁炉");
        Add("ds", "tv", "电视");
        Add("tyy", "projector", "投影仪");
        Add("sz", "plant-grower", "植物生长机");
        Add("sf", "sofa", "沙发");
        Add("amy", "massage-chair", "按摩椅");
        Add("liliao", "therapy-device", "理疗产品");

        // ===== 只识别品类：厨房小电 =====
        Add("bh", "electric-kettle", "智能电茶壶");
        Add("kfj", "coffee-machine", "咖啡机");
        Add("mb", "bread-maker", "面包机");
        Add("kqzg", "air-fryer", "空气炸锅");
        Add("dcl", "induction-cooker", "电磁炉");
        Add("mzj", "slow-cooker", "慢煮机");
        Add("cn", "formula-maker", "冲奶器");
        Add("tnq", "formula-warmer", "智能调奶器");
        Add("nnq", "bottle-warmer", "暖奶器");
        Add("mg", "rice-bucket", "米柜");
        Add("znfh", "lunch-box", "智能饭盒");
        Add("znyh", "pill-box", "智能药盒");

        // ===== 只识别品类：传感 / 安防 =====
        Add("wsdcg", "thermo-hygrometer", "温湿度传感器");
        Add("mcs", "door-sensor", "门窗传感器");
        Add("pir", "motion-sensor", "人体运动传感器");
        Add("hps", "motion-sensor", "人体存在传感器");
        Add("sj", "water-sensor", "水浸传感器");
        Add("zd", "vibration-sensor", "震动传感器");
        Add("ldcg", "light-sensor", "亮度传感器");
        Add("ylcg", "pressure-sensor", "压力传感器");
        Add("dgnbj", "multi-sensor", "多功能传感器");
        Add("ywbj", "smoke-detector", "烟雾报警器");
        Add("rqbj", "gas-detector", "燃气报警器");
        Add("jwbj", "gas-detector", "甲烷报警器");
        Add("cobj", "co-sensor", "CO 报警器");
        Add("co2bj", "co2-sensor", "CO2 报警器");
        Add("pm2.5", "air-detector", "PM2.5 传感器");
        Add("jqbj", "formaldehyde-detector", "甲醛检测仪");
        Add("voc", "voc-sensor", "VOC 传感器");
        Add("hjjcy", "air-detector", "环境检测仪");
        Add("sos", "sos-button", "紧急按钮");
        Add("sgbj", "siren", "声光报警器");
        Add("mal", "alarm-hub", "报警主机");
        Add("sp", "ip-camera", "智能摄像机");
        Add("ms", "smart-lock", "家用门锁");
        Add("gyms", "smart-lock", "公寓门锁");
        Add("hotelms", "smart-lock", "酒店门锁");
        Add("jtmsbh", "smart-lock", "家用门锁");
        Add("jtmspro", "smart-lock", "家庭门锁 Pro");
        Add("videolock", "smart-lock", "视频锁");
        Add("photolock", "smart-lock", "音视频锁");
        Add("ms_category", "lock-accessory", "门锁配件");
        Add("mc", "door-window-controller", "门窗控制器");
        Add("mk", "door-controller", "门控");
        Add("ckmkzq", "garage-door", "车库门控制器");
        Add("dlq", "breaker", "断路器");
        Add("zndb", "smart-meter", "智能电表");
        Add("znsb", "water-meter", "智能水表");
        Add("tracker", "tracker", "定位器");
        Add("sb", "smartwatch", "手表");
        Add("tzc1", "body-scale", "体脂秤");
        Add("bxx", "safe", "保险箱");

        // ===== 只识别品类：宠物 / 环境 / 其他 =====
        Add("cwwqfsq", "pet-launcher", "宠物网球发射器");
        Add("cwtswsq", "pet-feeder", "宠物投射喂食器");
        Add("cwysj", "pet-fountain", "宠物饮水机");
        Add("msp", "cat-litter-box", "猫砂盆");
        Add("xxj", "aroma-diffuser", "香薰机");
        Add("ggq", "irrigation", "灌溉器");
        Add("ktkzq", "ac-controller", "空调控制器");
        Add("ykq", "remote", "遥控器");
        Add("ts", "jump-rope", "跳绳");
        Add("wgj", "gateway", "网关");
        return map;
    }
}