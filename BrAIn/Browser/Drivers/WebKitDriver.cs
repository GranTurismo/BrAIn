using System.Text.Json;
using BrAIn.Browser.Mac;

namespace BrAIn.Browser.Drivers;

/// <summary>
/// WebKit driver (macOS WKWebView, Linux WebKitGTK): controls a tab's web view through the native shell's
/// fire-and-forget evaluateJavaScript and receives results through the window.external.sendMessage channel the
/// "brain" script-message handler provides in every page. The same code runs on both platforms; everything that
/// touches the toolkit goes through <see cref="NativeShell"/>.
/// </summary>
public sealed class WebKitDriver : DriverBase
{
    private IntPtr _webview;
    private long _windowNumber;
    private Timer? _watcher;
    private string _watchedUrl = "";
    private bool _loading, _sawLoad;
    private DateTime _loadStartAt;
    private int _evalCounter;

    /// <summary>The id of a script the host evaluates: the page can post a reply too ({"b":1,...} is the one message a page may send), so it must
    /// not be able to guess the id of an eval that is about to run and answer it first (think: the one that asks the page for its own origin).</summary>
    private string NewEvalId(string prefix)
        => prefix + Interlocked.Increment(ref _evalCounter) + "-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
    // Per-tab mode: this driver owns exactly one tab's own WKWebView (Tab.NativeView).
    private bool _prebound;
    private bool _everLoaded;
    private Timer? _tabTimer;

    public WebKitDriver(BrowserTab tab, BrowserController controller) : base(tab, controller) { }

    public override string Name => "webkit";
    public override bool SupportsEval => true;
    public override bool SupportsScreenshot => true;
    public override bool SupportsRealInput => true;  // genuine, trusted input events (user activation), delivered to the page's view only
    public override bool SupportsConsoleLog => true; // via brain.js console hook
    public override bool SupportsNetworkLog => true; // via PerformanceResourceTiming polling
    public override bool SupportsCookies => true;    // the tab's own native cookie store (HttpOnly, domains, paths, expiry)

    public override Task InitializeAsync(BrowserController controller, CancellationToken ct)
        => Tab.NativeView != IntPtr.Zero ? InitializePerTab() : InitializeSharedAsync(controller, ct);

    // ---------------- real input (NSEvents into the page's own view) ----------------
    // JS-dispatched events carry no user activation, so gesture-gated features
    // (passkeys, popups from click handlers) reject them. Native mouse events handed
    // to the page's view are genuine to WebKit (trusted, user activation) yet never
    // leave BrAIn: no window raise, no app activation, the user's pointer stays put,
    // and nothing lands in whatever other app is on top (see Mac/MacInput.cs).

    private int CgButton(MouseButton b) => b == MouseButton.Right ? 1 : b == MouseButton.Middle ? 2 : 0;

    public override Task ClickAtAsync(double x, double y, MouseButton button, int clickCount, CancellationToken ct)
    {
        var view = _webview;
        if (view == IntPtr.Zero) return base.ClickAtAsync(x, y, button, clickCount, ct);
        return Task.Run(() => Controller.InvokeOnUi(() =>
            NativeShell.RealClick(Tab, view, x, y, CgButton(button), Math.Clamp(clickCount, 1, 2))), ct);
    }

    /// <summary>Real drag (macOS NSEvents / Linux GDK events into the page's view, like <see cref="ClickAtAsync"/>): the press,
    /// each move and the release are separate turns of the UI thread about a frame apart, so the page sees a hand-made drag.</summary>
    public override async Task DragAsync(double x1, double y1, double x2, double y2, int steps, CancellationToken ct)
    {
        var view = _webview;
        if (view == IntPtr.Zero) { await base.DragAsync(x1, y1, x2, y2, steps, ct); return; }
        var target = IntPtr.Zero;
        var pressed = false;
        try
        {
            await Task.Run(() => Controller.InvokeOnUi(() => target = NativeShell.RealDragBegin(Tab, view, x1, y1)), ct);
            pressed = true;
            for (var i = 1; i <= steps; i++)
            {
                await Task.Delay(16, ct);
                double f = (double)i / steps, x = x1 + (x2 - x1) * f, y = y1 + (y2 - y1) * f;
                await Task.Run(() => Controller.InvokeOnUi(() => NativeShell.RealDragMove(Tab, view, target, x, y)), ct);
            }
            await Task.Delay(30, ct);
        }
        finally
        {
            // never leave the page with a button held down, cancelled or not
            if (pressed) Controller.InvokeOnUi(() => NativeShell.RealDragEnd(Tab, view, target, x2, y2));
        }
    }

    public override Task MouseMoveAsync(double x, double y, CancellationToken ct)
    {
        var view = _webview;
        if (view == IntPtr.Zero) return base.MouseMoveAsync(x, y, ct);
        return Task.Run(() => Controller.InvokeOnUi(() => NativeShell.RealMove(Tab, view, x, y)), ct);
    }

    /// <summary>Per-tab mode: the view already exists (WkTabs.Create) and carries
    /// its own scripts, so there is nothing to discover or inject.</summary>
    private Task InitializePerTab()
    {
        _prebound = true;
        _webview = Tab.NativeView;
        _windowNumber = Tab.MacWindowNumber;
        _watchedUrl = "";
        try { Controller.InvokeOnUi(() => NativeShell.EnablePictureInPicture(_webview)); } catch { }
        try { Controller.InvokeOnUi(() => NativeShell.InstallDownloads(_webview, Controller)); } catch { }
        StartTabWatcher();
        return Task.CompletedTask;
    }

    private async Task InitializeSharedAsync(BrowserController controller, CancellationToken ct)
    {
        // Resolve this tab's WKWebView: scan NSApplication windows.
        // Main tab: first window containing a WKWebView.
        // Child tabs: webview whose location.hash carries our braintab marker.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var boundNumbers = Controller.Tabs.All
                .Where(t => !ReferenceEquals(t, Tab))
                .Select(t => t.MacWindowNumber)
                .Where(n => n != 0)
                .ToHashSet();

            var found = Controller.InvokeOnUi(() =>
            {
                foreach (var win in MacWindow.AllWindows())
                {
                    var wv = MacWindow.FindWebView(win);
                    if (wv == IntPtr.Zero) continue;
                    var num = MacWindow.WindowNumber(win);
                    if (boundNumbers.Contains(num)) continue;
                    return (Window: win, WebView: wv, Number: num);
                }
                return default;
            });

            if (found.WebView != IntPtr.Zero)
            {
                if (Tab.IsMain)
                {
                    Bind(found.Number, found.WebView);
                    break;
                }
                // Child tab: confirm the marker by evaluating location.hash.
                var marker = Tab.LastUrl.Contains("braintab-")
                    ? Tab.LastUrl.Split('#').Last()
                    : null;
                var hash = await EvalOnWebViewAsync(found.WebView, "location.hash", ct);
                var hashStr = hash.HasValue && hash.Value.ValueKind == JsonValueKind.String
                    ? hash.Value.GetString() : null;
                if (marker is null || hashStr?.Contains(marker) == true)
                {
                    Bind(found.Number, found.WebView);
                    break;
                }
            }
            await Task.Delay(25, ct);
        }

        if (_webview == IntPtr.Zero)
            throw new InvalidOperationException("Could not locate the WKWebView for this window");

        // Wait for WKWebView's initial document to commit before releasing the driver as ready.
        // This completely eliminates the 30-second eval stall on early tool calls.
        var readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < readyDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var loading = Controller.InvokeOnUi(() => MacWindow.IsWebViewLoading(_webview));
            if (!loading)
            {
                try
                {
                    using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, probeCts.Token);
                    var probeId = NewEvalId("init");
                    var res = await EvalOnWebViewAsync(_webview, probeId, linked.Token, TimeSpan.FromMilliseconds(150),
                        BuildEnvelope(probeId, "document.readyState === 'complete' || document.readyState === 'interactive'", false));
                    if (res?.ValueKind == JsonValueKind.True)
                        break;
                }
                catch
                {
                    // Frame still committing
                }
            }
            await Task.Delay(10, ct);
        }

        StartWatcher();
    }

    private void Bind(long windowNumber, IntPtr webview)
    {
        _windowNumber = windowNumber;
        _webview = webview;
        Tab.MacWindowNumber = windowNumber;
        try { _watchedUrl = ""; } catch { }
        try { Controller.InvokeOnUi(() => MacWindow.EnablePictureInPicture(webview)); } catch { }
        try { Controller.InvokeOnUi(() => WkPopup.Install(webview)); } catch { }
        try { Controller.InvokeOnUi(() => WkDownloads.Install(webview, Controller)); } catch { }
        // Document-start injection: mounts the chrome bar while the page is
        // still parsing instead of waiting for the post-load eval path.
        try { Controller.InvokeOnUi(() => WkUserScript.Install(webview, Controller.PageLibSource)); } catch { }
    }

    /// <summary>Re-resolve the webview by remembered window number
    /// (webview pointer stays valid while the window lives, but be safe).</summary>
    private IntPtr ResolveWebView()
    {
        if (_webview != IntPtr.Zero || _prebound) return _webview;
        if (_windowNumber != 0)
        {
            _webview = Controller.InvokeOnUi(() =>
            {
                var win = MacWindow.WindowByNumber(_windowNumber);
                return win == IntPtr.Zero ? IntPtr.Zero : MacWindow.FindWebView(win);
            });
        }
        return _webview;
    }

    public override async Task<JsonElement?> EvaluateAsync(string expression, bool awaitPromise, CancellationToken ct)
    {
        var wv = ResolveWebView();
        if (wv == IntPtr.Zero)
            throw new InvalidOperationException("WKWebView not available (window closed?)");
        var id = NewEvalId("e");
        return await EvalOnWebViewAsync(wv, id, ct, null, BuildEnvelope(id, expression, awaitPromise));
    }

    /// <summary>Whole-program eval for helper injection and user scripts.
    /// Pass 1 uses real eval() so statement completion values survive. When a
    /// strict CSP refuses eval (EvalError → __ce sentinel), two raw-source
    /// envelopes are sent under the same pending id: expression-wrap first so
    /// expression-shaped scripts still return a value, then a statement body
    /// — they cannot share one script because a parse failure in either would
    /// kill the whole envelope before its try/catch ran. A __brk_<id>
    /// window marker set by whichever runs first prevents double execution;
    /// the loser's response is dropped by the pending table.</summary>
    public override async Task<JsonElement?> EvalScriptAsync(string script, bool awaitPromise, CancellationToken ct)
    {
        var wv = ResolveWebView();
        if (wv == IntPtr.Zero)
            throw new InvalidOperationException("WKWebView not available (window closed?)");
        var id = NewEvalId("e");
        var res = await EvalOnWebViewAsync(wv, id, ct, null, BuildScriptEnvelope(id, script, awaitPromise));
        if (res is { ValueKind: JsonValueKind.Object } el
            && el.TryGetProperty("__ce", out var ce) && ce.ValueKind == JsonValueKind.True)
        {
            res = await EvalOnWebViewAsync(wv, id, ct, null,
                BuildRawExprEnvelope(id, script, awaitPromise),
                BuildRawStmtEnvelope(id, script, awaitPromise));
        }
        return res;
    }

    private async Task<JsonElement?> EvalOnWebViewAsync(
        IntPtr webview, string id, CancellationToken ct, TimeSpan? timeout = null, params string[] scripts)
    {
        var pending = Controller.RegisterPendingEval(id, ct);

        foreach (var script in scripts)
        {
            var s = script;
            Controller.InvokeOnUi(() =>
            {
                if (_prebound && !NativeShell.TabsHas(webview)) return; // the tab was closed meanwhile
                NativeShell.Eval(webview, s);
            });
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(6));
        await using var reg = timeoutCts.Token.Register(() =>
            BrowserController.Log("webkit eval timed out")).ConfigureAwait(false);

        try
        {
            return await pending.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("WKWebView eval timed out (page may be navigating)");
        }
    }

    /// <summary>
    /// Wraps a user expression in a promise-aware envelope that posts the
    /// JSON-serialized result back via window.external.sendMessage.
    /// The expression is inlined as source: evaluateJavaScript's own script
    /// is CSP-exempt, but an inner eval()/new Function() call is not — strict
    /// script-src pages (github.com, most Google properties) rejected every
    /// eval wrapped as (0,eval)("...").
    /// </summary>
    internal static string BuildEnvelope(string id, string expression, bool awaitPromise)
    {
        var idJson = JsonSerializer.Serialize(id);
        var awaitFlag = awaitPromise ? "true" : "false";
        return
            "(function(){" +
            "var __id=" + idJson + ";" +
            "function __fin(ok,v){" +
            "try{window.external.sendMessage(JSON.stringify({b:1,id:__id,ok:ok,v:v===undefined?null:v}))}" +
            "catch(e){try{window.external.sendMessage(JSON.stringify({b:1,id:__id,ok:false,v:String(e)}))}catch(_){}}" +
            "}" +
            "try{" +
            "var __r=(" + expression + ");" +
            "if(" + awaitFlag + "&&__r&&typeof __r.then==='function'){" +
            "__r.then(function(v){__fin(true,v)},function(e){__fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e)))});" +
            "} else { __fin(true,__r); }" +
            "}catch(e){ __fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e))); }" +
            "})();";
    }

    /// <summary>
    /// Envelope for whole programs (statement lists, helper injection, user
    /// scripts). Real eval() preserves the completion value of the last
    /// statement. When CSP refuses eval it throws EvalError — reported back
    /// as {__ce:true} so EvalScriptAsync can re-send the source embedded
    /// raw in a pair of envelopes (evaluateJavaScript's own source is
    /// CSP-exempt).
    /// </summary>
    internal static string BuildScriptEnvelope(string id, string script, bool awaitPromise)
    {
        var idJson = JsonSerializer.Serialize(id);
        var scriptJson = JsonSerializer.Serialize(script);
        var awaitFlag = awaitPromise ? "true" : "false";
        return
            "(function(){" +
            "var __id=" + idJson + ";" +
            FinFunc +
            // CSP without unsafe-eval throws EvalError, but Trusted Types
            // (YouTube, Google) throws a TypeError instead — so probe whether
            // string eval is available at all rather than sniffing the error
            // class, which would also misread a script's own TypeError.
            "var __ok=true;try{(0,eval)('0')}catch(_){__ok=false}" +
            "if(!__ok){__fin(true,{__ce:true});return}" +
            "try{" +
            "var __r=(0,eval)(" + scriptJson + ");" +
            "if(" + awaitFlag + "&&__r&&typeof __r.then==='function'){" +
            "__r.then(function(v){__fin(true,v)},function(e){__fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e)))});" +
            "} else { __fin(true,__r); }" +
            // A SyntaxError means nothing ran (e.g. a top-level 'return') —
            // hand the source to the function-body envelopes instead.
            "}catch(__ce){if(__ce instanceof SyntaxError){__fin(true,{__ce:true})}" +
            "else{__fin(false,(__ce&&__ce.message!=null?String(__ce.name||'Error')+': '+__ce.message+(__ce.stack?'\\n'+__ce.stack:''):String(__ce)))}}" +
            "})();";
    }

    private const string FinFunc =
        "function __fin(ok,v){" +
        "try{window.external.sendMessage(JSON.stringify({b:1,id:__id,ok:ok,v:v===undefined?null:v}))}" +
        "catch(e){try{window.external.sendMessage(JSON.stringify({b:1,id:__id,ok:false,v:String(e)}))}catch(_){}}" +
        "}";

    /// <summary>CSP fallback 1/2: the script embedded in expression position.
    /// Sets a per-eval marker before running so the statement envelope (sent
    /// alongside) skips itself; if the source isn't expression-shaped this
    /// whole envelope fails to parse and simply never runs.</summary>
    internal static string BuildRawExprEnvelope(string id, string script, bool awaitPromise)
    {
        var idJson = JsonSerializer.Serialize(id);
        var awaitFlag = awaitPromise ? "true" : "false";
        return
            "(function(){" +
            "var __id=" + idJson + ",__m=\"__brk_\"+__id;" +
            FinFunc +
            "window[__m]=1;" +
            "try{" +
            "var __r=(function(){return (" + script + "\n);})();" +
            "if(" + awaitFlag + "&&__r&&typeof __r.then==='function'){" +
            "__r.then(function(v){__fin(true,v)},function(e){__fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e)))});" +
            "} else { __fin(true,__r); }" +
            "}catch(e){ __fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e))); }" +
            "})();";
    }

    /// <summary>CSP fallback 2/2: the script embedded as a function body.
    /// Runs only when the expression envelope never executed (marker unset)
    /// — i.e. when the source is statement-shaped and the sibling envelope
    /// failed to parse. Explicit 'return' still produces a value.</summary>
    internal static string BuildRawStmtEnvelope(string id, string script, bool awaitPromise)
    {
        var idJson = JsonSerializer.Serialize(id);
        var awaitFlag = awaitPromise ? "true" : "false";
        return
            "(function(){" +
            "var __id=" + idJson + ",__m=\"__brk_\"+__id;" +
            FinFunc +
            "if(window[__m])return;window[__m]=1;" +
            "try{" +
            "var __r=(function(){" + script + "\n})();" +
            "if(" + awaitFlag + "&&__r&&typeof __r.then==='function'){" +
            "__r.then(function(v){__fin(true,v)},function(e){__fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e)))});" +
            "} else { __fin(true,__r); }" +
            "}catch(e){ __fin(false,(e&&e.message!=null?String(e.name||'Error')+': '+e.message+(e.stack?'\\n'+e.stack:''):String(e))); }" +
            "})();";
    }

    // ---------------- navigation ----------------

    /// <summary>Guarded load events — WKWebView has no navigation callbacks,
    /// so Started/Completed come from three sources that can overlap (explicit
    /// navigation, the load-flag watcher, the pagehide beacon). Started
    /// only fires once per load; Completed only fires while loading, so any
    /// path may end it but no path can double-count it.</summary>
    protected override void RaiseLoadStarted()
    {
        if (_loading) return;
        _loading = true;
        _sawLoad = false;
        _loadStartAt = DateTime.UtcNow;
        base.RaiseLoadStarted();
    }

    protected override bool PageLoading
    {
        get { var wv = _webview; return wv != IntPtr.Zero && Controller.InvokeOnUi(() => Alive(wv) && NativeShell.IsLoading(wv)); }
    }

    protected override void RaiseLoadCompleted()
    {
        if (!_loading) return;
        _loading = false;
        base.RaiseLoadCompleted();
    }

    /// <summary>brain.js 'pagehide' beacon: a navigation away from the live
    /// document is starting (link click, form submit, JS redirect). The
    /// watcher ends it when the next document is interactive — or sweeps it
    /// on the next tick if the navigation aborted.</summary>
    internal void MarkLoadStarted() => RaiseLoadStarted();

    /// <summary>WKWebView has no network event stream — the DevTools pane
    /// pulls PerformanceResourceTiming deltas out of the live document
    /// (resource + navigation entries) and feeds them into the shared log.
    /// Runs only while the panel polls dtget, so it costs nothing when
    /// DevTools is closed.</summary>
    private int _netCounter;

    private string? _netDoc;   // the recorder's document id the host last read (a navigation starts a new one)
    private int _netVer;       // ... and the version it read up to

    public override async Task PullNetworkAsync(CancellationToken ct)
    {
        if (_webview == IntPtr.Zero) return;
        try { if (await DrainRecorderAsync(ct)) return; } catch { /* mid-navigation: fall back below */ }
        try
        {
            var res = await EvaluateAsync(
                "window.__brain && window.__brain.networkLog ? JSON.stringify(window.__brain.networkLog()) : '[]'",
                false, ct);
            if (res?.ValueKind != JsonValueKind.String) return;
            using var doc = JsonDocument.Parse(res.Value.GetString()!);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var url = e.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(url)) continue;
                var when = e.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number
                    ? DateTimeOffset.FromUnixTimeMilliseconds(t.GetInt64()).LocalDateTime
                    : DateTime.Now;
                RaiseNetwork(new NetworkEntry(
                    when,
                    "wk" + Interlocked.Increment(ref _netCounter),
                    "GET", url,
                    null, // status not exposed by the timing API
                    e.TryGetProperty("type", out var ty) ? ty.GetString() : null,
                    e.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0,
                    null));
            }
        }
        catch { /* context mid-navigation */ }
    }

    /// <summary>The network recorder (Assets/netrec.js) is a document-start script while DevTools is open; the page that
    /// was already showing when it opened gets it injected here. Reads what changed since the last poll and turns each
    /// record into a NetworkEntry with timing, bodies and WebSocket frames. False when the page cannot run it.</summary>
    private async Task<bool> DrainRecorderAsync(CancellationToken ct)
    {
        const string Read = "(function(n,d,v){return n?JSON.stringify(n.drain(n.d===d?v:0)):''})(window.__brainNet,{0},{1})";
        var js = Read.Replace("{0}", JsonSerializer.Serialize(_netDoc ?? "")).Replace("{1}", _netVer.ToString());
        var res = await EvaluateAsync(js, false, ct);
        var text = res?.ValueKind == JsonValueKind.String ? res.Value.GetString() : null;
        if (string.IsNullOrEmpty(text))
        {
            await EvalScriptAsync(Assets.NetRecJs, false, ct); // idempotent: installs the hooks and backfills from the timeline
            res = await EvaluateAsync(js, false, ct);
            text = res?.ValueKind == JsonValueKind.String ? res.Value.GetString() : null;
            if (string.IsNullOrEmpty(text)) return false;
        }
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var docId = root.GetProperty("d").GetString() ?? "";
        var origin = root.GetProperty("o").GetDouble();
        _netDoc = docId; _netVer = root.GetProperty("v").GetInt32();
        foreach (var r in root.GetProperty("r").EnumerateArray())
            RaiseNetwork(NetRecord.ToEntry(r, docId, origin));
        return true;
    }

    /// <summary>Bulk cookie write into the webview's WKWebsiteDataStore for
    /// the browser-data importer. ObjC calls must land on the UI thread.</summary>
    public override Task<int> ImportCookiesAsync(
        IReadOnlyList<Import.ImportedCookie> cookies, CancellationToken ct)
    {
        var wv = ResolveWebView();
        if (wv == IntPtr.Zero) return Task.FromResult(0);
        return Task.FromResult(Controller.InvokeOnUi(() => NativeShell.SetCookies(wv, cookies)));
    }

    // ---------------- cookies + site data: the tab's own native store ----------------
    // WKHTTPCookieStore (macOS) / WebKitCookieManager (Linux) of THIS tab's view — HttpOnly cookies, real domains, paths and expiry,
    // and a private or Ghost tab works on its own ephemeral store. Every operation is about one site: the cookies the tab's page
    // (or the url a caller names) would be sent. Values come back as they are — HttpOnly ones too: hiding those from agents and
    // web pages is the callers' job (browser_cookies, the DevTools pane), and DevTools' edit-and-resend needs them.

    private static readonly TimeSpan CookieTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The page a cookie operation is about: <paramref name="url"/> when given, else the one the tab shows. http(s) only.</summary>
    private Uri? CookieScope(string? url)
    {
        var s = url is { Length: > 0 } ? url : NativeUrl() ?? Tab.LastUrl;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.IdnHost.Length > 0 ? u : null;
    }

    /// <summary>Runs <paramref name="f"/> on the UI thread; an exception comes back here instead of unwinding through the native
    /// dispatch (which would end the process).</summary>
    private T OnUi<T>(Func<T> f)
    {
        Exception? err = null;
        var r = Controller.InvokeOnUi(() =>
        {
            try { return f(); }
            catch (Exception ex) { err = ex; return default!; }
        });
        if (err is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(err);
        return r;
    }

    /// <summary>Awaits a native call's handle; if we stop waiting first, whatever arrives late is freed with <paramref name="free"/>.</summary>
    private async Task<IntPtr> NativeResultAsync(Task<IntPtr> t, Action<IntPtr> free, CancellationToken ct)
    {
        try { return await t.WaitAsync(CookieTimeout, ct); }
        catch when (!t.IsCompleted)
        {
            _ = t.ContinueWith(x =>
            {
                if (!x.IsCompletedSuccessfully || x.Result == IntPtr.Zero) return;
                try { Controller.InvokeOnUi(() => { try { free(x.Result); } catch { } }); } catch { }
            }, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>The tab view's own data store for the length of <paramref name="body"/>.</summary>
    private async Task<T> WithCookieStoreAsync<T>(Func<IntPtr, Task<T>> body)
    {
        var wv = ResolveWebView();
        if (wv == IntPtr.Zero) throw new InvalidOperationException("this tab has no web view yet");
        var store = OnUi(() => Alive(wv) ? NativeCookies.Acquire(wv) : IntPtr.Zero);
        if (store == IntPtr.Zero) throw new InvalidOperationException("this tab's cookie store is not available (tab closed?)");
        try { return await body(store); }
        finally { try { OnUi(() => { NativeCookies.Release(store); return 0; }); } catch { } }
    }

    /// <summary>Reads the store (every cookie with <paramref name="wholeStore"/>, else at least those sent to <paramref name="scope"/>),
    /// keeps the ones <paramref name="pick"/> wants and, with <paramref name="delete"/>, deletes them. Returns what was picked.</summary>
    private async Task<List<CookieInfo>> CookiesAsync(IntPtr store, Uri scope, bool wholeStore, Func<CookieInfo, bool> pick,
        bool delete, CancellationToken ct)
    {
        var snap = await NativeResultAsync(OnUi(() => NativeCookies.Snapshot(store, scope.AbsoluteUri, wholeStore)), NativeCookies.Free, ct);
        try
        {
            var (picked, deletes) = OnUi(() =>
            {
                var all = NativeCookies.Read(snap);
                var idx = Enumerable.Range(0, all.Count).Where(i => pick(all[i])).ToList();
                var tasks = delete ? idx.Select(i => NativeCookies.Delete(store, snap, i)).ToList() : new List<Task>();
                return (idx.Select(i => all[i]).ToList(), tasks);
            });
            if (deletes.Count > 0) await Task.WhenAll(deletes).WaitAsync(CookieTimeout, ct);
            return picked;
        }
        finally { try { OnUi(() => { NativeCookies.Free(snap); return 0; }); } catch { } }
    }

    public override async Task<IReadOnlyList<CookieInfo>> GetCookiesAsync(CancellationToken ct)
    {
        var scope = CookieScope(null);
        if (scope is null) return Array.Empty<CookieInfo>();
        return await WithCookieStoreAsync(store => CookiesAsync(store, scope, false, c => CookieSentTo(c, scope), false, ct));
    }

    /// <summary>A cookie for the tab's page: no domain = host-only, a parent domain = a Domain= cookie, anything else (another
    /// site) is refused. True once WebKit really holds it — it drops a cookie it does not like without a word, so it is read back.</summary>
    public override async Task<bool> SetCookieAsync(CookieInfo cookie, CancellationToken ct)
    {
        var scope = CookieScope(null);
        if (scope is null || string.IsNullOrEmpty(cookie.Name)) return false;
        var domain = CookieDomainFor(cookie.Domain, scope.IdnHost);
        if (domain is null) return false;
        var path = cookie.Path is { Length: > 0 } p && p.StartsWith('/') ? p : "/";
        var c = cookie with { Domain = domain, Path = path };
        // where this cookie goes: read it back from there (Linux before 2.44 can only list a URL's cookies)
        var at = new UriBuilder(c.Secure ? Uri.UriSchemeHttps : scope.Scheme, domain.TrimStart('.'), -1, path).Uri;
        return await WithCookieStoreAsync(async store =>
        {
            await OnUi(() => NativeCookies.Add(store, c)).WaitAsync(CookieTimeout, ct);
            var back = await CookiesAsync(store, at, true,
                x => x.Name == c.Name && string.Equals(x.Domain, c.Domain, StringComparison.OrdinalIgnoreCase) && x.Path == c.Path, false, ct);
            return back.Count > 0;
        });
    }

    /// <summary><paramref name="name"/>: every cookie of that name the page at <paramref name="url"/> (default: the tab's) is sent —
    /// false when there is none. No name (clear): every cookie of that site — all paths, Secure or not, the host's own and the ones
    /// set for a parent domain; nothing of any other site. True only when, read back, none of them is left.</summary>
    public override async Task<bool> DeleteCookiesAsync(string? name, string? url, CancellationToken ct)
    {
        var scope = CookieScope(url);
        if (scope is null) return false;
        var host = scope.IdnHost;
        Func<CookieInfo, bool> pick = name is null
            ? c => CookieDomainMatches(c.Domain, host)
            : c => c.Name == name && CookieSentTo(c, scope);
        return await WithCookieStoreAsync(async store =>
        {
            var gone = await CookiesAsync(store, scope, name is null, pick, true, ct);
            if (gone.Count == 0) return name is null;
            var left = await CookiesAsync(store, scope, name is null, pick, false, ct);
            return left.Count == 0;
        });
    }

    /// <summary>Wipes everything the tab's store holds for <paramref name="origin"/>'s site — cookies, local/session storage, IndexedDB,
    /// caches, service workers (BrowserController: a private tab that closes in the shared-view mode). WebKit keeps site data per
    /// registrable domain, so that is the unit: www.example.com's data is example.com's.</summary>
    public override async Task ClearSiteDataAsync(string origin, CancellationToken ct)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u) || u.IdnHost.Length == 0) return;
        var host = u.IdnHost;
        await WithCookieStoreAsync(async store =>
        {
            var recs = await NativeResultAsync(OnUi(() => NativeCookies.FetchSiteData(store)), NativeCookies.FreeSiteData, ct);
            return await OnUi(() => NativeCookies.RemoveSiteData(store, recs, host)).WaitAsync(CookieTimeout, ct);
        });
    }

    /// <summary>The platform's cookie store calls (main thread): <see cref="WkCookieStore"/> on macOS, <see cref="Linux.LinuxCookies"/> on Linux.</summary>
    private static class NativeCookies
    {
        private static bool OnMac => OperatingSystem.IsMacOS();
        public static IntPtr Acquire(IntPtr view) => OnMac ? WkCookieStore.AcquireStore(view) : Linux.LinuxCookies.AcquireStore(view);
        public static void Release(IntPtr store) { if (OnMac) WkCookieStore.ReleaseStore(store); else Linux.LinuxCookies.ReleaseStore(store); }
        public static Task<IntPtr> Snapshot(IntPtr store, string uri, bool wholeStore) =>
            OnMac ? WkCookieStore.SnapshotAsync(store) : Linux.LinuxCookies.SnapshotAsync(store, uri, wholeStore);
        public static List<CookieInfo> Read(IntPtr snap) => OnMac ? WkCookieStore.Read(snap) : Linux.LinuxCookies.Read(snap);
        public static Task Delete(IntPtr store, IntPtr snap, int i) =>
            OnMac ? WkCookieStore.DeleteAsync(store, snap, i) : Linux.LinuxCookies.DeleteAsync(store, snap, i);
        public static void Free(IntPtr snap) { if (OnMac) WkCookieStore.FreeSnapshot(snap); else Linux.LinuxCookies.FreeSnapshot(snap); }
        public static Task Add(IntPtr store, CookieInfo c) => OnMac ? WkCookieStore.AddAsync(store, c) : Linux.LinuxCookies.AddAsync(store, c);
        public static Task<IntPtr> FetchSiteData(IntPtr store) =>
            OnMac ? WkCookieStore.FetchSiteDataAsync(store) : Linux.LinuxCookies.FetchSiteDataAsync(store);
        public static Task<int> RemoveSiteData(IntPtr store, IntPtr recs, string host) =>
            OnMac ? WkCookieStore.RemoveSiteDataAsync(store, recs, host) : Linux.LinuxCookies.RemoveSiteDataAsync(store, recs, host);
        public static void FreeSiteData(IntPtr recs) { if (OnMac) WkCookieStore.FreeSnapshot(recs); else Linux.LinuxCookies.FreeSiteData(recs); }
    }

    // ---------------- emulation ----------------
    // WebKit can swap its user agent and the prefers-color-scheme it reports. It has no offline or
    // geolocation override, so those are reported back as unsupported rather than faked.

    private string? _origUa;
    private bool _origUaKnown;

    public override Task<string> EmulateAsync(Emulation e, CancellationToken ct)
    {
        var wv = _webview;
        if (wv == IntPtr.Zero) return Task.FromResult("no view to emulate on yet; navigate first");
        var done = new List<string>();
        var skipped = new List<string>();
        Controller.InvokeOnUi(() =>
        {
            if (!Alive(wv)) return;
            if (!_origUaKnown)
            {
                _origUa = NativeShell.CustomUserAgent(wv);
                _origUaKnown = true;
            }
            if (e.Reset || e.UserAgent is { Length: > 0 })
            {
                var ua = e.UserAgent is { Length: > 0 } ? e.UserAgent : _origUa;
                NativeShell.SetUserAgent(wv, ua);
                done.Add(e.UserAgent is { Length: > 0 } ? "user agent" : "user agent reset");
            }
            var scheme = e.Reset && e.ColorScheme is null ? "light" : e.ColorScheme;
            if (scheme is "light" or "dark")
            {
                if (NativeShell.SetAppearance(wv, scheme)) done.Add($"{scheme} colour scheme");
            }
        });
        if (e.Offline is not null) skipped.Add("offline");
        if (e.Latitude is not null || e.Longitude is not null) skipped.Add("geolocation");
        var msg = done.Count == 0 ? "nothing applied" : "applied: " + string.Join(", ", done);
        if (skipped.Count > 0) msg += "; not supported on WebKit: " + string.Join(", ", skipped);
        return Task.FromResult(msg + " (takes effect on the next navigation/reload)");
    }

    private bool Alive(IntPtr wv) => !_prebound || NativeShell.TabsHas(wv);

    public override async Task<NavigateResult> NavigateAsync(string url, CancellationToken ct)
    {
        if (_prebound) return await NavigateNativeAsync(url, ct);
        // Mark the outgoing document so WaitForNewDocAsync can tell when the
        // new one commits — readyState still describes the OLD page until then.
        var navTok = "__navW" + Interlocked.Increment(ref _evalCounter);
        try { await EvaluateAsync("window." + navTok + "=1", false, ct); } catch { }
        RaiseLoadStarted();
        Controller.InvokeOnUi(() => Tab.Window.Load(new Uri(url)));
        _watchedUrl = url;
        await WaitForNewDocAsync(navTok, ct);
        return NavigateResult.Success(await GetUrlSafeAsync(ct), await GetTitleSafeAsync(ct));
    }

    /// <summary>Per-tab navigation: loads into this tab's own view and waits on
    /// WebKit's own loading flag (no JS needed, so it also works on a view that has
    /// never held a document, or one showing an error / PDF page).</summary>
    private async Task<NavigateResult> NavigateNativeAsync(string url, CancellationToken ct)
    {
        RaiseLoadStarted();
        Controller.InvokeOnUi(() => { if (Alive(_webview)) NativeShell.TabsLoad(_webview, url); });
        _watchedUrl = url;
        await WaitNativeLoadAsync(ct);
        _everLoaded = true;
        return NavigateResult.Success(await GetUrlSafeAsync(ct), await GetTitleSafeAsync(ct));
    }

    /// <summary>Internal pages (start page, history…): raw HTML into this tab's view.</summary>
    public async Task LoadHtmlAsync(string html, CancellationToken ct)
    {
        RaiseLoadStarted();
        BrowserController.Mark("loadHTML issued");
        Controller.InvokeOnUi(() => { if (Alive(_webview)) NativeShell.TabsLoadHtml(_webview, html); });
        _watchedUrl = "about:blank";
        await WaitNativeLoadAsync(ct, 8000, ownPage: true);
        _everLoaded = true;
    }

    /// <summary>Waits until WebKit reports the view finished loading. Returns
    /// early when no load ever started (blocked/cancelled navigation).</summary>
    /// <param name="ownPage">A built-in about: page: no SPA to hydrate, so skip the post-load grace period and poll faster.</param>
    private async Task WaitNativeLoadAsync(CancellationToken ct, int timeoutMs = 20000, bool ownPage = false)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        var saw = false; var idle = 0;
        var poll = ownPage ? 25 : 60;
        await Task.Delay(ownPage ? 20 : 40, ct);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (PageLoading) { saw = true; idle = 0; }
            else
            {
                idle++;
                if (saw && idle == 1) BrowserController.Mark("webkit finished first load");
                if (saw && idle >= 2) break;   // finished
                if (!saw && idle >= 8) break;  // never started
            }
            await Task.Delay(poll, ct);
        }
        if (saw && !ownPage) await Task.Delay(150, ct); // let SPA hydration run before helpers inject
        RaiseLoadCompleted();
    }

    public override Task<(bool CanBack, bool CanFwd)> GetNavStateAsync(CancellationToken ct)
    {
        if (!_prebound) return base.GetNavStateAsync(ct);
        var wv = _webview;
        if (wv == IntPtr.Zero) return Task.FromResult((false, false));
        return Task.FromResult(Controller.InvokeOnUi(() =>
            Alive(wv) ? (NativeShell.TabsCanGoBack(wv), NativeShell.TabsCanGoForward(wv)) : (false, false)));
    }

    /// <summary>Polls until the pre-navigation marker is gone (new document
    /// committed) and its readyState is interactive+. WKWebView exposes no
    /// commit callback, so the token is the only reliable boundary.</summary>
    private async Task WaitForNewDocAsync(string navTok, CancellationToken ct, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        await Task.Delay(120, ct);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rs = await EvaluateAsync(
                    "window." + navTok + " ? 'pending' : document.readyState", false, ct);
                if (rs?.ValueKind == JsonValueKind.String &&
                    (rs.Value.GetString() is "interactive" or "complete") && !PageLoading)
                {
                    await Task.Delay(150, ct); // settle — SPA hydration
                    RaiseLoadCompleted();
                    return;
                }
            }
            catch { /* context mid-swap */ }
            await Task.Delay(200, ct);
        }
        RaiseLoadCompleted(); // timeout — still let helpers inject
    }

    // ---------------- screenshots ----------------

    public override async Task<byte[]> ScreenshotAsync(RectD? clip, bool fullPage, CancellationToken ct)
    {
        if (fullPage && clip is null)
        {
            var tall = await FullPageShotAsync(ct);
            if (tall is not null) return tall;
            // fall through: at least give the visible part
        }
        var snapView = ResolveWebView();
        if (snapView != IntPtr.Zero)
        {
            var snap = await SnapViewAsync(snapView, ct);
            if (snap != IntPtr.Zero)
            {
                if (clip is { } c0)
                {
                    double vwCss = 0;
                    try { vwCss = (await EvaluateAsync("innerWidth", false, ct))?.GetDouble() ?? 0; } catch { }
                    var k = vwCss > 0 ? NativeShell.ImageWidth(snap) / vwCss : 1;
                    snap = NativeShell.CropImage(snap, c0.X * k, c0.Y * k, c0.Width * k, c0.Height * k);
                }
                if (snap != IntPtr.Zero)
                {
                    var shot = Controller.InvokeOnUi(() => NativeShell.ImageToPng(snap));
                    NativeShell.ReleaseImage(snap);
                    if (shot is { Length: > 0 }) return shot;
                }
            }
        }

        // this grabs the window as it is on screen: the agent's cursor must not be in it
        Controller.HideAgentCursor(Tab);
        await Task.Delay(50, ct);
        var png = Controller.InvokeOnUi(() =>
        {
            var win = _windowNumber != 0 ? NativeShell.WindowById(_windowNumber) : IntPtr.Zero;
            if (win == IntPtr.Zero) return null;

            // Convert CSS clip to image pixels via the backing scale factor.
            // CGWindowList coordinates are in window-content points.
            (double X, double Y, double W, double H)? clipPx = null;
            if (clip is { } c)
            {
                var scale = NativeShell.BackingScale(win);
                clipPx = (c.X * scale, c.Y * scale, c.Width * scale, c.Height * scale);
            }
            return NativeShell.CaptureWindowPng(win, clipPx);
        });

        if (png is null || png.Length == 0)
            throw new InvalidOperationException("Window capture failed");
        return png;
    }

    // ---- scrolling screenshot: scroll the page one viewport at a time, grab the
    // view's pixels after each step, and paint the grabs into one tall bitmap.

    private const string ShotPrepJs = @"(function(){
 var S=window.__brainShot={}, de=document.documentElement, b=document.body;
 var st=document.createElement('style'); st.textContent='html,body,*{scroll-behavior:auto !important}'; (document.head||de).appendChild(st); S.style=st;
 function docH(){return Math.max(de.scrollHeight,b?b.scrollHeight:0);}
 var sc=document.scrollingElement||de; S.sc=sc; S.inner=false;
 if(docH()<=innerHeight+4&&b){
  var best=null,bestA=0,all=b.querySelectorAll('*');
  for(var i=0;i<all.length&&i<8000;i++){var e=all[i];
   if(e.scrollHeight<=e.clientHeight+4||e.clientHeight<innerHeight*0.5||e.clientWidth<innerWidth*0.5)continue;
   var o=getComputedStyle(e).overflowY; if(o!=='auto'&&o!=='scroll'&&o!=='overlay')continue;
   var a=e.clientHeight*e.clientWidth; if(a>bestA){bestA=a;best=e;}}
  if(best){S.sc=best;S.inner=true;}
 }
 S.hid=[]; S.hideOn=false;
 S.hide=function(){ if(!S.hideOn)return;
  var all=document.querySelectorAll('body *'),vw=innerWidth,vh=innerHeight;
  for(var i=0;i<all.length&&i<30000;i++){var e=all[i]; if(e.__bsh)continue;
   var p=getComputedStyle(e).position; if(p!=='fixed'&&p!=='sticky')continue;
   if(e.contains(S.sc))continue;
   var r=e.getBoundingClientRect(); if(r.width*r.height>vw*vh*0.7)continue;
   var o=e.style; e.__bsh=1;
   S.hid.push([e,o.getPropertyValue('opacity'),o.getPropertyPriority('opacity'),o.getPropertyValue('transition'),o.getPropertyPriority('transition')]);
   o.setProperty('transition','none','important'); o.setProperty('opacity','0','important');}
 };
 S.x=scrollX; S.y=S.sc.scrollTop;
 S.total=function(){return S.inner?S.sc.scrollHeight:docH();};
 var r=S.inner?S.sc.getBoundingClientRect():{left:0,top:0,width:innerWidth,height:innerHeight};
 S.sc.scrollTo(0,0);
 return {total:S.total(),vw:innerWidth,rx:r.left,ry:r.top,rw:r.width,rh:r.height,y0:S.y};
})()";

    private const string ShotStepJs = @"(function(y){var S=window.__brainShot,sc=S.sc;
 return new Promise(function(res){var done=false;
  function fin(){if(done)return;done=true;res({y:sc.scrollTop,total:S.total()});}
  sc.scrollTo(0,y);
  // pages add their pinned bars from scroll handlers, so look for them again after the scroll settles
  requestAnimationFrame(function(){requestAnimationFrame(function(){setTimeout(function(){
   try{S.hide();}catch(e){}
   requestAnimationFrame(function(){requestAnimationFrame(fin);});},150);});});
  setTimeout(fin,900);
 });})(__Y__)";

    // fixed / sticky bars would repeat in every frame — hide them after the first one
    private const string ShotHideFixedJs = @"(function(){var S=window.__brainShot; if(!S)return 0; S.hideOn=true; S.hide(); return S.hid.length;})()";

    private const string ShotRestoreJs = @"(function(){var S=window.__brainShot; if(!S)return 0;
 (S.hid||[]).forEach(function(a){var o=a[0].style;
  if(a[1])o.setProperty('opacity',a[1],a[2]);else o.removeProperty('opacity');
  if(a[3])o.setProperty('transition',a[3],a[4]);else o.removeProperty('transition');
  try{delete a[0].__bsh;}catch(e){}});
 if(S.style)S.style.remove();
 try{S.sc.scrollTo(S.inner?0:S.x,S.y);}catch(e){}
 delete window.__brainShot; return 1;})()";

    private const int ShotMaxFrames = 120;

    /// <summary>Whole-page PNG, or null when the page can't be captured this way
    /// (no eval, view hidden, bitmap would be too big...).</summary>
    private async Task<byte[]?> FullPageShotAsync(CancellationToken ct)
    {
        var wv = ResolveWebView();
        if (wv == IntPtr.Zero) return null;
        JsonElement? meta;
        try { meta = await EvaluateAsync(ShotPrepJs, false, ct); }
        catch { return null; }
        if (meta is not { ValueKind: JsonValueKind.Object } m) return null;

        double total = m.GetProperty("total").GetDouble();
        double vw = m.GetProperty("vw").GetDouble();
        double rx = m.GetProperty("rx").GetDouble(), ry = m.GetProperty("ry").GetDouble();
        double rw = m.GetProperty("rw").GetDouble(), rh = m.GetProperty("rh").GetDouble();
        NativeShell.ShotLog($"prep total={total} vw={vw} rect={rx},{ry} {rw}x{rh}");
        if (total < 1 || vw < 1 || rw < 1 || rh < 1) { await ShotRestoreAsync(); return null; }

        NativeShell.ShotCanvas? canvas = null;
        try
        {
            double scale = 0;
            double y = 0;
            for (var frame = 0; frame < ShotMaxFrames; frame++)
            {
                ct.ThrowIfCancellationRequested();
                var r = await EvaluateAsync(ShotStepJs.Replace("__Y__", ((long)Math.Round(y)).ToString()), true, ct);
                if (r is not { ValueKind: JsonValueKind.Object } st) break;
                var actual = st.GetProperty("y").GetDouble();
                total = Math.Max(total, st.GetProperty("total").GetDouble());

                var img = await SnapViewAsync(wv, ct);
                if (img == IntPtr.Zero) { NativeShell.ShotLog("grab failed"); break; }

                if (scale == 0)
                {
                    scale = NativeShell.ImageWidth(img) / vw; // device pixels per CSS pixel (retina and page zoom included)
                    var cw = (int)Math.Round(rw * scale);
                    var ch = (int)Math.Round(total * scale);
                    var maxH = (int)(NativeShell.MaxCanvasBytes / 4 / Math.Max(1, cw));
                    canvas = NativeShell.ShotCanvas.Create(cw, Math.Min(ch, Math.Min(maxH, 60000)));
                    NativeShell.ShotLog($"scale={scale} canvas={cw}x{ch}");
                    if (canvas is null) { NativeShell.ReleaseImage(img); break; }
                }

                img = NativeShell.CropImage(img, rx * scale, ry * scale, rw * scale, rh * scale);
                if (img == IntPtr.Zero) break;
                NativeShell.ShotLog($"frame {frame}: requested y={y} actual={actual} total={total}");
                NativeShell.ShotDump("frame" + frame, img);
                canvas!.Draw(img, (int)Math.Round(actual * scale));
                NativeShell.ReleaseImage(img);

                var shown = actual + rh;
                var clamped = actual < y - 1;                   // the page refused to scroll further
                if (clamped || shown >= total - 1 || (actual + rh) * scale >= canvas.Height) break;
                if (frame == 0) { try { await EvaluateAsync(ShotHideFixedJs, false, ct); } catch { } }
                y = actual + rh;
            }
            var outPng = canvas is null ? null : Controller.InvokeOnUi(() => canvas.ToPng());
            if (NativeShell.ShotDebug && outPng is not null) File.WriteAllBytes(Path.Combine(NativeShell.ShotDir, "brain-shot-final.png"), outPng);
            return outPng;
        }
        finally
        {
            canvas?.Dispose();
            await ShotRestoreAsync();
        }
    }

    private static readonly SemaphoreSlim SnapGate = new(1, 1);

    /// <summary>Visible area of a view as a retained CGImage (zero on failure).</summary>
    private async Task<IntPtr> SnapViewAsync(IntPtr wv, CancellationToken ct)
    {
        await SnapGate.WaitAsync(ct);
        try
        {
            var t = Controller.InvokeOnUi(() => Alive(wv) ? NativeShell.BeginSnapshot(wv) : null);
            if (t is null) return IntPtr.Zero;
            var done = await Task.WhenAny(t, Task.Delay(8000, ct));
            return done == t ? t.Result : IntPtr.Zero;
        }
        finally { SnapGate.Release(); }
    }

    private async Task ShotRestoreAsync()
    {
        try { await EvaluateAsync(ShotRestoreJs, false, CancellationToken.None); } catch { }
    }

    // ---------------- helpers ----------------

    public override void SetPageMuted(bool muted)
    {
        var wv = _webview;
        if (wv == IntPtr.Zero) return;
        Controller.InvokeOnUi(() => { if (Alive(wv)) NativeShell.SetMuted(wv, muted); });
    }

    private Timer? _audioTimer;
    private bool _audible;

    /// <summary>Polls WKWebView's native "is playing audio" flag so the tab
    /// shows a speaker while sound plays; only pushes on change.</summary>
    private void StartAudioWatcher()
    {
        _audioTimer = new Timer(_ =>
        {
            try
            {
                var wv = _webview;
                if (wv == IntPtr.Zero) return;
                var on = Controller.InvokeOnUi(() => NativeShell.IsPlayingAudio(wv));
                if (on == _audible) return;
                _audible = on;
                Controller.SetPageAudible(on);
            }
            catch { /* webview gone or transitioning */ }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(700));
    }

    /// <summary>URL the web view is showing right now (native, no JS).</summary>
    internal string? NativeUrl()
    {
        var wv = _webview;
        if (wv == IntPtr.Zero) return null;
        try { return Controller.InvokeOnUi(() => Alive(wv) ? NativeShell.Url(wv) : null); }
        catch { return null; }
    }

    private int _watchTick;
    private void StartWatcher()
    {
        StartAudioWatcher();
        _watcher = new Timer(_ =>
        {
            try
            {
                // When idle, only check occasionally (~2.5s). When loading, check every tick.
                if (!_loading && (Interlocked.Increment(ref _watchTick) % 5 != 0))
                    return;

                var loading = PageLoading;
                if (loading) { RaiseLoadStarted(); _sawLoad = true; }
                if (loading && _webview is var rw && rw != IntPtr.Zero && (Controller.DocOwner ?? Tab) is { Receiving: false } rt
                    && Controller.InvokeOnUi(() => Alive(rw) ? NativeShell.Progress(rw) : 0.0) >= 0.15)
                    Controller.MarkReceiving(rt);

                var age = DateTime.UtcNow - _loadStartAt;
                if (_loading && (!loading && _sawLoad || !_sawLoad && age > TimeSpan.FromSeconds(4) || age > TimeSpan.FromSeconds(60)))
                    RaiseLoadCompleted();

                // Native URL inspection — zero JS evaluation, zero allocations, zero CPU waste
                var wv = _webview;
                if (wv != IntPtr.Zero)
                {
                    var url = Controller.InvokeOnUi(() => NativeShell.Url(wv));
                    if (!string.IsNullOrEmpty(url) && url != _watchedUrl)
                    {
                        _watchedUrl = url;
                        // Right after a tab switch the view still shows the PREVIOUS
                        // tab's page; stamping it onto the new owner is what made two
                        // tabs end up on the same site.
                        if (Controller.IsStaleDocUrl(url)) return;
                        Controller.ClearStaleDoc();
                        // the shared webview shows the doc owner's page, not necessarily the driver's own tab
                        if (MessageTrust.IsInternalUrl(url)) return; // only the host names BrAIn's own pages
                        BrowserController.SetTabUrl(Controller.DocOwner ?? Tab, url);
                        if (!loading) { RaiseLoadStarted(); RaiseLoadCompleted(); }
                    }
                }
            }
            catch { /* page transitioning or webview gone */ }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
    }

    /// <summary>Per-tab watcher: one native read per tick (loading flag, URL,
    /// audio) for THIS tab's view only. Idle tabs are checked every ~1.5s, loading
    /// tabs every tick — and because the view is the tab's own, nothing read here
    /// can belong to another tab.</summary>
    private void StartTabWatcher()
    {
        _tabTimer = new Timer(_ =>
        {
            try
            {
                if (!_loading && (Interlocked.Increment(ref _watchTick) % 3 != 0)) return;
                var wv = _webview;
                if (wv == IntPtr.Zero || Tab.IsClosed) return;
                var (loading, url, audible, prog) = Controller.InvokeOnUi(() => NativeShell.TabsHas(wv)
                    ? (NativeShell.IsLoading(wv), NativeShell.Url(wv), NativeShell.IsPlayingAudio(wv), NativeShell.Progress(wv))
                    : (false, (string?)null, false, 0.0));

                if (audible != _audible) { _audible = audible; Controller.SetTabAudible(Tab, audible); }

                if (loading) { RaiseLoadStarted(); _sawLoad = true; }
                if (loading && prog >= 0.15) Controller.MarkReceiving(Tab);
                var age = DateTime.UtcNow - _loadStartAt;
                if (_loading && (!loading && _sawLoad || !_sawLoad && age > TimeSpan.FromSeconds(4) || age > TimeSpan.FromSeconds(60)))
                    RaiseLoadCompleted();

                if (!string.IsNullOrEmpty(url) && url != _watchedUrl)
                {
                    _watchedUrl = url;
                    // Raw-HTML pages (start page, history…) and empty views report
                    // about:blank; their logical URL is tracked by the controller. No about: address is ever taken from the
                    // engine: a page can send a tab to "about:passwords" itself, and that must not make it one of BrAIn's pages.
                    if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
                    BrowserController.SetTabUrl(Tab, url);
                    if (!loading) { RaiseLoadStarted(); RaiseLoadCompleted(); }
                }
            }
            catch { /* view transitioning or closed */ }
        }, null, TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(500));
    }

    public override async ValueTask DisposeAsync()
    {
        _webview = IntPtr.Zero;
        try { if (_tabTimer is not null) await _tabTimer.DisposeAsync(); } catch { }
        try { if (_watcher is not null) await _watcher.DisposeAsync(); } catch { }
        try { if (_audioTimer is not null) await _audioTimer.DisposeAsync(); } catch { }
    }
}
