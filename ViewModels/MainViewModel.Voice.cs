// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text.Json.Serialization;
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
using MiHomeHub.Services.Speech;
using QRCoder;

namespace MiHomeHub.ViewModels;

public partial class MainViewModel : ObservableObject
{
    /// <summary>设置里的默认音箱候选（did 作为 Value）。</summary>
    public ObservableCollection<OptionItem> SpeakerOptions { get; } = new();
    [ObservableProperty] private object? _selectedSpeakerValue;
    [ObservableProperty] private bool _hasSpeaker;

    /// <summary>回话方式的三档（Value 是落盘的 key，与 <see cref="AppSettingsStore.VoiceReplyModeKey"/> 同值）。</summary>
    public ObservableCollection<OptionItem> VoiceReplyOptions { get; } = new()
    {
        new OptionItem { Label = "自动", Value = "auto" },
        new OptionItem { Label = "只静默", Value = "silent" },
        new OptionItem { Label = "只出声", Value = "speak" }
    };

    [ObservableProperty] private string _voiceReplyModeKey = AppSettingsStore.VoiceReplyModeKey;

    partial void OnVoiceReplyModeKeyChanged(string value)
    {
        AppSettingsStore.SetVoiceReplyMode(value);
        OnPropertyChanged(nameof(VoiceReplyModeHint));
        Log($"小爱回话方式：{VoiceReplyModeHint}");
    }

    /// <summary>当前档位；空 / 认不出的 key 一律按自动。</summary>
    public VoiceReplyMode CurrentVoiceReplyMode => VoiceReplyPolicy.Parse(VoiceReplyModeKey);

    /// <summary>
    /// 试过、确认不收「出声下发」的音箱（TargetDid）：几种静默标志的写法都被云端判值错误，
    /// 说明这台固件只肯静默执行。记下来这一轮就别再白试一次。
    /// 只记内存：固件升级后重启应用会重新试。
    /// </summary>
    private readonly HashSet<string> _noSpeakDids = new(StringComparer.Ordinal);

    /// <summary>浮层底部那行说明：跟着档位变，不用去设置里猜现在用的是哪一档。</summary>
    public string VoiceReplyModeHint => CurrentVoiceReplyMode switch
    {
        VoiceReplyMode.Silent => "一律静默执行，不出声回答",
        VoiceReplyMode.Speak => "一律出声回答，控制类也会应一句",
        _ => "控制类静默执行，问时间、天气会出声回答"
    };

    /// <summary>桌面空调组件的候选（did 作为 Value），与音箱下拉同构。</summary>
    public ObservableCollection<OptionItem> DesktopAcOptions { get; } = new();
    [ObservableProperty] private object? _selectedDesktopAcValue;
    [ObservableProperty] private bool _hasDesktopAc;

    /// <summary>桌面监控分区看的摄像头候选（did 作为 Value），与空调下拉同构。</summary>
    public ObservableCollection<OptionItem> CameraOptions { get; } = new();
    [ObservableProperty] private object? _selectedCameraValue;
    [ObservableProperty] private bool _hasDesktopCamera;

    /// <summary>
    /// 托盘菜单是否需要媒体区（含加载占位）：设备表还没到、音箱未知时也要留出高度，
    /// 否则首次打开先按窄版定位，数据到达后媒体块被挤在窗口外。
    /// </summary>
    public bool TrayMediaSlot => HasSpeaker || SyncPending;

    /// <summary>音箱信息尚未就绪：托盘里先画骨架，等设备表和音箱候选到达再换成真控件。</summary>
    public bool TraySpeakerPending => SyncPending && !HasSpeaker;

    /// <summary>桌面空调绑定的那台设备；did 失效或家里没空调时为 null。</summary>
    public MijiaDevice? DesktopAc =>
        SelectedDesktopAcValue is string did
            ? _allDevices.FirstOrDefault(d => d.IsAc && d.Did == did)
            : null;

    /// <summary>桌面空调组件是否有可控制的设备（加载期由 SyncPending 兜底显示骨架）。</summary>
    public bool DesktopAcReady => DesktopAc != null;

    /// <summary>桌面监控分区绑定的那台摄像头；开着「监控显示所有家庭」时也可以指向其他家庭的摄像头，did 失效或没有摄像头时为 null。</summary>
    public MijiaDevice? DesktopCamera =>
        SelectedCameraValue is string did ? CameraByDid(did) : null;

    /// <summary>桌面监控分区是否有可看的摄像头（加载期由 SyncPending 兜底显示骨架）。</summary>
    public bool DesktopCameraReady => DesktopCamera != null;

    /// <summary>按 did 取一台摄像头（多块监控卡各自钉一台时用）：开着「监控显示所有家庭」时其他家庭的摄像头也能查到；did 失效返回 null。</summary>
    public MijiaDevice? CameraByDid(string did)
        => string.IsNullOrEmpty(did)
            ? null
            : CameraSwitchPool.FirstOrDefault(d => d.IsCamera && d.Did == did);

    /// <summary>全部监控可切换的摄像头的 did（新加一块监控卡时挑一台还没被占用的）。</summary>
    public IReadOnlyList<string> CameraDids
        => CameraOptions.Select(o => o.Value as string ?? "").Where(d => d.Length > 0).ToList();

    /// <summary>
    /// 首页「监控」卡与监控大屏的同一份清单：上屏的摄像头，在线的排前面，再按名称。
    /// 与统计卡数字（<see cref="CameraOnlineCount"/> / <see cref="CameraTotalText"/>）同口径。
    /// </summary>
    public IReadOnlyList<MijiaDevice> CamerasForWall
    {
        get
        {
            var cameras = _visibleDevices.Where(d => d.IsCamera);
            // 大屏开了「所有家庭」：把其他家庭拉进来的摄像头接在这一份后面。
            // 池子按 did 和本家庭去重过，这里只再挡一次已隐藏的本家庭设备。
            if (CameraWallAllHomes && _extraSourceDevices.Count > 0)
                cameras = cameras.Concat(_extraSourceDevices.Where(d => d.IsCamera));
            return OrderDevices(cameras)
                .OrderBy(d => d.IsOnline ? 0 : 1)
                .ToList();
        }
    }

    /// <summary>
    /// 监控大屏上每一路摄像头的实际先后：默认在线优先、按名称，用户在大屏「布局」里拖过就按拖出来的次序，
    /// 没排到的接在后面。双镜头的两颗镜头各占一格，这里每台只算一次，按它最靠前那一格排。
    /// 桌面监控卡的换摄像头浮层照这一份排，两处看到的先后永远对得上。
    /// </summary>
    public IReadOnlyList<MijiaDevice> CamerasInWallOrder
    {
        get
        {
            var cameras = CamerasForWall;
            var order = AppSettingsStore.GetCameraWallOrder();
            if (order.Count == 0) return cameras;

            var rank = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

            int RankOf(MijiaDevice camera)
            {
                // 双摄：一号镜头那一格为主，整台被拖到第二颗镜头后面时也认那格的位置
                if (rank.TryGetValue(CameraGo2Rtc.StreamName(camera.Did, false), out var first)) return first;
                return rank.TryGetValue(CameraGo2Rtc.StreamName(camera.Did, true), out var second)
                    ? second
                    : int.MaxValue;
            }

            // OrderBy 是稳定排序：没排过的（MaxValue）仍按上面的在线优先、名称走
            return cameras.OrderBy(RankOf).ToList();
        }
    }

    partial void OnHasSpeakerChanged(bool value)
    {
        OnPropertyChanged(nameof(TrayMediaSlot));
        OnPropertyChanged(nameof(TraySpeakerPending));
    }

    [ObservableProperty] private string _defaultSpeakerName = "";
    [ObservableProperty] private string _voiceText = "";
    [ObservableProperty] private bool _isVoiceOpen;

    /// <summary>独立的小爱语音弹窗（快捷键唤出）是否开着；与标题栏浮层共用一套指令状态。</summary>
    [ObservableProperty] private bool _isVoicePopupOpen;

    /// <summary>由独立弹窗挂上：标题栏浮层打开时把弹窗收起，两种形态不叠在一起。</summary>
    public Action? CloseVoicePopupRequested { get; set; }

    [ObservableProperty] private bool _isMusicOpen;
    [ObservableProperty] private bool _isHomeOpen;
    [ObservableProperty] private bool _isVoiceSending;
    /// <summary>浮层内的执行结果提示：成功/失败原因，不再只写隐藏日志。</summary>
    [ObservableProperty] private string _voiceHint = "";
    [ObservableProperty] private bool _voiceHintIsError;

    public bool HasVoiceHint => VoiceHint.Length > 0;
    partial void OnVoiceHintChanged(string value)
    {
        OnPropertyChanged(nameof(HasVoiceHint));
        OnPropertyChanged(nameof(ShowVoiceIdleHint));
    }

    /// <summary>重建音箱下拉时置位，避免程序性改动触发偏好落盘。</summary>
    private bool _suppressSpeakerSelect;

    partial void OnIsDrawerOpenChanged(bool value)
    {
        if (value)
        {
            IsVoiceOpen = false;
            IsMusicOpen = false;
            IsHomeOpen = false;
        }
    }

    // 标题栏三个胶囊浮层同宽同位，互斥展开，避免叠在一起
    partial void OnIsVoiceOpenChanged(bool value)
    {
        if (value)
        {
            IsMusicOpen = false;
            IsHomeOpen = false;
            // 标题栏浮层和独立弹窗是同一套指令界面的两种形态：浮层打开就把弹窗收掉
            CloseVoicePopupRequested?.Invoke();
        }
        else
        {
            AbortVoiceDictation();
        }
    }

    partial void OnIsVoicePopupOpenChanged(bool value)
    {
        if (value) IsVoiceOpen = false;
        else AbortVoiceDictation();
    }

    partial void OnIsMusicOpenChanged(bool value)
    {
        if (value)
        {
            IsVoiceOpen = false;
            IsHomeOpen = false;
        }
        RestartMediaTrackPolling();
    }

    partial void OnIsHomeOpenChanged(bool value)
    {
        if (value)
        {
            IsVoiceOpen = false;
            IsMusicOpen = false;
        }
    }

    partial void OnSelectedSpeakerValueChanged(object? value)
    {
        if (_suppressSpeakerSelect) return;
        AppSettingsStore.SetDefaultSpeakerDid(value as string ?? "");
        UpdateDefaultSpeakerName();
    }

    partial void OnSelectedDesktopAcValueChanged(object? value)
    {
        if (_suppressAcSelect) return;
        AppSettingsStore.SetDesktopAcDid(value as string ?? "");
        UpdateDesktopAcBinding();
    }

    partial void OnSelectedCameraValueChanged(object? value)
    {
        if (_suppressCamSelect) return;
        AppSettingsStore.SetCameraDid(value as string ?? "");
        UpdateDesktopCameraBinding();
    }

    private bool _suppressAcSelect;
    private bool _suppressCamSelect;

    private MijiaDevice? DefaultSpeaker =>
        SelectedSpeakerValue is string did
            ? _allDevices.FirstOrDefault(d => d.IsSpeaker && d.Did == did)
            : null;

    /// <summary>重建默认音箱候选：优先保留上次的 did，没有则取第一台并落盘。隐藏的设备不进候选。</summary>
    private void RefreshSpeakers()
    {
        var speakers = OrderDevices(_allDevices.Where(d => d.IsSpeaker && !d.IsHidden && !IsDeletedDevice(d))).ToList();
        HasSpeaker = speakers.Count > 0;
        var wanted = AppSettingsStore.DefaultSpeakerDid;

        _suppressSpeakerSelect = true;
        try
        {
            SpeakerOptions.Clear();
            foreach (var s in speakers)
                SpeakerOptions.Add(new OptionItem { Label = s.Name, Value = s.Did, Meta = SpeakerRoom(s), Device = s });

            var pick = SpeakerOptions.FirstOrDefault(o => Equals(o.Value, wanted))
                       ?? SpeakerOptions.FirstOrDefault();
            SelectedSpeakerValue = pick?.Value;
            foreach (var o in SpeakerOptions) o.IsSelected = o == pick;
            if (pick != null && !Equals(pick.Value, wanted))
                AppSettingsStore.SetDefaultSpeakerDid(pick.Value as string ?? "");
        }
        finally
        {
            _suppressSpeakerSelect = false;
        }

        UpdateDefaultSpeakerName();
        RefreshDesktopAcs();
        RefreshDesktopCameras();
        if (!HasSpeaker)
        {
            IsVoiceOpen = false;
            IsMusicOpen = false;
        }
    }

    /// <summary>重建桌面空调候选：优先保留上次绑定的 did，没有则取第一台空调并落盘。</summary>
    private void RefreshDesktopAcs()
    {
        var acs = OrderDevices(_allDevices.Where(d => d.IsAc && !IsDeletedDevice(d))).ToList();
        HasDesktopAc = acs.Count > 0;
        var wanted = AppSettingsStore.DesktopAcDid;

        _suppressAcSelect = true;
        try
        {
            DesktopAcOptions.Clear();
            foreach (var a in acs)
                DesktopAcOptions.Add(new OptionItem { Label = a.Name, Value = a.Did, Meta = SpeakerRoom(a), Device = a });

            var pick = DesktopAcOptions.FirstOrDefault(o => Equals(o.Value, wanted))
                       ?? DesktopAcOptions.FirstOrDefault();
            SelectedDesktopAcValue = pick?.Value;
            foreach (var o in DesktopAcOptions) o.IsSelected = o == pick;
            if (pick != null && !Equals(pick.Value, wanted))
                AppSettingsStore.SetDesktopAcDid(pick.Value as string ?? "");
        }
        finally
        {
            _suppressAcSelect = false;
        }

        // 换代 / 刷新后重开一次自动跟随：第一拍状态回读时按「有没有正在运行的空调」对齐卡片
        _desktopAcFollowSettled = false;
        UpdateDesktopAcBinding();
    }

    /// <summary>候选/选中项变化后重推桌面空调绑定面，让桌面分区重绑设备实例。</summary>
    private void UpdateDesktopAcBinding()
    {
        OnPropertyChanged(nameof(DesktopAc));
        OnPropertyChanged(nameof(DesktopAcReady));
    }

    /// <summary>
    /// 重建监控候选（桌面监控卡与设置共用）：优先保留上次选中的 did，没有则取第一台并落盘。
    /// 开着「监控显示所有家庭」时把其他家庭的摄像头也接在后面，每项带家庭名或房间标注。
    /// 顺手把这批摄像头先登记进内置画面源：一次就把所有流写进配置，
    /// 之后无论桌面卡先播还是详情页先播，都不用为了补一条流重启画面源。
    /// </summary>
    private void RefreshDesktopCameras()
    {
        var own = OrderDevices(_allDevices.Where(d => d.IsCamera && !IsDeletedDevice(d))).ToList();
        var cameras = own;
        if (CameraWallAllHomes && _extraSourceDevices.Count > 0)
        {
            var seen = own.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);
            var extras = OrderDevices(_extraSourceDevices.Where(d => d.IsCamera && !IsDeletedDevice(d) && seen.Add(d.Did)));
            cameras = own.Concat(extras).ToList();
        }
        HasDesktopCamera = cameras.Count > 0;
        var wanted = AppSettingsStore.CameraDid;

        _suppressCamSelect = true;
        try
        {
            CameraOptions.Clear();
            foreach (var c in cameras)
                CameraOptions.Add(new OptionItem { Label = c.Name, Value = c.Did, Meta = CameraPickMeta(c), Device = c });

            var pick = CameraOptions.FirstOrDefault(o => Equals(o.Value, wanted))
                       ?? CameraOptions.FirstOrDefault();
            SelectedCameraValue = pick?.Value;
            foreach (var o in CameraOptions) o.IsSelected = o == pick;
            if (pick != null && !Equals(pick.Value, wanted))
                AppSettingsStore.SetCameraDid(pick.Value as string ?? "");
        }
        finally
        {
            _suppressCamSelect = false;
        }

        CameraGo2Rtc.Prime(cameras);
        UpdateDesktopCameraBinding();
        // 设置里「哪些摄像头弹告警提示」的候选跟同一份设备表走：增删设备后下拉立刻对得上
        ReloadCameraAlertPick();
    }

    /// <summary>候选/选中项变化后重推监控分区绑定面，让桌面卡换到新的那台摄像头。</summary>
    private void UpdateDesktopCameraBinding()
    {
        OnPropertyChanged(nameof(DesktopCamera));
        OnPropertyChanged(nameof(DesktopCameraReady));
    }

    /// <summary>音箱下拉里的房间标注：没归到房间就不显示，别占一列写「未分配房间」。</summary>
    private static string? SpeakerRoom(MijiaDevice speaker)
        => string.IsNullOrWhiteSpace(speaker.RoomName) || speaker.RoomName == "未分配房间"
            ? null
            : speaker.RoomName;

    private void UpdateDefaultSpeakerName()
    {
        var d = DefaultSpeaker;
        var did = d?.Did ?? "";
        if (!string.Equals(did, _mediaSpeakerDid, StringComparison.Ordinal))
        {
            _mediaSpeakerDid = did;
            _mediaTrackLastOkAt = 0;
            _mediaTrackBackoffUntil = 0;
            _mediaQueueKey = "";
            _mediaQueueToken++;
            MediaTrack.ClearFor(d);
        }
        DefaultSpeakerName = d?.Name ?? (HasSpeaker ? "未选择音箱" : "");
        OnPropertyChanged(nameof(MediaSpeaker));
        OnPropertyChanged(nameof(MediaHasVolume));
        OnPropertyChanged(nameof(MediaIsPlaying));
        RestartMediaTrackPolling();
    }

    [RelayCommand]
    private void ToggleVoice() => IsVoiceOpen = !IsVoiceOpen;

    [RelayCommand]
    private void ToggleMusic() => IsMusicOpen = !IsMusicOpen;

    [RelayCommand]
    private void ToggleHome() => IsHomeOpen = !IsHomeOpen;

    /// <summary>把输入框里的话交给默认音箱的 execute-text-directive 动作。</summary>
    [RelayCommand]
    private async Task SendVoiceAsync()
    {
        if (_client is not { } client)
        {
            SetVoiceHint("正在连接米家，稍后再试", true);
            return;
        }
        if (IsVoiceSending) return;

        var text = VoiceText.Trim();
        if (text.Length == 0)
        {
            SetVoiceHint("先输入要执行的指令", true);
            return;
        }

        var d = DefaultSpeaker;
        if (d == null)
        {
            SetVoiceHint("还没有默认音箱，先到设置里选一台小爱音箱", true);
            Log("还没有默认音箱，先到设置里选一台小爱音箱");
            return;
        }
        if (!d.IsOnline)
        {
            SetVoiceHint($"{d.Name} 离线，指令未下发", true);
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (!d.HasTextDirective)
        {
            SetVoiceHint($"{d.Name} 不支持文本指令", true);
            Log($"{d.Name} 不支持文本指令");
            return;
        }

        IsVoiceSending = true;
        SetVoiceHint("发送中…", false);
        // 控制类照做不出声，问答类（几点、天气）要她真的开口回答；
        // 界限由 VoiceReplyPolicy 按文本判断，设置里也能整档写死。
        var silent = VoiceReplyPolicy.ShouldSilence(text, CurrentVoiceReplyMode);
        // 已经确认这台怎么都出不声的，直接静默，不再白试一圈
        var muted = silent || _noSpeakDids.Contains(d.TargetDid);
        try
        {
            if (!muted)
            {
                if (await TrySendSpeakingAsync(client, d, text))
                {
                    SetVoiceHint(text, false);
                    Log($"已让小爱回答：{text}");
                    VoiceText = "";
                    return;
                }

                // 几种写法都被云端判非法：记下这一台，退回静默，至少指令能执行
                _noSpeakDids.Add(d.TargetDid);
                Log($"{d.Name} 不收出声下发，已退回静默");
            }

            await client.SendTextDirectiveAsync(d, text, silent: true);
            // 浮层只回显发下去的内容本身，静默还是出声是内部行为，不写在提示里
            SetVoiceHint(muted ? text : $"{text}（这台音箱只能静默）", false);
            if (muted) Log($"已让小爱静默执行：{text}");
            VoiceText = "";
        }
        catch (Exception ex)
        {
            SetVoiceHint($"发送失败：{ex.Message}", true);
            Log($"语音指令失败：{ex.Message}");
        }
        finally
        {
            IsVoiceSending = false;
        }
    }

    // ===== 语音输入：豆包流式识别，识别完只把文字填进输入框，发不发由用户决定 =====

    /// <summary>小爱同学浮层的语音输入按钮：语音识别在 AI 分栏里配置，开发入口不展示时一并隐藏。</summary>
    [JsonIgnore]
    public bool VoiceMicVisible => DeveloperEntriesVisible;

    /// <summary>语音输入快捷键（如 Ctrl + Alt + Shift + Q / Fn），快捷键变动时同步过来；空串表示没绑 / 已停用。</summary>
    private string _voiceDictationHotkeyHint = "";

    private void SetVoiceDictationHotkeyHint(string hint)
    {
        hint ??= "";
        if (_voiceDictationHotkeyHint == hint) return;
        _voiceDictationHotkeyHint = hint;
        OnPropertyChanged(nameof(VoiceMicTip));
        OnPropertyChanged(nameof(VoiceInputWatermark));
    }

    /// <summary>小爱同学面板麦克风的悬停气泡：当前语音输入法有快捷键时把用法一起说清。</summary>
    public string VoiceMicTip => string.IsNullOrEmpty(_voiceDictationHotkeyHint)
        ? "语音输入：点一下开始，再点一下停止；按住说话，松开结束"
        : $"语音输入：点一下开始，再点一下停止；按住说话，松开结束\n长按 {_voiceDictationHotkeyHint} 说话，短按 {_voiceDictationHotkeyHint} 开关";

    /// <summary>小爱同学面板输入框的占位文案：绑了快捷键就在气泡里顺手提示。</summary>
    public string VoiceInputWatermark => string.IsNullOrEmpty(_voiceDictationHotkeyHint)
        ? "说点什么，例如「打开客厅灯」"
        : $"说点什么，例如「打开客厅灯」 · 长按 {_voiceDictationHotkeyHint} 说话";

    [ObservableProperty] private bool _isVoiceListening;

    /// <summary>实时麦克风音量 0–1，驱动麦克风按钮里的流式声波动画。</summary>
    [ObservableProperty] private double _voiceLevel;

    /// <summary>底部常驻说明只在既没在听、也没反馈时显示。点听期间让位给流式声波。</summary>
    public bool ShowVoiceIdleHint => !HasVoiceHint && !IsVoiceListening;

    partial void OnIsVoiceListeningChanged(bool value) => OnPropertyChanged(nameof(ShowVoiceIdleHint));

    private VolcAsrSession? _voiceDictation;
    private bool _voiceConnecting;
    private bool _voiceStopPending;

    /// <summary>点麦克风：没在听就开始，在听就收尾。</summary>
    [RelayCommand]
    private async Task ToggleVoiceDictationAsync()
    {
        if (_voiceDictation is not null)
        {
            await StopVoiceDictationAsync();
            return;
        }

        await StartVoiceDictationAsync();
    }

    /// <summary>开始语音输入（轻点与按住共用）。连接期间就进入听的状态，界面立刻给反馈。</summary>
    [RelayCommand]
    private async Task StartVoiceDictationAsync()
    {
        // 语音识别配置在 AI 分栏里，开发模式关闭时不响应任何麦克风入口
        if (!DeveloperEntriesVisible || _voiceDictation is not null) return;

        var session = new VolcAsrSession(SpeechConfigStore.Current);
        session.PartialText += text => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_voiceDictation, session)) VoiceText = text;
        });
        session.Level += level => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_voiceDictation, session) && IsVoiceListening) VoiceLevel = level;
        });
        session.Completed += text => Dispatcher.UIThread.Post(() => FinishVoiceDictation(session, text));
        session.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_voiceDictation, session)) return;
            FinishVoiceDictation(session, null);
            SetVoiceHint(message, true);
            Log($"语音输入失败：{message}");
        });

        _voiceDictation = session;
        _voiceConnecting = true;
        _voiceStopPending = false;
        IsVoiceListening = true;
        VoiceLevel = 0;
        SetVoiceHint("", false);

        try
        {
            await session.StartAsync();
        }
        catch (Exception ex)
        {
            _voiceConnecting = false;
            if (!ReferenceEquals(_voiceDictation, session)) return;   // 连接期间已被取消/关闭
            _voiceDictation = null;
            ClearListeningState();
            session.Dispose();
            SetVoiceHint(ex is SpeechException ? ex.Message : $"语音输入起不来：{ex.Message}", true);
            return;
        }

        _voiceConnecting = false;
        if (!ReferenceEquals(_voiceDictation, session)) return;

        // 连接期间用户已经松手/点了停止：连上后立刻收尾
        if (_voiceStopPending)
        {
            _voiceStopPending = false;
            ClearListeningState();
            SetVoiceHint("正在收尾…", false);
            VoiceBeep.PlayStop();
            await session.StopAsync();
            return;
        }

        VoiceBeep.PlayStart();
    }

    [RelayCommand]
    private async Task StopVoiceDictationAsync()
    {
        var session = _voiceDictation;
        if (session is null) return;

        // 还在建连：先记下，等 Start 走完立即收尾
        if (_voiceConnecting)
        {
            _voiceStopPending = true;
            return;
        }
        if (!IsVoiceListening) return;

        ClearListeningState();
        SetVoiceHint("正在收尾…", false);
        VoiceBeep.PlayStop();
        await session.StopAsync();
    }

    private void FinishVoiceDictation(VolcAsrSession session, string? text)
    {
        if (!ReferenceEquals(_voiceDictation, session)) return;

        _voiceDictation = null;
        _voiceConnecting = false;
        _voiceStopPending = false;
        ClearListeningState();
        session.Dispose();

        if (!string.IsNullOrWhiteSpace(text))
        {
            VoiceText = text;
            SetVoiceHint("识别好了，回车发送", false);
            Log($"语音识别：{text}");
        }
        else
        {
            SetVoiceHint("没听清，再说一次", true);
        }
    }

    private void AbortVoiceDictation()
    {
        var session = _voiceDictation;
        if (session is null) return;

        _voiceDictation = null;
        _voiceConnecting = false;
        _voiceStopPending = false;
        ClearListeningState();
        session.Abort();
        session.Dispose();
    }

    private void ClearListeningState()
    {
        IsVoiceListening = false;
        VoiceLevel = 0;
    }

    /// <summary>
    /// 出声下发：静默标志按规格声明的类型先试（bool 传 false、uint8 传 1），
    /// 被云端判「值错误」再依次换兼容写法；全都不收返回 false，由调用方退回静默。
    /// 只有「参数值非法」才换写法——其它错误（离线、超时、没执行）换写法只会在设备上重复执行。
    /// </summary>
    private async Task<bool> TrySendSpeakingAsync(MijiaClient client, MijiaDevice d, string text)
    {
        var flags = d.TextDirectiveSilentFlags(silent: false);
        for (var i = 0; i < flags.Count; i++)
        {
            try
            {
                await client.SendTextDirectiveWithFlagAsync(
                    d.TargetDid, d.TextDirectiveSiid, d.TextDirectiveAiid, text, flags[i]);
                if (i > 0) Log($"{d.Name} 出声下发改用 {FlagText(flags[i])} 通过");
                return true;
            }
            catch (DeviceActionRejectedException ex) when (ex.IsParamValueRejected)
            {
                if (i == flags.Count - 1) return false;
                Log($"{d.Name} 不收静默标志 {FlagText(flags[i])}（{ex.Code}），换一种写法再试");
            }
        }
        return false;
    }

    /// <summary>日志里的标志写法：布尔按 true/false，其余按原值。</summary>
    private static string FlagText(object flag) => flag switch
    {
        bool b => b ? "true" : "false",
        _ => flag.ToString() ?? ""
    };

    private void SetVoiceHint(string text, bool isError)
    {
        VoiceHint = text;
        VoiceHintIsError = isError;
    }

    /// <summary>抽屉里的播放/暂停：与音乐浮层、桌面媒体卡走同一条链路，按下后状态与按钮保持一致。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleSpeakerPlayAsync()
    {
        if (DrawerDevice is not { IsSpeaker: true } d) return;
        await ToggleSpeakerPlaybackAsync(d);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PreviousTrackAsync() => RunTrackStepAsync(false);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NextTrackAsync() => RunTrackStepAsync(true);

    // ===== 标题栏「音乐」浮层：控制所选音箱（DefaultSpeaker），与音箱下拉同源 =====

    private MinaClient? _mina;
    // 空队列时的兜底电台：央广音乐之声（HLS，音箱自带播放器可直接拉流）。
    private const string RadioStreamUrl = "http://ngcdn003.cnr.cn/live/yyzs/index.m3u8";
    private const string RadioTitle = "音乐之声";
    private const string RadioStation = "中央广播电视总台 · 音乐之声";
    private DispatcherTimer? _mediaTrackTimer;
    private DispatcherTimer? _mediaProgressTimer;
    private bool _mediaTrackPolling;
    private bool _mediaSeeking;
    private bool _mediaSelecting;
    private bool _mediaSeekOriginalValid;
    private long _mediaSeekOriginalPosition;
    private long _mediaTrackBackoffUntil;
    private long _mediaTrackLastOkAt;
    private long _mediaPosBaseMs;
    private long _mediaPosAtTicks;
    private long _lastMediaErrorLogAt;
    private string _mediaSpeakerDid = "";
    private string _mediaQueueKey = "";
    private int _mediaQueueToken;

    /// <summary>主界面音乐浮层与桌面媒体分区共用的当前曲目。</summary>
    public MediaTrackInfo MediaTrack { get; } = new();

    /// <summary>媒体区当前控制的音箱：跟随音箱下拉选择。</summary>
    public MijiaDevice? MediaSpeaker => DefaultSpeaker;

    /// <summary>
    /// 播放状态优先用曲目接口的 status；拿不到曲目时回落到 MIoT 的 playing-state。
    /// 只影响按钮图标与标题栏胶囊，不回写 MijiaDevice.PlayingState，避免和 MIoT 轮询互相覆盖。
    /// </summary>
    public bool MediaIsPlaying => MediaTrack.HasStatus
        ? MediaTrack.IsPlaying
        : (MediaSpeaker?.IsPlaying ?? false);

    /// <summary>这台音箱有没有可拖的音量属性；没有就整行藏掉，不给一条拖不动的滑条。</summary>
    public bool MediaHasVolume => MediaSpeaker is { SpeakerVolumeSiid: > 0 };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task MediaTogglePlayAsync()
    {
        if (DefaultSpeaker is not { } d) return;
        await ToggleSpeakerPlaybackAsync(d);
    }

    /// <summary>
    /// 播放 / 暂停的唯一入口：抽屉、音乐浮层、桌面媒体卡都落到这里。
    /// 暂停不能「把指令发出去就算完」——小爱 mini 这类只有文本指令的音箱经常回了成功却还在放，
    /// 所以停下统一走 <see cref="StopSpeakerPlaybackAsync"/> 的回读校验。
    /// </summary>
    private async Task ToggleSpeakerPlaybackAsync(MijiaDevice d)
    {
        if (d.PlaySiid <= 0 && d.TogglePlaySiid <= 0 && !d.HasTextDirective)
        {
            Log($"{d.Name} 不支持播放控制");
            return;
        }

        var play = !IsSpeakerPlaying(d);
        var sent = play
            ? await RunSpeakerPowerAsync(d, true)
            : await StopSpeakerPlaybackAsync(d);
        if (!sent) return;

        d.IsPlaying = play;
        d.PlayingState = play ? 1 : 2;   // 先按指令猜一态，下一拍 playing-state 回读会纠正
        if (play) _speakerStartedAt[d.Did] = Environment.TickCount64;
        else _speakerStartedAt.Remove(d.Did);

        // 默认音箱的曲目卡跟着一起翻，抽屉与浮层不会各说一套
        var isMediaSpeaker = string.Equals(d.Did, MediaSpeaker?.Did, StringComparison.Ordinal);
        if (isMediaSpeaker)
        {
            MediaTrack.HasStatus = true;
            MediaTrack.IsPlaying = play;
            MediaTrack.StatusText = play ? "播放中" : "已暂停";
            if (_mediaTrackTimer is not null)
                _mediaTrackTimer.Interval = TimeSpan.FromSeconds(play ? 5.5 : 12);
        }

        AccelerateSpeakerStateSync(d);
        Log($"{d.Name} → {(play ? "播放" : "暂停")}");
        if (isMediaSpeaker) _ = RefreshMediaTrackSoonAsync();
    }

    /// <summary>
    /// App 刚给这台音箱起播的时间：短时间内重复点击一律按「正在播」处理，
    /// 避免小爱状态还没落定（或根本读不回来）时又发一次「播放音乐」，把音乐从头重放。
    /// </summary>
    private readonly Dictionary<string, long> _speakerStartedAt = new(StringComparer.Ordinal);

    /// <summary>音箱当前算不算在播：默认音箱优先用小爱曲目状态，其余看 MIoT 的播放回读。</summary>
    private bool IsSpeakerPlaying(MijiaDevice d)
    {
        if (_speakerStartedAt.TryGetValue(d.Did, out var at) &&
            Environment.TickCount64 - at < 15_000)
        {
            return true;
        }
        if (string.Equals(d.Did, MediaSpeaker?.Did, StringComparison.Ordinal) && MediaTrack.HasStatus)
            return MediaTrack.IsPlaying;
        return d.IsPlaying || d.PlayingState == 1;
    }

    /// <summary>
    /// 暂停 / 停止音箱。下发后回读一次，确实停了才算成功；还在播就依次换小爱播放器的
    /// pause → stop，直到声音真的停住。只认云端回包的话，小爱 mini 会停在「已暂停」但一直在放。
    /// </summary>
    private async Task<bool> StopSpeakerPlaybackAsync(MijiaDevice d)
    {
        if (_client is not { } client) return false;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return false;
        }
        if (d.IsBusy) return false;

        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            var isMediaSpeaker = string.Equals(d.Did, MediaSpeaker?.Did, StringComparison.Ordinal);

            // 电台是实时流，pause 对它无效，必须用 stop 才会静音
            if (isMediaSpeaker && MediaTrack.IsRadio)
            {
                _mina ??= new MinaClient(_auth);
                if (await _mina.PlayOperationAsync(d.Did, "stop"))
                {
                    Log($"{d.Name} 已停止电台");
                    return true;
                }
                Log($"{d.Name} 停止电台失败：{_mina.LastError ?? "未知原因"}");
            }

            var sent = false;
            try
            {
                if (d.PauseSiid > 0)
                {
                    await client.RunActionAsync(d.TargetDid, d.PauseSiid, d.PauseAiid);
                    sent = true;
                }
                else if (d.TogglePlaySiid > 0)
                {
                    await client.RunActionAsync(d.TargetDid, d.TogglePlaySiid, d.TogglePlayAiid);
                    sent = true;
                }
                else if (d.HasTextDirective)
                {
                    await client.SendTextDirectiveAsync(d, "暂停播放", silent: true);
                    sent = true;
                }
                else
                {
                    sent = await TryMinaPlayOperationAsync(d, "pause");
                }
            }
            catch (Exception ex)
            {
                Log($"{d.Name} 暂停指令失败：{ex.Message}");
            }

            // 回读确认：读不到状态（老机型没 playing-state、小爱接口也不通）时不硬猜，
            // 继续走小爱播放器兜底，pause 之后再补一个 stop，保证声音能停。
            var playing = await ReadSpeakerPlayingAsync(d, 800);
            if (playing == false) return true;

            _mina ??= new MinaClient(_auth);
            if (await _mina.PlayOperationAsync(d.Did, "pause"))
            {
                playing = await ReadSpeakerPlayingAsync(d, 600);
                if (playing != true)
                {
                    Log($"{d.Name} 已改用小爱通道暂停");
                    return true;
                }
            }
            if (await _mina.PlayOperationAsync(d.Did, "stop"))
            {
                Log($"{d.Name} 暂停没生效，已改发停止");
                return true;
            }

            Log($"{d.Name} 停止失败：{_mina.LastError ?? "未知原因"}");
            return playing is null && sent;
        }
        finally
        {
            d.IsBusy = false;
        }
    }

    /// <summary>
    /// 回读这台音箱是否还在播：小爱状态与 MIoT playing-state 两边都问，
    /// 任一边说在播就算在播（有的机型一边会误报停止）；两边都读不到返回 null。
    /// </summary>
    private async Task<bool?> ReadSpeakerPlayingAsync(MijiaDevice d, int delayMs)
    {
        if (delayMs > 0) await Task.Delay(delayMs);

        bool? mina = null;
        try
        {
            _mina ??= new MinaClient(_auth);
            var status = await _mina.GetPlayStatusAsync(d.Did).WaitAsync(TimeSpan.FromSeconds(4));
            if (status is not null) mina = status.Status == 1;
        }
        catch (TimeoutException) { /* 回读超时就交给 MIoT 判断，不影响已经下发的指令 */ }
        catch { /* 回读只为校验，失败不改变下发结果 */ }

        bool? miot = null;
        if (d.PlayingStateSiid > 0 && _client is { } client)
        {
            try
            {
                var key = (d.TargetDid, d.PlayingStateSiid, d.PlayingStatePiid);
                var map = await client.ReadPropsAsync(new List<(string, int, int)> { key });
                if (map.TryGetValue(key, out var v) && v is not null) miot = ToInt(v) == 1;
            }
            catch { /* 同上的校验用途，读不到就按未知处理 */ }
        }

        if (mina == true || miot == true) return true;
        if (mina == false || miot == false) return false;
        return null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task MediaPreviousAsync()
    {
        var d = DefaultSpeaker;
        await SendSpeakerActionAsync(d, "上一首", d?.PreviousSiid ?? 0, d?.PreviousAiid ?? 0, "previous");
        _ = RefreshMediaTrackSoonAsync();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task MediaNextAsync()
    {
        var d = DefaultSpeaker;
        await SendSpeakerActionAsync(d, "下一首", d?.NextSiid ?? 0, d?.NextAiid ?? 0, "next");
        _ = RefreshMediaTrackSoonAsync();
    }

    /// <summary>进度条按住期间暂停本地推进，避免手指还按着、数字却自己往前跑。</summary>
    public void BeginMediaSeek()
    {
        if (_mediaSeeking) return;
        _mediaSeeking = true;
        _mediaSeekOriginalPosition = MediaTrack.PositionMs;
        _mediaSeekOriginalValid = true;
    }

    public void EndMediaSeek() => _mediaSeeking = false;

    /// <summary>拖动时只预览曲目位置：条和时间跟着手指，但不跑自动计时，也不发请求。</summary>
    public void PreviewMediaSeek(long positionMs)
    {
        if (!_mediaSeeking || !MediaTrack.HasProgress) return;
        var target = Math.Clamp(positionMs, 0, MediaTrack.DurationMs);
        MediaTrack.SetPosition(target);
        _mediaPosBaseMs = target;
        _mediaPosAtTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>拖动被系统打断：把预览的位置退回按下时的真实位置。</summary>
    public void CancelMediaSeek()
    {
        if (_mediaSeeking && _mediaSeekOriginalValid)
        {
            MediaTrack.SetPosition(_mediaSeekOriginalPosition);
            _mediaPosBaseMs = _mediaSeekOriginalPosition;
            _mediaPosAtTicks = Stopwatch.GetTimestamp();
        }
        _mediaSeekOriginalValid = false;
        EndMediaSeek();
    }

    /// <summary>
    /// 拖动进度条：先乐观改本地位置，再调小爱隐藏的 player_set_positon。
    /// 不支持 seek 的设备会回旧位置，不阻塞界面；成功后 1.3 秒补一拍校准。
    /// </summary>
    public async Task SeekMediaAsync(long positionMs)
    {
        var d = MediaSpeaker;
        if (d is null || !MediaTrack.HasProgress)
        {
            CancelMediaSeek();
            return;
        }

        var oldPosition = _mediaSeekOriginalValid ? _mediaSeekOriginalPosition : MediaTrack.PositionMs;
        var wasPlaying = MediaIsPlaying;
        var target = Math.Clamp(positionMs, 0, MediaTrack.DurationMs);
        MediaTrack.SetPosition(target);
        _mediaPosBaseMs = target;
        _mediaPosAtTicks = Stopwatch.GetTimestamp();

        try
        {
            _mina ??= new MinaClient(_auth);
            var ok = await _mina.SetPositionAsync(d.Did, target);
            if (!ok)
            {
                MediaTrack.SetPosition(oldPosition);
                _mediaPosBaseMs = oldPosition;
                _mediaPosAtTicks = Stopwatch.GetTimestamp();
                Log($"跳转进度失败：{_mina.LastError ?? "未知原因"}");
            }
            else
            {
                Log($"{d.Name} → 进度 {target / 1000}s");

                // 小爱收到跳转进度后会直接从新位置接着放：暂停状态下拖完，设备其实已经在唱了。
                // 以前这里只回读不猜态，回包慢或上一拍轮询还在路上时，按钮就一直停在「已暂停」上；
                // 现在跟播放 / 暂停键同一套做法，先把本地状态切到播放中，之后那拍回读再校准。
                if (!wasPlaying)
                {
                    d.IsPlaying = true;
                    d.PlayingState = 1;
                    MediaTrack.HasStatus = true;
                    MediaTrack.IsPlaying = true;
                    MediaTrack.StatusText = "播放中";
                    if (_mediaTrackTimer is not null)
                        _mediaTrackTimer.Interval = TimeSpan.FromSeconds(5.5);
                    AccelerateSpeakerStateSync(d);
                }
            }
        }
        catch (Exception ex)
        {
            MediaTrack.SetPosition(oldPosition);
            _mediaPosBaseMs = oldPosition;
            _mediaPosAtTicks = Stopwatch.GetTimestamp();
            Log($"跳转进度失败：{ex.Message}");
        }
        finally
        {
            _mediaSeekOriginalValid = false;
            EndMediaSeek();
            _ = RefreshMediaTrackSoonAsync();
        }
    }

    /// <summary>
    /// 点播放队列里的某一首：调小爱隐藏的 player_play_index（0-based），
    /// 先把卡片乐观切到这首，1.5 秒后再回读设备状态校准。
    /// </summary>
    public async Task PlayMediaQueueItemAsync(MediaQueueItem item)
    {
        var d = MediaSpeaker;
        if (d is null || !d.IsOnline || !MediaTrack.HasQueue) return;
        if (item.IsCurrent)
        {
            MediaTrack.IsQueueOpen = false;
            return;
        }

        _mediaSelecting = true;
        try
        {
            _mina ??= new MinaClient(_auth);
            bool ok;
            if (item.Index == 1)
            {
                // 固件对 index=0 直接回 101：先选第 2 首，再用 previous 退回首首
                ok = await _mina.PlayIndexAsync(d.Did, 1);
                if (ok)
                {
                    await Task.Delay(350);
                    await _mina.PlayOperationAsync(d.Did, "previous");
                }
            }
            else
            {
                ok = await _mina.PlayIndexAsync(d.Did, item.Index - 1);
            }
            if (ok)
            {
                // 部分固件只把 index 记成「待播位置」，要再补一拍 play 才真正切过去
                await Task.Delay(250);
                await _mina.PlayOperationAsync(d.Did, "play");
                MediaTrack.PreviewQueueSelection(item);
                MediaTrack.IsQueueOpen = false;
                Log($"{d.Name} → 第 {item.Index} 首《{item.Title}》");
            }
            else
            {
                Log($"切换歌曲失败：{_mina.LastError ?? "未知原因"}");
            }
        }
        catch (Exception ex)
        {
            Log($"切换歌曲异常：{ex.Message}");
        }
        finally
        {
            _mediaSelecting = false;
        }

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await PollMediaTrackAsync(true);
    }

    private async Task RefreshMediaTrackSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        // 补这一拍时上一拍可能还在路上：PollMediaTrackAsync 遇到在飞的轮询会直接返回，
        // 这次校准就被跳过了，状态得等下一个周期（暂停态 12 秒）才回来。先等它落地再发。
        for (var i = 0; i < 8 && _mediaTrackPolling; i++)
            await Task.Delay(250);
        await PollMediaTrackAsync(true);
    }

    private void OnMediaTrackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaTrackInfo.IsPlaying) or nameof(MediaTrackInfo.HasStatus))
            OnPropertyChanged(nameof(MediaIsPlaying));
    }

    /// <summary>
    /// 只有主界面音乐浮层开着、或桌面上摆着媒体分区时才轮询曲目；
    /// 两处都收起就停，避免在后台一直请求小爱云。
    /// </summary>
    private void RestartMediaTrackPolling()
    {
        if (_mediaTrackTimer is null || _mediaProgressTimer is null) return;

        var visible = IsMusicOpen || (DesktopWidgetsEnabled && DesktopMediaZone);
        if (!visible || MediaSpeaker is null)
        {
            _mediaTrackTimer.Stop();
            _mediaProgressTimer.Stop();
            return;
        }

        if (!_mediaTrackTimer.IsEnabled) _mediaTrackTimer.Start();
        if (!_mediaProgressTimer.IsEnabled) _mediaProgressTimer.Start();
        _ = PollMediaTrackAsync(true);
    }

    private async Task PollMediaTrackAsync(bool force)
    {
        if (_mediaSeeking || _mediaSelecting || _mediaTrackPolling || !IsLoggedIn) return;

        var now = Environment.TickCount64;
        if (!force && now < _mediaTrackBackoffUntil) return;

        var d = MediaSpeaker;
        if (d is null)
        {
            MediaTrack.ClearFor(null);
            return;
        }
        if (!d.IsOnline)
        {
            MediaTrack.ClearFor(d);
            _mediaTrackBackoffUntil = now + 30_000;
            return;
        }

        _mediaTrackPolling = true;
        try
        {
            _mina ??= new MinaClient(_auth);
            var status = await _mina.GetPlayStatusAsync(d.Did);
            // 手指还按在进度条上时，这一拍可能在按下前就发出去了；
            // 回来时不要再把旧位置写回界面，等松手后统一校准。
            if (_mediaSeeking) return;
            if (status is not null)
            {
                MediaTrack.Apply(status, d);
                ApplySpeakerVolumeFromMedia(d, status);
                _ = RefreshMediaQueueAsync(d, status);
                if (_mediaTrackTimer is not null)
                    _mediaTrackTimer.Interval = TimeSpan.FromSeconds(status.Status == 1 ? 5.5 : 12);
                _mediaTrackLastOkAt = Environment.TickCount64;
                _mediaTrackBackoffUntil = 0;
                _mediaPosBaseMs = status.PositionMs;
                _mediaPosAtTicks = Stopwatch.GetTimestamp();
            }
            else
            {
                var failedAt = Environment.TickCount64;
                if (failedAt - _lastMediaErrorLogAt > 60_000)
                {
                    _lastMediaErrorLogAt = failedAt;
                    Log($"读取曲目信息失败：{_mina.LastError ?? "未知原因"}");
                }
                _mediaTrackBackoffUntil = failedAt + 30_000;
                if (_mediaTrackLastOkAt == 0 || failedAt - _mediaTrackLastOkAt > 60_000)
                    MediaTrack.ClearFor(d);
            }
        }
        catch (Exception ex)
        {
            var failedAt = Environment.TickCount64;
            _mediaTrackBackoffUntil = failedAt + 30_000;
            if (failedAt - _lastMediaErrorLogAt > 60_000)
            {
                _lastMediaErrorLogAt = failedAt;
                Log($"读取曲目信息异常：{ex.Message}");
            }
        }
        finally
        {
            _mediaTrackPolling = false;
        }
    }

    /// <summary>
    /// 当前播放队列：track_list 只有 audio_id，批量反查 song_info 后填歌名与歌手。
    /// 队列属于设备端的一次窗口，不是完整歌单；查不到就整块收起，不铺一排「未知曲目」。
    /// </summary>
    private async Task RefreshMediaQueueAsync(MijiaDevice device, MinaPlayStatus status)
    {
        var ids = status.TrackIds;
        if (ids.Count < 2)
        {
            _mediaQueueKey = "";
            MediaTrack.ClearQueue();
            return;
        }

        var key = device.Did + "|" + status.AudioId + "|" + string.Join(",", ids);
        if (string.Equals(key, _mediaQueueKey, StringComparison.Ordinal)) return;
        _mediaQueueKey = key;
        var token = ++_mediaQueueToken;
        MediaTrack.IsQueueLoading = true;

        try
        {
            _mina ??= new MinaClient(_auth);
            var songs = await _mina.GetSongInfosAsync(device.Did, ids);
            if (token != _mediaQueueToken
                || !string.Equals(device.Did, MediaSpeaker?.Did, StringComparison.Ordinal))
            {
                return;
            }
            if (songs.Count == 0)
            {
                _mediaQueueKey = "";
                MediaTrack.ClearQueue();
                return;
            }

            var items = new List<MediaQueueItem>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var info = songs.GetValueOrDefault(id);
                var isCurrent = string.Equals(id, status.AudioId, StringComparison.Ordinal);

                var title = info?.Title ?? "";
                var artist = info?.Artist ?? "";
                var album = info?.Album ?? "";
                var cover = info?.CoverUrl ?? "";
                var duration = info?.DurationMs ?? 0;
                var origin = info?.CpOrigin ?? "";
                if (isCurrent)
                {
                    if (string.IsNullOrWhiteSpace(title)) title = status.Title;
                    if (string.IsNullOrWhiteSpace(artist)) artist = status.Artist;
                    if (string.IsNullOrWhiteSpace(album)) album = status.Album;
                    if (string.IsNullOrWhiteSpace(cover)) cover = status.CoverUrl;
                    if (duration <= 0) duration = status.DurationMs;
                    if (string.IsNullOrWhiteSpace(origin)) origin = status.CpOrigin;
                }
                if (string.IsNullOrWhiteSpace(title)) title = "未知曲目";

                items.Add(new MediaQueueItem
                {
                    Index = i + 1,
                    AudioId = id,
                    Title = title,
                    Artist = artist,
                    Album = album,
                    CoverUrl = cover,
                    DurationMs = duration,
                    SourceOrigin = origin,
                    IsCurrent = isCurrent
                });
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token != _mediaQueueToken) return;
                MediaTrack.ApplyQueue(items);
                MediaTrack.IsQueueLoading = false;
            });
        }
        catch (Exception ex)
        {
            _mediaQueueKey = "";
            if (token == _mediaQueueToken) MediaTrack.IsQueueLoading = false;
            Log($"读取播放队列失败：{ex.Message}");
        }
    }

    /// <summary>播放中每秒把进度条往前推；暂停时由下一次状态回包纠位。</summary>
    private void TickMediaProgress()
    {
        if (_mediaSeeking || _mediaSelecting) return;
        if (!MediaTrack.HasProgress || !MediaTrack.IsPlaying || _mediaPosAtTicks == 0) return;
        var elapsed = (Stopwatch.GetTimestamp() - _mediaPosAtTicks) * 1000.0 / Stopwatch.Frequency;
        MediaTrack.SetPosition(_mediaPosBaseMs + (long)elapsed);
    }

    /// <summary>抽屉里的上一曲/下一曲：优先规格动作，缺失时退化成文本指令。</summary>
    private async Task RunTrackStepAsync(bool next)
    {
        var d = DrawerDevice;
        await SendSpeakerActionAsync(d,
            next ? "下一首" : "上一首",
            next ? d?.NextSiid ?? 0 : d?.PreviousSiid ?? 0,
            next ? d?.NextAiid ?? 0 : d?.PreviousAiid ?? 0,
            next ? "next" : "previous");
    }

    /// <summary>带播放控制卡片的动作下发：统一处理离线/忙/异常，返回是否真的发给了设备。</summary>
    private async Task SendSpeakerActionAsync(MijiaDevice? device, string label, int siid, int aiid, string? mediaOp = null)
    {
        if (_client is not { } client || device is not { IsSpeaker: true } d) return;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return;
        }
        if (d.IsBusy) return;

        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            var sent = false;
            var viaMina = false;
            if (siid > 0)
            {
                try
                {
                    await client.RunActionAsync(d.TargetDid, siid, aiid);
                    sent = true;
                }
                catch (Exception ex)
                {
                    // 小爱音箱固件经常对 MIoT 动作回 -6（filter request error），
                    // 但同一台设备的小爱播放器通道仍然能切歌，这里继续往下降级。
                    Log($"{d.Name} MIoT {label}失败：{ex.Message}");
                }
            }
            else if (d.HasTextDirective)
            {
                try
                {
                    await client.SendTextDirectiveAsync(d, label, silent: true);
                    sent = true;
                }
                catch (Exception ex)
                {
                    Log($"{d.Name} 文本指令{label}失败：{ex.Message}");
                }
            }

            if (!sent && mediaOp != null)
            {
                sent = await TryMinaPlayOperationAsync(d, mediaOp);
                viaMina = sent;
            }

            if (!sent)
            {
                Log($"{d.Name} 不支持{label}");
                return;
            }
            Log($"{d.Name} → {label}" + (viaMina ? "（小爱通道）" : ""));
            // 切歌可能让状态在 0/1/2 之间跳，跟着加速拉齐
            AccelerateSpeakerStateSync(d);
        }
        finally
        {
            d.IsBusy = false;
        }
    }

    /// <summary>MIoT 动作被固件拒绝时的兜底：小爱播放器 ubus 通道。</summary>
    private async Task<bool> TryMinaPlayOperationAsync(MijiaDevice d, string operation)
    {
        try
        {
            _mina ??= new MinaClient(_auth);
            var ok = await _mina.PlayOperationAsync(d.Did, operation);
            if (!ok)
                Log($"{d.Name} 小爱通道 {operation} 失败：{_mina.LastError ?? "未知原因"}");
            return ok;
        }
        catch (Exception ex)
        {
            Log($"{d.Name} 小爱通道 {operation} 异常：{ex.Message}");
            return false;
        }
    }

    /// <summary>播放/暂停动作下发，失败时保持本地状态不变；MIoT 被固件拒绝时退回小爱播放器通道。</summary>
    private async Task<bool> RunSpeakerPowerAsync(MijiaDevice d, bool play)
    {
        if (_client is not { } client) return false;
        if (!d.IsOnline)
        {
            Log($"{d.Name} 离线，指令未下发");
            return false;
        }
        if (d.IsBusy) return false;

        d.IsBusy = true;
        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            // 曲目队列 / 电台这些状态都属于「默认音箱」那只卡；抽屉里控的是别的音箱时不能拿它的状态来判
            var ownsMediaCard = string.Equals(d.Did, MediaSpeaker?.Did, StringComparison.Ordinal);
            var launchEmptyQueue = ownsMediaCard
                ? (!MediaTrack.HasQueue && !MediaTrack.IsPlaying &&
                   (!MediaTrack.HasTrack || MediaTrack.IsRadio))
                : d.PlaySiid <= 0 && d.TogglePlaySiid <= 0;

            // 空队列先按用户要求直接给小爱下发“播放音乐”文本指令；
            // 文本指令被云端拦下时再退回播放器拉流，避免点了播放没反应。
            if (play && launchEmptyQueue)
            {
                if (d.HasTextDirective)
                {
                    try
                    {
                        await client.SendTextDirectiveAsync(d, "播放音乐", silent: true);
                        d.IsPlaying = true;
                        d.PlayingState = 1;
                        d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
                        Log($"{d.Name} 空队列，已发送「播放音乐」");
                        AccelerateSpeakerStateSync(d);
                        if (ownsMediaCard) _ = PollMediaTrackAsync(true);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Log($"{d.Name} 「播放音乐」指令失败：{ex.Message}");
                    }
                }
                // 兜底电台只能挂在默认音箱的卡面上，别的音箱起流会让卡面张冠李戴
                if (ownsMediaCard && await TryStartRadioAsync(d)) return true;
            }

            // 电台是实时流，pause 指令对它无效，必须用 stop 才会静音。
            if (!play && ownsMediaCard && MediaTrack.IsRadio)
            {
                _mina ??= new MinaClient(_auth);
                if (await _mina.PlayOperationAsync(d.Did, "stop"))
                {
                    d.IsPlaying = false;
                    d.PlayingState = 2;
                    Log($"{d.Name} 已停止电台");
                    _ = PollMediaTrackAsync(true);
                    return true;
                }
                Log($"{d.Name} 停止电台失败：{_mina.LastError ?? "未知原因"}");
            }

            if (play)
            {
                if (d.PlaySiid > 0) await client.RunActionAsync(d.TargetDid, d.PlaySiid, d.PlayAiid);
                else if (d.TogglePlaySiid > 0) await client.RunActionAsync(d.TargetDid, d.TogglePlaySiid, d.TogglePlayAiid);
                else if (d.HasTextDirective) await client.SendTextDirectiveAsync(d, "继续播放", silent: true);
                else return await TryMinaPlayOperationAsync(d, "play");
            }
            else
            {
                if (d.PauseSiid > 0) await client.RunActionAsync(d.TargetDid, d.PauseSiid, d.PauseAiid);
                else if (d.TogglePlaySiid > 0) await client.RunActionAsync(d.TargetDid, d.TogglePlaySiid, d.TogglePlayAiid);
                else if (d.HasTextDirective) await client.SendTextDirectiveAsync(d, "暂停播放", silent: true);
                else return await TryMinaPlayOperationAsync(d, "pause");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"{d.Name} 播放控制失败：{ex.Message}");
            // 小爱音箱的 MIoT 动作经常回 -6，但播放器 ubus 仍能执行；这里兜底，不再静默失败
            var ok = await TryMinaPlayOperationAsync(d, play ? "play" : "pause");
            if (ok) Log($"{d.Name} 已改用小爱通道{(play ? "播放" : "暂停")}");
            return ok;
        }
        finally
        {
            d.IsBusy = false;
        }
    }

    /// <summary>空队列时直接拉电台流；成功则把卡片标成正在播放电台，不伪造曲目。</summary>
    private async Task<bool> TryStartRadioAsync(MijiaDevice d)
    {
        try
        {
            _mina ??= new MinaClient(_auth);
            var ok = d.Model == "xiaomi.wifispeaker.x6a"
                ? await _mina.PlayMusicUrlAsync(d.Did, RadioStreamUrl)
                : await _mina.PlayUrlAsync(d.Did, RadioStreamUrl);
            if (!ok)
            {
                Log($"{d.Name} 电台启动失败：{_mina.LastError ?? "未知原因"}");
                return false;
            }
            MediaTrack.MarkRadioPlaying(RadioTitle, RadioStation);
            d.IsPlaying = true;
            d.PlayingState = 1;
            d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
            Log($"{d.Name} 空队列，开始播放电台「{RadioTitle}」");
            AccelerateSpeakerStateSync(d);
            _ = PollMediaTrackAsync(true);
            return true;
        }
        catch (Exception ex)
        {
            Log($"{d.Name} 电台启动失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 音量只能走小爱播放器通道的音箱：MIoT 的 volume 属性写不进去（固件回 -704090001），
    /// 真实音量在播放器里，MIoT 那边的读数会一直停在旧值。
    /// 这类音箱的 MIoT 音量回读不能用来回填滑杆，否则拖完几秒又被拽回旧读数，看着像来回跳。
    /// </summary>
    private readonly HashSet<string> _speakerVolumeMinaOnly = new(StringComparer.Ordinal);

    /// <summary>音量滑杆停 600ms 再提交；期间把设备放进抑制窗口，避免轮询把滑杆拽回去。
    /// 抽屉与桌面媒体分区的音量浮层共用这一条节流。</summary>
    public void ScheduleSpeakerVolumeCommit(MijiaDevice device)
    {
        if (!device.IsSpeaker || device.SpeakerVolumeSiid <= 0) return;
        _speakerVolumeTimer?.Dispose();
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        _speakerVolumeTimer = DispatcherTimer.RunOnce(() =>
        {
            _speakerVolumeTimer = null;
            _ = CommitSpeakerVolumeAsync(device);
        }, TimeSpan.FromMilliseconds(600));
    }

    private async Task CommitSpeakerVolumeAsync(MijiaDevice device)
    {
        if (_client == null || !device.IsOnline) return;
        var volume = device.SpeakerVolume;
        device.PendingUntilMs = Environment.TickCount64 + SuppressMs;
        try
        {
            await _client.SetSpeakerVolumeAsync(device.TargetDid, device.SpeakerVolumeSiid, device.SpeakerVolumePiid, volume);
            _speakerVolumeMinaOnly.Remove(device.Did);
            Log($"{device.Name} 音量 {volume}%");
        }
        catch (Exception ex)
        {
            Log($"{device.Name} 音量设置失败：{ex.Message}，改用小爱通道");
            try
            {
                _mina ??= new MinaClient(_auth);
                if (await _mina.SetVolumeAsync(device.Did, volume))
                {
                    // MIoT 这条写不进去，读回来的也是旧值：改由播放器状态对音量，
                    // 轮询不再拿 MIoT 读数覆盖滑杆
                    _speakerVolumeMinaOnly.Add(device.Did);
                    Log($"{device.Name} 音量 {volume}%（小爱通道）");
                }
                else
                {
                    Log($"{device.Name} 音量设置失败：{_mina.LastError ?? "未知原因"}");
                }
            }
            catch (Exception fallbackEx)
            {
                Log($"{device.Name} 音量设置失败：{fallbackEx.Message}");
            }
        }
    }

    /// <summary>
    /// 只能走小爱通道的音箱，真实音量在播放器的 status.Volume 里：拿它对上滑杆读数，
    /// 这样用手机 / 语音改过音量界面也能跟上。用户刚拖过（抑制窗口内）不覆盖，免得把圆钮拽走。
    /// </summary>
    private void ApplySpeakerVolumeFromMedia(MijiaDevice device, MinaPlayStatus status)
    {
        if (!status.HasVolume || device.SpeakerVolumeSiid <= 0) return;
        if (!_speakerVolumeMinaOnly.Contains(device.Did)) return;
        if (device.PendingUntilMs > Environment.TickCount64) return;

        var volume = Math.Clamp(status.Volume, 0, 100);
        if (device.SpeakerVolume != volume) device.SpeakerVolume = volume;
    }
}
