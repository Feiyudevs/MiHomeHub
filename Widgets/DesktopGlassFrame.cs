// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using MiHomeHub.Services;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Widgets;

/// <summary>
/// 贴桌面卡片的统一窗体外观：20px 圆角 + 原生磨砂 + 投影（<see cref="GlassBackdropHost"/>）。
/// 原生玻璃不可用时（Win11 上挂不上）退回窗口级亚克力 + RGN 圆角；
/// Win10 没有 HostBackdropBrush，不走窗口级模糊也不设 RGN，圆角交给 Avalonia 自绘抗锯齿。
///
/// 数据卡与设备分区共用这一份，窗口本身只负责落位、拖动和 Z 序守卫，
/// 圆角半径 / 模糊参数 / 投影浓度 / 回退策略都不要再在各窗口里另写一套。
/// </summary>
internal sealed class DesktopGlassFrame : IDisposable
{
    /// <summary>原生玻璃路径的大圆角（DIP）。DWM 自身最多 8，这里靠合成层切出 20。</summary>
    internal const int RadiusDip = 20;

    /// <summary>毛玻璃开启时的模糊半径（DIP）：和设置面板那套一致。</summary>
    private const float GlassBlurDip = 32f;

    // 磨砂与卡窗等大，避免高 DPI 下采到卡外壁纸。只有下方的空心投影窗外扩。
    private const int HostMarginDip = 0;
    private const int ShadowMarginDip = 72; // 48 模糊 + 18 下移 + 6 余量
    private GlassBackdropHost? _shadow;
    private long _retryShadowAt;

    private readonly Window _window;
    private readonly Border _card;
    private readonly Func<nint> _handle;
    private readonly string _tag;
    private readonly Action? _ownerRestored;

    private GlassBackdropHost? _host;
    private bool _failed;
    private bool? _loggedGlass;
    private bool _closed;
    /// <summary>拖动 / 拉伸降载中：磨砂与投影已摘掉，宿主窗口留在原地不再跟随。</summary>
    private bool _dragLite;

    /// <summary>贴桌面后的低频自检：把「没有任何消息可听」时丢掉的磨砂补回来（见 <see cref="OnHealthTick"/>）。</summary>
    private DispatcherTimer? _healthTimer;
    private const int HealthTickMs = 2000;
    /// <summary>上一次自检时卡片是否被别的窗口整块盖住（用来抓「盖住→露出」的跳变）。</summary>
    private bool _wasCovered;

    /// <param name="window">卡片窗本身。</param>
    /// <param name="card">承载底色的 Border：圆角由这里统一写，保证和宿主裁切一致。</param>
    /// <param name="handle">当前窗口句柄（可能尚未创建，所以是委托）。</param>
    /// <param name="tag">日志前缀，例如 data-card / desktop-zone。</param>
    /// <param name="ownerRestored">窗口从最小化 / 显示桌面恢复后的回调（在 UI 线程）。</param>
    internal DesktopGlassFrame(Window window, Border card, Func<nint> handle, string tag,
        Action? ownerRestored = null)
    {
        _window = window;
        _card = card;
        _handle = handle;
        _tag = tag;
        _ownerRestored = ownerRestored;
        _window.ScalingChanged += OnCardScalingChanged;
    }

    private void OnCardScalingChanged(object? sender, EventArgs e)
    {
        // DPI 改变时外框像素数有可能保持不变，不能只等 WM_SIZE。
        if (_closed || _host is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _host is null || _dragLite) return;
            if (Sync()) RepinBehindOwner();
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// 原生玻璃是否真的可用：DLL 在、宿主也建起来了。
    /// 不可用时整卡退回「实心底色 + RGN 20px 圆角」（无投影），形状与玻璃档一致。
    /// </summary>
    internal bool UsesNativeGlass => !_failed && _host != null && GlassBackdropHost.Available;

    /// <summary>
    /// 上次对账时系统「透明效果」是不是关的。关着就不挂玻璃宿主 ——
    /// 那种状态下 HostBackdropBrush 采不到背景，合成层会糊出一块纯黑（用户看到的「黑卡片」）。
    /// </summary>
    private bool _effectsOff;

    /// <summary>
    /// 系统透明效果开关变化后对账：
    /// 关 → 摘掉玻璃宿主、卡片走实心底色；开 → 允许重新建宿主，磨砂按当前外观重打。
    /// 幂等：状态没变时什么也不做。
    /// </summary>
    private void SyncSystemEffects()
    {
        var on = DesktopEmbed.SystemEffectsEnabled;
        if (on == !_effectsOff) return;

        _effectsOff = !on;
        _loggedGlass = null;
        if (!on)
        {
            ReleaseHosts();
            // 系统关着期间不再尝试建宿主；恢复后由这里清掉再重建
            _failed = true;
            DesktopLog.Write($"[{_tag}] 系统透明效果关闭 → 摘掉玻璃宿主，改实心卡");
        }
        else
        {
            _failed = false;
            DesktopLog.Write($"[{_tag}] 系统透明效果开启 → 重新挂玻璃宿主");
        }
    }

    /// <summary>建一次玻璃宿主（失败会记住，不再重试）。必须在打圆角之前调用。</summary>
    internal bool EnsureHost()
    {
        if (_host != null) return true;
        // 系统关掉透明效果时建了也没用：采不到背景，只会画出一块黑
        if (_failed || !GlassBackdropHost.Available || !DesktopEmbed.SystemEffectsEnabled)
        {
            _failed = true;
            return false;
        }

        // Win10 没有 DWMWA_USE_HOSTBACKDROPBRUSH（Windows 11 Build 22000 起才有）：
        // 合成层采不到宿主背后的画面，只会画出一整块纯黑的「玻璃」——
        // 用户反馈的「Win10 上桌面卡片背景纯黑、怎么调浓度都是黑」就是这条路。
        // 这一代系统整卡退回窗口级 DWM 模糊（ACCENT），圆角仍由 RGN 按 20 收口，
        // 底色 / 浓度照旧走卡面自己的半透明画刷，拖动、缩放全程实时。
        if (!DesktopEmbed.HostBackdropSupported)
        {
            _failed = true;
            DesktopLog.Write($"[{_tag}] 无 HostBackdropBrush（Win11 22000+ 才有，当前 build={Environment.OSVersion.Version.Build}）→ 不用窗口级磨砂");
            return false;
        }

        try
        {
            _host = new GlassBackdropHost(HostMarginDip, GlassBlurDip, hookOwner: false, desktopLayer: false,
                cardWndProc: false)
            {
                // 卡片只借宿主的模糊与投影，不参与分区统一层的全局参数维护
                ApplyGlobalAppearance = false,
                // 磨砂宿主紧跟在自己卡片正下方（高于其它卡片）：卡片拖到别的组件上方时，
                // HostBackdrop 采到的才是下面那张卡，才能实时透出模糊；
                // 把宿主也沉到全部卡片之下会采不到被压住的组件，拖起来的卡变成半透明裸底。
                OwnerRestored = () => Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    Sync();
                    _ownerRestored?.Invoke();
                }),
            };
            _host.SetBlur(DesktopPalette.GlassOn(DesktopHost.Look) ? GlassBlurDip : 0f);
            // 等磨砂宿主拿到 HWND 后再创建投影。
            StartHealth();
            return true;
        }
        catch (Exception ex)
        {
            _host = null;
            _failed = true;
            DesktopLog.Write($"[{_tag}] 玻璃宿主创建失败，回退窗口级亚克力：{ex.Message}");
            return false;
        }
    }

    /// <summary>重打圆角 / 主题与材质：外观设置改动、尺寸变化、系统重合成后都会调用。</summary>
    internal void ApplyChrome()
    {
        if (_dragLite) return;   // 降载期间不动材质，松手后由 EndDragLite 统一补
        var h = _handle();
        if (h == nint.Zero) return;

        // 系统「透明效果」被关掉 / 重新打开后，宿主该摘的摘、该建的建（见 SyncSystemEffects）
        SyncSystemEffects();
        if (DesktopEmbed.SystemEffectsEnabled) EnsureHost();

        var look = DesktopHost.Look;
        _window.RequestedThemeVariant = DesktopPalette.IsLight(look) ? ThemeVariant.Light : ThemeVariant.Dark;
        // 底色 / 描边由 XAML 绑定到各窗口的 CardBrush / BorderBrush：
        // 外观一变 VM 立刻换画刷，卡面不用等这一次材质重打（那一步有去抖）。

        DesktopEmbed.EnsureNoActivate(h);
        DesktopEmbed.KillSystemFrame(h);
        DesktopEmbed.SuppressSystemShadow(h);

        if (UsesNativeGlass)
        {
            // 磨砂跟着「桌面组件外观」的毛玻璃开关：关掉时只留圆角与投影（blur=0），
            // 底色由 DesktopPalette 抬到近实心的一档来压住文字；重新打开会按 32 重建材质。
            // 系统关掉透明效果时 GlassOn 恒为 false —— 那时也只要圆角与投影，别让采不到背景的模糊上屏。
            _host!.SetBlur(DesktopPalette.GlassOn(look) ? GlassBlurDip : 0f);
            if (_loggedGlass != DesktopPalette.GlassOn(look))
            {
                _loggedGlass = DesktopPalette.GlassOn(look);
                DesktopLog.Write($"[{_tag}] chrome glass={DesktopPalette.GlassOn(look)} " +
                                 $"system={DesktopEmbed.SystemEffectsEnabled} " +
                                 $"density={DesktopPalette.CardDensity(look):0.###}");
            }

            _card.CornerRadius = new CornerRadius(RadiusDip);
            DesktopEmbed.ClearAcrylic(h);
            if (_shapeClipped) { DesktopEmbed.RoundCorners(h, 0); _shapeClipped = false; }
        }
        else if (!DesktopEmbed.AccentFallbackSupported)
        {
            // Win10：不走窗口级 ACCENT 模糊，也不设 RGN 区域。
            // ACCENT 模糊铺满整窗矩形不吃 RGN（四角会露方形模糊底），RGN 本身又是 1bit 硬裁带锯齿，
            // 为了 RGN 剥掉 NOREDIRECTIONBITMAP 还会让内容重绘时闪出一帧裸模糊。
            // 圆角交给 Avalonia 逐像素抗锯齿画，窗口保持透明合成层原样。
            _card.CornerRadius = new CornerRadius(RadiusDip);
            DesktopEmbed.ClearAcrylic(h);
            if (_shapeClipped) { DesktopEmbed.RoundCorners(h, 0); _shapeClipped = false; }
        }
        else
        {
            // Win11 上原生玻璃挂不上时的兜底：窗口级亚克力 + RGN 收圆角
            _card.CornerRadius = new CornerRadius(RadiusDip);
            // 先收 RGN 再上模糊：区域是窗口的最终形状，DWM 按它裁整扇窗（含背后那层模糊），
            // 四角才不会露出一块方的磨砂。反过来先上模糊再改区域，有些驱动会留一帧方角。
            DesktopEmbed.RoundCorners(h, RadiusDip);
            _shapeClipped = true;
            if (DesktopPalette.GlassOn(look))
            {
                DesktopEmbed.ApplyAcrylic(h, DesktopPalette.TintColor(look), DesktopPalette.TintOpacity(look));
                // 记一笔时间：紧接着的 Sync() 不必再补一次同样的属性
                _lastAcrylicAtMs = Environment.TickCount64;
            }
            else
                DesktopEmbed.ClearAcrylic(h);
        }

        Sync();
    }

    /// <summary>当前窗口是否设过 RGN 圆角区域（只在走 RGN 路径时 true，撤销时避免无谓的 SetWindowRgn）。</summary>
    private bool _shapeClipped;

    /// <summary>磨砂宿主窗口句柄（没有宿主时为零）；投影锚点要把底板也算进卡片带里。</summary>
    internal nint HostHandle => _host?.WindowHandle ?? nint.Zero;

    /// <summary>把卡片矩形同步给玻璃宿主：宿主自己会做几何去重，拖动里每帧调用也不会重采背景。</summary>
    internal bool Sync()
    {
        if (_closed || _dragLite) return false;
        if (_host is null)
        {
            // Win10：没有合成层，磨砂是卡窗自己那层 DWM 模糊。几何 / 显隐一变就补挂一次
            // （显示桌面、换屏、Explorer 重启之后 DWM 会把 accent 丢掉），节流在 ReapplyAcrylic 里。
            ReapplyAcrylic();
            return false;
        }

        var h = _handle();
        if (h == nint.Zero) return false;

        if (!DesktopNative.IsWindowVisible(h))
        {
            _shadow?.Hide();
            _host.Hide();
            return false;
        }
        if (DesktopNative.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0
            && cloaked != 0)
        {
            SuppressForHide();
            return false;
        }

        if (!DesktopNative.GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return false;
        var scale = CardScale(h);
        var ok = _host.Sync(h, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
            scale, RadiusDip, 0u);
        if (ok) SyncShadow(scale, seat: false);
        else _shadow?.Hide();
        return ok;
    }

    private double CardScale(nint h)
    {
        var dpi = DesktopNative.GetDpiForWindow(h);
        return dpi > 0 ? dpi / 96d : (_window.RenderScaling > 0 ? _window.RenderScaling : 1);
    }

    // 顺序固定为卡片 → 等大磨砂 → 空心投影。以磨砂 HWND 作锚点，两个宿主不会争抢同一层。
    private void SyncShadow(double scale, bool seat)
    {
        if (_host is null) return;
        // 「卡片阴影」关闭时桌面组件也一起走扁平：原生投影层整块摘掉，重新打开再补回来
        if (!AppSettingsStore.CardShadow)
        {
            if (_shadow is not null) ReleaseShadow();
            return;
        }
        if (Environment.TickCount64 < _retryShadowAt) return;
        var anchor = _host.WindowHandle;
        try
        {
            if (_shadow is null)
            {
                _shadow = new GlassBackdropHost(ShadowMarginDip, 0, hookOwner: false)
                {
                    ShadowOnly = true,
                    ApplyGlobalAppearance = false,
                    // 投影永远沉到全部卡片和磨砂底板之下：夹在两张卡之间会把下面那张卡压暗
                    SinkBelowCards = true,
                    ZAnchorSource = DesktopHost.DeepestCardLayerHandle,
                };
                _shadow.SetShadow(0.30f, 48f, 18f);
            }
            bool ok = seat
                ? _shadow.SeatBehind(anchor, scale, RadiusDip)
                : DesktopNative.GetWindowRect(anchor, out var r) &&
                  _shadow.Sync(anchor, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, scale, RadiusDip, 0u);
            if (ok) return;
            DesktopLog.Write($"[{_tag}] 投影层挂载失败，保留磨砂并稍后重试");
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[{_tag}] 投影层不可用，保留磨砂 {ex.Message}");
        }
        _retryShadowAt = Environment.TickCount64 + 5000;
        ReleaseShadow();
    }

    private void ReleaseShadow()
    {
        try { _shadow?.Dispose(); } catch { /* 已销毁的投影不阻断玻璃宿主释放 */ }
        _shadow = null;
    }

    private void ReleaseHosts()
    {
        StopHealth();
        ReleaseShadow();
        _retryShadowAt = 0;
        try { _host?.Dispose(); } catch { /* 关闭过程中宿主可能已销毁 */ }
        _host = null;
    }

    /// <summary>
    /// 拖动 / 拉伸期间只重裁一下窗口形状（圆角 RGN），不碰材质。
    /// <para>
    /// 降载期间 <see cref="ApplyChrome"/> 整块跳过（省掉逐帧的 DWM 重采），但 Win10 没有合成层，
    /// 圆角是靠窗口区域（<c>SetWindowRgn</c>）裁出来的，区域不会自己跟着窗口矩形变。拉伸时窗口已经
    /// 按新尺寸布局、内容跟着重排，屏上却还被按下那一刻的区域裁在原框里 —— 看着就是
    /// 「外框不跟手，只有里面的内容在缩放」。这里只补区域这一下（一次 CreateRoundRectRgn +
    /// SetWindowRgn，不碰亚克力、不触发 DWM 重采），降载该省的照旧。
    /// </para>
    /// </summary>
    internal void SyncShape()
    {
        // Win11 的圆角由 DWM 按窗口矩形实时裁，天然跟手；只有降载窗口的 RGN 路径缺这一下
        if (_closed || !_dragLite || UsesNativeGlass || !DesktopEmbed.AccentFallbackSupported) return;
        var h = _handle();
        if (h == nint.Zero) return;
        try
        {
            DesktopEmbed.RoundCorners(h, RadiusDip);
            _shapeClipped = true;
        } catch { /* 拖拽降载路径：丢一次圆角最多方一帧，不打断跟手 */ }
    }

    /// <summary>上一次补挂窗口级模糊的时间戳（节流用，见 <see cref="ReapplyAcrylic"/>）。</summary>
    private long _lastAcrylicAtMs;

    /// <summary>
    /// 重新挂一次窗口级 DWM 模糊（仅 Win10 / 回退路径）。原生玻璃宿主走自己的
    /// <see cref="GlassBackdropHost.ReassertHostBackdropBrush"/>，不经过这里。
    /// <para>
    /// 贴桌面 / 显示桌面还原 / 换分辨率 / Explorer 重启之后，DWM 会把窗口的 accent 丢掉，
    /// 卡面就只剩那层半透明底色（壁纸直接透上来、一点磨砂都没有）。这里补回，
    /// 并做 500ms 节流 —— 拖动时每帧写一次属性会打断 DWM 那条模糊链。
    /// </para>
    /// </summary>
    internal void ReapplyAcrylic(bool force = false)
    {
        if (_closed || _dragLite || UsesNativeGlass || !DesktopEmbed.AccentFallbackSupported) return;
        var now = Environment.TickCount64;
        if (!force && now - _lastAcrylicAtMs < 500) return;
        var h = _handle();
        if (h == nint.Zero) return;
        try
        {
            var look = DesktopHost.Look;
            _lastAcrylicAtMs = now;
            if (DesktopPalette.GlassOn(look))
                DesktopEmbed.ApplyAcrylic(h, DesktopPalette.TintColor(look), DesktopPalette.TintOpacity(look));
        }
        catch
        {
            // 补模糊失败最多是卡面少一层磨砂，绝不能把还原 / 布局流程搞崩
        }
    }

    /// <summary>卡窗还 cloak 着时先把宿主摆好、采好背景，再把内容压住，避免首帧闪动。</summary>
    internal bool SeatBehind()
    {
        if (_closed || _host is null) return false;
        var h = _handle();
        if (h == nint.Zero) return false;
        var scale = CardScale(h);
        var ok = _host.SeatBehind(h, scale, RadiusDip);
        if (ok) SyncShadow(scale, seat: true);
        else _shadow?.Hide();
        return ok;
    }

    /// <summary>解除 cloak 后把磨砂打开，和卡片内容同一拍上屏。</summary>
    internal void PrimeForShow()
    {
        if (_closed || _host is null) return;
        var h = _handle();
        if (h == nint.Zero) return;
        _host.PrimeForShow(h);
        _shadow?.PrimeForShow(_host.WindowHandle);
    }

    /// <summary>
    /// 收起时立刻把玻璃内容摘掉（磨砂 / 投影一起关）：宿主是独立顶层窗，
    /// 只 cloak 卡窗管不到它，它会自己留在桌面上亮一块空磨砂。
    /// 只写一次可见性，比销毁宿主便宜两个数量级 —— 收起的第一步就是这一下。
    /// </summary>
    internal void SuppressForHide()
    {
        if (_closed) return;
        _shadow?.SuppressContent();
        try { _host?.SuppressContent(); } catch { /* 宿主已销毁时没内容可关，收起流程继续 */ }
    }

    /// <summary>宿主翻到卡内容上面时重新钉回正下方。</summary>
    internal void RepinBehindOwner()
    {
        if (_closed) return;
        _host?.RepinBehindOwner();
        _shadow?.RepinBehindOwner();
    }

    /// <summary>窗口自己的 WndProc 收到 WM_WINDOWPOSCHANGING 时转发，拖动时宿主才能同帧跟随。</summary>
    internal void FollowOwnerMove(nint lParam)
    {
        if (_closed || _dragLite) return;
        try
        {
            _host?.FollowOwnerMove(lParam);
            _shadow?.FollowOwnerMove(lParam);
        }
        catch { /* 位置落定后 Sync 会再次校正 */ }
    }

    /// <summary>
    /// 开始拖动 / 拉伸：Win10 上把磨砂与投影先摘掉、宿主窗口原地不动，只让卡窗自己跟手走。
    ///
    /// 为什么必须这么做：宿主每跟手一帧就是一次 SetWindowPos —— DWM 会丢掉 HostBackdropBrush
    /// 的旧采样、重新采背景，并把整条「高斯模糊 + 两层投影」的效果图重跑一遍。Win10 的合成器
    /// 这一拍很贵，鼠标一动就掉帧；Win11 能吃下，所以只在 Win10 走这条路（见 <see cref="DesktopEmbed.DragLite"/>）。
    /// 宿主内容用「保持窗口可见、只摘内容」的通道摘掉：窗口不隐藏，采样不会丢，松手补一次即可，
    /// 不会出现「先亮一帧、再闪进模糊」。
    /// </summary>
    /// <returns>true = 进入降载；调用方松手时必须配一次 <see cref="EndDragLite"/>。</returns>
    internal bool BeginDragLite()
    {
        if (_dragLite) return true;
        if (!DesktopEmbed.DragLite || _closed) return false;
        var h = _handle();
        if (h == nint.Zero) return false;

        _dragLite = true;
        try
        {
            if (UsesNativeGlass) SuppressForHide();
            else DesktopEmbed.ClearAcrylic(h);
        }
        catch { }
        DesktopLog.Write($"[{_tag}] 拖动降载 on glass={UsesNativeGlass}");
        return true;
    }

    /// <summary>松手：把宿主摆到落点矩形、打开磨砂并补采一次背景（只在这一下付一次重采的代价）。</summary>
    internal void EndDragLite()
    {
        if (!_dragLite)
        {
            // Win11 不降载：拖动期间 WndProc 跳过了逐帧的 Sync / 重钉，松手这一拍必须补一次对账，
            // 否则宿主可能停在最后预判点，或者翻到卡片上面把内容盖成一块模糊底板。
            if (_closed) return;
            Sync();
            RepinBehindOwner();
            return;
        }
        _dragLite = false;

        var h = _handle();
        if (_closed || h == nint.Zero) return;

        try
        {
            if (UsesNativeGlass)
            {
                // 顺序：先按最终矩形摆放（这一次会重采），再打开内容，最后重申一次采样兜住
                // 「拖动期间窗口被别的程序盖过 → 采样冻结」的情况。
                Sync();
                _host!.EnsureContentVisible();
                _shadow?.EnsureContentVisible();
                _host.RefreshBackdropSampling("drag-end");
                RepinBehindOwner();
            }
            else
            {
                ApplyChrome();
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[{_tag}] 拖动降载恢复失败：{ex.Message}");
        }
        DesktopLog.Write($"[{_tag}] 拖动降载 off glass={UsesNativeGlass}");
    }

    /// <summary>原生合成层挂不上（驱动 / 旧系统 / DLL 导出失败）时，整卡退回 8px 窗口级亚克力。</summary>
    internal void FallbackToAcrylic(string reason)
    {
        if (_closed) return;
        var wasGlassy = _host != null;
        _failed = true;
        ReleaseHosts();
        if (wasGlassy) DesktopLog.Write($"[{_tag}] 原生玻璃不可用，回退窗口级亚克力 reason={reason}");
        ApplyChrome();
    }

    public void Dispose()
    {
        _closed = true;
        StopHealth();
        _window.ScalingChanged -= OnCardScalingChanged;
        ReleaseHosts();
    }

    // ================= 低频自检（毛玻璃自愈） =================

    /// <summary>
    /// 每 2s 对账一次磨砂宿主。贴桌面卡片收不到的消息/丢掉的采样都在这里兜住：
    /// <list type="bullet">
    /// <item>被系统 cloak 时摘掉内容、恢复后没人再发消息 → <see cref="SyncHostOnly"/> 会重新打开内容；</item>
    /// <item>宿主被 60s 回收真隐藏过 → Sync 重新显示并重采背景；</item>
    /// <item>材质首次建图偶发失败（没有磨砂、只剩半透明裸底）→ <see cref="GlassBackdropHost.EnsureMaterial"/> 补建；</item>
    /// <item>被别的窗口整块盖住后重新露出 → DWM 停了 host backdrop 采样，补采一次背景。</item>
    /// </list>
    /// 几何没变时 Sync 不写窗口位置，不会触发 DWM 重采。
    /// </summary>
    private void StartHealth()
    {
        if (_healthTimer != null) return;
        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HealthTickMs) };
        _healthTimer.Tick += OnHealthTick;
        _healthTimer.Start();
    }

    private void StopHealth()
    {
        if (_healthTimer == null) return;
        _healthTimer.Tick -= OnHealthTick;
        _healthTimer.Stop();
        _healthTimer = null;
    }

    private void OnHealthTick(object? sender, EventArgs e)
    {
        if (_closed || _dragLite || _host is null || !UsesNativeGlass) return;
        if (!DesktopEmbed.SystemEffectsEnabled) return;

        var h = _handle();
        if (h == nint.Zero) return;
        if (!SyncHostOnly()) return;

        _host.EnsureMaterial();

        // 投影宿主若被 60s 回收藏掉了，补派一次（正常情况下不碰投影窗口，避免每拍 SetWindowPos）
        if (_shadow is not null)
        {
            var sh = _shadow.WindowHandle;
            if (sh == nint.Zero || !DesktopNative.IsWindowVisible(sh))
                SyncShadow(CardScale(h), seat: false);
        }

        var covered = IsCoveredByOtherWindow(h);
        if (_wasCovered && !covered)
        {
            _host.RefreshBackdropSampling("uncovered");
            DesktopLog.Write($"[{_tag}] 被遮挡后重新露出，已重采玻璃背景");
        }
        _wasCovered = covered;
    }

    /// <summary>只对账磨砂宿主（不碰投影层）。可见性 / cloak 判断与 <see cref="Sync"/> 一致。</summary>
    private bool SyncHostOnly()
    {
        if (_closed || _dragLite || _host is null) return false;
        var h = _handle();
        if (h == nint.Zero) return false;
        if (!DesktopNative.IsWindowVisible(h)) return false;
        if (DesktopNative.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0
            && cloaked != 0) return false;
        if (!DesktopNative.GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return false;
        return _host.Sync(h, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
            CardScale(h), RadiusDip, 0u);
    }

    /// <summary>卡片是否被别的窗口整块盖住：取 5 个采样点，全部命中别的窗口才算（局部重叠不误判）。</summary>
    private static bool IsCoveredByOtherWindow(nint card)
    {
        if (!DesktopNative.GetWindowRect(card, out var r)) return false;
        var w = r.Right - r.Left;
        var ht = r.Bottom - r.Top;
        if (w <= 8 || ht <= 8) return false;
        ReadOnlySpan<(int X, int Y)> pts =
        [
            (r.Left + w / 2, r.Top + ht / 2),
            (r.Left + w / 4, r.Top + ht / 4),
            (r.Left + w * 3 / 4, r.Top + ht / 4),
            (r.Left + w / 4, r.Top + ht * 3 / 4),
            (r.Left + w * 3 / 4, r.Top + ht * 3 / 4),
        ];
        foreach (var (x, y) in pts)
        {
            var hit = DesktopNative.WindowFromPoint(new DesktopNative.POINT { X = x, Y = y });
            if (hit == nint.Zero) return false;
            var root = DesktopNative.GetAncestor(hit, DesktopNative.GA_ROOT);
            if ((root == nint.Zero ? hit : root) == card) return false;
        }
        return true;
    }

    /// <summary>窗口样式被系统重置后补重申一次 host backdrop 采样（不销毁合成树）。</summary>
    internal void ReassertSampling()
    {
        if (_closed || _host is null) return;
        try { _host.ReassertHostBackdropBrush(); } catch { /* 重申失败最多磨砂晚一拍 */ }
    }
}
