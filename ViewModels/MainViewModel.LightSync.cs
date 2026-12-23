// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 和米家「灯光聚合（标为灯）」及单键名称 / 图标做双向同步：
/// - 拉：灯光聚合已纳入的设备 / 多键 .sN 子键 → 本机「灯具归类」标注；米家设的内置图标 → 本机显示；
/// - 推：本机改标注 → /smh/set_module_devices；改单键名 → /device/rename；选内置图标 → /v2/device/set_sub_class。
/// </summary>
public partial class MainViewModel
{
    private string _lightSyncHomeId = "";
    private DateTime _lightSyncAtUtc = DateTime.MinValue;
    private bool _lightSyncRunning;

    /// <summary>当前家庭的「标为灯」状态想跟米家对一次（打开详情时顺手调，有节流）。</summary>
    private void QueueLightSyncFromCloud(bool force = false)
    {
        if (_client is not { } client || SelectedHome is not { } selected) return;
        if (client.FindHome(selected.Id) is not { } home) return;
        _ = SyncLightStateWithMijiaAsync(home, _loadGeneration, force);
    }

    private async Task SyncLightStateWithMijiaAsync(MijiaHome home, int generation, bool force = false)
    {
        if (_client is not { } client) return;
        if (!force && string.Equals(_lightSyncHomeId, home.Id, StringComparison.Ordinal) &&
            DateTime.UtcNow - _lightSyncAtUtc < TimeSpan.FromSeconds(15)) return;
        if (_lightSyncRunning) return;
        _lightSyncRunning = true;
        try
        {
            var state = await client.GetLightModuleStateAsync(home).ConfigureAwait(false);
            if (state is null || generation != _loadGeneration) return;

            var firstSync = !AppSettingsStore.LightMarksSyncedWithMijia;
            var migrationAdds = new List<string>();
            var changed = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _loadGeneration) return;
                changed = ApplyLightModuleStateOnUi(state, firstSync, migrationAdds);
            });
            _lightSyncHomeId = home.Id;
            _lightSyncAtUtc = DateTime.UtcNow;

            var migrated = migrationAdds.Count == 0;
            if (migrationAdds.Count > 0)
            {
                migrated = await client.SetLightModuleDevicesAsync(home, migrationAdds, Array.Empty<string>())
                    .ConfigureAwait(false);
                if (!migrated) Log("同步本机「标为灯」到米家失败，下次刷新会再试");
            }
            if (firstSync && migrated) AppSettingsStore.SetLightMarksSyncedWithMijia(true);

            // 图标跟随米家：把米家给设备 / 单键选的内置图标放进本机图标位，显示与米家一致
            await SyncMijiaIconsFromCloudAsync(generation).ConfigureAwait(false);

            if (changed && generation == _loadGeneration)
                Log("已按米家「标为灯」刷新灯具归类");
        }
        catch (Exception ex)
        {
            Log($"同步米家标为灯失败：{ex.Message}");
        }
        finally
        {
            _lightSyncRunning = false;
        }
    }

    /// <summary>把米家灯光聚合状态落成本机标注；返回是否有设备标注发生变化（需刷新界面）。</summary>
    private bool ApplyLightModuleStateOnUi(LightModuleState state, bool firstSync, List<string> migrationAdds)
    {
        var updates = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var d in _allDevices)
        {
            if (d.IsSplitChild || d.IsChannelCard || d.IsGroup || string.IsNullOrEmpty(d.Did)) continue;
            if ((d.IsLight || d.IconKey == "light")) continue;
            if (!TryCloudLightMarksForDevice(d, state, out var cloudMarks)) continue;

            if (firstSync)
            {
                // 首次接入：本机以前手标的灯并进米家，避免升级后被清掉
                var current = AppSettingsStore.GetLightMarks(d.Did);
                var merged = MergeLocalMarksIntoCloud(d, cloudMarks, current, out var adds);
                migrationAdds.AddRange(adds);
                updates[d.Did] = merged;
            }
            else
            {
                updates[d.Did] = cloudMarks;
            }
        }

        var changed = false;
        foreach (var (did, marks) in updates)
        {
            if (AppSettingsStore.GetLightMarks(did).SequenceEqual(marks)) continue;
            AppSettingsStore.SetLightMarks(did, marks);
            changed = true;
        }
        if (!changed) return false;

        RebuildVisibleDevices();
        UpdateStats();
        RebuildHomeGroups();
        ApplyFilter();
        LightMarksChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 从米家状态反推一台设备在本机的标注（返回 false = 米家不管理这台设备，不改它）：
    /// - 多键开关：removable 只给父 did；某一路在 alter 里 = 没标，不在 alter 里 = 已标；
    /// - 单键 / 插座 / 通断器：整机 did 在 removable = 已标。
    /// </summary>
    private static bool TryCloudLightMarksForDevice(MijiaDevice d, LightModuleState state, out int[] marks)
    {
        marks = Array.Empty<int>();
        var did = d.Did;
        if (d.Channels.Count > 1)
        {
            var markable = d.Channels.Where(c => !c.IsWirelessKey).ToList();
            if (markable.Count == 0) return false;
            var parentInRemovable = state.Removable.Contains(did);
            var known = parentInRemovable || markable.Any(c =>
            {
                var childDid = $"{did}.s{c.Siid}";
                return state.Alter.Contains(childDid) || state.Removable.Contains(childDid);
            });
            if (!known) return false;

            var list = new List<int>();
            foreach (var c in markable)
            {
                var childDid = $"{did}.s{c.Siid}";
                var marked = state.Removable.Contains(childDid) ||
                             (!state.Alter.Contains(childDid) && parentInRemovable);
                if (marked) list.Add(c.Siid);
            }
            marks = list.ToArray();
            return true;
        }

        if (d.Channels.Count == 1)
        {
            var childDid = $"{did}.s{d.Channels[0].Siid}";
            var known = state.Removable.Contains(did) || state.Alter.Contains(did) ||
                        state.Removable.Contains(childDid) || state.Alter.Contains(childDid);
            if (!known) return false;
            var marked = state.Removable.Contains(did) || state.Removable.Contains(childDid);
            marks = marked ? new[] { 0 } : Array.Empty<int>();
            return true;
        }

        if (!state.Removable.Contains(did) && !state.Alter.Contains(did)) return false;
        marks = state.Removable.Contains(did) ? new[] { 0 } : Array.Empty<int>();
        return true;
    }

    /// <summary>首次接入：本机已有标注并入米家云端标注，并返回需要推给米家的 add did 列表。</summary>
    private static int[] MergeLocalMarksIntoCloud(MijiaDevice d, int[] cloudMarks, IReadOnlyList<int> localMarks, out List<string> adds)
    {
        adds = new List<string>();
        if (localMarks.Count == 0) return cloudMarks;

        if (d.Channels.Count > 1)
        {
            var markable = d.Channels.Where(c => !c.IsWirelessKey).Select(c => c.Siid).ToList();
            var want = new HashSet<int>(cloudMarks);
            foreach (var m in localMarks)
            {
                if (m == 0)
                {
                    foreach (var siid in markable) want.Add(siid);
                }
                else if (markable.Contains(m))
                {
                    want.Add(m);
                }
            }
            foreach (var siid in want)
                if (!cloudMarks.Contains(siid))
                    adds.Add($"{d.Did}.s{siid}");
            return want.OrderBy(x => x).ToArray();
        }

        if (cloudMarks.Length == 0)
        {
            adds.Add(d.Did);
            return new[] { 0 };
        }
        return cloudMarks;
    }

    /// <summary>把本机标注 diff 成米家 did 列表推给 /smh/set_module_devices。</summary>
    private void QueueLightMarksPush(MijiaDevice device, IReadOnlyList<int> previousMarks)
    {
        // 第三方设备没有米家云端档案，灯具标注只存本机
        if (device.IsThirdParty) return;
        if (_client is not { } client || SelectedHome is not { } selected) return;
        if (client.FindHome(selected.Id) is not { } home) return;

        var current = AppSettingsStore.GetLightMarks(device.Did);
        if (previousMarks.SequenceEqual(current)) return;

        var before = LightModuleDidsFor(device, previousMarks);
        var after = LightModuleDidsFor(device, current);
        var add = after.Where(x => !before.Contains(x)).ToList();
        var del = before.Where(x => !after.Contains(x)).ToList();
        if (add.Count == 0 && del.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await client.SetLightModuleDevicesAsync(home, add, del).ConfigureAwait(false);
                if (!ok) Log($"同步「{device.Name}」的灯具标注到米家失败");
            }
            catch (Exception ex)
            {
                Log($"同步「{device.Name}」的灯具标注到米家失败：{ex.Message}");
            }
        });
    }

    private static HashSet<string> LightModuleDidsFor(MijiaDevice device, IReadOnlyList<int> marks)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (device.Channels.Count > 1)
        {
            var markable = device.Channels.Where(c => !c.IsWirelessKey).ToList();
            if (marks.Contains(0))
            {
                foreach (var c in markable) set.Add($"{device.Did}.s{c.Siid}");
            }
            else
            {
                foreach (var siid in marks)
                    if (markable.Any(c => c.Siid == siid))
                        set.Add($"{device.Did}.s{siid}");
            }
        }
        else if (marks.Count > 0)
        {
            set.Add(device.Did);
        }
        return set;
    }

    /// <summary>单键 / 多键子键改名写回米家（/device/rename）。</summary>
    private void QueueChannelRenameToMijia(string parentDid, int siid, string deviceName, string newName)
    {
        if (string.IsNullOrEmpty(parentDid) || siid <= 0 || string.IsNullOrWhiteSpace(newName)) return;
        if (_client is not { } client || SelectedHome is not { } selected) return;
        if (client.FindHome(selected.Id) is not { } home) return;

        var parent = _allDevices.FirstOrDefault(d =>
            !d.IsChannelCard && !d.IsSplitChild && string.Equals(d.Did, parentDid, StringComparison.Ordinal));
        var multi = parent is { Channels.Count: > 1 };
        var mijiaDid = multi ? $"{parentDid}.s{siid}" : parentDid;

        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await client.RenameDeviceAsync(mijiaDid, newName).ConfigureAwait(false);
                if (!ok) Log($"{deviceName} · 按键名称同步到米家失败");
            }
            catch (Exception ex)
            {
                Log($"{deviceName} · 按键名称同步到米家失败：{ex.Message}");
            }
        });
    }

    /// <summary>单键开关 / 整机改名写回米家（/device/rename）。</summary>
    private void QueueDeviceRenameToMijia(MijiaDevice device, string newName, string? localOverrideKey)
    {
        // 第三方设备没有米家云端档案，改名只存本机
        if (device.IsThirdParty) return;
        if (string.IsNullOrEmpty(device.Did) || string.IsNullOrWhiteSpace(newName)) return;
        if (_client is not { } client || SelectedHome is not { } selected) return;
        if (client.FindHome(selected.Id) is not { } home) return;

        var did = string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
        var deviceName = device.Name;
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await client.RenameDeviceAsync(did, newName).ConfigureAwait(false);
                if (!ok)
                {
                    Log($"「{deviceName}」改名同步到米家失败");
                    return;
                }
                if (!string.IsNullOrEmpty(localOverrideKey))
                {
                    // 写进米家后不再留本机覆盖，之后米家改名也能直接同步过来
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (AppSettingsStore.TryGetDeviceName(localOverrideKey, out var stored) &&
                            string.Equals(stored, newName, StringComparison.Ordinal))
                            AppSettingsStore.ClearDeviceName(localOverrideKey);
                    });
                }
            }
            catch (Exception ex)
            {
                Log($"「{deviceName}」改名同步到米家失败：{ex.Message}");
            }
        });
    }

    /// <summary>把米家设备 / 子键的内置图标（subclass_id）同步到本机图标位。</summary>
    private async Task SyncMijiaIconsFromCloudAsync(int generation)
    {
        var targets = new Dictionary<(string Scope, string Key), uint>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _loadGeneration) return;
            foreach (var d in _allDevices)
            {
                if (string.IsNullOrEmpty(d.Did) || d.IsGroup) continue;
                if (d.IsSplitChild)
                {
                    if (d.ChannelSiid > 0 && uint.TryParse(d.SubclassId, out var childId) && childId > 0)
                        targets[(CustomIconStore.ChannelScope, $"{d.TargetDid}:{d.ChannelSiid}")] = childId;
                    continue;
                }
                if (d.IsChannelCard) continue;
                if (!uint.TryParse(d.SubclassId, out var id) || id == 0) continue;
                if (d.Channels.Count == 1)
                    targets[(CustomIconStore.ChannelScope, $"{d.Did}:{d.Channels[0].Siid}")] = id;
                else if (d.Channels.Count == 0)
                    targets[(CustomIconStore.DeviceScope, d.Did)] = id;
                else
                    targets[(CustomIconStore.DeviceScope, d.Did)] = id;
            }
        });
        if (generation != _loadGeneration) return;

        foreach (var ((scope, key), id) in targets)
        {
            try
            {
                var existing = CustomIconStore.Get(scope, key);
                var idText = id.ToString(CultureInfo.InvariantCulture);
                if (existing?.BuiltinId == idText) continue;
                // 用户自己贴的 SVG / PNG 不动；只跟随米家的内置图标（以及覆盖旧的米家图标）
                if (existing is not null && string.IsNullOrEmpty(existing.BuiltinId)) continue;

                var icon = await BuiltinIconCatalog.GetByIdAsync(id).ConfigureAwait(false);
                if (icon is null || generation != _loadGeneration) continue;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (generation != _loadGeneration) return;
                    var current = CustomIconStore.Get(scope, key);
                    if (current?.BuiltinId == idText) return;
                    if (current is not null && string.IsNullOrEmpty(current.BuiltinId)) return;
                    CustomIconStore.SetPng(scope, key, $"mijia-{idText}.png", icon.Bytes, out _, builtinId: idText);
                });
            }
            catch
            {
                // 图标同步失败只影响这一枚图，不影响标注与本机图标
            }
        }
    }

    /// <summary>本机换了设备 / 按键图标后写回米家（只同步米家内置图标；自选图片写不进去）。</summary>
    private void SyncIconToMijia(string scope, string key)
    {
        if (_client is not { } client || SelectedHome is not { } selected) return;
        if (client.FindHome(selected.Id) is not { } home) return;

        MijiaDevice? device = null;
        var siid = 0;
        if (scope == CustomIconStore.DeviceScope)
        {
            device = _allDevices.FirstOrDefault(d =>
                !d.IsSplitChild && !d.IsChannelCard && d.Did == key);
        }
        else if (scope == CustomIconStore.ChannelScope)
        {
            var idx = key.LastIndexOf(':');
            if (idx <= 0 || !int.TryParse(key[(idx + 1)..], out siid) || siid <= 0) return;
            var parentDid = key[..idx];
            device = _allDevices.FirstOrDefault(d =>
                !d.IsSplitChild && !d.IsChannelCard && d.Did == parentDid);
        }
        else
        {
            return;
        }
        if (device is null || string.IsNullOrEmpty(device.Did)) return;

        var multi = device.Channels.Count > 1;
        var mijiaDid = scope == CustomIconStore.ChannelScope && multi ? $"{device.Did}.s{siid}" : device.Did;

        var icon = CustomIconStore.Get(scope, key);
        uint? wantId = uint.TryParse(icon?.BuiltinId, out var parsed) && parsed > 0 ? parsed : null;
        if (icon is not null && wantId is null) return; // 自选的 SVG / PNG 传不到米家

        string? known;
        if (scope == CustomIconStore.ChannelScope && multi)
            known = _allDevices.FirstOrDefault(d => d.Did == $"{device.Did}.s{siid}")?.SubclassId;
        else
            known = device.SubclassId;

        if (wantId is uint wid)
        {
            if (string.Equals(known, wid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return;
        }
        else if (string.IsNullOrEmpty(known))
        {
            return;
        }

        var deviceName = device.Name;
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await client.SetDeviceIconAsync(mijiaDid, wantId).ConfigureAwait(false);
                if (!ok)
                {
                    Log($"「{deviceName}」的图标同步到米家失败");
                    return;
                }
                var text = wantId?.ToString(CultureInfo.InvariantCulture) ?? "";
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var target = _allDevices.FirstOrDefault(d => d.Did == mijiaDid);
                    if (target != null) target.SubclassId = text;
                });
            }
            catch (Exception ex)
            {
                Log($"「{deviceName}」的图标同步到米家失败：{ex.Message}");
            }
        });
    }
}

