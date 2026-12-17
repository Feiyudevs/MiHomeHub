// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 托盘菜单左侧「常用」卡：把几台天天要点的设备和几个常跑的场景钉在托盘菜单旁边，
/// 点一下就开关 / 执行，不用先唤出主界面。清单只存标识（顺序即显示顺序），
/// 实例按标识从主列表里认，切家庭 / 刷新后自动跟上；加内容复用桌面组件那套「添加设备」弹窗。
/// 常用项可以归进自定义分组，卡片顶部是一排分组页签（第一枚固定「全部」）。
/// </summary>
public sealed partial class TrayQuickVm : ObservableObject, IPickerTarget
{
    private readonly MainViewModel _main;
    private readonly List<string> _keys;
    private readonly List<string> _sceneIds;
    private readonly List<TrayQuickGroup> _groups;
    private readonly Dictionary<string, string> _deviceGroups;
    private readonly Dictionary<string, string> _sceneGroups;

    /// <summary>当前选中的分组 Id；空串 = 「全部」。</summary>
    private string _activeGroupId = "";

    /// <summary>正在编辑的分组 Id；null 且 IsEditingGroup 为 true 表示新建。</summary>
    private string? _editingGroupId;

    /// <summary>从右键菜单「新建分组并移入…」发起时，建完组要顺手移进去的那一项。</summary>
    private string? _pendingDeviceKey;
    private string? _pendingSceneId;

    public TrayQuickVm(MainViewModel main)
    {
        _main = main;
        var saved = TrayQuickStore.Load();
        _keys = saved.Devices;
        _sceneIds = saved.Scenes;
        _groups = saved.Groups;
        _deviceGroups = new Dictionary<string, string>(saved.DeviceGroups, StringComparer.Ordinal);
        _sceneGroups = new Dictionary<string, string>(saved.SceneGroups, StringComparer.Ordinal);
        NormalizeAssignments();
        RebuildTabs();

        main.DevicesReloaded += Reload;
        Reload();
    }

    public MainViewModel Main => _main;

    /// <summary>常用里的全部设备（摄像头也在内，保存与勾选都按它认人）。</summary>
    public ObservableCollection<MijiaDevice> Devices { get; } = new();

    /// <summary>
    /// 常用里的摄像头：卡片上收成一块「监控」，点哪台就在卡片里直接播哪台。
    /// 只收这里加过的摄像头——没加进托盘组件中心的一台都不会冒出来。
    /// </summary>
    public ObservableCollection<TrayMonitorVm> Monitors { get; } = new();

    /// <summary>
    /// 常用卡上的实际排布（全量）：摄像头是 <see cref="TrayMonitorVm"/>、其它是 <see cref="MijiaDevice"/>，
    /// 顺序就是添加顺序——监控不单独成组、也不排到前面，和普通设备混在同一条列表里。
    /// 两种元素靠类型自动挑模板（见 TrayMenuWindow 的 DataTemplates）。
    /// </summary>
    public ObservableCollection<object> Items { get; } = new();

    /// <summary>常用卡里的场景（全量）：只收手动场景（自动化没有「点一下就跑」的语义）。</summary>
    public ObservableCollection<SceneCardItem> Scenes { get; } = new();

    /// <summary>当前分组页签下真正显示的设备 / 监控（「全部」时就是 <see cref="Items"/> 全量）。</summary>
    public ObservableCollection<object> ShownItems { get; } = new();

    /// <summary>当前分组页签下真正显示的场景（「全部」时就是 <see cref="Scenes"/> 全量）。</summary>
    public ObservableCollection<SceneCardItem> ShownScenes { get; } = new();

    /// <summary>顶部一排分组页签：第一枚固定「全部」，后面依次是用户建的分组。</summary>
    public ObservableCollection<TrayGroupTabVm> Tabs { get; } = new();

    /// <summary>自定义分组页签（不含「全部」）：右键菜单与分组管理按它列。</summary>
    public IEnumerable<TrayGroupTabVm> GroupTabs => Tabs.Where(t => t.CanManage);

    /// <summary>有没有自定义分组：一个都没有时顶部不露页签行，只剩一枚「全部」没有意义。</summary>
    public bool HasGroups => _groups.Count > 0;

    public bool IsEmpty => ShownItems.Count == 0 && ShownScenes.Count == 0;

    public string EmptyText => _activeGroupId.Length == 0
        ? "还没有常用设备或场景"
        : "这个分组还没有设备或场景";

    /// <summary>两块列表各自决定显不显示：只有场景的卡不该看到一排空设备格。</summary>
    public bool HasDevices => ShownItems.Count > 0;

    /// <summary>常用里有没有摄像头：有就露一张监控卡。</summary>
    public bool HasCameras => Monitors.Count > 0;

    public bool HasScenes => ShownScenes.Count > 0;

    /// <summary>true = 双列小卡；false = 单列大卡（与主界面同一张卡）。</summary>
    [ObservableProperty] private bool _isTwoColumn = AppSettingsStore.TrayQuickTwoColumn;

    /// <summary>正在顶部输入分组名（新建或重命名）：卡片里显示一行输入框。</summary>
    [ObservableProperty] private bool _isEditingGroup;

    /// <summary>输入框里的分组名。</summary>
    [ObservableProperty] private string _groupEditName = "";

    /// <summary>标题栏那枚排版按钮的悬停提示：直接说清「现在是什么、点一下变成什么」。</summary>
    public string ColumnsTip => IsTwoColumn ? "当前双列 · 点一下换成单列大卡" : "当前单列 · 点一下换成双列小卡";

    partial void OnIsTwoColumnChanged(bool value)
    {
        AppSettingsStore.SetTrayQuickTwoColumn(value);
        OnPropertyChanged(nameof(ColumnsTip));
    }

    /// <summary>单列 / 双列来回切。卡片高度跟着换，双列时用缩小的那张卡。</summary>
    [RelayCommand]
    private void ToggleColumns() => IsTwoColumn = !IsTwoColumn;

    // ===== 分组页签 =====

    /// <summary>把没有对应分组、或对应项已不在常用里的归属清掉，避免页签显示空壳。</summary>
    private void NormalizeAssignments()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        _groups.RemoveAll(g => string.IsNullOrWhiteSpace(g.Id) || !seen.Add(g.Id));
        foreach (var key in _deviceGroups.Keys
                     .Where(k => !seen.Contains(_deviceGroups[k]) || !_keys.Contains(k)).ToList())
            _deviceGroups.Remove(key);
        foreach (var key in _sceneGroups.Keys
                     .Where(k => !seen.Contains(_sceneGroups[k]) || !_sceneIds.Contains(k)).ToList())
            _sceneGroups.Remove(key);
    }

    private bool GroupExists(string? id) =>
        !string.IsNullOrEmpty(id) && _groups.Any(g => string.Equals(g.Id, id, StringComparison.Ordinal));

    /// <summary>某台设备 / 摄像头现在的分组 Id；null = 未分组（只在「全部」里出现）。</summary>
    public string? DeviceGroupId(string? cardKey)
    {
        if (string.IsNullOrEmpty(cardKey)) return null;
        return _deviceGroups.TryGetValue(cardKey, out var id) && GroupExists(id) ? id : null;
    }

    /// <summary>某个场景现在的分组 Id；null = 未分组。</summary>
    public string? SceneGroupId(string? sceneId)
    {
        if (string.IsNullOrEmpty(sceneId)) return null;
        return _sceneGroups.TryGetValue(sceneId, out var id) && GroupExists(id) ? id : null;
    }

    private void RebuildTabs()
    {
        if (_activeGroupId.Length > 0 && !GroupExists(_activeGroupId))
            _activeGroupId = "";

        Tabs.Clear();
        Tabs.Add(new TrayGroupTabVm(this, "", "全部") { IsActive = _activeGroupId.Length == 0 });
        foreach (var group in _groups)
        {
            var name = string.IsNullOrWhiteSpace(group.Name) ? "分组" : group.Name;
            Tabs.Add(new TrayGroupTabVm(this, group.Id, name)
            {
                IsActive = string.Equals(group.Id, _activeGroupId, StringComparison.Ordinal),
            });
        }
        OnPropertyChanged(nameof(HasGroups));
    }

    /// <summary>点页签切到这组；切走时把正在托盘里播的监控停掉，别让看不见的画面继续占解码。</summary>
    internal void SelectGroup(TrayGroupTabVm tab)
    {
        if (string.Equals(tab.Id, _activeGroupId, StringComparison.Ordinal)) return;
        if (tab.Id.Length > 0 && !GroupExists(tab.Id)) return;
        _activeGroupId = tab.Id;
        foreach (var t in Tabs)
            t.IsActive = string.Equals(t.Id, _activeGroupId, StringComparison.Ordinal);
        StopAllMonitors();
        RebuildShown();
    }

    /// <summary>顶部「＋」：新建分组，先弹输入行，确认后才落盘并切过去。</summary>
    [RelayCommand]
    private void AddGroup() => BeginAddGroup();

    /// <summary>右键菜单「新建分组并移入…」：设备版。</summary>
    public void BeginAddGroupAssigningDevice(string cardKey) => BeginAddGroup(cardKey, null);

    /// <summary>右键菜单「新建分组并移入…」：场景版。</summary>
    public void BeginAddGroupAssigningScene(string sceneId) => BeginAddGroup(null, sceneId);

    private void BeginAddGroup(string? deviceKey = null, string? sceneId = null)
    {
        _pendingDeviceKey = deviceKey;
        _pendingSceneId = sceneId;
        _editingGroupId = null;
        GroupEditName = NextGroupName();
        IsEditingGroup = true;
    }

    private string NextGroupName()
    {
        for (var i = 1; ; i++)
        {
            var name = $"分组 {i}";
            if (_groups.All(g => !string.Equals(g.Name, name, StringComparison.Ordinal)))
                return name;
        }
    }

    /// <summary>页签右键 / 双击：把输入行切成重命名当前分组。</summary>
    internal void BeginRenameGroup(TrayGroupTabVm tab)
    {
        if (tab.IsAll) return;
        foreach (var group in _groups)
        {
            if (!string.Equals(group.Id, tab.Id, StringComparison.Ordinal)) continue;
            _pendingDeviceKey = null;
            _pendingSceneId = null;
            _editingGroupId = group.Id;
            GroupEditName = group.Name;
            IsEditingGroup = true;
            return;
        }
    }

    [RelayCommand]
    private void CommitGroupEdit()
    {
        var name = (GroupEditName ?? "").Trim();
        if (name.Length > 12) name = name[..12];

        if (name.Length == 0)
        {
            // 空名等于取消：重命名保持原名，新建则不建
            CancelGroupEdit();
            return;
        }

        if (_editingGroupId is null)
        {
            var group = new TrayQuickGroup { Id = Guid.NewGuid().ToString("N")[..8], Name = name };
            _groups.Add(group);
            _activeGroupId = group.Id;

            if (_pendingDeviceKey is { } deviceKey && _keys.Contains(deviceKey))
                _deviceGroups[deviceKey] = group.Id;
            if (_pendingSceneId is { } sceneId && _sceneIds.Contains(sceneId))
                _sceneGroups[sceneId] = group.Id;
        }
        else
        {
            var group = _groups.FirstOrDefault(g => string.Equals(g.Id, _editingGroupId, StringComparison.Ordinal));
            if (group is not null) group.Name = name;
        }

        _editingGroupId = null;
        _pendingDeviceKey = null;
        _pendingSceneId = null;
        IsEditingGroup = false;
        RebuildTabs();
        RebuildShown();
        Save();
    }

    [RelayCommand]
    private void CancelGroupEdit()
    {
        IsEditingGroup = false;
        _editingGroupId = null;
        _pendingDeviceKey = null;
        _pendingSceneId = null;
    }

    /// <summary>删除分组：组里的设备 / 场景不删，只回到「全部」；正在看这一组就退回「全部」。</summary>
    internal void DeleteGroup(TrayGroupTabVm tab)
    {
        if (tab.IsAll) return;
        var group = _groups.FirstOrDefault(g => string.Equals(g.Id, tab.Id, StringComparison.Ordinal));
        if (group is null) return;

        _groups.Remove(group);
        foreach (var key in _deviceGroups
                     .Where(kv => string.Equals(kv.Value, group.Id, StringComparison.Ordinal))
                     .Select(kv => kv.Key).ToList())
            _deviceGroups.Remove(key);
        foreach (var key in _sceneGroups
                     .Where(kv => string.Equals(kv.Value, group.Id, StringComparison.Ordinal))
                     .Select(kv => kv.Key).ToList())
            _sceneGroups.Remove(key);

        if (string.Equals(_activeGroupId, group.Id, StringComparison.Ordinal))
        {
            _activeGroupId = "";
            StopAllMonitors();
        }
        if (string.Equals(_editingGroupId, group.Id, StringComparison.Ordinal))
        {
            _editingGroupId = null;
            IsEditingGroup = false;
        }

        RebuildTabs();
        RebuildShown();
        Save();
    }

    /// <summary>把一台设备 / 摄像头移到某个分组；groupId 为空 = 移出分组（只在「全部」里）。</summary>
    public void AssignDevice(string cardKey, string? groupId)
    {
        if (string.IsNullOrEmpty(cardKey) || !_keys.Contains(cardKey)) return;
        var target = GroupExists(groupId) ? groupId : null;
        if (target is null)
        {
            if (!_deviceGroups.Remove(cardKey)) return;
        }
        else
        {
            if (_deviceGroups.TryGetValue(cardKey, out var old) &&
                string.Equals(old, target, StringComparison.Ordinal)) return;
            _deviceGroups[cardKey] = target;
        }
        RebuildShown();
        Save();
    }

    /// <summary>把一个场景移到某个分组；groupId 为空 = 移出分组。</summary>
    public void AssignScene(string sceneId, string? groupId)
    {
        if (string.IsNullOrEmpty(sceneId) || !_sceneIds.Contains(sceneId)) return;
        var target = GroupExists(groupId) ? groupId : null;
        if (target is null)
        {
            if (!_sceneGroups.Remove(sceneId)) return;
        }
        else
        {
            if (_sceneGroups.TryGetValue(sceneId, out var old) &&
                string.Equals(old, target, StringComparison.Ordinal)) return;
            _sceneGroups[sceneId] = target;
        }
        RebuildShown();
        Save();
    }

    /// <summary>按当前页签重建可见列表：顺序沿用添加顺序，只筛归属。</summary>
    private void RebuildShown()
    {
        var gid = _activeGroupId;

        var shownItems = gid.Length == 0
            ? Items.ToList()
            : Items.Where(item => string.Equals(GroupOfItem(item), gid, StringComparison.Ordinal)).ToList();
        if (!shownItems.SequenceEqual(ShownItems))
        {
            ShownItems.Clear();
            foreach (var item in shownItems) ShownItems.Add(item);
        }

        var shownScenes = gid.Length == 0
            ? Scenes.ToList()
            : Scenes.Where(s => string.Equals(SceneGroupId(s.Scene.SceneId), gid, StringComparison.Ordinal)).ToList();
        if (!shownScenes.SequenceEqual(ShownScenes))
        {
            ShownScenes.Clear();
            foreach (var scene in shownScenes) ShownScenes.Add(scene);
        }

        StopHiddenMonitors();

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasCameras));
        OnPropertyChanged(nameof(HasScenes));
    }

    private string? GroupOfItem(object item) => item switch
    {
        TrayMonitorVm monitor => DeviceGroupId(monitor.Device.CardKey),
        MijiaDevice device => DeviceGroupId(device.CardKey),
        _ => null,
    };

    /// <summary>切到某组后不在可见列表里的监控（被移去别组等）立刻停掉，不留后台解码。</summary>
    private void StopHiddenMonitors()
    {
        if (_activeGroupId.Length == 0) return;
        foreach (var monitor in Monitors)
        {
            if (monitor.IsPlaying && DeviceGroupId(monitor.Device.CardKey) != _activeGroupId)
                monitor.Stop();
        }
    }

    // ===== 清单 =====

    /// <summary>
    /// 按存下来的标识顺序重建实例；主列表里已经找不到的（换了家庭 / 被并组藏起来）暂时不上屏。
    /// 场景每次刷新都是新实例，只有 scene_id 能用来认人。
    /// </summary>
    public void Reload()
    {
        var next = _keys
            .Select(key => _main.FindZoneDevice(key))
            .Where(d => d != null)
            .Select(d => d!)
            .ToList();

        if (next.Count != Devices.Count || !next.SequenceEqual(Devices))
        {
            Devices.Clear();
            foreach (var d in next) Devices.Add(d);
        }

        // 摄像头不再单独成组：按添加顺序混进同一条列表，监控卡就是列表里的某一行
        SyncItems(next);

        var pool = _main.SceneItems;
        var nextScenes = _sceneIds
            .Select(id => pool.FirstOrDefault(s => string.Equals(s.Scene.SceneId, id, StringComparison.Ordinal)))
            .Where(s => s != null)
            .Select(s => s!)
            .ToList();

        if (nextScenes.Count != Scenes.Count || !nextScenes.SequenceEqual(Scenes))
        {
            Scenes.Clear();
            foreach (var s in nextScenes) Scenes.Add(s);
        }

        RebuildShown();
    }

    private void Save() => TrayQuickStore.Save(_keys, _sceneIds, _groups, _deviceGroups, _sceneGroups);

    /// <summary>
    /// 按添加顺序重排常用列表：普通设备直接放进去，摄像头换成 <see cref="TrayMonitorVm"/>。
    /// 顺序没变就不重建——正在托盘里播的那一路不会因为一次后台刷新被掐断。
    /// </summary>
    private void SyncItems(List<MijiaDevice> next)
    {
        var signature = string.Join('\u0001', next.Select(d => d.CardKey));
        if (signature == _itemsSignature) return;
        _itemsSignature = signature;

        var existing = Monitors.ToDictionary(m => m.Device.Did, StringComparer.Ordinal);
        var monitors = new List<TrayMonitorVm>();
        Items.Clear();
        foreach (var d in next)
        {
            if (!d.IsCamera)
            {
                Items.Add(d);
                continue;
            }

            if (!existing.TryGetValue(d.Did, out var monitor))
                monitor = new TrayMonitorVm(d, _main.AppendLog);
            monitors.Add(monitor);
            Items.Add(monitor);
        }

        // 已经从常用里拿掉的监控：连正在播的画面一起收
        foreach (var old in Monitors)
        {
            if (!monitors.Contains(old)) old.Dispose();
        }

        Monitors.Clear();
        foreach (var m in monitors) Monitors.Add(m);
    }

    /// <summary>卡片收起 / 菜单关闭：所有正在托盘里播的画面一起停，不留后台解码。</summary>
    public void StopAllMonitors()
    {
        foreach (var m in Monitors) m.Stop();
    }

    private string _itemsSignature = "";

    // ===== IPickerTarget：与桌面分区同一套语义，勾选即时生效 =====

    public bool Contains(string cardKey) => _keys.Contains(cardKey);

    public bool ContainsScene(string sceneId) => _sceneIds.Contains(sceneId);

    public void AddDevice(MijiaDevice device)
    {
        if (device == null || string.IsNullOrEmpty(device.CardKey)) return;
        if (_keys.Contains(device.CardKey)) return;
        _keys.Add(device.CardKey);
        // 正在看某一组时添加，新项直接归到这一组；在「全部」里添加就保持未分组
        if (_activeGroupId.Length > 0) _deviceGroups[device.CardKey] = _activeGroupId;
        if (!Devices.Contains(device)) Devices.Add(device);
        Reload();
        Save();
    }

    public void RemoveDevice(MijiaDevice device)
    {
        if (device == null) return;
        _keys.Remove(device.CardKey);
        _deviceGroups.Remove(device.CardKey);
        Devices.Remove(device);
        Reload();
        Save();
    }

    public void AddScene(SceneCardItem scene)
    {
        if (scene == null || string.IsNullOrEmpty(scene.Scene.SceneId)) return;
        var id = scene.Scene.SceneId;
        if (_sceneIds.Contains(id)) return;
        _sceneIds.Add(id);
        if (_activeGroupId.Length > 0) _sceneGroups[id] = _activeGroupId;
        if (!Scenes.Contains(scene)) Scenes.Add(scene);
        RebuildShown();
        Save();
    }

    public void RemoveScene(SceneCardItem scene)
    {
        if (scene == null) return;
        _sceneIds.Remove(scene.Scene.SceneId);
        _sceneGroups.Remove(scene.Scene.SceneId);
        Scenes.Remove(scene);
        RebuildShown();
        Save();
    }

    // ===== 交互 =====

    /// <summary>右上角「＋」：复用桌面组件的添加设备弹窗，勾选即时加进常用卡。</summary>
    [RelayCommand]
    private void Add() => DesktopHost.OpenPickerFor(this, "添加常用设备 / 场景", includeScenes: true,
        emptySubtitle: "勾选设备或场景加入托盘常用");

    /// <summary>
    /// 点整张卡片 = 打开设备详情，不再直接拨开关：卡右侧本来就有电源键，想开关按那颗键；
    /// 整卡一点就换状态太容易误触（只想看一眼参数，结果把设备关了）。场景卡不走这里，点整卡仍是执行。
    /// </summary>
    [RelayCommand]
    private void Tap(MijiaDevice? device)
    {
        if (device == null) return;
        OpenPanel(device);
    }

    /// <summary>
    /// 卡片右侧的电源键：与主界面同一套语义 —— 键本身是 TwoWay 绑到 IsOn，
    /// 点下去绑定先把状态翻好，这里直接按当前值下发，**不要再翻一次**。
    /// </summary>
    [RelayCommand]
    private void Toggle(MijiaDevice? device)
    {
        if (device == null) return;
        if (!device.ShowCardPower)
        {
            OpenPanel(device);
            return;
        }
        _main.ToggleDeviceCommand.Execute(device);
    }

    /// <summary>右键「打开控制面板」：与桌面分区点卡片同一个弹窗。</summary>
    [RelayCommand]
    private void OpenPanel(MijiaDevice? device)
    {
        if (device == null) return;
        DesktopHost.OpenDevicePanel(_main, device, null);
    }

    /// <summary>右键「从常用移除」：只把设备从这张卡上拿掉，设备本身与主列表都不动。</summary>
    [RelayCommand]
    private void Remove(MijiaDevice? device)
    {
        if (device == null || !Contains(device.CardKey)) return;
        RemoveDevice(device);
        _main.AppendLog($"「{device.CardName}」已从托盘常用移除");
    }

    /// <summary>点场景卡：直接执行，与场景页那颗播放按钮同一个命令。</summary>
    [RelayCommand]
    private void RunScene(SceneCardItem? scene)
    {
        if (scene == null) return;
        _main.RunSceneCommand.Execute(scene);
    }

    // ===== 监控：点哪台就在卡片里播哪台，切走即停 =====

    /// <summary>
    /// 托盘监控卡上点一台摄像头：<b>就地在这张卡里出画面</b>，不跳独立播放窗。
    /// 只留一路——点另一台先把上一台停掉，正好对上「画面被切出就关掉」这条；
    /// 再点正在播的这一台就是停。
    /// </summary>
    [RelayCommand]
    private void PlayCamera(TrayMonitorVm? monitor)
    {
        if (monitor == null) return;

        // 已经在播就什么都不做：点画面只负责「开始看」，停用卡面上那颗暂停键
        if (monitor.IsPlaying) return;

        foreach (var other in Monitors)
        {
            if (!ReferenceEquals(other, monitor)) other.Stop();
        }

        // 同一台已经开着一扇独立画面窗：先收掉，别让两路抢同一条流
        if (CameraPlayerHost.IsOpenFor(monitor.Device.Did)) CameraPlayerHost.CloseFor(monitor.Device.Did);

        monitor.Play();
    }

    /// <summary>监控卡上那颗暂停键：只停这一路，卡面回到播放键。</summary>
    [RelayCommand]
    private void StopCamera(TrayMonitorVm? monitor) => monitor?.Stop();

    /// <summary>
    /// 监控卡上「放大」：收起卡片里这一路，改成独立播放窗（含声音、对讲、云台那一整套）。
    /// 同一台不解两路，所以先把就地播的那一路停掉再开窗。
    /// </summary>
    [RelayCommand]
    private void OpenMonitorWindow(TrayMonitorVm? monitor)
    {
        if (monitor == null) return;
        monitor.Stop();
        CameraPlayerHost.Open(_main, monitor.Device);
    }

    /// <summary>监控卡右键「从常用移除」：与设备同一套语义，只断开关联。</summary>
    [RelayCommand]
    private void RemoveCamera(TrayMonitorVm? monitor)
    {
        if (monitor == null) return;
        var device = monitor.Device;
        if (device == null || !Contains(device.CardKey)) return;
        var name = device.CardName;
        RemoveDevice(device);
        _main.AppendLog($"「{name}」已从托盘常用移除");
    }

    /// <summary>场景卡右键「从常用移除」：与设备同一套语义，只断开关联。</summary>
    [RelayCommand]
    private void RemoveSceneCard(SceneCardItem? scene)
    {
        if (scene == null || !ContainsScene(scene.Scene.SceneId)) return;
        var name = scene.Name;
        RemoveScene(scene);
        _main.AppendLog($"场景「{name}」已从托盘常用移除");
    }
}
