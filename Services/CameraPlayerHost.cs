// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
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
/// <para>
/// 告警迷你窗额外按弹出顺序叠成一列：最新一扇贴所选角落，其余往外排（见 <see cref="LayoutAlerts"/>），
/// 两路告警同时来也不会盖死在一起。
/// </para>
/// </summary>
/// <summary>告警迷你窗下沿那一行（摄像头名字 + 时间与事件）和「查看详情」的去处。</summary>
public sealed record CameraAlertNotice(string Head, string Body, Action? Detail);

public static class CameraPlayerHost
{
    private static readonly Dictionary<string, CameraPlayerWindow> Windows = new(StringComparer.Ordinal);

    /// <summary>告警小窗之间的缝（DIP）：按卡片本体量，和提示卡那一叠一个手感。</summary>
    private const double AlertGapDip = 10;

    /// <summary>
    /// 桌上告警迷你窗的排列：0 = 贴所选角落（最新弹的那扇），往后依次往外叠；
    /// 底角往上摞、顶角往下摞。用户点开放大 / 走进回看的那扇会退出这一叠。
    /// </summary>
    private static readonly List<CameraPlayerWindow> AlertStack = new();

    /// <summary>窗口集合变了（开了 / 关了）：抽屉与桌面卡据此决定小画面要不要让位。</summary>
    public static event Action? Changed;

    public static bool IsOpenFor(string? did) => did is { Length: > 0 } && Windows.ContainsKey(did);

    /// <summary>这台摄像头已经开着的独立窗对应的播放视图模型；没开或挂着回看时返回 null。</summary>
    public static CameraPlayerVm? FindPlayer(string? did) =>
        did is { Length: > 0 } && Windows.TryGetValue(did, out var window)
            ? window.DataContext as CameraPlayerVm
            : null;

    public static int Count => Windows.Count;

    /// <summary>
    /// 打开（或唤起）这台摄像头的窗。后续告警复用迷你窗，更新事件并按需重试。
    /// 调用方负责把自己那边的小画面停掉，避免同一个摄像头解两路。
    /// <paramref name="startMuted"/> 为空时按全局「打开时静音」；从监控大屏放大时传这一格当前的状态。
    /// <paramref name="secondLens"/> 从大屏「镜头 2」那格放大时传 true：窗里就播第二颗镜头。
    /// <paramref name="alert"/> 非空时按告警迷你窗开：小尺寸、只留画面 + 一行事件 + 查看详情。
    /// </summary>
    public static void Open(MainViewModel main, MijiaDevice device, bool? startMuted = null, bool secondLens = false,
        bool pinnedFirst = false, CameraAlertNotice? alert = null)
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
            () => main.CamerasForWall, main.CameraPickMeta);
        vm.SecondLens = secondLens;
        // 从大屏拆两格的主镜头格放大：窗里固定播镜头 1，不跟设备的全局镜头选择
        vm.PinnedFirstLens = pinnedFirst && !secondLens;
        if (vm.PinnedFirstLens) vm.Lens.Second = false;
        var window = new CameraPlayerWindow { DataContext = vm };
        Windows[did] = window;
        // 回看里换一台：窗口不重开，就地换设备（见 SwitchReviewDevice）
        vm.SwitchCamera = target => SwitchReviewDevice(window, main, target);

        window.Closed += (_, _) =>
        {
            Unregister(window);
            NotifyAlertEnded(window);
            // 窗关掉：这一路自己的解码、声音、录像一起收掉（录到一半的先落盘）
            vm.Dispose();
            Changed?.Invoke();
        };

        // 用户自己开的窗往后错一点落位，多开的窗不会正好叠死在同一处；
        // 告警弹的迷你窗进告警这一叠，按序贴角排开（见 PushAlert / LayoutAlerts）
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
            cameras: () => main.CamerasForWall, cameraMeta: main.CameraPickMeta);
        var window = new CameraPlayerWindow { DataContext = player };
        Windows[did] = window;
        // 回看里的摄像头下拉：换一台就地换，不重开窗口
        player.SwitchCamera = target => SwitchReviewDevice(window, main, target);

        window.Closed += (_, _) =>
        {
            Unregister(window);
            NotifyAlertEnded(window);
            player.Dispose();
            Changed?.Invoke();
        };

        player.EnterReview(mode, focusEvent);
        window.ShowCentered((Windows.Count - 1) * 28);
        Changed?.Invoke();
    }

    /// <summary>
    /// 设置里改了告警小窗的屏幕 / 角落 / 边距：桌面上已经开着的告警小窗全部当场重排，
    /// 不用等下一次告警。
    /// </summary>
    public static void ApplyAlertPlacement()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyAlertPlacement);
            return;
        }

        LayoutAlerts();
    }

    /// <summary>
    /// 新弹一扇告警迷你窗：排在这一叠的最前（贴角），已经在场的往后让一位。
    /// 尺寸要先由窗口自己定好再进来，这里才好按卡片高度算下一扇的落点。
    /// </summary>
    internal static void PushAlert(CameraPlayerWindow window)
    {
        AlertStack.Remove(window);
        AlertStack.Insert(0, window);
        LayoutAlerts();
    }

    /// <summary>这扇窗退出告警迷你态（点开放大 / 查看详情 / 关窗）：从这一叠里摘掉，剩下的补位。</summary>
    internal static void NotifyAlertEnded(CameraPlayerWindow window)
    {
        if (!AlertStack.Remove(window)) return;
        LayoutAlerts();
    }

    /// <summary>用户把某扇告警小窗拖到新地方：它成了这一叠的锚点，其余按序往外重排。</summary>
    internal static void NotifyAlertMoved(CameraPlayerWindow window)
    {
        if (!AlertStack.Contains(window)) return;
        AlertStack.Remove(window);
        AlertStack.Insert(0, window);
        LayoutAlerts();
    }

    /// <summary>
    /// 按序摆桌上的告警迷你窗：第一扇落在设置选的屏幕 / 角落 / 边距（用户拖过就回那份落点），
    /// 后面的按上一扇卡片高度加一条缝依次往外排；工作区放不下的老窗直接收掉，不叠到屏外。
    /// 这样同时来两路告警时，两扇并排出现，不会整块盖死在一起。
    /// </summary>
    public static void LayoutAlerts()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(LayoutAlerts);
            return;
        }

        // 只排真的还摆成迷你态的窗：用户点开放大的那扇已经不在这一叠里
        AlertStack.RemoveAll(w => !w.IsAlertMiniStage);
        if (AlertStack.Count == 0) return;

        var first = AlertStack[0];
        var (firstWidth, firstHeight) = SizeDip(first);
        // 第一扇：以前被用户拖到过别的位置就回那里；落点已经不在任何屏上（换过显示器）才按设置的角 / 边距摆
        if (!PopupPlacement.PlaceSavedPosition(first, firstWidth, firstHeight))
        {
            PopupPlacement.PlaceAtCorner(first, firstWidth, firstHeight,
                AppSettingsStore.CameraAlertScreen, AppSettingsStore.CameraAlertCorner,
                AppSettingsStore.CameraAlertOffsetX, AppSettingsStore.CameraAlertOffsetY);
        }
        // 已经上屏的窗按真实外框（含缩放边）夹离任务栏，避免置顶时吃掉任务栏点击
        if (first.IsVisible) PopupPlacement.EnsureOffTaskbar(first);

        // 叠放边界按第一扇实际待的那块屏算：用户把它拖到另一块屏后，后面几扇也跟着过去排
        var (wa, scale) = PopupPlacement.WorkAreaAt(first, first.Position);
        var gap = (int)Math.Round(AlertGapDip * scale);

        // 叠放方向看第一扇卡片上下的空白：上面更空就往上叠，下面更空就往下叠（不再固定按角落）
        var insetPx = (int)Math.Round(Math.Max(0, first.ContentInset) * scale);
        var firstTopPx = first.Position.Y;
        var firstBottomPx = firstTopPx + WindowHeightPx(first, scale);
        var spaceAbove = firstTopPx + insetPx - wa.Y;
        var spaceBelow = wa.Bottom - (firstBottomPx - insetPx);
        var upward = spaceAbove > spaceBelow;

        var x = first.Position.X;
        var y = first.Position.Y;
        // 叠放按卡片本体量：窗口四周那圈透明投影边不占缝，否则两扇之间会空出一大块
        var previousCardHeight = CardHeightPx(first, scale);

        for (var i = 1; i < AlertStack.Count; i++)
        {
            var window = AlertStack[i];
            var heightPx = WindowHeightPx(window, scale);
            y = upward ? y - previousCardHeight - gap : y + previousCardHeight + gap;

            // 再往外就出屏了：这扇和它后面更老的都收掉，屏幕上只留放得下的那几扇
            if (upward ? y < wa.Y : y + heightPx > wa.Bottom)
            {
                CloseAlertOverflow(i);
                break;
            }

            window.Position = new PixelPoint(x, y);
            if (window.IsVisible && PopupPlacement.EnsureOffTaskbar(window))
                y = window.Position.Y;
            previousCardHeight = CardHeightPx(window, scale);
        }
    }

    private static (double Width, double Height) SizeDip(CameraPlayerWindow window)
    {
        // 还没 Show 的窗：句柄是构造时按系统默认尺寸建的，ClientSize 还不是刚给迷你窗设的宽高，
        // 按它算落点会把保存位置反推歪（贴底保存的顶边被算到屏幕中间）。未显示一律以显式宽高为准。
        if (!window.IsVisible)
        {
            var dw = window.Width > 1 ? window.Width : window.ClientSize.Width;
            var dh = window.Height > 1 ? window.Height : window.ClientSize.Height;
            return (Math.Max(1, dw), Math.Max(1, dh));
        }

        var width = window.ClientSize.Width > 1 ? window.ClientSize.Width : window.Width;
        var height = window.ClientSize.Height > 1 ? window.ClientSize.Height : window.Height;
        return (Math.Max(1, width), Math.Max(1, height));
    }

    private static int WindowHeightPx(CameraPlayerWindow window, double scale)
    {
        var (_, height) = SizeDip(window);
        return (int)Math.Ceiling(height * scale);
    }

    /// <summary>卡片本体的高度（扣掉四周那圈透明投影边）。</summary>
    private static int CardHeightPx(CameraPlayerWindow window, double scale)
    {
        var inset = (int)Math.Round(Math.Max(0, window.ContentInset) * scale);
        return Math.Max(1, WindowHeightPx(window, scale) - inset * 2);
    }

    /// <summary>从这一位起（含）都放不下：先从这一叠里摘掉再关，关窗回调不会又触发一次重排。</summary>
    private static void CloseAlertOverflow(int fromIndex)
    {
        var overflow = AlertStack.GetRange(fromIndex, AlertStack.Count - fromIndex);
        AlertStack.RemoveRange(fromIndex, overflow.Count);
        foreach (var window in overflow)
        {
            DesktopLog.Write("[camera] 告警小窗摆不下，收起一扇");
            window.Close();
        }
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
        // 先散掉告警这一叠：关窗回调不必在退出途中再排一遍
        AlertStack.Clear();
        foreach (var window in Windows.Values)
        {
            if (window.DataContext is CameraPlayerVm vm) vm.StopForShutdown();
        }

        foreach (var window in new List<CameraPlayerWindow>(Windows.Values)) window.Close();
        Windows.Clear();
    }
}
