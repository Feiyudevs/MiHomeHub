// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace MiHomeHub.Services;

/// <summary>
/// 主色调：把 Brushes.axaml 里整套品牌紫派生色（强调色、选中底、软背景、渐变、指示灯、图钉…）
/// 按用户选的颜色整体重算一遍，深色 / 浅色两套主题字典各改一份，运行时即时生效。
///
/// 做法不是逐个色键写死公式，而是保留设计稿里的相对关系：
/// 每个色键相对主色有多少明度差、多少色相偏移、多少透明度，换色后原样保留。
/// 只改写「色相落在品牌紫窗口内」的色键——中性灰（#0F172A 一类，色相 222 附近）、
/// 语义色（绿 / 蓝 / 橙 / 粉）全部原样不动。
///
/// 另一条硬约束写在最后：压着纯白文字 / 白图标的实色块（主按钮、实心填充、菜单选中底、电源键开启态）
/// 无论主色挑得多亮，都要压到与白字 4.5:1 以上，白字才不会糊进色块里。
///
/// 首次改写前会把原始色值抓一份快照，之后反复换色都从快照重算，不会越改越偏。
/// </summary>
public static class AccentStore
{
    /// <summary>
    /// 默认主色：品牌紫。取的是「实心紫压白字读得出来」那一档（对白色 4.78:1），
    /// 与 <see cref="ViewModels.AccentVm.PresetHexes"/> 首支同值；设计稿的原始色值仍在 Brushes.axaml 里，
    /// 选默认色时走原值还原。
    /// </summary>
    public const string DefaultHex = "#7159F0";

    // 品牌紫窗口：只认紫到靛这一段。窗口外是中性灰与语义色。
    private const double HueMin = 238;
    private const double HueMax = 268;
    private const double MinSaturation = 25;

    // 设计稿锚点：深色主色 #8B7CFF（H247 / L74），浅色主色 #8E83F0（H246 / L73）。
    private const double AnchorHueDark = 247;
    private const double AnchorLuminanceDark = 74;
    private const double AnchorHueLight = 246;
    private const double AnchorLuminanceLight = 73;

    private static readonly List<Slot> Slots = new();
    private static bool _captured;
    private static string _hex = DefaultHex;

    /// <summary>色值是否真的写进过主题字典；同色再点直接跳过，避免无谓的整屏重算。</summary>
    private static bool _applied;

    /// <summary>当前主色（#RRGGBB）。</summary>
    public static string Hex => _hex;

    /// <summary>主色改完、资源已经落到主题字典之后触发。</summary>
    public static event Action? Changed;

    /// <summary>按持久化的主色启动一次；应用资源尚未加载时静默跳过。</summary>
    public static void Load() => Apply(ThemeStore.AccentHex);

    /// <summary>
    /// 换主色：空值回到默认紫。<paramref name="hex"/> 支持 #RGB / #RRGGBB / 颜色名。
    /// </summary>
    public static void Apply(string? hex)
    {
        var next = Normalize(hex);
        // 点到当前主色不再整屏重算一遍
        if (_applied && string.Equals(next, _hex, StringComparison.OrdinalIgnoreCase)) return;
        _hex = next;

        var host = ThemeHost();
        if (host is not null)
        {
            Capture(host);
            if (Slots.Count > 0)
            {
                ToHsl(Color.Parse(_hex), out var hue, out var saturation, out var luminance);
                var dark = BuildRemap(hue, saturation, luminance, light: false);
                var light = BuildRemap(hue, saturation, luminance, light: true);
                // 默认紫直接还原设计稿原值：走一遍 HSL 往返会带来 1/255 的取整漂移，没必要
                var isDefault = string.Equals(_hex, DefaultHex, StringComparison.OrdinalIgnoreCase);

                // 关键：按主题字典整批写回（SetItems 只在最后广播一次）。
                // 逐个 key 赋值会让每个色键各触发一轮全界面 DynamicResource 重算，
                // 几十个键叠起来就是切个主色卡一两秒；整批写回只剩每个主题一次刷新。
                var batches = new Dictionary<ResourceDictionary, List<KeyValuePair<object, object?>>>();
                var computed = new List<(Slot Slot, object? Value)>(Slots.Count);

                foreach (var slot in Slots)
                {
                    object? value = slot.Original;
                    if (!isDefault)
                    {
                        // GlassAccent* 只压在恒深色的玻璃浮层上（音量、音箱、菜单、房间选择），
                        // 这些窗声明的主题变体是浅色但底子是深玻璃，统一按深色档换算才不会偏暗。
                        var useLight = slot.Variant == ThemeVariant.Light
                            && !slot.Key.ToString()!.StartsWith("GlassAccent", StringComparison.Ordinal);

                        value = Rebuild(slot.Original, useLight ? light : dark) ?? slot.Original;
                    }
                    computed.Add((slot, value));
                }

                // 上面压着纯白字 / 白图标的实色块：主色再亮也得压到 4.5:1 以上，
                // 否则白字直接糊在色块里（青、绿、橙这些在高亮度时只有 2:1 出头）。
                // 按「色族」整体等比压深，按钮的常态 / 悬停 / 按压才不会各自压成同一档、按下去看不出反馈。
                var scales = InkScales(computed);
                foreach (var (slot, value) in computed)
                {
                    if (!batches.TryGetValue(slot.Dictionary, out var batch))
                        batches[slot.Dictionary] = batch = new List<KeyValuePair<object, object?>>();

                    var final = slot.InkFamily >= 0 && value is not null
                        ? ApplyInkScale(value!, scales[(slot.Variant, slot.InkFamily)])
                        : value;

                    batch.Add(new KeyValuePair<object, object?>(slot.Key, final));
                }

                // SetItems 内部写完统一 RaiseResourcesChanged，宿主会自己广播给界面；
                // 不再额外 NotifyHostedResourcesChanged（那会再多一轮全量重算）。
                foreach (var (dictionary, batch) in batches)
                    dictionary.SetItems(batch);
                _applied = true;
            }
        }

        Changed?.Invoke();
    }

    /// <summary>取某个主题变体下当前的色值（桌面分区那类恒浅色的浮层要在代码里取浅色档）。</summary>
    public static IBrush? Find(string key, ThemeVariant variant)
    {
        var host = ThemeHost();
        if (host is null) return null;
        if (!host.ThemeDictionaries.TryGetValue(variant, out var provider)) return null;
        if (provider is not ResourceDictionary dictionary) return null;
        return dictionary.TryGetResource(key, variant, out var value) ? value as IBrush : null;
    }

    /// <summary>统一成 #RRGGBB；解析不了就回默认紫。</summary>
    public static string Normalize(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return DefaultHex;
        return Color.TryParse(hex.Trim(), out var color)
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : DefaultHex;
    }

    private sealed class Slot
    {
        public required ResourceDictionary Dictionary { get; init; }
        public required object Key { get; init; }
        public required object Original { get; init; }
        public required ThemeVariant Variant { get; init; }

        /// <summary>所属「白字色族」下标；-1 表示不压白字（普通强调色、软底、阴影…）。</summary>
        public required int InkFamily { get; init; }
    }

    /// <summary>一次换色的换算参数：色相偏移、饱和度比例、明度位移。</summary>
    private readonly record struct Remap(double HueShift, double SaturationScale, double LuminanceDelta, double AnchorLuminance);

    // ===== 资源定位 =====

    private static ResourceDictionary? ThemeHost()
    {
        if (Application.Current is not { } app) return null;

        // 先查一次已知色键：App.axaml 里的 ResourceInclude 是懒加载的，
        // 不先触发一次查找，MergedDictionaries 里拿到的还是没装内容的外壳。
        app.TryGetResource("AccentBrush", ThemeVariant.Dark, out _);

        return FindThemeHost(app.Resources);
    }

    private static ResourceDictionary? FindThemeHost(IResourceDictionary root)
    {
        // Brushes.axaml 这种整份资源文件是以 ResourceInclude 的形式挂在 MergedDictionaries 上的，
        // 它只实现 IResourceProvider，不是 IResourceDictionary —— 内容在它懒加载出来的 Loaded 里。
        if (root is ResourceDictionary self && self.ThemeDictionaries.Count > 0) return self;

        foreach (var merged in root.MergedDictionaries)
        {
            var dictionary = merged switch
            {
                IResourceDictionary direct => direct,
                Avalonia.Markup.Xaml.Styling.ResourceInclude include => include.Loaded,
                _ => null,
            };

            if (dictionary is null) continue;
            if (FindThemeHost(dictionary) is { } nested) return nested;
        }
        return null;
    }

    /// <summary>第一次改写前抓快照：原始色值留一份，后续换色都从它重算。</summary>
    private static void Capture(ResourceDictionary host)
    {
        if (_captured) return;

        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            if (!host.ThemeDictionaries.TryGetValue(variant, out var provider)) continue;
            if (provider is not ResourceDictionary dictionary) continue;

            foreach (var key in new List<object>(dictionary.Keys))
            {
                var value = dictionary[key];
                if (value is null || !CarriesAccent(value, key)) continue;
                Slots.Add(new Slot
                {
                    Dictionary = dictionary,
                    Key = key,
                    Original = value,
                    Variant = variant,
                    InkFamily = InkFamilyOf(key),
                });
            }
        }

        _captured = Slots.Count > 0;
    }

    private static bool CarriesAccent(object value, object key)
    {
        // 淡入起点（SelBgFromBrush 这类）自己 alpha 是 0，按 RGB 判一次：
        // 否则悬停色被压深后，淡入第一帧还是原来那支浅色，手快能看到闪一下
        if (value is ISolidColorBrush fade && fade.Color.A == 0 && InkFamilyOf(key) >= 0)
            return IsAccent(Color.FromArgb(255, fade.Color.R, fade.Color.G, fade.Color.B));

        return CarriesAccent(value);
    }

    private static bool CarriesAccent(object value) => value switch
    {
        Color color => IsAccent(color),
        ISolidColorBrush solid => IsAccent(solid.Color),
        LinearGradientBrush gradient => AnyAccentStop(gradient),
        BoxShadows shadows => AnyAccentShadow(shadows),
        _ => false,
    };

    private static bool AnyAccentStop(LinearGradientBrush brush)
    {
        foreach (var stop in brush.GradientStops)
            if (IsAccent(stop.Color)) return true;
        return false;
    }

    private static bool AnyAccentShadow(BoxShadows shadows)
    {
        for (var i = 0; i < shadows.Count; i++)
            if (IsAccent(shadows[i].Color)) return true;
        return false;
    }

    private static bool IsAccent(Color color)
    {
        if (color.A == 0) return false;
        ToHsl(color, out var hue, out var saturation, out _);
        return saturation * 100 >= MinSaturation && hue >= HueMin && hue <= HueMax;
    }

    // ===== 换算 =====

    private static Remap BuildRemap(double hue, double saturation, double luminance, bool light)
    {
        var anchorHue = light ? AnchorHueLight : AnchorHueDark;
        var anchorLuminance = (light ? AnchorLuminanceLight : AnchorLuminanceDark) / 100.0;

        // 明度只做小幅跟随：主色还要压在深/浅底上读得出来，
        // 不能因为选了很亮或很暗的颜色就把整屏选中态糊掉。深色主题偏亮一档，浅色主题偏沉一档。
        var delta = light
            ? Math.Clamp(luminance - anchorLuminance, -0.14, 0.04)
            : Math.Clamp(luminance - anchorLuminance, -0.10, 0.06);

        return new Remap(hue - anchorHue, Math.Clamp(saturation, 0, 1), delta, anchorLuminance);
    }

    private static object? Rebuild(object value, in Remap remap)
    {
        switch (value)
        {
            case Color color:
                return TryRemap(color, remap, out var remapped) ? remapped : null;

            case LinearGradientBrush gradient:
                {
                    var changed = false;
                    var brush = new LinearGradientBrush
                    {
                        StartPoint = gradient.StartPoint,
                        EndPoint = gradient.EndPoint,
                        Opacity = gradient.Opacity,
                    };
                    foreach (var stop in gradient.GradientStops)
                    {
                        var color = stop.Color;
                        if (TryRemap(color, remap, out var next))
                        {
                            color = next;
                            changed = true;
                        }
                        brush.GradientStops.Add(new GradientStop(color, stop.Offset));
                    }
                    return changed ? brush : null;
                }

            case ISolidColorBrush solid:
                return TryRemap(solid.Color, remap, out var solidColor)
                    ? new SolidColorBrush(solidColor, solid.Opacity)
                    : null;

            case BoxShadows shadows:
                {
                    var boxes = new List<BoxShadow>(shadows.Count);
                    var changed = false;
                    for (var i = 0; i < shadows.Count; i++)
                    {
                        var shadow = shadows[i];
                        var color = shadow.Color;
                        if (TryRemap(color, remap, out var next))
                        {
                            color = next;
                            changed = true;
                        }
                        boxes.Add(new BoxShadow
                        {
                            OffsetX = shadow.OffsetX,
                            OffsetY = shadow.OffsetY,
                            Blur = shadow.Blur,
                            Spread = shadow.Spread,
                            IsInset = shadow.IsInset,
                            Color = color,
                        });
                    }
                    if (!changed || boxes.Count == 0) return null;
                    return new BoxShadows(boxes[0], boxes.GetRange(1, boxes.Count - 1).ToArray());
                }

            default:
                return null;
        }
    }

    private static bool TryRemap(Color color, in Remap remap, out Color result)
    {
        result = color;
        if (color.A == 0) return false;

        ToHsl(color, out var hue, out var saturation, out var luminance);
        if (saturation < MinSaturation / 100.0 || hue < HueMin || hue > HueMax) return false;

        hue += remap.HueShift;
        while (hue < 0) hue += 360;
        while (hue >= 360) hue -= 360;

        var mappedSaturation = Math.Clamp(saturation * remap.SaturationScale, 0, 1);

        // 离锚点越远，明度位移衰减越多：
        // 近白（墙开键面、柔光、选中卡底）和近黑（选中卡底）都只挪一点点，否则整块面板会脏掉。
        var distance = Math.Abs(luminance - remap.AnchorLuminance);
        var damping = Math.Clamp(1 - distance / 0.35, 0.15, 1.0);
        var mappedLuminance = Math.Clamp(luminance + remap.LuminanceDelta * damping, 0.03, 0.97);

        result = FromHsl(hue, mappedSaturation, mappedLuminance, color.A);
        return true;
    }

    // ===== 白字可读性 =====

    /// <summary>
    /// 上面压纯白文字 / 白图标的实色块，按色族分组：同一族里是「常态 / 悬停 / 按压 / 淡入起点」，
    /// 要整体等比压深才留得住这几档之间的深浅差，逐支各压各的会全塌成同一档、按下去看不出反馈。
    /// <para>
    /// 反过来，<c>AccentInkBrush</c> / <c>SelTextBrush</c> 这类本身就是那支白字，不在名单里。
    /// </para>
    /// </summary>
    private static readonly string[][] InkFamilies =
    [
        ["AccentFillBrush", "AccentFillHoverBrush", "AccentFillPressBrush"],
        ["MainActionBrush", "MainActionHoverBrush", "MainActionPressBrush"],
        ["PrimaryBtnBrush"],
        ["BrandBrush"],
        ["SelBgBrush", "SelBgHoverBrush", "SelBgPressBrush", "SelBgFromBrush"],
        ["PowerOnBrush"],
    ];

    private static readonly Dictionary<string, int> InkFamilyIndex = BuildInkFamilyIndex();

    private static Dictionary<string, int> BuildInkFamilyIndex()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < InkFamilies.Length; i++)
            foreach (var name in InkFamilies[i]) map[name] = i;
        return map;
    }

    private static int InkFamilyOf(object key)
        => key is string name && InkFamilyIndex.TryGetValue(name, out var index) ? index : -1;

    /// <summary>白字下限：WCAG AA 正文档 4.5:1。</summary>
    private const double MinInkContrast = 4.5;

    /// <summary>压深目标：比 4.5 多留一点，抵消 8 位取整的误差。</summary>
    private const double InkTargetContrast = 4.62;

    /// <summary>
    /// 每个「主题变体 × 色族」要压掉的感知明度（OKLab 的 L）。
    /// 族里最吃紧那支定档，同族其他支一起减同样多 —— 减法而不是乘法，
    /// 常态 / 悬停 / 按压之间的深浅差才一点不歪。
    /// </summary>
    private static Dictionary<(ThemeVariant Variant, int Family), double> InkScales(
        List<(Slot Slot, object? Value)> computed)
    {
        var scales = new Dictionary<(ThemeVariant, int), double>();
        foreach (var (slot, value) in computed)
        {
            if (slot.InkFamily < 0 || value is null) continue;

            var id = (slot.Variant, slot.InkFamily);
            var delta = 0.0;
            foreach (var color in InkColors(value!)) delta = Math.Max(delta, DeepenDelta(color));

            if (!scales.TryGetValue(id, out var current) || delta > current) scales[id] = delta;
        }
        return scales;
    }

    private static IEnumerable<Color> InkColors(object value)
    {
        switch (value)
        {
            case Color color:
                yield return color;
                break;

            case LinearGradientBrush gradient:
                foreach (var stop in gradient.GradientStops) yield return stop.Color;
                break;

            case ISolidColorBrush solid:
                yield return solid.Color;
                break;
        }
    }

    /// <summary>
    /// 单支颜色要压掉多少感知明度才能让白字过线：二分找「刚好过线的那一档」。
    /// 已经在线上面的返回 0，不白压。
    /// </summary>
    private static double DeepenDelta(Color color)
    {
        if (ContrastWithWhite(color) >= MinInkContrast) return 0;

        var lch = ToOklch(color);

        var low = 0.0;           // 原样：不够
        var high = lch.L;        // 压到全黑：肯定够
        for (var i = 0; i < 22; i++)
        {
            var mid = (low + high) / 2;
            var candidate = FromOklchInGamut(Math.Max(0, lch.L - mid), lch.C, lch.Hue, color.A);
            if (ContrastWithWhite(candidate) >= InkTargetContrast) high = mid;
            else low = mid;
        }
        return high;
    }

    private static object? ApplyInkScale(object value, double delta)
    {
        if (delta <= 0.0005) return value;

        switch (value)
        {
            case Color color:
                return Deepened(color, delta);

            case LinearGradientBrush gradient:
                {
                    var brush = new LinearGradientBrush
                    {
                        StartPoint = gradient.StartPoint,
                        EndPoint = gradient.EndPoint,
                        Opacity = gradient.Opacity,
                    };
                    foreach (var stop in gradient.GradientStops)
                        brush.GradientStops.Add(new GradientStop(Deepened(stop.Color, delta), stop.Offset));
                    return brush;
                }

            case ISolidColorBrush solid:
                return new SolidColorBrush(Deepened(solid.Color, delta), solid.Opacity);

            default:
                return value;
        }
    }

    /// <summary>
    /// 在 OKLab 里只压明度、不动色相和彩度：压完是同一支颜色的深一档，
    /// 不会像线性 RGB 等比乘法那样越压越灰，也不会像压 HSL 明度那样把饱和度顶满。
    /// </summary>
    private static Color Deepened(Color color, double delta)
    {
        var lch = ToOklch(color);
        return FromOklchInGamut(Math.Max(0, lch.L - delta), lch.C, lch.Hue, color.A);
    }

    /// <summary>
    /// 与纯白的对比度（1~21）：按 WCAG 相对亮度的定义算，透明位不参与。
    /// </summary>
    private static double ContrastWithWhite(Color color)
        => 1.05 / (RelativeLuminance(color) + 0.05);

    private static double RelativeLuminance(Color color)
        => 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);

    private static double Linearize(byte channel)
    {
        var s = channel / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    /// <summary>线性 RGB 取回 sRGB（<see cref="Linearize"/> 的反向）。</summary>
    private static double Encode(double linear)
    {
        if (linear <= 0.0031308) return linear * 12.92;
        return 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
    }

    // ===== OKLab =====

    /// <summary>OKLCH：L 是感知明度、C 是彩度、Hue 是色相（度）。</summary>
    private readonly record struct Oklch(double L, double C, double Hue);

    private static Oklch ToOklch(Color color)
    {
        var r = Linearize(color.R);
        var g = Linearize(color.G);
        var b = Linearize(color.B);

        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);

        var lightness = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
        var a = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
        var bb = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;

        var chroma = Math.Sqrt(a * a + bb * bb);
        var hue = chroma < 1e-6 ? 0 : Math.Atan2(bb, a) * 180 / Math.PI;
        if (hue < 0) hue += 360;

        return new Oklch(lightness, chroma, hue);
    }

    /// <summary>
    /// OKLCH 回到 sRGB：超出色域时把彩度往回收（色相与明度不动），
    /// 直到落回可显示范围 —— 直接截断通道会把色相掰歪。
    /// </summary>
    private static Color FromOklchInGamut(double lightness, double chroma, double hue, byte alpha)
    {
        var current = chroma;
        for (var i = 0; i < 14; i++)
        {
            if (TryFromOklch(lightness, current, hue, alpha, out var color)) return color;
            current *= 0.75;
        }
        TryFromOklch(lightness, 0, hue, alpha, out var gray);
        return gray;
    }

    private static bool TryFromOklch(double lightness, double chroma, double hue, byte alpha, out Color color)
    {
        var rad = hue * Math.PI / 180;
        var a = chroma * Math.Cos(rad);
        var bb = chroma * Math.Sin(rad);

        var l = lightness + 0.3963377774 * a + 0.2158037573 * bb;
        var m = lightness - 0.1055613458 * a - 0.0638541728 * bb;
        var s = lightness - 0.0894841775 * a - 1.2914855480 * bb;

        var l3 = l * l * l;
        var m3 = m * m * m;
        var s3 = s * s * s;

        var r = 4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3;
        var g = -1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3;
        var b = -0.0041960863 * l3 - 0.7034186147 * m3 + 1.7076147010 * s3;

        const double tolerance = 0.0005;
        var inGamut = r >= -tolerance && r <= 1 + tolerance
                      && g >= -tolerance && g <= 1 + tolerance
                      && b >= -tolerance && b <= 1 + tolerance;

        color = Color.FromArgb(alpha, Channel(r), Channel(g), Channel(b));
        return inGamut;

        static byte Channel(double linear)
            => (byte)Math.Clamp(Math.Round(Encode(Math.Clamp(linear, 0, 1)) * 255), 0, 255);
    }

    // ===== HSL =====

    private static void ToHsl(Color color, out double hue, out double saturation, out double luminance)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        luminance = (max + min) / 2;

        if (max <= min)
        {
            hue = 0;
            saturation = 0;
            return;
        }

        var delta = max - min;
        saturation = luminance > 0.5 ? delta / (2 - max - min) : delta / (max + min);

        if (max == r) hue = ((g - b) / delta + (g < b ? 6 : 0)) * 60;
        else if (max == g) hue = ((b - r) / delta + 2) * 60;
        else hue = ((r - g) / delta + 4) * 60;
    }

    private static Color FromHsl(double hue, double saturation, double luminance, byte alpha)
    {
        if (saturation <= 0)
        {
            var gray = (byte)Math.Round(Math.Clamp(luminance, 0, 1) * 255);
            return Color.FromArgb(alpha, gray, gray, gray);
        }

        var q = luminance < 0.5
            ? luminance * (1 + saturation)
            : luminance + saturation - luminance * saturation;
        var p = 2 * luminance - q;
        var h = hue / 360.0;

        return Color.FromArgb(alpha, Channel(p, q, h + 1.0 / 3), Channel(p, q, h), Channel(p, q, h - 1.0 / 3));

        static byte Channel(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            double value;
            if (t < 1.0 / 6) value = p + (q - p) * 6 * t;
            else if (t < 1.0 / 2) value = q;
            else if (t < 2.0 / 3) value = p + (q - p) * (2.0 / 3 - t) * 6;
            else value = p;
            return (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
        }
    }
}
