// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 体脂秤记录接口探针（只读，不写云端任何数据）。
/// 目的：确认本地登录态能不能拉到米家 App「体脂秤 → 历史记录」里的那份数据，
/// 以及体脂率（bfp）、阻抗（bodyRes）到底是每条都有还是只在光脚测量时才带。
///
/// 用法：MiHomeHub.exe --scale-probe [did]
/// 输出：%APPDATA%\Feiyu\MiHomeHub\scale-probe\
///   summary.txt       每个接口的 code / 条数 / 解析结果
///   01-xxx.json ...   完整原始响应
/// </summary>
internal static class ScaleProbe
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly StringBuilder Log = new();
    private static string _dir = "";
    private static int _idx;

    public static async Task RunAsync(string? didArg)
    {
        _dir = Path.Combine(AppPaths.DiagnosticsDir, "scale-probe");
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir))
        {
            try { File.Delete(f); } catch { }
        }

        W($"MiHomeHub 体脂秤记录探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W($"输出目录：{_dir}");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            W("!! 没有登录态：请先在主程序里扫码登录后重跑");
            Finish();
            return;
        }

        if (!auth.HasValidAuth())
        {
            W(".. serviceToken 已过期，尝试用 passToken 续期");
            var ok = await auth.RefreshServiceTokenAsync();
            W($".. 续期{(ok ? "成功" : "失败：" + (auth.LastRefreshError ?? "未知"))}");
            if (!ok)
            {
                Finish();
                return;
            }
        }

        var client = new MijiaClient(auth);
        W($"uid = {client.UserId}");

        var target = FindTarget(didArg);
        if (target is null)
        {
            W("!! devices.json 里没找到体脂秤，退出");
            Finish();
            return;
        }

        var did = target["did"]?.GetValue<string>() ?? "";
        var model = target["model"]?.GetValue<string>() ?? "";
        W($"目标设备：{target["name"]}  model={model}  did={did}");

        var uid = client.UserId;

        // 1) 成员列表
        var members = new List<(string AccountId, string Name, int AccountCode)>();
        var listRaw = await ProbeAsync(client, "account-list", "/eco/scale/account/list",
            new { uid, deviceId = did, source = 2 });
        if (listRaw is { } r1 && r1.TryGetProperty("result", out var arr1) && arr1.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr1.EnumerateArray())
            {
                var accountId = Text(m, "accountId");
                var name = Text(m, "name");
                var code = Int(m, "accountCode");
                if (string.IsNullOrEmpty(accountId)) continue;
                members.Add((accountId, name, code));
                W($"   成员：name={name} accountId={accountId} accountCode={code} " +
                  $"sex={Text(m, "sex")} height={Text(m, "height")} birthday={Text(m, "birthday")}");
            }
        }
        W($"   成员数：{members.Count}");

        if (members.Count == 0)
        {
            // 没有成员不代表接口坏：再试不带 source / 带 source=0
            await ProbeAsync(client, "account-list-source0", "/eco/scale/account/list",
                new { uid, deviceId = did, source = 0 });
            await ProbeAsync(client, "account-list-nosource", "/eco/scale/account/list",
                new { uid, deviceId = did });
            Finish();
            return;
        }

        // 2) 每个成员的记录（近一年，按页往前翻，最多 3 页先看结构）
        var now = DateTimeOffset.Now;
        foreach (var member in members)
        {
            var begin = now;
            var end = now.AddDays(-365);
            for (var page = 0; page < 3; page++)
            {
                var raw = await ProbeAsync(client, $"getData-{Safe(member.AccountId)}-p{page}",
                    "/eco/scale/getData", new
                    {
                        uid,
                        accountId = member.AccountId,
                        did,
                        model,
                        param = new
                        {
                            filter = 1,
                            filterTime = 0,
                            filterMode = 1,
                            pageSize = 20,
                            beginTime = begin.ToUnixTimeMilliseconds(),
                            endTime = end.ToUnixTimeMilliseconds()
                        }
                    });

                if (raw is not { } rr || !rr.TryGetProperty("result", out var arr) ||
                    arr.ValueKind != JsonValueKind.Array) break;

                var count = arr.GetArrayLength();
                W($"   成员 {member.Name}({member.AccountId}) 第 {page} 页：{count} 条");
                if (count == 0) break;

                var oldest = DateTime.MinValue;
                foreach (var item in arr.EnumerateArray())
                {
                    var t = RecordTime(item);
                    W($"   - {t:yyyy-MM-dd HH:mm}  {Describe(item)}");
                    if (t != default && (oldest == default || t < oldest)) oldest = t;
                }

                if (count < 20 || oldest == default) break;
                begin = new DateTimeOffset(oldest.AddSeconds(-1));
                if (begin < end) break;
            }
        }

        // 3) 对照：不带 accountId、以及设备自身事件流，看是否还有别的来源
        await ProbeAsync(client, "getData-no-account", "/eco/scale/getData", new
        {
            uid,
            did,
            model,
            param = new
            {
                filter = 1, filterTime = 0, filterMode = 1, pageSize = 20,
                beginTime = now.ToUnixTimeMilliseconds(),
                endTime = now.AddDays(-365).ToUnixTimeMilliseconds()
            }
        });

        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await ProbeAsync(client, "device-data-event", "/user/get_user_device_data", new
        {
            did,
            uid,
            type = "event",
            key = "1.1",
            time_start = nowSec - 365L * 86400,
            time_end = nowSec,
            limit = 100
        });

        await VerifyBusinessAsync(client, did, model);

        Finish();
    }

    /// <summary>用正式业务代码再读一遍，确认解析链路和原始回包对得上。</summary>
    private static async Task VerifyBusinessAsync(MijiaClient client, string did, string model)
    {
        W("");
        W("== 业务层校验：ScaleHistoryService.LoadAsync");
        try
        {
            var history = await ScaleHistoryService.LoadAsync(client, did, model, days: 365).ConfigureAwait(false);
            var withFat = history.Records.Where(r => r.HasComposition).ToList();
            W($"   成员 {history.Members.Count} 位，记录 {history.Records.Count} 条，其中带体脂 {withFat.Count} 条");
            foreach (var r in withFat.TakeLast(3))
                W($"   - {r.Time:yyyy-MM-dd HH:mm}  {r.WeightKg}kg  体脂 {r.BodyFatPercent}%  阻抗 {r.Impedance}");

            var latest = withFat.LastOrDefault();
            if (latest is not null)
            {
                W("");
                W("   == 最近一条带成分记录的全部字段");
                W($"   体脂率 {latest.BodyFatPercent}%   BMI {latest.Bmi}   阻抗 {latest.Impedance}");
                W($"   骨骼肌率 {latest.SkeletalMusclePercent}%   肌肉量 {latest.MuscleMassKg}kg   骨骼肌指数 {latest.SkeletalMuscleIndex}");
                W($"   体水分 {latest.BodyWaterPercent}%   水分量 {latest.WaterMassKg}kg   蛋白质 {latest.ProteinPercent}%   蛋白质重量 {latest.ProteinMassKg}kg");
                W($"   骨量 {latest.BoneMassKg}kg   脂肪量 {latest.FatMassKg}kg   去脂体重 {latest.FatFreeMassKg}kg");
                W($"   内脏脂肪 {latest.VisceralFatLevel}   基础代谢 {latest.BasalMetabolism}kcal   身体年龄 {latest.BodyAge}岁   腰臀比 {latest.WaistHipRatio}");
                W($"   标准体重 {latest.StandardWeightKg}kg   计数 CompositionCount={latest.CompositionCount}");
            }
        }
        catch (Exception ex)
        {
            W($"   !! 失败：{ex.Message}");
        }
    }

    private static async Task<JsonElement?> ProbeAsync(MijiaClient client, string name, string uri, object body)
    {
        W("");
        W($"== [{_idx + 1:00}] {name}");
        W($"   POST {uri}");
        W($"   body {JsonSerializer.Serialize(body, Pretty).Replace(Environment.NewLine, " ")}");

        try
        {
            var ret = await client.RequestRawAsync(uri, body);
            var file = Path.Combine(_dir, $"{++_idx:00}-{Safe(name)}.json");
            await File.WriteAllTextAsync(file, ret.GetRawText(), new UTF8Encoding(false));

            var code = ret.TryGetProperty("code", out var c) ? c.ToString() : "?";
            var message = ret.TryGetProperty("message", out var m)
                ? (m.ValueKind == JsonValueKind.String ? m.GetString() : m.ToString()) : "";
            var count = ret.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Array
                ? res.GetArrayLength() : -1;

            W($"   -> code={code} message={message} result条数={count}");
            W($"   -> 落盘 {Path.GetFileName(file)}");
            return ret;
        }
        catch (Exception ex)
        {
            W($"   !! 调用失败：{ex.Message}");
            _idx++;
            return null;
        }
    }

    /// <summary>把一条记录压成一行关键值，重点看 bfp / bodyRes 是否有值。</summary>
    private static string Describe(JsonElement item)
    {
        if (!item.TryGetProperty("data", out var dataEl)) return "(无 data 字段)";
        var dataJson = dataEl.ValueKind == JsonValueKind.String ? dataEl.GetString() : dataEl.GetRawText();
        if (string.IsNullOrWhiteSpace(dataJson)) return "(data 为空)";

        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var d = doc.RootElement;
            var keys = d.ValueKind == JsonValueKind.Object
                ? string.Join(",", d.EnumerateObject().Select(p => p.Name)) : d.ValueKind.ToString();
            var weight = Num(d, "weight");
            var bmi = Num(d, "bmi");
            var bfp = Num(d, "bfp");
            var bfp1000 = Num(d, "bfp1000");
            var bodyRes = Num(d, "bodyRes");
            var nested = "";
            if (d.TryGetProperty("bodyResData", out var nd) && nd.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nd.GetString()))
                nested = $" bodyResData={Trim(nd.GetString()!, 160)}";

            return $"weight={weight} bmi={bmi} bfp={bfp} bfp1000={bfp1000} bodyRes={bodyRes}{nested} | keys=[{keys}]";
        }
        catch (Exception ex)
        {
            return $"(data 解析失败：{ex.Message})";
        }
    }

    private static DateTime RecordTime(JsonElement item)
    {
        if (item.TryGetProperty("createTime", out var c) && c.ValueKind == JsonValueKind.Number &&
            c.TryGetInt64(out var ms) && ms > 0)
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
        return default;
    }

    private static JsonObject? FindTarget(string? didArg)
    {
        var path = Path.Combine(AppPaths.DataDir, "devices.json");
        if (!File.Exists(path)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path));
            JsonArray? arr = root as JsonArray;
            // 新缓存格式是 { Version, Devices }，老格式是设备数组，两种都认
            if (arr is null && root is JsonObject envelope)
                arr = (envelope["Devices"] ?? envelope["devices"]) as JsonArray;
            if (arr is null) return null;
            var items = arr.OfType<JsonObject>().ToList();

            if (!string.IsNullOrWhiteSpace(didArg))
                return items.FirstOrDefault(o => string.Equals(o["did"]?.GetValue<string>(), didArg,
                    StringComparison.OrdinalIgnoreCase));

            return items.FirstOrDefault(o => (o["spec_type"]?.GetValue<string>() ?? "")
                       .Contains("device:scale", StringComparison.OrdinalIgnoreCase))
                   ?? items.FirstOrDefault(o => (o["model"]?.GetValue<string>() ?? "")
                       .Contains("scale", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    private static string Safe(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length <= 40 ? s : s[..40];
    }

    private static string Text(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.ToString(),
            _ => ""
        };
    }

    private static int Int(JsonElement obj, string name)
    {
        var text = Text(obj, name);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;
    }

    private static double Num(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static void W(string s) => Log.AppendLine(s);

    private static void Finish()
    {
        try
        {
            File.WriteAllText(Path.Combine(_dir, "summary.txt"), Log.ToString(), new UTF8Encoding(false));
        }
        catch { }
        Console.WriteLine(Log.ToString());
        Console.WriteLine($"== 结果目录：{_dir}");
    }
}
