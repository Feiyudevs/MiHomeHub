// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 每一路播放器一个：按节流节奏问画面源「这台是不是局域网在传」，变了才通知一次。
/// 查询在后台线程跑，不卡解码；结果交给构造时给的回调（主人负责回到界面线程）。
/// </summary>
public sealed class CameraLanProbe
{
    private readonly Action<bool> _onChanged;
    private int _busy;
    private DateTime _next = DateTime.MinValue;
    private bool _value;
    private bool _hasResult;

    public bool Value => _value;

    public CameraLanProbe(Action<bool> onChanged)
    {
        _onChanged = onChanged;
    }

    /// <summary>解码循环里每帧调一下：第一次立刻查，之后最多 10 秒查一次，上一次没回来就跳过。</summary>
    public void Tick(string did, string? localIp, bool secondLens = false, bool pinnedFirst = false,
        bool pinnedSecond = false)
    {
        if (DateTime.UtcNow < _next) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _next = DateTime.UtcNow.AddSeconds(10);

        _ = Task.Run(() =>
        {
            var lan = false;
            try { lan = CameraGo2Rtc.IsLanAsync(did, localIp, secondLens, pinnedFirst: pinnedFirst, pinnedSecond: pinnedSecond).GetAwaiter().GetResult(); }
            catch { lan = false; }
            finally { Interlocked.Exchange(ref _busy, 0); }

            // 云端也是 false，和初始值相同：首轮结果必须回报一次，标签才知道该挂哪边
            var changed = !_hasResult || lan != _value;
            _hasResult = true;
            if (!changed) return;
            _value = lan;
            try { _onChanged(lan); }
            catch
            {
                // 界面那边收不到不影响这边
            }
        });
    }

    /// <summary>流停了：值归零，下次重新查；标签由主人自己收掉。</summary>
    public void Reset()
    {
        _value = false;
        _hasResult = false;
        _next = DateTime.MinValue;
    }
}
