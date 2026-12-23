// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services.Weather;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 换城市弹窗里的「天气数据源」卡片：用户自填的和风天气 API Key 与 API Host。
/// 改动即时落盘并触发主界面重拉；留空就继续用免费的 Open-Meteo。
/// </summary>
public partial class WeatherSettingsVm : ObservableObject
{
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _apiHost = "";
    [ObservableProperty] private bool _showApiKey;
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _sourceText = "Open-Meteo（免 Key）";

    public char ApiKeyMask => ShowApiKey ? '\0' : '●';

    /// <summary>换城市弹窗里那枚入口按钮的文字，跟着展开状态与是否已配 key 切换。</summary>
    public string EntryText => IsOpen ? "收起"
        : WeatherConfigStore.Current.HasKey ? "修改" : "配置和风 Key";

    /// <summary>Key / Host 有变动并已落盘：主界面收到后清缓存重拉一次。</summary>
    public event Action? Changed;

    private bool _loading;

    public WeatherSettingsVm() => Reload();

    /// <summary>打开设置页时重读磁盘，别拿着旧凭据。</summary>
    public void Reload()
    {
        WeatherConfigStore.RefreshFromDisk();
        var config = WeatherConfigStore.Current;
        _loading = true;
        ApiKey = config.QWeatherKey;
        ApiHost = config.QWeatherHost;
        _loading = false;
        ShowApiKey = false;
        UpdateSourceText();
    }

    partial void OnShowApiKeyChanged(bool value) => OnPropertyChanged(nameof(ApiKeyMask));

    partial void OnIsOpenChanged(bool value) => OnPropertyChanged(nameof(EntryText));

    partial void OnApiKeyChanged(string value) => Persist();

    partial void OnApiHostChanged(string value) => Persist();

    [RelayCommand]
    private void ToggleShowApiKey() => ShowApiKey = !ShowApiKey;

    /// <summary>换城市弹窗里点「设置天气源」：展开前重读磁盘，收起时只是藏起来。</summary>
    [RelayCommand]
    private void ToggleOpen()
    {
        if (!IsOpen) Reload();
        IsOpen = !IsOpen;
    }

    public void Close() => IsOpen = false;

    [RelayCommand]
    private void OpenConsole()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://console.qweather.com/project")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // 拉不起浏览器不影响配置
        }
    }

    private void Persist()
    {
        if (_loading) return;
        WeatherConfigStore.Save(new WeatherConfig { QWeatherKey = ApiKey, QWeatherHost = ApiHost });
        UpdateSourceText();
        Changed?.Invoke();
    }

    private void UpdateSourceText()
    {
        SourceText = WeatherConfigStore.Current.HasKey
            ? "和风天气 · 失败自动回落 Open-Meteo"
            : "Open-Meteo（免 Key）";
        OnPropertyChanged(nameof(EntryText));
    }
}