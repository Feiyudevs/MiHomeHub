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

    private CancellationToken BeginAuth()
    {
        _authCts?.Cancel();
        _authCts?.Dispose();
        _authCts = new CancellationTokenSource();
        _authBusy = true;
        return _authCts.Token;
    }

    private void CancelAuth()
    {
        try { _authCts?.Cancel(); }
        catch { /* 取消失败不影响关抽屉 */ }
        try { _authCts?.Dispose(); }
        catch { }
        _authCts = null;
        _authBusy = false;
    }

    /// <summary>清空并释放二维码位图；Skia 像素在原生堆，光置 null 不 Dispose 会一直占内存。</summary>
    private void ClearQrImage()
    {
        var old = QrImage;
        QrImage = null;
        old?.Dispose();
    }

    /// <summary>
    /// 登录入口：只打开登录面板并露出可点的按钮，不自动发网络请求。
    /// 此前一进来就生成二维码、长轮询又占住命令，关掉后再点会点不动。
    /// </summary>
    [RelayCommand]
    private void Login()
    {
        IsSettingsOpen = false;
        IsLoginOpen = true;
        ClearQrImage();
        QrHint = TempLogin
            ? "勾了仅本次生效：扫码后不保存，关闭应用需重新登录"
            : _auth.HasValidAuth()
                ? "已登录，无需重复扫码"
                : "点击获取二维码，用米家 App 扫码登录";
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
            if (_authCts is null || _authCts.Token == ct) _authBusy = false;
        }

        if (_auth.HasValidAuth()) return;
        IsLoginOpen = true;
        QrHint = "登录已失效，请重新扫码登录";
    }

    /// <summary>开始扫码（登录抽屉里唯一入口）。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task QrLoginAsync()
    {
        IsSettingsOpen = false;
        IsLoginOpen = true;
        if (_authBusy)
        {
            QrHint = "正在登录，请稍候…";
            return;
        }

        var ct = BeginAuth();
        QrHint = "正在获取二维码…";
        try
        {
            var data = await _auth.GetQrLoginDataAsync(ct);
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
            if (ct.IsCancellationRequested)
            {
                QrHint = "已取消";
                ClearQrImage();
                return;
            }
            if (ok)
            {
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
            QrHint = "已取消";
            ClearQrImage();
        }
        catch (Exception ex)
        {
            QrHint = $"登录出错：{ex.Message}";
            Log($"错误：{ex.Message}");
        }
        finally
        {
            if (_authCts is null || _authCts.Token == ct) _authBusy = false;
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
        // 只记登录方式与结果，不记账号/昵称/家庭
        TelemetryService.Track("mijia_login", "米家登录", new Dictionary<string, object?>
        {
            ["mode"] = mode,
            ["ok"] = true,
        });
    }

    /// <summary>
    /// 退出登录：会话与本机登录数据一起清掉——凭证文件删除（连 passToken）、
    /// 设备缓存与摄像头串流配置一并清空，下次必须重新扫码。
    /// </summary>
    [RelayCommand]
    private void Logout()
    {
        if (_authBusy) return;
        _auth.Logout();
        // 临时登录开关跟着复位：退出后回到「默认保存」的常态
        TempLogin = false;
        CameraGo2Rtc.ClearAccountConfig();
        DeviceCacheStore.Clear();
        _desktopRestorePending = true;
        ResetSessionUi();
        IsLoggedIn = false;
        StatusText = "未登录";
        IsDrawerOpen = false;
        IsSettingsOpen = false;
        IsLoginOpen = true;
        ClearQrImage();
        QrHint = "已退出登录，本机登录数据已清除，需重新扫码";
        OnPropertyChanged(nameof(CredentialHint));
        Log("已退出登录，本机登录数据已清除");
    }

    /// <summary>断开客户端并清空页面上的设备/房间/场景/家庭，回到未登录空态。</summary>
    private void ResetSessionUi()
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
        // 账号头像是账号级数据，跟凭证一起清：磁盘原图和内存里那张都不留
        AccountAvatar = null;
        AccountNickName = "";
        AvatarCache.Clear();
        DeviceSpecService.Clear();
        // 桌面组件窗口持有 MijiaDevice 实例（进而持有 Icon Bitmap），不清空它们设备就回收不掉
        DesktopHost.HideAll();
        // 断开每台设备对产品图 Bitmap 的引用，避免 Skia 原生像素残留
        foreach (var d in _allDevices)
            d.Icon = null;
        _allDevices.Clear();
        // 其他家庭的数据源设备跟着会话一起清掉，重新登录后再按开关补拉
        _extraSourceDevices.Clear();
        _extraSourcesHomeId = "";
        _selectedRoom = "全部";
        _detailDevice = null;
        _lightCommitTimer?.Dispose();
        _lightCommitTimer = null;
        _speakerVolumeTimer?.Dispose();
        _speakerVolumeTimer = null;
        _loadGeneration++;
        _sharedDevices = null;
        _pollTick = 0;
        ClearSpecPanel();

        Devices.Clear();
        OfflineDevices.Clear();
        HasOfflineDevices = false;
        OfflineSectionText = "";
        OfflineSectionExpanded = true;
        HomeGroups.Clear();
        Rooms.Clear();
        SceneItems.Clear();
        AutomationItems.Clear();
        SceneViewItems.Clear();
        AutomationViewItems.Clear();
        AutomationGroups.Clear();
        _automationMeta.Clear();
        HomeOptions.Clear();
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
