using BrAIn.Browser.Import;

namespace BrAIn.Browser.Linux;

/// <summary>
/// WebKitGTK's cookie manager and website data (counterpart of <c>Mac/WkCookieStore.cs</c>).
///   - Import: cookies read from other browsers go into the NORMAL (persistent) session, whatever tab the import was
///     started from — a private tab's session is in memory only and dies with it. HttpOnly and SameSite are kept.
///   - A tab's cookies (browser_cookies, the DevTools Cookies pane): read, set and deleted in the session of THAT tab's
///     view, so a private or Ghost tab works on its own ephemeral session. WebKitDriver does the matching.
/// Every call starts on the GTK main thread; the GAsyncReadyCallbacks come back there too. Each operation holds a
/// reference on the session's data manager until its callback has run, so closing the tab cannot free it mid-call.
/// </summary>
internal static unsafe class LinuxCookies
{
    // ------------------------------------------------------------------ import

    public static int SetCookies(IntPtr webview, IReadOnlyList<ImportedCookie> cookies)
    {
        // never the importing tab's own (maybe private) session
        var mgr = WebKit.webkit_web_context_get_website_data_manager(LinuxEngine.Persistent);
        var cm = mgr == IntPtr.Zero ? IntPtr.Zero : WebKit.webkit_website_data_manager_get_cookie_manager(mgr);
        if (cm == IntPtr.Zero) return 0;
        var n = 0;
        foreach (var c in cookies)
        {
            try
            {
                if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Domain)) continue;
                var cookie = NewCookie(c.Name, c.Value ?? "", c.Domain, c.Path, c.Secure, c.HttpOnly, c.Expires, c.SameSite);
                if (cookie == IntPtr.Zero) continue;
                try { WebKit.webkit_cookie_manager_add_cookie(cm, cookie, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); }
                finally { Soup.soup_cookie_free(cookie); }
                n++;
            }
            catch { }
        }
        return n;
    }

    /// <summary>A new SoupCookie (free it). <paramref name="domain"/> as libsoup stores it: a leading dot is a Domain= cookie,
    /// none is host-only. <paramref name="sameSite"/>: "None" (Secure cookies only) / "Lax" / "Strict" (null leaves libsoup's default).</summary>
    private static IntPtr NewCookie(string name, string value, string domain, string? path, bool secure, bool httpOnly,
        double? expires, string? sameSite)
    {
        var cookie = Soup.soup_cookie_new(name, value, domain, string.IsNullOrEmpty(path) ? "/" : path, -1);
        if (cookie == IntPtr.Zero) return IntPtr.Zero;
        if (secure) Soup.soup_cookie_set_secure(cookie, 1);
        if (httpOnly) Soup.soup_cookie_set_http_only(cookie, 1);
        if (expires is { } e)
        {
            var dt = GLib.g_date_time_new_from_unix_utc((long)e);
            if (dt != IntPtr.Zero) { Soup.soup_cookie_set_expires(cookie, dt); GLib.g_date_time_unref(dt); }
        }
        var policy = sameSite?.ToLowerInvariant() switch { "none" => 0, "lax" => 1, "strict" => 2, _ => -1 };
        // libsoup silently drops a SameSite=None cookie that is not Secure (as browsers do for new ones), and Firefox stores
        // "None" for most of its plain http cookies: those keep libsoup's default instead, so they still arrive.
        if (policy == 0 && !secure) policy = -1;
        if (policy >= 0) Soup.soup_cookie_set_same_site_policy(cookie, policy);
        return cookie;
    }

    // ------------------------------------------------------------------ one tab's session

    /// <summary>The website data manager of this view's session (private and Ghost views have their own), with a reference
    /// taken; zero when it has none.</summary>
    internal static IntPtr AcquireStore(IntPtr webview)
    {
        var mgr = webview == IntPtr.Zero ? IntPtr.Zero : WebKit.webkit_web_view_get_website_data_manager(webview);
        if (mgr != IntPtr.Zero) GLib.g_object_ref(mgr);
        return mgr;
    }

    internal static void ReleaseStore(IntPtr mgr)
    {
        if (mgr != IntPtr.Zero) GLib.g_object_unref(mgr);
    }

    private static IntPtr CookieManager(IntPtr mgr)
    {
        var cm = mgr == IntPtr.Zero ? IntPtr.Zero : WebKit.webkit_website_data_manager_get_cookie_manager(mgr);
        return cm != IntPtr.Zero ? cm : throw new InvalidOperationException("this tab has no cookie store");
    }

    /// <summary>A GList of SoupCookie (free it with <see cref="FreeSnapshot"/>): every cookie of the session when
    /// <paramref name="wholeStore"/> and the engine can list them all (WebKitGTK 2.44+), else the ones sent to <paramref name="uri"/>.</summary>
    internal static Task<IntPtr> SnapshotAsync(IntPtr mgr, string uri, bool wholeStore)
    {
        var cm = CookieManager(mgr);
        return wholeStore && WebKit.Has("webkit_cookie_manager_get_all_cookies")
            ? Start(Op.AllCookies, mgr, (cb, t) => WebKit.webkit_cookie_manager_get_all_cookies(cm, IntPtr.Zero, cb, t))
            : Start(Op.Cookies, mgr, (cb, t) => WebKit.webkit_cookie_manager_get_cookies(cm, uri, IntPtr.Zero, cb, t));
    }

    internal static void FreeSnapshot(IntPtr snap)
    {
        if (snap == IntPtr.Zero) return;
        foreach (var c in GLib.ListItems(snap)) Soup.soup_cookie_free(c);
        GLib.g_list_free(snap);
    }

    internal static List<CookieInfo> Read(IntPtr snap)
    {
        var list = new List<CookieInfo>();
        foreach (var c in GLib.ListItems(snap))
        {
            var exp = Soup.soup_cookie_get_expires(c);
            list.Add(new CookieInfo(
                GLib.Str(Soup.soup_cookie_get_name(c)) ?? "",
                GLib.Str(Soup.soup_cookie_get_value(c)) ?? "",
                GLib.Str(Soup.soup_cookie_get_domain(c)),
                GLib.Str(Soup.soup_cookie_get_path(c)),
                exp == IntPtr.Zero ? null : GLib.g_date_time_to_unix(exp),
                Soup.soup_cookie_get_http_only(c) != 0,
                Soup.soup_cookie_get_secure(c) != 0));
        }
        return list;
    }

    /// <summary>Deletes cookie <paramref name="index"/> of a snapshot (libsoup matches it by name, domain and path).</summary>
    internal static Task DeleteAsync(IntPtr mgr, IntPtr snap, int index)
    {
        var cm = CookieManager(mgr);
        var cookie = GLib.ListItems(snap)[index];
        return Start(Op.Delete, mgr, (cb, t) => WebKit.webkit_cookie_manager_delete_cookie(cm, cookie, IntPtr.Zero, cb, t));
    }

    /// <summary>Sets a cookie; <see cref="CookieInfo.Domain"/> as libsoup stores it (leading dot = Domain= cookie, none = host-only).</summary>
    internal static Task AddAsync(IntPtr mgr, CookieInfo c)
    {
        var cm = CookieManager(mgr);
        var cookie = NewCookie(c.Name, c.Value, c.Domain ?? "", c.Path, c.Secure, c.HttpOnly, c.Expires, null);
        if (cookie == IntPtr.Zero) throw new InvalidOperationException("WebKit refused the cookie");
        try { return Start(Op.Add, mgr, (cb, t) => WebKit.webkit_cookie_manager_add_cookie(cm, cookie, IntPtr.Zero, cb, t)); }
        finally { Soup.soup_cookie_free(cookie); } // add_cookie copies it
    }

    // ------------------------------------------------------------------ site data

    /// <summary>All of the session's website data records (a GList of WebKitWebsiteData).</summary>
    internal static Task<IntPtr> FetchSiteDataAsync(IntPtr mgr) =>
        Start(Op.Fetch, mgr, (cb, t) => WebKit.webkit_website_data_manager_fetch(mgr, WebKit.WebsiteDataAll, IntPtr.Zero, cb, t));

    /// <summary>Removes every kind of data of the records that belong to <paramref name="host"/> (a record is named after the
    /// registrable domain: www.example.com's data is in "example.com"). Frees <paramref name="records"/>. Count of records removed.</summary>
    internal static Task<int> RemoveSiteDataAsync(IntPtr mgr, IntPtr records, string host)
    {
        IntPtr pick = IntPtr.Zero;
        try
        {
            var count = 0;
            foreach (var r in GLib.ListItems(records))
            {
                var name = GLib.Str(WebKit.webkit_website_data_get_name(r));
                if (string.IsNullOrEmpty(name)) continue;
                if (host.Equals(name, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
                {
                    pick = GLib.g_list_prepend(pick, r);
                    count++;
                }
            }
            if (count == 0) return Task.FromResult(0);
            var list = pick; // the call reads the records before it returns
            return Start(Op.Remove, mgr, (cb, t) => WebKit.webkit_website_data_manager_remove(mgr, WebKit.WebsiteDataAll, list, IntPtr.Zero, cb, t))
                .ContinueWith(_ => count, TaskScheduler.Default);
        }
        finally
        {
            if (pick != IntPtr.Zero) GLib.g_list_free(pick);
            FreeSiteData(records);
        }
    }

    internal static void FreeSiteData(IntPtr records)
    {
        if (records == IntPtr.Zero) return;
        foreach (var r in GLib.ListItems(records)) WebKit.webkit_website_data_unref(r);
        GLib.g_list_free(records);
    }

    // ------------------------------------------------------------------ async plumbing

    private enum Op { Cookies, AllCookies, Add, Delete, Fetch, Remove }

    private sealed class Pending
    {
        public Op Op;
        public IntPtr Keep;
        public readonly TaskCompletionSource<IntPtr> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Task<IntPtr> Start(Op op, IntPtr keep, Action<IntPtr, IntPtr> start)
    {
        var p = new Pending { Op = op, Keep = keep };
        GLib.g_object_ref(keep);
        start((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&Done, GLib.Stash(p));
        return p.Tcs.Task;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void Done(IntPtr source, IntPtr result, IntPtr token)
    {
        var p = GLib.Unstash<Pending>(token);
        if (p is null) return;
        try
        {
            IntPtr err, r;
            switch (p.Op)
            {
                case Op.Cookies: r = WebKit.webkit_cookie_manager_get_cookies_finish(source, result, out err); break;
                case Op.AllCookies: r = WebKit.webkit_cookie_manager_get_all_cookies_finish(source, result, out err); break;
                case Op.Add: r = WebKit.webkit_cookie_manager_add_cookie_finish(source, result, out err); break;
                case Op.Delete: r = WebKit.webkit_cookie_manager_delete_cookie_finish(source, result, out err); break;
                case Op.Fetch: r = WebKit.webkit_website_data_manager_fetch_finish(source, result, out err); break;
                default: r = WebKit.webkit_website_data_manager_remove_finish(source, result, out err); break;
            }
            var msg = GLib.TakeError(err);
            if (msg is not null) p.Tcs.TrySetException(new InvalidOperationException(msg));
            else p.Tcs.TrySetResult(r); // a list result may be NULL: the empty list
        }
        catch (Exception ex) { p.Tcs.TrySetException(ex); }
        finally { GLib.g_object_unref(p.Keep); }
    }
}
