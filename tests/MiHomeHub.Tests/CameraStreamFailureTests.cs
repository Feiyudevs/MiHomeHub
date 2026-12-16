// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraStreamFailureTests
{
    [Theory]
    [InlineData("streams: read udp [::]:12345: i/o timeout", CameraStreamFailureKind.Transient, false)]
    [InlineData("streams: cs2: punch timeout", CameraStreamFailureKind.Transient, false)]
    [InlineData("streams: cs2: pop buffer is full", CameraStreamFailureKind.Transient, false)]
    [InlineData("streams: xiaomi: probe: no audio", CameraStreamFailureKind.AudioProbe, false)]
    [InlineData("streams: xiaomi: probe: no video", CameraStreamFailureKind.FirstFrame, true)]
    [InlineData("streams: xiaomi: probe: cs2: read udp [::]:12345: i/o timeout", CameraStreamFailureKind.FirstFrame, true)]
    [InlineData("stream not found", CameraStreamFailureKind.StreamMissing, false)]
    [InlineData("unknown model", CameraStreamFailureKind.Unsupported, false)]
    public void OnlyMissingVideoTriggersQualityFallback(string body, CameraStreamFailureKind kind, bool tryQuality)
    {
        var failure = CameraStreamFailure.Classify(500, body);
        Assert.Equal(kind, failure.Kind);
        Assert.Equal(tryQuality, failure.CanTryAnotherQuality);
        Assert.Equal(body, failure.Raw);
    }

    [Fact]
    public void LocalizedHttpTimeoutRemainsRetryable()
    {
        var timeout = new TaskCanceledException("超时", new IOException("已中止 I/O 操作。"));
        Assert.True(CameraStreamFailure.FromException(timeout).Retryable);
        var source = CameraStreamFailure.FromException(new HttpRequestException(
            HttpRequestError.ConnectionError, "连接已断开"));
        Assert.True(source.Retryable);
        Assert.False(source.CanSwitchFromLan);
        Assert.False(source.CanTryRelay);
    }

    [Theory]
    [InlineData("streams: dial tcp 192.168.1.12:32108: connectex: 由于目标计算机积极拒绝，无法连接。", CameraStreamFaultKind.NoPort)]
    [InlineData("streams: dial tcp 192.168.1.12:32108: connect: connection refused", CameraStreamFaultKind.NoPort)]
    [InlineData("streams: write udp 10.0.0.2:49333->10.0.0.8:32108: sendto: network is unreachable", CameraStreamFaultKind.NoPort)]
    [InlineData("streams: write udp: sendto: no route to host", CameraStreamFaultKind.NoPort)]
    [InlineData("streams: read udp [::]:54321: i/o timeout", CameraStreamFaultKind.NoReply)]
    [InlineData("streams: cs2: closed by camera", CameraStreamFaultKind.SessionTaken)]
    [InlineData("streams: cs2: can't send command 256", CameraStreamFaultKind.ControlSilent)]
    [InlineData("streams: xiaomi: probe: no video", CameraStreamFaultKind.NoMedia)]
    public void CameraTransportFailuresCanSwitchRoutes(string body, CameraStreamFaultKind fault)
    {
        var failure = CameraStreamFailure.Classify(500, body);
        Assert.Equal(fault, CameraStreamFailure.GuessFault(body));
        Assert.True(failure.CanSwitchFromLan);
        Assert.True(failure.CanTryRelay);
    }

    [Theory]
    [InlineData("cs2: relay: no hello ack")]
    [InlineData("cs2: relay: no session port")]
    [InlineData("cs2: relay: camera did not join")]
    public void RelayHandshakeFailuresAreRemoteAndTransient(string body)
    {
        var failure = CameraStreamFailure.Classify(500, body);
        Assert.Equal(CameraStreamFaultKind.Remote, CameraStreamFailure.GuessFault(body));
        Assert.True(failure.Retryable);
        Assert.False(failure.CanSwitchFromLan);
        Assert.False(failure.CanTryAnotherQuality);
    }

    [Theory]
    [InlineData("streams: xiaomi: unsupported scheme", true)]
    [InlineData("streams: xiaomi: probe: no audio", false)]
    [InlineData("streams: xiaomi: nil request", false)]
    [InlineData("streams: xiaomi: unknown error", false)]
    [InlineData("streams: tutk: read udp: i/o timeout", true)]
    [InlineData("streams: miss: auth: request timeout", false)]
    [InlineData("streams: miss: 401 Unauthorized", false)]
    [InlineData("streams: cs2: relay: no candidates", false)]
    [InlineData("streams: cs2: bad p2p_id", false)]
    [InlineData("streams: cs2: cloud: no servers answered (camera offline or udp blocked)", false)]
    public void UnavailableRoutesOrNonMediaFaultsDoNotTriggerSwitches(string body, bool retryable)
    {
        var failure = CameraStreamFailure.Classify(500, body);
        Assert.Equal(retryable, failure.Retryable);
        Assert.False(failure.CanSwitchFromLan);
        Assert.False(failure.CanTryRelay);
    }

    [Theory]
    [InlineData("Post https://api.io.mi.com/app/v2/device/miss_get_vendor: dial tcp: connectex: actively refused")]
    [InlineData("Get https://account.xiaomi.com/pass/serviceLogin: no route to host")]
    [InlineData("post https://de.api.io.mi.com/app/device/devicepass: i/o timeout")]
    public void CloudRequestFailureDoesNotChangeTheCameraRoute(string body)
    {
        var failure = CameraStreamFailure.Classify(500, body);
        Assert.Equal(CameraStreamFaultKind.CloudBlocked, CameraStreamFailure.GuessFault(body));
        Assert.True(failure.Retryable);
        Assert.False(failure.CanSwitchFromLan);
        Assert.False(failure.CanTryRelay);
    }

    [Fact]
    public void LongResponsesUseTheFullTextButBoundTheUiDetail()
    {
        var prefix = "streams: " + new string('a', 138);
        var refused = CameraStreamFailure.Classify(500, prefix + ": connection refused");
        Assert.True(refused.CanSwitchFromLan);
        var unknown = CameraStreamFailure.Classify(500, prefix + ": unknown error");
        Assert.DoesNotContain("unknown error", unknown.Text);
        Assert.EndsWith("unknown error", unknown.Raw);
    }

    [Fact]
    public void PunchFailureOnlyTriesRelayWhenThereAreCandidates()
    {
        var timeout = CameraStreamFailure.Classify(500, "streams: cs2: cloud: punch timeout");
        Assert.False(timeout.CanSwitchFromLan);
        Assert.True(timeout.CanTryRelay);
        var combined = CameraStreamFailure.Classify(500, timeout.Raw + "; cs2: relay: no candidates");
        Assert.False(combined.CanTryRelay);
    }

    [Fact]
    public void SamplesWithoutFramesCannotExtendFirstFrameDeadline()
    {
        var pending = new LiveFrameDeadline(0, 45_000);
        pending.Sample(10_000);
        pending.Sample(21_000);
        Assert.False(pending.HasFrame);
        Assert.Equal(1_000, pending.Remaining(21_000));
        Assert.Equal(0, pending.Remaining(22_000));

        var shorter = new LiveFrameDeadline(0, 9_000);
        shorter.Sample(8_000);
        Assert.Equal(0, shorter.Remaining(9_000));
    }

    [Fact]
    public void DecoderRestartsOncePerStallAndOnlyGoodFramesRenewTheDeadline()
    {
        var live = new LiveFrameDeadline(0, 30_000);
        live.Decoded(1_000);
        Assert.False(live.TryResetAtKeyframe(6_000));
        live.Sample(7_000);
        Assert.False(live.TryResetAtKeyframe(11_999));
        Assert.True(live.TryResetAtKeyframe(12_000));
        live.Sample(17_000);
        Assert.False(live.TryResetAtKeyframe(20_000));
        Assert.Equal(1_000, live.Remaining(20_000));
        live.Decoded(20_000);
        Assert.True(live.HasFrame);
        Assert.False(live.HasPendingSamples);
        live.Sample(21_000);
        Assert.True(live.TryResetAtKeyframe(26_000));
        Assert.Equal(0, live.Remaining(40_000));
    }
}
