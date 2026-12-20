// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MiHomeHub.Controls;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 小爱语音指令浮层：由标题栏胶囊唤出。
/// 浮层可见性由动画驱动（打开淡入轻落 / 关闭收起后隐藏），开合动画随本控件走。
/// </summary>
public partial class VoicePanelView : UserControl
{
    private bool _popupMode;

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>独立弹窗里点了右上角关闭，由宿主窗口收掉自己。</summary>
    public event EventHandler? CloseRequested;

    public VoicePanelView()
    {
        InitializeComponent();
        // 麦克风：轻点切换录制 / 停止；按住说话，松开结束
        _ = new MicPressGesture(
            MicButton,
            () => Vm?.IsVoiceListening == true,
            () => Vm?.StartVoiceDictationCommand.Execute(null),
            () => Vm?.StopVoiceDictationCommand.Execute(null));
    }

    /// <summary>
    /// 独立弹窗形态：窗口自己就是外壳，卡片常显、不再走标题栏浮层的开合动画。
    /// 由 <see cref="VoicePopupWindow"/> 在装载前设置。
    /// </summary>
    public bool PopupMode
    {
        get => _popupMode;
        set
        {
            _popupMode = value;
            if (!value) return;
            // 独立弹窗比标题栏浮层宽一档，输入框和音箱选择都能多显示一些；
            // 多出来的高度放进各行间隙，不在上下留大块空白
            VoicePanel.Width = 400;
            VoicePanel.Padding = new Thickness(18, 20);
            VoiceBody.Spacing = 28;
            VoiceInputBox.Height = 46;
            PopupCloseButton.IsVisible = true;
            PopupCloseSpacer.IsVisible = true;
            VoicePanel.IsVisible = true;
            VoicePanel.Opacity = 1;
            VoicePanel.Margin = new Thickness(0);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // 若初始就是打开状态则直接落位（无动画）
        if (Vm is { IsVoiceOpen: true })
        {
            VoicePanel.IsVisible = true;
            VoicePanel.Opacity = 1;
        }
    }

    private void OnVoiceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (Vm is { } vm) vm.IsVoiceOpen = false;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true; // 回车直接发送，不插入换行
        Vm?.SendVoiceCommand.Execute(null);
    }

    /// <summary>
    /// 左沿对齐唤出按钮：由 MainWindow 传入按钮左沿在浮层坐标系中的位置（已夹在窗口内）。
    /// </summary>
    public void AlignToButton(double left)
    {
        VoicePanel.Margin = new Thickness(left, 2, 0, 0);
    }

    /// <summary>卡片本体宽度（宿主 UserControl 是整窗宽，夹取必须用卡片宽）。</summary>
    public double CardWidth => VoicePanel.Bounds.Width > 0 ? VoicePanel.Bounds.Width : 344;

    /// <summary>
    /// 浮层开合：打开时淡入并从标题栏下方轻落，关闭时反向收起后再隐藏。
    /// 展开后顺手把光标放进输入框 —— 点一下胶囊就能直接打字。
    /// </summary>
    public void Animate(bool open)
    {
        OverlayReveal.Run(VoicePanel, open, () => Vm?.IsVoiceOpen == true);
        if (open) FocusInputSoon();
    }

    /// <summary>独立弹窗打开后把光标放进输入框。</summary>
    public void FocusInputOnOpen() => FocusInputSoon();

    /// <summary>
    /// 音箱下拉换成桌面组件那档玻璃菜单（<c>OptionPicker.Glass</c>：白透明悬停行 + 自己的抓屏磨砂弹层）。
    /// 给压在磨砂玻璃上的独立窗口用 —— 主界面那档深色下拉在这种底上会再浮出一块黑板。
    /// 只动本视图实例，主界面标题栏那块面板不受影响。
    /// </summary>
    public void UseGlassPicker()
    {
        SpeakerPicker.Glass = true;
        SpeakerPicker.TopmostPopup = true;
    }

    private void OnPopupCloseClick(object? sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 展开后聚焦输入框：布局那一拍控件可能还没落位，先按 Loaded 排一次，
    /// 再补一次短延时兜住首次展开（卡片刚由隐藏转为可见）时的那一下。
    /// </summary>
    private void FocusInputSoon()
    {
        Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Loaded);
        DispatcherTimer.RunOnce(FocusInput, TimeSpan.FromMilliseconds(180));
    }

    private void FocusInput()
    {
        // 独立窗口形态（快捷键弹窗、桌面媒体分区那枚）里面板常显，主界面浮层才是 IsVoiceOpen 驱动：
        // 只看 IsVoiceOpen 的话，这两种窗口打开后光标永远进不了输入框。
        if (Vm is null) return;
        if (!_popupMode && !Vm.IsVoiceOpen) return;
        if (!VoicePanel.IsVisible) return;
        if (VoiceInputBox.IsFocused) return;   // 已经在输入里，别抢光标、别动选区
        VoiceInputBox.Focus();
        VoiceInputBox.CaretIndex = VoiceInputBox.Text?.Length ?? 0;
    }
}
