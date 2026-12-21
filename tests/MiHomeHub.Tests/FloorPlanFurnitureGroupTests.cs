// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using MiHomeHub.FloorPlan;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 同类家具合并成组：只打分组标记并把控制器并成一台，任何一件的造型 / 位置 / 尺寸都不能变。
/// </summary>
public class FloorPlanFurnitureGroupTests
{
    private static FloorPlanDocument LShapedCounters(out FloorPlanDocument.FurnitureDto a,
        out FloorPlanDocument.FurnitureDto b)
    {
        var doc = new FloorPlanDocument { MinX = 0, MinY = 0, Width = 5, Depth = 5 };
        a = new FloorPlanDocument.FurnitureDto
        {
            Id = "a", Kind = "KitchenCounter", X = 0.2, Y = 0.2, W = 0.6, D = 2.0,
            H = 0.9, Z = 0, Angle = 0, SinkAt = -1, StoveAt = 1
        };
        b = new FloorPlanDocument.FurnitureDto
        {
            Id = "b", Kind = "KitchenCounter", X = 0.8, Y = 1.6, W = 2.0, D = 0.6,
            H = 0.9, Z = 0, Angle = 0, SinkAt = 1, StoveAt = -1
        };
        doc.Furniture.Add(a);
        doc.Furniture.Add(b);
        doc.Devices.Add(new FloorPlanDocument.DeviceDto
        {
            Id = "c1", Icon = "Kitchen", HostFurnitureId = "a",
            BoundDids = new List<string> { "did1" }, X = 0.1, Y = 0.8
        });
        doc.Devices.Add(new FloorPlanDocument.DeviceDto
        {
            Id = "c2", Icon = "Kitchen", HostFurnitureId = "b",
            BoundDids = new List<string> { "did2" }, X = 1.8, Y = 1.4
        });
        a.DeviceId = "c1";
        b.DeviceId = "c2";
        return doc;
    }

    [Fact]
    public void Merge_keeps_every_piece_shape_and_marks_them_as_one_group()
    {
        var doc = LShapedCounters(out var a, out var b);

        var merged = doc.MergeFurniture(new[] { a, b });

        Assert.Same(a, merged);
        Assert.Equal(2, doc.Furniture.Count);
        Assert.Equal((0.2, 0.2, 0.6, 2.0, 0.0), (a.X, a.Y, a.W, a.D, a.Angle));
        Assert.Equal((0.8, 1.6, 2.0, 0.6, 0.0), (b.X, b.Y, b.W, b.D, b.Angle));
        Assert.False(string.IsNullOrWhiteSpace(a.GroupId));
        Assert.Equal(a.GroupId, b.GroupId);
        Assert.True(doc.IsGrouped(a));
        Assert.True(doc.IsGrouped(b));
        Assert.Equal(2, doc.FurnitureGroupOf(a).Count);

        // 控制器的真机绑定并到主件那一台，另一台移除
        Assert.Single(doc.Devices);
        var survivor = doc.Devices[0];
        Assert.Equal("c1", survivor.Id);
        Assert.Equal(new[] { "did1", "did2" }, survivor.BoundDids);
        Assert.Equal(a.Id, survivor.HostFurnitureId);
        Assert.Equal("c1", a.DeviceId);
        Assert.Null(b.DeviceId);
    }

    [Fact]
    public void Merge_group_survives_json_roundtrip_and_can_be_ungrouped()
    {
        var doc = LShapedCounters(out var a, out var b);
        doc.MergeFurniture(new[] { a, b });

        var loaded = FloorPlanDocument.FromJson(doc.ToJson());

        Assert.Equal(2, loaded.Furniture.Count);
        Assert.True(loaded.IsGrouped(loaded.Furniture[0]));
        Assert.Equal(loaded.Furniture[0].GroupId, loaded.Furniture[1].GroupId);
        Assert.Equal("c1", loaded.Furniture[0].DeviceId);
        Assert.Null(loaded.Furniture[1].DeviceId);

        loaded.UngroupFurniture(loaded.Furniture[0]);
        Assert.All(loaded.Furniture, f => Assert.Null(f.GroupId));
        Assert.Equal("c1", loaded.Furniture[0].DeviceId);
        Assert.Null(loaded.Furniture[1].DeviceId);
    }

    [Fact]
    public void Single_member_group_is_cleared_on_load()
    {
        var doc = LShapedCounters(out var a, out var b);
        doc.MergeFurniture(new[] { a, b });
        doc.Furniture.Remove(b);

        var loaded = FloorPlanDocument.FromJson(doc.ToJson());

        Assert.Single(loaded.Furniture);
        Assert.Null(loaded.Furniture[0].GroupId);
    }

    [Fact]
    public void Merge_rejects_different_kinds_and_single_item()
    {
        var doc = LShapedCounters(out var a, out var b);
        Assert.Null(doc.MergeFurniture(new[] { a }));
        b.Kind = "Wardrobe";
        Assert.Null(doc.MergeFurniture(new[] { a, b }));
        Assert.All(doc.Furniture, f => Assert.Null(f.GroupId));
    }
}