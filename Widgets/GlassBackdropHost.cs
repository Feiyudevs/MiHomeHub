using System;
using System.Runtime.InteropServices;
using MiHomeHub.Widgets;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Widgets;

/// <summary>
/// 设置面板的**真·实时**背景毛玻璃：一个独立的分层窗口 + 自持合成层（<c>Zonex.Glass.dll</c>）。
///
/// 为什么不能用系统那套：DWM 的窗口圆角写死 8 DIP（<c>DWMWA_WINDOW_CORNER_PREFERENCE</c> 只能选
/// DEFAULT / ROUND / ROUNDSMALL / DONOTROUND），而窗口级磨砂（ACCENT / <c>DWMWA_SYSTEMBACKDROP_TYPE</c>）
/// 铺满整块窗口矩形，**不吃 <c>SetWindowRgn</c>** —— 想要 &gt;8 的圆角就一定会在四角露出方形磨砂。
///
/// 解法（与 Pane 同一套）：自己拥有合成树。<c>HostBackdropBrush</c> 采样窗口背后的**实时**画面，
/// 高斯模糊后由 <c>CompositionGeometricClip</c> 切出任意半径，投影也用合成的 <c>DropShadow</c> 画。
/// 这个窗口比面板四周各外扩 <see cref="MarginDip"/>，多出来的地方放阴影，且点击穿透（LAYERED + TRANSPARENT）。
/// </summary>
internal sealed class GlassBackdropHost : IDisposable
{
    /// <summary>设置窗用的默认外扩 DIP（放投影）。</summary>
    internal const int MarginDip = 48;

    /// <summary>模糊半径（DIP）。太小看不出磨砂，太大整片糊成纯色。</summary>
    private const float BlurDip = 32f;

    private const string ClassName = "ZonexGlassBackdrop";
    private const int DWMWA_USE_HOSTBACKDROPBRUSH = 17;

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassAttach(nint hwnd, float radius, float blur, float margin, out nint handle);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassResize(nint handle, float width, float height);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassCommitSize(nint handle);

    /// <summary>0=正常 1=待重试 2=无裁剪降级（背景偏亮） 3=正常且裁剪走运行时属性 4=没有材质</summary>
    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassMaterialState(nint handle);

    /// <summary>材质缺失/待重试时按当前尺寸重建一次：S_FALSE=不用建，S_OK=已重建，负值=失败。</summary>
    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassEnsureMaterial(nint handle);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassLastMaterialError(nint handle);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassSetRadius(nint handle, float radius);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassSetTint(nint handle, uint tint, uint glow);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassSetShadow(nint handle, float opacity, float blurDip, float offsetYDip);

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassRefreshBackdrop(nint handle);

    /// <summary>内容可见性总开关：窗口保持可见，只摘掉磨砂 / 透传 / 投影。见 <see cref="SuppressContent"/>。</summary>
    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassSetContentVisible(nint handle, int visible);

    [DllImport("Zonex.Glass.dll")]
    private static extern void ZonexGlassDetach(nint handle);

    private static bool _availabilityChecked;
    private static bool _available;
    private static bool _classRegistered;
    private static readonly Win32.WndProcDelegate ClassProc = static (h, m, w, l) => Win32.DefWindowProcW(h, m, w, l);

    private nint _hwnd;
    internal nint WindowHandle => _hwnd;
    internal bool ShadowOnly { get; init; }

    [DllImport("Zonex.Glass.dll")]
    private static extern int ZonexGlassAttachShadow(nint hwnd, float radius, float margin, out nint handle);
    private nint _handle;
    private nint _owner;
    private int _radiusDip = -1;
    private float _lastWUnit = -1f;
    private float _lastHUnit = -1f;
    private uint _tint = 0xFFFFFFFF;
    private bool _shown;

    /// <summary>
    /// 「不显示内容、但保留窗口」状态（见 <see cref="SuppressContent"/>）。
    /// 窗口保持可见 → DWM 不会丢掉 HostBackdropBrush 的采样 → 恢复时第一帧就是磨砂，
    /// 而不是「先亮一帧、再闪进模糊」。
    /// </summary>
    private bool _contentSuppressed;
    // 「窗口首帧还没就位，内容先一直压着」：普通窗口显示前先挂好宿主采背景，
    // 这期间 Geometry 同步不能把内容误打开（那会单独亮出一块磨砂底），等 PrimeForShow 才放行。
    private bool _holdContent;

    /// <summary>显示期间先压住宿主内容，直到 <see cref="PrimeForShow"/> / <see cref="EnsureContentVisible"/> 放行。</summary>
    internal void HoldContentUntilPrime() => _holdContent = true;

    // 实例级参数（默认值 = 设置窗那套）。桌面分区用小余量 + 不模糊 + 不子类化 owner：
    // 分区窗自己已经装了一层 WndProc（Z 序拦截），再被这里套一层会让它的
    // EnsureWndProcInstalled 把「我们的过程」当成 original 重挂，形成过程链自环 → 死循环。
    private readonly int _marginDip;
    private float _blurDip;   // SetBlur 可改（毛玻璃开关切换时 Detach，下一次 Sync 重建材质）
    private readonly bool _hookOwner;
    /// <summary>true = 用桌面卡片专用 WndProc（<see cref="InstallUnifiedCardWndProc"/>）而不是弹窗宿主那套。
    /// 桌面组件无论接统一层还是独立宿主，都走这一套守卫（拦被动改序 / 拒最小化 / 风暴期落位 / 还原重采）。</summary>
    private readonly bool _cardProc;
    /// <summary>true = 宿主窗口也贴进桌面层（owner=Progman）。桌面分区必须这样：
    /// 普通顶层窗口没法排到「Progman 的 owned window」下方，会被系统重排到它上面去（实测）。</summary>
    private readonly bool _desktopLayer;

    // 方案④：桌面分区接入「统一全屏视觉层」后的转发状态。首次 Sync 才尝试接入，
    // 失败（DLL 缺导出 / 合成器建不起来）自动回退到「每分区一个宿主」的旧路径。
    private bool _unifiedTried;
    private bool _unified;
    private int _panelId = -1;

    // 投影参数（DIP / 0–1）。默认值 = 大影 48 模糊、18 下移、30% 浓度（原硬编码值）。
    private float _shadowOpacity = 0.30f;
    private float _shadowBlur = 48f;
    private float _shadowOffsetY = 18f;
    private bool _shadowDirty = true;

    // 跟随拖动用的 owner 子类化状态（见 TrackOwner）
    private Win32.WndProcDelegate? _ownerProc;
    private nint _ownerOldProc;
    private nint _hookedOwner;
    private Win32.WndProcDelegate? _hostProc;
    private nint _hostOldProc;
    private bool _repinning;
    private long _lastRepinLogMs;
    private int _marginPx = MarginDip;

    /// <summary>
    /// owner 的渲染缩放（200% 屏 = 2.0），随每次 Sync 更新。
    /// <para>
    /// 合成层的长度单位是**物理像素**：窗口按 DIP 摆、Avalonia 把卡片按缩放画大，
    /// 而原生收到的 radius / blur / margin 如果直接按 DIP 传，磨砂与圆角就停在
    /// 「小一圈」的尺寸上（125% 上正好是 1/1.25，并沿左上错开 60−48 px 的差值），
    /// 卡片外因此露出一块错位的板。所有 DIP 长度交出去之前都要乘这个缩放。
    /// </para>
    /// </summary>
    private double _scale = 1.0;

    /// <summary>上一次挂合成层时的缩放：换屏 / 改系统缩放要重挂，否则圆角与模糊停在旧像素值。</summary>
    private double _attachedScale = -1.0;

    /// <summary>DIP → 物理像素（原生合成层的长度单位）。</summary>
    private float Px(double dip) => (float)(dip * _scale);

    // Z 序守卫（2026-11-11）：所有「被动兜底」重挂先合并到一次 UI 线程 Post，
    // 连续 RepinFailureLimit 次落位未达成就熔断，绝不在 WndProc 里同步回写 Z 形成自激环。
    private bool _repinPending;
    private bool _repinCircuitOpen;
    private int _consecutiveRepinFailures;
    private (nint InsertAfter, int X, int Y, int W, int H) _lastZWrite;
    private bool _hasZWrite;
    private const int RepinFailureLimit = 3;

    /// <summary>宿主是否跟随 owner 进了系统置顶带（便签「置顶」）。决定 Z 落位锚点与自检判据。</summary>
    private bool _topmost;

    /// <summary>
    /// 桌面层宿主的落位锚点提供者：返回「Z 序最深的分区窗」。会话期会变（新建/关闭分区），
    /// 一存一份就可能把宿主插到某张卡上面，所以每次现问，由调用方做短缓存。
    /// </summary>
    internal Func<nint>? ZAnchorSource { get; set; }

    /// <summary>
    /// true = 投影窗专用：永远沉到全部卡片和磨砂底板之下（比 <see cref="_desktopLayer"/> 更彻底：
    /// 不要求锚点必须在 owner 之下，而是无条件插到 Z 序最深那张卡 / 底板的正下方）。
    /// 投影夹在两张卡之间会把下面那张卡的内容压暗，沉底后只垫在最底下。
    /// </summary>
    internal bool SinkBelowCards { get; set; }

    /// <summary>
    /// 统一层路径下是否由本宿主维护「全层共享」的圆角/模糊/投影参数。
    /// 桌面组件必须设 false：它只是后加入的一张卡片，外观继承分区当前设置即可；
    /// 否则组件与分区交替 Sync 会把全局参数来回覆盖（每次覆盖都会重设所有 panel 的裁剪与阴影）。
    /// </summary>
    internal bool ApplyGlobalAppearance { get; set; } = true;

    /// <summary>
    /// <paramref name="marginDip"/>：宿主窗口比面板外扩多少（放投影）。
    /// <paramref name="blurDip"/>：&lt;=0 表示**只画投影不画磨砂**（桌面分区卡片用）。
    /// <paramref name="hookOwner"/>：是否由本类子类化 owner 的 WndProc 跟随拖动。
    /// 调用方自己已经装了 WndProc 时必须传 false，改由它转发 <see cref="FollowOwnerMove"/>。
    /// </summary>
    internal GlassBackdropHost(int marginDip = MarginDip, float blurDip = BlurDip, bool hookOwner = true,
        bool desktopLayer = false, bool cardWndProc = false)
    {
        _marginDip = Math.Clamp(marginDip, 0, 160);
        _blurDip = blurDip;
        _hookOwner = hookOwner;
        _desktopLayer = desktopLayer;
        _cardProc = cardWndProc;
        _marginPx = _marginDip;
    }

    // 自画投影留白的窗口（UseShadowHost=false）：窗口四周那圈透明边不算玻璃，宿主只贴内侧卡片本体。
    private double _insetDip;

    /// <summary>设置向内收的透明留白（DIP）：拖动跟随、Z 重钉与 Sync 都按同一份内收矩形落位。</summary>
    internal void SetInsetDip(double insetDip) => _insetDip = Math.Clamp(insetDip, 0d, 160d);

    /// <summary>owner 窗口矩形 → 宿主窗口目标矩形：先向内扣掉透明留白，再按自身 margin 外扩。</summary>
    private (int X, int Y, int W, int H) HostRectFor(int x, int y, int w, int h)
    {
        var inset = (int)Math.Round(_insetDip * _scale);
        var margin = _marginPx;
        return (x + inset - margin, y + inset - margin,
            w - inset * 2 + margin * 2, h - inset * 2 + margin * 2);
    }

    /// <summary>
    /// owner 的尺寸/位置**真正生效之后**的回调，在原生 <c>WndProc</c> 里同步执行
    /// （<c>WM_SIZE</c> / <c>WM_WINDOWPOSCHANGED</c> 处理完之后）。
    /// 用来在系统处理完最大化/还原的同一条消息里补回 DWM chrome ——
    /// 拖到 Avalonia 的属性回调或定时器里都会晚一帧，那就是肉眼可见的「闪一下系统圆角/阴影」。
    /// </summary>
    internal Action? OwnerBoundsChanged;

    /// <summary>
    /// owner 从「最小化 / 被隐藏」恢复可见时回调（在原生 <c>WndProc</c> 里同步触发）。
    ///
    /// 为什么要这个：Win + D / 任务栏还原之后 DWM 会丢掉窗口的内容表面，
    /// 而 Avalonia 自己不知道要重绘，屏幕上就只剩底板的模糊背景。
    /// 靠 250ms 定时器轮询「刚才是不是被藏了」有时序漏洞（连按两次 Win+D 太快就采样不到），
    /// 这里在系统真正还原窗口的同一条消息里补一次通知，调用方负责转回 UI 线程做强制重绘。
    /// 回调方**不要**在原生路径上碰 Avalonia 属性 API，必须 <c>Dispatcher.UIThread.Post</c>。
    /// </summary>
    internal Action? OwnerRestored;

    /// <summary>上一轮 owner 是否处于最小化，用来把「最小化 → 还原」这一次变化挑出来。</summary>
    private bool _ownerIconic;

    private const uint WM_ACTIVATE = 0x0006;

    /// <summary>原生合成层是否可用（DLL 缺失/加载失败时退回旧窗口级 ACCENT 通道）。</summary>
    internal static bool Available
    {
        get
        {
            if (_availabilityChecked) return _available;
            _availabilityChecked = true;
            try
            {
                // 真调一次导出函数：单文件发布时原生库是运行时解压加载的，只有真解析才算数。
                // 传空 handle 必得 E_INVALIDARG，能拿到这个返回值就说明库和入口点都在。
                _available = ZonexGlassResize(nint.Zero, 1f, 1f) == unchecked((int)0x80070057);
            }
            catch (DllNotFoundException)
            {
                _available = false;
            }
            catch (EntryPointNotFoundException)
            {
                _available = false;
            }
            catch
            {
                _available = false;
            }
            return _available;
        }
    }

    /// <summary>
    /// 跟随面板同步位置/尺寸/圆角/染色，并在 <paramref name="owner"/> 正下方重排 Z 序。
    /// 矩形用物理像素，圆角、边距和投影按卡窗的 <paramref name="scale"/> 换算一次。
    /// </summary>
    internal bool Sync(nint owner, int x, int y, int width, int height, double scale, int radiusDip, uint tint)
    {
        // 方案④：桌面分区在第一次同步时注册到全局单例；注册失败就整体走旧路径
        if (_desktopLayer && DesktopGlassLayer.Enabled && !_unifiedTried)
        {
            _unifiedTried = true;
            var layer = DesktopGlassLayer.Instance;
            if (layer.TryCreate())
            {
                _panelId = layer.Register();
                _unified = _panelId >= 0;
            }
            if (!_unified)
                AppLog.Warn("fenceglass", "[GlassLayer] 分区注册失败，改用独立宿主窗口");
        }
        if (_unified) return SyncUnified(owner, x, y, width, height, radiusDip);

        if (owner == nint.Zero || width <= 0 || height <= 0) { Hide(); return false; }
        if (scale <= 0.1) scale = 1.0;
        // 从「收起」变回「显示」：DWM 在隐藏期间丢了 backdrop 采样，显示后必须重采一次，
        // 否则玻璃停在隐藏前的最后一帧（隐藏前可能正被别的窗口盖着 → 背景里是别人的画面）。
        var wasHidden = !_shown || (_hwnd != nint.Zero && !Win32.IsWindowVisible(_hwnd));

        // 桌面层宿主挂在当前真正的桌面宿主（Progman 或承载图标的 WorkerW）名下，
        // 不能写死 Progman：Win10 宿主切到 WorkerW 后，挂在空壳 Progman 下会把纯色底顶到壁纸上面
        var groupOwner = _desktopLayer
            ? DesktopEmbed.FindDesktopHost()
            : Win32.GetWindowLongPtrW(owner, Win32.GWL_HWNDPARENT);
        // 弹窗绝不能把宿主挂到桌面带（Progman / WorkerW）里：那样宿主会被系统按「桌面层」重排，
        // Win+D 还原时直接排到弹窗上面，屏幕只剩一块模糊背景。弹窗继承到的桌面壳 owner
        // 一律当「无 owner」处理（正常弹窗的 owner 是它的父弹窗，不会是桌面壳）。
        if (!_desktopLayer && DesktopEmbed.IsDesktopShellHandle(groupOwner))
            groupOwner = nint.Zero;
        // ⚠️ 不要退化成「owned by 弹窗」：owned 窗口被系统强制排在 owner **上方**，
        // 底板就会盖住弹窗内容（表现是「只剩一块模糊背景，内容没了」）。
        // 弹窗无 owner 时宿主保持独立顶层窗，靠 owner 的 WndProc + 看门狗同步显隐与 Z 序。
        EnsureWindow(groupOwner);
        if (_hwnd == nint.Zero) return false;
        // ⚠️ 每次同步都核对宿主和 owner 是否还在同一个 owned 组：owner 的 GWL_HWNDPARENT 可能在
        // 建宿主之后才定稿 —— Avalonia 为了任务栏按钮会先把主窗临时挂到一个隐藏 owner
        // （ShowInTaskbar=false），150ms 后才解绑回无主。宿主若正好在这段临时态里创建，就永久
        // 留在隐藏 owner 组里：主窗激活 / 系统重排 Z 序时两扇窗各在各组，宿主会翻到主窗上面
        // （只剩一块模糊）或采样被重排清掉（能看穿但不模糊）。不一致就重绑并立刻压回主窗下面。
        var ownerRebound = false;
        if (!_desktopLayer)
        {
            var hostOwner = Win32.GetWindowLongPtrW(_hwnd, Win32.GWL_HWNDPARENT);
            if (hostOwner != groupOwner) ownerRebound = RebindGroupOwner(groupOwner);
        }

        var margin = (int)Math.Round(_marginDip * scale);
        _marginPx = margin;

        // 原生长度都是物理像素（见 _scale）：缩放一变，圆角/模糊/边距的像素值全都变，
        // 只能重挂一次合成层，否则磨砂会停在旧缩放下「比卡片小一圈」的尺寸
        _scale = scale > 0.1 ? scale : 1.0;
        if (_handle != nint.Zero && _attachedScale > 0
            && Math.Abs(_attachedScale - _scale) > 0.01)
        {
            try { ZonexGlassDetach(_handle); } catch { }
            _handle = nint.Zero;
            _shadowDirty = true;
            _tint = 0xFFFFFFFF;
            _lastWUnit = -1f;
            _lastHUnit = -1f;
        }

        // 拖动/缩放时靠原生侧跟随（见 TrackOwner），不指望 Avalonia 的 Position 属性及时更新；
        // 已经自装 WndProc 的窗口（分区）由调用方转发 FollowOwnerMove
        if (_hookOwner) TrackOwner(owner);

        // ⭐ 几何去重：矩形没变就绝不再 SetWindowPos。
        // 每次 SetWindowPos 都会让 DWM 丢掉这个窗口的 HostBackdropBrush 采样并重新采一次；
        // 若重采正好落在别的窗口最大化/还原的过渡帧上，那一帧就被永久冻进分区背景——
        // 用户看到的就是「我最大化一个软件，根本没碰桌面，某个分区背景却糊成了它的画面」。
        // Sync 被位置事件/让位动画/落位补拍反复调用，以前每次都无条件 SetWindowPos，
        // 等于每分钟上百次强制重采，撞上过渡帧几乎是必然。
        var wantX = x - margin;
        var wantY = y - margin;
        var wantW = width + margin * 2;
        var wantH = height + margin * 2;
        bool geomSame = Win32.GetWindowRect(_hwnd, out var curRect)
            && curRect.Left == wantX && curRect.Top == wantY
            && curRect.Right - curRect.Left == wantW
            && curRect.Bottom - curRect.Top == wantH;
        // 几何没变但 Z 序被翻到 owner 上面（宿主盖住内容）也要重钉；桌面分区仍走自己的落位逻辑。
        var zFix = !_desktopLayer && Win32.GetWindow(owner, Win32.GW_HWNDNEXT) != _hwnd;

        if (wasHidden || !geomSame || ownerRebound || zFix)
        {
            // 弹窗宿主：owner 正下方，跟它一起进退。
            // 桌面分区宿主：全部卡片之下的锚点正下方（见 InsertAfterOf）——宿主背后只允许是壁纸。
            // NOOWNERZORDER：只改宿主自己的 Z，禁止系统联动抬/压整条 owner 组（Pane 实证）
            if (!Win32.SetWindowPos(_hwnd, InsertAfterOf(owner), wantX, wantY, wantW, wantH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW | Win32.SWP_NOOWNERZORDER))
                return false;
            // 几何或显隐变了，旧的落位目标已过期 → 守卫可以重新尝试
            ResetRepinGuard();
        }
        _shown = true;

        // 从「保留窗口、摘掉内容」的状态恢复：窗口一直可见，采样没丢，直接打开内容即可，
        // 千万不要在这里再 Reassert/重采（那正是「先亮一帧再闪进模糊」的来源）。
        // 落位（SeatBehind）这一拍不算恢复：那时卡还 cloak 着，内容必须保持关着（见 _seatSuppressOnAttach）。
        if (_contentSuppressed && !_seatSuppressOnAttach && !_holdContent)
        {
            _contentSuppressed = false;
            if (_handle != nint.Zero) try { ZonexGlassSetContentVisible(_handle, 1); } catch { }
        }
        else if (wasHidden && _handle != nint.Zero && !_contentSuppressed
                 && !_holdContent && !_seatSuppressOnAttach)
        {
            // 宿主被 Hide（60s 回收 / 隐藏）后再显示回来：原生内容开关可能还停在关的状态，补开一次
            try { ZonexGlassSetContentVisible(_handle, 1); } catch { }
        }

        // 卡片尺寸本身就是物理像素（GetWindowRect 来的），直接交给原生
        var wUnit = (float)width;
        var hUnit = (float)height;

        bool sizeChanged = Math.Abs(wUnit - _lastWUnit) > 0.5f || Math.Abs(hUnit - _lastHUnit) > 0.5f;

        if (_handle == nint.Zero)
        {
            var hr = ShadowOnly
                ? ZonexGlassAttachShadow(_hwnd, Px(radiusDip), margin, out _handle)
                : ZonexGlassAttach(_hwnd, Px(radiusDip), Px(_blurDip), margin, out _handle);
            if (hr < 0 || _handle == nint.Zero)
            {
                _handle = nint.Zero;
                // 静默失败太坑（症状是「阴影/毛玻璃整个没了」却查不到原因），必须留痕
                AppLog.Warn("embed", $"[GlassHost] 合成层挂载失败 hr=0x{hr:X8} blur={_blurDip} " +
                                    $"margin={_marginDip} scale={_scale:0.###}");
                return false;
            }
            _radiusDip = radiusDip;
            _attachedScale = _scale;
            // ⭐ 落位这一拍：合成层刚建好、内容默认是打开的，而后面还要建材质图（几十毫秒）。
            // 这段时间里宿主窗口已经上屏了，DWM 会把那块只有磨砂、没有卡片的底板真合成出去 ——
            // 一块接一块建窗时，用户看到的就是「连续闪几次模糊底」。所以一挂上就先关内容，
            // 等 PrimeForShow 和卡片首帧同一拍再打开（窗口保持可见，采样不丢）。
            if (_seatSuppressOnAttach || _holdContent)
            {
                try { ZonexGlassSetContentVisible(_handle, 0); } catch { /* 合成层刚建好，关内容失败最多闪一帧模糊底 */ }
                _contentSuppressed = true;
            }
            sizeChanged = true;
        }
        else if (radiusDip != _radiusDip)
        {
            if (ZonexGlassSetRadius(_handle, Px(radiusDip)) < 0) return false;
            _radiusDip = radiusDip;
        }
        // 原生层成功后才记尺寸，否则下一帧仍需重试。
        if (sizeChanged)
        {
            if (ZonexGlassResize(_handle, wUnit, hUnit) < 0) return false;
            _lastWUnit = wUnit;
            _lastHUnit = hUnit;
        }

        if (tint != _tint)
        {
            _tint = tint;
            ZonexGlassSetTint(_handle, tint, 0);
        }

        // 投影参数：第一次挂上、或用户改了滑条之后才写一次（SetShadow 里已做去重）
        if (_shadowDirty)
        {
            if (ZonexGlassSetShadow(_handle, _shadowOpacity,
                Px(_shadowBlur), Px(_shadowOffsetY)) < 0) return false;
            _shadowDirty = false;
        }

        _owner = owner;

        // 放在最后：此时合成层已按新尺寸/参数挂好，重采才是对最终矩形采的
        if (ShadowOnly) return true;
        if (wasHidden) RefreshBackdropSampling("resync");
        else if (ownerRebound || zFix) ReassertHostBackdropBrush();
        LogMaterialMode();
        return true;
    }

    /// <summary>
    /// 方案④路径：不建自己的 HWND、不做任何 SetWindowPos，只把矩形/外观参数交给统一层。
    /// 这样拖动、折叠、让位动画全程只改合成属性，DWM 不会重采 backdrop。
    /// </summary>
    private bool SyncUnified(nint owner, int x, int y, int width, int height, int radiusDip)
    {
        if (owner == nint.Zero || width <= 0 || height <= 0) { Hide(); return false; }
        var layer = DesktopGlassLayer.Instance;
        layer.ZAnchorSource ??= ZAnchorSource;
        // 统一层路径没有自己的 HWND，Sync() 前半段的 TrackOwner 走不到；
        // 这里补上，让 hookOwner:true 的窗口（桌面组件）拖动时由 FollowOwnerMove 只改合成属性。
        // 分区是 hookOwner:false，自带 WndProc 转发，不受影响。
        if (_hookOwner) TrackOwner(owner);
        // owner 传下去做可见性对账：卡片窗被系统最小化/cloak 时玻璃必须跟着收，
        // 否则就是用户看到的「只剩一块模糊空卡」
        var ok = layer.SyncPanel(_panelId, owner, x, y, width, height, radiusDip,
            _blurDip, _marginDip, _shadowOpacity, _shadowBlur, _shadowOffsetY,
            applyGlobal: ApplyGlobalAppearance);
        _owner = owner;
        _shown = ok;
        _shadowDirty = false;
        return ok;
    }

    /// <summary>
    /// 卡片窗从最小化 / Win+D 还原时由 FenceWindow 的 WndProc 转发进来。
    /// 统一层模式：还原层窗口 + 强制重采 + 强制 Z 落位（旧路径走 OwnerRestored 事件）。
    /// </summary>
    internal void OnCardWindowRestored()
    {
        if (_unified) { DesktopGlassLayer.Instance.NotifyOwnerRestored(_panelId); return; }
        NotifyOwnerRestored();
    }

    /// <summary>
    /// 设置投影参数：浓度 0–1、模糊半径（DIP，0–64）、纵向偏移（DIP，0–32）。
    /// 只改已有 <c>DropShadow</c> 的属性，不重建合成树，下一帧就生效。
    ///
    /// ⚠️ 投影画在宿主窗口四周外扩的 <see cref="MarginDip"/> 里：模糊 + 偏移超过这个余量时，
    /// 投影会在宿主窗口边缘被硬切。要到极大值只能同时加大 MarginDip（窗口会跟着变大）。
    /// </summary>
    internal void SetShadow(float opacity, float blurDip, float offsetYDip)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        blurDip = Math.Clamp(blurDip, 0f, 64f);
        offsetYDip = Math.Clamp(offsetYDip, 0f, 32f);
        if (Math.Abs(opacity - _shadowOpacity) < 0.005f
            && Math.Abs(blurDip - _shadowBlur) < 0.5f
            && Math.Abs(offsetYDip - _shadowOffsetY) < 0.5f)
            return;

        _shadowOpacity = opacity;
        _shadowBlur = blurDip;
        _shadowOffsetY = offsetYDip;
        _shadowDirty = true;

        if (_handle != nint.Zero)
        {
            _shadowDirty = false;
            try
            {
                ZonexGlassSetShadow(_handle, _shadowOpacity,
                    Px(_shadowBlur), Px(_shadowOffsetY));
            }
            catch { _shadowDirty = true; }
        }
    }

    /// <summary>
    /// 设置磨砂材质的模糊半径（DIP，0 = 不画磨砂只画投影）。
    /// 材质在 <c>Attach</c> 时按 blurDip 决定建不建：改值只能销毁合成层，
    /// 下一次 <see cref="Sync"/> 会按新值重新挂上（宿主窗口/Z 序/位置都不动）。
    /// </summary>
    internal void SetBlur(float blurDip)
    {
        blurDip = Math.Clamp(blurDip, 0f, 64f);
        if (Math.Abs(blurDip - _blurDip) < 0.5f) return;
        _blurDip = blurDip;
        if (_handle != nint.Zero)
        {
            ZonexGlassDetach(_handle);
            _handle = nint.Zero;
            // 新合成树的投影/染色是原生默认值：强制下一次 Sync 重写，别让缓存状态把参数弄丢
            _shadowDirty = true;
            _tint = 0xFFFFFFFF;
        }
    }

    /// <summary>
    /// 重新向 DWM 申请「宿主背景采样」，**不销毁合成树**。
    ///
    /// 窗口失活、<c>SC_MOVE</c>/<c>SC_SIZE</c> 系统模态循环结束、或 guard 修样式后跑了
    /// <c>FRAMECHANGED</c>，DWM 都会停掉宿主窗口的 host backdrop 采样：合成层还在，
    /// 但画刷采不到背景 → 毛玻璃整块消失（窗口「能看穿但不模糊」）。
    /// 这个属性只能写不能读，没生效时读回也看不出，只能重写一次逼 DWM 重新评估；
    /// 0→1 在同一调用里完成、DWM 不会在中途插帧，所以不闪。
    /// （不要「销毁重挂合成树」——那等于把整块玻璃拆掉重建，肉眼会看到一次黑闪。）
    /// </summary>
    internal void ReassertHostBackdropBrush()
    {
        if (_unified) { DesktopGlassLayer.Instance.Reassert(); return; }
        if (_hwnd == nint.Zero || _handle == nint.Zero) return;
        SetDwm(_hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, 0);
        SetDwm(_hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, 1);
    }

    /// <summary>
    /// 「不显示，但保留窗口与 backdrop 采样」：只关掉合成层的内容（磨砂 / 透传 / 投影），
    /// **不 SW_HIDE**。
    ///
    /// 为什么不能直接 Hide：窗口一隐藏，DWM 就丢掉这个窗口的 HostBackdropBrush 采样，
    /// 再显示要 1~2 帧才重新采到背景 —— 组件/分区在显隐联动里回来时就是「先亮、再闪出模糊」。
    /// 窗口留着、内容摘掉，用户看不到任何残留；恢复时打开内容即带磨砂。
    /// 宿主窗口本身是 LAYERED + TRANSPARENT，无内容时完全不可见，也不吃点击。
    /// </summary>
    /// <summary>
    /// 卡窗还 cloaked 时先把宿主摆好、采好背景，再把内容压住。
    ///
    /// 之后「解除 cloak + PrimeForShow」在同一拍里发生：磨砂和卡面一起上屏。
    /// 不这么做的话，第一次 Sync 要等到卡解除 cloak 之后才跑，DWM 那时才开始采背景，
    /// 顺序就成了「卡先亮一帧（没有磨砂）→ 下一帧才糊上」，也就是用户看到的闪一下。
    /// 内容先压住是为了避免反过来：卡还不可见时，宿主带着磨砂单独在桌面上亮一块。
    /// </summary>
    internal bool SeatBehind(nint owner, double scale, double radiusDip)
    {
        if (owner == nint.Zero) return false;
        try
        {
            if (_unified) return false;
            if (!Win32.GetWindowRect(owner, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return false;
            var inset = (int)Math.Round(_insetDip * (scale > 0.1 ? scale : 1.0));
            var cardX = r.Left + inset;
            var cardY = r.Top + inset;
            var cardW = r.Right - r.Left - inset * 2;
            var cardH = r.Bottom - r.Top - inset * 2;
            if (cardW <= 0 || cardH <= 0) return false;
            // 这一拍建合成层时就把内容关掉（见 Sync 里的 _seatSuppressOnAttach）：
            // 落位只负责「摆好 + 采好背景」，任何一帧都不该让磨砂单独上屏。
            _seatSuppressOnAttach = true;
            bool ok;
            try
            {
                ok = Sync(owner, cardX, cardY, cardW, cardH, scale,
                    (int)Math.Round(radiusDip), 0u);
            }
            finally
            {
                _seatSuppressOnAttach = false;
            }
            if (ok) SuppressContent();
            return ok;
        }
        catch { return false; }
    }

    /// <summary>
    /// 落位（SeatBehind）这一拍要把宿主内容关着：合成层一挂上默认是可见的，
    /// 而紧接着还要建材质图、重采背景（几十毫秒），这段时间宿主已经上屏 ——
    /// 一块接一块建窗时用户看到的就是「连续闪几次模糊底，卡片才出来」。
    /// </summary>
    private bool _seatSuppressOnAttach;

    /// <summary>
    /// 「显示桌面」预热：在卡片窗解除 cloak **之前**把磨砂打开。
    ///
    /// 独立宿主路径：只把内容开回来（窗口一直在屏上、采样没丢），绝不 SetWindowPos / 重采。
    /// 统一层路径：直接把 panel 打开（cloak 期间卡片 rect 仍可取）。
    /// 否则显示顺序就是「卡片先上屏（无磨砂）→ 下一次 Sync 才开磨砂」= 用户看到的一下闪。
    /// </summary>
    internal void PrimeForShow(nint owner)
    {
        if (owner == nint.Zero) return;
        try
        {
            if (_unified)
            {
                if (!Win32.GetWindowRect(owner, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return;
                DesktopGlassLayer.Instance.PrimePanelForShow(_panelId, owner,
                    r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                return;
            }
            if (_contentSuppressed)
            {
                _contentSuppressed = false;
                _holdContent = false;
            }
            // 无条件打开一次：宿主被 60s 回收真隐藏过时 _contentSuppressed 已被 Hide 清掉，
            // 但原生内容开关可能还是关的，只靠标记会一直停在「没有内容」。
            if (_handle != nint.Zero) try { ZonexGlassSetContentVisible(_handle, 1); } catch { }
        }
        catch { }
    }

    /// <summary>
    /// 无条件把内容打开（比 <see cref="PrimeForShow"/> 干脆：不看抑制标记、不需要 owner 句柄）。
    ///
    /// 拖动降载等「临时摘内容」的收尾走这里：中途万一撞上 60s 回收把宿主真隐藏过，
    /// 抑制标记已被清掉，PrimeForShow 就什么也不做，玻璃会一直停在「没有内容」的状态。
    /// 这里直接写一次原生开关，窗口可见时同一拍生效。
    /// </summary>
    internal void EnsureContentVisible()
    {
        if (_unified) return;
        _contentSuppressed = false;
        _holdContent = false;
        if (_handle == nint.Zero) return;
        try { ZonexGlassSetContentVisible(_handle, 1); } catch { }
    }

    internal void SuppressContent()
    {
        if (_unified) { DesktopGlassLayer.Instance.HidePanel(_panelId); _shown = false; return; }
        if (_hwnd == nint.Zero || _handle == nint.Zero || !_shown)
        {
            Hide();
            return;
        }
        if (_contentSuppressed) return;
        try { ZonexGlassSetContentVisible(_handle, 0); } catch { }
        _contentSuppressed = true;
        // 刻意不动 _shown：窗口确实还是可见的。下一次 Sync 不该再 SetWindowPos + SWP_SHOWWINDOW
        // （那会逼 DWM 重采，正好是要避免的那一帧）。
        ScheduleSuppressReclaim();
    }

    /// <summary>「保留窗口」太久（长时间隐藏桌面 / 全屏游戏）就真隐藏，别让空宿主一直占合成层。</summary>
    private const int SuppressReclaimMs = 60_000;

    private int _suppressGen;

    private void ScheduleSuppressReclaim()
    {
        var gen = ++_suppressGen;
        _ = System.Threading.Tasks.Task.Delay(SuppressReclaimMs).ContinueWith(_ =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (gen != _suppressGen || !_contentSuppressed || _hwnd == nint.Zero) return;
                AppLog.Info("fenceglass",
                    $"[GlassHost] 收起满 {SuppressReclaimMs / 1000}s → 真正隐藏（释放合成层，下次显示重采）");
                Hide();
            });
        });
    }

    internal void Hide()
    {
        if (_unified) { DesktopGlassLayer.Instance.HidePanel(_panelId); _shown = false; return; }
        if (_hwnd != nint.Zero) Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        // 隐藏时把原生内容开关恢复成开：之前若正被 SuppressContent 压着（60s 回收走到 Hide），
        // 托管侧 _contentSuppressed 会被清成 false，重新显示时不会再补开，内容就永远出不来。
        if (_handle != nint.Zero)
        {
            try { ZonexGlassSetContentVisible(_handle, 1); } catch { /* 宿主已释放，隐藏流程继续 */ }
        }
        _shown = false;
        _contentSuppressed = false;
        ResetRepinGuard();
    }

    /// <summary>
    /// 宿主跟随 owner 一起进 / 出**系统置顶带**（便签「置顶」用）。
    ///
    /// 为什么宿主必须跟着：宿主是独立顶层窗（owner 被有意归零，见 Sync 里 groupOwner 的注释）。
    /// 卡片进了置顶带、宿主还留在普通带，任何普通应用窗口都能插进两者之间 →
    /// 玻璃立刻被应用画面盖住（表现是「置顶的便签没磨砂 / 没投影了」）。
    ///
    /// 记住状态：<see cref="RepinBehindOwner"/> 之后要按 <c>_topmost</c> 重新选锚点，
    /// 否则一次普通落位（SetWindowPos(host, owner) 里 owner 是非置顶的）就会把宿主
    /// 从置顶带里踢出来。幂等：已达标时零写入（每次 SetWindowPos 都逼 DWM 重采 backdrop）。
    /// </summary>
    internal void SetTopmost(bool on)
    {
        if (_unified) return;
        _topmost = on;
        if (_hwnd == nint.Zero) return;

        var ex = Win32.GetWindowLongPtrW(_hwnd, Win32.GWL_EXSTYLE);
        bool flagged = ((nuint)ex & Win32.WS_EX_TOPMOST) != 0;

        if (!on)
        {
            if (!flagged) return;
            Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_EXSTYLE,
                (nint)((nuint)ex & ~(nuint)Win32.WS_EX_TOPMOST));
            Win32.SetWindowPos(_hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER);
            ResetRepinGuard();
            return;
        }

        if (flagged) return;
        Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_EXSTYLE,
            (nint)((nuint)ex | Win32.WS_EX_TOPMOST));
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER);
        ResetRepinGuard();
    }

    /// <summary>置顶态查询（便签取消置顶回滚时要判断宿主是否还在置顶带里）。</summary>
    internal bool IsTopmost => _topmost;

    /// <summary>
    /// 强制重新采样「宿主背后的实时画面」—— 被别的窗口完全盖住过之后必须调。
    ///
    /// 窗口被最大化程序/全屏游戏完全遮挡时，DWM 会停掉 host backdrop 的采样；重新露出来后
    /// 它**不保证**重新采，玻璃就冻结在「被盖住那一刻」的画面。症状是「某个分区背景莫名其妙
    /// 变亮/变花，像糊了别的窗口的内容」——而且只有个别分区（各窗口被降级的时机不同），
    /// 再拖一下窗口又好了，所以很难抓。
    ///
    /// 做法：重建材质 effect 图（= 换一张新的 <c>HostBackdropBrush</c>，逼 DWM 丢掉旧采样）+
    /// 重申 <c>DWMWA_USE_HOSTBACKDROPBRUSH</c>（这个属性只能写不能读，重写一次逼 DWM 重新评估）。
    /// 两者都不销毁合成树，同一帧合成，不会黑闪。
    /// </summary>
    internal void RefreshBackdropSampling(string reason)
    {
        // 统一层路径：这层窗口一直在屏上（双击显隐只关 panel），补采就是整层闪一下 →
        // 「双击显示先没磨砂、闪一下才磨砂」。只有层真被隐藏过才允许采（见 RefreshBackdropIfLayerHidden）。
        if (_unified) { DesktopGlassLayer.Instance.RefreshBackdropIfLayerHidden(reason); return; }
        if (_hwnd == nint.Zero || _handle == nint.Zero || !_shown) return;
        try
        {
            var hr = ZonexGlassRefreshBackdrop(_handle);
            ReassertHostBackdropBrush();
            var now = Environment.TickCount64;
            if (now - _lastRefreshLogMs > 1000)
            {
                _lastRefreshLogMs = now;
                AppLog.Info("fenceglass", $"[GlassHost] 重采背景 ({reason}) hr=0x{hr:X8}");
            }
        }
        catch
        {
            // 重采失败最多背景停一帧，绝不能把调用方的显示/恢复流程搞崩
        }
    }

    private long _lastRefreshLogMs;
    private bool _degradedLogged;
    private bool _modeLogged;

    /// <summary>
    /// 布局定稿：折叠/展开动画走完、尺寸不再变化之后调一次。
    ///
    /// 兜住两件事：
    /// ① C# 侧尺寸同步带 0.5 DIP 去抖，动画最后一帧的微小变化会被吃掉，材质的裁剪矩形可能停在
    ///    比卡片略大的值 → 采样区域变大 → 卡片外的亮壁纸被平均进背景。
    ///    表现就是「一键折叠后，某一条背景明显比邻居亮」，而且它自己不会恢复。
    /// ② 动画期间偶发一次 effect 图创建失败（原生侧留了脏标记），这里补一次重建。
    ///
    /// 只重建效果图、不换采样源，所以不会闪。
    /// </summary>
    /// <summary>
    /// 材质状态自查（每次只记一次）：『背景莫名比邻居亮』= 材质退化成无裁剪，采样域比卡片大一圈。
    /// 0 正常（裁剪靠重建图）/ 3 正常（裁剪走运行时属性，动画期零工厂创建）/ 1 待重试 / 2 无裁剪降级。
    /// </summary>
    private void LogMaterialMode()
    {
        if (_handle == nint.Zero || _modeLogged) return;
        _modeLogged = true;
        var state = ZonexGlassMaterialState(_handle);
        var err = (uint)ZonexGlassLastMaterialError(_handle);
        // 外扩为 0 时「没有裁剪」是正确的：采样域 = 窗口 = 卡片，本来就不需要裁。
        // 只有外扩 > 0（要画投影）才说明材质可能按更大的区域采样（背景偏亮）。
        if (_marginDip <= 0)
        {
            if (state == 4)
                AppLog.Warn("fenceglass", $"[GlassHost] 没有材质（毛玻璃未建出来）lastErr=0x{err:X8}");
            else if (state == 1)
                AppLog.Warn("fenceglass", $"[GlassHost] 材质重建待重试 lastErr=0x{err:X8}");
            else
                AppLog.Info("fenceglass", $"[GlassHost] 材质正常（窗口=卡片，采样域即卡片）state={state}");
            return;
        }
        var desc = state switch
        {
            0 => "正常/裁剪靠重建图",
            1 => "待重试（重建失败，沿用旧裁剪）",
            2 => "无裁剪（合成器不支持单节点以外的图，背景会偏亮）",
            3 => "正常/裁剪走运行时属性",
            _ => "未知",
        };
        var line = $"[GlassHost] 材质状态 {state} {desc} lastErr=0x{err:X8}";
        if (state == 2 || state == 1) AppLog.Warn("fenceglass", line);
        else AppLog.Info("fenceglass", line);
    }

    internal void CommitLayout()
    {
        // 统一层没有「尺寸定稿后重建材质」这一步：位置/尺寸是直接改 visual 属性的，
        // 不存在 Crop 矩形滞后一帧的问题，也不需要补拍。
        if (_unified) return;
        if (_hwnd == nint.Zero || _handle == nint.Zero || !_shown) return;
        try
        {
            ZonexGlassCommitSize(_handle);
            LogMaterialMode();
        }
        catch (Exception ex) { AppLog.Warn("fenceglass", $"[GlassHost] 布局定稿失败 {ex.Message}"); }
    }

    /// <summary>
    /// 材质缺失 / 待重试时按当前尺寸补建一次（原生返回 S_FALSE = 不用建，S_OK = 已补建）。
    /// <para>
    /// 为什么需要：宿主首次挂上时建材质图可能撞上 CreateEffectFactory 偶发失败，之后卡片尺寸
    /// 没再变过，Resize 就不会再被调到 —— 这块宿主永远没有模糊，卡片只剩半透明底色
    /// （能透出壁纸却不毛玻璃），而且只有个别卡中招。托管侧低频巡检时调用。
    /// </para>
    /// </summary>
    internal bool EnsureMaterial()
    {
        if (_unified || ShadowOnly || _handle == nint.Zero || _hwnd == nint.Zero) return false;
        if (!Win32.IsWindowVisible(_hwnd)) return false;
        try
        {
            var hr = ZonexGlassEnsureMaterial(_handle);
            if (hr == 1 /* S_FALSE：材质正常，不用重建 */) return false;
            if (hr >= 0)
            {
                _modeLogged = false;
                LogMaterialMode();
                AppLog.Warn("fenceglass",
                    $"[GlassHost] 材质缺失/待重试已补建 state={ZonexGlassMaterialState(_handle)}");
                ReassertHostBackdropBrush();
                return true;
            }
            var now = Environment.TickCount64;
            if (now - _lastMaterialRetryLogMs > 10_000)
            {
                _lastMaterialRetryLogMs = now;
                AppLog.Warn("fenceglass",
                    $"[GlassHost] 材质重建仍失败 hr=0x{hr:X8} err=0x{(uint)ZonexGlassLastMaterialError(_handle):X8}");
            }
        }
        catch { /* 补建失败下一次巡检再试 */ }
        return false;
    }

    private long _lastMaterialRetryLogMs;

    /// <summary>
    /// owner 重新可见（最小化还原 / Win+D 还原 / 从隐藏变可见）时把底板放回来：
    /// 重新压到 owner 下方并重申 host backdrop 采样。底板隐藏过再显示时，
    /// DWM 的合成状态和 Z 序都可能被系统重排过，只靠 <c>ShowWindow</c> 会留下
    /// 「底板在上面 / 采不到背景」的残局。
    /// </summary>
    private void RestoreWithOwner()
    {
        if (_hwnd == nint.Zero || _owner == nint.Zero) return;
        // 最小化/还原动画进行中 owner 还在 iconic 矩形（-32000）：这时候摆底板会把它扔到屏外，
        // 等真正还原后的 Position/Size 同步再摆。
        if (Win32.IsIconic(_owner)) return;
        if (!Win32.GetWindowRect(_owner, out var r) || r.Left <= -30000) return;
        // 注意：这里**不能**用 `if (_shown) return` 早退。Avalonia 的 Activated 常常先跑一遍
        // Sync 把 _shown 置回 true（那时系统还没重排完 Z 序），随后真正的最小化→还原通知到这里
        // 就被早退吃掉 —— 宿主留在系统重排后的位置（弹窗上面），永远回不来。
        // 重挂 + 重申采样都是幂等操作，每次还原都做一遍才可靠。
        _shown = true;
        _repinning = false;
        ResetRepinGuard();
        RequestRepin();
        ReassertHostBackdropBrush();
    }

    /// <summary>
    /// 把宿主重绑到新的 owner 组（传 <c>nint.Zero</c> = 变成独立顶层窗）。
    ///
    /// 弹窗的 owner 是在 <c>Show()</c> **之后**才被解绑的（<see cref="WindowFrontHelper.DetachOwner"/>），
    /// 而宿主窗口在 <c>Show()</c> 里（Opened → Sync）就建好了，必然继承了那个旧 owner。
    /// 旧 owner 一旦是本进程的桌面层窗口，宿主就被钉在桌面带里：Win + D 还原时系统按组重排 Z 序，
    /// 宿主被排到弹窗**上面** —— 用户看到的就是「只剩一块模糊背景，内容没了」。
    /// 弹窗解绑 owner 之后必须调一次这里。
    /// </summary>
    /// <returns>true = 真的改了 owner（调用方应补一次位置同步）。</returns>
    internal bool RebindGroupOwner(nint groupOwner)
    {
        if (_unified) return false;   // 统一层的 owner 由单例自己管
        if (_hwnd == nint.Zero) return false;
        var cur = Win32.GetWindowLongPtrW(_hwnd, Win32.GWL_HWNDPARENT);
        if (cur == groupOwner) return false;

        Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_HWNDPARENT, groupOwner);
        AppLog.Info("chrome", $"[GlassHost] 宿主 owner 重绑 0x{cur:X} → 0x{groupOwner:X}");
        // 换 owner 组之后系统会重排一次 Z：立刻压回弹窗正下方
        _repinning = false;
        ResetRepinGuard();
        RequestRepin();
        ReassertHostBackdropBrush();
        return true;
    }

    /// <summary>
    /// 让宿主窗口跟随 owner 的**每一次**窗口位置更新。
    ///
    /// 只靠 Avalonia 的 <c>Position</c> 属性是不够的：拖动标题栏走的是系统 modal move loop（<c>SC_MOVE</c>），
    /// 位移由 DefWindowProc 的内部循环驱动，Avalonia 要等消息回到 UI 线程才更新 <c>Position</c>，
    /// 我们再拿它做一次 <c>SetWindowPos</c> 又要跨一帧 —— 玻璃窗口明显落后，
    /// 表现就是「毛玻璃和窗体分离」。所以直接在 owner 的 WndProc 里截 <c>WM_WINDOWPOSCHANGING</c>：
    /// 那里拿到的是**即将生效**的矩形，先把宿主窗口挪过去，再放行主窗口自己的移动，
    /// 两者在同一条消息里完成 → 同一帧合成，不差帧。
    /// </summary>
    internal unsafe void TrackOwner(nint owner)
    {
        // 分区（hookOwner:false）自带 WndProc，统一层位置跟随由它转发 FollowOwnerMove。
        if (_unified && !_hookOwner) return;
        if (_hookedOwner == owner && _ownerOldProc != nint.Zero)
        {
            // ⭐⭐ Avalonia 合成会反复把 GWL_WNDPROC 换回自己的过程 —— 钩子名义上还在、
            // 实现已被换掉时这里以前直接 return，拦截从此**静默失效**：组件拖动时玻璃矩形
            // 不跟随（旧位置留下模糊残影）、被动改序无人拦（拖拽中 Z 序被写乱，落点点击
            // 交互被分区吃掉）。分区侧由 zGuard 的 EnsureWndProcInstalled 兜底，这里补同款自愈。
            var mine = Marshal.GetFunctionPointerForDelegate(_ownerProc!);
            var cur = Win32.GetWindowLongPtrW(owner, Win32.GWL_WNDPROC);
            if (cur == mine) return;
            if (cur != nint.Zero)
            {
                _ownerOldProc = cur;   // 当前的实现当作新的 original 重挂
                Win32.SetWindowLongPtrW(owner, Win32.GWL_WNDPROC, mine);
                AppLog.Info("fenceglass", $"[GlassHost] owner WndProc 被重置，已重挂 hwnd=0x{owner:X}");
                return;
            }
            UnhookOwner();   // 链断了：走下面的完整重挂
        }
        else
        {
            UnhookOwner();
        }
        if (owner == nint.Zero) return;

        // ⭐⭐⭐ 桌面组件（卡片 WndProc）走专用消息链。
        // 不能复用下面那套为**独立弹窗宿主**写的消息链：Hide / RestoreWithOwner /
        // ReassertHostBackdropBrush 会去动弹窗宿主的 HWND，语义不对。
        // 也不能像旧版那样 `if (_unified) return` 直接跳过 —— 那样组件拖动时玻璃矩形
        // 不跟随、Avalonia 每帧写 Position 附带的被动改序无人拦、Win+D 归位无人接。
        if (_unified || _cardProc)
        {
            InstallUnifiedCardWndProc(owner);
            return;
        }

        _ownerProc = (h, m, w, l) =>
        {
            try
            {
                // 系统非客户区一律不画：任务栏最小化→还原时 Avalonia 会把 CAPTION/BORDER 样式位
                // 算回来，系统就按样式画一圈边框叠在自绘圆角上（「双边框 / 双圆角 / 像叠了系统窗体」）。
                // 样式位由 UiSurfaceService.EnsureNoSystemChrome 清；这里再截住 NC 绘制做双保险。
                if (m == Win32.WM_NCPAINT) return 0;
                if (m == Win32.WM_NCACTIVATE) return 1;

                // 底板跟随 owner 的可见状态：最小化 / 被隐藏时一起收起来，
                // 否则窗口藏了、底板还画着 → 屏幕上只剩一块模糊背景（内容没了）。
                if (m == Win32.WM_SIZE)
                {
                    var sizeType = (int)((ulong)w & 0xFFFF);
                    if (sizeType == Win32.SIZE_MINIMIZED)
                    {
                        Hide();
                        _ownerIconic = true;
                    }
                    else
                    {
                        var wasIconic = _ownerIconic;
                        _ownerIconic = false;
                        RestoreWithOwner();
                        // 最小化 → 还原：内容表面已被 DWM 丢掉，通知调用方强制重绘一次
                        if (wasIconic) NotifyOwnerRestored();
                    }
                }
                else if (m == Win32.WM_SHOWWINDOW)
                {
                    if (w == 0) Hide();
                    else RestoreWithOwner();
                }

                // 全窗口 = 客户区。窗口带着 WS_THICKFRAME（SC_SIZE 缩放要用），任务栏最小化→还原时
                // 系统会重算 frame，把客户区内缩一圈（NC 没画出来、几何却缩了）——内容整体缩进，
                // 缝隙露出底下模糊带，看起来就是「叠了系统窗体 + 双边框」。这里直接回 0，
                // 让 frame 内缩永远要不回来；SC_SIZE 不受影响（拖边缩放走的是 SC_SIZE 消息循环）。
                if (m == Win32.WM_NCCALCSIZE && w != (nuint)nint.Zero)
                {
                    if (l != nint.Zero)
                    {
                        try
                        {
                            var p = Marshal.PtrToStructure<Win32.NCCALCSIZE_PARAMS>(l);
                            var win = p.rgrc0;
                            var cli = p.rgrc1;
                            var dw = win.Right - win.Left - (cli.Right - cli.Left);
                            var dh = win.Bottom - win.Top - (cli.Bottom - cli.Top);
                            // 系统提议的客户区比窗口小 → 有 frame 内缩（我们要拦的就是它）
                            if (dw > 0 || dh > 0)
                                AppLog.Info("chrome",
                                    $"NCCALCSIZE 提议内缩 dw={dw} dh={dh} win=({win.Left},{win.Top},{win.Right - win.Left},{win.Bottom - win.Top}) " +
                                    $"cli=({cli.Left},{cli.Top},{cli.Right - cli.Left},{cli.Bottom - cli.Top})");
                        }
                        catch { }
                    }

                    // ⚠️ 最小化时必须交回系统，不能回 0。
                    // 最小化时系统传的 rrgc1 是 (-32000,-32000,160,28)（最小化占位客户区），
                    // 回 0 等于把「最小化客户区」硬改成整窗尺寸 —— 系统记录的窗口状态与客户区几何
                    // 就此错位，还原（Win + D 连按第二次）时窗口内容表面拿不到正确的尺寸，
                    // Avalonia 也不认为布局发生了变化、不会重新提交内容 →
                    // 屏幕上看就只剩底板那层模糊，弹窗内容一片空白。
                    if (!Win32.IsIconic(h)) return 0;
                }

                if (m == Win32.WM_WINDOWPOSCHANGING && l != nint.Zero)
                {
                    // 统一层：只把新矩形推给合成层（不碰 HWND、不重采）
                    if (_unified) FollowOwnerMove(l);
                    else if (_hwnd != nint.Zero && _shown) FollowPendingMove(h, l);
                }
            }
            catch
            {
                // 跟随失败最多是位置不同步，绝不能把 owner 的消息处理搞崩
            }

            var result = _ownerOldProc != nint.Zero
                ? Win32.CallWindowProcW(_ownerOldProc, h, m, w, l)
                : Win32.DefWindowProcW(h, m, w, l);

            // 必须排在原过程之后：系统是在处理最大化/还原的过程中动 chrome 的，早于它就等于白写。
            // 这里与窗口真正生效处于同一条消息，合成时属性已是最终值 → 不闪。
            if (m == Win32.WM_SIZE || m == Win32.WM_WINDOWPOSCHANGED)
            {
                try { OwnerBoundsChanged?.Invoke(); }
                catch
                {
                    // 补 chrome 失败最多多一圈系统圆角，绝不能把 owner 的消息处理搞崩
                }

                try
                {
                    // 记录「窗口矩形 vs 客户区」的实际差值：差值 >0 就是 frame 把客户区内缩了
                    // （内容整体缩进、缝隙露出毛玻璃底板 → 用户看到的「双边框 + 叠了系统窗体」）。
                    if (Win32.GetWindowRect(h, out var wr) && Win32.GetClientRect(h, out var cr))
                    {
                        var tl = new Win32.POINT { X = cr.Left, Y = cr.Top };
                        var br = new Win32.POINT { X = cr.Right, Y = cr.Bottom };
                        Win32.ClientToScreen(h, ref tl);
                        Win32.ClientToScreen(h, ref br);
                        var insL = tl.X - wr.Left;
                        var insT = tl.Y - wr.Top;
                        var insR = wr.Right - br.X;
                        var insB = wr.Bottom - br.Y;
                        if (insL > 0 || insT > 0 || insR > 0 || insB > 0)
                            AppLog.Info("chrome",
                                $"{m:X} 客户区内缩 L={insL} T={insT} R={insR} B={insB} " +
                                $"win={wr.Right - wr.Left}x{wr.Bottom - wr.Top} client={br.X - tl.X}x{br.Y - tl.Y} " +
                                $"style=0x{Win32.GetWindowLongW(h, -16):X}");
                    }
                }
                catch { }
            }

            // 激活/失活：必须排在原过程之后。DWM 是在系统处理 WM_ACTIVATE（含 Avalonia 自己那层）
            // 的过程中/之后才停掉 host backdrop 采样，早于它就等于白写。
            // 这里只做 DWM 属性重写（不碰任何 Avalonia API，见下方 OwnerBoundsChanged 的警告）。
            if (m == WM_ACTIVATE)
            {
                try
                {
                    // 失活时系统会把 owner 置顶，宿主可能被插到它下面 → 先补重挂再重申采样
                    if (!IsBehindAllCards()) RequestRepin();
                    ReassertHostBackdropBrush();
                }
                catch
                {
                    // 重申失败最多是毛玻璃慢一拍接回来，绝不能把 owner 的消息处理搞崩
                }
            }

            return result;
        };

        // 先 Get 再 Set：Win32.SetWindowLongPtrW 在本项目的声明被 [MarshalAs(Bool)] 化成了 bool 返回，
        // 拿不到旧过程地址（与 FenceWindow / MainView 的用法一致）
        var oldProc = Win32.GetWindowLongPtrW(owner, Win32.GWL_WNDPROC);
        Win32.SetWindowLongPtrW(owner, Win32.GWL_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_ownerProc));
        _ownerOldProc = oldProc;
        _hookedOwner = oldProc != nint.Zero ? owner : nint.Zero;
    }

    /// <summary>
    /// 桌面卡片（桌面组件）专用 WndProc：把分区 FenceWindow 那套
    /// Z 序 / 显隐守卫按桌面卡片语义复刻一遍。统一层模式下全程不碰任何独立宿主 HWND；
    /// 独立宿主模式下额外守一条「玻璃宿主必须紧贴本窗正下方」。
    ///
    /// 为什么必须单独一条：分区自己装了 WndProc（hookOwner:false），组件没有；少了这层，
    /// 组件就不在玻璃层同一个守卫体系里 —— 系统一归位它，玻璃就被熄灭或采进脏缓存，
    /// 用户看到的就是「背景模糊老是丢、和分区不一致」。
    /// </summary>
    private void InstallUnifiedCardWndProc(nint owner)
    {
        const int MA_ACTIVATE = 1;
        const int MA_NOACTIVATE = 3;
        _ownerProc = (h, m, w, l) =>
        {
            try
            {
                // 系统 NC 一律不画：窗口级圆角/描边回来就会和合成层圆角叠成双圆角
                if (m == Win32.WM_NCPAINT) return nint.Zero;
                if (m == Win32.WM_NCACTIVATE) return (nint)1;

                // Win+D：拒绝最小化（组件是桌面的一部分，最小化会引发整条桌面带重排）
                if (m == Win32.WM_SYSCOMMAND
                    && (int)((long)w & Win32.SC_MASK) == Win32.SC_MINIMIZE)
                    return nint.Zero;

                // 平时点击绝不激活：激活会把整条 owner=Progman 的窗口组抬到普通应用之上。
                // 例外：正在输入文字（有 TextBox 拿着焦点）时放行 MA_ACTIVATE —— 那时用户就是要键盘，
                // 点击必须走正常激活，否则窗口停在「前台但非 active」，IME 候选窗会掉到屏幕右上角。
                if (m == Win32.WM_MOUSEACTIVATE)
                    return (nint)(DesktopEmbedService.IsTextEditing(h) ? MA_ACTIVATE : MA_NOACTIVATE);

                // 程序化激活兜底（仅统一层）：压回「玻璃层正上方」那一格，绝不 HWND_BOTTOM / 传层句柄
                if (m == Win32.WM_SETFOCUS && _unified)
                {
                    var anchor = DesktopGlassLayer.Instance.AboveLayerInsertAfter();
                    if (anchor != nint.Zero)
                    {
                        using (DesktopEmbedService.AllowZOrderChange())
                            Win32.SetWindowPos(h, anchor, 0, 0, 0, 0,
                                Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE
                                | Win32.SWP_NOOWNERZORDER);
                    }
                    return nint.Zero;
                }

                // 玻璃矩形同帧跟随 + 拦掉 Avalonia 写 Position 时附带的被动改序
                if (m == Win32.WM_WINDOWPOSCHANGING && l != nint.Zero)
                {
                    try { FollowOwnerMove(l); } catch { }
                    if (!DesktopEmbedService.ZOrderChangeAllowed)
                        DesktopEmbedService.SuppressZOrderChange(l);
                }

                if (m == Win32.WM_WINDOWPOSCHANGED)
                {
                    try
                    {
                        if (_unified)
                        {
                            var layer = DesktopGlassLayer.Instance;
                            // Win+D 风暴期：3s 巡检来不及，必须在 DWM 合成之前同步抬回
                            if (layer.ShellFloodRecent() && layer.IsCardBelowLayer(h))
                            {
                                var anchor = layer.AboveLayerInsertAfter();
                                if (anchor != nint.Zero)
                                    using (DesktopEmbedService.AllowZOrderChange())
                                        Win32.SetWindowPos(h, anchor, 0, 0, 0, 0,
                                            Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE
                                            | Win32.SWP_NOOWNERZORDER);
                            }
                            layer.RequestZWatch();
                        }
                        else if (_shown && !_repinning && _owner != nint.Zero)
                        {
                            // 独立宿主：玻璃必须始终紧贴本窗正下方，宿主被翻上来 = 玻璃盖住卡片本体。
                            // FollowOwnerMove 在 CHANGING 里已同帧挪过宿主，正常拖动这里判真、零写入。
                            if (!IsDirectlyBelowOwner)
                                RequestRepin();
                        }
                    }
                    catch { }
                }

                // 最小化 / 隐藏 → 还原：玻璃要重采 + 强制落位，组件再跑一次几何对账。
                // ⚠️ WM_SIZE(SIZE_RESTORED) 在普通尺寸变化时也会发，所以 Sync 对账只在
                // 「确有隐藏史」时做；NotifyOwnerRestored 内部另有 10s 隐藏史闸门 + 500ms 去重。
                if (m == Win32.WM_SIZE)
                {
                    var sizeType = (int)((ulong)w & 0xFFFF);
                    if (sizeType == Win32.SIZE_MINIMIZED) _ownerIconic = true;
                    else
                    {
                        var wasIconic = _ownerIconic;
                        _ownerIconic = false;
                        try { OnCardWindowRestored(); } catch { }
                        if (wasIconic) PostOwnerRestored();
                    }
                }
                else if (m == Win32.WM_SHOWWINDOW)
                {
                    if (w == 0) Hide();
                    else
                    {
                        try { OnCardWindowRestored(); } catch { }
                        PostOwnerRestored();
                    }
                }
            }
            catch
            {
                // 守卫失败最多是玻璃慢一拍，绝不能把 owner 的消息链搞崩
            }

            return _ownerOldProc != nint.Zero
                ? Win32.CallWindowProcW(_ownerOldProc, h, m, w, l)
                : Win32.DefWindowProcW(h, m, w, l);
        };

        var oldProc = Win32.GetWindowLongPtrW(owner, Win32.GWL_WNDPROC);
        Win32.SetWindowLongPtrW(owner, Win32.GWL_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_ownerProc));
        _ownerOldProc = oldProc;
        _hookedOwner = oldProc != nint.Zero ? owner : nint.Zero;
    }

    /// <summary>
    /// 周期性自愈入口：确认 owner 的卡片 WndProc 还挂在链上。
    /// Avalonia 合成会把 GWL_WNDPROC 换回自己的过程（分区 zGuard 同款问题），
    /// 组件没有 zGuard，靠自己的 tick 定时器低频调这里；被换掉时 TrackOwner 会重挂。
    /// </summary>
    internal void EnsureOwnerHook()
    {
        if (!_hookOwner || _owner == nint.Zero) return;
        TrackOwner(_owner);
    }

    /// <summary>还原通知回到 UI 线程：原生 WndProc 路径上不许碰 Avalonia 属性 API。</summary>
    private void PostOwnerRestored()
    {
        var cb = OwnerRestored;
        if (cb == null) return;
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try { cb(); } catch { }
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
        catch { }
    }

    /// <summary>
    /// 按 owner 的 <c>WM_WINDOWPOSCHANGING</c> 里的 WINDOWPOS 预先把宿主窗口挪到「即将生效」的位置。
    /// **公开给自装 WndProc 的窗口调用**（<c>hookOwner:false</c> 时本类不子类化 owner，由它转发）。
    /// </summary>
    internal unsafe void FollowOwnerMove(nint lParam)
    {
        if (_unified)
        {
            if (lParam == nint.Zero || _panelId < 0) return;
            var wp = (Win32.WINDOWPOS*)lParam;
            int x = wp->x, y = wp->y, cx = wp->cx, cy = wp->cy;
            if ((wp->flags & (Win32.SWP_NOMOVE | Win32.SWP_NOSIZE)) != 0)
            {
                if (!Win32.GetWindowRect(_owner, out var cur)) return;
                if ((wp->flags & Win32.SWP_NOMOVE) != 0) { x = cur.Left; y = cur.Top; }
                if ((wp->flags & Win32.SWP_NOSIZE) != 0) { cx = cur.Right - cur.Left; cy = cur.Bottom - cur.Top; }
            }
            if (cx > 0 && cy > 0) DesktopGlassLayer.Instance.MovePanel(_panelId, x, y, cx, cy);
            return;
        }
        if (_hwnd == nint.Zero || !_shown || lParam == nint.Zero) return;
        FollowPendingMove(_owner, lParam);
    }

    /// <summary>
    /// 重置 Z 序守卫熔断：几何 / 显隐 / owner 组变化后，目标落位可能重新可达，允许再试。
    /// 没有这一步，一次「达不成目标」就会让宿主永久停在错误位置。
    /// </summary>
    private void ResetRepinGuard()
    {
        _consecutiveRepinFailures = 0;
        _repinCircuitOpen = false;
        _hasZWrite = false;
    }

    /// <summary>
    /// 请求一次 Z 落位：**只置脏**，把写入合并到一次 UI 线程 Post。
    ///
    /// 绝不在 WndProc 里同步回写 Z：SetWindowPos 会立刻产生一条 WM_WINDOWPOSCHANGED，
    /// 判据一旦因任何原因恒为 false，就形成「写 Z → 收消息 → 判 false → 再写 Z」的自激环，
    /// UI 线程被打满就是「未响应」（2026-11-11 owner 链回归的实测成因）。
    /// Post 到下一轮消息循环打断这个同步环；_repinPending 把期间所有请求合并成一次。
    /// </summary>
    private void RequestRepin()
    {
        if (_unified) { DesktopGlassLayer.Instance.EnsureZOrder(); return; }
        if (_repinCircuitOpen || _repinPending) return;
        _repinPending = true;
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _repinPending = false;
                try { DrainRepin(); }
                catch (Exception ex) { AppLog.Warn("fenceglass", $"[GlassHost] Z 守卫落位异常 {ex.Message}"); }
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
        catch { _repinPending = false; }
    }

    /// <summary>UI 线程里唯一执行「守卫型」Z 重挂的地方：写完复核，连续未达成目标就熔断。</summary>
    private void DrainRepin()
    {
        if (_hwnd == nint.Zero || _owner == nint.Zero || !_shown || _repinCircuitOpen) return;
        if (IsBehindAllCards()) { ResetRepinGuard(); return; }

        RepinBehindOwner();

        if (IsBehindAllCards()) { ResetRepinGuard(); return; }
        if (++_consecutiveRepinFailures < RepinFailureLimit) return;

        _repinCircuitOpen = true;
        AppLog.Warn("fenceglass",
            $"[GlassHost] Z 序守卫熔断：连续 {RepinFailureLimit} 次落位未达成，停止自动重挂" +
            $"（owner=0x{_owner:X} desktop={_desktopLayer} anchor=0x{ZAnchor:X}）");
    }

    /// <summary>
    /// 把宿主窗口重新插回正确的 Z 位置并铺满（含 margin）：
    /// 弹窗宿主 = owner 正下方；桌面分区宿主 = 全部卡片之下（锚点正下方）。
    /// owner 的 Z 序被外部改过（分区每 50ms 一次的压底、拖拽抬升）之后必须调一次，
    /// 否则宿主会翻到面板上面 —— 那块投影就画到卡片自己身上了。
    /// </summary>
    /// <summary>
    /// owner 被别的窗口盖住后再点回来时调：系统只把 owner 提到最上，无 owner 链的宿主可能留在
    /// 对方下面，透明主窗叠在别人窗口上的那块就会透出别人的画面。这里重开一次熔断并强制重钉。
    /// </summary>
    internal void RepinAfterOwnerActivate()
    {
        ResetRepinGuard();
        RepinBehindOwner();
    }

    internal void RepinBehindOwner()
    {
        if (_unified) { DesktopGlassLayer.Instance.EnsureZOrder(); return; }
        if (_repinCircuitOpen) return;
        if (_hwnd == nint.Zero || _owner == nint.Zero || !_shown || _repinning) return;
        if (!Win32.GetWindowRect(_owner, out var r)) return;

        var want = HostRectFor(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        if (want.W <= 0 || want.H <= 0) return;
        // 几何去重：矩形一致且落位正确就绝不再 SetWindowPos。
        // 每次 SetWindowPos 都逼 DWM 丢掉 HostBackdropBrush 采样重采，动画/系统过渡帧上
        // 重采会把错误画面冻进背景；FollowOwnerMove 已同帧对齐，这里再挪一次纯属强制重采。
        var geomSame = Win32.GetWindowRect(_hwnd, out var cur)
            && cur.Left == want.X && cur.Top == want.Y
            && cur.Right == want.X + want.W && cur.Bottom == want.Y + want.H;
        if (geomSame && IsBehindAllCards()) return;

        var insertAfter = InsertAfterOf(_owner);
        int px = want.X, py = want.Y, pw = want.W, ph = want.H;
        var sig = (insertAfter, px, py, pw, ph);
        // 状态签名去重：同一落位目标刚写过却仍未达标，再写一次只会逼 DWM 重采并可能
        // 触发又一轮 WM_WINDOWPOSCHANGED；不重复写，交给 DrainRepin 累计熔断。
        if (_hasZWrite && sig == _lastZWrite && _consecutiveRepinFailures > 0) return;

        _repinning = true;
        try
        {
            _lastZWrite = sig;
            _hasZWrite = true;
            // NOOWNERZORDER：禁止系统因本次定位联动调整 owner 组的 Z 序
            Win32.SetWindowPos(_hwnd, insertAfter, px, py, pw, ph,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW | Win32.SWP_NOOWNERZORDER);
        }
        finally { _repinning = false; }
    }

    /// <summary>
    /// 落位自检：桌面层宿主必须插在锚点（Z 序最深的分区窗）**正下方**，
    /// 也就是所有分区卡都盖着它。合规时完全不动；不合规只排队一次异步落位
    /// —— 重复写 Z 会逼 DWM 重采 backdrop，同步写更可能自激。
    /// </summary>
    internal void EnsureBelowAllCards()
    {
        if (_unified) { DesktopGlassLayer.Instance.EnsureZOrder(); return; }
        if (!_desktopLayer || !_shown || _hwnd == nint.Zero) return;
        if (IsBehindAllCards()) return;
        RequestRepin();
    }

    /// <summary>
    /// 宿主窗自己的 WndProc：兜住「宿主被外部重排到 owner 上面」。
    ///
    /// 只靠 owner 的 <c>WM_WINDOWPOSCHANGED</c> 会漏：系统重排桌面带、Explorer 重启、
    /// 别的窗口插进两者之间时，owner 自己没变，收不到通知，宿主就留在上面把卡片内容整个糊掉
    /// —— 用户看到的是「只剩一张模糊背景的空卡」。
    /// ⚠️ 这里**只校验 + 置脏**，绝不 SetWindowPos：写 Z 会立刻再产生一条 WM_WINDOWPOSCHANGED，
    /// 判据恒 false 时 UI 线程会被打满（2026-11-11 实测）。落位统一由 RequestRepin → DrainRepin 执行。
    /// </summary>
    private nint HostWndProc(nint h, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32.WM_WINDOWPOSCHANGED && _shown && !_repinning && _owner != nint.Zero
            && !_repinPending && !_repinCircuitOpen && !IsBehindAllCards())
        {
            // 留痕：这是「只剩模糊背景的空卡」的确切成因，后续再出现时直接从日志定位
            var now = Environment.TickCount64;
            if (now - _lastRepinLogMs > 1000)
            {
                _lastRepinLogMs = now;
                AppLog.Warn("fenceglass",
                    $"宿主脱离落位（owner=0x{_owner:X} desktop={_desktopLayer}），已排队落位");
            }
            RequestRepin();
        }

        return _hostOldProc != nint.Zero
            ? Win32.CallWindowProcW(_hostOldProc, h, msg, wParam, lParam)
            : Win32.DefWindowProcW(h, msg, wParam, lParam);
    }

    /// <summary>按 WM_WINDOWPOSCHANGING 里的 WINDOWPOS 预先把宿主窗口挪到「即将生效」的位置。</summary>
    private unsafe void FollowPendingMove(nint owner, nint lParam)
    {
        var wp = (Win32.WINDOWPOS*)lParam;

        int x = wp->x, y = wp->y, cx = wp->cx, cy = wp->cy;
        if ((wp->flags & (Win32.SWP_NOMOVE | Win32.SWP_NOSIZE)) != 0)
        {
            if (!Win32.GetWindowRect(owner, out var cur)) return;
            if ((wp->flags & Win32.SWP_NOMOVE) != 0) { x = cur.Left; y = cur.Top; }
            if ((wp->flags & Win32.SWP_NOSIZE) != 0) { cx = cur.Right - cur.Left; cy = cur.Bottom - cur.Top; }
        }
        if (cx <= 0 || cy <= 0) return;

        // 只挪位置/尺寸，不动 Z 序：owner 关系由 Sync 里的 insertAfter 一次性排好，
        // 这里再插手会把拖动中的面板顶掉（也避免 owner 链重排）。
        var want = HostRectFor(x, y, cx, cy);
        if (want.W <= 0 || want.H <= 0) return;
        // 几何去重：矩形已一致就绝不 SetWindowPos（每次都逼 DWM 重采 HostBackdropBrush，
        // 过渡帧上重采会把错误画面冻进背景）。Avalonia 延迟落尺寸会重复发同矩形消息。
        if (Win32.GetWindowRect(_hwnd, out var curHost)
            && curHost.Left == want.X && curHost.Top == want.Y
            && curHost.Right - curHost.Left == want.W && curHost.Bottom - curHost.Top == want.H)
            return;
        Win32.SetWindowPos(_hwnd, nint.Zero,
            want.X, want.Y, want.W, want.H,
            Win32.SWP_NOZORDER | Win32.SWP_NOOWNERZORDER | Win32.SWP_NOACTIVATE);
    }

    /// <summary>调 <see cref="OwnerRestored"/>，异常一律吞掉 —— 绝不能让重绘失败把 owner 的消息循环搞崩。</summary>
    private void NotifyOwnerRestored()
    {
        try { OwnerRestored?.Invoke(); }
        catch { }
    }

    private void UnhookOwner()
    {
        if (_hookedOwner != nint.Zero && _ownerOldProc != nint.Zero)
        {
            try { Win32.SetWindowLongPtrW(_hookedOwner, Win32.GWL_WNDPROC, _ownerOldProc); }
            catch { }
        }

        _hookedOwner = nint.Zero;
        _ownerOldProc = nint.Zero;
        // 摘链之后再放引用：委托还在链上时被 GC 会直接崩进程
        _ownerProc = null;
    }

    private void EnsureWindow(nint groupOwner)
    {
        if (_hwnd != nint.Zero) return;

        var instance = Win32.GetModuleHandleW(null);
        if (!_classRegistered)
        {
            var wc = new Win32.WNDCLASSW
            {
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ClassProc),
                hInstance = instance,
                lpszClassName = ClassName
            };
            Win32.RegisterClassW(in wc);
            _classRegistered = true;
        }

        // LAYERED + TRANSPARENT：面板外的阴影区点击穿透；NOREDIRECTIONBITMAP：内容全由合成层画
        // groupOwner = 目标窗口自己的 owner（弹窗 → 它的宿主窗）。必须和弹窗同属一个 owned 组：
        // 否则宿主是个「无主顶层窗」，设置窗被激活/置顶时系统会把它排到宿主上面，
        // 玻璃直接被盖住 —— 表现就是「点弹窗外面，毛玻璃闪一下」。
        // 桌面分区传 Progman（桌面层）：只有同属 Progman 的 owned window 之间才能互相排序。
        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_NOREDIRECTIONBITMAP | Win32.WS_EX_NOACTIVATE
                | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TRANSPARENT,
            ClassName, string.Empty, Win32.WS_POPUP, 0, 0, 1, 1,
            groupOwner, nint.Zero, instance, nint.Zero);
        if (_hwnd == nint.Zero) return;

        // 只要「不插手」：不要 DWM 圆角、不要系统描边、不要过渡动画
        SetDwm(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, Win32.DWMWCP_DONOTROUND);
        SetDwm(_hwnd, Win32.DWMWA_BORDER_COLOR, Win32.DWMWA_COLOR_NONE);
        SetDwm(_hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, 1);
        // 关键：不开这个，HostBackdropBrush 采不到宿主背景（实测画面全黑）
        if (!ShadowOnly) SetDwm(_hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, 1);

        // 子类化宿主窗口：校验「宿主紧贴 owner 正下方」，见 HostWndProc
        _hostProc = HostWndProc;
        var hostOldProc = Win32.GetWindowLongPtrW(_hwnd, Win32.GWL_WNDPROC);
        Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_hostProc));
        _hostOldProc = hostOldProc != nint.Zero ? hostOldProc : nint.Zero;
    }

    /// <summary>
    /// Explorer 重启 / Win10 桌面宿主在 Progman 与 WorkerW 之间切换后：桌面层宿主要重新挂到当前宿主，
    /// 否则会掉出桌面带（跟着分区压在壁纸下面 / 翻到分区上面糊掉内容）。
    /// </summary>
    internal void ReattachDesktopOwner()
    {
        if (_unified) { DesktopGlassLayer.Instance.ReattachOwner(); return; }
        if (_hwnd == nint.Zero || !_desktopLayer) return;
        var host = DesktopEmbed.FindDesktopHost();
        if (host == nint.Zero) return;
        Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_HWNDPARENT, host);
    }

    private static void SetDwm(nint hwnd, int attribute, int value)
    {
        try { Win32.DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)); }
        catch { }
    }

    public void Dispose()
    {
        // 统一层：只注销自己的 panel，绝不销毁共用的全屏窗口
        if (_unified)
        {
            _repinCircuitOpen = true;
            UnhookOwner();
            DesktopGlassLayer.Instance.Unregister(_panelId);
            _unified = false;
            _panelId = -1;
            _shown = false;
            _owner = nint.Zero;
            OwnerBoundsChanged = null;
            OwnerRestored = null;
            return;
        }
        // 先掐断 Z 守卫：可能有已排队的 UI 线程 Post，别让它在窗口销毁后还去写 Z
        _repinCircuitOpen = true;
        // 先摘钩子：owner 还活着时必须把原 WndProc 装回去，否则我们被 GC 后它再收消息就是野指针
        UnhookOwner();

        if (_hwnd != nint.Zero && _hostOldProc != nint.Zero)
        {
            try { Win32.SetWindowLongPtrW(_hwnd, Win32.GWL_WNDPROC, _hostOldProc); } catch { }
            _hostOldProc = nint.Zero;
            _hostProc = null;
        }

        try
        {
            if (_handle != nint.Zero) ZonexGlassDetach(_handle);
        }
        catch { }
        _handle = nint.Zero;
        _owner = nint.Zero;
        if (_hwnd != nint.Zero)
        {
            try { Win32.DestroyWindow(_hwnd); } catch { }
            _hwnd = nint.Zero;
        }
        _shown = false;
    }

    internal bool IsShown => _shown;

    /// <summary>宿主此刻是否仍然紧贴 owner 正下方（被别的窗口插到中间时为 false）。</summary>
    internal bool IsDirectlyBelowOwner
        => _hwnd != nint.Zero && _owner != nint.Zero
           && Win32.GetWindow(_owner, Win32.GW_HWNDNEXT) == _hwnd;

    /// <summary>
    /// 宿主是否被排到了 owner **上面**。Win+D / shell 还原 Z 序之后会这样：
    /// 宿主盖住弹窗，用户看到的就是「只剩一块模糊背景，内容没了」。
    /// </summary>
    internal bool IsAboveOwner
    {
        get
        {
            if (_hwnd == nint.Zero || _owner == nint.Zero) return false;
            var w = Win32.GetWindow(_owner, Win32.GW_HWNDPREV); // owner 上面那一个
            for (var i = 0; i < 64 && w != nint.Zero; i++)
            {
                if (w == _hwnd) return true;
                w = Win32.GetWindow(w, Win32.GW_HWNDPREV);
            }
            return false;
        }
    }

    private nint ZAnchor => ZAnchorSource?.Invoke() ?? nint.Zero;

    /// <summary>
    /// 桌面层宿主落到「全部卡片之下」的锚点正下方；其余宿主落到 owner 正下方。
    ///
    /// 为什么不能只挂 owner 正下方：宿主采样域 = 自身窗口矩形，主机插在 owner 正下方时，
    /// Z 序就是「卡A 宿主A 卡B 宿主B …」交错排列 —— 宿主A 的**背后**正压着卡B。
    /// 折叠/展开动画里邻卡滑过本区矩形的那几帧被 HostBackdropBrush 采进背景，
    /// 动画结束后 DWM 不再重采，那块画面就永久冻在背景里（折叠后某条卡片上多出一条亮的模糊横带）。
    /// 把全部宿主压到所有卡片之下，背后就只剩壁纸，卡片内容永远进不了采样域。
    /// 锚点必须是**最深的在册分区窗**（不是 owner）：插在它正下方才是「所有卡片之下」。
    /// </summary>
    private nint InsertAfterOf(nint owner)
    {
        if (SinkBelowCards)
        {
            var bottom = ZAnchor;
            if (bottom == nint.Zero || bottom == _hwnd || bottom == owner || !Win32.IsWindow(bottom)) return owner;
            // 锚点是「卡片与磨砂底板里 Z 序最深的一扇」：插到它正下方 = 沉到整条卡片带最底
            return IsBelow(bottom, owner) ? bottom : owner;
        }
        if (!_desktopLayer) return owner;
        var anchor = ZAnchor;
        if (anchor == nint.Zero || anchor == owner || anchor == _hwnd || !Win32.IsWindow(anchor)) return owner;
        // 锚点自己必须在 owner 之下：否则插到它下面反而把宿主抬到 owner 上面
        return IsBelow(anchor, owner) ? anchor : owner;
    }

    /// <summary>
    /// 宿主此刻是否落在正确的 Z 位置：
    /// 桌面层 = 全部卡片之下（锚点正上方走不到锚点就算违规）；其余 = owner 正下方。
    /// 每次 SetWindowPos 之前都先问这里，命中就绝不重复写 Z（重写会逼 DWM 重采 backdrop）。
    /// </summary>
    private bool IsBehindAllCards()
    {
        if (_hwnd == nint.Zero || _owner == nint.Zero) return false;
        if (SinkBelowCards)
        {
            var bottom = ZAnchor;
            return bottom != nint.Zero && bottom != _hwnd && IsAbove(bottom, _hwnd);
        }
        if (!_desktopLayer) return Win32.GetWindow(_owner, Win32.GW_HWNDNEXT) == _hwnd;
        var anchor = ZAnchor;
        if (anchor == nint.Zero || anchor == _hwnd) return IsBelow(_hwnd, _owner);
        return IsAbove(anchor, _hwnd);
    }

    /// <summary>沿 GW_HWNDNEXT（Z 向下）从 <paramref name="reference"/> 能否走到 <paramref name="target"/>。</summary>
    private static bool IsBelow(nint target, nint reference)
    {
        if (target == nint.Zero || reference == nint.Zero) return false;
        var cur = Win32.GetWindow(reference, Win32.GW_HWNDNEXT);
        for (int i = 0; cur != nint.Zero && i < 2048; i++)
        {
            if (cur == target) return true;
            cur = Win32.GetWindow(cur, Win32.GW_HWNDNEXT);
        }
        return false;
    }

    /// <summary>沿 GW_HWNDPREV（Z 向上）从 <paramref name="reference"/> 能否走到 <paramref name="target"/>。</summary>
    private static bool IsAbove(nint target, nint reference)
    {
        if (target == nint.Zero || reference == nint.Zero) return false;
        var cur = Win32.GetWindow(reference, Win32.GW_HWNDPREV);
        for (int i = 0; cur != nint.Zero && i < 2048; i++)
        {
            if (cur == target) return true;
            cur = Win32.GetWindow(cur, Win32.GW_HWNDPREV);
        }
        return false;
    }

    /// <summary>
    /// 诊断用：宿主窗口此刻的可见 / 披风 / Z 序状态。
    /// 「玻璃闪一下」的两种可能都能在这里区分：被盖住（nextIsHost=false）/ 被披风（cloaked≠0）/ 没画（vis=false）。
    /// </summary>
    internal string DebugState()
    {
        if (_unified) return DesktopGlassLayer.Instance.DebugState();
        if (_hwnd == nint.Zero) return "host=0";
        var vis = Win32.IsWindowVisible(_hwnd);
        var cloaked = Win32.DwmGetWindowAttribute(_hwnd, Win32.DWMWA_CLOAKED, out var c, sizeof(int)) == 0 ? c : -1;
        var next = _owner != nint.Zero ? Win32.GetWindow(_owner, Win32.GW_HWNDNEXT) : nint.Zero;
        var hostOwner = Win32.GetWindowLongPtrW(_hwnd, Win32.GWL_HWNDPARENT);
        var ownerParent = _owner != nint.Zero ? Win32.GetWindowLongPtrW(_owner, Win32.GWL_HWNDPARENT) : nint.Zero;
        return $"vis={vis} cloaked={cloaked} nextIsHost={next == _hwnd} hostOwner=0x{hostOwner:X} ownerParent=0x{ownerParent:X}";
    }
}

