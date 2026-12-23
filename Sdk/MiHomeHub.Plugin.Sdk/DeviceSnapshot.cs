// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Plugin.Sdk;

/// <summary>一次状态回读的结果；不认识的能力留 null，不要猜。</summary>
public sealed class DeviceSnapshot
{
    public bool Online { get; init; } = true;

    public bool? Power { get; init; }

    /// <summary>品牌原始模式码（如空调：0 自动 / 1 制冷 / 2 除湿 / 3 送风 / 4 制热）。</summary>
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

    /// <summary>电量百分比（扫地机等自带电池的设备）；读不到留 null。</summary>
    public int? BatteryPercent { get; init; }

    public int? WaterLevel { get; init; }

    public int? MopMode { get; init; }

    /// <summary>扫地机实测能力表；非扫地机留 null。</summary>
    public VacuumCapability? Vacuum { get; set; }

    /// <summary>抓到的原始字段（键用小写英文，排障区原样展示）；界面不读。</summary>
    public IReadOnlyDictionary<string, object?> Raw { get; init; } =
        new Dictionary<string, object?>(StringComparer.Ordinal);
}

/// <summary>扫地机实测能力：哪几项真的可读可写、耗材寿命与能力位。</summary>
public sealed class VacuumCapability
{
    public bool HasFan { get; set; }
    public bool HasWater { get; set; }
    public bool HasMop { get; set; }
    public bool HasDock { get; set; }
    public bool HasDry { get; set; }
    public bool HasDnd { get; set; }
    public bool DndEnabled { get; set; }
    public int DndStartHour { get; set; } = 22;
    public int DndStartMinute { get; set; }
    public int DndEndHour { get; set; } = 8;
    public int DndEndMinute { get; set; }
    public IReadOnlyList<DeviceConsumable> Consumables { get; set; } = Array.Empty<DeviceConsumable>();
    public string FeatureText { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>一件耗材的剩余寿命。</summary>
public sealed class DeviceConsumable
{
    public required string Name { get; init; }
    public int Percent { get; init; }
}