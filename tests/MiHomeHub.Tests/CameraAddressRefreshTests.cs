// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraAddressRefreshTests
{
    private static MijiaDevice Camera(bool online, string ip) => new()
    {
        Model = "xiaomi.camera.083ac1", IsOnline = online, LocalIp = ip,
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ReconnectObserversSeeTheNewAddressAndOnlineStateTogether(bool poll, bool online)
    {
        var device = Camera(!online, "192.168.1.8");
        var updated = Camera(online, "192.168.1.24");
        var changes = new List<string>();
        device.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(MijiaDevice.IsOnline) or nameof(MijiaDevice.LocalIp))) return;
            Assert.Equal(updated.LocalIp, device.LocalIp);
            Assert.Equal(updated.IsOnline, device.IsOnline);
            changes.Add(e.PropertyName);
        };

        if (poll) Assert.True(device.SetOnlineFromPoll(online, updated.LocalIp));
        else device.UpdateFrom(updated);

        Assert.Equal(new[] { nameof(MijiaDevice.IsOnline), nameof(MijiaDevice.LocalIp) }, changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddressChangeAloneNotifiesOnceWithoutCountingAnOnlineChange(bool poll)
    {
        var device = Camera(true, "10.0.0.2");
        var updated = Camera(true, "10.0.0.3");
        var changes = new List<string?>();
        device.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        for (var i = 0; i < 2; i++)
        {
            if (poll) Assert.False(device.SetOnlineFromPoll(true, updated.LocalIp));
            else device.UpdateFrom(updated);
        }
        Assert.Equal(updated.LocalIp, device.LocalIp);
        Assert.Equal(new[] { nameof(MijiaDevice.LocalIp) }, changes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("192.168.2.300")]
    [InlineData("192.168.2.1:8080")]
    [InlineData("192.168.2")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.2")]
    [InlineData("169.254.1.2")]
    [InlineData("198.18.0.2")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public void InvalidPollAddressKeepsLastAddressButStillRestoresOnlineState(string? address)
    {
        var device = Camera(false, "172.16.1.3");
        var changes = new List<string?>();
        device.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.True(device.SetOnlineFromPoll(true, address));
        Assert.Equal("172.16.1.3", device.LocalIp);
        Assert.Contains(nameof(MijiaDevice.IsOnline), changes);
        Assert.DoesNotContain(nameof(MijiaDevice.LocalIp), changes);
    }

    [Fact]
    public void PollDoesNotChangeOtherDeviceAddresses()
    {
        var device = new MijiaDevice { Model = "example.light.one", LocalIp = "10.0.0.2" };
        Assert.True(device.SetOnlineFromPoll(true, "10.0.0.5"));
        Assert.Equal("10.0.0.2", device.LocalIp);
        Assert.True(device.IsOnline);
    }
}
