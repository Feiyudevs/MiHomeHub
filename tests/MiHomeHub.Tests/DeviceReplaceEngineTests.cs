// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services.Scenes;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 换设备改写器的回归：设备在一条场景里散落在五处，漏一处就是「自动化里还挂着旧设备」，
/// 而云端不会报错，只会在触发那一刻什么都不动。所以逐处钉住。
/// </summary>
public class DeviceReplaceEngineTests
{
    private const string OldDid = "111";
    private const string NewDid = "222";

    private static JsonObject SampleScene(string did = OldDid, string model = "mijia.lamp.v1")
    {
        return new JsonObject
        {
            ["scene_id"] = "10",
            ["name"] = "回家",
            ["scene_action"] = new JsonObject
            {
                ["mode"] = 1,
                ["actions"] = new JsonArray(
                    new JsonObject
                    {
                        ["order"] = 1,
                        ["type"] = 0,
                        ["name"] = "客厅灯 开",
                        ["payload_json"] = new JsonObject
                        {
                            ["command"] = "set_properties",
                            ["device_name"] = "客厅灯",
                            ["did"] = did,
                            ["model"] = model,
                            ["uid"] = "100",
                            ["value"] = new JsonArray(new JsonObject
                            {
                                ["did"] = did, ["siid"] = 2, ["piid"] = 1, ["value"] = true
                            })
                        }
                    })
            },
            ["scene_trigger"] = new JsonObject
            {
                ["express"] = 1,
                ["triggers"] = new JsonArray(new JsonObject
                {
                    ["src"] = "device",
                    ["key"] = "prop.2.1",
                    ["name"] = "客厅灯 开",
                    ["extra_json"] = new JsonObject
                    {
                        ["device_name"] = "客厅灯", ["did"] = did, ["model"] = model
                    },
                    ["value_json"] = true
                })
            }
        };
    }

    private static DeviceReplaceMapping IdentityMap(string oldDid = OldDid, string newDid = NewDid) => new()
    {
        OldDid = oldDid,
        NewDid = newDid,
        OldModel = "mijia.lamp.v1",
        NewModel = "mijia.lamp.v1",
        OldName = "客厅灯",
        NewName = "书房灯",
        NewUid = "200"
    };

    [Fact]
    public void Analyze_CountsTriggerAndAction()
    {
        var scene = new MijiaScene { SceneId = "10", Name = "回家", IsAutomation = true, Raw = SampleScene() };
        var result = DeviceReplaceEngine.Analyze(scene, IdentityMap());

        Assert.Equal(1, result.TriggerHits);
        Assert.Equal(1, result.ActionHits);
        Assert.False(result.HasBlockers);
        Assert.True(result.CanApply);
        Assert.True(result.IsSelected);
    }

    [Fact]
    public void Apply_RewritesDidModelNameUid_Everywhere()
    {
        var body = SampleScene();
        DeviceReplaceEngine.ApplyInPlace(body, IdentityMap());

        var action = body["scene_action"]!["actions"]![0]!.AsObject();
        var payload = action["payload_json"]!.AsObject();
        Assert.Equal(NewDid, payload["did"]!.GetValue<string>());
        Assert.Equal("mijia.lamp.v1", payload["model"]!.GetValue<string>());
        Assert.Equal("书房灯", payload["device_name"]!.GetValue<string>());
        Assert.Equal("200", payload["uid"]!.GetValue<string>());
        // 动作名只在整名等于旧设备名时才换，避免子串把「客厅灯 开」这类文字改坏
        Assert.Equal("客厅灯 开", action["name"]!.GetValue<string>());

        var write = payload["value"]!.AsArray()[0]!.AsObject();
        Assert.Equal(NewDid, write["did"]!.GetValue<string>());

        var trigger = body["scene_trigger"]!["triggers"]![0]!.AsObject();
        var extra = trigger["extra_json"]!.AsObject();
        Assert.Equal(NewDid, extra["did"]!.GetValue<string>());
        Assert.Equal("书房灯", extra["device_name"]!.GetValue<string>());
    }

    [Fact]
    public void SplitChannel_IsBlocked_NotRewritten()
    {
        // 子通道引用（111.s3）属于同一台设备的某一路键：整机替换不该把它顶成 222.s3
        var map = IdentityMap(oldDid: "111", newDid: "222");
        var body = SampleScene("111.s3");

        var scene = new MijiaScene { SceneId = "10", Name = "按键", IsAutomation = true, Raw = (JsonObject)body.DeepClone() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
        Assert.False(analyzed.CanApply);
        Assert.Contains(analyzed.Blockers, b => b.Contains("子通道"));
    }

    [Fact]
    public void GroupReference_IsNotTouched()
    {
        // 场景里写的是灯组 group.900，整机替换既不该命中也不该改写
        var map = IdentityMap(oldDid: "111", newDid: "222");
        var body = SampleScene();
        var payload = body["scene_action"]!["actions"]![0]!["payload_json"]!.AsObject();
        payload["value"] = new JsonObject
        {
            ["filter_dids"] = new JsonArray("group.900", "111")
        };

        DeviceReplaceEngine.ApplyInPlace(body, map);

        var dids = payload["value"]!["filter_dids"]!.AsArray();
        Assert.Equal("group.900", dids[0]!.GetValue<string>());
        Assert.Equal("222", dids[1]!.GetValue<string>());
    }

    [Fact]
    public void Apply_RewritesElseBranch()
    {
        var body = SampleScene();
        body["scene_else_action"] = new JsonObject
        {
            ["mode"] = 1,
            ["actions"] = new JsonArray(new JsonObject
            {
                ["order"] = 1,
                ["type"] = 0,
                ["name"] = "客厅灯 关",
                ["payload_json"] = new JsonObject
                {
                    ["command"] = "set_properties",
                    ["did"] = OldDid,
                    ["model"] = "mijia.lamp.v1",
                    ["device_name"] = "客厅灯",
                    ["value"] = new JsonArray(new JsonObject
                    {
                        ["did"] = OldDid, ["siid"] = 2, ["piid"] = 1, ["value"] = false
                    })
                }
            })
        };

        var scene = new MijiaScene { SceneId = "10", Name = "回家", IsAutomation = true, Raw = (JsonObject)body.DeepClone() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, IdentityMap());
        Assert.Equal(2, analyzed.ActionHits);

        DeviceReplaceEngine.ApplyInPlace(body, IdentityMap());
        var elseAction = body["scene_else_action"]!["actions"]![0]!["payload_json"]!.AsObject();
        Assert.Equal(NewDid, elseAction["did"]!.GetValue<string>());
    }

    [Fact]
    public void Apply_RewritesGroupFilterDids_BothShapes()
    {
        var body = new JsonObject
        {
            ["scene_action"] = new JsonObject
            {
                ["actions"] = new JsonArray(new JsonObject
                {
                    ["order"] = 1,
                    ["type"] = 4,
                    ["name"] = "全屋照明 关",
                    ["payload_json"] = new JsonObject
                    {
                        ["command"] = "set_properties",
                        ["value"] = new JsonObject
                        {
                            ["filter_dids"] = new JsonArray(OldDid, "333")
                        },
                        ["value_json"] = new JsonObject
                        {
                            ["filter_dids"] = new JsonObject { [OldDid] = new JsonObject() }
                        }
                    }
                })
            }
        };

        var scene = new MijiaScene { SceneId = "10", Name = "全屋", Raw = (JsonObject)body.DeepClone() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, IdentityMap());
        Assert.Equal(1, analyzed.ActionHits);

        DeviceReplaceEngine.ApplyInPlace(body, IdentityMap());
        var payload = body["scene_action"]!["actions"]![0]!["payload_json"]!.AsObject();
        var array = payload["value"]!["filter_dids"]!.AsArray();
        Assert.Equal(NewDid, array[0]!.GetValue<string>());
        Assert.Equal("333", array[1]!.GetValue<string>());

        var obj = payload["value_json"]!["filter_dids"]!.AsObject();
        Assert.True(obj.ContainsKey(NewDid));
        Assert.False(obj.ContainsKey(OldDid));
    }

    [Fact]
    public void CrossModel_MapsPropertyActionAndEventArg()
    {
        var oldSpec = new DeviceSpec();
        oldSpec.Properties.Add(Prop(2, 2, "brightness", "亮度", 1, 100));
        oldSpec.Actions.Add(Action(2, 1, "toggle"));
        oldSpec.Events.Add(Event(2, 5, "button-press", 1));

        var newSpec = new DeviceSpec();
        newSpec.Properties.Add(Prop(2, 4, "brightness", "亮度", 1, 50));
        newSpec.Actions.Add(Action(2, 2, "toggle"));
        newSpec.Events.Add(Event(3, 7, "button-press", 4));

        var map = new DeviceReplaceMapping
        {
            OldDid = OldDid,
            NewDid = NewDid,
            OldModel = "mijia.lamp.v1",
            NewModel = "mijia.lamp.v2",
            OldName = "客厅灯",
            NewName = "书房灯",
            OldSpec = oldSpec,
            NewSpec = newSpec
        };

        var body = new JsonObject
        {
            ["scene_action"] = new JsonObject
            {
                ["actions"] = new JsonArray(
                    // 属性写入：2.2 → 2.4，值 80 超出新量程要提醒
                    new JsonObject
                    {
                        ["type"] = 0,
                        ["name"] = "客厅灯 亮度",
                        ["payload_json"] = new JsonObject
                        {
                            ["command"] = "set_properties",
                            ["did"] = OldDid,
                            ["model"] = "mijia.lamp.v1",
                            ["value"] = new JsonArray(new JsonObject
                            {
                                ["did"] = OldDid, ["siid"] = 2, ["piid"] = 2, ["value"] = 80
                            })
                        }
                    },
                    // 设备动作：2.1 → 2.2
                    new JsonObject
                    {
                        ["type"] = 1,
                        ["name"] = "客厅灯 切换",
                        ["payload_json"] = new JsonObject
                        {
                            ["command"] = "action",
                            ["did"] = OldDid,
                            ["model"] = "mijia.lamp.v1",
                            ["value"] = new JsonObject { ["did"] = OldDid, ["siid"] = 2, ["aiid"] = 1 }
                        }
                    })
            },
            ["scene_trigger"] = new JsonObject
            {
                ["express"] = 1,
                ["triggers"] = new JsonArray(new JsonObject
                {
                    ["src"] = "device",
                    ["key"] = "event.2.5",
                    ["name"] = "按键",
                    ["extra_json"] = new JsonObject
                    {
                        ["device_name"] = "客厅灯", ["did"] = OldDid, ["model"] = "mijia.lamp.v1"
                    },
                    ["value_json"] = new JsonObject
                    {
                        ["sub_props"] = new JsonObject
                        {
                            ["express"] = 0,
                            ["attr"] = new JsonArray(new JsonObject
                            {
                                ["key"] = "prop.mijia.lamp.v1.2.1",
                                ["value"] = "click",
                                ["value_type"] = 1
                            })
                        }
                    }
                })
            }
        };

        var scene = new MijiaScene { SceneId = "10", Name = "按键开灯", IsAutomation = true, Raw = (JsonObject)body.DeepClone() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
        Assert.False(analyzed.CanApply);
        Assert.Contains(analyzed.Blockers, b => b.Contains("超出新设备范围"));

        DeviceReplaceEngine.ApplyInPlace(body, map);

        var writes = body["scene_action"]!["actions"]![0]!["payload_json"]!["value"]!.AsArray();
        Assert.Equal(4, writes[0]!["piid"]!.GetValue<int>());
        Assert.Equal(2, writes[0]!["siid"]!.GetValue<int>());

        var command = body["scene_action"]!["actions"]![1]!["payload_json"]!["value"]!.AsObject();
        Assert.Equal(2, command["aiid"]!.GetValue<int>());
        Assert.Equal(2, command["siid"]!.GetValue<int>());

        var trigger = body["scene_trigger"]!["triggers"]![0]!.AsObject();
        Assert.Equal("event.3.7", trigger["key"]!.GetValue<string>());
        Assert.Equal("mijia.lamp.v2", trigger["extra_json"]!["model"]!.GetValue<string>());

        var attr = trigger["value_json"]!["sub_props"]!["attr"]!.AsArray()[0]!.AsObject();
        Assert.Equal("prop.mijia.lamp.v2.3.4", attr["key"]!.GetValue<string>());
    }

    [Fact]
    public void CrossModel_ReportsBlockerWhenPropertyMissing()
    {
        var oldSpec = new DeviceSpec();
        oldSpec.Properties.Add(Prop(2, 2, "brightness", "亮度", 1, 100));
        var newSpec = new DeviceSpec();
        newSpec.Properties.Add(Prop(2, 1, "on", "开关", 0, 0));

        var map = new DeviceReplaceMapping
        {
            OldDid = OldDid,
            NewDid = NewDid,
            OldModel = "mijia.lamp.v1",
            NewModel = "mijia.plug.v1",
            OldSpec = oldSpec,
            NewSpec = newSpec
        };

        var scene = new MijiaScene { SceneId = "10", Name = "开灯", Raw = SampleScene() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
        Assert.False(analyzed.CanApply);
        Assert.False(analyzed.IsSelected);
        Assert.Contains(analyzed.Blockers, b => b.Contains("2.1"));
    }

    [Fact]
    public void MissingSpec_DifferentModel_BlocksInsteadOfGuessing()
    {
        var map = new DeviceReplaceMapping
        {
            OldDid = OldDid,
            NewDid = NewDid,
            OldModel = "mijia.lamp.v1",
            NewModel = "mijia.plug.v1"
        };

        var scene = new MijiaScene { SceneId = "10", Name = "开灯", Raw = SampleScene() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
    }

    [Fact]
    public void Apply_RewritesName_OnlyWhenWholeNameMatches()
    {
        var body = SampleScene();
        body["scene_action"]!["actions"]![0]!["name"] = "客厅灯";

        DeviceReplaceEngine.ApplyInPlace(body, IdentityMap());

        Assert.Equal("书房灯", body["scene_action"]!["actions"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void CrossModel_BlocksReadOnlyTarget()
    {
        var oldSpec = new DeviceSpec();
        oldSpec.Properties.Add(Prop(2, 1, "on", "开关", 0, 1));

        var newSpec = new DeviceSpec();
        newSpec.Properties.Add(new SpecPropertyDef
        {
            Siid = 2, Piid = 1, Name = "on", Desc = "开关",
            ServiceName = "light", ServiceDesc = "灯光", Format = "bool",
            Readable = true, Writable = false
        });

        var map = new DeviceReplaceMapping
        {
            OldDid = OldDid, NewDid = NewDid,
            OldModel = "mijia.lamp.v1", NewModel = "mijia.lamp.v2",
            OldSpec = oldSpec, NewSpec = newSpec
        };

        var scene = new MijiaScene { SceneId = "10", Name = "开灯", Raw = SampleScene() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
        Assert.Contains(analyzed.Blockers, b => b.Contains("只读"));
    }

    [Fact]
    public void CrossModel_BlocksActionWithDifferentInputCount()
    {
        var oldSpec = new DeviceSpec();
        oldSpec.Actions.Add(new SpecActionDef
        {
            Siid = 2, Aiid = 1, Name = "toggle", Desc = "切换", ServiceDesc = "灯光", InputCount = 0
        });

        var newSpec = new DeviceSpec();
        newSpec.Actions.Add(new SpecActionDef
        {
            Siid = 2, Aiid = 1, Name = "toggle", Desc = "切换", ServiceDesc = "灯光", InputCount = 1
        });

        var map = new DeviceReplaceMapping
        {
            OldDid = OldDid, NewDid = NewDid,
            OldModel = "mijia.lamp.v1", NewModel = "mijia.lamp.v2",
            OldSpec = oldSpec, NewSpec = newSpec
        };

        var body = new JsonObject
        {
            ["scene_action"] = new JsonObject
            {
                ["actions"] = new JsonArray(new JsonObject
                {
                    ["type"] = 1,
                    ["name"] = "切换",
                    ["payload_json"] = new JsonObject
                    {
                        ["command"] = "action",
                        ["did"] = OldDid,
                        ["value"] = new JsonObject { ["did"] = OldDid, ["siid"] = 2, ["aiid"] = 1 }
                    }
                })
            }
        };

        var scene = new MijiaScene { SceneId = "10", Name = "切换", Raw = body };
        var analyzed = DeviceReplaceEngine.Analyze(scene, map);

        Assert.True(analyzed.HasBlockers);
        Assert.Contains(analyzed.Blockers, b => b.Contains("设备动作"));
    }

    [Fact]
    public void Analyze_WarnsWhenNewDeviceAlreadyInScene()
    {
        var body = SampleScene();
        var actions = body["scene_action"]!["actions"]!.AsArray();
        actions.Add(new JsonObject
        {
            ["type"] = 0,
            ["name"] = "书房灯 关",
            ["payload_json"] = new JsonObject
            {
                ["command"] = "set_properties",
                ["did"] = NewDid,
                ["value"] = new JsonArray(new JsonObject
                {
                    ["did"] = NewDid, ["siid"] = 2, ["piid"] = 1, ["value"] = false
                })
            }
        });

        var scene = new MijiaScene { SceneId = "10", Name = "回家", IsAutomation = true, Raw = body };
        var analyzed = DeviceReplaceEngine.Analyze(scene, IdentityMap());

        Assert.Contains(analyzed.Warnings, w => w.Contains("本来就有新设备"));
    }

    [Fact]
    public void Analyze_WarnsSelfLoopWhenTriggerAndActionShareProperty()
    {
        // 触发监听 2.1，动作也写 2.1：换完可能自己触发自己
        var scene = new MijiaScene { SceneId = "10", Name = "回家", IsAutomation = true, Raw = SampleScene() };
        var analyzed = DeviceReplaceEngine.Analyze(scene, IdentityMap());

        Assert.Contains(analyzed.Warnings, w => w.Contains("同一项属性"));
    }

    private static SpecPropertyDef Prop(int siid, int piid, string name, string desc, double min, double max) => new()
    {
        Siid = siid,
        Piid = piid,
        Name = name,
        Desc = desc,
        ServiceName = "light",
        ServiceDesc = "灯光",
        Format = "uint8",
        Readable = true,
        Writable = true,
        Min = min,
        Max = max,
        HasRange = true
    };

    private static SpecActionDef Action(int siid, int aiid, string name) => new()
    {
        Siid = siid,
        Aiid = aiid,
        Name = name,
        Desc = name,
        ServiceDesc = "灯光"
    };

    private static SpecEventDef Event(int siid, int eiid, string name, int argPiid) => new()
    {
        Siid = siid,
        Eiid = eiid,
        Name = name,
        Desc = name,
        ServiceName = "button",
        ServiceDesc = "按键",
        ArgPiids = new List<int> { argPiid }
    };
}
