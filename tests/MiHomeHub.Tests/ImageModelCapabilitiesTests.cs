// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 生图参数的能力目录与请求体拼装：透明底、质量、输出格式和画幅都只在下发模型支持的字段。
/// 口径来自 Grsai API 文档（GPT Image / Nano Banana 系列）与方舟 Seedream 接口说明。
/// </summary>
public class ImageModelCapabilitiesTests
{
    [Fact]
    public void Defaults_AreDeepSeekLatestChatAndOpenAiLatestImage()
    {
        var chat = AiPresets.Find(AiPresets.DefaultKey);
        Assert.NotNull(chat);
        Assert.Equal(AiPresets.DeepSeek, chat!.Key);
        Assert.Equal("deepseek-flash", chat.Models[0]);
        Assert.Equal("p:deepseek", AiPresets.DefaultProviderId);

        var image = ImagePresets.Find(ImagePresets.DefaultKey);
        Assert.NotNull(image);
        Assert.Equal(ImagePresets.OpenAi, image!.Key);
        Assert.Equal("gpt-image-2.6-sunburst", image.Models[0]);
        Assert.Equal("p:openai", ImagePresets.DefaultProviderId);
    }

    [Fact]
    public void GrsaiPreset_IsRegistered()
    {
        var preset = ImagePresets.All.Single(p => p.Key == ImagePresets.Grsai);
        Assert.Contains("gpt-image-2.6-sunburst", preset.Models);
        Assert.Contains("nano-banana-3", preset.Models);
        Assert.Equal(ImagePresets.Grsai, ImagePresets.Normalize("grsai"));
        Assert.Equal("GPT-2.6 Sunburst", ImagePresets.LabelFor(ImagePresets.Grsai, "gpt-image-2.6-sunburst"));
    }

    [Fact]
    public void GptSunburst_HasFullAspectsQualitiesAndGif()
    {
        var spec = ImageModelCatalog.For(ImagePresets.Grsai, "gpt-image-2.6-sunburst");

        Assert.Contains("9:21", spec.Aspects);
        Assert.Contains("1:3", spec.Aspects);
        Assert.Contains("3:1", spec.Aspects);
        Assert.Contains("auto", spec.Aspects);
        Assert.Equal(["1K", "2K", "4K"], spec.Tiers);
        Assert.Contains("high", spec.Qualities);
        Assert.DoesNotContain("max", spec.Qualities);
        Assert.True(spec.Transparent);
        Assert.Equal(["png", "gif"], spec.Formats);
    }

    [Fact]
    public void Gpt26Base_HasRatioOnlySingleTierAndSvg()
    {
        var spec = ImageModelCatalog.For(ImagePresets.Grsai, "gpt-image-2.6");

        Assert.DoesNotContain("1:3", spec.Aspects);
        Assert.Equal(["1K"], spec.Tiers);
        Assert.Equal(["auto"], spec.Qualities);
        Assert.True(spec.Transparent);
        Assert.Equal(["png", "gif", "svg"], spec.Formats);
    }

    [Fact]
    public void Gpt25Sunburst_ReachesMax()
    {
        var spec = ImageModelCatalog.For(ImagePresets.Grsai, "gpt-image-2.5-sunburst");
        Assert.Contains("max", spec.Qualities);
        Assert.DoesNotContain("svg", spec.Formats);
    }

    [Fact]
    public void NanoBanana3_HasUltraWideAspectsAndPromptTransparent()
    {
        var spec = ImageModelCatalog.For(ImagePresets.Grsai, "nano-banana-3");
        Assert.Contains("1:8", spec.Aspects);
        Assert.Contains("8:1", spec.Aspects);
        Assert.Contains("auto", spec.Aspects);
        Assert.Equal(["1K", "2K", "4K"], spec.Tiers);
        Assert.True(spec.Transparent);
        Assert.Equal(["png"], spec.Formats);

        var pro = ImageModelCatalog.For(ImagePresets.Grsai, "nano-banana-pro");
        Assert.DoesNotContain("1:8", pro.Aspects);
        Assert.False(pro.Transparent);
        Assert.Empty(pro.Qualities);
    }

    [Fact]
    public void ArkSeedream_TransparentOnlyOn55()
    {
        var v55 = ImageModelCatalog.For(ImagePresets.Ark, "doubao-seedream-5-5-261028");
        Assert.True(v55.Transparent);
        Assert.Equal(["png", "jpeg"], v55.Formats);

        var v50 = ImageModelCatalog.For(ImagePresets.Ark, "doubao-seedream-5-0-pro-260628");
        Assert.False(v50.Transparent);
        Assert.Equal(["png", "jpeg"], v50.Formats);

        var v40 = ImageModelCatalog.For(ImagePresets.Ark, "doubao-seedream-4-0-20260415");
        Assert.Equal(["png"], v40.Formats);
    }

    [Fact]
    public void Google_HasWideAspectsAndNoQuality()
    {
        var spec = ImageModelCatalog.For(ImagePresets.Google, "gemini-3-pro-image");
        Assert.Contains("21:9", spec.Aspects);
        Assert.Contains("3:2", spec.Aspects);
        Assert.Equal(["1K", "2K", "4K"], spec.Tiers);
        Assert.Empty(spec.Qualities);
        Assert.False(spec.Transparent);
    }

    [Theory]
    [InlineData("gpt-image-2.6-sunburst", "16:9", "2K", 2048, 1152)]
    [InlineData("gpt-image-2.6-sunburst", "16:9", "4K", 3840, 2160)]
    [InlineData("gpt-image-2.6-sunburst", "1:3", "4K", 1280, 3840)]
    [InlineData("gpt-image-2.6-flare", "4:3", "4K", 3264, 2448)]
    [InlineData("gpt-image-2.6", "16:9", "1K", 1672, 941)]
    public void GrsaiGptSize_FollowsDocumentTables(string model, string aspect, string tier, int width, int height)
    {
        var size = ImageSizes.SizeFor(ImagePresets.Grsai, model, aspect, tier);
        Assert.Equal(width, size.Width);
        Assert.Equal(height, size.Height);
        Assert.Equal(tier, size.Tier);
    }

    [Fact]
    public void GrsaiAutoAspect_IsMarkedAuto()
    {
        var size = ImageSizes.SizeFor(ImagePresets.Grsai, "gpt-image-2.6-sunburst", "auto", "2K");
        Assert.True(size.IsAuto);
        Assert.Equal("自动", size.Text);
    }

    [Fact]
    public void OpenAiCompatBody_SendsTransparentQualityAndFormat_ForGptModels()
    {
        var size = new ImageSizeOption("1:1", 1024, 1024, "1K");
        var body = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Custom,
            "gpt-image-2.6-sunburst",
            "  一只猫  ",
            size,
            new ImageGenOptions("high", Transparent: true, Format: "png"),
            count: 2);

        Assert.Equal("一只猫", (string?)body["prompt"]);
        Assert.Equal("1024x1024", (string?)body["size"]);
        Assert.Equal(2, body["n"]!.GetValue<int>());
        Assert.Equal("transparent", (string?)body["background"]);
        Assert.Equal("high", (string?)body["quality"]);
        Assert.Equal("png", (string?)body["output_format"]);
    }

    [Fact]
    public void ArkBody_ForcesPngWhenTransparent()
    {
        var size = new ImageSizeOption("1:1", 1024, 1024, "1K");
        var body = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Ark,
            "doubao-seedream-5-5-261028",
            "一只猫",
            size,
            new ImageGenOptions(Quality: "auto", Transparent: true, Format: "jpeg"),
            count: 1);

        Assert.Equal("transparent", (string?)body["background"]);
        Assert.Equal("png", (string?)body["output_format"]);

        var opaque = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Ark,
            "doubao-seedream-5-5-261028",
            "一只猫",
            size,
            new ImageGenOptions(Quality: "auto", Transparent: false, Format: "jpeg"),
            count: 1);
        Assert.Null(opaque["background"]);
        Assert.Equal("jpeg", (string?)opaque["output_format"]);
    }

    [Fact]
    public void SiliconFlowBody_KeepsOriginalFieldsOnly()
    {
        var size = new ImageSizeOption("1:1", 1024, 1024, "1K");
        var body = ImageGenClient.BuildOpenAiBody(
            ImagePresets.SiliconFlow,
            "Qwen/Qwen-Image",
            "一只猫",
            size,
            new ImageGenOptions(Transparent: true, Format: "png"),
            count: 2);

        Assert.Equal("1024x1024", (string?)body["image_size"]);
        Assert.Equal(2, body["batch_size"]!.GetValue<int>());
        Assert.Null(body["n"]);
        Assert.Null(body["background"]);
        Assert.Null(body["output_format"]);
    }

    [Fact]
    public void GrsaiBody_ProModelSendsPixelAspectAndAllExtras()
    {
        var size = ImageSizes.SizeFor(ImagePresets.Grsai, "gpt-image-2.6-flare", "16:9", "2K");
        var body = ImageGenClient.BuildGrsaiBody(
            "gpt-image-2.6-flare",
            "一只猫",
            size,
            new ImageGenOptions("high", Transparent: true, Format: "gif"));

        Assert.Equal("2048x1152", (string?)body["aspectRatio"]);
        Assert.Equal("high", (string?)body["quality"]);
        Assert.Equal("transparent", (string?)body["background"]);
        Assert.Equal("gif", (string?)body["outputFormat"]);
        Assert.Equal("json", (string?)body["replyType"]);
    }

    [Fact]
    public void GrsaiBody_BaseModelSendsRatioString()
    {
        var size = ImageSizes.SizeFor(ImagePresets.Grsai, "gpt-image-2.5", "16:9", "1K");
        var body = ImageGenClient.BuildGrsaiBody(
            "gpt-image-2.5",
            "一只猫",
            size,
            new ImageGenOptions("auto", Transparent: true, Format: "png"));

        Assert.Equal("16:9", (string?)body["aspectRatio"]);
        Assert.Equal("auto", (string?)body["quality"]);
        Assert.Equal("transparent", (string?)body["background"]);
        Assert.Null(body["outputFormat"]);
    }

    [Fact]
    public void GrsaiBody_NanoBananaSendsImageSizeAndPromptTransparent()
    {
        var size = new ImageSizeOption("16:9", 0, 0, "2K");
        var body = ImageGenClient.BuildGrsaiBody(
            "nano-banana-3",
            "一只猫",
            size,
            new ImageGenOptions("", Transparent: true, Format: "png"));

        Assert.Equal("16:9", (string?)body["aspectRatio"]);
        Assert.Equal("2K", (string?)body["imageSize"]);
        Assert.Null(body["quality"]);
        Assert.Null(body["background"]);
        Assert.Null(body["outputFormat"]);
        Assert.Contains("透明通道", (string?)body["prompt"]);

        var opaque = ImageGenClient.BuildGrsaiBody(
            "nano-banana-3",
            "一只猫",
            size,
            new ImageGenOptions("", Transparent: false, Format: "png"));
        Assert.Equal("一只猫", (string?)opaque["prompt"]);
    }

    [Fact]
    public void OpenAiBody_AttachesReferenceImagesPerPreset()
    {
        var size = new ImageSizeOption("1:1", 1024, 1024, "1K");
        var options = new ImageGenOptions();
        var one = new[] { new AiImage("image/png", "AAAA", 8, 8) };
        AiImage[] two =
        [
            new AiImage("image/png", "AAAA", 8, 8),
            new AiImage("image/jpeg", "BBBB", 8, 8),
        ];

        // 方舟 / 自定义：单张字符串、多张数组，都是 data URL
        var ark = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Ark, "doubao-seedream-4-0-250828", "改成水彩风", size, options, 1, one);
        Assert.Equal("data:image/png;base64,AAAA", (string?)ark["image"]);

        var arkMany = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Ark, "doubao-seedream-4-0-250828", "融合两张图", size, options, 1, two);
        var images = Assert.IsType<JsonArray>(arkMany["image"]);
        Assert.Equal(2, images.Count);
        Assert.Equal("data:image/png;base64,AAAA", (string?)images[0]);
        Assert.Equal("data:image/jpeg;base64,BBBB", (string?)images[1]);

        var custom = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Custom, "gpt-image-1", "改成水彩风", size, options, 1, one);
        Assert.Equal("data:image/png;base64,AAAA", (string?)custom["image"]);

        // 硅基流动：images 数组，每项 { url }
        var sf = ImageGenClient.BuildOpenAiBody(
            ImagePresets.SiliconFlow, "Qwen/Qwen-Image", "改成水彩风", size, options, 1, one);
        var sfImages = Assert.IsType<JsonArray>(sf["images"]);
        Assert.Equal("data:image/png;base64,AAAA", (string?)sfImages[0]!["url"]);

        // 不带参考图时这几个字段不该出现
        var plain = ImageGenClient.BuildOpenAiBody(
            ImagePresets.Ark, "doubao-seedream-4-0-250828", "一只猫", size, options, 1);
        Assert.Null(plain["image"]);
        Assert.Null(plain["images"]);
    }

    [Fact]
    public void GrsaiBody_AttachesReferenceImages()
    {
        var size = new ImageSizeOption("16:9", 0, 0, "2K");
        var references = new[]
        {
            new AiImage("image/png", "AAAA", 8, 8),
            new AiImage("image/webp", "BBBB", 8, 8),
        };

        var body = ImageGenClient.BuildGrsaiBody(
            "nano-banana-3", "把两张图合成", size, new ImageGenOptions(), references);

        var images = Assert.IsType<JsonArray>(body["images"]);
        Assert.Equal(2, images.Count);
        Assert.Equal("data:image/png;base64,AAAA", (string?)images[0]);
        Assert.Equal("data:image/webp;base64,BBBB", (string?)images[1]);

        var plain = ImageGenClient.BuildGrsaiBody(
            "nano-banana-3", "一只猫", size, new ImageGenOptions());
        Assert.Null(plain["images"]);
    }
}