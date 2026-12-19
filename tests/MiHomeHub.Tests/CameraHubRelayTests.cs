// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using MiHomeHub.Models;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraHubRelayTests : IDisposable
{
    public void Dispose() => CameraHubRelay.Register(Array.Empty<MijiaDevice>());

    private static MijiaDevice Hub(string did, string room = "院子", string home = "h1", bool online = true) =>
        new() { Did = did, Model = "mxiang.camera.mwc10", RoomName = room, HomeId = home, IsOnline = online };

    private static MijiaDevice Camera(string did, string room = "院子", string home = "h1") =>
        new() { Did = did, Model = "mxiang.camera.mwc11", RoomName = room, HomeId = home, LocalIp = "" };

    [Fact]
    public void OutdoorBatteryKitSplitsHubAndCameraRoles()
    {
        var hub = Hub("hub-1");
        var cam = Camera("cam-1");

        Assert.True(hub.IsBatteryCameraHub);
        Assert.False(hub.IsCamera);
        Assert.False(hub.IsHubRelayedCamera);

        Assert.False(cam.IsBatteryCameraHub);
        Assert.True(cam.IsHubRelayedCamera);
        Assert.True(cam.IsCamera);
    }

    [Fact]
    public void SingleHubInHomeIsPairedWithBatteryCamera()
    {
        var hub = Hub("hub-1", room: "院子");
        var cam = Camera("cam-1", room: "未分配房间");
        CameraHubRelay.Register(new[] { hub, cam });

        Assert.Same(hub, CameraHubRelay.ResolveHub(cam));
    }

    [Fact]
    public void MultipleHubsPreferSameRoom()
    {
        var garden = Hub("hub-garden", room: "院子");
        var garage = Hub("hub-garage", room: "车库");
        var cam = Camera("cam-1", room: "院子");
        CameraHubRelay.Register(new[] { garden, garage, cam });

        Assert.Same(garden, CameraHubRelay.ResolveHub(cam));
    }

    [Fact]
    public void AmbiguousHubsAreNotGuessed()
    {
        var a = Hub("hub-a", room: "院子");
        var b = Hub("hub-b", room: "院子");
        var cam = Camera("cam-1", room: "院子");
        CameraHubRelay.Register(new[] { a, b, cam });

        Assert.Null(CameraHubRelay.ResolveHub(cam));
    }

    [Fact]
    public void OfflineHubStillResolvesWhenOnlyOne()
    {
        var hub = Hub("hub-1", online: false);
        var cam = Camera("cam-1");
        CameraHubRelay.Register(new[] { hub, cam });

        Assert.Same(hub, CameraHubRelay.ResolveHub(cam));
    }

    [Fact]
    public void OrdinaryCameraNeverResolvesHub()
    {
        var hub = Hub("hub-1");
        var cam = new MijiaDevice { Did = "cam-2", Model = "mxiang.camera.c500ch", RoomName = "院子", HomeId = "h1" };
        CameraHubRelay.Register(new[] { hub, cam });

        Assert.Null(CameraHubRelay.ResolveHub(cam));
    }
}