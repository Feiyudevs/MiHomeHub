// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 摄像头看画面：用户在对话框里说「看看门口摄像头」「门口有人吗」时，
/// 模型按名字找到摄像头，宿主抓当前一帧，图片附在下一轮消息里交给模型回答。
/// 只读：不开关摄像头、不录像、不写进用户截图目录。
/// </summary>
public static partial class AiHomeTools
{
    private static async Task<AiToolResult> CaptureCameraFrameAsync(
        AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        if (!ctx.SupportsVision)
            return AiToolResult.Fail(call, "当前模型不支持图片识别，看不了摄像头画面；请用户换一个支持视觉的模型再试");

        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        var cameras = ctx.Snapshot.Devices
            .Where(d => d.IsCamera && HomeAudit.IsRealDevice(d))
            .ToList();
        if (cameras.Count == 0)
            return AiToolResult.Fail(call, "当前家庭没有摄像头设备，看不了画面");

        MijiaDevice? camera;
        if (name.Length == 0)
        {
            if (cameras.Count == 1) camera = cameras[0];
            else
                return AiToolResult.Fail(call,
                    $"要指定摄像头名字；现有摄像头：{string.Join("、", cameras.Select(DeviceLabel))}");
        }
        else
        {
            var hits = ResolveDevices(cameras, name, ctx.UserText);
            if (hits.Count == 0)
                return AiToolResult.Fail(call,
                    $"没找到叫「{name}」的摄像头；现有摄像头：{string.Join("、", cameras.Select(DeviceLabel))}");
            if (hits.Count > 1)
                return AiToolResult.Fail(call,
                    $"「{name}」对上了多台摄像头：{string.Join("、", hits.Select(DeviceLabel))}；请说全名再抓");
            camera = hits[0];
        }

        if (!camera.IsOnline)
            return AiToolResult.Fail(call, $"「{DeviceLabel(camera)}」当前离线，抓不到画面，无法确认现场情况");
        if (ctx.CaptureCamera is null)
            return AiToolResult.Fail(call, "当前环境不支持抓摄像头画面");

        var (path, error) = await ctx.CaptureCamera(camera, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(path))
            return AiToolResult.Fail(call, string.IsNullOrWhiteSpace(error)
                ? $"抓取「{DeviceLabel(camera)}」画面失败"
                : $"抓取「{DeviceLabel(camera)}」画面失败：{error}");

        var where = string.IsNullOrWhiteSpace(camera.RoomName) ? "" : $"（{camera.RoomName}）";
        return new AiToolResult(call.Id, call.Name, true,
            $"已抓取「{DeviceLabel(camera)}」{where}的当前画面，图片随下一条消息附上。请直接看图片回答，只描述画面里确实看得到的内容；看不清或画面太暗就直说。",
            path, $"{DeviceLabel(camera)} 当前画面");
    }
}
