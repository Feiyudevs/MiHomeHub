// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 桌面分区外观：背景色 / 背景透明度 / 毛玻璃。
/// 改动即时生效（拖动滑杆就能看到），落盘做 400ms 节流，避免拖动过程反复写文件。
/// </summary>
public partial class DesktopAppearanceVm : ObservableObject
{
    /// <summary>
    /// 背景浓度的滑杆范围与默认值（百分比）。值直接就是卡片底色的 alpha，
    /// 屏幕上的最终浓度还要叠一层 DWM 磨砂染色（DesktopPalette.TintOpacity，随浓度联动）。
    /// 0% = 完全无底色、纯磨砂；100% 就是一块实心底色。
    /// </summary>
    public const double MinOpacityPercent = 0;
    public const double MaxOpacityPercent = 100;

    /// <summary>默认浓度：DeskBox 那一档（= DesktopPalette.DefaultDensity）。</summary>
    public const double DefaultOpacityPercent = 34;

    /// <summary>
    /// 分区底色预设：前 7 色照抄 Zonex（SettingsWindow.FenceColorPresetList），
    /// 末尾加一支白色（纸白磨砂，选中后分区整体切浅色主题，文字转深色）和一支石墨灰，
    /// 共 8 色，加上最右自定义圆点后与「主窗口」那张卡的色块行等宽，左右两栏的分割线能上下对齐。
    /// 只存 RGB，透明度另由滑杆控制；首位是默认主紫。
    /// </summary>
    public static readonly string[] PresetHexes =
    [
        "#7043ED", "#101018", "#FFFFFF", "#81F467", "#ED4343", "#43ED61", "#4399ED", "#ED43BD", "#66728A",
    ];

    /// <summary>
    /// 前景色预设：前两支是深色底（白 / 浅灰）、后两支是浅色底与品牌色（墨黑 / 淡紫）。
    /// 只列常用档，任意颜色仍走最右的自定义圆点。
    /// </summary>
    public static readonly string[] TextPresetHexes =
    [
        "#FFFFFF", "#C3CAD6", "#0B1220", "#B9AAFF",
    ];

    private bool _loading;
    private IDisposable? _saveTimer;

    [ObservableProperty] private bool _glass = true;
    [ObservableProperty] private double _opacityPercent = DefaultOpacityPercent;
    [ObservableProperty] private bool _followTheme = true;
    [ObservableProperty] private string _colorHex = "";
    /// <summary>卡片投影总开关：归在分区外观里，和桌面组件一起切换。</summary>
    [ObservableProperty] private bool _cardShadow = AppSettingsStore.CardShadow;

    /// <summary>桌面数据卡的详细信息什么时候露出来：hover = 鼠标移入（默认），always = 一直显示。</summary>
    public IReadOnlyList<OptionItem> DesktopDetailOptions { get; } =
    [
        new() { Label = "鼠标移入", Value = "hover" },
        new() { Label = "一直显示", Value = "always" }
    ];

    [ObservableProperty] private string _desktopDetailMode =
        AppSettingsStore.DesktopCardDetailsAlways ? "always" : "hover";

    partial void OnDesktopDetailModeChanged(string value)
    {
        if (_loading) return;
        var always = value == "always";
        AppSettingsStore.SetDesktopCardDetailsAlways(always);
        Log?.Invoke(always ? "桌面数据卡详细信息已改为一直显示" : "桌面数据卡详细信息已改为鼠标移入显示");
        DesktopHost.RefreshDataCardDetails();
    }

    /// <summary>前景色是否跟随主题（true = 未选前景色，文字按深/浅色主题自动取色）。</summary>
    [ObservableProperty] private bool _followTextTheme = true;
    [ObservableProperty] private string _textColorHex = "";

    /// <summary>预设色块（选中态随当前 hex 重算，不是记索引：手输任意 hex 也能对上）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ColorSwatch> Presets { get; } = new();

    /// <summary>前景色的预设色块，选中态同样按当前 hex 重算。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ColorSwatch> TextPresets { get; } = new();

    /// <summary>
    /// 预设色最后的「自定义颜色」圆点：取过调色盘里的颜色就显示这枚颜色，
    /// 跟随主题或选的是常用色时仍显示多色渐变，提示这里能挑任意颜色。
    /// </summary>
    public IBrush CustomColorBrush
    {
        get
        {
            if (IsCustomColorSelected)
            {
                var hex = ExpandHex(ColorHex);
                if (hex is not null)
                {
                    try { return new SolidColorBrush(Color.Parse(hex)); }
                    catch { /* 坏值用渐变兜底 */ }
                }
            }
            return CustomColorGradient;
        }
    }

    /// <summary>当前颜色不是预设里的任何一枚时，自定义圆点才带选中环。</summary>
    public bool IsCustomColorSelected => !FollowTheme
        && ExpandHex(ColorHex) is not null
        && !Presets.Any(p => p.IsSelected);

    /// <summary>前景色的自定义圆点：取过调色盘里的颜色就显示那枚颜色，其余时候显示多色渐变。</summary>
    public IBrush CustomTextColorBrush
    {
        get
        {
            if (IsCustomTextColorSelected)
            {
                var hex = ExpandHex(TextColorHex);
                if (hex is not null)
                {
                    try { return new SolidColorBrush(Color.Parse(hex)); }
                    catch { /* 坏值用渐变兜底 */ }
                }
            }
            return CustomColorGradient;
        }
    }

    /// <summary>前景色不是预设里的任何一枚时，自定义圆点才带选中环。</summary>
    public bool IsCustomTextColorSelected => !FollowTextTheme
        && ExpandHex(TextColorHex) is not null
        && !TextPresets.Any(p => p.IsSelected);

    private static readonly IBrush CustomColorGradient = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#F87171"), 0),
            new GradientStop(Color.Parse("#FCD34D"), 0.3),
            new GradientStop(Color.Parse("#4ADE80"), 0.55),
            new GradientStop(Color.Parse("#7FABFF"), 0.8),
            new GradientStop(Color.Parse("#ED43BD"), 1),
        }
    };

    private static string? ExpandHex(string? raw)
    {
        var hex = CustomIconStore.NormalizeColor(raw);
        if (string.IsNullOrEmpty(hex)) return null;
        return hex.Length == 4
            ? $"#{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}".ToUpperInvariant()
            : hex.ToUpperInvariant();
    }

    /// <summary>关窗回调，由窗口挂上。</summary>
    public Action? CloseRequested { get; set; }

    public DesktopAppearanceVm()
    {
        foreach (var hex in PresetHexes) Presets.Add(new ColorSwatch { Hex = hex });
        foreach (var hex in TextPresetHexes) TextPresets.Add(new ColorSwatch { Hex = hex, ForText = true });
        RefreshPresets();
        RefreshTextPresets();
        CardShadowScope.Changed += OnCardShadowScopeChanged;
    }

    /// <summary>别处（设置页 / 桌面组件外观窗）改了卡片阴影，本 VM 的开关跟着回填。</summary>
    private void OnCardShadowScopeChanged(bool on)
    {
        if (_cardShadow == on) return;
        _cardShadow = on;
        OnPropertyChanged(nameof(CardShadow));
    }

    partial void OnCardShadowChanged(bool value)
    {
        if (_loading) return;
        AppSettingsStore.SetCardShadow(value);
        CardShadowScope.Apply(value);
        DesktopHost.RefreshCardShadow();
    }

    public void Reload()
    {
        _loading = true;
        try
        {
            var look = DesktopHost.Look;
            Glass = look.Glass;
            OpacityPercent = Math.Round(look.ClampedOpacity * 100);
            FollowTheme = string.IsNullOrWhiteSpace(look.BgColor);
            ColorHex = look.BgColor;
            FollowTextTheme = string.IsNullOrWhiteSpace(look.TextColor);
            TextColorHex = look.TextColor;
            _cardShadow = AppSettingsStore.CardShadow;
            OnPropertyChanged(nameof(CardShadow));
            _desktopDetailMode = AppSettingsStore.DesktopCardDetailsAlways ? "always" : "hover";
            OnPropertyChanged(nameof(DesktopDetailMode));
            OnPropertyChanged(nameof(OpacityText));
            OnPropertyChanged(nameof(IsCustom));
            OnPropertyChanged(nameof(IsCustomText));
            RefreshPresets();
            RefreshTextPresets();
        }
        finally
        {
            _loading = false;
        }

        // 排列规则跟着外观一起回填：设置页与桌面组件外观窗都靠这一次 Reload
        ReloadArrangeChoices();
    }

    public string OpacityText => $"{OpacityPercent:0}%";

    public bool IsCustom => !FollowTheme;

    public bool IsCustomText => !FollowTextTheme;

    partial void OnGlassChanged(bool value) => Push();

    partial void OnOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(OpacityText));
        Push();
    }

    partial void OnFollowThemeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCustom));
        if (value && ColorHex.Length > 0)
        {
            _loading = true;
            ColorHex = "";
            _loading = false;
        }
        RefreshPresets();
        Push();
    }

    partial void OnColorHexChanged(string value)
    {
        OnPropertyChanged(nameof(CustomColorBrush));
        OnPropertyChanged(nameof(IsCustomColorSelected));
    }

    partial void OnFollowTextThemeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCustomText));
        if (value && TextColorHex.Length > 0)
        {
            _loading = true;
            TextColorHex = "";
            _loading = false;
        }
        RefreshTextPresets();
        Push();
    }

    partial void OnTextColorHexChanged(string value)
    {
        OnPropertyChanged(nameof(CustomTextColorBrush));
        OnPropertyChanged(nameof(IsCustomTextColorSelected));
    }

    /// <summary>选自定义色：颜色走 hex，跟随主题自动关闭。</summary>
    [RelayCommand]
    private void PickColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        _loading = true;
        ColorHex = hex;
        FollowTheme = false;
        _loading = false;
        OnPropertyChanged(nameof(IsCustom));
        RefreshPresets();
        Push();
    }

    /// <summary>选前景色：颜色走 hex，前景的「跟随主题」自动关掉。</summary>
    [RelayCommand]
    private void PickTextColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        _loading = true;
        TextColorHex = hex;
        FollowTextTheme = false;
        _loading = false;
        OnPropertyChanged(nameof(IsCustomText));
        RefreshTextPresets();
        Push();
    }

    /// <summary>前景色回到跟随主题（字色随深/浅色主题自动切换）。</summary>
    [RelayCommand]
    private void FollowTextThemeDefault() => FollowTextTheme = true;

    /// <summary>恢复默认：底色跟随主题、透明度回到默认、毛玻璃打开、前景色跟随主题。</summary>
    [RelayCommand]
    private void RestoreDefault()
    {
        _loading = true;
        FollowTheme = true;
        ColorHex = "";
        Glass = true;
        OpacityPercent = DefaultOpacityPercent;
        FollowTextTheme = true;
        TextColorHex = "";
        _loading = false;
        CardShadow = true;
        OnPropertyChanged(nameof(IsCustom));
        OnPropertyChanged(nameof(IsCustomText));
        OnPropertyChanged(nameof(OpacityText));
        RefreshPresets();
        RefreshTextPresets();
        Push();
    }

    /// <summary>按「当前 hex 是否等于预设色」重算选中态；跟随主题时全部不选中。</summary>
    private void RefreshPresets()
    {
        foreach (var swatch in Presets)
        {
            swatch.IsSelected = !FollowTheme
                && !string.IsNullOrWhiteSpace(ColorHex)
                && string.Equals(swatch.Hex, ColorHex, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(CustomColorBrush));
        OnPropertyChanged(nameof(IsCustomColorSelected));
    }

    /// <summary>前景色预设的选中态，规则与背景色一致。</summary>
    private void RefreshTextPresets()
    {
        foreach (var swatch in TextPresets)
        {
            swatch.IsSelected = !FollowTextTheme
                && !string.IsNullOrWhiteSpace(TextColorHex)
                && string.Equals(swatch.Hex, TextColorHex, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(CustomTextColorBrush));
        OnPropertyChanged(nameof(IsCustomTextColorSelected));
    }

    [RelayCommand]
    private void Close()
    {
        DesktopHost.Save();
        CloseRequested?.Invoke();
    }

    private void Push()
    {
        if (_loading) return;
        var look = DesktopHost.Look;
        look.Glass = Glass;
        look.Opacity = Math.Clamp(OpacityPercent / 100.0, MinOpacityPercent / 100.0, 1.0);
        look.BgColor = FollowTheme ? "" : ColorHex;
        look.TextColor = FollowTextTheme ? "" : TextColorHex;
        DesktopHost.ApplyAppearance();

        _saveTimer?.Dispose();
        _saveTimer = DispatcherTimer.RunOnce(() =>
        {
            _saveTimer = null;
            DesktopHost.Save();
        }, TimeSpan.FromMilliseconds(400));
    }

    // ===== 排列规则：一键智能排序按哪块屏起排、列往哪一边铺 =====
    // 设置页与「桌面组件外观」窗共用这一份实现：两处改的是同一份配置，选完都立刻落到桌面。

    /// <summary>「优先屏幕」候选：第一项是自动，后面按屏在桌面里的左右次序编号。</summary>
    public System.Collections.ObjectModel.ObservableCollection<OptionItem> ArrangeScreenOptions { get; } = new();

    /// <summary>当前选中的优先屏（值是显示器签名，空串 = 自动）。</summary>
    [ObservableProperty] private object? _arrangeScreenValue;

    /// <summary>只接着一块屏时「优先屏幕」没得选，这一行先藏起来。</summary>
    [ObservableProperty] private bool _showArrangeScreenPicker;

    /// <summary>「排列方向」只有两档：从右到左（老行为）与从左到右。</summary>
    public IReadOnlyList<OptionItem> ArrangeDirectionOptions { get; } =
    [
        new() { Label = "从右到左", Value = "rtl" },
        new() { Label = "从左到右", Value = "ltr" }
    ];

    [ObservableProperty] private string _arrangeDirection = AppSettingsStore.ArrangeLeftToRight ? "ltr" : "rtl";

    /// <summary>重填候选 / 回填设置时挡住两个下拉的写回与实时重排，免得开一次弹窗就动桌面。</summary>
    private bool _suppressArrange;

    /// <summary>操作日志；独立外观窗没有挂主窗口日志面板，留空就只静默生效。</summary>
    public Action<string>? Log { get; set; }

    partial void OnArrangeScreenValueChanged(object? value)
    {
        if (_suppressArrange) return;
        var signature = value as string ?? "";
        AppSettingsStore.SetArrangeScreenSig(signature);
        Log?.Invoke(signature.Length == 0
            ? "智能排序的优先屏幕已改为自动"
            : "智能排序已指定优先屏幕");
        // 「自动」没有具体的落点，选了不动布局；指定了某块屏才当场把卡片集中过去
        if (signature.Length > 0) ApplyArrangeLive(consolidateToPreferred: true);
    }

    partial void OnArrangeDirectionChanged(string value)
    {
        if (_suppressArrange) return;
        AppSettingsStore.SetArrangeLeftToRight(value == "ltr");
        Log?.Invoke(value == "ltr" ? "排列方向已改为从左到右" : "排列方向已改为从右到左");
        ApplyArrangeLive(consolidateToPreferred: false);
    }

    /// <summary>
    /// 排列规则改完立刻落到桌面上，选完马上就能看到结果，不用再回分区菜单点一次「一键智能排序」：
    /// 指定了优先屏就按它把组件集中过去（排不下才向其它屏扩散，只有一块也照样搬）；
    /// 改的是方向就只在各屏内重铺，不跨屏搬卡片。
    /// 桌面组件收着、或方向没得铺时不动布局，只把设置记住。
    /// </summary>
    private void ApplyArrangeLive(bool consolidateToPreferred)
    {
        if (!DesktopHost.Enabled) return;
        if (DesktopHost.GroupCount == 0) return;
        // 只有一块时方向没得铺；但指定了优先屏，这块就该跟着搬过去
        if (DesktopHost.GroupCount == 1 && !consolidateToPreferred) return;

        // 选中的屏眼下没接上（「已断开的屏」那一项）：排序时本来就按自动走，这里别把卡片乱搬
        if (consolidateToPreferred
            && MonitorLayout.FindBySignature(AppSettingsStore.ArrangeScreenSig) == null)
            return;

        if (consolidateToPreferred) DesktopHost.SmartSort();
        else DesktopHost.RearrangeOnCurrentScreens();
    }

    /// <summary>
    /// 按眼下接着的屏刷新「优先屏幕」候选，并把配置里存的那块屏对上号：
    /// 签名会跟着分辨率 / 插口变化，认到同一块屏就把存值更新成眼前这份，下次排序仍找得到。
    /// </summary>
    private void ReloadArrangeChoices()
    {
        var monitors = MonitorLayout.All()
            .OrderBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .ToList();

        var stored = AppSettingsStore.ArrangeScreenSig;
        var matched = stored.Length > 0 ? MonitorLayout.FindBySignature(stored) : null;
        var matchedSig = "";
        if (matched is { } home)
            foreach (var m in monitors)
                if (m.Signature == home.Signature) matchedSig = m.Signature;

        _suppressArrange = true;
        try
        {
            ArrangeScreenOptions.Clear();
            ArrangeScreenOptions.Add(new OptionItem
            {
                Label = "自动",
                Value = "",
                Meta = "跟随当前操作的屏",
            });

            for (var i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                ArrangeScreenOptions.Add(new OptionItem
                {
                    Label = $"屏幕 {i + 1}",
                    Value = m.Signature,
                    Meta = (m.IsPrimary ? "主屏 · " : "") + $"{m.Bounds.Width}×{m.Bounds.Height}",
                });
            }

            // 存着的那块屏眼下没接上：留一条「已断开的屏」占着选择，
            // 不偷偷改回自动，屏插回来照样按它排
            if (stored.Length > 0 && matchedSig.Length == 0)
            {
                ArrangeScreenOptions.Add(new OptionItem
                {
                    Label = "已断开的屏",
                    Value = stored,
                    Meta = "没接上，排序时按自动",
                });
            }

            if (matchedSig.Length > 0 && matchedSig != stored)
                AppSettingsStore.SetArrangeScreenSig(matchedSig);

            ArrangeScreenValue = matchedSig.Length > 0 ? matchedSig : stored;
            ArrangeDirection = AppSettingsStore.ArrangeLeftToRight ? "ltr" : "rtl";
            ShowArrangeScreenPicker = monitors.Count > 1;
        }
        finally
        {
            _suppressArrange = false;
        }
    }
}

/// <summary>一个预设色块：Hex 直接当画刷用，选中态由 VM 按当前 hex 重算。</summary>
public partial class ColorSwatch : ObservableObject
{
    public required string Hex { get; init; }

    /// <summary>这枚色块属于「前景色」那一行：同一个模板两处复用，点击时靠它分派到哪支命令。</summary>
    public bool ForText { get; init; }

    /// <summary>这枚色块属于主窗口「背景颜色」那一行：与边框色共用模板，点击时靠它分派到哪支命令。</summary>
    public bool ForWindowBg { get; init; }

    /// <summary>主窗口外观每行的第一枚：当前主题自带的默认色（点它回到跟随主题）。</summary>
    public bool ForWindowDefault { get; init; }

    public string Tip => ForWindowDefault ? "跟随主题（默认）" : Hex;

    public Avalonia.Media.IBrush Brush => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(Hex));

    [ObservableProperty] private bool _isSelected;
}
