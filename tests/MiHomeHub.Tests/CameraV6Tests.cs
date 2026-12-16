// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraV6Tests
{
    [Theory]
    [InlineData("chuangmi.camera.v6")]
    [InlineData("chuangmi.camera.v6\\")]
    [InlineData(" CHUANGMI.CAMERA.V6 ")]
    public void V6KeepsItsIdentityAndDoesNotCycleUnsupportedQualityCommands(string model)
    {
        var camera = new MijiaDevice { Model = model };
        Assert.True(camera.IsCamera);
        Assert.Equal("chuangmi.camera.v6", camera.CameraStreamModel);
        Assert.Equal(model, camera.Model);
        Assert.False(camera.SupportsQualityProbe);
    }

    [Theory]
    [InlineData("chuangmi.camera.v2")]
    [InlineData("chuangmi.camera.039a01")]
    [InlineData("chuangmi.camera.xiaobai")]
    [InlineData("chuangmi.camera.v60")]
    public void OtherChuangmiCamerasKeepTheirOwnPlaybackSettings(string model)
    {
        var camera = new MijiaDevice { Model = model };
        Assert.True(camera.SupportsQualityProbe);
        Assert.Equal(model, camera.CameraStreamModel);
    }

    [Fact]
    public void UnsupportedModelFromOldBinaryIsNotACodecError()
    {
        const string raw = "streams: xiaomi: unsupported model: chuangmi.camera.v6\\";
        var error = CameraStreamFailure.Classify(500, raw);
        var diagnosis = CameraNetDiagnostics.Describe(null, error);
        Assert.Equal(raw, error.Raw);
        Assert.Equal("阶段=CAM-14", diagnosis.Log);
        Assert.Contains("这款摄像机", diagnosis.Text);
        Assert.DoesNotContain("画面格式", diagnosis.Text);
        Assert.False(error.Retryable);
        Assert.Contains("画面格式", CameraStreamFailure.Classify(500, "unsupported codec").Text);
    }

    [Theory]
    [InlineData("requires LAN", true, false, "同一局域网")]
    [InlineData("connect: read udp: i/o timeout", true, true, "未连上")]
    [InlineData("start video: can't send command", false, false, "画面")]
    [InlineData("media: EOF", false, true, "画面")]
    [InlineData("missing authorization", false, false, "授权")]
    public void LegacyStageUsesNoCloudOrQualityFallback(string detail, bool checkAddress, bool retryable, string message)
    {
        var failure = CameraStreamFailure.Classify(500, "streams: xiaomi/legacy: v6 " + detail);
        var history = new CameraOpenHistory();
        history.Record(CameraLiveRoute.QuickLan);
        Assert.False(history.ShouldTryCloud(failure));
        Assert.False(failure.CanTryRelay);
        Assert.False(failure.CanTryAnotherQuality);
        Assert.Equal(retryable, failure.Retryable);
        Assert.Equal(checkAddress, history.ShouldCheckAddress(true, failure));
        Assert.False(history.ShouldCheckAddress(false, failure));
        Assert.Equal(checkAddress, failure.CanRecoverOnNetworkChange);
        var diagnosis = CameraNetDiagnostics.Describe(null, failure, false, history);
        Assert.Contains("CAM-18", diagnosis.Log);
        Assert.Contains(message, diagnosis.Text);
        Assert.False(diagnosis.FirewallSuspect);
    }

    [Fact]
    public void ExplicitDenialAndSdPlaybackAreNeverRetriedAsLiveVideo()
    {
        var auth = CameraStreamFailure.Classify(403, "xiaomi/legacy: v6 connect: unauthorized");
        Assert.Contains("CAM-01", CameraNetDiagnostics.Describe(null, auth).Log);
        Assert.False(auth.CanRecoverOnNetworkChange);
        var sd = CameraStreamFailure.Classify(500, "xiaomi/legacy: v6 unsupported SD playback");
        Assert.Contains("SD 卡回看", CameraNetDiagnostics.Describe(null, sd).Text);
        Assert.False(sd.Retryable);
    }
}
