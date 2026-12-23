// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.ThirdParty;
using Sdk = MiHomeHub.Plugin.Sdk;

namespace MiHomeHub.Services.Plugins;

/// <summary>加载成功的一个社区插件：对外只暴露品牌客户端与展示信息。</summary>
public sealed record LoadedPlugin(string Id, string Name, bool Confirmation, IThirdPartyProvider Provider);

/// <summary>
/// 社区插件运行期：从 %APPDATA%\Feiyu\MiHomeHub\plugins\&lt;id&gt;\&lt;version&gt;\ 加载已安装插件，
/// 把 SDK 契约适配成主程序内部的 <see cref="IThirdPartyProvider"/>。
/// <para>
/// 每个插件一个可回收的 <see cref="AssemblyLoadContext"/>；<c>MiHomeHub.Plugin.Sdk</c> 固定复用宿主这一份，
/// 这样插件里的三参数 / 返回值类型和宿主是同一套类型。插件自己的其他依赖从它目录里的 deps.json 解析。
/// </para>
/// </summary>
public static class PluginRuntime
{
    private sealed class LoadedEntry
    {
        public required PluginManifest Manifest { get; init; }
        public required PluginLoadContext Context { get; init; }
        public required PluginProviderAdapter Adapter { get; init; }
    }

    private static readonly object Gate = new();
    private static readonly List<LoadedEntry> Loaded = new();
    private static Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>宿主版本（x.y.z）：插件 manifest 的 minHostVersion 与它比较。</summary>
    public static string HostVersion => FormatVersion(typeof(PluginRuntime).Assembly.GetName().Version);

    /// <summary>宿主提供的 SDK 版本（x.y.z）。</summary>
    public static string SdkVersion => FormatVersion(typeof(Sdk.IBrandPlugin).Assembly.GetName().Version);

    private static string FormatVersion(Version? v) => v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";

    /// <summary>当前已加载的插件（快照）。</summary>
    public static IReadOnlyList<LoadedPlugin> Current
    {
        get
        {
            lock (Gate)
                return Loaded.Select(e => new LoadedPlugin(
                    e.Manifest.Id, e.Manifest.Name, e.Manifest.Confirmation, e.Adapter)).ToList();
        }
    }

    /// <summary>某个插件上次加载失败的原因；加载成功或未安装返回 null。</summary>
    public static string? ErrorOf(string id)
    {
        lock (Gate)
            return _errors.TryGetValue(id, out var error) ? error : null;
    }

    /// <summary>卸载全部已加载插件（升级 / 卸载前先调，释放 dll 占用）。</summary>
    public static void UnloadAll()
    {
        List<LoadedEntry> old;
        lock (Gate)
        {
            old = Loaded.ToList();
            Loaded.Clear();
            _errors.Clear();
        }
        foreach (var entry in old)
        {
            try { entry.Context.Unload(); }
            catch { /* 回收失败不影响后续重新加载新版本 */ }
        }
    }

    /// <summary>重新扫描本机插件目录并加载全部插件；单个插件加载失败只记录原因，不影响其余插件。</summary>
    public static IReadOnlyList<LoadedPlugin> Reload()
    {
        UnloadAll();
        PluginRepository.EnsureCacheLoaded();
        PluginRepository.CleanupAtStartup();

        var result = new List<LoadedPlugin>();
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var installed in PluginRepository.Installed())
        {
            var manifest = installed.Manifest;
            if (string.IsNullOrWhiteSpace(manifest.Id)) continue;
            names[manifest.Id] = string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name;
            // 待删除 / 已下架插件不加载
            if (PluginRepository.IsRevoked(manifest.Id))
            {
                errors[manifest.Id] = "该插件已下架";
                continue;
            }
            if (PluginRepository.CompareVersions(HostVersion, manifest.MinHostVersion) < 0)
            {
                errors[manifest.Id] = $"需要 MiHomeHub {manifest.MinHostVersion} 或更高版本";
                continue;
            }
            if (!SdkCompatible(manifest.SdkVersion))
            {
                errors[manifest.Id] = $"插件 SDK 版本 {manifest.SdkVersion} 与当前版本 {SdkVersion} 不兼容";
                continue;
            }

            PluginLoadContext? context = null;
            try
            {
                context = new PluginLoadContext(installed.AssemblyPath);
                var assembly = context.LoadFromAssemblyPath(installed.AssemblyPath);
                var type = assembly.GetType(manifest.Entry, throwOnError: false);
                if (type is null || !typeof(Sdk.IBrandPlugin).IsAssignableFrom(type))
                {
                    context.Unload();
                    errors[manifest.Id] = $"入口类型 {manifest.Entry} 不存在或不实现 IBrandPlugin";
                    continue;
                }
                if (Activator.CreateInstance(type) is not Sdk.IBrandPlugin brand)
                {
                    context.Unload();
                    errors[manifest.Id] = $"无法创建入口类型 {manifest.Entry}";
                    continue;
                }
                var host = new PluginHostImpl(manifest.Id, manifest.Version);
                var provider = brand.CreateProvider(host);
                var adapter = new PluginProviderAdapter(manifest, provider);
                if (!string.Equals(adapter.DidPrefix, manifest.DidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    context.Unload();
                    errors[manifest.Id] = $"did 前缀与 manifest 不一致（{adapter.DidPrefix} ≠ {manifest.DidPrefix}）";
                    continue;
                }
                lock (Gate) Loaded.Add(new LoadedEntry { Manifest = manifest, Context = context, Adapter = adapter });
                result.Add(new LoadedPlugin(manifest.Id, manifest.Name, manifest.Confirmation, adapter));
                RuntimeDiagnostics.Note($"plugin[{manifest.Id}] loaded v{manifest.Version}");
            }
            catch (Exception ex)
            {
                try { context?.Unload(); }
                catch { /* 回收失败忽略，错误原因已记录 */ }
                errors[manifest.Id] = ex.Message;
                RuntimeDiagnostics.Note($"plugin[{manifest.Id}] load failed: {ex.Message}");
            }
        }

        lock (Gate)
        {
            _errors = errors;
            _names = names;
        }
        return result;
    }

    private static bool SdkCompatible(string? pluginSdk)
    {
        if (string.IsNullOrWhiteSpace(pluginSdk)) return false;
        var host = SdkVersion;
        var pluginMajor = pluginSdk.Split('.')[0];
        var hostMajor = host.Split('.')[0];
        if (!string.Equals(pluginMajor, hostMajor, StringComparison.Ordinal)) return false;
        return PluginRepository.CompareVersions(pluginSdk, host) <= 0;
    }

    /// <summary>品牌码是不是已安装的社区插件（按最近一次加载时的插件清单判断）。</summary>
    public static bool IsPluginBrand(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand)) return false;
        lock (Gate) return _names.ContainsKey(brand);
    }

    /// <summary>插件展示名（manifest.name）；不是插件返回 null。</summary>
    public static string? DisplayNameOf(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand)) return null;
        lock (Gate) return _names.TryGetValue(brand, out var name) ? name : null;
    }

    /// <summary>调用插件的登录流程；插件未实现 IPluginAuthFlow 或未加载时返回失败原因。</summary>
    public static async Task<(bool Ok, int DeviceCount, string Detail)> AuthorizeAsync(
        string id, IReadOnlyDictionary<string, string> fields, CancellationToken ct)
    {
        PluginProviderAdapter? adapter;
        lock (Gate)
            adapter = Loaded.FirstOrDefault(e => string.Equals(e.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))?.Adapter;
        if (adapter is null)
        {
            var reason = ErrorOf(id);
            return (false, 0, reason is { Length: > 0 } ? $"插件未加载：{reason}" : "插件未加载");
        }
        if (!adapter.SupportsAuth) return (false, 0, "这个插件没有声明登录表单");
        try
        {
            var result = await adapter.AuthorizeAsync(fields, ct).ConfigureAwait(false);
            return (result.Ok, result.DeviceCount, result.Detail ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, 0, ex.Message);
        }
    }

    // ===== 宿主实现 =====

    private sealed class PluginHostImpl : Sdk.IPluginHost
    {
        private readonly string _pluginId;

        public PluginHostImpl(string pluginId, string version)
        {
            _pluginId = pluginId;
            Version = version;
            Directory.CreateDirectory(DataDirectory);
        }

        public string PluginId => _pluginId;
        public string Version { get; }
        public string HostVersion => PluginRuntime.HostVersion;
        public string DataDirectory => Path.Combine(AppPaths.PluginDataDir, _pluginId);

        private string CredentialKey => $"plugin:{_pluginId}";

        public void Log(Sdk.PluginLogLevel level, string message) =>
            RuntimeDiagnostics.Note($"plugin[{_pluginId}] {level}: {message}");

        public string? GetCredential(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            return ThirdPartyCredentialStore.Load(CredentialKey).TryGetValue(key, out var value) ? value : null;
        }

        public void SaveCredential(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            var map = ThirdPartyCredentialStore.Load(CredentialKey);
            if (string.IsNullOrEmpty(value)) map.Remove(key);
            else map[key] = value;
            ThirdPartyCredentialStore.Save(CredentialKey, map);
        }
    }

    // ===== 程序集加载隔离 =====

    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginPath) : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // SDK 固定复用宿主这一份，插件与宿主的契约类型才是同一套
            if (string.Equals(assemblyName.Name, typeof(Sdk.IBrandPlugin).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                return typeof(Sdk.IBrandPlugin).Assembly;
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }
}

/// <summary>
/// 把 SDK 的品牌插件适配成主程序内部的 <see cref="IThirdPartyProvider"/>：
/// did 统一用 manifest 的 id 作为品牌前缀，其余字段原样搬运。
/// </summary>
internal sealed class PluginProviderAdapter : IThirdPartyProvider
{
    private readonly Sdk.IThirdPartyProvider _inner;
    private readonly string _brand;

    public PluginProviderAdapter(PluginManifest manifest, Sdk.IThirdPartyProvider inner)
    {
        _inner = inner;
        _brand = manifest.Id.ToLowerInvariant();
    }

    public bool SupportsAuth => _inner is Sdk.IPluginAuthFlow;

    public string DidPrefix => _inner.DidPrefix ?? "";

    public IReadOnlyList<ThirdPartyDevice> Devices
    {
        get
        {
            IReadOnlyList<Sdk.ThirdPartyDevice> raw;
            try { raw = _inner.Devices ?? Array.Empty<Sdk.ThirdPartyDevice>(); }
            catch
            {
                // 插件内部设备表读取异常：当作暂时没有设备，不影响其他品牌扫描
                return Array.Empty<ThirdPartyDevice>();
            }
            var list = new List<ThirdPartyDevice>(raw.Count);
            foreach (var d in raw)
            {
                if (d is null || string.IsNullOrWhiteSpace(d.Id)) continue;
                list.Add(new ThirdPartyDevice
                {
                    Brand = _brand,
                    Id = d.Id,
                    Name = d.Name ?? "",
                    Model = d.Model ?? "",
                    Category = string.IsNullOrWhiteSpace(d.Category) ? "ac" : d.Category,
                    TypeName = d.TypeName ?? "",
                    Ip = d.Ip ?? "",
                    Port = d.Port,
                    Firmware = d.Firmware ?? "",
                    Cipher = d.Cipher ?? "",
                    Controllable = d.Controllable,
                    Note = d.Note ?? "",
                    MarketModel = d.MarketModel ?? "",
                    CloudName = d.CloudName ?? "",
                    RoomName = d.RoomName ?? "",
                    CloudOwned = d.CloudOwned,
                    IconUrl = d.IconUrl ?? "",
                });
            }
            return list;
        }
    }

    public Task<int> DiscoverAsync(CancellationToken ct) => _inner.DiscoverAsync(ct);

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        var snapshot = await _inner.ReadAsync(deviceId, ct).ConfigureAwait(false);
        return snapshot is null ? null : MapSnapshot(snapshot);
    }

    public Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct) =>
        _inner.WriteAsync(deviceId, MapCommand(command), ct);

    public Task<Sdk.PluginAuthResult> AuthorizeAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct) =>
        _inner is Sdk.IPluginAuthFlow flow
            ? flow.AuthorizeAsync(fields, ct)
            : throw new NotSupportedException("这个插件没有声明登录表单");

    private static DeviceSnapshot MapSnapshot(Sdk.DeviceSnapshot s) => new()
    {
        Online = s.Online,
        Power = s.Power,
        Mode = s.Mode,
        TargetTemp = s.TargetTemp,
        FanLevel = s.FanLevel,
        CurrentTemp = s.CurrentTemp,
        Quiet = s.Quiet,
        Turbo = s.Turbo,
        Light = s.Light,
        Running = s.Running,
        RemainingMinutes = s.RemainingMinutes,
        Status = s.Status,
        BatteryPercent = s.BatteryPercent,
        WaterLevel = s.WaterLevel,
        MopMode = s.MopMode,
        Vacuum = s.Vacuum is null ? null : new VacuumCapability
        {
            HasFan = s.Vacuum.HasFan,
            HasWater = s.Vacuum.HasWater,
            HasMop = s.Vacuum.HasMop,
            HasDock = s.Vacuum.HasDock,
            HasDry = s.Vacuum.HasDry,
            HasDnd = s.Vacuum.HasDnd,
            DndEnabled = s.Vacuum.DndEnabled,
            DndStartHour = s.Vacuum.DndStartHour,
            DndStartMinute = s.Vacuum.DndStartMinute,
            DndEndHour = s.Vacuum.DndEndHour,
            DndEndMinute = s.Vacuum.DndEndMinute,
            Consumables = s.Vacuum.Consumables.Select(c => new DeviceConsumable(c.Name, c.Percent)).ToList(),
            FeatureText = s.Vacuum.FeatureText ?? "",
            Detail = s.Vacuum.Detail ?? "",
        },
        Raw = s.Raw ?? new Dictionary<string, object?>(StringComparer.Ordinal),
    };

    private static Sdk.ThirdPartyCommand MapCommand(ThirdPartyCommand command)
    {
        Sdk.ThirdPartyCommandKind kind = command.Kind switch
        {
            ThirdPartyCommandKind.Power => Sdk.ThirdPartyCommandKind.Power,
            ThirdPartyCommandKind.Mode => Sdk.ThirdPartyCommandKind.Mode,
            ThirdPartyCommandKind.TargetTemp => Sdk.ThirdPartyCommandKind.TargetTemp,
            ThirdPartyCommandKind.FanLevel => Sdk.ThirdPartyCommandKind.FanLevel,
            ThirdPartyCommandKind.AcEco => Sdk.ThirdPartyCommandKind.AcEco,
            ThirdPartyCommandKind.AcTurbo => Sdk.ThirdPartyCommandKind.AcTurbo,
            ThirdPartyCommandKind.AcSleep => Sdk.ThirdPartyCommandKind.AcSleep,
            ThirdPartyCommandKind.AcFollowMe => Sdk.ThirdPartyCommandKind.AcFollowMe,
            ThirdPartyCommandKind.Start => Sdk.ThirdPartyCommandKind.Start,
            ThirdPartyCommandKind.Pause => Sdk.ThirdPartyCommandKind.Pause,
            ThirdPartyCommandKind.Charge => Sdk.ThirdPartyCommandKind.Charge,
            ThirdPartyCommandKind.FindMe => Sdk.ThirdPartyCommandKind.FindMe,
            ThirdPartyCommandKind.VacuumFan => Sdk.ThirdPartyCommandKind.VacuumFan,
            ThirdPartyCommandKind.VacuumWater => Sdk.ThirdPartyCommandKind.VacuumWater,
            ThirdPartyCommandKind.VacuumMop => Sdk.ThirdPartyCommandKind.VacuumMop,
            ThirdPartyCommandKind.VacuumDnd => Sdk.ThirdPartyCommandKind.VacuumDnd,
            ThirdPartyCommandKind.VacuumCleanMode => Sdk.ThirdPartyCommandKind.VacuumCleanMode,
            ThirdPartyCommandKind.Cook => Sdk.ThirdPartyCommandKind.Cook,
            ThirdPartyCommandKind.ApplianceProgram => Sdk.ThirdPartyCommandKind.ApplianceProgram,
            ThirdPartyCommandKind.ApplianceParam1 => Sdk.ThirdPartyCommandKind.ApplianceParam1,
            ThirdPartyCommandKind.ApplianceParam2 => Sdk.ThirdPartyCommandKind.ApplianceParam2,
            ThirdPartyCommandKind.ApplianceWaterLevel => Sdk.ThirdPartyCommandKind.ApplianceWaterLevel,
            ThirdPartyCommandKind.StartParams => Sdk.ThirdPartyCommandKind.StartParams,
            _ => throw new NotSupportedException($"插件 SDK 暂不支持下发 {command.Kind}"),
        };
        return new Sdk.ThirdPartyCommand(kind, command.Value, command.Mode, command.Temperature, command.Minutes);
    }
}