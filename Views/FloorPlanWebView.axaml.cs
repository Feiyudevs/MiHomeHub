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
    private FloorPlanDocument? _document;
    private bool _night = true;
    private bool _devicesOn = true;
    private bool _labelsOn = true;
    private bool _doorsOn = true;
    private bool _lock25D;
    private double _ceiling = 2.7;

    /// <summary>默认样板间：只预览动画，任何设备 / 窗帘指令都不落到真机。</summary>
    private bool _previewOnly;

    public bool IsPreviewOnly => _previewOnly;

    /// <summary>网页 JS 已经跑起来（收到过 ready）：可以走热切换，不必整页重载。</summary>
    private bool _pageReady;

    /// <summary>网页遮罩已经淡出、真实画面露出来了（决定圆角底下垫哪一种底色）。</summary>
    private bool _loaded;

    /// <summary>按 did 批量下发开关：网页点设备圆点时调用。</summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController { get; set; }

    /// <summary>回读真机开关态：打开页面时把圆点对齐到真机当前状态。</summary>
    public Func<string, bool?>? DevicePowerState { get; set; }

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

    public FloorPlanWebView()
    {
        InitializeComponent();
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
    /// （底边圆角由网页自己 clip-path 裁，圆角外那一小块由 WebView2 的窗口底色兜，都走不到这里。）
    /// </summary>
    private void UpdateWebBackdrop()
    {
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
                    new GradientStop(Color.Parse("#000212"), 0),
                    new GradientStop(Color.Parse("#0A1226"), 0.26),
                    new GradientStop(Color.Parse("#1A2545"), 0.52),
                    new GradientStop(Color.Parse("#2A3558"), 0.76),
                    new GradientStop(Color.Parse("#3B4A75"), 1),
                },
            }
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#3D639F"), 0),
                    new GradientStop(Color.Parse("#2E4D7F"), 1),
                },
            };
    }

    /// <summary>按方案名装载户型；空名走默认户型。每次进入都重写 plan.current.json。</summary>
    public void OpenPlan(string? planName)
    {
        _document = LoadPlan(planName);
        _previewOnly = string.IsNullOrWhiteSpace(planName);
        _pageReady = false;
        ReloadPage();
    }

    /// <summary>
    /// 3D 页面已经开着时换方案：直接把新户型推给网页，由网页自己先亮加载动画再重建。
    /// 页面还没就绪才退回整页重载。
    /// </summary>
    public void SwitchPlan(FloorPlanDocument document)
    {
        _document = document;
        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            FloorPlanWebAssets.WriteCurrentPlan(document, assets);

            if (_pageReady && Host.IsAvailable)
            {
                PostPlan(document);
                return;
            }

            _pageReady = false;
            ApplyDocument(assets);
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

    private void ApplyDocument(string assets)
    {
        Host.AssetsDirectory = assets;
        Host.SurfaceNight = _night;
        Host.InitialUrl =
            $"https://{Host.VirtualHost}/index.html?embed=1" +
            $"&theme={(_night ? "night" : "day")}" +
            $"&ceiling={_ceiling.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}" +
            $"&plan=plan.current.json&v={DateTime.Now.Ticks}" +
            $"&preview={(_previewOnly ? "1" : "0")}";

        if (Host.IsAvailable) Host.Reload();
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
        Host.PostJson(JsonSerializer.Serialize(new { type = "devices", on = _devicesOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "labels", on = _labelsOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "doors", on = _doorsOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "lock25d", on = _lock25D }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "wallHeight", value = _ceiling }));
        PushDeviceStates();
        if (CurtainStateProvider?.Invoke() is { Count: > 0 } curtains)
            PushCurtainStates(curtains);
    }

    private void PushDeviceStates()
    {
        if (_document is null || _previewOnly) return;

        var states = new Dictionary<string, bool>();
        foreach (var device in _document.Devices)
        {
            var did = device.BoundDids?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if (string.IsNullOrWhiteSpace(did)) continue;
            var actual = DevicePowerState?.Invoke(did);
            if (actual is bool on) states[device.Id] = on;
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
    /// 把逐层窗帘开合度推给网页：{ 设备 Id: { Blackout: 0-100, Sheer: 0-100 } }。
    /// 3D 控制卡点暂停后，靠这份数据停在真实位置，而不是被开关态重新拉回两端。
    /// </summary>
    public void PushCurtainStates(IReadOnlyDictionary<string, Dictionary<string, int>> states)
    {
        if (_previewOnly || states.Count == 0 || !Host.IsAvailable) return;
        Host.PostJson(JsonSerializer.Serialize(new { type = "curtainStates", curtains = states }));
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
                    break;
                case "device":
                    await ToggleDeviceAsync(root);
                    break;
                case "curtain":
                    await CurtainActionAsync(root);
                    break;
                case "viewToggle":
                    HandleViewToggle(root);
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
