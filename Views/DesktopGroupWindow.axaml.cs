// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.MacOS;
using MiHomeHub.ViewModels;
using MiHomeHub.Widgets;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Views;

/// <summary>
/// 分区独立顶层小窗：贴桌面（owner=Progman）+ 压底 + NOACTIVATE。
/// 窗体外观完全复用数据卡那一套（<see cref="DesktopGlassFrame"/>：20px 大圆角、原生磨砂与投影，
/// 原生玻璃不可用时回退 8px + 窗口级亚克力）。
/// 位置/尺寸由 View 里的拖动与右缘拉伸改，落位后写回模型持久化。
/// </summary>
public partial class DesktopGroupWindow : Window, IDesktopWindow
{
    /// <summary>
    /// 一行的推算高度（DIP）：设备卡 MinHeight 74 + 卡片外边距 8×2。
    /// 只在宫格还没布局过（空分区加第一台）时兜底，正常情况用实测的卡片高度。
    /// </summary>
    private const double CardRowDip = 90;

    /// <summary>宫格之外的固定开销（DIP）：标题栏 38 + 卡片描边 2 + 内容底部留白 6。</summary>
    private const double ChromeDip = 46;

    private readonly DesktopZoneVm _vm;

    /// <summary>和数据卡完全共用的窗体外观：20px 大圆角 + 原生磨砂 + 投影。</summary>
    private readonly DesktopGlassFrame _frame;

    /// <summary>设备分区才有「加设备就加宽一列」那套推算，媒体分区走不到。</summary>
    private DesktopGroupVm? _group;

    private nint _hwnd;
    private DispatcherTimer? _guard;
    private int _guardTicks;
    private DispatcherTimer? _chromeTimer;
    private DispatcherTimer? _settleTimer;
    private int _settlePasses;

    // macOS 磨砂巡检：前几拍补打（等 Avalonia 的绘制视图建好），之后低频核对层序
    private DispatcherTimer? _macBlurTimer;
    private int _macBlurPasses;
    private bool _macBlurReported;

    // WndProc 子类：压掉一切非本意的 Z 序变化（Avalonia 写位置/尺寸的 SetWindowPos 不带 NOZORDER）
    private DesktopNative.WndProcDelegate? _wndProcDelegate;
    private nint _originalWndProc;
    private nint _wndProcPtr;

    // ===== 折叠 / 展开高度动画 =====
    // 折叠后只剩标题栏 + 卡片 1px 描边：44 + 2。
    private const double CollapsedChromeHeight = 46;
    // 高度动画时长与帧间隔：easeInOutCubic，200ms 收放更顺滑，不会像瞬间跳变。
    private const int HeightAnimationMs = 200;
    private const int HeightAnimationTickMs = 15;

    private DispatcherTimer? _heightTimer;
    private readonly System.Diagnostics.Stopwatch _heightWatch = new();
    private double _heightFrom;
    private double _heightTo;
    private int _heightRequest;

    /// <summary>高度动画进行中：跳过逐帧的圆角/材质重打与 Z 序重钉，结束时统一补一次。</summary>
    private bool _heightAnimating;

    /// <summary>高度上限（DIP）：拖到屏幕外也没有意义。</summary>
    private const double MaxExpandedHeight = 1000;

    /// <summary>
    /// 分区的默认定高：全屋灯光分区没存过高度时用 <see cref="DesktopCardSize.LightsDefaultHeight"/>
    /// （约四行两列灯光卡，灯多就在面板里滚）；其余分区返回 0，表示按内容自适应。
    /// </summary>
    private double DefaultExpandedHeight => _vm.Model.IsLights ? DesktopCardSize.LightsDefaultHeight : 0;

    /// <summary>当前生效的定高：用户拉过的存档高度优先，否则取分区默认定高；0 = 按内容自适应。</summary>
    private double EffectiveFixedHeight => _vm.Model.Height > 1 ? _vm.Model.Height : DefaultExpandedHeight;

    /// <summary>
    /// 展开态的高度下限（DIP）：监控卡要留得下画面 + 身份行 + 控制行，
    /// 别的分区留得下一行设备卡就够。只约束手势，不碰自然高度。
    /// </summary>
    private double MinExpandedHeight => _vm.IsCamera ? 250 : _vm.IsMedia ? 242 : 140;

    /// <summary>
    /// 这块分区是否接受用户定高。监控卡例外：画面固定 16:9，高度由宽度推出来，
    /// 再拖高只会多出一块空卡，所以它的高永远跟着内容走。
    /// </summary>
    private bool SupportsCustomHeight => !_vm.Model.IsData && !_vm.IsCamera;

    // 拖动 / 拉伸状态
    private bool _dragging;
    private bool _resizing;
    private PixelPoint _dragOrigin;
    private (int X, int Y) _dragCursor;
    private double _resizeStartWidth;
    private int _resizeStartX;
    private bool _resizeFromLeft;

    // 四角拉伸：宽高一起改（无固定比例），高度落盘进模型的 Height
    private bool _cornerResize;

    /// <summary>只改高度（拖上 / 下缘）：宽度与 X 一律不动，复用四角那套会话。</summary>
    private bool _verticalOnly;
    private double _resizeStartHeight;
    private int _resizeStartY;
    private bool _resizeFromTop;

    public DesktopGroupWindow(DesktopZoneVm vm)
    {
        InitializeComponent();
        // 和数据卡共用同一套窗体外观；先于尺寸赋值建好，尺寸回调里才能同步玻璃宿主
        _frame = new DesktopGlassFrame(this, Root.CardSurface, () => Hwnd, "desktop-zone", OnOwnerRestored);

        _vm = vm;
        _group = vm as DesktopGroupVm;
        DataContext = vm;
        // 自定义前景色落在窗口级资源上（见 DesktopPalette.ApplyTextResources），
        // 建窗时就打一次，之后外观变更走 ApplyChrome / ApplyChromeMac 重打
        ApplyTextPalette();
        Width = vm.Width;
        // 用户四角拉过这块分区：高度按存档值定死，不再由内容撑；
        // 全屋灯光分区没拉过也有自己的默认定高（约四行卡，灯多直接面板内滚动）。
        // 折叠态不套用：收起时只该剩一条标题栏，等展开动画落定后 Height 自会接管。
        if (SupportsCustomHeight && EffectiveFixedHeight > 1 && !_vm.Collapsed)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Max(MinExpandedHeight, EffectiveFixedHeight);
        }
        // 空调分区按内容高自适应（与媒体分区一致），不参与「加一列就加宽」那套推算
        Root.Host = this;

        // 卡面之外的透明投影边也算这块组件的空白：右键同样开分区菜单。
        // 卡面内部由 DesktopGroupView.OnBodyPressed 先吃掉，不会重复弹。
        AddHandler(PointerPressedEvent, OnWindowRightClick, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, OnWindowAnyPressed, RoutingStrategies.Tunnel, true);

        vm.PropertyChanged += OnVmPropertyChanged;
        if (_group != null)
        {
            _group.Devices.CollectionChanged += OnDevicesChanged;
            _group.Scenes.CollectionChanged += OnDevicesChanged;
        }
        Closed += OnClosed;
    }

    public DesktopZoneVm ViewModel => _vm;

    public Window Window => this;

    /// <summary>正在拖动 / 拉伸：此时禁止悬停自动展开与移出自动收起，对齐 Zonex 的交互保护。</summary>
    public bool IsManipulating => _dragging || _resizing;

    /// <summary>窗口句柄（贴桌面层级操作时使用）。</summary>
    public nint Handle => Hwnd;

    private nint Hwnd => _hwnd != nint.Zero ? _hwnd : TryGetPlatformHandle()?.Handle ?? nint.Zero;

    /// <summary>先落到保存的位置再显示，避免在 (0,0) 闪一下。</summary>
    public override void Show()
    {
        ApplyModelPosition();
        base.Show();
    }

    /// <summary>当前只是家屏缺席时的临时落位（模型坐标没动，等那块屏回来还要落回原位）。</summary>
    public bool IsExiled { get; private set; }

    /// <summary>
    /// 家屏在 → 用模型里的坐标；家屏被关掉/拔掉 → 按它在家屏里的相对位置等比搬到还在用的屏。
    /// 模型坐标只在用户拖动、拉伸之后才改写，所以临时落点不会顶掉原位。
    /// </summary>
    private void ApplyModelPosition()
    {
        var model = _vm.Model;
        var saved = new PixelPoint((int)Math.Round(model.X), (int)Math.Round(model.Y));
        var height = HeightDip();

        // 老数据没记签名：坐标还落在某块屏上就认那块屏为家，都对不上才算借用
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
        // 家屏不在、又没记家屏边界时别把坐标硬夹进借屏（十几块分区会全叠在同一条边上），
        // 让桌面托管按它们原来的排布整体搬过来（见 DesktopHost.TryBorrowSpot）
        if (DesktopHost.TryBorrowSpot(model, out var borrowed))
        {
            Position = borrowed;
            return;
        }
        Position = MonitorLayout.MoveOnto(saved, Width, height,
            MonitorLayout.BoundsOf(model.ScreenSig), target.Value);
        DesktopLog.Write($"[monitor] 分区「{model.Name}」借用 {model.ScreenSig} → {target.Value.Signature} pos={Position}");
    }

    /// <summary>一块屏都枚举不到时的兜底：按虚拟桌面夹住，别把分区丢在屏幕外。</summary>
    private void ClampIntoVirtualDesktop(PixelPoint saved)
    {
        var (vx, vy, vw, vh) = DesktopEmbed.VirtualScreen();
        var x = (int)Math.Clamp(saved.X, vx + 8, vx + Math.Max(8, vw - 80));
        var y = (int)Math.Clamp(saved.Y, vy + 8, vy + Math.Max(8, vh - 60));
        Position = new PixelPoint(x, y);
    }

    /// <summary>
    /// 分区高度由内容撑开，布局跑完前拿不到：按折叠/展开的典型高度估，只用于夹边与等比搬移。
    /// <para>
    /// 返回值一律是 DIP：<see cref="Bounds"/> 本身就是布局单位（DIP），再除一次 RenderScaling
    /// 会把这台机器的窗口高度算成实际的 1/缩放 —— 150% 屏上只剩 2/3，落位夹边和拖高都会短一截。
    /// 需要物理像素的地方由 <see cref="MonitorLayout.Pixels"/> 自己乘屏幕缩放。
    /// </para>
    /// </summary>
    private double HeightDip()
    {
        if (Bounds.Height > 1) return Bounds.Height;
        return _vm.Collapsed ? 40 : 240;
    }

    /// <summary>屏幕变化后重新落位：家屏回来就回原位，家屏又没了就重新借用。</summary>
    public void ReapplyPlacement()
    {
        if (_dragging || _resizing) return;
        ApplyModelPosition();
    }

    /// <summary>眼下这块屏的签名，给新建的分区安家时用。</summary>
    public string CurrentScreenSignature() => MonitorLayout.SignatureAt(Position, Width, HeightDip());

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        AttachDesktop();

        // 高度由内容撑开，Show 之前只能估：布局跑完后按真实尺寸再夹一次，别露出屏幕外
        Dispatcher.UIThread.Post(ReapplyPlacement, DispatcherPriority.Loaded);

        if (_group != null)
            Dispatcher.UIThread.Post(
                () => FitIntoDesktop(_group.Devices.Count, _group.Scenes.Count,
                                     _group.Devices.Count, _group.Scenes.Count),
                DispatcherPriority.Loaded);
    }

    private void AttachDesktop()
    {
        // macOS 没有 HWND / Progman / DWM 这一套：贴桌面改成 NSWindow 的 level + collectionBehavior，
        // 整条 Windows 路径（WndProc 子类、cloak、RGN 圆角、玻璃宿主）一概不适用
        if (OperatingSystem.IsMacOS())
        {
            AttachDesktopMac();
            return;
        }

        _hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (_hwnd == nint.Zero) return;

        // 显式置顶预览（MIHOMEHUB_DESKTOP_PREVIEW=1）：不贴桌面、改成置顶普通窗口，
        // 方便在其它窗口之上肉眼核对卡片排版/圆角/磨砂。日志开关不再影响层级。
        if (DesktopPreview.OnTop)
        {
            Topmost = true;
            DesktopEmbed.KillSystemFrame(_hwnd);
            _frame.EnsureHost();
            ApplyChrome();
            return;
        }

        // 必须先装：之后每一次坐标/尺寸写入都不准动 Z 序
        InstallWndProc();

        // 贴桌面期间全程 cloak：改样式/打磨砂都会闪，用户看不到中间态。
        // 顺序和数据卡一致：先压底再摆玻璃宿主，解除 cloak 前把磨砂和首帧都准备好。
        DesktopEmbed.SetCloaked(_hwnd, true);
        try
        {
            DesktopEmbed.KillSystemFrame(_hwnd);
            DesktopEmbed.Attach(_hwnd);
            _frame.EnsureHost();
            ApplyChrome();

            DesktopEmbed.PinBottom(_hwnd);
            if (_frame.UsesNativeGlass) _frame.SeatBehind();
            DesktopEmbed.ForcePresent(_hwnd);
        }
        catch
        {
            // 中途失败也不能把卡关在 cloak 里（那扇窗就永远看不见了）
            DesktopEmbed.SetCloaked(_hwnd, false);
            throw;
        }

        // 解除 cloak 推到消息循环的下一轮（Background，排在布局与渲染之后）：
        // 那时这块窗的首帧已经真的画完，磨砂宿主和卡面才会在同一帧合成出去。
        // 以前在这里同步解除，卡片窗可见了、Avalonia 还没画，屏上先出来的只有原生那层磨砂 ——
        // 一连建十几块窗，用户看到的就是「先连闪几次模糊底，卡片才冒出来」。
        ScheduleReveal();

        StartGuard();
        StartMaterialSettle();
    }

    /// <summary>解除 cloak 的那一拍（见 <see cref="AttachDesktop"/> 里的说明）。</summary>
    private void ScheduleReveal()
    {
        if (_revealScheduled) return;
        _revealScheduled = true;
        Dispatcher.UIThread.Post(RevealAfterFirstFrame, DispatcherPriority.Background);
    }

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
                    // 刚解除 cloak 时 DWM 属性可能还没同步，等到下一帧再复查一次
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

            // 上次退出前钉住的分区：开机直接回到置顶态
            if (_vm.IsTopmost)
            {
                Topmost = true;
                DesktopEmbed.PinTop(h);
                _frame.RepinBehindOwner();
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[desktop-zone] 解除 cloak 失败：{ex.Message}");
            try { DesktopEmbed.SetCloaked(h, false); } catch { /* 兜底解除 cloak 失败：分区已经露出来了，多留一层遮挡也只是视觉问题 */ }
        }
    }

    private bool _revealScheduled;

    /// <summary>
    /// macOS 版贴桌面。Windows 那套「owner=Progman + 压底 + NOACTIVATE + DWM 圆角/玻璃宿主」
    /// 在 macOS 上没有对应物，逐项换成 AppKit 的等价手段：
    /// <list type="bullet">
    /// <item><b>不抢焦点</b>：ShowActivated=false + 窗口子类覆写 canBecomeKeyWindow
    /// （等价 Windows 的 WS_EX_NOACTIVATE）—— 点卡片不会把用户正在用的窗口顶掉。</item>
    /// <item><b>无边框</b>：SystemDecorations=None（XAML 里已设，这里只兜底）。</item>
    /// <item><b>磨砂</b>：自建的 NSVisualEffectView（BehindWindow + HUDWindow + Active），
    /// Avalonia 自带的 AcrylicBlur 在 macOS 上不生效（那层 effect view 恒 hidden=1）。</item>
    /// <item><b>贴桌面层</b>：NSWindow.setLevel(kCGDesktopIconWindowLevel + 1) ——
    /// 访达桌面窗铺满整块屏幕且层级更低，卡片停在壁纸层会被它整个盖住，点不动也拖不动。</item>
    /// <item><b>跟着所有桌面空间、不进 Cmd+Tab</b>：setCollectionBehavior(Stationary|CanJoinAllSpaces|IgnoresCycle)。</item>
    /// <item><b>标题栏图钉（置顶）</b>：改用 kCGFloatingWindowLevel 抬出桌面卡片层。</item>
    /// </list>
    /// 拿不到 NSWindow 指针时 MacOsWindowInterop 内部会安静跳过：卡片退化成普通浮窗，程序不崩。
    /// </summary>
    private void AttachDesktopMac()
    {
        // 不抢焦点
        ShowActivated = false;

        // 无边框（XAML 已设时不重复写，省一次属性变更）
        if (SystemDecorations != Avalonia.Controls.SystemDecorations.None)
            SystemDecorations = Avalonia.Controls.SystemDecorations.None;

        // 显式置顶预览（MIHOMEHUB_DESKTOP_PREVIEW=1）：只在需要肉眼核对排版时置顶，
        // 日志开关不参与层级判定 —— 分区任何时候都不该浮到普通窗口之上
        if (DesktopPreview.OnTop)
        {
            Topmost = true;
            ApplyChromeMac();
            StartMacBlurWatch();
            return;
        }

        // 磨砂 / 主题
        ApplyChromeMac();

        // 贴桌面 + 桌面空间行为
        MacOsWindowInterop.SetCollectionBehavior(this);
        // 抬到桌面卡片层：访达桌面窗（kCGDesktopIconWindowLevel）铺满整块屏幕，
        // 停在壁纸层会被它整个盖住 → 卡片点不动、拖不动；
        // 与访达同层也不够 —— 主窗口一最小化，系统激活访达桌面，访达窗口就排到卡片前面。
        // 卡片层比访达高一层、比普通窗口低，问题彻底消失。
        MacOsWindowInterop.SetDesktopCardLevel(this);
        // 原生窗口背景改成透明 + 非不透明，否则自绘圆角四周会露出黑边。
        MacOsWindowInterop.MakeTransparent(this);
        // 毛玻璃层 + 圆角裁剪（对应 Windows 的 DWM 圆角 / 亚克力）。
        RefreshDesktopBlur();
        // 点卡片不抢焦点（对应 Windows 的 WS_EX_NOACTIVATE）：
        // ShowActivated=false 只管「显示时不要激活」，点击时照样会把 App 拉到前台。
        MacOsWindowInterop.MakeNonActivating(this);
        // 磨砂补打 + 巡检：层序被 Avalonia 改动后没有任何事件可依赖，只能主动核对
        StartMacBlurWatch();

        // 上次退出前钉住的分区：开机直接回到浮层
        if (_vm.IsTopmost)
            MacOsWindowInterop.SetFloatingLevel(this);

        DesktopLog.Write($"[layer] mac group name={_vm.Name} level={MacOsWindowInterop.GetLevel(this)} " +
                         $"want={(_vm.IsTopmost ? MacOsWindowInterop.FloatingWindowLevel : MacOsWindowInterop.DesktopCardWindowLevel)}");
        DesktopLog.Write($"[layer] mac group state name={_vm.Name} {MacOsWindowInterop.DescribeWindow(this)}");
    }

    /// <summary>
    /// macOS 版外观：
    /// <list type="bullet">
    /// <item>磨砂 = 自建的 NSVisualEffectView（BehindWindow + HUDWindow + Active），
    /// 插在 contentView 最底层，卡片底色叠在模糊上 —— 和 Windows 版 DWM 亚克力的关系一致。</item>
    /// <item>浅色底色预设时整块分区切浅色主题，否则白底上仍是近白字。</item>
    /// </list>
    /// 圆角不在这里处理：macOS 上由 contentView 与效果层各自的图层裁剪收口（对应 Windows 的 DWM 圆角），
    /// 阴影仍由 XAML 的 BoxShadow 画。
    /// </summary>
    private void ApplyChromeMac()
    {
        var look = DesktopHost.Look;

        ApplyTextPalette();

        // 底色是浅色（白色预设）时整块切浅色主题：文字、图标、描边全跟着主题资源走深色版
        var variant = DesktopPalette.IsLight(look) ? ThemeVariant.Light : ThemeVariant.Dark;
        if (RequestedThemeVariant != variant) RequestedThemeVariant = variant;

        // 白色卡面下的内衬跟着浓度走（深色档保持全局那套不动）
        ApplyTileResources(look);

        // 卡面圆角只认 MacCorner 这一个来源：XAML 里写的是 20，效果层与 contentView 的裁剪也按 20，
        // 三者必须同值 —— 差一档就会在四个角露出毛玻璃层的方形边，看着像卡里多套了一圈细框。
        Root.CardSurface.CornerRadius = new CornerRadius(MacCorner);

        // 窗口本身保持透明：底色交给 XAML 的 CardBrush，模糊交给下面自建的效果层。
        // 透明档只在 XAML 里声明一次：运行期再赋 TransparencyLevelHint 会让 macOS 后端
        // 重建渲染 surface，新 surface 按不透明处理，整块分区变成一块实心黑。
        MacOsWindowInterop.MakeTransparent(this);
        RefreshDesktopBlur();
    }

    /// <summary>
    /// 重新贴一遍毛玻璃效果层（开/关、尺寸变了都要重贴）。
    /// 尺寸用的是 ClientSize（Avalonia 在 macOS 上给的是「点」，与 NSSize 同单位，不用再乘 RenderScaling）。
    /// </summary>
    private void RefreshDesktopBlur()
    {
        var look = DesktopHost.Look;
        // ClientSize 在布局跑完前可能是 0（刚打开时），退回窗口自身的宽高。
        // SizeToContent=Height 的窗口在这时 Height 还是 NaN，不能把 NaN 传给效果层 setFrameSize:
        // 先跳过，等 OnSizeChanged / 巡检拿到真实尺寸后再贴。
        var size = ClientSize;
        var width = size.Width > 1 ? size.Width : Width;
        var height = size.Height > 1 ? size.Height : Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1) return;
        var ok = MacOsWindowInterop.SetDesktopBlur(this, look.Glass, MacCorner, width, height);
        DesktopLog.Write($"[chrome] macOS 毛玻璃 glass={look.Glass} ok={ok} size={width:F0}x{height:F0}");
    }

    /// <summary>
    /// macOS 磨砂补打 + 巡检。
    /// <para>
    /// 上屏头几拍补打：NSVisualEffectView 得等 contentView 里已经有 Avalonia 的绘制视图才摆得进去，
    /// 刚 attach 时那层可能还没建好（SetDesktopBlur 会返回 false）。
    /// 之后放慢成一拍一次的低频核对：Avalonia 重排 contentView 子视图（切主题、重设透明度、重上屏）
    /// 会把磨砂层埋到绘制视图下面，而这件事没有任何回调可听 —— 埋掉之后那块卡就一直是「没有磨砂」的样子，
    /// 直到用户再动一次外观。这里只读地核对层序，发现被埋了就重贴一次。
    /// </para>
    /// </summary>
    private void StartMacBlurWatch()
    {
        if (!OperatingSystem.IsMacOS()) return;

        _macBlurTimer?.Stop();
        _macBlurPasses = 0;
        _macBlurTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _macBlurTimer.Tick += (_, _) =>
        {
            if (_macBlurPasses < 3)
            {
                _macBlurPasses++;
                RefreshDesktopBlur();
                return;
            }

            _macBlurTimer!.Interval = TimeSpan.FromSeconds(2);
            var pinned = MacOsWindowInterop.IsDesktopBlurPinned(this);
            if (!_macBlurReported)
            {
                _macBlurReported = true;
                DesktopLog.Write($"[chrome] macOS 磨砂巡检初检 pinned={pinned}");
            }
            if (!pinned)
            {
                DesktopLog.Write("[chrome] macOS 磨砂层序被改动，重贴一次");
                RefreshDesktopBlur();
            }
        };
        _macBlurTimer.Start();
    }

    /// <summary>「显示桌面」还原后补一次层级与磨砂：DWM 会丢掉内容表面，宿主也要重新贴回卡下。</summary>
    private void OnOwnerRestored()
    {
        var h = Hwnd;
        if (h == nint.Zero || !IsVisible) return;
        if (_vm.IsTopmost) DesktopEmbed.EnsureTopmost(h);
        else DesktopEmbed.PinBottom(h);
        _frame.RepinBehindOwner();
        DesktopEmbed.ForcePresent(h);
    }

    /// <summary>
    /// macOS 卡片圆角（DIP），必须与卡面 Border 的 CornerRadius 一致：卡面、毛玻璃效果层、
    /// contentView 裁剪三处同值，四角才是同一条弧。之前裁剪写 8、卡面写 20，效果层在角上多出
    /// 一块方形边（没有磨砂时尤其明显，看着像卡片内部叠了一圈多余的细框）。
    /// </summary>
    private const int MacCorner = 20;

    /// <summary>重打圆角 + 磨砂 + 桌面层级（外观变更、尺寸变化后调用）。Windows 走玻璃宿主，macOS 走自建效果层。</summary>
    public void ApplyChrome()
    {
        // macOS：没有 DWM 圆角 / 玻璃宿主那一套，改用自建的 NSVisualEffectView 磨砂层
        if (OperatingSystem.IsMacOS())
        {
            ApplyChromeMac();
            return;
        }

        // 白色卡面下的设备卡 / 电源键内衬跟着浓度一起淡（深色档保持全局那套不动）
        ApplyTileResources(DesktopHost.Look);
        // 自定义前景色不依赖主题切换：每次打外观都重写一遍三支 DskText*
        ApplyTextPalette();
        _frame.ApplyChrome();
    }

    /// <summary>磨砂底板窗口句柄（没有宿主时为零）。</summary>
    public nint HostHandle => _frame.HostHandle;

    /// <summary>把玻璃宿主与投影重新钉回全部卡片之下：其它卡片新上桌或改序后由宿主统一调用。</summary>
    public void RepinGlass() => _frame.RepinBehindOwner();

    /// <summary>
    /// 自定义前景色：写到本窗 Resources 的三支 DskText* 键上，组件里所有
    /// <c>DynamicResource DskText*Brush</c> 自动跟着换；跟随主题时摘掉这三支键回落主题色。
    /// </summary>
    private void ApplyTextPalette() => DesktopPalette.ApplyTextResources(Resources, DesktopHost.Look);

    /// <summary>
    /// 浅色卡面下那几层内衬（设备卡 <c>DskCardBrush</c>、电源键 <c>DskSwitchBrush</c>）
    /// 就地覆盖在窗口资源里，面板里的 DynamicResource 会按视觉树找到这一份。
    /// 深色档交还给 App 级资源：从白卡切回深色时必须覆盖回去，不能留着上一份浅色覆盖。
    /// </summary>
    private void ApplyTileResources(DesktopAppearance look)
    {
        var variant = DesktopPalette.IsLight(look) ? ThemeVariant.Light : ThemeVariant.Dark;
        Resources["DskCardBrush"] = DesktopPalette.PaperTileBrush(look)
            ?? ThemeBrush("DskCardBrush", variant);
        Resources["DskSwitchBrush"] = DesktopPalette.PaperSwitchBrush(look)
            ?? ThemeBrush("DskSwitchBrush", variant);
        Resources["DskPillBrush"] = DesktopPalette.PaperPillBrush(look)
            ?? ThemeBrush("DskPillBrush", variant);

        static IBrush ThemeBrush(string key, ThemeVariant variant)
        {
            if (Application.Current?.TryGetResource(key, variant, out var res) == true && res is IBrush brush)
                return brush;
            return Brushes.Transparent;
        }
    }

    /// <summary>
    /// 外观（背景浓度 / 毛玻璃 / 底色）改动后立即作用到这块分区：
    /// 1) 让 Avalonia 内容重画一帧 —— 底色是从 VM 换进来的画刷，必须真落到画面上；
    /// 2) 让玻璃外壳按新参数重打磨砂 / 投影，再把这一帧推出去等合成；
    /// 全程**不动窗口几何**，否则拖动时整块分区会跟着 1px 抖动。
    /// </summary>
    public void ReapplyAppearance()
    {
        // 内衬画刷只是内容层，拖动中也要跟着滑杆换；材质那一套才需要等松手
        ApplyTileResources(DesktopHost.Look);

        InvalidateVisual();
        Root.InvalidateVisual();

        // macOS：磨砂是 NSVisualEffectView 自己跟着内容重算的，没有「快照过期」这回事
        if (OperatingSystem.IsMacOS())
        {
            ApplyChromeMac();
            MacOsWindowInterop.Redraw(this);
            return;
        }

        var h = Hwnd;
        if (h == nint.Zero || !IsVisible || _dragging || _resizing) return;
        ApplyChrome();
        _frame.Sync();
        DesktopEmbed.NudgePresent(h);
        DesktopLog.Write($"[chrome] 重打磨砂 reason=appearance hwnd={h}");
    }

    /// <summary>
    /// 重取一次磨砂材质：原生宿主按「窗口被 invalidate」取样，
    /// 开机那段时序里第一次取样时桌面还没合成完，材质会停在动画帧上，
    /// 重打外壳 + 1px 尺寸抖动 = 强制重新取样。
    /// </summary>
    private void RefreshMaterial(string reason)
    {
        // macOS：重新写一次材质 hint + 让窗口重画就够了
        if (OperatingSystem.IsMacOS())
        {
            ApplyChromeMac();
            MacOsWindowInterop.Redraw(this);
            return;
        }

        var h = Hwnd;
        if (h == nint.Zero || !IsVisible || _dragging || _resizing) return;
        ApplyChrome();
        _frame.Sync();
        DesktopEmbed.ForcePresent(h);
        DesktopLog.Write($"[chrome] 重打磨砂 reason={reason} hwnd={h}");
    }

    /// <summary>挂上桌面后再补打两轮：开机启动时 DWM 的首次取样往往还是空的。</summary>
    private void StartMaterialSettle()
    {
        _settleTimer?.Stop();
        _settlePasses = 0;
        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _settleTimer.Tick += (_, _) =>
        {
            if (++_settlePasses > 2)
            {
                _settleTimer?.Stop();
                _settleTimer = null;
                return;
            }
            RefreshMaterial($"settle{_settlePasses}");
        };
        _settleTimer.Start();
    }

    /// <summary>
    /// 开机/切层后补打一小段时间：Avalonia 合成会反复重置 ExStyle，
    /// NOACTIVATE 掉了点一下就把整个桌面窗口集抬到前台，TOPMOST 掉了置顶的分区又会被盖住。
    /// </summary>
    private void StartGuard()
    {
        // macOS：不用补 ExStyle —— NSWindow 的 level 不会被系统重置，也就没有「掉了又被盖住」的问题
        if (OperatingSystem.IsMacOS()) return;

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
            // 只在 ExStyle 真被重置时补层级。无条件每 60ms 压一次底，
            // 玻璃宿主会被反复挤到卡下面再重钉，DWM 每次都重采背景 —— 看起来就是背景连闪。
            var exChanged = DesktopEmbed.EnsureNoActivate(h);
            if (_vm.IsTopmost)
            {
                DesktopEmbed.EnsureTopmost(h);
                if (exChanged)
                {
                    _frame.RepinBehindOwner();
                    _frame.ReassertSampling();   // 修样式会触发 FRAMECHANGED，DWM 可能借机停掉宿主采样
                }
            }
            else if (!_dragging && !_resizing && exChanged)
            {
                DesktopEmbed.PinBottom(h);
                _frame.RepinBehindOwner();
                if (_frame.UsesNativeGlass)
                {
                    if (!_frame.Sync()) _frame.FallbackToAcrylic("guard");
                    else _frame.ReassertSampling();   // 修样式会触发 FRAMECHANGED，DWM 可能借机停掉宿主采样
                }
            }

            if (++_guardTicks < 24) return;

            // 桌面态补打 1.4s 就够了；置顶态不能停表 —— Avalonia 随时可能重写 ExStyle，
            // 停表后置顶位一旦被覆盖就再没人补，分区会悄无声息掉回普通窗口后面。降频继续守着。
            if (!_vm.IsTopmost)
            {
                _guard?.Stop();
                return;
            }
            if (_guardTicks == 24 && _guard != null)
                _guard.Interval = TimeSpan.FromMilliseconds(500);
        };
        _guard.Start();
    }

    /// <summary>
    /// 给分区窗装 WndProc 子类：
    /// 1. WM_WINDOWPOSCHANGING 的 WINDOWPOS 补 SWP_NOZORDER | SWP_NOOWNERZORDER —— 坐标照改、层级不动。
    ///    WS_EX_NOACTIVATE 只挡激活，挡不住 Avalonia 写位置/尺寸时那次 SetWindowPos 把窗口顶到
    ///    非置顶层最上面（连带整条 Progman 桌面带，Zonex 卡片也会跟着盖住前台软件）。
    ///    只补 SWP_NOZORDER 不够：owner=Progman 的窗口还会被系统按 owner 链连带重排，
    ///    必须同时 SWP_NOOWNERZORDER 才能整组不动。
    /// 2. WM_MOUSEACTIVATE 直接回 MA_NOACTIVATE —— 兜住 ExStyle 被合成重置的瞬间。
    /// </summary>
    private void InstallWndProc()
    {
        // macOS 没有 WndProc 可子类化（也没有 user32），这层压 Z 序的机制整块不存在
        if (!OperatingSystem.IsWindows()) return;

        if (_hwnd == nint.Zero || _wndProcDelegate != null) return;

        _wndProcDelegate = WndProc;
        _wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _originalWndProc = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    /// <summary>Avalonia 若重装过 WndProc，原样接回去继续压 Z 序，避免链到自己无限递归。</summary>
    private void EnsureWndProc()
    {
        // macOS 没有 WndProc 可子类化（也没有 user32），这层压 Z 序的机制整块不存在
        if (!OperatingSystem.IsWindows()) return;

        if (_hwnd == nint.Zero || _wndProcDelegate == null) return;
        var current = DesktopNative.GetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC);
        if (current == _wndProcPtr || current == nint.Zero) return;
        _originalWndProc = current;
        DesktopNative.SetWindowLongPtr(_hwnd, DesktopNative.GWL_WNDPROC, _wndProcPtr);
    }

    private nint WndProc(nint hWnd, uint uMsg, nint wParam, nint lParam)
    {
        if (uMsg == DesktopNative.WM_MOUSEACTIVATE)
            return new nint(DesktopNative.MA_NOACTIVATE);

        // 系统 NC 一律不画：分区内容是 20px 大圆角，系统那层边框/标题会叠成双弧
        if (uMsg == 0x0085 /* WM_NCPAINT */) return nint.Zero;
        if (uMsg == 0x0086 /* WM_NCACTIVATE */) return (nint)1;

        // Win+D 拒绝最小化：桌面组件不是普通应用窗口
        if (uMsg == 0x0112 /* WM_SYSCOMMAND */
            && ((int)wParam & 0xFFF0) == 0xF020 /* SC_MINIMIZE */)
            return nint.Zero;

        // 桌面重合成（透明效果开关 / 分辨率或壁纸变化 / explorer 起停）会把窗口材质打回
        // 系统 fallback 的实心灰底，这几条广播就是「该重取磨砂了」的信号
        if (uMsg == DesktopNative.WM_DWMCOMPOSITIONCHANGED
            || uMsg == DesktopNative.WM_DISPLAYCHANGE
            || uMsg == DesktopEmbed.ShellReadyMessage)
            Dispatcher.UIThread.Post(() =>
            {
                // 透明效果被关掉时 DWM 不再给背景采样，玻璃宿主会糊出一块纯黑 ——
                // 先重探系统状态，再让所有桌面卡片（含数据卡）按新状态重打底色与材质
                DesktopEmbed.RefreshSystemEffects();
                DesktopHost.ApplyAppearance();
                RefreshMaterial($"msg:0x{uMsg:X}");
            });

        // 拔插屏幕、以及 explorer（任务栏）就绪：让落位逻辑重新判定家屏在不在。
        // 分区常驻，这两条广播比主窗的屏幕事件更可靠。
        if (uMsg == DesktopNative.WM_DISPLAYCHANGE || uMsg == DesktopEmbed.ShellReadyMessage)
            Dispatcher.UIThread.Post(DisplayWatcher.Notify);

        // 坐标照改、层级不动；玻璃宿主同帧跟住卡窗，避免拖动时糊影晚一帧
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGING)
        {
            var wp = Marshal.PtrToStructure<DesktopNative.WINDOWPOS>(lParam);

            // 只改 Z 不改几何（外部强制置顶、最小化前台窗口引起的整条桌面带重排）时不必跟随几何：
            // 这一刻 N 张卡 × 玻璃宿主会同时 SetWindowPos 并逼 DWM 重采一次背景，消息链被拖住，
            // 整台机器的输入也跟着一起等（2026-11-29 实测成因）。几何没变就没有跟的必要。
            var geometryFrozen = (wp.flags & (DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE))
                                 == (DesktopNative.SWP_NOMOVE | DesktopNative.SWP_NOSIZE);
            if (!geometryFrozen) _frame.FollowOwnerMove(lParam);

            if (!DesktopEmbed.ZOrderChangeAllowed)
            {
                var changed = false;
                if (_vm.IsTopmost)
                {
                    if (wp.hwndInsertAfter != DesktopNative.HWND_TOPMOST)
                    {
                        wp.hwndInsertAfter = DesktopNative.HWND_TOPMOST;
                        changed = true;
                    }
                    if ((wp.flags & DesktopNative.SWP_NOZORDER) != 0)
                    {
                        wp.flags &= ~DesktopNative.SWP_NOZORDER;
                        changed = true;
                    }
                }
                else
                {
                    var flags = wp.flags | DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOOWNERZORDER;
                    if (flags != wp.flags)
                    {
                        wp.flags = flags;
                        changed = true;
                    }
                }
                if (changed) Marshal.StructureToPtr(wp, lParam, false);
            }
        }

        // 宿主必须紧贴卡窗正下方：Avalonia 或系统重排后玻璃可能翻到内容上面
        if (uMsg == DesktopNative.WM_WINDOWPOSCHANGED || uMsg == 0x0005 /* WM_SIZE */)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_dragging || _resizing) return;
                _frame.Sync();
                // 高度动画每帧都会走到这里：磨砂宿主跟几何即可，
                // 不再每帧重钉一次 Z 序（多一次 SetWindowPos 就多一次背景重采）。
                if (!_heightAnimating) _frame.RepinBehindOwner();
            }, DispatcherPriority.Render);
        }

        return _originalWndProc != nint.Zero
            ? DesktopNative.CallWindowProcW(_originalWndProc, hWnd, uMsg, wParam, lParam)
            : DesktopNative.DefWindowProcW(hWnd, uMsg, wParam, lParam);
    }

    private void RestoreWndProc()
    {
        // macOS 没有 WndProc 可子类化（也没有 user32），这层压 Z 序的机制整块不存在
        if (!OperatingSystem.IsWindows()) return;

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

    /// <summary>窗口透明投影边上的右键：开当前这块分区的菜单；按在控件上仍交给控件。</summary>
    private void OnWindowAnyPressed(object? sender, PointerPressedEventArgs e)
    {
        // 被点中的分区就是当前焦点卡，必须在最上面
        if (!_dragging) DesktopHost.BringCardToTop(this);
    }

    private void OnWindowRightClick(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonPressed) return;
        if (DesktopGroupView.IsInteractiveSource(e.Source as Visual)) return;
        e.Handled = true;
        if (CursorPosition.TryGet(out var p))
            DesktopHost.OpenGroupMenu(_vm, new PixelRect(p.X, p.Y, 1, 1));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_dragging || _resizing) DesktopAlignGuide.End();
        _vm.PropertyChanged -= OnVmPropertyChanged;
        if (_group != null)
        {
            _group.Devices.CollectionChanged -= OnDevicesChanged;
            _group.Scenes.CollectionChanged -= OnDevicesChanged;
        }
        Root.ReleaseContent();
        Root.Host = null;
        _guard?.Stop();
        _chromeTimer?.Stop();
        _settleTimer?.Stop();
        _macBlurTimer?.Stop();
        _macBlurTimer = null;
        StopHeightAnimation();
        RestoreWndProc();
        try { _frame.Dispose(); } catch { }
        if (_hwnd != nint.Zero) DesktopEmbed.ClearAcrylic(_hwnd);
    }

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        // 拖拽排序是「摘一张再插回」：条目数没变，不能按新增内容去放宽窗口
        if (_group?.IsReordering == true) return;
        // 事件是在下一次布局前同步派发的：此时 Height 还是「加这些之前」的高度，
        // 正好用来推算加完之后的底部会不会顶出桌面（删内容不收窄，尊重用户手拉的宽度）
        var added = e.NewItems?.Count ?? 1;
        var devices = _group?.Devices.Count ?? 0;
        var scenes = _group?.Scenes.Count ?? 0;
        var sceneBatch = ReferenceEquals(sender, _group?.Scenes);
        FitIntoDesktop(devices, scenes,
            sceneBatch ? devices : devices - added,
            sceneBatch ? scenes - added : scenes);
    }

    /// <summary>
    /// 加内容时优先「加宽一列」而不是继续向下长：分区常摆在桌面下缘，
    /// 往下多的那一行直接被桌沿（或任务栏）挡在屏幕外，用户勾完看不到新东西，只能自己拖宽。
    /// 列数由宫格宽度决定，所以这里是把窗口加宽到能多放一列，行数随之减下来。
    /// </summary>
    /// <param name="newDevices">加完之后的设备数。</param>
    /// <param name="newScenes">加完之后的场景数；场景另起一面宫格，行数各自取整再相加。</param>
    /// <param name="oldDevices">当前窗口高度对应的设备数（同一批时即「只核对能不能放下」）。</param>
    /// <param name="oldScenes">当前窗口高度对应的场景数。</param>
    private void FitIntoDesktop(int newDevices, int newScenes, int oldDevices, int oldScenes)
    {
        if (newDevices + newScenes <= 0 || _vm.Collapsed) return;
        // 手拉过高度的分区：高度是用户定的，不再为了「放下新内容」去自作主张加宽
        if (SupportsCustomHeight && _vm.Model.Height > 1) return;

        var grid = Root.DeviceGrid;
        var minItem = grid?.MinItemWidth ?? DesktopGroupView.CardMinWidth;
        var spacing = grid?.Spacing ?? 0;

        // 列数/行高优先取实测值：宫格未参与布局（空分区）时退回「一列 + 推算行高」
        var columns = grid != null && grid.Bounds.Width > 1
            ? Math.Max(1, (int)Math.Floor((grid.Bounds.Width + spacing) / (minItem + spacing)))
            : 1;
        var rowHeight = grid != null && grid.Children.Count > 0 && grid.Children[0].Bounds.Height > 1
            ? grid.Children[0].Bounds.Height
            : CardRowDip;
        var oldRows = Rows(oldDevices, oldScenes, columns);
        var chrome = Math.Max(ChromeDip, Height - oldRows * rowHeight);

        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        var work = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        var scale = RenderScaling <= 0 ? 1 : RenderScaling;

        var rows = Rows(newDevices, newScenes, columns);
        var width = Width;
        while (Position.Y + (chrome + rows * rowHeight) * scale > work.Bottom)
        {
            var nextRows = Rows(newDevices, newScenes, columns + 1);
            // 加一列却减不了行（例如只多出一台），加宽没有意义
            if (nextRows >= rows) break;
            var next = width + minItem + spacing;
            if (next > Models.DesktopGroupModel.MaxWidth) break;
            // 往右长会把右缘顶出这块屏，同样看不见，宁可不加
            if (Position.X + next * scale > work.Right) break;
            columns++;
            rows = nextRows;
            width = next;
        }

        if (Math.Abs(width - Width) > 0.5) _vm.Width = Math.Round(width);
    }

    /// <summary>设备与场景各占一面宫格：行数是两段分别取整再相加，不是合起来的总数除列数。</summary>
    private static int Rows(int devices, int scenes, int columns)
        => (int)Math.Ceiling(devices / (double)columns) + (int)Math.Ceiling(scenes / (double)columns);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DesktopZoneVm.Width):
                if (Math.Abs(Width - _vm.Width) > 0.5) Width = _vm.Width;
                ScheduleChrome();
                break;
            case nameof(DesktopZoneVm.Collapsed):
                BeginHeightAnimation();
                ScheduleChrome();
                break;
            case nameof(DesktopZoneVm.ContentVisible):
                // 展开时内容先挂回树，SizeToContent=Height 会在下一帧把窗口直接撑到全高，
                // 抢在高度动画前面就成了「瞬间弹开」。先在 ContentVisible 这一拍把高度锁在折叠高度，
                // 紧接着的 Collapsed 回调再从 46 逐帧长到自然高度，全程平滑无跳变。
                if (!_vm.Collapsed && SizeToContent != SizeToContent.Manual)
                {
                    SizeToContent = SizeToContent.Manual;
                    Height = CollapsedChromeHeight;
                }
                ScheduleChrome();
                break;
            case nameof(DesktopZoneVm.IsTopmost):
                ApplyTopmost(_vm.IsTopmost);
                break;
        }
    }

    // ================= 高度展开 / 收起动画 =================

    /// <summary>
    /// 折叠 / 展开：把窗口从当前高度缓出到目标高度。
    /// 展开时先维持折叠高度，等内容挂上后量一次自然高度再开始长高，
    /// 这样既不会先闪成全高，也不会把内容压扁（窗口只做裁剪，内容按原尺寸淡入）。
    /// </summary>
    private void BeginHeightAnimation()
    {
        var request = ++_heightRequest;
        var expanding = !_vm.Collapsed;
        // 展开这一拍就抬到全部组件之上：动画从折叠高度开始长，不能被旁边的分区压住
        if (expanding) DesktopHost.BringCardToTop(this);

        // 展开：起点就是刚锁定的折叠高度（不读 Bounds —— 内容挂上后它可能已被撑到全高，
        // 那样动画会从全高走到全高，看着仍像瞬间弹开）。
        // 收起 / 中途反向：从窗口当前实际高度续接，不回跳。
        var start = expanding
            ? (double.IsNaN(Height) ? CollapsedChromeHeight : Height)
            : (Bounds.Height > 1
                ? Bounds.Height
                : (double.IsNaN(Height) ? CollapsedChromeHeight : Height));

        // 动画期间由本类接管高度；展开落定后再交回 SizeToContent 自动高度
        SizeToContent = SizeToContent.Manual;
        Height = Math.Max(CollapsedChromeHeight, start);

        // 内容树现在（设备分区折叠时也不再卸载）已经在树上，直接量自然高度即可，
        // 不再等下一帧 Loaded —— 少一帧空窗，点下去就开始长高。
        var target = expanding ? ExpandTargetHeight() : CollapsedChromeHeight;
        if (expanding && target <= CollapsedChromeHeight + 0.5)
        {
            // 首次展开、内容刚挂上还没量出高度：等这一帧布局完再量一次
            Dispatcher.UIThread.Post(() =>
            {
                if (request != _heightRequest || _vm.Collapsed) return;
                StartHeightTween(ExpandTargetHeight());
            }, DispatcherPriority.Loaded);
            return;
        }

        StartHeightTween(target);
    }

    /// <summary>展开后该到多高：手拉过就是存档高度，没拉过按内容自然高（灯光分区用默认四行高）。</summary>
    private double ExpandTargetHeight()
        => SupportsCustomHeight && EffectiveFixedHeight > 1
            ? Math.Max(MinExpandedHeight, EffectiveFixedHeight)
            : MeasureNaturalHeight();

    /// <summary>
    /// 量出展开后的自然高度：给根视图无限高度，Grid 里的星号行在无限约束下按 Auto 处理，
    /// 量到的就是「标题栏 + 当前内容」应有的高度。
    /// </summary>
    private double MeasureNaturalHeight()
    {
        Root.Measure(new Size(Width, double.PositiveInfinity));
        return Math.Max(CollapsedChromeHeight, Root.DesiredSize.Height);
    }

    private void StartHeightTween(double target)
    {
        _heightFrom = Height;
        _heightTo = Math.Max(CollapsedChromeHeight, target);
        _heightWatch.Restart();
        _heightAnimating = true;

        if (Math.Abs(_heightTo - _heightFrom) < 0.5)
        {
            Height = _heightTo;
            FinishHeightAnimation();
            return;
        }

        if (_heightTimer == null)
        {
            _heightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HeightAnimationTickMs) };
            _heightTimer.Tick += OnHeightAnimationTick;
        }
        if (!_heightTimer.IsEnabled) _heightTimer.Start();
    }

    private void OnHeightAnimationTick(object? sender, EventArgs e)
    {
        // 用真实经过时间算进度：定时器被系统拖慢时不会把动画拉长，反向点击也能从当前位置续接
        var t = Math.Min(1.0, _heightWatch.Elapsed.TotalMilliseconds / HeightAnimationMs);
        var eased = t < 0.5
            ? 4 * t * t * t
            : 1 - Math.Pow(-2 * t + 2, 3) / 2; // easeInOutCubic
        Height = _heightFrom + (_heightTo - _heightFrom) * eased;

        if (t < 1) return;
        FinishHeightAnimation();
    }

    private void FinishHeightAnimation()
    {
        StopHeightAnimation();
        Height = _heightTo;
        _heightAnimating = false;

        // 展开落定后交回自动高度，之后往分区里加设备仍能随内容长高；
        // 折叠保持 Manual，等 VM 卸载内容时不会先弹回全高。
        // 手拉过高度的分区继续锁在存档高度，不再交回自动高度。
        if (!_vm.Collapsed)
        {
            if (SupportsCustomHeight && EffectiveFixedHeight > 1)
            {
                SizeToContent = SizeToContent.Manual;
                Height = Math.Max(MinExpandedHeight, EffectiveFixedHeight);
            }
            else
            {
                SizeToContent = SizeToContent.Height;
                Height = double.NaN;
            }

            // 展开落定后再确认一次层级（动画期间可能又被别的卡片点中抬上去过）
            if (!_vm.IsTopmost)
                Dispatcher.UIThread.Post(() => DesktopHost.BringCardToTop(this), DispatcherPriority.Render);
        }

        // 动画期间没逐帧重打的圆角 / 磨砂，在这里一次补回来（只付一次 DWM 重采的代价）
        ApplyChrome();
    }

    private void StopHeightAnimation()
    {
        _heightAnimating = false;
        _heightWatch.Stop();
        if (_heightTimer is not { } timer) return;
        timer.Stop();
        timer.Tick -= OnHeightAnimationTick;
        _heightTimer = null;
    }

    /// <summary>
    /// 标题栏图钉：在「贴桌面」和「浮在所有窗口之上」之间切换。
    /// 置顶要摘掉 Progman 从属，取消置顶要重新挂回去并压底 —— 两条路径都会改窗口样式，
    /// 所以全程 cloak，跟开机贴桌面同一套做法。
    /// </summary>
    private void ApplyTopmost(bool on)
    {
        // macOS：置顶 = level 抬到 kCGFloatingWindowLevel，取消钉住回桌面卡片层
        if (OperatingSystem.IsMacOS())
        {
            Topmost = on;
            if (on) MacOsWindowInterop.SetFloatingLevel(this);
            else MacOsWindowInterop.SetDesktopCardLevel(this);
            return;
        }

        var h = Hwnd;
        if (h == nint.Zero) return;

        DesktopEmbed.SetCloaked(h, true);
        try
        {
            // Avalonia 自己那份 Topmost 也要跟着改：它写位置时按这个值决定 SetWindowPos 的插入位置，
            // 只改原生样式会让两边状态打架
            Topmost = on;
            if (on) DesktopEmbed.PinTop(h);
            else
            {
                DesktopEmbed.Attach(h);
                ApplyChrome();
                DesktopEmbed.PinBottom(h);
            }
        }
        finally
        {
            DesktopEmbed.SetCloaked(h, false);
        }

        if (_frame.UsesNativeGlass)
        {
            _frame.Sync();
            _frame.PrimeForShow();
            _frame.RepinBehindOwner();
        }

        DesktopEmbed.ForcePresent(h);
        StartGuard();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _frame.Sync();
        // 拖动 / 拉伸期间材质整块跳过，但圆角区域得跟着新矩形走：
        // 否则 Win10 上窗口已经放大、内容也重排了，屏上还被旧区域裁在原框里
        _frame.SyncShape();
        // 高度动画期间每一帧都在改尺寸：不再逐帧重打圆角 / 材质（结束时会统一补一次），
        // 只让玻璃宿主跟住几何，少掉几十次 DWM 背景重采。
        if (!_heightAnimating) ScheduleChrome();
    }

    /// <summary>尺寸/布局变化后延迟重打一次：拖动拉伸时逐帧重裁 Region 会闪。</summary>
    private void ScheduleChrome()
    {
        if (_chromeTimer == null)
        {
            _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _chromeTimer.Tick += (_, _) =>
            {
                _chromeTimer?.Stop();
                _chromeTimer = null;
                ApplyChrome();
            };
        }
        _chromeTimer.Stop();
        _chromeTimer.Start();
    }

    // ================= 拖动 / 拉伸 =================
    // 坐标一律取系统光标（屏幕像素）：贴桌面窗拖动时指针相对窗口的位置不变，
    // 用窗口内坐标算位移会自己抵消掉，只有屏幕坐标才推得动。

    public void BeginDrag()
    {
        if (_vm.IsLocked) return;
        // 跨平台取光标：Windows 走 user32.GetCursorPos，macOS 走 CoreGraphics 事件源，
        // 直接调 DesktopNative 在 macOS 上会 DllNotFound 把进程 abort 掉。
        if (!CursorPosition.TryGet(out var p)) return;
        _dragging = true;
        _dragCursor = (p.X, p.Y);
        _dragOrigin = Position;
        EnsureWndProc();
        // 拖动中的卡片必须在所有组件最上面：否则被别的卡片压住半边、还会跟着闪
        DesktopHost.BringCardToTop(this);
        DesktopAlignGuide.BeginDrag(this);
        // Win10 上先摘掉磨砂/投影，拖动期间只有分区窗跟手（松手在 EndDrag 补回来）
        _frame.BeginDragLite();
    }

    public void UpdateDrag()
    {
        if (!_dragging || !CursorPosition.TryGet(out var p)) return;
        var candidate = new PixelPoint(_dragOrigin.X + (p.X - _dragCursor.X),
            _dragOrigin.Y + (p.Y - _dragCursor.Y));
        Position = DesktopAlignGuide.ApplyMove(this, candidate);
    }

    public void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        DesktopAlignGuide.End();
        _frame.EndDragLite();
        SavePosition();
    }

    public void BeginResize(bool fromLeft = false)
    {
        if (_vm.IsLocked) return;
        if (!CursorPosition.TryGet(out var p)) return;
        _resizing = true;
        _cornerResize = false;
        _resizeFromLeft = fromLeft;
        _dragCursor = (p.X, p.Y);
        _resizeStartWidth = Width;
        _resizeStartX = Position.X;
        DesktopAlignGuide.BeginResize(this);
        _frame.BeginDragLite();
    }

    public void UpdateResize()
    {
        if (!_resizing || !CursorPosition.TryGet(out var p)) return;
        // Windows：光标是物理像素、Width 是 DIP，要除以缩放比；Position 同样是物理像素，所以回写时再乘回去。
        // macOS：光标（CGEventGetLocation）、Width、Position 全是「点」，同一个单位，换算会把速度搞错一倍。
        var scale = OperatingSystem.IsMacOS() ? 1 : (RenderScaling <= 0 ? 1 : RenderScaling);

        double width;
        var x = _resizeStartX;

        if (!_resizeFromLeft)
        {
            var delta = (p.X - _dragCursor.X) / scale;
            width = Math.Clamp(_resizeStartWidth + delta,
                Models.DesktopGroupModel.MinWidth, Models.DesktopGroupModel.MaxWidth);
        }
        else
        {
            // 左缘拉伸：右边缘钉住，宽度变化量反推 X；不允许把左缘拖出这块屏
            var (vx, _, _, _) = DesktopEmbed.VirtualScreen();
            var maxWidth = Math.Max(Models.DesktopGroupModel.MinWidth,
                Math.Min(Models.DesktopGroupModel.MaxWidth,
                         _resizeStartWidth + (_resizeStartX - vx) / scale));
            var deltaLeft = (p.X - _dragCursor.X) / scale;
            width = Math.Clamp(_resizeStartWidth - deltaLeft,
                Models.DesktopGroupModel.MinWidth, maxWidth);
            x = _resizeStartX + (int)Math.Round((_resizeStartWidth - width) * scale);
        }

        // 对齐辅助线：只吸附跟着手走的那条竖边（左边 / 右边），高度不变
        double heightDip = Bounds.Height > 1 ? Bounds.Height : HeightDip();
        var rect = new AlignRectPx(x, Position.Y, Math.Max(1, width) * scale, Math.Max(1, heightDip) * scale);
        var snapped = DesktopAlignGuide.ApplyResize(this, rect,
            _resizeFromLeft ? AlignEdges.Left : AlignEdges.Right);
        width = snapped.W / scale;
        x = (int)Math.Round(snapped.X);

        // 吸附量很小，仍按原上下限夹一次，避免在极限处越界
        double minW = Models.DesktopGroupModel.MinWidth;
        double maxW = Models.DesktopGroupModel.MaxWidth;
        if (_resizeFromLeft)
        {
            var (vx, _, _, _) = DesktopEmbed.VirtualScreen();
            maxW = Math.Max(minW, Math.Min(maxW, _resizeStartWidth + (_resizeStartX - vx) / scale));
        }
        double clampedW = Math.Clamp(width, minW, maxW);
        if (Math.Abs(clampedW - width) > 0.01)
        {
            width = clampedW;
            if (_resizeFromLeft)
                x = _resizeStartX + (int)Math.Round((_resizeStartWidth - width) * scale);
        }

        if (x != Position.X) Position = new PixelPoint(x, Position.Y);
        if (Math.Abs(Width - width) >= 0.5) Width = width;
    }

    public void EndResize()
    {
        if (!_resizing || _cornerResize) return;
        _resizing = false;
        DesktopAlignGuide.End();
        _vm.Width = Math.Round(Width);
        _frame.EndDragLite();
        ApplyChrome();
        SavePosition();
    }

    // ================= 四角自由拉伸 =================
    // 左上 / 右上 / 左下 / 右下四个角都能拖：拉左边改 X、拉上边改 Y，
    // 宽高各按各自的手势连续变化（不吸附格点、不归一形状）。
    // 高度一旦被手拖过就写进模型的 Height，之后窗口不再由内容撑高。
    // 例外是监控卡：画面必须保持 16:9，高度由宽度推出来（多出来的高度只会是一片空卡），
    // 所以它只认宽度，四角拉的是宽，高自动跟着宽走。

    public void BeginCornerResize(bool fromLeft, bool fromTop, bool verticalOnly = false)
    {
        if (_vm.IsLocked) return;
        if (_vm.Collapsed) return;
        if (!CursorPosition.TryGet(out var p)) return;

        _resizing = true;
        _cornerResize = true;
        _verticalOnly = verticalOnly;
        _resizeFromLeft = verticalOnly ? false : fromLeft;
        // 监控卡不认高度：上边也当左右缘拖，不挪 Y
        _resizeFromTop = fromTop && SupportsCustomHeight;
        _dragCursor = (p.X, p.Y);
        _resizeStartWidth = Width;
        _resizeStartX = Position.X;
        _resizeStartY = Position.Y;

        // SizeToContent=Height 时 Height 是 NaN：先把眼下真实高度接过来，再切成手控。
        // Bounds 是布局单位（DIP），与 Height 同单位，直接取，不能再除 RenderScaling ——
        // 除一次就等于「一按下窗口先缩到 1/缩放」，之后整段拖拽都比光标高出一截，看着就是不跟手。
        // 监控卡保持自动高度（16:9），不切。
        if (SupportsCustomHeight)
        {
            var current = Bounds.Height > 1 ? Bounds.Height : HeightDip();
            SizeToContent = SizeToContent.Manual;
            Height = Math.Max(MinExpandedHeight, current);
            _resizeStartHeight = Height;
        }
        DesktopAlignGuide.BeginResize(this);
        _frame.BeginDragLite();
    }

    /// <summary>
    /// 按住上 / 下缘只改高度：与四角共用同一条会话（<see cref="_verticalOnly"/> 让宽度不动）。
    /// 监控卡的高度由 16:9 画面推出来，折叠态只有一条标题栏，这两种直接不接手势。
    /// </summary>
    public void BeginHeightResize(bool fromTop)
    {
        if (!SupportsCustomHeight) return;
        BeginCornerResize(fromLeft: false, fromTop: fromTop, verticalOnly: true);
    }

    public void UpdateCornerResize()
    {
        if (!_resizing || !_cornerResize || !CursorPosition.TryGet(out var p)) return;
        // Windows 的光标是物理像素，除缩放换回 DIP；macOS 的光标本就是逻辑点（系数 1）。
        var scale = OperatingSystem.IsWindows() && RenderScaling > 0 ? RenderScaling : 1.0;
        var dx = (p.X - _dragCursor.X) / scale;
        var dy = (p.Y - _dragCursor.Y) / scale;
        var (vx, vy, _, _) = DesktopEmbed.VirtualScreen();

        double width;
        var x = _resizeStartX;

        if (_verticalOnly)
        {
            // 只拖上 / 下缘：宽度与 X 一律不动
            width = _resizeStartWidth;
        }
        else if (_resizeFromLeft)
        {
            // 右缘钉住：宽度变化反推 X，左缘不许拖出虚拟桌面
            var maxWidth = Math.Max(Models.DesktopGroupModel.MinWidth,
                Math.Min(Models.DesktopGroupModel.MaxWidth,
                         _resizeStartWidth + (_resizeStartX - vx) / scale));
            width = Math.Clamp(_resizeStartWidth - dx, Models.DesktopGroupModel.MinWidth, maxWidth);
            x = _resizeStartX + (int)Math.Round((_resizeStartWidth - width) * scale);
        }
        else
        {
            width = Math.Clamp(_resizeStartWidth + dx,
                Models.DesktopGroupModel.MinWidth, Models.DesktopGroupModel.MaxWidth);
        }

        double height = Bounds.Height > 1 ? Bounds.Height : HeightDip();
        var y = _resizeStartY;

        if (SupportsCustomHeight)
        {
            if (_resizeFromTop)
            {
                var maxHeight = Math.Max(MinExpandedHeight,
                    Math.Min(MaxExpandedHeight,
                             _resizeStartHeight + (_resizeStartY - vy) / scale));
                height = Math.Clamp(_resizeStartHeight - dy, MinExpandedHeight, maxHeight);
                y = _resizeStartY + (int)Math.Round((_resizeStartHeight - height) * scale);
            }
            else
            {
                height = Math.Clamp(_resizeStartHeight + dy, MinExpandedHeight, MaxExpandedHeight);
            }
        }

        // 对齐辅助线：只吸附跟着手走的边（角上就是两条边，上下缘只有一条横边）
        var edges = AlignEdges.None;
        if (!_verticalOnly) edges |= _resizeFromLeft ? AlignEdges.Left : AlignEdges.Right;
        if (SupportsCustomHeight) edges |= _resizeFromTop ? AlignEdges.Top : AlignEdges.Bottom;

        if (edges != AlignEdges.None)
        {
            var rect = new AlignRectPx(x, y, Math.Max(1, width) * scale, Math.Max(1, height) * scale);
            var snapped = DesktopAlignGuide.ApplyResize(this, rect, edges);
            width = snapped.W / scale;
            height = snapped.H / scale;
            x = (int)Math.Round(snapped.X);
            y = (int)Math.Round(snapped.Y);
        }

        // 吸附量很小，仍按原上下限夹一次，避免在极限处越界
        if (!_verticalOnly)
        {
            double minW = Models.DesktopGroupModel.MinWidth;
            double maxW = Models.DesktopGroupModel.MaxWidth;
            if (_resizeFromLeft)
                maxW = Math.Max(minW, Math.Min(maxW, _resizeStartWidth + (_resizeStartX - vx) / scale));
            double clampedW = Math.Clamp(width, minW, maxW);
            if (Math.Abs(clampedW - width) > 0.01)
            {
                width = clampedW;
                if (_resizeFromLeft)
                    x = _resizeStartX + (int)Math.Round((_resizeStartWidth - width) * scale);
            }
        }

        if (SupportsCustomHeight)
        {
            double minH = MinExpandedHeight;
            double maxH = MaxExpandedHeight;
            if (_resizeFromTop)
                maxH = Math.Max(minH, Math.Min(maxH, _resizeStartHeight + (_resizeStartY - vy) / scale));
            double clampedH = Math.Clamp(height, minH, maxH);
            if (Math.Abs(clampedH - height) > 0.01)
            {
                height = clampedH;
                if (_resizeFromTop)
                    y = _resizeStartY + (int)Math.Round((_resizeStartHeight - height) * scale);
            }
        }

        if (Math.Abs(Width - width) >= 0.5) Width = width;
        if (x != Position.X) Position = new PixelPoint(x, Position.Y);

        if (!SupportsCustomHeight) return;

        if (Math.Abs(Height - height) >= 0.5) Height = height;
        if (y != Position.Y) Position = new PixelPoint(Position.X, y);
    }

    public void EndCornerResize()
    {
        if (!_resizing || !_cornerResize) return;
        _resizing = false;
        _cornerResize = false;
        _verticalOnly = false;
        DesktopAlignGuide.End();

        _vm.Width = Math.Round(Width);
        if (SupportsCustomHeight)
            _vm.Model.Height = Math.Round(Height);
        else if (_vm.IsCamera && _vm.Model.Height > 0)
            _vm.Model.Height = 0;   // 监控卡永远按 16:9 内容高，清掉以前存过的定高
        _frame.EndDragLite();
        ApplyChrome();
        SavePosition();
    }

    /// <summary>
    /// 右键菜单「恢复默认大小」：窗口宽度跟回模型里的默认档（<see cref="DesktopZoneVm.DefaultWidthDip"/>），
    /// 手拉过的定高一律交回内容自适应（模型里 Height 已被 DesktopHost 清成 0）。
    /// 收起状态只改宽度、不动高度 —— 这时窗口本来就只剩一条标题栏，
    /// 展开动画落定时会按 <see cref="ExpandTargetHeight"/> 重新量内容高度。
    /// </summary>
    public void ResetToDefaultSize()
    {
        if (Math.Abs(Width - _vm.Width) > 0.5) Width = _vm.Width;

        if (SupportsCustomHeight && !_vm.Collapsed)
        {
            if (DefaultExpandedHeight > 1)
            {
                // 有默认定高的分区（全屋灯光）：回到默认四行高，而不是交给内容定高
                SizeToContent = SizeToContent.Manual;
                Height = DefaultExpandedHeight;
            }
            else
            {
                // 与 FinishHeightAnimation 同一套：先交回 SizeToContent，Height 置 NaN 表示由内容量出
                SizeToContent = SizeToContent.Height;
                Height = double.NaN;
            }
        }

        // 尺寸真的变了才会有 OnSizeChanged → ScheduleChrome；这里再补一次，
        // 保证「刚好宽度没变、只把定高交回内容」这种情况圆角/磨砂也重对账一遍
        ApplyChrome();
        ScheduleChrome();
        DesktopLog.Write($"[desktop-zone] 恢复默认大小 id={_vm.Model.Id} w={_vm.Width:0} " +
                         $"customH={SupportsCustomHeight}");
    }

    private void SavePosition()
    {
        _vm.Model.X = Position.X;
        _vm.Model.Y = Position.Y;
        // 用户主动落点就是新的家：记下当下所在屏，之后那块屏临时不在才有借用与回落的依据
        var sig = CurrentScreenSignature();
        if (sig.Length > 0) _vm.Model.ScreenSig = sig;
        IsExiled = false;
        DesktopHost.PersistGroup(_vm);
    }

    /// <summary>已存在的分区被再次「加号」唤出时闪一下，提示它在哪。</summary>
    public void BringToFrontTemporarily() => Root.Flash();

    /// <summary>从菜单「重命名」触发：复用标题栏的内联编辑（与双击名称同一套逻辑）。</summary>
    public void BeginRename() => Root.BeginRename();

    /// <summary>
    /// 收起的第一步：立刻从屏上消失，但先不销毁（销毁由 DesktopHost 分批做）。
    /// 磨砂宿主是独立顶层窗，只 cloak 卡窗管不到它，所以先摘内容再 cloak。
    /// </summary>
    public void HideNow()
    {
        if (OperatingSystem.IsMacOS())
        {
            // Mac 没有 cloak：直接收窗，宿主是同一扇窗上的 effect view，跟着一起走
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
}
