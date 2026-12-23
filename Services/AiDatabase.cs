// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace MiHomeHub.Services;

/// <summary>
/// AI 相关数据统一存放在 <c>%APPDATA%\Feiyu\MiHomeHub\data\ai.db</c>：
/// 对话 / 绘图服务商配置、语音识别配置、对话存档、会话图片与 AI 面板状态。
/// 小型键值放 meta 表，服务商、会话、图片各占一张表；首次打开自动建表（WAL + busy_timeout，支持多实例共用）。
/// </summary>
internal static class AiDatabase
{
    private const int SchemaVersion = 4;

    private static readonly object InitGate = new();
    private static bool _ready;
    private static string? _overridePath;

    /// <summary>测试用：临时换到别的库文件；传 null 恢复正式路径，换库后下次打开会重新建表。</summary>
    internal static string? OverridePath
    {
        get => _overridePath;
        set
        {
            lock (InitGate)
            {
                _overridePath = value;
                _ready = false;
            }
        }
    }

    public static string DbPath => _overridePath ?? Path.Combine(AppPaths.DataDir, "ai.db");

    /// <summary>打开连接（库不存在就创建并补齐表结构）；用完即关。</summary>
    public static SqliteConnection Open()
    {
        EnsureSchema();
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5,
        }.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    /// <summary>读一个 meta 值；没有或读库失败返回 null。</summary>
    public static string? TryGetMeta(string key)
    {
        try
        {
            using var conn = Open();
            return GetMeta(conn, null, key);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>写一个 meta 值（value 为 null 表示删除）；失败返回 false。</summary>
    public static bool TrySetMeta(string key, string? value)
    {
        try
        {
            using var conn = Open();
            SetMeta(conn, null, key, value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetMeta(SqliteConnection conn, SqliteTransaction? tx, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public static void SetMeta(SqliteConnection conn, SqliteTransaction? tx, string key, string? value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (value is null)
        {
            cmd.CommandText = "DELETE FROM meta WHERE key = $key";
            cmd.Parameters.AddWithValue("$key", key);
        }
        else
        {
            cmd.CommandText =
                "INSERT INTO meta(key, value) VALUES ($key, $value) " +
                "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
        }
        cmd.ExecuteNonQuery();
    }

    private static void EnsureSchema()
    {
        if (_ready) return;
        lock (InitGate)
        {
            if (_ready) return;

            Directory.CreateDirectory(AppPaths.DataDir);
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = 10,
            }.ToString());
            conn.Open();

            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=10000;";
                pragma.ExecuteNonQuery();
            }

            using (var version = conn.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version";
                if (Convert.ToInt32(version.ExecuteScalar()) >= SchemaVersion)
                {
                    _ready = true;
                    return;
                }
            }

            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS meta (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS ai_providers (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL DEFAULT '',
                        is_custom INTEGER NOT NULL DEFAULT 0,
                        preset TEXT NOT NULL DEFAULT '',
                        protocol TEXT NOT NULL DEFAULT '',
                        base_url TEXT NOT NULL DEFAULT '',
                        api_key TEXT NOT NULL DEFAULT '',
                        model TEXT NOT NULL DEFAULT '',
                        models TEXT NOT NULL DEFAULT '[]',
                        temperature REAL NOT NULL DEFAULT 0.7,
                        max_tokens INTEGER NOT NULL DEFAULT 4096,
                        sort_order INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE IF NOT EXISTS image_providers (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL DEFAULT '',
                        is_custom INTEGER NOT NULL DEFAULT 0,
                        preset TEXT NOT NULL DEFAULT '',
                        base_url TEXT NOT NULL DEFAULT '',
                        api_key TEXT NOT NULL DEFAULT '',
                        model TEXT NOT NULL DEFAULT '',
                        models TEXT NOT NULL DEFAULT '[]',
                        sort_order INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE IF NOT EXISTS chat_sessions (
                        id TEXT PRIMARY KEY,
                        kind TEXT NOT NULL DEFAULT 'chat',
                        title TEXT NOT NULL DEFAULT '',
                        updated_at INTEGER NOT NULL,
                        archived INTEGER NOT NULL DEFAULT 0,
                        messages TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_chat_sessions_updated ON chat_sessions(updated_at DESC);
                    CREATE TABLE IF NOT EXISTS chat_images (
                        session_id TEXT NOT NULL,
                        name TEXT NOT NULL,
                        data BLOB NOT NULL,
                        PRIMARY KEY (session_id, name)
                    );
                    CREATE TABLE IF NOT EXISTS thirdparty_ai_panels (
                        cache_key TEXT PRIMARY KEY,
                        brand TEXT NOT NULL DEFAULT '',
                        category TEXT NOT NULL DEFAULT '',
                        model TEXT NOT NULL DEFAULT '',
                        payload TEXT NOT NULL,
                        created_at INTEGER NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS thirdparty_ai_applied (
                        did TEXT PRIMARY KEY,
                        cache_key TEXT NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS ai_skills (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL DEFAULT '',
                        description TEXT NOT NULL DEFAULT '',
                        source TEXT NOT NULL DEFAULT '',
                        enabled INTEGER NOT NULL DEFAULT 1,
                        installed_at INTEGER NOT NULL DEFAULT 0
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            using (var setVersion = conn.CreateCommand())
            {
                setVersion.Transaction = tx;
                setVersion.CommandText = $"PRAGMA user_version = {SchemaVersion}";
                setVersion.ExecuteNonQuery();
            }
            tx.Commit();
            _ready = true;
        }
    }
}