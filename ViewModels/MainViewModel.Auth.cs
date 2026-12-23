// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.Services.Telemetry;
using QRCoder;

namespace MiHomeHub.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private MijiaDevice? _drawerDevice;
    [ObservableProperty] private bool _isDrawerOpen;
    [ObservableProperty] private bool _isLoginOpen;
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private bool _isLogOpen;
    /// <summary>关于页「赞赏支持」：收款码弹窗，叠在设置弹窗之上，打开时设置不关。</summary>
    [ObservableProperty] private bool _isSupportOpen;

    [ObservableProperty] private bool _isLoggedIn;
    /// <summary>设置·账户：未登录时显示「扫码登录」。</summary>
    public bool ShowQrLoginAction => !IsLoggedIn;

    /// <summary>本机记住的米家账号（家庭浮层「账号」区）：按上次使用时间倒序，点一行就切过去。</summary>
    public ObservableCollection<AccountOption> Accounts { get; } = new();

    /// <summary>只有存过账号时才显示浮层里的账号区。</summary>
    [ObservableProperty] private bool _hasSavedAccounts;

    /// <summary>浮层里的登录入口文案：已登录时是「登录其他账号」，未登录时是「扫码登录」。</summary>
    public string LoginActionText => IsLoggedIn ? "登录其他账号" : "扫码登录";

    /// <summary>当前账号的头像直链，账号级数据：存进账号列表，切回来时不用重新问名片。</summary>
    private string _accountAvatarUrl = "";
    /// <summary>登录/扫码进行中：拦重复点，避免二次请求把抽屉状态打乱。</summary>
    private bool _authBusy;

    /// <summary>
    /// 扫码登录时的「仅本次生效」：勾上后凭证只留在内存，也不写设备缓存，
    /// 关掉应用或退出登录就什么都不剩，适合在公共电脑上临时看一下家里设备。
    /// </summary>
    [ObservableProperty] private bool _tempLogin;

    /// <summary>账户区的凭证说明：临时登录时说清楚不会留存。</summary>
    public string CredentialHint => MijiaAuth.PersistToDisk
        ? "凭证加密保存在本机 · 不上传第三方"
        : "临时登录 · 关闭应用后需重新扫码";

    partial void OnTempLoginChanged(bool value)
    {
        _auth.PersistCredentials = !value;
        OnPropertyChanged(nameof(CredentialHint));
        if (value)
        {
            // 勾上就代表「这台机器不留登录数据」：旧凭证与设备缓存当场清掉，不必等退出
            if (!IsLoggedIn) QrHint = "本次登录不保存，关闭应用后需重新扫码";
        }
    }

    /// <summary>
    /// 退出登录时桌面分区窗被整批收起（<see cref="DesktopHost.HideAll"/>），
    /// 这个标记留给下次登录成功后把它们按原布局放回桌面。
    /// </summary>
    private bool _desktopRestorePending;

    /// <summary>取消在途的扫码长轮询 / 换 token；关掉登录抽屉时打断，避免命令一直占着。</summary>
    private CancellationTokenSource? _authCts;
    /// <summary>当前这轮扫码流程的令牌副本：CTS 释放后仍能判断某个异步结果是不是已经被新一轮顶替。</summary>
    private CancellationToken _authToken;

    private CancellationToken BeginAuth()
    {
        _authCts?.Cancel();
        _authCts?.Dispose();
        _authCts = new CancellationTokenSource();
        _authToken = _authCts.Token;
        _authBusy = true;
        return _authToken;
    }

    private void CancelAuth()
    {
        try { _authCts?.Cancel(); }
        catch { /* 取消失败不影响关抽屉 */ }
        try { _authCts?.Dispose(); }
        catch { }
        _authCts = null;
        _authToken = default;
        _authBusy = false;
    }

    /// <summary>这一轮扫码流程是否还是最新的（刷新 / 关面板后旧流程的回包直接作废）。</summary>
    private bool IsAuthCurrent(CancellationToken ct) => _authBusy && _authToken == ct;

    /// <summary>二维码按钮文案：还没出码是「获取二维码」，出过码后变成「刷新二维码」。</summary>
    public string QrActionText => QrImage is not null ? "刷新二维码" : "获取二维码";

    partial void OnQrImageChanged(Bitmap? value) => OnPropertyChanged(nameof(QrActionText));

    /// <summary>登录面板一打开就自动取码，用户不用再点一下按钮；关掉时收掉长轮询并释放二维码位图。</summary>
    partial void OnIsLoginOpenChanged(bool value)
    {
        if (!value)
        {
            CancelAuth();
            ClearQrImage();
            return;
        }
        if (!_authBusy) _ = QrLoginAsync();
    }

    /// <summary>清空并释放二维码位图；Skia 像素在原生堆，光置 null 不 Dispose 会一直占内存。</summary>
    private void ClearQrImage()
    {
        var old = QrImage;
        QrImage = null;
        old?.Dispose();
    }

    /// <summary>
    /// 登录入口：打开登录面板并自动取码（见 <see cref="OnIsLoginOpenChanged"/>）。
    /// </summary>
    [RelayCommand]
    private void Login()
    {
        // 扫码换号前先把手上的账号存进列表：新账号登录成功后还能一键切回来
        RememberCurrentAccount();
        IsHomeOpen = false;
        IsSettingsOpen = false;
        var wasOpen = IsLoginOpen;
        IsLoginOpen = true;
        // 面板本来就开着（没触发 IsLoginOpen 变更）时手动再来一轮
        if (wasOpen) _ = QrLoginAsync();
    }

    /// <summary>
    /// 启动自动登录：last 会话过期也直接用 passToken 换新 serviceToken，
    /// 只有换不到才把登录面板露出来让用户扫码。
    /// </summary>
    private async Task AutoLoginAsync()
    {
        var ct = BeginAuth();
        try
        {
            if (await _auth.RefreshServiceTokenAsync(ct))
            {
                FinishLogin("auto");
                Log("自动登录成功");
                await InitClientAsync(refreshToken: false);
                return;
            }
            Log($"自动登录失败：{_auth.LastRefreshError ?? "未知错误"}");
        }
        catch (Exception ex)
        {
            Log($"自动登录出错：{ex.Message}");
        }
        finally
        {
            if (_authToken == ct) _authBusy = false;
        }

        if (_auth.HasValidAuth()) return;
        QrHint = "登录已失效，请重新扫码登录";
        IsLoginOpen = true;
    }

    /// <summary>获取 / 刷新二维码并等待扫码（登录面板里唯一入口）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task QrLoginAsync()
    {
        IsSettingsOpen = false;
        IsLoginOpen = true;

        // 扫码前记着现在是谁：扫完 uid 变了说明换了个账号，界面数据要整批重来
        var beforeUid = _auth.Auth.UserId;
        // 重新取码（刷新 / 重试）先顶掉上一轮长轮询：旧流程的回包靠 IsAuthCurrent 丢弃，不会冲掉新码状态
        var ct = BeginAuth();
        ClearQrImage();
        QrHint = "正在获取二维码…";
        try
        {
            var data = await _auth.GetQrLoginDataAsync(ct);
            if (!IsAuthCurrent(ct)) return;
            if (data == null)
            {
                QrHint = ct.IsCancellationRequested ? "已取消" : "获取二维码失败，请重试";
                return;
            }

            using var qr = new QRCodeGenerator();
            using var data1 = qr.CreateQrCode(data.Value.loginUrl, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data1);
            // QRCoder 的参数是 pixelsPerModule（每模块像素），不是总边长。
            // 误传 480 时，长 URL 的 QR（约 40–70 模块）会生成上万像素位图，
            // 解码/编码裸缓冲轻松吃掉约 1GB（实测打开登录点一下就涨）。
            // 取 10：成图约 400–700px，对 240px 展示框（含高分屏）足够清晰。
            var bytes = png.GetGraphic(10);
            var oldQr = QrImage;
            QrImage = new Bitmap(new MemoryStream(bytes));
            oldQr?.Dispose();

            QrHint = "请用米家 App 扫描上方二维码";
            Log("二维码已生成，等待扫码…");

            var ok = await _auth.WaitForScanAsync(data.Value.lp, ct);
            if (!IsAuthCurrent(ct)) return;
            // 凭证其实已经换到（只是长轮询回来的状态有偏差）时按成功处理，别把用户留在失败提示上
            if (!ok && _auth.HasValidAuth())
            {
                Log($"扫码返回失败但凭证已就绪，按成功处理：{_auth.LastScanError}");
                ok = true;
            }
            if (ok)
            {
                // 扫的是另一个账号：先把上一个账号的界面数据清干净，两个账号的设备不能混着显示
                var switchedAccount = !string.IsNullOrEmpty(beforeUid)
                    && !string.Equals(beforeUid, _auth.Auth.UserId, StringComparison.Ordinal);
                if (switchedAccount)
                {
                    ResetSessionUi(clearAvatarCaches: false);
                    CameraGo2Rtc.ClearAccountConfig();
                    Log("登录了另一个米家账号，已清空上一个账号的界面数据");
                }
                FinishLogin("qr");
                Log("登录成功");
                await InitClientAsync();
            }
            else
            {
                QrHint = "扫码超时或失败，请重试";
                ClearQrImage();
                Log($"扫码失败：{_auth.LastScanError ?? "无响应"}");
            }
        }
        catch (OperationCanceledException)
        {
            // 被新一轮刷新或关面板打断的旧流程什么都不该改
            if (!IsAuthCurrent(ct)) return;
            QrHint = "已取消";
            ClearQrImage();
        }
        catch (Exception ex)
        {
            if (!IsAuthCurrent(ct)) return;
            QrHint = $"登录出错：{ex.Message}";
            Log($"错误：{ex.Message}");
        }
        finally
        {
            if (_authToken == ct) _authBusy = false;
        }
    }

    private void FinishLogin(string mode)
    {
        CancelAuth();
        IsLoggedIn = true;
        StatusText = MijiaAuth.PersistToDisk ? "已登录" : "已登录 · 临时";
        QrHint = "登录成功";
        ClearQrImage();
        IsLoginOpen = false;
        // 登录成功就把这个账号记进本机账号列表（名片稍后补昵称与头像）
        RememberCurrentAccount();
        // 只记登录方式与结果，不记账号/昵称/家庭
        TelemetryService.Track("mijia_login", "米家登录", new Dictionary<string, object?>
        {
            ["mode"] = mode,
            ["ok"] = true,
        });
    }

    /// <summary>
    /// 退出登录：把当前账号从本机账号列表里删掉，会话与登录数据一起清——
    /// 凭证文件删除（连 passToken）、设备缓存与摄像头串流配置一并清空。
    /// 列表里还有别的账号时，浮层留在原地让人直接点一个切过去；一个不剩才弹扫码登录。
    /// </summary>
    [RelayCommand]
    private void Logout()
    {
        if (_authBusy) return;
        var uid = _auth.Auth.UserId;
        // 先按当前账号删缓存文件与账号记录，再清凭证（缓存路径靠 ActiveUid 定位）
        if (!string.IsNullOrEmpty(uid) && MijiaAuth.PersistToDisk) AccountStore.Remove(uid);
        DeviceCacheStore.Clear();
        // 账号级数据（快捷键 / 定时联动 / 桌面布局 / 3D 方案）跟着账号一起删：先让排队中的旧写入作废 / 落完
        HotkeyStore.AbortPendingWrites();
        DesktopGroupStore.Flush();
        AccountScopedData.DeleteAccount(uid);
        AccountScopedData.DeleteGuest();
        AccountStore.ActiveUid = "";
        _auth.Logout();
        // 临时登录开关跟着复位：退出后回到「默认保存」的常态
        TempLogin = false;
        CameraGo2Rtc.ClearAccountConfig();
        _desktopRestorePending = true;
        ResetSessionUi();
        IsLoggedIn = false;
        StatusText = "未登录";
        IsDrawerOpen = false;
        _drawerBackStack.Clear();
        RaiseDrawerBackState();
        IsSettingsOpen = false;
        ClearQrImage();
        ReloadAccounts();
        // 还有别的账号：留在浮层里直接选，不硬弹二维码；一个都没有才开登录抽屉
        var hasOther = Accounts.Any(a => !a.IsAdd);
        IsLoginOpen = !hasOther;
        IsHomeOpen = hasOther;
        QrHint = hasOther
            ? "已退出登录，点一个账号继续，或扫码登录"
            : "已退出登录，本机登录数据已清除，需重新扫码";
        OnPropertyChanged(nameof(CredentialHint));
        Log(hasOther ? "已退出登录，本机还记着其他账号" : "已退出登录，本机登录数据已清除");
    }

    /// <summary>家庭浮层里点一行账号：把凭证换成它的，清空界面后重新拉设备。</summary>
    [RelayCommand]
    private async Task SwitchAccount(AccountOption? option)
    {
        if (option == null || _authBusy) return;
        // 「＋ 登录」占位：只是打开扫码，不动当前账号
        if (option.IsAdd)
        {
            Login();
            return;
        }
        // 选中即收起浮层，和切换家庭同一个手感
        IsHomeOpen = false;
        if (option.IsCurrent) return;

        var record = AccountStore.Load()
            .FirstOrDefault(r => string.Equals(r.Uid, option.Uid, StringComparison.Ordinal));
        if (record == null)
        {
            ReloadAccounts();
            Log("这个账号在本机已经找不到了，请重新扫码登录");
            return;
        }

        // 切走之前先把手上的凭证快照更新一遍
        RememberCurrentAccount();
        ApplyAccount(record);
        Log($"已切换账号：{option.DisplayName}");
        await InitClientAsync();
    }

    /// <summary>
    /// 应用一个已保存账号：换凭证、清界面、复位登录态，头像先用记下的直链补上。
    /// 登录抽屉里的扫码换号也走这里，两处口径一致。
    /// </summary>
    private void ApplyAccount(AccountRecord record)
    {
        _auth.SwitchTo(record.Auth.Clone());
        // 头像与设备都是账号级：换号后整批重建，头像文件仍按 uid 留在缓存里
        ResetSessionUi(clearAvatarCaches: false);
        CameraGo2Rtc.ClearAccountConfig();
        AccountNickName = record.NickName;
        _accountAvatarUrl = record.AvatarUrl;
        IsLoggedIn = true;
        StatusText = MijiaAuth.PersistToDisk ? "已登录" : "已登录 · 临时";
        IsLoginOpen = false;
        IsSettingsOpen = false;
        ClearQrImage();
        QrHint = "登录成功";
        _desktopRestorePending = true;
        ReloadAccounts();
        OnPropertyChanged(nameof(CredentialHint));
        if (!string.IsNullOrWhiteSpace(record.AvatarUrl))
            _ = LoadCurrentAvatarAsync(record.Uid, record.AvatarUrl);
    }

    private async Task LoadCurrentAvatarAsync(string uid, string url)
    {
        var bitmap = await AvatarCache.LoadAsync(uid, url);
        if (bitmap is not null) await Dispatcher.UIThread.InvokeAsync(() => AccountAvatar = bitmap);
    }

    /// <summary>
    /// 把当前登录的账号写进本机账号列表（按 uid 覆盖）。
    /// 只在真的登录着且允许落盘时写；名片没取回来时保留列表里原有的昵称与头像。
    /// </summary>
    private void RememberCurrentAccount()
    {
        if (!IsLoggedIn || !MijiaAuth.PersistToDisk) return;
        var auth = _auth.Auth;
        if (string.IsNullOrWhiteSpace(auth.UserId)) return;
        if (string.IsNullOrWhiteSpace(auth.PassToken) && string.IsNullOrWhiteSpace(auth.ServiceToken)) return;

        var records = AccountStore.Load();
        var record = records.FirstOrDefault(r => string.Equals(r.Auth?.UserId, auth.UserId, StringComparison.Ordinal));
        var changed = record == null;
        if (record == null)
        {
            record = new AccountRecord();
            records.Add(record);
        }

        if (record.Uid != auth.UserId) { record.Uid = auth.UserId; changed = true; }
        // 凭证每次续期都会变，落盘按最新这一份；列表里存副本，别让后续刷新改到它
        record.Auth = auth.Clone();
        if (!string.IsNullOrWhiteSpace(AccountNickName) && record.NickName != AccountNickName)
        {
            record.NickName = AccountNickName;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(_accountAvatarUrl) && record.AvatarUrl != _accountAvatarUrl)
        {
            record.AvatarUrl = _accountAvatarUrl;
            changed = true;
        }
        record.SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        AccountStore.Save(records);

        // 只在账号清单或名片真的变了才重建，避免每次续期都重读一遍头像文件。
        // 名片是网络回来后在线程池上补的，集合增删必须切回 UI 线程
        if (!changed) return;
        if (Dispatcher.UIThread.CheckAccess()) ReloadAccounts();
        else Dispatcher.UIThread.Post(ReloadAccounts);
    }

    /// <summary>按账号列表重建浮层里的「账号」区，并把当前账号标上描边与绿点。</summary>
    private void ReloadAccounts()
    {
        var records = AccountStore.Load();
        var currentUid = IsLoggedIn ? _auth.Auth.UserId : "";
        records.Sort((a, b) => b.SavedAt.CompareTo(a.SavedAt));

        Accounts.Clear();
        foreach (var r in records)
        {
            var uid = string.IsNullOrWhiteSpace(r.Uid) ? r.Auth.UserId : r.Uid;
            Accounts.Add(new AccountOption
            {
                Uid = uid,
                NickName = r.NickName,
                AvatarUrl = r.AvatarUrl,
                IsCurrent = !string.IsNullOrEmpty(currentUid)
                            && string.Equals(uid, currentUid, StringComparison.Ordinal),
            });
        }
        // 末尾固定一枚「＋ 登录」：换号 / 首次登录都从这里进，不用在别处再放一个按钮
        Accounts.Add(new AccountOption { Uid = "", IsAdd = true });

        HasSavedAccounts = records.Count > 0;
        _ = LoadSavedAccountAvatarsAsync();
    }

    private async Task LoadSavedAccountAvatarsAsync()
    {
        foreach (var account in Accounts.ToList())
        {
            if (string.IsNullOrWhiteSpace(account.AvatarUrl)) continue;
            var bitmap = await AvatarCache.LoadAsync(account.Uid, account.AvatarUrl);
            if (bitmap is null) continue;
            await Dispatcher.UIThread.InvokeAsync(() => account.Avatar = bitmap);
        }
    }

    /// <summary>断开客户端并清空页面上的设备/房间/场景/家庭，回到未登录空态。</summary>
    private void ResetSessionUi(bool clearAvatarCaches = true)
    {
        _client?.Dispose();
        _client = null;
        // 退出登录时硬停轮询（不要走桌面容错的降频路径），避免 _client=null 后 timer 仍空转唤醒
        StopPolling();
        StopCameraEventWatch();
        _mediaTrackTimer?.Stop();
        _mediaProgressTimer?.Stop();
        _mediaTrackPolling = false;
        _mediaTrackBackoffUntil = 0;
        _mediaTrackLastOkAt = 0;
        _mina?.Dispose();
        _mina = null;
        MinaClient.DeleteCache();
        _mediaSpeakerDid = "";
        MediaTrack.ClearFor(null);
        // 退出登录时释放跨会话常驻缓存：Skia 原生像素不计入托管堆，不 Dispose 会一直占内存
        MijiaIconService.Reset();
        SceneIconService.Reset();
        // 账号头像是账号级数据，跟凭证一起清：磁盘原图和内存里那张都不留；
        // 切换账号时保留（clearAvatarCaches=false），各账号头像按 uid 分文件，切回来不用重下
        AccountAvatar = null;
        AccountNickName = "";
        if (clearAvatarCaches)
        {
            _accountAvatarUrl = "";
            AvatarCache.Clear();
        }
        DeviceSpecService.Clear();
        // 桌面组件窗口持有 MijiaDevice 实例（进而持有 Icon Bitmap），不清空它们设备就回收不掉
        DesktopHost.HideAll();
        // 断开每台设备对产品图 Bitmap 的引用，避免 Skia 原生像素残留
        foreach (var d in _allDevices)
            d.Icon = null;
        _allDevices.Clear();
        // 派生列表跟着清：否则退出后切一下房间 / 搜一下关键词就会从旧 _cardDevices 把设备重新铺回来
        foreach (var card in _channelCards.Values) card.DetachChannelCard();
        _channelCards.Clear();
        _visibleDevices = new List<MijiaDevice>();
        _cardDevices = new List<MijiaDevice>();
        _homeGroupQueue.Clear();
        StopHomeGroupPump();
        // 其他家庭的数据源设备跟着会话一起清掉，重新登录后再按开关补拉
        _extraSourceDevices.Clear();
        _extraSourcesHomeId = "";
        RaiseAllHomesSourcesChanged();
        _selectedRoom = "全部";
        _detailDevice = null;
        _lightCommitTimer?.Dispose();
        _lightCommitTimer = null;
        _speakerVolumeTimer?.Dispose();
        _speakerVolumeTimer = null;
        _speakerVolumeMinaOnly.Clear();
        _loadGeneration++;
        _sharedDevices = null;
        _pollTick = 0;
        ClearSpecPanel();

        Devices.Clear();
        OfflineDevices.Clear();
        HiddenDevices.Clear();
        HasHiddenDevices = false;
        HiddenSectionText = "";
        HiddenSectionExpanded = false;
        DeletedDevices.Clear();
        HasDeletedDevices = false;
        DeletedDevicesHint = "暂无已移除设备";
        HasOfflineDevices = false;
        OfflineSectionText = "";
        OfflineSectionExpanded = true;
        StatOnDevices.Clear();
        StatOffDevices.Clear();
        StatRoomTabs.Clear();
        HasStatOnDevices = false;
        HasStatOffDevices = false;
        HasStatRoomTabs = false;
        HomeGroups.Clear();
        Rooms.Clear();
        SceneItems.Clear();
        AutomationItems.Clear();
        SceneViewItems.Clear();
        AutomationViewItems.Clear();
        AutomationGroups.Clear();
        _automationMeta.Clear();
        HomeOptions.Clear();
        HasHomeList = false;
        EnvReadings.Clear();
        ConsumableItems.Clear();
        StatDevices.Clear();
        SpeakerOptions.Clear();
        HasEnvironment = false;
        // 趋势卡的数据来源也跟着清空，否则退出登录后首页还会留着上一账户的「数据看板」
        HasTempReading = false;
        HasHumReading = false;
        HasMetering = false;
        HasScale = false;
        IsTempPreview = false;
        IsHumPreview = false;
        IsPowerPreview = false;
        IsWaterPreview = false;
        IsGasPreview = false;
        IsQualityPreview = false;
        IsScalePreview = false;
        IsTrendPreviewNoticeOpen = false;
        ResetScaleHistory();
        ShowEnvTrend = false;
        HasConsumables = false;
        HasConsumableWarning = false;
        ConsumableLowCount = 0;
        IsEnvDetailOpen = false;
        IsTrendCardEditOpen = false;
        IsStatListOpen = false;
        HasStatDevices = false;
        ShowStatBatchActions = false;
        CanTurnOnAllStatDevices = false;
        CanTurnOffAllStatDevices = false;
        CanTurnOnStatRoom = false;
        CanTurnOffStatRoom = false;
        ShowStatBatchOnHeader = false;
        ShowStatBatchOffHeader = false;
        _statAllDevices = new List<MijiaDevice>();
        _statScopeDevices = new List<MijiaDevice>();
        StatListSubtitle = null;
        StatListEmptyText = "";
        EnvTemperatureText = "—";
        EnvHumidityText = "—";
        EnvTemperatureValue = "—";
        EnvTemperatureUnit = "";
        EnvHumidityValue = "—";
        EnvHumidityUnit = "";
        EnvReadingsCountText = "";
        EnvSourceText = "";
        HasSpeaker = false;
        _suppressSpeakerSelect = true;
        SelectedSpeakerValue = null;
        _suppressSpeakerSelect = false;
        DefaultSpeakerName = "";
        VoiceText = "";
        IsVoiceOpen = false;
        IsMusicOpen = false;
        IsHomeOpen = false;
        IsVoiceSending = false;
        VoiceHint = "";
        VoiceHintIsError = false;
        SelectedHome = null;
        CanSwitchHome = false;
        HomeName = "我的家";
        HasDevices = false;
        HasScenes = false;
        TotalCount = 0;
        OnlineCount = 0;
        LightOnCount = 0;
        LightTotalText = "";
        CurtainOnCount = 0;
        CurtainTotalText = "";
        AcOnCount = 0;
        AcTotalText = "";
        CameraOnlineCount = 0;
        CameraTotalText = "";
        HasCameras = false;
        HasOffline = false;
        OfflineCount = 0;
        RoomCount = 0;
        TotalText = "";
        OfflineText = "";
        BannerTitle = "全屋设备";
        BannerDesc = "统一管理家中所有智能设备";
        BannerTotal = 0;
        BannerOn = 0;
        BannerOffline = 0;
        BannerLightOn = 0;
        BannerLightTotal = 0;

        // 快捷键、本地定时 / 联动、桌面组件、3D Home 都是账号级数据：切号换成新账号的，退出回到空态
        ReloadAccountScopedFeatures();

        // 退出登录后立即强制回收：压缩 LOH、执行完整 GC，并请示 Windows 收缩工作集，
        // 让内存立即回落，不再等待 30 秒空闲自动回收或下一次 GC。
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        try
        {
            // 收缩工作集是 Windows 专属；macOS 用 malloc_zone_pressure_relief（见 MemoryTrimmer）
            if (PlatformInfo.IsWindows)
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
