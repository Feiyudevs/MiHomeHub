// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.FloorPlan;
using MiHomeHub.Services;
#if MHH_WEBVIEW
using MiHomeHub.Services.Windows;
using Microsoft.Web.WebView2.Core;
#elif MHH_MACWEBVIEW
using MiHomeHub.Services.MacOS;
#endif

namespace MiHomeHub.Controls;

/// <summary>
/// 软件内嵌网页宿主：Avalonia 的 NativeControlHost 里挂一个系统网页视图，
/// 用来显示户型 3D 页面。Windows 用 WebView2，macOS 用 WKWebView（见 MacOsWebView），
/// 其它平台保持空面板。网页产物走内存映射 / 私有协议，不启本地 HTTP 服务、不依赖外部浏览器。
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

    /// <summary>
    /// 窗口底色是否按夜晚来取。它有两个作用：网页首帧前不闪白；
    /// 以及底边让位带上方那一两像素的垫色也跟着主题走。
    /// </summary>
    public bool SurfaceNight
    {
        get => _surfaceNight;
        set
        {
            if (_surfaceNight == value) return;
            _surfaceNight = value;
#if MHH_WEBVIEW
            ApplySurfaceColor(_controller);
#elif MHH_MACWEBVIEW
            _mac?.SetSurfaceColor(_surfaceNight ? FloorPlanWebBackdrop.BandNight : FloorPlanWebBackdrop.BandDay);
#endif
        }
    }

#if MHH_WEBVIEW
    /// <summary>把窗口底色写成让位带底色（白天 #597197 / 夜晚 #3B4A75），和网页最下沿的渐隐色对齐。</summary>
    private void ApplySurfaceColor(CoreWebView2Controller? controller)
    {
        if (controller is null) return;
        try
        {
            var color = _surfaceNight ? FloorPlanWebBackdrop.BandNight : FloorPlanWebBackdrop.BandDay;
            controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, color.R, color.G, color.B);
        }
        catch
        {
            // 运行库太老没有这个属性：只是兜底色不准，不影响页面
        }
    }
#endif

    private bool _surfaceNight = true;

    /// <summary>
    /// 网页还没画出第一帧时先把原生子窗口藏起来：它一挂出来就铺满整块区域，
    /// 会把 Avalonia 那层「正在准备 3D 视图」盖掉，用户先看到的是一块纯黑。
    /// 收到网页发来的第一条消息（说明页面已经跑起来、遮罩也画上了）再露出来。
    /// </summary>
    private bool _awaitingFirstPaint;

    private nint _hostHandle;
#if MHH_WEBVIEW
    private static readonly nint InvalidHandle = unchecked((nint)(-1));
#endif

    private bool _disposed;
    private TopLevel? _topLevel;
    private static readonly object LogLock = new();

#if MHH_WEBVIEW
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
#elif MHH_MACWEBVIEW
    private MacOsWebView? _mac;
#endif

    public WebViewHost()
    {
        SizeChanged += (_, _) => UpdateBounds();
        LayoutUpdated += (_, _) =>
        {
            // 首帧前本控件是隐藏的、不参与布局（Bounds 为 0），由这里跟着父容器布局刷新网页的实际尺寸
            if (_awaitingFirstPaint) UpdateBounds();
        };
#if MHH_WEBVIEW
        // Windows：首帧前保持隐藏，Avalonia 的 NativeControlHost 不会把空的原生宿主窗口提前摆出来
        // （那层空窗口会露出它底下旧的主界面像素）；等网页能画画了再显示并定位。
        IsVisible = false;
#endif
        AttachedToVisualTree += (_, _) =>
        {
            _topLevel = TopLevel.GetTopLevel(this);
            if (_topLevel is not null)
            {
                _topLevel.ScalingChanged += OnScalingChanged;
                if (_topLevel is CustomWindow custom)
                    custom.PropertyChanged += OnSurfaceStateChanged;
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_topLevel is not null)
            {
                _topLevel.ScalingChanged -= OnScalingChanged;
                if (_topLevel is CustomWindow custom)
                    custom.PropertyChanged -= OnSurfaceStateChanged;
            }
            _topLevel = null;
        };
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateBounds();

    /// <summary>最大化 / 还原会把窗体圆角归零或恢复，原生子窗口的裁剪区要跟着重算。</summary>
    private void OnSurfaceStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property.Name is nameof(CustomWindow.IsSurfaceMaximized) or nameof(CustomWindow.WindowState))
            Dispatcher.UIThread.Post(UpdateBounds, DispatcherPriority.Loaded);
    }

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

    /// <summary>
    /// 网页该占的尺寸（DIP）。首帧前本控件隐藏、不参与布局（Bounds 为 0），
    /// 按父容器扣掉 Margin 推算；这样 WebView2 一开始就按真实视口加载，露出来时不会从 1×1 突然放大。
    /// </summary>
    private Size HostSize()
    {
        var size = Bounds.Size;
        if (size.Width >= 1 && size.Height >= 1) return size;
        if (this.GetVisualParent() is Layoutable parent && parent.Bounds.Width >= 1 && parent.Bounds.Height >= 1)
        {
            var w = parent.Bounds.Width - Margin.Left - Margin.Right;
            var h = parent.Bounds.Height - Margin.Top - Margin.Bottom;
            if (w >= 1 && h >= 1) return new Size(w, h);
        }
        return size;
    }

    private void UpdateBounds()
    {
#if MHH_WEBVIEW
        var scale = _topLevel?.RenderScaling ?? 1.0;
        if (scale <= 0) scale = 1.0;
        var size = HostSize();
        var width = Math.Max(1, (int)Math.Round(size.Width * scale));
        var height = Math.Max(1, (int)Math.Round(size.Height * scale));

        if (_controller is not null)
        {
            _controller.RasterizationScale = scale;
            _controller.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
        }

        // 布局过程中原生子窗口可能又被摆出来一次，首帧之前一直按回去
        if (_awaitingFirstPaint && _hostHandle != nint.Zero && _hostHandle != InvalidHandle)
        {
            try
            {
                // 控件隐藏时 Avalonia 的 HideWithSize 会把原生子窗口缩成 1×1；
                // 这里按真实像素尺寸重新摆好（保持隐藏），网页一进来就是完整视口，
                // 不会按 1×1 的比例算镜头；等露出来时 Avalonia 还会再对齐一次位置。
                DesktopNative.SetWindowPos(_hostHandle, nint.Zero, 0, 0, width, height,
                    DesktopNative.SWP_NOZORDER | DesktopNative.SWP_NOACTIVATE | DesktopNative.SWP_NOSENDCHANGING);
                DesktopNative.ShowWindow(_hostHandle, DesktopNative.SW_HIDE);
            }
            catch
            {
                // 窗口正在创建或销毁，下一轮尺寸变化还会再对一次
            }
        }

        if (!_loggedGeometry)
        {
            _loggedGeometry = true;
            Log($"geometry: hwnd={width}x{height}px dip={size.Width:0}x{size.Height:0} " +
                $"at={Origin()} window={_topLevel?.ClientSize.Width:0}x{_topLevel?.ClientSize.Height:0} " +
                $"card={CardGeometry()}");
        }
#elif MHH_MACWEBVIEW
        // WKWebView 是宿主 NSView 的子视图：按点（DIP）对齐控件尺寸即可
        if (Bounds.Width >= 1 && Bounds.Height >= 1)
            _mac?.SetFrame(Bounds.Width, Bounds.Height);
#endif
    }

#if MHH_WEBVIEW
    private bool _loggedGeometry;

    /// <summary>控件左上角在窗体客户区里的位置（DIP），只用来写诊断日志。</summary>
    private string Origin()
    {
        if (_topLevel is null) return "?";
        var p = this.TranslatePoint(new Point(0, 0), _topLevel);
        return p is null ? "?" : $"({p.Value.X:0},{p.Value.Y:0})";
    }

    /// <summary>卡片（RootSurface）的尺寸/位置/圆角，只用来写诊断日志。</summary>
    private string CardGeometry()
    {
        if (_topLevel is not Window window) return "?";
        // 大圆角窗体的卡片刻在 SurfaceWindow 基类里，按名字找不到，直接取属性
        var card = (window as SurfaceWindow)?.CardSurface ?? window.FindControl<Border>("RootSurface");
        if (card is null) return "?";
        var p = card.TranslatePoint(new Point(0, 0), window);
        return $"{card.Bounds.Width:0}x{card.Bounds.Height:0} at=({p?.X:0},{p?.Y:0}) r={card.CornerRadius.TopLeft:0}";
    }
#endif

    /// <summary>
    /// 底边大圆角由外层 Avalonia 卡片来裁，网页这边只负责「让位 + 接色」。
    ///
    /// 走过两次弯路：
    /// 1) 给 WebView2 的宿主窗口和网页子窗口 SetWindowRgn —— 形状是裁出来了，但在合成过的
    ///    父窗口下面，区域挖出来的洞没人重绘，底部两角变成黑色直角，边缘还是 1 位掩膜的台阶；
    /// 2) 让网页自己 clip-path 裁圆角、圆角外那一小块涂卡片底色 —— 网页是裁圆了，可 WebView2
    ///    原生子窗口本身还是方的，那几条被涂成近黑色的像素照样铺在桌面壁纸上，看着就是两个黑直角。
    ///
    /// 现在的分工：原生子窗口在底边让出一条（见 FloorPlanWebView.BottomBand），让出来的那块由
    /// Avalonia 的圆角卡片自己去裁 —— 圆角是真的；网页把最下沿 26px 渐隐到同一条让位带的底色，
    /// 两边一色、接缝看不出来。渐隐要够长：10px 那种短促的斜坡本身就是一条看得见的界线。
    /// 注入走两条路：文档创建时先塞一次（避免闪），导航完成后再执行一次兜底。
    /// </summary>
    private const string PageEdgeScriptTemplate = """
        (function () {
          try {
            var install = function (tries) {
              if (document.getElementById('mhh-edge')) return;
              var host = document.head || document.documentElement;
              if (!host) {
                if (tries > 0) setTimeout(function () { install(tries - 1); }, 4);
                return;
              }
              // 三条规则：html 底色和原生让位带同色；页面最下沿 26px 渐隐到它（中段先走一半，
              // 接近缓入，末端才彻底落成实色）；再给提示文字 / 悬浮按钮留出高度，别压在斜坡上。
              // 不再对页面做 clip-path —— 网页裁掉的角，原生窗口照样是方的。
              var style = document.createElement('style');
              style.id = 'mhh-edge';
              style.textContent = 'html{background:__DAY__!important}'
                + 'html[data-mhh-night]{background:__NIGHT__!important}'
                + 'body::after{content:"";position:fixed;left:0;right:0;bottom:0;height:26px;'
                + 'z-index:2147483647;pointer-events:none;'
                + 'background:linear-gradient(to bottom,__DAY_STOPS__)}'
                + 'html[data-mhh-night] body::after{'
                + 'background:linear-gradient(to bottom,__NIGHT_STOPS__)}';
              host.appendChild(style);

              // 网页主题挂在 body[data-theme] 上：跟着它把 html 标记成昼夜，底色和渐隐色自动换。
              // 必须 !important：index.html 自己也写了 html{background:#05070d}，
              // 我们的样式是在文档创建时抢先插进去的、排在它前面，不带 !important 会被那条深色盖掉。
              var sync = function () {
                var root = document.documentElement;
                var night = document.body && document.body.getAttribute('data-theme') === 'night';
                if (night) root.setAttribute('data-mhh-night', '');
                else root.removeAttribute('data-mhh-night');
              };
              var watch = function () {
                sync();
                if (document.body && window.MutationObserver) {
                  new MutationObserver(sync).observe(document.body, {
                    attributes: true,
                    attributeFilter: ['data-theme']
                  });
                }
              };
              if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', watch);
              } else {
                watch();
              }
            };
            install(50);

            // 诊断：样式在不在、底色取到什么、视口多大，都写回 web3d.log。
            var report = function () {
              var h = getComputedStyle(document.documentElement);
              var st = document.getElementById('mhh-edge');
              var rules = st && st.sheet ? st.sheet.cssRules.length : -1;
              return 'vw=' + window.innerWidth + 'x' + window.innerHeight
                + ' htmlBg=' + h.backgroundColor
                + ' night=' + document.documentElement.hasAttribute('data-mhh-night')
                + ' rules=' + rules;
            };
            return report();
          } catch (e) { return 'err:' + e; }
        })();
        """;

    private static readonly string PageEdgeScript = PageEdgeScriptTemplate
        .Replace("__DAY__", FloorPlanWebBackdrop.BandDayHex)
        .Replace("__NIGHT__", FloorPlanWebBackdrop.BandNightHex)
        .Replace("__DAY_STOPS__", FadeStops(FloorPlanWebBackdrop.BandDayHex))
        .Replace("__NIGHT_STOPS__", FadeStops(FloorPlanWebBackdrop.BandNightHex));

    /// <summary>
    /// 底沿渐隐的色标：全透明起步，34% 处才走掉四分之一，最下沿才是实色。
    /// 缓入方向必须是「起步慢、收尾快」——反过来（前面就吃掉大半透明度）会在渐隐的
    /// 起点硬生生压出一条边，看着就是一道分割线。
    /// </summary>
    private static string FadeStops(string hex)
    {
        var color = Avalonia.Media.Color.Parse(hex);
        var rgb = $"{color.R},{color.G},{color.B}";
        return $"rgba({rgb},0) 0%,rgba({rgb},0.25) 34%,rgb({rgb}) 100%";
    }

    #if MHH_WEBVIEW
    /// <summary>导航完成后补一遍底边接色样式，顺手把结果写进日志（拿不到就等于没生效）。</summary>
    private async Task ApplyPageEdgeAsync()
    {
        if (_core is null) return;
        try
        {
            var result = await _core.ExecuteScriptAsync(PageEdgeScript);
            Log($"edge style: {result}");
        }
        catch (Exception ex)
        {
            Log("edge style failed: " + ex.Message);
        }
    }
#endif

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _disposed = false;   // 重新挂载时是一次新的生命周期
        var handle = base.CreateNativeControlCore(parent);
        Log($"native host created, hwnd=0x{handle.Handle:X}");
        _hostHandle = handle.Handle;
#if MHH_WEBVIEW
        HideUntilFirstPaint();
        _ = InitializeAsync(handle.Handle);
#elif MHH_MACWEBVIEW
        InitializeMac(handle.Handle);
#else
        Failed?.Invoke(this, "当前平台暂不支持内嵌 3D 视图，请在 Windows 或 macOS 上使用。");
#endif
        return handle;
    }

    /// <summary>
    /// 退出 3D 页面时立刻释放 WebView2：关闭 controller 后，本程序专用的 WebView 浏览器进程
    /// 没有存活视图就会自行退出。控件被移出视觉树时也会走这里，重复调用安全。
    /// </summary>
    public void Close()
    {
        _disposed = true;
        _hostHandle = nint.Zero;
        _awaitingFirstPaint = false;
#if MHH_WEBVIEW
        var controller = _controller;
        _controller = null;
        _core = null;
        if (controller is not null)
        {
            try
            {
                controller.Close();
            }
            catch
            {
                // 窗口已经在销毁途中，WebView2 自己会收尾
            }
        }

        IsAvailable = false;
#elif MHH_MACWEBVIEW
        var mac = _mac;
        _mac = null;
        if (mac is not null)
        {
            try
            {
                mac.Dispose();
            }
            catch
            {
                // 窗口已经在销毁途中，WKWebView 自己会收尾
            }
        }

        IsAvailable = false;
#endif
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Close();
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
#elif MHH_MACWEBVIEW
        if (_mac is null) return;
        _mac.PostJson(json);
#endif
    }

    /// <summary>重新打开初始地址（切换户型 / 重建页面时用）。</summary>
    public void Reload()
    {
#if MHH_WEBVIEW
        if (_core is null) return;
        if (!string.IsNullOrWhiteSpace(InitialUrl)) _core.Navigate(InitialUrl);
#elif MHH_MACWEBVIEW
        if (_mac is null) return;
        if (!string.IsNullOrWhiteSpace(InitialUrl)) _mac.Navigate(InitialUrl);
#endif
    }

#if MHH_WEBVIEW
    /// <summary>原生子窗口先藏起来，等网页有内容了再露出来（见 <see cref="_awaitingFirstPaint"/>）。</summary>
    private void HideUntilFirstPaint()
    {
        if (_hostHandle == nint.Zero || _hostHandle == InvalidHandle) return;
        _awaitingFirstPaint = true;
        // 整个宿主控件也保持隐藏：只藏子窗口不够，Avalonia 的 NativeControlHost 会按可见状态
        // 把外面那层空的原生宿主窗口摆出来（ShowInBounds），那层空窗口会把旧的主界面像素露出来。
        IsVisible = false;
        try
        {
            DesktopNative.ShowWindow(_hostHandle, DesktopNative.SW_HIDE);
        }
        catch (Exception ex)
        {
            Log("hide host failed: " + ex.Message);
            _awaitingFirstPaint = false;
        }
    }

    /// <summary>网页已经能画出东西了：把原生子窗口放出来，并补一次尺寸对齐。</summary>
    private void RevealAfterFirstPaint()
    {
        if (!_awaitingFirstPaint) return;
        _awaitingFirstPaint = false;
        Log("reveal page");
        // 放出来：Avalonia 的 NativeControlHost 看到控件可见后才会把原生宿主窗口定位并摆到网页位置
        IsVisible = true;
        if (_hostHandle == nint.Zero || _hostHandle == InvalidHandle) return;
        try
        {
            DesktopNative.ShowWindow(_hostHandle, DesktopNative.SW_SHOWNOACTIVATE);
            // 藏过一阵再露面，让 WebView2 自己把可见性重新走一遍，避免它以为画面还在后台
            if (_controller is not null) _controller.IsVisible = true;
        }
        catch (Exception ex)
        {
            Log("reveal host failed: " + ex.Message);
        }

        UpdateBounds();
    }

    private async Task RevealFallbackAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        RevealAfterFirstPaint();
    }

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
            // 网页首帧之前先铺窗口底色（不是白底，启动不闪）；它同时是圆角外那一小块的原生兜底，
            // 网页侧 clip-path 裁掉的部分如果露出来，看到的就是这个颜色，跟卡片接成一片。
            ApplySurfaceColor(controller);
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
                // 页面能发消息说明脚本跑起来了、遮罩也画上了，这时候露出来不会看到空白
                RevealAfterFirstPaint();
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
                // 文档齐了也是一次可以露面的时机（万一路径上收不到消息）
                if (args.IsSuccess) RevealAfterFirstPaint();
                // 文档创建时那次注入拿不到 DOM 也没关系，这里 DOM 一定齐了，补上并记录结果
                _ = ApplyPageEdgeAsync();
            };

            // 每次文档创建都先把圆角样式插进去，页面自己的脚本跑之前就位
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageEdgeScript);

            _controller = controller;
            _core = core;
            IsAvailable = true;
            UpdateBounds();
            var hostSize = HostSize();
            Log($"bounds={hostSize.Width:0}x{hostSize.Height:0} scale={_topLevel?.RenderScaling ?? 0:0.00}");

            if (!string.IsNullOrWhiteSpace(InitialUrl)) core.Navigate(InitialUrl);
            // 兜底：真收不到任何信号（页面报错、脚本没跑起来）也别一直藏着，八秒后照常显示
            _ = RevealFallbackAsync();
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
#elif MHH_MACWEBVIEW
    /// <summary>
    /// macOS：在 Avalonia 给的宿主 NSView 上挂一层 WKWebView（见 MacOsWebView）。
    /// 桥接脚本和底边接色脚本都在文档创建时注入；页面发来第一条消息或导航完成后再露面。
    /// </summary>
    private void InitializeMac(nint nsView)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(AssetsDirectory) || !File.Exists(Path.Combine(AssetsDirectory, "index.html")))
            {
                Log($"assets missing: dir={AssetsDirectory}");
                Failed?.Invoke(this, "3D 页面文件不完整，请重新安装或更新软件。");
                return;
            }

            Log($"mac init start: assets={AssetsDirectory}");
            _mac = new MacOsWebView(
                nsView,
                AssetsDirectory,
                VirtualHost,
                MacOsWebView.BridgeScript,
                PageEdgeScript,
                Math.Max(1, Bounds.Width),
                Math.Max(1, Bounds.Height),
                json =>
                {
                    RevealAfterFirstPaint();
                    MessageReceived?.Invoke(this, json);
                },
                () =>
                {
                    Log("mac navigation ok");
                    RevealAfterFirstPaint();
                },
                message =>
                {
                    Log("mac navigation failed: " + message);
                    Failed?.Invoke(this, "3D 页面加载失败：" + message);
                });

            if (_disposed)
            {
                _mac.Dispose();
                _mac = null;
                return;
            }

            _awaitingFirstPaint = true;
            _mac.SetHidden(true);
            _mac.SetSurfaceColor(_surfaceNight ? FloorPlanWebBackdrop.BandNight : FloorPlanWebBackdrop.BandDay);
            IsAvailable = true;
            UpdateBounds();
            Log($"bounds={Bounds.Width:0}x{Bounds.Height:0} scale={_topLevel?.RenderScaling ?? 0:0.00}");

            if (!string.IsNullOrWhiteSpace(InitialUrl)) _mac.Navigate(InitialUrl);
            // 兜底：真收不到任何信号（页面报错、脚本没跑起来）也别一直藏着，八秒后照常显示
            _ = RevealMacFallbackAsync();
            Ready?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log("mac init failed: " + ex);
            Failed?.Invoke(this, $"3D 页面启动失败：{ex.Message}");
        }
    }

    /// <summary>网页已经能画出东西了：把 WKWebView 放出来，并补一次尺寸对齐。</summary>
    private void RevealAfterFirstPaint()
    {
        if (!_awaitingFirstPaint) return;
        _awaitingFirstPaint = false;
        Log("reveal page");
        _mac?.SetHidden(false);
        UpdateBounds();
    }

    private async Task RevealMacFallbackAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        RevealAfterFirstPaint();
    }
#endif
}
