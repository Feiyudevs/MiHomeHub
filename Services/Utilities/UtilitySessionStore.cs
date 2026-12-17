// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 登录态状态机与持久化：每个户号一条会话，凭据先经 <see cref="SecretStore"/>（Windows DPAPI /
/// macOS 本机密钥 AES-GCM）加密再落盘到 data/utility-sessions.json。
///
/// 状态派生规则：存储状态为 Blocked / NeedsReauth 时原样返回；否则按到期时间派生——
/// 过期 → NeedsReauth，离过期不足 <see cref="WarnWindow"/> → Expiring，其余 Valid。
/// 这个文件属于登录态，不进跨机备份包；换机后解不开一律按「需要重新授权」处理。
/// </summary>
public sealed class UtilitySessionStore
{
    /// <summary>离过期不足这么久就提示「快过期了」，界面提前给出重新授权入口。</summary>
    public static readonly TimeSpan WarnWindow = TimeSpan.FromHours(2);

    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionRecord> _items;
    private readonly Func<DateTimeOffset> _clock;
    private readonly JsonSerializerOptions _json = UtilityJson.CreateOptions();

    public UtilitySessionStore(string file, Func<DateTimeOffset>? clock = null)
    {
        _file = file;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _items = Load(file);
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataDir, "utility-sessions.json");

    /// <summary>读取会话并按当前时间派生状态；没有会话返回 null。</summary>
    public ProviderSession? Get(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        lock (_gate)
        {
            if (!_items.TryGetValue(accountId, out var record)) return null;

            var state = DeriveState(record, _clock(), out var message);
            return new ProviderSession(
                accountId,
                record.ProviderId,
                state,
                new Dictionary<string, string>(record.Credentials, StringComparer.Ordinal),
                record.ObtainedAt,
                record.ExpiresAt,
                message);
        }
    }

    /// <summary>只看状态，不复制凭据。</summary>
    public UtilityAuthState? StateOf(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        lock (_gate)
        {
            if (!_items.TryGetValue(accountId, out var record)) return null;
            return DeriveState(record, _clock(), out _);
        }
    }

    /// <summary>保存新会话：凭据加密后落盘；加密不可用时只在内存里生效，绝不退回明文写盘。</summary>
    public void Save(ProviderSession session)
    {
        if (string.IsNullOrWhiteSpace(session.AccountId)) return;
        lock (_gate)
        {
            var record = new SessionRecord
            {
                ProviderId = session.ProviderId,
                State = session.State == UtilityAuthState.Valid ? UtilityAuthState.Valid : UtilityAuthState.NeedsReauth,
                Credentials = new Dictionary<string, string>(session.Credentials, StringComparer.Ordinal),
                ObtainedAt = session.ObtainedAt,
                ExpiresAt = session.ExpiresAt,
                Message = session.Message,
            };
            _items[session.AccountId] = record;
            SaveLocked();
        }
    }

    /// <summary>抓取时被上游拒绝：清掉旧凭据并标记需要重新授权。</summary>
    public bool MarkNeedsReauth(string accountId, string? message)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(accountId, out var record)) return false;
            record.State = UtilityAuthState.NeedsReauth;
            record.Message = message;
            record.Credentials.Clear();
            SaveLocked();
            return true;
        }
    }

    /// <summary>被风控 / 封禁：不再自动尝试，等用户手动处理。</summary>
    public bool MarkBlocked(string accountId, string? message)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(accountId, out var record)) return false;
            record.State = UtilityAuthState.Blocked;
            record.Message = message;
            record.Credentials.Clear();
            SaveLocked();
            return true;
        }
    }

    public bool Remove(string accountId)
    {
        lock (_gate)
        {
            if (!_items.Remove(accountId)) return false;
            SaveLocked();
            return true;
        }
    }

    private static UtilityAuthState DeriveState(SessionRecord record, DateTimeOffset now, out string? message)
    {
        if (record.State is UtilityAuthState.Blocked or UtilityAuthState.NeedsReauth)
        {
            message = record.Message;
            return record.State;
        }

        if (record.ExpiresAt is { } expires)
        {
            if (expires <= now)
            {
                message = "会话已过期，请重新授权";
                return UtilityAuthState.NeedsReauth;
            }
            if (expires - now <= WarnWindow)
            {
                message = "会话即将过期";
                return UtilityAuthState.Expiring;
            }
        }

        message = record.Message;
        return UtilityAuthState.Valid;
    }

    private Dictionary<string, SessionRecord> Load(string file)
    {
        var result = new Dictionary<string, SessionRecord>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file)) return result;
            var dto = JsonSerializer.Deserialize<Dictionary<string, SessionDto>>(File.ReadAllText(file), _json);
            if (dto is null) return result;

            foreach (var (accountId, item) in dto)
            {
                if (string.IsNullOrWhiteSpace(accountId) || item is null) continue;

                var record = new SessionRecord
                {
                    ProviderId = item.ProviderId ?? "",
                    State = ParseState(item.State),
                    ObtainedAt = item.ObtainedAt,
                    ExpiresAt = item.ExpiresAt,
                    Message = item.Message,
                };

                // 凭据是空对象（手动来源）也要经过一次保护，才能区分「本来就没有」和「解不开」
                var decoded = false;
                if (!string.IsNullOrWhiteSpace(item.CredentialsProtected))
                {
                    var plain = SecretStore.Unprotect(item.CredentialsProtected);
                    if (plain is not null)
                    {
                        try
                        {
                            var credentials = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
                            if (credentials is not null)
                            {
                                foreach (var (key, value) in credentials)
                                    record.Credentials[key] = value;
                                decoded = true;
                            }
                        }
                        catch
                        {
                            // 解开的明文不是合法 JSON：当作凭据不可用，走重新授权
                        }
                    }
                }

                // 原本是 Valid 但凭据解不开（换机 / 换用户 / 文件损坏）：按需要重新授权处理
                if (record.State == UtilityAuthState.Valid && !decoded)
                {
                    record.State = UtilityAuthState.NeedsReauth;
                    record.Message ??= "本机无法解密登录会话，请重新授权";
                }

                result[accountId] = record;
            }
        }
        catch
        {
            // 会话文件损坏：当作全部需要重新授权，源文件留给人排查
            result.Clear();
        }
        return result;
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var dto = new Dictionary<string, SessionDto>(_items.Count, StringComparer.Ordinal);
            foreach (var (accountId, record) in _items)
            {
                // 保护失败（平台不支持 / 密钥不可用）时写 null：下次读回按「解不开」处理走重新授权，绝不退回明文
                var protectedCredentials = SecretStore.Protect(JsonSerializer.Serialize(record.Credentials));

                dto[accountId] = new SessionDto
                {
                    ProviderId = record.ProviderId,
                    State = record.State switch
                    {
                        UtilityAuthState.NeedsReauth => "needsReauth",
                        UtilityAuthState.Blocked => "blocked",
                        _ => "valid",
                    },
                    CredentialsProtected = protectedCredentials,
                    ObtainedAt = record.ObtainedAt,
                    ExpiresAt = record.ExpiresAt,
                    Message = record.Message,
                };
            }

            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto, _json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch
        {
            // 写盘失败只在下次启动时丢会话（重新授权即可），不影响本次运行
        }
    }

    private static UtilityAuthState ParseState(string? state) => state switch
    {
        "blocked" => UtilityAuthState.Blocked,
        "needsReauth" => UtilityAuthState.NeedsReauth,
        _ => UtilityAuthState.Valid,
    };

    private sealed class SessionRecord
    {
        public string ProviderId { get; set; } = "";
        public UtilityAuthState State { get; set; } = UtilityAuthState.Valid;
        public Dictionary<string, string> Credentials { get; set; } = new(StringComparer.Ordinal);
        public DateTimeOffset ObtainedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string? Message { get; set; }
    }

    private sealed class SessionDto
    {
        public string? ProviderId { get; set; }
        public string? State { get; set; }
        public string? CredentialsProtected { get; set; }
        public DateTimeOffset ObtainedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string? Message { get; set; }
    }
}
