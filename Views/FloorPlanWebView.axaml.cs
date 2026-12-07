// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 内嵌 3D 户型页：工具栏是原生 Avalonia，画布是 WebView2 里的 Three.js 页面。
/// 默认 2.5D 机位（固定俯视、四个正面换向），也可以切成自由 3D。
/// 网页里的设备圆点直接调这里的真机控制，和 2.5D 总览共用同一套下发函数。
/// </summary>
public partial class FloorPlanWebView : UserControl
{
    private FloorPlanDocument? _document;
    private string _planName = "";
    // 户型总览本身就是深色底，3D 页默认也按夜间开，避免深色壳里突然一块浅蓝
    private bool _night = true;
    private bool _devicesOn = true;
    private bool _labelsOn = true;
    private string _cameraMode = "2.5d";

    /// <summary>返回上一页（2.5D 总览）。</summary>
    public event EventHandler? BackRequested;

    /// <summary>按 did 批量下发开关：网页点设备圆点时调用。</summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController { get; set; }

    /// <summary>回读真机开关态：打开页面时把圆点对齐到真机当前状态。</summary>
    public Func<string, bool?>? DevicePowerState { get; set; }

    public FloorPlanWebView()
    {
        InitializeComponent();
        Host.Ready += (_, _) =>
        {
            FallbackPanel.IsVisible = false;
            PushInitialState();
        };
        Host.Failed += (_, message) => ShowFallback(message);
        Host.MessageReceived += OnHostMessage;
    }

    /// <summary>按方案名装载户型；空名走默认户型。每次进入都重写 plan.current.json。</summary>
    public void OpenPlan(string? planName)
    {
        _planName = planName?.Trim() ?? "";
        try
        {
            _document = string.IsNullOrWhiteSpace(_planName)
                ? FloorPlanDocument.LoadDefault()
                : FloorPlanDocument.Load(FloorPlanDocument.PlanPath(_planName));
        }
        catch
        {
            _document = FloorPlanDocument.LoadDefault();
        }

        try
        {
            var assets = FloorPlanWebAssets.EnsureExtracted();
            FloorPlanWebAssets.WriteCurrentPlan(_document, assets);

            Host.AssetsDirectory = assets;
            Host.InitialUrl =
                $"https://{Host.VirtualHost}/index.html?embed=1" +
                $"&camera={_cameraMode}" +
                $"&theme={(_night ? "night" : "day")}" +
                $"&plan=plan.current.json&v={DateTime.Now.Ticks}";

            PlanNameText.Text = string.IsNullOrWhiteSpace(_planName) ? _document.Name : _planName;
            if (Host.IsAvailable) Host.Reload();
        }
        catch (Exception ex)
        {
            ShowFallback($"3D 页面准备失败：{ex.Message}");
        }
    }

    private void PushInitialState()
    {
        Host.PostJson(JsonSerializer.Serialize(new { type = "camera", mode = _cameraMode }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "theme", night = _night }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "devices", on = _devicesOn }));
        Host.PostJson(JsonSerializer.Serialize(new { type = "labels", on = _labelsOn }));
        PushDeviceStates();
    }

    private void PushDeviceStates()
    {
        if (_document is null) return;

        var states = new Dictionary<string, bool>();
        foreach (var device in _document.Devices)
        {
            var did = device.BoundDids?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if (string.IsNullOrWhiteSpace(did)) continue;
            var actual = DevicePowerState?.Invoke(did);
            if (actual is bool on) states[device.Id] = on;
        }

        if (states.Count > 0)
            Host.PostJson(JsonSerializer.Serialize(new { type = "deviceStates", states }));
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
                    PushInitialState();
                    break;
                case "device":
                    await ToggleDeviceAsync(root);
                    break;
            }
        }
        catch
        {
            // 页面发来的消息结构不对：不影响主界面
        }
    }

    private async Task ToggleDeviceAsync(JsonElement root)
    {
        if (_document is null) return;

        var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var on = root.TryGetProperty("on", out var onElement) && onElement.ValueKind == JsonValueKind.True;
        if (string.IsNullOrWhiteSpace(id)) return;

        var device = _document.Devices.FirstOrDefault(d => d.Id == id);
        if (device is null) return;

        var dids = device.BoundDids?
            .Where(did => !string.IsNullOrWhiteSpace(did))
            .ToArray() ?? Array.Empty<string>();

        if (dids.Length > 0 && DevicePowerController is not null)
        {
            var ok = await DevicePowerController(dids, on);
            if (!ok) on = !on;
        }

        device.IsOn = on;
        var states = new Dictionary<string, bool> { [id] = on };
        Host.PostJson(JsonSerializer.Serialize(new { type = "deviceStates", states }));
    }

    private void SetMode(string mode)
    {
        _cameraMode = mode;
        Mode25Button.Classes.Set("on", mode == "2.5d");
        Mode3DButton.Classes.Set("on", mode == "3d");
        Host.PostJson(JsonSerializer.Serialize(new { type = "camera", mode }));
    }

    private void ShowFallback(string message)
    {
        FallbackText.Text = message;
        FallbackPanel.IsVisible = true;
    }

    private void OnBackPressed(object? sender, PointerPressedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnMode25Pressed(object? sender, PointerPressedEventArgs e) => SetMode("2.5d");

    private void OnMode3DPressed(object? sender, PointerPressedEventArgs e) => SetMode("3d");

    private void OnThemePressed(object? sender, PointerPressedEventArgs e)
    {
        _night = !_night;
        Host.PostJson(JsonSerializer.Serialize(new { type = "theme", night = _night }));
    }

    private void OnDevicesPressed(object? sender, PointerPressedEventArgs e)
    {
        _devicesOn = !_devicesOn;
        DevicesButton.Classes.Set("on", _devicesOn);
        Host.PostJson(JsonSerializer.Serialize(new { type = "devices", on = _devicesOn }));
    }

    private void OnLabelsPressed(object? sender, PointerPressedEventArgs e)
    {
        _labelsOn = !_labelsOn;
        LabelsButton.Classes.Set("on", _labelsOn);
        Host.PostJson(JsonSerializer.Serialize(new { type = "labels", on = _labelsOn }));
    }

    private void OnResetPressed(object? sender, PointerPressedEventArgs e)
        => Host.PostJson(JsonSerializer.Serialize(new { type = "reset" }));
}
