// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 小爱文本指令的静默标志按规格声明类型下发：小爱音箱mini（lx01）把它声明成 uint8
/// （0=On / 1=Off），传布尔会被云端回 -704220043 值错误；新机型是 bool，照旧传布尔。
/// </summary>
public class SpeakerTextDirectiveTests
{
    private static DeviceSpec Parse(string silentFormat, string? valueList = null)
    {
        const string template = """
        [{
          "iid": 5,
          "type": "urn:miot-spec-v2:service:intelligent-speaker:0000789B:xiaomi-lx01:1",
          "description": "Intelligent Speaker",
          "properties": [
            { "iid": 1, "type": "urn:miot-spec-v2:property:text-content:000000FA:xiaomi-lx01:1",
              "description": "Text Content", "format": "string", "access": [] },
            { "iid": 2, "type": "urn:miot-spec-v2:property:silent-execution:000000FB:xiaomi-lx01:1",
              "description": "Silent Execution", "format": "__FORMAT__", "access": [] __VALUES__ }
          ],
          "actions": [
            { "iid": 5, "type": "urn:miot-spec-v2:action:execute-text-directive:00002842:xiaomi-lx01:1",
              "description": "Execute Text Directive", "in": [1, 2], "out": [] }
          ]
        }]
        """;
        var json = template
            .Replace("__FORMAT__", silentFormat)
            .Replace("__VALUES__", valueList == null ? "" : ", \"value-list\": " + valueList);
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement);
    }

    [Fact]
    public void 静默入参按名字取到第二个_in()
    {
        var spec = Parse("uint8", "[{\"value\":0,\"description\":\"On\"},{\"value\":1,\"description\":\"Off\"}]");
        var action = spec.FindAction("execute-text-directive");
        Assert.NotNull(action);
        Assert.Equal(new[] { 1, 2 }, action!.Inputs);
        Assert.Equal(2, action.InputCount);

        var arg = SpeakerTextDirective.SilentArg(spec);
        Assert.NotNull(arg);
        Assert.Equal("silent-execution", arg!.Name);
        Assert.Equal("uint8", arg.Format);
    }

    [Fact]
    public void uint8_静默标志传整数_0_静默_1_出声()
    {
        var spec = Parse("uint8", "[{\"value\":0,\"description\":\"On\"},{\"value\":1,\"description\":\"Off\"}]");
        var arg = SpeakerTextDirective.SilentArg(spec);

        var silent = SpeakerTextDirective.SilentFlags(arg, true);
        var speak = SpeakerTextDirective.SilentFlags(arg, false);

        Assert.Equal(0, Assert.IsType<int>(silent[0]));
        Assert.Equal(1, Assert.IsType<int>(speak[0]));
        // 兼容写法留在后面：布尔与字符串
        Assert.Contains(silent, x => x is bool);
    }

    [Fact]
    public void bool_静默标志照旧传布尔()
    {
        var spec = Parse("bool");
        var arg = SpeakerTextDirective.SilentArg(spec);

        Assert.True(Assert.IsType<bool>(SpeakerTextDirective.SilentFlags(arg, true)[0]));
        Assert.False(Assert.IsType<bool>(SpeakerTextDirective.SilentFlags(arg, false)[0]));
    }

    [Fact]
    public void 值表顺序反过来时按标签取开()
    {
        // 个别固件把值表写成 1=On / 0=Off，静默照样取「开」那一档
        var spec = Parse("uint8", "[{\"value\":1,\"description\":\"On\"},{\"value\":0,\"description\":\"Off\"}]");
        var arg = SpeakerTextDirective.SilentArg(spec);

        Assert.Equal(1, Assert.IsType<int>(SpeakerTextDirective.SilentFlags(arg, true)[0]));
        Assert.Equal(0, Assert.IsType<int>(SpeakerTextDirective.SilentFlags(arg, false)[0]));
    }
}
