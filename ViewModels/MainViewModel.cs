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
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.Services.DeviceCommands;
using MiHomeHub.Services.DeviceState;
using MiHomeHub.Services.Scenes;
using MiHomeHub.Services.Telemetry;
using MiHomeHub.Services.ThirdParty;
using MiHomeHub.Services.Update;
using QRCoder;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly MijiaAuth _auth;
    private MijiaClient? _client;
    private List<MijiaDevice> _allDevices = new();

    /// <summary>实际上屏的设备清单：并进灯组的单灯、并回父卡的多键子设备、被设置隐藏的开关都不在这里。
    /// 控制 / 场景 / 快捷键仍走 <see cref="_allDevices"/>，这里只决定列表与统计看得到什么。</summary>
    private List<MijiaDevice> _visibleDevices = new();

    /// <summary>
    /// 卡片清单：默认与 <see cref="_visibleDevices"/> 相同；打开「按键独立」后，
    /// 多键开关和家庭面板换成一路一张的按键卡（见 <see cref="MijiaDevice.CreateChannelCard"/>）。
    /// 统计仍按物理设备算，只有列表 / 房间宫格换成这份。
    /// </summary>
    private List<MijiaDevice> _cardDevices = new();

    /// <summary>按键卡缓存：key = 父设备 did + 通道 siid，列表刷新时复用实例，卡片不重绑。</summary>
    private readonly Dictionary<string, MijiaDevice> _channelCards = new(StringComparer.Ordinal);

    private string _selectedRoom = "全部";

    /// <summary>用户单独隐藏的设备 did（app.json 的 hiddenDids）。只影响主列表：卡片折到末尾的「已隐藏」区，
    /// 设备本身仍可控制、仍进场景与统计。</summary>
    private readonly HashSet<string> _hiddenDids = new(AppSettingsStore.HiddenDids, StringComparer.Ordinal);

    /// <summary>用户删除的设备 did（app.json 的 deletedDids）：整台从设备列表、房间与统计里拿掉，
    /// 设备的云端数据不动，可在设置「已移除设备」里恢复。</summary>
    private readonly HashSet<string> _deletedDids = new(AppSettingsStore.DeletedDids, StringComparer.Ordinal);

    /// <summary>设备名排序器：zh-CN 文化下汉字按拼音序，忽略大小写。</summary>
    private static readonly StringComparer DeviceNameComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);

    /// <summary>离线的默认沉到最后，在线的按名称走在前面；字母开头（A–Z/a–z）的名称排最前，
    /// 其余（汉字、数字等）靠后，各组内仍按拼音序。
    /// 按键卡按父设备 + 路序排，自定义键名不会把同一个开关的几路拆散。</summary>
    private static IOrderedEnumerable<MijiaDevice> OrderDevices(IEnumerable<MijiaDevice> src) =>
        src.OrderBy(d => d.IsOnline ? 0 : 1)
           .ThenBy(d => StartsLatin(d.CardSortName) ? 0 : 1)
           .ThenBy(d => d.CardSortName, DeviceNameComparer);

    /// <summary>
    /// 房间宫格的排序：先按在线状态分组（离线的默认沉到最后），在线的一组里拖过的按记下的卡片顺序排，
    /// 没记录的（含新加的设备）接在末尾按名称排。顺序只影响显示，不动米家的房间与设备归属。
    /// </summary>
    private static IEnumerable<MijiaDevice> OrderRoomDevices(IEnumerable<MijiaDevice> src, string room)
    {
        var saved = AppSettingsStore.GetRoomDeviceOrder(room);
        if (saved.Count == 0) return OrderDevices(src);

        var rank = new Dictionary<string, int>(saved.Count, StringComparer.Ordinal);
        for (var i = 0; i < saved.Count; i++) rank[saved[i]] = i;

        return src
            .OrderBy(d => d.IsOnline ? 0 : 1)
            .ThenBy(d => rank.TryGetValue(d.CardKey, out var r) ? r : int.MaxValue)
            .ThenBy(d => StartsLatin(d.CardSortName) ? 0 : 1)
            .ThenBy(d => d.CardSortName, DeviceNameComparer);
    }

    /// <summary>
    /// 「全部」清单：按房间分段排列（段序跟左侧导航的房间顺序走，房内用这间房自己的手工顺序）。
    /// 分段才能让拖拽「只在本房间内换位」有落点可言，也和首页房间宫格的顺序一致。
    /// </summary>
    private IEnumerable<MijiaDevice> OrderAllByRoom(IEnumerable<MijiaDevice> src)
    {
        foreach (var group in src.Where(d => d.IsOnline)
                                 .GroupBy(d => d.RoomName)
                                 .OrderBy(g => RoomRank(g.Key))
                                 .ThenBy(g => g.Key, DeviceNameComparer))
            foreach (var device in OrderRoomDevices(group, group.Key))
                yield return device;
    }

    /// <summary>
    /// 房间在左侧导航里的排位：首页房间宫格的先后、「全部」清单的分段顺序都按它来，
    /// 拖完导航栏，两处（首页房间宫格、「全部」清单）的房间顺序一起变。
    /// 导航还没铺出来时退回记下的顺序；都没记过的排最后，由调用方按名称兜底。
    /// </summary>
    private int RoomRank(string room)
    {
        var name = room?.Trim() ?? "";
        for (var i = 1; i < Rooms.Count; i++)
            if (string.Equals(Rooms[i].Name, name, StringComparison.Ordinal)) return i;

        for (var i = 0; i < _roomOrder.Length; i++)
            if (string.Equals(_roomOrder[i], name, StringComparison.Ordinal)) return i + 1;

        return int.MaxValue;
    }

    /// <summary>房间内拖拽排序落点：改显示顺序并写回本机设置，房间页那份列表跟着同步。</summary>
    public void MoveDevice(DeviceGroup group, int from, int to)
    {
        if (from < 0 || to < 0 || from >= group.Items.Count || to >= group.Items.Count || from == to) return;

        group.Items.Move(from, to);
        var keys = group.Items.Select(d => d.CardKey).ToList();
        AppSettingsStore.SetRoomDeviceOrder(group.Name, MergeRoomOrder(group.Name, keys));

        // 左侧导航正停在这间房时，房间页的清单要当场跟着换，别等下次刷新才发现顺序不一样
        if (string.Equals(_selectedRoom, group.Name, StringComparison.Ordinal))
            AlignOrder(Devices, keys);
        // 房间页停在「全部」时那份清单按房间分段，段内顺序也记的是这份记录：重排一遍，别等下次刷新
        else if (string.Equals(_selectedRoom, "全部", StringComparison.Ordinal))
            ApplyFilter();

        Log($"{group.Items[to].CardName} 移到「{group.Name}」第 {to + 1} 位");
    }

    /// <summary>
    /// 按记下的 key 顺序把一份列表原地挪齐（只发 Move，不重建集合，动画与滚动位置都保住）：
    /// 列表里没出现在 keys 里的条目（别的房间 / 这次没上屏）留在末尾，互相之间保持原顺序。
    /// </summary>
    private static void AlignOrder(ObservableCollection<MijiaDevice> list, IReadOnlyList<string> keys)
    {
        if (list.Count < 2 || keys.Count == 0) return;

        var rank = new Dictionary<string, int>(keys.Count, StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
            if (!rank.ContainsKey(keys[i]))
                rank[keys[i]] = i;

        var desired = list
            .Select((device, index) => (device, index))
            .OrderBy(x => rank.TryGetValue(x.device.CardKey, out var r) ? r : int.MaxValue)
            .ThenBy(x => x.index)
            .Select(x => x.device)
            .ToList();

        for (var i = 0; i < desired.Count; i++)
        {
            if (ReferenceEquals(list[i], desired[i])) continue;
            var at = list.IndexOf(desired[i]);
            if (at > i) list.Move(at, i);
        }
    }

    /// <summary>
    /// 把当前上屏顺序并回这个房间记下的完整顺序：
    /// 搜索 / 筛选时宫格里只有一部分卡，不能拿它整份覆盖，否则没上屏的设备会把位置丢了。
    /// 记过的 key 按上屏顺序填回原槽位，新设备接在末尾。
    /// </summary>
    private static List<string> MergeRoomOrder(string room, IReadOnlyList<string> shown)
    {
        var saved = AppSettingsStore.GetRoomDeviceOrder(room);
        if (saved.Count == 0) return shown.ToList();

        var shownSet = new HashSet<string>(shown, StringComparer.Ordinal);
        var next = new List<string>(saved.Count + shown.Count);
        var i = 0;
        foreach (var key in saved)
        {
            if (shownSet.Contains(key) && i < shown.Count) next.Add(shown[i++]);
            else next.Add(key);
        }
        foreach (var key in shown)
            if (!next.Contains(key))
                next.Add(key);
        return next;
    }

    private static bool StartsLatin(string? name) =>
        !string.IsNullOrEmpty(name) && char.IsAsciiLetter(name[0]);

    /// <summary>抽屉里音箱音量滑杆的防抖提交定时器。</summary>
    private IDisposable? _speakerVolumeTimer;

    /// <summary>轮询回填进行中：此时属性变化来自服务端，不应触发反向提交。</summary>
    private bool _applyingStates;

    /// <summary>
    /// 是否已经拿到过一次云端真实的开关状态（首拍状态回读成功）。
    /// 设备列表缓存里不存开关状态，铺上屏时一律先按「关」显示，真实值要等第一拍回读；
    /// 在这之前侧栏房间的小灯泡与首页「N 盏灯亮着」一律不点亮，
    /// 等真值回来再一起出现。
    /// </summary>
    private bool _lightStateKnown;

    /// <summary>搜索防抖：连续输入只在静默 250ms 后重滤一次，避免每键全量 Clear+Add。</summary>
    private IDisposable? _searchDebounce;

    /// <summary>状态轮询：10 秒一拍，每 4 拍顺带刷新温湿度读数。</summary>
    private DispatcherTimer? _pollTimer;
    private bool _polling;
    /// <summary>当前处于后台降频轮询（主窗口收起、桌面组件仍在桌面上）。</summary>
    private bool _backgroundPolling;
    private int _pollTick;
    private long _lastPollErrorLogAt;
    /// <summary>在线位对齐进行中：设备列表请求在途时不叠加。</summary>
    private bool _onlineFlagsRefreshing;
    /// <summary>最近一次在线位对齐的时刻（TickCount64）。启动时刚拉过整份列表，第一次对齐从一分钟后再开始。</summary>
    private long _lastOnlineFlagsAt = Environment.TickCount64;
    /// <summary>在线位对齐的最小间隔：设备列表只在启动 / 手动刷新时拉过，蓝牙设备重连后得自己跟上。</summary>
    private const long OnlineFlagsIntervalMs = 60_000;
    /// <summary>启动时的离线提醒是否已经试过：一个进程只弹一次，刷新加载不再打扰。</summary>
    private bool _offlineReminderShown;
    /// <summary>最近一次「悬停分区」的即时刷新时刻（TickCount64），用于 1 秒去重。</summary>
    private long _lastHoverRefreshAt;
    /// <summary>最近一次「切换导航」触发的即时刷新时刻（TickCount64），用于切页去重。</summary>
    private long _lastNavRefreshAt;
    /// <summary>切换导航补刷状态的最小间隔：连按数字键 / 来回切页时不反复打请求。</summary>
    private const int NavRefreshMinIntervalMs = 5000;
    /// <summary>快节拍窗口的截止时刻（TickCount64）；0 表示不在快节拍里。</summary>
    private long _fastPollUntil;
    /// <summary>前台状态轮询间隔（秒）：列表与详情共用，跟着设置走（5 / 10 / 15 / 30 / 60）。</summary>
    private static int PollSeconds => AppSettingsStore.PollIntervalSeconds;
    /// <summary>主窗口收起、但桌面上还开着组件分区时的降频间隔（秒）：不短于前台间隔。</summary>
    private static int BackgroundPollSeconds =>
        Math.Max(AppSettingsStore.BackgroundPollIntervalSeconds, AppSettingsStore.PollIntervalSeconds);
    private const int FastPollSeconds = 2;
    /// <summary>快节拍持续时长：云端 playing-state 有延迟，10 秒内每 2 秒读一次足够收敛。</summary>
    private const long FastPollWindowMs = 10_000;
    /// <summary>窗帘下发后等停稳的窗口：2 秒一拍、25 秒足够覆盖大多数轨道，停稳后靠 <see cref="CurtainSettle"/> 收口。</summary>
    private const long CurtainFastPollWindowMs = 25_000;
    private const int SuppressMs = 5000;
    /// <summary>第三方设备（涂鸦 / 格力 / 美的 / 海尔…）状态同步慢：下发后隔这么久回读一次核对。</summary>
    private const int ThirdPartySettleReadMs = 800;
    /// <summary>第三方设备回读还是旧值时最多按目标态再补发几次（总共 1 + N 次）。</summary>
    private const int ThirdPartySettleMaxResends = 4;
    /// <summary>整机电源下发后等设备确认的总窗口：这期间开关显示加载态，到期按读到的真实状态落定。</summary>
    private const int ThirdPartyConfirmMs = 5000;
    /// <summary>等确认期间多久回读一次设备状态。</summary>
    private const int ThirdPartyConfirmPollMs = 300;
    /// <summary>窗帘电机从下发到云端位置追平常常要十几秒，期间先信本地目标值。</summary>
    private const int CurtainSettleMs = 20_000;

    /// <summary>设备列表代次：切家庭/重载时递增，过期的规格解析结果直接丢弃。</summary>
    private int _loadGeneration;

    [ObservableProperty] private string _statusText = "未登录";
    /// <summary>标题栏展示的当前家庭名，选中项变化时同步。</summary>
    [ObservableProperty] private string _homeName = "我的家";
    /// <summary>账号昵称（米家名片里的，账号级，与当前家庭无关）。</summary>
    [ObservableProperty] private string _accountNickName = "";
    /// <summary>账号头像：标题栏家庭胶囊与家庭浮层共用；取不到时为 null，界面回落成房子图标。</summary>
    [ObservableProperty] private Bitmap? _accountAvatar;
    public bool HasAccountAvatar => AccountAvatar is not null;
    partial void OnAccountAvatarChanged(Bitmap? value) => OnPropertyChanged(nameof(HasAccountAvatar));
    /// <summary>当前选中的家庭；下拉切换时改这里并重拉设备。</summary>
    [ObservableProperty] private HomeOption? _selectedHome;
    [ObservableProperty] private bool _canSwitchHome;
    /// <summary>标题栏家庭芯片的提示文案：单家庭只读，多家庭提示可切换。</summary>
    public string HomeChipTip => CanSwitchHome ? "切换家庭，刷新该家庭下的设备" : "当前家庭";
    [ObservableProperty] private Bitmap? _qrImage;
    [ObservableProperty] private string _qrHint = "点击下方按钮获取二维码，用米家 App 扫码登录";
    [ObservableProperty] private string _logText = "";
    [ObservableProperty] private bool _isLoading;

    /// <summary>界面主题：深色 / 浅色 / 毛玻璃（深色玻璃质感），落盘由 ThemeStore 负责。</summary>
    [ObservableProperty] private ThemeMode _themeMode = ThemeStore.Mode;

    /// <summary>当前系统是否支持毛玻璃（Windows 11 22000+ 且原生玻璃组件就绪）；不支持时主题下拉只有深 / 浅两档。</summary>
    public bool IsGlassSupported => GlassBrushScope.IsSupported;

    /// <summary>标题栏主题图标三态：深色月亮 / 浅色太阳 / 毛玻璃玻璃板。</summary>
    public bool IsDarkTheme => ThemeMode == ThemeMode.Dark;
    public bool IsLightTheme => ThemeMode == ThemeMode.Light;
    public bool IsGlassTheme => ThemeMode == ThemeMode.Glass;

    [ObservableProperty] private bool _iconGlass = IconStyleStore.Glass;
    [ObservableProperty] private bool _autoStart = StartupRegistration.IsEnabled();

    /// <summary>开机启动没开上的原因（成功时为空），显示在设置页的「开机启动」下面。</summary>
    [ObservableProperty] private string _autoStartErrorText = StartupRegistration.LastError ?? "";
    [ObservableProperty] private bool _showOnAutostart = AppSettingsStore.ShowOnAutostart;
    [ObservableProperty] private bool _closeToTray = AppSettingsStore.CloseToTray;
    /// <summary>右键托盘图标时菜单左边要不要一起弹出「托盘组件中心」（常用设备卡）。</summary>
    [ObservableProperty] private bool _showTrayQuick = AppSettingsStore.ShowTrayQuick;

    /// <summary>硬件加速渲染开关：只写偏好，下次启动才真正换渲染管线。</summary>
    [ObservableProperty] private bool _useGpu = AppSettingsStore.UseGpu;

    /// <summary>切换渲染管线必须重启，开关落盘前先弹这层确认。</summary>
    [ObservableProperty] private bool _isGpuRestartConfirmOpen;

    /// <summary>确认弹窗正文：按开 / 关分别说明。</summary>
    [ObservableProperty] private string _gpuRestartMessage = "";

    /// <summary>程序内部回拨开关时置位，避免再次弹确认。</summary>
    private bool _gpuToggleSuppressed;

    /// <summary>弹窗确认前暂存的目标值；取消时据此把开关拨回原状。</summary>
    private bool _pendingGpuValue;

    /// <summary>摄像头画面桥（go2rtc）地址，改动即写回 app.json。</summary>
    /// <summary>打开实时画面时是否默认静音（默认静音）。</summary>
    [ObservableProperty] private bool _cameraMuteOnOpen = AppSettingsStore.CameraMuteOnOpen;

    /// <summary>摄像头云端告警事件来了就在右下角弹提示；点击提示直接打开那台的实时画面。</summary>
    [ObservableProperty] private bool _cameraEventAlerts = AppSettingsStore.CameraEventAlerts;

    /// <summary>摄像头云端告警来了播一声提示音；默认开，用户可自己关。</summary>
    [ObservableProperty] private bool _cameraAlertSound = AppSettingsStore.CameraAlertSound;

    /// <summary>传感器告警来了播一声提示音；默认开，用户可自己关。</summary>
    [ObservableProperty] private bool _sensorAlertSound = AppSettingsStore.SensorAlertSound;

    /// <summary>水浸 / 烟雾 / 燃气传感器报警时弹提示；默认开，用户可自己关。</summary>
    [ObservableProperty] private bool _sensorAlerts = AppSettingsStore.SensorAlerts;

    [ObservableProperty] private string _go2rtcBase = AppSettingsStore.Go2rtcBase;

    /// <summary>
    /// 右下角提示的消失方式：0 = 常驻到点 × 关闭；&gt;0 = 几秒后自动消失；
    /// <see cref="AppSettingsStore.DismissCustom"/> = 用下面的自定义秒数。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToastDismissCustom))]
    private int _toastDismissSeconds = AppSettingsStore.ToastDismissSeconds;

    /// <summary>「自定义」档的秒数，设置里选自定义时用步进器调。</summary>
    [ObservableProperty] private int _toastDismissCustomSeconds = AppSettingsStore.ToastDismissCustomSeconds;

    /// <summary>选的是「自定义」：只有这时才在行尾摆出秒数步进器。</summary>
    public bool IsToastDismissCustom => ToastDismissSeconds == AppSettingsStore.DismissCustom;

    /// <summary>设置里的提示消失方式下拉：常驻 / 几档预设 / 自定义。</summary>
    public IReadOnlyList<OptionItem> ToastDismissOptions { get; } =
    [
        new() { Label = "手动关闭", Value = 0 },
        new() { Label = "5 秒后消失", Value = 5 },
        new() { Label = "30 秒后消失", Value = 30 },
        new() { Label = "5 分钟后消失", Value = 300 },
        new() { Label = "自定义", Value = AppSettingsStore.DismissCustom }
    ];

    /// <summary>右下角提示最多同时叠几张，默认 5。</summary>
    [ObservableProperty] private int _toastStackLimit = AppSettingsStore.ToastStackLimit;

    /// <summary>前台有别的程序全屏（游戏、全屏视频）时不弹普通消息提示，默认开。</summary>
    [ObservableProperty] private bool _toastPauseFullscreen = AppSettingsStore.ToastPauseFullscreen;

    /// <summary>设置里的提示条数上限下拉：1～10 条。</summary>
    public IReadOnlyList<OptionItem> ToastStackOptions { get; } =
    [
        new() { Label = "1 条", Value = 1 },
        new() { Label = "3 条", Value = 3 },
        new() { Label = "5 条", Value = 5 },
        new() { Label = "8 条", Value = 8 },
        new() { Label = "10 条", Value = 10 }
    ];

    /// <summary>启动加载完设备后，有掉线设备就弹一条提示；点提示直接打开离线清单。</summary>
    [ObservableProperty] private bool _offlineReminderOnStart = AppSettingsStore.OfflineReminderOnStart;

    /// <summary>仅允许局域网传输直播和 SD 卡回看画面。</summary>
    [ObservableProperty] private bool _cameraLanOnly = AppSettingsStore.CameraLanOnly;

    /// <summary>
    /// 摄像头告警提示自己的消失方式：<see cref="AppSettingsStore.CameraAlertDismissFollow"/> 跟随全局 /
    /// <see cref="AppSettingsStore.DismissCustom"/> 自定义秒数 / 0 常驻 / &gt;0 秒数。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraAlertDismissCustom))]
    private int _cameraAlertDismiss = AppSettingsStore.CameraAlertDismiss;

    /// <summary>告警「自定义」档的秒数。</summary>
    [ObservableProperty] private int _cameraAlertDismissCustomSeconds = AppSettingsStore.CameraAlertDismissCustomSeconds;

    /// <summary>选的是「自定义」：只有这时才在行尾摆出秒数步进器。</summary>
    public bool IsCameraAlertDismissCustom => CameraAlertDismiss == AppSettingsStore.DismissCustom;

    /// <summary>摄像头告警消失方式下拉，独立于全局提示设置。</summary>
    public IReadOnlyList<OptionItem> CameraAlertDismissOptions { get; } =
    [
        new() { Label = "手动关闭", Value = 0 },
        new() { Label = "5 秒后消失", Value = 5 },
        new() { Label = "10 秒后消失", Value = 10 },
        new() { Label = "30 秒后消失", Value = 30 },
        new() { Label = "5 分钟后消失", Value = 300 },
        new() { Label = "自定义", Value = AppSettingsStore.DismissCustom },
        new() { Label = "跟随通用设置", Value = AppSettingsStore.CameraAlertDismissFollow }
    ];

    /// <summary>
    /// 哪些摄像头弹告警提示：逗号分隔的 did，空串 = 全部摄像头（新加的也自动算上），
    /// 「none」= 一台都不弹。写回格式由多选下拉统一给出。
    /// </summary>
    [ObservableProperty] private string _cameraAlertDids = AppSettingsStore.CameraAlertDids;

    /// <summary>
    /// 哪些事件类型弹告警提示：逗号分隔的中文类型标签，空串 = 全部已知类型，
    /// 「none」= 一类都不弹。写回格式由多选下拉统一给出。
    /// </summary>
    [ObservableProperty] private string _cameraAlertEventTypes = AppSettingsStore.CameraAlertEventTypes;

    /// <summary>设置页「告警事件类型」多选下拉的候选：与云端事件的中文归一同名。</summary>
    public IReadOnlyList<OptionItem> CameraAlertEventTypeOptions { get; } =
        CameraEventWatch.KnownAlertTypes
            .Select(t => new OptionItem { Label = t, Value = t })
            .ToList();

    /// <summary>摄像头告警多久查一次云端事件（秒），和设备状态刷新节奏互不影响。</summary>
    [ObservableProperty] private int _cameraAlertPollSeconds = AppSettingsStore.CameraAlertPollSeconds;

    /// <summary>前台有别的程序全屏（游戏、全屏视频）时不弹告警，免得打断；设置页「全屏时不提醒」直接绑这一项。</summary>
    [ObservableProperty] private bool _cameraAlertPauseFullscreen = AppSettingsStore.CameraAlertPauseFullscreen;

    /// <summary>告警弹出方式：0 = 右下角一张带截图的消息卡（默认）/ 1 = 直接弹实时画面小窗。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraAlertToast))]
    [NotifyPropertyChangedFor(nameof(IsCameraAlertWindow))]
    private int _cameraAlertView = AppSettingsStore.CameraAlertView;

    /// <summary>设置页「告警弹出方式」下拉：消息卡还是画面小窗。</summary>
    public IReadOnlyList<OptionItem> CameraAlertViewOptions { get; } =
    [
        new() { Label = "消息提示", Value = AppSettingsStore.CameraAlertViewToast },
        new() { Label = "视频小窗", Value = AppSettingsStore.CameraAlertViewWindow }
    ];

    /// <summary>选的是消息提示（消失方式和落点两档共用，这里只留作判断口）。</summary>
    public bool IsCameraAlertToast => CameraAlertView == AppSettingsStore.CameraAlertViewToast;

    /// <summary>选的是画面小窗：屏幕 / 角落 / 边距这几行只对这一档有意义。</summary>
    public bool IsCameraAlertWindow => !IsCameraAlertToast;

    /// <summary>告警小窗弹在哪块屏：-1 主屏，n = Screens.All[n]。</summary>
    [ObservableProperty] private int _cameraAlertScreen = AppSettingsStore.CameraAlertScreen;

    /// <summary>告警小窗贴哪个角：0 左上 / 1 右上 / 2 左下 / 3 右下。</summary>
    [ObservableProperty] private int _cameraAlertCorner = AppSettingsStore.CameraAlertCorner;

    /// <summary>告警小窗距所选角的内缩（DIP），水平 / 垂直分开调。</summary>
    [ObservableProperty] private double _cameraAlertOffsetX = AppSettingsStore.CameraAlertOffsetX;
    [ObservableProperty] private double _cameraAlertOffsetY = AppSettingsStore.CameraAlertOffsetY;

    /// <summary>设置页「小窗角落」下拉：四个角。</summary>
    public IReadOnlyList<OptionItem> CameraAlertCornerOptions { get; } =
    [
        new() { Label = "左上角", Value = 0 },
        new() { Label = "右上角", Value = 1 },
        new() { Label = "左下角", Value = 2 },
        new() { Label = "右下角", Value = 3 }
    ];

    /// <summary>设置页「小窗屏幕」候选：主屏 + 其余屏，设置页每次打开按当下显示器重建。</summary>
    public ObservableCollection<OptionItem> CameraAlertScreenOptions { get; } = new();

    /// <summary>按当前显示器重建「小窗屏幕」候选：插拔屏、改缩放后标签与数量都能跟上。</summary>
    public void ReloadCameraAlertScreens(IReadOnlyList<Avalonia.Platform.Screen> screens)
    {
        CameraAlertScreenOptions.Clear();
        var primary = screens.FirstOrDefault(s => s.IsPrimary);
        CameraAlertScreenOptions.Add(new OptionItem
        {
            Label = primary is null ? "主屏" : $"主屏（{primary.Bounds.Width}×{primary.Bounds.Height}）",
            Value = -1
        });
        for (var i = 0; i < screens.Count; i++)
        {
            var screen = screens[i];
            if (screen.IsPrimary) continue;
            CameraAlertScreenOptions.Add(new OptionItem
            {
                Label = $"屏幕 {i + 1}（{screen.Bounds.Width}×{screen.Bounds.Height}）",
                Value = i
            });
        }
    }

    /// <summary>摄像头告警检查间隔下拉：默认 5 秒，调快更及时、云端请求也更多。</summary>
    public IReadOnlyList<OptionItem> CameraAlertPollOptions { get; } =
    [
        new() { Label = "1 秒", Value = 1 },
        new() { Label = "5 秒", Value = 5 },
        new() { Label = "10 秒", Value = 10 },
        new() { Label = "15 秒", Value = 15 },
        new() { Label = "30 秒", Value = 30 },
        new() { Label = "60 秒", Value = 60 }
    ];

    /// <summary>打开摄像头抽屉时探测到的桥接状态，显示在「监控画面」卡片里。</summary>
    [ObservableProperty] private string _cameraBridgeHint = "";

    /// <summary>画面源不在本机时的安全提示；空字符串表示整行收起。</summary>
    [ObservableProperty] private string _cameraSecurityHint = "";

    /// <summary>「监控画面」里的设置引导默认收起：普通用户只看「打开画面」，配置一次后再也不用展开。</summary>
    [ObservableProperty] private bool _isCameraSetupExpanded;

    partial void OnGo2rtcBaseChanged(string value) => AppSettingsStore.SetGo2rtcBase(value);
    partial void OnCameraMuteOnOpenChanged(bool value) => AppSettingsStore.SetCameraMuteOnOpen(value);
    partial void OnCameraLanOnlyChanged(bool value)
    {
        AppSettingsStore.SetCameraLanOnly(value);
        MiHomeHub.Services.CameraMedia.CameraGo2Rtc.OnLanOnlyChanged(value);
        if (!value && CameraNotice?.CanOpenCameraSettings == true) CameraNotice = null;
    }
    partial void OnToastDismissSecondsChanged(int value) => AppSettingsStore.SetToastDismissSeconds(value);
    partial void OnToastDismissCustomSecondsChanged(int value) => AppSettingsStore.SetToastDismissCustomSeconds(value);
    partial void OnToastStackLimitChanged(int value)
    {
        AppSettingsStore.SetToastStackLimit(value);
        // 调小上限时，屏幕上多出来的旧提示当场收掉
        HotkeyToast.ApplyStackLimit();
    }
    partial void OnToastPauseFullscreenChanged(bool value) => AppSettingsStore.SetToastPauseFullscreen(value);
    partial void OnOfflineReminderOnStartChanged(bool value) => AppSettingsStore.SetOfflineReminderOnStart(value);
    partial void OnCameraAlertDismissChanged(int value) => AppSettingsStore.SetCameraAlertDismiss(value);
    partial void OnCameraAlertDismissCustomSecondsChanged(int value)
        => AppSettingsStore.SetCameraAlertDismissCustomSeconds(value);

    partial void OnCameraAlertDidsChanged(string value) => AppSettingsStore.SetCameraAlertDids(value);

    partial void OnCameraAlertEventTypesChanged(string value) => AppSettingsStore.SetCameraAlertEventTypes(value);

    partial void OnCameraAlertPollSecondsChanged(int value)
    {
        AppSettingsStore.SetCameraAlertPollSeconds(value);
        // 正在监听就当场换节拍，不用关掉再打开开关
        _cameraEventWatch?.SetPollSeconds(AppSettingsStore.CameraAlertPollSeconds);
    }
    partial void OnCameraAlertPauseFullscreenChanged(bool value)
        => AppSettingsStore.SetCameraAlertPauseFullscreen(value);
    partial void OnCameraAlertViewChanged(int value) => AppSettingsStore.SetCameraAlertView(value);

    partial void OnCameraAlertScreenChanged(int value)
    {
        AppSettingsStore.SetCameraAlertScreen(value);
        // 屏幕是消息卡和小窗共用的落点：两边在场的一起换
        ApplyAlertPlacement();
    }

    partial void OnCameraAlertCornerChanged(int value)
    {
        AppSettingsStore.SetCameraAlertCorner(value);
        ApplyAlertPlacement();
    }

    partial void OnCameraAlertOffsetXChanged(double value) => SaveCameraAlertOffset();

    partial void OnCameraAlertOffsetYChanged(double value) => SaveCameraAlertOffset();

    /// <summary>两个边距分开改，写回时按另一轴的当前值配成一对，避免互相覆盖。</summary>
    private void SaveCameraAlertOffset()
    {
        var x = double.IsFinite(CameraAlertOffsetX) ? (int)Math.Round(CameraAlertOffsetX) : 18;
        var y = double.IsFinite(CameraAlertOffsetY) ? (int)Math.Round(CameraAlertOffsetY) : 18;
        AppSettingsStore.SetCameraAlertOffset(x, y);
        // 边距是拖动步进器连续改的：每一下都让在场的提示卡和小窗跟着挪
        ApplyAlertPlacement();
    }

    /// <summary>改完落点设置：消息卡和视频小窗当场一起挪过去，不用等下一次提示。</summary>
    private static void ApplyAlertPlacement()
    {
        HotkeyToast.ApplyPlacement();
        CameraPlayerHost.ApplyAlertPlacement();
    }
    partial void OnCameraEventAlertsChanged(bool value)
    {
        AppSettingsStore.SetCameraEventAlerts(value);
        SyncCameraEventWatch();
        // 关掉告警提醒：屏幕上还挂着的告警小窗一起收掉，别让它留在别人的全屏画面上
        if (!value) CameraPlayerHost.CloseAlerts();
    }

    partial void OnCameraAlertSoundChanged(bool value) => AppSettingsStore.SetCameraAlertSound(value);
    partial void OnSensorAlertsChanged(bool value) => AppSettingsStore.SetSensorAlerts(value);
    partial void OnSensorAlertSoundChanged(bool value) => AppSettingsStore.SetSensorAlertSound(value);

    // ===== 自动化极客版：端口随设备类型走（独立网关 80，内置中枢的路由器 8086），只有 IP 需要确定 =====

    /// <summary>极客版网页用的地址（IP 或 IP:端口）；改动即按 did 写回 app.json，下次打开不用重填。</summary>
    [ObservableProperty] private string _hubGeekIp = "";

    /// <summary>极客版卡片的结果/提示文字（打开成功、扫描结果、登录码说明）。</summary>
    [ObservableProperty] private string _hubGeekHint = "";

    /// <summary>「登录码在哪看」三步引导默认收起，普通用户点一下才展开。</summary>
    [ObservableProperty] private bool _isHubGeekHelpExpanded;

    /// <summary>
    /// 这台设备要不要露出极客版卡片：独立中枢网关直接露；
    /// 路由器先探它 8086 端口上有没有极客版页面，探到才露（普通路由器不显示这块）。
    /// </summary>
    [ObservableProperty] private bool _isHubGeekAvailable;

    /// <summary>当前这台是「路由器内置的中枢」：端口、取登录码的路径都和独立网关不一样。</summary>
    [ObservableProperty] private bool _hubGeekOnRouter;

    partial void OnHubGeekOnRouterChanged(bool value)
    {
        OnPropertyChanged(nameof(HubGeekIntro));
        OnPropertyChanged(nameof(HubGeekPlaceholder));
        OnPropertyChanged(nameof(HubGeekPortTip));
        OnPropertyChanged(nameof(HubGeekHelpStep1));
        OnPropertyChanged(nameof(HubGeekHelpStep2));
    }

    /// <summary>卡片标题下那句说明。</summary>
    public string HubGeekIntro => HubGeekOnRouter
        ? "路由器内置的中枢，登录码在米家 App 现取。"
        : "网关自带的网页编辑器，登录码在米家 App 现取。";

    /// <summary>地址栏的占位样例：路由器要带端口。</summary>
    public string HubGeekPlaceholder => HubGeekOnRouter ? "192.168.31.1:8086" : "192.168.31.25";

    /// <summary>地址栏悬停提示：端口这类细节只在悬停时出现。</summary>
    public string HubGeekPortTip => HubGeekOnRouter
        ? "内置中枢的路由器走 8086 端口（80 是路由器后台），不用另装客户端"
        : "浏览器直接访问网关 80 端口（实时通道 8082），不用另装客户端";

    /// <summary>「登录码在哪看」第一步：进哪个页面取码。</summary>
    public string HubGeekHelpStep1 => HubGeekOnRouter
        ? "手机打开米家 App，进这台路由器的设备页 → 「设置」 → 最底下「中枢功能」。"
        : "手机打开米家 App，进这台网关的设备页 → 右上角「…」 → 中枢功能。";

    /// <summary>「登录码在哪看」第二步：那一栏里能看到什么。</summary>
    public string HubGeekHelpStep2 => HubGeekOnRouter
        ? "「自动化极客版」一栏显示 IP:8086 和 6 位登录码；过期了点「重新获取登录码」。"
        : "「自动化极客版」一栏显示 IP 和 6 位登录码；过期了点「重新获取登录码」。";

    /// <summary>可点击的极客版地址：http://IP（80 端口浏览器默认，不显示端口更干净）。</summary>
    public string HubGeekAddress => HubGeek.BuildUrl(HubGeekIp);

    /// <summary>抽屉换设备时正在装载地址：这期间的回填不写盘，免得先清空把上次记下的地址抹掉。</summary>
    private bool _hubGeekLoading;

    partial void OnHubGeekIpChanged(string value)
    {
        OnPropertyChanged(nameof(HubGeekAddress));
        // 卡片露着的这台才值得记：装载期与未露出时的回填都不写盘
        if (!_hubGeekLoading && IsHubGeekAvailable && DrawerDevice is { } d)
            AppSettingsStore.SetHubIp(d.Did, value);
    }

    // ── 更新（「关于」页）：检查 GitHub Release → 下载安装包 → 静默安装 ──
    [ObservableProperty] private string _updateStatusText = "检查更新可获取最新版本";
    [ObservableProperty] private string _updateNotes = "";
    /// <summary>测试通道提示：稳定通道下为空、整行收起，普通用户看不到这行。</summary>
    [ObservableProperty] private string _updateChannelHint = UpdateService.IsTestChannel
        ? "测试通道 · 只接收内部测试版本，验证完请删除 channel.txt 回到正式通道"
        : "";
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private bool _isUpdateBusy;
    /// <summary>详情弹窗正文状态行：刚查出新版本时正文与标题重复，收起；下载中或失败才显示。</summary>
    [ObservableProperty] private bool _showUpdateStatusBody;
    [ObservableProperty] private double _updateProgress;
    /// <summary>更新说明是否已展开（说明长了折叠显示，避免把卡片撑成一篇长文）。</summary>
    [ObservableProperty] private bool _isUpdateNotesExpanded;
    /// <summary>说明超过折叠行数：只有这种才给「展开全部」按钮。</summary>
    [ObservableProperty] private bool _hasLongUpdateNotes;
    /// <summary>短说明直接整段显示（没有折叠按钮）。</summary>
    [ObservableProperty] private bool _hasShortUpdateNotes;
    /// <summary>长说明处于折叠态（显示截断摘要）。</summary>
    [ObservableProperty] private bool _showUpdateNotesCollapsed;
    /// <summary>折叠按钮文案。</summary>
    [ObservableProperty] private string _updateNotesToggleText = "查看完整说明";
    /// <summary>强制更新时弹出不可跳过的更新框。</summary>
    [ObservableProperty] private bool _isForceUpdateOpen;

    // ── 标题栏更新提示条：检测到新版本时出现，可「查看详情」跳设置-关于，也能 X 掉（本会话不再出现） ──
    [ObservableProperty] private bool _isUpdateBannerVisible;
    [ObservableProperty] private string _updateBannerText = "";
    /// <summary>主窗口标题栏是否处于紧凑形态（只留图标）：由 MainWindow 按画布宽度切换。
    /// 家庭胶囊的状态点 / 下拉箭头和音乐胶囊的文字靠它一起收放。</summary>
    [ObservableProperty] private bool _titleBarCompact;
    /// <summary>「查看详情」打开的更新详情弹窗（普通模态：可以稍后再装）。</summary>
    [ObservableProperty] private bool _isUpdateDetailsOpen;
    [ObservableProperty] private string _updateDialogTitle = "";
    /// <summary>网盘兜底页（后台 disk_url / 清单 disk_url）；有值才显示「网盘下载」入口。</summary>
    [ObservableProperty] private string _updateDiskUrl = "";
    [ObservableProperty] private bool _hasUpdateDiskUrl;
    /// <summary>用户点过 X：本次运行不再自动弹回，重新检查出新版本也不打扰。</summary>
    private bool _updateBannerDismissed;

    /// <summary>卡片里折叠显示的说明（超过 <see cref="UpdateNotesPreviewLimit"/> 字就截断）。</summary>
    private const int UpdateNotesPreviewLimit = 180;
    [ObservableProperty] private string _updateNotesPreview = "";

    /// <summary>已发现的新版本清单（点「立即更新」时用）。</summary>
    private UpdateManifest? _pendingUpdate;

    // ── 匿名使用统计（Windows 安装默认开、macOS 首次运行默认开；只报事件，不报账号与设备名） ──
    [ObservableProperty] private bool _telemetryEnabled = TelemetryService.IsEnabled;
    // 状态与「不含隐私信息」并成一行，设置页只占两行（标题 + 这一行）
    [ObservableProperty] private string _telemetryHint = TelemetryService.StatusText + TelemetryPrivacySuffix;

    private const string TelemetryPrivacySuffix = " · 不含隐私信息";

    partial void OnTelemetryEnabledChanged(bool value)
    {
        TelemetryService.SetEnabled(value);
        TelemetryHint = TelemetryService.StatusText + TelemetryPrivacySuffix;
        Log(value ? "已开启匿名使用统计" : "已关闭匿名使用统计");
    }

    /// <summary>由 App 注入：真正退出进程（安装器需要先关掉自己才能替换 app 目录）。</summary>
    public Action? RequestExit { get; set; }

    /// <summary>由 App 注入：弹一条非模态托盘气泡（启动时发现新版本用）。</summary>
    public Action<string, string>? NotifyUser { get; set; }

    /// <summary>一次会话只弹一次气泡，避免自动检查重复刷新时反复打扰。</summary>
    private bool _startupUpdateNotified;

    /// <summary>双击桌面空白处显示 / 隐藏所有桌面分区卡片。</summary>
    [ObservableProperty] private bool _doubleClickDesktopToggles = AppSettingsStore.DoubleClickDesktopToggles;

    /// <summary>
    /// 桌面分区卡片「显示 / 隐藏」的全局快捷键组合。
    /// macOS 上用 Carbon 注册（免辅助功能权限）；Windows 上保留双击桌面的方式。
    /// </summary>
    [ObservableProperty] private string _desktopToggleHotkey = AppSettingsStore.DesktopToggleHotkey;

    /// <summary>
    /// 设置页里可选的快捷键组合（macOS 用 Carbon 注册，只需要系统级全局热键，不需要辅助功能权限）。
    /// 直接给 <see cref="OptionItem"/>：设置页和别处下拉共用同一个 OptionPicker。
    /// </summary>
    public IReadOnlyList<OptionItem> DesktopToggleHotkeyOptions { get; } = BuildDesktopToggleHotkeyOptions();

    /// <summary>候选组合锁死 4 个：够用，也免得下拉太长。</summary>
    private static readonly string[] DesktopToggleHotkeyPresets =
    {
        "Alt+Cmd+D",
        "Alt+Cmd+H",
        "Ctrl+Alt+D",
        "Ctrl+Alt+H"
    };

    private static IReadOnlyList<OptionItem> BuildDesktopToggleHotkeyOptions()
    {
        var list = DesktopToggleHotkeyPresets
            .Select(combo => new OptionItem { Label = combo, Value = combo })
            .ToList();

        // 旧版本存下的组合可能不在预设里：补进列表，别让下拉显示「选择」看不出现在用的是哪个
        var saved = AppSettingsStore.DesktopToggleHotkey;
        if (!string.IsNullOrWhiteSpace(saved) && !list.Any(o => Equals(o.Value, saved)))
            list.Add(new OptionItem { Label = saved, Value = saved });

        list.Add(new OptionItem { Label = "无快捷键", Value = "" });
        return list;
    }

    /// <summary>是否 macOS（桌面双击要辅助功能权限，macOS 上换成全局快捷键）。</summary>
    public bool IsMacOsPlatform => PlatformInfo.IsMacOS;

    /// <summary>桌面「双击隐藏组件」只在 Windows 上提供：macOS 换成 <see cref="DesktopToggleHotkey"/>。</summary>
    public bool SupportsDoubleClickDesktop => !PlatformInfo.IsMacOS;

    /// <summary>鼠标移入折叠的桌面分区时自动展开。</summary>
    [ObservableProperty] private bool _hoverExpand = AppSettingsStore.HoverExpandEnabled;

    /// <summary>设备列表隐藏墙壁开关 / 场景按键类设备（多键键位并回所属开关，不再单独出卡）。</summary>
    [ObservableProperty] private bool _hideSwitches = AppSettingsStore.HideSwitches;

    partial void OnHideSwitchesChanged(bool value)
    {
        AppSettingsStore.SetHideSwitches(value);
        RebuildVisibleDevices();
        RebuildRooms();
        ApplyFilter();
        RebuildHomeGroups();
        UpdateStats();
        RefreshSpeakers();
        Log(value ? "已隐藏开关类设备" : "已显示开关类设备");
    }

    /// <summary>设置页的全局档：多键开关默认拆不拆；单台在详情里选过就按那台自己的来。</summary>
    [ObservableProperty] private bool _splitSwitchKeys = AppSettingsStore.SplitSwitchKeys;

    /// <summary>
    /// 这台设备这次要不要按「一路一张卡」铺开：这台单独选过就看它自己的，没选过跟设置页的全局档。
    /// 详情里那颗按钮只写逐台的选择，不会改动别的开关。
    /// </summary>
    private bool IsSwitchSplit(MijiaDevice device) =>
        AppSettingsStore.GetSwitchSplit(device.Did) ?? SplitSwitchKeys;

    /// <summary>
    /// 这台开关现在是不是按「一路一张卡」铺开：用户选了拆，或这一台的键在米家分到了不同房间
    /// （没单独选过时自动按房间拆）。详情里的按钮文案、灯具归类面板都按这个口径判断。
    /// </summary>
    private bool IsSplitOnScreen(MijiaDevice device) =>
        IsSwitchSplit(device) ||
        (AppSettingsStore.GetSwitchSplit(device.Did) is null && SwitchSpansRooms(device));

    /// <summary>详情页那颗「全部按键独立」按钮的文案，按当前这台自己的状态切换。</summary>
    [JsonIgnore] public string SplitSwitchKeysActionText =>
        DrawerDevice is { } d && IsSplitOnScreen(d) ? "恢复整台卡片" : "全部按键独立";

    partial void OnSplitSwitchKeysChanged(bool value)
    {
        // 设置页这颗是「全部设备」：切一次就把逐台的单独选择清掉，不然点了像没反应
        AppSettingsStore.SetSplitSwitchKeys(value);
        OnPropertyChanged(nameof(SplitSwitchKeysActionText));
        RebuildVisibleDevices();
        ApplyFilter();
        RebuildRooms();
        RebuildHomeGroups();
        UpdateStats();
        // 刚切成独立模式时，详情里的「灯具归类」直接展开；不用再点一下标题
        if (value && DrawerDevice is { } drawer && CanSplitIntoChannelCards(drawer))
            IsDrawerLightMarkPanelOpen = true;
        Log(value ? "多键开关 / 家庭面板已拆成独立的按键卡片" : "多键开关 / 家庭面板已合并回一张设备卡");
    }

    /// <summary>详情页只切当前这一台，家里其它多键开关不动；要一次性全拆去设置页那个开关。</summary>
    [RelayCommand]
    private void ToggleSplitSwitchKeys()
    {
        if (DrawerDevice is not { } device || !CanSplitIntoChannelCards(device)) return;
        // 跨房间自动拆开的，也要能一键收回整张卡（记下逐台的 false，不再自动拆）
        var on = !IsSplitOnScreen(device);
        AppSettingsStore.SetSwitchSplit(device.Did, on);
        OnPropertyChanged(nameof(SplitSwitchKeysActionText));
        RebuildVisibleDevices();
        ApplyFilter();
        RebuildRooms();
        RebuildHomeGroups();
        UpdateStats();
        if (on) IsDrawerLightMarkPanelOpen = true;
        Log(on ? $"{device.Name} 已按每一路拆成独立卡片" : $"{device.Name} 已合并回一张设备卡");
    }

    /// <summary>设置弹窗当前 Tab：0 通用 / 1 设备 / 2 摄像头 / 3 外观 / 4 桌面组件 / 5 AI / 6 关于。</summary>
    [ObservableProperty] private int _settingsTab;

/// <summary>第三方、3D Home 与 AI 小爱管家等开发入口是否可见：入口总开关关闭时一律不展示，打开时按开发模式显隐。</summary>
    [JsonIgnore]
    public bool DeveloperEntriesVisible => DeveloperFeatures.Visible;

    /// <summary>设置页签在可见分栏里的位置：入口隐藏时只隐藏「AI」一栏，「关于」前移一格。</summary>
    [JsonIgnore]
    public int SettingsTabVisualIndex => !DeveloperEntriesVisible && SettingsTab > 5 ? 5 : SettingsTab;

    partial void OnSettingsTabChanged(int value) => OnPropertyChanged(nameof(SettingsTabVisualIndex));

    /// <summary>开发模式：关于页版本号连点 5 次开启，开启后才显示第三方、3D Home 与 AI 小爱管家等入口。</summary>
    [ObservableProperty] private bool _developerMode = AppSettingsStore.DeveloperModeEntryEnabled && AppSettingsStore.DeveloperMode;

    partial void OnDeveloperModeChanged(bool value)
    {
        AppSettingsStore.SetDeveloperMode(value);
        // 关掉开发模式时如果正停在隐藏的「AI」页，退回「关于」
        if (!value && SettingsTab == 5 && !DeveloperEntriesVisible) SettingsTab = 6;
        // 正停在开发者专属的「第三方」导航页时退回首页
        if (!value && SelectedNavIndex == 4 && !DeveloperEntriesVisible) SelectedNavIndex = 0;
        if (!value) AiChatHost.Close();
        ApplyDeveloperFeaturesVisibility(value);
        OnPropertyChanged(nameof(DeveloperEntriesVisible));
        OnPropertyChanged(nameof(SettingsTabVisualIndex));
        OnPropertyChanged(nameof(VoiceMicVisible));
        Log(value ? "已开启开发模式" : "已关闭开发模式");
        HotkeyToast.Show(
            "开发模式",
            value ? "已显示开发中的新功能入口" : "已隐藏开发中的新功能入口",
            value ? HotkeyToastKind.On : HotkeyToastKind.Off);
    }

    /// <summary>AI 分栏内的二级页：0 对话模型（含控制权限）/ 1 绘画模型 / 2 语音识别。内容多，不铺成一长条。</summary>
    [ObservableProperty] private int _aiSettingsSection;

    /// <summary>写注册表失败回滚开关时置位，避免回滚本身又触发一次写入。</summary>
    private bool _revertingAutoStart;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _onlineCount;

    /// <summary>
    /// 「总设备」卡：真实设备数。在线卡的 TotalCount 走的是上屏清单，灯组只算一台；
    /// 这里把灯组按组内单灯逐台计数，组本身和拆键虚拟行都不算设备。
    /// </summary>
    [ObservableProperty] private int _totalDeviceCount;

    [ObservableProperty] private int _lightOnCount;
    [ObservableProperty] private string _lightTotalText = "";
    [ObservableProperty] private int _curtainOnCount;
    [ObservableProperty] private string _curtainTotalText = "";
    [ObservableProperty] private int _acOnCount;
    [ObservableProperty] private string _acTotalText = "";
    /// <summary>监控卡：在线台数 / 总台数。一台摄像头都没识别到时不铺这张卡（见 <see cref="HasCameras"/>）。</summary>
    [ObservableProperty] private int _cameraOnlineCount;
    [ObservableProperty] private string _cameraTotalText = "";
    [ObservableProperty] private bool _hasCameras;
    /// <summary>类型卡的铺卡开关：全屋一台都没有这一类设备时整张不铺，别让家里没窗帘还挂一张 0/0 的空卡。</summary>
    [ObservableProperty] private bool _hasLights;
    [ObservableProperty] private bool _hasCurtains;
    [ObservableProperty] private bool _hasAcs;
    [ObservableProperty] private int _offlineCount;
    [ObservableProperty] private bool _hasOffline;

    /// <summary>
    /// 统计卡弹窗的口径：设备类型卡各自列本类型设备，在线卡列掉线设备。
    /// 四张类型卡共用同一个弹窗视图，只有标题、量词和过滤条件不同。
    /// </summary>
    public enum StatListKind
    {
        Lights,
        Curtains,
        Ac,
        Cameras,
        Offline,
    }

    private StatListKind _statListKind = StatListKind.Lights;

    /// <summary>统计卡弹窗当前列出的设备（按 <see cref="_statListKind"/> 过滤，弹窗开着时随轮询同步）。</summary>
    public ObservableCollection<MijiaDevice> StatDevices { get; } = new();

    /// <summary>清单分成两段：上面已打开、下面未打开（离线 / 监控没有再分段的意义，全落第一段且不出小标题）。</summary>
    public ObservableCollection<MijiaDevice> StatOnDevices { get; } = new();

    /// <summary>见 <see cref="StatOnDevices"/>：未打开的那一段。</summary>
    public ObservableCollection<MijiaDevice> StatOffDevices { get; } = new();

    [ObservableProperty] private string _statOnHeader = "";
    [ObservableProperty] private string _statOffHeader = "";
    [ObservableProperty] private bool _showStatOnHeader;
    [ObservableProperty] private bool _showStatOffHeader;
    [ObservableProperty] private bool _hasStatOnDevices;
    [ObservableProperty] private bool _hasStatOffDevices;

    /// <summary>弹窗顶部的房间页签：「全部」+ 这份清单里真有设备的房间，顺序与侧栏一致。</summary>
    public ObservableCollection<StatRoomTab> StatRoomTabs { get; } = new();

    /// <summary>只有「全部」一个页签时不铺那一条：没有可切的目标，留着只占高度。</summary>
    [ObservableProperty] private bool _hasStatRoomTabs;

    /// <summary>弹窗内当前停在哪间房（「全部」= 不分房间）；每次打开都从「全部」开始。</summary>
    private string _statRoom = "全部";

    /// <summary>
    /// 当前这层详情是从统计卡清单里点开的：关它只退回到清单那一层，
    /// 不能顺手把清单也一起收掉（抽屉的关闭钮 / 遮罩 / Esc 走的都是同一个 CloseOverlays）。
    /// </summary>
    private bool _drawerFromStatList;

    [ObservableProperty] private bool _hasStatDevices;
    [ObservableProperty] private bool _isStatListOpen;
    [ObservableProperty] private string _statListTitle = "";

    /// <summary>清单为空时置 null：DialogPopup 的副标题按非 null 判定显示，空串会留一条空白行。</summary>
    [ObservableProperty] private string? _statListSubtitle;

    /// <summary>清单为空时的正文提示（空列表只剩一行副标题会像没加载出来）。</summary>
    [ObservableProperty] private string _statListEmptyText = "";

    /// <summary>
    /// 类型卡（灯 / 窗帘 / 空调）才给批量全开 / 全关：离线与监控没有可下发的动作。
    /// 整块常驻，没得开 / 没得关时只把那一颗置灰，不整颗消失——按钮跳来跳去比灰着更难按。
    /// </summary>
    [ObservableProperty] private bool _showStatBatchActions;

    /// <summary>标题栏那对是全屋口径：不看当前页签，家里所有房间都算。</summary>
    [ObservableProperty] private bool _canTurnOnAllStatDevices;
    [ObservableProperty] private bool _canTurnOffAllStatDevices;
    [ObservableProperty] private string _turnOnAllStatTip = "";
    [ObservableProperty] private string _turnOffAllStatTip = "";

    /// <summary>页签下面那对是所选房间口径（「全部」时就是全屋），固定在清单上方不跟着滚。</summary>
    [ObservableProperty] private bool _canTurnOnStatRoom;
    [ObservableProperty] private bool _canTurnOffStatRoom;
    [ObservableProperty] private string _turnOnStatRoomTip = "";
    [ObservableProperty] private string _turnOffStatRoomTip = "";

    /// <summary>房间那对按钮跟着清单里第一段标题走：有「已打开」就挂它右边，否则挂「未打开」。</summary>
    [ObservableProperty] private bool _showStatBatchOnHeader;
    [ObservableProperty] private bool _showStatBatchOffHeader;

    /// <summary>弹窗当前这次铺出来的两份清单：全屋那份给标题栏，选中房间那份给页签下面那对。</summary>
    private List<MijiaDevice> _statAllDevices = new();
    private List<MijiaDevice> _statScopeDevices = new();
    [ObservableProperty] private int _roomCount;

    /// <summary>全屋还有灯亮着：侧栏「房间 · N」标题右边那枚小灯泡的开关（只表示"有房间亮着"，具体哪间看各行自己的灯）。</summary>
    [ObservableProperty] private bool _anyRoomLightOn;

    /// <summary>标题灯泡的悬停提示：列出还亮着灯的房间，按侧栏顺序排；一间都没亮时为 null（提示不弹）。</summary>
    [ObservableProperty] private string? _litRoomsTip;
    [ObservableProperty] private int _sceneCount;
    [ObservableProperty] private bool _hasDevices;
    [ObservableProperty] private bool _hasScenes;
    [ObservableProperty] private string _totalText = "";
    [ObservableProperty] private string _offlineText = "";

    [ObservableProperty] private string _greet = "";
    [ObservableProperty] private string _clockText = "--:--";
    [ObservableProperty] private string _dateText = "";

    [ObservableProperty] private string _bannerTitle = "全屋设备";
    [ObservableProperty] private string _bannerDesc = "统一管理家中所有智能设备";
    [ObservableProperty] private string _bannerIconKey = "house";

    /// <summary>当前房间的自定义图标；null 时横幅继续用 <see cref="BannerIconKey"/> 的默认画法。</summary>
    [ObservableProperty] private CustomIcon? _bannerCustomIcon;

    public bool BannerHasCustomIcon => BannerCustomIcon is not null;

    /// <summary>默认横幅图标的不透明度：有自定义图标时隐到 0。</summary>
    public double BannerDefaultIconOpacity => BannerCustomIcon is null ? 1 : 0;

    partial void OnBannerCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(BannerHasCustomIcon));
        OnPropertyChanged(nameof(BannerDefaultIconOpacity));
    }

    [ObservableProperty] private int _bannerTotal;
    [ObservableProperty] private int _bannerOn;
    [ObservableProperty] private int _bannerOffline;

    /// <summary>当前房间页（含「全部」）里还亮着的灯数；房间横幅上的数量与「一键全关」入口据此显示。</summary>
    [ObservableProperty] private int _bannerLightOn;

    /// <summary>当前房间页（含「全部」）里在线的灯总盏数；「一键全开」据此出现。</summary>
    [ObservableProperty] private int _bannerLightTotal;

    public bool HasBannerLightOn => BannerLightOn > 0;

    public bool HasBannerLights => BannerLightTotal > 0;

    public bool HasBannerLightOff => BannerLightTotal > BannerLightOn;

    public string BannerLightText => $"{BannerLightOn} 盏灯亮着";

    partial void OnBannerLightOnChanged(int value)
    {
        OnPropertyChanged(nameof(HasBannerLightOn));
        OnPropertyChanged(nameof(BannerLightText));
        OnPropertyChanged(nameof(HasBannerLightOff));
    }

    partial void OnBannerLightTotalChanged(int value)
    {
        OnPropertyChanged(nameof(HasBannerLights));
        OnPropertyChanged(nameof(HasBannerLightOff));
    }

    // ===== 环境概览：温湿度聚合 + 耗材提醒 =====

    /// <summary>概览明细里的逐设备读数（温度/湿度）。</summary>
    public ObservableCollection<EnvReadingItem> EnvReadings { get; } = new();

    /// <summary>全屋耗材项（滤芯/刷头 life-level），不足时排前面。</summary>
    public ObservableCollection<ConsumableItem> ConsumableItems { get; } = new();

    [ObservableProperty] private string _envTemperatureText = "—";
    [ObservableProperty] private string _envHumidityText = "—";
    /// <summary>明细大读数：数值与单位分开，单位用小字，避免「21℃」整串压在一起。</summary>
    [ObservableProperty] private string _envTemperatureValue = "—";
    [ObservableProperty] private string _envTemperatureUnit = "";
    [ObservableProperty] private string _envHumidityValue = "—";
    [ObservableProperty] private string _envHumidityUnit = "";
    /// <summary>明细里「逐设备读数」的右上角数量提示。</summary>
    [ObservableProperty] private string _envReadingsCountText = "";
    /// <summary>聚合读数的来源设备名，明细里提示「数据来自 …」。</summary>
    [ObservableProperty] private string _envSourceText = "";
    [ObservableProperty] private bool _hasEnvironment;
    [ObservableProperty] private bool _hasConsumables;
    [ObservableProperty] private bool _hasConsumableWarning;
    [ObservableProperty] private int _consumableLowCount;
    [ObservableProperty] private bool _isEnvDetailOpen;

    public string ConsumablePillText => HasConsumableWarning ? $"耗材不足 {ConsumableLowCount}" : "耗材正常";
    /// <summary>明细耗材卡右上角的状态语：正常说「全部正常」，不足时说「N 项余量偏低」。</summary>
    public string ConsumableStatusText => HasConsumableWarning ? $"{ConsumableLowCount} 项余量偏低" : "全部正常";
    public bool ShowEnvOverview => HasEnvironment || HasConsumables;

    partial void OnConsumableLowCountChanged(int value)
    {
        OnPropertyChanged(nameof(ConsumablePillText));
        OnPropertyChanged(nameof(ConsumableStatusText));
    }
    partial void OnHasEnvironmentChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEnvOverview));
        OnPropertyChanged(nameof(ShowEnvSkeleton));
    }
    partial void OnHasConsumablesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEnvOverview));
        OnPropertyChanged(nameof(ShowEnvSkeleton));
    }

    partial void OnHasConsumableWarningChanged(bool value)
    {
        OnPropertyChanged(nameof(ConsumablePillText));
        OnPropertyChanged(nameof(ConsumableStatusText));
        OnPropertyChanged(nameof(ShowEnvOverview));
        OnPropertyChanged(nameof(ShowEnvSkeleton));
    }

    // ===== 小爱音箱：默认音箱与语音指令 =====

    public ObservableCollection<RoomChip> Rooms { get; } = new();

    /// <summary>侧栏房间的自定义顺序（不含「全部」）：拖拽时即时更新，松手才写盘。</summary>
    private string[] _roomOrder = AppSettingsStore.RoomOrder;
    public ObservableCollection<HomeOption> HomeOptions { get; } = new();

    /// <summary>家庭列表有没有内容：退出登录后浮层里那段「家庭」整体收起，不留空标题。</summary>
    [ObservableProperty] private bool _hasHomeList;
    public ObservableCollection<MijiaDevice> Devices { get; } = new();

    /// <summary>用户单独隐藏的设备：不占房间宫格，统一折在列表最后的「已隐藏」区。</summary>
    public ObservableCollection<MijiaDevice> HiddenDevices { get; } = new();

    /// <summary>是否还有被隐藏的设备（没有时整块区域不出现）。</summary>
    [ObservableProperty] private bool _hasHiddenDevices;

    /// <summary>「已隐藏」区是否展开；默认收起，隐藏后仍能在末尾一键找回。</summary>
    [ObservableProperty] private bool _hiddenSectionExpanded;

    /// <summary>「已隐藏」标题：带上台数，收起时也能看出藏了几台。</summary>
    [ObservableProperty] private string _hiddenSectionText = "";

    /// <summary>折叠箭头的旋转角：收起时指向右（-90），展开时朝下（0）。</summary>
    public double HiddenSectionAngle => HiddenSectionExpanded ? 0 : -90;

    partial void OnHiddenSectionExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(HiddenSectionAngle));

    /// <summary>已移除的设备：在设置 → 设备 →「已移除设备」里列出，点「恢复」放回设备列表。</summary>
    public ObservableCollection<MijiaDevice> DeletedDevices { get; } = new();

    /// <summary>是否还有已删除的设备（没有时设置里只留一句空提示）。</summary>
    [ObservableProperty] private bool _hasDeletedDevices;

    /// <summary>已移除设备的台数说明：带上台数，一眼知道移除了几台。</summary>
    [ObservableProperty] private string _deletedDevicesHint = "暂无已移除设备";

    /// <summary>当前离线的设备：和「已隐藏」一样折在列表末尾的「离线」区，不占房间宫格。</summary>
    public ObservableCollection<MijiaDevice> OfflineDevices { get; } = new();

    /// <summary>是否有离线设备（没有时整块区域不出现）。</summary>
    [ObservableProperty] private bool _hasOfflineDevices;

    /// <summary>「离线」区是否展开；默认展开，掉线设备一眼可见，用户收起后才保持收起。</summary>
    [ObservableProperty] private bool _offlineSectionExpanded = true;

    /// <summary>「离线」标题：带上台数，收起时也能看出掉了几台。</summary>
    [ObservableProperty] private string _offlineSectionText = "";

    /// <summary>折叠箭头的旋转角：收起时指向右（-90），展开时朝下（0）。</summary>
    public double OfflineSectionAngle => OfflineSectionExpanded ? 0 : -90;

    partial void OnOfflineSectionExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(OfflineSectionAngle));

    /// <summary>点列表末尾的「离线」标题行：展开 ⇄ 收起。</summary>
    [RelayCommand]
    private void ToggleOfflineSection() => OfflineSectionExpanded = !OfflineSectionExpanded;

    public ObservableCollection<DeviceGroup> HomeGroups { get; } = new();

    /// <summary>用户手动收起的房间名：刷新设备重建分组时沿用，已收起的房间不会自己弹开。</summary>
    private readonly HashSet<string> _collapsedRooms = new(StringComparer.Ordinal);

    /// <summary>复用的临时集合：当前还有灯开着的房间名，供侧栏房间灯泡逐行比对（避免每拍新建 HashSet）。</summary>
    private readonly HashSet<string> _litRooms = new(StringComparer.Ordinal);

    /// <summary>复用的临时计数：房间名 → 开着的灯数，首页房间标题与「一键全关」按它显示。</summary>
    private readonly Dictionary<string, int> _litLightCounts = new(StringComparer.Ordinal);

    /// <summary>复用的临时计数：房间名 → 在线的灯总盏数，「一键全开」据此显示。</summary>
    private readonly Dictionary<string, int> _lightCounts = new(StringComparer.Ordinal);

    /// <summary>点首页房间标题行：展开 ⇄ 收起该房间的设备卡片。</summary>
    [RelayCommand]
    private void ToggleRoom(DeviceGroup? group)
    {
        if (group is null) return;
        group.IsExpanded = !group.IsExpanded;
        if (group.IsExpanded) _collapsedRooms.Remove(group.Name);
        else _collapsedRooms.Add(group.Name);
    }
    public ObservableCollection<SceneCardItem> SceneItems { get; } = new();

    /// <summary>首页「快捷场景」：在手动场景上按米家「显示在全屋页」过滤，显式关掉的只留在智能页。</summary>
    public IEnumerable<SceneCardItem> HomeSceneItems => SceneItems.Where(c => !c.HiddenFromHomeQuick);

    public bool HasHomeScenes => SceneItems.Any(c => !c.HiddenFromHomeQuick);

    /// <summary>
    /// 房间页的「场景」区：米家设置里「显示在房间页」勾了当前房间的手动场景。
    /// 「全部」时把勾过任一房间的都列出来；标题栏搜索同样按名称 / 别名筛。
    /// </summary>
    public IEnumerable<SceneCardItem> RoomSceneItems => SceneItems.Where(ShowsInSelectedRoom);

    public bool HasRoomScenes => RoomSceneItems.Any();

    /// <summary>当前房间是否把顶部场景区收起：只记本机，按家庭 + 房间分开。</summary>
    public bool RoomScenesHidden =>
        HasRoomScenes && SelectedHome is { } home &&
        AppSettingsStore.IsRoomScenesHidden(home.Id, _selectedRoom);

    /// <summary>房间顶部「场景」区是否展开：米家有要显示的场景，且这个房间没被收起。</summary>
    public bool ShowRoomScenes => HasRoomScenes && !RoomScenesHidden;

    /// <summary>收起 / 重新显示当前房间顶部的场景区。</summary>
    [RelayCommand]
    private void ToggleRoomScenesVisibility()
    {
        if (!HasRoomScenes || SelectedHome is not { } home) return;
        var hidden = !AppSettingsStore.IsRoomScenesHidden(home.Id, _selectedRoom);
        AppSettingsStore.SetRoomScenesHidden(home.Id, _selectedRoom, hidden);
        OnPropertyChanged(nameof(RoomScenesHidden));
        OnPropertyChanged(nameof(ShowRoomScenes));
    }

    private bool ShowsInSelectedRoom(SceneCardItem card)
    {
        if (card.IsAutomation || card.RoomIds.Count == 0) return false;
        var q = SearchText.Trim();
        if (q.Length > 0 && !MatchesScene(card, q)) return false;
        if (_selectedRoom == "全部") return true;
        var home = SelectedHome is { } sel ? _client?.FindHome(sel.Id) : null;
        var room = home?.Rooms.FirstOrDefault(r => string.Equals(r.Name, _selectedRoom, StringComparison.Ordinal));
        if (room is null || string.IsNullOrEmpty(room.Id)) return false;
        return card.RoomIds.Any(id => string.Equals(id, room.Id, StringComparison.Ordinal));
    }

    /// <summary>自动化（如果…就…）：和手动场景同一个接口返回，客户端按 IsAutomation 归类。</summary>
    public ObservableCollection<SceneCardItem> AutomationItems { get; } = new();

    /// <summary>
    /// 智能页展示用的场景集合：在完整列表上套标题栏搜索词（同实例，只筛不重建）。
    /// 首页快捷场景、桌面分区、选择器仍读完整列表，搜索不该影响它们。
    /// </summary>
    public ObservableCollection<SceneCardItem> SceneViewItems { get; } = new();

    /// <summary>智能页展示用的自动化集合，规则同 <see cref="SceneViewItems"/>。</summary>
    public ObservableCollection<SceneCardItem> AutomationViewItems { get; } = new();

    /// <summary>
    /// 自动化分段的上屏结构：按触发方式分组（按时间 / 按键·遥控 / 传感器 / 语音 / 其他），
    /// 组内启用在前，按时间组再按一天的时间轴排。空组不出现。
    /// </summary>
    public ObservableCollection<AutomationGroup> AutomationGroups { get; } = new();

    /// <summary>用户收起的自动化分组：刷新、搜索重建时沿用，不会自己弹开。</summary>
    private readonly HashSet<string> _collapsedAutomationGroups = new(StringComparer.Ordinal);

    /// <summary>自动化分段是否按房间分类（默认按触发方式）；切换后记住本机选择。</summary>
    [ObservableProperty] private bool _automationGroupByRoom = AppSettingsStore.AutomationGroupByRoom;

    public bool IsAutomationGroupByRoom => AutomationGroupByRoom;
    public bool IsAutomationGroupByKind => !AutomationGroupByRoom;

    /// <summary>场景 id → 触发方式、组内排序键与所属房间：场景列表换代时算一次，搜索只重排不重算。</summary>
    private readonly Dictionary<string, AutomationMeta> _automationMeta = new(StringComparer.Ordinal);

    private readonly record struct AutomationMeta(
        AutomationTriggerKind Kind, int TimeKey, string SortName, string Room);

    /// <summary>设备详情「智能场景」里的手动场景：会控制本设备的场景。</summary>
    public ObservableCollection<SceneCardItem> DrawerScenes { get; } = new();

    /// <summary>设备详情「智能场景」里的自动化：被本设备触发 / 会控制本设备的自动化。</summary>
    public ObservableCollection<SceneCardItem> DrawerAutomations { get; } = new();

    /// <summary>场景页分段：0 场景 / 1 自动化。</summary>
    [ObservableProperty] private int _sceneTab;

    /// <summary>设备 → 场景 反查表，随场景列表重建，抽屉打开时零网络开销。</summary>
    private readonly SceneIndexService _sceneIndex = new();

    /// <summary>最近一次拉到的场景全集（手动 + 自动化）。</summary>
    private List<MijiaScene> _scenes = new();

    /// <summary>场景索引是否已经拉过一次：桌面弹窗在没进过智能页时按需补拉。</summary>
    private bool _scenesLoadedOnce;

    public bool HasAutomations => AutomationItems.Count > 0;

    /// <summary>「智能场景」是否有关联项：场景与自动化任一命中。</summary>
    public bool HasDrawerScenes => DrawerScenes.Count + DrawerAutomations.Count > 0;
    public bool HasDrawerSceneGroup => DrawerScenes.Count > 0;
    public bool HasDrawerAutomationGroup => DrawerAutomations.Count > 0;

    /// <summary>标题右侧的构成概览：「2 个场景 · 3 个自动化」。</summary>
    public string DrawerSceneSummary =>
        $"{DrawerScenes.Count} 个场景 · {DrawerAutomations.Count} 个自动化";

    /// <summary>自动化分段空态：加载结束且一条都没有。</summary>
    public bool ShowAutomationEmpty => !SyncPending && !HasAutomations;

    /// <summary>分段标题上的计数。</summary>
    public string SceneCountText => $"{SceneItems.Count} 个场景";
    public string AutomationCountText => $"{AutomationItems.Count} 个自动化";

    /// <summary>切换场景页分段（参数来自 XAML，字符串化后解析）。</summary>
    [RelayCommand]
    private void SelectSceneTab(string? tab)
    {
        if (int.TryParse(tab, out var index)) SceneTab = index;
    }

    /// <summary>切换自动化分段的分类方式：按触发方式（kind）或按房间（room）。</summary>
    [RelayCommand]
    private void SelectAutomationGrouping(string? mode)
    {
        AutomationGroupByRoom = string.Equals(mode, "room", StringComparison.Ordinal);
    }

    partial void OnAutomationGroupByRoomChanged(bool value)
    {
        AppSettingsStore.SetAutomationGroupByRoom(value);
        OnPropertyChanged(nameof(IsAutomationGroupByRoom));
        OnPropertyChanged(nameof(IsAutomationGroupByKind));
        RebuildAutomationGroups();
    }

    /// <summary>点自动化分组的组头：展开 ⇄ 收起这一组。</summary>
    [RelayCommand]
    private void ToggleAutomationGroup(AutomationGroup? group)
    {
        if (group is null) return;
        group.IsCollapsed = !group.IsCollapsed;
        if (group.IsCollapsed) _collapsedAutomationGroups.Add(group.Key);
        else _collapsedAutomationGroups.Remove(group.Key);
    }

    // 分段选中态：用 bool 直给 XAML，省掉 IntEq 转换器的资源引用
    public bool IsSceneTabManual => SceneTab == 0;
    public bool IsSceneTabAutomation => SceneTab == 1;
    public bool IsSceneTabTimers => SceneTab == 2;
    public bool IsSceneTabLinkage => SceneTab == 3;

    /// <summary>智能页副标题：定时 / 联动分段说的是本机执行，不再提同步自米家。</summary>
    public string ScenePageSubtitle => IsSceneTabLinkage
        ? "本地联动：设备状态满足条件时由本机直接执行，需保持本软件运行"
        : IsSceneTabTimers
            ? "本机定时：到点自动下发设备状态，需保持本软件运行"
            : "场景与自动化同步自米家；执行在卡片右上角，右键卡片可换图标";

    partial void OnSceneTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsSceneTabManual));
        OnPropertyChanged(nameof(IsSceneTabAutomation));
        OnPropertyChanged(nameof(IsSceneTabTimers));
        OnPropertyChanged(nameof(IsSceneTabLinkage));
        OnPropertyChanged(nameof(ScenePageSubtitle));
    }

    /// <summary>
    /// 开屏这一轮同步是否仍在进行。<see cref="IsLoading"/> 只覆盖设备+场景+首拍开关状态，
    /// 温湿度/耗材要等后台规格解析完再读一次，所以等待期用这个标志兜住，否则那段只有空白没有骨架。
    /// </summary>
    public bool IsInitialSync { get; private set; }

    /// <summary>
    /// 本次运行的第一轮同步是否还没结束。桌面数据卡只认这一档：
    /// 开屏先把上次就在的卡铺成骨架，等读数到货再换内容；之后手动刷新 / 切家庭不再把卡打回骨架。
    /// </summary>
    public bool IsBootSyncing { get; private set; }

    /// <summary>本次运行是否已经跑完过一轮开屏同步：第二轮的 Begin 不会再点亮 <see cref="IsBootSyncing"/>。</summary>
    private bool _bootSyncDone;

    /// <summary>开屏/切家庭这一轮开始：骨架等待期开启（含后台规格解析）。</summary>
    private void BeginInitialSync()
    {
        if (IsInitialSync) return;
        IsInitialSync = true;
        if (!_bootSyncDone) IsBootSyncing = true;
        RaiseSyncState();
    }

    /// <summary>开屏同步收尾：置位后通知所有骨架派生态（只有 UI 线程会调用）。</summary>
    private void FinishInitialSync()
    {
        if (!IsInitialSync) return;
        IsInitialSync = false;
        _bootSyncDone = true;
        IsBootSyncing = false;
        RaiseSyncState();
    }

    private void RaiseSyncState()
    {
        OnPropertyChanged(nameof(SyncPending));
        OnPropertyChanged(nameof(IsBootSyncing));
        OnPropertyChanged(nameof(TrayMediaSlot));
        OnPropertyChanged(nameof(TraySpeakerPending));
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowSceneSkeleton));
        OnPropertyChanged(nameof(ShowQuickScenes));
        OnPropertyChanged(nameof(ShowEnvSkeleton));
        UpdateSkeletonShine();
        RaiseTrendRowFlags();
        OnPropertyChanged(nameof(ShowEmptyHint));
        OnPropertyChanged(nameof(ShowHomeEmpty));
        OnPropertyChanged(nameof(ShowSceneEmpty));
        OnPropertyChanged(nameof(ShowSceneNoMatch));
        OnPropertyChanged(nameof(ShowAutomationNoMatch));
    }

    /// <summary>开屏同步仍在等待数据（含后台的规格解析与温湿度/耗材读数）。</summary>
    public bool SyncPending => IsLoading || IsInitialSync;

    /// <summary>首次拉取期间的骨架格数量，只用来给 ItemsControl 供位。</summary>
    /// <remarks>槽位必须是非 null 项：Avalonia 的 ItemsControl 对 null 项不套 DataTemplate，骨架会整片空白。</remarks>
    public IReadOnlyList<string> SkeletonSlots { get; } =
        Enumerable.Range(0, 10).Select(i => i.ToString()).ToArray();

    /// <summary>
    /// 概览统计卡的骨架槽位：常规五张（在线/总设备/灯光/窗帘/空调）。
    /// 监控卡要等设备清单回来、认出摄像头才追加，冷启动骨架按五张铺就行。
    /// </summary>
    public IReadOnlyList<string> StatSkeletonSlots { get; } =
        Enumerable.Range(0, 5).Select(i => i.ToString()).ToArray();

    /// <summary>环境胶囊的骨架槽位：温度/湿度/耗材三枚。</summary>
    public IReadOnlyList<string> EnvSkeletonSlots { get; } =
        Enumerable.Range(0, 3).Select(i => i.ToString()).ToArray();

    /// <summary>列表还空着时铺骨架；已有设备只是刷新状态，不动内容。</summary>
    public bool ShowSkeleton => SyncPending && TotalCount == 0;

    /// <summary>还在首拉且环境读数没到货时铺胶囊占位；读数到了立刻换真胶囊。</summary>
    public bool ShowEnvSkeleton => SyncPending && !ShowEnvOverview;

    /// <summary>场景首次拉取期间铺骨架；已有场景只是刷新时不动内容。</summary>
    public bool ShowSceneSkeleton => SyncPending && !HasScenes;

    /// <summary>首页快捷场景区是否出现：有场景，或场景还在首次拉取中。</summary>
    public bool ShowQuickScenes => HasScenes || ShowSceneSkeleton;

    /// <summary>
    /// 骨架上的转圈动画是否开跑。开屏最初几百毫秒界面正忙着首屏布局与登录态/设备回填，
    /// 十几条无限动画（每张骨架一条）一起上屏等于让合成器按满帧重绘整棵树，
    /// 越忙越转、越转越卡。这里延后 <see cref="SkeletonShineDelayMs"/> 再开：
    /// 骨架先静静摆着占位，等第一波加载压力过去再让转圈跑起来。
    /// </summary>
    public bool SkeletonShine { get; private set; }

    private const int SkeletonShineDelayMs = 700;
    private DispatcherTimer? _skeletonShineTimer;

    /// <summary>SyncPending 翻转时同步转圈状态：开始时延后开，结束时立刻停。</summary>
    private void UpdateSkeletonShine()
    {
        if (!SyncPending)
        {
            _skeletonShineTimer?.Stop();
            _skeletonShineTimer = null;
            if (!SkeletonShine) return;
            SkeletonShine = false;
            OnPropertyChanged(nameof(SkeletonShine));
            return;
        }
        if (SkeletonShine || _skeletonShineTimer is not null) return;
        _skeletonShineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SkeletonShineDelayMs) };
        _skeletonShineTimer.Tick += (_, _) =>
        {
            _skeletonShineTimer?.Stop();
            _skeletonShineTimer = null;
            if (!SyncPending || SkeletonShine) return;
            SkeletonShine = true;
            OnPropertyChanged(nameof(SkeletonShine));
        };
        _skeletonShineTimer.Start();
    }

    /// <summary>空房间提示要等加载结束再判定，否则骨架期间就冒出来。</summary>
    public bool ShowEmptyHint => !SyncPending && !HasDevices;

    /// <summary>首页空态：加载结束、既没有设备也没有场景时，整块换成空提示。</summary>
    public bool ShowHomeEmpty => !SyncPending && TotalCount == 0 && !HasScenes && !HasAutomations;

    /// <summary>场景页空态：加载结束后既没有手动场景也没有自动化。</summary>
    public bool ShowSceneEmpty => !SyncPending && !HasScenes && !HasAutomations;

    /// <summary>智能页筛选空态：确实有条目，但当前关键词一条也没命中（跟「一条都没有」分开说）。</summary>
    public bool ShowSceneNoMatch => !SyncPending && SceneViewItems.Count == 0 && SceneItems.Count > 0;
    public bool ShowAutomationNoMatch => !SyncPending && AutomationViewItems.Count == 0 && AutomationItems.Count > 0;

    /// <summary>标题栏搜索框水印：明说这一页搜的是什么，搜索跟着当前页走。</summary>
    public string SearchWatermark => SelectedNavIndex switch
    {
        2 => "搜索场景、自动化、定时…",
        3 => "搜索已绑定的快捷键…",
        4 => "搜索第三方设备…",
        _ => "搜索设备、房间…",
    };

    /// <summary>快捷键页没有标题栏可筛的列表，搜索胶囊整体收起。</summary>
    public bool ShowSearchBox => SelectedNavIndex != 3;

    /// <summary>搜索框里有内容：标题栏右端显示一键清空钮。</summary>
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);

    /// <summary>设置里的主题下拉：深色 / 浅色 / 毛玻璃（不支持毛玻璃的系统只给前两档），默认深色。</summary>
    public IReadOnlyList<OptionItem> ThemeOptions { get; } = BuildThemeOptions();

    private static IReadOnlyList<OptionItem> BuildThemeOptions()
    {
        var list = new List<OptionItem>
        {
            new() { Label = "深色", Value = ThemeMode.Dark },
            new() { Label = "浅色", Value = ThemeMode.Light },
        };
        if (GlassBrushScope.IsSupported)
            list.Add(new OptionItem { Label = "毛玻璃", Value = ThemeMode.Glass });
        return list;
    }

    public IReadOnlyList<OptionItem> IconOptions { get; } =
    [
        new() { Label = "多色图标", Value = true },
        new() { Label = "细线描边", Value = false }
    ];

    /// <summary>设置里的状态刷新节奏：列表与详情共用这一拍。太快对云端是无谓压力，太慢界面不跟手。</summary>
    public IReadOnlyList<OptionItem> PollIntervalOptions { get; } =
    [
        new() { Label = "5 秒", Value = "5" },
        new() { Label = "10 秒", Value = "10" },
        new() { Label = "15 秒", Value = "15" },
        new() { Label = "30 秒", Value = "30" },
        new() { Label = "60 秒", Value = "60" }
    ];

    [ObservableProperty] private string _selectedPollInterval = AppSettingsStore.PollIntervalSeconds.ToString();

    /// <summary>后台降频节奏：只在主窗口收起、桌面组件还开着时生效。</summary>
    public IReadOnlyList<OptionItem> BackgroundPollIntervalOptions { get; } =
    [
        new() { Label = "30 秒", Value = "30" },
        new() { Label = "1 分钟", Value = "60" },
        new() { Label = "2 分钟", Value = "120" },
        new() { Label = "5 分钟", Value = "300" }
    ];

    [ObservableProperty] private string _selectedBackgroundPollInterval =
        AppSettingsStore.BackgroundPollIntervalSeconds.ToString();

    partial void OnSelectedPollIntervalChanged(string value)
    {
        if (!int.TryParse(value, out var seconds)) return;
        AppSettingsStore.SetPollIntervalSeconds(seconds);
        ApplyPollCadence();
        Log($"状态刷新间隔改为 {PollSeconds} 秒");
    }

    partial void OnSelectedBackgroundPollIntervalChanged(string value)
    {
        if (!int.TryParse(value, out var seconds)) return;
        AppSettingsStore.SetBackgroundPollIntervalSeconds(seconds);
        ApplyPollCadence();
        Log($"后台刷新间隔改为 {BackgroundPollSeconds} 秒");
    }

    /// <summary>改完节奏当场生效：不在快节拍窗口里就直接重设定时器，并补一拍让新节奏立刻可见。</summary>
    private void ApplyPollCadence()
    {
        if (_pollTimer is null || _fastPollUntil > Environment.TickCount64) return;
        var target = TimeSpan.FromSeconds(_backgroundPolling ? BackgroundPollSeconds : PollSeconds);
        if (_pollTimer.Interval == target) return;
        _pollTimer.Interval = target;
        if (_pollTimer.IsEnabled) _ = PollTickAsync();
    }

    /// <summary>主色调：预设几支常用色 + 调色盘自定义，强调色与配套辅助色整套跟着换。</summary>
    public AccentVm Accent { get; } = new();

    /// <summary>主窗口外观：边框色 / 透明度，毛玻璃模式下另有背景色 / 透明度。</summary>
    public WindowChromeVm WindowChrome { get; } = new();

    /// <summary>AI 服务配置：服务商预设 + 接口地址 / 密钥 / 模型，后续 AI 功能统一读这一份。</summary>
    public AiSettingsVm Ai { get; } = new();

    /// <summary>设置 → 语音：豆包流式识别的凭证，与两处麦克风共用一份配置。</summary>
    public SpeechSettingsVm Speech { get; } = new();

    /// <summary>换城市弹窗里的天气数据源：自填的和风天气 API Key / Host，留空继续用 Open-Meteo。</summary>
    public WeatherSettingsVm WeatherSettings { get; } = new();

    public MainViewModel()
    {
        var ctorSw = Stopwatch.StartNew();
        RuntimeDiagnostics.Phase("vm.auth");
        // 桌面组件外观 VM 也管着「排列规则」：挂上主窗口日志，改完能在日志面板里看到
        DesktopAppearance.Log = Log;
        DesktopAppearance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DesktopAppearanceVm.DesktopDetailMode))
                OnPropertyChanged(nameof(CardDetailsAlways));
        };
        Accent.Log = Log;
        WindowChrome.Log = Log;
        Ai.Log = Log;
        Ptz.Log = Log;
        Zoom.Log = Log;
        // 第三方设备回读在线位翻转时把卡片挪进 / 挪出离线区（在线位在轮询线程里改）
        ThirdPartyHub.Instance.ProjectionOnlineChanged += OnThirdPartyProjectionOnlineChanged;
        ThirdPartyHub.Instance.RoborockAuthChanged += OnRoborockAuthChanged;
        // 空气小卡的来源下拉：用户选了一台就写回配置（程序内回填不触发）
        foreach (var item in AirCardItems) item.PropertyChanged += OnAirCardItemChanged;
        SceneItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HomeSceneItems));
            OnPropertyChanged(nameof(HasHomeScenes));
            OnPropertyChanged(nameof(RoomSceneItems));
            OnPropertyChanged(nameof(HasRoomScenes));
            OnPropertyChanged(nameof(RoomScenesHidden));
            OnPropertyChanged(nameof(ShowRoomScenes));
        };
        _auth = MijiaAuth.LoadOrEmpty();
        // 画面源、云回看等共用组件统一使用这份内存会话，临时登录或未落盘的凭证也能用
        MijiaAuth.SetLive(_auth);
        // 先把本机记住的账号铺进家庭浮层，再决定要不要自动登录
        ReloadAccounts();
        if (_auth.HasValidAuth())
        {
            IsLoggedIn = true;
            StatusText = "已登录";
            // 单账号版本升级上来的：把手上这份登录顺手记进账号列表
            RememberCurrentAccount();
            _ = InitClientAsync();
        }
        else if (_auth.CanQuickLogin())
        {
            // 存过 passToken：启动直接静默换新 serviceToken，不必每次重新扫码
            _ = AutoLoginAsync();
        }
        else
        {
            // 面板一打开就自动取码（见 OnIsLoginOpenChanged）
            IsLoginOpen = true;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => TickClock();
        timer.Start();
        TickClock();

        // 首页天气胶囊：默认北京，读上次换过的城市，先拉一次再按时刷新（不阻塞首屏）
        RuntimeDiagnostics.Phase("vm.weather");
        InitWeather();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(PollSeconds) };
        _pollTimer.Tick += (_, _) => _ = PollTickAsync();
        _pollTimer.Start();

        // 曲目信息：播放中 6 秒一拍，暂停/空闲也照这个节奏轻量刷新；进度条单独每秒走。
        _mediaTrackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _mediaTrackTimer.Tick += (_, _) => _ = PollMediaTrackAsync(false);
        _mediaProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _mediaProgressTimer.Tick += (_, _) => TickMediaProgress();
        MediaTrack.PropertyChanged += OnMediaTrackChanged;
        RestartMediaTrackPolling();

        // 全局快捷键：装载 hotkeys.json、安装键盘钩子（窗口收起进托盘也常驻）
        RuntimeDiagnostics.Phase("vm.hotkeys");
        InitHotkeys();

        // 本机定时任务：装载 timers.json 并启动每秒调度（进程退出即停，界面有明示）
        RuntimeDiagnostics.Phase("vm.timers");
        InitTimers();
        // 消息中心：订阅告警消息盒子，标题栏 / 托盘红点与列表跟着刷新
        InitAlertInbox();
        // 水电燃气账单：装载账号与缓存快照，首次刷新由设置页按钮或用户手动触发
        RuntimeDiagnostics.Phase("vm.utilities");
        InitFeatureDots();
        InitUtilities();
        RuntimeDiagnostics.Phase("vm.idle");

        // 房间 / 场景自定义图标换过：只刷新对应那一枚，不重建整个列表
        CustomIconStore.Changed += OnCustomIconChanged;

        // 启动后无感检查更新：24 小时内查过就跳过联网；缓存里的「有更新」由
        // NotifyCachedUpdate 在托盘就绪后补提示（构造函数里 NotifyUser 还没注入）。
        if (UpdateService.ShouldAutoCheck()) _ = AutoCheckUpdateAsync();

        if (ctorSw.ElapsedMilliseconds > 150)
            RuntimeDiagnostics.Note($"vm ctor {ctorSw.ElapsedMilliseconds}ms");

        // 账号级功能（快捷键 / 定时联动 / 桌面组件 / 3D Home）已按启动时的登录账号装载完，
        // 之后登录、切号、退出统一走 ReloadAccountScopedFeatures 刷新
        _accountFeaturesReady = true;
    }

    /// <summary>
    /// 状态轮询降级（窗口最小化/收托盘时调用）。
    /// 桌面上还开着组件分区时不能停——否则组件上的开关/读数会定格；这种情形改为降频到
    /// <see cref="BackgroundPollSeconds"/> 秒继续刷。桌面上没有组件才真正停掉，减少后台网络与分配。
    /// </summary>
    public void PausePolling()
    {
        if (_pollTimer is null) return;
        _fastPollUntil = 0;
        if (DesktopHost.Enabled && DesktopHost.GroupCount > 0)
        {
            _pollTimer.Interval = TimeSpan.FromSeconds(BackgroundPollSeconds);
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
            if (!_backgroundPolling) Log($"主窗口已收起，桌面组件仍在桌面上：状态轮询降频到 {BackgroundPollSeconds} 秒");
            _backgroundPolling = true;
            if (!DesktopMediaZone)
            {
                _mediaTrackTimer?.Stop();
                _mediaProgressTimer?.Stop();
            }
            return;
        }
        _backgroundPolling = false;
        _pollTimer.Stop();
        _mediaTrackTimer?.Stop();
        _mediaProgressTimer?.Stop();
    }

    /// <summary>硬停轮询（退出登录等场景）：不看桌面组件，直接停。</summary>
    public void StopPolling()
    {
        _backgroundPolling = false;
        _fastPollUntil = 0;
        _pollTimer?.Stop();
        _mediaTrackTimer?.Stop();
        _mediaProgressTimer?.Stop();
    }

    /// <summary>
    /// 桌面分区增减后回调：后台降频正在跑，但桌面上已经一块分区都不剩时，
    /// 没必要继续每 30 秒唤醒一次，直接停掉。
    /// </summary>
    public void RecheckBackgroundPolling()
    {
        if (!_backgroundPolling) return;
        if (DesktopHost.Enabled && DesktopHost.GroupCount > 0) return;
        _backgroundPolling = false;
        _pollTimer?.Stop();
        _mediaTrackTimer?.Stop();
        _mediaProgressTimer?.Stop();
    }

    /// <summary>恢复状态轮询（窗口从托盘/最小化恢复时调用）。</summary>
    public void ResumePolling()
    {
        if (_pollTimer is null) return;
        // 后台降频期间可能已改成 30 秒，回前台要还原成正常节奏
        _backgroundPolling = false;
        _fastPollUntil = 0;
        _pollTimer.Interval = TimeSpan.FromSeconds(PollSeconds);
        if (!_pollTimer.IsEnabled) _pollTimer.Start();
        // 后台期间手机端可能改过启停，回到前台立刻对齐一次
        _ = SyncSceneEnableStatesAsync(force: true);
        RestartMediaTrackPolling();
    }

    /// <summary>轮询一拍：在途请求未回时直接跳过，避免网络抖动时请求叠加。</summary>
    private async Task PollTickAsync()
    {
        if (_client == null || !IsLoggedIn || _polling) return;
        _polling = true;
        try
        {
            _pollTick++;
            await RefreshStatesAsync(includeMetrics: _pollTick % 4 == 1);
            // 在线位跟着状态一起对齐：设备列表只在启动 / 手动刷新时拉过，
            // 蓝牙设备被网关重新连上后 isOnline 会一直停在旧值，界面就永远显示离线
            await RefreshOnlineFlagsAsync();
            // 事件型传感器自带 20 秒节流：每拍都问，实际查询频率由节流决定，
            // 设成 60 秒也不会让「有人 / 无人」慢到两分钟
            await PollSensorEventsAsync();
            // 智能页/抽屉在前台时顺带对齐自动化启停态（最小间隔 30s，内部节流）
            if (IsSceneSurfaceActive) await SyncSceneEnableStatesAsync(force: false);
HomeWatchTick();
            // 第三方设备按 5 分钟节流重扫：补掉线设备、纠正换过的 IP
            _ = LoadThirdPartyDevicesAsync(force: false);
            // 水电燃气在线账单：按 30 分钟节流自动补拉，首页电网卡与日历跟着更新
            _ = RefreshUtilitiesIfStaleAsync();
        }
        finally
        {
            _polling = false;
            RestoreNormalPollIntervalIfNeeded();
        }
    }

    private void RestoreNormalPollIntervalIfNeeded()
    {
        if (_fastPollUntil == 0 || _pollTimer is null) return;
        if (Environment.TickCount64 < _fastPollUntil) return;
        _fastPollUntil = 0;
        // 快节拍结束：回到当前应处的节拍（后台降频中就是 30 秒，否则 10 秒）
        _pollTimer.Interval = TimeSpan.FromSeconds(_backgroundPolling ? BackgroundPollSeconds : PollSeconds);
    }

    /// <summary>
    /// 刚给音箱下发播放/暂停后调用：把轮询切到 2 秒一拍并持续 10 秒，立刻补一拍，
    /// 让 playing-state 一落定界面就跟上，而不是等满一个 10 秒（后台时 30 秒）的节拍。
    /// 该设备没有可读的 playing-state 时不折腾节拍。
    /// </summary>
    public void AccelerateSpeakerStateSync(MijiaDevice? device)
    {
        if (device is not { PlayingStateSiid: > 0 }) return;
        if (_pollTimer is null) return;
        _fastPollUntil = Environment.TickCount64 + FastPollWindowMs;
        if (_pollTimer.Interval > TimeSpan.FromSeconds(FastPollSeconds))
            _pollTimer.Interval = TimeSpan.FromSeconds(FastPollSeconds);
        // 轮询已停（退出登录/无桌面组件的最小化）时由调用方自己触发刷新，这里不擅自启动计时器
        if (_pollTimer.IsEnabled) _ = PollTickAsync();
    }

    /// <summary>
    /// 刚给窗帘下发开合指令后调用：把轮询切到 2 秒一拍并持续 25 秒，等 current-position 的停稳上报。
    /// 云端这个属性只在电机停止后才更新，不快拍就只能等下一次 10 秒（后台 30 秒）的节拍，
    /// 「打开中」会多挂很久。没有位置回读的型号不折腾节拍。
    /// </summary>
    public void AccelerateCurtainStateSync(MijiaDevice? device)
    {
        if (device is not { IsCurtainLike: true }) return;
        var hasPosition = device.CurtainSchema is { IsMultiMotor: true } schema
            ? schema.Channels.Any(c => c.HasPosition)
            : device.CurtainSchema is { HasPosition: true };
        if (!hasPosition) return;
        if (_pollTimer is null) return;
        _fastPollUntil = Math.Max(_fastPollUntil, Environment.TickCount64 + CurtainFastPollWindowMs);
        if (_pollTimer.Interval > TimeSpan.FromSeconds(FastPollSeconds))
            _pollTimer.Interval = TimeSpan.FromSeconds(FastPollSeconds);
        if (_pollTimer.IsEnabled) _ = PollTickAsync();
    }

    /// <summary>
    /// 桌面分区的即时刷新：鼠标移入分区、分区展开时立刻补一拍，不用等最多 30 秒的定时器。
    /// 悬停是高频动作，1 秒内的重复触发直接忽略（指针在子元素间移动会冒泡出多次 PointerEntered）；
    /// 展开是用户刻意动作，不做去重。已有轮询在途时直接跳过，不叠加请求。
    /// </summary>
    public void RequestZoneRefresh(bool includeMetrics)
    {
        if (_client == null || !IsLoggedIn) return;
        var now = Environment.TickCount64;
        if (!includeMetrics && now - _lastHoverRefreshAt < 1000) return;
        _lastHoverRefreshAt = now;
        _ = RefreshOnDemandAsync(includeMetrics);
    }

    private async Task RefreshOnDemandAsync(bool includeMetrics)
    {
        if (_client == null || !IsLoggedIn || _polling) return;
        _polling = true;
        try
        {
            await RefreshStatesAsync(includeMetrics);
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>最近一次切页的起点（Environment.TickCount64），供 View 侧量「点下去到画面稳」。</summary>
    internal long NavSwitchStartedAtMs;

    partial void OnSelectedNavIndexChanged(int value)
    {
        NavSwitchStartedAtMs = Environment.TickCount64;
        SyncRoomChips();
        // 水印跟着页走：首页/房间搜设备，智能页搜场景与自动化
        OnPropertyChanged(nameof(SearchWatermark));
        // 快捷键页没有可搜列表，整颗搜索胶囊收起
        OnPropertyChanged(nameof(ShowSearchBox));
        if (value == 3 && !string.IsNullOrEmpty(SearchText)) SearchText = "";
        // 切到第三方页：补一次局域网扫描（自带节流与并发保护），早进页面也能自己长出来
        if (value == 4)
        {
            DismissThirdPartyNewDot();
            _ = LoadThirdPartyDevicesAsync(force: false);
            if (ThirdPartyPageTab == 1) _ = RefreshUtilitiesIfStaleAsync();
        }

        // 切页时单独补一拍状态：界面展示的是上一次轮询拉到的结果，手机端刚改过就会过时。
        // 快捷键页没有设备/场景状态可刷；其余页按最小间隔去重，切太快不重复请求。
        if (value == 3) return;
        var now = Environment.TickCount64;
        if (now - _lastNavRefreshAt < NavRefreshMinIntervalMs) return;
        _lastNavRefreshAt = now;
        if (value == 2) _ = SyncSceneEnableStatesAsync(force: true);
        else _ = RefreshOnDemandAsync(includeMetrics: false);
    }

    partial void OnThemeModeChanged(ThemeMode value)
    {
        ThemeStore.Set(value);
        if (Application.Current is { } app)
        {
            var variant = ThemeStore.CurrentVariant;
            if (app.RequestedThemeVariant != variant) app.RequestedThemeVariant = variant;
        }
        // 毛玻璃走深色底：桌面分区底色、多设备曲线配色跟着明暗重算一次
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsGlassTheme));
        DesktopHost.OnThemeChanged();
        WindowChrome.SyncThemeDefaults();
        if (ShowEnvTrend) RefreshTrendCards();

        var glass = value == ThemeMode.Glass;
        if (glass)
        {
            // 系统「透明效果」开关可能刚被改过：重探一次，关着时挂不上磨砂就别把界面变透明
            DesktopEmbed.RefreshSystemEffects();
            if (!DesktopEmbed.SystemEffectsEnabled)
                Log("系统透明效果已关闭，毛玻璃暂时不会生效");
        }
        if ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is MainWindow main)
            main.ApplyGlassMode();
        Log(glass ? "已切换到毛玻璃主题" : value == ThemeMode.Light ? "已切换到浅色主题" : "已切换到深色主题");
    }

    partial void OnIconGlassChanged(bool value) => IconStyleStore.Set(value);

    partial void OnUseGpuChanged(bool value)
    {
        // 拨开关只是改了内存里的值；写盘与真正换管线都等确认弹窗，
        // 取消时把开关拨回已保存的偏好（不落盘）。
        if (_gpuToggleSuppressed) return;

        _pendingGpuValue = value;
        GpuRestartMessage = value
            ? "开启后界面改由显卡绘制。这项设置需要下次启动应用才生效，是否现在重启？"
            : "关闭后界面改回软件绘制。这项设置需要下次启动应用才生效，是否现在重启？";
        IsGpuRestartConfirmOpen = true;
    }

    /// <summary>确认弹窗里选了「稍后」：丢弃这次切换，开关回到当前已保存的值。</summary>
    [RelayCommand]
    private void CancelGpuRestart()
    {
        IsGpuRestartConfirmOpen = false;
        _gpuToggleSuppressed = true;
        try { UseGpu = AppSettingsStore.UseGpu; }
        finally { _gpuToggleSuppressed = false; }
    }

    /// <summary>确认弹窗里选了「立即重启」：先落盘，再交给 View 拉起重进程。</summary>
    public void CommitGpuChoice()
    {
        AppSettingsStore.SetUseGpu(_pendingGpuValue);
        _gpuToggleSuppressed = true;
        try { UseGpu = _pendingGpuValue; }
        finally { _gpuToggleSuppressed = false; }
        IsGpuRestartConfirmOpen = false;
        Log(_pendingGpuValue
            ? "已开启硬件加速，重启应用后生效"
            : "已关闭硬件加速，重启应用后生效");
    }

    partial void OnDoubleClickDesktopTogglesChanged(bool value)
    {
        AppSettingsStore.SetDoubleClickDesktopToggles(value);
        // 关掉这一项就把那条全局鼠标钩子卸掉，别让它继续拦全系统的点击
        DesktopDoubleClickHook.Sync();
        Log(value ? "已开启双击桌面隐藏组件" : "已关闭双击桌面隐藏组件");
    }

    partial void OnDesktopToggleHotkeyChanged(string value)
    {
        // 空串 = 下拉里选了「无快捷键」：明确取消绑定，把已注册的组合注销掉
        if (string.IsNullOrWhiteSpace(value))
        {
            AppSettingsStore.ClearDesktopToggleHotkey();
            if (PlatformInfo.IsMacOS)
            {
                Services.MacOS.MacOsCarbonHotkey.TryRegister("");
                Log("已关闭桌面组件快捷键");
            }
            return;
        }

        AppSettingsStore.SetDesktopToggleHotkey(value);
        if (PlatformInfo.IsMacOS)
        {
            var ok = Services.MacOS.MacOsCarbonHotkey.TryRegister(value);
            Log(ok
                ? $"桌面组件快捷键已设为 {value}"
                : $"快捷键 {value} 注册失败（可能已被其它程序占用）");
        }
    }

    partial void OnHoverExpandChanged(bool value)
    {
        AppSettingsStore.SetHoverExpandEnabled(value);
        Log(value ? "已开启移入自动展开" : "已关闭移入自动展开");
    }

    partial void OnAutoStartChanged(bool value)
    {
        if (_revertingAutoStart) return;
        if (StartupRegistration.Apply(value))
        {
            AppSettingsStore.SetAutoStart(value);
            AutoStartErrorText = "";
            Log(value ? "已开启开机启动" : "已关闭开机启动");
            return;
        }

        _revertingAutoStart = true;
        AutoStart = !value;
        _revertingAutoStart = false;
        // 失败原因如实显示出来：以前只有一句「注册表不可写」，macOS 上写不进
        // ~/Library/LaunchAgents 时这句话既不准确，也没告诉用户到底哪儿不对。
        AutoStartErrorText = StartupRegistration.LastError
            ?? (PlatformInfo.IsMacOS
                ? "开机启动项注册失败"
                : "开机启动设置失败：当前用户注册表不可写");
        Log($"开机启动设置失败：{AutoStartErrorText}");
    }

    partial void OnShowOnAutostartChanged(bool value)
    {
        AppSettingsStore.SetShowOnAutostart(value);
        Log(value ? "开机启动后显示主界面" : "开机启动后直接进托盘，手动打开仍显示主界面");
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        AppSettingsStore.SetCloseToTray(value);
        Log(value ? "关闭窗口后收进托盘" : "关闭窗口即退出应用");
    }

    partial void OnShowTrayQuickChanged(bool value)
    {
        AppSettingsStore.SetShowTrayQuick(value);
        Log(value ? "托盘菜单显示组件中心" : "托盘菜单不再显示组件中心");
    }

    partial void OnSearchTextChanged(string value)
    {
        // 清空钮的显隐要跟敲键同步，不能等防抖
        OnPropertyChanged(nameof(HasSearchText));
        // 高频键入只改搜索框，列表重建压到防抖尾部（Zonex：防抖收口）
        _searchDebounce?.Dispose();
        _searchDebounce = DispatcherTimer.RunOnce(() =>
        {
            _searchDebounce = null;
            // 一套搜索管所有页面：设备一列（首页分组 / 房间列表）+ 智能页的场景、自动化与定时
            ApplyFilter();
            RebuildHomeGroups();
            ApplySceneFilter();
            ApplyTimerFilter();
        }, TimeSpan.FromMilliseconds(250));
    }

    partial void OnSelectedHomeChanged(HomeOption? value)
    {
        foreach (var o in HomeOptions) o.IsSelected = o.Id == value?.Id;
        if (value == null) return;
        HomeName = value.Name;
        OnPropertyChanged(nameof(HomeChipTip));
        // 天气按家庭分开记：家庭一换，天气胶囊与天气卡都切到这家自己的城市
        ApplyWeatherHome(value.Id);
        // 首次从无到有只是回填，不重复拉；用户下拉切换时才重载该家庭设备
        if (_suppressHomeReload) return;
        AppSettingsStore.SetHomeId(value.Id);
        _ = LoadDevicesForSelectedHomeAsync();
    }

    partial void OnCanSwitchHomeChanged(bool value) => OnPropertyChanged(nameof(HomeChipTip));

    /// <summary>刷新家庭列表时回填 SelectedHome，避免触发一次多余的设备重拉。</summary>
    private bool _suppressHomeReload;

    partial void OnIsLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQrLoginAction));
        OnPropertyChanged(nameof(LoginActionText));
        // 登录态一变，账号区里的勾选要落到当前账号上（启动回填、扫码登录、退出都走这里）
        if (Accounts.Count > 0) ReloadAccounts();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(SyncPending));
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowEmptyHint));
        OnPropertyChanged(nameof(ShowHomeEmpty));
        OnPropertyChanged(nameof(ShowSceneEmpty));
        OnPropertyChanged(nameof(ShowSceneSkeleton));
        OnPropertyChanged(nameof(ShowQuickScenes));
        OnPropertyChanged(nameof(ShowEnvSkeleton));
        UpdateSkeletonShine();
    }

    partial void OnTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowHomeEmpty));
    }

    partial void OnHasDevicesChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyHint));

    partial void OnHasScenesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHomeEmpty));
        OnPropertyChanged(nameof(ShowSceneEmpty));
        OnPropertyChanged(nameof(ShowSceneSkeleton));
        OnPropertyChanged(nameof(ShowQuickScenes));
        RaiseTrendRowFlags();
    }

    private void TickClock()
    {
        var n = DateTime.Now;
        ClockText = n.ToString("HH:mm:ss");
        var week = "日一二三四五六"[(int)n.DayOfWeek];
        DateText = $"{n.Year}年{n.Month}月{n.Day}日 星期{week}";
        var h = n.Hour;
        Greet = h < 5 ? "凌晨好" : h < 9 ? "早上好" : h < 12 ? "上午好" : h < 14 ? "中午好" : h < 18 ? "下午好" : "晚上好";
    }

    /// <summary>
    /// 账号名片（昵称 + 头像）只给标题栏和家庭浮层用：登录后取一次，头像落本地缓存。
    /// 头像是账号级的，切换家庭不用重取；接口失败就保持房子图标，不打扰主流程。
    /// </summary>
    private async Task LoadAccountProfileAsync()
    {
        if (_client == null || SelectedHome == null) return;
        try
        {
            var profile = await _client.GetAccountProfileAsync(SelectedHome.Id);
            if (profile == null) return;
            await Dispatcher.UIThread.InvokeAsync(() => AccountNickName = profile.NickName);
            // 名片是账号级的：昵称与头像直链一起记进账号列表，下次切回来不用再问
            _accountAvatarUrl = profile.AvatarUrl;
            RememberCurrentAccount();
            if (string.IsNullOrWhiteSpace(profile.AvatarUrl)) return;
            var bitmap = await AvatarCache.LoadAsync(profile.Uid, profile.AvatarUrl);
            if (bitmap is not null) await Dispatcher.UIThread.InvokeAsync(() => AccountAvatar = bitmap);
        }
        catch (Exception ex)
        {
            Log("读取账号头像失败：" + ex.Message);
        }
    }

    /// <summary>换到配对的服务凭证后再建客户端（凭证顺序反了会被判 auth error）。</summary>
    private async Task InitClientAsync(bool refreshToken = true)
    {
        // 登录 / 切号后先把账号级功能换成本账号的（开机首登时构造函数已经按启动账号装好了）
        if (_accountFeaturesReady)
        {
            if (Dispatcher.UIThread.CheckAccess()) ReloadAccountScopedFeatures();
            else await Dispatcher.UIThread.InvokeAsync(ReloadAccountScopedFeatures);
        }
        // 先铺上次缓存的设备列表（缓存里只有设备，开关状态不落盘），联网成功后整表替换，避免开屏干等
        ApplyCachedDevices();
        // 没有缓存时 TotalCount 仍为 0，这里提前置加载态，让概览/设备骨架在刷 token 的等待期就出现
        BeginInitialSync();
        IsLoading = true;
        if (refreshToken)
        {
            try
            {
                if (!await _auth.RefreshServiceTokenAsync()) Log("刷新 serviceToken 失败，请重新扫码登录");
            }
            catch (Exception ex)
            {
                Log($"刷新 serviceToken 出错：{ex.Message}");
            }
        }
        _client?.Dispose();
        _client = new MijiaClient(_auth);
        await LoadDevicesAsync();
        // 头像晚一步补，不挡设备列表上屏
        _ = LoadAccountProfileAsync();
        SyncCameraEventWatch();

        // 退出登录后又登录 / 启动静默续登：桌面分区窗在退出时被整批收起，登录成功后按当前账号的布局放回；
        // 状态轮询与曲目轮询也一并重新跑起来（退出时 StopPolling 把三只 timer 都停了，
        // 重新登录没有别的地方会再把它们拉起来，桌面上的开关和读数就会一直定格）
        _desktopRestorePending = false;
        // 开窗、起 timer 都必须在 UI 线程：网络请求回来时可能已经在线程池上
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DesktopHost.RestoreAfterLogin();
            if (_pollTimer is not null && IsLoggedIn)
            {
                _pollTimer.Interval = TimeSpan.FromSeconds(PollSeconds);
                if (!_pollTimer.IsEnabled) _pollTimer.Start();
            }
            RestartMediaTrackPolling();
        });
    }

    /// <summary>
    /// 读 %APPDATA% 下的设备列表缓存直接上屏；没有缓存则静默跳过。
    /// 缓存只记设备（名称 / 房间 / 型号等），开关状态从不落盘：铺上屏时一律是关，
    /// 等这一轮的真实状态回读回来再按真值点亮。
    /// </summary>
    private void ApplyCachedDevices()
    {
        _lightStateKnown = false;
        if (!IsLoggedIn) return;
        var cached = DeviceCacheStore.Load();
        if (cached == null) return;
        // 旧版本缓存可能混着多个家庭的设备：只留当前（或上次）家庭 + 共享设备，开屏不混显
        var keepHome = SelectedHome?.Id ?? AppSettingsStore.HomeId;
        if (!string.IsNullOrEmpty(keepHome))
            cached = cached
                .Where(d => string.IsNullOrEmpty(d.HomeId) || d.HomeId == keepHome || d.HomeId == "shared")
                .ToList();
        if (cached.Count == 0) return;
        foreach (var d in cached)
        {
            d.ApplyLegacyDefaults();
            // 老缓存文件里可能还带着上一版的 isOn：一律按关处理，不拿上次的状态铺屏
            d.IsOn = false;
        }
        // 第三方账号同样绑定进米家的设备（如石头）：缓存里米家那台先认出来，第三方那份重复投影别跟着缓存上屏
        ThirdPartyHub.Instance.SetMijiaDevices(cached);
        cached = cached.Where(d => !ThirdPartyHub.Instance.IsShadowedDuplicate(d.Did)).ToList();
        if (cached.Count == 0) return;
        var generation = _loadGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            // 调度期间可能已经退出登录 / 切号：旧账号的缓存列表不再铺回界面
            if (generation != _loadGeneration || !IsLoggedIn) return;
            _allDevices = cached;
            ApplyRoomOverrides(_allDevices);
            ApplyNameOverrides(_allDevices);
            RebuildVisibleDevices();
            SyncSceneGroups();
            // 首屏先只铺用户看得见的那一屏：首页房间宫格（第一组同步、其余逐拍补齐）与统计概览。
            // 侧栏房间、设备页列表在首屏下方（甚至不在首页），交给下一拍补，不和首帧抢线程。
            RebuildHomeGroups();
            UpdateStats();
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _loadGeneration || !IsLoggedIn) return;
                RebuildRooms();
                ApplyFilter();
                RefreshSpeakers();
            }, DispatcherPriority.Background);
        });
        Log($"已加载本地缓存的 {cached.Count} 个设备（开关按关显示）");
        _ = LoadIconsAsync(cached);
    }

    /// <summary>刷新：先刷家庭列表，再只拉「当前选中家庭」的设备（不是所有家庭混在一起）。</summary>
    [RelayCommand]
    private Task LoadDevicesAsync() => LoadSelectedHomeDevicesAsync(forceHomeRefresh: true);

    /// <summary>把 homelist 同步成标题栏下拉项；选中项尽量保持用户当前选择（否则回落到上次用过的家庭）。</summary>
    private void SyncHomeOptions(List<MijiaHome> homes)
    {
        var prevId = SelectedHome?.Id;
        // 冷启动还没有选中项：沿用上次切换过的那个家庭，避免每次都跳回列表第一个
        if (string.IsNullOrEmpty(prevId)) prevId = AppSettingsStore.HomeId;
        _suppressHomeReload = true;
        try
        {
            HomeOptions.Clear();
            foreach (var h in homes)
            {
                var name = string.IsNullOrWhiteSpace(h.Name) ? "我的家" : h.Name.Trim();
                HomeOptions.Add(new HomeOption { Id = h.Id, Name = name, Uid = h.Uid });
            }

            CanSwitchHome = HomeOptions.Count > 1;
            HasHomeList = HomeOptions.Count > 0;
            var next = HomeOptions.FirstOrDefault(o => o.Id == prevId) ?? HomeOptions.FirstOrDefault();
            SelectedHome = next;
            foreach (var o in HomeOptions) o.IsSelected = o.Id == next?.Id;
            if (next != null) HomeName = next.Name;
        }
        finally
        {
            _suppressHomeReload = false;
        }
    }

    /// <summary>标题栏下拉切换家庭：选中项变化会触发重载；点当前项则强制刷新。</summary>
    [RelayCommand]
    private async Task SwitchHomeAsync(HomeOption? home)
    {
        if (home == null) return;
        // 选中即收起浮层（原来是 Flyout，选完自动关；换成本项目自绘浮层后要显式关）
        IsHomeOpen = false;
        if (SelectedHome?.Id == home.Id)
        {
            await LoadDevicesForSelectedHomeAsync();
            return;
        }
        SelectedHome = home; // OnSelectedHomeChanged 里会发起加载
    }

    /// <summary>家庭下拉切换后的重载：家庭列表已在手里，直接按选中项拉设备。</summary>
    private Task LoadDevicesForSelectedHomeAsync() => LoadSelectedHomeDevicesAsync(forceHomeRefresh: false);

    /// <summary>
    /// 只加载「当前选中家庭」的设备（启动、刷新、切换家庭共用）。
    /// 同一 did 复用旧实例；本次没拉到的旧设备（包括换家庭前的）一并丢弃，不会混显。
    /// </summary>
    private async Task LoadSelectedHomeDevicesAsync(bool forceHomeRefresh)
    {
        if (_client == null) return;
        BeginInitialSync();
        IsLoading = true;
        try
        {
            if (forceHomeRefresh)
            {
                Log("正在拉取家庭列表…");
                var homes = await _client.GetHomesAsync(forceRefresh: true);
                // 手动刷新连带重拉共享清单，新共享进来的设备才能出现
                _sharedDevices = null;
                await Dispatcher.UIThread.InvokeAsync(() => SyncHomeOptions(homes.ToList()));
            }

            var home = SelectedHome == null ? null : _client.FindHome(SelectedHome.Id);
            if (home == null)
            {
                // 极端情况：本地选中项还在，云端列表已刷过 — 强刷 homelist 再找一次
                var homes = await _client.GetHomesAsync(forceRefresh: true);
                await Dispatcher.UIThread.InvokeAsync(() => SyncHomeOptions(homes.ToList()));
                home = SelectedHome == null ? null : _client.FindHome(SelectedHome.Id);
                if (home == null)
                {
                    Log("没有可用的家庭，已停止加载设备");
                    FinishInitialSync();
                    return;
                }
            }

            var homeName = string.IsNullOrWhiteSpace(home.Name) ? "我的家" : home.Name.Trim();
            Log($"正在拉取家庭「{homeName}」的设备…");
            var fresh = await LoadHomeDevicesAsync(home);
            foreach (var d in fresh) d.ApplyLegacyDefaults();

            // 接口偶尔只回一小撮（共享设备归属判定拿不到家庭信息时最常见）：直接替换会让首页
            // 只剩一两台设备，还会把残缺清单写进缓存。这个家在缓存里明显更多时先重试一次，
            // 仍然偏少就把缓存里缺的设备补回来，等下一次完整清单再收敛。
            var cachedSnapshot = _allDevices;
            var sameHomeCount = cachedSnapshot.Count(d => string.Equals(d.HomeId, home.Id, StringComparison.Ordinal));
            if (sameHomeCount >= 6 && fresh.Count * 4 < sameHomeCount)
            {
                Log($"设备清单疑似不完整（{fresh.Count}/{sameHomeCount} 台），重试一次");
                await Task.Delay(500);
                try
                {
                    var retry = await LoadHomeDevicesAsync(home);
                    foreach (var d in retry) d.ApplyLegacyDefaults();
                    if (retry.Count > fresh.Count) fresh = retry;
                }
                catch (Exception ex)
                {
                    Log("重试拉取设备失败：" + ex.Message);
                }

                if (fresh.Count * 4 < sameHomeCount)
                {
                    var seen = fresh.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);
                    var kept = cachedSnapshot
                        .Where(d => string.Equals(d.HomeId, home.Id, StringComparison.Ordinal) && !seen.Contains(d.Did))
                        .ToList();
                    if (kept.Count > 0)
                    {
                        Log($"仍只拿到 {fresh.Count} 台，先保留缓存里的 {kept.Count} 台");
                        fresh = fresh.Concat(kept).ToList();
                    }
                }
            }

            var gen = ++_loadGeneration;

            // 网络请求的 await 会在线程池回来，ObservableCollection 的增删必须切回 UI 线程，
            // 否则 ItemsControl 收不到集合通知，页面上就一个卡片都不显示。
            // 设备到手就先渲染并落盘设备列表，开关状态和场景随后补，不让用户干等
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 整块都在 UI 线程同步跑（卡片集合、房间、场景、筛选），慢起来就是首屏那一下卡顿
                var renderSw = Stopwatch.StartNew();
                RuntimeDiagnostics.Phase("devices.render");
                try
                {
                    HomeName = homeName;
                    // 换家庭后先丢掉上一家的额外数据源：新家的设备已经在主列表里，留着会重复
                    ResetExtraSourcesForHome(home.Id);
                    // 只留本次拉到的那批：其他家庭的旧卡片在这里被丢掉
                    _allDevices = MergeDevices(_allDevices, fresh);
                    // 米家清单同步给第三方中心：第三方账号同样绑定进米家的设备（如石头）在米家这边已经能控，
                    // 第三方入口不再把它重复投影成另一台离线设备
                    if (DeveloperEntriesVisible) ThirdPartyHub.Instance.SetMijiaDevices(fresh);
                    // 第三方设备不在云端清单里：重载后把本机已发现的那一段补回来，
                    // 否则要等下一次局域网重扫（最长 5 分钟）它们才会重新出现
                    if (DeveloperEntriesVisible && ThirdPartyEnabled)
                    {
                        var thirdParty = ThirdPartyHub.Instance.ProjectionsFor(home.Id);
                        if (thirdParty.Count > 0) _allDevices.AddRange(thirdParty);
                    }
                    ApplyRoomOverrides(_allDevices);
                    ApplyNameOverrides(_allDevices);
                    RebuildVisibleDevices();
                    // 灯组详情开着时，组内成员表可能刚落过盘，顺手对一次清单
                    if (IsDrawerOpen) RefreshDrawerGroupMembers();
                    SyncSceneGroups();
                    // 场景卡片先按新家重铺一遍（_scenes 里存的是全账号的），
                    // 免得等 LoadScenesAsync 回来之前还挂着上一家的场景
                    RenderSceneLists(_scenes);
                    ApplySceneFilter();
                    RaiseSceneCounters();
                    // 首屏只做看得见的部分：快捷场景 + 概览统计 + 首页房间宫格（第一组同步、其余逐拍）。
                    // 侧栏房间与「设备」页清单在首屏下方，推到下一拍，不和首帧抢线程。
                    RebuildHomeGroups();
                    UpdateStats();
                    Dispatcher.UIThread.Post(() =>
                    {
                        RebuildRooms();
                        ApplyFilter();
                        RefreshSpeakers();
                    }, DispatcherPriority.Background);
                }
                finally
                {
                    RuntimeDiagnostics.Phase("idle");
                    if (renderSw.ElapsedMilliseconds > 150)
                        RuntimeDiagnostics.Note($"devices.render {renderSw.ElapsedMilliseconds}ms（{fresh.Count} 台设备）");
                }
            });

            // 合并后的实例（旧对象被复用），后续图标/规格/状态都回填到它们身上
            var devices = _allDevices;
            // 只落设备列表（开关状态已不进序列化），供下次启动秒开
            _ = Task.Run(() => DeviceCacheStore.Save(devices.ToList()));

            // 米家「标为灯」与本机灯具归类对一次（含单键名称 / 图标），失败保留本机标注
            _ = SyncLightStateWithMijiaAsync(home, gen);

            // 先按旧版 siid 兜底读一次状态，规格解析完再用真实 iid 校正一遍
            await Task.WhenAll(LoadScenesAsync(), RefreshStatesAsync(includeMetrics: false));

            // 启动这一次落地后提醒一下掉线设备：只在打开软件时提醒一次，之后刷新不再弹
            MaybeRemindOfflineOnStartup();

            // 真机图按型号取：磁盘缓存命中秒出，过期后对比产品库再决定是否重下
            _ = LoadIconsAsync(devices);

            // 家里的路由器有没有内置中枢：设备列表到手先探一次，遥控按键那句提醒要早知道「家里有中枢」
            _ = WarmUpHomeHubsAsync(devices);

            // 规格解析较慢（每种型号一次请求），放后台跑，完成后再刷新状态与读数
            _ = ResolveSpecsThenRefreshAsync(devices, gen);

            // 开关开着时补拉其他家庭的数据源设备（已经在手上的不重复请求）
            EnsureAllHomesSourcesLoaded();

            // 第三方设备走局域网：先让列表出来，扫描与合并放后台，不占首屏那一拍
            // 这里必须带上本次加载的 home.Id：SelectedHome 在这一拍还没赋值，不能依赖它
            _ = LoadThirdPartyDevicesAsync(force: true, home.Id);

            Log($"「{homeName}」已加载 {_allDevices.Count} 个设备、{SceneItems.Count} 个场景");

            // 这里原来会立刻做一次完整 GC + 收缩工作集。它跑在线程池上，但压缩 GC 会暂停所有
            // 托管线程（UI 也在内），时间点正好是首屏卡片刚铺完、用户刚开始操作的几百毫秒里，
            // 表现就是「刚起来点第一下卡一下」。这些原生渲染资源不需要在这一刻回收：
            // 收起窗口 / 收进托盘时已有专门的一轮回收（TrimReleasedUi），让它在那里做。
        }
        catch (Exception ex)
        {
            Log($"拉取设备失败：{ex.Message}");
            // 断网/接口失败时若还没铺上屏，再兜一次缓存
            if (!HasDevices) ApplyCachedDevices();
            // 这轮拿不到数据，后台读数链不会启动，骨架要在这里收尾，不能让它一直转
            FinishInitialSync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private List<MijiaDevice>? _sharedDevices;

    /// <summary>
    /// 家庭设备 + 共享/个人设备（共享清单只拉一次，按 did 去重）。
    /// 「共享设备」接口返回的是这个账号在<b>所有</b>家庭里能访问的设备，
    /// 同一账号的第二个家也在里面——不按归属过滤就会整批掉进「未分配房间」。
    /// </summary>
    private async Task<List<MijiaDevice>> LoadHomeDevicesAsync(MijiaHome home)
    {
        var devices = await _client!.GetDevicesAsync(home);
        try
        {
            _sharedDevices ??= await _client.GetSharedDevicesAsync();
            // did → 家庭：各家庭自己的设备清单反查归属，明确属于别的家的直接跳过
            var homeMap = await _client.GetDeviceHomeMapAsync();
            var myUid = long.TryParse(_client.UserId, out var uid) ? uid : 0;
            var seen = devices.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);
            foreach (var d in _sharedDevices)
            {
                if (!seen.Add(d.Did)) continue;
                // 接口自己带了 home_id（且是认得出的家庭）时以它为准
                if (!string.IsNullOrEmpty(d.SourceHomeId) && d.SourceHomeId != home.Id &&
                    _client.Homes.Any(h => h.Id == d.SourceHomeId)) continue;
                if (homeMap.TryGetValue(d.Did, out var ownerHome) && ownerHome != home.Id) continue;
                if (!SharedBelongsToHome(d, home, myUid)) continue;
                // 落缓存时按当前家庭记：下次启动读缓存不会把个人设备铺到别的家
                d.HomeId = home.Id;
                devices.Add(d);
            }
        }
        catch
        {
            // 共享设备是增量能力，拉取失败不影响家庭设备
        }
        return devices;
    }

    /// <summary>
    /// 不在任何家庭清单里的设备怎么归属：
    /// - 别人共享给我的（owner 不是自己）→ 只在 owner 那个家庭显示；
    /// - 个人设备（冲牙器、牙刷这类不在房间清单里的蓝牙设备）→ 跟「我的家」走。
    /// 家庭列表里认不出归属时一律照常显示：宁可多显示一台，也不能让设备凭空消失。
    /// </summary>
    private bool SharedBelongsToHome(MijiaDevice d, MijiaHome home, long myUid)
    {
        var homes = _client!.Homes;
        var owner = d.SharedOwnerUid != 0 ? d.SharedOwnerUid : d.Uid;
        if (myUid != 0 && owner != 0 && owner != myUid)
        {
            if (!homes.Any(h => h.Uid == owner)) return true;
            return owner == home.Uid;
        }
        if (myUid == 0) return true;
        return homes.Any(h => h.Uid == myUid) ? home.Uid == myUid : true;
    }

    /// <summary>后台解析规格，完成后用真实 siid/piid 重读状态与读数；列表已换代则丢弃。</summary>
    private async Task ResolveSpecsThenRefreshAsync(List<MijiaDevice> devices, int generation)
    {
        try
        {
            await ResolveSpecsAsync(devices, generation);
            if (generation != _loadGeneration) return;
            await ResolveAcSchemasAsync(devices, generation);
            await RefreshStatesAsync(includeMetrics: true);
        }
        catch (Exception ex)
        {
            Log($"解析设备规格失败：{ex.Message}");
        }
        finally
        {
            // 温湿度/耗材这一拍才算真正收尾；切家庭换了代时由新一轮自己收尾
            if (generation == _loadGeneration) Dispatcher.UIThread.Post(FinishInitialSync);
        }
    }

    private async Task ResolveSpecsAsync(List<MijiaDevice> devices, int generation)
    {
        if (_client is not { } client) return;
        // 第三方设备的控制模型是本地注入的（见 ThirdPartyHub），不能拿去问米家规格：
        // did 不在账号里，云端必然失败，还会把公开规格的 siid/piid 覆盖掉本地约定
        var groups = devices
            .Where(d => !ThirdPartyHub.Instance.Handles(d.Did))
            .GroupBy(d => string.IsNullOrEmpty(d.SpecType) ? d.Did : d.SpecType)
            .Select(g => g.OrderByDescending(x => x.IsOnline).ToList())
            .ToList();
        if (groups.Count == 0) return;

        using var gate = new SemaphoreSlim(4);
        var ok = 0;
        await Task.WhenAll(groups.Select(async group =>
        {
            await gate.WaitAsync();
            try
            {
                var spec = await DeviceSpecService.GetAsync(client, group[0]);
                if (spec == null || generation != _loadGeneration) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var d in group)
                    {
                        d.ApplySpec(spec);
                        NormalizeLightRange(d);
                    }
                    if (DrawerDevice != null && group.Any(x => ReferenceEquals(x, DrawerDevice)))
                    {
                        BuildSpecPanel(DrawerDevice);
                        _ = LoadSpecPanelValuesAsync(DrawerDevice);
                    }
                });
                ok++;
            }
            catch
            {
                // 单个型号失败不影响其它设备
            }
            finally
            {
                gate.Release();
            }
        }));
        if (ok > 0) Log($"已解析 {ok}/{groups.Count} 种设备的控制规格");
        if (generation != _loadGeneration) return;

        // 规格解析前不知道一台开关有几路：通道就位后立刻按「按键独立」重新摊一次卡，
        // 不用等下一轮设备刷新才拆开。逐台分开设了，所以按「有没有哪台该拆」判断；
        // 跨房间的开关即使没开「按键独立」也按房间拆，同样要在这里补一次重绑
        var anySplitNow = _allDevices.Any(IsSplitOnScreen);
        if (ok > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (anySplitNow)
                {
                    RebuildVisibleDevices();
                    ApplyFilter();
                    RebuildHomeGroups();
                }
                // 猫眼门锁 / 可视门铃是不是摄像头也取决于规格：统计卡与已经打开的监控大屏要跟着更新
                UpdateStats();
            });
        }

        await ResolveAcSchemasAsync(devices, generation);
        if (generation != _loadGeneration) return;

        // 规格解析后才知道哪些是音箱、哪些有耗材；这里统一刷新这两块的候选与汇总
        RefreshSpeakers();
        RebuildConsumables();
        RecomputeEnvironment();
        _ = RefreshEnergyStatsAsync(true);
    }

    /// <summary>
    /// 空调控制参数（模式/温度/风速的 siid/piid 与选项）按 spec_type 拉取并缓存到设备实例；
    /// 规格服务自带缓存，重复调用不重复请求。拉到后补读一次空调三态，桌面空调卡开机即可见真实值。
    /// </summary>
    private async Task ResolveAcSchemasAsync(List<MijiaDevice> devices, int generation)
    {
        // 第三方空调（美的 / 格力 / 涂鸦）的控制参数是本地投影注入的，伪 specType 问云端只会拿回空
        var acs = devices.Where(d => d.IsAc && d.AcSchema == null && !ThirdPartyHub.Instance.Handles(d.Did)).ToList();
        if (acs.Count == 0) return;

        using var gate = new SemaphoreSlim(4);
        foreach (var group in acs.GroupBy(d => string.IsNullOrEmpty(d.SpecType) ? d.Did : d.SpecType))
        {
            await gate.WaitAsync();
            try
            {
                var schema = await MijiaSpecService.GetAcSchemaAsync(group.Key);
                if (generation != _loadGeneration) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var d in group)
                    {
                        d.AcSchema = schema;
                        if (schema is { Valid: true } && d.IsOnline && _client != null)
                            _ = LoadAcStateAsync(_client, d);
                    }
                });
            }
            catch
            {
                // 单个型号失败不阻塞其余设备
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>按规格读一次空调模式/目标温度/风速回填（规格刚就位时用一次）。</summary>
    private async Task LoadAcStateAsync(MijiaClient client, MijiaDevice d)
    {
        if (d.AcSchema is not { Valid: true } s) return;
        try
        {
            var st = await client.GetAcStateAsync(d.TargetDid, s);
            if (st != null)
            {
                d.AcMode = st.Mode;
                d.AcTargetTemp = st.TargetTemp;
                d.AcFanLevel = st.FanLevel;
            }
        }
        catch
        {
            // 读取失败留待下一拍轮询
        }
    }

    /// <summary>
    /// 读在线设备的开关/通道/窗帘状态；includeMetrics 时顺带读温湿度。
    /// 刚下发过指令的设备（抑制窗口内）直接跳过，避免本地乐观态被旧状态覆盖。
    /// </summary>
    private async Task RefreshStatesAsync(bool includeMetrics)
    {
        if (_client is not { } client) return;

        // 合成水表/气表在重启后先接上历史累计值，再让这一拍的新读数参与差值
        RestoreMeterBaselines();

        var now = Environment.TickCount64;

        // 取数清单的规则都收在 DeviceStateReader 里：离线 / 抑制窗口 / 通道 / 窗帘 / 空调 / 温湿度 / 水表 / 抽屉外显
        // 开了「所有家庭的数据源」时，额外拉进来的设备也要一起回读，卡片才有实时读数
        var query = DeviceStateReader.BuildQuery(TrendDevices, DrawerDevice, includeMetrics, now);
        // 联动规则的触发属性也要每拍读到，否则条件永远等不到变化
        AppendLinkageQueryKeys(query);
        if (query.Count == 0) return;

        Dictionary<(string Did, int Siid, int Piid), object?> map;
        try
        {
            map = await client.ReadPropsAsync(query);
        }
        catch (Exception ex)
        {
            // 轮询失败每分钟只记一条，避免日志被断网刷屏
            if (now - _lastPollErrorLogAt > 60_000)
            {
                _lastPollErrorLogAt = now;
                Log($"刷新设备状态失败：{ex.Message}");
            }
            return;
        }
        if (_client == null) return;
        await FillLegacySocketPowerAsync(map);
        // 读这一批可能花了几秒：压制窗口按落地这一刻算，刚点过的设备不会被期间的旧读数覆盖
        now = Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 每拍的回填是轮询里唯一占 UI 线程的一段（122 台设备时可达几百毫秒），
            // 标上阶段与耗时：之后 ui-stall 写「停在 states.apply」就能直接对上号
            var applySw = Stopwatch.StartNew();
            RuntimeDiagnostics.Phase("states.apply");
            try
            {
                ApplyStates(map, includeMetrics, now);
                ApplyExtraSourceStates(map, includeMetrics, now);
                EvaluateLinkage(map);
            }
            finally
            {
                RuntimeDiagnostics.Phase("idle");
                if (applySw.ElapsedMilliseconds > 120)
                    RuntimeDiagnostics.Note(
                        $"states.apply {applySw.ElapsedMilliseconds}ms 设备={_allDevices.Count} metrics={includeMetrics}");
            }
        });
    }

    /// <summary>老插座旧协议读功率失败后的退避截止时刻（按 did 记，避免局域网不通时每拍都等超时）。</summary>
    private readonly Dictionary<string, long> _legacyPowerRetryAt = new(StringComparer.Ordinal);
    private const long LegacyPowerRetryMs = 30_000;

    /// <summary>
    /// 老款 Wi-Fi 插座（米家智能插座增强版 chuangmi.plug.v3）的规格里没有功率属性，
    /// 实时功率只能走旧 miIO 局域网协议直接问设备（get_power，0.01W）。
    /// 读到的瓦数按虚拟读数键 (did, 0, 0) 并进这一拍的读数表，
    /// 卡片副标题、详情读数卡和本地用电采样照常按规格里的「功率」读数消费。
    /// 局域网不通时只跳过这台并退避 30 秒，不拖慢云端轮询。
    /// </summary>
    private async Task FillLegacySocketPowerAsync(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var now = Environment.TickCount64;
        var targets = new List<(string Did, string Ip, string Token)>();
        foreach (var d in _allDevices)
        {
            if (!d.IsOnline || d.PendingUntilMs > now || !LegacyMiioPower.Supports(d.Model)) continue;
            if (!LegacyMiioPower.IsUsableToken(d.MiiToken)) continue;
            var ip = (d.LocalIp ?? "").Trim();
            if (ip.Length == 0) continue;
            var did = d.TargetDid;
            if (_legacyPowerRetryAt.TryGetValue(did, out var retryAt) && now < retryAt) continue;
            targets.Add((did, ip, d.MiiToken));
        }
        if (targets.Count == 0) return;

        var results = await Task.WhenAll(targets.Select(async t =>
        {
            var watts = await LegacyMiioPower.ReadPowerWattsAsync(t.Ip, t.Token, TimeSpan.FromMilliseconds(1200));
            return (t.Did, Watts: watts);
        }));
        foreach (var (did, watts) in results)
        {
            if (watts is { } w)
            {
                map[(did, 0, 0)] = w;
                _legacyPowerRetryAt.Remove(did);
            }
            else
            {
                _legacyPowerRetryAt[did] = Environment.TickCount64 + LegacyPowerRetryMs;
            }
        }
    }

    /// <summary>
    /// 启动这次设备加载落地后：只有「这次新掉线」的设备才弹一条提示，点一下打开离线清单。
    /// 一台设备一直离线、上次启动已经提醒过就不再重复弹；重新连上后从已提醒名单里摘掉，
    /// 之后再掉线会重新提醒。提示常驻，要手动点 × 关闭。一个进程只提醒一次，设置里可以关。
    /// </summary>
    private void MaybeRemindOfflineOnStartup()
    {
        if (_offlineReminderShown) return;
        _offlineReminderShown = true;
        if (!AppSettingsStore.OfflineReminderOnStart) return;
        // 开机自启静默驻留托盘时用户没在看界面，弹在右下角只会积一条没人点的提示
        if (StartupLaunch.Silent) return;

        var homeId = SelectedHome?.Id;
        // 和离线清单同一口径：上屏的掉线设备 + 组还在线但组里掉线的那一盏。
        // 整组离线时组卡自己算一条，不再把成员摊开重复计数
        var rows = _visibleDevices
            .Where(d => !d.IsOnline && !d.IsHidden &&
                        (homeId == null || string.Equals(d.HomeId, homeId, StringComparison.Ordinal)))
            .Concat(OfflineGroupMemberRows())
            .Where(d => !string.IsNullOrEmpty(d.Did))
            .ToList();

        // 名单按本次结果整份覆盖：这次在线的设备自然从名单里消失，之后再掉线还算新；
        // 同一批设备一直离线，下次启动就不再弹
        var notified = new HashSet<string>(AppSettingsStore.OfflineNotifiedDids, StringComparer.Ordinal);
        var fresh = rows.Where(d => !notified.Contains(d.Did)).ToList();
        AppSettingsStore.SetOfflineNotifiedDids(rows.Select(d => d.Did));
        if (fresh.Count == 0) return;

        var names = string.Join("、", fresh.Take(3).Select(d => d.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
        var tail = fresh.Count > 3 ? $" 等 {fresh.Count} 台" : "";
        // 常驻提示：不自动消失，要点 × 才关；点卡片直接看离线清单
        HotkeyToast.Show($"{fresh.Count} 台设备离线", $"{names}{tail} · 点这里看清单",
            HotkeyToastKind.Alert, HotkeyToastGlyph.Device, OpenOfflineList, dismissSecondsOverride: 0);
    }

    /// <summary>
    /// 灯组的「部分离线」角标：组自身还在线、组里至少一盏掉线才算。
    /// 只改角标，组卡照旧在线可控，组里没掉线的灯照常能开关。
    /// </summary>
    private void RefreshGroupPartialOffline(Dictionary<string, MijiaDevice>? byDid = null)
    {
        if (byDid == null)
        {
            byDid = new Dictionary<string, MijiaDevice>(_allDevices.Count, StringComparer.Ordinal);
            foreach (var d in _allDevices)
                if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;
        }

        foreach (var d in _allDevices)
        {
            if (!d.IsGroup) continue;
            var partial = d.IsOnline && d.GroupMembers.Count > 0 &&
                          d.GroupMembers.Any(m => byDid.TryGetValue(m, out var member) && !member.IsOnline);
            d.SetGroupPartiallyOffline(partial);
        }
    }

    /// <summary>
    /// 重连上的设备从「已提醒离线」名单里摘掉：下次再掉线还能重新提醒。
    /// 只摘掉确实在线的，没提醒过的设备不在名单里，运行中掉线也不会被提前记成已提醒。
    /// </summary>
    private void ForgetReconnectedOffline()
    {
        var notified = AppSettingsStore.OfflineNotifiedDids;
        if (notified.Length == 0) return;
        var online = _allDevices
            .Where(d => d.IsOnline && !string.IsNullOrEmpty(d.Did))
            .Select(d => d.Did)
            .ToHashSet(StringComparer.Ordinal);
        var keep = notified.Where(d => !online.Contains(d)).ToArray();
        if (keep.Length != notified.Length) AppSettingsStore.SetOfflineNotifiedDids(keep);
    }

    /// <summary>
    /// 每隔约一分钟对齐一次在线位和摄像头地址（不重建卡片、不换实例）。
    /// 蓝牙 / 蓝牙 Mesh 设备能不能连通由网关实时上报，掉线和重连都会变；
    /// 只靠启动那一次列表的话，设备重连后界面会一直停在离线，卡片上的开关也点不动。
    /// </summary>
    private async Task RefreshOnlineFlagsAsync()
    {
        if (_client is not { } client || SelectedHome == null || _onlineFlagsRefreshing) return;
        var now = Environment.TickCount64;
        if (now - _lastOnlineFlagsAt < OnlineFlagsIntervalMs) return;
        var home = client.FindHome(SelectedHome.Id);
        if (home == null) return;
        var generation = _loadGeneration;
        bool IsCurrentPoll() => ReferenceEquals(client, _client) && SelectedHome?.Id == home.Id
            && generation == _loadGeneration;

        // 个人蓝牙设备（蓝牙灯、传感器）不在家庭清单里，只走「我的设备」接口：
        // 列表里确实有这类设备时才顺带对齐一次，没有的用户不多发一次请求
        var needPersonal = _allDevices.Any(d => string.Equals(d.HomeId, "shared", StringComparison.Ordinal));

        _onlineFlagsRefreshing = true;
        _lastOnlineFlagsAt = now;
        try
        {
            var fresh = await client.GetDevicesAsync(home);
            if (!IsCurrentPoll()) return;
            var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
            foreach (var d in fresh)
                if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

            List<MijiaDevice>? personal = null;
            if (needPersonal)
            {
                try
                {
                    personal = await client.GetSharedDevicesAsync();
                    // 家庭清单是主来源，个人清单只补家庭里没有的那几台
                    foreach (var d in personal)
                        if (!string.IsNullOrEmpty(d.Did)) byDid.TryAdd(d.Did, d);
                }
                catch
                {
                    // 「我的设备」拉不到不影响家庭设备对齐，下一分钟再说
                }
            }

            if (byDid.Count == 0) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 等个人设备清单或排队切回界面期间，可能切了账号、家庭或刚刷新过完整列表。
                if (!IsCurrentPoll()) return;
                if (personal != null) _sharedDevices = personal;
                var changed = 0;
                foreach (var d in _allDevices)
                    if (!string.IsNullOrEmpty(d.Did) && byDid.TryGetValue(d.Did, out var state))
                    {
                        // 顺带带上旧协议要用的 token 与最新局域网地址（老插座读功率靠它）
                        d.ApplyLegacyMiioInfo(state.LocalIp, state.MiiToken);
                        if (d.SetOnlineFromPoll(state.IsOnline, state.LocalIp)) changed++;
                    }
                if (changed == 0) return;
                Log($"在线状态已对齐：{changed} 台设备状态变化");
                // 组里某盏灯掉线 / 重连：组卡角标在「部分离线」和正常之间切
                RefreshGroupPartialOffline();
                // 重新连上的设备从「已提醒离线」名单里摘掉：之后再掉线要能重新提醒
                ForgetReconnectedOffline();
                // 掉线 / 重连要把卡片挪进挪出末尾的「离线」区，统计数字也跟着变
                ApplyFilter();
                RebuildHomeGroups();
                UpdateStats();
            });
        }
        catch (Exception ex)
        {
            // 网络抖动不动在线位，下一分钟再试
            if (Environment.TickCount64 - _lastPollErrorLogAt > 60_000)
                Log($"同步设备在线状态失败：{ex.Message}");
        }
        finally
        {
            _onlineFlagsRefreshing = false;
        }
    }

    private void ApplyStates(Dictionary<(string Did, int Siid, int Piid), object?> map,
        bool includeMetrics, long now)
    {
        var touched = false;
        var airTouched = false;
        var consumablesTouched = false;
        // 这一拍真的读到了某盏灯的电源值（不是空回包、不是没回）：灯泡门控只认这个信号
        var lightConfirmed = false;
        MijiaDevice? wokeAc = null; // 这一拍里「刚被回读到开机」的另一台空调，回填完交给空调卡跟随
        _applyingStates = true; // 轮询回填期间不把属性变化当成用户拖动，避免滑杆反向下发
        try
        {
            foreach (var d in _allDevices)
            {
                if (!d.IsOnline || d.PendingUntilMs > now)
                {
                    // 掉线期间工作进度不可信：清掉上一拍状态，重新上线后不误报「已完成」
                    if (!d.IsOnline) _applianceCompletion.Reset(d.Did);
                    continue;
                }
                var changed = false;

                if (d.Channels.Count > 0)
                {
                    foreach (var ch in d.Channels)
                    {
                        // 先回填工作模式：无线 / 凌动按键的 on 只是翻动痕迹，不能当持久开关态
                        if (ch.ModePiid > 0 &&
                            map.TryGetValue((d.TargetDid, ch.Siid, ch.ModePiid), out var mv) && mv != null)
                        {
                            var mode = ToInt(mv);
                            if (ch.RelayMode != mode) ch.RelayMode = mode;
                        }

                        if (!map.TryGetValue((d.TargetDid, ch.Siid, ch.Piid), out var v)) continue;
                        if (v != null && !_lightStateKnown && d.IsLightLike && !ch.IsWirelessKey)
                            lightConfirmed = true;

                        if (ch.IsWirelessKey)
                        {
                            // 绑了真实设备的按键由下面的第二遍按被绑设备回填，不在这里清成 false
                            if (ch.IsBound) continue;
                            // 按键没有持久态：云端 on 只是「上一次翻到哪边」，不代表所控灯亮没亮
                            if (ch.IsOn)
                            {
                                ch.IsOn = false;
                                changed = true;
                            }
                            continue;
                        }

                        var on = v is true;
                        if (ch.IsOn != on)
                        {
                            ch.IsOn = on;
                            changed = true;
                        }
                    }
                    d.SyncOnFromChannels();
                }
                // 窗帘 / 开窗器的开关态只认开合度（下面那段按位置回填）：规格里若也有一条
                // 可写的 on，它的语义是「电机通断」而不是「拉开 / 拉上」，两条每拍互相覆盖，
                // 卡片底色和右侧按键就会跟着轮询一闪一闪
                else if (d.HasPower && !d.IsCurtainLike &&
                         map.TryGetValue((d.TargetDid, d.PowerSiid, d.PowerPiid), out var v))
                {
                    if (v != null && !_lightStateKnown && d.IsLightLike) lightConfirmed = true;
                    var on = v is true;
                    if (d.IsOn != on)
                    {
                        d.IsOn = on;
                        changed = true;
                        // 另一台空调从关到开：回填完这一拍，桌面空调卡要跟着切过去
                        if (d.IsAc && on && !Equals(d.Did, SelectedDesktopAcValue)) wokeAc = d;
                    }
                }

                // 窗帘开合度回读：手机 / 遥控器把窗帘拉开后，本机不点也要跟上；
                // 本地正在跑开合动画时画面归动画管，不拿云端可能落后的读数来回拽。
                // 停稳判断（运动中读到的是旧位置）收在 CurtainSettle 里。
                // 多电机窗帘每条分控各读各的位置，左帘拖动不会把右帘的画面也拽走。
                if (d.IsCurtainLike)
                {
                    if (d.CurtainSchema is { IsMultiMotor: true } multi)
                    {
                        foreach (var ch in multi.Channels)
                        {
                            if (!ch.HasPosition)
                            {
                                if (CurtainSettle.Expire(ch, now)) changed = true;
                                continue;
                            }
                            if (_curtainAnimator.IsRunning(ch.MotorKey)) continue;
                            if (map.TryGetValue((d.TargetDid, ch.PositionSiid, ch.PositionPiid), out var cpos) &&
                                cpos != null)
                            {
                                // 用户正拖着这条分控的滑杆（防抖提交还没发出）时别回填
                                var dragging = _curtainChannelTimers.ContainsKey(ch);
                                if (CurtainSettle.Apply(ch, Math.Clamp(ToInt(cpos), 0, 100), now,
                                        syncTarget: !dragging)) changed = true;
                            }
                            else if (CurtainSettle.Expire(ch, now))
                            {
                                changed = true;
                            }
                        }
                    }
                    else if (!_curtainAnimator.IsRunning(d.TargetDid))
                    {
                        var curtainKeys = DeviceStateReader.CurtainPositionKeys(d).ToList();
                        var readings = new List<int>();
                        foreach (var (ks, kp) in curtainKeys)
                            if (map.TryGetValue((d.TargetDid, ks, kp), out var cv) && cv != null)
                                readings.Add(Math.Clamp(ToInt(cv), 0, 100));
                        if (readings.Count > 0)
                        {
                            // 一机多扇窗（易慧家系统窗）：几路位置的均值就是整窗开度
                            var position = (int)Math.Round(readings.Average());
                            // 用户正拖着滑杆（防抖提交还没发出）时别回填，免得把旋钮从手指下拽走
                            var dragging = _curtainTargetTimer != null && ReferenceEquals(DrawerDevice, d);
                            if (CurtainSettle.Apply(d, position, now,
                                    syncTarget: !dragging)) changed = true;
                        }
                        else if (CurtainSettle.Expire(d, now))
                        {
                            // 位置一直读不回来：别让「打开中」挂到天荒地老
                            changed = true;
                        }
                    }
                }

                // 晾衣架高度回读：手机 / 遥控器把衣架动过，本机的读数要跟上
                if (d.IsAirer && d.AirerSchema is { HasPosition: true } airer &&
                    map.TryGetValue((d.TargetDid, airer.PositionSiid, airer.PositionPiid), out var apos) && apos != null)
                {
                    var pos = Math.Clamp(ToInt(apos), 0, 100);
                    if (Math.Abs(d.AirerPosition - pos) >= 1)
                    {
                        d.AirerPosition = pos;
                        changed = true;
                    }
                }

                // 音箱音量回读；拖动滑杆期间设备在抑制窗口内，不会走到这里。
                // 只能走小爱通道的音箱不回读 MIoT volume：那条属性写不进去，读数长期是旧值，
                // 拿它覆盖刚拖出来的音量，滑杆几秒后又会自己跳回去（音量由播放器状态回填）。
                if (d.IsSpeaker && d.SpeakerVolumeSiid > 0 && !_speakerVolumeMinaOnly.Contains(d.Did) &&
                    map.TryGetValue((d.TargetDid, d.SpeakerVolumeSiid, d.SpeakerVolumePiid), out var vv) && vv != null)
                {
                    var vol = Math.Clamp(ToInt(vv), 0, 100);
                    if (d.SpeakerVolume != vol) d.SpeakerVolume = vol;
                }

                // 播放状态回读：1 播放中、0 停止、2 暂停（规格里只有这个枚举，没有曲目文本属性）
                if (d.IsSpeaker && d.PlayingStateSiid > 0 &&
                    map.TryGetValue((d.TargetDid, d.PlayingStateSiid, d.PlayingStatePiid), out var ps) && ps != null)
                {
                    var state = ToInt(ps);
                    // 刚点过播放的音箱：云端要几秒才落定，老机型还会在起播瞬间回 0——
                    // 这期间别把按钮立刻翻回「播放」，否则会让人以为没点上、再点一次又把音乐从头重放
                    var settling = _speakerStartedAt.TryGetValue(d.Did, out var startedAt) &&
                                   Environment.TickCount64 - startedAt < 15_000;
                    if (!(settling && state != 1))
                    {
                        if (d.PlayingState != state) d.PlayingState = state;
                        var playing = state == 1;
                        if (d.IsPlaying != playing) d.IsPlaying = playing;
                    }
                }

                // 空调模式 / 目标温度 / 风速回读：桌面空调卡与抽屉共用设备实例，一处回填两处都跟着变
                if (ApplyAcState(d, map)) changed = true;

                // 卡片副标题外显读数：每拍按已缓存的文本重算，慢速读数不会中间消失
                if (ApplyCardMetrics(d, map)) changed = true;

                // 人体 / 人在传感器：有人无人的状态与照度，详情状态卡用
                ApplySensorState(d, map);

                // 水浸 / 烟雾 / 燃气：由正常转为报警时弹提醒
                ApplySafetyAlerts(d, map);

                // 家电（电饭煲 / 蒸烤箱 / 洗衣机 / 洗碗机…）：回填工作状态，工作中转完成时弹提醒
                ApplyApplianceWork(d, map);

                // 瞬时功率：规格里有 electric-power 的设备（插座、空调、浴霸……）都回读，
                // 首页用电卡按它求和；跟卡片副标题上勾没勾「功率」无关
                if (ApplyPowerReading(d, map)) changed = true;

                // 运行时段记账：只按开机那段算功率，待机与关机的时间不进分母
                TrackEnergySession(d);

                // 用水设备的水表 / 水流量 / 水温 / TDS：首页用水卡靠这份读数攒历史
                if (ApplyWaterReading(d, map)) changed = true;

                // 空气读数：规格里有 pm2.5 / hcho 这类属性的设备，不管是快拍（卡片外显里勾了）
                // 还是慢拍（每 4 拍补读一次）回来的值，都记进 AirReadings 供首页小卡使用
                if (ApplyAirReadings(d, map)) airTouched = true;

                // 抽屉顶部读数卡
                if (ReferenceEquals(d, DrawerDevice)) UpdateDrawerMetricTiles(d, map);

                // 浴霸常用功能状态（模式枚举 / bool）回填，顶部按钮与列表页同步
                if (d.IsBathHeater) d.ApplyBathStates(map);
                // 电子围栏：设备群与成员设备的在线状态 / 时长回填
                if (d.FenceSchema is { Valid: true }) d.ApplyFenceStates(map);

                if (includeMetrics)
                {
                    // 温湿度是环境概览与趋势卡的输入，不能被「卡片上显不显示」绑住：
                    // 即使用户在详情里把湿度从设备卡上关掉，这里照样回填读数
                    if (ApplyEnvReading(d, map)) changed = true;

                    var consChanged = false;
                    foreach (var c in d.Consumables)
                    {
                        if (!map.TryGetValue((d.TargetDid, c.Siid, c.Piid), out var cv) || cv == null) continue;
                        // 负数（-1）是第三方离线时「这一项读不到」的哨兵：清回未知，不能当成 0% 或沿用旧值
                        var rawPercent = ToInt(cv);
                        var pct = rawPercent < 0 ? -1 : Math.Clamp(rawPercent, 0, 100);
                        if (c.Percent != pct)
                        {
                            c.Percent = pct;
                            consChanged = true;
                        }
                    }
                    if (consChanged)
                    {
                        d.RefreshConsumableFlags();
                        consumablesTouched = true;
                    }
                }
                if (ReferenceEquals(d, DrawerDevice)) ApplySpecValues(d, map);
                if (ReferenceEquals(d, DrawerDevice) && d.HasAuxLights) d.ApplyAuxLightStates(map);
                touched |= changed;
            }

            // 第二遍：绑定了真实设备的按键，按被绑定设备的亮灭回填。
            // 被绑定设备在上面的循环里已经是最新值，这一遍只做映射，不再发请求。
            foreach (var d in _allDevices)
            {
                if (d.Channels.Count == 0) continue;
                var boundChanged = false;
                foreach (var ch in d.Channels)
                {
                    if (ch.BoundDevice is not { } bound) continue;
                    if (ch.IsOn == bound.IsOn) continue;
                    ch.IsOn = bound.IsOn;
                    boundChanged = true;
                }
                if (!boundChanged) continue;
                d.SyncOnFromChannels();
                touched = true;
            }
            // 只有这一拍真的读到了灯的开/关值，才认定开关状态可信：
            // 缓存里不带状态、没回包或兜底 siid 读回空值都不算——否则首拍假值会先把灯泡点亮一次，
            // 等规格解析后用真 iid 校正再灭，正是要消掉的那一下闪。
            var armingNow = lightConfirmed && !_lightStateKnown;
            if (lightConfirmed) _lightStateKnown = true;
            if (touched) UpdateStats();
            else if (armingNow) SyncRoomLightBulbs();
            // 空气读数在快拍里也能到货：变了就单独刷一次小卡，不用等下一拍慢速重算；
            // 但小卡属于「数据看板」，开了「更新频率」时要跟着看板的节奏走
            if (airTouched && BoardRefreshDue(DateTime.Now)) RefreshAirCards();
            if (includeMetrics)
            {
                RecomputeEnvironment();
                if (consumablesTouched) RebuildConsumables();
            }

            // 桌面空调卡跟随：另一台刚开机就切过去；换代后第一拍再兜一次「已有空调在跑」的对齐
            if (wokeAc != null)
            {
                _desktopAcFollowSettled = true;
                FollowRunningAc(wokeAc);
            }
            else
            {
                SettleDesktopAcFollow();
            }
        }
        finally
        {
            _applyingStates = false;
        }
    }

    /// <summary>
    /// 卡片副标题外显读数：按设备类型取用户选定的字段（插座默认功率，其余默认温湿度）。
    /// 读到新值就更新缓存，再用缓存重新拼副标题——温湿度每 4 拍才读一次，
    /// 靠缓存才能在中间几拍里保留读数而不闪没。
    /// </summary>
    private bool ApplyCardMetrics(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var spec = d.Spec;
        if (spec == null)
        {
            // 第三方扫地机没有米家规格：卡片只挂本地回读的电量，别的读数一概没有
            return d.IsVacuum && RebuildCardSubtitle(d);
        }
        var names = CardMetricsCatalog.EffectiveNames(d);
        var changed = false;

        foreach (var name in names)
        {
            // 中控屏的整机/回路功耗不往卡片上挂，旧配置里勾过也不再显示
            if (CardMetricsCatalog.IsControlPanel(d) && CardMetricsCatalog.IsPowerMetric(name)) continue;
            var prop = CardMetricsCatalog.FindSelectedMetric(d, name);
            if (prop == null) continue;
            var metricKey = CardMetricsCatalog.StandardMetricName(prop.Name) ?? name;
            var hasRaw = map.TryGetValue((d.TargetDid, prop.Siid, prop.Piid), out var raw) && raw != null;

            // 计数器不可信的设备（第三方插座会归零）：卡片上同样显示今天的电量，
            // 别在主界面留一个 0.01 度的假底数
            if (metricKey == "power-consumption" && UseDailyEnergy(d)
                && _cloudEnergy.TryGetValue(d.TargetDid, out var cloud) && cloud.HasData)
            {
                var dailyText = FormatDailyKwh(cloud.TodayKwh
                    * EnergyScaleStore.RatioOf(d.TargetDid, EnergyStatsService.AppliedScaleOf(d)));
                if (!d.CardMetricTexts.TryGetValue(metricKey, out var oldDaily) || oldDaily != dailyText)
                {
                    d.CardMetricTexts[metricKey] = dailyText;
                    changed = true;
                }
                continue;
            }

            if (!hasRaw) continue;

            // 有人 / 无人是状态量（bool 或枚举），按「有人」「无人」上卡片，不走数值格式化
            if (metricKey == CardMetricsCatalog.PresenceMetric)
            {
                var presenceText = CardMetricsCatalog.FormatPresence(prop, raw);
                if (presenceText.Length > 0 &&
                    (!d.CardMetricTexts.TryGetValue(metricKey, out var oldPresence) || oldPresence != presenceText))
                {
                    d.CardMetricTexts[metricKey] = presenceText;
                    changed = true;
                }
                continue;
            }

            // 接触状态是布尔量（true = 磁铁贴合 / 门窗关闭），同样不走数值格式化
            if (metricKey == CardMetricsCatalog.ContactMetric)
            {
                var contactText = CardMetricsCatalog.FormatRaw(prop, raw);
                if (contactText.Length > 0 &&
                    (!d.CardMetricTexts.TryGetValue(metricKey, out var oldContact) || oldContact != contactText))
                {
                    d.CardMetricTexts[metricKey] = contactText;
                    changed = true;
                }
                continue;
            }

            // 水浸 / 烟雾 / 燃气：状态量给一句中文（漏水 / 正常、报警 / 正常、漏气报警……）
            if (CardMetricsCatalog.IsSafetyStateMetric(metricKey))
            {
                var stateText = CardMetricsCatalog.FormatStateText(metricKey, prop, raw);
                if (stateText.Length > 0 &&
                    (!d.CardMetricTexts.TryGetValue(metricKey, out var oldState) || oldState != stateText))
                {
                    d.CardMetricTexts[metricKey] = stateText;
                    changed = true;
                }
                continue;
            }

            var value = ToDouble(raw);
            // 路由器的网速：缓存固件原值，倍率设置中心改完不用等下一拍就能重排
            if (metricKey == "download-speed")
                d.DownloadKbps = CardMetricsCatalog.RawValue(prop, raw);
            else if (metricKey == "upload-speed")
                d.UploadKbps = CardMetricsCatalog.RawValue(prop, raw);
            var text = CardMetricsCatalog.FormatRaw(prop, raw,
                EnergyScaleStore.RatioOf(ScaleKind.Network, d.TargetDid));
            // 路由器下载 / 上传两枚标签都是「数字 + 单位」：套上 ↑ / ↓，卡片上一眼分清方向
            text = CardMetricsCatalog.TagText(metricKey, text);
            // 电水壶 / 鱼缸报的是水温，卡片上单写「55℃」会被当成室温
            if ((d.IsKettle || d.IsFishTank) && metricKey == "temperature") text = $"水温 {text}";
            if (!d.CardMetricTexts.TryGetValue(metricKey, out var old) || old != text)
            {
                d.CardMetricTexts[metricKey] = text;
                changed = true;
            }

            if (metricKey == "temperature")
            {
                // 热水器/净水器/电水壶/鱼缸的 temperature 是水温：记到 WaterTempC，不能混进室温
                if (d.IsWaterDevice || d.IsKettle || d.IsFishTank) d.WaterTempC = value;
                else d.TemperatureC = CardMetricsCatalog.NormalizeTemperature(value);
            }
            else if (metricKey is "relative-humidity" or "humidity")
                d.Humidity = CardMetricsCatalog.NormalizeHumidity(value);
        }

        return changed | RebuildCardSubtitle(d);
    }

    /// <summary>
    /// 按当前外显配置重拼卡片副标题：只认选中的读数，顺手把缓存里已经不再外显的键剔掉
    /// （悬停提示读的是整份缓存，留着会让关掉的读数继续挂在提示里）。
    /// 轮询回填和「详情里改读数开关」都走这一个口径，改完当即生效，不用等下一拍。
    /// </summary>
    private static bool RebuildCardSubtitle(MijiaDevice d)
    {
        var names = CardMetricsCatalog.EffectiveNames(d);
        // 副标题顺序跟详情页那排读数卡一致（左→右），不看点击先后；
        // 候选里没有的旧名字仍按存储顺序补在后面，不让已配好的读数静默消失
        var ordered = new List<string>(names.Count);
        foreach (var p in CardMetricsCatalog.Candidates(d))
        {
            var key = CardMetricsCatalog.MetricKeyFor(d, p);
            if (names.Contains(key) && !ordered.Contains(key)) ordered.Add(key);
        }
        foreach (var name in names)
        {
            if (CardMetricsCatalog.IsControlPanel(d) && CardMetricsCatalog.IsPowerMetric(name)) continue;
            if (!ordered.Contains(name)) ordered.Add(name);
        }

        var stale = d.CardMetricTexts.Keys.Where(k => !ordered.Contains(k)).ToList();
        foreach (var k in stale) d.CardMetricTexts.Remove(k);

        var parts = new List<string>(ordered.Count);
        foreach (var name in ordered)
            if (d.CardMetricTexts.TryGetValue(name, out var t) && t.Length > 0)
                parts.Add(t);
        // 扫地机卡片排在最前挂电量：米家与第三方的电量都汇总在 BatteryPercent，第三方没有规格也得能看见
        if (d.IsVacuum && d.BatteryPercent >= 0) parts.Insert(0, $"电量 {d.BatteryPercent}%");

        // 卡片副标题只有一行，段间用「·」紧连（两边不留空格）—— 只用于悬停提示与旧口径；
        // 卡面上真正逐枚排的是 CardMetricTags，标签换行时整枚下移，不会把读数截成两半
        var text2 = string.Join("·", parts);
        var tagsChanged = SyncCardMetricTags(d, parts);
        if (d.MetricsText == text2) return tagsChanged;
        d.MetricsText = text2;
        return true;
    }

    /// <summary>把读数标签同步成当前外显的那几项；顺序没变就不动集合，免得每拍轮询都重建一遍标签控件。</summary>
    private static bool SyncCardMetricTags(MijiaDevice d, List<string> parts)
    {
        if (d.CardMetricTags.Count == parts.Count)
        {
            var same = true;
            for (var i = 0; i < parts.Count; i++)
                if (!string.Equals(d.CardMetricTags[i], parts[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            if (same) return false;
        }

        d.CardMetricTags.Clear();
        foreach (var part in parts) d.CardMetricTags.Add(part);
        // 读数标签三枚以上就放不下一行带房间名的了：卡片上让出房间，把宽度留给读数
        d.ShowCardRoom = parts.Count < 3;
        return true;
    }

    /// <summary>
    /// 温湿度单独回填：读写口径与卡片副标题无关，只认规格里有没有这两个属性。
    /// 环境概览、首页趋势卡都读 <see cref="MijiaDevice.TemperatureC"/> / <see cref="MijiaDevice.Humidity"/>，
    /// 所以用户在详情里把湿度从设备卡上关掉，也不该让这两处断粮。
    /// </summary>
    private static bool ApplyEnvReading(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var spec = d.Spec;
        if (spec == null) return false;

        // 热水器/净水器只有水温、电水壶与鱼缸的也是水温：环境概览与温度趋势不该被一壶开水或鱼缸水温拉高
        if (d.IsWaterDevice || d.IsKettle || d.IsFishTank) return false;

        var changed = false;

        if (spec.FindAmbientMetric("temperature") is { } tp &&
            map.TryGetValue((d.TargetDid, tp.Siid, tp.Piid), out var tr) && tr != null)
        {
            var t = CardMetricsCatalog.NormalizeTemperature(ToDouble(tr));
            if (d.TemperatureC != t)
            {
                d.TemperatureC = t;
                changed = true;
            }
        }

        var hp = spec.FindAmbientMetric("relative-humidity") ?? spec.FindAmbientMetric("humidity");
        if (hp != null &&
            map.TryGetValue((d.TargetDid, hp.Siid, hp.Piid), out var hr) && hr != null)
        {
            var h = CardMetricsCatalog.NormalizeHumidity(ToDouble(hr));
            if (d.Humidity != h)
            {
                d.Humidity = h;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 空气读数回填：规格里能报 PM2.5 / PM10 / 甲醛 / TVOC / 二氧化碳的设备，
    /// 把原始值归一成卡片口径（甲醛统一折成 mg/m³；TVOC 是米家 VOC 指数，原样保留）后
    /// 记进 <see cref="MijiaDevice.AirReadings"/>。
    /// 跟卡片外显配置无关：首页那排空气小卡统一读这份，用户在设备卡上没勾甲醛也照读。
    /// </summary>
    private static bool ApplyAirReadings(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var spec = d.Spec;
        if (spec == null) return false;

        var changed = false;
        foreach (var (metric, prop) in AirMetrics.Props(spec))
        {
            if (!map.TryGetValue((d.TargetDid, prop.Siid, prop.Piid), out var raw) || raw == null) continue;

            var value = AirMetrics.Normalize(metric, prop, ToDouble(raw));
            if (d.AirReadings.TryGetValue(metric.Standard, out var old) && Math.Abs(old - value) < 0.0005)
                continue;

            d.AirReadings[metric.Standard] = value;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 用电读数单独回填：瞬时功率认 electric-power（W）；空调、浴霸这类只有
    /// power-consumption（累计耗电量，kWh）的，读它的计数器，交给历史按差值算电量。
    /// 首页用电卡的全屋叠加靠它，所以不受「卡片副标题上勾没勾功率」影响——
    /// 这些设备默认只显示温湿度，以前连功率都没被请求过，全屋用电因此漏了一截。
    /// </summary>
    private static bool ApplyPowerReading(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var spec = d.Spec;
        if (spec == null) return false;

        // 中控屏的功耗读数是整机/回路总功率，不是它控的那几路灯，不能进全屋用电；
        // 顺手清掉之前版本已经读到缓存里的值，避免旧的 119W / 3 度继续挂在设备上
        if (CardMetricsCatalog.IsControlPanel(d))
        {
            var had = d.PowerWatts.HasValue || d.EnergyKwh.HasValue;
            d.PowerWatts = null;
            d.EnergyKwh = null;
            return had;
        }

        var changed = false;

        if ((spec.FindMetric("electric-power") ?? spec.FindProp("electric-power")) is { } prop &&
            map.TryGetValue((d.TargetDid, prop.Siid, prop.Piid), out var raw) && raw != null)
        {
            // 与 FormatValue 的口径一致：打包属性先取 bit 段；kW / 0.01W 的倍率都在 ValueScale 里
            var value = prop.Decode(ToDouble(raw)) * prop.ValueScale;
            var watts = value;
            if (d.PowerWatts is not { } oldW || Math.Abs(oldW - watts) >= 0.01)
            {
                d.PowerWatts = watts;
                changed = true;
            }
        }

        if ((spec.FindMetric("power-consumption") ?? spec.FindProp("power-consumption")) is { } counter &&
            map.TryGetValue((d.TargetDid, counter.Siid, counter.Piid), out var craw) && craw != null)
        {
            // 计数器是整数：多数插座按 0.01 度、少数按瓦时编码（规格描述里写明）。
            // 按规格给出的倍率折算成度，否则累计电量会被放大 100 / 1000 倍。
            var kwh = counter.Decode(ToDouble(craw)) * counter.UnitScale;
            if (d.EnergyKwh is not { } oldKwh || Math.Abs(oldKwh - kwh) >= 0.001)
            {
                d.EnergyKwh = kwh;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 运行时段记账（空调、浴霸这类只有累计电量的设备）：开机那一刻记下起点电量与时刻，
    /// 关机时结算这一段运行的平均功率。计数器是批量上报的，短段会算出虚高的数，
    /// 所以详情里「查一下」只用够长的运行段，短段回落到本地逐小时折算。
    /// </summary>
    private static void TrackEnergySession(MijiaDevice d)
    {
        if (!d.HasEnergyCounter || d.EnergyKwh is not { } kwh) return;
        var now = DateTime.Now;

        if (!d.IsOn)
        {
            if (d.RunStartedAt is { } started)
            {
                if (d.RunStartKwh is { } startKwh && kwh > startKwh)
                {
                    var hours = (now - started).TotalHours;
                    if (hours >= MinPowerSpanHours)
                        d.LastRunWatts = (kwh - startKwh) / hours * 1000;
                }
                d.LastRunStart = started;
                d.LastRunEnd = now;
                d.RunStartedAt = null;
                d.RunStartKwh = null;
            }
            return;
        }

        // 开机后的第一拍：把当前读数当起点。这之前的用电不归这一段（应用可能刚启动）
        if (d.RunStartedAt is null)
        {
            d.RunStartedAt = now;
            d.RunStartKwh = kwh;
        }
    }

    /// <summary>折算运行功率的最短运行段：再短的话计数器的一次批量上报就能把数抬到几倍。</summary>
    private const double MinPowerSpanHours = 0.25;

    /// <summary>
    /// 用水/水质读数：热水器的本次用水、单次用水记录、水流量、水温与进水温度；
    /// 净水器的累计制水（cumu-flow-out，毫升折升）与进出水 TDS。
    /// 每拍都读：单次用水一变就累进合成水表，历史采样按合成水表的差值算用量。
    /// </summary>
    private static bool ApplyWaterReading(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        var spec = d.Spec;
        if (spec == null || !d.IsWaterDevice) return false;

        var changed = false;
        var isPurifier = d.CategoryName == "water-purifier";

        bool TryGet(SpecPropertyDef prop, out double value)
        {
            value = 0;
            if (!map.TryGetValue((d.TargetDid, prop.Siid, prop.Piid), out var raw) || raw == null) return false;
            value = ToDouble(raw);
            return true;
        }

        if (isPurifier)
        {
            if (spec.CumuOutProp is { } cumu && TryGet(cumu, out var ml))
            {
                var liters = Math.Round(CumuOutLiters(cumu, ml), 3);
                if (d.WaterLiters is not { } oldL || Math.Abs(oldL - liters) >= 0.001)
                {
                    d.WaterLiters = liters;
                    changed = true;
                }
            }
        }
        else
        {
            // water-level 是「本次用水升数」，用完就清零，不能直接当累计表；
            // 真正靠得住的是 usage-report 里的「单次用水」——每完成一次用水变一次，
            // 变化时把整次用量累进 WaterLiters（合成一个只增不减的水表）。
            if (spec.FindProp("water-level") is { } level && TryGet(level, out var sessionLiters))
            {
                if (d.SessionWaterLiters is not { } oldSession || Math.Abs(oldSession - sessionLiters) >= 0.1)
                {
                    d.SessionWaterLiters = sessionLiters;
                    changed = true;
                }
            }

            var single = spec.UsageWaterProp;
            if (single != null && TryGet(single, out var singleLiters))
            {
                if (!d.UsesSingleWater)
                {
                    // 从 water-level 兜底切到单次用水记录：只换口径，不把同一单重复加一遍
                    d.UsesSingleWater = true;
                    d.LastSingleWaterLiters = singleLiters;
                    if (!d.WaterMeterInit)
                    {
                        // 起基线：机器里存的上一单可能是今早用的，不把它算进「从此刻开始」的账
                        d.WaterMeterInit = true;
                        d.WaterLiters = 0;
                    }
                    changed = true;
                }
                else if (singleLiters > 0.01 &&
                         (d.LastSingleWaterLiters is not { } last || Math.Abs(last - singleLiters) >= 0.01))
                {
                    // 单次用水是「最后一单」的用量，不是累计值，换了一单就直接加这一单
                    d.WaterLiters = (d.WaterLiters ?? 0) + singleLiters;
                    d.LastSingleWaterLiters = singleLiters;
                    changed = true;
                }
            }

            // 用气：老机型 single-gas 按 0.001 m³ 上报，标准模板 gas-consumption 本身就是 m³，
            // 倍率由规格推出来；同样只在「洗完一单」后变化，变一次就把整单气量累进合成气表。
            var singleGas = spec.UsageGasProp;
            if (singleGas != null && TryGet(singleGas, out var singleGasRaw))
            {
                var gasM3 = Math.Round(singleGasRaw * spec.UsageGasToM3, 3);
                if (!d.GasMeterInit)
                {
                    d.GasMeterInit = true;
                    d.GasM3 = 0;
                    d.LastSingleGasM3 = gasM3;
                    if (d.SessionGasM3 is not { } oldGas || Math.Abs(oldGas - gasM3) >= 0.001)
                        d.SessionGasM3 = gasM3;
                    changed = true;
                }
                else
                {
                    if (d.SessionGasM3 is not { } oldGas || Math.Abs(oldGas - gasM3) >= 0.001)
                    {
                        d.SessionGasM3 = gasM3;
                        changed = true;
                    }
                    if (d.LastSingleGasM3 is null)
                    {
                        // 重启后气表从历史接上：第一次读数只对齐「上一单」，不重复加一次
                        d.LastSingleGasM3 = gasM3;
                        changed = true;
                    }
                    else if (gasM3 > 0.0005 &&
                             Math.Abs((d.LastSingleGasM3 ?? 0) - gasM3) >= 0.0005)
                    {
                        d.GasM3 = (d.GasM3 ?? 0) + gasM3;
                        d.LastSingleGasM3 = gasM3;
                        changed = true;
                    }
                }
            }
            else if (!d.UsesSingleWater && spec.FindProp("water-level") is { } fallback && TryGet(fallback, out var levelNow))
            {
                // 没有单次用水记录的老机型：退化成本次用水的正向增量，至少不会把清零算成负用水
                if (!d.WaterMeterInit)
                {
                    d.WaterMeterInit = true;
                    d.WaterLiters = 0;
                    d.LastSessionWaterLevelLiters = levelNow;
                    changed = true;
                }
                else
                {
                    var prev = d.LastSessionWaterLevelLiters ?? 0;
                    if (levelNow > prev)
                    {
                        d.WaterLiters = (d.WaterLiters ?? 0) + (levelNow - prev);
                        changed = true;
                    }
                    d.LastSessionWaterLevelLiters = levelNow;
                }
            }
            if (spec.WaterFlowProp is { } flow && TryGet(flow, out var flowRaw))
            {
                // 老机型的 discharge-water 按 0.1 L/min 上报，标准模板的 water-flow 直接是 L/min
                var lpm = Math.Round(flowRaw * (flow.Name == "discharge-water" ? 0.1 : 1), 1);
                if (d.WaterFlowLpm is not { } oldFlow || Math.Abs(oldFlow - lpm) >= 0.1)
                {
                    d.WaterFlowLpm = lpm;
                    changed = true;
                }
            }
            if (spec.InputWaterTempProp is { } input && TryGet(input, out var inputTemp))
            {
                if (d.InputWaterTempC is not { } oldIn || Math.Abs(oldIn - inputTemp) >= 0.1)
                {
                    d.InputWaterTempC = inputTemp;
                    changed = true;
                }
            }
            // 工作状态只认热水器主服务里那一个 status（换气/增压服务也各有 status，不能混）
            var status = spec.Properties.FirstOrDefault(p =>
                p.Readable && p.Name == "status" && p.ServiceName == "water-heater");
            if (status != null && TryGet(status, out var st))
            {
                var state = (int)st;
                if (d.WaterStatus != state)
                {
                    d.WaterStatus = state;
                    changed = true;
                }
            }
        }

        // 两类设备都可能把水温放在 temperature 里；usage-report 里那条是「记录时的水温」，不能顶替当前水温
        var tempProp = spec.Properties.FirstOrDefault(p =>
                p.Readable && p.Name == "temperature" && p.ServiceName == "water-heater")
            ?? spec.FindProp("temperature");
        if (tempProp is { } temp && TryGet(temp, out var waterTemp))
        {
            if (d.WaterTempC is not { } oldT || Math.Abs(oldT - waterTemp) >= 0.1)
            {
                d.WaterTempC = waterTemp;
                changed = true;
            }
        }

        if (isPurifier)
        {
            if (spec.FindProp("tds-out") is { } tdsOut && TryGet(tdsOut, out var outTds))
            {
                if (d.TdsOut is not { } oldOut || Math.Abs(oldOut - outTds) >= 1)
                {
                    d.TdsOut = outTds;
                    changed = true;
                }
            }
            if (spec.FindProp("tds-in") is { } tdsIn && TryGet(tdsIn, out var inTds))
            {
                if (d.TdsIn is not { } oldIn || Math.Abs(oldIn - inTds) >= 1)
                {
                    d.TdsIn = inTds;
                    changed = true;
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// 净水器累计制水量折成升：规格写 mL 的按千分位折，写 L 的直接用；
    /// 老的 cumu-flow-out 一向按毫升上报（规格里常不写单位），较新的
    /// accumulated-pure-water-output 多数按升；pure-water-output 规格本身就按毫升上报，
    /// 没写单位也按毫升算（它是整数计数器，按升上报连一杯水都记不下）；
    /// 其余没写单位又大得离谱的按毫升兜底。
    /// </summary>
    internal static double CumuOutLiters(SpecPropertyDef p, double raw)
    {
        var unit = (p.Unit ?? "").ToLowerInvariant();
        if (unit.Contains("ml") || unit.Contains("毫升")) return raw / 1000;
        if (unit.Contains("m³") || unit.Contains("立方米")) return raw * 1000;
        if (unit is "l" || unit.Contains("升")) return raw;
        if (p.Name is "cumu-flow-out" or "pure-water-output") return raw / 1000;
        // 家用净水器一辈子也就几万升，上十万的数只可能是毫升
        return raw > 200_000 ? raw / 1000 : raw;
    }

    /// <summary>把轮询到的空调模式 / 目标温度 / 风速回填到设备实例（与规格面板无关的三态直读）。</summary>
    private bool ApplyAcState(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (d.IsAc && d.AcSchema is { Valid: true } s)
        {
            var changed = false;
            if (s.ModePiid > 0 && map.TryGetValue((d.TargetDid, s.ModeSiid, s.ModePiid), out var mv) && mv != null)
            {
                var mode = ToInt(mv);
                if (d.AcMode != mode) { d.AcMode = mode; changed = true; }
            }
            if (s.TempPiid > 0 && map.TryGetValue((d.TargetDid, s.TempSiid, s.TempPiid), out var tv) && tv != null)
            {
                var temp = ToDouble(tv);
                if (Math.Abs(d.AcTargetTemp - temp) > s.TempStep / 2) { d.AcTargetTemp = temp; changed = true; }
            }
            if (s.FanPiid > 0 && map.TryGetValue((d.TargetDid, s.FanSiid, s.FanPiid), out var fv) && fv != null)
            {
                var fan = ToInt(fv);
                if (d.AcFanLevel != fan) { d.AcFanLevel = fan; changed = true; }
            }
            return changed;
        }
        return false;
    }

    private void ApplySpecValues(MijiaDevice d,
        Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        foreach (var vm in DrawerSpecAdvancedGroups.SelectMany(g => g.Items))
        {
            if (_specCommitTimers.ContainsKey(vm)) continue; // 拖动中的滑杆不被轮询拽回
            if (map.TryGetValue((d.TargetDid, vm.Def.Siid, vm.Def.Piid), out var v))
                vm.Load(v);
        }
        // 喂食器首屏状态行（喂食状态 / 充电中）
        foreach (var vm in DrawerFeederStatusProps)
        {
            if (map.TryGetValue((d.TargetDid, vm.Def.Siid, vm.Def.Piid), out var v))
                vm.Load(v);
        }
        // 模式 / 光效的选中态跟着轮询回读走
        d.ApplyLightChoiceValues(map);
        // 路由器的常用开关与连接状态
        d.ApplyRouterStates(map);
        // 电饭煲 / 电热水壶的工作状态、温度、剩余时间与控制参数
        d.ApplyCookingStates(map);
        // 电暖器 / 暖风机：目标温度与模式
        d.ApplyHeaterStates(map);
    }

    private static int ToInt(object? v) => v switch
    {
        int i => i,
        double d => (int)d,
        long l => (int)l,
        string s when int.TryParse(s, out var i) => i,
        _ => 0
    };

    private static double ToDouble(object? v) => v switch
    {
        double d => d,
        int i => i,
        long l => l,
        string s when double.TryParse(s, out var d) => d,
        _ => 0
    };

    /// <summary>
    /// 第三方设备的产品图：品牌云端下发了逐台图片就用它（三家目前都不提供），
    /// 否则按品类铺一张通用产品图（空调 / 洗衣机 / 干衣机 / 蒸烤箱 / 扫地机 /
    /// 灯 / 插座 / 开关 / 净化器 / 风扇），品类没收录的继续用矢量图标。
    /// </summary>
    private async Task LoadThirdPartyIconsAsync(List<MijiaDevice> devices)
    {
        var thirdParty = devices.Where(d => ThirdPartyHub.Instance.Handles(d.Did)).ToList();
        if (thirdParty.Count == 0) return;

        // 1) 先铺品类通用产品图（格力空调、涂鸦灯 / 插座 / 开关 / 风扇等）：图随包内置、按品类常驻内存缓存，
        //    不等云端逐台图下载，开关按通道数取单开 / 双开 / 三开 / 四开的图；非开关品类建投影时已经铺过
        var artApplied = 0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var d in thirdParty)
            {
                var isSwitch = string.Equals(d.ThirdPartyCategory, "switch", StringComparison.OrdinalIgnoreCase);
                if (!isSwitch && d.Icon != null) continue;
                var art = isSwitch
                    ? ThirdPartyCategoryArt.GetSwitch(d.Channels.Count)
                    : ThirdPartyCategoryArt.Get(d.ThirdPartyCategory);
                if (art is null || ReferenceEquals(d.Icon, art)) continue;
                d.Icon = art;
                artApplied++;
            }
        });

        // 2) 云端逐台图优先：品牌云端下发了逐台图片就用它（有磁盘缓存），同一张图按 URL 分组一次取多台共用；
        //    下载回来后覆盖品类图
        var byUrl = thirdParty
            .Where(d => !string.IsNullOrWhiteSpace(d.ThirdPartyIconUrl))
            .GroupBy(d => d.ThirdPartyIconUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
        using (var gate = new SemaphoreSlim(3))
        {
            try
            {
                await Task.WhenAll(byUrl.Select(async g =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var bmp = await MijiaIconService.GetFromUrlAsync(g.Key!, g.Key!);
                        if (bmp == null) return;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            foreach (var d in g) d.Icon = bmp;
                        });
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }
            catch (Exception ex)
            {
                Log($"第三方设备图读取失败：{ex.Message}");
            }
        }

        Services.RuntimeDiagnostics.Note($"thirdparty icons devices={thirdParty.Count} cloud={byUrl.Count} art={artApplied}");
    }

    /// <summary>
    /// 按型号取真机图回填卡片。型号数量有限且同型号共用一张图，所以先按 model 分组，
    /// 并发限制在 5，避免几十个型号同时打产品库。
    /// </summary>
    private async Task LoadIconsAsync(List<MijiaDevice> devices)
    {
        // 第三方品牌云端下发了设备图时先铺上（目前只有型号没有图，这段就是空转）
        await LoadThirdPartyIconsAsync(devices);

        // 第三方设备的型号不在米家产品库里，去查只会白打接口，卡片用矢量图标
        var groups = devices
            .Where(d => !ThirdPartyHub.Instance.Handles(d.Did))
            .GroupBy(d => d.Model).Where(g => !string.IsNullOrEmpty(g.Key)).ToList();

        // 型号 → 拟物图地址：走米家 App 同款的产品配置接口，整批一次问齐（每批最多 100 个型号）。
        // 内置型号快照没有收录的新设备（trytogo 这类三方灯具），靠这里拿到它们自己的产品图。
        var onlineIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var client = _client;
        if (client != null && groups.Count > 0)
        {
            try
            {
                onlineIcons = await client.GetProductIconUrlsAsync(groups.Select(g => g.Key));
            }
            catch (Exception ex)
            {
                Log($"产品图地址获取失败：{ex.Message}");
            }
        }
        Task<string?> ResolveOnline(string model) =>
            Task.FromResult(onlineIcons.TryGetValue(model, out var url) ? url : null);

        using var gate = new SemaphoreSlim(5);
        var ok = 0;
        try
        {
            await Task.WhenAll(groups.Select(async g =>
            {
                await gate.WaitAsync();
                try
                {
                    // 设备下发的封面（devPicInfo.logo / 设备列表 icon / 更换图标目录）只在
                    // 型号产品图全都没有时兜底：第三方开关常被下发通用分类图标，会顶掉真机图。
                    // 同型号多台共用第一张，用户给单台换过封面时以那台为准
                    var preferredIcon = g.Select(d => d.CustomIconUrl)
                        .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
                    var bmp = await MijiaIconService.GetAsync(g.Key, preferredIcon, ResolveOnline);
                    if (bmp == null) return;
                    ok++;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        foreach (var d in g) d.Icon = bmp;
                        // 自动化卡片的设备图标链跟着换成真机图
                        RefreshAutomationIconChains();
                        // 编辑弹窗开着时同步刷新卡片图标（打开时可能还没取到产品图）
                        if (IsHotkeyEditorOpen) RefreshDraftStepDetails();
                    });
                }
                finally
                {
                    gate.Release();
                }
            }));
            if (ok > 0) Log($"已匹配 {ok}/{groups.Count} 个型号的产品图标");
        }
        catch (Exception ex)
        {
            Log($"读取设备图标失败：{ex.Message}");
        }

        // 冷拉取这一路解出来的大缓冲（产品图原图像素、HTTP 字节、规格 JSON）全是一次性垃圾，
        // 又都落在大对象堆上——GC 默认既不压缩 LOH，也不会马上把提交内存还给系统，进程就停在
        // 加载峰值不动。这里收一次，顺带强制压缩 LOH，把虚高的常驻内存压回真实用量。
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        // Aggressive 模式在 .NET 中强制要求 blocking:true，否则会抛 ArgumentException；
        // 该调用在丢弃的 Task 内，异常一旦冒出就成了未观察异常，最终在 finalizer 线程 rethrow 拖崩进程。
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true);
    }

    private async Task LoadScenesAsync()
    {
        if (_client == null) return;
        // 切家后旧请求才回来的话直接丢掉，否则会把上一家的场景刷上屏
        var homeIdAtStart = SelectedHome?.Id;
        var scenes = new List<MijiaScene>();
        try
        {
            // 一次拿全：手动场景 + 自动化 + 各自的动作/触发条件（见 MijiaClient.GetSceneBundleAsync）
            scenes = await _client.GetSceneBundleAsync();
        }
        catch (Exception ex)
        {
            Log($"拉取场景失败：{ex.Message}");
        }

        if (!string.Equals(SelectedHome?.Id ?? "", homeIdAtStart ?? "", StringComparison.Ordinal))
        {
            Log("场景结果已过期（期间切换了家庭），丢弃");
            return;
        }

        _sceneIndex.Rebuild(scenes);
        _scenesLoadedOnce = true;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _scenes = scenes;

            RenderSceneLists(scenes);

            UpdateDrawerScenes();
            RaiseSceneCounters();
            // 场景列表刚换过：展示集合同步套一次当前关键词
            ApplySceneFilter();
            UpdateStats();
            // 快捷键的目标名 / 自动化启停态跟着场景一起刷新
            RefreshHotkeyViews();
        });
    }

    /// <summary>
    /// 按当前家庭铺场景 / 自动化卡片。
    /// _scenes 保留全账号的（快捷键、桌面组件要跨家找目标），列表只显示当前家的，
    /// 否则切家之后自动化里还挂着别的家的一堆场景。
    /// </summary>
    private void RenderSceneLists(List<MijiaScene> scenes)
    {
        var homeId = SelectedHome?.Id;
        var visible = string.IsNullOrEmpty(homeId)
            ? scenes
            : scenes.Where(s => string.Equals(s.HomeId, homeId, StringComparison.Ordinal)).ToList();

        SceneItems.Clear();
        AutomationItems.Clear();
        // 拖过就按手动顺序铺，没拖过按创建时间倒序（新建的卡片放上面）；解析不了时间戳的按 0 沉底
        var i = 0;
        foreach (var s in OrderScenes(visible.Where(x => !x.IsAutomation), automation: false))
            SceneItems.Add(SceneCardItem.Wrap(s, i++));
        i = 0;
        foreach (var s in OrderScenes(visible.Where(x => x.IsAutomation), automation: true))
            AutomationItems.Add(SceneCardItem.Wrap(s, i++));

        RebuildAutomationMeta();
        RefreshAutomationIconChains();
    }

    /// <summary>
    /// 自动化卡片下方的设备图标链：触发设备 → 动作设备（米家同款表达）。
    /// 设备真机图异步回填后再刷一遍，刚上屏时先用线性图标占位。
    /// </summary>
    private void RefreshAutomationIconChains()
    {
        var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        var byName = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        foreach (var device in _allDevices)
        {
            if (!string.IsNullOrEmpty(device.Did))
            {
                byDid[device.Did] = device;
                var dot = device.Did.LastIndexOf(".s", StringComparison.Ordinal);
                if (dot > 0) byDid.TryAdd(device.Did[..dot], device);
            }
            if (!string.IsNullOrEmpty(device.Name)) byName.TryAdd(device.Name, device);
        }

        MijiaDevice? Find(string? did, string? name)
        {
            if (!string.IsNullOrWhiteSpace(did))
            {
                if (byDid.TryGetValue(did, out var hit)) return hit;
                var dot = did.LastIndexOf(".s", StringComparison.Ordinal);
                if (dot > 0 && byDid.TryGetValue(did[..dot], out var parent)) return parent;
            }
            return !string.IsNullOrWhiteSpace(name) && byName.TryGetValue(name, out var byN) ? byN : null;
        }

        foreach (var card in AutomationItems) card.RebuildIconChain(Find);
        foreach (var card in DrawerAutomations) card.RebuildIconChain(Find);
    }

    /// <summary>
    /// 预计算每条自动化的分组与排序键。分类要看设备型号 / 名称，而设备清单换代的时机比场景多，
    /// 所以跟着场景列表一起算，搜索时不重复判断。
    /// </summary>
    private void RebuildAutomationMeta()
    {
        _automationMeta.Clear();

        // did → 设备：完整 did 与去掉 .sN 的父 did 都收，触发报文里两种写法都有
        var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        foreach (var device in _allDevices)
        {
            if (string.IsNullOrEmpty(device.Did)) continue;
            byDid[device.Did] = device;
            var dot = device.Did.LastIndexOf(".s", StringComparison.Ordinal);
            if (dot > 0) byDid.TryAdd(device.Did[..dot], device);
        }

        MijiaDevice? Find(string? did)
        {
            if (string.IsNullOrWhiteSpace(did)) return null;
            if (byDid.TryGetValue(did, out var hit)) return hit;
            var dot = did.LastIndexOf(".s", StringComparison.Ordinal);
            return dot > 0 && byDid.TryGetValue(did[..dot], out var parent) ? parent : null;
        }

        foreach (var card in AutomationItems)
        {
            var scene = card.Scene;
            _automationMeta[scene.SceneId] = new AutomationMeta(
                AutomationGrouping.Classify(scene, Find),
                AutomationGrouping.TimeOfDay(scene),
                AutomationGrouping.SortName(scene),
                AutomationGrouping.RoomOf(scene, Find));
        }
    }

    /// <summary>排序键：创建时间（unix 秒字符串），解析失败按 0（沉底）。</summary>
    private static long Newness(MijiaScene s) =>
        long.TryParse(s.CreateTime, out var t) ? t : 0;

    /// <summary>
    /// 场景 / 自动化的上屏顺序：手动拖过就按记下的顺序，记过位置的卡片在前、
    /// 之后同步来的新卡片接在末尾（同一档里仍按创建时间倒序）。
    /// </summary>
    private static IEnumerable<MijiaScene> OrderScenes(IEnumerable<MijiaScene> source, bool automation)
    {
        var saved = AppSettingsStore.GetSceneOrder(automation);
        if (saved.Count == 0) return source.OrderByDescending(Newness);

        var rank = new Dictionary<string, int>(saved.Count, StringComparer.Ordinal);
        for (var i = 0; i < saved.Count; i++) rank[saved[i]] = i;

        return source
            .OrderBy(s => rank.TryGetValue(s.SceneId, out var r) ? r : int.MaxValue)
            .ThenByDescending(Newness);
    }

    /// <summary>
    /// 设备列表换代后同步「灯组 ↔ 成员」关系到场景索引。
    /// 桌面弹窗可能比主窗口更早打开，关系表到位后要立即重填一次清单。
    /// </summary>
    private void SyncSceneGroups()
    {
        _sceneIndex.SetDevices(_allDevices);
        if (DrawerDevice != null) UpdateDrawerScenes();
    }

    /// <summary>设备详情「智能场景」：命中内存索引，不发网络请求。按场景 / 自动化分两组。</summary>
    private void UpdateDrawerScenes()
    {
        DrawerScenes.Clear();
        DrawerAutomations.Clear();
        if (DrawerDevice is { } device)
        {
            var seed = 0;
            foreach (var r in _sceneIndex.ForDevice(device.Did))
            {
                var card = SceneCardItem.Wrap(r.Scene, seed++);
                card.RoleText = r.RoleText;
                card.TargetDid = device.TargetDid;
                (r.Scene.IsAutomation ? DrawerAutomations : DrawerScenes).Add(card);
            }
        }
        // 图标链要在卡片都上屏之后再刷：DrawerAutomations 是刚刚才填的
        RefreshAutomationIconChains();

        OnPropertyChanged(nameof(HasDrawerScenes));
        OnPropertyChanged(nameof(HasDrawerSceneGroup));
        OnPropertyChanged(nameof(HasDrawerAutomationGroup));
        OnPropertyChanged(nameof(DrawerSceneSummary));

        // 旋钮 / 遥控按键的条数跟着场景一起刷新；用户还没挑过手势时按绑定情况重挑
        if (DrawerDevice is { HasRemoteKeys: true } remote)
        {
            // 规格没列、但用户真在米家绑过的「键 × 手势」照样认出来，手势条跟着放开
            if (remote.LearnRemoteGestures(_scenes)) RaiseRemoteGestureStates();
            if (!_remoteGesturePicked) RemoteGesture = PickRemoteGesture(remote);
            RefreshRemoteKeys();
            LogUnmatchedRemoteTriggers(remote);
            LogRemoteGestureGap(remote);
        }
        else
        {
            DrawerRemoteKeys.Clear();
            OnPropertyChanged(nameof(ShowRemoteGeekHint));
        }
    }

    private void RaiseSceneCounters()
    {
        OnPropertyChanged(nameof(HasAutomations));
        OnPropertyChanged(nameof(ShowAutomationEmpty));
        OnPropertyChanged(nameof(SceneCountText));
        OnPropertyChanged(nameof(AutomationCountText));
        // 空态同时看手动场景和自动化，任一变化都要重判
        OnPropertyChanged(nameof(ShowSceneEmpty));
        OnPropertyChanged(nameof(ShowSceneNoMatch));
        OnPropertyChanged(nameof(ShowAutomationNoMatch));
        OnPropertyChanged(nameof(ShowHomeEmpty));
        OnPropertyChanged(nameof(ShowQuickScenes));
        OnPropertyChanged(nameof(ShowSceneSkeleton));
    }

    private bool MatchesSearch(MijiaDevice d)
    {
        var q = SearchText.Trim();
        if (q.Length == 0) return true;
        return d.CardName.Contains(q, StringComparison.OrdinalIgnoreCase)
               || d.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
               || d.RoomName.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 智能页筛选：把完整场景/自动化列表按当前关键词筛进展示集合。
    /// 命中范围是卡片上看得见的文字（名称 + 摘要 + 副说明），搜「回家」「灯」都能落到卡片。
    /// </summary>
    private void ApplySceneFilter()
    {
        var q = SearchText.Trim();
        FillSceneView(SceneViewItems, SceneItems, q);
        FillSceneView(AutomationViewItems, AutomationItems, q);
        RebuildAutomationGroups();
        OnPropertyChanged(nameof(ShowSceneNoMatch));
        OnPropertyChanged(nameof(ShowAutomationNoMatch));
    }

    /// <summary>
    /// 重建自动化分组（按触发方式或按房间）。空组不出现；搜索时忽略收起状态，
    /// 否则命中的卡片会藏在用户收起的组里。结构没变就不动集合，避免每敲一个字整页重排。
    /// </summary>
    private void RebuildAutomationGroups()
    {
        var searching = !string.IsNullOrWhiteSpace(SearchText);
        var next = AutomationGroupByRoom
            ? BuildRoomAutomationGroups(searching)
            : BuildKindAutomationGroups(searching);

        if (SameAutomationGroups(next)) return;

        AutomationGroups.Clear();
        foreach (var group in next) AutomationGroups.Add(group);
    }

    private List<AutomationGroup> BuildKindAutomationGroups(bool searching)
    {
        var buckets = new Dictionary<AutomationTriggerKind, List<SceneCardItem>>();
        foreach (var card in AutomationViewItems)
        {
            var kind = MetaOf(card).Kind;
            if (!buckets.TryGetValue(kind, out var list))
                buckets[kind] = list = new List<SceneCardItem>();
            list.Add(card);
        }

        var next = new List<AutomationGroup>(buckets.Count);
        foreach (var kind in AutomationGrouping.DisplayOrder)
        {
            if (!buckets.TryGetValue(kind, out var list) || list.Count == 0) continue;

            list.Sort((a, b) => CompareInGroup(kind, a, b));
            next.Add(MakeAutomationGroup(kind.ToString(), AutomationGrouping.Title(kind), list, searching));
        }

        return next;
    }

    /// <summary>按房间分组：组序跟侧栏房间顺序走，「未分配房间」固定沉底。</summary>
    private List<AutomationGroup> BuildRoomAutomationGroups(bool searching)
    {
        var buckets = new Dictionary<string, List<SceneCardItem>>(StringComparer.Ordinal);
        foreach (var card in AutomationViewItems)
        {
            var room = MetaOf(card).Room;
            if (string.IsNullOrWhiteSpace(room)) room = AutomationGrouping.NoRoom;
            if (!buckets.TryGetValue(room, out var list))
                buckets[room] = list = new List<SceneCardItem>();
            list.Add(card);
        }

        var rooms = buckets.Keys
            .OrderBy(r => string.Equals(r, AutomationGrouping.NoRoom, StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(RoomRank)
            .ThenBy(r => r, DeviceNameComparer);

        var next = new List<AutomationGroup>(buckets.Count);
        foreach (var room in rooms)
        {
            var list = buckets[room];
            list.Sort(CompareInRoomGroup);
            next.Add(MakeAutomationGroup($"room:{room}", room, list, searching));
        }

        return next;
    }

    private AutomationGroup MakeAutomationGroup(
        string key, string title, List<SceneCardItem> items, bool searching)
    {
        var group = new AutomationGroup { Key = key, Title = title };
        foreach (var card in items) group.Items.Add(card);
        group.IsCollapsed = !searching && _collapsedAutomationGroups.Contains(group.Key);
        return group;
    }

    /// <summary>房间组内顺序：启用的在前；同房间的定时自动化按一天里的时间排，其余按设备名再按场景名。</summary>
    private int CompareInRoomGroup(SceneCardItem a, SceneCardItem b)
    {
        if (a.IsEnabled != b.IsEnabled) return a.IsEnabled ? -1 : 1;

        var ma = MetaOf(a);
        var mb = MetaOf(b);
        var ta = ma.Kind == AutomationTriggerKind.Timed ? (ma.TimeKey < 0 ? int.MaxValue : ma.TimeKey) : -1;
        var tb = mb.Kind == AutomationTriggerKind.Timed ? (mb.TimeKey < 0 ? int.MaxValue : mb.TimeKey) : -1;
        if (ta != tb)
        {
            if (ta < 0) return 1;
            if (tb < 0) return -1;
            return ta.CompareTo(tb);
        }

        var byName = string.Compare(ma.SortName, mb.SortName, StringComparison.CurrentCulture);
        return byName != 0 ? byName : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
    }

    /// <summary>组内顺序：启用的在前；按时间组走一天的时间轴，其余按设备名再按场景名。</summary>
    private int CompareInGroup(AutomationTriggerKind kind, SceneCardItem a, SceneCardItem b)
    {
        if (a.IsEnabled != b.IsEnabled) return a.IsEnabled ? -1 : 1;

        var ma = MetaOf(a);
        var mb = MetaOf(b);

        if (kind == AutomationTriggerKind.Timed)
        {
            // 认不出时间点的（倒计时一类）沉到组尾，但仍排在停用卡之前
            var ta = ma.TimeKey < 0 ? int.MaxValue : ma.TimeKey;
            var tb = mb.TimeKey < 0 ? int.MaxValue : mb.TimeKey;
            if (ta != tb) return ta.CompareTo(tb);
        }

        var byName = string.Compare(ma.SortName, mb.SortName, StringComparison.CurrentCulture);
        return byName != 0 ? byName : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
    }

    private AutomationMeta MetaOf(SceneCardItem card) =>
        _automationMeta.TryGetValue(card.Scene.SceneId, out var meta)
            ? meta
            : new AutomationMeta(AutomationGrouping.Classify(card.Scene),
                                 AutomationGrouping.TimeOfDay(card.Scene),
                                 AutomationGrouping.SortName(card.Scene),
                                 AutomationGrouping.NoRoom);

    /// <summary>分组结构与顺序都没变：连组对象一起复用，开关、收起状态不会跳。</summary>
    private bool SameAutomationGroups(List<AutomationGroup> next)
    {
        if (AutomationGroups.Count != next.Count) return false;

        for (var i = 0; i < next.Count; i++)
        {
            var current = AutomationGroups[i];
            var want = next[i];
            if (!string.Equals(current.Key, want.Key, StringComparison.Ordinal)) return false;
            if (current.Items.Count != want.Items.Count) return false;
            for (var j = 0; j < want.Items.Count; j++)
                if (!ReferenceEquals(current.Items[j], want.Items[j])) return false;
        }

        return true;
    }

    /// <summary>筛进展示集合；同实例同顺序就不动，避免卡片重绑重排（字体缓存只增不减）。</summary>
    private static void FillSceneView(ObservableCollection<SceneCardItem> target,
        IReadOnlyList<SceneCardItem> source, string q)
    {
        var want = q.Length == 0
            ? (source as List<SceneCardItem> ?? source.ToList())
            : source.Where(c => MatchesScene(c, q)).ToList();
        if (SameSequence(target, want)) return;
        target.Clear();
        foreach (var c in want) target.Add(c);
    }

    private static bool MatchesScene(SceneCardItem c, string q) =>
        HasKeyword(c.Name, q) || HasKeyword(c.Summary, q) || HasKeyword(c.Detail, q)
        || c.Aliases.Any(a => HasKeyword(a, q));

    private static bool HasKeyword(string? text, string q) =>
        !string.IsNullOrEmpty(text) && text.Contains(q, StringComparison.OrdinalIgnoreCase);

    private void RebuildRooms()
    {
        // 房间以米家房间表为底，再并上上屏卡用到的房间：
        // 只用卡片房间的话，整间只有一台设备、而那台设备又被并进别的卡片（多键开关的一路、灯组成员）时，
        // 这间房会整行消失——米家 App 里明明有「厨房」。
        // 第三方设备默认落在「第三方」伪房间，那一段由侧栏的「第三方」导航页负责，不进房间清单。
        var names = RoomIndex.Build(CloudRoomNames(),
            _cardDevices.Where(d => d.RoomName != ThirdPartyProjection.ThirdPartyRoomName).Select(d => d.RoomName),
            _roomOrder);
        // 「未分配房间」不是米家房间表里的真实房间：里面没有看得到的设备了（比如最后一台刚被删除 / 隐藏）就整行收起
        if (!_cardDevices.Any(d => !d.IsHidden && string.Equals(d.RoomName, "未分配房间", StringComparison.Ordinal)))
            names.Remove("未分配房间");
        if (!names.Contains(_selectedRoom)) _selectedRoom = "全部";

        // 房间没变化就不重建侧栏 chip：重建同样会触发文本重排
        if (Rooms.Count == names.Count + 1 && string.Equals(Rooms[0].Name, "全部", StringComparison.Ordinal))
        {
            var same = true;
            for (var i = 0; i < names.Count; i++)
            {
                if (!string.Equals(Rooms[i + 1].Name, names[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                RoomCount = names.Count;
                SyncRoomChips();
                SyncRoomLightBulbs();
                return;
            }
        }

        Rooms.Clear();
        Rooms.Add(new RoomChip("全部"));
        foreach (var n in names)
            Rooms.Add(new RoomChip(n));
        RoomCount = names.Count;
        SyncRoomChips();
        SyncRoomLightBulbs();
    }

    /// <summary>当前家庭的米家房间表；家庭还没拉回来时为空，侧栏先按卡片房间铺。</summary>
    private List<string> CloudRoomNames()
    {
        var homeId = SelectedHome?.Id ?? AppSettingsStore.HomeId;
        if (string.IsNullOrEmpty(homeId) || _client?.FindHome(homeId) is not { } home)
            return new List<string>();
        return home.Rooms.Select(r => r.Name).ToList();
    }

    /// <summary>
    /// 侧栏房间拖拽落点：只改显示顺序，「全部」固定第一行；拖拽过程中连续调用，先不动磁盘，
    /// 松手时由 <see cref="SaveRoomOrder"/> 落盘一次。
    /// </summary>
    public void MoveRoom(int from, int to)
    {
        if (from <= 0 || from >= Rooms.Count) return;
        to = Math.Clamp(to, 1, Rooms.Count - 1);
        if (to == from) return;

        Rooms.Move(from, to);
        _roomOrder = Rooms.Skip(1).Select(c => c.Name).ToArray();
    }

    /// <summary>拖拽结束写回房间顺序；写盘失败不影响本次运行。</summary>
    public void SaveRoomOrder()
    {
        if (_roomOrder.Length == 0) return;
        AppSettingsStore.SetRoomOrder(_roomOrder);

        // 首页房间宫格与「全部」清单的房间顺序都跟着导航走：松手就对齐，不用等下次刷新
        RebuildHomeGroups();
        if (string.Equals(_selectedRoom, "全部", StringComparison.Ordinal)) ApplyFilter();
    }

    /// <summary>侧栏只允许一处高亮：只有停在「房间」页时，当前房间才显示选中态。</summary>
    private void SyncRoomChips()
    {
        foreach (var c in Rooms)
            c.IsSelected = SelectedNavIndex == 1 && c.Name == _selectedRoom;
    }

    /// <summary>
    /// 按当前设置算一遍上屏清单（每次设备列表换代、切换「隐藏开关」后调用）：
    /// 1) 灯组成员在卡片上让位给灯组本身，不再散落成一盏一张卡；
    /// 2) 米家把多键开关拆出的 .sN 单键并回父卡（父卡按规格显示「N 路」，逐路在抽屉里操作）；
    /// 3) 打开「隐藏开关」时整类开关不上屏。
    /// </summary>
    private void RebuildVisibleDevices()
    {
        // 室外摄像机电池版的室内机（mwc10）与电池摄像机（mwc11）配对要用整份设备池
        CameraHubRelay.Register(_allDevices.Concat(_extraSourceDevices));

        var groupMembers = new HashSet<string>(StringComparer.Ordinal);
        var byDid = new Dictionary<string, MijiaDevice>(_allDevices.Count, StringComparer.Ordinal);
        var childrenByParent = new Dictionary<string, List<MijiaDevice>>(StringComparer.Ordinal);

        foreach (var d in _allDevices)
        {
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;
            if (d.IsGroup)
            {
                foreach (var m in d.GroupMembers) groupMembers.Add(m);
            }
            else if (d.IsSplitChild)
            {
                var list = childrenByParent.TryGetValue(d.TargetDid, out var e) ? e : new List<MijiaDevice>();
                childrenByParent[d.TargetDid] = list;
                list.Add(d);
            }
        }

        // 父卡先把键位补齐，并把米家给每一路起的名字贴上去（「餐厅灯」这类改过名的键）：
        // 规格解析晚到时也照样能逐路控制，不会因为子卡藏起来而丢操作
        foreach (var (parentDid, children) in childrenByParent)
        {
            if (!byDid.TryGetValue(parentDid, out var parent)) continue;
            parent.ApplyChildChannelNames(children);
            parent.EnsureFallbackChannels(children);
        }

        _visibleDevices = _allDevices.Where(d =>
        {
            if (IsDeletedDevice(d)) return false;
            if (groupMembers.Contains(d.Did)) return false;
            if (d.IsSplitChild)
            {
                var parent = byDid[d.TargetDid];
                // 父卡确实能逐路下发时才并回去；父卡没有通道就仍单列，避免按键彻底失联
                if (parent != null && parent.Channels.Count > 0) return false;
            }
            if (HideSwitches && d.IsSwitchDevice) return false;
            return true;
        }).ToList();

        // 单独隐藏状态只认 did：设备实例换代（缓存上屏 / 刷新合并）后重新标一遍
        foreach (var d in _visibleDevices)
            d.IsHidden = !string.IsNullOrEmpty(d.Did) && _hiddenDids.Contains(d.Did);

        // 自定义设备图标同样只认 did：实例换代、缓存上屏、刷新合并后都重新挂回设备
        foreach (var d in _allDevices)
            d.ReloadCustomIcon();

        // 自定义色温区间同样只认 did：实例换代、规格重解析后重新套一遍
        foreach (var d in _visibleDevices)
        {
            NormalizeLightRange(d);
            if (AppSettingsStore.TryGetLightRange(d.Did, out var ctMin, out var ctMax))
                d.ApplyLightRangeOverride(ctMin, ctMax);
            else
                d.ApplyLightRangeOverride(null, null);
        }

        // 通道绑定的真实设备同样只认 did：设备实例换代后按 did 找回被绑定设备，卡片才知道跟谁的状态
        foreach (var d in _allDevices)
            d.ApplyChannelBinds(byDid);

        // 手动标的灯具同样只认 did：插座 / 通断器 / 智能开关的标注跟着设备走
        foreach (var d in _allDevices)
        {
            d.ApplyLightMarks(AppSettingsStore.GetLightMarks(d.Did));
            d.ApplyChannelNames();
        }

        // 窗帘动画时长同样只认 did：每家轨道长度不一样，刷新 / 换代后按本机设置重新挂钩
        foreach (var d in _allDevices)
        {
            if (d.IsCurtainLike) d.CurtainTravelSeconds = AppSettingsStore.GetCurtainTravelSeconds(d.Did);
        }

        // 多键子设备可能被单独放到桌面：把父卡这一路的标注也贴到子卡上，两处角标一致
        foreach (var (parentDid, children) in childrenByParent)
        {
            if (byDid[parentDid] is not { } parent) continue;
            foreach (var child in children)
            {
                var marked = parent.Channels.FirstOrDefault(c => c.Siid == child.ChannelSiid)?.IsMarkedLight == true;
                child.ApplyLightMarks(marked ? new[] { 0 } : Array.Empty<int>());
            }
        }

        // 上屏清单最后一步再决定要不要按「一路一张卡」铺开：控制与统计仍用物理设备
        RefreshGroupPartialOffline(byDid);
        RebuildChannelCards();
        RefreshDeletedDevices();
    }

    /// <summary>这台设备（含多键拆出的子键）是否已被用户删除。</summary>
    private bool IsDeletedDevice(MijiaDevice device) =>
        !string.IsNullOrEmpty(device.Did) &&
        (_deletedDids.Contains(device.Did) ||
         (device.IsSplitChild && !string.IsNullOrEmpty(device.TargetDid) && _deletedDids.Contains(device.TargetDid)));

    /// <summary>刷新设置页的「已移除设备」清单：只列云端清单里还找得到的已移除设备，按名称排序。</summary>
    private void RefreshDeletedDevices()
    {
        var deleted = _allDevices
            .Where(d => !string.IsNullOrEmpty(d.Did) && _deletedDids.Contains(d.Did))
            .GroupBy(d => d.Did, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(d => d.CardSortName, DeviceNameComparer)
            .ToList();
        if (!SameSequence(DeletedDevices, deleted))
        {
            DeletedDevices.Clear();
            foreach (var d in deleted) DeletedDevices.Add(d);
        }
        HasDeletedDevices = DeletedDevices.Count > 0;
        DeletedDevicesHint = HasDeletedDevices ? $"已移除 {DeletedDevices.Count} 台设备" : "暂无已移除设备";
    }

    /// <summary>按每台自己的选择把上屏设备摊成按键卡；没开的仍是整台一张卡。家庭面板在这套里跟多键开关一样。</summary>
    private void RebuildChannelCards()
    {
        var next = new List<MijiaDevice>(_visibleDevices.Count);
        var alive = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in _visibleDevices)
        {
            d.CardNameOverride = null;
            // 「按键独立」没开时也要拆：这一台的键在米家里分到了不同房间，
            // 一张卡只能停在一个房间，别的房间会连入口都没有（厨房只有一路键时整间房消失）。
            // 用户在详情里手动收回过整张卡的（逐台选了 false），按他的选择来，不再自动拆。
            if (!CanSplitIntoChannelCards(d) || !IsSplitOnScreen(d))
            {
                next.Add(d);
                continue;
            }

            foreach (var channel in d.Channels)
            {
                var key = $"{d.Did}#{channel.Siid}";
                if (!_channelCards.TryGetValue(key, out var card))
                {
                    card = MijiaDevice.CreateChannelCard(d, channel);
                    _channelCards[key] = card;
                }
                else
                {
                    card.RebindChannelCard(d, channel);
                }
                next.Add(card);
                alive.Add(key);
            }
        }

        foreach (var key in _channelCards.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _channelCards[key].DetachChannelCard();
            _channelCards.Remove(key);
        }
        _cardDevices = next;
    }

    /// <summary>
    /// 只拆真正的多键开关 / 场景按键，以及屏幕下带实体按键的家庭面板：
    /// 有 2 路以上、卡片本来就不给单开关。多路插座、窗帘电机这类也带通道，
    /// 但整台设备仍是「一个东西」，不拆。
    /// </summary>
    private static bool CanSplitIntoChannelCards(MijiaDevice device) => device.CanSplitIntoKeyCards;

    /// <summary>这台开关有哪一路在米家里归到了别的房间（本机手动改房间也算）。</summary>
    private static bool SwitchSpansRooms(MijiaDevice device) =>
        device.Channels.Any(c =>
            !string.IsNullOrWhiteSpace(c.RoomName) &&
            !string.Equals(c.RoomName, device.RoomName, StringComparison.Ordinal));

    private void ApplyFilter()
    {
        var filterStarted = Environment.TickCount64;
        // 选中房间可能刚变（侧栏点击 / 房间被删），房间页宫格能不能拖也要跟着说一声
        OnPropertyChanged(nameof(RoomDragZone));

        var scoped = _cardDevices
            .Where(d => (_selectedRoom == "全部" || d.RoomName == _selectedRoom) && MatchesSearch(d))
            .ToList();

        var visible = scoped.Where(d => !d.IsHidden).ToList();
        // 离线的单独归到列表末尾的「离线」区（和「已隐藏」同一套折叠交互），不占房间宫格
        var online = visible.Where(d => d.IsOnline);
        // 单房间时这份清单跟首页那面宫格共用同一份手工顺序；「全部」按房间分段，段内也是同一份顺序
        var list = (_selectedRoom == "全部"
            ? OrderAllByRoom(online)
            : OrderRoomDevices(online, _selectedRoom)).ToList();
        // 组还在线、组里却有一盏掉线的：组卡照旧留在宫格里，掉线的那盏进离线区，
        // 否则整间房看起来一台不少。重连后这一行自己消失。
        var offlineMembers = OfflineGroupMemberRows()
            .Where(d => (_selectedRoom == "全部" || string.Equals(d.RoomName, _selectedRoom, StringComparison.Ordinal))
                        && MatchesSearch(d))
            .ToList();
        var offline = OrderDevices(visible.Where(d => !d.IsOnline).Concat(offlineMembers)).ToList();
        var hidden = OrderDevices(scoped.Where(d => d.IsHidden)).ToList();

        // 集合没变就别重建：Clear+Add 会让每张卡片重新绑定数据、重排文字，
        // 而重排会在 Avalonia 的字体缓存里不断新建字体对象（只增不减），
        // 每轮刷新都整批重建的话内存会随刷新次数一直涨。
        var collectStarted = Environment.TickCount64;
        if (!SameSequence(Devices, list))
        {
            Devices.Clear();
            foreach (var d in list) Devices.Add(d);
        }

        if (!SameSequence(OfflineDevices, offline))
        {
            OfflineDevices.Clear();
            foreach (var d in offline) OfflineDevices.Add(d);
        }

        if (!SameSequence(HiddenDevices, hidden))
        {
            HiddenDevices.Clear();
            foreach (var d in hidden) HiddenDevices.Add(d);
        }

        // 第三方导航页：单独一份清单（只认品牌标识），和房间过滤互不影响
        RefreshThirdPartyPage();
        var collectMs = Environment.TickCount64 - collectStarted;

        HasOfflineDevices = offline.Count > 0;
        OfflineSectionText = $"离线 · {offline.Count} 台设备";
        // 搜索命中收起区里的设备时自动展开，否则会看起来「搜不到」
        if (offline.Count > 0 && !string.IsNullOrEmpty(SearchText)) OfflineSectionExpanded = true;
        // 掉线设备默认摊开看得到；整块消失了才回到默认展开，用户手动收起的选择在重新出现前保留
        if (!HasOfflineDevices) OfflineSectionExpanded = true;

        HasHiddenDevices = hidden.Count > 0;
        HiddenSectionText = $"已隐藏 · {hidden.Count} 台设备";
        // 搜索命中藏在收起区里的设备时自动展开，否则会看起来「搜不到」
        if (hidden.Count > 0 && !string.IsNullOrEmpty(SearchText)) HiddenSectionExpanded = true;
        // 最后一台也恢复了就收起折叠区，下次再隐藏从收起态开始
        if (!HasHiddenDevices) HiddenSectionExpanded = false;

        HasDevices = Devices.Count > 0 || OfflineDevices.Count > 0 || HiddenDevices.Count > 0;
        // 选中房间或搜索词变了，房间页的「场景」区跟着换一批
        OnPropertyChanged(nameof(RoomSceneItems));
        OnPropertyChanged(nameof(HasRoomScenes));
        OnPropertyChanged(nameof(RoomScenesHidden));
        OnPropertyChanged(nameof(ShowRoomScenes));
        var bannerStarted = Environment.TickCount64;
        UpdateBanner();
        var bannerMs = Environment.TickCount64 - bannerStarted;

        var filterMs = Environment.TickCount64 - filterStarted;
        if (filterMs >= 80)
            RuntimeDiagnostics.Note($"room filter {_selectedRoom}: {filterMs}ms collect={collectMs}ms banner={bannerMs}ms cards={list.Count} hidden={hidden.Count}");
    }

    /// <summary>
    /// 首页房间宫格按「一拍一组」往集合里加：首屏只看得到最上面一两组，
    /// 几十张设备卡在同一拍里全部实例化会把首帧之后那几拍全占满（表现为界面硬卡一下）。
    /// 第一组同步上屏，其余交给 <see cref="DispatcherPriority.Background"/> 的定时器逐组补齐。
    /// </summary>
    private readonly Queue<DeviceGroup> _homeGroupQueue = new();
    private DispatcherTimer? _homeGroupPump;

    private void RebuildHomeGroups()
    {
        var groups = BuildHomeGroups();
        RuntimeDiagnostics.Note(
            $"home groups {groups.Count} cards={_cardDevices.Count} online={_cardDevices.Count(d => d.IsOnline)} have={HomeGroups.Count}");
        if (SameGroups(HomeGroups, groups))
        {
            // 内容没变：正在补的队列也不用再走了，剩下的组本来就已经在页面上
            _homeGroupQueue.Clear();
            StopHomeGroupPump();
            return;
        }

        _homeGroupQueue.Clear();
        HomeGroups.Clear();
        foreach (var g in groups) _homeGroupQueue.Enqueue(g);
        PumpHomeGroupBatch();
    }

    private void PumpHomeGroupBatch()
    {
        if (_homeGroupQueue.Count == 0)
        {
            StopHomeGroupPump();
            return;
        }
        HomeGroups.Add(_homeGroupQueue.Dequeue());
        if (_homeGroupQueue.Count == 0)
        {
            StopHomeGroupPump();
            return;
        }
        _homeGroupPump ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            // 16ms 一拍：一组卡片实例化本身就要几十毫秒，间隔再短也只是把自己挤回同一帧
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _homeGroupPump.Tick -= OnHomeGroupPumpTick;
        _homeGroupPump.Tick += OnHomeGroupPumpTick;
        if (!_homeGroupPump.IsEnabled) _homeGroupPump.Start();
    }

    private void OnHomeGroupPumpTick(object? sender, EventArgs e) => PumpHomeGroupBatch();

    private void StopHomeGroupPump()
    {
        _homeGroupPump?.Stop();
    }

    private List<DeviceGroup> BuildHomeGroups()
    {
        // 搜索时一律展开：命中结果藏在收起的房间里会看起来「搜不到」
        var forceExpand = !string.IsNullOrWhiteSpace(SearchText);
        // 房间标题上的灯数按整间房算，不受搜索 / 收起影响：搜到一台设备时也照样知道这屋还有几盏灯亮着
        var litByRoom = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalByRoom = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_lightStateKnown)
        {
            // 按上屏卡算：拆出去的按键各自归到哪个房间，灯数就记到哪个房间；
            // 手动隐藏的卡片不计入，房间标题的灯数要和屋里看得见的灯对得上
            foreach (var d in _cardDevices)
            {
                if (!d.IsOnline || d.IsHidden || string.IsNullOrEmpty(d.RoomName)) continue;
                var lit = d.LitLightUnits;
                var units = d.LightUnitCount;
                if (units > 0)
                    totalByRoom[d.RoomName] = totalByRoom.GetValueOrDefault(d.RoomName) + units;
                if (lit > 0)
                    litByRoom[d.RoomName] = litByRoom.GetValueOrDefault(d.RoomName) + lit;
            }
        }

        var groups = new List<DeviceGroup>();
        foreach (var g in _cardDevices
                     .Where(d => !d.IsHidden && d.IsOnline)
                     .GroupBy(d => d.RoomName)
                     .OrderBy(g => RoomRank(g.Key))
                     .ThenBy(g => g.Key, DeviceNameComparer))
        {
            var items = OrderRoomDevices(g.Where(MatchesSearch), g.Key).ToList();
            if (items.Count == 0) continue;
            groups.Add(new DeviceGroup
            {
                Name = g.Key,
                Total = g.Count(),
                Items = new ObservableCollection<MijiaDevice>(items),
                IsExpanded = forceExpand || !_collapsedRooms.Contains(g.Key),
                LightOnCount = litByRoom.GetValueOrDefault(g.Key),
                LightTotalCount = totalByRoom.GetValueOrDefault(g.Key),
                CustomIcon = CustomIconStore.Get(CustomIconStore.RoomScope, g.Key)
            });
        }

        return groups;
    }

    /// <summary>两个列表是否同一批实例、同样顺序（用于跳过无意义的重建）。</summary>
    private static bool SameSequence<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) where T : class
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i], b[i]))
                return false;
        return true;
    }

    private static bool SameGroups(IReadOnlyList<DeviceGroup> a, List<DeviceGroup> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
                !SameSequence(a[i].Items, b[i].Items))
                return false;
        return true;
    }

    /// <summary>设备列表到位后套一层本地房间覆盖：只改本机显示，不碰米家数据。</summary>
    private static void ApplyRoomOverrides(IEnumerable<MijiaDevice> devices)
    {
        var all = devices as IList<MijiaDevice> ?? devices.ToList();

        foreach (var d in all)
        {
            if (AppSettingsStore.TryGetRoomOverride(d.Did, out var room)) { d.SetRoomName(room); continue; }
            // 多键开关拆出来的 <parent>.sN 是独立卡片：手动归过房间的是父开关，
            // 子按键跟着父房间走，否则一整排按键留在「未分配房间」。
            if (MijiaClient.SplitBaseDid(d.Did) is { } baseDid &&
                AppSettingsStore.TryGetRoomOverride(baseDid, out var parentRoom))
                d.SetRoomName(parentRoom);
        }

        // 灯组这类虚拟设备：本机没单独归过、云端也没给房间时，按成员房间的多数票兜底。
        var byDid = new Dictionary<string, MijiaDevice>(all.Count, StringComparer.Ordinal);
        foreach (var d in all)
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;
        foreach (var g in all.Where(x => x.IsGroup && x.GroupMembers.Count > 0))
        {
            if (!string.IsNullOrWhiteSpace(g.RoomName) && g.RoomName != "未分配房间") continue;
            var votes = g.GroupMembers
                .Select(m => byDid.TryGetValue(m, out var dev) ? dev.RoomName : null)
                .Where(name => !string.IsNullOrWhiteSpace(name) && name != "未分配房间")
                .GroupBy(name => name!, StringComparer.Ordinal)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .FirstOrDefault();
            if (votes != null) g.SetRoomName(votes.Key);
        }
    }

    /// <summary>设备列表到位后套一层本机改名：只改本机显示，不碰米家数据。
    /// 多键子设备/影子卡都挂在父 did 上，改名一次父卡整组跟着换。</summary>
    private static void ApplyNameOverrides(IEnumerable<MijiaDevice> devices)
    {
        foreach (var d in devices)
        {
            if (string.IsNullOrEmpty(d.Did)) continue;
            if (string.IsNullOrWhiteSpace(d.CloudName)) d.CloudName = d.Name;
            var key = string.IsNullOrEmpty(d.TargetDid) ? d.Did : d.TargetDid;
            if (AppSettingsStore.TryGetDeviceName(key, out var custom))
                d.SetDisplayName(custom);
            else
                d.SetDisplayName(d.CloudName);
        }
    }

    /// <summary>
    /// 按 did 把新拉到的设备合并进现有列表：同 did 的沿用旧实例、只刷新字段，
    /// 这样已渲染的卡片绑定与文本布局都不用重建。新设备/已移除的设备按需增删。
    /// </summary>
    private static List<MijiaDevice> MergeDevices(List<MijiaDevice> existing, List<MijiaDevice> fresh)
    {
        if (existing.Count == 0) return fresh;

        var byDid = new Dictionary<string, MijiaDevice>(existing.Count, StringComparer.Ordinal);
        foreach (var d in existing)
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;

        var merged = new List<MijiaDevice>(fresh.Count);
        foreach (var d in fresh)
        {
            if (!string.IsNullOrEmpty(d.Did) && byDid.TryGetValue(d.Did, out var keep))
            {
                keep.UpdateFrom(d);
                merged.Add(keep);
            }
            else
            {
                merged.Add(d);
            }
        }
        return merged;
    }

    /// <summary>
    /// 真实设备数：按 did 去重后统计。
    /// 1) 灯组（group.xxx）是虚拟设备，不计自身，只把组内成员按单灯各算一台；
    /// 2) 多键开关拆出的 .sN 虚拟行不计，物理设备由父卡代表；
    /// 3) 隐藏的开关仍算真实设备，口径不受「隐藏开关」设置影响。
    /// </summary>
    private int CountPhysicalDevices()
    {
        var dids = new HashSet<string>(StringComparer.Ordinal);
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var orphanChildren = new HashSet<string>(StringComparer.Ordinal);

        foreach (var d in _allDevices)
        {
            if (IsDeletedDevice(d)) continue;
            if (d.IsGroup)
            {
                foreach (var m in d.GroupMembers)
                    if (!string.IsNullOrEmpty(m)) dids.Add(m);
                continue;
            }
            if (string.IsNullOrEmpty(d.Did)) continue;
            if (d.IsSplitChild)
            {
                // 父卡不在清单里的极端情况：仍按这台物理设备记一次，别让设备凭空消失
                if (!string.IsNullOrEmpty(d.TargetDid)) orphanChildren.Add(d.TargetDid);
                else dids.Add(d.Did);
                continue;
            }
            parents.Add(d.Did);
            dids.Add(d.Did);
        }

        foreach (var did in orphanChildren)
            if (!parents.Contains(did)) dids.Add(did);

        return dids.Count;
    }

    private void UpdateStats()
    {
        TotalCount = _visibleDevices.Count;
        OnlineCount = _visibleDevices.Count(d => d.IsOnline);
        // 离线数按「真连不上的设备」算：组还在线、组里掉了一盏时，那一盏也要算进来，
        // 和离线清单、底部离线区、启动提示同一个口径
        OfflineCount = TotalCount - OnlineCount + OfflineGroupMemberRows().Count;
        TotalDeviceCount = CountPhysicalDevices();
        HasScenes = SceneItems.Count > 0;
        TotalText = $"/ {TotalCount}";
        OfflineText = $"离线 {OfflineCount}";
        HasOffline = OfflineCount > 0;
        // 三张类型卡：数字是「在线且开」，斜杠后是该类型总数，与弹窗清单同一口径。
        // 灯光一栏把手动标成灯具的插座 / 通断器 / 开关也算进来，多键按标注的键数计「盏」。
        // 手动隐藏的设备在首页只留在「已隐藏」里，类型卡与弹窗清单都不再算它。
        var shown = _visibleDevices.Where(d => !d.IsHidden).ToList();
        var lights = shown.Where(d => d.IsLightLike).ToList();
        var curtains = shown.Where(d => d.IconKey == "curtain").ToList();
        var acs = shown.Where(d => d.IconKey == "ac").ToList();
        var cameras = shown.Where(d => d.IsCamera).ToList();
        LightOnCount = lights.Sum(d => d.IsOnline ? d.LitLightUnits : 0);
        SyncRoomLightBulbs();
        CurtainOnCount = curtains.Count(d => d.IsOnline && d.IsOn);
        AcOnCount = acs.Count(d => d.IsOnline && d.IsOn);
        CameraOnlineCount = cameras.Count(d => d.IsOnline);
        HasCameras = cameras.Count > 0;
        // 类型卡按「这一类有没有设备」决定铺不铺：没有就整张收起，不留 0/0 的空卡。
        // 灯光按「盏」算：整台标灯算一盏、多键按标注的键数算，一盏都数不出来就不铺这张。
        var lightUnits = lights.Sum(d => d.LightUnitCount);
        HasLights = lightUnits > 0;
        HasCurtains = curtains.Count > 0;
        HasAcs = acs.Count > 0;
        LightTotalText = $"/ {lightUnits}";
        CurtainTotalText = $"/ {curtains.Count}";
        AcTotalText = $"/ {acs.Count}";
        CameraTotalText = $"/ {cameras.Count}";
        RefreshStatList();
        UpdateBanner();
        // 桌面分区按 did 从这里取实例：列表换代后让它们重绑一次（同实例时内部直接跳过）
        RaiseDevicesReloaded();
    }

    /// <summary>
    /// 侧栏房间行右侧的小灯泡 + 首页房间标题上的灯数：哪些房间还有灯开着、各有几盏
    /// （在线且开，与「灯光」统计卡同一口径）。每拍轮询、每次开关灯都会走到这里，
    /// 房间数只十几条，按房间名归拢一次再逐行比对，值没变时 setter 自己会跳过通知，不会白刷界面。
    /// </summary>
    private void SyncRoomLightBulbs()
    {
        _litRooms.Clear();
        _litLightCounts.Clear();
        _lightCounts.Clear();

        // 开屏/换家庭时先铺的是本地缓存，IsOn 只是上次留下的旧快照，云端真值还没回来：
        // 这一段不点亮灯泡，等第一拍状态回读（ApplyStates）确认后再一起出现，
        // 不会出现「缓存说亮着 → 真值关着」的亮一下又灭。
        if (!_lightStateKnown)
        {
            AnyRoomLightOn = false;
            LitRoomsTip = null;
            foreach (var chip in Rooms)
                if (chip.HasLightOn) chip.HasLightOn = false;
            foreach (var tab in StatRoomTabs)
                if (tab.HasLightOn) tab.HasLightOn = false;
            foreach (var group in HomeGroups)
            {
                if (group.LightOnCount != 0) group.LightOnCount = 0;
                if (group.LightTotalCount != 0) group.LightTotalCount = 0;
            }
            return;
        }

        // 按上屏卡算：多键开关拆成一路一张卡后，某一路按房间归到客厅，灯就算在客厅头上，
        // 不再跟着开关这台物理设备所在的走廊走
        foreach (var d in _cardDevices)
        {
            if (!d.IsOnline || d.IsHidden || string.IsNullOrEmpty(d.RoomName)) continue;
            // 一盏灯一盏灯地数：多键墙开只算标了灯的键，插座 / 通断器按整台标注算
            var units = d.LightUnitCount;
            if (units > 0)
                _lightCounts[d.RoomName] = _lightCounts.GetValueOrDefault(d.RoomName) + units;
            var lit = d.LitLightUnits;
            if (lit <= 0) continue;
            _litRooms.Add(d.RoomName);
            _litLightCounts[d.RoomName] = _litLightCounts.GetValueOrDefault(d.RoomName) + lit;
        }

        foreach (var chip in Rooms)
        {
            // 「全部」是伪房间，不对应某一间房，永远不点亮
            if (chip.IsLocked) chip.HasLightOn = false;
            else chip.HasLightOn = _litRooms.Contains(chip.Name);
        }

        // 全屋灯光弹窗顶部的房间页签：同样按房间亮灯状态点亮名字下面那横亮黄短线，
        // 弹窗开着时轮询、开关灯都会走到这里，页签上的标记跟着实时亮灭
        SyncStatRoomTabLights();

        // 侧栏标题右边那枚：只要还有一间房亮着就点亮，全屋灯灭就灭；悬停提示按侧栏顺序列出是哪几间
        AnyRoomLightOn = _litRooms.Count > 0;
        if (_litRooms.Count == 0)
        {
            LitRoomsTip = null;
        }
        else
        {
            var litNames = Rooms.Where(r => !r.IsLocked && _litRooms.Contains(r.Name))
                                .Select(r => r.Name)
                                .ToList();
            // 侧栏里没有这间（拆键后房间名变了等）：补在后面，别让提示漏房间
            foreach (var name in _litRooms)
                if (!litNames.Contains(name)) litNames.Add(name);
            LitRoomsTip = litNames.Count == 1
                ? $"{litNames[0]}的灯还亮着"
                : $"亮着灯：{string.Join("、", litNames)}";
        }

        // 首页每个房间标题：灯数变化才刷新，收起状态下也照常显示；总数没变时「一键全开」不会闪
        foreach (var group in HomeGroups)
        {
            group.LightOnCount = _litLightCounts.GetValueOrDefault(group.Name);
            group.LightTotalCount = _lightCounts.GetValueOrDefault(group.Name);
        }
    }

    /// <summary>
    /// 按整份清单铺房间页签：「全部」固定第一，其余按侧栏的房间顺序挑出这份清单里真有设备的，
    /// 侧栏还没收录的房间（拆键后房间名变动等）按名称补在后面。
    /// 名字与顺序都没变时只刷新选中态，不重建 chip，避免每轮轮询都触发文本重排。
    /// </summary>
    private void SyncStatRoomTabs(List<MijiaDevice> list)
    {
        var present = new HashSet<string>(
            list.Select(d => d.RoomName).Where(n => !string.IsNullOrEmpty(n)), StringComparer.Ordinal);
        var names = new List<string> { "全部" };
        foreach (var chip in Rooms)
            if (!chip.IsLocked && present.Contains(chip.Name) && !names.Contains(chip.Name))
                names.Add(chip.Name);
        foreach (var name in present.Except(names, StringComparer.Ordinal).OrderBy(n => n, DeviceNameComparer))
            names.Add(name);

        // 选中的房间在这份清单里没有了（灯被删 / 换了家庭）就退回「全部」
        if (!string.Equals(_statRoom, "全部", StringComparison.Ordinal) && !names.Contains(_statRoom))
            _statRoom = "全部";

        var same = StatRoomTabs.Count == names.Count;
        if (same)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (string.Equals(StatRoomTabs[i].Name, names[i], StringComparison.Ordinal)) continue;
                same = false;
                break;
            }
        }

        if (!same)
        {
            StatRoomTabs.Clear();
            foreach (var name in names) StatRoomTabs.Add(new StatRoomTab(name));
        }

        foreach (var tab in StatRoomTabs)
            tab.IsSelected = string.Equals(tab.Name, _statRoom, StringComparison.Ordinal);

        // 新建 / 复用页签时补上灯标：弹窗打开前灯就已经亮着，不能等下一次 SyncRoomLightBulbs
        SyncStatRoomTabLights();

        HasStatRoomTabs = StatRoomTabs.Count > 1;
    }

    /// <summary>
    /// 全屋灯光弹窗的房间页签灯标：只有灯光清单里表达「这间房还开着灯」，其余清单一律不标。
    /// 「全部」页签代表整屋：只要任意房间有灯亮着就一起点亮。
    /// </summary>
    private void SyncStatRoomTabLights()
    {
        var lights = _statListKind == StatListKind.Lights && _lightStateKnown;
        foreach (var tab in StatRoomTabs)
            tab.HasLightOn = lights && (string.Equals(tab.Name, "全部", StringComparison.Ordinal)
                                        ? _litRooms.Count > 0
                                        : _litRooms.Contains(tab.Name));
    }

    /// <summary>
    /// 灯组里需要单独列出的成员灯。组卡只反映整组，两种情况会漏信息：
    /// - 整组离线时，组里其实还有能控的灯（蓝牙 Mesh 掉了一盏，云端把整组判离线）；
    /// - 整组在线时，某一盏掉线（蓝牙灯没连上网关），清单里看不出是哪一盏。
    /// 这里把这两种成员补进灯光清单（不计盏数，盏数仍按组算）。
    /// 组本身不可见 / 不是灯、成员已经上屏（按键独立卡）都不重复列。
    /// </summary>
    private List<MijiaDevice> GroupMemberLightRows()
    {
        var result = new List<MijiaDevice>();
        if (!_visibleDevices.Any(d => d.IsGroup && d.IsLightLike && d.GroupMembers.Count > 0)) return result;

        var byDid = new Dictionary<string, MijiaDevice>(StringComparer.Ordinal);
        foreach (var d in _allDevices)
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;
        var listed = _cardDevices.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _visibleDevices)
        {
            if (!group.IsGroup || !group.IsLightLike || group.IsHidden) continue;
            // 组在线：只补掉线的那几盏；组离线：整组成员都摊出来，里面能控的还能单独开关
            var allMembers = !group.IsOnline;
            foreach (var did in group.GroupMembers)
            {
                if (string.IsNullOrEmpty(did) || !seen.Add(did)) continue;
                if (!byDid.TryGetValue(did, out var member)) continue;
                if (IsDeletedDevice(member) || member.IsHidden) continue;
                if (member.IsOnline && !allMembers) continue;
                if (!member.IsLightLike && !member.CanStandInForLight) continue;
                // 已经单独铺成卡（按键独立）的成员不重复列
                if (listed.Contains(did)) continue;
                result.Add(member);
            }
        }
        return result;
    }

    /// <summary>
    /// 在线灯组里已经掉线的成员灯。组卡代表整组、成员没有自己的卡，
    /// 「离线设备」清单和房间页底部离线区会整盏漏掉：它明明连不上，列表里却一台不少。
    /// 组本身照旧在线可用，其他灯不受影响；组自己离线时组卡已经算一条，不再把成员摊开重复计数。
    /// </summary>
    private List<MijiaDevice> OfflineGroupMemberRows()
    {
        var result = new List<MijiaDevice>();
        if (!_visibleDevices.Any(IsOnlineLightGroup)) return result;

        var byDid = new Dictionary<string, MijiaDevice>(_allDevices.Count, StringComparer.Ordinal);
        foreach (var d in _allDevices)
            if (!string.IsNullOrEmpty(d.Did)) byDid[d.Did] = d;
        var listed = _cardDevices.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _visibleDevices)
        {
            if (!IsOnlineLightGroup(group)) continue;
            foreach (var did in group.GroupMembers)
            {
                if (string.IsNullOrEmpty(did) || !seen.Add(did)) continue;
                if (!byDid.TryGetValue(did, out var member)) continue;
                if (IsDeletedDevice(member) || member.IsOnline) continue;                 // 组在线：只补掉线的那一盏
                if (_hiddenDids.Contains(did)) continue;
                if (!member.IsLightLike && !member.CanStandInForLight) continue;
                // 组关系没展开、已经单独铺成卡的不重复列
                if (listed.Contains(did)) continue;
                result.Add(member);
            }
        }
        return result;
    }

    /// <summary>组在线、且组里真有成员可查的灯组：成员掉线要能单独露出来。</summary>
    private static bool IsOnlineLightGroup(MijiaDevice device) =>
        device.IsGroup && device.IsLightLike && device.IsOnline && !device.IsHidden
        && device.GroupMembers.Count > 0;

    /// <summary>
    /// 桌面「全屋灯光分区」的灯光卡来源：与全屋灯光弹窗同一口径
    /// （真灯 + 手动标成灯具的开关 + 绑灯的按键，再补上该露出来的灯组成员），亮着的排前面。
    /// </summary>
    public List<MijiaDevice> BuildLightZoneDevices()
    {
        var pool = _cardDevices.Where(d => !d.IsHidden);
        var members = GroupMemberLightRows();
        return OrderDevices(pool.Where(d => d.IsLightLike || d.IsBoundLightKey).Concat(members))
            .OrderBy(d => d.IsOnline && d.LitLightUnits > 0 ? 0 : 1)
            .ToList();
    }

    /// <summary>
    /// 同步统计卡弹窗的清单（弹窗开着时轮询与开关动作都会走到这里，设备状态变了列表跟着变）。
    /// 同实例同顺序时不重建：Clear+Add 会让每张卡重新绑定并重排文字，
    /// 而重排在字体缓存里只增不减，每轮刷新整批重建会把内存一直顶上去。
    /// </summary>
    private void RefreshStatList()
    {
        var kind = _statListKind;
        // 清单一律按「卡片」列：按键独立时多键开关已经按路铺开，全屋灯光里就是这一键一盏，
        // 不会再把整块四键面板当成一台设备塞进来。
        // 手动隐藏的设备只留在首页「已隐藏」那一段，类型卡弹窗里不再出现；
        // 离线清单例外：掉线是整台设备的事，隐藏与否都该看得见它联不上。
        var pool = kind == StatListKind.Offline
            ? _visibleDevices
            : _cardDevices.Where(d => !d.IsHidden).ToList();
        // 灯组的成员灯不单独上屏（组卡代表整组），但整组离线、或组里某一盏掉线时，
        // 清单里就看不出哪一盏还能控 / 哪一盏掉了。这里把该露出来的成员补进灯光清单：
        // 只作可见性，不计盏数（盏数仍按组算），重连后这一行自己消失。
        // 离线清单同理：组还在线时，组里掉线的那一盏要自己占一行，否则清单比实际少一台。
        var offlineMembers = kind switch
        {
            StatListKind.Lights => GroupMemberLightRows(),
            StatListKind.Offline => OfflineGroupMemberRows(),
            _ => new List<MijiaDevice>(),
        };
        var memberRows = offlineMembers.Count == 0 ? null : new HashSet<MijiaDevice>(offlineMembers);
        var all = kind switch
        {
            // 灯光清单：真灯 + 手动标成灯具的插座 / 通断器 / 开关；亮着的排上面。
            // 绑定了真实灯的无线按键也列进来（它是用户平时按的那个键），但灯数仍按那盏灯算一次
            StatListKind.Lights => OrderDevices(pool.Where(d => d.IsLightLike || d.IsBoundLightKey).Concat(offlineMembers))
                .OrderBy(d => d.IsOnline && IsLitLightCard(d) ? 0 : 1).ToList(),
            StatListKind.Curtains => OnFirst("curtain", pool),
            StatListKind.Ac => OnFirst("ac", pool),
            // 监控没有「开着的排上面」这回事，在线（能拉画面）的排前
            StatListKind.Cameras => OrderDevices(pool.Where(d => d.IsCamera))
                .OrderBy(d => d.IsOnline ? 0 : 1).ToList(),
            _ => OrderDevices(pool.Where(d => !d.IsOnline).Concat(offlineMembers)).ToList(),
        };
        // 页签按整份清单铺（只列真有设备的房间），再按选中房间筛出上屏的那一份
        SyncStatRoomTabs(all);
        var list = _statRoom == "全部"
            ? all
            : all.Where(d => string.Equals(d.RoomName, _statRoom, StringComparison.Ordinal)).ToList();
        if (!SameSequence(StatDevices, list))
        {
            StatDevices.Clear();
            foreach (var d in list) StatDevices.Add(d);
        }

        // 灯光 / 窗帘 / 空调按开关状态切成两段：上面已打开、下面未打开（离线的一律算未打开）
        var splitGroups = kind is StatListKind.Lights or StatListKind.Curtains or StatListKind.Ac;
        var on = splitGroups ? list.Where(d => IsOnUnit(d, kind)).ToList() : list;
        var off = splitGroups
            ? list.Where(d => !IsOnUnit(d, kind)).ToList()
            : new List<MijiaDevice>();
        FillStatDevices(StatOnDevices, on);
        FillStatDevices(StatOffDevices, off);
        HasStatOnDevices = on.Count > 0;
        HasStatOffDevices = off.Count > 0;
        HasStatDevices = list.Count > 0;
        StatListTitle = kind switch
        {
            StatListKind.Lights => "全屋灯光",
            StatListKind.Curtains => "全屋窗帘",
            StatListKind.Ac => "全屋空调",
            StatListKind.Cameras => "全屋监控",
            _ => "离线设备",
        };
        // 量词与动词按类型走：写死一个会出现「3 台窗帘」「开窗帘的电源键」
        var unit = kind switch { StatListKind.Lights => "盏", StatListKind.Curtains => "副", _ => "台" };
        var verb = kind switch { StatListKind.Lights => "开关灯", StatListKind.Curtains => "开合", StatListKind.Ac => "开关", _ => "控制" };
        // 灯光按「盏」数：多键墙开标了几个键就算几盏，与统计卡数字同一口径；
        // 绑定了真实灯的按键本身不添盏，但它单独列成一张卡，这里按 1 条算，免得「已打开 0 盏」下面还摆着亮着的卡片
        Func<MijiaDevice, int> unitOf = kind == StatListKind.Lights
            ? d => memberRows != null && memberRows.Contains(d)
                ? 0
                : Math.Max(d.LightUnitCount, d.IsBoundLightKey ? 1 : 0)
            : _ => 1;
        var units = list.Sum(unitOf);
        // 两段小标题按段内的量词数算：灯按盏，窗帘 / 空调按副 / 台
        var onUnits = on.Sum(unitOf);
        var offUnits = off.Sum(unitOf);
        ShowStatOnHeader = splitGroups && on.Count > 0;
        ShowStatOffHeader = splitGroups && off.Count > 0;
        StatOnHeader = $"已打开 · {onUnits} {unit}";
        StatOffHeader = $"未打开 · {offUnits} {unit}";
        StatListSubtitle = HasStatDevices
            ? kind switch
            {
                StatListKind.Offline => $"共 {list.Count} 台 · 云端失联，指令下发不会生效",
                // 监控卡点进来是看画面，不是开关设备：副标题直接写清楚怎么进去
                StatListKind.Cameras => $"共 {list.Count} 台 · 在线的点卡片就能看实时画面",
                // 灯光里可能混着多键墙开（卡片上没有电源键），所以只说「点卡片进去开关」
                StatListKind.Lights => $"共 {units} 盏 · 点卡片进去开关灯",
                _ => $"共 {units} {unit} · 点卡片看详情，点电源键{verb}",
            }
            : null;
        StatListEmptyText = kind switch
        {
            StatListKind.Lights => "家里还没有识别到灯，插座 / 开关接的灯可以在设备详情里标一下",
            StatListKind.Curtains => "家里还没有识别到窗帘",
            StatListKind.Ac => "家里还没有识别到空调",
            StatListKind.Cameras => "家里还没有识别到摄像头",
            _ => "所有设备都在线，暂无离线设备",
        };

        // 批量全开 / 全关分两层：标题栏那对永远是全屋（不看页签），页签下面那对只打当前选中的房间。
        // 监控 / 离线没有可批量下发的动作，整块不给；类型卡有设备时两对都常驻，没得开 / 没得关只置灰。
        _statAllDevices = all;
        _statScopeDevices = list;
        var batchKind = kind is StatListKind.Lights or StatListKind.Curtains or StatListKind.Ac;
        ShowStatBatchActions = batchKind && all.Count > 0;
        if (batchKind)
        {
            var (allOn, allOff) = BatchUnitCounts(all, kind);
            CanTurnOnAllStatDevices = allOn > 0;
            CanTurnOffAllStatDevices = allOff > 0;
            TurnOnAllStatTip = BatchTip(kind, "全屋", allOn, true);
            TurnOffAllStatTip = BatchTip(kind, "全屋", allOff, false);

            var roomText = string.Equals(_statRoom, "全部", StringComparison.Ordinal)
                ? "全部房间"
                : $"「{_statRoom}」";
            var (roomOn, roomOff) = BatchUnitCounts(list, kind);
            CanTurnOnStatRoom = roomOn > 0;
            CanTurnOffStatRoom = roomOff > 0;
            TurnOnStatRoomTip = BatchTip(kind, roomText, roomOn, true);
            TurnOffStatRoomTip = BatchTip(kind, roomText, roomOff, false);
        }
        else
        {
            CanTurnOnAllStatDevices = false;
            CanTurnOffAllStatDevices = false;
            CanTurnOnStatRoom = false;
            CanTurnOffStatRoom = false;
            TurnOnAllStatTip = "";
            TurnOffAllStatTip = "";
            TurnOnStatRoomTip = "";
            TurnOffStatRoomTip = "";
        }

        // 房间那对挂在第一段标题右边：有「已打开」段就挂那段，全关着时挂「未打开」段
        ShowStatBatchOnHeader = ShowStatBatchActions && ShowStatOnHeader;
        ShowStatBatchOffHeader = ShowStatBatchActions && !ShowStatOnHeader;
    }

    /// <summary>
    /// 一份清单里还能开 / 还开着的量：灯按盏算（多键只数标了灯的键，绑灯的按键也算一盏），
    /// 窗帘 / 空调按台算。离线的不进任何一边——它现在收不到指令。
    /// 亮着的盏数和清单分段同一口径，只认 <see cref="MijiaDevice.LitLightUnits"/>。
    /// </summary>
    private static (int On, int Off) BatchUnitCounts(IReadOnlyList<MijiaDevice> scope, StatListKind kind)
    {
        var on = 0;
        var off = 0;
        foreach (var d in scope)
        {
            if (!d.IsOnline) continue;
            if (kind == StatListKind.Lights)
            {
                var units = Math.Max(d.LightUnitCount, d.IsBoundLightKey ? 1 : 0);
                var lit = Math.Max(0, d.LitLightUnits);
                on += Math.Max(0, units - lit);
                off += lit;
            }
            else if (d.IsOn) off++;
            else on++;
        }
        return (on, off);
    }

    /// <summary>批量钮的悬停提示：把范围（全屋 / 某间房）、量和动词都说清楚，窗帘写「合上」。</summary>
    private static string BatchTip(StatListKind kind, string scope, int count, bool on) => kind switch
    {
        StatListKind.Lights => on
            ? count > 0 ? $"把{scope}关着的 {count} 盏灯全部打开" : $"{scope}的灯已经全开"
            : count > 0 ? $"把{scope}亮着的 {count} 盏灯全部关掉" : $"{scope}的灯已经全关",
        StatListKind.Curtains => on
            ? count > 0 ? $"把{scope}合着的 {count} 副窗帘全部打开" : $"{scope}的窗帘已经全开"
            : count > 0 ? $"把{scope}开着的 {count} 副窗帘全部合上" : $"{scope}的窗帘已经全关",
        _ => on
            ? count > 0 ? $"把{scope}关着的 {count} 台空调全部打开" : $"{scope}的空调已经全开"
            : count > 0 ? $"把{scope}开着的 {count} 台空调全部关掉" : $"{scope}的空调已经全关",
    };

    /// <summary>
    /// 清单里的一台设备算不算「已打开」：灯光看亮着的盏数（多键只算标了灯的键），
    /// 窗帘 / 空调看整机开关；离线的一律算未打开——它现在发不出指令，放上面反而误导。
    /// 灯一律只认 <see cref="MijiaDevice.LitLightUnits"/>：绑灯的按键已经在那里按被绑定灯
    /// （在线且开）算过了，不能再拿整张卡的 IsOn 兜底——那可能是被绑定灯掉线前留下的旧值，
    /// 也可能是同一块多键面板上另一路（风扇 / 插座）还在开，两种都会把灯数算多一盏，
    /// 和首页「灯光 N / M」那张卡对不上。
    /// </summary>
    private static bool IsOnUnit(MijiaDevice device, StatListKind kind) =>
        device.IsOnline && (kind == StatListKind.Lights
            ? device.LitLightUnits > 0
            : device.IsOn);

    /// <summary>这张灯光卡现在是不是亮着：真灯 / 标注的键看灯数，绑灯的按键也看它跟的那盏灯（同一口径）。</summary>
    private static bool IsLitLightCard(MijiaDevice device) => device.LitLightUnits > 0;

    /// <summary>同实例同顺序就不重建：重构集合会让卡片全部重绑重排，字体缓存只增不减。</summary>
    private static void FillStatDevices(ObservableCollection<MijiaDevice> target, List<MijiaDevice> items)
    {
        if (SameSequence(target, items)) return;
        target.Clear();
        foreach (var device in items) target.Add(device);
    }

    /// <summary>
    /// 取某个设备图标 key 对应的设备清单：开着的排在上边（与统计卡数字同一口径：在线且开），
    /// OrderBy 稳定，两组内部都保持原来的拼音序。
    /// </summary>
    private static List<MijiaDevice> OnFirst(string iconKey, IEnumerable<MijiaDevice> src) =>
        OrderDevices(src.Where(d => d.IconKey == iconKey))
            .OrderBy(d => d.IsOnline && d.IsOn ? 0 : 1)
            .ToList();

    private void UpdateBanner()
    {
        var list = _selectedRoom == "全部"
            ? _visibleDevices
            : _visibleDevices.Where(d => d.RoomName == _selectedRoom).ToList();
        BannerTitle = _selectedRoom == "全部" ? "全屋设备" : _selectedRoom;
        BannerDesc = _selectedRoom == "全部"
            ? "统一管理家中所有智能设备与传感器"
            : $"{_selectedRoom} 内的设备与状态";
        BannerIconKey = Rooms.FirstOrDefault(c => c.Name == _selectedRoom)?.IconKey ?? "house";
        BannerCustomIcon = Rooms.FirstOrDefault(c => c.Name == _selectedRoom)?.CustomIcon;
        BannerTotal = list.Count;
        BannerOn = list.Count(d => d.IsOn);
        // 离线数要和房间底部离线区一致：组里掉线的那一盏也算一台，组本身仍在线
        BannerOffline = list.Count(d => !d.IsOnline)
            + OfflineGroupMemberRows().Count(d =>
                _selectedRoom == "全部" || string.Equals(d.RoomName, _selectedRoom, StringComparison.Ordinal));
        BannerLightOn = list.Sum(d => d.IsOnline ? d.LitLightUnits : 0);
        BannerLightTotal = list.Sum(d => d.IsOnline ? d.LightUnitCount : 0);
    }

    /// <summary>
    /// 环境概览：优先取一台同时有温湿度的在线设备作为展示来源，否则对全屋读数取平均。
    /// 明细里列出每台有读数的设备，耗材单独在 <see cref="RebuildConsumables"/> 汇总。
    /// </summary>
    private void RecomputeEnvironment()
    {
        // 环境概览只统计温湿度读数；插座外显的功率不算环境读数；
        // 热水器/净水器的 temperature 是水温，也不进室温口径
        var readings = _allDevices
            .Where(d => !IsDeletedDevice(d) && !d.IsWaterDevice && (d.TemperatureC.HasValue || d.Humidity.HasValue))
            .ToList();
        HasEnvironment = readings.Count > 0;

        EnvReadings.Clear();
        foreach (var d in readings.OrderBy(d => d.RoomName).ThenBy(d => d.Name, DeviceNameComparer))
        {
            var itemTemp = d.TemperatureC;
            var itemHum = d.Humidity;
            EnvReadings.Add(new EnvReadingItem
            {
                Title = d.Name,
                Subtitle = string.IsNullOrEmpty(d.RoomName) ? "未分配房间" : d.RoomName,
                // 温度是主读数；只有湿度时退回湿度，温湿度都有时湿度作次要读数
                Value = itemTemp.HasValue ? $"{itemTemp.Value:0.#}℃" : itemHum.HasValue ? $"{itemHum.Value:0.#}%" : d.MetricsText,
                Extra = itemTemp.HasValue && itemHum.HasValue ? $"{itemHum.Value:0.#}%" : ""
            });
        }
        EnvReadingsCountText = readings.Count > 0 ? $"{readings.Count} 台设备" : "";

        var source = _allDevices.FirstOrDefault(d =>
            !IsDeletedDevice(d) && d.IsOnline && !d.IsWaterDevice && d.TemperatureC.HasValue && d.Humidity.HasValue);
        double? temp = source?.TemperatureC;
        double? hum = source?.Humidity;
        if (source == null)
        {
            var temps = _allDevices.Where(d => !IsDeletedDevice(d) && !d.IsWaterDevice && d.TemperatureC.HasValue)
                .Select(d => d.TemperatureC!.Value).ToList();
            var hums = _allDevices.Where(d => !IsDeletedDevice(d) && !d.IsWaterDevice && d.Humidity.HasValue)
                .Select(d => d.Humidity!.Value).ToList();
            temp = temps.Count > 0 ? temps.Average() : null;
            hum = hums.Count > 0 ? hums.Average() : null;
        }

        // 趋势卡里选了温湿度设备时，顶部胶囊跟着那台设备自己的读数走；
        // 勾了多台就取它们的平均；没选（全屋叠加）或选中的设备这两项暂时没数，仍退回上面的全屋口径。
        var tempPick = PickEnvSource(SelectedTempSource, d => d.IsWaterDevice ? null : d.TemperatureC,
            SelectedTempPrimary);
        var humPick = PickEnvSource(SelectedHumSource, d => d.IsWaterDevice ? null : d.Humidity,
            SelectedHumPrimary);
        // 趋势卡里把温湿度设备全取消勾选时，胶囊也照实显示「—」，别偷偷退回全屋值
        var displayTemp = tempPick.Value
            ?? (SourcePick.Parse(SelectedTempSource).Empty ? null : temp);
        var displayHum = humPick.Value
            ?? (SourcePick.Parse(SelectedHumSource).Empty ? null : hum);

        EnvTemperatureText = displayTemp.HasValue ? $"{displayTemp.Value:0.#}℃" : "—";
        EnvHumidityText = displayHum.HasValue ? $"{displayHum.Value:0.#}%" : "—";
        EnvTemperatureValue = displayTemp.HasValue ? $"{displayTemp.Value:0.#}" : "—";
        EnvTemperatureUnit = displayTemp.HasValue ? "℃" : "";
        EnvHumidityValue = displayHum.HasValue ? $"{displayHum.Value:0.#}" : "—";
        EnvHumidityUnit = displayHum.HasValue ? "%" : "";
        EnvSourceText = EnvSourceDescription(tempPick.Device, tempPick.Count,
            humPick.Device, humPick.Count, source, temp, hum);

        // 首页趋势卡与概览共用同一份读数；每拍都调，内部按 5 分钟一格节流
        _liveTemp = temp;
        _liveHumidity = hum;
        SampleTrendNow();
        _ = RefreshEnergyStatsAsync();  // 云端电量统计 10 分钟刷一次，内部自己节流
    }

    /// <summary>
    /// 概览胶囊与趋势卡大数字用同一套口径：看当前勾选的设备（没勾＝全屋带这项读数的设备），
    /// 只有一台就取那台的值，多台取有读数的几台平均；一台有数的都没有就返回空值。
    /// <c>Count</c> 是参与取数的设备数，供明细里的来源说明使用。
    /// </summary>
    private (double? Value, MijiaDevice? Device, int Count) PickEnvSource(string raw, Func<MijiaDevice, double?> read,
        string primaryDid = "")
    {
        if (string.IsNullOrEmpty(raw)) return (null, null, 0);
        var pick = SourcePick.Parse(raw);
        if (pick.Empty) return (null, null, 0);

        var candidates = TrendDevices
            .Where(d => pick.AllHome || pick.Dids.Contains(d.TargetDid, StringComparer.Ordinal))
            .ToList();

        // 点行身单选出来的当前值来源：大数字和概览都固定报它自己的读数
        if (primaryDid.Length > 0 &&
            candidates.FirstOrDefault(d => string.Equals(d.TargetDid, primaryDid, StringComparison.Ordinal)) is { } primary &&
            read(primary) is { } primaryValue)
            return (primaryValue, primary, 1);

        var valued = candidates.Where(d => read(d) is not null).ToList();
        if (valued.Count == 0) return (null, null, 0);
        if (valued.Count == 1) return (read(valued[0]), valued[0], 1);

        var sum = 0.0;
        foreach (var d in valued) sum += read(d)!.Value;
        return (sum / valued.Count, null, valued.Count);
    }

    /// <summary>明细里的来源说明：温湿度各来自哪台设备 / 几台平均，只选了一边时说明另一边仍走全屋平均。</summary>
    private static string EnvSourceDescription(MijiaDevice? tempDevice, int tempCount,
        MijiaDevice? humDevice, int humCount,
        MijiaDevice? fallbackSource, double? fallbackTemp, double? fallbackHum)
    {
        var tempPart = tempDevice is not null
            ? $"温度 {tempDevice.Name}"
            : tempCount > 1 ? $"温度 {tempCount} 台平均" : null;
        var humPart = humDevice is not null
            ? $"湿度 {humDevice.Name}"
            : humCount > 1 ? $"湿度 {humCount} 台平均" : null;

        if (tempDevice is not null && humDevice is not null && tempDevice.TargetDid == humDevice.TargetDid)
            return $"数据来自 {tempDevice.Name}";
        if (tempPart is not null && humPart is not null) return $"{tempPart} · {humPart}";
        if (tempPart is not null) return $"{tempPart} · 湿度全屋平均";
        if (humPart is not null) return $"温度全屋平均 · {humPart}";
        return fallbackSource is not null
            ? $"数据来自 {fallbackSource.Name}"
            : (fallbackTemp.HasValue || fallbackHum.HasValue ? "全屋读数平均" : "");
    }

    /// <summary>全屋耗材汇总：不足的排前面，同组内余量低的更靠前。</summary>
    private void RebuildConsumables()
    {
        var items = new List<ConsumableItem>();
        foreach (var d in _allDevices)
        {
            if (IsDeletedDevice(d)) continue;
            foreach (var c in d.Consumables.Where(c => c.HasValue))
                items.Add(new ConsumableItem
                {
                    DeviceName = d.Name,
                    Desc = c.Desc,
                    ValueText = c.ValueText,
                    Percent = c.Percent,
                    IsLow = c.IsLow
                });
        }

        items.Sort((a, b) =>
        {
            if (a.IsLow != b.IsLow) return a.IsLow ? -1 : 1;
            return a.Percent.CompareTo(b.Percent);
        });

        ConsumableItems.Clear();
        foreach (var i in items) ConsumableItems.Add(i);
        HasConsumables = items.Count > 0;
        ConsumableLowCount = items.Count(i => i.IsLow);
        HasConsumableWarning = ConsumableLowCount > 0;
    }

    /// <summary>环境概览「查看明细」：用弹窗展示逐设备读数与耗材，避免把首页撑高。</summary>
    [RelayCommand]
    private void OpenEnvDetail() => IsEnvDetailOpen = true;

    [RelayCommand]
    private void CloseEnvDetail() => IsEnvDetailOpen = false;

    /// <summary>「灯光」卡：弹窗列全屋灯（含关着的，便于直接开灯）。</summary>
    [RelayCommand]
    private void OpenLightList() => OpenStatList(StatListKind.Lights);

    /// <summary>「窗帘」卡：同一个弹窗，换成全屋窗帘。</summary>
    [RelayCommand]
    private void OpenCurtainList() => OpenStatList(StatListKind.Curtains);

    /// <summary>「空调」卡：同一个弹窗，换成全屋空调。</summary>
    [RelayCommand]
    private void OpenAcList() => OpenStatList(StatListKind.Ac);

    /// <summary>
    /// 「监控」卡：打开监控大屏——家里所有摄像头一屏铺开，每一路自己静音 / 停止。
    /// 一台摄像头都没有时仍落回「全屋监控」空清单，给一句「还没识别到摄像头」。
    /// </summary>
    [RelayCommand]
    private void OpenCameraList()
    {
        if (CamerasForWall.Count == 0)
        {
            OpenStatList(StatListKind.Cameras);
            return;
        }
        CameraWallHost.Open(this);
    }

    /// <summary>「在线设备」卡：弹窗列离线设备。</summary>
    [RelayCommand]
    private void OpenOfflineList() => OpenStatList(StatListKind.Offline);

    private void OpenStatList(StatListKind kind)
    {
        _statListKind = kind;
        // 每次打开都从「全部」开始：进来先看全屋，想缩小范围再点房间页签
        _statRoom = "全部";
        // 口径先落一次，卡片与弹窗同一时刻打开时不闪旧数据
        RefreshStatList();
        IsStatListOpen = true;
    }

    /// <summary>弹窗顶部的房间页签：换一间房就按房间重列清单，页签下面那对「全开 / 全关」跟着这份清单走。</summary>
    [RelayCommand]
    private void PickStatRoom(StatRoomTab? tab)
    {
        if (tab == null || string.Equals(_statRoom, tab.Name, StringComparison.Ordinal)) return;
        _statRoom = tab.Name;
        RefreshStatList();
    }

    [RelayCommand]
    private void CloseStatList()
    {
        IsStatListOpen = false;
        _drawerFromStatList = false;
    }

    /// <summary>
    /// 弹窗标题栏的全屋「全开 / 全关」：全屋口径，不看当前页签——停在某一间房时也能一键管整屋。
    /// </summary>
    [RelayCommand]
    private Task TurnOnAllStatDevices() => SetStatDevicesAsync(_statAllDevices, true);

    [RelayCommand]
    private Task TurnOffAllStatDevices() => SetStatDevicesAsync(_statAllDevices, false);

    /// <summary>页签下面那对：只动当前所选房间（「全部」时就是全屋），固定在清单上方。</summary>
    [RelayCommand]
    private Task TurnOnStatRoom() => SetStatDevicesAsync(_statScopeDevices, true);

    [RelayCommand]
    private Task TurnOffStatRoom() => SetStatDevicesAsync(_statScopeDevices, false);

    /// <summary>
    /// 批量开 / 关：先按当前清单取快照（每台下发完都会重排清单，弹窗开着时轮询也会同步），
    /// 再串行逐台下发，别把批量请求一次砸给云端。只动在线且确实需要改的那几台。
    /// </summary>
    private async Task SetStatDevicesAsync(IReadOnlyList<MijiaDevice> scope, bool on)
    {
        if (_statListKind == StatListKind.Lights)
        {
            await SetLightsBatchAsync(scope, on);
            return;
        }

        var targets = new List<MijiaDevice>();
        foreach (var device in scope)
        {
            if (!device.IsOnline) continue;
            var wanted = on ? !device.IsOn : device.IsOn;
            if (wanted) targets.Add(device);
        }

        foreach (var device in targets)
        {
            if (on) await TurnOnDeviceAsync(device);
            else await TurnOffDeviceAsync(device);
        }
    }

    /// <summary>桌面全屋灯光分区的「全开 / 全关」：与全屋灯光弹窗同一套判定与串行下发。</summary>
    public Task SetZoneLightsAsync(IReadOnlyList<MijiaDevice> scope, bool on)
        => SetLightsBatchAsync(scope, on);

    /// <summary>
    /// 灯光批量下发：只动在线且确实需要改的灯（悬停提示的盏数与这里同一口径），
    /// 多键面板只开 / 关标了灯的键，绑了真实灯的按键按被绑定灯的状态走。
    /// </summary>
    private async Task SetLightsBatchAsync(IReadOnlyList<MijiaDevice> scope, bool on)
    {
        var targets = new List<MijiaDevice>();
        foreach (var device in scope)
        {
            if (!device.IsOnline) continue;
            var wanted = on ? device.IsLightLike && device.LightUnitCount > device.LitLightUnits : IsLitLightCard(device);
            if (wanted) targets.Add(device);
        }

        foreach (var device in targets)
        {
            if (on) await TurnOnLightAsync(device);
            else await TurnOffLightAsync(device);
        }
    }

    /// <summary>
    /// 首页某个房间标题上的「一键全关」：只关这一间里开着的灯（在线且开），其他设备不动。
    /// 取快照再逐台下发，开关过程中房间标题的灯数会跟着一起回落。
    /// </summary>
    [RelayCommand]
    private async Task TurnOffRoomLights(DeviceGroup? group)
    {
        if (group == null) return;
        await TurnOffLightsAsync(_visibleDevices.Where(d => d.RoomName == group.Name));
    }

    /// <summary>房间页横幅上的「一键全关」：当前房间（「全部」时为全屋）里开着的灯全部关掉。</summary>
    [RelayCommand]
    private async Task TurnOffSelectedRoomLights()
    {
        await TurnOffLightsAsync(_selectedRoom == "全部"
            ? _visibleDevices
            : _visibleDevices.Where(d => d.RoomName == _selectedRoom));
    }

    private async Task TurnOffLightsAsync(IEnumerable<MijiaDevice> scope)
    {
        var targets = scope
            .Where(d => d.IsLightLike && d.IsOnline && d.LitLightUnits > 0)
            .ToList();
        foreach (var device in targets)
            await TurnOffLightAsync(device);
    }

    /// <summary>
    /// 首页某个房间标题上的「一键全开」：把这间屋里还关着的灯（在线、能开）逐盏打开，
    /// 已经亮着的跳过，其他设备（空调 / 风扇 / 插座）一概不动。
    /// </summary>
    [RelayCommand]
    private async Task TurnOnRoomLights(DeviceGroup? group)
    {
        if (group == null) return;
        await TurnOnLightsAsync(_visibleDevices.Where(d => d.RoomName == group.Name));
    }

    /// <summary>房间页横幅上的「一键全开」：当前房间（「全部」时为全屋）里关着的灯全部打开。</summary>
    [RelayCommand]
    private async Task TurnOnSelectedRoomLights()
    {
        await TurnOnLightsAsync(_selectedRoom == "全部"
            ? _visibleDevices
            : _visibleDevices.Where(d => d.RoomName == _selectedRoom));
    }

    private async Task TurnOnLightsAsync(IEnumerable<MijiaDevice> scope)
    {
        var targets = scope
            .Where(d => d.IsLightLike && d.IsOnline && d.LightUnitCount > d.LitLightUnits)
            .ToList();
        foreach (var device in targets)
            await TurnOnLightAsync(device);
    }

    /// <summary>
    /// 打开一盏灯：多键设备只补标了灯的键，同面板上的风扇 / 插座不跟着开；
    /// 其余走普通开设备那条路。
    /// </summary>
    private async Task TurnOnLightAsync(MijiaDevice device)
    {
        if (!device.IsLight && !device.IsMarkedLight && device.HasMarkedChannels)
        {
            foreach (var channel in device.Channels
                         .Where(c => c.IsMarkedLight && !(c.IsBound ? c.BoundIsOn : c.IsOn)).ToList())
            {
                channel.IsOn = true;
                await ToggleChannelAsync(channel);
            }
            return;
        }
        await TurnOnDeviceAsync(device);
    }

    /// <summary>
    /// 关掉一台「灯」：多键设备只关标了灯的键，别把同面板上的风扇 / 插座一起带了；
    /// 其余走普通关设备那条路。
    /// </summary>
    private async Task TurnOffLightAsync(MijiaDevice device)
    {
        if (!device.IsLight && !device.IsMarkedLight && device.HasMarkedChannels)
        {
            foreach (var channel in device.Channels
                         .Where(c => c.IsMarkedLight && (c.IsBound ? c.BoundIsOn : c.IsOn)).ToList())
            {
                channel.IsOn = false;
                await ToggleChannelAsync(channel);
            }
            return;
        }
        await TurnOffDeviceAsync(device);
    }

    [RelayCommand]
    private void PickRoom(RoomChip? chip)
    {
        if (chip == null) return;
        _selectedRoom = chip.Name;
        SelectedNavIndex = 1;
        SyncRoomChips();
        ApplyFilter();
    }

    /// <summary>
    /// 首页「全部设备」、总设备卡这类入口：跳到房间页并且真的停在「全部」。
    /// 只切导航索引的话，房间页会沿用侧栏上次离开的那间房，看起来像点错了。
    /// </summary>
    public void ShowAllDevices()
    {
        _selectedRoom = "全部";
        SelectedNavIndex = 1;
        SyncRoomChips();
        ApplyFilter();
    }

    // ===== 自定义房间 / 场景图标（右键菜单与房间横幅共用一套入口） =====

    /// <summary>视图订阅后弹出图标选择窗；视图模型只负责说明「给谁换」。</summary>
    public event EventHandler<CustomIconTarget>? IconEditorRequested;

    /// <summary>卡片右键菜单发起强确认删除：主窗口弹确认窗，用户确认后才执行真正的删除。</summary>
    public event EventHandler<ConfirmDeleteRequest>? DeleteConfirmRequested;

    [RelayCommand]
    private void EditRoomIcon(RoomChip? chip)
    {
        if (chip == null) return;
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            CustomIconStore.RoomScope, chip.Name, $"房间图标 · {chip.Name}"));
    }

    /// <summary>房间页横幅图标直接点一下：给当前选中的房间换图。</summary>
    [RelayCommand]
    private void EditSelectedRoomIcon()
    {
        var chip = Rooms.FirstOrDefault(c => c.Name == _selectedRoom);
        if (chip == null) return;
        EditRoomIcon(chip);
    }

    /// <summary>房间页横幅右键：当前房间回到默认画法。</summary>
    [RelayCommand]
    private void ResetSelectedRoomIcon()
    {
        var chip = Rooms.FirstOrDefault(c => c.Name == _selectedRoom);
        if (chip == null || !chip.HasCustomIcon) return;
        if (CustomIconStore.Clear(CustomIconStore.RoomScope, chip.Name))
            Log($"「{chip.Name}」已恢复默认图标");
    }

    /// <summary>设备图标存哪（单键开关按通道、其余按 did）统一由 <see cref="CustomIconStore.DeviceTarget"/> 决定。</summary>
    private static (string Scope, string Key) DeviceIconTarget(MijiaDevice device) => CustomIconStore.DeviceTarget(device);

    /// <summary>设备详情抽屉里的图标入口：换完卡片、详情头和桌面组件一起更新。</summary>
    [RelayCommand]
    private void EditDrawerDeviceIcon()
    {
        var device = DrawerDevice;
        if (device == null || string.IsNullOrEmpty(device.Did)) return;
        var (scope, key) = DeviceIconTarget(device);
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            scope, key, $"设备图标 · {EditableNameOf(device)}",
            Description: DeviceIconDescription(device),
            CurrentIcon: device.CustomIcon?.Image ?? device.Icon));
    }

    /// <summary>「编辑」弹窗里的图标入口：目标可能是右键卡片，不一定是抽屉当前设备。</summary>
    [RelayCommand]
    private void EditInfoDeviceIcon()
    {
        var device = InfoDevice;
        if (device == null || string.IsNullOrEmpty(device.Did)) return;
        var (scope, key) = DeviceIconTarget(device);
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            scope, key, $"设备图标 · {EditableNameOf(device)}",
            Description: DeviceIconDescription(device),
            CurrentIcon: device.CustomIcon?.Image ?? device.Icon));
    }

    /// <summary>单键开关换图会同时改三处，弹窗里把这件事说清楚；多键 / 其他设备沿用默认说明。</summary>
    private static string? DeviceIconDescription(MijiaDevice device) =>
        device.IsChannelCard ? "只换这一个按键的图，整台开关和其他键不变"
        : device.SingleKeyIconKey is null ? null : "这张图会同时用在设备卡、详情头和灯具归类上，保存后立即生效";

    /// <summary>设备详情右键：这台设备回到默认设备图 / 矢量图标。</summary>
    [RelayCommand]
    private void ResetDrawerDeviceIcon()
    {
        var device = DrawerDevice;
        if (device == null || !device.HasCustomIcon || string.IsNullOrEmpty(device.Did)) return;
        var (scope, key) = DeviceIconTarget(device);
        var cleared = CustomIconStore.Clear(scope, key);
        // 单键开关顺手把旧版按 did 存的那张一起清掉，免得恢复默认后又被它顶回来
        if (scope != CustomIconStore.DeviceScope)
            cleared |= CustomIconStore.Clear(CustomIconStore.DeviceScope, device.Did);
        if (cleared)
            Log($"「{EditableNameOf(device)}」已恢复默认图标");
    }

    [RelayCommand]
    private void EditSceneIcon(SceneCardItem? item)
    {
        if (item == null || string.IsNullOrEmpty(item.Scene.SceneId)) return;
        var kind = item.IsAutomation ? "自动化图标" : "场景图标";
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            CustomIconStore.SceneScope, item.Scene.SceneId, $"{kind} · {item.Name}"));
    }

    /// <summary>编辑弹窗基础信息卡里的图标入口：改的仍是当前这条场景的 scene_id。</summary>
    [RelayCommand]
    private void EditEditingSceneIcon()
    {
        if (!SceneEditCanChangeIcon || _editingScene is null) return;
        var kind = IsAutomationEditor ? "自动化图标" : "场景图标";
        var name = string.IsNullOrWhiteSpace(SceneEditName) ? _editingScene.Name : SceneEditName.Trim();
        IconEditorRequested?.Invoke(this, new CustomIconTarget(
            CustomIconStore.SceneScope, _editingScene.SceneId, $"{kind} · {name}", FromEditor: true));
    }

    /// <summary>编辑弹窗基础信息卡右键：当前场景回到默认画法。</summary>
    [RelayCommand]
    private void ResetEditingSceneIcon()
    {
        if (!SceneEditCanChangeIcon || _editingScene is null) return;
        if (string.IsNullOrEmpty(_editingScene.SceneId)) return;
        var name = string.IsNullOrWhiteSpace(SceneEditName) ? _editingScene.Name : SceneEditName.Trim();
        if (CustomIconStore.Clear(CustomIconStore.SceneScope, _editingScene.SceneId))
            Log($"「{name}」已恢复默认图标");
    }

    [RelayCommand]
    private void ResetRoomIcon(RoomChip? chip)
    {
        if (chip == null || !chip.HasCustomIcon) return;
        if (CustomIconStore.Clear(CustomIconStore.RoomScope, chip.Name))
            Log($"「{chip.Name}」已恢复默认图标");
    }

    [RelayCommand]
    private void ResetSceneIcon(SceneCardItem? item)
    {
        if (item == null || !item.HasCustomIcon) return;
        if (CustomIconStore.Clear(CustomIconStore.SceneScope, item.Scene.SceneId))
            Log($"「{item.Name}」已恢复默认图标");
    }

    /// <summary>图标存储变更：把同一房间 / 场景的所有展示位换成新图标，不重建列表。</summary>
    private void OnCustomIconChanged(object? sender, CustomIconChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnCustomIconChanged(sender, e));
            return;
        }

        if (e.Scope == CustomIconStore.DeviceScope)
        {
            // 恢复整机默认图标时，把这台多键开关各路单独存的图标也一起清掉：
            // 拆出去的按键卡优先用通道自己的图，只清设备那一份，独立卡仍顶着旧图不恢复。
            // 换成新图（Get 非空）时不能动各路，用户可能有意给某一键单独留图。
            if (CustomIconStore.Get(CustomIconStore.DeviceScope, e.Key) is null)
            {
                foreach (var d in _allDevices)
                {
                    if (!string.Equals(d.Did, e.Key, StringComparison.Ordinal)) continue;
                    foreach (var channel in d.Channels)
                        if (channel.ChannelIconKey is { Length: > 0 } channelKey)
                            CustomIconStore.Clear(CustomIconStore.ChannelScope, channelKey);
                }
            }

            foreach (var d in _allDevices)
                if (string.Equals(d.Did, e.Key, StringComparison.Ordinal))
                    d.ReloadCustomIcon();

            // 抽屉里的设备可能不在当前过滤列表里，单独兜一次
            if (DrawerDevice is { } drawer &&
                string.Equals(drawer.Did, e.Key, StringComparison.Ordinal))
                drawer.ReloadCustomIcon();
            // 选的是米家内置图标时写回米家设备图标
            SyncIconToMijia(e.Scope, e.Key);
            return;
        }

        if (e.Scope == CustomIconStore.RoomScope)
        {
            foreach (var chip in Rooms)
                if (string.Equals(chip.Name, e.Key, StringComparison.Ordinal))
                    chip.ReloadCustomIcon();

            foreach (var group in HomeGroups)
                if (string.Equals(group.Name, e.Key, StringComparison.Ordinal))
                    group.ReloadCustomIcon();

            if (string.Equals(_selectedRoom, e.Key, StringComparison.Ordinal))
                BannerCustomIcon = Rooms.FirstOrDefault(c => c.Name == _selectedRoom)?.CustomIcon;
            return;
        }

        if (e.Scope == CustomIconStore.ChannelScope)
        {
            // e.Key = 父设备 did:siid；父卡、按键墙和拆出去的卡片共用同一个通道实例
            foreach (var d in _allDevices)
            {
                foreach (var channel in d.Channels)
                    if (string.Equals(channel.ChannelIconKey, e.Key, StringComparison.Ordinal))
                        channel.NotifyIconChanged();
                // 单键开关整台就是这一路：这一路换了图，设备卡和详情头一起换
                if (string.Equals(d.SingleKeyIconKey, e.Key, StringComparison.Ordinal))
                    d.ReloadCustomIcon();
            }

            // 抽屉里的设备可能不在当前过滤列表里，单独兜一次
            if (DrawerDevice is { } drawer &&
                string.Equals(drawer.SingleKeyIconKey, e.Key, StringComparison.Ordinal))
                drawer.ReloadCustomIcon();
            // 选的是米家内置图标时写回米家单键图标（父 did.sN）
            SyncIconToMijia(e.Scope, e.Key);
            return;
        }

        if (e.Scope == CustomIconStore.TimerScope)
        {
            foreach (var card in TimerItems.Concat(LinkageItems))
                if (string.Equals(card.Timer.Id, e.Key, StringComparison.Ordinal))
                    card.ReloadCustomIcon();
            if (TimerEditor is { } timerEditor &&
                string.Equals(timerEditor.TimerId, e.Key, StringComparison.Ordinal))
                timerEditor.ReloadCustomIcon();
            return;
        }

        if (e.Scope != CustomIconStore.SceneScope) return;

        // 同一张卡可能同时挂在完整列表和展示列表里：按实例去重，避免重复刷新
        var seen = new HashSet<SceneCardItem>();
        foreach (var list in new[] { SceneItems, AutomationItems, DrawerScenes, DrawerAutomations })
            foreach (var card in list)
            {
                if (!string.Equals(card.Scene.SceneId, e.Key, StringComparison.Ordinal)) continue;
                if (seen.Add(card)) card.ReloadCustomIcon();
            }

        // 编辑弹窗开着同一条场景时，基础信息卡里的图标也要立即换
        if (_editingScene is { } editing &&
            string.Equals(editing.SceneId, e.Key, StringComparison.Ordinal))
            SceneEditCustomIcon = CustomIconStore.Get(CustomIconStore.SceneScope, e.Key);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        // 停在 AI 分栏时，先把选择对齐到管家当前在用的那家，语音配置也重读一遍
        if (SettingsTab == 5)
        {
            Ai.SyncFromActive();
            Speech.Reload();
        }
        IsSettingsOpen = true;
    }

    /// <summary>从摄像头提示卡直接打开「摄像头」设置页。</summary>
    [RelayCommand]
    private void OpenCameraSettings()
    {
        // 详情抽屉的遮罩压在弹窗外壳之上，留着它设置页点不动、还会被当成点空白整层关掉：
        // 先收起抽屉，设置才是唯一一层。打开设置会复位 Tab，所以顺序不能反。
        // 家具气泡开着时 CloseOverlays 只会退一层，这里先把气泡收干净，确保抽屉真的走掉。
        if (IsDrawerPopoverOpen) SetDrawerPopoverOpen(false);
        _drawerPopoverClosedAtMs = 0;
        CloseOverlays();
        IsSettingsOpen = true;
        SettingsTab = 2;
    }

    /// <summary>关于页「赞赏支持」：只打开收款码弹窗，不发任何网络请求。</summary>
    [RelayCommand]
    private void OpenSupport() => IsSupportOpen = true;

    [RelayCommand]
    private void CloseSupport() => IsSupportOpen = false;

    [RelayCommand]
    private void OpenLog() => IsLogOpen = true;

    /// <summary>详情里的气泡（窗帘动画时长）是否开着：开着时点外面先退气泡这一层，别把详情一起关。</summary>
    public bool IsDrawerPopoverOpen { get; private set; }

    private long _drawerPopoverClosedAtMs;

    /// <summary>
    /// 气泡刚刚收起：同一击的后续事件（遮罩在 PointerReleased 才处理）会晚一点到，
    /// 这段时间内的「点外面」都算退回气泡层，不再关详情。
    /// </summary>
    public bool IsDrawerPopoverRecent =>
        _drawerPopoverClosedAtMs != 0 && Environment.TickCount64 - _drawerPopoverClosedAtMs < 500;

    /// <summary>气泡开合由详情视图里的 Flyout.Opened / Closed 通知，用来做分层关闭。</summary>
    public void SetDrawerPopoverOpen(bool open)
    {
        RuntimeDiagnostics.Note($"drawer popover {(open ? "open" : "close")}");
        if (IsDrawerPopoverOpen == open) return;
        IsDrawerPopoverOpen = open;
        if (!open) _drawerPopoverClosedAtMs = Environment.TickCount64;
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        // 气泡开着（或刚收起、这一击还没走完）时只当「返回一层」：气泡先收，详情留着
        if (IsDrawerOpen && (IsDrawerPopoverOpen || IsDrawerPopoverRecent))
        {
            RuntimeDiagnostics.Note(
                $"drawer close deferred: popover open={IsDrawerPopoverOpen} recent={IsDrawerPopoverRecent}");
            return;
        }

        if (IsDrawerOpen)
            RuntimeDiagnostics.Note($"close overlays: drawer closing (popover={IsDrawerPopoverOpen} recent={IsDrawerPopoverRecent})");

        // 从灯组里点进了组内单灯：关详情只退回灯组那层，别整套一起收掉
        // （关闭钮 / 遮罩 / Esc 都走这里，和下面「清单 → 详情」同一处分层）
        if (IsDrawerOpen && CanDrawerGoBack)
        {
            DrawerBack();
            return;
        }

        // 详情是从「全屋灯光」这类清单里点开的：关详情只退回到清单那层，清单还要留在原位
        // （关闭钮 / 遮罩 / Esc 都走这里，所以统一在这一处分层）
        if (IsDrawerOpen && _drawerFromStatList)
        {
            _drawerFromStatList = false;
            if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
            ClearSpecPanel();
            IsDrawerOpen = false;
            IsDrawerInfoPopupOpen = false;
            _drawerBackStack.Clear();
            RaiseDrawerBackState();
            return;
        }

        // 关掉登录面板就打断长轮询，否则命令一直执行中，再点登录会「无反应」
        if (IsLoginOpen) CancelAuth();
        // 抽屉收起就不再需要画面：解码线程和内置画面源一起收掉，别在后台吃 CPU
        if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
        DismissDrawer();
        IsLoginOpen = false;
        IsSupportOpen = false;
        IsSettingsOpen = false;
        IsThirdPartySetupOpen = false;
        IsEnvDetailOpen = false;
        IsTrendCardEditOpen = false;
        IsStatListOpen = false;
        IsVoiceOpen = false;
        IsMusicOpen = false;
        IsHomeOpen = false;
        IsLogOpen = false;
        IsDeviceReplaceOpen = false;
    }

    /// <summary>
    /// 把抽屉整套收起，不按「退回灯组 / 回到清单」分层。
    /// 详情里点开要盖在主界面上的弹窗（例如倍率设置）时用它：
    /// 弹窗已经起来了，侧边栏还停在原地会很怪，直接用整套收起。
    /// </summary>
    private void DismissDrawer()
    {
        if (!IsDrawerOpen) return;
        // 抽屉收起就不再需要画面：解码线程和内置画面源一起收掉，别在后台吃 CPU
        if (IsCameraLive) StopCameraLiveCore("已停止内置画面");
        ClearSpecPanel();
        IsDrawerOpen = false;
        _drawerFromStatList = false;
        _drawerBackStack.Clear();
        RaiseDrawerBackState();
        IsDrawerInfoPopupOpen = false;
    }

    [RelayCommand]
    /// <summary>标题栏主题钮 / T 键：深色 → 浅色 → 毛玻璃 三档循环；不支持毛玻璃的系统只在深浅之间翻。</summary>
    private void ToggleTheme() => ThemeMode = ThemeMode switch
    {
        ThemeMode.Dark => ThemeMode.Light,
        ThemeMode.Light when GlassBrushScope.IsSupported => ThemeMode.Glass,
        _ => ThemeMode.Dark,
    };

    [RelayCommand]
    private async Task RunSceneAsync(SceneCardItem? item)
    {
        if (_client == null || item == null) return;
        item.IsRunning = true;
        try
        {
            await _client.RunSceneAsync(item.Scene);
            Log($"场景「{item.Name}」已执行");
            SceneRunNotification.Done(item.Scene);
            await RefreshStatesQuietAsync();
        }
        catch (Exception ex)
        {
            Log($"场景执行失败：{ex.Message}");
            SceneRunNotification.Failed(item.Scene, ex.Message);
        }
        finally
        {
            item.IsRunning = false;
        }
    }

    /// <summary>
    /// 只对指定设备执行这条场景里的动作：逐条 set_prop，不下发整条场景、不改云端定义。
    /// 适用于「我只想开这盏灯」，也避免场景里其他设备离线导致整条失败。
    /// </summary>
    [RelayCommand]
    private async Task RunSceneOnDeviceAsync(SceneCardItem? item)
    {
        if (_client == null || item == null) return;
        var did = item.TargetDid ?? DrawerDevice?.TargetDid;
        if (string.IsNullOrEmpty(did)) return;

        item.IsRunning = true;
        try
        {
            var (applied, skipped) = await _client.RunSceneOnDeviceAsync(item.Scene, did);
            var who = DeviceNameOf(did);
            Log(skipped > 0
                ? $"已对「{who}」单独执行场景「{item.Name}」的 {applied} 项动作（跳过 {skipped} 项无法单拆的动作）"
                : $"已对「{who}」单独执行场景「{item.Name}」的 {applied} 项动作");
            SceneRunNotification.Done(item.Scene, $"已在「{who}」上执行");
            await RefreshStatesQuietAsync();
        }
        catch (Exception ex)
        {
            Log($"单设备执行失败：{ex.Message}");
            SceneRunNotification.Failed(item.Scene, ex.Message);
        }
        finally
        {
            item.IsRunning = false;
        }
    }

    /// <summary>
    /// 启停自动化：先乐观更新开关，失败回滚。
    /// 走 SetSceneStatus（探针已确认接口），只动 enable 一个字段，不碰场景的动作定义。
    /// </summary>
    [RelayCommand]
    private async Task ToggleAutomationAsync(SceneCardItem? item)
    {
        if (_client == null || item == null || !item.IsAutomation) return;

        var target = !item.IsEnabled;
        item.IsEnabled = target;
        _togglingScenes.Add(item.Scene.SceneId);
        try
        {
            await _client.SetSceneEnabledAsync(item.Scene, target);
            item.Scene.Enable = target;
            Log($"自动化「{item.Name}」已{(target ? "开启" : "关闭")}");
            RaiseSceneCounters();
            // 启用在前：开 / 关之后这张卡要落到组里对应的位置
            RebuildAutomationGroups();
        }
        catch (Exception ex)
        {
            item.IsEnabled = !target;
            Log($"「{item.Name}」启停失败：{ex.Message}");
        }
        finally
        {
            _togglingScenes.Remove(item.Scene.SceneId);
        }
    }

    // ===== 启停态同步（手机端改动 → 本应用界面） =====

    /// <summary>正在切换中的场景 id：同步时跳过，避免把本地乐观态覆盖回去。</summary>
    private readonly HashSet<string> _togglingScenes = new(StringComparer.Ordinal);

    /// <summary>同步最小间隔：设备状态 10 秒一拍，场景启停态没必要跟着这么勤。</summary>
    /// <remarks>间隔、跳过条件与合并规则都在 <see cref="SceneEnableSync"/> 里，这里只负责取数与写界面。</remarks>
    private readonly SceneEnableSync _sceneSync = new(TimeSpan.FromSeconds(30));

    /// <summary>只有智能页或设备抽屉在前台时才需要对齐启停态，其它页面看不到这些开关。</summary>
    private bool IsSceneSurfaceActive => SelectedNavIndex == 2 || IsDrawerOpen;

    /// <summary>
    /// 把 Scene.Enable 与卡片开关对齐到云端。只改状态字段，不重建列表、不触发重建动画。
    /// force=true 用于切到智能页 / 从托盘恢复时立刻对齐一次，不受最小间隔限制。
    /// </summary>
    private async Task SyncSceneEnableStatesAsync(bool force)
    {
        if (_client == null) return;
        // 未登录、两条列表都空、上一拍未完成都跳过；间隔内除非 force 否则不重复拉
        if (!_sceneSync.ShouldRun(IsLoggedIn, SceneItems.Count, AutomationItems.Count, force, DateTime.UtcNow)) return;

        _sceneSync.Begin();
        try
        {
            var map = await _client.GetSceneEnableMapAsync();
            if (map.Count == 0) return;
            _sceneSync.Complete(DateTime.UtcNow);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 正在切换中的跳过，云端值不覆盖本地乐观态
                SceneEnableSync.ApplyEnableMap(_scenes, map, _togglingScenes);

                // 卡片开关一律跟 Scene.Enable 对齐（含多份实例：列表 / 抽屉 / 按设备分组）
                foreach (var card in SceneItems.Concat(AutomationItems)
                             .Concat(DrawerScenes).Concat(DrawerAutomations))
                {
                    if (_togglingScenes.Contains(card.Scene.SceneId)) continue;
                    card.IsEnabled = card.Scene.Enable;
                }

                // 手机端改过启停：组内「启用在前」的顺序跟着对齐
                RebuildAutomationGroups();
            });
        }
        catch
        {
            // 同步失败保持现有状态，等下一拍，不打扰用户
        }
        finally
        {
            _sceneSync.Abort();
        }
    }

    // ===================================================================
    // 自动化编辑（写云端，接口已实测：AppSceneService/Edit + Delete）
    // 报文 = GetSceneList 返回的整条原始对象，改动就地写回后原样提交。
    // ===================================================================

    public ObservableCollection<SceneEditActionRow> SceneEditRows { get; } = new();

    [ObservableProperty] private bool _isSceneEditorOpen;

    /// <summary>场景详情是否嵌在主窗口里（false = 从桌面设备弹窗发起的独立弹窗，主窗口不参与）。</summary>
    [ObservableProperty] private bool _isSceneEditorInline = true;
    [ObservableProperty] private string _sceneEditName = "";
    [ObservableProperty] private bool _sceneEditEnabled;
    [ObservableProperty] private string _sceneEditTrigger = "";
    [ObservableProperty] private string _sceneEditCondition = "";
    [ObservableProperty] private string _sceneEditActionCount = "";
    [ObservableProperty] private string _sceneEditNote = "";
    [ObservableProperty] private bool _sceneEditBusy;

    // ===== 手动场景设置（小爱别名 / 全屋页·房间页显示 / 执行通知 / 米家预设图标） =====

    /// <summary>编辑面板里的「场景设置」块只对手动场景显示。</summary>
    public bool HasManualSettings => !IsAutomationEditor;

    /// <summary>语音别名：编辑框里用逗号分隔，保存时拆成数组写进 voice_alias.alias。</summary>
    [ObservableProperty] private string _sceneEditAliases = "";
    [ObservableProperty] private bool _sceneEditWholeHome;
    [ObservableProperty] private bool _sceneEditEnablePush = true;

    /// <summary>米家预设图标（key 见 SceneDraftFactory.PresetSceneIcons）；object? 与 OptionPicker 的 SelectedValue 对齐。</summary>
    [ObservableProperty] private object? _sceneEditPresetIconValue = "default";

    public ObservableCollection<OptionItem> SceneEditIconOptions { get; } = new();

    /// <summary>房间页显示多选：来自当前家庭房间列表。</summary>
    public ObservableCollection<SceneRoomPick> SceneEditRoomPicks { get; } = new();

    private void LoadManualSettingsIntoEditor(MijiaScene scene, MijiaHome? home)
    {
        SceneEditRoomPicks.Clear();
        SceneEditIconOptions.Clear();
        foreach (var icon in SceneDraftFactory.PresetSceneIcons)
        {
            var item = new OptionItem { Label = icon.Label, Value = icon.Key };
            // 「默认」没有云端图，用当前名称对应的默认线稿当预览；改名时在 OnSceneEditNameChanged 里跟着换。
            // 其余选项先挂文字，图标从内存缓存异步取回来再补上，下拉打开时就已经带图了
            if (icon.Url.Length == 0) item.IconGeometry = SceneCardItem.SceneIconFor(SceneEditName);
            else _ = LoadSceneIconOptionAsync(item, icon.Url);
            SceneEditIconOptions.Add(item);
        }

        var settings = scene.IsAutomation || scene.Raw is null
            ? new SceneDraftFactory.ManualSceneSettings()
            : SceneDraftFactory.ReadManualSettings(scene.Raw);
        // 原始报文里没有 icon_url 时按默认图标；带了不认识的图标就保留原样，不悄悄覆盖
        SceneEditAliases = string.Join("，", settings.Aliases ?? Array.Empty<string>());
        SceneEditWholeHome = settings.WholeHome ?? false;
        SceneEditEnablePush = settings.EnablePush ?? true;
        var iconKey = settings.IconKey;
        var rawIconUrl = scene.Raw?["icon_url"]?.ToString() ?? "";
        _sceneEditKeepIconUrl = !scene.IsAutomation ? rawIconUrl : "";
        if (!scene.IsAutomation && rawIconUrl.Length > 0 && iconKey is null)
        {
            var keep = new OptionItem { Label = "原图标", Value = KeepSceneIconKey };
            _ = LoadSceneIconOptionAsync(keep, rawIconUrl);
            SceneEditIconOptions.Add(keep);
            iconKey = KeepSceneIconKey;
        }
        SceneEditPresetIconValue = iconKey ?? "default";
        SyncSceneEditIconSelection();
        RefreshSceneEditMiIconPreview();

        if (home is not null)
        {
            var picked = new HashSet<string>(settings.RoomIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            foreach (var room in home.Rooms)
            {
                if (string.IsNullOrEmpty(room.Id)) continue;
                SceneEditRoomPicks.Add(new SceneRoomPick
                {
                    Id = room.Id,
                    Name = string.IsNullOrWhiteSpace(room.Name) ? $"房间 {room.Id}" : room.Name,
                    IsSelected = picked.Contains(room.Id)
                });
            }
        }
        OnPropertyChanged(nameof(HasManualSettings));
    }

    /// <summary>把编辑框里的场景设置收成 ManualSceneSettings（别名按中英文逗号、顿号拆开）。</summary>
    private SceneDraftFactory.ManualSceneSettings ReadEditorManualSettings()
    {
        var aliases = SceneEditAliases
            .Split(new[] { ',', '，', '、', ';', '；', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .ToList();
        var iconKey = SceneEditPresetIconValue?.ToString();
        if (iconKey is null or KeepSceneIconKey) iconKey = null;
        return new SceneDraftFactory.ManualSceneSettings(
            Aliases: aliases,
            WholeHome: SceneEditWholeHome,
            RoomIds: SceneEditRoomPicks.Count == 0
                ? null
                : SceneEditRoomPicks.Where(r => r.IsSelected).Select(r => r.Id).ToList(),
            EnablePush: SceneEditEnablePush,
            IconKey: iconKey);
    }

    /// <summary>编辑弹窗基础信息卡左上角的图标预览：自定义图 > 米家预设图标 > 跟随名称的默认线稿。</summary>
    [ObservableProperty] private CustomIcon? _sceneEditCustomIcon;

    /// <summary>下拉里选中的米家预设图标解码后的预览；切换选项时异步换图。</summary>
    [ObservableProperty] private Bitmap? _sceneEditMiIcon;

    private int _sceneEditIconPreviewVersion;
    private string _sceneEditKeepIconUrl = "";
    private const string KeepSceneIconKey = "__keep__";

    public bool SceneEditHasCustomIcon => SceneEditCustomIcon is not null;

    public bool SceneEditHasMiIcon => SceneEditMiIcon is not null && SceneEditCustomIcon is null;

    public double SceneEditDefaultIconOpacity => SceneEditCustomIcon is null && SceneEditMiIcon is null ? 1 : 0;

    partial void OnSceneEditPresetIconValueChanged(object? value)
    {
        SyncSceneEditIconSelection();
        RefreshSceneEditMiIconPreview();
    }

    /// <summary>图标网格里点一格：选中值换了以后预览和格子高亮都会跟着更新。</summary>
    [RelayCommand]
    private void PickSceneIcon(OptionItem? option)
    {
        if (option is null) return;
        SceneEditPresetIconValue = option.Value;
    }

    /// <summary>米家图标网格里只有当前选中的那一格高亮。</summary>
    private void SyncSceneEditIconSelection()
    {
        foreach (var option in SceneEditIconOptions)
            option.IsSelected = Equals(option.Value, SceneEditPresetIconValue);
    }

    partial void OnSceneEditMiIconChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(SceneEditHasMiIcon));
        OnPropertyChanged(nameof(SceneEditDefaultIconOpacity));
    }

    /// <summary>按当前选中的图标 key 换预览；「原图标」保留云端原地址，默认图标清空预览。</summary>
    private async void RefreshSceneEditMiIconPreview()
    {
        if (_editingScene is null || _editingScene.IsAutomation)
        {
            SceneEditMiIcon = null;
            return;
        }
        var key = SceneEditPresetIconValue?.ToString() ?? "default";
        var url = key == KeepSceneIconKey ? _sceneEditKeepIconUrl : SceneDraftFactory.IconUrlOf(key);
        var version = ++_sceneEditIconPreviewVersion;
        SceneEditMiIcon = null;
        if (string.IsNullOrEmpty(url)) return;
        var bitmap = await ScenePresetIconCache.LoadAsync(url);
        if (version != _sceneEditIconPreviewVersion) return;
        SceneEditMiIcon = bitmap;
    }

    public Geometry SceneEditIconGeometry => SceneCardItem.SceneIconFor(SceneEditName);

    /// <summary>新建的场景还没有 scene_id，图标没处可存；先禁用入口，保存后回到智能页再换。</summary>
    public bool SceneEditCanChangeIcon =>
        IsSceneEditMode && !string.IsNullOrEmpty(_editingScene?.SceneId);

    public string SceneEditIconTip => SceneEditCanChangeIcon
        ? "点击给这个场景换一张图标（SVG 代码 / .svg 文件 / PNG）"
        : "保存到米家后可以设置场景图标";

    partial void OnSceneEditCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(SceneEditHasCustomIcon));
        OnPropertyChanged(nameof(SceneEditHasMiIcon));
        OnPropertyChanged(nameof(SceneEditDefaultIconOpacity));
    }

    partial void OnSceneEditNameChanged(string value)
    {
        // 名称决定默认线稿（回家 / 睡眠 / 观影…），输入时预览也要跟着换
        OnPropertyChanged(nameof(SceneEditIconGeometry));
        // 下拉里的「默认」选项同步换成本名称的线稿，列表里看到的和左上角预览一致
        foreach (var option in SceneEditIconOptions)
        {
            if (option.Value is not string key || key != "default") continue;
            option.IconGeometry = SceneCardItem.SceneIconFor(value);
            break;
        }
    }

    /// <summary>给下拉项补上米家预设图标（和卡片预览共用同一份内存缓存，取不到就仍只有文字）。</summary>
    private static async Task LoadSceneIconOptionAsync(OptionItem item, string url)
    {
        var bitmap = await ScenePresetIconCache.LoadAsync(url);
        if (bitmap is not null) item.Icon = bitmap;
    }

    /// <summary>执行顺序列表是否展开（标题行点击可折叠，长自动化面板不用一直滚）。</summary>
    [ObservableProperty] private bool _isSceneOrderExpanded = true;

    [RelayCommand]
    private void ToggleSceneOrder() => IsSceneOrderExpanded = !IsSceneOrderExpanded;

    // ===== 触发条件编辑（按设备 MIoT 规格选择，写回 scene_trigger） =====

    /// <summary>已生效的触发条件列表（定时 / 手动类只读）。</summary>
    public ObservableCollection<SceneTriggerRow> SceneTriggerRows { get; } = new();

    // ===== 状态条件（scene_condition）：触发那一刻判断一次，成立才走「执行」，不成立走「否则」 =====

    /// <summary>已生效的状态条件列表（可增删；添加时复用触发条件编辑器，只允许「属性 = 值」）。</summary>
    public ObservableCollection<SceneTriggerRow> SceneConditionRows { get; } = new();

    [ObservableProperty] private string _sceneConditionCount = "";
    [ObservableProperty] private bool _canEditCondition;

    /// <summary>条件组是「全部满足」还是「任一满足」：绑到「且 / 或」切换。</summary>
    [ObservableProperty] private bool _conditionMatchAll = true;

    partial void OnConditionMatchAllChanged(bool value)
    {
        if (_editingScene?.Raw?["scene_condition"] is JsonObject group)
            group["express"] = value ? 0 : 1;
        OnPropertyChanged(nameof(ConditionMatchText));
    }

    public string ConditionMatchText => ConditionMatchAll ? "且" : "或";

    // ===== 否则分支（scene_else_action）：条件不成立时执行 =====

    /// <summary>「否则」分支的动作列表（只读展示 + 删除；改值请删掉重加）。</summary>
    public ObservableCollection<SceneEditActionRow> SceneElseRows { get; } = new();

    [ObservableProperty] private string _sceneElseCount = "";
    [ObservableProperty] private bool _hasElseBranch;

    /// <summary>这条自动化有没有「否则」分支：没有时保存也不会写 scene_else_action。</summary>
    partial void OnHasElseBranchChanged(bool value) => OnPropertyChanged(nameof(ElseBranchHint));

    public string ElseBranchHint => HasElseBranch ? "需新版米家 App 才显示" : "不加则不执行";

    [ObservableProperty] private bool _isTriggerEditorOpen;
    [ObservableProperty] private string _triggerEditorTitle = "添加触发条件";
    [ObservableProperty] private bool _triggerEditorBusy;
    [ObservableProperty] private string _triggerCount = "";
    [ObservableProperty] private bool _canEditTrigger;

    /// <summary>状态条件（scene_condition）本应用仍只读，摊成一句话给人看。</summary>
    [ObservableProperty] private string _sceneStateConditionText = "";
    public bool HasStateCondition => !string.IsNullOrEmpty(SceneStateConditionText);
    partial void OnSceneStateConditionTextChanged(string value) => OnPropertyChanged(nameof(HasStateCondition));

    /// <summary>第一级：可选设备。</summary>
    public ObservableCollection<OptionItem> TriggerDeviceOptions { get; } = new();
    [ObservableProperty] private object? _selectedTriggerDeviceValue;

    /// <summary>第零级：触发类型（设备触发 / 定时触发）。</summary>
    public ObservableCollection<OptionItem> TriggerKindOptions { get; } = new();
    [ObservableProperty] private object? _selectedTriggerKindValue;

    /// <summary>当前选的是不是定时触发（弹窗里两套表单按它切换）。</summary>
    public bool IsTimerTriggerKind =>
        string.Equals(SelectedTriggerKindValue?.ToString(), "timer", StringComparison.Ordinal);

    partial void OnSelectedTriggerKindValueChanged(object? value)
    {
        OnPropertyChanged(nameof(IsTimerTriggerKind));
        if (_fillingTrigger) return;

        if (IsTimerTriggerKind)
        {
            UpdateTriggerPreview();
            return;
        }

        // 切回设备触发：设备与条件清单可能还没载过（编辑定时条目进来又切回设备）
        if (_triggerDevice == null)
        {
            var did = SelectedTriggerDeviceValue?.ToString()
                      ?? TriggerDeviceOptions.FirstOrDefault()?.Value?.ToString() ?? "";
            if (did.Length == 0) return;

            _fillingTrigger = true;
            SelectedTriggerDeviceValue = did;
            _fillingTrigger = false;
            _ = LoadTriggerConditionsAsync(did, null);
        }
        else
        {
            UpdateTriggerPreview();
        }
    }

    /// <summary>定时触发的时刻（TimePicker 双向绑定）。</summary>
    [ObservableProperty] private TimeSpan? _timerTime = new TimeSpan(8, 0, 0);

    /// <summary>定时触发的重复：0=每天 8=工作日 9=周末 1–7=单个星期几（见 SceneTriggerCatalog）。</summary>
    public ObservableCollection<OptionItem> TimerRepeatOptions { get; } = new();
    [ObservableProperty] private object? _selectedTimerRepeatValue;

    partial void OnTimerTimeChanged(TimeSpan? value)
    {
        if (!_fillingTrigger && IsTimerTriggerKind) UpdateTriggerPreview();
    }

    partial void OnSelectedTimerRepeatValueChanged(object? value)
    {
        if (!_fillingTrigger && IsTimerTriggerKind) UpdateTriggerPreview();
    }

    private int TimerDow =>
        SelectedTimerRepeatValue is { } v && int.TryParse(v.ToString(), out var d) ? d : 0;

    /// <summary>① 设备行上显示的名字（弹窗选完设备后只看得见这一行，名字得常显）。</summary>
    [ObservableProperty] private string _triggerDeviceLabel = "选择设备";

    /// <summary>「选择设备」弹窗的数据源：与 ① 行的候选同源（有 did 的都算）。</summary>
    public IReadOnlyList<MijiaDevice> TriggerDeviceCandidates =>
        _allDevices.Where(d => !string.IsNullOrEmpty(d.Did)).ToList();

    /// <summary>第二级：该设备可用的条件（事件 + 属性）。</summary>
    public ObservableCollection<OptionItem> TriggerConditionOptions { get; } = new();
    [ObservableProperty] private object? _selectedTriggerConditionKey;

    /// <summary>第三级：事件出参 / 属性取值的筛选片。</summary>
    public ObservableCollection<TriggerArgGroup> TriggerArgGroups { get; } = new();
    [ObservableProperty] private bool _hasTriggerArgs;

    /// <summary>第三级标题：事件是「可选的筛选」，属性是「必选的取值」。</summary>
    [ObservableProperty] private string _triggerArgSectionTitle = "④ 筛选（可不选＝任意）";

    [ObservableProperty] private string _triggerPreview = "";

    /// <summary>正在编辑第几条（-1 = 新增）。</summary>
    private int _editingTriggerIndex = -1;

    /// <summary>这次打开条件编辑器是在编「状态条件」而不是「触发条件」：决定写进哪个数组、标题怎么写。</summary>
    private bool _conditionEditing;

    /// <summary>弹窗副标题：两种用途说法不同，别让用户以为自己在改触发。</summary>
    public string TriggerEditorSubtitle => _conditionEditing
        ? "触发时判断一次，不成立走否则"
        : "按设备 MIoT 规格生成；定时按整点分钟任意设";

    /// <summary>状态条件没有「触发类型」可选，这一步整块藏掉。</summary>
    public bool TriggerKindStepVisible => !_conditionEditing;

    public string TriggerDeviceStepLabel => _conditionEditing ? "① 设备" : "② 设备";

    public string TriggerConditionStepLabel => _conditionEditing ? "② 状态" : "③ 条件";

    public string TriggerEditorFooterHint => _conditionEditing
        ? "不填即不判断"
        : "手动 / 语音触发仍在米家 App 里改";

    private MijiaDevice? _triggerDevice;
    private List<TriggerOption> _triggerOptions = new();

    /// <summary>程序内回填时不要触发「换设备 → 重拉条件」这类联动，避免把刚填好的状态清掉。</summary>
    private bool _fillingTrigger;

    partial void OnSelectedTriggerDeviceValueChanged(object? value)
    {
        var did = value?.ToString() ?? "";
        TriggerDeviceLabel = TriggerDeviceOptions
            .FirstOrDefault(o => string.Equals(o.Value?.ToString(), did, StringComparison.Ordinal))?.Label
            ?? "选择设备";

        if (_fillingTrigger) return;
        _ = LoadTriggerConditionsAsync(did, null);
    }

    partial void OnSelectedTriggerConditionKeyChanged(object? value)
    {
        if (_fillingTrigger) return;
        BuildTriggerArgs(value?.ToString() ?? "", null);
    }

    /// <summary>打开编辑器：index = -1 新增，否则载入该条已有条件。</summary>
    [RelayCommand]
    private Task AddTrigger()
    {
        _conditionEditing = false;
        return BeginTriggerEditAsync(-1);
    }

    [RelayCommand]
    private Task EditTrigger(SceneTriggerRow? row) =>
        row is { Editable: true } ? BeginTriggerEditAsync(row.Index) : Task.CompletedTask;

    // ===== 状态条件：同一套编辑器，只允许「设备属性 = 值」 =====

    [RelayCommand]
    private Task AddCondition()
    {
        _conditionEditing = true;
        return BeginTriggerEditAsync(-1);
    }

    [RelayCommand]
    private Task EditCondition(SceneTriggerRow? row)
    {
        if (row is not { Editable: true }) return Task.CompletedTask;
        _conditionEditing = true;
        return BeginTriggerEditAsync(row.Index);
    }

    [RelayCommand]
    private async Task RemoveCondition(SceneTriggerRow? row)
    {
        if (row == null) return;
        var arr = ConditionArray(create: false);
        if (arr == null || row.Index < 0 || row.Index >= arr.Count) return;
        arr.RemoveAt(row.Index);
        if (IsTriggerEditorOpen) { IsTriggerEditorOpen = false; _editingTriggerIndex = -1; }
        await RefreshConditionRowsAsync();
    }

    [RelayCommand]
    private void ToggleConditionMatch() => ConditionMatchAll = !ConditionMatchAll;

    /// <summary>
    /// 编辑器可以展示时请求宿主弹出窗口（由视图订阅后 ShowDialog）。
    /// 视图模型不直接引用窗口类型，弹窗逻辑只落在 View 侧。
    /// </summary>
    public event EventHandler? TriggerEditorOpened;

    private async Task BeginTriggerEditAsync(int index)
    {
        try
        {
            await BeginTriggerEditCoreAsync(index);
        }
        catch (Exception ex)
        {
            // 命令里的异常不会崩进程，只会让「添加条件」看起来毫无反应——必须让它可见
            Log($"打开触发条件编辑器失败：{ex.Message}");
            IsTriggerEditorOpen = false;
        }
    }

    private async Task BeginTriggerEditCoreAsync(int index)
    {
        if (_client == null) { Log("添加条件：客户端还没就绪，先等设备列表加载完"); return; }
        if (_editingScene?.Raw == null) { Log("添加条件：当前没有可编辑的场景报文"); return; }

        _editingTriggerIndex = index;
        TriggerEditorTitle = _conditionEditing
            ? (index >= 0 ? "修改状态条件" : "添加状态条件")
            : (index >= 0 ? "修改触发条件" : "添加触发条件");
        TriggerArgGroups.Clear();
        HasTriggerArgs = false;
        TriggerPreview = "";
        OnPropertyChanged(nameof(TriggerEditorSubtitle));
        OnPropertyChanged(nameof(TriggerKindStepVisible));
        OnPropertyChanged(nameof(TriggerDeviceStepLabel));
        OnPropertyChanged(nameof(TriggerConditionStepLabel));
        OnPropertyChanged(nameof(TriggerEditorFooterHint));

        // 第零级：触发类型；第一级：可做触发的设备（有规格、且不是纯虚拟组）
        // 状态条件只能是「某设备当前是什么状态」，定时 / 手动没有意义，条件模式下不列
        TriggerKindOptions.Clear();
        TriggerKindOptions.Add(new OptionItem { Label = "设备触发", Value = "device" });
        if (!_conditionEditing)
            TriggerKindOptions.Add(new OptionItem { Label = "定时", Value = "timer" });
        if (TimerRepeatOptions.Count == 0)
        {
            TimerRepeatOptions.Add(new OptionItem { Label = "每天", Value = SceneTriggerCatalog.DowEveryDay });
            TimerRepeatOptions.Add(new OptionItem { Label = "工作日（周一至周五）", Value = SceneTriggerCatalog.DowWorkday });
            TimerRepeatOptions.Add(new OptionItem { Label = "周末", Value = SceneTriggerCatalog.DowWeekend });
            for (var d = 1; d <= 7; d++)
                TimerRepeatOptions.Add(new OptionItem { Label = SceneTriggerCatalog.WeekDayName(d), Value = d });
        }

        TriggerDeviceOptions.Clear();
        foreach (var d in _allDevices.Where(d => !string.IsNullOrEmpty(d.Did)))
        {
            TriggerDeviceOptions.Add(new OptionItem
            {
                Label = d.Name,
                Value = d.Did,
                Meta = string.IsNullOrEmpty(d.RoomName) ? null : d.RoomName,
                Device = d
            });
        }

        JsonObject? node = null;
        if (index >= 0)
        {
            // 状态条件走 conditions 数组：之前统一读 triggers，导致点条件却载入了触发那条（单击）
            var arr = _conditionEditing ? ConditionArray(create: false) : TriggerArray(create: false);
            if (arr != null && index < arr.Count && arr[index] is JsonObject exist) node = exist;
        }

        // 定时触发：不挑设备，直接回填时间与重复
        if (node != null && string.Equals(node["src"]?.ToString(), "timer", StringComparison.Ordinal))
        {
            var (hour, minute, dow) = SceneTriggerCatalog.ParseTimerNode(node);
            _triggerDevice = null;
            _fillingTrigger = true;
            SelectedTriggerKindValue = "timer";
            TimerTime = new TimeSpan(hour, minute, 0);
            SelectedTimerRepeatValue = dow;
            _fillingTrigger = false;

            UpdateTriggerPreview();
            IsTriggerEditorOpen = true;
            TriggerEditorOpened?.Invoke(this, EventArgs.Empty);
            return;
        }

        _fillingTrigger = true;
        SelectedTriggerKindValue = "device";
        _fillingTrigger = false;

        var did = node?["extra_json"]?["did"]?.ToString() ?? "";
        var target = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did))
                     ?? _allDevices.FirstOrDefault(d => d.Did == TriggerDeviceOptions.FirstOrDefault()?.Value?.ToString());

        _fillingTrigger = true;
        SelectedTriggerDeviceValue = target?.Did;
        _fillingTrigger = false;

        if (target == null)
        {
            Log("没有可用于触发条件的设备");
            IsTriggerEditorOpen = false;
            return;
        }

        // 先开窗（标题、设备清单已就绪），条件清单在窗内异步补齐
        IsTriggerEditorOpen = true;
        TriggerEditorOpened?.Invoke(this, EventArgs.Empty);

        await LoadTriggerConditionsAsync(target.Did, node);
    }

    /// <summary>拉某台设备的条件清单；<paramref name="existing"/> 非空时回填原值。</summary>
    private async Task LoadTriggerConditionsAsync(string did, JsonObject? existing)
    {
        if (_client == null) return;

        _triggerDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
        _triggerOptions = new List<TriggerOption>();
        TriggerConditionOptions.Clear();
        TriggerArgGroups.Clear();
        HasTriggerArgs = false;

        if (_triggerDevice == null) return;

        TriggerEditorBusy = true;
        try
        {
            _triggerOptions = await SceneTriggerCatalog.BuildOptionsAsync(_client, _triggerDevice);
        }
        catch (Exception ex)
        {
            Log($"读取设备能力失败：{ex.Message}");
        }
        finally
        {
            TriggerEditorBusy = false;
        }

        // 状态条件只认「属性 = 值」：事件是瞬时上报，做不了条件，直接不列
        foreach (var o in _triggerOptions.Where(o => !_conditionEditing || o.Axis == TriggerAxis.Property))
        {
            TriggerConditionOptions.Add(new OptionItem
            {
                Label = o.Title,
                Value = o.Key,
                Meta = o.SubTitle.Split('·')[0].Trim()
            });
        }

        var key = existing?["key"]?.ToString()
                  ?? (TriggerConditionOptions.Count > 0 ? TriggerConditionOptions[0].Value?.ToString() : null);

        _fillingTrigger = true;
        SelectedTriggerConditionKey = key;
        _fillingTrigger = false;

        BuildTriggerArgs(key ?? "", existing);
    }

    /// <summary>按条件生成第三级：事件出参的筛选片（默认收起），或属性的取值片（必选，直接展开）。</summary>
    private void BuildTriggerArgs(string key, JsonObject? existing)
    {
        TriggerArgGroups.Clear();
        HasTriggerArgs = false;
        TriggerPreview = "";

        var option = _triggerOptions.FirstOrDefault(o => o.Key == key);
        if (option == null) { UpdateTriggerPreview(); return; }

        TriggerArgSectionTitle = option.Axis == TriggerAxis.Property
            ? (_conditionEditing ? "③ 取值" : "④ 取值")
            : "④ 筛选（可不选＝任意）";

        // 事件：每个出参一行，收起态显示「参数名 · 当前值」
        foreach (var arg in option.Args)
            TriggerArgGroups.Add(TriggerArgGroup.Create(arg, ReadArgValue(existing, option, arg.Piid)));

        // 属性：只有一个取值组，而且必须选，直接展开
        if (option.Axis == TriggerAxis.Property && option.Prop is { } p)
        {
            // 名称用 option.Title：多开开关的几路都叫「开关」，标题里已带上键名
            var spec = p.IsBool
                ? new TriggerArgSpec { Piid = p.Piid, Name = $"{option.Title}为", IsBool = true }
                : new TriggerArgSpec { Piid = p.Piid, Name = $"{option.Title}为", Options = p.Options };
            var group = TriggerArgGroup.Create(spec, ReadPropValue(existing, p));
            group.IsExpanded = true;
            TriggerArgGroups.Add(group);
        }

        HasTriggerArgs = TriggerArgGroups.Count > 0;
        UpdateTriggerPreview();
    }

    private static object? ReadPropValue(JsonObject? existing, SpecPropertyDef p)
    {
        var v = existing?["value_json"];
        if (v is not JsonValue jv) return null;
        if (p.IsBool && jv.TryGetValue<bool>(out var b)) return b;
        if (jv.TryGetValue<int>(out var i)) return i;
        return null;
    }

    /// <summary>编辑已有事件条件：把 sub_props.attr 里的值按 piid 找回来。</summary>
    private static object? ReadArgValue(JsonObject? existing, TriggerOption option, int piid)
    {
        if (existing?["value_json"]?["sub_props"]?["attr"] is not JsonArray attrs) return null;
        foreach (var a in attrs.OfType<JsonObject>())
        {
            var k = a["key"]?.ToString() ?? "";
            var seg = k.Split('.');
            if (seg.Length < 4) continue;
            if (!int.TryParse(seg[^1], out var p2) || p2 != piid) continue;
            if (a["value"] is JsonValue v)
            {
                if (v.TryGetValue<bool>(out var b)) return b;
                if (v.TryGetValue<int>(out var i)) return i;
            }
        }
        return null;
    }

    private void UpdateTriggerPreview()
    {
        if (IsTimerTriggerKind)
        {
            var t = TimerTime ?? new TimeSpan(8, 0, 0);
            TriggerPreview = $"{SceneTriggerCatalog.DowLabelOf(TimerDow)} {t.Hours:00}:{t.Minutes:00} 触发";
            return;
        }

        var key = SelectedTriggerConditionKey?.ToString() ?? "";
        var option = _triggerOptions.FirstOrDefault(o => o.Key == key);
        if (option == null || _triggerDevice == null) { TriggerPreview = ""; return; }

        if (option.Axis == TriggerAxis.Event)
        {
            var filters = TriggerArgGroups.Where(g => g.Value != null).Select(g => g.Summary).ToList();
            var tail = filters.Count == 0 ? "任意上报" : string.Join(" · ", filters);
            TriggerPreview = $"当「{_triggerDevice.Name}」上报 {option.Title}（{tail}）时触发";
        }
        else
        {
            var text = TriggerArgGroups.FirstOrDefault()?.Summary ?? "任意";
            TriggerPreview = _conditionEditing
                ? $"如果「{_triggerDevice.Name}」的 {option.Title} 是 {text}（触发时判断一次）"
                : $"当「{_triggerDevice.Name}」的 {option.Title} 变为 {text} 时触发";
        }
    }

    [RelayCommand]
    private void CancelTriggerEditor()
    {
        IsTriggerEditorOpen = false;
        _editingTriggerIndex = -1;
        TriggerArgGroups.Clear();
        HasTriggerArgs = false;
        _fillingTrigger = true;
        SelectedTriggerKindValue = "device";
        _fillingTrigger = false;
    }

    /// <summary>确认：写法与触发条件同构，只是落到 scene_condition.conditions（状态条件）或 scene_trigger.triggers。</summary>
    [RelayCommand]
    private async Task ConfirmTrigger()
    {
        if (_editingScene?.Raw == null) return;

        var arr = _conditionEditing ? ConditionArray(create: true) : TriggerArray(create: true);
        if (arr == null) return;

        // 替换已有条件时保持它的排序位；新增才排到末尾
        var order = _editingTriggerIndex >= 0 && _editingTriggerIndex < arr.Count
            ? _editingTriggerIndex + 1
            : arr.Count + 1;

        JsonObject node;
        if (IsTimerTriggerKind && !_conditionEditing)
        {
            var t = TimerTime ?? new TimeSpan(8, 0, 0);
            node = SceneTriggerCatalog.BuildTimerNode(t.Hours, t.Minutes, TimerDow, order);
        }
        else
        {
            if (_triggerDevice == null) { Log("请先选择触发设备"); return; }

            var key = SelectedTriggerConditionKey?.ToString() ?? "";
            var option = _triggerOptions.FirstOrDefault(o => o.Key == key);
            if (option == null) { Log("请先选择触发条件"); return; }

            // 优先用米家官方场景卡片里的真实 sc_id / 协议号；拿不到卡片再退回规格合成
            SceneTriggerCard? card = null;
            try
            {
                if (_client is not null)
                {
                    var cards = await SceneCardCatalog.TryGetAsync(_client, _triggerDevice, _editingScene.HomeId);
                    card = _conditionEditing
                        ? cards?.ConditionsFor(option.Key).Where(c => c.Operator is null)
                            .Select(SceneCardSet.ToTriggerCard).FirstOrDefault()
                        : cards?.FindTrigger(option.Key);
                }
            }
            catch { }

            node = SceneTriggerCatalog.BuildNode(
                _triggerDevice, option, TriggerArgGroups.ToList(), order, card);
        }

        if (_editingTriggerIndex >= 0 && _editingTriggerIndex < arr.Count)
            arr[_editingTriggerIndex] = node;
        else
            arr.Add(node);

        IsTriggerEditorOpen = false;
        _editingTriggerIndex = -1;
        if (_conditionEditing)
        {
            await RefreshConditionRowsAsync();
            // 有状态条件就说明这条自动化用到了 if/else 语义：顺手补一个空的「否则」容器，
            // 让界面能给出「还可以加否则」的入口（真正写报文仍等用户加动作）
            EnsureConditionContainer();
        }
        else
        {
            await RefreshTriggerRowsAsync();
        }
    }

    /// <summary>条件模式下的数组；没有条件节点时按需建出 {express, conditions}。</summary>
    private JsonArray? ConditionArray(bool create)
    {
        if (_editingScene?.Raw == null) return null;
        if (_editingScene.Raw["scene_condition"] is JsonObject group && group["conditions"] is JsonArray arr)
            return arr;
        if (!create) return null;

        var fresh = new JsonObject
        {
            ["express"] = ConditionMatchAll ? 0 : 1,
            ["conditions"] = new JsonArray()
        };
        _editingScene.Raw["scene_condition"] = fresh;
        return (JsonArray)fresh["conditions"]!;
    }

    /// <summary>条件组补齐 express（且/或）；条件为空时不动报文，避免给纯「触发→执行」的自动化塞空条件。</summary>
    private void EnsureConditionContainer()
    {
        if (_editingScene?.Raw?["scene_condition"] is JsonObject group)
            group["express"] = ConditionMatchAll ? 0 : 1;
    }

    /// <summary>重建状态条件列表（编辑、删除后调用）。</summary>
    private async Task RefreshConditionRowsAsync()
    {
        SceneConditionRows.Clear();
        var arr = ConditionArray(create: false);

        if (arr != null)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject node) continue;
                var name = node["name"]?.ToString() ?? "";
                var did = SceneTriggerCatalog.Sub(node["extra_json"], "did")?.ToString() ?? "";
                var dev = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
                var deviceName = dev?.Name
                                 ?? SceneTriggerCatalog.Sub(node["extra_json"], "device_name")?.ToString()
                                 ?? "设备";

// 云端没给条件名时按规格描述兜底（描述失败只退化成「状态条件」，不让整页崩）
                string desc;
                try
                {
                    desc = await SceneTriggerCatalog.DescribeAsync(_client, dev, node);
                }
                catch (Exception ex)
                {
                    desc = "";
                    Log($"状态条件描述失败：{ex.Message}");
                }
                var condition = !string.IsNullOrWhiteSpace(name)
                    ? name
                    : !string.IsNullOrWhiteSpace(desc) ? desc : "状态条件";

                SceneConditionRows.Add(new SceneTriggerRow
                {
                    Index = i,
                    Title = $"{deviceName} · {condition}",
                    Subtitle = "触发时判断一次",
                    KindLabel = "状态",
                    Editable = CanEditCondition,
                    Node = node
                });
            }
        }

        SceneConditionCount = SceneConditionRows.Count == 0 ? "" : $"{SceneConditionRows.Count} 条";
        // 线上语义（与米家 App 当前写法一致）：0 = 全部满足（且），1 = 任一满足（或）；2 是本应用旧写法，按「或」兼容读
        var existExpress = (int?)(_editingScene?.Raw?["scene_condition"]?["express"]);
        ConditionMatchAll = existExpress is not (1 or 2);
        OnPropertyChanged(nameof(ConditionMatchText));
        OnPropertyChanged(nameof(HasConditionRows));
    }

    public bool HasConditionRows => SceneConditionRows.Count > 0;

    /// <summary>取（必要时创建）「否则」分支的动作数组；没有就返回 null（保存时不写这条字段）。</summary>
    private JsonArray? ElseActionArray(bool create)
    {
        if (_editingScene?.Raw == null) return null;
        if (_editingScene.Raw["scene_else_action"] is JsonObject group && group["actions"] is JsonArray arr)
            return arr;
        if (!create) return null;

        var fresh = new JsonObject
        {
            ["mode"] = 1,
            ["actions"] = new JsonArray()
        };
        _editingScene.Raw["scene_else_action"] = fresh;
        return (JsonArray)fresh["actions"]!;
    }

    /// <summary>重建「否则」列表：卡片上的取值控件与「执行顺序」同一套，改动就地写回报文。</summary>
    private async Task RefreshElseRowsAsync()
    {
        SceneElseRows.Clear();
        var arr = ElseActionArray(create: false);

        if (arr != null)
        {
            var scene = _editingScene;
            var sceneOptions = _scenes
                .Where(s => !s.IsAutomation && !string.IsNullOrEmpty(s.SceneId))
                .Select(s => (OptionItem)new OptionItem { Label = s.Name, Value = s.SceneId! })
                .ToList();

            foreach (var action in arr.OfType<JsonObject>())
            {
                var row = await BuildSceneEditRowAsync(action, sceneOptions);
                row.Device = ResolveRowDevice(row);
                await AttachRowPropertySwitcherAsync(row);
                row.MarkReady();
                SceneElseRows.Add(row);
            }
        }

        HasElseBranch = SceneElseRows.Count > 0
                        || _editingScene?.Raw?["scene_else_action"] is JsonObject;
        SceneElseCount = SceneElseRows.Count == 0 ? "" : $"{SceneElseRows.Count} 项";
        OnPropertyChanged(nameof(ElseBranchHint));
    }

    [RelayCommand]
    private async Task RemoveElseAction(SceneEditActionRow? row)
    {
        if (row?.Action is not { } node) return;
        var arr = ElseActionArray(create: false);
        if (arr == null) return;
        arr.Remove(node);

        // 删空就把整条「否则」字段撤掉，别给云端留一个空分支
        if (arr.Count == 0 && _editingScene?.Raw != null)
            _editingScene.Raw["scene_else_action"] = null;

        await RefreshElseRowsAsync();
    }

    [RelayCommand]
    private async Task RemoveTrigger(SceneTriggerRow? row)
    {
        if (row == null) return;
        var arr = TriggerArray(create: false);
        if (arr == null || row.Index < 0 || row.Index >= arr.Count) return;
        arr.RemoveAt(row.Index);
        if (IsTriggerEditorOpen) { IsTriggerEditorOpen = false; _editingTriggerIndex = -1; }
        await RefreshTriggerRowsAsync();
    }

    /// <summary>取（必要时创建）场景的触发源数组。</summary>
    private JsonArray? TriggerArray(bool create)
    {
        if (_editingScene?.Raw == null) return null;
        if (_editingScene.Raw["scene_trigger"] is JsonObject group && group["triggers"] is JsonArray arr)
            return arr;
        if (!create) return null;

        var fresh = new JsonObject
        {
            ["express"] = 1,
            ["triggers"] = new JsonArray()
        };
        _editingScene.Raw["scene_trigger"] = fresh;
        return (JsonArray)fresh["triggers"]!;
    }

    /// <summary>重建触发条件列表与卡片摘要（保存前都只改内存里的原始报文）。</summary>
    private async Task RefreshTriggerRowsAsync()
    {
        SceneTriggerRows.Clear();
        var arr = TriggerArray(create: false);

        if (arr != null)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject node) continue;
                var src = node["src"]?.ToString() ?? "";
                var name = node["name"]?.ToString() ?? "";
                var extra = node["extra_json"];
                var did = SceneTriggerCatalog.Sub(extra, "did")?.ToString() ?? "";

                if (src == "device")
                {
                    var dev = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
                    var key = node["key"]?.ToString() ?? "";
                    // 云端个别触发源结构不规范（value_json 是字符串等），
                    // 描述失败只让这一行退化成 key，绝不让整条编辑面板崩掉
                    string desc;
                    try
                    {
                        desc = await SceneTriggerCatalog.DescribeAsync(_client, dev, node);
                    }
                    catch (Exception ex)
                    {
                        desc = key;
                        Log($"触发条件描述失败：{ex.Message}");
                    }
                    var deviceName = dev?.Name
                                     ?? SceneTriggerCatalog.Sub(extra, "device_name")?.ToString()
                                     ?? "设备";
                    var condition = string.IsNullOrWhiteSpace(name) ? desc : name;
                    // 设备名与条件进大标题；副标题只留取值细节，和标题重复时整行收起
                    var subtitle = string.IsNullOrWhiteSpace(name)
                                   || string.Equals(name, desc, StringComparison.Ordinal)
                        ? ""
                        : desc;
                    SceneTriggerRows.Add(new SceneTriggerRow
                    {
                        Index = i,
                        Title = $"{deviceName} · {condition}",
                        Subtitle = subtitle,
                        KindLabel = key.StartsWith("event.", StringComparison.Ordinal) ? "事件" : "状态",
                        Editable = CanEditTrigger,
                        Node = node
                    });
                }
                else if (src == "timer")
                {
                    var cron = node["value_json"]?.ToString();
                    var desc = SceneTriggerCatalog.DescribeTimerCron(cron);
                    SceneTriggerRows.Add(new SceneTriggerRow
                    {
                        Index = i,
                        Title = string.IsNullOrWhiteSpace(name) ? desc : name,
                        Subtitle = desc,
                        KindLabel = "定时",
                        Editable = CanEditTrigger,
                        Node = node
                    });
                }
                else
                {
                    SceneTriggerRows.Add(new SceneTriggerRow
                    {
                        Index = i,
                        Title = string.IsNullOrWhiteSpace(name) ? "手动触发" : name,
                        Subtitle = "手动 / 语音触发，本应用不改",
                        KindLabel = "手动",
                        Editable = false,
                        Node = node
                    });
                }
            }
        }

        TriggerCount = SceneTriggerRows.Count == 0 ? "" : $"{SceneTriggerRows.Count} 条";

        SceneEditTrigger = SceneTriggerRows.Count == 0
            ? (_editingScene?.IsAutomation == true ? "还没有触发条件" : "手动触发")
            : string.Join("，", SceneTriggerRows.Take(2).Select(r => r.Title))
              + (SceneTriggerRows.Count > 2 ? $" 等 {SceneTriggerRows.Count} 个条件" : "");
    }

    /// <summary>面板底部的补充说明（没有可编辑动作、或部分动作被跳过）。</summary>
    public bool HasSceneEditNote => !string.IsNullOrEmpty(SceneEditNote);

    partial void OnSceneEditNoteChanged(string value) => OnPropertyChanged(nameof(HasSceneEditNote));

    private MijiaScene? _editingScene;

    /// <summary>打开面板时的原始报文快照：取消编辑时回滚，避免未保存的改动残留在内存里。</summary>
    private JsonObject? _editingSceneBackup;

    /// <summary>新建模式：面板来自「新建场景 / 新建自动化」，保存即创建，不显示删除与「以此新建」。</summary>
    [ObservableProperty] private bool _isSceneNew;

    /// <summary>编辑面板内的可见报错：云端拒绝 / 校验不通过时直接显示在面板底部，别让它只躺在日志面板里。</summary>
    [ObservableProperty] private string _sceneEditError = "";
    public bool HasSceneEditError => !string.IsNullOrEmpty(SceneEditError);
    partial void OnSceneEditErrorChanged(string value) => OnPropertyChanged(nameof(HasSceneEditError));

    // 生效时段（timewindow）：AI 写出来的自动化常带这个，面板里必须看得见，否则用户不知道它只在某段时间生效
    [ObservableProperty] private string _sceneTimeWindowText = "全天不限";
    [ObservableProperty] private bool _hasSceneTimeWindow;

    private void UpdateSceneTimeWindowUi()
    {
        var tw = _editingScene?.Raw?["timewindow"] as JsonObject;
        var text = SceneTriggerCatalog.DescribeTimeWindow(tw);
        HasSceneTimeWindow = !string.IsNullOrEmpty(text);
        SceneTimeWindowText = HasSceneTimeWindow ? text : "全天不限";
    }

    [RelayCommand]
    private void ClearSceneTimeWindow()
    {
        if (_editingScene?.Raw == null) return;
        var oldTw = _editingScene.Raw["timewindow"] as JsonObject;
        var tz = oldTw?["time_zone"]?.ToString();
        if (string.IsNullOrWhiteSpace(tz)) tz = "Asia/Shanghai";
        _editingScene.Raw["timewindow"] = new JsonObject
        {
            ["from"] = "0 0 0 * * * *",
            ["to"] = "0 0 0 * * * *",
            ["filter"] = "",
            ["extra"] = "",
            ["time_zone"] = tz
        };
        UpdateSceneTimeWindowUi();
    }

    public bool IsSceneEditMode => !IsSceneNew;

    /// <summary>面板底部「退回上一版」：本地留过旧报文才显示；新建的对象没有上一版。</summary>
    public bool SceneEditCanUndo => IsSceneEditMode
        && _editingScene is { } scene
        && SceneVersionStore.Has(scene.HomeId, scene.SceneId);

    /// <summary>当前编辑的是不是自动化：手动场景没有触发条件，整块卡片不显示。</summary>
    public bool IsAutomationEditor => _editingScene?.IsAutomation == true;

    /// <summary>名称框占位文案：场景 / 自动化分开写，别让手工场景被叫成自动化。</summary>
    public string SceneEditNameWatermark =>
        IsAutomationEditor ? "给这条自动化起个名字" : "给这个场景起个名字";

    /// <summary>启停说明：自动化是「不再触发」，手动场景是「不会被执行」。</summary>
    public string SceneEditEnableHint =>
        IsAutomationEditor ? "关闭后云端不再触发这条自动化" : "关闭后在智能页不会执行这个场景";

    public string SceneEditTitle => IsSceneNew
        ? (_editingScene?.IsAutomation == true ? "新建自动化" : "新建场景")
        : (_editingScene is { IsAutomation: false } ? "编辑场景" : "编辑自动化");

    public string SceneEditSubtitle => IsSceneNew
        ? (IsAutomationEditor
            ? $"填写名称与触发条件，保存后新建到{SceneEditHomePhrase}"
            : $"填写名称并添加动作，保存后新建到{SceneEditHomePhrase}")
        : "改动直接写入米家云端，手机 App 会同步";

    /// <summary>新建对象落在哪个家庭：写进副标题，切过家之后一眼能看出这条会建到哪。</summary>
    private string SceneEditHomePhrase
    {
        get
        {
            var id = _editingScene?.HomeId ?? "";
            var name = id.Length > 0 ? _client?.FindHome(id)?.Name : null;
            return string.IsNullOrWhiteSpace(name) ? "米家云端" : $"「{name.Trim()}」";
        }
    }

    /// <summary>底部主按钮文案：新建时叫「创建」，编辑时叫「保存」。</summary>
    public string SaveSceneButtonText => IsSceneNew ? "创建" : "保存";

    partial void OnIsSceneNewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSceneEditMode));
        OnPropertyChanged(nameof(SceneEditTitle));
        OnPropertyChanged(nameof(SceneEditSubtitle));
        OnPropertyChanged(nameof(SaveSceneButtonText));
        OnPropertyChanged(nameof(SceneEditCanChangeIcon));
        OnPropertyChanged(nameof(SceneEditIconTip));
    }

    /// <summary>打开编辑面板：把整条场景拆成「名称 / 启停 / 触发 / 可改动作」。</summary>
    [RelayCommand]
    private async Task OpenSceneEditorAsync(SceneCardItem? item)
    {
        if (_client == null || item == null) return;

        var scene = item.Scene;
        if (scene.Raw == null)
        {
            Log("这条场景缺少原始报文，先点「刷新」再编辑");
            return;
        }

        // 宿主按入口分：主界面抽屉里点 → 还在主窗口内做浮层；桌面分区的设备弹窗是独立置顶窗，
        // 从它进来就单独弹一个场景详情窗，不把主程序窗口唤到前面（点一下详情不该被拽回主界面）。
        IsSceneEditorInline = !IsDevicePanelOpen;
        if (!IsSceneEditorInline) SceneEditorHost.Open(this);

        // 打开详情面板是异步命令，异常没人接就是进程级未处理异常（已踩过：云端某个触发源
        // value_json 不是对象，DescribeAsync 直接抛 InvalidOperationException → 整个应用闪退）。
        // 这里兜一层：面板关掉、原因写进日志，不把应用带走。
        try
        {
            await OpenSceneEditorCoreAsync(scene, isNew: false);
        }
        catch (Exception ex)
        {
            IsSceneEditorOpen = false;
            Log($"打开场景详情失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>新建：按当前分段造一条空白场景 / 自动化，直接进同一个编辑面板。</summary>
    [RelayCommand]
    private async Task NewSceneAsync(string? kind)
    {
        if (_client == null) { Log("还没登录，先扫码登录再新建"); return; }

        var automation = kind switch
        {
            "automation" => true,
            "scene" => false,
            _ => SceneTab == 1
        };

        // 先切分段：按钮在 tab 行最右，点哪条就立刻跳到哪一分段（别等拉家庭回来才跳）
        SceneTab = automation ? 1 : 0;

        MijiaHome? home;
        try
        {
            var homes = _client.Homes.Count > 0 ? _client.Homes : await _client.GetHomesAsync();
            // 必须落在用户当前选中的家庭：拿 homes[0] 的话，在「展厅」里挑的动作会被云端
            // 按另一个家的 home_id 拒掉（scene device home_id invalid），切过家必踩。
            home = SelectedHome == null ? null : _client.FindHome(SelectedHome.Id);
            if (home == null)
            {
                home = homes.FirstOrDefault();
                if (home != null)
                    Log($"当前选中的家庭已不在列表里，临时改用「{home.Name}」新建");
            }
        }
        catch (Exception ex)
        {
            Log($"读取家庭失败：{ex.Message}");
            return;
        }

        if (home == null) { Log("没有可用家庭，无法新建"); return; }

        // 保存后刷新列表就能在当前分段看到它
        var scene = SceneDraftFactory.CreateBlank(
            home, automation, automation ? "新的自动化" : "新的场景");
        await OpenSceneEditorCoreAsync(scene, isNew: true);
    }

    /// <summary>编辑面板的公共入口：编辑已有对象与新建空白对象走同一套界面。</summary>
    private async Task OpenSceneEditorCoreAsync(MijiaScene scene, bool isNew)
    {
        _editingScene = scene;
        SceneEditCustomIcon = string.IsNullOrEmpty(scene.SceneId)
            ? null
            : CustomIconStore.Get(CustomIconStore.SceneScope, scene.SceneId);
        OnPropertyChanged(nameof(SceneEditCanChangeIcon));
        OnPropertyChanged(nameof(SceneEditCanUndo));
        OnPropertyChanged(nameof(SceneEditIconTip));
        OnPropertyChanged(nameof(SceneEditIconGeometry));
        // 编辑模式留一份快照，取消时回滚；新建模式对象本就是临时的，不需要快照
        _editingSceneBackup = isNew || scene.Raw == null
            ? null
            : (JsonObject)scene.Raw.DeepClone();

        IsSceneNew = isNew;
        SceneEditError = "";
        SceneEditName = scene.Name;
        SceneEditEnabled = scene.Enable;
        var homeForSettings = _client?.Homes.FirstOrDefault(h => h.Id == scene.HomeId)
                              ?? _client?.Homes.FirstOrDefault();
        LoadManualSettingsIntoEditor(scene, homeForSettings);
        // 标题必须显式通知：IsSceneNew 常常前后两次都是 false（连续编辑同类型对象），
        // 光靠 OnIsSceneNewChanged 不会重算，标题就会停在上一对象上（比如手动场景显示「编辑自动化」）。
        OnPropertyChanged(nameof(SceneEditTitle));
        OnPropertyChanged(nameof(IsAutomationEditor));
        OnPropertyChanged(nameof(HasManualSettings));
        OnPropertyChanged(nameof(SceneEditSubtitle));
        OnPropertyChanged(nameof(SceneEditNameWatermark));
        OnPropertyChanged(nameof(SceneEditEnableHint));
        SceneEditTrigger = string.IsNullOrWhiteSpace(scene.TriggerSummary) ? "手动触发" : scene.TriggerSummary;
        SceneEditCondition = scene.Condition?.Conditions is { Count: > 0 } conds
            ? string.Join("，", conds.Select(c => c.DisplayText))
            : "无";

        // 触发条件：设备类可编辑（按 MIoT 规格选事件 / 属性），定时与手动只读
        CanEditTrigger = scene.IsAutomation;
        CanEditCondition = scene.IsAutomation;
        _conditionEditing = false;
        IsTriggerEditorOpen = false;
        _editingTriggerIndex = -1;
        // 状态条件改成结构化列表（可增删改），不再只摊一句话
        SceneStateConditionText = "";

UpdateSceneTimeWindowUi();
        IsSceneOrderExpanded = true;
        SceneEditRows.Clear();
        SceneEditNote = "";
        SceneEditActionCount = "";
        IsActionEditorOpen = false;
        ResetActionDraft();
        IsSceneEditorOpen = true;

        await RefreshTriggerRowsAsync();
        await RefreshConditionRowsAsync();
        await RefreshElseRowsAsync();

        var rows = await BuildSceneEditRowsAsync(scene);
        var unsupported = rows.Count(r => r.IsUnknown);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ApplySceneEditRows(rows);
            SceneEditActionCount = rows.Count == 0 ? "" : $"{rows.Count} 项";
            SceneEditNote = isNew
                ? (scene.IsAutomation
                    ? "先加一个触发条件，再点右上角「添加动作」把要做的事加进来"
                    : "点右上角「添加动作」把要做的事加进来")
                : rows.Count == 0
                    ? "这条场景没有动作"
                    : unsupported > 0
                        ? $"另有 {unsupported} 项动作类型本应用暂不支持编辑（已原样保留）"
                        : "";
        });
    }

    /// <summary>
    /// 把 scene_action 拍平成卡片：每个动作一张，同级、可拖拽换顺序。
    /// 米家里「关 · 3 项设备动作」那种合卡在界面上不再出现标题行，成员各自成卡。
    /// 延时是这些动作 payload 上的 delay_time，不是独立动作，所以单独生成一张虚拟卡插在段首。
    /// 所有卡片都直接引用原始 JSON 节点，改动就地生效。
    /// </summary>
    private async Task<List<SceneEditActionRow>> BuildSceneEditRowsAsync(MijiaScene scene)
    {
        var rows = new List<SceneEditActionRow>();
        if (scene.Raw?["scene_action"] is not JsonObject group ||
            group["actions"] is not JsonArray actions) return rows;

        // 场景跳转类动作要给出可选的场景列表（手动场景才能被自动化执行）
        var sceneOptions = _scenes
            .Where(s => !s.IsAutomation && !string.IsNullOrEmpty(s.SceneId))
            .Select(s => (OptionItem)new OptionItem { Label = s.Name, Value = s.SceneId! })
            .ToList();

        foreach (var action in actions.OfType<JsonObject>())
        {
            var row = await BuildSceneEditRowAsync(action, sceneOptions);
            // 行首图标要用的设备对象：按 payload.did 找回，与标题/房间用的是同一台
            row.Device = ResolveRowDevice(row);
            // 属性胶囊的候选：规格里的可写属性（这里趁行还没上屏填好，避免先闪一下空胶囊）
            await AttachRowPropertySwitcherAsync(row);
            row.MarkReady();
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// 设备类动作按 payload.did 找回设备，供执行顺序卡片行首显示真机图 / 设备类型图标。
    /// 场景、通知、延时这类动作没有 did，交给行图标转换器按动作类型给语义图标。
    /// </summary>
    private MijiaDevice? ResolveRowDevice(SceneEditActionRow row)
    {
        if (row.Kind is not (SceneEditRowKind.DeviceProp
                             or SceneEditRowKind.DeviceAction
                             or SceneEditRowKind.Tts)) return null;

        var did = row.Payload?["did"]?.ToString();
        return string.IsNullOrEmpty(did)
            ? null
            : _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
    }

    /// <summary>
    /// 按「动作顺序 + 各自的 delay_time」重排界面行：连续且延时相同的一段动作，
    /// 在这段前面插一张延时卡，卡上改秒数就写回这一段的全部 payload。
    /// </summary>
    private void ApplySceneEditRows(IReadOnlyList<SceneEditActionRow> physical)
    {
        var desired = new List<SceneEditActionRow>(physical.Count + 4);

        var i = 0;
        while (i < physical.Count)
        {
            var seconds = DelayOf(physical[i]);
            if (seconds <= 0)
            {
                desired.Add(physical[i]);
                i++;
                continue;
            }

            var end = i + 1;
            while (end < physical.Count && DelayOf(physical[end]) == seconds) end++;

            var targets = new List<JsonObject>(end - i);
            for (var k = i; k < end; k++)
                if (physical[k].Payload is { } p) targets.Add(p);

            var delayRow = new SceneEditActionRow
            {
                Kind = SceneEditRowKind.Delay,
                Title = "延时",
                DelayTargets = targets,
                DelaySeconds = seconds
            };
            delayRow.MarkReady();

            desired.Add(delayRow);
            for (var k = i; k < end; k++) desired.Add(physical[k]);
            i = end;
        }

        SceneEditRows.Clear();
        foreach (var r in desired) SceneEditRows.Add(r);
    }

    private static int DelayOf(SceneEditActionRow row) =>
        row.Payload is { } p ? SceneEditActionRow.IntOf(p["delay_time"]) : 0;

    /// <summary>
    /// 拖拽换顺序：所有卡片（含延时卡）都能拖。延时卡是独立一步，
    /// 拖到哪，它后面（到下一张延时卡之前）的动作就等它这么久；
    /// 前面没有延时卡的动作归 0。改完重排 order 并按新延时重新生成卡片。
    /// </summary>
    public void MoveSceneEditRow(int from, int to)
    {
        var rows = SceneEditRows;
        if (from < 0 || from >= rows.Count) return;

        if (to < 0) to = 0;
        if (to > rows.Count - 1) to = rows.Count - 1;
        if (from == to) return;

        var list = rows.ToList();
        var source = list[from];
        list.RemoveAt(from);
        if (to > list.Count) to = list.Count;
        list.Insert(to, source);

        // 拖的是延时卡：整段的归属变了，按新顺序重算每个动作的 delay_time
        // （拖普通动作时只改顺序，各自原来的延时不动，交给分组逻辑自然合并/拆开）
        if (source.IsDelay)
        {
            var current = 0;
            foreach (var row in list)
            {
                if (row.IsDelay) { current = (int)Math.Round(row.DelaySeconds); continue; }
                if (row.Payload is { } p)
                {
                    try { p["delay_time"] = current; } catch { }
                }
            }
        }

        var physical = list.Where(r => !r.IsVirtual).ToList();
        ResequenceSceneActions(physical);

        // 拖拽刚结束时整表重填容易和拖拽视觉打架，等这一轮输入处理完再刷
        Dispatcher.UIThread.Post(() => ApplySceneEditRows(physical), DispatcherPriority.Background);

        if (source.IsDelay && !list.Skip(list.IndexOf(source) + 1).Any(r => !r.IsVirtual))
            Log("延时卡被拖到最后，后面没有动作可等，这段延时已取消");
        else
            Log($"已调整执行顺序：第 {from + 1} 项 → 第 {to + 1} 项");
    }

    /// <summary>
    /// 按界面顺序重写报文：order 从 1 连续编号；group_id 按「原分组的连续段」重编——
    /// 同一段沿用同一个新 id，被拖散的成员各自成段。这样米家 App 里该合并的仍合并，
    /// 真正被打散的才拆开。没拖过的时候重排结果与原值一致，不会产生副作用。
    /// </summary>
    private void ResequenceSceneActions(IReadOnlyList<SceneEditActionRow>? physical = null)
    {
        if (_editingScene?.Raw?["scene_action"] is not JsonObject group ||
            group["actions"] is not JsonArray arr) return;

        var rows = physical ?? SceneEditRows.Where(r => !r.IsVirtual).ToList();
        var ordered = rows.Select(r => r.Action).OfType<JsonObject>().ToList();
        if (ordered.Count == 0 || ordered.Count != arr.Count) return;

        var newGids = new List<int>(ordered.Count);
        var seq = 0;
        var prevOld = -1;
        var curNew = 0;
        foreach (var a in ordered)
        {
            var old = SceneEditActionRow.IntOf(a["group_id"]);
            if (old <= 0) { newGids.Add(0); prevOld = -1; continue; }
            if (old != prevOld) curNew = ++seq;
            prevOld = old;
            newGids.Add(curNew);
        }

        // Clear 会把子节点的 Parent 置空，之后才能重新 Add 回去
        try
        {
            arr.Clear();
            for (var i = 0; i < ordered.Count; i++)
            {
                var a = ordered[i];
                a["order"] = i + 1;
                a["group_id"] = newGids[i];
                arr.Add(a);
            }
        }
        catch (Exception ex)
        {
            // 重排失败不应该让整个面板崩掉：动作值改动仍在原节点上，只是顺序没写进去
            Log($"重排动作顺序失败：{ex.Message}");
        }
    }

    private async Task<SceneEditActionRow> BuildSceneEditRowAsync(
        JsonObject action, List<OptionItem> sceneOptions)
    {
        var payload = action["payload_json"] as JsonObject;
        var type = SceneEditActionRow.IntOf(action["type"]);
        var name = action["name"]?.ToString() ?? "";
        var deviceName = payload?["device_name"]?.ToString() ?? "";

        // 执行 / 开关另一条场景（含自动化）时，云端会在动作里带一份 nested_scene_info，
        // 那是唯一能认出「自动化 / 跨家庭场景」名字的地方——只查手动场景列表就会显示「未知场景」。
        var nestedName = SceneTriggerCatalog.Sub(action["nested_scene_info"], "scene_name")?.ToString();
        var nestedId = SceneTriggerCatalog.Sub(action["nested_scene_info"], "scene_id")?.ToString() ?? "";

        // 执行另一条场景
        if (type == 2)
        {
            var sid = payload?["scene_id"]?.ToString() ?? "";
            if (string.IsNullOrEmpty(sid)) sid = nestedId;
            var option = sceneOptions.FirstOrDefault(o => Equals(o.Value, sid));
            var display = option?.Label
                          ?? (string.IsNullOrWhiteSpace(nestedName) ? null : nestedName)
                          ?? FindSceneName(sid)
                          ?? QuotedName(name)
                          ?? "未知场景";

            // 目标场景不在当前列表里（跨家庭/已删）：补一个占位项，避免下拉空着
            var options = sceneOptions;
            if (option == null)
            {
                options = new List<OptionItem>(sceneOptions)
                {
                    new() { Label = display, Value = sid }
                };
            }

            var row = new SceneEditActionRow
            {
                Action = action,
                Payload = payload,
                Kind = SceneEditRowKind.SceneRun,
                Title = "执行场景",
                Subtitle = $"顺序执行「{display}」",
                SceneOptions = options,
                SelectedSceneId = sid
            };
            return row;
        }

        // 开启 / 关闭另一条场景（也常用来开关自动化）
        if (type == 3)
        {
            var sid = payload?["scene_id"]?.ToString() ?? "";
            if (string.IsNullOrEmpty(sid)) sid = nestedId;
            var target = FindScene(sid);
            // type=3 的 action.name 直接就是目标场景 / 自动化的名字（不带引号，例如「回家模式夜晚」），
            // 之前只走 QuotedName(name) 抽引号，抽不到就整行落到「未知场景」。
            var rawName = name.Trim();
            var genericName = rawName.StartsWith("开关场景", StringComparison.Ordinal)
                              || rawName.StartsWith("开关自动化", StringComparison.Ordinal);
            var display = sceneOptions.FirstOrDefault(o => Equals(o.Value, sid))?.Label
                          ?? (string.IsNullOrWhiteSpace(nestedName) ? null : nestedName)
                          ?? FindSceneName(sid)
                          ?? (string.IsNullOrWhiteSpace(rawName) || genericName ? null : rawName)
                          ?? QuotedName(name)
                          ?? "未知场景";
            var enable = !IsFalse(payload?["enable"]);
            var kindWord = target?.IsAutomation == true ? "自动化" : "场景";

            var row = new SceneEditActionRow
            {
                Action = action,
                Payload = payload,
                Kind = SceneEditRowKind.SceneToggle,
                Title = $"开关{kindWord}「{display}」",
                Subtitle = enable ? $"执行后开启该{kindWord}" : $"执行后关闭该{kindWord}",
                ToggleNoun = kindWord,
                ToggleEnabled = enable
            };
            return row;
        }

        // 手机通知
        if (type == 1)
        {
            var notifyTitle = payload?["title"]?.ToString() ?? "";
            var notifyDesc = payload?["desc"]?.ToString() ?? "";
            var row = new SceneEditActionRow
            {
                Action = action,
                Payload = payload,
                Kind = SceneEditRowKind.Notify,
                Title = "发送手机通知",
                Subtitle = string.IsNullOrWhiteSpace(notifyTitle) ? "智能通知" : notifyTitle,
                NotifyTitle = notifyTitle,
                NotifyDesc = notifyDesc
            };
            return row;
        }

        // 设备动作：set_properties 可改值，tts 可改文字，command=action 只是设备动作
        if (type == 0)
        {
            var command = payload?["command"]?.ToString() ?? "";
            var device = _allDevices.FirstOrDefault(d =>
                MijiaScene.SameDid(d.Did, payload?["did"]?.ToString()));
            var shown = !string.IsNullOrWhiteSpace(deviceName) ? deviceName : device?.Name ?? "设备";

            if (string.Equals(command, "tts", StringComparison.Ordinal))
            {
                var text = payload?["value"] is JsonArray arr && arr.Count > 0
                    ? arr[0]?.ToString() ?? ""
                    : "";
                var row = new SceneEditActionRow
                {
                    Action = action,
                    Payload = payload,
                    Kind = SceneEditRowKind.Tts,
                    Title = shown,
                    Subtitle = "播报文字",
                    TtsText = text
                };
                return row;
            }

            var values = await BuildValueItemsAsync(action, payload, shown);
            if (values.Count > 0)
            {
                var room = device?.RoomName is { Length: > 0 } r && r != "未分配房间" ? r : "";
                var row = new SceneEditActionRow
                {
                    Action = action,
                    Payload = payload,
                    Kind = SceneEditRowKind.DeviceProp,
                    Title = shown,
                    // 副标题 = 房间 · 这一步把设备调到的状态（关闭 / 打开 / 亮度 50%），
                    // 状态词跟着右侧控件实时变，不再显示「开关」这类属性标识
                    RoomName = room,
                    Subtitle = room.Length > 0 && values[0].DeviceText.Length > 0
                        ? $"{room} · {values[0].ActionText}"
                        : values[0].ActionText,
                    Values = values
                };
                return row;
            }

            var actionText = string.IsNullOrWhiteSpace(name) ? "设备动作" : name;
            // 切换类动作不写属性，执行结果随当前状态变，卡片上直接说明
            if (name.Contains("切换", StringComparison.Ordinal) || name.Contains("翻转", StringComparison.Ordinal))
                actionText = "切换（开→关 / 关→开）";

            var actionRow = new SceneEditActionRow
            {
                Action = action,
                Payload = payload,
                Kind = SceneEditRowKind.DeviceAction,
                Title = shown,
                Subtitle = actionText
            };
            return actionRow;
        }

        // 设备组动作（米家 App 的「打包控制」，例如「全屋照明（灯光和开关）」一键关灯）
        // payload.command = special_command，真正的动作在 value.command_type，成员在 value.filter_dids
        if (type == 4)
        {
            var groupName = payload?["device_name"]?.ToString().Trim();
            if (string.IsNullOrWhiteSpace(groupName))
                groupName = QuotedName(name) ?? "";

            var cmdType = (payload?["value"] as JsonObject)?["command_type"]?.ToString()
                          ?? payload?["command"]?.ToString()
                          ?? "";

            // command_type 形如 light-close / *_open，翻成状态词；认不出就用动作自带的 name（如「关闭」）
            var actText = cmdType switch
            {
                string s when s.EndsWith("-close", StringComparison.OrdinalIgnoreCase) || s.EndsWith("close", StringComparison.OrdinalIgnoreCase) => "关闭",
                string s when s.EndsWith("-open", StringComparison.OrdinalIgnoreCase) || s.EndsWith("open", StringComparison.OrdinalIgnoreCase) => "打开",
                _ => string.IsNullOrWhiteSpace(name) ? "" : name
            };

            // 不显示台数：云端 filter_dids 只记了少部分设备（还可能含未展开的 group.xxx），
            // 与米家 App 的「选中设备数」对不上，写死一个数字反而误导，只说明这是批量开关。
            var subtitle = actText.Length > 0 ? $"批量{actText}设备" : "批量开关设备";
            var groupRow = new SceneEditActionRow
            {
                Action = action,
                Payload = payload,
                Kind = SceneEditRowKind.DeviceGroup,
                Title = string.IsNullOrWhiteSpace(groupName) ? "设备组" : groupName,
                Subtitle = subtitle
            };
            return groupRow;
        }

        var unknown = new SceneEditActionRow
        {
            Action = action,
            Payload = payload,
            Kind = SceneEditRowKind.Unknown,
            Title = string.IsNullOrWhiteSpace(name) ? $"动作 {type}" : name,
            Subtitle = $"类型 {type}，本应用暂不支持编辑"
        };
        return unknown;
    }

    /// <summary>按 scene_id 找到场景本体（含自动化）；找不到返回 null。</summary>
    private MijiaScene? FindScene(string sceneId)
    {
        if (string.IsNullOrEmpty(sceneId)) return null;
        foreach (var s in _scenes)
        {
            if (!string.IsNullOrEmpty(s.SceneId) && string.Equals(s.SceneId, sceneId, StringComparison.Ordinal))
                return s;
        }
        return null;
    }

    /// <summary>目标场景 / 自动化的显示名：先查全部场景，不认识就给 null。</summary>
    private string? FindSceneName(string sceneId)
    {
        var scene = FindScene(sceneId);
        return string.IsNullOrWhiteSpace(scene?.Name) ? null : scene!.Name;
    }

    /// <summary>set_properties 的 value 数组 → 可编辑的属性行（规格给控件类型与量程）。</summary>
    private async Task<List<SceneActionEditItem>> BuildValueItemsAsync(
        JsonObject action, JsonObject? payload, string deviceName)
    {
        var items = new List<SceneActionEditItem>();
        if (payload?["value"] is not JsonArray values) return items;

        var payloadDid = payload["did"]?.ToString() ?? "";
        foreach (var v in values.OfType<JsonObject>())
        {
            if (!int.TryParse(v["siid"]?.ToString(), out var siid) ||
                !int.TryParse(v["piid"]?.ToString(), out var piid)) continue;

            var did = v["did"]?.ToString() is { Length: > 0 } d ? d : payloadDid;
            var device = _allDevices.FirstOrDefault(x => MijiaScene.SameDid(x.Did, did));
            var shown = !string.IsNullOrWhiteSpace(deviceName) ? deviceName : device?.Name ?? "设备";

            DeviceSpec? spec = null;
            if (device != null && _client != null)
            {
                try { spec = await DeviceSpecService.GetAsync(_client, device); } catch { }
            }
            var def = spec?.Properties.FirstOrDefault(x => x.Siid == siid && x.Piid == piid);
            // 多开开关的同一台设备几路都叫「开关」：把这一路的键名一起带上，
            // 场景卡片才写得清是「左键 打开」还是「右键 打开」；
            // 多个服务重名（第三方插座好几个「开关」）时再带上服务前缀
            var keyNames = DeviceActionKeys.ChannelNames(device, spec);
            var keyName = DeviceActionKeys.DisplayNameOf(keyNames, siid, piid);
            var propDisplay = "";
            if (spec != null && def != null)
            {
                var display = DeviceActionKeys.WritablePropertyDisplays(spec, keyNames)
                    .FirstOrDefault(x => x.Prop.Siid == siid && x.Prop.Piid == piid);
                if (display.Qualified) propDisplay = display.Name;
            }
            items.Add(SceneActionEditItem.Create(v, shown, def, keyName, propDisplay));
        }

        return items;
    }

    // ===================================================================
    // 行内快速改：点设备名换设备 / 值左边的胶囊换写哪个属性
    // 两者都只改 scene_action / scene_else_action 里那一条动作的节点，
    // 保存时随整条场景一起回传，不额外走接口。
    // ===================================================================

    /// <summary>点设备名换设备：由视图负责弹出设备选择窗（视图模型不引用窗口类型）。</summary>
    public event EventHandler<SceneEditActionRow>? SceneRowDevicePickRequested;

    [RelayCommand]
    private void PickSceneRowDevice(SceneEditActionRow? row)
    {
        if (row == null || !row.CanReplaceDevice || _editingScene?.Raw == null) return;
        SceneRowDevicePickRequested?.Invoke(this, row);
    }

    /// <summary>
    /// 属性胶囊的候选：设备规格里所有可写属性。多开开关的几路名字都叫「开关」，
    /// 用与「添加动作」相同的键名口径写成「左键 开关」，否则下拉里几项长得一模一样。
    /// 当前动作的属性不在可写列表里时补一条占位，保证胶囊显示得出当前项。
    /// </summary>
    private async Task AttachRowPropertySwitcherAsync(SceneEditActionRow row)
    {
        row.PropertySwitchRequested = (r, key) => _ = SwitchSceneRowPropertyAsync(r, key);

        if (row.Kind != SceneEditRowKind.DeviceProp || !row.HasSingleValue ||
            row.Device is not { } device || _client == null) return;

        var spec = await LoadSpecAsync(device);
        if (spec == null) return;

        var keyNames = DeviceActionKeys.ChannelNames(device, spec);
        var options = new List<OptionItem>();
        // 重名属性自动带服务前缀（「电源 开关」「充电保护 开关」），下拉里不再一排都是「开关」
        foreach (var display in DeviceActionKeys.WritablePropertyDisplays(spec, keyNames))
        {
            var p = display.Prop;
            options.Add(new OptionItem
            {
                Label = display.Name,
                Value = $"{p.Siid}.{p.Piid}"
            });
        }

        var current = row.CurrentPropertyKey;
        if (current.Length > 0 && options.All(o => !Equals(o.Value, current)))
        {
            options.Add(new OptionItem
            {
                Label = row.Primary?.PropName is { Length: > 0 } name ? name : "当前属性",
                Value = current
            });
        }

        row.PropertyOptions = options;
        row.SetSelectedPropertyKeySilently(current);
    }

    /// <summary>换这一步写的属性：改 siid / piid / 默认值，再把行上的取值项整项换掉。</summary>
    private async Task SwitchSceneRowPropertyAsync(SceneEditActionRow row, string key)
    {
        var currentKey = row.CurrentPropertyKey;
        if (key == currentKey) return;
        if (_editingScene?.Raw == null || row.Kind != SceneEditRowKind.DeviceProp ||
            !row.HasSingleValue || row.Primary is not { } primary || row.Action is not { } action)
        {
            row.SetSelectedPropertyKeySilently(currentKey);
            return;
        }

        var seg = key.Split('.');
        if (seg.Length != 2 || !int.TryParse(seg[0], out var siid) || !int.TryParse(seg[1], out var piid))
        {
            row.SetSelectedPropertyKeySilently(currentKey);
            return;
        }

        var device = row.Device ?? _allDevices.FirstOrDefault(d =>
            MijiaScene.SameDid(d.Did, row.Payload?["did"]?.ToString()));
        var spec = device == null ? null : await LoadSpecAsync(device);
        var prop = spec?.FindProp(siid, piid);
        if (prop == null)
        {
            row.SetSelectedPropertyKeySilently(currentKey);
            Log("这台设备的属性读不出来，暂时没法切换");
            return;
        }

        try
        {
            primary.Node["siid"] = siid;
            primary.Node["piid"] = piid;
            primary.Node["value"] = DefaultPropertyValue(prop);
            if (device != null) primary.Node["did"] = TargetDidOf(device);
            action["name"] = string.IsNullOrWhiteSpace(prop.Desc) ? prop.Name : prop.Desc;
        }
        catch (Exception ex)
        {
            Log($"切换动作属性失败：{ex.Message}");
            row.SetSelectedPropertyKeySilently(currentKey);
            return;
        }

        var keyNames = DeviceActionKeys.ChannelNames(device, spec);
        var keyName = DeviceActionKeys.DisplayNameOf(keyNames, siid, piid);
        var display = DeviceActionKeys.WritablePropertyDisplays(spec, keyNames)
            .FirstOrDefault(x => x.Prop.Siid == siid && x.Prop.Piid == piid);
        row.SetPrimaryValue(SceneActionEditItem.Create(
            primary.Node, device?.Name ?? row.Title, prop, keyName,
            display.Qualified ? display.Name : ""));
        row.SetSelectedPropertyKeySilently(key);
        Log($"已把「{row.Title}」这一步改为{(display.Prop != null ? display.Name : DeviceActionKeys.Label(keyName, prop.Desc))}");
    }

    /// <summary>
    /// 把一条设备动作换成另一台设备：payload 与 value 里的 did 一起换，
    /// 名称 / 型号 / uid 跟着改写；属性优先沿用同名项（旧值能对上就带过去），
    /// 新设备没有同名属性时落到它的第一个可写属性。
    /// </summary>
    public async Task ReplaceSceneRowDeviceAsync(SceneEditActionRow row, MijiaDevice device)
    {
        if (_editingScene?.Raw == null || row.Action is not { } action ||
            row.Payload is not { } payload || !row.CanReplaceDevice) return;

        var targetDid = TargetDidOf(device);
        if (string.IsNullOrEmpty(targetDid) ||
            MijiaScene.SameDid(row.Payload?["did"]?.ToString(), targetDid)) return;

        var oldSpec = row.Device is { } oldDevice ? await LoadSpecAsync(oldDevice) : null;
        var newSpec = await LoadSpecAsync(device);
        if (row.Kind is SceneEditRowKind.DeviceProp or SceneEditRowKind.DeviceAction && newSpec == null)
        {
            Log($"读不到「{device.Name}」的设备规格，暂时没法把这一步换过去");
            return;
        }
        if (row.Kind == SceneEditRowKind.DeviceProp && newSpec!.ActionWritableProperties().Count == 0)
        {
            Log($"「{device.Name}」没有可写的属性，这一步换过去也没法执行");
            return;
        }
        if (row.Kind == SceneEditRowKind.DeviceAction && newSpec != null &&
            payload["value"] is JsonObject commandNow)
        {
            var oldAction = oldSpec?.Actions.FirstOrDefault(a =>
                a.Siid == SceneEditActionRow.IntOf(commandNow["siid"]) &&
                a.Aiid == SceneEditActionRow.IntOf(commandNow["aiid"]));
            if (oldAction != null && newSpec.FindAction(oldAction.Name) == null)
            {
                Log($"「{device.Name}」没有「{oldAction.Desc}」这个动作，换过去会失效，先不换");
                return;
            }
        }

        try
        {
            var oldDid = Str(row.Payload?["did"]);
            payload["did"] = targetDid;
            payload["device_name"] = device.Name;
            payload["model"] = device.Model;
            payload["uid"] = device.Uid.ToString();
            if (action["did"] != null) action["did"] = targetDid;

            // 云端按 value 里的 did 定位设备：属性写入是 value[] 数组，
            // 设备动作 / 播报是 value 对象，两处都得跟着换
            if (!string.IsNullOrEmpty(oldDid))
                RewriteActionDid(payload, oldDid, targetDid);

            // 设备属性动作：逐条值按「同名属性优先」重新映射到新设备；
            // 对不上同名属性时落到它的第一个可写属性（多值动作也逐条处理，不能只改第一条）
            if (row.Kind == SceneEditRowKind.DeviceProp && newSpec != null)
            {
                var writable = newSpec.ActionWritableProperties();
                string? firstName = null;
                foreach (var item in row.Values)
                {
                    var oldDef = oldSpec?.FindProp(
                        SceneEditActionRow.IntOf(item.Node["siid"]),
                        SceneEditActionRow.IntOf(item.Node["piid"]));
                    var def = oldDef == null
                        ? null
                        : newSpec.Properties.FirstOrDefault(p => p.Writable && p.Name == oldDef.Name);
                    def ??= writable.FirstOrDefault();
                    if (def == null) continue;

                    item.Node["siid"] = def.Siid;
                    item.Node["piid"] = def.Piid;
                    item.Node["value"] = oldDef != null && oldDef.Name == def.Name
                        ? CarryOverValue(item, def)
                        : DefaultPropertyValue(def);
                    firstName ??= string.IsNullOrWhiteSpace(def.Desc) ? def.Name : def.Desc;
                }

                if (firstName != null) action["name"] = firstName;
                else Log($"「{device.Name}」没有可写的属性，这一步换过去后无法执行");
            }
            // 设备动作（command=action）：按动作名在新设备里找对应项，siid / aiid 一起换
            else if (row.Kind == SceneEditRowKind.DeviceAction &&
                     newSpec != null && payload["value"] is JsonObject command)
            {
                var siid = SceneEditActionRow.IntOf(command["siid"]);
                var aiid = SceneEditActionRow.IntOf(command["aiid"]);
                var oldAction = oldSpec?.Actions.FirstOrDefault(a => a.Siid == siid && a.Aiid == aiid);
                if (oldAction != null)
                {
                    var newAction = newSpec.FindAction(oldAction.Name);
                    if (newAction != null)
                    {
                        command["siid"] = newAction.Siid;
                        command["aiid"] = newAction.Aiid;
                        action["name"] = string.IsNullOrWhiteSpace(newAction.Desc)
                            ? newAction.Name
                            : newAction.Desc;
                    }
                    else
                    {
                        Log($"「{device.Name}」没有「{oldAction.Desc}」这个动作，换过去后需要手动调整");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"更换设备失败：{ex.Message}");
            return;
        }

        if (SceneElseRows.Contains(row)) await RefreshElseRowsAsync();
        else await RefreshActionRowsAsync();
        Log($"已把这一步换成「{device.Name}」");
    }

    private async Task<DeviceSpec?> LoadSpecAsync(MijiaDevice device)
    {
        if (_client == null) return null;
        try { return await DeviceSpecService.GetAsync(_client, device); }
        catch { return null; }
    }

    /// <summary>换到一台不认识的设备上时，挑一台设备实际能写的目标 did（通道子设备写回父 did）。</summary>
    private static string TargetDidOf(MijiaDevice device) =>
        string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;

    private static string? Str(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text)) return text;
        return value.ToJsonString();
    }

    /// <summary>
    /// 把动作 payload 里指向旧设备的 did 换成新设备：
    /// set_properties 的 value[]、command=action 的 value 对象、打包控制的 filter_dids。
    /// 只认完整相等，<c>&lt;did&gt;.sN</c> 这种子通道引用不顺手带走。
    /// </summary>
    private static void RewriteActionDid(JsonObject payload, string oldDid, string newDid)
    {
        switch (payload["value"])
        {
            case JsonArray writes:
                foreach (var write in writes.OfType<JsonObject>())
                {
                    if (Str(write["did"]) is { } did &&
                        string.Equals(did, oldDid, StringComparison.Ordinal))
                        write["did"] = newDid;
                }
                break;

            case JsonObject command:
                if (Str(command["did"]) is { } commandDid &&
                    string.Equals(commandDid, oldDid, StringComparison.Ordinal))
                    command["did"] = newDid;
                break;
        }

        if (payload["filter_dids"] is not JsonArray filters) return;
        for (var i = 0; i < filters.Count; i++)
        {
            if (Str(filters[i]) is { } did &&
                string.Equals(did, oldDid, StringComparison.Ordinal))
                filters[i] = newDid;
        }
    }

    /// <summary>新属性的默认值：「开 / 第一个选项 / 最小值 / 空文字」，与添加动作的草稿同一口径。</summary>
    private static JsonNode? DefaultPropertyValue(SpecPropertyDef prop)
    {
        if (prop.IsBool) return JsonValue.Create(true);
        if (prop.Options.Count > 0) return JsonValue.Create(prop.Options[0].Value);
        if (prop.IsNumeric) return JsonValue.Create(prop.HasRange ? Math.Round(prop.Min) : 0);
        return JsonValue.Create("");
    }

    /// <summary>换成同一种属性（新设备也有同名项）时尽量沿用旧值，量程 / 选项对不上再回默认。</summary>
    private static JsonNode? CarryOverValue(SceneActionEditItem item, SpecPropertyDef def)
    {
        if (def.IsBool) return JsonValue.Create(item.BoolValue);
        if (def.Options.Count > 0)
        {
            var current = item.OptionValue;
            var value = def.Options.Any(o => o.Value == current) ? current : def.Options[0].Value;
            return JsonValue.Create(value);
        }
        if (def.IsNumeric)
        {
            var value = item.NumValue;
            if (def.HasRange) value = Math.Clamp(value, def.Min, def.Max);
            return JsonValue.Create(Math.Abs(value - Math.Round(value)) < 0.0001
                ? (long)Math.Round(value)
                : Math.Round(value, 2));
        }
        return JsonValue.Create(item.TextValue);
    }

    // ===================================================================
    // 添加动作（内联小面板：① 类型 → 按类型填写，确认后直接追加到 scene_action）
    // 设备动作只做 set_properties（写属性）；延时不是独立动作，云端把延时写在
    // 「后面那条动作」的 payload.delay_time 上，所以这里用待生效机制承接；
    // 执行场景是 type=2 的动作（payload 里带 scene_id）。
    // ===================================================================

    [ObservableProperty] private bool _isActionEditorOpen;

    /// <summary>这次动作选择器是给「否则」分支用的：确认后写 scene_else_action 而不是 scene_action。</summary>
    private bool _actionForElse;
    [ObservableProperty] private bool _actionEditorBusy;
    [ObservableProperty] private string _actionEditorHint = "";

    /// <summary>① 动作类型：设备 / 延时 / 执行场景。</summary>
    public ObservableCollection<OptionItem> ActionKindOptions { get; } = new();
    [ObservableProperty] private object? _selectedActionKindValue;

    public bool IsActionKindDevice =>
        string.Equals(SelectedActionKindValue?.ToString(), "device", StringComparison.Ordinal);
    public bool IsActionKindDelay =>
        string.Equals(SelectedActionKindValue?.ToString(), "delay", StringComparison.Ordinal);
    public bool IsActionKindScene =>
        string.Equals(SelectedActionKindValue?.ToString(), "scene", StringComparison.Ordinal);

    partial void OnSelectedActionKindValueChanged(object? value)
    {
        OnPropertyChanged(nameof(IsActionKindDevice));
        OnPropertyChanged(nameof(IsActionKindDelay));
        OnPropertyChanged(nameof(IsActionKindScene));
        OnPropertyChanged(nameof(HasActionDraft));
        OnPropertyChanged(nameof(ShowActionValueSection));
        if (!_fillingAction) UpdateActionEditorHint();
    }

    /// <summary>
    /// 待生效延时（秒）：米家云端的延时是「后面那条动作」的 delay_time，
    /// 添加一条延时后，写在下一次确认添加的动作上；保存时还没落动作就丢弃并提示。
    /// </summary>
    private int _pendingDelaySeconds;

    /// <summary>延时类型的时长输入（秒）。</summary>
    [ObservableProperty] private double _actionDelaySeconds = 60;

    partial void OnActionDelaySecondsChanged(double value)
    {
        OnPropertyChanged(nameof(HasActionDraft));
        if (!_fillingAction) UpdateActionEditorHint();
    }

    /// <summary>执行场景类型的目标场景候选（手动场景才能被自动化执行）。</summary>
    public ObservableCollection<OptionItem> ActionSceneOptions { get; } = new();
    [ObservableProperty] private object? _selectedActionSceneId;

    partial void OnSelectedActionSceneIdChanged(object? value) => OnPropertyChanged(nameof(HasActionDraft));

    /// <summary>① 可选设备（有 did 的都算）。</summary>
    public ObservableCollection<OptionItem> ActionDeviceOptions { get; } = new();
    [ObservableProperty] private object? _selectedActionDeviceValue;

    /// <summary>① 设备行上显示的名字（换成弹窗选设备后只看得见这一行，名字得常显）。</summary>
    [ObservableProperty] private string _actionDeviceLabel = "选择设备";

    /// <summary>② 该设备可写属性（key = "siid.piid"）。</summary>
    public ObservableCollection<OptionItem> ActionCapabilityOptions { get; } = new();
    [ObservableProperty] private object? _selectedActionCapabilityKey;

    /// <summary>③ 值：复用动作卡上那套控件，直接绑一个临时的写入节点。</summary>
    [ObservableProperty] private SceneActionEditItem? _actionDraftValue;

    public bool HasActionCapabilities => ActionCapabilityOptions.Count > 0;

    /// <summary>「添加」按钮的可用性：按动作类型各自判一份。</summary>
    public bool HasActionDraft => SelectedActionKindValue?.ToString() switch
    {
        "delay" => ActionDelaySeconds >= 1,
        "scene" => !string.IsNullOrEmpty(SelectedActionSceneId?.ToString()),
        _ => ActionDraftValue != null || _actionToggle != null
    };
    public bool DraftIsBool => ActionDraftValue?.IsBool == true;
    public bool DraftIsNumber => ActionDraftValue?.IsNumber == true;
    public bool DraftIsOption => ActionDraftValue?.IsOption == true;
    public bool DraftIsText => ActionDraftValue?.IsText == true;
    public double DraftMin => ActionDraftValue?.Min ?? 0;
    public double DraftMax => ActionDraftValue?.Max ?? 100;
    public double DraftStep => ActionDraftValue?.Step ?? 1;
    public IReadOnlyList<string> DraftOptionNames => ActionDraftValue?.OptionNames ?? new List<string>();

    /// <summary>
    /// 当前选中的是开关量拆出来的「开 / 关」固定动作，或设备自带的「切换」动作：
    /// 值在属性那一步就定了（切换按当前状态翻转），不再摆一个值控件让人再拨一次。
    /// </summary>
    [ObservableProperty] private bool _actionDraftFixedSwitch;

    /// <summary>④ 值这一块要不要露面：固定开关动作、以及还没选好属性和值时都不露。</summary>
    public bool ShowActionValueEditor => HasActionDraft && !ActionDraftFixedSwitch;

    /// <summary>④ 整段（含标题）只在「设备」类型下、且不是固定开关动作时显示。</summary>
    public bool ShowActionValueSection => IsActionKindDevice && ShowActionValueEditor;

    partial void OnActionDraftFixedSwitchChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActionValueEditor));
        OnPropertyChanged(nameof(ShowActionValueSection));
    }

    private MijiaDevice? _actionDevice;
    private SpecPropertyDef? _actionProp;
    private SpecActionDef? _actionToggle;
    private DeviceSpec? _actionSpec;

    /// <summary>程序内回填时不要触发「换设备 → 重拉属性」这类联动。</summary>
    private bool _fillingAction;

    partial void OnActionDraftValueChanged(SceneActionEditItem? value) => RaiseActionDraft();

    private void RaiseActionDraft()
    {
        OnPropertyChanged(nameof(HasActionDraft));
        OnPropertyChanged(nameof(ShowActionValueEditor));
        OnPropertyChanged(nameof(ShowActionValueSection));
        OnPropertyChanged(nameof(DraftIsBool));
        OnPropertyChanged(nameof(DraftIsNumber));
        OnPropertyChanged(nameof(DraftIsOption));
        OnPropertyChanged(nameof(DraftIsText));
        OnPropertyChanged(nameof(DraftMin));
        OnPropertyChanged(nameof(DraftMax));
        OnPropertyChanged(nameof(DraftStep));
        OnPropertyChanged(nameof(DraftOptionNames));
    }

    partial void OnSelectedActionDeviceValueChanged(object? value)
    {
        if (_fillingAction) return;
        _ = LoadActionCapabilitiesAsync(value?.ToString() ?? "");
    }

    partial void OnSelectedActionCapabilityKeyChanged(object? value)
    {
        if (_fillingAction) return;
        BuildActionDraft();
    }

    /// <summary>
    /// 添加动作面板就绪后请求宿主弹出窗口（由视图订阅后 ShowDialog）。
    /// 和触发条件一样，视图模型不直接引用窗口类型。
    /// </summary>
    public event EventHandler? ActionEditorOpened;

    /// <summary>打开「添加动作」弹窗（设备清单每次现场取，家庭切换后也对）。</summary>
    [RelayCommand]
    private void AddSceneAction() => OpenActionPicker(forElse: false);

    /// <summary>给「否则」分支添加动作：复用同一个弹窗，只是落到 scene_else_action。</summary>
    [RelayCommand]
    private void AddElseAction() => OpenActionPicker(forElse: true);

    private void OpenActionPicker(bool forElse)
    {
        if (_editingScene?.Raw == null) return;
        _actionForElse = forElse;

        ActionKindOptions.Clear();
        ActionKindOptions.Add(new OptionItem { Label = "设备", Value = "device" });
        // 延时挂在动作的 delay_time 上，否则分支没有延时卡可调，先不提供
        if (!forElse)
            ActionKindOptions.Add(new OptionItem { Label = "延时", Value = "delay" });
        ActionKindOptions.Add(new OptionItem { Label = "执行场景", Value = "scene" });

        ActionDeviceOptions.Clear();
        foreach (var d in _allDevices.Where(d => !string.IsNullOrEmpty(d.Did)))
        {
            ActionDeviceOptions.Add(new OptionItem
            {
                Label = d.Name,
                Value = d.Did,
                Meta = string.IsNullOrWhiteSpace(d.RoomName) ? null : d.RoomName,
                Device = d
            });
        }

        if (ActionDeviceOptions.Count == 0) { Log("没有可用设备，先刷新设备列表"); return; }

        ActionSceneOptions.Clear();
        foreach (var s in _scenes.Where(s => !s.IsAutomation && !string.IsNullOrEmpty(s.SceneId)))
        {
            ActionSceneOptions.Add(new OptionItem { Label = s.Name, Value = s.SceneId });
        }

        _fillingAction = true;
        SelectedActionKindValue = "device";
        SelectedActionDeviceValue = null;
        SelectedActionCapabilityKey = null;
        SelectedActionSceneId = ActionSceneOptions.FirstOrDefault()?.Value;
        _fillingAction = false;

        _actionDevice = null;
        _actionProp = null;
        _actionToggle = null;
        _actionSpec = null;
        ActionCapabilityOptions.Clear();
        ActionDraftValue = null;
        ActionDelaySeconds = _pendingDelaySeconds > 0 ? _pendingDelaySeconds : 60;
        ActionDeviceLabel = "选择设备";
        OnPropertyChanged(nameof(HasActionCapabilities));
        UpdateActionEditorHint();

        IsSceneOrderExpanded = true;
        IsActionEditorOpen = true;
        ActionEditorOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>弹窗底部的提示行：按当前类型说清下一步。</summary>
    private void UpdateActionEditorHint()
    {
        if (IsActionKindDelay)
        {
            ActionEditorHint = _pendingDelaySeconds > 0
                ? $"已有一条 {_pendingDelaySeconds} 秒的延时待生效，再添加会覆盖它"
                : "延时写在「下一条添加的动作」上（米家云端的结构如此）";
        }
        else if (IsActionKindScene)
        {
            ActionEditorHint = ActionSceneOptions.Count == 0
                ? "还没有可执行的手动场景，先在米家或本应用里建一个"
                : "选一条手动场景，自动化保存后会按顺序执行它";
        }
        else if (_actionToggle is not null)
        {
            ActionEditorHint = "执行时按设备当前状态翻转：开着就关，关着就开";
        }
        else
        {
            ActionEditorHint = "先选设备，再选要改的属性";
        }
    }

    [RelayCommand]
    private void CancelAddAction()
    {
        IsActionEditorOpen = false;
        ResetActionDraft();
    }

    private void ResetActionDraft()
    {
        _actionDevice = null;
        _actionProp = null;
        _actionToggle = null;
        _actionSpec = null;
        ActionCapabilityOptions.Clear();
        ActionDraftValue = null;
        ActionDraftFixedSwitch = false;
        ActionDeviceLabel = "选择设备";
        _fillingAction = true;
        SelectedActionDeviceValue = null;
        SelectedActionCapabilityKey = null;
        SelectedActionKindValue = "device";
        _fillingAction = false;
        OnPropertyChanged(nameof(HasActionCapabilities));
    }

    /// <summary>选中设备后按 MIoT 规格列出可写属性（只列能选值的：bool / 数值 / 文本）。</summary>
    private async Task LoadActionCapabilitiesAsync(string did)
    {
        _actionDevice = _allDevices.FirstOrDefault(d => d.Did == did);
        _actionProp = null;
        _actionToggle = null;
        _actionSpec = null;
        ActionCapabilityOptions.Clear();
        ActionDraftValue = null;
        ActionDraftFixedSwitch = false;
        ActionDeviceLabel = _actionDevice?.Name ?? "选择设备";
        OnPropertyChanged(nameof(HasActionCapabilities));

        if (_actionDevice == null || _client == null) return;

        ActionEditorBusy = true;
        try
        {
            _actionSpec = await DeviceSpecService.GetAsync(_client, _actionDevice);
        }
        catch (Exception ex)
        {
            Log($"读取设备能力失败：{ex.Message}");
        }
        finally
        {
            ActionEditorBusy = false;
        }

        if (_actionSpec == null)
        {
            ActionEditorHint = "这台设备的能力暂时取不到，换一台试试";
            return;
        }

        // 多开开关每一路的键名：规格里几路都叫「开关」，不带键名时属性下拉一模一样
        var keyNames = DeviceActionKeys.ChannelNames(_actionDevice, _actionSpec);

        foreach (var display in DeviceActionKeys.WritablePropertyDisplays(_actionSpec, keyNames))
        {
            var p = display.Prop;
            // 重名属性已带服务前缀（「充电保护 开关」），Meta 里不再重复显示服务名
            var meta = display.Qualified ? null : p.ServiceDesc;
            // 多开开关：每一路单独列「左键 开 / 左键 关」两条固定动作。
            // 同名的那条「开关」不再重复列——多路时它和另外几路长得一样，选不出是哪一键。
            var keyName = display.Qualified
                ? ""
                : DeviceActionKeys.DisplayNameOf(keyNames, p.Siid, p.Piid);
            if (p.IsBool && p.IsOn && keyName.Length > 0)
            {
                foreach (var on in new[] { true, false })
                {
                    ActionCapabilityOptions.Add(new OptionItem
                    {
                        Label = $"{keyName} {(on ? "开" : "关")}",
                        Value = $"{p.Siid}.{p.Piid}#{(on ? 1 : 0)}",
                        Meta = "开关"
                    });
                }
                if (AiHomeTools.FindToggleActionForProp(_actionSpec, p) is not null)
                {
                    ActionCapabilityOptions.Add(new OptionItem
                    {
                        Label = $"{keyName} 切换",
                        Value = $"{p.Siid}.{p.Piid}#t",
                        Meta = "切换"
                    });
                }
                continue;
            }

            // 开关量：属性本身照样保留「开关」（选中后到 ④ 值里自由拨），
            // 另加「开 / 关」两条固定动作，选完就是确定的一种状态，不用再去值里拨。
            if (p.IsBool)
            {
                ActionCapabilityOptions.Add(new OptionItem
                {
                    Label = display.Name,
                    Value = $"{p.Siid}.{p.Piid}",
                    Meta = meta
                });
                foreach (var on in new[] { true, false })
                {
                    ActionCapabilityOptions.Add(new OptionItem
                    {
                        Label = SwitchActionLabel(display.Name, on),
                        Value = $"{p.Siid}.{p.Piid}#{(on ? 1 : 0)}",
                        Meta = meta
                    });
                }
                // 设备规格带 toggle 动作时，多给一条「切换」：执行时按当前状态翻转
                if (AiHomeTools.FindToggleActionForProp(_actionSpec, p) is not null)
                {
                    ActionCapabilityOptions.Add(new OptionItem
                    {
                        Label = SwitchToggleLabel(p.Desc),
                        Value = $"{p.Siid}.{p.Piid}#t",
                        Meta = "切换"
                    });
                }
                continue;
            }

            ActionCapabilityOptions.Add(new OptionItem
            {
                Label = string.IsNullOrEmpty(p.Unit) ? display.Name : $"{display.Name}（{p.Unit}）",
                Value = $"{p.Siid}.{p.Piid}",
                Meta = meta
            });
        }

        ActionEditorHint = ActionCapabilityOptions.Count == 0
            ? "这台设备没有可写的属性"
            : "选好要做的动作，点「添加」";
        OnPropertyChanged(nameof(HasActionCapabilities));

        _fillingAction = true;
        SelectedActionCapabilityKey = ActionCapabilityOptions.FirstOrDefault()?.Value;
        _fillingAction = false;

        BuildActionDraft();
    }

    /// <summary>按选中的属性造一个写入节点（默认值取「开 / 第一个选项 / 最小值」），交给值控件改。</summary>
    private void BuildActionDraft()
    {
        ActionDraftValue = null;
        _actionProp = null;
        _actionToggle = null;
        ActionDraftFixedSwitch = false;

        var key = SelectedActionCapabilityKey?.ToString() ?? "";
        if (_actionSpec == null || _actionDevice == null || key.Length == 0) return;

        // 开关量的候选带「#1 / #0」后缀：同一个属性拆成开、关两条固定动作；
        // 「#t」是设备自带的切换动作，选中后不需要再给值。
        bool? fixedOn = null;
        var isToggle = false;
        var hash = key.IndexOf('#');
        if (hash >= 0)
        {
            var suffix = key[(hash + 1)..];
            if (suffix == "t") isToggle = true;
            else fixedOn = suffix == "1";
            key = key[..hash];
        }

        var seg = key.Split('.');
        if (seg.Length != 2 ||
            !int.TryParse(seg[0], out var siid) ||
            !int.TryParse(seg[1], out var piid)) return;

        var prop = _actionSpec.FindProp(siid, piid);
        if (prop == null) return;
        _actionProp = prop;

        if (isToggle)
        {
            if (!prop.IsBool) return;
            _actionToggle = AiHomeTools.FindToggleActionForProp(_actionSpec, prop);
            if (_actionToggle == null) return;

            ActionDraftFixedSwitch = true;
            RaiseActionDraft();
            UpdateActionEditorHint();
            return;
        }

        JsonNode? value;
        if (prop.IsBool) value = JsonValue.Create(fixedOn ?? true);
        else if (prop.Options.Count > 0) value = JsonValue.Create(prop.Options[0].Value);
        else if (prop.IsNumeric) value = JsonValue.Create(prop.HasRange ? Math.Round(prop.Min) : 0);
        else value = JsonValue.Create("");

        var write = new JsonObject
        {
            ["did"] = _actionDevice.Did,
            ["siid"] = siid,
            ["piid"] = piid,
            ["value"] = value
        };

        ActionDraftFixedSwitch = fixedOn.HasValue;
var keyNames = DeviceActionKeys.ChannelNames(_actionDevice, _actionSpec);
        var keyName = DeviceActionKeys.DisplayNameOf(keyNames, siid, piid);
        var display = DeviceActionKeys.WritablePropertyDisplays(_actionSpec, keyNames)
            .FirstOrDefault(x => x.Prop.Siid == siid && x.Prop.Piid == piid);
        ActionDraftValue = SceneActionEditItem.Create(
            write, _actionDevice.Name, prop, keyName, display.Qualified ? display.Name : "");
        UpdateActionEditorHint();
    }

    /// <summary>开关量在动作下拉里的写法：「开关」只留开 / 关，「夜灯开关」写成「夜灯 开 / 夜灯 关」。</summary>
    private static string SwitchActionLabel(string desc, bool on)
    {
        var name = (desc ?? "").Trim();
        if (name.EndsWith("开关", StringComparison.Ordinal)) name = name[..^2].Trim();
        if (name is "开/关" or "开 / 关") name = "";
        var word = on ? "开" : "关";
        return name.Length == 0 ? word : $"{name} {word}";
    }

    /// <summary>「切换」动作在下拉里的写法：开关类只写「切换」，其它属性带上属性名。</summary>
    private static string SwitchToggleLabel(string desc)
    {
        var name = (desc ?? "").Trim();
        if (name.EndsWith("开关", StringComparison.Ordinal)) name = name[..^2].Trim();
        if (name is "开/关" or "开 / 关") name = "";
        return name.Length == 0 ? "切换（开→关 / 关→开）" : $"{name} 切换";
    }

    /// <summary>从米家官方场景卡片里取这张动作卡的真实 sa_id；拿不到返回 0（退回原来的随机生成）。</summary>
    private async Task<int> FindCardSaIdAsync(MijiaDevice device, int siid, int refId)
    {
        if (_client is null || _editingScene is null) return 0;
        try
        {
            var cards = await SceneCardCatalog.TryGetAsync(_client, device, _editingScene.HomeId);
            if (cards is null) return 0;
            var byAction = cards.FindCommandAction(siid, refId);
            if (byAction is not null) return byAction.SaId;
            return cards.FindPropAction(siid, refId)?.SaId ?? 0;
        }
        catch { return 0; }
    }

    /// <summary>确认添加：按类型把草稿写进 scene_action.actions，并按当前顺序重排 order / group_id。</summary>
    [RelayCommand]
    private async Task ConfirmAddActionAsync()
    {
        if (_editingScene?.Raw == null) return;

        var kind = SelectedActionKindValue?.ToString();

        // 延时：云端没有独立动作节点，记为待生效，写在下一条确认添加的动作上
        if (kind == "delay")
        {
            if (_actionForElse)
            {
                Log("「否则」分支暂不支持延时，请先加普通动作");
                return;
            }
            var seconds = Math.Clamp((int)Math.Round(ActionDelaySeconds), 1, 86_400);
            _pendingDelaySeconds = seconds;
            IsActionEditorOpen = false;
            ResetActionDraft();
            Log($"已加入延时 {SceneEditActionRow.FormatDelay(seconds)}，将作用于下一条添加的动作");
            return;
        }

        var arr = _actionForElse ? ElseActionArray(create: true) : ActionArray(create: true);
        if (arr == null) return;

        JsonObject node;
        string summary;
        if (kind == "scene")
        {
            var sid = SelectedActionSceneId?.ToString() ?? "";
            var target = _scenes.FirstOrDefault(s => string.Equals(s.SceneId, sid, StringComparison.Ordinal));
            if (target == null) { Log("先选一条要执行的场景"); return; }

            node = SceneDraftFactory.BuildRunSceneAction(target, arr.Count + 1);
            summary = $"执行「{target.Name}」";
        }
        else if (_actionToggle is { } toggle && _actionDevice is { } toggleDevice)
        {
            // 设备自带切换动作：执行时按当前状态翻转，报错只写 siid/aiid，不写属性值
            var toggleSaId = await FindCardSaIdAsync(toggleDevice, toggle.Siid, toggle.Aiid);
            node = SceneDraftFactory.BuildDeviceAction(toggleDevice, toggle, arr.Count + 1, toggleSaId);
            summary = $"{toggleDevice.Name} · 切换（开→关 / 关→开）";
        }
        else
        {
            if (ActionDraftValue is not { } draft || _actionDevice is not { } device || _actionProp is not { } prop)
            {
                Log("先选好设备和属性");
                return;
            }

            var propSaId = await FindCardSaIdAsync(device, prop.Siid, prop.Piid);
            node = SceneDraftFactory.BuildDevicePropAction(device, prop, draft.Node, arr.Count + 1, propSaId);
            summary = $"{device.Name} · {draft.ActionText}";
        }

        // 待生效延时落到这条新动作上
        if (_pendingDelaySeconds > 0 && node["payload_json"] is JsonObject payload)
        {
            try { payload["delay_time"] = _pendingDelaySeconds; } catch { }
            summary = $"延时 {SceneEditActionRow.FormatDelay(_pendingDelaySeconds)} → {summary}";
            _pendingDelaySeconds = 0;
        }

        arr.Add(node);

        IsActionEditorOpen = false;
        ResetActionDraft();
        if (_actionForElse)
        {
            await RefreshElseRowsAsync();
            Log($"已添加「否则」动作：{summary}");
        }
        else
        {
            await RefreshActionRowsAsync();
            Log($"已添加动作：{summary}");
        }
        _actionForElse = false;
    }

    /// <summary>
    /// 删除一张动作卡（延时卡等于把这段的延时清零）。
    /// 做成弱确认：第一次点 × 只标红不删，3 秒内再点一次才真删，超时自动复位。
    /// </summary>
    [RelayCommand]
    private async Task RemoveSceneActionAsync(SceneEditActionRow? row)
    {
        if (row == null || _editingScene?.Raw == null) return;

        if (!row.PendingRemove)
        {
            var token = ++row.RemoveConfirmToken;
            row.PendingRemove = true;
            Log("再点一次 × 移除这一项");

            // 5 秒内没再点就自己退回去，避免卡片一直挂着红色待删态
            await Task.Delay(5000);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (row.RemoveConfirmToken == token) row.PendingRemove = false;
            });
            return;
        }

        row.RemoveConfirmToken++;   // 作废上一轮计时
        row.PendingRemove = false;

        if (row.IsDelay)
        {
            foreach (var p in row.DelayTargets)
            {
                try { p["delay_time"] = 0; } catch { }
            }
        }
        else
        {
            var arr = ActionArray(create: false);
            if (arr == null || row.Action is not { } node) return;
            arr.Remove(node);
        }

        await RefreshActionRowsAsync();
    }

    /// <summary>取（必要时创建）场景的动作数组。</summary>
    private JsonArray? ActionArray(bool create)
    {
        if (_editingScene?.Raw == null) return null;
        if (_editingScene.Raw["scene_action"] is JsonObject group && group["actions"] is JsonArray arr)
            return arr;
        if (!create) return null;

        var fresh = new JsonObject
        {
            ["mode"] = 1,
            ["actions"] = new JsonArray()
        };
        _editingScene.Raw["scene_action"] = fresh;
        return (JsonArray)fresh["actions"]!;
    }

    /// <summary>动作列表变过（增 / 删）之后按报文重建卡片，顺序与延时归属一并重排。</summary>
    private async Task RefreshActionRowsAsync()
    {
        if (_editingScene?.Raw == null) return;

        ResequenceSceneActions();
        var rows = await BuildSceneEditRowsAsync(_editingScene);
        var unsupported = rows.Count(r => r.IsUnknown);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ApplySceneEditRows(rows);
            SceneEditActionCount = rows.Count == 0 ? "" : $"{rows.Count} 项";
            SceneEditNote = rows.Count == 0
                ? "还没有动作：点「＋ 添加动作」加一条"
                : unsupported > 0
                    ? $"另有 {unsupported} 项动作类型本应用暂不支持编辑（已原样保留）"
                    : "";
        });
    }

    /// <summary>从「执行 “欢迎场景”」这类动作名里取出被引号包住的名字。</summary>
    private static string? QuotedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var start = name.IndexOfAny(new[] { '“', '"' });
        if (start < 0) return null;
        var end = name.LastIndexOfAny(new[] { '”', '"' });
        if (end <= start) return null;
        var text = name[(start + 1)..end].Trim();
        return text.Length == 0 ? null : text;
    }

    private static bool IsFalse(JsonNode? node)
    {
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) return !b;
        if (v.TryGetValue<int>(out var i)) return i == 0;
        return false;
    }

    [RelayCommand]
    private void CloseSceneEditor()
    {
        IsSceneEditorOpen = false;
        // 收起后回到「嵌在主窗口」的默认，免得下一次新建 / 抽屉入口因为残留的独立窗模式而看不见面板
        IsSceneEditorInline = true;
        SceneEditError = "";
        IsTriggerEditorOpen = false;
        IsActionEditorOpen = false;
        ResetActionDraft();
        _pendingDelaySeconds = 0;
        _editingTriggerIndex = -1;
        SceneTriggerRows.Clear();
        SceneConditionRows.Clear();
        SceneElseRows.Clear();
        SceneConditionCount = "";
        SceneElseCount = "";
        HasElseBranch = false;
        SceneTimeWindowText = "全天不限";
        HasSceneTimeWindow = false;
        _conditionEditing = false;

        // 取消未保存的改动：把原始报文换回快照（动作行持有的是旧树的节点，随快照一起丢弃）
        if (_editingScene != null && _editingSceneBackup != null)
            _editingScene.Raw = _editingSceneBackup;

        _editingScene = null;
        _editingSceneBackup = null;
        SceneEditRows.Clear();
        IsSceneNew = false;
    }

    /// <summary>保存：名称 + 启停 + 已改的动作值，整条对象回传给 Edit；新建模式即由此创建。</summary>
    [RelayCommand]
    private async Task SaveSceneEditorAsync()
    {
        if (_client == null || _editingScene == null || SceneEditBusy) return;

        var name = SceneEditName.Trim();
        if (name.Length == 0) { SceneEditError = "名称不能为空"; return; }

        // 待生效延时后面没等到动作：云端没地方放它，只能丢弃并说明
        if (_pendingDelaySeconds > 0)
        {
            Log($"有 {SceneEditActionRow.FormatDelay(_pendingDelaySeconds)} 的延时后面没有动作，本次保存不包含它");
            _pendingDelaySeconds = 0;
        }

        var isNew = IsSceneNew;
        if (isNew)
        {
            if (_editingScene.IsAutomation && SceneTriggerRows.Count == 0)
            {
                SceneEditError = "新建自动化至少要有一个触发条件：点「触发条件」右侧的「＋ 添加」";
                Log(SceneEditError);
                return;
            }
            if (SceneEditRows.All(r => r.IsVirtual))
            {
                SceneEditError = "新建场景至少要有一个动作：点「＋ 添加动作」加一条";
                Log(SceneEditError);
                return;
            }
        }

        SceneEditError = "";
        // 上一次保存留下的标红先撤掉：每次点保存都按这次的结果重新判断
        foreach (var r in SceneEditRows.Concat(SceneElseRows))
        {
            r.IsInvalid = false;
            r.InvalidReason = "";
        }
        SceneEditBusy = true;
        try
        {
            var scene = _editingScene;
            var enable = SceneEditEnabled;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            ResequenceSceneActions();

            // 保存前核对：打开面板后这条在别处（如米家 App）被改过就拒绝覆盖
            if (!isNew && _editingSceneBackup is not null && !string.IsNullOrEmpty(scene.SceneId))
            {
                var conflict = await SceneWriteGuard.CheckConflictAsync(_client, scene.HomeId, scene.SceneId, _editingSceneBackup);
                if (conflict is not null)
                {
                    SceneEditError = conflict;
                    Log(conflict);
                    return;
                }
            }

            var manualSettings = scene.IsAutomation ? null : ReadEditorManualSettings();
            var home = _client.Homes.FirstOrDefault(h => h.Id == scene.HomeId) ?? _client.Homes.FirstOrDefault();
            if (home is null && !scene.IsAutomation)
                home = (await _client.GetHomesAsync()).FirstOrDefault();

            JsonObject? submitted = null;
            var sceneId = await _client.SaveSceneAsync(scene, body =>
            {
                body["name"] = name;
                body["enable"] = enable;
                if (isNew)
                {
                    // 新建：scene_id=0 + 时间戳重写，其余字段沿用整条骨架
                    body["scene_id"] = "0";
                    body["enable_push"] = false;
                    body["common_use"] = false;
                    body["create_time"] = now;
                }
                body["update_time"] = now;

                if (manualSettings is not null && home is not null)
                {
                    var settingsError = SceneDraftFactory.ApplyManualSettings(body, home, manualSettings);
                    if (settingsError is not null) throw new Exception(settingsError);
                }
                submitted = (JsonObject)body.DeepClone();
            }, _editingSceneBackup);

            // 写后回读：服务端若悄悄改写了字段，如实写进日志
            List<string>? diffs = null;
            if (submitted is not null && !string.IsNullOrEmpty(sceneId))
                diffs = await SceneWriteGuard.ReadBackDiffAsync(_client, scene.HomeId, sceneId, submitted);
            if (diffs is { Count: > 0 })
                Log($"已保存「{name}」，但{SceneWriteGuard.DescribeDiff(diffs)}（可能被米家服务端改写，请打开核对）");
            else
                Log(isNew ? $"已新建「{name}」，id={sceneId}" : $"已保存「{name}」");
            IsSceneEditorOpen = false;
            _editingScene = null;
            _editingSceneBackup = null;
            SceneEditRows.Clear();
            IsSceneNew = false;
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            // 云端会逐条校验动作里的设备是否属于本家庭，命中时只报一句
            // 「scene device home_id invalid」——必须落到具体设备，否则用户只能挨条删着试。
            var msg = ex.Message;
            if (msg.Contains("device home_id invalid", StringComparison.OrdinalIgnoreCase))
            {
                SceneEditError = ExplainSceneHomeIdRejected(ex, isNew);
                if (ex is MijiaApiException api && api.RawBody.Length > 0)
                    Log($"保存失败（云端原文）：{Shorten(api.RawBody, 320)}");
            }
            else
            {
                SceneEditError = $"保存失败：{msg}";
            }
            Log(SceneEditError);
        }
        finally
        {
            SceneEditBusy = false;
        }
    }

    /// <summary>截一段长文本进日志，别把整份响应刷满日志面板。</summary>
    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    /// <summary>一张动作卡里可能被云端校验的设备 did：payload.did、value 里的 did、设备组 filter_dids。</summary>
    private static List<string> SceneActionDids(SceneEditActionRow row)
    {
        var list = new List<string>(4);
        void Add(string? did)
        {
            if (string.IsNullOrWhiteSpace(did)) return;
            if (!list.Contains(did, StringComparer.Ordinal)) list.Add(did);
        }

        var payload = row.Payload;
        if (payload == null) return list;

        Add(payload["did"]?.ToString());
        switch (payload["value"])
        {
            case JsonArray arr:
                foreach (var v in arr.OfType<JsonObject>()) Add(v["did"]?.ToString());
                break;
            case JsonObject obj:
                Add(obj["did"]?.ToString());
                break;
        }

        if (payload["filter_dids"] is JsonArray members)
            foreach (var v in members) Add(v?.ToString());

        return list;
    }

    /// <summary>
    /// 云端报「scene device home_id invalid」时，把这句含糊的报错落到具体动作卡：
    /// 先看响应原文里点名了哪个 did（detail 带 did），拿不到就按本地能确认的原因兜底。
    /// 同时返回一句能直接看懂的话（点名设备 + 该怎么办）。
    /// </summary>
    private string ExplainSceneHomeIdRejected(Exception ex, bool isNew)
    {
        var raw = (ex as MijiaApiException)?.RawBody ?? "";
        var sceneHomeId = _editingScene?.HomeId ?? "";
        var sceneHomeName = sceneHomeId.Length > 0 ? _client?.FindHome(sceneHomeId)?.Name?.Trim() : null;

        var rows = SceneEditRows.Concat(SceneElseRows).Where(r => r.IsRealAction).ToList();
        foreach (var r in rows)
        {
            r.IsInvalid = false;
            r.InvalidReason = "";
        }

        var marked = new List<(string Name, string Reason)>();
        foreach (var row in rows)
        {
            var dids = SceneActionDids(row);
            if (dids.Count == 0) continue;

            string? hit = null;

            // ① 云端原文点名了哪个 did：最准，直接照它标
            if (raw.Length > 0)
            {
                foreach (var did in dids)
                {
                    if (raw.Contains(did, StringComparison.Ordinal)) { hit = did; break; }
                }
            }

            // ② 没给 detail：先按「设备已不在本家」这种本地能确认的原因挑
            if (hit == null)
            {
                foreach (var did in dids)
                {
                    var dev = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
                    if (dev == null ||
                        (sceneHomeId.Length > 0 && dev.HomeId.Length > 0 &&
                         dev.HomeId != sceneHomeId && dev.HomeId != "shared"))
                    {
                        hit = did;
                        break;
                    }
                }
            }

            // ③ 都对得上时，蓝牙链路（含蓝牙 Mesh）是已知容易被云端拒的一类
            if (hit == null)
            {
                foreach (var did in dids)
                {
                    var dev = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
                    if (did.StartsWith("blt.", StringComparison.OrdinalIgnoreCase) ||
                        dev?.IsBluetoothLink == true)
                    {
                        hit = did;
                        break;
                    }
                }
            }

            if (hit == null) continue;

            var device = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, hit));
            var name = device?.Name is { Length: > 0 } n ? n : (row.Title.Length > 0 ? row.Title : "这条动作");

            var isBle = hit.StartsWith("blt.", StringComparison.OrdinalIgnoreCase) ||
                        device?.IsBluetoothLink == true;

            string reason;
            if (device == null)
                reason = "已不在当前家庭（可能被解绑或换过家庭）";
            else if (sceneHomeId.Length > 0 && device.HomeId.Length > 0 &&
                     device.HomeId != sceneHomeId && device.HomeId != "shared")
                reason = sceneHomeName is { Length: > 0 } sn ? $"属于另一个家庭「{sn}」" : "属于另一个家庭";
            else if (isBle)
                reason = "是蓝牙设备";
            else
                reason = "云端校验未通过";

            row.IsInvalid = true;
            row.InvalidReason = reason == "云端校验未通过"
                ? "云端校验未通过，不接受这条动作"
                : $"{reason}，云端不接受这条动作";
            marked.Add((name, reason));
        }

        if (marked.Count == 0)
        {
            // 原文也没能对上哪条：至少别再给一句只能照做的空话，明确说「逐条删着试」
            return isNew
                ? "保存失败：云端拒绝了这条新建场景里的设备动作（设备可能已解绑或本身不被支持），把下面的动作逐条删掉再试"
                : "保存失败：云端拒绝了这条场景里的设备动作（设备可能已解绑或本身不被支持），把下面的动作逐条删掉再试";
        }

        var names = string.Join("", marked.Select(m => $"「{m.Name}」").Distinct());
        var firstReason = marked[0].Reason;
        if (firstReason == "是蓝牙设备")
            return $"保存失败：{names}{firstReason}，云端不允许通过这里写进场景；删掉标红的动作，或到米家 App 里加这一条";

        var tail = marked.Count > 1 ? "这几条动作" : "这条动作";
        return $"保存失败：{names} 的设备{firstReason}，云端不接受{tail}；删掉标红的再保存";
    }

    /// <summary>以当前场景为模板新建一条副本（默认关闭，避免刚建完就触发）。</summary>
    [RelayCommand]
    private async Task DuplicateSceneAsync()
    {
        if (_client == null || _editingScene == null || SceneEditBusy || IsSceneNew) return;

        SceneEditBusy = true;
        try
        {
            var newName = $"{SceneEditName.Trim()} 副本";
            var newId = await _client.DuplicateSceneAsync(_editingScene, newName);
            Log($"已新建副本「{newName}」（默认关闭），id={newId}");
            IsSceneEditorOpen = false;
            _editingScene = null;
            _editingSceneBackup = null;
            SceneEditRows.Clear();
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            Log($"新建副本失败：{ex.Message}");
        }
        finally
        {
            SceneEditBusy = false;
        }
    }

/// <summary>删除场景 / 自动化前的强确认内容：写明删的是哪一条、会在手机端一起消失。</summary>
    public ConfirmDeleteVm BuildDeleteSceneConfirm()
    {
        var isAutomation = _editingScene?.IsAutomation == true;
        var kind = isAutomation ? "自动化" : "场景";
        var kindLine = string.IsNullOrEmpty(SceneEditActionCount)
            ? kind
            : $"{kind} · {SceneEditActionCount}";
        return BuildSceneDeleteConfirm(SceneEditName.Trim(), isAutomation, kindLine);
    }

    /// <summary>把一条场景 / 自动化退回上一个版本（本地版本轨往前挪一格），连点几次就一路往前退。</summary>
    [RelayCommand]
    private async Task RestoreSceneVersionAsync(SceneCardItem? item)
    {
        if (_client == null || item == null) return;

        var scene = item.Scene;
        var previous = SceneVersionStore.Previous(scene.HomeId, scene.SceneId);
        if (previous is null)
        {
            Log($"「{scene.Name}」已经是第一版，没有更早的版本可退");
            return;
        }

        try
        {
            await _client.RestoreSceneVersionAsync(scene);
            var left = SceneVersionStore.Remaining(scene.HomeId, scene.SceneId);
            Log($"「{scene.Name}」已退回到 {previous.LocalTime:MM-dd HH:mm} 的版本"
                + (left > 0 ? $"，还能再退 {left} 版" : "，这是第一版了"));
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            Log($"退回上一版失败：{ex.Message}");
        }
    }

    /// <summary>面板里的「退回上一版」：退回后关掉面板刷新列表，免得编辑中的行和云端内容对不上。</summary>
    [RelayCommand]
    private async Task RestoreEditingSceneVersionAsync()
    {
        if (_client == null || _editingScene == null || SceneEditBusy || IsSceneNew) return;

        var scene = _editingScene;
        var previous = SceneVersionStore.Previous(scene.HomeId, scene.SceneId);
        if (previous is null)
        {
            SceneEditError = "已经是第一版，没有更早的版本可退";
            return;
        }

        SceneEditBusy = true;
        try
        {
            await _client.RestoreSceneVersionAsync(scene);
            var left = SceneVersionStore.Remaining(scene.HomeId, scene.SceneId);
            Log($"「{scene.Name}」已退回到 {previous.LocalTime:MM-dd HH:mm} 的版本"
                + (left > 0 ? $"，还能再退 {left} 版" : "，这是第一版了"));

            if (_editingSceneBackup != null) scene.Raw = _editingSceneBackup;
            IsSceneEditorOpen = false;
            _editingScene = null;
            _editingSceneBackup = null;
            SceneEditRows.Clear();
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            SceneEditError = $"退回上一版失败：{ex.Message}";
            Log(SceneEditError);
        }
        finally
        {
            SceneEditBusy = false;
        }
    }

    /// <summary>场景卡右键「以此新建」：不打开编辑面板，直接以当前这条为模板建一份关闭态副本。</summary>
    [RelayCommand]
    private async Task DuplicateSceneFromCard(SceneCardItem? item)
    {
        if (_client == null || item == null || string.IsNullOrEmpty(item.Scene.SceneId)) return;

        try
        {
            var newName = $"{item.Name} 副本";
            var newId = await _client.DuplicateSceneAsync(item.Scene, newName);
            Log($"已新建副本「{newName}」（默认关闭），id={newId}");
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            Log($"新建副本失败：{ex.Message}");
        }
    }

    /// <summary>场景卡右键「删除」：先交给主窗口弹强确认弹窗，确认后才真的删。</summary>
    [RelayCommand]
    private void DeleteSceneFromCard(SceneCardItem? item)
    {
        if (_client == null || item == null || string.IsNullOrEmpty(item.Scene.SceneId)) return;

        var scene = item.Scene;
        var kind = item.IsAutomation ? "自动化" : "场景";
        var kindLine = scene.ActionCount > 0 ? $"{kind} · {scene.ActionCount} 项" : kind;
        var confirm = BuildSceneDeleteConfirm(item.Name, item.IsAutomation, kindLine);
        DeleteConfirmRequested?.Invoke(this,
            new ConfirmDeleteRequest(confirm, () => DeleteSceneFromCardConfirmedAsync(scene, item.Name)));
    }

    private async Task DeleteSceneFromCardConfirmedAsync(MijiaScene scene, string name)
    {
        if (_client == null) return;

        try
        {
            await _client.DeleteSceneAsync(scene);
            Log($"已删除「{name}」");

            // 正开着同一条的编辑面板时一起收掉，免得保存时又打到已删的场景
            if (_editingScene != null &&
                (ReferenceEquals(_editingScene, scene)
                 || (!string.IsNullOrEmpty(scene.SceneId) && _editingScene.SceneId == scene.SceneId)))
            {
                IsSceneEditorOpen = false;
                _editingScene = null;
                _editingSceneBackup = null;
                SceneEditRows.Clear();
            }

            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            Log($"删除失败：{ex.Message}");
        }
    }

    /// <summary>场景 / 自动化删除确认的共用文案：编辑弹窗与卡片右键菜单同源。</summary>
    private static ConfirmDeleteVm BuildSceneDeleteConfirm(string? name, bool isAutomation, string kindLine)
    {
        var kind = isAutomation ? "自动化" : "场景";
        var target = string.IsNullOrWhiteSpace(name) ? $"未命名{kind}" : name.Trim();
        return new ConfirmDeleteVm($"删除{kind}", target, kindLine, new[]
        {
            "会从小米云端一起删除，手机米家 App 里也会同步消失",
            "删除后无法恢复，也不能撤销"
        });
    }

    /// <summary>用户已在强确认弹窗里确认过：真正删除这条场景 / 自动化。</summary>
    public async Task DeleteEditingSceneConfirmedAsync()
    {
        if (_client == null || _editingScene == null || SceneEditBusy || IsSceneNew) return;

        SceneEditBusy = true;
        try
        {
            var scene = _editingScene;
            var name = scene.Name;
            await _client.DeleteSceneAsync(scene);
            Log($"已删除「{name}」");
            IsSceneEditorOpen = false;
            _editingScene = null;
            _editingSceneBackup = null;
            SceneEditRows.Clear();
            await LoadScenesAsync();
        }
        catch (Exception ex)
        {
            Log($"删除失败：{ex.Message}");
        }
        finally
        {
            SceneEditBusy = false;
        }
    }

    /// <summary>did → 设备名，用于日志与提示；找不到时回退为「该设备」。</summary>
    private string DeviceNameOf(string did)
    {
        var device = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did))
                     ?? _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.TargetDid, did));
        return device?.Name ?? "该设备";
    }

    /// <summary>场景执行后设备状态会变，但整页重载会引起卡片闪动，这里只静默刷新开关态。</summary>
    private async Task RefreshStatesQuietAsync()
    {
        await RefreshStatesAsync(includeMetrics: false);
    }

    /// <summary>日志只保留最近约 80 行，避免常驻托盘时 LogText 无限膨胀拖慢绑定。</summary>
    private const int MaxLogLines = 80;

    /// <summary>关于页版本号：取程序集版本，随 package.cmd -Bump 变化，避免手写常亮。
    /// 测试包（-Channel test，InformationalVersion 带 -alpha.N / -beta.N / -rc.N）按 SemVer 预发布直接显示。</summary>
    public string AppVersionText { get; } = BuildVersionText();

    private static string BuildVersionText()
    {
        var asm = typeof(MainViewModel).Assembly;
        var version = asm.GetName().Version?.ToString(3) ?? "1.0.0";
        var info = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
        var pre = System.Text.RegularExpressions.Regex.Match(info ?? string.Empty, @"-(alpha|beta|rc)\.?(\d*)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (pre.Success)
        {
            var stage = pre.Groups[1].Value.ToLowerInvariant();
            var no = pre.Groups[2].Value;
            var label = no.Length > 0 ? $"{stage}.{no}" : stage;
            return $"版本 {version}-{label} · by Feiyu";
        }
        return $"版本 {version} · by Feiyu";
    }

    /// <summary>关于页「开源仓库」链接：两个平台都指向本仓库
    /// （GPL-3.0 第 6 节要求能拿到与二进制对应的完整源码，macOS 移植分支也在本仓库）。</summary>
    public string RepoUrl { get; } = "https://github.com/Feiyudevs/MiHomeHub";

    /// <summary>关于页「作者网站」链接。</summary>
    public string AuthorUrl { get; } = "https://feiyux.cn/";

    /// <summary>关于页「哔哩哔哩」链接：作者 B 站主页。</summary>
    public string BilibiliUrl { get; } = "https://space.bilibili.com/3546951903611444";

    /// <summary>官网更新日志：更新弹窗里「更新日志」一键跳转（每个版本写在这里）。</summary>
    public string ChangelogUrl { get; } = "https://feiyux.cn/app/mihomehub/changelog";

    /// <summary>用系统默认浏览器打开外链（官网 / 开源仓库等）。</summary>
    [RelayCommand]
    private void OpenUrl(string? url) => OpenExternal(url);

    /// <summary>打开外链并告知是否真的拉起了浏览器（下载失败的兜底要用它的结果写提示）。</summary>
    private bool OpenExternal(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log($"打开链接失败：{url} - {ex.Message}");
            return false;
        }
    }

    /// <summary>启动时的无感检查：失败不提示；发现新版本用托盘气泡轻提示，强制更新才弹模态框。</summary>
    private async Task AutoCheckUpdateAsync()
    {
        try { ApplyUpdateResult(await UpdateService.CheckAsync(force: false), notifyUser: true); }
        catch { /* 后台检查失败不影响任何功能 */ }
    }

    /// <summary>
    /// 托盘与主窗口就绪后调用：用上次检查的缓存结果补一次提示。
    /// 缓存新鲜时启动不会联网，若不发这一步，发版后重启的机器要等满 24 小时才知道有新版本。
    /// </summary>
    public void NotifyCachedUpdate()
    {
        if (UpdateService.TryGetCachedResult() is { State: UpdateState.Available } cached)
            ApplyUpdateResult(cached, notifyUser: true, trackTelemetry: false);
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (IsUpdateBusy) return;
        IsUpdateBusy = true;
        UpdateNotes = "";
        UpdateNotesPreview = "";
        IsUpdateNotesExpanded = false;
        HasLongUpdateNotes = false;
        UpdateStatusText = "正在检查更新…";
        try
        {
            var result = await UpdateService.CheckAsync(force: true);
            ApplyUpdateResult(result, notifyUser: false);
            // 关于页点「检查更新」查到新版本：直接弹详情弹窗，不用再找下一个入口
            if (IsUpdateAvailable && !IsForceUpdateOpen) OpenUpdateDetails();
        }
        catch (Exception ex)
        {
            // 界面只说人话；异常原文（状态码、清单校验……）留给应用内日志
            UpdateStatusText = "检查更新失败：" + UpdateService.Friendly(ex);
            ShowUpdateStatusBody = true;
            Log("检查更新失败：" + ex);
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    [RelayCommand]
    private void ToggleUpdateNotes() => IsUpdateNotesExpanded = !IsUpdateNotesExpanded;

    partial void OnIsUpdateNotesExpandedChanged(bool value) => SyncUpdateNotesVisibility();

    private void SyncUpdateNotesVisibility()
    {
        ShowUpdateNotesCollapsed = HasLongUpdateNotes && !IsUpdateNotesExpanded;
        HasShortUpdateNotes = UpdateNotes.Length > 0 && !HasLongUpdateNotes;
        UpdateNotesToggleText = IsUpdateNotesExpanded ? "收起说明" : "查看完整说明";
    }

    private void ApplyUpdateResult(UpdateCheckResult result, bool notifyUser, bool trackTelemetry = true)
    {
        _pendingUpdate = result.Manifest;
        // 版本有了、安装包还没就位时不摆「立即更新」（点了必然失败），但网盘入口照旧给
        IsUpdateAvailable = result.State == UpdateState.Available && result.Manifest is not null &&
                            !result.Manifest.AwaitingPackage;
        UpdateDiskUrl = result.Manifest?.DiskUrl?.Trim() ?? "";
        HasUpdateDiskUrl = UpdateDiskUrl.Length > 0;
        UpdateStatusText = result.Message;
        // 弹窗正文只在下载中或失败时出现；正常查出新版本时版本号已经在标题里，不再重复一行
        ShowUpdateStatusBody = result.State == UpdateState.Failed;
        UpdateNotes = result.Manifest?.Notes?.Trim() ?? "";
        UpdateNotesPreview = UpdateNotes.Length <= UpdateNotesPreviewLimit
            ? UpdateNotes
            : UpdateNotes[..UpdateNotesPreviewLimit].TrimEnd() + "…";
        HasLongUpdateNotes = UpdateNotes.Length > UpdateNotesPreviewLimit;
        HasShortUpdateNotes = UpdateNotes.Length > 0 && !HasLongUpdateNotes;
        IsUpdateNotesExpanded = false;
        SyncUpdateNotesVisibility();
        IsForceUpdateOpen = false;
        if (trackTelemetry)
            TelemetryService.Track("update_check", "检查更新", new Dictionary<string, object?>
            {
                ["channel"] = UpdateService.CurrentChannel,
                ["result"] = result.State switch
                {
                    UpdateState.Available => "available",
                    UpdateState.UpToDate => "latest",
                    _ => "failed",
                },
                ["version"] = result.Manifest?.Version,
            });
        if (IsUpdateAvailable)
        {
            Log($"发现新版本 {result.Manifest?.Version}（当前 {UpdateService.CurrentVersion}，通道 {UpdateService.CurrentChannel}）");
            // 标题栏提示条：X 掉之后本次运行不再弹回，直到重启
            UpdateBannerText = $"检测到新版本 {result.Manifest?.Version}";
            UpdateDialogTitle = $"发现新版本 {result.Manifest?.Version}";
            if (!_updateBannerDismissed) IsUpdateBannerVisible = true;
        }
        else
        {
            IsUpdateBannerVisible = false;
            IsUpdateDetailsOpen = false;
        }

        if (!IsUpdateAvailable) return;

        var version = result.Manifest?.Version ?? "新版本";
        // 后台标了 force：必须升级，弹不可跳过的框（只有这一种情况用模态）
        if (result.Manifest?.Force == true)
        {
            IsForceUpdateOpen = true;
            return;
        }

        // 启动自动检查：托盘气泡轻提示，不抢焦点；手动检查时用户就在卡片前，不再重复打扰
        if (notifyUser && !_startupUpdateNotified)
        {
            _startupUpdateNotified = true;
            NotifyUser?.Invoke($"发现新版本 {version}", "打开「设置 → 关于」查看更新说明并安装");
        }
    }

    [RelayCommand]
    private void CloseForceUpdate() => IsForceUpdateOpen = false;

    /// <summary>标题栏提示条上的 X：本次运行内不再出现（下次启动重新评估）。</summary>
    [RelayCommand]
    private void DismissUpdateBanner()
    {
        _updateBannerDismissed = true;
        IsUpdateBannerVisible = false;
    }

    /// <summary>标题栏「查看详情」：弹出独立的更新详情弹窗（版本说明 + 立即更新 / 跳过此版本）。</summary>
    [RelayCommand]
    private void OpenUpdateDetails()
    {
        UpdateDialogTitle = _pendingUpdate?.Version is { Length: > 0 } v
            ? $"发现新版本 {v}"
            : "发现新版本";
        IsUpdateDetailsOpen = true;
        // 已经看到详情，标题栏那条先收起，避免同一信息占两处
        IsUpdateBannerVisible = false;
    }

    [RelayCommand]
    private void CloseUpdateDetails() => IsUpdateDetailsOpen = false;

    /// <summary>
    /// 「跳过此版本」：记下这个版本，之后不再自动提示、标题栏也不挂提示条；
    /// 手动点「检查更新」或来了更高版本仍会照常提示。
    /// </summary>
    [RelayCommand]
    private void SkipUpdateVersion()
    {
        IsUpdateDetailsOpen = false;
        if (_pendingUpdate?.Version is not { Length: > 0 } version) return;
        if (_pendingUpdate.Force) return; // 强制更新的版本不给跳过

        UpdateService.SkipVersion(version);
        IsUpdateBannerVisible = false;
        IsUpdateAvailable = false;
        UpdateStatusText = $"{version} 已跳过，需要时点「检查更新」仍可装";
        Log($"已跳过版本 {version}");
    }

    [RelayCommand]
    private void ExitApp() => RequestExit?.Invoke();

    /// <summary>
    /// 下载并校验安装包后交给自研安装器静默更新：先关掉自己，安装器再做目录轮转，
    /// 失败会回滚并重新拉起旧版本（见 SetupService 的事务与回滚）。
    /// </summary>
    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_pendingUpdate is not { } manifest || IsUpdateBusy) return;

        // 便携运行（直接跑 publish\sc-win-x64\MiHomeHub.exe）不自动更新：安装器会装到默认目录并另起一份
        if (!UpdateService.IsRunningFromInstall(out var installRoot))
        {
            UpdateStatusText = PlatformInfo.IsMacOS
                ? "请从 .app 里启动后再更新；直接跑可执行文件无法自动替换应用"
                : "便携运行请到 Release 页下载安装包；自动更新只对已安装版本生效";
            ShowUpdateStatusBody = true;
            Log("自动更新已跳过：当前不是安装目录里的实例");
            return;
        }

        IsUpdateBusy = true;
        ShowUpdateStatusBody = true;
        UpdateProgress = 0;
        UpdateStatusText = $"正在下载 {manifest.Version}…";
        try
        {
            var progress = new Progress<double>(p =>
            {
                UpdateProgress = p;
                UpdateStatusText = p >= 1
                    ? "正在校验安装包…"
                    : $"正在下载 {manifest.Version}… {(int)Math.Round(p * 100)}%";
            });

            var setup = await UpdateService.DownloadAsync(manifest, progress);
            TelemetryService.Track("update_download", "下载更新包", new Dictionary<string, object?>
            {
                ["channel"] = UpdateService.CurrentChannel,
                ["ok"] = true,
                ["version"] = manifest.Version,
            });
            UpdateStatusText = PlatformInfo.IsMacOS ? "正在替换应用并重启…" : "正在启动安装程序…";
            Log($"更新包已就绪：{setup}（目标 {installRoot}）");
            TelemetryService.Track("update_install", "安装更新", new Dictionary<string, object?>
            {
                ["channel"] = UpdateService.CurrentChannel,
                ["version"] = manifest.Version,
                ["stage"] = "launch",
            });
            UpdateService.LaunchInstaller(setup);

            await Task.Delay(400);
            IsSettingsOpen = false;
            RequestExit?.Invoke();
        }
        catch (Exception ex)
        {
            // 直链和 GitHub 兜底都拿不到包：直接把浏览器送到网盘页，不让用户自己去找入口
            var diskOpened = OpenExternal(manifest.DiskUrl);
            UpdateStatusText = diskOpened
                ? $"无法自动下载 {manifest.Version}，已打开网盘下载页"
                : "更新失败：" + ex.Message;
            TelemetryService.Track("update_download", "下载更新包", new Dictionary<string, object?>
            {
                ["channel"] = UpdateService.CurrentChannel,
                ["ok"] = false,
                ["version"] = manifest.Version,
            });
            Log(diskOpened
                ? $"下载失败，已打开网盘页 {manifest.DiskUrl}：{ex.Message}"
                : "更新失败：" + ex.Message);
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    /// <summary>应用内日志面板（弹窗宿主 catch 到的异常也从这里冒出来）。</summary>
    public void Log(string msg)
    {
        var next = $"[{DateTime.Now:HH:mm:ss}] {msg}\n" + LogText;
        if (next.Length > 8000)
        {
            var cut = next.LastIndexOf('\n', Math.Min(next.Length - 1, 6000));
            if (cut > 0) next = next[..(cut + 1)];
        }
        LogText = next;
    }
}

