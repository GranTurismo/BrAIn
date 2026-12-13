using BrAIn.Browser.Import;

namespace BrAIn.Browser.Mac;

/// <summary>
/// WebKit's own cookie store (WKHTTPCookieStore) and site data (WKWebsiteDataStore), through Objective-C.
///   - Import: cookies read from other browsers go into the NORMAL (persistent) store, whatever tab the import was started
///     from — a private tab's store is in memory only and dies with it. Value, domain, path, secure, HttpOnly, SameSite and
///     expiry are kept (NSHTTPCookie takes HttpOnly through its "HttpOnly" property key, SameSite through "SameSite").
///   - A tab's cookies (browser_cookies, the DevTools Cookies pane): read, set and deleted in the store of THAT tab's view, so
///     a private or Ghost tab works on its own ephemeral store. WebKitDriver does the matching; this file only talks to WebKit.
/// Everything here runs on the main thread. Completion blocks come back on the main thread too.
/// </summary>
internal static class WkCookieStore
{
    // ------------------------------------------------------------------ import

    public static int SetCookies(IntPtr webview, IReadOnlyList<ImportedCookie> cookies)
    {
        var ds = WkTabs.NormalDataStore(); // never the importing tab's own (maybe private) store
        var store = ds == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(ds, ObjC.Sel("httpCookieStore"));
        if (store == IntPtr.Zero) return 0;
        var n = 0;
        foreach (var c in cookies)
        {
            try
            {
                if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Domain)) continue;
                var cookie = NewCookie(c.Name, c.Value ?? "", c.Domain, c.Path, c.Secure, c.HttpOnly, c.Expires, c.SameSite);
                if (cookie == IntPtr.Zero) continue;
                ObjC.Send(store, ObjC.Sel("setCookie:completionHandler:"), cookie, IntPtr.Zero);
                n++;
            }
            catch { }
        }
        return n;
    }

    /// <summary>An autoreleased NSHTTPCookie. <paramref name="domain"/> as WebKit stores it: a leading dot is a Domain= cookie,
    /// none is host-only. <paramref name="sameSite"/>: "Lax" / "Strict" (anything else leaves the engine's default).</summary>
    private static IntPtr NewCookie(string name, string value, string domain, string? path, bool secure, bool httpOnly,
        double? expires, string? sameSite)
    {
        var dict = ObjC.Send(ObjC.GetClass("NSMutableDictionary"), ObjC.Sel("dictionary"));
        if (dict == IntPtr.Zero) return IntPtr.Zero;
        void Put(string key, IntPtr val) =>
            ObjC.Send(dict, ObjC.Sel("setObject:forKey:"), val, ObjC.NsString(key));
        Put("Name", ObjC.NsString(name));
        Put("Value", ObjC.NsString(value));
        Put("Domain", ObjC.NsString(domain));
        Put("Path", ObjC.NsString(string.IsNullOrEmpty(path) ? "/" : path));
        if (secure) Put("Secure", ObjC.NsString("TRUE"));
        if (httpOnly) Put("HttpOnly", ObjC.NsString("TRUE")); // NSHTTPCookie's (unexported) HttpOnly key — isHTTPOnly reads it back
        if (sameSite is { } ss)
        {
            if (ss.Equals("Lax", StringComparison.OrdinalIgnoreCase)) Put("SameSite", ObjC.NsString("lax"));         // NSHTTPCookieSameSitePolicy = NSHTTPCookieSameSiteLax
            else if (ss.Equals("Strict", StringComparison.OrdinalIgnoreCase)) Put("SameSite", ObjC.NsString("strict")); // ... NSHTTPCookieSameSiteStrict
        }
        if (expires is { } e)
            Put("Expires", ObjC.SendDoubleArg(ObjC.GetClass("NSDate"), ObjC.Sel("dateWithTimeIntervalSince1970:"), e));
        return ObjC.Send(ObjC.GetClass("NSHTTPCookie"), ObjC.Sel("cookieWithProperties:"), dict);
    }

    // ------------------------------------------------------------------ one tab's store

    /// <summary>The website data store of this view (private and Ghost views have their own), retained; zero when it has none.</summary>
    internal static IntPtr AcquireStore(IntPtr webview)
    {
        if (webview == IntPtr.Zero) return IntPtr.Zero;
        var cfg = ObjC.Send(webview, ObjC.Sel("configuration"));
        var ds = cfg == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(cfg, ObjC.Sel("websiteDataStore"));
        if (ds != IntPtr.Zero) ObjC.Send(ds, ObjC.Sel("retain"));
        return ds;
    }

    internal static void ReleaseStore(IntPtr ds)
    {
        if (ds != IntPtr.Zero) ObjC.Send(ds, ObjC.Sel("release"));
    }

    private static IntPtr CookieStore(IntPtr ds)
    {
        var cs = ds == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(ds, ObjC.Sel("httpCookieStore"));
        return cs != IntPtr.Zero ? cs : throw new InvalidOperationException("this tab has no cookie store");
    }

    /// <summary>Every cookie in the store: a retained NSArray of NSHTTPCookie (free it with <see cref="FreeSnapshot"/>).</summary>
    internal static Task<IntPtr> SnapshotAsync(IntPtr ds)
    {
        var cs = CookieStore(ds);
        return ObjC.CallWithBlock(true, b => ObjC.Send(cs, ObjC.Sel("getAllCookies:"), b), cs, ds);
    }

    internal static void FreeSnapshot(IntPtr snap)
    {
        if (snap != IntPtr.Zero) ObjC.Send(snap, ObjC.Sel("release"));
    }

    internal static List<CookieInfo> Read(IntPtr snap)
    {
        var list = new List<CookieInfo>();
        var n = snap == IntPtr.Zero ? 0 : (int)ObjC.ArrayCount(snap);
        for (var i = 0; i < n; i++)
        {
            var c = ObjC.ArrayAt(snap, i);
            var exp = ObjC.Send(c, ObjC.Sel("expiresDate"));
            list.Add(new CookieInfo(
                ObjC.NsStringToString(ObjC.Send(c, ObjC.Sel("name"))) ?? "",
                ObjC.NsStringToString(ObjC.Send(c, ObjC.Sel("value"))) ?? "",
                ObjC.NsStringToString(ObjC.Send(c, ObjC.Sel("domain"))),
                ObjC.NsStringToString(ObjC.Send(c, ObjC.Sel("path"))),
                exp == IntPtr.Zero ? null : ObjC.SendDouble(exp, ObjC.Sel("timeIntervalSince1970")),
                ObjC.SendBoolRet(c, ObjC.Sel("isHTTPOnly")) != 0,
                ObjC.SendBoolRet(c, ObjC.Sel("isSecure")) != 0));
        }
        return list;
    }

    /// <summary>Deletes cookie <paramref name="index"/> of a snapshot (WebKit matches it by name, domain and path).</summary>
    internal static Task DeleteAsync(IntPtr ds, IntPtr snap, int index)
    {
        var cs = CookieStore(ds);
        var cookie = ObjC.ArrayAt(snap, index);
        return ObjC.CallWithBlock(false, b => ObjC.Send(cs, ObjC.Sel("deleteCookie:completionHandler:"), cookie, b), cs, ds, cookie);
    }

    /// <summary>Sets a cookie; <see cref="CookieInfo.Domain"/> as WebKit stores it (leading dot = Domain= cookie, none = host-only).</summary>
    internal static Task AddAsync(IntPtr ds, CookieInfo c)
    {
        var cs = CookieStore(ds);
        var cookie = NewCookie(c.Name, c.Value, c.Domain ?? "", c.Path, c.Secure, c.HttpOnly, c.Expires, null);
        if (cookie == IntPtr.Zero) throw new InvalidOperationException("WebKit refused the cookie");
        return ObjC.CallWithBlock(false, b => ObjC.Send(cs, ObjC.Sel("setCookie:completionHandler:"), cookie, b), cs, ds, cookie);
    }

    // ------------------------------------------------------------------ site data

    /// <summary>All of the store's data records (cookies, storage, caches, ...), as a retained NSArray of WKWebsiteDataRecord.</summary>
    internal static Task<IntPtr> FetchSiteDataAsync(IntPtr ds)
    {
        var types = ObjC.Send(ObjC.GetClass("WKWebsiteDataStore"), ObjC.Sel("allWebsiteDataTypes"));
        return ObjC.CallWithBlock(true, b => ObjC.Send(ds, ObjC.Sel("fetchDataRecordsOfTypes:completionHandler:"), types, b), ds, types);
    }

    /// <summary>Removes every kind of data of the records that belong to <paramref name="host"/> (a record is named after the
    /// registrable domain: www.example.com's data is in "example.com"). Releases <paramref name="records"/>. Count of records removed.</summary>
    internal static Task<int> RemoveSiteDataAsync(IntPtr ds, IntPtr records, string host)
    {
        try
        {
            var pick = ObjC.Send(ObjC.GetClass("NSMutableArray"), ObjC.Sel("array"));
            var n = records == IntPtr.Zero ? 0 : (int)ObjC.ArrayCount(records);
            var count = 0;
            for (var i = 0; i < n; i++)
            {
                var r = ObjC.ArrayAt(records, i);
                var name = ObjC.NsStringToString(ObjC.Send(r, ObjC.Sel("displayName")));
                if (string.IsNullOrEmpty(name)) continue;
                if (host.Equals(name, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
                {
                    ObjC.Send(pick, ObjC.Sel("addObject:"), r);
                    count++;
                }
            }
            if (count == 0) return Task.FromResult(0);
            var types = ObjC.Send(ObjC.GetClass("WKWebsiteDataStore"), ObjC.Sel("allWebsiteDataTypes"));
            var done = ObjC.CallWithBlock(false,
                b => ObjC.Send(ds, ObjC.Sel("removeDataOfTypes:forDataRecords:completionHandler:"), types, pick, b), ds, types, pick);
            return done.ContinueWith(_ => count, TaskScheduler.Default);
        }
        finally { FreeSnapshot(records); }
    }
}
