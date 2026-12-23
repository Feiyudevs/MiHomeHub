// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Models;

/// <summary>抽屉里一路开关的运行时状态（每台设备各建一份，不跟规格缓存共用）。</summary>
public sealed partial class SwitchChannelState : ObservableObject
{
    public int Siid { get; init; }
    public int Piid { get; init; } = 1;

    /// <summary>展示名：米家键名优先，规格描述兜底；多路同名时由设备侧补路序。</summary>
    [ObservableProperty] private string _label = "";

    /// <summary>
    /// 规格里的出厂键名（「左键」「右键」）：用户在米家改过键名时 <see cref="Label"/> 会被子设备名顶掉，
    /// 这里留着兜底，重新贴名字时不用再回规格里找。
    /// </summary>
    [JsonIgnore]
    public string SpecLabel { get; init; } = "";

    /// <summary>用户在本机给这一路起的名字；空表示沿用 <see cref="Label"/>。</summary>
    [ObservableProperty] private string? _customName;

    /// <summary>
    /// 米家把这一路（.sN 子设备）分到的房间；空表示米家没单独分，跟着父设备走。
    /// 多键开关的键分在不同房间时，拆出来的按键卡要靠它落到各自房间，厨房这类房间才不会整间消失。
    /// </summary>
    [JsonIgnore]
    public string CloudRoom
    {
        get => _cloudRoom;
        set
        {
            var next = value?.Trim() ?? "";
            if (string.Equals(_cloudRoom, next, StringComparison.Ordinal)) return;
            _cloudRoom = next;
            OnPropertyChanged(nameof(RoomName));
            OnPropertyChanged(nameof(RoomHint));
        }
    }

    private string _cloudRoom = "";

    /// <summary>胶囊、按键墙和拆出去的卡片统一用这个名字。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(CustomName) ? Label : CustomName;

    /// <summary>
    /// 没设本机覆盖时的默认房间：米家给这一路分的房间优先，没有才跟随父设备。
    /// 本机改房间时选回这一间就等于清掉覆盖，以后继续跟着米家的分配走。
    /// </summary>
    [JsonIgnore]
    public string DefaultRoom => Device is { } device
        ? (string.IsNullOrWhiteSpace(CloudRoom) ? device.RoomName : CloudRoom)
        : "";

    /// <summary>
    /// 这一路实际归到的房间：本机单独设过就用本机房间，否则用 <see cref="DefaultRoom"/>。
    /// 灯具归类里每一行都显示它，改完房间能立刻在按键下面看到结果。
    /// </summary>
    [JsonIgnore]
    public string RoomName
    {
        get
        {
            if (Device is not { } device) return "";
            var room = AppSettingsStore.GetChannelRoom(device.TargetDid, Siid);
            return string.IsNullOrWhiteSpace(room) ? DefaultRoom : room;
        }
    }

    /// <summary>父设备或这一路的房间变了，通知那一行刷新。</summary>
    public void NotifyRoomChanged()
    {
        OnPropertyChanged(nameof(RoomName));
        OnPropertyChanged(nameof(RoomHint));
    }

    /// <summary>房间为空（或第三方默认伪房间）时显示「未分配房间」，跟卡片副标题的口径一致。</summary>
    public string RoomHint => string.IsNullOrWhiteSpace(RoomName)
        || string.Equals(RoomName, ThirdPartyProjection.ThirdPartyRoomName, StringComparison.Ordinal)
        ? "未分配房间"
        : RoomName;

    partial void OnLabelChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(KeyHint));
    }

    partial void OnCustomNameChanged(string? value)
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(KeyHint));
    }

    /// <summary>所属设备：下发时要用它的 TargetDid（虚拟子设备回到父设备）。</summary>
    [JsonIgnore] public MijiaDevice? Device { get; init; }

    /// <summary>按键图标的存储 key：父设备 did + siid；同一路在父卡 / 子卡上共用一张图。</summary>
    [JsonIgnore]
    public string ChannelIconKey => Device is { } device &&
                                    !string.IsNullOrWhiteSpace(device.TargetDid) && Siid > 0
        ? $"{device.TargetDid}:{Siid}"
        : "";

    /// <summary>这一路单独选过的图标；没选过返回 null，界面回落到默认灯泡。</summary>
    [JsonIgnore]
    public CustomIcon? ChannelIcon => string.IsNullOrEmpty(ChannelIconKey)
        ? null
        : CustomIconStore.Get(CustomIconStore.ChannelScope, ChannelIconKey);

    /// <summary>
    /// 这一路实际显示的图：单键开关整台就这一路，没单独选图时沿用设备图标，
    /// 保证设备卡、详情头和灯具归类行始终是同一张。
    /// </summary>
    [JsonIgnore]
    public CustomIcon? DisplayIcon => ChannelIcon
        ?? (Device is { IsChannelCard: false, Channels.Count: 1 } parent ? parent.CustomIcon : null);

    [JsonIgnore] public IImage? IconImage => DisplayIcon?.Image;

    [JsonIgnore] public bool HasCustomIcon => DisplayIcon is not null;

    /// <summary>图标换过后通知父卡按键行、按键墙和拆出去的卡片一起换图。</summary>
    public void NotifyIconChanged()
    {
        OnPropertyChanged(nameof(ChannelIcon));
        OnPropertyChanged(nameof(DisplayIcon));
        OnPropertyChanged(nameof(IconImage));
        OnPropertyChanged(nameof(HasCustomIcon));
    }

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isBusy;

    /// <summary>
    /// 这一路的继电器工作模式（规格里 switch.mode 的值）：0 有线+无线、1 无线开关、2 凌动、3 无线遥控。
    /// -1 表示还没问过云端。1 / 2 / 3 都不是普通通断：没有能代表灯亮灭的持久开关态。
    /// </summary>
    [ObservableProperty] private int _relayMode = -1;

    /// <summary>这一路 switch.mode 的 piid（没有这个属性时为 0），轮询工作模式用。</summary>
    public int ModePiid { get; set; }

    [JsonIgnore] public bool RelayModeKnown => RelayMode >= 0;

    /// <summary>
    /// 这一路是纯按键（无线开关 / 凌动 / 无线遥控）：云端回报的 on 只是按键翻动痕迹，
    /// 并不代表所控灯的亮灭，界面不能把它当成持久的开关状态。
    /// 已经绑定真实设备的按键沿用按键语义（状态来自被绑定设备），即使工作模式还没读回来。
    /// </summary>
    [JsonIgnore] public bool IsWirelessKey => RelayMode is 1 or 2 or 3 || IsBound;

    /// <summary>
    /// 这一路绑定的真实设备 did：无线按键自己没有持久通断态，绑一台能报状态的灯 / 插座后，
    /// 卡片显示和全屋灯光都按那台设备走。空 = 没绑。
    /// </summary>
    [JsonIgnore] public string? BoundDid => _boundDid;
    private string? _boundDid;

    /// <summary>按 did 找回来的被绑定设备；设备列表刷新后可能暂时为 null。</summary>
    [JsonIgnore] public MijiaDevice? BoundDevice => _boundDevice;
    private MijiaDevice? _boundDevice;

    [JsonIgnore] public bool IsBound => !string.IsNullOrWhiteSpace(_boundDid);

    /// <summary>被绑定设备当前是否在线（离线时保留最后一次状态，但不参与灯光计数）。</summary>
    [JsonIgnore] public bool BoundStateKnown => _boundDevice is { IsOnline: true };

    [JsonIgnore] public bool BoundIsOn => _boundDevice?.IsOn == true;

    /// <summary>灯具归类里那颗绑定胶囊的文案：没绑显示「标注为灯」，绑了显示设备名。</summary>
    [JsonIgnore]
    public string BindLabel => _boundDevice?.Name ?? (IsBound ? "绑定失效" : "标注为灯");

    [JsonIgnore]
    public string BindTip => !IsBound
        ? "点一下先绑上这一键自动化里控制的那盏灯；没有才手动选"
        : _boundDevice is null
            ? "绑定的设备已不在列表里，可以重新绑定"
            : _boundDevice.IsLightLike
                ? $"已绑定「{_boundDevice.Name}」；这一键在全屋灯光里按一盏灯算"
                : _boundDevice.CanStandInForLight
                    ? $"这一路按「{_boundDevice.Name}」的状态计入全屋灯光"
                    : $"已绑定「{_boundDevice.Name}」；只跟随它的开关状态";

    /// <summary>设备列表刷新后把绑定关系安静地挂回去（不触发一轮通知）。</summary>
    public void RestoreBind(string? did, MijiaDevice? device)
    {
        _boundDid = string.IsNullOrWhiteSpace(did) ? null : did;
        _boundDevice = device;
    }

    /// <summary>绑定 / 解绑后刷新界面。</summary>
    public void NotifyBindChanged()
    {
        OnPropertyChanged(nameof(BoundDid));
        OnPropertyChanged(nameof(BoundDevice));
        OnPropertyChanged(nameof(IsBound));
        OnPropertyChanged(nameof(BoundStateKnown));
        OnPropertyChanged(nameof(BoundIsOn));
        OnPropertyChanged(nameof(BindLabel));
        OnPropertyChanged(nameof(BindTip));
        OnPropertyChanged(nameof(KeyHint));
        OnPropertyChanged(nameof(MarkLightTip));
        Device?.NotifyChannelBindingChanged();
    }

    partial void OnRelayModeChanged(int value)
    {
        OnPropertyChanged(nameof(RelayModeKnown));
        OnPropertyChanged(nameof(IsWirelessKey));
        OnPropertyChanged(nameof(KeyHint));
        OnPropertyChanged(nameof(CanMarkLight));
        OnPropertyChanged(nameof(MarkLightTip));
        // 按键没有持久开关态：切到无线 / 凌动后残留的「开」要收掉，别让它继续算进灯数；
        // 绑了真实设备的这一路状态来自被绑设备，不动
        if (IsWirelessKey && !IsBound && IsOn)
        {
            IsOn = false;
            Device?.SyncOnFromChannels();
        }
        Device?.NotifyChannelModeChanged();
    }

    /// <summary>按键墙上的悬停提示：无线模式要说清「点一下＝按一次单击」。</summary>
    public string KeyHint => IsWirelessKey
        ? IsBound
            ? $"{DisplayName}（点一下＝按一次单击；状态跟「{_boundDevice?.Name ?? "绑定设备"}」）"
            : $"{DisplayName}（无线按键：点一下等于按一次单击）"
        : DisplayName;

    /// <summary>在按键墙里的顺序号（横排从左到右、逐行向下），由设备在填充通道后统一回填。</summary>
    [JsonIgnore] public int Index { get; set; }

    /// <summary>是否位于按键墙首列：首列左边不画分隔线，避免在面板外沿出线。</summary>
    [JsonIgnore] public bool IsFirstColumn => Device is null || Index % Device.ChannelColumns == 0;

    /// <summary>是否位于按键墙首行：首行上边不画分隔线，避免在面板外沿出线。</summary>
    [JsonIgnore] public bool IsFirstRow => Device is null || Index < Device.ChannelColumns;

    /// <summary>
    /// 这一路接的是灯（用户在本机标的）：多键墙开常常一键一盏灯，另外几键是风扇 / 插座，
    /// 标过之后这一路的开与关才算进「全屋灯光」和房间灯数。
    /// </summary>
    [ObservableProperty] private bool _isMarkedLight;

    /// <summary>无线 / 凌动按键没有通断态，不能手动标成灯具；绑定真实设备后由绑定设备决定。</summary>
    [JsonIgnore] public bool CanMarkLight => !IsWirelessKey;

    [JsonIgnore] public string MarkLightTip => IsWirelessKey
        ? IsBound ? "已绑定真实设备，按它的状态计入灯光" : "无线按键要绑定一台真实灯具才会计入灯光"
        : "打开后这一路才算进全屋灯光";

    partial void OnIsMarkedLightChanged(bool value) => Device?.NotifyLightMarkChanged();

    partial void OnIsOnChanged(bool value) => Device?.NotifyLightStateChanged();
}
