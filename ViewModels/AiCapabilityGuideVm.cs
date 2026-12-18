// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MiHomeHub.ViewModels;

/// <summary>能力清单里的一枚标题胶囊：默认只露标题，点开后才在所属分组下展示说明。</summary>
public sealed partial class AiCapabilityItemVm : ObservableObject
{
    private readonly Action<AiCapabilityItemVm> _onToggle;

    public AiCapabilityItemVm(AiCapabilityItem item, Action<AiCapabilityItemVm> onToggle)
    {
        Title = item.Title;
        Detail = item.Detail;
        Tag = item.Tag;
        _onToggle = onToggle;
    }

    public string Title { get; }

    public string Detail { get; }

    public string Tag { get; }

    public bool HasTag => Tag.Length > 0;

    /// <summary>当前是不是展开的那一枚；界面靠它切换胶囊高亮。</summary>
    [ObservableProperty]
    private bool _isOpen;

    [RelayCommand]
    private void Toggle() => _onToggle(this);
}

/// <summary>能力清单的一个分组（或上限、安全与隐私这一节）：一组胶囊 + 一块展开的说明。</summary>
public sealed partial class AiCapabilitySectionVm : ObservableObject
{
    public AiCapabilitySectionVm(string title, string hint, IEnumerable<AiCapabilityItem> items)
    {
        Title = title;
        Hint = hint;
        Items = items.Select(i => new AiCapabilityItemVm(i, Toggle)).ToList();
    }

    public string Title { get; }

    public string Hint { get; }

    public IReadOnlyList<AiCapabilityItemVm> Items { get; }

    /// <summary>这一节当前点开的那一枚；同一节里只展开一条，再点一次收起。</summary>
    [ObservableProperty]
    private AiCapabilityItemVm? _selected;

    public bool HasSelection => Selected is not null;

    public string SelectedTitle => Selected?.Title ?? "";

    public string SelectedDetail => Selected?.Detail ?? "";

    partial void OnSelectedChanged(AiCapabilityItemVm? oldValue, AiCapabilityItemVm? newValue)
    {
        if (oldValue is not null) oldValue.IsOpen = false;
        if (newValue is not null) newValue.IsOpen = true;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedTitle));
        OnPropertyChanged(nameof(SelectedDetail));
    }

    private void Toggle(AiCapabilityItemVm item) => Selected = ReferenceEquals(Selected, item) ? null : item;

    /// <summary>收起当前展开的条目（关掉能力清单时调用，下次进来又是干净的标题墙）。</summary>
    public void Collapse() => Selected = null;
}
