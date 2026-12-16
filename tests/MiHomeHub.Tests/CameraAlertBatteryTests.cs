// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraAlertBatteryTests
{
    [Theory]
    [InlineData(0, true, 15)]
    [InlineData(0, false, 0)]
    [InlineData(5, true, 5)]
    [InlineData(30, true, 30)]
    [InlineData(300, true, 300)]
    [InlineData(10, false, 10)]
    public void BatteryCameraOnlyGetsFallbackWhenDismissIsResident(int configured, bool battery, int expected) =>
        Assert.Equal(expected, AppSettingsStore.ResolveCameraAlertDismissSeconds(configured, battery));

    [Fact]
    public void BinaryBatteryStateIsNotMistakenForBatteryCamera()
    {
        var spec = new DeviceSpec();
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 2, Piid = 1, Name = "battery-level", Desc = "", ServiceName = "camera",
            ServiceDesc = "", Format = "uint8", Readable = true, HasRange = true, Min = 0, Max = 1
        });

        Assert.False(spec.HasBattery);
    }

    [Fact]
    public void PercentBatteryLevelCountsAsBattery()
    {
        var spec = new DeviceSpec();
        spec.Properties.Add(new SpecPropertyDef
        {
            Siid = 2, Piid = 1, Name = "battery-level", Desc = "", ServiceName = "camera",
            ServiceDesc = "", Format = "uint8", Readable = true, HasRange = true, Min = 0, Max = 100
        });

        Assert.True(spec.HasBattery);
    }
}
