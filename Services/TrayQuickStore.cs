// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>托盘常用卡的一个自定义分组：Id 只存本机（合并备份时按 Id 认），Name 是页签文案。</summary>
public sealed class TrayQuickGroup
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>
/// 托盘「常用」清单持久化：%APPDATA%\Feiyu\MiHomeHub\tray-quick.json。
/// 只存标识的顺序（设备是卡片标识 did / did#siid，场景是 scene_id）与分组归属，实例每次按标识从主列表里认，
/// 切家庭 / 刷新后不会把已经不在的设备或场景留在卡上。
/// </summary>
public static class TrayQuickStore
{
    private static readonly string Dir = AppPaths.ConfigDir;
    private static readonly string FilePath = Path.Combine(Dir, "tray-quick.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>落盘形状：设备 / 场景各一条有序标识清单，另带分组清单与各自的归属表。</summary>
    public sealed class Payload
    {
        [JsonPropertyName("devices")] public List<string> Devices { get; set; } = new();

        [JsonPropertyName("scenes")] public List<string> Scenes { get; set; } = new();

        [JsonPropertyName("groups")] public List<TrayQuickGroup> Groups { get; set; } = new();

        /// <summary>设备卡片标识 → 分组 Id；没写的就在「全部」里，不单独算一组。</summary>
        [JsonPropertyName("deviceGroups")] public Dictionary<string, string> DeviceGroups { get; set; } = new();

        /// <summary>场景 Id → 分组 Id。</summary>
        [JsonPropertyName("sceneGroups")] public Dictionary<string, string> SceneGroups { get; set; } = new();
    }

    public static Payload Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Payload();
            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return new Payload();

            // 老版本只存设备、而且是裸数组：按设备清单读回来，场景与分组从空开始
            if (text.TrimStart().StartsWith("["))
            {
                var legacy = JsonSerializer.Deserialize<List<string>>(text, Options) ?? new List<string>();
                return new Payload { Devices = legacy };
            }

            var payload = JsonSerializer.Deserialize<Payload>(text, Options) ?? new Payload();
            payload.Devices ??= new List<string>();
            payload.Scenes ??= new List<string>();
            payload.Groups ??= new List<TrayQuickGroup>();
            payload.DeviceGroups ??= new Dictionary<string, string>();
            payload.SceneGroups ??= new Dictionary<string, string>();
            return payload;
        }
        catch
        {
            // 文件损坏时静默回落空清单：常用卡本来就是「随手加」的东西，不能因此起不来
            return new Payload();
        }
    }

    public static void Save(List<string> deviceKeys, List<string> sceneIds,
        List<TrayQuickGroup> groups,
        Dictionary<string, string> deviceGroups, Dictionary<string, string> sceneGroups)
    {
        try
        {
            // 在调用线程先做一份快照再序列化：写盘走后台，期间界面继续勾选也不会改到已序列化的内容
            var payload = new Payload
            {
                Devices = deviceKeys.ToList(),
                Scenes = sceneIds.ToList(),
                Groups = groups.Select(g => new TrayQuickGroup { Id = g.Id, Name = g.Name }).ToList(),
                DeviceGroups = new Dictionary<string, string>(deviceGroups),
                SceneGroups = new Dictionary<string, string>(sceneGroups),
            };
            var json = JsonSerializer.Serialize(payload, Options);
            // 写盘出 UI 线程：勾选只改内存，落盘不卡界面
            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(FilePath, json);
                }
                catch
                {
                    // 写失败不影响本次运行
                }
            });
        }
        catch
        {
            // 序列化失败忽略
        }
    }
}
