// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace MiHomeHub.Models;

/// <summary>
/// 用户保存的一个云台视角：直接记设备回传的原始角度，转回去时按这条闭环纠偏。
/// Thumb 是示例截图在 camera-viewpoints 目录里的文件名（压缩后的 JPEG）。
/// </summary>
public sealed class CameraViewpoint
{
    [JsonPropertyName("angle")] public double Angle { get; set; }
    [JsonPropertyName("elevation")] public double Elevation { get; set; }
    [JsonPropertyName("thumb")] public string Thumb { get; set; } = "";
}