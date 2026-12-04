// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using MiHomeHub.Models;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 「添加设备」弹窗（即时提交模式）的写入目标：桌面分区与托盘常用设备卡共用同一套弹窗，
/// 勾选 / 取消直接落到实现者身上，没有确定按钮。
/// </summary>
public interface IPickerTarget
{
    /// <summary>候选设备与场景的来源（弹窗按它列全量卡片）。</summary>
    MainViewModel Main { get; }

    /// <summary>当前已加入的设备（弹窗副标题按它报数）。</summary>
    ObservableCollection<MijiaDevice> Devices { get; }

    /// <summary>当前已加入的场景。</summary>
    ObservableCollection<SceneCardItem> Scenes { get; }

    bool Contains(string cardKey);

    bool ContainsScene(string sceneId);

    void AddDevice(MijiaDevice device);

    void RemoveDevice(MijiaDevice device);

    void AddScene(SceneCardItem scene);

    void RemoveScene(SceneCardItem scene);
}
