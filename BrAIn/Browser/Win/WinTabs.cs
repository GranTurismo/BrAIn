using System.Collections.Concurrent;
using System.Drawing;
using Microsoft.Web.WebView2.Core;

namespace BrAIn.Browser.Win;

/// <summary>
/// Windows per-tab views: every tab owns a WebView2 controller parented to the
/// main window, so switching tabs shows another view instead of reloading one
/// shared page (the Windows counterpart of Browser/Mac/WkTabs.cs).
///
/// Threading: WebView2 objects are bound to the UI thread. Every COM call goes
/// through <c>_ui</c> (Photino's Invoke — runs inline when already on the UI
/// thread); async completions are awaited from pool threads, never touched there.
///
/// All views share one WebView2 environment. It is created with the same user-data
/// folder and browser arguments as Photino's own webview, so both live in one
/// browser process; if the runtime refuses that combination a private environment
/// (own folder, own debugging port) is used instead.
///
/// On a PC joined to a company's Microsoft Entra ID the tabs have an environment of their own on purpose: only there may
/// WebView2 use the Windows account (<see cref="WorkSignIn"/>), and Photino's webview can't be created with that option.
/// </summary>
internal sealed class WinTabs
{
    internal sealed class View
    {
        public Guid TabId;
        public string Marker = "";
        public readonly string Token = ViewAuth.NewToken();
        public bool FromSpare;
        public Rectangle LastBounds;
        public CoreWebView2Controller Controller = null!;
        public CoreWebView2 Core = null!;
        public volatile bool Visible;
        public volatile bool Closed;
        public volatile bool Audible;
        public volatile bool Suspended;
        public bool InPrivate;
        public bool Ghost;    // InPrivate view on the named ghost profile (Ghost mode, "Keep my cookies & logins")
        public bool Seeded;   // ... and that profile already holds its copy of the user's cookies
        public IntPtr Hwnd;   // the controller's top-level child window of the main window
        public CancellationTokenSource? SuspendCts;
        public TaskCompletionSource? NavDone;
        public string? MainFrame;   // the main document's DevTools id (WinHelp)
    }

    internal sealed record EnvConfig(string Folder, string Args, int Port, bool Shared = false, bool WindowsSignIn = false);

    /// <summary>How the address of a document BrAIn rendered itself starts (NavigateToString). No web page can get a tab to such an address.</summary>
    internal const string OwnDocument = "data:text/html;charset=utf-8;base64,";
    private const string EmptyTab = "data:text/html;charset=utf-8,%3Ctitle%3E";

    /// <summary>The bridge between BrAIn's own scripts and the host, the same as on macOS (see WkTabs.ShimFor): what chrome.js and brain.js
    /// send carries this view's secret (ViewAuth), and BrAIn's own pages add the per-launch mark. Page scripts get neither: the handle the
    /// two libraries pick up while they start is gone before any page script runs, and window.external only passes on what is harmless.</summary>
    internal static string ShimFor(string token) =>
        "(function(){if(window.top!==window||window.__brainShim)return;var T='" + token + "',S=String,apply=Reflect.apply,H=null,P=null,A=null;" +
        "try{H=window.chrome.webview;P=H.postMessage;A=H.addEventListener}catch(e){}" +
        "function raw(s){if(P){try{apply(P,H,[s])}catch(e){}}}" +
        "var internal=false;try{internal=location.href==='about:blank'&&!window.opener||location.href.indexOf('" + OwnDocument + "')===0}catch(e){}" +
        "function recv(f){if(A)try{apply(A,H,['message',function(e){f(e.data)}])}catch(e){}}" +
        "function send(m){var k='';if(internal){try{var x=window.__brainInt;if(typeof x==='string'&&x.length===32)k='#'+x+'|'}catch(e){}}raw(T+'|'+k+S(m))}" +
        "function reply(m){m=S(m);if(m.indexOf('{\"b\":1,')===0||m.indexOf('{\"b\": 1,')===0||m.indexOf('brain:usran:')===0||m.indexOf('brain:usrerr:')===0)raw(m)}" +
        "try{Object.defineProperty(window,'__brainCap',{value:{send:send,recv:recv},writable:true,configurable:true,enumerable:false})}catch(e){}" +
        "window.external=internal?{sendMessage:send,receiveMessage:recv}:{sendMessage:reply,receiveMessage:function(){}};" +
        "Object.defineProperty(window,'__brainShim',{value:1,writable:false,configurable:false,enumerable:false});" +
        "})();\n";

    private readonly Action<Action> _ui;
    private readonly Func<IntPtr> _hwnd;
    private readonly bool _grantPermissions;
    private readonly ConcurrentDictionary<Guid, View> _views = _live;
    private static readonly ConcurrentDictionary<Guid, View> _live = new(); // one set of tabs per process
    private readonly SemaphoreSlim _createLock = new(1, 1);   // one controller at a time: its HWND is found by diffing the children
    private CoreWebView2Environment? _env;
    internal CoreWebView2Environment? Env => _env;

    internal Action<Action> Ui => _ui;
    internal static WinTabs? Current { get; private set; }

    // While a helper is in control ("Get help", see BrowserController.Help.cs). UI thread.
    public Downloads? Downloads;
    /// <summary>(tab's window) → true: the download that starts there is stopped.</summary>
    public Func<IntPtr, bool>? BlockDownload;
    /// <summary>True: what starts now came of the helper. A link to another app is stopped (tell = true says so to both sides).</summary>
    public Func<bool, bool>? BlockApp;

    /// <summary>Makes one of BrAIn's own views (WinBar) in the same browser process. It takes its turn with the page views, whose windows
    /// are told apart by what appeared while they were made.</summary>
    internal async Task<T> NewChromeAsync<T>(Func<CoreWebView2Environment, Task<T>> make, int seconds = 20)
    {
        await _createLock.WaitAsync();
        try { return await Run(() => make(_env ?? throw new InvalidOperationException("WebView2 environment not created")), _ui).WaitAsync(TimeSpan.FromSeconds(seconds)); }
        finally { _createLock.Release(); }
    }

    public int Port { get; private set; }
    public bool SharedEnvironment { get; private set; }
    /// <summary>Microsoft's sign-in pages may use the Windows account in these views (<see cref="WorkSignIn"/>).</summary>
    public bool WindowsSignIn { get; private set; }
    /// <summary>False when this WebView2 Runtime can't make InPrivate views (they need runtime 101 or newer): private
    /// tabs are refused then, since a regular view would put their data into the user's normal profile.</summary>
    public bool PrivateSupported { get; private set; } = true;

    public Action<Guid, string>? OnMessage;
    public Action<Guid, bool>? OnAudible;
    public Action<Guid, string>? OnNewTab; // (opener tab, url)
    /// <summary>Quick controls: (tab id, opener URL, popup URL) → true drops the new-window request (pop-ups blocked there).</summary>
    public Func<Guid, string, string, bool>? BlockPopup;
    /// <summary>A page entered or left its own fullscreen (a video player's button). UI thread.</summary>
    public Action<Guid, bool>? OnFullScreen;
    public Action<string>? Log;

    /// <summary>How long a hidden tab stays warm before its renderer is suspended.</summary>
    public TimeSpan SuspendAfter { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Opt-in (BRAIN_SUSPEND=1): hidden tabs get WebView2's low-memory hint at once and are
    /// suspended after <see cref="SuspendAfter"/>. Off by default — it makes switching back repaint from
    /// scratch and freezes background JS.</summary>
    public bool SuspendEnabled { get; set; }

    /// <summary>Keep one blank, hidden view ready so a new tab doesn't pay for controller creation.</summary>
    public bool PrewarmEnabled { get; set; } = true;

    public WinTabs(Action<Action> ui, Func<IntPtr> hwnd, bool grantPermissions)
    {
        _ui = ui;
        _hwnd = hwnd;
        _grantPermissions = grantPermissions;
        Current = this;
    }

    internal static Task<T> Run<T>(Func<Task<T>> start, Action<Action> ui)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui(() =>
        {
            try
            {
                start().ContinueWith(t =>
                {
                    if (t.IsFaulted) tcs.TrySetException(t.Exception!.GetBaseException());
                    else if (t.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult(t.Result);
                }, TaskScheduler.Default);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    // ------------------------------------------------------------------
    // Environment
    // ------------------------------------------------------------------

    /// <summary>Creates the environment: <paramref name="shared"/> first (one browser
    /// process with Photino's webview), <paramref name="fallback"/> if that is refused.</summary>
    public async Task InitializeAsync(EnvConfig shared, EnvConfig fallback)
    {
        try
        {
            _env = await CreateEnvAsync(shared).WaitAsync(TimeSpan.FromSeconds(8));
            if (!shared.Shared) await StartBrowserAsync();
            Port = shared.Port;
            SharedEnvironment = shared.Shared;
            WindowsSignIn = shared.WindowsSignIn;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"{(shared.Shared ? "shared " : "")}WebView2 environment refused ({ex.GetType().Name}: {ex.Message}); using {(fallback.Shared ? "Photino's" : "a private one")}");
            _env = await CreateEnvAsync(fallback).WaitAsync(TimeSpan.FromSeconds(8));
            if (!fallback.Shared) await StartBrowserAsync();
            Port = fallback.Port;
            SharedEnvironment = fallback.Shared;
            WindowsSignIn = fallback.WindowsSignIn;
        }
        PrivateSupported = ProbePrivate();
    }

    /// <summary>Whether the runtime offers InPrivate controller options (ICoreWebView2Environment10). When the probe itself
    /// can't run, true: <see cref="BuildViewAsync"/> still refuses to build a private tab without them.</summary>
    private bool ProbePrivate()
    {
        bool? ok = null;
        try
        {
            _ui(() =>
            {
                try
                {
                    var o = _env!.CreateCoreWebView2ControllerOptions();
                    o.IsInPrivateModeEnabled = true;
                    ok = true;
                }
                catch (Exception ex)
                {
                    ok = false;
                    Log?.Invoke("this WebView2 Runtime has no InPrivate views; private tabs are off: " + ex.Message);
                }
            });
        }
        catch { /* UI thread gone: leave it to BuildViewAsync */ }
        return ok ?? true;
    }

    /// <summary>An environment of its own has no browser process, so no debugging port to connect to, until its first view is
    /// made (in the shared one Photino's view already runs). That view is kept as the spare: the first tab takes it.</summary>
    private async Task StartBrowserAsync()
    {
        // BuildViewAsync knows a view's window as the one that was not there before: Photino's must be there already, or it could
        // be taken for the tab's and its empty page raised above everything
        var photino = false;
        for (var until = DateTime.UtcNow.AddSeconds(8); !photino && DateTime.UtcNow < until;)
        {
            _ui(() => photino = Native.Win32.DirectChildren(_hwnd()).Count > 0);
            if (!photino) await Task.Delay(25);
        }
        if (!photino) Log?.Invoke("Photino's own view did not appear within 8 s; going on without it");
        var first = await BuildViewAsync(Guid.NewGuid(), false, 100, "braintab-spare" + Guid.NewGuid().ToString("N")[..8]);
        Volatile.Write(ref _spare, Task.FromResult(first));
    }

    private Task<CoreWebView2Environment> CreateEnvAsync(EnvConfig c) =>
        Run(() =>
        {
            var opts = new CoreWebView2EnvironmentOptions();
            if (!string.IsNullOrEmpty(c.Args)) opts.AdditionalBrowserArguments = c.Args;
            if (c.WindowsSignIn) opts.AllowSingleSignOnUsingOSPrimaryAccount = true;
            return CoreWebView2Environment.CreateAsync(null, c.Folder, opts);
        }, _ui);

    // ------------------------------------------------------------------
    // Views
    // ------------------------------------------------------------------

    /// <summary>Creates a hidden view navigated to a blank data URL containing <c>marker</c> — the marker
    /// lets the CDP driver find this view's page target among all of them.</summary>
    public async Task<View> CreateViewAsync(Guid tabId, bool priv, int zoomPercent, string marker, bool ghostLogins = false)
    {
        if (!priv)
        {
            var spare = Interlocked.Exchange(ref _spare, null);
            if (spare is not null)
            {
                try
                {
                    var v = await spare;
                    if (!v.Closed)
                    {
                        _views.TryRemove(new KeyValuePair<Guid, View>(v.TabId, v));
                        v.TabId = tabId;
                        v.FromSpare = true;
                        _views[tabId] = v;
                        SetZoom(v, zoomPercent);
                        return v;
                    }
                }
                catch { /* the spare failed to build — make a fresh one below */ }
            }
        }
        return await BuildViewAsync(tabId, priv, zoomPercent, marker, ghostLogins && priv);
    }

    private Task<View>? _spare;

    private readonly SemaphoreSlim _ghostSeedLock = new(1, 1);

    /// <summary>Copies the cookies of the normal profile into the ghost profile — once per life of that
    /// in-memory profile (it is gone when its last view closes). One way only: whatever the ghost views
    /// set afterwards never reaches the real profile. Best effort; on any failure the view opens with
    /// what was copied, and the user simply is not signed in.</summary>
    private async Task SeedGhostCookiesAsync(View ghost)
    {
        await _ghostSeedLock.WaitAsync();
        try
        {
            // a live ghost view that was already seeded means the profile holds its copy
            if (_views.Values.Any(v => v.Ghost && v.Seeded && !v.Closed && !ReferenceEquals(v, ghost))) { ghost.Seeded = true; return; }
            var src = _views.Values.FirstOrDefault(v => !v.InPrivate && !v.Closed && v.Core is not null);
            if (src is null) { Log?.Invoke("ghost cookie copy: no normal view to copy from"); return; }
            var cookies = await Run(() => src.Core.CookieManager.GetCookiesAsync(null), _ui).WaitAsync(TimeSpan.FromSeconds(5));
            _ui(() =>
            {
                var mgr = ghost.Core.CookieManager;
                foreach (var c in cookies)
                    try { mgr.AddOrUpdateCookie(mgr.CopyCookie(c)); } catch { /* one odd cookie must not stop the rest */ }
            });
            ghost.Seeded = true;
        }
        catch (Exception ex) { Log?.Invoke("ghost cookie copy failed: " + ex.Message); }
        finally { _ghostSeedLock.Release(); }
    }

    /// <summary>Starts building the spare view in the background (no-op if one exists).</summary>
    public void PrewarmSpare(int zoomPercent)
    {
        if (!PrewarmEnabled || _env is null || Volatile.Read(ref _spare) is not null) return;
        var t = BuildViewAsync(Guid.NewGuid(), false, zoomPercent, "braintab-spare" + Guid.NewGuid().ToString("N")[..8]);
        if (Interlocked.CompareExchange(ref _spare, t, null) is not null) return;
        t.ContinueWith(r =>
        {
            if (r.IsFaulted) { Log?.Invoke("spare view failed: " + r.Exception!.GetBaseException().Message); Interlocked.CompareExchange(ref _spare, null, t); }
        }, TaskScheduler.Default);
    }

    /// <summary>Name of the in-memory profile ghost tabs with cookies share — apart from the plain InPrivate
    /// profile of ordinary private tabs, which must stay clean.</summary>
    private const string GhostProfile = "brainghost";

    private async Task<View> BuildViewAsync(Guid tabId, bool priv, int zoomPercent, string marker, bool ghostLogins = false)
    {
        var env = _env ?? throw new InvalidOperationException("WebView2 environment not created");
        var view = new View { TabId = tabId, Marker = marker };

        await _createLock.WaitAsync();
        try
        {
        var before = new List<IntPtr>();
        _ui(() => before = Native.Win32.DirectChildren(_hwnd()));
        CoreWebView2Controller controller;
        if (priv)
        {
            controller = null!;
            if (ghostLogins)
            {
                try
                {
                    controller = await Run(() =>
                    {
                        var o = env.CreateCoreWebView2ControllerOptions();
                        o.IsInPrivateModeEnabled = true;
                        o.ProfileName = GhostProfile;
                        return env.CreateCoreWebView2ControllerAsync(_hwnd(), o);
                    }, _ui).WaitAsync(TimeSpan.FromSeconds(20));
                    view.InPrivate = true;
                    view.Ghost = true;
                }
                catch (Exception ex)
                {
                    // No named in-private profile here: an ordinary clean private view below
                    // (the user's cookies are never copied into the shared private profile).
                    Log?.Invoke("ghost profile unavailable, opening a clean private view: " + ex.Message);
                }
            }
            if (controller is null)
            try
            {
                controller = await Run(() =>
                {
                    var o = env.CreateCoreWebView2ControllerOptions();
                    o.IsInPrivateModeEnabled = true;
                    return env.CreateCoreWebView2ControllerAsync(_hwnd(), o);
                }, _ui).WaitAsync(TimeSpan.FromSeconds(20));
                view.InPrivate = true;
            }
            catch (Exception ex)
            {
                // No InPrivate view (a runtime older than 101, or it failed to build). A regular view instead would put
                // this tab's cookies, logins and storage into the user's normal profile, shared with every normal tab, and
                // nothing wipes them when it closes (nor could wipe only this tab's share): the private tab is not opened.
                Log?.Invoke("InPrivate view unavailable, the private tab is not opened: " + ex.Message);
                throw new NotSupportedException("A private tab could not be opened: this WebView2 Runtime has no InPrivate views.", ex);
            }
        }
        else
            controller = await Run(() => env.CreateCoreWebView2ControllerAsync(_hwnd()), _ui).WaitAsync(TimeSpan.FromSeconds(20));

        view.Controller = controller;
        _ui(() =>
        {
            Configure(view, zoomPercent);
            // Photino's own (hidden-by-us) bootstrap view is a sibling; the new child is this controller's window
            view.Hwnd = Native.Win32.DirectChildren(_hwnd()).FirstOrDefault(h => !before.Contains(h));
        });
        _views[tabId] = view;
        }
        finally { _createLock.Release(); }

        // (The bridge between BrAIn's scripts and the host is part of the script CdpDriver registers: the private handle it makes must be
        // gone again in the same breath, before any page script runs.)

        // Ghost tab that keeps the user's cookies: fill its in-memory profile before any page loads.
        if (view.Ghost) await SeedGhostCookiesAsync(view);

        // A real (cross-document) navigation, so NavigationCompleted is certain to fire; the data URL
        // carries the marker and paints the window colour instead of a white flash.
        var done = Arm(view);
        var blank = EmptyTab + marker +
            "%3C%2Ftitle%3E%3Cbody%20style%3D%22background%3A%230b0d12%22%3E%3C%2Fbody%3E";
        _ui(() => view.Core.Navigate(blank));
        await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(6)));
        return view;
    }

    private void Configure(View v, int zoomPercent)
    {
        var c = v.Controller;
        var core = c.CoreWebView2;
        v.Core = core;

        var s = core.Settings;
        s.AreDevToolsEnabled = false;            // our own DevTools live in the page
        s.IsZoomControlEnabled = true;
        s.IsStatusBarEnabled = false;            // and so does the address of the link below the pointer

        Paper(false);
        c.IsVisible = false;
        c.ZoomFactor = Math.Max(0.25, zoomPercent / 100.0);
        Refit(v);

        c.GotFocus += (_, _) => WinBar.PageHasFocus();
        // What lies behind a page that sets no background: white for websites, as in every browser (their text is black then), and the
        // window's own colour for BrAIn's pages and an empty tab, so those never flash white.
        void Paper(bool site) { try { c.DefaultBackgroundColor = site ? Color.White : Color.FromArgb(255, 11, 13, 18); } catch { } }
        core.ContentLoading += (_, _) =>
        {
            var at = core.Source ?? "";
            Paper(!at.StartsWith("about:", StringComparison.OrdinalIgnoreCase) && !at.StartsWith(OwnDocument, StringComparison.Ordinal)
                && !at.StartsWith(EmptyTab, StringComparison.Ordinal));
        };
        core.WebMessageReceived += (_, e) =>
        {
            string m;
            try { m = e.TryGetWebMessageAsString(); } catch { return; }
            if (ViewAuth.Accept(v.Token, m) is { } ours) OnMessage?.Invoke(v.TabId, ours);
        };
        core.PermissionRequested += (_, e) =>
        {
            if (_grantPermissions) e.State = CoreWebView2PermissionState.Allow;
        };
        core.NewWindowRequested += (_, e) =>
        {
            // Plain target=_blank / window.open links become tabs. Sized popups (OAuth, payment
            // windows) keep the engine's own window so they retain their window.opener link.
            var f = e.WindowFeatures;
            var uri = e.Uri ?? "";
            // Handled without a NewWindow: nothing opens and window.open returns null
            if (BlockPopup?.Invoke(v.TabId, core.Source ?? "", uri) == true) { e.Handled = true; return; }
            var helper = BlockApp?.Invoke(false) == true; // such a window would be outside of what BrAIn watches over: for a helper it is a tab like the others
            if ((f.HasSize || f.HasPosition) && !helper) return;
            if (helper) e.Handled = true;
            if (!uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            e.Handled = true;
            OnNewTab?.Invoke(v.TabId, uri);
        };
        core.IsDocumentPlayingAudioChanged += (_, _) =>
        {
            try { v.Audible = core.IsDocumentPlayingAudio; } catch { return; }
            OnAudible?.Invoke(v.TabId, v.Audible);
            if (!v.Audible && !v.Visible) ScheduleSuspend(v);
        };
        // The fullscreen element fills this view, which only fills the window: the controller
        // makes the window itself fullscreen for as long as the page is.
        core.ContainsFullScreenElementChanged += (_, _) =>
        {
            bool on;
            try { on = core.ContainsFullScreenElement; } catch { return; }
            OnFullScreen?.Invoke(v.TabId, on);
        };
        if (Downloads is { } list)
        {
            core.DownloadStarting += (_, e) =>
            {
                try { WinDownloads.Starting(e, list, _ui, BlockDownload?.Invoke(v.Hwnd) == true); }
                catch (Exception ex) { e.Cancel = true; Log?.Invoke("a download could not be started: " + ex.Message); }
            };
            try { core.Profile.DefaultDownloadFolderPath = list.Dir; } catch { } // for the windows the engine opens itself (sized popups)
        }
        try
        {
            core.LaunchingExternalUriScheme += (_, e) =>
            {
                if (BlockApp?.Invoke(true) == true) e.Cancel = true;
#if BRAIN_TEST
                else { Log?.Invoke("would open another app for " + e.Uri.Split(':')[0]); e.Cancel = true; }
#endif
            };
        }
        catch (Exception ex) { Log?.Invoke("links to other apps can't be held back by this WebView2 Runtime: " + ex.Message); AppsGuarded = false; }
        core.NavigationCompleted += (_, _) => v.NavDone?.TrySetResult();
        core.ProcessFailed += (_, e) => Log?.Invoke($"WebView2 process failed ({e.ProcessFailedKind}) in tab {v.TabId.ToString("N")[..8]}");
    }

    private static Task Arm(View v)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        v.NavDone = tcs;
        return tcs.Task;
    }

    private void Refit(View v)
    {
        var (w, h) = Native.Win32.ClientSize(_hwnd());
        if (w <= 0 || h <= 0) return;
        var at = WinBar.PageArea(w, h) ?? new Rectangle(0, 0, w, h);
        if (v.LastBounds == at) return;   // a no-op resize still makes Chromium re-layout the page
        v.LastBounds = at;
        v.Controller.Bounds = at;
    }

    /// <summary>Makes <paramref name="view"/> the visible one; every other view is hidden (and
    /// later suspended). The new view is shown first so the window never flashes empty.</summary>
    public void Show(View view)
    {
        _ui(() =>
        {
            if (view.Closed) return;
            Refit(view);
            view.Controller.IsVisible = true;
            view.Visible = true;
            Native.Win32.BringToTop(view.Hwnd);   // above Photino's bootstrap view (and any view shown earlier)
            WinBar.Raise();                       // and the toolbar above them all
            WinOverlay.Shown(view.Hwnd);
            CancelSuspend(view);
            Resume(view);
            if (SuspendEnabled) SetMemory(view, low: false);
            foreach (var o in _views.Values)
            {
                if (ReferenceEquals(o, view) || !o.Visible) continue;
                o.Controller.IsVisible = false;
                o.Visible = false;
                if (SuspendEnabled) { SetMemory(o, low: true); ScheduleSuspend(o); }
            }
            if (!WinBar.HasFocus) // someone typing an address keeps typing it
                try { view.Controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
        });
    }

    public void FocusView(View view) => _ui(() =>
    {
        try { if (!view.Closed && view.Visible) view.Controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
    });

    public void RefitAll() => _ui(() =>
    {
        WinBar.Layout();
        foreach (var v in _views.Values)
            try { if (!v.Closed) Refit(v); } catch { }
    });

    public void NotifyMoved() => _ui(() =>
    {
        WinBar.Moved();
        foreach (var v in _views.Values)
            try { if (!v.Closed) v.Controller.NotifyParentWindowPositionChanged(); } catch { }
    });

    public void Push(View view, string json) => _ui(() =>
    {
        try { if (!view.Closed) view.Core.PostWebMessageAsString(json); } catch { }
    });

    public bool Has(View view) => !view.Closed;

    /// <summary>False when this WebView2 Runtime (older than 115) opens other apps without asking first: then there is no "Get help".</summary>
    internal static bool AppsGuarded { get; private set; } = true;

    /// <summary>The view by its window.</summary>
    internal static View? Of(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) foreach (var v in _live) if (v.Value.Hwnd == hwnd && !v.Value.Closed) return v.Value;
        return null;
    }

    /// <summary>UI thread. The page's zoom (1 = 100 %).</summary>
    internal static double ZoomOf(IntPtr hwnd) { try { return Of(hwnd)?.Controller.ZoomFactor ?? 1; } catch { return 1; } }

    /// <summary>UI thread. The address the view shows right now.</summary>
    internal static string? UrlOf(IntPtr hwnd) { try { return Of(hwnd)?.Core.Source; } catch { return null; } }

    /// <summary>The address the view shows right now (already the new page at document start,
    /// before the host's own record of the tab catches up).</summary>
    public string? Url(View view)
    {
        string? u = null;
        _ui(() => { try { if (!view.Closed) u = view.Core.Source; } catch { } });
        return u;
    }

    public void SetZoom(View view, int percent) => _ui(() =>
    {
        try { if (!view.Closed) view.Controller.ZoomFactor = Math.Max(0.25, percent / 100.0); } catch { }
    });

    public void SetZoomAll(int percent) => _ui(() =>
    {
        foreach (var v in _views.Values)
            try { if (!v.Closed) v.Controller.ZoomFactor = Math.Max(0.25, percent / 100.0); } catch { }
    });

    public void SetMuted(View view, bool muted) => _ui(() =>
    {
        try { if (!view.Closed) view.Core.IsMuted = muted; } catch { }
    });

    /// <summary>Loads an HTML document (about: pages); completes when the navigation finishes.</summary>
    public async Task NavigateToStringAsync(View view, string html)
    {
        var done = Arm(view);
        _ui(() => { if (!view.Closed) view.Core.NavigateToString(html); });
        await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(15)));
    }

    public void Destroy(View view)
    {
        // value-checked: a rebuilt view for the same tab may already have taken the slot
        _views.TryRemove(new KeyValuePair<Guid, View>(view.TabId, view));
        _ui(() =>
        {
            if (view.Closed) return;
            view.Closed = true;
            WinOverlay.Gone(view.Hwnd);
            CancelSuspend(view);
            try { view.Controller.IsVisible = false; } catch { }
        });
        // Controller.Close() runs on the UI thread and can stall it while the renderer is torn down:
        // let the switch to the neighbouring tab finish painting first.
        Task.Delay(TimeSpan.FromMilliseconds(600)).ContinueWith(_ =>
        {
            try { _ui(() => { try { view.Controller.Close(); } catch { } }); } catch { }
        }, TaskScheduler.Default);
    }

    public void CloseAll()
    {
        foreach (var v in _views.Values.ToList()) Destroy(v);
    }

    /// <summary>Makes sure a view can run JS again (agent calls / CDP need a live renderer).</summary>
    public void EnsureResumed(View view)
    {
        if (view.Suspended) _ui(() => Resume(view));
    }

    // ------------------------------------------------------------------
    // Background savings: low-memory hint right away, full suspend after a delay
    // ------------------------------------------------------------------

    private static void SetMemory(View v, bool low)
    {
        try
        {
            v.Core.MemoryUsageTargetLevel = low
                ? CoreWebView2MemoryUsageTargetLevel.Low
                : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch { /* runtime without the API */ }
    }

    private void Resume(View v)
    {
        if (!v.Suspended) return;
        v.Suspended = false;
        try { v.Core.Resume(); } catch { }
    }

    private void CancelSuspend(View v)
    {
        try { v.SuspendCts?.Cancel(); } catch { }
        v.SuspendCts = null;
    }

    private void ScheduleSuspend(View v, int attempt = 0)
    {
        if (!SuspendEnabled || v.Closed) return;
        CancelSuspend(v);
        var cts = v.SuspendCts = new CancellationTokenSource();
        var token = cts.Token;
        Task.Delay(attempt == 0 ? SuspendAfter : TimeSpan.FromSeconds(20), token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            try
            {
                _ui(() =>
                {
                    if (v.Closed || v.Visible || v.Suspended || v.Audible || token.IsCancellationRequested) return;
                    v.Core.TrySuspendAsync().ContinueWith(r =>
                    {
                        if (r.IsCompletedSuccessfully && r.Result) v.Suspended = true;
                        else if (attempt < 3 && !token.IsCancellationRequested) _ui(() => ScheduleSuspend(v, attempt + 1));
                    }, TaskScheduler.Default);
                });
            }
            catch { /* window closing */ }
        }, TaskScheduler.Default);
    }
}
