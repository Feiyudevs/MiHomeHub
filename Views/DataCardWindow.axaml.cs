// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Controls;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;
using MiHomeHub.Widgets;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 一张贴桌面的数据卡：无标题栏，整窗即卡；背后挂 Zonex 的 <see cref="GlassBackdropHost"/>
/// 提供 20px 圆角原生磨砂与投影，卡窗本身只画半透明底色与内容。
///
/// 与设备分区共用 <see cref="DesktopHost"/> 的注册表、显隐、多屏落位与外观广播；
/// 拖动/缩放/右键菜单都在本类里，卡面布局见 DataCardView。
/// </summary>
public partial class DataCardWindow : Window, IDesktopWindow, IWidgetWindow
{
    private readonly DataCardVm _vm;

    /// <summary>macOS 走 NSWindow 的层级 + 自建磨砂层，Windows 那套 HWND/WndProc/玻璃宿主一概不用。</summary>
    private static readonly bool IsMac = OperatingSystem.IsMacOS();

    /// <summary>macOS 卡面圆角（DIP）：必须与 XAML 里 Border 的 CornerRadius 同值，否则四角会露出方形边。</summary>
    private const int MacCorner = 20;

    private nint _hwnd;
    /// <summary>与设备分区共用同一套窗体外观（20px 圆角 + 原生磨砂 + 投影）。</summary>
    private readonly DesktopGlassFrame _frame;
    private DispatcherTimer? _guard;
    private DispatcherTimer? _chromeTimer;
    private DispatcherTimer? _pickHoverTimer;
    private int _guardTicks;
    private bool _closing;

    // macOS 磨砂补打 + 巡检：数据卡上屏后头几拍把效果层摆进去，之后低频核对层序
    private DispatcherTimer? _macBlurTimer;
    private int _macBlurPasses;
    private bool _macBlurReported;

    // 指针是否压在卡面上的原生判断：桌面卡贴在最底层，弹窗关掉后 :pointerover 可能停在错误状态，
    // 用光标坐标兜底，保证「移进卡片就露面、移出就收起」不依赖 Avalonia 的悬停链。
    private bool? _pickHover;

    // WndProc 子类：坐标照改、Z 序不动；顺手把玻璃宿主同帧推过去
    private DesktopNative.WndProcDelegate? _wndProcDelegate;
    private nint _originalWndProc;
    private nint _wndProcPtr;

    // 拖动 / 四周八向缩放
    private bool _dragging;
    private bool _resizing;
    private PixelPoint _dragOrigin;
    private (int X, int Y) _dragCursor;
    private WidgetResizeSession? _resizeSession;

    // 四周热区：八条透明边条 + 四个角记号，包着卡片放在窗口内容根上
    private WidgetResizeOverlay? _overlay;

    public DataCardWindow(DataCardVm vm)
    {
        InitializeComponent();
        // 窗体外壳统一走 DesktopGlassFrame：设备分区也用同一份，圆角/磨砂/投影不会再各调一套。
        // 必须在设 Width/Height 之前建好：尺寸回调里会同步玻璃宿主。
        _frame = new DesktopGlassFrame(this, Card, () => Hwnd, "data-card", BringToFrontTemporarily);

        _vm = vm;
        DataContext = vm;
        Width = Math.Max(1, vm.Width);
        Height = Math.Max(1, vm.Height);

        // 先把卡片包进「卡片 + 四周八条热区」，再挂拖动事件：
        // 热区条只负责光标与命中，不画任何辅助线；命中判定统一由 WidgetResize.HitZone 的几何计算分发。
        // 小卡（214×100）同样能拉 —— 光标与能力必须一致，否则边上给箭头却拖不动。
        _overlay = WidgetResize.AttachOverlay(this, Card);
        _overlay.SetEnabled(!_vm.IsLocked);
        var surface = _overlay.Host;
        surface.AddHandler(PointerPressedEvent, OnSurfacePressed, RoutingStrategies.Tunnel, true);
        surface.AddHandler(PointerMovedEvent, OnSurfaceMoved, RoutingStrategies.Tunnel, true);
        surface.AddHandler(PointerReleasedEvent, OnSurfaceReleased, RoutingStrategies.Tunnel, true);

        vm.PropertyChanged += OnVmPropertyChanged;
        Closed += OnClosed;
        // 自定义前景色落在窗口级资源上：建窗就打一次，之后外观变更走 ApplyChrome
        ApplyTextPalette();
        DesktopLog.Write($"[data-card] window constructed metric={vm.MetricKey} size={Width:0}×{Height:0}");

        _pickHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pickHoverTimer.Tick += (_, _) => SyncPickHover();
        _pickHoverTimer.Start();
        ApplyDetailMode();
    }

    public DataCardVm ViewModel => _vm;

    public Window Window => this;

    public WidgetResizeMode ResizeMode => WidgetResizeMode.Reflow;

    public nint Handle => Hwnd;

    public bool IsExiled { get; private set; }

    private nint Hwnd => _hwnd != nint.Zero ? _hwnd : TryGetPlatformHandle()?.Handle ?? nint.Zero;

    /// <summary>先落到保存位置再显示，避免在 (0,0) 闪一下。</summary>
    public override void Show()
    {
        ApplyModelPosition();
        _vm.Refresh();
        base.Show();
    }

    private void ApplyModelPosition()
    {
        var model = _vm.Model;
        var saved = new PixelPoint((int)Math.Round(model.X), (int)Math.Round(model.Y));
        var height = HeightDip();

        var home = MonitorLayout.FindBySignature(model.ScreenSig)
                   ?? (model.ScreenSig.Length == 0 ? MonitorLayout.Holding(saved, Width, height) : null);

        if (home is { } liveHome)
        {
            IsExiled = false;
            Position = MonitorLayout.PlaceOnHome(saved, Width, height, liveHome);
            return;
        }

        var target = MonitorLayout.Fallback();
        if (target is null)
        {
            ClampIntoVirtualDesktop(saved);
            return;
        }

        IsExiled = true;
        // 家屏不在、又没记家屏边界时别把坐标硬夹进借屏（十几张卡会全叠在同一条边上），
        // 让桌面托管按它们原来的排布整体搬过来（见 DesktopHost.TryBorrowSpot）
        if (DesktopHost.TryBorrowSpot(model, out var borrowed))
        {
            Position = borrowed;
            return;
        }
        Position = MonitorLayout.MoveOnto(saved, Width, height,
            MonitorLayout.BoundsOf(model.ScreenSig), target.Value);
    }

    private void ClampIntoVirtualDesktop(PixelPoint saved)
    {
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        var x = (int)Math.Clamp(saved.X, vx + 8, vx + Math.Max(8, vw - 80));
        var y = (int)Math.Clamp(saved.Y, vy + 8, vy + Math.Max(8, vh - 60));
        Position = new PixelPoint(x, y);
    }

    /// <summary>
    /// 卡片高度，一律 DIP：<see cref="Bounds"/> 已经是布局单位，再除 RenderScaling 会把高度算小；
    /// 需要物理像素的地方（如 <see cref="MonitorLayout.Pixels"/>、屏幕矩形换算）自己乘缩放。
    /// </summary>
    private double HeightDip()
    {
        if (_vm.Height > 1) return _vm.Height;
        if (Bounds.Height > 1) return Bounds.Height;
        return _vm.DesignSize.Height;
    }

    public void ReapplyPlacement()
    {
        if (_dragging || _resizing) return;
        ApplyModelPosition();
    }

    public string CurrentScreenSignature() => MonitorLayout.SignatureAt(Position, Width, HeightDip());

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        DesktopLog.Write($"[data-card] OnOpened metric={_vm.MetricKey} pos={Position} size={Width:0}×{Height:0}");
        try
        {
            AttachDesktop();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[data-card] attach failed metric={_vm.MetricKey}：{ex}");
            if (!IsMac) 
            {
                try { _frame.FallbackToAcrylic("attach-failed"); } catch { }
            }
        }
        Dispatcher.UIThread.Post(ReapplyPlacement, DispatcherPriority.Loaded);
    }

    private void AttachDesktop()
    {
        // macOS：没有 HWND / Progman / DWM，贴桌面改成 NSWindow 的 level + collectionBehavior
        if (IsMac)
        {
            AttachDesktopMac();
            return;
        }

        _hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        DesktopLog.Write($"[data-card] attach hwnd=0x{_hwnd:X} glassAvail={GlassBackdropHost.Available}");
        if (_hwnd == nint.Zero) return;

        if (DesktopPreview.OnTop)
        {
            // 显式置顶预览（MIHOMEHUB_DESKTOP_PREVIEW=1）：不做桌面层，只把窗置顶，方便核对卡面排版与玻璃。
            // 日志开关不再影响层级 —— 桌面卡任何时候都不能浮到普通窗口之上。
            Topmost = true;
            DesktopEmbed.KillSystemFrame(_hwnd);
            _frame.EnsureHost();
            ApplyChrome();
            return;
        }

        InstallWndProc();

        DesktopEmbed.SetCloaked(_hwnd, true);
        try
        {
            DesktopEmbed.KillSystemFrame(_hwnd);
            DesktopEmbed.Attach(_hwnd);
            _frame.EnsureHost();
            ApplyChrome();

            // 先把卡压到底，再摆玻璃宿主：宿主的锚点就是「卡正下方那张窗」，
            // 顺序反过来的话压底会把卡挤到宿主下面，宿主随后得重钉一次 —— 那一次必定重采背景，
            // 卡已经上屏了，重采当场就是背景闪一下。
            DesktopEmbed.PinBottom(_hwnd);

            // 卡还 cloak 着的时候先把玻璃宿主摆到卡的矩形、采好背景，再把内容压住。
            // 之后解除 cloak + 开内容在同一拍里发生，磨砂和卡面一起上屏；
            // 否则就是「卡先亮一帧（没磨砂）→ 下一帧才糊上」，看起来闪一下。
            if (_frame.UsesNativeGlass) _frame.SeatBehind();

            // 强推一帧（缩 1px 再还原）放在 cloak 期间做：用户看不到这两下，但 Avalonia
            // 确实收到了一次真 WM_SIZE，解除 cloak 时首帧已经画好 —— 不会出现「卡窗先亮成透明洞」。
            DesktopEmbed.ForcePresent(_hwnd);
        }
        catch
        {
            // 中途失败也不能把卡关在 cloak 里（那扇窗就永远看不见了）
            DesktopEmbed.SetCloaked(_hwnd, false);
            throw;
        }

        // 解除 cloak 推到消息循环下一轮（Background，排在布局与渲染之后）：那时这张卡的首帧
        // 才真的画完，磨砂和卡面同一帧上屏。以前在这里同步解除，卡窗可见了但 Avalonia 还没画，
        // 一整批卡连着建时屏上先出来的只有那层原生磨砂 —— 就是用户说的「连闪几次模糊底」。
        ScheduleReveal();

        // 首帧已在 cloak 期间推好，这里只开内容、不再动几何
        StartGuard();
    }

    /// <summary>解除 cloak 的那一拍（见 <see cref="AttachDesktop"/> 里的说明）。</summary>
    private void ScheduleReveal()
    {
        if (_revealScheduled) return;
        _revealScheduled = true;
        Dispatcher.UIThread.Post(RevealAfterFirstFrame, DispatcherPriority.Background);
    }

    private bool _revealScheduled;

    /// <summary>首帧画完之后：先开磨砂内容，再解除 cloak，两者同一帧上屏。</summary>
    private void RevealAfterFirstFrame()
    {
        _revealScheduled = false;
        var h = _hwnd;
        if (h == nint.Zero || !IsVisible) return;

        try
        {
            if (_frame.UsesNativeGlass) _frame.PrimeForShow();
            DesktopEmbed.SetCloaked(h, false);

            if (_frame.UsesNativeGlass)
            {
                if (!_frame.Sync())
                {
                    // 刚解除 cloak 时 DWM 属性可能还没同步，先别急着判死：等到下一帧再复查一次
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_frame.UsesNativeGlass && !_frame.Sync()) _frame.FallbackToAcrylic("attach-deferred");
                    }, DispatcherPriority.Render);
                }
                else
                {
                    _frame.RepinBehindOwner();
                }
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[data-card] 解除 cloak 失败 metric={_vm.MetricKey}：{ex.Message}");
            try { DesktopEmbed.SetCloaked(h, false); } catch { /* 兜底解除 cloak 失败：窗口已经露出来了，多留一层遮挡也只是视觉问题 */ }
        }
    }

    // ================= macOS 贴桌面 =================

    /// <summary>
    /// macOS：卡片同样贴在桌面层，但不走 HWND / WndProc / 玻璃宿主那一套。
    /// <list type="bullet">
    /// <item>层级 kCGDesktopIconWindowLevel + 1：比访达桌面窗高一层、比普通窗口低；</item>
    /// <item>跟随所有桌面空间、不进 Cmd+Tab：Stationary | CanJoinAllSpaces | IgnoresCycle；</item>
    /// <item>磨砂 = 自建 NSVisualEffectView（BehindWindow），圆角与卡面同为 20；</item>
    /// <item>点击不抢焦点：MakeNonActivating（对应 Windows 的 WS_EX_NOACTIVATE）。</item>
    /// </list>
    /// 用户钉了置顶时改用 kCGFloatingWindowLevel 抬出桌面层。
    /// </summary>
    private void AttachDesktopMac()
    {
        ShowActivated = false;
        if (SystemDecorations != Avalonia.Controls.SystemDecorations.None)
            SystemDecorations = Avalonia.Controls.SystemDecorations.None;

        if (DesktopPreview.OnTop)
        {
            // 显式置顶预览：只在 MIHOMEHUB_DESKTOP_PREVIEW=1 时生效，日志开关不再把卡片顶上去
            Topmost = true;
            ApplyChromeMac();
            StartMacBlurWatch();
            return;
        }

        ApplyChromeMac();
        MacOsWindowInterop.SetCollectionBehavior(this);
        MacOsWindowInterop.MakeTransparent(this);
        MacOsWindowInterop.MakeNonActivating(this);
        ApplyDesktopLevelMac();
        DesktopLog.Write($"[data-card] mac attach metric={_vm.MetricKey} pos={Position} size={Width:0}×{Height:0} " +
                         $"level={MacOsWindowInterop.GetLevel(this)} want={(MacOsWindowInterop.DesktopCardWindowLevel)}");
        DesktopLog.Write($"[data-card] mac attach state metric={_vm.MetricKey} {MacOsWindowInterop.DescribeWindow(this)}");
        StartMacBlurWatch();
    }

    /// <summary>macOS 层级：默认贴桌面卡片层；钉了置顶就抬到浮动层。</summary>
    private void ApplyDesktopLevelMac()
    {
        if (_vm.IsTopmost) MacOsWindowInterop.SetFloatingLevel(this);
        else MacOsWindowInterop.SetDesktopCardLevel(this);
    }

    /// <summary>macOS 卡面外观：主题跟随桌面底色、圆角统一 20、磨砂层按当前尺寸重贴。</summary>
    private void ApplyChromeMac()
    {
        var look = DesktopHost.Look;
        var variant = DesktopPalette.IsLight(look) ? ThemeVariant.Light : ThemeVariant.Dark;
        if (RequestedThemeVariant != variant) RequestedThemeVariant = variant;

        ApplyTextPalette();

        Card.CornerRadius = new CornerRadius(MacCorner);
        // 透明档只在 XAML 里声明一次：运行期再赋 TransparencyLevelHint 会让 macOS 后端
        // 重建渲染 surface，新 surface 按不透明处理，整张卡变成一块实心黑。
        MacOsWindowInterop.MakeTransparent(this);
        RefreshDesktopBlurMac();
    }

    /// <summary>重贴磨砂层（磨砂开关、尺寸变化都要重贴）。尺寸用 ClientSize（点），与 NSSize 同单位。</summary>
    private void RefreshDesktopBlurMac()
    {
        var size = ClientSize;
        var width = size.Width > 1 ? size.Width : Width;
        var height = size.Height > 1 ? size.Height : Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1) return;
        var ok = MacOsWindowInterop.SetDesktopBlur(this, DesktopHost.Look.Glass, MacCorner, width, height);
        DesktopLog.Write($"[data-card] mac blur glass={DesktopHost.Look.Glass} ok={ok} size={width:F0}x{height:F0}");
    }

    /// <summary>
    /// macOS 磨砂补打 + 巡检（与设备分区同一套逻辑，见 DesktopGroupWindow.StartMacBlurWatch）：
    /// 上屏头几拍补打（绘制视图可能还没建好），之后每 2s 只读核对一次层序，
    /// 发现磨砂层被 Avalonia 重排埋到绘制视图下面就重贴，避免这块卡一直「回到没磨砂」的样子。
    /// </summary>
    private void StartMacBlurWatch()
    {
        if (!IsMac) return;

        _macBlurTimer?.Stop();
        _macBlurPasses = 0;
        _macBlurTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _macBlurTimer.Tick += (_, _) =>
        {
            if (_closing)
            {
                _macBlurTimer?.Stop();
                _macBlurTimer = null;
                return;
            }

            if (_macBlurPasses < 3)
            {
                _macBlurPasses++;
                RefreshDesktopBlurMac();
                return;
            }

            _macBlurTimer!.Interval = TimeSpan.FromSeconds(2);
            var pinned = MacOsWindowInterop.IsDesktopBlurPinned(this);
            if (!_macBlurReported)
            {
                _macBlurReported = true;
                DesktopLog.Write($"[data-card] mac 磨砂巡检初检 pinned={pinned} metric={_vm.MetricKey}");
            }
            if (!pinned)
            {
                DesktopLog.Write($"[data-card] mac 磨砂层序被改动，重贴一次 metric={_vm.MetricKey}");
                RefreshDesktopBlurMac();
            }
        };
        _macBlurTimer.Start();
    }

    /// <summary>重打圆角 / 描边 / 主题与材质：外观设置改动、尺寸变化、系统重合成后都会调用。</summary>
    public void ApplyChrome()
    {
        if (IsMac)
        {
            ApplyChromeMac();
            return;
        }

        ApplyTextPalette();
        _frame.ApplyChrome();
    }

    /// <summary>磨砂底板窗口句柄（没有宿主时为零）。</summary>
    public nint HostHandle => _frame.HostHandle;

    /// <summary>把玻璃宿主与投影重新钉回全部卡片之下：其它卡片新上桌或改序后由宿主统一调用。</summary>
    public void RepinGlass() => _frame.RepinBehindOwner();

    public bool IsManipulating => _dragging || _resizing;

    /// <summary>
    /// 自定义前景色：写到本窗 Resources 的三支 DskText* 键上，卡面里的文字 / 图标自动跟着换；
    /// 跟随主题时摘掉这三支键回落主题色。
    /// </summary>
    private void ApplyTextPalette() => DesktopPalette.ApplyTextResources(Resources, DesktopHost.Look);

    private void ReapplyMaterial(string reason)
    {
        if (_closing || !IsVisible || _dragging || _resizing) return;

        // macOS：磨砂层自己跟着内容重算，没有「快照过期」这回事，重贴一次再推一帧就够
        if (IsMac)
        {
            ApplyChromeMac();
            MacOsWindowInterop.Redraw(this);
            DesktopLog.Write($"[data-card] mac 重打材质 reason={reason}");
            return;
        }

        ApplyChrome();
        DesktopEmbed.ForcePresent(Hwnd);
        DesktopLog.Write($"[data-card] 重打材质 reason={reason} hwnd={Hwnd}");
    }

    /// <summary>开机/切层后补打一小段时间：NOACTIVATE 与压底可能被 Avalonia 合成重置。</summary>
    private void StartGuard()
    {
        // macOS：NSWindow 的 level 与 collectionBehavior 不会被系统重置，没有「补压底」这回事
        if (IsMac) return;

        _guard?.Stop();
        _guardTicks = 0;
        _guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _guard.Tick += (_, _) =>
        {
            var h = Hwnd;
            if (h == nint.Zero || !DesktopNative.IsWindowVisible(h))
            {
                _guard?.Stop();
                return;
            }

            EnsureWndProc();
            // 只在 Avalonia 真的把 ExStyle 重置了才补压底。每次压底都会把卡挤到玻璃宿主下面，
            // 宿主就得跟着重新落位、DWM 跟着重采一次背景；连补 24 次，看到的就是卡片背景连闪几下。
            var exChanged = DesktopEmbed.EnsureNoActivate(h);
            if (!_dragging && !_resizing && exChanged)
            {
                DesktopEmbed.PinBottom(h);
                _frame.RepinBehindOwner();
                if (_frame.UsesNativeGlass)
                {
                    if (!_frame.Sync()) _frame.FallbackToAcrylic("guard");
                    else _frame.ReassertSampling();   // 修样式会触发 FRAMECHANGED，DWM 可能借机停掉宿主采样
                }
            }

            if (++_guardTicks >= 24)
            {
                _guard?.Stop();
                _guard = null;
            }
        };
        _guard.Start();
    }

    private void InstallWndProc()
    {
        if (_hwnd == nint.Zero || _wndProcDelegate != null) return;

        _wndProcDelegate = WndProc;
        _wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _originalWndProc = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    private void EnsureWndProc()
    {
        if (_hwnd == nint.Zero || _wndProcDelegate == null) return;
        var current = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        if (current == _wndProcPtr || current == nint.Zero) return;
        _originalWndProc = current;
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    private nint WndProc(nint hWnd, uint uMsg, nint wParam, nint lParam)
    {
        // 点击绝不激活：卡窗是桌面层的一部分，激活会把整条 Progman owned 窗口组抬到普通软件之上
        if (uMsg == DesktopNative.WM_MOUSEACTIVATE)
            return new nint(DesktopNative.MA_NOACTIVATE);

        // 系统 NC 一律不画，否则会和卡面 20px 圆角叠成双边框
        if (uMsg == 0x0085 /* WM_NCPAINT */) return nint.Zero;
        if (uMsg == 0x0086 /* WM_NCACTIVATE */) return (nint)1;

        // Win+D 拒绝最小化：桌面卡不是普通应用窗口
        if (uMsg == 0x0112 /* WM_SYSCOMMAND */
            && ((int)wParam & 0xFFF0) == 0xF020 /* SC_MINIMIZE */)
            return nint.Zero;

        // 坐标照改、层级不动：Avalonia 写位置/尺寸时那次 SetWindowPos 会把卡片顶到桌面带最上面
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING && lParam != nint.Zero)
        {
            var wp = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);

            // 只改 Z 不改几何（外部置顶 / 最小化前台窗口引起的整条桌面带重排）时不跟随：
            // 每次跟随都会 SetWindowPos 一次玻璃宿主并逼 DWM 重采背景，N 张卡同时进来就拖住整条消息链
            var geometryFrozen = (wp.flags & (DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE))
                                 == (DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE);
            if (!geometryFrozen) _frame.FollowOwnerMove(lParam);

            if (!DesktopEmbed.ZOrderChangeAllowed)
            {
                wp.flags |= DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOOWNERZORDER;
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }

        // 宿主必须紧贴卡窗正下方：Avalonia 或系统重排后玻璃可能翻到卡内容上面
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGED || uMsg == 0x0005 /* WM_SIZE */)
        {
            Dispatcher.UIThread.Post(() =>
            {
                // 拖动 / 缩放中宿主已由 FollowOwnerMove 同帧跟住：再 Sync 一次会多写一轮 SetWindowPos，
                // 每写一次 DWM 就得重采一遍 HostBackdropBrush，拖起来整屏跟着闪；松手时统一对账
                if (_dragging || _resizing) return;
                _frame.Sync();
                _frame.RepinBehindOwner();
            }, DispatcherPriority.Render);
        }

        if (uMsg == DesktopNative.WM_DWMCOMPOSITIONCHANGED
            || uMsg == DesktopNative.WM_DISPLAYCHANGE
            || uMsg == DesktopEmbed.ShellReadyMessage)
            Dispatcher.UIThread.Post(() => ReapplyMaterial($"msg:0x{uMsg:X}"));

        if (uMsg == DesktopNative.WM_DISPLAYCHANGE || uMsg == DesktopEmbed.ShellReadyMessage)
            Dispatcher.UIThread.Post(DisplayWatcher.Notify);

        return _originalWndProc != nint.Zero
            ? DesktopNative.CallWindowProcW(_originalWndProc, hWnd, uMsg, wParam, lParam)
            : DesktopNative.DefWindowProcW(hWnd, uMsg, wParam, lParam);
    }

    private void RestoreWndProc()
    {
        if (_hwnd != nint.Zero && _originalWndProc != nint.Zero && _wndProcDelegate != null)
        {
            var current = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
            if (current == _wndProcPtr)
                DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _originalWndProc);
        }
        _originalWndProc = nint.Zero;
        _wndProcPtr = nint.Zero;
        _wndProcDelegate = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DataCardVm.Width) && Math.Abs(Width - _vm.Width) > 0.5)
            Width = _vm.Width;
        else if (e.PropertyName == nameof(DataCardVm.Height) && Math.Abs(Height - _vm.Height) > 0.5)
            Height = _vm.Height;
        else if (e.PropertyName == nameof(DataCardVm.IsLocked))
            _overlay?.SetEnabled(!_vm.IsLocked);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        // macOS：磨砂效果层按新尺寸重贴一次即可，圆角由 XAML 与层裁剪各自收口
        if (IsMac)
        {
            if (_closing) return;
            _chromeTimer?.Stop();
            _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _chromeTimer.Tick += (_, _) =>
            {
                _chromeTimer?.Stop();
                _chromeTimer = null;
                RefreshDesktopBlurMac();
            };
            _chromeTimer.Start();
            return;
        }

        _frame.Sync();
        // 拖动 / 拉伸期间材质整块跳过，圆角区域仍要跟着新矩形走（Win10 上区域不会自己变宽）
        _frame.SyncShape();

        // 退回亚克力时圆角 Region 必须随尺寸重裁；原生玻璃只跟随矩形，不必重打
        if (!_frame.UsesNativeGlass && !_closing)
        {
            _chromeTimer?.Stop();
            _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _chromeTimer.Tick += (_, _) =>
            {
                _chromeTimer?.Stop();
                _chromeTimer = null;
                ApplyChrome();
            };
            _chromeTimer.Start();
        }
    }

    public void ReapplyAppearance()
    {
        InvalidateVisual();
        Card.InvalidateVisual();

        if (IsMac)
        {
            ApplyChromeMac();
            MacOsWindowInterop.Redraw(this);
            return;
        }

        ApplyChrome();
        _frame.Sync();
        DesktopEmbed.NudgePresent(Hwnd);
    }

    /// <summary>被再次唤出时轻微推一帧，让用户看到卡片还在；不抢焦点。</summary>
    public void BringToFrontTemporarily()
    {
        if (IsMac)
        {
            ApplyDesktopLevelMac();
            MacOsWindowInterop.Redraw(this);
            return;
        }

        var h = Hwnd;
        if (h == nint.Zero) return;
        DesktopEmbed.PinBottom(h);
        _frame.RepinBehindOwner();
        DesktopEmbed.NudgePresent(h);
    }

    /// <summary>数据卡没有名称浮层，右键菜单也不提供重命名。</summary>
    public void BeginRename() { }

    /// <summary>
    /// 收起的第一步：立刻从屏上消失，但先不销毁（销毁由 DesktopHost 分批做）。
    /// 磨砂宿主是独立顶层窗，只 cloak 卡窗管不到它，所以先摘内容再 cloak。
    /// </summary>
    public void HideNow()
    {
        if (IsMac)
        {
            Hide();
            return;
        }

        var h = Hwnd;
        if (h == nint.Zero) return;
        try
        {
            _frame.SuppressForHide();
            DesktopEmbed.SetCloaked(h, true);
        }
        catch { /* 收起时 cloak 失败也照样 Hide，最多残留一帧底 */ }
    }

    // ================= 拖动 / 缩放 =================

    /// <summary>全局光标位置（物理像素，左上角原点）：Windows 走 user32，macOS 走 CoreGraphics。</summary>
    private static bool TryCursor(out (int X, int Y) point)
    {
        if (CursorPosition.TryGet(out var p))
        {
            point = (p.X, p.Y);
            return true;
        }
        point = default;
        return false;
    }

    private void OnSurfacePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_closing) return;
        // 被点中的卡片就是当前焦点卡，必须在最上面
        DesktopHost.BringCardToTop(this);
        var point = e.GetCurrentPoint(this);
        if (point.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            e.Handled = true;
            if (TryCursor(out var p))
                DesktopHost.OpenCardMenu(_vm, new PixelRect(p.X, p.Y, 1, 1));
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;

        // 天气卡的「今天 / 一周」也按几何位置兜底：桌面嵌入后 Button 的 Click 来源
        // 有时退化成整张卡，被下面 Drag 分支吃掉；命中页签就直接切控件状态。
        if (WeatherTabButtonAt(e.GetPosition(this)) is { } tabButton)
        {
            tabButton.FindAncestorOfType<WeatherCardControl>()?.SelectView(tabButton.Name == "TabToday");
            e.Handled = true;
            return;
        }

        // 天气卡齿轮也按几何位置兜底：透明悬停层里的 Button 在某些命中路径上拿不到 Click，
        // 但用户看到齿轮亮起后就应当立刻开城市窗，不能变成拖卡。
        if (WeatherCityButtonAt(e.GetPosition(this)) is { } cityButton)
        {
            var topLeft = cityButton.PointToScreen(new Point(0, 0));
            var bottomRight = cityButton.PointToScreen(new Point(cityButton.Bounds.Width, cityButton.Bounds.Height));
            DesktopHost.OpenWeatherCity(new PixelRect(
                topLeft.X, topLeft.Y,
                Math.Max(1, bottomRight.X - topLeft.X),
                Math.Max(1, bottomRight.Y - topLeft.Y)));
            e.Handled = true;
            return;
        }

        // 桌面卡贴在最底层，下拉按钮自己的 Click 会被本窗的拖动命中链吃掉：
        // 先在卡面坐标里判断落点是否在某个下拉上，命中就直接开合，且不再进入拖动。
        if (PickerAt(e.GetPosition(this)) is { } picker)
        {
            picker.ToggleDropDown();
            e.Handled = true;
            return;
        }
        // 右上角「⋯」同样按几何矩形兜底：命中最深元素退化成整张卡时，
        // 按钮自己的 Click 根本收不到，点下去会变成拖窗。
        if (MoreButtonAt(e.GetPosition(this)) is { } more)
        {
            OpenCardMenuFrom(more);
            e.Handled = true;
            return;
        }
        // 卡面上的时间和来源下拉是独立控件：先让它拿到点击，别把整张卡当成拖动面。
        if (IsInteractiveSource(e.Source as Visual)) return;

        // 锁定位置：整张卡不再跟手，边也不给拉；下拉与「⋯」已在上面各自处理过
        if (_vm.IsLocked)
        {
            e.Handled = true;
            return;
        }

        // 贴近窗口外沿的那一圈（四边 6 DIP、四角 16 DIP）一律是缩放：与边上的光标一致
        var zone = WidgetResize.HitZone(this, e.GetPosition(this));
        if (zone != WidgetResizeZone.None) BeginResize(zone);
        else BeginDrag();

        e.Pointer.Capture(Card);
        e.Handled = true;
    }

    /// <summary>指针是否压在卡面上：用原生光标与窗口矩形对账，不读可能失真的 <c>:pointerover</c>。</summary>
    private void SyncPickHover()
    {
        if (_closing) return;

        var inside = false;
        if (IsVisible)
        {
            if (IsMac)
            {
                // macOS 没有 GetWindowRect：窗口位置是像素、尺寸是 DIP，乘回缩放再对账
                var scale = RenderScaling > 0 ? RenderScaling : 1;
                var w = (int)Math.Round(Bounds.Width * scale);
                var h = (int)Math.Round(HeightDip() * scale);
                if (TryCursor(out var cursor))
                {
                    inside = cursor.X >= Position.X && cursor.X < Position.X + w
                        && cursor.Y >= Position.Y && cursor.Y < Position.Y + h;
                }
            }
            else
            {
                var h = Hwnd;
                if (h != nint.Zero && TryCursor(out var cursor) && DesktopNative.GetWindowRect(h, out var rect))
                {
                    inside = cursor.X >= rect.Left && cursor.X < rect.Right
                        && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
                }
            }
        }

        if (_pickHover == inside) return;
        _pickHover = inside;
        Card.Classes.Set("pick-hover", inside);
        // 预览小标也跟着这张卡的实际悬停走：平时不占位，鼠标压到卡上才露出来。
        _vm.IsHovered = inside || AppSettingsStore.DesktopCardDetailsAlways;
    }

    /// <summary>「详细信息展示情况」切到一直显示时立刻露出全部内容，切回鼠标移入时收起。</summary>
    public void RefreshDetailMode()
    {
        ApplyDetailMode();
        _pickHover = null;
        SyncPickHover();
    }

    private void ApplyDetailMode()
    {
        var always = AppSettingsStore.DesktopCardDetailsAlways;
        Card.Classes.Set("detail-always", always);
        _vm.IsHovered = always || _pickHover == true;
    }

    /// <summary>卡面坐标命中的下拉：按每个下拉的可见矩形算，不依赖 PointerEvent.Source。
    /// 桌面卡从 Progman 子窗接事件，命中最深元素有时会退化成整张卡。</summary>
    private OptionPicker? PickerAt(Point point)
    {
        foreach (var picker in Card.GetVisualDescendants().OfType<OptionPicker>())
        {
            if (!picker.IsVisible) continue;
            var origin = picker.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            if (new Rect(origin.Value, picker.Bounds.Size).Contains(point)) return picker;
        }
        return null;
    }

    /// <summary>卡面坐标命中的天气卡视图页签：与齿轮同一套几何兜底。</summary>
    private Button? WeatherTabButtonAt(Point point)
    {
        if (!_vm.IsWeatherCard) return null;
        foreach (var button in Card.GetVisualDescendants().OfType<Button>())
        {
            if (!button.Classes.Contains("WeatherSeg") || !button.IsEffectivelyVisible) continue;
            var origin = button.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            if (new Rect(origin.Value, button.Bounds.Size).Contains(point)) return button;
        }
        return null;
    }

    /// <summary>卡面坐标命中的天气卡齿轮：悬停层只是透明度变化，按钮一直占位，
    /// 因此按实际 Bounds 命中即可，不依赖 PointerPressed 的 Source 是否退化成卡片。</summary>
    private Button? WeatherCityButtonAt(Point point)
    {
        if (!_vm.IsWeatherCard) return null;
        foreach (var button in Card.GetVisualDescendants().OfType<Button>())
        {
            if (!button.Classes.Contains("WeatherGear") || !button.IsEffectivelyVisible) continue;
            var origin = button.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            if (new Rect(origin.Value, button.Bounds.Size).Contains(point)) return button;
        }
        return null;
    }

    /// <summary>卡面坐标命中的「⋯」菜单键：和下拉同一套几何判定，大小卡各一枚，
    /// 藏起来的那一枚 Bounds 为零，不会误命中。</summary>
    private Button? MoreButtonAt(Point point)
    {
        foreach (var button in Card.GetVisualDescendants().OfType<Button>())
        {
            if (!button.Classes.Contains("CardMore") || !button.IsEffectivelyVisible) continue;
            var origin = button.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            if (new Rect(origin.Value, button.Bounds.Size).Contains(point)) return button;
        }
        return null;
    }

    /// <summary>把菜单钉到「⋯」按钮上：菜单贴按钮下沿、右缘对齐。</summary>
    private void OpenCardMenuFrom(Control anchor)
    {
        var topLeft = anchor.PointToScreen(new Point(0, 0));
        var bottomRight = anchor.PointToScreen(new Point(anchor.Bounds.Width, anchor.Bounds.Height));
        DesktopHost.OpenCardMenu(_vm, new PixelRect(
            topLeft.X, topLeft.Y,
            Math.Max(1, bottomRight.X - topLeft.X),
            Math.Max(1, bottomRight.Y - topLeft.Y)));
    }

    /// <summary>点击落在 OptionPicker / 按钮上时返回 true；否则整张卡仍是拖动面。</summary>
    private static bool IsInteractiveSource(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is OptionPicker or Button or ToggleButton) return true;
            if (visual is DataCardWindow) break;
        }
        return false;
    }

    private void OnSurfaceMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging)
        {
            UpdateDrag();
            e.Handled = true;
            return;
        }
        if (_resizing)
        {
            _resizeSession?.Apply();
            e.Handled = true;
            return;
        }
    }

    private void OnSurfaceReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragging) EndDrag();
        if (_resizing) EndResize();
        e.Pointer.Capture(null);
    }

    public void BeginDrag()
    {
        if (_vm.IsLocked) return;
        if (!TryCursor(out var p)) return;
        _dragging = true;
        _dragCursor = (p.X, p.Y);
        _dragOrigin = Position;
        EnsureWndProc();
        // 拖动中的卡片必须在所有组件最上面：否则被别的卡片压住半边、还会跟着闪
        DesktopHost.BringCardToTop(this);
        DesktopAlignGuide.BeginDrag(this);
        // Win10 上先摘掉磨砂/投影，拖动期间只有卡窗跟手（松手在 EndDrag 补回来）；
        // macOS 的磨砂层跟着窗口走，不用降载
        if (!IsMac) _frame.BeginDragLite();
    }

    public void UpdateDrag()
    {
        if (!_dragging || !TryCursor(out var p)) return;
        var candidate = new PixelPoint(_dragOrigin.X + (p.X - _dragCursor.X),
            _dragOrigin.Y + (p.Y - _dragCursor.Y));
        Position = DesktopAlignGuide.ApplyMove(this, candidate);
    }

    public void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        DesktopAlignGuide.End();
        if (!IsMac) _frame.EndDragLite();
        SavePosition();
        if (IsMac) MacOsWindowInterop.Redraw(this);
    }

    /// <summary>
    /// 从某条边 / 某个角开始缩放（<see cref="WidgetResizeZone"/> 由 <see cref="WidgetResize.HitZone"/> 判出来）。
    /// 四个方向都真的改尺寸：拖左缘 / 上缘时窗口位置一起挪，对面那条边钉住。
    /// </summary>
    private void BeginResize(WidgetResizeZone zone)
    {
        if (_vm.IsLocked) return;
        if (_resizing) return;
        if (zone == WidgetResizeZone.None) return;

        _resizing = true;
        if (!IsMac) _frame.BeginDragLite();
        _resizeSession = WidgetResizeSession.Begin(this, zone, _vm.MinSize, _vm.MaxSize, () =>
        {
            _vm.Width = Width;
            _vm.Height = Height;
            if (!IsMac) _frame.Sync();
            else RefreshDesktopBlurMac();
        });

        if (_resizeSession is null)
        {
            // 上下限不合法（配置坏了）就当没按过，别把窗口卡在 _resizing 状态里
            _resizing = false;
            if (!IsMac) _frame.EndDragLite();
        }
        else
        {
            DesktopAlignGuide.BeginResize(this);
        }
    }

    public void EndResize()
    {
        if (!_resizing) return;
        _resizing = false;
        _resizeSession = null;
        DesktopAlignGuide.End();

        // 真值直接落在模型的 Width/Height 上：desktop.json 不引入 widgets.json 那套 w/h 键，
        // 尺寸与位置一起由 PersistGroup 统一落盘。
        _vm.Width = Math.Round(Width);
        _vm.Height = Math.Round(Height);
        if (!IsMac) _frame.EndDragLite();
        ApplyChrome();
        SavePosition();
    }

    private void SavePosition()
    {
        _vm.Model.X = Position.X;
        _vm.Model.Y = Position.Y;
        var sig = CurrentScreenSignature();
        if (sig.Length > 0) _vm.Model.ScreenSig = sig;
        IsExiled = false;
        DesktopHost.PersistGroup(_vm);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        if (_dragging || _resizing) DesktopAlignGuide.End();
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _guard?.Stop();
        _guard = null;
        _pickHoverTimer?.Stop();
        _pickHoverTimer = null;
        _chromeTimer?.Stop();
        _chromeTimer = null;
        _macBlurTimer?.Stop();
        _macBlurTimer = null;

        // macOS 从未装过 WndProc / 玻璃宿主：这两步只对 Windows 有意义
        if (!IsMac)
        {
            RestoreWndProc();
            try { _frame.Dispose(); } catch { }
        }

        if (!IsMac && _hwnd != nint.Zero)
        {
            try { DesktopEmbed.ClearAcrylic(_hwnd); } catch { }
        }
    }
}
