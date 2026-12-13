// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 托盘「常用」清单持久化：%APPDATA%\Feiyu\MiHomeHub\tray-quick.json。
/// 只存标识的顺序（设备是卡片标识 did / did#siid，场景是 scene_id），实例每次按标识从主列表里认，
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

    /// <summary>落盘形状：设备与场景各一条有序标识清单。</summary>
    public sealed class Payload
    {
        [JsonPropertyName("devices")] public List<string> Devices { get; set; } = new();

        [JsonPropertyName("scenes")] public List<string> Scenes { get; set; } = new();
    }

    public static Payload Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Payload();
            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return new Payload();

            // 老版本只存设备、而且是裸数组：按设备清单读回来，场景从空开始
            if (text.TrimStart().StartsWith("["))
            {
                var legacy = JsonSerializer.Deserialize<List<string>>(text, Options) ?? new List<string>();
                return new Payload { Devices = legacy };
            }

            return JsonSerializer.Deserialize<Payload>(text, Options) ?? new Payload();
        }
        catch
        {
            // 文件损坏时静默回落空清单：常用卡本来就是「随手加」的东西，不能因此起不来
            return new Payload();
        }
    }

    public static void Save(List<string> deviceKeys, List<string> sceneIds)
    {
        try
        {
            var payload = JsonSerializer.Serialize(
                new Payload { Devices = deviceKeys, Scenes = sceneIds }, Options);
            // 写盘出 UI 线程：勾选只改内存，落盘不卡界面
            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(FilePath, payload);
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
