// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Services.Utilities;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 水电燃气账单管道：声明式映射、会话状态机、注册表、手动兜底与演示适配器、同步服务降级。
/// 全部离线跑（假传输 / 临时目录），只验证纯逻辑。
/// </summary>
public class UtilityPipelineTests : IDisposable
{
    private readonly string _dir;

    public UtilityPipelineTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "MiHomeHub-utility-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 临时目录清不掉留给系统清，不影响测试结论
        }
    }

    private string File(string name) => Path.Combine(_dir, name);

    // ---------- 声明式映射 ----------

    private const string WaterProfileJson = """
    {
      "id": "test-water",
      "displayName": "测试水费",
      "kinds": ["water"],
      "regions": ["4403"],
      "authModes": ["sessionImport"],
      "capabilities": ["balance", "arrears", "bills", "paymentHistory"],
      "tier": "protocolFamily",
      "sessionHours": 24,
      "baseUrl": "https://water.invalid",
      "requiredCredentials": ["cookie"],
      "balancePath": "/bill?no={accountNo}",
      "billsPath": "/list?no={accountNo}",
      "map": {
        "balance": "result.balance",
        "arrears": "result.arrears",
        "bills": {
          "path": "result.items",
          "id": "billId",
          "period": "month",
          "amount": "total",
          "dueDate": "deadline",
          "isPaid": "status",
          "paidOn": "payDate",
          "paidAmount": "payFee",
          "penalty": "lateFee"
        }
      }
    }
    """;

    private sealed class MapTransport : IUtilityJsonTransport
    {
        public int Calls;

        public Task<JsonElement> GetAsync(UtilityProfile profile, UtilityAccount account, ProviderSession session,
            string path, CancellationToken ct = default)
        {
            Calls++;
            var json = path.StartsWith("/bill", StringComparison.Ordinal)
                ? """{"result":{"balance":"88.60","arrears":0}}"""
                : """
                  {"result":{"items":[
                    {"billId":"B1","month":"2026-11","total":42.5,"deadline":"2026-12-20","status":0,"lateFee":"1.5"},
                    {"billId":"B2","month":"2026-10","total":38,"deadline":"2026-11-20","status":1,"payDate":"2026-11-18","payFee":38}
                  ]}}
                  """;
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    [Fact]
    public async Task Profile_MapsBalanceBillsPaymentsAndDerivesFields()
    {
        var clock = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var profile = UtilityProfile.Parse(WaterProfileJson);
        var transport = new MapTransport();
        var provider = new ProfileUtilityProvider(profile, transport, () => clock);

        var descriptor = provider.Descriptor;
        Assert.Equal("test-water", descriptor.Id);
        Assert.Contains(UtilityKind.Water, descriptor.Kinds);
        Assert.Contains("4403", descriptor.Regions);
        Assert.True(descriptor.Capabilities.HasFlag(ProviderCapability.Bills));
        Assert.True(descriptor.Capabilities.HasFlag(ProviderCapability.PaymentHistory));
        Assert.True(profile.Covers(UtilityKind.Water, "4403"));
        Assert.False(profile.Covers(UtilityKind.Water, "1100"));
        Assert.False(profile.Covers(UtilityKind.Electricity, "4403"));

        await Assert.ThrowsAsync<UtilityAuthException>(() =>
            provider.ConnectAsync("acc-1", AuthInput.Empty));

        var session = await provider.ConnectAsync("acc-1", AuthInput.Session(new Dictionary<string, string>
        {
            ["cookie"] = "sid=abc",
        }));
        Assert.Equal(UtilityAuthState.Valid, session.State);
        Assert.Equal(clock.AddHours(24), session.ExpiresAt);

        var account = new UtilityAccount("acc-1", "test-water", UtilityKind.Water, "家里水费", "88001", "4403");
        var snapshot = await provider.FetchAsync(account, session, new FetchScope());

        Assert.Equal(88.6, snapshot.Balance);
        Assert.Equal(0, snapshot.Arrears);
        Assert.Equal(42.5, snapshot.CurrentBillAmount);
        Assert.Equal(new DateOnly(2026, 12, 20), snapshot.DueDate);
        Assert.Equal(new DateOnly(2026, 11, 18), snapshot.LastPaymentDate);
        Assert.Equal(38, snapshot.LastPaymentAmount);

        Assert.Equal(2, snapshot.Bills.Count);
        var unpaid = snapshot.Bills.Single(b => b.Id == "B1");
        Assert.False(unpaid.IsPaid);
        Assert.Equal(1.5, unpaid.Penalty);
        Assert.Equal(new DateOnly(2026, 12, 20), unpaid.DueDate);
        var paid = snapshot.Bills.Single(b => b.Id == "B2");
        Assert.True(paid.IsPaid);
        Assert.Equal(new DateOnly(2026, 11, 18), paid.PaidOn);

        Assert.Single(snapshot.Payments);
        Assert.Equal(new DateOnly(2026, 11, 18), snapshot.Payments[0].PaidOn);
        Assert.Equal(38, snapshot.Payments[0].Amount);
        Assert.Equal(2, transport.Calls);
    }

    [Fact]
    public void Profile_RejectsIncompleteDefinition()
    {
        Assert.Throws<UtilitySchemaException>(() => UtilityProfile.Parse("""{"id":"x"}"""));
        Assert.Throws<UtilitySchemaException>(() => UtilityProfile.Parse("""{"balancePath":"/a"}"""));
        Assert.Throws<UtilitySchemaException>(() => UtilityProfile.Parse("not json"));
    }

    [Fact]
    public void JsonAccess_ReadsNestedIndexedAndCurrencyStrings()
    {
        using var doc = JsonDocument.Parse("""{"data":{"list":[{"fee":12.5},{"fee":"¥1,234.50"}]}}""");
        var root = doc.RootElement;
        Assert.Equal("¥1,234.50", JsonAccess.Text(JsonAccess.Get(root, "data.list[1].fee")));
        Assert.Equal(1234.5, JsonAccess.Number(JsonAccess.Get(root, "data.list[1].fee")));
        Assert.Equal(12.5, JsonAccess.Number(JsonAccess.Get(root, "data.list[0].fee")));
        Assert.Null(JsonAccess.Get(root, "data.list[9].fee"));
        Assert.Null(JsonAccess.Get(root, "data.missing.fee"));
        Assert.Equal(new DateOnly(2026, 12, 5), JsonAccess.Date(JsonValue("2026-12-05")));
        Assert.Equal(new DateOnly(2026, 12, 5), JsonAccess.Date(JsonValue("20261205")));
        Assert.True(JsonAccess.Boolean(JsonValue("已缴")));
        Assert.False(JsonAccess.Boolean(JsonValue("0")));
    }

    private static JsonElement? JsonValue(string raw)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw));
        return doc.RootElement.Clone();
    }

    // ---------- 会话状态机与加密落盘 ----------

    [Fact]
    public void SessionStore_DerivesExpiryStatesAndNeverStoresPlaintext()
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var path = File("sessions.json");
        var store = new UtilitySessionStore(path, () => now);

        store.Save(new ProviderSession("acc-1", "demo", UtilityAuthState.Valid,
            new Dictionary<string, string> { ["token"] = "s3cr3t-token-xyz" },
            now, now.AddHours(12)));

        Assert.Equal(UtilityAuthState.Valid, store.Get("acc-1")!.State);

        now = now.AddHours(11); // 离过期 1 小时，进入预警
        Assert.Equal(UtilityAuthState.Expiring, store.Get("acc-1")!.State);

        now = now.AddHours(2); // 已过期
        var expired = store.Get("acc-1")!;
        Assert.Equal(UtilityAuthState.NeedsReauth, expired.State);
        Assert.Contains("过期", expired.Message);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            var raw = System.IO.File.ReadAllText(path);
            Assert.DoesNotContain("s3cr3t-token-xyz", raw);

            // 换一份存储对象从同一文件读回：凭据仍在，会话有效
            var reloaded = new UtilitySessionStore(path, () => new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            var restored = reloaded.Get("acc-1")!;
            Assert.Equal(UtilityAuthState.Valid, restored.State);
            Assert.Equal("s3cr3t-token-xyz", restored.Credentials["token"]);
        }

        store.MarkNeedsReauth("acc-1", "被上游拒绝");
        var rejected = store.Get("acc-1")!;
        Assert.Equal(UtilityAuthState.NeedsReauth, rejected.State);
        Assert.Equal("被上游拒绝", rejected.Message);
        Assert.Empty(rejected.Credentials);
        Assert.True(store.Remove("acc-1"));
        Assert.Null(store.Get("acc-1"));
    }

    // ---------- 注册表 / 手动兜底 ----------

    [Fact]
    public void Registry_Default_RegistersManualAndDemoOrderedByTier()
    {
        var accounts = new UtilityAccountStore(File("accounts.json"));
        var registry = UtilityProviderRegistry.CreateDefault(accounts, () => DateTimeOffset.Now,
            Path.Combine(_dir, "no-profiles"));

        Assert.Equal("manual", registry.Find("manual")!.Descriptor.Id);
        Assert.Equal("demo-electricity", registry.Find("demo-electricity")!.Descriptor.Id);
        Assert.False(registry.TryFind("nope", out _));

        var electricity = registry.For(UtilityKind.Electricity, "3201");
        Assert.Contains(electricity, p => p.Descriptor.Id == "demo-electricity");
        Assert.Contains(electricity, p => p.Descriptor.Id == "manual");
        Assert.True(electricity.ToList().FindIndex(p => p.Descriptor.Id == "demo-electricity")
                    < electricity.ToList().FindIndex(p => p.Descriptor.Id == "manual"));

        var gas = registry.For(UtilityKind.Gas, "5101");
        Assert.Single(gas);
        Assert.Equal("manual", gas[0].Descriptor.Id);
    }

    [Fact]
    public async Task ManualProvider_RecordsBillsThroughTheFullPipeline()
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var accounts = new UtilityAccountStore(File("accounts.json"));
        var sessions = new UtilitySessionStore(File("sessions.json"), () => now);
        var cache = new UtilitySnapshotCache(File("cache.json"));
        var registry = UtilityProviderRegistry.CreateDefault(accounts, () => now, Path.Combine(_dir, "no-profiles"));
        var sync = new UtilitySyncService(accounts, sessions, registry, cache, () => now);

        var added = sync.AddAccount(new UtilityAccount("", "manual", UtilityKind.Gas, "家里燃气", "G-1001"));
        var runtime = await sync.RefreshAsync(added.Id);
        Assert.Equal(UtilityAuthState.Valid, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Manual, runtime.Quality);
        Assert.Null(runtime.Snapshot!.CurrentBillAmount);
        Assert.Empty(runtime.Snapshot!.Bills);

        // 记一笔已过到期日还没缴的账单：应缴、到期日、欠费立即体现在快照里
        var overdue = await sync.RecordManualBillAsync(added.Id, new UtilityBill(
            "", added.Id, "2026-11", 128.5, new DateOnly(2026, 11, 30), false, null, null, 0, null));
        Assert.Equal("2026-11", overdue.Period);
        Assert.NotEmpty(overdue.Id);

        runtime = sync.FindRuntime(added.Id)!;
        Assert.Equal(128.5, runtime.Snapshot!.CurrentBillAmount);
        Assert.Equal(new DateOnly(2026, 11, 30), runtime.Snapshot.DueDate);
        Assert.Equal(128.5, runtime.Snapshot.Arrears);
        Assert.Null(runtime.Snapshot.LastPaymentDate);

        // 同一账期补记缴费：更新同一期而不是多出一条，最近缴费日期出现，欠费消失
        await sync.RecordManualBillAsync(added.Id, new UtilityBill(
            "", added.Id, "2026-11", 128.5, new DateOnly(2026, 11, 30), true,
            new DateOnly(2026, 12, 15), 128.5, 0, "支付宝"));
        runtime = sync.FindRuntime(added.Id)!;
        Assert.Single(runtime.Snapshot!.Bills);
        Assert.Equal(new DateOnly(2026, 12, 15), runtime.Snapshot.LastPaymentDate);
        Assert.Equal(128.5, runtime.Snapshot.LastPaymentAmount);
        Assert.Null(runtime.Snapshot.Arrears);
        Assert.Single(runtime.Snapshot.Payments);

        // 已缴清后本期应缴回落到最新一期；重启后账号、账单仍在，快照从缓存恢复
        var accounts2 = new UtilityAccountStore(File("accounts.json"));
        var cache2 = new UtilitySnapshotCache(File("cache.json"));
        var sync2 = new UtilitySyncService(accounts2, new UtilitySessionStore(File("sessions.json"), () => now),
            UtilityProviderRegistry.CreateDefault(accounts2, () => now, Path.Combine(_dir, "no-profiles")), cache2, () => now);
        var restored = sync2.FindRuntime(added.Id)!;
        Assert.Equal("家里燃气", restored.Account.DisplayName);
        Assert.Equal(128.5, restored.Snapshot!.CurrentBillAmount);
        Assert.Equal(UtilityDataQuality.Manual, restored.Quality);

        Assert.True(sync2.RemoveAccount(added.Id));
        Assert.Null(sync2.FindRuntime(added.Id));
        Assert.Empty(accounts2.Accounts);
    }

    [Fact]
    public void AccountStore_PaidMarksPersistAndClearWithAccount()
    {
        var path = File("accounts-marks.json");
        var store = new UtilityAccountStore(path);
        var account = store.Add(new UtilityAccount("", "state-grid", UtilityKind.Electricity, "家里电费", "1001"));
        Assert.Empty(store.GetPaidMarks(account.Id));

        var day = new DateOnly(2026, 12, 5);
        Assert.True(store.SetPaidMark(account.Id, "2026-11", day));
        Assert.Equal(day, store.GetPaidMarks(account.Id)["2026-11"]);

        // 重新读盘后标记还在：刷新、重启都不会把手动标已缴冲掉
        var reloaded = new UtilityAccountStore(path);
        Assert.Equal(day, reloaded.GetPaidMarks(account.Id)["2026-11"]);

        Assert.True(reloaded.SetPaidMark(account.Id, "2026-11", null));
        Assert.Empty(reloaded.GetPaidMarks(account.Id));
        Assert.False(reloaded.SetPaidMark(account.Id, "2026-11", null));

        reloaded.SetPaidMark(account.Id, "2026-10", day);
        Assert.True(reloaded.Remove(account.Id));
        Assert.Empty(reloaded.GetPaidMarks(account.Id));
    }

    [Fact]
    public void BuildBillRecords_MergesPaymentsAndManualPaidMarks()
    {
        var account = new UtilityAccount("acc-1", "state-grid", UtilityKind.Electricity, "家里电费", "1001");
        var bills = new[]
        {
            new UtilityBill("acc-1:2026-12", account.Id, "2026-12", 88.5, null, false, null, null, null, "用电量 150 kWh"),
            new UtilityBill("acc-1:2026-11", account.Id, "2026-11", 76, null, false, null, null, null, "用电量 120 kWh"),
            new UtilityBill("acc-1:2026-10", account.Id, "2026-10", 64, null, false, null, null, null, "用电量 100 kWh"),
        };
        var payments = new[]
        {
            new UtilityPayment("p-11", account.Id, new DateOnly(2026, 12, 5), 76, "2026-11", "微信"),
            new UtilityPayment("p-old", account.Id, new DateOnly(2026, 1, 8), 59, "2025-12", "支付宝"),
        };
        var marks = new Dictionary<string, DateOnly> { ["2026-10"] = new DateOnly(2026, 11, 3) };
        var snapshot = new ProviderSnapshot(account.Id, account.ProviderId, DateTimeOffset.Now,
            null, null, null, null, null, null,
            Array.Empty<MeterReading>(), bills, payments);

        var rows = MainViewModel.BuildBillRecords(account, snapshot, marks);

        Assert.Equal(new[] { "2026-12", "2026-11", "2026-10", "2025-12" }, rows.Select(r => r.PeriodText));
        Assert.Equal(new[] { "2026-12", "2026-11", "2026-10", "2025-12" }, rows.Select(r => r.MonthKey));

        // 没查到缴费的账单：显示未缴费，可手动标已缴费
        var unpaid = rows.Single(r => r.PeriodText == "2026-12");
        Assert.True(unpaid.IsUnpaid);
        Assert.Equal("未缴费", unpaid.StatusText);
        Assert.Equal("12月", unpaid.MonthText);
        Assert.True(unpaid.CanMarkPaid);
        Assert.True(unpaid.CanTogglePaid);
        Assert.Equal("标为已缴费", unpaid.ActionText);

        // 官方缴费流水匹配到账期：显示已缴费，不能取消
        var officialPaid = rows.Single(r => r.PeriodText == "2026-11");
        Assert.True(officialPaid.IsPaid);
        Assert.Equal("已缴费", officialPaid.StatusText);
        Assert.False(officialPaid.IsManualPaid);
        Assert.False(officialPaid.CanTogglePaid);
        Assert.Contains("2026-12-05", officialPaid.StatusTip);

        // 手动标已缴费：显示已缴费，可以取消标记
        var manualPaid = rows.Single(r => r.PeriodText == "2026-10");
        Assert.True(manualPaid.IsPaid);
        Assert.True(manualPaid.IsManualPaid);
        Assert.Equal("已缴费", manualPaid.StatusText);
        Assert.True(manualPaid.CanUnmarkPaid);
        Assert.Equal("取消标记", manualPaid.ActionText);

        // 没有对应账单的缴费流水也并进同一份列表
        var paymentOnly = rows.Single(r => r.PeriodText == "2025-12");
        Assert.True(paymentOnly.IsPaid);
        Assert.False(paymentOnly.CanTogglePaid);
        Assert.Equal("¥59.00", paymentOnly.AmountText);
        Assert.Contains("缴费记录", paymentOnly.UsageText);
    }

    [Fact]
    public void ResolveBillYear_DefaultsToLatestAndClampsToRange()
    {
        static UtilityDetailBillVm Row(string month) => new()
        {
            Period = month,
            MonthKey = month,
            PeriodText = month,
            AmountText = "¥1.00",
            UsageText = "—",
            StatusText = "未缴费",
            StatusTip = "",
        };
        var rows = new[] { Row("2025-12"), Row("2026-01"), Row("2026-10"), Row("2026-12") };

        // 默认显示最新记录所在年份（2026 年），没有下一年
        var latest = MainViewModel.ResolveBillYear(rows, null, 2022);
        Assert.Equal(2026, latest.Year);
        Assert.True(latest.HasYears);
        Assert.True(latest.CanPrev);
        Assert.False(latest.CanNext);

        // 切到 2025 年：上一年（2024）和下一年（2026）都可点
        var prev = MainViewModel.ResolveBillYear(rows, 2025, 2022);
        Assert.Equal(2025, prev.Year);
        Assert.True(prev.CanPrev);
        Assert.True(prev.CanNext);

        // 低于最早可查年份 / 高于最新记录年份都夹回边界，不会翻出范围
        var clampedLow = MainViewModel.ResolveBillYear(rows, 2020, 2022);
        Assert.Equal(2022, clampedLow.Year);
        Assert.False(clampedLow.CanPrev);
        Assert.True(clampedLow.CanNext);

        var clampedHigh = MainViewModel.ResolveBillYear(rows, 2030, 2022);
        Assert.Equal(2026, clampedHigh.Year);
        Assert.False(clampedHigh.CanNext);

        // 没有补拉能力的来源不传 floor 时停在最早记录年份
        var noHistory = MainViewModel.ResolveBillYear(rows, 2025);
        Assert.False(noHistory.CanPrev);
        Assert.True(noHistory.CanNext);

        // 完全没有账单：不显示年份选择器
        var empty = MainViewModel.ResolveBillYear(Array.Empty<UtilityDetailBillVm>(), null);
        Assert.Null(empty.Year);
        Assert.False(empty.HasYears);
        Assert.False(empty.CanPrev || empty.CanNext);
    }

    [Fact]
    public void MergeBillHistory_KeepsFetchedYearsAndUpdatesSamePeriod()
    {
        static ProviderSnapshot Snapshot(UtilityBill[] bills, UtilityPayment[] payments) =>
            new("acc-1", "state-grid", DateTimeOffset.Now, null, null, null, null, null, null,
                Array.Empty<MeterReading>(), bills, payments);

        var previous = Snapshot(
            new[]
            {
                new UtilityBill("acc-1:2026-01", "acc-1", "2026-01", 80, null, false, null, null, null, null),
                new UtilityBill("acc-1:2025-12", "acc-1", "2025-12", 70, null, false, null, null, null, null),
                new UtilityBill("acc-1:2021-12", "acc-1", "2021-12", 10, null, false, null, null, null, null),
            },
            new[]
            {
                new UtilityPayment("p-2025", "acc-1", new DateOnly(2026, 1, 5), 70, "2025-12"),
                new UtilityPayment("p-2021", "acc-1", new DateOnly(2022, 1, 5), 10, "2021-12"),
            });
        var latest = Snapshot(
            new[]
            {
                new UtilityBill("acc-1:2026-02", "acc-1", "2026-02", 90, null, false, null, null, null, null),
                new UtilityBill("acc-1:2026-01", "acc-1", "2026-01", 82, null, false, null, null, null, null),
            },
            Array.Empty<UtilityPayment>());

        var merged = UtilitySyncService.MergeBillHistory(previous, latest, 2026);

        Assert.Equal(new[] { "2026-02", "2026-01", "2025-12" }, merged.Bills.Select(b => b.Period));
        Assert.Equal(82, merged.Bills.Single(b => b.Period == "2026-01").Amount);
        Assert.Equal(new[] { "p-2025" }, merged.Payments.Select(p => p.Id));
    }

    // ---------- 演示适配器（profile + 假传输走真实映射） ----------

    [Fact]
    public async Task DemoProvider_NeedsTokenThenProducesUnifiedSnapshot()
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var accounts = new UtilityAccountStore(File("accounts.json"));
        var sessions = new UtilitySessionStore(File("sessions.json"), () => now);
        var cache = new UtilitySnapshotCache(File("cache.json"));
        var registry = UtilityProviderRegistry.CreateDefault(accounts, () => now, Path.Combine(_dir, "no-profiles"));
        var sync = new UtilitySyncService(accounts, sessions, registry, cache, () => now);

        var account = sync.AddAccount(new UtilityAccount("", "demo-electricity", UtilityKind.Electricity,
            "演示 · 居民电费", "3201000001", "3201"));

        // 没给 token：适配器拒绝，不产生会话
        var denied = await sync.AuthorizeAsync(account.Id, AuthInput.Empty);
        Assert.Equal(UtilityAuthState.NeedsReauth, denied.SessionState);
        Assert.Contains("token", denied.LastError);
        Assert.Null(denied.Snapshot);

        // 给会话参数：建立会话并抓取
        var runtime = await sync.AuthorizeAsync(account.Id, AuthInput.Session(new Dictionary<string, string>
        {
            ["token"] = "station-session-token",
        }));
        Assert.Equal(UtilityAuthState.Valid, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Live, runtime.Quality);
        Assert.Null(runtime.LastError);

        var snapshot = runtime.Snapshot!;
        Assert.NotNull(snapshot.Balance);
        Assert.NotNull(snapshot.CurrentBillAmount);
        Assert.NotNull(snapshot.DueDate);
        Assert.NotNull(snapshot.LastPaymentDate);
        Assert.Equal(3, snapshot.Bills.Count);
        Assert.Equal(2, snapshot.Payments.Count);
        Assert.Contains(snapshot.Bills, b => !b.IsPaid && b.PaidOn is null);
        Assert.Contains(snapshot.Bills, b => b.IsPaid && b.PaidOn is not null);
        Assert.Equal(new DateOnly(2026, 12, 24), snapshot.DueDate);

        // 抓取走的是声明式映射：金额、日期都来自模拟响应
        var latestBill = snapshot.Bills.OrderByDescending(b => b.Period, StringComparer.Ordinal).First();
        Assert.Equal(snapshot.CurrentBillAmount, latestBill.Amount);
        Assert.False(latestBill.IsPaid);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            Assert.DoesNotContain("station-session-token", System.IO.File.ReadAllText(File("sessions.json")));
        }
    }

    // ---------- 调度：鉴权失败 / 临时失败 / 退避 ----------

    private sealed class SwitchProvider : IUtilityProvider
    {
        public int FetchCount;
        public bool ThrowAuth;
        public bool ThrowTransient;
        public bool ThrowSchema;

        public ProviderDescriptor Descriptor { get; } = new(
            "switch", "开关测试", "test", new[] { UtilityKind.Electricity }, new[] { "*" },
            new[] { UtilityAuthMode.SessionImport },
            ProviderCapability.Balance | ProviderCapability.Bills, ProviderTier.BuiltIn, "1.0");

        public Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default)
        {
            if (!input.Fields.TryGetValue("token", out var token) || string.IsNullOrWhiteSpace(token))
                throw new UtilityAuthException("缺少 token");
            var now = DateTimeOffset.Now;
            return Task.FromResult(new ProviderSession(accountId, Descriptor.Id, UtilityAuthState.Valid,
                new Dictionary<string, string> { ["token"] = token }, now, now.AddHours(24)));
        }

        public Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session, FetchScope scope,
            CancellationToken ct = default)
        {
            FetchCount++;
            if (ThrowAuth) throw new UtilityAuthException("会话被拒绝");
            if (ThrowTransient) throw new UtilityTransientException("网关超时");
            if (ThrowSchema) throw new UtilitySchemaException("返回结构变了");
            return Task.FromResult(new ProviderSnapshot(account.Id, Descriptor.Id, DateTimeOffset.Now,
                12.5, 0, 45, new DateOnly(2026, 12, 25), null, null,
                Array.Empty<MeterReading>(), Array.Empty<UtilityBill>(), Array.Empty<UtilityPayment>()));
        }
    }

    [Fact]
    public async Task SyncService_AuthFailureKeepsStaleSnapshotAndRequiresReauth()
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var accounts = new UtilityAccountStore(File("accounts.json"));
        var sessions = new UtilitySessionStore(File("sessions.json"), () => now);
        var cache = new UtilitySnapshotCache(File("cache.json"));
        var provider = new SwitchProvider();
        var registry = new UtilityProviderRegistry();
        registry.Register(provider);
        var sync = new UtilitySyncService(accounts, sessions, registry, cache, () => now);

        var account = sync.AddAccount(new UtilityAccount("", "switch", UtilityKind.Electricity, "测试电费", "1001"));
        var runtime = await sync.AuthorizeAsync(account.Id, AuthInput.Session(new Dictionary<string, string> { ["token"] = "t" }));
        Assert.Equal(UtilityDataQuality.Live, runtime.Quality);
        Assert.Equal(12.5, runtime.Snapshot!.Balance);

        // 上游返回鉴权失败：快照保留但不冒充实时，会话被标记需要重新授权
        provider.ThrowAuth = true;
        runtime = await sync.RefreshAsync(account.Id, force: true);
        Assert.Equal(UtilityAuthState.NeedsReauth, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Stale, runtime.Quality);
        Assert.NotNull(runtime.Snapshot);
        Assert.Equal("会话被拒绝", runtime.LastError);
        Assert.Null(runtime.NextAttemptAt);
        Assert.Equal(UtilityAuthState.NeedsReauth, sessions.StateOf(account.Id));

        // 重新授权前再刷新：不再打上游，直接提示重新授权
        var before = provider.FetchCount;
        runtime = await sync.RefreshAsync(account.Id, force: true);
        Assert.Equal(before, provider.FetchCount);
        Assert.Equal("会话被拒绝", runtime.LastError); // 沿用上次被拒原因，等用户重新授权
        Assert.Equal(UtilityDataQuality.Stale, runtime.Quality);

        // 重新授权后恢复
        provider.ThrowAuth = false;
        runtime = await sync.AuthorizeAsync(account.Id, AuthInput.Session(new Dictionary<string, string> { ["token"] = "t2" }));
        Assert.Equal(UtilityAuthState.Valid, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Live, runtime.Quality);
        Assert.Null(runtime.LastError);
    }

    [Fact]
    public async Task SyncService_TransientAndSchemaFailuresBackOffWithoutLosingSession()
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        var accounts = new UtilityAccountStore(File("accounts.json"));
        var sessions = new UtilitySessionStore(File("sessions.json"), () => now);
        var cache = new UtilitySnapshotCache(File("cache.json"));
        var provider = new SwitchProvider();
        var registry = new UtilityProviderRegistry();
        registry.Register(provider);
        var sync = new UtilitySyncService(accounts, sessions, registry, cache, () => now);

        var account = sync.AddAccount(new UtilityAccount("", "switch", UtilityKind.Electricity, "测试电费", "1002"));
        var runtime = await sync.AuthorizeAsync(account.Id, AuthInput.Session(new Dictionary<string, string> { ["token"] = "t" }));
        Assert.Equal(UtilityDataQuality.Live, runtime.Quality);

        provider.ThrowTransient = true;
        runtime = await sync.RefreshAsync(account.Id, force: true);
        Assert.Equal(UtilityAuthState.Valid, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Stale, runtime.Quality);
        Assert.Equal(1, runtime.ConsecutiveFailures);
        Assert.Equal(now.AddMinutes(1), runtime.NextAttemptAt);
        Assert.NotNull(runtime.Snapshot);

        // 退避窗口内不强制刷新：不打上游
        var calls = provider.FetchCount;
        now = now.AddSeconds(30);
        await sync.RefreshAsync(account.Id, force: false);
        Assert.Equal(calls, provider.FetchCount);

        // 过了退避窗口再失败：退避翻倍
        now = now.AddMinutes(2);
        runtime = await sync.RefreshAsync(account.Id, force: false);
        Assert.Equal(calls + 1, provider.FetchCount);
        Assert.Equal(2, runtime.ConsecutiveFailures);
        Assert.Equal(now.AddMinutes(2), runtime.NextAttemptAt);

        // 结构变化同样不算鉴权失败：会话保留，快照变 Stale
        provider.ThrowTransient = false;
        provider.ThrowSchema = true;
        now = runtime.NextAttemptAt!.Value;
        runtime = await sync.RefreshAsync(account.Id, force: false);
        Assert.Equal(UtilityAuthState.Valid, runtime.SessionState);
        Assert.Equal(UtilityDataQuality.Stale, runtime.Quality);
        Assert.Equal(3, runtime.ConsecutiveFailures);
        Assert.Equal("返回结构变了", runtime.LastError);

        // 恢复后清零失败计数
        provider.ThrowSchema = false;
        now = runtime.NextAttemptAt!.Value;
        runtime = await sync.RefreshAsync(account.Id, force: false);
        Assert.Equal(UtilityDataQuality.Live, runtime.Quality);
        Assert.Equal(0, runtime.ConsecutiveFailures);
        Assert.Null(runtime.NextAttemptAt);
    }

    [Fact]
    public void Backoff_GrowsThenCapsAtThirtyMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), UtilitySyncService.Backoff(1));
        Assert.Equal(TimeSpan.FromMinutes(2), UtilitySyncService.Backoff(2));
        Assert.Equal(TimeSpan.FromMinutes(4), UtilitySyncService.Backoff(3));
        Assert.Equal(TimeSpan.FromMinutes(8), UtilitySyncService.Backoff(4));
        Assert.Equal(TimeSpan.FromMinutes(16), UtilitySyncService.Backoff(5));
        Assert.Equal(TimeSpan.FromMinutes(30), UtilitySyncService.Backoff(6));
        Assert.Equal(TimeSpan.FromMinutes(30), UtilitySyncService.Backoff(12));
    }

    [Fact]
    public void AccountStore_GeneratesStableIdAndPersistsJson()
    {
        var path = File("accounts.json");
        var store = new UtilityAccountStore(path);
        var a = store.Add(new UtilityAccount("", "manual", UtilityKind.Water, "水费", "W-1"));
        var b = store.Add(new UtilityAccount("", "manual", UtilityKind.Water, "水费", "W-1"));
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(UtilityAccountStore.MakeId("manual", "W-1"), a.Id);
        Assert.Single(store.Accounts);

        var reloaded = new UtilityAccountStore(path);
        Assert.Equal("水费", reloaded.Find(a.Id)!.DisplayName);
        Assert.Single(reloaded.Accounts);
    }
}
