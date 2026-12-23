// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 独立播放窗里的「保存的视角」：四角按钮弹出底部一行，点一下把云台转回保存的角度。
/// 只跟着云台方向键出现（Visible 绑定云台开关 + 画面在播），换设备、停流、手动按方向键都会取消当前转动。
/// </summary>
public partial class CameraViewpointsVm : ObservableObject
{
    private readonly CameraPtzPad _ptz;
    private readonly Action<string>? _log;
    private readonly Func<WriteableBitmap?>? _getFrame;
    private string _did = "";
    private CancellationTokenSource? _aimCts;
    private DispatcherTimer? _statusTimer;

    public ObservableCollection<CameraViewpointItem> Items { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBar))]
    private bool _open;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _busy;

    /// <summary>底部这一行只在「云台方向键可见」且用户点开四角按钮后出现。</summary>
    public bool ShowBar => Open && _ptz.Visible;

    public bool CanSave => !Busy && _ptz.Visible && _did.Length > 0;

    public CameraViewpointsVm(CameraPtzPad ptz, Action<string>? log = null, Func<WriteableBitmap?>? getFrame = null)
    {
        _ptz = ptz;
        _log = log;
        _getFrame = getFrame;
        _ptz.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(CameraPtzPad.Visible)) return;
            if (!_ptz.Visible)
            {
                Open = false;
                CancelAim();
            }
            OnPropertyChanged(nameof(ShowBar));
            OnPropertyChanged(nameof(CanSave));
        };
        _ptz.ManualMove = () =>
        {
            if (_aimCts != null) CancelAim();
        };
    }

    /// <summary>换设备（或重新打开）时调用：停掉上一台的转动，按 did 重新读保存的视角。</summary>
    public void Configure(MijiaDevice? device)
    {
        CancelAim();
        _did = device?.Did ?? "";
        Open = false;
        Status = "";
        Busy = false;
        ClearItems();
        if (_did.Length > 0)
        {
            foreach (var v in AppSettingsStore.GetCameraViewpoints(_did))
                Items.Add(new CameraViewpointItem(v.Angle, v.Elevation, v.Thumb));
        }
        OnPropertyChanged(nameof(ShowBar));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>点四角按钮：展开 / 收起底部那一行。</summary>
    public void Toggle()
    {
        if (!_ptz.Visible) return;
        Open = !Open;
        if (Open) ShowStatus("");
    }

    /// <summary>读一次当前角度并记下来；和已有视角几乎重合时不重复加。顺手把当前画面压成示例缩略图。</summary>
    public async Task SaveAsync()
    {
        if (!CanSave) return;
        var did = _did;
        Busy = true;
        ShowStatus("正在读取当前角度…");
        try
        {
            var (pos, error) = await CameraGo2Rtc.ReadPtzPositionAsync(_ptz.Source, 900).ConfigureAwait(true);
            if (did != _did) return;
            if (pos == null)
            {
                ShowStatus(error ?? "读取云台角度失败");
                return;
            }

            var angle = pos.Value.Angle;
            var elevation = pos.Value.Elevation;
            var same = Items.FirstOrDefault(i =>
                Math.Abs(i.Angle - angle) <= 1.3 && Math.Abs(i.Elevation - elevation) <= 2.0);
            if (same != null)
            {
                var newThumb = CameraViewpointThumbs.Save(_getFrame?.Invoke(), _log);
                if (newThumb.Length > 0)
                {
                    var oldThumb = same.Thumb;
                    same.SetThumb(newThumb);
                    if (oldThumb.Length > 0 && oldThumb != newThumb) CameraViewpointThumbs.Delete(oldThumb);
                }
                same.Angle = angle;
                same.Elevation = elevation;
                Persist();
                Open = true;
                ShowStatus($"这个视角已经存过了（{same.Label}）");
                return;
            }

            if (Items.Count >= 6)
            {
                ShowStatus("最多保存 6 个视角，先删掉一个");
                return;
            }

            var thumb = CameraViewpointThumbs.Save(_getFrame?.Invoke(), _log);
            var item = new CameraViewpointItem(angle, elevation, thumb);
            Items.Add(item);
            Persist();
            Open = true;
            ShowStatus($"已保存 {item.Label}");
            _log?.Invoke($"云台视角已保存：{item.Label}");
        }
        catch (Exception ex)
        {
            ShowStatus("保存视角失败：" + ex.GetBaseException().Message);
        }
        finally
        {
            if (did == _did) Busy = false;
        }
    }

    /// <summary>点一个已保存的视角：闭环转到它的角度，转完就把提示收掉。</summary>
    public async Task GotoAsync(CameraViewpointItem item)
    {
        if (Busy || !_ptz.Visible || _did.Length == 0) return;
        CancelAim();
        var did = _did;
        var cts = new CancellationTokenSource();
        _aimCts = cts;
        Busy = true;
        ShowStatus($"正在转到 {item.Label}…");
        // 进度是通过 Dispatcher.Post 排进 UI 队列的：转完时可能还有一条晚到的「正在转动」排在后面，
        // 用 finished 拦住它，否则刚收掉的提示又会被它重新挂回来（而且进度提示不自动消失）。
        var finished = 0;

        try
        {
            var error = await CameraPtzAim.MoveToAsync(_ptz.Source, item.Angle, item.Elevation, (angle, elevation) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref finished) != 0 || cts.IsCancellationRequested || did != _did
                        || !ReferenceEquals(_aimCts, cts)) return;
                    ShowStatus($"正在转动… {Math.Round(angle):F0}° · {Math.Round(elevation):F0}°", 0);
                });
            }, cts.Token).ConfigureAwait(true);

            Interlocked.Exchange(ref finished, 1);
            if (cts.IsCancellationRequested || did != _did) return;
            // 成功转完直接清空提示，不留「正在转 / 已转到」；只有失败才留原因
            ShowStatus(error == null ? "" : $"转动失败：{error}");
            _log?.Invoke(error == null ? $"云台已转到视角 {item.Label}" : $"云台转到视角失败：{error}");
            if (error == null && item.Thumb.Length == 0)
            {
                // 老数据没带示例图：转到这儿时顺手补一张，下次拉开列表就能看到
                var backfill = CameraViewpointThumbs.Save(_getFrame?.Invoke(), _log);
                if (backfill.Length > 0)
                {
                    item.SetThumb(backfill);
                    Persist();
                }
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref finished, 1);
            if (did == _did) ShowStatus("");
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref finished, 1);
            if (did == _did) ShowStatus("转动失败：" + ex.GetBaseException().Message);
        }
        finally
        {
            if (ReferenceEquals(_aimCts, cts))
            {
                _aimCts = null;
                if (did == _did) Busy = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>删掉一个保存的视角，连示例图一起删。</summary>
    public void Delete(CameraViewpointItem item)
    {
        if (!Items.Remove(item)) return;
        var thumb = item.Thumb;
        item.ClearThumb();
        if (thumb.Length > 0) CameraViewpointThumbs.Delete(thumb);
        Persist();
        ShowStatus($"已删除 {item.Label}");
    }

    /// <summary>取消正在进行的自动转动（停流、换设备、手动按方向键）。</summary>
    public void CancelAim()
    {
        var cts = _aimCts;
        _aimCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* 已释放的 CTS 取消失败无所谓 */ }
            Busy = false;
        }
        else if (_did.Length == 0)
        {
            Busy = false;
        }
    }

    private void ClearItems()
    {
        foreach (var item in Items) item.ClearThumb();
        Items.Clear();
    }

    private void Persist()
    {
        if (_did.Length == 0) return;
        AppSettingsStore.SetCameraViewpoints(_did,
            Items.Select(i => new CameraViewpoint { Angle = i.Angle, Elevation = i.Elevation, Thumb = i.Thumb }));
    }

    private void ShowStatus(string text, int clearMs = 4000)
    {
        _statusTimer?.Stop();
        _statusTimer = null;
        Status = text;
        if (text.Length == 0 || clearMs <= 0) return;
        _statusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(clearMs), DispatcherPriority.Normal, (_, _) =>
        {
            _statusTimer?.Stop();
            _statusTimer = null;
            if (_aimCts == null) Status = "";
        });
        _statusTimer.Start();
    }
}

/// <summary>底部一行里的一枚角度胶囊，带一张压缩过的当前画面当示例图。</summary>
public sealed partial class CameraViewpointItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    private double _angle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    private double _elevation;

    [ObservableProperty]
    private Bitmap? _thumbnail;

    public string Thumb { get; private set; }

    public CameraViewpointItem(double angle, double elevation, string thumb = "")
    {
        _angle = angle;
        _elevation = elevation;
        Thumb = string.IsNullOrWhiteSpace(thumb) ? "" : Path.GetFileName(thumb);
        Thumbnail = CameraViewpointThumbs.Load(Thumb);
    }

    public string Label => $"{Math.Round(Angle):F0}° · {Math.Round(Elevation):F0}°";

    public void SetThumb(string thumb)
    {
        Thumb = string.IsNullOrWhiteSpace(thumb) ? "" : Path.GetFileName(thumb);
        Thumbnail = CameraViewpointThumbs.Load(Thumb);
    }

    public void ClearThumb()
    {
        Thumbnail = null;
    }
}