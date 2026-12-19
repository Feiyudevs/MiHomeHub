// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>体脂秤上的一个成员（米家「成员管理」里的那几位）。</summary>
public sealed class ScaleMember
{
    public string AccountId { get; init; } = "";
    public string Name { get; init; } = "";
    public int Sex { get; init; }
    public int Height { get; init; }
    public int AccountCode { get; init; }

    /// <summary>主账号：默认展示他的记录。</summary>
    public bool IsPrimary => AccountCode == 1;
}

/// <summary>
/// 一次称重记录。重量必有；体脂/阻抗只有光脚测量的那几次才算得出来。
/// 其余成分（肌肉、水分、骨量、内脏脂肪……）跟着体脂一起回来，光脚那次才有值。
/// </summary>
public sealed class ScaleRecord
{
    public string AccountId { get; init; } = "";
    public DateTime Time { get; init; }
    public double WeightKg { get; init; }
    public double Bmi { get; init; }
    public double BodyFatPercent { get; init; }
    public double Impedance { get; init; }

    /// <summary>骨骼肌率（%）。</summary>
    public double SkeletalMusclePercent { get; init; }

    /// <summary>体水分率（%）。</summary>
    public double BodyWaterPercent { get; init; }

    /// <summary>蛋白质率（%）。</summary>
    public double ProteinPercent { get; init; }

    /// <summary>肌肉量（kg）。</summary>
    public double MuscleMassKg { get; init; }

    /// <summary>骨量（kg）。</summary>
    public double BoneMassKg { get; init; }

    /// <summary>内脏脂肪等级（1–30）。</summary>
    public double VisceralFatLevel { get; init; }

    /// <summary>基础代谢（kcal）。</summary>
    public double BasalMetabolism { get; init; }

    /// <summary>身体年龄（岁）。</summary>
    public double BodyAge { get; init; }

    /// <summary>脂肪量（kg）。</summary>
    public double FatMassKg { get; init; }

    /// <summary>去脂体重（kg）。</summary>
    public double FatFreeMassKg { get; init; }

    /// <summary>水分量（kg）。</summary>
    public double WaterMassKg { get; init; }

    /// <summary>蛋白质重量（kg）。</summary>
    public double ProteinMassKg { get; init; }

    /// <summary>腰臀比。</summary>
    public double WaistHipRatio { get; init; }

    /// <summary>标准体重（kg）。</summary>
    public double StandardWeightKg { get; init; }

    /// <summary>骨骼肌指数。</summary>
    public double SkeletalMuscleIndex { get; init; }

    public bool HasComposition => BodyFatPercent > 0;

    /// <summary>这次带回来几项成分（体脂、肌肉、水分等非零项）。</summary>
    public int CompositionCount
    {
        get
        {
            var n = 0;
            if (BodyFatPercent > 0) n++;
            if (SkeletalMusclePercent > 0) n++;
            if (BodyWaterPercent > 0) n++;
            if (ProteinPercent > 0) n++;
            if (MuscleMassKg > 0) n++;
            if (BoneMassKg > 0) n++;
            if (VisceralFatLevel > 0) n++;
            if (BasalMetabolism > 0) n++;
            if (BodyAge > 0) n++;
            if (FatMassKg > 0) n++;
            if (FatFreeMassKg > 0) n++;
            if (WaterMassKg > 0) n++;
            if (ProteinMassKg > 0) n++;
            if (WaistHipRatio > 0) n++;
            if (SkeletalMuscleIndex > 0) n++;
            return n;
        }
    }
}

public sealed class ScaleHistory
{
    public static readonly ScaleHistory Empty = new();

    public IReadOnlyList<ScaleMember> Members { get; init; } = Array.Empty<ScaleMember>();
    public IReadOnlyList<ScaleRecord> Records { get; init; } = Array.Empty<ScaleRecord>();

    public bool HasAny => Records.Count > 0;
}

/// <summary>
/// 体脂秤历史：读米家 eco 接口（和米家 App「体脂秤 → 历史记录」同一份数据）。
///
/// - 成员：<c>/eco/scale/account/list</c>
/// - 记录：<c>/eco/scale/getData</c>，按成员一页 20 条、由新到旧翻
///   （接口要求 <c>beginTime</c> 是较新的一端、<c>endTime</c> 是较旧的一端，写反会 40000）
///
/// 只读：不调用 add / batchAdd / delete，避免往用户云端塞重复记录。
/// </summary>
public static class ScaleHistoryService
{
    private const int PageSize = 20;
    private const int MaxPages = 20;

    public static async Task<ScaleHistory> LoadAsync(MijiaClient client, string did, string model,
        int days = 365, int maxMembers = 4)
    {
        var uid = client.UserId;
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(did)) return ScaleHistory.Empty;

        var members = await FetchMembersAsync(client, did, uid).ConfigureAwait(false);
        if (members.Count == 0) return ScaleHistory.Empty;

        var records = new List<ScaleRecord>();
        foreach (var member in members.Take(maxMembers))
            records.AddRange(await FetchRecordsAsync(client, did, model, uid, member.AccountId, days).ConfigureAwait(false));

        records.Sort((a, b) => a.Time.CompareTo(b.Time));
        return new ScaleHistory { Members = members, Records = records };
    }

    /// <summary>成员列表：名字、性别、身高、accountCode（1 = 主账号）。</summary>
    public static async Task<List<ScaleMember>> FetchMembersAsync(MijiaClient client, string did, string uid)
    {
        var list = new List<ScaleMember>();
        JsonElement raw;
        try
        {
            raw = await client.EcoRequestAsync("/eco/scale/account/list",
                new { uid, deviceId = did, source = 2 }).ConfigureAwait(false);
        }
        catch
        {
            return list;
        }

        if (!TryResultArray(raw, out var arr)) return list;
        foreach (var item in arr.EnumerateArray())
        {
            var accountId = Text(item, "accountId");
            if (string.IsNullOrEmpty(accountId)) continue;

            list.Add(new ScaleMember
            {
                AccountId = accountId,
                Name = Text(item, "name"),
                Sex = Int(item, "sex"),
                Height = Int(item, "height"),
                AccountCode = Int(item, "accountCode")
            });
        }

        return list;
    }

    /// <summary>
    /// 某个成员最近若干天的称重记录（最多 20 条一页，自动往缺的那头翻）。
    /// 接口正常情况下按新→旧给一页（beginTime 是较新一端、endTime 是较旧一端）；
    /// 万一某页是按旧→新给的，就往更新的那头挪 endTime，别只往更旧里翻把最近的记录漏掉。
    /// </summary>
    public static async Task<List<ScaleRecord>> FetchRecordsAsync(MijiaClient client, string did, string model,
        string uid, string accountId, int days = 365)
    {
        var list = new List<ScaleRecord>();
        if (string.IsNullOrEmpty(accountId)) return list;

        var now = DateTimeOffset.Now;
        var newer = now;
        var older = now.AddDays(-Math.Clamp(days, 1, 365));

        for (var page = 0; page < MaxPages; page++)
        {
            JsonElement raw;
            try
            {
                raw = await client.EcoRequestAsync("/eco/scale/getData", new
                {
                    uid,
                    accountId,
                    did,
                    model,
                    param = new
                    {
                        filter = 1,
                        filterTime = 0,
                        filterMode = 1,
                        pageSize = PageSize,
                        beginTime = newer.ToUnixTimeMilliseconds(),
                        endTime = older.ToUnixTimeMilliseconds()
                    }
                }).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            if (!TryResultArray(raw, out var arr)) break;

            var count = 0;
            DateTime oldest = default;
            DateTime newest = default;
            DateTime? firstTime = null;
            DateTime? lastTime = null;
            foreach (var item in arr.EnumerateArray())
            {
                count++;
                var record = ParseRecord(item, accountId);
                if (record is null) continue;
                list.Add(record);
                if (oldest == default || record.Time < oldest) oldest = record.Time;
                if (newest == default || record.Time > newest) newest = record.Time;
                firstTime ??= record.Time;
                lastTime = record.Time;
            }

            if (count < PageSize || oldest == default) break;

            var ascending = firstTime is { } first && lastTime is { } last && first < last;
            if (ascending)
            {
                var nextOlder = new DateTimeOffset(newest).AddMilliseconds(1);
                if (nextOlder <= older) break;
                older = nextOlder;
            }
            else
            {
                var nextNewer = new DateTimeOffset(oldest).AddSeconds(-1);
                if (nextNewer < older) break;
                newer = nextNewer;
            }
        }

        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    private static ScaleRecord? ParseRecord(JsonElement item, string fallbackAccountId)
    {
        var accountId = Text(item, "accountId");
        if (string.IsNullOrEmpty(accountId)) accountId = fallbackAccountId;

        var time = Time(item);
        if (time == default) return null;

        if (!item.TryGetProperty("data", out var dataEl)) return null;
        var dataJson = dataEl.ValueKind == JsonValueKind.String ? dataEl.GetString() : dataEl.GetRawText();
        if (string.IsNullOrWhiteSpace(dataJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(UnwrapJson(dataJson));
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object) return null;

            // 成分字段新旧两种摆法：老记录平铺在 data 里，新记录塞进 bodyResData（字符串或对象）。
            // 统一按「先顶层、取不到再进嵌套」读，两代记录都能拿到同一套值。
            JsonDocument? nestedDoc = null;
            JsonElement? nested = null;
            if (data.TryGetProperty("bodyResData", out var nestedEl))
            {
                if (nestedEl.ValueKind == JsonValueKind.String)
                {
                    var text = nestedEl.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        try
                        {
                            nestedDoc = JsonDocument.Parse(UnwrapJson(text));
                            if (nestedDoc.RootElement.ValueKind == JsonValueKind.Object)
                                nested = nestedDoc.RootElement;
                        }
                        catch { }
                    }
                }
                else if (nestedEl.ValueKind == JsonValueKind.Object)
                {
                    nested = nestedEl;
                }
            }

            try
            {
                double V(string name)
                {
                    var v = Num(data, name);
                    if (v == 0 && nested is { } inner) v = Num(inner, name);
                    return v;
                }

                var weight = V("weight");
                if (weight <= 0) return null;

                return new ScaleRecord
                {
                    AccountId = accountId,
                    Time = time,
                    WeightKg = weight,
                    Bmi = V("bmi"),
                    BodyFatPercent = V("bfp"),
                    Impedance = V("bodyRes"),
                    SkeletalMusclePercent = V("slm"),
                    BodyWaterPercent = V("bwp"),
                    ProteinPercent = V("pp"),
                    MuscleMassKg = V("smm"),
                    BoneMassKg = V("bmc"),
                    VisceralFatLevel = V("vfl"),
                    BasalMetabolism = V("bmr"),
                    BodyAge = V("ma"),
                    FatMassKg = V("bfm"),
                    FatFreeMassKg = V("ffm"),
                    WaterMassKg = V("bwm"),
                    ProteinMassKg = V("pm"),
                    WaistHipRatio = V("whr"),
                    StandardWeightKg = V("swt"),
                    SkeletalMuscleIndex = V("smi")
                };
            }
            finally
            {
                nestedDoc?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private static DateTime Time(JsonElement item)
    {
        if (!item.TryGetProperty("createTime", out var c)) return default;

        long value;
        if (c.ValueKind == JsonValueKind.Number)
        {
            if (c.TryGetInt64(out var l)) value = l;
            else if (c.TryGetDouble(out var d)) value = (long)d;
            else return default;
        }
        else if (c.ValueKind == JsonValueKind.String &&
                 long.TryParse(c.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
        }
        else
        {
            return default;
        }

        if (value <= 0) return default;
        // 个别机型按秒给时间戳：量级远小于毫秒时间戳时补成毫秒，别把新记录甩到 1970 年
        if (value < 100_000_000_000L) value *= 1000;
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(value).LocalDateTime;
        }
        catch
        {
            // 时间戳超出范围当无效记录，别把整页都带崩
            return default;
        }
    }

    /// <summary>data / bodyResData 偶尔是转义了多层的 JSON 字符串，剥到真正的 JSON 对象为止。</summary>
    private static string UnwrapJson(string text)
    {
        var current = text.Trim();
        for (var i = 0; i < 2 && current.StartsWith('"'); i++)
        {
            try
            {
                using var doc = JsonDocument.Parse(current);
                if (doc.RootElement.ValueKind != JsonValueKind.String) break;
                var inner = doc.RootElement.GetString();
                if (string.IsNullOrWhiteSpace(inner)) break;
                current = inner.Trim();
            }
            catch
            {
                // 不是合法 JSON 就当已经剥完，交给后面的解析判断
                break;
            }
        }
        return current;
    }

    private static bool TryResultArray(JsonElement raw, out JsonElement result)
    {
        result = default;
        if (raw.ValueKind != JsonValueKind.Object) return false;
        if (raw.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
            return false;
        return raw.TryGetProperty("result", out result) && result.ValueKind == JsonValueKind.Array;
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
}
