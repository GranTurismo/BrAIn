using System.Runtime.InteropServices;
using BrAIn.Browser.Linux;
using BrAIn.Browser.Mac;

namespace BrAIn.Browser;

/// <summary>
/// The hidden page a watch check loads (see <see cref="Watches"/>): a web view of this profile's own sign-in store that is in no
/// window and no tab. It never appears in the tab strip, the history, the session or an agent's tab list, plays no sound, opens
/// no pop-ups, asks for no permission and downloads nothing; it is thrown away after each check. Scripts BrAIn runs in it use an
/// isolated world the page's own JavaScript cannot see.
/// macOS: a WKWebView outside any window with a bare content controller (no toolbar script, no bridge to the host) and no
/// navigation or UI delegate, so WebKit's defaults decline pop-ups, permission requests and downloads.
/// Linux: a WebKitGTK view in a GtkOffscreenWindow, with a response policy that turns every download into nothing.
/// Windows has none yet (<see cref="Supported"/> is false). Main thread only.
/// </summary>
internal static unsafe class WatchView
{
    internal const string World = "brainwatch";

    internal static bool Supported => OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && LinuxEval.Available);

    private static readonly Dictionary<IntPtr, IntPtr> _gtkWindows = new();

    /// <summary>Starts loading <paramref name="url"/> in a new hidden view. Zero when one can't be made.</summary>
    internal static IntPtr Open(string url)
    {
        if (!Watches.IsWebUrl(url)) return IntPtr.Zero;
        if (OperatingSystem.IsMacOS()) return OpenMac(url);
        if (OperatingSystem.IsLinux()) return OpenLinux(url);
        return IntPtr.Zero;
    }

    /// <summary>Runs <paramref name="js"/> in the view's isolated world; its string result, or null.</summary>
    internal static Task<string?> Eval(IntPtr view, string js)
    {
        if (OperatingSystem.IsMacOS()) return MacView.Eval(view, js, World);
        if (OperatingSystem.IsLinux()) return LinuxEval.EvalAsync(view, js, World);
        return Task.FromResult<string?>(null);
    }

    internal static void Close(IntPtr view)
    {
        if (view == IntPtr.Zero) return;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                ObjC.Send(view, ObjC.Sel("stopLoading"));
                ObjC.Send(view, ObjC.Sel("release"));
            }
            else if (OperatingSystem.IsLinux())
            {
                WebKit.webkit_web_view_stop_loading(view);
                if (_gtkWindows.Remove(view, out var win)) Gtk.gtk_widget_destroy(win); // destroys the view with it
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- macOS

    private static IntPtr OpenMac(string url)
    {
        var boot = WkTabs.BootView;
        if (boot == IntPtr.Zero) return IntPtr.Zero;
        var tcfg = ObjC.Send(boot, ObjC.Sel("configuration"));
        var cfg = tcfg == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(tcfg, ObjC.Sel("copy")); // +1
        if (cfg == IntPtr.Zero) return IntPtr.Zero;
        // a bare content controller: none of BrAIn's page scripts, no message handler — the page can't reach the host at all
        var ucc = ObjC.Send(ObjC.Send(ObjC.GetClass("WKUserContentController"), ObjC.Sel("alloc")), ObjC.Sel("init")); // +1
        if (ucc != IntPtr.Zero)
        {
            ObjC.Send(cfg, ObjC.Sel("setUserContentController:"), ucc);
            ObjC.Send(ucc, ObjC.Sel("release"));
        }
        // this profile's sign-ins (the main profile's are the copied configuration's own store)
        if (WkTabs.ProfileStore != IntPtr.Zero) ObjC.Send(cfg, ObjC.Sel("setWebsiteDataStore:"), WkTabs.ProfileStore);
        // nothing plays: every kind of media waits for a user action that never comes (WKAudiovisualMediaTypeAll)
        ObjC.SendNInt(cfg, ObjC.Sel("setMediaTypesRequiringUserActionForPlayback:"), -1);
        var wv = ObjC.SendRectObj(ObjC.Send(ObjC.GetClass("WKWebView"), ObjC.Sel("alloc")), ObjC.Sel("initWithFrame:configuration:"),
            new MacWindow.CGRect { X = 0, Y = 0, W = 1280, H = 900 }, cfg);
        ObjC.Send(cfg, ObjC.Sel("release"));
        if (wv == IntPtr.Zero) return IntPtr.Zero;
        var ua = ObjC.Send(boot, ObjC.Sel("customUserAgent"));
        if (ua != IntPtr.Zero) ObjC.Send(wv, ObjC.Sel("setCustomUserAgent:"), ua); // the same browser a site saw when the user picked the value
        WkTabs.Load(wv, url);
        return wv;
    }

    // ---------------------------------------------------------------- Linux

    private static IntPtr OpenLinux(string url)
    {
        var ucm = WebKit.webkit_user_content_manager_new(); // bare: no page scripts, no message handler
        var settings = LinuxEngine.NewSettings(true);
        GLib.SetBool(settings, "javascript-can-open-windows-automatically", false);
        GLib.SetBool(settings, "media-playback-requires-user-gesture", true);
        GLib.SetBool(settings, "enable-media-stream", false);
        GLib.SetBool(settings, "enable-webrtc", false);
        var view = LinuxEngine.NewView(LinuxEngine.Persistent, ucm, settings);
        GLib.g_object_unref(ucm);
        GLib.g_object_unref(settings);
        if (view == IntPtr.Zero) return IntPtr.Zero;
        try { GLib.SetBool(view, "is-muted", true); } catch { }
        GLib.Connect(view, "decide-policy", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, int>)&OnDecidePolicy);
        var win = Gtk.gtk_offscreen_window_new();
        if (win == IntPtr.Zero) { Gtk.gtk_widget_destroy(view); return IntPtr.Zero; }
        Gtk.gtk_widget_set_size_request(view, 1280, 900);
        Gtk.gtk_container_add(win, view);
        Gtk.gtk_widget_show_all(win);
        _gtkWindows[view] = win;
        WebKit.webkit_web_view_load_uri(view, url);
        return view;
    }

    /// <summary>A watched page is read, never saved: anything that would become a download is dropped.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int OnDecidePolicy(IntPtr view, IntPtr decision, int type, IntPtr data)
    {
        try
        {
            if (type == WebKit.PolicyNewWindow) { WebKit.webkit_policy_decision_ignore(decision); return 1; }
            if (type != WebKit.PolicyResponse) return 0;
            if (WebKit.webkit_response_policy_decision_is_mime_type_supported(decision) != 0 && !Attachment(decision)) return 0;
            WebKit.webkit_policy_decision_ignore(decision);
            return 1;
        }
        catch { return 0; }
    }

    private static bool Attachment(IntPtr decision)
    {
        var resp = WebKit.webkit_response_policy_decision_get_response(decision);
        if (resp == IntPtr.Zero) return false;
        var headers = WebKit.webkit_uri_response_get_http_headers(resp);
        if (headers == IntPtr.Zero) return false;
        var cd = GLib.Str(Soup.soup_message_headers_get_one(headers, "Content-Disposition"));
        return cd is not null && cd.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase);
    }
}
