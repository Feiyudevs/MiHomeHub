// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MiHomeHub.FloorPlan;

namespace MiHomeHub.Services;

/// <summary>
/// 户型 3D 网页产物：构建时以 EmbeddedResource 装进 exe，首次使用时解到本机缓存目录。
/// 目录名带内容哈希，前端重新构建后不会读到旧页面；解压一次后后续启动直接复用。
/// </summary>
public static class FloorPlanWebAssets
{
    private const string Prefix = "web3d/";
    private static string? _cachedDirectory;

    /// <summary>确保网页文件已经解压，返回 index.html 所在目录。</summary>
    public static string EnsureExtracted()
    {
        if (_cachedDirectory is not null && Directory.Exists(_cachedDirectory)) return _cachedDirectory;

        var assembly = Assembly.GetExecutingAssembly();
        var names = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
                           name.StartsWith("web3d\\", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (names.Length == 0)
            throw new InvalidOperationException("程序集里没有户型 3D 网页资源，请先构建 web3d。");

        var hash = ComputeHash(assembly, names);
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Feiyu",
            "MiHomeHub",
            "FloorPlan3D",
            hash);
        var stamp = Path.Combine(directory, ".ready");

        if (!File.Exists(stamp))
        {
            Directory.CreateDirectory(directory);
            foreach (var name in names)
            {
                var relative = name[Prefix.Length..].Replace('\\', '/');
                var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                var folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                using var source = assembly.GetManifestResourceStream(name)
                                   ?? throw new InvalidOperationException($"读不到网页资源 {name}");
                using var target = File.Create(path);
                source.CopyTo(target);
            }

            File.WriteAllText(stamp, DateTime.UtcNow.ToString("O"));
        }

        _cachedDirectory = directory;
        return directory;
    }

    /// <summary>把当前选中的户型写到网页目录，页面通过 ?plan=plan.current.json 读取。</summary>
    public static string WriteCurrentPlan(FloorPlanDocument document, string assetsDirectory)
    {
        var path = Path.Combine(assetsDirectory, "plan.current.json");
        File.WriteAllText(path, document.ToJson());
        return path;
    }

    private static string ComputeHash(Assembly assembly, string[] names)
    {
        using var sha = SHA256.Create();
        var buffer = new byte[81920];
        foreach (var name in names)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);

            using var stream = assembly.GetManifestResourceStream(name) ?? Stream.Null;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                sha.TransformBlock(buffer, 0, read, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant()[..12];
    }
}
