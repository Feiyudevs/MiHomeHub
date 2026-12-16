// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 桌面天气卡右键「更换城市」弹出的城市窗：独立顶层小窗，不开主界面。
/// 卡片、正文、搜索与点选全部复用主界面那套（DialogPopup + <see cref="WeatherCityPickerView"/>），
/// 所以两处看到的是同一个弹窗，换完城市首页胶囊、数据看板与桌面卡一起变。
/// </summary>
public partial class WeatherCityPickWindow : Window
{
    /// <summary>窗体相对卡片的设计留白（四周）：卡片投影画在这圈里，贴边会被切成硬边。
    /// 数值与弹窗家族统一（Themes/WindowTokens.axaml 的 WindowDialogGutter）。</summary>
    private const double EdgeInset = 58;

    /// <summary>卡片的设计宽高（与主界面里的城市弹窗同一档）。</summary>
    private const double CardWidth = 430;
    private const double CardHeight = 620;

    private PixelPoint _at;
    private DateTime _openedAt;
    private MainViewModel? _main;

    public WeatherCityPickWindow()
    {
        InitializeComponent();

        // 遮罩点击 / 右上角 × 都走 DialogPopup 的关闭命令，落在同一个出口上
        Card.CloseCommand = new RelayCommand(Close);
        Picker.CloseRequested += (_, _) => Close();
        Deactivated += OnDeactivated;
        Closed += OnClosed;
    }

    /// <summary>
    /// 在天气卡旁边弹出：落点参考卡片中心（多屏时就在卡片那块屏上），
    /// 工作区放不下时先把窗体收进工作区，卡片正文改成滚动，不会出屏。
    /// </summary>
    public void Open(MainViewModel main, PixelRect anchor)
    {
        _main = main;
        DataContext = main;

        // 只铺常用城市 / 保留搜索词，不置开 WeatherPickerOpen —— 那一个是主界面内嵌弹窗的开关
        main.PrepareWeatherPicker();

        _at = new PixelPoint(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2);
        var (w, h) = PopupPlacement.FitToWorkArea(
            this, CardWidth + EdgeInset * 2, CardHeight + EdgeInset * 2, _at);
        Width = w;
        Height = h;
        Card.CardWidth = Math.Min(CardWidth, Math.Max(320, w - EdgeInset * 2));
        Card.CardMaxHeight = Math.Max(320, h - EdgeInset * 2);

        Show();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _openedAt = DateTime.UtcNow;

        // 尺寸定下来再居中：卡片在窗内居中，窗心对着卡片中心
        PopupPlacement.CenterOnScreen(this, Width, Height, _at);
        Activate();

        // 激活之后再抢一次焦点：挂树那次窗口还没激活，聚焦会被吞掉，
        // 搜索框就不会有强调色描边（和主界面里那个弹窗长得不一样），也没法直接打字。
        Dispatcher.UIThread.Post(Picker.FocusSearch, DispatcherPriority.Input);
    }

    /// <summary>切走焦点就收起：桌面浮层都这个口径（开场 300ms 内的失活不算，避免刚弹出就被吞掉）。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 300) return;
        Close();
    }

    /// <summary>光标落在正文之外（比如右上角关闭钮）时按 Esc 也要能关。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    /// <summary>关掉就把搜索词与候选恢复成常用城市，下次打开不继承上次的半截搜索。</summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _main?.ResetWeatherPicker();
        _main = null;
    }
}
