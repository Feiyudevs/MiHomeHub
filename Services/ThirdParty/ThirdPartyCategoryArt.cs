// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方设备的品类图。三家品牌云端都只下发型号 / 类型、不下发产品图
/// （美居云 49 个字段实测无一图片，商城按型号取图也被风控挡死），
/// 所以第三方卡片按品类配一张通用产品图：空调 / 洗衣机 / 干衣机 / 蒸烤箱 /
/// 扫地机 / 洗地机 / 灯 / 插座 / 开关 / 净化器 / 风扇 / 喂食器。
/// <para>
/// 图一律白底照抠成透明底、统一 208×208 后随包分发，浅色深色主题都不会出现白块；
/// 品牌云端哪天真的下发逐台图片（<see cref="Models.MijiaDevice.ThirdPartyIconUrl"/>），
/// 那边优先，这里只是兜底。品类没收录的设备继续用矢量图标。
/// </para>
/// </summary>
internal static class ThirdPartyCategoryArt
{
    private const string AssetRoot = "avares://MiHomeHub/Assets/thirdparty/";

    /// <summary>品类 → 资源文件名。左侧键兼容各家 Provider 与图雅品类码的写法。</summary>
    private static readonly Dictionary<string, string> Assets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["air-conditioner"] = "ac.png",
        ["ac"] = "ac.png",
        ["washer"] = "washer.png",
        ["washing-machine"] = "washer.png",
        ["dryer"] = "dryer.png",
        ["clothes-dryer"] = "dryer.png",
        ["oven"] = "oven.png",
        ["refrigerator"] = "fridge.png",
        ["fridge"] = "fridge.png",
        ["vacuum"] = "vacuum.png",
        ["robot-vacuum"] = "vacuum.png",
        ["mopping-machine"] = "mopping-machine.png",
        ["wet-dry-vacuum"] = "mopping-machine.png",
        ["wetdryvac"] = "mopping-machine.png",
        ["floor-washer"] = "mopping-machine.png",
        ["light"] = "light.png",
        ["lamp"] = "light.png",
        ["bulb"] = "light.png",
        ["outlet"] = "outlet.png",
        ["socket"] = "outlet.png",
        ["switch"] = "switch.png",
        ["switch-1"] = "switch-1.png",
        ["switch-2"] = "switch-2.png",
        ["switch-3"] = "switch-3.png",
        ["switch-4"] = "switch-4.png",
        ["air-purifier"] = "purifier.png",
        ["purifier"] = "purifier.png",
        ["fan"] = "fan.png",
        ["air-circulator"] = "fan.png",
        ["microwave"] = "oven.png",
        ["steam-oven"] = "oven.png",
        ["counter-oven"] = "oven.png",
        ["curtain"] = "curtain.png",
        ["smart-curtain"] = "curtain.png",
        ["sensor"] = "sensor.png",
        ["thermo-hygrometer"] = "sensor.png",
        ["door-sensor"] = "sensor.png",
        ["motion-sensor"] = "sensor.png",
        ["water-sensor"] = "sensor.png",
        ["smoke-detector"] = "sensor.png",
        ["gas-detector"] = "sensor.png",
        ["air-detector"] = "sensor.png",
        ["co2-sensor"] = "sensor.png",
        ["co-sensor"] = "sensor.png",
        ["formaldehyde-detector"] = "sensor.png",
        ["voc-sensor"] = "sensor.png",
        ["multi-sensor"] = "sensor.png",
        ["light-sensor"] = "sensor.png",
        ["pressure-sensor"] = "sensor.png",
        ["vibration-sensor"] = "sensor.png",
        ["body-scale"] = "sensor.png",
        ["lock"] = "lock.png",
        ["smart-lock"] = "lock.png",
        ["camera"] = "camera.png",
        ["ip-camera"] = "camera.png",
        ["water-heater"] = "water-heater.png",
        ["rice-cooker"] = "rice-cooker.png",
        ["dishwasher"] = "dishwasher.png",
        ["humidifier"] = "humidifier.png",
        ["feeder"] = "feeder.png",
        ["pet-feeder"] = "feeder.png",
    };

    private static readonly Dictionary<string, Bitmap?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Lock = new();

    /// <summary>按品类取图；没有对应资源的品类返回 null，卡片继续用矢量图标。</summary>
    public static Bitmap? Get(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return null;
        lock (Lock)
        {
            if (Cache.TryGetValue(category, out var cached)) return cached;

            Bitmap? bitmap = null;
            if (Assets.TryGetValue(category, out var name))
            {
                try
                {
                    using var stream = AssetLoader.Open(new Uri(AssetRoot + name));
                    bitmap = new Bitmap(stream);
                }
                catch
                {
                    // 资源缺失只影响这一张图，不抛给调用方
                    bitmap = null;
                }
            }

            Cache[category] = bitmap;
            return bitmap;
        }
    }

    /// <summary>
    /// 开关按路数选图：单键 / 双键 / 三键 / 四键各一张，超过四路的取四键那张。
    /// 多键墙开的卡片本来就按通道铺格子，图对得上才一眼看出是几开。
    /// </summary>
    public static Bitmap? GetSwitch(int channels) => Get(channels switch
    {
        <= 1 => "switch-1",
        2 => "switch-2",
        3 => "switch-3",
        _ => "switch-4",
    });
}
