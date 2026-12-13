// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 城市选择的正文：搜索框防抖、回车即搜、点选城市即换、Esc 请求关闭。
/// 换好的城市写在 MainViewModel 上，选完只把「该关了」这件事抛给宿主
/// （主界面里的弹窗自己会收，桌面卡弹出的独立小窗据此关窗），正文不关心自己被谁包着。
/// </summary>
public partial class WeatherCityPickerView : UserControl
{
    private static readonly TimeSpan WeatherSearchDelay = TimeSpan.FromMilliseconds(420);
    private IDisposable? _weatherSearchTimer;

    private MainViewModel? WeatherVm => DataContext as MainViewModel;

    /// <summary>宿主该关掉自己了：Esc、点选城市（含点了当前城市）之后各触发一次。</summary>
    public event EventHandler? CloseRequested;

    public WeatherCityPickerView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 打开时把光标放进搜索框；宿主会复用同一份正文，每次挂上树都要重新聚焦
        Dispatcher.UIThread.Post(FocusSearch, DispatcherPriority.Background);
    }

    /// <summary>
    /// 把光标放进搜索框。独立小窗（<c>WeatherCityPickWindow</c>）会在窗口激活之后
    /// 再叫一次 —— 挂树那一刻窗口还没激活，聚焦会被吞掉，搜索框就没有强调色描边，
    /// 跟主界面里那个弹窗长得不一样、也打不了字。
    /// </summary>
    public void FocusSearch()
        => this.FindControl<TextBox>("WeatherSearchBox")?.Focus();

    private void OnWeatherSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            WeatherVm?.SearchWeatherCityCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            RequestClose();
            e.Handled = true;
        }
    }

    /// <summary>光标在正文任意处按 Esc 也能关（宿主窗口再兜一层）。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        RequestClose();
        e.Handled = true;
    }

    /// <summary>输入即搜（带防抖）；清空输入框会退回常用城市，由命令自己判断。</summary>
    private void OnWeatherSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _weatherSearchTimer?.Dispose();
        _weatherSearchTimer = DispatcherTimer.RunOnce(
            () => WeatherVm?.SearchWeatherCityCommand.Execute(null), WeatherSearchDelay);
    }

    /// <summary>点选一个城市：交给 ViewModel 记住并重拉，然后收起宿主。</summary>
    private void OnWeatherCityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CityPickItem city }) return;
        WeatherVm?.PickWeatherCityCommand.Execute(city);
        RequestClose();
    }

    private void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
