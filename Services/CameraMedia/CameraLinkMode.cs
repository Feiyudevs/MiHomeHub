// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像头下一次开流时走的链路。只影响新开的画面，已经在播的那一路不中途切换。
/// </summary>
public enum CameraLinkMode
{
    /// <summary>同网段直连，远端按观看方式走云端（打洞与中继并发）。</summary>
    Auto = 0,

    /// <summary>只走局域网直连，不在同一网段就明确失败，不偷偷绕云端。</summary>
    Lan = 1,

    /// <summary>只走云端打洞，失败也不自动改中继。</summary>
    Punch = 2,

    /// <summary>只走云端中继，不参与打洞。</summary>
    Relay = 3,
}
