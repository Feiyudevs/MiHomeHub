// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.ThirdParty.Roborock;

/// <summary>
/// 石头洗地机（A01 协议，<c>roborock.wetdryvac</c>，如 A30 Pro / A30 Pro Steam 3.0）的状态快照。
/// <para>
/// 洗地机不走扫地机的本地 58867，云端 <c>deviceStatus</c> 里是按协议号上报的 DP 表
/// （与 python-roborock 的 <c>RoborockDyadDataProtocol</c> 一致）。这里只解析状态、电量与故障，
/// 控制类 DP 暂不下发：A01 要另走 MQTT 通道，当前账号没有洗地机样本可验证。
/// </para>
/// </summary>
internal static class RoborockDyadStatus
{
    /// <summary>工作状态码（<c>RoborockDyadStateCode</c>）。</summary>
    internal const int DpStatus = 201;

    /// <summary>电量百分比（<c>POWER</c>）。</summary>
    internal const int DpPower = 209;

    /// <summary>故障码（<c>DyadError</c>，0 表示正常）。</summary>
    internal const int DpError = 216;

    /// <summary>
    /// 云端 <c>deviceStatus</c> → 快照：状态文案、运行位、电量与故障。离线设备直接返回离线快照。
    /// </summary>
    public static DeviceSnapshot FromCloudStatus(JsonObject? status, bool online = true)
    {
        if (!online) return new DeviceSnapshot { Online = false };
        if (status == null) return new DeviceSnapshot { Online = true };

        var raw = new Dictionary<string, object?>(StringComparer.Ordinal);
        int? state = null, battery = null, error = null;
        foreach (var (key, node) in status)
        {
            if (!int.TryParse(key, out var dp)) continue;
            var value = DpInt(node);
            if (value == null) continue;
            raw[$"dp{dp}"] = value.Value;
            switch (dp)
            {
                case DpStatus: state = value; break;
                case DpPower: battery = value; break;
                case DpError: error = value; break;
            }
        }

        string? text = null;
        bool? running = null;
        if (error is > 0)
        {
            text = $"故障：{DescribeError(error.Value)}";
            running = false;
        }
        else if (state != null)
        {
            text = DescribeState(state.Value);
            running = IsRunning(state.Value);
        }
        else if (battery != null)
        {
            text = "未知状态";
        }

        return new DeviceSnapshot
        {
            Online = true,
            Running = running,
            Status = text,
            BatteryPercent = battery is >= 0 and <= 100 ? battery : null,
            Raw = raw,
        };
    }

    /// <summary>状态码 → 界面文案；认不出的码不猜，统一写「未知状态」。</summary>
    internal static string DescribeState(int state) => state switch
    {
        -998 => "读取状态中",
        -997 => "获取状态失败",
        -996 => "升级中",
        1 => "洗地中",
        2 => "待机",
        3 => "充电中",
        4 or 5 => "自清洁中",
        6 => "深度自清洁中",
        7 => "漂洗中",
        8 => "自清洁脱水中",
        9 => "烘干中",
        10 => "风干中",
        12 => "预约中",
        13 => "自清洁暂停",
        14 => "除尘中",
        15 => "洗烘中",
        _ => "未知状态",
    };

    /// <summary>正在干活的状态（洗地 / 自清洁 / 烘干 / 风干）：抽屉状态点据此点亮。</summary>
    internal static bool IsRunning(int state) =>
        state is 1 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 14 or 15;

    /// <summary>故障码 → 一句中文（<c>DyadError</c> 枚举）。</summary>
    internal static string DescribeError(int code) => code switch
    {
        20000 => "污水箱已满，请倒掉",
        20001 => "水位传感器异常，请清理",
        20002 => "清水箱缺水，请加水",
        20003 => "滚刷卡住异物，请清理",
        20004 => "清洁头温度过高，请稍后再用",
        20005 => "清洁头或管道堵塞，请清理",
        20006 => "温度保护中，请稍后再用",
        20007 or 20008 => "电池温度保护中，请稍后再用",
        20009 => "电源适配器异常，请检查",
        20010 => "污水箱或滤芯未装好，请检查",
        20011 => "刮条移位，请检查",
        20017 or 20018 => "电量太低，请先充电",
        10000 => "电池温度保护中，请稍后再用",
        10004 => "风机保护（E4）",
        10005 => "风机保护（E5）",
        10007 => "充电触点接触不良，请擦干充电触点",
        10009 => "风机保护（E9）",
        _ => $"错误码 {code}",
    };

    private static int? DpInt(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<long>(out var big)) return big > int.MaxValue || big < int.MinValue ? null : (int)big;
        if (value.TryGetValue<double>(out var real)) return (int)Math.Round(real);
        if (value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return parsed;
        return null;
    }
}