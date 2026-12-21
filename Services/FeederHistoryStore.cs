// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace MiHomeHub.Services;

/// <summary>一条本机存档的喂食记录（不含文字描述，展示文案由界面按 kind / portion 拼）。</summary>
public sealed record FeederHistoryRecord(DateTime Time, int Portion, bool Manual);

/// <summary>
/// 喂食记录本机存档：<c>%APPDATA%\Feiyu\MiHomeHub\data\feeder.db</c>。
/// <para>
/// 涂鸦云设备日志只保留近 7 天（实测查 7 天以前的时间窗返回空），
/// 每次刷新把云端的出粮上报并进这张表，超过 7 天的旧记录就能继续留在本机。
/// 以「设备 + 时间 + 类型 + 份数」为主键去重，重复刷新不会产生重复行。
/// </para>
/// </summary>
public static class FeederHistoryStore
{
    private static readonly object InitGate = new();
    private static bool _ready;
    private static string? _overridePath;

    /// <summary>测试用：临时换到别的库文件；传 null 恢复正式路径。</summary>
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

    public static string DbPath => _overridePath ?? Path.Combine(AppPaths.DataDir, "feeder.db");

    private static SqliteConnection Open()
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
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureSchema()
    {
        lock (InitGate)
        {
            if (_ready) return;
            Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS feeder_feed_logs (
                    device_id  TEXT    NOT NULL,
                    event_time INTEGER NOT NULL,
                    kind       TEXT    NOT NULL,
                    portion    INTEGER NOT NULL,
                    PRIMARY KEY (device_id, event_time, kind, portion)
                );
                CREATE INDEX IF NOT EXISTS idx_feed_logs_device_time
                    ON feeder_feed_logs (device_id, event_time DESC);
                """;
            cmd.ExecuteNonQuery();
            _ready = true;
        }
    }

    /// <summary>把一批云端记录并进本机存档（按主键去重）；写库失败只吞掉，不影响界面显示云端记录。</summary>
    public static void Merge(string deviceId, IEnumerable<FeederHistoryRecord> records)
    {
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO feeder_feed_logs (device_id, event_time, kind, portion)
                VALUES ($device, $time, $kind, $portion);
                """;
            var pDevice = cmd.Parameters.Add("$device", SqliteType.Text);
            var pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
            var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
            var pPortion = cmd.Parameters.Add("$portion", SqliteType.Integer);
            pDevice.Value = deviceId;
            foreach (var r in records)
            {
                pTime.Value = new DateTimeOffset(DateTime.SpecifyKind(r.Time, DateTimeKind.Local)).ToUnixTimeMilliseconds();
                pKind.Value = r.Manual ? "manual" : "feed";
                pPortion.Value = r.Portion;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 本机存档失败不影响本次云端记录展示，下次刷新会再并一次
        }
    }

    /// <summary>读出这台设备的全部本机存档（新 → 旧）；读失败返回空表。</summary>
    public static List<FeederHistoryRecord> ReadAll(string deviceId)
    {
        var list = new List<FeederHistoryRecord>();
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT event_time, portion, kind FROM feeder_feed_logs
                WHERE device_id = $device ORDER BY event_time DESC;
                """;
            cmd.Parameters.AddWithValue("$device", deviceId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var time = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).LocalDateTime;
                list.Add(new FeederHistoryRecord(time, reader.GetInt32(1),
                    string.Equals(reader.GetString(2), "manual", StringComparison.Ordinal)));
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 存档读不出来就只显示云端这批
        }
        return list;
    }
}