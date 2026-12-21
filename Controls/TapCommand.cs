// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

/// <summary>
/// 给普通容器（如首页场景迷你卡的 Border）挂上「整块可点」能力：
/// 左键点空白处执行命令，参数默认取控件自己的 DataContext；卡片内部按钮自己吃掉点击，不触发外层命令。
/// </summary>
public static class TapCommand
{
    public static readonly AttachedProperty<ICommand?> CommandProperty =
        AvaloniaProperty.RegisterAttached<Control, ICommand?>("Command", typeof(TapCommand));

    static TapCommand() =>
        CommandProperty.Changed.AddClassHandler<Control>((control, change) =>
        {
            control.Tapped -= OnTapped;
            if (change.NewValue is ICommand) control.Tapped += OnTapped;
        });

    public static ICommand? GetCommand(Control control) => control.GetValue(CommandProperty);

    public static void SetCommand(Control control, ICommand? value) => control.SetValue(CommandProperty, value);

    private static void OnTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control control || control.GetValue(CommandProperty) is not { } command) return;

        // 内部按钮（播放 / 开关等）的点击不冒到整卡
        if (e.Source is Visual source &&
            (source is Button || source.FindAncestorOfType<Button>() is not null)) return;

        var parameter = control.DataContext;
        if (!command.CanExecute(parameter)) return;
        e.Handled = true;
        command.Execute(parameter);
    }
}