// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;
using MiHomeHub.Services.FloorPlanAi;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// AI 生成户型：模型只出「墙 + 门窗 + 房间名」，端侧校验、吸附对齐、合并共线墙、闭合反推房间。
/// 这里用最小 JSON 走完整条校验链路，确保围得出房间、名字能落到区域里。
/// </summary>
public class FloorPlanAiTests
{
    private static string TwoRoomPlan() => """
    {
      "name": "两室一厅",
      "width": 10, "depth": 8, "wall_height": 2.7,
      "walls": [
        {"along_x": true, "at": 0, "from": 0, "to": 10, "thickness": 0.2, "openings": []},
        {"along_x": true, "at": 8, "from": 0, "to": 10, "thickness": 0.2, "openings": [
            {"from": 2, "to": 4, "sill": 0.9, "top": 2.2, "kind": "Window", "category": "Window", "window_style": "Normal"}
        ]},
        {"along_x": false, "at": 0, "from": 0, "to": 8, "thickness": 0.2, "openings": []},
        {"along_x": false, "at": 10, "from": 0, "to": 8, "thickness": 0.2, "openings": [
            {"from": 3, "to": 4.1, "sill": 0, "top": 2.1, "kind": "Door", "category": "MainDoor", "side": -1}
        ]},
        {"along_x": false, "at": 4, "from": 0, "to": 8, "thickness": 0.1, "openings": [
            {"from": 5, "to": 5.9, "sill": 0, "top": 2.05, "kind": "Door", "category": "InnerDoor", "hinge_at_end": true, "side": 1}
        ]}
      ],
      "rooms": [
        {"name": "主卧", "label_x": 2, "label_y": 4},
        {"name": "客厅", "label_x": 7, "label_y": 4},
        {"name": "阳台", "label_x": 30, "label_y": 30}
      ]
    }
    """;

    [Fact]
    public void ToolSpec_SchemaIsValidJson()
    {
        using var doc = JsonDocument.Parse(FloorPlanToolSpec.Spec.ParametersJson);
        Assert.Equal("object", doc.RootElement.GetProperty("type").GetString());
        Assert.True(doc.RootElement.GetProperty("properties").TryGetProperty("walls", out _));
        Assert.True(doc.RootElement.GetProperty("properties").TryGetProperty("rooms", out _));
    }

    [Fact]
    public void Validate_TwoRoomsPass()
    {
        var v = FloorPlanValidator.Validate(TwoRoomPlan());
        Assert.True(v.Ok, v.Error);
        var draft = v.Draft!;

        Assert.Equal("两室一厅", draft.Name);
        Assert.Equal(10, draft.Width);
        Assert.Equal(8, draft.Depth);
        Assert.Equal(5, draft.Walls.Count);
        Assert.All(draft.Walls, w => Assert.Equal("Solid", w.Material));

        Assert.Equal(2, draft.Rooms.Count);
        var names = draft.Rooms.Select(r => r.Name).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "主卧", "客厅" }.OrderBy(n => n), names);
        var master = draft.Rooms.First(r => r.Name == "主卧");
        Assert.Equal(2, master.LabelX);
        Assert.Equal(4, master.LabelY);
        Assert.True(master.ShowLabel);

        // 门 / 窗字段透传：大门类别与开向、窗型、合页端
        var mainDoor = draft.Walls.SelectMany(w => w.Openings).First(o => o.Kind == "Door" && o.Category == "MainDoor");
        Assert.Equal(-1, mainDoor.Side);
        Assert.Equal(2.1, mainDoor.Top);
        var innerDoor = draft.Walls.SelectMany(w => w.Openings).First(o => o.Kind == "Door" && o.Category == "InnerDoor");
        Assert.True(innerDoor.HingeAtEnd);
        var window = draft.Walls.SelectMany(w => w.Openings).First(o => o.Kind == "Window");
        Assert.Equal("Normal", window.WindowStyle);
        Assert.Equal("Window", window.Category);

        // 落成文档后重新反推区域仍然闭合
        var doc = draft.ToDocument();
        Assert.False(doc.UseRecentBaseImage);
        Assert.NotEmpty(FloorPlanDocument.WallEnclosedRegions(doc.Walls, 2.0));
    }

    [Fact]
    public void Validate_SnapsMisalignedCoords_AndStillCloses()
    {
        var json = """
        {
          "name": "错位测试",
          "walls": [
            {"along_x": true, "at": 0.02, "from": 0.04, "to": 9.96, "openings": []},
            {"along_x": true, "at": 7.98, "from": 0, "to": 10.03, "openings": []},
            {"along_x": false, "at": 0, "from": 0, "to": 8.01, "openings": []},
            {"along_x": false, "at": 10.03, "from": 0.02, "to": 7.98, "openings": []}
          ],
          "rooms": [{"name": "客厅", "label_x": 5, "label_y": 4}]
        }
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.True(v.Ok, v.Error);
        Assert.Single(v.Draft!.Rooms);
        Assert.Equal("客厅", v.Draft.Rooms[0].Name);
        Assert.All(v.Draft.Walls, w =>
        {
            Assert.True(w.From >= 0 && w.To <= 10.1);
            Assert.True(w.At >= 0);
            if (w.AlongX) Assert.InRange(w.At, 0, 8.1);
            else Assert.InRange(w.At, 0, 10.1);
        });
    }

    [Fact]
    public void Validate_MergesTouchingCollinearWalls()
    {
        var json = """
        {
          "name": "合并测试",
          "walls": [
            {"along_x": true, "at": 0, "from": 0, "to": 4, "openings": []},
            {"along_x": true, "at": 0, "from": 4, "to": 10, "openings": [
              {"from": 6, "to": 8, "kind": "Window", "category": "Window", "window_style": "Normal"}
            ]},
            {"along_x": true, "at": 8, "from": 0, "to": 10, "openings": []},
            {"along_x": false, "at": 0, "from": 0, "to": 8, "openings": []},
            {"along_x": false, "at": 10, "from": 0, "to": 8, "openings": []}
          ],
          "rooms": []
        }
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.True(v.Ok, v.Error);
        Assert.Equal(4, v.Draft!.Walls.Count);
        var top = v.Draft.Walls.First(w => w.AlongX && w.At < 0.01);
        Assert.Equal(0, top.From);
        Assert.Equal(10, top.To);
        Assert.Single(top.Openings);
    }

    [Fact]
    public void Validate_OpeningOutsideWall_IsClampedOrDropped()
    {
        var json = """
        {
          "name": "洞口测试",
          "walls": [
            {"along_x": true, "at": 0, "from": 0, "to": 10, "openings": [
              {"from": 9.5, "to": 10.5, "kind": "Door", "category": "InnerDoor"},
              {"from": 12, "to": 13, "kind": "Door"}
            ]},
            {"along_x": true, "at": 5, "from": 0, "to": 10, "openings": []},
            {"along_x": false, "at": 0, "from": 0, "to": 5, "openings": []},
            {"along_x": false, "at": 10, "from": 0, "to": 5, "openings": []}
          ],
          "rooms": []
        }
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.True(v.Ok, v.Error);
        var openings = v.Draft!.Walls.SelectMany(w => w.Openings).ToList();
        Assert.Single(openings);
        Assert.Equal(9.5, openings[0].From);
        Assert.Equal(10, openings[0].To);
    }

    [Fact]
    public void Validate_UnclosedWalls_Fails()
    {
        var json = """
        {
          "name": "缺口测试",
          "walls": [
            {"along_x": true, "at": 0, "from": 0, "to": 10, "openings": []},
            {"along_x": true, "at": 8, "from": 0, "to": 10, "openings": []},
            {"along_x": false, "at": 0, "from": 0, "to": 8, "openings": []},
            {"along_x": false, "at": 10, "from": 0, "to": 4, "openings": []}
          ],
          "rooms": []
        }
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.False(v.Ok);
        Assert.Contains("闭合", v.Error);
    }

    [Fact]
    public void Validate_BadJsonOrEmptyWalls_Fails()
    {
        Assert.False(FloorPlanValidator.Validate("not json").Ok);
        Assert.False(FloorPlanValidator.Validate("").Ok);
        var noWalls = FloorPlanValidator.Validate("""{"name":"空","walls":[]}""");
        Assert.False(noWalls.Ok);
        Assert.Contains("walls", noWalls.Error);
    }

    [Fact]
    public void Validate_WallWithoutAlongX_Fails()
    {
        var json = """
        {"walls": [{"at": 0, "from": 0, "to": 10, "openings": []}]}
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.False(v.Ok);
        Assert.Contains("along_x", v.Error);
    }

    [Fact]
    public void Validate_WindowDefaultsByStyle()
    {
        var json = """
        {
          "name": "窗型测试",
          "walls": [
            {"along_x": true, "at": 0, "from": 0, "to": 10, "openings": [
              {"from": 1, "to": 3, "kind": "Window", "window_style": "Floor"},
              {"from": 6, "to": 8, "kind": "Window", "window_style": "Bay"}
            ]},
            {"along_x": true, "at": 5, "from": 0, "to": 10, "openings": []},
            {"along_x": false, "at": 0, "from": 0, "to": 5, "openings": []},
            {"along_x": false, "at": 10, "from": 0, "to": 5, "openings": []}
          ],
          "rooms": []
        }
        """;
        var v = FloorPlanValidator.Validate(json);
        Assert.True(v.Ok, v.Error);
        var ops = v.Draft!.Walls.SelectMany(w => w.Openings).OrderBy(o => o.From).ToList();
        Assert.Equal(2, ops.Count);
        Assert.Equal("Floor", ops[0].WindowStyle);
        Assert.Equal(0, ops[0].Sill);
        Assert.Equal("Bay", ops[1].WindowStyle);
        Assert.Equal(0.45, ops[1].Sill);
    }

    [Fact]
    public void BuildRequestConfig_ForcesTempZeroAndLargeMaxTokens()
    {
        var src = new AiProviderConfig
        {
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-flash",
            ApiKey = "k",
            Temperature = 0.7,
            MaxTokens = 4096,
        };
        var gen = FloorPlanGenerator.BuildRequestConfig(src);
        Assert.Equal(0, gen.Temperature);
        Assert.True(gen.MaxTokens >= 8192);
        Assert.Equal("deepseek-flash", gen.Model);
        Assert.Equal(0.7, src.Temperature);   // 不改原配置
        Assert.Equal(4096, src.MaxTokens);
    }

    [Fact]
    public void BuildPlanJson_RoundTripsThroughValidator()
    {
        var old = FloorPlanValidator.Validate(TwoRoomPlan());
        Assert.True(old.Ok, old.Error);
        var doc = old.Draft!.ToDocument();
        doc.Name = "我的家";

        var json = FloorPlanGenerator.BuildPlanJson(doc);
        var again = FloorPlanValidator.Validate(json);
        Assert.True(again.Ok, again.Error);
        var next = again.Draft!;
        Assert.Equal(10, next.Width);
        Assert.Equal(8, next.Depth);
        Assert.Equal(5, next.Walls.Count);
        Assert.Equal(new[] { "主卧", "客厅" }.OrderBy(n => n), next.Rooms.Select(r => r.Name).OrderBy(n => n));
        Assert.Equal("Normal", next.Walls.SelectMany(w => w.Openings).First(o => o.Kind == "Window").WindowStyle);
        Assert.Contains(next.Walls.SelectMany(w => w.Openings), o => o.Kind == "Door" && o.Category == "MainDoor" && o.Side == -1);
    }

    [Fact]
    public void ApplyTo_KeepsFurnitureAndRoomStyle_DropsOutOfBoundsItems()
    {
        var oldCheck = FloorPlanValidator.Validate(TwoRoomPlan());
        var doc = oldCheck.Draft!.ToDocument();
        doc.Name = "我的家";
        doc.UseRecentBaseImage = false;
        doc.Rooms.Add(new FloorPlanDocument.RoomDto
        {
            Id = "gone_room",
            Name = "旧房间",
            Polygon = new() { new() { X = 0, Y = 0 } },
        });
        var master = doc.Rooms.First(r => r.Name == "主卧");
        master.Id = "room_master";
        master.FloorColor = "#112233";
        master.Pattern = "Tile";

        doc.Furniture.Add(new FloorPlanDocument.FurnitureDto { Id = "in", Kind = "Bed", X = 1, Y = 1, W = 1, D = 1 });
        doc.Furniture.Add(new FloorPlanDocument.FurnitureDto { Id = "out", Kind = "Bed", X = 50, Y = 50, W = 1, D = 1 });
        doc.Devices.Add(new FloorPlanDocument.DeviceDto { Id = "dev_in", Name = "灯", X = 2, Y = 2, RoomId = "room_master" });
        doc.Devices.Add(new FloorPlanDocument.DeviceDto { Id = "dev_gone", Name = "旧灯", X = 3, Y = 3, RoomId = "gone_room" });
        doc.Devices.Add(new FloorPlanDocument.DeviceDto { Id = "dev_out", Name = "外灯", X = 50, Y = 2 });

        var newDraft = FloorPlanValidator.Validate(TwoRoomPlan()).Draft!;
        var (removedFurniture, removedDevices) = newDraft.ApplyTo(doc);

        Assert.Equal(1, removedFurniture);
        Assert.Equal(1, removedDevices);
        Assert.Equal("我的家", doc.Name);
        Assert.Equal(10, doc.Width);
        Assert.Equal(8, doc.Depth);
        Assert.Equal(5, doc.Walls.Count);
        Assert.Equal(new[] { "in" }, doc.Furniture.Select(f => f.Id).ToArray());
        Assert.Equal(new[] { "dev_in", "dev_gone" }, doc.Devices.Select(d => d.Id).ToArray());

        var newMaster = doc.Rooms.First(r => r.Name == "主卧");
        Assert.Equal("room_master", newMaster.Id);
        Assert.Equal("#112233", newMaster.FloorColor);
        Assert.Equal("Tile", newMaster.Pattern);
        Assert.Single(doc.Rooms, r => r.Name == "客厅");
        Assert.Equal("room_master", doc.Devices.First(d => d.Id == "dev_in").RoomId);
        Assert.Equal("", doc.Devices.First(d => d.Id == "dev_gone").RoomId);   // 房间没了，旧引用清空
    }
}