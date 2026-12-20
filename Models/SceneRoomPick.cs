// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>手动场景「显示在哪些房间页」里的一个房间可选项。</summary>
public partial class SceneRoomPick : ObservableObject
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";

    [ObservableProperty] private bool _isSelected;
}