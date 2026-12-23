// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>模型标签：一家服务商下保存的模型，点一下切成当前使用，× 再点一次才移除。</summary>
public partial class AiModelTag : ObservableObject
{
    public required string Name { get; init; }

    [ObservableProperty] private bool _isActive;
}

/// <summary>
/// 设置页里的 AI 服务配置：下拉里是「自定义厂商（置顶）+ 预设」，每家各自带一组模型。
/// <para>
/// 表单改动只留在内存，点「保存」才落盘；「测试连接」用屏幕上的值直接发一次最小请求。
/// 已保存的服务商里切换模型会即时生效，不用再点保存。
/// </para>
/// </summary>
public partial class AiSettingsVm : ObservableObject
{
    private const string NewProviderKey = "new";
    private const string TemplatePrefix = "tpl:";

    /// <summary>一家服务商的预设：选完自动回填接口格式、地址和推荐模型，用户仍可再改。</summary>
    public sealed record Preset(string Key, string Label, string Protocol, string BaseUrl, IReadOnlyList<string> Models)
    {
        /// <summary>首选模型，也是默认选中的那个。</summary>
        public string Model => Models.Count > 0 ? Models[0] : "";
    }

    public static readonly Preset[] Presets =
    [
        new("openai", "OpenAI", AiProtocols.OpenAi, "https://api.openai.com/v1", ["gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.1-terra"]),
        new("deepseek", "DeepSeek", AiProtocols.OpenAi, "https://api.deepseek.com/v1", ["deepseek-flash", "deepseek-v4-pro"]),
        new("xiaomi", "小米", AiProtocols.OpenAi, "https://api.xiaomimimo.com/v1", ["mimo-v2.6-pro", "mimo-v2.6-flash"]),
        new("anthropic", "Anthropic", AiProtocols.Anthropic, "https://api.anthropic.com", ["claude-opus-5-5", "claude-fable-5-2", "claude-sonnet-5-5", "claude-haiku-5-5"]),
        new("kimi", "Kimi", AiProtocols.OpenAi, "https://api.moonshot.cn/v1", ["kimi-k3.1-pro", "kimi-k3.1-pro-highspeed"]),
        new("zhipu", "智谱 GLM", AiProtocols.OpenAi, "https://open.bigmodel.cn/api/paas/v4", ["glm-5.4", "glm-5.3", "glm-5.3-flash"]),
        new("qwen", "通义千问", AiProtocols.OpenAi, "https://dashscope.aliyuncs.com/compatible-mode/v1", ["qwen4-max", "qwen3.8-max", "qwen3.7-plus"]),
        new("siliconflow", "硅基流动", AiProtocols.OpenAi, "https://api.siliconflow.cn/v1", ["deepseek-ai/DeepSeek-V4-Pro"]),
        new("ollama", "Ollama 本地", AiProtocols.OpenAi, "http://localhost:11434/v1", ["qwen3:8b"]),
    ];

    /// <summary>服务商下拉：自定义厂商排前面，然后是预设，最后是「自定义」入口。</summary>
    public ObservableCollection<OptionItem> ProviderOptions { get; } = new();

    /// <summary>接口格式只有两档：OpenAI 兼容 / Anthropic。</summary>
    public IReadOnlyList<OptionItem> ProtocolOptions { get; } =
    [
        new() { Label = "OpenAI 兼容", Value = AiProtocols.OpenAi },
        new() { Label = "Anthropic", Value = AiProtocols.Anthropic },
    ];

    /// <summary>当前选中服务商的模型标签。</summary>
    public ObservableCollection<AiModelTag> Models { get; } = new();

    public bool HasModels => Models.Count > 0;

    public string ActiveModel => Models.FirstOrDefault(m => m.IsActive)?.Name ?? "";

    /// <summary>主窗口日志；独立窗口用到时留空。</summary>
    public Action<string>? Log { get; set; }

    [ObservableProperty] private string _selectedProviderKey = NewProviderKey;
    [ObservableProperty] private bool _isCustomEditing;
    [ObservableProperty] private string _customName = "";
    [ObservableProperty] private string _selectedProtocol = AiProtocols.OpenAi;
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _newModel = "";

    /// <summary>API Key 是否明文显示；小眼睛点一下切换。</summary>
    [ObservableProperty] private bool _showApiKey;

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

    /// <summary>按当前表单的厂商重新找一遍官网 API Key 获取页。</summary>
    private void RefreshKeyUrl()
    {
        var preset = !IsCustomEditing && _loadedId.StartsWith("p:", StringComparison.Ordinal)
            ? _loadedId[2..]
            : AiPresets.Custom;
        KeyUrl = AiPresets.KeyUrlFor(preset, BaseUrl);
    }

    public char ApiKeyMask => ShowApiKey ? '\0' : '●';

    partial void OnShowApiKeyChanged(bool value) => OnPropertyChanged(nameof(ApiKeyMask));

    [RelayCommand]
    private void ToggleShowApiKey() => ShowApiKey = !ShowApiKey;

    /// <summary>测试 / 保存的结果提示，空串时设置页不显示这一行。</summary>
    [ObservableProperty] private string _statusText = "";

    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _isBusy;

    /// <summary>状态行走普通配色：非错误且有内容。</summary>
    public bool StatusIsOk => !StatusIsError && !string.IsNullOrEmpty(StatusText);

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(StatusIsOk));

    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusIsOk));

    /// <summary>AI 能不能改设备：勾选即落盘，AI 管家下一次提问就按新权限发工具。</summary>
    public bool AllowControl
    {
        get => AiConfigStore.AllowControl;
        set
        {
            if (AiConfigStore.AllowControl == value) return;
            try
            {
                AiConfigStore.SetAllowControl(value);
            }
            catch (Exception ex)
            {
                Err($"保存失败：{ex.Message}");
                return;
            }

            OnPropertyChanged();
            StatusIsError = false;
            StatusText = value ? "已允许控制设备" : "已改为只读";
        }
    }

    /// <summary>磁盘上的配置和屏幕上的一致（决定切换模型时要不要顺手落盘）。</summary>
    [ObservableProperty] private bool _isSaved;

    /// <summary>删除自定义厂商的二次确认态。</summary>
    [ObservableProperty] private bool _isConfirmingDelete;

    /// <summary>自定义厂商固定给删除入口，预设不允许删。</summary>
    public bool CanDeleteProvider => IsCustomEditing;

    public string DeleteProviderLabel => IsConfirmingDelete ? "确认删除?" : "删除厂商";

    partial void OnIsSavedChanged(bool value) => OnPropertyChanged(nameof(CanDeleteProvider));
    partial void OnIsCustomEditingChanged(bool value) => OnPropertyChanged(nameof(CanDeleteProvider));
    partial void OnIsConfirmingDeleteChanged(bool value) => OnPropertyChanged(nameof(DeleteProviderLabel));

    private bool _loading;

    /// <summary>表单当前装的是哪一家；写盘按它走，不能拿下拉的新值去写旧表单。</summary>
    private string _loadedId = "";

    public AiSettingsVm()
    {
        Models.CollectionChanged += OnModelsChanged;
        Reload();
    }

    /// <summary>旧版本预设用过的模型名；只用来判断「这条记录还是旧的默认值」。</summary>
    private static readonly HashSet<string> LegacyPresetModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "gpt-4o-mini", "gpt-5.6", "deepseek-chat", "deepseek-reasoner", "mimo-v2.5-pro",
        "claude-sonnet-4-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-haiku-5-5",
        "moonshot-v1-8k", "glm-4-flash", "glm-5.4", "glm-5.3", "glm-5.3-flash",
        "qwen-plus", "qwen4-max", "qwen3.8-max", "qwen3.7-plus",
        "qwen2.5:7b", "Qwen/Qwen2.5-7B-Instruct", "kimi-k3.1-pro", "kimi-k3.1-pro-highspeed",
        "deepseek-v4-pro", "deepseek-v4-flash", "deepseek-flash",
        "deepseek-v4.1-flash-1017", "deepseek-v4.1-flash-1214",
        "mimo-v2.6-pro", "mimo-v2.6-flash",
        "deepseek-ai/DeepSeek-V4-Pro",
    };

    /// <summary>从磁盘回填；启动和「导入用户数据」等场景都可以再调一次。</summary>
    public void Reload()
    {
        AiConfigStore.RefreshFromDisk();
        OnPropertyChanged(nameof(AllowControl));
        UpgradePresetDefaults();
        _loading = true;
        RebuildProviderOptions();
        var target = AiConfigStore.ActiveId;
        if (target.Length == 0 || !ProviderOptions.Any(o => Equals(o.Value, target)))
            target = DefaultTargetKey();
        SelectedProviderKey = target;
        _loading = false;
        LoadSelection(target);
    }

    partial void OnSelectedProviderKeyChanged(string value)
    {
        if (_loading || string.IsNullOrEmpty(value)) return;

        // 换厂商前把当前这家补齐写盘，不拦切换（名称空着就补回原名）
        if (value != NewProviderKey) CommitCurrent();

        LoadSelection(value);
    }

    /// <summary>
    /// 打开设置页或切回 AI 分栏时，优先跟随 AI 管家当前在用的那家服务商和模型；
    /// 上一次在设置里的选择只在 AI 管家没选过时兜底。
    /// </summary>
    public void SyncFromActive()
    {
        // 别的实例可能刚改过配置，先以磁盘为准
        AiConfigStore.RefreshFromDisk();
        OnPropertyChanged(nameof(AllowControl));
        RebuildProviderOptions();

        var activeId = AiConfigStore.ActiveId;
        var target = AiConfigStore.Find(activeId)?.Id ?? DefaultTargetKey();

        if (string.Equals(SelectedProviderKey, target, StringComparison.Ordinal))
        {
            SyncActiveModelTag();
            return;
        }

        _loading = true;
        SelectedProviderKey = target;
        _loading = false;
        LoadSelection(target);
    }

    /// <summary>同一家厂商里，把选中的标签对齐到管家当前在用的模型。</summary>
    private void SyncActiveModelTag()
    {
        var saved = AiConfigStore.Find(ResolveProviderId());
        if (saved is null || string.IsNullOrWhiteSpace(saved.Model)) return;

        foreach (var model in Models)
            model.IsActive = string.Equals(model.Name, saved.Model, StringComparison.Ordinal);
        OnPropertyChanged(nameof(ActiveModel));
    }

    partial void OnSelectedProtocolChanged(string value) => AutoSave();
    partial void OnBaseUrlChanged(string value)
    {
        RefreshKeyUrl();
        AutoSave();
    }
    partial void OnApiKeyChanged(string value) => AutoSave();
    partial void OnCustomNameChanged(string value) => AutoSave();

    /// <summary>点模型标签：切成当前使用并落盘。</summary>
    public void SelectModel(AiModelTag? tag)
    {
        if (tag is null) return;
        foreach (var model in Models)
            model.IsActive = ReferenceEquals(model, tag);

        OnPropertyChanged(nameof(ActiveModel));
        AutoSave();
    }

    /// <summary>点标签上的 ×：直接移除，不再二次确认。</summary>
    public void RemoveModel(AiModelTag? tag)
    {
        if (tag is null) return;

        var wasActive = tag.IsActive;
        Models.Remove(tag);
        if (wasActive && Models.Count > 0) Models[0].IsActive = true;
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(ActiveModel));
        ApplyModelChange();
    }

    [RelayCommand]
    private void AddModel()
    {
        var name = NewModel?.Trim() ?? "";
        if (name.Length == 0) return;
        if (Models.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Err("这个模型已经在列表里");
            return;
        }

        Models.Add(new AiModelTag { Name = name, IsActive = Models.Count == 0 });
        NewModel = "";
        StatusIsError = false;
        StatusText = "";
        ApplyModelChange();
    }

    /// <summary>用当前表单值发一次最小请求，验证格式 / 地址 / 密钥 / 模型。</summary>
    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsBusy) return;
        var active = Models.FirstOrDefault(m => m.IsActive) ?? Models.FirstOrDefault();
        if (active is null)
        {
            Err("先添加一个模型");
            return;
        }

        IsBusy = true;
        StatusIsError = false;
        StatusText = "正在连接…";
        try
        {
            var probe = BuildConfig(ResolveProviderId() is { Length: > 0 } id ? id : "c:draft");
            probe.Model = active.Name;
            var result = await AiClient.TestAsync(probe);
            StatusIsError = !result.Ok;
            StatusText = result.Ok ? $"{result.Message} · {result.Reply}" : result.Message;
            Log?.Invoke(StatusText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>载入某家服务商；回填过程中屏蔽字段变更触发的自动保存。</summary>
    private void LoadSelection(string key)
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            LoadSelectionCore(key);
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void LoadSelectionCore(string key)
    {
        IsConfirmingDelete = false;

        // 选「新建厂商」就立刻建一条带默认名字的厂商并选中
        if (key == NewProviderKey)
        {
            CreateCustomProvider();
            return;
        }

        // 预设第一次被选中时直接落成一家正式厂商，之后所有改动都即时保存
        if (key.StartsWith(TemplatePrefix, StringComparison.Ordinal))
        {
            MaterializePreset(key[TemplatePrefix.Length..]);
            return;
        }

        LoadProvider(key);
    }

    /// <summary>把预设落成正式厂商（同一家只建一次），再载入它的表单。</summary>
    private void MaterializePreset(string presetKey)
    {
        var preset = Presets.FirstOrDefault(p => p.Key == presetKey);
        if (preset is null) return;

        var id = "p:" + preset.Key;
        try
        {
            AiConfigStore.SaveProvider(new AiProviderConfig
            {
                Id = id,
                Name = preset.Label,
                IsCustom = false,
                Preset = preset.Key,
                Protocol = preset.Protocol,
                BaseUrl = preset.BaseUrl,
                ApiKey = "",
                Model = preset.Model,
                Models = preset.Models.ToList(),
            });
        }
        catch (Exception ex)
        {
            Err($"保存失败：{ex.Message}");
            return;
        }

        RebuildProviderOptions();
        _loading = true;
        SelectedProviderKey = id;
        LoadProvider(id);
    }

    /// <summary>载入一家已保存的厂商。</summary>
    private void LoadProvider(string id)
    {
        var provider = AiConfigStore.Find(id);
        if (provider is null) return;

        _loadedId = id;
        IsCustomEditing = provider.IsCustom;
        CustomName = provider.Name;
        SelectedProtocol = AiProtocols.Normalize(provider.Protocol);
        BaseUrl = provider.BaseUrl;
        ApiKey = provider.ApiKey;
        NewModel = "";
        RefreshKeyUrl();
        var models = provider.Models.Count > 0
            ? provider.Models
            : string.IsNullOrWhiteSpace(provider.Model)
                ? new List<string>()
                : new List<string> { provider.Model };
        SetModels(models, provider.Model);
        IsSaved = provider.IsConfigured;
        StatusIsError = false;
        StatusText = provider.IsConfigured ? "已配置" : "";
    }

    private void SetModels(IEnumerable<string> names, string active)
    {
        Models.Clear();
        foreach (var name in names.Select(n => n?.Trim() ?? "")
                                  .Where(n => n.Length > 0)
                                  .Distinct(StringComparer.Ordinal))
            Models.Add(new AiModelTag { Name = name, IsActive = string.Equals(name, active, StringComparison.Ordinal) });

        if (Models.Count > 0 && Models.All(m => !m.IsActive)) Models[0].IsActive = true;
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(ActiveModel));
    }

    private void OnModelsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(ActiveModel));
    }

    /// <summary>模型列表、当前模型、服务商全部按 id 写回；顺便把这家设为当前使用。</summary>
    private AiProviderConfig BuildConfig(string id)
    {
        var existing = AiConfigStore.Find(id);
        var active = Models.FirstOrDefault(m => m.IsActive) ?? Models.FirstOrDefault();
        var preset = id.StartsWith("p:", StringComparison.Ordinal) ? id[2..] : "custom";
        return new AiProviderConfig
        {
            Id = id,
            Name = IsCustomEditing ? CustomName?.Trim() ?? "" : PresetLabel(preset),
            IsCustom = IsCustomEditing,
            Preset = preset,
            Protocol = AiProtocols.Normalize(SelectedProtocol),
            BaseUrl = BaseUrl?.Trim() ?? "",
            ApiKey = ApiKey?.Trim() ?? "",
            Model = active?.Name ?? "",
            Models = Models.Select(m => m.Name).ToList(),
            Temperature = existing?.Temperature ?? AiConfigStore.Current.Temperature,
            MaxTokens = existing?.MaxTokens ?? AiConfigStore.Current.MaxTokens,
        };
    }

    /// <summary>模型增删、换当前模型：直接写盘。</summary>
    private void ApplyModelChange() => AutoSave();

    private string ResolveProviderId()
    {
        var key = SelectedProviderKey;
        if (key == NewProviderKey) return "";
        if (key.StartsWith(TemplatePrefix, StringComparison.Ordinal)) return "p:" + key[TemplatePrefix.Length..];
        return key;
    }

    /// <summary>没有当前选择时默认落在 DeepSeek（还没落成正式厂商就用它的预设模板），找不到再退回第一项。</summary>
    private string DefaultTargetKey()
    {
        foreach (var candidate in new[] { AiPresets.DefaultProviderId, TemplatePrefix + AiPresets.DefaultKey })
        {
            if (ProviderOptions.FirstOrDefault(o => string.Equals(o.Value as string, candidate, StringComparison.Ordinal)) is { } option)
                return option.Value as string ?? "";
        }

        return ProviderOptions.FirstOrDefault(o => !Equals(o.Value, NewProviderKey))?.Value as string ?? NewProviderKey;
    }

    private static string PresetLabel(string key)
        => Presets.FirstOrDefault(p => p.Key == key)?.Label ?? "自定义";

    /// <summary>老版本存下的预设模型还是默认值的话，换成当前推荐的一批；用户自己改过就不动。</summary>
    private static void UpgradePresetDefaults()
    {
        foreach (var preset in Presets)
        {
            var saved = AiConfigStore.Find("p:" + preset.Key);
            if (saved is null || saved.IsCustom) continue;

            var models = saved.Models.Count > 0
                ? saved.Models
                : string.IsNullOrWhiteSpace(saved.Model)
                    ? new List<string>()
                    : new List<string> { saved.Model };

            if (models.Count > 0 && !models.All(m => LegacyPresetModels.Contains(m))) continue;
            if (models.SequenceEqual(preset.Models, StringComparer.Ordinal)) continue;

            saved.Models = preset.Models.ToList();
            saved.Model = preset.Model;
            try
            {
                AiConfigStore.SaveProvider(saved, activate: false);
            }
            catch (System.IO.IOException)
            {
                // 升级失败不影响这次使用，下次启动再补
            }
        }
    }

    private void RebuildProviderOptions()
    {
        var keep = SelectedProviderKey;
        var wasLoading = _loading;
        _loading = true;
        ProviderOptions.Clear();

        // 自定义厂商置顶
        foreach (var provider in AiConfigStore.Providers
                     .Where(p => p.IsCustom)
                     .OrderBy(p => p.Name, StringComparer.CurrentCulture))
            ProviderOptions.Add(new OptionItem
            {
                Label = string.IsNullOrWhiteSpace(provider.Name) ? "自定义" : provider.Name,
                Value = provider.Id,
            });

        // 预设按固定顺序；已建过的指向真实 id，没建过的点一下才落成正式厂商
        foreach (var preset in Presets)
        {
            var saved = AiConfigStore.Find("p:" + preset.Key);
            ProviderOptions.Add(new OptionItem { Label = preset.Label, Value = saved?.Id ?? TemplatePrefix + preset.Key });
        }

        ProviderOptions.Add(new OptionItem { Label = "＋ 新建厂商", Value = NewProviderKey });
        SelectedProviderKey = keep;
        _loading = wasLoading;
    }

    /// <summary>当前这家的改动随时落盘；名称空着时暂不写，等切走或改名时再补。</summary>
    private void AutoSave()
    {
        if (_loading) return;

        // 按下拉新值切走时，表单里还是上一家：按「装着的这家」写，别把旧内容塞进新厂商
        var id = _loadedId.Length > 0 ? _loadedId : ResolveProviderId();
        if (id.Length == 0 || AiConfigStore.Find(id) is null) return;

        if (IsCustomEditing)
        {
            var name = CustomName?.Trim() ?? "";
            if (name.Length == 0)
            {
                StatusIsError = false;
                StatusText = "";
                return;
            }

            if (IsDuplicateName(name, id))
            {
                IsSaved = false;
                Err("名称和别家重名");
                return;
            }

            FillFromMatchingPreset(name);
        }

        try
        {
            AiConfigStore.SaveProvider(BuildConfig(id));
            IsSaved = true;
            RebuildProviderOptions();
            StatusIsError = false;
            StatusText = "已保存";
        }
        catch (Exception ex)
        {
            IsSaved = false;
            Err($"保存失败：{ex.Message}");
        }
    }

    /// <summary>切走之前把当前这家收尾：名称空着就恢复原名，重名就自动加序号，然后写盘。</summary>
    private void CommitCurrent()
    {
        var id = _loadedId.Length > 0 ? _loadedId : ResolveProviderId();
        if (id.Length == 0 || AiConfigStore.Find(id) is null) return;

        if (IsCustomEditing)
        {
            var name = CustomName?.Trim() ?? "";
            if (name.Length == 0)
                CustomName = AiConfigStore.Find(id)?.Name is { Length: > 0 } saved ? saved : UniqueName("自定义", id);
            else if (IsDuplicateName(name, id))
                CustomName = UniqueName(name, id);
        }

        AutoSave();
    }

    private static bool IsDuplicateName(string name, string id)
        => AiConfigStore.Providers.Any(p => p.IsCustom
                                            && !string.Equals(p.Id, id, StringComparison.Ordinal)
                                            && string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));

    private static string UniqueName(string name, string id)
    {
        for (var i = 2; ; i++)
        {
            var candidate = $"{name} {i}";
            if (!IsDuplicateName(candidate, id)) return candidate;
        }
    }

    /// <summary>自定义厂商名撞上预设名时，把空着的接口格式、地址和推荐模型补齐（不覆盖已填内容）。</summary>
    private void FillFromMatchingPreset(string name)
    {
        var preset = Presets.FirstOrDefault(p =>
            string.Equals(p.Label, name, StringComparison.CurrentCultureIgnoreCase)
            || string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            SelectedProtocol = preset.Protocol;
            BaseUrl = preset.BaseUrl;
        }

        if (Models.Count == 0 && preset.Models.Count > 0)
            SetModels(preset.Models, preset.Model);
    }

    /// <summary>新建自定义厂商；已经有一条空着的就先复用它，避免点几次就攒一堆空厂商。</summary>
    private void CreateCustomProvider()
    {
        var reusable = AiConfigStore.Providers.FirstOrDefault(p => p.IsCustom
                                                                    && string.IsNullOrWhiteSpace(p.BaseUrl)
                                                                    && string.IsNullOrWhiteSpace(p.ApiKey)
                                                                    && p.Models.Count == 0);
        if (reusable is not null)
        {
            RebuildProviderOptions();
            _loading = true;
            SelectedProviderKey = reusable.Id;
            LoadProvider(reusable.Id);
            IsSaved = true;
            StatusIsError = false;
            StatusText = "";
            return;
        }

        var id = "c:" + Guid.NewGuid().ToString("N");
        try
        {
            AiConfigStore.SaveProvider(new AiProviderConfig
            {
                Id = id,
                Name = NextCustomName(),
                IsCustom = true,
                Preset = "custom",
                Protocol = AiProtocols.OpenAi,
                BaseUrl = "",
                ApiKey = "",
                Model = "",
                Models = [],
            });
        }
        catch (Exception ex)
        {
            Err($"新建失败：{ex.Message}");
            return;
        }

        RebuildProviderOptions();
        _loading = true;
        SelectedProviderKey = id;
        LoadProvider(id);
        IsSaved = true;
        StatusIsError = false;
        StatusText = "已新建";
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

    /// <summary>删除当前自定义厂商：第一下进确认态，第二下真删。</summary>
    [RelayCommand]
    private void DeleteProvider()
    {
        var id = ResolveProviderId();
        var provider = AiConfigStore.Find(id);
        // 预设不给删；自定义就算还没成功落盘也允许丢掉
        if (provider is not null && !provider.IsCustom) return;

        if (!IsConfirmingDelete)
        {
            IsConfirmingDelete = true;
            StatusIsError = false;
            StatusText = "再点一次删除";
            return;
        }

        try
        {
            if (id.Length > 0) AiConfigStore.RemoveProvider(id);
        }
        catch (Exception ex)
        {
            Err($"删除失败：{ex.Message}");
            return;
        }

        IsConfirmingDelete = false;
        RebuildProviderOptions();
        var next = DefaultTargetKey();
        _loading = true;
        SelectedProviderKey = next;
        _loading = false;
        LoadSelection(next);
        StatusIsError = false;
        StatusText = "已删除";
    }

    private void Err(string message)
    {
        StatusIsError = message.Length > 0;
        StatusText = message;
    }
}
