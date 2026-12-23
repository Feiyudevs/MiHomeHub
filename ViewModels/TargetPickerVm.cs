// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Converters;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.ViewModels;

/// <summary>设备选择弹窗的四种用法。</summary>
public enum TargetPickerMode
{
    /// <summary>桌面组件分区「添加设备 / 场景」：勾选即时写回分区，没有确定按钮。</summary>
    ImmediateCommit,

    /// <summary>触发条件 / 添加动作：单选一台设备，确定后带回。</summary>
    SingleDevice,

    /// <summary>全局快捷键：设备 + 手动场景多选，确定后带回控制卡片。</summary>
    MultipleTargets,

    /// <summary>户型设备点位绑定真机：只选设备、可多选，确定后带回 did 列表。</summary>
    MultipleDevices,

    /// <summary>搜图换图标：从设备 / 房间 / 场景里单选一个要换图标的对象。</summary>
    IconTarget,
}

/// <summary>
/// 全局唯一的设备选择弹窗 VM：四种模式共用同一套房间分组、搜索、卡片网格与选中逻辑。
/// - 即时提交：勾选 / 取消直接写回桌面组件分区（<see cref="DesktopGroupVm"/>）
/// - 单选：点一台设备选中，点确定带回
/// - 多选：设备与手动场景混排，勾选顺序即执行顺序
/// - 点位绑定：只选设备，确定后把 did 列表写回户型点位
/// </summary>
public partial class TargetPickerVm : ObservableObject
{
    private const string NoRoom = "未分配房间";

    /// <summary>搜图换图标选对象时，房间目标单独成组的标题。</summary>
    private const string IconTargetRoomGroupTitle = "房间";

    /// <summary>场景组的标题，同时也是筛选条上那枚胶囊的文案。</summary>
    public const string SceneGroupTitle = "场景";

    /// <summary>内置系统入口组的标题，同时也是筛选条上那枚胶囊的文案。</summary>
    public const string SystemGroupTitle = "系统";

    private readonly List<PickerItem> _all = new();

    /// <summary>灯组成员 did → 所在灯组的房间（成员在米家房间表里常留着旧房间）。</summary>
    private readonly Dictionary<string, string> _memberGroupRooms = new(StringComparer.Ordinal);

    private readonly List<PickerGroup> _rooms = new();
    private PickerGroup? _thirdPartyGroup;
    private PickerGroup? _sceneGroup;
    private PickerGroup? _systemGroup;

    /// <summary>正在显示的那一组；null = 「全部」。</summary>
    private PickerGroup? _active;

    private TargetPickerMode _mode = TargetPickerMode.SingleDevice;

    /// <summary>即时提交模式下的写入目标（桌面分区 / 托盘常用设备卡）。</summary>
    public IPickerTarget? Target { get; private set; }

    /// <summary>即时提交模式下的写入目标（内部字段）。</summary>
    private IPickerTarget? _group;

    /// <summary>多选模式的勾选顺序（键见 <see cref="KeyOf"/>），决定带回的顺序。</summary>
    private readonly List<string> _order = new();

    private string _emptySubtitle = "点一台设备选中，确定后继续";
    private string _multiSubtitleBase = "点卡片勾选，可多选";
    private string _emptyImmediateSubtitle = "勾选设备或场景加入这个分区";

    public ObservableCollection<PickerGroup> Groups { get; } = new();

    /// <summary>顶部分类筛选条：第一项固定「全部」，随后场景 / 各房间。</summary>
    public ObservableCollection<PickerTab> Tabs { get; } = new();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _title = "选择设备";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _footerHint = "";

    public string ConfirmText => _mode switch
    {
        TargetPickerMode.SingleDevice => "确定",
        TargetPickerMode.IconTarget => "设为图标对象",
        TargetPickerMode.MultipleDevices => "绑定所选",
        _ => "确定，带回所选",
    };

    /// <summary>关窗回调：右上角关闭与点遮罩都走这里。</summary>
    public Action? CloseRequested { get; set; }

    public bool HasQuery => !string.IsNullOrWhiteSpace(SearchText);

    public bool IsEmptyResult => Groups.Count == 0;

    public string EmptyText => _mode switch
    {
        TargetPickerMode.MultipleTargets => "没有匹配的设备、场景或系统入口",
        TargetPickerMode.IconTarget => "没有匹配的设备、房间或场景",
        _ => _active?.IsScene == true ? $"没有匹配的{_active.Title}" : "没有匹配的设备",
    };

    /// <summary>底部「全部移出」只在即时提交与点位绑定模式出现（后者等于清空绑定）。</summary>
    public bool ShowClearAll => _mode is TargetPickerMode.ImmediateCommit or TargetPickerMode.MultipleDevices;

    /// <summary>同一个按钮在两个模式里语义不同：分区是「全部移出」，绑定时是「清空选择」。</summary>
    public string ClearAllText => _mode == TargetPickerMode.MultipleDevices ? "清空选择" : "全部移出";

    /// <summary>绑定模式没有场景，搜索框不要给出不存在的搜索对象。</summary>
    public string SearchHint => _mode == TargetPickerMode.MultipleDevices
        ? "搜索设备或房间…"
        : "搜索设备、场景或房间…";

    /// <summary>搜索框占位文案：各模式按能搜到的对象来写。</summary>
    public string SearchPlaceholder => _mode switch
    {
        TargetPickerMode.MultipleDevices => "搜索设备或房间…",
        TargetPickerMode.IconTarget => "搜索设备、房间或场景…",
        _ => "搜索设备、场景或系统入口…",
    };

    /// <summary>底部「取消 / 确定」在需要二次确认的模式出现。</summary>
    public bool ShowConfirm => _mode != TargetPickerMode.ImmediateCommit;

    public bool CanConfirm => _mode switch
    {
        // 一台都不选也允许确定：这就是「解绑所有真机」，和取消（不改）区分开
        TargetPickerMode.MultipleDevices => true,
        TargetPickerMode.SingleDevice or TargetPickerMode.IconTarget => SelectedItem != null,
        _ => _order.Count > 0,
    };

    public string SelectionText
    {
        get
        {
            if (_mode == TargetPickerMode.ImmediateCommit) return $"已选 {CountSelection()} 项";
            if (_mode is TargetPickerMode.SingleDevice or TargetPickerMode.IconTarget)
                return SelectedItem == null ? "还没选" : "已选 1 项";
            if (_mode == TargetPickerMode.MultipleDevices)
                return _order.Count == 0 ? "还没选" : $"已选 {_order.Count} 台";
            return _order.Count == 0 ? "还没选" : $"已选 {_order.Count} 项";
        }
    }

    // ===== 配置入口 =====

    /// <summary>桌面组件分区：设备 + 手动场景，勾选即时写回。</summary>
    public void ConfigureForGroup(DesktopGroupVm group) => ConfigureForTarget(group, "添加设备 / 场景", includeScenes: true);

    /// <summary>
    /// 任意写入目标：桌面分区与托盘常用卡共用。勾选 / 取消即时落到目标身上，没有确定按钮。
    /// </summary>
    /// <param name="includeScenes">目标收不收场景。</param>
    /// <param name="emptySubtitle">一项都没选时的副标题；不给就按「分区」那套默认文案。</param>
    public void ConfigureForTarget(IPickerTarget target, string title, bool includeScenes, string? emptySubtitle = null)
    {
        _mode = TargetPickerMode.ImmediateCommit;
        Target = target;
        _group = target;
        _all.Clear();
        _order.Clear();
        _emptyImmediateSubtitle = emptySubtitle
                                  ?? (includeScenes ? "勾选设备或场景加入这个分区" : "勾选设备加入常用设备");

        // 按卡片列：按键独立时多键开关的每一路都是一张独立卡，这里也跟着能单独挑
        foreach (var d in target.Main.CardDevices)
            _all.Add(new PickerItem { Device = d, IsIn = target.Contains(d.CardKey) });

        if (includeScenes)
            foreach (var s in target.Main.SceneItems)
                _all.Add(new PickerItem { Scene = s, IsIn = target.ContainsScene(s.Scene.SceneId) });

        FooterHint = "";
        Title = title;
        NotifyMode();
        ApplyFilter();
        UpdateSubtitle();
    }

    /// <summary>触发条件 / 添加动作：单项设备。</summary>
    public void ConfigureSingleDevice(IEnumerable<MijiaDevice> devices, string? selectedDid,
        string emptySubtitle, string footerHint)
    {
        _mode = TargetPickerMode.SingleDevice;
        Target = null;
        _group = null;
        _all.Clear();
        _order.Clear();
        _emptySubtitle = emptySubtitle;
        FooterHint = footerHint;

        foreach (var d in devices)
            _all.Add(new PickerItem
            {
                Device = d,
                IsIn = selectedDid != null
                       && (MijiaScene.SameDid(d.Did, selectedDid)
                           || string.Equals(d.CardKey, selectedDid, StringComparison.Ordinal)),
            });

        Title = "选择设备";
        NotifyMode();
        ApplyFilter();
        UpdateSubtitle();
    }

    /// <summary>全局快捷键：设备 + 手动场景多选，勾选顺序即执行顺序。</summary>
    public void ConfigureMultiple(HotkeyTargetPickerRequest request)
    {
        _mode = TargetPickerMode.MultipleTargets;
        Target = null;
        _group = null;
        _all.Clear();
        _order.Clear();
        _multiSubtitleBase = "点卡片勾选，可多选；勾选顺序就是执行顺序";
        FooterHint = request.FooterHint;

        foreach (var d in request.Devices)
            _all.Add(new PickerItem
            {
                Device = d,
                IsIn = request.SelectedIds.Contains(d.CardKey),
            });

        foreach (var s in request.SceneCandidates)
            _all.Add(new PickerItem { Scene = s, IsIn = request.SelectedIds.Contains(s.Scene.SceneId) });

        // 内置系统入口：不依赖设备与登录态，永远排在「系统」组里供勾选
        foreach (var e in HotkeySystemEntries.Available)
        {
            _all.Add(new PickerItem
            {
                System = e,
                SystemIcon = LookupGeometry(e.IconKey),
                IsIn = request.SelectedIds.Contains(e.Id),
            });
        }

        // 预选顺序沿用上次保存的顺序
        foreach (var id in request.SelectedIds)
        {
            var item = _all.FirstOrDefault(i => IdOf(i) == id && i.IsIn);
            if (item != null) _order.Add(KeyOf(item));
        }

        Title = "选择控制目标";
        NotifyMode();
        ApplyFilter();
        UpdateSubtitle();
    }

    /// <summary>
    /// 户型设备点位绑定真机：只列设备、可多选，确定后按勾选顺序带回 did。
    /// 场景与自动化不进候选，避免把「绑定」和「执行」混在一起。
    /// </summary>
    public void ConfigureMultipleDevices(
        IEnumerable<MijiaDevice> devices,
        IEnumerable<string> selectedDids,
        string subtitleBase,
        string footerHint)
    {
        _mode = TargetPickerMode.MultipleDevices;
        Target = null;
        _group = null;
        _all.Clear();
        _order.Clear();
        _multiSubtitleBase = string.IsNullOrWhiteSpace(subtitleBase)
            ? "点卡片勾选要绑定的真机，可多选"
            : subtitleBase;
        FooterHint = footerHint;

        var selected = selectedDids.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        foreach (var d in devices)
        {
            _all.Add(new PickerItem
            {
                Device = d,
                IsIn = selected.Any(x => MijiaScene.SameDid(d.Did, x)),
            });
        }

        // 预选顺序沿用方案里保存的顺序
        foreach (var id in selected)
        {
            var item = _all.FirstOrDefault(i =>
                i.Device != null && MijiaScene.SameDid(i.Device.Did, id));
            if (item is { IsIn: true }) _order.Add(KeyOf(item));
        }

        Title = "绑定真实设备";
        NotifyMode();
        ApplyFilter();
        UpdateSubtitle();
    }

    /// <summary>搜图换图标：从设备 / 房间 / 场景里单选一个要设成图标的对象。</summary>
    public void ConfigureIconTargets(
        IReadOnlyList<AiIconTarget> targets,
        AiIconTarget? selected,
        string emptySubtitle,
        string footerHint)
    {
        _mode = TargetPickerMode.IconTarget;
        Target = null;
        _group = null;
        _all.Clear();
        _order.Clear();
        _emptySubtitle = emptySubtitle;
        FooterHint = footerHint;

        foreach (var t in targets)
        {
            _all.Add(new PickerItem
            {
                IconTarget = t,
                IconTargetImage = t.BeforeImage,
                IconTargetGlyph = GlyphForIconTarget(t),
                IsIn = selected is not null
                       && t.Scope == selected.Scope
                       && string.Equals(t.Key, selected.Key, StringComparison.Ordinal),
            });
        }

        Title = "选择设备 / 房间 / 场景";
        NotifyMode();
        ApplyFilter();
        UpdateSubtitle();
    }

    private static Geometry? GlyphForIconTarget(AiIconTarget target)
    {
        if (target.Scope == CustomIconStore.RoomScope) return LookupGeometry("GeoRoom");
        if (target.Scope == CustomIconStore.SceneScope) return LookupGeometry("GeoScene");
        return DeviceIconConverter.For(target.IconKey);
    }

    /// <summary>点位绑定带回的 did（按勾选顺序）。</summary>
    public List<string> SelectedDids => _order
        .Select(key => _all.FirstOrDefault(i => KeyOf(i) == key)?.Device?.Did)
        .Where(did => !string.IsNullOrWhiteSpace(did))
        .Select(did => did!)
        .ToList();

    // ===== 结果 =====

    /// <summary>单选模式的当前选择。</summary>
    public PickerItem? SelectedItem => _all.FirstOrDefault(i => i.IsIn);

    public MijiaDevice? SelectedDevice => _mode == TargetPickerMode.SingleDevice ? SelectedItem?.Device : null;

    /// <summary>搜图换图标模式带回的对象。</summary>
    public AiIconTarget? SelectedIconTarget => _mode == TargetPickerMode.IconTarget ? SelectedItem?.IconTarget : null;

    /// <summary>多选模式带回的控制卡片（默认动作：设备切换 / 场景执行 / 自动化开启）。</summary>
    public List<HotkeyStep> SelectedSteps
    {
        get
        {
            var steps = new List<HotkeyStep>();
            foreach (var key in _order)
            {
                var item = _all.FirstOrDefault(i => KeyOf(i) == key);
                if (item == null) continue;

                var type = TypeOf(item);
                steps.Add(new HotkeyStep
                {
                    Type = type,
                    Kind = DefaultKind(type),
                    Id = IdOf(item),
                    Name = item.Name,
                });
            }

            return steps;
        }
    }

    // ===== 交互 =====

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasQuery));
        ApplyFilter();
        UpdateSubtitle();
    }

    /// <summary>点一张卡片：三种模式三种语义。</summary>
    [RelayCommand]
    private void Toggle(PickerItem? item)
    {
        if (item == null) return;

        switch (_mode)
        {
            case TargetPickerMode.ImmediateCommit:
                if (_group == null) return;
                if (item.IsScene)
                {
                    if (item.IsIn) _group.RemoveScene(item.Scene!);
                    else _group.AddScene(item.Scene!);
                }
                else
                {
                    if (item.IsIn) _group.RemoveDevice(item.Device!);
                    else _group.AddDevice(item.Device!);
                }
                item.IsIn = !item.IsIn;
                UpdateSubtitle();
                break;

            case TargetPickerMode.SingleDevice:
                if (item.Device == null) return;
                foreach (var i in _all) i.IsIn = ReferenceEquals(i, item);
                UpdateSubtitle();
                break;

            case TargetPickerMode.IconTarget:
                foreach (var i in _all) i.IsIn = ReferenceEquals(i, item);
                UpdateSubtitle();
                break;

            default:
                if (item.IsIn)
                {
                    item.IsIn = false;
                    _order.Remove(KeyOf(item));
                }
                else
                {
                    item.IsIn = true;
                    if (!_order.Contains(KeyOf(item))) _order.Add(KeyOf(item));
                }
                UpdateSubtitle();
                break;
        }

        NotifySelection();
    }

    /// <summary>「全部移出」：即时提交模式清空分区；绑定模式清空本次勾选。</summary>
    [RelayCommand]
    private void ClearAll()
    {
        if (_mode == TargetPickerMode.MultipleDevices)
        {
            foreach (var item in _all.Where(i => i.IsIn).ToList()) item.IsIn = false;
            _order.Clear();
            UpdateSubtitle();
            NotifySelection();
            return;
        }

        if (_mode != TargetPickerMode.ImmediateCommit || _group == null) return;

        foreach (var item in _all.Where(i => i.IsIn).ToList())
        {
            if (item.IsScene) _group.RemoveScene(item.Scene!);
            else _group.RemoveDevice(item.Device!);
            item.IsIn = false;
        }

        UpdateSubtitle();
        NotifySelection();
    }

    /// <summary>点分类胶囊：只显示那一组（<paramref name="tab"/> 的分组为空就是「全部」）。</summary>
    public void SelectTab(PickerTab? tab)
    {
        _active = tab?.Group;
        foreach (var t in Tabs) t.IsActive = ReferenceEquals(t.Group, _active);
        RebuildGroups();
    }

    private void NotifyMode()
    {
        OnPropertyChanged(nameof(ShowClearAll));
        OnPropertyChanged(nameof(ClearAllText));
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(ShowConfirm));
        OnPropertyChanged(nameof(ConfirmText));
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(EmptyText));
        NotifySelection();
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectedDevice));
        OnPropertyChanged(nameof(SelectedIconTarget));
        OnPropertyChanged(nameof(SelectedItem));
    }

    private int CountSelection() => _all.Count(i => i.IsIn);

    private void UpdateSubtitle()
    {
        switch (_mode)
        {
            case TargetPickerMode.ImmediateCommit:
            {
                var devices = _group?.Devices.Count ?? 0;
                var scenes = _group?.Scenes.Count ?? 0;
                if (devices + scenes == 0)
                {
                    Subtitle = _emptyImmediateSubtitle;
                    break;
                }

                var parts = new List<string>();
                if (devices > 0) parts.Add($"{devices} 台设备");
                if (scenes > 0) parts.Add($"{scenes} 个场景");
                Subtitle = $"已选 {string.Join(" · ", parts)} · 再点一次可移出";
                break;
            }

            case TargetPickerMode.SingleDevice:
                Subtitle = SelectedItem?.Name is { } name ? $"已选「{name}」，点确定继续" : _emptySubtitle;
                break;

            case TargetPickerMode.IconTarget:
                Subtitle = SelectedItem?.Name is { } picked ? $"已选「{picked}」，点确定继续" : _emptySubtitle;
                break;

            case TargetPickerMode.MultipleDevices:
                Subtitle = _order.Count > 0
                    ? $"{_multiSubtitleBase} · 已选 {_order.Count} 台"
                    : _multiSubtitleBase;
                break;

            default:
                Subtitle = _order.Count > 0
                    ? $"{_multiSubtitleBase} · 已选 {_order.Count} 项"
                    : _multiSubtitleBase;
                break;
        }
    }

    // ===== 分组与筛选 =====

    private void ApplyFilter()
    {
        if (_mode == TargetPickerMode.IconTarget)
        {
            ApplyIconTargetFilter();
            return;
        }

        var q = SearchText.Trim();

        _memberGroupRooms.Clear();
        foreach (var group in _all
                     .Select(i => i.Device)
                     .Where(d => d is { IsGroup: true, GroupMembers.Count: > 0 }))
        {
            var room = (group!.RoomName ?? "").Trim();
            if (room.Length == 0 || room == NoRoom) continue;
            foreach (var memberDid in group.GroupMembers)
            {
                if (!string.IsNullOrWhiteSpace(memberDid))
                    _memberGroupRooms.TryAdd(memberDid, room);
            }
        }

        _rooms.Clear();
        _thirdPartyGroup = null;
        foreach (var g in _all
                     .Where(i => i.Device != null)
                     .Where(i => q.Length == 0
                                 || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                 || RoomOf(i.Device!).Contains(q, StringComparison.OrdinalIgnoreCase))
                     .GroupBy(i => RoomOf(i.Device!))
                     .OrderBy(g => string.Equals(g.Key, NoRoom, StringComparison.Ordinal) ? 1 : 0)
                     .ThenByDescending(g => g.Count())
                     .ThenBy(g => g.Key, StringComparer.CurrentCulture))
        {
            var items = g
                .OrderByDescending(i => i.IsIn)
                .ThenBy(i => i.Device!.Name, StringComparer.CurrentCulture)
                .ToList();
            var group = new PickerGroup(g.Key, items);
            // 「第三方」伪房间单独拎出来，固定排在「全部」之后、其他房间之前
            if (string.Equals(g.Key, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal))
                _thirdPartyGroup = group;
            else
                _rooms.Add(group);
        }

        var scenes = _all
            .Where(i => i.Scene != null)
            .Where(i => q.Length == 0 || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.IsIn)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .ToList();

        // 场景组只要列表里有就留着（搜空了也显示一组空态，和桌面组件弹窗一致）
        _sceneGroup = _all.Any(i => i.Scene != null)
            ? new PickerGroup(SceneGroupTitle, scenes, true)
            : null;

        var systems = _all
            .Where(i => i.System != null)
            .Where(i => q.Length == 0 || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.IsIn)
            .ToList();

        _systemGroup = systems.Count > 0
            ? new PickerGroup(SystemGroupTitle, systems)
            : null;

        _active = null;
        RebuildTabs();
        RebuildGroups();
    }

    /// <summary>搜图换图标：设备按房间分组，房间与场景各合成一组，跟着搜索词过滤。</summary>
    private void ApplyIconTargetFilter()
    {
        var q = SearchText.Trim();
        _rooms.Clear();
        _thirdPartyGroup = null;
        _sceneGroup = null;
        _systemGroup = null;

        var matched = _all
            .Where(i => i.IconTarget != null)
            .Where(i => q.Length == 0
                        || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || i.IconTarget!.KindLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (i.IconTarget.RoomName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var g in matched
                     .Where(i => i.IconTarget!.Scope == CustomIconStore.DeviceScope)
                     .GroupBy(i => string.IsNullOrWhiteSpace(i.IconTarget!.RoomName) ? NoRoom : i.IconTarget!.RoomName!)
                     .OrderBy(g => string.Equals(g.Key, NoRoom, StringComparison.Ordinal) ? 1 : 0)
                     .ThenByDescending(g => g.Count())
                     .ThenBy(g => g.Key, StringComparer.CurrentCulture))
        {
            _rooms.Add(new PickerGroup(g.Key, g.OrderBy(i => i.Name, StringComparer.CurrentCulture)));
        }

        var rooms = matched
            .Where(i => i.IconTarget!.Scope == CustomIconStore.RoomScope)
            .OrderBy(i => i.Name, StringComparer.CurrentCulture)
            .ToList();
        if (rooms.Count > 0) _rooms.Add(new PickerGroup(IconTargetRoomGroupTitle, rooms));

        var scenes = matched
            .Where(i => i.IconTarget!.Scope == CustomIconStore.SceneScope)
            .OrderBy(i => i.Name, StringComparer.CurrentCulture)
            .ToList();
        _sceneGroup = scenes.Count > 0 ? new PickerGroup(SceneGroupTitle, scenes, true) : null;

        _active = null;
        RebuildTabs();
        RebuildGroups();
    }

    private void RebuildTabs()
    {
        Tabs.Clear();
        Tabs.Add(new PickerTab(null, "全部", true));
        if (_thirdPartyGroup != null) Tabs.Add(new PickerTab(_thirdPartyGroup, _thirdPartyGroup.Title, false));
        if (_systemGroup != null) Tabs.Add(new PickerTab(_systemGroup, SystemGroupTitle, false));
        if (_sceneGroup != null) Tabs.Add(new PickerTab(_sceneGroup, _sceneGroup.Title, false));
        foreach (var room in _rooms)
            Tabs.Add(new PickerTab(room, room.Title, false));
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        if (_active is null)
        {
            if (_thirdPartyGroup != null) Groups.Add(_thirdPartyGroup);
            if (_systemGroup != null) Groups.Add(_systemGroup);
            foreach (var room in _rooms) Groups.Add(room);
            if (_sceneGroup != null) Groups.Add(_sceneGroup);
        }
        else
        {
            Groups.Add(_active);
        }

        OnPropertyChanged(nameof(IsEmptyResult));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>
    /// 这台设备在弹窗里的归类房间：灯组成员跟着灯组所在房间走。
    /// 米家房间表里组员的条目常停在旧房间（组已经搬到餐厅、成员还挂在客厅），
    /// 米家 App 的房间里只显示灯组，这里也和它保持一致，免得客厅里冒出餐厅的灯。
    /// </summary>
    private string RoomOf(MijiaDevice device)
    {
        // 多键开关 / 中控屏的按键归属跟着按键自己走（米家给每一路分的房间优先），不跟灯组房间走
        if (!IsSwitchKey(device) &&
            !string.IsNullOrEmpty(device.Did) &&
            _memberGroupRooms.TryGetValue(device.Did, out var groupRoom))
            return groupRoom;
        return string.IsNullOrWhiteSpace(device.RoomName) ? NoRoom : device.RoomName;
    }

    /// <summary>开关 / 中控屏的按键：拆出来的子键、通道卡、带通道的父设备。</summary>
    private static bool IsSwitchKey(MijiaDevice device)
        => device.IsChannelCard || device.IsSplitChild || device.Channels.Count > 0 || device.IsSwitchDevice;

    /// <summary>设备大类名（卡片副标题）。房间已经在分组标题上了，副标题改显示类别才有信息量。</summary>
    internal static string CategoryOf(MijiaDevice device)
    {
        switch (device.IconKey)
        {
            case "light": return "灯光";
            case "switch": return "开关";
            case "socket": return "插座";
            case "curtain": return "窗帘";
            case "window": return "开窗器";
            case "ac": return "空调";
        }
        return device.IsSpeaker ? "音箱" : "设备";
    }

    /// <summary>设备按卡片标识认人（did / did#siid），场景按 scene_id，系统入口按内置 id。</summary>
    private static string IdOf(PickerItem item) => item.System?.Id ?? item.Device?.CardKey ?? item.Scene?.Scene.SceneId ?? "";

    private static string KeyOf(PickerItem item) => $"{TypeOf(item)}:{IdOf(item)}";

    private static HotkeyTargetType TypeOf(PickerItem item)
    {
        if (item.System != null) return HotkeyTargetType.System;
        return item.Device != null ? HotkeyTargetType.Device : HotkeyTargetType.Scene;
    }

    private static HotkeyActionKind DefaultKind(HotkeyTargetType type) => type switch
    {
        HotkeyTargetType.Scene => HotkeyActionKind.RunScene,
        HotkeyTargetType.System => HotkeyActionKind.OpenEntry,
        _ => HotkeyActionKind.ToggleDevice,
    };

    /// <summary>系统入口的图标直接借 Icons.axaml 里的几何资源，和标题栏 / 托盘用的是同一套线稿。</summary>
    private static Geometry? LookupGeometry(string key)
        => Application.Current?.TryGetResource(key, ThemeVariant.Default, out var value) == true
            ? value as Geometry
            : null;
}

/// <summary>快捷键「选择控制目标」的入参。</summary>
public sealed class HotkeyTargetPickerRequest
{
    public List<MijiaDevice> Devices { get; init; } = new();
    public List<SceneCardItem> SceneCandidates { get; init; } = new();

    /// <summary>打开弹窗时要预先勾上的目标 id（did / scene_id），顺序即已选顺序。</summary>
    public List<string> SelectedIds { get; init; } = new();

    public string FooterHint { get; init; } = "确定后回到编辑卡，再逐张选择打开 / 关闭 / 执行";
}

/// <summary>弹窗里的一条设备或场景：点整卡即切换选中，选中态由卡面底色、描边与名称色表达。</summary>
public partial class PickerItem : ObservableObject
{
    public MijiaDevice? Device { get; init; }

    public SceneCardItem? Scene { get; init; }

    /// <summary>内置系统入口（主界面 / 托盘菜单 / 监控大屏 / 小爱同学）。</summary>
    public HotkeySystemEntries.Entry? System { get; init; }

    /// <summary>系统入口的线稿图标；从全局几何资源取，取不到就不画。</summary>
    public Geometry? SystemIcon { get; init; }

    public bool IsScene => Scene != null;

    public bool IsSystem => System != null;

    /// <summary>选对象入口（仅搜图换图标模式）：要设成图标的对象，决定卡片预览与选中结果。</summary>
    public AiIconTarget? IconTarget { get; init; }

    /// <summary>图标对象当前用的图（真机图 / 自定义图标）；没有就画线稿。</summary>
    public IImage? IconTargetImage { get; init; }

    /// <summary>图标对象没有现成图片时的兜底线稿。</summary>
    public Geometry? IconTargetGlyph { get; init; }

    public bool IsIconTarget => IconTarget != null;

    public bool HasIconTargetImage => IconTargetImage != null;

    /// <summary>设备头像是网络图：图标与占位几何二选一，场景卡两者都不显示（走场景自带图标）。</summary>
    public bool HasPhoto => Device?.Icon != null;

    public bool HasGlyph => Device is { Icon: null };

    /// <summary>设备用户自定义图优先，显示时盖住真机图 / 矢量图标。</summary>
    public bool HasCustomIcon => Device?.HasCustomIcon == true;

    /// <summary>卡片名称：按键卡用「键名 · 父设备」，和首页卡片保持一致。</summary>
    public string Name => System?.Name ?? Scene?.Name ?? Device?.CardName ?? IconTarget?.Label ?? "";

    /// <summary>设备已离线：卡片右侧摆「离线」角标、名称压暗；场景 / 系统入口没有这个状态。</summary>
    public bool IsOffline => Device is { IsOnline: false };

    /// <summary>卡片副标题：设备类别 / 场景 / 系统（房间已经做成分组标题了，副标题再写房间是重复信息）。</summary>
    public string Category => IconTarget != null
        ? IconTarget.KindLabel
        : System != null
            ? TargetPickerVm.SystemGroupTitle
            : Scene != null
                ? TargetPickerVm.SceneGroupTitle
                : TargetPickerVm.CategoryOf(Device!);

    [ObservableProperty] private bool _isIn;
}

/// <summary>顶部分类直达条上的一枚胶囊。<see cref="Group"/> 为 null 表示「全部」。</summary>
public partial class PickerTab : ObservableObject
{
    public PickerTab(PickerGroup? group, string title, bool isActive)
    {
        Group = group;
        Title = title;
        _isActive = isActive;
    }

    public PickerGroup? Group { get; }

    public string Title { get; }

    [ObservableProperty] private bool _isActive;
}

/// <summary>一个分组（标题 = 房间名 / 场景 + 该组的卡片）。</summary>
public sealed class PickerGroup
{
    public PickerGroup(string title, IEnumerable<PickerItem> items, bool isScene = false)
    {
        Title = title;
        Items = new ObservableCollection<PickerItem>(items);
        IsScene = isScene;
    }

    public string Title { get; }

    public bool IsScene { get; }

    public ObservableCollection<PickerItem> Items { get; }

    public string CountText => Items.Count.ToString();
}
