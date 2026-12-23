// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace MiHomeHub.Services;

/// <summary>
/// Windows 托盘后端：自己托管 Shell_NotifyIcon。
///
/// Avalonia 11.3 的 TrayIcon 只暴露左键 Clicked，
/// 而托盘需要「左键开主窗口、右键弹菜单」，所以挂窗口 WndProc 直接收托盘消息。
/// 托盘回调挂在主窗口句柄上，窗口隐藏时句柄仍在，隐藏到托盘后依旧可点。
///
/// 本文件整段只在 Windows 分支被 new 到；macOS 上这个类虽然照样参与编译，
/// 但一行 P/Invoke 都不会被执行（user32.dll / shell32.dll 在 macOS 上不存在）。
/// </summary>
internal sealed class WindowsTrayIconBackend : ITrayIconBackend
{
    private const int WM_TRAYICON = 0x8000 + 2;

    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint WM_BALLOONUSERCLICK = 0x0405;

    private const uint NIM_ADD = 0x0;
    private const uint NIM_MODIFY = 0x1;
    private const uint NIM_DELETE = 0x2;
    private const uint NIF_MESSAGE = 0x1;
    private const uint NIF_ICON = 0x2;
    private const uint NIF_TIP = 0x4;
    private const uint NIF_INFO = 0x10;
    private const uint NIIF_INFO = 0x1;

    private readonly string _tooltip;
    private readonly TopLevel _owner;
    private readonly IntPtr _hwnd;
    private readonly int _taskbarCreated;
    private readonly Win32Properties.CustomWndProcHookCallback _hook;
    private readonly IntPtr _icon;
    private IntPtr _dotIcon;
    private IntPtr _activeIcon;
    private bool _hasDot;

    /// <summary>区分单击 / 双击时，单独响应单击的延时器（等系统双击间隔过去没等到双击）。</summary>
    private readonly DispatcherTimer _singleClickTimer;
    private long _pendingLeftQueued;
    /// <summary>双击时系统还会补发一条 WM_LBUTTONUP，在这个时刻之前的那条要吞掉。</summary>
    private long _swallowLeftUpUntil;

    public Func<bool>? DeferLeftClick { get; set; }

    public event Action? LeftClicked;
    public event Action? DoubleClicked;
    public event Action? RightClicked;
    /// <summary>用户点了气泡本体（不是托盘图标）。</summary>
    public event Action? BalloonClicked;
    /// <summary>鼠标移入托盘图标：用来弹出告警消息列表。</summary>
    public event Action? Hovered;

    public WindowsTrayIconBackend(TopLevel owner, string tooltip)
    {
        _owner = owner;
        _tooltip = tooltip;
        _hwnd = owner.TryGetPlatformHandle()?.Handle
                ?? throw new InvalidOperationException("窗口句柄不可用，托盘图标无法注册");

        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _hook = OnWndProc;
        Win32Properties.AddWndProcHookCallback(owner, _hook);

        _singleClickTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(150, GetDoubleClickTime()))
        };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            Run("tray-left", _pendingLeftQueued, LeftClicked);
        };

        // 直接用 exe 里嵌的图标，避免为了托盘再解一份资源
        ExtractIconEx(Environment.ProcessPath!, 0, out _icon, out var smallIcon, 1);
        if (smallIcon != IntPtr.Zero) DestroyIcon(smallIcon);
        _activeIcon = _icon;
        AddIcon();
    }

    private void AddIcon()
    {
        var data = CreateData();
        Shell_NotifyIcon(NIM_ADD, ref data);
    }

    /// <summary>
    /// 弹一条托盘气泡（非模态，不抢焦点）：Win10/11 上由系统通知中心接管，
    /// 用户点气泡会收到 <see cref="BalloonClicked"/>。
    /// </summary>
    public void Notify(string title, string text)
    {
        var data = CreateData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_INFO;
        data.szInfoTitle = Clip(title, 63);
        data.szInfo = Clip(text, 255);
        data.dwInfoFlags = NIIF_INFO;
        data.uTimeoutOrVersion = 10000;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private static string Clip(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        value = value.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= max ? value : value[..max];
    }

    private NOTIFYICONDATA CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _activeIcon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = ""
    };

    /// <summary>有未读告警消息时在托盘图标右上角点一颗红点，没有就换回原图标。</summary>
    public void SetAlertDot(bool on)
    {
        if (_hasDot == on) return;
        _hasDot = on;
        if (on && _dotIcon == IntPtr.Zero && _icon != IntPtr.Zero)
            _dotIcon = CreateDotIcon(_icon);
        _activeIcon = on && _dotIcon != IntPtr.Zero ? _dotIcon : _icon;
        var data = CreateData();
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>
    /// 画带红点的托盘图标：把 exe 图标画进 32×32 的 DIB，再手动点右上角白圈 + 红点，
    /// 最后 CreateIconIndirect 成 HICON。GDI 的 Ellipse 不会写 alpha 通道，所以圆点直接按像素写。
    /// </summary>
    private static IntPtr CreateDotIcon(IntPtr baseIcon)
    {
        const int size = 32;
        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, dib = IntPtr.Zero, mask = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = 40,
                biWidth = size,
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32
            };
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;

            old = SelectObject(memDc, dib);
            DrawIconEx(memDc, 0, 0, baseIcon, size, size, 0, IntPtr.Zero, 0x0003 /* DI_NORMAL */);
            SelectObject(memDc, old);
            old = IntPtr.Zero;

            var pixels = new byte[size * size * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);

            // 个别图标源画进 DIB 时不带 alpha：有颜色但 alpha 全 0 的像素补成不透明，免得整枚托盘图标消失
            var anyAlpha = false;
            for (var i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha)
            {
                for (var i = 0; i < pixels.Length; i += 4)
                    if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) pixels[i + 3] = 255;
            }

            // 红点贴托盘图标右上角，别压在图案上
            const int cx = 27, cy = 5;
            const int outerR2 = 42;
            const int innerR2 = 26;
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                var d2 = dx * dx + dy * dy;
                if (d2 > outerR2) continue;
                var p = (y * size + x) * 4;
                if (d2 <= innerR2)
                {
                    // #EF4444（BGRA）
                    pixels[p] = 0x44;
                    pixels[p + 1] = 0x44;
                    pixels[p + 2] = 0xEF;
                }
                else
                {
                    pixels[p] = 255;
                    pixels[p + 1] = 255;
                    pixels[p + 2] = 255;
                }
                pixels[p + 3] = 255;
            }
            Marshal.Copy(pixels, 0, bits, pixels.Length);

            mask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            var info = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = dib };
            return CreateIconIndirect(ref info);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"托盘红点图标生成失败：{ex.GetType().Name}: {ex.Message}");
            return IntPtr.Zero;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (mask != IntPtr.Zero) DeleteObject(mask);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            var mouse = (uint)(lParam.ToInt64() & 0xFFFF);
            handled = true;
            // 这条消息在队列里等了多久 = 用户点下去到界面线程真的来处理之间隔了多久。
            // 有它才能分清两种完全不同的故障：点击把界面卡住了，还是界面早就卡住了、点击只是排在后头。
            var queued = unchecked((int)Environment.TickCount64 - GetMessageTime());
            if (queued < 0) queued = 0;   // 两个计数器都是开机毫秒数，按 32 位相减防 49 天后翻负
            // 在 WndProc 里直接弹窗会重入消息循环，推迟到本轮消息处理完
            if (mouse == WM_MOUSEMOVE) Dispatcher.UIThread.Post(() => Run("tray-hover", queued, Hovered));
            else if (mouse == WM_LBUTTONUP) Dispatcher.UIThread.Post(() => HandleLeftUp(queued));
            else if (mouse == WM_LBUTTONDBLCLK) Dispatcher.UIThread.Post(() => HandleLeftDoubleClick(queued));
            else if (mouse == WM_RBUTTONUP) Dispatcher.UIThread.Post(() => Run("tray-right", queued, RightClicked));
            else if (mouse == WM_BALLOONUSERCLICK) Dispatcher.UIThread.Post(() => Run("tray-balloon", queued, BalloonClicked));
            return IntPtr.Zero;
        }

        // 资源管理器重启后托盘区清空，需要重新注册。
        // 不能在 WndProc 里直接 Shell_NotifyIcon：这条广播是 Explorer 同步发出来的，
        // 而 Shell_NotifyIcon 又要回头等 Explorer 处理，两边互等就是整条任务栏一起卡住。
        // 先让这条广播返回，再在 UI 线程上补图标。
        if (msg == _taskbarCreated) Dispatcher.UIThread.Post(AddIcon);
        return IntPtr.Zero;
    }

    /// <summary>
    /// 左键抬起：单击与双击行为一样时立刻响应；不一样时先等一个系统双击间隔，
    /// 期间收到 WM_LBUTTONDBLCLK 就取消单击、改走双击。
    /// </summary>
    private void HandleLeftUp(long queued)
    {
        var now = Environment.TickCount64;
        if (_swallowLeftUpUntil > now)
        {
            _swallowLeftUpUntil = 0;
            return;
        }
        if (DeferLeftClick?.Invoke() != true)
        {
            Run("tray-left", queued, LeftClicked);
            return;
        }
        _pendingLeftQueued = queued;
        _singleClickTimer.Stop();
        _singleClickTimer.Start();
    }

    private void HandleLeftDoubleClick(long queued)
    {
        if (DeferLeftClick?.Invoke() != true) return;
        _singleClickTimer.Stop();
        // 双击消息后面还会跟一条左键抬起，别把它当成又一次单击
        _swallowLeftUpUntil = Environment.TickCount64 + 400;
        Run("tray-dbl", queued, DoubleClicked);
    }

    /// <summary>
    /// 真正处理一次托盘点击，并留下现场：排队时长（界面线程隔了多久才空出来）+ 处理时长。
    /// 任一项超过 300ms 就写进 crash.log —— 出问题的机器不用开任何调试开关，日志里直接有证据。
    /// </summary>
    private static void Run(string phase, long queued, Action? handler)
    {
        if (handler is null) return;

        RuntimeDiagnostics.Phase(phase);
        var started = Environment.TickCount64;
        try
        {
            handler();
        }
        finally
        {
            var spent = Environment.TickCount64 - started;
            RuntimeDiagnostics.Phase("idle");
            if (queued >= 300 || spent >= 300)
                RuntimeDiagnostics.Note($"{phase} 排队 {queued}ms、处理 {spent}ms");
        }
    }

    /// <summary>托盘图标在屏幕上的实际位置；图标收在溢出区且未展开时取不到，返回 null。</summary>
    public PixelRect? IconRect()
    {
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _hwnd,
            uID = 1
        };
        if (Shell_NotifyIconGetRect(ref id, out var rect) != 0) return null;
        return new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    public void Dispose()
    {
        _singleClickTimer.Stop();
        var data = CreateData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        Win32Properties.RemoveWndProcHookCallback(_owner, _hook);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        if (_dotIcon != IntPtr.Zero) DestroyIcon(_dotIcon);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT rect);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int cx, int cy,
        int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage,
        out IntPtr ppvBits, IntPtr hSection, uint offset);
}
