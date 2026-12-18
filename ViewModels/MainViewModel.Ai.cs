// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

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
        AiChat.Attach(BuildAiSnapshot, () => _client, Log, () => OpenAiSettingsCommand.Execute(null),
                      () => LoadScenesAsync(), () => OpenAiSpeechSettingsCommand.Execute(null),
                      (camera, ct) => CameraFrameGrabber.CaptureAsync(this, camera, ct));
        AiChatHost.Open(AiChat);
    }

    /// <summary>
    /// 设备详情页的「问 AI」：打开 AI 面板并直接问这台设备的型号、规格与能做什么。
    /// 也可以当作普通对话接着追问；设备清单与规格工具由 AI 自己调。
    /// </summary>
    public void AskAiAboutDevice(MijiaDevice device)
    {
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
        // 打开设置会把分栏复位到「通用」，所以先开门再切到 AI
        IsSettingsOpen = true;
        SettingsTab = 4;
        AiSettingsSection = 0;
        Ai.SyncFromActive();
        Speech.Reload();
    }

    /// <summary>语音没配时的「去设置」：落到 AI 分栏的语音识别页。</summary>
    [RelayCommand]
    private void OpenAiSpeechSettings()
    {
        IsSettingsOpen = true;
        SettingsTab = 4;
        AiSettingsSection = 1;
        Ai.SyncFromActive();
        Speech.Reload();
    }

    /// <summary>面板发问时拍一张快照：设备与场景都是当前家庭的展示对象，实时状态仍由工具现读。</summary>
    private AiHomeSnapshot BuildAiSnapshot()
    {
        var home = SelectedHome?.Name ?? "";
        var scenes = SceneItems.Concat(AutomationItems)
                               .Select(item => item.Scene)
                               .ToList();
        return new AiHomeSnapshot(home, _allDevices.ToList(), scenes)
        {
            HomeId = SelectedHome?.Id ?? "",
        };
    }
}
