// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Services.Profile;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 用户数据导入的合并规则：导入侧优先、本机独有的不丢。
/// 这几条直接决定换电脑后会不会把原来的房间顺序、设备名、桌面分区弄丢。
/// </summary>
public class UserDataMergeTests
{
    private static JsonArray Array(params string[] values) =>
        new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static string[] Values(JsonArray array) =>
        array.Select(n => n!.GetValue<string>()).ToArray();

    [Fact]
    public void Ordered_takes_import_order_then_appends_local_extras()
    {
        var local = Array("客厅", "书房", "厨房");
        var incoming = Array("书房", "客厅", "主卧");

        var merged = UserDataMerge.MergeOrdered(local, incoming);

        Assert.Equal(new[] { "书房", "客厅", "主卧", "厨房" }, Values(merged));
    }

    [Fact]
    public void Union_keeps_each_item_once()
    {
        var merged = UserDataMerge.MergeUnion(Array("a", "b"), Array("b", "c"));

        Assert.Equal(new[] { "a", "b", "c" }, Values(merged));
    }

    [Fact]
    public void By_id_uses_imported_item_and_keeps_local_only()
    {
        var local = new JsonArray(
            new JsonObject { ["id"] = "1", ["name"] = "旧" },
            new JsonObject { ["id"] = "2", ["name"] = "本机独有" });
        var incoming = new JsonArray(
            new JsonObject { ["id"] = "1", ["name"] = "新" },
            new JsonObject { ["id"] = "3", ["name"] = "导入新增" });

        var merged = UserDataMerge.MergeById(local, incoming, "id");

        Assert.Equal(new[] { "新", "导入新增", "本机独有" }, merged.Select(n => n!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void By_id_understands_pascal_case_for_desktop_groups()
    {
        var local = new JsonArray(new JsonObject { ["Id"] = "g1", ["Name"] = "客厅" });
        var incoming = new JsonArray(new JsonObject { ["Id"] = "g1", ["Name"] = "书房" });

        var merged = UserDataMerge.MergeById(local, incoming, "Id", obj => obj["ScreenSig"] = "");

        var group = Assert.IsType<JsonObject>(merged[0]);
        Assert.Equal("书房", group["Name"]!.GetValue<string>());
        Assert.Equal("", group["ScreenSig"]!.GetValue<string>());
    }

    [Fact]
    public void Object_merges_nested_and_overrides_same_key()
    {
        var local = new JsonObject
        {
            ["did-1"] = new JsonObject { ["1"] = "左键", ["2"] = "右键" },
            ["did-2"] = new JsonObject { ["1"] = "本机" },
        };
        var incoming = new JsonObject
        {
            ["did-1"] = new JsonObject { ["2"] = "餐厅灯", ["3"] = "夜灯" },
        };

        UserDataMerge.MergeObject(local, incoming);

        var did1 = Assert.IsType<JsonObject>(local["did-1"]);
        Assert.Equal("左键", did1["1"]!.GetValue<string>());
        Assert.Equal("餐厅灯", did1["2"]!.GetValue<string>());
        Assert.Equal("夜灯", did1["3"]!.GetValue<string>());
        Assert.NotNull(local["did-2"]);
    }

    [Fact]
    public void Array_map_merges_each_room_independently()
    {
        var local = new JsonObject
        {
            ["客厅"] = Array("d1", "d2"),
            ["书房"] = Array("d3"),
        };
        var incoming = new JsonObject
        {
            ["客厅"] = Array("d2", "d9"),
        };

        UserDataMerge.MergeArrayMap(local, incoming);

        Assert.Equal(new[] { "d2", "d9", "d1" }, Values(Assert.IsType<JsonArray>(local["客厅"])));
        Assert.Equal(new[] { "d3" }, Values(Assert.IsType<JsonArray>(local["书房"])));
    }
}
