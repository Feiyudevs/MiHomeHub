// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 演示适配器的假传输：不联网，按请求路径返回一份结构固定的账单 JSON，
/// 再交给 <see cref="ProfileUtilityProvider"/> 走完整的「声明式映射 → 快照」链路。
/// 这样演示账户、真实 profile 与测试回放共用同一段解析代码。
/// </summary>
internal sealed class DemoUtilityTransport : IUtilityJsonTransport
{
    private readonly Func<DateTimeOffset> _clock;

    public DemoUtilityTransport(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>演示用电 profile：一份同构接口的标准写法，也可以原样当新 profile 的模板。</summary>
    public const string ProfileJson = """
    {
      "id": "demo-electricity",
      "displayName": "演示 · 居民电费",
      "protocolFamily": "generic-json",
      "version": "1.0",
      "kinds": ["electricity"],
      "regions": ["*"],
      "authModes": ["sessionImport"],
      "capabilities": ["balance", "arrears", "bills", "paymentHistory"],
      "tier": "protocolFamily",
      "sessionHours": 12,
      "baseUrl": "https://demo.invalid",
      "requiredCredentials": ["token"],
      "balancePath": "/api/account?no={accountNo}",
      "billsPath": "/api/bills?no={accountNo}",
      "map": {
        "balance": "data.balance",
        "arrears": "data.arrears",
        "currentBillAmount": "data.currentBill",
        "dueDate": "data.dueDate",
        "lastPaymentDate": "data.lastPayDate",
        "lastPaymentAmount": "data.lastPayAmount",
        "bills": {
          "path": "data.bills",
          "id": "id",
          "period": "month",
          "amount": "fee",
          "dueDate": "endDate",
          "isPaid": "paid",
          "paidOn": "payTime",
          "paidAmount": "paidFee",
          "penalty": "penalty"
        }
      }
    }
    """;

    public Task<JsonElement> GetAsync(UtilityProfile profile, UtilityAccount account, ProviderSession session,
        string path, CancellationToken ct = default)
    {
        var now = _clock();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var seed = Seed(account.AccountNo);
        var currentBill = Math.Round(70 + seed % 60 + (seed % 100) / 100.0, 2);
        var balance = Math.Round(20 + seed % 120 + ((seed / 7) % 100) / 100.0, 2);

        object payload;
        if (path.StartsWith("/api/account", StringComparison.OrdinalIgnoreCase))
        {
            payload = new
            {
                code = 0,
                data = new
                {
                    balance,
                    arrears = 0.0,
                    currentBill,
                    dueDate = today.AddDays(7).ToString("yyyy-MM-dd"),
                    lastPayDate = today.AddDays(-27).ToString("yyyy-MM-dd"),
                    lastPayAmount = Math.Round(currentBill - 3.2, 2),
                },
            };
        }
        else
        {
            var thisMonth = new DateOnly(today.Year, today.Month, 1);
            var previous = thisMonth.AddMonths(-1);
            var beforePrevious = thisMonth.AddMonths(-2);

            payload = new
            {
                code = 0,
                data = new
                {
                    bills = new object[]
                    {
                        new
                        {
                            id = "demo-" + thisMonth.ToString("yyyyMM"),
                            month = thisMonth.ToString("yyyy-MM"),
                            fee = currentBill,
                            endDate = today.AddDays(7).ToString("yyyy-MM-dd"),
                            paid = false,
                            payTime = (string?)null,
                            paidFee = (double?)null,
                            penalty = 0.0,
                        },
                        new
                        {
                            id = "demo-" + previous.ToString("yyyyMM"),
                            month = previous.ToString("yyyy-MM"),
                            fee = Math.Round(currentBill - 3.2, 2),
                            endDate = today.AddDays(-23).ToString("yyyy-MM-dd"),
                            paid = true,
                            payTime = today.AddDays(-27).ToString("yyyy-MM-dd"),
                            paidFee = Math.Round(currentBill - 3.2, 2),
                            penalty = 0.0,
                        },
                        new
                        {
                            id = "demo-" + beforePrevious.ToString("yyyyMM"),
                            month = beforePrevious.ToString("yyyy-MM"),
                            fee = Math.Round(currentBill + 1.7, 2),
                            endDate = today.AddDays(-53).ToString("yyyy-MM-dd"),
                            paid = true,
                            payTime = today.AddDays(-58).ToString("yyyy-MM-dd"),
                            paidFee = Math.Round(currentBill + 1.7, 2),
                            penalty = 0.0,
                        },
                    },
                },
            };
        }

        var json = JsonSerializer.Serialize(payload);
        using var document = JsonDocument.Parse(json);
        return Task.FromResult(document.RootElement.Clone());
    }

    private static int Seed(string? text)
    {
        var value = 0;
        foreach (var ch in text ?? string.Empty) value = (value * 31 + ch) % 997;
        return Math.Abs(value);
    }
}
