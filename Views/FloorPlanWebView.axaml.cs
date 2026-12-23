// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 内嵌 3D 画布：WebView2 里跑 Three.js 户型页，自由绕看整屋。
/// 不是独立页——3D 总览直接把它铺在内容区里，顶栏仍然是总览自己的胶囊，
/// 不再多一层工具条。
/// </summary>
public partial class FloorPlanWebView : UserControl
{
    /// <summary>
    /// 底边给卡片圆角让出的高度（DIP）。卡片圆角 20、内层裁剪 19，
    /// 让 22 就能保证圆角弧线整条落在 Avalonia 画的这一侧——原生网页够不到它。
    /// </summary>
    private const double BottomBand = 22;

    private FloorPlanDocument? _document;
    private bool _night = true;
    private string _themeMode = "night";
    private string _weather = "clear";
    private string _weatherMode = "clear";
    private bool _autoWeather;
    private string _autoWeatherDesc = "";
    private string _autoWeatherScene = "clear";
    private bool _devicesOn = true;
    private bool _labelsOn = true;
    private bool _doorsOn = true;
    private bool _lock25D;
    private double _ceiling = 2.7;
    private bool _autoTheme;
    private string _autoThemeSunrise = "";
    private string _autoThemeSunset = "";

    /// <summary>默认样板间：只预览动画，任何设备 / 窗帘指令都不落到真机。</summary>
    private bool _previewOnly;

    public bool IsPreviewOnly => _previewOnly;

    /// <summary>退出 3D 页面时调用：关掉 WebView2 controller，让内部浏览器进程跟着退出。</summary>
    public void Shutdown() => Host.Close();

    /// <summary>网页设置里的「控制真实设备」开关：关掉后只更新画面，任何入口都不下发真机。</summary>
    private bool _realControlEnabled = true;

    public bool RealControlEnabled => _realControlEnabled && !_previewOnly;

    /// <summary>网页里切了「控制真实设备」：通知总览页对齐顶栏按钮与真机回读。</summary>
    public event Action? RealControlChanged;

    /// <summary>当前看的是家具体验馆：页面换成展厅 JSON，顶栏标题也跟着换。</summary>
    private bool _gallery;

    public bool IsGallery => _gallery;

    /// <summary>独立实时预览窗：只读展示、不弹样板间说明、改户型时原地重建场景且保持镜头不动。</summary>
    private bool _livePreview;

    /// <summary>当前页面读的户型文件名：总览 / 展馆 / 实时预览各用各的，互不覆盖。</summary>
    private string _planFile = "plan.current.json";

    /// <summary>网页 JS 已经跑起来（收到过 ready）：可以走热切换，不必整页重载。</summary>
    private bool _pageReady;

    /// <summary>整页重载的序号：连点展馆 / 方案时顶掉前一次还没发出去的导航。</summary>
    private int _reloadSeq;

    /// <summary>网页遮罩已经淡出、真实画面露出来了（决定圆角底下垫哪一种底色）。</summary>
    private bool _loaded;

    /// <summary>按 did 批量下发开关：网页点设备圆点时调用。</summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController { get; set; }

    /// <summary>回读真机开关态：打开页面时把圆点对齐到真机当前状态。</summary>
    public Func<string, bool?>? DevicePowerState { get; set; }

    /// <summary>真机当前亮着灯的房间名：没绑点位 / 只绑了一部分灯的房间也按它点亮。</summary>
    public Func<IReadOnlyList<string>>? LitRoomNamesProvider { get; set; }

    /// <summary>按帘层下发窗帘电机：BLACKOUT / 纱帘各自的开、关、停走这里。</summary>
    public Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? CurtainMotorController { get; set; }

    /// <summary>
    /// 网页窗帘控制卡下发的开 / 停 / 关：交给总览页统一下发电机，
    /// 这样弹窗里的百分比、乐观动画和真机回读保护都能对上。
    /// role 为空表示整帘所有层。
    /// </summary>
    public Func<string, string?, CurtainMotorAction, Task>? CurtainActionRequested { get; set; }

    /// <summary>页面刚就绪时补一份逐层开合度，避免双帘一打开先全展开再被回读拉回。</summary>
    public Func<IReadOnlyDictionary<string, Dictionary<string, int>>>? CurtainStateProvider { get; set; }

    /// <summary>控制器快捷面板描述：按点位图标 + 绑定 did 拼出该品类能显示的控件。</summary>
    public Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? ControlProvider { get; set; }

    /// <summary>快捷面板打开时回读一次真机能力与状态（亮度 / 温度 / 模式…）。</summary>
    public Func<string, Task>? ControlQueryRequested { get; set; }

    /// <summary>快捷面板一步控制：动作名 + 数值 / 开关 / 文本，返回 false 表示下发失败。</summary>
    public Func<string, string, double, bool, string?, Task<bool>>? ControlActionRequested { get; set; }

    /// <summary>网页遮罩顶上来了：顶部让位区先只铺网页底色，别叠暗角。</summary>
    public event EventHandler? ViewLoading;

    /// <summary>网页遮罩开始淡出、真实背景露出来了：顶部让位区跟着叠暗角。</summary>
    public event EventHandler? ViewLoaded;

    /// <summary>
    /// 网页里自己切了设备 / 房间名 / 门（右下角设置菜单）：把新状态回传给总览页，
    /// 顶栏那一排胶囊跟着一起亮灭，不能网页关了顶栏还亮着。
    /// key 为 devices / labels / doors。
    /// </summary>
    public event Action<string, bool>? ViewToggleChanged;

    /// <summary>网页设置菜单里拖动了层高（米）：通知总览页落盘，不回推网页避免来回套娃。</summary>
    public event Action<double>? CeilingHeightChanged;

    /// <summary>网页设置菜单里切了「跟随日出日落」：通知总览页算主题并落盘偏好。</summary>
    public event Action<bool>? AutoThemeChanged;

    /// <summary>网页顶栏切了昼夜模式：day / night / auto。</summary>
    public event Action<string>? ThemeModeChanged;

    /// <summary>网页顶栏切了天气模式：clear / rain / snow / auto。</summary>
    public event Action<string>? WeatherModeChanged;

    /// <summary>网页设置里切了「跟随当前天气」：与天气「自动」档绑定。</summary>
    public event Action<bool>? AutoWeatherChanged;

    /// <summary>展馆说明胶囊尾部点了「退出展馆」：通知总览页收起展馆。</summary>
    public event EventHandler? ExitGalleryRequested;

    /// <summary>实时预览窗：页面按 live=1 起，不弹样板间说明，后面只在原场景上热更新。</summary>
    public bool LivePreviewMode { get; set; }

    public FloorPlanWebView()
    {
        InitializeComponent();
        // 原生网页停在圆角弧线上方一条：让出来的那一块留给卡片自己的圆角
        BottomBandHost.Height = BottomBand;
        Host.Margin = new Thickness(1, 1, 1, 1 + BottomBand);
        UpdateWebBackdrop();
        Host.SurfaceNight = _night;
        Host.Ready += (_, _) =>
        {
            FallbackPanel.IsVisible = false;
            PushInitialState();
        };
        Host.Failed += (_, message) =>
        {
            _pageReady = false;
            ShowFallback(message);
        };
        Host.MessageReceived += OnHostMessage;
    }

    /// <summary>
    /// 垫在 WebView2 下面的底色：网页窗口还没挂出来、或者首帧还没到的这一小段时间露的就是它。
    /// 所以直接照抄网页 body 的背景——夜景是那条竖向渐变，白天是 #3D639F 压暗角后的深蓝；
    /// 网页加载时用加载遮罩的底色，免得先亮一块和整片遮罩对不上。
    /// （底边让位带用 BandNight / BandDay 的实色，和网页最下沿的渐隐色同一个数。）
    /// </summary>
    private void UpdateWebBackdrop()
    {
        BottomBandHost.Background = new SolidColorBrush(_night
            ? FloorPlanWebBackdrop.BandNight
            : FloorPlanWebBackdrop.BandDay);

        if (!_loaded)
        {
            WebBackdrop.Background = new SolidColorBrush(Color.Parse(_night ? "#05070D" : "#3D639F"));
            return;
        }

        WebBackdrop.Background = _night
            ? new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    // 第一档取接缝那一行的实色：网页窗口内缩 1px，露出的就是这 1px 垫色；
                    // 末档必须等于让位带底色，否则网页和带子之间会多出一条 1px 亮线
                    new GradientStop(FloorPlanWebBackdrop.SeamNight, 0),
                    new GradientStop(Color.Parse("#131F36"), 0.24),
                    new GradientStop(Color.Parse("#1B2747"), 0.5),
                    new GradientStop(Color.Parse("#28345A"), 0.76),
                    new GradientStop(FloorPlanWebBackdrop.BandNight, 1),
                },
            }
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(FloorPlanWebBackdrop.SeamDay, 0),
                    new GradientStop(Color.Parse("#3B5C8E"), 0.5),
                    new GradientStop(FloorPlanWebBackdrop.BandDay, 1),
                },
            };
    }

    /// <summary>按方案名装载户型；空名走默认户型。每次进入都重写 plan.current.json。</summary>
    public void OpenPlan(string? planName)
    {
        _document = LoadPlan(planName);
        _previewOnly = string.IsNullOrWhiteSpace(planName);
        _gallery = false;
        _livePreview = false;
        _planFile = "plan.current.json";
        _pageReady = false;
        ReloadPage();
    }

    /// <summary>实时预览窗首屏：直接吃宿主给的最新户型，页面按 live=1 起，不弹样板间说明。</summary>
    public void OpenLiveDocument(FloorPlanDocument document)
    {
        _document = document;
        _gallery = false;
        _livePreview = LivePreviewMode;
        _planFile = "plan.live.json";
        _pageReady = false;
        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            System.IO.File.WriteAllText(System.IO.Path.Combine(assets, _planFile), document.ToJson());
            ApplyDocument(assets);
        }
        catch (Exception ex)
        {
            ShowFallback($"实时预览准备失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 实时预览窗：编辑器每改一下就推一版最新户型，网页不亮遮罩、不重置镜头，原地重建场景。
    /// 页面还没就绪时由总览页先把最新一版存着，等 loaded 再补推。
    /// </summary>
    public void PushLiveDocument(FloorPlanDocument document)
    {
        _document = document;
        if (!_pageReady || !Host.IsAvailable) return;
        using var payload = JsonDocument.Parse(document.ToJson());
        Host.PostJson(JsonSerializer.Serialize(new { type = "livePlan", json = payload.RootElement }));
    }

    /// <summary>
    /// 打开家具体验馆：家具库里的全部品类按展区分区陈列，一比一真实尺寸。
    /// 页面固定只做展示，任何设备 / 窗帘指令都不下发。
    /// </summary>
    public void OpenGallery()
    {
        _gallery = true;
        _previewOnly = true;
        _livePreview = false;
        _planFile = "plan.gallery.json";
        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            var document = FloorPlanDocument.FromScene(FloorPlanSamples.CreateGallery());
            _document = document;
            // 每次进来都重写一份：展品清单跟着家具库走，不缓存旧展馆。
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(assets, _planFile),
                document.ToJson());
            _ = ReloadWithLoadingAsync(assets, gallery: true, "正在搭建家具体验馆");
        }
        catch (Exception ex)
        {
            ShowFallback($"展馆准备失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 3D 页面已经开着时换方案：直接把新户型推给网页，由网页自己先亮加载动画再重建。
    /// 页面还没就绪才退回整页重载。
    /// </summary>
    public void SwitchPlan(FloorPlanDocument document)
    {
        // 从展馆切回户型时整页重载：展厅那套页面级样式（隐藏墙高条、门开关）得一起退掉。
        var wasGallery = _gallery;
        _document = document;
        _gallery = false;
        _livePreview = false;
        _planFile = "plan.current.json";
        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            FloorPlanWebAssets.WriteCurrentPlan(document, assets);

            if (!wasGallery && _pageReady && Host.IsAvailable)
            {
                PostPlan(document);
                return;
            }

            _ = ReloadWithLoadingAsync(assets, gallery: false, "正在加载户型");
        }
        catch (Exception ex)
        {
            ShowFallback($"3D 页面准备失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 总览那边内容换了（编辑器改完 / 自动保存）：把最新场景直接推给网页热的。
    /// 页面还没就绪时 SwitchPlan 会退回整页重载那条路。
    /// </summary>
    public void PushScene(FloorPlanScene scene)
    {
        try
        {
            SwitchPlan(FloorPlanDocument.FromScene(scene));
        }
        catch (Exception ex)
        {
            ShowFallback($"3D 户型同步失败：{ex.Message}");
        }
    }

    private static FloorPlanDocument LoadPlan(string? planName)
    {
        try
        {
            return string.IsNullOrWhiteSpace(planName)
                ? FloorPlanDocument.LoadDefault()
                : FloorPlanDocument.Load(FloorPlanDocument.PlanPath(planName));
        }
        catch
        {
            return FloorPlanDocument.LoadDefault();
        }
    }

    /// <summary>重写当前户型文件并把页面地址换到新版本，然后整页导航。</summary>
    private void ReloadPage()
    {
        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            FloorPlanWebAssets.WriteCurrentPlan(_document!, assets);
            ApplyDocument(assets);
        }
        catch (Exception ex)
        {
            ShowFallback($"3D 页面准备失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 整页重载前先让旧页面把加载遮罩亮出来，等它真的画到屏幕上再开始导航。
    /// 导航提交前旧页面继续显示转圈，不会点了展馆两三秒毫无反应；
    /// 连着点两次时只让最后一次真正重载，避免旧导航把新页面盖回去。
    /// </summary>
    private async Task ReloadWithLoadingAsync(string assets, bool gallery, string text)
    {
        var seq = ++_reloadSeq;
        if (_pageReady && Host.IsAvailable)
        {
            Host.PostJson(JsonSerializer.Serialize(new { type = "reloadStart", text }));
            await Task.Delay(90);
            if (seq != _reloadSeq) return;
        }
        ApplyDocument(assets, gallery);
    }

    private void ApplyDocument(string assets, bool gallery = false)
    {
        _pageReady = false;
        Host.AssetsDirectory = assets;
        Host.SurfaceNight = _night;
        var planFile = _planFile;
        Host.InitialUrl =
            $"https://{Host.VirtualHost}/index.html?embed=1" +
            $"&theme={(_night ? "night" : "day")}" +
            $"&ceiling={_ceiling.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}" +
            $"&plan={planFile}" +
            (gallery ? "&view=gallery" : "") +
            (_livePreview ? "&live=1" : "") +
            $"&v={DateTime.Now.Ticks}" +
            $"&preview={(_previewOnly ? "1" : "0")}";

        if (Host.IsAvailable) Host.Reload();
    }

    /// <summary>
    /// 页面就绪后把当前这份户型推过去（首次装载 / 整页重载后的首屏）。
    /// 实时预览后续的改动仍走 livePlan 热推，这里只管把首屏那份送到位。
    /// </summary>
    private void PushInitialDocument()
    {
        if (_document is null || !Host.IsAvailable) return;
        PostPlan(_document);
    }

    /// <summary>把户型 JSON 作为一条消息推给网页；网页收到后先亮遮罩再重建场景。</summary>
    private void PostPlan(FloorPlanDocument document)
    {
        using var payload = JsonDocument.Parse(document.ToJson());
        Host.PostJson(JsonSerializer.Serialize(new { type = "plan", json = payload.RootElement }));
    }

    /// <summary>默认样板间模式：网页里弹一次预览说明，并锁死「真实控制」开关。</summary>
    public void SetPreviewOnly(bool on)
    {
        if (_previewOnly == on) return;
        _previewOnly = on;
        RealControlChanged?.Invoke();
        if (Host.IsAvailable) Host.PostJson(JsonSerializer.Serialize(new { type = "previewOnly", on }));
    }

    /// <summary>跟随预览页的夜晚 / 白天主题。</summary>
    public void SetNight(bool night)
    {
        if (_night == night) return;
        _night = night;
        UpdateWebBackdrop();
        Host.SurfaceNight = night;
        Host.PostJson(JsonSerializer.Serialize(new { type = "theme", night }));
    }

    /// <summary>昼夜模式与当前实际昼夜：网页顶栏同步高亮 白天 / 夜晚 / 自动。</summary>
    public void SetThemeMode(string mode, bool night)
    {
        var nextMode = mode is "day" or "night" or "auto" ? mode : "night";
        if (_themeMode == nextMode && _night == night) return;
        _themeMode = nextMode;
        if (_night != night)
        {
            _night = night;
            UpdateWebBackdrop();
            Host.SurfaceNight = night;
        }
        Host.PostJson(JsonSerializer.Serialize(new { type = "themeMode", mode = nextMode, night }));
    }

    /// <summary>网页设置里的「跟随日出日落」开关与当天日出日落时刻。</summary>
    public void SetAutoTheme(bool on, string sunrise, string sunset, bool force = false)
    {
        if (!force && _autoTheme == on && _autoThemeSunrise == sunrise && _autoThemeSunset == sunset) return;
        _autoTheme = on;
        _autoThemeSunrise = sunrise;
        _autoThemeSunset = sunset;
        if (Host.IsAvailable)
            Host.PostJson(JsonSerializer.Serialize(new { type = "autoTheme", on, sunrise, sunset }));
    }

    /// <summary>天气场景（实际生效的 clear / rain / snow）与模式（含 auto），供网页顶栏高亮。</summary>
    public void SetWeather(string weather, string? mode = null)
    {
        var next = string.IsNullOrWhiteSpace(weather) ? "clear" : weather;
        var nextMode = string.IsNullOrWhiteSpace(mode) ? _weatherMode : mode;
        if (_weather == next && _weatherMode == nextMode) return;
        _weather = next;
        _weatherMode = nextMode;
        Host.PostJson(JsonSerializer.Serialize(new { type = "weather", weather = next, mode = nextMode }));
    }

    /// <summary>网页设置里的「跟随当前天气」开关、实况描述与解析出的天气场景。</summary>
    public void SetAutoWeather(bool on, string desc, string weather)
    {
        var nextDesc = desc ?? "";
        var nextScene = string.IsNullOrWhiteSpace(weather) ? "clear" : weather;
        if (_autoWeather == on && _autoWeatherDesc == nextDesc && _autoWeatherScene == nextScene) return;
        _autoWeather = on;
        _autoWeatherDesc = nextDesc;
        _autoWeatherScene = nextScene;
        if (Host.IsAvailable)
            Host.PostJson(JsonSerializer.Serialize(new { type = "autoWeather", on, desc = nextDesc, weather = nextScene }));
    }

    /// <summary>跟随预览页的「显示设备」开关。</summary>
    public void SetDevicesVisible(bool on)
    {
        if (_devicesOn == on) return;
        _devicesOn = on;
        Host.PostJson(JsonSerializer.Serialize(new { type = "devices", on }));
    }

    /// <summary>跟随预览页的「显示房间名」开关。</summary>
    public void SetLabelsVisible(bool on)
    {
        if (_labelsOn == on) return;
        _labelsOn = on;
        Host.PostJson(JsonSerializer.Serialize(new { type = "labels", on }));
    }

    /// <summary>跟随预览页的「显示门」开关：门扇和门套一起收，门洞补回一段墙。</summary>
    public void SetDoorsVisible(bool on)
    {
        if (_doorsOn == on) return;
        _doorsOn = on;
        Host.PostJson(JsonSerializer.Serialize(new { type = "doors", on }));
    }

    /// <summary>锁定 / 解锁 2.5D 俯视：锁定时固定机位角度，只允许平移和缩放。</summary>
    public void SetLock25D(bool on)
    {
        if (_lock25D == on) return;
        _lock25D = on;
        Host.PostJson(JsonSerializer.Serialize(new { type = "lock25d", on }));
        PostHint();
    }

    /// <summary>底部操作提示由网页自己画（原生控件会被 WebView2 子窗口盖住）。</summary>
    private void PostHint()
    {
        var text = _lock25D
            ? "2.5D 俯仰已锁定 · 左右拖动旋转 · 滚轮缩放 · 右键平移"
            : "拖动旋转 · 滚轮缩放 · 右键平移 · 点房间名聚焦";
        Host.PostJson(JsonSerializer.Serialize(new { type = "hint", text }));
    }

    /// <summary>3D 层高：墙体、家具、设备按这个高度重新归一化。</summary>
    public void SetCeilingHeight(double height)
    {
        if (Math.Abs(_ceiling - height) < 0.001) return;
        _ceiling = height;
        Host.PostJson(JsonSerializer.Serialize(new { type = "wallHeight", value = height }));
    }

    /// <summary>重置视角（回当前机位）。</summary>
    public void ResetView() => Host.PostJson(JsonSerializer.Serialize(new { type = "reset" }));

    private void PushInitialState()
    {
        Host.PostJson(JsonSerializer.Serialize(new { type = "previewOnly", on = _previewOnly }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "theme", night = _night }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "themeMode", mode = _themeMode, night = _night }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "weather", weather = _weather, mode = _weatherMode }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "devices", on = _devicesOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "labels", on = _labelsOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "doors", on = _doorsOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "lock25d", on = _lock25D }));
        Host.PostJson(JsonSerializer.Serialize(new
        {
            type = "autoTheme",
            on = _autoTheme,
            sunrise = _autoThemeSunrise,
            sunset = _autoThemeSunset,
        }));
        Host.PostJson(JsonSerializer.Serialize(new
        {
            type = "autoWeather",
            on = _autoWeather,
            desc = _autoWeatherDesc,
            weather = _autoWeatherScene,
        }));
        PostHint();
        Host.PostJson(JsonSerializer.Serialize(new { type = "wallHeight", value = _ceiling }));
        PushDeviceStates();
        if (LitRoomNamesProvider is not null) PushRoomLights(LitRoomNamesProvider());
        if (CurtainStateProvider?.Invoke() is { Count: > 0 } curtains)
            PushCurtainStates(curtains);
        PushDeviceControls();
    }

    /// <summary>按当前这份户型把每个点位的快捷面板描述拼齐推给网页。</summary>
    private void PushDeviceControls()
    {
        if (_document is null || ControlProvider is null) return;
        var controls = new Dictionary<string, FloorPlanDeviceControl>(StringComparer.Ordinal);
        foreach (var device in _document.Devices)
        {
            if (ControlProvider(device) is { } control) controls[device.Id] = control;
        }
        PushControls(controls);
    }

    /// <summary>宿主推来的快捷面板描述：控件由宿主按真机规格决定，网页照着铺。</summary>
    public void PushControls(IReadOnlyDictionary<string, FloorPlanDeviceControl> controls)
    {
        if (controls.Count == 0 || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "deviceControls", controls }));
    }

    private void PushDeviceStates()
    {
        if (_document is null || _previewOnly) return;

        var states = new Dictionary<string, bool>();
        foreach (var device in _document.Devices)
        {
            if (FloorPlanPointState.Power(device.BoundDids, DevicePowerState) is not { } on) continue;
            states[device.Id] = on;
        }

        PushStates(states);
    }

    /// <summary>
    /// 把原生侧刚对齐到的真机开关态同步给网页：3D 里的设备圆点、窗帘一起跟着走。
    /// 总览页的 900ms 轮询发现变化时调用，不需要整页重载。
    /// </summary>
    public void PushStates(IReadOnlyDictionary<string, bool> states)
    {
        if (_previewOnly || states.Count == 0 || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "deviceStates", states }));
    }

    /// <summary>
    /// 真机当前亮着灯的房间名：网页据此把没绑点位 / 只绑了部分灯的整间房也点亮。
    /// 空数组也会推（拿来清掉上一套方案留下的房间暖光）。
    /// </summary>
    public void PushRoomLights(IReadOnlyList<string> rooms)
    {
        if (_previewOnly || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "roomLights", rooms }));
    }

    /// <summary>
    /// 把逐层窗帘开合度推给网页：{ 设备 Id: { Blackout: 0-100, Sheer: 0-100 } }。
    /// 3D 控制卡点暂停后，靠这份数据停在真实位置，而不是被开关态重新拉回两端。
    /// </summary>
    public void PushCurtainStates(IReadOnlyDictionary<string, Dictionary<string, int>> states)
    {
        if (_previewOnly || states.Count == 0 || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "curtainStates", curtains = states }));
    }

    /// <summary>
    /// 样板间的一键灯控：灯态已经在宿主侧翻好，这里只把演示状态推给网页，
    /// 不走真机回读那道闸（样板间不轮询真机）。
    /// </summary>
    public void PushDemoStates(IReadOnlyDictionary<string, bool> states)
    {
        if (states.Count == 0 || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "demoStates", states }));
    }

    /// <summary>一键灯控下发完：网页弹一句结果，圆点状态稍后由 deviceStates 对齐。</summary>
    public void NotifyAllLights(bool on, bool ok)
    {
        if (!Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "allLights", on, ok }));
    }

    private async void OnHostMessage(object? sender, string json)
    {
        try
        {
            using var message = JsonDocument.Parse(json);
            var root = message.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            switch (type)
            {
                case "ready":
                    _pageReady = true;
                    PushInitialState();
                    // 首屏户型由宿主直接推过去，网页不再自己读盘：macOS 的 mhh:// 私有协议下
                    // 页面的 fetch 读不到文件，以前会退回网页内置的一居室样张。
                    PushInitialDocument();
                    break;
                case "loading":
                    _loaded = false;
                    UpdateWebBackdrop();
                    ViewLoading?.Invoke(this, EventArgs.Empty);
                    break;
                case "loaded":
                    _loaded = true;
                    UpdateWebBackdrop();
                    ViewLoaded?.Invoke(this, EventArgs.Empty);
                    // 场景刚重建完（首次装载 / 切户型 / 换主题重载）：页面 ready 时推过去的那批
                    // 状态常常早于户型加载、落在空场景上就丢了，这里按本页这份文档再补一次，
                    // 圆点、窗帘和房间灯光立刻回到真机状态，不用等下一次真实变化。
                    PushDeviceStates();
                    if (LitRoomNamesProvider is not null) PushRoomLights(LitRoomNamesProvider());
                    if (CurtainStateProvider?.Invoke() is { Count: > 0 } curtains)
                        PushCurtainStates(curtains);
                    PushDeviceControls();
                    break;
                case "device":
                    await ToggleDeviceAsync(root);
                    break;
                case "realControl":
                {
                    var on = root.TryGetProperty("on", out var onElement) &&
                             onElement.ValueKind == JsonValueKind.True;
                    if (_realControlEnabled != on)
                    {
                        _realControlEnabled = on;
                        RealControlChanged?.Invoke();
                    }
                    break;
                }
                case "exitGallery":
                    ExitGalleryRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case "curtain":
                    await CurtainActionAsync(root);
                    break;
                case "controlQuery":
                {
                    // 快捷面板刚打开：按真机回读一次状态再推一份新的描述
                    var queryId = root.TryGetProperty("id", out var queryIdElement) ? queryIdElement.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(queryId) && ControlQueryRequested is { } query)
                    {
                        await query(queryId);
                        PushDeviceControls();
                    }
                    break;
                }
                case "control":
                    await ControlActionAsync(root);
                    break;
                case "viewToggle":
                    HandleViewToggle(root);
                    break;
                case "autoTheme":
                {
                    var on = root.TryGetProperty("on", out var autoOnElement) &&
                             autoOnElement.ValueKind == JsonValueKind.True;
                    AutoThemeChanged?.Invoke(on);
                    break;
                }
                case "themeMode":
                {
                    var mode = root.TryGetProperty("mode", out var modeElement) ? modeElement.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(mode)) ThemeModeChanged?.Invoke(mode);
                    break;
                }
                case "weatherMode":
                {
                    var mode = root.TryGetProperty("mode", out var modeElement) ? modeElement.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(mode)) WeatherModeChanged?.Invoke(mode);
                    break;
                }
                case "autoWeather":
                {
                    var on = root.TryGetProperty("on", out var autoWeatherOn) &&
                             autoWeatherOn.ValueKind == JsonValueKind.True;
                    AutoWeatherChanged?.Invoke(on);
                    break;
                }
                case "wallHeight":
                    if (root.TryGetProperty("value", out var heightElement) &&
                        heightElement.ValueKind == JsonValueKind.Number)
                    {
                        var height = Math.Clamp(heightElement.GetDouble(), 1.0, 3.0);
                        if (Math.Abs(_ceiling - height) >= 0.001)
                        {
                            _ceiling = height;
                            CeilingHeightChanged?.Invoke(height);
                        }
                    }
                    break;
            }
        }
        catch
        {
            // 页面发来的消息结构不对：不影响主界面
        }
    }

    /// <summary>
    /// 网页设置菜单里切了显示开关：先对齐本页缓存的开关态（下次重新装载不会把旧值推回去），
    /// 再通知总览页顶栏。这里不再回推网页，避免来回套娃。
    /// </summary>
    private void HandleViewToggle(JsonElement root)
    {
        var key = root.TryGetProperty("key", out var keyElement) ? keyElement.GetString() : null;
        var on = root.TryGetProperty("on", out var onElement) && onElement.ValueKind == JsonValueKind.True;
        switch (key)
        {
            case "devices":
                _devicesOn = on;
                break;
            case "labels":
                _labelsOn = on;
                break;
            case "doors":
                _doorsOn = on;
                break;
            default:
                return;
        }
        ViewToggleChanged?.Invoke(key, on);
    }

    private async Task ToggleDeviceAsync(JsonElement root)
    {
        if (_document is null) return;

        var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var on = root.TryGetProperty("on", out var onElement) && onElement.ValueKind == JsonValueKind.True;
        if (string.IsNullOrWhiteSpace(id)) return;

        var device = _document.Devices.FirstOrDefault(d => d.Id == id);
        if (device is null) return;
        await SetDevicePowerAsync(device, on);
    }

    /// <summary>把一个点位的总开关下发到真机（样板间只改本地演示态），结果同步推回网页。</summary>
    private async Task SetDevicePowerAsync(FloorPlanDocument.DeviceDto device, bool on)
    {
        var id = device.Id;

        // 默认样板间：只回写本地演示状态，不碰任何真机。
        if (_previewOnly)
        {
            device.IsOn = on;
            Host.PostJson(JsonSerializer.Serialize(new
            {
                type = "deviceStates",
                states = new Dictionary<string, bool> { [id] = on },
            }));
            return;
        }

        var dids = device.BoundDids?
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .ToArray() ?? Array.Empty<string>();

        // 窗帘点位按帘层下发：双层帘的布帘 + 纱帘电机一起开 / 关，
        // 比只按第一个 did 发电源开关更贴近帘层控制。
        var motors = new List<CurtainMotorRef>();
        foreach (var layer in device.CurtainLayers ?? new List<FloorPlanDocument.CurtainLayerDto>())
        {
            foreach (var motor in layer.Motors)
            {
                if (!string.IsNullOrWhiteSpace(motor.Did))
                    motors.Add(new CurtainMotorRef(motor.Did, motor.Siid));
            }
        }

        if (motors.Count > 0 && CurtainMotorController is not null)
        {
            var ok = await CurtainMotorController(
                motors,
                on ? CurtainMotorAction.Open : CurtainMotorAction.Close);
            if (!ok) on = !on;
        }
        else if (dids.Length > 0 && DevicePowerController is not null)
        {
            var ok = await DevicePowerController(dids, on);
            if (!ok) on = !on;
        }

        device.IsOn = on;
        var states = new Dictionary<string, bool> { [id] = on };
        Host.PostJson(JsonSerializer.Serialize(new { type = "deviceStates", states }));
    }

    /// <summary>
    /// 控制器快捷面板的一步控制：power 复用总开关，其余按动作名交给宿主逐台下发。
    /// 成功后把最新的面板描述推回去，失败则把圆点 / 面板值拉回真机读数。
    /// </summary>
    private async Task ControlActionAsync(JsonElement root)
    {
        if (_document is null) return;

        var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var action = root.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(action)) return;

        var device = _document.Devices.FirstOrDefault(d => d.Id == id);
        if (device is null) return;

        // 样板间 / 网页里关掉了「控制真实设备」：只做本地演示，不下发任何真机。
        if (!RealControlEnabled) return;

        if (action == "power")
        {
            var on = root.TryGetProperty("on", out var onElement) && onElement.ValueKind == JsonValueKind.True;
            await SetDevicePowerAsync(device, on);
            return;
        }

        double number = 0;
        bool flag = false;
        string? text = null;
        if (root.TryGetProperty("value", out var valueElement))
        {
            if (valueElement.ValueKind == JsonValueKind.Number) number = valueElement.GetDouble();
            else if (valueElement.ValueKind == JsonValueKind.True) flag = true;
            else if (valueElement.ValueKind == JsonValueKind.String) text = valueElement.GetString();
        }
        if (root.TryGetProperty("flag", out var flagElement) &&
            (flagElement.ValueKind == JsonValueKind.True || flagElement.ValueKind == JsonValueKind.False))
            flag = flagElement.GetBoolean();
        if (root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
            text = textElement.GetString();

        var dids = device.BoundDids?
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .ToArray() ?? Array.Empty<string>();
        if (dids.Length == 0 || ControlActionRequested is null) return;

        await ControlActionRequested(id, action, number, flag, text);
        // 下发后模型里的读数已经更新（失败也回拨过），推一份新的描述与状态让面板对齐
        PushDeviceControls();
        PushDeviceStates();
    }

    /// <summary>
    /// 3D 窗帘控制卡：open / pause / close，role 为空表示布帘 + 纱帘一起。
    /// 只负责下发电机，开合度由总览页的轮询回读后再推回网页。
    /// </summary>
    private async Task CurtainActionAsync(JsonElement root)
    {
        if (_document is null) return;

        var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var actionText = root.TryGetProperty("action", out var actionElement)
            ? actionElement.GetString()
            : null;
        var role = root.TryGetProperty("role", out var roleElement) &&
                   roleElement.ValueKind == JsonValueKind.String
            ? roleElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(id)) return;
        // 默认样板间：窗帘只走网页本地动画，不下发电机。
        if (_previewOnly) return;

        CurtainMotorAction? action = actionText?.ToLowerInvariant() switch
        {
            "open" => CurtainMotorAction.Open,
            "pause" => CurtainMotorAction.Pause,
            "close" => CurtainMotorAction.Close,
            _ => null,
        };
        if (action is null) return;

        // 优先复用总览页的帘层控制：它会先按真机状态设好本地动画和暂停保护。
        if (CurtainActionRequested is { } request)
        {
            await request(id, role, action.Value);
            return;
        }

        var device = _document.Devices.FirstOrDefault(d => d.Id == id);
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
        await CurtainMotorController(motors, action.Value);
    }

    private void ShowFallback(string message)
    {
        FallbackText.Text = message;
        FallbackPanel.IsVisible = true;
    }
}
