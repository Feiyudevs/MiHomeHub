// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;

namespace MiHomeHub.Controls;

/// <summary>
/// 按需创建的重视图宿主：只在 <see cref="When"/> 第一次变 true 时才把 <see cref="ContentControl.ContentTemplate"/>
/// 里的那棵子树实例化出来。
///
/// 背景：主界面模板里挂着十几个弹窗视图（设置、登录、更新、替换设备、操作日志…），
/// 它们平时全都关着，但开屏时仍要跟着整棵树被实例化、挂上视觉树 —— 这是首帧前最大的一笔冤枉钱。
/// 这里把它们包成「开关一响才建」，开屏只付当前真正要看的那几块。
///
/// 用法：
/// <code>
/// &lt;ctl:DeferredView When="{Binding IsSettingsOpen}" Grid.Row="0" Grid.RowSpan="2"&gt;
///   &lt;ctl:DeferredView.ContentTemplate&gt;
///     &lt;DataTemplate&gt;&lt;views:SettingsDialogView /&gt;&lt;/DataTemplate&gt;
///   &lt;/ctl:DeferredView.ContentTemplate&gt;
/// &lt;/ctl:DeferredView&gt;
/// </code>
///
/// 注意：
/// - <see cref="When"/> 要绑这个弹窗「主入口」的那个开关；弹窗内部的 DialogPopup 仍自己绑 IsOpen，
///   所以这里没有第二条显隐逻辑，只负责「建不建」。
/// - 建好之后就常驻，关掉再打开不再重建（重建会让弹窗里的滚动位置、选择状态丢失）。
/// - Content 设成 DataContext（而不是控件本身）：Avalonia 的 ContentPresenter 看到 Control 类型的
///   Content 会直接把那个控件摆上来、根本不过 DataTemplate，模板里的视图就永远建不出来。
/// </summary>
public class DeferredView : ContentControl
{
    public static readonly StyledProperty<bool> WhenProperty =
        AvaloniaProperty.Register<DeferredView, bool>(nameof(When));

    private bool _built;

    static DeferredView()
    {
        WhenProperty.Changed.AddClassHandler<DeferredView>((host, change) =>
        {
            if (change.GetNewValue<bool>()) host.Build();
        });
    }

    /// <summary>开关：第一次为 true 时实例化内容。</summary>
    public bool When
    {
        get => GetValue(WhenProperty);
        set => SetValue(WhenProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // 绑定可能在 DataContext 就位之前就求过值（例如启动即打开登录弹窗）：这里补一次
        if (When) Build();
    }

    private void Build()
    {
        if (_built) return;
        if (DataContext is not { } context) return;
        _built = true;

        // 把模板直接实例化成控件并作为控制树常驻：它会被可拖动弹窗整棵搬进独立玻璃窗，
        // 若仍由 ContentPresenter 按模板生成，换窗时会重新实例化一份视图，搬窗的那份状态和绑定就全断了。
        if (ContentTemplate is { } template && template.Build(context) is { } view)
        {
            ContentTemplate = null;
            Content = view;
            return;
        }

        Content = context;
    }
}
