// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// AI 助手的接线：把主界面已有的设备表、场景表与云端客户端交给面板。
/// 面板自己不认识 MijiaClient，也不碰主窗口；关掉窗口只收面板，不影响设备轮询。
/// </summary>
public partial class MainViewModel
{
    /// <summary>会话留在主视图模型上：关掉面板再打开，上一轮上下文还在。</summary>
    public AiChatVm AiChat { get; } = new();

    [RelayCommand]
    private void OpenAiChat()
    {
        // AI 小爱管家属于开发模式入口：未开启开发模式时按钮、问 AI 与 Ctrl+K 都不生效
        if (!DeveloperEntriesVisible) return;
        AiChat.Attach(BuildAiSnapshot, () => _client, Log, () => OpenAiSettingsCommand.Execute(null),
                      () => LoadScenesAsync(),
                      (camera, ct) => CameraFrameGrabber.CaptureAsync(this, camera, ct),
                      (camera, request, capture, ct) => CameraPtzAction.RunAsync(this, camera, request, capture, ct));
        DismissAiButlerNewDot();
        AiChatHost.Open(AiChat);
    }

    /// <summary>
    /// 户型编辑器顶栏的「AI 生成」：打开 AI 小爱管家并切到专属的「3D Home」标签，
    /// 之后的生成 / 修改都通过 <see cref="Services.FloorPlanAi.FloorPlanAiBridge"/> 直接作用在编辑器里的方案上。
    /// </summary>
    public void OpenFloorPlanAiChat()
    {
        if (!DeveloperEntriesVisible) return;
        AiChat.Attach(BuildAiSnapshot, () => _client, Log, () => OpenAiSettingsCommand.Execute(null),
                      () => LoadScenesAsync(),
                      (camera, ct) => CameraFrameGrabber.CaptureAsync(this, camera, ct),
                      (camera, request, capture, ct) => CameraPtzAction.RunAsync(this, camera, request, capture, ct));
        AiChat.StartFloorPlanConversation();
        AiChatHost.Open(AiChat);
    }

    /// <summary>系统入口「语音输入法」（多步快捷键里用到）：小爱同学面板开着时开关它的语音输入，否则拉起小爱管家并开关一次收音。</summary>
    public void ToggleVoiceInputFromEntry()
    {
        if (!DeveloperEntriesVisible) return;
        if (IsVoiceOpen || IsVoicePopupOpen)
        {
            _ = ToggleVoiceDictationAsync();
            return;
        }

        OpenAiChat();
        AiChat.ToggleHotkeyDictation();
    }

    /// <summary>
    /// 设备详情页的「问 AI」：打开 AI 面板并直接问这台设备的型号、规格与能做什么。
    /// 也可以当作普通对话接着追问；设备清单与规格工具由 AI 自己调。
    /// </summary>
    public void AskAiAboutDevice(MijiaDevice device)
    {
        if (!DeveloperEntriesVisible) return;
        Log($"【AI】设备详情页问 AI：{device.Name}");
        OpenAiChat();
        var where = string.IsNullOrWhiteSpace(device.RoomName) ? "" : $"（{device.RoomName}）";
        _ = AiChat.AskTextAsync($"帮我查一下「{device.Name}」{where}是什么型号、规格，以及能控制哪些功能");
    }

    /// <summary>设备详情抽屉里的「问 AI」按钮：拿当前抽屉设备直接问。</summary>
    [RelayCommand]
    private void AskAiAboutDrawerDevice()
    {
        if (DrawerDevice is { } device) AskAiAboutDevice(device);
    }

    /// <summary>面板里的「去配置」直接落到设置的 AI 分栏，不用再自己找。</summary>
    [RelayCommand]
    private void OpenAiSettings()
    {
        if (!DeveloperEntriesVisible) return;
        // 打开设置会把分栏复位到「通用」，所以先开门再切到 AI
        IsSettingsOpen = true;
        SettingsTab = 5;
        AiSettingsSection = 0;
        Ai.SyncFromActive();
        Speech.Reload();
    }

    /// <summary>
    /// 面板发问时拍一张快照：设备与场景都是当前家庭的展示对象，实时状态仍由工具现读。
    /// 开着「监控显示所有家庭」时，其他家庭的摄像头单独挂在 <see cref="AiHomeSnapshot.ExtraCameras"/> 上只供看画面。
    /// </summary>
    private AiHomeSnapshot BuildAiSnapshot()
    {
        var home = SelectedHome?.Name ?? "";
        var scenes = SceneItems.Concat(AutomationItems)
                               .Select(item => item.Scene)
                               .ToList();
        IReadOnlyList<(MijiaDevice Device, string HomeName)> extraCameras = CameraWallAllHomes
            ? _extraSourceDevices
                .Where(d => d.IsCamera && !IsDeletedDevice(d))
                .Select(d => (Device: d, HomeName: HomeLabelOf(d)))
                .ToList()
            : [];
        return new AiHomeSnapshot(home, _allDevices.Where(d => !IsDeletedDevice(d)).ToList(), scenes)
        {
            HomeId = SelectedHome?.Id ?? "",
            ExtraCameras = extraCameras,
        };
    }
}
