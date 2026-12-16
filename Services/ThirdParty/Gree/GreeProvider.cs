// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.ThirdParty.Gree;

/// <summary>
/// 格力品牌实现：零账号、纯局域网。
/// <para>
/// 现场踩过的硬件怪癖都收在这里（调研文档 3.4）：
/// 半度用 <c>SetTem + Add0.5 × 0.5</c>；静音是三态、真正开的值是 2；
/// 风速命令必须同时带 <c>Quiet:0, Tur:0</c>，否则固件不做互斥、最低档会一直留着静音。
/// </para>
/// <para>
/// 状态读取按 30 秒节流（±20% 抖动由调用方节拍决定，这里只做下限），失败两次判离线、
/// 再失败走 5 秒 → 300 秒退避重绑，不放弃。
/// </para>
/// </summary>
internal sealed class GreeProvider : IThirdPartyProvider, IDisposable
{
    public const string Prefix = "gree:";

    /// <summary>状态回读的最短间隔：格力的 Wi-Fi 模块承受不了更密的轮询。</summary>
    private const int MinReadIntervalMs = 30_000;

    /// <summary>
    /// 请求的字段：够界面用，又不至于让老固件因为不认识某个字段整包丢弃。
    /// <c>Add0.5</c> 不是所有机型都认，读失败会自动退到 <see cref="CoreColumns"/> 并记住。
    /// </summary>
    private static readonly string[] StatusColumns =
    {
        "Pow", "Mod", "SetTem", "Add0.5", "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig",
    };

    private static readonly string[] CoreColumns =
    {
        "Pow", "Mod", "SetTem", "WdSpd", "Quiet", "Tur", "Lig", "SwUpDn", "SwingLfRig",
    };

    private readonly GreeClient _client = new();
    private readonly ConcurrentDictionary<string, GreeEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastReadAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public string DidPrefix => Prefix;

    public IReadOnlyList<ThirdPartyDevice> Devices =>
        _entries.Values
            .OrderBy(e => e.Info.Name, StringComparer.Ordinal)
            .Select(e => new ThirdPartyDevice
            {
                Brand = "gree",
                Id = e.Info.Mac,
                Name = string.IsNullOrWhiteSpace(e.Info.Name) ? "格力空调" : e.Info.Name,
                Model = e.Info.Model,
                Ip = e.Info.Ip,
                Port = e.Info.Port,
                Firmware = e.Info.Ver,
                Cipher = e.Cipher == GreeCipherKind.V2 ? "v2" : "v1",
            })
            .ToList();

    /// <summary>手工填的 IP（广播被路由器挡住时的兜底），存在受保护的凭据文件里。</summary>
    public static IReadOnlyList<string> ManualHosts()
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        if (!map.TryGetValue("hosts", out var raw) || string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static void SetManualHosts(IEnumerable<string> hosts)
    {
        var map = ThirdPartyCredentialStore.Load("gree");
        map["hosts"] = string.Join(",", hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()));
        ThirdPartyCredentialStore.Save("gree", map);
    }

    public async Task<int> DiscoverAsync(CancellationToken ct)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            // 扫描窗口 3 秒：调研验收要求「3 秒内列出全部设备」
            var found = await _client.ScanAsync(TimeSpan.FromSeconds(3), ManualHosts());
            foreach (var scan in found) _entries[scan.Mac] = _client.GetOrAddEntry(scan);
            return found.Count;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<DeviceSnapshot?> ReadAsync(string deviceId, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry)) return null;

        var now = Environment.TickCount64;
        if (_lastReadAt.TryGetValue(entry.Info.Mac, out var last) && now - last < MinReadIntervalMs
            && _snapshots.TryGetValue(entry.Info.Mac, out var cached))
            return cached;

        try
        {
            if (!entry.Bound) await BindAsync(entry, ct);
            Dictionary<string, object?> values;
            if (entry.SupportsHalfDegree)
            {
                try
                {
                    values = await _client.ReadStatusAsync(entry, StatusColumns);
                }
                catch (GreeProtocolException)
                {
                    // 老固件不认 Add0.5：本轮会话内改用核心字段，不再每次白打一遍失败请求
                    entry.SupportsHalfDegree = false;
                    values = await _client.ReadStatusAsync(entry, CoreColumns);
                }
            }
            else
            {
                values = await _client.ReadStatusAsync(entry, CoreColumns);
            }
            var snapshot = MapSnapshot(values);
            entry.Failures = 0;
            _snapshots[entry.Info.Mac] = snapshot;
            _lastReadAt[entry.Info.Mac] = now;
            return snapshot;
        }
        catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
        {
            entry.Failures++;
            // 两次失败先保留上一个快照（偶发丢包），连续失败才判离线并准备重绑
            if (entry.Failures >= 2)
            {
                entry.Bound = false;
                entry.NextBindAtMs = now + BackoffMs(entry.Failures);
                var offline = new DeviceSnapshot { Online = false };
                _snapshots[entry.Info.Mac] = offline;
                return offline;
            }
            return _snapshots.TryGetValue(entry.Info.Mac, out var last2) ? last2 : new DeviceSnapshot { Online = false };
        }
    }

    public async Task WriteAsync(string deviceId, ThirdPartyCommand command, CancellationToken ct)
    {
        if (!TryGetEntry(deviceId, out var entry))
            throw new GreeProtocolException($"未知的格力设备：{deviceId}");

        if (!entry.Bound) await BindAsync(entry, ct);

        var options = new List<string>();
        var values = new List<object>();
        switch (command.Kind)
        {
            case ThirdPartyCommandKind.Power:
                options.Add("Pow");
                values.Add(command.Value >= 0.5 ? 1 : 0);
                break;

            case ThirdPartyCommandKind.Mode:
                options.Add("Mod");
                values.Add((int)Math.Round(command.Value));
                break;

            case ThirdPartyCommandKind.TargetTemp:
            {
                // 半度：SetTem 取整，Add0.5 表示小数位；不用 TemRec 位（那批固件上它不表示半度）。
                // 老固件不认 Add0.5 时会整包拒，下面捕获后去掉它重发一次并记住
                var clamped = Math.Clamp(command.Value, 16, 30);
                var whole = (int)Math.Floor(clamped);
                var half = clamped - whole >= 0.5 ? 1 : 0;
                options.Add("SetTem");
                values.Add(whole);
                if (entry.SupportsHalfDegree)
                {
                    options.Add("Add0.5");
                    values.Add(half);
                }
                break;
            }

            case ThirdPartyCommandKind.FanLevel:
                // 风速必须同时带 Quiet:0 / Tur:0，固件不做互斥
                options.Add("WdSpd");
                values.Add((int)Math.Clamp(command.Value, 0, 5));
                options.Add("Quiet");
                values.Add(0);
                options.Add("Tur");
                values.Add(0);
                break;

            default:
                throw new GreeProtocolException($"不支持的命令：{command.Kind}");
        }

        try
        {
            try
            {
                await _client.SendCommandAsync(entry, options, values);
            }
            catch (GreeProtocolException) when (command.Kind == ThirdPartyCommandKind.TargetTemp
                                                && entry.SupportsHalfDegree)
            {
                // 设备拒了带 Add0.5 的包：按整度重发一次，本次会话不再带该字段
                entry.SupportsHalfDegree = false;
                var retryOptions = new List<string> { "SetTem" };
                var retryValues = new List<object> { (int)Math.Floor(Math.Clamp(command.Value, 16, 30)) };
                await _client.SendCommandAsync(entry, retryOptions, retryValues);
            }
            entry.Failures = 0;
            ApplyOptimistic(entry, command);
            _lastReadAt[entry.Info.Mac] = 0;   // 下发后下一次轮询立刻回读，不等满 30 秒
        }
        catch (Exception ex) when (ex is TimeoutException or GreeProtocolException)
        {
            entry.Failures++;
            if (entry.Failures >= 2)
            {
                entry.Bound = false;
                entry.NextBindAtMs = Environment.TickCount64 + BackoffMs(entry.Failures);
            }
            throw new GreeProtocolException($"格力设备未响应：{ex.Message}");
        }
    }

    private async Task BindAsync(GreeEntry entry, CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (entry.NextBindAtMs > now)
            throw new GreeProtocolException("设备绑定退避中，稍后自动重试");

        ct.ThrowIfCancellationRequested();
        try
        {
            await _client.BindAsync(entry);
        }
        catch (GreeProtocolException)
        {
            entry.NextBindAtMs = now + BackoffMs(entry.Failures + 1);
            throw;
        }
    }

    /// <summary>绑定失败退避：5 秒起步翻倍，封顶 300 秒；永不放弃（设备拔电再上电会自动恢复）。</summary>
    private static long BackoffMs(int failures)
    {
        var seconds = Math.Min(300, 5 * (1 << Math.Clamp(failures - 1, 0, 6)));
        return seconds * 1000L;
    }

    private bool TryGetEntry(string deviceId, out GreeEntry entry)
    {
        entry = null!;
        // Hub 传进来的是去掉前缀的 MAC，但探针 / 手工调用可能带前缀，两种都认
        var raw = deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceId[Prefix.Length..]
            : deviceId;
        var mac = GreeClient.CanonicalMac(raw);
        if (mac.Length == 0 || !_entries.TryGetValue(mac, out var found)) return false;
        entry = found;
        return true;
    }

    private static DeviceSnapshot MapSnapshot(Dictionary<string, object?> values)
    {
        object? Get(string key) => values.TryGetValue(key, out var v) ? v : null;
        int? Int(string key) => Get(key) is { } v ? Convert.ToInt32(v) : null;
        bool? Bool(string key)
        {
            var raw = Int(key);
            return raw.HasValue ? raw.Value != 0 : null;
        }

        var setTem = Int("SetTem");
        var half = Bool("Add0.5") == true;
        double? target = setTem.HasValue ? setTem.Value + (half ? 0.5 : 0) : null;

        return new DeviceSnapshot
        {
            Online = true,
            Power = Bool("Pow"),
            Mode = Int("Mod"),
            TargetTemp = target,
            FanLevel = Int("WdSpd"),
            Quiet = Int("Quiet") is { } q ? q == 2 : null,
            Turbo = Bool("Tur"),
            Light = Bool("Lig"),
            Raw = values,
        };
    }

    /// <summary>下发成功后先按本地意图更新快照，界面不用等下一拍轮询才亮。</summary>
    private void ApplyOptimistic(GreeEntry entry, ThirdPartyCommand command)
    {
        var current = _snapshots.TryGetValue(entry.Info.Mac, out var s) ? s : new DeviceSnapshot();
        _snapshots[entry.Info.Mac] = new DeviceSnapshot
        {
            Online = true,
            Power = command.Kind == ThirdPartyCommandKind.Power ? command.Value >= 0.5 : current.Power,
            Mode = command.Kind == ThirdPartyCommandKind.Mode ? (int)Math.Round(command.Value) : current.Mode,
            TargetTemp = command.Kind == ThirdPartyCommandKind.TargetTemp ? command.Value : current.TargetTemp,
            FanLevel = command.Kind == ThirdPartyCommandKind.FanLevel ? (int)Math.Round(command.Value) : current.FanLevel,
            CurrentTemp = current.CurrentTemp,
            Quiet = current.Quiet,
            Turbo = current.Turbo,
            Light = current.Light,
            Raw = current.Raw,
        };
    }

    public void Dispose()
    {
        _client.Dispose();
        _scanGate.Dispose();
    }
}
