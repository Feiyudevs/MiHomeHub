// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using MiHomeHub.Services;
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

    /// <summary>
    /// 窗口底色是否按夜晚来取。它有两个作用：网页首帧前不闪白；
    /// 以及网页把底边两角 clip-path 裁掉之后，露出来的那块由它兜住（跟着主题走）。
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
#endif
        }
    }

#if MHH_WEBVIEW
    /// <summary>把窗口底色写成卡片背景色（白天 #E6EAF1 / 夜晚 #07080C）。</summary>
    private void ApplySurfaceColor(CoreWebView2Controller? controller)
    {
        if (controller is null) return;
        try
        {
            controller.DefaultBackgroundColor = _surfaceNight
                ? System.Drawing.Color.FromArgb(255, 7, 8, 12)
                : System.Drawing.Color.FromArgb(255, 230, 234, 241);
        }
        catch
        {
            // 运行库太老没有这个属性：只是兜底色不准，不影响页面
        }
    }
#endif

    private bool _surfaceNight = true;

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

    private void UpdateBounds()
    {
#if MHH_WEBVIEW
        var scale = _topLevel?.RenderScaling ?? 1.0;
        if (scale <= 0) scale = 1.0;
        var width = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(Bounds.Height * scale));

        if (_controller is not null)
        {
            _controller.RasterizationScale = scale;
            _controller.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
        }

        if (!_loggedGeometry)
        {
            _loggedGeometry = true;
            Log($"geometry: hwnd={width}x{height}px dip={Bounds.Width:0}x{Bounds.Height:0} " +
                $"at={Origin()} window={_topLevel?.ClientSize.Width:0}x{_topLevel?.ClientSize.Height:0} " +
                $"card={CardGeometry()}");
        }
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
        var card = window.FindControl<Border>("RootSurface");
        if (card is null) return "?";
        var p = card.TranslatePoint(new Point(0, 0), window);
        return $"{card.Bounds.Width:0}x{card.Bounds.Height:0} at=({p?.X:0},{p?.Y:0}) r={card.CornerRadius.TopLeft:0}";
    }
#endif

#if MHH_WEBVIEW
    /// <summary>
    /// 底边两个圆角交给网页自己裁。
    ///
    /// 走过一次弯路：给 WebView2 的宿主窗口和网页子窗口 SetWindowRgn，形状是裁出来了，
    /// 但在合成过的父窗口下面，区域挖出来的是个洞 —— 洞的位置没人重绘，底部两角变成
    /// 黑色直角，边缘还是 1 位掩膜的台阶。原生窗口这条路走不通。
    /// 改成网页侧 clip-path：网页渲染器自己带抗锯齿，圆角由它画。每层都单独裁一遍 ——
    /// 3D 画面是 position:fixed 的 canvas，只靠 body 上的 clip-path 不一定管得住它。
    /// 圆角外面那一小块由 html 底色兜住，必须和窗口底色一致（白天 #E6EAF1 / 夜晚 #07080C，
    /// 也就是 BgBrush），否则那一小块会变成一个突兀的深色方块，看着还是直角。
    /// 注入走两条路：文档创建时先塞一次（避免闪），导航完成后再执行一次兜底。
    /// </summary>
    private const string PageCornerStyle = """
        (function () {
          try {
            var install = function (tries) {
              if (document.getElementById('mhh-corner')) return;
              var host = document.head || document.documentElement;
              if (!host) {
                if (tries > 0) setTimeout(function () { install(tries - 1); }, 4);
                return;
              }
              // 网页窗口内缩了 1px 让出窗体描边，圆心正好落在卡片内层圆角（19）上，所以网页也取 19。
              var clip = 'inset(0 round 0 0 19px 19px)';
              var style = document.createElement('style');
              style.id = 'mhh-corner';
              // 两层保险：
              //  1) clip-path 把 body / #app / #stage / 蒙层一起裁成下圆角（自带 8bit 抗锯齿）；
              //  2) 两个 19px 的固定角罩盖住圆角外那块——页面布局若有横向溢出、或者 WebGL 画布
              //     自己合成到外面去，clip 会失效，但角罩锚在视口上，永远盖得住。
              style.textContent = 'html{--mhh-fill:#E6EAF1;background:#E6EAF1!important}'
                + 'html[data-mhh-night]{--mhh-fill:#07080C;background:#07080C!important}'
                + 'body,#app,#stage,#loading,.vignette,.device-overlay{clip-path:' + clip + '}'
                + 'html::before,html::after{content:"";position:fixed;bottom:0;width:19px;height:19px;'
                + 'z-index:2147483647;pointer-events:none}'
                + 'html::before{left:0;background:radial-gradient(circle at 100% 0,transparent 18.5px,var(--mhh-fill) 19px)}'
                + 'html::after{right:0;background:radial-gradient(circle at 0 0,transparent 18.5px,var(--mhh-fill) 19px)}';
              host.appendChild(style);

              // 网页主题挂在 body[data-theme] 上：跟着它把 html 底色换成对应的窗口底色。
              // 必须 !important（而且用行内 !important）：index.html 自己也写了一条
              // html{background:#05070d}，我们的样式是在文档创建时抢先插进去的、排在它前面，
              // 不带 !important 就会被那条深色盖掉——圆角外面那块又变回深色方块。
              var sync = function () {
                var root = document.documentElement;
                var night = document.body && document.body.getAttribute('data-theme') === 'night';
                if (night) root.setAttribute('data-mhh-night', '');
                else root.removeAttribute('data-mhh-night');
                root.style.setProperty('background', night ? '#07080C' : '#E6EAF1', 'important');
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

            // 诊断：不管样式是不是已经插过，都把关键元素的实测几何 / 裁切 / 底色报回日志。
            var report = function () {
              var sel = ['body', '#app', '#stage', '#loading', '.vignette', '.device-overlay'];
              var parts = sel.map(function (s) {
                var e = document.querySelector(s);
                if (!e) return s + ':-';
                var r = e.getBoundingClientRect(), cs = getComputedStyle(e);
                return s + ' ' + Math.round(r.width) + 'x' + Math.round(r.height) + '@' + Math.round(r.x) + ',' + Math.round(r.y)
                  + ' clip=' + cs.clipPath + ' bg=' + cs.backgroundColor;
              });
              var h = getComputedStyle(document.documentElement);
              var st = document.getElementById('mhh-corner');
              var rules = st && st.sheet ? st.sheet.cssRules.length : -1;
              return 'vw=' + window.innerWidth + 'x' + window.innerHeight
                + ' htmlBg=' + h.backgroundColor + ' rules=' + rules
                + ' | ' + parts.join(' | ');
            };
            return report();
          } catch (e) { return 'err:' + e; }
        })();
        """;

    /// <summary>导航完成后补一遍圆角样式，顺手把结果写进日志（拿不到就等于没生效）。</summary>
    private async Task ApplyPageCornerAsync()
    {
        if (_core is null) return;
        try
        {
            var result = await _core.ExecuteScriptAsync(PageCornerStyle);
            Log($"corner style: {result}");
        }
        catch (Exception ex)
        {
            Log("corner style failed: " + ex.Message);
        }
    }
#endif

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
                // 文档创建时那次注入拿不到 DOM 也没关系，这里 DOM 一定齐了，补上并记录结果
                _ = ApplyPageCornerAsync();
            };

            // 每次文档创建都先把圆角样式插进去，页面自己的脚本跑之前就位
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageCornerStyle);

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
