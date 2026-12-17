// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 托盘常用卡顶部的一枚分组页签：第一枚固定「全部」（Id 为空），其余对应用户建的分组。
/// 右键（或双击）分组页签可重命名 / 删除；「全部」页签不提供管理入口。
/// </summary>
public sealed partial class TrayGroupTabVm : ObservableObject
{
    private readonly TrayQuickVm _owner;

    public TrayGroupTabVm(TrayQuickVm owner, string id, string name)
    {
        _owner = owner;
        Id = id;
        _name = name;
    }

    /// <summary>分组 Id；「全部」页签为空串。</summary>
    public string Id { get; }

    public bool IsAll => Id.Length == 0;

    /// <summary>只有自定义分组能重命名 / 删除，「全部」不行。</summary>
    public bool CanManage => !IsAll;

    public string? Tip => CanManage ? "右键可重命名或删除，双击直接改名" : null;

    [ObservableProperty] private string _name;

    [ObservableProperty] private bool _isActive;

    [RelayCommand]
    private void Select() => _owner.SelectGroup(this);

    [RelayCommand]
    private void Rename() => _owner.BeginRenameGroup(this);

    [RelayCommand]
    private void Delete() => _owner.DeleteGroup(this);
}
