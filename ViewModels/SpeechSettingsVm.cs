// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Speech;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 设置 → AI → 语音识别：语音引擎与凭证。
/// <para>
/// 引擎是下拉选的，目录在 <see cref="SpeechEngines.All"/>；改动即时落盘，
/// 小爱同学和 AI 管家下一次按麦克风就按新配置走。
/// </para>
/// </summary>
public partial class SpeechSettingsVm : ObservableObject
{
    public IReadOnlyList<OptionItem> EngineOptions { get; } =
        SpeechEngines.All.Select(e => new OptionItem { Label = e.Label, Value = e.Key }).ToList();

    [ObservableProperty] private string _engineKey = SpeechEngines.DefaultKey;
    [ObservableProperty] private string _appId = "";
    [ObservableProperty] private string _token = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _statusIsError;

    /// <summary>选中引擎的一句说明，显示在下拉下面。</summary>
    public string EngineNote => SpeechEngines.Find(EngineKey).Note;

    /// <summary>当前引擎的密钥获取页，设置页那颗「获取密钥」按钮跳这里。</summary>
    public string ConsoleUrl => SpeechEngines.Find(EngineKey).ConsoleUrl;

    public bool StatusIsOk => !StatusIsError && !string.IsNullOrEmpty(StatusText);

    public bool IsConfigured => SpeechConfigStore.IsConfigured;

    private bool _loading;

    public SpeechSettingsVm() => Reload();

    /// <summary>打开设置页时重读磁盘，别让两个实例各写各的。</summary>
    public void Reload()
    {
        SpeechConfigStore.RefreshFromDisk();
        var config = SpeechConfigStore.Current;
        _loading = true;
        EngineKey = SpeechEngines.Find(config.Engine).Key;
        AppId = config.AppId;
        Token = config.Token;
        _loading = false;
        StatusIsError = false;
        StatusText = config.IsConfigured ? "已配置" : "";
        OnPropertyChanged(nameof(StatusIsOk));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(EngineNote));
        OnPropertyChanged(nameof(ConsoleUrl));
    }

    partial void OnEngineKeyChanged(string value)
    {
        OnPropertyChanged(nameof(EngineNote));
        OnPropertyChanged(nameof(ConsoleUrl));
        Persist();
    }

    partial void OnAppIdChanged(string value) => Persist();
    partial void OnTokenChanged(string value) => Persist();

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(StatusIsOk));
    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusIsOk));

    private void Persist()
    {
        if (_loading) return;
        try
        {
            SpeechConfigStore.Save(new SpeechConfig
            {
                AppId = AppId,
                Token = Token,
                Engine = EngineKey,
            });
            StatusIsError = false;
            StatusText = Token?.Trim().Length > 0 ? "已保存" : "";
            OnPropertyChanged(nameof(IsConfigured));
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusText = $"保存失败：{ex.Message}";
        }
    }
}
