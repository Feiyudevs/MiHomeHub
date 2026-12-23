// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.FloorPlan;

namespace MiHomeHub.Services.FloorPlanAi;

/// <summary>
/// 户型编辑器提供给 AI 小爱管家的操作接口：管家的「3D Home」页通过它读写编辑器里的当前方案，
/// 相当于两个窗口之间的一条桥。两个窗口都在同一个 UI 线程上，调用方在 UI 线程执行。
/// </summary>
public interface IFloorPlanAiHost
{
    /// <summary>编辑器里正在编辑的方案（没有打开编辑器时为 null）。</summary>
    FloorPlanDocument? CurrentDocument { get; }

    /// <summary>把 AI 改好的草稿写回当前方案，返回给用户看的摘要。</summary>
    string ApplyDraft(FloorPlanDraft draft);

    /// <summary>
    /// 开始识别生成前：在编辑器里新建一套空白方案（落盘、进方案列表）并切过去，返回新方案文件路径。
    /// 每次让 AI 识别户型图都从一套新方案开始，不动用户原来的方案。
    /// </summary>
    string BeginGeneratedPlan();

    /// <summary>把生成结果写进刚新建的那套方案（按 AI 起的名重命名、刷新列表），返回最终方案名；失败返回 null。</summary>
    string? CompleteGeneratedPlan(string planPath, FloorPlanDraft draft);

    /// <summary>生成失败 / 取消：删掉刚新建的空方案，切回原来的方案。</summary>
    void AbortGeneratedPlan(string planPath);
}

/// <summary>
/// 户型编辑器 ↔ AI 小爱管家 的窗口间通信：编辑器挂载时注册，离开时注销；
/// 小爱管家据此决定是否露出「3D Home」标签，并在该标签下发消息时直接操作编辑器里的方案。
/// </summary>
public static class FloorPlanAiBridge
{
    private static IFloorPlanAiHost? _host;

    /// <summary>当前已挂载的户型编辑器；没有打开编辑器时为 null。</summary>
    public static IFloorPlanAiHost? Host => _host;

    /// <summary>编辑器挂载 / 离开时触发，小爱管家据此刷新「3D Home」标签的可见性。</summary>
    public static event Action? HostChanged;

    public static void Attach(IFloorPlanAiHost host)
    {
        if (ReferenceEquals(_host, host)) return;
        _host = host;
        HostChanged?.Invoke();
    }

    public static void Detach(IFloorPlanAiHost host)
    {
        if (!ReferenceEquals(_host, host)) return;
        _host = null;
        HostChanged?.Invoke();
    }
}