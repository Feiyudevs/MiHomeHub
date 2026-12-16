// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraLensAudioTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FixedSecondStreamNeverWaitsForAudio(bool selectedSecond, bool startAudio)
    {
        var query = CameraGo2Rtc.LiveLensQuery(fixedSecond: true, selectedSecond, videoOnly: false, startAudio);
        Assert.Equal("&channel=2&audio=0", query);
    }

    [Theory]
    [InlineData(false, false, false, "")]
    [InlineData(true, false, false, "&channel=2")]
    [InlineData(false, true, false, "&audio=0")]
    [InlineData(false, false, true, "&startaudio=1")]
    [InlineData(true, false, true, "&channel=2&startaudio=1")]
    public void MainStreamKeepsDeviceAudioPolicyWhenSwitchingLenses(
        bool selectedSecond, bool videoOnly, bool startAudio, string expected)
    {
        var query = CameraGo2Rtc.LiveLensQuery(fixedSecond: false, selectedSecond, videoOnly, startAudio);
        Assert.Equal(expected, query);
    }
}
