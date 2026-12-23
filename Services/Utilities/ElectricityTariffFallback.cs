// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 供应商没有返回阶梯档位时的兜底：贵州电网居民「一户一表」（不满 1 千伏）三档电价来自贵州省电网销售电价表。
/// 南网年度阶梯档位接口在贵州账号上实测返回失败（sta=02），用这张标准表兜底展示各档怎么收费。
/// </summary>
public static class ElectricityTariffFallback
{
    private static readonly ElectricityTierRate[] GuizhouResidentialTiers =
    {
        new("第一档", 0, 3000, 0.4556),
        new("第二档", 3000, 4700, 0.5056),
        new("第三档", 4700, null, 0.7556),
    };

    private static readonly Regex UsageNoteRegex = new(
        @"用电量\s*(\d+(?:\.\d+)?)\s*kWh", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>南网贵州账号缺少档位表时补上三档标准；最近账单折算的电价能对上某档就标出当前档位。</summary>
    public static ElectricityTariff? ForCsgGuizhou(ElectricityTariff? tariff, string areaCodeOrAccountNo, string address)
    {
        if (tariff?.Tiers is { Count: > 0 }) return tariff;
        var isGuizhou = areaCodeOrAccountNo.StartsWith("06", StringComparison.Ordinal)
            || address.Contains("贵州", StringComparison.Ordinal);
        if (!isGuizhou) return tariff;

        var matched = tariff?.AveragePrice is { } avgPrice
            ? Array.FindIndex(GuizhouResidentialTiers,
                t => t.PricePerKwh is { } price && Math.Abs(price - avgPrice) < 0.0005)
            : -1;
        return matched >= 0
            ? new ElectricityTariff(matched + 1, GuizhouResidentialTiers[matched].PricePerKwh, null,
                tariff?.AveragePrice ?? GuizhouResidentialTiers[matched].PricePerKwh, GuizhouResidentialTiers)
            : new ElectricityTariff(null, null, null, tariff?.AveragePrice, GuizhouResidentialTiers);
    }

    /// <summary>旧缓存里没有 Tariff 时，用最近一期账单的金额 / 备注里的用电量折算电费单价。</summary>
    public static ElectricityTariff? DeriveFromBills(IReadOnlyList<UtilityBill>? bills)
    {
        if (bills is not { Count: > 0 }) return null;
        UtilityBill? latest = null;
        var latestKwh = 0d;
        foreach (var bill in bills)
        {
            if (bill.Amount <= 0 || string.IsNullOrWhiteSpace(bill.Note)) continue;
            var match = UsageNoteRegex.Match(bill.Note);
            if (!match.Success) continue;
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var kwh)
                || kwh <= 0)
                continue;
            if (latest is not null && string.CompareOrdinal(bill.Period, latest.Period) <= 0) continue;
            latest = bill;
            latestKwh = kwh;
        }
        if (latest is null || latestKwh <= 0) return null;
        return new ElectricityTariff(AveragePrice: Math.Round(latest.Amount / latestKwh, 4));
    }
}