// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.ThirdParty.Gree;
using MiHomeHub.Services.ThirdParty.Midea;
using MiHomeHub.Services.ThirdParty.Roborock;
using MiHomeHub.Services.ThirdParty.Tuya;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 第三方设备的接入：发现 → 投影成伪米家设备 → 并进主列表。
/// <para>
/// 只做「列表里多几台设备」这一件事：卡片、抽屉、场景都复用现有实现。
/// 状态回读与写指令已经由 <see cref="MijiaClient"/> 按 did 前缀分流，这里不再碰协议。
/// </para>
/// </summary>
public partial class MainViewModel
{
    /// <summary>局域网重扫间隔：5 分钟补一次掉线设备，顺便纠正设备换过的 IP。</summary>
    private const long ThirdPartyRescanIntervalMs = 5 * 60_000;

    private long _lastThirdPartyScanAt;
    private int _thirdPartyKnownCount;

    /// <summary>扫描互斥：强制的扫描（登录 / 授权 / 点扫描）排队等正在跑的那一轮结束再扫，不直接吞掉。</summary>
    private readonly SemaphoreSlim _thirdPartyScanGate = new(1, 1);

    /// <summary>
    /// 第一轮扫描是否已经跑完（成不成功都算）：没跑完之前页面显示加载态，
    /// 别在开机那几秒把「还没有第三方设备」甩给用户。
    /// </summary>
    private bool _thirdPartyScanSettled;

    /// <summary>第三方接入开关：关掉后不发广播，已接入的设备也从列表移除（不删任何配置）。</summary>
    [ObservableProperty] private bool _thirdPartyEnabled = AppSettingsStore.ThirdPartyEnabled;

    /// <summary>主页「第三方」内的页签：0 第三方设备 / 1 电网。</summary>
    [ObservableProperty] private int _thirdPartyPageTab;

    /// <summary>主页「第三方 · 接入设置」弹窗是否打开。</summary>
    [ObservableProperty] private bool _isThirdPartySetupOpen;

    /// <summary>接入设置弹窗顶部页签：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 海尔 / 5 水电燃气 / 6 插件。</summary>
    [ObservableProperty] private int _thirdPartySetupTab;

    /// <summary>扫描进行中：设置页的「扫描」按钮据此置灰，避免重复发广播。</summary>
    [ObservableProperty] private bool _thirdPartyScanning;

    /// <summary>设置页那一行状态文案：扫描结果、失败原因都在这里给一句人话。</summary>
    [ObservableProperty] private string _thirdPartyStatusText = "启动时自动扫描；也可以点「扫描」立即查找";

    /// <summary>手工 IP：广播被路由器挡住时的兜底，多个用逗号分隔（格力 / 美的手工列表保持同一份）。</summary>
    [ObservableProperty] private string _thirdPartyManualHosts =
        string.Join(", ", GreeProvider.ManualHosts().Concat(MideaProvider.ManualHosts()).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>设置页「已接入」清单：只列当前页签品牌确认接入过的设备。</summary>
    public ObservableCollection<ThirdPartyDeviceInfo> ThirdPartyDeviceItems { get; } = new();

    /// <summary>设置页「发现新设备」清单：局域网扫到、还没确认接入的设备（格力 / 美的）。</summary>
    public ObservableCollection<ThirdPartyPendingInfo> ThirdPartyPendingItems { get; } = new();

    public bool HasThirdPartyPendingItems => ThirdPartyPendingItems.Count > 0;

    /// <summary>「发现新设备」下面那句辨认提示：按当前页签和美居登录态给。</summary>
    public string ThirdPartyPendingHint => ThirdPartySetupTab != 1
        ? "只添加自己的设备，其余点「忽略」后不再出现"
        : MideaLoggedIn
            ? "账号下的设备已自动接入；其余点「忽略」后不再出现"
            : "登录美居后显示产品型号与房间并自动接入；只添加自己的设备，其余点「忽略」";

    /// <summary>扫到但还没确认接入的设备总数：主页页头与扫描状态行用来提示待确认台数。</summary>
    [ObservableProperty] private int _thirdPartyPendingCount;

    partial void OnThirdPartyPendingCountChanged(int value) => OnPropertyChanged(nameof(ThirdPartyPageSummary));

    /// <summary>美居账号：只用于登录取 v3 设备密钥。</summary>
    [ObservableProperty] private string _mideaAccount = ThirdPartyHub.Instance.MideaAccount;

    /// <summary>美居密码：登录成功后加密保存，这里回填上次存下的密码。</summary>
    [ObservableProperty] private string _mideaPassword = ThirdPartyHub.Instance.MideaPassword;

    /// <summary>美居密码是否明文显示；小眼睛点一下切换，默认掩码。</summary>
    [ObservableProperty] private bool _showMideaPassword;

    /// <summary>直接绑 TextBox.PasswordChar：明文给 '\0'，掩码给 ●。</summary>
    public char MideaPasswordMask => ShowMideaPassword ? '\0' : '●';

    partial void OnShowMideaPasswordChanged(bool value) => OnPropertyChanged(nameof(MideaPasswordMask));

    [RelayCommand]
    private void ToggleShowMideaPassword() => ShowMideaPassword = !ShowMideaPassword;

    [ObservableProperty] private bool _mideaLoggingIn;

    /// <summary>美居是否已登录：账号密码只在登录成功后落盘，按保存的账号判断。</summary>
    [ObservableProperty] private bool _mideaLoggedIn = !string.IsNullOrEmpty(ThirdPartyHub.Instance.MideaAccount);

    /// <summary>登录完成的美居账号：登录成功后更新，切换账号期间仍展示这一个。</summary>
    [ObservableProperty] private string _mideaLoggedInAccount = ThirdPartyHub.Instance.MideaAccount;

    /// <summary>已登录后点「切换账号」暂时展开输入框；取消或重新登录成功即收起。</summary>
    [ObservableProperty] private bool _mideaSwitchingAccount;

    [ObservableProperty] private string _mideaLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.MideaAccount)
        ? "未登录：v3 设备只出现在「已发现」里"
        : "";

    public bool CanLoginMidea => !MideaLoggingIn;

    public bool ShowMideaLoginForm => !MideaLoggedIn || MideaSwitchingAccount;

    public bool ShowMideaAccountCard => MideaLoggedIn && !MideaSwitchingAccount;

    partial void OnMideaLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginMidea));

    partial void OnMideaLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMideaLoginForm));
        OnPropertyChanged(nameof(ShowMideaAccountCard));
        OnPropertyChanged(nameof(ThirdPartyPendingHint));
    }

    partial void OnMideaSwitchingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMideaLoginForm));
        OnPropertyChanged(nameof(ShowMideaAccountCard));
    }

    [RelayCommand]
    private void StartMideaAccountSwitch()
    {
        MideaLoginStatus = "";
        MideaSwitchingAccount = true;
    }

    [RelayCommand]
    private void CancelMideaAccountSwitch()
    {
        MideaAccount = ThirdPartyHub.Instance.MideaAccount;
        MideaPassword = ThirdPartyHub.Instance.MideaPassword;
        MideaLoginStatus = "";
        MideaSwitchingAccount = false;
    }

    /// <summary>登录美居并给已发现的 v3 设备逐台换 token / key；账号密码登录成功后加密保存。</summary>
    [RelayCommand]
    private async Task LoginMideaAsync()
    {
        var account = (MideaAccount ?? "").Trim();
        var password = MideaPassword ?? "";
        if (account.Length == 0 || password.Length == 0)
        {
            MideaLoginStatus = "先填账号和密码";
            return;
        }

        MideaLoggingIn = true;
        MideaLoginStatus = "正在登录美居…";
        try
        {
            var (ok, total, detail) = await ThirdPartyHub.Instance.AuthorizeMideaAsync(account, password, CancellationToken.None);
            var noTargets = total == 0;
            if (noTargets)
            {
                MideaLoginStatus = "登录成功；之后扫到的 v3 设备会自动用这个账号授权，不用再登录";
            }
            else if (ok == total)
            {
                MideaLoginStatus = $"登录成功，{ok} 台设备已授权";
            }
            else
            {
                // 0/N 时把云端给的原因直接摆出来，避免用户只能靠猜
                MideaLoginStatus = string.IsNullOrWhiteSpace(detail)
                    ? $"登录成功，{ok}/{total} 台设备取到密钥（其余需在美居 App 里重试）"
                    : $"登录成功，{ok}/{total} 台设备取到密钥：{detail}";
            }

            if (!string.IsNullOrWhiteSpace(detail)) Log($"美居取密钥失败：{detail}");

            Log($"美居登录：authorized={ok}/{total}");
            MideaLoggedInAccount = account;
            MideaLoggedIn = true;
            MideaSwitchingAccount = false;
            // 重新扫描一次把新授权的 v3 设备投影进列表（顺带刷新 IP）
            await ScanThirdPartyInternalAsync(force: true);

            // 登录时还没扫到设备的话，按重扫后的真实结果改写状态：
            // 账号下明明有设备却一台没扫到就直接说清楚原因，别只留一句「之后扫到会自动授权」让人干等
            if (noTargets)
            {
                var rows = ThirdPartyHub.Instance.DevicesForDisplay("midea");
                var needAuth = rows.Count(r => r.NeedsAuth);
                var cloudCount = ThirdPartyHub.Instance.MideaCloudDeviceCount;
                if (rows.Count > 0 && needAuth == 0)
                    MideaLoginStatus = $"登录成功，{rows.Count} 台设备已接入";
                else if (rows.Count > 0)
                    MideaLoginStatus = $"登录成功，{rows.Count - needAuth}/{rows.Count} 台设备已授权（其余需在美居 App 里重试）";
                else if (cloudCount > 0)
                    MideaLoginStatus = $"登录成功；账号下有 {cloudCount} 台设备，但局域网没扫到：确认电脑和家电连同一个 Wi-Fi、没开 AP 隔离，或在「格力」页填手工 IP 后点扫描";
            }
        }
        catch (Exception ex)
        {
            MideaLoginStatus = $"登录失败：{ex.Message}";
            Log($"美居登录失败：{ex.Message}");
        }
        finally
        {
            MideaLoggingIn = false;
        }
    }

    // ===== 格力云账号（可选兜底：局域网 7000 端口被新固件关掉时改走 Gree+ 云） =====

    [ObservableProperty] private string _greeCloudAccount = ThirdPartyHub.Instance.GreeCloudAccount;
    [ObservableProperty] private string _greeCloudPassword = ThirdPartyHub.Instance.GreeCloudPassword;
    [ObservableProperty] private bool _showGreeCloudPassword;

    public char GreeCloudPasswordMask => ShowGreeCloudPassword ? '\0' : '●';

    partial void OnShowGreeCloudPasswordChanged(bool value) => OnPropertyChanged(nameof(GreeCloudPasswordMask));

    [RelayCommand]
    private void ToggleShowGreeCloudPassword() => ShowGreeCloudPassword = !ShowGreeCloudPassword;

    /// <summary>格力云区域下标：顺序与 GreeCloudRegion.All 一致，默认中国区。</summary>
    [ObservableProperty] private int _greeCloudRegionIndex =
        Math.Max(0, Array.FindIndex(GreeCloudRegion.All, r => r.Key == ThirdPartyHub.Instance.GreeCloudRegionKey));

    [ObservableProperty] private bool _greeCloudLoggingIn;

    [ObservableProperty] private bool _greeCloudLoggedIn = !string.IsNullOrEmpty(ThirdPartyHub.Instance.GreeCloudAccount);

    [ObservableProperty] private string _greeCloudLoggedInAccount = ThirdPartyHub.Instance.GreeCloudAccount;

    [ObservableProperty] private bool _greeCloudSwitchingAccount;

    [ObservableProperty] private string _greeCloudLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.GreeCloudAccount)
        ? "可选：登录后，局域网不通的格力空调改走格力云"
        : "";

    public bool CanLoginGreeCloud => !GreeCloudLoggingIn;

    public bool ShowGreeCloudLoginForm => !GreeCloudLoggedIn || GreeCloudSwitchingAccount;

    public bool ShowGreeCloudAccountCard => GreeCloudLoggedIn && !GreeCloudSwitchingAccount;

    partial void OnGreeCloudLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginGreeCloud));

    partial void OnGreeCloudLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowGreeCloudLoginForm));
        OnPropertyChanged(nameof(ShowGreeCloudAccountCard));
    }

    partial void OnGreeCloudSwitchingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowGreeCloudLoginForm));
        OnPropertyChanged(nameof(ShowGreeCloudAccountCard));
    }

    [RelayCommand]
    private void StartGreeCloudAccountSwitch()
    {
        GreeCloudLoginStatus = "";
        GreeCloudSwitchingAccount = true;
    }

    [RelayCommand]
    private void CancelGreeCloudAccountSwitch()
    {
        GreeCloudAccount = ThirdPartyHub.Instance.GreeCloudAccount;
        GreeCloudPassword = ThirdPartyHub.Instance.GreeCloudPassword;
        GreeCloudRegionIndex = Math.Max(0, Array.FindIndex(GreeCloudRegion.All,
            r => r.Key == ThirdPartyHub.Instance.GreeCloudRegionKey));
        GreeCloudLoginStatus = "";
        GreeCloudSwitchingAccount = false;
    }

    /// <summary>登录 Gree+ 账号：验证成功后凭据加密保存，再重扫一次把云端设备并进来。</summary>
    [RelayCommand]
    private async Task LoginGreeCloudAsync()
    {
        var account = (GreeCloudAccount ?? "").Trim();
        var password = GreeCloudPassword ?? "";
        if (account.Length == 0 || password.Length == 0)
        {
            GreeCloudLoginStatus = "先填格力账号和密码";
            return;
        }

        var region = GreeCloudRegion.All[Math.Clamp(GreeCloudRegionIndex, 0, GreeCloudRegion.All.Length - 1)];
        GreeCloudLoggingIn = true;
        GreeCloudLoginStatus = "正在登录格力云…";
        try
        {
            var (count, detail) = await ThirdPartyHub.Instance.AuthorizeGreeCloudAsync(
                account, password, region.Key, CancellationToken.None);
            GreeCloudLoginStatus = detail;
            Log($"格力云登录：devices={count}");
            GreeCloudLoggedInAccount = account;
            GreeCloudLoggedIn = true;
            GreeCloudSwitchingAccount = false;
            await ScanThirdPartyInternalAsync(force: true);
        }
        catch (Exception ex)
        {
            GreeCloudLoginStatus = $"登录失败：{ex.Message}";
            Log($"格力云登录失败：{ex.Message}");
        }
        finally
        {
            GreeCloudLoggingIn = false;
        }
    }

    // ===== 海尔云账号（手机号 + 密码，或用刷新令牌登录） =====

    [ObservableProperty] private string _haierAccount = ThirdPartyHub.Instance.HaierAccount;
    [ObservableProperty] private string _haierPassword = ThirdPartyHub.Instance.HaierPassword;
    [ObservableProperty] private bool _showHaierPassword;

    public char HaierPasswordMask => ShowHaierPassword ? '\0' : '●';

    partial void OnShowHaierPasswordChanged(bool value) => OnPropertyChanged(nameof(HaierPasswordMask));

    [RelayCommand]
    private void ToggleShowHaierPassword() => ShowHaierPassword = !ShowHaierPassword;

    /// <summary>登录方式：默认手机号 + 密码；勾选改用刷新令牌（抓包 / 小程序授权拿到的）。</summary>
    [ObservableProperty] private bool _haierUseToken;

    public bool ShowHaierPasswordForm => !HaierUseToken;

    public bool ShowHaierTokenForm => HaierUseToken;

    /// <summary>登录方式切换按钮只在输入表单展开时出现，账号卡展示时收起来。</summary>
    public bool ShowHaierLoginToggle => ShowHaierLoginForm;

    partial void OnHaierUseTokenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHaierPasswordForm));
        OnPropertyChanged(nameof(ShowHaierTokenForm));
    }

    [RelayCommand]
    private void ToggleHaierLoginMode()
    {
        HaierUseToken = !HaierUseToken;
        HaierLoginStatus = "";
    }

    [ObservableProperty] private string _haierTokenClientId = ThirdPartyHub.Instance.HaierTokenClientId;
    [ObservableProperty] private string _haierRefreshToken = ThirdPartyHub.Instance.HaierRefreshToken;

    /// <summary>令牌来源下标：0 微信小程序(wxapp) / 1 海尔 App(app) / 2 网页授权(oauth)。</summary>
    [ObservableProperty] private int _haierAppSourceIndex = ThirdPartyHub.Instance.HaierAppSource switch
    {
        "app" => 1,
        "oauth" => 2,
        _ => 0,
    };

    [ObservableProperty] private bool _haierLoggingIn;

    [ObservableProperty] private bool _haierLoggedIn = !string.IsNullOrEmpty(ThirdPartyHub.Instance.HaierAccount);

    [ObservableProperty] private string _haierLoggedInAccount = ThirdPartyHub.Instance.HaierAccount;

    [ObservableProperty] private bool _haierSwitchingAccount;

    [ObservableProperty] private string _haierLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.HaierAccount)
        ? "用海尔智家 App 的手机号和密码登录，登录后自动同步空调"
        : "";

    public bool CanLoginHaier => !HaierLoggingIn;

    public bool ShowHaierLoginForm => !HaierLoggedIn || HaierSwitchingAccount;

    public bool ShowHaierAccountCard => HaierLoggedIn && !HaierSwitchingAccount;

    partial void OnHaierLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginHaier));

    partial void OnHaierLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHaierLoginForm));
        OnPropertyChanged(nameof(ShowHaierAccountCard));
        OnPropertyChanged(nameof(ShowHaierLoginToggle));
    }

    partial void OnHaierSwitchingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHaierLoginForm));
        OnPropertyChanged(nameof(ShowHaierAccountCard));
        OnPropertyChanged(nameof(ShowHaierLoginToggle));
    }

    [RelayCommand]
    private void StartHaierAccountSwitch()
    {
        HaierLoginStatus = "";
        HaierSwitchingAccount = true;
    }

    [RelayCommand]
    private void CancelHaierAccountSwitch()
    {
        HaierAccount = ThirdPartyHub.Instance.HaierAccount;
        HaierPassword = ThirdPartyHub.Instance.HaierPassword;
        HaierTokenClientId = ThirdPartyHub.Instance.HaierTokenClientId;
        HaierRefreshToken = ThirdPartyHub.Instance.HaierRefreshToken;
        HaierUseToken = false;
        HaierLoginStatus = "";
        HaierSwitchingAccount = false;
    }

    /// <summary>登录海尔账号并同步云端设备，再重扫一次把空调投影进列表。</summary>
    [RelayCommand]
    private async Task LoginHaierAsync()
    {
        var useToken = HaierUseToken;
        if (useToken)
        {
            var clientId = (HaierTokenClientId ?? "").Trim();
            var refresh = (HaierRefreshToken ?? "").Trim();
            if (clientId.Length == 0 || refresh.Length == 0)
            {
                HaierLoginStatus = "先填 Client ID 和刷新令牌";
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(HaierAccount) || string.IsNullOrEmpty(HaierPassword))
            {
                HaierLoginStatus = "先填手机号和密码";
                return;
            }
        }

        HaierLoggingIn = true;
        HaierLoginStatus = "正在登录海尔云…";
        try
        {
            (int Count, string Detail) result;
            if (useToken)
            {
                var sourceKey = HaierAppSourceIndex switch { 1 => "app", 2 => "oauth", _ => "wxapp" };
                result = await ThirdPartyHub.Instance.AuthorizeHaierTokenAsync(
                    HaierTokenClientId, HaierRefreshToken, sourceKey, CancellationToken.None);
            }
            else
            {
                result = await ThirdPartyHub.Instance.AuthorizeHaierAsync(
                    HaierAccount, HaierPassword, CancellationToken.None);
            }

            HaierLoginStatus = result.Detail;
            Log($"海尔登录：devices={result.Count}");
            HaierLoggedInAccount = useToken
                ? (HaierTokenClientId ?? "").Trim()
                : ThirdPartyHub.Instance.HaierAccount;
            HaierLoggedIn = true;
            HaierSwitchingAccount = false;
            await ScanThirdPartyInternalAsync(force: true);
        }
        catch (Exception ex)
        {
            HaierLoginStatus = $"登录失败：{ex.Message}";
            Log($"海尔登录失败：{ex.Message}");
        }
        finally
        {
            HaierLoggingIn = false;
        }
    }

    /// <summary>石头登录邮箱：登录成功后本地控制不再依赖云端。</summary>
    [ObservableProperty] private string _roborockAccount = ThirdPartyHub.Instance.RoborockAccount;

    /// <summary>邮箱验证码：登录成功后立即清空。</summary>
    [ObservableProperty] private string _roborockCode = "";

    [ObservableProperty] private bool _roborockSendingCode;

    [ObservableProperty] private bool _roborockLoggingIn;

    /// <summary>石头是否已登录：账号只在登录成功后落盘。</summary>
    [ObservableProperty] private bool _roborockLoggedIn = !string.IsNullOrEmpty(ThirdPartyHub.Instance.RoborockAccount);

    /// <summary>登录完成的石头账号：登录成功后更新，切换账号期间仍展示这一个。</summary>
    [ObservableProperty] private string _roborockLoggedInAccount = ThirdPartyHub.Instance.RoborockAccount;

    /// <summary>已登录后点「切换账号」暂时展开输入框。</summary>
    [ObservableProperty] private bool _roborockSwitchingAccount;

    /// <summary>石头云端登录态是否已过期：抽屉顶部与设置页据此给出「重新授权」入口。</summary>
    [ObservableProperty] private bool _roborockAuthExpired = ThirdPartyHub.Instance.RoborockAuthExpired;

    /// <summary>当前打开详情的设备是不是石头设备（过期提示只对石头显示）。</summary>
    public bool ShowDrawerRoborockAuthBanner =>
        RoborockAuthExpired && DrawerDevice is { } device
        && device.Did.StartsWith(RoborockProvider.Prefix, StringComparison.OrdinalIgnoreCase);

    partial void OnRoborockAuthExpiredChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDrawerRoborockAuthBanner));
        OnPropertyChanged(nameof(ShowRoborockLoginForm));
        OnPropertyChanged(nameof(ShowRoborockAccountCard));
        if (value) RoborockLoginStatus = "登录已过期，重新获取验证码登录";
    }

    /// <summary>石头登录态在后台线程变化：切回 UI 线程刷新提示。</summary>
    private void OnRoborockAuthChanged()
    {
        void Apply()
        {
            RoborockAuthExpired = ThirdPartyHub.Instance.RoborockAuthExpired;
            if (RoborockAuthExpired) RoborockLoginStatus = "登录已过期，重新获取验证码登录";
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>从过期提示点「重新授权」：直接打开设置弹窗的石头页签并展开验证码登录（邮箱已回填）。</summary>
    [RelayCommand]
    private void ReauthorizeRoborock()
    {
        if (!DeveloperEntriesVisible) return;
        IsTuyaGuideOpen = false;
        if (MideaSwitchingAccount) CancelMideaAccountSwitch();
        if (TuyaSwitchingAccount) CancelTuyaAccountSwitch();
        ThirdPartySetupTab = 2;
        RoborockAccount = ThirdPartyHub.Instance.RoborockAccount;
        RoborockCode = "";
        RoborockSwitchingAccount = false;
        RoborockLoginStatus = RoborockAuthExpired ? "登录已过期，重新获取验证码登录" : "";
        RefreshThirdPartyRows();
        IsThirdPartySetupOpen = true;
        _ = ThirdPartyHub.Instance.CheckRoborockAuthAsync(CancellationToken.None, force: true);
    }

    [ObservableProperty] private string _roborockLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.RoborockAccount)
        ? "未登录：登录一次即可接入石头扫地机 / 洗地机"
        : "";

    public bool CanSendRoborockCode => !RoborockSendingCode && !RoborockLoggingIn;

    public bool CanLoginRoborock => !RoborockLoggingIn;

    public bool ShowRoborockLoginForm => !RoborockLoggedIn || RoborockSwitchingAccount || RoborockAuthExpired;

    public bool ShowRoborockAccountCard => RoborockLoggedIn && !RoborockSwitchingAccount && !RoborockAuthExpired;

    partial void OnRoborockSendingCodeChanged(bool value) => OnPropertyChanged(nameof(CanSendRoborockCode));

    partial void OnRoborockLoggingInChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendRoborockCode));
        OnPropertyChanged(nameof(CanLoginRoborock));
    }

    partial void OnRoborockLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRoborockLoginForm));
        OnPropertyChanged(nameof(ShowRoborockAccountCard));
    }

    partial void OnRoborockSwitchingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRoborockLoginForm));
        OnPropertyChanged(nameof(ShowRoborockAccountCard));
    }

    [RelayCommand]
    private void StartRoborockAccountSwitch()
    {
        RoborockLoginStatus = RoborockAuthExpired ? "登录已过期，重新获取验证码登录" : "";
        RoborockSwitchingAccount = true;
    }

    [RelayCommand]
    private void CancelRoborockAccountSwitch()
    {
        RoborockAccount = ThirdPartyHub.Instance.RoborockAccount;
        RoborockCode = "";
        RoborockLoginStatus = RoborockAuthExpired ? "登录已过期，重新获取验证码登录" : "";
        RoborockSwitchingAccount = false;
    }

    /// <summary>发石头邮箱验证码：不自动重试，云对发码有 1 次/秒、3 次/分、10 次/小时限制。</summary>
    [RelayCommand]
    private async Task SendRoborockCodeAsync()
    {
        var account = (RoborockAccount ?? "").Trim();
        if (account.Length == 0)
        {
            RoborockLoginStatus = "先填石头 App 绑定的邮箱";
            return;
        }
        if (!account.Contains('@'))
        {
            RoborockLoginStatus = "只支持邮箱登录；手机号账号请先到石头 App 里绑定邮箱";
            return;
        }

        RoborockSendingCode = true;
        RoborockLoginStatus = "正在发送验证码…";
        try
        {
            await ThirdPartyHub.Instance.SendRoborockCodeAsync(account, CancellationToken.None);
            RoborockLoginStatus = "验证码已发送，去邮箱查收";
            Log($"石头验证码已发送：{account}");
        }
        catch (Exception ex)
        {
            RoborockLoginStatus = $"发送失败：{ex.Message}";
            Log($"石头验证码发送失败：{ex.Message}");
            DesktopLog.Write($"roborock send-code {account}: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            RoborockSendingCode = false;
        }
    }

    /// <summary>
    /// 石头邮箱验证码登录：成功后云端清单落到本机，投影进设备列表。
    /// localKey / 设备 IP 都在这一步拿到，之后控制全部走局域网。
    /// </summary>
    [RelayCommand]
    private async Task LoginRoborockWithCodeAsync()
    {
        var account = (RoborockAccount ?? "").Trim();
        var code = (RoborockCode ?? "").Trim();
        if (account.Length == 0 || code.Length == 0)
        {
            RoborockLoginStatus = "先填邮箱和验证码";
            return;
        }
        if (!account.Contains('@'))
        {
            RoborockLoginStatus = "只支持邮箱登录；手机号账号请先到石头 App 里绑定邮箱";
            return;
        }

        RoborockLoggingIn = true;
        RoborockLoginStatus = "正在登录石头…";
        try
        {
            var count = await ThirdPartyHub.Instance.LoginRoborockWithCodeAsync(
                account, code, CancellationToken.None);
            RoborockCode = "";
            RoborockLoginStatus = count == 0
                ? "登录成功，但这个账号下没有扫地机"
                : $"登录成功，已同步 {count} 台扫地机";
            Log($"石头验证码登录：devices={count}");
            RoborockLoggedInAccount = account;
            RoborockLoggedIn = true;
            RoborockSwitchingAccount = false;
            RoborockAuthExpired = false;
            await ScanThirdPartyInternalAsync(force: true);
        }
        catch (Exception ex)
        {
            RoborockLoginStatus = $"登录失败：{ex.Message}";
            Log($"石头验证码登录失败：{ex.Message}");
            DesktopLog.Write($"roborock code-login {account}: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            RoborockLoggingIn = false;
        }
    }

    /// <summary>涂鸦云项目的 Access ID（Client ID），只回显。</summary>
    [ObservableProperty] private string _tuyaClientId = ThirdPartyHub.Instance.TuyaAccount;

    /// <summary>涂鸦云项目的 Access Secret：保存后加密落盘，这里回填。</summary>
    [ObservableProperty] private string _tuyaSecret = ThirdPartyHub.Instance.TuyaSecret;

    /// <summary>涂鸦 Access Secret 是否明文显示；小眼睛点一下切换，默认掩码。</summary>
    [ObservableProperty] private bool _showTuyaSecret;

    /// <summary>直接绑 TextBox.PasswordChar：明文给 '\0'，掩码给 ●。</summary>
    public char TuyaSecretMask => ShowTuyaSecret ? '\0' : '●';

    partial void OnShowTuyaSecretChanged(bool value) => OnPropertyChanged(nameof(TuyaSecretMask));

    [RelayCommand]
    private void ToggleShowTuyaSecret() => ShowTuyaSecret = !ShowTuyaSecret;

    /// <summary>区域下拉的选中项：设备归属哪个区就选哪个，跨区查不到设备。</summary>
    [ObservableProperty] private int _tuyaRegionIndex = TuyaRegionIndexOf(ThirdPartyHub.Instance.TuyaRegionKey);

    /// <summary>授权给云项目的「智能生活」App 账号 UID：设备清单要按这个账号的家庭去查。</summary>
    [ObservableProperty] private string _tuyaAppUid = ThirdPartyHub.Instance.TuyaAppUid;

    [ObservableProperty] private bool _tuyaLoggingIn;

    /// <summary>涂鸦接入教程页：涂鸦页签的「查看教程」打开，整块顶替页签内容显示。</summary>
    [ObservableProperty] private bool _isTuyaGuideOpen;

    [RelayCommand]
    private void OpenTuyaGuide() => IsTuyaGuideOpen = true;

    [RelayCommand]
    private void CloseTuyaGuide() => IsTuyaGuideOpen = false;

    [ObservableProperty] private string _tuyaLoginStatus = ThirdPartyHub.Instance.TuyaAccount.Length == 0
        ? "未连接：填云项目的 Access ID / Secret 后点「连接」"
        : "";

    /// <summary>涂鸦云是否已连接：Access ID / Secret 只在验证成功后落盘。</summary>
    [ObservableProperty] private bool _tuyaConnected = !string.IsNullOrEmpty(ThirdPartyHub.Instance.TuyaAccount);

    /// <summary>已连接的涂鸦云项目 Access ID。</summary>
    [ObservableProperty] private string _tuyaConnectedAccount = ThirdPartyHub.Instance.TuyaAccount;

    /// <summary>已连接后点「切换账号」暂时展开输入框。</summary>
    [ObservableProperty] private bool _tuyaSwitchingAccount;

    public bool CanLoginTuya => !TuyaLoggingIn;

    public bool ShowTuyaLoginForm => !TuyaConnected || TuyaSwitchingAccount;

    public bool ShowTuyaAccountCard => TuyaConnected && !TuyaSwitchingAccount;

    partial void OnTuyaLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginTuya));

    partial void OnTuyaConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTuyaLoginForm));
        OnPropertyChanged(nameof(ShowTuyaAccountCard));
    }

    partial void OnTuyaSwitchingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTuyaLoginForm));
        OnPropertyChanged(nameof(ShowTuyaAccountCard));
    }

    [RelayCommand]
    private void StartTuyaAccountSwitch()
    {
        TuyaLoginStatus = "";
        TuyaSwitchingAccount = true;
    }

    [RelayCommand]
    private void CancelTuyaAccountSwitch()
    {
        TuyaClientId = ThirdPartyHub.Instance.TuyaAccount;
        TuyaSecret = ThirdPartyHub.Instance.TuyaSecret;
        TuyaAppUid = ThirdPartyHub.Instance.TuyaAppUid;
        TuyaRegionIndex = TuyaRegionIndexOf(ThirdPartyHub.Instance.TuyaRegionKey);
        TuyaLoginStatus = "";
        TuyaSwitchingAccount = false;
    }

    /// <summary>区域下拉的顺序：与 <see cref="TuyaRegion"/> 的枚举顺序一致。</summary>
    private static int TuyaRegionIndexOf(string? key) => key?.ToLowerInvariant() switch
    {
        "us" => 1,
        "ue" => 2,
        "eu" => 3,
        "we" => 4,
        "in" => 5,
        "sg" => 6,
        _ => 0,
    };

    private static TuyaRegion TuyaRegionAt(int index) => index switch
    {
        1 => TuyaRegion.UsWest,
        2 => TuyaRegion.UsEast,
        3 => TuyaRegion.EuCentral,
        4 => TuyaRegion.EuWest,
        5 => TuyaRegion.India,
        6 => TuyaRegion.Singapore,
        _ => TuyaRegion.China,
    };

    /// <summary>
    /// 连接涂鸦云：保存 Access ID / Secret / 区域并验证一次，成功后立刻同步设备。
    /// 账号本身不用在这里登录——设备是通过「智能生活」App 扫码授权给这个云项目的。
    /// </summary>
    [RelayCommand]
    private async Task LoginTuyaAsync()
    {
        var clientId = (TuyaClientId ?? "").Trim();
        var secret = (TuyaSecret ?? "").Trim();
        if (clientId.Length == 0 || secret.Length == 0)
        {
            TuyaLoginStatus = "先填 Access ID 和 Access Secret";
            return;
        }

        TuyaLoggingIn = true;
        TuyaLoginStatus = "正在连接涂鸦云…";
        try
        {
            var (count, detail) = await ThirdPartyHub.Instance.AuthorizeTuyaAsync(
                clientId, secret, TuyaRegionAt(TuyaRegionIndex), (TuyaAppUid ?? "").Trim(), CancellationToken.None);
            TuyaLoginStatus = detail;
            Log($"涂鸦连接：devices={count}");
            TuyaConnectedAccount = clientId;
            TuyaConnected = true;
            TuyaSwitchingAccount = false;
            await ScanThirdPartyInternalAsync(force: true);
        }
        catch (Exception ex)
        {
            TuyaLoginStatus = $"连接失败：{ex.Message}";
            Log($"涂鸦连接失败：{ex.Message}");
            DesktopLog.Write($"tuya login {clientId}: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            TuyaLoggingIn = false;
        }
    }

    public bool HasThirdPartyDevices => ThirdPartyDeviceItems.Count > 0;
    /// <summary>「扫描」按钮能不能点：接入关着、开发模式关闭或正在扫时都不该再发广播。</summary>
    public bool CanScanThirdParty => DeveloperEntriesVisible && ThirdPartyEnabled && !ThirdPartyScanning;

    public string ThirdPartyScanButtonText => ThirdPartyScanning ? "扫描中…" : "扫描局域网";

    partial void OnThirdPartyScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanScanThirdParty));
        OnPropertyChanged(nameof(ThirdPartyScanButtonText));
        OnPropertyChanged(nameof(ShowThirdPartyPageLoading));
        OnPropertyChanged(nameof(ShowThirdPartyPageEmpty));
        OnPropertyChanged(nameof(ShowThirdPartyRefreshing));
        OnPropertyChanged(nameof(ThirdPartyStatusLine));
    }

    partial void OnThirdPartyStatusTextChanged(string value) => OnPropertyChanged(nameof(ThirdPartyStatusLine));

    partial void OnThirdPartyEnabledChanged(bool value)
    {
        AppSettingsStore.SetThirdPartyEnabled(value);
        OnPropertyChanged(nameof(CanScanThirdParty));
        if (!value)
        {
            // 关：只把第三方那一段摘掉，米家设备与配置原样保留
            _allDevices = _allDevices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
            _thirdPartyKnownCount = 0;
            ThirdPartyPendingCount = 0;
            RebuildVisibleDevices();
            RebuildHomeGroups();
            ApplyFilter();
            UpdateStats();
            ThirdPartyStatusText = "已关闭，不再扫描局域网";
            Log("已关闭第三方设备接入");
            return;
        }

        ThirdPartyStatusText = "正在扫描局域网…";
        Log("已开启第三方设备接入");
        _ = ScanThirdPartyInternalAsync(force: true);
    }

    [RelayCommand]
    private async Task ScanThirdPartyAsync()
    {
        if (!ThirdPartyEnabled)
        {
            ThirdPartyStatusText = "先打开上面的「局域网接入」再扫描";
            return;
        }
        await ScanThirdPartyInternalAsync(force: true);
    }

    [RelayCommand]
    private void SaveThirdPartyHosts()
    {
        var hosts = (ThirdPartyManualHosts ?? "")
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        GreeProvider.SetManualHosts(hosts);
        MideaProvider.SetManualHosts(hosts);
        RoborockProvider.SetManualHosts(hosts);
        ThirdPartyManualHosts = string.Join(", ", hosts);
        ThirdPartyStatusText = hosts.Count == 0
            ? "已清空手工 IP"
            : $"已保存 {hosts.Count} 个手工 IP，点「扫描」验证";
    }

    /// <summary>
    /// 扫描并合并第三方设备。<paramref name="force"/> 为 false 时按 5 分钟节流，
    /// 轮到轮询每拍都会调用，但真正发广播的只有到点的那一次。
    /// </summary>
    private async Task LoadThirdPartyDevicesAsync(bool force, string? homeId = null)
        => await ScanThirdPartyInternalAsync(force, homeId, fromSettings: false);

    private async Task ScanThirdPartyInternalAsync(bool force, string? homeId = null, bool fromSettings = true)
    {
        if (_client is null || !DeveloperEntriesVisible || !ThirdPartyEnabled) return;
        homeId ??= SelectedHome?.Id;
        if (string.IsNullOrEmpty(homeId) || !ThirdPartyHub.Instance.Enabled) return;

        // 非强制的轮询扫描：节流命中或已有扫描在跑就直接跳过
        if (!force && (ThirdPartyScanning || Environment.TickCount64 - _lastThirdPartyScanAt < ThirdPartyRescanIntervalMs))
            return;

        // 强制扫描（登录 / 授权 / 手动点扫描）排队等正在跑的那一轮结束再扫一遍：
        // 那一轮可能在登录之前就开始了，直接返回的话新授权的设备要等下一轮轮询才会出现
        await _thirdPartyScanGate.WaitAsync();
        try
        {
            // 等锁期间刚有一轮非强制扫描扫完的话，这次强制刷新已经过时，照常再扫一次即可
            if (!DeveloperEntriesVisible) return;
            if (!force && Environment.TickCount64 - _lastThirdPartyScanAt < ThirdPartyRescanIntervalMs) return;

            ThirdPartyScanning = true;
            _lastThirdPartyScanAt = Environment.TickCount64;
            if (fromSettings) ThirdPartyStatusText = "正在扫描局域网…";
            try
            {
                // 扫描要 3 秒，放后台跑；回包只更新品牌客户端内部设备表
                var found = await ThirdPartyHub.Instance.DiscoverAllAsync(CancellationToken.None);
                // 扫描期间开发者模式被关掉：结果只留在 Hub 内部缓存，不投影到任何界面
                if (!DeveloperEntriesVisible) return;
                if (force)
                {
                    Log($"第三方扫描：{found} 台（格力 / 美的 / 石头 / 涂鸦 / 海尔）");
                    // 启动取证：第三方接入出问题时，先看这一行有没有打出来
                    RuntimeDiagnostics.Note($"thirdparty brands=gree,midea,roborock,tuya,haier found={found}");
                }

                var targetHomeId = homeId;
                var projectedNow = new List<MijiaDevice>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!DeveloperEntriesVisible) return;
                    RefreshThirdPartyRows();
                    ThirdPartyPendingCount = ThirdPartyHub.Instance.PendingCount();

                    if (_client is null || string.IsNullOrEmpty(targetHomeId)) return;

                    // 投影必须在 UI 线程上建：同一个 did 复用旧实例，SetDisplayName 会触发绑定更新
                    var projected = ApplyThirdPartyProjection(targetHomeId);
                    projectedNow = projected;

                    if (projected.Count != _thirdPartyKnownCount)
                    {
                        _thirdPartyKnownCount = projected.Count;
                        Log(projected.Count == 0
                            ? "第三方设备都不在线了"
                            : $"已接入 {projected.Count} 台第三方设备");
                    }
                });

                // 云端档案刚补上的设备图立刻铺上，不用等下一次整表刷新
                await LoadThirdPartyIconsAsync(projectedNow);

                if (fromSettings)
                {
                    var pending = ThirdPartyHub.Instance.PendingCount();
                    ThirdPartyPendingCount = pending;
                    ThirdPartyStatusText = found > 0
                        ? pending > 0
                            ? $"发现 {found} 台设备，其中 {pending} 台待确认：在下方「发现新设备」里点「添加」或「忽略」"
                            : $"发现 {found} 台设备"
                        : "没有发现设备：确认电脑和空调在同一网段、2.4G、没开 AP 隔离，或填手工 IP 再扫";
                }

                // 刚接进来的设备先补一拍状态，卡片不用等下一次轮询才亮
                if (_thirdPartyKnownCount > 0) await RefreshStatesAsync(includeMetrics: false);
            }
            catch (Exception ex)
            {
                // 扫描失败（网卡没就绪 / 广播被挡）不阻塞启动，下一轮再试
                Log($"扫描第三方设备失败：{ex.Message}");
                if (fromSettings) ThirdPartyStatusText = $"扫描失败：{ex.Message}";
            }
            finally
            {
                ThirdPartyScanning = false;
                _thirdPartyScanSettled = true;
                // 扫描失败时不会走到 ApplyFilter，这里补一次通知让加载态收起来
                OnPropertyChanged(nameof(ShowThirdPartyPageLoading));
                OnPropertyChanged(nameof(ShowThirdPartyPageEmpty));
            }
        }
        finally
        {
            _thirdPartyScanGate.Release();
        }
    }

    /// <summary>
    /// 按 Hub 当前接入清单重建「第三方那一段」卡片（必须在 UI 线程调用）。
    /// 只替换第三方部分：MergeDevices 是整表替换语义，直接拿它合会清空米家设备；
    /// 投影实例由 Hub 缓存复用，所以既有卡片绑定不会断，掉线 / 移除的第三方设备也会被剔掉。
    /// </summary>
    private List<MijiaDevice> ApplyThirdPartyProjection(string homeId)
    {
        if (!DeveloperEntriesVisible) return new List<MijiaDevice>();
        var cloud = _allDevices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
        // 先把米家这边的设备身份同步过去：已在米家接入的石头不在第三方页重复出现
        ThirdPartyHub.Instance.SetMijiaDevices(cloud);
        // 投影必须在 UI 线程上建：同一个 did 复用旧实例，SetDisplayName 会触发绑定更新
        var projected = ThirdPartyHub.Instance.BuildProjection(homeId);
        _allDevices = cloud.Concat(projected).ToList();
        ApplyRoomOverrides(_allDevices);
        ApplyNameOverrides(_allDevices);
        RebuildVisibleDevices();
        RebuildHomeGroups();
        ApplyFilter();
        UpdateStats();
        return projected;
    }

    /// <summary>「发现新设备」里点「添加」：确认接入并立刻投影成设备卡。</summary>
    public async Task ApproveThirdPartyDeviceAsync(ThirdPartyPendingInfo item)
    {
        if (!DeveloperEntriesVisible) return;
        var room = string.IsNullOrWhiteSpace(item.Room) ? "" : item.Room.Trim();
        var did = $"{item.Brand}:{item.Id}";
        var assigned = room.Length > 0
            && room != "未分配房间"
            && !string.Equals(room, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal);
        if (assigned) AppSettingsStore.SetRoomOverride(did, room);
        else AppSettingsStore.ClearRoomOverride(did);
        ThirdPartyHub.Instance.ApproveDevice(item.Brand, item.Id);
        ThirdPartyHub.Instance.RefreshCache();
        Log(assigned
            ? $"接入第三方设备：{item.Name} · 归到「{room}」"
            : $"接入第三方设备：{item.Name}");
        await RefreshThirdPartyAfterDecisionAsync(refreshStates: true);
    }

    /// <summary>「发现新设备」里点「忽略」：记住这台，之后再扫到也不再列出。</summary>
    public async Task IgnoreThirdPartyDeviceAsync(ThirdPartyPendingInfo item)
    {
        ThirdPartyHub.Instance.IgnoreDevice(item.Brand, item.Id);
        ThirdPartyHub.Instance.RefreshCache();
        Log($"忽略第三方设备：{item.Name}");
        await RefreshThirdPartyAfterDecisionAsync(refreshStates: false);
    }

    /// <summary>「发现新设备」里点「全部忽略」：整层楼 / 邻居的空调一次全忽略掉。</summary>
    public async Task IgnoreAllThirdPartyPendingAsync()
    {
        var items = ThirdPartyPendingItems.ToList();
        if (items.Count == 0) return;
        foreach (var item in items) ThirdPartyHub.Instance.IgnoreDevice(item.Brand, item.Id);
        ThirdPartyHub.Instance.RefreshCache();
        Log($"忽略 {items.Count} 台第三方设备");
        await RefreshThirdPartyAfterDecisionAsync(refreshStates: false);
    }

    /// <summary>「已接入」里点「移除」：清掉接入选择，设备回到「发现新设备」可重新添加或忽略。</summary>
    public async Task RemoveThirdPartyDeviceAsync(ThirdPartyDeviceInfo item)
    {
        if (!item.Removable || string.IsNullOrEmpty(item.Id)) return;
        ThirdPartyHub.Instance.RemoveApprovedDevice(item.Brand, item.Id);
        ThirdPartyHub.Instance.RefreshCache();
        Log($"移除第三方设备：{item.Name}");
        await RefreshThirdPartyAfterDecisionAsync(refreshStates: false);
    }

    private async Task RefreshThirdPartyAfterDecisionAsync(bool refreshStates)
    {
        var homeId = SelectedHome?.Id;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_client is not null && !string.IsNullOrEmpty(homeId))
                _thirdPartyKnownCount = ApplyThirdPartyProjection(homeId).Count;
            ThirdPartyPendingCount = ThirdPartyHub.Instance.PendingCount();
            RefreshThirdPartyRows();
        });
        // 刚接入的设备先补一拍状态，卡片不用等下一次轮询才亮
        if (refreshStates && _thirdPartyKnownCount > 0)
            await RefreshStatesAsync(includeMetrics: false);
    }

    private void RefreshThirdPartyRows()
    {
        var roomOptions = BuildThirdPartyRoomOptions();

        // 只列当前品牌页签自己的设备：格力页不混入美的 / 石头 / 涂鸦，水电燃气页不显示
        var brand = SetupTabBrand(ThirdPartySetupTab);
        var rows = brand is null
            ? new List<ThirdPartyDeviceInfo>()
            : ThirdPartyHub.Instance.DevicesForDisplay(brand);
        ThirdPartyDeviceItems.Clear();
        foreach (var row in rows)
        {
            row.RoomOptions = roomOptions;
            row.Room = ThirdPartyRoomOf(row.Brand, row.Id);
            var item = row;
            row.RoomChanged = value => SetThirdPartyDeviceRoom(item, value);
            ThirdPartyDeviceItems.Add(row);
        }
        OnPropertyChanged(nameof(HasThirdPartyDevices));

        // 保留用户在待确认行里刚选好的房间：后台刷新 / 补一拍状态时不跳回默认
        var picked = ThirdPartyPendingItems
            .Where(i => !string.IsNullOrWhiteSpace(i.Room)
                && i.Room != "未分配房间"
                && !string.Equals(i.Room, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            .GroupBy(i => $"{i.Brand}:{i.Id}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Room, StringComparer.OrdinalIgnoreCase);

        var pending = brand is null
            ? new List<ThirdPartyPendingInfo>()
            : ThirdPartyHub.Instance.PendingDevicesForDisplay(brand);
        ThirdPartyPendingItems.Clear();
        foreach (var row in pending)
        {
            row.RoomOptions = roomOptions;
            row.Room = picked.TryGetValue($"{row.Brand}:{row.Id}", out var chosen)
                ? chosen
                : "未分配房间";
            ThirdPartyPendingItems.Add(row);
        }
        OnPropertyChanged(nameof(HasThirdPartyPendingItems));
        OnPropertyChanged(nameof(ThirdPartyPendingHint));
    }

    /// <summary>第三方设备行可选的房间：当前家庭已有房间 + 未分配房间（不出现「第三方」伪房间）。</summary>
    private List<IPickOption> BuildThirdPartyRoomOptions()
    {
        var names = new List<string>();
        if (SelectedHome != null && _client?.FindHome(SelectedHome.Id) is { } home)
            names.AddRange(home.Rooms.Select(r => r.Name));
        names.AddRange(_allDevices.Select(d => d.RoomName));
        names.AddRange(_cardDevices.Select(d => d.RoomName));
        var ordered = names
            .Where(n => !string.IsNullOrWhiteSpace(n)
                && !string.Equals(n.Trim(), ThirdPartyProjection.ThirdPartyRoomName, StringComparison.OrdinalIgnoreCase)
                && n != "未分配房间")
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(n => n, StringComparer.CurrentCulture)
            .ToList();
        ordered.Add("未分配房间");
        return ordered.Select(n => (IPickOption)new OptionItem { Label = n, Value = n }).ToList();
    }

    /// <summary>这台第三方设备在房间选择里显示的当前房间：本机覆盖优先，没覆盖按未分配房间。</summary>
    private static string ThirdPartyRoomOf(string brand, string id)
    {
        if (!string.IsNullOrWhiteSpace(id)
            && AppSettingsStore.TryGetRoomOverride($"{brand}:{id}", out var room)
            && !string.IsNullOrWhiteSpace(room)
            && !string.Equals(room, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            return room;
        return "未分配房间";
    }

    /// <summary>「已接入」里换房间：写本机房间覆盖，当前卡片立刻挪到新房间。</summary>
    private void SetThirdPartyDeviceRoom(ThirdPartyDeviceInfo item, string room)
    {
        if (string.IsNullOrWhiteSpace(item.Id)) return;
        var did = $"{item.Brand}:{item.Id}";
        var value = string.IsNullOrWhiteSpace(room) ? "未分配房间" : room.Trim();
        if (string.Equals(value, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
            AppSettingsStore.ClearRoomOverride(did);
        else
            AppSettingsStore.SetRoomOverride(did, value);

        var touched = false;
        foreach (var d in _allDevices)
        {
            if (!string.Equals(d.Did, did, StringComparison.OrdinalIgnoreCase)) continue;
            d.SetRoomName(value);
            touched = true;
        }
        if (!touched) return;

        RebuildVisibleDevices();
        ApplyFilter();
        RebuildRooms();
        RebuildHomeGroups();
        UpdateStats();
        SyncSceneGroups();
        RebuildAutomationMeta();
        RebuildAutomationGroups();
        _ = Task.Run(() => DeviceCacheStore.Save(_allDevices.ToList()));
        Log($"第三方设备「{item.Name}」归到「{value}」");
    }

    /// <summary>顶部页签对应的品牌标识：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 海尔；5 水电燃气、6 插件不列设备。</summary>
    private static string? SetupTabBrand(int tab) => tab switch
    {
        0 => "gree",
        1 => "midea",
        2 => "roborock",
        3 => "tuya",
        4 => "haier",
        _ => null,
    };

    partial void OnThirdPartySetupTabChanged(int value)
    {
        RefreshThirdPartyRows();
        if (value == 2 && DeveloperEntriesVisible)
            _ = ThirdPartyHub.Instance.CheckRoborockAuthAsync(CancellationToken.None);
        if (value == PluginSetupTabIndex && DeveloperEntriesVisible)
            _ = LoadPluginMarketAsync(force: false);
    }

    // ===== 第三方导航页：只放第三方设备，房间清单里不再出现「第三方」这一段 =====

    /// <summary>第三方导航页的在线设备清单：只认品牌标识，与房间归属无关。</summary>
    public ObservableCollection<MijiaDevice> ThirdPartyPageDevices { get; } = new();

    /// <summary>第三方导航页的离线设备清单：沉在页尾单独一段，和首页同一套折叠口径。</summary>
    public ObservableCollection<MijiaDevice> ThirdPartyPageOfflineDevices { get; } = new();

    [ObservableProperty] private bool _hasThirdPartyPageDevices;

    partial void OnHasThirdPartyPageDevicesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowThirdPartyRefreshing));
        OnPropertyChanged(nameof(ThirdPartyStatusLine));
    }

    public bool HasThirdPartyPageOfflineDevices => ThirdPartyPageOfflineDevices.Count > 0;

    /// <summary>页头说明：接入后就报在线 / 离线台数；只扫到没确认的设备时提示去接入设置挑。</summary>
    public string ThirdPartyPageSummary =>
        ThirdPartyPageDevices.Count + ThirdPartyPageOfflineDevices.Count == 0
            ? ThirdPartyPendingCount > 0
                ? $"发现 {ThirdPartyPendingCount} 台新设备待确认，点右上角「接入设置」添加"
                : "格力 / 美的 / 石头 / 涂鸦 / 海尔这类接入的设备会集中在这里"
            : $"局域网直连 · 在线 {ThirdPartyPageDevices.Count} 台 · 离线 {ThirdPartyPageOfflineDevices.Count} 台"
              + (ThirdPartyPendingCount > 0 ? $" · {ThirdPartyPendingCount} 台待确认" : "");

    /// <summary>
    /// 首次扫描 / 重扫中且清单还空着：页面先报加载态，别急着说「没有设备」。
    /// 早进页面、刚开机局域网还没热起来的那几秒都落在这里，扫完自动长出来。
    /// 接入关着或还没登录（没有客户端）时不转圈，直接走空态，免得永远转下去。
    /// </summary>
    public bool ShowThirdPartyPageLoading =>
        DeveloperEntriesVisible && _client is not null && ThirdPartyEnabled && ThirdPartyHub.Instance.Enabled
        && (ThirdPartyScanning || !_thirdPartyScanSettled)
        && !HasThirdPartyPageDevices && !HasThirdPartyPageOfflineDevices;

    /// <summary>空态：加载态之外、一台都没有时才出现。</summary>
    public bool ShowThirdPartyPageEmpty =>
        !ShowThirdPartyPageLoading && !HasThirdPartyPageDevices && !HasThirdPartyPageOfflineDevices;

    /// <summary>
    /// 缓存里的卡片已经铺出来、后台正在扫描刷新：只在状态行前转个小圈，
    /// 不挡已有设备，扫完自动对齐。
    /// </summary>
    public bool ShowThirdPartyRefreshing =>
        ThirdPartyScanning && (HasThirdPartyPageDevices || HasThirdPartyPageOfflineDevices);

    /// <summary>状态行文案：缓存卡片已在屏、后台正在刷新时这一行直接换成正在扫描，不再另弹一条提示。</summary>
    public string ThirdPartyStatusLine => ShowThirdPartyRefreshing
        ? "正在扫描局域网中的第三方设备…"
        : ThirdPartyStatusText;

    /// <summary>
    /// 第三方导航页重算清单：从当前上屏卡里挑第三方设备，隐藏的不露头；
    /// 搜索词跟着标题栏搜索框走，排序与首页 / 房间页同一套口径。
    /// </summary>
    private void RefreshThirdPartyPage()
    {
        var scoped = _cardDevices.Where(d => d.IsThirdParty && !d.IsHidden && MatchesSearch(d)).ToList();
        var online = OrderDevices(scoped.Where(d => d.IsOnline)).ToList();
        var offline = OrderDevices(scoped.Where(d => !d.IsOnline)).ToList();

        if (!SameSequence(ThirdPartyPageDevices, online))
        {
            ThirdPartyPageDevices.Clear();
            foreach (var d in online) ThirdPartyPageDevices.Add(d);
        }
        if (!SameSequence(ThirdPartyPageOfflineDevices, offline))
        {
            ThirdPartyPageOfflineDevices.Clear();
            foreach (var d in offline) ThirdPartyPageOfflineDevices.Add(d);
        }

        HasThirdPartyPageDevices = online.Count > 0;
        OnPropertyChanged(nameof(HasThirdPartyPageOfflineDevices));
        OnPropertyChanged(nameof(ThirdPartyPageSummary));
        OnPropertyChanged(nameof(ShowThirdPartyPageLoading));
        OnPropertyChanged(nameof(ShowThirdPartyPageEmpty));
        OnPropertyChanged(nameof(ShowThirdPartyRefreshing));
        OnPropertyChanged(nameof(ThirdPartyStatusLine));
    }

    /// <summary>第三方设备回读翻在线 / 离线（后台线程）：把卡片挪进挪出离线区，页头统计与接入设置同步刷新。</summary>
    private void OnThirdPartyProjectionOnlineChanged(string did, bool online)
    {
        void Apply()
        {
            if (_client is null || !DeveloperEntriesVisible) return;
            ApplyFilter();
            RebuildHomeGroups();
            UpdateStats();
            RefreshThirdPartyRows();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>从「第三方」页打开接入设置弹窗：扫描、手工 IP 与各品牌账号登录都在里面。</summary>
    [RelayCommand]
    private void OpenThirdPartySettings()
    {
        if (!DeveloperEntriesVisible) return;
        // 上次关弹窗时教程可能还开着，重新打开先回到页签内容
        IsTuyaGuideOpen = false;
        if (MideaSwitchingAccount) CancelMideaAccountSwitch();
        if (RoborockSwitchingAccount) CancelRoborockAccountSwitch();
        if (TuyaSwitchingAccount) CancelTuyaAccountSwitch();
        RefreshThirdPartyRows();
        IsThirdPartySetupOpen = true;
        if (ThirdPartySetupTab == PluginSetupTabIndex && DeveloperEntriesVisible)
            _ = LoadPluginMarketAsync(force: false);
    }

    [RelayCommand]
    private void CloseThirdPartySetup()
    {
        IsTuyaGuideOpen = false;
        IsThirdPartySetupOpen = false;
    }

    /// <summary>
    /// 开发模式切换后第三方相关界面随之隐藏 / 恢复：关掉时摘掉已投影的第三方设备并关闭弹窗，
    /// 重新打开时用 Hub 缓存把设备补回列表再重新扫描；不改第三方接入配置本身。
    /// </summary>
    private void ApplyDeveloperVisibilityToThirdParty(bool visible)
    {
        if (!visible)
        {
            IsTuyaGuideOpen = false;
            IsThirdPartySetupOpen = false;
            ThirdPartyScanning = false;
            _thirdPartyKnownCount = 0;
            ThirdPartyPendingCount = 0;
            ThirdPartyDeviceItems.Clear();
            ThirdPartyPendingItems.Clear();
            // 插件市场属于开发模式功能：关掉开发模式时整页收起，重新打开再按需拉清单
            PluginMarketItems.Clear();
            PluginMarketStatus = "打开本页自动获取插件清单";
            HasPluginMarketItems = false;
            _pluginIndexLoaded = false;
            _allDevices = _allDevices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
            OnPropertyChanged(nameof(HasThirdPartyDevices));
            OnPropertyChanged(nameof(HasThirdPartyPendingItems));
            OnPropertyChanged(nameof(CanScanThirdParty));
            RebuildVisibleDevices();
            RebuildHomeGroups();
            ApplyFilter();
            UpdateStats();
            RefreshThirdPartyPage();
            return;
        }

        if (_client is null || !ThirdPartyEnabled || !ThirdPartyHub.Instance.Enabled || string.IsNullOrEmpty(SelectedHome?.Id)) return;
        var projected = ApplyThirdPartyProjection(SelectedHome.Id);
        _thirdPartyKnownCount = projected.Count;
        ThirdPartyPendingCount = ThirdPartyHub.Instance.PendingCount();
        RefreshThirdPartyRows();
        _ = ScanThirdPartyInternalAsync(force: true);
    }
}
