// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services.CameraMedia;

/// <summary>一次开流请求的选路。并发只表示发起了两种握手，实际媒体路径由画面源决定。</summary>
internal enum CameraLiveRoute
{
    Lan,
    QuickLan,
    Punch,
    Relay,
    Race,
}

internal static class CameraLiveRouting
{
    /// <summary>直播、读卡和 SD 回看共用。仅局域网限制优先于回退记录、历史择优和自检请求。</summary>
    internal static CameraLiveRoute? Select(bool lanOnly, bool sameLan,
        bool cloudFallback = false, bool relayFallback = false, bool relayAvailable = true,
        CameraLiveRoute? probe = null, CameraLiveRoute? preferred = null)
    {
        if (lanOnly) return sameLan && probe == null ? CameraLiveRoute.Lan : null;
        if (probe.HasValue) return probe;

        // 历史记下的实际出画线路：下次同一网络优先它，失败时调用方仍会照常换路。
        if (preferred is CameraLiveRoute.Punch or CameraLiveRoute.Relay && (!sameLan || cloudFallback))
        {
            var wantRelay = relayFallback || preferred == CameraLiveRoute.Relay;
            if (wantRelay && relayAvailable) return CameraLiveRoute.Relay;
            return CameraLiveRoute.Punch;
        }

        if (sameLan && !cloudFallback) return CameraLiveRoute.QuickLan;
        if (!relayAvailable) return CameraLiveRoute.Punch;
        return relayFallback ? CameraLiveRoute.Relay : CameraLiveRoute.Race;
    }

    internal static bool IsLocal(this CameraLiveRoute route) =>
        route is CameraLiveRoute.Lan or CameraLiveRoute.QuickLan;

    // 旧地址已经试过时，只有拿到新地址才值得重新直连。
    internal static string? RecoveryAddress(string observed, string? fresh, bool retryOriginal)
    {
        if (!string.IsNullOrWhiteSpace(fresh) && fresh != observed) return fresh;
        return retryOriginal && !string.IsNullOrWhiteSpace(observed) ? observed : null;
    }

    internal static string Query(this CameraLiveRoute route) => route switch
    {
        CameraLiveRoute.QuickLan => "&quick_lan=1",
        CameraLiveRoute.Punch => "&p2p=cloud",
        CameraLiveRoute.Relay => "&p2p=relay",
        CameraLiveRoute.Race => "&p2p=cloud&p2p_race=1",
        _ => "",
    };

    internal static CameraLiveRoute FromSource(string source)
    {
        if (source.Contains("&p2p=relay")) return CameraLiveRoute.Relay;
        if (source.Contains("&p2p_race=1")) return CameraLiveRoute.Race;
        if (source.Contains("&p2p=cloud")) return CameraLiveRoute.Punch;
        return source.Contains("&quick_lan=1") ? CameraLiveRoute.QuickLan : CameraLiveRoute.Lan;
    }

    internal static string Describe(string source) => FromSource(source).Label();

    internal static string Label(this CameraLiveRoute route) => route switch
    {
        CameraLiveRoute.Relay => "中继",
        CameraLiveRoute.Race => "打洞+中继（同时）",
        CameraLiveRoute.Punch => "打洞",
        _ => "局域网",
    };
}

/// <summary>只记这次开流真正请求的线路。登记成功不代表已连到摄像机。</summary>
internal struct CameraOpenHistory
{
    public CameraLiveRoute? Last { get; private set; }
    public bool TriedLan { get; private set; }
    public bool TriedPunch { get; private set; }
    public bool TriedRelayOnly { get; private set; }
    public bool TriedRemote => TriedPunch || TriedRelayOnly;
    public bool LastWasRemote => Last.HasValue && !Last.Value.IsLocal();

    public void Record(CameraLiveRoute? route)
    {
        Last = route;
        if (!route.HasValue) return;
        if (route.Value.IsLocal()) TriedLan = true;
        else if (route == CameraLiveRoute.Relay) TriedRelayOnly = true;
        else TriedPunch = true;
    }

    public void Include(CameraOpenHistory next)
    {
        Last = next.Last;
        TriedLan |= next.TriedLan;
        TriedPunch |= next.TriedPunch;
        TriedRelayOnly |= next.TriedRelayOnly;
    }

    // 只有当前登记仍是未出首帧的那一路时才换。连续未出首帧期间不在两条线路间来回切。
    public bool ShouldChangeAfterMissingFrame(CameraLiveRoute current, bool sameLan)
        => sameLan && Last == current && (current == CameraLiveRoute.QuickLan && !TriedRemote
            || LastWasRemote && !TriedLan);

    public bool ShouldTryRelay(CameraStreamFailure failure)
        => LastWasRemote && !TriedRelayOnly && failure.CanTryRelay;

    public bool ShouldTryCloud(CameraStreamFailure failure)
        => !TriedPunch && (Last == CameraLiveRoute.QuickLan && failure.CanSwitchFromLan
            || Last == CameraLiveRoute.Relay && (failure.CanTryRelay
                || failure.Fault is CameraStreamFaultKind.CloudOffline or CameraStreamFaultKind.CloudNoServers));

    // 云端也失败时，原来的局域网地址可能已经过期。ARP 有无响应都不能证明该地址属于摄像机。
    public bool ShouldCheckAddress(bool sameSubnet, CameraStreamFailure failure)
    {
        if (Last == null || !sameSubnet) return false;
        if (failure.IsV6Legacy) return failure.V6AddressFailure;
        if (failure.CanSwitchFromLan || failure.CanTryRelay) return true;
        return failure.Fault is CameraStreamFaultKind.CloudOffline
            or CameraStreamFaultKind.CloudNoServers or CameraStreamFaultKind.PunchTimeout
            or CameraStreamFaultKind.LocalOnly or CameraStreamFaultKind.Remote;
    }
}
