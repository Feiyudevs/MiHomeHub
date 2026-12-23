// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    /// <summary>
    /// 同一套「按下才允许提交」的解锁逻辑，给步进器这类非 Slider 控件用：
    /// 限速的 1–10000 档改成步进器后，点 +/− 同样要先 Arm，否则首帧校准值会被当成操作下发。
    /// </summary>
    public static readonly AttachedProperty<bool> ArmControlOnPressProperty =
        AvaloniaProperty.RegisterAttached<object, Control, bool>("ArmControlOnPress");

    public static void SetArmOnPress(Slider slider, bool value) => slider.SetValue(ArmOnPressProperty, value);

    public static bool GetArmOnPress(Slider slider) => slider.GetValue(ArmOnPressProperty);

    public static void SetArmControlOnPress(Control control, bool value) =>
        control.SetValue(ArmControlOnPressProperty, value);

    public static bool GetArmControlOnPress(Control control) => control.GetValue(ArmControlOnPressProperty);

    static SliderArm()
    {
        ArmOnPressProperty.Changed.AddClassHandler<Slider>(OnArmOnPressChanged);
        ArmControlOnPressProperty.Changed.AddClassHandler<Control>(OnArmControlOnPressChanged);
    }

    private static void OnArmControlOnPressChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            control.AddHandler(InputElement.PointerPressedEvent, OnControlPointerPressed,
                RoutingStrategies.Tunnel, handledEventsToo: true);
        else
            control.RemoveHandler(InputElement.PointerPressedEvent, OnControlPointerPressed);
    }

    private static void OnControlPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SpecPropVm vm })
            vm.Arm();
    }

    private static void OnArmOnPressChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            slider.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed,
                RoutingStrategies.Tunnel, handledEventsToo: true);
        else
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 模板里的 Thumb / Slider 自己会把按下事件标记 Handled，普通 += 收不到；
        // 用 handledEventsToo + 隧道阶段保证按在滑杆任何位置都能解锁提交
        if (sender is Slider { DataContext: SpecPropVm vm })
            vm.Arm();
    }
}