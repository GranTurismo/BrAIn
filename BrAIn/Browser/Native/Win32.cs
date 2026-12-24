using System.Runtime.InteropServices;

namespace BrAIn.Browser.Native;

/// <summary>Win32 window helpers. Windows-only call sites.</summary>
internal static class Win32
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    internal static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    internal static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Client-area size in physical pixels (the WebView2 views' bounds).</summary>
    internal static (int W, int H) ClientSize(IntPtr hwnd)
        => hwnd != IntPtr.Zero && GetClientRect(hwnd, out var r) ? (r.Right - r.Left, r.Bottom - r.Top) : (0, 0);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxNative(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>Plain topmost information box (the self-test report).</summary>
    internal static void MessageBox(string text, string caption)
        => MessageBoxNative(IntPtr.Zero, text, caption, 0x40 /*MB_ICONINFORMATION*/ | 0x40000 /*MB_TOPMOST*/);

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumProc proc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    /// <summary>Direct child windows of <paramref name="hwnd"/> (not their descendants).</summary>
    internal static List<IntPtr> DirectChildren(IntPtr hwnd)
    {
        var list = new List<IntPtr>();
        EnumChildWindows(hwnd, (h, _) => { if (GetParent(h) == hwnd) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    /// <summary>Raises a child window above its siblings without moving, resizing or activating it.</summary>
    internal static void BringToTop(IntPtr child)
    {
        const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010;
        if (child != IntPtr.Zero) SetWindowPos(child, IntPtr.Zero /*HWND_TOP*/, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
    }

    /// <summary>Diagnostics: the window's size and its child windows (top of z-order first, as enumerated).</summary>
    internal static string DescribeWindow(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder();
        GetWindowRect(hwnd, out var wr);
        var (cw, ch) = ClientSize(hwnd);
        sb.Append($"main hwnd {hwnd} window {wr.Right - wr.Left}x{wr.Bottom - wr.Top} client {cw}x{ch}");
        EnumChildWindows(hwnd, (h, _) =>
        {
            var cls = new System.Text.StringBuilder(64);
            GetClassNameW(h, cls, 64);
            GetWindowRect(h, out var r);
            sb.Append($"\n   child {h} parent {GetParent(h)} {cls} {(IsWindowVisible(h) ? "visible" : "hidden")} {r.Right - r.Left}x{r.Bottom - r.Top} @{r.Left},{r.Top}");
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }

    private const int GwlStyle = -16, GwlExStyle = -20;
    private const long WsThickFrame = 0x00040000, WsMinimizeBox = 0x00020000,
        WsMaximizeBox = 0x00010000, WsSysMenu = 0x00080000;
    private const long WsExAppWindow = 0x00040000, WsExToolWindow = 0x00000080;
    private const uint SwpNoMove = 0x0002, SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpFrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X; public int Y; }

    internal const int SwRestore = 9;
    internal const int WmNclButtonDown = 0x00A1;
    internal const int HtCaption = 2;

    // Resize hit codes for WM_NCLBUTTONDOWN (wParam) — JS sends the number.
    internal const int HtLeft = 10, HtRight = 11, HtTop = 12,
        HtTopLeft = 13, HtTopRight = 14, HtBottom = 15,
        HtBottomLeft = 16, HtBottomRight = 17;

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    internal static void Raise(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
        SetForegroundWindow(hwnd);
    }

    /// <summary>Hands mouse capture back to the OS and posts a non-client
    /// button-down, entering the native move/size modal loop. hitCode is a
    /// HT* value: HTCAPTION drags the window (with Aero Snap), HTLEFT..17
    /// resizes. Runs the classic borderless-window trick — works on the
    /// chromeless popup where no real non-client area exists.</summary>
    internal static void BeginNcDrag(IntPtr hwnd, int hitCode)
    {
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        GetCursorPos(out var p);
        PostMessage(hwnd, WmNclButtonDown, (IntPtr)hitCode,
            (IntPtr)((p.Y << 16) | (p.X & 0xFFFF)));
    }

    /// <summary>Chromeless windows are WS_POPUP: no taskbar button, no
    /// resize frame, no DWM shadow. Re-add THICKFRAME (invisible non-client
    /// border → native edge resizing + shadow + snap metrics) and
    /// APPWINDOW so the app keeps its taskbar/Alt-Tab presence.</summary>
    internal static void ApplyBorderlessChrome(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlStyle, (IntPtr)(style | WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu));
            var ex = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlExStyle, (IntPtr)((ex | WsExAppWindow) & ~WsExToolWindow));
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged);
            unsafe { SetWindowSubclass(hwnd, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&Sizes, 1, IntPtr.Zero); }
        }
        catch { /* best effort */ }
    }

    [DllImport("comctl32.dll")] private static extern int SetWindowSubclass(IntPtr h, IntPtr proc, nint id, IntPtr data);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l);

    /// <summary>A window without a title bar maximizes over the whole screen, taskbar included, unless it tells Windows otherwise: up to
    /// the taskbar, as every other window (F11 is there for the whole screen).</summary>
    [UnmanagedCallersOnly]
    private static unsafe IntPtr Sizes(IntPtr h, uint msg, IntPtr w, IntPtr l, IntPtr id, IntPtr data)
    {
        var result = DefSubclassProc(h, msg, w, l);
        if (msg == 0x0024 /*WM_GETMINMAXINFO*/ && l != IntPtr.Zero)
        {
            var m = new Monitor { Size = sizeof(Monitor) };
            if (GetMonitorInfoW(MonitorFromWindow(h, 2), ref m) != 0)
            {
                var p = (POINT*)l; // [1] the size and [2] the place when maximized; the window's invisible frame hangs over the edges
                int fx = Math.Max(0, -p[2].X), fy = Math.Max(0, -p[2].Y);
                p[1] = new POINT { X = m.WorkRight - m.WorkLeft + 2 * fx, Y = m.WorkBottom - m.WorkTop + 2 * fy };
                p[2] = new POINT { X = m.WorkLeft - m.Left - fx, Y = m.WorkTop - m.Top - fy };
            }
        }
        return result;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, out RECT r, uint flags);

    /// <summary>The window's first size is given in pixels, so on a screen set to 150 or 200 % it came out far too small (720 points wide,
    /// with the close button outside it). Same size in points everywhere, centred, never larger than the screen.</summary>
    /// <param name="always">Also on a screen at 100 %: the window was made off the screen (a start in the tray) and has no place yet.</param>
    internal static void SizeForScreen(IntPtr hwnd, int width, int height, bool always = false)
    {
        try
        {
            var scale = Math.Max(1, GetDpiForWindow(hwnd) / 96.0);
            if ((scale <= 1 && !always) || !SystemParametersInfo(0x0030 /*SPI_GETWORKAREA*/, 0, out var r, 0)) return;
            int sw = r.Right - r.Left, sh = r.Bottom - r.Top;
            int w = (int)Math.Min(width * scale, sw * 0.94), h = (int)Math.Min(height * scale, sh * 0.94);
            SetWindowPos(hwnd, IntPtr.Zero, r.Left + (sw - w) / 2, r.Top + (sh - h) / 2, w, h, SwpNoZOrder | 0x0010 /*no activation*/);
        }
        catch { /* best effort */ }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Placement { public int Size, Flags, Show, MinX, MinY, MaxX, MaxY, Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Monitor { public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags; }
    [DllImport("user32.dll")] private static extern int GetWindowPlacement(IntPtr h, ref Placement p);
    [DllImport("user32.dll")] private static extern int SetWindowPlacement(IntPtr h, ref Placement p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint which);
    [DllImport("user32.dll")] private static extern int GetMonitorInfoW(IntPtr monitor, ref Monitor info);
    private static (IntPtr Style, Placement Place, RECT At)? _windowed; // what the main window was before it filled the screen

    /// <summary>The window's rounded corners and the thin line Windows draws around it. Without them a full-screen window really
    /// reaches the edge of the screen; with them the desktop shows through there.</summary>
    private static void Edge(IntPtr hwnd, bool on)
    {
        try
        {
            int corners = on ? DwmwcpRound : 1 /*square*/, line = unchecked((int)(on ? 0xFFFFFFFF /*the usual one*/ : 0xFFFFFFFE /*none*/));
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corners, sizeof(int));
            DwmSetWindowAttribute(hwnd, 34 /*DWMWA_BORDER_COLOR*/, ref line, sizeof(int));
        }
        catch { /* Windows 10 has neither */ }
    }

    /// <summary>The main window fills its whole screen. (Photino's own property can't be asked: it takes every window without a title bar
    /// for a full-screen one, so the first F11 did nothing and a video's full-screen button only filled the window.)</summary>
    internal static bool IsFullScreen => _windowed is not null;

    /// <summary>UI thread. Fills the screen the window is on, or puts the window back as it was: size, place, maximized or not.</summary>
    internal static void SetFullScreen(IntPtr hwnd, bool on)
    {
        if (hwnd == IntPtr.Zero || on == IsFullScreen) return;
        if (_windowed is { } was)
        {
            _windowed = null;
            Edge(hwnd, true);
            SetWindowLongPtr(hwnd, GwlStyle, was.Style);
            SetWindowPlacement(hwnd, ref was.Place);
            // the exact place again: Windows takes the frame off a maximized window's size, and this window draws to its edge
            SetWindowPos(hwnd, IntPtr.Zero, was.At.Left, was.At.Top, was.At.Right - was.At.Left, was.At.Bottom - was.At.Top, SwpNoZOrder | SwpFrameChanged);
            return;
        }
        var place = new Placement { Size = Marshal.SizeOf<Placement>() };
        var m = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (GetWindowPlacement(hwnd, ref place) == 0 || GetMonitorInfoW(MonitorFromWindow(hwnd, 2 /*the nearest*/), ref m) == 0) return;
        if (place.Show == 2 /*minimized*/) place.Show = 9 /*restore*/;
        var style = GetWindowLongPtr(hwnd, GwlStyle);
        GetWindowRect(hwnd, out var at);
        _windowed = (style, place, at);
        Edge(hwnd, false);
        SetWindowLongPtr(hwnd, GwlStyle, (IntPtr)((long)style & ~0x00C40000L)); // without a frame to resize by
        SetWindowPos(hwnd, IntPtr.Zero, m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top, SwpNoZOrder | SwpFrameChanged);
    }

    /// <summary>Asks DWM for rounded window corners (Win11 default look;
    /// ignored on Win10).</summary>
    internal static void RoundCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var pref = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
        }
        catch { /* older OS — skip */ }
    }

    // ---------------- clipboard ----------------

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    /// <summary>Unicode text on the clipboard, or null. Serves the page
    /// menu's Paste command — WebView2's in-page clipboard.readText needs a
    /// permission grant real apps can't assume.</summary>
    internal static string? ClipboardText()
    {
        const uint CfUnicodeText = 13;
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var h = GetClipboardData(CfUnicodeText);
            if (h == IntPtr.Zero) return null;
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>Replaces the clipboard with Unicode text. Used by the
    /// browser_clipboard MCP tool.</summary>
    internal static bool SetClipboardText(string text)
    {
        const uint CfUnicodeText = 13, GmemMoveable = 0x2;
        var bytes = (text.Length + 1) * 2;
        var h = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
        if (h == IntPtr.Zero) return false;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); return false; }
        try
        {
            Marshal.Copy((text + "\0").ToCharArray(), 0, p, text.Length + 1);
        }
        finally { GlobalUnlock(h); }
        if (!OpenClipboard(IntPtr.Zero)) { GlobalFree(h); return false; }
        try
        {
            EmptyClipboard();
            // On success the system owns the handle; free it only on failure.
            if (SetClipboardData(CfUnicodeText, h) != IntPtr.Zero) return true;
            GlobalFree(h);
            return false;
        }
        finally { CloseClipboard(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] private static extern int FlashWindowEx(ref FlashInfo info);

    /// <summary>Lights up the window's button in the taskbar until the window comes to the front.</summary>
    internal static void Flash(IntPtr hwnd)
    {
        var f = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = hwnd, Flags = 2 | 12 /*the taskbar button, until in front*/, Count = 3 };
        FlashWindowEx(ref f);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);

    /// <summary>Replaces the clipboard with a PNG picture (the registered "PNG" format that browsers,
    /// Office and most editors read). Serves "Copy image" in the page menu.</summary>
    internal static bool SetClipboardPng(byte[] png)
    {
        const uint GmemMoveable = 0x2;
        if (png.Length == 0) return false;
        var fmt = RegisterClipboardFormatW("PNG");
        if (fmt == 0) return false;
        var h = GlobalAlloc(GmemMoveable, (UIntPtr)png.Length);
        if (h == IntPtr.Zero) return false;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); return false; }
        try { Marshal.Copy(png, 0, p, png.Length); }
        finally { GlobalUnlock(h); }
        if (!OpenClipboard(IntPtr.Zero)) { GlobalFree(h); return false; }
        try
        {
            EmptyClipboard();
            if (SetClipboardData(fmt, h) != IntPtr.Zero) return true;
            GlobalFree(h);
            return false;
        }
        finally { CloseClipboard(); }
    }

    // ---------------- consent prompt (password-vault unlock) ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CredUiInfo
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    /// <summary>Shows the dialog and hands back what was typed, packed, in a buffer it allocates (CoTaskMem) — it
    /// verifies NOTHING itself.</summary>
    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern uint CredUIPromptForWindowsCredentialsW(
        ref CredUiInfo pUiInfo, uint dwAuthError, ref uint pulAuthPackage,
        IntPtr pvInAuthBuffer, uint ulInAuthBufferSize,
        out IntPtr ppvOutAuthBuffer, out uint pulOutAuthBufferSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool pfSave, uint dwFlags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredUnPackAuthenticationBufferW(uint dwFlags, IntPtr pAuthBuffer, uint cbAuthBuffer,
        IntPtr pszUserName, ref uint pcchMaxUserName, IntPtr pszDomainName, ref uint pcchMaxDomainName,
        IntPtr pszPassword, ref uint pcchMaxPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredIsMarshaledCredentialW(string marshaledCredential);

    /// <summary>The password stays in unmanaged memory (an IntPtr), never in a managed string.</summary>
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(string lpszUsername, string? lpszDomain, IntPtr lpszPassword,
        uint dwLogonType, uint dwLogonProvider, out IntPtr phToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private enum Verdict { Verified, WrongSecret, Failed }

    /// <summary>Windows Security credential dialog pinned to the current user. What is typed (password, or the PIN of a
    /// PIN / smart-card tile) is checked with LogonUser, and the account it logs on must be the one running BrAIn.
    /// A wrong password or PIN asks again (up to three times, with Windows' own "incorrect" message). Cancel or any
    /// failure: false. Every buffer that held the secret is zeroed before it is freed.</summary>
    internal static bool ConsentPrompt(IntPtr hwndParent, string reason)
    {
        const uint Generic = 0x1, EnumerateCurrentUser = 0x200, LogonFailure = 1326;
        var info = new CredUiInfo
        {
            cbSize = (uint)Marshal.SizeOf<CredUiInfo>(),
            hwndParent = hwndParent,
            pszMessageText = reason,
            pszCaptionText = "BrAIn Passwords",
            hbmBanner = IntPtr.Zero,
        };
        uint authError = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint authPackage = 0;
            var save = false;
            var outBuf = IntPtr.Zero;
            uint outSize = 0;
            try
            {
                var rc = CredUIPromptForWindowsCredentialsW(ref info, authError, ref authPackage,
                    IntPtr.Zero, 0, out outBuf, out outSize, ref save,
                    Generic | EnumerateCurrentUser);
                if (rc != 0) return false; // 1223 = cancelled; anything else = the dialog failed
                switch (VerifyPackedCredential(outBuf, outSize))
                {
                    case Verdict.Verified: return true;
                    case Verdict.WrongSecret: authError = LogonFailure; break; // ask again: "the user name or password is incorrect"
                    default: return false;
                }
            }
            catch { return false; }
            finally
            {
                if (outBuf != IntPtr.Zero)
                {
                    Zero(outBuf, outSize);
                    Marshal.FreeCoTaskMem(outBuf);
                }
            }
        }
        return false;
    }

    /// <summary>Unpacks what the dialog returned and logs it on. Interactive first; a network logon only when the
    /// interactive one is refused for a reason other than a wrong password/PIN (e.g. a remote-desktop-only account),
    /// so a wrong secret counts once against the account's lockout policy.</summary>
    private static Verdict VerifyPackedCredential(IntPtr buf, uint size)
    {
        const uint ProtectedCredentials = 0x1, LogonInteractive = 2, LogonNetwork = 3, ProviderDefault = 0;
        const int LogonFailure = 1326;
        if (buf == IntPtr.Zero || size == 0) return Verdict.Failed;
        // CRED_PACK_PROTECTED_CREDENTIALS decrypts a protected password; a plain-text buffer may need the flag off
        foreach (var flags in new[] { ProtectedCredentials, 0u })
        {
            if (!Unpack(flags, buf, size, out var user, out var domain, out var pw, out var pwBytes)) continue;
            try
            {
                if (!LogonUserW(user, domain, pw, LogonInteractive, ProviderDefault, out var token))
                {
                    if (Marshal.GetLastWin32Error() == LogonFailure) return Verdict.WrongSecret;
                    if (!LogonUserW(user, domain, pw, LogonNetwork, ProviderDefault, out token))
                        return Marshal.GetLastWin32Error() == LogonFailure ? Verdict.WrongSecret : Verdict.Failed;
                }
                try { return TokenIsCurrentUser(token) ? Verdict.Verified : Verdict.Failed; }
                finally { CloseHandle(token); }
            }
            finally
            {
                Zero(pw, pwBytes);
                Marshal.FreeHGlobal(pw);
            }
        }
        return Verdict.Failed;
    }

    /// <summary>CredUnPackAuthenticationBufferW into fresh buffers. The password is left in unmanaged memory
    /// (<paramref name="pw"/>, <paramref name="pwBytes"/> long) for the caller to zero and free; user and domain are
    /// split the way LogonUser wants them ("DOMAIN\user" → domain + user; a UPN or a marshaled credential stays whole).</summary>
    private static bool Unpack(uint flags, IntPtr buf, uint size, out string user, out string? domain, out IntPtr pw, out int pwBytes)
    {
        const int InsufficientBuffer = 122;
        user = ""; domain = null; pw = IntPtr.Zero; pwBytes = 0;
        uint u = 1024, d = 1024, p = 1024; // characters; longer than CredUI's limits (513 / 337 / 256)
        for (var round = 0; round < 2; round++)
        {
            if (u > 65536 || d > 65536 || p > 65536) return false;
            int ub = (int)Math.Max(u, 1) * 2, db = (int)Math.Max(d, 1) * 2, pb = (int)Math.Max(p, 1) * 2;
            IntPtr ubuf = Marshal.AllocHGlobal(ub), dbuf = Marshal.AllocHGlobal(db), pbuf = Marshal.AllocHGlobal(pb);
            Zero(ubuf, ub); Zero(dbuf, db); Zero(pbuf, pb);
            var keepPw = false;
            try
            {
                if (CredUnPackAuthenticationBufferW(flags, buf, size, ubuf, ref u, dbuf, ref d, pbuf, ref p))
                {
                    user = Marshal.PtrToStringUni(ubuf) ?? "";
                    var dom = Marshal.PtrToStringUni(dbuf) ?? "";
                    if (dom.Length == 0 && user.IndexOf('\\') is var i and > 0 && !CredIsMarshaledCredentialW(user))
                    {
                        dom = user[..i];
                        user = user[(i + 1)..];
                    }
                    domain = dom.Length > 0 ? dom : null;
                    if (user.Length == 0) return false;
                    pw = pbuf; pwBytes = pb; keepPw = true;
                    return true;
                }
                if (Marshal.GetLastWin32Error() != InsufficientBuffer) return false;
                // u / d / p now hold the sizes it needs: once more with those
            }
            finally
            {
                Zero(ubuf, ub); Marshal.FreeHGlobal(ubuf);
                Zero(dbuf, db); Marshal.FreeHGlobal(dbuf);
                if (!keepPw) { Zero(pbuf, pb); Marshal.FreeHGlobal(pbuf); }
            }
        }
        return false;
    }

    /// <summary>Whether a LogonUser token belongs to the account running this process (same user SID).</summary>
    private static bool TokenIsCurrentUser(IntPtr token)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var who = new System.Security.Principal.WindowsIdentity(token);
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            return who.User is { } a && me.User is { } b && a.Equals(b);
        }
        catch { return false; }
    }

    /// <summary>Zeroes unmanaged memory in a way the JIT can't drop as a dead store.</summary>
    private static unsafe void Zero(IntPtr p, long bytes)
    {
        if (p == IntPtr.Zero || bytes <= 0) return;
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(new Span<byte>((void*)p, checked((int)bytes)));
    }

    // ---------------- DPAPI (password-vault key protection) ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, IntPtr szDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const uint CryptProtectUiForbidden = 0x1;

    /// <summary>Per-user DPAPI protection — the vault key file can only be
    /// unwrapped by the same Windows account, no prompt, no key UI.</summary>
    internal static byte[]? DpapiProtect(byte[] data)
    {
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            if (!CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, CryptProtectUiForbidden, out var output)) return null;
            try
            {
                var buf = new byte[output.cbData];
                Marshal.Copy(output.pbData, buf, 0, output.cbData);
                return buf;
            }
            finally { LocalFree(output.pbData); }
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(input.pbData); }
    }

    internal static byte[]? DpapiUnprotect(byte[] data)
    {
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, CryptProtectUiForbidden, out var output)) return null;
            try
            {
                var buf = new byte[output.cbData];
                Marshal.Copy(output.pbData, buf, 0, output.cbData);
                return buf;
            }
            finally { LocalFree(output.pbData); }
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(input.pbData); }
    }
}
