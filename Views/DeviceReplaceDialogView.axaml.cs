// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 换设备弹窗：正文逻辑在 MainViewModel.DeviceReplace；
/// 这里只负责装载 XAML，以及把「选择设备」交给应用里现成的 TargetPickerWindow。
/// </summary>
public partial class DeviceReplaceDialogView : UserControl
{
    private bool _pickerOpen;

    private MainViewModel? Vm => DataContext as MainViewModel;

    public DeviceReplaceDialogView()
    {
        InitializeComponent();
    }

    private async void OnPickOldDevice(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var candidates = vm.ReplaceOldCandidates();
        if (candidates.Count == 0) return;

        await PickAsync(vm, candidates, vm.ReplaceOldSelected,
            "这些设备在当前家庭的场景里出现过", "选中旧设备后点确定",
            did => vm.SelectReplaceOld(did));
    }

    private async void OnPickNewDevice(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var candidates = vm.NewCandidates();
        if (candidates.Count == 0) return;

        await PickAsync(vm, candidates, vm.ReplaceNewSelected,
            "同一个家里的设备，同型号排在前面", "选中新设备后点确定",
            did => vm.SelectReplaceNew(did));
    }

    private async Task PickAsync(
        MainViewModel vm,
        IReadOnlyList<MijiaDevice> candidates,
        string? selectedDid,
        string emptySubtitle,
        string footerHint,
        Action<string> commit)
    {
        if (_pickerOpen) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        _pickerOpen = true;
        try
        {
            var picker = new TargetPickerWindow();
            picker.ConfigureSingleDevice(candidates, selectedDid, emptySubtitle, footerHint);
            picker.FitTo(owner);
            await picker.ShowDialog(owner);
            if (picker.Confirmed && picker.SelectedDevice is { } device)
                commit(device.Did);
        }
        catch (Exception ex)
        {
            vm.Log($"[换设备] 打开设备选择窗失败：{ex.Message}");
        }
        finally
        {
            _pickerOpen = false;
        }
    }
}
