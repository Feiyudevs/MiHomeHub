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
/// 主色调：一组预设色 + 调色盘自定义。
/// 选完立刻落到应用资源（<see cref="AccentStore"/>），整套强调色、选中底、渐变一起换；
/// 写盘交给 <see cref="ThemeStore.SetAccent"/>，下次启动沿用。
/// </summary>
public partial class AccentVm : ObservableObject
{
    /// <summary>
    /// 预设主色：八支常见档，头一支是品牌紫。
    /// <para>
    /// 全部按「实心色块 + 纯白字」定的档：每支对白字都在 4.5:1 以上（WCAG AA 正文线）。
    /// 早先取的是中间亮度（青、绿、橙只有 2.1~2.3:1），压上白字基本看不见，
    /// 换成这几支压深过的，按钮、选中行、实心胶囊上的白字才读得出来。
    /// </para>
    /// </summary>
    public static readonly string[] PresetHexes =
    [
        "#7159F0", // 品牌紫
        "#1F6FEA", // 蓝
        "#0D7E7E", // 青
        "#288649", // 绿
        "#A86000", // 橙
        "#D92A4E", // 珊瑚
        "#C32AA6", // 品红
        "#66728A", // 石墨
    ];

    public ObservableCollection<ColorSwatch> Presets { get; } = new();

    [ObservableProperty] private string _hex = AccentStore.DefaultHex;

    /// <summary>主窗口日志；独立窗口用到时留空。</summary>
    public Action<string>? Log { get; set; }

    private bool _loading;

    public AccentVm()
    {
        foreach (var hex in PresetHexes) Presets.Add(new ColorSwatch { Hex = hex });
        Reload();
    }

    /// <summary>当前主色不在预设里：自定义圆点才带选中环。</summary>
    public bool IsCustomSelected => !Presets.Any(p => p.IsSelected);

    /// <summary>自定义圆点：选的是预设色时显示多色渐变，提示这里能挑任意颜色。</summary>
    public IBrush CustomBrush
    {
        get
        {
            if (IsCustomSelected && Color.TryParse(Hex, out var color)) return new SolidColorBrush(color);
            return CustomGradient;
        }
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

    /// <summary>按当前主色回填（启动、或别处改了主色时调用）。</summary>
    public void Reload()
    {
        _loading = true;
        Hex = AccentStore.Hex;
        _loading = false;
        OnPropertyChanged(nameof(Hex));
        Refresh();
    }

    /// <summary>选主色：预设与调色盘都走这里，颜色即时生效并落盘。</summary>
    [RelayCommand]
    private void Pick(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        _loading = true;
        Hex = AccentStore.Normalize(hex);
        _loading = false;
        Push();
    }

    /// <summary>恢复默认品牌紫。</summary>
    [RelayCommand]
    private void Reset() => Pick(AccentStore.DefaultHex);

    partial void OnHexChanged(string value)
    {
        OnPropertyChanged(nameof(CustomBrush));
        OnPropertyChanged(nameof(IsCustomSelected));
        if (_loading) return;
        Push();
    }

    private void Push()
    {
        AccentStore.Apply(Hex);
        ThemeStore.SetAccent(Hex);
        Refresh();
        Log?.Invoke($"主色调已切换：{Hex}");
    }

    private void Refresh()
    {
        foreach (var swatch in Presets)
            swatch.IsSelected = string.Equals(swatch.Hex, Hex, StringComparison.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(CustomBrush));
        OnPropertyChanged(nameof(IsCustomSelected));
    }
}
