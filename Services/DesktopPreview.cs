// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>
/// 桌面组件的「置顶预览」开关：只有显式设了 <c>MIHOMEHUB_DESKTOP_PREVIEW=1</c> 才把组件改成置顶普通窗口，
/// 用来在别的软件之上肉眼核对卡片排版 / 圆角 / 磨砂。
/// <para>
/// 日志开关 <c>MIHOMEHUB_DESKTOP_DEBUG</c> 只写盘、绝不动层级：以前两者共用一个变量，
/// 只要为排查桌面层打开日志，所有组件就会浮到主窗口与其它软件之上 —— 桌面组件必须是桌面级，
/// 永远压在任何普通窗口之下。
/// </para>
/// </summary>
internal static class DesktopPreview
{
    public static readonly bool OnTop =
        Environment.GetEnvironmentVariable("MIHOMEHUB_DESKTOP_PREVIEW") == "1";
}
