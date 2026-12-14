using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// Split-toolbar mode (macOS, --split): the toolbar lives in its own native
/// WKWebView stacked above the page's WKWebView, the way a real browser keeps
/// its chrome outside the page. The page view is simply shorter, so every site
/// lays out below the bar with no shifting of fixed headers, 100vh bugs or
/// per-site fixes.
///
/// The bar view runs chrome.js with window.__BRAIN_ROLE='bar'. It talks to the
/// host through its own WKScriptMessageHandler ("brain") — the same
/// "brain:&lt;verb&gt;[:arg]" strings the page's window.external bridge carries —
/// and receives host pushes via evaluateJavaScript. Everything must run on the
/// main thread.
/// </summary>
internal static unsafe partial class WkBar
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    internal const double BarHeight = 46;

    [LibraryImport(LibObjC)]
    private static partial IntPtr objc_allocateClassPair(IntPtr superclass,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    [LibraryImport(LibObjC)]
    private static partial void objc_registerClassPair(IntPtr cls);

    [LibraryImport(LibObjC, EntryPoint = "class_addMethod")]
    private static partial byte ClassAddMethod(IntPtr cls, IntPtr sel, IntPtr imp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [LibraryImport(LibObjC, EntryPoint = "objc_getProtocol")]
    private static partial IntPtr GetProtocol([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [LibraryImport(LibObjC, EntryPoint = "class_addProtocol")]
    private static partial byte ClassAddProtocol(IntPtr cls, IntPtr proto);

    /// -[WKWebView initWithFrame:configuration:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendRectObj(IntPtr recv, IntPtr sel, MacWindow.CGRect rect, IntPtr obj);

    /// -[NSView addSubview:positioned:relativeTo:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendViewPosView(IntPtr recv, IntPtr sel, IntPtr view, nint pos, IntPtr rel);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MsgImp(IntPtr self, IntPtr sel, IntPtr controller, IntPtr message);

    // Rooted forever — the IMP must never be collected.
    private static readonly MsgImp _msgImp = OnMessage;

    private static IntPtr _bar;
    private static IntPtr _page;
    private static string _mode = "bar";

    /// <summary>Receives every "brain:..." command string the bar view posts.</summary>
    internal static Action<string>? OnBarMessage;

    internal static bool Exists => _bar != IntPtr.Zero;

    /// <summary>The bar's NSView (page views are stacked directly below it).</summary>
    internal static IntPtr BarView => _bar;

    private static void OnMessage(IntPtr self, IntPtr sel, IntPtr controller, IntPtr message)
    {
        try
        {
            if (!FromOwnDocument(message)) return;
            var body = ObjC.Send(message, ObjC.Sel("body"));
            if (body == IntPtr.Zero || !ObjC.IsKindOf(body, "NSString")) return;
            var s = ObjC.NsStringToString(body);
            if (!string.IsNullOrEmpty(s)) OnBarMessage?.Invoke(s);
        }
        catch { }
    }

    private static IntPtr NewHandler(string className = "BrAInBarHandler", MsgImp? imp = null)
    {
        var cls = objc_allocateClassPair(ObjC.GetClass("NSObject"), className, 0);
        if (cls == IntPtr.Zero) return IntPtr.Zero;
        ClassAddMethod(cls, ObjC.Sel("userContentController:didReceiveScriptMessage:"),
            Marshal.GetFunctionPointerForDelegate(imp ?? _msgImp), "v@:@@");
        var proto = GetProtocol("WKScriptMessageHandler");
        if (proto != IntPtr.Zero) ClassAddProtocol(cls, proto);
        objc_registerClassPair(cls);
        return ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
    }

    /// <summary>Creates the bar view, shrinks the page view below it and loads
    /// <paramref name="html"/>. <paramref name="script"/> is injected at document start.</summary>
    internal static bool Create(IntPtr nsWindow, string script, string html)
    {
        if (_bar != IntPtr.Zero || nsWindow == IntPtr.Zero) return _bar != IntPtr.Zero;
        var page = MacWindow.FindWebView(nsWindow);
        var content = ObjC.Send(nsWindow, ObjC.Sel("contentView"));
        if (page == IntPtr.Zero || content == IntPtr.Zero) return false;

        var cfg = ObjC.Send(ObjC.Send(ObjC.GetClass("WKWebViewConfiguration"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var ucc = ObjC.Send(ObjC.Send(ObjC.GetClass("WKUserContentController"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var handler = NewHandler();
        if (cfg == IntPtr.Zero || ucc == IntPtr.Zero || handler == IntPtr.Zero) return false;
        ObjC.Send(ucc, ObjC.Sel("addScriptMessageHandler:name:"), handler, ObjC.NsString("brain"));
        ObjC.Send(cfg, ObjC.Sel("setUserContentController:"), ucc);

        // chrome.js (+ the window.external shim it expects), document start
        var us = ObjC.SendStrIntBool(
            ObjC.Send(ObjC.GetClass("WKUserScript"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithSource:injectionTime:forMainFrameOnly:"),
            ObjC.NsString(script), 0, 1);
        if (us != IntPtr.Zero) ObjC.Send(ucc, ObjC.Sel("addUserScript:"), us);

        ChromeStore(cfg);
        var b = ObjC.SendRect(content, ObjC.Sel("bounds"));
        var frame = new MacWindow.CGRect { X = 0, Y = b.H - BarHeight, W = b.W, H = BarHeight };
        var wv = SendRectObj(ObjC.Send(ObjC.GetClass("WKWebView"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithFrame:configuration:"), frame, cfg);
        if (wv == IntPtr.Zero) return false;
        ObjC.Send(wv, ObjC.Sel("setNavigationDelegate:"), ChromeNav());

        // transparent: the page shows through while a popover is open
        var no = ObjC.Send(ObjC.GetClass("NSNumber"), ObjC.Sel("numberWithBool:"), IntPtr.Zero);
        ObjC.Send(wv, ObjC.Sel("setValue:forKey:"), no, ObjC.NsString("drawsBackground"));
        ObjC.SendNInt(wv, ObjC.Sel("setAutoresizingMask:"), 10); // width + stick to top
        SendViewPosView(content, ObjC.Sel("addSubview:positioned:relativeTo:"), wv, 1 /* NSWindowAbove */, page);

        _bar = wv;
        _page = page;
        WkTabs.SetBootstrap(page);
        _mode = "bar";
        Layout(nsWindow, "bar");

        var baseUrl = ObjC.Send(ObjC.GetClass("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NsString("https://brain-bar.invalid/"));
        ObjC.Send(wv, ObjC.Sel("loadHTMLString:baseURL:"), ObjC.NsString(html), baseUrl);
        Console.Error.WriteLine("[BrAIn] split: bar view created");
        return true;
    }

    /// <summary>Lays out the page view below the bar and sizes the bar:
    /// "bar" = 46pt strip, "full" = whole window (palette/menus), or a pixel
    /// height for small popovers that hang below the strip.</summary>
    internal static void Layout(IntPtr nsWindow, string? mode = null)
    {
        if (_bar == IntPtr.Zero || nsWindow == IntPtr.Zero) return;
        if (mode is not null) _mode = mode;
        var content = ObjC.Send(nsWindow, ObjC.Sel("contentView"));
        if (content == IntPtr.Zero) return;
        var b = ObjC.SendRect(content, ObjC.Sel("bounds"));
        if (b.W <= 0 || b.H <= BarHeight) return;

        // pages: a card below the strip, left of the side panel's card when it is open (see WkFrame)
        // (no-op resizes are skipped — each one re-lays-out a page)
        var sideW = SideWidth(b.W);
        WkTabs.ApplyFrame(WkFrame.PageRect(b, sideW));
        if (_side != IntPtr.Zero)
            ObjC.SendRectArg(_side, ObjC.Sel("setFrame:"), WkFrame.SideRect(b, sideW));

        var full = _mode == "full";
        double barH = BarHeight;
        if (full) barH = b.H;
        else if (double.TryParse(_mode, System.Globalization.NumberStyles.Float,
                     System.Globalization.CultureInfo.InvariantCulture, out var px))
            barH = Math.Clamp(px, BarHeight, b.H);
        ObjC.SendNInt(_bar, ObjC.Sel("setAutoresizingMask:"), full ? 18 : 10);
        ObjC.SendRectArg(_bar, ObjC.Sel("setFrame:"),
            new MacWindow.CGRect { X = 0, Y = b.H - barH, W = b.W, H = barH });
    }

    /// <summary>Runs JS in the bar view (host → bar pushes and commands).</summary>
    internal static void Eval(string js)
    {
        if (_bar == IntPtr.Zero) return;
        ObjC.Send(_bar, ObjC.Sel("evaluateJavaScript:completionHandler:"), ObjC.NsString(js), IntPtr.Zero);
    }

    internal static void FocusBar(IntPtr nsWindow)
    {
        if (_bar != IntPtr.Zero && nsWindow != IntPtr.Zero)
            ObjC.Send(nsWindow, ObjC.Sel("makeFirstResponder:"), _bar);
    }

    internal static void FocusPage(IntPtr nsWindow)
    {
        if (nsWindow == IntPtr.Zero) return;
        if (WkTabs.Active != IntPtr.Zero) { WkTabs.FocusActive(nsWindow); return; }
        if (_page != IntPtr.Zero)
            ObjC.Send(nsWindow, ObjC.Sel("makeFirstResponder:"), _page);
    }

    // ------------------------------------------------------------------ side panel

    internal const double SidePanelWidth = 400;
    private static IntPtr _side;
    private static bool _sideOpen;
    private static readonly MsgImp _sideImp = OnSideMsg;

    /// <summary>Receives every "brain:..." command string the side panel posts.</summary>
    internal static Action<string>? OnSideMessage;

    internal static bool SideExists => _side != IntPtr.Zero;
    internal static bool SideOpen => _sideOpen;

    /// <summary>Width the page area gives up to the panel (0 while it is closed or the window is tiny).</summary>
    internal static double SideWidth(double windowWidth)
        => _sideOpen && _side != IntPtr.Zero && windowWidth > SidePanelWidth + 320 ? SidePanelWidth : 0;

    private static void OnSideMsg(IntPtr self, IntPtr sel, IntPtr controller, IntPtr message)
    {
        try
        {
            if (!FromOwnDocument(message)) return;
            var body = ObjC.Send(message, ObjC.Sel("body"));
            if (body == IntPtr.Zero || !ObjC.IsKindOf(body, "NSString")) return;
            var s = ObjC.NsStringToString(body);
            if (!string.IsNullOrEmpty(s)) OnSideMessage?.Invoke(s);
        }
        catch { }
    }

    /// <summary>Creates the side panel (hidden) to the right of the page area and loads <paramref name="html"/> into it.</summary>
    internal static bool CreateSide(IntPtr nsWindow, string script, string html)
    {
        if (_side != IntPtr.Zero) return true;
        if (_bar == IntPtr.Zero || nsWindow == IntPtr.Zero) return false;
        var content = ObjC.Send(nsWindow, ObjC.Sel("contentView"));
        if (content == IntPtr.Zero) return false;

        var cfg = ObjC.Send(ObjC.Send(ObjC.GetClass("WKWebViewConfiguration"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var ucc = ObjC.Send(ObjC.Send(ObjC.GetClass("WKUserContentController"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var handler = NewHandler("BrAInSideHandler", _sideImp);
        if (cfg == IntPtr.Zero || ucc == IntPtr.Zero || handler == IntPtr.Zero) return false;
        ObjC.Send(ucc, ObjC.Sel("addScriptMessageHandler:name:"), handler, ObjC.NsString("brain"));
        ObjC.Send(cfg, ObjC.Sel("setUserContentController:"), ucc);
        var us = ObjC.SendStrIntBool(
            ObjC.Send(ObjC.GetClass("WKUserScript"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithSource:injectionTime:forMainFrameOnly:"),
            ObjC.NsString(script), 0, 1);
        if (us != IntPtr.Zero) ObjC.Send(ucc, ObjC.Sel("addUserScript:"), us);

        ChromeStore(cfg);
        var b = ObjC.SendRect(content, ObjC.Sel("bounds"));
        var frame = WkFrame.SideRect(b, Math.Min(SidePanelWidth, b.W));
        var wv = SendRectObj(ObjC.Send(ObjC.GetClass("WKWebView"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithFrame:configuration:"), frame, cfg);
        if (wv == IntPtr.Zero) return false;
        ObjC.Send(wv, ObjC.Sel("setNavigationDelegate:"), ChromeNav());
        WkFrame.Round(wv);
        ObjC.SendNInt(wv, ObjC.Sel("setAutoresizingMask:"), 17); // stick to the right edge, follow window height
        ObjC.SendNInt(wv, ObjC.Sel("setHidden:"), 1);
        // below the bar view so the bar's popovers still paint over the panel
        SendViewPosView(content, ObjC.Sel("addSubview:positioned:relativeTo:"), wv, -1 /* NSWindowBelow */, _bar);
        _side = wv;

        var baseUrl = ObjC.Send(ObjC.GetClass("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NsString("https://brain-side.invalid/"));
        ObjC.Send(wv, ObjC.Sel("loadHTMLString:baseURL:"), ObjC.NsString(html), baseUrl);
        return true;
    }

    /// <summary>Shows or hides the panel and re-lays-out the page area. Returns the new state.</summary>
    internal static bool SetSideOpen(IntPtr nsWindow, bool open)
    {
        if (_side == IntPtr.Zero) return false;
        _sideOpen = open;
        ObjC.SendNInt(_side, ObjC.Sel("setHidden:"), open ? 0 : 1);
        Layout(nsWindow);
        if (open) ObjC.Send(nsWindow, ObjC.Sel("makeFirstResponder:"), _side);
        else FocusPage(nsWindow);
        return _sideOpen;
    }

    internal static void EvalSide(string js)
    {
        if (_side == IntPtr.Zero) return;
        ObjC.Send(_side, ObjC.Sel("evaluateJavaScript:completionHandler:"), ObjC.NsString(js), IntPtr.Zero);
    }

    // ------------------------------------------------------------------ only BrAIn's own document

    /// <summary>The toolbar and side panel get a throwaway site-data store of their own: the favicons they show (private tabs' and other
    /// profiles' included) are never fetched through, or cached in, the main profile's store.</summary>
    private static void ChromeStore(IntPtr cfg)
    {
        try
        {
            var st = ObjC.Send(ObjC.GetClass("WKWebsiteDataStore"), ObjC.Sel("nonPersistentDataStore"));
            if (st != IntPtr.Zero) ObjC.Send(cfg, ObjC.Sel("setWebsiteDataStore:"), st);
        }
        catch { }
    }

    /// <summary>A message from the view's own top document (brain-bar.invalid / brain-side.invalid), not from a frame or another page.</summary>
    private static bool FromOwnDocument(IntPtr message)
    {
        try
        {
            var fi = ObjC.Send(message, ObjC.Sel("frameInfo"));
            if (fi == IntPtr.Zero) return true;
            if (ObjC.SendBoolRet(fi, ObjC.Sel("isMainFrame")) == 0) return false;
            var so = ObjC.Send(fi, ObjC.Sel("securityOrigin"));
            var host = so == IntPtr.Zero ? null : ObjC.NsStringToString(ObjC.Send(so, ObjC.Sel("host")));
            return host is "brain-bar.invalid" or "brain-side.invalid";
        }
        catch { return true; }
    }

    private static IntPtr _nav;

    /// <summary>Navigation delegate of the toolbar and side panel: everything they send is trusted (MessageTrust: fromBar), so a web page
    /// must never load in them — a link dropped on the toolbar, say, would otherwise become a page with every toolbar power. Their own
    /// document and blank or inline frames load; any other navigation is cancelled. (Kept for the app's lifetime: the property is weak.)</summary>
    private static IntPtr ChromeNav()
    {
        if (_nav != IntPtr.Zero) return _nav;
        var cls = objc_allocateClassPair(ObjC.GetClass("NSObject"), "BrAInChromeNav", 0);
        if (cls == IntPtr.Zero) return IntPtr.Zero;
        ClassAddMethod(cls, ObjC.Sel("webView:decidePolicyForNavigationAction:decisionHandler:"),
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnChromeDecide, "v@:@@?");
        var proto = GetProtocol("WKNavigationDelegate");
        if (proto != IntPtr.Zero) ClassAddProtocol(cls, proto);
        objc_registerClassPair(cls);
        _nav = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
        return _nav;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnChromeDecide(IntPtr self, IntPtr cmd, IntPtr webView, IntPtr action, IntPtr handler)
    {
        nint policy = 0; // WKNavigationActionPolicyCancel
        try
        {
            var req = ObjC.Send(action, ObjC.Sel("request"));
            var u = req == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(req, ObjC.Sel("URL"));
            var abs = u == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(u, ObjC.Sel("absoluteString"));
            var url = abs == IntPtr.Zero ? "" : ObjC.NsStringToString(abs) ?? "";
            var target = ObjC.Send(action, ObjC.Sel("targetFrame"));
            var main = target != IntPtr.Zero && ObjC.SendBoolRet(target, ObjC.Sel("isMainFrame")) != 0;
            if (target != IntPtr.Zero && (!main || OwnUrl(url))) policy = 1; // Allow
            else Console.Error.WriteLine("[BrAIn] the toolbar/side panel refused to load another document");
        }
        catch { }
        if (handler != IntPtr.Zero)
            ((delegate* unmanaged<IntPtr, nint, void>)Marshal.ReadIntPtr(handler, 16))(handler, policy);
    }

    private static bool OwnUrl(string url)
        => url.StartsWith("https://brain-bar.invalid/", StringComparison.Ordinal) || url.StartsWith("https://brain-side.invalid/", StringComparison.Ordinal)
           || url is "about:blank" or "about:srcdoc";
}
