// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services.Plugins;

namespace MiHomeHub.ViewModels;

/// <summary>插件市场里的一张插件行：展示信息 + 安装 / 更新 / 卸载 / 登录状态。</summary>
public sealed partial class PluginMarketItem : ObservableObject
{
    public required PluginIndexEntry Entry { get; init; }

    public string Id => Entry.Id;

    public string Name => Entry.Name;

    public string Description => Entry.Description;

    public string Author => Entry.Author;

    [ObservableProperty] private string _metaText = "";
    [ObservableProperty] private string _permissionsText = "";
    [ObservableProperty] private string _installStateText = "";
    [ObservableProperty] private string _actionText = "安装";
    [ObservableProperty] private bool _canInstall = true;
    [ObservableProperty] private bool _canUninstall;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isRevoked;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private bool _hasError;

    [ObservableProperty] private string _errorText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = "";

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    /// <summary>已安装且 manifest 声明了登录表单时展示凭据输入区。</summary>
    [ObservableProperty] private bool _showAuth;

    [ObservableProperty] private bool _authorizing;

    public ObservableCollection<PluginAuthFieldItem> AuthFields { get; } = new();
}

/// <summary>插件登录表单里的一行字段（text / password / token / select）。</summary>
public sealed partial class PluginAuthFieldItem : ObservableObject
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    public string Placeholder { get; init; } = "";

    public bool IsSelect { get; init; }

    public bool IsSecret { get; init; }

    /// <summary>secret 字段显示掩码 ●，普通字段明文。</summary>
    public char MaskChar => IsSecret ? '●' : '\0';

    public IReadOnlyList<IPickOption> Options { get; init; } = new List<IPickOption>();

    [ObservableProperty] private string _value = "";

    [ObservableProperty] private string _selectedValue = "";
}