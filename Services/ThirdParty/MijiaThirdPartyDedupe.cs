// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 米家与第三方云的同一台设备去重：石头这类设备通过米家「其他平台」绑定进米家后，
/// 米家清单里有它（正常可控），石头云账号清单里也还有它（米家模式下不响应石头本地协议，一直离线），
/// 不去重就会在房间和第三方入口各出现一次。这里用米家设备的身份线索认出同一台，第三方那边不再重复显示。
/// </summary>
internal static class MijiaThirdPartyDedupe
{
    private static readonly string[] TopLevelIdentityFields =
    {
        "sn", "serial", "serialNumber", "serial_number", "duid", "deviceId", "device_id"
    };

    /// <summary>米家清单里认出来的身份集合：设备身份线索 + 石头设备的「型号|名称」兜底索引。</summary>
    internal sealed class Identity
    {
        public static readonly Identity Empty = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

        public Identity(HashSet<string> ids, Dictionary<string, int> roborockModelNames)
        {
            Ids = ids;
            RoborockModelNames = roborockModelNames;
        }

        public HashSet<string> Ids { get; }

        /// <summary>米家里石头设备的「型号|名称」→ 台数（兜底匹配时用来判断是否存在歧义）。</summary>
        public Dictionary<string, int> RoborockModelNames { get; }

        public bool IsEmpty => Ids.Count == 0 && RoborockModelNames.Count == 0;
    }

    /// <summary>从米家设备列表的原始项里提取身份线索：did（含去掉 x. 前缀的主体）与 extra / 顶层里的 sn 等。</summary>
    public static List<string> ExtractIdentityHints(JsonElement raw)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw.ValueKind != JsonValueKind.Object) return ids.ToList();

        if (raw.TryGetProperty("did", out var did) && did.ValueKind == JsonValueKind.String)
            AddIdentity(ids, did.GetString());

        foreach (var name in TopLevelIdentityFields)
            if (raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                AddIdentity(ids, value.GetString());

        if (!raw.TryGetProperty("extra", out var extra)) return ids.ToList();
        if (extra.ValueKind == JsonValueKind.Object)
        {
            ScanExtraObject(extra, 0, ids);
        }
        else if (extra.ValueKind == JsonValueKind.String)
        {
            var text = extra.GetString() ?? "";
            if (!text.TrimStart().StartsWith("{", StringComparison.Ordinal)) return ids.ToList();
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) ScanExtraObject(doc.RootElement, 0, ids);
            }
            catch (JsonException)
            {
                // extra 也可能只是一段备注文本，解不开就跳过；did 本身仍在身份线索里
            }
        }
        return ids.ToList();
    }

    private static void ScanExtraObject(JsonElement obj, int depth, HashSet<string> ids)
    {
        if (depth > 2) return;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var text = prop.Value.GetString() ?? "";
                if (LooksLikeIdentityKey(prop.Name) || LooksLikeSerial(text)) AddIdentity(ids, text);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                ScanExtraObject(prop.Value, depth + 1, ids);
            }
        }
    }

    private static bool LooksLikeIdentityKey(string key)
    {
        var k = key.Trim().ToLowerInvariant();
        if (k is "sn" or "serial" or "serialnumber" or "serial_number" or "duid" or "did"
            or "deviceid" or "device_id" or "uuid" or "uniqid") return true;
        return k.EndsWith("sn", StringComparison.Ordinal) && !k.Contains("ssid", StringComparison.Ordinal);
    }

    /// <summary>extra 里没标键名的设备序列号：长串字母数字，排除带点的版本号与短数字。</summary>
    private static bool LooksLikeSerial(string text)
    {
        var value = text.Trim();
        if (value.Length < 12 || value.Length > 40) return false;
        var hasLetter = false;
        var hasDigit = false;
        foreach (var c in value)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') hasLetter = true;
            else if (c is >= '0' and <= '9') hasDigit = true;
            else return false;
        }
        return hasLetter && hasDigit;
    }

    /// <summary>身份表统一收录原值，以及去掉 x. 前缀后的主体（米家云云设备的 did 带 x. 前缀）。</summary>
    public static void AddIdentity(HashSet<string> ids, string? raw)
    {
        var text = (raw ?? "").Trim().Trim('"');
        if (text.Length < 6) return;
        ids.Add(text);
        if (text.StartsWith("x.", StringComparison.OrdinalIgnoreCase) && text.Length > 8)
        {
            var body = text[2..];
            if (body.Length >= 6) ids.Add(body);
        }
    }

    /// <summary>用米家云端设备清单建立身份集合；第三方投影成伪米家设备的条目跳过。</summary>
    public static Identity Build(IEnumerable<MijiaDevice> devices, Func<string, bool> skipDid)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modelNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (device is null || string.IsNullOrEmpty(device.Did) || skipDid(device.Did)) continue;
            AddIdentity(ids, device.Did);
            foreach (var hint in device.IdentityHints) AddIdentity(ids, hint);
            if (device.Model.StartsWith("roborock.", StringComparison.OrdinalIgnoreCase))
            {
                var key = RoborockModelNameKey(device.Model, device.Name);
                if (key.Length > 0) modelNames[key] = modelNames.GetValueOrDefault(key) + 1;
            }
        }
        return new Identity(ids, modelNames);
    }

    /// <summary>在一批第三方设备里找出已被米家同一台设备覆盖的 did 集合。</summary>
    public static HashSet<string> FindShadowed(IEnumerable<ThirdPartyDevice> devices, Identity mijia)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mijia.IsEmpty) return result;
        var roborocks = devices
            .Where(d => string.Equals(d.Brand, "roborock", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in roborocks)
        {
            var key = RoborockModelNameKey(device.Model, device.Name);
            if (key.Length > 0) counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        foreach (var device in roborocks)
        {
            var key = RoborockModelNameKey(device.Model, device.Name);
            var sameKeyCount = key.Length > 0 && counts.TryGetValue(key, out var c) ? c : 1;
            if (IsShadowed(device, mijia, sameKeyCount)) result.Add(device.Did);
        }
        return result;
    }

    /// <summary>
    /// 第三方设备是不是已被米家里的同一台设备覆盖（不该在第三方入口再出现一次）。
    /// <paramref name="sameKeyThirdPartyCount"/> 是第三方云里同型号同名的台数：比米家多就不猜，免得把另一台藏掉。
    /// </summary>
    public static bool IsShadowed(ThirdPartyDevice device, Identity mijia, int sameKeyThirdPartyCount = 1)
    {
        if (mijia.IsEmpty) return false;
        if (!string.Equals(device.Brand, "roborock", StringComparison.OrdinalIgnoreCase)) return false;

        var id = (device.Id ?? "").Trim();
        if (id.Length >= 6 && mijia.Ids.Contains(id)) return true;

        // 米家云云设备的 did 由小米自己生成、不一定带石头 duid 时：
        // 型号 + 名称都对上，并且这台在石头这边本来就连不上局域网（绑定进米家的设备不响应石头本地协议）才认作同一台
        if (!IsLocalUnreachable(device)) return false;
        var key = RoborockModelNameKey(device.Model, device.Name);
        return key.Length > 0
            && mijia.RoborockModelNames.TryGetValue(key, out var mijiaCount)
            && sameKeyThirdPartyCount <= mijiaCount;
    }

    /// <summary>石头这边局域网连不上：没有地址（设备不发 / 收不到广播）或连续握手失败。</summary>
    private static bool IsLocalUnreachable(ThirdPartyDevice device) =>
        string.IsNullOrEmpty(device.Ip)
        || device.Note.StartsWith("本地连接失败", StringComparison.Ordinal);

    /// <summary>石头型号 + 名称的归一索引：两边都去掉 roborock. 前缀、品牌前缀与空格后比对。</summary>
    public static string RoborockModelNameKey(string? model, string? name)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("roborock.", StringComparison.Ordinal)) m = m["roborock.".Length..];
        if (m.Length == 0) return "";
        var n = NormalizeName(name);
        return n.Length == 0 ? "" : $"{m}|{n}";
    }

    private static string NormalizeName(string? name)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (n.StartsWith("石头", StringComparison.Ordinal)) n = n[2..].Trim();
        else if (n.StartsWith("roborock", StringComparison.Ordinal)) n = n["roborock".Length..].Trim();
        return n.Replace(" ", "").Replace("\u3000", "");
    }
}