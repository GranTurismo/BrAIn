using System.Diagnostics;
using System.Text.Json;

namespace BrAIn.Browser;

/// <summary>
/// "Watch this" (see <see cref="Watches"/>): the scheduler, the checks and how a change reaches the user.
///   add        right-click → Watch this (chrome.js sends wtadd with the element's selector and text; the address, title and icon are
///              the tab's own) or the browser_watch tool. Private and Ghost tabs can't add: the checks use the profile's normal sign-ins.
///   check      one at a time, in a hidden view (<see cref="WatchView"/>): load, wait until the element's text holds still, read it.
///   change     a card drops from the toolbar and rolls the old value into the new one (b:120, to the toolbar's own view only, never to a
///              web page: it names another site's page). Not in front: the Dock icon bounces once (Linux: the window asks for attention)
///              and the card waits until BrAIn is. about:watches lists everything (b:121); the ⋮ menu counts the unseen changes (state.wt).
///   open       opens the page and, once it has loaded, points at the element with what it was before (b:122, to that page only, and only
///              while the tab still shows the watched site: the values came from that site).
/// Commands: wtadd from a web page needs a person's real click (MessageTrust.PersonOnlyFromPage); wtget / wtset / wtdel / wtnow belong to
/// about:watches; wtseen / wtopen also come from the toolbar's card.
/// </summary>
public sealed partial class BrowserController
{
    private Timer? _watchTimer;
    private int _watchBusy;                                  // 1 while a check runs: one hidden page at a time
    private volatile string? _watchChecking;                 // the watch being checked (about:watches shows it)
    private readonly List<Watches.Change> _watchCards = new(); // changes not shown yet (lock on the list)
    private int _watchUnseen = -1;                           // last unseen count the toolbar was told
    private bool _watchAttention;                            // Linux: the window asked for attention

    private void InitWatches()
    {
        Watches.Init(_storeDir);
        Watches.Changed = OnWatchesChanged;
        if (!WatchView.Supported) return;
        _watchTimer = new Timer(_ => WatchTick(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(4));
    }

    private void OnWatchesChanged()
    {
        PushWatchesPages();
        var unseen = Watches.UnseenCount();
        if (Interlocked.Exchange(ref _watchUnseen, unseen) != unseen)
            try { InvokeOnUi(PushChromeStateAll); } catch { /* no window yet */ }
    }

    /// <summary>The chrome state's watch summary: how many, how many changed since the user last looked.</summary>
    private object WatchUiState() => new { n = Watches.List().Count, u = Watches.UnseenCount(), ok = WatchView.Supported };

    private void WatchTick()
    {
        try
        {
            FlushWatchCards();
            if (_mainWindow is null || Volatile.Read(ref _watchBusy) != 0) return;
            var w = Watches.Due(Watches.Now);
            if (w is null || Interlocked.CompareExchange(ref _watchBusy, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try { await CheckWatchAsync(w, quiet: false); }
                catch (Exception ex) { Log("watch: check failed: " + ex.Message); }
                finally { Interlocked.Exchange(ref _watchBusy, 0); }
            });
        }
        catch { /* window mid-close */ }
    }

    /// <summary>Runs one check now (waits for a running one to finish). Quiet: a different reading becomes the new starting point
    /// instead of a change (the first look right after adding: a fresh load may show what the open tab didn't, and that is no news).</summary>
    internal async Task<(Watches.Watch? Watch, Watches.Change? Change)> CheckWatchNowAsync(string id, bool quiet, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (Interlocked.CompareExchange(ref _watchBusy, 1, 0) != 0)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("Another check is still running.");
            await Task.Delay(400, ct);
        }
        try
        {
            var w = Watches.Get(id);
            if (w is null) return (null, null);
            var change = await CheckWatchAsync(w, quiet);
            return (Watches.Get(id), change);
        }
        finally { Interlocked.Exchange(ref _watchBusy, 0); }
    }

    private async Task<Watches.Change?> CheckWatchAsync(Watches.Watch w, bool quiet)
    {
        _watchChecking = w.Id;
        PushWatchesPages();
        Watches.Outcome o;
        try { o = await ProbeWatchAsync(w); }
        catch (Exception ex) { o = new(false, false, "", null, "The check failed: " + ex.Message); }
        finally { _watchChecking = null; }
        var change = Watches.Record(w.Id, o, quiet);
        if (change is not null) OnWatchChanged(change);
        return change;
    }

    /// <summary>Loads the watched page in a hidden view and reads the element once its text holds still.</summary>
    private async Task<Watches.Outcome> ProbeWatchAsync(Watches.Watch w)
    {
        if (!WatchView.Supported) return new(false, false, "", null, "Watching pages isn't available on this system yet.");
        var view = InvokeOnUi(() => WatchView.Open(w.Url));
        if (view == IntPtr.Zero) return new(false, false, "", null, "BrAIn couldn't open the page in the background.");
        try
        {
            var js = WatchProbeJs(w.Sel, w.Alt);
            var sw = Stopwatch.StartNew();
            string? last = null, title = null, landed = null;
            var stable = 0;
            long readyAt = -1;
            while (sw.ElapsedMilliseconds < 45_000)
            {
                await Task.Delay(sw.ElapsedMilliseconds < 4000 ? 500 : 900);
                string? s;
                try { s = await InvokeOnUi(() => WatchView.Eval(view, js)).WaitAsync(TimeSpan.FromSeconds(8)); }
                catch (TimeoutException) { continue; }
                if (string.IsNullOrEmpty(s)) continue;
                using var d = JsonDocument.Parse(s);
                var r = d.RootElement;
                var href = r.TryGetProperty("u", out var u) ? u.GetString() : null;
                if (!Watches.IsWebUrl(href))
                {
                    if (sw.ElapsedMilliseconds > 15_000) break;  // still the blank start after 15 s: the site never answered
                    continue;
                }
                landed = href;
                title = r.TryGetProperty("ti", out var ti) ? ti.GetString() : title;
                var ready = r.TryGetProperty("r", out var rs) && rs.GetString() == "complete";
                if (ready && readyAt < 0) readyAt = sw.ElapsedMilliseconds;
                if (r.TryGetProperty("f", out var f) && f.GetBoolean())
                {
                    var text = r.TryGetProperty("t", out var t) ? t.GetString() ?? "" : "";
                    if (text == last) stable++; else { last = text; stable = 0; }
                    // the same text twice in a row once the page has loaded (three times for pages that never finish loading)
                    if ((stable >= 1 && ready) || stable >= 3) return new(true, true, text, title, null);
                }
                else if (r.TryGetProperty("b", out var bad) && bad.GetInt32() == 1)
                    return new(true, false, "", title, "The selector isn't valid CSS: " + Watches.Clean(w.Sel, 120));
                else if (readyAt >= 0 && sw.ElapsedMilliseconds - readyAt > 12_000) break;
            }
            if (last is not null) return new(true, true, last, title, null);
            if (landed is null) return new(false, false, "", null, "The page didn't load: no connection, no answer from the site, or the address downloads a file.");
            var host = SiteKey(landed);
            if (host is not null && host != SiteKey(w.Url))
                return new(true, false, "", title, "The page now opens " + host + " instead (signed out?).");
            return new(true, false, "", title, null);
        }
        finally { InvokeOnUi(() => WatchView.Close(view)); }
    }

    /// <summary>The script a check runs in the hidden page's isolated world: the element's visible text, as JSON.</summary>
    private static string WatchProbeJs(string sel, string? alt) =>
        "(function(){var S=" + JsonSerializer.Serialize(sel) + ",A=" + JsonSerializer.Serialize(alt ?? "") + ";" +
        // the same reading as chrome.js's wtText: collapsed spaces, and a screen-reader copy beside the visible value dropped
        "function tx(e){var t=((e&&(e.innerText||e.textContent))||'').replace(/\\s+/g,' ').trim();var m=/^(.{1,80}?)\\s*\\1$/.exec(t);return m?m[1]:t;}" +
        "var el=null,bad=0;try{el=document.querySelector(S);}catch(e){bad=1;}" +
        "if((!el||!tx(el))&&A){try{var all=document.querySelectorAll(A);for(var i=0;i<all.length&&i<50;i++){if(tx(all[i])){el=all[i];break;}}}catch(e){}}" +
        "var t=tx(el);return JSON.stringify({u:location.href,r:document.readyState,ti:document.title,f:!!t,t:t.slice(0,2000),b:bad&&!t?1:0});})()";

    // ---------------- telling the user ----------------

    private void OnWatchChanged(Watches.Change c)
    {
        Log("watch: a change on " + Downloads.LogSite(c.Watch.Url));
        lock (_watchCards)
        {
            _watchCards.RemoveAll(x => x.Watch.Id == c.Watch.Id); // only the newest change of each watch
            _watchCards.Add(c);
            if (_watchCards.Count > 6) _watchCards.RemoveAt(0);
        }
        try
        {
            InvokeOnUi(AskAttention);
        }
        catch { }
        FlushWatchCards();
    }

    /// <summary>Something waits for the person: one bounce of the Dock icon (Linux: the window asks for attention). Nothing when
    /// BrAIn is in front already. Main thread.</summary>
    private void AskAttention()
    {
        if (AppActive()) return;
        if (OperatingSystem.IsMacOS())
        {
            // one bounce of the Dock icon (NSInformationalRequest): not the repeating critical kind
            var app = Mac.ObjC.Send(Mac.ObjC.GetClass("NSApplication"), Mac.ObjC.Sel("sharedApplication"));
            if (app != IntPtr.Zero) Mac.ObjC.SendNInt(app, Mac.ObjC.Sel("requestUserAttention:"), 10);
        }
        else if (OperatingSystem.IsLinux() && Linux.LinuxWindow.Window != IntPtr.Zero)
        {
            Linux.Gtk.gtk_window_set_urgency_hint(Linux.LinuxWindow.Window, 1);
            _watchAttention = true;
        }
        else if (OperatingSystem.IsWindows() && _mainWindow is { } w) Native.Win32.Flash(w.WindowHandle); // until the window is looked at
    }

    /// <summary>Is BrAIn the app in front? (main thread)</summary>
    private static bool AppActive()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var app = Mac.ObjC.Send(Mac.ObjC.GetClass("NSApplication"), Mac.ObjC.Sel("sharedApplication"));
                return app != IntPtr.Zero && Mac.ObjC.SendBoolRet(app, Mac.ObjC.Sel("isActive")) != 0;
            }
            if (OperatingSystem.IsLinux())
                return Linux.LinuxWindow.Window == IntPtr.Zero || Linux.Gtk.gtk_window_is_active(Linux.LinuxWindow.Window) != 0;
            if (OperatingSystem.IsWindows()) return UserInput.InFront;
        }
        catch { }
        return true;
    }

    /// <summary>Shows the waiting change cards once BrAIn is in front. The card lives in the toolbar's own view: without one
    /// (--no-split) there is no card, and about:watches and the menu's count tell it instead.</summary>
    private void FlushWatchCards()
    {
        lock (_watchCards) if (_watchCards.Count == 0) return;
        if (!SplitOn) { lock (_watchCards) _watchCards.Clear(); return; }
        if (_mainWindow is null || !NativeShell.BarExists) return;
        string? json = null;
        try
        {
            InvokeOnUi(() =>
            {
                if (!AppActive()) return;
                if (_watchAttention && OperatingSystem.IsLinux() && Linux.LinuxWindow.Window != IntPtr.Zero)
                {
                    Linux.Gtk.gtk_window_set_urgency_hint(Linux.LinuxWindow.Window, 0);
                    _watchAttention = false;
                }
                Watches.Change[] batch;
                lock (_watchCards) { batch = _watchCards.ToArray(); _watchCards.Clear(); }
                if (batch.Length == 0) return;
                json = WatchCardJson(batch);
                NativeShell.BarEval("window.__brainBarPush&&window.__brainBarPush(" + json + ")");
            });
        }
        catch { /* window mid-close: they wait for the next tick */ }
    }

    private string WatchCardJson(Watches.Change[] batch) => JsonSerializer.Serialize(new
    {
        b = 120,
        items = batch.Reverse().Select(c => new
        {
            id = c.Watch.Id,
            site = WatchSite(c.Watch.Url),
            title = c.Watch.Title,
            icon = _favicons.Get(c.Watch.Icon, c.Watch.Url),
            from = c.From,
            to = c.To,
            fn = c.FromNum,
            tn = c.ToNum,
            hist = c.Watch.Hist.Where(p => p.N is not null).Select(p => p.N).TakeLast(16).ToArray(),
        }).ToArray(),
    });

    private static string WatchSite(string url)
    {
        try { var h = new Uri(url).Host; return h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h; }
        catch { return url; }
    }

    // ---------------- about:watches ----------------

    private string BuildWatchesHtml() => Assets.WatchesHtml.Replace("__BRAIN_WT_JSON__", WatchesJson(null).Replace("<", "\\u003c"));

    private string WatchesJson(string? msg)
    {
        var now = Watches.Now;
        return JsonSerializer.Serialize(new
        {
            b = 121,
            now,
            msg,
            ok = WatchView.Supported,
            checking = _watchChecking,
            every = Watches.Intervals,
            list = Watches.List().OrderByDescending(w => w.Unseen).ThenByDescending(w => Math.Max(w.Changed, w.Created)).Select(w => new
            {
                id = w.Id, url = w.Url, site = WatchSite(w.Url), title = w.Title, icon = _favicons.Get(w.Icon, w.Url),
                text = w.Text, num = w.Num, prev = w.Prev, prevNum = w.PrevNum,
                hist = w.Hist.Select(p => new { t = p.T, v = p.V, n = p.N }).ToArray(),
                every = w.Every, paused = w.Paused, created = w.Created, @checked = w.Checked, changed = w.Changed,
                unseen = w.Unseen, status = w.Status, err = w.Err, by = w.By, next = w.Paused ? 0 : Watches.NextAt(w),
            }).ToArray(),
        });
    }

    private void PushWatchesPages(string? msg = null)
    {
        try
        {
            var pages = Tabs.All.Where(t => !t.IsClosed && t.LastUrl == "about:watches").ToList();
            if (pages.Count == 0) return;
            var json = WatchesJson(msg);
            InvokeOnUi(() => { foreach (var t in pages) if (!t.IsClosed) SendUi(t, json); });
        }
        catch { /* window mid-close */ }
    }

    // ---------------- commands ----------------

    /// <summary>One watch command: wtadd from a web page (its own tab), the rest from about:watches or the toolbar's card.</summary>
    private async Task WatchVerbAsync(BrowserTab tab, string verb, string arg)
    {
        switch (verb)
        {
            case "wtadd":
                {
                    string? err = null;
                    if (!WatchView.Supported) err = "Watching pages isn't available on this system yet.";
                    else if (tab.IsPrivate || tab.InGhost || _ghost) err = "Watch pages from a normal tab: the checks use your normal sign-ins.";
                    else if (!Watches.IsWebUrl(tab.LastUrl)) err = "Only web pages can be watched.";
                    Watches.Watch? added = null;
                    if (err is null)
                    {
                        try
                        {
                            using var d = JsonDocument.Parse(arg);
                            var r = d.RootElement;
                            string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                            (added, err, _) = Watches.Add(tab.LastUrl!, S("sel"), S("alt"), S("text"), tab.LastTitle, tab.LastIcon, Watches.DefaultEvery, "you");
                        }
                        catch { err = "That part of the page can't be watched."; }
                    }
                    if (err is not null)
                    {
                        PushJson(tab, JsonSerializer.Serialize(new { b = 102, m = err, bad = true }));
                        return;
                    }
                    // a first look in the background right away: the next one is an hour off, and by then the user should already know
                    // if BrAIn can't find it again
                    if (added is not null) _ = Task.Run(async () => { try { await CheckWatchNowAsync(added.Id, quiet: true); } catch { } });
                    return;
                }
            case "wtget": PushWatches(tab); return;
            case "wtdel": Watches.Remove(arg); return;
            case "wtseen": Watches.Seen(arg.Length == 0 ? null : arg); return;
            case "wtset":
                {
                    try
                    {
                        using var d = JsonDocument.Parse(arg);
                        var r = d.RootElement;
                        var id = r.GetProperty("id").GetString() ?? "";
                        int? every = r.TryGetProperty("every", out var e) && e.TryGetInt32(out var ev) ? ev : null;
                        bool? paused = r.TryGetProperty("paused", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
                        Watches.Set(id, every, paused);
                    }
                    catch { }
                    return;
                }
            case "wtnow":
                try { await CheckWatchNowAsync(arg, quiet: false); }
                catch (Exception ex) { PushWatches(tab, ex.Message); }
                return;
            case "wtopen":
                await OpenWatchAsync(arg);
                return;
        }
    }

    private void PushWatches(BrowserTab tab, string? msg = null)
    {
        var json = WatchesJson(msg);
        try { InvokeOnUi(() => { if (!tab.IsClosed) SendUi(tab, json); }); } catch { }
    }

    /// <summary>Opens a watched page (the tab already showing it, else a new one) and points at the element.</summary>
    private async Task OpenWatchAsync(string id)
    {
        var w = Watches.Get(id);
        if (w is null) return;
        Watches.Seen(id);
        var tab = Tabs.All.FirstOrDefault(t => !t.IsClosed && !t.IsPrivate && t.LastUrl == w.Url);
        if (tab is not null)
        {
            Tabs.Activate(tab.Id);
            PushChromeStateAll();
            if (PerTab) await EnsureTabViewAsync(tab);
            await ReloadAsync(false, tab);
        }
        else tab = await NewTabAsync(w.Url);
        // once it has loaded, and only while it still shows the watched site: point at the value, with what it was before
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (tab.IsClosed || SiteKey(tab.LastUrl) != SiteKey(w.Url)) return;
            if (!tab.Loading && i >= 2) break;
        }
        await Task.Delay(700);
        if (tab.IsClosed || SiteKey(tab.LastUrl) != SiteKey(w.Url)) return;
        PushJson(tab, JsonSerializer.Serialize(new { b = 122, sel = w.Sel, alt = w.Alt ?? "", was = w.Prev ?? "", now = w.Text, wn = w.PrevNum, nn = w.Num }));
    }
}
