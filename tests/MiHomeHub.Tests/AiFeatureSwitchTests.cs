// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

public class AiFeatureSwitchTests
{
    private static Func<string, bool> Only(params string[] on) =>
        key => on.Contains(key, StringComparer.Ordinal);

    [Fact]
    public void Catalog_ListsEverySwitchWithCopyAndUniqueKeys()
    {
        var items = AiFeatures.All;
        Assert.NotEmpty(items);
        Assert.Equal(items.Count, items.Select(i => i.Key).Distinct().Count());
        Assert.Equal(items.Count, items.Select(i => i.Title).Distinct().Count());
        Assert.All(AiFeatures.Groups, g =>
        {
            Assert.False(string.IsNullOrWhiteSpace(g.Title));
            Assert.False(string.IsNullOrWhiteSpace(g.Hint));
            Assert.NotEmpty(g.Items);
        });
        Assert.All(items, i =>
        {
            Assert.True(AiFeatures.IsKnown(i.Key));
            Assert.False(string.IsNullOrWhiteSpace(i.Title));
            Assert.False(string.IsNullOrWhiteSpace(i.Detail));
        });
    }

    [Fact]
    public void EveryHomeTool_BelongsToAFeatureExceptAskSelect()
    {
        var names = AiHomeTools.Specs.Concat(AiHomeTools.IconSpecs)
            .Concat(AiHomeTools.WriteSpecs).Concat(AiHomeTools.InteractiveSpecs)
            .Select(s => s.Name).ToList();

        foreach (var name in names)
        {
            if (name == "ask_user_select") continue;
            var feature = AiFeatures.ToolFeature(name);
            Assert.NotNull(feature);
            Assert.True(AiFeatures.IsKnown(feature), $"{name} 归到了不存在的开关 {feature}");
        }
    }

    [Fact]
    public void FilterTools_AllOn_IncludesEverything()
    {
        var all = AiFeatures.FilterTools(true, _ => true);
        var names = all.Select(t => t.Name).ToList();
        Assert.Contains("set_power", names);
        Assert.Contains("create_scene", names);
        Assert.Contains("ask_user_select", names);
        Assert.Contains("capture_camera_frame", names);
        Assert.Contains("search_icon_from_web", names);
        Assert.Contains("audit_home", names);
    }

    [Fact]
    public void FilterTools_AllOff_KeepsOnlyGeneralTools()
    {
        // 家里功能全关也不影响日常对话：读链接这类通用工具始终下发
        Assert.Equal(["read_link"], AiFeatures.FilterTools(true, _ => false).Select(t => t.Name));
        Assert.Equal(["read_link"], AiFeatures.FilterTools(false, _ => false).Select(t => t.Name));
    }

    [Fact]
    public void GeneralTools_AreNotGatedByHomeSwitches()
    {
        Assert.Contains(AiHomeTools.GeneralSpecs, s => s.Name == "read_link");
        Assert.Null(AiFeatures.ToolFeature("read_link"));
        Assert.Contains("read_link", AiFeatures.FilterTools(false, k => k == AiFeatures.HomeRead).Select(t => t.Name));
    }

    [Fact]
    public void FilterTools_ControlOff_DropsWriteToolsButKeepsReadAndIcon()
    {
        var names = AiFeatures.FilterTools(false, _ => true).Select(t => t.Name).ToList();
        Assert.Contains("list_devices", names);
        Assert.Contains("search_icon_from_web", names);
        Assert.DoesNotContain("set_power", names);
        Assert.DoesNotContain("create_scene", names);
        Assert.DoesNotContain("ask_user_select", names);
    }

    [Fact]
    public void FilterTools_DeviceControlOff_DropsControlButKeepsSceneEditing()
    {
        var names = AiFeatures.FilterTools(true, Only(AiFeatures.SceneEdit)).Select(t => t.Name).ToList();
        Assert.DoesNotContain("set_power", names);
        Assert.DoesNotContain("set_light", names);
        Assert.DoesNotContain("run_scene", names);
        Assert.Contains("create_scene", names);
        Assert.Contains("update_scene", names);
        Assert.Contains("ask_user_select", names);
    }

    [Fact]
    public void FilterTools_SceneEditOff_DropsSceneToolsButKeepsControl()
    {
        var names = AiFeatures.FilterTools(true, Only(AiFeatures.DeviceControl)).Select(t => t.Name).ToList();
        Assert.Contains("set_power", names);
        Assert.Contains("run_scene", names);
        Assert.DoesNotContain("create_scene", names);
        Assert.DoesNotContain("create_automation", names);
        Assert.DoesNotContain("update_scene", names);
        Assert.Contains("ask_user_select", names);
    }

    [Fact]
    public void FilterTools_BothControlAndSceneOff_DropsAskUserSelectToo()
    {
        var names = AiFeatures.FilterTools(true, Only(AiFeatures.HomeRead)).Select(t => t.Name).ToList();
        Assert.Contains("list_devices", names);
        Assert.DoesNotContain("ask_user_select", names);
        Assert.DoesNotContain("set_power", names);
        Assert.DoesNotContain("create_scene", names);
    }

    [Fact]
    public void FilterTools_SingleFeatureOff_RemovesOnlyItsTools()
    {
        var noCamera = AiFeatures.FilterTools(true, k => k != AiFeatures.CameraFrame).Select(t => t.Name).ToList();
        Assert.DoesNotContain("capture_camera_frame", noCamera);
        Assert.DoesNotContain("ptz_camera", noCamera);
        Assert.Contains("lookup_device_model", noCamera);

        var noAudit = AiFeatures.FilterTools(true, k => k != AiFeatures.HomeAudit).Select(t => t.Name).ToList();
        Assert.DoesNotContain("audit_home", noAudit);
        Assert.DoesNotContain("diagnose_device", noAudit);
        Assert.Contains("capture_camera_frame", noAudit);
        Assert.Contains("ptz_camera", noAudit);

        var noIcon = AiFeatures.FilterTools(true, k => k != AiFeatures.IconSearch).Select(t => t.Name).ToList();
        Assert.DoesNotContain("search_icon_from_web", noIcon);

        var noIdentify = AiFeatures.FilterTools(true, k => k != AiFeatures.DeviceIdentify).Select(t => t.Name).ToList();
        Assert.DoesNotContain("lookup_device_model", noIdentify);
    }

    [Fact]
    public void SystemPrompt_ReflectsClosedSwitches()
    {
        var snapshot = new AiHomeSnapshot("测试之家", [new MijiaDevice
        {
            Did = "did-study-light",
            Name = "书房吸顶灯",
            RoomName = "书房",
            Model = "xiaomi.light.test",
            IsOnline = true,
        }], []) { HomeId = "home-1" };

        // 默认全开：工具名与控制说明都在
        var full = AiChatVm.BuildSystemPrompt(snapshot, _ => true, allowControl: true);
        Assert.Contains("search_icon_from_web", full);
        Assert.Contains("audit_home", full);
        Assert.Contains("create_scene", full);

        // 关掉找图、体检、摄像头、识图：对应段落与工具名消失，并写明「被关闭了」
        var slim = AiChatVm.BuildSystemPrompt(snapshot, Only(AiFeatures.HomeRead), allowControl: true);
        Assert.DoesNotContain("search_icon_from_web", slim);
        Assert.DoesNotContain("audit_home", slim);
        Assert.DoesNotContain("capture_camera_frame", slim);
        Assert.DoesNotContain("【场景体检与优化】", slim);
        Assert.Contains("用户关闭了这些功能", slim);
        Assert.Contains("AI 管家设置 → AI能力里关闭", slim);

        // 总开关关掉：写工具相关说明全部消失
        var readOnly = AiChatVm.BuildSystemPrompt(snapshot, _ => true, allowControl: false);
        Assert.DoesNotContain("create_scene", readOnly);
        Assert.DoesNotContain("【新建 / 修改场景与自动化】", readOnly);
        Assert.Contains("允许控制设备", readOnly);

        // 仅关掉场景编辑：不出现新建 / 修改场景段落，但控制说明还在
        var noScene = AiChatVm.BuildSystemPrompt(snapshot, Only(AiFeatures.DeviceControl, AiFeatures.HomeRead), allowControl: true);
        Assert.DoesNotContain("【新建 / 修改场景与自动化】", noScene);
        Assert.Contains("控制单台设备", noScene);
        Assert.Contains("创建与修改场景 / 自动化", noScene);
    }
}