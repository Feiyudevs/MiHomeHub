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
/// 摄像头相关的 AI 工具：看画面（抓当前一帧）和转镜头（云台方向 / 角度）。
/// 都只按名字找摄像头、只认清单里的设备；转动本身交给宿主（Services/CameraPtzAction）。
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
        var (camera, labelOf, resolveError) = PickCameraTarget(name, ctx);
        if (resolveError != null) return AiToolResult.Fail(call, resolveError);

        if (!camera!.IsOnline)
            return AiToolResult.Fail(call, $"「{labelOf(camera)}」当前离线，抓不到画面，无法确认现场情况");
        if (ctx.CaptureCamera is null)
            return AiToolResult.Fail(call, "当前环境不支持抓摄像头画面");

        var (path, error) = await ctx.CaptureCamera(camera, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(path))
            return AiToolResult.Fail(call, string.IsNullOrWhiteSpace(error)
                ? $"抓取「{labelOf(camera)}」画面失败"
                : $"抓取「{labelOf(camera)}」画面失败：{error}");

        var where = string.IsNullOrWhiteSpace(camera.RoomName) ? "" : $"（{camera.RoomName}）";
        return new AiToolResult(call.Id, call.Name, true,
            $"已抓取「{labelOf(camera)}」{where}的当前画面，图片随下一条消息附上。请直接看图片回答，只描述画面里确实看得到的内容；看不清或画面太暗就直说。",
            path, $"{DeviceLabel(camera)} 当前画面");
    }

    /// <summary>
    /// 转云台摄像头：按方向（最左/最右这类走到尽头，或小/中步挪一段）或指定角度转过去；
    /// 当前模型支持识图时，转完顺手抓一帧随下一条消息附上，直接看画面回答。
    /// </summary>
    private static async Task<AiToolResult> MoveCameraPtzAsync(
        AiToolCall call, AiToolContext ctx, CancellationToken ct)
    {
        var args = ParseArgs(call.ArgumentsJson);
        var name = ReadString(args, "name");
        var direction = NormalizePtzDirection(ReadString(args, "direction"));
        var rawAmount = ReadString(args, "amount");
        var amount = NormalizePtzAmount(rawAmount, rawAmount.Length > 0);
        var angle = ReadNumber(args, "angle");
        var elevation = ReadNumber(args, "elevation");
        if (direction.Length == 0 && angle == null && elevation == null)
            return AiToolResult.Fail(call, "要指定方向 direction（left / right / up / down），或给目标角度 angle / elevation");

        var (camera, labelOf, resolveError) = PickCameraTarget(name, ctx);
        if (resolveError != null) return AiToolResult.Fail(call, resolveError);

        if (!camera!.IsOnline)
            return AiToolResult.Fail(call, $"「{labelOf(camera)}」当前离线，转不了镜头");
        if (ctx.MoveCameraPtz is null)
            return AiToolResult.Fail(call, "当前环境不支持转摄像头镜头");

        var capture = ctx.SupportsVision;
        var request = new CameraPtzMoveRequest(direction, amount, angle, elevation);
        var result = await ctx.MoveCameraPtz(camera, request, capture, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(result.Error))
            return AiToolResult.Fail(call, $"转动「{labelOf(camera)}」失败：{result.Error}");

        var where = string.IsNullOrWhiteSpace(camera.RoomName) ? "" : $"（{camera.RoomName}）";
        var action = direction.Length > 0
            ? amount == "max"
                ? $"已把「{labelOf(camera)}」{where}朝{PtzDirectionLabel(direction)}转到最尽头"
                : $"已把「{labelOf(camera)}」{where}朝{PtzDirectionLabel(direction)}转了一段"
            : $"已把「{labelOf(camera)}」{where}转到指定角度";
        var note = string.IsNullOrWhiteSpace(result.Note) ? "" : $"（{result.Note}）";

        if (!capture)
            return new AiToolResult(call.Id, call.Name, true,
                $"{action}{note}，但当前模型不支持图片识别，看不到转完后的画面；如实告诉用户镜头已经转了，不要猜画面内容。");

        if (string.IsNullOrEmpty(result.FramePath))
            return new AiToolResult(call.Id, call.Name, true,
                $"{action}{note}，但没抓到转完后的画面（画面没跟上或流已断开）；如实告诉用户镜头已转动，画面没抓到。");

        return new AiToolResult(call.Id, call.Name, true,
            $"{action}{note}，并抓了一张转完后的当前画面，图片随下一条消息附上。请直接看图片回答，只描述画面里确实看得到的内容；看不清或画面太暗就直说。",
            result.FramePath, $"{DeviceLabel(camera)} 转动后的画面");
    }

    /// <summary>按名字挑一台摄像头：当前家庭的 + 开着「监控显示所有家庭」时其他家庭的（带家庭名）。</summary>
    private static (MijiaDevice? Camera, Func<MijiaDevice, string> LabelOf, string? Error) PickCameraTarget(
        string name, AiToolContext ctx)
    {
        // 当前家庭的摄像头 + 开着「监控显示所有家庭」时其他家庭的摄像头（带家庭名，重名时好分辨）
        var cameras = new List<MijiaDevice>();
        var homeOf = new Dictionary<MijiaDevice, string>(ReferenceEqualityComparer.Instance);
        foreach (var d in ctx.Snapshot.Devices)
            if (d.IsCamera && HomeAudit.IsRealDevice(d)) cameras.Add(d);
        foreach (var (d, home) in ctx.Snapshot.ExtraCameras)
        {
            if (!d.IsCamera || !HomeAudit.IsRealDevice(d)) continue;
            if (cameras.Any(x => string.Equals(x.Did, d.Did, StringComparison.Ordinal))) continue;
            cameras.Add(d);
            if (!string.IsNullOrWhiteSpace(home)) homeOf[d] = home.Trim();
        }
        string LabelOf(MijiaDevice d) => homeOf.TryGetValue(d, out var h) ? $"{h}·{DeviceLabel(d)}" : DeviceLabel(d);
        if (cameras.Count == 0)
            return (null, LabelOf, "当前没有摄像头设备");

        MijiaDevice? camera;
        if (name.Length == 0)
        {
            if (cameras.Count == 1) camera = cameras[0];
            else
                return (null, LabelOf,
                    $"要指定摄像头名字；现有摄像头：{string.Join("、", cameras.Select(LabelOf))}");
        }
        else
        {
            var hits = ResolveDevices(cameras, name, ctx.UserText);
            if (hits.Count == 0)
                return (null, LabelOf,
                    $"没找到叫「{name}」的摄像头；现有摄像头：{string.Join("、", cameras.Select(LabelOf))}");
            if (hits.Count > 1)
                return (null, LabelOf,
                    $"「{name}」对上了多台摄像头：{string.Join("、", hits.Select(LabelOf))}；请说全名再试");
            camera = hits[0];
        }
        return (camera, LabelOf, null);
    }

    /// <summary>把口语 / 英文方向归到 left / right / up / down；认不出返回空串。</summary>
    private static string NormalizePtzDirection(string raw)
    {
        var text = raw.Trim().ToLowerInvariant();
        if (text.Length == 0) return "";
        if (text is "left" or "l" || text.Contains('左')) return "left";
        if (text is "right" or "r" || text.Contains('右')) return "right";
        if (text is "up" or "u" || text.Contains('上') || text.Contains("抬")) return "up";
        if (text is "down" or "d" || text.Contains('下') || text.Contains("低")) return "down";
        return "";
    }

    /// <summary>把转的幅度归到 small / medium / max；没写就按默认 small，写了「最左/最右/到头」这类认成 max。</summary>
    private static string NormalizePtzAmount(string raw, bool hasRaw)
    {
        var text = raw.Trim().ToLowerInvariant();
        if (!hasRaw) return "small";
        if (text is "max" or "maximal" or "most" or "all" or "limit"
            || text.Contains("最") || text.Contains("尽头") || text.Contains("到头") || text.Contains("到底"))
            return "max";
        if (text is "medium" or "mid" or "normal" || text.Contains("中") || text.Contains("一段") || text.Contains("多点"))
            return "medium";
        return "small";
    }

    private static string PtzDirectionLabel(string direction) => direction switch
    {
        "left" => "左",
        "right" => "右",
        "up" => "上",
        "down" => "下",
        _ => "",
    };
}