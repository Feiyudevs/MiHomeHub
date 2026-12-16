// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MiHomeHub.Services;

/// <summary>
/// 隐私锁定密码：只落 PBKDF2 派生出的盐与哈希，不存明文；整段再交给 <see cref="SecretStore"/>
/// （Windows DPAPI / macOS 本机密钥）保护一层，换机或拷贝文件都解不开。
/// <para>
/// 有密码 = 隐私锁定开启，没有单独的开关字段：用户「关闭隐私锁定」就是删掉这条记录，
/// 不会出现「开关开着但没有密码」这种锁死自己的状态。
/// </para>
/// </summary>
public static class PrivacyLockStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.ConfigDir, "privacy-lock.json");

    /// <summary>PBKDF2 迭代次数：锁屏是低频操作，多点开销换更高的离线爆破成本。</summary>
    private const int DefaultIterations = 200_000;

    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    /// <summary>最短 / 最长密码长度（按字符算，中文也算一个）。</summary>
    public const int MinLength = 4;
    public const int MaxLength = 32;

    private sealed class Record
    {
        public int Version { get; set; } = 1;
        public int Iterations { get; set; } = DefaultIterations;
        public string Salt { get; set; } = "";
        public string Hash { get; set; } = "";
    }

    private static Record? _record;

    /// <summary>是不是已经设过密码（= 隐私锁定开着）。</summary>
    public static bool IsConfigured => _record is not null;

    /// <summary>启动时读一次；文件损坏 / 解不开都按「没设过」处理，不让启动被一条坏配置拦住。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                _record = null;
                return;
            }

            var text = File.ReadAllText(FilePath, Encoding.UTF8).Trim();
            if (text.Length == 0)
            {
                _record = null;
                return;
            }

            if (SecretStore.IsProtected(text)) text = SecretStore.Unprotect(text) ?? "";
            if (text.Length == 0)
            {
                _record = null;
                return;
            }

            var record = JsonSerializer.Deserialize<Record>(text);
            if (record is null || string.IsNullOrEmpty(record.Salt) || string.IsNullOrEmpty(record.Hash))
            {
                _record = null;
                return;
            }

            _record = record;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"privacy-lock load failed: {ex.GetType().Name}: {ex.Message}");
            _record = null;
        }
    }

    /// <summary>设置 / 修改密码。长度不合规返回 false，调用方负责提示。</summary>
    public static bool SetPassword(string password)
    {
        if (!IsAcceptable(password)) return false;

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, DefaultIterations);
        var record = new Record
        {
            Salt = Convert.ToBase64String(salt),
            Hash = Convert.ToBase64String(hash),
        };

        if (!Write(record)) return false;
        _record = record;
        return true;
    }

    /// <summary>校验密码；没设过密码时永远返回 false。</summary>
    public static bool Verify(string password)
    {
        if (_record is null || string.IsNullOrEmpty(password)) return false;

        try
        {
            var salt = Convert.FromBase64String(_record.Salt);
            var expected = Convert.FromBase64String(_record.Hash);
            var actual = Derive(password, salt, _record.Iterations <= 0 ? DefaultIterations : _record.Iterations);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>关闭隐私锁定：删掉记录（连同文件）。写盘失败也不保留内存里的旧密码。</summary>
    public static void Clear()
    {
        _record = null;
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"privacy-lock clear failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>密码长度是否合规（调用方用来给出具体提示）。</summary>
    public static bool IsAcceptable(string? password) =>
        password is { Length: >= MinLength and <= MaxLength };

    private static bool Write(Record record)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            var json = JsonSerializer.Serialize(record);
            // 先保护再落盘；本机保护不可用时退回只存哈希 —— 里面本来就没有明文密码
            var payload = SecretStore.Protect(json) ?? json;
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, payload, Encoding.UTF8);
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"privacy-lock write failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
}
