// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace MiHomeHub.Models;

/// <summary>
/// 本机记住的一个米家账号：凭证 + 名片 + 上次使用时间。
/// 整份列表由 <see cref="Services.AccountStore"/> 加密落在 data/accounts.json；
/// 当前生效的那份仍单独存 auth.json，两边内容在登录 / 切换 / 刷新时同步。
/// </summary>
public class AccountRecord
{
    /// <summary>账号 uid，与 <see cref="AuthData.UserId"/> 一致，用作列表里的唯一键。</summary>
    [JsonPropertyName("uid")] public string Uid { get; set; } = "";

    /// <summary>米家昵称；名片还没取回来时为空，界面回落到「米家账号」。</summary>
    [JsonPropertyName("nick")] public string NickName { get; set; } = "";

    /// <summary>头像直链；头像原图另按 uid 缓存在 data/avatar。</summary>
    [JsonPropertyName("avatar")] public string AvatarUrl { get; set; } = "";

    /// <summary>上次使用时间（Unix 毫秒）：账号列表按它倒序，最近用过的排最前。</summary>
    [JsonPropertyName("savedAt")] public long SavedAt { get; set; }

    [JsonPropertyName("auth")] public AuthData Auth { get; set; } = new();
}
