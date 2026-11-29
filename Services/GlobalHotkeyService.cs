// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.Services.MacOS;

namespace MiHomeHub.Services;

/// <summary>
/// 全局快捷键后端抽象：Windows 走低层键盘钩子（WH_KEYBOARD_LL，装在专用钩子线程上），
/// macOS 走 Carbon 系统热键（触发）+ CGEventTap（录制）。
/// </summary>
internal interface IHotkeyBackend
{
    /// <summary>绑定命中（已在 UI 线程上投递）。</summary>
    event Action<HotkeyBinding>? Triggered;

    /// <summary>录制完成（已在 UI 线程上投递）。</summary>
    event Action<HotkeyCombo>? Captured;

    /// <summary>录制过程中修饰键变化（已在 UI 线程上投递）：界面据此「按一个显示一个」。</summary>
    event Action<HotkeyModifier>? CaptureProgress;

    /// <summary>录制被取消（Esc / 超时）。</summary>
    event Action? CaptureCancelled;

    /// <summary>钩子/tap 是否装上：装不上时快捷键整体不可用，界面据此给提示。</summary>
    bool Available { get; }

    /// <summary>
    /// 最近一次注册失败的原因：macOS 上组合被别的程序占用时最常见，界面据此提示用户换组合。
    /// 没有失败时为 null。
    /// </summary>
    string? LastRegistrationError { get; }

    /// <summary>是否正在录制组合键。</summary>
    bool Capturing { get; }

    void Initialize(bool enabled, IEnumerable<HotkeyBinding> bindings);
    void InstallHook();
    void SetBindings(bool enabled, IEnumerable<HotkeyBinding> bindings);
    void SetEnabled(bool enabled);
    void BeginCapture();
    void EndCapture();

    /// <summary>
    /// 为录制准备全局监听：返回 false 表示「全局收不到按键」（比如 macOS 缺辅助功能权限），
    /// 此时界面应退回窗口内录制，而不是直接拒绝录制。
    /// </summary>
    bool EnsureCaptureReady();
}

/// <summary>
/// 全局快捷键门面：按平台分派。
///
/// Windows：低层键盘钩子（WH_KEYBOARD_LL），装在专用钩子线程上（见 <see cref="HookPump"/>），
///          命中绑定后把动作 Post 回 UI 线程执行。
/// macOS：  Carbon 系统热键（触发，免辅助功能权限）+ CGEventTap（录制），回调同样 Post 回 UI 线程。
///
/// 门面只负责转发：真正的按键处理在各自的后端里，
/// 钩子/tap 回调里只做「取键 + 比对修饰键」这一件事，绝不发网络请求、绝不碰控件。
/// </summary>
internal static class GlobalHotkeyService
{
    private static readonly IHotkeyBackend Backend = CreateBackend();

    /// <summary>绑定命中（已在 UI 线程上投递）。</summary>
    public static event Action<HotkeyBinding>? Triggered;

    /// <summary>录制完成（已在 UI 线程上投递）。</summary>
    public static event Action<HotkeyCombo>? Captured;

    /// <summary>录制过程中修饰键变化（已在 UI 线程上投递）：界面据此「按一个显示一个」。</summary>
    public static event Action<HotkeyModifier>? CaptureProgress;

    /// <summary>录制被取消（Esc / 超时）。</summary>
    public static event Action? CaptureCancelled;

    static GlobalHotkeyService()
    {
        Backend.Triggered += binding => Triggered?.Invoke(binding);
        Backend.Captured += combo => Captured?.Invoke(combo);
        Backend.CaptureProgress += modifiers => CaptureProgress?.Invoke(modifiers);
        Backend.CaptureCancelled += () => CaptureCancelled?.Invoke();
    }

    /// <summary>钩子/tap 是否装上：装不上时快捷键整体不可用，界面据此给提示。</summary>
    public static bool Available => Backend.Available;

    /// <summary>最近一次注册失败的原因（没有失败时为 null）。</summary>
    public static string? LastRegistrationError => Backend.LastRegistrationError;

    public static bool Capturing => Backend.Capturing;

    /// <summary>启动时装载绑定；钩子由 <see cref="InstallHook"/> 在界面空闲后再装。</summary>
    public static void Initialize(bool enabled, IEnumerable<HotkeyBinding> bindings)
        => Backend.Initialize(enabled, bindings);

    /// <summary>
    /// 安装全局钩子（幂等）。**不要**在启动早期调用：低层钩子的回调是全局同步的，
    /// 系统会把全系统的按键都投递给它并等它返回；启动那几秒还在建窗口、贴桌面，
    /// 钩子早挂一时，整机输入就跟着卡一时。App 在 ApplicationIdle 时才调用这里。
    /// </summary>
    public static void InstallHook() => Backend.InstallHook();

    public static void SetBindings(bool enabled, IEnumerable<HotkeyBinding> bindings)
        => Backend.SetBindings(enabled, bindings);

    public static void SetEnabled(bool enabled) => Backend.SetEnabled(enabled);

    /// <summary>开始录制：接下来按下的第一个非修饰键就是目标组合键，期间所有按键都不传给系统。</summary>
    public static void BeginCapture() => Backend.BeginCapture();

    public static void EndCapture() => Backend.EndCapture();

    /// <summary>
    /// 为录制准备全局监听。返回 false 时（macOS 没有辅助功能权限）仍可录制：
    /// 界面会退回「窗口内录制」，直接在本窗口按下组合键即可。
    /// </summary>
    public static bool EnsureCaptureReady() => Backend.EnsureCaptureReady();

    private static IHotkeyBackend CreateBackend()
        => OperatingSystem.IsMacOS() ? new MacOsHotkeyService() : new WindowsHotkeyBackend();
}

/// <summary>
/// Windows 全局快捷键后端：低层键盘钩子（WH_KEYBOARD_LL）装在专用钩子线程上（见 <see cref="HookPump"/>），
/// 命中绑定后把动作 Post 回 UI 线程执行。
///
/// 钩子回调是**全局同步**的：系统要等它返回才把按键投递给前台程序。所以这里只做「取键 + 比对修饰键」，
/// 绝不发网络请求、绝不碰控件；回调里也不取任何锁——所有状态都由钩子线程独占，界面只通过
/// <see cref="SetBindings"/> / <see cref="BeginCapture"/> 把变更投递过去，回调读到的是一份不可变快照。
/// 命中时返回 1 把按键吞掉：否则组合键还会落进前台程序（比如 Ctrl+Alt+L 会继续触发表情/输入法）。
/// </summary>
internal sealed class WindowsHotkeyBackend : IHotkeyBackend
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int VK_ESCAPE = 0x1B;

    /// <summary>长按重复的判定窗口：同一键在这段时间内再次 KeyDown 视为系统自动重复，不触发。</summary>
    private const long RepeatWindowMs = 1200;

    /// <summary>录制超时：误开录制后不至于一直吞掉全系统按键。</summary>
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(10);

    private nint _hook;
    private LowLevelKeyboardProc? _proc;

    /// <summary>绑定开关与命中表：只在钩子线程上写，回调读的是引用快照，全程不取锁。</summary>
    private volatile bool _enabled = true;
    private MatchEntry[] _matchable = Array.Empty<MatchEntry>();

    private volatile bool _capturing;

    /// <summary>
    /// 录制期间自己记的修饰键状态。不能靠 GetAsyncKeyState：录制时修饰键的按下也被钩子吞掉了，
    /// 系统那边的异步键状态经常读不到，Ctrl+K 会被误判成单键 K。只在钩子线程上读写。
    /// </summary>
    private HotkeyModifier _captureModifiers = HotkeyModifier.None;

    /// <summary>录制超时计时器：只在 UI 线程上创建与释放。</summary>
    private IDisposable? _captureTimeout;

    /// <summary>同一主键的最近一次 KeyDown 时间；只在钩子线程上读写。</summary>
    private readonly Dictionary<int, long> DownAt = new();

    /// <summary>已吞掉按下事件的主键：对应的抬键也要吞，避免前台程序只收到半次按键。只在钩子线程上读写。</summary>
    private readonly HashSet<int> Swallowed = new();

    /// <summary>绑定命中（已在 UI 线程上投递）。</summary>
    public event Action<HotkeyBinding>? Triggered;

    /// <summary>录制完成（已在 UI 线程上投递）。</summary>
    public event Action<HotkeyCombo>? Captured;

    /// <summary>录制过程中修饰键变化（已在 UI 线程上投递）：界面据此「按一个显示一个」。</summary>
    public event Action<HotkeyModifier>? CaptureProgress;

    /// <summary>录制被取消（Esc / 超时）。</summary>
    public event Action? CaptureCancelled;

    /// <summary>钩子是否装上：装不上时快捷键整体不可用，界面据此给提示。</summary>
    public bool Available => _hook != nint.Zero;

    /// <summary>Windows 这边是低层钩子，绑定不靠注册，不会出现「组合被占用」这种失败。</summary>
    public string? LastRegistrationError => null;

    public bool Capturing => _capturing;

    /// <summary>启动时装载绑定；钩子由 <see cref="InstallHook"/> 在界面空闲后再装。</summary>
    public void Initialize(bool enabled, IEnumerable<HotkeyBinding> bindings)
    {
        SetBindings(enabled, bindings);
    }

    /// <summary>
    /// 安装低层键盘钩子（幂等）。必须在钩子线程上装：低层钩子的回调只会投递到装它的那条线程，
    /// 挂在 UI 线程上就等于「界面一忙，全系统按键都在排队」。
    /// </summary>
    public void InstallHook()
    {
        if (_hook != nint.Zero) return;
        if (!HookPump.Running)
        {
            DesktopLog.Write("hotkey hook skipped（钩子线程未运行 / 已被 --no-hooks 禁用）");
            return;
        }

        HookPump.Invoke(() =>
        {
            try
            {
                _proc = OnKeyboard;
                _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, nint.Zero, 0);
            }
            catch
            {
                _hook = nint.Zero;
            }

            DesktopLog.Write($"hotkey hook install → {(_hook == nint.Zero ? "failed" : "ok")}");
        });
    }

    public void SetBindings(bool enabled, IEnumerable<HotkeyBinding> bindings)
    {
        // 在调用方线程先拷成纯值快照：跨线程只传成品，回调里不再碰界面那边的集合与对象属性
        var entries = bindings
            .Where(b => b.Enabled)
            .Select(b => new MatchEntry(b.VirtualKey, b.Modifiers, b))
            .ToArray();

        HookPump.Post(() =>
        {
            _enabled = enabled;
            _matchable = entries;
        });
    }

    public void SetEnabled(bool enabled) => HookPump.Post(() => _enabled = enabled);

    /// <summary>开始录制：接下来按下的第一个非修饰键就是目标组合键，期间所有按键都不传给系统。</summary>
    public void BeginCapture()
    {
        // 立刻置位：界面读 Capturing 不用等钩子线程跑完
        _capturing = true;

        // 清状态必须在钩子线程上做：这几个字段都归它独占
        HookPump.Post(() =>
        {
            // 录制开始前就按住的修饰键（比如先按住 Ctrl 再点录制）也要算进去
            _captureModifiers = CurrentModifiers();
            DownAt.Clear();
            Swallowed.Clear();
        });

        DesktopLog.Write($"hotkey capture start (mods≈{CurrentModifiers()})");
        PostCaptureProgress();

        _captureTimeout?.Dispose();
        _captureTimeout = DispatcherTimer.RunOnce(() =>
        {
            _captureTimeout = null;
            if (!_capturing) return;
            _capturing = false;
            DesktopLog.Write("hotkey capture timeout");
            CaptureCancelled?.Invoke();
        }, CaptureTimeout);
    }

    public void EndCapture()
    {
        // 只清标志：集合清理留给下一次 BeginCapture 在钩子线程上做
        _capturing = false;
        ClearCaptureTimer();
    }

    /// <summary>
    /// 为录制准备低层键盘钩子。Windows 上钩子装完就能收全系统按键，
    /// 所以这里直接装上（和 InstallHook 一样），返回是否可用。
    /// </summary>
    public bool EnsureCaptureReady()
    {
        InstallHook();
        return Available;
    }

    /// <summary>只在 UI 线程调用。</summary>
    private void ClearCaptureTimer()
    {
        _captureTimeout?.Dispose();
        _captureTimeout = null;
    }

    /// <summary>钩子回调：跑在钩子线程上，只判断时间/键码，判定结果一律 Post 回 UI。</summary>
    private nint OnKeyboard(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode < 0) return CallNextHookEx(_hook, nCode, wParam, lParam);

            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var vk = (int)data.vkCode;
            var msg = (int)wParam;

            if (_capturing)
            {
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                {
                    Swallowed.Add(vk);

                    var mod = ModifierOf(vk);
                    if (vk == VK_ESCAPE)
                    {
                        _capturing = false;
                        Post(ClearCaptureTimer);
                        DesktopLog.Write("hotkey capture cancelled (Esc)");
                        Post(() => CaptureCancelled?.Invoke());
                    }
                    else if (mod != HotkeyModifier.None)
                    {
                        // 修饰键：记下状态，继续等主键；界面实时把已按下的键显示出来
                        _captureModifiers |= mod;
                        PostCaptureProgress();
                    }
                    else
                    {
                        var combo = new HotkeyCombo(_captureModifiers, vk);
                        _capturing = false;
                        Post(ClearCaptureTimer);
                        DesktopLog.Write($"hotkey captured → {HotkeyKeyMap.Describe(combo)} (vk={vk}, mods={_captureModifiers})");
                        Post(() => Captured?.Invoke(combo));
                    }
                }
                else if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    var mod = ModifierOf(vk);
                    if (mod != HotkeyModifier.None) _captureModifiers &= ~mod;
                    PostCaptureProgress();
                    Swallowed.Remove(vk);
                }

                // 录制期间按键一律吞掉：只吞主键的话，Ctrl / Alt 的按下仍会被系统当前台程序处理
                return 1;
            }

            if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                DownAt.Remove(vk);
                // 被吞掉的那次按下，抬键也吞掉，前台程序不会收到「只有抬键」的残影
                if (Swallowed.Remove(vk)) return 1;
            }
            else if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                var repeat = IsRestarted(vk);
                if (_enabled && TryMatch(vk) is { } match)
                {
                    // 长按只吞键、不再重复触发：否则按住组合键会把按键漏进前台程序
                    if (!repeat)
                    {
                        Swallowed.Add(vk);
                        Post(() => Triggered?.Invoke(match.Source));
                    }

                    // 吞键：组合键不再传给前台程序 / 输入法
                    return 1;
                }
            }
        }
        catch
        {
            // 钩子回调里绝不能抛异常，否则系统会静默卸载钩子
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>同一主键的连续 KeyDown（系统自动重复）返回 true；正常按下会登记时间戳。</summary>
    private bool IsRestarted(int vk)
    {
        var now = Environment.TickCount64;
        if (DownAt.TryGetValue(vk, out var last) && now - last < RepeatWindowMs)
        {
            DownAt[vk] = now;
            return true;
        }

        DownAt[vk] = now;
        return false;
    }

    /// <summary>按当前修饰键状态在快照里找一条绑定；没有就返回 null。</summary>
    private MatchEntry? TryMatch(int vk)
    {
        var modifiers = (int)CurrentModifiers();
        var all = _matchable;   // 一次取引用：期间被替换也只会读到一整份旧表
        foreach (var entry in all)
        {
            if (entry.VirtualKey != vk) continue;
            if (entry.Modifiers != modifiers) continue;
            return entry;
        }

        return null;
    }

    /// <summary>从系统键盘状态读修饰键；不依赖钩子事件自身的顺序。</summary>
    private static HotkeyModifier CurrentModifiers()
    {
        var m = HotkeyModifier.None;
        if (IsDown(0x11)) m |= HotkeyModifier.Ctrl;   // VK_CONTROL
        if (IsDown(0x12)) m |= HotkeyModifier.Alt;    // VK_MENU
        if (IsDown(0x10)) m |= HotkeyModifier.Shift;  // VK_SHIFT
        if (IsDown(0x5B) || IsDown(0x5C)) m |= HotkeyModifier.Win; // VK_LWIN / VK_RWIN
        return m;
    }

    /// <summary>虚拟键码 → 修饰键位；主键返回 <see cref="HotkeyModifier.None"/>。左右键与通用码都要认。</summary>
    private static HotkeyModifier ModifierOf(int vk) => vk switch
    {
        0x11 or 0xA2 or 0xA3 => HotkeyModifier.Ctrl,
        0x12 or 0xA4 or 0xA5 => HotkeyModifier.Alt,
        0x10 or 0xA0 or 0xA1 => HotkeyModifier.Shift,
        0x5B or 0x5C => HotkeyModifier.Win,
        _ => HotkeyModifier.None,
    };

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void Post(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Input);

    /// <summary>通知界面「现在按着哪些修饰键」：状态在钩子线程上，读一次再投回 UI。</summary>
    private void PostCaptureProgress()
    {
        HookPump.Post(() =>
        {
            var mods = _captureModifiers;
            Post(() => CaptureProgress?.Invoke(mods));
        });
    }

    // ===== 类型 =====

    /// <summary>命中的一条绑定：键码、修饰键都提前拷成值，回调里只做整数比较。</summary>
    private readonly record struct MatchEntry(int VirtualKey, int Modifiers, HotkeyBinding Source);

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    // ===== Win32 =====

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
