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

/// <summary>户型工作区里的两页：3D 总览和户型编辑器。</summary>
public enum FloorPlanPage
{
    Overview,
    Editor
}

/// <summary>
/// 户型工作区：把 3D 总览和户型编辑器收进主界面，在主内容区里换页而不是另开窗口。
/// 维护一个很浅的返回栈：总览 → 编辑器 → 预览回总览，左上角「返回」逐级退回，
/// 回到栈底再按返回就通知主界面把整个工作区收起来（回到原来的页）。
/// </summary>
public partial class FloorPlanWorkspaceView : UserControl
{
    private readonly List<FloorPlanPage> _stack = new();
    private FloorPlanOverviewView? _overview;
    private FloorPlanEditorView? _editor;

    /// <summary>栈底再退一步：主界面把本工作区藏起来。</summary>
    public event EventHandler? CloseRequested;

    private Func<IReadOnlyList<MijiaDevice>>? _deviceListProvider;
    private Func<IReadOnlyList<string>, bool, Task<bool>>? _devicePowerController;
    private Func<string, bool?>? _devicePowerState;
    private Func<IReadOnlyList<string>>? _litRoomNames;
    private Func<string, int, int?>? _curtainPositionProvider;
    private Func<IReadOnlyList<CurtainMotorRef>, CurtainMotorAction, Task<bool>>? _curtainMotorController;
    private Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? _deviceControlProvider;
    private Func<FloorPlanDocument.DeviceDto, Task>? _deviceControlRefresher;
    private Func<IReadOnlyList<string>, string, double, bool, string?, Task<bool>>? _deviceControlController;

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
        }
    }

    /// <summary>真机当前亮着灯的房间名：3D 里没绑点位 / 只绑了一部分灯的房间也点亮。</summary>
    public Func<IReadOnlyList<string>>? LitRoomNames
    {
        get => _litRoomNames;
        set
        {
            _litRoomNames = value;
            if (_overview is not null) _overview.LitRoomNames = value;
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

    /// <summary>控制器快捷面板描述：按点位图标 + 绑定 did 拼出该品类能显示的控件。</summary>
    public Func<FloorPlanDocument.DeviceDto, FloorPlanDeviceControl?>? DeviceControlProvider
    {
        get => _deviceControlProvider;
        set
        {
            _deviceControlProvider = value;
            if (_overview is not null) _overview.DeviceControlProvider = value;
            if (_editor is not null) _editor.DeviceControlProvider = value;
        }
    }

    /// <summary>快捷面板打开时回读真机能力与状态。</summary>
    public Func<FloorPlanDocument.DeviceDto, Task>? DeviceControlRefresher
    {
        get => _deviceControlRefresher;
        set
        {
            _deviceControlRefresher = value;
            if (_overview is not null) _overview.DeviceControlRefresher = value;
            if (_editor is not null) _editor.DeviceControlRefresher = value;
        }
    }

    /// <summary>快捷面板一步控制：按 did 列表 + 动作名下发。</summary>
    public Func<IReadOnlyList<string>, string, double, bool, string?, Task<bool>>? DeviceControlController
    {
        get => _deviceControlController;
        set
        {
            _deviceControlController = value;
            if (_overview is not null) _overview.DeviceControlController = value;
            if (_editor is not null) _editor.DeviceControlController = value;
        }
    }

    public FloorPlanWorkspaceView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 收起工作区时调用：3D 画布先收起来，编辑器离屏大图还给系统。
    /// 页面对象本身留着（下次打开不用重建控件树），只是不再占着几十兆位图。
    /// </summary>
    public void ReleaseCaches()
    {
        _cachesReleased = true;
        _overview?.ReleaseCaches();
        _editor?.ReleaseViewCache();
        _editor?.CloseLivePreview();
    }

    /// <summary>
    /// 切号 / 退出登录：丢掉按旧账号目录加载出来的总览与编辑器，下次进入按新账号的方案目录重建。
    /// 编辑器先停掉自动保存，避免被移除后把旧账号的文档又写回磁盘。
    /// </summary>
    public void ResetForAccountChange()
    {
        _stack.Clear();
        if (_overview is not null)
        {
            _overview.ReleaseCaches();
            Root.Children.Remove(_overview);
            _overview = null;
        }
        if (_editor is not null)
        {
            _editor.DiscardForAccountReset();
            Root.Children.Remove(_editor);
            _editor = null;
        }
        _cachesReleased = false;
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

        // 「预览看的是哪套，点编辑就编哪套」：进编辑器前先按总览当前方案对齐（已经是同一套就不动画布）
        if (page == FloorPlanPage.Editor && _overview is not null && editor is not null)
            editor.SyncToPlan(_overview.CurrentPlanName);

        // 从编辑器退回预览：先把编辑器里还没落盘 / 还没同步的改动一次性接过来，
        // 不等那 700ms 自动保存防抖——预览切回来就是最新一版，机位保持不动。
        if (page == FloorPlanPage.Overview && overview is not null && editor is not null)
        {
            // 新建方案还没动过任何东西：不落盘，也不拿空白画面覆盖预览里原来那套
            if (!editor.IsUntouchedNewPlan)
            {
                overview.AdoptScene(editor.CommitScene());
                overview.UsePlanName(editor.CurrentPlanName);   // 空白户型首次落盘后名字也跟着换
            }
        }

        if (overview is not null) overview.IsVisible = page == FloorPlanPage.Overview;
        if (editor is not null) editor.IsVisible = page == FloorPlanPage.Editor;
        // 离开编辑器回到总览：独立实时预览窗一起收掉，免留一个没人管的 3D 窗口在后台
        if (page != FloorPlanPage.Editor) editor?.CloseLivePreview();

        // 换页时整块重绘一帧：窗口偶发会在空白处留下 1px 的旧像素（上一屏的残影），
        // 这块区域没有任何控件覆盖，不主动作废就会一直摆在那儿
        Dispatcher.UIThread.Post(() => Root.InvalidateVisual(), DispatcherPriority.Render);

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
                // 每次露出编辑器都确认画布有内容：缓存刚释放过、或上次布局没跑完时，
                // 这里会把空白画布重新居中出图（用户动过的缩放与位置原样保留）
                editor.RefreshView();
                editor.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private FloorPlanOverviewView EnsureOverview()
    {
        if (_overview is not null) return _overview;

        var view = new FloorPlanOverviewView { IsVisible = false };
        view.DevicePowerController = _devicePowerController;
        view.DevicePowerState = _devicePowerState;
        view.LitRoomNames = _litRoomNames;
        view.CurtainPositionProvider = _curtainPositionProvider;
        view.CurtainMotorController = _curtainMotorController;
        view.DeviceControlProvider = _deviceControlProvider;
        view.DeviceControlRefresher = _deviceControlRefresher;
        view.DeviceControlController = _deviceControlController;
        view.BackRequested += (_, _) => GoBack();
        view.EditRequested += (_, _) => Go(FloorPlanPage.Editor);
        // 方案下拉里的「新建方案」：先切到编辑器页，再开一套空白户型（不改动就不落盘）
        view.NewPlanRequested += (_, _) =>
        {
            var editor = EnsureEditor();
            Go(FloorPlanPage.Editor);
            editor.NewBlankPlan();
        };
        Root.Children.Add(view);
        _overview = view;
        return view;
    }

    private FloorPlanEditorView EnsureEditor()
    {
        if (_editor is not null) return _editor;

        var view = new FloorPlanEditorView { IsVisible = false };
        view.DeviceListProvider = _deviceListProvider;
        view.DevicePowerController = _devicePowerController;
        view.DevicePowerState = _devicePowerState;
        view.CurtainPositionProvider = _curtainPositionProvider;
        view.CurtainMotorController = _curtainMotorController;
        view.DeviceControlProvider = _deviceControlProvider;
        view.DeviceControlRefresher = _deviceControlRefresher;
        view.DeviceControlController = _deviceControlController;
        view.BackRequested += (_, _) => GoBack();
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
