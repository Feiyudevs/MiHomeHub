// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 双镜头（双摄）摄像头的镜头切换：详情抽屉、单路独立窗、监控大屏共用一份。
/// <para>
/// 选的是哪颗镜头按 did 记在本机，换窗口 / 重启都照上次的来；
/// 切换＝把画面源里这一路的源地址换到另一颗镜头再重连（同一颗摄像头只有一条 P2P 会话）。
/// 要不要显示切换键按「用户选择 ?? 型号默认」，和云台方向键同一个套路——
/// 云端规格里没有镜头数，型号认不全，不认识的型号用户自己打开就行。
/// </para>
/// </summary>
public partial class CameraLensSwitch : ObservableObject
{
    /// <summary>这台按双镜头处理（用户选择 ?? 型号默认）：切换键才露出来。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Visible))]
    private bool _enabled;

    /// <summary>现在选的是第二颗镜头。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    [NotifyPropertyChangedFor(nameof(SwitchTip))]
    private bool _second;

    public bool Visible => Enabled;

    public string Label => Second ? "镜头 2" : "镜头 1";

    public string SwitchTip => Second ? "切回镜头 1" : "切到镜头 2";

    public Action<string>? Log { get; set; }

    /// <summary>
    /// 宿主提供的重连：停旧流 → 换镜头 → 按新源地址重连（本来没在播就只记选择）。
    /// 换镜头必须夹在停与开之间，旧解码线程才不会把新画面当成「画面中断」。
    /// </summary>
    public Func<bool, Task>? Restart { get; set; }

    private string _did = "";

    /// <summary>换设备（或重新打开）时调用：按这台的设置定开关；镜头选择默认照本机记的来，也可以由宿主指定（桌面监控卡各自选镜头）。</summary>
    public void Configure(MijiaDevice? device, bool? lens = null)
    {
        _did = device?.Did ?? "";
        Enabled = device is { IsCamera: true } &&
                  (AppSettingsStore.GetCameraDualLensChoice(_did) ?? device.IsCameraDualLensDefault);
        Second = lens ?? AppSettingsStore.GetCameraLens(_did);
    }

    /// <summary>
    /// 用户自己决定这台是不是双镜头：型号只给默认值。选择按 did 记在本机。
    /// 关掉时若正停在镜头 2，顺手切回镜头 1，别把画面留在一个切不回去的镜头上。
    /// </summary>
    [RelayCommand]
    private void Toggle()
    {
        if (_did.Length == 0) return;

        var next = !Enabled;
        Enabled = next;
        AppSettingsStore.SetCameraDualLensChoice(_did, next);
        if (!next && Second) _ = SwitchCore(false);
        Log?.Invoke($"双镜头：{(next ? "开" : "关")}（记到本机）");
    }

    /// <summary>镜头 1 ⇄ 镜头 2。</summary>
    [RelayCommand]
    private Task Switch() => SwitchCore(!Second);

    private async Task SwitchCore(bool second)
    {
        if (_did.Length == 0) return;
        Second = second;
        if (Restart is { } restart) await restart(second);
        else CameraGo2Rtc.SetLens(_did, second);
        Log?.Invoke($"镜头切换：{(second ? "镜头 2" : "镜头 1")}");
    }
}