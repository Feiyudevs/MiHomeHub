// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// AI 服务配置的持久化：统一落在 <c>%APPDATA%\Feiyu\MiHomeHub\data\ai.db</c>（见 <see cref="AiDatabase"/>）——
/// 服务商在 ai_providers 表，当前服务商 / 总开关 / 功能开关在 meta 表。
/// <para>
/// 库里存多个服务商（预设 + 用户自建的自定义厂商），每个服务商各自带一组模型，
/// <see cref="Current"/> 始终是「当前使用的那一家 + 那一个模型」，后续 AI 功能只读它。
/// </para>
/// <para>
/// API Key 落库前走 <see cref="SecretStore"/>（Windows DPAPI / macOS 本机密钥派生），
/// 解不开时按「没配密钥」处理，不会把密文当密钥发出去。
/// </para>
/// </summary>
public static class AiConfigStore
{
    private const string MetaActiveId = "ai.active_id";
    private const string MetaAllowControl = "ai.allow_control";
    private const string MetaFeatures = "ai.features";

    private static readonly object Gate = new();

    private static readonly List<AiProviderConfig> _providers = new();

    /// <summary>解不开的密钥密文（换账户 / 换机后）：原样留着，别用空串把它盖掉。</summary>
    private static readonly Dictionary<string, string> _unreadableKeys = new(StringComparer.Ordinal);

    /// <summary>当前使用的服务商 id；空 = 还没配。</summary>
    public static string ActiveId { get; private set; } = "";

    /// <summary>AI 管家能不能改设备：关掉后写工具整组不下发，只剩问答与读状态。</summary>
    public static bool AllowControl { get; private set; } = true;

    /// <summary>功能开关（key 见 <see cref="AiFeatures"/>）：只记用户关掉的项，不在表里就是开着。</summary>
    private static readonly Dictionary<string, bool> _features = new(StringComparer.Ordinal);

    /// <summary>这项功能有没有开；不认识的 key 与不设开关的内置能力都按开着处理。</summary>
    public static bool IsFeatureEnabled(string key)
    {
        if (!AiFeatures.IsSwitchable(key)) return true;
        lock (Gate)
            return !_features.TryGetValue(key, out var on) || on;
    }

    /// <summary>打开 / 关掉一项功能，落盘即生效；下一次提问就按新开关下发工具与提示词。</summary>
    public static void SetFeature(string key, bool enabled)
    {
        if (string.IsNullOrEmpty(key)) return;

        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();
            var doc = ReadDocument(conn, tx);
            AdoptDisk(doc);
            if (enabled) _features.Remove(key);
            else _features[key] = false;
            WriteDocument(conn, tx, doc.Providers);
            tx.Commit();
        }

        Changed?.Invoke();
    }

    /// <summary>把读到的配置同步进内存（含总开关与功能开关）。</summary>
    private static void AdoptDisk(StoredDocument doc)
    {
        _providers.Clear();
        _providers.AddRange(doc.Providers);
        ActiveId = doc.ActiveId;
        AllowControl = doc.AllowControl;
        _features.Clear();
        foreach (var pair in doc.Features) _features[pair.Key] = pair.Value;
    }

    /// <summary>全部服务商（保存顺序，自定义不在这里排序，展示顺序交给设置页）。</summary>
    public static IReadOnlyList<AiProviderConfig> Providers => _providers;

    /// <summary>当前使用的服务商；没配过时给一份空配置，调用方不用判空。</summary>
    public static AiProviderConfig Current => Find(ActiveId) ?? new AiProviderConfig();

    /// <summary>地址和当前模型都齐了；调用方发请求前先看这个。</summary>
    public static bool IsConfigured => Current.IsConfigured;

    /// <summary>配置或当前模型被改动后触发，后续功能可以据此刷新。</summary>
    public static event Action? Changed;

    static AiConfigStore() => Load();

    /// <summary>按 id 找服务商；找不到返回 null。</summary>
    public static AiProviderConfig? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return _providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
    }

    /// <summary>
    /// 保存一个服务商（按 id 覆盖或新增）并切为当前使用。
    /// 只改这一家：先读库里最新内容再合并写回，别的实例改的其他厂商不会被顶掉。
    /// 写库失败会抛给调用方，设置页据此提示。
    /// </summary>
    public static void SaveProvider(AiProviderConfig provider, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var saved = Normalize(provider);
        if (string.IsNullOrEmpty(saved.Id))
            saved.Id = (saved.IsCustom ? "c:" : "p:") + Guid.NewGuid().ToString("N");

        Mutate(list =>
        {
            var index = list.FindIndex(p => string.Equals(p.Id, saved.Id, StringComparison.Ordinal));
            if (index >= 0) list[index] = saved;
            else list.Add(saved);
        }, saved.Id, activate);
    }

    /// <summary>删掉一家自定义厂商；删的正好是当前使用的那家时，切到剩下的第一家。</summary>
    public static void RemoveProvider(string id)
    {
        if (string.IsNullOrEmpty(id)) return;

        Mutate(list => list.RemoveAll(p => p.IsCustom && string.Equals(p.Id, id, StringComparison.Ordinal)),
                null, false, removedId: id);
    }

    /// <summary>切换当前使用的服务商。</summary>
    public static void SetActiveProvider(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Mutate(_ => { }, id, true);
    }

    /// <summary>切换某家服务商当前使用的模型，并把它设为当前服务商。</summary>
    public static void SetActiveModel(string id, string model)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(model)) return;
        var known = Find(id);
        if (known is null || !known.Models.Contains(model, StringComparer.Ordinal)) return;

        Mutate(list =>
        {
            var provider = list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (provider is null || !provider.Models.Contains(model, StringComparer.Ordinal)) return;
            provider.Model = model;
        }, id, true);
    }

    /// <summary>清空全部配置（设置页「清除」用）。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            using (var conn = AiDatabase.Open())
            using (var tx = conn.BeginTransaction())
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM ai_providers";
                    cmd.ExecuteNonQuery();
                }
                AiDatabase.SetMeta(conn, tx, MetaActiveId, null);
                AiDatabase.SetMeta(conn, tx, MetaAllowControl, null);
                AiDatabase.SetMeta(conn, tx, MetaFeatures, null);
                tx.Commit();
            }

            _providers.Clear();
            _unreadableKeys.Clear();
            ActiveId = "";
            AllowControl = true;
            _features.Clear();
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// 重新读一遍（别的实例刚改过时用）。设置页打开、管家发问前调用，
    /// 避免拿旧内存去盖新写入。
    /// </summary>
    public static void RefreshFromDisk()
    {
        bool changed;
        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            var doc = ReadDocument(conn);
            changed = !SameAs(doc) || doc.AllowControl != AllowControl || !SameFeatures(doc.Features);
            AdoptDisk(doc);
            if (doc.PresetsUpdated)
            {
                using var tx = conn.BeginTransaction();
                WriteDocument(conn, tx, doc.Providers);
                tx.Commit();
            }
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>打开 / 关闭「AI 可以控制设备」，落盘即生效。</summary>
    public static void SetAllowControl(bool allow)
    {
        if (AllowControl == allow) return;

        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();
            var doc = ReadDocument(conn, tx);
            // 切当前服务的可能也刚写过，跟着库里走，别把旧 ActiveId / 功能开关写回去
            AdoptDisk(doc);
            AllowControl = allow;
            WriteDocument(conn, tx, doc.Providers);
            tx.Commit();
        }

        Changed?.Invoke();
    }

    /// <summary>库里的功能开关和内存里的是否一致（只比较关掉的项）。</summary>
    private static bool SameFeatures(Dictionary<string, bool> disk)
    {
        var diskOff = disk.Where(p => !p.Value).Select(p => p.Key).ToList();
        var memoryOff = _features.Where(p => !p.Value).Select(p => p.Key).ToList();
        return diskOff.Count == memoryOff.Count && !diskOff.Except(memoryOff, StringComparer.Ordinal).Any();
    }

    private static bool SameAs(StoredDocument doc)
    {
        var list = doc.Providers;
        if (!string.Equals(ActiveId, doc.ActiveId, StringComparison.Ordinal)) return true;
        if (list.Count != _providers.Count) return true;
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var b = _providers[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                || !string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                || !string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.Ordinal)
                || !string.Equals(a.ApiKey, b.ApiKey, StringComparison.Ordinal)
                || !string.Equals(a.Model, b.Model, StringComparison.Ordinal)
                || a.IsCustom != b.IsCustom
                || !string.Equals(a.Protocol, b.Protocol, StringComparison.Ordinal)
                || !a.Models.SequenceEqual(b.Models, StringComparer.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 读库 → 改这一处 → 同一事务写回。所有写操作都走这里，
    /// 多开时后写的不会把别的实例刚存的厂商整份覆盖掉。
    /// </summary>
    private static void Mutate(Action<List<AiProviderConfig>> apply, string? activeId, bool activate, string? removedId = null)
    {
        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();

            var doc = ReadDocument(conn, tx);
            var list = doc.Providers;
            apply(list);

            // 别的实例可能刚改过开关：以库里为准，免得写厂商时把控制权限 / 功能开关又改回去
            AdoptDisk(doc);
            ActiveId = activate && activeId is not null ? activeId : doc.ActiveId;
            if (removedId is not null && string.Equals(ActiveId, removedId, StringComparison.Ordinal))
                ActiveId = DefaultActiveId(list);
            if (FindIn(list, ActiveId) is null)
                ActiveId = DefaultActiveId(list);

            _providers.Clear();
            _providers.AddRange(list);
            WriteDocument(conn, tx, list);
            tx.Commit();
        }

        Changed?.Invoke();
    }

    private static AiProviderConfig? FindIn(List<AiProviderConfig> list, string? id)
        => string.IsNullOrEmpty(id) ? null : list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>没有可用的当前服务商时回落到默认的 DeepSeek，找不到再退回第一家。</summary>
    private static string DefaultActiveId(List<AiProviderConfig> list)
        => list.Any(p => string.Equals(p.Id, AiPresets.DefaultProviderId, StringComparison.Ordinal))
            ? AiPresets.DefaultProviderId
            : list.FirstOrDefault()?.Id ?? "";

    /// <summary>补齐缺省值：模型列表至少包含当前模型，密钥与地址去掉首尾空白。</summary>
    private static AiProviderConfig Normalize(AiProviderConfig source)
    {
        var models = (source.Models ?? new List<string>())
            .Select(m => m?.Trim() ?? "")
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var model = source.Model?.Trim() ?? "";
        if (model.Length == 0 && models.Count > 0) model = models[0];
        if (model.Length > 0 && !models.Contains(model, StringComparer.Ordinal)) models.Insert(0, model);

        return new AiProviderConfig
        {
            Id = source.Id ?? "",
            Name = source.Name?.Trim() ?? "",
            IsCustom = source.IsCustom,
            Preset = string.IsNullOrWhiteSpace(source.Preset) ? "custom" : source.Preset,
            Protocol = AiProtocols.Normalize(source.Protocol),
            BaseUrl = source.BaseUrl?.Trim() ?? "",
            ApiKey = source.ApiKey ?? "",
            Model = model,
            Models = models,
            Temperature = Math.Clamp(source.Temperature, 0, 2),
            MaxTokens = Math.Clamp(source.MaxTokens, 1, 32768),
        };
    }

    private static void Load()
    {
        try
        {
            lock (Gate)
            {
                using var conn = AiDatabase.Open();
                var doc = ReadDocument(conn);
                AdoptDisk(doc);
                if (doc.PresetsUpdated)
                {
                    using var tx = conn.BeginTransaction();
                    WriteDocument(conn, tx, doc.Providers);
                    tx.Commit();
                }
            }
            RepairCustomNames();
        }
        catch
        {
            // 库打不开 / 读坏了就当没配：设置页仍可重新填写，不影响启动
        }
    }

    /// <summary>读出库里的一份完整配置（服务商 + 当前使用 + 总开关 + 功能开关）。</summary>
    private static StoredDocument ReadDocument(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        var list = ReadProviders(conn, tx);
        var beforeSig = Signal(list);
        list = EnsurePresetProviders(list);
        var presetsUpdated = !string.Equals(beforeSig, Signal(list), StringComparison.Ordinal);

        var active = AiDatabase.GetMeta(conn, tx, MetaActiveId) ?? "";
        if (string.IsNullOrEmpty(active) || !list.Any(p => string.Equals(p.Id, active, StringComparison.Ordinal)))
            active = DefaultActiveId(list);

        // 缺省允许控制，保持 P0 之前的行为不变；功能开关缺省全开，只记关掉的项
        var allowControl = AiDatabase.GetMeta(conn, tx, MetaAllowControl) != "0";
        var features = new Dictionary<string, bool>(StringComparer.Ordinal);
        var rawFeatures = AiDatabase.GetMeta(conn, tx, MetaFeatures);
        if (!string.IsNullOrWhiteSpace(rawFeatures))
        {
            try
            {
                var stored = JsonSerializer.Deserialize<Dictionary<string, bool>>(rawFeatures);
                if (stored is not null)
                    foreach (var pair in stored)
                        if (!string.IsNullOrEmpty(pair.Key) && !pair.Value) features[pair.Key] = false;
            }
            catch
            {
                // 功能开关读坏了按全开处理，不拦启动
            }
        }

        return new StoredDocument(list, active, allowControl, features, presetsUpdated);
    }

    private static string Signal(List<AiProviderConfig> list) =>
        string.Join("|", list.Select(p => $"{p.Id}:{p.Name}:{p.IsCustom}:{string.Join(",", p.Models)}"));

    /// <summary>
    /// 补齐内置厂商预设与最新模型：只加缺失的，已有厂商的 Key / 地址 / 当前模型都不动；
    /// 已有预设只把新模型补到候选清单里。
    /// </summary>
    private static List<AiProviderConfig> EnsurePresetProviders(List<AiProviderConfig> list)
    {
        var ordered = new List<AiProviderConfig>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var preset in AiPresets.All)
        {
            if (preset.Key == AiPresets.Custom) continue;
            var id = "p:" + preset.Key;
            var existing = list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal))
                           ?? list.FirstOrDefault(p => !p.IsCustom && string.Equals(p.Preset, preset.Key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Preset = preset.Key;
                existing.Name = preset.Name;
                if (string.IsNullOrWhiteSpace(existing.BaseUrl)) existing.BaseUrl = preset.BaseUrl;
                if (string.IsNullOrWhiteSpace(existing.Protocol)) existing.Protocol = preset.Protocol;
                for (var i = 0; i < existing.Models.Count; i++)
                {
                    if (AiPresets.ModelRenames.TryGetValue(existing.Models[i], out var renamed))
                        existing.Models[i] = renamed;
                }
                if (AiPresets.ModelRenames.TryGetValue(existing.Model, out var renamedModel))
                    existing.Model = renamedModel;
                for (var i = preset.Models.Count - 1; i >= 0; i--)
                {
                    if (!existing.Models.Contains(preset.Models[i], StringComparer.Ordinal))
                        existing.Models.Insert(0, preset.Models[i]);
                }
                if (string.IsNullOrWhiteSpace(existing.Model) && existing.Models.Count > 0)
                    existing.Model = existing.Models[0];
                ordered.Add(existing);
                used.Add(existing.Id);
                continue;
            }

            ordered.Add(Normalize(new AiProviderConfig
            {
                Id = id,
                Name = preset.Name,
                IsCustom = false,
                Preset = preset.Key,
                Protocol = preset.Protocol,
                BaseUrl = preset.BaseUrl,
                Model = preset.Models.FirstOrDefault() ?? "",
                Models = preset.Models.ToList(),
            }));
            used.Add(id);
        }

        foreach (var provider in list)
        {
            if (used.Add(provider.Id)) ordered.Add(provider);
        }
        return ordered;
    }

    private static List<AiProviderConfig> ReadProviders(SqliteConnection conn, SqliteTransaction? tx)
    {
        var list = new List<AiProviderConfig>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT id, name, is_custom, preset, protocol, base_url, api_key, model, models, temperature, max_tokens " +
            "FROM ai_providers ORDER BY sort_order, id";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var stored = reader.GetString(6);
            var provider = Normalize(new AiProviderConfig
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                IsCustom = reader.GetInt64(2) != 0,
                Preset = reader.GetString(3),
                Protocol = reader.GetString(4),
                BaseUrl = reader.GetString(5),
                ApiKey = Decrypt(stored),
                Model = reader.GetString(7),
                Models = ParseModels(reader.GetString(8)),
                Temperature = reader.GetDouble(9),
                MaxTokens = (int)reader.GetInt64(10),
            });
            if (provider.Id.Length == 0) continue;

            // 密钥解不开（换了 Windows 账户 / 机器）：记住密文，写回时原样保留
            if (provider.ApiKey.Length == 0 && !string.IsNullOrEmpty(stored))
                _unreadableKeys[provider.Id] = stored;
            else
                _unreadableKeys.Remove(provider.Id);
            list.Add(provider);
        }
        return list;
    }

    private static List<string> ParseModels(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>库上读到的一份完整配置（服务商 + 当前使用 + 总开关 + 功能开关）。</summary>
    private sealed record StoredDocument(
        List<AiProviderConfig> Providers,
        string ActiveId,
        bool AllowControl,
        Dictionary<string, bool> Features,
        bool PresetsUpdated);

    /// <summary>把历史上没起名的自定义厂商补成「自定义 N」，免得下拉里出现「未命名」。</summary>
    private static void RepairCustomNames()
    {
        var used = _providers
            .Where(p => p.IsCustom && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var index = 1;
        var changed = false;
        foreach (var provider in _providers.Where(p => p.IsCustom))
        {
            if (!string.IsNullOrWhiteSpace(provider.Name))
            {
                used.Add(provider.Name);
                continue;
            }

            string candidate;
            do
            {
                candidate = $"自定义 {index++}";
            } while (used.Contains(candidate));

            provider.Name = candidate;
            used.Add(candidate);
            changed = true;
        }

        if (!changed) return;
        try
        {
            lock (Gate)
            {
                using var conn = AiDatabase.Open();
                using var tx = conn.BeginTransaction();
                WriteDocument(conn, tx, _providers);
                tx.Commit();
            }
        }
        catch
        {
            // 补名失败不影响本次使用，下次启动再补
        }
    }

    /// <summary>写库：服务商整表重写，meta 记当前服务商 / 总开关 / 功能开关；密钥写保护后的副本，内存里保持明文。</summary>
    private static void WriteDocument(SqliteConnection conn, SqliteTransaction tx, List<AiProviderConfig> providers)
    {
        using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM ai_providers";
            clear.ExecuteNonQuery();
        }

        var order = 0;
        foreach (var p in providers)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ai_providers
                    (id, name, is_custom, preset, protocol, base_url, api_key, model, models, temperature, max_tokens, sort_order)
                VALUES
                    ($id, $name, $is_custom, $preset, $protocol, $base_url, $api_key, $model, $models, $temperature, $max_tokens, $sort_order)
                """;
            cmd.Parameters.AddWithValue("$id", p.Id);
            cmd.Parameters.AddWithValue("$name", p.Name);
            cmd.Parameters.AddWithValue("$is_custom", p.IsCustom ? 1 : 0);
            cmd.Parameters.AddWithValue("$preset", p.Preset);
            cmd.Parameters.AddWithValue("$protocol", p.Protocol);
            cmd.Parameters.AddWithValue("$base_url", p.BaseUrl);
            cmd.Parameters.AddWithValue("$api_key",
                string.IsNullOrEmpty(p.ApiKey) && _unreadableKeys.TryGetValue(p.Id, out var rawKey)
                    ? rawKey
                    : Protect(p.ApiKey));
            cmd.Parameters.AddWithValue("$model", p.Model);
            cmd.Parameters.AddWithValue("$models", JsonSerializer.Serialize(p.Models));
            cmd.Parameters.AddWithValue("$temperature", p.Temperature);
            cmd.Parameters.AddWithValue("$max_tokens", p.MaxTokens);
            cmd.Parameters.AddWithValue("$sort_order", order++);
            cmd.ExecuteNonQuery();
        }

        AiDatabase.SetMeta(conn, tx, MetaActiveId, ActiveId.Length == 0 ? null : ActiveId);
        AiDatabase.SetMeta(conn, tx, MetaAllowControl, AllowControl ? "1" : "0");
        var features = _features.Where(p => !p.Value).ToDictionary(p => p.Key, _ => false, StringComparer.Ordinal);
        AiDatabase.SetMeta(conn, tx, MetaFeatures, features.Count == 0 ? null : JsonSerializer.Serialize(features));
    }

    /// <summary>明文 → 落库串；本机保护不可用时退回明文（仅 Linux 等不受支持的平台）。</summary>
    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return SecretStore.Protect(plain) ?? plain;
    }

    /// <summary>落库串 → 明文；解不开返回空串，绝不让密文冒充密钥。</summary>
    private static string Decrypt(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!SecretStore.IsProtected(stored)) return stored;
        return SecretStore.Unprotect(stored) ?? "";
    }
}