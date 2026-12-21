// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;

namespace MiHomeHub.Models;

/// <summary>
/// 设备自带的独立照明开关（如净烟机的 light 服务）：它只是整台设备上的一盏灯，
/// 不是整机电源，也不该把整台设备标成灯具。
/// </summary>
public sealed partial class AuxLightState : ObservableObject
{
    public int Siid { get; init; }
    public int Piid { get; init; }

    public string Label { get; init; } = "照明";

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isBusy;
}