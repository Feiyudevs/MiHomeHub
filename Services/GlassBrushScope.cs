// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;
using MiHomeHub.Widgets;

namespace MiHomeHub.Services;

/// <summary>
/// 毛玻璃主题的整套画刷：主窗外壳、面板、卡片、输入、描边、滚动条与浮层统一换成带透明度的玻璃质感色值，
/// 让背后的实时磨砂透出来；文字、强调色、语义色与渐变保持原样，避免主色换肤 / 白字对比度那套被搅乱。
///
/// 覆盖只挂在主窗口自己的 <see cref="StyledElement.Resources"/> 上（DynamicResource 沿视觉树先查窗口再查应用），
/// 这样设置页、抽屉、内嵌编辑器这些主窗里的东西一起变玻璃，独立小窗（热键编辑、设备控制等）仍是实色不透明。
/// 每次启用 / 关闭 / 深浅主题切换都整批 SetItems，只广播一次资源变更。
/// </summary>
public static class GlassBrushScope
{
    private static readonly ConditionalWeakTable<Control, ResourceDictionary> Overlays = new();

    /// <summary>平台本身是否支持（Windows 11 22000+ 且 Zonex.Glass 就绪）。系统透明效果由挂宿主时再判断。</summary>
    public static bool IsSupported =>
        OperatingSystem.IsWindows() && GlassBackdropHost.Available && DesktopEmbed.HostBackdropSupported;

    // 键名 → (深色玻璃, 浅色玻璃)。只列中性表面 / 描边 / 输入 / 浮层，不动文字与强调色。
    // 深色玻璃口径对齐 Zonex 的毛玻璃配色：窗体只压一层 #101018 轻暗底，卡片是 7% 白薄纱、
    // 描边 12%–16% 白，整体通透发亮不压黑。
    private static readonly (string Key, string Dark, string Light)[] Palette =
    [
        // 文本：次级文本不用灰实色（透在彩色玻璃上会发脏），统一改成纯白带透明度
        ("TextBrush", "#F5FFFFFF", "#F20F172A"),
        ("Text2Brush", "#B8FFFFFF", "#990F172A"),
        ("Text3Brush", "#8FFFFFFF", "#660F172A"),
        ("MenuTextBrush", "#F5FFFFFF", "#F20F172A"),
        // 标题栏图标：深色实色档那支蓝灰（#99A1B3）压在玻璃上发灰，浅背景下几乎看不出来，
        // 和次级文字一样改成纯白带透明度；悬停再提亮到 TextBrush
        ("TitleIconBrush", "#D9FFFFFF", "#E60F172A"),

        // 外壳与一级面板（对齐 Zonex：Rail #33101018、Content 轻一层）
        ("BgBrush", "#33101018", "#80E9EDF5"),
        ("PanelBrush", "#17101018", "#8FF6F8FC"),

        // 监控画面舞台：毛玻璃下没出画面时别压一块死黑，换成桌面监控卡同款淡玻璃，
        // 让背后的磨砂透出来；真出画面时各视图自己切回黑底（Border.CamStage.play）
        ("CamStageBrush", "#12FFFFFF", "#0D0B1220"),

        // 卡片与次级块（对齐 Zonex Card #12FFFFFF / CardBorder #1FFFFFFF）
        ("CardBrush", "#12FFFFFF", "#A6FFFFFF"),
        ("Card2Brush", "#1AFFFFFF", "#99F4F7FB"),
        ("CardSoftBrush", "#12FFFFFF", "#8FF8FAFD"),
        ("SubCardBrush", "#0DFFFFFF", "#99FFFFFF"),
        ("CardSolidBrush", "#D90D0F14", "#C2FFFFFF"),
        ("PickCardBrush", "#24FFFFFF", "#B3FFFFFF"),
        ("PickCardHoverBrush", "#33FFFFFF", "#CCF2F5FA"),
        ("PickCardOnFillBrush", "#66262E4A", "#99F7F5FE"),
        ("PickCardOnFillHoverBrush", "#80323C5C", "#B3EFEAFB"),
        ("SkelCardBrush", "#17FFFFFF", "#CCFFFFFF"),
        ("SkelBarBrush", "#29FFFFFF", "#B3DDE3EE"),

        // 按钮与交互底（白色薄霜，对齐 Zonex Hover #1AFFFFFF / Pressed #26FFFFFF）
        ("GhostBtnBrush", "#17FFFFFF", "#B8FFFFFF"),
        ("GhostBtnHoverBrush", "#26FFFFFF", "#CCF4F7FC"),
        ("HoverBrush", "#1AFFFFFF", "#B3E4EAF3"),
        ("RaisedBtnBrush", "#17FFFFFF", "#CCFFFFFF"),
        ("RaisedBtnHoverBrush", "#26FFFFFF", "#E0F4F7FC"),
        ("RaisedBtnPressBrush", "#33FFFFFF", "#D4E9EFFA"),
        ("RaisedBtnHoverLineBrush", "#1FFFFFFF", "#290F172A"),

        // 输入 / 搜索 / 胶囊（对齐 Zonex Field #17FFFFFF / FieldBorder #29FFFFFF）
        ("SearchBgBrush", "#17FFFFFF", "#99F2F5FA"),
        ("SearchLineBrush", "#1FFFFFFF", "#140F172A"),
        ("PickFillBrush", "#17FFFFFF", "#CCFFFFFF"),
        ("PickLineBrush", "#1FFFFFFF", "#140F172A"),
        ("PickHoverBrush", "#1FFFFFFF", "#D9F2F5FA"),
        ("FieldBgBrush", "#17FFFFFF", "#140F172A"),
        ("FieldBgHoverBrush", "#1FFFFFFF", "#1F0F172A"),
        ("FieldLineBrush", "#29FFFFFF", "#1F0F172A"),
        ("CapsuleBgBrush", "#17FFFFFF", "#CCFFFFFF"),
        ("CapsuleHoverBgBrush", "#26FFFFFF", "#DBF4F7FC"),
        ("CapsuleLineBrush", "#1FFFFFFF", "#1F0F172A"),

        // 通用表面与滚动条（对齐 Zonex ScrollThumb #2EFFFFFF / #4AFFFFFF / #66FFFFFF）
        ("SurfaceBrush", "#0FFFFFFF", "#0D0F172A"),
        ("Surface4Brush", "#0AFFFFFF", "#0C0F172A"),
        ("Surface5Brush", "#14FFFFFF", "#140F172A"),
        // 快捷键键帽：实色主题那套深紫→深蓝渐变直接压在玻璃卡片上会变成一块近黑的色块，
        // 毛玻璃下换成白色薄霜底 + 淡紫字，和同页其他玻璃胶囊保持同一档通透感
        ("KeyCapBgBrush", "#2BFFFFFF", "#F2FFFFFF"),
        ("KeyCapLineBrush", "#38FFFFFF", "#240F172A"),
        ("KeyCapInkBrush", "#E6DEFF", "#5B4BD6"),
        ("ScrollBarThumbFill", "#2EFFFFFF", "#66808A9D"),
        ("ScrollBarThumbFillPointerOver", "#4AFFFFFF", "#99737D92"),
        ("ScrollBarThumbFillPressed", "#66FFFFFF", "#B3667084"),

        // 开关 / 滑杆轨道（对齐 Zonex Track #33FFFFFF / #40FFFFFF / Knob #F4F4F5）
        ("SwitchOffBrush", "#33FFFFFF", "#3D0F172A"),
        ("TrackBrush", "#33FFFFFF", "#330F172A"),
        ("ThumbBrush", "#F4F4F5", "#FFFFFF"),
        ("SliderTrackFill", "#33FFFFFF", "#330F172A"),
        ("SliderTrackFillPointerOver", "#40FFFFFF", "#400F172A"),
        ("SliderTrackFillPressed", "#40FFFFFF", "#400F172A"),

        // 描边与分隔线（对齐 Zonex Sep #12FFFFFF / CardBorder #1FFFFFFF / SurfaceBorder #1AFFFFFF）
        ("LineBrush", "#12FFFFFF", "#140F172A"),
        ("WindowLineBrush", "#1AFFFFFF", "#240F172A"),
        ("ZoneLineBrush", "#12FFFFFF", "#1A0F172A"),
        ("LineStrongBrush", "#26FFFFFF", "#290F172A"),
        ("TabBarLineBrush", "#12FFFFFF", "#120F172A"),
        ("StatCardLineBrush", "#1FFFFFFF", "#140F172A"),
        ("StatCardLineHoverBrush", "#2EFFFFFF", "#240F172A"),
        ("WallTileLineBrush", "#14FFFFFF", "#0F0B1220"),

        // 主窗内的浮层 / 抽屉 / 菜单（对齐 Zonex Popup #CC0D0F14）
        ("PopupBgBrush", "#D90D0F14", "#E6F7F9FC"),
        ("DrawerBgBrush", "#D90D0F14", "#E6F7F9FC"),
        // 独立玻璃窗的整窗底：透明，露出窗口外壳那层 #33101018 轻暗玻璃；再叠一支 85% 黑底就压死了
        ("WindowBodyBgBrush", "#000D0F14", "#00FFFFFF"),
        // 监控类独立窗：画面本身带黑，整窗补一层约 60% 的深玻璃托住栏位，还留得透
        ("MediaWindowBgBrush", "#99101018", "#CCFFFFFF"),
        ("MenuBgBrush", "#E60D0F14", "#EBFFFFFF"),
        ("MenuLineBrush", "#1FFFFFFF", "#140F172A"),
        ("ReviewPopupBrush", "#D90D0F14", "#EBFFFFFF"),

        // 主窗内嵌的户型编辑 / 3D 总览
        ("FpCanvasBgBrush", "#1A101018", "#99EEF1F7"),
        ("FpTitleBarBgBrush", "#26101018", "#99F4F6FB"),
        ("FpPanelBgBrush", "#1F101018", "#B3FFFFFF"),
        ("FpFieldBgBrush", "#14FFFFFF", "#99F2F5FA"),
        ("FpFieldHoverBrush", "#1FFFFFFF", "#B3E8EDF6"),

        // 下拉框（ComboBox）
        ("ComboBoxBackground", "#17FFFFFF", "#CCFFFFFF"),
        ("ComboBoxBackgroundPointerOver", "#26FFFFFF", "#E6F3F6FD"),
        ("ComboBoxBackgroundPressed", "#33FFFFFF", "#D9E9EFFA"),
        ("ComboBoxBackgroundDisabled", "#0FFFFFFF", "#0D0F172A"),
        ("ComboBoxBorderBrush", "#29FFFFFF", "#140F172A"),
        ("ComboBoxBorderBrushPointerOver", "#38FFFFFF", "#1F0F172A"),
        ("ComboBoxBorderBrushPressed", "#38FFFFFF", "#1F0F172A"),
        ("ComboBoxBorderBrushDisabled", "#17FFFFFF", "#0F0F172A"),
        ("ComboBoxDropDownBackground", "#E60D0F14", "#F2FFFFFF"),
        ("ComboBoxDropDownBorderBrush", "#1FFFFFFF", "#140F172A"),
        ("ComboBoxItemBackgroundPointerOver", "#3D3B4560", "#E6EDF1F8"),
        ("ComboBoxItemBackgroundPressed", "#3D3B4560", "#E6EDF1F8"),
    ];

    // 被玻璃覆盖的键在「深色实色主题」下的原值：主窗里不走毛玻璃的页面（户型编辑 / 3D 总览等）
    // 把这份字典挂在自己的 Resources 上，DynamicResource 沿视觉树先命中这里，整页回到暗色实底。
    private static readonly (string Key, string Dark)[] SolidDarkPairs =
    [
        ("TextBrush", "#EEF1F6"),
        ("Text2Brush", "#99A1B3"),
        ("Text3Brush", "#646C7E"),
        ("MenuTextBrush", "#EEF1F6"),
        ("BgBrush", "#0B0C11"),
        ("PanelBrush", "#131519"),
        ("CardBrush", "#D121232C"),
        ("Card2Brush", "#D12C2E38"),
        ("CardSoftBrush", "#D11C1E25"),
        ("SubCardBrush", "#09FFFFFF"),
        ("CardSolidBrush", "#20222A"),
        ("PickCardBrush", "#1F222B"),
        ("PickCardHoverBrush", "#2A2D39"),
        ("PickCardOnFillBrush", "#262242"),
        ("PickCardOnFillHoverBrush", "#2E2950"),
        ("SkelCardBrush", "#D117181E"),
        ("SkelBarBrush", "#252730"),
        ("GhostBtnBrush", "#D12C2E38"),
        ("GhostBtnHoverBrush", "#2C2E3A"),
        ("HoverBrush", "#2C2E3A"),
        ("RaisedBtnBrush", "#0DFFFFFF"),
        ("RaisedBtnHoverBrush", "#14FFFFFF"),
        ("RaisedBtnPressBrush", "#1FFFFFFF"),
        ("RaisedBtnHoverLineBrush", "#1FFFFFFF"),
        ("SearchBgBrush", "#8021232C"),
        ("SearchLineBrush", "#09FFFFFF"),
        ("PickFillBrush", "#08FFFFFF"),
        ("PickLineBrush", "#0AFFFFFF"),
        ("PickHoverBrush", "#1FFFFFFF"),
        ("FieldBgBrush", "#07FFFFFF"),
        ("FieldBgHoverBrush", "#0EFFFFFF"),
        ("FieldLineBrush", "#1AFFFFFF"),
        ("CapsuleBgBrush", "#8021232C"),
        ("CapsuleHoverBgBrush", "#2C2E3A"),
        ("CapsuleLineBrush", "#12FFFFFF"),
        ("SurfaceBrush", "#0DFFFFFF"),
        ("Surface4Brush", "#0AFFFFFF"),
        ("Surface5Brush", "#14FFFFFF"),
        ("ScrollBarThumbFill", "#646C7E"),
        ("ScrollBarThumbFillPointerOver", "#99A1B3"),
        ("ScrollBarThumbFillPressed", "#C3CAD6"),
        ("SwitchOffBrush", "#2A3040"),
        ("TrackBrush", "#2A3040"),
        ("ThumbBrush", "#8E96A8"),
        ("SliderTrackFill", "#3A4258"),
        ("SliderTrackFillPointerOver", "#47506B"),
        ("SliderTrackFillPressed", "#47506B"),
        ("LineBrush", "#12FFFFFF"),
        ("WindowLineBrush", "#15FFFFFF"),
        ("ZoneLineBrush", "#1FFFFFFF"),
        ("LineStrongBrush", "#22FFFFFF"),
        ("TabBarLineBrush", "#12FFFFFF"),
        ("StatCardLineBrush", "#10FFFFFF"),
        ("StatCardLineHoverBrush", "#1EFFFFFF"),
        ("WallTileLineBrush", "#0FFFFFFF"),
        ("PopupBgBrush", "#131519"),
        ("DrawerBgBrush", "#131519"),
        ("MenuBgBrush", "#1E2431"),
        ("MenuLineBrush", "#1AFFFFFF"),
        ("ReviewPopupBrush", "#1B1D24"),
        ("FpCanvasBgBrush", "#151824"),
        ("FpTitleBarBgBrush", "#1A1E2B"),
        ("FpPanelBgBrush", "#141728"),
        ("FpFieldBgBrush", "#0E1122"),
        ("FpFieldHoverBrush", "#1A1D33"),
        ("ComboBoxBackground", "#0FFFFFFF"),
        ("ComboBoxBackgroundPointerOver", "#14FFFFFF"),
        ("ComboBoxBackgroundPressed", "#14FFFFFF"),
        ("ComboBoxBackgroundDisabled", "#08FFFFFF"),
        ("ComboBoxBorderBrush", "#12FFFFFF"),
        ("ComboBoxBorderBrushPointerOver", "#22FFFFFF"),
        ("ComboBoxBorderBrushPressed", "#22FFFFFF"),
        ("ComboBoxBorderBrushDisabled", "#0AFFFFFF"),
        ("ComboBoxDropDownBackground", "#1E2431"),
        ("ComboBoxDropDownBorderBrush", "#1AFFFFFF"),
        ("ComboBoxItemBackgroundPointerOver", "#282F42"),
        ("ComboBoxItemBackgroundPressed", "#282F42"),
    ];

    private static readonly ConditionalWeakTable<Control, ResourceDictionary> SolidOverlays = new();

    /// <summary>
    /// 某个控件是不是「主界面」上的元素（抓屏磨砂 / 玻璃档只在主界面与弹窗里开）：
    /// 宿主是主窗口，且不在户型工作区（3D 总览 / 户型编辑）里。
    /// </summary>
    public static bool IsMainGlassHost(Visual? visual)
    {
        if (visual is null) return false;
        if (TopLevel.GetTopLevel(visual) is not MainWindow) return false;
        return visual.FindAncestorOfType<FloorPlanWorkspaceView>() is null;
    }

    /// <summary>
    /// 毛玻璃主题下任何挂了玻璃背板的弹层 / 下拉宿主都算（主窗口与独立玻璃浮窗）：
    /// 下拉 / Popup 在独立 HWND 里拿不到窗口级模糊，需要用抓屏磨砂，这个判断决定它们是否切到玻璃档。
    /// </summary>
    public static bool IsGlassHost(Visual? visual)
    {
        if (visual is null || !ThemeStore.Glass) return false;
        if (IsMainGlassHost(visual)) return true;
        return TopLevel.GetTopLevel(visual) is SurfaceWindow { UseGlassBackdrop: true };
    }

    /// <summary>
    /// 给主窗里不走毛玻璃的整页（户型工作区等）挂 / 摘「深色实色」资源覆盖，
    /// 免得窗级别玻璃画刷把它们也染成半透明。
    /// </summary>
    public static void ApplySolidDark(Control? root, bool enabled)
    {
        if (root is null) return;
        var overlay = SolidOverlays.GetValue(root, static _ => new ResourceDictionary());
        if (!enabled)
        {
            if (root.Resources.MergedDictionaries.Contains(overlay))
                root.Resources.MergedDictionaries.Remove(overlay);
            return;
        }

        var items = new List<KeyValuePair<object, object?>>(SolidDarkPairs.Length);
        foreach (var (key, hex) in SolidDarkPairs)
            items.Add(new KeyValuePair<object, object?>(key, new ImmutableSolidColorBrush(Color.Parse(hex))));

        var attached = root.Resources.MergedDictionaries.Contains(overlay);
        overlay.SetItems(items);
        if (!attached) root.Resources.MergedDictionaries.Add(overlay);
    }

    /// <summary>开启 / 关闭某个窗口或控件子树上的玻璃画刷覆盖；深浅主题变化时用同一个入口重刷。</summary>
    public static void Apply(Control root, bool enabled)
    {
        var overlay = Overlays.GetValue(root, static _ => new ResourceDictionary());
        if (!enabled)
        {
            if (root.Resources.MergedDictionaries.Contains(overlay))
                root.Resources.MergedDictionaries.Remove(overlay);
            return;
        }

        // 以主题档为准，不看根元素当时解析到的系统变体：新建小窗尚未挂进可视树时 ActualThemeVariant 可能是系统浅色
        var light = ThemeStore.IsLight;
        var items = new List<KeyValuePair<object, object?>>(Palette.Length);
        foreach (var (key, dark, lightHex) in Palette)
        {
            items.Add(new KeyValuePair<object, object?>(
                key,
                new ImmutableSolidColorBrush(Color.Parse(light ? lightHex : dark))));
        }

        var attached = root.Resources.MergedDictionaries.Contains(overlay);
        overlay.SetItems(items);
        if (!attached) root.Resources.MergedDictionaries.Add(overlay);
    }
}