// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraLockWakeTests
{
    [Fact]
    public void RenamedS2CanStartBothLensesBeforeSpecIsLoaded()
    {
        var device = new MijiaDevice { Model = "xiaomi.lock.s2", Name = "门口" };
        Assert.True(device.IsCamera);
        Assert.True(device.IsCameraDualLensDefault);
        Assert.True(device.IsBatteryCamera);
        Assert.Equal((17, 3), CameraWake.DoorCameraAction(device));
        foreach (var route in Enum.GetValues<CameraLiveRoute>())
        {
            Assert.True(CameraWake.ShouldWakeBeforeOpen(device, route, false));
            Assert.False(CameraWake.ShouldWakeBeforeOpen(device, route, true));
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void OnlyKnownS2VersionsUseTheFallback(int version, bool known)
    {
        var device = new MijiaDevice
        {
            Model = "xiaomi.lock.s2",
            SpecType = $"urn:miot-spec-v2:device:lock:0000A038:xiaomi-s2:{version}"
        };
        Assert.Equal(known, CameraWake.DoorCameraAction(device) == (17, 3));
    }

    [Theory]
    [InlineData("example.lock.plain", false)]
    [InlineData("xiaomi.lock.s20", false)]
    [InlineData("xiaomi.camera.083ac1", false)]
    [InlineData("example.camera.battery", true)]
    public void DisplayNameDoesNotSelectLockAction(string model, bool remoteWake)
    {
        var device = new MijiaDevice { Model = model, Name = "小米智能门锁4 Pro 双摄版" };
        Assert.Null(CameraWake.DoorCameraAction(device));
        Assert.False(CameraWake.ShouldWakeBeforeOpen(device, CameraLiveRoute.QuickLan, false));
        Assert.Equal(remoteWake, CameraWake.ShouldWakeBeforeOpen(device, CameraLiveRoute.Race, false));
    }

    private static DeviceSpec CameraSpec(int siid) => new()
    {
        Services = { "door-lock-camera" },
        Properties =
        {
            new SpecPropertyDef
            {
                Siid = siid, Piid = 23, ServiceName = "door-lock-camera", Name = "live-video-streaming",
                Desc = "", ServiceDesc = "", Format = "bool"
            }
        },
        Actions =
        {
            new SpecActionDef { Siid = 2, Aiid = 1, Name = "wake-up", Desc = "", ServiceDesc = "" },
            new SpecActionDef { Siid = siid, Aiid = 4, Name = "video-recording", Desc = "", ServiceDesc = "" }
        }
    };

    [Theory]
    [InlineData("xiaomi.lock.s2")]
    [InlineData("example.lock.other")]
    public void DeviceSpecTakesPrecedenceEvenWithNoBatteryService(string model)
    {
        var spec = CameraSpec(33);
        spec.Actions.Add(new SpecActionDef { Siid = 33, Aiid = 8, Name = "wake-up", Desc = "", ServiceDesc = "" });
        var device = new MijiaDevice { Model = model, Spec = spec };
        Assert.True(device.IsBatteryCamera);
        Assert.True(CameraWake.ShouldWakeBeforeOpen(device, CameraLiveRoute.QuickLan, false));
        Assert.Equal((33, 8), CameraWake.DoorCameraAction(device));
    }

    [Theory]
    [InlineData("video-recording", 0)]
    [InlineData("wake-up", 1)]
    public void ConflictingActionsDisableTheModelFallback(string name, int inputs)
    {
        var spec = CameraSpec(17);
        spec.Actions.Add(new SpecActionDef { Siid = 17, Aiid = 3, Name = name, InputCount = inputs, Desc = "", ServiceDesc = "" });
        var device = new MijiaDevice { Model = "xiaomi.lock.s2", Spec = spec };
        Assert.Null(CameraWake.DoorCameraAction(device));
    }

    [Theory]
    [InlineData("door-lock-camera", "wake-up")]
    [InlineData("urn:miot-spec-v2:service:door-lock-camera:0000:example:1", "urn:miot-spec-v2:action:wake-up:0001:example:1")]
    public void CameraWakeUpWinsOverGenericStartRegardlessOfServiceOrder(string service, string action)
    {
        var spec = JsonSerializer.SerializeToElement(new
        {
            services = new object[]
            {
                new { iid = 6, type = "p2p-stream", actions = new[] { new { iid = 1, type = "start-p2p-stream" } } },
                new { iid = 17, type = service, actions = new object[]
                {
                    new { iid = 4, type = "video-recording" },
                    new { iid = 3, type = action, @in = Array.Empty<int>() }
                } }
            }
        });
        Assert.Equal((17, 3), CameraWake.FindStartAction(spec));
    }

    [Fact]
    public void M40ProVideoDoorbellWakeComesBeforeP2pStream()
    {
        using var spec = JsonDocument.Parse("""
            {"services":[
              {"iid":6,"type":"video-doorbell","actions":[
                {"iid":1,"type":"remote-call"},{"iid":2,"type":"light-up-screen"},{"iid":3,"type":"wake-up","in":[]}]},
              {"iid":8,"type":"p2p-stream","actions":[
                {"iid":1,"type":"start-p2p-stream"},{"iid":2,"type":"stop-stream"}]},
              {"iid":10,"type":"customized-for-wifi","properties":[
                {"iid":8,"type":"live-video-streaming","format":"bool"}]}
            ]}
            """);
        Assert.Equal((6, 3), CameraWake.FindStartAction(spec.RootElement));
        Assert.Equal(new[] { (6, 3), (8, 1) }, CameraWake.FindStartActions(spec.RootElement));
    }

    [Fact]
    public void LoadedSpecResolvesM40ProVideoDoorbellWake()
    {
        var spec = new DeviceSpec();
        spec.Services.Add("video-doorbell");
        spec.Services.Add("p2p-stream");
        spec.Actions.Add(new SpecActionDef
        {
            Siid = 6, Aiid = 3, Name = "wake-up", ServiceName = "video-doorbell", Desc = "", ServiceDesc = ""
        });
        spec.Actions.Add(new SpecActionDef
        {
            Siid = 8, Aiid = 1, Name = "start-p2p-stream", ServiceName = "p2p-stream", Desc = "", ServiceDesc = ""
        });
        var device = new MijiaDevice { Model = "xiaomi.lock.m30max", Name = "小米智能门锁 M40 Pro", Spec = spec };
        Assert.True(device.IsCamera);
        Assert.True(device.IsDoorLockCamera);
        Assert.Equal((6, 3), CameraWake.DoorCameraAction(device));
        Assert.Equal(new[] { (6, 3), (8, 1) }, CameraWake.DoorCameraActions(device));
    }

    [Fact]
    public void VideoDoorbellWakeWithInputsFallsBackToP2pStream()
    {
        using var raw = JsonDocument.Parse("""
            {"services":[
              {"iid":6,"type":"video-doorbell","actions":[{"iid":3,"type":"wake-up","in":[1]}]},
              {"iid":8,"type":"p2p-stream","actions":[{"iid":1,"type":"start-p2p-stream"}]}
            ]}
            """);
        Assert.Equal((8, 1), CameraWake.FindStartAction(raw.RootElement));

        var spec = new DeviceSpec();
        spec.Services.Add("video-doorbell");
        spec.Services.Add("p2p-stream");
        spec.Actions.Add(new SpecActionDef
        {
            Siid = 6, Aiid = 3, Name = "wake-up", ServiceName = "video-doorbell", InputCount = 1, Inputs = { 1 },
            Desc = "", ServiceDesc = ""
        });
        spec.Actions.Add(new SpecActionDef
        {
            Siid = 8, Aiid = 1, Name = "start-p2p-stream", ServiceName = "p2p-stream", Desc = "", ServiceDesc = ""
        });
        var device = new MijiaDevice { Model = "xiaomi.lock.m30max", Spec = spec };
        Assert.Equal((8, 1), CameraWake.DoorCameraAction(device));
    }

    [Fact]
    public void PreferredWakeActionMovesToFrontInSpecOrder()
    {
        var actions = new[] { (6, 3), (8, 1) };
        Assert.Equal(new[] { (8, 1), (6, 3) }, CameraWake.PreferFirst(actions, (8, 1)));
        Assert.Equal(actions, CameraWake.PreferFirst(actions, (6, 3)));
        Assert.Equal(actions, CameraWake.PreferFirst(actions, (9, 9)));
        Assert.Equal(actions, CameraWake.PreferFirst(actions, null));
    }

    [Fact]
    public void RawSpecRejectsOtherServicesInputsAndMalformedActions()
    {
        using var spec = JsonDocument.Parse("""
            {"services":[
              {"iid":2,"type":"lock","actions":[{"iid":3,"type":"wake-up"}]},
              {"iid":5,"type":"door-lock-camera-extra","actions":[{"iid":3,"type":"wake-up"}]},
              {"iid":17,"type":"door-lock-camera","actions":[null,{"iid":4,"type":"video-recording"},
                {"iid":1,"type":"wake-up","in":[2]},{"iid":3,"type":"wake-up-extra"}]}
            ]}
            """);
        Assert.Null(CameraWake.FindStartAction(spec.RootElement));
    }

    [Theory]
    [InlineData("""{"code":0,"result":["ok"]}""", false)]
    [InlineData("""{"result":{"error":{"code":-1}}}""", true)]
    [InlineData("""[{"code":-704012000}]""", true)]
    [InlineData("""{"code":1}""", false)]
    public void NestedDeviceFailureIsNotCountedAsSuccessfulWake(string body, bool rejected)
    {
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(rejected, CameraWake.RpcRejected(doc.RootElement));
    }

    [Theory]
    [InlineData(500, "cs2: cloud: no device at servers", true)]
    [InlineData(500, "rpc response code error", true)]
    [InlineData(403, "cs2: cloud: no device at servers", false)]
    [InlineData(500, "rpc handshake failed", false)]
    [InlineData(500, "cs2: relay: no candidates", false)]
    [InlineData(500, "cs2: cloud: no servers answered", false)]
    public void OnlyAnUnreadyDeviceGetsAnExtraWait(int status, string error, bool wait)
        => Assert.Equal(wait, CameraStreamFailure.Classify(status, error).CanWaitForBatteryWake);

    [Fact]
    public async Task OpeningTwoLensesSharesOneWakeEvenWhenFirstWindowCloses()
    {
        var group = new CameraWakeGroup();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<bool> Wake(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult(token);
            return ready.Task.WaitAsync(token);
        }

        using var firstWindow = new CancellationTokenSource();
        var first = group.RunAsync(Wake, firstWindow.Token);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = group.RunAsync(Wake, default);
        firstWindow.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(token.IsCancellationRequested);
        Assert.False(second.IsCompleted);
        ready.SetResult(true);
        Assert.True(await second);
        Assert.True(await group.RunAsync(Wake, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AccountSwitchCancelsBothLensesAndDoesNotReuseTheirWake()
    {
        var group = new CameraWakeGroup();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Wake(CancellationToken ct)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }

        var first = group.RunAsync(Wake, default);
        var second = group.RunAsync(Wake, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        group.Cancel();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.All(results, value => Assert.False(value));
        Assert.False(await group.RunAsync(_ => Task.FromResult(true), default));
        Assert.True(await new CameraWakeGroup().RunAsync(_ => Task.FromResult(true), default));
    }

    [Fact]
    public async Task FailedWakeOrLastViewerLeavingDoesNotBlockRetry()
    {
        var group = new CameraWakeGroup();
        Assert.False(await group.RunAsync(_ => Task.FromResult(false), default));
        using var window = new CancellationTokenSource();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = group.RunAsync(async token =>
        {
            started.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }, window.Token);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        window.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(token.IsCancellationRequested);
        Assert.True(await group.RunAsync(_ => Task.FromResult(true), default));
        group.Cancel();
        Assert.False(await group.RunAsync(_ => Task.FromResult(true), default));
    }
}
