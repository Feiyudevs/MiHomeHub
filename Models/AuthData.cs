// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace MiHomeHub.Models;

/// <summary>登录凭证，持久化到 %APPDATA%/Feiyu/MiHomeHub/auth.json。
/// Windows 用 DPAPI 加密、macOS 用本机密钥派生的 AES-256-GCM 加密（都不落明文）。</summary>
public class AuthData
{
    [JsonPropertyName("ssecurity")] public string SSecurity { get; set; } = "";
    [JsonPropertyName("userId")] public string UserId { get; set; } = "";
    [JsonPropertyName("cUserId")] public string CUserId { get; set; } = "";
    [JsonPropertyName("serviceToken")] public string ServiceToken { get; set; } = "";
    [JsonPropertyName("passToken")] public string PassToken { get; set; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("ua")] public string UA { get; set; } = "";
    [JsonPropertyName("pass_o")] public string PassO { get; set; } = "";
    [JsonPropertyName("expireTime")] public long ExpireTime { get; set; }

    /// <summary>复制一份凭证：多账号列表存的是快照，后续换 token 不能把列表里那份也改掉。</summary>
    public AuthData Clone() => (AuthData)MemberwiseClone();
}
