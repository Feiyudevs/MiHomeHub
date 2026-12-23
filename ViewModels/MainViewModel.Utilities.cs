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
using MiHomeHub.Services;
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
    public bool HasAlias { get; init; }
    public bool IsSelected { get; set; }
    public bool ShowCheck { get; set; }
    public bool IsPrimary { get; set; }
    public string Label => Title;
    public object Value => Id;
    /// <summary>有别名时下拉里只显示别名，不再把户号挂在副标题上。</summary>
    public string? Meta => HasAlias ? null : AccountLine;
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
    /// <summary>当前阶梯所在的档位（1 起）；0 表示普通信息项、不上档位色。</summary>
    public int TierLevel { get; init; }
    public bool IsTierGreen => TierLevel == 1;
    public bool IsTierOrange => TierLevel == 2;
    public bool IsTierRed => TierLevel >= 3;
}

/// <summary>官方年度阶梯表里的一档：第一档 · 0–2400 度 · 0.4556 元/度。</summary>
public sealed class UtilityTariffTierVm
{
    public required string Name { get; init; }
    public required string RangeText { get; init; }
    public required string PriceText { get; init; }
    /// <summary>按档位上色：一档绿、二档橙、三档及以上红（颜色走主题语义色，见 UtilitiesPanelView 样式）。</summary>
    public int TierLevel { get; init; }
    public bool IsTierGreen => TierLevel == 1;
    public bool IsTierOrange => TierLevel == 2;
    public bool IsTierRed => TierLevel >= 3;
    public string LineText => string.IsNullOrEmpty(RangeText) ? $"{Name} · {PriceText}" : $"{Name} · {RangeText} · {PriceText}";
}

/// <summary>合并后的月度账单 / 缴费记录一行：官方账单 + 官方缴费流水 + 手动标记。</summary>
public sealed class UtilityDetailBillVm
{
    /// <summary>账期键（yyyy-MM）；纯缴费记录可能为空。</summary>
    public required string Period { get; init; }
    /// <summary>所属月份（yyyy-MM）：按账期归月，没有账期的缴费记录按缴费日期归月。</summary>
    public required string MonthKey { get; init; }
    /// <summary>网格卡片里的月份标题（如「12月」），账期缺失时退回日期文本。</summary>
    public string MonthText { get; init; } = "";
    public required string PeriodText { get; init; }
    public required string AmountText { get; init; }
    public required string UsageText { get; init; }
    public required string StatusText { get; init; }
    public required string StatusTip { get; init; }
    public bool IsPaid { get; init; }
    public bool IsUnpaid { get; init; }
    public bool IsManualPaid { get; init; }
    public bool CanMarkPaid { get; init; }
    public bool CanUnmarkPaid { get; init; }
    public bool CanTogglePaid => CanMarkPaid || CanUnmarkPaid;
    public string ActionText => IsPaid ? "取消标记" : "标为已缴费";
    /// <summary>用量摘要（如「用气 15 m³」「用电量 120 kWh」），卡片上单独成胶囊。</summary>
    public string UsagePrimaryText => SplitUsage().Primary;
    /// <summary>账期、表读数或缴费方式等附注。</summary>
    public string UsageSecondaryText => SplitUsage().Secondary;

    private (string Primary, string Secondary) SplitUsage()
    {
        var text = UsageText?.Trim() ?? "";
        if (text.Length == 0 || text == "—") return ("", "");
        var sep = text.IndexOf(" · ", StringComparison.Ordinal);
        return sep < 0 ? (text, "") : (text[..sep], text[(sep + 3)..]);
    }
}

/// <summary>账单总览里选中某个户号后的完整明细：概况、基本信息、逐日用电、月度账单与缴费记录。</summary>
public sealed class UtilityAccountDetailVm
{
    public required string Id { get; init; }
    public required string ProviderId { get; init; }
    public required string Title { get; init; }
    public required string AccountLine { get; init; }
    /// <summary>用户起的别名；空串表示还没起，显示默认脱敏称呼。</summary>
    public string Alias { get; init; } = "";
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
    /// <summary>「今年用电 / 今年用气 / 今年用水」按账单类型切换。</summary>
    public required string YearUsageLabel { get; init; }
    /// <summary>逐日用电页签只对电费户号显示；燃气没有逐日用量。</summary>
    public bool ShowDailyTab { get; init; } = true;
    /// <summary>气价/水价与电价共用一行卡片，标题按类型切换。</summary>
    public required string TariffTitle { get; init; }
    public required string LastPaymentText { get; init; }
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
    public required IReadOnlyList<UtilityTariffTierVm> TariffTiers { get; init; }
    public bool HasTariff => TariffItems.Count > 0;
    public bool ShowTariffCard => HasTariff;
    public bool HasTariffTiers => TariffTiers.Count > 0;
    public bool HasDaily => CalendarCells.Any(c => c.HasData);
    public bool ShowNoDaily => !HasDaily;
    /// <summary>当前选中的账单年份（年度翻看时只看该年的月度账单；没有任何记录时为 null）。</summary>
    public int? BillYear { get; init; }
    public required string BillYearText { get; init; }
    public bool HasBillYears { get; init; }
    public bool CanGoPrevBillYear { get; init; }
    public bool CanGoNextBillYear { get; init; }
    /// <summary>当前选中年份内的账单 / 缴费记录（按月份倒序）。</summary>
    public required IReadOnlyList<UtilityDetailBillVm> Bills { get; init; }
    public bool HasBills => Bills.Count > 0;
    public bool ShowNoBills => Bills.Count == 0;
    public required string NoBillsText { get; init; }
}

public partial class MainViewModel
{
    private UtilitySyncService? _utilitySync;
    private UtilityLoginStore? _logins;
    private bool _utilitiesInitialized;
    private bool _sgccAutoReloginRunning;
    /// <summary>每个国网账号上次自动重登的时间，避免登录失败时反复打 95598 消耗每日额度。</summary>
    private readonly Dictionary<string, DateTimeOffset> _sgccAutoReloginAttempts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SgccAutoReloginCooldown = TimeSpan.FromMinutes(5);
    private CancellationTokenSource? _csgSmsCountdown;
    private string? _selectedUtilityAccountId;
    private bool _rebuildingUtilityAccounts;
    /// <summary>逐日用电月历当前显示的月份（每月 1 号）。</summary>
    private DateOnly _utilityCalendarMonth = CurrentMonthStart();
    /// <summary>月度账单当前选中的年份；null 表示跟随最新一笔账单记录所在年份。</summary>
    private int? _utilityBillYear;
    /// <summary>本次会话里已经向供应商补拉过（或确认已有）的账单年份，避免反复请求。</summary>
    private readonly HashSet<int> _utilityBillLoadedYears = new();

    /// <summary>已配置的水电燃气户号（含演示与手动记录）。</summary>
    public ObservableCollection<UtilityAccountItemVm> UtilityAccounts { get; } = new();

    /// <summary>各平台 tab 下的登录账号与户号下拉（走项目自绘的 OptionPicker）。</summary>
    public ObservableCollection<OptionItem> SgccLoginAccountOptions { get; } = new();
    public ObservableCollection<OptionItem> CsgLoginAccountOptions { get; } = new();
    public ObservableCollection<OptionItem> GuizhouGasLoginAccountOptions { get; } = new();

    /// <summary>电网卡（首页 / 桌面）可选的户号：南网 + 国网全部电网户号，多于一个时卡片上显示下拉。</summary>
    public ObservableCollection<OptionItem> GridAccountOptions { get; } = new();

    public bool CanPickGridAccount => GridAccountOptions.Count > 1;

    /// <summary>电网卡当前显示 / 选中的户号 id；卡片下拉改它时切换并持久化选中户号。</summary>
    [ObservableProperty] private string _selectedGridAccountKey = "";

    partial void OnSelectedGridAccountKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedUtilityAccountId, StringComparison.Ordinal))
            SelectUtilityAccount(value);
    }

    /// <summary>当前选中登录账号下的户号（同一账号可能有多个户）。</summary>
    public ObservableCollection<UtilityAccountItemVm> SgccUtilityAccounts { get; } = new();
    public ObservableCollection<UtilityAccountItemVm> CsgUtilityAccounts { get; } = new();
    public ObservableCollection<UtilityAccountItemVm> GuizhouGasUtilityAccounts { get; } = new();
    public ObservableCollection<UtilityAccountItemVm> ManualUtilityAccounts { get; } = new();

    public bool HasSgccAccounts => SgccLoginAccountOptions.Count > 0;
    public bool HasCsgAccounts => CsgLoginAccountOptions.Count > 0;
    public bool HasGuizhouGasAccounts => GuizhouGasLoginAccountOptions.Count > 0;
    public bool HasManualAccounts => ManualUtilityAccounts.Count > 0;

    /// <summary>同一登录账号下有多个户号时才显示户号切换条；单户号时明细头里已经写着户号。</summary>
    public bool ShowSgccAccountPicker => SgccUtilityAccounts.Count > 1;
    public bool ShowCsgAccountPicker => CsgUtilityAccounts.Count > 1;
    public bool ShowGuizhouGasAccountPicker => GuizhouGasUtilityAccounts.Count > 1;

    /// <summary>手动记账的类型下拉：顺序与 <see cref="UtilityKind"/> 一致，交给项目自绘的 OptionPicker。</summary>
    public IReadOnlyList<OptionItem> UtilityKindOptions { get; } = new[]
    {
        new OptionItem { Label = "电费", Value = 0 },
        new OptionItem { Label = "水费", Value = 1 },
        new OptionItem { Label = "燃气费", Value = 2 },
        new OptionItem { Label = "宽带", Value = 3 },
        new OptionItem { Label = "话费", Value = 4 },
    };

    /// <summary>第三方页内当前选中的板块：0 南方电网 / 1 国家电网 / 2 贵州燃气。</summary>
    [ObservableProperty] private int _utilityPanelTab;

    /// <summary>逐日用电翻月补拉数据时为 true，界面据此显示加载动画。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoPrevUtilityMonth))]
    [NotifyPropertyChangedFor(nameof(CanGoNextUtilityMonth))]
    private bool _utilityCalendarLoading;

    public bool CanGoPrevUtilityMonth => !UtilityCalendarLoading && SelectedUtilityDetail?.CanGoPrevMonth == true;
    public bool CanGoNextUtilityMonth => !UtilityCalendarLoading && SelectedUtilityDetail?.CanGoNextMonth == true;

    /// <summary>月度账单跨年补拉该年数据时为 true，界面据此显示加载动画。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoPrevUtilityBillYear))]
    [NotifyPropertyChangedFor(nameof(CanGoNextUtilityBillYear))]
    private bool _utilityBillLoading;

    public bool CanGoPrevUtilityBillYear => !UtilityBillLoading && SelectedUtilityDetail?.CanGoPrevBillYear == true;
    public bool CanGoNextUtilityBillYear => !UtilityBillLoading && SelectedUtilityDetail?.CanGoNextBillYear == true;

    partial void OnSelectedUtilityDetailChanged(UtilityAccountDetailVm? value)
    {
        OnPropertyChanged(nameof(CanGoPrevUtilityMonth));
        OnPropertyChanged(nameof(CanGoNextUtilityMonth));
        OnPropertyChanged(nameof(CanGoPrevUtilityBillYear));
        OnPropertyChanged(nameof(CanGoNextUtilityBillYear));
        OnPropertyChanged(nameof(UtilityDetailTabIndex));
        OnPropertyChanged(nameof(IsUtilityDailyTabOn));
        OnPropertyChanged(nameof(IsUtilityBillTabOn));
        OnPropertyChanged(nameof(ShowUtilityDailyContent));
        OnPropertyChanged(nameof(ShowUtilityBillContent));
    }

    /// <summary>账单总览明细内的板块：0 逐日用电（默认）/ 1 年度账单；基本信息直接放在明细上方，不再单独占页签。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UtilityDetailTabIndex))]
    [NotifyPropertyChangedFor(nameof(IsUtilityDailyTabOn))]
    [NotifyPropertyChangedFor(nameof(IsUtilityBillTabOn))]
    [NotifyPropertyChangedFor(nameof(ShowUtilityDailyContent))]
    [NotifyPropertyChangedFor(nameof(ShowUtilityBillContent))]
    private int _utilityDetailTab;

    /// <summary>燃气等没有逐日用量的户号不显示页签条，滑块下标按 0 定位即可。</summary>
    public int UtilityDetailTabIndex =>
        SelectedUtilityDetail?.ShowDailyTab == false ? 0 : UtilityDetailTab;

    /// <summary>「逐日用电」页签亮起：有逐日数据的户号停在默认页。</summary>
    public bool IsUtilityDailyTabOn =>
        SelectedUtilityDetail?.ShowDailyTab != false && UtilityDetailTab == 0;

    /// <summary>「年度账单」页签亮起：停在年度账单，或燃气这类没有逐日数据的户号直接落在年度账单。</summary>
    public bool IsUtilityBillTabOn =>
        SelectedUtilityDetail?.ShowDailyTab == false || UtilityDetailTab == 1;

    /// <summary>逐日用电板块可见：电费户号默认展示。</summary>
    public bool ShowUtilityDailyContent =>
        SelectedUtilityDetail?.ShowDailyTab != false && UtilityDetailTab == 0;

    /// <summary>年度账单板块可见：切到年度账单，或燃气这类没有逐日数据的户号直接展示。</summary>
    public bool ShowUtilityBillContent =>
        SelectedUtilityDetail?.ShowDailyTab == false || UtilityDetailTab == 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedUtilityDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedSgccDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedCsgDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedGasDetail))]
    [NotifyPropertyChangedFor(nameof(HasSelectedManualDetail))]
    private UtilityAccountDetailVm? _selectedUtilityDetail;

    public bool HasSelectedUtilityDetail => SelectedUtilityDetail is not null;
    public bool HasSelectedCsgDetail => SelectedUtilityDetail?.GroupTab == 0;
    public bool HasSelectedSgccDetail => SelectedUtilityDetail?.GroupTab == 1;
    public bool HasSelectedGasDetail => SelectedUtilityDetail?.GroupTab == 2;
    public bool HasSelectedManualDetail => SelectedUtilityDetail?.GroupTab == 3;

    /// <summary>明细标题旁改别名：编辑中显示输入框，保存后写进账户配置并同步所有下拉。</summary>
    [ObservableProperty] private bool _utilityAliasEditing;
    [ObservableProperty] private string _utilityAliasInput = "";

    [RelayCommand]
    private void BeginEditUtilityAlias()
    {
        if (SelectedUtilityDetail is not { } detail) return;
        UtilityAliasInput = detail.Alias;
        UtilityAliasEditing = true;
    }

    [RelayCommand]
    private void CancelEditUtilityAlias()
    {
        UtilityAliasEditing = false;
        UtilityAliasInput = "";
    }

    [RelayCommand]
    private void SaveUtilityAlias()
    {
        if (!UtilityAliasEditing) return;
        var id = _selectedUtilityAccountId;
        var alias = (UtilityAliasInput ?? "").Trim();
        UtilityAliasEditing = false;
        UtilityAliasInput = "";
        if (string.IsNullOrWhiteSpace(id)) return;
        if (_utilitySync?.SetAccountAlias(id, alias) == true)
            UtilityNotice = alias.Length > 0 ? "别名已保存" : "已清除别名";
        RebuildUtilityAccounts();
    }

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

    /// <summary>国网密码是否明文显示；小眼睛点一下切换，默认掩码。</summary>
    [ObservableProperty] private bool _showSgccPassword;

    /// <summary>直接绑 TextBox.PasswordChar：明文给 '\0'，掩码给 ●。</summary>
    public char SgccPasswordMask => ShowSgccPassword ? '\0' : '●';

    partial void OnShowSgccPasswordChanged(bool value) => OnPropertyChanged(nameof(SgccPasswordMask));

    [RelayCommand]
    private void ToggleShowSgccPassword() => ShowSgccPassword = !ShowSgccPassword;
    [ObservableProperty] private string _sgccLoginStatus = "";
    [ObservableProperty] private bool _sgccBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSgccLoginForm))]
    private bool _sgccLoggedIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSgccLoginForm))]
    [NotifyPropertyChangedFor(nameof(SgccAddButtonText))]
    private bool _sgccAddingAccount;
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
    [ObservableProperty] private string _selectedCsgLoginKey = "";
    [ObservableProperty] private string _selectedCsgAccountKey = "";

    public bool ShowCsgLoginForm => !CsgLoggedIn || CsgAddingAccount;
    public string CsgAddButtonText => CsgAddingAccount ? "取消" : "添加账号";

    /// <summary>贵州燃气：微信授权链接固定，用户把跳转后的链接粘回来换登录态。</summary>
    [ObservableProperty] private string _guizhouGasAuthorizeUrl = GuizhouGasUtilityProvider.BuildAuthorizeUrl();
    [ObservableProperty] private string _guizhouGasCallbackInput = "";
    [ObservableProperty] private string _guizhouGasStatus = "";
    [ObservableProperty] private bool _guizhouGasBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGuizhouGasLoginForm))]
    private bool _guizhouGasLoggedIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGuizhouGasLoginForm))]
    [NotifyPropertyChangedFor(nameof(GuizhouGasAddButtonText))]
    private bool _guizhouGasAddingAccount;
    [ObservableProperty] private string _selectedGuizhouGasLoginKey = "";
    [ObservableProperty] private string _selectedGuizhouGasAccountKey = "";

    public bool ShowGuizhouGasLoginForm => !GuizhouGasLoggedIn || GuizhouGasAddingAccount;
    public string GuizhouGasAddButtonText => GuizhouGasAddingAccount ? "取消" : "添加账号";

    partial void OnSelectedGuizhouGasLoginKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedGuizhouGasLoginKey, StringComparison.Ordinal)) return;
        RebuildUtilityAccounts();
    }

    partial void OnSelectedGuizhouGasAccountKeyChanged(string value)
    {
        if (_rebuildingUtilityAccounts || string.IsNullOrWhiteSpace(value)) return;
        if (!string.Equals(value, _selectedUtilityAccountId, StringComparison.Ordinal))
            SelectUtilityAccount(value);
    }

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

    /// <summary>启动时装载账单服务与已保存的账户；读盘失败只提示，不阻塞主界面。</summary>
    private void InitUtilities()
    {
        // 水电燃气（含电网卡）属于开发模式功能：关闭时不启动账单同步，重新打开时再补初始化
        if (_utilitiesInitialized || !DeveloperEntriesVisible) return;
        _utilitiesInitialized = true;
        try
        {
            _utilitySync = UtilityHost.CreateDefault();
            _logins = new UtilityLoginStore(UtilityLoginStore.DefaultPath);
            // 恢复上次选中的户号（以及它所属的平台页）：找不到时回落为第一个
            var savedAccountId = AppSettingsStore.UtilitySelectedAccountId;
            var savedRuntime = savedAccountId.Length > 0
                ? _utilitySync.Runtimes.FirstOrDefault(r => string.Equals(r.Account.Id, savedAccountId, StringComparison.Ordinal))
                : null;
            if (savedRuntime is not null)
            {
                _selectedUtilityAccountId = savedRuntime.Account.Id;
                var savedTab = PanelTabForProvider(savedRuntime.Account.ProviderId);
                if (savedTab is 0 or 1 or 2) UtilityPanelTab = savedTab;
            }
            // 抓取可能在线程池线程完成，列表回到 UI 线程重建
            _utilitySync.Changed += OnUtilitySyncChanged;
            RebuildUtilityAccounts();
            RefreshUtilityLoginState();
            // 启动后先恢复失效的国网登录态，再按缓存展示、后台补拉一次过期的在线账单
            _ = RefreshUtilitiesIfStaleAsync();
        }
        catch (Exception ex)
        {
            UtilityNotice = "账单模块初始化失败：" + ex.Message;
        }
    }

    /// <summary>户号别名（空串表示没起别名）。</summary>
    private static string AccountAlias(UtilityAccount account) => (account.Alias ?? "").Trim();

    /// <summary>南方电网 / 国家电网这两个「电网」来源（首页电网卡只认这两个平台）。</summary>
    private static bool IsGridProvider(string? providerId) =>
        string.Equals(providerId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(providerId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);

    /// <summary>电网卡提示里的户号称呼：有别名用别名，没有才写当前户号。</summary>
    private static string GridAccountCaption(UtilityAccount account)
    {
        var alias = AccountAlias(account);
        return alias.Length > 0 ? alias : $"当前户号 {UtilityMask.Number(account.AccountNo)}";
    }

    /// <summary>电网账户下拉里的来源短名（南网 / 国网）。</summary>
    private static string GridProviderShortName(string? providerId) =>
        string.Equals(providerId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase) ? "南网"
        : string.Equals(providerId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase) ? "国网"
        : "";

    /// <summary>
    /// 电网卡当前显示 / 选择的电网户号：优先用户选中的电网户号（首页 / 桌面下拉和电网页共用同一份），
    /// 没选中电网户号时挑第一个有逐日数据的，再没有就取第一个电网户号。
    /// </summary>
    private UtilityAccountRuntime? PickGridRuntime(IReadOnlyList<UtilityAccountRuntime> gridRuntimes)
    {
        if (gridRuntimes.Count == 0) return null;
        if (!string.IsNullOrEmpty(_selectedUtilityAccountId))
        {
            var picked = gridRuntimes.FirstOrDefault(r =>
                string.Equals(r.Account.Id, _selectedUtilityAccountId, StringComparison.Ordinal));
            if (picked is not null) return picked;
        }
        return gridRuntimes.FirstOrDefault(r => BuildDailyPoints(r.Snapshot).Count > 0) ?? gridRuntimes[0];
    }

    private string _utilityTrendSignature = "";

    /// <summary>电网登录、退出、刷新或切换户号后，让首页 / 桌面的「电网」卡换成最新数据。</summary>
    private void SyncTrendCardsFromUtilities()
    {
        if (_utilitySync is null) return;
        var signature = string.Join("|", _utilitySync.Runtimes
            .Where(r => IsGridProvider(r.Account.ProviderId))
            .Select(r => $"{r.Account.Id}:{r.Snapshot?.FetchedAt.UtcTicks}:{r.Snapshot?.DailyUsages?.Count ?? 0}:{r.Quality}:{r.SessionState}"));
        signature += "|" + (_selectedUtilityAccountId ?? "");
        signature += "|" + string.Join(",", _utilitySync.Runtimes
            .Where(r => IsGridProvider(r.Account.ProviderId))
            .Select(r => $"{r.Account.Id}:{AccountAlias(r.Account)}"));
        if (signature == _utilityTrendSignature) return;
        _utilityTrendSignature = signature;
        Dispatcher.UIThread.Post(RefreshTrendCards, DispatcherPriority.Background);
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
            if (UtilityPanelTab is 0 or 1 or 2)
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
            var (gasKey, gasAccountId) = RebuildProviderGroup(GuizhouGasUtilityProvider.ProviderId,
                runtimes, selectedId, GuizhouGasLoginAccountOptions, GuizhouGasUtilityAccounts);
            RebuildProviderGroup("",
                runtimes, selectedId, null, ManualUtilityAccounts, manualOnly: true);

            SelectedCsgLoginKey = csgKey;
            SelectedSgccLoginKey = sgccKey;
            SelectedGuizhouGasLoginKey = gasKey;

            if (UtilityPanelTab == 0) selectedId = csgAccountId;
            else if (UtilityPanelTab == 1) selectedId = sgccAccountId;
            else if (UtilityPanelTab == 2) selectedId = gasAccountId;

            if (string.IsNullOrWhiteSpace(selectedId) || runtimes.All(r => r.Account.Id != selectedId))
                selectedId = runtimes.FirstOrDefault()?.Account.Id;
            if (!string.Equals(_selectedUtilityAccountId, selectedId, StringComparison.Ordinal))
            {
                _utilityCalendarMonth = CurrentMonthStart();
                _utilityBillYear = null;
                _utilityBillLoadedYears.Clear();
                UtilityBillLoading = false;
                UtilityAliasEditing = false;
                UtilityAliasInput = "";
            }
            _selectedUtilityAccountId = selectedId;
            if (!string.IsNullOrEmpty(selectedId))
                AppSettingsStore.SetUtilitySelectedAccountId(selectedId);

            // 电网卡账户下拉：列出南网 + 国网全部户号，卡片当前显示哪个就选中哪个
            var gridRuntimes = runtimes.Where(r => IsGridProvider(r.Account.ProviderId)).ToList();
            GridAccountOptions.Clear();
            foreach (var gridRuntime in gridRuntimes)
            {
                var gridAlias = AccountAlias(gridRuntime.Account);
                GridAccountOptions.Add(new OptionItem
                {
                    Label = gridAlias.Length > 0 ? gridAlias : UtilityMask.Number(gridRuntime.Account.AccountNo),
                    Value = gridRuntime.Account.Id,
                    Meta = GridProviderShortName(gridRuntime.Account.ProviderId),
                });
            }
            SelectedGridAccountKey = PickGridRuntime(gridRuntimes)?.Account.Id ?? "";
            OnPropertyChanged(nameof(CanPickGridAccount));

            var items = runtimes.Select(r => BuildUtilityItem(r, selectedId)).ToList();
            UtilityAccounts.Clear();
            foreach (var item in items) UtilityAccounts.Add(item);

            SelectedSgccAccountKey = sgccAccountId;
            SelectedCsgAccountKey = csgAccountId;
            SelectedGuizhouGasAccountKey = gasAccountId;

            SelectedUtilityDetail = runtimes.FirstOrDefault(r => r.Account.Id == selectedId) is { } selected
                ? BuildUtilityDetail(selected)
                : null;

            OnPropertyChanged(nameof(HasUtilityAccounts));
            OnPropertyChanged(nameof(ShowUtilityEmpty));
            OnPropertyChanged(nameof(HasSelectedUtilityDetail));
            OnPropertyChanged(nameof(HasSelectedSgccDetail));
            OnPropertyChanged(nameof(HasSelectedCsgDetail));
            OnPropertyChanged(nameof(HasSelectedGasDetail));
            OnPropertyChanged(nameof(HasSelectedManualDetail));
            OnPropertyChanged(nameof(HasSgccAccounts));
            OnPropertyChanged(nameof(HasCsgAccounts));
            OnPropertyChanged(nameof(HasGuizhouGasAccounts));
            OnPropertyChanged(nameof(HasManualAccounts));
            OnPropertyChanged(nameof(ShowSgccAccountPicker));
            OnPropertyChanged(nameof(ShowCsgAccountPicker));
            OnPropertyChanged(nameof(ShowGuizhouGasAccountPicker));
            RefreshUtilityLoginState();
        }
        finally
        {
            _rebuildingUtilityAccounts = false;
        }
        SyncTrendCardsFromUtilities();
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
            ? PanelTabForProvider(r.Account.ProviderId) >= 3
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
            ? _selectedSgccLoginKey
            : providerId == GuizhouGasUtilityProvider.ProviderId
                ? _selectedGuizhouGasLoginKey
                : _selectedCsgLoginKey;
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
                    ? (string.Equals(providerId, GuizhouGasUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)
                        ? "微信 " + UtilityMask.Account(key)
                        : UtilityMask.Account(key))
                    : group.First().Account is var firstAccount && AccountAlias(firstAccount) is { Length: > 0 } alias
                        ? alias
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
        if (!DeveloperEntriesVisible || tab is < 0 or > 2) return;
        UtilityPanelTab = tab;
        UtilityAliasEditing = false;
        UtilityAliasInput = "";
        if (_utilitySync is null) return;
        var current = _utilitySync.Runtimes.FirstOrDefault(r => r.Account.Id == _selectedUtilityAccountId);
        if (current is null || PanelTabForProvider(current.Account.ProviderId) != tab)
        {
            _selectedUtilityAccountId = _utilitySync.Runtimes
                .Where(r => PanelTabForProvider(r.Account.ProviderId) == tab)
                .Select(r => r.Account.Id)
                .FirstOrDefault() ?? _selectedUtilityAccountId;
            if (!string.IsNullOrEmpty(_selectedUtilityAccountId))
                AppSettingsStore.SetUtilitySelectedAccountId(_selectedUtilityAccountId);
            _utilityCalendarMonth = CurrentMonthStart();
            _utilityBillYear = null;
            _utilityBillLoadedYears.Clear();
        }
        UtilityCalendarLoading = false;
        UtilityBillLoading = false;
        RebuildUtilityAccounts();
    }

    /// <summary>点某个账单卡片或平台户号选择条：切换到该户号并跳到对应的平台页面看完整信息。</summary>
    public void SelectUtilityAccount(string? id)
    {
        if (_utilitySync is null || string.IsNullOrWhiteSpace(id)) return;
        var runtime = _utilitySync.Runtimes.FirstOrDefault(r => r.Account.Id == id);
        if (runtime is null) return;
        UtilityAliasEditing = false;
        UtilityAliasInput = "";
        _selectedUtilityAccountId = id;
        AppSettingsStore.SetUtilitySelectedAccountId(id);
        _utilityCalendarMonth = CurrentMonthStart();
        _utilityBillYear = null;
        _utilityBillLoadedYears.Clear();
        var loginKey = ResolveLoginAccountKey(runtime.Account);
        if (string.Equals(runtime.Account.ProviderId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            _selectedSgccLoginKey = loginKey;
        else if (string.Equals(runtime.Account.ProviderId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            _selectedCsgLoginKey = loginKey;
        else if (string.Equals(runtime.Account.ProviderId, GuizhouGasUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            _selectedGuizhouGasLoginKey = loginKey;
        var tab = PanelTabForProvider(runtime.Account.ProviderId);
        if (tab is 0 or 1 or 2) UtilityPanelTab = tab;
        UtilityCalendarLoading = false;
        UtilityBillLoading = false;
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
    /// 月度账单翻年：+1 下一年 / -1 上一年；边界是最早可查年份到最新一笔账单记录所在年份，
    /// 翻到本地还没缓存的年份时按需补拉该年账单。
    /// </summary>
    public void ShiftUtilityBillYear(int delta)
    {
        if (delta == 0 || UtilityBillLoading) return;
        if (SelectedUtilityDetail?.BillYear is not { } year) return;
        if (delta < 0 && !CanGoPrevUtilityBillYear) return;
        if (delta > 0 && !CanGoNextUtilityBillYear) return;
        var target = year + delta;
        _utilityBillYear = target;
        RebuildUtilityAccounts();
        _ = EnsureUtilityBillYearLoadedAsync(target);
    }

    /// <summary>
    /// 账单翻到本地还没缓存的年份时按需向官方接口补拉该年账单与缴费流水；
    /// 请求期间保持 <see cref="UtilityBillLoading"/> 为 true，让月度账单上方显示加载动画。
    /// </summary>
    private async Task EnsureUtilityBillYearLoadedAsync(int year)
    {
        var accountId = _selectedUtilityAccountId;
        var sync = _utilitySync;
        if (string.IsNullOrEmpty(accountId) || sync is null) return;
        var runtime = sync.FindRuntime(accountId);
        if (runtime is null) return;
        if (!sync.Registry.TryFind(runtime.Account.ProviderId, out var provider)
            || provider is not IUtilityBillHistoryProvider)
            return;
        if (_utilityBillLoadedYears.Contains(year)) return;
        if (!HasActiveSession(runtime.Account.ProviderId)) return;
        if (UtilityBillLoading) return;

        UtilityBillLoading = true;
        try
        {
            // 成功后 sync.Changed 会触发 RebuildUtilityAccounts 刷新界面
            var ok = await sync.EnsureBillYearAsync(accountId, year);
            if (ok) _utilityBillLoadedYears.Add(year);
        }
        catch (Exception ex) when (ex is UtilityProviderException or OperationCanceledException)
        {
            // 补拉失败就保持空白年份，用户可以稍后再翻一次或刷新全部
        }
        finally
        {
            if (string.Equals(_selectedUtilityAccountId, accountId, StringComparison.Ordinal))
                UtilityBillLoading = false;
        }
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
        if (string.Equals(providerId, GuizhouGasUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private static UtilityAccountItemVm BuildUtilityItem(UtilityAccountRuntime runtime, string? selectedId = null)
    {
        var account = runtime.Account;
        var kind = KindLabel(account.Kind);
        var snapshot = runtime.Snapshot;
        var isDemo = string.Equals(account.ProviderId, "demo-electricity", StringComparison.OrdinalIgnoreCase);
        var maskedName = isDemo ? account.DisplayName : UtilityMask.Name(account.DisplayName);
        var alias = AccountAlias(account);
        var title = alias.Length > 0 ? alias : account.DisplayName == kind ? kind : $"{maskedName} · {kind}";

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
            HasAlias = alias.Length > 0,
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
        var alias = AccountAlias(account);
        var title = alias.Length > 0 ? alias : account.DisplayName == kind ? kind : $"{maskedName} · {kind}";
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
        var isGas = account.Kind == UtilityKind.Gas;
        var isWater = account.Kind == UtilityKind.Water;
        var usageUnit = isGas || isWater ? "m³" : "kWh";
        var yearUsageText = yearUsage is { } usageValue ? $"{usageValue:0.##} {usageUnit}" : "—";
        var yearUsageLabel = isGas ? "今年用气" : isWater ? "今年用水" : "今年用电";
        var tariffTitle = isGas ? "气价与阶梯计费" : isWater ? "水价与阶梯计费" : "电价与阶梯计费";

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
        var legendMax = UtilityHeatScale.LegendMax(peak);
        var legendTicks = Enumerable.Range(0, 6)
            .Select(i => (legendMax * i / 5).ToString("0.##", CultureInfo.InvariantCulture))
            .ToList();
        var calendarCells = BuildCalendarCells(monthPoints, displayMonth, today);
        var tariff = ResolveUtilityTariff(runtime);
        var tariffItems = BuildTariffItems(tariff, account.Kind);
        var tariffTiers = BuildTariffTiers(tariff, account.Kind);

        var manualMarks = _utilitySync?.GetPaidMarks(account.Id) ?? EmptyPaidMarks;
        var allBills = BuildBillRecords(account, snapshot, manualMarks);

        // 月度账单按年查看：范围最近 5 个自然年（联网户号可按年补拉历史）或已有记录年份，默认落在最新一年
        var supportsBillHistory = runtime.SessionState is UtilityAuthState.Valid or UtilityAuthState.Expiring
            && _utilitySync is not null
            && _utilitySync.Registry.Find(account.ProviderId) is IUtilityBillHistoryProvider;
        var billFloorYear = supportsBillHistory
            ? now.Year - (UtilitySyncService.BillHistoryYears - 1)
            : (int?)null;
        var billRange = ResolveBillYear(allBills, _utilityBillYear, billFloorYear);
        var billYear = billRange.Year;
        var bills = billYear is { } shownYear
            ? allBills.Where(b => TryParseMonth(b.MonthKey)?.Year == shownYear).ToList()
            : new List<UtilityDetailBillVm>();

        // 手动标已缴费也算最近缴费，基本信息里不会还显示「—」
        var lastPaymentDate = snapshot?.LastPaymentDate;
        var lastPaymentAmount = snapshot?.LastPaymentAmount;
        if (manualMarks.Count > 0)
        {
            var latestMark = manualMarks.OrderByDescending(kv => kv.Value).First();
            if (lastPaymentDate is null || latestMark.Value > lastPaymentDate.Value)
            {
                lastPaymentDate = latestMark.Value;
                lastPaymentAmount = snapshot?.Bills.FirstOrDefault(b =>
                    string.Equals(CsgUtilityProvider.NormalizePeriod(b.Period), latestMark.Key, StringComparison.Ordinal))?.Amount;
            }
        }
        var lastPayment = lastPaymentDate is { } paidDate
            ? (lastPaymentAmount is { } paidAmount
                ? $"{paidDate:yyyy-MM-dd} · {Money(paidAmount)}"
                : paidDate.ToString("yyyy-MM-dd"))
            : "—";

        return new UtilityAccountDetailVm
        {
            Id = account.Id,
            ProviderId = account.ProviderId,
            GroupTab = PanelTabForProvider(account.ProviderId),
            Title = title,
            Alias = alias,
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
            YearUsageLabel = yearUsageLabel,
            ShowDailyTab = !isGas,
            TariffTitle = tariffTitle,
            LastPaymentText = lastPayment,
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
            TariffTiers = tariffTiers,
            BillYear = billYear,
            BillYearText = billYear is { } billYearLabel ? $"{billYearLabel}年" : "",
            HasBillYears = billRange.HasYears,
            CanGoPrevBillYear = billRange.CanPrev,
            CanGoNextBillYear = billRange.CanNext,
            Bills = bills,
            NoBillsText = billRange.HasYears ? "该年暂无账单记录" : "暂无账单记录",
        };
    }

    private static readonly IReadOnlyDictionary<string, DateOnly> EmptyPaidMarks =
        new Dictionary<string, DateOnly>(StringComparer.Ordinal);

    /// <summary>解析 yyyy-MM 月份键；格式不对时返回 null。</summary>
    private static DateOnly? TryParseMonth(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length != 7 || key[4] != '-') return null;
        return DateOnly.TryParseExact(key + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var month)
            ? month
            : null;
    }

    /// <summary>
    /// 月度账单的年份范围与边界：默认落在最新一笔记录所在年；超过最新年份夹回最新，
    /// 早于 <paramref name="floorYear"/>（可回看的最早年份，如最近 5 年起点）时夹到 <paramref name="floorYear"/>；
    /// 不传 floorYear 时以最早一笔记录所在年为下界。没有任何账单记录时返回 (null, false, false, false)。
    /// </summary>
    internal static (int? Year, bool HasYears, bool CanPrev, bool CanNext) ResolveBillYear(
        IReadOnlyList<UtilityDetailBillVm> allBills, int? preferredYear, int? floorYear = null)
    {
        var years = allBills
            .Select(b => TryParseMonth(b.MonthKey))
            .Where(m => m is not null)
            .Select(m => m!.Value.Year)
            .Distinct()
            .OrderBy(y => y)
            .ToList();
        if (years.Count == 0) return (null, false, false, false);
        var earliest = years[0];
        var latest = years[^1];
        var lower = floorYear is { } floor && floor < earliest ? floor : earliest;
        var year = preferredYear ?? latest;
        if (year < lower) year = lower;
        if (year > latest) year = latest;
        return (year, true, year > lower, year < latest);
    }

    /// <summary>
    /// 把月度账单与缴费记录合成一份列表：
    /// 账单按账期匹配官方缴费流水，匹配到就显示「已缴费」；没匹配到的在线账单显示「未缴费」，
    /// 可手动标已缴费（标记存本机，刷新后仍在）；没有对应账单的缴费流水也作为已缴费记录一并列出。
    /// </summary>
    internal static List<UtilityDetailBillVm> BuildBillRecords(
        UtilityAccount account,
        ProviderSnapshot? snapshot,
        IReadOnlyDictionary<string, DateOnly> manualPaidMarks)
    {
        var bills = snapshot?.Bills ?? Array.Empty<UtilityBill>();
        var payments = snapshot?.Payments ?? Array.Empty<UtilityPayment>();
        var isManual = string.Equals(account.ProviderId, "manual", StringComparison.OrdinalIgnoreCase);

        var paymentsByPeriod = payments
            .Where(p => !string.IsNullOrWhiteSpace(p.Period))
            .GroupBy(p => CsgUtilityProvider.NormalizePeriod(p.Period))
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(p => p.PaidOn).ToList(),
                StringComparer.Ordinal);

        var billPeriods = new HashSet<string>(
            bills.Select(b => CsgUtilityProvider.NormalizePeriod(b.Period)).Where(p => p.Length > 0),
            StringComparer.Ordinal);

        var fallbackMonth = (snapshot?.FetchedAt.LocalDateTime ?? DateTime.Now)
            .ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var rows = new List<(string SortKey, UtilityDetailBillVm Vm)>();

        foreach (var bill in bills)
        {
            var key = CsgUtilityProvider.NormalizePeriod(bill.Period);
            var monthKey = TryParseMonth(key) is not null ? key : fallbackMonth;
            paymentsByPeriod.TryGetValue(key, out var linkedPayments);
            var linked = linkedPayments?.FirstOrDefault();

            bool paid;
            bool manualPaid;
            string tip;
            if (isManual)
            {
                paid = bill.IsPaid;
                manualPaid = paid;
                tip = paid
                    ? (bill.PaidOn is { } manualPaidOn ? $"手动标记于 {manualPaidOn:yyyy-MM-dd}" : "已缴费")
                    : "未查到缴费记录，可手动标为已缴费";
            }
            else if (linked is not null)
            {
                paid = true;
                manualPaid = false;
                tip = PaymentTip(linked);
            }
            else if (key.Length > 0 && manualPaidMarks.TryGetValue(key, out var markedOn))
            {
                paid = true;
                manualPaid = true;
                tip = $"手动标记于 {markedOn:yyyy-MM-dd}";
            }
            else if (bill.IsPaid)
            {
                paid = true;
                manualPaid = false;
                tip = bill.PaidOn is { } paidOn ? $"缴费日期 {paidOn:yyyy-MM-dd}" : "已缴费";
            }
            else
            {
                paid = false;
                manualPaid = false;
                tip = "未查到缴费记录，可手动标为已缴费";
            }

            var periodText = string.IsNullOrWhiteSpace(bill.Period) ? key : bill.Period;
            rows.Add((monthKey, new UtilityDetailBillVm
            {
                Period = key,
                MonthKey = monthKey,
                MonthText = TryParseMonth(monthKey) is { } billLabelMonth ? $"{billLabelMonth.Month}月" : periodText,
                PeriodText = periodText,
                AmountText = Money(bill.Amount),
                UsageText = string.IsNullOrWhiteSpace(bill.Note) ? "—" : bill.Note!,
                StatusText = paid ? "已缴费" : "未缴费",
                StatusTip = tip,
                IsPaid = paid,
                IsUnpaid = !paid,
                IsManualPaid = paid && manualPaid,
                CanMarkPaid = !paid && key.Length > 0,
                CanUnmarkPaid = paid && manualPaid && key.Length > 0,
            }));
        }

        // 没挂在任何账单上的缴费流水（如去年的缴费、官方没返回账期）也并进同一份列表
        foreach (var payment in payments)
        {
            var key = CsgUtilityProvider.NormalizePeriod(payment.Period);
            if (key.Length > 0 && billPeriods.Contains(key)) continue;
            var dateText = payment.PaidOn.ToString("yyyy-MM-dd");
            var monthKey = TryParseMonth(key) is not null
                ? key
                : payment.PaidOn.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var note = string.IsNullOrWhiteSpace(payment.Method) ? "缴费记录" : $"缴费记录 · {payment.Method}";
            var periodText = key.Length > 0 ? key : dateText;
            rows.Add((monthKey, new UtilityDetailBillVm
            {
                Period = "",
                MonthKey = monthKey,
                MonthText = TryParseMonth(monthKey) is { } paymentLabelMonth ? $"{paymentLabelMonth.Month}月" : periodText,
                PeriodText = periodText,
                AmountText = Money(payment.Amount),
                UsageText = note,
                StatusText = "已缴费",
                StatusTip = PaymentTip(payment),
                IsPaid = true,
                IsUnpaid = false,
                IsManualPaid = false,
                CanMarkPaid = false,
                CanUnmarkPaid = false,
            }));
        }

        return rows
            .OrderByDescending(r => r.SortKey, StringComparer.Ordinal)
            .Select(r => r.Vm)
            .ToList();
    }

    private static string PaymentTip(UtilityPayment payment)
    {
        var tip = $"缴费日期 {payment.PaidOn:yyyy-MM-dd}";
        if (!string.IsNullOrWhiteSpace(payment.Method)) tip += $" · {payment.Method}";
        if (payment.Amount > 0) tip += $" · {Money(payment.Amount)}";
        return tip;
    }

    /// <summary>
    /// 电价数据解析：快照自带 Tariff 直接用；旧缓存没有 Tariff 时用最近账单金额 / 用电量折算单价；
    /// 南网贵州账号再由兜底标准补齐三档档位表。
    /// </summary>
    private static ElectricityTariff? ResolveUtilityTariff(UtilityAccountRuntime runtime)
    {
        var account = runtime.Account;
        var snapshot = runtime.Snapshot;
        var tariff = snapshot?.Tariff;
        if (tariff is null && account.Kind == UtilityKind.Electricity)
            tariff = ElectricityTariffFallback.DeriveFromBills(snapshot?.Bills);
        if (string.Equals(account.ProviderId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
            tariff = ElectricityTariffFallback.ForCsgGuizhou(tariff, account.AccountNo, account.Region ?? "");
        return tariff;
    }

    private static List<UtilityTariffTierVm> BuildTariffTiers(ElectricityTariff? tariff, UtilityKind kind)
    {
        if (tariff?.Tiers is not { Count: > 0 } tiers) return new List<UtilityTariffTierVm>();
        var isGas = kind == UtilityKind.Gas;
        var isWater = kind == UtilityKind.Water;
        var priceUnit = isGas || isWater ? "元/m³" : "元/度";
        var quantityUnit = isGas || isWater ? "m³" : "度";
        var result = new List<UtilityTariffTierVm>();
        foreach (var tier in tiers)
        {
            var range = (tier.FromKwh, tier.ToKwh) switch
            {
                ({ } from, { } to) => $"{from:0.##}–{to:0.##} {quantityUnit}",
                ({ } from, null) => $"{from:0.##} {quantityUnit}以上",
                (null, { } to) => $"0–{to:0.##} {quantityUnit}",
                _ => "",
            };
            var price = tier.PricePerKwh is { } p ? $"{p:0.####} {priceUnit}" : "—";
            result.Add(new UtilityTariffTierVm
            {
                Name = tier.Name,
                RangeText = range,
                PriceText = price,
                TierLevel = Math.Clamp(result.Count + 1, 1, 3),
            });
        }
        return result;
    }

    private static List<UtilityTariffItemVm> BuildTariffItems(
        ElectricityTariff? tariff, UtilityKind kind = UtilityKind.Electricity)
    {
        var isGas = kind == UtilityKind.Gas;
        var isWater = kind == UtilityKind.Water;
        var priceUnit = isGas || isWater ? "元/m³" : "元/度";
        var usageWord = isGas ? "气" : isWater ? "水" : "电";
        var priceLabel = isGas ? "燃气单价" : isWater ? "水费单价" : "电费单价";
        var quantityUnit = isGas || isWater ? "m³" : "度";
        var items = new List<UtilityTariffItemVm>();
        if (tariff?.Tier is { } tier)
            items.Add(new UtilityTariffItemVm { Label = "当前阶梯", Value = $"第 {tier} 档", TierLevel = tier });
        if (tariff?.UnitPrice is { } price)
            items.Add(new UtilityTariffItemVm { Label = priceLabel, Value = $"{price:0.####} {priceUnit}" });
        else if (tariff?.AveragePrice is { } avg)
            items.Add(new UtilityTariffItemVm { Label = priceLabel, Value = $"{avg:0.####} {priceUnit}" });
        if (tariff?.TierRemainingKwh is { } remaining)
            items.Add(new UtilityTariffItemVm { Label = $"本档剩余{usageWord}量", Value = $"{remaining:0.##} {quantityUnit}" });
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

    private static readonly IBrush CalendarDataForeground = new SolidColorBrush(Color.Parse("#1F2328"));
    private static readonly IBrush CalendarMutedForeground = new SolidColorBrush(Color.Parse("#8B94A3"));
    private static readonly IBrush CalendarNoDataBackground = new SolidColorBrush(Color.Parse("#247C8696"));
    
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
        var legendMax = UtilityHeatScale.LegendMax(max);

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
                    Background = UtilityHeatScale.BrushAt(point.Kwh, legendMax),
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

    /// <summary>在线账单（南网 / 国网 / 贵州燃气）超过这个间隔就自动重抓一次。</summary>
    private static readonly TimeSpan UtilityAutoRefreshInterval = TimeSpan.FromMinutes(30);

    /// <summary>切到「第三方 · 水电燃气」页签时补拉过期账单，不用等用户手动点刷新。</summary>
    partial void OnThirdPartyPageTabChanged(int value)
    {
        if (value == 1 && SelectedNavIndex == 4 && DeveloperEntriesVisible) _ = RefreshUtilitiesIfStaleAsync();
    }

    /// <summary>开发模式切换后水电燃气同步跟着启停：关闭时不联网、不出任何电网 / 账单入口。</summary>
    private void OnUtilitiesDeveloperVisibilityChanged(bool visible)
    {
        if (!visible) return;
        InitUtilities();
        _ = RefreshUtilitiesIfStaleAsync();
    }

    /// <summary>
    /// 自动刷新过期的在线账单：只抓有有效登录态、且上次抓取已超过
    /// <see cref="UtilityAutoRefreshInterval"/> 或还没抓过的户号；失败退避由同步服务按退避窗口拦着。
    /// 手动记账 / 演示账户不联网，直接跳过。
    /// </summary>
    private async Task RefreshUtilitiesIfStaleAsync()
    {
        if (_utilitySync is null || !DeveloperEntriesVisible) return;
        // 先把记住密码但登录态已失效的国网账号自动重登回来（启动 / 切回电网页时都会走这里）
        await TryAutoReloginSgccAsync();
        var now = DateTimeOffset.Now;
        foreach (var runtime in _utilitySync.Runtimes)
        {
            var providerId = runtime.Account.ProviderId;
            if (_utilitySync.Registry.Find(providerId) is not { } provider
                || provider.Descriptor.AuthModes.Contains(UtilityAuthMode.None)) continue;
            if (runtime.SessionState is not (UtilityAuthState.Valid or UtilityAuthState.Expiring)) continue;
            if (runtime.IsBusy) continue;
            if (runtime.NextAttemptAt is { } next && now < next) continue;
            if (runtime.Snapshot is { } snapshot && now - snapshot.FetchedAt < UtilityAutoRefreshInterval) continue;
            try
            {
                await _utilitySync.RefreshAsync(runtime.Account.Id, force: false);
            }
            catch (Exception ex) when (ex is UtilityProviderException or OperationCanceledException or InvalidOperationException)
            {
                // 单个户号刷新失败不影响其他户号，失败原因已由同步服务记到该户号状态里
            }
        }
    }

    /// <summary>刷新所有账户（无视退避窗口）。结果与失败原因写到提示行，不弹窗。</summary>
    [RelayCommand]
    private async Task RefreshUtilitiesAsync()
    {
        if (_utilitySync is null || !DeveloperEntriesVisible) return;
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

    /// <summary>
    /// 账单卡片上点「标为已缴费 / 取消标记」：在线户号把手动标记记在本机（刷新后仍保留），
    /// 手动记账户号直接回写账单本身。
    /// </summary>
    public async Task ToggleUtilityBillPaidAsync(UtilityDetailBillVm? bill)
    {
        if (_utilitySync is null || bill is null || bill.Period.Length == 0) return;
        var accountId = SelectedUtilityDetail?.Id;
        if (string.IsNullOrWhiteSpace(accountId)) return;
        var runtime = _utilitySync.FindRuntime(accountId);
        if (runtime is null) return;

        var today = DateOnly.FromDateTime(DateTime.Now);
        if (string.Equals(runtime.Account.ProviderId, "manual", StringComparison.OrdinalIgnoreCase))
        {
            var existing = runtime.Snapshot?.Bills.FirstOrDefault(b =>
                string.Equals(CsgUtilityProvider.NormalizePeriod(b.Period), bill.Period, StringComparison.Ordinal));
            if (existing is null) return;
            var updated = bill.IsPaid
                ? existing with { IsPaid = false, PaidOn = null, PaidAmount = null }
                : existing with { IsPaid = true, PaidOn = today, PaidAmount = existing.PaidAmount ?? existing.Amount };
            try
            {
                await _utilitySync.RecordManualBillAsync(accountId, updated);
            }
            catch (Exception ex)
            {
                UtilityNotice = "更新账单失败：" + ex.Message;
            }
            return;
        }

        if (bill.IsPaid && !bill.IsManualPaid) return;
        if (!bill.IsPaid)
        {
            _utilitySync.SetBillPaidMark(accountId, bill.Period, today);
            UtilityNotice = $"已把 {bill.Period} 标为已缴费";
        }
        else
        {
            _utilitySync.SetBillPaidMark(accountId, bill.Period, null);
            UtilityNotice = $"已取消 {bill.Period} 的已缴费标记";
        }
    }

    /// <summary>按已保存的登录记录与会话状态刷新各平台的「已登录」界面。</summary>
    private void RefreshUtilityLoginState()
    {
        if (_utilitySync is null || _logins is null) return;
        var sgccAccounts = _logins.GetAccounts(StateGridUtilityProvider.ProviderId);
        var csgAccounts = _logins.GetAccounts(CsgUtilityProvider.ProviderId);
        var sgccActive = HasActiveSession(StateGridUtilityProvider.ProviderId);
        var csgActive = HasActiveSession(CsgUtilityProvider.ProviderId);
        var gasActive = HasActiveSession(GuizhouGasUtilityProvider.ProviderId);

        SgccLoggedIn = sgccActive
                       || (sgccAccounts.Count > 0 && sgccAccounts.Any(a => _logins.HasPassword(StateGridUtilityProvider.ProviderId, a)));
        CsgLoggedIn = csgActive;
        GuizhouGasLoggedIn = gasActive;

        if (!SgccLoggedIn && SgccAccount.Length == 0 && sgccAccounts.Count > 0) SgccAccount = sgccAccounts[0];
        if (!CsgLoggedIn && CsgPhone.Length == 0 && csgAccounts.Count > 0) CsgPhone = csgAccounts[0];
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

    [RelayCommand]
    private void ToggleGuizhouGasAddAccount()
    {
        GuizhouGasAddingAccount = !GuizhouGasAddingAccount;
        GuizhouGasCallbackInput = "";
        GuizhouGasStatus = "";
        if (GuizhouGasAddingAccount) UtilityNotice = "";
    }

    private bool HasActiveSession(string providerId)
    {
        if (_utilitySync is null) return false;
        return _utilitySync.Runtimes.Any(r =>
            string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
            && r.SessionState is UtilityAuthState.Valid or UtilityAuthState.Expiring);
    }

    /// <summary>抓取结果变化：重建列表；国网登录态被上游判失效（如 code=20103）时若本机记住了密码就自动重登。</summary>
    private void OnUtilitySyncChanged()
    {
        Dispatcher.UIThread.Post(RebuildUtilityAccounts);
        Dispatcher.UIThread.Post(() => _ = TryAutoReloginSgccAsync());
    }

    /// <summary>
    /// 国网会话失效但本机有加密记住的密码时自动重登。启动、切回电网页和任意一次抓取失败后都会尝试，
    /// 不用等下次启动；同一账号 5 分钟内只尝试一次，失败时保留密码等下一次触发。
    /// </summary>
    private async Task TryAutoReloginSgccAsync()
    {
        if (_utilitySync is null || _logins is null || _sgccAutoReloginRunning) return;
        _sgccAutoReloginRunning = true;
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
                var now = DateTimeOffset.Now;
                if (_sgccAutoReloginAttempts.TryGetValue(account, out var last)
                    && now - last < SgccAutoReloginCooldown) continue;
                _sgccAutoReloginAttempts[account] = now;

                // 别的登录正在进行时先让一让，等它结束再重登
                for (var waited = 0; _utilityOnlineBusy && waited < 40; waited++)
                    await Task.Delay(250);
                if (_utilityOnlineBusy) continue;
                await LoginSgccCoreAsync(account, password, fromAuto: true);
            }
        }
        catch
        {
            // 自动重登失败不阻塞界面，用户仍可在国家电网板块手动登录
        }
        finally
        {
            _sgccAutoReloginRunning = false;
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
            if (firstAddedId.Length > 0)
            {
                _selectedUtilityAccountId = firstAddedId;
                AppSettingsStore.SetUtilitySelectedAccountId(firstAddedId);
            }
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
                if (firstAddedId.Length > 0)
            {
                _selectedUtilityAccountId = firstAddedId;
                AppSettingsStore.SetUtilitySelectedAccountId(firstAddedId);
            }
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

    /// <summary>贵州燃气：复制授权链接后的提示（由代码后置在写入剪贴板后调用）。</summary>
    public void NotifyGuizhouGasLinkCopied()
    {
        GuizhouGasStatus = "已复制，发送到微信「文件传输助手」里打开并授权；完成后把跳转后的链接复制回来粘到右侧";
        UtilityNotice = "";
    }

    /// <summary>贵州燃气：用微信授权回跳链接换登录态，自动添加该微信下绑定的全部燃气户号并抓取一次。</summary>
    [RelayCommand]
    private async Task LoginGuizhouGasAsync()
    {
        if (_utilitySync is null || _utilityOnlineBusy) return;
        if (_utilitySync.Registry.Find(GuizhouGasUtilityProvider.ProviderId) is not GuizhouGasUtilityProvider provider)
        {
            GuizhouGasStatus = "未见贵州燃气适配器";
            return;
        }

        var input = GuizhouGasCallbackInput.Trim();
        if (input.Length == 0)
        {
            GuizhouGasStatus = "请粘贴微信授权后跳转的页面链接";
            return;
        }
        if (!GuizhouGasUtilityProvider.TryExtractAuthCode(input, out _))
        {
            GuizhouGasStatus = "没识别到授权码，请粘贴跳转后的完整页面链接";
            return;
        }

        _utilityOnlineBusy = true;
        GuizhouGasBusy = true;
        GuizhouGasStatus = "正在登录贵州燃气并读取户号…";
        try
        {
            var session = await provider.LoginWithAuthCodeAsync(input);
            var bound = await provider.DiscoverAccountsAsync(session);
            if (bound.Count == 0)
            {
                GuizhouGasStatus = "该微信账号下没有绑定贵州燃气户号";
                return;
            }

            var credentials = new Dictionary<string, string>(session.Credentials, StringComparer.Ordinal);
            session.Credentials.TryGetValue("openid", out var openid);
            var loginKey = (openid ?? "").Trim();
            if (loginKey.Length == 0) loginKey = "wechat";

            var added = 0;
            var firstAddedId = "";
            foreach (var item in bound)
            {
                var name = item.UserName.Length > 0 ? item.UserName : "贵州燃气";
                var account = _utilitySync.AddAccount(new UtilityAccount("", GuizhouGasUtilityProvider.ProviderId,
                    UtilityKind.Gas, name, item.AccountNumber, item.Address) { LoginAccount = loginKey });
                if (firstAddedId.Length == 0) firstAddedId = account.Id;
                await _utilitySync.AuthorizeAsync(account.Id, AuthInput.Session(credentials));
                added++;
            }

            _logins?.Remember(GuizhouGasUtilityProvider.ProviderId, loginKey);
            _selectedGuizhouGasLoginKey = loginKey;
            if (firstAddedId.Length > 0)
            {
                _selectedUtilityAccountId = firstAddedId;
                AppSettingsStore.SetUtilitySelectedAccountId(firstAddedId);
            }
            GuizhouGasAddingAccount = false;
            GuizhouGasCallbackInput = "";
            GuizhouGasStatus = "";
            UtilityNotice = $"贵州燃气登录成功，已绑定 {added} 个户号";
            RebuildUtilityAccounts();
        }
        catch (Exception ex)
        {
            GuizhouGasStatus = "贵州燃气登录失败：" + ex.Message;
        }
        finally
        {
            GuizhouGasBusy = false;
            _utilityOnlineBusy = false;
        }
    }

    [RelayCommand]
    private void LogoutSgcc() => LogoutUtilityProvider(StateGridUtilityProvider.ProviderId);

    [RelayCommand]
    private void LogoutCsg() => LogoutUtilityProvider(CsgUtilityProvider.ProviderId);

    [RelayCommand]
    private void LogoutGuizhouGas() => LogoutUtilityProvider(GuizhouGasUtilityProvider.ProviderId);

    /// <summary>退出当前选中登录账号：清掉该账号的密码、名下户号与会话缓存；同平台的其他账号保留。</summary>
    private void LogoutUtilityProvider(string providerId)
    {
        var isSgcc = string.Equals(providerId, StateGridUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);
        var isCsg = string.Equals(providerId, CsgUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);
        var isGas = string.Equals(providerId, GuizhouGasUtilityProvider.ProviderId, StringComparison.OrdinalIgnoreCase);
        var key = isSgcc ? _selectedSgccLoginKey : isCsg ? _selectedCsgLoginKey : isGas ? _selectedGuizhouGasLoginKey : "";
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
            else if (isGas) _selectedGuizhouGasLoginKey = "";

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
                else if (isGas)
                {
                    GuizhouGasCallbackInput = "";
                    GuizhouGasStatus = "";
                    GuizhouGasAddingAccount = false;
                }
            }
            else if (_utilitySync.Runtimes.All(r => r.Account.Id != _selectedUtilityAccountId))
            {
                _selectedUtilityAccountId = _utilitySync.Runtimes
                    .FirstOrDefault(r => string.Equals(r.Account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                    ?.Account.Id;
                if (!string.IsNullOrEmpty(_selectedUtilityAccountId))
                    AppSettingsStore.SetUtilitySelectedAccountId(_selectedUtilityAccountId);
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
