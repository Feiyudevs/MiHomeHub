// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>桌面组件：设备卡加号、分区窗、控制弹窗与主视图模型的对接层。</summary>
public partial class MainViewModel : IDeviceCardHost
{
    /// <summary>当前家庭上屏的设备清单（未按房间/搜索过滤；已并组、并键、隐藏开关），桌面分区按 did 从这里取实例。</summary>
    public IReadOnlyList<MijiaDevice> AllDevices => _visibleDevices;

    /// <summary>
    /// 卡片清单：打开「按键独立」后多键开关按路铺开，和首页宫格看到的是同一批卡。
    /// 选择弹窗、统计清单这些「列设备」的地方都用它，别各自退回物理设备。
    /// </summary>
    public IReadOnlyList<MijiaDevice> CardDevices => _cardDevices;

    /// <summary>
    /// 按 <see cref="MijiaDevice.CardKey"/> 取一张卡给桌面分区用：按键卡在缓存里直接命中，
    /// 「did#siid」在按键独立关着时退回父设备，普通 did 沿用原来的查找。
    /// 并组后让位的灯、并键后收进父卡的子键、被「隐藏开关」收起的开关不在这份清单里，
    /// 再退回全量设备补齐 —— 分区是用户亲手挑进来的，不该因为主列表的合并规则凭空少一张卡。
    /// </summary>
    public MijiaDevice? FindZoneDevice(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;

        if (_channelCards.TryGetValue(key, out var channelCard)) return channelCard;

        if (MijiaDevice.TryParseChannelKey(key, out var keyDid, out _))
            return FindByDid(keyDid);

        return FindByDid(key);
    }

    private MijiaDevice? FindByDid(string did)
    {
        foreach (var d in _visibleDevices)
            if (string.Equals(d.Did, did, StringComparison.Ordinal)) return d;

        foreach (var d in _allDevices)
            if (string.Equals(d.Did, did, StringComparison.Ordinal)) return d;

        return null;
    }

    // ===== 设备卡宿主契约：主窗口这一侧沿用原有抽屉/开关/加号三套命令 =====

    /// <summary>点卡片 → 右侧详情抽屉。</summary>
    public ICommand OpenCardCommand => OpenDrawerCommand;

    /// <summary>拨开关 → 下发指令（含多路聚合态）。</summary>
    public ICommand ToggleSwitchCommand => ToggleDeviceCommand;

    /// <summary>右键菜单 → 弹窗选择要加入的桌面分区（或新建分区）。</summary>
    public ICommand? CardMenuCommand => AddToDesktopCommand;

    /// <summary>主窗口列表里的右键菜单文案。</summary>
    public string CardMenuText => "添加到桌面组件";

    /// <summary>加号图标：这是「加入」动作。</summary>
    public Geometry CardMenuIcon => CardMenuIcons.Add;

    /// <summary>主列表右键第三项：隐藏 / 恢复这台设备（藏起来后不再计入首页的类型卡与统计清单）。</summary>
    public ICommand? HideCardCommand => HideDeviceCommand;

    /// <summary>主列表右键：移除设备（先弹强确认弹窗，确认后可在设置「已移除设备」里恢复）。</summary>
    public ICommand? RemoveCardCommand => RemoveDeviceCommand;

    /// <summary>主列表右键：打开这台设备的抽屉，并把名称 / 房间 / 图标弹窗摆到窗口中央。</summary>
    public ICommand? EditCardInfoCommand => EditCardDeviceInfoCommand;

    /// <summary>
    /// 单独隐藏一台设备：从所在房间宫格里拿掉，折进列表末尾的「已隐藏」区；
    /// 再点一次恢复原位。状态按 did 写回 app.json，重启后仍然生效。
    /// </summary>
    [RelayCommand]
    private void HideDevice(MijiaDevice? device)
    {
        if (device == null || string.IsNullOrEmpty(device.Did)) return;

        var hide = !device.IsHidden;
        if (hide) _hiddenDids.Add(device.Did);
        else _hiddenDids.Remove(device.Did);
        device.IsHidden = hide;
        // 按键卡隐藏整台多键设备：父卡一并标上，其余几路跟着同步，不会只藏一张卡
        if (device.ChannelCardParent is { } cardParent) cardParent.IsHidden = hide;
        AppSettingsStore.SetHiddenDids(_hiddenDids);

        RebuildRooms();
        ApplyFilter();
        // 类型卡数字与统计清单都按「没隐藏的」算：藏 / 放回来要当场跟着变，不必等下一拍轮询
        UpdateStats();
        RebuildHomeGroups();
        Log(hide
            ? $"已隐藏设备「{device.CardName}」，可在列表末尾的「已隐藏」里找回"
            : $"已取消隐藏「{device.CardName}」");
    }

    /// <summary>设备移除前的强确认弹窗内容：标题 / 对象 / 后果 / 勾选文案都按「可恢复的移除」来写。</summary>
    public ConfirmDeleteVm BuildRemoveDeviceConfirm(MijiaDevice device)
    {
        var kind = string.IsNullOrEmpty(device.RoomName) ? device.Model : $"{device.RoomName} · {device.Model}";
        return new ConfirmDeleteVm("移除设备", device.CardName, kind, new[]
        {
            "设备会从列表、房间与统计里移出，刷新和重开后也不会再出现",
            "米家账号里的设备不受影响",
            "想找回时到 设置 → 设备 → 已移除设备 点「恢复」"
        }, acknowledgeText: "我已知晓，之后可在设置里恢复", confirmText: "确认移除");
    }

    /// <summary>设备卡右键「移除设备」：先交给宿主窗口弹强确认弹窗，确认后才真的移除。</summary>
    [RelayCommand]
    private void RemoveDevice(MijiaDevice? device)
    {
        if (device == null) return;
        DeleteConfirmRequested?.Invoke(this, new ConfirmDeleteRequest(BuildRemoveDeviceConfirm(device), () =>
        {
            RemoveDeviceConfirmed(device);
            return Task.CompletedTask;
        }));
    }

    /// <summary>
    /// 移除一台设备（调用前先经强确认弹窗确认）：按 did 从设备列表、房间宫格与统计里整台拿掉，
    /// 写回 app.json 的 deletedDids，刷新 / 重启后也不会再出现；云端设备本身不动，可在设置「已移除设备」里恢复。
    /// </summary>
    public void RemoveDeviceConfirmed(MijiaDevice device)
    {
        var did = ResolveDevicePrefDid(device);
        if (string.IsNullOrEmpty(did)) return;

        // 移除优先于隐藏：顺手从隐藏清单里拿掉，恢复后直接回原房间，不会再留在「已隐藏」区
        _hiddenDids.Remove(did);
        _hiddenDids.Remove(device.Did);
        _deletedDids.Add(did);
        AppSettingsStore.SetHiddenDids(_hiddenDids);
        AppSettingsStore.SetDeletedDids(_deletedDids);

        if (IsDrawerOpen && (ReferenceEquals(DrawerDevice, device) || DrawerDevice?.Did == device.Did)) DismissDrawer();
        if (IsDevicePanelOpen && DrawerDevice?.Did == device.Did) CloseDevicePanel();

        RebuildVisibleDevices();
        RebuildRooms();
        ApplyFilter();
        RebuildHomeGroups();
        UpdateStats();
        RefreshSpeakers();
        Log($"已移除设备「{device.CardName}」，可在 设置 → 设备 → 已移除设备 恢复");
    }

    /// <summary>设置「已移除设备」里点「恢复」：把设备放回原来的房间，隐藏 / 统计跟着恢复。</summary>
    [RelayCommand]
    private void RestoreDeletedDevice(MijiaDevice? device)
    {
        if (device == null) return;
        var did = ResolveDevicePrefDid(device);
        var removed = _deletedDids.Remove(did);
        removed |= _deletedDids.Remove(device.Did);
        if (!removed) return;

        AppSettingsStore.SetDeletedDids(_deletedDids);
        RebuildVisibleDevices();
        RebuildRooms();
        ApplyFilter();
        RebuildHomeGroups();
        UpdateStats();
        RefreshSpeakers();
        Log($"已恢复设备「{device.CardName}」");
    }

    /// <summary>偏好 / 删除清单里记哪台设备：多键子键与拆出的子卡都归到父设备 did。</summary>
    private static string ResolveDevicePrefDid(MijiaDevice device)
    {
        if (device.ChannelCardParent is { } parent && !string.IsNullOrEmpty(parent.Did)) return parent.Did;
        return string.IsNullOrEmpty(device.TargetDid) ? device.Did : device.TargetDid;
    }

    /// <summary>展开 / 收起列表末尾的「已隐藏」区。</summary>
    [RelayCommand]
    private void ToggleHiddenSection() => HiddenSectionExpanded = !HiddenSectionExpanded;

    /// <summary>供分区视图模型写操作日志用：Log 只在 MainViewModel 内部可见。</summary>
    public void AppendLog(string message) => Log(message);

    /// <summary>设备列表换代（缓存上屏 / 切家庭 / 刷新合并）后通知桌面分区重绑。</summary>
    public event Action? DevicesReloaded;

    /// <summary>灯具归类变了（手动标为灯 / 米家同步标为灯）后通知桌面灯光分区重绑清单。</summary>
    public event Action? LightMarksChanged;

    /// <summary>桌面分区弹窗是否开着（关掉时宿主窗口自行收起）。</summary>
    [ObservableProperty] private bool _isDevicePanelOpen;

    /// <summary>桌面组件总开关：关掉只收起窗口，分区与外观配置都保留。</summary>
    [ObservableProperty] private bool _desktopWidgetsEnabled = true;

    /// <summary>
    /// 摄像头实时画面与桌面监控分区在 macOS 上照常可用（内置画面源 + 系统解码）；
    /// 桌面数据卡也已在 macOS 落地（NSWindow 桌面层 + 自建磨砂层）。
    /// </summary>
    public bool SupportsCameraLive => true;

    private bool _syncingDesktopWidgetsEnabled;

    partial void OnDesktopWidgetsEnabledChanged(bool value)
    {
        // 切号 / 退出时由 SyncDesktopWidgetsEnabledFromHost 回填，不代表用户操作，不回写桌面配置
        if (_syncingDesktopWidgetsEnabled) return;
        if (!AccountScopedData.HasAccount) return;
        DesktopHost.SetEnabled(value);
        Log(value ? "桌面组件已显示" : "桌面组件已收起");
        RestartMediaTrackPolling();
    }

    /// <summary>账号布局 reload 后把开关属性同步成当前账号配置，不触发 SetEnabled / 写盘。</summary>
    internal void SyncDesktopWidgetsEnabledFromHost()
    {
        var expect = AccountScopedData.HasAccount && DesktopHost.Enabled;
        _syncingDesktopWidgetsEnabled = true;
        try
        {
            DesktopWidgetsEnabled = expect;
        }
        finally
        {
            _syncingDesktopWidgetsEnabled = false;
        }
        OnPropertyChanged(nameof(DesktopMediaZone));
        OnPropertyChanged(nameof(DesktopAcZone));
        OnPropertyChanged(nameof(DesktopCameraZone));
        OnPropertyChanged(nameof(DesktopLightsZone));
    }

    /// <summary>
    /// 桌面媒体分区开关：与总开关彼此独立。
    /// 关掉 = 收起这块分区并记住「不再自动放回」；打开 = 重新放一块回桌面。
    /// </summary>
    public bool DesktopMediaZone
    {
        get => !DesktopHost.Layout.MediaHidden;
        set
        {
            if (DesktopHost.Layout.MediaHidden == !value) return;
            if (value) DesktopHost.ShowMedia();
            else DesktopHost.HideMedia();
            OnPropertyChanged(nameof(DesktopMediaZone));
            Log(value ? "桌面媒体分区已显示" : "桌面媒体分区已关闭");
            RestartMediaTrackPolling();
        }
    }

    /// <summary>
    /// 桌面空调分区开关：与总开关彼此独立。
    /// 关掉 = 收起这块分区并记住「不再自动放回」；打开 = 重新放一块回桌面。
    /// </summary>
    public bool DesktopAcZone
    {
        get => !DesktopHost.Layout.AcHidden;
        set
        {
            if (DesktopHost.Layout.AcHidden == !value) return;
            if (value) DesktopHost.ShowAc();
            else DesktopHost.HideAc();
            OnPropertyChanged(nameof(DesktopAcZone));
            Log(value ? "桌面空调分区已显示" : "桌面空调分区已关闭");
        }
    }

    /// <summary>
    /// 桌面监控分区开关：与总开关彼此独立，默认关着（解一路画面是有开销的，用户自己开）。
    /// 关掉 = 收起这块分区、停流，并记住「不再自动放回」；打开 = 重新放一块回桌面。
    /// </summary>
    public bool DesktopCameraZone
    {
        get => !DesktopHost.Layout.CameraHidden;
        set
        {
            if (DesktopHost.Layout.CameraHidden == !value) return;
            if (value) DesktopHost.ShowCamera();
            else DesktopHost.HideCamera();
            OnPropertyChanged(nameof(DesktopCameraZone));
            Log(value ? "桌面监控分区已显示" : "桌面监控分区已关闭");
        }
    }

    /// <summary>
    /// 桌面全屋灯光分区开关：与总开关彼此独立，默认显示。
    /// 关掉 = 收起这块分区并记住「不再自动放回」；打开 = 重新放一块回桌面。
    /// </summary>
    public bool DesktopLightsZone
    {
        get => !DesktopHost.Layout.LightsHidden;
        set
        {
            if (DesktopHost.Layout.LightsHidden == !value) return;
            if (value) DesktopHost.ShowLights();
            else DesktopHost.HideLights();
            OnPropertyChanged(nameof(DesktopLightsZone));
            Log(value ? "桌面全屋灯光分区已显示" : "桌面全屋灯光分区已关闭");
        }
    }

    /// <summary>分区外观编辑器（背景色 / 浓度 / 毛玻璃），设置页内联复用同一份 VM。</summary>
    public DesktopAppearanceVm DesktopAppearance { get; } = new();

    /// <summary>「详细信息展示情况」选了「一直显示」：桌面与首页数据看板的详细信息都常驻，不用鼠标移入。</summary>
    public bool CardDetailsAlways => DesktopAppearance.DesktopDetailMode == "always";

    // 排列规则（优先屏幕 / 排列方向）跟外观一起收在 DesktopAppearance 里：
    // 设置页与「桌面组件外观」窗共用 DesktopAppearanceVm 那一份实现，这里不再单留一套状态。

    /// <summary>设置页「桌面数据卡」摘要：只报已投几张，逐张开关统一在首页看板编辑弹窗里。</summary>
    public DesktopDataCardsVm DesktopDataCards { get; } = new();

    /// <summary>设置弹窗每次打开都按当前配置刷一次媒体分区开关的显示状态，并回到第一个 Tab。</summary>
    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (value)
        {
            SettingsTab = 0;
            OnPropertyChanged(nameof(DesktopMediaZone));
            OnPropertyChanged(nameof(DesktopAcZone));
            OnPropertyChanged(nameof(DesktopCameraZone));
            OnPropertyChanged(nameof(DesktopLightsZone));
            DesktopAppearance.Reload();
            DesktopDataCards.Reload();
        }
        else
        {
            // 设置里可能刚填了 Key 或语音凭证：关掉时重读一遍，AI 面板的引导行跟着消失
            AiChat.RefreshStatusFromDisk();
        }
    }

    /// <summary>点分区里的设备卡片：复用抽屉那套设备详情（规格面板 + 属性回填），只是换到弹窗里展示。</summary>
    public void ShowDevicePanel(MijiaDevice device)
    {
        DrawerDevice = device;
        InfoDevice = device;
        IsDevicePanelOpen = true;
        RefreshDrawerRoomOptions(device);
        IsDrawerInfoPopupOpen = false;
        IsSmartSceneExpanded = false;
        BuildSpecPanel(device);
        AttachDrawerDetail(device);
        // 「智能场景」读的是内存索引：桌面弹窗不走 OpenDrawer，
        // 少了这一步会一直显示上一次（或空）的清单，必须点一次主界面抽屉才有内容
        UpdateDrawerScenes();
        // 还没拉过场景（例如只在桌面分区里操作）就先补一次，索引回来后会自行重填清单
        if (!_scenesLoadedOnce && _client != null) _ = LoadScenesAsync();
        // 摄像头：点开就直接看，不用再点一下画面上的播放键。
        // 这台已经有独立画面窗在播就让位给那扇窗，同一台不解两路。
        if (device is { IsCamera: true } camera && SupportsCameraLive &&
            !CameraPlayerHost.IsOpenFor(camera.Did) && !IsCameraLive && !IsCameraConnecting)
        {
            _ = StartCameraLive();
        }
    }

    [RelayCommand]
    private void CloseDevicePanel()
    {
        IsDrawerInfoPopupOpen = false;
        IsDevicePanelOpen = false;
    }

    /// <summary>
    /// 设备卡右上角的「＋」/ 右键「添加到桌面组件」：弹窗选择要加入的分区，或新建分区。
    /// 真正加入/新建后才由 DesktopHost 打开桌面组件总开关。
    /// 摄像头例外：它进不了普通设备分区（分区卡上只有一排设备小卡，摆不下实时画面），
    /// 点一下直接摆一块监控卡、钉住这台摄像头。
    /// </summary>
    [RelayCommand]
    private void AddToDesktop(MijiaDevice? device)
    {
        if (device == null) return;
        if (device.IsCamera)
        {
            DesktopHost.AddCameraToDesktop(device);
            return;
        }
        DesktopHost.OpenGroupPicker(device);
    }

    /// <summary>设备列表换代后触发一次（由 UpdateStats 统一出口调用）。</summary>
    private void RaiseDevicesReloaded()
    {
        // 快捷键行里的设备名 / 在线态 / 开关态跟着设备列表一起刷新
        RefreshHotkeyViews();
        DevicesReloaded?.Invoke();
    }
}
