// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraQualityTests
{
    private static readonly CameraQualitySample TwoK = new("3", 2304, 1296);

    private static bool Frame(CameraQualitySession session, int width, int height, long now = 0,
        bool timeout = false, Func<string, bool>? apply = null) =>
        session.Observe(session.Revision, width, height, now, timeout, apply ?? (_ => true));

    [Theory]
    [InlineData("chuangmi.camera.046c04")]
    [InlineData("chuangmi.camera.72ac1")]
    public void KnownHdCamerasStartAtThreeDespiteTheOldProfile(string model)
    {
        var session = new CameraQualitySession(model, ["1","0"], false, default, default);
        Assert.Equal("3", session.Current);
        Assert.False(Frame(session, 2304, 1296));
        Assert.True(session.Settled);
        Assert.Equal(TwoK, session.Best);
        Assert.Equal(0, session.RetryAt);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("4")]
    [InlineData("5")]
    public void HistoricalHdIsAStartingPointAndNeverCountsAsThisSessionsFrame(string tier)
    {
        var previous = TwoK with { Tier = tier };
        using var json = JsonDocument.Parse(previous.Write().ToJsonString());
        var stored = CameraQualitySample.Read(json.RootElement);
        var session = new CameraQualitySession("example.camera.old", ["1","0"], false, stored, default);
        Assert.Equal(tier, session.Current);
        Assert.False(session.Settled);
        Assert.Equal(0, session.Best.Area);
        Assert.True(Frame(session, 864, 480));
        Assert.Equal(new CameraQualitySample(tier, 864, 480), session.Best);
        Assert.NotEqual(tier, session.Current);
        Assert.Equal(previous, stored);
    }

    [Theory]
    [InlineData("""{"q":"3","w":864,"h":480,"decided":true}""")]
    [InlineData("""{"q":"3","w":2304,"h":1296,"decided":false}""")]
    [InlineData("""{"q":"8","w":2304,"h":1296,"decided":true}""")]
    [InlineData("""{"q":"3&audio=0","w":2304,"h":1296,"decided":true}""")]
    [InlineData("""{"q":3,"w":2304,"h":1296,"decided":true}""")]
    [InlineData("""{"q":"1","w":-2304,"h":-1296,"decided":true}""")]
    public void LowOrInvalidCacheCannotOverrideTheProfile(string text)
    {
        using var json = JsonDocument.Parse(text);
        Assert.Equal(default, CameraQualitySample.Read(json.RootElement));
    }

    [Fact]
    public void ModelHintDoesNotSpreadUnconfirmedLegacyTiers()
    {
        var session = new CameraQualitySession("old", ["1","0"], false, default, TwoK with { Tier = "5" });
        Assert.Equal("1", session.Current);
        Assert.True(Frame(session, 864, 480));
        Assert.Equal("2", session.Current);
        Assert.False(Frame(session, 2304, 1296));
        Assert.Equal("2", session.Best.Tier);
    }

    [Fact]
    public void MissingHdTierIsTriedBeforeFlowAndAuto()
    {
        var session = new CameraQualitySession("example", ["3","1","0"], false, default, default);
        Assert.True(Frame(session, 1280, 720));
        Assert.Equal("2", session.Current);
        Assert.False(Frame(session, 2560, 1440));
        Assert.True(session.Settled);
        Assert.Equal("2", session.Best.Tier);
    }

    [Fact]
    public void Old720pFluentRecordCannotConsumeEveryHdRetry()
    {
        var previous = new CameraQualitySample("1", 1280, 720);
        var session = new CameraQualitySession("chuangmi.camera.72ac1", ["1", "0"], false, previous, previous);
        for (var i = 0; i < 5 && !session.Settled; i++) Frame(session, 864, 480);
        Assert.True(session.Settled);
        Assert.Equal(8_000, session.RetryAt);
        Assert.True(Frame(session, 864, 480, 8_000));
        Assert.Equal("3", session.Current);
        Assert.False(Frame(session, 2304, 1296, 8_100));
        Assert.Equal(TwoK, session.Best);
        Assert.Equal(0, session.RetryAt);
    }

    [Fact]
    public void LowerHdAfterHistoricalTwoKDoesNotStopRecovery()
    {
        var session = new CameraQualitySession("example", null, false, TwoK, default);
        Assert.True(Frame(session, 1920, 1080));
        Assert.True(Frame(session, 1280, 720));
        Assert.True(session.Settled);
        Assert.Equal("3", session.Current);
        Assert.Equal(8_000, session.RetryAt);
        Assert.True(Frame(session, 1920, 1080, 8_000));
        Assert.False(Frame(session, 2304, 1296, 8_500));
        Assert.Equal(TwoK, session.Best);
    }

    [Fact]
    public void UnplayableTrialRestoresLastWorkingPictureWithoutLooping()
    {
        var session = new CameraQualitySession("example", ["1","0"], false, default, default);
        Assert.True(Frame(session, 864, 480));
        Assert.Equal("2", session.Current);
        Assert.True(Frame(session, 0, 0, 1_000, timeout: true));
        Assert.Equal("1", session.Current);
        Assert.False(Frame(session, 864, 480, 1_200));
        Assert.Equal(9_000, session.RetryAt);
        Assert.True(Frame(session, 864, 480, 9_000));
        Assert.Equal("2", session.Current);
    }

    [Fact]
    public void ThreeDelayedAttemptsAreMeasuredAndThenStop()
    {
        var session = new CameraQualitySession("example", null, false, TwoK, default);
        Assert.False(Frame(session, 864, 480, 0, timeout: true));
        long now = 0;
        foreach (var delay in new[] { 8_000, 30_000, 120_000 })
        {
            now += delay;
            Assert.Equal(now, session.RetryAt);
            Assert.False(Frame(session, 864, 480, now - 1));
            Assert.True(Frame(session, 864, 480, now));
            Assert.Equal("3", session.Current);
            Assert.False(session.Settled);
            Assert.False(Frame(session, 864, 480, now));
            Assert.True(session.Settled);
        }
        Assert.Equal(0, session.RetryAt);
        Assert.False(Frame(session, 864, 480, 900_000));
        Assert.Equal(3, session.Revision);
    }

    [Fact]
    public void ARecoveredStreamStopsRetryingAndKeepsItsRealDimensions()
    {
        var session = new CameraQualitySession("example", null, false, TwoK, default);
        Assert.False(Frame(session, 864, 480, timeout: true));
        Assert.True(Frame(session, 864, 480, 8_000));
        Assert.False(Frame(session, 2304, 1296, 8_500));
        Assert.Equal(TwoK, session.Best);
        Assert.Equal(0, session.RetryAt);
        Assert.False(Frame(session, 2304, 1296, 900_000));
    }

    [Fact]
    public void APreviouslySharpPictureCanDropDuringPlaybackAndRecoverByItself()
    {
        var session = new CameraQualitySession("example", null, false, default, default);
        Assert.False(Frame(session, 2304, 1296));
        Assert.False(Frame(session, 2304, 1292, 1_000));
        Assert.Equal(0, session.RetryAt);
        Assert.False(Frame(session, 864, 480, 5_000));
        Assert.Equal(13_000, session.RetryAt);
        Assert.False(Frame(session, 2304, 1296, 6_000));
        Assert.Equal(0, session.RetryAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SwitchingBackToTheBestMeasuredTierActuallyReopensIt(bool timeout)
    {
        var session = new CameraQualitySession("example", null, false, default, default);
        var applied = new List<string>();
        bool Register(string tier) { applied.Add(tier); return true; }
        Assert.True(Frame(session, 1280, 720, apply: Register));
        Assert.True(Frame(session, 864, 480, timeout: timeout, apply: Register));
        Assert.Equal(new[] { "2", "3" }, applied);
        Assert.True(session.Settled);
        Assert.Equal("3", session.Current);
        Assert.False(Frame(session, 1280, 720, apply: Register));
        Assert.Equal(2, applied.Count);
    }

    [Fact]
    public void FailedRegistrationDoesNotReopenOrCreditTheNewTier()
    {
        var session = new CameraQualitySession("example", null, false, default, default);
        Assert.False(Frame(session, 864, 480, apply: _ => false));
        Assert.Equal("3", session.Current);
        Assert.Equal("3", session.Best.Tier);
        Assert.Equal(0, session.Revision);
        Assert.False(Frame(session, 864, 480, 8_000, apply: _ => false));
        Assert.Equal(38_000, session.RetryAt);
    }

    [Fact]
    public void ConcurrentWindowFollowsNewTierWithoutReportingItsOldFrame()
    {
        var session = new CameraQualitySession("example", null, false, default, default);
        var old = session.Revision;
        Assert.True(Frame(session, 864, 480));
        Assert.True(session.Observe(old, 2304, 1296, 100, false, _ => throw new InvalidOperationException()));
        Assert.Equal(864, session.Best.Width);
        Assert.Equal("2", session.Current);
        Assert.False(Frame(session, 2304, 1296));
        Assert.Equal("2", session.Best.Tier);
    }

    [Fact]
    public void BatteryCamerasKeepTheirOwnProfileAndNeverSchedulePeriodicReconnects()
    {
        var session = new CameraQualitySession("lock", ["1","0"], true, default, default);
        Assert.Equal("1", session.Current);
        Assert.True(Frame(session, 864, 480));
        Assert.Equal("0", session.Current);
        Assert.True(Frame(session, 640, 360));
        Assert.Equal("1", session.Current);
        Assert.False(Frame(session, 864, 480, 900_000));
        Assert.Equal(0, session.RetryAt);
    }

    [Theory]
    [InlineData("xiaomi://host?did=a&quick_lan=1&subtype=1", "xiaomi://host?did=a&quick_lan=1&subtype=3")]
    [InlineData("xiaomi://host?did=a&p2p=relay&subtype=1&channel=2&audio=0", "xiaomi://host?did=a&p2p=relay&subtype=3&channel=2&audio=0")]
    [InlineData("xiaomi://host?did=a&playback=123", null)]
    public void ChangingQualityKeepsTheRouteLensAndAudio(string source, string? expected)
        => Assert.Equal(expected, CameraGo2Rtc.WithQuality(source, "3"));
}
