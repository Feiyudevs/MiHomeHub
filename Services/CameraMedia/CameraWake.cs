// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 电池设备（门锁、电池摄像机）开流前先在云端叫一声。
///
/// 这类设备平时在睡：不叫醒它，打洞包发过去没人接，中继会话建起来也没人往里推流——
/// 表现出来就是「云里查得到这台设备，画面怎么都打不开」，而且时好时坏（撞上它刚好醒着就通）。
/// 走两条路：电池门铃/猫眼先发家庭 RPC 的 wakeup / wakeup_host（米家插件就是这么叫的），
/// 其余电池设备再试 MIoT 的 p2p-stream.start-p2p-stream 叫一次，幂等，重复调没有副作用。
/// </summary>
public static class CameraWake
{
    private const string ServiceMark = ":service:p2p-stream:";

    /// <summary>did → 这台设备的唤醒动作号：查到一次就记住。</summary>
    private static readonly Dictionary<string, (int Siid, int Aiid)> Actions = new(StringComparer.Ordinal);

    /// <summary>规格里没有这个服务的设备：别每次开流都去问一遍规格。</summary>
    private static readonly HashSet<string> NoAction = new(StringComparer.Ordinal);

    /// <summary>上次唤醒的时间（TickCount）：连点重试时别把设备吵死。</summary>
    private static readonly Dictionary<string, long> LastCall = new(StringComparer.Ordinal);

    private static readonly object Gate = new();

    /// <summary>两次唤醒至少隔这么久。</summary>
    private const long MinGapMs = 15_000;

    /// <summary>
    /// 叫醒这台设备，返回是否真的发出了动作。
    /// 选中远程线路后或电池设备开流请求未成功时调用。
    /// </summary>
    public static async Task<bool> EnsureAwakeAsync(MijiaDevice device, CancellationToken ct = default)
    {
        if (!device.IsBatteryCamera && WakeMethod(device.Model) is null) return false;
        if (AppSettingsStore.CameraLanOnly || ct.IsCancellationRequested) return false;

        var method = WakeMethod(device.Model);

        lock (Gate)
        {
            if (LastCall.TryGetValue(device.Did, out var stamp)
                && Environment.TickCount64 - stamp < MinGapMs) return false;
            LastCall[device.Did] = Environment.TickCount64;
        }

        // 门铃 / 猫眼的 Wi-Fi 控制器本来就报在线，真正睡的是视频主机；
        // MIoT 规格里没有 p2p-stream 动作，只能发插件同款 wakeup_host。
        if (method is { } wakeMethod &&
            await WakeRpcAsync(device, device.Model, wakeMethod, ct).ConfigureAwait(false))
            return true;

        var action = await ResolveAsync(device, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || AppSettingsStore.CameraLanOnly) return false;
        if (action is not { } hit)
        {
            // 规格里没有开流动作的门锁（新款把开流藏在米家插件里）：再按猫眼同款 wakeup 叫一次。
            // 发错了设备只会回一条错误，不影响后面照常开流。
            if (device.Model.Contains(".lock.", StringComparison.Ordinal) &&
                await WakeRpcAsync(device, device.Model, "wakeup", ct).ConfigureAwait(false))
                return true;
            return false;
        }
        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken)) return false;

        try
        {
            using var client = new MijiaClient(auth);
            await client.RunActionAsync(device.Did, hit.Siid, hit.Aiid).WaitAsync(ct).ConfigureAwait(false);
            CameraOpenLog.Write($"开流前先唤醒 {device.Name} siid={hit.Siid} aiid={hit.Aiid}");
            // 给设备一点起床时间再让画面源去握手，撞上它刚睁眼成功率明显更高
            await Task.Delay(900, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DeviceActionRejectedException ex)
        {
            CameraOpenLog.Write($"唤醒被拒 {device.Name} code={ex.Code}（设备云认为它离线时常见）");
            return false;
        }
        catch (Exception ex)
        {
            CameraOpenLog.Write($"唤醒失败 {device.Name}：{ex.GetBaseException().Message}");
            return false;
        }
    }

    /// <summary>电池门铃 / 猫眼的唤醒方法；其他电池设备返回 null，继续走 MIoT。</summary>
    private static string? WakeMethod(string? model)
    {
        if (string.IsNullOrEmpty(model)) return null;
        if (string.Equals(model, "madv.cateye.mi3iot", StringComparison.Ordinal)) return "wakeup_host";
        return model.Contains(".cateye.", StringComparison.Ordinal) ? "wakeup" : null;
    }

    /// <summary>
    /// 家庭 RPC 唤醒。madv.cateye.mi3iot 要把 model 和 params.params.video 一起带上，
    /// 其他猫眼只带 params.video；请求体和原插件一致才能真的叫醒视频主机。
    /// </summary>
    private static async Task<bool> WakeRpcAsync(
        MijiaDevice device, string model, string method, CancellationToken ct)
    {
        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken)) return false;

        object request = string.Equals(model, "madv.cateye.mi3iot", StringComparison.Ordinal)
            ? new { id = 1, method, model, @params = new { @params = new { video = "1" } } }
            : new { id = 1, method, @params = new { video = "1" } };
        try
        {
            using var client = new MijiaClient(auth);
            await client.HomeRpcAsync(device.Did, request).WaitAsync(ct).ConfigureAwait(false);
            CameraOpenLog.Write($"开流前先唤醒 {device.Name} method={method}");
            await Task.Delay(900, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CameraOpenLog.Write($"唤醒失败 {device.Name} method={method}：{ex.GetBaseException().Message}");
            return false;
        }
    }

    private static async Task<(int Siid, int Aiid)?> ResolveAsync(MijiaDevice device, CancellationToken ct)
    {
        lock (Gate)
        {
            if (Actions.TryGetValue(device.Did, out var cached)) return cached;
            if (NoAction.Contains(device.Did)) return null;
        }

        // 查规格最多等 4 秒：这一步只是「顺手叫一声」，不能把开播本身拖住
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));

        JsonElement? spec;
        try
        {
            spec = await LoadSpecAsync(device, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 规格查太久：本次不唤醒，也不记住结论，下次还能再试
            return null;
        }

        var hit = spec is { } json ? FindStartAction(json) : null;
        // 规格没拿到（超时 / 网络不通）不算「这台没有唤醒动作」：下次还能再问
        if (spec is null) return null;

        lock (Gate)
        {
            if (hit is { } found) Actions[device.Did] = found;
            else NoAction.Add(device.Did);
        }
        return hit;
    }

    /// <summary>
    /// 先问设备级规格（最准，含该机型的真实 iid），拿不到再退回公开规格站。
    /// 查询失败不缓存，避免一次超时阻止之后的唤醒。
    /// </summary>
    private static async Task<JsonElement?> LoadSpecAsync(MijiaDevice device, CancellationToken ct)
    {
        var auth = MijiaAuth.LoadOrEmpty();
        if (!string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            try
            {
                using var client = new MijiaClient(auth);
                var local = await client.GetSpecAsync(device.Did).WaitAsync(ct).ConfigureAwait(false);
                if (local.ValueKind == JsonValueKind.Object) return local;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 设备级规格对部分机型会回加密 + gzip，解析不了就走公开规格
            }
        }

        var type = device.SpecType?.Trim() ?? "";
        if (type.Length == 0) return null;

        foreach (var candidate in new[] { type, type.Contains(':') ? type[..type.LastIndexOf(':')] : "" })
        {
            if (candidate.Length == 0) continue;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                var url = "https://miot-spec.org/miot-spec-v2/instance?type=" + Uri.EscapeDataString(candidate);
                var body = await http.GetStringAsync(url, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc.RootElement.Clone();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 公开规格站连不上就当这台没有
            }
        }
        return null;
    }

    /// <summary>规格里找 p2p-stream 服务下的 start-p2p-stream 方法号。</summary>
    internal static (int Siid, int Aiid)? FindStartAction(JsonElement spec)
    {
        if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("services", out var services)
            || services.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var service in services.EnumerateArray())
        {
            var type = ReadType(service);
            if (type != "p2p-stream" && !type.Contains(ServiceMark, StringComparison.Ordinal)) continue;
            var siid = ReadInt(service, "iid");
            if (siid <= 0) continue;
            if (!service.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var action in actions.EnumerateArray())
            {
                // 设备规格有短名和完整的 MIoT URN 两种写法，均须精确匹配开流动作。
                var name = ReadType(action);
                if (name != "start-p2p-stream" && !name.Contains(":action:start-p2p-stream:", StringComparison.Ordinal))
                    continue;
                var aiid = ReadInt(action, "iid");
                if (aiid > 0) return (siid, aiid);
            }
        }
        return null;
    }

    private static string ReadType(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return "";
        return element.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? ""
            : "";
    }

    private static int ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var iid)
            ? iid
            : 0;

}
