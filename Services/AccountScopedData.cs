// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;

namespace MiHomeHub.Services;

/// <summary>
/// 账号级本地数据的统一目录：%APPDATA%\Feiyu\MiHomeHub\data\accounts\&lt;uid&gt;\。
/// 快捷键、本地定时 / 联动、桌面组件布局、3D Home 方案都放这里，切号互不可见；
/// 退出登录只清登录凭证与设备缓存，账号目录原样留着，重新登录原账号后照常恢复。
/// 未登录时落在一个临时 guest 目录（3D Home 默认样板间用），登录后把 guest 里另存的户型方案并进账号再清空，避免成了第二个账号。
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

    /// <summary>
    /// 把单账号版本留在旧位置的数据认领到当前账号目录：目标是空位时直接搬过去，
    /// 目标已存在就把旧副本挪进 backup 留底（不直接删文件），保证旧文件不会被下一个登录的账号再认领一次。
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
                KeepBackupCopy(legacyPath);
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
                    if (File.Exists(dest)) KeepBackupCopy(file);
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

    /// <summary>
    /// 登录后清 guest 目录前，先把未登录时另存的 3D 户型方案并进当前账号，用户刚画的方案不会因为登录被清掉。
    /// 与账号已有方案重名时给并入的一份加序号，不覆盖账号自己的方案。
    /// </summary>
    public static void AdoptGuestFloorPlans()
    {
        if (!HasAccount) return;
        var srcDir = Path.Combine(AccountsRoot, GuestKey, "floorplans");
        if (!Directory.Exists(srcDir)) return;
        try
        {
            var destDir = Path.Combine(Dir, "floorplans");
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.EnumerateFiles(srcDir, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var dest = Path.Combine(destDir, name + ".json");
                var index = 2;
                while (File.Exists(dest))
                    dest = Path.Combine(destDir, $"{name} ({index++}).json");
                try
                {
                    File.Move(file, dest);
                }
                catch
                {
                    try { File.Copy(file, dest, overwrite: false); } catch { /* 单个方案搬不过来就留在 guest 随目录一起清掉，不阻塞登录 */ }
                }
            }
        }
        catch
        {
            // 并入失败不影响登录
        }
    }

    /// <summary>
    /// 清掉未登录时的 guest 目录：方案已先并入当前账号，剩下的（未登录时改过的默认户型、底图、AI 生成记录）
    /// 整目录挪进 backup\guest-&lt;时间&gt;\ 留底而不是直接擦掉，登录后不会再被当成账号数据读到。
    /// </summary>
    public static void DeleteGuest()
    {
        var guest = Path.Combine(AccountsRoot, GuestKey);
        if (!Directory.Exists(guest)) return;
        try
        {
            var backup = Path.Combine(AppPaths.Dir, "backup", "guest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var parent = Path.GetDirectoryName(backup);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var candidate = backup;
            for (var i = 2; Directory.Exists(candidate); i++) candidate = backup + "-" + i;
            Directory.Move(guest, candidate);
        }
        catch
        {
            // 挪不动就留在 guest 目录，下次登录再试，不直接删
        }
    }

    /// <summary>把不该被新账号认领的旧文件挪进 backup\legacy-&lt;时间&gt;\ 留底；挪不动就原样留着，绝不直接删。</summary>
    private static void KeepBackupCopy(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "backup", "legacy-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(path));
            for (var i = 2; File.Exists(dest); i++)
                dest = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + $" ({i})" + Path.GetExtension(path));
            File.Move(path, dest);
        }
        catch
        {
            // 挪不动就留着旧文件，下一次再试
        }
    }
}