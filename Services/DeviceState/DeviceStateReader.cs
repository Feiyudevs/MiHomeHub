// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Services.DeviceState;

/// <summary>
/// 设备状态轮询的「要读哪些键」：只做取数清单，不碰界面、不发请求。
///
/// 从 MainViewModel 里抽出来的原因：这份清单的规则多（离线 / 抑制窗口 / 通道 / 窗帘 / 空调 /
/// 温湿度 / 水表 / 抽屉外显），但判断全部基于设备与规格，属于纯逻辑；抽出来之后
/// 可以用构造出来的设备直接断言「该读的读了、不该读的没读」。
/// 回读结果怎么写回界面仍留在 MainViewModel（ApplyStates）。
/// </summary>
public static class DeviceStateReader
{
    /// <summary>
    /// 组装这一拍要读的 (did, siid, piid) 清单，已去重。
    /// <paramref name="drawerDevice"/> 是当前打开的详情设备，它的外显读数与灯光模式要跟着每拍回读。
    /// </summary>
    public static List<(string Did, int Siid, int Piid)> BuildQuery(
        IEnumerable<MijiaDevice> devices, MijiaDevice? drawerDevice, bool includeMetrics, long now)
    {
        var query = new List<(string Did, int Siid, int Piid)>();
        var keys = new HashSet<(string, int, int)>();

        foreach (var d in devices)
        {
            if (d.PendingUntilMs > now) continue;
            var did = d.TargetDid;

            if (!d.IsOnline)
            {
                // 第三方设备（格力 / 美的 / 石头 / 海尔）的在线位只由 ThirdPartyHub 的回读回写：
                // 判离线后如果这里直接跳过，它再也拿不到下一次读取，只能重启软件才可能恢复。
                // 每拍留一个探测键让品牌客户端重新连一次（各客户端自己按最小读取间隔节流）
                if (d.IsThirdParty && !string.IsNullOrEmpty(did))
                    Add((did, 2, 1));
                continue;
            }

            // 涂鸦 / 海尔：规格是本地合成的（功能点表 / 数字模型），通用控件（包括 siid=9 的「更多控制」）也要每拍回读，
            // 云端状态只按被点名的键回填，不列出来这些控件就永远停在初始值
            if (d.IsThirdParty && d.Spec is { } localSpec
                && (did.StartsWith("tuya:", StringComparison.OrdinalIgnoreCase)
                    || did.StartsWith("haier:", StringComparison.OrdinalIgnoreCase)
                    || (did.StartsWith("midea:", StringComparison.OrdinalIgnoreCase) && d.IsWaterPurifier)))
                foreach (var p in localSpec.Properties)
                    if (p.Readable) Add((did, p.Siid, p.Piid));

            // 音箱音量单独读，不依赖有没有电源属性（播放类设备常常没有 on/off）
            if (d.IsSpeaker && d.SpeakerVolumeSiid > 0) Add((did, d.SpeakerVolumeSiid, d.SpeakerVolumePiid));
            // 播放状态：规格里有 playing-state 就回读（云端值确实会变，pause 后实测由 1 变 2）
            if (d.IsSpeaker && d.PlayingStateSiid > 0) Add((did, d.PlayingStateSiid, d.PlayingStatePiid));

            if (d.Channels.Count > 0)
            {
                foreach (var ch in d.Channels)
                {
                    Add((did, ch.Siid, ch.Piid));
                    // 工作模式决定这一路是普通开关还是无线 / 凌动按键，每拍一起读，模式改了也能立刻跟上
                    if (ch.ModePiid > 0) Add((did, ch.Siid, ch.ModePiid));
                }
            }
            else if (d.HasPower)
            {
                Add((did, d.PowerSiid, d.PowerPiid));
            }

            // 窗帘开合度：手机 / 遥控器拉开、合上后，本机卡片也要跟着亮灭。
            // 位置属性按规格解析，没有位置能力的型号自然跳过；
            // 多电机窗帘（左右分控 / 前后双排）每条分控的位置都要读，整体才能跟着动。
            foreach (var (siid, piid) in CurtainPositionKeys(d)) Add((did, siid, piid));

            // 外显字段里近实时的那部分（功率/电压/电流等）每拍都读，卡片读数才跟得上
            foreach (var p in CardMetricsCatalog.FastProps(d)) Add((did, p.Siid, p.Piid));

            // 电水壶的当前水温：kettle 服务里的 temperature 不在环境类服务里，走不了下面的
            // 温湿度慢拍，每拍单独读一次，卡片副标题与详情读数卡才跟手
            if (d.IsKettle && d.Spec?.FindKettleTemperature() is { } kettleTemp)
                Add((did, kettleTemp.Siid, kettleTemp.Piid));
            // 智能鱼缸的当前水温同样不在环境类服务里，每拍单独读一次
            if (d.IsFishTank && d.Spec?.FindAquariumTemperature() is { } fishTankTemp)
                Add((did, fishTankTemp.Siid, fishTankTemp.Piid));

            // 人体 / 人在传感器：有人状态与照度每拍读一次（主页卡片默认外显照度，详情状态卡也要跟手）；
            // 无人时长是设备到达设定值才上报，跟着同一批读回即可
            if (d.IsBodySensor && d.Spec is { } sensorSpec)
            {
                if (sensorSpec.FindPresenceState() is { } presenceProp) Add((did, presenceProp.Siid, presenceProp.Piid));
                if (sensorSpec.FindMotionState() is { } motionProp) Add((did, motionProp.Siid, motionProp.Piid));
                if (sensorSpec.FindNoMotionDuration() is { } idleProp) Add((did, idleProp.Siid, idleProp.Piid));
                if (sensorSpec.FindSomeoneDuration() is { } activeProp) Add((did, activeProp.Siid, activeProp.Piid));
                if (sensorSpec.FindIllumination() is { } luxProp) Add((did, luxProp.Siid, luxProp.Piid));
            }

            // 水浸 / 烟雾 / 燃气：报警状态每拍都读，不跟卡片外显配置走（卡片上把读数关掉也要能报警提醒）
            if (d.Spec is { } safetySpec)
                foreach (var safetyName in CardMetricsCatalog.SafetyStateMetrics)
                    if (CardMetricsCatalog.FindSelectedMetric(safetySpec, safetyName) is { } safetyProp)
                        Add((did, safetyProp.Siid, safetyProp.Piid));

            // 家电（电饭煲 / 蒸烤箱 / 洗衣机 / 洗碗机…）：工作状态与剩余时间每拍都读，
            // 不跟抽屉开没开走，工作结束 / 状态转完成时才能马上弹完成提醒
            if (d.ApplianceWorkSchema is { Valid: true } applianceWork)
                foreach (var (siid, piid) in applianceWork.PollKeys()) Add((did, siid, piid));

            // 门窗传感器：接触状态与光照每拍读一次（默认外显在卡片上，抽屉状态卡也要跟手）
            if (d.IsContactSensor && d.Spec is { } contactSpec)
            {
                if (contactSpec.FindContactState() is { } contactProp) Add((did, contactProp.Siid, contactProp.Piid));
                if (contactSpec.FindIllumination() is { } lightProp) Add((did, lightProp.Siid, lightProp.Piid));
            }

            // 空调：模式 / 目标温度 / 风速（桌面空调卡与详情抽屉都靠这份回读；规格缺失就跳过）
            if (d.IsAc && d.AcSchema is { Valid: true } ac)
            {
                if (ac.ModePiid > 0) Add((did, ac.ModeSiid, ac.ModePiid));
                if (ac.TempPiid > 0) Add((did, ac.TempSiid, ac.TempPiid));
                if (ac.FanPiid > 0) Add((did, ac.FanSiid, ac.FanPiid));
            }

            // 扫地机 / 洗地机：状态、运行位与电量都来自同一拍回读，读电量键即可触发这一拍读取
            if (d.IsVacuum || d.IsMoppingMachine)
                Add((did, ThirdPartyProjection.VacuumBatterySiid, ThirdPartyProjection.VacuumBatteryPiid));

            // 用电卡要的是全屋所有报功率的设备：空调、浴霸这类默认外显温湿度，
            // 以前从没请求过 electric-power，整台设备就被漏在「全部设备（叠加）」之外。
            // 中控屏不在此列：它报的是整机/回路总功率，三路继电器空着也可能有读数。
            if (d.Spec is { } powerSpec && !CardMetricsCatalog.IsControlPanel(d))
            {
                if ((powerSpec.FindMetric("electric-power") ?? powerSpec.FindProp("electric-power")) is { } powerProp)
                    Add((did, powerProp.Siid, powerProp.Piid));
                // 空调之类只报累计耗电量（power-consumption，kWh）：读它的计数器，用差值算电量
                if ((powerSpec.FindMetric("power-consumption") ?? powerSpec.FindProp("power-consumption")) is { } counterProp)
                    Add((did, counterProp.Siid, counterProp.Piid));
            }

            // 用水卡 / 水质卡：每拍都读水表与 TDS，差值才连得上（不跟着卡片外显配置走）
            if (d.IsWaterDevice && d.Spec is { } waterSpec)
                foreach (var p in WaterProps(waterSpec, d))
                    Add((did, p.Siid, p.Piid));

            // 抽屉打开时，顶部读数卡的指标也每拍读一遍，数值才跟手
            if (ReferenceEquals(d, drawerDevice))
            {
                foreach (var p in CardMetricsCatalog.Candidates(d)) Add((did, p.Siid, p.Piid));
                // 灯光面板的模式 / 光效：每拍回读，按钮选中态才跟得上手机端或小爱的改动
                if (d.LightSchema is { HasChoices: true } lightChoices)
                    foreach (var group in lightChoices.Choices) Add((did, group.Siid, group.Piid));
                // 浴霸顶部功能按钮（照明 / 夜灯 / 取暖 / 吹风 / 换气）跟着每拍回读
                if (d.IsBathHeater && d.BathSchema is { } bath)
                    foreach (var (siid, piid) in bath.PollKeys()) Add((did, siid, piid));
                // 设备自带的照明开关（净烟机等）跟着每拍回读
                foreach (var auxLight in d.AuxLights) Add((did, auxLight.Siid, auxLight.Piid));
                // 晾衣架高度：手机端把衣架升 / 降过，本机的读数要跟上
                if (d.AirerSchema is { HasPosition: true } airer)
                    Add((did, airer.PositionSiid, airer.PositionPiid));
                // 电暖器 / 暖风机：目标温度与模式跟着每拍回读
                if (d.HeaterSchema is { Valid: true } spaceHeater)
                {
                    if (spaceHeater.HasTargetTemp) Add((did, spaceHeater.TempSiid, spaceHeater.TempPiid));
                    if (spaceHeater.HasModes) Add((did, spaceHeater.ModeSiid, spaceHeater.ModePiid));
                }
                // 电饭煲 / 电热水壶：工作状态、温度、剩余时间与控制参数跟着每拍回读
                if (d.CookingSchema is { Valid: true } cooking)
                    foreach (var (siid, piid) in cooking.PollKeys()) Add((did, siid, piid));
                // 路由器常用开关与连接状态（WiFi / 访客 / 指示灯 / 上网方式 / IP / 在线时长）
                if (d.RouterSchema is { } router)
                    foreach (var (siid, piid) in router.PollKeys()) Add((did, siid, piid));
                // 电子围栏：设备群与各成员设备的在线状态、时长、上线方式、是否进群跟着每拍回读
                if (d.FenceSchema is { Valid: true } fence)
                    foreach (var (siid, piid) in fence.PollKeys()) Add((did, siid, piid));
            }

            if (includeMetrics)
            {
                // 温湿度总是回读，不管设备卡上有没有选它们：环境概览和首页趋势卡都靠这份读数。
                // 只认环境类服务，插座的机身温度、浴霸的进风温度不参与全屋环境
                if (d.Spec?.FindAmbientMetric("temperature") is { } t) Add((did, t.Siid, t.Piid));
                var humProp = d.Spec?.FindAmbientMetric("relative-humidity")
                    ?? d.Spec?.FindAmbientMetric("humidity");
                if (humProp != null) Add((did, humProp.Siid, humProp.Piid));
                // 空气读数（PM2.5 / PM10 / 甲醛 / TVOC / CO₂）：首页那排空气小卡靠它，
                // 同样不跟卡片外显配置走——外显里没勾这几项的设备以前一次都没被请求过
                if (d.Spec is { } airSpec)
                    foreach (var (_, prop) in AirMetrics.Props(airSpec)) Add((did, prop.Siid, prop.Piid));
                // 耗材变化慢，跟着温湿度这一拍（约 16s）读一次即可
                foreach (var c in d.Consumables) Add((did, c.Siid, c.Piid));
            }
        }

        return query;

        void Add((string Did, int Siid, int Piid) key)
        {
            // siid / piid 为 0 的是本地虚拟读数（如人体传感器的有人状态、老插座的功率），
            // 值不走云端回读，没必要混进请求清单
            if (key.Siid <= 0 || key.Piid <= 0) return;
            if (keys.Add(key)) query.Add(key);
        }
    }

    /// <summary>窗帘「是否拉开」只能靠当前位置判断；返回按规格解析出的位置属性，读不到位置时返回 null。</summary>
    public static (int Siid, int Piid)? CurtainPositionKey(MijiaDevice device)
    {
        if (!device.IsCurtainLike) return null;
        var schema = device.CurtainSchema;
        if (schema is { HasPosition: false }) return null;
        var siid = schema is { HasPosition: true } ? schema.PositionSiid : 2;
        var piid = schema is { HasPosition: true } ? schema.PositionPiid : 3;
        return siid > 0 && piid > 0 ? (siid, piid) : null;
    }

    /// <summary>
    /// 每一拍要读的窗帘位置键：多电机窗帘是总控 + 每条分控各一个位置；
    /// 单机退回 <see cref="CurtainPositionKey"/> 的同一个键。
    /// </summary>
    public static IEnumerable<(int Siid, int Piid)> CurtainPositionKeys(MijiaDevice device)
    {
        if (device.CurtainSchema is { IsMultiMotor: true } schema)
        {
            foreach (var ch in schema.Channels)
                if (ch.HasPosition && ch.PositionSiid > 0 && ch.PositionPiid > 0)
                    yield return (ch.PositionSiid, ch.PositionPiid);
            yield break;
        }
        if (CurtainPositionKey(device) is { } key) yield return key;
        // 一机多扇窗（易慧家系统窗的 a / b 两路）：每扇的位置都要读，整机开度按它们平均
        if (device.CurtainSchema is { } single)
            foreach (var r in single.ExtraPositions)
                if (r.Siid > 0 && r.Piid > 0)
                    yield return (r.Siid, r.Piid);
    }

    /// <summary>用水设备每次轮询要读的属性：水表、流量、水温、工作状态，净水器再加 TDS。</summary>
    public static IEnumerable<SpecPropertyDef> WaterProps(DeviceSpec spec, MijiaDevice d)
    {
        var isPurifier = d.CategoryName == "water-purifier";
        var names = isPurifier
            ? new[] { "cumu-flow-out", "accumulated-pure-water-output", "ro-flow-total", "pure-water-output", "tds-out", "tds-in", "temperature" }
            : new[]
            {
                "water-level", "single-water", "single-gas", "water-consumption", "gas-consumption",
                "discharge-water", "water-flow", "input-water-temp", "input-water-temperature",
                "temperature", "status"
            };

        foreach (var name in names)
        {
            // status 只认热水器主服务里的那一个
            var prop = name == "status"
                ? spec.Properties.FirstOrDefault(p => p.Readable && p.Name == name && p.ServiceName == "water-heater")
                // usage-report 里也有个 temperature（记录时的水温），不能顶替热水器的当前水温
                : name == "temperature" && !isPurifier
                    ? spec.Properties.FirstOrDefault(p => p.Readable && p.Name == name && p.ServiceName == "water-heater")
                        ?? spec.FindProp(name)
                    : spec.FindProp(name);
            if (prop != null) yield return prop;
        }
    }
}
