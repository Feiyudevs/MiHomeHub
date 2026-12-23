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
/// 绘图服务的配置持久化：统一落在 <c>%APPDATA%\Feiyu\MiHomeHub\data\ai.db</c>（见 <see cref="AiDatabase"/>）——
/// 服务商在 image_providers 表，当前服务商与「生成后自动保存」在 meta 表。
/// <para>
/// 首次启动自动铺好常见几家预设（火山方舟 / 通义万相 / 硅基流动 / Google / OpenAI / Grsai / 自定义），
/// 用户只要把自己常用的那家填上 Key 就能画图。密钥落库前走 <see cref="SecretStore"/>，
/// 解不开时按「没配密钥」处理，不会把密文当 Key 发出去。
/// </para>
/// </summary>
public static class ImageGenConfigStore
{
    private const string MetaActiveId = "image.active_id";
    private const string MetaAutoSave = "image.auto_save";

    private static readonly object Gate = new();

    private static readonly List<ImageProviderConfig> _providers = new();

    /// <summary>解不开的密钥密文：原样留着，别用空串盖掉。</summary>
    private static readonly Dictionary<string, string> _unreadableKeys = new(StringComparer.Ordinal);

    /// <summary>当前使用的服务商 id；空 = 还没配。</summary>
    public static string ActiveId { get; private set; } = "";

    /// <summary>生成后自动存到本地图片目录：云端 URL 会过期，默认开着最省心。</summary>
    public static bool AutoSave { get; private set; } = true;

    /// <summary>全部服务商（保存顺序）。</summary>
    public static IReadOnlyList<ImageProviderConfig> Providers => _providers;

    /// <summary>当前使用的服务商；没配过时给一份空配置，调用方不用判空。</summary>
    public static ImageProviderConfig Current => Find(ActiveId) ?? new ImageProviderConfig();

    /// <summary>地址与模型都齐了；发请求前先看这个。</summary>
    public static bool IsConfigured => Current.IsConfigured;

    /// <summary>配置改动后触发，绘图面板据此刷新下拉。</summary>
    public static event Action? Changed;

    static ImageGenConfigStore() => Load();

    public static ImageProviderConfig? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return _providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
    }

    /// <summary>保存一家（按 id 覆盖或新增）并切为当前使用；写库失败抛给调用方。</summary>
    public static void SaveProvider(ImageProviderConfig provider, bool activate = true)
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

    /// <summary>切换当前使用的那家。</summary>
    public static void SetActive(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Mutate(_ => { }, id, true);
    }

    /// <summary>删掉一家自定义接口；删的正好是当前那家，就落到默认的 OpenAI（没有则落到排在最前的一家）。</summary>
    public static void RemoveProvider(string id)
    {
        if (string.IsNullOrEmpty(id)) return;

        Mutate(list => list.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal)),
            null, false);
    }

    /// <summary>切换「生成后自动保存」。</summary>
    public static void SetAutoSave(bool autoSave)
    {
        if (AutoSave == autoSave) return;

        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();
            var (list, active, _) = ReadDocument(conn, tx);
            ActiveId = active;
            AutoSave = autoSave;
            _providers.Clear();
            _providers.AddRange(list);
            WriteDocument(conn, tx, list);
            tx.Commit();
        }

        Changed?.Invoke();
    }

    /// <summary>从库里重读（设置面板打开、发请求前调用），避免拿旧内存盖新写入。</summary>
    public static void RefreshFromDisk()
    {
        bool changed;
        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            var (list, active, autoSave) = ReadDocument(conn);
            changed = autoSave != AutoSave
                      || !string.Equals(active, ActiveId, StringComparison.Ordinal)
                      || list.Count != _providers.Count;
            if (!changed)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (!Same(list[i], _providers[i])) { changed = true; break; }
                }
            }

            if (!changed) return;
            _providers.Clear();
            _providers.AddRange(list);
            ActiveId = active;
            AutoSave = autoSave;
        }

        Changed?.Invoke();
    }

    private static bool Same(ImageProviderConfig a, ImageProviderConfig b) =>
        string.Equals(a.Id, b.Id, StringComparison.Ordinal)
        && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.Ordinal)
        && string.Equals(a.ApiKey, b.ApiKey, StringComparison.Ordinal)
        && string.Equals(a.Model, b.Model, StringComparison.Ordinal)
        && string.Equals(a.Preset, b.Preset, StringComparison.Ordinal)
        && a.IsCustom == b.IsCustom
        && a.Models.SequenceEqual(b.Models, StringComparer.Ordinal);

    /// <summary>读库 → 改这一处 → 同一事务写回；多开时后写的不会把别家的改动整份顶掉。</summary>
    private static void Mutate(Action<List<ImageProviderConfig>> apply, string? activeId, bool activate)
    {
        lock (Gate)
        {
            using var conn = AiDatabase.Open();
            using var tx = conn.BeginTransaction();

            var (list, diskActive, autoSave) = ReadDocument(conn, tx);
            apply(list);

            AutoSave = autoSave;
            ActiveId = activate && activeId is not null ? activeId : diskActive;
            if (FindIn(list, ActiveId) is null)
                ActiveId = DefaultActiveId(list);

            _providers.Clear();
            _providers.AddRange(list);
            WriteDocument(conn, tx, list);
            tx.Commit();
        }

        Changed?.Invoke();
    }

    private static ImageProviderConfig? FindIn(List<ImageProviderConfig> list, string? id) =>
        string.IsNullOrEmpty(id) ? null : list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>没有可用的当前服务商时回落到默认的 OpenAI（最新 GPT 图像模型），找不到再退回第一家。</summary>
    private static string DefaultActiveId(List<ImageProviderConfig> list) =>
        list.Any(p => string.Equals(p.Id, ImagePresets.DefaultProviderId, StringComparison.Ordinal))
            ? ImagePresets.DefaultProviderId
            : list.FirstOrDefault()?.Id ?? "";

    private static ImageProviderConfig Normalize(ImageProviderConfig source)
    {
        var models = (source.Models ?? new List<string>())
            .Select(m => m?.Trim() ?? "")
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var model = source.Model?.Trim() ?? "";
        if (model.Length == 0 && models.Count > 0) model = models[0];
        if (model.Length > 0 && !models.Contains(model, StringComparer.Ordinal)) models.Insert(0, model);

        return new ImageProviderConfig
        {
            Id = source.Id ?? "",
            Name = source.Name?.Trim() ?? "",
            IsCustom = source.IsCustom,
            Preset = ImagePresets.Normalize(source.Preset),
            BaseUrl = source.BaseUrl?.Trim() ?? "",
            ApiKey = source.ApiKey ?? "",
            Model = model,
            Models = models,
        };
    }

    /// <summary>首次启动（或库里一家都没有）时铺一份预设：常见几家排好，用户只填 Key。</summary>
    private static List<ImageProviderConfig> CreateDefaults()
    {
        var list = new List<ImageProviderConfig>();
        foreach (var preset in ImagePresets.All)
        {
            var provider = Normalize(new ImageProviderConfig
            {
                Id = (preset.Key == ImagePresets.Custom ? "c:" : "p:") + preset.Key,
                Name = preset.Name,
                IsCustom = preset.Key == ImagePresets.Custom,
                Preset = preset.Key,
                BaseUrl = preset.BaseUrl,
                Model = preset.Models.FirstOrDefault() ?? "",
                Models = preset.Models.ToList(),
            });
            list.Add(provider);
        }

        return list;
    }

    private static void Load()
    {
        try
        {
            lock (Gate)
            {
                using var conn = AiDatabase.Open();
                var empty = CountProviders(conn) == 0;
                var (list, active, autoSave) = ReadDocument(conn);
                _providers.AddRange(list);
                ActiveId = active;
                AutoSave = autoSave;
                if (empty)
                {
                    using var tx = conn.BeginTransaction();
                    WriteDocument(conn, tx, list);
                    tx.Commit();
                }
            }
        }
        catch
        {
            // 库打不开 / 写坏了就当没配：面板里仍可重新填写，不影响启动
        }
    }

    private static long CountProviders(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM image_providers";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static (List<ImageProviderConfig> List, string ActiveId, bool AutoSave) ReadDocument(
        SqliteConnection conn, SqliteTransaction? tx = null)
    {
        var list = ReadProviders(conn, tx);
        if (list.Count == 0) return (CreateDefaults(), ImagePresets.DefaultProviderId, true);

        // 库里一家都没有（手改坏了）：回到预设，别让下拉空着
        list = EnsurePresetProviders(list);

        var active = AiDatabase.GetMeta(conn, tx, MetaActiveId) ?? "";
        if (string.IsNullOrEmpty(active) || !list.Any(p => string.Equals(p.Id, active, StringComparison.Ordinal)))
            active = DefaultActiveId(list);

        var autoSave = AiDatabase.GetMeta(conn, tx, MetaAutoSave) != "0";
        return (list, active, autoSave);
    }

    private static List<ImageProviderConfig> ReadProviders(SqliteConnection conn, SqliteTransaction? tx)
    {
        var list = new List<ImageProviderConfig>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT id, name, is_custom, preset, base_url, api_key, model, models " +
            "FROM image_providers ORDER BY sort_order, id";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var stored = reader.GetString(5);
            var provider = Normalize(new ImageProviderConfig
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                IsCustom = reader.GetInt64(2) != 0,
                Preset = reader.GetString(3),
                BaseUrl = reader.GetString(4),
                ApiKey = Decrypt(stored),
                Model = reader.GetString(6),
                Models = ParseModels(reader.GetString(7)),
            });
            if (provider.Id.Length == 0) continue;

            // 预设目录更新后，旧型号顺手换成最新的：用户自己加的型号保留，已下线的旧型号清掉。
            if (!provider.IsCustom && ImagePresets.Find(provider.Preset) is { } preset)
            {
                var extras = provider.Models
                    .Where(m => !ImagePresets.IsLegacy(m) && !preset.Models.Contains(m, StringComparer.Ordinal))
                    .ToList();
                provider.Models = preset.Models.Concat(extras).Distinct(StringComparer.Ordinal).ToList();
                if (!provider.Models.Contains(provider.Model, StringComparer.Ordinal))
                    provider.Model = preset.Models.FirstOrDefault() ?? provider.Model;
            }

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

    /// <summary>
    /// 旧配置没有新加的预设（例如 Google）时补一家空配置，并按预设顺序排好；
    /// 用户自建的服务商原样留在末尾，Key 与地址都不动。
    /// </summary>
    private static List<ImageProviderConfig> EnsurePresetProviders(List<ImageProviderConfig> list)
    {
        var ordered = new List<ImageProviderConfig>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var preset in ImagePresets.All)
        {
            var id = (preset.Key == ImagePresets.Custom ? "c:" : "p:") + preset.Key;
            var existing = list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (!existing.IsCustom) existing.Name = preset.Name;
                ordered.Add(existing);
                used.Add(existing.Id);
                continue;
            }

            ordered.Add(Normalize(new ImageProviderConfig
            {
                Id = id,
                Name = preset.Name,
                IsCustom = preset.Key == ImagePresets.Custom,
                Preset = preset.Key,
                BaseUrl = preset.BaseUrl,
                Model = preset.Models.FirstOrDefault() ?? "",
                Models = preset.Models.ToList(),
            }));
        }

        foreach (var provider in list)
        {
            if (used.Add(provider.Id)) ordered.Add(provider);
        }

        return ordered;
    }

    private static void WriteDocument(SqliteConnection conn, SqliteTransaction tx, List<ImageProviderConfig> providers)
    {
        using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM image_providers";
            clear.ExecuteNonQuery();
        }

        var order = 0;
        foreach (var p in providers)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO image_providers
                    (id, name, is_custom, preset, base_url, api_key, model, models, sort_order)
                VALUES
                    ($id, $name, $is_custom, $preset, $base_url, $api_key, $model, $models, $sort_order)
                """;
            cmd.Parameters.AddWithValue("$id", p.Id);
            cmd.Parameters.AddWithValue("$name", p.Name);
            cmd.Parameters.AddWithValue("$is_custom", p.IsCustom ? 1 : 0);
            cmd.Parameters.AddWithValue("$preset", p.Preset);
            cmd.Parameters.AddWithValue("$base_url", p.BaseUrl);
            cmd.Parameters.AddWithValue("$api_key",
                string.IsNullOrEmpty(p.ApiKey) && _unreadableKeys.TryGetValue(p.Id, out var raw)
                    ? raw
                    : Protect(p.ApiKey));
            cmd.Parameters.AddWithValue("$model", p.Model);
            cmd.Parameters.AddWithValue("$models", JsonSerializer.Serialize(p.Models));
            cmd.Parameters.AddWithValue("$sort_order", order++);
            cmd.ExecuteNonQuery();
        }

        AiDatabase.SetMeta(conn, tx, MetaActiveId, ActiveId.Length == 0 ? null : ActiveId);
        AiDatabase.SetMeta(conn, tx, MetaAutoSave, AutoSave ? "1" : "0");
    }

    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return SecretStore.Protect(plain) ?? plain;
    }

    private static string Decrypt(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!SecretStore.IsProtected(stored)) return stored;
        return SecretStore.Unprotect(stored) ?? "";
    }
}