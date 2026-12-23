// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Services;

/// <summary>AI 转镜头的一次请求：按方向（amount = small / medium / max）或按绝对角度。</summary>
public sealed record CameraPtzMoveRequest(string Direction, string Amount, double? Angle, double? Elevation);

/// <summary>转镜头结果：Error 非空是失败；FramePath 是转完抓到的画面（没抓为 null）；Note 是给模型的补充说明。</summary>
public sealed record CameraPtzMoveResult(string? Error, string? FramePath = null, string? Note = null);

/// <summary>
/// 给 AI 转摄像头云台。云台命令必须走画面已经握住的 P2P 会话：
/// 正在播的独立窗 / 监控大屏格直接借它的流；都没在播就临时起一路静音流，
/// 转完抓一帧再收掉——和 <see cref="CameraFrameGrabber"/> 同一套路数，不弹窗、不碰用户自己开的播放。
/// </summary>
public static class CameraPtzAction
{
    /// <summary>临时起流等第一帧的最长时间，和抓帧工具一致。</summary>
    private const int ConnectTimeoutSeconds = 15;

    /// <summary>转完等画面跟上来的时间：临时流没有播放窗那样持续有人在看，多等一会儿。</summary>
    private const int FrameSettleOwnedMs = 1800;
    private const int FrameSettleLiveMs = 900;

    /// <summary>「转不动了」表示已经顶到机械限位：小/中步或指定角度撞到限位也算转到位。</summary>
    private const string StuckMessage = "云台转不动了";

    public static async Task<CameraPtzMoveResult> RunAsync(
        MainViewModel main, MijiaDevice camera, CameraPtzMoveRequest request, bool captureFrame,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(camera.Did)) return new("这台摄像头没有设备标识");
        if (!camera.IsOnline) return new($"{camera.Name} 当前离线，转不了镜头");

        // 1) 正在播的独立窗 / 监控大屏格：直接借它的会话
        var live = await Dispatcher.UIThread.InvokeAsync<CameraPlayerVm?>(() =>
        {
            var player = CameraPlayerHost.FindPlayer(camera.Did);
            if (player is { IsReview: false, HasLiveFrame: true }) return player;
            return CameraWallHost.Current?.Tiles.FirstOrDefault(t =>
                string.Equals(t.Did, camera.Did, StringComparison.Ordinal)
                && !t.SecondLens && t.HasLiveFrame);
        });
        if (live is not null)
            return await RunOnSourceAsync(live.StreamName, live, request, captureFrame, owned: false, ct)
                .ConfigureAwait(true);

        // 2) 没在播：临时起一路静音实时流，转完抓帧再释放
        CameraPlayerVm? temp = null;
        try
        {
            temp = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = new CameraPlayerVm(camera, main.Log, muteOnOpen: true, startMuted: true);
                _ = vm.StartCameraLive();
                return vm;
            });

            var deadline = DateTime.UtcNow.AddSeconds(ConnectTimeoutSeconds);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct).ConfigureAwait(true);
                var ready = await Dispatcher.UIThread.InvokeAsync(() => temp.HasLiveFrame);
                if (ready)
                    return await RunOnSourceAsync(temp.StreamName, temp, request, captureFrame, owned: true, ct)
                        .ConfigureAwait(true);

                var stopped = await Dispatcher.UIThread.InvokeAsync(() =>
                    !temp.IsCameraLive && !temp.IsCameraConnecting);
                if (stopped)
                {
                    var reason = await Dispatcher.UIThread.InvokeAsync(() => temp.CameraLiveError);
                    return new(string.IsNullOrWhiteSpace(reason)
                        ? $"连接「{camera.Name}」失败，没拿到画面，转不了镜头"
                        : reason);
                }
            }

            if (ct.IsCancellationRequested) return new("已取消");
            var hint = await Dispatcher.UIThread.InvokeAsync(() => temp.CameraLiveError);
            return new(string.IsNullOrWhiteSpace(hint)
                ? $"等了 {ConnectTimeoutSeconds} 秒「{camera.Name}」还没出画面：可能网络不通、摄像头休眠或被别的设备占着"
                : hint);
        }
        catch (OperationCanceledException)
        {
            return new("已取消");
        }
        catch (Exception ex)
        {
            return new("转镜头失败：" + ex.GetBaseException().Message);
        }
        finally
        {
            if (temp is not null)
                await Dispatcher.UIThread.InvokeAsync(() => temp.Dispose());
        }
    }

    private static async Task<CameraPtzMoveResult> RunOnSourceAsync(
        string source, CameraPlayerVm host, CameraPtzMoveRequest request, bool captureFrame,
        bool owned, CancellationToken ct)
    {
        var note = "";
        if (request.Angle is not null || request.Elevation is not null)
        {
            var (pos, posError) = await CameraGo2Rtc.ReadPtzPositionAsync(source, 800, ct).ConfigureAwait(true);
            if (pos == null) return new(posError ?? "这台摄像头不回传云台角度，没法转到指定角度");

            var targetAngle = request.Angle ?? pos.Value.Angle;
            var targetElevation = request.Elevation ?? pos.Value.Elevation;
            var aimError = await CameraPtzAim.MoveToAsync(source, targetAngle, targetElevation, null, ct)
                .ConfigureAwait(true);
            if (aimError != null && aimError != StuckMessage) return new(aimError);
            if (aimError == StuckMessage) note = "目标角度超出了这台摄像头的转动范围，已经转到离目标最近的尽头";
        }
        else
        {
            var op = request.Direction switch
            {
                "left" => 1,
                "right" => 2,
                "up" => 3,
                "down" => 4,
                _ => 0,
            };
            if (op == 0) return new("没说要往哪边转（direction 用 left / right / up / down）");

            var (moveError, moveNote) = await MoveDirectionAsync(source, op, request.Amount, ct).ConfigureAwait(true);
            if (moveError != null) return new(moveError);
            note = moveNote ?? "";
        }

        if (!captureFrame) return new(null, null, note);

        await Task.Delay(owned ? FrameSettleOwnedMs : FrameSettleLiveMs, ct).ConfigureAwait(false);
        var dir = Path.Combine(Path.GetTempPath(), "MiHomeHub", "ai-frames");
        var file = Path.Combine(dir, $"cam_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        var saved = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch
            {
                /* 临时目录建不出来就存不了，下面按没抓到画面处理 */
            }
            return host.HasLiveFrame && host.TrySaveCurrentFrame(file);
        });
        return new(null, saved ? file : null, note);
    }

    /// <summary>按方向转：有角度回传就闭环走到目标角度，读不到角度退回按固定步数盲转。</summary>
    private static async Task<(string? Error, string? Note)> MoveDirectionAsync(
        string source, int op, string amount, CancellationToken ct)
    {
        var max = string.Equals(amount, "max", StringComparison.OrdinalIgnoreCase);
        var medium = string.Equals(amount, "medium", StringComparison.OrdinalIgnoreCase);
        var pan = op is 1 or 2;

        var (pos, _) = await CameraGo2Rtc.ReadPtzPositionAsync(source, 800, ct).ConfigureAwait(true);
        if (pos == null)
        {
            // 没角度回传：盲发固定步数（和按住方向键一个节奏），最后补一条「停」
            var steps = max ? 40 : medium ? 10 : pan ? 5 : 1;
            for (var i = 0; i < steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                var err = await CameraGo2Rtc.MoveAsync(source, op, ct).ConfigureAwait(true);
                if (err != null) return (err, null);
                if (i + 1 < steps) await Task.Delay(420, ct).ConfigureAwait(true);
            }
            await CameraGo2Rtc.MoveAsync(source, -1001, ct).ConfigureAwait(true);
            return (null, "这台摄像头不回传云台角度，已朝该方向转了一段");
        }

        if (max)
        {
            var limitError = await CameraPtzAim.MoveToLimitAsync(source, op, null, ct).ConfigureAwait(true);
            return (limitError, null);
        }

        // 一步大概多少度：水平约 2°、垂直约 11°；small 水平约 10° / 垂直一步，medium 水平约 30° / 垂直三步
        var delta = pan
            ? (medium ? 30.0 : 10.0)
            : (medium ? 33.0 : 11.0);
        var targetAngle = pos.Value.Angle;
        var targetElevation = pos.Value.Elevation;
        switch (op)
        {
            case 1: targetAngle += delta; break;
            case 2: targetAngle -= delta; break;
            case 3: targetElevation += delta; break;
            case 4: targetElevation -= delta; break;
        }
        var error = await CameraPtzAim.MoveToAsync(source, targetAngle, targetElevation, null, ct)
            .ConfigureAwait(true);
        // 目标角超出机械范围时会先撞到限位：转不动了也算转到位，不当作失败
        if (error != null && error != StuckMessage) return (error, null);
        return (null, null);
    }
}