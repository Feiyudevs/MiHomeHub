// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// AI 窗口里的「对话模型」设置页：和绘图模型设置同一套版式，就地改，不再跳去主设置窗口。
/// <para>
/// 只暴露日常会动的四项：服务商、接口地址、API Key、模型；接口格式与采样参数沿用原配置，
/// 不动就不丢。保存时把这家设为当前使用，回到对话立刻生效。
/// </para>
/// </summary>
public sealed partial class AiChatConfigVm : ObservableObject
{
    private const string NewKey = "new";

    private bool _loading;
    private string _loadedId = "";

    public ObservableCollection<OptionItem> ProviderOptions { get; } = new();
    public ObservableCollection<OptionItem> ModelOptions { get; } = new();

    [ObservableProperty] private string _selectedProviderKey = "";
    [ObservableProperty] private string _selectedModelKey = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private bool _isCustom;
    [ObservableProperty] private bool _isConfigOpen;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private string _testText = "";
    [ObservableProperty] private bool _testIsError;
    [ObservableProperty] private bool _isTesting;

    /// <summary>当前厂商的官网 API Key 获取页；本机或自定义认不出来时为空，界面隐藏这一行。</summary>
    [ObservableProperty] private string _keyUrl = "";

    public bool HasKeyUrl => KeyUrl.Length > 0;

    public string KeyUrlText => HasKeyUrl ? $"获取密钥：{KeyUrl}" : "";

    partial void OnKeyUrlChanged(string value)
    {
        OnPropertyChanged(nameof(HasKeyUrl));
        OnPropertyChanged(nameof(KeyUrlText));
    }

    [RelayCommand]
    private void OpenKeyUrl()
    {
        if (string.IsNullOrWhiteSpace(KeyUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(KeyUrl) { UseShellExecute = true });
        }
        catch
        {
            // 拉不起浏览器不影响配置，静默放过
        }
    }

    public bool HasError => ErrorText.Length > 0;

    public bool TestIsOk => !TestIsError && !string.IsNullOrEmpty(TestText);

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnTestTextChanged(string value) => OnPropertyChanged(nameof(TestIsOk));
    partial void OnTestIsErrorChanged(bool value) => OnPropertyChanged(nameof(TestIsOk));

    partial void OnBaseUrlChanged(string value)
    {
        if (IsCustom) KeyUrl = AiPresets.KeyUrlFor(AiPresets.Custom, value);
        ResetTest();
    }
    partial void OnApiKeyChanged(string value) => ResetTest();
    partial void OnModelChanged(string value) => ResetTest();

    private void ResetTest()
    {
        if (TestText.Length == 0 && !TestIsError) return;
        TestIsError = false;
        TestText = "";
    }

    /// <summary>API Key 是否明文显示；小眼睛点一下切换，默认掩码。</summary>
    [ObservableProperty] private bool _showApiKey;

    public char ApiKeyMask => ShowApiKey ? '\0' : '●';

    partial void OnShowApiKeyChanged(bool value) => OnPropertyChanged(nameof(ApiKeyMask));

    [RelayCommand]
    private void ToggleShowApiKey() => ShowApiKey = !ShowApiKey;

    /// <summary>保存成功后通知宿主刷新模型下拉与状态行。</summary>
    public event Action? Saved;

    [RelayCommand]
    private void OpenConfig()
    {
        AiConfigStore.RefreshFromDisk();
        RebuildOptions();

        var key = AiConfigStore.ActiveId;
        if (!ProviderOptions.Any(o => string.Equals(o.Value as string, key, StringComparison.Ordinal)))
            key = ProviderOptions.FirstOrDefault(o => string.Equals(o.Value as string, AiPresets.DefaultProviderId, StringComparison.Ordinal))?.Value as string
                  ?? ProviderOptions.FirstOrDefault(o => !string.Equals(o.Value as string, NewKey, StringComparison.Ordinal))?.Value as string
                  ?? NewKey;

        _loading = true;
        SelectedProviderKey = key;
        _loading = false;
        Load(key);
        ErrorText = "";
        IsConfigOpen = true;
    }

    /// <summary>新建一家自定义厂商：先落一条空配置，随后填地址、Key 和模型再保存。</summary>
    [RelayCommand]
    private void NewCustomConfig()
    {
        try
        {
            AiConfigStore.SaveProvider(new AiProviderConfig
            {
                Name = NextCustomName(),
                IsCustom = true,
                Preset = AiPresets.Custom,
                Protocol = AiProtocols.OpenAi,
                BaseUrl = "",
                ApiKey = "",
                Model = "",
                Models = [],
            }, activate: false);
        }
        catch (Exception ex)
        {
            ErrorText = $"新建厂商失败：{ex.Message}";
            return;
        }

        AiConfigStore.RefreshFromDisk();
        RebuildOptions();
        if (AiConfigStore.Providers.LastOrDefault(p => p.IsCustom) is { } added)
            SelectedProviderKey = added.Id;
    }

    [RelayCommand]
    private void CloseConfig() => IsConfigOpen = false;

    partial void OnSelectedProviderKeyChanged(string value)
    {
        if (_loading || string.IsNullOrEmpty(value)) return;
        Load(value);
    }

    private void Load(string key)
    {
        ErrorText = "";
        ResetTest();
        ShowApiKey = false;
        ModelOptions.Clear();

        if (string.Equals(key, NewKey, StringComparison.Ordinal))
        {
            _loadedId = "";
            IsCustom = true;
            Name = NextCustomName();
            BaseUrl = "";
            ApiKey = "";
            Model = "";
            KeyUrl = "";
            SelectedModelKey = "";
            return;
        }

        var provider = AiConfigStore.Find(key);
        if (provider is null) return;

        _loadedId = provider.Id;
        IsCustom = provider.IsCustom;
        Name = string.IsNullOrWhiteSpace(provider.Name) ? provider.Preset : provider.Name;
        BaseUrl = provider.BaseUrl;
        ApiKey = provider.ApiKey;
        Model = provider.Model;
        KeyUrl = AiPresets.KeyUrlFor(provider.Preset, provider.BaseUrl);

        foreach (var model in provider.Models)
        {
            ModelOptions.Add(new OptionItem
            {
                Label = AiPresets.LabelFor(provider.Preset, model),
                Value = model,
            });
        }
        _loading = true;
        SelectedModelKey = provider.Model;
        _loading = false;
    }

    partial void OnSelectedModelKeyChanged(string value)
    {
        if (_loading || string.IsNullOrEmpty(value) || string.Equals(value, Model, StringComparison.Ordinal)) return;
        Model = value;
    }

    /// <summary>用屏幕上的值发一次最小请求，验证接口地址 / 密钥 / 模型能不能连通。</summary>
    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting) return;

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            TestIsError = true;
            TestText = "接口地址不能为空";
            return;
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            TestIsError = true;
            TestText = "模型名不能为空";
            return;
        }

        var existing = AiConfigStore.Find(_loadedId);
        var probe = new AiProviderConfig
        {
            Preset = existing?.Preset ?? "custom",
            Protocol = existing?.Protocol ?? AiProtocols.OpenAi,
            BaseUrl = BaseUrl.Trim(),
            ApiKey = ApiKey.Trim(),
            Model = Model.Trim(),
            Temperature = 0,
            MaxTokens = 64,
        };

        IsTesting = true;
        TestIsError = false;
        TestText = "正在测试…";
        try
        {
            var result = await AiClient.TestAsync(probe);
            TestIsError = !result.Ok;
            TestText = result.Ok
                ? (result.Reply.Length > 0 ? $"{result.Message} · {result.Reply}" : result.Message)
                : result.Message;
        }
        catch (Exception ex)
        {
            TestIsError = true;
            TestText = $"测试失败：{ex.Message}";
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void SaveConfig()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            ErrorText = "接口地址不能为空";
            return;
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            ErrorText = "模型名不能为空";
            return;
        }

        var existing = AiConfigStore.Find(_loadedId);
        var models = existing?.Models.ToList() ?? new List<string>();
        var model = Model.Trim();
        if (!models.Contains(model, StringComparer.Ordinal))
            models.Insert(0, model);

        var id = existing?.Id ?? "";
        var name = Name.Trim();
        if (name.Length == 0)
            name = existing?.Name is { Length: > 0 } saved ? saved : NextCustomName();

        try
        {
            AiConfigStore.SaveProvider(new AiProviderConfig
            {
                Id = id,
                Name = name,
                IsCustom = existing?.IsCustom ?? true,
                Preset = existing?.Preset ?? "custom",
                Protocol = existing?.Protocol ?? AiProtocols.OpenAi,
                BaseUrl = BaseUrl.Trim(),
                ApiKey = ApiKey.Trim(),
                Model = model,
                Models = models,
                Temperature = existing?.Temperature ?? AiConfigStore.Current.Temperature,
                MaxTokens = existing?.MaxTokens ?? AiConfigStore.Current.MaxTokens,
            });
        }
        catch (Exception ex)
        {
            ErrorText = $"配置保存失败：{ex.Message}";
            return;
        }

        ErrorText = "";
        IsConfigOpen = false;
        Saved?.Invoke();
    }

    private void RebuildOptions()
    {
        ProviderOptions.Clear();
        foreach (var provider in AiConfigStore.Providers)
        {
            ProviderOptions.Add(new OptionItem
            {
                Label = string.IsNullOrWhiteSpace(provider.Name) ? "未命名" : provider.Name,
                Value = provider.Id,
            });
        }

        if (ProviderOptions.Count == 0)
            ProviderOptions.Add(new OptionItem { Label = "＋ 新建厂商", Value = NewKey });
    }

    private static string NextCustomName()
    {
        var used = AiConfigStore.Providers
            .Where(p => p.IsCustom)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        for (var i = 1; ; i++)
        {
            var name = $"自定义 {i}";
            if (!used.Contains(name)) return name;
        }
    }
}
