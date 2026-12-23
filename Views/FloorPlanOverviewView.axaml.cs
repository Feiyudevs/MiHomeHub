// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Weather;
using MiHomeHub.ViewModels;
using Path = Avalonia.Controls.Shapes.Path;

namespace MiHomeHub.Views;

/// <summary>
/// 3D 户型总览：内嵌 Three.js 画布始终铺满内容区，原生顶栏浮在网页上方。
/// 设备开关、窗帘开合度都走主界面注入的控制器；网页负责画面与交互，
/// 这里负责方案、层高、昼夜、显示开关和真机状态回读。
/// 它现在是主界面里的一屏（不是独立窗口），进退与「编辑户型」都交给外层的户型工作区。
/// </summary>
public partial class FloorPlanOverviewView : UserControl
{
    private FloorPlanDocument _document;
    private FloorPlanScene _scene;

    // 当前方案：null 表示「默认户型」（%APPDATA%\Feiyu\MiHomeHub\floorplan.json），
    // 否则是方案目录里那个 json 的文件名。选中记进 app.json，下次启动、点「编辑」都还是这套。
    private string? _planName;

    private FloorPlanWebView? _web;
    private bool _webOpened;
    private bool _webLoaded;

    /// <summary>独立实时预览窗模式：只跟着编辑器这一套场景走，不切方案、不进展馆。</summary>
    private bool _livePreview;
    /// <summary>页面还没 loaded 时编辑器又改了：先存着，等页面就绪再补推。</summary>
    private FloorPlanDocument? _livePending;

    /// <summary>编辑器在后台保存的最新场景：等本页重新露出来再热推给网页。</summary>
    private FloorPlanScene? _pendingScene;

    private bool _night = true;
    private bool _showDevices;
    private bool _showLabels;
    private bool _showDoors = true;
    private bool _lock25D;
    private double _ceilingHeight;

    /// <summary>跟随日出日落自动切换昼夜（网页设置里的开关，落盘在 app.json）。</summary>
    private bool _autoTheme;
    /// <summary>自动模式下手动切过一次：到这个时刻（下一次日出 / 日落）之前先按手动的来。</summary>
    private DateTime? _autoThemeOverrideUntil;
    private DateTime _lastAutoThemeCheck = DateTime.MinValue;
    private string _sunriseText = "";
    private string _sunsetText = "";
    /// <summary>昼夜模式：day 白天 / night 夜晚 / auto 跟随日出日落。</summary>
    private string _themeMode = "night";

    private string _deviceSignature = "";
    private string _curtainSignature = "";
    private string _controlSignature = "";
    private string _roomLightsSignature = "";

    private readonly DispatcherTimer _syncTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _bleedTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };

    /// <summary>
    /// 顶栏胶囊两侧至少留出的空档：判断「中间放不放得下」时按这个值收边，
    /// 按钮紧贴着窗口键也不好看。
    /// </summary>
    private const double BarGap = 12;

    /// <summary>胶囊自身的内距与描边：量出来的是里面那排按钮的宽度，补上这一圈才是一整颗胶囊。</summary>
    private const double CapsuleChrome = 10;

    /// <summary>
    /// 收成图标后要还原时多留的余量：约等于最宽的一颗按钮（全开灯 / 全关灯）。
    /// 一是避免刚好卡在边界上来回抖，二是盖住「量宽度时灯控键还没出现」这种情况。
    /// </summary>
    private const double RestoreSlack = 90;

    /// <summary>「图标 + 文字」状态下工具胶囊的自然宽度，按按钮实测后缓存（收成图标时不再更新）。</summary>
    private double _toolbarFullWidth;

    /// <summary>点左上角「返回」：由外层决定退回哪一页。</summary>
    public event EventHandler? BackRequested;

    /// <summary>点顶栏「编辑户型」：外层把户型编辑器那一页推上来。</summary>
    public event EventHandler? EditRequested;

    /// <summary>点方案下拉里的「新建方案」：外层进编辑器开一套空白户型。</summary>
    public event EventHandler? NewPlanRequested;

    /// <summary>
    /// 按 did 批量下发开关：点设备圆点时调用；一个点位可以绑多台真机。
    /// 为空表示当前环境接不到真机，圆点只切换画面状态。
    /// </summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController { get; set; }

    /// <summary>回读真机当前开关态：打开 / 切回预览时把圆点对齐到设备实际状态。</summary>
    public Func<string, bool?>? DevicePowerState { get; set; }

    /// <summary>真机当前亮着灯的房间名：3D 里没绑点位的房间也靠它点亮。</summary>
    public Func<IReadOnlyList<string>>? LitRoomNames { get; set; }

    /// <summary>回读某一路窗帘电机的开合度 0–100；did + siid。</summary>
    public Func<string, int, int?>? CurtainPositionProvider { get; set; }

    /// <summary>按帘层下发窗帘电机：一个帘层可以有多台电机。</summary>
    public Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? CurtainMotorController { get; set; }

    /// <summary>控制器快捷面板描述：按点位图标 + 绑定 did 返回该品类能显示的控件。</summary>
    public Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? DeviceControlProvider { get; set; }

    /// <summary>快捷面板打开时回读真机能力与状态（亮度 / 温度 / 模式…）。</summary>
    public Func<FloorPlanDocument.DeviceDto, Task>? DeviceControlRefresher { get; set; }

    /// <summary>快捷面板一步控制：按 did 列表 + 动作名下发到真机。</summary>
    public Func<IReadOnlyList<string>, string, double, bool, string?, Task<bool>>? DeviceControlController { get; set; }

    public FloorPlanOverviewView()
    {
        InitializeComponent();

        _document = RestoreSavedPlan();
        _scene = _document.ToScene();
        RestoreTogglePrefs();
        // 每次进入 3D 总览默认先跟随自动（昼夜按日出日落、天气按实况），手动切换只在当次生效。
        AppSettingsStore.SetFloorPlanAutoTheme(true);
        _autoTheme = true;
        _night = ComputeAutoNight(DateTime.Now);
        _themeMode = "auto";
        ThemePicker.Options = ThemeModes.Select(m => new OptionItem { Label = m.MenuLabel, ShortLabel = m.ShortLabel, Value = m.Key }).ToList();
        ThemePicker.SelectedValue = _themeMode;
        ThemePicker.Command = new RelayCommand<object>(value =>
        {
            if (value is string mode) SetThemeMode(mode);
        });
        WeatherPicker.Options = WeatherScenes.Select(m => new OptionItem { Label = m.MenuLabel, ShortLabel = m.ShortLabel, Value = m.Key }).ToList();
        _weatherIndex = Math.Max(0, Array.FindIndex(WeatherScenes, item => item.Key == _weatherMode));
        WeatherPicker.SelectedValue = _weatherMode;
        WeatherPicker.Command = new RelayCommand<object>(value =>
        {
            if (value is string mode) SetWeatherMode(mode);
        });

        _ceilingHeight = AppSettingsStore.FloorPlanCeiling;

        _bleedTimer.Tick += (_, _) =>
        {
            _bleedTimer.Stop();
            UpdateTopBleed();
        };

        _syncTimer.Tick += (_, _) =>
        {
            SyncStates();
            ApplyAutoTheme();
            if (_weatherMode == "auto") _ = RefreshAutoWeatherAsync();
        };

        Loaded += (_, _) =>
        {
            UpdateHeader();
            ApplyAutoTheme(force: true);
            if (_weatherMode == "auto") _ = RefreshAutoWeatherAsync(force: true);
            _syncTimer.Start();
            Refresh();
        };

        Unloaded += (_, _) =>
        {
            _syncTimer.Stop();
            _bleedTimer.Stop();
            // 离开这一页就收回 3D 画布，免得原生子窗口压在别的页面上
            if (_web is not null) _web.IsVisible = false;
        };

        SceneHost.SizeChanged += (_, _) =>
        {
            _bleedTimer.Stop();
            _bleedTimer.Start();
        };

        // 顶栏每次都按最新宽度复核一遍：窗口尺寸、演示标记、房间名长短都会影响放不放得下
        LayoutUpdated += (_, _) => UpdateBarDensity();
    }

    /// <summary>
    /// 窗口宽窄决定顶栏胶囊留不留文字：中间放得下「图标 + 文字」就照常显示，
    /// 放不下就收成纯图标（提示照旧），不会再压到右上角的最小化 / 最大化 / 关闭上。
    /// 宽度按按钮实测，不写死断点——胶囊里的文字会随状态变（全开灯 / 全关灯、白天 / 夜晚）。
    /// </summary>
    private void UpdateBarDensity()
    {
        if (BarRoot.Bounds.Width <= 0) return;

        var compact = BarRoot.Classes.Contains("compact");
        if (!compact) CacheToolbarWidth();
        if (_toolbarFullWidth <= 0) return;

        // 中间能给胶囊的位置：整条减去左右两组，两侧再各留一点空档
        var free = BarRoot.Bounds.Width - HeaderGroup.Bounds.Width - WinButtons.Bounds.Width - BarGap * 2;
        // 已经在图标档时多留一点余量才还原，免得刚好卡在边界上来回抖
        var tight = compact
            ? free < _toolbarFullWidth + RestoreSlack
            : free < _toolbarFullWidth;
        if (tight == compact) return;
        BarRoot.Classes.Set("compact", tight);
    }

    /// <summary>
    /// 量一次「图标 + 文字」状态下胶囊的自然宽度：横向 StackPanel 不会压缩子项，
    /// 所以窗口再窄，量到的仍是按钮的真实宽度。
    /// </summary>
    private void CacheToolbarWidth()
    {
        var width = 0.0;
        var count = 0;
        foreach (var child in ToolbarStack.Children)
        {
            if (!child.IsVisible || child.Bounds.Width <= 0) continue;
            width += child.Bounds.Width + child.Margin.Left + child.Margin.Right;
            count++;
        }
        if (count == 0) return;
        _toolbarFullWidth = width + ToolbarStack.Spacing * (count - 1) + CapsuleChrome;
    }

    /// <summary>收起工作区时调用：彻底关掉 3D 画布的 WebView2 和内部浏览器进程，下次进入再重新创建。</summary>
    public void ReleaseCaches()
    {
        _syncTimer.Stop();
        _bleedTimer.Stop();
        DestroyWeb();
    }

    private void DestroyWeb()
    {
        if (_web is null) return;
        var web = _web;
        _web = null;
        _webOpened = false;
        _webLoaded = false;
        web.Shutdown();
        SceneHost.Children.Remove(web);
    }

    /// <summary>每次切回本页都补一次：把隐藏期间的改动推给网页，再对齐一次真机状态。</summary>
    public void Refresh()
    {
        _syncTimer.Start();
        UpdateHeader();
        ApplyAutoTheme(force: true);
        UpdateWeatherUi();
        var web = ShowWeb();
        // 展馆开着时画面还是展馆：编辑器那边推来的户型先记在 _document 里，
        // 等退出展馆时 CloseGallery 再用它切回户型，别在半路把展馆页面顶掉。
        if (_pendingScene is { } scene && !_galleryOpen)
        {
            web.PushScene(scene);
            _pendingScene = null;
        }
        SyncStates(force: true);
        Dispatcher.UIThread.Post(() => UpdateTopBleed(), DispatcherPriority.Render);
    }

    /// <summary>弹窗 / 拖动都要挂在真正的窗口上（本页只是窗口里的一屏）。</summary>
    private Window? HostWindow => TopLevel.GetTopLevel(this) as Window;

    private void OnBackPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    // ===================== 3D 画布 =====================

    /// <summary>3D 画布按需创建：WebView2 子窗口一挂上视觉树就会初始化，等真要显示时才建。</summary>
    private FloorPlanWebView EnsureWeb()
    {
        if (_web is not null) return _web;

        var view = new FloorPlanWebView
        {
            IsVisible = false,
            // 顶部让出顶栏那一整条（WebView2 是原生子窗口，会盖住它下沿抢点击）
            Margin = new Thickness(0, FloorPlanWebBackdrop.TopInset, 0, 0)
        };
        view.LivePreviewMode = _livePreview;
        view.DevicePowerController = DevicePowerController;
        view.DevicePowerState = DevicePowerState;
        view.LitRoomNamesProvider = LitRoomNames;
        view.CurtainMotorController = CurtainMotorController;
        view.CurtainActionRequested = OnWebCurtainActionRequested;
        view.CurtainStateProvider = BuildCurtainStates;
        view.ControlProvider = DeviceControlProvider;
        view.ControlQueryRequested = OnWebControlQueryRequested;
        view.ControlActionRequested = OnWebControlActionRequested;
        view.ViewLoading += (_, _) => OnWebLoading();
        view.ViewLoaded += (_, _) => OnWebLoaded();
        view.ViewToggleChanged += OnWebViewToggleChanged;
        view.CeilingHeightChanged += OnWebCeilingChanged;
        view.AutoThemeChanged += OnWebAutoThemeChanged;
        view.ThemeModeChanged += OnWebThemeModeChanged;
        view.WeatherModeChanged += OnWebWeatherModeChanged;
        view.AutoWeatherChanged += OnWebAutoWeatherChanged;
        view.RealControlChanged += OnWebRealControlChanged;
        view.ExitGalleryRequested += (_, _) =>
        {
            if (_galleryOpen && !_livePreview) CloseGallery();
        };
        SceneHost.Children.Add(view);
        _web = view;
        return view;
    }

    /// <summary>显示 3D 画布：首次进入装载当前方案，之后只做热切换 / 热推。</summary>
    private FloorPlanWebView ShowWeb(Action<FloorPlanWebView>? openFirst = null)
    {
        var web = EnsureWeb();
        web.SetPreviewOnly(_galleryOpen || IsDefaultPlan);

        RefreshSunTexts(DateTime.Now);
        web.SetThemeMode(_themeMode, _night);
        web.SetNight(_night);
        web.SetWeather(_weather, _weatherMode);
        web.SetAutoWeather(_weatherMode == "auto", _autoWeatherDesc, _weather);
        web.SetAutoTheme(_autoTheme, _sunriseText, _sunsetText);
        web.SetDevicesVisible(_showDevices);
        web.SetLabelsVisible(_showLabels);
        web.SetDoorsVisible(_showDoors);
        web.SetLock25D(_lock25D);
        web.SetCeilingHeight(_ceilingHeight);

        if (web.IsVisible) return web;

        if (!_webOpened)
        {
            // 第一次装载：先按底色铺顶栏，等网页把真实背景画出来再叠暗角
            _webLoaded = false;
            TopBleedImage.IsVisible = false;
            TopBleedImage.Opacity = 0;
            UpdateTopBleed(animateBase: false);
            if (openFirst is not null) openFirst(web);
            else if (_livePreview && _document is not null) web.OpenLiveDocument(_document);
            else if (_galleryOpen) web.OpenGallery();
            else web.OpenPlan(CurrentPlanName);
            _webOpened = true;
        }
        else if (!_webLoaded)
        {
            UpdateTopBleed(animateBase: false);
        }

        web.IsVisible = true;
        // WebView2 原生子窗口挂上来的那一下，顶栏空白处容易留一两像素的旧像素，
        // 加载稳定后整块重绘两帧把它刷掉
        _ = RepaintAfterWebAsync();
        return web;
    }

    private void OnWebLoading()
    {
        _webLoaded = false;
        TopBleedImage.IsVisible = false;
        TopBleedImage.Opacity = 0;
        UpdateTopBleed(animateBase: false);
    }

    private void OnWebLoaded()
    {
        _webLoaded = true;
        UpdateTopBleed(animateBase: true);
        // 网页刚把场景重建完：进页面时那批状态会打在空场景上，签名却没变、之后不再推。
        // 清掉签名强制对齐一次，3D 里的设备圆点、窗帘和灯光跟着真机走，而不是停在户型文件里的旧值。
        _deviceSignature = "";
        _controlSignature = "";
        _curtainSignature = "";
        _roomLightsSignature = "";
        SyncStates(force: true);
        // 实时预览窗首屏期间编辑器又改过：页面就绪后把最新那份补推过去
        if (_livePreview && _livePending is not null)
        {
            var pending = _livePending;
            _livePending = null;
            _web?.PushLiveDocument(pending);
        }
    }

    /// <summary>
    /// 把 3D 网页自己的天色续到顶栏让位区：底色先铺满（加载中也对得上），
    /// 真实背景出来后叠上暗角。窗口尺寸 / 昼夜 / 方案切换都会重画这一条。
    /// </summary>
    private void UpdateTopBleed(bool animateBase = true)
    {
        var width = SceneHost.Bounds.Width;
        var height = SceneHost.Bounds.Height;
        if (width < 80 || height < FloorPlanWebBackdrop.TopInset + 80)
        {
            return;
        }

        // 让位区底色要和网页首行对上：夜景是渐变最顶端的 #0D1728（加载遮罩是 #05070D），
        // 白天是 body 的 #3D639F。差一档就会在接缝处露出一条线。
        var baseColor = _night
            ? Color.Parse(_webLoaded ? "#0D1728" : "#05070D")
            : Color.Parse("#3D639F");
        SetTopBleedBase(baseColor, animateBase && _webLoaded);

        if (!_webLoaded)
        {
            TopBleedImage.IsVisible = false;
            return;
        }

        var scaling = VisualRoot?.RenderScaling ?? 1;
        TopBleedImage.Source = FloorPlanWebBackdrop.Render(
            width, height - FloorPlanWebBackdrop.TopInset, _night, scaling);
        TopBleedImage.IsVisible = true;
        if (TopBleedImage.Opacity < 1)
        {
            TopBleedImage.Opacity = 1;
        }
    }

    /// <summary>
    /// 顶栏底色单独一层：昼夜切换时按网页 body 的 0.45s 节奏过渡；
    /// 进入 3D / 加载遮罩顶上时直接换色，免得淡变过程中和页面的瞬间换色错拍。
    /// </summary>
    private void SetTopBleedBase(Color color, bool animate)
    {
        if (!animate)
        {
            var transitions = TopBleedBase.Transitions;
            TopBleedBase.Transitions = null;
            TopBleedBase.Background = new SolidColorBrush(color);
            TopBleedBase.Transitions = transitions;
            return;
        }

        TopBleedBase.Background = new SolidColorBrush(color);
    }

    /// <summary>
    /// 3D 画布按需创建：WebView2 子窗口一挂上视觉树就会初始化，
    /// 所以等真要显示时才建，免得页面刚打开就拿着空目录去初始化。
    /// </summary>
    private async Task RepaintAfterWebAsync()
    {
        await Task.Delay(1200);
        RepaintHard();

        await Task.Delay(1600);
        RepaintHard();
    }

    /// <summary>
    /// 3D 加载完把整块窗口连同原生子窗口一起重画一次：
    /// WebView2 挂上/收起时合成层会留下几个像素的旧像素，只刷 Avalonia 自己不够，
    /// 得让系统把子窗口也一起重画。
    /// </summary>
    private void RepaintHard()
    {
        if (_web?.IsVisible != true) return;
        SceneHost.InvalidateVisual();
        InvalidateVisual();

        if (!OperatingSystem.IsWindows()) return;
        var handle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero) return;
        // RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW；不带 ERASE，免得闪一下
        RedrawWindow(handle.Handle, IntPtr.Zero, IntPtr.Zero, 0x0181);
    }

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr update, IntPtr region, uint flags);

    // ===================== 顶栏 =====================

    private void OnToggleDevicesPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showDevices = !_showDevices;
        SetChipOn(DevicesBtn, _showDevices);
        _web?.SetDevicesVisible(_showDevices);
        AppSettingsStore.SetFloorPlanToggles(_showDevices, _showLabels, _showDoors);
    }

    private void OnToggleLabelsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showLabels = !_showLabels;
        SetChipOn(LabelsBtn, _showLabels);
        _web?.SetLabelsVisible(_showLabels);
        AppSettingsStore.SetFloorPlanToggles(_showDevices, _showLabels, _showDoors);
    }

    /// <summary>顶栏「门」：藏掉门扇和门套，门洞补回一段墙，看起来就是整面墙。</summary>
    private void OnToggleDoorsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _showDoors = !_showDoors;
        SetChipOn(DoorsBtn, _showDoors);
        ToolTip.SetTip(DoorsBtn, _showDoors ? "隐藏门扇和门套，门洞补成一段墙" : "显示门扇和门套");
        _web?.SetDoorsVisible(_showDoors);
        AppSettingsStore.SetFloorPlanToggles(_showDevices, _showLabels, _showDoors);
    }

    /// <summary>3D 网页里切了设备 / 房间名 / 门：顶栏那排胶囊和本机偏好一起跟着变。</summary>
    private void OnWebViewToggleChanged(string key, bool on)
    {
        switch (key)
        {
            case "devices":
                if (_showDevices == on) return;
                _showDevices = on;
                SetChipOn(DevicesBtn, on);
                break;
            case "labels":
                if (_showLabels == on) return;
                _showLabels = on;
                SetChipOn(LabelsBtn, on);
                break;
            case "doors":
                if (_showDoors == on) return;
                _showDoors = on;
                SetChipOn(DoorsBtn, on);
                ToolTip.SetTip(DoorsBtn, on ? "隐藏门扇和门套，门洞补成一段墙" : "显示门扇和门套");
                break;
            default:
                return;
        }

        AppSettingsStore.SetFloorPlanToggles(_showDevices, _showLabels, _showDoors);
    }

    /// <summary>顶栏「2.5D」：把相机锁到固定俯视角度，只能平移和缩放，不能再转。</summary>
    private void OnToggle25DPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _lock25D = !_lock25D;
        SetChipOn(Lock25DBtn, _lock25D);
        ToolTip.SetTip(Lock25DBtn, _lock25D
            ? "已锁定 2.5D 俯仰（俯角 30°），点一下恢复自由俯仰"
            : "锁定 2.5D 俯仰（俯角 30°）：上下角度固定，仍可左右旋转、缩放和平移");
        _web?.SetLock25D(_lock25D);
        AppSettingsStore.SetFloorPlanLock25D(_lock25D);
    }

    private static readonly (string Key, string Label, string MenuLabel, string ShortLabel)[] ThemeModes =
    {
        ("day", "白天", "白天", "白天"),
        ("night", "夜晚", "夜晚", "夜晚"),
        ("auto", "自动", "跟随日出日落", "日出日落"),
    };

    /// <summary>顶栏「昼夜」：白天 / 夜晚 / 跟随日出日落；自动按所在城市日出日落切换。</summary>
    private void SetThemeMode(string mode)
    {
        mode = mode is "day" or "night" or "auto" ? mode : "night";
        _themeMode = mode;
        var auto = mode == "auto";
        if (_autoTheme != auto)
        {
            _autoTheme = auto;
            AppSettingsStore.SetFloorPlanAutoTheme(auto);
        }
        _autoThemeOverrideUntil = null;
        if (auto)
        {
            var now = DateTime.Now;
            RefreshSunTexts(now);
            _night = ComputeAutoNight(now);
        }
        else
        {
            _night = mode == "night";
        }
        UpdateThemeUi();
        _web?.SetThemeMode(_themeMode, _night);
        _web?.SetAutoTheme(_autoTheme, _sunriseText, _sunsetText);
        UpdateTopBleed(animateBase: true);
    }

    private void UpdateThemeUi()
    {
        var auto = _themeMode == "auto";
        if (!Equals(ThemePicker.SelectedValue, _themeMode)) ThemePicker.SelectedValue = _themeMode;
        ToolTip.SetTip(ThemePicker, auto
            ? _sunriseText.Length > 0 && _sunsetText.Length > 0
                ? $"跟随日出日落（日出 {_sunriseText} · 日落 {_sunsetText}），当前{(_night ? "夜晚" : "白天")}"
                : $"跟随日出日落，当前{(_night ? "夜晚" : "白天")}"
            : "选择昼夜：白天 / 夜晚 / 跟随日出日落");
    }

    /// <summary>网页设置菜单里切了「跟随日出日落」：切到自动或退回当前手动模式。</summary>
    private void OnWebAutoThemeChanged(bool on)
    {
        SetThemeMode(on ? "auto" : (_night ? "night" : "day"));
    }

    private void OnWebThemeModeChanged(string mode) => SetThemeMode(mode);

    // ===================== 天气场景（晴 / 雨 / 雪 / 自动） =====================

    private static readonly (string Key, string Label, string MenuLabel, string ShortLabel)[] WeatherScenes =
    {
        ("clear", "晴", "晴天", "晴天"),
        ("rain", "雨", "下雨", "下雨"),
        ("snow", "雪", "下雪", "下雪"),
        ("auto", "自动", "跟随当前天气", "当前天气"),
    };

    /// <summary>顶栏「天气」：默认跟随当前天气，也可手动选晴天 / 下雨 / 下雪。</summary>
    private string _weatherMode = "auto";
    private string _weather = "clear";
    private int _weatherIndex;
    private bool _autoWeatherBusy;
    private DateTime _lastAutoWeatherCheck = DateTime.MinValue;
    private string _autoWeatherDesc = "";

    /// <summary>顶栏「天气」：下拉选择晴天 / 下雨 / 下雪 / 跟随当前天气；自动跟随当前城市实况。</summary>

    private void SetWeatherMode(string mode)
    {
        mode = mode is "clear" or "rain" or "snow" or "auto" ? mode : "clear";
        _weatherMode = mode;
        _weatherIndex = Math.Max(0, Array.FindIndex(WeatherScenes, item => item.Key == mode));
        if (mode == "auto")
        {
            _weather = "clear";
            _autoWeatherDesc = "";
            UpdateWeatherUi();
            _web?.SetWeather(_weather, _weatherMode);
            _ = RefreshAutoWeatherAsync(force: true);
        }
        else
        {
            _weather = mode;
            UpdateWeatherUi();
            _web?.SetWeather(_weather, _weatherMode);
        }
    }

    private void OnWebWeatherModeChanged(string mode) => SetWeatherMode(mode);

    private void OnWebAutoWeatherChanged(bool on)
    {
        SetWeatherMode(on ? "auto" : (_weather is "rain" or "snow" ? _weather : "clear"));
    }

    private void UpdateWeatherUi()
    {
        var mode = WeatherScenes[_weatherIndex];
        if (!Equals(WeatherPicker.SelectedValue, _weatherMode)) WeatherPicker.SelectedValue = _weatherMode;
        if (mode.Key == "auto")
        {
            var current = WeatherScenes.FirstOrDefault(item => item.Key == _weather).Label;
            var desc = _autoWeatherDesc.Length > 0 ? _autoWeatherDesc : current;
            ToolTip.SetTip(WeatherPicker, $"跟随当前天气（当前：{desc}）");
        }
        else
        {
            ToolTip.SetTip(WeatherPicker, $"选择天气：晴天 / 下雨 / 下雪 / 跟随当前天气，当前：{mode.Label}");
        }
        _web?.SetAutoWeather(_weatherMode == "auto", _autoWeatherDesc, _weather);
    }

    /// <summary>自动模式：取当前家庭城市的实况天气（共享天气缓存），把 WMO 代码映射成 晴 / 雨 / 雪。</summary>
    private async Task RefreshAutoWeatherAsync(bool force = false)
    {
        if (_weatherMode != "auto" || _autoWeatherBusy) return;
        var now = DateTime.Now;
        if (!force && now - _lastAutoWeatherCheck < TimeSpan.FromMinutes(5)) return;
        _lastAutoWeatherCheck = now;
        _autoWeatherBusy = true;
        try
        {
            var city = WeatherCityStore.Load(AppSettingsStore.HomeId);
            var forecast = await WeatherData.GetForecastAsync(city.Lat, city.Lon);
            if (forecast is null) return;
            var scene = WeatherSceneFromCode(forecast.CurrentCode);
            var desc = WeatherData.Describe(forecast.CurrentCode);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_weatherMode != "auto") return;
                _autoWeatherDesc = desc;
                if (_weather != scene)
                {
                    _weather = scene;
                    _web?.SetWeather(_weather, _weatherMode);
                }
                UpdateWeatherUi();
            });
        }
        catch
        {
            // 天气拉取失败：保留上一次结果，过一会儿再试
        }
        finally
        {
            _autoWeatherBusy = false;
        }
    }

    private static string WeatherSceneFromCode(int code)
    {
        if (code is 71 or 73 or 75 or 77 or 85 or 86) return "snow";
        if ((code >= 51 && code <= 67) || code is 80 or 81 or 82 || code >= 95) return "rain";
        return "clear";
    }

    /// <summary>
    /// 日出日落自动切换：网页开着时按当前城市坐标与本地时间算昼夜，到点翻主题；
    /// 手动切过一次就先让到下一次日出 / 日落。
    /// </summary>
    private void ApplyAutoTheme(bool force = false)
    {
        // 实时预览窗里也可能改了开关：以落盘值为准
        var saved = AppSettingsStore.FloorPlanAutoTheme;
        if (saved != _autoTheme)
        {
            _autoTheme = saved;
            _autoThemeOverrideUntil = null;
            _themeMode = saved ? "auto" : (_night ? "night" : "day");
            force = true;
        }

        var now = DateTime.Now;
        if (!force && now - _lastAutoThemeCheck < TimeSpan.FromSeconds(15)) return;
        _lastAutoThemeCheck = now;
        RefreshSunTexts(now);

        if (_themeMode == "auto" && _autoTheme)
        {
            if (_autoThemeOverrideUntil is { } until && now < until)
            {
                UpdateThemeUi();
                _web?.SetAutoTheme(_autoTheme, _sunriseText, _sunsetText);
                return;
            }
            _autoThemeOverrideUntil = null;

            var night = ComputeAutoNight(now);
            if (_night != night)
            {
                _night = night;
                _web?.SetNight(_night);
                UpdateTopBleed(animateBase: true);
            }
        }

        UpdateThemeUi();
        _web?.SetThemeMode(_themeMode, _night);
        _web?.SetAutoTheme(_autoTheme, _sunriseText, _sunsetText);
    }

    /// <summary>当前家庭天气城市对应的今日日出日落（本地钟表时间）；极昼极夜时给空串。</summary>
    private void RefreshSunTexts(DateTime now)
    {
        var day = CurrentSunDay(now);
        if (day.AlwaysDay || day.AlwaysNight)
        {
            _sunriseText = "";
            _sunsetText = "";
            return;
        }
        _sunriseText = FormatClock(day.Sunrise);
        _sunsetText = FormatClock(day.Sunset);
    }

    private static SunDay CurrentSunDay(DateTime now)
    {
        var city = WeatherCityStore.Load(AppSettingsStore.HomeId);
        return SunTimes.ForDate(
            DateOnly.FromDateTime(now),
            city.Lat,
            city.Lon,
            TimeZoneInfo.Local.GetUtcOffset(now));
    }

    private static bool ComputeAutoNight(DateTime now) => CurrentSunDay(now).IsNight(now.TimeOfDay);

    private static string FormatClock(TimeSpan time) => $"{(int)time.TotalHours:00}:{time.Minutes:00}";

    /// <summary>下一次日出或日落（本地时间）；极昼极夜没有边界时返回 null。</summary>
    private static DateTime? NextSunBoundary(DateTime now)
    {
        var date = DateOnly.FromDateTime(now);
        var today = CurrentSunDay(now);
        if (today.AlwaysDay || today.AlwaysNight) return null;
        if (today.Sunrise > today.Sunset) return null; // 时区与坐标错位跨午夜时不多算，直接交给下一次轮询

        var sunrise = date.ToDateTime(TimeOnly.FromTimeSpan(today.Sunrise));
        var sunset = date.ToDateTime(TimeOnly.FromTimeSpan(today.Sunset));
        if (now < sunrise) return sunrise;
        if (now < sunset) return sunset;

        var tomorrowDate = date.AddDays(1);
        var city = WeatherCityStore.Load(AppSettingsStore.HomeId);
        var tomorrow = SunTimes.ForDate(
            tomorrowDate,
            city.Lat,
            city.Lon,
            TimeZoneInfo.Local.GetUtcOffset(now.AddDays(1)));
        if (tomorrow.AlwaysDay || tomorrow.AlwaysNight) return null;
        return tomorrowDate.ToDateTime(TimeOnly.FromTimeSpan(tomorrow.Sunrise));
    }

    // ===================== 一键全开 / 全关灯 =====================

    /// <summary>一键灯控正在下发：期间再点先忽略，避免两拨指令打架。</summary>
    private bool _lightsBusy;

    private static bool IsLightPoint(FloorPlanDocument.DeviceDto device) =>
        string.Equals(device.Icon, "Light", StringComparison.OrdinalIgnoreCase);

    /// <summary>灯点位整绑着的真机 did（去重）；没绑机的指示灯只是摆设，不参与下发。</summary>
    private static IReadOnlyList<string> LightDids(IEnumerable<FloorPlanDocument.DeviceDto> lights) =>
        lights.SelectMany(light => light.BoundDids ?? new List<string>())
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>这盏灯现在是不是亮着：真实控制按真机回读，样板间按演示状态。</summary>
    private bool LightIsOn(FloorPlanDocument.DeviceDto light)
    {
        if (!IsDemoOnly && FloorPlanPointState.Power(light.BoundDids, DevicePowerState) is { } actual)
            return actual;
        return light.IsOn;
    }

    /// <summary>顶栏「全开灯 / 全关灯」：只要有灯亮着就切成关灯，全灭才是开灯。</summary>
    private void UpdateLightsChip()
    {
        var lights = _document.Devices.Where(IsLightPoint).ToList();
        var dids = LightDids(lights);
        LightsBtn.IsVisible = lights.Count > 0 && (IsDefaultPlan || dids.Count > 0);

        var anyOn = lights.Any(LightIsOn);
        var label = anyOn ? "全关灯" : "全开灯";
        if (LightsText.Text != label) LightsText.Text = label;
        SetChipOn(LightsBtn, anyOn);
        ToolTip.SetTip(LightsBtn, anyOn ? "一键关掉户型里的所有灯" : "一键打开户型里的所有灯");
    }

    /// <summary>
    /// 一键灯控：个别灯开着也按「关灯」走，全灭时才统一打开。
    /// 样板间只翻网页里的演示状态；真实控制逐台下发，再按真机回读重新对齐按钮。
    /// </summary>
    private async void OnAllLightsPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        var lights = _document.Devices.Where(IsLightPoint).ToList();
        if (lights.Count == 0 || _lightsBusy) return;

        var on = !lights.Any(LightIsOn);

        // 样板间 / 关掉了「控制真实设备」：只改画面里的演示状态，不下发任何真机
        if (IsDemoOnly)
        {
            var demo = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var light in lights)
            {
                light.IsOn = on;
                demo[light.Id] = on;
            }
            _web?.PushDemoStates(demo);
            _web?.NotifyAllLights(on, true);
            UpdateLightsChip();
            return;
        }

        var dids = LightDids(lights);
        if (dids.Count == 0 || DevicePowerController is null) return;

        _lightsBusy = true;
        try
        {
            var ok = await DevicePowerController(dids, on);
            // 有个别灯离线 / 没响应：按真机回读重新对齐圆点、房间亮度和按钮文案
            SyncStates(force: true);
            UpdateLightsChip();
            _web?.NotifyAllLights(on, ok);
        }
        finally
        {
            _lightsBusy = false;
        }
    }

    private void OnEditPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ExitGalleryIfOpen();
        // 编辑器现在是同一个工作区里的另一页：由外层把它推上来，返回时还回到这里
        EditRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnResetPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _web?.ResetView();
    }

    // ===================== 家具体验馆 =====================

    /// <summary>当前看的是家具体验馆（不是用户的某个户型方案）。</summary>
    private bool _galleryOpen;

    /// <summary>顶栏「展馆」：打开 / 收起家具体验馆，和户型共用同一块 3D 画布。</summary>
    private void OnGalleryPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (_galleryOpen) CloseGallery();
        else OpenGallery();
    }

    private void OpenGallery()
    {
        _galleryOpen = true;
        _pendingScene = null;
        GalleryBtn.Classes.Add("on");
        GalleryText.Text = "退出展馆";
        ToolTip.SetTip(GalleryBtn, "退出家具体验馆，回到当前户型");
        SubtitleText.Text = "家具体验馆 · 一览全部家具";
        DemoBadge.IsVisible = false;
        // 展馆里没有设备点位、门和方案：把用不上的胶囊收起来，顶栏只留能用的。
        DevicesBtn.IsVisible = false;
        DoorsBtn.IsVisible = false;
        LightsBtn.IsVisible = false;
        PlanBtn.IsVisible = false;
        EditBtn.IsVisible = false;

        var firstOpen = !_webOpened;
        var web = ShowWeb(view => view.OpenGallery());
        // 首次装载时 ShowWeb 已经代劳；之后每次点进来都要重新把展馆页面推上去。
        if (!firstOpen) web.OpenGallery();
    }

    private void CloseGallery()
    {
        if (!_galleryOpen) return;
        _galleryOpen = false;
        _pendingScene = null;
        ResetGalleryBar();
        UpdateHeader();
        _web?.SetPreviewOnly(IsDefaultPlan);
        if (_document is not null) _web?.SwitchPlan(_document);
    }

    /// <summary>切方案 / 进编辑器之前先把展馆收掉，免得展馆的顶栏状态带到户型上。</summary>
    private void ExitGalleryIfOpen()
    {
        if (!_galleryOpen) return;
        _galleryOpen = false;
        ResetGalleryBar();
    }

    /// <summary>退出展馆后恢复顶栏按钮与文案（灯控键按当前户型里有没有灯重新显隐）。</summary>
    private void ResetGalleryBar()
    {
        GalleryBtn.Classes.Remove("on");
        GalleryText.Text = "展馆";
        ToolTip.SetTip(GalleryBtn, "家具体验馆：一览全部家具家电的 3D 陈列");
        DevicesBtn.IsVisible = true;
        DoorsBtn.IsVisible = true;
        PlanBtn.IsVisible = true;
        EditBtn.IsVisible = true;
        UpdateLightsChip();
    }

    /// <summary>顶栏「方案」：弹出已保存方案列表，点一条就把当前视图原地换成那套户型。</summary>
    private void OnPlanSwitchPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        BuildPlanMenu();
        PlanPopup.IsOpen = PlanPopup.IsOpen != true;
    }

    private void BuildPlanMenu()
    {
        PlanPopupStack.Children.Clear();
        PlanPopupStack.Children.Add(PlanRow("默认户型", null));
        foreach (var (name, _) in FloorPlanDocument.ListPlans())
        {
            PlanPopupStack.Children.Add(PlanRow(name, name));
        }

        // 新建方案垫在清单末尾，和已有方案隔一条细线，点一下就去编辑器开新户型
        PlanPopupStack.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(4, 5),
            Background = new SolidColorBrush(Color.Parse("#1FFFFFFF"))
        });
        PlanPopupStack.Children.Add(NewPlanRow());
    }

    /// <summary>方案下拉里的「新建方案」：加号 + 文字一行，和普通方案行同一档字色，点完交给外层进编辑器。</summary>
    private Control NewPlanRow()
    {
        var plus = new Path
        {
            Data = Geometry.Parse("M12,5 L12,19 M5,12 L19,12"),
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 2.2,
            StrokeLineCap = PenLineCap.Round,
            Stroke = new SolidColorBrush(Color.Parse("#D2FFFFFF"))
        };
        var row = new Border();
        row.Classes.Add("PlanItem");
        row.Child = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 7,
            Children =
            {
                new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { plus } }
                },
                new TextBlock
                {
                    Text = "新建方案",
                    FontSize = 12.5,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            }
        };
        var newPlanLabel = (TextBlock)((StackPanel)row.Child).Children[1];
        newPlanLabel.Classes.Add("PlanLabel");
        row.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            PlanPopup.IsOpen = false;
            NewPlanRequested?.Invoke(this, EventArgs.Empty);
        };
        return row;
    }

    private Control PlanRow(string label, string? planName)
    {
        var current = string.Equals(planName ?? "", _planName ?? "", StringComparison.Ordinal);
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.Classes.Add("PlanLabel");

        var row = new Border();
        row.Classes.Add("PlanItem");
        if (current) row.Classes.Add("on");

        if (planName is null)
        {
            // 默认户型没有文件，不挂删除入口
            row.Child = text;
        }
        else
        {
            var xIcon = new Path
            {
                Data = Geometry.Parse("M6.5,6.5 L17.5,17.5 M17.5,6.5 L6.5,17.5"),
                Width = 24,
                Height = 24,
                Stretch = Stretch.None,
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round
            };
            var deleteHit = new Border
            {
                Child = new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { xIcon } }
                }
            };
            deleteHit.Classes.Add("PlanDel");
            ToolTip.SetTip(deleteHit, "删除方案");
            // 点叉先弹强确认弹窗，勾选确认后才真的删文件
            deleteHit.PointerPressed += async (_, ev) =>
            {
                ev.Handled = true;
                PlanPopup.IsOpen = false;
                await ConfirmAndDeletePlanAsync(planName);
            };

            var copyIcon = new Path
            {
                Data = Geometry.Parse("M9,9 H19 V19 H9 Z M5,15 V5 H15"),
                Width = 24,
                Height = 24,
                Stretch = Stretch.None,
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round
            };
            var copyHit = new Border
            {
                Child = new Viewbox
                {
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    Child = new Panel { Width = 24, Height = 24, Children = { copyIcon } }
                }
            };
            copyHit.Classes.Add("PlanDup");
            ToolTip.SetTip(copyHit, "复制副本");
            copyHit.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                DuplicatePlan(planName);
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            grid.Children.Add(text);
            Grid.SetColumn(copyHit, 1);
            grid.Children.Add(copyHit);
            Grid.SetColumn(deleteHit, 2);
            grid.Children.Add(deleteHit);
            row.Child = grid;
        }

        row.PointerPressed += (_, ev) =>
        {
            ev.Handled = true;
            PlanPopup.IsOpen = false;
            SwitchPlan(planName);
        };
        return row;
    }

    /// <summary>删除方案前先弹强确认弹窗：写明是哪一个方案、删掉会怎样，勾选确认后才删文件。</summary>
    private async Task ConfirmAndDeletePlanAsync(string planName)
    {
        if (HostWindow is not { } owner) return;

        var confirm = new ConfirmDeleteVm("删除户型方案", planName, "本机保存的户型方案", new[]
        {
            "方案里的房间、家具、设备点位和绑定会一并删除",
            "正在使用这套方案时会切回默认户型；删除后无法恢复"
        });
        if (await ConfirmDeleteWindow.AskAsync(owner, confirm))
            DeletePlan(planName);
    }

    /// <summary>给某个方案直接生成一份副本（原名 副本），并切过去看副本。</summary>
    private void DuplicatePlan(string planName)
    {
        try
        {
            var doc = FloorPlanDocument.Load(FloorPlanDocument.PlanPath(planName));
            var copyName = FloorPlanDocument.UniqueCopyPlanName(planName);
            doc.SaveAsPlan(copyName);
            SwitchPlan(copyName);
            BuildPlanMenu();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"复制方案失败：{ex.Message}");
            BuildPlanMenu();
        }
    }

    private void DeletePlan(string planName)
    {
        try
        {
            // 删的是当前这套：先切回默认户型，画面别继续指着已经删掉的方案
            if (string.Equals(planName, _planName, StringComparison.Ordinal)) SwitchPlan(null);

            FloorPlanDocument.RetirePlan(FloorPlanDocument.PlanPath(planName));
            if (string.Equals(AppSettingsStore.FloorPlanPlan, planName, StringComparison.Ordinal))
                AppSettingsStore.SetFloorPlanPlan("");

            BuildPlanMenu();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"删除方案失败：{ex.Message}");
            BuildPlanMenu();
        }
    }

    /// <summary>换方案：读 json → 转场景 → 热推给 3D 画布，机位保持不动。</summary>
    private void SwitchPlan(string? planName)
    {
        ExitGalleryIfOpen();
        try
        {
            var doc = planName is null
                ? FloorPlanDocument.LoadDefault()
                : FloorPlanDocument.Load(FloorPlanDocument.PlanPath(planName));
            _planName = planName;
            AppSettingsStore.SetFloorPlanPlan(planName ?? "");
            _web?.SetPreviewOnly(IsDefaultPlan);
            _deviceSignature = "";
        _controlSignature = "";
            _curtainSignature = "";
            _roomLightsSignature = "";

            _document = doc;
            _scene = doc.ToScene();
            _pendingScene = null;
            UpdateHeader();
            _web?.PushScene(_scene);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"切换方案失败：{ex.Message}");
        }
    }

    /// <summary>当前看的是哪套方案（null = 默认样板间）。</summary>
    public string? CurrentPlanName => _planName;

    /// <summary>默认样板间只做演示：不读真机、不下发任何控制。</summary>
    private bool IsDefaultPlan => _planName is null;

    /// <summary>只演示、不下发真机：默认样板间 / 体验馆，或者网页里关掉了「控制真实设备」。</summary>
    private bool IsDemoOnly => IsDefaultPlan || _web?.RealControlEnabled == false;

    /// <summary>
    /// 编辑器那边换了方案：只更新「当前方案」这个身份与记忆，不动画面——
    /// 场景内容由 ApplyScene 同步，这里只保证下次启动、点「编辑」还是同一套。
    /// </summary>
    public void UsePlanName(string? planName)
    {
        var name = string.IsNullOrWhiteSpace(planName) ? null : planName.Trim();
        if (string.Equals(name, _planName, StringComparison.Ordinal)) return;
        _planName = name;
        AppSettingsStore.SetFloorPlanPlan(name ?? "");
        _web?.SetPreviewOnly(_galleryOpen || IsDefaultPlan);
    }

    /// <summary>启动时恢复上次选的方案；方案文件被删了就把记忆清回「默认户型」。</summary>
    private FloorPlanDocument RestoreSavedPlan()
    {
        var saved = AppSettingsStore.FloorPlanPlan;
        if (saved.Length > 0)
        {
            var path = FloorPlanDocument.PlanPath(saved);
            if (!System.IO.File.Exists(path))
            {
                AppSettingsStore.SetFloorPlanPlan("");
            }
            else
            {
                try
                {
                    _planName = saved;
                    return FloorPlanDocument.Load(path);
                }
                catch
                {
                    // 文件坏了就当没选过，回落默认户型
                    AppSettingsStore.SetFloorPlanPlan("");
                    _planName = null;
                }
            }
        }

        return FloorPlanDocument.LoadDefault();
    }

    /// <summary>启动时恢复顶栏显示开关：设备点位、房间名、门、2.5D 锁定。</summary>
    private void RestoreTogglePrefs()
    {
        _showDevices = AppSettingsStore.FloorPlanShowDevices;
        _showLabels = AppSettingsStore.FloorPlanShowLabels;
        _showDoors = AppSettingsStore.FloorPlanShowDoors;
        _lock25D = AppSettingsStore.FloorPlanLock25D;
        SetChipOn(DevicesBtn, _showDevices);
        SetChipOn(LabelsBtn, _showLabels);
        SetChipOn(DoorsBtn, _showDoors);
        SetChipOn(Lock25DBtn, _lock25D);
        ToolTip.SetTip(DoorsBtn, _showDoors ? "隐藏门扇和门套，门洞补成一段墙" : "显示门扇和门套");
        ToolTip.SetTip(Lock25DBtn, _lock25D
            ? "已锁定 2.5D 俯仰（俯角 30°），点一下恢复自由俯仰"
            : "锁定 2.5D 俯仰（俯角 30°）：上下角度固定，仍可左右旋转、缩放和平移");
    }

    private static void SetChipOn(Border button, bool on)
    {
        if (on)
        {
            if (!button.Classes.Contains("on")) button.Classes.Add("on");
        }
        else
        {
            button.Classes.Remove("on");
        }
    }

    private void UpdateHeader()
    {
        // 展馆有自己的一套顶栏文案：从主界面切回来会重跑这里，别把标题 / 演示标记 / 灯控键改回户型的
        if (_galleryOpen)
        {
            SubtitleText.Text = "家具体验馆 · 一览全部家具";
            DemoBadge.IsVisible = false;
            LightsBtn.IsVisible = false;
            return;
        }

        var subtitle = StripArea(_scene.Subtitle);
        SubtitleText.Text = string.IsNullOrWhiteSpace(subtitle)
            ? _scene.Name
            : $"{_scene.Name} · {subtitle}";
        DemoBadge.IsVisible = IsDefaultPlan;
        ToolTip.SetTip(DevicesBtn, IsDefaultPlan
            ? "显示设备点位，样板间控制仅做演示"
            : "显示设备点位，点圆点直接开关真机");
        UpdateLightsChip();
    }

    /// <summary>
    /// 标题副标题不再挂面积：「90㎡」整段去掉，「96㎡ 三房两厅」只留「三房两厅」；
    /// 去完什么都不剩就只显示方案名。
    /// </summary>
    private static string StripArea(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = Regex.Replace(text, @"\d+(?:\.\d+)?\s*㎡", "");
        cleaned = cleaned.Replace('·', ' ').Replace('•', ' ');
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ");
        return cleaned.Trim(' ', '，', ',', '/', '|', '-', '·', '•');
    }

    // ===================== 层高 =====================

    /// <summary>网页里切了「控制真实设备」：顶栏按钮文案跟着换，重新按开关态对齐一次。</summary>
    private void OnWebRealControlChanged()
    {
        UpdateLightsChip();
        SyncStates(force: true);
    }

    /// <summary>网页设置菜单里拖动了层高：记下新值并落盘，下次打开沿用。</summary>
    private void OnWebCeilingChanged(double height)
    {
        _ceilingHeight = Math.Clamp(height, 1.0, 3.0);
        AppSettingsStore.SetFloorPlanCeiling(_ceilingHeight);
    }

    // ===================== 真机状态同步 =====================

    /// <summary>按 900ms 回读真机：开关态、逐层窗帘开合度与快捷面板描述有变化才推给网页。</summary>
    private void SyncStates(bool force = false)
    {
        // 按钮文案跟着灯的真实状态走，和网页是否露着无关
        UpdateLightsChip();
        if (_web is null || !_web.IsVisible) return;
        // 面板描述是显示信息（未绑定时 Bound=false），演示模式下也推一份，网页照着铺本地演示面板
        PushControlDescriptors(force);
        // 样板间 / 仅界面调试都是纯演示：不轮询真机，也不把任何状态推回网页。
        if (IsDemoOnly) return;

        var states = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var device in _document.Devices)
        {
            if (FloorPlanPointState.Power(device.BoundDids, DevicePowerState) is not { } on) continue;
            device.IsOn = on;
            states[device.Id] = on;
        }

        var deviceSignature = string.Join(
            "|", states.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}:{(pair.Value ? 1 : 0)}"));
        if (states.Count > 0 && (force || deviceSignature != _deviceSignature))
        {
            _deviceSignature = deviceSignature;
            _web.PushStates(states);
        }

        // 真机房间的灯：没绑点位 / 只绑了部分灯的房间也跟着亮，按房间名推给网页
        var litRooms = LitRoomNames?.Invoke() ?? Array.Empty<string>();
        var roomSignature = string.Join(
            "|", litRooms.Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal));
        if (force || roomSignature != _roomLightsSignature)
        {
            _roomLightsSignature = roomSignature;
            _web.PushRoomLights(litRooms);
        }

        var curtains = BuildCurtainStates();
        var curtainSignature = string.Join(
            "|", curtains.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}:{string.Join(",", pair.Value.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key}={l.Value}"))}"));
        if (curtains.Count > 0 && (force || curtainSignature != _curtainSignature))
        {
            _curtainSignature = curtainSignature;
            _web.PushCurtainStates(curtains);
        }
    }

    /// <summary>快捷面板描述有变化才推：每台设备拼一份，签名用序列化后的整份描述比对。</summary>
    private void PushControlDescriptors(bool force)
    {
        var provider = DeviceControlProvider;
        if (provider is null || _web is null) return;

        var controls = new Dictionary<string, FloorPlanDeviceControl>(StringComparer.Ordinal);
        foreach (var device in _document.Devices)
        {
            if (provider(device) is { } control) controls[device.Id] = control;
        }
        if (controls.Count == 0) return;

        var signature = string.Join(
            "|", controls.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}:{JsonSerializer.Serialize(pair.Value)}"));
        if (!force && signature == _controlSignature) return;
        _controlSignature = signature;
        _web.PushControls(controls);
    }

    private string[] BoundDidsOf(FloorPlanDocument.DeviceDto? device) =>
        device?.BoundDids?.Where(did => !string.IsNullOrWhiteSpace(did)).ToArray() ?? Array.Empty<string>();

    /// <summary>网页快捷面板刚打开：按真机回读一次亮度 / 温度 / 模式等面板读数。</summary>
    private async Task OnWebControlQueryRequested(string deviceId)
    {
        if (IsDefaultPlan) return;
        var device = _document.Devices.FirstOrDefault(d => d.Id == deviceId);
        var dids = BoundDidsOf(device);
        if (device is null || dids.Length == 0 || DeviceControlRefresher is null) return;
        await DeviceControlRefresher(device);
    }

    /// <summary>网页快捷面板下发一步控制：交给主视图模型逐台执行，失败让网页把值退回去。</summary>
    private async Task<bool> OnWebControlActionRequested(
        string deviceId,
        string action,
        double number,
        bool flag,
        string? text)
    {
        var device = _document.Devices.FirstOrDefault(d => d.Id == deviceId);
        var dids = BoundDidsOf(device);
        if (dids.Length == 0 || DeviceControlController is null) return false;
        var ok = await DeviceControlController(dids, action, number, flag, text);
        _controlSignature = "";
        _deviceSignature = "";
        _controlSignature = "";
        return ok;
    }

    /// <summary>逐层窗帘开合度：{ 设备 Id: { Blackout: 0-100, Sheer: 0-100 } }。</summary>
    private IReadOnlyDictionary<string, Dictionary<string, int>> BuildCurtainStates()
    {
        var curtains = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var device in _document.Devices)
        {
            if (device.CurtainLayers is not { Count: > 0 }) continue;

            var layers = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var layer in device.CurtainLayers)
            {
                var role = string.Equals(layer.Role, "Sheer", StringComparison.OrdinalIgnoreCase)
                    ? "Sheer"
                    : "Blackout";
                int? percent = null;
                foreach (var motor in layer.Motors)
                {
                    if (string.IsNullOrWhiteSpace(motor.Did)) continue;
                    percent ??= CurtainPositionProvider?.Invoke(motor.Did, motor.Siid);
                }
                layers[role] = Math.Clamp(percent ?? (device.IsOn ? 100 : 0), 0, 100);
            }

            if (layers.Count > 0) curtains[device.Id] = layers;
        }
        return curtains;
    }

    /// <summary>3D 控制卡传进来的帘层动作：找同一台设备 / 同一层，下发电机。</summary>
    private async Task OnWebCurtainActionRequested(
        string deviceId,
        string? role,
        CurtainMotorAction action)
    {
        if (IsDefaultPlan) return;
        var device = _document.Devices.FirstOrDefault(d => d.Id == deviceId);
        if (device?.CurtainLayers is not { Count: > 0 } layers) return;

        IEnumerable<FloorPlanDocument.CurtainLayerDto> selected = layers;
        if (!string.IsNullOrWhiteSpace(role))
        {
            selected = layers.Where(layer =>
                string.Equals(layer.Role, role, StringComparison.OrdinalIgnoreCase));
        }

        var motors = new List<CurtainMotorRef>();
        foreach (var layer in selected)
        {
            foreach (var motor in layer.Motors)
            {
                if (!string.IsNullOrWhiteSpace(motor.Did))
                    motors.Add(new CurtainMotorRef(motor.Did, motor.Siid));
            }
        }

        if (motors.Count == 0 || CurtainMotorController is null) return;
        await CurtainMotorController(motors, action);
    }

    // ===================== 场景同步（编辑器 / 方案） =====================

    /// <summary>
    /// 独立实时预览窗初始化：直接挂上编辑器当前这套场景与方案名，
    /// 不读盘、不写方案记忆、不弹样板间说明；只收起会切走当前方案的入口。
    /// </summary>
    public void EnterLivePreview(string? planName, FloorPlanScene scene)
    {
        _livePreview = true;
        _planName = string.IsNullOrWhiteSpace(planName) ? null : planName.Trim();
        _galleryOpen = false;
        _scene = scene;
        _document = FloorPlanDocument.FromScene(scene);
        _pendingScene = null;
        _livePending = null;
        PlanBtn.IsVisible = false;
        GalleryBtn.IsVisible = false;
        UpdateHeader();
        UpdateThemeUi();
    }

    /// <summary>实时预览窗：编辑器改动后的最新场景，页面就绪就热推（留机位、不亮遮罩）。</summary>
    public void ApplyLiveScene(FloorPlanScene scene)
    {
        if (!_livePreview || scene is null) return;
        _scene = scene;
        _document = FloorPlanDocument.FromScene(scene);
        UpdateHeader();
        _deviceSignature = "";
        _controlSignature = "";
        _curtainSignature = "";
        _roomLightsSignature = "";
        if (_web is null || !_webLoaded)
        {
            _livePending = _document;
            return;
        }
        _livePending = null;
        _web.PushLiveDocument(_document);
    }

    /// <summary>从编辑器返回时推进来的场景：整体换内容并热推给 3D。</summary>
    public void ApplyScene(FloorPlanScene scene) => ApplySceneCore(scene, push: true);

    /// <summary>
    /// 静默同步：编辑器里保存 / 自动保存时用这条，只把内容记下。
    /// 本页可能还在后台，等切回来由 AdoptScene + Refresh 统一热推，
    /// 不在看不见的时候重建 3D 场景。
    /// </summary>
    public void ApplySceneIfOpen(FloorPlanScene scene)
        => ApplySceneCore(scene, push: false);

    /// <summary>从编辑器退回预览时接管最新内容：换数据、留机位，Refresh 里再热推。</summary>
    public void AdoptScene(FloorPlanScene scene)
        => ApplySceneCore(scene, push: false);

    private void ApplySceneCore(FloorPlanScene scene, bool push)
    {
        _scene = scene;
        _document = FloorPlanDocument.FromScene(scene);
        _web?.SetPreviewOnly(_galleryOpen || IsDefaultPlan);
        UpdateHeader();

        if (push && !_galleryOpen)
        {
            _pendingScene = null;
            _web?.PushScene(scene);
        }
        else
        {
            // 展馆开着时网页还在放展品：别把户型推过去顶掉展馆，也不留待推（退出时直接用 _document 切回）
            _pendingScene = _galleryOpen ? null : scene;
        }

        _deviceSignature = "";
        _controlSignature = "";
        _curtainSignature = "";
        _roomLightsSignature = "";
    }

    // ===================== 窗口按钮（工作区盖住了主界面标题栏，这三颗在这里补回来） =====================

    private void OnDragBarPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            ToggleHostMaximize();
            return;
        }
        HostWindow?.BeginMoveDrag(e);
    }

    private void OnMinClick(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) window.WindowState = WindowState.Minimized;
    }

    private void OnMaxClick(object? sender, RoutedEventArgs e) => ToggleHostMaximize();

    // 这一颗「关闭」当返回用：退出预览、回到进入前的那一屏，不直接关软件
    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>最大化和主界面走同一套（自行铺满工作区）；独立预览窗就切自己的窗口状态。</summary>
    private void ToggleHostMaximize()
    {
        if (HostWindow is MainWindow main) main.ToggleMaximize();
        else if (HostWindow is Window window)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
    }
}
