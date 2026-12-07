// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
#if MHH_WEBVIEW
using Microsoft.Web.WebView2.Core;
#endif

namespace MiHomeHub.Controls;

/// <summary>
/// 软件内嵌网页宿主：Avalonia 的 NativeControlHost 里挂一个 WebView2，
/// 用来显示户型 3D 页面。只有 Windows 有实现，其他平台保持空面板。
/// 网页产物走虚拟主机映射，不启本地 HTTP 服务、不依赖外部浏览器。
/// </summary>
public sealed class WebViewHost : NativeControlHost
{
    /// <summary>解压后的网页根目录（必须含 index.html）。</summary>
    public string AssetsDirectory { get; set; } = "";

    /// <summary>虚拟主机名，例如 floorplan.local。</summary>
    public string VirtualHost { get; set; } = "floorplan.local";

    /// <summary>初始化完成后要打开的地址（含 query）。</summary>
    public string InitialUrl { get; set; } = "";

    /// <summary>网页通过 chrome.webview.postMessage 发来的 JSON。</summary>
    public event EventHandler<string>? MessageReceived;

    /// <summary>WebView 初始化完成，可以收消息 / 发消息。</summary>
    public event EventHandler? Ready;

    /// <summary>初始化失败（运行库缺失、目录不对等），参数是给用户看的原因。</summary>
    public event EventHandler<string>? Failed;

    /// <summary>当前环境是否能承载网页（Windows 且已初始化成功）。</summary>
    public bool IsAvailable { get; private set; }

    private bool _disposed;
    private TopLevel? _topLevel;
    private static readonly object LogLock = new();

#if MHH_WEBVIEW
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
#endif

    public WebViewHost()
    {
        SizeChanged += (_, _) => UpdateBounds();
        AttachedToVisualTree += (_, _) =>
        {
            _topLevel = TopLevel.GetTopLevel(this);
            if (_topLevel is not null) _topLevel.ScalingChanged += OnScalingChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_topLevel is not null) _topLevel.ScalingChanged -= OnScalingChanged;
            _topLevel = null;
        };
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateBounds();

    /// <summary>初始化过程写到 %APPDATA%\Feiyu\MiHomeHub\web3d.log，出问题时可回溯。</summary>
    private static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Feiyu", "MiHomeHub");
            Directory.CreateDirectory(dir);
            lock (LogLock)
            {
                File.AppendAllText(
                    Path.Combine(dir, "web3d.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志写不进去不影响页面本身
        }
    }

    private void UpdateBounds()
    {
#if MHH_WEBVIEW
        if (_controller is null) return;
        var scale = _topLevel?.RenderScaling ?? 1.0;
        if (scale <= 0) scale = 1.0;
        var width = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(Bounds.Height * scale));
        _controller.RasterizationScale = scale;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
#endif
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _disposed = false;   // 重新挂载时是一次新的生命周期
        var handle = base.CreateNativeControlCore(parent);
        Log($"native host created, hwnd=0x{handle.Handle:X}");
#if MHH_WEBVIEW
        _ = InitializeAsync(handle.Handle);
#else
        Failed?.Invoke(this, "当前平台暂不支持内嵌 3D 视图，请在 Windows 上使用。");
#endif
        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _disposed = true;
#if MHH_WEBVIEW
        try
        {
            _controller?.Close();
        }
        catch
        {
            // 窗口已经在销毁途中，WebView2 自己会收尾
        }

        _controller = null;
        _core = null;
        IsAvailable = false;
#endif
        base.DestroyNativeControlCore(control);
    }

    /// <summary>给网页发一条 JSON 消息；还没初始化好就丢弃。</summary>
    public void PostJson(string json)
    {
#if MHH_WEBVIEW
        if (_core is null) return;
        try
        {
            _core.PostWebMessageAsJson(json);
        }
        catch
        {
            // 页面正在跳转时发送会失败，下一轮状态会重新对齐
        }
#endif
    }

    /// <summary>重新打开初始地址（切换户型 / 重建页面时用）。</summary>
    public void Reload()
    {
#if MHH_WEBVIEW
        if (_core is null) return;
        if (!string.IsNullOrWhiteSpace(InitialUrl)) _core.Navigate(InitialUrl);
#endif
    }

#if MHH_WEBVIEW
    private async Task InitializeAsync(IntPtr hwnd)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(AssetsDirectory) || !File.Exists(Path.Combine(AssetsDirectory, "index.html")))
            {
                Log($"assets missing: dir={AssetsDirectory}");
                Failed?.Invoke(this, "3D 页面文件不完整，请重新安装或更新软件。");
                return;
            }

            Log($"init start: assets={AssetsDirectory}");

            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Feiyu",
                "MiHomeHub",
                "WebView2");
            Directory.CreateDirectory(userData);

            var environment = await CoreWebView2Environment.CreateAsync(null, userData);
            if (_disposed) return;
            Log("environment ready");

            var controller = await environment.CreateCoreWebView2ControllerAsync(hwnd);
            if (_disposed)
            {
                controller.Close();
                return;
            }
            Log("controller ready");

            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            var core = controller.CoreWebView2;

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                VirtualHost,
                AssetsDirectory,
                CoreWebView2HostResourceAccessKind.Allow);

            core.WebMessageReceived += (_, args) =>
            {
                try
                {
                    MessageReceived?.Invoke(this, args.WebMessageAsJson);
                }
                catch
                {
                    // 宿主回调异常不往上抛到 WebView2 消息循环
                }
            };

            core.NavigationCompleted += (_, args) =>
            {
                Log(args.IsSuccess
                    ? $"navigation ok: {args.HttpStatusCode}"
                    : $"navigation failed: {args.WebErrorStatus} {args.HttpStatusCode}");
            };

            _controller = controller;
            _core = core;
            IsAvailable = true;
            UpdateBounds();
            Log($"bounds={Bounds.Width:0}x{Bounds.Height:0} scale={_topLevel?.RenderScaling ?? 0:0.00}");

            if (!string.IsNullOrWhiteSpace(InitialUrl)) core.Navigate(InitialUrl);
            Ready?.Invoke(this, EventArgs.Empty);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Log("WebView2 runtime not found");
            Failed?.Invoke(this, "系统缺少 WebView2 运行时，请安装 Microsoft Edge WebView2 Runtime 后重试。");
        }
        catch (Exception ex)
        {
            Log("init failed: " + ex);
            Failed?.Invoke(this, $"3D 页面启动失败：{ex.Message}");
        }
    }
#endif
}
