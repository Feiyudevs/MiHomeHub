// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiHomeHub.Services.Utilities;

/// <summary>手动录入的数据：自己填的余额 / 欠费 + 每期账单（含缴费日期）。</summary>
public sealed class ManualUtilityData
{
    public double? Balance { get; set; }
    public double? Arrears { get; set; }
    public List<UtilityBill> Bills { get; set; } = new();
    /// <summary>在线户号手动标记已缴费的账期（yyyy-MM → 标记日期）；官方刷新没返回缴费状态时靠它记住。</summary>
    public Dictionary<string, DateOnly> PaidPeriods { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 用户配置的缴费户号与手动录入的账单，落在 data/utilities.json。
/// 这里<b>没有凭据</b>（凭据只在加密的 utility-sessions.json），所以整份文件可以进跨机备份包；
/// 换机后账号还在、手动账单还在，只需重新授权。
/// </summary>
public sealed class UtilityAccountStore
{
    private readonly string _file;
    private readonly object _gate = new();
    private StoreFile _state;
    private readonly JsonSerializerOptions _json;

    public UtilityAccountStore(string file)
    {
        _file = file;
        _json = UtilityJson.CreateOptions();
        _state = Load(file, _json);
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataDir, "utilities.json");

    public IReadOnlyList<UtilityAccount> Accounts
    {
        get
        {
            lock (_gate) return _state.Accounts.ToList();
        }
    }

    public UtilityAccount? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate) return _state.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
    }

    public UtilityAccount? FindByNumber(string providerId, string accountNo)
    {
        lock (_gate)
        {
            return _state.Accounts.FirstOrDefault(a =>
                string.Equals(a.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.AccountNo, accountNo, StringComparison.Ordinal));
        }
    }

    /// <summary>加一个户号；Id 为空时按「供应商 + 户号」生成稳定 id，重复添加返回已有的那条。</summary>
    public UtilityAccount Add(UtilityAccount account)
    {
        lock (_gate)
        {
            var id = string.IsNullOrWhiteSpace(account.Id)
                ? MakeId(account.ProviderId, account.AccountNo)
                : account.Id;
            var existing = _state.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            if (existing is not null)
            {
                // 旧数据没记所属登录账号，补上这次登录的账号便于按账号分组展示
                if (string.IsNullOrWhiteSpace(existing.LoginAccount) && !string.IsNullOrWhiteSpace(account.LoginAccount))
                {
                    var updated = existing with { LoginAccount = account.LoginAccount };
                    var index = _state.Accounts.IndexOf(existing);
                    if (index >= 0) _state.Accounts[index] = updated;
                    SaveLocked();
                    return updated;
                }
                return existing;
            }

            var saved = account with { Id = id };
            _state.Accounts.Add(saved);
            SaveLocked();
            return saved;
        }
    }

    /// <summary>设置或清除户号别名（只改本机账户配置，不动凭据）。</summary>
    public UtilityAccount? SetAlias(string id, string? alias)
    {
        lock (_gate)
        {
            var existing = _state.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            if (existing is null) return null;
            var value = (alias ?? "").Trim();
            if (string.Equals((existing.Alias ?? "").Trim(), value, StringComparison.Ordinal)) return existing;
            var updated = existing with { Alias = value };
            var index = _state.Accounts.IndexOf(existing);
            if (index >= 0) _state.Accounts[index] = updated;
            SaveLocked();
            return updated;
        }
    }

    /// <summary>移除户号，连同它的手动账单；会话与快照缓存由调用方分别清理。</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            var removed = _state.Accounts.RemoveAll(a => string.Equals(a.Id, id, StringComparison.Ordinal)) > 0;
            _state.Manual.Remove(id);
            if (removed) SaveLocked();
            return removed;
        }
    }

    public static string MakeId(string providerId, string accountNo)
    {
        var raw = (providerId ?? "").Trim().ToLowerInvariant() + "|" + (accountNo ?? "").Trim();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    public ManualUtilityData GetManualData(string accountId)
    {
        lock (_gate)
        {
            if (!_state.Manual.TryGetValue(accountId, out var data) || data is null)
                return new ManualUtilityData();
            return new ManualUtilityData
            {
                Balance = data.Balance,
                Arrears = data.Arrears,
                Bills = data.Bills.Select(CloneBill).ToList(),
                PaidPeriods = new Dictionary<string, DateOnly>(data.PaidPeriods ?? new Dictionary<string, DateOnly>(), StringComparer.Ordinal),
            };
        }
    }

    /// <summary>该户号手动标记过已缴费的账期（返回副本）。</summary>
    public IReadOnlyDictionary<string, DateOnly> GetPaidMarks(string accountId)
    {
        lock (_gate)
        {
            if (!_state.Manual.TryGetValue(accountId, out var data) || data?.PaidPeriods is null)
                return new Dictionary<string, DateOnly>(StringComparer.Ordinal);
            return new Dictionary<string, DateOnly>(data.PaidPeriods, StringComparer.Ordinal);
        }
    }

    /// <summary>手动标记 / 取消某期账单已缴费；<paramref name="paidOn"/> 为 null 表示取消标记。</summary>
    public bool SetPaidMark(string accountId, string period, DateOnly? paidOn)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(period)) return false;
        lock (_gate)
        {
            if (paidOn is null)
            {
                if (!_state.Manual.TryGetValue(accountId, out var existing) || existing?.PaidPeriods is null) return false;
                if (!existing.PaidPeriods.Remove(period)) return false;
                SaveLocked();
                return true;
            }

            if (!_state.Manual.TryGetValue(accountId, out var data) || data is null)
            {
                data = new ManualUtilityData();
                _state.Manual[accountId] = data;
            }
            data.PaidPeriods ??= new Dictionary<string, DateOnly>(StringComparer.Ordinal);
            data.PaidPeriods[period] = paidOn.Value;
            SaveLocked();
            return true;
        }
    }

    /// <summary>
    /// 记一笔账单。账期相同视为更新同一期（保留原 id），否则新增。
    /// 返回落盘后的账单（带生成的 Id）。
    /// </summary>
    public UtilityBill UpsertManualBill(string accountId, UtilityBill bill)
    {
        lock (_gate)
        {
            if (!_state.Manual.TryGetValue(accountId, out var data) || data is null)
            {
                data = new ManualUtilityData();
                _state.Manual[accountId] = data;
            }

            var saved = bill with { AccountId = accountId };
            var index = -1;
            if (!string.IsNullOrWhiteSpace(saved.Period))
            {
                index = data.Bills.FindIndex(b => string.Equals(b.Period, saved.Period, StringComparison.Ordinal));
            }
            else if (!string.IsNullOrWhiteSpace(saved.Id))
            {
                index = data.Bills.FindIndex(b => string.Equals(b.Id, saved.Id, StringComparison.Ordinal));
            }

            if (index >= 0)
            {
                var old = data.Bills[index];
                saved = saved with
                {
                    Id = string.IsNullOrWhiteSpace(saved.Id) ? old.Id : saved.Id,
                };
                data.Bills[index] = saved;
            }
            else
            {
                saved = saved with
                {
                    Id = string.IsNullOrWhiteSpace(saved.Id)
                        ? "manual-" + Guid.NewGuid().ToString("N")[..10]
                        : saved.Id,
                };
                data.Bills.Add(saved);
            }

            SaveLocked();
            return saved;
        }
    }

    public bool RemoveManualBill(string accountId, string billId)
    {
        lock (_gate)
        {
            if (!_state.Manual.TryGetValue(accountId, out var data) || data is null) return false;
            var removed = data.Bills.RemoveAll(b => string.Equals(b.Id, billId, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    public void SetManualSummary(string accountId, double? balance, double? arrears)
    {
        lock (_gate)
        {
            if (!_state.Manual.TryGetValue(accountId, out var data) || data is null)
            {
                data = new ManualUtilityData();
                _state.Manual[accountId] = data;
            }
            data.Balance = balance;
            data.Arrears = arrears;
            SaveLocked();
        }
    }

    private static UtilityBill CloneBill(UtilityBill b) => b with { };

    private StoreFile Load(string file, JsonSerializerOptions json)
    {
        try
        {
            if (!File.Exists(file)) return new StoreFile();
            var loaded = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(file), json);
            if (loaded is null) return new StoreFile();
            loaded.Accounts ??= new List<UtilityAccount>();
            loaded.Manual ??= new Dictionary<string, ManualUtilityData>(StringComparer.Ordinal);
            foreach (var data in loaded.Manual.Values)
            {
                data.Bills ??= new List<UtilityBill>();
                data.PaidPeriods = data.PaidPeriods is null
                    ? new Dictionary<string, DateOnly>(StringComparer.Ordinal)
                    : new Dictionary<string, DateOnly>(data.PaidPeriods, StringComparer.Ordinal);
            }
            return loaded;
        }
        catch
        {
            // 文件损坏就当空账本：源文件留着，用户还能手动恢复；不能因此起不来
            return new StoreFile();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, _json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch
        {
            // 落盘失败不影响本次会话内存里的数据
        }
    }

    private sealed class StoreFile
    {
        public int SchemaVersion { get; set; } = 1;
        public List<UtilityAccount> Accounts { get; set; } = new();
        public Dictionary<string, ManualUtilityData> Manual { get; set; } = new(StringComparer.Ordinal);
    }
}

/// <summary>一份带时效标记的快照缓存条目。</summary>
public sealed record CachedUtilitySnapshot(
    ProviderSnapshot Snapshot,
    UtilityDataQuality Quality,
    string? Error,
    DateTimeOffset StoredAt);

/// <summary>
/// 最近一次成功快照的磁盘缓存（data/utility-cache.json）。属于派生数据，不进备份包：
/// 重启后先显示上次结果标为 Cached，抓取失败标为 Stale，不会白屏。
/// </summary>
public sealed class UtilitySnapshotCache
{
    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, CachedUtilitySnapshot> _items;
    private readonly JsonSerializerOptions _json;

    public UtilitySnapshotCache(string file)
    {
        _file = file;
        _json = UtilityJson.CreateOptions();
        _items = Load(file, _json);
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataDir, "utility-cache.json");

    public bool TryGet(string accountId, out CachedUtilitySnapshot cached)
    {
        lock (_gate) return _items.TryGetValue(accountId, out cached!);
    }

    public void Set(string accountId, ProviderSnapshot snapshot, UtilityDataQuality quality, string? error)
    {
        lock (_gate)
        {
            _items[accountId] = new CachedUtilitySnapshot(snapshot, quality, error, DateTimeOffset.Now);
            SaveLocked();
        }
    }

    public void Remove(string accountId)
    {
        lock (_gate)
        {
            if (_items.Remove(accountId)) SaveLocked();
        }
    }

    private static Dictionary<string, CachedUtilitySnapshot> Load(string file, JsonSerializerOptions json)
    {
        try
        {
            if (!File.Exists(file)) return new Dictionary<string, CachedUtilitySnapshot>(StringComparer.Ordinal);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedUtilitySnapshot>>(File.ReadAllText(file), json);
            return loaded is null
                ? new Dictionary<string, CachedUtilitySnapshot>(StringComparer.Ordinal)
                : new Dictionary<string, CachedUtilitySnapshot>(loaded, StringComparer.Ordinal);
        }
        catch
        {
            // 缓存损坏就丢掉：下一次抓取会重新写回来
            return new Dictionary<string, CachedUtilitySnapshot>(StringComparer.Ordinal);
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, _json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch
        {
            // 写不进去只影响下次重启后的恢复，不影响本次运行
        }
    }
}

/// <summary>Utilities 目录统一的 JSON 选项：camelCase、枚举按字符串读写、允许注释与尾逗号。</summary>
internal static class UtilityJson
{
    public static JsonSerializerOptions CreateOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
