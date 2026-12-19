// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;

namespace MiHomeHub.Views;

/// <summary>
/// 户型编辑器的独立实时预览窗：相当于另开一页 3D 总览（同一套顶栏、胶囊与圆角画布），
/// 内容跟当前编辑的这套方案走；编辑器每改一下就推一版最新场景过来，网页原地重建且保持镜头不动。
/// </summary>
public partial class FloorPlanLivePreviewWindow : SurfaceWindow
{
    public FloorPlanLivePreviewWindow()
    {
        InitializeComponent();
        Overview.BackRequested += (_, _) => Close();
        // 「编辑」已经在前面的主窗口里开着：把主窗口唤到前面，预览窗留在原地继续跟着刷新
        Overview.EditRequested += (_, _) => ActivateOwner();
        Closed += (_, _) => Overview.ReleaseCaches();
    }

    /// <summary>窗口显示前调用：注入真机控制入口，并把当前编辑的方案挂进来。</summary>
    public void Initialize(
        string? planName,
        FloorPlanScene scene,
        Func<IReadOnlyList<string>, bool, Task<bool>>? devicePowerController,
        Func<string, bool?>? devicePowerState,
        Func<string, int, int?>? curtainPositionProvider,
        Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? curtainMotorController,
        Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? deviceControlProvider,
        Func<FloorPlanDocument.DeviceDto, Task>? deviceControlRefresher,
        Func<IReadOnlyList<string>, string, double, bool, string?, Task<bool>>? deviceControlController)
    {
        Overview.DevicePowerController = devicePowerController;
        Overview.DevicePowerState = devicePowerState;
        Overview.CurtainPositionProvider = curtainPositionProvider;
        Overview.CurtainMotorController = curtainMotorController;
        Overview.DeviceControlProvider = deviceControlProvider;
        Overview.DeviceControlRefresher = deviceControlRefresher;
        Overview.DeviceControlController = deviceControlController;
        Overview.EnterLivePreview(planName, scene);
    }

    /// <summary>编辑器改动后的最新场景。</summary>
    public void UpdateScene(FloorPlanScene scene) => Overview.ApplyLiveScene(scene);

    private void ActivateOwner()
    {
        if (Owner is not Window owner) return;
        if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
        owner.Activate();
    }
}