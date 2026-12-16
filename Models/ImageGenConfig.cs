// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MiHomeHub.Models;

/// <summary>
/// 一路绘图服务的配置。与聊天的 <see cref="AiProviderConfig"/> 分开存：
/// 绘图接口统一是 OpenAI 兼容的 <c>/images/generations</c>，差异只在地址、模型与 size 写法，
/// 没必要再背一套对话侧的协议字段。
/// <para>
/// <see cref="ApiKey"/> 只在内存里是明文；写盘前由 <c>ImageGenConfigStore</c> 走 <c>SecretStore</c> 加密。
/// </para>
/// </summary>
public sealed class ImageProviderConfig
{
    /// <summary>服务商 id：预设固定 <c>p:预设名</c>，自定义 <c>c:随机串</c>；空 = 尚未保存。</summary>
    public string Id { get; set; } = "";

    /// <summary>显示名：预设用预设名，自定义自己起名。</summary>
    public string Name { get; set; } = "";

    /// <summary>true = 用户自建的接口（地址与模型都可改）。</summary>
    public bool IsCustom { get; set; }

    /// <summary>来自哪家预设（ark / dashscope / siliconflow / openai / custom）。</summary>
    public string Preset { get; set; } = ImagePresets.Custom;

    /// <summary>接口根地址，如 <c>https://ark.cn-beijing.volces.com/api/v3</c>。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>API Key；留空时发请求前会给出「先填 Key」的提示。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>当前使用的模型名，原样透传给服务商。</summary>
    public string Model { get; set; } = "";

    /// <summary>这家服务商下可选的模型清单。</summary>
    public List<string> Models { get; set; } = new();

    /// <summary>地址和模型都填了才算配好；Key 是否必填交给服务端判断（本地服务可以空）。</summary>
    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>一家绘图服务的预设：名称、根地址、常用模型清单与显示名。</summary>
public sealed record ImagePresetInfo(
    string Key,
    string Name,
    string BaseUrl,
    IReadOnlyList<string> Models,
    IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>绘图服务的预设目录：接的是常见几家，换服务商就是换一行预设。</summary>
public static class ImagePresets
{
    public const string Ark = "ark";
    public const string DashScope = "dashscope";
    public const string SiliconFlow = "siliconflow";
    public const string Google = "google";
    public const string OpenAi = "openai";
    public const string Custom = "custom";

    /// <summary>预设顺序即设置页的展示顺序：国内常用在前，自定义兜底。</summary>
    /// <remarks>2026-12 更新：Seedream 5.5 / Wan 2.7 / FLUX.2 / GPT-Image 2.6，旧的 3.0、DALL·E 3 已经下线。</remarks>
    public static IReadOnlyList<ImagePresetInfo> All { get; } =
    [
        new(Ark, "火山方舟 · Seedream",
            "https://ark.cn-beijing.volces.com/api/v3",
            ["doubao-seedream-5-5-261028", "doubao-seedream-5-0-pro-260628",
             "doubao-seedream-5-0-flash-260915", "doubao-seedream-4-0-20260415"],
            new Dictionary<string, string>
            {
                ["doubao-seedream-5-5-261028"] = "Seedream 5.5",
                ["doubao-seedream-5-0-pro-260628"] = "Seedream 5.0 Pro",
                ["doubao-seedream-5-0-flash-260915"] = "Seedream 5.0 Flash",
                ["doubao-seedream-4-0-20260415"] = "Seedream 4.0",
            }),
        new(DashScope, "通义万相",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            ["wan2.7-image-pro", "wan2.7-image", "z-image-turbo", "wan2.6-t2i"],
            new Dictionary<string, string>
            {
                ["wan2.7-image-pro"] = "Wan 2.7 Pro",
                ["wan2.7-image"] = "Wan 2.7",
                ["z-image-turbo"] = "Z-Image Turbo",
                ["wan2.6-t2i"] = "Wan 2.6",
            }),
        new(SiliconFlow, "硅基流动",
            "https://api.siliconflow.cn/v1",
            ["black-forest-labs/FLUX.2-pro", "black-forest-labs/FLUX.2-flex",
             "Tongyi-MAI/Z-Image-Turbo", "Qwen/Qwen-Image"],
            new Dictionary<string, string>
            {
                ["black-forest-labs/FLUX.2-pro"] = "FLUX.2 Pro",
                ["black-forest-labs/FLUX.2-flex"] = "FLUX.2 Flex",
                ["Tongyi-MAI/Z-Image-Turbo"] = "Z-Image Turbo",
                ["Qwen/Qwen-Image"] = "Qwen Image",
            }),
        new(Google, "Google · Gemini",
            "https://generativelanguage.googleapis.com/v1beta",
            ["gemini-nano-banana-3", "gemini-nano-banana-2.1",
             "gemini-3-pro-image", "gemini-3.1-flash-image"],
            new Dictionary<string, string>
            {
                ["gemini-nano-banana-3"] = "Nano Banana 3",
                ["gemini-nano-banana-2.1"] = "Nano Banana 2.1",
                ["gemini-3-pro-image"] = "Nano Banana Pro",
                ["gemini-3.1-flash-image"] = "Nano Banana 2",
            }),
        new(OpenAi, "OpenAI",
            "https://api.openai.com/v1",
            ["gpt-image-2.6-sunburst", "gpt-image-2.6-flare",
             "gpt-image-2.5-sunburst", "gpt-image-2.5-flare"],
            new Dictionary<string, string>
            {
                ["gpt-image-2.6-sunburst"] = "GPT-2.6 Sunburst",
                ["gpt-image-2.6-flare"] = "GPT-2.6 Flare",
                ["gpt-image-2.5-sunburst"] = "GPT-2.5 Sunburst",
                ["gpt-image-2.5-flare"] = "GPT-2.5 Flare",
            }),
        new(Custom, "自定义接口",
            "",
            []),
    ];

    /// <summary>旧目录里的型号：升级到新预设时清掉，免得下拉里还挂着已经下线的模型。</summary>
    private static readonly HashSet<string> Legacy = new(StringComparer.OrdinalIgnoreCase)
    {
        "doubao-seedream-4-0-250828", "doubao-seedream-3-0-t2i-250415",
        "wan2.5-t2i-preview", "wan2.2-t2i-plus", "wan2.2-t2i-flash",
        "wanx2.1-t2i-turbo", "wanx2.1-t2i-plus",
        "Kwai-Kolors/Kolors", "black-forest-labs/FLUX.1-schnell",
        "gpt-image-1", "gpt-image-2", "dall-e-3",
        "gemini-2.5-flash-image",
    };

    public static ImagePresetInfo? Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>认不出来的预设一律按自定义处理。</summary>
    public static string Normalize(string? key) => Find(key) is null ? Custom : (key ?? Custom);

    public static bool IsLegacy(string? model) =>
        !string.IsNullOrWhiteSpace(model) && Legacy.Contains(model);

    /// <summary>模型显示名：优先用预设里的短名，认不出来再收成 id 的尾巴。</summary>
    public static string LabelFor(string? preset, string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "未选模型";
        if (Find(preset)?.Labels is { } labels && labels.TryGetValue(model, out var label))
            return label;

        var name = model.Contains('/') ? model[(model.LastIndexOf('/') + 1)..] : model;
        name = Regex.Replace(name, @"-\d{6}$", "");
        return name.Replace("doubao-", "", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 一档出图尺寸：标签给界面看，宽高交给服务端。
/// 万相的兼容接口认「1024*1024」这种星号写法，其余几家都是 x。
/// </summary>
public sealed record ImageSizeOption(string Label, int Width, int Height, string Tier = "")
{
    public string Text => $"{Width}×{Height}";

    /// <summary>交给服务端的 size 字面量。</summary>
    public string Format(string preset) =>
        preset == ImagePresets.DashScope ? $"{Width}*{Height}" : $"{Width}x{Height}";
}

/// <summary>
/// 尺寸目录：画幅与清晰度分开选。
/// 画幅只决定比例（1:1 / 4:3 / 16:9…），清晰度按所选模型给 1K / 1.5K / 2K / 4K，
/// 最终宽高由两者相乘并按模型上限收一道，避免把 4K 方图这种超规格尺寸发出去换回 400。
/// </summary>
public static class ImageSizes
{
    /// <summary>画幅基准（1K 档）：比例即标签，宽高按这个比例等比放大。</summary>
    private static readonly ImageSizeOption[] Aspects =
    [
        new("1:1", 1024, 1024),
        new("4:3", 1152, 864),
        new("3:4", 864, 1152),
        new("16:9", 1280, 720),
        new("9:16", 720, 1280),
    ];

    public static IReadOnlyList<ImageSizeOption> AspectsFor(string preset, string model) => Aspects;

    /// <summary>这枚模型能出哪几档清晰度：旧模型只有 1K，新旗舰才给到 4K。</summary>
    public static IReadOnlyList<string> ResolutionsFor(string preset, string model)
    {
        var name = (model ?? "").ToLowerInvariant();
        preset = ImagePresets.Normalize(preset);

        switch (preset)
        {
            case ImagePresets.Ark:
                return ["1K", "1.5K", "2K", "4K"];

            case ImagePresets.DashScope:
                if (name.StartsWith("wan2.7-image-pro", StringComparison.Ordinal))
                    return ["1K", "2K", "4K"];
                if (name.StartsWith("wan2.7", StringComparison.Ordinal) || name.Contains("z-image", StringComparison.Ordinal))
                    return ["1K", "2K"];
                return ["1K"];

            case ImagePresets.SiliconFlow:
                if (name.Contains("flux.2", StringComparison.Ordinal) || name.Contains("z-image", StringComparison.Ordinal))
                    return ["1K", "2K"];
                return ["1K"];

            case ImagePresets.OpenAi:
            case ImagePresets.Google:
            case ImagePresets.Custom:
                return ["1K", "2K", "4K"];

            default:
                return ["1K"];
        }
    }

    public static string DefaultTierFor(string preset, string model)
    {
        var tiers = ResolutionsFor(preset, model);
        return tiers.Contains("2K", StringComparer.Ordinal) ? "2K" : tiers[0];
    }

    /// <summary>按画幅 + 清晰度算出最终宽高；模型不认识这一档时回落到它的默认档。</summary>
    public static ImageSizeOption SizeFor(string preset, string model, string? aspect, string? tier)
    {
        var aspectOption = Aspects.FirstOrDefault(a => string.Equals(a.Label, aspect, StringComparison.Ordinal))
                           ?? Aspects[0];
        var tiers = ResolutionsFor(preset, model);
        var quality = tiers.Contains(tier ?? "", StringComparer.Ordinal) ? tier! : DefaultTierFor(preset, model);
        var factor = quality switch
        {
            "1.5K" => 1.5,
            "2K" => 2.0,
            "4K" => 4.0,
            _ => 1.0,
        };

        var (maxSide, maxPixels) = LimitsFor(preset, model);
        var ratio = aspectOption.Width / (double)aspectOption.Height;
        var width = aspectOption.Width * factor;
        var height = aspectOption.Height * factor;

        if (width > maxSide)
        {
            height *= maxSide / width;
            width = maxSide;
        }

        if (width * height > maxPixels)
        {
            var shrink = Math.Sqrt(maxPixels / (width * height));
            width *= shrink;
            height *= shrink;
        }

        width = Math.Max(512, Math.Floor(width / 8) * 8);
        height = Math.Max(512, Math.Round(height / 8) * 8);
        while (width > 512 && height > 512 && width * height > maxPixels)
        {
            width -= 8;
            height = Math.Max(512, Math.Round(width / ratio / 8) * 8);
        }

        return new ImageSizeOption(aspectOption.Label, (int)width, (int)height, quality);
    }

    /// <summary>模型的上限：先按最长边收，再按总像素收；4K 方图在 Seedream 上会被收成 2880。</summary>
    private static (double MaxSide, double MaxPixels) LimitsFor(string preset, string model)
    {
        var name = (model ?? "").ToLowerInvariant();
        preset = ImagePresets.Normalize(preset);

        switch (preset)
        {
            case ImagePresets.Ark:
                return (4096, 8294400);

            case ImagePresets.DashScope:
                if (name.StartsWith("wan2.7-image-pro", StringComparison.Ordinal)) return (4096, 4096 * 4096);
                if (name.StartsWith("wan2.7", StringComparison.Ordinal)) return (2048, 2048 * 2048);
                if (name.Contains("z-image", StringComparison.Ordinal)) return (2048, 2048 * 2048);
                if (name.Contains("wan2.6", StringComparison.Ordinal)) return (1440, 1440 * 1440);
                return (1440, 1440 * 1440);

            case ImagePresets.SiliconFlow:
                if (name.Contains("flux.2", StringComparison.Ordinal)) return (2048, 2048 * 2048);
                if (name.Contains("z-image", StringComparison.Ordinal)) return (2048, 2048 * 2048);
                if (name.Contains("flux", StringComparison.Ordinal)) return (1536, 1536 * 1536);
                return (1664, 1664 * 1664);

            case ImagePresets.OpenAi:
                return (3840, 3840 * 3840);

            case ImagePresets.Google:
                return (3840, 3840 * 3840);

            default:
                return (4096, 4096 * 4096);
        }
    }

    public static ImageSizeOption DefaultFor(string preset, string model) =>
        SizeFor(preset, model, Aspects[0].Label, DefaultTierFor(preset, model));
}
