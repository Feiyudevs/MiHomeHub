// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;

namespace MiHomeHub.Views;

/// <summary>户型工作区里的三页。</summary>
public enum FloorPlanPage
{
    Overview,
    Editor,
    /// <summary>内嵌 3D 网页：默认 2.5D 机位，可切自由 3D。</summary>
    Web3D
}

/// <summary>
/// 户型工作区：把 2.5D 总览和户型编辑器收进主界面，在主内容区里换页而不是另开窗口。
/// 维护一个很浅的返回栈：总览 → 编辑器 → 预览回总览，左上角「返回」逐级退回，
/// 回到栈底再按返回就通知主界面把整个工作区收起来（回到原来的页）。
/// </summary>
public partial class FloorPlanWorkspaceView : UserControl
{
    private readonly List<FloorPlanPage> _stack = new();
    private FloorPlanDemoView? _overview;
    private FloorPlanEditorView? _editor;
    private FloorPlanWebView? _web;

    /// <summary>栈底再退一步：主界面把本工作区藏起来。</summary>
    public event EventHandler? CloseRequested;

    private Func<IReadOnlyList<MijiaDevice>>? _deviceListProvider;
    private Func<IReadOnlyList<string>, bool, Task<bool>>? _devicePowerController;
    private Func<string, bool?>? _devicePowerState;
    private Func<string, int, int?>? _curtainPositionProvider;
    private Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? _curtainMotorController;

    /// <summary>真实设备清单：编辑器的绑定选择窗用（比本地缓存更新，离线 / 房间状态也准）。</summary>
    public Func<IReadOnlyList<MijiaDevice>>? DeviceListProvider
    {
        get => _deviceListProvider;
        set
        {
            _deviceListProvider = value;
            if (_editor is not null) _editor.DeviceListProvider = value;
        }
    }

    /// <summary>按 did 批量下发开关：预览区点设备圆点时调用。</summary>
    public Func<IReadOnlyList<string>, bool, Task<bool>>? DevicePowerController
    {
        get => _devicePowerController;
        set
        {
            _devicePowerController = value;
            if (_overview is not null) _overview.DevicePowerController = value;
            if (_web is not null) _web.DevicePowerController = value;
        }
    }

    /// <summary>回读真机开关态：打开 / 切回预览时把圆点对齐到真机当前状态。</summary>
    public Func<string, bool?>? DevicePowerState
    {
        get => _devicePowerState;
        set
        {
            _devicePowerState = value;
            if (_overview is not null) _overview.DevicePowerState = value;
            if (_web is not null) _web.DevicePowerState = value;
        }
    }

    /// <summary>回读窗帘电机开合度：双层窗帘按布帘 / 纱帘各自刷新。</summary>
    public Func<string, int, int?>? CurtainPositionProvider
    {
        get => _curtainPositionProvider;
        set
        {
            _curtainPositionProvider = value;
            if (_overview is not null) _overview.CurtainPositionProvider = value;
        }
    }

    /// <summary>按帘层下发窗帘电机：开 / 停 / 关，一个帘层可以一次带多台电机。</summary>
    public Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? CurtainMotorController
    {
        get => _curtainMotorController;
        set
        {
            _curtainMotorController = value;
            if (_overview is not null) _overview.CurtainMotorController = value;
        }
    }

    public FloorPlanWorkspaceView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 收起工作区时调用：两页的离屏大图都还给系统。
    /// 页面对象本身留着（下次打开不用重建控件树），只是不再占着几十兆位图。
    /// </summary>
    public void ReleaseCaches()
    {
        _cachesReleased = true;
        _overview?.ReleaseRenderCache();
        _editor?.ReleaseViewCache();
    }

    /// <summary>刚释放过缓存：重新显示时要在布局跑完后再补一帧，否则页面会是空的。</summary>
    private bool _cachesReleased;

    /// <summary>当前显示的页。</summary>
    public FloorPlanPage Current => _stack.Count > 0 ? _stack[^1] : FloorPlanPage.Overview;

    /// <summary>从主界面进入：清掉上一轮的返回栈，直接落在指定页。</summary>
    public void Open(FloorPlanPage page)
    {
        _stack.Clear();
        _stack.Add(page);
        Apply();
    }

    /// <summary>返回上一页；已经在最外面则交给主界面收起工作区。</summary>
    public void GoBack()
    {
        if (_stack.Count > 1)
        {
            _stack.RemoveAt(_stack.Count - 1);
            Apply();
            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>在同一块区域里切页；目标页已经在栈里就回退过去，不重复压栈。</summary>
    private void Go(FloorPlanPage page)
    {
        var index = _stack.LastIndexOf(page);
        if (index >= 0 && index == _stack.Count - 1) return;
        if (index >= 0) _stack.RemoveRange(index + 1, _stack.Count - index - 1);
        else _stack.Add(page);
        Apply();
    }

    private void Apply()
    {
        var page = Current;
        var restore = _cachesReleased;
        _cachesReleased = false;
        var overview = page == FloorPlanPage.Overview ? EnsureOverview() : _overview;
        var editor = page == FloorPlanPage.Editor ? EnsureEditor() : _editor;
        var web = page == FloorPlanPage.Web3D ? EnsureWeb() : _web;

        // 「预览看的是哪套，点编辑就编哪套」：进编辑器前先按总览当前方案对齐（已经是同一套就不动画布）
        if (page == FloorPlanPage.Editor && _overview is not null && editor is not null)
            editor.SyncToPlan(_overview.CurrentPlanName);

        // 进 3D 前先把当前方案写进网页目录；控件首次挂载时直接按这个地址加载
        if (page == FloorPlanPage.Web3D && web is not null)
            web.OpenPlan(_overview?.CurrentPlanName);

        if (overview is not null) overview.IsVisible = page == FloorPlanPage.Overview;
        if (editor is not null) editor.IsVisible = page == FloorPlanPage.Editor;
        if (web is not null) web.IsVisible = page == FloorPlanPage.Web3D;

        // 切回总览时补一帧：隐藏期间尺寸是 0，重新露出来得按新尺寸重画
        if (page == FloorPlanPage.Overview)
        {
            overview?.Refresh();
            if (restore && overview is not null)
            {
                // 缓存刚被释放过：同步这一下尺寸可能还没恢复，布局后再补一帧
                Dispatcher.UIThread.Post(() =>
                {
                    if (overview.IsVisible) overview.Refresh();
                }, DispatcherPriority.Loaded);
            }
        }
        else if (page == FloorPlanPage.Editor && editor is not null)
        {
            // 画布的 Delete / Ctrl+Z 走本控件的按键处理，得等布局跑完再抢焦点
            Dispatcher.UIThread.Post(() =>
            {
                if (restore) editor.RefreshView();
                editor.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private FloorPlanDemoView EnsureOverview()
    {
        if (_overview is not null) return _overview;

        var view = new FloorPlanDemoView { IsVisible = false };
        view.DevicePowerController = _devicePowerController;
        view.DevicePowerState = _devicePowerState;
        view.CurtainPositionProvider = _curtainPositionProvider;
        view.CurtainMotorController = _curtainMotorController;
        view.BackRequested += (_, _) => GoBack();
        view.EditRequested += (_, _) => Go(FloorPlanPage.Editor);
        view.Web3DRequested += (_, _) => Go(FloorPlanPage.Web3D);
        Root.Children.Add(view);
        _overview = view;
        return view;
    }

    private FloorPlanWebView EnsureWeb()
    {
        if (_web is not null) return _web;

        var view = new FloorPlanWebView { IsVisible = false };
        view.DevicePowerController = _devicePowerController;
        view.DevicePowerState = _devicePowerState;
        view.BackRequested += (_, _) => GoBack();
        Root.Children.Add(view);
        _web = view;
        return view;
    }

    private FloorPlanEditorView EnsureEditor()
    {
        if (_editor is not null) return _editor;

        var view = new FloorPlanEditorView { IsVisible = false };
        view.DeviceListProvider = _deviceListProvider;
        view.BackRequested += (_, _) => GoBack();
        // 点「2.5D 预览」：把当前户型推给总览，再切到那一页（返回时回到编辑器继续画）
        view.PreviewRequested = scene =>
        {
            var overview = EnsureOverview();
            overview.ApplyScene(scene);
            overview.UsePlanName(view.CurrentPlanName);   // 预览停留在刚编的这套，方案名跟着走
            Go(FloorPlanPage.Overview);
        };
        // 保存 / 切方案只做静默同步：总览这一页在前台才跟着换，不打断手上的编辑
        view.SceneCommitted = scene =>
        {
            _overview?.ApplySceneIfOpen(scene);
            _overview?.UsePlanName(view.CurrentPlanName);
        };
        Root.Children.Add(view);
        _editor = view;
        return view;
    }
}
