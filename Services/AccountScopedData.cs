// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;

namespace MiHomeHub.Services;

/// <summary>
/// 账号级本地数据的统一目录：%APPDATA%\Feiyu\MiHomeHub\data\accounts\&lt;uid&gt;\。
/// 快捷键、本地定时 / 联动、桌面组件布局、3D Home 方案都放这里，切号互不可见，退出登录整目录删掉。
/// 未登录时落在一个临时 guest 目录（3D Home 默认样板间用），登录后清空，避免成了第二个账号。
/// </summary>
public static class AccountScopedData
{
    public const string GuestKey = "_guest";

    private static readonly object Gate = new();
    private static readonly HashSet<string> Claimed = new(StringComparer.Ordinal);

    public static string Uid => AccountStore.SafeUid(AccountStore.ActiveUid);
    public static bool HasAccount => !string.IsNullOrEmpty(Uid);

    public static string AccountsRoot => Path.Combine(AppPaths.DataDir, "accounts");

    /// <summary>当前账号的数据目录；未登录时是 guest 目录（退出时会整目录清掉）。</summary>
    public static string Dir => Path.Combine(AccountsRoot, HasAccount ? Uid : GuestKey);

    public static string DirOf(string uid)
    {
        var safe = AccountStore.SafeUid(uid);
        return Path.Combine(AccountsRoot, string.IsNullOrEmpty(safe) ? GuestKey : safe);
    }

    /// <summary>
    /// 把单账号版本留在旧位置的数据认领到当前账号目录：目标是空位时直接搬过去，
    /// 目标已存在就删掉旧副本，保证旧文件不会被下一个登录的账号再认领一次。
    /// 只在登录态执行，未登录不碰旧文件。
    /// </summary>
    public static void ClaimLegacyFile(string legacyPath, string relativeName)
    {
        if (!HasAccount || string.IsNullOrEmpty(legacyPath) || string.IsNullOrEmpty(relativeName)) return;
        var key = Uid + "|f|" + relativeName;
        lock (Gate)
        {
            if (!Claimed.Add(key)) return;
        }
        try
        {
            if (!File.Exists(legacyPath)) return;
            var target = Path.Combine(Dir, relativeName);
            if (File.Exists(target))
            {
                try { File.Delete(legacyPath); } catch { /* 旧副本删不掉也不影响新账号读取自己的文件 */ }
                return;
            }
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                File.Move(legacyPath, target);
            }
            catch
            {
                try { File.Copy(legacyPath, target, overwrite: true); File.Delete(legacyPath); } catch { /* 迁移失败保留旧文件，下次再试 */ }
            }
        }
        catch
        {
            // 迁移失败不影响启动，旧文件还在
        }
    }

    /// <summary>目录版：把旧目录里的文件搬到当前账号目录的同名子目录，搬完删旧目录。</summary>
    public static void ClaimLegacyDir(string legacyDir, string relativeDir)
    {
        if (!HasAccount || string.IsNullOrEmpty(legacyDir) || string.IsNullOrEmpty(relativeDir)) return;
        var key = Uid + "|d|" + relativeDir;
        lock (Gate)
        {
            if (!Claimed.Add(key)) return;
        }
        try
        {
            if (!Directory.Exists(legacyDir)) return;
            var target = Path.Combine(Dir, relativeDir);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(legacyDir))
            {
                var dest = Path.Combine(target, Path.GetFileName(file));
                try
                {
                    if (File.Exists(dest)) File.Delete(file);
                    else File.Move(file, dest);
                }
                catch
                {
                    try { File.Copy(file, dest, overwrite: true); File.Delete(file); } catch { /* 单个文件迁移失败保留原处 */ }
                }
            }
            try
            {
                if (Directory.GetFiles(legacyDir).Length == 0) Directory.Delete(legacyDir, recursive: true);
            }
            catch
            {
                // 目录里还有没搬走的文件就留着，下次启动再试
            }
        }
        catch
        {
            // 迁移失败不影响启动
        }
    }

    /// <summary>3D Home 的全部落盘文件：默认方案、方案目录、底图记录、AI 生成任务与升级备份。</summary>
    public static void ClaimLegacyFloorPlan()
    {
        if (!HasAccount) return;
        ClaimLegacyFile(Path.Combine(AppPaths.Dir, "floorplan.json"), "floorplan.json");
        ClaimLegacyFile(Path.Combine(AppPaths.Dir, "floorplan-base.json"), "floorplan-base.json");
        ClaimLegacyFile(Path.Combine(AppPaths.Dir, "floorplan.prev-showroom.json"), "floorplan.prev-showroom.json");
        ClaimLegacyFile(Path.Combine(AppPaths.Dir, "floorplan.legacy.json"), "floorplan.legacy.json");
        ClaimLegacyDir(Path.Combine(AppPaths.Dir, "floorplans"), "floorplans");
        ClaimLegacyDir(Path.Combine(AppPaths.Dir, "floorplan-ai"), "floorplan-ai");
    }

    /// <summary>退出登录：删掉这个账号在本机的全部账号级数据。</summary>
    public static void DeleteAccount(string uid)
    {
        var dir = DirOf(uid);
        DeleteDir(dir);
        Claimed.RemoveWhere(k => k.StartsWith(AccountStore.SafeUid(uid) + "|", StringComparison.Ordinal));
    }

    /// <summary>清掉未登录时的 guest 方案目录（登录后不该留着，退出时也不该留）。</summary>
    public static void DeleteGuest() => DeleteDir(Path.Combine(AccountsRoot, GuestKey));

    private static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 删不掉（被占用）时保留原目录，下次退出或启动清理再试
        }
    }
}