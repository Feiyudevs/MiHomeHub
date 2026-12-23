// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiHomeHub.Services.Windows;
using MiHomeHub.Views;

namespace MiHomeHub.Services;

/// <summary>toast 表达的结果类型：决定图标、状态徽标与进度条的配色。</summary>
public enum HotkeyToastKind
{
    /// <summary>设备 / 自动化被打开。</summary>
    On,
    /// <summary>设备 / 自动化被关闭。</summary>
    Off,
    /// <summary>场景已执行、多步全部完成。</summary>
    Done,
    /// <summary>只完成了一部分（有离线 / 目标不可用 / 失败）。</summary>
    Warn,
    /// <summary>压根没执行（未登录、没有控制卡片、全部失败）。</summary>
    Failed,
    /// <summary>新告警事件（摄像头云端提醒），用琥珀色区别于执行结果。</summary>
    Alert
}

/// <summary>toast 左侧图标：快捷键用闪电，定时任务用时钟，摄像头事件用相机，离线设备用网络，传感器告警用铃铛。</summary>
public enum HotkeyToastGlyph
{
    Bolt,
    Clock,
    Camera,
    Device,
    Sensor
}

/// <summary>
/// 桌面 toast 的堆叠队列：每条提示一扇无边框小窗，贴设置里选的屏幕角落排，最多同时
/// <see cref="AppSettingsStore.ToastStackLimit"/> 条（默认 5，设置里可改 1～10）。
/// 新提示从角落滑入，旧提示平滑让位；某条到时 / 被点掉时先淡出下沉，
/// 后面的卡片再顺势补位。每条各自倒计时、各自点 × 关闭，互不顶替；会自动消失的卡也带 ×，
/// 到点前随时能提前收掉，叠到两条以上时卡上还会多一颗「全部关闭」，一下清空整叠。
/// <para>
/// 落点和告警视频小窗共用同一份设置（屏幕 / 角落 / 边距）：两者只差内容，位置完全一致。
/// </para>
/// </summary>
public static class HotkeyToast
{
    /// <summary>进度条刷新间隔。</summary>
    private const int TickMs = 40;

    /// <summary>两张卡片本体之间的缝（DIP）。</summary>
    private const double CardGapDip = 10;

    /// <summary>卡片在窗口里的上下留白，与 XAML 的 Margin="14,14,14,18" 对应；堆叠按它扣掉透明边。</summary>
    private const double CardTopInsetDip = 14;
    private const double CardBottomInsetDip = 18;

    /// <summary>卡片在窗口里的左右留白（XAML 同一处 Margin 的左右两值）。</summary>
    private const double CardInsetXDip = 14;

    /// <summary>堆叠顺序：第 0 条贴着所选角落（最新），往后依次排开。</summary>
    private static readonly List<Entry> Stack = new();

    /// <summary>当前第一张卡片的窗口原点 X（物理像素）：滑动帧里所有卡片同一条左右缘。</summary>
    private static int _anchorX;

    private static DispatcherTimer? _slideTimer;

    /// <summary>一条提示的全部状态：自己的窗口、计时与目标落点。</summary>
    private sealed class Entry
    {
        public HotkeyToastWindow Window = null!;
        public CancellationTokenSource Cts { get; } = new();
        /// <summary>窗口顶边的目标位置（物理像素）。</summary>
        public double TargetY;
        /// <summary>窗口顶边的当前位置（物理像素），滑动动画每帧逼近目标。</summary>
        public double Y;
        /// <summary>窗口客户区高度（DIP）：落点是物理像素，排布时要乘屏幕缩放。</summary>
        public double HeightDip;
        public double WidthDip;
        public bool Persistent;
        /// <summary>自动消失的停留时长（毫秒），常驻时为 0。</summary>
        public int HoldMs;
        /// <summary>鼠标正停在卡上：倒计时和进度条一起冻住，移开接着走。</summary>
        public bool Hovered;
        public bool Closing;
    }

    /// <summary>
    /// 显示一条执行结果；任意线程可调，内部会切到 UI 线程。
    /// <paramref name="onClick"/> 非空时卡片可点：点一下收起提示并执行回调（如打开对应摄像头画面）。
    /// </summary>
    /// <paramref name="dismissSecondsOverride"/> 非空时覆盖全局消失方式（摄像头告警有自己的独立设置）：
    /// 0 = 常驻到点 ×，&gt;0 = 几秒后自动消失。</paramref>
    /// <paramref name="thumbnail"/> 可选缩略图（摄像头告警的事件截图）。</paramref>
    /// <paramref name="bypassFullscreenPause"/> 摄像头告警照常投递，全屏拦不拦由告警自己的「全屏时不提醒」判断，不套普通的「全屏游戏时不提示」。</paramref>
    public static void Show(string head, string body, HotkeyToastKind kind = HotkeyToastKind.Done,
        HotkeyToastGlyph glyph = HotkeyToastGlyph.Bolt, Action? onClick = null, int? dismissSecondsOverride = null,
        Bitmap? thumbnail = null, bool bypassFullscreenPause = false, bool developerOnly = false)
    {
        if (developerOnly && !DeveloperFeatures.Visible) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Show(head, body, kind, glyph, onClick, dismissSecondsOverride, thumbnail, bypassFullscreenPause, developerOnly));
            return;
        }

        // 告警类消息同时留一份到消息中心：提示卡自动消失 / 被关掉后，仍能在标题栏铃铛和托盘列表里回看与跳转
        if (kind == HotkeyToastKind.Alert)
            AlertInbox.Add(head, body, glyph, onClick, developerOnly);

        // 前台在游戏 / 全屏视频里就先不打扰：普通消息提示按设置跳过，摄像头告警不套这一条
        if (!bypassFullscreenPause && AppSettingsStore.ToastPauseFullscreen
            && PlatformInfo.IsWindows && ForegroundFullScreen.IsActive())
        {
            DesktopLog.Write($"全屏中，提示先不弹：{head}");
            return;
        }

        _ = ShowAsync(head, body, kind, glyph, onClick, dismissSecondsOverride, thumbnail);
    }

    private static async Task ShowAsync(string head, string body, HotkeyToastKind kind,
        HotkeyToastGlyph glyph, Action? onClick, int? dismissSecondsOverride, Bitmap? thumbnail)
    {
        try
        {
            var seconds = Math.Max(0, dismissSecondsOverride ?? AppSettingsStore.EffectiveToastDismissSeconds);
            var entry = new Entry
            {
                Window = new HotkeyToastWindow(),
                Persistent = seconds == 0,
                HoldMs = seconds * 1000
            };

            entry.Window.SetContent(head, body, kind, glyph, onClick, () => _ = CloseAsync(entry),
                CloseAll, entry.Persistent, thumbnail);
            entry.Window.DragEnded += () => OnCardMoved(entry);
            // 鼠标停在卡上就冻住倒计时（系统通知也是这个手感）：怕它跑掉时按住不放，移开自动接着走
            entry.Window.HoverChanged += hovering => entry.Hovered = hovering;
            entry.Window.ResetMotion();
            entry.Window.Opacity = 0;
            Stack.Insert(0, entry);

            // 超出上限先把最旧的一条收掉：它自己带动画退场，不挡新卡
            TrimOverflow();
            RefreshStackChrome();

            entry.Window.SizeChanged += (_, _) => OnWindowResized(entry);
            entry.Window.Show();
            entry.Window.Topmost = true;

            // SizeToContent 的真实高度是平台在 Show 之后异步回填的（WM_SIZE 才落到 ClientSize），
            // 只等一帧经常还是中间值：等客户区追平内容实测高度、并且这一帧不再变化，才算落定。
            // 这段等待全程 opacity=0，肉眼看不到；之后的淡入就不会再被高度修正顶一下
            var (settledHeight, settledWidth) = await SettleSizeAsync(entry.Window);
            if (entry.Closing) return;
            entry.HeightDip = settledHeight;
            entry.WidthDip = settledWidth;
            Layout(animate: true, snap: entry);

            // 从角落上浮淡入
            await FadeAsync(entry, 0, 1, 10, 0, steps: 8, stepMs: 20);
            if (entry.Closing) return;

            if (!entry.Persistent) _ = CountdownAsync(entry);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"提示 toast 显示失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 等 SizeToContent 真正落到客户区上：客户区高度追平内容实测高度、且连续两帧不再变化才算数
    /// （最多等约 200ms）。采样期间窗口是透明的，多等两帧也看不见；淡入开始后就不会再被高度修正顶一下。
    /// </summary>
    private static async Task<(double Height, double Width)> SettleSizeAsync(HotkeyToastWindow window)
    {
        double contentHeight = 0;
        double clientHeight = 0;
        var stable = 0;

        for (var i = 0; i < 12; i++)
        {
            window.UpdateLayout();

            var expected = MeasureContentHeight(window);
            var client = window.ClientSize.Height;
            if (expected > 1) contentHeight = expected;

            if (client > 1 && Math.Abs(client - clientHeight) < 0.6) stable++;
            else stable = 0;
            if (client > 1) clientHeight = client;

            // 客户区已经追平内容高度、这一帧也不再变：就是最终尺寸
            if (contentHeight > 1 && clientHeight > 1 && clientHeight >= contentHeight - 0.6 && stable >= 1)
                break;

            await Task.Delay(16);
        }

        // 定落点用客户区高度：卡片会被排进整块客户区，底边按它贴角才准
        var height = clientHeight > 1 && (contentHeight <= 1 || clientHeight >= contentHeight - 0.6)
            ? clientHeight
            : contentHeight > 1 ? contentHeight : MeasureHeight(window);
        var width = window.ClientSize.Width > 1 ? window.ClientSize.Width : window.Width;
        return (height, width);
    }

    /// <summary>
    /// 卡片内容按窗口宽度量出来的高度（含卡片 14 / 18 的外边距）：
    /// 它才是 SizeToContent 最终会落到的客户区高度，比等平台回填 ClientSize 更早、也更稳。
    /// </summary>
    private static double MeasureContentHeight(HotkeyToastWindow window)
    {
        if (window.Content is not Layoutable content) return 0;

        var width = window.Width > 1 ? window.Width : 356;
        content.Measure(new Size(width, double.PositiveInfinity));

        var height = content.DesiredSize.Height;
        return double.IsFinite(height) && height > 1 ? height : 0;
    }

    /// <summary>
    /// 卡片显示之后再量到尺寸变化（换行数、字体回退等）：按新高度重排，底边保持贴底，
    /// 通过滑动动画补位而不是瞬移，避免看起来「跳一下」。
    /// </summary>
    private static void OnWindowResized(Entry entry)
    {
        // 淡入前的尺寸抖动由 ShowAsync 自己量准，这里只接可见之后的修正
        if (entry.Closing || entry.Window.Opacity < 0.05) return;

        var height = MeasureHeight(entry.Window);
        var width = MeasureWidth(entry.Window);
        if (Math.Abs(height - entry.HeightDip) < 0.5 && Math.Abs(width - entry.WidthDip) < 0.5) return;

        entry.HeightDip = height;
        entry.WidthDip = width;
        Layout(animate: true);
    }

    /// <summary>
    /// 停留倒计时：进度条同步收回，走完就主动退场。
    /// 鼠标停在卡上的那些帧不往前累计（进度条也原地冻住），移开再接着走完剩下的时间。
    /// </summary>
    private static async Task CountdownAsync(Entry entry)
    {
        try
        {
            var holdMs = Math.Max(TickMs, entry.HoldMs);
            var elapsed = 0;
            while (elapsed < holdMs)
            {
                await Task.Delay(TickMs, entry.Cts.Token);
                // 冻住时只是不累加，循环照旧转 —— 移开鼠标下一帧就能续上，不用重开计时器
                if (entry.Hovered) continue;
                elapsed += TickMs;
                entry.Window.SetProgress(1 - elapsed / (double)holdMs);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await CloseAsync(entry);
    }

    /// <summary>
    /// 收掉一条提示：停掉自己的计时，透明度收到 0 并轻微下沉，关窗后让上面的卡片落下来补位。
    /// 点卡片、点 ×、到点、被上限挤掉都走这里。
    /// </summary>
    private static async Task CloseAsync(Entry entry)
    {
        if (entry.Closing) return;
        entry.Closing = true;
        entry.Cts.Cancel();

        var window = entry.Window;
        try
        {
            var startOpacity = window.Opacity;
            for (var i = 1; i <= 5; i++)
            {
                if (!window.IsVisible) break;
                var t = i / 5.0;
                window.Opacity = startOpacity * (1 - t);
                window.SetLift(8 * t);
                await Task.Delay(24);
            }
            window.Close();
        }
        catch (Exception ex)
        {
            // 窗口已经没了（用户拖走 / 系统回收）不影响队列，记一行就走
            DesktopLog.Write($"提示 toast 收起失败：{ex.Message}");
        }

        Stack.Remove(entry);
        RefreshStackChrome();
        Layout(animate: true);
    }

/// <summary>
    /// 卡片被拖到新位置：把这条的落点记成整张队列的锚点（和视频告警小窗共用同一份位置）。
    /// 底角按底边存、顶角按顶边存，下次卡片高度不一样时贴边那侧不动；其余卡片以第一条为基准重新叠过去。
    /// </summary>
    private static void OnCardMoved(Entry entry)
    {
        if (entry.Closing) return;

        // 拖到任务栏上的先挪回工作区上方，再记落点：否则下次弹出还会压在任务栏上
        PopupPlacement.EnsureOffTaskbar(entry.Window);

        var scale = entry.Window.RenderScaling > 0 ? entry.Window.RenderScaling : 1;
        var heightPx = (int)Math.Ceiling(Math.Max(1, entry.HeightDip) * scale);
        var bottomCorner = AppSettingsStore.CameraAlertCorner is 2 or 3;
        var referenceY = bottomCorner ? entry.Window.Position.Y + heightPx : entry.Window.Position.Y;
        AppSettingsStore.SetCameraAlertPosition(entry.Window.Position.X, referenceY);
        // 窗口已经落在用户松手的地方：把这一条的动画起点同步成新位置，
        // 否则重排时 Step 会拿拖动前的旧 Y 往新落点滑，卡片会先跳回去再滑回来。
        entry.Y = entry.Window.Position.Y;
        Layout(animate: true);
    }

    /// <summary>
    /// 一键清空：屏幕上开着的提示一起退场，不用一条条点 ×。
    /// 卡片上的「全部关闭」、手动关闭模式下嫌挡屏时都用这一条路，各自带走自己的淡出动画。
    /// </summary>
    public static void CloseAll()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(CloseAll);
            return;
        }

        // 先拷一份再逐条收：CloseAsync 会从 Stack 里摘自己，直接遍历会踩到集合修改
        foreach (var entry in Stack.ToArray())
            _ = CloseAsync(entry);
    }

    /// <summary>按当前叠了几张刷新卡面：两条以上才摆「全部关闭」，剩最后一条时收回去。</summary>
    private static void RefreshStackChrome()
    {
        var count = Stack.Count;
        foreach (var entry in Stack)
            entry.Window.SetStackCount(count);
    }

    /// <summary>按上限收掉多出来的旧提示：从最上面（最老）开始，各自带退场动画。</summary>
    private static void TrimOverflow()
    {
        var limit = Math.Clamp(AppSettingsStore.ToastStackLimit, 1, 10);
        for (var i = Stack.Count - 1; i >= limit; i--)
            _ = CloseAsync(Stack[i]);
    }

    /// <summary>设置里把上限调小后立刻生效：多出来的旧提示当场收掉，不用等下一条。</summary>
    public static void ApplyStackLimit()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyStackLimit);
            return;
        }

        TrimOverflow();
        Layout(animate: true);
    }

    /// <summary>
    /// 设置里改了提示落点（屏幕 / 角落 / 边距）：屏幕上已经开着的提示当场重排过去。
    /// 视频小窗那边由 <see cref="CameraPlayerHost.ApplyAlertPlacement"/> 一起跟上，两者落点始终一致。
    /// </summary>
    public static void ApplyPlacement()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyPlacement);
            return;
        }

        Layout(animate: true);
    }

    /// <summary>
    /// 重排每张卡的目标位置：第 0 条贴所选角落，往后按上一张卡片本体让开一条缝依次排。
    /// 底角（左下 / 右下）从下往上叠，顶角（左上 / 右上）从上往下叠。
    /// <paramref name="animate"/> = false 时直接落位（首帧用）；<paramref name="snap"/> 指定的那条直接落位，其余用滑动动画。
    /// </summary>
    private static void Layout(bool animate, Entry? snap = null)
    {
        if (Stack.Count == 0)
        {
            StopSlide();
            return;
        }

        var first = Stack[0].Window;

        var (wa, scale) = PopupPlacement.CornerWorkArea(first, AppSettingsStore.CameraAlertScreen);

        var w0 = Stack[0].WidthDip > 1 ? Stack[0].WidthDip : 356;
        var h0dip = Stack[0].HeightDip > 1 ? Stack[0].HeightDip : 96;

        // 第一张锚点：用户拖过（或视频小窗拖过）就回到那份自定义落点（不夹回屏内）；否则按设置的角落 / 边距摆。
        var saved = PopupPlacement.PlaceSavedPosition(first, w0, h0dip);
        if (saved)
        {
            // 以前拖到任务栏上的落点先挪开，否则下次弹出还是压着任务栏、点不到任务栏按钮
            PopupPlacement.EnsureOffTaskbar(first);
            // 拖到别的屏后缩放按它现在所在的那块屏算
            (wa, scale) = PopupPlacement.WorkAreaAt(first, first.Position);
        }

        var h0 = Math.Max(1, h0dip * scale);
        var gap = CardGapDip * scale;
        var inset = (CardTopInsetDip + CardBottomInsetDip) * scale;
        var marginY = (int)Math.Round(Math.Max(0, AppSettingsStore.CameraAlertOffsetY) * scale);
        var topInset = (int)Math.Round(CardTopInsetDip * scale);
        var bottomInset = (int)Math.Round(CardBottomInsetDip * scale);

        double firstTop;
        if (saved)
        {
            _anchorX = first.Position.X;
            firstTop = first.Position.Y;
        }
        else
        {
            var topCorner = AppSettingsStore.CameraAlertCorner is 0 or 1;
            _anchorX = PlaceX(wa, scale, w0);
            firstTop = topCorner
                ? wa.Y + marginY - topInset
                : wa.Bottom - marginY + bottomInset - h0;
            // 边距调小后窗口（含透明投影留白）会探进任务栏：往里收回到工作区以内，别挡任务栏点击
            var origin = PopupPlacement.ClearOfTaskbar(first,
                new PixelPoint(_anchorX, (int)Math.Round(firstTop)),
                (int)Math.Ceiling(Math.Max(1, w0) * scale),
                (int)Math.Ceiling(Math.Max(1, h0dip) * scale));
            _anchorX = origin.X;
            firstTop = origin.Y;
        }

        // 叠放方向看第一张卡片上下的空白：上面更空就往上叠，下面更空就往下叠（不再固定按角落）
        var cardTop = firstTop + topInset;
        var cardBottom = firstTop + h0 - bottomInset;
        var upward = cardTop - wa.Y > wa.Bottom - cardBottom;

        // 往下叠时 cursor 记上一张的窗口顶边，往上叠时记上一张的窗口底边
        double cursor = upward ? firstTop + h0 : firstTop;

        // 往后逐张排：窗口顶边 = 上一张卡片让开一条缝后的位置
        foreach (var e in Stack)
        {
            // 还没量到真实高度的那条（刚插入、正在透明状态下等尺寸）先不占位，
            // 免得它用估算值把已有卡片顶开又落回来
            if (e.HeightDip <= 1) continue;

            // 高度是 DIP、落点是物理像素：不乘缩放，150% 屏上一张卡会多压半个卡身高
            var h = Math.Max(1, e.HeightDip * scale);
            e.TargetY = upward ? cursor - h : cursor;
            // 往下叠到屏幕底部时别压住任务栏（压上去会吃掉任务栏的点击）
            var wPx = (int)Math.Ceiling(Math.Max(1, e.WidthDip > 1 ? e.WidthDip : w0) * scale);
            e.TargetY = PopupPlacement.ClearOfTaskbar(e.Window,
                new PixelPoint(_anchorX, (int)Math.Round(e.TargetY)), wPx, (int)Math.Ceiling(h)).Y;
            cursor = upward ? e.TargetY + inset - gap : e.TargetY + h - inset + gap;

            if (!animate || ReferenceEquals(e, snap))
            {
                e.Y = e.TargetY;
                e.Window.Position = new PixelPoint(_anchorX, (int)Math.Round(e.Y));
            }
        }

        if (animate) StartSlide();
    }

    /// <summary>
    /// 按所选角落定左右缘：右角贴右、左角贴左，卡片本体离屏边留出设置里的水平边距。
    /// 所有卡片同宽，算一次即可。
    /// </summary>
    private static int PlaceX(PixelRect wa, double scale, double widthDip)
    {
        var insetX = (int)Math.Round(CardInsetXDip * scale);
        var w = (int)Math.Ceiling(Math.Max(1, widthDip) * scale);
        var cardW = Math.Max(1, w - insetX * 2);
        var margin = (int)Math.Round(Math.Max(0, AppSettingsStore.CameraAlertOffsetX) * scale);
        var right = AppSettingsStore.CameraAlertCorner is 1 or 3;

        var cardX = right ? wa.Right - margin - cardW : wa.X + margin;
        cardX = Math.Clamp(cardX, wa.X, Math.Max(wa.X, wa.Right - cardW));
        return cardX - insetX;
    }

    private static void StartSlide()
    {
        if (_slideTimer != null) return;

        _slideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _slideTimer.Tick += (_, _) => Step();
        _slideTimer.Start();
    }

    private static void StopSlide()
    {
        _slideTimer?.Stop();
        _slideTimer = null;
    }

    /// <summary>一帧滑动：每张窗向目标位置逼近，全部到位就停表（新目标随时可以插进来）。</summary>
    private static void Step()
    {
        if (Stack.Count == 0)
        {
            StopSlide();
            return;
        }

        var moving = false;

        foreach (var e in Stack)
        {
            if (e.Closing || e.HeightDip <= 1) continue;

            var delta = e.TargetY - e.Y;
            if (Math.Abs(delta) < 0.75) e.Y = e.TargetY;
            else
            {
                e.Y += delta * 0.32;
                moving = true;
            }

            e.Window.Position = new PixelPoint(_anchorX, (int)Math.Round(e.Y));
        }

        if (!moving) StopSlide();
    }

    /// <summary>透明度与卡片内位移一起走：入场从下沉 10 上浮淡入，退场反向。</summary>
    private static async Task FadeAsync(Entry entry, double fromOpacity, double toOpacity,
        double liftFrom, double liftTo, int steps, int stepMs)
    {
        for (var i = 1; i <= steps; i++)
        {
            if (entry.Closing) return;
            var t = i / (double)steps;
            entry.Window.Opacity = fromOpacity + (toOpacity - fromOpacity) * t;
            entry.Window.SetLift(liftFrom + (liftTo - liftFrom) * t);
            await Task.Delay(stepMs);
        }
    }

    private static double MeasureHeight(HotkeyToastWindow window)
    {
        var h = window.ClientSize.Height;
        if (!double.IsFinite(h) || h <= 1) h = window.Bounds.Height;
        return double.IsFinite(h) && h > 1 ? h : 96;
    }

    private static double MeasureWidth(HotkeyToastWindow window)
    {
        var w = window.ClientSize.Width;
        return double.IsFinite(w) && w > 1 ? w : window.Width;
    }
}
