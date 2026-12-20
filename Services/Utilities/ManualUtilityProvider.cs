// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 万能兜底通道：不接任何接口，只把用户在「记录账单」里填的内容整理成同一份快照。
/// 没有它覆盖不到的城市就只能空着；有了它，任何供应商至少都能记录账单金额、到期日与缴费日期。
/// </summary>
public sealed class ManualUtilityProvider : IUtilityProvider
{
    private readonly UtilityAccountStore _accounts;
    private readonly Func<DateTimeOffset> _clock;

    public ProviderDescriptor Descriptor { get; } = new(
        "manual",
        "手动记录",
        "manual",
        new[] { UtilityKind.Electricity, UtilityKind.Water, UtilityKind.Gas, UtilityKind.Broadband, UtilityKind.Mobile },
        new[] { "*" },
        new[] { UtilityAuthMode.None },
        ProviderCapability.Balance | ProviderCapability.Arrears | ProviderCapability.Bills | ProviderCapability.PaymentHistory,
        ProviderTier.Fallback,
        "1.0");

    public ManualUtilityProvider(UtilityAccountStore accounts, Func<DateTimeOffset>? clock = null)
    {
        _accounts = accounts;
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default)
        => Task.FromResult(new ProviderSession(accountId, Descriptor.Id, UtilityAuthState.Valid,
            new Dictionary<string, string>(StringComparer.Ordinal), _clock(), null));

    public Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session, FetchScope scope,
        CancellationToken ct = default)
    {
        var now = _clock();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var data = _accounts.GetManualData(account.Id);

        var bills = data.Bills
            .OrderByDescending(b => b.Period, StringComparer.Ordinal)
            .ThenByDescending(b => b.DueDate)
            .ToList();
        if (!scope.IncludeBills) bills.Clear();

        // 欠费：用户填了按填的；没填就按「已过到期日且未缴」的账单合计，不把还没到期的账单算成欠费
        var arrears = data.Arrears;
        if (arrears is null)
        {
            var overdue = bills.Where(b => !b.IsPaid && b.DueDate is { } due && due < today).ToList();
            if (overdue.Count > 0) arrears = overdue.Sum(b => b.Amount + (b.Penalty ?? 0));
        }

        var payments = bills
            .Where(b => b.IsPaid && b.PaidOn is not null)
            .Select(b => new UtilityPayment(b.Id + ":pay", account.Id, b.PaidOn!.Value,
                b.PaidAmount ?? b.Amount, b.Period, "manual"))
            .OrderByDescending(p => p.PaidOn)
            .ToList();

        // 本期应缴：优先取最新一个尚未缴清的账期，全部缴清后取最新一期
        var current = bills.FirstOrDefault(b => !b.IsPaid) ?? bills.FirstOrDefault();
        var lastPayment = payments.FirstOrDefault();

        return Task.FromResult(new ProviderSnapshot(
            account.Id,
            Descriptor.Id,
            now,
            data.Balance,
            arrears,
            current?.Amount,
            current?.DueDate,
            lastPayment?.PaidOn,
            lastPayment?.Amount,
            Array.Empty<MeterReading>(),
            bills,
            payments,
            CurrentBillPeriod: current?.Period));
    }
}
