// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 门锁猫眼优先用自己的唤醒动作。老门铃和电池机仍走家庭 RPC 或 p2p-stream。
/// </summary>
public static class CameraWake
{
    private static readonly object Gate = new();
    private static readonly Dictionary<(string User, string Did, string Model), CameraWakeGroup> Groups = new();

    private readonly record struct WakePreference(int Siid, int Aiid, string Model);
    private static readonly object PrefGate = new();
    private static Dictionary<string, WakePreference>? _preferred;
    private static string PreferenceFile => Path.Combine(Path.Combine(AppPaths.Dir, "camera"), "wake.json");

    internal static bool ShouldWakeBeforeOpen(MijiaDevice device, CameraLiveRoute route, bool lanOnly) =>
        !lanOnly && (device.IsDoorLockCamera || (!route.IsLocal() && device.IsBatteryCamera));

    internal static void ClearAccount()
    {
        CameraWakeGroup[] groups;
        lock (Gate)
        {
            groups = Groups.Values.ToArray();
            Groups.Clear();
        }
        foreach (var group in groups) group.Cancel();
    }

    public static Task<bool> EnsureAwakeAsync(MijiaDevice device, CancellationToken ct = default,
        Action<bool>? waking = null) =>
        EnsureAwakeAsync(device, ct, null, waking);

    internal static async Task<bool> EnsureAwakeAsync(MijiaDevice device, CancellationToken ct, MijiaAuth? auth,
        Action<bool>? waking = null)
    {
        if ((!device.IsBatteryCamera && WakeMethod(device.Model) is null) || string.IsNullOrEmpty(device.Did)
            || AppSettingsStore.CameraLanOnly || ct.IsCancellationRequested) return false;
        auth ??= MijiaAuth.LoadCurrent();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken)) return false;
        var key = (auth.Auth.UserId, device.Did, device.Model);
        CameraWakeGroup group;
        lock (Gate)
        {
            if (!Groups.TryGetValue(key, out group!)) Groups[key] = group = new();
        }
        var pending = group.RunAsync(token => WakeAsync(device, auth, group, token), ct);
        // 十几秒内同一台刚唤醒过会直接放行：没真在唤醒，界面上不用改文案
        if (pending.IsCompleted) return await pending.ConfigureAwait(false);
        waking?.Invoke(true);
        try
        {
            return await pending.ConfigureAwait(false);
        }
        finally
        {
            waking?.Invoke(false);
        }
    }

    private static async Task<bool> WakeAsync(MijiaDevice device, MijiaAuth auth, CameraWakeGroup group, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || AppSettingsStore.CameraLanOnly) return false;

        // 门铃 / 猫眼的 Wi-Fi 控制器本来就报在线，真正睡的是视频主机；
        // MIoT 规格里没有 p2p-stream 动作，只能发插件同款 wakeup_host。
        if (WakeMethod(device.Model) is { } wakeMethod &&
            await WakeRpcAsync(device, auth, wakeMethod, ct).ConfigureAwait(false))
            return true;

        var actions = await ResolveActionsAsync(device, auth, group, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || AppSettingsStore.CameraLanOnly) return false;
        actions = ApplyPreference(device, actions);
        if (actions.Length > 0)
        {
            using var client = new MijiaClient(auth);
            foreach (var hit in actions)
            {
                try
                {
                    CameraOpenLog.Write($"请求开流唤醒 型号={device.Model} siid={hit.Siid} aiid={hit.Aiid}");
                    await client.RunActionAsync(device.Did, hit.Siid, hit.Aiid).WaitAsync(ct).ConfigureAwait(false);
                    CameraOpenLog.Write($"开流唤醒已受理 型号={device.Model} siid={hit.Siid} aiid={hit.Aiid}");
                    RememberAction(device, hit);
                    // 云端受理与视频主机上线有时间差，双摄的两个格子都要等这一段。
                    await Task.Delay(device.IsDoorLockCamera ? 1_800 : 900, ct).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (DeviceActionRejectedException ex)
                {
                    CameraOpenLog.Write($"唤醒被拒 型号={device.Model} siid={hit.Siid} aiid={hit.Aiid} code={ex.Code}");
                }
                catch (MijiaApiException ex)
                {
                    CameraOpenLog.Write($"云端唤醒失败 型号={device.Model} siid={hit.Siid} aiid={hit.Aiid} code={ex.Code}");
                }
                catch (Exception ex)
                {
                    CameraOpenLog.Write($"唤醒失败 型号={device.Model} siid={hit.Siid} aiid={hit.Aiid} {ex.GetType().Name}");
                }
            }
        }

        // 规格已完整解析且本来就没有任何动作时跳过：这类设备没有云端唤醒能力，
        // 再发必然被拒的 wakeup 只会白等一次失败、拖慢开流。
        if (group.SpecResolved && group.Actions.Length == 0) return false;

        // 旧锁未公开猫眼动作，或规格里的动作都被设备拒绝时，仍按猫眼同款 wakeup 叫一次。
        return device.IsDoorLockCamera && await WakeRpcAsync(device, auth, "wakeup", ct).ConfigureAwait(false);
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
        MijiaDevice device, MijiaAuth auth, string method, CancellationToken ct)
    {
        var model = device.Model;
        object request = string.Equals(model, "madv.cateye.mi3iot", StringComparison.Ordinal)
            ? new { id = 1, method, model, @params = new { @params = new { video = "1" } } }
            : new { id = 1, method, @params = new { video = "1" } };
        try
        {
            using var client = new MijiaClient(auth);
            var response = await client.HomeRpcAsync(device.Did, request).WaitAsync(ct).ConfigureAwait(false);
            if (RpcRejected(response))
            {
                CameraOpenLog.Write($"唤醒被拒 型号={model} method={method}");
                return false;
            }
            CameraOpenLog.Write($"开流唤醒已受理 型号={model} method={method}");
            await Task.Delay(900, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CameraOpenLog.Write($"唤醒失败 型号={model} method={method} {ex.GetType().Name}");
            return false;
        }
    }

    internal static bool RpcRejected(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Array) return result.EnumerateArray().Any(RpcRejected);
        if (result.ValueKind != JsonValueKind.Object) return result.ValueKind == JsonValueKind.False;
        return (result.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            || ReadInt(result, "code") < 0
            || (result.TryGetProperty("result", out var nested) && RpcRejected(nested));
    }

    // 已加载的设备规格优先。动作号必须属于猫眼所在的服务，不能按动作名在整把锁上查找。
    internal static (int Siid, int Aiid)? DoorCameraAction(MijiaDevice device)
    {
        var actions = DoorCameraActions(device);
        return actions.Length > 0 ? actions[0] : null;
    }

    /// <summary>
    /// 按优先级列出可用的唤醒动作：
    /// 门锁猫眼自己的 wake-up（door-lock-camera）、可视门铃服务的 wake-up（video-doorbell，
    /// 小米智能门锁 M40 Pro 这类新锁用这个）、通用的 p2p-stream start-p2p-stream。
    /// </summary>
    internal static (int Siid, int Aiid)[] DoorCameraActions(MijiaDevice device)
    {
        var spec = device.Spec;
        var actions = new List<(int Siid, int Aiid)>();
        var camera = spec?.Properties.FirstOrDefault(p => p.ServiceName == "door-lock-camera"
            && p.Name == "live-video-streaming" && p.Siid > 0);
        if (camera != null)
        {
            var wake = spec!.Actions.FirstOrDefault(a => a.Siid == camera.Siid && a.Name == "wake-up");
            if (wake != null) AddWakeIfNoArgs(actions, wake);
        }
        if (spec?.HasService("video-doorbell") == true)
        {
            var wake = spec.Actions.FirstOrDefault(a => a.ServiceName == "video-doorbell" && a.Name == "wake-up");
            if (wake != null) AddWakeIfNoArgs(actions, wake);
        }
        if (spec != null)
        {
            var start = spec.Actions.FirstOrDefault(a => a.ServiceName == "p2p-stream"
                && a.Name == "start-p2p-stream");
            if (start != null) AddWakeIfNoArgs(actions, start);
        }
        if (actions.Count > 0) return actions.Distinct().ToArray();

        // xiaomi.lock.s2 的 v1、v2 均为 17/3。规格尚未到达时，首个告警窗口也能唤醒。
        // 已加载的服务或动作与这组编号冲突时，继续查真实规格，不能猜用其它动作。
        if (device.Model.Equals(MijiaDevice.XiaomiLockS2, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(device.SpecType) || device.SpecType is
                "urn:miot-spec-v2:device:lock:0000A038:xiaomi-s2:1" or "urn:miot-spec-v2:device:lock:0000A038:xiaomi-s2:2")
            && (camera == null || camera.Siid == 17)
            && spec?.Actions.Any(a => a.Siid == 17 && a.Aiid == 3) != true
            && spec?.Properties.Any(p => p.Siid == 17 && p.ServiceName != "door-lock-camera") != true)
            return [(17, 3)];
        return [];
    }

    private static void AddWakeIfNoArgs(List<(int Siid, int Aiid)> actions, SpecActionDef action)
    {
        if (action.Aiid > 0 && action.InputCount == 0 && action.Inputs.Count == 0)
            actions.Add((action.Siid, action.Aiid));
    }

    /// <summary>把上次在这台设备上真正受理的动作排到最前，其它候选仍保留作回退。</summary>
    internal static (int Siid, int Aiid)[] PreferFirst((int Siid, int Aiid)[] actions,
        (int Siid, int Aiid)? preferred)
    {
        if (actions.Length <= 1 || preferred is not { } p) return actions;
        var index = Array.IndexOf(actions, p);
        if (index <= 0) return actions;
        var ordered = new (int Siid, int Aiid)[actions.Length];
        ordered[0] = actions[index];
        var n = 1;
        for (var i = 0; i < actions.Length; i++)
            if (i != index) ordered[n++] = actions[i];
        return ordered;
    }

    private static (int Siid, int Aiid)[] ApplyPreference(MijiaDevice device, (int Siid, int Aiid)[] actions)
    {
        if (actions.Length <= 1 || string.IsNullOrEmpty(device.Did)) return actions;
        lock (PrefGate)
        {
            _preferred ??= LoadPreferred();
            if (_preferred.TryGetValue(device.Did, out var pref)
                && (string.IsNullOrEmpty(pref.Model) || string.Equals(pref.Model, device.Model, StringComparison.OrdinalIgnoreCase)))
                return PreferFirst(actions, (pref.Siid, pref.Aiid));
        }
        return actions;
    }

    private static void RememberAction(MijiaDevice device, (int Siid, int Aiid) hit)
    {
        if (string.IsNullOrEmpty(device.Did)) return;
        lock (PrefGate)
        {
            _preferred ??= LoadPreferred();
            var model = device.Model ?? "";
            if (_preferred.TryGetValue(device.Did, out var old)
                && old.Siid == hit.Siid && old.Aiid == hit.Aiid && old.Model == model) return;
            _preferred[device.Did] = new WakePreference(hit.Siid, hit.Aiid, model);
            SavePreferred();
        }
    }

    private static Dictionary<string, WakePreference> LoadPreferred()
    {
        var map = new Dictionary<string, WakePreference>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(PreferenceFile)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(PreferenceFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var item in doc.RootElement.EnumerateObject())
            {
                var value = item.Value;
                if (value.ValueKind != JsonValueKind.Object) continue;
                var siid = ReadInt(value, "siid");
                var aiid = ReadInt(value, "aiid");
                if (siid <= 0 || aiid <= 0) continue;
                var model = value.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? ""
                    : "";
                map[item.Name] = new WakePreference(siid, aiid, model);
            }
        }
        catch
        {
            // 记录损坏时重新学一次，不影响唤醒。
        }
        return map;
    }

    private static void SavePreferred()
    {
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "camera");
            Directory.CreateDirectory(dir);
            var root = new JsonObject();
            if (_preferred != null)
            {
                foreach (var (did, pref) in _preferred)
                {
                    root[did] = new JsonObject
                    {
                        ["siid"] = pref.Siid,
                        ["aiid"] = pref.Aiid,
                        ["model"] = pref.Model
                    };
                }
            }
            File.WriteAllText(PreferenceFile, root.ToJsonString());
        }
        catch
        {
            // 记不下来只是下次按规格顺序再试一遍，不阻塞开播。
        }
    }

    private static async Task<(int Siid, int Aiid)[]> ResolveActionsAsync(MijiaDevice device, MijiaAuth auth,
        CameraWakeGroup group, CancellationToken ct)
    {
        var known = DoorCameraActions(device);
        if (known.Length > 0) return known;
        lock (Gate)
            if (group.SpecResolved) return group.Actions;

        // 规格已经加载且明确声明了摄像头服务（p2p-stream / video-doorbell 等）：DoorCameraActions
        // 没找到任何唤醒动作，说明这台规格里本来就没有，不必再联网查一遍拖慢首轮连接。
        if (device.Spec?.HasCamera == true)
        {
            lock (Gate)
            {
                group.Actions = [];
                group.SpecResolved = true;
            }
            return [];
        }

        // 查规格最多等 4 秒：这一步只是「顺手叫一声」，不能把开播本身拖住
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));

        JsonElement? spec;
        try
        {
            spec = await LoadSpecAsync(device, auth, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 规格查太久：本次不唤醒，也不记住结论，下次还能再试
            return [];
        }

        // 规格没拿到（超时 / 网络不通）不算「这台没有唤醒动作」：下次还能再问。
        if (spec is not { } json || !json.TryGetProperty("services", out var services)
            || services.ValueKind != JsonValueKind.Array || services.GetArrayLength() == 0) return [];
        var hits = FindStartActions(json);

        lock (Gate)
        {
            group.Actions = hits;
            group.SpecResolved = true;
        }
        return hits;
    }

    /// <summary>
    /// 先问设备级规格（最准，含该机型的真实 iid），拿不到再退回公开规格站。
    /// 查询失败不缓存，避免一次超时阻止之后的唤醒。
    /// </summary>
    private static async Task<JsonElement?> LoadSpecAsync(MijiaDevice device, MijiaAuth auth, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            try
            {
                using var client = new MijiaClient(auth);
                var local = await client.GetSpecAsync(device.Did).WaitAsync(ct).ConfigureAwait(false);
                if (local.ValueKind == JsonValueKind.Object && local.TryGetProperty("services", out var services)
                    && services.ValueKind == JsonValueKind.Array && services.GetArrayLength() > 0) return local;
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

    /// <summary>有专用的猫眼唤醒动作时优先使用，通用开流动作只在 p2p-stream 服务内查找。</summary>
    internal static (int Siid, int Aiid)? FindStartAction(JsonElement spec)
    {
        var actions = FindStartActions(spec);
        return actions.Length > 0 ? actions[0] : null;
    }

    internal static (int Siid, int Aiid)[] FindStartActions(JsonElement spec)
    {
        if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("services", out var services)
            || services.ValueKind != JsonValueKind.Array)
            return [];

        (int Siid, int Aiid)? doorCamera = null;
        (int Siid, int Aiid)? doorbell = null;
        (int Siid, int Aiid)? start = null;
        foreach (var service in services.EnumerateArray())
        {
            var type = ReadType(service, "service");
            if (type is not ("door-lock-camera" or "video-doorbell" or "p2p-stream")) continue;
            var siid = ReadInt(service, "iid");
            if (siid <= 0) continue;
            if (!service.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var action in actions.EnumerateArray())
            {
                var aiid = ReadInt(action, "iid");
                if (aiid <= 0) continue;
                var name = ReadType(action, "action");
                if (type is "door-lock-camera" or "video-doorbell" && name == "wake-up")
                {
                    if (action.TryGetProperty("in", out var args)
                        && (args.ValueKind != JsonValueKind.Array || args.GetArrayLength() != 0)) continue;
                    if (type == "door-lock-camera") doorCamera ??= (siid, aiid);
                    else doorbell ??= (siid, aiid);
                }
                if (type == "p2p-stream" && name == "start-p2p-stream") start ??= (siid, aiid);
            }
        }
        var result = new List<(int Siid, int Aiid)>(3);
        if (doorCamera is { } a) result.Add(a);
        if (doorbell is { } b) result.Add(b);
        if (start is { } c) result.Add(c);
        return result.ToArray();
    }

    private static string ReadType(JsonElement element, string kind)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String) return "";
        var type = t.GetString() ?? "";
        if (!type.Contains(':')) return type;
        var parts = type.Split(':');
        return parts.Length >= 5 && parts[0] == "urn" && parts[2] == kind ? parts[3] : "";
    }

    private static int ReadInt(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var iid)
            ? iid
            : 0;
}

/// <summary>同一账号、同一设备的镜头共享唤醒和等待。最后一个观看者离开才取消请求。</summary>
internal sealed class CameraWakeGroup
{
    private readonly object _gate = new();
    private Task<bool>? _pending;
    private CancellationTokenSource? _stop;
    private int _viewers;
    private long? _lastSuccess;
    private bool _closed;

    internal bool SpecResolved;
    internal (int Siid, int Aiid)[] Actions = [];

    internal async Task<bool> RunAsync(Func<CancellationToken, Task<bool>> wake, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<bool> pending;
        lock (_gate)
        {
            if (_closed) return false;
            if (_pending == null)
            {
                if (_lastSuccess is { } last && Environment.TickCount64 - last < 15_000) return true;
                _stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var token = _stop.Token;
                _pending = Task.Run(async () =>
                {
                    try
                    {
                        return await wake(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // 唤醒超时仍可直接尝试握手，不能把设备当成已唤醒。
                        return false;
                    }
                });
            }
            pending = _pending;
            _viewers++;
        }

        try
        {
            return await pending.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (--_viewers == 0)
                {
                    if (pending.IsCompletedSuccessfully && pending.Result) _lastSuccess = Environment.TickCount64;
                    if (!pending.IsCompleted) _stop!.Cancel();
                    _stop!.Dispose();
                    _stop = null;
                    _pending = null;
                }
            }
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            _closed = true;
            _stop?.Cancel();
        }
    }
}
