namespace BrAIn.Browser.Mac;

/// <summary>
/// Whether WebKit may treat a page nobody can see as hidden (the policy is in BrowserController.Awake.cs). WebKit watches
/// its window's occlusion state: a window covered by other windows, on another Space or behind a full-screen app counts
/// as unseen, and its pages then report <c>document.visibilityState = "hidden"</c>, stop animations at their first frame
/// and slow their timers down. With that watch switched off for a web view, WebKit treats it as shown whenever its window
/// is on screen at all (still not when it is minimized or hidden). Main thread only.
/// </summary>
internal static class WkAwake
{
    private static readonly IntPtr SetSel = ObjC.Sel("_setWindowOcclusionDetectionEnabled:");

    /// <summary>Pages always run here: in the windowless BrAIn (<c>brain view</c>), and in test builds, whose window sits
    /// behind whatever the person at this Mac is doing (unless the test asks for the usual behaviour).</summary>
    internal static bool Always =>
        MacView.Headless
#if BRAIN_TEST
        || Environment.GetEnvironmentVariable("BRAIN_TEST_OCCLUSION") != "on"
#endif
        ;

    /// <summary>One web view: <paramref name="awake"/> = run as if shown, otherwise WebKit's usual saving.</summary>
    internal static void Set(IntPtr webview, bool awake)
    {
        if (webview == IntPtr.Zero || ObjC.SendBool(webview, ObjC.Sel("respondsToSelector:"), SetSel) == 0) return;
        ObjC.SendNInt(webview, SetSel, awake || Always ? 0 : 1);
    }

    /// <summary>The given views (tabs whose view is not in a window right now) and every web view in every window of the
    /// app: pages, pop-up windows, the toolbar.</summary>
    internal static void SetAll(IEnumerable<IntPtr> views, bool awake)
    {
        foreach (var v in views) Set(v, awake);
        var wins = ObjC.Send(ObjC.Send(ObjC.GetClass("NSApplication"), ObjC.Sel("sharedApplication")), ObjC.Sel("windows"));
        if (wins == IntPtr.Zero) return;
        var n = ObjC.ArrayCount(wins);
        for (nint i = 0; i < n; i++)
        {
            var win = ObjC.ArrayAt(wins, i);
            var content = ObjC.Send(win, ObjC.Sel("contentView"));
            if (content == IntPtr.Zero || !Walk(content, 0, awake)) continue;
            // WebKit reads the setting only when the window's occlusion changes: a page that is hidden now would stay
            // hidden (and a covered one shown) until the window is moved or uncovered. So it is told to look again.
            ObjC.Send(ObjC.Send(ObjC.GetClass("NSNotificationCenter"), ObjC.Sel("defaultCenter")),
                ObjC.Sel("postNotificationName:object:"), ObjC.NsString("NSWindowDidChangeOcclusionStateNotification"), win);
        }
    }

    /// <summary>Sets every web view under <paramref name="view"/>; true if there was one.</summary>
    private static bool Walk(IntPtr view, int depth, bool awake)
    {
        if (depth > 12) return false;
        if (ObjC.SendBool(view, ObjC.Sel("isKindOfClass:"), ObjC.GetClass("WKWebView")) != 0) { Set(view, awake); return true; }
        var subs = ObjC.Send(view, ObjC.Sel("subviews"));
        if (subs == IntPtr.Zero) return false;
        var n = ObjC.ArrayCount(subs);
        var any = false;
        for (nint i = 0; i < n; i++) any |= Walk(ObjC.ArrayAt(subs, i), depth + 1, awake);
        return any;
    }
}
