// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty.Ai;

/// <summary>
/// 非涂鸦品牌本地语义键位：和 <see cref="ThirdPartyHub"/> 的读写翻译一一对应，
/// 只在设备真实支持的字段范围内出现，不猜协议。
/// </summary>
public static class ThirdPartyAiFields
{
    /// <summary>空调扩展 / 读数服务（Siid=30）。</summary>
    public const int AcExtraSiid = 30;
    public const int AcEcoPiid = 1;
    public const int AcTurboPiid = 2;
    public const int AcSleepPiid = 3;
    public const int AcFollowMePiid = 5;
    public const int IndoorTempPiid = 10;
    public const int OutdoorTempPiid = 11;

    /// <summary>扫地机扩展服务（Siid=31）。</summary>
    public const int VacuumExtraSiid = 31;
    public const int VacuumWaterPiid = 1;
    public const int VacuumMopPiid = 2;
    public const int VacuumDndPiid = 3;

    /// <summary>美的家电（洗衣机 / 干衣机 / 蒸烤箱）扩展服务（Siid=32）。</summary>
    public const int ApplianceExtraSiid = 32;
    public const int ApplianceRunPiid = 1;
    public const int ApplianceStatusPiid = 2;
    public const int ApplianceRemainingPiid = 3;
    public const int ApplianceProgramPiid = 4;
    public const int ApplianceParam1Piid = 5;
    public const int ApplianceParam2Piid = 6;
    public const int ApplianceWaterLevelPiid = 7;
    public const int ApplianceDoorPiid = 8;
    public const int ApplianceCurrentTempPiid = 9;
}

/// <summary>
/// 给已有本地控制面板的品牌也准备一份真实字段表：AI 优化只围绕这些字段排布 / 命名，
/// 每个字段都有真实的读路径与下发命令（不是只做一份好看的假控件）。
/// </summary>
public static class ThirdPartyStandardAiPanels
{
    public static ThirdPartyProtocolSheet Ac(
        ThirdPartyDevice device,
        string brand,
        string brandLabel,
        AcControlSchema schema,
        bool includeIndoorTemp,
        bool includeMideaExtras,
        DeviceSnapshot? snapshot)
    {
        var sheet = BaseSheet(device, brand, brandLabel, "air-conditioner", device.TypeName is { Length: > 0 } t ? t : "空调");
        sheet.Fields.Add(Bool("power", "开关", ThirdPartyProjection.PowerSiid, ThirdPartyProjection.PowerPiid, true, snapshot?.Power));
        sheet.Fields.Add(Enum("mode", "模式", ThirdPartyProjection.ModeSiid, ThirdPartyProjection.ModePiid, true,
            schema.Modes.Select(m => m.Value.ToString(CultureInfo.InvariantCulture)), snapshot?.Mode));
        sheet.Fields.Add(new ThirdPartyFieldInfo
        {
            Key = "target-temperature",
            Name = "目标温度",
            Kind = "number",
            Readable = true,
            Writable = true,
            Siid = ThirdPartyProjection.TempSiid,
            Piid = ThirdPartyProjection.TempPiid,
            Min = schema.TempMin,
            Max = schema.TempMax,
            Step = schema.TempStep,
            Unit = "°C",
            CurrentValue = NumberText(snapshot?.TargetTemp),
        });
        sheet.Fields.Add(Enum("fan-level", "风速", ThirdPartyProjection.FanSiid, ThirdPartyProjection.FanPiid, true,
            schema.Fans.Select(f => f.Value.ToString(CultureInfo.InvariantCulture)), snapshot?.FanLevel));

        if (includeIndoorTemp)
        {
            sheet.Fields.Add(new ThirdPartyFieldInfo
            {
                Key = "indoor-temperature",
                Name = "室内温度",
                Kind = "number",
                Readable = true,
                Siid = ThirdPartyAiFields.AcExtraSiid,
                Piid = ThirdPartyAiFields.IndoorTempPiid,
                Unit = "°C",
                CurrentValue = NumberText(snapshot?.CurrentTemp),
            });
        }

        if (!includeMideaExtras) return sheet;

        var raw = snapshot?.Raw;
        sheet.Fields.Add(Bool("eco", "节能", ThirdPartyAiFields.AcExtraSiid, ThirdPartyAiFields.AcEcoPiid, true, RawBool(raw, "eco")));
        sheet.Fields.Add(Bool("turbo", "强劲", ThirdPartyAiFields.AcExtraSiid, ThirdPartyAiFields.AcTurboPiid, true, RawBool(raw, "turbo")));
        sheet.Fields.Add(Bool("sleep", "睡眠", ThirdPartyAiFields.AcExtraSiid, ThirdPartyAiFields.AcSleepPiid, true, RawBool(raw, "sleep")));
        sheet.Fields.Add(Bool("follow-me", "随身感", ThirdPartyAiFields.AcExtraSiid, ThirdPartyAiFields.AcFollowMePiid, true, RawBool(raw, "followMe")));
        sheet.Fields.Add(new ThirdPartyFieldInfo
        {
            Key = "outdoor-temperature",
            Name = "室外温度",
            Kind = "number",
            Readable = true,
            Siid = ThirdPartyAiFields.AcExtraSiid,
            Piid = ThirdPartyAiFields.OutdoorTempPiid,
            Unit = "°C",
            CurrentValue = NumberText(RawNumber(raw, "outdoor")),
        });
        return sheet;
    }

    public static ThirdPartyProtocolSheet Appliance(
        ThirdPartyDevice device,
        string brandLabel,
        DeviceSnapshot? snapshot)
    {
        var category = (device.Category ?? "").ToLowerInvariant();
        var typeName = device.TypeName is { Length: > 0 } t ? t
            : category switch { "washer" => "洗衣机", "dryer" => "干衣机", "oven" => "蒸烤箱", _ => "家电" };
        var sheet = BaseSheet(device, "midea", brandLabel, category, typeName);
        var raw = snapshot?.Raw;
        sheet.Fields.Add(Bool("power", "开关", ThirdPartyProjection.PowerSiid, ThirdPartyProjection.PowerPiid, true, snapshot?.Power));
        sheet.Fields.Add(new ThirdPartyFieldInfo
        {
            Key = "status",
            Name = "状态",
            Kind = "text",
            Readable = true,
            Siid = ThirdPartyAiFields.ApplianceExtraSiid,
            Piid = ThirdPartyAiFields.ApplianceStatusPiid,
            CurrentValue = snapshot?.Status ?? "",
        });
        sheet.Fields.Add(new ThirdPartyFieldInfo
        {
            Key = "remaining",
            Name = "剩余时间",
            Kind = "number",
            Readable = true,
            Siid = ThirdPartyAiFields.ApplianceExtraSiid,
            Piid = ThirdPartyAiFields.ApplianceRemainingPiid,
            Unit = "分钟",
            CurrentValue = NumberText(snapshot?.RemainingMinutes),
        });

        if (category is "washer" or "dryer")
        {
            sheet.Fields.Add(Bool("run", "启动 / 暂停", ThirdPartyAiFields.ApplianceExtraSiid,
                ThirdPartyAiFields.ApplianceRunPiid, true, snapshot?.Running));
            sheet.Fields.Add(WriteNumber("program", "程序", ThirdPartyAiFields.ApplianceExtraSiid,
                ThirdPartyAiFields.ApplianceProgramPiid, raw, "program"));
            if (category == "dryer")
            {
                sheet.Fields.Add(WriteNumber("intensity", "干衣强度", ThirdPartyAiFields.ApplianceExtraSiid,
                    ThirdPartyAiFields.ApplianceParam1Piid, raw, "intensity"));
                sheet.Fields.Add(WriteNumber("dryness", "干燥度", ThirdPartyAiFields.ApplianceExtraSiid,
                    ThirdPartyAiFields.ApplianceParam2Piid, raw, "dryness"));
            }
            else
            {
                sheet.Fields.Add(WriteNumber("water-temp", "水温档", ThirdPartyAiFields.ApplianceExtraSiid,
                    ThirdPartyAiFields.ApplianceParam1Piid, raw, "waterTemp"));
                sheet.Fields.Add(WriteNumber("spin", "脱水档", ThirdPartyAiFields.ApplianceExtraSiid,
                    ThirdPartyAiFields.ApplianceParam2Piid, raw, "spin"));
                sheet.Fields.Add(WriteNumber("water-level", "水位档", ThirdPartyAiFields.ApplianceExtraSiid,
                    ThirdPartyAiFields.ApplianceWaterLevelPiid, raw, "waterLevel"));
            }
            return sheet;
        }

        if (category == "oven")
        {
            sheet.Fields.Add(ReadNumber("current-temp", "腔体温度", ThirdPartyAiFields.ApplianceExtraSiid,
                ThirdPartyAiFields.ApplianceCurrentTempPiid, snapshot?.CurrentTemp, "°C"));
            sheet.Fields.Add(Bool("door", "门状态", ThirdPartyAiFields.ApplianceExtraSiid,
                ThirdPartyAiFields.ApplianceDoorPiid, false, RawBool(raw, "door")));
        }
        return sheet;
    }

    /// <summary>面板上先选、点启动时随参数块一起下发的档位（协议原始值 0–31，与试验参数卡一致）。</summary>
    private static ThirdPartyFieldInfo WriteNumber(
        string key, string name, int siid, int piid,
        IReadOnlyDictionary<string, object?>? raw, string rawKey) => new()
    {
        Key = key,
        Name = name,
        Kind = "number",
        Readable = true,
        Writable = true,
        Siid = siid,
        Piid = piid,
        Min = 0,
        Max = 31,
        Step = 1,
        PreferStepper = true,
        CurrentValue = NumberText(RawNumber(raw, rawKey)),
    };

    private static ThirdPartyFieldInfo ReadNumber(
        string key, string name, int siid, int piid,
        IReadOnlyDictionary<string, object?>? raw, string rawKey, string unit) =>
        ReadNumber(key, name, siid, piid, RawNumber(raw, rawKey), unit);

    private static ThirdPartyFieldInfo ReadNumber(
        string key, string name, int siid, int piid, double? current, string unit) => new()
    {
        Key = key,
        Name = name,
        Kind = "number",
        Readable = true,
        Siid = siid,
        Piid = piid,
        Unit = unit,
        CurrentValue = NumberText(current),
    };

    public static ThirdPartyProtocolSheet Vacuum(
        ThirdPartyDevice device,
        string brandLabel,
        VacuumCapability capability,
        DeviceSnapshot? snapshot)
    {
        var sheet = BaseSheet(device, "roborock", brandLabel, "vacuum",
            device.TypeName is { Length: > 0 } t ? t : "扫地机");
        sheet.Fields.Add(new ThirdPartyFieldInfo
        {
            Key = "battery",
            Name = "电量",
            Kind = "number",
            Readable = true,
            Siid = ThirdPartyProjection.VacuumBatterySiid,
            Piid = ThirdPartyProjection.VacuumBatteryPiid,
            Unit = "%",
            CurrentValue = NumberText(snapshot?.BatteryPercent),
        });

        var schema = VacuumControlSchema.Create(
            capability.HasFan, capability.HasWater, capability.HasMop, capability.HasDnd);
        if (capability.HasFan)
        {
            sheet.Fields.Add(Enum("fan-level", "吸力档位", ThirdPartyProjection.FanSiid, ThirdPartyProjection.FanPiid,
                true, schema.FanOptions.Select(o => Convert.ToString(o.Value, CultureInfo.InvariantCulture) ?? ""),
                snapshot?.FanLevel));
        }
        if (capability.HasWater)
        {
            sheet.Fields.Add(Enum("water-level", "水量档位", ThirdPartyAiFields.VacuumExtraSiid,
                ThirdPartyAiFields.VacuumWaterPiid, true,
                schema.WaterOptions.Select(o => Convert.ToString(o.Value, CultureInfo.InvariantCulture) ?? ""),
                snapshot?.WaterLevel));
        }
        if (capability.HasMop)
        {
            sheet.Fields.Add(Enum("mop-mode", "拖布模式", ThirdPartyAiFields.VacuumExtraSiid,
                ThirdPartyAiFields.VacuumMopPiid, true,
                schema.MopOptions.Select(o => Convert.ToString(o.Value, CultureInfo.InvariantCulture) ?? ""),
                snapshot?.MopMode));
        }
        if (capability.HasDnd)
        {
            sheet.Fields.Add(Bool("dnd", "勿扰模式", ThirdPartyAiFields.VacuumExtraSiid,
                ThirdPartyAiFields.VacuumDndPiid, true, capability.DndEnabled));
        }
        return sheet;
    }

    private static ThirdPartyProtocolSheet BaseSheet(
        ThirdPartyDevice device, string brand, string brandLabel, string category, string typeName) => new()
    {
        Brand = brand,
        BrandLabel = brandLabel,
        Category = category,
        TypeName = typeName,
        Model = !string.IsNullOrWhiteSpace(device.Model) ? device.Model
            : !string.IsNullOrWhiteSpace(device.MarketModel) ? device.MarketModel : category,
        DeviceName = device.Name,
    };

    private static ThirdPartyFieldInfo Bool(
        string key, string name, int siid, int piid, bool writable, bool? current) => new()
    {
        Key = key,
        Name = name,
        Kind = "bool",
        Readable = true,
        Writable = writable,
        Siid = siid,
        Piid = piid,
        CurrentValue = current is null ? "" : current.Value ? "true" : "false",
    };

    private static ThirdPartyFieldInfo Enum(
        string key, string name, int siid, int piid, bool writable,
        IEnumerable<string> options, int? current) => new()
    {
        Key = key,
        Name = name,
        Kind = "enum",
        Readable = true,
        Writable = writable,
        Siid = siid,
        Piid = piid,
        Options = options.Where(o => o.Length > 0).ToList(),
        CurrentValue = current?.ToString(CultureInfo.InvariantCulture) ?? "",
    };

    private static bool? RawBool(IReadOnlyDictionary<string, object?>? raw, string key) =>
        raw != null && raw.TryGetValue(key, out var value) && value is bool b ? b : null;

    private static double? RawNumber(IReadOnlyDictionary<string, object?>? raw, string key) =>
        raw != null && raw.TryGetValue(key, out var value) && value != null
            ? System.Convert.ToDouble(value, CultureInfo.InvariantCulture)
            : null;

    private static string NumberText(double? value) =>
        value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";
}