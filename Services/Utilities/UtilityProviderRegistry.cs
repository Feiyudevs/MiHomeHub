// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 供应商适配器注册表：界面只从这里拿目录，调度层只按 id 找适配器。
/// 新增供应商 = 往这里注册一个 <see cref="IUtilityProvider"/>（或往 utility-profiles 丢一份 profile.json），
/// 调度、存储、界面都不用改。
/// </summary>
public sealed class UtilityProviderRegistry
{
    private readonly List<IUtilityProvider> _providers = new();
    private readonly Dictionary<string, IUtilityProvider> _byId = new(StringComparer.OrdinalIgnoreCase);

    public void Register(IUtilityProvider provider)
    {
        var id = provider.Descriptor.Id;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("适配器缺少 id", nameof(provider));
        if (_byId.ContainsKey(id)) throw new InvalidOperationException($"适配器 id 重复：{id}");

        _byId[id] = provider;
        _providers.Add(provider);
    }

    public bool TryFind(string? id, out IUtilityProvider provider)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            provider = null!;
            return false;
        }
        return _byId.TryGetValue(id, out provider!);
    }

    public IUtilityProvider? Find(string id) => TryFind(id, out var provider) ? provider : null;

    public IReadOnlyList<IUtilityProvider> All => _providers;

    /// <summary>按类型与地区筛可用适配器，按层级排序（内置优先，兜底最后）。</summary>
    public IReadOnlyList<IUtilityProvider> For(UtilityKind kind, string? region = null)
    {
        return _providers
            .Where(p => p.Descriptor.Kinds.Contains(kind) && RegionMatches(p.Descriptor.Regions, region))
            .OrderBy(p => (int)p.Descriptor.Tier)
            .ToList();
    }

    private static bool RegionMatches(IReadOnlyList<string> regions, string? region)
    {
        if (string.IsNullOrWhiteSpace(region)) return true;
        var trimmed = region.Trim();
        return regions.Any(r =>
            r == "*"
            || string.Equals(r, trimmed, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(r, StringComparison.OrdinalIgnoreCase)
            || r.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 默认注册：手动录入（兜底）+ 演示电费（profile + 假传输）+
    /// data/utility-profiles/*.json 里的声明式 profile（走真实 HTTP）。
    /// profile 文件缺失或写坏只跳过那一条，不影响其它通道。
    /// </summary>
    public static UtilityProviderRegistry CreateDefault(UtilityAccountStore accounts,
        Func<DateTimeOffset>? clock = null, string? profilesDir = null, IUtilityJsonTransport? profileTransport = null)
    {
        var registry = new UtilityProviderRegistry();
        registry.Register(new ManualUtilityProvider(accounts, clock));
        registry.Register(new CsgUtilityProvider(clock: clock));
        registry.Register(new StateGridUtilityProvider(clock: clock));
        registry.Register(new GuizhouGasUtilityProvider(clock: clock));

        var demoProfile = UtilityProfile.Parse(DemoUtilityTransport.ProfileJson);
        registry.Register(new ProfileUtilityProvider(demoProfile, new DemoUtilityTransport(clock), clock));

        var dir = profilesDir ?? Path.Combine(AppPaths.DataDir, "utility-profiles");
        var transport = profileTransport ?? new HttpUtilityJsonTransport();
        foreach (var profile in UtilityProfile.LoadDirectory(dir))
        {
            if (registry._byId.ContainsKey(profile.Id)) continue;
            try
            {
                registry.Register(new ProfileUtilityProvider(profile, transport, clock));
            }
            catch
            {
                // 单条 profile 注册失败就跳过，其余适配器照常可用
            }
        }

        return registry;
    }
}
