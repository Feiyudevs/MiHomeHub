// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Media;

namespace MiHomeHub.Services.MacOS;

/// <summary>
/// macOS 的 3D 户型网页宿主：纯托管 P/Invoke + objc runtime 调 WebKit（不引新 NuGet、不写原生代码）。
///
/// <para>
/// 对应 Windows 侧 <c>Controls/WebViewHost.cs</c> 里的 WebView2 那一套，能力对齐：
/// <list type="bullet">
/// <item>用 <c>WKURLSchemeHandler</c> 注册私有协议 <c>mhh://</c>，把 <c>mhh://虚主机/路径</c>
/// 直接映射到解压后的网页目录。不用 <c>loadFileURL</c>：file:// 下 ES 模块和 fetch 会被
/// 跨域策略挡掉（Vite 产物是 type=module + 动态 import + fetch 户型 JSON）。</item>
/// <item>网页里的 <c>chrome.webview.postMessage</c> 由注入的桥接脚本转发到
/// <c>WKScriptMessageHandler</c>；宿主发消息走 <c>evaluateJavaScript</c> 调 <c>window.__mhhReceive</c>。</item>
/// <item><c>WKNavigationDelegate</c> 通知导航完成 / 失败，给宿主做「首帧后露面」与兜底提示。</item>
/// </list>
/// 全部 WebKit / AppKit 类都在运行时按字符串取，WebKit 框架用 dlopen 现加载，
/// 所以 Windows 上编译这份文件也没问题（只是永远不执行）。
/// </para>
/// </summary>
internal sealed class MacOsWebView : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string WebKitFramework = "/System/Library/Frameworks/WebKit.framework/WebKit";

    private const string SchemeHandlerClass = "MhhWebViewSchemeHandler";
    private const string ScriptHandlerClass = "MhhWebViewScriptMessageHandler";
    private const string NavigationDelegateClass = "MhhWebViewNavigationDelegate";

    /// <summary>网页要用的自定义协议；与 Windows 侧 https://虚主机 的路径形态一致。</summary>
    public const string Scheme = "mhh";

    /// <summary>WKScriptMessageHandler 注册名，桥接脚本里按这个名字发消息。</summary>
    private const string BridgeName = "mhhBridge";

    /// <summary>OBJC_ASSOCIATION_ASSIGN：关联值只是 GCHandle 指针，不参与 objc 引用计数。</summary>
    private const nint AssociationAssign = 0;

    /// <summary>
    /// 文档创建时注入的桥接脚本：把页面用的 chrome.webview（WebView2 的一套接口）
    /// 接到 WKWebView 的 messageHandlers 上；宿主发消息走 window.__mhhReceive。
    /// </summary>
    public const string BridgeScript = """
        (function () {
          var listeners = [];
          window.__mhhReceive = function (json) {
            var data;
            try { data = JSON.parse(json); } catch (e) { data = json; }
            var event = { data: data };
            for (var i = 0; i < listeners.length; i++) {
              try { listeners[i](event); } catch (e) {}
            }
          };
          var bridge = {
            postMessage: function (message) {
              try {
                window.webkit.messageHandlers.mhhBridge.postMessage(JSON.stringify(message));
              } catch (e) {}
            },
            addEventListener: function (type, handler) {
              if (type === 'message' && typeof handler === 'function') listeners.push(handler);
            },
            removeEventListener: function (type, handler) {
              if (type !== 'message') return;
              var index = listeners.indexOf(handler);
              if (index >= 0) listeners.splice(index, 1);
            }
          };
          window.chrome = window.chrome || {};
          window.chrome.webview = bridge;
        })();
        """;

    private readonly string _assetsDirectory;
    private readonly string _virtualHost;
    private readonly Action<string>? _onMessage;
    private readonly Action? _onNavigated;
    private readonly Action<string>? _onFailed;

    private nint _webView;
    private nint _config;
    private nint _contentController;
    private nint _schemeHandler;
    private nint _scriptHandler;
    private nint _navigationDelegate;
    private bool _disposed;

    /// <summary>挂在原生对象上的 GCHandle（Normal 根引用），Dispose 时统一释放。</summary>
    private readonly List<GCHandle> _ownerHandles = new();

    private static readonly nint OwnerKey = Marshal.AllocHGlobal(1);

    // ─────────────────────────────── P/Invoke ───────────────────────────────

    [DllImport(LibSystem, EntryPoint = "dlopen")]
    private static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_getProtocol")]
    private static extern nint objc_getProtocol([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")]
    private static extern nint objc_allocateClassPair(
        nint superClass,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        nint extraBytes);

    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static extern void objc_registerClassPair(nint cls);

    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern byte class_addMethod(
        nint cls,
        nint sel,
        nint imp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(ObjC, EntryPoint = "class_addProtocol")]
    private static extern byte class_addProtocol(nint cls, nint protocol);

    [DllImport(ObjC, EntryPoint = "objc_setAssociatedObject")]
    private static extern void objc_setAssociatedObject(nint obj, nint key, nint value, nint policy);

    [DllImport(ObjC, EntryPoint = "objc_getAssociatedObject")]
    private static extern nint objc_getAssociatedObject(nint obj, nint key);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr(nint self, nint sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_ptr(nint self, nint sel, nint a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_cstr(nint self, nint sel, nint utf8);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_ptr_long_bool(nint self, nint sel, nint a, long b, byte c);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_ptr_long_ptr(nint self, nint sel, nint a, long b, nint c);

    /// <summary>initWithURL:MIMEType:expectedContentLength:textEncodingName:（两个对象指针 + 长度 + 编码）。</summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_2ptr_long_ptr(nint self, nint sel, nint a, nint b, long c, nint d);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_ptr_4double(nint self, nint sel, double a, double b, double c, double d);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint msg_rect_ptr(nint self, nint sel, CGRect frame, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void(nint self, nint sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void_ptr(nint self, nint sel, nint a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void_2ptr(nint self, nint sel, nint a, nint b);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void_long(nint self, nint sel, long a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void_bool(nint self, nint sel, byte a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void msg_void_rect(nint self, nint sel, CGRect frame);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte msg_bool_ptr(nint self, nint sel, nint a);

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

    // ─────────────────────────────── 类注册 ───────────────────────────────

    private static readonly object ClassLock = new();
    private static bool _classesReady;

    private static nint Sel(string name) => sel_registerName(name);

    /// <summary>
    /// 注册三个运行时子类：协议处理器、脚本消息处理器、导航代理。
    /// WebKit 框架先 dlopen 进来，否则 objc_getClass("WKWebView") 拿不到类。
    /// </summary>
    private static bool EnsureClasses()
    {
        lock (ClassLock)
        {
            if (_classesReady) return true;

            if (objc_getClass("WKWebView") == nint.Zero)
            {
                // RTLD_NOW(2) | RTLD_GLOBAL(8)
                dlopen(WebKitFramework, 2 | 8);
            }

            var nsObject = objc_getClass("NSObject");
            if (nsObject == nint.Zero || objc_getClass("WKWebView") == nint.Zero) return false;

            unsafe
            {
                var schemeCls = RegisterObjCClass(nsObject, SchemeHandlerClass, "WKURLSchemeHandler", new[]
                {
                    ("webView:startURLSchemeTask:", "v@:@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnStartUrlSchemeTask),
                    ("webView:stopURLSchemeTask:", "v@:@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnStopUrlSchemeTask),
                });
                var scriptCls = RegisterObjCClass(nsObject, ScriptHandlerClass, "WKScriptMessageHandler", new[]
                {
                    ("userContentController:didReceiveScriptMessage:", "v@:@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnDidReceiveScriptMessage),
                });
                var navCls = RegisterObjCClass(nsObject, NavigationDelegateClass, "WKNavigationDelegate", new[]
                {
                    ("webView:didFinishNavigation:", "v@:@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnDidFinishNavigation),
                    ("webView:didFailNavigation:withError:", "v@:@@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnDidFailNavigation),
                    ("webView:didFailProvisionalNavigation:withError:", "v@:@@@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnDidFailNavigation),
                    ("webViewWebContentProcessDidTerminate:", "v@:@",
                        (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnWebContentTerminated),
                });

                if (schemeCls == nint.Zero || scriptCls == nint.Zero || navCls == nint.Zero) return false;
            }

            _classesReady = true;
            return true;
        }
    }

    private static nint RegisterObjCClass(
        nint superClass,
        string name,
        string protocolName,
        (string Selector, string Types, nint Imp)[] methods)
    {
        var cls = objc_getClass(name);
        if (cls != nint.Zero) return cls;

        cls = objc_allocateClassPair(superClass, name, nint.Zero);
        if (cls == nint.Zero) return nint.Zero;

        var protocol = objc_getProtocol(protocolName);
        if (protocol != nint.Zero) class_addProtocol(cls, protocol);

        foreach (var (selector, types, imp) in methods)
            class_addMethod(cls, sel_registerName(selector), imp, types);

        objc_registerClassPair(cls);
        return cls;
    }

    // ─────────────────────────────── 原生回调 ───────────────────────────────

    private static MacOsWebView? OwnerFrom(nint obj)
    {
        var ptr = objc_getAssociatedObject(obj, OwnerKey);
        if (ptr == nint.Zero) return null;
        return GCHandle.FromIntPtr(ptr).Target as MacOsWebView;
    }

    private void AttachOwner(nint obj)
    {
        var handle = GCHandle.Alloc(this, GCHandleType.Normal);
        _ownerHandles.Add(handle);
        objc_setAssociatedObject(obj, OwnerKey, GCHandle.ToIntPtr(handle), AssociationAssign);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnStartUrlSchemeTask(nint self, nint cmd, nint webView, nint task)
    {
        try
        {
            OwnerFrom(self)?.HandleSchemeTask(task);
        }
        catch
        {
            // 原生回调里绝不把托管异常抛回 WebKit
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnStopUrlSchemeTask(nint self, nint cmd, nint webView, nint task)
    {
        // 走的是同步应答，任务被取消时没有挂起资源要收
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDidReceiveScriptMessage(nint self, nint cmd, nint contentController, nint message)
    {
        try
        {
            var owner = OwnerFrom(self);
            if (owner is null || message == nint.Zero) return;
            var body = msg_ptr(message, Sel("body"));
            var text = NsStringToManaged(body);
            if (!string.IsNullOrEmpty(text)) owner._onMessage?.Invoke(text!);
        }
        catch
        {
            // 原生回调里绝不把托管异常抛回 WebKit
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDidFinishNavigation(nint self, nint cmd, nint webView, nint navigation)
    {
        try
        {
            var owner = OwnerFrom(self);
            if (owner is null || owner._disposed) return;
            owner._onNavigated?.Invoke();
        }
        catch
        {
            // 原生回调里绝不把托管异常抛回 WebKit
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDidFailNavigation(
        nint self,
        nint cmd,
        nint webView,
        nint navigation,
        nint error)
    {
        try
        {
            var owner = OwnerFrom(self);
            if (owner is null || owner._disposed) return;
            var description = error != nint.Zero
                ? NsStringToManaged(msg_ptr(error, Sel("localizedDescription")))
                : null;
            owner._onFailed?.Invoke(description ?? "3D 页面加载失败");
        }
        catch
        {
            // 原生回调里绝不把托管异常抛回 WebKit
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnWebContentTerminated(nint self, nint cmd, nint webView)
    {
        try
        {
            var owner = OwnerFrom(self);
            if (owner is null || owner._disposed) return;
            owner._onFailed?.Invoke("3D 页面进程意外退出，请重新打开。");
        }
        catch
        {
            // 原生回调里绝不把托管异常抛回 WebKit
        }
    }

    // ─────────────────────────────── 生命周期 ───────────────────────────────

    public MacOsWebView(
        nint hostView,
        string assetsDirectory,
        string virtualHost,
        string bridgeScript,
        string? edgeScript,
        double width,
        double height,
        Action<string> onMessage,
        Action onNavigated,
        Action<string> onFailed)
    {
        if (!EnsureClasses())
            throw new InvalidOperationException("系统缺少 WebKit 组件，无法显示 3D 视图。");

        var configClass = objc_getClass("WKWebViewConfiguration");
        var controllerClass = objc_getClass("WKUserContentController");
        var webViewClass = objc_getClass("WKWebView");
        var userScriptClass = objc_getClass("WKUserScript");
        var schemeCls = objc_getClass(SchemeHandlerClass);
        var scriptCls = objc_getClass(ScriptHandlerClass);
        var navCls = objc_getClass(NavigationDelegateClass);
        if (hostView == nint.Zero ||
            configClass == nint.Zero ||
            controllerClass == nint.Zero ||
            webViewClass == nint.Zero ||
            userScriptClass == nint.Zero ||
            schemeCls == nint.Zero ||
            scriptCls == nint.Zero ||
            navCls == nint.Zero)
        {
            throw new InvalidOperationException("系统缺少 WebKit 组件，无法显示 3D 视图。");
        }

        _assetsDirectory = assetsDirectory;
        _virtualHost = virtualHost;
        _onMessage = onMessage;
        _onNavigated = onNavigated;
        _onFailed = onFailed;

        _config = NewObject(configClass);
        var contentController = NewObject(controllerClass);
        _contentController = contentController;
        if (_config == nint.Zero || contentController == nint.Zero)
            throw new InvalidOperationException("WebKit 初始化失败。");

        _schemeHandler = NewObject(schemeCls);
        AttachOwner(_schemeHandler);
        if (_schemeHandler == nint.Zero) throw new InvalidOperationException("WebKit 初始化失败。");
        msg_void_2ptr(_config, Sel("setURLSchemeHandler:forURLScheme:"), _schemeHandler, MakeNsString(Scheme));

        _scriptHandler = NewObject(scriptCls);
        AttachOwner(_scriptHandler);
        if (_scriptHandler == nint.Zero) throw new InvalidOperationException("WebKit 初始化失败。");
        msg_void_2ptr(contentController, Sel("addScriptMessageHandler:name:"), _scriptHandler, MakeNsString(BridgeName));

        AddUserScript(contentController, userScriptClass, bridgeScript);
        if (!string.IsNullOrEmpty(edgeScript))
            AddUserScript(contentController, userScriptClass, edgeScript!);

        msg_void_ptr(_config, Sel("setUserContentController:"), contentController);

        var frame = new CGRect
        {
            X = 0,
            Y = 0,
            Width = Math.Max(1, width),
            Height = Math.Max(1, height),
        };
        var alloc = msg_ptr(webViewClass, Sel("alloc"));
        _webView = msg_rect_ptr(alloc, Sel("initWithFrame:configuration:"), frame, _config);
        if (_webView == nint.Zero) throw new InvalidOperationException("WebKit 初始化失败。");

        // 宽高随宿主视图伸缩（NSViewWidthSizable | NSViewHeightSizable）
        msg_void_long(_webView, Sel("setAutoresizingMask:"), 2 | 16);
        // 页面自己处理滚轮缩放 / 拖拽，不让 WKWebView 的放大手势抢走
        msg_void_bool(_webView, Sel("setAllowsMagnification:"), 0);

        _navigationDelegate = NewObject(navCls);
        AttachOwner(_navigationDelegate);
        if (_navigationDelegate != nint.Zero)
            msg_void_ptr(_webView, Sel("setNavigationDelegate:"), _navigationDelegate);

        msg_void_ptr(hostView, Sel("addSubview:"), _webView);
    }

    private static void AddUserScript(nint contentController, nint userScriptClass, string source)
    {
        var alloc = msg_ptr(userScriptClass, Sel("alloc"));
        // WKUserScriptInjectionTimeAtDocumentStart = 0，forMainFrameOnly = YES
        var script = msg_ptr_ptr_long_bool(
            alloc,
            Sel("initWithSource:injectionTime:forMainFrameOnly:"),
            MakeNsString(source),
            0,
            1);
        if (script == nint.Zero) return;
        msg_void_ptr(contentController, Sel("addUserScript:"), script);
        msg_void(script, Sel("release"));
    }

    private static nint NewObject(nint cls)
    {
        if (cls == nint.Zero) return nint.Zero;
        var alloc = msg_ptr(cls, Sel("alloc"));
        if (alloc == nint.Zero) return nint.Zero;
        return msg_ptr(alloc, Sel("init"));
    }

    // ─────────────────────────────── 宿主接口 ───────────────────────────────

    /// <summary>导航到一个与 Windows 侧同形的地址（https://虚主机/… 会改写成 mhh://虚主机/…）。</summary>
    public void Navigate(string url)
    {
        if (_disposed || _webView == nint.Zero || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var target = RewriteUrl(url);
            var nsUrl = msg_ptr_ptr(objc_getClass("NSURL"), Sel("URLWithString:"), MakeNsString(target));
            if (nsUrl == nint.Zero) return;
            var request = msg_ptr_ptr(objc_getClass("NSURLRequest"), Sel("requestWithURL:"), nsUrl);
            if (request == nint.Zero) return;
            _ = msg_ptr_ptr(_webView, Sel("loadRequest:"), request);
        }
        catch
        {
            // 地址不合法时让页面停在原处，下一次重载会再试
        }
    }

    /// <summary>给网页发一条 JSON 消息：调用注入脚本里的分发函数。</summary>
    public void PostJson(string json)
    {
        if (_disposed || _webView == nint.Zero) return;
        try
        {
            var script = "window.__mhhReceive&&window.__mhhReceive(" + JsonSerializer.Serialize(json) + ");";
            var js = MakeNsString(script);
            msg_void_2ptr(_webView, Sel("evaluateJavaScript:completionHandler:"), js, nint.Zero);
        }
        catch
        {
            // 页面正在跳转时调用会失败，下一轮状态会重新对齐
        }
    }

    /// <summary>同步 WKWebView 尺寸（点，与 Avalonia DIP 一致）。</summary>
    public void SetFrame(double width, double height)
    {
        if (_disposed || _webView == nint.Zero) return;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1) return;
        try
        {
            msg_void_rect(_webView, Sel("setFrame:"), new CGRect { X = 0, Y = 0, Width = width, Height = height });
        }
        catch
        {
            // 窗口正在销毁，下一轮尺寸变化还会再对一次
        }
    }

    /// <summary>首帧前藏起原生视图，露出时再显示（对应 Windows 侧 ShowWindow 隐藏 HWND）。</summary>
    public void SetHidden(bool hidden)
    {
        if (_disposed || _webView == nint.Zero) return;
        try
        {
            msg_void_bool(_webView, Sel("setHidden:"), hidden ? (byte)1 : (byte)0);
        }
        catch
        {
            // 销毁途中忽略
        }
    }

    /// <summary>网页底色兜底：首帧前不闪白，跟窗口底色走。</summary>
    public void SetSurfaceColor(Color color)
    {
        if (_disposed || _webView == nint.Zero) return;
        try
        {
            var selector = Sel("setUnderPageBackgroundColor:");
            if (msg_bool_ptr(_webView, Sel("respondsToSelector:"), selector) == 0) return;
            var nsColorClass = objc_getClass("NSColor");
            if (nsColorClass == nint.Zero) return;
            var nsColor = msg_ptr_4double(
                nsColorClass,
                Sel("colorWithSRGBRed:green:blue:alpha:"),
                color.R / 255.0,
                color.G / 255.0,
                color.B / 255.0,
                1.0);
            if (nsColor != nint.Zero) msg_void_ptr(_webView, selector, nsColor);
        }
        catch
        {
            // 老系统没有这个属性：只是兜底色不生效，不影响页面
        }
    }

    // ─────────────────────────────── 协议处理 ───────────────────────────────

    private void HandleSchemeTask(nint task)
    {
        if (_disposed || task == nint.Zero) return;

        var request = msg_ptr(task, Sel("request"));
        var url = request != nint.Zero ? msg_ptr(request, Sel("URL")) : nint.Zero;
        var urlText = url != nint.Zero ? NsStringToManaged(msg_ptr(url, Sel("absoluteString"))) : null;
        var file = urlText is null ? null : ResolveFile(urlText);
        if (file is null || !File.Exists(file))
        {
            FailTask(task, 1100); // NSURLErrorFileDoesNotExist
            return;
        }

        var dataClass = objc_getClass("NSData");
        var data = dataClass == nint.Zero ? nint.Zero : DataFromFile(dataClass, file);
        if (data == nint.Zero)
        {
            FailTask(task, 256); // NSURLErrorCannotOpenFile
            return;
        }

        var responseClass = objc_getClass("NSURLResponse");
        if (responseClass == nint.Zero)
        {
            FailTask(task, 1);
            return;
        }

        long length;
        try
        {
            length = new FileInfo(file).Length;
        }
        catch
        {
            // 文件刚好被删 / 无权限：按不存在处理
            FailTask(task, 1100);
            return;
        }

        var alloc = msg_ptr(responseClass, Sel("alloc"));
        var response = alloc == nint.Zero
            ? nint.Zero
            : msg_ptr_2ptr_long_ptr(
                alloc,
                Sel("initWithURL:MIMEType:expectedContentLength:textEncodingName:"),
                url,
                MakeNsString(MimeFor(file)),
                length,
                nint.Zero);
        if (response == nint.Zero)
        {
            FailTask(task, 1);
            return;
        }

        try
        {
            msg_void_ptr(task, Sel("didReceiveResponse:"), response);
            msg_void_ptr(task, Sel("didReceiveData:"), data);
            msg_void(task, Sel("didFinish"));
        }
        finally
        {
            msg_void(response, Sel("release"));
        }
    }

    private static nint DataFromFile(nint dataClass, string path)
    {
        // dataWithContentsOfFile: 要的是 NSString*，不是 UTF-8 C 字符串：
        // 传 char* 会被 _NSIsNSURL 当成对象指针读 → SIGSEGV
        var nsPath = MakeNsString(path);
        if (nsPath == nint.Zero) return nint.Zero;
        return msg_ptr_ptr(dataClass, Sel("dataWithContentsOfFile:"), nsPath);
    }

    private static void FailTask(nint task, long code)
    {
        try
        {
            var errorClass = objc_getClass("NSError");
            if (errorClass == nint.Zero) return;
            var error = msg_ptr_ptr_long_ptr(
                errorClass,
                Sel("errorWithDomain:code:userInfo:"),
                MakeNsString("MiHomeHubWebView"),
                code,
                nint.Zero);
            if (error != nint.Zero) msg_void_ptr(task, Sel("didFailWithError:"), error);
        }
        catch
        {
            // 任务可能已被取消，忽略
        }
    }

    /// <summary>把 mhh://虚主机/相对路径?query 映射回解压后的网页目录，越界路径一律拒绝。</summary>
    private string? ResolveFile(string absoluteUrl)
    {
        const string marker = "://";
        var schemeIdx = absoluteUrl.IndexOf(marker, StringComparison.Ordinal);
        if (schemeIdx < 0) return null;

        var rest = absoluteUrl[(schemeIdx + marker.Length)..];
        var slash = rest.IndexOf('/');
        var pathPart = slash < 0 ? "/" : rest[slash..];

        var cut = pathPart.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) pathPart = pathPart[..cut];

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(pathPart);
        }
        catch
        {
            return null;
        }

        var relative = decoded.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        if (relative.Length == 0) relative = "index.html";

        try
        {
            var root = Path.GetFullPath(_assetsDirectory);
            var full = Path.GetFullPath(Path.Combine(root, relative));
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(rootWithSep, StringComparison.Ordinal) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private string RewriteUrl(string url)
    {
        foreach (var scheme in new[] { "https://", "http://" })
        {
            var prefix = scheme + _virtualHost + "/";
            if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Scheme + "://" + _virtualHost + "/" + url[prefix.Length..];
        }
        return url;
    }

    private static string MimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html",
        ".js" or ".mjs" => "text/javascript",
        ".css" => "text/css",
        ".json" or ".map" => "application/json",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".wasm" => "application/wasm",
        _ => "application/octet-stream",
    };

    // ─────────────────────────────── 字符串工具 ───────────────────────────────

    private static nint MakeNsString(string text)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            var nsStringClass = objc_getClass("NSString");
            if (nsStringClass == nint.Zero) return nint.Zero;
            return msg_ptr_cstr(nsStringClass, Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static string? NsStringToManaged(nint nsString)
    {
        if (nsString == nint.Zero) return null;
        var utf8 = msg_ptr(nsString, Sel("UTF8String"));
        return utf8 == nint.Zero ? null : Marshal.PtrToStringUTF8(utf8);
    }

    // ─────────────────────────────── 销毁 ───────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_webView != nint.Zero)
            {
                msg_void_ptr(_webView, Sel("setNavigationDelegate:"), nint.Zero);
                msg_void(_webView, Sel("stopLoading"));
                msg_void(_webView, Sel("removeFromSuperview"));
            }

            if (_contentController != nint.Zero)
            {
                var name = MakeNsString(BridgeName);
                if (name != nint.Zero)
                    msg_void_ptr(_contentController, Sel("removeScriptMessageHandlerForName:"), name);
            }

            // alloc/init 得到的对象都持有 +1，这里逐个 release（委托属性是弱引用，不会重复释放）
            ReleaseIfAny(_webView);
            ReleaseIfAny(_navigationDelegate);
            ReleaseIfAny(_scriptHandler);
            ReleaseIfAny(_schemeHandler);
            ReleaseIfAny(_contentController);
            ReleaseIfAny(_config);
        }
        catch
        {
            // 销毁途中对象可能已被释放，忽略
        }

        _webView = nint.Zero;
        _navigationDelegate = nint.Zero;
        _scriptHandler = nint.Zero;
        _schemeHandler = nint.Zero;
        _contentController = nint.Zero;
        _config = nint.Zero;

        foreach (var handle in _ownerHandles)
        {
            if (handle.IsAllocated) handle.Free();
        }
        _ownerHandles.Clear();
    }

    private static void ReleaseIfAny(nint obj)
    {
        if (obj != nint.Zero) msg_void(obj, Sel("release"));
    }
}