// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>画好的一张图：位图给界面，原始字节给保存，提示词与尺寸留作记录。</summary>
public sealed partial class DrawResultItem : ObservableObject
{
    public DrawResultItem(Bitmap image, byte[] data, string prompt, string meta,
                          double box = 300, string storeName = "", string extension = "png")
    {
        Image = image;
        Data = data;
        Prompt = prompt;
        Meta = meta;
        StoreName = storeName;
        Extension = string.IsNullOrWhiteSpace(extension) ? "png" : extension;

        // 气泡里按框等比收：太高的竖图不会把气泡撑出屏幕，小图也不放大
        var w = Math.Max(1, image.PixelSize.Width);
        var h = Math.Max(1, image.PixelSize.Height);
        var scale = Math.Min(box / w, box / h);
        if (scale > 1) scale = 1;
        DisplayWidth = Math.Round(w * scale);
        DisplayHeight = Math.Round(h * scale);
    }

    public Bitmap Image { get; }

    public byte[] Data { get; }

    /// <summary>原图格式：png / jpg / webp / gif / svg。SVG 存的是矢量原文，界面上的 Image 是光栅化好的预览。</summary>
    public string Extension { get; }

    public string Prompt { get; }

    /// <summary>底栏那行小字：尺寸 · 模型。</summary>
    public string Meta { get; }

    /// <summary>本机存档里的图片名（ai.db 的 chat_images 表）；空 = 没进存档。</summary>
    public string StoreName { get; }

    /// <summary>气泡里显示的长宽：按 300（多张时 200）见方的框等比缩好。</summary>
    public double DisplayWidth { get; }

    public double DisplayHeight { get; }

    /// <summary>已落盘的完整路径；空 = 还在内存里。</summary>
    [ObservableProperty] private string _savedPath = "";

    public bool IsSaved => SavedPath.Length > 0;

    /// <summary>保存钮的悬停提示：存过就显示路径，没存过说明点它会做什么。</summary>
    public string SaveTip => IsSaved ? SavedPath : "保存到默认图片目录";

    partial void OnSavedPathChanged(string value)
    {
        OnPropertyChanged(nameof(IsSaved));
        OnPropertyChanged(nameof(SaveTip));
    }
}

/// <summary>
/// 绘图页里的一行：用户的提示词（靠右）、正在画的占位（骨架 + 扫光）、画好的图或报错。
/// 和对话页的气泡同一套排布，出图过程直接落在对话流里。
/// </summary>
public sealed partial class DrawBubble : AiEntry
{
    /// <summary>user / loading / result / error。</summary>

    /// <summary>用户这一轮带的参考图；其它气泡为空。</summary>
    public IReadOnlyList<AiAttachment> Images { get; init; } = [];

    public bool HasImages => Images.Count > 0;

    /// <summary>出图结果；其它气泡为空。</summary>
    [ObservableProperty] private IReadOnlyList<DrawResultItem> _results = [];

    public bool HasResults => Results.Count > 0;

    partial void OnResultsChanged(IReadOnlyList<DrawResultItem> value) => OnPropertyChanged(nameof(HasResults));

    public bool IsUser => Kind == "user";
    public bool IsLoading => Kind == "loading";
    public bool IsResult => Kind == "result";
    public bool IsError => Kind == "error";

    /// <summary>加载占位与结果气泡挂 AI 头像，报错行和对话页一样只留一行红字。</summary>
    public bool FromAssistant => Kind is "loading" or "result";

    /// <summary>提示词气泡和对话页的用户气泡一样，悬停时给「复制 / 编辑 / 重新生成」三个快捷操作。</summary>
    public bool ShowQuickActions => IsUser && !string.IsNullOrWhiteSpace(Text);

    public override string EditTip => "编辑后生成";

    public override string RestartTip => "用这句话重新画";
}

/// <summary>
/// AI 助手里的「绘图」页：挑模型、写提示词、出图、落盘。
/// <para>
/// 出图像对话一样按气泡往下排：提示词靠右，生成中是一块带扫光的占位，画好换成图，
/// 每段绘图会话都进记录列表，点历史能整段翻回来。
/// 配置本身交给 <see cref="ImageGenConfigStore"/>，这里不碰磁盘格式。
/// </para>
/// </summary>
public sealed partial class AiDrawVm : ObservableObject
{
    private CancellationTokenSource? _cts;

    /// <summary>
    /// 当前这次出图的代号：新建 / 翻开历史 / 清空时 +1。
    /// 请求回来发现代号变了，说明这段对话已经被替换，结果直接丢掉，不往新会话里塞。
    /// </summary>
    private int _generation;

    /// <summary>重建下拉选项时置位：避免清空 / 回填选中值触发联动逻辑。</summary>
    private bool _rebuilding;

    /// <summary>自动保存的文件名尾号：同一秒连出几张也不撞名。</summary>
    private static int _saveSeq;

    /// <summary>当前对话的存档 id 由宿主统一持有：出的图按这个 id 落盘，记录与图片才对得上。</summary>
    public Func<string>? EnsureSessionId { get; set; }

    /// <summary>气泡流是宿主那条统一消息流：绘图气泡与对话气泡按出现顺序排在一起。</summary>
    private ObservableCollection<AiEntry>? _feed;

    public void AttachFeed(ObservableCollection<AiEntry> feed)
    {
        if (_feed is not null) _feed.CollectionChanged -= OnFeedChanged;
        _feed = feed;
        feed.CollectionChanged += OnFeedChanged;
        HasMessages = feed.OfType<DrawBubble>().Any();
    }

    private ObservableCollection<AiEntry> Feed => _feed ??= new ObservableCollection<AiEntry>();

    private void OnFeedChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => HasMessages = Feed.OfType<DrawBubble>().Any();

    /// <summary>出图成功 / 失败收尾后通知宿主把整段统一会话落盘。</summary>
    public Action? SaveRequested { get; set; }

    /// <summary>提示词输入框归统一底栏：取当前输入、发完清空、点示例填进去都走这三个回调。</summary>
    public Func<string>? PromptProvider { get; set; }

    public Action? PromptClear { get; set; }

    public Action<string>? IdeaChosen { get; set; }

    public ObservableCollection<OptionItem> ProviderOptions { get; } = new();

    public ObservableCollection<OptionItem> ModelOptions { get; } = new();

    public ObservableCollection<OptionItem> SizeOptions { get; } = new();

    /// <summary>清晰度档：1K / 1.5K / 2K / 4K。</summary>
    public ObservableCollection<OptionItem> TierOptions { get; } = new();

    /// <summary>渲染质量：auto / low / medium / high / xhigh / max，仅支持的模型有内容。</summary>
    public ObservableCollection<OptionItem> QualityOptions { get; } = new();

    /// <summary>输出格式：png / jpeg / gif / svg，仅支持的模型有内容。</summary>
    public ObservableCollection<OptionItem> FormatOptions { get; } = new();

    public ObservableCollection<OptionItem> CountOptions { get; } = new();

    public ObservableCollection<OptionItem> ConfigOptions { get; } = new();
    public ObservableCollection<OptionItem> ConfigModelOptions { get; } = new();

    /// <summary>这一轮准备带上的参考图（图生图 / 改图），点击上传或粘贴进来。</summary>
    public ObservableCollection<AiAttachment> Attachments { get; } = new();

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>参考图数量还没到上限。</summary>
    public bool CanAddImage => Attachments.Count < AiImageCodec.MaxImages;

    public string AttachHint => $"上传参考图（最多 {AiImageCodec.MaxImages} 张），也可以直接粘贴";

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
    [ObservableProperty] private string _selectedTierKey = "";
    [ObservableProperty] private string _selectedQualityKey = "";
    [ObservableProperty] private string _selectedFormatKey = "";
    [ObservableProperty] private bool _transparent;
    [ObservableProperty] private bool _supportsTransparent;
    [ObservableProperty] private bool _hasQualityOptions;
    [ObservableProperty] private bool _hasFormatOptions;
    [ObservableProperty] private string _selectedCountKey = "1";
    [ObservableProperty] private bool _isBusy;

    /// <summary>配置表单的状态提示（配置已保存 / 已删除）；出图进度与报错都进对话气泡。</summary>
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorText = "";

    public bool HasStatus => StatusText.Length > 0;

    public bool HasError => ErrorText.Length > 0;

    /// <summary>当前这家还没填 Key：空态与底栏据此亮出配置入口。</summary>
    public bool NeedsKey => string.IsNullOrWhiteSpace(ImageGenConfigStore.Current.ApiKey);

    /// <summary>当前绘图模型能不能直接用：地址和模型齐了，Key 也填了。</summary>
    public bool ModelReady => ImageGenConfigStore.Current.IsConfigured && !NeedsKey;

    /// <summary>模型没配好时点了生成：不发请求也不弹设置页，让宿主亮出提示条。</summary>
    public event Action? ModelMissing;

    private void RaiseNeedsKey()
    {
        OnPropertyChanged(nameof(NeedsKey));
        OnPropertyChanged(nameof(ModelReady));
    }

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    [ObservableProperty] private bool _hasMessages;
    [ObservableProperty] private bool _isConfigOpen;

    /// <summary>配置面板里正在编辑的那一家。</summary>
    [ObservableProperty] private string _configProviderKey = "";
    [ObservableProperty] private string _configName = "";
    [ObservableProperty] private string _configBaseUrl = "";
    [ObservableProperty] private string _configApiKey = "";
    [ObservableProperty] private string _configModel = "";
    [ObservableProperty] private string _configSelectedModelKey = "";
    [ObservableProperty] private bool _configIsCustom;
    [ObservableProperty] private string _configTestText = "";
    [ObservableProperty] private bool _configTestIsError;
    [ObservableProperty] private bool _configIsTesting;

    /// <summary>配置页 API Key 是否明文显示。</summary>
    [ObservableProperty] private bool _configShowApiKey;

    /// <summary>正在编辑的厂商的官网 API Key 获取页；自定义认不出来时为空，界面隐藏这一行。</summary>
    [ObservableProperty] private string _configKeyUrl = "";

    public bool ConfigHasKeyUrl => ConfigKeyUrl.Length > 0;

    public string ConfigKeyUrlText => ConfigHasKeyUrl ? $"获取密钥：{ConfigKeyUrl}" : "";

    partial void OnConfigKeyUrlChanged(string value)
    {
        OnPropertyChanged(nameof(ConfigHasKeyUrl));
        OnPropertyChanged(nameof(ConfigKeyUrlText));
    }

    [RelayCommand]
    private void OpenConfigKeyUrl()
    {
        if (string.IsNullOrWhiteSpace(ConfigKeyUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(ConfigKeyUrl) { UseShellExecute = true });
        }
        catch
        {
            // 拉不起浏览器不影响配置，静默放过
        }
    }

    public char ConfigApiKeyMask => ConfigShowApiKey ? '\0' : '●';

    partial void OnConfigShowApiKeyChanged(bool value) => OnPropertyChanged(nameof(ConfigApiKeyMask));

    [RelayCommand]
    private void ToggleConfigShowApiKey() => ConfigShowApiKey = !ConfigShowApiKey;

    public bool ConfigTestIsOk => !ConfigTestIsError && !string.IsNullOrEmpty(ConfigTestText);

    partial void OnConfigTestTextChanged(string value) => OnPropertyChanged(nameof(ConfigTestIsOk));
    partial void OnConfigTestIsErrorChanged(bool value) => OnPropertyChanged(nameof(ConfigTestIsOk));

    partial void OnConfigBaseUrlChanged(string value)
    {
        ResetConfigTest();
        RefreshConfigKeyUrl();
    }

    private void RefreshConfigKeyUrl()
    {
        var provider = ImageGenConfigStore.Find(ConfigProviderKey);
        ConfigKeyUrl = ImagePresets.KeyUrlFor(provider?.Preset, ConfigBaseUrl);
    }
    partial void OnConfigApiKeyChanged(string value) => ResetConfigTest();
    partial void OnConfigModelChanged(string value) => ResetConfigTest();

    private void ResetConfigTest()
    {
        if (ConfigTestText.Length == 0 && !ConfigTestIsError) return;
        ConfigTestIsError = false;
        ConfigTestText = "";
    }

    /// <summary>生成后自动存到本地图片目录。</summary>
    [ObservableProperty] private bool _autoSave = ImageGenConfigStore.AutoSave;

    /// <summary>配置面板的「另存为」类操作交给窗口：文件选择器只有视图层能开。</summary>
    public event Func<DrawResultItem, Task>? SaveAsRequested;

    public AiDrawVm()
    {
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
        RebuildOptions();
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
        RebuildOptions();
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
            : DefaultProviderOption(ProviderOptions);

        RebuildModelOptions(current);
        RebuildOptions();
    }

    /// <summary>没有当前服务商时默认落在 OpenAI（最新 GPT 图像模型），找不到再退回第一项。</summary>
    private static string DefaultProviderOption(ObservableCollection<OptionItem> options) =>
        (options.FirstOrDefault(o => string.Equals(o.Value as string, ImagePresets.DefaultProviderId, StringComparison.Ordinal))
         ?? options.FirstOrDefault())?.Value as string ?? "";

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

    /// <summary>选项跟着当前模型走：画幅、清晰度、质量、输出格式与透明底都按模型能力给出。</summary>
    private void RebuildOptions()
    {
        var (preset, model) = CurrentPresetAndModel();
        var spec = ImageModelCatalog.For(preset, model);

        _rebuilding = true;
        try
        {
            var previousAspect = SelectedSizeKey;
            SizeOptions.Clear();
            foreach (var aspect in spec.Aspects)
            {
                SizeOptions.Add(new OptionItem
                {
                    Label = aspect == "auto" ? "自动" : aspect,
                    Value = aspect,
                });
            }

            SelectedSizeKey = SizeOptions.Any(o => string.Equals(o.Value as string, previousAspect, StringComparison.Ordinal))
                ? previousAspect
                : SizeOptions.FirstOrDefault()?.Value as string ?? "";

            var previousTier = SelectedTierKey;
            TierOptions.Clear();
            foreach (var tier in spec.Tiers)
                TierOptions.Add(new OptionItem { Label = tier, Value = tier });

            SelectedTierKey = TierOptions.Any(o => string.Equals(o.Value as string, previousTier, StringComparison.Ordinal))
                ? previousTier
                : ImageSizes.DefaultTierFor(preset, model);

            var previousQuality = SelectedQualityKey;
            QualityOptions.Clear();
            foreach (var quality in spec.Qualities)
                QualityOptions.Add(new OptionItem { Label = QualityLabel(quality), Value = quality });

            HasQualityOptions = QualityOptions.Count > 1;
            SelectedQualityKey = QualityOptions.Any(o => string.Equals(o.Value as string, previousQuality, StringComparison.Ordinal))
                ? previousQuality
                : spec.Qualities.FirstOrDefault() ?? "";

            SupportsTransparent = spec.Transparent;
            if (!spec.Transparent) Transparent = false;

            RebuildFormatOptions((preset, model), spec);
        }
        finally
        {
            _rebuilding = false;
        }
    }

    /// <summary>输出格式：透明底与方舟的 jpeg 互斥，透明时只留 png。</summary>
    private void RebuildFormatOptions((string Preset, string Model) current, ImageModelSpec? spec = null)
    {
        spec ??= ImageModelCatalog.For(current.Preset, current.Model);
        IReadOnlyList<string> formats = spec.Formats;
        if (spec.Transparent && Transparent && current.Preset == ImagePresets.Ark)
            formats = ["png"];

        var previousFormat = SelectedFormatKey;
        FormatOptions.Clear();
        foreach (var format in formats)
            FormatOptions.Add(new OptionItem { Label = format.ToUpperInvariant(), Value = format });

        HasFormatOptions = FormatOptions.Count > 1;
        SelectedFormatKey = FormatOptions.Any(o => string.Equals(o.Value as string, previousFormat, StringComparison.Ordinal))
            ? previousFormat
            : formats.FirstOrDefault() ?? "png";
    }

    partial void OnTransparentChanged(bool value)
    {
        if (_rebuilding) return;
        RebuildFormatOptions(CurrentPresetAndModel());
    }

    private static string QualityLabel(string value) => value switch
    {
        "auto" => "自动",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "超高",
        "max" => "最高",
        _ => value,
    };

    private (string Preset, string Model) CurrentPresetAndModel()
    {
        var current = ImageGenConfigStore.Current;
        return (ImagePresets.Normalize(current.Preset), current.Model ?? "");
    }

    private ImageSizeOption ResolveSize()
    {
        var (preset, model) = CurrentPresetAndModel();
        return ImageSizes.SizeFor(preset, model, SelectedSizeKey, SelectedTierKey);
    }

    [RelayCommand]
    private void UseIdea(string? idea)
    {
        if (!string.IsNullOrWhiteSpace(idea)) IdeaChosen?.Invoke(idea);
    }

    /// <summary>存参考图：解码、缩放到能发的大小，失败就往对话里说一句原因。</summary>
    public void AttachImage(string path) => AddAttachment(() => AiImageCodec.Load(path), Path.GetFileName(path));

    /// <summary>存剪贴板里粘进来的参考图：与选图同一个口径、同一排缩略图。</summary>
    public void AttachImageBytes(byte[] bytes) => AddAttachment(() => AiImageCodec.LoadBytes(bytes), "粘贴的图片");

    private void AddAttachment(Func<(AiImage Image, Bitmap Preview)> load, string name)
    {
        if (Attachments.Count >= AiImageCodec.MaxImages)
        {
            AddError($"一次最多传 {AiImageCodec.MaxImages} 张参考图");
            return;
        }

        try
        {
            var (image, preview) = load();
            Attachments.Add(new AiAttachment(image, preview, name));
            OnAttachmentsChanged();
        }
        catch (AiImageException ex)
        {
            AddError(ex.Message);
        }
        catch (Exception ex)
        {
            AddError($"图片没读进来：{ex.Message}");
        }
    }

    /// <summary>选图 / 粘贴这一步就失败（对话框没开起来等），照实说一句。</summary>
    public void AttachImageFailed(string message) => AddError(message);

    [RelayCommand]
    private void RemoveAttachment(AiAttachment? item)
    {
        if (item is null) return;
        Attachments.Remove(item);
        OnAttachmentsChanged();
    }

    private void ClearAttachments()
    {
        if (Attachments.Count == 0) return;
        Attachments.Clear();
        OnAttachmentsChanged();
    }

    private void OnAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanAddImage));
    }

    /// <summary>
    /// 出图：先把提示词摆进对话，再挂一条加载占位，拿到图后把占位换成结果气泡。
    /// 请求失败 / 取消就撤掉占位，报错也直接摆在对话里。
    /// </summary>
    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (IsBusy) return;

        var config = ImageGenConfigStore.Current;
        if (!ModelReady)
        {
            ModelMissing?.Invoke();
            return;
        }

        var prompt = (PromptProvider?.Invoke() ?? "").Trim();
        if (prompt.Length == 0) return;

        var size = ResolveSize();
        var options = new ImageGenOptions(SelectedQualityKey, Transparent, SelectedFormatKey);
        var count = int.TryParse(SelectedCountKey, out var n) ? Math.Clamp(n, 1, 4) : 1;
        var references = Attachments.ToList();

        // 当前对话的存档 id 由宿主统一发：图片按会话目录落盘，记录和图片才对得上
        var sessionId = EnsureSessionId?.Invoke() ?? Guid.NewGuid().ToString("N")[..12];

        Feed.Add(new DrawBubble { Kind = "user", Text = prompt, Images = references });
        ClearAttachments();
        PromptClear?.Invoke();

        var loading = new DrawBubble
        {
            Kind = "loading",
            Text = count > 1 ? $"正在画 {count} 张…" : "正在画…",
        };
        Feed.Add(loading);

        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var generation = ++_generation;
        ErrorText = "";
        IsBusy = true;

        try
        {
            var reply = await ImageGenClient.GenerateAsync(
                                    config, prompt, size, options, count,
                                    references.Select(a => a.Image).ToList(), cts.Token)
                                             .ConfigureAwait(true);

            // 等待期间已经新建 / 翻开了别的绘图会话：这次的回包不属于现在的对话
            if (generation != _generation) return;

            Feed.Remove(loading);

            if (!reply.Ok)
            {
                // 用户点了停止：撤掉占位就行，不再刷一条红字
                if (cts.IsCancellationRequested) return;
                AddError(reply.Error ?? "生成失败");
                return;
            }

            var decoded = new List<(Bitmap Image, byte[] Data, string Extension)>();
            foreach (var item in reply.Items)
            {
                var bitmap = TryDecode(item.Data, out var extension);
                if (bitmap is not null) decoded.Add((bitmap, item.Data, extension));
            }

            if (decoded.Count == 0)
            {
                AddError("收到的图打不开，换个输出格式再试");
                return;
            }

            var meta = $"{size.Tier} · {size.Text} · {PrettyModel(config.Model, config.Preset)}";
            if (references.Count > 0) meta += $" · 参考图 {references.Count} 张";
            if (Transparent) meta += " · 透明底";
            if (SelectedFormatKey.Length > 0 && !string.Equals(SelectedFormatKey, "png", StringComparison.OrdinalIgnoreCase))
                meta += $" · {SelectedFormatKey.ToUpperInvariant()}";
            // 单张占大一点，多张收小一圈让两张能并排
            var box = decoded.Count == 1 ? 300 : 200;
            var results = new List<DrawResultItem>(decoded.Count);
            foreach (var (bitmap, bytes, extension) in decoded)
            {
                var storeName = AiChatStore.SaveImage(sessionId, bytes, extension) ?? "";
                var result = new DrawResultItem(bitmap, bytes, prompt, meta, box, storeName, extension);
                results.Add(result);
                if (AutoSave && TrySaveToDefault(result) is { } saveError) AddError(saveError);
            }

            Feed.Add(new DrawBubble { Kind = "result", Results = results });
        }
        catch (OperationCanceledException)
        {
            if (generation == _generation) Feed.Remove(loading);
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                Feed.Remove(loading);
                AddError($"生成失败：{ex.Message}");
            }
        }
        finally
        {
            cts.Dispose();
            // 这次出图仍是当前这次：收尾并让宿主整段落盘；已被替换掉就不碰新会话的状态
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                IsBusy = false;
                SaveRequested?.Invoke();
            }
        }
    }

    /// <summary>底栏「停止」：取消正在进行的出图请求。</summary>
    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>换会话前把还在跑的出图甩掉：回包回来也不再落进新会话。</summary>
    public void AbortPending()
    {
        _generation++;
        _cts?.Cancel();
        _cts = null;
        IsBusy = false;
    }

    private void AddError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Feed.Add(new DrawBubble { Kind = "error", Text = message });
    }

    /// <summary>视图层（另存失败这类）把错误直接摆进对话里。</summary>
    public void ReportError(string message) => AddError(message);

    /// <summary>
    /// 把服务端回来的原图字节解成能直接上屏的位图，并认出原图格式：
    /// png / jpg / webp / gif 交给 Avalonia 直接解码；SVG 是矢量文本（GPT 的 SVG 输出走这里），
    /// 按 1024 长边现场光栅化一份预览，原始 SVG 字节原样留着给保存 / 另存。
    /// </summary>
    private static Bitmap? TryDecode(byte[] data, out string extension)
    {
        extension = "png";
        if (data is null || data.Length == 0) return null;

        extension = DetectRasterExtension(data);
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            return new Bitmap(stream);
        }
        catch
        {
            // 不是位图：接着按 SVG 文本试；还不行就返回 null 让上层报错
        }

        if (!TryReadSvgText(data, out var svg)) return null;
        var rendered = RenderSvg(svg);
        if (rendered is not null) extension = "svg";
        return rendered;
    }

    private static string DetectRasterExtension(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return "png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "jpg";
        if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8')
            return "gif";
        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
            && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            return "webp";
        return "png";
    }

    private static bool TryReadSvgText(byte[] data, out string svg)
    {
        svg = "";
        try
        {
            var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) < 0) return false;
            svg = text;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>SVG 文本 → 1024 长边的预览位图（透明底保留 alpha），解析或渲染不了返回 null。</summary>
    private static Bitmap? RenderSvg(string svgText)
    {
        try
        {
            var source = SvgSource.LoadFromSvg(svgText);
            if (source?.Picture is null) return null;
            var svgImage = new SvgImage { Source = source };

            // 优先按矢量画布的真实大小算比例，取不到再退回 SvgImage 自己报的尺寸
            var bounds = source.Picture.CullRect;
            var w = bounds.Width > 0 ? bounds.Width : svgImage.Size.Width;
            var h = bounds.Height > 0 ? bounds.Height : svgImage.Size.Height;
            if (w <= 0 || h <= 0)
            {
                w = 1024;
                h = 1024;
            }

            const double edge = 1024;
            var scale = edge / Math.Max(w, h);
            var pw = Math.Max(1, (int)Math.Round(w * scale));
            var ph = Math.Max(1, (int)Math.Round(h * scale));

            var target = new RenderTargetBitmap(new PixelSize(pw, ph), new Vector(96, 96));
            try
            {
                var view = new Image
                {
                    Source = svgImage,
                    Stretch = Stretch.Fill,
                    Width = pw,
                    Height = ph,
                };
                view.Measure(new Size(pw, ph));
                view.Arrange(new Rect(0, 0, pw, ph));
                target.Render(view);
                return target;
            }
            catch
            {
                target.Dispose();
                return null;
            }
        }
        catch
        {
            // SVG 里用了不支持的写法 / 字库，当解不出来处理
            return null;
        }
    }

    /// <summary>默认落盘目录：系统图片库下的 MiHomeHub\AI绘图。</summary>
    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MiHomeHub", "AI绘图");

    /// <summary>存进默认目录；成功返回 null，失败返回能直接展示的一句话。</summary>
    private static string? TrySaveToDefault(DrawResultItem item)
    {
        try
        {
            Directory.CreateDirectory(DefaultDir);
            var seq = Interlocked.Increment(ref _saveSeq) % 1000;
            var path = Path.Combine(DefaultDir, $"绘图-{DateTime.Now:yyyyMMdd-HHmmss}-{seq:000}.{item.Extension}");
            File.WriteAllBytes(path, item.Data);
            item.SavedPath = path;
            return null;
        }
        catch (Exception ex)
        {
            return $"保存失败：{ex.Message}";
        }
    }

    /// <summary>保存后浮在窗口底部的提示文字，几秒后自己收起。</summary>
    [ObservableProperty] private string _saveToast = "";

    private DispatcherTimer? _saveToastTimer;

    private void ShowSaveToast(string text)
    {
        SaveToast = text;
        _saveToastTimer?.Stop();
        _saveToastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _saveToastTimer?.Stop();
            _saveToastTimer = null;
            SaveToast = "";
        });
        _saveToastTimer.Start();
    }

    /// <summary>
    /// 保存：已自动落盘的图不再复制一份重复文件，直接在资源管理器 / 访达里定位出来；
    /// 没落过盘（关了自动保存或翻出来的历史图）先写进默认目录再定位，并给一句提示。
    /// </summary>
    [RelayCommand]
    private void Save(DrawResultItem? item)
    {
        if (item is null) return;

        var path = item.SavedPath;
        if (path.Length == 0 || !File.Exists(path))
        {
            if (TrySaveToDefault(item) is { } error)
            {
                AddError(error);
                return;
            }
            path = item.SavedPath;
        }

        ShowSaveToast($"已保存到 {path}");
        RevealInExplorer(path);
    }

    /// <summary>在资源管理器 / 访达里选中文件；打开失败不影响保存本身。</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var start = new ProcessStartInfo("open") { UseShellExecute = false };
                start.ArgumentList.Add("-R");
                start.ArgumentList.Add(path);
                Process.Start(start);
            }
        }
        catch
        {
            // 打不开资源管理器时提示条里仍有路径，不影响文件已保存
        }
    }

    [RelayCommand]
    private async Task SaveAsAsync(DrawResultItem? item)
    {
        if (item is null || SaveAsRequested is null) return;
        await SaveAsRequested(item);
    }

    // ==================== 统一会话里的绘图气泡：只负责加 / 清，落盘与打开归宿主 ====================

    /// <summary>开一段新对话前：甩掉还在跑的出图，撤掉界面上所有绘图气泡并释放位图。</summary>
    public void ResetState()
    {
        AbortPending();
        ClearDrawMessages();
        ClearAttachments();
        ErrorText = "";
        StatusText = "";
    }

    /// <summary>只清绘图气泡（对话气泡留给宿主），位图一并释放，换会话时内存里不留旧图。</summary>
    public void ClearDrawMessages()
    {
        foreach (var bubble in Feed.OfType<DrawBubble>().ToList())
        {
            foreach (var item in bubble.Results) item.Image.Dispose();
            Feed.Remove(bubble);
        }
    }

    /// <summary>从存档里翻回一段会话前先清一下：记住最近一条绘图提示词，出图结果的气泡要带着它。</summary>
    public void BeginRestore()
    {
        _restorePrompt = "";
        ClearAttachments();
    }

    private string _restorePrompt = "";

    /// <summary>按顺序把一条绘图存档摆回统一会话：图从本机文件重新解码，找不到的图不留空框。</summary>
    public void RestoreDrawMessage(string sessionId, AiStoredMessage message,
                                   IReadOnlyList<AiAttachment>? images = null)
    {
        switch (message.Kind)
        {
            case "draw-user":
                if (string.IsNullOrWhiteSpace(message.Text) && (images is null || images.Count == 0)) return;
                _restorePrompt = message.Text;
                Feed.Add(new DrawBubble { Kind = "user", Text = message.Text, Images = images ?? [] });
                break;

            case "draw-result":
                var names = message.Images ?? [];
                var box = names.Count == 1 ? 300 : 200;
                var items = new List<DrawResultItem>();
                foreach (var name in names)
                {
                    var bytes = AiChatStore.LoadImage(sessionId, name);
                    if (bytes is null) continue;
                    var bitmap = TryDecode(bytes, out var extension);
                    if (bitmap is null) continue;
                    items.Add(new DrawResultItem(bitmap, bytes, _restorePrompt, message.Meta ?? "", box, name, extension));
                }

                if (items.Count > 0)
                    Feed.Add(new DrawBubble { Kind = "result", Results = items });
                else
                    AddError("这几张图的本机文件找不到了");
                break;

            case "draw-error":
                if (string.IsNullOrWhiteSpace(message.Text)) return;
                AddError(message.Text);
                break;
        }
    }

    /// <summary>重新读盘并回填配置表单，不展开浮层：主设置里的「绘画模型」页切进来时用。</summary>
    public void ReloadConfig()
    {
        ImageGenConfigStore.RefreshFromDisk();
        RebuildProviders();
        RebuildConfigOptions();
        RaiseNeedsKey();
        ErrorText = "";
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
            : DefaultProviderOption(ConfigOptions);
        LoadConfigFields(ConfigProviderKey);
    }

    partial void OnConfigProviderKeyChanged(string value) => LoadConfigFields(value);

    private void LoadConfigFields(string providerId)
    {
        ResetConfigTest();
        ConfigShowApiKey = false;
        ConfigModelOptions.Clear();
        ConfigKeyUrl = "";
        var provider = ImageGenConfigStore.Find(providerId);
        if (provider is null) return;
        ConfigName = provider.Name;
        ConfigBaseUrl = provider.BaseUrl;
        ConfigApiKey = provider.ApiKey;
        ConfigIsCustom = provider.IsCustom;
        ConfigKeyUrl = ImagePresets.KeyUrlFor(provider.Preset, provider.BaseUrl);

        foreach (var model in provider.Models)
        {
            if (ImagePresets.IsLegacy(model)) continue;
            ConfigModelOptions.Add(new OptionItem
            {
                Label = ImagePresets.LabelFor(provider.Preset, model),
                Value = model,
            });
        }
        _loadingConfigFields = true;
        ConfigModel = provider.Model;
        ConfigSelectedModelKey = provider.Model;
        _loadingConfigFields = false;
    }

    private bool _loadingConfigFields;

    partial void OnConfigSelectedModelKeyChanged(string value)
    {
        if (_loadingConfigFields || string.IsNullOrEmpty(value) || string.Equals(value, ConfigModel, StringComparison.Ordinal)) return;
        ConfigModel = value;
    }

    /// <summary>用屏幕上的值按最小尺寸真出一张测试图，验证接口地址 / 密钥 / 模型能不能出图。</summary>
    [RelayCommand]
    private async Task TestConfigAsync()
    {
        if (ConfigIsTesting) return;

        if (string.IsNullOrWhiteSpace(ConfigBaseUrl))
        {
            ConfigTestIsError = true;
            ConfigTestText = "接口地址不能为空";
            return;
        }

        if (string.IsNullOrWhiteSpace(ConfigModel))
        {
            ConfigTestIsError = true;
            ConfigTestText = "模型名不能为空";
            return;
        }

        var provider = ImageGenConfigStore.Find(ConfigProviderKey);
        var probe = new ImageProviderConfig
        {
            Id = provider?.Id ?? "",
            Name = provider?.Name ?? "",
            IsCustom = provider?.IsCustom ?? true,
            Preset = provider?.Preset ?? ImagePresets.Custom,
            BaseUrl = ConfigBaseUrl.Trim(),
            ApiKey = ConfigApiKey.Trim(),
            Model = ConfigModel.Trim(),
            Models = provider?.Models.ToList() ?? new List<string>(),
        };

        ConfigIsTesting = true;
        ConfigTestIsError = false;
        ConfigTestText = "正在测试…";
        try
        {
            var result = await ImageGenClient.TestAsync(probe);
            ConfigTestIsError = !result.Ok;
            ConfigTestText = result.Ok
                ? (result.Reply.Length > 0 ? $"{result.Message} · {result.Reply}" : result.Message)
                : result.Message;
        }
        catch (Exception ex)
        {
            ConfigTestIsError = true;
            ConfigTestText = $"测试失败：{ex.Message}";
        }
        finally
        {
            ConfigIsTesting = false;
        }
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