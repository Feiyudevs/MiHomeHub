// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 监控大屏「布局」弹窗里的一行：一路画面在大屏上的位置与显隐。
/// <para>
/// 顺序由视图层的拖动器（<see cref="Controls.ReorderListDrag{TRow}"/>）改，这里只带数据；
/// <see cref="IsVisible"/> 一变，<see cref="CameraWallVm"/> 就按新状态铺格子，改完即时生效。
/// </para>
/// </summary>
public sealed partial class CameraWallLayoutItemVm : ObservableObject
{
    public CameraWallLayoutItemVm(string key, string name, string detail, bool visible)
    {
        Key = key;
        Name = name;
        Detail = detail ?? "";
        _isVisible = visible;
    }

    /// <summary>这一路的流名：既是格子的 SettingsKey，也是顺序 / 显隐落盘的键。</summary>
    public string Key { get; }

    public string Name { get; }

    /// <summary>名字下面那行：家庭、房间、离线这类补充；没有就收起这一行。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    private string _detail = "";

    public bool HasDetail => Detail.Length > 0;

    /// <summary>在监控大屏上显示这一路。</summary>
    [ObservableProperty] private bool _isVisible;
}
