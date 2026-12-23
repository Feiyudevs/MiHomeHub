// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text.Json;

namespace MiHomeHub.Services;

/// <summary>
/// 主动巡检的提醒记录，存在 %APPDATA%\Feiyu\MiHomeHub\data\home-watch.json。
/// 记下今天提醒过没有、上次提醒时的问题清单与时间：重启应用后照样按「每天最多一次」判断，
/// 不会每次启动都再弹一遍。
/// </summary>
public static class HomeWatchStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "home-watch.json");

    public sealed class State
    {
        /// <summary>上次弹提醒的日期（yyyy-MM-dd），空串＝还没提醒过。</summary>
        public string Day { get; set; } = "";

        /// <summary>上次弹提醒时的问题清单签名，用来判断问题有没有变化。</summary>
        public string Signature { get; set; } = "";

        /// <summary>上次弹提醒的时间（本地时间），用来判断距上次提醒是否满 6 小时。</summary>
        public DateTime NotifiedAt { get; set; } = DateTime.MinValue;
    }

    public static State Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new State();
            return JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath)) ?? new State();
        }
        catch
        {
            // 文件坏了或读不到就当今天还没提醒过
            return new State();
        }
    }

    public static void Save(State state)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            JsonFile.WriteAllText(FilePath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // 写不进去就只在本次运行内生效，下次启动最多再提醒一次
        }
    }
}