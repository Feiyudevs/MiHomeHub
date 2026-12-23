// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 主窗口外观：边框颜色 + 边框透明度；毛玻璃主题下再加背景颜色 + 背景透明度。
/// 取色逻辑与主色调一致：一组预设色块 + 末尾自定义圆点进调色盘；
/// 每行第一枚色块是当前主题自带的默认色并默认选中（边框深 / 毛玻璃为白、浅色为深墨蓝，毛玻璃底色 #101018），
/// 点它回到跟随主题。改动即时落到主窗壳层并写入 theme.json。
/// </summary>
public partial class WindowChromeVm : ObservableObject
{
    public const double MinOpacityPercent = 0;
    public const double MaxOpacityPercent = 100;

    /// <summary>预设色块：沿用主色调那一组。</summary>
    public static readonly string[] PresetHexes = AccentVm.PresetHexes;

    /// <summary>边框预设色块：第一枚是当前主题默认边框色，其后是主色调那组预设。</summary>
    public ObservableCollection<ColorSwatch> BorderPresets { get; } = new();

    /// <summary>毛玻璃背景预设色块：第一枚是主题自带玻璃底，其后同组颜色。</summary>
    public ObservableCollection<ColorSwatch> BgPresets { get; } = new();

    [ObservableProperty] private bool _followBorder = true;
    [ObservableProperty] private string _borderColorHex = "";
    [ObservableProperty] private double _borderOpacityPercent = 8;

    [ObservableProperty] private bool _followBg = true;
    [ObservableProperty] private string _bgColorHex = "";
    [ObservableProperty] private double _bgOpacityPercent = ThemeStore.DefaultGlassBgOpacityPercent;

    /// <summary>主窗口日志；独立窗口用到时留空。</summary>
    public Action<string>? Log { get; set; }

    private bool _loading;

    // 透明度是否被用户单独调过：没调过时切主题会跟着换成新主题的默认档
    private bool _borderOpacityCustom;
    private bool _bgOpacityCustom;

    public WindowChromeVm()
    {
        // 先摆默认色块占位（具体色值随 Reload 按当前主题刷新）
        BorderPresets.Add(new ColorSwatch { Hex = ThemeStore.DefaultBorderHex, ForWindowDefault = true });
        BgPresets.Add(new ColorSwatch { Hex = ThemeStore.DefaultGlassBgHex, ForWindowBg = true, ForWindowDefault = true });
        foreach (var hex in PresetHexes)
        {
            BorderPresets.Add(new ColorSwatch { Hex = hex });
            BgPresets.Add(new ColorSwatch { Hex = hex, ForWindowBg = true });
        }
        Reload();
    }

    public string BorderOpacityText => $"{BorderOpacityPercent:0}%";

    public string BgOpacityText => $"{BgOpacityPercent:0}%";

    public bool IsCustomBorderSelected => !FollowBorder
        && !string.IsNullOrWhiteSpace(BorderColorHex)
        && !BorderPresets.Any(p => p.IsSelected);

    public bool IsCustomBgSelected => !FollowBg
        && !string.IsNullOrWhiteSpace(BgColorHex)
        && !BgPresets.Any(p => p.IsSelected);

    /// <summary>自定义圆点：取过调色盘里的颜色就显示那枚颜色，否则显示多色渐变。</summary>
    public IBrush CustomBorderBrush => CustomOrbBrush(IsCustomBorderSelected, BorderColorHex);

    public IBrush CustomBgBrush => CustomOrbBrush(IsCustomBgSelected, BgColorHex);

    private static IBrush CustomOrbBrush(bool selected, string hex)
    {
        if (selected && Color.TryParse(hex, out var color)) return new SolidColorBrush(color);
        return CustomGradient;
    }

    private static readonly IBrush CustomGradient = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#8B7CFF"), 0),
            new GradientStop(Color.Parse("#4C8DFF"), 0.34),
            new GradientStop(Color.Parse("#16C1C1"), 0.56),
            new GradientStop(Color.Parse("#F0A028"), 0.78),
            new GradientStop(Color.Parse("#F2607A"), 1),
        }
    };

    /// <summary>启动或外部改动后按 theme.json 回填。</summary>
    public void Reload()
    {
        _loading = true;
        try
        {
            FollowBorder = string.IsNullOrWhiteSpace(ThemeStore.MainBorderHex);
            BorderColorHex = FollowBorder ? "" : ThemeStore.MainBorderHex;
            BorderOpacityPercent = ThemeStore.MainBorderOpacity;
            FollowBg = string.IsNullOrWhiteSpace(ThemeStore.GlassBgHex);
            BgColorHex = FollowBg ? "" : ThemeStore.GlassBgHex;
            BgOpacityPercent = ThemeStore.GlassBgOpacity;
            _borderOpacityCustom = !FollowBorder
                || Math.Abs(BorderOpacityPercent - ThemeStore.DefaultBorderOpacityPercent) > 0.01;
            _bgOpacityCustom = !FollowBg
                || Math.Abs(BgOpacityPercent - ThemeStore.DefaultGlassBgOpacityPercent) > 0.01;
        }
        finally
        {
            _loading = false;
        }
        OnPropertyChanged(nameof(BorderOpacityText));
        OnPropertyChanged(nameof(BgOpacityText));
        RefreshDefaultSwatches();
        RefreshBorderPresets();
        RefreshBgPresets();
    }

    /// <summary>主题模式切换后调：默认色块换成新主题的默认色；透明度没被单独调过时一并换成新主题的默认档。</summary>
    public void SyncThemeDefaults()
    {
        RefreshDefaultSwatches();
        if (FollowBorder && !_borderOpacityCustom)
        {
            var prev = _loading;
            _loading = true;
            BorderOpacityPercent = ThemeStore.DefaultBorderOpacityPercent;
            _loading = prev;
            // 让主窗壳层立刻按新主题的默认档重取，而不是等下一次改动
            Push();
        }
        RefreshBorderPresets();
        RefreshBgPresets();
    }

    partial void OnFollowBorderChanged(bool value)
    {
        if (value && BorderColorHex.Length > 0)
        {
            var prev = _loading;
            _loading = true;
            BorderColorHex = "";
            _loading = prev;
        }
        if (value)
        {
            _borderOpacityCustom =
                Math.Abs(BorderOpacityPercent - ThemeStore.DefaultBorderOpacityPercent) > 0.01;
        }
        RefreshBorderPresets();
        Push();
    }

    partial void OnBorderColorHexChanged(string value)
    {
        OnPropertyChanged(nameof(CustomBorderBrush));
        OnPropertyChanged(nameof(IsCustomBorderSelected));
    }

    partial void OnBorderOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(BorderOpacityText));
        if (!_loading) _borderOpacityCustom = true;
        Push();
    }

    partial void OnFollowBgChanged(bool value)
    {
        if (value && BgColorHex.Length > 0)
        {
            var prev = _loading;
            _loading = true;
            BgColorHex = "";
            _loading = prev;
        }
        if (value)
        {
            _bgOpacityCustom =
                Math.Abs(BgOpacityPercent - ThemeStore.DefaultGlassBgOpacityPercent) > 0.01;
        }
        RefreshBgPresets();
        Push();
    }

    partial void OnBgColorHexChanged(string value)
    {
        OnPropertyChanged(nameof(CustomBgBrush));
        OnPropertyChanged(nameof(IsCustomBgSelected));
    }

    partial void OnBgOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(BgOpacityText));
        if (!_loading) _bgOpacityCustom = true;
        Push();
    }

    /// <summary>选边框色：预设色块与调色盘都走这里。</summary>
    [RelayCommand]
    private void PickBorderColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        var prev = _loading;
        _loading = true;
        BorderColorHex = AccentStore.Normalize(hex);
        FollowBorder = false;
        _loading = prev;
        RefreshBorderPresets();
        Push();
    }

    /// <summary>选毛玻璃背景色。</summary>
    [RelayCommand]
    private void PickBgColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        var prev = _loading;
        _loading = true;
        BgColorHex = AccentStore.Normalize(hex);
        FollowBg = false;
        _loading = prev;
        RefreshBgPresets();
        Push();
    }

    /// <summary>边框色点回默认色块：回到跟随主题。</summary>
    [RelayCommand]
    private void FollowBorderDefault() => FollowBorder = true;

    /// <summary>背景色点回默认色块：回到跟随主题。</summary>
    [RelayCommand]
    private void FollowBgDefault() => FollowBg = true;

    /// <summary>恢复默认：边框与毛玻璃底色都回到跟随主题，透明度回到对应默认档。</summary>
    [RelayCommand]
    private void RestoreDefault()
    {
        var prev = _loading;
        _loading = true;
        FollowBorder = true;
        BorderColorHex = "";
        BorderOpacityPercent = ThemeStore.DefaultBorderOpacityPercent;
        FollowBg = true;
        BgColorHex = "";
        BgOpacityPercent = ThemeStore.DefaultGlassBgOpacityPercent;
        _borderOpacityCustom = false;
        _bgOpacityCustom = false;
        _loading = prev;
        OnPropertyChanged(nameof(BorderOpacityText));
        OnPropertyChanged(nameof(BgOpacityText));
        RefreshBorderPresets();
        RefreshBgPresets();
        Push();
    }

    /// <summary>把两行的第一枚色块换成当前主题自带的默认色（切主题时颜色会变）。</summary>
    private void RefreshDefaultSwatches()
    {
        if (BorderPresets.Count > 0)
            BorderPresets[0] = new ColorSwatch { Hex = ThemeStore.DefaultBorderHex, ForWindowDefault = true };
        if (BgPresets.Count > 0)
            BgPresets[0] = new ColorSwatch
            {
                Hex = ThemeStore.DefaultGlassBgHex,
                ForWindowBg = true,
                ForWindowDefault = true,
            };
    }

    private void RefreshBorderPresets()
    {
        foreach (var swatch in BorderPresets)
        {
            swatch.IsSelected = swatch.ForWindowDefault
                ? FollowBorder
                : !FollowBorder
                    && string.Equals(swatch.Hex, BorderColorHex, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(CustomBorderBrush));
        OnPropertyChanged(nameof(IsCustomBorderSelected));
    }

    private void RefreshBgPresets()
    {
        foreach (var swatch in BgPresets)
        {
            swatch.IsSelected = swatch.ForWindowDefault
                ? FollowBg
                : !FollowBg
                    && string.Equals(swatch.Hex, BgColorHex, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(CustomBgBrush));
        OnPropertyChanged(nameof(IsCustomBgSelected));
    }

    private void Push()
    {
        if (_loading) return;
        ThemeStore.SetMainWindowChrome(
            FollowBorder ? "" : BorderColorHex,
            BorderOpacityPercent,
            FollowBg ? "" : BgColorHex,
            BgOpacityPercent);
        Log?.Invoke("主窗口外观已更新");
    }
}