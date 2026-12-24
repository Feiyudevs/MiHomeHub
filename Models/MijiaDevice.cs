// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;
using MiHomeHub.Services.ThirdParty.Tuya;

namespace MiHomeHub.Models;

/// <summary>小米部分字段（房间 id、时间戳等）在不同接口里 string / Number 混用，统一按文本取。</summary>
public sealed class LenientStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                return reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString();
            case JsonTokenType.True:
                return "true";
            case JsonTokenType.False:
                return "false";
            default:
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

public partial class MijiaDevice : ObservableObject, ICurtainMotorState
{
    [JsonPropertyName("did")] public string Did { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>
    /// 米家下发的原名：本机改名后 Name 会换成用户起的名字，这一份留着，
    /// 「恢复默认名」和断网时的回填都靠它。随 devices.json 缓存一起落盘。
    /// </summary>
    [JsonPropertyName("cloudName")] public string CloudName { get; set; } = "";

    /// <summary>把界面显示名换成新名字（本机改名 / 恢复原名共用），并通知卡片标题与排序。</summary>
    public void SetDisplayName(string? name)
    {
        var next = (name ?? "").Trim();
        if (next.Length == 0 || string.Equals(Name, next, StringComparison.Ordinal)) return;
        Name = next;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(CardName));
        OnPropertyChanged(nameof(CardTooltip));
        OnPropertyChanged(nameof(CardSortName));
    }

    /// <summary>
    /// 卡片上显示的名称：普通设备就是设备名；拆出去的按键卡只写键名（如「左键」），
    /// 不再拼父设备名——卡片本来就窄，名字一长就被截成「左键 · Yeelight …」。
    /// 场景、日志、桌面组件仍用 <see cref="Name"/>。
    /// </summary>
    [JsonIgnore] public string CardName =>
        string.IsNullOrEmpty(CardNameOverride) ? Name : CardNameOverride;

    /// <summary>
    /// 卡片的悬停提示：按键卡只写键名会认不出是哪台开关，提示里带上父设备名；
    /// 普通设备就是卡片名本身。
    /// </summary>
    [JsonIgnore] public string CardTooltip =>
        IsChannelCard && ChannelCardParent is { } parent && !string.IsNullOrEmpty(parent.Name)
            ? $"{CardName} · {parent.Name}"
            : CardName;

    /// <summary>
    /// 列表排序用的名字：按键卡固定按「父设备 · 路序」排，用户给键起了自定义名也不会四散，
    /// 同一个开关的几路始终挨在一起。
    /// </summary>
    [JsonIgnore] public string CardSortName =>
        IsChannelCard && ChannelCardParent is { } parent && ChannelCardChannel is { } channel
            ? $"{parent.Name} · {channel.Index:00}"
            : CardName;

    [property: JsonIgnore] [ObservableProperty] private string? _cardNameOverride;

    partial void OnCardNameOverrideChanged(string? value)
    {
        OnPropertyChanged(nameof(CardName));
        OnPropertyChanged(nameof(CardTooltip));
    }
    /// <summary>型号</summary>
    [JsonPropertyName("model")] public string Model { get; set; } = "";

    /// <summary>
    /// 米家设备图标目录里的选中项 id（数字）。非 0 时对应 /v2/device/switch_subclass
    /// 目录里的一张图标，米家会把它当成这台设备的封面。
    /// </summary>
    [JsonPropertyName("subclass_id")]
    [JsonConverter(typeof(LenientStringConverter))]
    public string? SubclassId { get; set; }
    [JsonPropertyName("home_id")] public string HomeId { get; set; } = "";
    [JsonPropertyName("uid")] public long Uid { get; set; }

    /// <summary>
    /// 来自「共享设备」接口（device_list_page）时，记录它原本所属的家庭。
    /// 这个接口返回的是账号在全部家庭里能访问的设备，同一账号的第二个家也在里面，
    /// 合并进当前家庭前必须靠它（以及 did → 家庭映射）把别的家的设备挡掉，否则切家就串台。
    /// 只在内存里用，不落盘。
    /// </summary>
    [JsonIgnore] public string SourceHomeId { get; set; } = "";

    /// <summary>共享设备接口里 owner 的 uid：非 0 且不等于自己，说明是别人共享给我的设备。</summary>
    [JsonIgnore] public long SharedOwnerUid { get; set; }

    [JsonPropertyName("isOnline")] public bool IsOnline { get; set; }

    /// <summary>
    /// 灯组还在线、但组里有成员掉线：云端只给组一个总在线位，组卡要自己说清「部分离线」。
    /// 只按成员在线位在本机算，不落盘。
    /// </summary>
    [JsonIgnore] public bool GroupPartiallyOffline { get; set; }

    /// <summary>卡片离线角标：整台离线写「离线」，灯组还在线但组里掉了一盏写「部分离线」。</summary>
    [JsonIgnore] public bool ShowOfflineBadge => !IsOnline || GroupPartiallyOffline;

    /// <summary>离线角标文案：整台掉线是「离线」，组里只掉一盏是「部分离线」。</summary>
    [JsonIgnore] public string OfflineBadgeText => IsOnline ? "部分离线" : "离线";

    /// <summary>刷新「部分离线」标记：值变了才通知卡片角标，其他灯照常受控。</summary>
    public void SetGroupPartiallyOffline(bool partial)
    {
        if (GroupPartiallyOffline == partial) return;
        GroupPartiallyOffline = partial;
        OnPropertyChanged(nameof(GroupPartiallyOffline));
        OnPropertyChanged(nameof(ShowOfflineBadge));
        OnPropertyChanged(nameof(OfflineBadgeText));
    }

    /// <summary>
    /// 米家的链路类型（pid）：0 = Wi-Fi、6 = 蓝牙直连、16 = 蓝牙 Mesh、17 = 设备组、21 = Zigbee。
    /// 蓝牙设备能不能连通由网关上报，云端在线位偶发滞后，排障时要靠它区分链路。
    /// </summary>
    [JsonPropertyName("pid")] public int Pid { get; set; }

    /// <summary>蓝牙链路（蓝牙直连 / 蓝牙 Mesh）：在线位由网关上报，不能按 Wi-Fi 设备那样当成准的。</summary>
    [JsonIgnore] public bool IsBluetoothLink => Pid is 6 or 16;

    [JsonPropertyName("spec_type")] public string SpecType { get; set; } = "";

    /// <summary>
    /// 局域网 IP：设备列表原始响应里带 localip（Wi-Fi / 网线接入的设备才有）。
    /// 中枢网关的「自动化极客版」网页就在这个 IP 上，界面直接用它拼地址。
    /// </summary>
    [JsonPropertyName("localip")] public string LocalIp { get; set; } = "";

    /// <summary>
    /// 旧 miIO 局域网协议的设备 token（设备列表原始响应的 token 字段，32 位十六进制）。
    /// 少数老设备（米家智能插座增强版）的功率只能走旧协议向设备直读，读取时才用；
    /// 不落盘，也不写进日志。
    /// </summary>
    [JsonIgnore] public string MiiToken { get; set; } = "";

    /// <summary>在线位轮询时顺带补上旧协议要用的 token 与局域网地址（地址只认合法的内网单播 IP）。</summary>
    public void ApplyLegacyMiioInfo(string? localIp, string? token)
    {
        if (!Services.LegacyMiioPower.Supports(Model)) return;
        if (!string.IsNullOrEmpty(token) && Services.LegacyMiioPower.IsUsableToken(token)) MiiToken = token;
        var ip = (localIp ?? "").Trim();
        if (ip.Length > 0 && ip != LocalIp && IsLegacyLanAddress(ip)) LocalIp = ip;
    }

    private static bool IsLegacyLanAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || ip.ToString() != value) return false;
        var octets = ip.GetAddressBytes();
        // 只收私网地址：10/8、172.16/12、192.168/16，外加常见的 100.64/10 运营商内网（部分组网会用）
        if (octets[0] == 10) return true;
        if (octets[0] == 192 && octets[1] == 168) return true;
        if (octets[0] == 172 && octets[1] is >= 16 and <= 31) return true;
        if (octets[0] == 100 && octets[1] is >= 64 and <= 127) return true;
        return false;
    }

    /// <summary>
    /// 设备组（did 形如 group.xxx）的成员 did，来自云端 extra.member_list.member_ship 的键。
    /// 普通设备为空；落进 devices.json 缓存，重启后不用重新解析原始响应。
    /// </summary>
    [JsonPropertyName("groupMembers")] public List<string> GroupMembers { get; set; } = new();

    /// <summary>
    /// 米家这边的身份线索（did、去掉 x. 前缀的主体、extra 里的 sn 等，来自设备列表原始响应）：
    /// 同一台设备如果也挂在第三方云账号下（如石头账号绑定进米家），靠它认出是同一台，不重复显示。
    /// </summary>
    [JsonPropertyName("identityHints")] public List<string> IdentityHints { get; set; } = new();

    /// <summary>
    /// 由房间归属填充，接口本身不带；带 JsonPropertyName 是为了 devices.json 本地缓存能还原房间。
    /// </summary>
    [JsonPropertyName("roomName")] public string RoomName { get; set; } = "未分配房间";

    /// <summary>改写房间名并刷新卡片副标题（本地房间覆盖、组房间推断都走这里）。</summary>
    public void SetRoomName(string? room)
    {
        var next = string.IsNullOrWhiteSpace(room) ? "未分配房间" : room.Trim();
        if (string.Equals(RoomName, next, StringComparison.Ordinal)) return;
        RoomName = next;
        OnPropertyChanged(nameof(RoomName));
        OnPropertyChanged(nameof(CardSubtitle));
        OnPropertyChanged(nameof(CardSubtitleTooltip));
        // 父设备换了房间，没单独分过房间的按键行也要跟着换
        foreach (var channel in Channels) channel.NotifyRoomChanged();
    }

    /// <summary>控制请求进行中，用于禁用开关避免连点。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isBusy;

    /// <summary>
    /// 开关态只来自独立的状态回读接口。设备列表缓存只记设备、不记开关状态，
    /// 所以每次启动都从关开始，读到真值再点亮。不参与任何序列化。
    /// </summary>
    [property: JsonIgnore]
    [ObservableProperty] private bool _isOn;

    /// <summary>
    /// 设备自己的封面图地址，来自设备列表原始字段（自定义封面上传的 devPicInfo.logo，或云端按设备下发的 icon）。
    /// 米家展示顺序是「设备封面 > 型号产品图」，产品配置里没有该型号时（如 togo.light.t1）就靠这个拿图。
    /// </summary>
    [JsonPropertyName("customIconUrl")] public string? CustomIconUrl { get; set; }

    /// <summary>产品真机图，按型号异步取到后回填；为空时卡片用矢量图标。</summary>
    [property: JsonIgnore] [ObservableProperty] private Bitmap? _icon;

    /// <summary>用户给这台设备换的自定义图标；按 did 存，和房间 / 场景共用同一套存储。</summary>
    [property: JsonIgnore] [ObservableProperty] private CustomIcon? _customIcon;

    [JsonIgnore] public bool HasCustomIcon => CustomIcon is not null;

    partial void OnCustomIconChanged(CustomIcon? value) =>
        OnPropertyChanged(nameof(HasCustomIcon));

    /// <summary>从自定义图标存储重新读一次；设备刷新、实例复用或图标被清除后都走这里。</summary>
    public void ReloadCustomIcon()
    {
        // 拆出来的按键卡单独选过图就用这一路的，没选过仍跟父设备的整机图标走
        var channelIcon = IsChannelCard ? ChannelCardChannel?.ChannelIcon : SingleKeyChannel?.ChannelIcon;
        CustomIcon = channelIcon ?? CustomIconStore.Get(CustomIconStore.DeviceScope, Did);
        // 单键开关整台就是这一路：卡片换图后，灯具归类那一行也要跟着换
        SingleKeyChannel?.NotifyIconChanged();
    }

    /// <summary>
    /// 整台只有一路的开关（单键墙开 / 通断器）：图标和这一路共用一套，
    /// 在灯具归类里换的图和设备卡上换的图是同一张，不各存一份。
    /// </summary>
    [JsonIgnore]
    public SwitchChannelState? SingleKeyChannel =>
        !IsChannelCard && Channels.Count == 1 ? Channels[0] : null;

    /// <summary>单键开关那一路的图标 key（父 did:siid）；多键 / 无通道返回空，图标仍按 did 存。</summary>
    [JsonIgnore]
    public string? SingleKeyIconKey =>
        SingleKeyChannel is { ChannelIconKey.Length: > 0 } channel ? channel.ChannelIconKey : null;

    // ===== 设备可控属性的当前值（按类型加载到详情抽屉，不回显在卡片） =====

    /// <summary>灯：亮度 1–100（MIoT light 服务 piid=2）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _brightness = 100;

    /// <summary>灯：色温，单位 K（MIoT light 服务 piid=3，多数灯 2700–6500）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _colorTemp = 4000;

    /// <summary>空调：运行模式（MIoT air-conditioner 服务 piid=2，见 AcModeValues）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _acMode;

    /// <summary>空调：目标温度 ℃（实际 siid/piid 由设备规格 AcSchema 决定）。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _acTargetTemp = 26;

    partial void OnAcTargetTempChanged(double value) =>
        OnPropertyChanged(nameof(AcTargetTempInput));

    /// <summary>
    /// 目标温度步进器写入点（胶囊步进器的 Value 绑这里）：
    /// 设备自己不知道网络那一层，写进来的绝对值交给视图模型去校准并下发。
    /// </summary>
    [JsonIgnore] public Action<double>? AcTargetTempSink { get; set; }

    /// <summary>步进器读到的当前目标温度；写回时转给 <see cref="AcTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double AcTargetTempInput
    {
        get => AcTargetTemp;
        set => AcTargetTempSink?.Invoke(value);
    }

    /// <summary>把界面上的温度拨回设备真实值（离线、缺规格或下发被拒时用，避免显示停在没落地的数）。</summary>
    public void RefreshAcTargetTempInput() => OnPropertyChanged(nameof(AcTargetTempInput));

    /// <summary>空调：风速档位（实际 siid/piid 由设备规格 AcSchema 决定）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _acFanLevel;

    /// <summary>窗帘：当前画面开合度 0–100（浮点，动画里连续推进）。由点击「打开 / 关闭」后的本地动画推进，不跟云端回报走。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _curtainPosition;

    /// <summary>窗帘画面状态：0 停止、1 打开中、2 关闭中、3 已暂停。纯本地，供抽屉文案用。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _curtainMotion;

    /// <summary>画面开合度是否已经定过初值：定过之后只用本地动画的结果，不再让云端读数覆盖。</summary>
    [JsonIgnore]
    public bool CurtainPositionInitialized { get; set; }

    /// <summary>抽屉里开合度滑杆的值（0–100）：用户拖到哪里就写到哪里；轮询停稳后回填真实位置。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _curtainTarget;

    /// <summary>这台窗帘走完整个开合行程的动画时长（秒，2–20）：轨道长短差别很大，
    /// 6 秒只是默认值；每台单独调，按本机偏好保存。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _curtainTravelSeconds = 6.0;

    /// <summary>
    /// 下发开合指令后的「等停稳」截止时刻（TickCount64）：云端只在电机停稳后上报当前位置，
    /// 这段时间里读到的仍是出发前的位置，不能拿来覆盖画面。
    /// </summary>
    [JsonIgnore] public long CurtainHoldUntilMs { get; set; }

    /// <summary>这次开合的目标与出发位置：回读等于出发位置说明还在路上，等读到目标或别的停位才收口。</summary>
    [JsonIgnore] public int CurtainHoldTarget { get; set; }
    [JsonIgnore] public double CurtainHoldBase { get; set; }

    /// <summary>这次落位等待是用户按了暂停：旧位置读回来时继续显示「已暂停」，不翻成打开中。</summary>
    [JsonIgnore] public bool CurtainHoldPaused { get; set; }

    /// <summary>规格里有没有可写的设定位置（target-position）：没有就藏掉抽屉里的开合度滑杆。
    /// 多电机窗帘的整体滑杆不出现，每条分控各有一条自己的滑杆。</summary>
    [JsonIgnore] public bool CanSetCurtainPosition =>
        IsCurtainLike && CurtainSchema is { HasTarget: true, IsMultiMotor: false };

    /// <summary>面板标题：窗帘写「窗帘」，开窗器写「开窗器」。</summary>
    [JsonIgnore] public string CurtainPanelTitle => IsWindowOpener ? "开窗器" : "窗帘";

    /// <summary>开 / 关两枚键的文案：开窗器说开窗 / 关窗，别让人对着「打开」猜开的是哪扇。</summary>
    [JsonIgnore] public string CurtainOpenLabel => IsWindowOpener ? "开窗" : "打开";
    [JsonIgnore] public string CurtainCloseLabel => IsWindowOpener ? "关窗" : "关闭";

    /// <summary>开合度滑杆的标签：开窗器说「开度」。</summary>
    [JsonIgnore] public string CurtainPositionLabel => IsWindowOpener ? "开度" : "开合度";

    /// <summary>窗帘电机与当前位置的实际 siid/piid（按设备规格解析）；规格没到手时为 null，走旧版默认布局。</summary>
    [JsonIgnore]
    public CurtainControlSchema? CurtainSchema { get; private set; }

    /// <summary>多电机窗帘的分控（左帘 / 右帘 / 前帘 / 后帘 / 布帘 / 纱帘）。单机窗帘为空。</summary>
    [JsonIgnore]
    public List<CurtainChannel> CurtainChannels { get; } = new();

    /// <summary>多电机窗帘：规格里解析出至少两个分控电机。</summary>
    [JsonIgnore] public bool IsMultiMotorCurtain => CurtainSchema is { IsMultiMotor: true };

    /// <summary>整体按钮 / 滑杆是否出现：多电机且有总控时保留整体控制，否则只铺每条分控。</summary>
    [JsonIgnore]
    public bool ShowCurtainOverallControls => !IsMultiMotorCurtain || CurtainSchema is { HasPrimary: true };

    /// <summary>面板上逐条铺的分控：有总控时不含总控，没有总控时全部铺出来。</summary>
    [JsonIgnore]
    public IReadOnlyList<CurtainChannel> CurtainSubChannels =>
        CurtainSchema?.SubChannels ?? Array.Empty<CurtainChannel>();

    // ===== 户型（3D）按电机 siid 访问的适配层 =====
    // 户型方案里绑的是「设备 + 电机 siid」，这里把 siid 映射回 CurtainChannels：
    // 单机窗帘没有分控通道时回落到设备自身，和旧版行为一致。

    /// <summary>主电机 siid：虚拟子设备优先通道 siid，其次总控，再次第一条分控；规格缺失回落 2。</summary>
    [JsonIgnore]
    public int PrimaryCurtainSiid
    {
        get
        {
            if (ChannelSiid > 0 && (CurtainChannels.Count == 0 || CurtainChannels.Any(c => c.Siid == ChannelSiid)))
                return ChannelSiid;
            if (CurtainChannels.FirstOrDefault(c => c.IsPrimary) is { } primary) return primary.Siid;
            return CurtainChannels.Count > 0 ? CurtainChannels[0].Siid : 2;
        }
    }

    /// <summary>这台设备可用的窗帘电机 siid 列表；规格还没解析到通道时回落主电机。</summary>
    [JsonIgnore]
    public IReadOnlyList<int> CurtainSiids =>
        CurtainChannels.Count > 0
            ? CurtainChannels.Select(c => c.Siid).ToList()
            : new List<int> { PrimaryCurtainSiid };

    /// <summary>户型按 siid 找电机通道：服务 siid 或电机属性 siid 都认。</summary>
    public CurtainChannel? FindCurtainChannel(int siid) =>
        siid <= 0 ? null : CurtainChannels.FirstOrDefault(c => c.Siid == siid || c.MotorSiid == siid);

    /// <summary>读某一路电机的开合度；没有这一路时返回 null。</summary>
    public int? GetCurtainPosition(int siid)
    {
        if (FindCurtainChannel(siid) is { } channel)
            return (int)Math.Round(channel.CurtainPosition);
        return siid == PrimaryCurtainSiid ? (int)Math.Round(CurtainPosition) : null;
    }

    /// <summary>回填某一路电机的开合度（户型页乐观回填）；返回是否有可见变化。</summary>
    public bool SetCurtainPosition(int siid, int position)
    {
        position = Math.Clamp(position, 0, 100);
        if (FindCurtainChannel(siid) is { } channel)
        {
            if (Math.Abs(channel.CurtainPosition - position) < 0.5) return false;
            channel.CurtainPosition = position;
            channel.IsOn = position > CurtainClosedMaxPosition;
            return true;
        }

        if (siid != PrimaryCurtainSiid) return false;
        var changed = Math.Abs(CurtainPosition - position) >= 0.5;
        if (changed) CurtainPosition = position;
        var open = position > CurtainClosedMaxPosition;
        if (IsOn != open)
        {
            IsOn = open;
            changed = true;
        }
        return changed;
    }

    /// <summary>按电机 siid 拿轮询参数：优先用通道自己的 siid/piid，规格缺失时按 siid=2 兜底。</summary>
    [JsonIgnore]
    public IReadOnlyList<DeviceSpec.CurtainMotorDef> CurtainMotorDefs =>
        CurtainChannels.Count > 0
            ? CurtainChannels
                .Select(c => new DeviceSpec.CurtainMotorDef(
                    c.Siid, c.MotorPiid, c.PositionPiid, c.TargetPiid, c.Label))
                .ToList()
            : Spec?.CurtainMotors is { Count: > 0 } motors
                ? motors
                : CurtainSiids.Select(s => new DeviceSpec.CurtainMotorDef(s, 1, 3, 0, "窗帘")).ToList();

    /// <summary>单机窗帘的动画键就是 did；多电机各通道用 did#通道。</summary>
    [JsonIgnore] public string MotorKey => TargetDid;

    /// <summary>分控滑杆被拖动（程序回填不会触发）：抽屉里按通道防抖提交。</summary>
    public event Action<CurtainChannel>? CurtainChannelTargetEdited;

    internal void RaiseCurtainChannelTargetEdited(CurtainChannel channel) =>
        CurtainChannelTargetEdited?.Invoke(channel);

    /// <summary>
    /// 分控画面变了：没有总控服务的机型，卡片与整体画面按两条帘的平均值聚合成一台的状态；
    /// 有总控时总控自己会回读，不用这里推算。
    /// </summary>
    internal void NotifyCurtainChannelChanged(CurtainChannel channel)
    {
        if (CurtainSchema is not { IsMultiMotor: true } schema) return;
        if (schema.HasPrimary)
        {
            // 有总控：整体画面与文案跟总控走，分控自己的行由通道自己显示
            if (schema.Channels.FirstOrDefault(c => c.IsPrimary) is { } primary)
            {
                if (Math.Abs(CurtainPosition - primary.CurtainPosition) >= 0.01)
                    CurtainPosition = primary.CurtainPosition;
                if (CurtainMotion != primary.CurtainMotion)
                    CurtainMotion = primary.CurtainMotion;
            }
        }
        else
        {
            // 没有总控：卡片与整体画面按两条帘的平均开合度、任一条打开就算打开
            var avg = schema.Channels.Average(c => c.CurtainPosition);
            if (Math.Abs(CurtainPosition - avg) >= 0.5) CurtainPosition = avg;
            var anyOpen = schema.Channels.Any(c => c.IsOn);
            if (IsOn != anyOpen) IsOn = anyOpen;
        }
        OnPropertyChanged(nameof(CurtainStateText));
    }

    /// <summary>
    /// 位置到多少就算「已经拉上」：全闭时云端不一定回报 0，米家 crus6 这类会停在 1，
    /// 有的型号关死后还会在 0 和 1 之间跳。开关态与文案必须共用这一个口径，
    /// 否则「已关闭」的位置被当成打开，卡片底色和按键会跟着每拍读数闪。
    /// </summary>
    public const double CurtainClosedMaxPosition = 1;

    /// <summary>抽屉里那句状态：打开中 / 关闭中 / 已暂停 / 已打开 / 已关闭 / 半开。</summary>
    [JsonIgnore]
    public string CurtainStateText => CurtainMotion switch
    {
        1 => "打开中",
        2 => "关闭中",
        3 => "已暂停",
        _ => CurtainPosition >= 99 ? "已打开"
            : CurtainPosition <= CurtainClosedMaxPosition ? "已关闭" : "半开",
    };

    partial void OnCurtainPositionChanged(double value)
    {
        OnPropertyChanged(nameof(CurtainStateText));
        // 卡片的开关就是「拉开 / 拉上」，判定与 CurtainStateText 同口径：
        // 只有离开全闭（> 1）才算打开，避免全闭附近的读数抖动切换开关态
        if (IsCurtainLike) IsOn = value > CurtainClosedMaxPosition;
    }

    partial void OnCurtainMotionChanged(int value) =>
        OnPropertyChanged(nameof(CurtainStateText));

    /// <summary>卡片副标题里的读数（温度/湿度/功率等），由轮询按外显配置回填；空串表示没有读数。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _metricsText = "";

    /// <summary>
    /// 卡片上逐枚展示的读数标签（已按详情页读数卡的左右顺序排好，一项一枚）：
    /// 卡片按标签排版，换行了也只是整枚换到下一行，不会把「20µg/m³」从中间截断。
    /// </summary>
    [JsonIgnore] public ObservableCollection<string> CardMetricTags { get; } = new();

    /// <summary>卡片上是否还留房间名：读数标签到三枚以上时让位，把整行宽度留给读数，
    /// 免得读数标签叠出卡片；房间在分组标题上已经写着。由读数同步时一起刷新。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _showCardRoom = true;

    /// <summary>房间这一行写房间名：第三方设备的房间名恒为「第三方」，
    /// 这一行改画「第三方」标识，两者二选一，免得同一行重复两遍。</summary>
    [JsonIgnore] public bool ShowCardRoomText => ShowCardRoom && !IsThirdParty;

    /// <summary>「第三方」标识占的就是房间位：读数太多让出房间时一起收起。</summary>
    [JsonIgnore] public bool ShowThirdPartyBadge => ShowCardRoom && IsThirdParty;

    /// <summary>托盘双列小卡上的房间名：卡片窄，有读数时整行让给读数（完整内容在悬停提示里）。</summary>
    [JsonIgnore] public bool ShowQuickCardRoom => ShowCardRoom && MetricsText.Length == 0;

    partial void OnShowCardRoomChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCardRoomText));
        OnPropertyChanged(nameof(ShowThirdPartyBadge));
        OnPropertyChanged(nameof(ShowQuickCardRoom));
    }

    /// <summary>外显读数缓存：属性短名 → 最近一次格式化后的文本。
    /// 温湿度这类慢速读数不是每拍都读，靠这份缓存保证副标题不会在两拍之间闪没。</summary>
    [JsonIgnore] public Dictionary<string, string> CardMetricTexts { get; } = new(StringComparer.Ordinal);

    /// <summary>用户在列表里单独隐藏了这台设备：只在主列表里折叠到末尾，控制/场景/统计照旧。
    /// 状态来自 app.json 的 hiddenDids，不进 devices.json 缓存。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isHidden;

    /// <summary>本地指令下发后的抑制截止时间（TickCount64）；这段时间内轮询不覆盖本地状态。</summary>
    [property: JsonIgnore] [ObservableProperty] private long _pendingUntilMs;

    /// <summary>整机电源的连续下发循环是否在跑：连点时后来的点击不丢弃，由循环按最新目标态补发。</summary>
    [JsonIgnore] public bool PowerDispatchActive { get; set; }

    /// <summary>整机电源指令正在下发 / 等设备回读确认：电源键与开关显示加载态，这期间的点击按防抖忽略。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _powerSending;

    /// <summary>等待确认期间开关保持显示的状态（点击前显示的那一态）；防抖点击把被拨动的开关拨回这里。</summary>
    [JsonIgnore] public bool PowerDisplayOn { get; set; }

    // ===== 环境读数：轮询回填，卡片副标题与环境概览共用 =====

    /// <summary>最近一次读到的温度（℃，已按 0.1 单位缩回）；null 表示这台设备没有温度读数。</summary>
    [JsonIgnore]
    public double? TemperatureC
    {
        get => _temperatureC;
        set
        {
            if (_temperatureC == value) return;
            _temperatureC = value;
            OnPropertyChanged();
        }
    }

    private double? _temperatureC;

    /// <summary>最近一次读到的相对湿度（%，已按 0.1 单位缩回）。</summary>
    [JsonIgnore]
    public double? Humidity
    {
        get => _humidity;
        set
        {
            if (_humidity == value) return;
            _humidity = value;
            OnPropertyChanged();
        }
    }

    private double? _humidity;

    // ===== 人体传感器 / 人在传感器：有人有无、最近活动、照度 =====

    /// <summary>spec_type 里是不是「人在传感器」大类（occupancy / presence）。</summary>
    [JsonIgnore]
    public bool IsPresenceSensor
    {
        get
        {
            var cat = Category.ToLowerInvariant();
            return cat.Contains("occupancy", StringComparison.Ordinal)
                || cat.Contains("presence", StringComparison.Ordinal);
        }
    }

    /// <summary>spec_type 里是不是「人体传感器」大类（motion / body sensor）。</summary>
    [JsonIgnore]
    public bool IsMotionSensor
    {
        get
        {
            var cat = Category.ToLowerInvariant();
            return cat.Contains("motion", StringComparison.Ordinal)
                || cat is "body-sensor" or "human-body-sensor";
        }
    }

    /// <summary>
    /// 门窗 / 门磁类传感器（magnet-sensor）：读接触状态与光照。
    /// 规格还没到时按型号兜底（isa.magnet.*、lumi.sensor_magnet.*）。
    /// </summary>
    [JsonIgnore]
    public bool IsContactSensor
    {
        get
        {
            var cat = Category.ToLowerInvariant();
            if (cat.Contains("magnet", StringComparison.Ordinal) ||
                cat.Contains("contact", StringComparison.Ordinal) ||
                cat is "door-sensor" or "window-sensor")
                return true;
            if (Category.Length > 0) return false;
            return Model.ToLowerInvariant().Contains("magnet", StringComparison.Ordinal);
        }
    }

    /// <summary>人体传感器或人在传感器：详情里给一张专门的状态卡，主页卡片默认外显照度。
    /// 规格还没到时按型号兜底，避免刚打开抽屉时卡片先不显示。</summary>
    [JsonIgnore]
    public bool IsBodySensor
    {
        get
        {
            if (IsPresenceSensor || IsMotionSensor) return true;
            if (Category.Length > 0) return false;
            var model = Model.ToLowerInvariant();
            return model.Contains("presence", StringComparison.Ordinal)
                || model.Contains("occupancy", StringComparison.Ordinal)
                || model.Contains("motion", StringComparison.Ordinal)
                || model.Contains("bodysensor", StringComparison.Ordinal)
                || model.Contains("body_sensor", StringComparison.Ordinal)
                || model.Contains("human_presence", StringComparison.Ordinal);
        }
    }

    /// <summary>规格里是否有可轮询的传感器读数（有人状态 / 移动状态 / 无人时长 / 接触状态 / 照度）。</summary>
    [JsonIgnore]
    public bool SensorHasReadings =>
        Spec is { } s &&
        (s.FindPresenceState() != null || s.FindMotionState() != null ||
         s.FindNoMotionDuration() != null || s.FindSomeoneDuration() != null ||
         s.FindContactState() != null || s.FindIllumination() != null);

    /// <summary>详情里那张「传感器状态」卡是否显示：人体 / 人在 / 门窗传感器都显示；
    /// 只有事件、没有可轮询读数的型号也会给一句说明，而不是一张空白卡。
    /// 门窗传感器在规格到手前不铺卡，免得先闪一张全空的卡。</summary>
    [JsonIgnore]
    public bool HasSensorCard => IsBodySensor || (IsContactSensor && SensorHasReadings);

    /// <summary>只上报事件、读不到实时值的型号（红外移动传感器常见）：状态卡里给一句说明。</summary>
    [JsonIgnore]
    public bool SensorNoReadings => IsBodySensor && !SensorHasReadings;

    /// <summary>规格里的「检测到移动」事件：只有事件、没有可读状态的红外人体传感器靠它推有人。</summary>
    [JsonIgnore]
    public SpecEventDef? MotionEvent => Spec?.Events.FirstOrDefault(e =>
        e.Name is "motion-detected" or "motion" or "movement" or "motion-state"
            or "has-motion" or "presence-detected" or "someone-exists" or "person-detected");

    /// <summary>
    /// 只有事件、没有可读「有人 / 无人」属性的人体传感器：卡片和状态卡的状态只能从
    /// 云端事件记录推算（最近一次移动事件在时间窗内就算有人）。
    /// </summary>
    [JsonIgnore]
    public bool IsEventOnlySensor =>
        IsBodySensor && Spec is { } s &&
        s.FindPresenceState() == null && s.FindMotionState() == null && MotionEvent != null;

    /// <summary>事件查询键 siid.eiid（如 2.1008 = 检测到移动）；没有事件时为空。</summary>
    [JsonIgnore]
    public string MotionEventKey => MotionEvent is { } e ? $"{e.Siid}.{e.Eiid}" : "";

    /// <summary>电子围栏传感器：规格里带设备群服务；规格还没到时先按型号认，文案不必等规格。</summary>
    [JsonIgnore]
    public bool IsFenceSensor => FenceSchema is { Valid: true }
        || Model.Contains("sensor_occupy", StringComparison.OrdinalIgnoreCase)
        || Model.Contains("fence", StringComparison.OrdinalIgnoreCase);

    /// <summary>传感器类型文案，用在状态卡的副标题上。</summary>
    [JsonIgnore]
    public string SensorKindText => IsContactSensor ? "门窗传感器"
        : IsFenceSensor ? "电子围栏传感器"
        : IsPresenceLike ? "人在传感器" : IsMotionSensor ? "人体传感器" : "传感器";

    /// <summary>这类传感器在做什么，一句话说明。</summary>
    [JsonIgnore]
    public string SensorKindHint => IsContactSensor
        ? "感知门窗开合与环境明暗"
        : IsFenceSensor
            ? "随身设备在线即判定有人在家"
            : IsPresenceLike
                ? "判定房间内是否真的有人"
                : "检测到人移动时触发";

    /// <summary>状态卡标题：门窗传感器说的是门窗本身，不跟人体传感器共用一个说法。</summary>
    [JsonIgnore]
    public string SensorCardTitle => IsContactSensor ? "门窗状态" : "传感器状态";

    /// <summary>按「有人/无人」而不是「有人移动」说话：人在传感器品类，或规格里只有持续存在状态、没有移动状态。</summary>
    [JsonIgnore]
    public bool IsPresenceLike =>
        IsPresenceSensor ||
        (Spec is { } s && s.FindPresenceState() != null && s.FindMotionState() == null);

    /// <summary>已经读到过「有人 / 无人」状态（没读到时状态区不铺「—」）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _sensorStateKnown;

    /// <summary>当前是否有人（true 有人 / 有人移动）。门窗传感器里表示门窗处于关闭（磁铁贴合）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _sensorActive;

    /// <summary>门窗打开时把状态点标成提醒色：绿点是「一切正常」，门开着不该用它。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _sensorAlert;

    /// <summary>状态文案：有人 / 无人 / 有人移动 / 无人移动。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _sensorStateText = "";

    /// <summary>状态下方的一行说明：持续多久、最近一次活动。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _sensorDetailText = "";

    /// <summary>照度读数文案（含 lx），没读到时为空。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _sensorLuxText = "";

    /// <summary>照度档位：黑暗 / 偏暗 / 适宜 / 明亮 / 强光。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _sensorLuxLevel = "";

    /// <summary>读到过照度值：详情里照度一栏才显示。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _hasSensorLux;

    /// <summary>最近一次读到的照度（lx），供详情与状态文案复用。</summary>
    [JsonIgnore] public double? SensorLux { get; private set; }

    /// <summary>最近一次看到「有人」的时刻；无人时用它算「已无人多久」。</summary>
    [JsonIgnore] public DateTime? SensorLastActiveAt { get; private set; }

    /// <summary>本轮「有人」是从这一刻开始的（用于「已持续」）。</summary>
    [JsonIgnore] private DateTime? _sensorActiveSince;

    /// <summary>最近一次读到的瞬时功率（W）。只认 electric-power（功率），
    /// 不认 power-consumption（累计电量）。null 表示这台设备没有计量能力/没读到。</summary>
    [JsonIgnore]
    public double? PowerWatts
    {
        get => _powerWatts;
        set
        {
            if (_powerWatts == value) return;
            _powerWatts = value;
            OnPropertyChanged();
        }
    }

    private double? _powerWatts;

    /// <summary>最近一次读到的累计耗电量（kWh，power-consumption 计数器）。空调、浴霸这类
    /// 只报累计电量、没有瞬时功率；首页用电卡用相邻两次读数的差值折出这一段用了多少度。</summary>
    [JsonIgnore] public double? EnergyKwh { get; set; }

    /// <summary>规格到位后，「只有累计电量」的判定会跟着变，详情里那张运行功率卡要能当场显隐。</summary>
    partial void OnSpecChanged(DeviceSpec? value)
    {
        OnPropertyChanged(nameof(HasEnergyCounter));
        // 传感器状态卡的有无也由规格决定（照度 / 有人状态属性在不在）
        NotifySensorProps();
        RefreshSensorText(DateTime.Now);
    }

    /// <summary>规格 / 型号变化后，传感器状态卡依赖的几个计算属性一起通知刷新。</summary>
    private void NotifySensorProps()
    {
        OnPropertyChanged(nameof(IsBodySensor));
        OnPropertyChanged(nameof(IsContactSensor));
        OnPropertyChanged(nameof(IsPresenceLike));
        OnPropertyChanged(nameof(SensorKindText));
        OnPropertyChanged(nameof(SensorKindHint));
        OnPropertyChanged(nameof(SensorCardTitle));
        OnPropertyChanged(nameof(HasSensorCard));
        OnPropertyChanged(nameof(SensorHasReadings));
        OnPropertyChanged(nameof(SensorNoReadings));
    }

    // ===== 电子围栏传感器：设备群（成员设备在线 / 离线） =====

    [JsonIgnore] private AiniceFenceSchema? _fenceSchema;
    [JsonIgnore] private bool _fenceLoaded;
    [JsonIgnore] private bool _fenceGroupKnown;
    [JsonIgnore] private bool _fenceGroupOnline;
    [JsonIgnore] private int _fenceGroupOnlineMinutes;
    [JsonIgnore] private int _fenceGroupOfflineMinutes;
    [JsonIgnore] private readonly List<AiniceFenceMemberState> _fenceMembers = new();

    /// <summary>设备群规格：规格里有 device-group 服务时非空，详情页据此铺「设备群」卡。</summary>
    [JsonIgnore]
    public AiniceFenceSchema? FenceSchema
    {
        get => _fenceSchema;
        private set
        {
            if (ReferenceEquals(_fenceSchema, value)) return;
            _fenceSchema = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFencePanel));
            OnPropertyChanged(nameof(IsFenceSensor));
            OnPropertyChanged(nameof(SensorKindText));
            OnPropertyChanged(nameof(SensorKindHint));
        }
    }

    /// <summary>详情页是否铺「设备群」卡。</summary>
    [JsonIgnore] public bool HasFencePanel => FenceSchema is { Valid: true };

    /// <summary>全部成员（按序号，含未绑定、不显示的槽位）。</summary>
    [JsonIgnore] public IReadOnlyList<AiniceFenceMemberState> FenceMembers => _fenceMembers;

    /// <summary>在线成员（按序号），列表里排在上面。</summary>
    public ObservableCollection<AiniceFenceMemberState> FenceOnlineMembers { get; } = new();

    /// <summary>离线成员（按序号），排在在线成员下面。</summary>
    public ObservableCollection<AiniceFenceMemberState> FenceOfflineMembers { get; } = new();

    [JsonIgnore] public bool HasFenceOnlineMembers => FenceOnlineMembers.Count > 0;
    [JsonIgnore] public bool HasFenceOfflineMembers => FenceOfflineMembers.Count > 0;

    /// <summary>整群概况，如「2 台在线 · 共 9 台」；还没读到时不写。</summary>
    [JsonIgnore]
    public string FenceSummaryText
    {
        get
        {
            var total = FenceOnlineMembers.Count + FenceOfflineMembers.Count;
            if (total == 0) return _fenceLoaded ? "还没有设备加入设备群" : "";
            return $"{FenceOnlineMembers.Count} 台在线 · 共 {total} 台";
        }
    }

    /// <summary>设备群整体状态：在线 / 离线（读取前为空）。</summary>
    [JsonIgnore] public bool FenceGroupKnown => _fenceGroupKnown;

    [JsonIgnore] public bool FenceGroupOnline => _fenceGroupOnline;

    [JsonIgnore] public string FenceGroupStateText => !_fenceGroupKnown ? "" : _fenceGroupOnline ? "在线" : "离线";

    /// <summary>设备群当前状态的持续时长（在线时取在线时长，离线时取离线时长）。</summary>
    [JsonIgnore] public string FenceGroupDurationText => !_fenceGroupKnown
        ? ""
        : AiniceFenceSchema.FormatDuration(_fenceGroupOnline ? _fenceGroupOnlineMinutes : _fenceGroupOfflineMinutes);

    /// <summary>按规格重建设备群成员表；规格里没有设备群服务时清空。</summary>
    private void ApplyFence(DeviceSpec spec)
    {
        var next = AiniceFenceSchema.Build(spec);
        _fenceMembers.Clear();
        FenceOnlineMembers.Clear();
        FenceOfflineMembers.Clear();
        _fenceLoaded = false;
        _fenceGroupKnown = false;
        _fenceGroupOnline = false;
        _fenceGroupOnlineMinutes = 0;
        _fenceGroupOfflineMinutes = 0;
        if (next != null)
            foreach (var m in next.Members)
                _fenceMembers.Add(new AiniceFenceMemberState(m));
        FenceSchema = next;
        RaiseFenceChanged();
    }

    /// <summary>回填设备群与各成员设备的在线状态、时长、上线方式、是否进群与绑定信息。</summary>
    public void ApplyFenceStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (FenceSchema is not { Valid: true } schema) return;
        var did = TargetDid;
        var any = false;

        if (schema.GroupOnlinePiid > 0 &&
            map.TryGetValue((did, schema.GroupSiid, schema.GroupOnlinePiid), out var gv) && gv != null)
        {
            _fenceGroupOnline = ToInt(gv) != 0;
            _fenceGroupKnown = true;
            any = true;
        }
        if (schema.GroupOnlineDurationPiid > 0 &&
            map.TryGetValue((did, schema.GroupSiid, schema.GroupOnlineDurationPiid), out var god) && god != null)
        {
            _fenceGroupOnlineMinutes = Math.Max(0, (int)Math.Round(ToDouble(god)));
            any = true;
        }
        if (schema.GroupOfflineDurationPiid > 0 &&
            map.TryGetValue((did, schema.GroupSiid, schema.GroupOfflineDurationPiid), out var gfd) && gfd != null)
        {
            _fenceGroupOfflineMinutes = Math.Max(0, (int)Math.Round(ToDouble(gfd)));
            any = true;
        }
        if (schema.GroupBindingInfoPiid > 0 && _fenceMembers.Count > 0 &&
            map.TryGetValue((did, schema.GroupSiid, schema.GroupBindingInfoPiid), out var gb) &&
            gb is string groupBinding)
        {
            var names = AiniceFenceSchema.TryExtractNames(groupBinding);
            for (var i = 0; i < names.Count && i < _fenceMembers.Count; i++)
                if (names[i] is { Length: > 0 } name && _fenceMembers[i].Name != name)
                    _fenceMembers[i].Name = name;
        }

        foreach (var m in _fenceMembers)
        {
            var d = m.Def;
            var touched = false;
            if (d.OnlineStatusPiid > 0 &&
                map.TryGetValue((did, d.Siid, d.OnlineStatusPiid), out var ov) && ov != null)
            {
                var online = ToInt(ov) != 0;
                if (m.IsOnline != online) m.IsOnline = online;
                touched = true;
                any = true;
            }
            if (d.OnlineDurationPiid > 0 &&
                map.TryGetValue((did, d.Siid, d.OnlineDurationPiid), out var od) && od != null)
            {
                var minutes = Math.Max(0, (int)Math.Round(ToDouble(od)));
                if (m.OnlineMinutes != minutes) m.OnlineMinutes = minutes;
                touched = true;
                any = true;
            }
            if (d.OfflineDurationPiid > 0 &&
                map.TryGetValue((did, d.Siid, d.OfflineDurationPiid), out var fd) && fd != null)
            {
                var minutes = Math.Max(0, (int)Math.Round(ToDouble(fd)));
                if (m.OfflineMinutes != minutes) m.OfflineMinutes = minutes;
                touched = true;
                any = true;
            }
            if (d.OnlineModePiid > 0 &&
                map.TryGetValue((did, d.Siid, d.OnlineModePiid), out var om) && om != null)
            {
                var mode = ToInt(om);
                if (m.OnlineMode != mode) m.OnlineMode = mode;
                touched = true;
                any = true;
            }
            if (d.JoinedGroupPiid > 0 &&
                map.TryGetValue((did, d.Siid, d.JoinedGroupPiid), out var jg) && jg != null)
            {
                var joined = ToInt(jg) != 0;
                if (m.IsJoined != joined) m.IsJoined = joined;
                touched = true;
                any = true;
            }
            if (d.BindingInfoPiid > 0 &&
                map.TryGetValue((did, d.Siid, d.BindingInfoPiid), out var bv) && bv is string binding)
            {
                m.RawBindingInfo = binding;
                var bound = AiniceFenceSchema.LooksBound(binding);
                if (m.HasBinding != bound) m.HasBinding = bound;
                var name = AiniceFenceSchema.TryExtractName(binding);
                if (name != null && m.Name != name) m.Name = name;
                touched = true;
                any = true;
            }
            if (touched && !m.HasState) m.HasState = true;
        }

        if (!any) return;
        // 设备群整体状态没读到时，按成员在线情况兜个底
        if (!_fenceGroupKnown)
        {
            var withState = _fenceMembers.Where(x => x.HasState).ToList();
            if (withState.Count > 0)
            {
                _fenceGroupKnown = true;
                _fenceGroupOnline = withState.Any(x => x.IsOnline);
            }
        }
        _fenceLoaded = true;
        SyncFenceLists();
        RaiseFenceChanged();
    }

    /// <summary>把可见成员按「在线在前、离线在后、各自按序号」排进两个列表集合。</summary>
    private void SyncFenceLists()
    {
        var online = _fenceMembers.Where(m => m.IsVisible && m.IsOnline).OrderBy(m => m.Number).ToList();
        var offline = _fenceMembers.Where(m => m.IsVisible && !m.IsOnline).OrderBy(m => m.Number).ToList();
        if (!online.SequenceEqual(FenceOnlineMembers))
        {
            FenceOnlineMembers.Clear();
            foreach (var m in online) FenceOnlineMembers.Add(m);
        }
        if (!offline.SequenceEqual(FenceOfflineMembers))
        {
            FenceOfflineMembers.Clear();
            foreach (var m in offline) FenceOfflineMembers.Add(m);
        }
    }

    private void RaiseFenceChanged()
    {
        OnPropertyChanged(nameof(HasFenceOnlineMembers));
        OnPropertyChanged(nameof(HasFenceOfflineMembers));
        OnPropertyChanged(nameof(FenceSummaryText));
        OnPropertyChanged(nameof(FenceGroupKnown));
        OnPropertyChanged(nameof(FenceGroupOnline));
        OnPropertyChanged(nameof(FenceGroupStateText));
        OnPropertyChanged(nameof(FenceGroupDurationText));
    }

    /// <summary>
    /// 回填一次传感器读数：有人状态（可空）、照度、设备自己报的无人时长。
    /// 状态从无到有 / 从无到有都更新「最近活动」，并当场重算状态文案——
    /// 抽屉里的「已持续 8 分钟 / 已无人 3 分钟」不需要另起定时器，跟着轮询走即可。
    /// </summary>
    public void ApplySensorReading(bool? active, double? lux, double? idleMinutes,
        double? activeMinutes, DateTime now)
    {
        var changed = false;
        if (active is { } isActive)
        {
            if (isActive)
            {
                if (_sensorActiveSince == null || SensorLastActiveAt == null) _sensorActiveSince = now;
                SensorLastActiveAt = now;
            }
            else if (_sensorActiveSince != null || SensorLastActiveAt == null)
            {
                // 首次读到「无人」时也把起点当现在，避免显示「已无人 0 分钟」的假精确
                _sensorActiveSince = null;
            }
            if (SensorStateKnown != true) { SensorStateKnown = true; changed = true; }
        }

        if (lux is { } lx)
        {
            SensorLux = lx;
            if (!HasSensorLux) { HasSensorLux = true; changed = true; }
        }

        if (idleMinutes is { } idle)
            _sensorIdleMinutes = idle;

        if (activeMinutes is { } activeMin)
            _sensorSomeoneMinutes = activeMin;

        if (changed || active != null || lux != null || idleMinutes != null || activeMinutes != null)
            RefreshSensorText(now, idleMinutes, activeMinutes);
    }

    /// <summary>设备上报的无人分钟数（no-motion-duration）；没有这个属性时为 null。</summary>
    [JsonIgnore] private double? _sensorIdleMinutes;

    /// <summary>设备上报的有人分钟数（has-someone-duration）；没有这个属性时为 null。</summary>
    [JsonIgnore] private double? _sensorSomeoneMinutes;

    /// <summary>最近一次读到的接触状态：true = 磁铁贴合（门窗关闭）。</summary>
    [JsonIgnore] private bool? _contactClosed;

    /// <summary>
    /// 回填一次门窗传感器读数：接触状态（true 贴合 / false 分开）与光照。
    /// 光照在门窗传感器 2 代上只有弱 / 强两档，文案由调用方先折好传进来，
    /// 没给文案时保留上一拍的值，卡片标签不会在两拍之间闪没。
    /// </summary>
    public void ApplyContactReading(bool? closed, string? lightText, string? lightLevel, DateTime now)
    {
        if (closed is { } value)
        {
            _contactClosed = value;
            if (!SensorStateKnown) SensorStateKnown = true;
            SensorActive = value;
            SensorAlert = !value;
        }

        if (!string.IsNullOrEmpty(lightText))
        {
            SensorLuxText = lightText;
            SensorLuxLevel = lightLevel ?? "";
            if (!HasSensorLux) HasSensorLux = true;
        }

        if (closed != null) RefreshSensorText(now);
    }

    /// <summary>门窗状态的两行文案：状态 + 磁铁位置，供状态卡直接用。</summary>
    private void RefreshContactText()
    {
        if (_contactClosed is not { } closed) return;
        SensorStateText = closed ? "已关闭" : "已打开";
        SensorDetailText = closed ? "磁铁已贴合" : "磁铁已分开";
    }

    /// <summary>按当前原始状态重算状态文案与照度档位。now 由调用方给，便于同一拍内所有设备用同一个时刻。</summary>
    public void RefreshSensorText(DateTime now, double? idleMinutes = null, double? activeMinutes = null)
    {
        // 门窗传感器只说开合，不套人体传感器那套「有人多久 / 已无人多久」
        if (IsContactSensor)
        {
            RefreshContactText();
            return;
        }

        if (idleMinutes is { } idle) _sensorIdleMinutes = idle;
        if (activeMinutes is { } activeMin) _sensorSomeoneMinutes = activeMin;

        if (SensorStateKnown)
        {
            // 有开始时刻就是当前有人；无人时 _sensorActiveSince 在 ApplySensorReading 里已清空，
            // 不能拿「最近活动时刻」当现在有人，否则人走了卡片还一直亮着「有人」
            var active = _sensorActiveSince != null;
            SensorActive = active;
            if (active)
            {
                var since = _sensorActiveSince ?? now;
                SensorStateText = IsPresenceLike ? "有人" : "有人移动";
                // 人在传感器自己会报「有人持续多久」，比本机从首次看到有人起算更准；
                // 设备没报时才用本机记录（例如刚启动、或型号不提供这个属性）
                SensorDetailText = _sensorSomeoneMinutes is { } someoneMin && someoneMin > 0
                    ? $"已持续 {FormatMinutes(someoneMin)}"
                    : $"已持续 {AgoText(now - since)}";
            }
            else
            {
                SensorStateText = IsPresenceLike ? "无人" : "无人移动";
                if (_sensorIdleMinutes is { } idleMin && idleMin > 0)
                    SensorDetailText = $"已无人 {FormatMinutes(idleMin)}";
                else if (SensorLastActiveAt is { } last)
                    SensorDetailText = $"已无人 {AgoText(now - last)}";
                else
                    SensorDetailText = "等待传感器上报";
            }
        }

        if (SensorLux is { } lux)
        {
            SensorLuxText = $"{lux:0} lx";
            SensorLuxLevel = LuxLevel(lux);
            if (!HasSensorLux) HasSensorLux = true;
        }
    }

    private static string AgoText(TimeSpan span)
    {
        var minutes = (int)Math.Floor(span.TotalMinutes);
        if (minutes < 1) return "不到 1 分钟";
        if (minutes < 60) return $"{minutes} 分钟";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分";
    }

    private static string FormatMinutes(double minutes) =>
        minutes < 60 ? $"{(int)Math.Round(minutes)} 分钟"
        : $"{minutes / 60:0.#} 小时";

    /// <summary>照度档位（对齐米家光照记录的暗 / 适宜 / 明亮口径）。</summary>
    public static string LuxLevel(double lux) => lux switch
    {
        < 10 => "黑暗",
        < 100 => "偏暗",
        < 500 => "适宜",
        < 1500 => "明亮",
        _ => "强光"
    };


    /// <summary>只报累计耗电量、没有瞬时功率的设备（空调、浴霸）：详情里给一个「查一下」，
    /// 按开机时段的电量差折算平均功率，不常驻刷新。</summary>
    [JsonIgnore]
    public bool HasEnergyCounter => Spec is { } s
        && (s.FindMetric("power-consumption") ?? s.FindProp("power-consumption")) is not null
        && (s.FindMetric("electric-power") ?? s.FindProp("electric-power")) is null;

    /// <summary>本次开机的起点时刻（本地时间）；关机结算后清空。只用来折算运行功率。</summary>
    [JsonIgnore] public DateTime? RunStartedAt { get; set; }

    /// <summary>本次开机起点那一刻的累计电量（kWh），与 <see cref="RunStartedAt"/> 配对。</summary>
    [JsonIgnore] public double? RunStartKwh { get; set; }

    /// <summary>上一次完整运行段的平均功率（W）与起止时间，关机时结算写入。</summary>
    [JsonIgnore] public double? LastRunWatts { get; set; }
    [JsonIgnore] public DateTime? LastRunStart { get; set; }
    [JsonIgnore] public DateTime? LastRunEnd { get; set; }

    /// <summary>
    /// 最近一次读到的空气读数：标准键（pm2.5 / pm10 / hcho / tvoc / co2）→ 已按展示单位归一的数值。
    /// 跟卡片外显配置无关，也不参与卡片副标题——首页那排空气小卡统一从这里取，
    /// 醛类和 TVOC 已在回填时折成 mg/m³（规格按 µg/m³ 报的机型不会差三个数量级）。
    /// </summary>
    [JsonIgnore] public Dictionary<string, double> AirReadings { get; } = new(StringComparer.Ordinal);

    // ===== 用水读数：热水器/净水器的水表、流量、水温与水质 =====

    /// <summary>水表读数（升）：热水器把每次完成的「单次用水」累加成一个只增不减的水表，
    /// 净水器直接用累计制水量；首页用水卡用相邻两次采样的差值算这一段用了多少水。</summary>
    [JsonIgnore] public double? WaterLiters { get; set; }

    /// <summary>最近一次读到的水流量（L/min，燃气热水器的 discharge-water 按 0.1 单位折回）。</summary>
    [JsonIgnore] public double? WaterFlowLpm { get; set; }

    /// <summary>热水器当前水温（℃）。这类设备的 temperature 是水温，不是室温。</summary>
    [JsonIgnore]
    public double? WaterTempC
    {
        get => _waterTempC;
        set
        {
            if (_waterTempC == value) return;
            _waterTempC = value;
            // 详情首屏的「当前水温」与目标水温并排显示，读数变了要立刻跟上
            OnPropertyChanged(nameof(WaterTempText));
            OnPropertyChanged(nameof(HasWaterTempReading));
        }
    }

    private double? _waterTempC;

    /// <summary>热水器进水温度（℃）。</summary>
    [JsonIgnore] public double? InputWaterTempC { get; set; }

    /// <summary>净水器出水 TDS（ppm）。</summary>
    [JsonIgnore] public double? TdsOut { get; set; }

    /// <summary>净水器进水 TDS（ppm）。</summary>
    [JsonIgnore] public double? TdsIn { get; set; }

    /// <summary>热水器工作状态：0 待机 / 1 用水中 / 2 预热中（按规格枚举回填）。</summary>
    [JsonIgnore] public int WaterStatus { get; set; }

    /// <summary>本次用水升数（燃气热水器 water-level，用完会清零），只用于实时显示，不能直接当累计表。</summary>
    [JsonIgnore] public double? SessionWaterLiters { get; set; }

    /// <summary>水表是否已经起好基线：第一次读到「单次用水」时只记基线，不把历史记录算进今天。</summary>
    [JsonIgnore] public bool WaterMeterInit { get; set; }

    /// <summary>上一次的「单次用水」读数（升）：变化一次就代表刚完成一次用水，累加进 <see cref="WaterLiters"/>。</summary>
    [JsonIgnore] public double? LastSingleWaterLiters { get; set; }

    /// <summary>这台机器确实能读「单次用水」：读到过就不再用 water-level 增量兜底，免得两套计数重复。</summary>
    [JsonIgnore] public bool UsesSingleWater { get; set; }

    /// <summary>没有「单次用水」记录的机型退化为累计 water-level 增量时，上一次的读数。</summary>
    [JsonIgnore] public double? LastSessionWaterLevelLiters { get; set; }

    /// <summary>正在放热水（工作状态 = 用水中）。</summary>
    [JsonIgnore] public bool IsUsingWater => WaterStatus == 1;

    /// <summary>有没有水表读数：首页用水卡只挑这些设备，没有水表的普通设备不占位置。</summary>
    [JsonIgnore] public bool HasWaterMeter => WaterLiters.HasValue;

    /// <summary>
    /// 能不能报用水量：本地水表已经读到，或规格里有 usage-report 的耗水量/耗气量
    /// （燃气热水器按次上报，等第一单洗完才出数，卡片不能等到那时才认这台设备）；
    /// 净水器只要有累计制水属性就算——第一次轮询前也能出现在用水卡里。
    /// </summary>
    [JsonIgnore] public bool HasWaterUsage =>
        HasWaterMeter
        || (CategoryName == "water-heater" && Spec is { } s &&
            (s.UsageWaterProp != null || s.UsageGasProp != null))
        || (CategoryName == "water-purifier" && Spec?.CumuOutProp != null);

    // ===== 用气读数：燃气热水器的「单次用气」累加成只增气表 =====

    /// <summary>累计用气量（m³）：把热水器每次完成的「单次用气」累加成一个只增不减的气表。</summary>
    [JsonIgnore] public double? GasM3 { get; set; }

    /// <summary>最近一次完成的单次用气（m³），只用于卡片上「本次」提示，不参与累计。</summary>
    [JsonIgnore] public double? SessionGasM3 { get; set; }

    /// <summary>气表是否已经起好基线：第一次读到「单次用气」时只记基线，不把历史记录算进今天。</summary>
    [JsonIgnore] public bool GasMeterInit { get; set; }

    /// <summary>上一次的「单次用气」读数（m³）：变化一次就代表刚完成一次用气，累加进 <see cref="GasM3"/>。</summary>
    [JsonIgnore] public double? LastSingleGasM3 { get; set; }

    /// <summary>有没有气表读数：首页用气卡只挑这些设备。</summary>
    [JsonIgnore] public bool HasGasMeter => GasM3.HasValue;

    /// <summary>
    /// 能不能报用气量：本地气表已经读到，或规格里带 usage-report 的耗气量。
    /// 电热水器没有耗气属性，不会被算成气源。
    /// </summary>
    [JsonIgnore] public bool HasGasUsage =>
        HasGasMeter || (CategoryName == "water-heater" && Spec?.UsageGasProp != null);

    // ===== 耗材（滤芯/刷头 life-level、电量 battery-level/charge-progress 百分比） =====

    /// <summary>规格里的耗材余量项；随规格解析重建，卡片与抽屉按需展示。</summary>
    [JsonIgnore] public List<ConsumableState> Consumables { get; } = new();

    [JsonIgnore] public bool HasConsumables => Consumables.Count > 0;
    [JsonIgnore] public bool HasConsumableWarning => Consumables.Any(c => c.IsLow);

    /// <summary>耗材值变化后刷新汇总标记（抽屉图示与环境概览的「耗材不足」）。</summary>
    public void RefreshConsumableFlags()
    {
        OnPropertyChanged(nameof(HasConsumables));
        OnPropertyChanged(nameof(HasConsumableWarning));
        // 电量项变了：电池摄像头的当前电量与耗电提示跟着换
        OnPropertyChanged(nameof(BatteryState));
        OnPropertyChanged(nameof(BatteryPercent));
        OnPropertyChanged(nameof(BatteryCameraTip));
        // 扫地机 / 洗地机电量文案跟着耗材变化一起刷新
        OnPropertyChanged(nameof(VacuumBatteryText));
        OnPropertyChanged(nameof(MoppingMachineBatteryText));
    }

    // ===== 小爱音箱：音量与播放 =====

    /// <summary>是否为可控制的小爱音箱（按 spec 大类判定，规格缺失时看有没有 volume/文本指令）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isSpeaker;

    /// <summary>音箱音量 0–100，轮询回填；拖动滑杆时由本地值先行。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _speakerVolume = 50;

    /// <summary>本地播放态：下发播放/暂停后翻转，接口没有统一回读。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isPlaying;

    [JsonIgnore] public int SpeakerVolumeSiid { get; private set; }
    [JsonIgnore] public int SpeakerVolumePiid { get; private set; }
    [JsonIgnore] public int PlaySiid { get; private set; }
    [JsonIgnore] public int PlayAiid { get; private set; }
    [JsonIgnore] public int PauseSiid { get; private set; }
    [JsonIgnore] public int PauseAiid { get; private set; }
    [JsonIgnore] public int TogglePlaySiid { get; private set; }
    [JsonIgnore] public int TogglePlayAiid { get; private set; }
    [JsonIgnore] public int PreviousSiid { get; private set; }
    [JsonIgnore] public int PreviousAiid { get; private set; }
    [JsonIgnore] public int NextSiid { get; private set; }
    [JsonIgnore] public int NextAiid { get; private set; }
    [JsonIgnore] public int TextDirectiveSiid { get; private set; }
    [JsonIgnore] public int TextDirectiveAiid { get; private set; }

    /// <summary>
    /// 文本指令的静默标志入参：规格声明成 bool 还是 uint8 决定下发 true/false 还是 0/1。
    /// 小爱音箱mini（lx01）这类是 uint8，传布尔会被云端判值错误。
    /// </summary>
    [JsonIgnore] public SpecPropertyDef? TextDirectiveSilentArg { get; private set; }

    /// <summary>播放状态回读（playing-state）：1 播放中、0 停止、2 暂停。</summary>
    [JsonIgnore] public int PlayingStateSiid { get; private set; }
    [JsonIgnore] public int PlayingStatePiid { get; private set; }

    /// <summary>播放状态原值（playing-state 枚举）：0 停止、1 播放中、2 暂停。
    /// 音箱规格里只有这一个状态枚举，没有任何曲目文本属性，所以「正在播放什么」拿不到，只能报状态。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _playingState;

    /// <summary>是否支持 execute-text-directive（小爱语音指令依赖这个动作）。</summary>
    [JsonIgnore] public bool HasTextDirective => TextDirectiveSiid > 0 && TextDirectiveAiid > 0;

    /// <summary>静默标志的候选写法：规格声明类型优先，其余是旧固件的兼容写法。</summary>
    public IReadOnlyList<object> TextDirectiveSilentFlags(bool silent) =>
        SpeakerTextDirective.SilentFlags(TextDirectiveSilentArg, silent);

    /// <summary>按设备规格解析出的控制参数；为空表示还没拿到规格，走旧版 siid=2/piid=1 兜底。</summary>
    [property: JsonIgnore] [ObservableProperty] private DeviceSpec? _spec;

    /// <summary>是否有整机 bool 电源开关（灯/插座/空调/浴霸）。多路开关走 <see cref="Channels"/>。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _hasPower;

    /// <summary>整机电源开关的 siid/piid（规格可写 on 优先，未解析时回落 2/1）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _powerSiid = 2;
    [property: JsonIgnore] [ObservableProperty] private int _powerPiid = 1;

    /// <summary>
    /// 电源只有开机/关机动作（红外遥控器类设备），规格里没有可写 on 属性。
    /// 与 <see cref="HasPower"/> 互斥：一个走属性下发，一个走动作下发。
    /// </summary>
    [JsonIgnore] public bool HasActionPower { get; private set; }

    /// <summary>开机动作的 siid/aiid（<see cref="HasActionPower"/> 为 true 时有效）。</summary>
    [JsonIgnore] public int PowerOnSiid { get; private set; }
    [JsonIgnore] public int PowerOnAiid { get; private set; }

    /// <summary>关机动作的 siid/aiid（<see cref="HasActionPower"/> 为 true 时有效）。</summary>
    [JsonIgnore] public int PowerOffSiid { get; private set; }
    [JsonIgnore] public int PowerOffAiid { get; private set; }

    /// <summary>多路开关/虚拟子设备的每一路可写 on。无规格时为空的集合。</summary>
    [JsonIgnore] public ObservableCollection<SwitchChannelState> Channels { get; } = new();

    /// <summary>
    /// 米家给每一路起的键名（来自 .sN 子设备名，siid → 键名）；空表示这一路没改过名，
    /// 沿用规格里的「左键 / 右键」。设备实例随设备列表换代，不落盘。
    /// </summary>
    [JsonIgnore] private readonly Dictionary<int, string> _childChannelNames = new();

    /// <summary>
    /// 米家把每一路（.sN 子设备）分到的房间（siid → 房间名）；空表示没单独分、跟父设备走。
    /// 和键名一样不落盘：设备列表刷新时重新从子设备贴回来。
    /// </summary>
    [JsonIgnore] private readonly Dictionary<int, string> _childChannelRooms = new();

    /// <summary>
    /// 下发/查询真正要打的 did：虚拟子设备 did 形如 &lt;parent&gt;.sN，
    /// 米家只认父设备 + 通道 siid，直接打子 did 会卡住后报错。
    /// </summary>
    [JsonIgnore] public string TargetDid { get; private set; } = "";
    [JsonIgnore] public int ChannelSiid { get; private set; }
    [JsonIgnore] public bool IsVirtual => ChannelSiid > 0;

    // ---- 喂食器：份数选择 + 立即喂食（常用操作放首屏，不埋进高级设置） ----

    /// <summary>可选份数：点选只改选中态，点「立即喂食」才真正下发，防误触。</summary>
    public ObservableCollection<FeederPortionVm> FeederPortions { get; } = new();

    /// <summary>份数表建好后才亮面板：抽屉绑定的是这个开关，不能等集合自己通知。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _hasFeederPanel;
    [property: JsonIgnore] [ObservableProperty] private bool _hasFeederPortions;

    [property: JsonIgnore] [ObservableProperty] private int _feederPortion = 1;
    [property: JsonIgnore] [ObservableProperty] private bool _feederBusy;

    /// <summary>出粮 DP 的本地伪 siid/piid（规格里是 manual-feed 那条），抽屉打开时按规格填一次。</summary>
    public int FeederFeedSiid { get; set; }
    public int FeederFeedPiid { get; set; }

    /// <summary>喂食计划（meal_plan 解出来的条目）；解不出就是空，原始值在「协议能力（调试）」里。</summary>
    public List<TuyaFeederPlanItem> FeederPlanItems { get; } = new();

    /// <summary>计划解出来的行数大于 0：界面上用它切换「时间表 / 未识别」两种显示。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _hasFeederPlan;

    /// <summary>能不能在抽屉里直接改喂食计划（涂鸦设备的 meal_plan 可写功能点）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _canEditFeederPlan;

    /// <summary>读态没有可显示计划时的占位文案（没设过计划 / 格式未识别）。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _feederPlanPlaceholder = "";

    /// <summary>正在编辑喂食计划：时间表切到草稿编辑面板。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isEditingFeederPlan;

    /// <summary>喂食计划草稿（编辑面板里的逐条时间 / 份数 / 星期）。</summary>
    public ObservableCollection<FeederPlanEntryVm> FeederPlanDraft { get; } = new();

    [property: JsonIgnore] [ObservableProperty] private bool _feederPlanBusy;
    [property: JsonIgnore] [ObservableProperty] private string _feederPlanMessage = "";

    /// <summary>非编辑态才显示保存回执（编辑态的回执在编辑面板底部，不重复显示）。</summary>
    [JsonIgnore] public bool ShowFeederPlanNotice => !IsEditingFeederPlan && FeederPlanMessage.Length > 0;

    /// <summary>保存回执是不是失败提示（决定回执胶囊用警告色还是主色）。</summary>
    [JsonIgnore] public bool FeederPlanNoticeIsError =>
        FeederPlanMessage.Length > 0 && !FeederPlanMessage.StartsWith("喂食计划已保存", StringComparison.Ordinal);

    partial void OnIsEditingFeederPlanChanged(bool value) => OnPropertyChanged(nameof(ShowFeederPlanNotice));
    partial void OnFeederPlanMessageChanged(string value)
    {
        OnPropertyChanged(nameof(ShowFeederPlanNotice));
        OnPropertyChanged(nameof(FeederPlanNoticeIsError));
    }

    /// <summary>喂食记录：按月份 → 天分组的可折叠列表（最新的月份 / 天排最前）。</summary>
    public ObservableCollection<FeederLogMonthVm> FeederLogMonths { get; } = new();

    [property: JsonIgnore] [ObservableProperty] private bool _feederHistoryBusy;
    [property: JsonIgnore] [ObservableProperty] private string _feederLogsMessage = "";
    [property: JsonIgnore] [ObservableProperty] private bool _hasFeederLogs;
    [property: JsonIgnore] [ObservableProperty] private int _feederLogCount;

    /// <summary>是否灯（决定抽屉显示亮度/色温面板）。</summary>
    [JsonIgnore] public bool IsLight => Category == "light";

    /// <summary>
    /// 是否浴霸：大类标准写法是 bath-heater；个别第三方型号没给 spec_type，
    /// 按型号段里的 bhf / bathheater 兜底（浴霸的整机开关实际控的是照明）。
    /// </summary>
    [JsonIgnore]
    public bool IsBathHeater
    {
        get
        {
            if (Category == "bath-heater") return true;
            var m = Model.ToLowerInvariant();
            return m.Contains(".bhf", StringComparison.Ordinal)
                   || m.Contains("bathheater", StringComparison.Ordinal)
                   || m.Contains("bath-heater", StringComparison.Ordinal)
                   || m.Contains("bath_heater", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 浴霸控制模型：照明 / 夜灯 / 取暖 / 吹风 / 换气等常用功能，以及档位与目标温度。
    /// 全部按设备规格生成；规格还没到手或不是浴霸时为 null。
    /// </summary>
    [property: JsonIgnore] [ObservableProperty] private BathHeaterSchema? _bathSchema;

    partial void OnBathSchemaChanged(BathHeaterSchema? value)
    {
        OnPropertyChanged(nameof(HasBathPanel));
        OnPropertyChanged(nameof(BathStatusText));
        OnPropertyChanged(nameof(ShowPowerCard));
        OnPropertyChanged(nameof(ShowLightPanel));
    }

    /// <summary>详情页是否出浴霸专用控制区（有常用功能、档位或目标温度才出）。</summary>
    [JsonIgnore] public bool HasBathPanel => IsBathHeater && BathSchema is { Valid: true };

    /// <summary>顶部摘要：现在开着照明 / 取暖 / 换气中的哪几项。</summary>
    [JsonIgnore] public string BathStatusText => BathSchema?.StatusText ?? "—";

    /// <summary>浴霸功能开关变化后刷新顶部摘要。</summary>
    public void NotifyBathStateChanged() => OnPropertyChanged(nameof(BathStatusText));

    /// <summary>
    /// 路由器控制模型：WiFi / 访客 WiFi / 指示灯 / 双频合一，以及上网方式、IP、在线时长、
    /// WiFi 名称、信道、运行状态。全部按设备规格生成；不是路由器或规格里无可控项时为 null。
    /// </summary>
    [property: JsonIgnore] [ObservableProperty] private RouterSchema? _routerSchema;

    partial void OnRouterSchemaChanged(RouterSchema? value) => OnPropertyChanged(nameof(HasRouterPanel));

    /// <summary>详情页是否出路由器专用区（有常用开关或连接信息才出）。</summary>
    [JsonIgnore] public bool HasRouterPanel => IsRouter && RouterSchema is { Valid: true };

    /// <summary>
    /// 路由器详情里的「接入设备」清单（云端 device_list）。不是路由器时为空；
    /// 面板本身带摘要与展开状态，数据按需读取，不跟着设备缓存落盘。
    /// </summary>
    [property: JsonIgnore] [ObservableProperty] private RouterClientsPanel? _routerClients;

    partial void OnRouterClientsChanged(RouterClientsPanel? value) => OnPropertyChanged(nameof(HasRouterClients));

    [JsonIgnore] public bool HasRouterClients => IsRouter && RouterClients != null;

    /// <summary>路由器最近一次读到的下载速度（KB/s，固件原值，未乘倍率）：改倍率时用它重排文字。</summary>
    [JsonIgnore] public double? DownloadKbps { get; set; }

    /// <summary>路由器最近一次读到的上传速度（KB/s，固件原值，未乘倍率）。</summary>
    [JsonIgnore] public double? UploadKbps { get; set; }

    /// <summary>用一轮读取结果回填路由器开关与连接信息。</summary>
    public void ApplyRouterStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        RouterSchema?.Apply(this, map);
    }

    /// <summary>
    /// 详情页是否显示亮度 / 色温面板：灯永远显示；浴霸按规格里有亮度或色温才显示
    /// （浴霸的灯和照明开关是同一路，开关本身走整机电源 / 照明按钮）。
    /// 风扇灯、晾衣架这类设备自己的灯也在 light 服务里，同样按规格把滑杆放出来。
    /// </summary>
    [JsonIgnore]
    public bool ShowLightPanel => IsBathHeater
        ? LightSchema is { HasBrightness: true } or { HasColorTemp: true }
        : IsLight || LightSchema is { Valid: true };

    /// <summary>整机电源实际落在灯服务上（浴霸的开关就是照明）。</summary>
    [JsonIgnore]
    public bool PowerIsLight => IsBathHeater && Spec?.FindProp(PowerSiid, PowerPiid) is { } p &&
                               BathHeaterSchema.IsLightService(p.ServiceName);

    /// <summary>详情电源卡的标题：浴霸的整机开关控的是照明，直接把话说清楚。</summary>
    [JsonIgnore] public string PowerCardTitle => PowerIsLight ? "照明" : "电源";

    /// <summary>浴霸取暖目标温度（部分型号可调，范围取规格）。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _bathTargetTemp = 40;

    partial void OnBathTargetTempChanged(double value) =>
        OnPropertyChanged(nameof(BathTargetTempInput));

    /// <summary>目标温度步进器写入点，由详情抽屉接到下发逻辑。</summary>
    [JsonIgnore] public Action<double>? BathTargetTempSink { get; set; }

    /// <summary>步进器读到的当前目标温度；写回时转给 <see cref="BathTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double BathTargetTempInput
    {
        get => BathTargetTemp;
        set => BathTargetTempSink?.Invoke(value);
    }

    /// <summary>下发失败或设备回读后把界面拨回真实值。</summary>
    public void RefreshBathTargetTempInput() => OnPropertyChanged(nameof(BathTargetTempInput));

    /// <summary>
    /// 用一轮读取结果回填浴霸功能状态：模式枚举按「当前取值是不是这一档」点亮，
    /// bool 属性直接按真假；档位与目标温度一并回填。
    /// </summary>
    public void ApplyBathStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (BathSchema is not { } schema) return;

        foreach (var f in schema.Functions)
        {
            if (!map.TryGetValue((TargetDid, f.Siid, f.Piid), out var raw) || raw == null) continue;
            // 记下灯光模式，主灯重新打开时据此恢复夜灯档
            if (f.Kind == BathFunctionKind.NightLight && f.IsMode) LightMode = ToInt(raw);
            var on = f.IsMode ? ToInt(raw) == f.OnValue : raw is true;
            // light.mode 的夜灯档：主灯关着就不算夜灯开着，避免面板显示与实际相反
            if (on && f.RequiresLight && !IsOn) on = false;
            if (f.IsOn != on) f.IsOn = on;
        }

        if (schema.HasHeatLevels &&
            map.TryGetValue((TargetDid, schema.HeatLevelSiid, schema.HeatLevelPiid), out var hv) && hv != null)
        {
            var value = ToInt(hv);
            foreach (var o in schema.HeatLevels) o.IsSelected = o.Value == value;
        }

        if (schema.HasFanLevels &&
            map.TryGetValue((TargetDid, schema.FanLevelSiid, schema.FanLevelPiid), out var fv) && fv != null)
        {
            var value = ToInt(fv);
            foreach (var o in schema.FanLevels) o.IsSelected = o.Value == value;
        }

        if (schema.HasBlowLevels &&
            map.TryGetValue((TargetDid, schema.BlowLevelSiid, schema.BlowLevelPiid), out var blv) && blv != null)
        {
            var value = ToInt(blv);
            foreach (var o in schema.BlowLevels) o.IsSelected = o.Value == value;
        }

        if (schema.HasVentLevels &&
            map.TryGetValue((TargetDid, schema.VentLevelSiid, schema.VentLevelPiid), out var vlv) && vlv != null)
        {
            var value = ToInt(vlv);
            foreach (var o in schema.VentLevels) o.IsSelected = o.Value == value;
        }

        if (schema.HasTargetTemp &&
            map.TryGetValue((TargetDid, schema.TargetTempSiid, schema.TargetTempPiid), out var tv) && tv != null)
        {
            var temp = ToDouble(tv);
            if (temp > 60) temp /= 10; // 少数规格按 0.1℃ 上报
            temp = Math.Clamp(temp, schema.TargetTempMin, schema.TargetTempMax);
            if (temp >= 1 && Math.Abs(BathTargetTemp - temp) > 0.01) BathTargetTemp = temp;
        }

        // 完整模式下拉里选了淋浴 / 工作中这类没做成按钮的档，标题也跟上
        if (schema.HasMode &&
            map.TryGetValue((TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
        {
            if (schema.ApplyRawMode(ToInt(mv)))
                NotifyBathStateChanged();
        }
    }

    /// <summary>
    /// 本地先把一枚浴霸按钮的开关态落下来：模式枚举的几档互斥，同一 siid/piid 的其余档一起熄灭。
    /// </summary>
    public void ApplyBathFunctionState(BathFunctionState function, bool on)
    {
        function.IsOn = on;
        if (BathSchema is not { } schema) return;
        if (function.Kind == BathFunctionKind.NightLight && function.IsMode)
            LightMode = on ? function.OnValue : function.OffValue;
        schema.ClearRawMode();
        if (!function.IsMode) return;
        foreach (var other in schema.Functions)
        {
            if (ReferenceEquals(other, function)) continue;
            if (!other.IsMode || other.Siid != function.Siid || other.Piid != function.Piid) continue;
            if (other.IsOn) other.IsOn = false;
        }
        NotifyBathStateChanged();
    }

    /// <summary>「停止浴霸」之后把除照明外的功能按钮一起熄掉。</summary>
    public void ClearBathFunctionStates()
    {
        if (BathSchema is not { } schema) return;
        schema.ClearRawMode();
        foreach (var f in schema.Functions)
            if (!f.IsLight && f.IsOn) f.IsOn = false;
        NotifyBathStateChanged();
    }

    private static int ToInt(object? v) => v switch
    {
        int i => i,
        long l => (int)l,
        double d => (int)Math.Round(d),
        string s when int.TryParse(s, out var i) => i,
        _ => 0
    };

    private static double ToDouble(object? v) => v switch
    {
        double d => d,
        int i => i,
        long l => l,
        string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0
    };


    // ===== 按键独立卡：多键开关在列表里拆成「一路一张卡」 =====

    /// <summary>这张卡代表哪台物理设备；null = 普通设备卡，不是拆出来的按键卡。</summary>
    [JsonIgnore] public MijiaDevice? ChannelCardParent { get; private set; }

    /// <summary>这张卡对应父设备的哪一路；与父设备的 <see cref="Channels"/> 共用同一个状态实例。</summary>
    [JsonIgnore] public SwitchChannelState? ChannelCardChannel { get; private set; }

    /// <summary>是不是从多键开关拆出来的按键卡。开关、在线态、房间、图标都跟着父设备走。</summary>
    [JsonIgnore] public bool IsChannelCard => ChannelCardParent is not null && ChannelCardChannel is not null;

    /// <summary>
    /// 卡片在各类清单里的唯一标识：普通设备就是 did，按键卡是「父 did#通道 siid」。
    /// 桌面分区、快捷键、选择弹窗都按它认人，同一个开关的几路才不会互相顶掉。
    /// </summary>
    [JsonIgnore] public string CardKey =>
        ChannelCardChannel is { } channel ? BuildChannelKey(Did, channel.Siid) : Did;

    /// <summary>按键卡的复合标识：did + 通道 siid；siid 为 0（整台）时退回 did。</summary>
    public static string BuildChannelKey(string did, int siid) =>
        siid > 0 ? $"{did}#{siid}" : did;

    /// <summary>拆「did#siid」；普通 did 原样返回 false。</summary>
    public static bool TryParseChannelKey(string? key, out string did, out int siid)
    {
        did = key ?? "";
        siid = 0;
        if (string.IsNullOrEmpty(key)) return false;

        var at = key.LastIndexOf('#');
        if (at <= 0 || at == key.Length - 1) return false;
        if (!int.TryParse(key[(at + 1)..], out var parsed) || parsed <= 0) return false;

        did = key[..at];
        siid = parsed;
        return true;
    }

    /// <summary>按 siid 找这一路；桌面 / 快捷键按复合 id 回按键卡时用。</summary>
    public SwitchChannelState? FindChannel(int siid) => Channels.FirstOrDefault(c => c.Siid == siid);

    /// <summary>
    /// 这一路绑定了真实设备，而那台设备本身就是灯：按键代表那盏灯，全屋灯光里也按一盏灯列出来。
    /// 正常入库时绑定就会标注（见 ApplyChannelBinds），这里兜住还没补标上的旧数据。
    /// </summary>
    [JsonIgnore] public bool IsBoundLightKey =>
        Channels.Any(c => c.IsBound && c.BoundDevice is { } bound && bound.IsLightLike);

    /// <summary>
    /// 卡片右侧这颗按钮是不是「按一下」而不是开 / 关：无线开关、凌动、无线遥控都没有
    /// 能代表所控灯亮灭的持久状态，只能按一次发一次事件。
    /// 绑定了真实设备的按键例外：卡片代表那台设备，直接当开 / 关用。
    /// </summary>
    [JsonIgnore] public bool CardPowerIsKey =>
        IsChannelCard
            ? ChannelCardChannel?.IsWirelessKey == true && ChannelCardChannel.IsBound != true
            : Channels.Count == 1 && Channels[0].IsWirelessKey && !Channels[0].IsBound;

    /// <summary>卡片电源键的悬停说明：按键和普通开关分开说。</summary>
    [JsonIgnore] public string CardPowerTip => CardPowerIsKey ? "按一下：等同于按一次这个按键" : "开 / 关";

    /// <summary>
    /// 按父设备的一路建一张只用于上屏的卡片。did 仍用父设备的，图标 / 房间 / 隐藏 / 加入桌面都跟着父设备；
    /// 开关态共用同一个 <see cref="SwitchChannelState"/>，卡片和详情抽屉不会各说各话。
    /// </summary>
    public static MijiaDevice CreateChannelCard(MijiaDevice parent, SwitchChannelState channel)
    {
        var card = new MijiaDevice
        {
            Did = parent.Did,
            Name = parent.Name,
            Model = parent.Model,
            SpecType = parent.SpecType,
            HomeId = parent.HomeId,
            Uid = parent.Uid,
            IsOnline = parent.IsOnline,
            SubclassId = parent.SubclassId,
            RoomName = parent.RoomName,
            // 实拍照是整台面板（双键就是整块双键），按键卡不继承：卡片改画单键面板的矢量图标
            ChannelCardParent = parent,
            ChannelCardChannel = channel
        };
        // 解析 did（父 did 原样保留）并建立卡片自己的控制模型；开关类不会因此长出整机电源
        card.ApplyLegacyDefaults();
        card.Channels.Add(channel);
        card.AttachChannelCard();
        card.SyncChannelCard();
        return card;
    }

    /// <summary>规格重解析会重建父设备的通道实例：按键卡按 siid 换绑到新实例上。</summary>
    public void RebindChannelCard(MijiaDevice parent, SwitchChannelState channel)
    {
        if (ReferenceEquals(ChannelCardParent, parent) && ReferenceEquals(ChannelCardChannel, channel))
        {
            SyncChannelCard();
            return;
        }

        DetachChannelCard();
        ChannelCardParent = parent;
        ChannelCardChannel = channel;
        Channels.Clear();
        Channels.Add(channel);
        AttachChannelCard();
        SyncChannelCard();
    }

    /// <summary>从父设备和通道上摘掉事件监听；卡片不再上屏时调用，避免列表刷新累积处理器。</summary>
    public void DetachChannelCard()
    {
        if (ChannelCardChannel is { } channel) channel.PropertyChanged -= OnChannelCardSourceChanged;
        if (ChannelCardParent is { } parent) parent.PropertyChanged -= OnChannelCardSourceChanged;
        ChannelCardChannel = null;
        ChannelCardParent = null;
    }

    private void AttachChannelCard()
    {
        if (ChannelCardChannel is { } channel) channel.PropertyChanged += OnChannelCardSourceChanged;
        if (ChannelCardParent is { } parent) parent.PropertyChanged += OnChannelCardSourceChanged;
    }

    private void OnChannelCardSourceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 只为真正影响卡片外显的属性重绑；父设备每拍回填的亮度、读数等不挨个刷一遍卡片
        if (sender is SwitchChannelState &&
            e.PropertyName is not (nameof(SwitchChannelState.IsOn) or nameof(SwitchChannelState.IsBusy)
                or nameof(SwitchChannelState.IsMarkedLight) or nameof(SwitchChannelState.DisplayName)
                or nameof(SwitchChannelState.RoomName) or nameof(SwitchChannelState.Label)
                or nameof(SwitchChannelState.IsWirelessKey) or nameof(SwitchChannelState.IconImage)
                or nameof(SwitchChannelState.IsBound)))
            return;
        if (sender is MijiaDevice &&
            e.PropertyName is not (nameof(MijiaDevice.IsOnline) or nameof(MijiaDevice.RoomName)
                or nameof(MijiaDevice.Icon) or nameof(MijiaDevice.CustomIcon)
                or nameof(MijiaDevice.IsHidden) or nameof(MijiaDevice.Name)
                or nameof(MijiaDevice.CardName) or nameof(MijiaDevice.IsOn)))
            return;

        SyncChannelCard();
    }

    /// <summary>把父设备 / 这一路的最新状态和本机命名同步到卡片上。</summary>
    public void SyncChannelCard()
    {
        if (ChannelCardParent is not { } parent || ChannelCardChannel is not { } channel) return;

        if (IsOnline != parent.IsOnline)
        {
            IsOnline = parent.IsOnline;
            OnPropertyChanged(nameof(IsOnline));
            OnPropertyChanged(nameof(ShowCardPower));
        }
        // 按键卡跟父设备用同一个图标口径：父设备那块面板的真机图照旧显示，
        // 没真机图时由 DeviceIconConverter 按父设备的 IconKey 画同款矢量图
        var desiredPhoto = parent.Icon;
        if (!ReferenceEquals(Icon, desiredPhoto))
            Icon = desiredPhoto;
        // 拆出来的按键卡单独选过图就用这一路的，没选过仍跟父设备整机图走
        var desiredIcon = channel.ChannelIcon ?? parent.CustomIcon;
        if (!ReferenceEquals(CustomIcon, desiredIcon))
            CustomIcon = desiredIcon;
        // 无线 / 凌动按键没有持久的开合状态：卡片只保留「按一下」的入口，不再跟着云端 on 亮灭；
        // 绑了真实设备的按键例外，卡片跟着被绑定设备的亮灭走
        var desiredOn = channel.IsWirelessKey ? (channel.IsBound && channel.IsOn) : channel.IsOn;
        if (IsOn != desiredOn) IsOn = desiredOn;
        if (IsBusy != channel.IsBusy) IsBusy = channel.IsBusy;
        if (IsHidden != parent.IsHidden) IsHidden = parent.IsHidden;
        OnPropertyChanged(nameof(CardPowerIsKey));
        OnPropertyChanged(nameof(CardPowerTip));

        // 本机单独改过房间 → 米家给这一路分的房间 → 父设备房间，三层口径和灯具归类一致
        var room = channel.RoomName;
        if (string.IsNullOrWhiteSpace(room)) room = parent.RoomName;
        if (!string.Equals(RoomName, room, StringComparison.Ordinal))
            SetRoomName(room);

        var custom = AppSettingsStore.GetChannelName(parent.TargetDid, channel.Siid);
        var keyName = string.IsNullOrWhiteSpace(custom) ? channel.DisplayName : custom;
        // 卡片只写键名：父设备名在房间页里挤不下，两栏卡片一律被截成「左键 · Yeelight …」
        if (!string.Equals(CardNameOverride, keyName, StringComparison.Ordinal))
            CardNameOverride = keyName;

        NotifyLightMarkChanged();
    }

    // ===== 灯具归类：插座 / 通断器 / 智能开关接的是灯时，由用户在本机标成灯具 =====

    /// <summary>整台设备按一盏灯算（没有通道、只有整机电源的插座 / 通断器）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isMarkedLight;

    /// <summary>本机保存的灯具标注：通道 siid，0 表示整台设备。规格晚到时也照它回填。</summary>
    [JsonIgnore] private int[] _lightMarks = Array.Empty<int>();

    /// <summary>
    /// 多键里有没有被标为灯的键。无线 / 凌动按键默认不算（它们只有事件），
    /// 但绑定真实设备后又标了灯的这一路要算：它按被绑定设备的状态统计。
    /// </summary>
    [JsonIgnore] public bool HasMarkedChannels =>
        Channels.Any(c => c.IsMarkedLight && (!c.IsWirelessKey || c.IsBound));

    /// <summary>本来就是灯：灯大类，或者图标按型号认出是灯（浴霸这类也归在灯光统计里）。</summary>
    [JsonIgnore] private bool IsNativeLight => IsLight || IconKey == "light";

    /// <summary>是不是一盏（或几盏）灯：真灯、整台标注、或其中几键标注。</summary>
    [JsonIgnore] public bool IsLightLike => IsNativeLight || IsMarkedLight || HasMarkedChannels;

    /// <summary>设备卡片上的「灯」角标：只在非真灯、被手动标过时出现。</summary>
    [JsonIgnore] public bool ShowLightMarkBadge => !IsNativeLight && IsLightLike;

    /// <summary>
    /// 多键面板里有按键被标成了灯：卡片右侧给灯泡开关，只控制标为灯的那几路。
    /// 整台标成灯的插座 / 单键开关、以及拆出来的按键卡走普通卡片开关，不在此列。
    /// </summary>
    [JsonIgnore] public bool ShowCardMarkedLightSwitch => Channels.Count > 1 && HasMarkedChannels;

    /// <summary>
    /// 卡片电源键的选中态：多键面板按「标为灯的键有没有亮着」算，其余跟整台 IsOn 一致。
    /// ToggleButton 的 TwoWay 绑定点下去先把目标态写进来，命令执行时按它逐路下发。
    /// </summary>
    [property: JsonIgnore] [ObservableProperty] private bool _cardPowerChecked;

    partial void OnCardPowerCheckedChanged(bool value)
    {
        // 只有普通设备 / 拆出来的按键卡靠这颗属性直接带 IsOn；多键面板在命令里逐路下发
        if (!ShowCardMarkedLightSwitch && IsOn != value) IsOn = value;
    }

    /// <summary>把卡片电源键的选中态从真实状态回填（多键面板正在下发时不回写，免得把刚点下的目标态顶回去）。</summary>
    public void SyncCardPowerChecked()
    {
        if (ShowCardMarkedLightSwitch && IsBusy) return;
        var desired = ShowCardMarkedLightSwitch ? LitLightUnits > 0 : IsOn;
        if (CardPowerChecked != desired) CardPowerChecked = desired;
    }

    /// <summary>这设备代表几盏灯：整台一盏，多键按标注的键数算。</summary>
    [JsonIgnore] public int LightUnitCount =>
        IsNativeLight || IsMarkedLight
            ? 1
            : Channels.Count(c => c.IsMarkedLight && (!c.IsWirelessKey || c.IsBound));

    /// <summary>
    /// 当前亮着的灯数（整台看 IsOn，多键只数标为灯且开着的键）。
    /// 绑定真实设备的按键按被绑定设备的状态算：设备离线时保留亮度显示，但不计入亮灯数。
    /// </summary>
    [JsonIgnore] public int LitLightUnits =>
        IsNativeLight || IsMarkedLight
            ? (IsOn ? 1 : 0)
            : Channels.Count(c => c.IsMarkedLight && (!c.IsWirelessKey || c.IsBound)
                && (c.IsBound ? c.BoundStateKnown && c.BoundIsOn : c.IsOn));

    /// <summary>标为灯的键数。</summary>
    [JsonIgnore] public int MarkedChannelCount =>
        Channels.Count(c => c.IsMarkedLight && (!c.IsWirelessKey || c.IsBound));

    /// <summary>「全部标为灯具 / 全部取消」的按钮文案（无线按键不参与）。</summary>
    [JsonIgnore] public string ChannelMarkAllText =>
        Channels.Any(c => !c.IsWirelessKey) && Channels.Where(c => !c.IsWirelessKey).All(c => c.IsMarkedLight)
            ? "全部取消"
            : "全部标为灯具";

    /// <summary>「全部标为灯具」只对多键有意义：一键的墙开点那一枚胶囊就够了。</summary>
    [JsonIgnore] public bool ChannelMarkAllVisible => Channels.Count(c => !c.IsWirelessKey) > 1;

    /// <summary>能算进灯光口径的键数：普通通断键全部算；无线键只有绑了真实设备（绑定即标注）才算。</summary>
    [JsonIgnore] public int MarkableChannelCount =>
        Channels.Count(c => !c.IsWirelessKey || c.IsMarkedLight);

    /// <summary>整块面板全是无线 / 凌动按键：这类没有通断态，界面只说「绑定」不说「标注」。</summary>
    [JsonIgnore] public bool AllWirelessKeys => Channels.Count > 0 && Channels.All(c => c.IsWirelessKey);

    /// <summary>已经绑定了真实设备的键数。</summary>
    [JsonIgnore] public int BoundChannelCount => Channels.Count(c => c.IsBound);

    /// <summary>折叠标题行右侧的标注摘要：收起时也能一眼看到标没标、标了几键。</summary>
    [JsonIgnore] public string LightMarkHeadline =>
        Channels.Count == 0
            ? IsMarkedLight ? "已标为灯" : "未标注"
            : AllWirelessKeys
                ? BoundChannelCount == 0
                    ? "无线按键"
                    : BoundChannelCount == Channels.Count ? "已绑定" : $"{BoundChannelCount} / {Channels.Count} 键已绑定"
                : MarkedChannelCount == 0 ? "未标注" : $"{MarkedChannelCount} / {MarkableChannelCount} 键";

    /// <summary>标注进度：一个键都没标时说明它们仍按普通开关处理。</summary>
    [JsonIgnore] public string ChannelMarkSummary => AllWirelessKeys
        ? Channels.Any(c => c.IsBound)
            ? "已绑定真实设备，这一键在全屋灯光里按一盏灯算"
            : "无线按键绑定一台真实的灯或插座后，才会按它的状态计入灯光"
        : MarkedChannelCount == 0
            ? "没标的键仍按普通开关算"
            : $"{MarkedChannelCount} / {MarkableChannelCount} 键已标为灯具";

    /// <summary>
    /// 能不能手动标成灯具：本身不是灯，但有可开关的电源 / 通道。
    /// 窗帘、空调、风扇、摄像头、音箱、网关、用水设备都有自己的归属，不掺进来。
    /// </summary>
    [JsonIgnore]
    public bool CanMarkAsLight =>
        !IsLight && IconKey != "light" && !HasNoCardPower && !IsCurtainLike && !IsAc && !IsFan
        && !IsCamera && !IsSpeaker && !IsHub && !IsWaterDevice && !IsValveDevice && !IsAirer
        && !HasAuxLights
        && (Channels.Count > 0 || HasPower || HasActionPower);

    /// <summary>
    /// 能不能替一盏灯报状态：本身不是灯、但有可读的整机开关（插座、单键通断器）。
    /// 无线按键自己没状态，空调 / 风扇 / 窗帘 / 摄像头这些也不当灯算。
    /// </summary>
    [JsonIgnore]
    public bool CanStandInForLight =>
        !IsLightLike && !IsCurtainLike && !IsAc && !IsFan && !IsCamera && !IsSpeaker && !IsHub
        && !IsWaterDevice && !IsBathHeater && !IsAirer
        && (HasPower || (Channels.Count == 1 && !Channels[0].IsWirelessKey));

    /// <summary>按本机保存的标注回填状态；无线按键以「有没有绑真实设备」为准，绑了就是这个键标的灯。</summary>
    public void ApplyLightMarks(IReadOnlyCollection<int> marks)
    {
        _lightMarks = marks is int[] arr ? arr : marks.ToArray();
        var whole = _lightMarks.Contains(0);
        // 单路插座现在按整机电源显示、没有通道了：以前按那一路 siid 存的灯标搬回整台，
        // 否则用户标过的灯会在升级后悄悄消失
        if (!whole && Channels.Count == 0 && HasPower && _lightMarks.Length > 0)
            whole = true;
        // 整台标注（0）只对「没有通道、整台开关」的设备成立；
        // 规格后来解析出多键时按「每键都是灯」沿用，别把用户标过的灯悄悄丢掉
        if (IsMarkedLight != (whole && Channels.Count == 0))
            IsMarkedLight = whole && Channels.Count == 0;
        foreach (var ch in Channels)
        {
            // 无线 / 凌动按键没有自己的通断态：绑了真实设备，这一键就代表那盏灯（绑定即标注），
            // 没绑的一律不算；通断键按存档里的逐键标注走
            var marked = ch.IsWirelessKey ? ch.IsBound : whole || _lightMarks.Contains(ch.Siid);
            if (ch.IsMarkedLight != marked) ch.IsMarkedLight = marked;
        }
        NotifyLightMarkChanged();
    }

    /// <summary>按本机保存的每键命名回填通道展示名；设备加载、规格解析、补通道后都走一遍。</summary>
    public void ApplyChannelNames()
    {
        if (Channels.Count == 0) return;
        foreach (var channel in Channels)
        {
            var name = AppSettingsStore.GetChannelName(TargetDid, channel.Siid);
            if (!string.Equals(channel.CustomName, name, StringComparison.Ordinal))
                channel.CustomName = name;
        }
    }

    /// <summary>
    /// 米家把多键开关拆出的 .sN 子设备：名字就是用户在米家里改过的键名（「餐厅灯」「左键-主卧双开」），
    /// 规格里只有「左键 / 右键」这类出厂描述。子设备名到手后记到 siid 上，再贴回已有通道。
    /// 返回这一趟有没有哪一路真的换了名字。
    /// </summary>
    public bool ApplyChildChannelNames(IEnumerable<MijiaDevice> children)
    {
        var changed = false;
        var roomsChanged = false;
        foreach (var child in children)
        {
            if (child.ChannelSiid <= 0) continue;

            // 房间和键名分开记：子设备没单独起名时，分到别的房间这件事仍要能带到按键卡上
            var room = ChildChannelRoom(child);
            if (!_childChannelRooms.TryGetValue(child.ChannelSiid, out var oldRoom) ||
                !string.Equals(oldRoom, room, StringComparison.Ordinal))
            {
                _childChannelRooms[child.ChannelSiid] = room;
                roomsChanged = true;
            }

            var key = KeyNameFromChild(child);
            if (key.Length == 0) continue;
            if (_childChannelNames.TryGetValue(child.ChannelSiid, out var old) &&
                string.Equals(old, key, StringComparison.Ordinal)) continue;
            _childChannelNames[child.ChannelSiid] = key;
            changed = true;
        }
        if (changed)
        {
            ApplyChannelBaseLabels();
        }
        else if (roomsChanged)
        {
            ApplyChildChannelRooms();
        }
        return changed;
    }

    /// <summary>子设备在米家里的房间；「未分配房间」等于没分，统一记成空串。</summary>
    private static string ChildChannelRoom(MijiaDevice child)
    {
        var room = child.RoomName?.Trim() ?? "";
        return room.Length == 0 || room == "未分配房间" ? "" : room;
    }

    /// <summary>把子设备分到的房间贴到已有通道上；规格重建 / 子设备晚到时各走一遍。</summary>
    private void ApplyChildChannelRooms()
    {
        foreach (var channel in Channels)
        {
            var room = _childChannelRooms.TryGetValue(channel.Siid, out var saved) ? saved : "";
            channel.CloudRoom = room;
        }
    }

    /// <summary>子设备名 → 这一路的键名：去掉米家拼在前后的父设备名，只留键名本身。</summary>
    private string KeyNameFromChild(MijiaDevice child)
    {
        var raw = (string.IsNullOrWhiteSpace(child.CloudName) ? child.Name : child.CloudName).Trim();
        if (raw.Length == 0) return "";
        var label = TrimParentName(raw, Name);
        // 本机给父设备改过名时，子设备名里拼的还是云端原名，按这份再截一次
        if (!string.IsNullOrWhiteSpace(CloudName) &&
            !string.Equals(CloudName, Name, StringComparison.Ordinal))
            label = TrimParentName(label, CloudName);
        return label;
    }

    /// <summary>
    /// 去掉「父名-」/「-父名」这种前缀 / 后缀。只在父名前后带分隔符时才截，
    /// 避免「客厅」把子键「客厅灯」截成「灯」；整串就是父名（米家里没给这一路起名）时返回空。
    /// </summary>
    private static string TrimParentName(string label, string parent)
    {
        parent = parent?.Trim() ?? "";
        if (label.Length == 0 || parent.Length == 0) return label;
        if (string.Equals(label, parent, StringComparison.Ordinal)) return "";
        if (label.Length <= parent.Length) return label;

        if (label.StartsWith(parent, StringComparison.Ordinal) && IsNameSeparator(label[parent.Length]))
        {
            var rest = label[parent.Length..].TrimStart(' ', '-', '—', '·', '_');
            if (rest.Length > 0) return rest;
        }
        else if (label.EndsWith(parent, StringComparison.Ordinal) &&
                 IsNameSeparator(label[label.Length - parent.Length - 1]))
        {
            var head = label[..^parent.Length].TrimEnd(' ', '-', '—', '·', '_');
            if (head.Length > 0) return head;
        }
        return label;
    }

    /// <summary>
    /// 每一路的基准名：米家键名优先，规格描述兜底；多路同名时按顺序补「1 / 2 / 3」路序。
    /// 规格重建、子设备名到手后都走这一遍。
    /// </summary>
    private void ApplyChannelBaseLabels()
    {
        foreach (var channel in Channels)
        {
            var label = _childChannelNames.TryGetValue(channel.Siid, out var cloud) && cloud.Length > 0
                ? cloud
                : channel.SpecLabel;
            if (string.IsNullOrEmpty(label)) label = $"路 {channel.Siid}";
            if (!string.Equals(channel.Label, label, StringComparison.Ordinal)) channel.Label = label;
        }

        // 多路墙开的规格 description 常都是「开关」，补上路序才能分辨
        if (Channels.Count > 1 && Channels.Select(c => c.Label).Distinct().Count() < Channels.Count)
        {
            var n = 0;
            foreach (var c in Channels) c.Label = $"{c.Label} {++n}";
        }

        // 键名贴完再把米家给这一路分的房间贴回去：房间和名字分开记，任何一个晚到都能补
        ApplyChildChannelRooms();
    }

    /// <summary>
    /// 按本机保存的绑定关系把真实设备挂回每一路。设备列表刷新、规格重解析后都要重走一遍；
    /// 被绑定设备可能已不在列表里，这时保留 did、设备置空，界面上显示「绑定失效」。
    /// </summary>
    public void ApplyChannelBinds(IReadOnlyDictionary<string, MijiaDevice> byDid)
    {
        if (Channels.Count == 0) return;
        foreach (var channel in Channels)
        {
            var did = AppSettingsStore.GetChannelBind(TargetDid, channel.Siid);
            byDid.TryGetValue(did, out var bound);
            channel.RestoreBind(did, bound);
            // 绑定即「标注为灯」：绑了真实设备的按键按一盏灯算（旧版本只存了绑定关系的也一并补标）
            if (channel.IsBound) channel.IsMarkedLight = true;
        }
    }

    /// <summary>标注变了：同步卡片角标、灯数、按钮文案与统计口径。</summary>
    public void NotifyLightMarkChanged()
    {
        OnPropertyChanged(nameof(HasMarkedChannels));
        OnPropertyChanged(nameof(IsLightLike));
        OnPropertyChanged(nameof(ShowLightMarkBadge));
        OnPropertyChanged(nameof(LightUnitCount));
        OnPropertyChanged(nameof(LitLightUnits));
        OnPropertyChanged(nameof(MarkedChannelCount));
        OnPropertyChanged(nameof(MarkableChannelCount));
        OnPropertyChanged(nameof(ChannelMarkAllText));
        OnPropertyChanged(nameof(ChannelMarkAllVisible));
        OnPropertyChanged(nameof(ChannelMarkSummary));
        OnPropertyChanged(nameof(LightMarkHeadline));
        OnPropertyChanged(nameof(BoundChannelCount));
        OnPropertyChanged(nameof(AllWirelessKeys));
        OnPropertyChanged(nameof(ShowCardMarkedLightSwitch));
        OnPropertyChanged(nameof(ShowCardPower));
        SyncCardPowerChecked();
    }

    /// <summary>某一路的工作模式读到了 / 变了：卡片按键形态、灯数口径和旧标注都要跟着重算。</summary>
    public void NotifyChannelModeChanged()
    {
        OnPropertyChanged(nameof(CardPowerIsKey));
        OnPropertyChanged(nameof(CardPowerTip));
        // 无线 / 凌动是按键，不是灯：没绑设备的旧标注顺手清掉；绑了真实设备的这一路保留
        foreach (var ch in Channels.Where(c => c.IsWirelessKey && !c.IsBound && c.IsMarkedLight).ToList())
            ch.IsMarkedLight = false;
        NotifyLightMarkChanged();
    }

    /// <summary>某一路的绑定 / 解绑变了：卡片形态、灯数口径和统计一起刷新。</summary>
    public void NotifyChannelBindingChanged()
    {
        OnPropertyChanged(nameof(CardPowerIsKey));
        OnPropertyChanged(nameof(CardPowerTip));
        NotifyLightMarkChanged();
    }

    /// <summary>当前标注（写回本机配置用）：整台写 0，多键写标为灯的键 siid。</summary>
    public int[] CurrentLightMarks() =>
        Channels.Count == 0
            ? (IsMarkedLight ? new[] { 0 } : Array.Empty<int>())
            : Channels.Where(c => c.IsMarkedLight).Select(c => c.Siid).ToArray();

    partial void OnIsMarkedLightChanged(bool value) => NotifyLightMarkChanged();

    /// <summary>整机通断变了：亮灯数跟着刷新（多键设备的聚合态也走这里）。</summary>
    partial void OnIsOnChanged(bool value)
    {
        NotifyLightStateChanged();
        OnPropertyChanged(nameof(ValveStateText));
        OnPropertyChanged(nameof(ApplianceActionVisible));
        OnPropertyChanged(nameof(ApplianceActionEnabled));
        OnPropertyChanged(nameof(ApplianceStateHint));
        OnPropertyChanged(nameof(ApplianceDisplayStatus));
        OnPropertyChanged(nameof(AppliancePaused));
        OnPropertyChanged(nameof(ApplianceStatusOn));
        OnPropertyChanged(nameof(ApplianceStartPauseLabel));
        OnPropertyChanged(nameof(WasherSettingsEditable));
        if (CanStartWithParams)
        {
            if (!value)
            {
                // 关机瞬间就把进度环收起，不等下一拍回包再说「已关机」旁边还挂着 50 分钟
                _applianceRunTotal = null;
                _applianceSeenRunning = false;
                SetApplianceRemainMinutes(null, estimated: false);
            }
            else
            {
                ApplyProgramEstimateIfStandby();
            }
        }
        // 浴霸的整机开关就是照明：顶部「照明」按钮跟着同步，避免两处各说各话
        if (BathSchema is { } bath)
        {
            if (bath.Light is { } light && light.IsOn != value) light.IsOn = value;
            // 夜灯档跟着主灯走：灯关掉就熄，灯再打开且模式仍是夜灯时恢复
            foreach (var f in bath.Functions)
            {
                if (!f.RequiresLight || !f.IsMode) continue;
                if (!value)
                {
                    if (f.IsOn) f.IsOn = false;
                }
                else if (LightMode == f.OnValue && !f.IsOn)
                {
                    f.IsOn = true;
                }
            }
        }
    }

    /// <summary>通断变了（含某一路单独翻动）：刷新整台设备代表的亮灯数。</summary>
    public void NotifyLightStateChanged()
    {
        OnPropertyChanged(nameof(LitLightUnits));
        SyncCardPowerChecked();
    }

    /// <summary>是否空调（决定抽屉显示模式/温度/风速面板）。</summary>
    [JsonIgnore] public bool IsAc => Category == "air-conditioner";

    /// <summary>是否第三方家电（洗衣机 / 干衣机 / 蒸烤箱 / 第三方洗碗机）：抽屉显示运行状态卡，不套空调面板。</summary>
    [JsonIgnore] public bool IsAppliance => Category is "washer" or "dryer" or "oven"
                                            || (Category == "dishwasher" && IsThirdParty);

    /// <summary>是否第三方冰箱（美的 0xCA）：借用米家 refrigerator 大类，抽屉只出状态卡与只读提示。</summary>
    [JsonIgnore] public bool IsRefrigerator => Category == "refrigerator";

    /// <summary>是否净饮设备（美的 0xED 净水器 / 管线机）：借用米家 water-purifier 大类，控件由本地规格给出。</summary>
    [JsonIgnore] public bool IsWaterPurifier => Category == "water-purifier";

    /// <summary>设备卡/抽屉是否显示家电运行状态卡；洗地机、非美的冰箱与净饮设备共用这张状态卡（美的冰箱有专用面板）。</summary>
    [JsonIgnore] public bool HasAppliancePanel =>
        IsAppliance || IsMoppingMachine || (IsRefrigerator && !IsMideaFridge) || IsWaterPurifier;

    /// <summary>运行状态卡的彩色品类徽标：洗衣机 / 净水器水滴、干衣机星光、蒸烤箱温度计。</summary>
    [JsonIgnore] public bool IsWasherCategory => Category == "washer";
    [JsonIgnore] public bool IsDryerCategory => Category == "dryer";
    [JsonIgnore] public bool ShowGenericApplianceIcon => !IsWasherCategory && !IsDryerCategory && Category != "oven"
                                                       && !IsWaterPurifier;

    /// <summary>只有洗衣机和干衣机有启动 / 暂停；蒸烤箱只有开关。</summary>
    [JsonIgnore] public bool CanStartPause => Category is "washer" or "dryer";

    /// <summary>是否扫地机（第三方投影借用米家 vacuum 大类）：抽屉给状态 + 电量 + 四个动作。</summary>
    [JsonIgnore] public bool IsVacuum => Category == "vacuum";

    [JsonIgnore] public bool HasVacuumPanel => IsVacuum;

    /// <summary>是否洗地机（第三方投影借用米家 mopping-machine 大类）：只展示状态与电量，不套扫地机面板。</summary>
    [JsonIgnore] public bool IsMoppingMachine => Category == "mopping-machine";

    /// <summary>洗地机电量文案：和扫地机共用耗材表里的电量项，轮询回读后更新。</summary>
    [JsonIgnore]
    public string MoppingMachineBatteryText => BatteryPercent >= 0 ? $"电量 {BatteryPercent}%" : "电量 —";

    /// <summary>扫地机电量文案：电量项由投影挂进耗材表，轮询回读后更新。</summary>
    [JsonIgnore]
    public string VacuumBatteryText => BatteryPercent >= 0 ? $"电量 {BatteryPercent}%" : "电量 —";

    /// <summary>
    /// 扫地机可调项（吸力 / 水量 / 拖布 / 勿扰）：能力表从设备回包实测得出，
    /// 还没读到就为 null，抽屉里整块控制区不出现。
    /// </summary>
    [JsonIgnore] public VacuumControlSchema? VacuumSchema { get; private set; }

    /// <summary>当前吸力档原始码（-1 = 这一拍没读到）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _vacuumFanValue = -1;

    /// <summary>当前水量档原始码（200 关 / 201 低 / 202 中 / 203 高）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _vacuumWaterValue = -1;

    /// <summary>当前拖布模式原始码（300 标准 / 301 深度 …）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _vacuumMopValue = -1;

    /// <summary>清洁模式（0 边扫边拖 / 1 拖地 / 2 扫地）：由吸力 + 水量两个原始档位反推，设备没有这个字段。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _vacuumCleanMode;

    [JsonIgnore] public bool IsVacuumSweepMop => VacuumCleanMode == VacuumCleanModes.SweepMop;
    [JsonIgnore] public bool IsVacuumMop => VacuumCleanMode == VacuumCleanModes.Mop;
    [JsonIgnore] public bool IsVacuumSweep => VacuumCleanMode == VacuumCleanModes.Sweep;

    /// <summary>档位行按模式出现：拖地不出吸力，扫地不出水量与拖布，和官方 App 的分组一致。</summary>
    [JsonIgnore] public bool ShowVacuumFanRow => VacuumSchema is { HasFan: true } && !IsVacuumMop;
    [JsonIgnore] public bool ShowVacuumWaterRow => VacuumSchema is { HasWater: true } && !IsVacuumSweep;
    [JsonIgnore] public bool ShowVacuumMopRow => VacuumSchema is { HasMop: true } && !IsVacuumSweep;

    partial void OnVacuumCleanModeChanged(int value)
    {
        OnPropertyChanged(nameof(IsVacuumSweepMop));
        OnPropertyChanged(nameof(IsVacuumMop));
        OnPropertyChanged(nameof(IsVacuumSweep));
        OnPropertyChanged(nameof(ShowVacuumFanRow));
        OnPropertyChanged(nameof(ShowVacuumWaterRow));
        OnPropertyChanged(nameof(ShowVacuumMopRow));
    }

    // 档位一变就重点亮分段按钮：乐观更新（点下去先翻）与设备回读走同一条路，
    // 高亮才不会比选中值晚一拍（之前只有回读时才点亮，切换期间看着像没反应）
    partial void OnVacuumFanValueChanged(int value)
    {
        if (VacuumSchema is { } schema) MarkSelected(schema.FanOptions, value);
    }

    partial void OnVacuumWaterValueChanged(int value)
    {
        if (VacuumSchema is { } schema) MarkSelected(schema.WaterOptions, value);
    }

    partial void OnVacuumMopValueChanged(int value)
    {
        if (VacuumSchema is { } schema) MarkSelected(schema.MopOptions, value);
    }

    /// <summary>勿扰是否开启（设备回包为准，开关下发后下一拍校正）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _vacuumDndEnabled;

    /// <summary>勿扰时段文案（如「22:00–08:00」）；设备没设过时为空。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _vacuumDndWindowText = "";

    /// <summary>能力清单一句话（设备实测支持哪些功能项），收在折叠的调试区里。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _vacuumFeatureText = "";

    /// <summary>固件版本与能力位摘要，只读，排障与跨型号对比用。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _vacuumDetailText = "";

    /// <summary>耗材寿命行（复用具名的耗材行模型：名字 + 进度条宽度 + 百分比）。</summary>
    [property: JsonIgnore] [ObservableProperty]
    private IReadOnlyList<ConsumableItem> _vacuumConsumables = Array.Empty<ConsumableItem>();

    [JsonIgnore] public bool HasVacuumOptions => VacuumSchema is { HasOptions: true };
    [JsonIgnore] public bool HasVacuumDnd => VacuumSchema is { HasDnd: true };
    [JsonIgnore] public bool HasVacuumFeatureText => VacuumFeatureText.Length > 0;
    [JsonIgnore] public bool HasVacuumDetailText => VacuumDetailText.Length > 0;
    [JsonIgnore] public bool HasVacuumConsumables => VacuumConsumables.Count > 0;

    /// <summary>能力表就绪：把可选项目录挂上，并按当前值点亮选中项。能力不会中途变，只挂一次。</summary>
    public void ApplyVacuumCapability(bool hasFan, bool hasWater, bool hasMop, bool hasDnd)
    {
        if (VacuumSchema != null) return;
        VacuumSchema = VacuumControlSchema.Create(hasFan, hasWater, hasMop, hasDnd);
        MarkSelected(VacuumSchema.FanOptions, VacuumFanValue);
        MarkSelected(VacuumSchema.WaterOptions, VacuumWaterValue);
        MarkSelected(VacuumSchema.MopOptions, VacuumMopValue);
        OnPropertyChanged(nameof(VacuumSchema));
        OnPropertyChanged(nameof(HasVacuumOptions));
        OnPropertyChanged(nameof(HasVacuumDnd));
        OnPropertyChanged(nameof(ShowVacuumFanRow));
        OnPropertyChanged(nameof(ShowVacuumWaterRow));
        OnPropertyChanged(nameof(ShowVacuumMopRow));
    }

    /// <summary>能力清单与固件摘要：只读文字，随回读刷新。</summary>
    public void ApplyVacuumInfo(string featureText, string detailText)
    {
        if (VacuumFeatureText != featureText)
        {
            VacuumFeatureText = featureText;
            OnPropertyChanged(nameof(HasVacuumFeatureText));
            OnPropertyChanged(nameof(HasDebugInfo));
            OnPropertyChanged(nameof(DebugFeatureText));
            OnPropertyChanged(nameof(HasDebugFeatureText));
        }
        if (VacuumDetailText != detailText)
        {
            VacuumDetailText = detailText;
            OnPropertyChanged(nameof(HasVacuumDetailText));
            OnPropertyChanged(nameof(HasDebugInfo));
            OnPropertyChanged(nameof(DebugDetailText));
            OnPropertyChanged(nameof(HasDebugDetailText));
        }
    }

    /// <summary>
    /// 协议能力清单（空调与家电的能力清单 + 原始字段）。和扫地机的能力清单、涂鸦的功能点表
    /// 共用抽屉里同一块「协议能力（调试）」：扫地机优先用自己那份，其它品牌用这份。
    /// </summary>
    [property: JsonIgnore] [ObservableProperty] private string _protocolFeatureText = "";

    /// <summary>协议能力的明细行：原始字段（空调 / 家电）或功能表统计（涂鸦），只读，排障用。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _protocolDetailText = "";

    /// <summary>调试区里真正显示的两行：扫地机的能力优先，其次是通用协议能力。</summary>
    [JsonIgnore] public string DebugFeatureText => VacuumFeatureText.Length > 0 ? VacuumFeatureText : ProtocolFeatureText;
    [JsonIgnore] public string DebugDetailText => VacuumDetailText.Length > 0 ? VacuumDetailText : ProtocolDetailText;
    [JsonIgnore] public bool HasDebugFeatureText => DebugFeatureText.Length > 0;
    [JsonIgnore] public bool HasDebugDetailText => DebugDetailText.Length > 0;

    /// <summary>调试区里有没有东西可展开：扫地机能力或品牌协议能力任一有值。</summary>
    [JsonIgnore] public bool HasDebugInfo => HasDebugFeatureText || HasDebugDetailText;

    /// <summary>协议能力文本按拍刷新：内容没变就不通知，避免每拍轮询重建文本控件。</summary>
    public void ApplyProtocolInfo(string featureText, string detailText)
    {
        if (ProtocolFeatureText != featureText)
        {
            ProtocolFeatureText = featureText;
            OnPropertyChanged(nameof(DebugFeatureText));
            OnPropertyChanged(nameof(HasDebugFeatureText));
            OnPropertyChanged(nameof(HasDebugInfo));
        }
        if (ProtocolDetailText != detailText)
        {
            ProtocolDetailText = detailText;
            OnPropertyChanged(nameof(DebugDetailText));
            OnPropertyChanged(nameof(HasDebugDetailText));
            OnPropertyChanged(nameof(HasDebugInfo));
        }
    }

    /// <summary>设备上报的档位与勿扰状态：只回填读得到的那几项，-1 表示这一拍没读到。</summary>
    public void ApplyVacuumState(int fan, int water, int mop, bool dnd, string dndWindow)
    {
        if (fan >= 0 && VacuumFanValue != fan) VacuumFanValue = fan;
        if (water >= 0 && VacuumWaterValue != water) VacuumWaterValue = water;
        if (mop >= 0 && VacuumMopValue != mop) VacuumMopValue = mop;
        if (VacuumDndEnabled != dnd) VacuumDndEnabled = dnd;
        if (VacuumDndWindowText != dndWindow) VacuumDndWindowText = dndWindow;

        // 模式不是设备字段：两条原始档位都读到才反推，缺一条就先不动，免得模式跟着乱跳
        if (fan >= 0 && water >= 0) VacuumCleanMode = VacuumCleanModes.FromLevels(fan, water);
        // 分段按钮的选中态由各档位字段的变更回调点亮，这里不再单独刷一遍
    }

    /// <summary>按原始码点亮一行的选中态；-1（还没读到）时全部熄掉，不假装选了某一档。</summary>
    private static void MarkSelected(IReadOnlyList<OptionItem> options, int value)
    {
        foreach (var option in options)
        {
            var on = value >= 0 && option.Value is int code && code == value;
            if (option.IsSelected != on) option.IsSelected = on;
        }
    }

    /// <summary>
    /// 扫地机耗材寿命：单独一块行内进度条，不混进米家的耗材表。
    /// 这些件不走 MIoT 规格，塞进同一条列表会带出「耗材不足」这类只属于米家的汇总口径。
    /// 整份替换而不是就地改值：一个集合一次赋值，界面重建一次就对齐。
    /// </summary>
    public void ApplyVacuumConsumables(IReadOnlyList<ConsumableItem> items)
    {
        VacuumConsumables = items;
        OnPropertyChanged(nameof(HasVacuumConsumables));
    }

    [property: JsonIgnore] [ObservableProperty] private bool _applianceRunning;

    /// <summary>运行状态一句话：待机 / 洗涤中 / 已暂停 / 工作中 …</summary>
    [property: JsonIgnore] [ObservableProperty] private string _applianceStatusText = "待机";

    /// <summary>剩余时间文案（如「剩余约 42 分钟」）；为空表示不显示。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _applianceRemainText = "";

    /// <summary>圆形进度环中心的大数字（分钟数），为空时整块隐藏。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _applianceRemainNumberText = "";

    /// <summary>圆形进度环中心的进度（0~1，已完成的占比）；待机 / 关机时为 0。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _applianceProgress;

    /// <summary>进度环中心的小标题：运行 / 暂停叫「剩余」，待机按所选程序估算叫「预计」。</summary>
    [JsonIgnore] public string ApplianceRemainPrefix => ApplianceRemainText.StartsWith("预计", StringComparison.Ordinal) ? "预计" : "剩余";

    private int? _applianceRunTotal;
    private bool _applianceSeenRunning;

    /// <summary>不同程序的大致用时（分钟），待机时用来立刻刷新「预计用时」；设备回读慢半拍也不至于挂着上一个程序的数字。</summary>
    public static int? WasherProgramMinutes(int program) => program switch
    {
        2 => 15,     // 快洗
        31 => 50,    // 混合洗
        11 => 80,    // 大件
        15 => 60,    // 羽绒服
        20 => 75,    // 婴儿服
        24 => 45,    // 衬衫
        30 => 60,    // 新水棉
        23 => 30,    // 30 分快洗
        10 => 15,    // 漂洗+脱水
        9 => 10,     // 单脱水
        100 => 60,   // 筒自洁
        _ => null,
    };

    public static int? DryerProgramMinutes(int program) => program switch
    {
        0 => 120,    // 棉织物
        2 => 90,     // 混合烘
        3 => 100,    // 牛仔
        6 => 80,     // 羽绒服
        8 => 45,     // 羊毛
        12 => 60,    // 运动服
        13 => 45,    // 内衣
        14 => 90,    // 婴儿服
        15 => 30,    // 衬衫
        22 => 60,    // 毛巾
        24 => 20,    // 蒸汽护理
        26 => 60,    // 定时烘干
        27 => 120,   // 夜间烘
        33 => 15,    // 暖衣
        42 => 30,    // 小件烘
        43 => 120,   // 大件烘
        45 => 30,    // 晒被子
        47 => 60,    // 筒自洁
        48 => 45,    // 丝绸
        10 => 15,    // 冷风清新
        39 => 15,    // 空气洗
        _ => null,
    };

    [JsonIgnore]
    public int? ApplianceProgramEstimateMinutes =>
        IsDuplexWasher ? null
        : Category == "washer" ? WasherProgramMinutes(WasherProgramInput)
        : Category == "dryer" ? DryerProgramMinutes(WasherProgramInput)
        : null;

    private void SetApplianceRemainMinutes(int? minutes, bool estimated)
    {
        ApplianceRemainMinutes = minutes;
        var remain = minutes is > 0 ? $"{(estimated ? "预计" : "剩余")}约 {minutes} 分钟" : "";
        if (ApplianceRemainText != remain)
        {
            ApplianceRemainText = remain;
            OnPropertyChanged(nameof(HasApplianceRemain));
            OnPropertyChanged(nameof(ApplianceRemainPrefix));
        }

        var number = minutes is > 0 ? minutes.Value.ToString(CultureInfo.InvariantCulture) : "";
        if (ApplianceRemainNumberText != number) ApplianceRemainNumberText = number;

        var progress = !estimated && minutes is > 0 && _applianceRunTotal is > 0
            ? Math.Clamp(1.0 - minutes.Value / (double)_applianceRunTotal.Value, 0, 1)
            : 0;
        if (Math.Abs(ApplianceProgress - progress) > 0.0001) ApplianceProgress = progress;
    }

    private void ApplyProgramEstimateIfStandby()
    {
        if (!CanStartWithParams || !IsOn || ApplianceRunning) return;
        var estimate = ApplianceProgramEstimateMinutes;
        if (estimate is > 0) SetApplianceRemainMinutes(estimate, estimated: true);
    }

    /// <summary>用户在选择器里换了程序：立即按新程序的预计用时刷新进度环，不等设备回读。</summary>
    public void ApplyApplianceProgramSelection(int program)
    {
        if (program >= 0 && program <= 254) WasherProgramInput = program;
    }

    private void RefreshSelectedProgramEstimate()
    {
        if (AppliancePaused || ApplianceStatusText.Contains("完成") || ApplianceStatusText.Contains("故障")) return;
        _applianceRunTotal = null;
        _applianceSeenRunning = false;
        ApplyProgramEstimateIfStandby();
    }

    /// <summary>最近一拍读到的剩余分钟数（没有剩余时间为 null），工作完成提醒判定用。</summary>
    [JsonIgnore] public int? ApplianceRemainMinutes { get; private set; }

    /// <summary>最近一拍状态文案的规格原文（英文状态机认这个词），第三方设备为空。</summary>
    [JsonIgnore] public string ApplianceWorkStatusRaw { get; private set; } = "";

    /// <summary>家电规格里的工作状态与剩余时间（电饭煲 / 蒸烤箱 / 洗衣机 / 洗碗机…）；不是家电时为空。</summary>
    [JsonIgnore] public ApplianceWorkSchema? ApplianceWorkSchema { get; private set; }

    /// <summary>归一后的工作阶段，只给「工作完成提醒」用；未知时保持 Unknown。</summary>
    [JsonIgnore] public ApplianceWorkPhase AppliancePhase { get; private set; } = ApplianceWorkPhase.Unknown;

    [JsonIgnore] public bool HasApplianceRemain => ApplianceRemainText.Length > 0;

    /// <summary>是否蒸烤箱（抽屉给「模式 + 温度 + 时长」开火面板）。</summary>
    [JsonIgnore] public bool IsOven => Category == "oven";

    /// <summary>
    /// 蒸烤箱可选模式：原始码取自上游 bf 的 workMode 映射（高字节 &lt;&lt; 8 | 低字节）。
    /// 6 个模式铺分段按钮要挤成三列两行，直接给下拉（OptionPicker），选中只改本地，真正下发在「开始烹饪」。
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> OvenModePickerOptions { get; } = new List<OptionItem>
    {
        new() { Value = 0x2900, Label = "纯蒸" },
        new() { Value = 0x5300, Label = "上下烤" },
        new() { Value = 0x5400, Label = "热风" },
        new() { Value = 0x5900, Label = "上下+热风" },
        new() { Value = 0x0100, Label = "微波" },
        new() { Value = 0x5800, Label = "发酵" },
    };

    /// <summary>开火面板的目标温度（℃）。</summary>
    [JsonIgnore] [ObservableProperty] private double _ovenTempInput = 100;

    /// <summary>开火面板的时长（分钟）。</summary>
    [JsonIgnore] [ObservableProperty] private double _ovenMinutesInput = 20;

    /// <summary>当前选中的模式原始码，默认纯蒸（下拉的 SelectedValue 双向绑这里）。</summary>
    [JsonIgnore] [ObservableProperty] private int _ovenModeRaw = 0x2900;

    /// <summary>是否支持面板调参数与按参数启动（洗衣机 / 干衣机）。</summary>
    [JsonIgnore] public bool CanStartWithParams => Category is "washer" or "dryer";

    /// <summary>干衣机的参数布局与洗衣机不同（程序 + 干燥度），开关 / 启动体都按这个分支走。</summary>
    [JsonIgnore] public bool UsesDryerParamLayout => Category == "dryer";

    /// <summary>水温档 / 干燥度：洗衣机是水温，干衣机是干燥度；复式洗衣机的干衣筒是烘干档。</summary>
    [JsonIgnore] public string WasherParam1Label =>
        IsDuplexWasher && DuplexBucketInput == DuplexDryerBucket ? "烘干档"
        : Category == "dryer" ? "干燥度" : "水温";

    /// <summary>脱水档只有洗衣机有。</summary>
    [JsonIgnore] public string WasherParam2Label => "脱水";

    [JsonIgnore] public bool IsWasherWaterLevelVisible =>
        Category == "washer" && (!IsDuplexWasher || DuplexBucketInput != DuplexDryerBucket);

    [JsonIgnore] public bool IsWasherParam2Visible =>
        Category == "washer" && (!IsDuplexWasher || DuplexBucketInput != DuplexDryerBucket);

    /// <summary>洗衣机程序（DB v33 实机可用码，按常用程度排序）。</summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> WasherProgramOptions { get; } = new List<OptionItem>
    {
        new() { Value = 2, Label = "快洗" },
        new() { Value = 31, Label = "混合洗" },
        new() { Value = 11, Label = "大件" },
        new() { Value = 15, Label = "羽绒服" },
        new() { Value = 20, Label = "婴儿服" },
        new() { Value = 24, Label = "衬衫" },
        new() { Value = 30, Label = "新水棉" },
        new() { Value = 23, Label = "30 分快洗" },
        new() { Value = 10, Label = "漂洗 + 脱水" },
        new() { Value = 9, Label = "单脱水" },
        new() { Value = 100, Label = "筒自洁" },
    };

    /// <summary>干衣机程序（TH100QH19WZ 实机校验过的扩展型码；17 会把机器关机已剔除）。</summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> DryerProgramOptions { get; } = new List<OptionItem>
    {
        new() { Value = 0, Label = "棉织物" },
        new() { Value = 2, Label = "混合烘" },
        new() { Value = 3, Label = "牛仔" },
        new() { Value = 6, Label = "羽绒服" },
        new() { Value = 8, Label = "羊毛" },
        new() { Value = 12, Label = "运动服" },
        new() { Value = 13, Label = "内衣" },
        new() { Value = 14, Label = "婴儿服" },
        new() { Value = 15, Label = "衬衫" },
        new() { Value = 22, Label = "毛巾" },
        new() { Value = 24, Label = "蒸汽护理" },
        new() { Value = 26, Label = "定时烘干" },
        new() { Value = 27, Label = "夜间烘" },
        new() { Value = 33, Label = "暖衣" },
        new() { Value = 42, Label = "小件烘" },
        new() { Value = 43, Label = "大件烘" },
        new() { Value = 45, Label = "晒被子" },
        new() { Value = 47, Label = "筒自洁" },
        new() { Value = 48, Label = "丝绸" },
        new() { Value = 10, Label = "冷风清新" },
        new() { Value = 39, Label = "空气洗" },
    };

    [JsonIgnore]
    public IReadOnlyList<OptionItem> WasherProgramPickerOptions =>
        IsDuplexWasher ? DuplexProgramPickerOptions()
        : Category == "dryer" ? DryerProgramOptions : WasherProgramOptions;

    [JsonIgnore]
    public IReadOnlyList<OptionItem> WaterTempOptions { get; } = new List<OptionItem>
    {
        new() { Value = 1, Label = "冷水" },
        new() { Value = 2, Label = "20℃" },
        new() { Value = 3, Label = "30℃" },
        new() { Value = 4, Label = "40℃" },
        new() { Value = 5, Label = "60℃" },
        new() { Value = 6, Label = "95℃" },
    };

    [JsonIgnore]
    public IReadOnlyList<OptionItem> DrynessOptions { get; } = new List<OptionItem>
    {
        new() { Value = 2, Label = "即穿" },
        new() { Value = 3, Label = "储藏" },
    };

    [JsonIgnore]
    public IReadOnlyList<OptionItem> WasherParam1PickerOptions =>
        IsDuplexWasher && DuplexBucketInput == DuplexDryerBucket ? DryerIntensityOptions
        : Category == "dryer" ? DrynessOptions : WaterTempOptions;

    [JsonIgnore]
    public IReadOnlyList<OptionItem> SpinOptions { get; } = new List<OptionItem>
    {
        new() { Value = 0, Label = "不脱水" },
        new() { Value = 1, Label = "400 转" },
        new() { Value = 2, Label = "600 转" },
        new() { Value = 3, Label = "800 转" },
        new() { Value = 4, Label = "1000 转" },
        new() { Value = 5, Label = "1200 转" },
        new() { Value = 6, Label = "1400 转" },
    };

    [JsonIgnore]
    public IReadOnlyList<OptionItem> WaterLevelOptions { get; } = new List<OptionItem>
    {
        new() { Value = 1, Label = "1 档" },
        new() { Value = 2, Label = "2 档" },
        new() { Value = 3, Label = "3 档" },
        new() { Value = 4, Label = "4 档" },
        new() { Value = 5, Label = "自动" },
    };

    /// <summary>当前选中的程序号；轮询回填设备实际值，用户改过后先按本地选择保留到下次启动。</summary>
    [JsonIgnore] [ObservableProperty] private int _washerProgramInput;

    /// <summary>水温档 / 干燥度。</summary>
    [JsonIgnore] [ObservableProperty] private int _washerParam1Input;

    /// <summary>脱水档。</summary>
    [JsonIgnore] [ObservableProperty] private int _washerParam2Input;

    /// <summary>水位档。</summary>
    [JsonIgnore] [ObservableProperty] private int _washerWaterLevelInput = 5;

    private bool _washerParamsLoaded;

    /// <summary>用户刚在面板上改过参数、还没随「启动」一起下发：期间不让轮询把选择打回设备旧值。</summary>
    private bool _washerParamsDirty;

    /// <summary>回填设备真实值期间为 true，避免把同步当成用户修改。</summary>
    private bool _syncingWasherParams;

    partial void OnWasherProgramInputChanged(int value)
    {
        if (_syncingWasherParams) return;
        _washerParamsDirty = true;
        if (IsDuplexWasher) OnPropertyChanged(nameof(WasherProgramPickerOptions));
        RefreshSelectedProgramEstimate();
    }

    partial void OnWasherParam1InputChanged(int value)
    {
        if (!_syncingWasherParams) _washerParamsDirty = true;
    }

    partial void OnWasherParam2InputChanged(int value)
    {
        if (!_syncingWasherParams) _washerParamsDirty = true;
    }

    partial void OnWasherWaterLevelInputChanged(int value)
    {
        if (!_syncingWasherParams) _washerParamsDirty = true;
    }

    /// <summary>面板上的程序 / 档位已经随「启动」下发成功：之后允许轮询重新对齐设备真实值。</summary>
    public void MarkWasherParamsSent() => _washerParamsDirty = false;

    /// <summary>
    /// 参数面板回填设备真实值：待机时每次回读都对齐（关机再开机会把程序 / 档位重置回默认，界面不能还留着上一次的），
    /// 运行、暂停、指令下发中或用户刚改过还没启动时保留用户选的值，避免设备忽略修改 / 回包慢半拍时把界面打回旧值。
    /// </summary>
    public void ApplyWasherParams(int program, int param1, int param2, int waterLevel)
    {
        if (_washerParamsDirty) return;
        if (_washerParamsLoaded && (ApplianceRunning || AppliancePaused || IsBusy)) return;
        _syncingWasherParams = true;
        try
        {
            if (program >= 0 && program <= 254) WasherProgramInput = program;
            if (param1 >= 0 && param1 <= 254) WasherParam1Input = param1;
            if (param2 >= 0 && param2 <= 254) WasherParam2Input = param2;
            if (waterLevel >= 0 && waterLevel <= 254) WasherWaterLevelInput = waterLevel;
        }
        finally
        {
            _syncingWasherParams = false;
        }
        _washerParamsLoaded = program >= 0;
        // 关机再开机后设备可能恢复到默认程序：预计用时也跟着选中的新程序重新对齐
        if (!ApplianceRunning && !AppliancePaused && !IsBusy)
            ApplyProgramEstimateIfStandby();
    }

    /// <summary>
    /// 运行状态卡显示文案：电源开关与状态回包是两条链路，刚开机 / 刚关机的一两拍里会短暂错位，
    /// 以整机开关为准做一层归一，避免同一张卡同时出现「已关机」和「待机中」。
    /// </summary>
    [JsonIgnore]
    public string ApplianceDisplayStatus
    {
        get
        {
            if (!CanStartPause && Category != "oven") return ApplianceStatusText;
            if (!IsOn) return "已关机";
            if (ApplianceStatusText.Length == 0 || ApplianceStatusText == "已关机")
                return ApplianceRunning ? "运行中" : "待机";
            return ApplianceStatusText;
        }
    }

    /// <summary>已暂停（状态码 3）：启动按钮也该叫「继续」。</summary>
    [JsonIgnore] public bool AppliancePaused => !ApplianceRunning && ApplianceDisplayStatus.Contains("暂停");

    /// <summary>状态圆点：关机时不沿用上一拍的运行位，避免「已关机」旁边还亮着绿灯。</summary>
    [JsonIgnore]
    public bool ApplianceStatusOn => CanStartPause || Category == "oven"
        ? IsOn && (ApplianceRunning || AppliancePaused)
        : ApplianceRunning;

    /// <summary>家电的运行操作区只在开机后出现：关机时别摆一个像电源键的启动按钮。</summary>
    [JsonIgnore] public bool ApplianceActionVisible => CanStartPause && IsOn;

    [JsonIgnore] public bool ApplianceActionEnabled => ApplianceActionVisible && !IsBusy;

    /// <summary>运行状态卡左侧的短提示；关机时不再重复提示「待机」，直接收起。</summary>
    [JsonIgnore]
    public string ApplianceStateHint =>
        !IsOn ? ""
        : ApplianceRunning ? "运行中"
        : AppliancePaused ? "已暂停"
        : "待机中";

    [JsonIgnore]
    public string ApplianceStartPauseLabel =>
        IsBusy ? "正在发送…"
        : ApplianceRunning ? "暂停"
        : AppliancePaused ? "继续"
        : Category == "dryer" ? "开始烘干" : "开始洗涤";

    /// <summary>面板参数只在待机时可改（仅启动前设置的参数走「选好、点启动一起发」；运行 / 暂停中界面会屏蔽，避免改了没处发）。</summary>
    [JsonIgnore] public bool WasherSettingsEditable => IsOnline && !IsBusy && !ApplianceRunning && !AppliancePaused;

    [JsonIgnore] public string WasherSettingsTitle => Category == "dryer" ? "烘干设置" : "洗涤设置";

    /// <summary>参数面板底部提示：复式洗衣机选桶 / 选程序即下发，单筒仍随「启动」一起发。</summary>
    [JsonIgnore] public string WasherSettingsHint =>
        IsDuplexWasher ? "选桶后选程序，选好即生效" : "选好后点开始一起下发";

    partial void OnApplianceStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(ApplianceDisplayStatus));
        OnPropertyChanged(nameof(AppliancePaused));
        OnPropertyChanged(nameof(ApplianceStatusOn));
        OnPropertyChanged(nameof(ApplianceStartPauseLabel));
        OnPropertyChanged(nameof(ApplianceStateHint));
        OnPropertyChanged(nameof(WasherSettingsEditable));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ApplianceStartPauseLabel));
        OnPropertyChanged(nameof(ApplianceActionEnabled));
        OnPropertyChanged(nameof(WasherSettingsEditable));
    }

    /// <summary>轮询把家电状态贴回来：状态文案、剩余时间与运行位一起刷新（原始字段走「协议能力（调试）」）。</summary>
    public void ApplyApplianceState(bool running, string status, int? remainingMinutes)
    {
        if (ApplianceRunning != running)
        {
            ApplianceRunning = running;
            OnPropertyChanged(nameof(ApplianceDisplayStatus));
            OnPropertyChanged(nameof(ApplianceStatusOn));
            OnPropertyChanged(nameof(ApplianceStartPauseLabel));
            OnPropertyChanged(nameof(WasherSettingsEditable));
        }
        if (!string.IsNullOrWhiteSpace(status) && ApplianceStatusText != status)
            ApplianceStatusText = status;

        var paused = status.Contains("暂停");
        var estimate = ApplianceProgramEstimateMinutes;

        if (running)
        {
            if (!_applianceSeenRunning)
            {
                // 新一轮开始：优先用程序估算当总时长，设备报的比估算长再抬上去
                var total = remainingMinutes is > 0 && (estimate is not > 0 || remainingMinutes > estimate)
                    ? remainingMinutes.Value
                    : estimate ?? remainingMinutes ?? 0;
                _applianceRunTotal = total > 0 ? total : null;
            }
            else if (remainingMinutes is > 0 && remainingMinutes > (_applianceRunTotal ?? 0))
            {
                _applianceRunTotal = remainingMinutes;
            }
        }
        else if (!paused)
        {
            _applianceRunTotal = null;
        }
        _applianceSeenRunning = running || paused;

        var powerKnown = CanStartWithParams || IsOven;
        var completed = status.Contains("完成") || status.Contains("故障");
        var standbyEstimate = !running && !paused && !completed && CanStartWithParams && IsOn;
        var estimated = false;
        int? displayRemain = remainingMinutes;
        if (powerKnown && !IsOn)
        {
            displayRemain = null;
        }
        else if (standbyEstimate && estimate is > 0)
        {
            displayRemain = estimate;
            estimated = true;
        }

        SetApplianceRemainMinutes(displayRemain, estimated);
        ApplianceWorkStatusRaw = "";
        AppliancePhase = ApplianceWorkState.Classify(status, "", running, displayRemain);
    }

    /// <summary>
    /// 轮询回填家电规格里的工作状态与剩余时间（电饭煲 / 蒸烤箱 / 洗衣机 / 洗碗机…）。
    /// 不依赖抽屉是否打开，英文状态原文一起留给完成判定用；这一拍两个键都没回来时保持上一拍状态。
    /// </summary>
    public void ApplyApplianceWorkStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (ApplianceWorkSchema is not { Valid: true } schema) return;

        var gotStatus = false;
        var gotRemain = false;

        if (schema.HasStatus &&
            map.TryGetValue((TargetDid, schema.StatusSiid, schema.StatusPiid), out var sv) && sv != null)
        {
            var code = ToInt(sv);
            var option = schema.StatusOptions.FirstOrDefault(o => o.Value == code);
            ApplianceWorkStatusRaw = option?.RawLabel ?? "";
            var label = option?.Label ?? "";
            if (ApplianceStatusText != label) ApplianceStatusText = label;
            gotStatus = true;
        }

        if (schema.HasLeftTime &&
            map.TryGetValue((TargetDid, schema.LeftTimeSiid, schema.LeftTimePiid), out var lv) && lv != null)
        {
            var minutes = schema.LeftTimeToMinutes(ToDouble(lv));
            var seq = minutes > 0 ? (int)Math.Max(1, Math.Round(minutes)) : 0;
            if (seq > 0 && (_applianceRunTotal is null || seq > _applianceRunTotal))
                _applianceRunTotal = seq;
            SetApplianceRemainMinutes(seq > 0 ? seq : null, estimated: false);
            gotRemain = true;
        }

        if (!gotStatus && !gotRemain) return;

        var phase = ApplianceWorkState.Classify(
            schema.HasStatus ? ApplianceStatusText : "",
            schema.HasStatus ? ApplianceWorkStatusRaw : "",
            null,
            schema.HasLeftTime ? ApplianceRemainMinutes : null);
        if (phase == ApplianceWorkPhase.Unknown) return;

        AppliancePhase = phase;
        var running = phase == ApplianceWorkPhase.Working;
        if (!running && !ApplianceStatusText.Contains("暂停") && _applianceRunTotal != null)
        {
            _applianceRunTotal = null;
            if (schema.HasLeftTime) SetApplianceRemainMinutes(ApplianceRemainMinutes is > 0 ? ApplianceRemainMinutes : null, false);
        }
        if (ApplianceRunning != running)
        {
            ApplianceRunning = running;
            OnPropertyChanged(nameof(ApplianceStartPauseLabel));
            OnPropertyChanged(nameof(WasherSettingsEditable));
        }
    }

    /// <summary>
    /// 是否用水设备（燃气/电热水器、净水器）：它们的 temperature 是水温，不是室温，
    /// 不能混进环境概览和温度趋势，首页用水卡按它们的水表单独统计。
    /// </summary>
    [JsonIgnore] public bool IsWaterDevice => Category is "water-heater" or "water-purifier";

    /// <summary>
    /// 是否电水壶（恒温电水壶一类）：kettle 服务里的 temperature 是水温，
    /// 卡片与详情读数卡按「水温」外显，同样不能混进室温。
    /// </summary>
    [JsonIgnore]
    public bool IsKettle
    {
        get
        {
            if (Category == "kettle") return true;
            return Category.Length == 0 && Model.Contains("kettle", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 是否智能鱼缸（米家智能鱼缸 m100 一类）：fish-tank 服务里的 temperature 是水温，
    /// 卡片与详情读数卡按「水温」外显，不能混进室温。
    /// </summary>
    [JsonIgnore]
    public bool IsFishTank
    {
        get
        {
            if (Category == "fish-tank") return true;
            return Category.Length == 0 &&
                   (Model.Contains("fishbowl", StringComparison.OrdinalIgnoreCase) ||
                    Model.Contains("fish-tank", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 是否窗帘（决定抽屉显示打开/暂停/关闭面板）。
    /// 有些窗帘型号列表里没带 spec_type，这时按 model 兜底（090615.curtain.*、lumi.curtain.*、
    /// mijia.curtain.* 等），否则整台设备会被当成不可控，怎么点都没有入口。
    /// </summary>
    [JsonIgnore]
    public bool IsCurtain
    {
        get
        {
            if (Category.Contains("curtain", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            return Category.Length == 0 && (m.Contains(".curtain.", StringComparison.Ordinal) ||
                                            m.StartsWith("mijia.curtain", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 是否开窗器（领普 WD2 一类智能平开推窗器）：规格大类 window-opener，
    /// 电机服务同名、属性仍是 motor-control / current-position / target-position，
    /// 所以抽屉直接复用窗帘那块面板，只是文案换成开窗 / 关窗。
    /// </summary>
    [JsonIgnore]
    public bool IsWindowOpener
    {
        get
        {
            if (Category.Contains("window-opener", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            return Category.Length == 0 && m.Contains(".wopener.", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 有位置反馈的电机类（窗帘 / 开窗器）：面板、位置回读、本地动画共用一套。
    /// 只影响「怎么控」，窗帘专属的统计、图标仍按 <see cref="IsCurtain"/> 走。
    /// </summary>
    [JsonIgnore] public bool IsCurtainLike => IsCurtain || IsWindowOpener;

    /// <summary>
    /// 是否风扇类（落地扇 / 循环扇 / 塔扇 / 吊扇）：抽屉里按规格显示档位、摆风、模式。
    /// 大类写 fan 或带 fan 的都算；个别型号 spec_type 缺失时按 model 兜底（dmaker.fan / zhimi.fan）。
    /// </summary>
    [JsonIgnore]
    public bool IsFan
    {
        get
        {
            if (Category.Contains("fan", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            return Category.Length == 0 && (m.Contains(".fan.") || m.StartsWith("dmaker.fan", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 规格里自带一块独立的风扇服务：风扇灯（吊扇灯）的大类常写成 light，
    /// 风速 / 摆风 / 风扇开关都在这块服务里，只看大类会把它当成一盏普通灯。
    /// </summary>
    private static bool HasFanService(DeviceSpec spec) =>
        spec.HasService("fan") || spec.HasService("ceiling-fan");

    /// <summary>
    /// 详情页是否出风扇面板：风扇类设备，或规格里带风扇服务的风扇灯（空调、浴霸的风速各有专用面板）。
    /// </summary>
    [JsonIgnore]
    public bool HasFanPanel => FanSchema is { Valid: true } && !IsAc && !IsBathHeater;

    /// <summary>风扇类设备但规格里没解析到可写参数：面板只留一句提示，不给空卡片。</summary>
    [JsonIgnore] public bool ShowFanSchemaHint => IsFan && FanSchema is not { Valid: true };

    /// <summary>
    /// 是否晾衣架：大类 airer；个别型号没带 spec_type，按型号段兜底。
    /// 首屏给升 / 停 / 降三键，灯光复用下面的灯光面板。
    /// </summary>
    [JsonIgnore]
    public bool IsAirer
    {
        get
        {
            if (Category.Contains("airer", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            return Category.Length == 0 && m.Contains(".airer.", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 是否燃气 / 电热水器（只认 water-heater 大类，净水器不算）：
    /// 首屏给目标水温与洗浴模式，不必再翻高级设置。
    /// </summary>
    [JsonIgnore] public bool IsWaterHeater => Category == "water-heater";

    /// <summary>
    /// 是否电暖器 / 暖风机（标准 heater 大类）：首屏给目标温度加减与模式，
    /// 不用再翻高级设置里那条只读滑杆。
    /// </summary>
    [JsonIgnore] public bool IsHeater => Category == "heater";

    /// <summary>
    /// 是否路由器：详情顶部固定补一枚「重启」快捷动作。
    /// 路由器的规格来自云端机型档，有的型号只回了属性没带 reboot 动作，出现「一台有重启、一台没有」。
    /// </summary>
    [JsonIgnore]
    public bool IsRouter
    {
        get
        {
            if (Category.Contains("router", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            return Category.Length == 0 && (m.Contains(".router.", StringComparison.Ordinal) ||
                                            m.StartsWith("xiaomi.router", StringComparison.Ordinal) ||
                                            m.StartsWith("redmi.router", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 带摄像头的触屏音箱 / 智能家庭屏：规格里没有 camera 服务，只能按型号认。
    /// 家庭屏 6 的麦克风要在画面源里显式下发 cmdAudioStart 才会出音频，
    /// 其余几款目前仍按「只有画面轨」处理，避免画面源等一条不存在的音轨超时。
    /// </summary>
    private static readonly HashSet<string> CameraDisplayModels = new(StringComparer.Ordinal)
    {
        "xiaomi.wifispeaker.x6a",   // Xiaomi 智能家庭屏 6
        "xiaomi.wifispeaker.x10a",  // Xiaomi 智能家庭屏 10
        "xiaomi.wifispeaker.x08c",  // Redmi 小爱触屏音箱 8
        "xiaomi.wifispeaker.x08e",  // Redmi 小爱触屏音箱 Pro 8
    };

    /// <summary>
    /// 家庭屏 6 的画面源要主动发一条开音频命令，麦克风才会开始出 PCMA 包。
    /// </summary>
    [JsonIgnore]
    public bool IsCameraAudioStart => Model.Equals("xiaomi.wifispeaker.x6a", StringComparison.OrdinalIgnoreCase);

    internal const string XiaomiLockS2 = "xiaomi.lock.s2";

    /// <summary>
    /// 已知带猫眼的门锁。部分机型的规格没有视频服务，告警也可能早于规格加载。
    /// 和 <see cref="CameraDisplayModels"/> 分开放：这些设备带麦克风，不能按「只有画面轨」处理。
    /// </summary>
    private static readonly HashSet<string> LockCameraModels = new(StringComparer.Ordinal)
    {
        XiaomiLockS2,         // 小米智能门锁 4 Pro 双摄版
        "loock.lock.t1pro",   // 小米全自动智能门锁 Pro（172° 猫眼 + 可视对讲）
        "loock.lock.t3pul",   // 实际播放记录确认有猫眼视频流，设备规格缺少视频服务时也保留入口。
        "loock.lock.t3pmax",  // 小米智能门锁 2 人脸识别版（猫眼视频流在规格的 p2p-stream 里）
        "loock.lock.fvl109",  // 鹿客猫眼智能锁 S50M（指静脉 + 猫眼）
        "loock.lock.fcl112",  // 鹿客智能锁 S50M Pro（1536P 猫眼 + 门内屏）
    };

    /// <summary>
    /// 「小米室外摄像机电池版」套装：室内机（mxiang.camera.mwc10…）是转发基站，本身没有镜头；
    /// 摄像机（mxiang.camera.mwc11…）挂在它后面，自己没有局域网地址，取流要借室内机的 IP / did 并带 subdid。
    /// </summary>
    [JsonIgnore]
    public bool IsBatteryCameraHub =>
        !string.IsNullOrEmpty(Model) &&
        Model.Trim().StartsWith(CameraHubRelay.ReceiverModelPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>挂在室内机后面的电池摄像机（mxiang.camera.mwc11…），见 <see cref="IsBatteryCameraHub"/>。</summary>
    [JsonIgnore]
    public bool IsHubRelayedCamera =>
        !string.IsNullOrEmpty(Model) &&
        Model.Trim().StartsWith(CameraHubRelay.CameraModelPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否摄像头 / 可视门铃 / 门锁猫眼：抽屉里给「监控画面」入口。
    /// 米家云端接口不提供画面（画面要本地 P2P 拉流），入口接的是内置 go2rtc，见 CameraGo2Rtc。
    /// </summary>
    [JsonIgnore]
    public bool IsCamera
    {
        get
        {
            // 室外摄像机电池版的室内机没有镜头，画面在它下挂的电池摄像机上，不能当摄像头展示
            if (IsBatteryCameraHub) return false;
            if (Category.Contains("camera", StringComparison.Ordinal)) return true;
            var m = Model.ToLowerInvariant();
            // 摄像机与猫眼/可视门铃按型号段认；纯响铃门铃型号段是 doorbell（如 linp.doorbell.g04），机身没有镜头，不能算摄像头
            if (m.Contains(".camera.") || m.Contains(".ipc") || m.Contains(".cateye.")) return true;
            // 门锁/门铃猫眼：规格里声明 p2p-stream / video-doorbell（如 loock.lock.t3pmax）；型号段没认全的可视门铃也靠这条规格能力兜底
            if (Spec?.HasCamera == true) return true;
            // 规格没写摄像头能力的早期门锁（如小米全自动智能门锁 Pro），按型号兜底
            return CameraDisplayModels.Contains(m) || LockCameraModels.Contains(m);
        }
    }

    /// <summary>
    /// 摄像头只出画面、没有音频轨（触屏音箱这类给视频通话用的摄像头）。
    /// 画面源要显式关掉音频通道，否则它会一直等一条根本不存在的音轨。
    /// 家庭屏 6 例外：它能出麦克风音频，只需额外开音频命令。
    /// </summary>
    [JsonIgnore]
    public bool IsCameraVideoOnly => CameraDisplayModels.Contains(Model.ToLowerInvariant()) && !IsCameraAudioStart;

    /// <summary>
    /// 要不要为它试码流档位：真摄像机 / 可视门铃 / 门锁猫眼才有「子码流 / 主码流」这一说。
    /// 触屏音箱、家庭屏这类只是把画面当一路视频源，档位参数对它们没意义，试了只是白等几轮。
    /// </summary>
    [JsonIgnore]
    public bool SupportsQualityProbe => IsCamera && !IsCameraVideoOnly && !IsCameraAudioStart
        && CameraStreamModel != XiaobaiV6;

    internal const string XiaobaiV6 = "chuangmi.camera.v6";

    // 只对已知型号兼容尾随反斜线。设备列表、规格查询和其他型号仍使用云端原值。
    [JsonIgnore] internal string CameraStreamModel =>
        string.Equals(Model.Trim().TrimEnd('\\'), XiaobaiV6, StringComparison.OrdinalIgnoreCase) ? XiaobaiV6 : Model;

    /// <summary>
    /// 能不能对这个设备「点一下开始对讲」：真摄像机 / 门铃 / 猫眼默认可以，
    /// 触屏音箱这类只有画面轨的设备先不开（喇叭和麦克风都不是监控对讲的用法）。
    /// 具体机型能不能出声仍要实测，失败时界面会给出原因。
    /// </summary>
    [JsonIgnore]
    public bool IsCameraTalkSupported => IsCamera && !IsCameraVideoOnly && !IsCameraAudioStart;

    /// <summary>
    /// 规格里有没有电池：有 battery 服务或电量属性（battery-level / charge-progress …）。
    /// 规格还没到手时按型号兜底，只认型号里写明 battery 的。
    /// </summary>
    [JsonIgnore]
    public bool HasBattery
    {
        get
        {
            if (Spec is { } spec) return spec.HasBattery;
            return Model.Contains("battery", StringComparison.OrdinalIgnoreCase);
        }
    }

    // 先确认有实时画面。普通门锁即使带电池，也不能按猫眼开流。
    [JsonIgnore] internal bool IsDoorLockCamera => IsCamera &&
        (Model.Contains(".lock.", StringComparison.OrdinalIgnoreCase) || Spec?.HasService("door-lock-camera") == true);

    /// <summary>
    /// 电池供电的摄像头 / 可视门铃 / 门锁猫眼：实时画面是实打实从它电池里取电，
    /// 界面得给一条醒目提示，别让用户一开就是几个小时。
    /// </summary>
    // 猫眼门锁可能在规格加载前就收到告警，不能等电池服务到齐才允许唤醒。
    [JsonIgnore] public bool IsBatteryCamera => IsDoorLockCamera || (IsCamera && HasBattery);

    /// <summary>耗材列表里的电量项（门锁干电池、电池摄像机的锂电）；没有就是 null。</summary>
    [JsonIgnore] public ConsumableState? BatteryState => Consumables.FirstOrDefault(c => c.IsBattery);

    /// <summary>
    /// 实时画面耗的是哪块电池：门锁猫眼这种一台挂两块电池的机器，锁体那块 5 号干电池
    /// 只供锁芯，跟出画面没关系，提示里要读猫眼 / 摄像 / 锂电那一块。
    /// </summary>
    [JsonIgnore]
    public ConsumableState? CameraBatteryState
    {
        get
        {
            var batteries = Consumables.Where(c => c.IsBattery).ToList();
            return batteries.FirstOrDefault(c => c.HasValue && IsCameraBatteryLabel(c.Desc))
                   ?? batteries.FirstOrDefault(c => IsCameraBatteryLabel(c.Desc))
                   ?? batteries.FirstOrDefault(c => c.HasValue)
                   ?? batteries.FirstOrDefault();
        }
    }

    /// <summary>这条电量写的是猫眼 / 摄像头 / 锂电池（画面供电那块）。</summary>
    private static bool IsCameraBatteryLabel(string desc) =>
        desc.Contains("猫眼", StringComparison.Ordinal) ||
        desc.Contains("摄像", StringComparison.Ordinal) ||
        desc.Contains("锂", StringComparison.Ordinal) ||
        desc.Contains("camera", StringComparison.OrdinalIgnoreCase);

    /// <summary>这台电池设备的电量百分比（0–100）；规格里没有百分比电量时是 -1。
    /// 摄像头读的是画面那块电池，不是门锁锁体的干电池。</summary>
    [JsonIgnore]
    public int BatteryPercent =>
        (IsCamera ? CameraBatteryState : BatteryState) is { HasValue: true } c ? c.Percent : -1;

    /// <summary>监控画面上那条耗电提示：一短句，挂在画面角上，别占一整行。</summary>
    [JsonIgnore]
    public string BatteryCameraTip => BatteryPercent >= 0
        ? $"电池供电 · 剩 {BatteryPercent}%，看完请停止"
        : "电池供电，看完请停止";

    /// <summary>
    /// 已知带云台的型号：只用来给一个默认值（首次打开方向键），不是准入名单。
    /// 云端规格里没有转向项，型号认不全，最终以用户的选择为准（<see cref="AppSettingsStore.GetCameraPtzChoice"/>）。
    /// </summary>
    private static readonly HashSet<string> PtzCameraModels = new(StringComparer.Ordinal)
    {
        "chuangmi.camera.ipc019",  // 米家智能摄像机 云台版 1080P
    };

    /// <summary>按型号推出的默认：已知型号默认显示方向键，其余默认关。</summary>
    [JsonIgnore]
    public bool IsCameraPtzDefault => IsCamera && PtzCameraModels.Contains(Model.ToLowerInvariant());

    /// <summary>
    /// 已知双镜头（双摄）型号：只用来给默认值，不是准入名单。
    /// 云端规格里没有镜头数，型号认不全，最终以用户的选择为准（<see cref="AppSettingsStore.GetCameraDualLensChoice"/>）。
    /// </summary>
    private static readonly HashSet<string> DualLensCameraModels = new(StringComparer.Ordinal)
    {
        XiaomiLockS2,            // 小米智能门锁 4 Pro 双摄版
        "mxiang.camera.c500ch",  // 小米智能摄像机 C500 双摄版
        "isa.camera.hlmax",      // 小米室外摄像机 CW500 双摄版
    };

    /// <summary>
    /// 名称里直说自己是双镜头 / 双摄的（米家初始名就常这么写）：型号表认不全时靠它兜底。
    /// 只是默认值，用户随时能在镜头开关里改掉。
    /// </summary>
    [JsonIgnore]
    private bool NameLooksDualLens =>
        Name.Contains("双镜头", StringComparison.Ordinal) ||
        Name.Contains("双摄", StringComparison.Ordinal) ||
        Name.Contains("dual", StringComparison.OrdinalIgnoreCase);

    /// <summary>按型号 / 名称推出的默认：已知双摄型号与名称自述双摄的默认显示镜头切换，其余默认关。</summary>
    [JsonIgnore]
    public bool IsCameraDualLensDefault =>
        IsCamera && (DualLensCameraModels.Contains(Model.ToLowerInvariant()) || NameLooksDualLens);

    /// <summary>
    /// 是否中枢网关（xiaomi.gateway.hub1 等）：局域网里自带「自动化极客版」网页（80 端口），
    /// 抽屉里给它一个可点击的入口。其他网关（多模网关、音箱网关）没有这个页面。
    /// </summary>
    [JsonIgnore]
    public bool IsHub => Model.ToLowerInvariant().Contains("gateway.hub");

    /// <summary>
    /// 路由器里认出「内置中枢网关」（BE6500 Pro / BE10000 Pro / 全屋路由 Pro 的主路由 …）：
    /// 型号认不全，只能运行时探一次——在它 8086 端口上认到极客版登录页就记在这里，本次运行不再探。
    /// 找到后它和独立网关一样能开极客版，家里也算「有中枢」。
    /// </summary>
    [property: JsonIgnore]
    [ObservableProperty] private bool _hasRouterHub;

    /// <summary>这台设备能不能开「自动化极客版」：独立中枢网关，或是探到了内置中枢的路由器。</summary>
    [JsonIgnore]
    public bool CanOpenGeek => IsHub || HasRouterHub;

    partial void OnHasRouterHubChanged(bool value) => OnPropertyChanged(nameof(CanOpenGeek));

    /// <summary>抽屉里的整机电源开关卡片（开关类走多路通道卡片，不重复显示）。</summary>
    [JsonIgnore] public bool IsPower => HasPower;

    /// <summary>
    /// 抽屉电源卡是否显示：属性电源与动作电源（红外遥控器）都给一颗开关。
    /// 浴霸已经有专用控制区（第一枚就是照明），不再重复铺一张电源卡。
    /// </summary>
    [JsonIgnore]
    public bool ShowPowerCard => (HasPower || HasActionPower) &&
                                 !(IsBathHeater && HasBathPanel && BathSchema?.Light != null);

    /// <summary>
    /// 类目上没有整机开关的设备：网关 / 中枢、路由器、门锁、音箱、各类传感器、摄像头。
    /// 它们的规格里也常带可写 on（指示灯、夜灯、报警开关、播放开关、摄像头开关），但那不是「设备开关」，
    /// 卡片上不该出现电源键，也不该点亮开启态的右缘渐变。
    /// 判定词按大类拆成几段匹配：spec_type 的大类段形如 device:router / device:lock / device:speaker。
    /// </summary>
    [JsonIgnore]
    public bool HasNoCardPower
    {
        get
        {
            if (IsCamera) return true;

            var cat = Category.ToLowerInvariant();
            var model = Model.ToLowerInvariant();
            return cat.Contains("gateway", StringComparison.Ordinal)
                   || cat.Contains("sensor", StringComparison.Ordinal)
                   || cat.Contains("router", StringComparison.Ordinal)
                   || cat.Contains("lock", StringComparison.Ordinal)
                   || cat.Contains("speaker", StringComparison.Ordinal)
                   || cat.Contains("voice-assistant", StringComparison.Ordinal)
                   || cat is "hub" or "central-hub"
                   || model.Contains("gateway", StringComparison.Ordinal)
                   || model.Contains(".router.", StringComparison.Ordinal)
                   || model.Contains(".lock.", StringComparison.Ordinal)
                   || model.Contains(".wifispeaker.", StringComparison.Ordinal);
        }
    }

    /// <summary>门锁类：开锁 / 布防这类动作不可逆，AI 代操作一律拦掉，只留给用户手动。</summary>
    [JsonIgnore]
    public bool IsLockLike =>
        Category.Contains("lock", StringComparison.OrdinalIgnoreCase)
        || Model.Contains(".lock.", StringComparison.OrdinalIgnoreCase);

    /// <summary>卡片是否显示单个开关：整机电源、窗帘、单路通断模块都算；墙壁开关 / 场景按键、网关 / 路由 / 门锁 / 音箱 / 传感器不算。
    /// 单键墙开和米家拆出来的单键虚拟设备例外：它们本来就只有一路，卡上必须给开关；多键仍进抽屉操作。</summary>
    [JsonIgnore] public bool ShowCardSwitch => !HasNoCardPower &&
        (IsChannelCard || IsSplitChild ||
         (IsControllable && Channels.Count <= 1 && (!IsKeyPanel || (Channels.Count == 1 && Spec != null))));

    /// <summary>卡片右侧的开关：离线设备不画——连指令都发不出去，摆一枚按不动的开关只会误导。
    /// 多键面板有按键标为灯时也给一颗灯泡开关，只切标了灯的那几路。</summary>
    [JsonIgnore] public bool ShowCardPower => IsOnline && (ShowCardSwitch || ShowCardMarkedLightSwitch);

    /// <summary>多路开关卡片只显示「N 路」角标，具体每一路进抽屉操作。</summary>
    [JsonIgnore] public bool ShowChannelBadge => Channels.Count > 1;

    /// <summary>抽屉是否显示通道列表（单路开关也要能单独操作；阀门改用阀门卡，不铺键帽）。</summary>
    [JsonIgnore] public bool HasChannels => Channels.Count > 0 && !IsValveDevice;

    /// <summary>
    /// 阀门类设备（水阀、燃气阀这些）：米家里常常复用一个「单路开关」模板
    /// （lemesh 水阀报的就是 device:switch，只有一个 on 属性和一个 toggle 动作），
    /// 照墙壁开关铺 240 的键帽会是一块空白按键，还看不出开没开。
    /// 规格里没有阀门语义，只能按名字里的「阀」或型号里的 valve 认；
    /// 本机改名后 CloudName 还留原名，认得出。
    /// </summary>
    [JsonIgnore]
    public bool IsValveDevice
    {
        get
        {
            if (IsGroup) return false;
            if (Name.Contains('阀') || CloudName.Contains('阀')) return true;
            var m = Model.ToLowerInvariant();
            return m.Contains("valve", StringComparison.Ordinal);
        }
    }

    /// <summary>阀门状态文案直接跟着设备自身的开关状态走：已打开 / 已关闭。</summary>
    [JsonIgnore] public string ValveStateText => !IsOnline ? "离线" : IsOn ? "已打开" : "已关闭";

    /// <summary>详情底部「全部按键独立」：多键开关、屏下带实体按键的家庭面板都值得拆；阀门没有按键，不给这个入口。</summary>
    [JsonIgnore] public bool ShowSplitSwitchAction =>
        !IsValveDevice && (IsSwitchDevice || (Channels.Count > 1 && CardMetricsCatalog.IsControlPanel(this)));

    /// <summary>
    /// 详情页按键墙的列数：照原厂面板的键位排，不按窗口宽度自适应。
    /// 1–3 键是一联排，4 键是 2×2，5–6 键 3×2，再多每行 4 个。
    /// </summary>
    [JsonIgnore]
    public int ChannelColumns => Channels.Count switch
    {
        <= 1 => 1,
        <= 3 => Channels.Count,
        4 => 2,
        <= 6 => 3,
        _ => 4
    };

    /// <summary>按键墙右上角的键数说明（几键就几个按钮，这里只是把数字说出来）。</summary>
    [JsonIgnore] public string ChannelCountText => Channels.Count > 0 ? $"{Channels.Count} 键" : "";

    /// <summary>卡片开关的聚合态（多路时任意一路开即视为开）。</summary>
    [JsonIgnore] public bool IsControllable => IsCurtainLike || HasPower || Channels.Count > 0 || HasActionPower;

    /// <summary>设备组（米家把多盏灯等打包成一个虚拟设备，did 形如 group.xxx）。</summary>
    [JsonIgnore] public bool IsGroup => Did.StartsWith("group.", StringComparison.OrdinalIgnoreCase);

    /// <summary>组再进设备列表时卡片上的标签：灯组要能一眼认出来，其他组归为设备组。</summary>
    [JsonIgnore] public string GroupTag => IsGroup ? (IsLight ? "灯组" : "设备组") : "";

    /// <summary>
    /// 第三方品牌名（格力 / 美的 / 石头）：由第三方投影写入，米家设备保持空串。
    /// 卡片角标「第三方」与第三方导航页都按它分流。
    /// </summary>
    [JsonIgnore] public string ThirdPartyBrand { get; set; } = "";

    /// <summary>是不是第三方（局域网直连）设备。</summary>
    [JsonIgnore] public bool IsThirdParty => ThirdPartyBrand.Length > 0;

    /// <summary>卡片角标的悬停提示：带上品牌，一眼知道是哪家的设备。</summary>
    [JsonIgnore] public string ThirdPartyTip => IsThirdParty ? $"第三方设备 · {ThirdPartyBrand}" : "";

    /// <summary>
    /// 第三方品牌云端档案里的真实市售型号（美的 productModel）。局域网协议拿不到它，只有登录品牌云才有；
    /// 设置页的设备清单显示它，比「干衣机」这种类型名更有用。
    /// </summary>
    [JsonIgnore] public string ThirdPartyMarketModel { get; set; } = "";

    /// <summary>
    /// 第三方品牌云端下发的设备图片地址（目前美的官方不下发，恒为空）。
    /// 有值时卡片用它做真机图，没有就退回矢量图标。
    /// </summary>
    [JsonIgnore] public string ThirdPartyIconUrl { get; set; } = "";

    /// <summary>
    /// 第三方设备的品类（ac / washer / dryer / oven / vacuum）：卡片按它取品类官方图兜底。
    /// </summary>
    [JsonIgnore] public string ThirdPartyCategory { get; set; } = "";

    // ===== 美的燃气热水器（0xE3，局域网直连）：状态、目标水温与三项特色功能 =====

    /// <summary>是不是美的燃气热水器（第三方投影借用米家 water-heater 大类）。</summary>
    [JsonIgnore] public bool IsMideaWaterHeater =>
        IsThirdParty && ThirdPartyBrand == "美的" && Category == "water-heater";

    /// <summary>是否已经读到过至少一份热水器状态（没读到前面板整块不出现）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterReady;

    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterPower = true;
    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterBurning;
    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterZeroCold;
    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterZeroColdPulse;
    [property: JsonIgnore] [ObservableProperty] private bool _mideaHeaterSmartVolume;
    [property: JsonIgnore] [ObservableProperty] private double _mideaHeaterCurrentTemp;
    [property: JsonIgnore] [ObservableProperty] private double _mideaHeaterTargetTemp = 40;

    partial void OnMideaHeaterReadyChanged(bool value) => OnPropertyChanged(nameof(HasMideaWaterHeaterPanel));
    partial void OnMideaHeaterPowerChanged(bool value)
    {
        OnPropertyChanged(nameof(MideaHeaterStatusText));
        OnPropertyChanged(nameof(MideaHeaterStatusOn));
    }
    partial void OnMideaHeaterBurningChanged(bool value) => OnPropertyChanged(nameof(MideaHeaterStatusText));
    partial void OnMideaHeaterCurrentTempChanged(double value) => OnPropertyChanged(nameof(MideaHeaterCurrentText));
    partial void OnMideaHeaterTargetTempChanged(double value) => OnPropertyChanged(nameof(MideaHeaterTargetTempInput));

    /// <summary>详情页是否出燃气热水器面板。</summary>
    [JsonIgnore] public bool HasMideaWaterHeaterPanel => IsMideaWaterHeater && MideaHeaterReady;

    /// <summary>热水器状态：待机中 / 燃烧中 / 已关机。</summary>
    [JsonIgnore]
    public string MideaHeaterStatusText => !MideaHeaterPower ? "已关机" : MideaHeaterBurning ? "燃烧中" : "待机中";

    /// <summary>状态圆点：开机（待机或燃烧）就点亮。</summary>
    [JsonIgnore] public bool MideaHeaterStatusOn => MideaHeaterPower;

    /// <summary>当前进水 / 出水温度读数。</summary>
    [JsonIgnore] public string MideaHeaterCurrentText => $"{MideaHeaterCurrentTemp:0.#}℃";

    /// <summary>目标水温步进器写入点，由详情抽屉接到下发逻辑。</summary>
    [JsonIgnore] public Action<double>? MideaHeaterTargetTempSink { get; set; }

    /// <summary>步进器读到的当前目标水温；写回时转给 <see cref="MideaHeaterTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double MideaHeaterTargetTempInput
    {
        get => MideaHeaterTargetTemp;
        set => MideaHeaterTargetTempSink?.Invoke(value);
    }

    /// <summary>下发失败或回读后把界面拨回真实值。</summary>
    public void RefreshMideaHeaterTargetTempInput() => OnPropertyChanged(nameof(MideaHeaterTargetTempInput));

    /// <summary>把一次状态快照（原始字段）贴到热水器面板上。</summary>
    public void ApplyMideaHeaterState(IReadOnlyDictionary<string, object?>? raw)
    {
        if (!IsMideaWaterHeater || raw == null) return;
        if (raw.TryGetValue("power", out var power) && power is bool p)
        {
            MideaHeaterPower = p;
            if (IsOn != p) IsOn = p;
        }
        if (raw.TryGetValue("burning", out var burning) && burning is bool b) MideaHeaterBurning = b;
        if (raw.TryGetValue("zeroColdWater", out var zcw) && zcw is bool z1) MideaHeaterZeroCold = z1;
        if (raw.TryGetValue("zeroColdPulse", out var zcp) && zcp is bool z2) MideaHeaterZeroColdPulse = z2;
        if (raw.TryGetValue("smartVolume", out var sv) && sv is bool z3) MideaHeaterSmartVolume = z3;
        if (raw.TryGetValue("currentTemp", out var ct) && ct != null) MideaHeaterCurrentTemp = ToDouble(ct);
        if (raw.TryGetValue("targetTemp", out var tt) && tt != null)
        {
            var temp = ToDouble(tt);
            if (temp > 1) MideaHeaterTargetTemp = temp;
        }
        if (!MideaHeaterReady) MideaHeaterReady = true;
        OnPropertyChanged(nameof(MideaHeaterTargetTempInput));
    }

    // ===== 美的冰箱（0xCA，局域网只读）：三区温度、门状态、运行模式、保鲜净化与运行数据 =====

    /// <summary>是不是美的冰箱（第三方投影借用米家 refrigerator 大类）。</summary>
    [JsonIgnore] public bool IsMideaFridge => IsRefrigerator && IsThirdParty && ThirdPartyBrand == "美的";

    [property: JsonIgnore] [ObservableProperty] private bool _mideaFridgeReady;

    [property: JsonIgnore] [ObservableProperty] private double? _fridgeActualTemp;
    [property: JsonIgnore] [ObservableProperty] private double? _freezerActualTemp;
    [property: JsonIgnore] [ObservableProperty] private double? _flexActualTemp;
    [property: JsonIgnore] [ObservableProperty] private int _fridgeSetTemp = 4;
    [property: JsonIgnore] [ObservableProperty] private int _freezerSetTemp = -18;
    [property: JsonIgnore] [ObservableProperty] private int _flexSetTemp;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeDoorOpen;
    [property: JsonIgnore] [ObservableProperty] private bool _freezerDoorOpen;
    [property: JsonIgnore] [ObservableProperty] private bool _flexDoorOpen;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeHasError;
    [property: JsonIgnore] [ObservableProperty] private int _fridgeEnergyWh;
    [property: JsonIgnore] [ObservableProperty] private int _fridgeFastColdMinute;
    [property: JsonIgnore] [ObservableProperty] private int _fridgeFastFreezeMinute;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeQuickCool;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeQuickFreeze;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeDeepFreeze;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeHoliday;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeMoisturize;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeSmart;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgePreserve;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeEnergySaving;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeMicrocrystalFresh;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeDryZone;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeElectronicSmell;
    [property: JsonIgnore] [ObservableProperty] private bool _fridgeSmartHumidity;

    partial void OnMideaFridgeReadyChanged(bool value) => OnPropertyChanged(nameof(HasMideaFridgePanel));
    partial void OnFridgeActualTempChanged(double? value) => OnPropertyChanged(nameof(FridgeTempText));
    partial void OnFreezerActualTempChanged(double? value) => OnPropertyChanged(nameof(FreezerTempText));
    partial void OnFlexActualTempChanged(double? value)
    {
        OnPropertyChanged(nameof(FlexTempText));
        OnPropertyChanged(nameof(HasFlexZone));
    }
    partial void OnFridgeSetTempChanged(int value) => OnPropertyChanged(nameof(FridgeSetText));
    partial void OnFreezerSetTempChanged(int value) => OnPropertyChanged(nameof(FreezerSetText));
    partial void OnFlexSetTempChanged(int value)
    {
        OnPropertyChanged(nameof(FlexSetText));
        OnPropertyChanged(nameof(HasFlexZone));
    }
    partial void OnFridgeDoorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(DoorWarningText));
        OnPropertyChanged(nameof(HasDoorWarning));
    }
    partial void OnFreezerDoorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(DoorWarningText));
        OnPropertyChanged(nameof(HasDoorWarning));
    }
    partial void OnFlexDoorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(DoorWarningText));
        OnPropertyChanged(nameof(HasDoorWarning));
    }
    partial void OnFridgeHasErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(FridgeStatusText));
        OnPropertyChanged(nameof(FridgeStatusOn));
    }
    partial void OnFridgeEnergyWhChanged(int value) => OnPropertyChanged(nameof(FridgeEnergyText));
    partial void OnFridgeFastColdMinuteChanged(int value)
    {
        OnPropertyChanged(nameof(FridgeFastColdText));
        OnPropertyChanged(nameof(HasFridgeFastCold));
    }
    partial void OnFridgeFastFreezeMinuteChanged(int value)
    {
        OnPropertyChanged(nameof(FridgeFastFreezeText));
        OnPropertyChanged(nameof(HasFridgeFastFreeze));
    }

    /// <summary>详情页是否出冰箱面板。</summary>
    [JsonIgnore] public bool HasMideaFridgePanel => IsMideaFridge && MideaFridgeReady;

    [JsonIgnore] public bool FridgeStatusOn => !FridgeHasError;
    [JsonIgnore] public string FridgeStatusText => FridgeHasError ? "故障" : "运行中";

    [JsonIgnore] public string FridgeTempText => FridgeActualTemp is { } t ? $"{t:0.0}℃" : "—";
    [JsonIgnore] public string FreezerTempText => FreezerActualTemp is { } t ? $"{t:0.0}℃" : "—";
    [JsonIgnore] public string FlexTempText => FlexActualTemp is { } t ? $"{t:0.0}℃" : "—";
    [JsonIgnore] public string FridgeSetText => $"设定 {FridgeSetTemp}℃";
    [JsonIgnore] public string FreezerSetText => $"设定 {FreezerSetTemp}℃";
    [JsonIgnore] public string FlexSetText => $"设定 {FlexSetTemp}℃";
    [JsonIgnore] public bool HasFlexZone => FlexSetTemp != 0 || FlexActualTemp.HasValue;

    [JsonIgnore] public bool HasDoorWarning => FridgeDoorOpen || FreezerDoorOpen || FlexDoorOpen;

    [JsonIgnore]
    public string DoorWarningText
    {
        get
        {
            var parts = new List<string>(3);
            if (FridgeDoorOpen) parts.Add("冷藏门");
            if (FreezerDoorOpen) parts.Add("冷冻门");
            if (FlexDoorOpen) parts.Add("变温门");
            return parts.Count == 0 ? "" : string.Join("、", parts) + "未关";
        }
    }

    /// <summary>最近 24 小时耗电（度）。</summary>
    [JsonIgnore] public string FridgeEnergyText => $"{FridgeEnergyWh / 1000.0:0.00} 度";

    [JsonIgnore] public bool HasFridgeFastCold => FridgeFastColdMinute > 0;
    [JsonIgnore] public bool HasFridgeFastFreeze => FridgeFastFreezeMinute > 0;
    [JsonIgnore] public string FridgeFastColdText => $"速冷剩余 {FridgeFastColdMinute} 分钟";
    [JsonIgnore] public string FridgeFastFreezeText => $"速冻剩余 {FridgeFastFreezeMinute} 分钟";

    /// <summary>把一次状态快照（原始字段）贴到冰箱面板上。</summary>
    public void ApplyMideaFridgeState(IReadOnlyDictionary<string, object?>? raw)
    {
        if (!IsMideaFridge || raw == null) return;
        FridgeActualTemp = RawDouble(raw, "fridge");
        FreezerActualTemp = RawDouble(raw, "freezer");
        FlexActualTemp = RawDouble(raw, "flex");
        if (raw.TryGetValue("fridgeSet", out var fs) && fs != null) FridgeSetTemp = ToInt(fs);
        if (raw.TryGetValue("freezerSet", out var fz) && fz != null) FreezerSetTemp = ToInt(fz);
        if (raw.TryGetValue("flexSet", out var fx) && fx != null) FlexSetTemp = ToInt(fx);
        FridgeDoorOpen = RawBool(raw, "fridgeDoor");
        FreezerDoorOpen = RawBool(raw, "freezerDoor");
        FlexDoorOpen = RawBool(raw, "flexDoor");
        FridgeHasError = RawBool(raw, "error");
        if (raw.TryGetValue("energyWh", out var ew) && ew != null) FridgeEnergyWh = ToInt(ew);
        if (raw.TryGetValue("fastColdMinute", out var fc) && fc != null) FridgeFastColdMinute = ToInt(fc);
        if (raw.TryGetValue("fastFreezeMinute", out var ff) && ff != null) FridgeFastFreezeMinute = ToInt(ff);
        FridgeQuickCool = RawBool(raw, "codeMode");
        FridgeQuickFreeze = RawBool(raw, "freezingMode");
        FridgeDeepFreeze = RawBool(raw, "acmeFreezingMode");
        FridgeHoliday = RawBool(raw, "holidayMode");
        FridgeMoisturize = RawBool(raw, "moisturizeMode");
        FridgeSmart = RawBool(raw, "smartMode");
        FridgePreserve = RawBool(raw, "preservationMode");
        FridgeEnergySaving = RawBool(raw, "energySavingMode");
        FridgeMicrocrystalFresh = RawBool(raw, "microcrystalFresh");
        FridgeDryZone = RawBool(raw, "dryZone");
        FridgeElectronicSmell = RawBool(raw, "electronicSmell");
        FridgeSmartHumidity = RawBool(raw, "smartHumidity");
        if (!MideaFridgeReady) MideaFridgeReady = true;
    }

    private static double? RawDouble(IReadOnlyDictionary<string, object?> raw, string key) =>
        raw.TryGetValue(key, out var value) && value != null ? ToDouble(value) : null;

    private static bool RawBool(IReadOnlyDictionary<string, object?> raw, string key) =>
        raw.TryGetValue(key, out var value) && value is bool b && b;

    /// <summary>多键开关被米家拆出来的单键虚拟设备（did 形如 &lt;parent&gt;.sN）。</summary>
    [JsonIgnore] public bool IsSplitChild => ChannelSiid > 0;

    /// <summary>墙壁开关 / 场景按键类设备（多键以虚拟子设备出现）；设置里可以整类隐藏。</summary>
    [JsonIgnore] public bool IsSwitchDevice => !IsGroup && IconKey == "switch";

    /// <summary>
    /// 物理按键面板：墙上的开关、场景键、智能中控屏。它们的规格里带 switch-sensor（按键传感）服务，
    /// 卡面只当入口，不给电源键；单路通断器、电脑开机卡、水阀这类没有按键服务的设备照常给开关。
    /// 规格还没到手时先按面板处理，避免墙上开关的卡片先闪一下电源键。
    /// </summary>
    [JsonIgnore]
    public bool IsKeyPanel => IsSwitchDevice && (Spec == null || Spec.HasService("switch-sensor"));

    /// <summary>
    /// 能不能按「一路一张卡」铺开：多键开关，以及带实体按键的带屏中控 / 家庭面板。
    /// 家庭面板的屏幕下就是三路实体键，跟墙开一样需要一路一张卡直接在列表里开关；
    /// 多路插座、窗帘电机虽然也有通道，但整台仍是「一个东西」，不拆。
    /// </summary>
    [JsonIgnore]
    public bool CanSplitIntoKeyCards =>
        !string.IsNullOrEmpty(Did)
        && !IsGroup
        && !IsSplitChild
        && !HasNoCardPower
        && Channels.Count > 1
        && (IsSwitchDevice || CardMetricsCatalog.IsControlPanel(this));

    // ===== 无线遥控 / 旋钮按键 =====
    // 这类设备云端没有可写属性，只会回报按键事件，米家的自动化绑在事件上。
    // 米家遥控的规格有三种写法，这里统一收成「一颗键 × 单击 / 双击 / 长按」：
    //   1) 一个 button-event，出参是 button-type + event-type（中枢旋钮开关就是这种）；
    //   2) 每个键一个 switch-sensor 服务，服务里是 click / double-click / long-press 三条事件；
    //   3) 一个 switch-sensor 服务，事件带 button-type 出参（多键遥控，如领普 18 键面板）。

    /// <summary>遥控按键的两种触发写法。</summary>
    public enum RemoteKeyProtocol
    {
        /// <summary>一个事件管所有键：键看 button-type 出参，手势看 event-type 出参。</summary>
        ButtonEvent,

        /// <summary>事件本身就是某个键的某种手势：手势看事件号，键看服务或 button-type 出参。</summary>
        SensorEvent
    }

    /// <summary>抽屉里的一颗虚拟键：只描述「怎么在米家触发条件里认出它」。</summary>
    public sealed class RemoteKeyDef
    {
        public string Name { get; set; } = "";

        public required RemoteKeyProtocol Protocol { get; init; }

        /// <summary>按键事件所在的服务 siid。</summary>
        public int Siid { get; init; }

        /// <summary>各手势对应的事件 eiid（0 表示这一键没有该手势）。</summary>
        public int[] GestureEiids { get; init; } = new int[3];

        /// <summary>需要在 sub_props 里核对的 button-type：piid 与值；piid 为 0 表示不用核对。</summary>
        public int ButtonPiid { get; init; }
        public int ButtonValue { get; init; }
    }

    [JsonIgnore] private List<RemoteKeyDef> _remoteKeys = new();
    [JsonIgnore] private int _remoteGestureMask;
    [JsonIgnore] private string _remoteButtonEventKey = "";
    [JsonIgnore] private int _remoteButtonEventSiid;
    [JsonIgnore] private int _remoteEventTypePiid;

    /// <summary>规格里有没有可模拟的按键：无线遥控 / 旋钮开关有，普通设备没有。</summary>
    [JsonIgnore] public bool HasRemoteKeys => _remoteKeys.Count > 0;

    [JsonIgnore] public IReadOnlyList<RemoteKeyDef> RemoteKeys => _remoteKeys;

    /// <summary>这颗设备支持哪些手势：bit0 单击、bit1 双击、bit2 长按。</summary>
    [JsonIgnore] public int RemoteGestureMask => _remoteGestureMask;

    public bool SupportsRemoteGesture(int gesture) =>
        gesture is >= 0 and <= 2 && (_remoteGestureMask & (1 << gesture)) != 0;

    /// <summary>统一按键事件的 key（形如 event.2.1100），SensorEvent 不用它。</summary>
    [JsonIgnore] public string RemoteButtonEventKey => _remoteButtonEventKey;
    [JsonIgnore] public int RemoteButtonEventSiid => _remoteButtonEventSiid;
    [JsonIgnore] public int RemoteEventTypePiid => _remoteEventTypePiid;

    /// <summary>抽屉卡片标题：带旋转传感器的叫「旋钮按键」，其余遥控器叫「遥控按键」。</summary>
    [JsonIgnore]
    public string RemoteKeyPanelTitle =>
        Spec?.HasService("rotate-sensor") == true ? "旋钮按键" : "遥控按键";

    /// <summary>某个键的某种手势对应的事件 key；这一键没有该手势时为空。</summary>
    public string? RemoteTriggerKey(RemoteKeyDef key, int gesture)
    {
        if (gesture is < 0 or > 2) return null;

        if (key.Protocol == RemoteKeyProtocol.ButtonEvent)
            return _remoteButtonEventKey.Length > 0 ? _remoteButtonEventKey : null;

        return key.GestureEiids[gesture] > 0
            ? $"event.{key.Siid}.{key.GestureEiids[gesture]}"
            : null;
    }

    private static readonly string[] RemoteKeyNumerals =
    {
        "一", "二", "三", "四", "五", "六", "七", "八", "九", "十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十"
    };

    /// <summary>键名：单键直接叫「按键」，多键用规格标签（是纯数字就按序补中文序号）。</summary>
    private static string RemoteKeyName(string? label, int index, int count)
    {
        if (count == 1) return "按键";
        var clean = (label ?? "").Trim();
        if (clean.Length > 0 && !clean.All(char.IsDigit)) return clean;
        return index < RemoteKeyNumerals.Length ? $"按键{RemoteKeyNumerals[index]}" : $"按键 {index + 1}";
    }

    /// <summary>事件名 → 手势：0 单击、1 双击、2 长按；不认识的返回 -1。</summary>
    private static int RemoteGestureOfEvent(string name)
    {
        var label = RemoteGestureOfLabel(name);
        if (label >= 0) return label;
        return name switch
        {
            "click" or "single-click" or "single_click" or "button-click" or "short-press" => 0,
            "double-click" or "double_click" or "double-click-event" or "double-press" or "double_press" => 1,
            "long-press" or "long_press" or "long-click" or "long-press-start" or "long_press_start"
                or "hold" => 2,
            _ => -1
        };
    }

    /// <summary>
    /// 枚举 / 事件名里的文字 → 手势：各厂商的事件编号习惯不一样（有的双击是 2、有的从 1 起算、
    /// 有的把长按拆成开始与结束），规格描述里的「单击 / 双击 / 长按」比数字可靠。
    /// 长按的「松开 / 结束」不算独立手势，返回 -1。
    /// </summary>
    private static int RemoteGestureOfLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return -1;
        if (text.Contains('松') || text.Contains("结束") || text.Contains("释放")) return -1;
        if (text.Contains("双击") || text.Contains("双按")) return 1;
        if (text.Contains("长按")) return 2;
        if (text.Contains("单击") || text.Contains("短按") || text.Contains("点击")) return 0;

        var lower = text.ToLowerInvariant();
        if (lower.Contains("let-go") || lower.Contains("release") ||
            lower.Contains("-end") || lower.Contains("_end")) return -1;
        if (lower.Contains("double")) return 1;
        if (lower.Contains("long-press") || lower.Contains("long_press") || lower.Contains("hold")) return 2;
        if (lower.Contains("single") || lower.Contains("click")) return 0;
        return -1;
    }

    /// <summary>规格到手后解析按键；没有就清空，避免换规格残留上一台的键位。</summary>
    private void BuildRemoteKeys(DeviceSpec spec)
    {
        _remoteKeys = new List<RemoteKeyDef>();
        _remoteGestureMask = 0;
        _remoteButtonEventKey = "";
        _remoteButtonEventSiid = 0;
        _remoteEventTypePiid = 0;

        // 有可写开关的设备走按键墙（含「已转无线」那一路）；这里只服务纯按键遥控，别铺两套
        if (HasPower || HasActionPower || Channels.Count > 0) return;

        // 1) 统一按键事件
        var buttonEvent = spec.Events.FirstOrDefault(e => e.Name == "button-event");
        if (buttonEvent != null && BuildButtonEventKeys(spec, buttonEvent)) return;

        // 2) / 3) 开关传感器
        BuildSensorKeys(spec);
    }

    /// <summary>一个 button-event + button-type / event-type：一台设备一棵按键树。</summary>
    private bool BuildButtonEventKeys(DeviceSpec spec, SpecEventDef evt)
    {
        SpecPropertyDef? typeProp = null;
        SpecPropertyDef? eventProp = null;
        foreach (var piid in evt.ArgPiids)
        {
            var prop = spec.FindProp(evt.Siid, piid);
            if (prop == null) continue;
            if (prop.Name == "button-type") typeProp = prop;
            else if (prop.Name == "event-type") eventProp = prop;
        }
        if (eventProp == null) return false;

        _remoteButtonEventKey = evt.Key;
        _remoteButtonEventSiid = evt.Siid;
        _remoteEventTypePiid = eventProp.Piid;

        // 手势认 event-type 的可选值：先读枚举文字（各家编号习惯不一，有的从 1 起算，
        // 有的把长按拆成「开始 / 结束」两条），文字没线索才按数字推；规格没列全时按三档全开
        var zeroBased = eventProp.Options.Any(o => o.Value == 0);
        var mask = 0;
        foreach (var option in eventProp.Options)
        {
            var gesture = RemoteGestureOfLabel(option.Label);
            if (gesture < 0) gesture = RemoteGestureOfLabel(option.RawLabel);
            if (gesture < 0)
                gesture = zeroBased
                    ? option.Value is >= 0 and <= 2 ? option.Value : -1
                    : option.Value is >= 1 and <= 3 ? option.Value - 1 : -1;
            if (gesture >= 0) mask |= 1 << gesture;
        }
        _remoteGestureMask = mask == 0 ? 0b111 : mask;

        var options = typeProp?.Options.OrderBy(o => o.Value).ToList() ?? new List<SpecOptionDef>();
        if (options.Count == 0)
        {
            _remoteKeys.Add(new RemoteKeyDef
            {
                Name = "按键",
                Protocol = RemoteKeyProtocol.ButtonEvent,
                Siid = evt.Siid
            });
            return true;
        }

        for (var i = 0; i < options.Count; i++)
        {
            _remoteKeys.Add(new RemoteKeyDef
            {
                Name = RemoteKeyName(options[i].Label, i, options.Count),
                Protocol = RemoteKeyProtocol.ButtonEvent,
                Siid = evt.Siid,
                ButtonPiid = typeProp!.Piid,
                ButtonValue = options[i].Value
            });
        }
        return true;
    }

    /// <summary>每键一个 switch-sensor 服务，或一个服务里用 button-type 出参区分多键。</summary>
    private void BuildSensorKeys(DeviceSpec spec)
    {
        var groups = spec.Events
            .Where(e => e.ServiceName.StartsWith("switch-sensor", StringComparison.Ordinal))
            .GroupBy(e => e.Siid)
            .OrderBy(g => g.Key)
            .ToList();

        foreach (var group in groups)
        {
            var gestures = new int[3];
            foreach (var evt in group)
            {
                var gesture = RemoteGestureOfEvent(evt.Name);
                if (gesture >= 0 && gestures[gesture] == 0) gestures[gesture] = evt.Eiid;
            }
            if (gestures.All(x => x == 0)) continue;

            _remoteGestureMask |= (gestures[0] > 0 ? 1 : 0) | (gestures[1] > 0 ? 2 : 0) | (gestures[2] > 0 ? 4 : 0);

            var typeProp = spec.Properties.FirstOrDefault(p => p.Siid == group.Key && p.Name == "button-type");
            var options = typeProp?.Options.OrderBy(o => o.Value).ToList() ?? new List<SpecOptionDef>();
            if (options.Count > 1)
            {
                for (var i = 0; i < options.Count; i++)
                {
                    _remoteKeys.Add(new RemoteKeyDef
                    {
                        Name = RemoteKeyName(options[i].Label, i, options.Count),
                        Protocol = RemoteKeyProtocol.SensorEvent,
                        Siid = group.Key,
                        GestureEiids = (int[])gestures.Clone(),
                        ButtonPiid = typeProp!.Piid,
                        ButtonValue = options[i].Value
                    });
                }
            }
            else
            {
                _remoteKeys.Add(new RemoteKeyDef
                {
                    Protocol = RemoteKeyProtocol.SensorEvent,
                    Siid = group.Key,
                    GestureEiids = gestures
                });
            }
        }

        // 单服务单键的名字要等所有键收齐才知道叫「按键」还是「按键一」；这里统一补
        for (var i = 0; i < _remoteKeys.Count; i++)
        {
            if (string.IsNullOrEmpty(_remoteKeys[i].Name))
                _remoteKeys[i].Name = RemoteKeyName(null, i, _remoteKeys.Count);
        }
    }

    /// <summary>
    /// 规格里没写、但云端自动化里确实绑了的手势：从触发条件反补进键位表。
    /// 领普推窗器这类规格只声明一条 click（双击 / 长按压根没列），米家里却能把它们绑成自动化；
    /// 绑过的就是真的，比按规格猜可靠。一条都没绑过就不放开，别让人点了没反应。
    /// </summary>
    /// <returns>补到了新东西：界面要重算手势条。</returns>
    public bool LearnRemoteGestures(IEnumerable<MijiaScene>? scenes)
    {
        if (!HasRemoteKeys || scenes == null) return false;
        var did = TargetDid ?? Did;
        if (string.IsNullOrEmpty(did)) return false;

        var changed = false;
        foreach (var scene in scenes)
        {
            if (!scene.IsAutomation) continue;
            foreach (var trigger in scene.Triggers)
            {
                if (!string.Equals(trigger.Src, "device", StringComparison.Ordinal)) continue;
                if (!MijiaScene.SameDid(trigger.DeviceDid, did)) continue;
                if (!TryParseEventKey(trigger.Key, out var siid, out var eiid)) continue;

                foreach (var key in _remoteKeys)
                {
                    if (key.Siid != siid) continue;
                    var gesture = key.Protocol == RemoteKeyProtocol.ButtonEvent
                        ? ButtonEventGesture(key, trigger)
                        : SensorEventGesture(key, trigger, eiid);
                    if (gesture is < 0 or > 2) continue;

                    if (key.Protocol == RemoteKeyProtocol.SensorEvent)
                    {
                        // 这一档已经认给别的事件号就不改口；同一事件号也不能同时算两种手势，
                        // 否则「双击」会去命中单击那条自动化
                        if (key.GestureEiids[gesture] > 0) continue;
                        if (key.GestureEiids.Any(x => x == eiid)) continue;
                        key.GestureEiids[gesture] = eiid;
                        changed = true;
                    }

                    if ((_remoteGestureMask & (1 << gesture)) != 0) continue;
                    _remoteGestureMask |= 1 << gesture;
                    changed = true;
                }
            }
        }

        if (changed) OnPropertyChanged(nameof(RemoteGestureMask));
        return changed;
    }

    /// <summary>统一 button-event 写法：手势看触发条件里 event-type 的值，没带值时退到触发名文字。</summary>
    private int ButtonEventGesture(RemoteKeyDef key, SceneTrigger trigger)
    {
        if (_remoteEventTypePiid > 0 && key.Siid == _remoteButtonEventSiid)
        {
            foreach (var prop in trigger.SubProps)
            {
                if (prop.Siid != key.Siid || prop.Piid != _remoteEventTypePiid) continue;
                return int.TryParse(prop.Value, out var value) && value is >= 0 and <= 2 ? value : -1;
            }
        }
        return RemoteGestureOfLabel(trigger.Name);
    }

    /// <summary>
    /// 一事件一手势的写法：事件号本身就代表手势。规格里没这一档时，只认触发条件名字里的
    /// 「双击 / 长按」文字，或照米家的标准编号推（单击确实落在 1 号事件，2、3 号才是双击、长按）。
    /// </summary>
    private static int SensorEventGesture(RemoteKeyDef key, SceneTrigger trigger, int eiid)
    {
        var byLabel = RemoteGestureOfLabel(trigger.Name);
        if (byLabel >= 0) return byLabel;
        return key.GestureEiids[0] == 1 && eiid is 2 or 3 ? eiid - 1 : -1;
    }

    /// <summary>event.&lt;siid&gt;.&lt;eiid&gt;（个别写法中间还带 model）取后两段。</summary>
    private static bool TryParseEventKey(string? key, out int siid, out int eiid)
    {
        siid = eiid = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0] != "event") return false;
        return int.TryParse(parts[^2], out siid) && int.TryParse(parts[^1], out eiid);
    }

    /// <summary>卡片副标题：房间 + 读数（有读数时），段间用「·」紧连，一行放得下就不折行。</summary>
    [JsonIgnore]
    public string CardSubtitle =>
        string.IsNullOrEmpty(MetricsText) ? RoomName : $"{RoomName}·{MetricsText}";
    /// <summary>悬停提示用的完整读数：不省略，所有已选读数都展示出来。</summary>
    [JsonIgnore]
    public string CardSubtitleTooltip =>
        CardMetricTexts.Count == 0 ? CardSubtitle : $"{RoomName}·{string.Join("·", CardMetricTexts.Values)}";

    partial void OnMetricsTextChanged(string value)
    {
        OnPropertyChanged(nameof(CardSubtitle));
        OnPropertyChanged(nameof(CardSubtitleTooltip));
        OnPropertyChanged(nameof(ShowQuickCardRoom));
    }

    /// <summary>该空调的控制参数（按设备规格解析），决定抽屉里模式/温度/风速的显示与下发。</summary>
    [property: JsonIgnore] [ObservableProperty] private AcControlSchema? _acSchema;

    partial void OnAcModeChanged(int value)
    {
        if (_acSchema == null) return;
        foreach (var o in _acSchema.Modes) o.IsSelected = o.Value == value;
    }

    partial void OnAcFanLevelChanged(int value)
    {
        if (_acSchema == null) return;
        foreach (var o in _acSchema.Fans) o.IsSelected = o.Value == value;
    }

    partial void OnAcSchemaChanged(AcControlSchema? value)
    {
        if (value == null) return;
        foreach (var o in value.Modes) o.IsSelected = o.Value == AcMode;
        foreach (var o in value.Fans) o.IsSelected = o.Value == AcFanLevel;
    }

    // ===== 风扇：档位 / 摆风 / 模式（siid/piid 由设备规格解析） =====

    /// <summary>该风扇的控制参数（按设备规格解析），决定抽屉里档位/摆风/模式的显示与下发。</summary>
    [property: JsonIgnore] [ObservableProperty] private FanControlSchema? _fanSchema;

    /// <summary>风扇档位当前值（枚举档或连续量程都落在这里）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _fanLevel;

    /// <summary>无级调速当前值（speed-level，1–100；0 表示该型号没有这条属性）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _fanSpeed;

    /// <summary>风扇模式当前值（0 表示该型号没有模式属性）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _fanMode;

    /// <summary>左右摆风是否开启。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _swingHOn;

    /// <summary>上下摆风是否开启。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _swingVOn;

    /// <summary>风扇自己的开关：风扇灯的风扇服务 on（不是整机电源那条时才有这个开关）。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _fanOn;

    partial void OnFanSchemaChanged(FanControlSchema? value)
    {
        OnPropertyChanged(nameof(HasFanPanel));
        OnPropertyChanged(nameof(ShowFanSchemaHint));
    }

    partial void OnFanLevelChanged(int value)
    {
        if (_fanSchema == null) return;
        foreach (var o in _fanSchema.Levels) o.IsSelected = o.Value == value;
    }

    partial void OnFanModeChanged(int value)
    {
        if (_fanSchema == null) return;
        foreach (var o in _fanSchema.Modes) o.IsSelected = o.Value == value;
    }

    // ===== 设备自带的独立照明（净烟机等轻服务里的 light on，不是整机电源） =====

    /// <summary>规格服务里的可写照明开关，详情页顶部单独出开关。</summary>
    [JsonIgnore] public ObservableCollection<AuxLightState> AuxLights { get; } = new();

    [JsonIgnore] public bool HasAuxLights => AuxLights.Count > 0;

    /// <summary>按规格解析设备自带的照明开关：只收 light / lamp 服务里的 on，排除整机电源本身。</summary>
    private void ApplyAuxLights(DeviceSpec spec)
    {
        AuxLights.Clear();
        // 灯本身、浴霸、风扇、晾衣架已有各自的照明 / 电源入口，不重复
        if (!IsLight && !IsBathHeater && !IsFan && !IsAirer && Channels.Count == 0)
        {
            foreach (var p in spec.Properties)
            {
                if (!p.Writable || !p.IsBool || !p.IsOn) continue;
                if (p.ServiceName is not ("light" or "lamp")) continue;
                if (HasPower && p.Siid == PowerSiid && p.Piid == PowerPiid) continue;
                AuxLights.Add(new AuxLightState
                {
                    Siid = p.Siid,
                    Piid = p.Piid,
                    Label = string.IsNullOrWhiteSpace(p.Desc) ? "照明" : p.Desc
                });
            }
        }
        OnPropertyChanged(nameof(HasAuxLights));
    }

    /// <summary>回填设备自带照明的开关状态。</summary>
    public void ApplyAuxLightStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        foreach (var light in AuxLights)
        {
            if (map.TryGetValue((TargetDid, light.Siid, light.Piid), out var v) && v is bool b && light.IsOn != b)
                light.IsOn = b;
        }
    }

    // ===== 晾衣架：升 / 停 / 降与设定高度（siid/piid 与取值由设备规格解析） =====

    /// <summary>该晾衣架的升降参数；不是晾衣架或规格里没有电机指令时为 null。</summary>
    [property: JsonIgnore] [ObservableProperty] private AirerControlSchema? _airerSchema;

    /// <summary>当前位置（0–100 百分比）；只报三档位置的型号不用。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _airerPosition;

    /// <summary>设定高度滑杆当前值（0–100），松手后提交 target-position。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _airerTarget;

    partial void OnAirerSchemaChanged(AirerControlSchema? value)
    {
        OnPropertyChanged(nameof(HasAirerPanel));
        OnPropertyChanged(nameof(CanSetAirerPosition));
        OnPropertyChanged(nameof(AirerPositionText));
    }

    partial void OnAirerPositionChanged(double value) => OnPropertyChanged(nameof(AirerPositionText));

    partial void OnAirerTargetChanged(double value) => OnPropertyChanged(nameof(AirerTargetText));

    /// <summary>详情页是否出晾衣架面板（规格里认到了电机指令才出）。</summary>
    [JsonIgnore] public bool HasAirerPanel => IsAirer && AirerSchema is { Valid: true };

    /// <summary>规格里带可写设定高度才给滑杆；只报三档位置的型号只有下面那三个键。</summary>
    [JsonIgnore] public bool CanSetAirerPosition => HasAirerPanel && AirerSchema is { HasTarget: true };

    /// <summary>当前高度读数；没有百分比回读的型号返回空串（那一行直接不显示）。</summary>
    [JsonIgnore] public string AirerPositionText =>
        AirerSchema is { HasPosition: true } ? $"{AirerPosition:0}%" : "";

    /// <summary>滑杆右侧的设定高度读数。</summary>
    [JsonIgnore] public string AirerTargetText => $"{AirerTarget:0}%";

    /// <summary>用一轮读取结果回填高度读数与设定高度。</summary>
    public void ApplyAirerStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (AirerSchema is not { } schema) return;
        if (schema.HasPosition &&
            map.TryGetValue((TargetDid, schema.PositionSiid, schema.PositionPiid), out var pos) && pos != null)
        {
            var value = Math.Clamp(ToDouble(pos), 0, 100);
            if (Math.Abs(AirerPosition - value) >= 1) AirerPosition = value;
        }
        if (schema.HasTarget &&
            map.TryGetValue((TargetDid, schema.TargetSiid, schema.TargetPiid), out var target) && target != null)
        {
            var value = Math.Clamp(ToDouble(target), schema.TargetMin, schema.TargetMax);
            if (Math.Abs(AirerTarget - value) >= 1) AirerTarget = value;
        }
    }

    // ===== 热水器：目标水温与洗浴模式（siid/piid 与量程由设备规格解析） =====

    /// <summary>该热水器的常用控制；不是热水器或规格里没有可用项时为 null。</summary>
    [property: JsonIgnore] [ObservableProperty] private WaterHeaterControlSchema? _waterHeaterSchema;

    /// <summary>目标水温（℃）。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _waterHeaterTargetTemp = 40;

    /// <summary>当前洗浴模式（枚举值，0 表示该型号没有模式属性）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _waterHeaterMode;

    partial void OnWaterHeaterSchemaChanged(WaterHeaterControlSchema? value)
    {
        OnPropertyChanged(nameof(HasWaterHeaterPanel));
        OnPropertyChanged(nameof(WaterHeaterTargetTempInput));
    }

    partial void OnWaterHeaterTargetTempChanged(double value) =>
        OnPropertyChanged(nameof(WaterHeaterTargetTempInput));

    partial void OnWaterHeaterModeChanged(int value)
    {
        if (_waterHeaterSchema == null) return;
        foreach (var o in _waterHeaterSchema.Modes) o.IsSelected = o.Value == value;
    }

    /// <summary>详情页是否出热水器面板。</summary>
    [JsonIgnore] public bool HasWaterHeaterPanel => IsWaterHeater && WaterHeaterSchema is { Valid: true };

    /// <summary>当前水温读数，没有回读时为「—」。</summary>
    [JsonIgnore] public string WaterTempText => WaterTempC is { } t ? $"{t:0.#}℃" : "—";

    /// <summary>有没有当前水温读数（没有就不显示「当前水温」那一行）。</summary>
    [JsonIgnore] public bool HasWaterTempReading => WaterTempC.HasValue;

    /// <summary>目标水温步进器写入点，由详情抽屉接到下发逻辑。</summary>
    [JsonIgnore] public Action<double>? WaterHeaterTargetTempSink { get; set; }

    /// <summary>步进器读到的当前目标水温；写回时转给 <see cref="WaterHeaterTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double WaterHeaterTargetTempInput
    {
        get => WaterHeaterTargetTemp;
        set => WaterHeaterTargetTempSink?.Invoke(value);
    }

    /// <summary>下发失败或设备回读后把界面拨回真实值。</summary>
    public void RefreshWaterHeaterTargetTempInput() => OnPropertyChanged(nameof(WaterHeaterTargetTempInput));

    /// <summary>用一轮读取结果回填目标水温、洗浴模式与当前水温。</summary>
    public void ApplyWaterHeaterStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (WaterHeaterSchema is not { } schema) return;
        if (schema.HasTargetTemp &&
            map.TryGetValue((TargetDid, schema.TempSiid, schema.TempPiid), out var tv) && tv != null)
        {
            var temp = ToDouble(tv);
            // 少数规格按 0.1℃ 上报（420 表示 42℃）：超出量程一个数量级才折回去，量程内的值原样用
            if (temp > schema.TempMax && temp / 10 >= schema.TempMin) temp /= 10;
            temp = Math.Clamp(temp, schema.TempMin, schema.TempMax);
            if (temp >= 1 && Math.Abs(WaterHeaterTargetTemp - temp) > 0.01) WaterHeaterTargetTemp = temp;
        }
        if (schema.HasModes &&
            map.TryGetValue((TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
            WaterHeaterMode = ToInt(mv);
    }

    // ===== 电暖器 / 暖风机：目标温度与模式（siid/piid 与量程由设备规格解析） =====

    /// <summary>该电暖器的常用控制；不是电暖器或规格里没有可用项时为 null。</summary>
    [property: JsonIgnore] [ObservableProperty] private HeaterControlSchema? _heaterSchema;

    /// <summary>目标温度（℃）。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _heaterTargetTemp = 22;

    /// <summary>当前模式值（枚举值，0 表示该型号没有模式属性）。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _heaterMode;

    partial void OnHeaterSchemaChanged(HeaterControlSchema? value)
    {
        OnPropertyChanged(nameof(HasHeaterPanel));
        OnPropertyChanged(nameof(HeaterTargetTempInput));
    }

    partial void OnHeaterTargetTempChanged(double value) =>
        OnPropertyChanged(nameof(HeaterTargetTempInput));

    partial void OnHeaterModeChanged(int value)
    {
        if (_heaterSchema == null) return;
        foreach (var o in _heaterSchema.Modes) o.IsSelected = o.Value == value;
    }

    /// <summary>详情页是否出电暖器面板。</summary>
    [JsonIgnore] public bool HasHeaterPanel => IsHeater && HeaterSchema is { Valid: true };

    /// <summary>目标温度步进器写入点，由详情抽屉接到下发逻辑。</summary>
    [JsonIgnore] public Action<double>? HeaterTargetTempSink { get; set; }

    /// <summary>步进器读到的当前目标温度；写回时转给 <see cref="HeaterTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double HeaterTargetTempInput
    {
        get => HeaterTargetTemp;
        set => HeaterTargetTempSink?.Invoke(value);
    }

    /// <summary>下发失败或设备回读后把界面拨回真实值。</summary>
    public void RefreshHeaterTargetTempInput() => OnPropertyChanged(nameof(HeaterTargetTempInput));

    /// <summary>用一轮读取结果回填目标温度与模式。</summary>
    public void ApplyHeaterStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (HeaterSchema is not { } schema) return;
        if (schema.HasTargetTemp &&
            map.TryGetValue((TargetDid, schema.TempSiid, schema.TempPiid), out var tv) && tv != null)
        {
            var temp = ToDouble(tv);
            // 少数规格按 0.1℃ 上报（265 表示 26.5℃）：超出量程一个数量级才折回去，量程内的值原样用
            if (temp > schema.TempMax && temp / 10 >= schema.TempMin) temp /= 10;
            temp = Math.Clamp(temp, schema.TempMin, schema.TempMax);
            if (temp >= 1 && Math.Abs(HeaterTargetTemp - temp) > 0.01) HeaterTargetTemp = temp;
        }
        if (schema.HasModes &&
            map.TryGetValue((TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
            HeaterMode = ToInt(mv);
    }

    // ===== 电饭煲 / 电热水壶：工作状态、读数与常用控制（siid/piid 与量程由设备规格解析） =====

    /// <summary>该设备的面板控制参数；规格里没有烹饪类服务或没有可用项时为 null。</summary>
    [property: JsonIgnore] [ObservableProperty] private CookingControlSchema? _cookingSchema;

    /// <summary>工作状态文案（取规格值表里的中文标签，如「烹饪中」「保温中」）。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _cookingStatusText = "";

    /// <summary>设备是否在干活（烹饪 / 预约 / 加热 / 保温 / 降温…）：状态圆点点亮。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _cookingIsActive;

    /// <summary>故障文案（无故障时为空）。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _cookingFaultText = "";

    [property: JsonIgnore] [ObservableProperty] private string _cookingTempText = "";

    [property: JsonIgnore] [ObservableProperty] private string _cookingLeftTimeText = "";

    /// <summary>当前（或已选定的）模式值；-1 表示型号没有模式枚举。</summary>
    [property: JsonIgnore] [ObservableProperty] private int _cookingMode = -1;

    [property: JsonIgnore] [ObservableProperty] private double _cookingTargetTemp = 100;

    [property: JsonIgnore] [ObservableProperty] private double _cookingKeepWarmTemp = 55;

    /// <summary>最近一次读到的 mode-id 字符串（部分水壶启动动作的入参）。</summary>
    [property: JsonIgnore] [ObservableProperty] private string _cookingModeId = "";

    /// <summary>设备上一次上报的模式值：只读模式（如不少电饭煲的 cook-mode）只在设备值真的变了时才回填，免得把用户刚点的待启动模式顶回去。</summary>
    [JsonIgnore] private int _cookingReportedMode = int.MinValue;

    partial void OnCookingSchemaChanged(CookingControlSchema? value)
    {
        OnPropertyChanged(nameof(HasCookingPanel));
        OnPropertyChanged(nameof(HasCookingStatusText));
        OnPropertyChanged(nameof(ShowCookingHeader));
    }

    partial void OnCookingStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasCookingStatusText));
        OnPropertyChanged(nameof(ShowCookingHeader));
        CookingIsActive = CookingStatusLooksActive(value);
    }

    partial void OnCookingFaultTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasCookingFault));
        OnPropertyChanged(nameof(ShowCookingHeader));
    }

    partial void OnCookingTempTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasCookingTemp));
        OnPropertyChanged(nameof(ShowCookingHeader));
    }

    partial void OnCookingLeftTimeTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasCookingLeftTime));
        OnPropertyChanged(nameof(ShowCookingHeader));
    }
    partial void OnCookingTargetTempChanged(double value) => OnPropertyChanged(nameof(CookingTargetTempInput));
    partial void OnCookingKeepWarmTempChanged(double value) => OnPropertyChanged(nameof(CookingKeepWarmTempInput));

    partial void OnCookingModeChanged(int value)
    {
        if (_cookingSchema == null) return;
        foreach (var o in _cookingSchema.Modes) o.IsSelected = o.Value == value;
    }

    /// <summary>详情页是否出电饭煲 / 电热水壶面板。</summary>
    [JsonIgnore] public bool HasCookingPanel => CookingSchema is { Valid: true };
    [JsonIgnore] public bool HasCookingStatusText => CookingSchema is { HasStatus: true } && CookingStatusText.Length > 0;
    [JsonIgnore] public bool HasCookingFault => CookingFaultText.Length > 0;
    [JsonIgnore] public bool HasCookingTemp => CookingTempText.Length > 0;
    [JsonIgnore] public bool HasCookingLeftTime => CookingLeftTimeText.Length > 0;
    [JsonIgnore] public bool ShowCookingHeader => HasCookingStatusText || HasCookingTemp || HasCookingLeftTime || HasCookingFault;

    /// <summary>目标温度 / 保温温度步进器写入点，由详情抽屉接到下发逻辑。</summary>
    [JsonIgnore] public Action<double>? CookingTargetTempSink { get; set; }
    [JsonIgnore] public Action<double>? CookingKeepWarmTempSink { get; set; }

    /// <summary>步进器读到的当前目标温度；写回时转给 <see cref="CookingTargetTempSink"/>。</summary>
    [JsonIgnore]
    public double CookingTargetTempInput
    {
        get => CookingTargetTemp;
        set => CookingTargetTempSink?.Invoke(value);
    }

    /// <summary>步进器读到的当前保温温度；写回时转给 <see cref="CookingKeepWarmTempSink"/>。</summary>
    [JsonIgnore]
    public double CookingKeepWarmTempInput
    {
        get => CookingKeepWarmTemp;
        set => CookingKeepWarmTempSink?.Invoke(value);
    }

    /// <summary>下发失败或设备回读后把界面拨回真实值。</summary>
    public void RefreshCookingTempInputs()
    {
        OnPropertyChanged(nameof(CookingTargetTempInput));
        OnPropertyChanged(nameof(CookingKeepWarmTempInput));
    }

    /// <summary>用一轮读取结果回填工作状态、温度、剩余时间、模式、温度与开关。</summary>
    public void ApplyCookingStates(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (CookingSchema is not { } schema) return;

        if (schema.HasStatus &&
            map.TryGetValue((TargetDid, schema.StatusSiid, schema.StatusPiid), out var sv) && sv != null)
        {
            var code = ToInt(sv);
            var label = schema.StatusOptions.FirstOrDefault(o => o.Value == code)?.Label ?? "";
            if (CookingStatusText != label) CookingStatusText = label;
        }

        if (schema.HasFault &&
            map.TryGetValue((TargetDid, schema.FaultSiid, schema.FaultPiid), out var fv) && fv != null)
        {
            var code = ToInt(fv);
            var text = "";
            if (code != 0)
            {
                var label = schema.FaultOptions.FirstOrDefault(o => o.Value == code)?.Label;
                text = string.IsNullOrWhiteSpace(label) ? $"故障（{code}）" : $"故障：{label}";
            }
            if (CookingFaultText != text) CookingFaultText = text;
        }

        if (schema.HasTemp &&
            map.TryGetValue((TargetDid, schema.TempSiid, schema.TempPiid), out var tv) && tv != null)
        {
            var temp = ToDouble(tv);
            // 个别型号按 0.1℃ 上报（485 表示 48.5℃）：明显超出温度上限才折算
            if (temp > 150 && temp / 10 >= -30 && temp / 10 <= 130) temp /= 10;
            var text = $"{temp:0.#}℃";
            if (CookingTempText != text) CookingTempText = text;
        }

        if (schema.HasLeftTime &&
            map.TryGetValue((TargetDid, schema.LeftTimeSiid, schema.LeftTimePiid), out var lv) && lv != null)
        {
            var text = FormatCookingLeftTime(schema.LeftTimeToMinutes(ToDouble(lv)));
            if (CookingLeftTimeText != text) CookingLeftTimeText = text;
        }

        if (schema.HasModes &&
            map.TryGetValue((TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
        {
            var mode = ToInt(mv);
            if (schema.ModeWritable)
            {
                if (CookingMode != mode) CookingMode = mode;
            }
            else if (mode != _cookingReportedMode)
            {
                // 只读模式：设备那边真的换了模式才跟，用户点选等待下发的模式不被打断
                _cookingReportedMode = mode;
                if (CookingMode != mode) CookingMode = mode;
            }
        }

        if (schema.ModeIdPiid > 0 &&
            map.TryGetValue((TargetDid, schema.ModeIdSiid, schema.ModeIdPiid), out var idv) && idv != null)
        {
            var id = idv.ToString() ?? "";
            if (CookingModeId != id) CookingModeId = id;
        }

        if (schema.HasTargetTemp &&
            map.TryGetValue((TargetDid, schema.TargetTempSiid, schema.TargetTempPiid), out var tt) && tt != null)
        {
            var temp = ToDouble(tt);
            if (temp > schema.TargetTempMax && temp / 10 >= schema.TargetTempMin) temp /= 10;
            temp = Math.Clamp(temp, schema.TargetTempMin, schema.TargetTempMax);
            if (temp >= 1 && Math.Abs(CookingTargetTemp - temp) > 0.01) CookingTargetTemp = temp;
        }

        if (schema.HasKeepWarmTemp &&
            map.TryGetValue((TargetDid, schema.KeepWarmTempSiid, schema.KeepWarmTempPiid), out var kt) && kt != null)
        {
            var temp = ToDouble(kt);
            if (temp > schema.KeepWarmTempMax && temp / 10 >= schema.KeepWarmTempMin) temp /= 10;
            temp = Math.Clamp(temp, schema.KeepWarmTempMin, schema.KeepWarmTempMax);
            if (temp >= 1 && Math.Abs(CookingKeepWarmTemp - temp) > 0.01) CookingKeepWarmTemp = temp;
        }

        foreach (var t in schema.Toggles)
        {
            if (!map.TryGetValue((TargetDid, t.Siid, t.Piid), out var ov) || ov == null) continue;
            var on = ov is true || (ov is not bool && ToInt(ov) != 0);
            if (t.IsOn != on) t.IsOn = on;
        }
    }

    /// <summary>剩余时间读数：按分钟折算成「剩余 X 分钟 / X 小时 Y 分钟」，没有剩余时为空。</summary>
    private static string FormatCookingLeftTime(double minutes)
    {
        if (double.IsNaN(minutes) || minutes <= 0) return "";
        if (minutes < 1) return "剩余不到 1 分钟";
        var total = (int)Math.Round(minutes);
        if (total >= 60)
        {
            var h = total / 60;
            var m = total % 60;
            return m > 0 ? $"剩余 {h} 小时 {m} 分钟" : $"剩余 {h} 小时";
        }
        return $"剩余 {total} 分钟";
    }

    /// <summary>工作状态是不是「正在工作」：待机 / 完成 / 故障不算，烹饪 / 预约 / 加热 / 保温 / 降温算。</summary>
    private static bool CookingStatusLooksActive(string label)
    {
        if (label.Length == 0) return false;
        if (label.Contains("故障") || label.Contains("错误") || label.Contains("异常")) return false;
        if (label.Contains("待机") || label.Contains("完成") || label.Contains("关机") ||
            label.Contains("关闭") || label.Contains("空闲") || label.Contains("idle", StringComparison.OrdinalIgnoreCase))
            return false;
        return label.Contains("烹饪") || label.Contains("预约") || label.Contains("加热") ||
               label.Contains("烧水") || label.Contains("沸腾") || label.Contains("保温") ||
               label.Contains("定温") || label.Contains("工作") || label.Contains("除氯") ||
               label.Contains("降温") || label.Contains("冷却") || label.Contains("速冷") ||
               label.Contains("风冷") || label.Contains("升压") || label.Contains("保压") ||
               label.Contains("升级");
    }

    // ===== 灯：亮度 / 色温（siid-piid 与值域由设备规格解析） =====

    /// <summary>该灯的控制参数（按设备规格解析）：决定滑杆量程与实际下发的 siid/piid。</summary>
    [property: JsonIgnore] [ObservableProperty] private LightControlSchema? _lightSchema;

    /// <summary>最近一次读到的预设 mode（读不到为 null）；拖色温前据此决定要不要拨回可调档。</summary>
    [JsonIgnore] public int? LightMode { get; set; }

    /// <summary>色温兜底上下限。自定义量程允许超出设备规格——不少型号实际能力比规格标注更宽，
    /// 硬卡在规格上反而调不到真机的端点；超出真机能力的值云端会拒收，界面回读后自己退回。</summary>
    public const int ColorTempFloor = 1000;
    public const int ColorTempCeiling = 10000;

    /// <summary>用户给这盏灯自定义的色温区间（null = 跟设备规格）；存 app.json，按 did 记。</summary>
    private int? _ctMinOverride;
    private int? _ctMaxOverride;

    /// <summary>设备规格里这盏灯自己的色温量程（不含用户自定义）。</summary>
    [JsonIgnore] public double SpecColorTempMin => LightSchema is { HasColorTemp: true } s ? s.CtMin : 2700;

    /// <summary>设备规格里这盏灯自己的色温上限（不含用户自定义）。</summary>
    [JsonIgnore] public double SpecColorTempMax => LightSchema is { HasColorTemp: true } s ? s.CtMax : 6500;

    /// <summary>色温滑杆左端：用户自定义过就用自己的，否则跟设备规格。规格没解析出来时按多数灯的 2700K。</summary>
    [JsonIgnore] public double ColorTempMin => _ctMinOverride ?? SpecColorTempMin;

    /// <summary>色温滑杆右端：用户自定义过就用自己的，否则跟设备规格。</summary>
    [JsonIgnore] public double ColorTempMax => _ctMaxOverride ?? SpecColorTempMax;

    /// <summary>色温步进（多数型号 1K）。</summary>
    [JsonIgnore] public double ColorTempStep => LightSchema is { HasColorTemp: true } s ? s.CtStep : 1;

    /// <summary>亮度滑杆左端。</summary>
    [JsonIgnore] public double BrightnessMin => LightSchema is { HasBrightness: true } s ? s.BrightMin : 1;

    /// <summary>亮度滑杆右端。</summary>
    [JsonIgnore] public double BrightnessMax => LightSchema is { HasBrightness: true } s ? s.BrightMax : 100;

    /// <summary>
    /// 这台灯能不能调色温。规格解析过、但 light 服务里没有 color-temperature（只有彩光的灯）时为 false，
    /// 抽屉里就不出这张卡，免得滑杆拖了没反应。规格没拿到时按老样子显示。
    /// </summary>
    [JsonIgnore] public bool HasColorTemp => LightSchema?.HasColorTemp ?? true;

    /// <summary>灯光面板里有没有模式 / 光效这类枚举卡。</summary>
    [JsonIgnore] public bool HasLightChoices => LightSchema is { HasChoices: true };

    /// <summary>把轮询 / 首读到的值铺回模式、光效的选中态；没读到（或值不在表里）就保持原样。</summary>
    public void ApplyLightChoiceValues(Dictionary<(string Did, int Siid, int Piid), object?> map)
    {
        if (LightSchema is not { HasChoices: true } schema) return;
        foreach (var group in schema.Choices)
        {
            if (!map.TryGetValue((TargetDid, group.Siid, group.Piid), out var raw) || raw is null) continue;
            var value = ChoiceInt(raw);
            SelectLightChoice(group, value);
            if (schema.ModePiid > 0 && group.Siid == schema.ModeSiid && group.Piid == schema.ModePiid)
                LightMode = value;
        }
    }

    /// <summary>按 siid / piid 回填一档（色温拨回预设时用）。</summary>
    public void ApplyLightChoiceValue(int siid, int piid, int value)
    {
        if (LightSchema is not { HasChoices: true } schema) return;
        foreach (var group in schema.Choices)
            if (group.Siid == siid && group.Piid == piid)
            {
                SelectLightChoice(group, value);
                return;
            }
    }

    /// <summary>把某组选项切到指定值；值不在值表里时不动，避免云端返回过渡态把按钮全灭掉。</summary>
    public void SelectLightChoice(LightChoiceGroup group, int value)
    {
        var matched = group.Options.Any(option => option.Value == value);
        if (!matched) return;
        foreach (var option in group.Options)
            option.IsSelected = option.Value == value;
    }

    private static int ChoiceInt(object value) => value switch
    {
        int i => i,
        long l => (int)l,
        double d => (int)Math.Round(d),
        float f => (int)Math.Round(f),
        string s when int.TryParse(s, out var i) => i,
        _ => int.MinValue
    };

    /// <summary>抽屉里那行量程说明，如「范围 3000K – 6500K」。</summary>
    [JsonIgnore] public string ColorTempRangeText => $"范围 {ColorTempMin:0}K – {ColorTempMax:0}K";

    /// <summary>这盏灯硬件支持的上下限（设备规格标注），编辑时只作参考：可以照着收窄，也可以放宽去试真机的实际能力。</summary>
    [JsonIgnore] public string SpecColorTempRangeText => LightSchema is { HasColorTemp: true }
        ? $"规格标注 {SpecColorTempMin:0}–{SpecColorTempMax:0}K，可手动放宽或收窄"
        : "未读到设备规格，先按通用 2700–6500K 起调，可手动放宽或收窄";

    /// <summary>这盏灯是否设过自定义区间（行尾按钮据此显示「自定义 / 重置」）。</summary>
    [JsonIgnore] public bool HasCustomColorTempRange => _ctMinOverride.HasValue || _ctMaxOverride.HasValue;

    /// <summary>色温量程编辑区是否展开。</summary>
    [property: JsonIgnore] [ObservableProperty] private bool _isEditingLightRange;

    /// <summary>自定义量程时最小与最大之间至少留的行程（K），否则滑杆只剩一个点。</summary>
    public const int LightRangeGap = 100;

    /// <summary>编辑中的最小 / 最大色温（点「保存」才写进配置并生效）。</summary>
    [property: JsonIgnore] [ObservableProperty] private double _lightRangeEditMin;
    [property: JsonIgnore] [ObservableProperty] private double _lightRangeEditMax;

    /// <summary>编辑态最小值的上界：给最大值留出至少 <see cref="LightRangeGap"/> 的行程。</summary>
    [JsonIgnore] public double LightRangeMinUpper =>
        Math.Max(ColorTempFloor, Math.Min(ColorTempCeiling, LightRangeEditMax - LightRangeGap));

    /// <summary>编辑态最大值的下界：压在最小值上方至少 <see cref="LightRangeGap"/>。</summary>
    [JsonIgnore] public double LightRangeMaxLower =>
        Math.Max(ColorTempFloor, Math.Min(ColorTempCeiling, LightRangeEditMin + LightRangeGap));

    partial void OnLightRangeEditMinChanged(double value) =>
        OnPropertyChanged(nameof(LightRangeMaxLower));

    partial void OnLightRangeEditMaxChanged(double value) =>
        OnPropertyChanged(nameof(LightRangeMinUpper));

    partial void OnIsEditingLightRangeChanged(bool value) =>
        OnPropertyChanged(nameof(LightRangeToggleText));

    /// <summary>量程行尾按钮文字：没设过「自定义」，设过「调整」，展开中「收起」。</summary>
    [JsonIgnore] public string LightRangeToggleText =>
        IsEditingLightRange ? "收起" : HasCustomColorTempRange ? "调整" : "自定义";

    /// <summary>规格重建后让界面重新读量程与显隐。</summary>
    partial void OnLightSchemaChanged(LightControlSchema? value)
    {
        OnPropertyChanged(nameof(ShowLightPanel));
        OnPropertyChanged(nameof(HasColorTemp));
        OnPropertyChanged(nameof(HasLightChoices));
        OnPropertyChanged(nameof(SpecColorTempMin));
        OnPropertyChanged(nameof(SpecColorTempMax));
        OnPropertyChanged(nameof(ColorTempMin));
        OnPropertyChanged(nameof(ColorTempMax));
        OnPropertyChanged(nameof(ColorTempStep));
        OnPropertyChanged(nameof(BrightnessMin));
        OnPropertyChanged(nameof(BrightnessMax));
        OnPropertyChanged(nameof(ColorTempRangeText));
        OnPropertyChanged(nameof(SpecColorTempRangeText));
        // 量程换了以后，原来的自定义区间要按新规格重新夹一遍（换型号/规格晚到时尤其重要）
        if (_ctMinOverride.HasValue || _ctMaxOverride.HasValue)
            ApplyLightRangeOverride(_ctMinOverride, _ctMaxOverride);
    }

    /// <summary>
    /// 套用用户自定义的色温区间（null 表示回到设备规格量程）。
    /// 只夹在兜底量程（1000–10000K）里，不按设备规格硬卡：不少型号真机能力比规格标注更宽，
    /// 规格写 3000–6500 的灯实际常常能到 7000K 乃至更低；能不能落色交给设备自己回话。
    /// 本地色温若落在新区间外也一并夹回来，界面不会停在拖不动的位置。
    /// </summary>
    public void ApplyLightRangeOverride(int? min, int? max)
    {
        var newMin = min is { } m ? Math.Clamp(m, ColorTempFloor, ColorTempCeiling) : (int?)null;
        var newMax = max is { } x ? Math.Clamp(x, ColorTempFloor, ColorTempCeiling) : (int?)null;
        // 区间小于 1K 就没行程了，这种配置当没设
        if (newMin is { } a && newMax is { } b && b - a < 1) newMin = newMax = null;

        if (newMin == _ctMinOverride && newMax == _ctMaxOverride) return;

        _ctMinOverride = newMin;
        _ctMaxOverride = newMax;
        OnPropertyChanged(nameof(ColorTempMin));
        OnPropertyChanged(nameof(ColorTempMax));
        OnPropertyChanged(nameof(ColorTempRangeText));
        OnPropertyChanged(nameof(HasCustomColorTempRange));
        OnPropertyChanged(nameof(LightRangeToggleText));

        var rangeMin = (int)Math.Round(ColorTempMin);
        var rangeMax = (int)Math.Round(ColorTempMax);
        if (ColorTemp < rangeMin) ColorTemp = rangeMin;
        else if (ColorTemp > rangeMax) ColorTemp = rangeMax;
    }

    /// <summary>
    /// 按规格解析灯光能力：亮度、色温的可写属性与值域，以及「可调色温」对应的预设 mode。
    /// 只认 light 服务里的属性；灯大类下找不到时退回同名属性（第三方型号偶尔把服务名写得不一样）。
    /// </summary>
    private void ApplyLight(DeviceSpec spec)
    {
        SpecPropertyDef? Pick(string name)
        {
            var inLight = spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == name &&
                                                              (p.ServiceName is "light" or "lamp" ||
                                                               (IsBathHeater && BathHeaterSchema.IsLightService(p.ServiceName))));
            if (inLight != null) return inLight;
            return IsLight ? spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == name) : null;
        }

        var bright = Pick("brightness");
        var ct = Pick("color-temperature");
        var mode = spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == "mode" &&
                                                       (p.ServiceName is "light" or "lamp" ||
                                                        (IsBathHeater && BathHeaterSchema.IsLightService(p.ServiceName))));
        if (bright == null && ct == null && mode == null)
        {
            LightSchema = null;
            return;
        }

        var schema = new LightControlSchema();
        if (bright != null)
        {
            schema.HasBrightness = true;
            schema.BrightSiid = bright.Siid;
            schema.BrightPiid = bright.Piid;
            if (bright.HasRange)
            {
                schema.BrightMin = bright.Min;
                schema.BrightMax = bright.Max;
                schema.BrightStep = bright.Step <= 0 ? 1 : bright.Step;
            }
        }
        if (ct != null)
        {
            schema.HasColorTemp = true;
            schema.CtSiid = ct.Siid;
            schema.CtPiid = ct.Piid;
            if (ct.HasRange)
            {
                schema.HasColorTempRange = true;
                schema.CtMin = ct.Min;
                schema.CtMax = ct.Max;
                schema.CtStep = ct.Step <= 0 ? 1 : ct.Step;
            }
        }
        if (mode != null)
        {
            schema.ModeSiid = mode.Siid;
            schema.ModePiid = mode.Piid;
            // 预设场景（阅读/影院/温馨…）会把色温锁死在固定值，写 color-temperature 不生效。
            // 枚举里代表「不套预设、色温可调」的那一档按名字认：色温模式 / 空场景 / 无模式 / 正常模式。
            foreach (var o in mode.Options)
            {
                var label = o.Label;
                if (label.Contains("色温", StringComparison.Ordinal) ||
                    label.Contains("空场景", StringComparison.Ordinal) ||
                    label.Contains("无模式", StringComparison.Ordinal) ||
                    label.Contains("正常", StringComparison.Ordinal) ||
                    label.Contains("Color Temperature", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("None", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Normal", StringComparison.OrdinalIgnoreCase))
                {
                    schema.ResetModeValue = o.Value;
                    break;
                }
            }
        }

        // 灯具面板直接铺「模式 / 光效」：light 服务里所有带值表的可写枚举项都收进来。
        // 以前 mode 只躺在高级设置的下拉里，用户看不到这盏灯到底有哪几档。
        foreach (var p in spec.Properties
                     .Where(p => p.Writable && p.IsNumeric && p.Options.Count >= 2 &&
                                 (p.ServiceName is "light" or "lamp" ||
                                  (IsBathHeater && BathHeaterSchema.IsLightService(p.ServiceName))))
                     .GroupBy(p => (p.Siid, p.Piid))
                     .Select(g => g.First()))
        {
            // 亮度和色温已经各有滑杆，不再当枚举铺一遍；浴霸照明的模式已由顶部功能键覆盖
            if (p.Name is "brightness" or "color-temperature" or "on") continue;
            if (IsBathHeater && BathHeaterSchema.IsLightService(p.ServiceName) && p.Name == "mode") continue;

            var title = p.Name == "mode"
                ? "模式"
                : string.IsNullOrWhiteSpace(p.Desc) ? p.Name : p.Desc;
            var group = new LightChoiceGroup { Siid = p.Siid, Piid = p.Piid, Title = title };
            foreach (var o in p.Options)
            {
                if (string.IsNullOrWhiteSpace(o.Label)) continue;
                var option = new LightChoiceOption
                {
                    Value = o.Value,
                    Label = o.Label,
                    Group = group
                };
                // 选中态是逐项布尔，下拉要的是「当前那一项」：任一项变了就通知组重算显示值
                option.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(LightChoiceOption.IsSelected)) group.RaiseSelectionChanged();
                };
                group.Options.Add(option);
                group.PickerOptions.Add(new OptionItem { Value = option, Label = option.Label });
            }
            if (group.Options.Count >= 2) schema.Choices.Add(group);
        }

        LightSchema = schema.Valid ? schema : null;
        if (schema.Valid)
        {
            // 量程变了以后，本地缓存的旧值可能落在区间外（比如 2700 落到 3000–6500 的灯上），先夹回区间
            ClampLightValues(schema);
        }
    }

    /// <summary>把本地亮度/色温夹进量程（含用户自定义的色温区间），避免滑杆一开始就停在区间外、拖到端点不产生变化。</summary>
    private void ClampLightValues(LightControlSchema schema)
    {
        if (schema.HasColorTemp)
        {
            var ct = Math.Clamp(ColorTemp, (int)Math.Round(ColorTempMin), (int)Math.Round(ColorTempMax));
            if (ct != ColorTemp) ColorTemp = ct;
        }
        if (schema.HasBrightness)
        {
            var b = Math.Clamp(Brightness, (int)Math.Round(BrightnessMin), (int)Math.Round(BrightnessMax));
            if (b != Brightness) Brightness = b;
        }
    }

    /// <summary>
    /// 按规格解析窗帘 / 开窗器的电机指令与当前位置布局。
    /// 各型号 iid 不统一：平头熊 crus6 是 2/1 与 2/3，米家 1S 一类把 motor-control 放在 2/2、
    /// 当前位置放在 2/6；写死旧布局会把指令发到只读的 fault 属性上，云端拒收。
    /// 开窗器（领普 WD2）的电机服务叫 window-opener，属性名与窗帘同款，走同一套解析。
    ///
    /// 多电机窗帘按米家标准解析：左右分控 / 布帘纱帘是「总控 + 两个分控」三个 curtain 服务，
    /// 前后双排也是同样写法，靠服务描述区分左右 / 前后 / 布纱。有总控时整体按键发总控，
    /// 每条分控再单独一条位置与三键；没有总控的两条分控也能各自控制。
    /// </summary>
    private void ApplyCurtain(DeviceSpec spec)
    {
        CurtainChannels.Clear();
        if (!IsCurtainLike)
        {
            CurtainSchema = null;
            return;
        }

        // 电机服务的短名各厂商写法不一：标准机型就叫 curtain，
        // 前后双排 / 左右分控还会把方向写进服务名（rear-curtain / front-curtain / left-curtain），
        // 只认 "curtain" 会把分控那一路漏掉，整台设备就只剩一片帘、怎么点都动同一排。
        static bool IsMotorService(string name) =>
            name.Equals("window-opener", StringComparison.Ordinal) ||
            name.Contains("curtain", StringComparison.Ordinal);

        var motorProps = spec.Properties
            .Where(p => p.Writable && p.Name == "motor-control" && IsMotorService(p.ServiceName))
            .ToList();
        if (motorProps.Count == 0)
            motorProps = spec.Properties.Where(p => p.Writable && p.Name == "motor-control").ToList();
        if (motorProps.Count == 0)
        {
            // 规格里没有电机指令就不猜，保持旧版默认布局
            CurtainSchema = null;
            return;
        }

        // 一个电机一条：标准多电机是不同 siid 各一条 motor-control；个别厂商把两个电机
        // 塞进同一个服务时，按属性名里的 left / right 再分。
        var seeds = new List<(SpecPropertyDef Motor, CurtainChannelKind Kind)>();
        var seen = new HashSet<(int Siid, string Key)>();
        foreach (var p in motorProps)
        {
            var kind = CurtainControlSchema.Classify($"{p.ServiceLabel} {p.ServiceDesc} {p.ServiceName} {p.Name}");
            var key = kind == CurtainChannelKind.None ? $"{p.Siid}.{p.Piid}" : kind.ToString();
            if (seen.Add((p.Siid, key))) seeds.Add((p, kind));
        }
        if (seeds.Count == 0)
        {
            CurtainSchema = null;
            return;
        }

        // 单机不套方向名（窗帘就是窗帘）；多机里没有方向描述的那条是总控（标准写法），
        // 其余两条按左右 / 前后 / 布纱分。
        if (seeds.Count == 1) seeds[0] = (seeds[0].Motor, CurtainChannelKind.None);

        // 两个服务、其中一片带方向、另一片没方向（novo.curtain.e65 是 curtain + rear-curtain）：
        // 没方向的那片不是总控，而是同一对里的另一半——没有方向名的两服务写法里不存在「总控」。
        // 按对子补齐（后→前、右→左、纱→布），两条各自一条分控，点哪片只动哪片。
        if (seeds.Count == 2 && !seeds.Any(s => s.Kind == CurtainChannelKind.Main))
        {
            var directedIndex = seeds.FindIndex(s => s.Kind != CurtainChannelKind.None);
            var genericIndex = seeds.FindIndex(s => s.Kind == CurtainChannelKind.None);
            if (directedIndex >= 0 && genericIndex >= 0)
            {
                var paired = seeds[directedIndex].Kind switch
                {
                    CurtainChannelKind.Rear => CurtainChannelKind.Front,
                    CurtainChannelKind.Front => CurtainChannelKind.Rear,
                    CurtainChannelKind.Right => CurtainChannelKind.Left,
                    CurtainChannelKind.Left => CurtainChannelKind.Right,
                    CurtainChannelKind.Lace => CurtainChannelKind.Drape,
                    CurtainChannelKind.Drape => CurtainChannelKind.Lace,
                    _ => CurtainChannelKind.None
                };
                if (paired != CurtainChannelKind.None)
                    seeds[genericIndex] = (seeds[genericIndex].Motor, paired);
            }
        }

        var primaryIndex = -1;
        if (seeds.Count == 1) primaryIndex = 0;
        else
        {
            primaryIndex = seeds.FindIndex(s => s.Kind == CurtainChannelKind.Main);
            if (primaryIndex < 0)
            {
                var generic = seeds.FindIndex(s => s.Kind == CurtainChannelKind.None);
                if (generic >= 0 && seeds.Any(s => s.Kind != CurtainChannelKind.None))
                    primaryIndex = generic;
            }
        }

        var schema = new CurtainControlSchema { HasMotor = true };

        for (var i = 0; i < seeds.Count; i++)
        {
            var (motor, kind) = seeds[i];
            var isPrimary = i == primaryIndex;
            // 单机 / 总控用「窗帘」，分控按方向名，认不出方向的第二条叫「第N帘」
            var label = seeds.Count == 1
                ? "窗帘"
                : isPrimary ? "总控" : CurtainControlSchema.LabelOf(kind, i);
            var key = seeds.Count == 1
                ? "main"
                : isPrimary ? "main" : CurtainControlSchema.KeyOf(kind, i);

            ParseMotorValues(motor, out var open, out var close, out var pause);

            var position = FindCurtainPosition(spec, motor.Siid, kind, writable: false);
            var target = FindCurtainPosition(spec, motor.Siid, kind, writable: true);

            var channel = new CurtainChannel
            {
                Key = key,
                Label = label,
                Kind = kind,
                Siid = motor.Siid,
                IsPrimary = isPrimary,
                Owner = this,
                MotorSiid = motor.Siid,
                MotorPiid = motor.Piid,
                OpenValue = open,
                CloseValue = close,
                PauseValue = pause,
                HasMotor = true,
                PositionSiid = position?.Siid ?? 0,
                PositionPiid = position?.Piid ?? 0,
                HasPosition = position != null,
                TargetSiid = target?.Siid ?? 0,
                TargetPiid = target?.Piid ?? 0,
                HasTarget = target != null,
                TargetMin = target is { HasRange: true } ? target.Min : 0,
                TargetMax = target is { HasRange: true } ? target.Max : 100,
            };
            schema.Channels.Add(channel);
            CurtainChannels.Add(channel);

            if (isPrimary)
            {
                schema.MotorSiid = channel.MotorSiid;
                schema.MotorPiid = channel.MotorPiid;
                schema.OpenValue = channel.OpenValue;
                schema.CloseValue = channel.CloseValue;
                schema.PauseValue = channel.PauseValue;
                schema.HasPosition = channel.HasPosition;
                schema.PositionSiid = channel.PositionSiid;
                schema.PositionPiid = channel.PositionPiid;
                schema.HasTarget = channel.HasTarget;
                schema.TargetSiid = channel.TargetSiid;
                schema.TargetPiid = channel.TargetPiid;
                schema.TargetMin = channel.TargetMin;
                schema.TargetMax = channel.TargetMax;
            }
        }

        // 单机开窗器：主服务只给开 / 停 / 关，设定位置藏在每扇窗自己的参数服务里
        // （易慧家系统窗是 param-set-a / param-set-b 里的 target-position-a / -b）。
        // 不补这一步，详情里就只剩三枚按键、拖不了开度。
        if (seeds.Count == 1 && IsWindowOpener && !schema.HasTarget)
            ApplyWindowOpenerPositionFallback(spec, motorSiid: seeds[0].Motor.Siid, schema);

        // 没有总控的两条分控：整体位置先用第一条打底，之后按两条的平均值聚合。
        // 总控的字段已经落在 schema 的电机 / 位置上，单机与旧逻辑完全不变。
        if (primaryIndex < 0 && schema.Channels.Count > 0)
        {
            var first = schema.Channels[0];
            schema.MotorSiid = first.MotorSiid;
            schema.MotorPiid = first.MotorPiid;
            schema.OpenValue = first.OpenValue;
            schema.CloseValue = first.CloseValue;
            schema.PauseValue = first.PauseValue;
            schema.HasPosition = schema.Channels.All(c => c.HasPosition);
            schema.PositionSiid = first.PositionSiid;
            schema.PositionPiid = first.PositionPiid;
            schema.HasTarget = schema.Channels.All(c => c.HasTarget);
            schema.TargetSiid = first.TargetSiid;
            schema.TargetPiid = first.TargetPiid;
        }

        CurtainSchema = schema;
    }

    /// <summary>
    /// 开窗器的位置兜底：window-opener 服务里只有 motor-control，current-position / target-position
    /// 按扇写在各自的参数服务里（易慧家：8 服务 x 12 = 设定位置 a、9 服务 x 12 = 设定位置 b）。
    /// 只认同一份规格里带 0–100 量程的 *-target-position / *-current-position，找不到就维持三键面板，
    /// 绝不猜一个 piid 去写——写错属性云端直接拒收，界面看起来就是「拖了没反应」。
    /// </summary>
    private static void ApplyWindowOpenerPositionFallback(DeviceSpec spec, int motorSiid,
        CurtainControlSchema schema)
    {
        static bool InPercentRange(SpecPropertyDef p) =>
            p.IsNumeric && p.HasRange && p.Min >= 0 && p.Max > 0 && p.Max <= 100;

        var targets = spec.Properties
            .Where(p => p.Siid != motorSiid && p.Readable && p.Writable && InPercentRange(p) &&
                        (p.Name == "target-position" ||
                         p.Name.StartsWith("target-position-", StringComparison.Ordinal) ||
                         p.Name.EndsWith("-target-position", StringComparison.Ordinal)))
            .OrderBy(p => p.Siid).ThenBy(p => p.Piid)
            .ToList();
        if (targets.Count == 0) return;

        // 每扇窗的当前位置跟它的设定位置在同一个服务里
        var positions = new List<SpecPropertyDef>();
        foreach (var t in targets)
        {
            var pos = spec.Properties.FirstOrDefault(p => p.Siid == t.Siid && p.Readable &&
                                                          InPercentRange(p) &&
                                                          (p.Name == "current-position" ||
                                                           p.Name.StartsWith("current-position-", StringComparison.Ordinal) ||
                                                           p.Name.EndsWith("-current-position", StringComparison.Ordinal)));
            if (pos != null) positions.Add(pos);
        }

        var first = targets[0];
        schema.HasTarget = true;
        schema.TargetSiid = first.Siid;
        schema.TargetPiid = first.Piid;
        schema.TargetMin = first.Min;
        schema.TargetMax = first.Max;
        foreach (var t in targets.Skip(1))
            schema.ExtraTargets.Add(new CurtainPositionRef
            {
                Siid = t.Siid, Piid = t.Piid, Min = t.Min, Max = t.Max
            });

        if (!schema.HasPosition && positions.Count > 0)
        {
            schema.HasPosition = true;
            schema.PositionSiid = positions[0].Siid;
            schema.PositionPiid = positions[0].Piid;
            foreach (var p in positions.Skip(1))
                schema.ExtraPositions.Add(new CurtainPositionRef { Siid = p.Siid, Piid = p.Piid });
        }
    }

    /// <summary>
    /// 找某个电机服务的位置属性：先按方向名认（left-position / right-position 这类同服务双电机），
    /// 再退回标准的 current-position / target-position。<paramref name="writable"/> 为 true 找可写的设定位置。
    /// </summary>
    private static SpecPropertyDef? FindCurtainPosition(DeviceSpec spec, int siid, CurtainChannelKind kind,
        bool writable)
    {
        var props = spec.Properties.Where(p => p.Siid == siid && p.Readable &&
                                               (writable ? p.Writable : true));
        var names = writable ? new[] { "target-position" } : new[] { "current-position", "target-position" };

        if (kind != CurtainChannelKind.None)
        {
            var dir = kind switch
            {
                CurtainChannelKind.Left => "left",
                CurtainChannelKind.Right => "right",
                CurtainChannelKind.Front => "front",
                CurtainChannelKind.Rear => "rear",
                CurtainChannelKind.Drape => "drape",
                CurtainChannelKind.Lace => "lace",
                _ => ""
            };
            if (dir.Length > 0)
            {
                var named = props.FirstOrDefault(p => p.Name.Contains(dir, StringComparison.Ordinal) &&
                                                      names.Contains(p.Name, StringComparer.Ordinal));
                if (named != null) return named;
            }
        }

        foreach (var name in names)
            if (props.FirstOrDefault(p => p.Name == name) is { } found)
                return found;
        return null;
    }

    /// <summary>
    /// 开 / 关 / 停的取值各型号也可能不同（常见 0/1/2，也有 1/2/3），按规格枚举认。
    /// 开窗器的枚举写「0 暂停 / 1 开窗 / 2 关窗 / 3 开窗、关窗、停」，一个值兼做正反转的不能当单一方向认。
    /// </summary>
    private static void ParseMotorValues(SpecPropertyDef motor, out int open, out int close, out int pause)
    {
        open = 1;
        close = 2;
        pause = 0;
        foreach (var option in motor.Options)
        {
            var text = $"{option.RawLabel} {option.Label}".ToLowerInvariant();
            var isPause = text.Contains("pause") || text.Contains("暂停") || text.Contains("停止") || text.Contains("stop");
            var isOpen = text.Contains("open") || text.Contains("打开") || text.Contains("拉开") || text.Contains("开窗");
            var isClose = text.Contains("close") || text.Contains("关闭") || text.Contains("拉上") || text.Contains("关窗");
            if (isPause)
            {
                pause = option.Value;
                continue;
            }
            if (isOpen && isClose) continue;
            if (isOpen) open = option.Value;
            else if (isClose) close = option.Value;
        }
    }

    /// <summary>
    /// 图标 key：优先 spec_type 里的设备大类；没有 spec_type 时才退回 model 前缀猜，
    /// 有大类但不认识的直接归到通用图标，免得 model 里带 "switch" 的传感器被当成可开关设备。
    /// </summary>
    [JsonIgnore]
    public string IconKey
    {
        get
        {
            switch (Category)
            {
                case "light": return "light";
                case "switch":
                case "multi-switch":
                case "switch-button":
                case "scene-switch":
                    // 第三方常把计量插座报成 switch 大类（型号仍是 xxx.plug.xxx）：
                    // 按型号认回插座，否则卡片不给功率读数，设置里还会被「隐藏开关」一起藏掉
                    return LooksLikePlugModel ? "socket" : "switch";
                case "outlet":
                case "smart-outlet": return "socket";
                case "curtain": return "curtain";
                case "window-opener": return "window";
                case "air-conditioner": return "ac";
                case "bath-heater": return "light"; // 浴霸的整机开关主要控照明，按灯归类与统计
                case "fan": return "fan";
                case "camera": return "camera";
                case "washer": return "washer";
                case "dryer": return "dryer";
                case "oven": return "oven";
                case "": break;
                default: return "device";
            }
            var m = Model.ToLowerInvariant();
            if (m.Contains("light") || m.Contains("lamp") || m.Contains("bulb")) return "light";
            if (LooksLikePlugModel) return "socket";
            // 通断器没有大类时也按插座图标显示（它就是一个开关模块）
            if (m.Contains("relay")) return "socket";
            if (m.Contains("switch")) return "switch";
            if (m.Contains("curtain")) return "curtain";
            if (m.Contains(".wopener.") || m.Contains("window-opener")) return "window";
            if (m.Contains("airc") || m.Contains("air-conditioner")) return "ac";
            return "device";
        }
    }

    /// <summary>
    /// 型号是不是插座：spec_type 缺失、或被第三方厂商报成 switch 时，只能靠型号段里的 plug / socket
    /// 认回插座。只认这两个词，通断器的 relay 仍按开关处理。
    /// </summary>
    [JsonIgnore]
    private bool LooksLikePlugModel
    {
        get
        {
            var m = Model.ToLowerInvariant();
            return m.Contains("plug") || m.Contains("socket");
        }
    }

    /// <summary>
    /// 轮询/刷新拿到的新对象把字段刷到现有实例上，**保留实例本身**。
    /// 这样设备卡片的绑定、文本布局、图标与规格状态都不需要重建——
    /// 重建会让 Skia 每次重新排版文本并新分配字体对象（Avalonia 字体缓存命中问题，只增不减），
    /// 每轮刷新都整批重建的话，常驻内存会随刷新次数一直涨。
    /// </summary>
    public void UpdateFrom(MijiaDevice other)
    {
        // 云端原名单独记一份：本机改名后下次刷新仍能恢复默认、也能在断网时回填
        if (!string.IsNullOrWhiteSpace(other.Name)) CloudName = other.Name;
        if (!string.Equals(Name, other.Name, StringComparison.Ordinal))
        {
            Name = other.Name;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(CardName));
            OnPropertyChanged(nameof(CardTooltip));
            OnPropertyChanged(nameof(CardSortName));
        }

        if (!string.Equals(Model, other.Model, StringComparison.Ordinal))
        {
            Model = other.Model;
            OnPropertyChanged(nameof(IconKey));
            NotifySensorProps();
        }

        if (!string.Equals(HomeId, other.HomeId, StringComparison.Ordinal))
            HomeId = other.HomeId;

        Uid = other.Uid;

        ApplyConnectionState(other.IsOnline, other.LocalIp, fromPoll: false);
        if (!string.IsNullOrEmpty(other.MiiToken)) MiiToken = other.MiiToken;

        // 链路类型（pid）：缓存里没有的老数据是 0，刷新后补上，排障才分得清蓝牙 / Wi-Fi
        if (Pid != other.Pid)
        {
            Pid = other.Pid;
            OnPropertyChanged(nameof(IsBluetoothLink));
        }

        if (!string.Equals(SpecType, other.SpecType, StringComparison.Ordinal))
        {
            SpecType = other.SpecType;
            NotifySensorProps();
        }

        // 灯组成员来自设备列表的原始响应（DTO 不映射），刷新时复用旧实例，
        // 不在这里同步就会把成员表清空，单灯再也反查不到「只写了 group.xxx」的场景。
        if (!GroupMembers.SequenceEqual(other.GroupMembers))
        {
            GroupMembers.Clear();
            GroupMembers.AddRange(other.GroupMembers);
        }

        // 身份线索来自原始响应（DTO 不映射 sn 等字段），复用旧实例时同步，去重才认得出新拉到的设备
        if (other.IdentityHints.Count > 0 && !IdentityHints.SequenceEqual(other.IdentityHints, StringComparer.OrdinalIgnoreCase))
        {
            IdentityHints.Clear();
            IdentityHints.AddRange(other.IdentityHints);
        }

        // 米家给这台设备（或 .sN 子键）选的更换图标：老实例复用时要跟着云端刷新，
// 否则缓存里没图标的实例会一直盖住新值，米家图标同步不过来
        if (!string.Equals(SubclassId, other.SubclassId, StringComparison.Ordinal))
            SubclassId = other.SubclassId;
        if (!string.Equals(CustomIconUrl, other.CustomIconUrl, StringComparison.Ordinal))
            CustomIconUrl = other.CustomIconUrl;

        if (!string.Equals(RoomName, other.RoomName, StringComparison.Ordinal))
        {
            // 卡片副标题 = 房间 + 读数，房间变了要一起通知，否则卡片文字不刷新
            SetRoomName(other.RoomName);
        }
    }

    /// <summary>
    /// 轮询时同步在线状态，摄像头另接收有效的新地址。返回值只统计在线状态变化，
    /// 单纯换地址由监控窗口响应，无需重排首页。
    /// </summary>
    public bool SetOnlineFromPoll(bool online, string? localIp = null)
    {
        var address = !string.IsNullOrEmpty(localIp) && localIp != LocalIp && IsCamera && IsCameraAddress(localIp)
            ? localIp : LocalIp;
        return ApplyConnectionState(online, address, fromPoll: true);
    }

    private static bool IsCameraAddress(string value)
    {
        // TryParse 也接受单段整数和缩写，设备的 localip 只接受标准点分十进制单播地址。
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || ip.ToString() != value) return false;
        var octets = ip.GetAddressBytes();
        return octets[0] is > 0 and < 224 and not 127
            && !(octets[0] == 169 && octets[1] == 254)
            && !(octets[0] == 198 && octets[1] is 18 or 19);
    }

    private bool ApplyConnectionState(bool online, string localIp, bool fromPoll)
    {
        // 上线通知会同步触发监控重连，必须已经能读到新地址。地址通知也要看到本次的在线状态。
        var addressChanged = LocalIp != localIp;
        var onlineChanged = IsOnline != online;
        if (addressChanged) LocalIp = localIp;
        if (onlineChanged)
        {
            IsOnline = online;
            OnPropertyChanged(nameof(IsOnline));
            OnPropertyChanged(nameof(ShowCardPower));
            if (fromPoll) OnPropertyChanged(nameof(ValveStateText));
            OnPropertyChanged(nameof(ShowOfflineBadge));
            OnPropertyChanged(nameof(OfflineBadgeText));
        }
        if (addressChanged) OnPropertyChanged(nameof(LocalIp));
        return onlineChanged;
    }

    /// <summary>
    /// 规格未到手前的兜底：灯/插座/空调沿用 siid=2/piid=1 的整机 on；
    /// 开关类不猜，等规格解析出真实通道。虚拟子设备这里只拆 did。
    /// </summary>
    public void ApplyLegacyDefaults()
    {
        ParseDid();
        if (Spec != null) return;
        var key = IconKey;
        var legacyPower = key is "light" or "socket" or "ac" or "fan" or "camera" or "washer" or "dryer" or "oven";
        HasPower = legacyPower;
        if (legacyPower)
        {
            PowerSiid = 2;
            PowerPiid = 1;
        }
        RaiseControlChanged();
    }

    /// <summary>用解析出的规格重建控制模型：多路开关每路一条通道，其余补整机电源开关。</summary>
    /// <summary>
    /// 挂上 AI 生成的优化面板规格：只换 Spec，不重算电源 / 耗材 / 专用面板等核心语义，
    /// 扫地机电量、空调面板这类本地注入的能力不会被一份 AI 面板冲掉。
    /// </summary>
    public void ApplyAiSpec(DeviceSpec spec) => Spec = spec;

    public void ApplySpec(DeviceSpec spec)
    {
        Spec = spec;
        Channels.Clear();
        HasActionPower = false;
        PowerOnSiid = PowerOnAiid = PowerOffSiid = PowerOffAiid = 0;

        var onChannels = spec.OnChannels;
        // 单路插座的那一路 on 就是整台插座的总开关：不该铺一块 86 型墙开按键面板。
        // 插座的详情页要露的是功率 / 电压，这里改回一张「电源」卡。
        if (!IsVirtual && IconKey == "socket" && onChannels.Count == 1)
            onChannels = new List<SpecPropertyDef>();

        if (IsVirtual)
        {
            var match = onChannels.FirstOrDefault(c => c.Siid == ChannelSiid);
            if (match != null) Channels.Add(NewChannel(match, spec));
        }
        else
        {
            foreach (var c in onChannels) Channels.Add(NewChannel(c, spec));
        }

        if (Channels.Count > 0)
        {
            // 键名先按米家子设备名贴（用户改过的「餐厅灯」），没有才用规格里的「左键」；
            // 多路墙开的规格 description 常都是「开关」，补上路序才能分辨
            ApplyChannelBaseLabels();
            HasPower = false;
            RebuildChannelIndexes();
        }
        else if (PickPowerOn(spec) is { } on)
        {
            HasPower = true;
            PowerSiid = on.Siid;
            PowerPiid = on.Piid;
        }
        else if (spec.PowerOnAction is { } onAct && spec.PowerOffAction is { } offAct)
        {
            // 红外遥控器这类设备没有可写 on，开机/关机是两条独立动作
            HasActionPower = true;
            PowerOnSiid = onAct.Siid;
            PowerOnAiid = onAct.Aiid;
            PowerOffSiid = offAct.Siid;
            PowerOffAiid = offAct.Aiid;
        }
        else
        {
            HasPower = false;
        }

        // 路由器的 on 是 WiFi / 指示灯，不是整机电源：卡片与抽屉都不出电源键
        if (IsRouter) HasPower = false;

        ApplySpeaker(spec);
        // 风扇灯（大类常是 light）的风速 / 摆风在独立风扇服务里，按规格挂面板，不能只看大类
        if (IsFan || (!IsAc && !IsBathHeater && HasFanService(spec))) ApplyFan(spec);
        ApplyLight(spec);
        ApplyAuxLights(spec);
        ApplyCurtain(spec);
        ApplyAirer(spec);
        ApplyBathHeater(spec);
        ApplyWaterHeater(spec);
        ApplyHeater(spec);
        ApplyCooking(spec);
        ApplyApplianceWork(spec);
        ApplyRouter(spec);
        ApplyConsumables(spec);
        ApplyFence(spec);
        // 无线遥控 / 旋钮：按键事件与键名也在规格里，抽屉的虚拟按键照它铺
        BuildRemoteKeys(spec);
        // 通道按规格重建过：把本机保存的灯具标注重新挂回每一路
        ApplyLightMarks(_lightMarks);
        // 每键的本机命名同样只认父 did + siid，规格重建后重新贴回胶囊
        ApplyChannelNames();
        // 通道换了新实例：单键开关的图标要从这一路重新取一次，卡片和详情头才不会停在旧图上
        ReloadCustomIcon();
        // 门锁的猫眼能力写在规格里：规格到手后抽屉/监控候选才知道它是摄像头
        OnPropertyChanged(nameof(IsCamera));
        // 电池同理：规格到手才知道这台是不是电池摄像机，监控上的耗电提示要跟着换
        OnPropertyChanged(nameof(HasBattery));
        OnPropertyChanged(nameof(IsBatteryCamera));
        OnPropertyChanged(nameof(BatteryState));
        OnPropertyChanged(nameof(BatteryPercent));
        OnPropertyChanged(nameof(BatteryCameraTip));
        RaiseControlChanged();
    }

    /// <summary>
    /// 整机电源取哪一条 on：浴霸优先取灯服务（浴霸的开关主要控的是照明），
    /// 其余设备沿用规格里第一条可写 on。
    /// </summary>
    private SpecPropertyDef? PickPowerOn(DeviceSpec spec)
    {
        if (IsBathHeater)
        {
            var light = spec.Properties.FirstOrDefault(p =>
                p.Writable && p.IsBool && p.IsOn &&
                BathHeaterSchema.IsLightService(p.ServiceName));
            if (light != null) return light;
        }
        // 风扇灯 / 吊扇灯：风扇服务里也有一条 on，整机开关留给主灯，风扇的开归风扇面板
        if (!IsAc && HasFanService(spec))
        {
            var light = spec.Properties.FirstOrDefault(p =>
                p.Writable && p.IsBool && p.IsOn && p.ServiceName is "light" or "lamp");
            if (light != null) return light;
        }
        return spec.AnyWritableOn;
    }

    /// <summary>按规格重建浴霸功能表；不是浴霸或规格里没有可用控制项时就清空。</summary>
    private void ApplyBathHeater(DeviceSpec spec)
    {
        BathSchema = BathHeaterSchema.Build(this, spec);
        // 目标温度默认 40℃，落在 16–32℃ 这类标准区间外时先挪到区间中点，别让步进器一开始就顶在边界
        if (BathSchema is { HasTargetTemp: true } s &&
            (BathTargetTemp < s.TargetTempMin || BathTargetTemp > s.TargetTempMax))
        {
            var step = s.TargetTempStep > 0 ? s.TargetTempStep : 1;
            var mid = Math.Round((s.TargetTempMin + s.TargetTempMax) / 2 / step) * step;
            BathTargetTemp = Math.Clamp(mid, s.TargetTempMin, s.TargetTempMax);
        }
    }

    /// <summary>按规格重建路由器常用开关与连接信息；不是路由器时清空。</summary>
    private void ApplyRouter(DeviceSpec spec)
    {
        RouterSchema = MiHomeHub.Models.RouterSchema.Build(this, spec);
        // 接入设备清单不依赖规格：同一账号下不同型号的路由器都走同一组云端接口
        RouterClients = IsRouter ? RouterClients ?? new RouterClientsPanel() : null;
    }

    /// <summary>
    /// 按规格重建晾衣架的升降参数：电机指令的 siid/piid 与升 / 降 / 停取值，
    /// 以及可选的当前高度与设定高度。不是晾衣架或规格里没有电机指令时清空。
    /// </summary>
    private void ApplyAirer(DeviceSpec spec)
    {
        if (!IsAirer)
        {
            AirerSchema = null;
            return;
        }

        static bool IsAirerService(string name) => name.Contains("airer", StringComparison.Ordinal);

        var motor = spec.Properties.FirstOrDefault(p =>
                        p.Writable && p.Name == "motor-control" && IsAirerService(p.ServiceName))
                    ?? spec.Properties.FirstOrDefault(p => p.Writable && p.Name == "motor-control");
        if (motor == null)
        {
            AirerSchema = null;
            return;
        }

        var schema = new AirerControlSchema
        {
            Valid = true,
            MotorSiid = motor.Siid,
            MotorPiid = motor.Piid
        };

        // 升 / 降 / 停的取值各型号顺序不同（0 1 2 谁是谁都有：hyd 是 0 暂停，杜亚是 0 升），
        // 按枚举标签认，一个都对不上才回落到标准的 1 升 / 2 降
        var up = false;
        var down = false;
        foreach (var option in motor.Options)
        {
            var text = $"{option.RawLabel} {option.Label}".ToLowerInvariant();
            if (text.Contains("暂停", StringComparison.Ordinal) || text.Contains("停止", StringComparison.Ordinal) ||
                text.Contains("pause", StringComparison.Ordinal) || text.Contains("stop", StringComparison.Ordinal))
                schema.PauseValue = option.Value;
            else if (text.Contains("升", StringComparison.Ordinal) || text.Contains("up", StringComparison.Ordinal))
            {
                schema.UpValue = option.Value;
                up = true;
            }
            else if (text.Contains("降", StringComparison.Ordinal) || text.Contains("down", StringComparison.Ordinal))
            {
                schema.DownValue = option.Value;
                down = true;
            }
        }
        if (!up && !down)
        {
            schema.UpValue = 1;
            schema.DownValue = 2;
        }

        // 位置：只有 0–100 的百分比才出读数与滑杆；只报「上限位 / 中间 / 下限位」三档的型号不铺
        static bool IsPercent(SpecPropertyDef p) => p.Options.Count == 0 && p.HasRange && p.Max > 2;

        var position = spec.Properties.FirstOrDefault(p =>
                           p.Readable && p.Name == "current-position" &&
                           IsAirerService(p.ServiceName) && IsPercent(p))
                       ?? spec.Properties.FirstOrDefault(p =>
                           p.Readable && p.Name == "current-position" && IsPercent(p));
        if (position != null)
        {
            schema.HasPosition = true;
            schema.PositionSiid = position.Siid;
            schema.PositionPiid = position.Piid;
        }

        var target = spec.Properties.FirstOrDefault(p =>
                         p.Writable && p.Name == "target-position" && IsAirerService(p.ServiceName))
                     ?? spec.Properties.FirstOrDefault(p => p.Writable && p.Name == "target-position");
        if (target != null)
        {
            schema.HasTarget = true;
            schema.TargetSiid = target.Siid;
            schema.TargetPiid = target.Piid;
            if (target.HasRange)
            {
                schema.TargetMin = target.Min;
                schema.TargetMax = target.Max;
            }
        }

        AirerSchema = schema;
    }

    /// <summary>
    /// 按规格重建热水器的目标水温与洗浴模式；不是热水器或规格里没有可用项时清空。
    /// 目标温度只认 water-heater 服务里可写的那条：usage-report 里的同名属性是「这一次用了多少度」的历史回显，不能拿来下发。
    /// </summary>
    private void ApplyWaterHeater(DeviceSpec spec)
    {
        if (!IsWaterHeater)
        {
            WaterHeaterSchema = null;
            return;
        }

        static bool IsHeaterService(string name) => name.Contains("water-heater", StringComparison.Ordinal);

        var schema = new WaterHeaterControlSchema();
        var temp = spec.Properties.FirstOrDefault(p =>
                       p.Writable && p.IsNumeric && p.Name == "target-temperature" && IsHeaterService(p.ServiceName))
                   ?? spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == "target-temperature");
        if (temp != null)
        {
            schema.HasTargetTemp = true;
            schema.TempSiid = temp.Siid;
            schema.TempPiid = temp.Piid;
            if (temp.HasRange)
            {
                schema.TempMin = temp.Min;
                schema.TempMax = temp.Max;
                schema.TempStep = temp.Step <= 0 ? 1 : temp.Step;
            }
            // 默认 40℃ 落在量程外时先挪到区间中点，别让步进器一开始就顶在边界
            if (WaterHeaterTargetTemp < schema.TempMin || WaterHeaterTargetTemp > schema.TempMax)
            {
                var mid = Math.Round((schema.TempMin + schema.TempMax) / 2 / schema.TempStep) * schema.TempStep;
                WaterHeaterTargetTemp = Math.Clamp(mid, schema.TempMin, schema.TempMax);
            }
        }

        var mode = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 0 && p.Name == "mode" && IsHeaterService(p.ServiceName));
        if (mode != null)
        {
            schema.ModeSiid = mode.Siid;
            schema.ModePiid = mode.Piid;
            foreach (var o in mode.Options)
            {
                schema.Modes.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
                schema.PickerOptions.Add(new OptionItem { Value = o.Value, Label = o.Label });
            }
        }

        WaterHeaterSchema = schema.Valid ? schema : null;
        if (schema.Valid)
            foreach (var o in schema.Modes) o.IsSelected = o.Value == WaterHeaterMode;
    }

    /// <summary>
    /// 按规格重建电暖器 / 暖风机的目标温度与模式；不是 heater 大类或规格里没有可用项时清空。
    /// 目标温度只认 heater 服务里可写的那条：environment 服务里的 temperature 是室温读数，不能拿来下发。
    /// </summary>
    private void ApplyHeater(DeviceSpec spec)
    {
        if (!IsHeater)
        {
            HeaterSchema = null;
            return;
        }

        static bool IsSpaceHeaterService(string name) =>
            name.Contains("heater", StringComparison.Ordinal) &&
            !name.Contains("water-heater", StringComparison.Ordinal) &&
            !name.Contains("bath-heater", StringComparison.Ordinal);

        var schema = new HeaterControlSchema();
        var temp = spec.Properties.FirstOrDefault(p =>
                       p.Writable && p.IsNumeric && p.Name == "target-temperature" && IsSpaceHeaterService(p.ServiceName))
                   ?? spec.Properties.FirstOrDefault(p =>
                       p.Writable && p.IsNumeric && p.Name == "target-temperature" && p.ServiceName == "heater");
        if (temp != null)
        {
            schema.HasTargetTemp = true;
            schema.TempSiid = temp.Siid;
            schema.TempPiid = temp.Piid;
            if (temp.HasRange)
            {
                schema.TempMin = temp.Min;
                schema.TempMax = temp.Max;
                schema.TempStep = temp.Step <= 0 ? 1 : temp.Step;
            }
            // 默认 22℃ 落在量程外时先挪到区间中点，别让步进器一开始就顶在边界
            if (HeaterTargetTemp < schema.TempMin || HeaterTargetTemp > schema.TempMax)
            {
                var mid = Math.Round((schema.TempMin + schema.TempMax) / 2 / schema.TempStep) * schema.TempStep;
                HeaterTargetTemp = Math.Clamp(mid, schema.TempMin, schema.TempMax);
            }
        }

        var mode = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsNumeric && p.Options.Count > 0 && p.Name == "mode" && IsSpaceHeaterService(p.ServiceName));
        if (mode != null)
        {
            schema.ModeSiid = mode.Siid;
            schema.ModePiid = mode.Piid;
            foreach (var o in mode.Options)
            {
                var label = HeaterModeLabel(o.Label);
                schema.Modes.Add(new AcOptionItem { Value = o.Value, Label = label });
                schema.PickerOptions.Add(new OptionItem { Value = o.Value, Label = label });
            }
        }

        HeaterSchema = schema.Valid ? schema : null;
        if (schema.Valid)
            foreach (var o in schema.Modes) o.IsSelected = o.Value == HeaterMode;
    }

    /// <summary>电暖器规格里的模式标签常是纯英文（Auto / LL Mode / HH Mode），补成中文。</summary>
    private static string HeaterModeLabel(string label)
    {
        var key = (label ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "ll mode" or "low power" or "low-power" => "低功率",
            "hh mode" or "high power" or "high-power" => "高功率",
            _ => label
        };
    }

    /// <summary>
    /// 按规格重建电饭煲 / 压力锅 / 电热水壶 / 养生壶的控制面板；
    /// 规格里没有烹饪类服务或没有可用项时清空。
    /// </summary>
    private void ApplyCooking(DeviceSpec spec)
    {
        var isKettle = IsKettle || Category is "health-pot" or "electric-kettle";
        var schema = CookingControlSchema.Build(spec, isKettle);
        if (schema == null)
        {
            CookingSchema = null;
            return;
        }

        // 沿用上次读到的值：规格重载后别把用户刚选好的模式 / 温度重置回去
        if (schema.HasModes)
        {
            if (schema.Modes.All(o => o.Value != CookingMode))
                CookingMode = schema.Modes[0].Value;
        }
        else
        {
            CookingMode = -1;
        }
        if (schema.HasTargetTemp)
        {
            var clamped = Math.Clamp(CookingTargetTemp, schema.TargetTempMin, schema.TargetTempMax);
            if (Math.Abs(clamped - CookingTargetTemp) > 0.001) CookingTargetTemp = clamped;
        }
        if (schema.HasKeepWarmTemp)
        {
            var clamped = Math.Clamp(CookingKeepWarmTemp, schema.KeepWarmTempMin, schema.KeepWarmTempMax);
            if (Math.Abs(clamped - CookingKeepWarmTemp) > 0.001) CookingKeepWarmTemp = clamped;
        }

        CookingSchema = schema;
        foreach (var o in schema.Modes) o.IsSelected = o.Value == CookingMode;
    }

    /// <summary>按规格重建家电工作状态（status 枚举 + left-time 倒计时），不是家电或规格没有时清空。</summary>
    private void ApplyApplianceWork(DeviceSpec spec) =>
        ApplianceWorkSchema = MiHomeHub.Models.ApplianceWorkSchema.Build(spec, Category);

    /// <summary>规格里带 speaker 服务、但本体不是音箱的型号关键字：电视、显示面板、投影。</summary>
    private static readonly string[] SpeakerExcludeTokens =
        { ".tv.", "television", "display", "projector" };

    /// <summary>
    /// 真正算音箱的设备大类：语音类。电视是 television、投影是 projector，各自在别的大类里，
    /// 不会因为规格里带 speaker 服务就混进来；中控屏另见 <see cref="IsVoiceControlPanel"/>。
    /// </summary>
    private static bool IsSpeakerCategory(string category) =>
        category.Equals("speaker", StringComparison.OrdinalIgnoreCase) ||
        category.Equals("voice-assistant", StringComparison.OrdinalIgnoreCase) ||
        category.EndsWith("speaker", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 带小爱语控的中控屏 / 智能家庭面板（小米智能中控屏这类 control-panel）：
    /// 规格里有 speaker 扬声器服务 + execute-text-directive 文本指令，能像小爱音箱一样接语音指令、调音量，
    /// 算作音箱；不带文本指令、不能喊小爱的中控屏不算。
    /// </summary>
    private static bool IsVoiceControlPanel(string model, string category, DeviceSpec spec, SpecActionDef? text) =>
        (category.Equals("control-panel", StringComparison.OrdinalIgnoreCase) ||
         model.Contains(".controller.", StringComparison.OrdinalIgnoreCase)) &&
        spec.HasService("speaker") && text != null;

    /// <summary>大类没下发（规格还没到）时按型号认音箱：小爱全系都在 wifispeaker / speaker 型号里。</summary>
    private static bool LooksLikeSpeakerModel(string model) =>
        model.Contains("wifispeaker", StringComparison.OrdinalIgnoreCase) ||
        model.Contains(".speaker.", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("ai-speaker", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("xiaomi.sound", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按规格判定音箱能力：音量属性与播放/文本指令动作，决定抽屉控制栏与语音悬浮球入口。
    /// </summary>
    private void ApplySpeaker(DeviceSpec spec)
    {
        var category = Category;

        var volume = spec.SpeakerVolume;
        var text = spec.FindAction("execute-text-directive");
        var play = spec.FindAction("play");
        var pause = spec.FindAction("pause");
        var toggle = spec.FindAction("toggle-play");
        var previous = spec.FindAction("previous");
        var next = spec.FindAction("next");
        var playingState = spec.PlayingState;

        // 只认真音箱，判据以设备大类为准：电视、投影、显示屏的规格里同样带 speaker 服务，
        // 不能光看「有服务」就认。大类没下发时才退到型号认小爱系列。
        // 中控屏（control-panel）单独放行带小爱文本指令的，小米智能中控屏也能当语音落点。
        var looksLikeDisplay = SpeakerExcludeTokens.Any(t => Model.Contains(t, StringComparison.OrdinalIgnoreCase));
        IsSpeaker = !looksLikeDisplay &&
                    (IsSpeakerCategory(category) ||
                     (category.Length == 0 && LooksLikeSpeakerModel(Model)) ||
                     IsVoiceControlPanel(Model, category, spec, text));

        SpeakerVolumeSiid = volume?.Siid ?? 0;
        SpeakerVolumePiid = volume?.Piid ?? 0;
        PlaySiid = play?.Siid ?? 0;
        PlayAiid = play?.Aiid ?? 0;
        PauseSiid = pause?.Siid ?? 0;
        PauseAiid = pause?.Aiid ?? 0;
        TogglePlaySiid = toggle?.Siid ?? 0;
        TogglePlayAiid = toggle?.Aiid ?? 0;
        PreviousSiid = previous?.Siid ?? 0;
        PreviousAiid = previous?.Aiid ?? 0;
        NextSiid = next?.Siid ?? 0;
        NextAiid = next?.Aiid ?? 0;
        TextDirectiveSiid = text?.Siid ?? 0;
        TextDirectiveAiid = text?.Aiid ?? 0;
        TextDirectiveSilentArg = SpeakerTextDirective.SilentArg(spec);
        PlayingStateSiid = playingState?.Siid ?? 0;
        PlayingStatePiid = playingState?.Piid ?? 0;
    }

    /// <summary>
    /// 按规格解析风扇能力：档位（fan-level / speed-level，离散 or 量程）、摆风（bool）、模式（枚举）。
    /// 只认可写属性，读不到可写档位时面板不显示风速卡，剩下的属性仍走通用高级设置。
    /// </summary>
    private void ApplyFan(DeviceSpec spec)
    {
        var schema = new FanControlSchema();

        var level = spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Name == "fan-level")
                 ?? spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric &&
                        p.Name.StartsWith("fan-level", StringComparison.Ordinal))
                 ?? spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric &&
                        p.Name is "wind-level" or "fan-speed" or "fan_speed")
                 ?? spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric &&
                        p.ServiceName.StartsWith("fan", StringComparison.Ordinal) &&
                        p.Name.Contains("level", StringComparison.Ordinal) &&
                        !p.Name.Contains("angle", StringComparison.Ordinal));
        if (level != null)
        {
            schema.LevelSiid = level.Siid;
            schema.LevelPiid = level.Piid;
            if (level.Options.Count > 0)
            {
                foreach (var o in level.Options)
                {
                    schema.Levels.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
                    schema.LevelPickerOptions.Add(new OptionItem { Value = o.Value, Label = o.Label });
                }
            }
            else if (level.HasRange)
            {
                schema.LevelHasRange = true;
                schema.LevelMin = level.Min;
                schema.LevelMax = level.Max;
                schema.LevelStep = level.Step <= 0 ? 1 : level.Step;
            }
        }

        // 无级调速是另一条属性（dmaker.fan.p9 之类同时有 1–4 挡和无级 1–100），单独出滑杆
        var speed = spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric &&
            p.Name is "speed-level" or "fan-speed-percent" or "speed-percent" &&
            !ReferenceEquals(p, level));
        if (speed != null)
        {
            schema.SpeedSiid = speed.Siid;
            schema.SpeedPiid = speed.Piid;
            schema.SpeedHasRange = speed.HasRange;
            if (speed.HasRange)
            {
                schema.SpeedMin = speed.Min;
                schema.SpeedMax = speed.Max;
                schema.SpeedStep = speed.Step <= 0 ? 1 : speed.Step;
            }
        }

        var swingH = spec.Properties.FirstOrDefault(p => p.Writable && p.IsBool &&
            p.Name is "horizontal-swing" or "swing-horizontal" or "swing-h");
        var swingV = spec.Properties.FirstOrDefault(p => p.Writable && p.IsBool &&
            p.Name is "vertical-swing" or "swing-vertical" or "swing-v");
        // 只有一个摆风属性、名字就叫 swing 的型号，按左右摆风处理
        var swingAny = spec.Properties.FirstOrDefault(p =>
            p.Writable && p.IsBool && p.Name == "swing" && p.ServiceName.StartsWith("fan", StringComparison.Ordinal));
        if (swingH != null || swingAny != null)
        {
            var sw = swingH ?? swingAny!;
            schema.SwingHSiid = sw.Siid;
            schema.SwingHPiid = sw.Piid;
        }
        if (swingV != null)
        {
            schema.SwingVSiid = swingV.Siid;
            schema.SwingVPiid = swingV.Piid;
        }

        var mode = spec.Properties.FirstOrDefault(p => p.Writable && p.IsNumeric && p.Options.Count > 0 &&
            p.Name is "mode" or "fan-mode" && p.ServiceName.Contains("fan", StringComparison.Ordinal));
        if (mode != null)
        {
            schema.ModeSiid = mode.Siid;
            schema.ModePiid = mode.Piid;
            foreach (var o in mode.Options)
            {
                schema.Modes.Add(new AcOptionItem { Value = o.Value, Label = o.Label });
                schema.PickerOptions.Add(new OptionItem { Value = o.Value, Label = o.Label });
            }
        }

        // 风扇灯：风扇服务里还有一条 on，风扇面板单独给开关；普通风扇的 on 就是整机电源，不重复出
        var fanOn = spec.Properties.FirstOrDefault(p => p.Writable && p.IsBool && p.IsOn &&
            p.ServiceName.Contains("fan", StringComparison.Ordinal));
        if (fanOn != null && !(HasPower && fanOn.Siid == PowerSiid && fanOn.Piid == PowerPiid))
        {
            schema.OnSiid = fanOn.Siid;
            schema.OnPiid = fanOn.Piid;
        }

        schema.Valid = schema.LevelPiid > 0 || schema.HasSpeed || schema.HasSwingH || schema.HasSwingV ||
                       schema.ModePiid > 0 || schema.HasOn;
        FanSchema = schema.Valid ? schema : null;
        if (schema.Valid) ApplyFanValuesCache();
    }

    /// <summary>规格重建后把缓存里的当前值重新标到选项上（否则选中态会全灭）。</summary>
    private void ApplyFanValuesCache()
    {
        foreach (var o in FanSchema!.Levels) o.IsSelected = o.Value == FanLevel;
        foreach (var o in FanSchema!.Modes) o.IsSelected = o.Value == FanMode;
    }

    /// <summary>
    /// 门锁两块电池各是什么电池：MIoT 规格里没有这一项（只有「电池电量」百分比），
    /// 米家是按住型号在自家插件里写死的。这里按型号补一张小表，值是（本体电池, 猫眼/摄像头电池）；
    /// 表里没有的型号不猜，仍按服务名叫「门锁电池 / 猫眼电池」。新增机型一行一条。
    /// </summary>
    private static readonly Dictionary<string, (string Body, string Camera)> LockBatteryTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // 小米智能门锁2 人脸识别版：锁体 4 节 5 号干电池，猫眼用锂电池
            ["loock.lock.t3pmax"] = ("5号电池", "锂电池"),
        };

    private void ApplyConsumables(DeviceSpec spec)
    {
        Consumables.Clear();
        var props = spec.ConsumableProps.ToList();
        var multiBattery = props.Count(p => p.IsBatteryName) > 1;
        var isLock = Category.Contains("lock", StringComparison.OrdinalIgnoreCase) ||
                     Model.Contains(".lock.", StringComparison.OrdinalIgnoreCase);
        (string Body, string Camera)? batteryTypes =
            isLock && LockBatteryTypes.TryGetValue(Model, out var known) ? known : null;
        // 同名耗材是两条真实余量（门锁的干电池与摄像头锂电、扫地机的主副刷），全部列出，重名按出现顺序加序号
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        var batteryIndex = 0;
        foreach (var p in props)
        {
            var desc = string.IsNullOrWhiteSpace(p.Desc) ? p.Name : p.Desc;
            // 净水器一机多芯：三条属性的描述都叫「滤芯剩余寿命」，靠服务名换成
            // 「复合滤芯 PPC / RO400G 反渗透滤芯」，不然三行完全分不清。
            if (!p.IsBatteryName && p.ServiceName.Contains("filter", StringComparison.OrdinalIgnoreCase))
                desc = FilterLabel(desc, p.ServiceLabel);
            // 一块门锁挂两块电池时，两条电量属性的描述都叫「电池电量」，只排个号（电池电量 2）
            // 看不出哪块是哪块。米家 APP 是按用途分开标的，这里改用属性所属服务的名字：
            // 猫眼电池 → 猫眼电池电量，本体那块服务名就是「电池」，门锁就叫门锁电池电量。
            if (p.IsBatteryName && multiBattery)
            {
                desc = BatteryLabel(desc, p.ServiceDesc, isLock, batteryTypes, batteryIndex);
                batteryIndex++;
            }
            var seq = (labels.TryGetValue(desc, out var n) ? n : 0) + 1;
            labels[desc] = seq;
            Consumables.Add(new ConsumableState
            {
                Siid = p.Siid,
                Piid = p.Piid,
                Desc = seq > 1 ? $"{desc} {seq}" : desc,
                IsBattery = p.IsBatteryName
            });
        }
        RefreshConsumableFlags();
    }

    /// <summary>
    /// 净水器这类一机多芯的设备，属性描述都写成「滤芯剩余寿命」，只有所属服务的名字能分清
    /// 是复合滤芯 PPC 还是 RO400G 反渗透滤芯。规格只给了英文服务名（PPC Filter / RO 400 Filter
    /// Service）时按常见写法补成中文；服务名就是泛称（滤芯 / Filter）时仍用属性描述。
    /// </summary>
    internal static string FilterLabel(string desc, string serviceLabel)
    {
        var s = (serviceLabel ?? "").Trim();
        if (s.Length == 0 || IsGenericFilterText(s)) return desc;
        if (SpecZh.HasCjk(s))
            return s.Contains("滤芯", StringComparison.Ordinal) ? s : s + " 滤芯";

        var upper = s.ToUpperInvariant();
        if (upper.Contains("RO", StringComparison.Ordinal))
        {
            // RO 400 / RO400G / RO 800 Filter Service → RO400G 反渗透滤芯
            var digits = "";
            var start = -1;
            for (var i = 0; i < upper.Length; i++)
                if (char.IsAsciiDigit(upper[i])) { start = i; break; }
            if (start >= 0)
                for (var i = start; i < upper.Length && char.IsAsciiDigit(upper[i]); i++) digits += upper[i];
            return digits.Length >= 3 ? $"RO{digits}G 反渗透滤芯" : "RO 反渗透滤芯";
        }
        if (upper.Contains("PPC", StringComparison.Ordinal)) return "PPC 复合滤芯";
        if (upper.Contains("PP", StringComparison.Ordinal)) return "PP 棉滤芯";
        return desc;
    }

    /// <summary>服务名是不是「滤芯 / 过滤器 / Filter Service」这种没信息量的泛称。</summary>
    private static bool IsGenericFilterText(string text)
    {
        var t = text.Replace(" ", "").Replace("-", "").Replace("_", "").Trim();
        return t is "滤芯" or "滤芯服务" or "滤芯组件" or "过滤器" or "过滤" or "滤网"
            || t.Equals("filter", StringComparison.OrdinalIgnoreCase)
            || t.Equals("filters", StringComparison.OrdinalIgnoreCase)
            || t.Equals("filterservice", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 多电池设备里给电量项起能认出用途的名字：属性描述本身只写「电池电量 / 电量」这种泛称时，
    /// 换成「服务名 + 电量」（猫眼电池电量）；服务名也泛称（就叫「电池」）时，门锁统一叫「门锁电池电量」。
    /// 型号在 <see cref="LockBatteryTypes"/> 里有登记时直接标电池型号（5号电池电量 / 锂电池电量）。
    /// 属性描述本身已经写明对象（如「摄像头电量」）就不改，避免叠成「猫眼电池摄像头电量」。
    /// </summary>
    private static string BatteryLabel(string desc, string serviceDesc, bool isLock,
        (string Body, string Camera)? batteryTypes, int batteryIndex)
    {
        if (!IsGenericBatteryText(desc)) return desc;
        var service = (serviceDesc ?? "").Trim();
        // 规格自己写了电池型号（服务叫「锂电池」「5号电池」）就以规格为准，别再按表覆盖型号；
        // 但「锁体 / 猫眼」是哪一块仍要补上，否则两条电量还是分不清谁是谁
        if (batteryTypes is { } types)
        {
            var camera = IsCameraBatteryService(service) ||
                         (batteryIndex > 0 && IsGenericBatteryText(service));
            var part = camera ? "猫眼" : "锁体";
            var type = NamesBatteryType(service)
                ? service
                : camera ? types.Camera : types.Body;
            // 服务名自己已经带了「猫眼 / 摄像」就不再重复一遍
            if (!service.Contains(part, StringComparison.Ordinal))
                service = $"{part}{type}";
        }
        if (service.Length == 0 || IsGenericBatteryText(service))
            return isLock ? "门锁电池电量" : desc;
        if (desc.Contains(service, StringComparison.Ordinal)) return desc;
        // 「猫眼电池」+「电池电量」只留一份「电池」
        var tail = desc.StartsWith("电池", StringComparison.Ordinal) &&
                   service.EndsWith("电池", StringComparison.Ordinal)
            ? desc[2..]
            : desc;
        return service + (tail.Length == 0 ? "电量" : tail);
    }

    /// <summary>「电池 / 电量 / 电池电量 / battery level」这类没写明对象的电量称呼。</summary>
    private static bool IsGenericBatteryText(string text)
    {
        var t = (text ?? "").Replace(" ", "").Replace("剩余", "").Replace("百分比", "");
        return t is "" or "电池" or "电量" or "电池电量" or "battery" or "battery-level" or "batterylevel";
    }

    /// <summary>服务名本身写明了电池型号：锂电 / 充电电池 / 5号、7号之类。</summary>
    private static bool NamesBatteryType(string service) =>
        service.Contains("锂", StringComparison.Ordinal) ||
        service.Contains("充电", StringComparison.Ordinal) ||
        service.Contains("号电池", StringComparison.Ordinal) ||
        service.Contains("干电池", StringComparison.Ordinal) ||
        service.Contains("碱性", StringComparison.Ordinal);

    /// <summary>服务是不是门锁的猫眼 / 摄像头那块电池（米家这类机器猫眼用锂电池）。</summary>
    private static bool IsCameraBatteryService(string service) =>
        service.Contains("猫眼", StringComparison.Ordinal) ||
        service.Contains("摄像", StringComparison.Ordinal) ||
        service.Contains("camera", StringComparison.OrdinalIgnoreCase);

    private SwitchChannelState NewChannel(SpecPropertyDef def, DeviceSpec spec)
    {
        var mode = spec.FindSwitchMode(def.Siid);
        var label = string.IsNullOrEmpty(def.Desc) ? $"路 {def.Siid}" : def.Desc;

        return new SwitchChannelState
        {
            Siid = def.Siid,
            Piid = def.Piid,
            Label = label,
            SpecLabel = label,
            Device = this,
            ModePiid = mode?.Piid ?? 0,
            IsMarkedLight = _lightMarks.Contains(def.Siid)
        };
    }

    /// <summary>回填每路通道在按键墙里的顺序号，供模板判断首列 / 首行以决定分隔线显隐。</summary>
    private void RebuildChannelIndexes()
    {
        for (var i = 0; i < Channels.Count; i++) Channels[i].Index = i;
    }

    private void RaiseControlChanged()
    {
        OnPropertyChanged(nameof(IsPower));
        OnPropertyChanged(nameof(ShowPowerCard));
        OnPropertyChanged(nameof(IsControllable));
        OnPropertyChanged(nameof(ShowCardSwitch));
        OnPropertyChanged(nameof(HasNoCardPower));
        OnPropertyChanged(nameof(CanStandInForLight));
        OnPropertyChanged(nameof(ShowCardPower));
        OnPropertyChanged(nameof(ShowChannelBadge));
        OnPropertyChanged(nameof(HasChannels));
        OnPropertyChanged(nameof(ChannelColumns));
        OnPropertyChanged(nameof(ChannelCountText));
        OnPropertyChanged(nameof(ShowSplitSwitchAction));
        OnPropertyChanged(nameof(CanMarkAsLight));
        OnPropertyChanged(nameof(ShowLightPanel));
        OnPropertyChanged(nameof(PowerCardTitle));
        OnPropertyChanged(nameof(HasBathPanel));
        OnPropertyChanged(nameof(BathStatusText));
        OnPropertyChanged(nameof(HasRemoteKeys));
        OnPropertyChanged(nameof(RemoteKeyPanelTitle));
        OnPropertyChanged(nameof(RemoteGestureMask));
        OnPropertyChanged(nameof(CanSetCurtainPosition));
        OnPropertyChanged(nameof(IsMultiMotorCurtain));
        OnPropertyChanged(nameof(ShowCurtainOverallControls));
        OnPropertyChanged(nameof(CurtainSubChannels));
        OnPropertyChanged(nameof(HasFanPanel));
        OnPropertyChanged(nameof(HasAirerPanel));
        OnPropertyChanged(nameof(CanSetAirerPosition));
        OnPropertyChanged(nameof(HasWaterHeaterPanel));
        OnPropertyChanged(nameof(HasHeaterPanel));
        NotifyLightMarkChanged();
    }

    /// <summary>
    /// 多路开关的聚合态：任意一路有真实通断的开即显示为开；单路时与通道一致。
    /// 无线 / 凌动按键不参与，否则按键翻动痕迹会让整台卡看起来一直「开着」。
    /// </summary>
    public void SyncOnFromChannels()
    {
        if (Channels.Count == 0) return;
        // 绑了真实设备的按键按那台设备的亮灭算；没绑的无线 / 凌动按键不参与，避免翻动痕迹让整台卡一直「开着」
        IsOn = Channels.Any(c => c.IsBound ? c.IsOn : (!c.IsWirelessKey && c.IsOn));
        NotifyLightStateChanged();
    }

    /// <summary>
    /// 规格还没解析到（离线 / 首次启动）时，用被并回父卡的单键子设备补齐通道，
    /// 否则子卡藏起来后这几个键就再也点不到了。下发走的是同一套「父 did + 通道 siid」。
    /// </summary>
    public void EnsureFallbackChannels(IEnumerable<MijiaDevice> children)
    {
        if (Spec != null || Channels.Count > 0) return;
        ApplyChildChannelNames(children);
        foreach (var child in children.Where(c => c.ChannelSiid > 0).OrderBy(c => c.ChannelSiid))
        {
            // 子卡名常是「左键-主卧双开」这种带父名的格式：父卡胶囊里只留「左键」，别把整串重复一遍
            var label = KeyNameFromChild(child);
            if (label.Length == 0) label = $"路 {child.ChannelSiid}";
            Channels.Add(new SwitchChannelState
            {
                Siid = child.ChannelSiid,
                Label = label,
                SpecLabel = label,
                Device = this,
                IsOn = child.IsOn,
                CloudRoom = ChildChannelRoom(child)
            });
        }

        if (Channels.Count == 0) return;
        HasPower = false;
        RebuildChannelIndexes();
        SyncOnFromChannels();
        // 子卡补齐的键也要按本机标注回填
        ApplyLightMarks(_lightMarks);
        ApplyChannelNames();
        RaiseControlChanged();
    }

    /// <summary>子卡名里父名前后常见的分隔符；只有带分隔才算「父名 + 键名」，避免误截。</summary>
    private static bool IsNameSeparator(char c) => c is ' ' or '-' or '—' or '·' or '_';

    /// <summary>把 &lt;parent&gt;.sN 拆成父 did + 通道 siid；普通 did 原样保留。</summary>
    private void ParseDid()
    {
        TargetDid = Did;
        ChannelSiid = 0;
        var dot = Did.LastIndexOf(".s", StringComparison.Ordinal);
        if (dot <= 0) return;
        if (!int.TryParse(Did[(dot + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch) || ch <= 0)
            return;
        TargetDid = Did[..dot];
        ChannelSiid = ch;
    }

    /// <summary>spec_type 里的设备大类（空表示规格还没到）。卡片外显按大类分组用。</summary>
    [JsonIgnore] public string CategoryName => Category;

    /// <summary>spec_type 形如 urn:miot-spec-v2:device:&lt;大类&gt;:&lt;型号段&gt;:&lt;版本&gt;。</summary>
    private string Category
    {
        get
        {
            var parts = SpecType.Split(':');
            return parts.Length > 3 && parts[2] == "device" ? parts[3] : "";
        }
    }
}

/// <summary>一个耗材余量项（滤芯/刷头/电量）：Percent 为 0–100，未知时 -1。</summary>
public sealed partial class ConsumableState : ObservableObject
{
    public int Siid { get; init; }
    public int Piid { get; init; }
    public required string Desc { get; init; }

    /// <summary>这一项是电量（battery-level / charge-progress …），不是滤芯刷头。</summary>
    public bool IsBattery { get; init; }

    [ObservableProperty] private int _percent = -1;

    public bool HasValue => Percent >= 0;
    public bool IsLow => HasValue && Percent <= 20;
    public string ValueText => HasValue ? $"{Percent}%" : "—";

    /// <summary>进度条 / 圆环用的 0~1 比例。</summary>
    public double Fraction => HasValue ? Math.Clamp(Percent, 0, 100) / 100.0 : 0;

    /// <summary>耗材语义图标键（电量 / 拖布 / 滤芯 / 刷头 …）。</summary>
    public string IconKey => ViewModels.SpecActionPresentation.ConsumableIconOf(Desc, IsBattery);

    partial void OnPercentChanged(int value)
    {
        OnPropertyChanged(nameof(HasValue));
        OnPropertyChanged(nameof(IsLow));
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(Fraction));
    }
}

public class MijiaHome
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("uid")] public long Uid { get; set; }

    [JsonPropertyName("roomlist")] public List<MijiaRoom> Rooms { get; set; } = new();
}

public class MijiaRoom
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(LenientStringConverter))]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("dids")] public List<string> Dids { get; set; } = new();
}

// 场景 / 自动化模型见 Models/MijiaScene.cs（探针确认的完整结构）。

/// <summary>喂食面板里的一个份数选项：只负责显示与选中态，选中本身不下发。</summary>
public sealed partial class FeederPortionVm : ObservableObject
{
    public required int Value { get; init; }
    public required string Label { get; init; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>一条喂食记录：时间 + 描述（「喂食 2 份」）。</summary>
public sealed class FeederLogEntry
{
    public required DateTime Time { get; init; }
    public required string Text { get; init; }
    public int Portion { get; init; }
    public bool IsManual { get; init; }
    public string TimeText => Time.ToString("HH:mm");
    public string KindText => IsManual ? "手动出粮" : "喂食";
    public string PortionText => $"{Portion} 份";
}

/// <summary>喂食记录里的一天：可折叠，点开看当天逐次出粮。</summary>
public sealed partial class FeederLogDayVm : ObservableObject
{
    public required DateTime Date { get; init; }
    public ObservableCollection<FeederLogEntry> Entries { get; } = new();

    /// <summary>「今天 · 12月21日 周日」/「昨天 · …」/「12月19日 周五」。</summary>
    public string DayTitle { get; init; } = "";

    /// <summary>「3 次 · 5 份」。</summary>
    public string Summary { get; init; } = "";

    [ObservableProperty] private bool _isExpanded;

    [JsonIgnore] public bool IsCollapsed => !IsExpanded;
    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(IsCollapsed));
}

/// <summary>喂食记录里的一个月份分组：月份标题 + 当月各天。</summary>
public sealed class FeederLogMonthVm
{
    public required string Title { get; init; }
    public ObservableCollection<FeederLogDayVm> Days { get; } = new();
}

/// <summary>喂食计划编辑面板里的一天：一 ~ 日，选中即把对应位记进星期掩码。</summary>
public sealed partial class FeederDayVm : ObservableObject
{
    public required FeederPlanEntryVm Entry { get; init; }
    public required int Bit { get; init; }
    public required string Label { get; init; }

    [ObservableProperty] private bool _isOn;
}

/// <summary>喂食计划编辑面板里的一条计划：时间 + 份数 + 星期（bit0=周一 … bit6=周日）。</summary>
public sealed partial class FeederPlanEntryVm : ObservableObject
{
    private static readonly string[] DayLabels = ["一", "二", "三", "四", "五", "六", "日"];

    public FeederPlanEntryVm(int hour, int minute, int portion, int daysMask)
    {
        _time = new TimeSpan(hour, minute, 0);
        _portion = Math.Clamp(portion, 1, 10);
        for (var i = 0; i < 7; i++)
            Days.Add(new FeederDayVm
            {
                Entry = this,
                Bit = i,
                Label = DayLabels[i],
                IsOn = (daysMask & (1 << i)) != 0,
            });
    }

    /// <summary>TimeWheelPicker 绑定的时间（时分）。</summary>
    [ObservableProperty] private TimeSpan? _time;

    /// <summary>份数（NumberStepper 绑定 double，保存时取整）。</summary>
    [ObservableProperty] private double _portion;

    public ObservableCollection<FeederDayVm> Days { get; } = new();

    public int Hour => Time?.Hours ?? 0;
    public int Minute => Time?.Minutes ?? 0;
    public int PortionCount => Math.Clamp((int)Math.Round(Portion), 1, 10);

    public int DaysMask
    {
        get
        {
            var mask = 0;
            foreach (var day in Days)
                if (day.IsOn) mask |= 1 << day.Bit;
            return mask;
        }
    }

    public bool HasDay => DaysMask != 0;

    public TuyaFeederPlanItem ToItem() => new(Hour, Minute, PortionCount, DaysMask);

    /// <summary>某一天被点选 / 取消：改完通知校验相关属性。</summary>
    public void ToggleDay(FeederDayVm day)
    {
        day.IsOn = !day.IsOn;
        OnPropertyChanged(nameof(HasDay));
        OnPropertyChanged(nameof(DaysMask));
    }
}

