using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// HTTP authentication on macOS: a server that answers 401 (or a proxy 407) with WWW-Authenticate: Basic / Digest / NTLM /
/// Negotiate gets a user-name and password question, like Safari's. WKWebView shows nothing by itself — it asks the navigation
/// delegate (webView:didReceiveAuthenticationChallenge:completionHandler:), and Photino's delegate answers "default handling",
/// so such a page used to show only the server's error page. <see cref="Install"/> puts this method in front of the
/// delegate class's own (every tab, popup and private tab shares that one delegate object, see WkTabs.Create), wired from
/// <see cref="WkDownloads.Install"/> like the download methods.
///   - Only those four password schemes are ours. Everything else — server trust (TLS certificates), client certificates —
///     goes to the delegate's original method untouched, so TLS behaves exactly as before.
///   - OK: the credential is used for this session only (NSURLCredentialPersistenceForSession): it lives in the network session
///     of that tab's data store — a private tab's dies with it — and nothing is written to the Keychain.
///   - Cancel (or a headless BrAIn nobody could answer): the challenge is cancelled.
///   - Several requests asking the same question at once (a page and its images) share one dialog and its answer.
/// Runs on the main thread, inside WebKit's callback; every completion block is called exactly once.
/// </summary>
internal static unsafe partial class WkAuth
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    [LibraryImport(LibObjC)] private static partial IntPtr class_getInstanceMethod(IntPtr cls, IntPtr sel);
    [LibraryImport(LibObjC)] private static partial IntPtr method_getImplementation(IntPtr method);
    [LibraryImport(LibObjC)] private static partial IntPtr object_getClass(IntPtr obj);
    [LibraryImport(LibObjC)] private static partial IntPtr class_getSuperclass(IntPtr cls);
    [LibraryImport(LibObjC, EntryPoint = "class_replaceMethod")]
    private static partial IntPtr ClassReplaceMethod(IntPtr cls, IntPtr sel, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);
    [LibraryImport(LibSystem, EntryPoint = "_Block_copy")] private static partial IntPtr BlockCopy(IntPtr block);
    [LibraryImport(LibSystem, EntryPoint = "_Block_release")] private static partial void BlockRelease(IntPtr block);

    // NSURLSessionAuthChallengeDisposition
    private const nint UseCredential = 0, PerformDefaultHandling = 1, CancelChallenge = 2;
    private const nint PersistenceForSession = 1; // NSURLCredentialPersistenceForSession

    private static readonly HashSet<string> PasswordMethods = new(StringComparer.Ordinal)
    {
        "NSURLAuthenticationMethodHTTPBasic", "NSURLAuthenticationMethodHTTPDigest",
        "NSURLAuthenticationMethodNTLM", "NSURLAuthenticationMethodNegotiate",
    };

    private static IntPtr SelChallenge => ObjC.Sel("webView:didReceiveAuthenticationChallenge:completionHandler:");

    /// <summary>Delegate class → the IMP it had before ours (zero: none, answer "default handling").</summary>
    private static readonly Dictionary<IntPtr, IntPtr> _orig = new();

    /// <summary>Questions on screen: key → handlers (copied) of the requests waiting for the same answer.</summary>
    private static readonly Dictionary<string, List<IntPtr>> _waiting = new();

    internal static Action<string>? Log = BrowserController.Log;

    /// <summary>Main thread, before the delegate is (re)assigned to a view — WKWebView reads which methods it has at that moment.
    /// Idempotent per class.</summary>
    internal static void Install(IntPtr delegateClass)
    {
        if (delegateClass == IntPtr.Zero) return;
        lock (_orig)
        {
            if (_orig.ContainsKey(delegateClass)) return;
            var m = class_getInstanceMethod(delegateClass, SelChallenge); // also finds an inherited one
            var before = m == IntPtr.Zero ? IntPtr.Zero : method_getImplementation(m);
            var replaced = ClassReplaceMethod(delegateClass, SelChallenge,
                (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnChallenge, "v@:@@@?");
            _orig[delegateClass] = replaced != IntPtr.Zero ? replaced : before;
        }
    }

    private static IntPtr OriginalFor(IntPtr self)
    {
        lock (_orig)
        {
            for (var c = object_getClass(self); c != IntPtr.Zero; c = class_getSuperclass(c))
                if (_orig.TryGetValue(c, out var imp)) return imp;
        }
        return IntPtr.Zero;
    }

    // completionHandler(NSURLSessionAuthChallengeDisposition, NSURLCredential*): block invoke pointer at +16
    private static void Answer(IntPtr handler, nint disposition, IntPtr credential)
        => ((delegate* unmanaged<IntPtr, nint, IntPtr, void>)Marshal.ReadIntPtr(handler, 16))(handler, disposition, credential);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnChallenge(IntPtr self, IntPtr cmd, IntPtr webView, IntPtr challenge, IntPtr handler)
    {
        if (handler == IntPtr.Zero) return;
        string? method = null;
        try
        {
            var ps = ObjC.Send(challenge, ObjC.Sel("protectionSpace"));
            if (ps != IntPtr.Zero) method = ObjC.NsStringToString(ObjC.Send(ps, ObjC.Sel("authenticationMethod")));
        }
        catch { }

        if (method is null || !PasswordMethods.Contains(method))
        {
            // TLS server trust, client certificates, ...: exactly what the delegate did before
            var orig = OriginalFor(self);
            if (orig != IntPtr.Zero)
                ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)orig)(self, cmd, webView, challenge, handler);
            else Answer(handler, PerformDefaultHandling, IntPtr.Zero);
            return;
        }

        var answered = false;
        string? key = null;
        try
        {
            if (MacView.Headless) { answered = true; Answer(handler, CancelChallenge, IntPtr.Zero); return; }

            var ps = ObjC.Send(challenge, ObjC.Sel("protectionSpace"));
            var host = ObjC.NsStringToString(ObjC.Send(ps, ObjC.Sel("host"))) ?? "";
            var port = ObjC.SendNInt(ps, ObjC.Sel("port"));
            var realm = ObjC.NsStringToString(ObjC.Send(ps, ObjC.Sel("realm")));
            var protocol = ObjC.NsStringToString(ObjC.Send(ps, ObjC.Sel("protocol"))) ?? "";
            var proxy = ObjC.SendBoolRet(ps, ObjC.Sel("isProxy")) != 0;
            var secureCred = ObjC.SendBoolRet(ps, ObjC.Sel("receivesCredentialSecurely")) != 0;
            var failures = ObjC.SendNInt(challenge, ObjC.Sel("previousFailureCount"));
            string? lastUser = null;
            var proposed = ObjC.Send(challenge, ObjC.Sel("proposedCredential"));
            if (proposed != IntPtr.Zero) lastUser = ObjC.NsStringToString(ObjC.Send(proposed, ObjC.Sel("user")));
            var priv = webView != IntPtr.Zero && WkTabs.IsPrivateView(webView);

            // Only the page's own server may ask. A question from another host comes from something the page pulls in (an image,
            // a script, a frame): shown over the page it would pass for the page's own and hand that host the password, so it is
            // cancelled, as Chrome does for cross-origin subresources. The view's address is the page being loaded (it follows a
            // redirect before the new server is asked), so the page itself and proxies still ask.
            var pageHost = PageHost(webView);
            if (!proxy && !string.IsNullOrEmpty(pageHost) && host.Length > 0 && !pageHost.Trim('[', ']').Equals(host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
            {
                answered = true;
                Answer(handler, CancelChallenge, IntPtr.Zero);
                if (!priv) Log?.Invoke($"http auth for {host}: cancelled, the page is on {pageHost}");
                return;
            }

            // a private tab's question never gets a normal tab's answer: the data store is part of the key
            var cfg = webView == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(webView, ObjC.Sel("configuration"));
            var store = cfg == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(cfg, ObjC.Sel("websiteDataStore"));
            key = $"{store:x}|{proxy}|{protocol}|{host}|{port}|{realm}|{method}";
            if (_waiting.TryGetValue(key, out var queue)) { answered = true; queue.Add(BlockCopy(handler)); return; }
            _waiting[key] = new List<IntPtr>();

            var defaultPort = protocol.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
            var where = port > 0 && port != defaultPort ? $"{host}:{port}" : host;
            var plain = protocol.Equals("http", StringComparison.OrdinalIgnoreCase);
            var ok = Ask(where, realm, proxy, failures, plain, plain && !secureCred, lastUser, out var user, out var pass);

            var cred = ok
                ? ObjC.Send(ObjC.GetClass("NSURLCredential"), ObjC.Sel("credentialWithUser:password:persistence:"),
                    ObjC.NsString(user), ObjC.NsString(pass), PersistenceForSession)
                : IntPtr.Zero;
            var disposition = ok && cred != IntPtr.Zero ? UseCredential : CancelChallenge;
            answered = true;
            Answer(handler, disposition, cred);
            if (_waiting.Remove(key, out var late))
                foreach (var h in late) { Answer(h, disposition, cred); BlockRelease(h); }
            key = null;
            // a private or Ghost tab leaves no trace in the log
            if (!priv) Log?.Invoke($"http auth for {where}: {(disposition == UseCredential ? "signed in" : "cancelled")}{(failures > 0 ? $" (attempt {failures + 1})" : "")}");
        }
        catch (Exception ex)
        {
            Log?.Invoke("http auth question failed: " + ex.Message);
            try
            {
                if (!answered) Answer(handler, CancelChallenge, IntPtr.Zero);
                if (key is not null && _waiting.Remove(key, out var late))
                    foreach (var h in late) { Answer(h, CancelChallenge, IntPtr.Zero); BlockRelease(h); }
            }
            catch { }
        }
    }

    /// <summary>The host of the page the view shows or is loading (WKWebView.URL), null when it has none.</summary>
    private static string? PageHost(IntPtr webView)
    {
        if (webView == IntPtr.Zero) return null;
        var url = ObjC.Send(webView, ObjC.Sel("URL"));
        return url == IntPtr.Zero ? null : ObjC.NsStringToString(ObjC.Send(url, ObjC.Sel("host")));
    }

    /// <summary>The question: a modal alert with a user-name field and a password field. True = sign in.</summary>
    private static bool Ask(string where, string? realm, bool proxy, nint failures, bool plainHttp, bool passwordInClear,
        string? lastUser, out string user, out string pass)
    {
        user = pass = "";
        var alert = ObjC.Send(ObjC.Send(ObjC.GetClass("NSAlert"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        try
        {
            ObjC.Send(alert, ObjC.Sel("setMessageText:"), ObjC.NsString(proxy
                ? $"The proxy {where} needs a user name and password"
                : $"Sign in to {where}"));
            var info = new List<string>();
            if (failures > 0) info.Add("Wrong user name or password. Please try again.");
            if (!string.IsNullOrEmpty(realm)) info.Add($"The {(proxy ? "proxy" : "site")} says: “{realm}”");
            if (passwordInClear) info.Add("This connection is not secure (http:): your user name and password will be sent unencrypted.");
            else if (plainHttp) info.Add("This connection is not secure (http:): it is not encrypted.");
            ObjC.Send(alert, ObjC.Sel("setInformativeText:"), ObjC.NsString(string.Join("\n\n", info)));
            ObjC.Send(alert, ObjC.Sel("addButtonWithTitle:"), ObjC.NsString("Sign In"));
            ObjC.Send(alert, ObjC.Sel("addButtonWithTitle:"), ObjC.NsString("Cancel"));

            var box = ObjC.Send(ObjC.Send(ObjC.GetClass("NSView"), ObjC.Sel("alloc")), ObjC.Sel("init"));
            ObjC.SendRectArg(box, ObjC.Sel("setFrame:"), new MacWindow.CGRect { X = 0, Y = 0, W = 260, H = 58 });
            var userField = ObjC.Send(ObjC.GetClass("NSTextField"), ObjC.Sel("textFieldWithString:"), ObjC.NsString(lastUser ?? ""));
            var passField = ObjC.Send(ObjC.GetClass("NSSecureTextField"), ObjC.Sel("textFieldWithString:"), ObjC.NsString(""));
            ObjC.SendRectArg(userField, ObjC.Sel("setFrame:"), new MacWindow.CGRect { X = 0, Y = 32, W = 260, H = 24 });
            ObjC.SendRectArg(passField, ObjC.Sel("setFrame:"), new MacWindow.CGRect { X = 0, Y = 0, W = 260, H = 24 });
            ObjC.Send(userField, ObjC.Sel("setPlaceholderString:"), ObjC.NsString("User name"));
            ObjC.Send(passField, ObjC.Sel("setPlaceholderString:"), ObjC.NsString("Password"));
            ObjC.Send(box, ObjC.Sel("addSubview:"), userField);
            ObjC.Send(box, ObjC.Sel("addSubview:"), passField);
            ObjC.Send(alert, ObjC.Sel("setAccessoryView:"), box);
            ObjC.Send(box, ObjC.Sel("release")); // the alert holds it
            ObjC.Send(alert, ObjC.Sel("layout"));

            var win = ObjC.Send(alert, ObjC.Sel("window"));
            if (win != IntPtr.Zero)
            {
                ObjC.Send(win, ObjC.Sel("setLevel:"), (IntPtr)3); // above the (maybe full-screen) browser window
                ObjC.Send(win, ObjC.Sel("setInitialFirstResponder:"), string.IsNullOrEmpty(lastUser) ? userField : passField);
            }

            var answer = ObjC.SendNInt(alert, ObjC.Sel("runModal"));
            if (answer != 1000) return false; // NSAlertFirstButtonReturn = Sign In
            user = ObjC.NsStringToString(ObjC.Send(userField, ObjC.Sel("stringValue"))) ?? "";
            pass = ObjC.NsStringToString(ObjC.Send(passField, ObjC.Sel("stringValue"))) ?? "";
            return true;
        }
        finally { ObjC.Send(alert, ObjC.Sel("release")); }
    }
}
