// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services.WebDav;

namespace MiHomeHub.Services.Profile;

/// <summary>备份包里读出来的信息，导入前给用户确认用。</summary>
public sealed class UserDataPackageInfo
{
    public required string Path { get; init; }

    public required UserDataManifest Manifest { get; init; }

    public required IReadOnlyList<UserDataCategory> Categories { get; init; }
}

/// <summary>导入完成后的统计：写了几个文件、带过来几个图标、导入前备份在哪。</summary>
public sealed class UserDataImportResult
{
    public int FileCount { get; init; }

    public int IconCount { get; init; }

    public string BackupDir { get; init; } = "";
}

/// <summary>
/// 用户数据的打包与合并：一个 zip 装下命名、排序、桌面布局、自定义图标、定时与校准、3D 户型，
/// 换电脑时导出再导入即可，不经过云端。
///
/// 刻意不装进包里的东西：<c>auth.json</c> / <c>mina.json</c>（DPAPI / 钥匙串加密，换机解不开）、
/// <c>telemetry.json</c>（deviceId 复制过去会让两台机器的统计互相污染）、
/// <c>devices.json</c>（云端缓存，登录后自动重建）、
/// <c>env-history.json</c> / <c>usage-records.json</c>（本机采样与云端缓存，合在一起会重复计数）、
/// <c>window.json</c>（窗口位置换屏没意义）、<c>hubIps</c>（局域网地址换网络就失效）、
/// <c>floorplan-base.json</c>（户型描图底图记的是本机绝对路径，换机后用不了）。
///
/// 导入只做文件层合并，不碰任何 Store；写完由调用方重启应用，静态 Store 才会读到新值。
/// 这不是体验问题：Store 在进程里缓存着旧值，不重启下一次保存会把导入结果覆盖回去。
/// </summary>
public static class UserDataPackage
{
    /// <summary>当前包格式版本。</summary>
    public const int SchemaVersion = 2;

    private const string AppEntry = "profile/app.json";
    private const string DesktopEntry = "profile/desktop.json";
    private const string FloorPlanEntry = "profile/floorplan.json";
    private const string FloorPlanPlansPrefix = "profile/floorplans/";
    private const string WebDavEntry = "profile/webdav-backup.json";
    private const string LoginEntry = "profile/login.json";

    /// <summary>单个条目的解压上限：图标正常几百 KB，挡住被塞了奇怪内容的包。</summary>
    private const long MaxEntryBytes = 20 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonRead = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions JsonWrite = new()
    {
        WriteIndented = true,
    };

    /// <summary>app.json 里按类别划走的字段；没列进来的（机器绑定、登录相关）不导出也不导入。</summary>
    private static readonly Dictionary<UserDataCategory, string[]> AppFields = new()
    {
        [UserDataCategory.Appearance] = new[]
        {
            "cardShadow",
        },
        [UserDataCategory.Naming] = new[]
        {
            "deviceNames", "roomOverrides", "channelNames", "channelRooms", "channelBinds", "lightMarks",
            "defaultSpeakerDid", "desktopAcDid", "cameraDid",
        },
        [UserDataCategory.Ordering] = new[]
        {
            "roomOrder", "automationGroupByRoom", "roomDeviceOrder", "sceneOrder", "hiddenDids", "hideSwitches", "splitSwitchKeys",
            "switchSplit", "cardMetrics", "trendSources", "trendCards", "trendCardOrder", "dataBoardHidden",
            "dataBoardAllHomes", "cameraWallAllHomes", "dataBoardRefreshMinutes", "trendPreviewNoticeSeen", "pollIntervalSeconds",
            "backgroundPollIntervalSeconds", "closeToTray", "showTrayQuick", "trayQuickTwoColumn",
        },
        [UserDataCategory.Desktop] = new[]
        {
            "hoverExpand", "doubleClickDesktopToggles", "desktopToggleHotkey",
        },
        [UserDataCategory.Calibration] = new[]
        {
            "lightRanges", "curtainTravel", "cameraPtz", "cameraViewpoints", "cameraLens", "cameraWallMuted", "cameraWallStopped",
            "cameraDualLens", "cameraWallSplit", "cameraMuteOnOpen", "cameraViewScope", "cameraEventAlerts",
            "cameraAlertSound",
            "toastAutoDismiss", "cameraAlertDismiss", "cameraAlertDids", "cameraAlertEventTypes", "cameraAlertPollSeconds",
            "cameraAlertPauseFullscreen", "cameraAlertCardWidth", "voiceReplyMode",
        },
    };

    /// <summary>按键合并的字段（did → 值，或 did → 子对象）。</summary>
    private static readonly HashSet<string> ObjectFields = new(StringComparer.Ordinal)
    {
        "deviceNames", "roomOverrides", "channelNames", "channelRooms", "channelBinds", "lightMarks",
        "switchSplit", "cardMetrics", "trendSources", "trendCards",
        "lightRanges", "curtainTravel", "cameraPtz", "cameraViewpoints", "cameraLens", "cameraWallMuted", "cameraWallStopped",
        "cameraDualLens", "cameraWallSplit",
    };

    /// <summary>对象里每个值是数组的字段：按房间分别做有序合并。</summary>
    private static readonly HashSet<string> ArrayMapFields = new(StringComparer.Ordinal)
    {
        "roomDeviceOrder",
    };

    /// <summary>有序清单字段：导入顺序在前，本机多出来的追加到末尾。</summary>
    private static readonly HashSet<string> OrderedArrayFields = new(StringComparer.Ordinal)
    {
        "roomOrder", "sceneOrder", "trendCardOrder",
    };

    /// <summary>集合字段：取并集。</summary>
    private static readonly HashSet<string> UnionArrayFields = new(StringComparer.Ordinal)
    {
        "hiddenDids",
    };

    private static string AppSettingsPath => Path.Combine(AppPaths.ConfigDir, "app.json");

    private static string DesktopPath => Path.Combine(AppPaths.ConfigDir, "desktop.json");

    private static string IconDir => Path.Combine(AppPaths.Dir, "icons", "custom");

    /// <summary>
    /// 把本机现有的个性化数据打成一个 zip。登录态、匿名统计设备号、本机采样历史不会进包。
    /// 不传 <paramref name="categories"/> 时导出除 WebDAV 设置与登录信息外的全部类别，
    /// 本机导出不会把网盘密码或本机凭证带出去。
    /// </summary>
    /// <returns>包内实际带上的类别。</returns>
    public static IReadOnlyList<UserDataCategory> Export(
        string zipPath, IEnumerable<UserDataCategory>? categories = null, string deviceName = "",
        IReadOnlyCollection<string>? selectedLoginUids = null)
    {
        var selected = categories is null
            ? UserDataCategoryInfo.All.Select(i => i.Category)
                .Where(c => c != UserDataCategory.WebDav && c != UserDataCategory.Login)
                .ToHashSet()
            : new HashSet<UserDataCategory>(categories);
        if (selected.Count == 0) throw new InvalidOperationException("至少选择一个类别");

        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

        if (selected.Any(AppFields.ContainsKey))
            entries[AppEntry] = Utf8(BuildFilteredAppJson(selected).ToJsonString(JsonWrite));
        if (selected.Contains(UserDataCategory.Appearance) || selected.Contains(UserDataCategory.Desktop))
            AddFile(entries, "profile/desktop.json", DesktopPath);
        if (selected.Contains(UserDataCategory.Appearance))
        {
            AddFile(entries, "profile/theme.json", Path.Combine(AppPaths.ConfigDir, "theme.json"));
            AddFile(entries, "profile/iconstyle.json", Path.Combine(AppPaths.ConfigDir, "iconstyle.json"));
        }
        if (selected.Contains(UserDataCategory.Ordering))
            AddFile(entries, "profile/tray-quick.json", Path.Combine(AppPaths.ConfigDir, "tray-quick.json"));
        if (selected.Contains(UserDataCategory.Timers))
        {
            AddFile(entries, "profile/timers.json", Path.Combine(AppPaths.ConfigDir, "timers.json"));
            AddFile(entries, "profile/hotkeys.json", Path.Combine(AppPaths.ConfigDir, "hotkeys.json"));
            AddFile(entries, "profile/weather-city.json", Path.Combine(AppPaths.ConfigDir, "weather-city.json"));
        }
        if (selected.Contains(UserDataCategory.FloorPlan))
        {
            AddFile(entries, FloorPlanEntry, FloorPlanDocument.DefaultPath);
            AddFloorPlans(entries);
        }
        if (selected.Contains(UserDataCategory.Calibration))
        {
            AddFile(entries, "profile/energy-keys.json", Path.Combine(AppPaths.DataDir, "energy-keys.json"));
            AddFile(entries, "profile/energy-scale.json", Path.Combine(AppPaths.DataDir, "energy-scale.json"));
        }
        // 水电燃气：只带账户与手动账单（utilities.json）；登录态 utility-sessions.json 与快照缓存不进包
        if (selected.Contains(UserDataCategory.Utilities))
            AddFile(entries, "profile/utilities.json", Path.Combine(AppPaths.DataDir, "utilities.json"));

        var includeWebDav = selected.Contains(UserDataCategory.WebDav);
        if (includeWebDav && File.Exists(WebDavBackupStore.ConfigPath))
            entries[WebDavEntry] = WebDavBackupStore.BuildPackageJsonBytes();
        LoginPortableResult? loginResult = null;
        if (selected.Contains(UserDataCategory.Login))
        {
            loginResult = UserDataLogin.BuildPortableEntry(
                Path.Combine(AppPaths.DataDir, "auth.json"),
                Path.Combine(AppPaths.DataDir, "accounts.json"),
                selectedLoginUids);
            if (loginResult.Entry is not null) entries[LoginEntry] = loginResult.Entry;
        }

        if (selected.Contains(UserDataCategory.Icons) && Directory.Exists(IconDir))
        {
            foreach (var file in Directory.EnumerateFiles(IconDir))
            {
                var name = Path.GetFileName(file);
                if (name.Length == 0) continue;
                try
                {
                    entries["icons/custom/" + name] = File.ReadAllBytes(file);
                }
                catch
                {
                    // 单个图标读不出来就不带它，不影响其余数据
                }
            }
        }

        // 保存的云台视角带一张压缩示例图，文件名记在 app.json 的 cameraViewpoints 里，图跟着一起搬
        if (selected.Contains(UserDataCategory.Calibration))
        {
            var vpThumbDir = Path.Combine(AppPaths.DataDir, "camera-viewpoints");
            if (Directory.Exists(vpThumbDir))
            {
                foreach (var file in Directory.EnumerateFiles(vpThumbDir))
                {
                    var name = Path.GetFileName(file);
                    if (name.Length == 0) continue;
                    try
                    {
                        entries["camera-viewpoints/" + name] = File.ReadAllBytes(file);
                    }
                    catch
                    {
                        // 单张示例图读不出来就不带它，视角角度还在
                    }
                }
            }
        }

        var included = UserDataCategoryInfo.All
            .Where(i => selected.Contains(i.Category))
            .Where(i => i.Category != UserDataCategory.WebDav || entries.ContainsKey(WebDavEntry))
            .Where(i => i.Category != UserDataCategory.Login || entries.ContainsKey(LoginEntry))
            .ToList();
        var manifest = new UserDataManifest
        {
            SchemaVersion = SchemaVersion,
            AppVersion = typeof(UserDataPackage).Assembly.GetName().Version?.ToString() ?? "",
            Platform = PlatformInfo.IsMacOS ? "macOS" : "Windows",
            Machine = Environment.MachineName,
            DeviceName = deviceName ?? "",
            ExportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Categories = included.Select(i => i.Key).ToList(),
            Accounts = loginResult?.Accounts ?? new List<UserDataManifestAccount>(),
            FileCount = entries.Count + 1,
        };
        entries["manifest.json"] = Utf8(JsonSerializer.Serialize(manifest, JsonWrite));

        var full = Path.GetFullPath(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var stream = File.Create(full);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            entryStream.Write(bytes, 0, bytes.Length);
        }

        return included.Select(i => i.Category).ToList();
    }

    /// <summary>读备份包的清单与可选类别，不改动任何本机文件。</summary>
    public static UserDataPackageInfo Inspect(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        ValidateEntries(archive);
        var manifest = ReadManifest(archive);

        var keys = new HashSet<string>(manifest.Categories, StringComparer.Ordinal);
        var categories = UserDataCategoryInfo.All
            .Where(i => keys.Count == 0
                ? i.Category != UserDataCategory.WebDav && i.Category != UserDataCategory.Login
                : keys.Contains(i.Key))
            .Select(i => i.Category)
            .ToList();

        return new UserDataPackageInfo
        {
            Path = zipPath,
            Manifest = manifest,
            Categories = categories,
        };
    }

    /// <summary>
    /// 按勾选的类别把备份合并进本机数据：同键以包里的为准，本机独有的保留。
    /// 写盘前会先把将被改动的文件复制到 <c>backup\import-时间戳\</c>。
    /// 写完后必须重启应用，否则进程里缓存的旧值会把结果盖回去。
    /// </summary>
    public static UserDataImportResult Import(
        string zipPath, IEnumerable<UserDataCategory> categories,
        IReadOnlyCollection<string>? selectedLoginUids = null)
    {
        var selected = new HashSet<UserDataCategory>(categories);
        if (selected.Count == 0) throw new InvalidOperationException("至少选择一个类别");

        using var archive = ZipFile.OpenRead(zipPath);
        ValidateEntries(archive);
        var manifest = ReadManifest(archive);
        if (manifest.SchemaVersion > SchemaVersion)
            throw new InvalidDataException(
                $"备份来自更新的版本（格式 v{manifest.SchemaVersion}），请先升级应用再导入");

        string? backupDir = null;
        void Backup(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            backupDir ??= Path.Combine(AppPaths.Dir, "backup", $"import-{DateTime.Now:yyyyMMdd-HHmmss}");
            try
            {
                var target = Path.Combine(backupDir, Path.GetRelativePath(AppPaths.Dir, path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(path, target, overwrite: true);
            }
            catch
            {
                // 备份失败不阻挡导入：文件本身还在，只是少一份后悔药
            }
        }

        var files = 0;
        var icons = 0;

        // app.json：按勾选类别挑字段合并，机器绑定字段原地不动
        if (archive.GetEntry(AppEntry) is { } appEntry)
        {
            var local = ReadJsonObject(AppSettingsPath) ?? new JsonObject();
            if (ApplyAppFields(local, ReadObject(appEntry), selected))
            {
                Backup(AppSettingsPath);
                WriteText(AppSettingsPath, local.ToJsonString(JsonWrite));
                files++;
            }
        }

        // desktop.json：外观段归「界面外观」，分区与总开关归「桌面组件布局」
        if (archive.GetEntry(DesktopEntry) is { } desktopEntry)
        {
            var local = ReadJsonObject(DesktopPath) ?? new JsonObject();
            if (ApplyDesktop(local, ReadObject(desktopEntry), selected))
            {
                Backup(DesktopPath);
                WriteText(DesktopPath, local.ToJsonString(JsonWrite));
                files++;
            }
        }

        files += ReplaceIfSelected(archive, selected, UserDataCategory.Appearance,
            "profile/theme.json", Path.Combine(AppPaths.ConfigDir, "theme.json"), Backup);
        files += ReplaceIfSelected(archive, selected, UserDataCategory.Appearance,
            "profile/iconstyle.json", Path.Combine(AppPaths.ConfigDir, "iconstyle.json"), Backup);
        files += ReplaceIfSelected(archive, selected, UserDataCategory.Timers,
            "profile/weather-city.json", Path.Combine(AppPaths.ConfigDir, "weather-city.json"), Backup);
        files += ReplaceIfSelected(archive, selected, UserDataCategory.Utilities,
            "profile/utilities.json", Path.Combine(AppPaths.DataDir, "utilities.json"), Backup);

        // 登录信息：包内是可跨机器的明文凭证，写盘时按本机重新加密，并只保留勾选的账号
        if (selected.Contains(UserDataCategory.Login) &&
            archive.GetEntry(LoginEntry) is { } loginEntry)
        {
            var bytes = ReadBytes(loginEntry);
            if (bytes.Length > 0)
            {
                files += UserDataLogin.ImportPortableEntry(
                    bytes,
                    Path.Combine(AppPaths.DataDir, "auth.json"),
                    Path.Combine(AppPaths.DataDir, "accounts.json"),
                    Backup,
                    selectedLoginUids);
            }
        }

        // WebDAV 设置：包内是明文密码，导入时重新交给 SecretStore 加密落盘
        if (selected.Contains(UserDataCategory.WebDav) &&
            archive.GetEntry(WebDavEntry) is { } webdavEntry)
        {
            var bytes = ReadBytes(webdavEntry);
            if (bytes.Length > 0)
            {
                Backup(WebDavBackupStore.ConfigPath);
                WebDavBackupStore.ImportPackageBytes(bytes);
                files++;
            }
        }

        files += ImportFloorPlans(archive, selected, Backup);

        files += MergeIfSelected(archive, selected, UserDataCategory.Ordering,
            "profile/tray-quick.json", Path.Combine(AppPaths.ConfigDir, "tray-quick.json"), MergeTrayQuick, Backup);
        files += MergeIfSelected(archive, selected, UserDataCategory.Timers,
            "profile/timers.json", Path.Combine(AppPaths.ConfigDir, "timers.json"), MergeTimers, Backup);
        files += MergeIfSelected(archive, selected, UserDataCategory.Timers,
            "profile/hotkeys.json", Path.Combine(AppPaths.ConfigDir, "hotkeys.json"), MergeHotkeys, Backup);
        files += MergeIfSelected(archive, selected, UserDataCategory.Calibration,
            "profile/energy-keys.json", Path.Combine(AppPaths.DataDir, "energy-keys.json"),
            (local, incoming) =>
            {
                UserDataMerge.MergeObject(local, incoming);
                return true;
            }, Backup);
        files += MergeIfSelected(archive, selected, UserDataCategory.Calibration,
            "profile/energy-scale.json", Path.Combine(AppPaths.DataDir, "energy-scale.json"), MergeEnergyScale, Backup);
        files += ImportCameraViewpointThumbs(archive, selected, Backup);

        if (selected.Contains(UserDataCategory.Icons))
            icons = ImportIcons(archive, Backup, ref files);

        return new UserDataImportResult
        {
            FileCount = files,
            IconCount = icons,
            BackupDir = backupDir ?? "",
        };
    }

    /// <summary>app.json 只导出可以跨机搬的字段，路径、开机启动、GPU、缩放这些机器绑定值不进包。</summary>
    private static JsonObject BuildFilteredAppJson(HashSet<UserDataCategory> selected)
    {
        var source = ReadJsonObject(AppSettingsPath) ?? new JsonObject();
        var result = new JsonObject();
        foreach (var (category, fields) in AppFields)
        {
            if (!selected.Contains(category)) continue;
            foreach (var field in fields)
            {
                if (source.TryGetPropertyValue(field, out var value) && value is not null)
                    result[field] = value.DeepClone();
            }
        }
        return result;
    }

    private static bool ApplyAppFields(JsonObject local, JsonObject incoming, HashSet<UserDataCategory> selected)
    {
        var changed = false;
        foreach (var (category, fields) in AppFields)
        {
            if (!selected.Contains(category)) continue;
            foreach (var field in fields)
            {
                if (!incoming.TryGetPropertyValue(field, out var value) || value is null) continue;
                ApplyField(local, field, value);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// 按字段形状选合并方式。注意：往已有对象里合并时只改内容、不重新赋值——
    /// JsonNode 一个节点只能有一个父节点，把还在树上的节点再赋回去会直接抛异常。
    /// </summary>
    private static void ApplyField(JsonObject local, string field, JsonNode incoming)
    {
        var localValue = local[field];

        if (ObjectFields.Contains(field))
        {
            if (localValue is JsonObject localObject && incoming is JsonObject incomingObject)
            {
                UserDataMerge.MergeObject(localObject, incomingObject);
                return;
            }
        }
        else if (ArrayMapFields.Contains(field))
        {
            if (localValue is JsonObject localMap && incoming is JsonObject incomingMap)
            {
                UserDataMerge.MergeArrayMap(localMap, incomingMap);
                return;
            }
        }
        else if (OrderedArrayFields.Contains(field))
        {
            local[field] = localValue is JsonArray localArray && incoming is JsonArray incomingArray
                ? UserDataMerge.MergeOrdered(localArray, incomingArray)
                : incoming.DeepClone();
            return;
        }
        else if (UnionArrayFields.Contains(field))
        {
            local[field] = localValue is JsonArray localArray && incoming is JsonArray incomingArray
                ? UserDataMerge.MergeUnion(localArray, incomingArray)
                : incoming.DeepClone();
            return;
        }

        local[field] = incoming.DeepClone();
    }

    private static bool ApplyDesktop(JsonObject local, JsonObject incoming, HashSet<UserDataCategory> selected)
    {
        var changed = false;

        if (selected.Contains(UserDataCategory.Appearance) &&
            incoming.TryGetPropertyValue("Appearance", out var appearance) && appearance is not null)
        {
            local["Appearance"] = appearance.DeepClone();
            changed = true;
        }

        if (!selected.Contains(UserDataCategory.Desktop)) return changed;

        if (incoming.TryGetPropertyValue("Groups", out var groups) && groups is JsonArray incomingGroups)
        {
            var localGroups = local["Groups"] as JsonArray ?? new JsonArray();
            // 换机后原机器的屏已经不在：清掉家屏签名，让组件按当前屏幕重新落位
            local["Groups"] = UserDataMerge.MergeById(localGroups, incomingGroups, "Id",
                obj => obj["ScreenSig"] = "");
            changed = true;
        }

        foreach (var key in new[]
                 {
                     "Enabled", "MediaHidden", "AcHidden", "CameraHidden", "LightsHidden",
                     "MediaSpot", "AcSpot", "CameraSpot", "LightsSpot",
                 })
        {
            if (!incoming.TryGetPropertyValue(key, out var value) || value is null) continue;
            local[key] = value.DeepClone();
            changed = true;
        }

        return changed;
    }

    private static bool MergeTrayQuick(JsonObject local, JsonObject incoming)
    {
        foreach (var key in new[] { "devices", "scenes" })
        {
            if (!incoming.TryGetPropertyValue(key, out var value) || value is not JsonArray incomingArray) continue;
            local[key] = local[key] is JsonArray localArray
                ? UserDataMerge.MergeOrdered(localArray, incomingArray)
                : incomingArray.DeepClone();
        }

        // 分组清单按 id 合并：包里的分组顺序与名字优先，本机独有的分组追加在后面
        if (incoming.TryGetPropertyValue("groups", out var incomingGroups) && incomingGroups is JsonArray incomingGroupArray)
        {
            var localGroups = local["groups"] as JsonArray ?? new JsonArray();
            local["groups"] = UserDataMerge.MergeById(localGroups, incomingGroupArray, "id");
        }

        // 归属表按项合并：同名项以包里的分组为准，本机独有的项保留
        foreach (var key in new[] { "deviceGroups", "sceneGroups" })
        {
            if (!incoming.TryGetPropertyValue(key, out var value) || value is not JsonObject incomingMap) continue;
            var localMap = local[key] as JsonObject ?? new JsonObject();
            foreach (var (itemKey, groupId) in incomingMap)
            {
                if (groupId is null) continue;
                localMap[itemKey] = groupId.DeepClone();
            }
            local[key] = localMap;
        }

        return true;
    }

    private static bool MergeTimers(JsonObject local, JsonObject incoming)
    {
        if (!incoming.TryGetPropertyValue("items", out var incomingItems) || incomingItems is not JsonArray array)
            return false;
        var localItems = local["items"] as JsonArray ?? new JsonArray();
        local["items"] = UserDataMerge.MergeById(localItems, array, "id");
        return true;
    }

    private static bool MergeHotkeys(JsonObject local, JsonObject incoming)
    {
        var changed = false;
        if (incoming.TryGetPropertyValue("items", out var incomingItems) && incomingItems is JsonArray array)
        {
            var localItems = local["items"] as JsonArray ?? new JsonArray();
            local["items"] = UserDataMerge.MergeById(localItems, array, "id");
            changed = true;
        }
        if (incoming.TryGetPropertyValue("enabled", out var enabled) && enabled is not null)
        {
            local["enabled"] = enabled.DeepClone();
            changed = true;
        }
        return changed;
    }

    private static bool MergeEnergyScale(JsonObject local, JsonObject incoming)
    {
        // 版本号固定用本机当前的格式（3）：包里带的可能是只有用电的旧格式，
        // 跟着写回去会让整套倍率被当成无效丢弃；水 / 气 / 网速三张表按需补。
        local["Version"] = 3;
        foreach (var key in new[] { "Scales", "Water", "Gas", "Network" })
        {
            if (!incoming.TryGetPropertyValue(key, out var section) || section is not JsonObject incomingTable)
                continue;

            if (local[key] is JsonObject localTable)
            {
                UserDataMerge.MergeObject(localTable, incomingTable);
            }
            else
            {
                local[key] = incomingTable.DeepClone();
            }
        }
        return true;
    }

    private static int ReplaceIfSelected(ZipArchive archive, HashSet<UserDataCategory> selected,
        UserDataCategory category, string entryName, string targetPath, Action<string> backup)
    {
        if (!selected.Contains(category)) return 0;
        if (archive.GetEntry(entryName) is not { } entry) return 0;
        var bytes = ReadBytes(entry);
        if (bytes.Length == 0) return 0;

        backup(targetPath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tmp = targetPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, targetPath, true);
        return 1;
    }

    private static int MergeIfSelected(ZipArchive archive, HashSet<UserDataCategory> selected,
        UserDataCategory category, string entryName, string targetPath,
        Func<JsonObject, JsonObject, bool> merge, Action<string> backup)
    {
        if (!selected.Contains(category)) return 0;
        if (archive.GetEntry(entryName) is not { } entry) return 0;

        var incoming = ReadObject(entry);
        var local = ReadJsonObject(targetPath) ?? new JsonObject();
        if (!merge(local, incoming)) return 0;

        backup(targetPath);
        WriteText(targetPath, local.ToJsonString(JsonWrite));
        return 1;
    }

    /// <summary>
    /// 户型：默认户型整体替换，方案目录里的同名方案以包里的为准，本机独有的方案保留。
    /// 方案里的描图底图记的是本机绝对路径，换机后多半已经不在，编辑器会按「没有底图」打开。
    /// </summary>
    private static int ImportFloorPlans(ZipArchive archive, HashSet<UserDataCategory> selected, Action<string> backup)
    {
        if (!selected.Contains(UserDataCategory.FloorPlan)) return 0;

        var written = 0;
        foreach (var entry in archive.Entries)
        {
            var target = FloorPlanTarget(entry.FullName);
            if (target is null || entry.Length <= 0) continue;

            var bytes = ReadBytes(entry);
            if (bytes.Length == 0) continue;

            backup(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var tmp = target + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, target, true);
            written++;
        }
        return written;
    }

    /// <summary>包内条目名 → 本机户型文件路径；不是户型条目时返回 null。</summary>
    private static string? FloorPlanTarget(string entryName)
    {
        if (entryName == FloorPlanEntry) return FloorPlanDocument.DefaultPath;
        if (!entryName.StartsWith(FloorPlanPlansPrefix, StringComparison.Ordinal)) return null;

        var name = entryName[FloorPlanPlansPrefix.Length..];
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\')) return null;
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Combine(FloorPlanDocument.PlansDir, name);
    }

    /// <summary>保存的视角示例图：按文件名写到本机 camera-viewpoints 目录，同名覆盖。</summary>
    private static int ImportCameraViewpointThumbs(ZipArchive archive, HashSet<UserDataCategory> selected, Action<string> backup)
    {
        if (!selected.Contains(UserDataCategory.Calibration)) return 0;

        const string prefix = "camera-viewpoints/";
        var dir = Path.Combine(AppPaths.DataDir, "camera-viewpoints");
        var written = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var name = entry.FullName[prefix.Length..];
            if (name.Length == 0 || name.Contains('/') || name.Contains('\\')) continue;
            if (entry.Length <= 0 || entry.Length > MaxEntryBytes) continue;

            var target = Path.Combine(dir, name);
            try
            {
                backup(target);
                Directory.CreateDirectory(dir);
                var tmp = target + ".tmp";
                entry.ExtractToFile(tmp, overwrite: true);
                File.Move(tmp, target, true);
                written++;
            }
            catch
            {
                // 单张示例图写不进去就跳过，不影响角度数据导入
            }
        }
        return written;
    }

    /// <summary>自定义图标：manifest 按「作用域:key」合并，图片按文件名复制（同名即同内容）。</summary>
    private static int ImportIcons(ZipArchive archive, Action<string> backup, ref int files)
    {
        if (archive.GetEntry("icons/custom/manifest.json") is not { } manifestEntry) return 0;

        var incoming = ReadObject(manifestEntry);
        var manifestPath = Path.Combine(IconDir, "manifest.json");
        var local = ReadJsonObject(manifestPath) ?? new JsonObject();
        UserDataMerge.MergeObject(local, incoming);

        var copied = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith("icons/custom/", StringComparison.Ordinal)) continue;
            var name = entry.FullName["icons/custom/".Length..];
            if (name.Length == 0 || name is "manifest.json") continue;
            if (name.Contains('/') || name.Contains('\\')) continue;
            if (entry.Length <= 0 || entry.Length > MaxEntryBytes) continue;

            var target = Path.Combine(IconDir, name);
            if (File.Exists(target)) continue;

            try
            {
                Directory.CreateDirectory(IconDir);
                entry.ExtractToFile(target, overwrite: false);
                copied++;
            }
            catch
            {
                // 单个图标写不进去就跳过，manifest 里那条记录下次还能再补
            }
        }

        backup(manifestPath);
        WriteText(manifestPath, local.ToJsonString(JsonWrite));
        files++;
        return copied;
    }

    private static UserDataManifest ReadManifest(ZipArchive archive)
    {
        var entry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("这不是本应用导出的备份（缺少 manifest.json）");
        try
        {
            return JsonSerializer.Deserialize<UserDataManifest>(ReadText(entry), JsonRead)
                ?? throw new InvalidDataException("备份说明文件是空的");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("备份说明文件损坏：" + ex.Message);
        }
    }

    /// <summary>挡住被改造过的包：只认相对路径，不允许跳出数据目录。</summary>
    private static void ValidateEntries(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.Length == 0) continue;
            if (name.Contains("..", StringComparison.Ordinal) ||
                name.StartsWith('/') || name.StartsWith('\\') || name.Contains(':'))
                throw new InvalidDataException("备份文件里含有非法路径：" + name);
            if (entry.Length > MaxEntryBytes)
                throw new InvalidDataException("备份文件里有异常大的条目：" + name);
        }
    }

    private static void AddFile(SortedDictionary<string, byte[]> entries, string entryName, string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            entries[entryName] = File.ReadAllBytes(path);
        }
        catch
        {
            // 单个文件读不出来就不带它
        }
    }

    /// <summary>方案目录里的多套户型：一个方案一个 json，文件名就是方案名。</summary>
    private static void AddFloorPlans(SortedDictionary<string, byte[]> entries)
    {
        try
        {
            if (!Directory.Exists(FloorPlanDocument.PlansDir)) return;
            foreach (var file in Directory.EnumerateFiles(FloorPlanDocument.PlansDir, "*.json"))
            {
                var name = Path.GetFileName(file);
                if (name.Length == 0) continue;
                try
                {
                    entries[FloorPlanPlansPrefix + name] = File.ReadAllBytes(file);
                }
                catch
                {
                    // 单个方案读不出来就不带它，其余方案照常进包
                }
            }
        }
        catch
        {
            // 目录读不了就当没有方案
        }
    }

    private static JsonObject? ReadJsonObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            // 文件损坏或不是对象：按空对象处理，导入不会因此中断
            return null;
        }
    }

    private static JsonObject ReadObject(ZipArchiveEntry entry)
    {
        var text = ReadText(entry);
        return JsonNode.Parse(text) as JsonObject
               ?? throw new InvalidDataException($"备份里的 {entry.FullName} 不是有效数据");
    }

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] ReadBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void WriteText(string path, string text) => JsonFile.WriteAllText(path, text);

    private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);
}
