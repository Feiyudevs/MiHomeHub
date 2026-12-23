// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty.Midea;

/// <summary>
/// 美的净饮设备（0xED）本地合成规格：把协议字段按米家语义的 siid/piid 固定下来，
/// 面板、耗材卡、读数卡与用水统计走现有通用实现，写路径由 <see cref="TryMapWrite"/> 翻回 ED 命令。
/// </summary>
internal static class MideaWaterSpec
{
    public const int ServiceSiid = 2;
    public const int FilterSiid = 3;

    /// <summary>净水器规格（0xED 通用：开关 / 童锁 / 冲洗 / TDS / 滤芯 / 累计制水）。</summary>
    public static readonly DeviceSpec PurifierSpec = BuildPurifier();

    /// <summary>茶吧机 / 管线机规格（子类型 395：开关 / 童锁 / 加热 / 保温 / 目标温度 / 当前水温）。</summary>
    public static readonly DeviceSpec TeaBarSpec = BuildTeaBar();

    public static DeviceSpec SpecFor(int subtype) =>
        subtype == MideaWaterCommand.TeaBarSubtype ? TeaBarSpec : PurifierSpec;

    public static string CapabilityText(int subtype) => subtype == MideaWaterCommand.TeaBarSubtype
        ? "支持：开关 · 童锁 · 加热 / 保温 · 目标水温 · 当前水温回读"
        : "支持：开关 · 童锁 · 冲洗 · 进出水 TDS / 滤芯寿命 / 累计制水回读";

    /// <summary>siid/piid → 写命令；不在表里说明不是可写属性，返回 false 让调用方走原有翻译。</summary>
    public static bool TryMapWrite(int siid, int piid, out ThirdPartyCommandKind kind)
    {
        kind = default;
        if (siid != ServiceSiid) return false;
        switch (piid)
        {
            case 1: kind = ThirdPartyCommandKind.Power; return true;
            case 2: kind = ThirdPartyCommandKind.WaterChildLock; return true;
            case 3: kind = ThirdPartyCommandKind.WaterWash; return true;
            case 7: kind = ThirdPartyCommandKind.WaterHeat; return true;
            case 8: kind = ThirdPartyCommandKind.WaterKeepWarm; return true;
            case 9: kind = ThirdPartyCommandKind.WaterTargetTemp; return true;
            default: return false;
        }
    }

    /// <summary>从快照原始字段取某个本地属性值；读不到返回 null（这一拍不写 map）。</summary>
    public static object? ValueOf(DeviceSnapshot snapshot, int siid, int piid)
    {
        if (siid == ServiceSiid)
        {
            switch (piid)
            {
                case 1: return snapshot.Power ?? Raw(snapshot, "power");
                case 2: return Raw(snapshot, "childLock");
                case 3: return Raw(snapshot, "wash");
                case 4: return Raw(snapshot, "inTds");
                case 5: return Raw(snapshot, "outTds");
                case 6: return Raw(snapshot, "waterConsumption");
                case 7: return Raw(snapshot, "heating");
                case 8: return Raw(snapshot, "keepWarm");
                case 9: return Raw(snapshot, "targetTemp");
                case 10: return Raw(snapshot, "currentTemp");
            }
        }
        else if (siid == FilterSiid && piid is >= 1 and <= 3)
        {
            return Raw(snapshot, $"life{piid}");
        }
        return null;
    }

    private static object? Raw(DeviceSnapshot snapshot, string key) =>
        snapshot.Raw.TryGetValue(key, out var value) ? value : null;

    private static DeviceSpec BuildPurifier()
    {
        const string service = "净水器";
        var spec = NewSpec();
        Add(spec, service, ServiceSiid, 1, "on", "电源", "bool", writable: true);
        Add(spec, service, ServiceSiid, 2, "child-lock", "童锁", "bool", writable: true);
        Add(spec, service, ServiceSiid, 3, "wash", "冲洗", "bool", writable: true);
        Add(spec, service, ServiceSiid, 4, "tds-in", "进水 TDS", "uint16", unit: "ppm");
        Add(spec, service, ServiceSiid, 5, "tds-out", "出水 TDS", "uint16", unit: "ppm");
        Add(spec, service, ServiceSiid, 6, "pure-water-output", "累计制水", "double", unit: "L");
        for (var i = 1; i <= 3; i++)
        {
            Add(spec, service, FilterSiid, i, $"filter{i}-life-level", $"滤芯 {i}", "uint8",
                unit: "%", hasRange: true, min: 0, max: 100, step: 1);
        }
        return spec;
    }

    private static DeviceSpec BuildTeaBar()
    {
        const string service = "茶吧机";
        var spec = NewSpec();
        Add(spec, service, ServiceSiid, 1, "on", "电源", "bool", writable: true);
        Add(spec, service, ServiceSiid, 2, "child-lock", "童锁", "bool", writable: true);
        Add(spec, service, ServiceSiid, 7, "heating", "加热", "bool", writable: true);
        Add(spec, service, ServiceSiid, 8, "keep-warm", "保温", "bool", writable: true);
        Add(spec, service, ServiceSiid, 9, "target-temperature", "目标水温", "uint8", writable: true,
            unit: "°C", hasRange: true, min: 40, max: 100, step: 1);
        Add(spec, service, ServiceSiid, 10, "current-temperature", "当前水温", "uint8", unit: "°C");
        return spec;
    }

    private static DeviceSpec NewSpec()
    {
        var spec = new DeviceSpec();
        spec.Services.Add("water-purifier");
        return spec;
    }

    private static void Add(
        DeviceSpec spec, string service, int siid, int piid, string name, string desc, string format,
        bool writable = false, string unit = "", bool hasRange = false,
        double min = 0, double max = 0, double step = 1)
    {
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = siid,
            Piid = piid,
            Name = name,
            Desc = desc,
            RawDesc = desc,
            ServiceName = "water-purifier",
            ServiceDesc = service,
            ServiceLabel = service,
            Format = format,
            Readable = true,
            Writable = writable,
            Unit = unit,
            HasRange = hasRange,
            Min = min,
            Max = max,
            Step = step,
        });
    }
}