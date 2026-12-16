// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Threading;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraReconnectTests
{
    [Fact]
    public void NewCameraAddressDuringHandshakeAllowsOneMoreRegistrationOnlyForTransportFailures()
    {
        var budget = new CameraRetryBudget();
        var timeout = CameraStreamFailure.Classify(500, "streams: read udp [::]:64263: i/o timeout");
        var rpc = CameraStreamFailure.Classify(500, "streams: xiaomi: rpc response code error");
        Assert.False(budget.TryRefreshInitialSource(rpc, endpointChanged: false, addressChanged: true));
        Assert.False(budget.TryRefreshInitialSource(timeout, endpointChanged: false, addressChanged: false));
        Assert.True(budget.TryRefreshInitialSource(timeout, endpointChanged: false, addressChanged: true));
        Assert.False(budget.TryRefreshInitialSource(timeout, endpointChanged: false, addressChanged: true));
    }

    [Fact]
    public void MissingRegistrationGetsOneRefreshWithoutStartingDisconnectRetries()
    {
        var budget = new CameraRetryBudget();
        var missing = CameraStreamFailure.Classify(404, "streams: stream not found");
        Assert.False(budget.NeedsRegistration);
        Assert.True(budget.TryRefreshInitialSource(missing, endpointChanged: false));
        Assert.True(budget.NeedsRegistration);
        Assert.Equal(0, budget.Attempts);
        Assert.False(budget.TryRefreshInitialSource(missing, endpointChanged: true));
        Assert.False(budget.TryNext(out _));
    }

    [Fact]
    public void LocalSourceRefusalRecoversAndFirstDecodedFrameRestoresNormalBackoff()
    {
        var budget = new CameraRetryBudget();
        var refused = CameraStreamFailure.FromException(new HttpRequestException(
            HttpRequestError.ConnectionError, "本机连接被拒绝"));
        Assert.True(budget.TryRefreshInitialSource(refused, endpointChanged: false));
        budget.OnFrame(1_000);
        Assert.False(budget.NeedsRegistration);
        Assert.True(budget.TryNext(out _));
        Assert.True(budget.NeedsRegistration);
        Assert.Equal(1, budget.Attempts);
        Assert.False(budget.TryRefreshInitialSource(refused, endpointChanged: true));
    }

    [Fact]
    public void InterruptedHttpRequestCanRefreshOnlyWhenTheSourceEndpointChanged()
    {
        var interrupted = CameraStreamFailure.FromException(new HttpRequestException(
            HttpRequestError.ResponseEnded, "本机 HTTP 响应提前结束"));
        var budget = new CameraRetryBudget();
        Assert.False(budget.TryRefreshInitialSource(interrupted, endpointChanged: false));
        Assert.True(budget.TryRefreshInitialSource(interrupted, endpointChanged: true));
        Assert.False(budget.TryRefreshInitialSource(interrupted, endpointChanged: true));
    }

    [Theory]
    [InlineData(500, "streams: xiaomi: rpc response code error")]
    [InlineData(500, "streams: read udp [::]:64263: i/o timeout")]
    [InlineData(500, "streams: dial tcp: connection refused")]
    [InlineData(500, "streams: xiaomi: probe: no video")]
    [InlineData(500, "streams: xiaomi: unknown model")]
    [InlineData(401, "streams: stream not found")]
    [InlineData(403, "streams: unsupported scheme")]
    public void CameraAndPermissionErrorsNeverRefreshEvenIfAnotherViewerChangedThePort(int status, string raw)
    {
        var budget = new CameraRetryBudget();
        var failure = CameraStreamFailure.Classify(status, raw);
        Assert.False(budget.TryRefreshInitialSource(failure, endpointChanged: true));
        Assert.False(budget.NeedsRegistration);
        Assert.Equal(0, budget.Attempts);
    }

    [Fact]
    public void ConsecutiveFailuresUseSixBoundedBackoffSteps()
    {
        var budget = new CameraRetryBudget();
        foreach (var step in new[] { 1_000, 2_000, 4_000, 8_000, 15_000, 15_000 })
        {
            Assert.True(budget.TryNext(out var delay));
            Assert.InRange(delay, step, step + step / 4);
        }
        Assert.False(budget.TryNext(out var exhausted));
        Assert.Equal(0, exhausted);
        Assert.Equal(6, budget.Attempts);
    }

    [Fact]
    public void OnlyContinuousFramesRestoreRetryBudget()
    {
        var budget = new CameraRetryBudget();
        Assert.True(budget.TryNext(out _));
        budget.OnFrame(0);
        budget.OnFrame(20_000); // 长时间无帧，不算持续播放。
        Assert.Equal(1, budget.Attempts);

        Assert.True(budget.TryNext(out _));
        for (var ms = 21_000; ms <= 30_000; ms += 1_000) budget.OnFrame(ms);
        Assert.Equal(2, budget.Attempts);
        budget.OnFrame(31_000);
        Assert.Equal(0, budget.Attempts);
        Assert.True(budget.TryNext(out var wait));
        Assert.InRange(wait, 1_000, 1_250);
    }

    [Fact]
    public void StopCanDisposeCancellationSourceBeforeWorkerEntersBackoff()
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        cts.Cancel();
        cts.Dispose();
        Assert.False(CameraReconnect.Wait(15_000, token));
    }
}
