// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像头取流的失败记录：每次打开、每次自动重试都落一行。
/// 用户再来反馈「监控打不开」时，让他把
/// %APPDATA%\Feiyu\MiHomeHub\camera\camera.log 发过来，就能看到画面源的原始报错。
/// 只记设备编号和报错原文；取流地址里的账号是 ***，不会被写进来。
/// </summary>
internal static class CameraOpenLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();

    private static string FilePath => System.IO.Path.Combine(AppPaths.Dir, "camera", "camera.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                var path = FilePath;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

                // 单文件最多留 512 KB：这是排障线索，不该长成一个吃硬盘的日志
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) info.Delete();

                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch
            {
                // 日志写不进去不能影响播放
            }
        }
    }
}
