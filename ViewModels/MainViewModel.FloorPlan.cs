// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 户型工作区用的真机桥：设备清单、绑定状态回读、按 did 批量下发开关。
/// 户型页只认 did，不自己持有 MijiaClient，所有控制仍走主视图模型这一条路径。
/// </summary>
public partial class MainViewModel
{
    /// <summary>全部设备（含隐藏设备）：绑定选择窗要能选到侧栏里暂时藏起来的机器。</summary>
    public IReadOnlyList<MijiaDevice> AllDeviceList => _allDevices;

    public MijiaDevice? FindDeviceByDid(string? did)
    {
        if (string.IsNullOrWhiteSpace(did)) return null;
        return _allDevices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
    }

    /// <summary>真机当前开关态；设备不在列表里返回 null（户型页据此保留方案里的旧状态）。</summary>
    public bool? GetDevicePowerState(string did) => FindDeviceByDid(did)?.IsOn;

    /// <summary>真机某一路窗帘电机的开合度；设备或电机不存在时返回 null。</summary>
    public int? GetCurtainPosition(string did, int siid)
    {
        var device = FindDeviceByDid(did);
        if (device is null) return null;
        return device.GetCurtainPosition(siid > 0 ? siid : device.PrimaryCurtainSiid);
    }

    /// <summary>
    /// 户型窗帘按电机下发：一个帘层可以绑一台或多台电机，逐台发同一个动作。
    /// 打开 / 关闭先乐观回填开合度，轮询回来再按真机校准；暂停不动本地位置。
    /// </summary>
    public async Task<bool> SetCurtainMotorsAsync(
        IReadOnlyList<CurtainMotorRef> motors,
        CurtainMotorAction action)
    {
        if (_client == null || motors.Count == 0) return false;

        var ok = true;
        foreach (var motor in motors.DistinctBy(m => m.Key))
        {
            var device = FindDeviceByDid(motor.Did);
            if (device is null)
            {
                Log($"户型窗帘：设备 {motor.Did} 不在当前账号，已跳过");
                ok = false;
                continue;
            }

            if (!device.IsOnline)
            {
                Log($"{device.Name} 离线，窗帘指令未下发");
                ok = false;
                continue;
            }

            if (device.IsBusy && action != CurtainMotorAction.Pause) continue;
            var ownBusy = false;
            if (!device.IsBusy)
            {
                device.IsBusy = true;
                ownBusy = true;
            }
            device.PendingUntilMs = Environment.TickCount64 + CurtainSettleMs;
            try
            {
                var siid = motor.Siid > 0 ? motor.Siid : device.PrimaryCurtainSiid;
                // 多电机按通道自己的 siid/piid 下发，单机走整机 schema，避免左右帘串控
                if (device.FindCurtainChannel(siid) is { HasMotor: true } channel)
                    await _client.SetCurtainMotorAsync(device.TargetDid, (int)action, channel);
                else
                    await _client.SetCurtainMotorAsync(device.TargetDid, (int)action, device.CurtainSchema);
                if (action == CurtainMotorAction.Open) device.SetCurtainPosition(siid, 100);
                else if (action == CurtainMotorAction.Close) device.SetCurtainPosition(siid, 0);
                Log($"户型 · {device.Name} 窗帘 siid={siid} → {action}");
            }
            catch (Exception ex)
            {
                Log($"户型窗帘控制失败（{device.Name}）：{ex.Message}");
                ok = false;
            }
            finally
            {
                if (ownBusy) device.IsBusy = false;
            }
        }

        UpdateStats();
        return ok;
    }

    /// <summary>
    /// 一个户型点位可能绑多台真机：逐台下发同一个目标态，任意一台失败都算这次操作失败，
    /// 界面据此把开关翻回去并提示，免得分不清是哪台没执行。
    /// </summary>
    public async Task<bool> SetDevicesPowerAsync(IReadOnlyList<string> dids, bool on)
    {
        if (_client == null || dids.Count == 0) return false;

        var ok = true;
        foreach (var did in dids.Distinct(StringComparer.Ordinal))
        {
            var device = FindDeviceByDid(did);
            if (device is null)
            {
                Log($"户型控制：设备 {did} 不在当前账号，已跳过");
                ok = false;
                continue;
            }

            if (!device.IsOnline)
            {
                Log($"{device.Name} 离线，户型指令未下发");
                ok = false;
                continue;
            }

            if (device.IsBusy) continue;
            device.IsBusy = true;
            device.PendingUntilMs = Environment.TickCount64 +
                (device.IsCurtain ? CurtainSettleMs : SuppressMs);
            try
            {
                if (device.Channels.Count == 1)
                {
                    var ch = device.Channels[0];
                    await _client.SetChannelAsync(ch, on);
                    ch.IsOn = on;
                    device.SyncOnFromChannels();
                }
                else if (device.IsCurtainLike)
                {
                    var siid = device.PrimaryCurtainSiid;
                    if (device.FindCurtainChannel(siid) is { HasMotor: true } channel)
                        await _client.SetCurtainMotorAsync(device.TargetDid,
                            on ? MijiaClient.CurtainOpen : MijiaClient.CurtainClose, channel);
                    else
                        await _client.SetCurtainAsync(device.TargetDid, on, device.CurtainSchema);
                    device.SetCurtainPosition(siid, on ? 100 : 0);
                }
                else
                {
                    await _client.SetPowerAsync(device, on);
                    device.IsOn = on;
                }
                Log($"户型 · {device.Name} → {(on ? "开" : "关")}");
            }
            catch (Exception ex)
            {
                Log($"户型控制失败（{device.Name}）：{ex.Message}");
                ok = false;
            }
            finally
            {
                device.IsBusy = false;
            }
        }

        UpdateStats();
        return ok;
    }

    // ===================== 户型控制器快捷面板 =====================

    /// <summary>自定义面板里直接写设备属性的控件动作前缀：prop:{siid}:{piid}。</summary>
    private const string FloorPlanPropActionPrefix = "prop:";

    /// <summary>自定义属性控件最近一次读回/写入的值（did:siid:piid → 数值；bool 记 1/0）。</summary>
    private readonly Dictionary<string, double> _floorPlanPropValues = new(StringComparer.Ordinal);

    private static string FloorPlanPropValueKey(string did, int siid, int piid) => $"{did}:{siid}:{piid}";

    private static double FloorPlanRawToNumber(object? raw) => raw switch
    {
        bool b => b ? 1 : 0,
        double d => d,
        float f => f,
        int i => i,
        long l => l,
        short s => s,
        string text when double.TryParse(text, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0
    };

    /// <summary>点位图标 → 快捷面板形态；真机规格缺能力时仍按图标给对应的空面板，而不是退成纯开关。</summary>
    private static string FloorPlanControlKind(string icon) => icon switch
    {
        "Light" => "light",
        "Ac" => "ac",
        "Curtain" => "curtain",
        "BathHeater" => "bathHeater",
        "Fan" => "fan",
        "AirPurifier" => "airPurifier",
        "WaterHeater" => "waterHeater",
        "Airer" => "airer",
        "Camera" or "Sensor" or "Lock" => "status",
        _ => "power",
    };

    /// <summary>
    /// 真机当前亮着灯的房间名（在线、有灯亮着的米家房间）：3D 里房间没绑点位 / 只绑了一部分时，
    /// 靠这份名单把整间房也点亮。和侧栏房间灯泡同一口径，状态还没回读出来时返回空。
    /// </summary>
    public IReadOnlyList<string> GetLitRoomNames()
    {
        if (!_lightStateKnown) return Array.Empty<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        // 与侧栏房间灯泡同一口径：按上屏卡算，拆出去的按键归到它自己选的房间
        foreach (var d in _cardDevices)
        {
            if (!d.IsOnline || d.IsHidden || string.IsNullOrEmpty(d.RoomName)) continue;
            if (d.LitLightUnits <= 0) continue;
            names.Add(d.RoomName);
        }
        return names.Count == 0 ? Array.Empty<string>() : names.ToArray();
    }

    private List<MijiaDevice> ResolvePlanDevices(IReadOnlyList<string>? dids)
    {
        var list = new List<MijiaDevice>();
        if (dids is null) return list;
        foreach (var did in dids)
        {
            if (string.IsNullOrWhiteSpace(did)) continue;
            var device = FindDeviceByDid(did);
            if (device is not null && list.All(x => !ReferenceEquals(x, device))) list.Add(device);
        }
        return list;
    }

    /// <summary>
    /// 按点位图标 + 绑定真机拼出快捷面板描述：该品类有什么能力就铺什么控件，
    /// 没绑真机时只回 Kind 与 Bound=false，网页据此走本地演示并提示未绑定。
    /// </summary>
    public FloorPlanDeviceControl BuildFloorPlanControl(
        string icon,
        IReadOnlyList<string>? dids,
        IReadOnlyList<FloorPlanDocument.DevicePanelItem>? panelItems = null)
    {
        var kind = FloorPlanControlKind(icon);
        var devices = ResolvePlanDevices(dids);
        var control = new FloorPlanDeviceControl
        {
            Kind = kind,
            Bound = devices.Count > 0,
            Online = devices.Any(d => d.IsOnline),
        };
        if (devices.Count == 0)
        {
            if (kind == "status") control.StatusText = "未绑定真实设备";
            return control;
        }

        // 多台真机绑在同一点位时，控件取值优先用开着的那台（亮度 / 色温 / 温度都是它，
        // 面板标题的开关态随后再按整组聚合一次）
        var d = devices.FirstOrDefault(x => x.IsOnline && x.IsOn)
                ?? devices.FirstOrDefault(x => x.IsOnline) ?? devices[0];
        switch (kind)
        {
            case "light":
                FillLightControl(control, d);
                break;
            case "ac":
                FillAcControl(control, d);
                break;
            case "fan":
            case "airPurifier":
                FillFanControl(control, d);
                break;
            case "bathHeater":
                FillBathControl(control, d);
                break;
            case "waterHeater":
                FillWaterHeaterControl(control, d);
                break;
            case "airer":
                FillAirerControl(control, d);
                break;
            case "status":
                control.StatusText = d.IsOnline ? "只读设备" : "设备离线";
                break;
            default:
                // 开关 / 插座 / 电视 / 投影仪 / 电脑 / 音箱 / 幕布 / 电器 / 扫地机：一颗总开关就够
                if (d.HasPower || d.Channels.Count > 0) control.Power = d.IsOn;
                break;
        }

        // 和 3D 圆点同一口径：绑定多台时任一台开着就算开着
        if (control.Power is bool)
        {
            control.Power = devices.Any(x => x.IsOn);
            if (control.PowerSiid <= 0 && d.HasPower)
            {
                control.PowerSiid = d.PowerSiid;
                control.PowerPiid = d.PowerPiid;
            }
        }
        if (d.IsOnline == false) control.StatusText = "设备离线";

        // 控制器自定义了快捷面板：只留清单里的控件，按清单顺序重排；一项都匹配不上时退回默认面板
        if (panelItems is { Count: > 0 } && kind != "status"
            && FilterFloorPlanControl(control, panelItems, devices) is { } custom)
            return custom;

        return control;
    }

    /// <summary>
    /// 按控制器的快捷面板清单筛出要显示的控件：能力键从默认描述里挑，prop 项直接按设备规格的属性生成。
    /// 匹配不到任何控件时返回 null，让调用方退回默认面板，避免弹出空面板。
    /// </summary>
    private FloorPlanDeviceControl? FilterFloorPlanControl(
        FloorPlanDeviceControl full,
        IReadOnlyList<FloorPlanDocument.DevicePanelItem> items,
        List<MijiaDevice> devices)
    {
        var result = new FloorPlanDeviceControl
        {
            Kind = full.Kind,
            Bound = full.Bound,
            Online = full.Online,
            StatusText = full.StatusText,
        };

        foreach (var item in items)
        {
            var label = string.IsNullOrWhiteSpace(item.Label) ? null : item.Label!.Trim();
            if (string.Equals(item.Source, "prop", StringComparison.Ordinal))
            {
                AppendFloorPlanPropControl(result, item, label, devices);
                continue;
            }

            var key = item.Key ?? "";
            if (key == "power")
            {
                if (full.Power is bool) result.Power = full.Power;
                result.PowerSiid = full.PowerSiid;
                result.PowerPiid = full.PowerPiid;
                continue;
            }
            if (key.StartsWith("slider:", StringComparison.Ordinal))
            {
                var src = full.Sliders?.FirstOrDefault(x => "slider:" + x.Key == key);
                if (src is null) continue;
                (result.Sliders ??= new()).Add(new FloorPlanControlSlider
                {
                    Key = src.Key, Label = label ?? src.Label, Value = src.Value,
                    Min = src.Min, Max = src.Max, Step = src.Step, Unit = src.Unit,
                    Siid = src.Siid, Piid = src.Piid
                });
                continue;
            }
            if (key.StartsWith("stepper:", StringComparison.Ordinal))
            {
                var src = full.Steppers?.FirstOrDefault(x => "stepper:" + x.Key == key);
                if (src is null) continue;
                (result.Steppers ??= new()).Add(new FloorPlanControlSlider
                {
                    Key = src.Key, Label = label ?? src.Label, Value = src.Value,
                    Min = src.Min, Max = src.Max, Step = src.Step, Unit = src.Unit,
                    Siid = src.Siid, Piid = src.Piid
                });
                continue;
            }
            if (key.StartsWith("chips:", StringComparison.Ordinal))
            {
                var src = full.Chips?.FirstOrDefault(x => "chips:" + x.Key == key);
                if (src is null) continue;
                (result.Chips ??= new()).Add(new FloorPlanControlChips
                {
                    Key = src.Key, Label = label ?? src.Label, Value = src.Value,
                    Options = src.Options.Select(o => new FloorPlanControlOption { Value = o.Value, Label = o.Label }).ToList(),
                    Siid = src.Siid, Piid = src.Piid
                });
                continue;
            }
            if (key.StartsWith("function:", StringComparison.Ordinal))
            {
                var src = full.Functions?.FirstOrDefault(x => "function:" + x.Key == key);
                if (src is null) continue;
                (result.Functions ??= new()).Add(new FloorPlanControlFunction
                {
                    Key = src.Key, Label = label ?? src.Label, On = src.On,
                    Siid = src.Siid, Piid = src.Piid
                });
                continue;
            }
            if (key.StartsWith("action:", StringComparison.Ordinal))
            {
                var src = full.Actions?.FirstOrDefault(x => "action:" + x.Key == key);
                if (src is null) continue;
                (result.Actions ??= new()).Add(new FloorPlanControlAction
                {
                    Key = src.Key, Label = label ?? src.Label
                });
            }
        }

        var any = result.Power is bool
            || result.Sliders is { Count: > 0 }
            || result.Steppers is { Count: > 0 }
            || result.Chips is { Count: > 0 }
            || result.Functions is { Count: > 0 }
            || result.Actions is { Count: > 0 };
        return any ? result : null;
    }

    /// <summary>按规格属性生成一项自定义控件：bool / 枚举 → 选项，数值 → 滑杆或步进。</summary>
    private void AppendFloorPlanPropControl(
        FloorPlanDeviceControl result,
        FloorPlanDocument.DevicePanelItem item,
        string? labelOverride,
        List<MijiaDevice> devices)
    {
        if (item.Siid <= 0 || item.Piid <= 0) return;
        SpecPropertyDef? prop = null;
        foreach (var d in devices)
        {
            prop = d.Spec?.FindProp(item.Siid, item.Piid);
            if (prop is not null) break;
        }
        if (prop is null || !prop.Writable) return;

        var label = labelOverride ?? prop.Desc;
        var key = $"prop:{item.Siid}:{item.Piid}";
        double? cached = null;
        foreach (var d in devices)
        {
            if (_floorPlanPropValues.TryGetValue(FloorPlanPropValueKey(d.TargetDid, item.Siid, item.Piid), out var v))
            {
                cached = v;
                break;
            }
        }

        if (prop.IsBool)
        {
            var on = (cached ?? 0) > 0.5;
            (result.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = key,
                Label = label,
                Value = on ? 1 : 0,
                Siid = item.Siid,
                Piid = item.Piid,
                Options = new List<FloorPlanControlOption>
                {
                    new() { Value = 0, Label = "关" },
                    new() { Value = 1, Label = "开" },
                }
            });
            return;
        }
        if (prop.Kind == SpecControlKind.Choice)
        {
            if (prop.Options.Count == 0) return;
            var current = cached ?? prop.Options[0].Value;
            (result.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = key,
                Label = label,
                Value = (int)Math.Round(current),
                Siid = item.Siid,
                Piid = item.Piid,
                Options = prop.Options.Select(o => new FloorPlanControlOption { Value = o.Value, Label = o.Label }).ToList()
            });
            return;
        }
        if (prop.Kind == SpecControlKind.Slider && prop.HasRange)
        {
            var step = prop.Step > 0 ? prop.Step : 1;
            var current = Math.Clamp(cached ?? prop.Min, prop.Min, prop.Max);
            var slider = new FloorPlanControlSlider
            {
                Key = key,
                Label = label,
                Value = current,
                Min = prop.Min,
                Max = prop.Max,
                Step = step,
                Unit = prop.Unit,
                Siid = item.Siid,
                Piid = item.Piid
            };
            var wideRange = (prop.Max - prop.Min) / step >= 1000
                && !prop.Name.Contains("temperature", StringComparison.OrdinalIgnoreCase);
            if (wideRange) (result.Steppers ??= new()).Add(slider);
            else (result.Sliders ??= new()).Add(slider);
        }
    }

    private static void FillLightControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        c.Power = d.IsOn;
        if (d.HasPower)
        {
            c.PowerSiid = d.PowerSiid;
            c.PowerPiid = d.PowerPiid;
        }
        var schema = d.LightSchema;
        if (schema is null || schema.HasBrightness)
        {
            (c.Sliders ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "brightness",
                Label = "亮度",
                Value = Math.Clamp(d.Brightness, d.BrightnessMin, d.BrightnessMax),
                Min = d.BrightnessMin,
                Max = d.BrightnessMax,
                Step = schema?.BrightStep > 0 ? schema.BrightStep : 1,
                Unit = "%",
                Siid = schema?.BrightSiid ?? 2,
                Piid = schema?.BrightPiid ?? 2,
            });
        }
        if (d.HasColorTemp)
        {
            (c.Sliders ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "colorTemp",
                Label = "色温",
                Value = Math.Clamp(d.ColorTemp, d.ColorTempMin, d.ColorTempMax),
                Min = d.ColorTempMin,
                Max = d.ColorTempMax,
                Step = d.ColorTempStep > 0 ? d.ColorTempStep : 1,
                Unit = "K",
                Siid = schema?.CtSiid ?? 2,
                Piid = schema?.CtPiid ?? 3,
            });
        }
    }

    private static void FillAcControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        c.Power = d.IsOn;
        if (d.HasPower)
        {
            c.PowerSiid = d.PowerSiid;
            c.PowerPiid = d.PowerPiid;
        }
        if (d.AcSchema is not { Valid: true } s) return;

        (c.Steppers ??= new()).Add(new FloorPlanControlSlider
        {
            Key = "targetTemp",
            Label = "温度",
            Value = Math.Clamp(d.AcTargetTemp, s.TempMin, s.TempMax),
            Min = s.TempMin,
            Max = s.TempMax,
            Step = s.TempStep > 0 ? s.TempStep : 1,
            Unit = "℃",
            Siid = s.TempSiid,
            Piid = s.TempPiid,
        });
        if (s.Modes.Count > 0)
        {
            (c.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = "mode",
                Label = "模式",
                Value = d.AcMode,
                Siid = s.ModeSiid,
                Piid = s.ModePiid,
                Options = ToControlOptions(s.Modes),
            });
        }
        if (s.Fans.Count > 0)
        {
            (c.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = "fan",
                Label = "风速",
                Value = d.AcFanLevel,
                Siid = s.FanSiid,
                Piid = s.FanPiid,
                Options = ToControlOptions(s.Fans),
            });
        }
    }

    private static void FillFanControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        var s = d.FanSchema;
        c.Power = s is { HasOn: true } ? d.FanOn : d.HasPower ? d.IsOn : null;
        if (s is { HasOn: true })
        {
            c.PowerSiid = s.OnSiid;
            c.PowerPiid = s.OnPiid;
        }
        else if (d.HasPower)
        {
            c.PowerSiid = d.PowerSiid;
            c.PowerPiid = d.PowerPiid;
        }
        if (s is not { Valid: true }) return;

        if (s.HasLevels)
        {
            (c.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = "level",
                Label = "档位",
                Value = d.FanLevel,
                Siid = s.LevelSiid,
                Piid = s.LevelPiid,
                Options = ToControlOptions(s.Levels),
            });
        }
        else if (s.HasLevelRange)
        {
            (c.Sliders ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "level",
                Label = "档位",
                Value = Math.Clamp(d.FanLevel, s.LevelMin, s.LevelMax),
                Min = s.LevelMin,
                Max = s.LevelMax,
                Step = s.LevelStep > 0 ? s.LevelStep : 1,
                Siid = s.LevelSiid,
                Piid = s.LevelPiid,
            });
        }
        if (s.HasSpeed)
        {
            (c.Sliders ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "speed",
                Label = "风速",
                Value = Math.Clamp(d.FanSpeed, s.SpeedMin, s.SpeedMax),
                Min = s.SpeedMin,
                Max = s.SpeedMax,
                Step = s.SpeedStep > 0 ? s.SpeedStep : 1,
                Unit = "%",
                Siid = s.SpeedSiid,
                Piid = s.SpeedPiid,
            });
        }
        if (s.HasModes)
        {
            (c.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = "mode",
                Label = "模式",
                Value = d.FanMode,
                Siid = s.ModeSiid,
                Piid = s.ModePiid,
                Options = ToControlOptions(s.Modes),
            });
        }
    }

    private static void FillBathControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        // 浴霸的总开关就是照明：不重复放一颗电源行，功能键里的「照明」负责它
        if (d.BathSchema is not { } s) return;
        var functions = s.Functions
            .Select(f => new FloorPlanControlFunction
            {
                Key = $"{f.Kind}:{f.Label}",
                Label = f.Label,
                On = f.IsOn,
                Siid = f.Siid,
                Piid = f.Piid,
            })
            .ToList();
        if (functions.Count > 0) c.Functions = functions;
        if (s.HasTargetTemp)
        {
            (c.Steppers ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "targetTemp",
                Label = "取暖温度",
                Value = Math.Clamp(d.BathTargetTemp, s.TargetTempMin, s.TargetTempMax),
                Min = s.TargetTempMin,
                Max = s.TargetTempMax,
                Step = s.TargetTempStep > 0 ? s.TargetTempStep : 1,
                Unit = "℃",
                Siid = s.TargetTempSiid,
                Piid = s.TargetTempPiid,
            });
        }
    }

    private static void FillWaterHeaterControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        if (d.HasPower)
        {
            c.Power = d.IsOn;
            c.PowerSiid = d.PowerSiid;
            c.PowerPiid = d.PowerPiid;
        }
        if (d.WaterHeaterSchema is not { } s) return;

        if (s.HasTargetTemp)
        {
            (c.Steppers ??= new()).Add(new FloorPlanControlSlider
            {
                Key = "targetTemp",
                Label = "水温",
                Value = Math.Clamp(d.WaterHeaterTargetTemp, s.TempMin, s.TempMax),
                Min = s.TempMin,
                Max = s.TempMax,
                Step = s.TempStep > 0 ? s.TempStep : 1,
                Unit = "℃",
                Siid = s.TempSiid,
                Piid = s.TempPiid,
            });
        }
        if (s.HasModes)
        {
            (c.Chips ??= new()).Add(new FloorPlanControlChips
            {
                Key = "mode",
                Label = "模式",
                Value = d.WaterHeaterMode,
                Siid = s.ModeSiid,
                Piid = s.ModePiid,
                Options = ToControlOptions(s.Modes),
            });
        }
    }

    private static void FillAirerControl(FloorPlanDeviceControl c, MijiaDevice d)
    {
        if (!d.HasAirerPanel)
        {
            c.StatusText = "设备暂不支持升降控制";
            return;
        }
        c.Actions = new List<FloorPlanControlAction>
        {
            new() { Key = "up", Label = "上升" },
            new() { Key = "pause", Label = "暂停" },
            new() { Key = "down", Label = "下降" },
        };
    }

    private static List<FloorPlanControlOption> ToControlOptions(IEnumerable<AcOptionItem> items) =>
        items.Select(o => new FloorPlanControlOption { Value = o.Value, Label = o.Label }).ToList();

    /// <summary>
    /// 快捷面板打开时按真机回读一次（能力控件 + 控制器自定义属性控件）。
    /// </summary>
    public async Task RefreshFloorPlanControlAsync(FloorPlanDocument.DeviceDto panelDevice)
    {
        if (panelDevice is null) return;
        await RefreshFloorPlanControlAsync(panelDevice.BoundDids);
        await RefreshFloorPlanCustomPropsAsync(panelDevice);
    }

    /// <summary>读回自定义面板里 prop 控件的当前值，供 BuildFloorPlanControl 回填滑杆位置和开关态。</summary>
    private async Task RefreshFloorPlanCustomPropsAsync(FloorPlanDocument.DeviceDto panelDevice)
    {
        if (_client is not { } client) return;
        var items = panelDevice.PanelItems?
            .Where(i => string.Equals(i.Source, "prop", StringComparison.Ordinal) && i.Siid > 0 && i.Piid > 0)
            .ToList();
        if (items is not { Count: > 0 }) return;

        var query = new List<(string Did, int Siid, int Piid)>();
        foreach (var d in ResolvePlanDevices(panelDevice.BoundDids))
        {
            if (!d.IsOnline) continue;
            foreach (var item in items)
            {
                if (d.Spec is { } spec && spec.FindProp(item.Siid, item.Piid) is not { Writable: true }) continue;
                query.Add((d.TargetDid, item.Siid, item.Piid));
            }
        }
        query = query.Distinct().ToList();
        if (query.Count == 0) return;

        try
        {
            var map = await client.ReadPropsAsync(query);
            if (map.Count == 0) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var kv in map)
                {
                    if (kv.Value is null) continue;
                    _floorPlanPropValues[FloorPlanPropValueKey(kv.Key.Did, kv.Key.Siid, kv.Key.Piid)] =
                        FloorPlanRawToNumber(kv.Value);
                }
            });
        }
        catch (Exception ex)
        {
            Log($"读取自定义面板属性失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 快捷面板打开时按真机回读一次：亮度 / 色温 / 空调温度模式风速 / 风扇档位 / 浴霸 / 晾衣架 / 热水器。
    /// 这些读数平时并非每拍都轮询，点开面板现读一次，面板显示的就是真机当前值。
    /// </summary>
    public async Task RefreshFloorPlanControlAsync(IReadOnlyList<string>? dids)
    {
        if (_client is not { } client) return;

        foreach (var d in ResolvePlanDevices(dids))
        {
            if (!d.IsOnline) continue;
            // 第三方设备的规格 / 控制参数 / 状态都由本机品牌客户端维护，云端的规格与空调回读对它们只会拿到空
            if (ThirdPartyHub.Instance.Handles(d.Did)) continue;
            try
            {
                if (d.Spec == null)
                {
                    var spec = await DeviceSpecService.GetAsync(client, d);
                    if (spec != null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            d.ApplySpec(spec);
                            NormalizeLightRange(d);
                        });
                    }
                }

                if (d.IsAc && d.AcSchema is not { Valid: true })
                {
                    var schema = await MijiaSpecService.GetAcSchemaAsync(d.SpecType);
                    await Dispatcher.UIThread.InvokeAsync(() => d.AcSchema = schema);
                }

                if (d.ShowLightPanel)
                {
                    var st = await client.GetLightStateAsync(d.TargetDid, d.LightSchema);
                    if (st != null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (st.Brightness is { } b && d.LightSchema?.HasBrightness != false) d.Brightness = b;
                            if (st.ColorTemp is { } ct && d.LightSchema?.HasColorTemp != false) d.ColorTemp = ct;
                            d.LightMode = st.Mode;
                        });
                    }
                }
                else if (d.IsAc && d.AcSchema is { Valid: true } ac)
                {
                    var st = await client.GetAcStateAsync(d.TargetDid, ac);
                    if (st != null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            d.AcMode = st.Mode;
                            d.AcTargetTemp = st.TargetTemp;
                            d.AcFanLevel = st.FanLevel;
                        });
                    }
                }

                if (d.HasFanPanel && d.FanSchema is { Valid: true } fs)
                    await ReadFanStatesForFloorPlanAsync(client, d, fs);

                var query = new List<(string Did, int Siid, int Piid)>();
                if (d.IsBathHeater && d.BathSchema is { } bath)
                    foreach (var (siid, piid) in bath.PollKeys()) query.Add((d.TargetDid, siid, piid));
                if (d.AirerSchema is { } airer)
                {
                    if (airer.HasPosition) query.Add((d.TargetDid, airer.PositionSiid, airer.PositionPiid));
                    if (airer.HasTarget) query.Add((d.TargetDid, airer.TargetSiid, airer.TargetPiid));
                }
                if (d.WaterHeaterSchema is { } heater)
                {
                    if (heater.HasTargetTemp) query.Add((d.TargetDid, heater.TempSiid, heater.TempPiid));
                    if (heater.HasModes) query.Add((d.TargetDid, heater.ModeSiid, heater.ModePiid));
                }
                if (query.Count > 0)
                {
                    var map = await client.ReadPropsAsync(query.Distinct().ToList());
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        d.ApplyBathStates(map);
                        d.ApplyAirerStates(map);
                        d.ApplyWaterHeaterStates(map);
                    });
                }
            }
            catch (Exception ex)
            {
                Log($"读取 {d.Name} 快捷控制状态失败：{ex.Message}");
            }
        }
        UpdateStats();
    }

    private async Task ReadFanStatesForFloorPlanAsync(MijiaClient client, MijiaDevice device, FanControlSchema schema)
    {
        var query = new List<(string Did, int Siid, int Piid)>();
        if (schema.LevelPiid > 0) query.Add((device.TargetDid, schema.LevelSiid, schema.LevelPiid));
        if (schema.HasSpeed) query.Add((device.TargetDid, schema.SpeedSiid, schema.SpeedPiid));
        if (schema.ModePiid > 0) query.Add((device.TargetDid, schema.ModeSiid, schema.ModePiid));
        if (schema.HasOn) query.Add((device.TargetDid, schema.OnSiid, schema.OnPiid));
        if (query.Count == 0) return;

        var map = await client.ReadPropsAsync(query);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (schema.LevelPiid > 0 && map.TryGetValue((device.TargetDid, schema.LevelSiid, schema.LevelPiid), out var lv) && lv != null)
                device.FanLevel = (int)Math.Round(ToDouble(lv));
            if (schema.HasSpeed && map.TryGetValue((device.TargetDid, schema.SpeedSiid, schema.SpeedPiid), out var sp) && sp != null)
                device.FanSpeed = (int)Math.Round(ToDouble(sp));
            if (schema.ModePiid > 0 && map.TryGetValue((device.TargetDid, schema.ModeSiid, schema.ModePiid), out var mv) && mv != null)
                device.FanMode = ToInt(mv);
            if (schema.HasOn && map.TryGetValue((device.TargetDid, schema.OnSiid, schema.OnPiid), out var ov))
                device.FanOn = ov is true;
        });
    }

    /// <summary>
    /// 快捷面板一步控制：power 走原有的批量电源下发，其余动作按真机规格逐台执行。
    /// 任意一台失败都返回 false，网页据此把乐观更新的值退回。
    /// </summary>
    public async Task<bool> ApplyFloorPlanControlAsync(
        IReadOnlyList<string>? dids,
        string action,
        double number,
        bool flag,
        string? text)
    {
        if (_client == null) return false;
        var devices = ResolvePlanDevices(dids);
        if (devices.Count == 0) return false;
        if (action == "power") return await SetDevicesPowerAsync(dids!, flag);

        var ok = true;
        foreach (var d in devices)
        {
            if (!d.IsOnline)
            {
                Log($"{d.Name} 离线，户型指令未下发");
                ok = false;
                continue;
            }
            // 浴霸功能键自己按单键忙标记挡重复点击，这里不替它占设备的 IsBusy
            var managesBusy = action != "function";
            if (managesBusy)
            {
                if (d.IsBusy) continue;
                d.IsBusy = true;
            }
            d.PendingUntilMs = Environment.TickCount64 + SuppressMs;
            try
            {
                if (!await ApplyDeviceControlAsync(d, action, number, text)) ok = false;
            }
            catch (Exception ex)
            {
                Log($"户型控制失败（{d.Name}）：{ex.Message}");
                ok = false;
            }
            finally
            {
                if (managesBusy) d.IsBusy = false;
            }
        }

        UpdateStats();
        return ok;
    }

    private async Task<bool> ApplyDeviceControlAsync(MijiaDevice d, string action, double number, string? text)
    {
        if (_client is not { } client) return false;

        if (action.StartsWith(FloorPlanPropActionPrefix, StringComparison.Ordinal))
            return await ApplyFloorPlanPropAsync(client, d, action, number);

        switch (action)
        {
            case "brightness":
            {
                if (d.LightSchema?.HasBrightness == false) return false;
                var next = (int)Math.Round(Math.Clamp(number, d.BrightnessMin, d.BrightnessMax));
                var prev = d.Brightness;
                d.Brightness = next;
                try
                {
                    await client.SetLightBrightnessAsync(d.TargetDid, next, d.LightSchema);
                    Log($"{d.Name} 亮度 → {next}%");
                    return true;
                }
                catch
                {
                    d.Brightness = prev;
                    throw;
                }
            }
            case "colorTemp":
            {
                if (!d.HasColorTemp) return false;
                var schema = d.LightSchema;
                var next = (int)Math.Round(Math.Clamp(number, d.ColorTempMin, d.ColorTempMax));
                var prev = d.ColorTemp;
                // 灯停在预设场景里时写色温不生效：先把模式拨回可调色温档
                if (schema is { ResetModeValue: >= 0, ModePiid: > 0 } && d.LightMode != schema.ResetModeValue)
                {
                    await client.SetPropAsync(d.TargetDid, schema.ModeSiid, schema.ModePiid, schema.ResetModeValue);
                    d.LightMode = schema.ResetModeValue;
                }
                d.ColorTemp = next;
                try
                {
                    await client.SetLightColorTempAsync(d.TargetDid, next, schema, d.ColorTempMin, d.ColorTempMax);
                    Log($"{d.Name} 色温 → {next}K");
                    return true;
                }
                catch (Exception ex)
                {
                    // 自定义量程越界时按设备规格夹一次重试（与抽屉里同一套兜底），夹成功就停在真机端点
                    var failures = new List<string>();
                    if (await TryClampColorTempAsync(client, d, schema, ex, failures)) return true;
                    d.ColorTemp = prev;
                    throw;
                }
            }
            case "targetTemp":
            {
                if (d.IsAc && d.AcSchema is { Valid: true } ac)
                {
                    var step = ac.TempStep > 0 ? ac.TempStep : 1;
                    var next = Math.Clamp(Math.Round(number / step) * step, ac.TempMin, ac.TempMax);
                    var prev = d.AcTargetTemp;
                    d.AcTargetTemp = next;
                    try
                    {
                        await client.SetAcTargetTempAsync(d.TargetDid, ac.TempSiid, ac.TempPiid, next, ac);
                        Log($"{d.Name} 温度 → {next:0.#}℃");
                        return true;
                    }
                    catch
                    {
                        d.AcTargetTemp = prev;
                        throw;
                    }
                }
                if (d.IsBathHeater && d.BathSchema is { HasTargetTemp: true } bath)
                {
                    var step = bath.TargetTempStep > 0 ? bath.TargetTempStep : 1;
                    var next = Math.Clamp(Math.Round(number / step) * step, bath.TargetTempMin, bath.TargetTempMax);
                    var prev = d.BathTargetTemp;
                    d.BathTargetTemp = next;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, bath.TargetTempSiid, bath.TargetTempPiid, next);
                        Log($"{d.Name} 取暖温度 → {next:0.#}℃");
                        return true;
                    }
                    catch
                    {
                        d.BathTargetTemp = prev;
                        throw;
                    }
                }
                if (d.IsWaterHeater && d.WaterHeaterSchema is { HasTargetTemp: true } wh)
                {
                    var step = wh.TempStep > 0 ? wh.TempStep : 1;
                    var next = Math.Clamp(Math.Round(number / step) * step, wh.TempMin, wh.TempMax);
                    var prev = d.WaterHeaterTargetTemp;
                    d.WaterHeaterTargetTemp = next;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, wh.TempSiid, wh.TempPiid, (int)Math.Round(next));
                        Log($"{d.Name} 水温 → {next:0.#}℃");
                        return true;
                    }
                    catch
                    {
                        d.WaterHeaterTargetTemp = prev;
                        throw;
                    }
                }
                return false;
            }
            case "mode":
            {
                var mode = (int)Math.Round(number);
                if (d.IsAc && d.AcSchema is { Valid: true } ac)
                {
                    var prev = d.AcMode;
                    d.AcMode = mode;
                    try
                    {
                        await client.SetAcModeAsync(d.TargetDid, ac.ModeSiid, ac.ModePiid, mode);
                        Log($"{d.Name} 模式 → {ControlOptionLabel(ac.Modes, mode, "模式")}");
                        return true;
                    }
                    catch
                    {
                        d.AcMode = prev;
                        throw;
                    }
                }
                if (d.IsWaterHeater && d.WaterHeaterSchema is { HasModes: true } wh)
                {
                    var prev = d.WaterHeaterMode;
                    d.WaterHeaterMode = mode;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, wh.ModeSiid, wh.ModePiid, mode);
                        Log($"{d.Name} 模式 → {ControlOptionLabel(wh.Modes, mode, "模式")}");
                        return true;
                    }
                    catch
                    {
                        d.WaterHeaterMode = prev;
                        throw;
                    }
                }
                if (d.FanSchema is { HasModes: true } fs)
                {
                    var prev = d.FanMode;
                    d.FanMode = mode;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, fs.ModeSiid, fs.ModePiid, mode);
                        Log($"{d.Name} 模式 → {ControlOptionLabel(fs.Modes, mode, "模式")}");
                        return true;
                    }
                    catch
                    {
                        d.FanMode = prev;
                        throw;
                    }
                }
                return false;
            }
            case "fan":
            {
                if (d.IsAc && d.AcSchema is { Valid: true } ac)
                {
                    var level = (int)Math.Round(number);
                    var prev = d.AcFanLevel;
                    d.AcFanLevel = level;
                    try
                    {
                        await client.SetAcFanLevelAsync(d.TargetDid, ac.FanSiid, ac.FanPiid, level);
                        Log($"{d.Name} 风速 → {ControlOptionLabel(ac.Fans, level, "档")}");
                        return true;
                    }
                    catch
                    {
                        d.AcFanLevel = prev;
                        throw;
                    }
                }
                return false;
            }
            case "level":
            {
                if (d.FanSchema is { Valid: true } fs && fs.LevelPiid > 0)
                {
                    var level = (int)Math.Round(number);
                    var prev = d.FanLevel;
                    d.FanLevel = level;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, fs.LevelSiid, fs.LevelPiid, level);
                        Log($"{d.Name} 档位 → {ControlOptionLabel(fs.Levels, level, "档")}");
                        return true;
                    }
                    catch
                    {
                        d.FanLevel = prev;
                        throw;
                    }
                }
                return false;
            }
            case "speed":
            {
                if (d.FanSchema is { Valid: true, HasSpeed: true } fs)
                {
                    var speed = (int)Math.Round(Math.Clamp(number, fs.SpeedMin, fs.SpeedMax));
                    var prev = d.FanSpeed;
                    d.FanSpeed = speed;
                    try
                    {
                        await client.SetPropAsync(d.TargetDid, fs.SpeedSiid, fs.SpeedPiid, speed);
                        Log($"{d.Name} 风速 → {speed}");
                        return true;
                    }
                    catch
                    {
                        d.FanSpeed = prev;
                        throw;
                    }
                }
                return false;
            }
            case "function":
            {
                if (d.IsBathHeater && d.BathSchema is { } bath && !string.IsNullOrWhiteSpace(text))
                {
                    var fn = bath.Functions.FirstOrDefault(f => $"{f.Kind}:{f.Label}" == text);
                    if (fn is null) return false;
                    await ToggleBathFunctionCoreAsync(d, fn);
                    return true;
                }
                return false;
            }
            case "airer":
            {
                if (d.AirerSchema is not { Valid: true }) return false;
                var direction = text switch { "down" => 2, "up" => 1, _ => 0 };
                await SendAirerMotorCoreAsync(d, direction, direction == 1 ? "上升" : direction == 2 ? "下降" : "暂停");
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>自定义面板里直接写设备属性：action = prop:{siid}:{piid}，number 为要写入的值。</summary>
    private async Task<bool> ApplyFloorPlanPropAsync(MijiaClient client, MijiaDevice d, string action, double number)
    {
        var parts = action.Split(':');
        if (parts.Length < 3 || !int.TryParse(parts[1], out var siid) || !int.TryParse(parts[2], out var piid))
            return false;

        var prop = d.Spec?.FindProp(siid, piid);
        // 多台真机绑一起时，其中一台没有这项属性就跳过，不算失败
        if (d.Spec is not null && prop is null) return true;
        if (prop is { Writable: false }) return false;

        object value;
        if (prop?.IsBool == true)
            value = number > 0.5;
        else if (prop?.IsText == true)
            value = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (prop?.IsNumeric == true && !IsIntegerPropFormat(prop.Format))
            value = number;
        else
            value = (int)Math.Round(number);

        await client.SetPropAsync(d.TargetDid, siid, piid, value);
        _floorPlanPropValues[FloorPlanPropValueKey(d.TargetDid, siid, piid)] = number;
        Log($"{d.Name} {prop?.Desc ?? $"{siid}.{piid}"} → {number:0.##}");
        return true;
    }

    private static bool IsIntegerPropFormat(string format) =>
        format is "int" or "uint8" or "uint16" or "uint32" or "int8" or "int16" or "int32" or "int64" or "uint64";

    private static string ControlOptionLabel(IEnumerable<AcOptionItem> options, int value, string fallback)
    {
        var item = options.FirstOrDefault(o => o.Value == value);
        return string.IsNullOrWhiteSpace(item?.Label) ? $"{value}{fallback}" : item.Label!;
    }
}
