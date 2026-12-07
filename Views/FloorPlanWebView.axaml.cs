// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 内嵌 3D 画布：WebView2 里跑 Three.js 户型页，默认 2.5D 机位。
/// 不是独立页——2.5D 总览点立方体时，直接把它铺在预览画面上，再点一次收回，
/// 顶栏仍然是总览自己的胶囊，不再多一层工具条。
/// </summary>
public partial class FloorPlanWebView : UserControl
{
    private FloorPlanDocument? _document;
    private bool _night = true;
    private bool _devicesOn = true;
    private bool _labelsOn = true;
    private string _cameraMode = "2.5d";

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
        try
        {
            _document = string.IsNullOrWhiteSpace(planName)
                ? FloorPlanDocument.LoadDefault()
                : FloorPlanDocument.Load(FloorPlanDocument.PlanPath(planName));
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

            if (Host.IsAvailable) Host.Reload();
        }
        catch (Exception ex)
        {
            ShowFallback($"3D 页面准备失败：{ex.Message}");
        }
    }

    /// <summary>跟随预览页的夜晚 / 白天主题。</summary>
    public void SetNight(bool night)
    {
        if (_night == night) return;
        _night = night;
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

    /// <summary>2.5d：固定俯视、四向吸附；3d：自由绕看。</summary>
    public void SetCameraMode(string mode)
    {
        _cameraMode = mode;
        Host.PostJson(JsonSerializer.Serialize(new { type = "camera", mode }));
    }

    /// <summary>重置视角（回当前机位）。</summary>
    public void ResetView() => Host.PostJson(JsonSerializer.Serialize(new { type = "reset" }));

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

    private void ShowFallback(string message)
    {
        FallbackText.Text = message;
        FallbackPanel.IsVisible = true;
    }
}
