// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Controls;

/// <summary>
/// 给写-only 属性的滑杆用：只有用户真正按下/拖动滑杆后才标记属性可提交，
/// 避免控件初次渲染时的校准值被当成用户操作下发（红外遥控器类设备下发任意一帧都可能开机）。
/// </summary>
public static class SliderArm
{
    public static readonly AttachedProperty<bool> ArmOnPressProperty =
        AvaloniaProperty.RegisterAttached<object, Slider, bool>("ArmOnPress");

    public static void SetArmOnPress(Slider slider, bool value) => slider.SetValue(ArmOnPressProperty, value);

    public static bool GetArmOnPress(Slider slider) => slider.GetValue(ArmOnPressProperty);

    static SliderArm()
    {
        ArmOnPressProperty.Changed.AddClassHandler<Slider>(OnArmOnPressChanged);
    }

    private static void OnArmOnPressChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            slider.PointerPressed += OnPointerPressed;
        else
            slider.PointerPressed -= OnPointerPressed;
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Slider { DataContext: SpecPropVm vm })
            vm.Arm();
    }
}
