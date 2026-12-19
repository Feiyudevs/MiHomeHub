// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

public partial class HotkeysView : UserControl
{
    public HotkeysView()
    {
        InitializeComponent();
    }

    /// <summary>新建：先在 VM 里重置草稿，再开编辑弹窗。</summary>
    private async void OnNewHotkeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (vm.IsHotkeyEditorOpen) return;

        vm.BeginNewHotkey();
        await ShowEditor(vm, owner);
    }

    /// <summary>编辑已绑定：把组合键与卡片灌进草稿后打开同一个弹窗。</summary>
    private async void OnEditHotkeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Button { Tag: HotkeyItemVm item }) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (vm.IsHotkeyEditorOpen) return;

        vm.BeginEditHotkey(item);
        await ShowEditor(vm, owner);
    }

    /// <summary>点键帽 = 直接进编辑窗（未设置就录一个，已有组合键就改）。</summary>
    private async void OnHotkeyKeyPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Control { Tag: HotkeyItemVm item }) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (vm.IsHotkeyEditorOpen) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        vm.BeginEditHotkey(item);
        await ShowEditor(vm, owner);
    }

    /// <summary>删除快捷键：先弹强确认弹窗，勾选「我已知晓」并确认后才真正删除。</summary>
    private async void OnDeleteHotkeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Control { DataContext: HotkeyItemVm item }) return;
        if (item.IsBuiltIn) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var target = string.IsNullOrWhiteSpace(item.TargetText) ? item.ComboText : item.TargetText;
        var kind = string.IsNullOrWhiteSpace(item.ComboText) ? "未设置组合键" : item.ComboText;
        var confirm = new ConfirmDeleteVm("删除快捷键", target, kind, new[]
        {
            "这组按键以后不再触发对应操作",
            "删除后无法恢复，需要重新录制绑定"
        });
        if (await ConfirmDeleteWindow.AskAsync(owner, confirm))
            vm.RemoveHotkey(item);
    }

    private async Task ShowEditor(MainViewModel vm, Window owner)
    {
        try
        {
            var window = new HotkeyEditorWindow(vm);
            window.FitTo(owner);
            await window.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[HotkeysView] 打开编辑弹窗失败：{ex}");
            if (vm.IsHotkeyEditorOpen) vm.CancelHotkeyEditorCommand.Execute(null);
        }
    }
}
