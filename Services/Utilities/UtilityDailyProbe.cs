// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 只读探针：拿本机已登录的南网账号，按月逐个回查逐日用电接口，
/// 打印每个月能拿到的天数与日期范围，用来确认南网官方最多能查到哪几个月。
/// 用法：MiHomeHub.exe --utility-daily-probe [往回查几个月，默认 18] [yyyyMM ...]
/// </summary>
internal static class UtilityDailyProbe
{
    private static readonly StringBuilder Output = new();
    private static void Emit(string line) => Output.AppendLine(line);

    public static async Task RunAsync(string[] args)
    {
        try
        {
            await RunCoreAsync(args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Emit($"probe: FATAL {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            var dir = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "probe");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "utility-daily-probe.txt"), Output.ToString(), Encoding.UTF8);
        }
        catch (IOException)
        {
            // 落盘失败时仍尝试打印到控制台
            Console.WriteLine(Output.ToString());
        }
    }

    private static async Task RunCoreAsync(string[] args)
    {
        var accounts = new UtilityAccountStore(UtilityAccountStore.DefaultPath);
        var sessions = new UtilitySessionStore(UtilitySessionStore.DefaultPath);
        var account = accounts.Accounts.FirstOrDefault(a =>
            string.Equals(a.ProviderId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            Emit($"probe: 本机没有南网账号");
            return;
        }

        var session = sessions.Get(account.Id);
        if (session is null)
        {
            Emit("probe: 本机没有南网登录态");
            return;
        }
        Emit($"probe: session state={session.State}");
        if (session.State != UtilityAuthState.Valid)
        {
            Emit($"probe: 登录态不可用（{session.Message ?? "需要重新登录"}）");
            return;
        }

        session.Credentials.TryGetValue("authToken", out var token);
        session.Credentials.TryGetValue("custNumber", out var cust);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(cust))
        {
            Emit("probe: 会话缺少 authToken / custNumber");
            return;
        }

        var client = new CsgApiClient();
        var bound = await client.QueryBoundAccountsAsync(token!, cust!).ConfigureAwait(false);
        var binding = bound.FirstOrDefault(b =>
            string.Equals(b.AccountNumber, account.AccountNo, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.CustomerId, account.AccountNo, StringComparison.OrdinalIgnoreCase));
        if (binding is null)
        {
            Emit($"probe: 绑定户号列表里找不到当前户号（共 {bound.Count} 个）");
            return;
        }

        var metering = await client.QueryMeteringPointAsync(token!, cust!, binding.AreaCode, binding.CustomerId)
            .ConfigureAwait(false);
        var point = FirstRow(metering);
        var meteringPointId = point is { } p ? JsonAccess.Text(JsonAccess.Get(p, "meteringPointId")) ?? "" : "";
        Emit($"probe: meteringPoint found={meteringPointId.Length > 0}");
        if (meteringPointId.Length == 0) return;

        try
        {
            var surplus = await client.QuerySurplusAsync(token!, cust!, binding.AreaCode, binding.CustomerId)
                .ConfigureAwait(false);
            var first = FirstRow(surplus);
            Emit($"probe: surplus keys={KeysOf(first)}");
            var yearBill = await client.QueryYearBillAsync(token!, cust!, binding.AreaCode, binding.CustomerId, DateTimeOffset.Now.Year)
                .ConfigureAwait(false);
            Emit($"probe: yearBill keys={KeysOf(yearBill)}");
            var firstBill = JsonAccess.Items(yearBill, "electricAndChargeList").FirstOrDefault();
            if (firstBill.ValueKind == System.Text.Json.JsonValueKind.Object)
                Emit($"probe: yearBill row keys={KeysOf(firstBill)}");
        }
        catch (Exception ex) when (ex is UtilityProviderException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            var msg = ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
            Emit($"probe: extra keys ERROR {ex.GetType().Name}: {msg}");
        }

        var today = DateTimeOffset.Now;
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var monthsBack = 18;
        var explicitMonths = new List<string>();
        foreach (var arg in args.SkipWhile(a => !string.Equals(a, "--utility-daily-probe", StringComparison.OrdinalIgnoreCase)).Skip(1))
        {
            if (int.TryParse(arg, out var n) && n is >= 1 and <= 60) monthsBack = n;
            else if (arg.Length == 6 && int.TryParse(arg, out _)) explicitMonths.Add(arg);
        }

        var targets = explicitMonths.Count > 0
            ? explicitMonths
            : Enumerable.Range(0, monthsBack)
                .Select(i => thisMonth.AddMonths(-i).ToString("yyyyMM", CultureInfo.InvariantCulture))
                .ToList();

        foreach (var yearMonth in targets)
        {
            foreach (var path in new[] { "charge/queryDayElectricByMPoint" })
            {
                try
                {
                    var daily = await client.QueryMonthDailyRawAsync(path, token!, cust!, binding.AreaCode,
                        binding.CustomerId, yearMonth, meteringPointId).ConfigureAwait(false);
                    var rows = JsonAccess.Items(daily, "result").ToList();
                    var dates = rows
                        .Select(r => JsonAccess.Date(JsonAccess.Get(r, "date")))
                        .Where(d => d is not null)
                        .Select(d => d!.Value)
                        .OrderBy(d => d)
                        .ToList();
                    var total = rows.Sum(r => JsonAccess.Number(JsonAccess.Get(r, "power")) ?? 0);
                    var ladder = $"ladderEle={JsonAccess.Text(JsonAccess.Get(daily, "ladderEle"))} tariff={JsonAccess.Text(JsonAccess.Get(daily, "ladderEleTariff"))} surplus={JsonAccess.Text(JsonAccess.Get(daily, "ladderEleSurplus"))}";
                    var range = dates.Count > 0 ? $"{dates[0]:yyyy-MM-dd} ~ {dates[^1]:yyyy-MM-dd}" : "无日期";
                    Emit($"probe: {yearMonth} [{path}] rows={rows.Count} range={range} total={total:0.##} {ladder}");
                    var keys = daily.ValueKind == System.Text.Json.JsonValueKind.Object
                        ? string.Join(",", daily.EnumerateObject().Select(o => o.Name))
                        : daily.ValueKind.ToString();
                    Emit($"probe:   data keys: {keys}");
                    if (rows.Count > 0 && rows[0].ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var rowKeys = string.Join(",", rows[0].EnumerateObject().Select(o => o.Name));
                        Emit($"probe:   row keys: {rowKeys}");
                    }
                    if (rows.Count == 0)
                    {
                        var raw = daily.GetRawText();
                        Emit($"probe:   empty raw: {(raw.Length > 300 ? raw[..300] : raw)}");
                    }
                }
                catch (Exception ex) when (ex is UtilityProviderException or System.Net.Http.HttpRequestException or TaskCanceledException)
                {
                    var msg = ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
                    Emit($"probe: {yearMonth} [{path}] ERROR {ex.GetType().Name}: {msg}");
                }
            }
        }
    }

    private static string KeysOf(System.Text.Json.JsonElement? element)
        => element is { ValueKind: System.Text.Json.JsonValueKind.Object } obj
            ? string.Join(",", obj.EnumerateObject().Select(o => o.Name))
            : element?.ValueKind.ToString() ?? "null";

    private static System.Text.Json.JsonElement? FirstRow(System.Text.Json.JsonElement data)
    {
        return data.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Array when data.GetArrayLength() > 0 => data[0],
            System.Text.Json.JsonValueKind.Object => data,
            _ => null,
        };
    }
}