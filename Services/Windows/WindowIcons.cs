using System.Runtime.InteropServices;

namespace MiHomeHub.Services.Windows;

/// <summary>
/// 直接回答 WM_GETICON 用的窗口图标句柄（从 exe 里取，和托盘 / 任务栏是同一份资源）。
/// 句柄整个进程生命周期有效，不销毁 —— 系统随时可能拿它去画任务栏、Alt+Tab。
/// </summary>
internal static class WindowIcons
{
    private static nint _large;
    private static nint _small;
    private static bool _loaded;

    /// <summary>ICON_BIG（1）给大图标，其余给 16px 的小图标。</summary>
    public static nint Get(bool large)
    {
        EnsureLoaded();
        return large ? _large : _small;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            if (ExtractIconEx(exe, 0, out var big, out var small, 1) == 0) return;
            _large = big;
            _small = small;
        }
        catch
        {
            // 取不到就回 0，系统会用默认图标，不影响功能
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out nint large, out nint small, uint count);
}
