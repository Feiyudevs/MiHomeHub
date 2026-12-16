// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Services;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像头防火墙放行的全局状态：本进程里只在一处检查、只在一处执行放行。
/// 监控大屏的每一格、独立画面窗、桌面监控卡和详情页读的都是这一份结果——
/// 任意一处点了「一键放行」、管理员确认通过后，其余画面上的提示一起收起，失败停着的画面重新加载。
/// </summary>
internal static class CameraFirewallAllow
{
    private static readonly object Gate = new();
    private static bool _needAllow;
    private static bool _busy;
    private static int _version;
    private static Task<(bool ok, string error)>? _running;
    private static bool _autoTried;
    private static bool _autoChecking;
    private static long _lastNotifyAt;
    private static bool _notifiedOnce;

    /// <summary>当前是否要给画面挂「一键放行」。</summary>
    public static bool NeedAllow
    {
        get { lock (Gate) return _needAllow; }
    }

    /// <summary>正在等管理员确认：各处按钮一起置灰。</summary>
    public static bool Busy
    {
        get { lock (Gate) return _busy; }
    }

    /// <summary>要不要放行的状态变了；在 UI 线程上发出。</summary>
    public static event Action? Changed;

    /// <summary>放行办成了（管理员确认通过、规则已写入）；在 UI 线程上发出。</summary>
    public static event Action? Allowed;

    /// <summary>
    /// 重查一次要不要放行。
    /// <paramref name="offerOnFailure"/> 为 true 时按「防火墙开着、取流组件没有生效的放行规则」也挂提示；
    /// <paramref name="keepOffer"/> 只对严格检查有意义：已经因失败挂出的提示不因严格检查而收回。
    /// </summary>
    public static void Refresh(bool offerOnFailure, bool keepOffer = false)
    {
        if (!PlatformInfo.IsWindows) return;
        int version;
        lock (Gate) version = ++_version;

        _ = Task.Run(() =>
        {
            var r = CameraFirewallCheck.Probe(detectSuite: false);
            // 画面真打不开时才放宽：防火墙开着、当前这份取流组件没有生效的放行规则
            var offer = r.HasBlockRule || (r.Enabled && !r.HasAllowRule);
            var strict = r.HasBlockRule || (r.Enabled && r.OutboundBlocked && !r.HasAllowRule);
            Dispatcher.UIThread.Post(() =>
            {
                bool changed = false;
                lock (Gate)
                {
                    if (version != _version || _busy) return;
                    var need = offerOnFailure ? offer : strict || (keepOffer && _needAllow && offer);
                    if (need != _needAllow)
                    {
                        _needAllow = need;
                        changed = true;
                    }
                }
                if (changed) Changed?.Invoke();
            });
        });
    }

    /// <summary>
    /// 有一路画面在本机直连上失败了：重查要不要放行并挂出提示；
    /// 如果用户开着「仅允许局域网传输画面」、防火墙又没放行取流组件，就直接自动发起一次放行
    /// （每个进程只自动弹一次管理员确认，用户取消了还有画面上的「一键放行」兜底）。
    /// </summary>
    public static void NotifyLocalFailure()
    {
        if (!PlatformInfo.IsWindows) return;

        bool refresh;
        bool checkAuto;
        lock (Gate)
        {
            var now = Environment.TickCount64;
            refresh = !_needAllow && (!_notifiedOnce || now - _lastNotifyAt >= 2000);
            if (refresh)
            {
                _notifiedOnce = true;
                _lastNotifyAt = now;
            }
            checkAuto = !_autoTried && !_autoChecking;
            if (checkAuto) _autoChecking = true;
        }

        if (refresh) Refresh(offerOnFailure: true);
        if (!checkAuto) return;

        _ = Task.Run(() =>
        {
            var auto = CameraFirewallCheck.ShouldAutoAllowOnFailure();
            lock (Gate)
            {
                _autoChecking = false;
                if (!auto || _autoTried) return;
                _autoTried = true;
            }
            _ = AllowAsync();
        });
    }

    /// <summary>
    /// 走一次管理员确认把取流组件放行：同一时刻只跑一次，多处同时点也共用这一次。
    /// 成功就作废在途的旧检查、收起提示并通知所有画面重新加载。
    /// </summary>
    public static Task<(bool ok, string error)> AllowAsync()
    {
        lock (Gate)
        {
            if (_running != null) return _running;
            _busy = true;
            _running = RunAllowAsync();
            return _running;
        }
    }

    private static async Task<(bool ok, string error)> RunAllowAsync()
    {
        Dispatcher.UIThread.Post(() => Changed?.Invoke());
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                try { CameraGo2Rtc.EnsureBinary(); }
                catch (Exception ex) { return (false, ex.GetBaseException().Message); }
                var done = CameraFirewallCheck.TryAddAllowRules(
                    CameraGo2Rtc.ExePath, Environment.ProcessPath ?? "", out var message);
                return (done, message);
            }).ConfigureAwait(false);

            lock (Gate)
            {
                _busy = false;
                _running = null;
                if (ok)
                {
                    _version++;
                    _needAllow = false;
                }
            }
            Dispatcher.UIThread.Post(() =>
            {
                Changed?.Invoke();
                if (ok) Allowed?.Invoke();
            });
            return (ok, error);
        }
        catch (Exception ex)
        {
            lock (Gate)
            {
                _busy = false;
                _running = null;
            }
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
            return (false, ex.GetBaseException().Message);
        }
    }
}