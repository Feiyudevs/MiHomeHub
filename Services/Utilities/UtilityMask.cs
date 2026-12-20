// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.Utilities;

/// <summary>账单界面展示时的敏感信息脱敏：姓名、户号、地址与登录账号都不原样露出。</summary>
public static class UtilityMask
{
    public static string Name(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Length == 1) return text + "*";
        return text[..1] + new string('*', text.Length - 1);
    }

    public static string Number(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Length <= 4) return new string('*', text.Length);
        if (text.Length <= 8) return text[..2] + "****" + text[^2..];
        return text[..4] + "****" + text[^4..];
    }

    public static string Address(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Length <= 4) return new string('*', text.Length);
        var keep = Math.Min(6, text.Length / 2);
        return text[..keep] + "****";
    }

    public static string Account(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        var at = text.IndexOf('@');
        if (at > 0)
        {
            var head = text[..at];
            return (head.Length <= 2 ? head[..1] + "*" : head[..2] + "***") + text[at..];
        }
        if (text.Length >= 7)
            return text[..3] + "****" + text[^4..];
        if (text.Length >= 3)
            return text[..1] + "***" + text[^1..];
        return text[..1] + "*";
    }

    /// <summary>错误提示里偶尔会带完整户号，按已脱敏后的户号替换掉。</summary>
    public static string? ScrubNumber(string? text, string? rawNumber)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var raw = (rawNumber ?? "").Trim();
        if (raw.Length == 0 || !text.Contains(raw, StringComparison.Ordinal)) return text;
        return text.Replace(raw, Number(raw), StringComparison.Ordinal);
    }
}