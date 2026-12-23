// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Plugin.Sdk;

/// <summary>
/// 品牌客户端契约：发现 → 读 → 写。品牌之间互不引用，宿主只按 did 前缀路由。
/// <para>
/// did 统一是 <c>{Brand}:{Id}</c>（即 <see cref="ThirdPartyDevice.Did"/>），
/// 宿主调用 <see cref="ReadAsync"/> / <see cref="WriteAsync"/> 时传的是 <c>Id</c>（不带前缀）。
/// </para>
/// </summary>
public interface IThirdPartyProvider
{
    /// <summary>did 前缀（小写，含冒号），如 <c>gree:</c>；必须与 manifest.json 的 <c>didPrefix</c> 一致。</summary>
    string DidPrefix { get; }

    /// <summary>当前已知设备（发现 / 重扫后刷新 IP 与在线位）。</summary>
    IReadOnlyList<ThirdPartyDevice> Devices { get; }

    /// <summary>扫描局域网 / 云端并更新内部设备表；返回本次发现的设备数。失败抛异常，宿主会吞掉并重试。</summary>
    Task<int> DiscoverAsync(CancellationToken ct);

    /// <summary>读一台设备的状态快照；读不到或设备离线返回 <see cref="DeviceSnapshot.Online"/> 为 false 的快照。</summary>
    Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct);

    /// <summary>
    /// 下发一条写指令。不支持的能力抛 <see cref="System.NotSupportedException"/>，
    /// 不要静默成功；协议失败抛其他异常，宿主会把错误报给用户。
    /// </summary>
    Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct);
}