// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.Scenes;

namespace MiHomeHub.Services;

/// <summary>
/// 「换设备」的云端可行性探针：验证把自动化里的设备 did / siid / piid 换掉之后，
/// AppSceneService/Edit 会不会照收。
///
/// 做法：克隆一条真实自动化（关闭态、名字带 ZZ-TEST）→ 用正式代码的改写器把旧设备换成同型号的另一台
/// → 提交 → 读回核对 did 确实变了 → 立刻删除。原有对象一个字不动。
///
/// 用法：MiHomeHub.exe --replace-probe
/// 输出：%APPDATA%\Feiyu\MiHomeHub\replace-probe\
/// </summary>
internal static class DeviceReplaceProbe
{
    private const string SceneBase = "/appgateway/miot/appsceneservice/AppSceneService/";
    private const int AppVersion = 14;

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string _dir = "";
    private static readonly StringBuilder Log = new();
    private static MijiaClient? _client;

    public static async Task RunAsync()
    {
        _dir = Path.Combine(AppPaths.DiagnosticsDir, "replace-probe");
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir)) { try { File.Delete(f); } catch { /* 上次残留的文件被占用就跳过 */ } }

        W($"MiHomeHub 换设备探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W($"输出目录：{_dir}");
        W("原则：只克隆一条关闭态测试自动化，改完立即删除；现有对象不动。");
        W("");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            W("!! 没有登录态：请先在主程序里登录后重跑");
            Finish();
            return;
        }
        if (!auth.HasValidAuth())
        {
            var ok = await auth.RefreshServiceTokenAsync();
            W($".. serviceToken 续期{(ok ? "成功" : "失败：" + (auth.LastRefreshError ?? "未知"))}");
            if (!ok) { Finish(); return; }
        }
        _client = new MijiaClient(auth);

        var homes = await _client.GetHomesAsync(forceRefresh: true);
        if (homes.Count == 0) { W("!! 没有家庭"); Finish(); return; }

        foreach (var home in homes)
        {
            W($"===== 家庭「{home.Name}」 =====");
            await ProbeHomeAsync(home);
            W("");
        }

        Finish();
    }

    private static async Task ProbeHomeAsync(MijiaHome home)
    {
        List<MijiaDevice> devices;
        List<MijiaScene> scenes;
        try
        {
            devices = await _client!.GetDevicesAsync(home);
            scenes = (await _client.GetSceneBundleAsync())
                .Where(s => string.Equals(s.HomeId, home.Id, StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception ex)
        {
            W($"!! 拉设备 / 场景失败：{ex.Message}");
            return;
        }

        W($"设备 {devices.Count} 台，场景 {scenes.Count} 条");

        var refs = DeviceReplaceRunner.CollectReferences(scenes);
        W($"报文里被引用到的设备 {refs.Count} 台");

        // 找一对同型号设备：旧的在报文里，新的在账号里。
        // 优先挑「存在把旧设备当触发条件的自动化」的那一对——触发条件的 extra_json / sub_props
        // 是最容易写错的一处，能验到最好。
        (DeviceReplaceRef Old, MijiaDevice New, MijiaScene Template, SceneReplaceResult Plan)? best = null;
        var bestScore = -1;

        foreach (var r in refs)
        {
            // 只验整机：灯组和 <did>.sN 子通道不参与替换
            if (r.Did.StartsWith("group.", StringComparison.OrdinalIgnoreCase)
                || r.Did.Contains(".s", StringComparison.Ordinal)) continue;

            var oldDevice = devices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, r.Did));
            var model = oldDevice?.Model ?? r.Model;
            if (string.IsNullOrEmpty(model)) continue;

            var neo = devices.FirstOrDefault(d =>
                !MijiaScene.SameDid(d.Did, r.Did)
                && !d.IsGroup
                && !d.IsChannelCard
                && !d.Did.Contains(".s", StringComparison.Ordinal)
                && string.Equals(d.Model, model, StringComparison.OrdinalIgnoreCase));
            if (neo == null) continue;

            var candidateMap = IdentityMap(r, neo);
            foreach (var scene in scenes)
            {
                if (scene.Raw == null || !scene.IsAutomation) continue;
                var candidatePlan = DeviceReplaceEngine.Analyze(scene, candidateMap);
                if (candidatePlan.TotalHits == 0) continue;

                var score = candidatePlan.TotalHits + (candidatePlan.TriggerHits > 0 ? 100 : 0) + (candidatePlan.HasBlockers ? 0 : 10);
                if (score <= bestScore) continue;
                bestScore = score;
                best = (r, neo, scene, candidatePlan);
            }
        }

        if (best == null)
        {
            W(".. 没有同型号的两台设备（或没有引用它的自动化），跳过写入实验");
            return;
        }

        var (oldRef, newDevice, template, plan) = best.Value;
        W($"旧设备：{oldRef.Name} ({oldRef.Did}) model={oldRef.Model}  引用 {oldRef.SceneCount} 条");
        W($"新设备：{newDevice.Name} ({newDevice.Did}) model={newDevice.Model}");

        var map = IdentityMap(oldRef, newDevice);
        W($"模板：「{template.Name}」 触发 {plan.TriggerHits} / 动作 {plan.ActionHits}");
        if (plan.HasBlockers)
        {
            foreach (var b in plan.Blockers) W("   阻断：" + b);
        }

        var before = await SceneMapAsync(home);
        var stamp = DateTime.Now.ToString("HHmmss");
        var testName = $"ZZ-TEST-REPLACE-{stamp}-可删";

        var body = (JsonObject)template.Raw!.DeepClone();
        body["scene_id"] = "0";
        body["name"] = testName;
        body["enable"] = false;
        body["enable_push"] = false;
        body["common_use"] = false;
        body["create_time"] = NowUnix();
        body["update_time"] = NowUnix();
        body["app_version"] = AppVersion;
        body["home_id"] = home.Id;
        body["owner_uid"] = home.Uid;
        Dump("01-before.json", body);

        DeviceReplaceEngine.ApplyInPlace(body, map);
        Dump("02-after.json", body);

        var edited = body.ToJsonString();
        W($"改写后报文里还有旧 did：{(edited.Contains(oldRef.Did, StringComparison.Ordinal) ? "有（需要看定位）" : "无")}");
        W($"改写后报文里有新 did：{(edited.Contains(newDevice.Did, StringComparison.Ordinal) ? "有" : "无")}");

        W("提交 Edit…");
        try
        {
            var raw = await _client!.RequestRawAsync(SceneBase + "Edit", body);
            W("回包：" + Truncate(raw.GetRawText(), 600));
        }
        catch (Exception ex)
        {
            W("!! 提交异常：" + ex.Message);
            return;
        }

        var created = await WaitNewSceneAsync(home, before, testName);
        if (created == null)
        {
            W("!! 没等到新场景，无法核对读回结果");
            return;
        }

        W($"✓ 新建成功 scene_id={created.Value.Id}");
        var readBack = await FindSceneRawAsync(home, created.Value.Id);
        if (readBack is { } json)
        {
            Dump("03-readback.json", json);
            var text = json.ToJsonString();
            W($"读回里旧 did：{(text.Contains(oldRef.Did, StringComparison.Ordinal) ? "仍在 ✗" : "已消失 ✓")}");
            W($"读回里新 did：{(text.Contains(newDevice.Did, StringComparison.Ordinal) ? "在 ✓" : "没有 ✗")}");
        }
        else
        {
            W(".. 读回失败（GetSceneList 里找不到新 id）");
        }

        W("删除测试对象…");
        try
        {
            await _client!.RequestRawAsync(SceneBase + "Delete", new
            {
                app_version = AppVersion,
                scene_id = created.Value.Id,
                home_id = home.Id,
                owner_uid = home.Uid
            });
        }
        catch (Exception ex)
        {
            W("!! 删除异常：" + ex.Message);
        }

        var after = await SceneMapAsync(home);
        W(after.ContainsKey(created.Value.Id)
            ? $"!! 删除失败，请到米家 App 手动删除「{testName}」（关闭态，不会触发）"
            : $"✓ 已删除，场景数回到 {after.Count}（原 {before.Count}）");
    }

    private static DeviceReplaceMapping IdentityMap(DeviceReplaceRef oldRef, MijiaDevice newDevice) => new()
    {
        OldDid = oldRef.Did,
        NewDid = newDevice.Did,
        OldModel = string.IsNullOrEmpty(oldRef.Model) ? newDevice.Model : oldRef.Model,
        NewModel = newDevice.Model,
        OldName = oldRef.Name,
        NewName = newDevice.Name,
        NewUid = newDevice.Uid > 0 ? newDevice.Uid.ToString() : ""
    };

    private static async Task<JsonObject?> FindSceneRawAsync(MijiaHome home, string sceneId)
    {
        try
        {
            var raw = await _client!.RequestRawAsync(SceneBase + "GetSceneList",
                new { app_version = AppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid });
            var result = raw.TryGetProperty("result", out var r) ? r : raw;
            if (!result.TryGetProperty("scene_info_list", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("scene_id", out var sid) ? sid.ToString() : "";
                if (!string.Equals(id, sceneId, StringComparison.Ordinal)) continue;
                return JsonNode.Parse(item.GetRawText())?.AsObject();
            }
        }
        catch (Exception ex)
        {
            W($"     （读回场景失败：{ex.Message}）");
        }
        return null;
    }

    private static async Task<(string Id, string Name)?> WaitNewSceneAsync(
        MijiaHome home, Dictionary<string, string> before, string expectName)
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(1200);
            var now = await SceneMapAsync(home);
            var added = now.Where(p => !before.ContainsKey(p.Key)).ToList();
            if (added.Count == 0) continue;
            var hit = added.FirstOrDefault(p => p.Value.Contains("ZZ-TEST-REPLACE"));
            var pick = hit.Key != null ? hit : added[0];
            W($"     场景数 {before.Count} → {now.Count}，新增：{pick.Value}");
            return (pick.Key, pick.Value);
        }
        W($"     场景数仍为 {before.Count}，没有新增");
        return null;
    }

    private static async Task<Dictionary<string, string>> SceneMapAsync(MijiaHome home)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var raw = await _client!.RequestRawAsync(SceneBase + "GetSceneList",
                new { app_version = AppVersion, get_type = 2, home_id = home.Id, owner_uid = home.Uid });
            var result = raw.TryGetProperty("result", out var r) ? r : raw;
            if (!result.TryGetProperty("scene_info_list", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return map;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("scene_id", out var sid) ? sid.ToString() : "";
                var name = item.TryGetProperty("name", out var n) ? n.ToString() : "";
                if (id.Length > 0) map[id] = name;
            }
        }
        catch (Exception ex)
        {
            W($"     （取场景列表失败：{ex.Message}）");
        }
        return map;
    }

    private static string NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    private static void Dump(string file, JsonNode node)
    {
        try { File.WriteAllText(Path.Combine(_dir, file), node.ToJsonString(Pretty), Encoding.UTF8); } catch { /* 转储失败只影响这份报文，探针继续 */ }
    }

    private static void W(string line) => Log.AppendLine(line);

    private static void Finish()
    {
        try
        {
            File.WriteAllText(Path.Combine(_dir, "summary.txt"), Log.ToString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(_dir, "done.flag"), DateTime.Now.ToString("O"));
        }
        catch { /* 落盘失败不影响探针退出，日志里已有结论 */ }
    }
}
