// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services.CameraMedia;

/// <summary>云台当前角度（设备 0x113 回传的 angle / elevation）。</summary>
public readonly record struct CameraPtzPosition(double Angle, double Elevation);