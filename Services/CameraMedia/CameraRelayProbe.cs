// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 中继 M2 第一步（只读）：这台摄像机的规格里到底有没有 p2p-stream 服务，
/// 有的话它的 start-p2p-stream / stop-stream 方法号是多少。
///
/// 用法：MiHomeHub.exe --camera-relay-probe [did]
/// 输出：控制台摘要 + %APPDATA%\Feiyu\MiHomeHub\diagnostics\camera-relay-probe\ 下的规格原文
/// 不调用任何方法，不改设备状态，不落令牌。
/// </summary>
public static class CameraRelayProbe
{
    private const string ServiceMark = ":service:p2p-stream:";

    public static async Task RunAsync(string? did, bool call = false, string mode = "a", int waitMs = 2000)
    {
        var devices = DeviceCacheStore.Load() ?? new List<MijiaDevice>();
        var device = did != null
            ? devices.FirstOrDefault(d => d.Did == did)
            // 带屏音箱也算「摄像头设备」：默认挑一台真摄像机，别拿音箱的规格来回答这个问题
            : devices.FirstOrDefault(d => d.IsCamera && d.Model.Contains("camera", StringComparison.OrdinalIgnoreCase))
              ?? devices.FirstOrDefault(d => d.IsCamera);

        if (device == null)
        {
            Console.WriteLine("没有找到摄像头设备：先在程序里同步一次设备列表，或直接用 --camera-relay-probe <did>。");
            return;
        }

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            Console.WriteLine("!! 没有登录态：先在程序里登录一次");
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            Console.WriteLine("!! 登录态续期失败");
            return;
        }

        Console.WriteLine($"设备：{device.Name} / {device.Model} / {device.Did}");

        var (maybeSpec, source) = await LoadSpecAsync(device, auth).ConfigureAwait(false);
        if (maybeSpec is not { } spec)
        {
            Console.WriteLine("!! 设备级规格与公开规格都没拿到");
            return;
        }
        Console.WriteLine($"规格来源：{source}");

        if (!TryGetServices(spec, out var services))
        {
            Console.WriteLine("!! 规格里没有 services[]，接口形态可能变了");
            WriteRaw(device.Did, spec.GetRawText());
            return;
        }

        Console.WriteLine($"服务数：{services.Count}");

        var p2p = services.FirstOrDefault(s => ReadType(s).Contains(ServiceMark, StringComparison.Ordinal));
        if (p2p.ValueKind != JsonValueKind.Object)
        {
            Console.WriteLine("结论：这台设备的规格里没有 p2p-stream 服务 —— 中继无法用云端开流唤醒，转 C 方案。");
            DumpServices(services);
            WriteRaw(device.Did, spec.GetRawText());
            return;
        }

        var siid = ReadInt(p2p, "iid");
        Console.WriteLine($"p2p-stream 服务：siid={siid}  {ReadType(p2p)}");

        var start = FindAction(p2p, "start-p2p-stream");
        var stop = FindAction(p2p, "stop-stream");

        if (start == null)
        {
            Console.WriteLine("结论：有 p2p-stream 服务，但没有 start-p2p-stream 方法。");
        }
        else
        {
            Console.WriteLine($"  start-p2p-stream：aiid={start.Value.Aiid}");
            Console.WriteLine($"  → 待验证调用：did={device.Did} siid={siid} aiid={start.Value.Aiid}");
        }

        Console.WriteLine(stop == null
            ? "  stop-stream：没有（关闭时只能靠断开连接）"
            : $"  stop-stream：aiid={stop.Value.Aiid}");

        DumpServices(services);
        var path = WriteRaw(device.Did, spec.GetRawText());
        if (path != null) Console.WriteLine($"规格原文：{path}");

        if (!call) return;
        if (start == null)
        {
            Console.WriteLine("!! 没有 start-p2p-stream，无法做实验 A");
            return;
        }
        await ExperimentCallAsync(device, auth, siid, start.Value.Aiid, stop?.Aiid ?? 0, mode, waitMs)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 只读：逐台摄像机读一条普通属性（camera-control.on，siid=2 piid=1），看云端这条链路通不通。
    /// 返回 -704042011 就是设备云认为它离线——云端开流（M2）这类动作一律没戏，先把设备接回云端再说。
    /// </summary>
    public static async Task CloudCheckAsync(string? onlyDid)
    {
        var devices = DeviceCacheStore.Load() ?? new List<MijiaDevice>();
        var cameras = devices
            .Where(d => onlyDid == null || d.Did == onlyDid)
            .Where(d => onlyDid != null || d.IsCamera)
            .ToList();
        if (cameras.Count == 0)
        {
            Console.WriteLine("没有找到摄像头设备：先在程序里同步一次设备列表。");
            return;
        }

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            Console.WriteLine("!! 没有登录态：先在程序里登录一次");
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            Console.WriteLine("!! 登录态续期失败");
            return;
        }

        Console.WriteLine($"-- 云端可达性（读 siid=2 piid=1）共 {cameras.Count} 台 --");
        using var client = new MijiaClient(auth);
        foreach (var camera in cameras)
        {
            string text;
            try
            {
                var prop = await client.GetPropAsync(camera.Did, 2, 1).ConfigureAwait(false);
                var code = prop.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                var value = prop.TryGetProperty("value", out var v) ? v.ToString() : "?";
                text = code == 0 ? $"在线（value={value}）" : $"{DescribeCode(code)}（code={code}）";
            }
            catch (Exception ex)
            {
                text = "读失败：" + ex.GetBaseException().Message;
            }
            Console.WriteLine($"  {camera.Name} / {camera.Did}：{text}");
        }
    }

    /// <summary>把 MIoT 的 -70xxxyzzz 翻成一句人话；yyy 位置码与 zzz 错误码都按官方表来。</summary>
    private static string DescribeCode(int code)
    {
        if (code == 0) return "成功";
        var digits = Math.Abs(code).ToString();
        if (digits.Length != 9 || !digits.StartsWith("70", StringComparison.Ordinal)) return "未知错误码";
        var zzz = int.Parse(digits.Substring(6, 3));
        return zzz switch
        {
            11 => "设备离线",
            15 => "方法执行失败",
            25 => "方法参数个数不匹配",
            35 => "方法参数值错误",
            36 => "设备操作超时",
            100 => "设备当前状态不允许",
            2 => "服务不存在",
            5 => "方法不存在",
            1 => "设备不存在",
            _ => "错误码 " + zzz
        };
    }

    /// <summary>
    /// 实验 A（会改设备状态）：调一次 start-p2p-stream，等 2 秒，再强制走中继取 20 帧。
    /// 结尾无论成败都调 stop-stream 收尾；中继成功出帧就说明这条路真的通了。
    /// mode=b：顺序反过来——先开中继会话，会话挂着的时候再调动作，看摄像机是否因此加入。
    /// mode=c：动作后连续试三轮中继，排除「设备注册需要时间」。
    /// </summary>
    private static async Task ExperimentCallAsync(MijiaDevice device, MijiaAuth auth, int siid, int startAiid,
        int stopAiid, string mode = "a", int waitMs = 2000)
    {
        Console.WriteLine($"-- 调用 start-p2p-stream：did={device.Did} siid={siid} aiid={startAiid} --");

        // 先读一条普通属性：能读回说明云端这条链路对设备是通的，action 被拒就是方法侧的事；
        // 读不回来就是「设备云认为它离线」，那再调多少次都一样。
        try
        {
            using var readClient = new MijiaClient(auth);
            var prop = await readClient.GetPropAsync(device.Did, 2, 1).ConfigureAwait(false);
            var code = prop.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            var value = prop.TryGetProperty("value", out var v) ? v.ToString() : "?";
            Console.WriteLine($"属性读回 siid=2 piid=1：code={code} value={value}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"属性读回失败：{ex.GetBaseException().Message}");
        }

        try
        {
            // b：先让中继会话挂起来，动作在会话中途下发——顺序可能决定摄像机认不认这条会话
            if (mode == "b")
            {
                await RelayWhileCallingAsync(device, auth, siid, startAiid).ConfigureAwait(false);
                await StopAsync(device, auth, siid, stopAiid).ConfigureAwait(false);
                return;
            }

            using (var client = new MijiaClient(auth))
            {
                await client.RunActionAsync(device.Did, siid, startAiid).ConfigureAwait(false);
            }
            Console.WriteLine("调用返回：成功");
        }
        catch (DeviceActionRejectedException ex)
        {
            Console.WriteLine($"调用被拒：code={ex.Code} siid={ex.Siid} aiid={ex.Aiid}");
            return;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"调用失败：{ex.GetBaseException().Message}");
            return;
        }

        await Task.Delay(Math.Max(0, waitMs)).ConfigureAwait(false);

        // c：动作后连试三轮，给设备留出「按云端调度去登记」的时间
        var rounds = mode == "c" ? 3 : 1;
        CameraGo2Rtc.ForceCloud = true;
        CameraGo2Rtc.ForceRelay = true;
        try
        {
            for (var round = 1; round <= rounds; round++)
            {
                Console.WriteLine($"-- 强制中继取流 20 帧（第 {round}/{rounds} 轮，成功即说明 0x28/0xD0 已回来） --");
                await CameraLiveProbe.RunAsync(device.Did, 20).ConfigureAwait(false);
                if (round < rounds) await Task.Delay(4000).ConfigureAwait(false);
            }
        }
        finally
        {
            CameraGo2Rtc.ForceRelay = false;
            CameraGo2Rtc.ForceCloud = false;
        }

        await StopAsync(device, auth, siid, stopAiid).ConfigureAwait(false);
    }

    /// <summary>
    /// 实验 B：中继会话先建立，握手中途（3.5 秒时）再下发动作。
    /// 会话失败会自己收尾，所以这里连试三轮，每轮都在中途补一次动作。
    /// </summary>
    private static async Task RelayWhileCallingAsync(MijiaDevice device, MijiaAuth auth, int siid, int startAiid)
    {
        CameraGo2Rtc.ForceCloud = true;
        CameraGo2Rtc.ForceRelay = true;
        try
        {
            for (var round = 1; round <= 3; round++)
            {
                Console.WriteLine($"-- 中继会话先开，第 {round}/3 轮：3.5 秒后下发动作 --");
                var live = CameraLiveProbe.RunAsync(device.Did, 20);
                await Task.Delay(3500).ConfigureAwait(false);
                try
                {
                    using var client = new MijiaClient(auth);
                    await client.RunActionAsync(device.Did, siid, startAiid).ConfigureAwait(false);
                    Console.WriteLine("  会话中途下发动作：成功");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  会话中途下发动作失败：{ex.GetBaseException().Message}");
                }
                await live.ConfigureAwait(false);
                if (round < 3) await Task.Delay(1500).ConfigureAwait(false);
            }
        }
        finally
        {
            CameraGo2Rtc.ForceRelay = false;
            CameraGo2Rtc.ForceCloud = false;
        }
    }

    /// <summary>收尾：调 stop-stream 让设备停下这次开流。</summary>
    private static async Task StopAsync(MijiaDevice device, MijiaAuth auth, int siid, int stopAiid)
    {
        if (stopAiid <= 0)
        {
            Console.WriteLine("-- 没有 stop-stream，跳过收尾 --");
            return;
        }

        Console.WriteLine($"-- 收尾 stop-stream：siid={siid} aiid={stopAiid} --");
        try
        {
            using var client = new MijiaClient(auth);
            await client.RunActionAsync(device.Did, siid, stopAiid).ConfigureAwait(false);
            Console.WriteLine("收尾返回：成功");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"收尾失败（不影响结论）：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 先问设备级规格（最准，含该机型的真实 iid）；这条接口对部分机型会回加密 + gzip，
    /// 解析不了就退回公开规格站——同一个 spec_type 的实例号是一样的。
    /// </summary>
    private static async Task<(JsonElement? Spec, string Source)> LoadSpecAsync(MijiaDevice device, MijiaAuth auth)
    {
        try
        {
            using var client = new MijiaClient(auth);
            var local = await client.GetSpecAsync(device.Did).ConfigureAwait(false);
            if (local.ValueKind == JsonValueKind.Object) return (local, "设备级 getspec");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"设备级规格不可用：{ex.GetBaseException().Message}");
        }

        foreach (var type in PublicTypes(device))
        {
            var url = "https://miot-spec.org/miot-spec-v2/instance?type=" + Uri.EscapeDataString(type);
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var json = await http.GetStringAsync(url).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    return (doc.RootElement.Clone(), "公开规格 " + type);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"公开规格 {type} 失败：{ex.GetBaseException().Message}");
            }
        }

        return (null, "");
    }

    /// <summary>公开规格站可试的实例名：设备上报的 spec_type，以及去掉最后一段版本号 / ID 的写法。</summary>
    private static IEnumerable<string> PublicTypes(MijiaDevice device)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var type = device.SpecType?.Trim() ?? "";
        if (type.Length > 0 && seen.Add(type)) yield return type;

        var cut = type.LastIndexOf(':');
        if (cut > 0)
        {
            var trimmed = type[..cut];
            if (seen.Add(trimmed)) yield return trimmed;
        }
    }

    private static bool TryGetServices(JsonElement spec, out List<JsonElement> services)
    {
        services = new List<JsonElement>();
        if (spec.ValueKind != JsonValueKind.Object) return false;
        if (!spec.TryGetProperty("services", out var arr) || arr.ValueKind != JsonValueKind.Array) return false;
        services.AddRange(arr.EnumerateArray());
        return services.Count > 0;
    }

    /// <summary>在某个服务里按方法名找 aiid；方法名只认 urn 里的那一段，不匹配描述文字。</summary>
    private static (int Aiid, string Type)? FindAction(JsonElement service, string actionName)
    {
        if (!service.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var mark = $":action:{actionName}:";
        foreach (var action in arr.EnumerateArray())
        {
            if (!ReadType(action).Contains(mark, StringComparison.Ordinal)) continue;
            return (ReadInt(action, "iid"), ReadType(action));
        }
        return null;
    }

    private static void DumpServices(List<JsonElement> services)
    {
        Console.WriteLine("-- 服务一览（只列方法与属性个数） --");
        foreach (var s in services)
        {
            var type = ReadType(s);
            var name = type.Length > 0 ? type : "(无 type)";
            var props = s.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Array ? p.GetArrayLength() : 0;
            var acts = s.TryGetProperty("actions", out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
            Console.WriteLine($"  siid={ReadInt(s, "iid"),-2} {name}  属性 {props} / 方法 {acts}");
        }
    }

    private static string ReadType(JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : 0;

    private static string? WriteRaw(string did, string json)
    {
        try
        {
            var dir = Path.Combine(AppPaths.DiagnosticsDir, "camera-relay-probe");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"spec-{did}.json");
            File.WriteAllText(path, json, Encoding.UTF8);
            return path;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"!! 规格原文落盘失败：{ex.GetBaseException().Message}");
            return null;
        }
    }
}
