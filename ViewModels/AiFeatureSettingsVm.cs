// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>功能开关的一枚：标题 + 一句话说明 + 开关；改动即时落盘。</summary>
public sealed class AiFeatureSwitchVm : ObservableObject
{
    private readonly Action<AiFeatureSwitchVm, bool> _onChanged;
    private bool _syncing;

    public AiFeatureSwitchVm(AiFeatureItem item, Action<AiFeatureSwitchVm, bool> onChanged)
    {
        Key = item.Key;
        Title = item.Title;
        Detail = item.Detail;
        _onChanged = onChanged;
    }

    public string Key { get; }

    public string Title { get; }

    public string Detail { get; }

    /// <summary>不设开关的内置能力只展示标题与说明，界面不画开关。</summary>
    public bool HasSwitch => AiFeatures.IsSwitchable(Key);

    /// <summary>跟着总开关走的两项在总开关关掉时置灰，悬停说明原因。</summary>
    public string UnavailableTip => "先打开上方的「允许 AI 控制设备」";

    private bool _isOn;
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            OnPropertyChanged();
            if (!_syncing) _onChanged(this, value);
        }
    }

    private bool _isAvailable = true;
    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            if (_isAvailable == value) return;
            _isAvailable = value;
            OnPropertyChanged();
        }
    }

    /// <summary>回填开关状态时不触发写盘。</summary>
    public void Set(bool on)
    {
        _syncing = true;
        try { IsOn = on; }
        finally { _syncing = false; }
    }
}

/// <summary>功能开关的一组。</summary>
public sealed class AiFeatureGroupVm
{
    public AiFeatureGroupVm(AiFeatureGroup group, Action<AiFeatureSwitchVm, bool> onChanged)
    {
        Title = group.Title;
        Hint = group.Hint;
        Items = group.Items.Select(i => new AiFeatureSwitchVm(i, onChanged)).ToList();
    }

    public string Title { get; }

    public string Hint { get; }

    public IReadOnlyList<AiFeatureSwitchVm> Items { get; }
}

/// <summary>已安装技能的一行：名称、用途、来源，带启停开关与移除。</summary>
public sealed partial class AiSkillItemVm : ObservableObject
{
    private readonly Action<AiSkillItemVm, bool> _onToggled;
    private readonly Action<AiSkillItemVm> _onRemoved;
    private bool _syncing;

    public AiSkillItemVm(AiSkill skill, Action<AiSkillItemVm, bool> onToggled, Action<AiSkillItemVm> onRemoved)
    {
        Id = skill.Id;
        Name = skill.Name;
        Description = Brief(skill.Description, 110);
        SourceShort = ShortSource(skill.Source);
        _onToggled = onToggled;
        _onRemoved = onRemoved;
        Set(skill.Enabled);
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string SourceShort { get; }

    public bool HasSource => SourceShort.Length > 0;

    private bool _isOn;
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            OnPropertyChanged();
            if (!_syncing) _onToggled(this, value);
        }
    }

    /// <summary>回填开关状态时不触发写库。</summary>
    public void Set(bool on)
    {
        _syncing = true;
        try { IsOn = on; }
        finally { _syncing = false; }
    }

    [RelayCommand]
    private void Remove() => _onRemoved(this);

    private static string Brief(string? text, int max)
    {
        var t = (text ?? "").Replace('\n', ' ').Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }

    private static string ShortSource(string? url)
    {
        var t = (url ?? "").Trim().Replace("https://", "").Replace("http://", "");
        return t.Length > 64 ? t[..64] + "…" : t;
    }
}

/// <summary>
/// AI 管家窗口里的「功能」设置页：把管家能做的事一项项列出来，每项一个开关；
/// 既是开关页，也是能力清单。改动即时落盘，回到对话就按新开关发工具。
/// </summary>
public sealed partial class AiFeatureSettingsVm : ObservableObject
{
    private readonly List<AiFeatureSwitchVm> _all;

    public AiFeatureSettingsVm()
    {
        Groups = AiFeatures.Groups.Select(g => new AiFeatureGroupVm(g, OnSwitchChanged)).ToList();
        _all = Groups.SelectMany(g => g.Items).ToList();
        Sync();
    }

    public IReadOnlyList<AiFeatureGroupVm> Groups { get; }

    /// <summary>已安装的提示型技能（SKILL.md），可单独启停或移除。</summary>
    public ObservableCollection<AiSkillItemVm> Skills { get; } = new();

    public bool HasSkills => Skills.Count > 0;

    public bool NoSkills => Skills.Count == 0;

    /// <summary>AI 管家窗口里的功能设置浮层是否展开。</summary>
    [ObservableProperty] private bool _isConfigOpen;

    /// <summary>保存失败之类的一句提示；平时为空。</summary>
    [ObservableProperty] private string _errorText = "";

    public bool HasError => ErrorText.Length > 0;

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    /// <summary>某枚开关或总开关变了：宿主据此刷新工具与人手提示。</summary>
    public event Action? Changed;

    /// <summary>「允许 AI 控制设备」总开关：和设置 → AI 里那一项是同一个值。</summary>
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
                ErrorText = $"保存失败：{ex.Message}";
                OnPropertyChanged();
                return;
            }

            ErrorText = "";
            OnPropertyChanged();
            SyncAvailability();
            Changed?.Invoke();
        }
    }

    [RelayCommand]
    private void OpenConfig()
    {
        Reload();
        IsConfigOpen = true;
    }

    [RelayCommand]
    private void CloseConfig() => IsConfigOpen = false;

    /// <summary>重读磁盘并回填全部开关（别的实例可能刚改过）。</summary>
    public void Reload()
    {
        AiConfigStore.RefreshFromDisk();
        Sync();
        ReloadSkills();
    }

    private void ReloadSkills()
    {
        AiSkillStore.Reload();
        Skills.Clear();
        foreach (var skill in AiSkillStore.All())
            Skills.Add(new AiSkillItemVm(skill, OnSkillToggled, OnSkillRemoved));
        OnPropertyChanged(nameof(HasSkills));
        OnPropertyChanged(nameof(NoSkills));
    }

    private void OnSkillToggled(AiSkillItemVm item, bool enabled)
    {
        if (AiSkillStore.SetEnabled(item.Id, enabled))
        {
            ErrorText = "";
            Changed?.Invoke();
            return;
        }
        item.Set(!enabled);
        ErrorText = "技能开关保存失败";
    }

    private void OnSkillRemoved(AiSkillItemVm item)
    {
        if (!AiSkillStore.Remove(item.Id))
        {
            ErrorText = "移除技能失败";
            return;
        }
        ErrorText = "";
        ReloadSkills();
        Changed?.Invoke();
    }

    private void Sync()
    {
        ErrorText = "";
        foreach (var item in _all)
        {
            if (string.Equals(item.Key, AiFeatures.AllowControl, StringComparison.Ordinal))
                item.Set(AiConfigStore.AllowControl);
            else
                item.Set(AiConfigStore.IsFeatureEnabled(item.Key));
        }
        OnPropertyChanged(nameof(AllowControl));
        SyncAvailability();
    }

    private void SyncAvailability()
    {
        var master = AiConfigStore.AllowControl;
        foreach (var item in _all.Where(i => AiFeatures.IsControlScoped(i.Key)))
            item.IsAvailable = master;
    }

    private void OnSwitchChanged(AiFeatureSwitchVm item, bool value)
    {
        // 「允许 AI 控制设备」跟着总开关走，不写进普通功能开关表
        if (string.Equals(item.Key, AiFeatures.AllowControl, StringComparison.Ordinal))
        {
            try
            {
                AiConfigStore.SetAllowControl(value);
            }
            catch (Exception ex)
            {
                item.Set(!value);
                ErrorText = $"保存失败：{ex.Message}";
                return;
            }
            ErrorText = "";
            OnPropertyChanged(nameof(AllowControl));
            SyncAvailability();
            Changed?.Invoke();
            return;
        }

        try
        {
            AiConfigStore.SetFeature(item.Key, value);
        }
        catch (Exception ex)
        {
            item.Set(!value);
            ErrorText = $"保存失败：{ex.Message}";
            return;
        }

        ErrorText = "";
        Changed?.Invoke();
    }
}