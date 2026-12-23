// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;

namespace MiHomeHub.Models;

/// <summary>房间筛选芯片：可选中，选中态由 VM 统一维护；每个房间按名称匹配一枚图标 key。</summary>
public sealed partial class RoomChip : ObservableObject
{
    public RoomChip(string name)
    {
        Name = name;
        IconKey = ResolveIcon(name);
        _customIcon = CustomIconStore.Get(CustomIconStore.RoomScope, name);
    }

    public string Name { get; }

    /// <summary>「全部」是伪房间，固定在第一行：不参与拖拽排序，悬停也不亮抓手指柄。</summary>
    public bool IsLocked => Name == "全部";

    /// <summary>图标 key，对应 Assets/Nav/&lt;key&gt;.svg，见 <see cref="Services.NavIcons"/>。</summary>
    public string IconKey { get; }

    /// <summary>用户给这个房间设的自定义图标；null = 用按房间名匹配的默认图标。</summary>
    [ObservableProperty] private CustomIcon? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;

    /// <summary>侧栏导航行模板的 Tag：把默认 key 与自定义图标打包给转换器判断显示哪一套。</summary>
    public NavIconRef IconTag => new() { Key = IconKey, Custom = CustomIcon };

    /// <summary>默认 SVG / 细线图标的不透明度：有自定义图标时整组隐到 0，让位给用户那张图。</summary>
    public double DefaultIconOpacity => HasCustomIcon ? 0 : 1;

    partial void OnCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(IconTag));
        OnPropertyChanged(nameof(DefaultIconOpacity));
    }

    /// <summary>设置弹窗改完图标后从存储里重新取一枚（存储事件统一走这里刷新）。</summary>
    public void ReloadCustomIcon() =>
        CustomIcon = CustomIconStore.Get(CustomIconStore.RoomScope, Name);

    [ObservableProperty] private bool _isSelected;

    /// <summary>
    /// 这个房间里还有灯开着（在线且开，与首页「灯光」统计卡同一口径）：
    /// 侧栏在房间名右侧点亮一枚小灯泡，一眼看出哪个房间忘了关灯。
    /// 伪房间「全部」永不点亮 —— 它不指某一间房。
    /// </summary>
    [ObservableProperty] private bool _hasLightOn;

    /// <summary>按房间名关键词匹配图标，覆盖米家返回的常见房型命名。</summary>
    internal static string ResolveIcon(string name)
    {
        if (Has(name, "全部", "全屋", "所有", "整个"))
            return "house";

        // 顺序敏感：先匹配「洗手间」再匹配「洗手区」等高相似词。
        if (Has(name, "洗手间", "卫生间", "主卫", "次卫", "客卫", "公卫", "厕所", "马桶", "卫浴", "淋浴"))
            return "shower";
        if (Has(name, "浴室", "浴缸"))
            return "tub";
        if (Has(name, "洗手", "盥洗", "洗漱", "台盆"))
            return "sink";
        if (Has(name, "洗衣"))
            return "washer";
        if (Has(name, "厨", "灶"))
            return "pot";
        if (Has(name, "餐"))
            return "dining";
        if (Has(name, "茶"))
            return "cup";
        if (Has(name, "客厅", "起居", "会客", "大厅"))
            return "sofa";
        if (Has(name, "书", "阅读", "办公", "学习"))
            return "book";
        if (Has(name, "卧", "儿童房", "小孩房", "男孩", "女孩", "宝宝", "亲子", "老人房", "客房", "保姆", "婴儿房", "睡"))
            return "bed";
        if (Has(name, "阳台", "露台", "阳光房"))
            return "balcony";
        if (Has(name, "飘窗", "窗"))
            return "window";
        if (Has(name, "衣帽", "更衣", "衣柜", "衣橱"))
            return "hanger";
        if (Has(name, "储", "杂", "仓库", "家政", "设备间", "机房", "配电"))
            return "box";
        if (Has(name, "影音", "影院", "娱乐", "游戏", "视听", "电竞", "直播"))
            return "screen";
        if (Has(name, "健身", "运动", "瑜伽"))
            return "dumbbell";
        if (Has(name, "车库", "车位", "停车"))
            return "car";
        if (Has(name, "花园", "庭院", "院子", "菜园", "天井", "中庭"))
            return "plant";
        if (Has(name, "楼梯", "台阶", "阁楼", "夹层", "地下室"))
            return "stairs";
        if (Has(name, "玄关", "门厅", "门口", "入户", "走廊", "过道", "前厅", "门廊", "门斗", "过厅"))
            return "door";
        // 认不出具体空间时给通用房间图标，别和「全屋」的房子混在一起
        return "room";
    }

    private static bool Has(string name, params string[] keys) =>
        keys.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 统计弹窗（全屋灯光 / 窗帘 / 空调 / 离线）顶部的房间页签。
/// 只在这一个弹窗里表达选中态，和侧栏房间 chip 互不干扰；「全部」是伪房间，固定排第一。
/// </summary>
public sealed partial class StatRoomTab : ObservableObject
{
    public StatRoomTab(string name) => Name = name;

    public string Name { get; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>这个房间里还有灯开着：页签文字下方亮一横亮黄短线，一眼看出哪间房忘了关灯；「全部」在任意房间亮灯时也点亮。</summary>
    [ObservableProperty] private bool _hasLightOn;
}

/// <summary>一次「换图标」请求：房间按名称、场景按 scene_id、设备按 did，Label 用作弹窗标题。</summary>
/// <param name="FromEditor">true = 从场景编辑弹窗里发起；独立场景窗要用自己的窗口当宿主，主窗口据此让路。</param>
/// <param name="CurrentIcon">对象当前显示的图标（没有自定义图标时用来铺弹窗预览，不再只显示占位图）。</param>
public sealed record CustomIconTarget(string Scope, string Key, string Label, bool FromEditor = false,
    string? Description = null, IImage? CurrentIcon = null)
{
    public bool IsRoom => Scope == CustomIconStore.RoomScope;
    public bool IsDevice => Scope == CustomIconStore.DeviceScope;
}

/// <summary>侧栏导航行 Tag 的图标识描述：默认 key + 可选的自定义图标。
/// 转换器同时兼容裸字符串（首页 / 智能 / 快捷键那三行仍直接写 key）。</summary>
public sealed class NavIconRef
{
    public required string Key { get; init; }
    public CustomIcon? Custom { get; init; }
}

/// <summary>标题栏家庭下拉项：一次 homelist 拉取后固定，选中后按 Id 重拉该家庭设备。</summary>
public sealed partial class HomeOption : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required long Uid { get; init; }

    /// <summary>当前展示中的家庭，驱动下拉菜单勾选态。</summary>
    [ObservableProperty] private bool _isSelected;
}

/// <summary>本机记住的米家账号（家庭浮层里的一枚头像位）：头像 + 昵称，点一枚切过去。</summary>
public sealed partial class AccountOption : ObservableObject
{
    public required string Uid { get; init; }
    public string NickName { get; init; } = "";
    public string AvatarUrl { get; init; } = "";

    /// <summary>行尾的「＋ 登录」占位：不是真账号，点了只是打开扫码登录。</summary>
    public bool IsAdd { get; init; }

    /// <summary>正在使用的账号，驱动外圈描边与右下绿点。</summary>
    [ObservableProperty] private bool _isCurrent;

    [ObservableProperty] private Bitmap? _avatar;

    public bool HasAvatar => Avatar is not null;

    partial void OnAvatarChanged(Bitmap? value) => OnPropertyChanged(nameof(HasAvatar));

    /// <summary>名片还没取回来时不留空行：用「米家账号」兜底。</summary>
    public string DisplayName => IsAdd ? "登录" : string.IsNullOrWhiteSpace(NickName) ? "米家账号" : NickName.Trim();
}

/// <summary>下拉项的最小契约：OptionPicker 只认这几样，规格下拉项（SpecOptionVm）也能直接当选项用。</summary>
public interface IPickOption
{
    string Label { get; }

    /// <summary>触发器上的短文案：列表里仍用完整 Label，窄处触发器可用更短的说法，没有就用 Label。</summary>
    string TriggerLabel => Label;
    object Value { get; }
    bool IsSelected { get; set; }

    /// <summary>行尾的弱色补充文字（如音箱所在房间），没有就不占位。</summary>
    string? Meta { get; }

    /// <summary>多选模式下这一行右侧要不要摆多选框：选项多于一项时才出现（只有一台设备没有「选哪几台」可言）。</summary>
    bool ShowCheck { get; set; }

    /// <summary>多选下拉里被点行身选作「当前值来源」的那一项（单选），只做标示、不改多选勾选。</summary>
    bool IsPrimary { get; set; }

    /// <summary>多选下拉里的「空串＝默认项」口径用；不参与这项语义的实现默认全选。</summary>
    bool IsDefaultOn => true;

    /// <summary>选项对应的设备是否在线。非设备选项不实现时默认在线，不摆离线标注。</summary>
    bool IsOnline => true;
}

/// <summary>自绘下拉项：Value 是与调用方状态直接比对的任意值（bool、字符串…）。</summary>
public sealed partial class OptionItem : ObservableObject, IPickOption
{
    public required string Label { get; init; }
    public required object Value { get; init; }

    /// <summary>触发器上的短文案（可选）：不设就跟列表里一样用 Label。</summary>
    public string? ShortLabel { get; init; }
    public string TriggerLabel => string.IsNullOrEmpty(ShortLabel) ? Label : ShortLabel;

    /// <summary>见 <see cref="IPickOption.Meta"/>：同名的设备靠它区分。</summary>
    public string? Meta { get; init; }

    /// <summary>
    /// 这一项对应的设备。在线状态直接读它，不另存快照 ——
    /// 候选只在设备列表刷新时重建，而轮询会随时改 Online，存快照会让下拉显示成掉线前的旧状态。
    /// </summary>
    public MijiaDevice? Device { get; init; }

    /// <summary>这一项对应的设备是否在线（不是设备的选项恒为 true）：离线的在行尾标「离线」。</summary>
    public bool IsOnline => Device is null || Device.IsOnline;

    /// <summary>
    /// 多选下拉在「全部叠加」这种默认口径下，这一项算不算勾上。
    /// 用电 / 用水 / 用气只叠加本家庭的设备，其他家庭的设备默认不勾。
    /// </summary>
    public bool IsDefaultOn { get; init; } = true;

    /// <summary>当前选中项，由 OptionPicker 统一维护，驱动浮层的柔色底。</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>多选时行尾是否摆多选框，由 OptionPicker 按选项数量统一开关。</summary>
    [ObservableProperty] private bool _showCheck;

    /// <summary>被点行身选中作为大数字当前值来源的那一项。</summary>
    [ObservableProperty] private bool _isPrimary;

    /// <summary>选项自带的图形图标（异步取回来后更新，图标网格的格子会跟着换）。</summary>
    [ObservableProperty] private Bitmap? _icon;

    /// <summary>选项自带的线性图标（没有图形图标时才画）。</summary>
    [ObservableProperty] private Geometry? _iconGeometry;
}

/// <summary>首页按房间分组的设备区块。</summary>
public sealed partial class DeviceGroup : ObservableObject
{
    public required string Name { get; init; }
    public required int Total { get; init; }

    /// <summary>这一组里当前上屏的卡片（已按手动顺序 / 名称排好）。拖拽排序直接 Move 这一份，UI 增量跟随。</summary>
    public required ObservableCollection<MijiaDevice> Items { get; init; }
    public string TitleText => $"{Name} · {Items.Count} 台设备";

    /// <summary>跨房间拖走 / 拖进设备后卡片数变了：标题上的「N 台设备」要跟着改。</summary>
    public void NotifyDeviceCountChanged() => OnPropertyChanged(nameof(TitleText));

    /// <summary>房间图标 key：与侧栏房间同一套匹配规则，标题左侧显示的图标因此两处一致。</summary>
    public string IconKey => RoomChip.ResolveIcon(Name);

    /// <summary>用户给这个房间设的自定义图标；null = 继续用默认线性图标。</summary>
    [ObservableProperty] private CustomIcon? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;

    /// <summary>默认图标的不透明度：有自定义图标时隐到 0。</summary>
    public double DefaultIconOpacity => HasCustomIcon ? 0 : 1;

    partial void OnCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(DefaultIconOpacity));
    }

    /// <summary>自定义图标变更后同步到首页这一组标题。</summary>
    public void ReloadCustomIcon() =>
        CustomIcon = CustomIconStore.Get(CustomIconStore.RoomScope, Name);

    /// <summary>该房间是否展开：点标题行切换，收起后卡片全部让位，只留一行标题。</summary>
    [ObservableProperty] private bool _isExpanded = true;

    /// <summary>
    /// 这个房间里还亮着的灯数（在线且开，与侧栏小灯泡、「灯光」统计卡同一口径）。
    /// 首页房间标题据此显示「N 盏灯亮着」和「一键全关」；为 0 时整组收起不占位。
    /// </summary>
    [ObservableProperty] private int _lightOnCount;

    public bool HasLightOn => LightOnCount > 0;

    public string LightOnText => $"{LightOnCount} 盏灯亮着";

    /// <summary>
    /// 这间屋里在线的灯一共几盏（与亮灯数同一口径，只是不筛开关态）。
    /// 「一键全开」据此出现：还有灯没开才给这个入口，全开着就不重复摆。
    /// </summary>
    [ObservableProperty] private int _lightTotalCount;

    public bool HasLight => LightTotalCount > 0;

    public bool HasLightOff => LightTotalCount > LightOnCount;

    partial void OnLightOnCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasLightOn));
        OnPropertyChanged(nameof(LightOnText));
        OnPropertyChanged(nameof(HasLightOff));
    }

    partial void OnLightTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasLight));
        OnPropertyChanged(nameof(HasLightOff));
    }

    /// <summary>房间卡片区是否可见（收起时整块不参与布局）。</summary>
    public bool ItemsVisible => IsExpanded;
    /// <summary>折叠箭头角度：展开朝下（0），收起朝右（-90），与「已隐藏」区一致。</summary>
    public double ChevronAngle => IsExpanded ? 0 : -90;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ItemsVisible));
        OnPropertyChanged(nameof(ChevronAngle));
    }
}

/// <summary>场景卡包装：按名称关键词分配装饰色与图标（米家接口不返回这些）。</summary>
public sealed partial class SceneCardItem : ObservableObject
{
    public required MijiaScene Scene { get; init; }
    public string Name => Scene.Name;

    public bool IsAutomation => Scene.IsAutomation;

    /// <summary>有没有可退回的上一版：本地版本历史里有记录才把右键菜单那一项露出来。</summary>
    public bool CanUndo => SceneVersionStore.Has(Scene.HomeId, Scene.SceneId);

    /// <summary>卡片主说明：自动化优先展示触发条件，手动场景展示动作摘要。</summary>
    public string Summary => IsAutomation
        ? (string.IsNullOrWhiteSpace(Scene.TriggerSummary) ? Scene.ActionSummary : Scene.TriggerSummary)
        : Scene.ActionSummary;

    /// <summary>卡片次说明：自动化补充动作摘要，手动场景补充动作条数。</summary>
    public string Detail => IsAutomation
        ? Scene.ActionSummary
        : (Scene.ActionCount > 0 ? $"{Scene.ActionCount} 个动作" : "无动作");

    /// <summary>启停态（自动化可切换；切换时先乐观更新，失败回滚）。</summary>
    [ObservableProperty] private bool _isEnabled;

    /// <summary>设备详情里的角色标签（触发 / 控制），列表页为空表示不显示。</summary>
    [ObservableProperty] private string _roleText = "";
    public bool HasRole => !string.IsNullOrEmpty(RoleText);

    partial void OnRoleTextChanged(string value) => OnPropertyChanged(nameof(HasRole));

    public required Geometry Icon { get; init; }

/// <summary>用户给这条场景设的自定义图标；null = 用米家图标或按名称匹配的默认线性图标。</summary>
    [ObservableProperty] private CustomIcon? _customIcon;

    /// <summary>米家云端图标（icon_url）解码后的位图；本地自定义图标优先于它。</summary>
    [ObservableProperty] private Bitmap? _miIcon;

    /// <summary>本地语音别名（写进云端 voice_alias）：场景页搜索也会匹配这些词。</summary>
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();

    /// <summary>米家设置里显式关掉「显示在全屋页」：首页快捷场景不再列出（场景页仍能看到）。</summary>
    public bool HiddenFromHomeQuick { get; init; }

    /// <summary>米家设置里「显示在房间页」勾选的房间 id：房间页按它列出这条场景。</summary>
    public IReadOnlyList<string> RoomIds { get; init; } = Array.Empty<string>();

    /// <summary>米家设置里「执行结果通知」：开着时在本软件执行后弹桌面结果提示。</summary>
    public bool EnablePush { get; init; } = true;

    public bool HasCustomIcon => CustomIcon is not null;

public bool HasMiIcon => MiIcon is not null;

    /// <summary>有没有可显示的米家预设图标（本地自定义图标会盖住它）。</summary>
    public bool ShowMiIcon => MiIcon is not null && CustomIcon is null;

    /// <summary>默认线性图标的不透明度：有自定义图标或米家模板图时隐到 0。</summary>
    public double DefaultIconOpacity => HasCustomIcon || HasMiIcon ? 0 : 1;

    partial void OnCustomIconChanged(CustomIcon? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(ShowMiIcon));
        OnPropertyChanged(nameof(DefaultIconOpacity));
    }

/// <summary>自动化卡片下方的图标链：左边触发设备，箭头右边动作设备（米家 App 同款表达）。</summary>
    public ObservableCollection<SceneIconTag> TriggerTags { get; } = new();
    public ObservableCollection<SceneIconTag> ActionTags { get; } = new();

    /// <summary>动作图标超过上限时显示省略号。</summary>
    [ObservableProperty] private bool _actionMore;

    public bool HasActionTags => ActionTags.Count > 0;

    /// <summary>
    /// 按当前设备清单（含真机图）重建图标链。设备图是异步加载的，拿到图后调用方会再刷一次；
    /// 找不到设备时按设备名匹配本地线性图标兜底。
    /// </summary>
    public void RebuildIconChain(Func<string?, string?, MijiaDevice?>? resolve = null)
    {
        TriggerTags.Clear();
        ActionTags.Clear();
        ActionMore = false;
        if (!IsAutomation)
        {
            OnPropertyChanged(nameof(HasActionTags));
            return;
        }

        resolve ??= (_, _) => null;

        // 触发侧：设备触发用设备图，定时用时钟，其余按名称画线性图标；同设备只画一枚
        var seenTriggerDids = new List<string>();
        foreach (var t in Scene.Triggers)
        {
            if (TriggerTags.Count >= 2) break;
            if (string.Equals(t.Src, "device", StringComparison.Ordinal))
            {
                var did = t.DeviceDid;
                if (!string.IsNullOrWhiteSpace(did) && seenTriggerDids.Any(x => MijiaScene.SameDid(x, did))) continue;
                if (!string.IsNullOrWhiteSpace(did)) seenTriggerDids.Add(did);
                var name = string.IsNullOrWhiteSpace(t.Extra?.DeviceName) ? t.Name : t.Extra!.DeviceName!;
                var device = resolve(did, name);
                TriggerTags.Add(MakeTag(device, device?.Name ?? name, t.DisplayText));
            }
            else if (string.Equals(t.Src, "timer", StringComparison.Ordinal))
            {
                TriggerTags.Add(MakeGlyphTag(SceneIcons.TimerSpec, t.DisplayText));
            }
            else
            {
                TriggerTags.Add(MakeTag(t.Name, t.DisplayText));
            }
        }
        if (TriggerTags.Count == 0)
            TriggerTags.Add(MakeTag(Name, Name));

        // 动作侧：同一台设备只画一枚，最多摆 3 枚，多出来的用省略号
        const int maxActions = 3;
        var allActions = new List<SceneIconTag>();
        var seenActionDids = new List<string>();

        void AddDeviceAction(string? did, string? name)
        {
            if (!string.IsNullOrWhiteSpace(did))
            {
                if (seenActionDids.Any(x => MijiaScene.SameDid(x, did))) return;
                seenActionDids.Add(did);
            }
            var device = resolve(did, name);
            var label = device?.Name is { Length: > 0 } dn ? dn : (string.IsNullOrWhiteSpace(name) ? "设备" : name!);
            allActions.Add(MakeTag(device, label, label));
        }

        foreach (var a in Scene.Actions)
        {
            // 执行另一条场景
            if (a.Type == 2 || !string.IsNullOrEmpty(a.Payload?.SceneId))
            {
                var nested = a.Nested?.SceneName;
                allActions.Add(MakeTag(nested ?? "场景",
                    string.IsNullOrEmpty(nested) ? "执行场景" : $"执行「{nested}」"));
                continue;
            }

            var p = a.Payload;
            if (a.Type == 4 && a.FilterDids.Count > 0)
            {
                foreach (var did in a.FilterDids) AddDeviceAction(did, null);
                continue;
            }

            var targetDid = a.TargetDid ?? a.ActionRef?.Did ?? a.Writes.FirstOrDefault()?.Did;
            if (!string.IsNullOrWhiteSpace(targetDid) || !string.IsNullOrWhiteSpace(p?.DeviceName))
            {
                AddDeviceAction(targetDid, p?.DeviceName);
                continue;
            }

            // 手机通知 / 播报这类无设备动作：按动作名兜底画彩色图标
            var label2 = string.IsNullOrWhiteSpace(a.Name) ? a.DisplayText : a.Name;
            allActions.Add(MakeTag(label2, label2));
        }

        foreach (var tag in allActions.Take(maxActions)) ActionTags.Add(tag);
        ActionMore = allActions.Count > maxActions;
        OnPropertyChanged(nameof(HasActionTags));
    }

    private static SceneIconTag MakeTag(MijiaDevice? device, string? name, string tip)
    {
        IImage? image = device?.CustomIcon?.Image ?? (IImage?)device?.Icon;
        // 真机图透明留白很大，裁紧后小图标才看得清、也居中
        if (image is Bitmap bmp) image = SceneIconService.Tighten(bmp);
        var spec = SceneIcons.SpecFor(name ?? tip);
        return new SceneIconTag
        {
            Image = image,
            Glyph = spec.Glyph,
            TileBrush = new SolidColorBrush(spec.Accent),
            Tip = tip
        };
    }

    private static SceneIconTag MakeTag(string name, string tip) =>
        MakeGlyphTag(SceneIcons.SpecFor(name), tip);

    private static SceneIconTag MakeGlyphTag(SceneIcons.SceneIconSpec spec, string tip) => new()
    {
        Glyph = spec.Glyph,
        TileBrush = new SolidColorBrush(spec.Accent),
        Tip = tip
    };

    /// <summary>异步取米家模板图标，取到后贴到卡片上；取不到就保持本地线性图标。</summary>
    private void LoadMiIcon()
    {
        var url = Scene.IconUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        _ = Task.Run(async () =>
        {
            var bmp = await SceneIconService.GetAsync(url);
            if (bmp is null) return;
            await Dispatcher.UIThread.InvokeAsync(() => MiIcon = bmp);
        });
    }

    partial void OnMiIconChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasMiIcon));
        OnPropertyChanged(nameof(ShowMiIcon));
        OnPropertyChanged(nameof(DefaultIconOpacity));
    }

    /// <summary>自定义图标变更后从存储重取；各列表持有的是同一批实例，一次刷新全局生效。</summary>
    public void ReloadCustomIcon() =>
        CustomIcon = CustomIconStore.Get(CustomIconStore.SceneScope, Scene.SceneId);

    /// <summary>卡片右上光晕渐变（场景色低透明度）。</summary>
    public required IBrush GlowBrush { get; init; }
    public required IBrush IconBgBrush { get; init; }
    public required IBrush IconFgBrush { get; init; }
    [ObservableProperty] private bool _isRunning;

    /// <summary>在设备维度（抽屉 / 按设备分组）里绑定的设备 did；null 表示整条场景视角。</summary>
    [ObservableProperty] private string? _targetDid;

    /// <summary>能否「只执行本机动作」：绑定了设备，且场景里确有可直接下发的属性写入。</summary>
    public bool CanRunOnDevice => TargetDid != null && Scene.CanExecuteOnDevice(TargetDid);

    /// <summary>本机在这条场景里可下发的属性条数（按钮提示用）。</summary>
    public int DeviceActionCount => TargetDid == null ? 0 : Scene.WritableCountForDevice(TargetDid);

    public string DeviceRunTip => DeviceActionCount > 0
        ? $"只执行本机 {DeviceActionCount} 项动作"
        : "只执行本机动作";

    partial void OnTargetDidChanged(string? value)
    {
        OnPropertyChanged(nameof(CanRunOnDevice));
        OnPropertyChanged(nameof(DeviceActionCount));
        OnPropertyChanged(nameof(DeviceRunTip));
    }

    private static readonly string[] Palette =
    {
        "#9FA8FF", "#7FABFF", "#C7BFFF", "#818CF8", "#FCD34D",
        "#F87171", "#4ADE80", "#22D3EE", "#A78BFA"
    };

    private static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    public static SceneCardItem Wrap(MijiaScene scene, int index)
    {
        var hex = Palette[index % Palette.Length];
        var color = Color.Parse(hex);
        var glow = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(color, 0x33), 0),
                new GradientStop(Alpha(color, 0x14), 0.5),
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 1)
            }
        };
var settings = scene.Raw is { } raw ? SceneDraftFactory.ReadManualSettings(raw) : null;
        var hiddenFromHome = scene.Raw?["common_use"] is JsonValue whole
                             && whole.TryGetValue<bool>(out var wholeEnabled)
                             && !wholeEnabled;
        var card = new SceneCardItem
        {
            Scene = scene,
            IsEnabled = scene.Enable,
            Icon = SceneIconFor(scene.Name),
            CustomIcon = CustomIconStore.Get(CustomIconStore.SceneScope, scene.SceneId),
            Aliases = settings?.Aliases ?? Array.Empty<string>(),
            HiddenFromHomeQuick = hiddenFromHome,
            RoomIds = settings?.RoomIds ?? Array.Empty<string>(),
            EnablePush = settings?.EnablePush ?? true,
            GlowBrush = glow,
            IconBgBrush = new SolidColorBrush(Alpha(color, 0x26)),
            IconFgBrush = new SolidColorBrush(color)
        };
card.LoadMiIcon();
        return card;
    }

    // 默认线稿统一由 SceneIcons 出：列表卡片 / 首页快捷场景 / 桌面分区 / 编辑弹窗预览同源，
    // 换图、改名后两处画法仍然一致，不会出现「列表一种、弹窗另一种」。
    public static Geometry SceneIconFor(string name) => SceneIcons.For(name);
}

/// <summary>自动化卡片图标链上的一枚：有真机图 / 自定义图就画图，否则画米家风格的彩色圆角图标。</summary>
public sealed class SceneIconTag
{
    public IImage? Image { get; init; }
    public required Geometry Glyph { get; init; }
    public IBrush TileBrush { get; init; } = Brushes.Gray;
    public string Tip { get; init; } = "";
    public bool HasImage => Image is not null;
}

/// <summary>
/// 智能页自动化分组：按触发方式把几十条自动化收成几段，组头可点收起。
/// 组内卡片仍是同一批 <see cref="SceneCardItem"/> 实例，图标、启停态与编辑器都不受影响。
/// </summary>
public sealed partial class AutomationGroup : ObservableObject
{
    /// <summary>分组标识（枚举名）：收起状态按它记，刷新 / 搜索重建时沿用。</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    public ObservableCollection<SceneCardItem> Items { get; } = new();

    [ObservableProperty] private bool _isCollapsed;

    public int Count => Items.Count;

    public string CountText => Items.Count.ToString();

    public bool IsExpanded => !IsCollapsed;

    /// <summary>折叠箭头的旋转角：收起时指向右（-90），展开时朝下（0）。</summary>
    public double ChevronAngle => IsCollapsed ? -90 : 0;

    partial void OnIsCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ChevronAngle));
    }
}

/// <summary>环境概览明细里的一行读数（设备名 + 房间 + 「26.5℃ 48%」）。</summary>
public sealed class EnvReadingItem
{
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    /// <summary>主读数：优先温度，没有温度时退回湿度。</summary>
    public required string Value { get; init; }
    /// <summary>次要读数：温湿度同时存在时补湿度，其余情况为空。</summary>
    public string Extra { get; init; } = "";
}

/// <summary>环境概览明细里的一条耗材（跨设备的滤芯/刷头汇总）。</summary>
public sealed class ConsumableItem
{
    public required string DeviceName { get; init; }
    public required string Desc { get; init; }
    public required string ValueText { get; init; }
    /// <summary>0–100 的余量，未知为 -1；用于「不足的排前面、低的更靠前」排序。</summary>
    public int Percent { get; init; } = -1;
    public bool IsLow { get; init; }
    /// <summary>行内进度条填充宽度：固定 92px 轨道按百分比取宽，圆角由两端 Border 自己画，不走 ProgressBar 模板。</summary>
    public double BarWidth => Percent < 0 ? 0 : Math.Clamp(Percent, 0, 100) * 92.0 / 100.0;
}

/// <summary>「数据看板」编辑弹窗里的一行：一张卡的两个去处——首页看板、桌面组件。
/// 界面只改 <see cref="IsOn"/> / <see cref="IsOnDesktop"/>，落盘与重算交回 ViewModel 的回调，各卡不直接碰设置。</summary>
public sealed partial class TrendCardOptionItem : ObservableObject
{
    private readonly Action<TrendCardOptionItem>? _onToggled;
    private readonly Action<TrendCardOptionItem>? _onDesktopToggled;
    private bool _mute;
    private bool _muteDesktop;

    public TrendCardOptionItem(string key, string title, string desc,
        Action<TrendCardOptionItem>? onToggled = null,
        Action<TrendCardOptionItem>? onDesktopToggled = null,
        string? missingText = null)
    {
        Key = key;
        Title = title;
        Desc = desc;
        _onToggled = onToggled;
        _onDesktopToggled = onDesktopToggled;
        _missingText = missingText;
    }

    private readonly string? _missingText;

    /// <summary>设置里认的键：temp / hum / power / water / gas / tds。</summary>
    public string Key { get; }

    public string Title { get; }

    /// <summary>这张卡到底画的是什么，一句话说明。</summary>
    public string Desc { get; }

    /// <summary>家里有没有能给这张卡提供读数的设备；没有也照样铺，首页和桌面都显示示例数据。</summary>
    [ObservableProperty] private bool _hasDevice;

    /// <summary>弹窗里据此在卡下留一句说明：设备卡是「暂无设备 · 显示示例数据」，电网卡是「未登录电网 · 显示示例数据」。</summary>
    public string MissingText => _missingText ?? "暂无设备 · 显示示例数据";

    /// <summary>没有对应设备 / 账号时提示一句：此时卡片铺的是示例数据。</summary>
    public bool IsMissingDevice => !HasDevice;

    partial void OnHasDeviceChanged(bool value) => OnPropertyChanged(nameof(IsMissingDevice));

    /// <summary>首页看板整块被隐藏时，「首页」开关先停用：点了也看不见，不如直接说清楚。</summary>
    [ObservableProperty] private bool _homeEnabled = true;

    /// <summary>是否出现在首页（和开关 TwoWay 绑定）。</summary>
    [ObservableProperty] private bool _isOn;

    /// <summary>是否已经放到桌面组件（独立开关，和首页显隐互不影响）。</summary>
    [ObservableProperty] private bool _isOnDesktop;

    partial void OnIsOnChanged(bool value)
    {
        if (_mute) return;
        _onToggled?.Invoke(this);
    }

    partial void OnIsOnDesktopChanged(bool value)
    {
        if (_muteDesktop) return;
        _onDesktopToggled?.Invoke(this);
    }

    /// <summary>打开弹窗时同步一次已有选择：静默改值，不触发回调（否则会把「跟随设备」固化成手动选择）。</summary>
    public void SyncOn(bool on)
    {
        _mute = true;
        IsOn = on;
        _mute = false;
    }

    /// <summary>同步桌面组件上的现状：同样静默，避免把一次打开弹窗写成增删操作。</summary>
    public void SyncDesktop(bool on)
    {
        _muteDesktop = true;
        IsOnDesktop = on;
        _muteDesktop = false;
    }
}

/// <summary>
/// 「倍率设置」弹窗里的一行：一台设备 + 它在某一类读数上的倍率。
/// 用电跟米家同口径（原始值 × 倍率 = 度），默认就是设备原始倍率，用户只在和米家对不上时再调；
/// 用水、用气、网速没有原始倍率这一层，默认 1×，填几倍就乘几倍。
/// 输入框改动落到 <see cref="EnergyScaleStore"/>，由 ViewModel 回调重算看板，这一层不碰卡片和其他设备。
/// </summary>
public sealed partial class EnergyScaleItem : ObservableObject
{
    private readonly Action<EnergyScaleItem>? _onChanged;
    private double _scale;
    private bool _mute;

    public EnergyScaleItem(string did, string name, string? meta, double originalScale,
        double? scale, bool officialOrigin, Action<EnergyScaleItem>? onChanged = null)
        : this(ScaleKind.Power, did, name, meta, originalScale, scale, officialOrigin, onChanged)
    {
    }

    public EnergyScaleItem(ScaleKind kind, string did, string name, string? meta, double originalScale,
        double? scale, bool officialOrigin, Action<EnergyScaleItem>? onChanged = null)
    {
        Kind = kind;
        Did = did;
        Name = name;
        Meta = meta ?? "";
        OriginalScale = kind == ScaleKind.Power ? (originalScale > 0 ? originalScale : 1) : 1;
        _scale = scale is > 0 ? scale.Value : OriginalScale;
        _scaleText = FormatScale(_scale);
        _isCustom = !EnergyScaleStore.Same(_scale, OriginalScale);
        _originalText = kind == ScaleKind.Power
            ? officialOrigin
                ? $"原始 {FormatScale(OriginalScale)}× · 官方"
                : $"原始 {FormatScale(OriginalScale)}× · 按规格"
            : "默认 1× · 原始读数";
        OriginalTip = kind switch
        {
            ScaleKind.Power => officialOrigin
                ? "默认和米家显示一致，一般不用改"
                : "这个型号是估算的，和米家对不上时可以手动校准",
            ScaleKind.Network => "网速显示不准时填一个倍数校准，默认 1× 不改",
            _ => "读数显示不准时填一个倍数校准，默认 1× 不改"
        };
        _onChanged = onChanged;
    }

    /// <summary>这一行管的是哪类读数。</summary>
    public ScaleKind Kind { get; }

    /// <summary>设备的 TargetDid：倍率按这台设备本身记，不按型号。</summary>
    public string Did { get; }

    public string Name { get; }

    /// <summary>来源下拉里那行弱色说明（房间，其他家庭的带家庭名）；没有就整行不占位。</summary>
    public string Meta { get; }

    public bool HasMeta => Meta.Length > 0;

    /// <summary>设备原始倍率：官方口径表给的，或按规格单位倍率兜底。</summary>
    public double OriginalScale { get; }

    /// <summary>行内那行小字：原始倍率多少、来自官方还是规格兜底（后者要自己拿米家核对）。</summary>
    private readonly string _originalText;

    public string OriginalText => _originalText;

    /// <summary>「原始倍率」那行小字的说明：官方口径还是按规格推算。</summary>
    public string OriginalTip { get; }

    /// <summary>当前填的倍率。</summary>
    public double Scale => _scale;

    /// <summary>输入框里的文字；半截数字（「0.」）先不落盘，失焦或成型后才生效。</summary>
    [ObservableProperty] private string _scaleText;

    /// <summary>和原始倍率不一致时行尾挂「恢复」。</summary>
    [ObservableProperty] private bool _isCustom;

    /// <summary>行内参考读数：最近一段真有数据的那天的用量 / 当前网速，改倍率时当场重算。</summary>
    [ObservableProperty] private string _referenceText = "";

    public bool HasReferenceText => ReferenceText.Length > 0;

    partial void OnReferenceTextChanged(string value) => OnPropertyChanged(nameof(HasReferenceText));

    partial void OnScaleTextChanged(string value)
    {
        if (_mute) return;
        if (!TryParse(value, out var parsed)) return;
        // 正在输「0」「0.0」这类半截数：等成型再应用，避免中途被夹成下限
        if (parsed < EnergyScaleStore.MinScale) return;
        Apply(parsed);
    }

    /// <summary>失焦 / 关弹窗时收拾文字：认不出的退回当前值，认得出的夹回量程并写成规范小数。</summary>
    public void CommitText()
    {
        if (!TryParse(ScaleText, out var parsed))
        {
            SetTextSilently(FormatScale(_scale));
            return;
        }

        Apply(parsed);
        SetTextSilently(FormatScale(_scale));
    }

    /// <summary>行尾「恢复」：回到默认倍率（用电是设备原始倍率，其余是 1×）。</summary>
    public void Reset()
    {
        SetTextSilently(FormatScale(OriginalScale));
        Apply(OriginalScale);
        CommitText();
    }

    private void SetTextSilently(string text)
    {
        _mute = true;
        ScaleText = text;
        _mute = false;
    }

    private void Apply(double value)
    {
        var scale = Math.Round(Math.Clamp(value, EnergyScaleStore.MinScale, EnergyScaleStore.MaxScale), 9);
        if (EnergyScaleStore.Same(scale, _scale)) return;
        _scale = scale;
        IsCustom = !EnergyScaleStore.Same(_scale, OriginalScale);
        _onChanged?.Invoke(this);
    }

    /// <summary>小到 1e-6 的倍率也要写全；九位小数够覆盖官方口径里最细的一档和它的微调。</summary>
    public static string FormatScale(double scale) =>
        scale.ToString("0.#########", System.Globalization.CultureInfo.InvariantCulture);

    private static bool TryParse(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
