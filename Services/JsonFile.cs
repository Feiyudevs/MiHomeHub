// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MiHomeHub.Services;

/// <summary>
/// JSON 数据文件的统一落盘入口：先写同目录临时文件、再原子替换原文件，
/// 写到一半崩溃 / 断电不会留下半截 JSON；替换被占用时短暂重试（杀毒、索引器偶发锁文件）。
/// 临时文件名带随机后缀，同一文件的两次落盘并发时互不踩临时文件。
/// </summary>
public static class JsonFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int RetryCount = 4;
    private const int RetryDelayMs = 30;

    /// <summary>原子写入文本；失败抛异常，由调用方决定是否吞掉。</summary>
    public static void WriteAllText(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("写入路径不能为空", nameof(path));

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, Utf8NoBom);
            ReplaceWithRetry(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>原子写入文本，失败返回 false 不抛异常（后台落盘 / 不影响主流程的场景）。</summary>
    public static bool TryWriteAllText(string path, string content)
    {
        try
        {
            WriteAllText(path, content);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>序列化为 JSON 后原子写入；失败抛异常。</summary>
    public static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        => WriteAllText(path, JsonSerializer.Serialize(value, options));

    /// <summary>序列化为 JSON 后原子写入；失败返回 false。</summary>
    public static bool TryWriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        try
        {
            WriteJson(path, value, options);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取文本；文件不存在或读失败返回 null。</summary>
    public static string? TryReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ReplaceWithRetry(string temp, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < RetryCount)
            {
                Thread.Sleep(RetryDelayMs * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < RetryCount)
            {
                Thread.Sleep(RetryDelayMs * (attempt + 1));
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件删不掉就留给系统清理，不影响这次结果
        }
    }
}