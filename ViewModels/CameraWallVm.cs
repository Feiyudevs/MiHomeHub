// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 监控大屏：把当前家庭的摄像头一路一格铺开，一屏看全。
/// <para>
/// 每格复用单路独立窗那套 <see cref="CameraPlayerVm"/>（同一份取流 / 解码 / 声音），
/// 格子里自己静音、自己停；状态按 did 记在本机，下次打开大屏还是上次的样子。
/// 宫格由 <see cref="Controls.CameraWallGrid"/> 自适应：每格保持 16:9，台数多了自动多排一列。
/// </para>
/// 这台窗口同时只开一个，入口在首页「监控」统计卡。
/// </summary>
public partial class CameraWallVm : ObservableObject
{
    private readonly MainViewModel _main;
    private bool _disposed;

    public CameraWallVm(MainViewModel main)
    {
        _main = main;
        Rebuild();
        _main.DevicesReloaded += OnDevicesReloaded;
        // 同一个摄像头的单路独立窗开 / 关：大屏这格让位 / 接回来，别解两路
        CameraPlayerHost.Changed += OnPlayerWindowChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        // 一屏都在「正在连接」多半是取流组件真被拦着：进大屏就先对一次，不用等每一格都失败
        RefreshFirewallAllow();
    }

    /// <summary>一屏里的每一路；顺序按用户在「布局」里排的，没排过的按「在线优先、再按名称」接在后面。</summary>
    public ObservableCollection<CameraWallTileVm> Tiles { get; } = new();

    /// <summary>「布局」弹窗里的行：一路一行，拖着换位置、开关决定上不上屏。</summary>
    public ObservableCollection<CameraWallLayoutItemVm> LayoutItems { get; } = new();

    /// <summary>标题下面那行：几台、几路在播、几台离线。</summary>
    [ObservableProperty] private string _subtitle = "";

    [ObservableProperty] private bool _hasTiles;

    /// <summary>屏上一格都没有时那句说明：真没摄像头，还是全被收起了。</summary>
    [ObservableProperty] private string _emptyText = "家里还没有识别到摄像头";

    // ===== 布局（顺序 / 显隐）=====

    /// <summary>「布局」弹窗开着没有。</summary>
    [ObservableProperty] private bool _isLayoutOpen;

    /// <summary>没有摄像头可排时，弹窗里留一句说明。</summary>
    [ObservableProperty] private bool _isLayoutEmpty = true;

    // ===== 防火墙放行 =====

    /// <summary>防火墙里有规则真拦着取流组件：一屏都连不上，顶上给一条提示带一键放行。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFirewallNotice))]
    private bool _firewallNeedAllow;

    [ObservableProperty] private bool _firewallBusy;

    /// <summary>提示条下面那行：不在放行流程里就给默认说明，放行中 / 失败才换成实际结果。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirewallHint))]
    private string _firewallMessage = "";

    public bool ShowFirewallNotice => FirewallNeedAllow;

    /// <summary>大屏判断需要放行：把每一格失败时的「放行」一起挂出来 / 收起。</summary>
    partial void OnFirewallNeedAllowChanged(bool value)
    {
        foreach (var tile in Tiles) tile.FirewallAllowOffered = value;
    }

    /// <summary>等管理员确认期间，每一格的放行键一起置灰。</summary>
    partial void OnFirewallBusyChanged(bool value)
    {
        foreach (var tile in Tiles) tile.FirewallBusy = value;
    }

    /// <summary>提示条下面那行：不在放行流程里就给默认说明，放行中 / 失败才换成实际结果。</summary>
    public string FirewallHint => FirewallMessage.Length > 0
        ? FirewallMessage
        : "放行后这一屏会自动重连；被第三方安全软件拦着的，还得在它那里单独放行。";

    private int _firewallCheckVersion;
    private long _firewallFailureCheckedAt;
    private bool _firewallFailureCheckedOnce;

    /// <summary>
    /// 格子因为取流失败停在提示上时再看一次：大屏开着之后才改防火墙、或者一开始没拦后来拦上的，
    /// 也能自己把放行入口挂出来。第一次失败一定查——进大屏时那次严格检查可能刚跑过，
    /// 不能被 3 秒节流挡掉；之后一屏同时掉线不会把检查打成一串。
    /// </summary>
    private void RefreshFirewallAllowOnTileFailure()
    {
        if (!PlatformInfo.IsWindows || FirewallNeedAllow) return;
        // 只有局域网直连那一路才可能是本机防火墙拦的：远端走云端打洞 / 中继，是出站连接，
        // 普通电脑出站默认就放行，本机防火墙管不到——这时候再挂「一键放行」只会把人引去白折腾。
        if (!AnyFailingTileOnLan()) return;
        if (_firewallFailureCheckedOnce &&
            Environment.TickCount64 - _firewallFailureCheckedAt < 3000) return;
        _firewallFailureCheckedOnce = true;
        _firewallFailureCheckedAt = Environment.TickCount64;
        RefreshFirewallAllow(offerOnFailure: true);
    }

    /// <summary>依据本次连接的实际线路判断，远程失败和门锁验证错误都不提示放行。</summary>
    private bool AnyFailingTileOnLan() => Tiles.Any(tile => tile.HasLocalFailure);

    /// <summary>后台查一次要不要放行；带版本号，放行成功后晚到的旧结果不会把提示又挂回来。</summary>
    /// <param name="offerOnFailure">
    /// 取流失败后放宽到「防火墙开着、取流组件没有放行规则」就挂出按钮；
    /// 进大屏时的常驻检查仍只认明确被拦，避免没坏的时候也顶着一条提示。
    /// </param>
    private void RefreshFirewallAllow(bool offerOnFailure = false)
    {
        if (!PlatformInfo.IsWindows) return;
        var version = ++_firewallCheckVersion;
        _ = Task.Run(() =>
        {
            var need = offerOnFailure
                ? CameraFirewallCheck.ShouldOfferOnFailure()
                : CameraFirewallCheck.NeedsAllow();
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && version == _firewallCheckVersion)
                    FirewallNeedAllow = need && (!offerOnFailure || AnyFailingTileOnLan());
            });
        });
    }

    /// <summary>
    /// 失败时挂出来的放行提示，等屏上没有在线格子还在失败时收回：
    /// 可能只是那一路自己缓过来了，没必要一直顶着。真被拦着的会由严格检查重新挂回来。
    /// </summary>
    private void RecheckFirewallAfterRecovery()
    {
        if (!FirewallNeedAllow) return;
        if (AnyFailingTileOnLan()) return;
        RefreshFirewallAllow();
    }

    /// <summary>
    /// 一键放行：走一次管理员确认，放行成功就收起提示、把失败 / 停着的格子重新连一遍。
    /// 第三方安全软件不进 Windows 防火墙规则表，这条对它无效——提示里会点名那个软件。
    /// </summary>
    [RelayCommand]
    private async Task AllowFirewall()
    {
        if (FirewallBusy) return;
        FirewallBusy = true;
        FirewallMessage = "正在等待管理员确认…";
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                try { CameraGo2Rtc.EnsureBinary(); }
                catch (Exception ex) { return (false, ex.GetBaseException().Message); }
                var done = CameraFirewallCheck.TryAddAllowRules(
                    CameraGo2Rtc.ExePath, Environment.ProcessPath ?? "", out var message);
                return (done, message);
            });

            if (!ok)
            {
                FirewallMessage = string.IsNullOrEmpty(error) ? "管理员确认被取消了" : error;
                // 取消 / 失败也把入口留着，用户想再试一次不用等下一次掉线
                RefreshFirewallAllow(offerOnFailure: true);
                return;
            }

            _firewallCheckVersion++;
            FirewallNeedAllow = false;
            FirewallMessage = "";
            _main.Log("监控大屏：已给取流组件放行防火墙");
            RetryStalledTiles();
        }
        finally
        {
            FirewallBusy = false;
        }
    }

    /// <summary>放行之后：没在播、停在失败上的格子重新取一次流（正在播的不动）。</summary>
    private void RetryStalledTiles()
    {
        foreach (var tile in Tiles)
        {
            if (tile.HasLocalFailure) tile.RetryCommand.Execute(null);
        }
    }

    // ===== 全部播放 / 全部停止 =====

    /// <summary>还有能拉起来的格子：「全部播放」键可点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopAll))]
    private bool _canPlayAll;

    /// <summary>还有正在播的格子：「全部停止」键可点。</summary>
    public bool CanStopAll => Tiles.Any(t => t.IsStreamingNow && !t.IsYielded);

    /// <summary>一键把屏上所有在线、没让位的格子拉起来。</summary>
    [RelayCommand]
    private void PlayAll()
    {
        foreach (var tile in Tiles)
        {
            if (!HasFreeSlot()) break;
            tile.PlayFromWall();
        }
        ApplyAutoBudget();
        RefreshBatchStates();
    }

    /// <summary>一键把正在播的格子全部停下（让位给独立窗的不动）。</summary>
    [RelayCommand]
    private void StopAll()
    {
        foreach (var tile in Tiles) tile.StopFromWall();
        RefreshBatchStates();
    }

    /// <summary>按当前格子状态刷新两个批量键的可用性。</summary>
    private void RefreshBatchStates()
    {
        CanPlayAll = HasFreeSlot()
            && Tiles.Any(t => !t.IsStreamingNow && !t.IsYielded && t.IsOnline);
        OnPropertyChanged(nameof(CanStopAll));
    }

    /// <summary>
    /// 点某一格：先把这一格停下、标记让位，再打开这台摄像头的独立窗。
    /// 先停再开，独立窗取流时不会和这一格抢同一个摄像头的会话。
    /// </summary>
    public void OpenTile(CameraWallTileVm tile)
    {
        if (_disposed || tile == null || !tile.IsOnline) return;
        tile.YieldToPlayerWindow();
        CameraPlayerHost.Open(_main, tile.Device, tile.StartMuted, tile.SecondLens);
    }

    /// <summary>窗口关掉：每一格自己的解码、声音、录像一起收掉（录到一半的先落盘）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _main.DevicesReloaded -= OnDevicesReloaded;
        CameraPlayerHost.Changed -= OnPlayerWindowChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkSettled?.Stop();
        _networkSettled = null;

        foreach (var tile in Tiles.ToList())
        {
            tile.PropertyChanged -= OnTileChanged;
            tile.DisposeTile();
        }
        Tiles.Clear();

        foreach (var item in LayoutItems) item.PropertyChanged -= OnLayoutItemChanged;
        LayoutItems.Clear();
        IsLayoutOpen = false;
        IsLayoutEmpty = true;

        HasTiles = false;
        Subtitle = "";
    }

    private readonly CameraWallRemoteStarts _remoteStarts = new();
    private DispatcherTimer? _networkSettled;

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        // 换 Wi-Fi 常连续收到旧地址移除、新地址加入等多次通知。等地址稳定后只恢复失败的格子。
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _networkSettled?.Stop();
            _networkSettled = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
            {
                _networkSettled?.Stop();
                _networkSettled = null;
                if (_disposed) return;
                foreach (var tile in Tiles) tile.RetryAfterNetworkChange();
            });
            _networkSettled.Start();
        });
    }

    private void OnDevicesReloaded()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Rebuild);
            return;
        }
        Rebuild();
    }

    /// <summary>
    /// 设备表换代（切家庭 / 增删设备 / 轮询回填）或布局改了之后对齐宫格：
    /// 还在一律保留原实例，画面不重连、不闪；新出现的补一格，没了的连同解码一起收掉；
    /// 收起的几路不上屏，屏上次序按用户排的走。
    /// </summary>
    private void Rebuild()
    {
        if (_disposed) return;

        var entries = BuildWallEntries();
        var cameras = entries.Select(e => e.Camera).Distinct().ToList();

        // 先把整屏的摄像头一次登记进画面源，再建格子。
        // 否则第一格启动画面源只带它自己，后面几格各自再补流 / 重启，
        // 先连上的那几路会被掐断，表现为「剩下两格一直正在连接」。
        CameraGo2Rtc.Prime(cameras);

        // 收起的那几路不上屏：取流、解码、声音一起停，设备还在，随时能从「布局」放回来
        var visible = entries.Where(e => !AppSettingsStore.IsCameraWallHidden(e.Key)).ToList();
        var visibleKeys = new HashSet<string>(visible.Select(e => e.Key), StringComparer.Ordinal);

        foreach (var tile in Tiles.Where(t => !visibleKeys.Contains(t.SettingsKey)).ToList())
        {
            Tiles.Remove(tile);
            tile.PropertyChanged -= OnTileChanged;
            tile.DisposeTile();
        }

        foreach (var entry in visible)
        {
            if (!Tiles.Any(t => t.SettingsKey == entry.Key))
                Tiles.Add(CreateTile(entry.Camera, entry.Second));
        }

        // 已存在的格子按用户排的次序就位：收起 / 放回、设备上线下线都不会让格子跳位置
        SyncTileOrder(visible);

        HasTiles = Tiles.Count > 0;
        EmptyText = cameras.Count > 0
            ? "监控都已收起 · 点标题栏「布局」放回来"
            : "家里还没有识别到摄像头";
        // 台数多过同时解码的预算：超出的那几格先不开播，等用户自己点
        ApplyAutoBudget();
        RefreshSubtitle();
        RefreshBatchStates();
        if (IsLayoutOpen) SyncLayoutItems();
    }

    /// <summary>
    /// 当前该上屏的每一路（收起的也算）：双摄的两颗镜头各占一格。
    /// 排过的按用户拖出来的次序走，新加的摄像头接在后面，仍按在线优先、名称排。
    /// </summary>
    private List<(MijiaDevice Camera, bool Second, string Key)> BuildWallEntries()
    {
        var entries = new List<(MijiaDevice Camera, bool Second, string Key)>();
        foreach (var camera in _main.CamerasForWall)
        {
            entries.Add((camera, false, CameraGo2Rtc.StreamName(camera.Did, false)));
            // 只有机型 / 名称本身就是双摄的才在大屏上拆成两格：手动打开「双镜头」只控制切换键，
            // 实际只有一颗镜头的机型不会凭空多出一格一直连不上的「镜头 2」
            if (camera.IsCameraDualLensDefault)
                entries.Add((camera, true, CameraGo2Rtc.StreamName(camera.Did, true)));
        }

        var order = AppSettingsStore.GetCameraWallOrder();
        if (order.Count == 0) return entries;

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);
        return entries.OrderBy(e => rank.TryGetValue(e.Key, out var index) ? index : int.MaxValue).ToList();
    }

    /// <summary>把屏上的格子按这份次序摆好；移动而不是重建，画面不重连。</summary>
    private void SyncTileOrder(List<(MijiaDevice Camera, bool Second, string Key)> entries)
    {
        var target = 0;
        foreach (var entry in entries)
        {
            var from = IndexOfTile(entry.Key);
            if (from < 0) continue;
            if (from != target) Tiles.Move(from, target);
            target++;
        }
    }

    private int IndexOfTile(string key)
    {
        for (var i = 0; i < Tiles.Count; i++)
            if (Tiles[i].SettingsKey == key) return i;
        return -1;
    }

    /// <summary>标题栏「布局」：按当前次序把每一路（含收起的）列出来。</summary>
    [RelayCommand]
    private void OpenLayout()
    {
        SyncLayoutItems();
        IsLayoutOpen = true;
    }

    /// <summary>关掉弹窗：顺序与显隐在改的那一下就已经生效，这里只收起。</summary>
    [RelayCommand]
    private void CloseLayout() => IsLayoutOpen = false;

    /// <summary>恢复默认：清掉顺序与收起记录，重新按在线优先铺回全部摄像头。</summary>
    [RelayCommand]
    private void ResetLayout()
    {
        AppSettingsStore.ClearCameraWallLayout();
        SyncLayoutItems();
        // 行上的开关跟着回到全开；先摘回调，免得每一行各写一次盘
        foreach (var item in LayoutItems)
        {
            item.PropertyChanged -= OnLayoutItemChanged;
            item.IsVisible = true;
            item.PropertyChanged += OnLayoutItemChanged;
        }
        Rebuild();
    }

    /// <summary>弹窗里拖动排完序：先落盘，屏上跟着重排。</summary>
    public void CommitLayout()
    {
        AppSettingsStore.SetCameraWallOrder(LayoutItems.Select(i => i.Key));
        Rebuild();
    }

    /// <summary>把弹窗里的行对齐到当前设备清单：还在的保留原实例（拖动中的行不被重建），没了的收掉。</summary>
    private void SyncLayoutItems()
    {
        var entries = BuildWallEntries();
        var keys = new HashSet<string>(entries.Select(e => e.Key), StringComparer.Ordinal);

        foreach (var item in LayoutItems.Where(i => !keys.Contains(i.Key)).ToList())
        {
            item.PropertyChanged -= OnLayoutItemChanged;
            LayoutItems.Remove(item);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var index = IndexOfLayoutItem(entry.Key);
            if (index >= 0)
            {
                if (index != i) LayoutItems.Move(index, i);
                continue;
            }

            var item = new CameraWallLayoutItemVm(
                entry.Key,
                entry.Second ? $"{entry.Camera.Name} · 镜头 2" : entry.Camera.Name,
                LayoutDetail(entry.Camera),
                !AppSettingsStore.IsCameraWallHidden(entry.Key));
            item.PropertyChanged += OnLayoutItemChanged;
            LayoutItems.Insert(Math.Min(i, LayoutItems.Count), item);
        }

        IsLayoutEmpty = LayoutItems.Count == 0;
    }

    private int IndexOfLayoutItem(string key)
    {
        for (var i = 0; i < LayoutItems.Count; i++)
            if (LayoutItems[i].Key == key) return i;
        return -1;
    }

    /// <summary>行下面那行小字：房间，离线再补一句；都没有就留空。</summary>
    private static string LayoutDetail(MijiaDevice camera)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(camera.RoomName) && camera.RoomName != "未分配房间")
            parts.Add(camera.RoomName);
        if (!camera.IsOnline) parts.Add("离线");
        return string.Join(" · ", parts);
    }

    /// <summary>弹窗里拨了某一格的显隐：先落盘，屏上立刻铺 / 收这一路。</summary>
    private void OnLayoutItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CameraWallLayoutItemVm.IsVisible)) return;
        if (sender is not CameraWallLayoutItemVm item) return;
        AppSettingsStore.SetCameraWallHidden(item.Key, !item.IsVisible);
        Rebuild();
    }

    /// <summary>
    /// 一屏同时解几路的上限：每路一条 P2P 会话 + 一个解码线程 + 一块整帧缓冲，
    /// 软解 1080p 一路就要吃一截 CPU，家里摄像头多的全自动开播会把整机拖住。
    /// 超出预算的格子留在屏上（还是能看状态），点播放就换一路——先停自动开的、序号最大的那格。
    /// </summary>
    private const int MaxAutoPlay = 6;

    private bool HasFreeSlot() => Tiles.Count(t => t.IsStreamingNow) < MaxAutoPlay;

    /// <summary>
    /// 把同时在播（含正在连）压到预算内：优先停自动开的，从后往前停；
    /// 用户自己点开的留着，被停的格子退回排队态。
    /// </summary>
    private void ApplyAutoBudget(CameraWallTileVm? requested = null)
    {
        var active = Tiles.Where(t => t.IsCameraLive || t.IsCameraConnecting).ToList();
        if (active.Count <= MaxAutoPlay) return;

        // 先停自动开的（从屏上靠后的开始），确实不够再退而停用户点的最后一路
        var candidates = active.Where(t => t != requested);
        var victims = candidates.Where(t => !t.IsUserStarted).Reverse()
            .Concat(candidates.Where(t => t.IsUserStarted).Reverse())
            .Take(active.Count - MaxAutoPlay);

        foreach (var tile in victims)
        {
            tile.StopCameraLive();
            tile.IsQueued = true;
            _main.Log($"监控大屏：同时在播最多 {MaxAutoPlay} 路，「{tile.Name}」先停下");
        }
    }

    private CameraWallTileVm CreateTile(MijiaDevice camera, bool second)
    {
        var key = CameraGo2Rtc.StreamName(camera.Did, second);
        // 没在大屏里动过这一路就按全局「打开时静音」；停过 / 静过音的一律照上次
        var muted = AppSettingsStore.GetCameraWallMuted(key) ?? _main.CameraMuteOnOpen;
        var stopped = AppSettingsStore.GetCameraWallStopped(key) ?? false;
        // 预算按屏上顺序发：排在前面的先播，后面的先排队
        var autoStart = HasFreeSlot();

        var tile = new CameraWallTileVm(camera, _main.Log, muted, stopped, second, autoStart, _remoteStarts.Wait);
        tile.HasFreeSlot = HasFreeSlot;
        // 格子上的「放行」转给大屏统一执行；状态先按当前这一屏对齐
        tile.AllowFirewallAsync = AllowFirewall;
        tile.FirewallAllowOffered = FirewallNeedAllow;
        tile.FirewallBusy = FirewallBusy;
        tile.PropertyChanged += OnTileChanged;
        // 新铺出来的这一路，可能正好有人在独立窗里看着：先让位，别解第二路
        tile.SyncWithPlayerWindow();
        return tile;
    }

    private void OnTileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CameraWallTileVm.IsCameraLive)
            or nameof(CameraWallTileVm.IsCameraConnecting)
            or nameof(CameraWallTileVm.IsOnline))
        {
            RefreshSubtitle();
            RefreshBatchStates();
            // 用户点了排队的格子：同时在播超过预算时换掉一路（先停自动开的）
            if (e.PropertyName == nameof(CameraWallTileVm.IsCameraLive)
                && sender is CameraWallTileVm { IsCameraLive: true } tile)
                ApplyAutoBudget(tile.IsUserStarted ? tile : null);
        }

        // 有在线格子因为取流失败停在提示上：顺手对一次防火墙（有没有放行、有没有被安全软件拦）。
        // 离线格子不算，那和防火墙无关。
        if (e.PropertyName is nameof(CameraWallTileVm.ShowFailure)
            && sender is CameraWallTileVm { ShowFailure: true, IsOnline: true })
        {
            RefreshFirewallAllowOnTileFailure();
        }

        // 失败的那几格自己恢复了：失败时挂出来的放行提示没用了，收回
        if (e.PropertyName is nameof(CameraWallTileVm.IsCameraLive) && sender is CameraWallTileVm { IsCameraLive: true })
            RecheckFirewallAfterRecovery();
    }

    private void RefreshSubtitle()
    {
        // 台数按摄像头算：双摄在屏上占两格，但仍然是一台
        var total = Tiles.Select(t => t.Did).Distinct(StringComparer.Ordinal).Count();
        // 只算真出画面的：连接中的格子还没出图，不能算「播放中」
        var playing = Tiles.Count(t => t.HasVideo);
        var offline = Tiles.Where(t => !t.SecondLens).Count(t => !t.IsOnline);

        var text = $"{total} 台摄像头";
        if (playing > 0) text += $" · {playing} 路播放中";
        if (offline > 0) text += $" · {offline} 台离线";
        // 台数多过预算时说明一句，免得以为剩下的坏了
        var queued = Tiles.Count(t => t.IsQueued);
        if (queued > 0) text += $" · 同时在播最多 {MaxAutoPlay} 路，其余 {queued} 格点开轮换";
        // 收起了几路也说明一句，屏上比家里少的时候不至于以为没识别到
        var hidden = BuildWallEntries().Count(e => AppSettingsStore.IsCameraWallHidden(e.Key));
        if (hidden > 0) text += $" · 已收起 {hidden} 路";
        Subtitle = text;
    }

    private void OnPlayerWindowChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncPlayerWindows);
            return;
        }
        SyncPlayerWindows();
    }

    private void SyncPlayerWindows()
    {
        if (_disposed) return;
        foreach (var tile in Tiles) tile.SyncWithPlayerWindow();
    }
}

/// <summary>同一屏的首次远程握手至少隔 1.5 秒。等待期间可取消，取消的格子不预占后续时间。</summary>
internal sealed class CameraWallRemoteStarts
{
    private readonly object _gate = new();
    private long _nextStart;

    internal int TryStart(long now)
    {
        lock (_gate)
        {
            if (now < _nextStart) return (int)(_nextStart - now);
            _nextStart = now + 1_500;
            return 0;
        }
    }

    internal void Wait(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var remaining = TryStart(Environment.TickCount64);
            if (remaining == 0 || !CameraReconnect.Wait(remaining, token)) return;
        }
    }
}
