// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services.Utilities;

namespace MiHomeHub.ViewModels;

/// <summary>设置页「水电燃气」列表里的一项：只带展示好的文案，不把运行时对象暴露给界面。</summary>
public sealed class UtilityAccountItemVm
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string Primary { get; init; }
    public required string Secondary { get; init; }
    public required string Status { get; init; }
    public string? Hint { get; init; }
}

public partial class MainViewModel
{
    private UtilitySyncService? _utilitySync;
    private bool _utilitiesInitialized;

    /// <summary>已配置的水电燃气户号（含演示与手动记录）。</summary>
    public ObservableCollection<UtilityAccountItemVm> UtilityAccounts { get; } = new();

    /// <summary>手动记账的类型下拉：顺序与 <see cref="UtilityKind"/> 一致。</summary>
    public IReadOnlyList<string> UtilityKindNames { get; } = new[] { "电费", "水费", "燃气费", "宽带", "话费" };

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

    /// <summary>国家电网登录输入：95598 账号 + 密码（密码只在登录瞬间使用，不落盘）。</summary>
    [ObservableProperty] private string _sgccAccount = "";
    [ObservableProperty] private string _sgccPassword = "";
    private bool _utilityOnlineBusy;

    public bool HasUtilityAccounts => UtilityAccounts.Count > 0;

    public bool ShowUtilityEmpty => UtilityAccounts.Count == 0;

    /// <summary>启动时装载账单服务与已保存的账户；读盘失败只提示，不阻塞主界面。</summary>
    private void InitUtilities()
    {
        if (_utilitiesInitialized) return;
        _utilitiesInitialized = true;
        try
        {
            _utilitySync = UtilityHost.CreateDefault();
            // 抓取可能在线程池线程完成，列表回到 UI 线程重建
            _utilitySync.Changed += () => Dispatcher.UIThread.Post(RebuildUtilityAccounts);
            RebuildUtilityAccounts();
        }
        catch (Exception ex)
        {
            UtilityNotice = "账单模块初始化失败：" + ex.Message;
        }
    }

    private void RebuildUtilityAccounts()
    {
        if (_utilitySync is null) return;

        var items = _utilitySync.Runtimes.Select(BuildUtilityItem).ToList();
        UtilityAccounts.Clear();
        foreach (var item in items) UtilityAccounts.Add(item);
        OnPropertyChanged(nameof(HasUtilityAccounts));
        OnPropertyChanged(nameof(ShowUtilityEmpty));
    }

    private static UtilityAccountItemVm BuildUtilityItem(UtilityAccountRuntime runtime)
    {
        var account = runtime.Account;
        var kind = KindLabel(account.Kind);
        var snapshot = runtime.Snapshot;
        var title = account.DisplayName == kind ? kind : $"{account.DisplayName} · {kind}";

        var subtitle = $"户号 {account.AccountNo}";
        if (!string.IsNullOrWhiteSpace(account.Region)) subtitle += $" · {account.Region}";
        if (snapshot is not null)
            subtitle += $" · 数据截至 {snapshot.FetchedAt.LocalDateTime:MM-dd HH:mm}";

        var primary = snapshot is null
            ? "还没有可用数据"
            : snapshot.CurrentBillAmount is { } bill
                ? $"本期应缴 {Money(bill)}"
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

        var (status, _) = StatusOf(runtime);
        var hint = runtime.LastError;
        if (runtime.SessionState == UtilityAuthState.NeedsReauth && hint is null)
            hint = "需要重新授权后才能继续同步";
        else if (runtime.SessionState == UtilityAuthState.Blocked && hint is null)
            hint = "登录态被上游拦截，请稍后再试";

        return new UtilityAccountItemVm
        {
            Id = account.Id,
            Title = title,
            Subtitle = subtitle,
            Primary = primary,
            Secondary = string.Join(" · ", parts),
            Status = status,
            Hint = hint,
        };
    }

    private static (string Text, string Tone) StatusOf(UtilityAccountRuntime runtime)
    {
        if (runtime.IsBusy) return ("刷新中", "muted");
        if (runtime.SessionState == UtilityAuthState.Blocked) return ("已拦截", "danger");
        if (runtime.SessionState == UtilityAuthState.NeedsReauth) return ("需重新授权", "danger");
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

    /// <summary>
    /// 添加一个演示电费账户（假传输 + 真实 profile 映射）。已存在时复用并重新授权，
    /// 所以过期后也点它恢复，不会堆出重复账户。
    /// </summary>
    [RelayCommand]
    private async Task AddDemoUtilityAccountAsync()
    {
        if (_utilitySync is null) return;
        try
        {
            var account = _utilitySync.AddAccount(new UtilityAccount(
                "", "demo-electricity", UtilityKind.Electricity, "演示 · 居民电费", "3201000001", "3201"));
            var runtime = await _utilitySync.AuthorizeAsync(account.Id,
                AuthInput.Session(new Dictionary<string, string> { ["token"] = "demo-session" }));
            UtilityNotice = runtime.LastError is { Length: > 0 } error
                ? "演示账户：" + error
                : "已添加演示电费账户（假数据，不连真实电网）";
        }
        catch (Exception ex)
        {
            UtilityNotice = "添加演示账户失败：" + ex.Message;
        }
    }

    /// <summary>南网：发送短信登录验证码。</summary>
    [RelayCommand]
    private async Task SendCsgLoginCodeAsync()
    {
        if (_utilitySync is null) return;
        if (_utilitySync.Registry.Find(CsgUtilityProvider.ProviderId) is not CsgUtilityProvider provider)
        {
            UtilityNotice = "未见南方电网适配器";
            return;
        }
        var phone = CsgPhone.Trim();
        if (phone.Length == 0)
        {
            UtilityNotice = "请先填写南网手机号";
            return;
        }
        try
        {
            UtilityNotice = "正在发送验证码…";
            await provider.SendLoginCodeAsync(phone);
            UtilityNotice = "验证码已发送，请查收短信后填到验证码框";
        }
        catch (Exception ex)
        {
            UtilityNotice = "发送验证码失败：" + ex.Message;
        }
    }

    /// <summary>南网：短信验证码登录，自动添加该手机号下绑定的全部缴费号并抓取一次。</summary>
    [RelayCommand]
    private async Task LoginCsgAsync()
    {
        if (_utilitySync is null || _utilityOnlineBusy) return;
        if (_utilitySync.Registry.Find(CsgUtilityProvider.ProviderId) is not CsgUtilityProvider provider)
        {
            UtilityNotice = "未见南方电网适配器";
            return;
        }

        var phone = CsgPhone.Trim();
        var code = CsgSmsCode.Trim();
        if (phone.Length == 0 || code.Length == 0)
        {
            UtilityNotice = "请填写南网手机号和短信验证码";
            return;
        }

        _utilityOnlineBusy = true;
        try
        {
            UtilityNotice = "正在登录南方电网并读取缴费号…";
            var session = await provider.LoginWithSmsAsync(phone, code);
            var bound = await provider.DiscoverAccountsAsync(session);
            if (bound.Count == 0)
            {
                UtilityNotice = "该南网账号下没有绑定缴费号";
                return;
            }

            var credentials = new Dictionary<string, string>(session.Credentials, StringComparer.Ordinal);
            var added = 0;
            foreach (var item in bound)
            {
                var name = item.UserName.Length > 0 ? item.UserName : "南网电费";
                var region = item.Address.Length > 0 ? item.Address : item.AreaCode;
                var account = _utilitySync.AddAccount(new UtilityAccount("", CsgUtilityProvider.ProviderId,
                    UtilityKind.Electricity, name, item.AccountNumber, region));
                await _utilitySync.AuthorizeAsync(account.Id, AuthInput.Session(credentials));
                added++;
            }

            CsgSmsCode = "";
            UtilityNotice = $"南网登录成功，已添加 {added} 个缴费号";
        }
        catch (Exception ex)
        {
            UtilityNotice = "南网登录失败：" + ex.Message;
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
        if (_utilitySync is null || _utilityOnlineBusy) return;
        if (_utilitySync.Registry.Find(StateGridUtilityProvider.ProviderId) is not StateGridUtilityProvider provider)
        {
            UtilityNotice = "未见国家电网适配器";
            return;
        }

        var account = SgccAccount.Trim();
        var password = SgccPassword;
        if (account.Length == 0 || password.Length == 0)
        {
            UtilityNotice = "请填写国家电网账号和密码";
            return;
        }

        _utilityOnlineBusy = true;
        try
        {
            UtilityNotice = "正在登录国家电网并读取户号（可能需要几秒）…";
            var session = await provider.LoginAsync(account, password);
            var users = await provider.DiscoverAccountsAsync(session);
            if (users.Count == 0)
            {
                UtilityNotice = "该国家电网账号下没有绑定户号";
                return;
            }

            var credentials = session.ToCredentials();
            var added = 0;
            foreach (var user in users)
            {
                var name = user.Name.Length > 0 ? user.Name : "国网电费";
                var saved = _utilitySync.AddAccount(new UtilityAccount("", StateGridUtilityProvider.ProviderId,
                    UtilityKind.Electricity, name, user.ConsNoDst, user.ProNo));
                await _utilitySync.AuthorizeAsync(saved.Id, AuthInput.Session(credentials));
                added++;
            }

            SgccPassword = "";
            UtilityNotice = $"国网登录成功，已添加 {added} 个户号";
        }
        catch (Exception ex)
        {
            UtilityNotice = "国网登录失败：" + ex.Message;
        }
        finally
        {
            _utilityOnlineBusy = false;
        }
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
