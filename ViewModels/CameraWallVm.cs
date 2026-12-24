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

    /// <summary>同时开着几扇大屏。画质是进程级的，得等最后一扇关掉才恢复成「最高」。</summary>
    private static int _openWalls;

    public CameraWallVm(MainViewModel main)
    {
        _main = main;
        // 进大屏先按流畅（子码流）出画：一屏十几路同时要主码流，起播慢、也吃带宽。
        // 关掉最后一扇大屏时（Dispose）再恢复成「最高」，单路窗和桌面卡不受影响。
        Interlocked.Increment(ref _openWalls);
        CameraGo2Rtc.SetQualityMode(CameraGo2Rtc.CameraQualityMode.Smooth);
        Rebuild();
        _main.DevicesReloaded += OnDevicesReloaded;
        _main.AllHomesSourcesChanged += OnAllHomesSourcesChanged;
        // 同一个摄像头的单路独立窗开 / 关：大屏这格让位 / 接回来，别解两路
        CameraPlayerHost.Changed += OnPlayerWindowChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        // 一屏都在「正在连接」多半是取流组件真被拦着：进大屏就先对一次，不用等每一格都失败
        InitFirewallAllow();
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

    /// <summary>防火墙还没放行取流组件：一屏都连不上，顶上给一条提示带一键放行。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFirewallNotice))]
    private bool _firewallNeedAllow;

    [ObservableProperty] private bool _firewallBusy;

    /// <summary>提示条下面那行：不在放行流程里就给默认说明，放行中 / 失败才换成实际结果。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirewallHint))]
    private string _firewallMessage = "";

    public bool ShowFirewallNotice => FirewallNeedAllow;

    /// <summary>提示条下面那行：不在放行流程里就给默认说明，放行中 / 失败才换成实际结果。</summary>
    public string FirewallHint => FirewallMessage.Length > 0
        ? FirewallMessage
        : "放行后这一屏会自动重连；被第三方安全软件拦着的，还得在它那里单独放行。";

    private void InitFirewallAllow()
    {
        if (!PlatformInfo.IsWindows) return;
        CameraFirewallAllow.Changed += OnFirewallAllowChanged;
        SyncFirewallState();
        // 一屏都在「正在连接」多半是取流组件真被拦着：进大屏先严格检查一次，不用等每一格都失败。
        // 别的窗口已经挂出来的失败提示不在这里收回（keepOffer）。
        CameraFirewallAllow.Refresh(offerOnFailure: false, keepOffer: true);
    }

    private void OnFirewallAllowChanged()
    {
        if (_disposed) return;
        SyncFirewallState();
    }

    /// <summary>和全局放行状态对齐：每一格的「一键放行」读的都是这份状态，放行成功一起收起。</summary>
    private void SyncFirewallState()
    {
        FirewallNeedAllow = CameraFirewallAllow.NeedAllow;
        FirewallBusy = CameraFirewallAllow.Busy;
        if (!FirewallNeedAllow) FirewallMessage = "";
    }

    /// <summary>
    /// 格子因为取流失败停在提示上时再看一次：大屏开着之后才改防火墙、或者一开始没拦后来拦上的，
    /// 也能自己把放行入口挂出来；仅限局域网开着时还会自动申请一次放行。
    /// </summary>
    private void OnTileLocalFailure()
    {
        if (!PlatformInfo.IsWindows || FirewallNeedAllow) return;
        // 只有局域网直连那一路才可能是本机防火墙拦的：远端走云端打洞 / 中继，是出站连接，
        // 普通电脑出站默认就放行，本机防火墙管不到——这时候再挂「一键放行」只会把人引去白折腾。
        if (!AnyFailingTileOnLan()) return;
        CameraFirewallAllow.NotifyLocalFailure();
    }

    /// <summary>依据本次连接的实际线路判断，远程失败和门锁验证错误都不提示放行。</summary>
    private bool AnyFailingTileOnLan() => Tiles.Any(tile => tile.HasLocalFailure);

    /// <summary>
    /// 失败时挂出来的放行提示，等屏上没有在线格子还在失败时收回：
    /// 可能只是那一路自己缓过来了，没必要一直顶着。真被拦着的会由严格检查重新挂回来。
    /// </summary>
    private void RecheckFirewallAfterRecovery()
    {
        if (!FirewallNeedAllow) return;
        if (AnyFailingTileOnLan()) return;
        CameraFirewallAllow.Refresh(offerOnFailure: false);
    }

    /// <summary>
    /// 提示条上的一键放行：走一次管理员确认，和每一格、独立窗、详情页共用同一次放行。
    /// 成功后全局状态收起所有画面上的提示，失败停着的格子自己重新加载。
    /// </summary>
    [RelayCommand]
    private async Task AllowFirewall()
    {
        if (FirewallBusy) return;
        FirewallMessage = "正在等待管理员确认…";
        var (ok, error) = await CameraFirewallAllow.AllowAsync();
        if (!ok)
        {
            FirewallMessage = string.IsNullOrEmpty(error) ? "管理员确认被取消了" : error;
            return;
        }
        FirewallMessage = "";
        _main.Log("监控大屏：已给取流组件放行防火墙");
    }

    // ===== 全部播放 / 全部停止 =====

    /// <summary>
    /// 大屏画质：默认流畅（子码流，起播快、省带宽），用户想看细节再点成「最高」。
    /// 每次进大屏都从流畅起，不记上次的选择 —— 大屏的默认体验就该是先看到画面。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QualityLabel))]
    [NotifyPropertyChangedFor(nameof(QualityTip))]
    [NotifyPropertyChangedFor(nameof(BestQuality))]
    private bool _smoothQuality = true;

    /// <summary>格子里画质菜单勾「最高」的那一枚。</summary>
    public bool BestQuality => !SmoothQuality;

    public string QualityLabel => SmoothQuality ? "画质 流畅" : "画质 最高";

    public string QualityTip => SmoothQuality
        ? "现在按子码流出画（省带宽、起播快），点一下切最高画质"
        : "现在按主码流出画，点一下切回流畅";

    /// <summary>切换画质：改画面源档位，再把正在播的那几路按新档重开。</summary>
    partial void OnSmoothQualityChanged(bool value) => _ = ApplyQualityAsync(value);

    /// <summary>顶栏那颗画质键：流畅 ⇄ 最高。</summary>
    [RelayCommand]
    private void ToggleQuality()
    {
        CloseQualityMenus();
        SmoothQuality = !SmoothQuality;
    }

    /// <summary>某一格点了画幅：只在这一格里开菜单，别的格子收起。</summary>
    private void ToggleQualityMenuFor(CameraWallTileVm tile)
    {
        foreach (var other in Tiles)
            if (!ReferenceEquals(other, tile)) other.IsQualityMenuOpen = false;
        tile.IsQualityMenuOpen = !tile.IsQualityMenuOpen;
    }

    private void CloseQualityMenus()
    {
        foreach (var tile in Tiles) tile.IsQualityMenuOpen = false;
    }

    /// <summary>
    /// 格子底栏点分辨率弹的菜单：直接指定「流畅 / 最高」，已经在这一档就不重开会话。
    /// 画质是整屏一起走的，点哪一格的都改同一份。
    /// </summary>
    [RelayCommand]
    private void SetQuality(string? mode)
    {
        CloseQualityMenus();
        var smooth = !string.Equals(mode, "best", StringComparison.OrdinalIgnoreCase);
        if (SmoothQuality == smooth) return;
        SmoothQuality = smooth;
    }

    private async Task ApplyQualityAsync(bool smooth)
    {
        if (_disposed) return;
        var mode = smooth ? CameraGo2Rtc.CameraQualityMode.Smooth : CameraGo2Rtc.CameraQualityMode.Best;
        var changed = CameraGo2Rtc.SetQualityMode(mode);
        if (changed.Count == 0) return;

        _main.Log($"监控大屏：切到{(smooth ? "流畅" : "最高")}画质，重开 {changed.Count} 路画面");
        foreach (var tile in Tiles.ToList())
        {
            if (_disposed || tile.IsYielded || !tile.IsStreamingNow) continue;
            if (!changed.Contains(tile.StreamName)) continue;
            tile.StopCameraLive();
            // 停和开之间留一点给解码器收尾，同一路立刻重开容易拿到上一轮的会话
            await Task.Delay(150);
            if (_disposed || tile.IsYielded || tile.IsUserStopped) continue;
            await tile.StartCameraLive();
        }
    }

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
        CameraPlayerHost.Open(_main, tile.Device, tile.StartMuted, tile.SecondLens, tile.PinnedFirstLens);
    }

    /// <summary>窗口关掉：每一格自己的解码、声音、录像一起收掉（录到一半的先落盘）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _main.DevicesReloaded -= OnDevicesReloaded;
        _main.AllHomesSourcesChanged -= OnAllHomesSourcesChanged;
        CameraPlayerHost.Changed -= OnPlayerWindowChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        CameraFirewallAllow.Changed -= OnFirewallAllowChanged;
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

        // 大屏的「流畅」只管大屏：最后一扇关掉后，单路窗 / 桌面监控卡回到按实测择优的「最高」。
        // 还开着另一扇的话保持原样，别把人家刚切好的画质翻回去。
        if (Interlocked.Decrement(ref _openWalls) <= 0)
        {
            Interlocked.Exchange(ref _openWalls, 0);
            CameraGo2Rtc.SetQualityMode(CameraGo2Rtc.CameraQualityMode.Best);
        }
    }

    private readonly CameraWallRemoteStarts _remoteStarts = new();
    /// <summary>每路流这次进大屏的握手优先级：数越小越先握手，失败会被降到队尾。</summary>
    private readonly Dictionary<string, long> _startPriority = new(StringComparer.Ordinal);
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
    /// 其他家庭的设备池变动（开关切换 / 异步拉到）：和换家庭同一条重建路径，
    /// 还留着的格子不重建、不重连，只把别的家新出现 / 撤掉的摄像头补上或收掉。
    /// </summary>
    private void OnAllHomesSourcesChanged()
    {
        if (_disposed) return;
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
        // 拆两格 / 合并之后，还留着的格子同步最新的拆分状态（底栏键文案跟着变）
        foreach (var tile in Tiles) tile.IsWallSplit = CameraGo2Rtc.WallSplit(tile.Device);
        SyncHomeLabels(entries);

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
            // 型号 / 名称认出来的双摄默认拆两格；认不出来的可以在「布局」里手动给这台打开「拆成两格」
            if (CameraGo2Rtc.WallSplit(camera))
                entries.Add((camera, true, CameraGo2Rtc.StreamName(camera.Did, true)));
        }

        var order = AppSettingsStore.GetCameraWallOrder();
        if (order.Count == 0) return entries;

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);
        var ordered = entries.OrderBy(e => rank.TryGetValue(e.Key, out var index) ? index : int.MaxValue).ToList();
        // 刚拆出来的第二颗镜头还没排过：贴着它那台主镜头放，不甩到屏的最后
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            if (!ordered[i].Second || rank.ContainsKey(ordered[i].Key)) continue;
            var mainKey = CameraGo2Rtc.StreamName(ordered[i].Camera.Did, false);
            var mainIndex = ordered.FindIndex(e => e.Key == mainKey);
            if (mainIndex < 0 || mainIndex == i - 1) continue;
            var entry = ordered[i];
            ordered.RemoveAt(i);
            mainIndex = ordered.FindIndex(e => e.Key == mainKey);
            ordered.Insert(mainIndex + 1, entry);
        }
        return ordered;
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

    /// <summary>
    /// 家庭标签跟着「显示所有家庭」这个开关走：开着才给每一路挂上归属家庭名（含本家庭，
    /// 一眼能看出哪路是哪个家的），关掉就清空。格子是复用的，所以在这里同步而不只构造时设。
    /// </summary>
    private void SyncHomeLabels(List<(MijiaDevice Camera, bool Second, string Key)> entries)
    {
        var show = _main.CameraWallAllHomes;
        foreach (var entry in entries)
        {
            var index = IndexOfTile(entry.Key);
            if (index < 0) continue;
            var label = show ? _main.HomeLabelOf(entry.Camera) : "";
            Tiles[index].HomeLabel = label ?? "";
        }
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
            var detail = entry.Second
                ? (LayoutDetail(entry.Camera) is { Length: > 0 } baseDetail ? baseDetail + " · 第二颗镜头" : "第二颗镜头")
                : LayoutDetail(entry.Camera);
            var index = IndexOfLayoutItem(entry.Key);
            if (index >= 0)
            {
                // 「显示所有家庭」开关变了，行的副标题也要跟着补 / 去家庭名
                LayoutItems[index].Detail = detail;
                if (index != i) LayoutItems.Move(index, i);
                continue;
            }

            var item = new CameraWallLayoutItemVm(
                entry.Key,
                entry.Second ? $"{entry.Camera.Name} · 镜头 2" : entry.Camera.Name,
                detail,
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

    /// <summary>行下面那行小字：开了「显示所有家庭」先写家庭，再房间，离线补一句；都没有就留空。</summary>
    private string LayoutDetail(MijiaDevice camera)
    {
        var parts = new List<string>(3);
        if (_main.CameraWallAllHomes)
        {
            var home = _main.HomeLabelOf(camera);
            if (!string.IsNullOrWhiteSpace(home)) parts.Add(home);
        }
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

    /// <summary>格子底栏「拆两格 / 合并」：改这一台的选择并重铺大屏，两颗镜头各占一格或并回一格。</summary>
    private void ToggleWallSplit(CameraWallTileVm tile)
    {
        if (_disposed) return;
        var camera = tile.Device;
        if (!camera.IsCamera) return;
        var next = !CameraGo2Rtc.WallSplit(camera);
        AppSettingsStore.SetCameraWallSplitChoice(camera.Did, next);
        _main.Log($"监控大屏：{camera.Name} {(next ? "拆成两格" : "合并回一格")}");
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

    private long PriorityOf(string key) => _startPriority.TryGetValue(key, out var value) ? value : 500;

    /// <summary>
    /// 这一路大概多快能出画：同网段直连最快，上次实测出画越慢越往后排；
    /// 双摄第二镜头再往后退一大截——它和第一颗镜头抢的是同一台机的云端会话，
    /// 抢在前面只会把两台都拖住。
    /// </summary>
    private long StartPriority(MijiaDevice camera, bool second)
    {
        long priority;
        if (CameraGo2Rtc.OnSameLan(camera.LocalIp))
        {
            priority = 10;
        }
        else
        {
            var (route, _) = CameraRouteMemory.Lookup(camera.Did, camera.LocalIp);
            var lastMs = CameraRouteMemory.LastMs(camera.Did);
            priority = route switch
            {
                CameraLiveRoute.Lan or CameraLiveRoute.QuickLan => 20,
                null => 60,
                _ => 100 + Math.Min(120, lastMs / 1_000) * 5,
            };
        }

        if (second) priority += 1_000;
        return priority;
    }

    /// <summary>这一路在远端会话上被拒 / 没有中继候选：把它的重试排到队尾，别再压着别人。</summary>
    private void DemoteStart(string key)
    {
        if (PriorityOf(key) >= 5_000) return;
        _startPriority[key] = 5_000;
        _main.Log($"监控大屏：「{Tiles.FirstOrDefault(t => t.SettingsKey == key)?.Name}」这轮先排在后面，让别的先试");
    }

    /// <summary>有一路连不上腾出了名额：把排队的格子按优先级拉起来一路。</summary>
    private static bool IsRemoteSessionRefused(string? error)
        => !string.IsNullOrEmpty(error)
           && (error.Contains("did not join", StringComparison.OrdinalIgnoreCase)
               || error.Contains("no candidates", StringComparison.OrdinalIgnoreCase));

    private void StartQueuedTile()
    {
        if (_disposed || !HasFreeSlot()) return;
        var next = Tiles
            .Where(t => t.IsQueued && !t.IsYielded && t.Device.IsOnline && !t.IsUserStopped)
            .OrderBy(t => PriorityOf(t.SettingsKey))
            .FirstOrDefault();
        if (next == null) return;
        _main.Log($"监控大屏：名额空出来了，「{next.Name}」先开播");
        next.PlayFromWall();
    }

    private CameraWallTileVm CreateTile(MijiaDevice camera, bool second)
    {
        var key = CameraGo2Rtc.StreamName(camera.Did, second);
        // 没在大屏里动过这一路就按全局「打开时静音」；停过 / 静过音的一律照上次
        var muted = AppSettingsStore.GetCameraWallMuted(key) ?? _main.CameraMuteOnOpen;
        var stopped = AppSettingsStore.GetCameraWallStopped(key) ?? false;
        // 预算按屏上顺序发：排在前面的先播，后面的先排队
        var autoStart = HasFreeSlot();

        var home = _main.CameraWallAllHomes ? _main.HomeLabelOf(camera) : "";
        _startPriority[key] = StartPriority(camera, second);
        var tile = new CameraWallTileVm(camera, _main.Log, muted, stopped, second, autoStart,
            token => _remoteStarts.Wait(token, () => PriorityOf(key)), home, ToggleWallSplit, ToggleQualityMenuFor);
        tile.HasFreeSlot = HasFreeSlot;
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
            && sender is CameraWallTileVm { ShowFailure: true, IsOnline: true } failed)
        {
            OnTileLocalFailure();
            // 云端会话被拒 / 没有中继候选：这一路的重试排到队尾，把名额和握手让给还没试过的格子
            if (IsRemoteSessionRefused(failed.CameraLiveError)) DemoteStart(failed.SettingsKey);
            StartQueuedTile();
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
        if (_main.CameraWallAllHomes)
        {
            var homes = Tiles.Select(t => t.HomeLabel)
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Distinct(StringComparer.Ordinal).Count();
            if (homes > 0) text += $" · {homes} 个家庭";
        }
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

/// <summary>
/// 同一屏的首次远程握手排队发：按「预计出画速度」排，不按版面顺序。
/// 局域网可达、上次出画快的先握手，走中继、上次很慢的往后放；
/// 中间某一路失败会被调用方降级，它的重试自动排到队尾，让还没试过的格子先来。
/// 相邻两次握手至少隔 <see cref="GapMs"/>；等待期间可取消，取消的格子不预占后续时间。
/// </summary>
internal sealed class CameraWallRemoteStarts
{
    private const int GapMs = 600;
    private readonly object _gate = new();
    private readonly List<(long Priority, long Seq)> _waiting = new();
    private long _nextStart;
    private long _seq;

    /// <param name="priority">每次判定都重新读：失败降级后排队位置立刻往后挪。</param>
    internal void Wait(CancellationToken token, Func<long> priority)
    {
        var ticket = default((long Priority, long Seq));
        lock (_gate)
        {
            ticket = (priority(), _seq++);
            _waiting.Add(ticket);
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                var wait = 40;
                lock (_gate)
                {
                    var mine = (priority(), ticket.Seq);
                    var index = _waiting.IndexOf(ticket);
                    if (index >= 0) _waiting[index] = mine;
                    ticket = mine;

                    var first = true;
                    foreach (var other in _waiting)
                    {
                        if (other.Seq == ticket.Seq) continue;
                        if (other.Priority < ticket.Priority
                            || (other.Priority == ticket.Priority && other.Seq < ticket.Seq))
                        {
                            first = false;
                            break;
                        }
                    }

                    var now = Environment.TickCount64;
                    if (first && now >= _nextStart)
                    {
                        _nextStart = now + GapMs;
                        return;
                    }
                    if (first) wait = (int)(_nextStart - now);
                }

                if (!CameraReconnect.Wait(Math.Clamp(wait, 10, 200), token)) return;
            }
        }
        finally
        {
            lock (_gate) _waiting.Remove(ticket);
        }
    }
}
