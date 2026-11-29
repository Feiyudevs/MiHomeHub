// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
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
    /// 按 did 取一台设备给桌面分区用：先认上屏清单里的实例（与卡片同一份状态），
    /// 并组后让位的灯、并键后收进父卡的子键、被「隐藏开关」收起的开关不在这份清单里，
    /// 再退回全量设备补齐 —— 分区是用户亲手挑进来的，不该因为主列表的合并规则凭空少一张卡。
    /// </summary>
    public MijiaDevice? FindZoneDevice(string did)
    {
        if (string.IsNullOrEmpty(did)) return null;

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

    /// <summary>主列表右键第三项：隐藏 / 恢复这台设备（只影响主列表，控制、场景、统计照旧）。</summary>
    public ICommand? HideCardCommand => HideDeviceCommand;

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
        AppSettingsStore.SetHiddenDids(_hiddenDids);

        ApplyFilter();
        RebuildHomeGroups();
        Log(hide
            ? $"已隐藏设备「{device.Name}」，可在列表末尾的「已隐藏」里找回"
            : $"已取消隐藏「{device.Name}」");
    }

    /// <summary>展开 / 收起列表末尾的「已隐藏」区。</summary>
    [RelayCommand]
    private void ToggleHiddenSection() => HiddenSectionExpanded = !HiddenSectionExpanded;

    /// <summary>供分区视图模型写操作日志用：Log 只在 MainViewModel 内部可见。</summary>
    public void AppendLog(string message) => Log(message);

    /// <summary>设备列表换代（缓存上屏 / 切家庭 / 刷新合并）后通知桌面分区重绑。</summary>
    public event Action? DevicesReloaded;

    /// <summary>桌面分区弹窗是否开着（关掉时宿主窗口自行收起）。</summary>
    [ObservableProperty] private bool _isDevicePanelOpen;

    /// <summary>桌面组件总开关：关掉只收起窗口，分区与外观配置都保留。</summary>
    [ObservableProperty] private bool _desktopWidgetsEnabled = true;

    /// <summary>总开关是否关着：数据看板编辑弹窗据此提示「打开任意一张会同时开启桌面组件」。</summary>
    /// <summary>
    /// macOS 上暂不支持的桌面组件（监控分区 = 摄像头实时预览、桌面数据卡）：
    /// 这两项依赖 Windows 专属实现（Media Foundation / D3D11 解码链、Win32 玻璃宿主），
    /// 这一版 PR 没有给 macOS 做等价物，设置页相应入口直接隐藏，不给用户开一个用不了的开关。
    /// </summary>
    public bool SupportsWindowsOnlyDesktopFeatures => !OperatingSystem.IsMacOS();

    public bool IsDesktopWidgetsOff => !DesktopWidgetsEnabled;

    partial void OnDesktopWidgetsEnabledChanged(bool value)
    {
        DesktopHost.SetEnabled(value);
        OnPropertyChanged(nameof(IsDesktopWidgetsOff));
        Log(value ? "桌面组件已显示" : "桌面组件已收起");
        RestartMediaTrackPolling();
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

    /// <summary>分区外观编辑器（背景色 / 浓度 / 毛玻璃），设置页内联复用同一份 VM。</summary>
    public DesktopAppearanceVm DesktopAppearance { get; } = new();

    // ===== 排列规则：一键智能排序按哪块屏起排、列往哪边走 =====

    /// <summary>「优先屏幕」候选：第一项是自动，后面按屏在桌面里的左右次序编号。</summary>
    public ObservableCollection<OptionItem> ArrangeScreenOptions { get; } = new();

    /// <summary>当前选中的优先屏（值是显示器签名，空串 = 自动）。</summary>
    [ObservableProperty] private object? _arrangeScreenValue;

    /// <summary>只接着一块屏时「优先屏幕」没得选，这一行先藏起来。</summary>
    [ObservableProperty] private bool _showArrangeScreenPicker;

    /// <summary>「排列方向」只有两档：从右到左（老行为）与从左到右。</summary>
    public IReadOnlyList<OptionItem> ArrangeDirectionOptions { get; } =
    [
        new() { Label = "从右到左", Value = "rtl" },
        new() { Label = "从左到右", Value = "ltr" }
    ];

    [ObservableProperty] private string _arrangeDirection = AppSettingsStore.ArrangeLeftToRight ? "ltr" : "rtl";

    /// <summary>重填候选 / 回填设置时挡住两个下拉的写回与实时重排，免得开一次设置页就动桌面。</summary>
    private bool _suppressArrange;

    partial void OnArrangeScreenValueChanged(object? value)
    {
        if (_suppressArrange) return;
        var signature = value as string ?? "";
        AppSettingsStore.SetArrangeScreenSig(signature);
        Log(signature.Length == 0
            ? "智能排序的优先屏幕已改为自动"
            : "智能排序已指定优先屏幕");
        // 「自动」没有具体的落点，选了不动布局；指定了某块屏才当场把卡片集中过去
        if (signature.Length > 0) ApplyArrangeLive(consolidateToPreferred: true);
    }

    partial void OnArrangeDirectionChanged(string value)
    {
        if (_suppressArrange) return;
        AppSettingsStore.SetArrangeLeftToRight(value == "ltr");
        Log(value == "ltr" ? "排列方向已改为从左到右" : "排列方向已改为从右到左");
        ApplyArrangeLive(consolidateToPreferred: false);
    }

    /// <summary>
    /// 排列规则改完立刻落到桌面上，选完马上就能看到结果，不用再回分区菜单点一次「一键智能排序」：
    /// 指定了优先屏就按它把组件集中过去（排不下才向其它屏扩散，只有一块也照样搬）；
    /// 改的是方向就只在各屏内重铺，不跨屏搬卡片。
    /// 桌面组件收着、或方向没得铺时不动布局，只把设置记住。
    /// </summary>
    private void ApplyArrangeLive(bool consolidateToPreferred)
    {
        if (!DesktopWidgetsEnabled) return;
        if (DesktopHost.GroupCount == 0) return;
        // 只有一块时方向没得铺；但指定了优先屏，这块就该跟着搬过去
        if (DesktopHost.GroupCount == 1 && !consolidateToPreferred) return;

        // 选中的屏眼下没接上（「已断开的屏」那一项）：排序时本来就按自动走，这里别把卡片乱搬
        if (consolidateToPreferred
            && MonitorLayout.FindBySignature(AppSettingsStore.ArrangeScreenSig) == null)
            return;

        if (consolidateToPreferred) DesktopHost.SmartSort();
        else DesktopHost.RearrangeOnCurrentScreens();
    }

    /// <summary>
    /// 按眼下接着的屏刷新「优先屏幕」候选，并把配置里存的那块屏对上号：
    /// 签名会跟着分辨率 / 插口变化，认到同一块屏就把存值更新成眼前这份，下次排序仍找得到。
    /// </summary>
    private void ReloadArrangeChoices()
    {
        var monitors = MonitorLayout.All()
            .OrderBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .ToList();

        var stored = AppSettingsStore.ArrangeScreenSig;
        var matched = stored.Length > 0 ? MonitorLayout.FindBySignature(stored) : null;
        var matchedSig = "";
        if (matched is { } home)
            foreach (var m in monitors)
                if (m.Signature == home.Signature) matchedSig = m.Signature;

        _suppressArrange = true;
        try
        {
            ArrangeScreenOptions.Clear();
            ArrangeScreenOptions.Add(new OptionItem
            {
                Label = "自动",
                Value = "",
                Meta = "跟随当前操作的屏",
            });

            for (var i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                ArrangeScreenOptions.Add(new OptionItem
                {
                    Label = $"屏幕 {i + 1}",
                    Value = m.Signature,
                    Meta = (m.IsPrimary ? "主屏 · " : "") + $"{m.Bounds.Width}×{m.Bounds.Height}",
                });
            }

            // 存着的那块屏眼下没接上：留一条「已断开的屏」占着选择，
            // 不偷偷改回自动，屏插回来照样按它排
            if (stored.Length > 0 && matchedSig.Length == 0)
            {
                ArrangeScreenOptions.Add(new OptionItem
                {
                    Label = "已断开的屏",
                    Value = stored,
                    Meta = "没接上，排序时按自动",
                });
            }

            if (matchedSig.Length > 0 && matchedSig != stored)
                AppSettingsStore.SetArrangeScreenSig(matchedSig);

            ArrangeScreenValue = matchedSig.Length > 0 ? matchedSig : stored;
            ArrangeDirection = AppSettingsStore.ArrangeLeftToRight ? "ltr" : "rtl";
            ShowArrangeScreenPicker = monitors.Count > 1;
        }
        finally
        {
            _suppressArrange = false;
        }
    }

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
            DesktopAppearance.Reload();
            DesktopDataCards.Reload();
            ReloadArrangeChoices();
        }
    }

    /// <summary>点分区里的设备卡片：复用抽屉那套设备详情（规格面板 + 属性回填），只是换到弹窗里展示。</summary>
    public void ShowDevicePanel(MijiaDevice device)
    {
        DrawerDevice = device;
        IsDevicePanelOpen = true;
        IsSmartSceneExpanded = false;
        BuildSpecPanel(device);
        AttachDrawerDetail(device);
        // 「智能场景」读的是内存索引：桌面弹窗不走 OpenDrawer，
        // 少了这一步会一直显示上一次（或空）的清单，必须点一次主界面抽屉才有内容
        UpdateDrawerScenes();
        // 还没拉过场景（例如只在桌面分区里操作）就先补一次，索引回来后会自行重填清单
        if (!_scenesLoadedOnce && _client != null) _ = LoadScenesAsync();
    }

    [RelayCommand]
    private void CloseDevicePanel() => IsDevicePanelOpen = false;

    /// <summary>
    /// 设备卡右上角的「＋」/ 右键「添加到桌面组件」：弹窗选择要加入的分区，或新建分区。
    /// 真正加入/新建后才由 DesktopHost 打开桌面组件总开关。
    /// </summary>
    [RelayCommand]
    private void AddToDesktop(MijiaDevice? device)
    {
        if (device == null) return;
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
