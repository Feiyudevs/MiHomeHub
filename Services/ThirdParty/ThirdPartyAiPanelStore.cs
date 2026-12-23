// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text.Json;
using MiHomeHub.Services.ThirdParty.Ai;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>AI 面板方案缓存：存在统一的 <c>data\ai.db</c>，按品牌 + 品类 + 型号 + 字段签名命中。</summary>
internal static class ThirdPartyAiPanelStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static bool TryLoad(string cacheKey, out ThirdPartyAiPanelPlan? plan)
    {
        plan = null;
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM thirdparty_ai_panels WHERE cache_key = $key";
            cmd.Parameters.AddWithValue("$key", cacheKey);
            if (cmd.ExecuteScalar() is not string payload) return false;
            plan = JsonSerializer.Deserialize<ThirdPartyAiPanelPlan>(payload, Json);
            return plan is { Items.Count: > 0 };
        }
        catch (Exception)
        {
            // 缓存损坏 / 数据库暂时打不开：当作没命中，调用方重新生成
            return false;
        }
    }

    public static void Save(string cacheKey, ThirdPartyProtocolSheet sheet, ThirdPartyAiPanelPlan plan)
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO thirdparty_ai_panels(cache_key, brand, category, model, payload, created_at)
                VALUES ($key, $brand, $category, $model, $payload, $created)
                ON CONFLICT(cache_key) DO UPDATE SET
                    brand = excluded.brand,
                    category = excluded.category,
                    model = excluded.model,
                    payload = excluded.payload,
                    created_at = excluded.created_at
                """;
            cmd.Parameters.AddWithValue("$key", cacheKey);
            cmd.Parameters.AddWithValue("$brand", sheet.Brand);
            cmd.Parameters.AddWithValue("$category", sheet.Category);
            cmd.Parameters.AddWithValue("$model", sheet.Model);
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(plan, Json));
            cmd.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception)
        {
            // 写缓存失败不影响本次已生成的面板，下次最多再生成一次
        }
    }

    /// <summary>记下这台设备手动优化后套用的方案 key，下次启动 / 扫描时据此把面板挂回去。</summary>
    public static void MarkApplied(string did, string cacheKey)
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO thirdparty_ai_applied(did, cache_key, updated_at)
                VALUES ($did, $key, $updated)
                ON CONFLICT(did) DO UPDATE SET
                    cache_key = excluded.cache_key,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$did", did);
            cmd.Parameters.AddWithValue("$key", cacheKey);
            cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception)
        {
            // 标记失败不影响本次面板，只是下次启动可能恢复不出来
        }
    }

    public static bool TryGetAppliedKey(string did, out string cacheKey)
    {
        cacheKey = "";
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT cache_key FROM thirdparty_ai_applied WHERE did = $did";
            cmd.Parameters.AddWithValue("$did", did);
            if (cmd.ExecuteScalar() is not string key || key.Length == 0) return false;
            cacheKey = key;
            return true;
        }
        catch (Exception)
        {
            // 读库失败按没保存过处理
            return false;
        }
    }

    public static void Clear()
    {
        try
        {
            using var conn = AiDatabase.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM thirdparty_ai_panels; DELETE FROM thirdparty_ai_applied;";
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // 清缓存失败不影响已有面板，下次扫描仍会命中旧条目
        }
    }
}