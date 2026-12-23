// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 全屋智能助手的「听懂人话」规则：
/// 同义灯名能对上、没点名灯时列出房间全部灯让用户选、点名了几台设备就不许漏台、
/// 确认按钮按动作换字（创建 / 保存 / 执行）。
/// </summary>
public class AiHomeAssistantTests
{
    private static MijiaDevice Light(string room, string name, bool online = true) => new()
    {
        Did = $"did-{room}-{name}",
        Name = name,
        RoomName = room,
        Model = "xiaomi.light.test",
        SpecType = "urn:miot-spec-v2:device:light:0000A001:1",
        IsOnline = online,
    };

    private static AiHomeSnapshot Home(params MijiaDevice[] devices) =>
        new("测试之家", devices, []) { HomeId = "home-1" };

    private static AiToolCall Call(string name, string json) => new("call-1", name, json);

    [Fact]
    public void ResolveDevices_MatchesSynonymLightNames()
    {
        var devices = new[]
        {
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯"),
            Light("客厅", "客厅吸顶灯"),
        };

        Assert.Equal("书房追光灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "射灯")).Name);
        Assert.Equal("书房吸顶灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "书房主灯")).Name);
    }

    [Fact]
    public void ResolveDevices_BindsSpokenRoomAndDeviceToExistingNames()
    {
        var devices = new[]
        {
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯"),
            Light("客厅", "客厅吸顶灯"),
            Light("主卧", "主卧灯带"),
            Light("卫生间", "卫生间吸顶灯"),
        };

        // 带「的」、同义灯名、房间别名都要能对上清单里的真实名字
        Assert.Equal("书房吸顶灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "书房的吸顶灯")).Name);
        Assert.Equal("书房吸顶灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "书房顶灯")).Name);
        Assert.Equal("主卧灯带", Assert.Single(AiHomeTools.ResolveDevices(devices, "主卧室的灯条")).Name);
        Assert.Equal("卫生间吸顶灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "厕所主灯")).Name);
        Assert.Equal("客厅吸顶灯", Assert.Single(AiHomeTools.ResolveDevices(devices, "客厅吸顶灯")).Name);
    }

    [Fact]
    public void ResolveDevices_UsesRoomFromUserTextToDisambiguate()
    {
        var devices = new[]
        {
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯"),
            Light("客厅", "客厅吸顶灯"),
        };

        var scoped = AiHomeTools.ResolveDevices(devices, "吸顶灯", "把书房的吸顶灯打开");
        Assert.Equal("书房吸顶灯", Assert.Single(scoped).Name);
        Assert.Equal(2, AiHomeTools.ResolveDevices(devices, "吸顶灯", "把吸顶灯打开").Count);
    }

    [Fact]
    public void ResolveRooms_BindsAliasesAndPartials()
    {
        var devices = new[]
        {
            Light("主卧", "主卧吸顶灯"),
            Light("客餐厅", "客餐厅灯带"),
            Light("卫生间", "卫生间吸顶灯"),
            Light("书房", "书房吸顶灯"),
        };

        Assert.Equal(["主卧"], AiHomeTools.ResolveRooms(devices, "主卧室"));
        Assert.Equal(["卫生间"], AiHomeTools.ResolveRooms(devices, "厕所"));
        Assert.Equal(["客餐厅"], AiHomeTools.ResolveRooms(devices, "餐厅"));
        Assert.Equal(["书房"], AiHomeTools.ResolveRooms(devices, "书房里"));
    }

    [Fact]
    public void PickRequest_AcceptsRoomAlias()
    {
        var home = Home(Light("主卧", "主卧吸顶灯"), Light("主卧", "主卧灯带"), Light("客厅", "客厅吸顶灯"));
        var call = Call("ask_user_select", """{"room":"主卧室"}""");

        Assert.True(AiHomeTools.TryBuildPickRequest(call, home, out var request, out var error), error);
        Assert.Equal(["主卧吸顶灯", "主卧灯带"],
            request!.Options.Select(o => o.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void PickRequest_RoomListsEveryLightWithState()
    {
        var home = Home(
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯", online: false),
            Light("客厅", "客厅吸顶灯"));
        var call = Call("ask_user_select", """{"title":"书房里要控制哪些灯？","room":"书房"}""");

        Assert.True(AiHomeTools.TryBuildPickRequest(call, home, out var request, out var error), error);
        Assert.NotNull(request);
        Assert.True(request!.Multi);
        Assert.Equal("书房里要控制哪些灯？", request.Title);
        Assert.Equal(["书房吸顶灯", "书房追光灯"], request.Options.Select(o => o.Name).ToArray());
        Assert.Contains("离线", request.Options[1].Detail);
    }

    [Fact]
    public void PickRequest_SupportsSingleSelectAndExplicitDevices()
    {
        var home = Home(Light("书房", "书房吸顶灯"), Light("书房", "书房追光灯"));

        var single = Call("ask_user_select", """{"room":"书房","multi":false}""");
        Assert.True(AiHomeTools.TryBuildPickRequest(single, home, out var singleRequest, out _));
        Assert.False(singleRequest!.Multi);
        Assert.Contains("书房", singleRequest.Title);

        var explicitCall = Call("ask_user_select", """{"devices":["追光灯"],"title":"选一盏"}""");
        Assert.True(AiHomeTools.TryBuildPickRequest(explicitCall, home, out var explicitRequest, out _));
        Assert.Equal("书房追光灯", Assert.Single(explicitRequest!.Options).Name);
    }

    [Fact]
    public void PickRequest_UnknownRoomFailsWithReason()
    {
        var home = Home(Light("书房", "书房吸顶灯"));
        var call = Call("ask_user_select", """{"room":"厨房"}""");

        Assert.False(AiHomeTools.TryBuildPickRequest(call, home, out _, out var error));
        Assert.Contains("厨房", error);
    }

    [Fact]
    public void PickRequest_CustomOptions_SupportSingleMultiAndInput()
    {
        var home = Home(Light("书房", "书房吸顶灯"));
        var call = Call("ask_user_select",
            """{"title":"书房吸顶灯每天几点自动关？","options":["22:00","23:00",{"label":"00:00","detail":"次日零点"}],"multi":false,"input":true,"input_hint":"其他时间，如 22:30"}""");

        Assert.True(AiHomeTools.TryBuildPickRequest(call, home, out var request, out var error), error);
        Assert.NotNull(request);
        Assert.Equal("书房吸顶灯每天几点自动关？", request!.Title);
        Assert.False(request.Multi);
        Assert.True(request.AllowInput);
        Assert.Equal("其他时间，如 22:30", request.InputHint);
        Assert.Equal(["22:00", "23:00", "00:00"], request.Options.Select(o => o.Label).ToArray());
        Assert.Equal("次日零点", request.Options[2].Detail);
    }

    [Fact]
    public void PickRequest_InputOnlyQuestion_NeedsTitle()
    {
        var home = Home();

        var ok = Call("ask_user_select", """{"title":"这条自动化叫什么名字？","input":true}""");
        Assert.True(AiHomeTools.TryBuildPickRequest(ok, home, out var request, out var error), error);
        Assert.Empty(request!.Options);
        Assert.True(request.AllowInput);
        Assert.NotEmpty(request.InputHint);

        var hintOnly = Call("ask_user_select", """{"title":"几点关灯？","input_hint":"如 22:30"}""");
        Assert.True(AiHomeTools.TryBuildPickRequest(hintOnly, home, out var hinted, out _));
        Assert.True(hinted!.AllowInput);

        var missingTitle = Call("ask_user_select", """{"input":true}""");
        Assert.False(AiHomeTools.TryBuildPickRequest(missingTitle, home, out _, out var missingError));
        Assert.Contains("title", missingError);

        var nothing = Call("ask_user_select", """{"title":"怎么选？"}""");
        Assert.False(AiHomeTools.TryBuildPickRequest(nothing, home, out _, out var nothingError));
        Assert.Contains("options", nothingError);
    }

    [Fact]
    public void PickBubble_AcceptsInputOrSelection_AndLabelsConfirm()
    {
        var bubble = new AiBubble { Kind = "pick" };
        Assert.False(bubble.ShowPickInput);
        Assert.False(bubble.CanPickConfirm);

        bubble.PickAllowInput = true;
        Assert.True(bubble.ShowPickInput);
        Assert.False(bubble.CanPickConfirm);
        Assert.Equal("确定", bubble.PickConfirmLabel);

        bubble.PickInputText = "22:30";
        Assert.True(bubble.CanPickConfirm);
        bubble.PickInputText = "   ";
        Assert.False(bubble.CanPickConfirm);

        bubble.PickMulti = true;
        bubble.PickOptions =
        [
            new MiHomeHub.ViewModels.AiPickOption { Name = "22:00", Label = "22:00", IsSelected = true },
            new MiHomeHub.ViewModels.AiPickOption { Name = "23:00", Label = "23:00" },
        ];
        Assert.True(bubble.CanPickConfirm);
        Assert.Equal("下一步", bubble.PickConfirmLabel);

        bubble.PickMulti = false;
        Assert.Equal("确定", bubble.PickConfirmLabel);
    }

    [Fact]
    public void SystemPrompt_AsksUserWhenUnclear()
    {
        var home = Home(Light("书房", "书房吸顶灯"));
        var prompt = AiChatVm.BuildSystemPrompt(home);

        Assert.Contains("拿不准就问", prompt);
        Assert.Contains("multi:false", prompt);
        Assert.Contains("input:true", prompt);
        Assert.Contains("options", prompt);
    }

    [Fact]
    public void DroppedDevice_IsDetectedWhenActionOnlyCoversOneLight()
    {
        var home = Home(Light("书房", "书房吸顶灯"), Light("书房", "书房追光灯"));
        var ctx = new AiToolContext
        {
            Snapshot = home,
            Client = () => null,
            UserText = "帮我创建一个手动场景，点击后可以切换打开/关闭书房的吸顶灯和追光灯开关状态",
        };

        var onlySpot = new JsonArray(new JsonObject { ["kind"] = "toggle", ["device"] = "书房追光灯" });
        var dropped = AiHomeTools.FindDroppedMentionedDevices(onlySpot, ctx);
        Assert.Single(dropped);
        Assert.Contains("吸顶灯", dropped[0]);

        var both = new JsonArray(
            new JsonObject { ["kind"] = "toggle", ["device"] = "书房追光灯" },
            new JsonObject { ["kind"] = "toggle", ["device"] = "书房吸顶灯" });
        Assert.Empty(AiHomeTools.FindDroppedMentionedDevices(both, ctx));
    }

    [Fact]
    public void ConfirmWording_UsesCreateForNewScenes()
    {
        var create = new AiWritePlan(Call("create_scene", "{}"), "手动场景「书房灯切换」", null, _ => null!);
        var update = new AiWritePlan(Call("update_scene", "{}"), "场景「书房灯切换」", null, _ => null!);
        var control = new AiWritePlan(Call("set_light", "{}"), "书房吸顶灯 · 开", null, _ => null!);

        Assert.Equal(("创建", "将创建"), AiChatVm.ConfirmWording([create]));
        Assert.Equal(("保存", "将修改"), AiChatVm.ConfirmWording([update]));
        Assert.Equal(("执行", "将执行"), AiChatVm.ConfirmWording([control]));
    }

    [Fact]
    public void SystemPrompt_TeachesSelectionAndNoDroppedDevices()
    {
        var home = Home(Light("书房", "书房吸顶灯"), Light("书房", "书房追光灯"));
        var prompt = AiChatVm.BuildSystemPrompt(home);

        Assert.Contains("ask_user_select", prompt);
        Assert.Contains("一台都不能漏", prompt);
        Assert.Contains("吸顶灯加追光灯", prompt);
        Assert.Contains("书房吸顶灯", prompt);
        Assert.Contains("audit_home", prompt);
        Assert.Contains("diagnose_device", prompt);
    }

    private static MijiaDevice BatteryLight(string room, string name, int battery)
    {
        var device = Light(room, name);
        device.Consumables.Add(new ConsumableState
        {
            Siid = 1,
            Piid = 2,
            Desc = "电量",
            IsBattery = true,
            Percent = battery,
        });
        return device;
    }

    private static MijiaScene Scene(string name, bool automation, bool enabled,
        params (string Did, string Device)[] actions)
    {
        var scene = new MijiaScene
        {
            SceneId = "scene-" + name,
            Name = name,
            IsAutomation = automation,
            Enable = enabled,
        };
        var group = new SceneActionGroup();
        foreach (var (did, deviceName) in actions)
        {
            group.Actions.Add(new SceneActionItem
            {
                Name = "开",
                Type = 0,
                Payload = new SceneActionPayload
                {
                    Command = "set",
                    CommandType = "开",
                    DeviceName = deviceName,
                    Did = did,
                },
            });
        }
        scene.Action = group;
        return scene;
    }

    [Fact]
    public void AuditHome_FindsDeviceAndSceneProblems()
    {
        var devices = new[]
        {
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯", online: false),
            BatteryLight("主卧", "主卧灯带", 15),
            Light("客厅", "客厅吸顶灯"),
        };
        var scenes = new[]
        {
            Scene("书房灯", false, true, ("did-书房-书房吸顶灯", "书房吸顶灯"), ("gone", "书房旧灯")),
            Scene("睡前关灯", false, true, ("did-书房-书房吸顶灯", "书房吸顶灯")),
            Scene("晚安关灯", false, true, ("did-书房-书房吸顶灯", "书房吸顶灯")),
            Scene("空场景", false, true),
            Scene("定时关灯", true, false, ("did-客厅-客厅吸顶灯", "客厅吸顶灯")),
            Scene("观影模式", false, true, ("did-书房-书房追光灯", "书房追光灯")),
        };
        var snapshot = new AiHomeSnapshot("测试之家", devices, scenes) { HomeId = "home-1" };

        var findings = HomeAudit.Analyze(snapshot);

        Assert.Contains(findings, f => f.Title.Contains("1 台设备离线") && f.Detail.Contains("书房追光灯"));
        Assert.Contains(findings, f => f.Title.Contains("偏低") && f.Detail.Contains("15%"));
        Assert.Contains(findings, f => f.Title.Contains("场景「书房灯」引用了不存在的设备") && f.Detail.Contains("书房旧灯"));
        Assert.Contains(findings, f => f.Title.Contains("空场景") && f.Title.Contains("没有动作"));
        Assert.Contains(findings, f => f.Title.Contains("睡前关灯") && f.Title.Contains("晚安关灯") && f.Title.Contains("几乎一样"));
        Assert.Contains(findings, f => f.Title.Contains("停用状态") && f.Detail.Contains("定时关灯"));
        Assert.Contains(findings, f => f.Title.Contains("场景步骤用到离线设备") && f.Detail.Contains("观影模式"));
        Assert.Contains(findings, f => f.Title.Contains("没有出现在任何场景") && f.Detail.Contains("主卧灯带"));
    }

    [Fact]
    public void WatchDevices_ReportsOfflineAndLowBattery()
    {
        var devices = new[]
        {
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯", online: false),
            BatteryLight("主卧", "主卧灯带", 15),
        };

        var findings = HomeAudit.WatchDevices(devices);

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Title.Contains("离线") && f.Detail.Contains("书房追光灯"));
        Assert.Contains(findings, f => f.Title.Contains("偏低") && f.Detail.Contains("15%"));
    }

    [Fact]
    public async Task DiagnoseDevice_ReturnsHintsAndRoomPeers()
    {
        var home = Home(
            Light("书房", "书房吸顶灯"),
            Light("书房", "书房追光灯", online: false),
            Light("客厅", "客厅吸顶灯"));
        var ctx = new AiToolContext { Snapshot = home, Client = () => null };

        var offline = await AiHomeTools.ExecuteAsync(
            Call("diagnose_device", """{"name":"书房追光灯"}"""), ctx);
        Assert.True(offline.Ok);
        Assert.Contains("\"online\":false", offline.Content);
        Assert.Contains("同房间其他设备在线", offline.Content);
        Assert.Contains("没有任何场景/自动化引用", offline.Content);

        var online = await AiHomeTools.ExecuteAsync(
            Call("diagnose_device", """{"name":"书房吸顶灯"}"""), ctx);
        Assert.True(online.Ok);
        Assert.Contains("设备在线", online.Content);
    }

    [Fact]
    public void CapabilityGuide_CoversWhatItCanDoAndHardLimits()
    {
        var groups = AiCapabilityGuide.Groups;
        var limits = AiCapabilityGuide.Limits;

        // 能做的事覆盖问状态、控制、建场景、体检排查四类，每条都有标题和说明
        Assert.Contains(groups, g => g.Title.Contains("看懂家里"));
        Assert.Contains(groups, g => g.Title.Contains("控制设备"));
        Assert.Contains(groups, g => g.Title.Contains("创建与修改场景"));
        Assert.Contains(groups, g => g.Title.Contains("体检与故障排查"));
        Assert.All(groups.SelectMany(g => g.Items), item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Title));
            Assert.False(string.IsNullOrWhiteSpace(item.Detail));
            Assert.Equal(item.Tag.Length > 0, item.HasTag);
        });

        // 上限必须把几条硬约束写明白：不删除、门锁、语音自动化、确认卡、8 项、只读开关
        var limitText = string.Join("\n", limits.Select(l => l.Title + " " + l.Detail));
        Assert.Contains("不能删除", limitText);
        Assert.Contains("门锁", limitText);
        Assert.Contains("语音指令", limitText);
        Assert.Contains("确认", limitText);
        Assert.Contains("8 项", limitText);
        Assert.Contains("允许控制设备", limitText);

        Assert.Contains(AiCapabilityGuide.Safety, s => s.Title.Contains("密钥"));
        Assert.Contains(groups.SelectMany(g => g.Items), i => i.Title.Contains("摄像头抓帧"));
        Assert.Contains(groups.SelectMany(g => g.Items), i => i.Title.Contains("认设备型号"));
        Assert.Contains(limits, l => l.Title.Contains("MIoT 型号编码"));
    }

    [Fact]
    public async Task LookupDeviceModel_FindsLocalDeviceByModelCode()
    {
        var ac = new MijiaDevice
        {
            Did = "did-ac",
            Name = "客厅空调",
            RoomName = "客厅",
            Model = "lumi.acpartner.mcn02",
            SpecType = "urn:miot-spec-v2:device:air-conditioner:0000A004:lumi-mcn02:1",
            IsOnline = true,
        };
        var home = Home(ac);
        var ctx = new AiToolContext { Snapshot = home, Client = () => null };

        // 铭牌型号可能带空格或大小写差异：「LUMI.ACPARTNER.MCN02」也要能对上家里那台
        var hit = await AiHomeTools.ExecuteAsync(
            Call("lookup_device_model", """{"model":" LUMI.ACPARTNER.MCN02 "}"""), ctx);
        Assert.True(hit.Ok);
        Assert.Contains("\"source\":\"home\"", hit.Content);
        Assert.Contains("客厅空调", hit.Content);
        Assert.Contains("lumi.acpartner.mcn02", hit.Content);
        Assert.Contains("还没登录米家", hit.Content);

        // 只给中文名称 / 品类时，也走同一套本地解析（和说话找设备一致）
        var byName = await AiHomeTools.ExecuteAsync(
            Call("lookup_device_model", """{"query":"客厅的空调"}"""), ctx);
        Assert.True(byName.Ok);
        Assert.Contains("客厅空调", byName.Content);

        var miss = await AiHomeTools.ExecuteAsync(
            Call("lookup_device_model", """{}"""), ctx);
        Assert.False(miss.Ok);
        Assert.Contains("缺少 model 或 query", miss.Content);
    }

    [Fact]
    public void MiotModelCatalog_NormalizesAndMatchesModelCodes()
    {
        Assert.Equal("lumi.acpartner.mcn02", MiotModelCatalog.NormalizeModel(" LUMI.AcPartner_MCN02 "));
        Assert.True(AiHomeTools.ModelMatches("lumi.acpartner.mcn02", "lumi.acpartner.mcn02"));
        Assert.True(AiHomeTools.ModelMatches("lumi.acpartner.mcn02", "lumi.acpartner"));
        Assert.False(AiHomeTools.ModelMatches("lumi.acpartner.mcn02", "xiaomi.light.test"));

        var json = """
        {"instances":[
          {"model":"lumi.plug.mmeo3","type":"urn:miot-spec-v2:device:outlet:0000A002:lumi-mmeo3:1","status":"released"},
          {"model":"lumi.plug.mmeo3","type":"urn:miot-spec-v2:device:outlet:0000A002:lumi-mmeo3:2","status":"released"},
          {"model":"","type":"urn:bad:1","status":"released"}
        ]}
        """;
        var map = MiotModelCatalog.Parse(json);
        var entry = Assert.Single(map);
        Assert.Equal("lumi.plug.mmeo3", entry.Key);
        Assert.Contains(":1", entry.Value.Type);
        Assert.Equal("lumi.plug.mmeo3", Assert.Single(MiotModelCatalog.Match(map, "lumi.plug")).Model);
    }

    [Fact]
    public void SystemPrompt_TeachesCameraFrameAndModelLookup()
    {
        var prompt = AiChatVm.BuildSystemPrompt(Home(Light("书房", "书房吸顶灯")));

        Assert.Contains("lookup_device_model", prompt);
        Assert.Contains("capture_camera_frame", prompt);
        Assert.Contains("看摄像头画面", prompt);
        Assert.Contains("设备详情页", prompt);
        Assert.Contains("铭牌", prompt);
    }

    private static MijiaDevice Camera(string room, string name, bool online = true) => new()
    {
        Did = $"did-{room}-{name}",
        Name = name,
        RoomName = room,
        Model = "xiaomi.camera.test",
        SpecType = "urn:miot-spec-v2:device:camera:0000A000:test:1",
        IsOnline = online,
    };

    [Fact]
    public async Task CaptureCameraFrame_ResolvesCameraAndHandsBackImage()
    {
        var door = Camera("玄关", "门口摄像头");
        var study = Camera("书房", "书房摄像头");
        var home = Home(door, study, Light("书房", "书房吸顶灯"));
        MijiaDevice? asked = null;
        var ctx = new AiToolContext
        {
            Snapshot = home,
            Client = () => null,
            CaptureCamera = (camera, _) =>
            {
                asked = camera;
                return Task.FromResult<(string? Path, string? Error)>((@"C://Temp//cam.png", null));
            },
        };

        // 用户口语里的房间 / 名字都能绑到真实摄像头，返回的图片路径交给对话循环去附图片
        var hit = await AiHomeTools.ExecuteAsync(
            Call("capture_camera_frame", """{"name":"门口的摄像头"}"""), ctx);
        Assert.True(hit.Ok);
        Assert.Same(door, asked);
        Assert.Equal(@"C://Temp//cam.png", hit.ImagePath);
        Assert.Contains("门口摄像头", hit.ImageCaption);
        Assert.Contains("图片随下一条消息附上", hit.Content);

        // 摄像头离线：直接说抓不到，不去起流
        var offline = await AiHomeTools.ExecuteAsync(
            Call("capture_camera_frame", """{"name":"书房摄像头"}"""),
            new AiToolContext
            {
                Snapshot = Home(Camera("书房", "书房摄像头", online: false)),
                Client = () => null,
                CaptureCamera = (_, _) => throw new InvalidOperationException("离线不该抓帧"),
            });
        Assert.False(offline.Ok);
        Assert.Contains("离线", offline.Content);

        // 名字对不上：把现有摄像头列出来，方便模型纠正
        var miss = await AiHomeTools.ExecuteAsync(
            Call("capture_camera_frame", """{"name":"车库摄像头"}"""), ctx);
        Assert.False(miss.Ok);
        Assert.Contains("门口摄像头", miss.Content);
        Assert.Contains("书房摄像头", miss.Content);

        // 当前模型不支持识图：提前拒绝，不抓帧也不假装看到了
        var noVision = await AiHomeTools.ExecuteAsync(
            Call("capture_camera_frame", """{"name":"门口摄像头"}"""),
            new AiToolContext
            {
                Snapshot = home,
                Client = () => null,
                SupportsVision = false,
                CaptureCamera = (_, _) => throw new InvalidOperationException("不支持识图不该抓帧"),
            });
        Assert.False(noVision.Ok);
        Assert.Contains("不支持图片识别", noVision.Content);

        // 名字不唯一：反问是哪台，不擅自挑一台
        var ambiguous = await AiHomeTools.ExecuteAsync(
            Call("capture_camera_frame", """{"name":"摄像头"}"""),
            new AiToolContext
            {
                Snapshot = Home(Camera("玄关", "门口摄像头"), Camera("书房", "书房摄像头")),
                Client = () => null,
                CaptureCamera = (_, _) => throw new InvalidOperationException("多台不该直接抓"),
            });
        Assert.False(ambiguous.Ok);
        Assert.Contains("多台摄像头", ambiguous.Content);
    }

    [Fact]
    public async Task MoveCameraPtz_ParsesDirectionAndHandsBackPostMoveFrame()
    {
        var study = Camera("书房", "书房摄像头");
        var home = Home(study, Light("书房", "书房吸顶灯"));
        MijiaDevice? asked = null;
        CameraPtzMoveRequest? sent = null;
        var gotCapture = false;
        var ctx = new AiToolContext
        {
            Snapshot = home,
            Client = () => null,
            MoveCameraPtz = (camera, request, capture, _) =>
            {
                asked = camera;
                sent = request;
                gotCapture = capture;
                return Task.FromResult(new CameraPtzMoveResult(null, @"C://Temp//ptz.png", null));
            },
        };

        // 「最左边」= 向左走到尽头，转完的图片随下一条消息附上
        var hit = await AiHomeTools.ExecuteAsync(
            Call("ptz_camera", """{"name":"书房的摄像头","direction":"left","amount":"max"}"""), ctx);
        Assert.True(hit.Ok);
        Assert.Same(study, asked);
        Assert.Equal("left", sent!.Direction);
        Assert.Equal("max", sent.Amount);
        Assert.True(gotCapture);
        Assert.Equal(@"C://Temp//ptz.png", hit.ImagePath);
        Assert.Contains("图片随下一条消息附上", hit.Content);

        // 不指定方向也不给角度：直接拒绝，不去动镜头
        var noDirection = await AiHomeTools.ExecuteAsync(
            Call("ptz_camera", """{"name":"书房摄像头"}"""),
            new AiToolContext
            {
                Snapshot = home,
                Client = () => null,
                MoveCameraPtz = (_, _, _, _) => throw new InvalidOperationException("没方向不该转"),
            });
        Assert.False(noDirection.Ok);

        // 离线：不转
        var offline = await AiHomeTools.ExecuteAsync(
            Call("ptz_camera", """{"name":"书房摄像头","direction":"right"}"""),
            new AiToolContext
            {
                Snapshot = Home(Camera("书房", "书房摄像头", online: false)),
                Client = () => null,
                MoveCameraPtz = (_, _, _, _) => throw new InvalidOperationException("离线不该转"),
            });
        Assert.False(offline.Ok);
        Assert.Contains("离线", offline.Content);

        // 模型不支持识图：照样能转，但不抓图、提示看不到画面
        var noVision = await AiHomeTools.ExecuteAsync(
            Call("ptz_camera", """{"name":"书房摄像头","direction":"up","amount":"medium"}"""),
            new AiToolContext
            {
                Snapshot = home,
                Client = () => null,
                SupportsVision = false,
                MoveCameraPtz = (_, request, capture, _) =>
                {
                    Assert.Equal("up", request.Direction);
                    Assert.Equal("medium", request.Amount);
                    Assert.False(capture);
                    return Task.FromResult(new CameraPtzMoveResult(null));
                },
            });
        Assert.True(noVision.Ok);
        Assert.Null(noVision.ImagePath);
        Assert.Contains("不支持图片识别", noVision.Content);

        // 没接宿主：说明当前环境不支持
        var noHost = await AiHomeTools.ExecuteAsync(
            Call("ptz_camera", """{"name":"书房摄像头","direction":"left"}"""),
            new AiToolContext { Snapshot = home, Client = () => null });
        Assert.False(noHost.Ok);
        Assert.Contains("不支持", noHost.Content);
    }
}
