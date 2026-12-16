// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>画好的一张图：位图给界面，原始字节给保存，提示词与尺寸留作记录。</summary>
public sealed partial class DrawResultItem : ObservableObject
{
    public DrawResultItem(Bitmap image, byte[] data, string prompt, string meta)
    {
        Image = image;
        Data = data;
        Prompt = prompt;
        Meta = meta;
    }

    public Bitmap Image { get; }

    public byte[] Data { get; }

    public string Prompt { get; }

    /// <summary>底栏那行小字：尺寸 · 模型。</summary>
    public string Meta { get; }

    /// <summary>已落盘的完整路径；空 = 还在内存里。</summary>
    [ObservableProperty] private string _savedPath = "";

    public bool IsSaved => SavedPath.Length > 0;

    partial void OnSavedPathChanged(string value) => OnPropertyChanged(nameof(IsSaved));
}

/// <summary>
/// AI 助手里的「绘图」页：挑模型、写提示词、出图、落盘。
/// <para>
/// 只做四件事：把绘图服务配置铺成下拉、发起出图请求、把结果排进网格、把图存到本地。
/// 配置本身交给 <see cref="ImageGenConfigStore"/>，这里不碰磁盘格式。
/// </para>
/// </summary>
public sealed partial class AiDrawVm : ObservableObject
{
    /// <summary>结果网格最多留这么多张，超出丢最早的并释放位图。</summary>
    private const int MaxResults = 12;

    private CancellationTokenSource? _cts;

    /// <summary>自动保存的文件名尾号：同一秒连出几张也不撞名。</summary>
    private static int _saveSeq;

    public ObservableCollection<OptionItem> ProviderOptions { get; } = new();

    public ObservableCollection<OptionItem> ModelOptions { get; } = new();

    public ObservableCollection<OptionItem> SizeOptions { get; } = new();

    public ObservableCollection<OptionItem> QualityOptions { get; } = new();

    public ObservableCollection<OptionItem> CountOptions { get; } = new();

    public ObservableCollection<DrawResultItem> Results { get; } = new();

    public ObservableCollection<OptionItem> ConfigOptions { get; } = new();

    /// <summary>空态里的示例提示词，点一下填进输入框。</summary>
    public ObservableCollection<string> Ideas { get; } =
    [
        "极简风格的房子图标，蓝色渐变，白色背景",
        "一张智能家居宣传图，温馨客厅，暖光",
        "赛博朋克城市夜景，霓虹灯，雨夜",
        "水墨风格的山间小屋，留白构图",
    ];

    [ObservableProperty] private string _selectedProviderId = "";
    [ObservableProperty] private string _selectedModelKey = "";
    [ObservableProperty] private string _selectedSizeKey = "";
    [ObservableProperty] private string _selectedQualityKey = "";
    [ObservableProperty] private string _selectedCountKey = "1";
    [ObservableProperty] private string _prompt = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorText = "";

    public bool HasStatus => StatusText.Length > 0;

    public bool HasError => ErrorText.Length > 0;

    /// <summary>当前这家还没填 Key：空态与底栏据此亮出配置入口。</summary>
    public bool NeedsKey => string.IsNullOrWhiteSpace(ImageGenConfigStore.Current.ApiKey);

    private void RaiseNeedsKey() => OnPropertyChanged(nameof(NeedsKey));

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private bool _isConfigOpen;

    /// <summary>配置面板里正在编辑的那一家。</summary>
    [ObservableProperty] private string _configProviderKey = "";
    [ObservableProperty] private string _configName = "";
    [ObservableProperty] private string _configBaseUrl = "";
    [ObservableProperty] private string _configApiKey = "";
    [ObservableProperty] private string _configModel = "";
    [ObservableProperty] private bool _configIsCustom;

    /// <summary>生成后自动存到本地图片目录。</summary>
    [ObservableProperty] private bool _autoSave = ImageGenConfigStore.AutoSave;

    /// <summary>配置面板的「另存为」类操作交给窗口：文件选择器只有视图层能开。</summary>
    public event Func<DrawResultItem, Task>? SaveAsRequested;

    /// <summary>提示词示例用的是曲线救国的办法：没有图片选择器，直接把示例填进输入框。</summary>
    public AiDrawVm()
    {
        Results.CollectionChanged += (_, _) =>
        {
            HasResults = Results.Count > 0;
            OnPropertyChanged(nameof(HasResults));
        };

        RebuildProviders();

        // 张数下拉：不填就是空列表，OptionPicker 会露出半截占位字（截图里那枚「择」）
        for (var n = 1; n <= 4; n++)
            CountOptions.Add(new OptionItem { Label = $"{n} 张", Value = n.ToString() });
        SelectedCountKey = "1";
    }

    /// <summary>打开面板时重读一遍配置：别的实例可能刚改过 Key。</summary>
    public void Reload()
    {
        ImageGenConfigStore.RefreshFromDisk();
        RebuildProviders();
        OnPropertyChanged(nameof(AutoSave));
        AutoSave = ImageGenConfigStore.AutoSave;
        RaiseNeedsKey();
    }

    /// <summary>换厂商：第二级模型下拉跟着换成这家的清单，并把这家的当前模型设为出图模型。</summary>
    partial void OnSelectedProviderIdChanged(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (ImageGenConfigStore.Find(value) is not { } provider) return;

        // 只有用户真的换了一家才算切换；打开面板时按配置回填的那次不算
        var switched = !string.Equals(ImageGenConfigStore.ActiveId, value, StringComparison.Ordinal);
        if (switched) ImageGenConfigStore.SetActive(value);

        RebuildModelOptions(provider);
        RebuildSizes();
        RaiseNeedsKey();

        // 自定义接口没有预设地址和模型，切过去就地把设置页打开，省得用户再找入口
        if (switched && (provider.IsCustom
                         || string.Equals(provider.Preset, ImagePresets.Custom, StringComparison.OrdinalIgnoreCase)))
            OpenConfig();
    }

    /// <summary>换模型：只改这一家的当前模型，厂商不变。</summary>
    partial void OnSelectedModelKeyChanged(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var provider = ImageGenConfigStore.Current;
        if (provider is null || string.Equals(provider.Model, value, StringComparison.Ordinal)) return;
        if (!provider.Models.Contains(value, StringComparer.Ordinal)) return;

        provider.Model = value;
        ImageGenConfigStore.SaveProvider(provider);
        RebuildSizes();
        RaiseNeedsKey();
    }

    partial void OnAutoSaveChanged(bool value)
    {
        if (ImageGenConfigStore.AutoSave != value) ImageGenConfigStore.SetAutoSave(value);
    }

    /// <summary>第一级：厂商。名字太长只取「·」前面那截，标题栏放得下。</summary>
    private void RebuildProviders()
    {
        ProviderOptions.Clear();
        foreach (var provider in ImageGenConfigStore.Providers)
        {
            var name = provider.Name.Trim();
            var dot = name.IndexOf('·', StringComparison.Ordinal);
            ProviderOptions.Add(new OptionItem
            {
                Label = dot > 0 ? name[..dot].Trim() : (name.Length > 0 ? name : "未命名"),
                Value = provider.Id,
            });
        }

        var current = ImageGenConfigStore.Current;
        SelectedProviderId = current.Id.Length > 0
            ? current.Id
            : ProviderOptions.FirstOrDefault()?.Value as string ?? "";

        RebuildModelOptions(current);
        RebuildSizes();
    }

    /// <summary>第二级：这家的模型。显示短名，值仍是原样透传给服务商的 model id。</summary>
    private void RebuildModelOptions(ImageProviderConfig? provider)
    {
        ModelOptions.Clear();
        provider ??= ImageGenConfigStore.Current;

        foreach (var model in provider.Models)
        {
            ModelOptions.Add(new OptionItem
            {
                Label = ImagePresets.LabelFor(provider.Preset, model),
                Value = model,
            });
        }

        if (ModelOptions.Any(o => string.Equals(o.Value as string, provider.Model, StringComparison.Ordinal)))
            SelectedModelKey = provider.Model;
        else
            SelectedModelKey = ModelOptions.FirstOrDefault()?.Value as string ?? "";
    }

    /// <summary>尺寸跟着当前模型走：画幅固定五档，清晰度只列这家模型支持的 1K/2K/4K。</summary>
    private void RebuildSizes()
    {
        var (preset, model) = CurrentPresetAndModel();
        var previousAspect = SelectedSizeKey;
        SizeOptions.Clear();
        foreach (var aspect in ImageSizes.AspectsFor(preset, model))
        {
            SizeOptions.Add(new OptionItem { Label = aspect.Label, Value = aspect.Label });
        }

        SelectedSizeKey = SizeOptions.Any(o => string.Equals(o.Value as string, previousAspect, StringComparison.Ordinal))
            ? previousAspect
            : SizeOptions.FirstOrDefault()?.Value as string ?? "";

        var previousQuality = SelectedQualityKey;
        QualityOptions.Clear();
        foreach (var tier in ImageSizes.ResolutionsFor(preset, model))
            QualityOptions.Add(new OptionItem { Label = tier, Value = tier });

        SelectedQualityKey = QualityOptions.Any(o => string.Equals(o.Value as string, previousQuality, StringComparison.Ordinal))
            ? previousQuality
            : ImageSizes.DefaultTierFor(preset, model);
    }

    private (string Preset, string Model) CurrentPresetAndModel()
    {
        var current = ImageGenConfigStore.Current;
        return (ImagePresets.Normalize(current.Preset), current.Model ?? "");
    }

    private ImageSizeOption ResolveSize()
    {
        var (preset, model) = CurrentPresetAndModel();
        return ImageSizes.SizeFor(preset, model, SelectedSizeKey, SelectedQualityKey);
    }

    [RelayCommand]
    private void UseIdea(string? idea)
    {
        if (!string.IsNullOrWhiteSpace(idea)) Prompt = idea;
    }

    /// <summary>出图：校验配置与提示词，发起请求，成功后落内存并（按开关）自动存盘。</summary>
    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (IsBusy) return;

        var config = ImageGenConfigStore.Current;
        if (!config.IsConfigured)
        {
            ErrorText = "还没配置绘图模型";
            OpenConfig();
            return;
        }

        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            ErrorText = "这家服务还没填 API Key";
            OpenConfig();
            return;
        }

        if (string.IsNullOrWhiteSpace(Prompt))
        {
            ErrorText = "先写一句提示词";
            return;
        }

        var size = ResolveSize();
        var count = int.TryParse(SelectedCountKey, out var n) ? Math.Clamp(n, 1, 4) : 1;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        ErrorText = "";
        StatusText = count > 1 ? $"正在画 {count} 张…" : "正在画…";

        try
        {
            var reply = await ImageGenClient.GenerateAsync(config, Prompt, size, count, _cts.Token)
                                             .ConfigureAwait(true);
            if (!reply.Ok)
            {
                ErrorText = reply.Error ?? "生成失败";
                return;
            }

            var presetName = config.Name.Length > 0 ? config.Name : "绘图";
            var meta = $"{size.Tier} · {size.Text} · {PrettyModel(config.Model, config.Preset)}";
            var added = 0;
            foreach (var item in reply.Items)
            {
                var bitmap = TryDecode(item.Data);
                if (bitmap is null) continue;

                var result = new DrawResultItem(bitmap, item.Data, Prompt.Trim(), meta);
                Results.Insert(0, result);
                added++;
                if (AutoSave) SaveToDefault(result);
            }

            TrimResults();

            if (added == 0)
                ErrorText = "图解码失败了，换一家模型再试";
            else
                StatusText = AutoSave ? $"画好了，已存到 {DefaultDir}" : "画好了";
        }
        catch (OperationCanceledException)
        {
            ErrorText = "已取消";
        }
        catch (Exception ex)
        {
            ErrorText = $"生成失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static Bitmap? TryDecode(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>结果超量：丢最旧的那几张，顺手释放位图。</summary>
    private void TrimResults()
    {
        while (Results.Count > MaxResults)
        {
            var last = Results[^1];
            Results.RemoveAt(Results.Count - 1);
            last.Image.Dispose();
        }
    }

    /// <summary>默认落盘目录：系统图片库下的 MiHomeHub\AI绘图。</summary>
    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MiHomeHub", "AI绘图");

    private void SaveToDefault(DrawResultItem item)
    {
        try
        {
            Directory.CreateDirectory(DefaultDir);
            var seq = Interlocked.Increment(ref _saveSeq) % 1000;
            var path = Path.Combine(DefaultDir, $"绘图-{DateTime.Now:yyyyMMdd-HHmmss}-{seq:000}.png");
            File.WriteAllBytes(path, item.Data);
            item.SavedPath = path;
        }
        catch (Exception ex)
        {
            ErrorText = $"保存失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void Save(DrawResultItem? item)
    {
        if (item is null) return;
        SaveToDefault(item);
    }

    [RelayCommand]
    private async Task SaveAsAsync(DrawResultItem? item)
    {
        if (item is null || SaveAsRequested is null) return;
        await SaveAsRequested(item);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(DefaultDir);
            Process.Start(new ProcessStartInfo { FileName = DefaultDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ErrorText = $"打不开目录：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearResults()
    {
        foreach (var item in Results) item.Image.Dispose();
        Results.Clear();
        StatusText = "";
    }

    /// <summary>打开配置面板：默认停在当前使用的那一家。</summary>
    [RelayCommand]
    private void OpenConfig()
    {
        ImageGenConfigStore.RefreshFromDisk();
        RebuildConfigOptions();
        IsConfigOpen = true;
    }

    [RelayCommand]
    private void CloseConfig() => IsConfigOpen = false;

    /// <summary>删掉正在编辑的这条自定义接口；预设厂商不给删。</summary>
    [RelayCommand]
    private void DeleteConfig()
    {
        if (!ConfigIsCustom) return;
        var provider = ImageGenConfigStore.Find(ConfigProviderKey);
        if (provider is null) return;

        try
        {
            ImageGenConfigStore.RemoveProvider(provider.Id);
        }
        catch (Exception ex)
        {
            ErrorText = $"删除失败：{ex.Message}";
            return;
        }

        ImageGenConfigStore.RefreshFromDisk();
        RebuildProviders();
        RebuildConfigOptions();
        RaiseNeedsKey();
        ErrorText = "";
        StatusText = $"已删除「{provider.Name}」";
    }

    /// <summary>再开一家自定义接口：先落一条空配置，随后的字段编辑都写进它。</summary>
    [RelayCommand]
    private void NewCustomConfig()
    {
        var seq = ImageGenConfigStore.Providers.Count(p => p.IsCustom) + 1;
        try
        {
            ImageGenConfigStore.SaveProvider(new ImageProviderConfig
            {
                Name = $"自定义接口 {seq}",
                IsCustom = true,
                Preset = ImagePresets.Custom,
                BaseUrl = "",
                ApiKey = "",
                Model = "",
                Models = [],
            }, activate: false);
        }
        catch (Exception ex)
        {
            ErrorText = $"新建接口失败：{ex.Message}";
            return;
        }

        ImageGenConfigStore.RefreshFromDisk();
        RebuildConfigOptions();

        // 新建的排在最后：直接停在它上面，接着填地址、模型和 Key
        if (ImageGenConfigStore.Providers.LastOrDefault(p => p.IsCustom) is { } added)
            ConfigProviderKey = added.Id;
    }

    private void RebuildConfigOptions()
    {
        ConfigOptions.Clear();
        foreach (var provider in ImageGenConfigStore.Providers)
        {
            ConfigOptions.Add(new OptionItem
            {
                Label = string.IsNullOrWhiteSpace(provider.Name) ? "未命名" : provider.Name,
                Value = provider.Id,
            });
        }

        ConfigProviderKey = ImageGenConfigStore.ActiveId.Length > 0
            ? ImageGenConfigStore.ActiveId
            : ConfigOptions.FirstOrDefault()?.Value as string ?? "";
        LoadConfigFields(ConfigProviderKey);
    }

    partial void OnConfigProviderKeyChanged(string value) => LoadConfigFields(value);

    private void LoadConfigFields(string providerId)
    {
        var provider = ImageGenConfigStore.Find(providerId);
        if (provider is null) return;
        ConfigName = provider.Name;
        ConfigBaseUrl = provider.BaseUrl;
        ConfigApiKey = provider.ApiKey;
        ConfigModel = provider.Model;
        ConfigIsCustom = provider.IsCustom;
    }

    /// <summary>保存当前编辑的这一家：字段回写、落盘、刷新模型下拉。</summary>
    [RelayCommand]
    private void SaveConfig()
    {
        var provider = ImageGenConfigStore.Find(ConfigProviderKey);
        if (provider is null) return;

        if (string.IsNullOrWhiteSpace(ConfigBaseUrl))
        {
            ErrorText = "接口地址不能为空";
            return;
        }

        if (string.IsNullOrWhiteSpace(ConfigModel))
        {
            ErrorText = "模型名不能为空";
            return;
        }

        try
        {
            var models = provider.Models.ToList();
            if (!models.Contains(ConfigModel.Trim(), StringComparer.Ordinal))
                models.Insert(0, ConfigModel.Trim());

            ImageGenConfigStore.SaveProvider(new ImageProviderConfig
            {
                Id = provider.Id,
                Name = ConfigName.Trim(),
                IsCustom = ConfigIsCustom,
                Preset = provider.Preset,
                BaseUrl = ConfigBaseUrl.Trim(),
                ApiKey = ConfigApiKey.Trim(),
                Model = ConfigModel.Trim(),
                Models = models,
            });
        }
        catch (Exception ex)
        {
            ErrorText = $"配置保存失败：{ex.Message}";
            return;
        }

        IsConfigOpen = false;
        ErrorText = "";
        RebuildProviders();
        RaiseNeedsKey();
        StatusText = "配置已保存";
    }

    /// <summary>把 doubao-seedream-5-5-261028 这类 id 收成好读的短名。</summary>
    private static string PrettyModel(string? model, string? preset = null) =>
        ImagePresets.LabelFor(preset, model);
}
