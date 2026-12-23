// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;
using MiHomeHub.Views;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services;

/// <summary>
/// 桌面组件托管：负责分区窗的创建/销毁、布局持久化、外观广播，以及各类弹窗的唯一实例管理。
/// 分区窗本身是贴桌面的顶层窗口，主窗口收起进托盘也照样显示。
/// </summary>
public static class DesktopHost
{
    private static readonly Dictionary<string, IDesktopWindow> Windows = new(StringComparer.Ordinal);
    private static readonly List<DesktopZoneVm> Groups = new();

    private static DesktopLayout _layout = new();
    private static MainViewModel? _main;
    private static bool _initialized;

    /// <summary>
    /// 此刻桌面上正显示着的分区窗数量。计时线程（匿名使用统计）只读这个数，
    /// 不碰 Avalonia 窗口对象，避免跨线程访问 UI。
    /// </summary>
    private static int _visibleWindowCount;

    /// <summary>「桌面在别的实例手里」只往主界面日志提示一次，避免每次开关都刷一行。</summary>
    private static bool _notOwnerLogged;

    /// <summary>
    /// 批量改尺寸（「重置所有卡片大小」）期间为 true：逐块重置时内部的 <see cref="Save"/>
    /// 一律让路，最后统一落盘一次，避免十几次异步写互相覆盖。
    /// </summary>
    private static bool _bulkSize;

    /// <summary>
    /// 批量锁定 / 解锁期间为 true：每块组件的 IsLocked 变更都会触发一次 <see cref="Save"/>，
    /// 逐块异步写可能让旧状态盖掉新状态，由 <see cref="SetAllLocked"/> 收尾统一落盘一次。
    /// </summary>
    private static bool _bulkLock;

    private static TargetPickerWindow? _picker;

    /// <summary>
    /// 「添加设备」弹窗此刻是否开着。托盘菜单据此判断「失活」是不是弹窗抢焦点造成的 ——
    /// 弹窗就是从那张卡上点开的，不该因此把菜单收起来。
    /// </summary>
    public static bool IsPickerOpen => _picker is { IsVisible: true };

    /// <summary>「添加设备」弹窗关掉时通知一声（托盘菜单用它把焦点收回来，免得菜单留在桌面上没人管）。</summary>
    public static event Action? PickerClosed;
    private static DesktopGroupPickWindow? _groupPicker;
    private static DesktopAppearanceWindow? _appearance;
    private static IDisposable? _appearanceTimer;
    private static DeviceControlWindow? _deviceWindow;
    private static DesktopMenuWindow? _groupMenu;
    private static DesktopVolumeWindow? _volume;
    private static DesktopQueueWindow? _queue;
    private static DesktopSpeakerPickWindow? _speakerPicker;
    private static DesktopVoiceWindow? _voice;
    private static DesktopRenameWindow? _rename;
    private static DesktopAcPickWindow? _acPicker;
    private static DesktopAcReadoutWindow? _readoutPicker;
    private static DesktopCameraPickWindow? _cameraPicker;
    private static CardMenuWindow? _cardMenu;
    private static WeatherCityPickWindow? _weatherCityPicker;

    public static DesktopLayout Layout => _layout;

    public static DesktopAppearance Look => _layout.Appearance;

    public static bool Enabled => _layout.Enabled;

    /// <summary>此刻桌面上是否真有分区在显示（总开关开着）。</summary>
    public static bool WidgetsVisible => _layout.Enabled;

    /// <summary>配置里是否还有分区（含媒体 / 空调 / 监控这类默认分区被关掉的情况也算法分区）。</summary>
    public static bool HasGroups => _layout.Groups.Count > 0;

    /// <summary>
    /// 桌面上是否真有组件窗显示着。组件常驻桌面层、按设计永远抢不到前台
    /// （<c>ShowActivated=false</c> + <c>WS_EX_NOACTIVATE</c>），
    /// 只挂组件时前台判定永远是 false，所以"用户在用"要单独看这里。
    /// </summary>
    public static bool HasVisibleWindows => Volatile.Read(ref _visibleWindowCount) > 0;

    public static int GroupCount => Groups.Count;

    /// <summary>桌面上可参与「一键智能排序」的组件数量：菜单据此决定这一项亮不亮。</summary>
    public static int SortableCount => Groups.Count;

    /// <summary>桌面上是否有组件锁定了位置：整组布局已钉住时排序 / 重排一律让路。</summary>
    public static bool AnyLocked => Groups.Any(g => g.IsLocked);

    public static IReadOnlyList<DesktopZoneVm> GroupList => Groups;

    /// <summary>此刻可见的桌面组件窗快照（对齐辅助线读取其它组件矩形用）。</summary>
    internal static List<IDesktopWindow> WindowSnapshot()
    {
        var list = new List<IDesktopWindow>(Windows.Count);
        foreach (var w in Windows.Values)
            if (w.Window.IsVisible) list.Add(w);
        return list;
    }

    /// <summary>
    /// 「卡片带」里 Z 序最深的一扇窗：顶层窗口从上往下扫，最后一张属于本程序桌面卡窗或磨砂底板。
    /// 投影宿主锚在它正下方（= 全部卡片与底板之下），上面卡片的投影才不会压到下面卡片的内容上；
    /// 磨砂宿主不参与，它必须紧跟自己卡片正下方才能实时模糊被压住的组件。
    /// </summary>
    internal static nint DeepestCardLayerHandle()
    {
        if (!OperatingSystem.IsWindows() || Windows.Count == 0) return nint.Zero;
        var members = new HashSet<nint>();
        foreach (var w in Windows.Values)
        {
            var h = w.Handle;
            if (h != nint.Zero && DesktopNative.IsWindow(h)) members.Add(h);
            var host = w.HostHandle;
            if (host != nint.Zero && DesktopNative.IsWindow(host)) members.Add(host);
        }
        if (members.Count == 0) return nint.Zero;
        nint deepest = nint.Zero;
        for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
        {
            if (members.Contains(w)) deepest = w;
        }
        return deepest;
    }

    /// <summary>
    /// 桌面数据卡增删 / 显隐变化：设置页摘要和「数据看板」编辑弹窗据此把开关回写成当前状态。
    /// 只在这些真正改变数据卡在不在桌面的入口触发，尺寸、位置、外观变化不发。
    /// </summary>
    public static event Action? DataCardStateChanged;

    /// <summary>设备列表变化（切家庭 / 刷新 / 缓存上屏）时通知分区重绑设备实例。</summary>
    public static void Initialize(MainViewModel main)
    {
        if (_initialized) return;
        _initialized = true;
        _main = main;
        _layout = DesktopGroupStore.Load();

        // 整块桌面只能由一个实例贴组件（多份构建位置完全重合，玻璃宿主会把对方的卡片内容糊进背景）。
        // 抢不到的实例照常读配置、改设置，只是不建卡窗；被高优先级实例顶掉时由 OnDesktopYield 收窗。
        if (DesktopOwner.TryAcquire(SingleInstance.IsDesktopPriority, OnDesktopYield))
            DesktopLog.Write($"[desktop-owner] 本实例拥有桌面 priority={SingleInstance.IsDesktopPriority}");
        else
            DesktopLog.Write("[desktop-owner] 桌面正由另一个 MiHomeHub 实例显示，本实例不叠加卡窗");

        // 记一下当前屏逻辑宽度并统一宽度档（默认 440，足够设备分区并排两张卡），
        // 再把旧配置的宽度归到这一档，之后建窗、落位、宫格列数全部按同一套尺寸走。
        ApplyCardSizeForScreen();
        NormalizeLayoutOnce();
        NormalizeCardWidths();
        WatchSystemEffects();
        main.DevicesReloaded += SyncDevices;
        main.LightMarksChanged += SyncDevices;
        DisplayWatcher.Changed += OnDisplayChanged;

        // 双击桌面空白处切换所有分区显隐（设置里可关；钩子常驻，回调里读开关）。
        // 钩子的安装时机由 App 控制：启动早期挂 WH_MOUSE_LL 会让全系统鼠标事件等本进程，见 App/DesktopDoubleClickHook。

        // 上次退出时开着的分区，这次启动直接贴回桌面。
        // 注意这里**不建窗**：建窗由 App 在主界面首帧之后调 <see cref="ShowAllOnStartup"/> 一拍一块补，
        // 否则 20 块分区会把主界面 Show 之前的 UI 线程堵住 1.7~3.9 秒（见该方法注释）。

        // 开机自启赶在显示器全部就绪之前落位时（屏还没被枚举到，或那次广播根本没收到），
        // 过几秒按当下的屏幕重新判定一次：家屏确实没开就留在备用屏，开了就落回原位。
        // 登录早期 Avalonia 的屏幕事件并不总靠谱，副屏（HDMI / 电视）十几秒后才握手也很常见，
        // 所以隔几拍各核对一次；屏幕没变时只是按原坐标重贴一遍，不会移动也不会落盘。
        foreach (var delay in StartupDisplayChecks)
            DispatcherTimer.RunOnce(() => DisplayWatcher.Notify(), TimeSpan.FromSeconds(delay));
    }

    /// <summary>启动后主动核对屏幕表的时刻（秒）：覆盖副屏晚就绪 / 广播丢失的几种时序。</summary>
    private static readonly int[] StartupDisplayChecks = [5, 12, 25, 45];

    /// <summary>
    /// 低优先级实例被顶掉桌面：收掉自己的全部卡窗。配置与设置页开关都不动——
    /// 几份构建共用同一份 desktop.json，在这里改开关等于连另一份的一起关掉。
    /// 要再在这一份上看桌面组件，退出高优先级实例后重启本实例即可。
    /// </summary>
    private static void OnDesktopYield()
    {
        HideAll();
        if (_main != null) _main.AppendLog("另一个 MiHomeHub 实例接管了桌面组件，本实例已让出");
        DesktopDoubleClickHook.Sync();
    }

    /// <summary>屏幕增减：每块分区重新按家屏落位（家屏回来落回原位，家屏没了搬到备用屏）。</summary>
    private static void OnDisplayChanged()
    {
        foreach (var win in Windows.Values.ToList())
            win.ReapplyPlacement();
    }

    // ================= 家屏缺席：借屏落位 =================

    /// <summary>借屏落点（物理像素，key = 分区 Id）：只给窗口临时用，不写回模型。</summary>
    private static Dictionary<string, PixelPoint> _borrowSpots = new(StringComparer.Ordinal);

    /// <summary>算这批落点时的输入指纹（当前屏 + 在显示的分区与坐标），变了就重算。</summary>
    private static string _borrowStamp = "";

    /// <summary>
    /// 家屏不在、又没记下家屏边界的分区，建窗 / 重新落位时来问一句「该落在借屏的哪」。
    /// 以前每个窗口各自把坐标夹进借屏工作区：原本同一列上的十几块卡会全被夹到同一条边缘、叠成一堆。
    /// 这里把它们原来的整块排布等比搬进借屏（保持相对位置），撞到别的卡就近找空位 ——
    /// 只算临时落点，模型坐标一个都不改，家屏接回来仍按原坐标落回去。
    /// </summary>
    internal static bool TryBorrowSpot(DesktopGroupModel model, out PixelPoint spot)
    {
        spot = default;
        if (_main == null) return false;

        EnsureBorrowSpots();
        return _borrowSpots.TryGetValue(model.Id, out spot);
    }

    private static void EnsureBorrowSpots()
    {
        var monitors = MonitorLayout.All();
        var stamp = BorrowStamp(monitors);
        if (stamp == _borrowStamp) return;

        _borrowSpots.Clear();
        _borrowStamp = stamp;
        if (MonitorLayout.Fallback() is not { } target) return;

        var scale = target.Scaling > 0 ? target.Scaling : 1;
        var items = new List<BorrowItem>();
        var occupied = new List<PixelRect>();

        foreach (var g in _layout.Groups)
        {
            if (!IsModelShown(g)) continue;

            var saved = new PixelPoint((int)Math.Round(g.X), (int)Math.Round(g.Y));
            var (wDip, hDip) = EstimateSizeDip(g);
            var size = new PixelSize(
                Math.Max(1, (int)Math.Round(wDip * scale)),
                Math.Max(1, (int)Math.Round(hDip * scale)));

            if (NeedsBorrowSpot(g, saved, wDip, hDip))
                items.Add(new BorrowItem(g.Id, new PixelRect(saved, size), size));
            else
                occupied.Add(new PixelRect(saved, size));
        }

        if (items.Count == 0) return;

        foreach (var pair in BorrowLayout.Plan(items, occupied, target.WorkArea, scale))
            _borrowSpots[pair.Key] = pair.Value;

        DesktopLog.Write($"[borrow] 借屏 {target.Signature}：{items.Count} 块分区的原排布搬进工作区");
    }

    /// <summary>
    /// 这块卡要不要参与借屏重排：家屏还在就不用；家屏不在但记着它的边界，窗口自己会按边界等比搬；
    /// 只有「没记签名、坐标又不在任何一块屏上」的老数据才会被夹到同一条边上，才需要重排。
    /// </summary>
    private static bool NeedsBorrowSpot(DesktopGroupModel g, PixelPoint saved, double wDip, double hDip)
    {
        if (MonitorLayout.FindBySignature(g.ScreenSig) is not null) return false;
        if (g.ScreenSig.Length > 0) return MonitorLayout.BoundsOf(g.ScreenSig) is null;
        return MonitorLayout.Holding(saved, wDip, hDip) is null;
    }

    /// <summary>借屏落点的输入指纹：屏的签名表 + 每块在显示分区的坐标、尺寸、家屏与显隐。</summary>
    private static string BorrowStamp(List<MonitorInfo> monitors)
    {
        var sb = new StringBuilder(64 + _layout.Groups.Count * 32);
        foreach (var m in monitors) sb.Append(m.Signature).Append('|');
        sb.Append(_layout.MediaHidden ? '1' : '0')
          .Append(_layout.AcHidden ? '1' : '0')
          .Append(_layout.CameraHidden ? '1' : '0')
          .Append(_layout.LightsHidden ? '1' : '0');

        foreach (var g in _layout.Groups)
        {
            var (w, h) = EstimateSizeDip(g);
            sb.Append(';').Append(g.Id)
              .Append(',').Append((long)Math.Round(g.X))
              .Append(',').Append((long)Math.Round(g.Y))
              .Append(',').Append((long)Math.Round(w))
              .Append(',').Append((long)Math.Round(h))
              .Append(',').Append(g.Shown ? '1' : '0')
              .Append(',').Append(g.ScreenSig);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 借屏落位用的尺寸（DIP）：优先量已经上屏的窗口；没开窗按模型宽度 + 这类卡的典型高度估
    /// （监控卡 16:9 比普通分区高，别按 240 估小了）。
    /// </summary>
    private static (double W, double H) EstimateSizeDip(DesktopGroupModel g)
    {
        var w = g.Width > 1 ? g.Width : BlankZoneGuessW;
        var h = g.IsCamera ? CameraSpotHeightDip
            : g.Height > 1 ? g.Height
            : BlankZoneGuessH;

        if (Windows.TryGetValue(g.Id, out var win))
        {
            if (win.Width > 1) w = win.Width;
            if (win.Height > 1) h = win.Height;
        }

        return (w, h);
    }

    private static void SyncDevices()
    {
        foreach (var vm in Groups) vm.LoadDevices();
    }

    /// <summary>按模型里的 Kind 造对应类型的分区视图模型。</summary>
    private static DesktopZoneVm CreateVm(MainViewModel main, DesktopGroupModel model)
        => model.IsData ? new DataCardVm(main, model)
        : model.IsMedia ? new DesktopMediaVm(main, model)
        : model.IsAc ? new DesktopAcVm(main, model)
        : model.IsCamera ? new DesktopCameraVm(main, model)
        : model.IsLights ? new DesktopLightsVm(main, model)
        : new DesktopGroupVm(main, model);

    /// <summary>
    /// 新建分区并放入设备（「添加到桌面组件」弹窗里的「新建并添加」）。
    /// <paramref name="name"/> 为空时按房间名/设备名自动命名。
    /// </summary>
    public static DesktopGroupVm? CreateGroupWithDevice(MijiaDevice? device, string? name = null)
    {
        if (_main == null || device == null) return null;

        var (x, y) = NextGroupSpot();
        var model = new DesktopGroupModel
        {
            Name = string.IsNullOrWhiteSpace(name)
                ? (string.IsNullOrWhiteSpace(device.RoomName) || device.RoomName == "未分配房间"
                    ? device.Name
                    : device.RoomName)
                : name.Trim(),
            X = x,
            Y = y
        };
        model.Dids.Add(device.CardKey);

        _layout.Groups.Add(model);
        Save();

        var vm = new DesktopGroupVm(_main, model);
        Groups.Add(vm);
        EnsureEnabled();
        OpenWindow(vm);
        _main.AppendLog($"「{device.Name}」已加入新建分区「{vm.Name}」");
        return vm;
    }

    /// <summary>
    /// 「替换设备」：桌面分区里引用旧 did 的卡片全部指向新设备，监控分区的钉住摄像头也一起改。
    /// 新设备已经在同一个分区里时不重复加，直接去掉旧的那张。
    /// 返回改动处数；没初始化桌面（本实例不贴卡）时返回 0，让上层如实报「没改」。
    /// </summary>
    public static int ReplaceDevice(string oldDid, string newDid, IReadOnlyCollection<string>? onlyGroupIds = null)
    {
        if (_layout == null || string.IsNullOrEmpty(oldDid) || string.IsNullOrEmpty(newDid)) return 0;

        var changed = 0;
        foreach (var group in _layout.Groups)
        {
            if (onlyGroupIds != null && !onlyGroupIds.Contains(group.Id)) continue;

            for (var i = group.Dids.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(group.Dids[i], oldDid, StringComparison.Ordinal)) continue;

                changed++;
                group.Dids.RemoveAt(i);
                if (!group.Dids.Contains(newDid, StringComparer.Ordinal))
                    group.Dids.Insert(i, newDid);
            }

            if (string.Equals(group.CameraDid, oldDid, StringComparison.Ordinal))
            {
                group.CameraDid = newDid;
                changed++;
            }
        }

        if (changed == 0) return 0;
        Save();
        SyncDevices();
        return changed;
    }

    /// <summary>
    /// 把设备加入已有分区（「添加到桌面组件」弹窗里点分区行）。
    /// 已在该分区里就不重复加，只把分区亮出来提示它在哪。
    /// </summary>
    public static DesktopGroupVm? AddDeviceToGroup(string groupId, MijiaDevice? device)
    {
        if (_main == null || device == null) return null;

        var model = _layout.Groups.FirstOrDefault(g => g.Id == groupId);
        if (model == null) return null;

        // 媒体 / 空调 / 监控 / 灯光 / 数据卡都是专用卡面（音响播放 / 空调控制 / 实时画面 / 全屋灯光 / 指标卡），
        // 压根没有设备清单：既不能往里塞设备，也不能按 id 给它们套一层设备分区视图模型
        if (model.IsMedia || model.IsAc || model.IsData || model.IsCamera || model.IsLights) return null;

        // 分区窗可能还没建（总开关关着、或刚启动），补一个，保证用户点完立刻能看到结果
        var vm = Groups.OfType<DesktopGroupVm>().FirstOrDefault(g => g.Model.Id == groupId);
        if (vm == null)
        {
            vm = new DesktopGroupVm(_main, model);
            Groups.Add(vm);
        }

        if (!vm.Contains(device.CardKey))
        {
            vm.AddDevice(device);
            _main.AppendLog($"「{device.CardName}」已加入桌面分区「{vm.Name}」");
        }

        EnsureEnabled();
        Save();

        OpenWindow(vm);
        if (Windows.TryGetValue(groupId, out var w)) w.BringToFrontTemporarily();
        return vm;
    }

    /// <summary>
    /// 分区菜单里的「添加分区」：按一键整理的规则（从右到左一列列找空位）摆一块空白设备分区。
    /// <paramref name="near"/> 只用来区分是从哪块卡的菜单点的，落点不再贴着它往外扩。
    /// </summary>
    public static DesktopGroupVm? CreateBlankGroup(DesktopZoneVm near)
    {
        if (_main == null) return null;

        var (x, y) = NextGroupSpot();
        var model = new DesktopGroupModel { Name = "新分区", X = x, Y = y };

        _layout.Groups.Add(model);
        Save();

        var vm = new DesktopGroupVm(_main, model);
        Groups.Add(vm);
        EnsureEnabled();
        OpenWindow(vm);
        _main.AppendLog("已添加空白分区「新分区」");
        return vm;
    }

    /// <summary>空白分区尺寸未知，按一列卡片的典型大小参与占位判断（DIP）。跟随当前宽度档。</summary>
    private static double BlankZoneGuessW => DesktopCardSize.BigWidth;
    private const double BlankZoneGuessH = 240;

    /// <summary>分区之间的最小间距（DIP），避免贴死互相压住边框。</summary>
    private const double GroupGapDip = DesktopCardSize.Gap;

    /// <summary>整屏找空位时的搜索步长（物理像素）。</summary>
    private const double SpotStepPx = 20;

    /// <summary>分区所在屏幕的缩放；没开窗时按主屏缩放近似。</summary>
    private static double GroupScale(string id)
    {
        // macOS 的落位坐标单位是逻辑点（Avalonia 的 Screen.Scaling 恒为 1，Window.Position 也是点），
        // 1 DIP 就等于 1 点；这里的缩放只用来把 DIP 尺寸换算成落位坐标，
        // 不能拿窗口的 RenderScaling（Retina 上是 2），否则间距和卡片尺寸会整体放大一倍。
        if (OperatingSystem.IsMacOS()) return 1;
        if (Windows.TryGetValue(id, out var win) && win.RenderScaling > 0) return win.RenderScaling;
        return MonitorLayout.Fallback()?.Scaling ?? 1;
    }

    /// <summary>
    /// 分区在桌面上的实际矩形（物理像素）：开了窗就量窗口，
    /// 没开窗只能按模型宽度 + 一列卡片的典型高度估，宁可估大不估小。
    /// </summary>
    private static (double X, double Y, double W, double H) OccupiedRect(DesktopGroupModel g)
    {
        var scale = GroupScale(g.Id);
        var wDip = g.Width > 0 ? g.Width : BlankZoneGuessW;
        var hDip = g.Height > 1 ? g.Height : BlankZoneGuessH;

        if (Windows.TryGetValue(g.Id, out var win))
        {
            if (win.Width > 0) wDip = win.Width;
            if (win.Height > 0) hDip = win.Height;
        }

        return (g.X, g.Y, wDip * scale, hDip * scale);
    }

    /// <summary>一枚新分区的占位尺寸（物理像素）。</summary>
    private static (double W, double H) NewGroupSize(double scale)
        => (BlankZoneGuessW * scale, BlankZoneGuessH * scale);

    /// <summary>
    /// 候选落点是否整块落在虚拟桌面以内（四周留一圈边距）：
    /// 贴边的分区往右 / 往下外扩时，算出来的位置会跑到屏幕外，卡片就成了「点了没反应」。
    /// </summary>
    private static bool IsSpotOnScreen(double x, double y, double w, double h)
    {
        const double margin = 24;
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        return x >= vx + margin && y >= vy + margin
               && x + w <= vx + vw - margin && y + h <= vy + vh - margin;
    }

    /// <summary>
    /// 矩形 (x, y, w, h) 与所有现有分区都不相交（四周再留 gap）：
    /// 新分区既不压住别人，也不会被别人盖住。
    /// <paramref name="skip"/> 指定某一块模型不参与判定（给已经在桌面上的卡重新找位用）。
    /// </summary>
    private static bool IsSpotFree(double x, double y, double w, double h, double gap, DesktopGroupModel? skip = null)
    {
        foreach (var g in _layout.Groups)
        {
            if (skip != null && ReferenceEquals(g, skip)) continue;
            var (gx, gy, gw, gh) = OccupiedRect(g);
            if (x < gx + gw + gap && gx < x + w + gap &&
                y < gy + gh + gap && gy < y + h + gap)
                return false;
        }
        return true;
    }

    /// <summary>这张卡这次会不会在桌面上显示：收起的数据卡、关掉的媒体 / 空调 / 监控分区都不算占位置。</summary>
    private static bool IsModelShown(DesktopGroupModel g)
    {
        if (g.IsData) return g.Shown;
        if (g.IsMedia) return !_layout.MediaHidden;
        if (g.IsAc) return !_layout.AcHidden;
        if (g.IsCamera) return !_layout.CameraHidden;
        if (g.IsLights) return !_layout.LightsHidden;
        return true;
    }

    /// <summary>
    /// 落位体检：这块矩形有没有压到「当前显示着」的其它卡片（四周留一个卡间距）。
    /// 不显示的卡、以及卡自己，都不算占用 —— 老卡重新显示时不能拿自己的旧位置把自己挡了。
    /// </summary>
    private static bool IsSpotClearFor(DesktopGroupModel model,
        double x, double y, double w, double h, double gap)
    {
        foreach (var g in _layout.Groups)
        {
            if (ReferenceEquals(g, model) || !IsModelShown(g)) continue;
            var (gx, gy, gw, gh) = OccupiedRect(g);
            if (x < gx + gw + gap && gx < x + w + gap &&
                y < gy + gh + gap && gy < y + h + gap)
                return false;
        }
        return true;
    }

    /// <summary>
    /// 存过的落点还看不看得见：贴着屏幕边缘摆放是用户自己拖的，只要还露出大半就别动；
    /// 换过屏 / 分辨率变小后整块跑到屏幕外，才跟着重摆回可见范围。
    /// </summary>
    private static bool IsCardSpotVisible(double x, double y, double w, double h)
    {
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        var ix = Math.Min(x + w, vx + vw) - Math.Max(x, vx);
        var iy = Math.Min(y + h, vy + vh) - Math.Max(y, vy);
        return ix >= w * 0.5 && iy >= h * 0.5;
    }

    /// <summary>
    /// 一张卡上桌前的最后一道闸：既不能被别的卡压住，也不能压住别的卡。
    /// 位置干净就原样保留（用户手动摆过的地方不乱动）；重叠或跑出屏才按落点规则另找一块空位。
    /// </summary>
    /// <returns>是否真的挪过位置（调用方据此补一次落盘 / 重贴窗口）。</returns>
    private static bool EnsureCardSpotClear(DesktopGroupModel model,
        double widthDip, double heightDip, Func<DesktopGroupModel?, (double X, double Y)> pickSpot)
    {
        var scale = GroupScale(model.Id);
        var w = widthDip * scale;
        var h = heightDip * scale;
        var gap = GroupGapDip * scale;
        double x = model.X, y = model.Y;

        // 有家屏签名 = 位置锚在那块屏上：那块屏暂时不在只是借屏显示（窗口按签名落回去），
        // 不能因为它在「当下这块虚拟桌面」之外就永久搬走 —— 副屏晚枚举到一次，数据卡就再也回不去原位了。
        // 只有没签名的老数据 / 导入配置才按可见性修一次；同屏真的互相压住仍然要避开。
        var visible = model.ScreenSig.Length > 0 || IsCardSpotVisible(x, y, w, h);

        if (visible && IsSpotClearFor(model, x, y, w, h, gap)) return false;

        var (nx, ny) = pickSpot(model);
        if (Math.Abs(nx - x) <= 0.5 && Math.Abs(ny - y) <= 0.5) return false;
        model.X = Math.Round(nx);
        model.Y = Math.Round(ny);
        // 挪到别处（甚至另一块屏）之后，旧的「家屏签名」不能留：卡窗落位会照它把新坐标
        // 又搬回旧屏（PlaceOnHome），等于白挪一趟、还可能重新叠到别的卡上。清空后由窗口
        // 按新落点重新认家屏，OpenWindowCore 再把新签名写回来。
        model.ScreenSig = "";
        return true;
    }

    /// <summary>
    /// 加入/新建分区后把桌面组件总开关打开（走主视图模型属性，保证设置页的开关状态同步）。
    /// </summary>
    private static void EnsureEnabled()
    {
        if (_main == null) return;
        if (!_main.DesktopWidgetsEnabled) _main.DesktopWidgetsEnabled = true;
        else if (!_layout.Enabled) SetEnabled(true);
    }

    /// <summary>
    /// 打开分区 / 数据卡窗并贴到桌面。建窗、贴桌面层、挂合成层全在这一拍同步做完，
    /// 所以这里给整段打一个阶段标记：真卡住时 crash.log 里的 ui-stall 会直接写明是这一拍。
    /// </summary>
    private static void OpenWindow(DesktopZoneVm vm)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        RuntimeDiagnostics.Phase("zone.open");
        try
        {
            OpenWindowCore(vm);
        }
        finally
        {
            RuntimeDiagnostics.Phase("idle");
            var spent = sw.ElapsedMilliseconds;
            if (spent >= SlowOpenMs)
                RuntimeDiagnostics.Note($"zone.open 慢 {spent}ms type={vm.GetType().Name} name={vm.Name}");
        }
    }

    /// <summary>建窗 / 上屏超过这个时长就记一条（正常一台 20~60ms，见 <see cref="OpenWindow"/>）。</summary>
    private const int SlowOpenMs = 200;

    private static void OpenWindowCore(DesktopZoneVm vm)
    {
        if (Windows.ContainsKey(vm.Model.Id)) return;
        // 最后一道闸：桌面归属不在这个实例手里就绝不建窗（ShowAll 已拦，这里兜住其它入口）
        if (!DesktopOwner.IsOwner) return;

        DesktopLog.Write($"[data-card] open begin id={vm.Model.Id} type={vm.GetType().Name} " +
                         $"shown={vm.Model.Shown} x={vm.Model.X:0} y={vm.Model.Y:0} " +
                         $"w={vm.Model.Width:0} h={vm.Model.Height:0}");

        IDesktopWindow win;
        try
        {
            win = vm is DataCardVm card
                ? new DataCardWindow(card)
                : new DesktopGroupWindow(vm);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[data-card] 创建卡窗失败 id={vm.Model.Id}：{ex}");
            _main?.AppendLog($"桌面数据卡创建失败：{ex.Message}");
            return;
        }

        Windows[vm.Model.Id] = win;
        // 记着这块窗有没有被计入「桌面可见」：Closed 可能在 Show 失败后也触发（下面兜底 Close），
        // 没加上去就不能减，否则计数会变负、组件窗全关也会被当成"还在显示"。
        var counted = false;
        win.Window.Closed += (_, _) =>
        {
            if (counted)
            {
                counted = false;
                Interlocked.Decrement(ref _visibleWindowCount);
            }
            if (Windows.TryGetValue(vm.Model.Id, out var cur) && ReferenceEquals(cur, win))
                Windows.Remove(vm.Model.Id);
        };

        try
        {
            win.Window.Show();
            counted = true;
            Interlocked.Increment(ref _visibleWindowCount);
            DesktopLog.Write($"[data-card] open ok id={vm.Model.Id} hwnd=0x{win.Handle:X}");
            // 新卡贴到 Z 序最底时，已有卡片的宿主 / 投影还留在它上面：全部重新沉到全部卡片之下
            Dispatcher.UIThread.Post(RepinAllGlass, DispatcherPriority.Render);
            // 有卡片上桌了才开始核对「显示桌面」有没有把桌面盖到卡片上来
            WatchDesktopLayer();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[data-card] 显示卡窗失败 id={vm.Model.Id}：{ex}");
            _main?.AppendLog($"桌面数据卡显示失败：{ex.Message}");
            Windows.Remove(vm.Model.Id);
            try { win.Close(); } catch { /* 窗口没建起来：关窗失败不能掩盖原始异常 */ }
            return;
        }

        // 新建的分区、以及没有签名记录的老数据：把眼下这块屏记成它的家。
        // 借用别的屏期间（IsExiled）不记，否则临时落点会被当成家，屏回来也就不回去了。
        if (vm.Model.ScreenSig.Length == 0 && !win.IsExiled)
        {
            var sig = win.CurrentScreenSignature();
            if (sig.Length > 0)
            {
                vm.Model.ScreenSig = sig;
                Save();
            }
        }
    }

    /// <summary>
    /// 放回全部分区（双击桌面、托盘菜单、设置页开总开关都走这里）。
    ///
    /// **一律渐进**：建一块窗（XAML 树 + 贴桌面层 + 玻璃宿主 + 首帧呈现）实测 30~200ms，
    /// 十几二十块连着做就是近一秒的同步阻塞（19 块实测 829ms）。
    /// 这一秒里界面线程一直占着：Avalonia 排不上布局与渲染 → 卡片窗已经解除 cloak 却还是一片空白，
    /// 而玻璃宿主是原生合成层、不受界面线程影响，于是先上屏的只有那层磨砂 ——
    /// 用户看到的就是「双击后连续闪几次模糊底、然后卡片才一起冒出来」。
    /// 拆成一拍一块之后，每块窗建完就交回消息循环，渲染紧接着跑完再建下一块，
    /// 卡片跟着自己的磨砂一起出现，界面全程不冻。
    /// </summary>
    public static void ShowAll() => ShowAllCore();

    /// <summary>
    /// 启动路径：同样一拍建一块，主界面先上屏，分区在随后两三秒里陆续出现。
    /// </summary>
    public static void ShowAllOnStartup() => ShowAllCore();

    private static void ShowAllCore()
    {
        if (_main == null) return;
        // 未登录 / 切号中的过渡帧：账号数据已清空，不能再按旧布局补默认数据卡并写盘
        if (!AccountScopedData.HasAccount || !_main.IsLoggedIn) return;
        // 隐私锁定锁着时任何入口都不许把卡片放回桌面（双击、快捷键、登录恢复都会走到这里）
        if (PrivacyLock.IsLocked) return;
        if (!DesktopOwner.IsOwner)
        {
            // 桌面在别的实例手里（设置页打开开关 / 重新登录 / 双击桌面都会走到这里）：
            // 只提示一次，不去动配置，更不去建窗
            if (!_notOwnerLogged)
            {
                _notOwnerLogged = true;
                _main.AppendLog("桌面组件正由另一个 MiHomeHub 实例显示，本实例不再叠加");
            }
            return;
        }
        EnsureMediaGroup();
        EnsureAcGroup();
        EnsureLightsGroup();
        EnsureDefaultDataCards();

        // 数据卡先上桌：它们只是一张卡面，建窗最轻，开屏时还能先用骨架占位；
        // 设备分区建窗慢，排在后面慢慢补，不会把上次就在的数据卡拖到启动末尾才出现。
        var pending = new Queue<DesktopGroupModel>();
        foreach (var model in _layout.Groups.ToList().OrderBy(m => m.IsData ? 0 : 1))
        {
            if (model.IsMedia && _layout.MediaHidden) continue;
            if (model.IsAc && _layout.AcHidden) continue;
            // 监控分区默认关着，只有用户在设置里打开过才上桌面
            if (model.IsCamera && _layout.CameraHidden) continue;
            if (model.IsLights && _layout.LightsHidden) continue;
            // 启动时绝不按「当下看到的屏」改写监控卡的存档坐标：开机自启时副屏常常晚几秒才枚举到，
            // 那块屏暂时不在只是借屏显示（见 DesktopGroupWindow.ApplyModelPosition），
            // 屏回来会按 ScreenSig 落回原位。以前在这里做「摆回可见范围」的硬修复，
            // 副屏没就绪时会把监控卡永久搬到主屏并落盘，用户看到的就是每次启动位置都在变。
            // 换过屏 / 分辨率变小这类真的看不见的情况，窗口自己的借屏逻辑也会兜住。
            // 数据卡关闭只收起窗口、保留配置；下次启动也不该自己冒出来
            // 开发模式关闭时，标了 DeveloperOnly 的新功能卡（如电网）即使配置里开着也不上桌
            if (model.IsData && (!model.Shown || !DataCardCatalog.IsAvailable(model.Metric))) continue;
            if (Groups.Any(g => g.Model.Id == model.Id)) continue;
            pending.Enqueue(model);
        }

        _showQueue = pending;
        PumpShowQueue();
    }

    /// <summary>还没上桌的分区队列（启动与双击显示共用）；收起总开关时清空，免得关掉之后还一块块往回建。</summary>
    private static Queue<DesktopGroupModel>? _showQueue;

    /// <summary>一拍建一块，然后把控制权交回消息循环（Background 优先级：渲染与输入都排在前面）。</summary>
    private static void PumpShowQueue()
    {
        var queue = _showQueue;
        if (queue is not { Count: > 0 })
        {
            var drained = _showQueue != null;
            _showQueue = null;
            if (drained) ReapplyBorrowedWindows();
            return;
        }

        ShowModel(queue.Dequeue());
        // 这一拍刚建的那块窗会在本次消息循环里排上布局与渲染，
        // 下一块等它画完再建 —— 否则又会攒成一整段界面线程的同步阻塞。
        Dispatcher.UIThread.Post(PumpShowQueue, DispatcherPriority.Background);
    }

    /// <summary>
    /// 全部放完后再给借屏落位补排一次：分区卡的高度由内容撑开，建窗之前只能按典型值估
    /// （十台设备的分区实际能到九百多高），估矮了别人就会摆到它脚下。
    /// 这时每扇窗都已经量过，按实测尺寸重算一遍最准；家屏在、或压根没有借屏分区时什么都不做。
    /// </summary>
    private static void ReapplyBorrowedWindows()
    {
        if (!DesktopOwner.IsOwner || _borrowSpots.Count == 0) return;
        foreach (var win in Windows.Values.ToList())
        {
            if (!win.IsExiled) continue;
            try { win.ReapplyPlacement(); } catch { /* 单块重摆失败不动其它卡，下一轮显示变化还会再排 */ }
        }
    }

    private static void ShowModel(DesktopGroupModel model)
    {
        if (_main == null) return;
        if (Groups.Any(g => g.Model.Id == model.Id)) return;
        var vm = CreateVm(_main, model);
        Groups.Add(vm);
        OpenWindow(vm);
    }

    public static void HideAll()
    {
        // 还没轮到的那几块不必再建了（启动与双击显示的队列共用一份）
        _showQueue = null;

        // 双击桌面收起 / 关总开关都走这里：这一拍要能看清是谁在占界面线程，
        // 真卡住时 crash.log 的 ui-stall 会直接指到这一段（以前它停在 idle 上，说不清是谁）。
        RuntimeDiagnostics.Phase("desktop.hide");
        var total = System.Diagnostics.Stopwatch.StartNew();

        var closing = Windows.Values.ToList();
        Windows.Clear();

        // ① 先让画面立刻消失：摘掉磨砂宿主的全部内容 + cloak 卡窗，一扇不到 0.5ms。
        //    收起时贵的是销毁（实测每扇 10~15ms，19 扇合起来 170~260ms 的界面线程阻塞），
        //    而这一下正好落在用户双击完、盯着桌面的时候 —— 看着就是「收起要卡一下」。
        //    消失与销毁拆开之后，画面立刻干净，销毁交给后面几拍慢慢做（见 QueueClose）。
        var step = System.Diagnostics.Stopwatch.StartNew();
        foreach (var win in closing)
        {
            try { win.HideNow(); } catch { /* 隐藏失败也照样接着关 */ }
        }
        var hideMs = step.ElapsedMilliseconds;

        // ② 摘订阅 / 停流：很快，且必须与画面同步做（相机停流不能等窗口销毁）
        step.Restart();
        foreach (var vm in Groups)
        {
            if (vm is DesktopMediaVm media) media.Detach();
            if (vm is DesktopAcVm ac) ac.Detach();
            if (vm is DesktopCameraVm camera) camera.Detach();
            if (vm is DesktopGroupVm group) group.Detach();
            if (vm is DesktopLightsVm lights) lights.Detach();
            if (vm is DataCardVm card) card.Detach();
            CloseGroupDialogs(vm);
        }
        var detachMs = step.ElapsedMilliseconds;

        Groups.Clear();
        NotifyGroupsChanged();
        RuntimeDiagnostics.Phase("idle");

        // 收起本身超过这个时长就记一条：现在正常只有几毫秒（画面已在 ① 消失），
        // 明显更长说明卡在某扇窗的 cloak 或某个分区的 Detach（相机停流）上。
        if (total.ElapsedMilliseconds >= SlowHideMs)
            RuntimeDiagnostics.Note($"desktop.hide 慢 {total.ElapsedMilliseconds}ms " +
                                    $"windows={closing.Count} hide={hideMs}ms detach={detachMs}ms");

        // ③ 窗口本身留到后面几拍再销毁，界面线程不再被一段近 300ms 的销毁整段占住
        if (closing.Count == 0) TrimAfterHide();
        else QueueClose(closing);
    }

    /// <summary>待销毁的窗口：收起时先让它们不可见，再分批 <c>Close()</c>（见 <see cref="HideAll"/>）。</summary>
    private static readonly Queue<IDesktopWindow> _pendingCloses = new();

    /// <summary>一拍关几扇：每扇 10~15ms，3 扇约 40ms —— 肉眼只是一两帧的轻微顿感，不会卡住鼠标。</summary>
    private const int ClosePerPump = 3;

    private static void QueueClose(List<IDesktopWindow> closing)
    {
        foreach (var win in closing) _pendingCloses.Enqueue(win);
        if (_closePumpRunning) return;
        _closePumpRunning = true;
        // Background：输入与渲染都排在前面，销毁只在这轮消息循环空闲时做
        try
        {
            Dispatcher.UIThread.Post(PumpCloses, DispatcherPriority.Background);
        }
        catch
        {
            // 消息循环已经停了（退出途中）：当场关完，别把窗口留在桌面上
            while (_pendingCloses.Count > 0)
            {
                var win = _pendingCloses.Dequeue();
                try { win.Close(); } catch { }
            }
            _closePumpRunning = false;
            TrimAfterHide();
        }
    }

    /// <summary>
    /// 关掉一块桌面窗（关闭卡片、解散分区都走这里）。
    /// macOS 上不在当前这一拍同步销毁：这些入口都发生在 AppKit 处理一次点击的回调里
    /// （右键菜单点「关闭卡片」、快捷键收起、设置页拨开关），当场销毁 NSWindow 会偶发把进程带走。
    /// 先让它从画面上消失，销毁排到后面的空闲拍，与 <see cref="HideAll"/> 同一套。
    /// </summary>
    private static void RetireWindow(IDesktopWindow win)
    {
        if (!OperatingSystem.IsMacOS())
        {
            try { win.Close(); } catch { /* 关窗失败不影响后续 */ }
            return;
        }

        try { win.HideNow(); } catch { /* 隐藏失败也照样排队销毁 */ }
        QueueClose(new List<IDesktopWindow> { win });
    }

    private static bool _closePumpRunning;

    private static void PumpCloses()
    {
        for (var i = 0; i < ClosePerPump && _pendingCloses.Count > 0; i++)
        {
            var win = _pendingCloses.Dequeue();
            try { win.Close(); } catch { /* 关窗失败不影响后续 */ }
        }

        if (_pendingCloses.Count > 0)
        {
            Dispatcher.UIThread.Post(PumpCloses, DispatcherPriority.Background);
            return;
        }
        _closePumpRunning = false;
        // 全部销毁完再回收：控件树和合成纹理这时才真成垃圾
        TrimAfterHide();
    }

    /// <summary>收起全部窗口这一拍超过这个时长就记一条（正常几毫秒，见 <see cref="HideAll"/>）。</summary>
    private const int SlowHideMs = 150;

    /// <summary>
    /// 分区窗关完后，窗口里的控件树和合成纹理都成了垃圾。
    /// 主界面不在前台（双击隐藏、关掉总开关后收进托盘）时顺手回收；
    /// 主界面还开着（设置页关开关、退出登录）就不在这里做完整 GC，免得冻住看得见的界面。
    /// </summary>
    private static void TrimAfterHide()
    {
        var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (main is { IsVisible: true } && main.WindowState != WindowState.Minimized) return;
        // 等合成器把刚关掉的窗口画面放掉，再收才收得干净。
        // 这个延迟同时是「别落在双击下一下」的安全距离：收组件的人往往一两秒内还会再双击放回来，
        // 3 秒后他手上的动作已经结束了（回收本身不阻塞界面，见 MemoryTrimmer.TrimReleasedUi）。
        MemoryTrimmer.TrimReleasedUi(delayMilliseconds: 3000);
    }

    /// <summary>
    /// 退出登录会把分区窗全部收起（见 <see cref="HideAll"/>），重新登录后按原布局整批放回桌面。
    /// 总开关关着（设置里关掉、托盘或双击桌面收起的都算）时保持收起，不该被一次登录顶回来。
    /// 设备分区的内容会由主视图模型在设备到手后经 <see cref="SyncDevices"/> 重绑。
    /// </summary>
    /// <summary>
    /// 切号 / 退出登录后重读当前账号的桌面布局：先收起旧窗口，再按账号目录里的配置重建内存布局，
    /// 未登录时读到的是「关闭 + 无分组」，桌面不会残留上个账号的卡片；登录后由 RestoreAfterLogin 放回。
    /// </summary>
    public static void ReloadForAccount()
    {
        if (!_initialized) return;
        HideAll();
        _showQueue = null;
        _borrowSpots.Clear();
        _borrowStamp = "";
        _layout = DesktopGroupStore.Load();
        ApplyCardSizeForScreen();
        NormalizeLayoutOnce();
        NormalizeCardWidths();
        NotifyGroupsChanged();
        DesktopDoubleClickHook.Sync();
        DataCardStateChanged?.Invoke();
    }

    public static void RestoreAfterLogin()
    {
        if (_main == null || !AccountScopedData.HasAccount || !_main.IsLoggedIn || !WidgetsVisible) return;
        ShowAll();
        NotifyGroupsChanged();
    }

    /// <summary>总开关：关掉只收起窗口，配置与分区内容保留。</summary>
    public static void SetEnabled(bool on)
    {
        _layout.Enabled = on;
        if (on) ShowAll();
        else HideAll();
        NotifyGroupsChanged();
        Save();
        // 桌面上没有分区时，那条「双击桌面切换」的全局鼠标钩子没有必要挂着
        DesktopDoubleClickHook.Sync();
    }

    /// <summary>
    /// 双击桌面空白：收起 / 放回所有分区。
    /// 拨的就是设置页那枚总开关，收起的决定写进 desktop.json —— 下次启动保持收起，
    /// 不再像以前那样只对本次运行有效、重启又自己冒回来。
    /// </summary>
    public static void ToggleVisibilityFromDesktop()
    {
        if (_main == null) return;
        if (PrivacyLock.IsLocked) return;
        _main.DesktopWidgetsEnabled = !WidgetsVisible;
    }

    /// <summary>
    /// 托盘菜单的「显示 / 隐藏桌面组件」：同样拨总开关并落盘，与双击桌面共用一条路径。
    /// </summary>
    public static void ToggleFromTray()
    {
        if (_main == null) return;
        if (PrivacyLock.IsLocked) return;
        _main.DesktopWidgetsEnabled = !WidgetsVisible;
    }

    /// <summary>光标是否落在任意一块桌面分区窗里（双击桌面的空白判定要排除它们）。</summary>
    public static bool IsPointOnDesktopWidget(int x, int y)
    {
        foreach (var win in Windows.Values)
        {
            // 用 Avalonia 自己的几何算，不走 Win32：macOS 上没有 HWND，GetWindowRect 不可用。
            // 坐标一律按逻辑点：Windows 上 Win32 给的是物理像素、要乘 RenderScaling；
            // macOS 上 Position/Bounds 与光标坐标本来就是逻辑点（Screen.Scaling 恒 1），
            // 再乘一次 RenderScaling（=2）会把判定范围整整放大一倍。
            var scale = OperatingSystem.IsMacOS() ? 1d : (win.RenderScaling <= 0 ? 1d : win.RenderScaling);
            var origin = win.Window.Position;
            var width = (int)Math.Round(win.Window.Bounds.Width * scale);
            var height = (int)Math.Round(win.Window.Bounds.Height * scale);
            if (width <= 0 || height <= 0) continue;
            if (x >= origin.X && x < origin.X + width
                && y >= origin.Y && y < origin.Y + height)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 光标是否正压在某块桌面组件上。macOS 的激活看门狗用它区分「点卡片」和「点 Dock」：
    /// 点卡片同样会让应用上前台，那一下不能把最小化的主界面叫回来（双击卡片空白处就会中招）。
    /// </summary>
    public static bool IsCursorOnDesktopWidget()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (Windows.Count == 0) return false;
        if (!MacOS.MacOsCursor.TryGet(out var point)) return false;
        return IsPointOnDesktopWidget(point.X, point.Y);
    }

    /// <summary>桌面上分区增减后回调主视图模型：后台降频轮询要不要继续由它重新判定。</summary>
    private static void NotifyGroupsChanged() => _main?.RecheckBackgroundPolling();

    /// <summary>桌面数据卡状态变化：设置页摘要与编辑弹窗据此刷新自己的开关。</summary>
    private static void NotifyDataCardStateChanged() => DataCardStateChanged?.Invoke();

    public static void RemoveGroup(DesktopZoneVm vm)
    {
        _layout.Groups.RemoveAll(g => g.Id == vm.Model.Id);
        Groups.Remove(vm);
        if (Windows.Remove(vm.Model.Id, out var win))
        {
            RetireWindow(win);
        }
        if (vm is DesktopMediaVm media) media.Detach();
        if (vm is DesktopAcVm ac) ac.Detach();
        if (vm is DesktopCameraVm camera) camera.Detach();
        if (vm is DesktopGroupVm group) group.Detach();
        if (vm is DesktopLightsVm lights) lights.Detach();
        if (vm is DataCardVm card) card.Detach();
        // 这个分区开着的弹窗一起收掉，避免对着已解散的分区操作
        CloseGroupDialogs(vm);
        NotifyGroupsChanged();
        Save();
    }

    /// <summary>
    /// 开启桌面组件时确保桌面上有一块媒体分区：只种一次。
    /// 用户手动「关闭媒体分区」后 <see cref="DesktopLayout.MediaHidden"/> 置位，不再自动放回，
    /// 想再要只能去设置页重新打开。
    /// </summary>
    private static void EnsureMediaGroup()
    {
        if (_main == null || _layout.MediaHidden) return;
        if (_layout.Groups.Any(g => g.IsMedia)) return;
        _layout.Groups.Add(RestoredMediaModel());
        Save();
    }

    /// <summary>
    /// 开启桌面组件时确保桌面上有一块空调分区：只种一次。
    /// 用户手动「关闭空调分区」后 <see cref="DesktopLayout.AcHidden"/> 置位，不再自动放回，
    /// 想再要只能去设置页重新打开。
    /// </summary>
    private static void EnsureAcGroup()
    {
        if (_main == null || _layout.AcHidden) return;
        if (_layout.Groups.Any(g => g.IsAc)) return;
        _layout.Groups.Add(RestoredAcModel());
        Save();
    }

    /// <summary>首次进桌面组件时默认投放的数据卡（常用大卡；空气小卡按需手动添加）。</summary>
    private static readonly string[] DefaultDataCardKeys =
    {
        DataCardCatalog.Temp,
        DataCardCatalog.Hum,
        DataCardCatalog.Power,
        DataCardCatalog.Grid,
        DataCardCatalog.Water,
        DataCardCatalog.Gas,
        DataCardCatalog.Tds,
        DataCardCatalog.Scale,
        DataCardCatalog.Weather,
    };

    /// <summary>
    /// 数据卡默认投放：只在从没出现过任何数据卡配置时种一次，
    /// 按与手动添加相同的落位规则把常用大卡摆上桌；之后用户关掉、移除都不再自动补回。
    /// </summary>
    private static void EnsureDefaultDataCards()
    {
        if (_main == null || _layout.DataCardsSeeded) return;
        _layout.DataCardsSeeded = true;

        // 已有数据卡配置（哪怕全是收起的）就尊重用户当前的选择，不再替他加卡
        if (_layout.Groups.Any(g => g.IsData))
        {
            Save();
            return;
        }

        foreach (var key in DefaultDataCardKeys)
        {
            var def = DataCardCatalog.Find(key);
            if (def is null || !DataCardCatalog.IsAvailable(key)) continue;
            var (x, y) = NextCardSpot(def);
            _layout.Groups.Add(new DesktopGroupModel
            {
                Kind = DesktopGroupModel.ZoneData,
                Name = def.Title,
                Metric = key,
                Width = def.DefaultWidth,
                Height = def.DefaultHeight,
                X = Math.Round(x),
                Y = Math.Round(y),
            });
        }

        Save();
    }

    /// <summary>
    /// 媒体分区重新出现时的模型：上一次摆过就回原位，从没摆过才按默认落点挑空位。
    /// 位置按模型里的 DIP 坐标（虚拟桌面左上角）还原，换分辨率/多屏也算得回来。
    /// </summary>
    private static DesktopGroupModel RestoredMediaModel()
    {
        var spot = _layout.MediaSpot;
        if (spot == null) return NewMediaModel();
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneMedia,
            Name = "媒体",
            X = FitZoneX(spot.X, SpotWidth(spot.Width)),
            Y = spot.Y,
            Width = SpotWidth(spot.Width),
            Height = SpotHeight(spot.Height),
            ScreenSig = spot.ScreenSig ?? "",
        };
    }

    /// <summary>空调分区重新出现时的模型：规则同媒体分区，上次在哪儿就在哪儿。</summary>
    private static DesktopGroupModel RestoredAcModel()
    {
        var spot = _layout.AcSpot;
        if (spot == null) return NewAcModel();
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneAc,
            Name = "空调",
            X = FitZoneX(spot.X, SpotWidth(spot.Width)),
            Y = spot.Y,
            Width = SpotWidth(spot.Width),
            Height = SpotHeight(spot.Height),
            ScreenSig = spot.ScreenSig ?? "",
        };
    }

    /// <summary>记下来的宽度可能缺失或越界（老数据、手工改过的配置），夹回合法范围。</summary>
    private static double SpotWidth(double width)
        => width <= 0 ? DesktopGroupModel.DefaultWidth
        : Math.Clamp(width, DesktopGroupModel.MinWidth, DesktopGroupModel.MaxWidth);

    /// <summary>
    /// 宽度统一到 400 后，老坐标是给 300 / 320 宽算的：贴着右缘的分区会探出屏外。
    /// 还原落位时把 X 夹回虚拟桌面内，让它整块都看得见；Y 不动。
    /// </summary>
    private static double FitZoneX(double x, double width)
    {
        var (vx, _, vw, _) = DesktopEmbed.VirtualScreen();
        var max = Math.Max(vx + 8, vx + vw - width - 8);
        return Math.Round(Math.Clamp(x, vx + 8, max));
    }

    /// <summary>
    /// 记录当前屏工作区的逻辑宽度，便于排查缩放 / 多屏下的落位问题；
    /// 桌面组件统一使用 <see cref="DesktopCardSize.BigWidth"/> = 440，不再按屏幕大小分档。
    /// 启动时算一次即可 —— 桌面卡窗口不随屏幕热插拔重建。
    /// </summary>
    private static void ApplyCardSizeForScreen()
    {
        var monitor = MonitorLayout.Fallback();
        if (monitor is null)
        {
            DesktopLog.Write($"[desk-size] work=unknown width={DesktopCardSize.BigWidth:F0}");
            return;
        }

        var scaling = monitor.Value.Scaling;
        if (scaling <= 0) scaling = 1;
        var workDip = monitor.Value.WorkArea.Width / scaling;
        DesktopLog.Write($"[desk-size] work={workDip:F0}DIP width={DesktopCardSize.BigWidth:F0}");
    }

    /// <summary>宽度低于它就认为这张数据卡被「切成小卡」了（旧档 194 / 新档 162，都远低于大卡 336/400）。</summary>
    private const double CompactWidthCeiling = 250;

    /// <summary>
    /// 每次启动把配置里的卡片宽度夹回合法范围：大卡 200~800，小卡 150~400（见 <see cref="DesktopCardSize"/>）。
    /// 早就不是「统一锁死」那套了 —— 桌面四周都能拖，用户拖出来的宽度是有效选择，
    /// 这里只在配置坏了（缺失 / 越界）时收一收，不会再把 600 宽拉回 400。
    /// 高度不动。
    /// </summary>
    private static void NormalizeCardWidths()
    {
        var changed = false;
        foreach (var g in _layout.Groups)
        {
            if (!g.IsData) continue;

            // 小卡档 = 空气小卡，或被切成小卡的大卡（高度 100 这一档）
            var compact = DataCardCatalog.Find(g.Metric) is { Compact: true }
                          || (g.Height > 0 && g.Height < DesktopCardSize.CardMinHeight);

            var min = compact ? DesktopCardSize.CompactMinWidth : DesktopCardSize.CardMinWidth;
            var max = compact ? DesktopCardSize.CompactMaxWidth : DesktopCardSize.CardMaxWidth;
            var fallback = compact ? DesktopCardSize.SmallWidth : DesktopCardSize.BigWidth;
            var width = Math.Clamp(g.Width > 0 ? g.Width : fallback, min, max);

            if (Math.Abs(g.Width - width) > 0.5)
            {
                g.Width = width;
                changed = true;
            }
        }

        if (changed) Save();
    }

    /// <summary>当前布局迁移版本。尺寸 / 排布规则变档时 +1（见 <see cref="NormalizeLayoutOnce"/>）。</summary>
    private const int CurrentLayoutVersion = 3;

    // 迁移用的旧宽度档：统一档 400 / 小屏 336，空气小卡 194 / 162。
    private const double LegacyWideBigWidth = 400;
    private const double LegacyNarrowBigWidth = 336;
    private const double LegacyWideSmallWidth = 194;
    private const double LegacyNarrowSmallWidth = 162;

    /// <summary>
    /// 首次升级到统一宽度时把老摆法归一（只跑一次，靠 <see cref="DesktopLayout.LayoutVersion"/> 记住）：
    /// v1 → v2 把老配置里 300 / 320 / 336 这类宽度收到 400 档、空气小卡 194×100，
    /// 两张空气小卡原本同列一上一下紧挨的改并排（194 + 12 + 194 = 400）；
    /// v2 → v3 把仍停在旧默认档（400 / 336、小卡 194 / 162）的组件统一放宽到 440 / 214，
    /// 让设备分区默认宽度就放得下两张卡；用户自己拖出来的其它尺寸原样保留。
    /// </summary>
    private static void NormalizeLayoutOnce()
    {
        if (_layout.LayoutVersion >= CurrentLayoutVersion) return;

        if (_layout.LayoutVersion < 2)
        {
            foreach (var g in _layout.Groups)
            {
                if (g.IsData)
                {
                    var def = DataCardCatalog.Find(g.Metric);
                    if (def is { Compact: true } || (g.Width > 0 && g.Width < CompactWidthCeiling))
                    {
                        // 空气小卡、以及被人手动切成小卡的大卡：跟随那一档的小卡宽度（先落到旧档，下一步统一放宽）
                        g.Width = LegacyWideSmallWidth;
                        g.Height = DesktopCardSize.SmallHeight;
                    }
                    else
                    {
                        g.Width = LegacyWideBigWidth;
                    }
                }
                else
                {
                    g.Width = LegacyWideBigWidth;
                }
            }

            NormalizeAirPairOnce();
            _layout.LayoutVersion = 2;
        }

        if (_layout.LayoutVersion < 3)
        {
            WidenLegacyDefaultsOnce();
            _layout.LayoutVersion = 3;
        }

        Save();
    }

    private static bool Approx(double a, double b) => Math.Abs(a - b) < 0.5;

    /// <summary>
    /// v2 → v3：旧默认宽度统一放宽到 440（大卡 / 分区）与 214（空气小卡）。
    /// 宽度变宽后按排列方向把同排组件顺次让开，保住原来的列间隙与相对位置，不叠在一起；
    /// 用户拉过的非默认宽度不参与这次迁移。
    /// </summary>
    private static void WidenLegacyDefaultsOnce()
    {
        var leftToRight = AppSettingsStore.ArrangeLeftToRight;
        var changed = false;

        foreach (var g in _layout.Groups)
        {
            var compact = g.IsData
                          && (DataCardCatalog.Find(g.Metric) is { Compact: true }
                              || (g.Height > 0 && g.Height < DesktopCardSize.CardMinHeight));
            var oldWidth = g.Width;
            double newWidth = 0;

            if (compact)
            {
                if (Approx(oldWidth, LegacyWideSmallWidth) || Approx(oldWidth, LegacyNarrowSmallWidth))
                    newWidth = DesktopCardSize.SmallWidth;
            }
            else if (Approx(oldWidth, LegacyWideBigWidth) || Approx(oldWidth, LegacyNarrowBigWidth))
            {
                newWidth = DesktopCardSize.BigWidth;
            }

            if (newWidth <= 0 || Approx(oldWidth, newWidth)) continue;

            var scale = GroupScaleForMigration(g);
            var deltaPx = (newWidth - oldWidth) * scale;
            g.Width = newWidth;

            // 从右到左排的布局贴右缘：保持右边缘不动、向左加宽；从左到右保持左边缘不动。
            if (!leftToRight) g.X -= deltaPx;
            changed = true;
        }

        if (changed) ReflowAfterWiden(leftToRight);
        WidenLegacySpot(_layout.MediaSpot);
        WidenLegacySpot(_layout.AcSpot);
        WidenLegacySpot(_layout.CameraSpot);
    }

    private static void WidenLegacySpot(ZoneSpot? spot)
    {
        if (spot is null) return;
        if (Approx(spot.Width, LegacyWideBigWidth) || Approx(spot.Width, LegacyNarrowBigWidth))
            spot.Width = DesktopCardSize.BigWidth;
    }

    /// <summary>迁移时按组件当前落点找所在屏的缩放；还没建窗时用坐标估算，拿不到屏回主屏。</summary>
    private static double GroupScaleForMigration(DesktopGroupModel g)
    {
        var (wDip, hDip) = EstimateSizeDip(g);
        var saved = new PixelPoint((int)Math.Round(g.X), (int)Math.Round(g.Y));
        var monitor = MonitorLayout.Holding(saved, wDip, hDip) ?? MonitorLayout.Fallback();
        var scale = monitor is { Scaling: > 0 } m ? m.Scaling : 1;
        return scale > 0 ? scale : 1;
    }

    /// <summary>
    /// 宽度统一放宽后把互相叠到的组件按排列方向顺次推开（只影响这次被放宽的列，其余组件作为障碍跟着让位）：
    /// 从右到左从最右一列往左处理、碰到右边已摆好的组件就往左推，从左到右反过来。
    /// 上下不相交的组件不互相影响，仍留在各自那一列。
    /// </summary>
    private static void ReflowAfterWiden(bool leftToRight)
    {
        var items = new List<ReflowItem>(_layout.Groups.Count);
        foreach (var g in _layout.Groups)
        {
            var (wDip, hDip) = EstimateSizeDip(g);
            var scale = GroupScaleForMigration(g);
            items.Add(new ReflowItem(g, g.X, wDip * scale, hDip * scale, scale));
        }

        var ordered = leftToRight
            ? items.OrderBy(i => i.X).ThenBy(i => i.Y)
            : items.OrderByDescending(i => i.X + i.Width).ThenBy(i => i.Y);
        var placed = new List<ReflowItem>(items.Count);

        foreach (var item in ordered)
        {
            var gap = GroupGapDip * item.Scale;
            if (leftToRight)
            {
                var x = item.X;
                foreach (var p in placed)
                {
                    if (!VerticalOverlap(item, p)) continue;
                    var min = p.X + p.Width + gap;
                    if (x < min) x = min;
                }
                item.X = x;
            }
            else
            {
                var x = item.X;
                foreach (var p in placed)
                {
                    if (!VerticalOverlap(item, p)) continue;
                    var max = p.X - gap - item.Width;
                    if (x > max) x = max;
                }
                item.X = x;
            }

            placed.Add(item);
        }

        foreach (var item in items)
            item.Group.X = Math.Round(item.X);
    }

    private static bool VerticalOverlap(ReflowItem a, ReflowItem b)
        => a.Y < b.Y + b.Height - 0.5 && b.Y < a.Y + a.Height - 0.5;

    private sealed class ReflowItem
    {
        public ReflowItem(DesktopGroupModel group, double x, double width, double height, double scale)
        {
            Group = group;
            X = x;
            Y = group.Y;
            Width = width;
            Height = height;
            Scale = scale;
        }

        public DesktopGroupModel Group { get; }
        public double X { get; set; }
        public double Y { get; }
        public double Width { get; }
        public double Height { get; }
        public double Scale { get; }
    }

    /// <summary>
    /// 把「两张空气小卡同列上下叠放」改成并排：优先用右边半格，被别的组件占了就整对找最近的 400 宽空位。
    /// </summary>
    private static void NormalizeAirPairOnce()
    {
        var airs = _layout.Groups
            .Where(g => g.IsData && DataCardCatalog.IsAir(g.Metric) && g.Shown)
            .ToList();
        if (airs.Count < 2) return;

        foreach (var below in airs)
        {
            var above = airs.FirstOrDefault(o =>
                !ReferenceEquals(o, below)
                && Math.Abs(o.X - below.X) < 1
                && Math.Abs(below.Y - (o.Y + o.Height + DesktopCardSize.Gap)) < 1);
            if (above == null) continue;

            var x = above.X + LegacyWideSmallWidth + DesktopCardSize.Gap;
            if (IsRectFreeExcept(x, above.Y, LegacyWideSmallWidth, DesktopCardSize.SmallHeight, above, below)
                && x + DesktopCardSize.SmallWidth <= (MonitorLayout.Fallback() is { } fm
                        ? (fm.WorkArea.X + fm.WorkArea.Width) / Math.Max(fm.Scaling, 0.1)
                        : 2552) - 8)
            {
                below.X = x;
                below.Y = above.Y;
                continue;
            }

            // 右边半格被监控卡之类占住：整对挪到最近的一块 400 宽空位，保证还是并排
            var (px, py) = NearestFreePairSpot(above, below);
            if (px < 0) continue;

            above.X = px;
            above.Y = py;
            below.X = px + LegacyWideSmallWidth + DesktopCardSize.Gap;
            below.Y = py;
        }
    }

    /// <summary>找离原位最近、整行 400 宽放得下两张小卡的空位；找不到返回 (-1, -1)。</summary>
    private static (double X, double Y) NearestFreePairSpot(DesktopGroupModel a, DesktopGroupModel b)
    {
        const double margin = 24;
        const double step = 16;
        var monitor = MonitorLayout.Fallback();
        var scale = monitor is { } m && m.Scaling > 0 ? m.Scaling : 1;
        var area = monitor?.WorkArea ?? new PixelRect(0, 0, 1920, 1080);
        var left = area.X / scale + margin;
        var top = area.Y / scale + margin;
        var right = (area.X + area.Width) / scale - margin;
        var bottom = (area.Y + area.Height) / scale - margin;
        var w = LegacyWideBigWidth;
        var h = DesktopCardSize.SmallHeight;

        var found = false;
        double bestD = double.MaxValue, bestX = 0, bestY = 0;
        for (var y = top; y + h <= bottom; y += step)
        {
            for (var x = left; x + w <= right; x += step)
            {
                if (!IsRectFreeExcept(x, y, w, h, a, b)) continue;
                var d = Math.Abs(x - a.X) + Math.Abs(y - a.Y);
                if (d >= bestD) continue;
                bestD = d;
                bestX = x;
                bestY = y;
                found = true;
            }
        }

        return found ? (bestX, bestY) : (-1, -1);
    }

    /// <summary>除 <paramref name="a"/> / <paramref name="b"/> 两张卡之外，这块矩形是否没人占（带卡间距）。</summary>
    private static bool IsRectFreeExcept(double x, double y, double w, double h,
        DesktopGroupModel a, DesktopGroupModel b)
    {
        const double gap = DesktopCardSize.Gap;
        foreach (var g in _layout.Groups)
        {
            if (ReferenceEquals(g, a) || ReferenceEquals(g, b)) continue;
            var (gx, gy, gw, gh) = OccupiedRect(g);
            if (x < gx + gw + gap && gx < x + w + gap &&
                y < gy + gh + gap && gy < y + h + gap)
                return false;
        }
        return true;
    }

    /// <summary>记下来的高度：0 / 缺失 = 由内容撑高，其余夹回合法范围。</summary>
    private static double SpotHeight(double height)
        => height <= 1 ? 0 : Math.Clamp(height, 140, 1000);

    /// <summary>空调分区默认落在媒体分区下方；被占了就往下/左挪。</summary>
    private static DesktopGroupModel NewAcModel()
    {
        // 宽度与其它大卡统一 440；高度按内容（约 335）估一个占位值，实际仍由内容撑高
        var width = DesktopCardSize.BigWidth;
        var height = DesktopCardSize.AcSpotHeight;
        const double margin = 24;
        var media = _layout.Groups.FirstOrDefault(g => g.IsMedia);
        double x, y;
        if (media != null)
        {
            x = media.X;
            y = media.Y + height + margin;
        }
        else
        {
            var spot = PrimaryTopRightSpot(width, height);
            x = spot.X;
            y = spot.Y;
        }
        for (var i = 0; i < 6; i++)
        {
            var taken = _layout.Groups.Any(g =>
                Math.Abs(g.Y - y) < height && Math.Abs(g.X - x) < width);
            if (!taken) break;
            y += height + 12;
        }
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneAc,
            Name = "空调",
            Width = width,
            X = Math.Round(x),
            Y = Math.Round(y),
        };
    }

    /// <summary>
    /// 分区默认落点：<b>主屏</b>工作区的右上角。
    /// <para>
    /// 原来取的是「虚拟桌面并集」的右上角 —— 多屏时那是第二屏的边角，
    /// 一半卡片露在屏幕外（用户反馈：分区跑到第二屏、贴边还超出屏幕）。
    /// </para>
    /// </summary>
    private static (double X, double Y) PrimaryTopRightSpot(double width, double height)
    {
        const double margin = 24;
        var monitor = MonitorLayout.Fallback();
        var area = monitor?.WorkArea ?? new PixelRect(0, 0, 1920, 1080);
        return (area.Right - width - margin, area.Y + margin);
    }

    /// <summary>桌面菜单里的「关闭空调分区」：收掉窗口并记住不再自动放回。</summary>
    public static void HideAc()
    {
        // 模型随关闭被移出清单，眼下在哪儿得先单独记一份：重新打开时回原位，不重新找空位
        CaptureZoneSpots();
        _layout.AcHidden = true;
        var vm = Groups.FirstOrDefault(g => g.IsAc);
        if (vm != null) RemoveGroup(vm);
        else
        {
            // 总开关关着时 VM 已被清空，但模型还留在配置里：一并删掉，
            // 否则下次启动 ShowAll 会把这块分区复活，设置开关却显示「关」
            _layout.Groups.RemoveAll(g => g.IsAc);
            Save();
        }
    }

    /// <summary>设置页重新打开空调分区。</summary>
    public static DesktopAcVm? ShowAc()
    {
        if (_main == null) return null;
        var existing = Groups.FirstOrDefault(g => g.IsAc);
        if (existing != null)
        {
            OpenWindow(existing);
            return existing as DesktopAcVm;
        }
        var model = _layout.Groups.FirstOrDefault(g => g.IsAc) ?? RestoredAcModel();
        if (!_layout.Groups.Contains(model)) _layout.Groups.Add(model);
        _layout.AcHidden = false;
        Save();
        var vm = new DesktopAcVm(_main, model);
        Groups.Add(vm);
        OpenWindow(vm);
        return vm;
    }

    /// <summary>媒体分区默认落主屏右上角，被占了就往左挪一列。</summary>
    private static DesktopGroupModel NewMediaModel()
    {
        // 与其它大卡统一 440 宽；高度由内容（约 250）自己撑
        var width = DesktopCardSize.BigWidth;
        const double margin = 24;
        var (vx, vy, vw, _) = DesktopEmbed.VirtualScreen();
        var x = vx + vw - width - margin;
        var y = vy + margin;
        for (var i = 0; i < 6; i++)
        {
            var taken = _layout.Groups.Any(g =>
                Math.Abs(g.Y - y) < 80 && Math.Abs(g.X - x) < width);
            if (!taken) break;
            x -= width + 12;
        }
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneMedia,
            Name = "媒体",
            Width = width,
            X = Math.Round(x),
            Y = Math.Round(y),
        };
    }

    /// <summary>桌面菜单里的「关闭媒体分区」：收掉窗口并记住不再自动放回。</summary>
    public static void HideMedia()
    {
        // 模型随关闭被移出清单，眼下在哪宽多少得先单独记一份：重新打开时回原位
        CaptureZoneSpots();
        _layout.MediaHidden = true;
        var vm = Groups.FirstOrDefault(g => g.IsMedia);
        if (vm != null) RemoveGroup(vm);
        else
        {
            // 总开关关着时 VM 已被清空，但模型还留在配置里：一并删掉，
            // 否则下次启动 ShowAll 会把这块分区复活，设置开关却显示「关」
            _layout.Groups.RemoveAll(g => g.IsMedia);
            Save();
        }
    }

    /// <summary>设置页重新打开媒体分区。</summary>
    public static DesktopZoneVm? ShowMedia()
    {
        if (_main == null) return null;
        var existing = Groups.FirstOrDefault(g => g.IsMedia);
        if (existing != null)
        {
            OpenWindow(existing);
            return existing;
        }
        var model = _layout.Groups.FirstOrDefault(g => g.IsMedia) ?? RestoredMediaModel();
        if (!_layout.Groups.Contains(model)) _layout.Groups.Add(model);
        _layout.MediaHidden = false;
        Save();
        var vm = CreateVm(_main, model);
        Groups.Add(vm);
        OpenWindow(vm);
        return vm;
    }

    // ================= 全屋灯光分区 =================

    /// <summary>
    /// 开启桌面组件时确保桌面上有一块全屋灯光分区：只种一次（默认显示）。
    /// 用户手动「关闭灯光分区」后 <see cref="DesktopLayout.LightsHidden"/> 置位，不再自动放回，
    /// 想再要只能去设置页重新打开。
    /// </summary>
    private static void EnsureLightsGroup()
    {
        if (_main == null || _layout.LightsHidden) return;
        if (_layout.Groups.Any(g => g.IsLights)) return;
        _layout.Groups.Add(RestoredLightsModel());
        Save();
    }

    /// <summary>灯光分区重新出现时的模型：上次在哪儿就在哪儿，没摆过就挑默认落点。</summary>
    private static DesktopGroupModel RestoredLightsModel()
    {
        var spot = _layout.LightsSpot;
        if (spot == null) return NewLightsModel();
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneLights,
            Name = "全屋灯光",
            X = FitZoneX(spot.X, SpotWidth(spot.Width)),
            Y = spot.Y,
            Width = SpotWidth(spot.Width),
            Height = SpotHeight(spot.Height),
            ScreenSig = spot.ScreenSig ?? "",
        };
    }

    /// <summary>灯光分区首次出现：接在空调 / 媒体分区这一列下方，被占了就往下挪。</summary>
    private static DesktopGroupModel NewLightsModel()
    {
        var width = DesktopCardSize.BigWidth;
        // 房间页签一行 + 两列灯光卡，典型高度估一个占位值；实际高度仍由内容撑开
        const double height = 320;
        const double margin = 24;
        var anchor = _layout.Groups.FirstOrDefault(g => g.IsAc)
                     ?? _layout.Groups.FirstOrDefault(g => g.IsMedia)
                     ?? _layout.Groups.FirstOrDefault(g => g.IsCamera);
        double x, y;
        if (anchor != null)
        {
            var anchorH = anchor.Height > 1 ? anchor.Height
                : anchor.IsAc ? DesktopCardSize.AcSpotHeight
                : anchor.IsCamera ? CameraSpotHeightDip
                : BlankZoneGuessH;
            x = anchor.X;
            y = anchor.Y + anchorH + margin;
        }
        else
        {
            var spot = PrimaryTopRightSpot(width, height);
            x = spot.X;
            y = spot.Y;
        }
        for (var i = 0; i < 8; i++)
        {
            var taken = _layout.Groups.Any(g =>
                Math.Abs(g.Y - y) < height && Math.Abs(g.X - x) < width);
            if (!taken) break;
            y += height + 12;
        }
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneLights,
            Name = "全屋灯光",
            Width = width,
            Height = DesktopCardSize.LightsDefaultHeight,
            X = Math.Round(x),
            Y = Math.Round(y),
        };
    }

    /// <summary>桌面菜单 / 分区菜单里的「关闭灯光分区」：收掉窗口并记住不再自动放回。</summary>
    public static void HideLights()
    {
        // 模型随关闭被移出清单，眼下在哪儿得先单独记一份：重新打开时回原位
        CaptureZoneSpots();
        _layout.LightsHidden = true;
        var vm = Groups.FirstOrDefault(g => g.IsLights);
        if (vm != null) RemoveGroup(vm);
        else
        {
            // 总开关关着时 VM 已被清空，但模型还留在配置里：一并删掉，
            // 否则下次启动 ShowAll 会把这块分区复活，设置开关却显示「关」
            _layout.Groups.RemoveAll(g => g.IsLights);
            Save();
        }
    }

    /// <summary>设置页重新打开全屋灯光分区。</summary>
    public static DesktopLightsVm? ShowLights()
    {
        if (_main == null) return null;
        var existing = Groups.OfType<DesktopLightsVm>().FirstOrDefault();
        if (existing != null)
        {
            OpenWindow(existing);
            return existing;
        }
        var model = _layout.Groups.FirstOrDefault(g => g.IsLights) ?? RestoredLightsModel();
        if (!_layout.Groups.Contains(model)) _layout.Groups.Add(model);
        _layout.LightsHidden = false;
        Save();
        var vm = new DesktopLightsVm(_main, model);
        Groups.Add(vm);
        OpenWindow(vm);
        return vm;
    }

    // ================= 监控分区 =================

    /// <summary>监控分区重新出现时的模型：规则同媒体分区，上次在哪儿就在哪儿。</summary>
    private static DesktopGroupModel RestoredCameraModel()
    {
        var spot = _layout.CameraSpot;
        if (spot == null) return NewCameraModel();
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneCamera,
            Name = "监控",
            X = FitZoneX(spot.X, SpotWidth(spot.Width)),
            Y = spot.Y,
            Width = SpotWidth(spot.Width),
            ScreenSig = spot.ScreenSig ?? "",
        };
    }

    /// <summary>监控分区第一次出现：跟媒体分区同列，从这列顶端往下找第一块没被占的位置。</summary>
    private static DesktopGroupModel NewCameraModel()
    {
        var width = DesktopCardSize.BigWidth;
        var height = DesktopCardSize.CameraSpotHeight;
        const double margin = 24;
        var media = _layout.Groups.FirstOrDefault(g => g.IsMedia);
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        var x = media?.X ?? (vx + vw - width - margin);
        var y = vy + margin;
        for (var i = 0; i < 8 && y + height < vy + vh; i++)
        {
            if (IsFreeSpot(x, y, width, height)) break;
            y += height + 12;
        }
        return new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneCamera,
            Name = "监控",
            Width = width,
            X = Math.Round(x),
            Y = Math.Round(y),
        };
    }

    /// <summary>
    /// 这块矩形有没有压到已经摆出来的分区。窗口已开就按真实窗口尺寸算
    /// （设备分区高度是内容撑出来的，模型里的 Height 对它们是 0），没开就用模型兜底。
    /// </summary>
    private static bool IsFreeSpot(double x, double y, double width, double height)
    {
        foreach (var g in Groups)
        {
            var w = g.Model.Width;
            var h = g.Model.Height;
            if (Windows.TryGetValue(g.Model.Id, out var win))
            {
                if (win.Width > 0) w = win.Width;
                if (win.Height > 0) h = win.Height;
            }
            if (h <= 0) h = 200;
            if (x < g.Model.X + w && x + width > g.Model.X &&
                y < g.Model.Y + h && y + height > g.Model.Y)
                return false;
        }
        // 模型里还留着但窗口没开的（例如总开关忙着重建），按模型位置也算占用，免得叠上去
        foreach (var m in _layout.Groups)
        {
            if (Groups.Any(g => g.Model.Id == m.Id)) continue;
            var h = m.Height > 0 ? m.Height : 200;
            if (x < m.X + m.Width && x + width > m.X && y < m.Y + h && y + height > m.Y)
                return false;
        }
        return true;
    }

    /// <summary>桌面菜单里的「关闭监控分区」：收掉这一块卡并停流。</summary>
    /// <param name="zone">要关的那块卡；null = 设置页的总开关，所有监控卡一起收掉。</param>
    public static void HideCamera(DesktopCameraVm? zone = null)
    {
        // 模型随关闭被移出清单，眼下在哪儿得先单独记一份：重新打开时回原位
        CaptureZoneSpots();

        if (zone != null)
        {
            RemoveGroup(zone);
            // 桌子上一块监控卡都不剩了，等于整个功能被关掉（设置页开关跟着回到关）
            if (!Groups.Any(g => g.IsCamera) && !_layout.Groups.Any(g => g.IsCamera))
                _layout.CameraHidden = true;
            Save();
            return;
        }

        _layout.CameraHidden = true;
        foreach (var g in Groups.OfType<DesktopCameraVm>().ToList()) RemoveGroup(g);
        _layout.Groups.RemoveAll(g => g.IsCamera);
        Save();
    }

    /// <summary>
    /// 分区菜单里的「添加监控分区」：按一键整理的规则找空位再摆一块监控卡。
    /// 优先挑一台还没被桌面监控卡占用的摄像头（这样才能「同时工作」）；
    /// 摄像头全都已经摆出来了就复用第一台，卡面照样能单独播 / 停。
    /// </summary>
    public static DesktopCameraVm? CreateCameraZone(DesktopZoneVm near)
    {
        if (_main == null) return null;

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in Groups.OfType<DesktopCameraVm>())
        {
            // 主监控卡没有钉 did，它眼下跟随设置那台也算「已占用」
            var occupied = string.IsNullOrEmpty(g.Model.CameraDid) ? g.Camera?.Did ?? "" : g.Model.CameraDid;
            if (!string.IsNullOrEmpty(occupied)) used.Add(occupied);
        }
        foreach (var m in _layout.Groups)
            if (m.IsCamera && !string.IsNullOrEmpty(m.CameraDid)) used.Add(m.CameraDid);

        var cameras = _main.CameraDids;
        var did = cameras.FirstOrDefault(d => !used.Contains(d)) ?? cameras.FirstOrDefault() ?? "";

        // 落点按一键整理的规则找空位（从右到左），不再贴着点菜单的那块卡往外扩
        var (x, y) = ArrangeRuleSpot(DesktopCardSize.BigWidth, CameraSpotHeightDip);
        var model = new DesktopGroupModel
        {
            Kind = DesktopGroupModel.ZoneCamera,
            Name = "监控",
            X = x,
            Y = y,
            Width = DesktopCardSize.BigWidth,
            CameraDid = did,
        };

        _layout.Groups.Add(model);
        _layout.CameraHidden = false;
        Save();

        var vm = new DesktopCameraVm(_main, model);
        Groups.Add(vm);
        EnsureEnabled();
        OpenWindow(vm);
        _main.AppendLog(did.Length > 0
            ? $"已添加一块监控分区（{vm.CameraName}）"
            : "已添加一块监控分区");
        return vm;
    }

    /// <summary>
    /// 摄像头详情 / 设备卡上的「＋ 桌面」：摄像头不进普通设备分区（分区卡只有一排设备小卡，
    /// 摆不下实时画面），点一下直接摆一块监控卡、钉住这台摄像头，不用再选分区。
    /// 桌面上已经有这台摄像头的监控卡时不再叠一块，把它翻出来。
    /// </summary>
    public static DesktopCameraVm? AddCameraToDesktop(MijiaDevice camera)
    {
        if (_main == null || !camera.IsCamera || string.IsNullOrEmpty(camera.Did)) return null;

        var model = _layout.Groups.FirstOrDefault(g => g.IsCamera && g.CameraDid == camera.Did);
        var isNew = model == null;

        if (model == null)
        {
            var (x, y) = ArrangeRuleSpot(DesktopCardSize.BigWidth, CameraSpotHeightDip);
            model = new DesktopGroupModel
            {
                Kind = DesktopGroupModel.ZoneCamera,
                Name = "监控",
                X = x,
                Y = y,
                Width = DesktopCardSize.BigWidth,
                CameraDid = camera.Did,
            };
            _layout.Groups.Add(model);
        }
        else
        {
            // 已经在桌面上：先摆到一键整理规则下的第一个空位——点「添加」就是要它在桌面上，
            // 而不是留在上次那块不合适的位置；换过屏后存到屏幕外的也一并摆回可见范围
            var (rx, ry) = ArrangeRuleSpot(DesktopCardSize.BigWidth, CameraSpotHeightDip, model);
            if (Math.Abs(rx - model.X) > 1 || Math.Abs(ry - model.Y) > 1)
            {
                model.X = Math.Round(rx);
                model.Y = Math.Round(ry);
                // 换了落点就别再认旧的家屏：否则卡窗落位会按旧签名把卡片又搬回原位，
                // 重新叠到别的卡上（见 EnsureCardSpotClear 里的同一条）
                model.ScreenSig = "";
            }
            EnsureCameraSpotVisible(model);
        }

        _layout.CameraHidden = false;
        Save();

        var vm = Groups.OfType<DesktopCameraVm>().FirstOrDefault(g => ReferenceEquals(g.Model, model));
        if (vm == null)
        {
            vm = new DesktopCameraVm(_main, model);
            Groups.Add(vm);
        }
        EnsureEnabled();
        OpenWindow(vm);

        // 刚摆过位（新建或重摆）的卡窗按新坐标落位，已经开着的那块也要跟着走
        if (Windows.TryGetValue(model.Id, out var win))
        {
            win.ReapplyPlacement();
            if (!isNew) win.BringToFrontTemporarily();
        }

        if (isNew)
        {
            _main.AppendLog($"「{camera.Name}」已添加一张桌面监控卡");
            return vm;
        }

        _main.AppendLog($"「{camera.Name}」的监控卡已经在桌面上，已摆到第一个空位");
        return vm;
    }

    /// <summary>
    /// 把存到屏幕外的监控卡摆回可见范围：只修「没有家屏签名」的老数据 / 导入配置。
    /// 有签名就说明位置是用户在那块屏上定过的 —— 那块屏暂时没开（副屏休眠、开机还没枚举到）
    /// 属于临时借屏，窗口会按签名落回去，这里改坐标等于把用户摆的位置永久搬走。
    /// 返回是否真的挪过位置。
    /// </summary>
    private static bool EnsureCameraSpotVisible(DesktopGroupModel model)
    {
        if (model.ScreenSig.Length > 0) return false;

        var scale = MonitorLayout.Fallback()?.Scaling ?? 1;
        var w = (model.Width > 0 ? model.Width : DesktopCardSize.BigWidth) * scale;
        var h = CameraSpotHeightDip * scale;
        if (IsSpotOnScreen(model.X, model.Y, w, h)) return false;

        var (x, y) = NearestFreeSpot((model.X, model.Y));
        model.X = Math.Round(x);
        model.Y = Math.Round(y);
        // 同理：别让旧的家屏签名把刚摆回可见范围的卡又拉回屏幕外那块屏
        model.ScreenSig = "";
        return true;
    }

    /// <summary>设置页重新打开监控分区：主监控卡（跟随设置里选中的那台摄像头）。</summary>
    public static DesktopCameraVm? ShowCamera()
    {
        if (_main == null) return null;
        var existing = Groups.OfType<DesktopCameraVm>()
            .FirstOrDefault(g => string.IsNullOrEmpty(g.Model.CameraDid));
        if (existing != null)
        {
            OpenWindow(existing);
            return existing;
        }
        var model = _layout.Groups.FirstOrDefault(g => g.IsCamera && string.IsNullOrEmpty(g.CameraDid))
                    ?? RestoredCameraModel();
        if (!_layout.Groups.Contains(model)) _layout.Groups.Add(model);
        EnsureCameraSpotVisible(model);
        _layout.CameraHidden = false;
        Save();
        var vm = new DesktopCameraVm(_main, model);
        Groups.Add(vm);
        OpenWindow(vm);
        return vm;
    }

    // ================= 数据卡 =================

    /// <summary>数据卡指标清单（设置页按这个顺序铺「添加」按钮；开发者模式关闭时自动过滤新功能卡）。</summary>
    public static IReadOnlyList<DataCardDef> DataCards => DataCardCatalog.Available;

    /// <summary>某个指标的数据卡当前在不在桌面上（配置存在且 Shown=true；开发模式关闭时隐藏的新功能卡不算）。</summary>
    public static bool IsDataCardShown(string key)
    {
        if (!DataCardCatalog.IsAvailable(key)) return false;
        var model = _layout.Groups.FirstOrDefault(g => g.IsData && g.Metric == key);
        return model is { Shown: true };
    }

    /// <summary>开发模式切换后同步桌面数据卡：关掉时收起新功能卡（保留配置），重新打开时按配置放回。</summary>
    public static void RefreshDeveloperFeatures()
    {
        if (_main == null) return;
        var removed = false;
        foreach (var vm in Groups.OfType<DataCardVm>().Where(vm => !DataCardCatalog.IsAvailable(vm.MetricKey)).ToList())
        {
            if (Windows.Remove(vm.Model.Id, out var win)) RetireWindow(win);
            Groups.Remove(vm);
            vm.Detach();
            CloseGroupDialogs(vm);
            removed = true;
        }
        if (removed) NotifyGroupsChanged();
        if (DeveloperFeatures.Visible && _layout.Enabled) ShowAll();
        NotifyDataCardStateChanged();
    }

    public static DataCardVm? FindDataCard(string key)
        => Groups.OfType<DataCardVm>().FirstOrDefault(vm => vm.MetricKey == key);

    /// <summary>
    /// 添加 / 重新显示一张数据卡。同一个指标只保留一张：已有配置就把它重新亮出来，
    /// 不另建一张叠在上面。第一次添加时按「右列自上而下、避开所有分区」挑一个空位。
    ///
    /// 不管新建还是「之前存过位置」，上桌前都走一次落位体检：既不能被别的卡压住，
    /// 也不能压住别的卡。老卡最容易踩这条 —— 它上次收起时，那块地方可能已经被别的卡占了；
    /// 位置本来就干净（用户自己摆过的）则原样保留，不会平白挪动。
    /// </summary>
    public static DataCardVm? AddDataCard(string key)
    {
        if (_main == null) return null;
        var def = DataCardCatalog.Find(key);
        if (def is null || !DataCardCatalog.IsAvailable(key)) return null;

        var model = _layout.Groups.FirstOrDefault(g => g.IsData && g.Metric == key);
        if (model is null)
        {
            var (x, y) = NextCardSpot(def);
            model = new DesktopGroupModel
            {
                Kind = DesktopGroupModel.ZoneData,
                Name = def.Title,
                Metric = key,
                Width = def.DefaultWidth,
                Height = def.DefaultHeight,
                X = Math.Round(x),
                Y = Math.Round(y),
            };
            _layout.Groups.Add(model);
        }
        else
        {
            model.Shown = true;
            model.Width = model.Width > 1 ? model.Width : def.DefaultWidth;
            model.Height = model.Height > 1 ? model.Height : def.DefaultHeight;
        }

        // 落位体检：新建的落点本来就找过空位（这一步只是兜底），重新显示的老卡靠它避开新来的邻居。
        var w = model.Width > 1 ? model.Width : def.DefaultWidth;
        var h = model.Height > 1 ? model.Height : def.DefaultHeight;
        var moved = EnsureCardSpotClear(model, w, h, m => NextCardSpot(def, m));
        Save();

        var vm = Groups.OfType<DataCardVm>().FirstOrDefault(v => v.Model.Id == model.Id);
        if (vm is null)
        {
            try
            {
                vm = new DataCardVm(_main, model);
            }
            catch (Exception ex)
            {
                DesktopLog.Write($"[data-card] 创建 VM 失败 key={key}：{ex}");
                _main.AppendLog($"桌面数据卡创建失败：{ex.Message}");
                return null;
            }
            Groups.Add(vm);
        }
        else
        {
            vm.Refresh();
        }

        EnsureEnabled();
        OpenWindow(vm);

        // 位置被体检改过、而这扇窗恰好已经开着（重复点「添加」）：按新坐标重贴一次并叫到前面。
        // 新开的窗在 Show() 里就已经按 model.X/Y 落位，这里再贴一遍是幂等的。
        if (moved && Windows.TryGetValue(model.Id, out var win))
        {
            win.ReapplyPlacement();
            win.BringToFrontTemporarily();
        }

        _main.AppendLog($"桌面数据卡「{def.Title}」已显示");
        NotifyDataCardStateChanged();
        return vm;
    }

    /// <summary>设置页开关 / 右键「关闭卡片」：只收起窗口，位置尺寸都保留，下次原样回来。</summary>
    public static void CloseDataCard(DataCardVm vm)
    {
        vm.Model.Shown = false;
        if (Windows.Remove(vm.Model.Id, out var win))
        {
            RetireWindow(win);
        }
        Groups.Remove(vm);
        vm.Detach();
        CloseGroupDialogs(vm);
        NotifyGroupsChanged();
        Save();
        _main?.AppendLog($"桌面数据卡「{vm.Definition.Title}」已收起");
        NotifyDataCardStateChanged();
    }

    /// <summary>设置页开关：true = 重新显示（没有就新建），false = 收起。</summary>
    public static void SetDataCardShown(string key, bool on)
    {
        if (on)
        {
            AddDataCard(key);
            return;
        }

        var vm = Groups.OfType<DataCardVm>().FirstOrDefault(v => v.MetricKey == key);
        if (vm != null)
        {
            CloseDataCard(vm);
            return;
        }

        // 总开关关着时 VM 已被清空，但配置还留着：把 Shown 改掉，下次启动不再复活
        var model = _layout.Groups.FirstOrDefault(g => g.IsData && g.Metric == key);
        if (model is { Shown: true })
        {
            model.Shown = false;
            Save();
            NotifyDataCardStateChanged();
        }
    }

    /// <summary>桌面上是否还有组件不是默认尺寸：右键菜单「重置所有卡片大小」的启用条件。</summary>
    public static bool AnyCustomSize => Groups.Any(g => g.HasCustomSize);

    /// <summary>卡窗右键菜单里的「重置大小」：回到该指标的默认档（大卡 440×200，空气小卡 214×100）。</summary>
    public static void ResetDataCardSize(DataCardVm vm)
    {
        if (vm.IsLocked)
        {
            _main?.AppendLog($"「{vm.Definition.Title}」已锁定位置，先解除锁定再改大小");
            return;
        }
        ApplyDefaultSize(vm);
        Save();
        _main?.AppendLog($"桌面数据卡「{vm.Definition.Title}」已恢复默认大小");
    }

    /// <summary>
    /// 分区右键菜单里的「恢复默认大小」：宽度回统一档 400
    /// （设备 / 媒体 / 空调 / 监控全都一样），手拉过的定高清成 0（交回内容自适应，监控卡本来就只认宽度）。
    /// 尺寸变化照常由分区窗自己跟，这里只负责把高度切回自动这一下。
    /// </summary>
    public static void ResetZoneSize(DesktopZoneVm vm)
    {
        if (vm.IsLocked)
        {
            _main?.AppendLog($"「{vm.Name}」已锁定位置，先解除锁定再改大小");
            return;
        }
        ApplyDefaultSize(vm);
        PersistGroup(vm);
        _main?.AppendLog($"分区「{vm.Name}」已恢复默认大小");
    }

    /// <summary>把一块组件改回自己的默认尺寸（只动内存，落盘由调用方决定）。</summary>
    private static void ApplyDefaultSize(DesktopZoneVm vm)
    {
        if (vm is DataCardVm card)
        {
            card.Width = card.Definition.DefaultWidth;
            card.Height = card.Definition.DefaultHeight;
            return;
        }

        // 先清定高：宽度 setter 里会顺带 Save 一次（批量重置时由 _bulkSize 拦下），
        // 顺序反了可能把旧高度再写回配置
        vm.Model.Height = 0;
        vm.Width = vm.DefaultWidthDip;
        if (Windows.TryGetValue(vm.Model.Id, out var win) && win.Window is DesktopGroupWindow group)
            group.ResetToDefaultSize();
    }

    /// <summary>
    /// 「重置所有卡片大小」：桌面上改过尺寸的组件（分区与数据卡）一并回自己的默认档。
    /// 内部落盘由 <see cref="_bulkSize"/> 压住，最后统一写一次。
    /// </summary>
    public static void ResetAllSizes()
    {
        var changed = Groups.Where(g => g.HasCustomSize).ToList();
        if (changed.Count == 0) return;

        _bulkSize = true;
        try
        {
            foreach (var vm in changed) ApplyDefaultSize(vm);
        }
        finally
        {
            _bulkSize = false;
        }

        Save();
        _main?.AppendLog($"已把 {changed.Count} 块桌面组件恢复到默认大小");
    }

    /// <summary>
    /// 单卡锁定 / 解锁：只动这一块组件，不影响桌面上其它分区与数据卡。
    /// 落盘由 <see cref="DesktopZoneVm.OnIsLockedChanged"/> 触发，这里只管状态与本机日志。
    /// </summary>
    public static void ToggleLock(DesktopZoneVm vm)
    {
        if (_main == null) return;

        vm.IsLocked = !vm.IsLocked;
        var title = vm is DataCardVm card ? card.Definition.Title : vm.Name;
        _main.AppendLog(vm.IsLocked
            ? $"已锁定「{title}」的位置"
            : $"已解除「{title}」的锁定");
    }

    /// <summary>
    /// 一键全部锁定 / 全部解锁：分区、媒体 / 空调 / 监控、数据卡一起处理。
    /// 批量期间用 <see cref="_bulkLock"/> 压住逐块落盘，最后只写一次。
    /// </summary>
    public static void SetAllLocked(bool locked)
    {
        if (_main == null) return;

        var targets = Groups.Where(g => g.IsLocked != locked).ToList();
        if (targets.Count == 0)
        {
            _main.AppendLog(locked ? "桌面组件都已锁定位置" : "桌面上没有锁定的组件");
            return;
        }

        _bulkLock = true;
        try
        {
            foreach (var vm in targets) vm.IsLocked = locked;
        }
        finally
        {
            _bulkLock = false;
        }

        Save();
        _main.AppendLog(locked
            ? $"已锁定全部 {targets.Count} 块组件的位置"
            : $"已解除全部 {targets.Count} 块组件的锁定");
    }

    /// <summary>右键菜单直接把卡片切到大 / 小档；宽度也是统一档（大卡 440、小卡 214），尺寸变化由卡窗自己同步到窗口。</summary>
    public static void SetDataCardSize(DataCardVm vm, bool compact)
    {
        if (vm.IsLocked)
        {
            _main?.AppendLog($"「{vm.Definition.Title}」已锁定位置，先解除锁定再切大小");
            return;
        }
        vm.Width = compact ? DesktopCardSize.SmallWidth : DesktopCardSize.BigWidth;
        vm.Height = compact ? DesktopCardSize.SmallHeight : DesktopCardSize.BigHeight;
        Save();
    }

    /// <summary>数据卡右键菜单：贴右下角弹出，再点一次同一个卡片就收起。</summary>
    public static void OpenCardMenu(DataCardVm vm, PixelRect anchor)
    {
        if (_cardMenu is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }

        _cardMenu?.Close();

        var menu = new CardMenuWindow();
        _cardMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_cardMenu, menu)) _cardMenu = null;
        };
        menu.Bind(vm, anchor);
        menu.Show();
    }

    /// <summary>
    /// 新数据卡的落点：和「一键智能排序」同一套列装箱规则（见 <see cref="ArrangeSpot"/>）——
    /// 从右到左，先贴右沿那一列自上而下找第一个放得下的空位，整列都放不下才往左另起一列；
    /// 落屏优先钉住的优先屏，没设就跟组件最多的那块屏。
    ///
    /// 空气小卡按 440 宽的一列来摆，先左半格、再右半格（214 + 12 + 214 = 440），
    /// 与上下的大卡左右边缘对齐。
    ///
    /// 返回的坐标是**落位坐标**（Windows 上是物理像素，macOS 上是逻辑点），
    /// 与 <c>DesktopGroupModel.X/Y</c>、<c>OccupiedRect</c>、窗口 <c>Position</c> 同一套单位。
    /// <paramref name="skip"/> 给「已有配置重新上桌」用：找位时不把这张卡自己的旧位置算成占用。
    /// </summary>
    private static (double X, double Y) NextCardSpot(DataCardDef def, DesktopGroupModel? skip = null)
        => def.Compact
            ? ArrangeSpot(def.DefaultWidth, def.DefaultHeight, DesktopCardSize.BigWidth,
                CompactSlotOffsets(), skip)
            : ArrangeSpot(def.DefaultWidth, def.DefaultHeight, def.DefaultWidth, SingleSlot, skip);

    /// <summary>空气小卡在 400 宽列里的两个半格位置：左半格、右半格（按当前大卡宽度算）。</summary>
    private static double[] CompactSlotOffsets()
        => [0.0, DesktopCardSize.SmallWidth + DesktopCardSize.Gap];

    /// <summary>每块屏上有几个本程序的桌面窗口（按窗口中心落在哪块屏统计）：新落点按它挑屏。</summary>
    private static int[] WindowCounts(List<MonitorInfo> monitors)
    {
        var counts = new int[monitors.Count];
        foreach (var win in Windows.Values)
        {
            PixelPoint center;
            if (OperatingSystem.IsWindows())
            {
                var h = win.Handle;
                if (h == nint.Zero || !DesktopNative.GetWindowRect(h, out var rect)) continue;
                center = new PixelPoint((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
            }
            else
            {
                // macOS 没有 GetWindowRect；Window.Position 和 MonitorInfo.Bounds 都是逻辑点，
                // 直接用「位置 + 客户区一半」算中心即可。别在这里碰 DesktopNative：那是 user32，
                // mac 上一调就是 DllNotFoundException（数据卡以后在 mac 上启用时会踩到）。
                center = new PixelPoint(
                    (int)Math.Round(win.Window.Position.X + win.Window.ClientSize.Width / 2),
                    (int)Math.Round(win.Window.Position.Y + win.Window.ClientSize.Height / 2));
            }

            for (var i = 0; i < monitors.Count; i++)
            {
                if (!monitors[i].Bounds.Contains(center)) continue;
                counts[i]++;
                break;
            }
        }

        return counts;
    }

    /// <summary>在指定屏的工作区里找离参考点最近、且不与任何分区相交的落点（返回落位坐标，同 <c>model.X/Y</c>）。</summary>
    private static (double X, double Y) NearestFreeSpotOfSize(
        double wPx, double hPx, (double X, double Y) fromPx, double scale, PixelRect area,
        DesktopGroupModel? skip = null)
    {
        const double margin = 24;
        var gap = GroupGapDip * scale;

        var found = false;
        double bestD = double.MaxValue, bestX = area.X + margin, bestY = area.Y + margin;

        for (var y = area.Y + margin; y + hPx <= area.Bottom - margin; y += SpotStepPx)
        {
            for (var x = area.X + margin; x + wPx <= area.Right - margin; x += SpotStepPx)
            {
                if (!IsSpotFree(x, y, wPx, hPx, gap, skip)) continue;

                var d = Math.Abs(x - fromPx.X) + Math.Abs(y - fromPx.Y);
                if (d >= bestD) continue;

                bestD = d;
                bestX = x;
                bestY = y;
                found = true;
            }
        }

        var px = found ? bestX : area.X + margin;
        var py = found ? bestY : area.Y + margin;
        return (px, py);
    }

    public static void Save()
    {
        // 批量改尺寸 / 批量锁定期间不落盘：每块组件都会触发一次 Save，
        // 排十几次异步写容易让旧状态盖掉新值，由调用方在收尾统一写一次
        if (_bulkSize || _bulkLock) return;

        // 每次落盘顺手刷新媒体 / 空调分区的「上次落位」：等它们被关掉时模型已不在清单里，
        // 那时再读就晚了（拖动、拉伸结束都由调用方走到这里）
        CaptureZoneSpots();
        DesktopGroupStore.Save(_layout);
    }

    /// <summary>让所有桌面卡片的玻璃宿主与投影重新沉到全部卡片之下（卡片增删 / 改序后调用）。</summary>
    private static void RepinAllGlass()
    {
        foreach (var w in Windows.Values.ToList())
        {
            try { w.RepinGlass(); }
            catch { /* 单张卡重钉失败不影响其它卡片；后续 Sync 会再对账 */ }
        }
    }

    /// <summary>把清单里还开着的媒体 / 空调 / 主监控分区的落位记进配置，供隐藏后重新打开时复原。</summary>
    private static void CaptureZoneSpots()
    {
        foreach (var g in _layout.Groups)
        {
            if (g.IsMedia) _layout.MediaSpot = ZoneSpot.From(g);
            else if (g.IsAc) _layout.AcSpot = ZoneSpot.From(g);
            else if (g.IsLights) _layout.LightsSpot = ZoneSpot.From(g);
            // 附加监控卡各钉一台，位置各自记在模型里；这里只记主卡（留空 did）的落位
            else if (g.IsCamera && string.IsNullOrEmpty(g.CameraDid)) _layout.CameraSpot = ZoneSpot.From(g);
        }
    }

    /// <summary>
    /// 系统「透明效果」开关的低频对账。
    /// <para>
    /// 关掉以后 DWM 不再提供窗口背后采样：合成层的 backdrop 会糊成一块**纯黑**（用户看到的「黑卡片」），
    /// 窗口级亚克力也退化成实心底。分区窗自己收得到 <c>WM_DWMCOMPOSITIONCHANGED</c>，
    /// 但数据卡等窗口不在同一条消息链上，这里统一兜住：变了就重算底色画刷并重打一次外观。
    /// </para>
    /// </summary>
    private static void WatchSystemEffects()
    {
        _lastEffects = DesktopEmbed.SystemEffectsEnabled;
        _effectsTimer ??= DispatcherTimer.Run(() =>
        {
            DesktopEmbed.RefreshSystemEffects();
            var on = DesktopEmbed.SystemEffectsEnabled;
            if (on == _lastEffects) return true;

            _lastEffects = on;
            DesktopLog.Write($"[appearance] 系统透明效果 {(on ? "开" : "关")} → 重打桌面卡片外观");
            ApplyAppearance();
            return true;
        }, TimeSpan.FromSeconds(3));
    }

    private static IDisposable? _effectsTimer;
    private static bool _lastEffects = true;

    /// <summary>
    /// 「显示桌面」之后桌面层 Z 序的低频兜底（仅 Windows）。
    /// <para>
    /// Win10 的 Win+D / 任务栏「显示桌面」不是最小化窗口，而是把桌面窗抬到所有普通窗口之上；
    /// 桌面组件停在 Z 序最底，于是整块被桌面盖住，看起来就像全部消失了。
    /// 这里每 150ms 扫一次 Z 序，被盖住就抬回桌面之上；
    /// 顺带把被系统最小化的卡片（没有最小化语义）按原位置还原。
    /// 反方向也要管：全屏应用 Alt+Tab 切出 / 显示桌面还原时，桌面壳会先被系统抬上去再落回底部，
    /// 卡片跟着抬上去后可能被留在普通窗口带最上面，一直压在别的软件上面 ——
    /// 发现卡片下面还压着普通应用窗口就整组沉回桌面正上方。
    /// 两个方向都只在位置真的不对时才动窗口：本来就贴着桌面带的卡片零操作，不会闪。
    /// </para>
    /// </summary>
    private static void WatchDesktopLayer()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 先挂「桌面壳抢到前台」的即时钩子：Win10 点桌面就会激活 Progman 并把桌面带抬到卡片之上，
        // 只靠 150ms 巡检会看到组件先被壁纸盖一下再回来（用户眼里的「闪一下」）。
        DesktopEmbed.WatchShellActivation(OnShellActivated);
        _desktopLayerWatch ??= DispatcherTimer.Run(() =>
        {
            try { ReassertDesktopLayer(); }
            catch (Exception ex) { DesktopLog.Write($"[desktop] 桌面层级核对失败：{ex.Message}"); }
            return true;
        }, TimeSpan.FromMilliseconds(150));
    }

    /// <summary>
    /// 桌面壳一抢到前台就先把卡片抬回桌面之上（见 <see cref="DesktopEmbed.WatchShellActivation"/>）。
    /// 钩子装在 UI 线程，回调也在这条线程上；万一不是，投递过去再抬。
    /// </summary>
    private static void OnShellActivated()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ReassertDesktopLayer, DispatcherPriority.Send);
            return;
        }

        try { ReassertDesktopLayer(); }
        catch (Exception ex) { DesktopLog.Write($"[desktop] 桌面抢前台后抬回失败：{ex.Message}"); }

        // 激活与「桌面带被抬起」之间隔着一拍：再补两次迟到的核对（都在桌面壳仍是前台时才有意义，
        // 这里不判断前后台，只是把窗口链再扫一遍，层级对的时候是空操作）。
        DispatcherTimer.RunOnce(SettleDesktopBandQuietly, TimeSpan.FromMilliseconds(40));
        DispatcherTimer.RunOnce(SettleDesktopBandQuietly, TimeSpan.FromMilliseconds(120));
    }

    private static void SettleDesktopBandQuietly()
    {
        try { ReassertDesktopLayer(); }
        catch (Exception ex) { DesktopLog.Write($"[desktop] 桌面层级补核对失败：{ex.Message}"); }
    }

    private static IDisposable? _desktopLayerWatch;

    private static void ReassertDesktopLayer()
    {
        if (Windows.Count == 0) return;
        var wins = Windows.Values.ToList();
        // 正在拖动 / 缩放 / 展开的分区由各自窗口逻辑管着 Z 序：巡检这时插一手会把整组卡片沉底，
        // 卡片与磨砂底板被拆开重钉、整屏重采背景，拖起来就会不停闪
        foreach (var w in wins)
            if (w.IsManipulating) return;

        var handles = new List<nint>(wins.Count);
        foreach (var win in wins)
        {
            var h = win.Handle;
            if (h == nint.Zero || !DesktopNative.IsWindow(h)) continue;
            if (DesktopNative.IsIconic(h))
                DesktopNative.ShowWindow(h, DesktopNative.SW_SHOWNOACTIVATE);
            handles.Add(h);
        }
        if (handles.Count == 0) return;

        var action = DesktopEmbed.SettleDesktopBand(handles);
        if (action == DesktopBandAction.Lifted)
            DesktopLog.Write("[desktop] 显示桌面把组件盖住了，已抬回桌面之上");
        else if (action == DesktopBandAction.Sunk)
            DesktopLog.Write("[desktop] 组件浮到普通窗口之上，已沉回桌面层");
        else if (action == DesktopBandAction.Reattached)
            DesktopLog.Write("[desktop] 桌面宿主已切换，组件已改挂到新的桌面宿主");
    }

    /// <summary>
    /// 外观变更：重算所有分区的画刷，并在停手后让窗口重打一次磨砂（落盘由调用方按节流决定）。
    /// </summary>
    public static void ApplyAppearance()
    {
        var look = Look;
        DesktopLog.Write($"[appearance] glass={look.Glass} opacity={look.Opacity:0.###} " +
                         $"density={DesktopPalette.CardDensity(look):0.###} color={look.BgColor} " +
                         $"windows={Windows.Count} groups={Groups.Count}");

        // 画刷每个 tick 都换：底色 alpha 是纯内容层，Avalonia 自己合并重绘，屏上跟手且不闪。
        foreach (var vm in Groups) vm.RefreshAppearance();

        // 材质不能跟着 tick 走：窗口级 ACCENT 的模糊是 DWM 按窗口 invalidate 取样的快照，
        // 重建一次要清 ACCENT + 重打 + 推一帧，连续做会在拖动时肉眼可见地抖。
        // 所以只做去抖：最后一次改动之后 220ms 没新请求，才真正打一次（松手后屏上一定是最终值）。
        _appearanceTimer?.Dispose();
        _appearanceTimer = DispatcherTimer.RunOnce(() =>
        {
            _appearanceTimer = null;
            ApplyChromeAndMaterial();
        }, TimeSpan.FromMilliseconds(220));
    }

    private static void ApplyChromeAndMaterial()
    {
        foreach (var win in Windows.Values) win.ReapplyAppearance();
    }

    /// <summary>
    /// 「卡片阴影」开关切换后立即让在显示的桌面组件重打外壳：
    /// 原生投影层按开关摘掉 / 补回，不用等下一次外观调整。
    /// </summary>
    public static void RefreshCardShadow()
    {
        if (Windows.Count == 0) return;
        foreach (var win in Windows.Values) win.ReapplyAppearance();
    }

    /// <summary>「详细信息展示情况」切换后立即刷新在显示的桌面数据卡，不用等下一次悬停。</summary>
    public static void RefreshDataCardDetails()
    {
        if (Windows.Count == 0) return;
        foreach (var win in Windows.Values)
            if (win is MiHomeHub.Views.DataCardWindow card) card.RefreshDetailMode();
    }

    /// <summary>
    /// 把一张桌面卡片抬到全部桌面卡片之上（只在桌面层内部改序，不进 topmost）：
    /// 被拖拽的卡片、正在展开或处于焦点的卡片必须盖住其它组件，不能钻到别人下面。
    /// 只挪卡窗本身，随后让它的磨砂底板紧跟回卡片正下方，投影保持沉底。
    /// </summary>
    public static void BringCardToTop(IDesktopWindow win)
    {
        if (!OperatingSystem.IsWindows()) return;
        var h = win.Handle;
        if (h == nint.Zero || !DesktopNative.IsWindow(h)) return;
        // 自己就是置顶卡：本来就在最上面
        if (((uint)DesktopNative.GetWindowLongPtr(h, DesktopNative.GWL_EXSTYLE) & DesktopNative.WS_EX_TOPMOST) != 0) return;

        var others = new HashSet<nint>();
        foreach (var w in Windows.Values)
        {
            if (ReferenceEquals(w, win)) continue;
            var oh = w.Handle;
            if (oh != nint.Zero && DesktopNative.IsWindow(oh)) others.Add(oh);
        }
        if (others.Count == 0) return;

        // 从上往下找第一张其它卡片 = 当前压在最上面的那张
        nint topOther = nint.Zero;
        for (var w = DesktopNative.GetTopWindow(nint.Zero); w != nint.Zero;
             w = DesktopNative.GetWindow(w, DesktopNative.GW_HWNDNEXT))
        {
            if (others.Contains(w)) { topOther = w; break; }
        }
        if (topOther == nint.Zero) return;

        // 已经紧贴在它上面：无需再改 Z（重复写会逼 DWM 重采一次背景）
        if (DesktopNative.GetWindow(topOther, DesktopNative.GW_HWNDPREV) != h)
        {
            var prev = DesktopNative.GetWindow(topOther, DesktopNative.GW_HWNDPREV);
            // 上方是 topmost 窗（或已到 Z 序头）：用 HWND_TOP 排普通层最上，别把普通卡片插进置顶带
            var insertAfter = prev != nint.Zero
                              && ((uint)DesktopNative.GetWindowLongPtr(prev, DesktopNative.GWL_EXSTYLE) & DesktopNative.WS_EX_TOPMOST) == 0
                ? prev
                : nint.Zero;
            using (DesktopEmbed.AllowZOrderChange())
                DesktopNative.SetWindowPos(h, insertAfter, 0, 0, 0, 0,
                    DesktopNative.SWP_NOSIZE | DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOACTIVATE
                    | DesktopNative.SWP_NOOWNERZORDER | DesktopNative.SWP_NOSENDCHANGING);
        }

        // 卡片挪到了最上面，底板要跟着回到它正下方（投影锚点会自动保持沉底）
        win.RepinGlass();
    }

    /// <summary>分区位置/尺寸变化后落盘（拖动、缩放结束时调用）。</summary>
    public static void PersistGroup(DesktopZoneVm vm)
    {
        vm.Model.X = Math.Round(vm.Model.X);
        vm.Model.Y = Math.Round(vm.Model.Y);
        Save();
    }

    // ================= 一键智能排序 =================

    /// <summary>智能排序时离工作区边缘的留白（DIP）。</summary>
    private const double SortMarginDip = 24;

    /// <summary>智能排序的列间距档位（DIP）：标准间距排不下时逐档收紧，尽量让整组都留在屏内。</summary>
    private static readonly double[] SortGapDips = { 12, 8, 5, 3, 2 };

    /// <summary>一块等待排序的组件：视图模型 + 已上屏的窗口（没开窗时为 null）+ 实测尺寸（DIP）。</summary>
    private sealed class SortItem
    {
        public SortItem(DesktopZoneVm vm, IDesktopWindow? win, double widthDip, double heightDip)
        {
            Vm = vm;
            Win = win;
            WidthDip = widthDip;
            HeightDip = heightDip;
        }

        public DesktopZoneVm Vm { get; }

        public IDesktopWindow? Win { get; }

        /// <summary>布局类型：device / data / camera / media / ac，同类型的一串排在一起。</summary>
        public string Kind => Vm.Model.Kind;

        public double WidthDip { get; }

        public double HeightDip { get; }

        public double Area => WidthDip * HeightDip;
    }

    /// <summary>
    /// 量一遍全部组件，并记住它们眼下各在哪块屏：选目标屏、按屏分组都要用。
    /// 枚举不到显示器也照样往下走：按虚拟桌面铺，至少不会什么都不动。
    /// </summary>
    private static (List<SortItem> Items, Dictionary<SortItem, MonitorInfo> Screens, List<MonitorInfo> Monitors)
        MeasureSortItems()
    {
        var monitors = MonitorLayout.All();
        if (monitors.Count == 0)
        {
            var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
            var rect = new PixelRect(vx, vy, vw, vh);
            monitors.Add(new MonitorInfo("", rect, rect, true, 1));
        }

        var items = new List<SortItem>(Groups.Count);
        var itemScreen = new Dictionary<SortItem, MonitorInfo>();
        foreach (var vm in Groups)
        {
            Windows.TryGetValue(vm.Model.Id, out var win);
            var (width, height) = SortSizeOf(vm, win);
            var item = new SortItem(vm, win, width, height);
            items.Add(item);
            itemScreen[item] = SortMonitorOf(vm, win, width, height) ?? monitors[0];
        }

        return (items, itemScreen, monitors);
    }

    /// <summary>
    /// 「一键智能排序」：把桌面上的组件重新摆一遍。
    /// 设置里指定了优先屏时，先试着把整组排到那块屏上，排不下才按候选屏顺序一屏一屏往外扩散；
    /// 没指定优先屏则沿用自动规则——当前点开菜单的那块屏最先考虑，其次是已经有组件的屏，
    /// 只有整组都放得下才搬过去；一块屏都装不下时退回「各屏各自整理」。
    /// 同一块屏内，同类型的分区先聚成一串（设备、数据卡、监控、媒体、空调），
    /// 串与串之间大的在前，串内也是大的在前；按设置里的排列方向，从工作区右缘起自上而下排满一列再向左另起一列
    /// （从左到右则从左缘起向右），列与列、块与块之间留统一间距。
    /// </summary>
    public static void SmartSort(DesktopZoneVm? origin = null)
    {
        if (_main == null) return;
        if (Groups.Count == 0) return;
        // 有组件锁定位置就不重排：整组布局已经钉住，硬排会和锁定件叠在一起
        if (AnyLocked)
        {
            _main.AppendLog("有桌面组件已锁定位置，先解除锁定再排序");
            return;
        }
        // 只有一块、又没钉住优先屏时排了也不会动；钉了优先屏则照样把它搬到那块屏
        if (Groups.Count == 1 && AppSettingsStore.ArrangeScreenSig.Length == 0)
        {
            _main.AppendLog("桌面上只有一块组件，不需要排序");
            return;
        }

        var (items, itemScreen, monitors) = MeasureSortItems();

        // 每块屏上已有几块组件；候选屏按「优先屏 → 当前操作的屏 → 有组件的屏（多的优先）→ 空屏」排
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var pair in itemScreen)
        {
            var key = ScreenKey(pair.Value);
            counts[key] = (counts.TryGetValue(key, out var n) ? n : 0) + 1;
        }

        MonitorInfo? originScreen = null;
        if (origin != null)
        {
            foreach (var pair in itemScreen)
            {
                if (!ReferenceEquals(pair.Key.Vm, origin)) continue;
                originScreen = pair.Value;
                break;
            }
        }

        // 设置里钉住的优先屏：认不出来（拔掉了 / 换了分辨率认不出）就当没设置，回到自动规则
        var preferred = PreferredSortMonitor(monitors);

        var candidates = new List<MonitorInfo>();
        if (preferred is { } pref) candidates.Add(pref);
        if (originScreen is { } originAt)
        {
            var match = monitors.FirstOrDefault(m => ScreenKey(m) == ScreenKey(originAt));
            if (match.Bounds.Width > 0 && !candidates.Any(c => ScreenKey(c) == ScreenKey(match)))
                candidates.Add(match);
        }
        foreach (var monitor in monitors
                     .OrderByDescending(m => counts.TryGetValue(ScreenKey(m), out var n) ? n : 0)
                     .ThenByDescending(m => m.IsPrimary)
                     .ThenByDescending(m => (long)m.WorkArea.Width * m.WorkArea.Height))
        {
            if (!candidates.Any(c => ScreenKey(c) == ScreenKey(monitor)))
                candidates.Add(monitor);
        }

        var ordered = SortOrder(items);
        var leftToRight = AppSettingsStore.ArrangeLeftToRight;

        // 整组放得下就集中到第一块候选屏：设了优先屏就是那块，没设则优先当前操作的那块
        var placements = PackSorted(candidates[0], ordered, leftToRight, out var squeezed);
        if (squeezed == 0)
        {
            ApplySorted(candidates[0], placements);
            Save();
            _main.AppendLog(preferred != null
                ? $"已把 {placements.Count} 块桌面组件集中到优先屏"
                : $"已重新排列 {placements.Count} 块桌面组件");
            return;
        }

        // 设了优先屏：这块排不下整组才向其它屏扩散，一屏填满再接着下一块
        if (preferred != null)
        {
            var plans = PackAcross(candidates, ordered, leftToRight, out var overflow);
            var moved = 0;
            foreach (var plan in plans)
            {
                ApplySorted(plan.Monitor, plan.Placements);
                moved += plan.Placements.Count;
            }

            Save();
            var screens = plans.Count(p => p.Placements.Count > 0);
            if (screens <= 1)
            {
                _main.AppendLog(overflow > 0
                    ? $"屏幕放不下整组，已在本屏整理 {moved} 块组件；有 {overflow} 块排到了边缘，可再手动拖回"
                    : $"已在本屏重新排列 {moved} 块桌面组件");
                return;
            }

            _main.AppendLog(overflow > 0
                ? $"优先屏放不下整组，已扩散到 {screens} 块屏、排好 {moved} 块；有 {overflow} 块实在放不下，贴在屏边，可再手动拖回"
                : $"优先屏放不下整组，已向 {screens} 块屏扩散，共排好 {moved} 块桌面组件");
            return;
        }

        // 没设优先屏：换一块整屏再试，都装不下就退回各屏各自整理
        foreach (var monitor in candidates.Skip(1))
        {
            placements = PackSorted(monitor, ordered, leftToRight, out squeezed);
            if (squeezed > 0) continue;

            ApplySorted(monitor, placements);
            Save();
            _main.AppendLog($"已重新排列 {placements.Count} 块桌面组件");
            return;
        }

        // 一块屏都装不下整组（组件实在太多）：保持各自屏幕，只在本屏内整理
        var movedCount = 0;
        var overflowCount = 0;
        foreach (var group in items.GroupBy(i => ScreenKey(itemScreen[i])))
        {
            var monitor = itemScreen[group.First()];
            placements = PackSorted(monitor, SortOrder(group.ToList()), leftToRight, out squeezed);
            overflowCount += squeezed;
            ApplySorted(monitor, placements);
            movedCount += placements.Count;
        }

        Save();
        _main.AppendLog(overflowCount > 0
            ? $"屏幕放不下整组，已在本屏整理 {movedCount} 块组件；有 {overflowCount} 块排到了边缘，可再手动拖回"
            : $"已在本屏重新排列 {movedCount} 块桌面组件");
    }

    /// <summary>
    /// 只在各屏内按当前排列方向重新铺一遍，不跨屏搬组件。
    /// 设置里改「排列方向」、或把优先屏放回「自动」时用它，桌面立刻跟着变又不会把卡片集中到别的屏。
    /// </summary>
    public static void RearrangeOnCurrentScreens()
    {
        if (_main == null) return;
        if (AnyLocked)
        {
            _main.AppendLog("有桌面组件已锁定位置，先解除锁定再调整排列");
            return;
        }
        if (Groups.Count < 2)
        {
            _main.AppendLog("桌面上只有一块组件，不需要重排");
            return;
        }

        var (items, itemScreen, _) = MeasureSortItems();
        var leftToRight = AppSettingsStore.ArrangeLeftToRight;

        var moved = 0;
        var overflow = 0;
        foreach (var group in items.GroupBy(i => ScreenKey(itemScreen[i])))
        {
            var monitor = itemScreen[group.First()];
            var placements = PackSorted(monitor, SortOrder(group.ToList()), leftToRight, out var squeezed);
            overflow += squeezed;
            ApplySorted(monitor, placements);
            moved += placements.Count;
        }

        Save();
        _main.AppendLog(overflow > 0
            ? $"已按当前排列规则整理 {moved} 块组件；有 {overflow} 块排到了边缘，可再手动拖回"
            : $"已按当前排列规则整理 {moved} 块桌面组件");
    }

    /// <summary>设置里钉住的优先屏：签名对不上就按设备名 / 边界再认一次，还是认不出就当没设置。</summary>
    private static MonitorInfo? PreferredSortMonitor(List<MonitorInfo> monitors)
    {
        var signature = AppSettingsStore.ArrangeScreenSig;
        if (signature.Length == 0) return null;

        var found = MonitorLayout.FindBySignature(signature);
        if (found is not { } monitor) return null;

        foreach (var m in monitors)
            if (m.Signature == monitor.Signature) return m;
        return null;
    }

    /// <summary>一块组件落在哪块屏的稳定标识；枚举不到屏时统一叫 virtual。</summary>
    private static string ScreenKey(MonitorInfo monitor)
        => monitor.Signature.Length > 0 ? monitor.Signature : "virtual";

    /// <summary>把落点写回模型并让窗口按新坐标落位（模型全部改完后再统一推窗口）。</summary>
    private static void ApplySorted(MonitorInfo monitor, List<(SortItem Item, int X, int Y)> placements)
    {
        foreach (var (item, x, y) in placements)
        {
            item.Vm.Model.X = x;
            item.Vm.Model.Y = y;
            // 排到这块屏上就是它新的家：多屏临时借位过的也一并认下来
            item.Vm.Model.ScreenSig = monitor.Signature;
        }

        foreach (var (item, _, _) in placements)
            item.Win?.ReapplyPlacement();
    }

    /// <summary>排序前的整体次序：先按类型聚串，串按最大的一块从大到小，串内也按面积从大到小。</summary>
    private static List<SortItem> SortOrder(IReadOnlyList<SortItem> items)
    {
        var clusters = items
            .GroupBy(i => i.Kind, StringComparer.Ordinal)
            .Select(g => new
            {
                Items = g.OrderByDescending(i => i.Area)
                           .ThenByDescending(i => i.HeightDip)
                           .ThenByDescending(i => i.WidthDip)
                           .ThenBy(i => i.Vm.Name, StringComparer.CurrentCulture)
                           .ToList(),
                MaxArea = g.Max(i => i.Area),
                TotalArea = g.Sum(i => i.Area),
                Rank = SortKindRank(g.Key),
            })
            .OrderByDescending(c => c.MaxArea)
            .ThenByDescending(c => c.TotalArea)
            .ThenBy(c => c.Rank)
            .ToList();

        var ordered = new List<SortItem>(items.Count);
        foreach (var cluster in clusters) ordered.AddRange(cluster.Items);
        return ordered;
    }

    /// <summary>面积相同时的类型次序：设备、数据卡、监控、媒体、空调、灯光（只影响并列时的先后）。</summary>
    private static int SortKindRank(string kind) => kind switch
    {
        DesktopGroupModel.ZoneDevice => 0,
        DesktopGroupModel.ZoneData => 1,
        DesktopGroupModel.ZoneCamera => 2,
        DesktopGroupModel.ZoneMedia => 3,
        DesktopGroupModel.ZoneAc => 4,
        DesktopGroupModel.ZoneLights => 5,
        _ => 6,
    };

    /// <summary>参与排序的实测尺寸（DIP）：优先量已经上屏的窗口，量不到再按模型 / 内容估。</summary>
    private static (double Width, double Height) SortSizeOf(DesktopZoneVm vm, IDesktopWindow? win)
    {
        var width = 0.0;
        var height = 0.0;

        if (win != null)
        {
            var bounds = win.Window.Bounds;
            if (bounds.Width > 1) width = bounds.Width;
            if (bounds.Height > 1) height = bounds.Height;
            if (width <= 1 && win.Width > 1) width = win.Width;
            if (height <= 1 && win.Height > 1) height = win.Height;
        }

        if (width <= 1) width = vm.Width > 1 ? vm.Width : vm.DefaultWidthDip;

        if (height <= 1)
        {
            if (vm is DataCardVm card && card.Height > 1) height = card.Height;
            else if (!vm.Collapsed && vm.Model.Height > 1) height = vm.Model.Height;
            else if (vm.Collapsed) height = 46;
            else height = vm.IsCamera ? Math.Max(200, width * 9 / 16 + 42) : 240;
        }

        return (Math.Max(80, width), Math.Max(40, height));
    }

    /// <summary>这块组件眼下落在哪块屏：先认窗口中心，再看它记的家屏，最后回主屏。</summary>
    private static MonitorInfo? SortMonitorOf(
        DesktopZoneVm vm, IDesktopWindow? win, double widthDip, double heightDip)
    {
        if (win != null)
        {
            var live = MonitorLayout.Holding(win.Window.Position, widthDip, heightDip);
            if (live is { } l) return l;
        }

        var home = MonitorLayout.FindBySignature(vm.Model.ScreenSig);
        if (home is { } h) return h;

        var saved = new PixelPoint((int)Math.Round(vm.Model.X), (int)Math.Round(vm.Model.Y));
        return MonitorLayout.Holding(saved, widthDip, heightDip) ?? MonitorLayout.Fallback();
    }

    /// <summary>排布单位：普通组件自己一块；相邻两张空气小卡合成一块（214 + 12 + 214 = 440，与大卡同宽）。</summary>
    private sealed class SortBlock
    {
        public SortBlock(IReadOnlyList<SortItem> items, double widthDip, double heightDip, double[] offsetsDip)
        {
            Items = items;
            WidthDip = widthDip;
            HeightDip = heightDip;
            OffsetsDip = offsetsDip;
        }

        public IReadOnlyList<SortItem> Items { get; }

        public double WidthDip { get; }

        public double HeightDip { get; }

        /// <summary>块内每张卡相对块左缘的偏移（DIP）。</summary>
        public double[] OffsetsDip { get; }
    }

    /// <summary>两张空气小卡并成 440 宽的一行，其余组件各占一块；小卡为单数时最后一张自己占一块。</summary>
    private static List<SortBlock> SortBlocks(IReadOnlyList<SortItem> ordered)
    {
        var blocks = new List<SortBlock>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            if (IsCompactSortItem(item) && i + 1 < ordered.Count && IsCompactSortItem(ordered[i + 1]))
            {
                var next = ordered[i + 1];
                blocks.Add(new SortBlock(
                    new[] { item, next },
                    DesktopCardSize.BigWidth,
                    Math.Max(item.HeightDip, next.HeightDip),
                    new[] { 0.0, DesktopCardSize.SmallWidth + DesktopCardSize.Gap }));
                i++;
                continue;
            }

            blocks.Add(new SortBlock(new[] { item }, item.WidthDip, item.HeightDip, new[] { 0.0 }));
        }

        return blocks;
    }

    private static bool IsCompactSortItem(SortItem item)
        => item.Vm.Model.IsData
           && DataCardCatalog.Find(item.Vm.Model.Metric) is { Compact: true };

    /// <summary>
    /// 把排好序的组件在一块屏上装成一列列：每列自上而下排，一列排不下就按排列方向另起一列
    /// （从右到左：右缘起、向左长；从左到右：左缘起、向右长）。返回每块的落点（物理像素）。
    /// 整组排不下时 <paramref name="overflow"/> 记下有几块只能贴在边缘落下。
    /// </summary>
    private static List<(SortItem Item, int X, int Y)> PackSorted(
        MonitorInfo monitor, List<SortItem> ordered, bool leftToRight, out int overflow)
    {
        var blocks = SortBlocks(ordered);

        // 先按标准间距试；装不下就逐档收紧间距，尽量让整组都留在屏内
        foreach (var gapDip in SortGapDips)
        {
            var index = 0;
            overflow = 0;
            var placements = PackBlocks(monitor, blocks, ref index, gapDip, leftToRight, false, ref overflow);
            if (index >= blocks.Count) return placements;
        }

        // 连最紧的间距也横向排不下（组件实在太多）：按最紧间距能排的先排，
        // 剩下的贴反方向的边缘继续往下接；可能超出屏幕，但每块都还在，用户能拖回来
        var tightIndex = 0;
        overflow = 0;
        return PackBlocks(monitor, blocks, ref tightIndex, SortGapDips[^1], leftToRight, true, ref overflow);
    }

    /// <summary>
    /// 优先屏放不下整组时，按候选屏次序一屏一屏接着排：一块屏排满再起下一块；
    /// 最后一块仍排不完时才贴在它的边缘落下（计入 <paramref name="overflow"/>）。
    /// </summary>
    private static List<(MonitorInfo Monitor, List<(SortItem Item, int X, int Y)> Placements)> PackAcross(
        List<MonitorInfo> candidates, List<SortItem> ordered, bool leftToRight, out int overflow)
    {
        var blocks = SortBlocks(ordered);

        // 先按标准间距试：整组能分散排进所有屏就用这一版；逐档收紧间距，尽量让整组都留在屏上
        foreach (var gapDip in SortGapDips)
        {
            var plans = new List<(MonitorInfo Monitor, List<(SortItem Item, int X, int Y)> Placements)>(candidates.Count);
            var cursor = 0;
            foreach (var monitor in candidates)
            {
                if (cursor >= blocks.Count) break;
                var index = cursor;
                var ignored = 0;
                plans.Add((monitor, PackBlocks(monitor, blocks, ref index, gapDip, leftToRight, false, ref ignored)));
                cursor = index;
            }

            if (cursor >= blocks.Count)
            {
                overflow = 0;
                return plans;
            }
        }

        // 一块屏都排不完（有屏比一张卡还小，或者组件实在太多）：最后一块接着排、贴边落下
        var last = new List<(MonitorInfo Monitor, List<(SortItem Item, int X, int Y)> Placements)>(candidates.Count);
        var at = 0;
        overflow = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (at >= blocks.Count) break;
            var index = at;
            last.Add((candidates[i], PackBlocks(candidates[i], blocks, ref index, SortGapDips[^1],
                leftToRight, i == candidates.Count - 1, ref overflow)));
            at = index;
        }

        return last;
    }

    /// <summary>
    /// 从第 <paramref name="index"/> 块起往一块屏上排，排到横向放不下就停，停下时的位置留在 <paramref name="index"/> 里。
    /// <paramref name="allowOverflow"/> = true 时横向放不下的块不中断，而是贴在反方向的边缘落下并计入 <paramref name="overflow"/>。
    /// </summary>
    private static List<(SortItem Item, int X, int Y)> PackBlocks(
        MonitorInfo monitor, List<SortBlock> blocks, ref int index, double gapDip, bool leftToRight,
        bool allowOverflow, ref int overflow)
    {
        var area = monitor.WorkArea;
        var scale = monitor.Scaling > 0 ? monitor.Scaling : 1;
        var margin = SortMarginDip * scale;
        var gap = gapDip * scale;

        var placements = new List<(SortItem, int, int)>(blocks.Count);
        // 当前列的起排边：从右到左是列的右缘（每块按 x = edge - w 贴着它），从左到右是列的左缘
        var edge = leftToRight ? area.X + margin : area.Right - margin;
        var y = area.Y + margin;
        var columnWidth = 0.0;
        var columnHasItems = false;

        while (index < blocks.Count)
        {
            var block = blocks[index];
            var w = block.WidthDip * scale;
            var h = block.HeightDip * scale;

            if (columnHasItems && y + h > area.Bottom - margin)
            {
                edge += leftToRight ? columnWidth + gap : -(columnWidth + gap);
                y = area.Y + margin;
                columnWidth = 0;
                columnHasItems = false;
            }

            var x = leftToRight ? edge : edge - w;
            var fitsHorizontally = leftToRight
                ? x + w <= area.Right - margin + 0.5
                : x >= area.X + margin - 0.5;

            if (!fitsHorizontally)
            {
                if (!allowOverflow) break;

                // 反方向的那条边缘：至少整块还在屏上，超出去的部分能拖回来
                x = leftToRight ? area.Right - margin - w : area.X + margin;
                overflow += block.Items.Count;
            }

            for (var k = 0; k < block.Items.Count; k++)
            {
                placements.Add((block.Items[k],
                    (int)Math.Round(x + block.OffsetsDip[k] * scale),
                    (int)Math.Round(y)));
            }

            columnWidth = Math.Max(columnWidth, w);
            y += h + gap;
            columnHasItems = true;
            index++;
        }

        return placements;
    }

    /// <summary>
    /// 新加的分区 / 大卡按「一键智能排序」的规则找落点：方向跟着设置里的「排列方向」（默认从右到左），
    /// 先贴起排边那一列自上而下找第一个放得下的空位，这一列放不下才按方向另起一列；
    /// 落屏优先钉住的优先屏，没设就跟组件最多的那块屏，其它屏依次兜底。
    /// 返回物理像素落点。
    /// </summary>
    private static (double X, double Y) ArrangeRuleSpot(
        double widthDip, double heightDip, DesktopGroupModel? skip = null)
        => ArrangeSpot(widthDip, heightDip, widthDip, SingleSlot, skip);

    /// <summary>单槽位：卡片自己占满一列（普通分区、数据大卡都是这样摆）。</summary>
    private static readonly double[] SingleSlot = [0.0];

    /// <summary>
    /// 按一键智能排序的列装箱规则找落点，新加的分区和组件统一走这一条：
    /// ① 列按 <paramref name="slotWidthDip"/> 的宽度从起排边一列列铺（每列里还能按
    ///    <paramref name="offsetsDip"/> 摆一张或并排两张，空气小卡就靠这个和 440 宽的大卡对齐）；
    /// ② **顶部优先**：同一列里从上沿开始往下试，候选点取这一列所有卡的下沿 + 间距，
    ///    能贴着上一张卡摆就贴着，不会因为固定步长跳过刚好放得下的缝；
    /// ③ **同一列优先**：整列从顶到底都试过（间距逐档收紧）才按方向另起一列；
    /// ④ **靠右优先**：默认从右到左，起排列贴工作区右缘，放不下才一列列往左展开（设置里可改成从左到右）。
    /// 落屏次序跟一键智能排序一致：优先屏 → 组件多的屏（多的优先、并列认主屏）→ 其它屏。
    /// </summary>
    private static (double X, double Y) ArrangeSpot(
        double widthDip, double heightDip, double slotWidthDip, IReadOnlyList<double> offsetsDip,
        DesktopGroupModel? skip = null)
    {
        var monitors = MonitorLayout.All();
        var leftToRight = AppSettingsStore.ArrangeLeftToRight;

        // 落屏次序跟智能排序一致：优先屏 → 组件多的屏（多的优先、并列认主屏）→ 其它屏
        var candidates = new List<MonitorInfo>(monitors.Count);
        if (PreferredSortMonitor(monitors) is { } preferred) candidates.Add(preferred);
        var counts = WindowCounts(monitors);
        foreach (var monitor in monitors
                     .OrderByDescending(m => counts[monitors.IndexOf(m)])
                     .ThenByDescending(m => m.IsPrimary)
                     .ThenByDescending(m => (long)m.WorkArea.Width * m.WorkArea.Height))
        {
            if (!candidates.Contains(monitor)) candidates.Add(monitor);
        }

        foreach (var monitor in candidates)
            if (ArrangeSlotOn(monitor, widthDip, heightDip, slotWidthDip, offsetsDip, leftToRight, skip)
                is { } spot) return spot;

        // 一块屏都塞不下：退回起排那块屏里离起排角最近的空位，至少不会叠在别人的卡上
        MonitorInfo? target = candidates.Count > 0 ? candidates[0] : MonitorLayout.Fallback();
        var area = target is { } t ? t.WorkArea : new PixelRect(0, 0, 1920, 1080);
        var scale = target is { Scaling: > 0 } s ? s.Scaling : 1;
        var w = widthDip * scale;
        var h = heightDip * scale;
        var margin = ArrangeMarginDip * scale;
        var fromX = leftToRight ? area.X + margin : area.Right - w - margin;
        return NearestFreeSpotOfSize(w, h, (fromX, area.Y + margin), scale, area, skip);
    }

    /// <summary>
    /// 在一块屏上按排列方向找第一个放得下的空位：从右到左就贴右沿一列列往左试，
    /// 从左到右就贴左沿往右试；同一列里先按标准间距自上而下试，放不下再收紧间距，
    /// 这一列实在没位置才挪到下一列。
    /// </summary>
    private static (double X, double Y)? ArrangeSlotOn(
        MonitorInfo monitor, double widthDip, double heightDip, double slotWidthDip,
        IReadOnlyList<double> offsetsDip, bool leftToRight, DesktopGroupModel? skip)
    {
        var area = monitor.WorkArea;
        var scale = monitor.Scaling > 0 ? monitor.Scaling : 1;
        var margin = ArrangeMarginDip * scale;
        var w = widthDip * scale;
        var h = heightDip * scale;
        var slot = slotWidthDip * scale;

        // 列宽按槽位算（不是按卡自己）：一张卡、或并排两张小卡，占的都是同一档 440 宽的一列
        if (slot + 2 * margin > area.Width || h + 2 * margin > area.Height) return null;

        var baseStep = slot + GroupGapDip * scale;
        var columns = (int)Math.Floor((area.Width - 2 * margin - slot) / baseStep) + 1;

        for (var col = 0; col < columns; col++)
        {
            var slotX = leftToRight
                ? area.X + margin + col * baseStep
                : area.Right - margin - slot - col * baseStep;

            foreach (var gapFactor in ArrangeGapFactors)
            {
                var gap = GroupGapDip * scale * gapFactor;
                foreach (var y in ColumnCandidates(slotX, slot, h, margin, gap, area, skip))
                {
                    foreach (var offset in offsetsDip)
                    {
                        var x = slotX + offset * scale;
                        if (x < area.X + margin - 0.5 || x + w > area.Right - margin + 0.5) continue;
                        if (IsSpotFree(x, y, w, h, gap, skip)) return (x, y);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 这一列里值得试的纵向落点，自上而下：起排边距，加上每张和这列横向相交的卡的下沿 + 间距。
    /// 按这些位置试就能贴着别的卡往下摆，不会被「每 20px 跳一格」跳过刚好放得下的缝。
    /// </summary>
    private static List<double> ColumnCandidates(
        double x, double w, double h, double margin, double gap, PixelRect area, DesktopGroupModel? skip)
    {
        var picks = new List<double> { area.Y + margin };

        foreach (var g in _layout.Groups)
        {
            if (skip != null && ReferenceEquals(g, skip)) continue;
            var (gx, gy, gw, gh) = OccupiedRect(g);
            // 只收和这一列在横向有交集的卡：它们的下沿决定了这列里还能站人的位置
            if (gx >= x + w + gap || gx + gw + gap <= x) continue;
            picks.Add(gy + gh + gap);
        }

        picks.Sort();
        var usable = new List<double>(picks.Count);
        foreach (var y in picks)
        {
            if (y + h > area.Bottom - margin + 0.5) break;
            if (usable.Count > 0 && y - usable[^1] < 1) continue;
            usable.Add(y);
        }
        return usable;
    }

    /// <summary>找位时的间距档：标准 → 半档 → 不留缝，能把卡塞进已有的空隙里。</summary>
    private static readonly double[] ArrangeGapFactors = [1.0, 0.5, 0.0];

    /// <summary>卡窗边距（DIP）：与智能排序的起排留白同一档。</summary>
    private const double ArrangeMarginDip = 24;

    /// <summary>
    /// 监控卡的实际高度（DIP）：16:9 画面加顶上一行身份栏，440 宽时量出来约 299。
    /// 找位要按这个近似，别按偏大的占位值算，否则差几像素的空隙会被白白判成放不下。
    /// </summary>
    private static double CameraSpotHeightDip => DesktopCardSize.BigWidth * 9 / 16 + 52;

    /// <summary>
    /// 新建分区的落点：按一键整理的规则（从右到左、一列列找空位），
    /// 不再贴着某一块分区往四周外扩。
    /// </summary>
    private static (double X, double Y) NextGroupSpot()
        => ArrangeRuleSpot(BlankZoneGuessW, BlankZoneGuessH);

    /// <summary>整屏扫描：在虚拟桌面里找离参考点最近、且不与任何分区相交的落点。</summary>
    private static (double X, double Y) NearestFreeSpot((double X, double Y) from)
    {
        const double margin = 24;
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        var scale = MonitorLayout.Fallback()?.Scaling ?? 1;
        var gap = GroupGapDip * scale;
        var (w, h) = NewGroupSize(scale);

        var found = false;
        double bestD = double.MaxValue, bestX = vx + margin, bestY = vy + margin;

        for (var y = vy + margin; y + h <= vy + vh - margin; y += SpotStepPx)
        {
            for (var x = vx + margin; x + w <= vx + vw - margin; x += SpotStepPx)
            {
                if (!IsSpotFree(x, y, w, h, gap)) continue;

                var d = Math.Abs(x - from.X) + Math.Abs(y - from.Y);
                if (d >= bestD) continue;

                bestD = d;
                bestX = x;
                bestY = y;
                found = true;
            }
        }

        // 桌面实在挤满时也返回一个静止落点，至少不会叠在参考分区上
        return found ? (bestX, bestY) : (vx + margin, vy + margin);
    }

    // ================= 弹窗 =================

    /// <summary>设备卡「添加到桌面组件」：以软件为中心弹窗，多选已有分区或按需新建。</summary>
    public static void OpenGroupPicker(MijiaDevice device)
    {
        if (_groupPicker == null)
        {
            _groupPicker = new DesktopGroupPickWindow();
            _groupPicker.Closed += (_, _) => _groupPicker = null;
        }
        _groupPicker.Bind(device);

        // 铺满主窗口客户区，遮罩压暗软件本体；主窗口不在（托盘里）才退回屏内居中
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is { IsVisible: true })
        {
            _groupPicker.FitTo(owner);
            if (!_groupPicker.IsVisible) _groupPicker.Show(owner);
        }
        else
        {
            if (!_groupPicker.IsVisible)
            {
                PopupPlacement.CenterOnScreen(_groupPicker, 520, 616);
                _groupPicker.Show();
            }
        }

        _groupPicker.Activate();
    }

    /// <summary>分区菜单里的「添加设备」：全量设备与场景 + 搜索 + 勾选，勾选即时生效。</summary>
    public static void OpenPicker(DesktopGroupVm vm)
    {
        if (_picker == null)
        {
            _picker = new TargetPickerWindow();
            _picker.Closed += (_, _) =>
            {
                _picker = null;
                PickerClosed?.Invoke();
            };
        }
        _picker.ConfigureForGroup(vm);
        // 先按工作区收尺寸（小屏 / 高缩放下 956×736 会顶出屏幕，底部内容就滚不到），再定位
        _picker.FitToWorkArea();
        // 在当前屏幕工作区居中弹出（多屏时按光标所在的那块屏）
        PopupPlacement.CenterOnScreen(_picker, _picker.Width, _picker.Height);
        if (!_picker.IsVisible) _picker.Show();
        _picker.Activate();
    }

    /// <summary>
    /// 托盘「常用设备」卡的添加弹窗：与桌面分区共用同一个弹窗与同一套勾选逻辑，
    /// 只是写入目标换成常用清单、列表里不列场景。
    /// </summary>
    public static void OpenPickerFor(IPickerTarget target, string title, bool includeScenes, string? emptySubtitle = null)
    {
        if (_picker == null)
        {
            _picker = new TargetPickerWindow();
            _picker.Closed += (_, _) =>
            {
                _picker = null;
                PickerClosed?.Invoke();
            };
        }
        _picker.ConfigureForTarget(target, title, includeScenes, emptySubtitle);
        _picker.FitToWorkArea();
        PopupPlacement.CenterOnScreen(_picker, _picker.Width, _picker.Height);
        if (!_picker.IsVisible) _picker.Show();
        _picker.Activate();
    }

    /// <summary>点分区里的设备卡片：走弹窗基类弹出这台设备的控制内容。</summary>
    /// <param name="source">点开它的分区（用来把弹窗放到同一块屏幕上）；为空则居中于主屏。</param>
    public static void OpenDevicePanel(MainViewModel main, MijiaDevice device, DesktopZoneVm? source)
    {
        main.ShowDevicePanel(device);
        if (_deviceWindow == null)
        {
            _deviceWindow = new DeviceControlWindow(main);
            _deviceWindow.Closed += (_, _) => _deviceWindow = null;
        }

        Window? anchor = null;
        if (source != null && Windows.TryGetValue(source.Model.Id, out var groupWin))
            anchor = groupWin.Window;

        _deviceWindow.ShowFor(anchor);
    }

    /// <summary>
    /// 这块分区的自绘菜单是否正开着。菜单浮层在分区窗口矩形之外，
    /// 悬停展开的看门狗会把「光标移到菜单上」误判成移出，必须在菜单关闭前按住不收起
    ///（对齐 Zonex 的 _fenceMenuOpen 保护）。
    /// </summary>
    public static bool IsMenuOpenFor(DesktopZoneVm vm)
        => _groupMenu is { IsVisible: true } m && ReferenceEquals(m.Target, vm);

    /// <summary>分区「⋯」菜单：贴在按钮下方弹出（下方放不下才翻到上方），再点一次（或失焦）收起。</summary>
    /// <summary>
    /// 桌面浮层要压在「钉住的分区卡片」之上（Windows 的 Topmost 语义）：
    /// macOS 上浮层与钉住卡片都是浮层级（3），同层看激活顺序 → 浮层可能被卡片盖住。
    /// 这里把浮层抬到 statusPanel 层（20），只影响这几个桌面浮层，不动主窗口。
    /// </summary>
    private static void RaisePopup(Window win)
    {
        if (!OperatingSystem.IsMacOS()) return;
        MacOsWindowInterop.SetLevel(win, MacOsWindowInterop.PopupWindowLevel);
    }

    public static void OpenGroupMenu(DesktopZoneVm vm, PixelRect anchor)
    {
        if (_groupMenu is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }

        _groupMenu?.Close();

        var menu = new DesktopMenuWindow();
        _groupMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_groupMenu, menu)) _groupMenu = null;
        };
        menu.Bind(vm, anchor);
        menu.Show();
        RaisePopup(menu);
        DesktopLog.Write($"[menu] Show anchor={anchor} visible={menu.IsVisible}");
    }

    public static void OpenAppearance()
    {
        if (_appearance == null)
        {
            _appearance = new DesktopAppearanceWindow();
            _appearance.Closed += (_, _) => _appearance = null;
        }
        _appearance.Reload();
        PopupPlacement.CenterOnScreen(_appearance, _appearance.Width, _appearance.Height);
        if (!_appearance.IsVisible) _appearance.Show();
        RaisePopup(_appearance);
        _appearance.Activate();
    }

    /// <summary>
    /// 桌面天气卡菜单里的「更换城市」：弹一扇独立的城市小窗（<c>WeatherCityPickWindow</c>），
    /// 正文、候选、搜索、点选即换和首页天气胶囊完全是同一份实现。
    /// 这里刻意不动主界面：只准备数据（<c>PrepareWeatherPicker</c>），
    /// 既不置开 <c>WeatherPickerOpen</c>（那是内嵌弹窗的开关），也不把托盘里的主界面叫出来。
    /// </summary>
    public static void OpenWeatherCity(PixelRect anchor)
    {
        if (_main is null) return;

        _weatherCityPicker?.Close();

        var win = new WeatherCityPickWindow();
        _weatherCityPicker = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_weatherCityPicker, win)) _weatherCityPicker = null;
        };
        win.Open(_main, anchor);
        RaisePopup(win);
    }

    /// <summary>菜单里的「重命名」：与双击名称同一套入口，浮层落在标题名称的位置上。</summary>
    public static void RequestRename(DesktopZoneVm vm)
    {
        if (Windows.TryGetValue(vm.Model.Id, out var win))
            win.BeginRename();
    }

    /// <summary>这块分区是否正开着重命名浮层（宿主据此拦掉「点标题折叠」）。</summary>
    public static bool IsRenaming(DesktopZoneVm vm)
        => _rename is { IsVisible: true } w && ReferenceEquals(w.Target, vm);

    /// <summary>
    /// 重命名浮层：独立普通窗口。分区窗本身是 Progman 的从属窗口，绝不能为了拿键盘焦点去激活它，
    /// 否则整个桌面窗口集会被抬到普通软件之上。
    /// </summary>
    public static void OpenRename(DesktopZoneVm vm, PixelRect anchor)
    {
        if (_rename is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Activate();
            return;
        }

        _rename?.Close();

        var win = new DesktopRenameWindow();
        _rename = win;
        vm.IsRenaming = true;
        win.Closed += (_, _) =>
        {
            vm.IsRenaming = false;
            if (ReferenceEquals(_rename, win)) _rename = null;
        };
        win.Bind(vm, anchor);
        win.Show();
        RaisePopup(win);
    }

    /// <summary>音量按钮：贴着按钮弹一枚滑条窗（桌面窗是 NOACTIVATE，Avalonia 的 Popup 会被埋，只能独立窗口）。</summary>
    public static void OpenVolumeMenu(DesktopMediaVm vm, PixelRect anchor)
    {
        if (_volume is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _volume?.Close();

        var win = new DesktopVolumeWindow();
        _volume = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_volume, win)) _volume = null;
        };
        win.Bind(vm, anchor);
        win.Show();
    }

    /// <summary>队列图标：弹一枚贴着右下角的队列窗，点条目切歌（桌面窗不能挂 Popup）。</summary>
    public static void OpenQueueWindow(DesktopMediaVm vm, PixelRect anchor)
        => OpenQueueWindow(vm.Track, vm.Main, anchor, vm);

    /// <summary>主界面与桌面共用同一枚队列窗；target 只用于桌面分区收窗时配对。</summary>
    public static void OpenQueueWindow(MediaTrackInfo track, MainViewModel main, PixelRect anchor, object? target)
    {
        if (_queue is { IsVisible: true } open && ReferenceEquals(open.Target, target))
        {
            open.Close();
            return;
        }
        _queue?.Close();

        var win = new DesktopQueueWindow();
        _queue = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_queue, win)) _queue = null;
        };
        win.Bind(track, main, anchor, target);
        win.Show();
    }

    /// <summary>主界面收起时按 target=null 收掉自己的队列窗，不误伤桌面分区那枚。</summary>
    public static void CloseQueueWindowFor(object? target)
    {
        if (_queue is { IsVisible: true } open && ReferenceEquals(open.Target, target)) open.Close();
    }

    /// <summary>音箱名：弹一个贴着的音箱选择窗，选完即写回全局默认音箱。</summary>
    public static void OpenSpeakerPicker(DesktopMediaVm vm, PixelRect anchor)
    {
        if (_speakerPicker is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _speakerPicker?.Close();

        var win = new DesktopSpeakerPickWindow();
        _speakerPicker = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_speakerPicker, win)) _speakerPicker = null;
        };
        win.Bind(vm, anchor);
        win.Show();
        RaisePopup(win);
    }

    /// <summary>
    /// 音箱胶囊右边那枚「小爱同学」：弹一块贴着按钮的指令面板，再点一次收起。
    /// 面板就是主界面标题栏那块 <see cref="VoicePanelView"/>，只是外面套一扇能激活的小窗 ——
    /// 贴桌面的分区窗是 NOACTIVATE，输入框在卡里永远拿不到键盘焦点。
    /// 同一时间只留一份：主界面浮层和快捷键弹窗都先收掉。
    /// </summary>
    public static void OpenVoicePanel(DesktopMediaVm vm, PixelRect anchor)
    {
        if (_voice is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _voice?.Close();

        var win = new DesktopVoiceWindow();
        _voice = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_voice, win)) _voice = null;
            vm.IsVoicePanelOpen = false;
        };

        vm.Main.IsVoiceOpen = false;
        vm.Main.CloseVoicePopupRequested?.Invoke();

        win.Bind(vm, anchor);
        vm.IsVoicePanelOpen = true;
        win.Show();
        RaisePopup(win);
    }

    /// <summary>空调名：弹一个贴着的空调选择窗，选完即写回全局默认空调。</summary>
    public static void OpenAcPicker(DesktopAcVm vm, PixelRect anchor)
    {
        if (_acPicker is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _acPicker?.Close();

        var win = new DesktopAcPickWindow();
        _acPicker = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_acPicker, win)) _acPicker = null;
        };
        win.Bind(vm, anchor);
        win.Show();
        RaisePopup(win);
    }

    /// <summary>空调读数区：弹一个「显示读数」浮层，勾选要排到卡上的读数（与设备卡同一份配置）。</summary>
    public static void OpenReadoutPicker(DesktopAcVm vm, PixelRect anchor)
    {
        if (_readoutPicker is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _readoutPicker?.Close();

        var win = new DesktopAcReadoutWindow();
        _readoutPicker = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_readoutPicker, win)) _readoutPicker = null;
        };
        win.Bind(vm, anchor);
        win.Show();
        RaisePopup(win);
    }

    /// <summary>监控卡身份行：弹一个贴着的摄像头选择窗，选完只换这块卡。</summary>
    public static void OpenCameraPicker(DesktopCameraVm vm, PixelRect anchor)
    {
        if (_cameraPicker is { IsVisible: true } open && ReferenceEquals(open.Target, vm))
        {
            open.Close();
            return;
        }
        _cameraPicker?.Close();

        var win = new DesktopCameraPickWindow();
        _cameraPicker = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_cameraPicker, win)) _cameraPicker = null;
        };
        win.Bind(vm, anchor);
        win.Show();
    }

    private static void CloseGroupDialogs(DesktopZoneVm vm)
    {
        if (_picker is { IsVisible: true } p && ReferenceEquals(p.Target, vm)) p.Close();
        if (_groupMenu is { IsVisible: true } m && ReferenceEquals(m.Target, vm)) m.Close();
        if (_volume is { IsVisible: true } v && ReferenceEquals(v.Target, vm)) v.Close();
        if (_queue is { IsVisible: true } q && ReferenceEquals(q.Target, vm)) q.Close();
        if (_speakerPicker is { IsVisible: true } s && ReferenceEquals(s.Target, vm)) s.Close();
        if (_voice is { IsVisible: true } vc && ReferenceEquals(vc.Target, vm)) vc.Close();
        if (_acPicker is { IsVisible: true } a && ReferenceEquals(a.Target, vm)) a.Close();
        if (_readoutPicker is { IsVisible: true } rp && ReferenceEquals(rp.Target, vm)) rp.Close();
        if (_cameraPicker is { IsVisible: true } cp && ReferenceEquals(cp.Target, vm)) cp.Close();
        if (_rename is { IsVisible: true } r && ReferenceEquals(r.Target, vm)) r.Close();
        if (_cardMenu is { IsVisible: true } c && ReferenceEquals(c.Target, vm)) c.Close();
    }

    /// <summary>退出程序前把桌面监控卡上正在录的 MP4 / WAV 收尾，别留打不开的半截文件。</summary>
    public static void StopAllCameraRecordings()
    {
        foreach (var vm in Groups.OfType<DesktopCameraVm>())
            vm.StopRecordingForShutdown();
    }

    /// <summary>切换主题后，分区底色要跟着主题卡片色重算。</summary>
    public static void OnThemeChanged()
    {
        foreach (var vm in Groups) vm.RefreshAppearance();
        foreach (var win in Windows.Values) win.ApplyChrome();
    }
}
