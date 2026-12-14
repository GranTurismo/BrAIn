using System.Runtime.InteropServices;

namespace BrAIn.Browser.Linux;

/// <summary>
/// The questions the engine asks the user. WebKitGTK has no built-in UI for them (WKWebView shows an alert on
/// macOS), so a site that wants the camera, microphone, location or clipboard — or a server that wants a login —
/// gets a small native dialog here. Nothing is granted silently unless the app was started with
/// <c>--grant-permissions</c> (unattended automation). Dialogs are non-blocking: the request is answered from
/// the dialog's response signal, so the GTK main loop never nests.
/// </summary>
internal static unsafe partial class LinuxPrompts
{
    [System.Runtime.InteropServices.LibraryImport("libwebkit2gtk-4.1.so.0")]
    private static partial int webkit_authentication_request_is_for_proxy(IntPtr r);

    /// <summary>--grant-permissions / BRAIN_GRANT_PERMISSIONS: allow everything without asking.</summary>
    internal static bool GrantAll;

    // "p|scheme://host:port|kind" → allowed, for this session. Private or not and the full origin are part of the key: an answer
    // given in a normal tab never answers a private tab, nor another port or scheme of the same host.
    private static readonly Dictionary<string, bool> _decided = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Ask
    {
        public IntPtr Request, Dialog, UserEntry, PassEntry;
        public string Key = "";
        public string? Site;   // origin the answer is remembered under (null: private tab, nothing is written)
        public Kind Kind;
    }

    private static string[] StoredKinds(Kind k) => k switch
    {
        Kind.Camera => [SitePermissions.Camera],
        Kind.Microphone => [SitePermissions.Microphone],
        Kind.CameraAndMic => [SitePermissions.Camera, SitePermissions.Microphone],
        Kind.Location => [SitePermissions.Location],
        Kind.Notifications => [SitePermissions.Notifications],
        Kind.Clipboard => [SitePermissions.Clipboard],
        _ => [],
    };

    internal static void Connect(IntPtr view)
    {
        GLib.Connect(view, "permission-request", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnPermission);
        GLib.Connect(view, "authenticate", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnAuthenticate);
        LinuxNotifications.Connect(view); // what a site that was allowed to show notifications then does
    }

    // ------------------------------------------------------------------ permissions

    private enum Kind { Unknown, Camera, Microphone, CameraAndMic, Location, Notifications, Clipboard, Quiet }

    private static Kind Classify(IntPtr req)
    {
        if (GLib.IsA(req, WebKit.webkit_user_media_permission_request_get_type()))
        {
            var a = WebKit.webkit_user_media_permission_is_for_audio_device(req) != 0;
            var v = WebKit.webkit_user_media_permission_is_for_video_device(req) != 0;
            return a && v ? Kind.CameraAndMic : v ? Kind.Camera : Kind.Microphone;
        }
        if (GLib.IsA(req, WebKit.webkit_geolocation_permission_request_get_type())) return Kind.Location;
        if (GLib.IsA(req, WebKit.webkit_notification_permission_request_get_type())) return Kind.Notifications;
        if (GLib.IsA(req, WebKit.webkit_clipboard_permission_request_get_type())) return Kind.Clipboard;
        if (GLib.IsA(req, WebKit.webkit_device_info_permission_request_get_type())) return Kind.Quiet;
        return Kind.Unknown;
    }

    private static string What(Kind k) => k switch
    {
        Kind.Camera => "use your camera",
        Kind.Microphone => "use your microphone",
        Kind.CameraAndMic => "use your camera and microphone",
        Kind.Location => "know your location",
        Kind.Notifications => "show notifications",
        Kind.Clipboard => "see what you have copied to the clipboard",
        _ => "use a browser feature",
    };

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int OnPermission(IntPtr view, IntPtr request, IntPtr data)
    {
        try
        {
            var kind = Classify(request);
            if (GrantAll || kind == Kind.Quiet) { WebKit.webkit_permission_request_allow(request); return 1; }
            if (kind == Kind.Unknown) { WebKit.webkit_permission_request_deny(request); return 1; }

            var host = "This page";
            var origin = "?";
            string? uri = null;
            try
            {
                uri = GLib.Str(WebKit.webkit_web_view_get_uri(view));
                var u = new Uri(uri ?? "");
                if (u.Host.Length > 0) host = u.Host;
                origin = u.Scheme + "://" + u.Host + ":" + u.Port;
            }
            catch { }
            // A site that was allowed before is not asked again — also after a restart. Private tabs never read or
            // write that list; a refusal is only remembered until BrAIn closes (so a mis-click is not forever).
            var priv = LinuxTabs.IsPrivate(view);
            var key = (priv ? "p|" : "n|") + origin + "|" + kind;
            var site = priv ? null : SitePermissions.OriginOf(uri);
            var stored = site is null ? null : StoredKinds(kind).Select(k => SitePermissions.Get(site, k)).ToList();
            if (stored is { Count: > 0 } && stored.All(v => v == true)) { WebKit.webkit_permission_request_allow(request); return 1; }
            if (_decided.TryGetValue(key, out var allowed))
            {
                if (allowed) WebKit.webkit_permission_request_allow(request); else WebKit.webkit_permission_request_deny(request);
                return 1;
            }

            GLib.g_object_ref(request);
            ShowQuestion(view, $"{host} wants to {What(kind)}.", "Allow", "Block", new Ask { Request = request, Key = key, Site = site, Kind = kind });
            return 1; // answered later, from the dialog
        }
        catch { return 0; }
    }

    private static IntPtr NewDialog(IntPtr view, string title)
    {
        var dlg = Gtk.gtk_dialog_new();
        Gtk.gtk_window_set_title(dlg, title);
        var main = LinuxWindow.Window;
        if (main != IntPtr.Zero) Gtk.gtk_window_set_transient_for(dlg, main);
        Gtk.gtk_window_set_modal(dlg, 1);
        Gtk.gtk_window_set_position(dlg, 4 /* GTK_WIN_POS_CENTER_ON_PARENT */);
        return dlg;
    }

    private static IntPtr AddLabel(IntPtr dlg, string text)
    {
        var area = Gtk.gtk_dialog_get_content_area(dlg);
        Gtk.gtk_container_set_border_width(area, 18);
        Gtk.gtk_box_set_spacing(area, 10);
        var label = Gtk.gtk_label_new(text);
        Gtk.gtk_label_set_line_wrap(label, 1);
        Gtk.gtk_label_set_max_width_chars(label, 52);
        Gtk.gtk_label_set_xalign(label, 0f);
        Gtk.gtk_box_pack_start(area, label, 0, 0, 0);
        return area;
    }

    private static void ShowQuestion(IntPtr view, string text, string yes, string no, Ask ask)
    {
        var dlg = NewDialog(view, "Permission request");
        AddLabel(dlg, text);
        Gtk.gtk_dialog_add_button(dlg, no, Gtk.ResponseReject);
        Gtk.gtk_dialog_add_button(dlg, yes, Gtk.ResponseAccept);
        Gtk.gtk_dialog_set_default_response(dlg, Gtk.ResponseReject);
        ask.Dialog = dlg;
        GLib.Connect(dlg, "response", (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&OnPermissionResponse, GLib.Stash(ask));
        Gtk.gtk_widget_show_all(dlg);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnPermissionResponse(IntPtr dlg, int response, IntPtr token)
    {
        var ask = GLib.Unstash<Ask>(token);
        try
        {
            if (ask is not null)
            {
                var allow = response == Gtk.ResponseAccept;
                _decided[ask.Key] = allow;
                if (allow && ask.Site is not null) SitePermissions.Set(ask.Site, true, StoredKinds(ask.Kind));
                if (allow) WebKit.webkit_permission_request_allow(ask.Request); else WebKit.webkit_permission_request_deny(ask.Request);
                GLib.g_object_unref(ask.Request);
            }
        }
        catch { }
        Gtk.gtk_widget_destroy(dlg);
    }

    // ------------------------------------------------------------------ HTTP authentication

    /// <summary>A server asking for a user name and password (HTTP Basic / Digest / NTLM / Negotiate) gets the dialog below. Anything
    /// else — a client certificate, a server-trust question — is not a password prompt: FALSE leaves it to WebKit's default handling.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int OnAuthenticate(IntPtr view, IntPtr request, IntPtr data)
    {
        try
        {
            var scheme = WebKit.webkit_authentication_request_get_scheme(request);
            if (scheme is not (WebKit.AuthHttpBasic or WebKit.AuthHttpDigest or WebKit.AuthNtlm or WebKit.AuthNegotiate)) return 0;
            var asker = GLib.Str(WebKit.webkit_authentication_request_get_host(request));
            var host = asker ?? "this site";
            var realm = GLib.Str(WebKit.webkit_authentication_request_get_realm(request));
            var retry = WebKit.webkit_authentication_request_is_retry(request) != 0;
            // Only the page's own server may ask. A question from another host comes from something the page pulls in (an image,
            // a script, a frame): shown over the page it would pass for the page's own and hand that host the password, so it is
            // cancelled, as Chrome does for cross-origin subresources. The view's address is the page being loaded (it follows a
            // redirect before the new server is asked), so the page itself and proxies still ask.
            Uri? page = null;
            try { page = new Uri(GLib.Str(WebKit.webkit_web_view_get_uri(view)) ?? ""); } catch { }
            if (page is { Host.Length: > 0 } && !string.IsNullOrEmpty(asker) && !SameHost(page, asker) && !IsForProxy(request))
            {
                WebKit.webkit_authentication_request_cancel(request);
                return 1;
            }
            GLib.g_object_ref(request);

            var dlg = NewDialog(view, "Sign in");
            var area = AddLabel(dlg, (retry ? "That did not work — try again.\n\n" : "") +
                $"{host} requires a username and password" + (string.IsNullOrEmpty(realm) ? "." : $" ({realm})."));
            var user = Gtk.gtk_entry_new();
            var pass = Gtk.gtk_entry_new();
            Gtk.gtk_entry_set_visibility(pass, 0);
            Gtk.gtk_entry_set_activates_default(user, 1);
            Gtk.gtk_entry_set_activates_default(pass, 1);
            Gtk.gtk_box_pack_start(area, user, 0, 0, 0);
            Gtk.gtk_box_pack_start(area, pass, 0, 0, 0);
            Gtk.gtk_dialog_add_button(dlg, "Cancel", Gtk.ResponseCancel);
            Gtk.gtk_dialog_add_button(dlg, "Sign in", Gtk.ResponseOk);
            Gtk.gtk_dialog_set_default_response(dlg, Gtk.ResponseOk);
            GLib.Connect(dlg, "response", (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&OnAuthResponse,
                GLib.Stash(new Ask { Request = request, Dialog = dlg, UserEntry = user, PassEntry = pass }));
            Gtk.gtk_widget_show_all(dlg);
            return 1;
        }
        catch { return 0; }
    }

    /// <summary>Is <paramref name="host"/> (as the engine names a server: IPv6 without brackets) the host of <paramref name="page"/>?</summary>
    private static bool SameHost(Uri page, string host)
    {
        var h = host.Trim('[', ']');
        return h.Equals(page.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase)
            || h.Equals(page.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A proxy's question (its host is never the page's). An unknown answer counts as "a proxy": the question is shown.</summary>
    private static bool IsForProxy(IntPtr request)
    {
        try { return webkit_authentication_request_is_for_proxy(request) != 0; }
        catch { return true; }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnAuthResponse(IntPtr dlg, int response, IntPtr token)
    {
        var ask = GLib.Unstash<Ask>(token);
        try
        {
            if (ask is not null)
            {
                if (response == Gtk.ResponseOk)
                {
                    var u = GLib.Str(Gtk.gtk_entry_get_text(ask.UserEntry)) ?? "";
                    var p = GLib.Str(Gtk.gtk_entry_get_text(ask.PassEntry)) ?? "";
                    var cred = WebKit.webkit_credential_new(u, p, 0 /* WEBKIT_CREDENTIAL_PERSISTENCE_NONE */);
                    WebKit.webkit_authentication_request_authenticate(ask.Request, cred);
                    WebKit.webkit_credential_free(cred);
                }
                else WebKit.webkit_authentication_request_cancel(ask.Request);
                GLib.g_object_unref(ask.Request);
            }
        }
        catch { }
        Gtk.gtk_widget_destroy(dlg);
    }
}
