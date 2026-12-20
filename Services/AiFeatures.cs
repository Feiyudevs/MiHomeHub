// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>功能开关里的一项：key 存盘，标题与一句话说明直接展示在设置页，顺带当能力介绍。</summary>
public sealed record AiFeatureItem(string Key, string Title, string Detail);

/// <summary>功能开关的一组：组头一句话说明这一类是干什么的。</summary>
public sealed record AiFeatureGroup(string Title, string Hint, IReadOnlyList<AiFeatureItem> Items);

/// <summary>
/// AI 管家的功能开关目录：每一项都对应真实能力（工具 / 入口 / 后台提醒），关掉后真的不生效。
/// 默认全开；存盘只记关掉的项，以后新增的开关老用户升级上来也是开着的。
/// </summary>
public static class AiFeatures
{
    public const string AllowControl = "allow_control";
    public const string HomeRead = "home_read";
    public const string Vision = "vision";
    public const string CameraFrame = "camera_frame";
    public const string DeviceIdentify = "device_identify";
    public const string HomeAudit = "home_audit";
    public const string DeviceControl = "device_control";
    public const string SceneEdit = "scene_edit";
    public const string IconSearch = "icon_search";
    public const string AiDraw = "ai_draw";
    public const string ProactiveWatch = "proactive_watch";
    public const string VoiceInput = "voice_input";

    /// <summary>跟着「允许 AI 控制设备」总开关走的两个子能力：总开关关掉时它们也一并不可用。</summary>
    public static bool IsControlScoped(string key) => key is DeviceControl or SceneEdit;

    public static IReadOnlyList<AiFeatureGroup> Groups { get; } =
    [
        new("看懂家里", "只读，不改家里任何东西",
        [
            new(HomeRead, "查看设备与场景", "查设备、读实时状态、列场景与自动化"),
            new(Vision, "识图问答", "发照片或截图提问，需模型支持图片"),
            new(CameraFrame, "摄像头实时画面", "说「看看门口摄像头」，抓当前一帧来回答"),
            new(DeviceIdentify, "认设备型号", "拍铭牌或从设备详情页点「问 AI」，查型号与规格"),
            new(HomeAudit, "体检 · 简报 · 排障", "找离线、低电量、场景失效，也能排查单台故障"),
        ]),
        new("控制与场景", "改动前都会先弹确认卡，点确认才下发",
        [
            new(AllowControl, "允许 AI 控制设备", "总开关：关掉后只能查看与问答，不能改设备或场景"),
            new(DeviceControl, "控制设备与执行场景", "开关、亮度、空调、窗帘，以及执行手动场景"),
            new(SceneEdit, "创建与修改场景 / 自动化", "新建、改名、启停、增删动作，改坏可退回上一版"),
        ]),
        new("更多能力", "常驻与创作类功能",
        [
            new(IconSearch, "网上搜图换图标", "搜一屏候选图，点选后才替换原图标"),
            new(AiDraw, "AI 绘图", "在同一个窗口里写描述生成图片"),
            new(ProactiveWatch, "主动巡检提醒", "发现离线或低电量时弹托盘提醒，每天最多一次"),
            new(VoiceInput, "语音输入", "按麦克风说话变文字，需先在「语音识别」配好引擎"),
        ]),
    ];

    private static readonly IReadOnlyList<AiFeatureItem> _all =
        Groups.SelectMany(g => g.Items).ToList();

    public static IReadOnlyList<AiFeatureItem> All => _all;

    public static bool IsKnown(string? key) =>
        !string.IsNullOrEmpty(key) && _all.Any(i => string.Equals(i.Key, key, StringComparison.Ordinal));

    /// <summary>每个内置工具归哪个开关；未列出的工具不单独设开关，由总开关兜底。</summary>
    public static string? ToolFeature(string toolName) => toolName switch
    {
        "list_rooms" or "list_devices" or "get_device_state" or "get_device_states"
            or "get_device_controls" or "get_device_triggers" or "list_scenes" => HomeRead,
        "audit_home" or "diagnose_device" => HomeAudit,
        "lookup_device_model" => DeviceIdentify,
        "capture_camera_frame" => CameraFrame,
        "search_icon_from_web" => IconSearch,
        "set_power" or "set_light" or "set_ac" or "set_curtain" or "run_scene" or "run_device_action" => DeviceControl,
        "create_scene" or "create_automation" or "update_scene" => SceneEdit,
        _ => null,
    };

    /// <summary>
    /// 按开关过滤出这一轮真正下发给模型的工具：没开的能力整组不给，
    /// 模型调不到就不会去做，系统提示里也会同步改口。
    /// </summary>
    public static IReadOnlyList<AiToolSpec> FilterTools(bool allowControl, Func<string, bool> featureEnabled)
    {
        var list = new List<AiToolSpec>();
        foreach (var spec in AiHomeTools.Specs)
        {
            var feature = ToolFeature(spec.Name);
            if (feature is null || featureEnabled(feature)) list.Add(spec);
        }

        if (featureEnabled(IconSearch)) list.AddRange(AiHomeTools.IconSpecs);

        if (allowControl)
        {
            var control = featureEnabled(DeviceControl);
            var scene = featureEnabled(SceneEdit);
            foreach (var spec in AiHomeTools.WriteSpecs)
            {
                var feature = ToolFeature(spec.Name);
                var on = feature switch
                {
                    DeviceControl => control,
                    SceneEdit => scene,
                    _ => true,
                };
                if (on) list.Add(spec);
            }

            // 选择卡只为控制设备 / 建改场景服务：两样都关了就不用再问用户
            if (control || scene) list.AddRange(AiHomeTools.InteractiveSpecs);
        }

        return list;
    }
}