// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraRecoveryTests
{
    private static readonly CameraStreamFailure Timeout =
        CameraStreamFailure.Classify(500, "streams: read udp [::]:64263: i/o timeout");

    [Fact]
    public void LanTimeoutAllowsRemoteThenRelayWithoutRepeatingFailedRoutes()
    {
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.QuickLan);
        Assert.True(history.ShouldTryCloud(Timeout));
        Assert.False(history.ShouldTryRelay(Timeout));
        history.Record(CameraLiveRoute.Race);
        Assert.True(history.ShouldTryRelay(Timeout));
        Assert.False(history.ShouldTryCloud(Timeout));
        history.Record(CameraLiveRoute.Relay);
        Assert.False(history.ShouldTryRelay(Timeout));
        Assert.False(history.ShouldTryCloud(Timeout));
        Assert.True(history.ShouldCheckAddress(true, Timeout));
        Assert.False(history.ShouldCheckAddress(false, Timeout));
        Assert.Null(CameraLiveRouting.RecoveryAddress("192.168.1.2", "192.168.1.2", !history.TriedLan));
        var diagnosis = CameraNetDiagnostics.DescribeRoute(history, Timeout.Fault, true, false, "log");
        Assert.Equal("局域网和远程连接都未成功", diagnosis?.Title);
        Assert.DoesNotContain("IP", diagnosis!.Value.Text);
        Assert.DoesNotContain("ARP", diagnosis.Value.Text);
    }

    [Fact]
    public void StartingFromCachedRemoteStillAllowsOneLocalAttempt()
    {
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.Race);
        Assert.True(history.ShouldTryRelay(Timeout));
        history.Record(CameraLiveRoute.Relay);
        Assert.True(history.ShouldCheckAddress(true, Timeout));
        Assert.Equal("192.168.1.2", CameraLiveRouting.RecoveryAddress("192.168.1.2", null, !history.TriedLan));
        Assert.Equal("远程连接未成功", CameraNetDiagnostics.DescribeRoute(history, Timeout.Fault, false, false, "")?.Title);
        history.Record(CameraLiveRoute.QuickLan);
        Assert.False(history.ShouldTryCloud(Timeout));
        Assert.False(history.ShouldTryRelay(Timeout));
    }

    [Fact]
    public void CachedRelayCanFallBackToPunchWhenNoNodesAreAvailable()
    {
        var failure = CameraStreamFailure.Classify(500, "streams: cs2: relay: no candidates");
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.Relay);
        Assert.True(history.ShouldTryCloud(failure));
        Assert.False(history.ShouldTryRelay(failure));
        history.Record(CameraLiveRoute.Punch);
        Assert.False(history.ShouldTryRelay(Timeout));
    }

    [Fact]
    public void LanOnlyPermitsFreshAddressButNeverRemote()
    {
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.Lan);
        Assert.False(history.ShouldTryCloud(Timeout));
        Assert.False(history.ShouldTryRelay(Timeout));
        Assert.False(history.ShouldChangeAfterMissingFrame(CameraLiveRoute.Lan, true));
        Assert.True(history.ShouldCheckAddress(true, Timeout));
        Assert.Equal("192.168.1.9", CameraLiveRouting.RecoveryAddress("192.168.1.2", "192.168.1.9", false));
        Assert.Null(CameraLiveRouting.RecoveryAddress("192.168.1.2", null, false));
        var diagnosis = CameraNetDiagnostics.DescribeRoute(history, Timeout.Fault, true, true, "");
        Assert.True(diagnosis?.CanOpenCameraSettings);
        Assert.DoesNotContain("远程", diagnosis!.Value.Title);
    }

    [Theory]
    [InlineData("&quick_lan=1", "&p2p=cloud&p2p_race=1")]
    [InlineData("&p2p=cloud&p2p_race=1", "&quick_lan=1")]
    [InlineData("&p2p=relay", "&quick_lan=1")]
    public void MissingFirstFrameSwitchesOnlyOnceAndOnlyForUnchangedSource(string from, string to)
    {
        var first = CameraLiveRouting.FromSource("xiaomi://example?did=test&channel=2" + from);
        var next = CameraLiveRouting.FromSource("xiaomi://example?did=test&channel=2" + to);
        var missed = new CameraOpenHistory();
        missed.Record(first);
        Assert.True(missed.ShouldChangeAfterMissingFrame(first, true));
        Assert.False(missed.ShouldChangeAfterMissingFrame(first, false));
        Assert.False(missed.ShouldChangeAfterMissingFrame(next, true));
        var second = new CameraOpenHistory();
        second.Record(next);
        missed.Include(second);
        Assert.False(missed.ShouldChangeAfterMissingFrame(next, true));
    }

    [Fact]
    public void LockCanWakeBeforeSpecsArriveButOrdinaryCameraDoesNot()
    {
        var door = new MijiaDevice { Model = "loock.lock.t3pul" };
        Assert.True(door.IsCamera);
        Assert.True(door.IsBatteryCamera);
        Assert.False(new MijiaDevice { Model = "xiaomi.camera.083ac1" }.IsBatteryCamera);
        Assert.False(new MijiaDevice { Model = "example.lock.plain" }.IsBatteryCamera);
    }

    [Theory]
    [InlineData("p2p-stream", "start-p2p-stream")]
    [InlineData("urn:miot-spec-v2:service:p2p-stream:0000:example:1", "start-p2p-stream")]
    [InlineData("urn:miot-spec-v2:service:p2p-stream:0000:example:1", "urn:miot-spec-v2:action:start-p2p-stream:0001:example:1")]
    public void WakeSelectsOnlyTheStartActionOfTheP2PService(string service, string action)
    {
        var spec = JsonSerializer.SerializeToElement(new
        {
            services = new[]
            {
                new { iid = 1, type = "lock", actions = new[] { new { iid = 1, type = action } } },
                new { iid = 2, type = service, actions = new[] { new { iid = 1, type = "stop-p2p-stream" } } },
                new { iid = 5, type = service, actions = new[]
                {
                    new { iid = 1, type = "urn:miot-spec-v2:action:start-p2p-stream-extra:0000:example:1" },
                    new { iid = 3, type = action }
                } }
            }
        });
        Assert.Equal((5, 3), CameraWake.FindStartAction(spec));
    }

    [Fact]
    public void GenericRpcRejectionIsNotProofOfExpiredCredentials()
    {
        var failure = CameraStreamFailure.Classify(500, "streams: xiaomi: rpc response code error");
        Assert.True(failure.CanRetryBatteryRpc);
        Assert.False(failure.Retryable);
        Assert.False(failure.CanSwitchFromLan);
        Assert.False(failure.CanTryRelay);
        var diagnosis = CameraNetDiagnostics.Describe(null, failure, true);
        Assert.Contains("CAM-19", diagnosis.Log);
        Assert.Contains("唤醒", diagnosis.Text);
        Assert.DoesNotContain("登录", diagnosis.Text);
    }

    [Theory]
    [InlineData(401, "rpc response code error")]
    [InlineData(403, "streams: read udp [::]:64263: i/o timeout")]
    [InlineData(500, "rpc response code error: invalid token")]
    [InlineData(500, "rpc response code error: permission denied")]
    public void ExplicitAuthFailureSuppressesWakeAndNetworkRetries(int status, string raw)
    {
        var failure = CameraStreamFailure.Classify(status, raw);
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.QuickLan);
        Assert.False(history.ShouldTryCloud(failure));
        Assert.False(history.ShouldCheckAddress(true, failure));
        Assert.False(failure.CanRetryBatteryRpc);
        Assert.Contains("CAM-01", CameraNetDiagnostics.Describe(null, failure, true).Log);
    }
}
