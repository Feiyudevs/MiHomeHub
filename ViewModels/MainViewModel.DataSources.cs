// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 数据看板的数据源设备。
///
/// 默认只认当前家庭的设备；在「数据看板」编辑弹窗里打开「所有家庭的数据源」后，
/// 额外把其他家庭的设备拉进来（只做卡片取数，不进首页设备列表），
/// 每张卡的来源下拉因此能选到别的家的设备，卡片照常放到首页和桌面组件。
/// </summary>
public partial class MainViewModel
{
    /// <summary>其他家庭的数据源设备：开关打开后才有内容，与当前家庭按 did 去重。</summary>
    private List<MijiaDevice> _extraSourceDevices = new();

    /// <summary>这批额外设备是按哪个家庭算出来的：换家庭后要重拉，避免和当前家庭的设备重复。</summary>
    private string _extraSourcesHomeId = "";

    /// <summary>「所有家庭的数据源」：打开后看板的来源下拉可以选到其他家庭的设备。</summary>
    [ObservableProperty] private bool _dataBoardAllHomes = AppSettingsStore.DataBoardAllHomes;

    /// <summary>
    /// 「监控大屏显示所有家庭」：打开后大屏把其他家庭的摄像头也铺出来，每路带家庭标签。
    /// 和其他家庭数据源共用一份设备池：任一开关打开就补拉，两个都关掉才收起。
    /// </summary>
    [ObservableProperty] private bool _cameraWallAllHomes = AppSettingsStore.CameraWallAllHomes;

    /// <summary>正在拉其他家庭的设备：界面据此给一句加载提示。</summary>
    [ObservableProperty] private bool _isLoadingAllHomesSources;

    /// <summary>其他家庭设备池变动（拉到 / 收起）：监控大屏据此重新对齐宫格。</summary>
    public event Action? AllHomesSourcesChanged;

    private void RaiseAllHomesSourcesChanged() => AllHomesSourcesChanged?.Invoke();

    /// <summary>看板取数用的设备：当前家庭，加上「所有家庭的数据源」打开时加载进来的其他家庭设备。</summary>
    private IEnumerable<MijiaDevice> TrendDevices =>
        !DataBoardAllHomes || _extraSourceDevices.Count == 0
            ? _allDevices
            : _allDevices.Concat(_extraSourceDevices);

    /// <summary>两个开关任一打开就需要这份其他家庭设备池。</summary>
    private bool NeedAllHomesSources => DataBoardAllHomes || CameraWallAllHomes;

    /// <summary>
    /// 监控相关的设备池：当前家庭，加上开着「监控显示所有家庭」时拉进来的其他家庭设备。
    /// 桌面监控卡、回看换台、告警与 AI 抓拍都用这一份，跨家庭口径保持一致。
    /// </summary>
    private IEnumerable<MijiaDevice> CameraSwitchPool
        => CameraWallAllHomes && _extraSourceDevices.Count > 0
            ? _allDevices.Concat(_extraSourceDevices)
            : _allDevices;

    /// <summary>
    /// 监控候选里的那行弱色标注：本家庭只写房间，其他家庭在打开「监控显示所有家庭」时补上家庭名，
    /// 一眼分出哪台是哪个家的。
    /// </summary>
    public string? CameraPickMeta(MijiaDevice camera)
    {
        var room = string.IsNullOrWhiteSpace(camera.RoomName) || camera.RoomName == "未分配房间"
            ? ""
            : camera.RoomName.Trim();
        if (!CameraWallAllHomes || IsHomeDevice(camera))
            return room.Length == 0 ? null : room;
        var home = HomeLabelOf(camera);
        return room.Length == 0 ? home : $"{home} · {room}";
    }

    /// <summary>这台设备是不是当前家庭列表里的（用来区分额外加载的数据源，界面据此补家庭名）。</summary>
    private bool IsHomeDevice(MijiaDevice d) => _allDevices.Contains(d);

    partial void OnDataBoardAllHomesChanged(bool value)
    {
        AppSettingsStore.SetDataBoardAllHomes(value);
        if (!value)
        {
            // 看板不再用额外设备，但监控大屏还开着就照旧留着这份池子
            if (!CameraWallAllHomes)
            {
                _extraSourceDevices.Clear();
                _extraSourcesHomeId = "";
                RaiseAllHomesSourcesChanged();
            }
            // 卡片来源里指向它们的会在下一次同步时退回本家庭设备
            RefreshTrendCards();
            return;
        }

        _ = LoadAllHomesSourceDevicesAsync();
    }

    partial void OnCameraWallAllHomesChanged(bool value)
    {
        AppSettingsStore.SetCameraWallAllHomes(value);
        if (!value)
        {
            // 大屏关掉但看板还用着：池子留着，只让大屏重铺回本家庭
            if (!DataBoardAllHomes)
            {
                _extraSourceDevices.Clear();
                _extraSourcesHomeId = "";
            }
            RaiseAllHomesSourcesChanged();
            RefreshDesktopCameras();
            return;
        }

        RaiseAllHomesSourcesChanged();
        RefreshDesktopCameras();
        _ = LoadAllHomesSourceDevicesAsync();
    }

    /// <summary>
    /// 启动、换家庭、刷新设备后确认一次：开关开着、又还没按当前家庭拉过，就补拉。
    /// 已经在手上的不重复请求。
    /// </summary>
    private void EnsureAllHomesSourcesLoaded()
    {
        if (!NeedAllHomesSources || !IsLoggedIn || IsLoadingAllHomesSources) return;
        var homeId = SelectedHome?.Id ?? "";
        if (_extraSourcesHomeId.Length > 0 && _extraSourcesHomeId == homeId) return;
        _ = LoadAllHomesSourceDevicesAsync();
    }

    /// <summary>换家庭时丢掉上一家的额外设备：新家的设备已经在主列表里，留着会重复计数。</summary>
    private void ResetExtraSourcesForHome(string homeId)
    {
        if (_extraSourceDevices.Count == 0 || _extraSourcesHomeId == homeId) return;
        _extraSourceDevices.Clear();
        _extraSourcesHomeId = "";
        RaiseAllHomesSourcesChanged();
        RefreshDesktopCameras();
    }

    private async Task LoadAllHomesSourceDevicesAsync()
    {
        if (_client is not { } client || !IsLoggedIn || IsLoadingAllHomesSources) return;

        var homeId = SelectedHome?.Id ?? AppSettingsStore.HomeId;
        IsLoadingAllHomesSources = true;
        try
        {
            var homes = client.Homes.Count > 0 ? client.Homes : await client.GetHomesAsync();
            var known = _allDevices.Select(d => d.Did).ToHashSet(StringComparer.Ordinal);

            // 只拉「不是当前家庭」的那几个家，省掉一次当前家庭列表的重复请求
            var tasks = homes
                .Where(h => !string.Equals(h.Id, homeId, StringComparison.Ordinal))
                .Select(async h =>
                {
                    try { return await client.GetDevicesAsync(h); }
                    catch { return new List<MijiaDevice>(); }
                })
                .ToList();
            var lists = await Task.WhenAll(tasks);

            var extras = lists.SelectMany(x => x)
                .Where(d => !string.IsNullOrEmpty(d.Did) && !known.Contains(d.Did))
                .ToList();

            // 共享设备清单里落不进当前家庭的那几台，归属也在别的家
            if (_sharedDevices is { Count: > 0 })
                extras.AddRange(_sharedDevices.Where(d =>
                    !string.IsNullOrEmpty(d.Did) && !known.Contains(d.Did)));

            extras = extras
                .Where(d => !string.Equals(d.HomeId, homeId, StringComparison.Ordinal))
                .GroupBy(d => d.Did, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();

            foreach (var d in extras) d.ApplyLegacyDefaults();
            await ResolveSourceSpecsAsync(client, extras);

            if (!NeedAllHomesSources || _client is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _extraSourceDevices = extras;
                _extraSourcesHomeId = homeId;
                CameraHubRelay.Register(_allDevices.Concat(_extraSourceDevices));
                RaiseAllHomesSourcesChanged();
                RefreshDesktopCameras();
                RefreshTrendCards();
                Log(extras.Count == 0
                    ? "其他家庭没有可用的数据源设备"
                    : $"已加载其他家庭的 {extras.Count} 台数据源设备");
                if (extras.Count > 0) _ = RefreshStatesAsync(includeMetrics: true);
            });
        }
        catch (Exception ex)
        {
            Log($"加载其他家庭的数据源设备失败：{ex.Message}");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsLoadingAllHomesSources = false);
        }
    }

    /// <summary>额外设备也要有规格才能组出回读清单：按型号复用与主列表同一份缓存。</summary>
    private async Task ResolveSourceSpecsAsync(MijiaClient client, List<MijiaDevice> devices)
    {
        if (devices.Count == 0) return;

        var groups = devices
            .GroupBy(d => string.IsNullOrEmpty(d.SpecType) ? d.Did : d.SpecType)
            .Select(g => g.OrderByDescending(x => x.IsOnline).ToList())
            .ToList();

        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(groups.Select(async group =>
        {
            await gate.WaitAsync();
            try
            {
                var spec = await DeviceSpecService.GetAsync(client, group[0]);
                if (spec is null) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var d in group) d.ApplySpec(spec);
                });
            }
            catch
            {
                // 单个型号失败不影响其他设备，卡片会退成「暂无设备」的预览态
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    /// <summary>
    /// 额外设备的读数回填：只做卡片要用的那几项（功率 / 用水 / 空气 / 温湿度），
    /// 不碰开关、窗帘、空调这些界面状态——它们不在首页设备列表里，改了也看不见。
    /// </summary>
    private void ApplyExtraSourceStates(Dictionary<(string Did, int Siid, int Piid), object?> map,
        bool includeMetrics, long now)
    {
        if (_extraSourceDevices.Count == 0) return;

        var touched = false;
        foreach (var d in _extraSourceDevices)
        {
            if (!d.IsOnline || d.PendingUntilMs > now) continue;
            if (ApplyPowerReading(d, map)) touched = true;
            TrackEnergySession(d);
            if (ApplyWaterReading(d, map)) touched = true;
            if (ApplyAirReadings(d, map)) touched = true;
            if (includeMetrics && ApplyEnvReading(d, map)) touched = true;
        }
        if (!touched) return;

        if (includeMetrics)
        {
            // 温湿度卡的来源可能就在别的家：概览胶囊跟着换，曲线同一拍重算
            RecomputeEnvironment();
        }
        else if (BoardRefreshDue(DateTime.Now))
        {
            RefreshTrendCards();
        }
    }

    /// <summary>来源下拉里那行弱色说明：本家庭的写房间，其他家庭的补上家庭名。</summary>
    private string? SourceMeta(MijiaDevice d)
    {
        var room = string.IsNullOrWhiteSpace(d.RoomName) ? "" : d.RoomName.Trim();
        if (IsHomeDevice(d)) return room.Length == 0 ? null : room;

        var home = HomeLabelOf(d);
        return room.Length == 0 ? home : $"{home} · {room}";
    }

    /// <summary>
    /// 设备的归属家庭名：共享设备写「共享设备」，认不出家庭时写「其他家庭」，
    /// 认得出的写米家里的家庭名。监控大屏的家庭标签也用这一份。
    /// </summary>
    public string HomeLabelOf(MijiaDevice d)
    {
        if (string.Equals(d.HomeId, "shared", StringComparison.Ordinal)) return "共享设备";
        var name = _client?.FindHome(d.HomeId)?.Name?.Trim();
        return string.IsNullOrEmpty(name) ? "其他家庭" : name;
    }
}
