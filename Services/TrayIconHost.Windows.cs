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

    private const uint WM_LBUTTONUP = 0x0202;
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

    public event Action? LeftClicked;
    public event Action? RightClicked;
    /// <summary>用户点了气泡本体（不是托盘图标）。</summary>
    public event Action? BalloonClicked;

    public WindowsTrayIconBackend(TopLevel owner, string tooltip)
    {
        _owner = owner;
        _tooltip = tooltip;
        _hwnd = owner.TryGetPlatformHandle()?.Handle
                ?? throw new InvalidOperationException("窗口句柄不可用，托盘图标无法注册");

        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _hook = OnWndProc;
        Win32Properties.AddWndProcHookCallback(owner, _hook);

        // 直接用 exe 里嵌的图标，避免为了托盘再解一份资源
        ExtractIconEx(Environment.ProcessPath!, 0, out _icon, out var smallIcon, 1);
        if (smallIcon != IntPtr.Zero) DestroyIcon(smallIcon);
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
        hIcon = _icon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = ""
    };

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
            if (mouse == WM_LBUTTONUP) Dispatcher.UIThread.Post(() => Run("tray-left", queued, LeftClicked));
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
        var data = CreateData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        Win32Properties.RemoveWndProcHookCallback(_owner, _hook);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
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
    private static extern bool DestroyIcon(IntPtr icon);
}
