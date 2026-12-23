// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 石头云 <c>products[].category</c> 与产品型号前缀的归一：
/// 扫地机（<c>robot.vacuum.cleaner</c>）与洗地机（<c>roborock.wetdryvac</c>，A01 协议）走完全不同的链路。
/// </summary>
internal static class RoborockCategories
{
    /// <summary>扫地机品类码。</summary>
    public const string Vacuum = "robot.vacuum.cleaner";

    /// <summary>洗地机品类码（Dyad / A30 Pro 系列，A01 协议）。</summary>
    public const string WetDryVacuum = "roborock.wetdryvac";

    /// <summary>石头洗衣机（<c>roborock.wm</c>）：云端能认出来，但协议还没接入，只识别品类。</summary>
    public const string WashingMachine = "roborock.wm";

    /// <summary>石头割草机（<c>roborock.mower</c>）：同样只识别品类。</summary>
    public const string Mower = "roborock.mower";

    /// <summary>洗地机在投影里的品类名：借用米家 mopping-machine 大类（不是扫地机）。</summary>
    public const string FloorWasher = "mopping-machine";

    /// <summary>洗衣机 / 割草机的本地品类名：不用米家 washer 大类，避免套上需要规格的洗衣机面板。</summary>
    public const string IdentificationWashingMachine = "washing-machine";

    public const string IdentificationMower = "mower";

    /// <summary>认不出的石头品类码统一用这个品类（只识别品类，不套扫地机）。</summary>
    public const string GenericCategory = "roborock-device";

    /// <summary>是不是洗地机：优先看云端 category，缺失时按产品型号前缀 <c>roborock.wetdryvac.</c> 认。</summary>
    public static bool IsWetDryVac(string? category, string? model)
    {
        if (!string.IsNullOrWhiteSpace(category))
            return category.Contains("wetdryvac", StringComparison.OrdinalIgnoreCase);
        return model != null && model.StartsWith("roborock.wetdryvac.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>云端没给 category 时从型号反推品类码（老缓存里没有 cat 键，靠这个自愈）。</summary>
    public static string Normalize(string? category, string? model)
    {
        if (!string.IsNullOrWhiteSpace(category)) return category.Trim();
        if (model == null) return "";
        if (model.StartsWith("roborock.wetdryvac.", StringComparison.OrdinalIgnoreCase)) return WetDryVacuum;
        if (model.StartsWith("roborock.wm.", StringComparison.OrdinalIgnoreCase)) return WashingMachine;
        if (model.StartsWith("roborock.mower.", StringComparison.OrdinalIgnoreCase)) return Mower;
        if (model.StartsWith("roborock.vacuum.", StringComparison.OrdinalIgnoreCase)) return Vacuum;
        return "";
    }

    /// <summary>
    /// 品类码 → 投影品类：扫地机 / 洗地机已接协议，洗衣机 / 割草机只识别品类，不认识的显式品类码也不硬套扫地机。
    /// </summary>
    public static string Semantic(string? category, string? model)
    {
        if (IsWetDryVac(category, model)) return FloorWasher;
        var normalized = Normalize(category, model);
        if (normalized.StartsWith("roborock.wm", StringComparison.OrdinalIgnoreCase)) return IdentificationWashingMachine;
        if (normalized.StartsWith(Mower, StringComparison.OrdinalIgnoreCase)) return IdentificationMower;
        if (normalized.Length == 0 || normalized.Contains("vacuum", StringComparison.OrdinalIgnoreCase)) return "vacuum";
        return GenericCategory;
    }

    /// <summary>已接入读写协议的石头品类（扫地机 / 洗地机）；其余只识别品类、不连设备。</summary>
    public static bool IsSupported(string? category, string? model) =>
        Semantic(category, model) is "vacuum" or FloorWasher;

    /// <summary>品类 → 卡片 / 设置页兜底中文名。</summary>
    public static string DisplayNameOf(string? semantic) => semantic switch
    {
        FloorWasher => "石头洗地机",
        IdentificationWashingMachine => "石头洗衣机",
        IdentificationMower => "石头割草机",
        "vacuum" => "石头扫地机",
        _ => "石头设备",
    };

    /// <summary>具体中文品类名（用于卡片兜底名与识别提示）。</summary>
    public static string TypeNameOf(string? semantic) => semantic switch
    {
        FloorWasher => "洗地机",
        IdentificationWashingMachine => "洗衣机",
        IdentificationMower => "割草机",
        "vacuum" => "扫地机",
        _ => "设备",
    };
}