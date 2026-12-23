// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 「新建 / 编辑定时」弹窗宿主：无边框透明窗体里放一张居中的 DialogPopup 卡片。
/// 草稿都在 <see cref="TimerEditorVm"/> 上，这里只管开窗、铺满父窗口和弹设备选择器。
/// </summary>
public partial class TimerEditorWindow : Window
{
    /// <summary>卡片相对窗口四周的留白：宽度要够投影，高度再留出标题与投影。</summary>
    private const double EdgePadding = 96;

    private readonly TimerEditorVm _vm;

    private Window? _owner;

    /// <summary>设备选择窗是否已经开着（防双击连开两个）。</summary>
    private bool _devicePickerOpen;

    /// <summary>图标选择窗是否已经开着。</summary>
    private bool _iconPickerOpen;

    public TimerEditorWindow(TimerEditorVm vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.CloseRequested += OnCloseRequested;
        vm.ActionEditRequested += OnActionEditRequested;
        vm.IconEditorRequested += OnIconEditorRequested;
        Closed += OnClosed;
    }

    /// <summary>弹窗里点图标：挂在本窗上弹选择窗，不和主窗口抢宿主。</summary>
    private async void OnIconEditorRequested(CustomIconTarget target)
    {
        if (_iconPickerOpen) return;
        _iconPickerOpen = true;
        try
        {
            var window = new IconPickerWindow(target);
            await window.ShowDialog(this);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TimerEditor] 打开图标选择窗失败：{ex.Message}");
        }
        finally
        {
            _iconPickerOpen = false;
        }
    }

    /// <summary>铺满父窗口客户区并让卡片居中，遮罩范围与其它弹窗一致。</summary>
    public void FitTo(Window owner)
    {
        _owner = owner;
        ApplyBounds();

        owner.PositionChanged += OnOwnerMoved;
        owner.SizeChanged += OnOwnerResized;
    }

    private void ApplyBounds()
    {
        if (_owner == null) return;

        var size = _owner.ClientSize;
        Width = Math.Max(420, size.Width);
        Height = Math.Max(360, size.Height);
        Position = _owner.PointToScreen(new Point(0, 0));

        // 遮罩只压主窗口的圆角卡片：四周放投影的留白不该被压暗
        OverlayWindowChrome.AlignPopup(EditorPopup, _owner);

        EditorPopup.CardWidth = Math.Min(520, Math.Max(340, Width - EdgePadding));
        EditorPopup.CardMaxHeight = Math.Max(320, Height - EdgePadding);
    }

    private void OnOwnerMoved(object? sender, PixelPointEventArgs e) => ApplyBounds();

    private void OnOwnerResized(object? sender, SizeChangedEventArgs e) => ApplyBounds();

    /// <summary>删除定时：先弹强确认弹窗，勾选「我已知晓」并确认后才真正删除。</summary>
    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm.IsNew) return;

        var confirm = new ConfirmDeleteVm("删除定时", _vm.DeleteTargetName, "本机定时任务", new[]
        {
            "删除后这个定时不会再执行",
            "删除后无法恢复，需要重新创建"
        });
        if (!await ConfirmDeleteWindow.AskAsync(this, confirm)) return;
        _vm.DeleteConfirmed();
    }

    /// <summary>联动触发设备：同一个选择窗，回来交给视图模型拉可读属性。</summary>
    private async void OnPickTriggerDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (_devicePickerOpen) return;

        _devicePickerOpen = true;
        try
        {
            var picker = new TargetPickerWindow();
            picker.ConfigureSingleDevice(_vm.TriggerDeviceCandidates, null,
                "点一台设备作为联动触发源",
                "确定后回到联动编辑，继续选属性和条件");
            picker.FitTo(this);

            await picker.ShowDialog(this);
            if (picker.SelectedDevice is { } device) _vm.SelectTriggerDevice(device);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TimerEditor] 打开触发设备选择窗失败：{ex.Message}");
        }
        finally
        {
            _devicePickerOpen = false;
        }
    }

    /// <summary>设备行：弹出与触发条件 / 添加动作同一套的选择窗，回来交给视图模型拉属性。</summary>
    private async void OnPickDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (_devicePickerOpen) return;

        _devicePickerOpen = true;
        try
        {
            var picker = new TargetPickerWindow();
            picker.ConfigureSingleDevice(_vm.DeviceCandidates, null,
                "点一台设备选中，确定后加入定时动作",
                "确定后回到定时编辑，继续选属性和值");
            picker.FitTo(this);

            await picker.ShowDialog(this);
            if (picker.SelectedDevice is { } device) _vm.SelectDevice(device);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TimerEditor] 打开设备选择窗失败：{ex.Message}");
        }
        finally
        {
            _devicePickerOpen = false;
        }
    }

    /// <summary>Esc 等同于「取消」，和遮罩点击、右上角关闭走同一个出口。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _vm.CancelCommand.Execute(null);
    }

    /// <summary>视图模型保存 / 取消 / 删除完成后自己关窗。</summary>
    private void OnCloseRequested() => Close();

    /// <summary>点已有动作回填后，把下方设备 / 属性 / 值编辑区滚进视野。</summary>
    private void OnActionEditRequested() =>
        Dispatcher.UIThread.Post(() => ActionEditorCard.BringIntoView(), DispatcherPriority.Loaded);

    /// <summary>窗口被直接关掉时摘掉宿主监听（草稿没有落盘，等同取消）。</summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _vm.CloseRequested -= OnCloseRequested;
        _vm.ActionEditRequested -= OnActionEditRequested;
        _vm.IconEditorRequested -= OnIconEditorRequested;

        if (_owner != null)
        {
            _owner.PositionChanged -= OnOwnerMoved;
            _owner.SizeChanged -= OnOwnerResized;
            _owner = null;
        }
    }
}
