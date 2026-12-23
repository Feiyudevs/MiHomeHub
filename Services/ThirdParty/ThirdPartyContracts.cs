// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.ThirdParty;

/// <summary>
/// 第三方品牌的一台设备（发现阶段的静态信息）。
/// <para>
/// <c>Id</c> 是品牌内唯一标识（格力是 MAC），<see cref="Did"/> 拼上前缀后与米家 did 同形：
/// 既保证不和米家冲突，又能直接喂给现有的列表、卡片与 set 路径。
/// </para>
/// </summary>
public sealed class ThirdPartyDevice
{
    public required string Brand { get; init; }

    /// <summary>品牌内唯一标识；格力用 MAC（不带冒号）。</summary>
    public required string Id { get; init; }

    /// <summary>设备自报名称，可能为空。</summary>
    public string Name { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>品类大类（与伪 spec_type 一致）：ac / washer / dryer / oven。</summary>
    public string Category { get; set; } = "ac";

    /// <summary>
    /// 识别出的具体中文品类名（如「燃气热水器」「门窗传感器」）；同一品类大类下还有细分叫法时用它，
    /// 卡片兜底名称与设置页优先用这个，认不出的设备留空。
    /// </summary>
    public string TypeName { get; set; } = "";

    /// <summary>当前局域网地址；IP 会变，每次扫描都刷新。</summary>
    public string Ip { get; set; } = "";

    public int Port { get; set; }

    /// <summary>固件 / 协议版本串（格力是 ver 字段）。</summary>
    public string Firmware { get; set; } = "";

    /// <summary>加密代次：v1（AES-128-ECB）或 v2（AES-128-GCM）；未知为空。</summary>
    public string Cipher { get; set; } = "";

    /// <summary>
    /// 能不能真正控制。发现得到但缺授权（如美的 V3 没有云 token）时为 false：
    /// 只进设置页清单，不投影成设备卡，避免出现点不动的卡片。
    /// </summary>
    public bool Controllable { get; set; } = true;

    /// <summary>不可控时给用户看的一句原因，如「需美居 token」。</summary>
    public string Note { get; set; } = "";

    /// <summary>
    /// 云端档案里的真实市售型号（美的 <c>productModel</c>，如 KFR-35GW/N8KS1-1）。
    /// 局域网协议只给类型码和 sn8，这个字段只有品牌云端知道；没有则为空。
    /// </summary>
    public string MarketModel { get; set; } = "";

    /// <summary>云端（美居）给这台设备起的名字（如「客厅空调」）；没登录或不在账号下时为空。</summary>
    public string CloudName { get; set; } = "";

    /// <summary>云端档案里的房间名（如「客厅」）；没登录或不在账号下时为空。</summary>
    public string RoomName { get; set; } = "";

    /// <summary>
    /// 这台设备在已登录的云端账号名下（美的：美居账号的设备档案里有它）。
    /// 局域网里扫到的别人家设备不会出现在账号档案里，用来直接认领自己的设备。
    /// </summary>
    public bool CloudOwned { get; set; }

    /// <summary>
    /// 品牌云端下发的设备图片地址。目前美的没有这样一台一图的接口，恒为空；
    /// 留着是为了服务端补字段后自动生效，卡片不用再改。
    /// </summary>
    public string IconUrl { get; set; } = "";

    /// <summary>伪米家 did，形如 <c>gree:502cc6xxxxxx</c>。</summary>
    public string Did => $"{Brand}:{Id}";
}

/// <summary>设置页展示的一行设备：只给界面用的摘要，不带密钥与原始报文。</summary>
public sealed record ThirdPartyDeviceInfo(
    string Name, string Detail, bool Online, string Brand = "", string Id = "", bool Removable = false,
    bool NeedsAuth = false)
{
    private string _room = "";

    /// <summary>未授权（例如美的 V3 缺美居 token）的设备不参与读取，不能标成离线，单独显示「需授权」。</summary>
    public bool ShowOnline => Online && !NeedsAuth;

    public bool ShowOffline => !Online && !NeedsAuth;

    /// <summary>「已接入」行里显示的房间：默认「第三方」，改了就记住本机房间覆盖。</summary>
    public string Room
    {
        get => _room;
        set
        {
            var next = value ?? "";
            if (string.Equals(_room, next, StringComparison.Ordinal)) return;
            _room = next;
            RoomChanged?.Invoke(next);
        }
    }

    /// <summary>房间下拉候选项（由主视图在刷新清单时填）。</summary>
    public IReadOnlyList<IPickOption> RoomOptions { get; set; } = Array.Empty<IPickOption>();

    /// <summary>没有品牌内 Id 的老行不显示房间下拉。</summary>
    public bool ShowRoomPicker => !string.IsNullOrWhiteSpace(Id);

    /// <summary>下拉里换了房间时回调（参数是新房间名）。</summary>
    public Action<string>? RoomChanged { get; set; }
}

/// <summary>局域网新扫到、还没确认接入的一行设备：界面用它展示「添加 / 忽略」。</summary>
public sealed record ThirdPartyPendingInfo(string Name, string Detail, string Brand, string Id)
{
    private string _room = "";

    /// <summary>伪米家 did，形如 <c>gree:502cc6xxxxxx</c>。</summary>
    public string Did => $"{Brand}:{Id}";

    /// <summary>点「添加」时要归到的房间；默认「第三方」（不归房间）。</summary>
    public string Room
    {
        get => _room;
        set
        {
            var next = value ?? "";
            if (string.Equals(_room, next, StringComparison.Ordinal)) return;
            _room = next;
        }
    }

    /// <summary>房间下拉候选项（由主视图在刷新清单时填）。</summary>
    public IReadOnlyList<IPickOption> RoomOptions { get; set; } = Array.Empty<IPickOption>();
}

/// <summary>一次状态回读的结果；不认识的能力留 null，不要猜。</summary>
public sealed class DeviceSnapshot
{
    public bool Online { get; init; } = true;

    public bool? Power { get; init; }

    /// <summary>品牌原始模式码（格力 0 自动 / 1 制冷 / 2 除湿 / 3 送风 / 4 制热）。</summary>
    public int? Mode { get; init; }

    public double? TargetTemp { get; init; }

    public int? FanLevel { get; init; }

    public double? CurrentTemp { get; init; }

    public bool? Quiet { get; init; }

    public bool? Turbo { get; init; }

    public bool? Light { get; init; }

    /// <summary>家电是否正在运行（洗衣机 / 干衣机 / 蒸烤箱）。</summary>
    public bool? Running { get; init; }

    /// <summary>家电剩余分钟数；0 或 null 表示不显示。</summary>
    public int? RemainingMinutes { get; init; }

    /// <summary>家电当前状态的一句话（待机 / 洗涤中 / 已暂停 …）。</summary>
    public string? Status { get; init; }

    /// <summary>品牌自己写的协议能力说明（净饮设备这类按子类型读写的品类用）；为空时界面按品类兜底文案。</summary>
    public string CapabilityText { get; init; } = "";

    /// <summary>电量百分比（扫地机等自带电池的设备）；读不到留 null。</summary>
    public int? BatteryPercent { get; init; }

    /// <summary>扫地机水量档原始码（石头 <c>water_box_mode</c>）；读不到留 null。</summary>
    public int? WaterLevel { get; init; }

    /// <summary>扫地机拖布模式原始码（石头 <c>mop_mode</c>）；读不到留 null。</summary>
    public int? MopMode { get; init; }

    /// <summary>
    /// 扫地机实测能力表。状态回包里就能认出吸力 / 水量 / 拖布几项，
    /// 勿扰、耗材与固件能力位还要额外几条命令，所以由品牌客户端补齐后就地写进快照。
    /// </summary>
    public VacuumCapability? Vacuum { get; set; }

    /// <summary>
    /// 多筒洗衣机（美的 0xD9 等）的三个桶：每个桶各有一套开关 / 状态 / 程序 / 档位。
    /// 单筒设备为空，界面也不显示桶选择。
    /// </summary>
    public IReadOnlyList<ApplianceDrumSnapshot>? Drums { get; init; }

    /// <summary>多筒洗衣机当前选中的桶（MideaDuplexBucket 原始码）；单筒为 null。</summary>
    public int? SelectedBucket { get; init; }

    /// <summary>抓到的原始字段，排障时原样落盘；界面不读。</summary>
    public IReadOnlyDictionary<string, object?> Raw { get; init; } =
        new Dictionary<string, object?>(StringComparer.Ordinal);
}

/// <summary>多筒洗衣机一个桶的界面快照。</summary>
public sealed class ApplianceDrumSnapshot
{
    /// <summary>桶类型原始码（0xDB 大筒 / 0xDA 小筒 / 0xDC 干衣筒）。</summary>
    public int Bucket { get; init; }

    public string Name { get; init; } = "";

    public bool Power { get; init; }

    public bool Running { get; init; }

    public bool Paused { get; init; }

    public string Status { get; init; } = "待机";

    public int? RemainingMinutes { get; init; }

    public int Progress { get; init; }

    public int Program { get; init; } = -1;

    /// <summary>水温档（大筒 / 小筒）或烘干档（干衣筒）。</summary>
    public int Param1 { get; init; } = -1;

    /// <summary>脱水档（大筒 / 小筒）；干衣筒为 -1。</summary>
    public int Param2 { get; init; } = -1;

    public int WaterLevel { get; init; } = -1;

    /// <summary>该桶是否支持水温 / 烘干档这一行。</summary>
    public bool HasParam1 { get; init; }

    /// <summary>该桶是否支持脱水档。</summary>
    public bool HasParam2 { get; init; }

    /// <summary>该桶是否支持水位。</summary>
    public bool HasWaterLevel { get; init; }
}

/// <summary>
/// 扫地机的实测能力：哪几项真的可读可写、耗材寿命与固件能力位。
/// <para>
/// 整表由设备回包推出来，界面只照它显示——不支持的行整行不出现，
/// 不做「看起来能点、点了没反应」的假控件。单条扩展命令不支持时只缺那一项，状态回读照常。
/// </para>
/// </summary>
public sealed class VacuumCapability
{
    /// <summary>吸力档：状态回包带 <c>fan_power</c>。</summary>
    public bool HasFan { get; set; }

    /// <summary>水量档：状态回包带 <c>water_box_mode</c>。</summary>
    public bool HasWater { get; set; }

    /// <summary>拖布模式：状态回包带 <c>mop_mode</c>。</summary>
    public bool HasMop { get; set; }

    /// <summary>基座：状态回包带 <c>dock_type</c>（集尘 / 洗拖布这类能力挂在基座上）。</summary>
    public bool HasDock { get; set; }

    /// <summary>拖布烘干：状态回包带 <c>dry_status</c>。</summary>
    public bool HasDry { get; set; }

    /// <summary>勿扰时段：<c>get_dnd_timer</c> 有回包才置真。</summary>
    public bool HasDnd { get; set; }

    /// <summary>设备当前是否开着勿扰。</summary>
    public bool DndEnabled { get; set; }

    /// <summary>勿扰时段的起点 / 终点（设备上一次的设定，开启时沿用，不再写死一套时段）。</summary>
    public int DndStartHour { get; set; } = 22;
    public int DndStartMinute { get; set; }
    public int DndEndHour { get; set; } = 8;
    public int DndEndMinute { get; set; }

    /// <summary>耗材寿命：按各件标称寿命折算成剩余百分比。</summary>
    public IReadOnlyList<DeviceConsumable> Consumables { get; set; } = Array.Empty<DeviceConsumable>();

    /// <summary>给界面看的一行能力清单（由 <c>RoborockStatus.Describe</c> 拼出）。</summary>
    public string FeatureText { get; set; } = "";

    /// <summary>固件版本与能力位摘要，只读，排障用。</summary>
    public string Detail { get; set; } = "";
}

public enum ThirdPartyCommandKind
{
    Power,
    Mode,
    TargetTemp,
    FanLevel,

    /// <summary>美的空调扩展位：节能 / 强劲 / 睡眠 / 随身感（值 1 开、0 关）。</summary>
    AcEco,
    AcTurbo,
    AcSleep,
    AcFollowMe,

    /// <summary>启动 / 暂停（洗衣机、干衣机、扫地机开始清扫）：值 1 启动、0 暂停。</summary>
    Start,

    /// <summary>暂停（扫地机 app_pause）：与 Start 的 0 分开，避免「暂停」被理解成关机。</summary>
    Pause,

    /// <summary>回充（扫地机 app_charge）。</summary>
    Charge,

    /// <summary>找机（扫地机 find_me，让设备响一声）。</summary>
    FindMe,

    /// <summary>扫地机吸力档（石头 <c>set_custom_mode</c>）：值是设备原始档位码（101 安静 … 105 仅拖地）。</summary>
    VacuumFan,

    /// <summary>扫地机水量档（<c>set_water_box_custom_mode</c>）：200 关 / 201 低 / 202 中 / 203 高。</summary>
    VacuumWater,

    /// <summary>扫地机拖布模式（<c>set_mop_mode</c>）：300 标准 / 301 深度 / 303 深度+ / 304 快速 / 306 智能。</summary>
    VacuumMop,

    /// <summary>扫地机勿扰时段（<c>set_dnd_timer</c> / <c>close_dnd_timer</c>）：1 开启、0 关闭。</summary>
    VacuumDnd,

    /// <summary>
    /// 扫地机清洁模式（0 边扫边拖 / 1 拖地 / 2 扫地）：不是设备字段，
    /// 由品牌客户端翻译成「吸力 + 水量」两条原始档位再下发。
    /// </summary>
    VacuumCleanMode,

    /// <summary>蒸烤箱开火：模式 + 温度 + 时长一次下发（workModeControl）。</summary>
    Cook,

    /// <summary>
    /// 洗衣机 / 干衣机参数（程序号 / 水温或干燥度 / 脱水 / 水位）：
    /// 立即下发到设备并回读状态，不用等启动。
    /// </summary>
    ApplianceProgram,
    ApplianceParam1,
    ApplianceParam2,
    ApplianceWaterLevel,

    /// <summary>洗衣机 / 干衣机一次改一组参数但不启动（Mode=程序、Temperature=水温/干燥度、Minutes=脱水、WaterLevel=水位）。</summary>
    ApplianceParams,

    /// <summary>
    /// 洗衣机 / 干衣机按自定义参数启动：Mode 是程序号，Temperature 是水温档 / 干燥度，
    /// Minutes 是脱水档——先写参数再启动，字节位置由品牌客户端按品类决定。
    /// </summary>
    StartParams,

    /// <summary>美的燃气热水器：零冷水总开关（值 1 开 / 0 关）。</summary>
    HeaterZeroColdWater,

    /// <summary>美的燃气热水器：单次零冷水（值 1 开 / 0 关）。</summary>
    HeaterZeroColdPulse,

    /// <summary>美的燃气热水器：水量增压（值 1 开 / 0 关）。</summary>
    HeaterSmartVolume,

    /// <summary>净饮设备（净水器 / 管线机 / 茶吧机）的童锁、冲洗、加热、保温与目标水温。</summary>
    WaterChildLock,
    WaterWash,
    WaterHeat,
    WaterKeepWarm,
    WaterTargetTemp,
}

/// <summary>一条写指令；值统一用 double，布尔按 0/1 解释。</summary>
public readonly record struct ThirdPartyCommand(
    ThirdPartyCommandKind Kind,
    double Value,
    int? Mode = null,
    int? Temperature = null,
    int? Minutes = null,
    int? WaterLevel = null);

/// <summary>
/// 品牌客户端契约：发现 → 连接（客户端内部管）→ 读 → 写。
/// 品牌之间互不引用，公共部分只走 <see cref="ThirdPartyHub"/>。
/// </summary>
public interface IThirdPartyProvider
{
    /// <summary>did 前缀（小写，含冒号），如 <c>gree:</c>。</summary>
    string DidPrefix { get; }

    /// <summary>当前已知设备（发现 / 重扫后刷新 IP 与在线位）。</summary>
    IReadOnlyList<ThirdPartyDevice> Devices { get; }

    /// <summary>扫描局域网并更新内部设备表；返回本次发现的设备数。</summary>
    Task<int> DiscoverAsync(CancellationToken ct);

    Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct);

    Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct);
}

/// <summary>
/// 能用「任意 siid/piid」读写的品牌：涂鸦这类设备的键位是按功能点表现算出来的，
/// 塞不进 <see cref="ThirdPartyCommandKind"/> 那几个固定动作，所以单独走一条桥。
/// <para>
/// 实现方自己持有 siid/piid ↔ DP code 的绑定表与合成规格，Hub 只按 did 找品牌、转调一次。
/// </para>
/// </summary>
public interface IThirdPartyMiotBridge
{
    /// <summary>把一批本地键回填进状态 map；<b>只写读得到的项</b>，读不到就留空。</summary>
    Task FillStateMapAsync(
        Dictionary<(string Did, int Siid, int Piid), object?> map,
        IReadOnlyList<(string Did, int Siid, int Piid)> keys,
        CancellationToken ct);

    /// <summary>按本地键下发一次写入；不支持时抛 <see cref="NotSupportedException"/>。</summary>
    Task WritePropAsync(string deviceId, int siid, int piid, object? value, CancellationToken ct);

    /// <summary>这台设备的合成规格；还没拉到功能点表时返回 null（面板会等下一拍）。</summary>
    DeviceSpec? SpecFor(string deviceId);
}
