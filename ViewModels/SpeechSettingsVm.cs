// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    [ObservableProperty] private string _token = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _isTesting;

    /// <summary>AI 管家窗口里的语音设置浮层是否展开；主设置里不用这个状态。</summary>
    [ObservableProperty] private bool _isConfigOpen;

    /// <summary>Access Token 是否明文显示；小眼睛点一下切换，默认掩码。</summary>
    [ObservableProperty] private bool _showToken;

    /// <summary>直接绑 TextBox.PasswordChar：明文给 '\0'，掩码给 ●。</summary>
    public char TokenMask => ShowToken ? '\0' : '●';

    partial void OnShowTokenChanged(bool value) => OnPropertyChanged(nameof(TokenMask));

    [RelayCommand]
    private void ToggleShowToken() => ShowToken = !ShowToken;

    /// <summary>AI 管家窗口内打开语音设置：先重读磁盘，别拿着旧凭证。</summary>
    [RelayCommand]
    private void OpenConfig()
    {
        Reload();
        IsConfigOpen = true;
    }

    [RelayCommand]
    private void CloseConfig() => IsConfigOpen = false;

    /// <summary>「获取密钥」：用系统浏览器打开当前引擎控制台。</summary>
    [RelayCommand]
    private void OpenConsole()
    {
        var url = ConsoleUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 拉不起浏览器不影响配置，静默放过
        }
    }

    /// <summary>选中引擎的一句说明，显示在下拉下面。</summary>
    public string EngineNote => SpeechEngines.Find(EngineKey).Note;

    /// <summary>所选引擎的接口地址（只读展示，和其他模型配置页的「接口地址」同一位置）。</summary>
    public string SpeechUrl => SpeechEngines.Find(EngineKey).Url;

    /// <summary>所选引擎的模型 / 资源 ID（只读展示，对应「模型」一行）。</summary>
    public string ResourceId => SpeechEngines.Find(EngineKey).ResourceId;

    /// <summary>当前引擎的密钥获取页，设置页那颗「获取密钥」按钮跳这里。</summary>
    public string ConsoleUrl => SpeechEngines.Find(EngineKey).ConsoleUrl;

    /// <summary>显示在配置页里的整行文案：前面带上「获取密钥」。</summary>
    public string ConsoleUrlText => string.IsNullOrWhiteSpace(ConsoleUrl) ? "" : $"获取密钥：{ConsoleUrl}";

    [RelayCommand]
    private void SaveConfig()
    {
        Persist();
        if (!StatusIsError) IsConfigOpen = false;
    }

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
        Token = config.Token;
        _loading = false;
        ShowToken = false;
        StatusIsError = false;
        StatusText = config.IsConfigured ? "已配置" : "";
        OnPropertyChanged(nameof(StatusIsOk));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(EngineNote));
        OnPropertyChanged(nameof(ConsoleUrl));
        OnPropertyChanged(nameof(ConsoleUrlText));
        OnPropertyChanged(nameof(SpeechUrl));
        OnPropertyChanged(nameof(ResourceId));
    }

    partial void OnEngineKeyChanged(string value)
    {
        OnPropertyChanged(nameof(EngineNote));
        OnPropertyChanged(nameof(ConsoleUrl));
        OnPropertyChanged(nameof(ConsoleUrlText));
        OnPropertyChanged(nameof(SpeechUrl));
        OnPropertyChanged(nameof(ResourceId));
        Persist();
    }

    partial void OnTokenChanged(string value) => Persist();

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(StatusIsOk));
    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusIsOk));

    /// <summary>用屏幕上的凭证连一次云识别：建连、发一小段静音、等一帧回包。</summary>
    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting) return;
        var probe = new SpeechConfig { Token = Token, Engine = EngineKey };
        if (!probe.IsConfigured)
        {
            StatusIsError = true;
            StatusText = "先填 Access Token";
            return;
        }

        IsTesting = true;
        StatusIsError = false;
        StatusText = "正在测试…";
        try
        {
            var result = await VolcAsrProbe.TestAsync(probe);
            StatusIsError = !result.Ok;
            StatusText = result.Message;
        }
        finally
        {
            IsTesting = false;
        }
    }

    private void Persist()
    {
        if (_loading) return;
        try
        {
            SpeechConfigStore.Save(new SpeechConfig
            {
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
