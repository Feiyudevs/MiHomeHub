// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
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

    [ObservableProperty] private string _selectedProviderKey = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private bool _isCustom;
    [ObservableProperty] private bool _isConfigOpen;
    [ObservableProperty] private string _errorText = "";

    public bool HasError => ErrorText.Length > 0;

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    /// <summary>保存成功后通知宿主刷新模型下拉与状态行。</summary>
    public event Action? Saved;

    [RelayCommand]
    private void OpenConfig()
    {
        AiConfigStore.RefreshFromDisk();
        RebuildOptions();

        var key = AiConfigStore.ActiveId;
        if (!ProviderOptions.Any(o => string.Equals(o.Value as string, key, StringComparison.Ordinal)))
            key = ProviderOptions.FirstOrDefault(o => !string.Equals(o.Value as string, NewKey, StringComparison.Ordinal))?.Value as string
                  ?? NewKey;

        _loading = true;
        SelectedProviderKey = key;
        _loading = false;
        Load(key);
        ErrorText = "";
        IsConfigOpen = true;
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

        if (string.Equals(key, NewKey, StringComparison.Ordinal))
        {
            _loadedId = "";
            IsCustom = true;
            Name = NextCustomName();
            BaseUrl = "";
            ApiKey = "";
            Model = "";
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
