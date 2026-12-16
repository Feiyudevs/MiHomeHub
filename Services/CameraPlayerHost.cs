// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>
/// 实时画面独立窗的宿主：<b>一台摄像头一扇窗</b>，按 did 登记，可以同时开好几扇。
/// <para>
/// 每扇窗自己有 <see cref="CameraPlayerVm"/>（自己取流、解码、出声、录像），
/// 所以关掉详情抽屉、换设备、折叠桌面监控卡都不会把这扇窗带走；
/// 窗关掉也只停它自己那一台，别的窗和抽屉里的画面不受影响。
/// 同一个摄像头在哪儿点「放大」都回到同一扇已开的窗，不会重复解一路。
/// </para>
/// </summary>
/// <summary>告警迷你窗下沿那一行（摄像头名字 + 时间与事件）和「查看详情」的去处。</summary>
public sealed record CameraAlertNotice(string Head, string Body, Action? Detail);

public static class CameraPlayerHost
{
    private static readonly Dictionary<string, CameraPlayerWindow> Windows = new(StringComparer.Ordinal);

    /// <summary>窗口集合变了（开了 / 关了）：抽屉与桌面卡据此决定小画面要不要让位。</summary>
    public static event Action? Changed;

    public static bool IsOpenFor(string? did) => did is { Length: > 0 } && Windows.ContainsKey(did);

    public static int Count => Windows.Count;

    /// <summary>
    /// 打开（或唤起）这台摄像头的窗。后续告警复用迷你窗，更新事件并按需重试。
    /// 调用方负责把自己那边的小画面停掉，避免同一个摄像头解两路。
    /// <paramref name="startMuted"/> 为空时按全局「打开时静音」；从监控大屏放大时传这一格当前的状态。
    /// <paramref name="secondLens"/> 从大屏「镜头 2」那格放大时传 true：窗里就播第二颗镜头。
    /// <paramref name="alert"/> 非空时按告警迷你窗开：小尺寸、只留画面 + 一行事件 + 查看详情。
    /// </summary>
    public static void Open(MainViewModel main, MijiaDevice device, bool? startMuted = null, bool secondLens = false,
        CameraAlertNotice? alert = null)
    {
        if (string.IsNullOrEmpty(device.Did)) return;

        // 一台摄像头只开一扇窗：已经在开就直接唤起。镜头不同也不另开（两路同屏是在大屏里，
        // 窗里两扇抢同一条会话只会互相踢）
        if (Windows.TryGetValue(device.Did, out var existing))
        {
            if (alert != null)
            {
                if (existing.DataContext is CameraPlayerVm { IsAlertMini: true, IsReview: false } mini)
                {
                    // 更新下沿信息、详情目标和关闭倒计时。正在播放时不动会话。
                    existing.ShowAlert(alert);
                    mini.RetryFailedAlert(device);
                }
                else
                {
                    // 用户可能正在看回放，或主动停了实时画面。告警不能替用户切回直播。
                    existing.BringToFront();
                }
                return;
            }
            if (existing.DataContext is CameraPlayerVm existingVm && existingVm.IsReview) existingVm.ShowLive();
            existing.ShowCentered();
            return;
        }

        var did = device.Did;
        var vm = new CameraPlayerVm(device, main.Log, main.CameraMuteOnOpen, startMuted,
            () => main.CamerasForWall);
        vm.SecondLens = secondLens;
        var window = new CameraPlayerWindow { DataContext = vm };
        Windows[did] = window;
        // 回看里换一台：窗口不重开，就地换设备（见 SwitchReviewDevice）
        vm.SwitchCamera = target => SwitchReviewDevice(window, main, target);

        window.Closed += (_, _) =>
        {
            Unregister(window);
            // 窗关掉：这一路自己的解码、声音、录像一起收掉（录到一半的先落盘）
            vm.Dispose();
            Changed?.Invoke();
        };

        // 开第二扇往后错一点落位，多开的窗不会正好叠死在同一处；告警弹的迷你窗按设置落角
        if (alert != null) window.ShowAlert(alert);
        else window.ShowCentered((Windows.Count - 1) * 28);
        // 先把「让位」通知出去（详情 / 桌面卡停掉自己那一路），窗再开始取流，同一台只解一路
        Changed?.Invoke();
        _ = vm.StartCameraLive();
    }

    /// <summary>
    /// 在这台摄像头的同一扇窗里打开回看。窗还没开就先建窗，但不开实时流；
    /// 已经开着就只切内容，不另开一扇回看窗。
    /// </summary>
    /// <paramref name="focusEvent">非空时打开云回看后自动定位到这条事件并播放。</paramref>
    public static void OpenReview(MainViewModel main, MijiaDevice device, CameraReviewMode mode,
        CameraCloudEvent? focusEvent = null)
    {
        if (string.IsNullOrEmpty(device.Did)) return;

        if (Windows.TryGetValue(device.Did, out var existing))
        {
            if (existing.DataContext is CameraPlayerVm vm) vm.EnterReview(mode, focusEvent);
            existing.ShowCentered();
            return;
        }

        var did = device.Did;
        var player = new CameraPlayerVm(device, main.Log, main.CameraMuteOnOpen,
            cameras: () => main.CamerasForWall);
        var window = new CameraPlayerWindow { DataContext = player };
        Windows[did] = window;
        // 回看里的摄像头下拉：换一台就地换，不重开窗口
        player.SwitchCamera = target => SwitchReviewDevice(window, main, target);

        window.Closed += (_, _) =>
        {
            Unregister(window);
            player.Dispose();
            Changed?.Invoke();
        };

        player.EnterReview(mode, focusEvent);
        window.ShowCentered((Windows.Count - 1) * 28);
        Changed?.Invoke();
    }

    /// <summary>
    /// 设置里改了告警小窗的屏幕 / 角落 / 边距：桌面上已经开着的告警小窗全部当场挪过去，
    /// 不用等下一次告警。所有窗读同一份设置，落点自然一致。
    /// </summary>
    public static void ApplyAlertPlacement()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyAlertPlacement);
            return;
        }

        foreach (var window in Windows.Values) window.ApplyAlertPlacement();
    }

    /// <summary>按设备关窗。</summary>
    public static void CloseFor(string? did)
    {
        if (did is not { Length: > 0 }) return;
        if (Windows.TryGetValue(did, out var window)) window.Close();
    }

    /// <summary>收掉所有告警迷你窗（关掉告警提醒时用）；用户自己开的播放窗 / 回看窗不动。</summary>
    public static void CloseAlerts()
    {
        var alerts = Windows.Values
            .Where(w => w.DataContext is CameraPlayerVm { IsAlertMini: true })
            .ToList();
        foreach (var window in alerts) window.Close();
    }

    /// <summary>
    /// 回看窗里换一台摄像头：同一扇窗就地换设备、重建回看内容，仍停在原来的云 / SD 模式。
    /// <para>
    /// 目标那台已经有一扇窗开着（实时或回看）时不另解一路：把那扇唤起并按同一模式切过去，
    /// 当前这扇收掉——一台摄像头始终只有一扇窗。
    /// </para>
    /// </summary>
    private static void SwitchReviewDevice(CameraPlayerWindow window, MainViewModel main, string did)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (window.DataContext is not CameraPlayerVm vm) return;
        if (string.Equals(did, vm.Did, StringComparison.Ordinal)) return;

        if (main.CameraByDid(did) is not { } target) return;

        var mode = vm.Review is { IsSd: true } ? CameraReviewMode.Sd : CameraReviewMode.Cloud;

        if (Windows.TryGetValue(did, out var existing) && !ReferenceEquals(existing, window))
        {
            if (existing.DataContext is CameraPlayerVm opened) opened.EnterReview(mode);
            existing.ShowCentered();
            // 当前这扇已经没有意义：那台的窗已经在了，收掉它，别留两扇看同一台
            window.Close();
            main.Log(target.Name + " 回看已在另一扇窗口打开，切到那一扇");
            return;
        }

        // 先摘掉旧 did 的登记再换设备：换完 vm.Did 就是新那台了
        var previousDid = vm.Did;
        Windows.Remove(previousDid);
        vm.SwitchDevice(target, mode);
        Windows[target.Did] = window;
        main.Log($"回看窗口已切换到 {target.Name}（{(mode == CameraReviewMode.Cloud ? "云回看" : "SD 卡")}）");
        Changed?.Invoke();
    }

    /// <summary>按窗口实例注销：回看里换设备后，登记用的 did 已经不是开窗时那个了。</summary>
    private static void Unregister(CameraPlayerWindow window)
    {
        foreach (var key in Windows.Where(p => ReferenceEquals(p.Value, window)).Select(p => p.Key).ToList())
            Windows.Remove(key);
    }

    /// <summary>退出程序前收尾：先把每扇窗里正录着的那一段补完 moov，再统一关窗。</summary>
    public static void StopAllForShutdown()
    {
        foreach (var window in Windows.Values)
        {
            if (window.DataContext is CameraPlayerVm vm) vm.StopForShutdown();
        }

        foreach (var window in new List<CameraPlayerWindow>(Windows.Values)) window.Close();
        Windows.Clear();
    }
}
