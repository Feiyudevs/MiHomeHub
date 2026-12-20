// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MiHomeHub.Models;

/// <summary>
/// 一个生图模型支持的参数集合：画幅、清晰度、渲染质量、透明底与输出格式。
/// 界面按它决定露出哪些选项，客户端按它决定发哪些字段；不支持的参数一律不下发。
/// </summary>
public sealed record ImageModelSpec(
    IReadOnlyList<string> Aspects,
    IReadOnlyList<string> Tiers,
    IReadOnlyList<string> Qualities,
    bool Transparent,
    IReadOnlyList<string> Formats);

/// <summary>
/// 各家生图模型的能力目录：按厂商 + 型号名给出参数范围。
/// 依据：Grsai API 文档（GPT Image / Nano Banana 系列）与火山方舟 Seedream 接口说明。
/// </summary>
public static class ImageModelCatalog
{
    public static readonly IReadOnlyList<string> BasicAspects = ["1:1", "4:3", "3:4", "16:9", "9:16"];

    /// <summary>常见宽画幅：Gemini 原生 imageConfig 认这些比例。</summary>
    public static readonly IReadOnlyList<string> WideAspects =
        ["1:1", "4:3", "3:4", "16:9", "9:16", "3:2", "2:3", "5:4", "4:5", "21:9"];

    /// <summary>GPT Image 基础款（gpt-image-2 / 2.5 / 2.6）：可用比例写法。</summary>
    private static readonly IReadOnlyList<string> GptBaseAspects =
    [
        "1:1", "4:3", "3:4", "16:9", "9:16", "3:2", "2:3", "5:4", "4:5",
        "21:9", "9:21", "2:1", "1:2", "auto",
    ];

    /// <summary>GPT Image 像素款（vip / flare / sunburst）：多出 1:3 与 3:1，只认像素值。</summary>
    private static readonly IReadOnlyList<string> GptProAspects =
    [
        "1:1", "4:3", "3:4", "16:9", "9:16", "3:2", "2:3", "5:4", "4:5",
        "21:9", "9:21", "2:1", "1:2", "1:3", "3:1", "auto",
    ];

    private static readonly IReadOnlyList<string> NanoAspects =
    [
        "1:1", "4:3", "3:4", "16:9", "9:16", "3:2", "2:3", "5:4", "4:5", "21:9", "auto",
    ];

    /// <summary>nano-banana-2 / 2.1 / 3 额外支持的超长比例。</summary>
    private static readonly IReadOnlyList<string> NanoWideAspects =
    [
        "1:1", "4:3", "3:4", "16:9", "9:16", "3:2", "2:3", "5:4", "4:5", "21:9",
        "1:4", "4:1", "1:8", "8:1", "auto",
    ];

    private static readonly IReadOnlyList<string> Tiers3 = ["1K", "2K", "4K"];

    private static readonly IReadOnlyList<string> OnlyPng = ["png"];

    /// <summary>模型是不是 GPT Image 系列（含 vip / flare / sunburst 变体）。</summary>
    public static bool IsGptImage(string? model) =>
        ShortName(model).StartsWith("gpt-image", StringComparison.Ordinal);

    /// <summary>GPT Image 的像素款：只认 1024x1024 这类像素值，不支持 16:9 这种比例写法。</summary>
    public static bool IsGptPro(string? model)
    {
        var name = ShortName(model);
        return name.Contains("vip", StringComparison.Ordinal)
               || name.Contains("flare", StringComparison.Ordinal)
               || name.Contains("sunburst", StringComparison.Ordinal);
    }

    public static bool IsNanoBanana(string? model) =>
        ShortName(model).StartsWith("nano-banana", StringComparison.Ordinal);

    /// <summary>按厂商与型号取能力；认不出的模型走保守的通用档。</summary>
    public static ImageModelSpec For(string preset, string? model)
    {
        preset = ImagePresets.Normalize(preset);
        var name = ShortName(model);

        switch (preset)
        {
            case ImagePresets.Ark:
                IReadOnlyList<string> arkTiers = ["1K", "1.5K", "2K", "4K"];
                var seedream5 = name.Contains("seedream-5", StringComparison.Ordinal);
                // 透明底目前只有 Seedream 5.5 的文生图支持；5.0 系列的透明模式只接受透明参考图
                return new ImageModelSpec(
                    BasicAspects,
                    arkTiers,
                    [],
                    name.Contains("seedream-5-5", StringComparison.Ordinal),
                    seedream5 ? ["png", "jpeg"] : OnlyPng);

            case ImagePresets.DashScope:
                IReadOnlyList<string> dashTiers =
                    name.StartsWith("wan2.7-image-pro", StringComparison.Ordinal) ? Tiers3 :
                    name.StartsWith("wan2.7", StringComparison.Ordinal) || name.Contains("z-image", StringComparison.Ordinal)
                        ? ["1K", "2K"]
                        : ["1K"];
                return new ImageModelSpec(BasicAspects, dashTiers, [], false, OnlyPng);

            case ImagePresets.SiliconFlow:
                IReadOnlyList<string> sfTiers =
                    name.Contains("flux.2", StringComparison.Ordinal) || name.Contains("z-image", StringComparison.Ordinal)
                        ? ["1K", "2K"]
                        : ["1K"];
                return new ImageModelSpec(BasicAspects, sfTiers, [], false, OnlyPng);

            case ImagePresets.Google:
                return new ImageModelSpec(WideAspects, Tiers3, [], false, OnlyPng);
        }

        if (IsGptImage(name))
        {
            var pro = IsGptPro(name);
            var grsai = preset == ImagePresets.Grsai;
            // 比例写法与完整比例表只对 Grsai 的 /v1/api/generate 生效；
            // 走 OpenAI 兼容 /images/generations 时仍用通用五档 + 1K/2K/4K
            IReadOnlyList<string> aspects = grsai ? (pro ? GptProAspects : GptBaseAspects) : BasicAspects;
            IReadOnlyList<string> tiers = grsai && !pro ? ["1K"] : Tiers3;
            return new ImageModelSpec(aspects, tiers, GptQualities(name), true, GptFormats(name));
        }

        if (preset == ImagePresets.Grsai && IsNanoBanana(name))
        {
            var wide = name.StartsWith("nano-banana-2", StringComparison.Ordinal)
                       || name.StartsWith("nano-banana-3", StringComparison.Ordinal);
            // nano-banana-3 的透明度靠提示词控制
            return new ImageModelSpec(wide ? NanoWideAspects : NanoAspects, Tiers3, [], name == "nano-banana-3", OnlyPng);
        }

        return new ImageModelSpec(BasicAspects, Tiers3, [], false, OnlyPng);
    }

    /// <summary>GPT Image 的渲染质量档：按型号给出，文档没写的按 auto 处理。</summary>
    private static IReadOnlyList<string> GptQualities(string name)
    {
        if (name.Contains("sunburst", StringComparison.Ordinal))
        {
            // 文档口径：2.5-sunburst 支持到 max，2.6-sunburst 到 high
            return name.Contains("2.5", StringComparison.Ordinal)
                ? ["auto", "low", "medium", "high", "xhigh", "max"]
                : ["auto", "low", "medium", "high"];
        }

        if (name.Contains("flare", StringComparison.Ordinal) || name.Contains("vip", StringComparison.Ordinal))
            return ["auto", "low", "medium", "high"];

        return ["auto"];
    }

    /// <summary>GPT Image 的输出格式：2.6 系列支持 GIF，SVG 仅 gpt-image-2.6。</summary>
    private static IReadOnlyList<string> GptFormats(string name)
    {
        if (name == "gpt-image-2.6") return ["png", "gif", "svg"];
        if (name is "gpt-image-2.6-flare" or "gpt-image-2.6-sunburst") return ["png", "gif"];
        return OnlyPng;
    }

    private static string ShortName(string? model)
    {
        var name = (model ?? "").Trim().ToLowerInvariant();
        var slash = name.LastIndexOf('/');
        return slash >= 0 ? name[(slash + 1)..] : name;
    }
}