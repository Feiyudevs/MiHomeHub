// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 打开一路实时画面：桌面监控卡和详情抽屉都走这里。
///
/// 画面源第一次去和摄像机握手时常有一次失败（返回 500，body 是「streams: …」），
/// 隔一两秒再开就好了；连续几次都开不出来，说明画面源里这一路的会话已经握死，
/// 这时把画面源重启一次（别处没在播才动），再试最后一次。
/// </summary>
public static class CameraStreamOpener
{
    private const int Attempts = 3;

    /// <param name="did">要打开的摄像机</param>
    /// <param name="log">过程写进应用内日志，排查时能看到每一步的真实原因</param>
    public static CameraVideoDecoder? Open(string did, Action<string>? log, out string error)
    {
        error = "";
        var lastRaw = "";

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var url = $"{CameraGo2Rtc.BaseUrl}/api/stream.mp4?src={Uri.EscapeDataString(did)}";
            var decoder = new CameraVideoDecoder(url);
            if (decoder.Open(out error)) return decoder;

            decoder.Dispose();
            lastRaw = error;
            log?.Invoke($"第 {attempt} 次打开画面失败：{error}");
            if (attempt == Attempts) break;

            // 前两次歇一下再开；第二次失败后判断是不是画面源那头握死了，能清就清掉
            if (attempt == Attempts - 1 && IsHandshakeFailure(error))
            {
                if (CameraGo2Rtc.ResetIfIdleAsync(did).GetAwaiter().GetResult())
                {
                    log?.Invoke("已重启内置画面源，准备再试一次");
                    continue;
                }
            }

            Thread.Sleep(1000);
        }

        error = Friendly(lastRaw);
        return null;
    }

    /// <summary>画面源自己把这一路拒了（5xx），不是编码/解码的问题。</summary>
    private static bool IsHandshakeFailure(string error)
    {
        if (error.Contains("画面源返回 5", StringComparison.Ordinal)) return true;
        return error.Contains("Response status code does not indicate success: 5", StringComparison.Ordinal);
    }

    /// <summary>界面上别甩一串英文状态码：说清楚是摄像机没响应，以及现在能做什么。</summary>
    private static string Friendly(string error)
    {
        if (!IsHandshakeFailure(error)) return error;

        // 响应体里「pop buffer is full」是画面源和摄像机的 P2P 通道卡住，
        // 其余多半是摄像机这次没答话（离线、地址变了、同时只允许一条连接）
        var hint = error.Contains("pop buffer", StringComparison.OrdinalIgnoreCase)
            ? "摄像机的画面通道卡住了"
            : "摄像机这次没有应答";

        return $"{hint}，已自动重试 {Attempts} 次仍未成功。稍后再点一次播放；" +
               "还是不行就在米家里打开一次这台设备，让它重新连上网后再回来。";
    }
}
