using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// WKWebView download support, grafted onto the existing navigation delegate
/// class at runtime — Photino's NavigationDelegate only implements the
/// auth-challenge method, so class_addMethod adds our download methods to it
/// without touching anything else. If a future Photino grows these methods,
/// the originals chain through ours.
///
/// Flow: decidePolicyForNavigationResponse answers .download for attachment
/// or unrenderable responses → WebKit converts the load to a WKDownload and
/// calls didBecomeDownload → we set a WKDownloadDelegate (our own class) →
/// it picks a uniquified path in ~/Downloads and reports progress/finish.
///
/// Everything runs on the main thread (WebKit delegate callbacks) except the
/// progress poll, which reads NSProgress properties via InvokeOnUi.
/// </summary>
internal static partial class WkDownloads
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(LibObjC)]
    private static partial IntPtr objc_allocateClassPair(IntPtr superclass,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    [LibraryImport(LibObjC)]
    private static partial void objc_registerClassPair(IntPtr cls);

    [LibraryImport(LibObjC, EntryPoint = "class_addMethod")]
    private static partial byte ClassAddMethod(IntPtr cls, IntPtr sel, IntPtr imp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [LibraryImport(LibObjC)]
    private static partial IntPtr class_getMethodImplementation(IntPtr cls, IntPtr sel);

    [LibraryImport("/usr/lib/libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint getxattr(string path, string name, IntPtr value, nuint size, uint position, int options);
    [LibraryImport("/usr/lib/libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int setxattr(string path, string name, byte[] value, nuint size, uint position, int options);

    // IMP signatures — (id self, SEL _cmd, ...args)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecRespImp(IntPtr self, IntPtr sel, IntPtr wv, IntPtr resp, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BecameImp(IntPtr self, IntPtr sel, IntPtr wv, IntPtr mid, IntPtr dl);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestImp(IntPtr self, IntPtr sel, IntPtr dl, IntPtr resp, IntPtr name, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidDlImp(IntPtr self, IntPtr sel, IntPtr dl);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProcTermImp(IntPtr self, IntPtr sel, IntPtr wv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NavFailImp(IntPtr self, IntPtr sel, IntPtr wv, IntPtr nav, IntPtr err);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FailImp(IntPtr self, IntPtr sel, IntPtr dl, IntPtr err, IntPtr resume);

    // ObjC block invoke pointers: block layout has `invoke` at offset 16.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BlockPolicy(IntPtr block, nint policy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BlockUrl(IntPtr block, IntPtr url);

    // Rooted forever — the IMPs must never be collected.
    private static readonly DecRespImp _decResp = OnDecideResponse;
    private static readonly BecameImp _became = OnDidBecomeDownload;
    private static readonly DestImp _dest = OnDecideDestination;
    private static readonly VoidDlImp _didFinish = OnDownloadFinish;
    private static readonly FailImp _didFail = OnDownloadFail;
    private static readonly ProcTermImp _procTerm = OnProcessTerminated;
    private static readonly NavFailImp _navFail = OnNavFailed;
    private static readonly IntPtr _selProcTerm = ObjC.Sel("webViewWebContentProcessDidTerminate:");
    private static readonly IntPtr _selFailProv = ObjC.Sel("webView:didFailProvisionalNavigation:withError:");
    private static readonly IntPtr _selFailNav = ObjC.Sel("webView:didFailNavigation:withError:");
    private static IntPtr _origProcTerm, _origFailProv, _origFailNav;
    private static string? _retryUrl;
    private static long _retryAt;

    private static readonly IntPtr _selDecResp = ObjC.Sel("webView:decidePolicyForNavigationResponse:decisionHandler:");
    private static readonly IntPtr _selBecameR = ObjC.Sel("webView:navigationResponse:didBecomeDownload:");
    private static readonly IntPtr _selBecameA = ObjC.Sel("webView:navigationAction:didBecomeDownload:");

    private static Downloads? _mgr;
    private static BrowserController? _ctl;
    private static readonly Dictionary<IntPtr, Downloads.Item> _live = new();
    private static readonly HashSet<IntPtr> _patched = new();
    private static IntPtr _dlDelegate;   // shared WKDownloadDelegate instance
    private static IntPtr _origDecResp;  // pre-existing IMP to chain to, if any
    private static IntPtr _origBecameR;
    private static IntPtr _origBecameA;
    private static Timer? _poll;

    /// <summary>Called once per webview (driver Bind). Patches the current
    /// navigation delegate's class in place; installs a standalone delegate
    /// only if the webview has none.</summary>
    internal static void Install(IntPtr webview, BrowserController ctl)
    {
        _ctl = ctl;
        _mgr = ctl.Downloads;
#if BRAIN_TEST // the test window is behind whatever the person at this Mac is doing: let the page draw all the same
        if (ObjC.SendBool(webview, ObjC.Sel("respondsToSelector:"), ObjC.Sel("_setWindowOcclusionDetectionEnabled:")) != 0)
            ObjC.Send(webview, ObjC.Sel("_setWindowOcclusionDetectionEnabled:"), IntPtr.Zero);
#endif

        // The shared WKDownloadDelegate object (weak property — keep rooted).
        if (_dlDelegate == IntPtr.Zero)
            _dlDelegate = NewDlDelegate();

        var cur = ObjC.Send(webview, ObjC.Sel("navigationDelegate"));
        if (cur != IntPtr.Zero)
        {
            var cls = ObjC.Send(cur, ObjC.Sel("class"));
            PatchNavClass(cls);
            WkAuth.Install(cls); // HTTP authentication dialog (same delegate class, same re-assign below)
            // WKWebView snapshots respondsToSelector into its
            // _navigationDelegateMethods flags at setNavigationDelegate:
            // time — methods added to the class afterwards are invisible
            // until the delegate is re-assigned.
            ObjC.Send(webview, ObjC.Sel("setNavigationDelegate:"), cur);
        }
        else
        {
            // No delegate at all — install a standalone one.
            var cls = NewNavClass();
            WkAuth.Install(cls);
            var inst = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
            ObjC.Send(webview, ObjC.Sel("setNavigationDelegate:"), inst);
            ObjC.Send(inst, ObjC.Sel("retain")); // navigationDelegate is weak
        }
    }

    /// <summary>Adds our methods to a navigation-delegate class, chaining to
    /// original IMPs where they exist. Idempotent per class.</summary>
    private static void PatchNavClass(IntPtr cls)
    {
        if (cls == IntPtr.Zero) return;
        lock (_patched)
        {
            if (!_patched.Add(cls)) return;
        }

        _origDecResp = AddOrGet(cls, _selDecResp,
            Marshal.GetFunctionPointerForDelegate(_decResp), "v@:@@?");
        _origBecameR = AddOrGet(cls, _selBecameR,
            Marshal.GetFunctionPointerForDelegate(_became), "v@:@@@");
        _origBecameA = AddOrGet(cls, _selBecameA,
            Marshal.GetFunctionPointerForDelegate(_became), "v@:@@@");
        _origProcTerm = AddOrGet(cls, _selProcTerm,
            Marshal.GetFunctionPointerForDelegate(_procTerm), "v@:@");
        _origFailProv = AddOrGet(cls, _selFailProv,
            Marshal.GetFunctionPointerForDelegate(_navFail), "v@:@@@");
        _origFailNav = AddOrGet(cls, _selFailNav,
            Marshal.GetFunctionPointerForDelegate(_navFail), "v@:@@@");
    }

    /// <summary>class_addMethod; returns IntPtr.Zero on success, or the
    /// pre-existing IMP when the class already had the selector.</summary>
    private static IntPtr AddOrGet(IntPtr cls, IntPtr sel, IntPtr imp, string types)
    {
        return ClassAddMethod(cls, sel, imp, types) != 0
            ? IntPtr.Zero
            : class_getMethodImplementation(cls, sel);
    }

    private static IntPtr NewNavClass()
    {
        var cls = objc_allocateClassPair(ObjC.GetClass("NSObject"), "BrAInNavDl", 0);
        ClassAddMethod(cls, _selDecResp, Marshal.GetFunctionPointerForDelegate(_decResp), "v@:@@?");
        ClassAddMethod(cls, _selBecameR, Marshal.GetFunctionPointerForDelegate(_became), "v@:@@@");
        ClassAddMethod(cls, _selBecameA, Marshal.GetFunctionPointerForDelegate(_became), "v@:@@@");
        ClassAddMethod(cls, _selProcTerm, Marshal.GetFunctionPointerForDelegate(_procTerm), "v@:@");
        ClassAddMethod(cls, _selFailProv, Marshal.GetFunctionPointerForDelegate(_navFail), "v@:@@@");
        ClassAddMethod(cls, _selFailNav, Marshal.GetFunctionPointerForDelegate(_navFail), "v@:@@@");
        objc_registerClassPair(cls);
        return cls;
    }

    private static IntPtr NewDlDelegate()
    {
        var cls = objc_allocateClassPair(ObjC.GetClass("NSObject"), "BrAInDlDl", 0);
        ClassAddMethod(cls, ObjC.Sel("download:decideDestinationUsingResponse:suggestedFilename:completionHandler:"),
            Marshal.GetFunctionPointerForDelegate(_dest), "v@:@@@?");
        ClassAddMethod(cls, ObjC.Sel("downloadDidFinish:"),
            Marshal.GetFunctionPointerForDelegate(_didFinish), "v@:@");
        ClassAddMethod(cls, ObjC.Sel("download:didFailWithError:resumeData:"),
            Marshal.GetFunctionPointerForDelegate(_didFail), "v@:@@@");
        objc_registerClassPair(cls);
        var inst = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
        return ObjC.Send(inst, ObjC.Sel("retain"));
    }

    // ------------------------------------------------ delegate IMPs

    /// Response policy: download anything marked for attachment or that
    /// WebKit can't render; everything else defers to the original delegate
    /// (or plain allow when there is none).
    private static void OnDecideResponse(IntPtr self, IntPtr sel, IntPtr wv, IntPtr resp, IntPtr handler)
    {
        var download = false;
        try
        {
            var forAttach = BoolProp(resp, "isForAttachment") || BoolProp(resp, "forAttachment")
                            || IsAttachmentHeader(resp);
            var canShow = BoolProp(resp, "canShowMIMEType");
            var mime = ResponseMime(resp);
            // A web page must never turn into a download: a transient
            // "can't show" answer for an HTML main document used to leave a
            // blank view plus a stray .html in Downloads until the next reload.
            // Only an explicit Content-Disposition: attachment wins for HTML.
            var isHtml = mime is not null &&
                (mime.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                 mime.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase));
            // Only download what we positively know is a non-page file. A response
            // with no MIME type / URL at all (seen on the first navigation after
            // launch) is NOT a file — let WebKit handle it as a normal page load.
            download = forAttach || (!canShow && mime is not null && !isHtml);
            if (download || !canShow)
                DiagLog(wv, $"response {(download ? "DOWNLOAD" : "kept-as-page")} mime={mime ?? "?"} canShow={canShow} attach={forAttach} main={BoolProp(resp, "isForMainFrame")} site={Downloads.LogSite(ExtractUrl(resp))}");
        }
        catch { }

        if (download && _ctl?.HelpBlocksDownload(wv) == true) // a helper is in control of this tab: nothing gets onto the computer
        {
            CallBlock(handler, 0); // 0 = Cancel
            _ctl.HelpStoppedDownload();
            return;
        }
        if (!download && _origDecResp != IntPtr.Zero)
        {
            Marshal.GetDelegateForFunctionPointer<DecRespImp>(_origDecResp)(self, sel, wv, resp, handler);
            return;
        }
        CallBlock(handler, download ? 2 : 1); // 2 = Download, 1 = Allow
    }

    // ------------------------------------------------ links to other apps, once a helper has been in control

    private static readonly IntPtr _selDecAct = ObjC.Sel("webView:decidePolicyForNavigationAction:decisionHandler:");
    private static readonly DecRespImp _decAct = OnDecideAction;
    private static readonly HashSet<IntPtr> _guarded = new();

    /// <summary>WebKit hands addresses it can't load (mailto:, zoommtg:, a remote-control program's) to the app they belong to, without
    /// asking. With this the view asks here first. Only views that were under a helper's control, and those opened later, go this way;
    /// the answers are the ones WebKit gives by itself, except for what came of the helper's actions. Main thread.</summary>
    internal static void GuardApps(IntPtr view)
    {
        var cur = ObjC.Send(view, ObjC.Sel("navigationDelegate"));
        if (cur == IntPtr.Zero) return;
        var cls = ObjC.Send(cur, ObjC.Sel("class"));
        lock (_guarded)
            if (_guarded.Add(cls)) AddOrGet(cls, _selDecAct, Marshal.GetFunctionPointerForDelegate(_decAct), "v@:@@@?");
        ObjC.Send(view, ObjC.Sel("setNavigationDelegate:"), cur); // WebKit looks at what a delegate answers only when it is set
    }

    private static void OnDecideAction(IntPtr self, IntPtr sel, IntPtr wv, IntPtr action, IntPtr handler)
    {
        nint answer = 1; // allow
        try
        {
            if (ObjC.Send(action, ObjC.Sel("targetFrame")) != IntPtr.Zero) // none: a new window, decided in WkPopup
            {
                var req = ObjC.Send(action, ObjC.Sel("request"));
                var url = req == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(req, ObjC.Sel("URL"));
                var scheme = (url == IntPtr.Zero ? "" : ObjC.NsStringToString(ObjC.Send(url, ObjC.Sel("scheme"))) ?? "").ToLowerInvariant();
                var loads = scheme is "" or "http" or "https" or "about" or "blob" or "data" or "javascript" or "file"
                            || ObjC.SendBool(ObjC.GetClass("NSURLConnection"), ObjC.Sel("canHandleRequest:"), req) != 0
                            || ObjC.Send(ObjC.Send(wv, ObjC.Sel("configuration")), ObjC.Sel("urlSchemeHandlerForURLScheme:"), ObjC.NsString(scheme)) != IntPtr.Zero;
                if (loads) answer = BoolProp(action, "shouldPerformDownload") ? 2 : 1;
                else
                {
                    answer = 0;
                    if (_ctl?.HelpBlocksApp() == true) _ctl.HelpStoppedApp();
#if BRAIN_TEST
                    else BrowserController.Log("test: would open another app for " + scheme);
#else
                    else ObjC.Send(ObjC.Send(ObjC.GetClass("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("openURL:"), url);
#endif
                }
            }
        }
        catch { }
        CallBlock(handler, answer);
    }

    /// <summary>NSURLResponse.MIMEType of a WKNavigationResponse, or null.</summary>
    private static string? ResponseMime(IntPtr navResp)
    {
        var r = ObjC.Send(navResp, ObjC.Sel("response"));
        if (r == IntPtr.Zero) return null;
        var m = ObjC.Send(r, ObjC.Sel("MIMEType"));
        return m == IntPtr.Zero ? null : ObjC.NsStringToString(m);
    }

    /// <summary>True when the HTTP response carries Content-Disposition: attachment.</summary>
    private static bool IsAttachmentHeader(IntPtr navResp)
    {
        var r = ObjC.Send(navResp, ObjC.Sel("response"));
        if (r == IntPtr.Zero) return false;
        var sel = ObjC.Sel("valueForHTTPHeaderField:");
        if (ObjC.SendBool(r, ObjC.Sel("respondsToSelector:"), sel) == 0) return false;
        var v = ObjC.Send(r, sel, ObjC.NsString("Content-Disposition"));
        if (v == IntPtr.Zero) return false;
        var str = ObjC.NsStringToString(v);
        return str is not null && str.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Appends a line to download-decisions.log in the app data folder
    /// (only written when a response is turned into a download, or an HTML page
    /// is rescued from becoming one) so odd downloads can be diagnosed.
    /// Lines name at most the site (<see cref="Downloads.LogSite"/>), never a path or query, and a private or Ghost tab
    /// (<paramref name="wv"/>) leaves no line at all, here or on stderr.</summary>
    private static void DiagLog(IntPtr wv, string line)
    {
        try
        {
            if (wv != IntPtr.Zero && WkTabs.IsPrivateView(wv)) return;
            var dir = _ctl?.StoreDir;
            Console.Error.WriteLine("[BrAIn] " + line);
            if (string.IsNullOrEmpty(dir)) return;
            var path = System.IO.Path.Combine(dir, "download-decisions.log");
            if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 200_000)
                System.IO.File.Delete(path);
            System.IO.File.AppendAllText(path, DateTime.Now.ToString("s") + " " + line + "\n");
        }
        catch { }
    }

    /// <summary>The WebKit content process died (memory pressure, crash): the view
    /// stays blank until something reloads it — which is exactly what a manual
    /// reload does. Reload it ourselves.</summary>
    private static void OnProcessTerminated(IntPtr self, IntPtr sel, IntPtr wv)
    {
        if (_origProcTerm != IntPtr.Zero)
            try { Marshal.GetDelegateForFunctionPointer<ProcTermImp>(_origProcTerm)(self, sel, wv); } catch { }
        if (wv == WkTabs.BootView) return; // we ended that one on purpose (WkTabs.HideBootstrap): reloading would bring it back
        DiagLog(wv, "web content process terminated — reloading");
        try { ObjC.Send(wv, ObjC.Sel("reload")); } catch { }
    }

    /// <summary>Navigation failures were invisible before. Log them (not -999 cancels).</summary>
    private static void OnNavFailed(IntPtr self, IntPtr sel, IntPtr wv, IntPtr nav, IntPtr err)
    {
        var orig = sel == _selFailProv ? _origFailProv : _origFailNav;
        if (orig != IntPtr.Zero)
            try { Marshal.GetDelegateForFunctionPointer<NavFailImp>(orig)(self, sel, wv, nav, err); } catch { }
        try
        {
            var code = err == IntPtr.Zero ? 0L : (long)ObjC.SendNInt(err, ObjC.Sel("code"));
            if (code == -999) return; // cancelled by a newer navigation — normal
            var msg = err == IntPtr.Zero ? "" : ObjC.NsStringToString(ObjC.Send(err, ObjC.Sel("localizedDescription")));
            var url = "";
            try
            {
                var u = ObjC.Send(wv, ObjC.Sel("URL"));
                if (u != IntPtr.Zero) url = ObjC.NsStringToString(ObjC.Send(u, ObjC.Sel("absoluteString"))) ?? "";
            }
            catch { }
            DiagLog(wv, $"navigation failed ({(sel == _selFailProv ? "provisional" : "committed")}) code={code} \"{msg}\" site={Downloads.LogSite(url)}");
            // "Frame load interrupted" (102) on the FIRST navigation after launch
            // leaves the view blank until the user reloads. Re-issue the load once.
            if (code == 102 && sel == _selFailProv &&
                (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                var now = Environment.TickCount64;
                if (_retryUrl == url && now - _retryAt < 15000) return; // already retried
                _retryUrl = url; _retryAt = now;
                DiagLog(wv, "retrying interrupted load once: " + Downloads.LogSite(url));
                var ctl = _ctl;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);
                    try
                    {
                        ctl?.InvokeOnUi(() =>
                        {
                            var nsUrl = ObjC.Send(ObjC.GetClass("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NsString(url));
                            if (nsUrl == IntPtr.Zero) return;
                            var req = ObjC.Send(ObjC.GetClass("NSURLRequest"), ObjC.Sel("requestWithURL:"), nsUrl);
                            if (req != IntPtr.Zero) ObjC.Send(wv, ObjC.Sel("loadRequest:"), req);
                        });
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    private static void OnDidBecomeDownload(IntPtr self, IntPtr sel, IntPtr wv, IntPtr mid, IntPtr dl)
    {
        // If a previous delegate implementation exists, let it run first —
        // ours then replaces the download delegate anyway.
        var orig = sel == _selBecameR ? _origBecameR : _origBecameA;
        if (orig != IntPtr.Zero)
            try { Marshal.GetDelegateForFunctionPointer<BecameImp>(orig)(self, sel, wv, mid, dl); } catch { }

        try
        {
            ObjC.Send(dl, ObjC.Sel("retain"));
            ObjC.Send(dl, ObjC.Sel("setDelegate:"), _dlDelegate);
            var item = _mgr!.Begin(ExtractUrl(mid));
            item.Wk = dl;
            // Expected size, when the response carries one.
            var len = IntProp(mid, "response", "expectedContentLength");
            if (len > 0) item.Total = len;
            lock (_live) _live[dl] = item;
            EnsurePoll();
        }
        catch { }
    }

    private static void OnDecideDestination(IntPtr self, IntPtr sel, IntPtr dl, IntPtr resp, IntPtr name, IntPtr handler)
    {
        try
        {
            // the other ways a page starts a download (a link marked "download", a blob) end here: no destination cancels it
            if (_ctl is { } ctl && ctl.HelpBlocksDownload(ObjC.Send(dl, ObjC.Sel("webView"))))
            {
                CallBlockUrl(handler, IntPtr.Zero);
                ctl.HelpStoppedDownload();
                return;
            }
        }
        catch { }
        try
        {
            var suggested = ObjC.NsStringToString(name);
            Downloads.Item? it;
            lock (_live) _live.TryGetValue(dl, out it);
            var path = it is not null
                ? _mgr!.DestinationFor(it, suggested)
                : System.IO.Path.Combine(_mgr!.Dir, Downloads.Sanitize(suggested) is { Length: > 0 } s ? s : "download");
            var url = ObjC.Send(ObjC.GetClass("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NsString(path));
            CallBlockUrl(handler, url);
        }
        catch
        {
            // A download with no destination handler is killed — give it *something*.
            try
            {
                var url = ObjC.Send(ObjC.GetClass("NSURL"), ObjC.Sel("fileURLWithPath:"),
                    ObjC.NsString(System.IO.Path.Combine(_mgr!.Dir, "download")));
                CallBlockUrl(handler, url);
            }
            catch { CallBlockUrl(handler, IntPtr.Zero); }
        }
    }

    private static void OnDownloadFinish(IntPtr self, IntPtr sel, IntPtr dl)
    {
        Downloads.Item? it;
        lock (_live) { _live.TryGetValue(dl, out it); _live.Remove(dl); }
        if (it is not null)
        {
            Quarantine(it.Path);
            _mgr!.Finish(it);
        }
        ObjC.Send(dl, ObjC.Sel("release"));
    }

    /// <summary>Marks a finished download as coming from the internet (com.apple.quarantine), like Safari and Chrome do: opening
    /// a downloaded app, script or disk image then goes through Gatekeeper's checks and its "downloaded from the internet"
    /// question, instead of running unchecked. A mark that is already there (WebKit may set one) is kept.</summary>
    private static void Quarantine(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;
            const int NoFollow = 0x0001; // XATTR_NOFOLLOW: the file itself, never what a link points at
            if (getxattr(path, "com.apple.quarantine", IntPtr.Zero, 0, 0, NoFollow) >= 0) return;
            // flags;time (hex seconds);agent;event id — 0081 = downloaded from the web, not yet approved by the user
            var value = System.Text.Encoding.UTF8.GetBytes($"0081;{DateTimeOffset.UtcNow.ToUnixTimeSeconds():x8};BrAIn;");
            if (setxattr(path, "com.apple.quarantine", value, (nuint)value.Length, 0, NoFollow) != 0)
                BrowserController.Log($"download: could not mark it as downloaded (errno {Marshal.GetLastPInvokeError()})");
        }
        catch { }
    }

    private static void OnDownloadFail(IntPtr self, IntPtr sel, IntPtr dl, IntPtr err, IntPtr resume)
    {
        Downloads.Item? it;
        lock (_live) { _live.TryGetValue(dl, out it); _live.Remove(dl); }
        if (it is not null)
        {
            var msg = err == IntPtr.Zero ? null
                : ObjC.NsStringToString(ObjC.Send(err, ObjC.Sel("localizedDescription")));
            // NSURLErrorCancelled == -999 → user cancel, not a failure.
            var code = err == IntPtr.Zero ? 0L : (long)ObjC.SendNInt(err, ObjC.Sel("code"));
            if (code == -999) _mgr!.Cancel(it.Id); else _mgr!.Fail(it, msg ?? "download failed");
        }
        ObjC.Send(dl, ObjC.Sel("release"));
    }

    /// <summary>Stops an in-flight WKDownload (user pressed ✕).</summary>
    internal static void CancelDownload(IntPtr dl)
    {
        var c = _ctl;
        try
        {
            if (c is not null)
                c.InvokeOnUi(() => ObjC.Send(dl, ObjC.Sel("cancel:"), IntPtr.Zero));
            else
                ObjC.Send(dl, ObjC.Sel("cancel:"), IntPtr.Zero);
        }
        catch { }
    }

    // ------------------------------------------------ helpers

    private static bool BoolProp(IntPtr obj, string getter)
    {
        var s = ObjC.Sel(getter);
        if (ObjC.SendBool(obj, ObjC.Sel("respondsToSelector:"), s) == 0) return false;
        return ((long)ObjC.Send(obj, s) & 0xFF) != 0;
    }

    private static long IntProp(IntPtr obj, string getter, string sub)
    {
        var s = ObjC.Sel(getter);
        if (ObjC.SendBool(obj, ObjC.Sel("respondsToSelector:"), s) == 0) return -1;
        var sub_ = ObjC.Send(obj, s);
        if (sub_ == IntPtr.Zero) return -1;
        return (long)ObjC.SendNInt(sub_, ObjC.Sel(sub));
    }

    /// Pulls the source URL out of a WKNavigationResponse (.response.URL)
    /// or WKNavigationAction (.request.URL).
    private static string ExtractUrl(IntPtr mid)
    {
        foreach (var g in new[] { "response", "request" })
        {
            var s = ObjC.Sel(g);
            if (ObjC.SendBool(mid, ObjC.Sel("respondsToSelector:"), s) == 0) continue;
            var inner = ObjC.Send(mid, s);
            if (inner == IntPtr.Zero) continue;
            var nsUrl = ObjC.Send(inner, ObjC.Sel("URL"));
            if (nsUrl == IntPtr.Zero) continue;
            var abs = ObjC.Send(nsUrl, ObjC.Sel("absoluteString"));
            var str = ObjC.NsStringToString(abs);
            if (!string.IsNullOrEmpty(str)) return str!;
        }
        return "";
    }

    /// ObjC block invoke: `invoke` fn pointer lives at offset 16 in the block.
    private static void CallBlock(IntPtr block, nint policy)
    {
        var invoke = Marshal.ReadIntPtr(block, 16);
        Marshal.GetDelegateForFunctionPointer<BlockPolicy>(invoke)(block, policy);
    }

    private static void CallBlockUrl(IntPtr block, IntPtr url)
    {
        var invoke = Marshal.ReadIntPtr(block, 16);
        Marshal.GetDelegateForFunctionPointer<BlockUrl>(invoke)(block, url);
    }

    /// <summary>NSProgress polling — WKDownload has no progress delegate
    /// callbacks, so read completedUnitCount/totalUnitCount (bytes for file
    /// downloads) a few times a second while anything is in flight.</summary>
    private static void EnsurePoll()
    {
        if (_poll != null) return;
        _poll = new Timer(_ =>
        {
            try
            {
                var any = false;
                Downloads.Item[] items;
                lock (_live) items = _live.Values.ToArray();
                foreach (var it in items)
                {
                    if (it.State != 0) continue;
                    any = true;
                    var (recv, total) = _ctl!.InvokeOnUi(() =>
                    {
                        var rts = ObjC.Sel("respondsToSelector:");
                        if (ObjC.SendBool(it.Wk, rts, ObjC.Sel("progress")) == 0) return (0L, -1L);
                        var p = ObjC.Send(it.Wk, ObjC.Sel("progress"));
                        if (p == IntPtr.Zero) return (0L, -1L);
                        var done = ObjC.SendBool(p, rts, ObjC.Sel("completedUnitCount")) != 0
                            ? (long)ObjC.SendNInt(p, ObjC.Sel("completedUnitCount")) : 0L;
                        var tot = ObjC.SendBool(p, rts, ObjC.Sel("totalUnitCount")) != 0
                            ? (long)ObjC.SendNInt(p, ObjC.Sel("totalUnitCount")) : -1L;
                        return (done, tot);
                    });
                    _mgr!.Progress(it, recv, total);
                }
                if (!any) { _poll?.Dispose(); _poll = null; }
            }
            catch { }
        }, null, 250, 300);
    }
}
