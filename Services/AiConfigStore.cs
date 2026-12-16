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
/// AI 服务配置的落盘：<c>%APPDATA%\Feiyu\MiHomeHub\config\ai.json</c>，和 app.json 同目录。
/// <para>
/// 一份文件里存多个服务商（预设 + 用户自建的自定义厂商），每个服务商各自带一组模型，
/// <see cref="Current"/> 始终是「当前使用的那一家 + 那一个模型」，后续 AI 功能只读它。
/// </para>
/// <para>
/// API Key 写盘前走 <see cref="SecretStore"/>（Windows DPAPI / macOS 本机密钥派生），
/// 解不开时按「没配密钥」处理，不会把密文当密钥发出去。
/// </para>
/// </summary>
public static class AiConfigStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "ai.json");

    /// <summary>跨进程写锁：多个实例（调试 / 托盘 / 发布版）共用同一份 ai.json，写之前必须排队。</summary>
    private static readonly string LockPath = FilePath + ".lock";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true,
    };

    private static readonly object Gate = new();

    private static readonly List<AiProviderConfig> _providers = new();

    /// <summary>解不开的密钥密文（换账户 / 换机后）：原样留着，别用空串把它盖掉。</summary>
    private static readonly Dictionary<string, string> _unreadableKeys = new(StringComparer.Ordinal);

    /// <summary>当前使用的服务商 id；空 = 还没配。</summary>
    public static string ActiveId { get; private set; } = "";

    /// <summary>AI 管家能不能改设备：关掉后写工具整组不下发，只剩问答与读状态。</summary>
    public static bool AllowControl { get; private set; } = true;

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
    /// 只改这一家：先读磁盘最新内容再合并写回，别的实例改的其他厂商不会被顶掉。
    /// 写盘失败会抛给调用方，设置页据此提示。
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
            using var fileLock = AcquireFileLock();
            _providers.Clear();
            _unreadableKeys.Clear();
            ActiveId = "";
            AllowControl = true;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (IOException)
            {
                // 文件被占用时删不掉：内存里已经清空，下次启动读回旧配置也无伤大雅
            }
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// 从磁盘重新读一遍（别的实例刚改过时用）。设置页打开、管家发问前调用，
    /// 避免拿旧内存去盖新写入。
    /// </summary>
    public static void RefreshFromDisk()
    {
        bool changed;
        lock (Gate)
        {
            using var fileLock = AcquireFileLock();
            var (list, active, allowControl) = ReadDocument();
            changed = !SameAs(list, active) || allowControl != AllowControl;
            _providers.Clear();
            _providers.AddRange(list);
            ActiveId = active;
            AllowControl = allowControl;
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>打开 / 关闭「AI 可以控制设备」，落盘即生效。</summary>
    public static void SetAllowControl(bool allow)
    {
        if (AllowControl == allow) return;

        lock (Gate)
        {
            using var fileLock = AcquireFileLock();
            var (list, active, _) = ReadDocument();
            // 切当前服务的可能也刚写盘过，跟着磁盘走，别把旧 ActiveId 写回去
            ActiveId = active;
            AllowControl = allow;
            WriteDocument(list);
        }

        Changed?.Invoke();
    }

    private static bool SameAs(List<AiProviderConfig> list, string active)
    {
        if (!string.Equals(ActiveId, active, StringComparison.Ordinal)) return true;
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
    /// 读磁盘 → 改这一处 → 原子写回。所有写操作都走这里，
    /// 多开时后写的不会把别的实例刚存的厂商整份覆盖掉。
    /// </summary>
    private static void Mutate(Action<List<AiProviderConfig>> apply, string? activeId, bool activate, string? removedId = null)
    {
        lock (Gate)
        {
            using var fileLock = AcquireFileLock();

            var (list, diskActive, allowControl) = ReadDocument();
            apply(list);

            // 别的实例可能刚改过开关：以磁盘为准，免得写厂商时把控制权限又打开
            AllowControl = allowControl;
            ActiveId = activate && activeId is not null ? activeId : diskActive;
            if (removedId is not null && string.Equals(ActiveId, removedId, StringComparison.Ordinal))
                ActiveId = list.FirstOrDefault()?.Id ?? "";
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
                // 另一个实例正在写：等一小会儿再来
                Thread.Sleep(25);
            }
        }
    }

    private static AiProviderConfig? FindIn(List<AiProviderConfig> list, string? id)
        => string.IsNullOrEmpty(id) ? null : list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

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
            if (!File.Exists(FilePath)) return;
            var (list, active, allowControl) = ReadDocument();
            _providers.AddRange(list);
            ActiveId = active;
            AllowControl = allowControl;
            RepairCustomNames();
        }
        catch
        {
            // 配置写坏了就当没配：设置页仍可重新填写，不影响启动
        }
    }

    /// <summary>
    /// 读配置：兼容多服务商结构，也兼容旧版单条配置。
    /// 字段名判断不区分大小写——落盘用 PascalCase，早先按 <c>providers</c> 找永远找不到，
    /// 每次启动都被当成旧格式重建成一个空厂商，看上去就是「配置被清空」。
    /// </summary>
    private static (List<AiProviderConfig> Providers, string ActiveId, bool AllowControl) ReadDocument()
    {
        var list = new List<AiProviderConfig>();
        if (!File.Exists(FilePath)) return (list, "", true);
        var text = File.ReadAllText(FilePath);
        if (string.IsNullOrWhiteSpace(text)) return (list, "", true);

        using var doc = JsonDocument.Parse(text);

        var hasProviders = doc.RootElement.ValueKind == JsonValueKind.Object
                           && doc.RootElement.EnumerateObject().Any(p =>
                               string.Equals(p.Name, "Providers", StringComparison.OrdinalIgnoreCase)
                               && p.Value.ValueKind == JsonValueKind.Array);

        if (hasProviders)
        {
            var document = JsonSerializer.Deserialize<AiDocument>(text, Json);
            foreach (var item in document?.Providers ?? new List<AiProviderConfig>())
            {
                var provider = Normalize(item);
                if (provider.Id.Length == 0) continue;
                var stored = provider.ApiKey;
                provider.ApiKey = Decrypt(stored);
                // 密钥解不开（换了 Windows 账户 / 机器）：记住密文，写回时原样保留
                if (provider.ApiKey.Length == 0 && !string.IsNullOrEmpty(stored))
                    _unreadableKeys[provider.Id] = stored;
                else
                    _unreadableKeys.Remove(provider.Id);
                list.Add(provider);
            }

            var active = document?.ActiveId ?? "";
            if (string.IsNullOrEmpty(active)
                || !list.Any(p => string.Equals(p.Id, active, StringComparison.Ordinal)))
                active = list.FirstOrDefault()?.Id ?? "";
            // 旧文件没有这个字段：默认允许，保持 P0 之前的行为不变
            return (list, active, document?.AllowControl ?? true);
        }

        // 旧版本：整份文件就是一路配置，迁成单服务商
        var legacy = JsonSerializer.Deserialize<AiProviderConfig>(text, Json);
        if (legacy is null) return (list, "", true);
        var preset = string.IsNullOrWhiteSpace(legacy.Preset) ? "custom" : legacy.Preset;
        var migrated = Normalize(new AiProviderConfig
        {
            Id = (preset == "custom" ? "c:" : "p:") + Guid.NewGuid().ToString("N"),
            Name = preset == "custom" ? "自定义 1" : "",
            IsCustom = preset == "custom",
            Preset = preset,
            Protocol = legacy.Protocol,
            BaseUrl = legacy.BaseUrl,
            ApiKey = Decrypt(legacy.ApiKey),
            Model = legacy.Model,
            Models = string.IsNullOrWhiteSpace(legacy.Model) ? new List<string>() : new List<string> { legacy.Model },
            Temperature = legacy.Temperature,
            MaxTokens = legacy.MaxTokens,
        });
        list.Add(migrated);
        return (list, migrated.Id, true);
    }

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
                using var fileLock = AcquireFileLock();
                WriteDocument(_providers);
            }
        }
        catch (IOException)
        {
            // 补名失败不影响本次使用，下次启动再补
        }
    }

    /// <summary>落盘：写一份把密钥保护过的副本，内存里保持明文；先写临时文件再原子替换。</summary>
    private static void WriteDocument(List<AiProviderConfig> providers)
    {
        Directory.CreateDirectory(AppPaths.ConfigDir);
        var document = new AiDocument
        {
            ActiveId = ActiveId,
            AllowControl = AllowControl,
            Providers = providers.Select(p => new AiProviderConfig
            {
                Id = p.Id,
                Name = p.Name,
                IsCustom = p.IsCustom,
                Preset = p.Preset,
                Protocol = p.Protocol,
                BaseUrl = p.BaseUrl,
                ApiKey = string.IsNullOrEmpty(p.ApiKey) && _unreadableKeys.TryGetValue(p.Id, out var rawKey)
                    ? rawKey
                    : Protect(p.ApiKey),
                Model = p.Model,
                Models = p.Models,
                Temperature = p.Temperature,
                MaxTokens = p.MaxTokens,
            }).ToList(),
        };

        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, Json));
        File.Move(temp, FilePath, true);
    }

    /// <summary>明文 → 落盘串；本机保护不可用时退回明文（仅 Linux 等不受支持的平台）。</summary>
    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return SecretStore.Protect(plain) ?? plain;
    }

    /// <summary>落盘串 → 明文；解不开返回空串，绝不让密文冒充密钥。</summary>
    private static string Decrypt(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!SecretStore.IsProtected(stored)) return stored;
        return SecretStore.Unprotect(stored) ?? "";
    }

    /// <summary>落盘用的外层结构：当前服务商 + 全部服务商。</summary>
    private sealed class AiDocument
    {
        public string ActiveId { get; set; } = "";
        public bool AllowControl { get; set; } = true;
        public List<AiProviderConfig> Providers { get; set; } = new();
    }
}
