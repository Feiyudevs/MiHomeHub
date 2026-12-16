// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 绘图服务的配置落盘：<c>%APPDATA%\Feiyu\MiHomeHub\config\image.json</c>，与聊天的 ai.json 同目录。
/// <para>
/// 首次启动自动铺好常见几家预设（火山方舟 / 通义万相 / 硅基流动 / OpenAI / 自定义），
/// 用户只要把自己常用的那家填上 Key 就能画图。密钥写盘走 <see cref="SecretStore"/>，
/// 解不开时按「没配密钥」处理，不会把密文当 Key 发出去。
/// </para>
/// </summary>
public static class ImageGenConfigStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "image.json");

    /// <summary>跨进程写锁：调试版与发布版可能同时开着，写之前排队。</summary>
    private static readonly string LockPath = FilePath + ".lock";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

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

    /// <summary>保存一家（按 id 覆盖或新增）并切为当前使用；写盘失败抛给调用方。</summary>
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

    /// <summary>删掉一家自定义接口；删的正好是当前那家，就落到排在最前的一家。</summary>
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
            using var fileLock = AcquireFileLock();
            var (list, active, _) = ReadDocument();
            ActiveId = active;
            AutoSave = autoSave;
            _providers.Clear();
            _providers.AddRange(list);
            WriteDocument(list);
        }

        Changed?.Invoke();
    }

    /// <summary>从磁盘重读（设置面板打开、发请求前调用），避免拿旧内存盖新写入。</summary>
    public static void RefreshFromDisk()
    {
        bool changed;
        lock (Gate)
        {
            using var fileLock = AcquireFileLock();
            var (list, active, autoSave) = ReadDocument();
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

    /// <summary>读磁盘 → 改这一处 → 原子写回；多开时后写的不会把别家的改动整份顶掉。</summary>
    private static void Mutate(Action<List<ImageProviderConfig>> apply, string? activeId, bool activate)
    {
        lock (Gate)
        {
            using var fileLock = AcquireFileLock();

            var (list, diskActive, autoSave) = ReadDocument();
            apply(list);

            AutoSave = autoSave;
            ActiveId = activate && activeId is not null ? activeId : diskActive;
            if (FindIn(list, ActiveId) is null)
                ActiveId = list.FirstOrDefault()?.Id ?? "";

            _providers.Clear();
            _providers.AddRange(list);
            WriteDocument(list);
        }

        Changed?.Invoke();
    }

    private static IDisposable AcquireFileLock()
    {
        Directory.CreateDirectory(AppPaths.ConfigDir);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 80)
            {
                Thread.Sleep(25);
            }
        }
    }

    private static ImageProviderConfig? FindIn(List<ImageProviderConfig> list, string? id) =>
        string.IsNullOrEmpty(id) ? null : list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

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

    /// <summary>首次启动（或文件被清空）时铺一份预设：常见几家排好，用户只填 Key。</summary>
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
                using var fileLock = AcquireFileLock();
                var (list, active, autoSave) = ReadDocument();
                _providers.AddRange(list);
                ActiveId = active;
                AutoSave = autoSave;
                if (!File.Exists(FilePath)) WriteDocument(list);
            }
        }
        catch
        {
            // 配置写坏了就当没配：面板里仍可重新填写，不影响启动
        }
    }

    private static (List<ImageProviderConfig> List, string ActiveId, bool AutoSave) ReadDocument()
    {
        var list = new List<ImageProviderConfig>();
        if (!File.Exists(FilePath)) return (CreateDefaults(), "p:" + ImagePresets.Ark, true);

        var text = File.ReadAllText(FilePath);
        if (string.IsNullOrWhiteSpace(text)) return (CreateDefaults(), "p:" + ImagePresets.Ark, true);

        var document = JsonSerializer.Deserialize<ImageDocument>(text, Json);
        foreach (var item in document?.Providers ?? new List<ImageProviderConfig>())
        {
            var provider = Normalize(item);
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

            var stored = provider.ApiKey;
            provider.ApiKey = Decrypt(stored);
            if (provider.ApiKey.Length == 0 && !string.IsNullOrEmpty(stored))
                _unreadableKeys[provider.Id] = stored;
            else
                _unreadableKeys.Remove(provider.Id);
            list.Add(provider);
        }

        // 文件里一家都没有（手改坏了）：回到预设，别让下拉空着
        if (list.Count == 0) list = CreateDefaults();
        else list = EnsurePresetProviders(list);

        var active = document?.ActiveId ?? "";
        if (string.IsNullOrEmpty(active) || !list.Any(p => string.Equals(p.Id, active, StringComparison.Ordinal)))
            active = list[0].Id;

        return (list, active, document?.AutoSave ?? true);
    }

    /// <summary>
    /// 旧 image.json 没有新加的预设（例如 Google）时补一家空配置，并按预设顺序排好；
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

    private static void WriteDocument(List<ImageProviderConfig> providers)
    {
        Directory.CreateDirectory(AppPaths.ConfigDir);
        var document = new ImageDocument
        {
            ActiveId = ActiveId,
            AutoSave = AutoSave,
            Providers = providers.Select(p => new ImageProviderConfig
            {
                Id = p.Id,
                Name = p.Name,
                IsCustom = p.IsCustom,
                Preset = p.Preset,
                BaseUrl = p.BaseUrl,
                ApiKey = string.IsNullOrEmpty(p.ApiKey) && _unreadableKeys.TryGetValue(p.Id, out var raw)
                    ? raw
                    : Protect(p.ApiKey),
                Model = p.Model,
                Models = p.Models,
            }).ToList(),
        };

        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, Json));
        File.Move(temp, FilePath, true);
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

    private sealed class ImageDocument
    {
        public string ActiveId { get; set; } = "";
        public bool AutoSave { get; set; } = true;
        public List<ImageProviderConfig> Providers { get; set; } = new();
    }
}
