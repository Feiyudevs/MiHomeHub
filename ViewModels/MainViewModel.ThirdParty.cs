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

    /// <summary>接入设置弹窗顶部页签：0 格力 / 1 美的 / 2 石头 / 3 涂鸦 / 4 水电燃气。</summary>
    [ObservableProperty] private int _thirdPartySetupTab;

    /// <summary>扫描进行中：设置页的「扫描」按钮据此置灰，避免重复发广播。</summary>
    [ObservableProperty] private bool _thirdPartyScanning;

    /// <summary>设置页那一行状态文案：扫描结果、失败原因都在这里给一句人话。</summary>
    [ObservableProperty] private string _thirdPartyStatusText = "启动时自动扫描；也可以点「扫描」立即查找";

    /// <summary>手工 IP：广播被路由器挡住时的兜底，多个用逗号分隔（格力 / 美的手工列表保持同一份）。</summary>
    [ObservableProperty] private string _thirdPartyManualHosts =
        string.Join(", ", GreeProvider.ManualHosts().Concat(MideaProvider.ManualHosts()).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>设置页的扫描结果列表。</summary>
    public ObservableCollection<ThirdPartyDeviceInfo> ThirdPartyDeviceItems { get; } = new();

    /// <summary>美居账号：只用于登录取 v3 设备密钥。</summary>
    [ObservableProperty] private string _mideaAccount = ThirdPartyHub.Instance.MideaAccount;

    /// <summary>美居密码：登录成功后加密保存，这里回填上次存下的密码。</summary>
    [ObservableProperty] private string _mideaPassword = ThirdPartyHub.Instance.MideaPassword;

    [ObservableProperty] private bool _mideaLoggingIn;

    [ObservableProperty] private string _mideaLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.MideaAccount)
        ? "未登录：v3 设备只出现在「已发现」里"
        : $"已登录：{ThirdPartyHub.Instance.MideaAccount}";

    public bool CanLoginMidea => !MideaLoggingIn;

    partial void OnMideaLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginMidea));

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
            if (total == 0)
            {
                MideaLoginStatus = "登录成功；当前没发现 v3 设备，等设备上线后再登录一次";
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
            // 重新扫描一次把新授权的 v3 设备投影进列表（顺带刷新 IP）
            await ScanThirdPartyInternalAsync(force: true);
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

    /// <summary>石头账号：邮箱或手机号，登录成功后本地控制不再依赖云端。</summary>
    [ObservableProperty] private string _roborockAccount = ThirdPartyHub.Instance.RoborockAccount;

    /// <summary>石头账号密码：登录成功后加密保存，这里回填上次存下的密码。</summary>
    [ObservableProperty] private string _roborockPassword = ThirdPartyHub.Instance.RoborockPassword;

    /// <summary>邮箱验证码：验证码登录才用，登录成功后立即清空。</summary>
    [ObservableProperty] private string _roborockCode = "";

    [ObservableProperty] private bool _roborockSendingCode;

    [ObservableProperty] private bool _roborockLoggingIn;

    [ObservableProperty] private string _roborockLoginStatus = string.IsNullOrEmpty(ThirdPartyHub.Instance.RoborockAccount)
        ? "未登录：登录一次即可接入石头扫地机"
        : $"已登录：{ThirdPartyHub.Instance.RoborockAccount}";

    public bool CanSendRoborockCode => !RoborockSendingCode && !RoborockLoggingIn;

    public bool CanLoginRoborock => !RoborockLoggingIn;

    partial void OnRoborockSendingCodeChanged(bool value) => OnPropertyChanged(nameof(CanSendRoborockCode));

    partial void OnRoborockLoggingInChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendRoborockCode));
        OnPropertyChanged(nameof(CanLoginRoborock));
    }

    /// <summary>发石头邮箱验证码：不自动重试，云对发码有 1 次/秒、3 次/分、10 次/小时限制。</summary>
    [RelayCommand]
    private async Task SendRoborockCodeAsync()
    {
        var account = (RoborockAccount ?? "").Trim();
        if (account.Length == 0)
        {
            RoborockLoginStatus = "先填石头 App 的注册邮箱";
            return;
        }
        if (!account.Contains('@'))
        {
            RoborockLoginStatus = "验证码只发到邮箱；手机号账号请用密码登录";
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
    /// 石头账号 + 密码登录（手机号 / 邮箱都行）：成功后云端清单落到本机，投影进设备列表。
    /// localKey / 设备 IP 都在这一步拿到，之后控制全部走局域网。
    /// </summary>
    [RelayCommand]
    private async Task LoginRoborockAsync()
    {
        var account = (RoborockAccount ?? "").Trim();
        var password = RoborockPassword ?? "";
        if (account.Length == 0 || password.Length == 0)
        {
            RoborockLoginStatus = "先填账号和密码";
            return;
        }

        RoborockLoggingIn = true;
        RoborockLoginStatus = "正在登录石头…";
        try
        {
            var count = await ThirdPartyHub.Instance.LoginRoborockWithPasswordAsync(
                account, password, CancellationToken.None);
            RoborockLoginStatus = count == 0
                ? "登录成功，但这个账号下没有扫地机"
                : $"登录成功，已同步 {count} 台扫地机";
            Log($"石头密码登录：devices={count}");
            // 登录只拿到清单，IP 还要靠局域网广播补一次，所以立刻重扫
            await ScanThirdPartyInternalAsync(force: true);
        }
        catch (Exception ex)
        {
            RoborockLoginStatus = $"登录失败：{ex.Message}";
            Log($"石头登录失败：{ex.Message}");
            DesktopLog.Write($"roborock password-login {account}: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            RoborockLoggingIn = false;
        }
    }

    /// <summary>石头邮箱验证码登录：适合没设密码 / 忘了密码的邮箱账号。</summary>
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

    /// <summary>区域下拉的选中项：设备归属哪个区就选哪个，跨区查不到设备。</summary>
    [ObservableProperty] private int _tuyaRegionIndex = TuyaRegionIndexOf(ThirdPartyHub.Instance.TuyaRegionKey);

    /// <summary>授权给云项目的「智能生活」App 账号 UID：设备清单要按这个账号的家庭去查。</summary>
    [ObservableProperty] private string _tuyaAppUid = ThirdPartyHub.Instance.TuyaAppUid;

    [ObservableProperty] private bool _tuyaLoggingIn;

    [ObservableProperty] private string _tuyaLoginStatus = ThirdPartyHub.Instance.TuyaAccount.Length == 0
        ? "未连接：填云项目的 Access ID / Secret 后点「连接」"
        : $"已连接：{ThirdPartyHub.Instance.TuyaAccount}";

    public bool CanLoginTuya => !TuyaLoggingIn;

    partial void OnTuyaLoggingInChanged(bool value) => OnPropertyChanged(nameof(CanLoginTuya));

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
    /// <summary>「扫描」按钮能不能点：接入关着或正在扫时都不该再发广播。</summary>
    public bool CanScanThirdParty => ThirdPartyEnabled && !ThirdPartyScanning;

    partial void OnThirdPartyScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanScanThirdParty));
        OnPropertyChanged(nameof(ShowThirdPartyPageLoading));
        OnPropertyChanged(nameof(ShowThirdPartyPageEmpty));
        OnPropertyChanged(nameof(ShowThirdPartyRefreshing));
    }

    partial void OnThirdPartyEnabledChanged(bool value)
    {
        AppSettingsStore.SetThirdPartyEnabled(value);
        OnPropertyChanged(nameof(CanScanThirdParty));
        if (!value)
        {
            // 关：只把第三方那一段摘掉，米家设备与配置原样保留
            _allDevices = _allDevices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
            _thirdPartyKnownCount = 0;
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
        if (_client is null || !ThirdPartyEnabled) return;
        homeId ??= SelectedHome?.Id;
        if (string.IsNullOrEmpty(homeId) || !ThirdPartyHub.Instance.Enabled) return;

        var now = Environment.TickCount64;
        if (!force && now - _lastThirdPartyScanAt < ThirdPartyRescanIntervalMs) return;
        if (ThirdPartyScanning) return;

        ThirdPartyScanning = true;
        _lastThirdPartyScanAt = now;
        if (fromSettings) ThirdPartyStatusText = "正在扫描局域网…";
        try
        {
            // 扫描要 3 秒，放后台跑；回包只更新品牌客户端内部设备表
            var found = await ThirdPartyHub.Instance.DiscoverAllAsync(CancellationToken.None);
            if (force)
            {
                Log($"第三方扫描：{found} 台（格力 / 美的 / 石头 / 涂鸦）");
                // 启动取证：第三方接入出问题时，先看这一行有没有打出来
                RuntimeDiagnostics.Note($"thirdparty brands=gree,midea,roborock,tuya found={found}");
            }

            var targetHomeId = homeId;
            var projectedNow = new List<MijiaDevice>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RefreshThirdPartyRows();

                if (_client is null || string.IsNullOrEmpty(targetHomeId)) return;

                // 投影必须在 UI 线程上建：同一个 did 复用旧实例，SetDisplayName 会触发绑定更新
                var projected = ThirdPartyHub.Instance.BuildProjection(targetHomeId);
                projectedNow = projected;
                // 只替换「第三方那一段」：MergeDevices 是整表替换语义，直接拿它合会清空米家设备。
                // 投影实例由 Hub 缓存复用，所以既有卡片绑定不会断，掉线/移除的第三方设备也会被剔掉。
                var cloud = _allDevices.Where(d => !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
                _allDevices = cloud.Concat(projected).ToList();
                ApplyRoomOverrides(_allDevices);
                ApplyNameOverrides(_allDevices);
                RebuildVisibleDevices();
                RebuildHomeGroups();
                ApplyFilter();
                UpdateStats();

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
                ThirdPartyStatusText = found > 0
                    ? $"发现 {found} 台设备，已加入设备列表"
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

    private void RefreshThirdPartyRows()
    {
        var rows = ThirdPartyHub.Instance.DevicesForDisplay();
        ThirdPartyDeviceItems.Clear();
        foreach (var row in rows) ThirdPartyDeviceItems.Add(row);
        OnPropertyChanged(nameof(HasThirdPartyDevices));
    }

    // ===== 第三方导航页：只放第三方设备，房间清单里不再出现「第三方」这一段 =====

    /// <summary>第三方导航页的在线设备清单：只认品牌标识，与房间归属无关。</summary>
    public ObservableCollection<MijiaDevice> ThirdPartyPageDevices { get; } = new();

    /// <summary>第三方导航页的离线设备清单：沉在页尾单独一段，和首页同一套折叠口径。</summary>
    public ObservableCollection<MijiaDevice> ThirdPartyPageOfflineDevices { get; } = new();

    [ObservableProperty] private bool _hasThirdPartyPageDevices;

    partial void OnHasThirdPartyPageDevicesChanged(bool value) =>
        OnPropertyChanged(nameof(ShowThirdPartyRefreshing));

    public bool HasThirdPartyPageOfflineDevices => ThirdPartyPageOfflineDevices.Count > 0;

    /// <summary>页头说明：接入后就报在线 / 离线台数，没接入时给一句去哪开。</summary>
    public string ThirdPartyPageSummary =>
        ThirdPartyPageDevices.Count + ThirdPartyPageOfflineDevices.Count == 0
            ? "格力 / 美的 / 石头 / 涂鸦这类接入的设备会集中在这里"
            : $"局域网直连 · 在线 {ThirdPartyPageDevices.Count} 台 · 离线 {ThirdPartyPageOfflineDevices.Count} 台";

    /// <summary>
    /// 首次扫描 / 重扫中且清单还空着：页面先报加载态，别急着说「没有设备」。
    /// 早进页面、刚开机局域网还没热起来的那几秒都落在这里，扫完自动长出来。
    /// 接入关着或还没登录（没有客户端）时不转圈，直接走空态，免得永远转下去。
    /// </summary>
    public bool ShowThirdPartyPageLoading =>
        _client is not null && ThirdPartyEnabled && ThirdPartyHub.Instance.Enabled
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
    }

    /// <summary>从「第三方」页打开接入设置弹窗：扫描、手工 IP 与各品牌账号登录都在里面。</summary>
    [RelayCommand]
    private void OpenThirdPartySettings()
    {
        IsThirdPartySetupOpen = true;
    }

    [RelayCommand]
    private void CloseThirdPartySetup() => IsThirdPartySetupOpen = false;
}
