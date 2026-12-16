// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方平台的凭据与本机设置：<b>整块</b>用 <see cref="SecretStore"/> 保护后落盘
/// <c>config/thirdparty.json</c>，内存里按品牌读写。
/// <para>
/// 为什么整块加密而不是逐字段：token / localKey / 验证码语义相同，
/// 逐个 Protect 只会让文件结构暴露「哪家存了什么东西」；整块密文里连品牌名都看不出来。
/// 保护失败时<b>放弃落盘</b>而不是退回明文，调用方按「本机没存过」处理。
/// </para>
/// <para>
/// 只有真正需要持久化的东西才进来：格力只存手工 IP（广播被路由器挡住时的兜底），
/// 美的 / 石头的账号、密码、token、设备密钥同样走这里——密码跟着整块密文落盘，
/// 只用于下次打开设置页回填，不进日志、不进遥测。
/// </para>
/// </summary>
public static class ThirdPartyCredentialStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "thirdparty.json");

    private sealed class Payload
    {
        public string? Protected { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>读某品牌保存的键值；文件损坏 / 解不开 / 没有该品牌都返回空表。</summary>
    public static Dictionary<string, string> Load(string brand)
    {
        var all = LoadAll();
        return all.TryGetValue(brand, out var map)
            ? new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>写某品牌的键值；本机保护不可用时静默放弃（本进程内仍可用调用方手里的值）。</summary>
    public static void Save(string brand, IReadOnlyDictionary<string, string> values)
    {
        try
        {
            var all = LoadAll();
            if (values.Count == 0) all.Remove(brand);
            else all[brand] = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);

            var plain = JsonSerializer.Serialize(all);
            var prot = SecretStore.Protect(plain);
            if (string.IsNullOrEmpty(prot)) return;   // 保护失败：不落明文
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Payload { Protected = prot }, Json));
        }
        catch
        {
            // 磁盘只读 / 被占用：本次不保存，不影响控制本身
        }
    }

    private static Dictionary<string, Dictionary<string, string>> LoadAll()
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(FilePath)) return result;
            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(FilePath), Json);
            if (string.IsNullOrEmpty(payload?.Protected)) return result;
            var plain = SecretStore.Unprotect(payload.Protected);
            if (string.IsNullOrEmpty(plain)) return result;   // 换机 / 旧版标记：当没存过
            var node = JsonNode.Parse(plain);
            if (node is not JsonObject obj) return result;
            foreach (var (brand, value) in obj)
            {
                if (value is not JsonObject map) continue;
                var inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, v) in map)
                {
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) inner[key] = s;
                }
                result[brand] = inner;
            }
        }
        catch
        {
            // 文件损坏按「没存过」处理，用户重新填一次即可
        }
        return result;
    }
}
