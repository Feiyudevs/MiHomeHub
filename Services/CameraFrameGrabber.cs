// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Services;

/// <summary>
/// 给 AI 抓一帧摄像头当前画面。
/// <para>
/// 先看正在播的画面（独立窗 / 监控大屏格）直接抓当前帧，不重开一路；
/// 都没在播时临时起一路实时流，等第一帧出来就存盘并收掉，不弹窗、不写进用户截图目录。
/// </para>
/// </summary>
public static class CameraFrameGrabber
{
    /// <summary>临时连一路等第一帧的最长时间：够局域网和云端握手，又不至于让对话卡太久。</summary>
    private const int FirstFrameTimeoutSeconds = 15;

    /// <summary>抓帧结果：成功为临时 PNG 路径，失败为能直接展示给用户的原因。</summary>
    public static async Task<(string? Path, string? Error)> CaptureAsync(
        MainViewModel main, MijiaDevice camera, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(camera.Did)) return (null, "这台摄像头没有设备标识");
        if (!camera.IsOnline) return (null, $"{camera.Name} 当前离线，抓不到画面");

        var dir = Path.Combine(Path.GetTempPath(), "MiHomeHub", "ai-frames");
        var file = Path.Combine(dir, $"cam_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            return (null, "建临时目录失败：" + ex.GetBaseException().Message);
        }

        // 1) 正在播放的独立窗 / 监控大屏格：直接抠当前这一帧，不再开一条会话
        var grabbed = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var player = CameraPlayerHost.FindPlayer(camera.Did);
            if (player is { IsReview: false, HasLiveFrame: true } && player.TrySaveCurrentFrame(file))
                return true;

            var tile = CameraWallHost.Current?.Tiles.FirstOrDefault(t =>
                string.Equals(t.Did, camera.Did, StringComparison.Ordinal)
                && !t.SecondLens && t.HasLiveFrame);
            return tile is not null && tile.TrySaveCurrentFrame(file);
        });
        if (grabbed) return (file, null);

        // 2) 没在播：临时起一路静音实时流，第一帧出来就存盘并释放
        CameraPlayerVm? temp = null;
        try
        {
            temp = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = new CameraPlayerVm(camera, main.Log, muteOnOpen: true, startMuted: true);
                _ = vm.StartCameraLive();
                return vm;
            });

            var deadline = DateTime.UtcNow.AddSeconds(FirstFrameTimeoutSeconds);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct).ConfigureAwait(true);
                var ok = await Dispatcher.UIThread.InvokeAsync(() =>
                    temp.HasLiveFrame && temp.TrySaveCurrentFrame(file));
                if (ok) return (file, null);

                var stopped = await Dispatcher.UIThread.InvokeAsync(() =>
                    !temp.IsCameraLive && !temp.IsCameraConnecting);
                if (stopped)
                {
                    var reason = await Dispatcher.UIThread.InvokeAsync(() => temp.CameraLiveError);
                    return (null, string.IsNullOrWhiteSpace(reason)
                        ? $"连接「{camera.Name}」失败，没拿到画面"
                        : reason);
                }
            }

            if (ct.IsCancellationRequested) return (null, "已取消");
            var hint = await Dispatcher.UIThread.InvokeAsync(() => temp.CameraLiveError);
            return (null, string.IsNullOrWhiteSpace(hint)
                ? $"等了 {FirstFrameTimeoutSeconds} 秒「{camera.Name}」还没出画面：可能网络不通、摄像头休眠或被别的设备占着"
                : hint);
        }
        catch (OperationCanceledException)
        {
            return (null, "已取消");
        }
        catch (Exception ex)
        {
            return (null, "抓画面失败：" + ex.GetBaseException().Message);
        }
        finally
        {
            if (temp is not null)
                await Dispatcher.UIThread.InvokeAsync(() => temp.Dispose());
        }
    }
}
