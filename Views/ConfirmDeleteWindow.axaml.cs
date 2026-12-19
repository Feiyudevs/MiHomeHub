// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 删除重要内容前的强确认弹窗宿主：无边框透明窗体里放一张居中的 DialogPopup 卡片。
/// 调用方 await <see cref="AskAsync"/>，返回 true 才执行真正的删除。
/// </summary>
public partial class ConfirmDeleteWindow : Window
{
    /// <summary>卡片相对窗口四周的留白：宽度要够投影，高度再留出标题与投影。</summary>
    private const double EdgePadding = 96;

    private readonly ConfirmDeleteVm _vm;
    private Window? _owner;
    private bool _confirmed;

    private ConfirmDeleteWindow(ConfirmDeleteVm vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.Confirmed += OnConfirmed;
        vm.CancelRequested += Close;
        Closed += OnClosed;
    }

    /// <summary>
    /// 弹出强确认弹窗并等待结果：勾选「我已知晓」并点「确认删除」返回 true，
    /// 取消 / 关闭 / 点遮罩都返回 false。
    /// </summary>
    public static async Task<bool> AskAsync(Window? owner, ConfirmDeleteVm vm)
    {
        if (owner == null) return false;
        var window = new ConfirmDeleteWindow(vm);
        window.FitTo(owner);
        await window.ShowDialog(owner);
        return window._confirmed;
    }

    /// <summary>铺满父窗口客户区并让卡片居中，遮罩范围与其它弹窗一致。</summary>
    private void FitTo(Window owner)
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

        // 遮罩只压宿主窗口的圆角卡片：四周放投影的留白不该被压暗
        OverlayWindowChrome.AlignPopup(ConfirmPopup, _owner);

        ConfirmPopup.CardWidth = Math.Min(440, Math.Max(320, Width - EdgePadding));
        ConfirmPopup.CardMaxHeight = Math.Max(320, Height - EdgePadding);
    }

    private void OnOwnerMoved(object? sender, PixelPointEventArgs e) => ApplyBounds();

    private void OnOwnerResized(object? sender, SizeChangedEventArgs e) => ApplyBounds();

    private void OnConfirmed()
    {
        _confirmed = true;
        Close();
    }

    /// <summary>Esc 等同于取消，和遮罩点击、右上角关闭走同一个出口。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _vm.CancelCommand.Execute(null);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _vm.Confirmed -= OnConfirmed;
        _vm.CancelRequested -= Close;

        if (_owner != null)
        {
            _owner.PositionChanged -= OnOwnerMoved;
            _owner.SizeChanged -= OnOwnerResized;
            _owner = null;
        }
    }
}