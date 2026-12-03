// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class ScenesView : UserControl
{
    /// <summary>当前订阅「请求打开定时编辑弹窗」的视图模型（换 DataContext / 卸载时解绑）。</summary>
    private MainViewModel? _timerHostVm;

    public ScenesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindTimerHost(DataContext as MainViewModel);
        AttachedToVisualTree += (_, _) => BindTimerHost(DataContext as MainViewModel);
        DetachedFromVisualTree += (_, _) => BindTimerHost(null);
    }

    private void BindTimerHost(MainViewModel? vm)
    {
        if (ReferenceEquals(_timerHostVm, vm)) return;
        if (_timerHostVm != null) _timerHostVm.TimerEditorOpened -= OnTimerEditorOpened;
        _timerHostVm = vm;
        if (_timerHostVm != null) _timerHostVm.TimerEditorOpened += OnTimerEditorOpened;
    }

    /// <summary>视图模型备好草稿后发这个请求，这里弹出模态窗；关窗由弹窗和视图模型自己收尾。</summary>
    private async void OnTimerEditorOpened(object? sender, EventArgs e)
    {
        var vm = _timerHostVm;
        if (vm?.TimerEditor is not { } editor) return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            vm.Log("[TimerEditor] 编辑面板不在窗口树里，弹不出来");
            return;
        }

        try
        {
            var window = new TimerEditorWindow(editor);
            window.FitTo(owner);
            await window.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            vm.Log($"[TimerEditor] 打开弹窗失败：{ex.GetType().Name} {ex.Message}");
            System.Diagnostics.Debug.WriteLine($"[TimerEditor] 打开弹窗失败：{ex}");
        }
    }
}
