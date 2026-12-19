// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraLiveRouteTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("127.0.0.1")]
    public void MissingOrPlaceholderAddressNeverPassesLanOnly(string? ip)
    {
        var sameLan = CameraGo2Rtc.OnSameLan(ip);
        Assert.False(sameLan);
        Assert.Null(CameraLiveRouting.Select(true, sameLan));
        Assert.Equal(CameraLiveRoute.Race, CameraLiveRouting.Select(false, sameLan));
    }

    [Theory]
    [InlineData(false, true, false, "&quick_lan=1")]
    [InlineData(false, true, true, "&p2p=cloud&p2p_race=1")]
    [InlineData(false, false, false, "&p2p=cloud&p2p_race=1")]
    [InlineData(false, false, true, "&p2p=cloud&p2p_race=1")]
    [InlineData(true, true, false, "")]
    [InlineData(true, true, true, "")]
    [InlineData(true, false, false, null)]
    [InlineData(true, false, true, null)]
    public void LiveAndSdUseSameNetworkPolicy(bool lanOnly, bool sameLan, bool fallback, string? expected)
    {
        var route = CameraLiveRouting.Select(lanOnly, sameLan, fallback);
        Assert.Equal(expected, route?.Query());
    }

    [Fact]
    public void LearnedRouteWinsOnTheSameNetwork()
    {
        Assert.Equal(CameraLiveRoute.Relay,
            CameraLiveRouting.Select(false, sameLan: false, preferred: CameraLiveRoute.Relay));
        Assert.Equal(CameraLiveRoute.Punch,
            CameraLiveRouting.Select(false, sameLan: false, preferred: CameraLiveRoute.Punch));
        Assert.Equal(CameraLiveRoute.Punch,
            CameraLiveRouting.Select(false, sameLan: false, relayAvailable: false, preferred: CameraLiveRoute.Relay));
        // 同网段仍先直连；已知直连没出画（cloudFallback/skipLan）时才按历史线路走云端。
        Assert.Equal(CameraLiveRoute.QuickLan,
            CameraLiveRouting.Select(false, sameLan: true, preferred: CameraLiveRoute.Relay));
        Assert.Equal(CameraLiveRoute.Relay,
            CameraLiveRouting.Select(false, sameLan: true, cloudFallback: true, preferred: CameraLiveRoute.Relay));
        // 自检的强制线路仍优先于历史偏好。
        Assert.Equal(CameraLiveRoute.Punch,
            CameraLiveRouting.Select(false, sameLan: false, probe: CameraLiveRoute.Punch, preferred: CameraLiveRoute.Relay));
    }

    [Fact]
    public void RelayFallbackOnlyAppliesWhenRemoteMediaIsAllowed()
    {
        Assert.Equal(CameraLiveRoute.Relay, CameraLiveRouting.Select(false, true, true, true));
        Assert.Equal(CameraLiveRoute.Punch, CameraLiveRouting.Select(false, true, true, true, false));
        Assert.Equal(CameraLiveRoute.QuickLan, CameraLiveRouting.Select(false, true, false, true));
        Assert.Equal(CameraLiveRoute.Lan, CameraLiveRouting.Select(true, true, true, true));
        Assert.Null(CameraLiveRouting.Select(true, false, true, true));
    }

    [Theory]
    [InlineData("打洞+中继（同时）", "&p2p=cloud&p2p_race=1")]
    [InlineData("打洞", "&p2p=cloud")]
    [InlineData("中继", "&p2p=relay")]
    public void DiagnosticRequestsCannotOverrideLanOnly(string description, string expected)
    {
        var probe = expected switch
        {
            "&p2p=cloud" => CameraLiveRoute.Punch,
            "&p2p=relay" => CameraLiveRoute.Relay,
            _ => CameraLiveRoute.Race
        };
        var route = CameraLiveRouting.Select(false, true, probe: probe);
        Assert.Equal(expected, route?.Query());
        Assert.Equal(description, CameraLiveRouting.Describe("xiaomi://example?did=test" + route?.Query()));
        Assert.Null(CameraLiveRouting.Select(true, true, probe: probe));
        Assert.Null(CameraLiveRouting.Select(true, false, probe: probe));
    }

    [Theory]
    [InlineData("&quick_lan=1", true)]
    [InlineData("&p2p=cloud&p2p_race=1", false)]
    [InlineData("&p2p=relay", false)]
    public void CloudPlaceholderIsNotAnObservedLanPeer(string query, bool lan)
    {
        const string ip = "192.168.1.2";
        Assert.Equal(lan, CameraGo2Rtc.IsLanTarget($"xiaomi://user@{ip}?did=test{query}", ip));
    }

    [Theory]
    [InlineData("stream not found", CameraStreamFaultKind.None)]
    [InlineData("streams: read udp [::]:12345: i/o timeout", CameraStreamFaultKind.NoReply)]
    [InlineData("streams: cs2: relay: no candidates", CameraStreamFaultKind.CloudOffline)]
    [InlineData("rpc handshake failed", CameraStreamFaultKind.Auth)]
    public void DiagnosticsOnlyUseThisRequest(string raw, CameraStreamFaultKind expected)
        => Assert.Equal(expected, CameraNetDiagnostics.IdentifyFault(raw));

    [Theory]
    [InlineData("stream not found", "CAM-15")]
    [InlineData("unknown model", "CAM-14")]
    [InlineData("probe: no audio", "CAM-13")]
    public void ExplicitMediaErrorsTakePriorityOverAddressChecks(string raw, string code)
    {
        var failure = CameraStreamFailure.Classify(500, raw);
        var diagnosis = CameraNetDiagnostics.Describe(null, failure);
        Assert.Equal($"阶段={code}", diagnosis.Log);
        Assert.False(diagnosis.FirewallSuspect);
        Assert.Equal(failure.Text.TrimEnd('。'), diagnosis.Title);
    }
}
