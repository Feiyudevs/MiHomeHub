// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services.Utilities;

namespace MiHomeHub.ViewModels;

/// <summary>设置页「水电燃气」列表里的一项：只带展示好的文案，不把运行时对象暴露给界面。也直接作为 OptionPicker 的候选项。</summary>
public sealed class UtilityAccountItemVm : IPickOption
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string AccountLine { get; init; }
    public required string Updated { get; init; }
    public required string Region { get; init; }
    public required string Primary { get; init; }
    public required string Secondary { get; init; }
    public required string Status { get; init; }
    public int GroupTab { get; init; }
    public bool StatusOk { get; init; }
    public bool StatusWarn { get; init; }
    public bool StatusDanger { get; init; }
    public bool IsSelected { get; set; }
    public bool ShowCheck { get; set; }
    public bool IsPrimary { get; set; }
    public string Label => Title;
    public object Value => Id;
    public string? Meta => AccountLine;
    public string? Hint { get; init; }
}

/// <summary>逐日用电日历里的一格：按用电量用绿→黄→橙→红的渐变上色，无数据与空白格灰掉。</summary>
public sealed class UtilityCalendarCellVm
{
    public required string DayText { get; init; }
    public required string ValueText { get; init; }
    public required string TempText { get; init; }
    /// <summary>只有有数据的日子才带悬浮提示；无数据 / 空白格为 null，不弹空 tooltip。</summary>
    public string? ToolTipText { get; init; }
    public bool HasTooltip => !string.IsNullOrEmpty(ToolTipText);
    public bool IsBlank { get; init; }
    public bool HasData { get; init; }
    public bool IsToday { get; init; }
    public IBrush Background { get; init; } = Brushes.Transparent;
    public IBrush Foreground { get; init; } = Brushes.Gray;
}

/// <summary>电价信息条里的一项：当前阶梯 / 阶梯电价 / 本档剩余电量 / 本月电费。</summary>
public sealed class UtilityTariffItemVm
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

/// <summary>月度账单列表的一行。</summary>
public sealed class UtilityDetailBillVm
{
    public required string PeriodText { get; init; }
    public required string AmountText { get; init; }
    public required string UsageText { get; init; }
    public required string StatusText { get; init; }
}

/// <summary>缴费记录列表的一行。</summary>
public sealed class UtilityDetailPaymentVm
{
    public required string DateText { get; init; }
    public required string AmountText { get; init; }
    public required string NoteText { get; init; }
}

/// <summary>账单总览里选中某个户号后的完整明细：概况、基本信息、逐日用电、月度账单与缴费记录。</summary>
public sealed class UtilityAccountDetailVm
{
    public required string Id { get; init; }
    public required string ProviderId { get; init; }
    public required string Title { get; init; }
    public required string AccountLine { get; init; }
    public required string Region { get; init; }
    public required string Updated { get; init; }
    public required string Status { get; init; }
    public int GroupTab { get; init; }
    public bool StatusOk { get; init; }
    public bool StatusWarn { get; init; }
    public bool StatusDanger { get; init; }
    public required string CurrentBillText { get; init; }
    public required string CurrentBillLabel { get; init; }
    public required string BalanceText { get; init; }
    public required string ArrearsText { get; init; }
    public required string YearUsageText { get; init; }
    public required string DueDateText { get; init; }
    public required string LastPaymentText { get; init; }
    public required string SourceText { get; init; }
    public required string Hint { get; init; }
    public bool HasHint { get; init; }
    public required string DailySummary { get; init; }
    public required string CalendarMonthText { get; init; }
    public required IReadOnlyList<UtilityCalendarCellVm> CalendarCells { get; init; }
    public required string LegendTick0 { get; init; }
    public required string LegendTick1 { get; init; }
    public required string LegendTick2 { get; init; }
    public required string LegendTick3 { get; init; }
    public required string LegendTick4 { get; init; }
    public required string LegendTick5 { get; init; }
    public bool CanGoPrevMonth { get; init; }
    public bool CanGoNextMonth { get; init; }
    public required IReadOnlyList<UtilityTariffItemVm> TariffItems { get; init; }
    public bool HasTariff => TariffItems.Count > 0;
    public bool HasDaily => CalendarCells.Any(c => c.HasData);
    public bool ShowNoDaily => !HasDaily;
    public required IReadOnlyList<UtilityDetailBillVm> Bills { get; init; }
    public bool HasBills => Bills.Count > 0;
    public bool ShowNoBills => Bills.Count == 0;
    public required IReadOnlyList<UtilityDetailPaymentVm> Payments { get; init; }
    public bool HasPayments => Payments.Count > 0;
    public bool ShowNoPayments => Payments.Count == 0;
}

public partial class MainViewModel
{
    private UtilitySyncService? _utilitySync;
    private UtilityLoginStore? _logins;
    private bool _utilitiesInitialized;
    private bool _utilityAutoReloginTried;
    private CancellationTokenSource? _csgSmsCountdown;
    private string? _selectedUtilityAccountId;
    private bool _rebuildingUtilityAccounts;
    /// <summary>逐日用电月历当前显示的月份（每月 1 号）。</summary>
    private DateOnly _utilityCalendarMonth = CurrentMonthStart();

    /// <summary>已配置的水电燃气户号（含演示与手动记录）。</summary>
    public ObservableCollection<UtilityAccountItemVm> UtilityAccounts { get; } = new();

    /// <summary>各平台 tab 下的登录账号与户号下拉（走项目自绘的 OptionPicker）。</summary>
    public ObservableCollection<OptionItem> SgccLoginAccountOptions { get; } = new();
    public ObservableCollection<OptionItem> CsgLoginAccountOptions { get; } = new();

    /// <summary>当前选中登录账号下的户号（同一账号可能有多个户）。</summary>
    public ObservableCollection<UtilityAccountItemVm> SgccUtilityAccounts { get; } = new();
    public ObservableCollection<UtilityAccountItemVm> CsgUtilityAccounts { get; } = new();
    public ObservableCollection<UtilityAccountItemVm> ManualUtilityAccounts { get; } = new();

    public bool HasSgccAccounts => SgccLoginAccountOptions.Count > 0;
    public bool HasCsgAccounts => CsgLoginAccountOptions.Count > 0;
    public bool HasManualAccounts => ManualUtilityAccounts.Count > 0;

    /// <summary>手动记账的类型下拉：顺序与 <see cref="UtilityKind"/> 一致，交给项目自绘的 OptionPicker。</summary>
    public IReadOnlyList<OptionItem> UtilityKindOptions { get; } = new[]
    {
        new OptionItem { Label = "电费", Value = 0 },
        new OptionItem { Label = "水费", Value = 1 },
        new OptionItem { Label = "燃气费", Value = 2 },
        new OptionItem { Label = "宽带", Value = 3 },
        new OptionItem { Label = "话费", Value = 4 },
    };

    /// <summary>第三方页内当前选中的板块：0 南方电网 / 1 国家电网。</summary>
    [ObservableProperty] private int _utilityPanelTab;

    /// <summary>逐日用电翻月补拉数据时为 true，界面据此显示加载动画。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoPrevUtilityMonth))]
    [NotifyPropertyChangedFor(nameof(CanGoNextUtilityMonth))]
    private bool _utilityCalendarLoading;

    public bool CanGoPrevUtilityMonth => !UtilityCalendarLoading && SelectedUtilityDetail?.CanGoPrevMonth == true;
    public bool CanGoNextUtilityMonth => !UtilityCalendarLoading && SelectedUtilityDetail?.CanGoNextMonth == true;

    partial void OnSelectedUtilityDetailChanged(UtilityAccountDetailVm? value)
    {
        OnPropertyChanged(nameof(CanGoPrevUtilityMonth));
        OnPropertyChanged(nameof(CanGoNextUtilityMonth));
    }

    /// <summary>账单总览明细内的板块：0 基本信息 / 1 逐日用电 / 2 月度账单 / 3 缴费记录。</summary>
    [ObservableProperty] private int _utilityDetailTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedUtilityDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedSgccDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedCsgDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedManualDetail))]
    private UtilityAccountDetailVm? _selectedUtilityDetail;

    public bool HasSelectedUtilityDetail => SelectedUtilityDetail is not null;
    public bool HasSelectedCsgDetail => SelectedUtilityDetail?.GroupTab == 0;
    public bool HasSelectedSgccDetail => SelectedUtilityDetail?.GroupTab == 1;
    public bool HasSelectedManualDetail => SelectedUtilityDetail?.GroupTab == 2;

    [ObservableProperty] private int _manualUtilityKind;
    [ObservableProperty] private string _manualUtilityName = "";
    [ObservableProperty] private string _manualUtilityAccountNo = "";
    [ObservableProperty] private string _manualUtilityPeriod = "";
    [ObservableProperty] private string _manualUtilityAmount = "";
    [ObservableProperty] private string _manualUtilityDueDate = "";
    [ObservableProperty] private string _manualUtilityPaidOn = "";
    [ObservableProperty] private string _manualUtilityPaidAmount = "";
    [ObservableProperty] private string _utilityNotice = "";

    /// <summary>南方电网登录输入：手机号 + 短信验证码。</summary>
    [ObservableProperty] private string _csgPhone = "";
    [ObservableProperty] private string _csgSmsCode = "";

    /// <summary>国家电网登录输入：95598 账号 + 密码（登录成功后密码加密记住，用于会话过期时自动重登）。</summary>
    [ObservableProperty] private string _sgccAccount = "";
    [ObservableProperty] private string _sgccPassword = "";
    [ObservableProperty] private string _sgccLoginStatus = "";
    [ObservableProperty] private bool _sgccBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSgccLoginForm))]
    private bool _sgccLoggedIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSgccLoginForm))]
    [NotifyPropertyChangedFor(nameof(SgccAddButtonText))]
    private bool _sgccAddingAccount;
    [ObservableProperty] private string _sgccLoginSummary = "";
    [ObservableProperty] private string _selectedSgccLoginKey = "";
    [ObservableProperty] private string _selectedSgccAccountKey = "";

    public bool ShowSgccLoginForm => !SgccLoggedIn || SgccAddingAccount;
    public string SgccAddButtonText => SgccAddingAccount ? "取消" : "添加账号";

    /// <summary>南方电网短信验证码发送反馈与登录态。</summary>
    [ObservableProperty] private string _csgSmsButtonText = "获取验证码";
    [ObservableProperty] private bool _csgSmsCanSend = true;
    [ObservableProperty] private string _csgSmsStatus = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCsgLoginForm))]
    private bool _csgLoggedIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCsgLoginForm))]
    [NotifyPropertyChangedFor(nameof(CsgAddButtonText))]
    private bool _csgAddingAccount;
    [ObservableProperty] private string _csgLoginSummary = "";
    [ObservableProperty] private string _selectedCsgLoginKey = "";
    [ObservableProperty] private string _selectedCsgAccountKey = "";

    public bool ShowCsgLoginForm => !CsgLoggedIn || CsgAddingAccount;
    public string CsgAddButtonText => CsgAddingAccount ? "取消" : "添加账号";

    partial void OnSelectedSgccLoginKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedSgccLoginKey, StringComparison.Ordinal)) return;
        RebuildUtilityAccounts();
    }

    partial void OnSelectedCsgLoginKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedCsgLoginKey, StringComparison.Ordinal)) return;
        RebuildUtilityAccounts();
    }

    partial void OnSelectedSgccAccountKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedUtilityAccountId, StringComparison.Ordinal))
            SelectUtilityAccount(value);
    }

    partial void OnSelectedCsgAccountKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedUtilityAccountId, StringComparison.Ordinal))
            SelectUtilityAccount(value);
    }

    private bool _utilityOnlineBusy;

    public bool HasUtilityAccounts => UtilityAccounts.Count > 0;

    public bool ShowUtilityEmpty => UtilityAccounts.Count == 0;

    /// <summary>电网页概要：已接入户号数量，没接入时说明用途。</summary>
    public string UtilityPageSummary => UtilityAccounts.Count > 0
        ? $"已接入 {UtilityAccounts.Count} 个户号"
        : "南方电网 / 国家电网账单与缴费";

    /// <summary>启动时装载账单服务与已保存的账户；读盘失败只提示，不阻塞主界面。</summary>
    private void InitUtilities()
    {
        if (_utilitiesInitialized) return;
        _utilitiesInitialized = true;
        try
        {
            _utilitySync = UtilityHost.CreateDefault();
            _logins = new UtilityLoginStore(UtilityLoginStore.DefaultPath);
            // 抓取可能在线程池线程完成，列表回到 UI 线程重建
            _utilitySync.Changed += () => Dispatcher.UIThread.Post(RebuildUtilityAccounts);
            RebuildUtilityAccounts();
            RefreshUtilityLoginState();
            _ = TryAutoReloginSgccAsync();
        }
        catch (Exception ex)
        {
            UtilityNotice = "账单模块初始化失败：" + ex.Message;
        }
    }

    private void RebuildUtilityAccounts()
    {
        if (_utilitySync is null) return;
        _rebuildingUtilityAccounts = true;
        try
        {
            var runtimes = _utilitySync.Runtimes;
            var selectedId = _selectedUtilityAccountId;

            // 当前在某个平台 tab 时，先保证选中的户号属于该平台
            if (UtilityPanelTab is 0 or 1)
            {
                var current = runtimes.FirstOrDefault(r => r.Account.Id == selectedId);
                if (current is null || PanelTabForProvider(current.Account.ProviderId) != UtilityPanelTab)
                {
                    selectedId = runtimes
                        .Where(r => PanelTabForProvider(r.Account.ProviderId) == UtilityPanelTab)
                        .Select(r => r.Account.Id)
                        .FirstOrDefault() ?? selectedId;
                }
            }

            var (csgKey, csgAccountId) = RebuildProviderGroup(CsgUtilityProvider.ProviderId,
                runtimes, selectedId, CsgLoginAccountOptions, CsgUtilityAccounts);
            var (sgccKey, sgccAccountId) = RebuildProviderGroup(StateGridUtilityProvider.ProviderId,
                runtimes, selectedId, SgccLoginAccountOptions, SgccUtilityAccounts);
            RebuildProviderGroup("",
                runtimes, selectedId, null, ManualUtilityAccounts, manualOnly: true);

            SelectedCsgLoginKey = csgKey;
            SelectedSgccLoginKey = sgccKey;

            if (UtilityPanelTab == 0) selectedId = csgAccountId;
            else if (UtilityPanelTab == 1) selectedId = sgccAccountId;

            if (string.IsNullOrWhiteSpace(selectedId) || runtimes.All(r => r.Account.Id != selectedId))
                selectedId = runtimes.FirstOrDefault()?.Account.Id;
            if (!string.Equals(_selectedUtilityAccountId, selectedId, StringComparison.Ordinal))
                _utilityCalendarMonth = CurrentMonthStart();
            _selectedUtilityAccountId = selectedId;

            var items = runtimes.Select(r => BuildUtilityItem(r, selectedId)).ToList();
            UtilityAccounts.Clear();
            foreach (var item in items) UtilityAccounts.Add(item);

            SelectedSgccAccountKey = sgccAccountId;
            SelectedCsgAccountKey = csgAccountId;

            SelectedUtilityDetail = runtimes.FirstOrDefault(r => r.Account.Id == selectedId) is { } selected
                ? BuildUtilityDetail(selected)
                : null;

            OnPropertyChanged(nameof(HasUtilityAccounts));
            OnPropertyChanged(nameof(ShowUtilityEmpty));
            OnPropertyChanged(nameof(UtilityPageSummary));
            OnPropertyChanged(nameof(HasSelectedUtilityDetail));
            OnPropertyChanged(nameof(HasSelectedSgccDetail));
            OnPropertyChanged(nameof(HasSelectedCsgDetail));
            OnPropertyChanged(nameof(HasSelectedManualDetail));
            OnPropertyChanged(nameof(HasSgccAccounts));
            OnPropertyChanged(nameof(HasCsgAccounts));
            OnPropertyChanged(nameof(HasManualAccounts));
            RefreshUtilityLoginState();
        }
        finally
        {
            _rebuildingUtilityAccounts = false;
        }
    }

    /// <summary>
    /// 按「登录账号 → 户号」重建某平台的下拉数据；返回当前选中的登录账号 key 与户号 id。
    /// <paramref name="manualOnly"/> 时把所有非国网/非南网账户（手动 + 演示）归到手动记账页。
    /// </summary>
    private (string LoginKey, string AccountId) RebuildProviderGroup(
        string providerId,
        IReadOnlyList<UtilityAccountRuntime> allRuntimes,
        string? selectedAccountId,
        ObservableCollection<OptionItem>? loginOptions,
        ObservableCollection<UtilityAccountItemVm> accountItems,
        bool manualOnly = false)
    {
        var providerRuntimes = allRuntimes.Where(r => manualOnly
            ? PanelTabForProvider(r.Account.ProviderId) == 2
            : string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)).ToList();
        var groups = providerRuntimes
            .GroupBy(r => manualOnly ? "" : ResolveLoginAccountKey(r.Account))
            .ToList();
        if (groups.Count == 0)
        {
            loginOptions?.Clear();
            accountItems.Clear();
            return ("", "");
        }

        var selectedRuntime = providerRuntimes.FirstOrDefault(r =>
            string.Equals(r.Account.Id, selectedAccountId, StringComparison.Ordinal));
        var requestedKey = manualOnly ? "" : providerId == StateGridUtilityProvider.ProviderId
            ? _selectedSgccLoginKey : _selectedCsgLoginKey;
        var selectedKey = groups.Any(g => string.Equals(g.Key, requestedKey, StringComparison.Ordinal))
            ? requestedKey
            : selectedRuntime is not null ? ResolveLoginAccountKey(selectedRuntime.Account) : groups[0].Key;

        var selectedGroup = groups.First(g => string.Equals(g.Key, selectedKey, StringComparison.Ordinal));
        var selectedId = selectedRuntime is not null
                         && string.Equals(ResolveLoginAccountKey(selectedRuntime.Account), selectedKey, StringComparison.Ordinal)
            ? selectedRuntime.Account.Id
            : selectedGroup.First().Account.Id;

        if (loginOptions is not null)
        {
            loginOptions.Clear();
            foreach (var group in groups)
            {
                var key = group.Key;
                // 明确显示是哪条登录账号；旧账户没记登录账号时退回显示所属户号，不再用泛泛的「当前账号」
                var accountLabel = key.Length > 0
                    ? UtilityMask.Account(key)
                    : $"户号 {UtilityMask.Number(group.First().Account.AccountNo)}";
                loginOptions.Add(new OptionItem
                {
                    Label = accountLabel,
                    Value = key,
                    Meta = $"{group.Count()} 户",
                });
            }
        }

        accountItems.Clear();
        foreach (var runtime in selectedGroup)
        {
            accountItems.Add(BuildUtilityItem(runtime, selectedId));
        }
        return (selectedKey, selectedId);
    }

    /// <summary>旧账户没记所属登录账号时：平台只记住一个账号就归到它名下，否则归到“当前账号”。</summary>
    private string ResolveLoginAccountKey(UtilityAccount account)
    {
        var stored = (account.LoginAccount ?? "").Trim();
        if (stored.Length > 0) return stored;
        var known = _logins?.GetAccounts(account.ProviderId);
        return known is { Count: > 0 } ? known[0] : "";
    }

    /// <summary>切换水电燃气内的平台板块；切到某平台时自动选该平台下的第一个户号。</summary>
    public void SelectUtilityPanel(int tab)
    {
        if (tab is < 0 or > 1) return;
        UtilityPanelTab = tab;
        if (_utilitySync is null) return;
        var current = _utilitySync.Runtimes.FirstOrDefault(r => r.Account.Id == _selectedUtilityAccountId);
        if (current is null || PanelTabForProvider(current.Account.ProviderId) != tab)
        {
            _selectedUtilityAccountId = _utilitySync.Runtimes
                .Where(r => PanelTabForProvider(r.Account.ProviderId) == tab)
                .Select(r => r.Account.Id)
                .FirstOrDefault() ?? _selectedUtilityAccountId;
            _utilityCalendarMonth = CurrentMonthStart();
        }
        UtilityCalendarLoading = false;
        RebuildUtilityAccounts();
    }

    /// <summary>点某个账单卡片或平台户号选择条：切换到该户号并跳到对应的平台页面看完整信息。</summary>
    public void SelectUtilityAccount(string? id)
    {
        if (_utilitySync is null || string.IsNullOrWhiteSpace(id)) return;
        var runtime = _utilitySync.Runtimes.FirstOrDefault(r => r.Account.Id == id);
        if (runtime is null) return;
        _selectedUtilityAccountId = id;
        _utilityCalendarMonth = CurrentMonthStart();
        var loginKey = ResolveLoginAccountKey(runtime.Account);
        if (string.Equals(runtime.Account.ProviderId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            _selectedSgccLoginKey = loginKey;
        else if (string.Equals(runtime.Account.ProviderId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            _selectedCsgLoginKey = loginKey;
        var tab = PanelTabForProvider(runtime.Account.ProviderId);
        if (tab is 0 or 1) UtilityPanelTab = tab;
        UtilityCalendarLoading = false;
        UtilityDetailTab = 0;
        RebuildUtilityAccounts();
    }

    private static DateOnly CurrentMonthStart()
    {
        var now = DateTime.Now;
        return new DateOnly(now.Year, now.Month, 1);
    }

    /// <summary>逐日用电月历翻月：+1 下一月 / -1 上一月，不能翻到未来月份，最多回看 24 个月。</summary>
    public void ShiftUtilityCalendarMonth(int delta)
    {
        if (delta == 0 || UtilityCalendarLoading) return;
        var current = CurrentMonthStart();
        var target = _utilityCalendarMonth.AddMonths(delta);
        if (target > current) target = current;
        if (target < current.AddMonths(-24)) return;
        if (target == _utilityCalendarMonth) return;
        _utilityCalendarMonth = target;
        RebuildUtilityAccounts();
        _ = EnsureUtilityCalendarMonthLoadedAsync();
    }

    /// <summary>
    /// 翻到本地还没缓存的月份时按需向官方接口补拉该月逐日用电；
    /// 请求期间保持 <see cref="UtilityCalendarLoading"/> 为 true，让月历上方显示加载动画。
    /// </summary>
    private async Task EnsureUtilityCalendarMonthLoadedAsync()
    {
        var accountId = _selectedUtilityAccountId;
        var sync = _utilitySync;
        if (string.IsNullOrEmpty(accountId) || sync is null) return;
        var month = _utilityCalendarMonth;
        var runtime = sync.Runtimes.FirstOrDefault(r => string.Equals(r.Account.Id, accountId, StringComparison.Ordinal));
        if (runtime?.Snapshot?.DailyUsages?.Any(u => u.Date.Year == month.Year && u.Date.Month == month.Month) == true)
            return;
        if (!HasActiveSession(runtime?.Account.ProviderId ?? "")) return;

        UtilityCalendarLoading = true;
        try
        {
            // 成功后 sync.Changed 会触发 RebuildUtilityAccounts 刷新界面
            await sync.EnsureDailyMonthAsync(accountId, month);
        }
        catch (Exception ex) when (ex is UtilityProviderException or OperationCanceledException)
        {
            // 补拉失败就保持空白月历，用户可以稍后再翻一次或刷新全部
        }
        finally
        {
            if (string.Equals(_selectedUtilityAccountId, accountId, StringComparison.Ordinal))
                UtilityCalendarLoading = false;
        }
    }

    private static int PanelTabForProvider(string providerId)
    {
        if (string.Equals(providerId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(providerId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static UtilityAccountItemVm BuildUtilityItem(UtilityAccountRuntime runtime, string? selectedId = null)
    {
        var account = runtime.Account;
        var kind = KindLabel(account.Kind);
        var snapshot = runtime.Snapshot;
        var isDemo = string.Equals(account.ProviderId, "demo-electricity", StringComparison.OrdinalIgnoreCase);
        var maskedName = isDemo ? account.DisplayName : UtilityMask.Name(account.DisplayName);
        var title = account.DisplayName == kind ? kind : $"{maskedName} · {kind}";

        var accountLine = $"户号 {(isDemo ? account.AccountNo : UtilityMask.Number(account.AccountNo))}";
        var updated = snapshot is not null
            ? $"更新于 {snapshot.FetchedAt.LocalDateTime:MM-dd HH:mm}"
            : "";
        var region = isDemo ? account.Region ?? "" : UtilityMask.Address(account.Region);

        var primary = snapshot is null
            ? "还没有可用数据"
            : snapshot.CurrentBillAmount is { } bill
                ? $"{BillPeriodLabel(CurrentBillPeriodOf(snapshot), snapshot.FetchedAt)} {Money(bill)}"
                : snapshot.Balance is { } balanceValue
                    ? $"余额 {Money(balanceValue)}"
                    : "已同步";

        var parts = new List<string>();
        if (snapshot is not null)
        {
            if (snapshot.Balance is { } balance) parts.Add($"余额 {Money(balance)}");
            if (snapshot.Arrears is { } arrears) parts.Add($"欠费 {Money(arrears)}");
            if (snapshot.DueDate is { } due) parts.Add($"到期 {due:MM-dd}");
            if (snapshot.LastPaymentDate is { } paidOn)
            {
                parts.Add(snapshot.LastPaymentAmount is { } paidAmount
                    ? $"最近缴费 {paidOn:MM-dd} {Money(paidAmount)}"
                    : $"最近缴费 {paidOn:MM-dd}");
            }
        }

        var (status, tone) = StatusOf(runtime);
        var hint = UtilityMask.ScrubNumber(runtime.LastError, account.AccountNo);
        if (runtime.SessionState == UtilityAuthState.NeedsReauth && hint is null)
            hint = "登录已过期，请在对应平台重新登录";
        else if (runtime.SessionState == UtilityAuthState.Blocked && hint is null)
            hint = "登录态被上游拦截，请稍后再试";

        return new UtilityAccountItemVm
        {
            Id = account.Id,
            Title = title,
            AccountLine = accountLine,
            Updated = updated,
            Region = region,
            Primary = primary,
            Secondary = string.Join(" · ", parts),
            Status = status,
            GroupTab = PanelTabForProvider(account.ProviderId),
            StatusOk = tone == "ok",
            StatusWarn = tone == "warn",
            StatusDanger = tone == "danger",
            IsSelected = string.Equals(account.Id, selectedId, StringComparison.Ordinal),
            Hint = hint,
        };
    }

    private UtilityAccountDetailVm BuildUtilityDetail(UtilityAccountRuntime runtime)
    {
        var account = runtime.Account;
        var snapshot = runtime.Snapshot;
        var isDemo = string.Equals(account.ProviderId, "demo-electricity", StringComparison.OrdinalIgnoreCase);
        var kind = KindLabel(account.Kind);
        var maskedName = isDemo ? account.DisplayName : UtilityMask.Name(account.DisplayName);
        var title = account.DisplayName == kind ? kind : $"{maskedName} · {kind}";
        var accountLine = $"户号 {(isDemo ? account.AccountNo : UtilityMask.Number(account.AccountNo))}";
        var region = isDemo ? account.Region ?? "" : UtilityMask.Address(account.Region);
        var (status, tone) = StatusOf(runtime);

        var hint = UtilityMask.ScrubNumber(runtime.LastError, account.AccountNo) ?? "";
        if (runtime.SessionState == UtilityAuthState.NeedsReauth && hint.Length == 0)
            hint = "登录已过期，请在对应平台重新登录";
        else if (runtime.SessionState == UtilityAuthState.Blocked && hint.Length == 0)
            hint = "登录态被上游拦截，请稍后再试";

        var now = DateTime.Now;
        var points = BuildDailyPoints(snapshot);
        // 供应商给了官方年累计（如国网 dataInfo.totalEleNum，与官方 App「年累计电量」同口径、只含已出账月份）就直接用
        var yearUsage = snapshot?.YearUsageKwh is { } officialYearUsage && officialYearUsage > 0
            ? officialYearUsage
            : YearUsageValue(snapshot, points, now.Year);
        var yearUsageText = yearUsage is { } usageValue ? $"{usageValue:0.##} kWh" : "—";

        var today = DateOnly.FromDateTime(now);
        var currentMonth = new DateOnly(now.Year, now.Month, 1);
        var displayMonth = _utilityCalendarMonth > currentMonth ? currentMonth : _utilityCalendarMonth;

        // 月历与合计只看当前显示的那个月；其他月份的数据留着翻月时用
        var monthPoints = points
            .Where(p => p.Date.Year == displayMonth.Year && p.Date.Month == displayMonth.Month)
            .ToList();
        var peak = monthPoints.Count == 0 ? 0 : monthPoints.Max(p => p.Kwh);
        var monthKwh = monthPoints.Sum(p => p.Kwh);
        var monthCharge = monthPoints.Any(p => p.Charge is not null)
            ? monthPoints.Sum(p => p.Charge ?? 0)
            : (double?)null;
        var chargeSummary = monthCharge is { } dc ? $" · 电费 {dc:0.00} 元" : "";
        var dailySummary = monthPoints.Count > 0
            ? $"{monthPoints.Count} 天 · 合计 {monthKwh:0.##} kWh{chargeSummary} · 峰值 {peak:0.##} kWh"
            : "共 0 天记录";
        var legendMax = CalendarLegendMax(peak);
        var legendTicks = Enumerable.Range(0, 6)
            .Select(i => (legendMax * i / 5).ToString("0.##", CultureInfo.InvariantCulture))
            .ToList();
        var calendarCells = BuildCalendarCells(monthPoints, displayMonth, today);
        var tariffItems = BuildTariffItems(snapshot?.Tariff, displayMonth, monthCharge,
            snapshot?.Bills ?? Array.Empty<UtilityBill>());

        var bills = (snapshot?.Bills ?? Array.Empty<UtilityBill>())
            .OrderByDescending(b => b.Period, StringComparer.Ordinal)
            .Select(b =>
            {
                var usage = string.IsNullOrWhiteSpace(b.Note) ? "—" : b.Note!;
                var state = b.IsPaid
                    ? (b.PaidOn is { } paidOn ? $"已缴 {paidOn:MM-dd}" : "已缴")
                    : (b.DueDate is { } due ? $"到期 {due:MM-dd}" : "未标记缴费");
                return new UtilityDetailBillVm
                {
                    PeriodText = b.Period,
                    AmountText = Money(b.Amount),
                    UsageText = usage,
                    StatusText = state,
                };
            })
            .ToList();

        var payments = (snapshot?.Payments ?? Array.Empty<UtilityPayment>())
            .OrderByDescending(p => p.PaidOn)
            .Select(p => new UtilityDetailPaymentVm
            {
                DateText = p.PaidOn.ToString("yyyy-MM-dd"),
                AmountText = Money(p.Amount),
                NoteText = string.IsNullOrWhiteSpace(p.Period)
                    ? (string.IsNullOrWhiteSpace(p.Method) ? "缴费记录" : p.Method!)
                    : string.IsNullOrWhiteSpace(p.Method) ? $"{p.Period} 账期" : $"{p.Period} 账期 · {p.Method}",
            })
            .ToList();

        var source = snapshot?.Note ?? "";
        if (!isDemo && source.Length > 0)
        {
            if (account.Region.Length > 0) source = source.Replace(account.Region, region, StringComparison.Ordinal);
            if (account.DisplayName.Length > 0) source = source.Replace(account.DisplayName, maskedName, StringComparison.Ordinal);
            source = UtilityMask.ScrubNumber(source, account.AccountNo) ?? "";
        }
        if (string.IsNullOrWhiteSpace(source)) source = "—";

        var dueText = snapshot?.DueDate is { } dueDate ? dueDate.ToString("yyyy-MM-dd") : "—";
        var lastPayment = snapshot?.LastPaymentDate is { } paidDate
            ? (snapshot.LastPaymentAmount is { } paidAmount
                ? $"{paidDate:yyyy-MM-dd} · {Money(paidAmount)}"
                : paidDate.ToString("yyyy-MM-dd"))
            : "—";

        return new UtilityAccountDetailVm
        {
            Id = account.Id,
            ProviderId = account.ProviderId,
            GroupTab = PanelTabForProvider(account.ProviderId),
            Title = title,
            AccountLine = accountLine,
            Region = region.Length > 0 ? region : "—",
            Updated = snapshot is not null
                ? $"数据更新于 {snapshot.FetchedAt.LocalDateTime:yyyy-MM-dd HH:mm}"
                : "还没有可用数据",
            Status = status,
            StatusOk = tone == "ok",
            StatusWarn = tone == "warn",
            StatusDanger = tone == "danger",
            CurrentBillText = snapshot?.CurrentBillAmount is { } bill ? Money(bill) : "—",
            CurrentBillLabel = snapshot is not null && snapshot.CurrentBillAmount is not null
                ? BillPeriodLabel(CurrentBillPeriodOf(snapshot), snapshot.FetchedAt)
                : "最近账单",
            BalanceText = snapshot?.Balance is { } balance ? Money(balance) : "—",
            ArrearsText = snapshot?.Arrears is { } arrears ? Money(arrears) : "—",
            YearUsageText = yearUsageText,
            DueDateText = dueText,
            LastPaymentText = lastPayment,
            SourceText = source,
            Hint = hint,
            HasHint = hint.Length > 0,
            DailySummary = dailySummary,
            CalendarMonthText = $"{displayMonth:yyyy年M月}",
            CalendarCells = calendarCells,
            LegendTick0 = legendTicks[0],
            LegendTick1 = legendTicks[1],
            LegendTick2 = legendTicks[2],
            LegendTick3 = legendTicks[3],
            LegendTick4 = legendTicks[4],
            LegendTick5 = legendTicks[5],
            CanGoPrevMonth = displayMonth > currentMonth.AddMonths(-24),
            CanGoNextMonth = displayMonth < currentMonth,
            TariffItems = tariffItems,
            Bills = bills,
            Payments = payments,
        };
    }

    private static List<UtilityTariffItemVm> BuildTariffItems(
        ElectricityTariff? tariff, DateOnly displayMonth, double? monthCharge, IReadOnlyList<UtilityBill> bills)
    {
        var items = new List<UtilityTariffItemVm>();
        if (tariff?.Tier is { } tier)
            items.Add(new UtilityTariffItemVm { Label = "当前阶梯", Value = $"第 {tier} 档" });
        if (tariff?.UnitPrice is { } price)
            items.Add(new UtilityTariffItemVm { Label = "阶梯电价", Value = $"{price:0.####} 元/度" });
        else if (tariff?.AveragePrice is { } avg)
            items.Add(new UtilityTariffItemVm { Label = "综合电价", Value = $"{avg:0.####} 元/度" });
        if (tariff?.TierRemainingKwh is { } remaining)
            items.Add(new UtilityTariffItemVm { Label = "本档剩余电量", Value = $"{remaining:0.##} 度" });
        if (monthCharge is { } charge)
        {
            items.Add(new UtilityTariffItemVm { Label = $"{displayMonth.Month}月电费", Value = $"{charge:0.00} 元" });
        }
        else
        {
            var period = displayMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var bill = bills.FirstOrDefault(b => string.Equals(b.Period, period, StringComparison.Ordinal) && b.Amount > 0);
            if (bill is not null)
                items.Add(new UtilityTariffItemVm { Label = $"{displayMonth.Month}月电费", Value = $"{bill.Amount:0.00} 元" });
        }
        return items;
    }

    private sealed record UtilityDailyPoint(DateOnly Date, double Kwh, double? Charge, double? Temp);

    private static List<UtilityDailyPoint> BuildDailyPoints(ProviderSnapshot? snapshot)
    {
        var raw = new List<(DateOnly Date, double Kwh, double? Charge, double? Temp)>();
        if (snapshot?.DailyUsages is { Count: > 0 } usages)
        {
            raw.AddRange(usages.Select(u => (u.Date, u.Kwh, u.Charge, u.AvgTemperature)));
        }
        else if (snapshot is not null)
        {
            foreach (var reading in snapshot.Readings.Where(r =>
                         r.Kind == ReadingKind.Energy
                         && (r.MeterId.EndsWith(":month-day", StringComparison.Ordinal)
                             || r.MeterId.EndsWith(":day", StringComparison.Ordinal))))
            {
                raw.Add((DateOnly.FromDateTime(reading.At.LocalDateTime), reading.Value, null, null));
            }
        }

        return raw
            .GroupBy(r => r.Date)
            .Select(g =>
            {
                var charged = g.Any(x => x.Charge is not null);
                var temps = g.Where(x => x.Temp is not null).Select(x => x.Temp!.Value).ToList();
                return new UtilityDailyPoint(g.Key, g.Sum(x => x.Kwh),
                    charged ? g.Sum(x => x.Charge ?? 0) : null,
                    temps.Count > 0 ? temps.Average() : null);
            })
            .OrderBy(x => x.Date)
            .ToList();
    }

    /// <summary>
    /// 今年用电（没有官方年累计时的兜底）：已出账的月份按月度用电量相加，尚未出账的月份用逐日数据合计补上，避免同一月重复计算。
    /// </summary>
    private static double? YearUsageValue(ProviderSnapshot? snapshot, IReadOnlyList<UtilityDailyPoint> points, int year)
    {
        if (snapshot is null) return null;

        var billedByMonth = snapshot.Readings
            .Where(r => r.Kind == ReadingKind.Energy && r.MeterId.EndsWith(":month", StringComparison.Ordinal))
            .Select(r => (Date: r.At.LocalDateTime, r.Value))
            .Where(r => r.Date.Year == year)
            .GroupBy(r => r.Date.Month)
            .ToDictionary(g => g.Key, g => Math.Max(0, g.OrderByDescending(r => r.Date).First().Value));

        var dailyByMonth = points
            .Where(p => p.Date.Year == year)
            .GroupBy(p => p.Date.Month)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Kwh));

        var months = billedByMonth.Keys.Union(dailyByMonth.Keys).ToList();
        if (months.Count == 0) return null;

        double total = 0;
        foreach (var month in months)
            total += billedByMonth.TryGetValue(month, out var billed) ? billed : dailyByMonth[month];
        return total;
    }

    /// <summary>
    /// 日用电量配色：和图三一致，按 5 档离散取色（不是连续渐变）——
    /// 当月图例上限分成 5 段，每段 1/5 对应图例上的一个纯色：0 绿、0.2 黄绿、0.4 黄、0.6 橙、0.8 橙红、1 红。
    /// 颜色值取自参考截图实测像素。
    /// </summary>
    private static readonly (double T, uint R, uint G, uint B)[] CalendarHeatStops =
    {
        (0.0, 0x05, 0xE7, 0x5F),
        (0.2, 0xCE, 0xEB, 0x5D),
        (0.4, 0xFF, 0xE4, 0x21),
        (0.6, 0xFF, 0xB6, 0x00),
        (0.8, 0xFE, 0x46, 0x00),
        (1.0, 0xE1, 0x01, 0x35),
    };

    private static readonly IBrush CalendarDataForeground = new SolidColorBrush(Color.Parse("#1F2328"));
    private static readonly IBrush CalendarMutedForeground = new SolidColorBrush(Color.Parse("#8B94A3"));
    private static readonly IBrush CalendarNoDataBackground = new SolidColorBrush(Color.Parse("#247C8696"));

    private static double CalendarLegendMax(double maxKwh)
        => Math.Max(5, Math.Ceiling(maxKwh / 5.0) * 5.0);

    private static IBrush CalendarHeatBrush(double kwh, double legendMax)
    {
        // 按 5 等分落桶（floor），像图三一样 9.55 与 9.79 同色、10.06 起跳到黄色
        var bucket = legendMax <= 0
            ? 0
            : Math.Clamp((int)Math.Floor(kwh / legendMax * 5.0), 0, CalendarHeatStops.Length - 1);
        var stop = CalendarHeatStops[bucket];
        return new SolidColorBrush(Color.FromRgb((byte)stop.R, (byte)stop.G, (byte)stop.B));
    }

    private static List<UtilityCalendarCellVm> BuildCalendarCells(
        IReadOnlyList<UtilityDailyPoint> monthPoints, DateOnly month, DateOnly today)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        var offset = ((int)first.DayOfWeek + 6) % 7; // 周一作为第一列
        var byDate = monthPoints
            .GroupBy(p => p.Date)
            .ToDictionary(g => g.Key, g => g.First());
        var max = byDate.Count > 0 ? byDate.Values.Max(p => p.Kwh) : 0;
        var legendMax = CalendarLegendMax(max);

        var cells = new List<UtilityCalendarCellVm>(offset + days);
        for (var i = 0; i < offset; i++)
        {
            cells.Add(new UtilityCalendarCellVm
            {
                DayText = "",
                ValueText = "",
                TempText = "",
                ToolTipText = null,
                IsBlank = true,
            });
        }

        for (var day = 1; day <= days; day++)
        {
            var date = new DateOnly(month.Year, month.Month, day);
            var isToday = date == today;
            if (byDate.TryGetValue(date, out var point))
            {
                var temp = point.Temp is { } t ? $" · 均温 {t:0.#}℃" : "";
                var charge = point.Charge is { } fee ? $" · 电费 {fee:0.00} 元" : "";
                cells.Add(new UtilityCalendarCellVm
                {
                    DayText = day.ToString(CultureInfo.InvariantCulture),
                    ValueText = $"{point.Kwh:0.##} kWh",
                    TempText = point.Temp is { } avg ? $"{avg:0.#}℃" : (point.Charge is { } f ? $"{f:0.00}元" : ""),
                    ToolTipText = $"{date:yyyy-MM-dd} · {point.Kwh:0.##} kWh{temp}{charge}",
                    HasData = true,
                    IsToday = isToday,
                    Background = CalendarHeatBrush(point.Kwh, legendMax),
                    Foreground = CalendarDataForeground,
                });
            }
            else
            {
                var isPast = date < today;
                cells.Add(new UtilityCalendarCellVm
                {
                    DayText = day.ToString(CultureInfo.InvariantCulture),
                    ValueText = isPast ? "—" : "",
                    TempText = "",
                    ToolTipText = null,
                    IsToday = isToday,
                    Background = CalendarNoDataBackground,
                    Foreground = CalendarMutedForeground,
                });
            }
        }
        return cells;
    }

    private static string? CurrentBillPeriodOf(ProviderSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(snapshot.CurrentBillPeriod)
            ? snapshot.CurrentBillPeriod
            : snapshot.Bills.OrderByDescending(b => b.Period, StringComparer.Ordinal).FirstOrDefault()?.Period;

    private static string BillPeriodLabel(string? period, DateTimeOffset at)
    {
        var text = (period ?? "").Trim();
        if (text.Length >= 7
            && int.TryParse(text[..4], out var year)
            && int.TryParse(text.Substring(5, 2), out var month))
        {
            var now = at.LocalDateTime;
            if (year == now.Year && month == now.Month) return $"本期账单（{month}月）";
            var prev = now.AddMonths(-1);
            if (year == prev.Year && month == prev.Month) return $"上月账单（{month}月）";
            return year == now.Year ? $"{month}月账单" : $"{year}-{month:00} 账单";
        }
        return "最近账单";
    }

    private static (string Text, string Tone) StatusOf(UtilityAccountRuntime runtime)
    {
        if (runtime.IsBusy) return ("刷新中", "muted");
        if (runtime.SessionState == UtilityAuthState.Blocked) return ("已拦截", "danger");
        if (runtime.SessionState == UtilityAuthState.NeedsReauth) return ("需重新登录", "danger");
        if (runtime.SessionState == UtilityAuthState.Expiring) return ("即将过期", "warn");
        return runtime.Quality switch
        {
            UtilityDataQuality.Live => ("实时", "ok"),
            UtilityDataQuality.Manual => ("手动", "muted"),
            UtilityDataQuality.Cached => ("缓存", "muted"),
            UtilityDataQuality.Stale => ("已过期", "warn"),
            _ => ("未同步", "warn"),
        };
    }

    private static string KindLabel(UtilityKind kind) => kind switch
    {
        UtilityKind.Electricity => "电费",
        UtilityKind.Water => "水费",
        UtilityKind.Gas => "燃气费",
        UtilityKind.Broadband => "宽带",
        UtilityKind.Mobile => "话费",
        _ => "账单",
    };

    private static string Money(double value) => "¥" + value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>刷新所有账户（无视退避窗口）。结果与失败原因写到提示行，不弹窗。</summary>
    [RelayCommand]
    private async Task RefreshUtilitiesAsync()
    {
        if (_utilitySync is null) return;
        try
        {
            await _utilitySync.RefreshAllAsync(force: true);
            UtilityNotice = "已刷新全部账单";
        }
        catch (Exception ex)
        {
            UtilityNotice = "刷新失败：" + ex.Message;
        }
    }

    /// <summary>按已保存的登录记录与会话状态刷新两个平台的「已登录」界面。</summary>
    private void RefreshUtilityLoginState()
    {
        if (_utilitySync is null || _logins is null) return;
        var sgccAccounts = _logins.GetAccounts(StateGridUtilityProvider.ProviderId);
        var csgAccounts = _logins.GetAccounts(CsgUtilityProvider.ProviderId);
        var sgccActive = HasActiveSession(StateGridUtilityProvider.ProviderId);
        var csgActive = HasActiveSession(CsgUtilityProvider.ProviderId);

        SgccLoggedIn = sgccActive
                       || (sgccAccounts.Count > 0 && sgccAccounts.Any(a => _logins.HasPassword(StateGridUtilityProvider.ProviderId, a)));
        CsgLoggedIn = csgActive;
        SgccLoginSummary = LoginSummary(sgccAccounts, _selectedSgccLoginKey, "账号", StateGridUtilityProvider.ProviderId);
        CsgLoginSummary = LoginSummary(csgAccounts, _selectedCsgLoginKey, "手机号", CsgUtilityProvider.ProviderId);

        if (!SgccLoggedIn && SgccAccount.Length == 0 && sgccAccounts.Count > 0) SgccAccount = sgccAccounts[0];
        if (!CsgLoggedIn && CsgPhone.Length == 0 && csgAccounts.Count > 0) CsgPhone = csgAccounts[0];
    }

    private string LoginSummary(IReadOnlyList<string> accounts, string selectedKey, string kind, string providerId)
    {
        if (accounts.Count == 0)
        {
            var runtime = _utilitySync?.Runtimes.FirstOrDefault(r =>
                string.Equals(r.Account.Id, _selectedUtilityAccountId, StringComparison.Ordinal))
                ?? _utilitySync?.Runtimes.FirstOrDefault(r =>
                    string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
            return runtime is not null
                ? $"户号 {UtilityMask.Number(runtime.Account.AccountNo)}"
                : "凭据已加密保存在本机";
        }
        var current = !string.IsNullOrWhiteSpace(selectedKey) ? selectedKey : accounts[0];
        return accounts.Count > 1
            ? $"{kind} {UtilityMask.Account(current)} · 共 {accounts.Count} 个"
            : $"{kind} {UtilityMask.Account(current)}";
    }

    [RelayCommand]
    private void ToggleSgccAddAccount()
    {
        SgccAddingAccount = !SgccAddingAccount;
        SgccAccount = "";
        SgccPassword = "";
        SgccLoginStatus = "";
    }

    [RelayCommand]
    private void ToggleCsgAddAccount()
    {
        CsgAddingAccount = !CsgAddingAccount;
        StopCsgSmsCountdown();
        CsgPhone = "";
        CsgSmsCode = "";
        CsgSmsStatus = "";
    }

    private bool HasActiveSession(string providerId)
    {
        if (_utilitySync is null) return false;
        return _utilitySync.Runtimes.Any(r =>
            string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
            && r.SessionState is UtilityAuthState.Valid or UtilityAuthState.Expiring);
    }

    /// <summary>国网会话失效但本机有加密记住的密码时，启动后对每个记住的账号各自动重登一次。</summary>
    private async Task TryAutoReloginSgccAsync()
    {
        if (_utilitySync is null || _logins is null || _utilityAutoReloginTried) return;
        _utilityAutoReloginTried = true;
        try
        {
            foreach (var account in _logins.GetAccounts(StateGridUtilityProvider.ProviderId))
            {
                var needs = _utilitySync.Runtimes.Any(r =>
                    string.Equals(r.Account.ProviderId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ResolveLoginAccountKey(r.Account), account, StringComparison.OrdinalIgnoreCase)
                    && r.SessionState is UtilityAuthState.NeedsReauth or UtilityAuthState.Blocked);
                if (!needs) continue;
                var password = _logins.GetPassword(StateGridUtilityProvider.ProviderId, account);
                if (string.IsNullOrEmpty(password)) continue;
                await LoginSgccCoreAsync(account, password, fromAuto: true);
            }
        }
        catch
        {
            // 自动重登失败不阻塞界面，用户仍可在国家电网板块手动登录
        }
    }

    /// <summary>南网：发送短信登录验证码，按钮上给出「发送中 / 重新获取倒计时」反馈。</summary>
    [RelayCommand]
    private async Task SendCsgLoginCodeAsync()
    {
        if (_utilitySync is null || !CsgSmsCanSend) return;
        if (_utilitySync.Registry.Find(CsgUtilityProvider.ProviderId) is not CsgUtilityProvider provider)
        {
            CsgSmsStatus = "未见南方电网适配器";
            UtilityNotice = CsgSmsStatus;
            return;
        }
        var phone = CsgPhone.Trim();
        if (phone.Length == 0)
        {
            CsgSmsStatus = "请先填写手机号";
            UtilityNotice = CsgSmsStatus;
            return;
        }

        CsgSmsCanSend = false;
        CsgSmsButtonText = "发送中…";
        CsgSmsStatus = "正在发送验证码…";
        UtilityNotice = CsgSmsStatus;
        try
        {
            await provider.SendLoginCodeAsync(phone);
            CsgSmsStatus = "验证码已发送，请查收短信后填到下面";
            UtilityNotice = "验证码已发送，请查收短信后填到验证码框";
            StartCsgSmsCountdown(60);
        }
        catch (Exception ex)
        {
            CsgSmsStatus = "发送失败：" + ex.Message;
            UtilityNotice = "发送验证码失败：" + ex.Message;
            CsgSmsCanSend = true;
            CsgSmsButtonText = "获取验证码";
        }
    }

    private void StartCsgSmsCountdown(int seconds)
    {
        _csgSmsCountdown?.Cancel();
        var cts = new CancellationTokenSource();
        _csgSmsCountdown = cts;
        _ = RunCsgSmsCountdownAsync(seconds, cts);
    }

    private async Task RunCsgSmsCountdownAsync(int seconds, CancellationTokenSource cts)
    {
        try
        {
            for (var left = seconds; left > 0; left--)
            {
                CsgSmsButtonText = $"重新获取 ({left}s)";
                await Task.Delay(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (cts.IsCancellationRequested) return;
        CsgSmsCanSend = true;
        CsgSmsButtonText = "重新获取";
    }

    private void StopCsgSmsCountdown()
    {
        _csgSmsCountdown?.Cancel();
        _csgSmsCountdown = null;
        CsgSmsCanSend = true;
        CsgSmsButtonText = "获取验证码";
    }

    /// <summary>南网：短信验证码登录，自动添加该手机号下绑定的全部缴费号并抓取一次。</summary>
    [RelayCommand]
    private async Task LoginCsgAsync()
    {
        if (_utilitySync is null || _utilityOnlineBusy) return;
        if (_utilitySync.Registry.Find(CsgUtilityProvider.ProviderId) is not CsgUtilityProvider provider)
        {
            CsgSmsStatus = "未见南方电网适配器";
            UtilityNotice = CsgSmsStatus;
            return;
        }

        var phone = CsgPhone.Trim();
        var code = CsgSmsCode.Trim();
        if (phone.Length == 0 || code.Length == 0)
        {
            CsgSmsStatus = "请填写南网手机号和短信验证码";
            UtilityNotice = CsgSmsStatus;
            return;
        }

        _utilityOnlineBusy = true;
        CsgSmsStatus = "正在登录南方电网并读取缴费号…";
        UtilityNotice = CsgSmsStatus;
        try
        {
            var session = await provider.LoginWithSmsAsync(phone, code);
            var bound = await provider.DiscoverAccountsAsync(session);
            if (bound.Count == 0)
            {
                CsgSmsStatus = "该南网账号下没有绑定缴费号，请先到南方电网官网（95598.csg.cn）登录后绑定户号（南网在线小程序里绑定可能不生效）";
                UtilityNotice = CsgSmsStatus;
                return;
            }

            var credentials = new Dictionary<string, string>(session.Credentials, StringComparer.Ordinal);
            var added = 0;
            var firstAddedId = "";
            foreach (var item in bound)
            {
                var name = item.UserName.Length > 0 ? item.UserName : "南网电费";
                var region = item.Address.Length > 0 ? item.Address : item.AreaCode;
                var account = _utilitySync.AddAccount(new UtilityAccount("", CsgUtilityProvider.ProviderId,
                    UtilityKind.Electricity, name, item.AccountNumber, region) { LoginAccount = phone });
                if (firstAddedId.Length == 0) firstAddedId = account.Id;
                await _utilitySync.AuthorizeAsync(account.Id, AuthInput.Session(credentials));
                added++;
            }

            _logins?.Remember(CsgUtilityProvider.ProviderId, phone);
            _selectedCsgLoginKey = phone;
            if (firstAddedId.Length > 0) _selectedUtilityAccountId = firstAddedId;
            StopCsgSmsCountdown();
            CsgAddingAccount = false;
            CsgPhone = "";
            CsgSmsCode = "";
            CsgSmsStatus = "";
            UtilityNotice = $"南网登录成功，已绑定 {added} 个缴费号";
            RebuildUtilityAccounts();
        }
        catch (Exception ex)
        {
            CsgSmsStatus = "南网登录失败：" + ex.Message;
            UtilityNotice = CsgSmsStatus;
        }
        finally
        {
            _utilityOnlineBusy = false;
        }
    }

    /// <summary>国网：95598 账号密码登录，自动添加该账号下的户号并抓取一次。</summary>
    [RelayCommand]
    private async Task LoginSgccAsync()
    {
        if (_utilitySync is null)
        {
            SgccLoginStatus = "账单模块尚未就绪，请重新打开设置页再试";
            UtilityNotice = SgccLoginStatus;
            return;
        }
        if (_utilityOnlineBusy)
        {
            SgccLoginStatus = "正在登录国家电网，请稍候…";
            UtilityNotice = SgccLoginStatus;
            return;
        }
        var account = SgccAccount.Trim();
        var password = SgccPassword;
        if (account.Length == 0 || password.Length == 0)
        {
            SgccLoginStatus = "请填写国家电网账号和密码";
            UtilityNotice = SgccLoginStatus;
            return;
        }
        await LoginSgccCoreAsync(account, password, fromAuto: false);
    }

    private async Task LoginSgccCoreAsync(string account, string password, bool fromAuto)
    {
        if (_utilitySync is null || _utilityOnlineBusy) return;
        if (_utilitySync.Registry.Find(StateGridUtilityProvider.ProviderId) is not StateGridUtilityProvider provider)
        {
            if (!fromAuto)
            {
                SgccLoginStatus = "未见国家电网适配器";
                UtilityNotice = SgccLoginStatus;
            }
            return;
        }

        _utilityOnlineBusy = true;
        if (!fromAuto)
        {
            SgccBusy = true;
            SgccLoginStatus = "正在登录国家电网并读取户号（可能需要几秒）…";
            UtilityNotice = SgccLoginStatus;
        }

        try
        {
            var session = await provider.LoginAsync(account, password);
            var users = await provider.DiscoverAccountsAsync(session);
            if (users.Count == 0)
            {
                if (fromAuto) _logins?.ForgetPassword(StateGridUtilityProvider.ProviderId, account);
                else
                {
                    SgccLoginStatus = "该国家电网账号下没有绑定户号";
                    UtilityNotice = SgccLoginStatus;
                }
                return;
            }

            var credentials = session.ToCredentials();
            var added = 0;
            var firstAddedId = "";
            foreach (var user in users)
            {
                var name = user.Name.Length > 0 ? user.Name : "国网电费";
                var saved = _utilitySync.AddAccount(new UtilityAccount("", StateGridUtilityProvider.ProviderId,
                    UtilityKind.Electricity, name, user.ConsNoDst, user.ProNo) { LoginAccount = account });
                if (firstAddedId.Length == 0) firstAddedId = saved.Id;
                await _utilitySync.AuthorizeAsync(saved.Id, AuthInput.Session(credentials));
                added++;
            }

            // 记住账号；密码加密保存，会话过期时用来自动重登
            _logins?.Remember(StateGridUtilityProvider.ProviderId, account, password);
            if (!fromAuto)
            {
                _selectedSgccLoginKey = account;
                if (firstAddedId.Length > 0) _selectedUtilityAccountId = firstAddedId;
                SgccAddingAccount = false;
            }
            else if (_selectedSgccLoginKey.Length == 0)
            {
                _selectedSgccLoginKey = account;
            }
            SgccPassword = "";
            SgccLoginStatus = "";
            UtilityNotice = $"国网登录成功，已绑定 {added} 个户号";
            RebuildUtilityAccounts();
        }
        catch (Exception ex)
        {
            if (fromAuto)
            {
                // 网络超时这类临时故障不清除已记住的密码，下次启动还能自动重登
                if (ex is not UtilityTransientException)
                    _logins?.ForgetPassword(StateGridUtilityProvider.ProviderId, account);
            }
            else
            {
                SgccLoginStatus = "国网登录失败：" + ex.Message;
                UtilityNotice = SgccLoginStatus;
            }
        }
        finally
        {
            if (!fromAuto) SgccBusy = false;
            _utilityOnlineBusy = false;
        }
    }

    [RelayCommand]
    private void LogoutSgcc() => LogoutUtilityProvider(StateGridUtilityProvider.ProviderId);

    [RelayCommand]
    private void LogoutCsg() => LogoutUtilityProvider(CsgUtilityProvider.ProviderId);

    /// <summary>退出当前选中登录账号：清掉该账号的密码、名下户号与会话缓存；同平台的其他账号保留。</summary>
    private void LogoutUtilityProvider(string providerId)
    {
        var isSgcc = string.Equals(providerId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);
        var isCsg = string.Equals(providerId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);
        var key = isSgcc ? _selectedSgccLoginKey : _selectedCsgLoginKey;
        if (key.Length == 0) key = _logins?.GetAccount(providerId) ?? "";

        // 先按当前登录账号归属挑出要移除的户号，再清登录记录（旧数据没有 LoginAccount 时依赖记住的账号推断）
        var ids = _utilitySync?.Runtimes
            .Where(r => string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                        && (key.Length == 0
                            || string.Equals(ResolveLoginAccountKey(r.Account), key, StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.Account.Id)
            .ToList() ?? new List<string>();

        _logins?.Forget(providerId, key.Length > 0 ? key : null);

        var stillHasAccounts = false;
        if (_utilitySync is not null)
        {
            foreach (var id in ids) _utilitySync.RemoveAccount(id);

            if (isSgcc) _selectedSgccLoginKey = "";
            else if (isCsg) _selectedCsgLoginKey = "";

            stillHasAccounts = _utilitySync.Runtimes.Any(r =>
                string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
            if (!stillHasAccounts)
            {
                if (isSgcc)
                {
                    SgccAccount = "";
                    SgccPassword = "";
                    SgccLoginStatus = "";
                    SgccAddingAccount = false;
                }
                else if (isCsg)
                {
                    StopCsgSmsCountdown();
                    CsgPhone = "";
                    CsgSmsCode = "";
                    CsgSmsStatus = "";
                    CsgAddingAccount = false;
                }
            }
            else if (_utilitySync.Runtimes.All(r => r.Account.Id != _selectedUtilityAccountId))
            {
                _selectedUtilityAccountId = _utilitySync.Runtimes
                    .FirstOrDefault(r => string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                    ?.Account.Id;
            }
        }

        UtilityNotice = stillHasAccounts
            ? "已退出所选账号，并清除该账号的户号与凭据"
            : "已退出登录，并清除该账号的户号与凭据";
        RebuildUtilityAccounts();
    }

    /// <summary>手动记一笔：同名同户号的账户自动复用，同账期的账单按更新处理。</summary>
    [RelayCommand]
    private async Task SaveManualBillAsync()
    {
        if (_utilitySync is null) return;

        var name = ManualUtilityName.Trim();
        var accountNo = ManualUtilityAccountNo.Trim();
        if (name.Length == 0 || accountNo.Length == 0)
        {
            UtilityNotice = "请先填写名称和户号";
            return;
        }
        if (!TryParseMoney(ManualUtilityAmount, out var amount) || amount < 0)
        {
            UtilityNotice = "应缴金额格式不对，例如 128.50";
            return;
        }

        var period = ManualUtilityPeriod.Trim();
        if (period.Length == 0) period = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (!TryParseOptionalDate(ManualUtilityDueDate, out var dueDate))
        {
            UtilityNotice = "到期日格式不对，例如 2026-12-20";
            return;
        }
        if (!TryParseOptionalDate(ManualUtilityPaidOn, out var paidOn))
        {
            UtilityNotice = "实缴日期格式不对，例如 2026-12-15";
            return;
        }

        double? paidAmount = null;
        if (!string.IsNullOrWhiteSpace(ManualUtilityPaidAmount))
        {
            if (!TryParseMoney(ManualUtilityPaidAmount, out var manualPaid))
            {
                UtilityNotice = "实缴金额格式不对，例如 128.50";
                return;
            }
            paidAmount = manualPaid;
        }

        try
        {
            var kind = (UtilityKind)Math.Clamp(ManualUtilityKind, 0, 4);
            var account = _utilitySync.AddAccount(new UtilityAccount("", "manual", kind, name, accountNo, ""));
            var isPaid = paidOn is not null;
            var saved = await _utilitySync.RecordManualBillAsync(account.Id, new UtilityBill(
                "", account.Id, period, amount, dueDate, isPaid, paidOn,
                isPaid ? (paidAmount ?? amount) : null, 0, null));

            UtilityNotice = $"已记入 {name} {saved.Period}：{Money(saved.Amount)}"
                            + (saved is { IsPaid: true, PaidOn: { } paid } ? $"，{paid:MM-dd} 已缴" : "");
            ManualUtilityAmount = "";
            ManualUtilityDueDate = "";
            ManualUtilityPaidOn = "";
            ManualUtilityPaidAmount = "";
        }
        catch (Exception ex)
        {
            UtilityNotice = "保存失败：" + ex.Message;
        }
    }

    /// <summary>设置页列表里点「移除」。</summary>
    public void RemoveUtilityAccount(string? accountId)
    {
        if (_utilitySync is null || string.IsNullOrWhiteSpace(accountId)) return;
        if (_utilitySync.RemoveAccount(accountId)) UtilityNotice = "已移除账户";
    }

    private static bool TryParseMoney(string? text, out double value)
    {
        value = 0;
        var trimmed = (text ?? string.Empty).Trim()
            .Replace("¥", string.Empty, StringComparison.Ordinal)
            .Replace("￥", string.Empty, StringComparison.Ordinal)
            .Replace("元", string.Empty, StringComparison.Ordinal);
        if (trimmed.Length == 0) return false;
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
    }

    /// <summary>留空表示不填这个日期；填了就必须能解析成 yyyy-MM-dd 之类的日期。</summary>
    private static bool TryParseOptionalDate(string? text, out DateOnly? date)
    {
        date = null;
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;

        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt)
            || DateTime.TryParse(trimmed, CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.AllowWhiteSpaces, out dt))
        {
            date = DateOnly.FromDateTime(dt);
            return true;
        }
        return false;
    }
}
