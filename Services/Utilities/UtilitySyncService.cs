// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 一个户号的运行时状态：最近快照、时效、会话状态、上次错误与下次重试时间。
/// 界面只读这份对象，不直接接触适配器和会话存储。
/// </summary>
public sealed class UtilityAccountRuntime
{
    internal UtilityAccountRuntime(UtilityAccount account)
    {
        Account = account;
    }

    public UtilityAccount Account { get; internal set; }
    public ProviderSnapshot? Snapshot { get; internal set; }
    public UtilityDataQuality Quality { get; internal set; } = UtilityDataQuality.Unavailable;
    public UtilityAuthState SessionState { get; internal set; } = UtilityAuthState.NeedsReauth;
    public string? LastError { get; internal set; }
    public DateTimeOffset? LastAttemptAt { get; internal set; }
    public DateTimeOffset? NextAttemptAt { get; internal set; }
    public int ConsecutiveFailures { get; internal set; }
    public bool IsBusy { get; internal set; }

    internal SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>
/// 账单同步调度：把「注册表 → 会话状态机 → 适配器 → 统一快照 → 缓存」串成一条管道。
///
/// 规则：
/// - 每个账户一把单飞锁，同一时刻只跑一次抓取；繁忙时重复点击直接返回当前状态。
/// - 登录态缺失 / 过期：不自动重试，标 NeedsReauth 等用户重新授权（手动来源自动建空会话）。
/// - 鉴权失败：会话降为 NeedsReauth；网络 / 结构异常：保留会话，按 1→2→4→8→16→30 分钟退避。
/// - 任何失败都保留上次快照并标 Stale，界面永远有东西可看，只是标明「数据截至」。
/// </summary>
public sealed class UtilitySyncService
{
    private readonly UtilityAccountStore _accounts;
    private readonly UtilitySessionStore _sessions;
    private readonly UtilitySnapshotCache _cache;
    private readonly UtilityProviderRegistry _registry;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, UtilityAccountRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    private static readonly TimeSpan BaseRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(30);

    /// <summary>月度账单最多保留 / 回看最近多少个自然年（含当年）。</summary>
    public const int BillHistoryYears = 5;

    public UtilitySyncService(UtilityAccountStore accounts, UtilitySessionStore sessions,
        UtilityProviderRegistry registry, UtilitySnapshotCache? cache = null, Func<DateTimeOffset>? clock = null)
    {
        _accounts = accounts;
        _sessions = sessions;
        _registry = registry;
        _cache = cache ?? new UtilitySnapshotCache(UtilitySnapshotCache.DefaultPath);
        _clock = clock ?? (() => DateTimeOffset.Now);
        Load();
    }

    /// <summary>任一账户状态变化（开始刷新、结束、错误、增删）时触发，界面据此重建列表。</summary>
    public event Action? Changed;

    public UtilityProviderRegistry Registry => _registry;

    public IReadOnlyList<UtilityAccountRuntime> Runtimes
    {
        get
        {
            lock (_gate)
                return _order.Where(_runtimes.ContainsKey).Select(id => _runtimes[id]).ToList();
        }
    }

    public UtilityAccountRuntime? FindRuntime(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        lock (_gate) return _runtimes.TryGetValue(accountId, out var runtime) ? runtime : null;
    }

    public UtilityAccount AddAccount(UtilityAccount account)
    {
        if (!_registry.TryFind(account.ProviderId, out _))
            throw new InvalidOperationException($"未注册的供应商：{account.ProviderId}");

        var saved = _accounts.Add(account);
        lock (_gate)
        {
            if (!_runtimes.ContainsKey(saved.Id))
            {
                var runtime = new UtilityAccountRuntime(saved);
                if (_cache.TryGet(saved.Id, out var cached))
                {
                    runtime.Snapshot = cached.Snapshot;
                    // 重启后先按缓存展示：Live 降为 Cached，Manual 保持 Manual，Stale 保持 Stale
                    runtime.Quality = cached.Quality == UtilityDataQuality.Live
                        ? UtilityDataQuality.Cached
                        : cached.Quality;
                    runtime.LastError = cached.Error;
                    runtime.LastAttemptAt = cached.StoredAt;
                    runtime.NextAttemptAt = null;
                }
                _runtimes[saved.Id] = runtime;
                _order.Add(saved.Id);
            }
        }

        Changed?.Invoke();
        return saved;
    }

    /// <summary>设置 / 清除户号别名；只改本地配置，不清快照也不动登录态。</summary>
    public bool SetAccountAlias(string accountId, string? alias)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return false;
        var updated = _accounts.SetAlias(accountId, alias);
        if (updated is null) return false;
        var changed = false;
        lock (_gate)
        {
            if (_runtimes.TryGetValue(accountId, out var runtime))
            {
                changed = !string.Equals((runtime.Account.Alias ?? "").Trim(), (updated.Alias ?? "").Trim(), StringComparison.Ordinal);
                runtime.Account = updated;
            }
        }
        if (changed) Changed?.Invoke();
        return true;
    }

    public bool RemoveAccount(string accountId)
    {
        var removed = _accounts.Remove(accountId);
        _sessions.Remove(accountId);
        _cache.Remove(accountId);
        lock (_gate)
        {
            _runtimes.Remove(accountId);
            _order.Remove(accountId);
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>保存一次授权并立即抓取。授权失败不抛异常，结果写进 runtime.LastError / SessionState。</summary>
    public async Task<UtilityAccountRuntime> AuthorizeAsync(string accountId, AuthInput input,
        CancellationToken ct = default)
    {
        var runtime = RequireRuntime(accountId);
        if (!_registry.TryFind(runtime.Account.ProviderId, out var provider))
        {
            runtime.LastError = $"未注册的供应商：{runtime.Account.ProviderId}";
            Changed?.Invoke();
            return runtime;
        }

        ProviderSession session;
        try
        {
            session = await provider.ConnectAsync(accountId, input, ct);
        }
        catch (UtilityAuthException ex)
        {
            _sessions.MarkNeedsReauth(accountId, ex.Message);
            runtime.SessionState = UtilityAuthState.NeedsReauth;
            runtime.LastError = ex.Message;
            Changed?.Invoke();
            return runtime;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            runtime.LastError = "授权失败：" + ex.Message;
            Changed?.Invoke();
            return runtime;
        }

        _sessions.Save(session);
        runtime.SessionState = session.State;
        runtime.LastError = null;
        runtime.ConsecutiveFailures = 0;
        runtime.NextAttemptAt = null;
        Changed?.Invoke();

        return await RefreshAsync(accountId, force: true, ct);
    }

    /// <summary>
    /// 抓取一个账户。<paramref name="force"/> 为 false 时遵守退避窗口；
    /// <paramref name="force"/> 为 true 时无视退避（用户手动点刷新）。
    /// </summary>
    public async Task<UtilityAccountRuntime> RefreshAsync(string accountId, bool force = false,
        CancellationToken ct = default)
    {
        var runtime = RequireRuntime(accountId);
        var now = _clock();
        if (!force && runtime.NextAttemptAt is { } next && now < next) return runtime;

        // 同一个账户正在刷新就直接返回，避免连点或定时器叠加打到上游
        if (!await runtime.Gate.WaitAsync(0, ct)) return runtime;

        try
        {
            runtime.IsBusy = true;
            runtime.LastAttemptAt = now;
            Changed?.Invoke();
            await RefreshCoreAsync(runtime, ct);
        }
        finally
        {
            runtime.IsBusy = false;
            runtime.Gate.Release();
            Changed?.Invoke();
        }
        return runtime;
    }

    /// <summary>
    /// 月历翻到本地还没有数据的月份时，按需向供应商补拉该月逐日用电并并回快照。
    /// 供应商不支持按月补拉、登录态不可用或该月官方也没有数据时返回 false。
    /// </summary>
    public async Task<bool> EnsureDailyMonthAsync(string accountId, DateOnly month, CancellationToken ct = default)
    {
        UtilityAccountRuntime runtime;
        try
        {
            runtime = RequireRuntime(accountId);
        }
        catch (UtilityProviderException)
        {
            return false;
        }

        if (runtime.Snapshot?.DailyUsages?.Any(u => u.Date.Year == month.Year && u.Date.Month == month.Month) == true)
            return true;
        if (!_registry.TryFind(runtime.Account.ProviderId, out var provider)
            || provider is not IUtilityDailyHistoryProvider history)
            return false;
        var session = _sessions.Get(accountId);
        if (session is null || session.State is UtilityAuthState.NeedsReauth or UtilityAuthState.Blocked)
            return false;
        if (!await runtime.Gate.WaitAsync(0, ct)) return false;
        try
        {
            var rows = await history.FetchDailyMonthAsync(runtime.Account, session, month, ct);
            if (rows.Count == 0) return false;
            var baseSnapshot = runtime.Snapshot;
            if (baseSnapshot is null) return false;
            var merged = MergeDailyHistory(baseSnapshot, baseSnapshot with { DailyUsages = rows });
            runtime.Snapshot = merged;
            _cache.Set(accountId, merged, runtime.Quality, runtime.LastError);
            Changed?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UtilityProviderException)
        {
            return false;
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    /// <summary>
    /// 账单翻月跨到本地还没有数据的年份时，按需向供应商补拉该年逐月账单与缴费流水并并回快照。
    /// 供应商不支持按年补拉、登录态不可用或该年官方也没有数据时返回 false。
    /// </summary>
    public async Task<bool> EnsureBillYearAsync(string accountId, int year, CancellationToken ct = default)
    {
        var runtime = FindRuntime(accountId);
        if (runtime is null) return false;
        if (runtime.Snapshot?.Bills?.Any(b => BillYear(b) == year) == true) return true;
        if (!_registry.TryFind(runtime.Account.ProviderId, out var provider)
            || provider is not IUtilityBillHistoryProvider history)
            return false;
        var session = _sessions.Get(accountId);
        if (session is null || session.State is UtilityAuthState.NeedsReauth or UtilityAuthState.Blocked)
            return false;
        if (!await runtime.Gate.WaitAsync(0, ct)) return false;
        try
        {
            var data = await history.FetchBillYearAsync(runtime.Account, session, year, ct);
            var baseSnapshot = runtime.Snapshot;
            if (baseSnapshot is null) return false;
            if (data.Bills.Count == 0 && data.Payments.Count == 0) return true;
            var merged = MergeBillHistory(baseSnapshot,
                baseSnapshot with { Bills = data.Bills, Payments = data.Payments },
                _clock().LocalDateTime.Year);
            runtime.Snapshot = merged;
            _cache.Set(accountId, merged, runtime.Quality, runtime.LastError);
            Changed?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UtilityProviderException)
        {
            return false;
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task RefreshAllAsync(bool force = true, CancellationToken ct = default)
    {
        foreach (var runtime in Runtimes)
            await RefreshAsync(runtime.Account.Id, force, ct);
    }

    public async Task<UtilityBill> RecordManualBillAsync(string accountId, UtilityBill bill,
        CancellationToken ct = default)
    {
        var saved = _accounts.UpsertManualBill(accountId, bill);
        await RefreshAsync(accountId, force: true, ct);
        return saved;
    }

    /// <summary>该户号手动标记过已缴费的账期（yyyy-MM → 标记日期）。</summary>
    public IReadOnlyDictionary<string, DateOnly> GetPaidMarks(string accountId) =>
        _accounts.GetPaidMarks(accountId);

    /// <summary>
    /// 手动标记 / 取消某期账单已缴费（在线户号用，官方没返回缴费状态时靠本机记录补上）。
    /// <paramref name="paidOn"/> 为 null 表示取消标记。
    /// </summary>
    public bool SetBillPaidMark(string accountId, string period, DateOnly? paidOn)
    {
        if (!_accounts.SetPaidMark(accountId, period, paidOn)) return false;
        Changed?.Invoke();
        return true;
    }

    public async Task SetManualSummaryAsync(string accountId, double? balance, double? arrears,
        CancellationToken ct = default)
    {
        _accounts.SetManualSummary(accountId, balance, arrears);
        await RefreshAsync(accountId, force: true, ct);
    }

    private async Task RefreshCoreAsync(UtilityAccountRuntime runtime, CancellationToken ct)
    {
        var account = runtime.Account;
        var now = _clock();

        if (!account.Enabled)
        {
            runtime.LastError = "账户已停用";
            return;
        }

        if (!_registry.TryFind(account.ProviderId, out var provider))
        {
            Fail(runtime, $"未注册的供应商：{account.ProviderId}", now, isAuthFailure: false);
            return;
        }

        var session = _sessions.Get(account.Id);
        if (session is null && provider.Descriptor.AuthModes.Contains(UtilityAuthMode.None))
        {
            // 手动记录 / 本地表计这类无需登录的来源：自动建一个长期有效的空会话
            try
            {
                session = await provider.ConnectAsync(account.Id, AuthInput.Empty, ct);
                _sessions.Save(session);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Fail(runtime, ex.Message, now, isAuthFailure: ex is UtilityAuthException);
                return;
            }
        }

        if (session is null)
        {
            runtime.SessionState = UtilityAuthState.NeedsReauth;
            runtime.LastError = "尚未授权，请先完成登录或导入会话";
            runtime.NextAttemptAt = null;
            runtime.Quality = runtime.Snapshot is null ? UtilityDataQuality.Unavailable : UtilityDataQuality.Stale;
            return;
        }

        runtime.SessionState = session.State;
        if (session.State is UtilityAuthState.NeedsReauth or UtilityAuthState.Blocked)
        {
            runtime.LastError = session.Message ?? (session.State == UtilityAuthState.Blocked
                ? "登录态被拦截，请稍后再试"
                : "登录已过期，请重新授权");
            runtime.NextAttemptAt = null;
            runtime.Quality = runtime.Snapshot is null ? UtilityDataQuality.Unavailable : UtilityDataQuality.Stale;
            return;
        }

        try
        {
            var snapshot = await provider.FetchAsync(account, session, new FetchScope(), ct);
            snapshot = MergeBillHistory(runtime.Snapshot, snapshot, now.Year);
            snapshot = MergeDailyHistory(runtime.Snapshot, snapshot);
            runtime.Snapshot = snapshot;
            runtime.Quality = provider is ManualUtilityProvider ? UtilityDataQuality.Manual : UtilityDataQuality.Live;
            runtime.LastError = null;
            runtime.ConsecutiveFailures = 0;
            runtime.NextAttemptAt = null;
            runtime.SessionState = session.State;
            _cache.Set(account.Id, snapshot, runtime.Quality, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UtilityAuthException ex)
        {
            _sessions.MarkNeedsReauth(account.Id, ex.Message);
            runtime.SessionState = UtilityAuthState.NeedsReauth;
            runtime.LastError = ex.Message;
            runtime.NextAttemptAt = null;
            runtime.Quality = runtime.Snapshot is null ? UtilityDataQuality.Unavailable : UtilityDataQuality.Stale;
            if (runtime.Snapshot is not null) _cache.Set(account.Id, runtime.Snapshot, runtime.Quality, ex.Message);
        }
        catch (UtilityProviderException ex)
        {
            // 网络 / 限流 / 结构变化：保留会话，退避重试
            Fail(runtime, ex.Message, now, isAuthFailure: false);
        }
        catch (Exception ex)
        {
            // 适配器里未预料的异常按临时故障处理，不能把整个同步拖挂
            Fail(runtime, "未知错误：" + ex.Message, now, isAuthFailure: false);
        }
    }

    /// <summary>
    /// 月度账单按年合并新旧两份：同 Id 以新抓到的为准，往年补拉回来的账单 / 缴费流水保留，
    /// 刷新当前年份时不会把已补拉的历史年份冲掉；最多保留最近 <see cref="BillHistoryYears"/> 个自然年。
    /// </summary>
    internal static ProviderSnapshot MergeBillHistory(ProviderSnapshot? previous, ProviderSnapshot latest, int currentYear)
    {
        if (previous is null) return latest;
        var minYear = currentYear - (BillHistoryYears - 1);
        var bills = new Dictionary<string, UtilityBill>(StringComparer.Ordinal);
        var payments = new Dictionary<string, UtilityPayment>(StringComparer.Ordinal);
        foreach (var bill in previous.Bills ?? Array.Empty<UtilityBill>())
            if (BillYear(bill) >= minYear) bills[bill.Id] = bill;
        foreach (var bill in latest.Bills ?? Array.Empty<UtilityBill>())
            if (BillYear(bill) >= minYear) bills[bill.Id] = bill;
        foreach (var payment in previous.Payments ?? Array.Empty<UtilityPayment>())
            if (PaymentYear(payment) >= minYear) payments[payment.Id] = payment;
        foreach (var payment in latest.Payments ?? Array.Empty<UtilityPayment>())
            if (PaymentYear(payment) >= minYear) payments[payment.Id] = payment;
        return latest with
        {
            Bills = bills.Values.OrderByDescending(b => b.Period, StringComparer.Ordinal).ToList(),
            Payments = payments.Values
                .OrderByDescending(p => p.PaidOn)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .ToList(),
        };
    }

    private static int BillYear(UtilityBill bill) => ParseYear(bill.Period, 0);

    private static int PaymentYear(UtilityPayment payment) =>
        ParseYear(payment.Period, payment.PaidOn.Year);

    private static int ParseYear(string? period, int fallback)
    {
        var key = CsgUtilityProvider.NormalizePeriod(period);
        return key.Length >= 4 && int.TryParse(key.AsSpan(0, 4), out var year) && year is >= 2000 and <= 2100
            ? year
            : fallback;
    }

    /// <summary>
    /// 逐日用电按日期合并新旧两份：新抓到的覆盖同一天，旧月份保留下来，
    /// 这样月历能回看以前月份，供应商只返回近两月时也不丢历史。最多留 400 天。
    /// </summary>
    private static ProviderSnapshot MergeDailyHistory(ProviderSnapshot? previous, ProviderSnapshot latest)
    {
        if (previous?.DailyUsages is not { Count: > 0 } oldDaily) return latest;
        var byDate = new Dictionary<DateOnly, UtilityDailyUsage>();
        var cutoff = DateOnly.FromDateTime(DateTime.Today.AddDays(-400));
        foreach (var item in oldDaily) byDate[item.Date] = item;
        foreach (var item in latest.DailyUsages ?? Array.Empty<UtilityDailyUsage>()) byDate[item.Date] = item;
        var merged = byDate.Values
            .Where(u => u.Date >= cutoff)
            .OrderBy(u => u.Date)
            .ToList();
        return latest with { DailyUsages = merged };
    }

    private void Fail(UtilityAccountRuntime runtime, string message, DateTimeOffset now, bool isAuthFailure)
    {
        runtime.LastError = message;
        runtime.ConsecutiveFailures++;
        runtime.NextAttemptAt = isAuthFailure ? null : now + Backoff(runtime.ConsecutiveFailures);
        runtime.Quality = runtime.Snapshot is null ? UtilityDataQuality.Unavailable : UtilityDataQuality.Stale;
        if (runtime.Snapshot is not null)
            _cache.Set(runtime.Account.Id, runtime.Snapshot, runtime.Quality, message);
    }

    internal static TimeSpan Backoff(int failures)
    {
        var exponent = Math.Clamp(failures - 1, 0, 5);
        var minutes = BaseRetry.TotalMinutes * Math.Pow(2, exponent);
        return TimeSpan.FromMinutes(Math.Min(MaxRetry.TotalMinutes, minutes));
    }

    private UtilityAccountRuntime RequireRuntime(string accountId)
    {
        return FindRuntime(accountId)
               ?? throw new InvalidOperationException($"找不到账户：{accountId}");
    }

    private void Load()
    {
        foreach (var account in _accounts.Accounts)
        {
            var runtime = new UtilityAccountRuntime(account);
            if (_cache.TryGet(account.Id, out var cached))
            {
                runtime.Snapshot = cached.Snapshot;
                runtime.Quality = cached.Quality == UtilityDataQuality.Live
                    ? UtilityDataQuality.Cached
                    : cached.Quality;
                runtime.LastError = cached.Error;
                runtime.LastAttemptAt = cached.StoredAt;
            }
            // 启动时按已落盘的会话恢复状态：不恢复会被默认值误标成「需要重新授权」
            var session = _sessions.Get(account.Id);
            if (session is not null)
            {
                runtime.SessionState = session.State;
                if (session.State == UtilityAuthState.NeedsReauth && !string.IsNullOrWhiteSpace(session.Message))
                    runtime.LastError ??= session.Message;
            }
            else if (_registry.TryFind(account.ProviderId, out var provider)
                     && provider.Descriptor.AuthModes.Contains(UtilityAuthMode.None))
            {
                runtime.SessionState = UtilityAuthState.Valid;
            }
            else
            {
                runtime.SessionState = UtilityAuthState.NeedsReauth;
                runtime.LastError ??= "尚未登录，请先完成登录";
            }
            _runtimes[account.Id] = runtime;
            _order.Add(account.Id);
        }
    }
}

/// <summary>应用内取用账单同步服务：默认落盘到 data/ 下的账号、会话与快照缓存。</summary>
public static class UtilityHost
{
    public static UtilitySyncService CreateDefault(Func<DateTimeOffset>? clock = null)
    {
        var clockFn = clock ?? (() => DateTimeOffset.Now);
        var accounts = new UtilityAccountStore(UtilityAccountStore.DefaultPath);
        var sessions = new UtilitySessionStore(UtilitySessionStore.DefaultPath, clockFn);
        var cache = new UtilitySnapshotCache(UtilitySnapshotCache.DefaultPath);
        var registry = UtilityProviderRegistry.CreateDefault(accounts, clockFn);
        return new UtilitySyncService(accounts, sessions, registry, cache, clockFn);
    }
}
