// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MiHomeHub.ViewModels;

/// <summary>强确认弹窗里的一条后果说明。</summary>
public sealed record ConfirmDeletePoint(string Text);

/// <summary>视图模型发起强确认删除：宿主窗口弹窗，用户勾选并点了确认再执行 <see cref="Execute"/>。</summary>
public sealed record ConfirmDeleteRequest(ConfirmDeleteVm Confirm, Func<Task> Execute);

/// <summary>
/// 删除重要内容前的强确认弹窗：写明删的是哪一项、删掉会发生什么，
/// 必须勾选「我已知晓」后确认按钮才能点，不再用「再点一次」的小确认。
/// </summary>
public sealed partial class ConfirmDeleteVm : ObservableObject
{
    public ConfirmDeleteVm(string title, string targetName, string targetKind,
        IReadOnlyList<string> consequences,
        string acknowledgeText = "我已知晓，删除后无法恢复",
        string confirmText = "确认删除")
    {
        Title = title;
        TargetName = targetName;
        TargetKind = targetKind;
        Consequences = consequences.Select(c => new ConfirmDeletePoint(c)).ToList();
        AcknowledgeText = acknowledgeText;
        ConfirmText = confirmText;
    }

    /// <summary>勾选框文案：可恢复的删除传自己的说明，不复用「删除后无法恢复」。</summary>
    public string AcknowledgeText { get; }

    /// <summary>确认按钮文案：可恢复的移除用「确认移除」。</summary>
    public string ConfirmText { get; }

    /// <summary>弹窗标题，如「删除场景」。</summary>
    public string Title { get; }

    /// <summary>被删对象的名称，正文里加粗展示。</summary>
    public string TargetName { get; }

    /// <summary>对象类型等补充说明，如「自动化 · 3 项」，为空时整行不占位。</summary>
    public string TargetKind { get; }

    public bool HasTargetKind => !string.IsNullOrEmpty(TargetKind);

    /// <summary>会发生的后果，一条一行。</summary>
    public IReadOnlyList<ConfirmDeletePoint> Consequences { get; }

    /// <summary>勾选「我已知晓」后才允许点确认删除。</summary>
    [ObservableProperty] private bool _acknowledged;

    /// <summary>用户已确认：宿主监听后执行真正的删除。</summary>
    public event Action? Confirmed;

    /// <summary>取消 / 关闭弹窗。</summary>
    public event Action? CancelRequested;

    [RelayCommand]
    private void Confirm()
    {
        if (!Acknowledged) return;
        Confirmed?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CancelRequested?.Invoke();
}