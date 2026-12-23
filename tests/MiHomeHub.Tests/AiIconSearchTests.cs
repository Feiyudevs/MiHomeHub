// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;
using SkiaSharp;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 小爱管家「从网上找图换图标」：目标解析（设备 / 房间 / 场景）、搜图结果解析与图标规整。
/// </summary>
public class AiIconSearchTests
{
    private static MijiaDevice Ac(string room, string name) => new()
    {
        Did = $"did-{room}-{name}",
        Name = name,
        RoomName = room,
        Model = "lumi.acpartner.mcn02",
        SpecType = "urn:miot-spec-v2:device:air-conditioner:0000A004:test:1",
        IsOnline = true,
    };

    private static MijiaDevice Light(string room, string name) => new()
    {
        Did = $"did-{room}-{name}",
        Name = name,
        RoomName = room,
        Model = "xiaomi.light.test",
        SpecType = "urn:miot-spec-v2:device:light:0000A001:1",
        IsOnline = true,
    };

    private static MijiaScene Scene(string name, bool automation = false) => new()
    {
        SceneId = "scene-" + name,
        Name = name,
        IsAutomation = automation,
        Enable = true,
    };

    private static AiToolCall Call(string json) => new("call-1", "search_icon_from_web", json);

    [Fact]
    public void IconTarget_ResolvesDeviceRoomAndScene()
    {
        var home = new AiHomeSnapshot("测试之家",
            [Ac("客厅", "客厅空调"), Light("书房", "书房吸顶灯"), Light("卫生间", "卫生间吸顶灯")],
            [Scene("回家模式"), Scene("晚安自动化", automation: true)]);

        // 设备：按名字解析到 did，query 原样带出
        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"客厅空调","kind":"device","query":"空调 图标"}"""),
            home, null, out var device, out var query, out var error), error);
        Assert.Equal(CustomIconStore.DeviceScope, device!.Scope);
        Assert.Equal("did-客厅-客厅空调", device.Key);
        Assert.Equal("客厅空调", device.Label);
        Assert.Equal("设备图标", device.KindLabel);
        Assert.Equal("空调 图标", query);

        // 房间：口语别名（厕所 → 卫生间）也能对上；没给 query 时默认用「对象 图标」
        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"厕所","kind":"room"}"""),
            home, null, out var room, out var roomQuery, out error), error);
        Assert.Equal(CustomIconStore.RoomScope, room!.Scope);
        Assert.Equal("卫生间", room.Key);
        Assert.Equal("卫生间 图标", roomQuery);

        // 场景 / 自动化：按名字精确或包含匹配
        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"回家","kind":"scene","query":"回家 图标"}"""),
            home, null, out var scene, out _, out error), error);
        Assert.Equal(CustomIconStore.SceneScope, scene!.Scope);
        Assert.Equal("scene-回家模式", scene.Key);
        Assert.Equal("场景图标", scene.KindLabel);

        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"晚安自动化","kind":"scene"}"""),
            home, null, out var automation, out _, out error), error);
        Assert.Equal("自动化图标", automation!.KindLabel);

        // kind 省略时默认按设备解析
        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"书房吸顶灯"}"""),
            home, null, out var implicitDevice, out _, out error), error);
        Assert.Equal("did-书房-书房吸顶灯", implicitDevice!.Key);
    }

    [Fact]
    public void IconTarget_RejectsAmbiguousOrMissingTarget()
    {
        var home = new AiHomeSnapshot("测试之家",
            [Light("书房", "吸顶灯"), Light("客厅", "吸顶灯")],
            [Scene("回家模式"), Scene("回家自动", automation: true)]);

        // 重名设备 / 重名场景不能擅自挑一台
        Assert.False(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"吸顶灯","kind":"device"}"""),
            home, null, out _, out _, out var error));
        Assert.Contains("匹配到 2 台", error);

        Assert.False(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"回家","kind":"scene"}"""),
            home, null, out _, out _, out error));
        Assert.Contains("匹配到 2 条", error);

        // 没给 target = 普通搜图，只带 query 也能继续，不依赖本地房间 / 设备
        Assert.True(AiHomeTools.TryResolveIconTarget(
            Call("""{"query":"电竞房 图片"}"""), home, null, out var genericTarget, out var genericQuery, out error));
        Assert.Null(genericTarget);
        Assert.Equal("电竞房 图片", genericQuery);

        // query 和 target 都缺才报错
        Assert.False(AiHomeTools.TryResolveIconTarget(
            Call("""{}"""), home, null, out _, out _, out error));
        Assert.Contains("缺少 query", error);

        Assert.False(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"客厅空调","kind":"box"}"""), home, null, out _, out _, out error));
        Assert.Contains("kind", error);

        Assert.False(AiHomeTools.TryResolveIconTarget(
            Call("""{"target":"客厅空调","kind":"device"}"""), home, null, out _, out _, out error));
        Assert.Contains("没找到设备", error);
    }

    [Fact]
    public void SuggestedIconTarget_OnlyAcceptsLocalExactObject()
    {
        var home = new AiHomeSnapshot("测试之家",
            [
                Ac("客厅", "客厅空调"),
                Light("客厅", "客厅吸顶灯"),
                new MijiaDevice { Did = "did-speaker", Name = "小爱音箱 Pro", RoomName = "客厅", IsOnline = true },
            ],
            [Scene("回家模式")]);

        // 模型对照清单选出对象：名字和类型都对得上才落到卡片上
        var speaker = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"小米音箱Pro 图片","suggest_targets":["小爱音箱 Pro"],"suggest_kind":"device"}"""), home);
        Assert.Single(speaker);
        Assert.Equal(CustomIconStore.DeviceScope, speaker[0].Scope);
        Assert.Equal("did-speaker", speaker[0].Key);
        Assert.Equal("小爱音箱 Pro", speaker[0].Label);

        // 找到多个候选 / 拿不准是哪个：按顺序全部保留，卡片逐个列出让用户点选
        var multiple = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"音箱 图片","suggest_targets":["小爱音箱 Pro","客厅空调","不存在的设备"]}"""), home);
        Assert.Equal(["小爱音箱 Pro", "客厅空调"], multiple.Select(t => t.Label).ToArray());

        // 重名/说不清、对不上、类型写错的候选直接丢掉，不硬凑；重复候选去重
        var partial = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"音箱 图片","suggest_targets":["小爱音箱 Pro","小米音箱Pro","小爱音箱 Pro"]}"""), home);
        Assert.Single(partial);
        Assert.Equal("小爱音箱 Pro", partial[0].Label);

        // 不写 suggest_kind 时按本地清单自动认出是哪一类；兼容旧的单个 suggest_target
        var mixed = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"客厅 图片","suggest_targets":["客厅","回家模式"]}"""), home);
        Assert.Equal([CustomIconStore.RoomScope, CustomIconStore.SceneScope], mixed.Select(t => t.Scope).ToArray());
        var legacy = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"客厅空调 图标","suggest_target":"客厅空调"}"""), home);
        Assert.Single(legacy);
        Assert.Equal("客厅空调", legacy[0].Label);

        // 没填、类型写错：一律不推荐
        Assert.Empty(AiHomeTools.ReadSuggestedIconTargets(Call("""{"query":"电竞房 图片"}"""), home));
        Assert.Empty(AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"回家 图片","suggest_targets":["回家模式"],"suggest_kind":"box"}"""), home));

        // 同名设备分不清是哪一台时丢掉该候选
        var dup = new AiHomeSnapshot("测试之家", [Light("书房", "吸顶灯"), Light("客厅", "吸顶灯")], []);
        Assert.Empty(AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"吸顶灯 图片","suggest_targets":["吸顶灯"],"suggest_kind":"device"}"""), dup));
        // 带上房间就能唯一定位
        var dupRoom = AiHomeTools.ReadSuggestedIconTargets(
            Call("""{"query":"书房吸顶灯 图片","suggest_targets":["书房吸顶灯"],"suggest_kind":"device"}"""), dup);
        Assert.Single(dupRoom);
        Assert.Equal("书房", dupRoom[0].RoomName);
    }

    [Fact]
    public void WebImageSearch_ParsesBaiduAndSoResults()
    {
        // 百度：data 里取 hoverURL 做缩略图、replaceUrl[0].ObjURL 做原图（拿不到时退回 thumbURL），空项与重复项跳过
        var baiduJson = """
            {"data":[
              {"thumbURL":"https://img.example/bd1.jpg","hoverURL":"https://img.example/bd1.jpg","replaceUrl":[{"ObjURL":"https://origin.example/bd1.png"}],"fromPageTitleEnc":"空调 图标"},
              {"thumbURL":"","hoverURL":""},
              {"thumbURL":"https://img.example/bd1.jpg","hoverURL":"https://img.example/bd1.jpg","replaceUrl":[{"ObjURL":"https://origin.example/bd1.png"}],"fromPageTitleEnc":"重复"},
              {"thumbURL":"https://img.example/bd2.jpg","middleURL":"https://img.example/bd2.jpg","fromPageTitleEnc":"空调图标"}
            ]}
            """;
        var baidu = WebImageSearch.ParseBaidu(baiduJson, 10);
        Assert.Equal(2, baidu.Count);
        Assert.Equal("空调 图标", baidu[0].Title);
        Assert.Equal("https://img.example/bd1.jpg", baidu[0].ThumbUrl);
        Assert.Equal("https://origin.example/bd1.png", baidu[0].FullUrl);
        Assert.Equal("https://image.baidu.com/", baidu[0].Referer);
        Assert.Equal("https://img.example/bd2.jpg", baidu[1].FullUrl);

        // 360 备源：img 是原图、thumb 是缩略图
        var soJson = """
            {"total":2,"list":[
              {"title":"小爱音箱Pro 产品图","img":"https://img.example/so1.jpg","thumb":"https://p.example/so1.jpg"},
              {"title":"重复","img":"https://img.example/so1.jpg","thumb":"https://p.example/so1.jpg"},
              {"title":"","img":"https://img.example/so2.png","thumb":"https://p.example/so2.jpg"}
            ]}
            """;
        var so = WebImageSearch.ParseSo(soJson, 10);
        Assert.Equal(2, so.Count);
        Assert.Equal("https://img.example/so1.jpg", so[0].FullUrl);
        Assert.Equal("https://p.example/so1.jpg", so[0].ThumbUrl);
        Assert.Equal("小爱音箱Pro 产品图", so[0].Title);
        Assert.Equal("图片", so[1].Title);
        Assert.Equal("https://image.so.com/", so[1].Referer);
    }

    [Fact]
    public void WebImageSearch_ToIconPng_ResizesAndKeepsAlpha()
    {
        // 造一张透明底 512×256、左半红右半蓝的位图：规整后长边 128、透明底还在、PNG 文件头正确
        using var source = new SKBitmap(new SKImageInfo(512, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(source))
        {
            canvas.Clear(SKColors.Transparent);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, 256, 256, red);
        }
        using var rawImage = SKImage.FromBitmap(source);
        using var encoded = rawImage.Encode(SKEncodedImageFormat.Png, 100);
        var raw = encoded.ToArray();

        var icon = WebImageSearch.ToIconPng(raw, 256);
        Assert.NotNull(icon);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, icon!.Take(4).ToArray());

        using var decoded = SKBitmap.Decode(icon);
        Assert.Equal(256, decoded.Width);
        Assert.Equal(128, decoded.Height);
        // 右半没画东西：透明通道保留
        Assert.Equal(0, decoded.GetPixel(200, 64).Alpha);
        // 左半是红色
        var left = decoded.GetPixel(32, 64);
        Assert.True(left.Red > 200 && left.Alpha > 200);

        Assert.Null(WebImageSearch.ToIconPng([1, 2, 3]));
    }

    [Fact]
    public void WebImageSearch_RecognizesSvgSource()
    {
        var svg = Encoding.UTF8.GetBytes("\uFEFF  <?xml version=\"1.0\"?><svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"><path d=\"M0 0h24v24H0z\"/></svg>");
        Assert.True(WebImageSearch.TryReadSvg(svg, out var text));
        Assert.StartsWith("<svg", text);
        Assert.False(WebImageSearch.TryReadSvg([0x89, 0x50, 0x4E, 0x47], out _));
    }

    [Fact]
    public void SystemPrompt_TeachesWebIconSearch()
    {
        var prompt = AiChatVm.BuildSystemPrompt(new AiHomeSnapshot("测试之家", [Ac("客厅", "客厅空调")], []));

        Assert.Contains("search_icon_from_web", prompt);
        Assert.Contains("换图标", prompt);
        Assert.Contains("候选图", prompt);
    }

    [Fact]
    public void IconToolSpec_IsAlwaysOfferedAndUsesExpectedSchema()
    {
        var spec = Assert.Single(AiHomeTools.IconSpecs);
        Assert.Equal("search_icon_from_web", spec.Name);
        Assert.Contains("target", spec.ParametersJson);
        Assert.Contains("\"query\"", spec.ParametersJson);
        Assert.Contains("\"required\":[\"query\"]", spec.ParametersJson);

        // 不是写工具：不进确认卡流程，自己弹搜图卡片
        Assert.False(AiHomeTools.IsWriteTool(spec.Name));
    }
}