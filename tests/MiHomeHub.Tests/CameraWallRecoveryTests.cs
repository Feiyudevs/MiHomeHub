// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.CameraMedia;
using MiHomeHub.ViewModels;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraWallRecoveryTests
{
    [Fact]
    public void ConcurrentRemoteFallbacksShareOneSlotAndDoNotReserveExtraSlots()
    {
        var gate = new CameraWallRemoteStarts();
        var delays = new int[6];
        Parallel.For(0, delays.Length, i => delays[i] = gate.TryStart(1_000));
        Assert.Single(delays, delay => delay == 0);
        Assert.Equal(5, delays.Count(delay => delay == 1_500));
        Assert.Equal(1, gate.TryStart(2_499));
        Assert.Equal(0, gate.TryStart(2_500));
        Assert.Equal(0, gate.TryStart(4_000));
    }

    [Fact]
    public void CancelledTileDoesNotDelayFollowingCameras()
    {
        var gate = new CameraWallRemoteStarts();
        var before = Environment.TickCount64;
        gate.Wait(new CancellationToken(canceled: true));
        Assert.Equal(0, gate.TryStart(before));
    }

    [Theory]
    [InlineData(true, false, false, false, false, true, true)]
    [InlineData(false, false, false, false, false, true, false)]
    [InlineData(true, true, false, false, false, true, false)]
    [InlineData(true, false, true, false, false, true, false)]
    [InlineData(true, false, false, true, false, true, false)]
    [InlineData(true, false, false, false, true, true, false)]
    [InlineData(true, false, false, false, false, false, false)]
    public void NetworkChangeOnlyRecoversFailedActiveTiles(bool online, bool streaming, bool stopped,
        bool queued, bool yielded, bool failed, bool expected)
        => Assert.Equal(expected, CameraWallTileVm.CanRecoverNetwork(online, streaming, stopped, queued, yielded, failed));

    [Theory]
    [InlineData("streams: read udp [::]:54321: i/o timeout", false, true, true)]
    [InlineData("streams: read udp [::]:54321: i/o timeout", true, true, false)]
    [InlineData("streams: cs2: punch timeout", true, true, false)]
    [InlineData("streams: xiaomi: rpc response code error", false, false, false)]
    [InlineData("streams: xiaomi: rpc response code error", true, false, false)]
    [InlineData("streams: xiaomi: 401 Unauthorized", false, false, false)]
    [InlineData("streams: xiaomi: unknown model", false, false, false)]
    public void TileRecoveryUsesActualRouteAndFailure(string raw, bool remote, bool recover, bool checkFirewall)
    {
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.QuickLan);
        if (remote) history.Record(CameraLiveRoute.Race);
        var diagnosis = new CameraNetDiagnostics.CameraDiagnosis("连接未成功", "", "", "", false)
            .WithConnectionInfo(history, CameraStreamFailure.Classify(500, raw));
        Assert.Equal(recover, diagnosis.TransportFailed);
        Assert.Equal(checkFirewall, diagnosis.LocalConnectionFailed);
    }
}
