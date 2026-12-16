using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace BrAIn.Browser.Win;

/// <summary>
/// The toolbar in a view of its own on Windows (counterpart of Mac/WkBar.cs and Linux/LinuxBar.cs): no web page runs where the toolbar
/// runs, so a page can't press its buttons, and every site lays out below the strip.
///
/// Page views are ordinary child windows, and a child window can't be see-through to its siblings. So the toolbar is drawn by
/// DirectComposition into a window without a surface of its own (WS_EX_NOREDIRECTIONBITMAP) that lies over the page views: while a menu
/// is open that window grows over the page and the page shows around and through the menu. The price is that the mouse has to be handed
/// to the toolbar's view by hand (<see cref="Input"/>); the keyboard goes there by itself once the view has the focus.
///
/// Everything here runs on the UI thread, except the two Create functions: they are called from any other thread and take every step there.
/// </summary>
internal static partial class WinBar
{
    internal const double BarHeight = 46, SidePanelWidth = 400;
    /// <summary>The page and the side panel lie in the window as cards, this far from its edges (as on macOS, see WkFrame).</summary>
    internal const double Inset = 8;
    private const string BarUrl = "https://brain-bar.invalid/", SideUrl = "https://brain-side.invalid/";

    private static WinTabs? _tabs;
    private static IntPtr _main, _hwnd, _sideHwnd, _device, _target, _visual;
    private static CoreWebView2CompositionController? _bar;
    private static CoreWebView2Controller? _side;
    private static string _mode = "bar";
    private static bool _sideOpen, _pageFull, _tracking, _pressed;
    private static Rectangle _barAt, _sideAt;

    internal static Action<string>? OnBarMessage, OnSideMessage, Log;
    internal static Action? FocusPage;
    internal static bool Exists => _bar is not null;
    /// <summary>The keyboard is in the toolbar, not in the page (and was, when another app has the keyboard now).</summary>
    internal static bool HasFocus { get; private set; }
    internal static void PageHasFocus() => HasFocus = false;
    internal static bool SideExists => _side is not null;
    internal static bool SideOpen => _sideOpen;
    /// <summary>The window the toolbar is drawn in; page views stay below it.</summary>
    internal static IntPtr Hwnd => _hwnd;

    private static double Scale => Math.Max(1, GetDpiForWindow(_main) / 96.0);
    private static int Px(double points) => (int)Math.Round(points * Scale);

    // ---------------------------------------------------------------- making it

    /// <summary>Creates the toolbar over <paramref name="main"/>. False: this computer can't do it, and nothing is left behind.</summary>
    internal static async Task<bool> CreateAsync(WinTabs tabs, IntPtr main, string script, string html)
    {
        if (_bar is not null) return true;
        _tabs = tabs;
        _main = main;
        try
        {
            tabs.Ui(() => { NewWindow(); NewVisual(); });
            var bar = await tabs.NewChromeAsync(env => Options(env) is { } o
                ? env.CreateCoreWebView2CompositionControllerAsync(_hwnd, o) : env.CreateCoreWebView2CompositionControllerAsync(_hwnd), 8);
            tabs.Ui(() =>
            {
                bar.RootVisualTarget = Marshal.GetObjectForIUnknown(_visual);
                ((CoreWebView2Controller)bar).DefaultBackgroundColor = Color.Transparent;
                bar.CursorChanged += (_, _) => { if (_tracking) SetCursor(bar.Cursor); };
                ((CoreWebView2Controller)bar).MoveFocusRequested += (_, e) => { e.Handled = true; FocusPage?.Invoke(); }; // Tab past the last button
                Dress(bar, tabs.Env!, BarUrl, html, m => OnBarMessage?.Invoke(m));
            });
            await WinTabs.Run(() => bar.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(Only(BarUrl, script)), tabs.Ui).WaitAsync(TimeSpan.FromSeconds(6));
            tabs.Ui(() =>
            {
                Commit();
                _bar = bar;
                Layout("bar");
                ((CoreWebView2Controller)bar).IsVisible = true;
                ShowWindow(_hwnd, 8 /*SW_SHOWNA*/);
                Raise();
                bar.CoreWebView2.Navigate(BarUrl);
                string? no;
                try { no = WinBarDrop.Attach(_hwnd, bar); } catch (Exception ex) { no = ex.Message; }
                if (no is not null) Log?.Invoke("no drag and drop in the toolbar: " + no);
            });
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("a toolbar view of its own isn't possible here: " + ex.Message);
            try { tabs.Ui(Destroy); } catch { }
            return false;
        }
    }

    private static string Only(string own, string script) => "if(location.href==='" + own + "'&&window.top===window){" + script + "\n}";

    internal static void Destroy()
    {
        HasFocus = false;
        WinOverlay.Destroy();
        WinBarDrop.Detach();
        foreach (var c in new[] { _bar, _side }) try { c?.Close(); } catch { }
        _bar = null;
        _side = null;
        _sideHwnd = IntPtr.Zero;
        _sideOpen = false;
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        foreach (var p in new[] { _visual, _target, _device }) if (p != IntPtr.Zero) Marshal.Release(p);
        _visual = _target = _device = IntPtr.Zero;
    }

    /// <summary>The toolbar's views keep nothing on disk: the site icons they show (private tabs' too) stay out of the profile.</summary>
    private static CoreWebView2ControllerOptions? Options(CoreWebView2Environment env)
    {
        try
        {
            var o = env.CreateCoreWebView2ControllerOptions();
            o.ProfileName = "brainbar";
            o.IsInPrivateModeEnabled = true;
            return o;
        }
        catch { return null; } // a runtime older than 101
    }

    /// <summary>What both of BrAIn's own views need. Everything they send is trusted (MessageTrust: fromBar), so only BrAIn's own document
    /// may ever load in them, it is served from memory, and nothing is taken from any other address.</summary>
    private static void Dress(CoreWebView2Controller c, CoreWebView2Environment env, string own, string html, Action<string> said)
    {
        var core = c.CoreWebView2;
        var s = core.Settings;
        s.AreDevToolsEnabled = s.IsZoomControlEnabled = s.IsStatusBarEnabled = s.AreBrowserAcceleratorKeysEnabled = false;
        try { s.IsPinchZoomEnabled = s.IsSwipeNavigationEnabled = s.IsPasswordAutosaveEnabled = s.IsGeneralAutofillEnabled = false; } catch { }
        core.AddWebResourceRequestedFilter(own + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!e.Request.Uri.StartsWith(own, StringComparison.Ordinal)) return;
            var found = e.Request.Uri == own;
            e.Response = env.CreateWebResourceResponse(new MemoryStream(found ? System.Text.Encoding.UTF8.GetBytes(html) : []),
                found ? 200 : 404, found ? "OK" : "Not Found", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        };
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri == own) return;
            e.Cancel = true;
            Log?.Invoke("the toolbar/side panel refused to load another document");
        };
        core.FrameNavigationStarting += (_, e) => { if (e.Uri is not ("about:blank" or "about:srcdoc")) e.Cancel = true; };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.WebMessageReceived += (_, e) =>
        {
            if (e.Source != own) return;
            string m;
            try { m = e.TryGetWebMessageAsString(); } catch { return; }
            if (m.Length > 0) said(m);
        };
        var crashes = new Queue<long>();
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)) return;
            var now = Environment.TickCount64;
            while (crashes.Count > 0 && now - crashes.Peek() > 30_000) crashes.Dequeue();
            crashes.Enqueue(now);
            if (own == BarUrl) OnBarMessage?.Invoke("brain:barcrash");
            if (crashes.Count <= 3) core.Reload(); // the page says barready again and the controller pushes the state
        };
        try { core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true; } catch { }
    }

    // ---------------------------------------------------------------- where everything is

    /// <summary>Where page views go inside the main window: under the strip, left of the side panel; all of it while a page is
    /// fullscreen. Null: there is no toolbar view and pages fill the window.</summary>
    internal static Rectangle? PageArea(int w, int h)
    {
        if (_bar is null || _pageFull) return null;
        int top = Px(BarHeight), inset = Px(Inset);
        return new Rectangle(inset, top, Math.Max(1, w - SideWidth(w) - 2 * inset), Math.Max(1, h - top - inset));
    }

    private static int SideWidth(int windowWidth)
        => _sideOpen && _side is not null && windowWidth > Px(SidePanelWidth + 320) ? Px(SidePanelWidth) : 0;

    /// <summary>"bar" = the strip, "full" = the whole window (menus, the palette), or a height in points for something small below the
    /// strip. Null: the window's size changed. Page views don't move when a menu opens.</summary>
    internal static void Layout(string? mode = null)
    {
        if (_bar is null) return;
        if (mode is not null) _mode = mode;
        var (w, h) = Native.Win32.ClientSize(_main);
        if (w <= 0 || h <= 0) return; // minimized
        var height = _mode == "full" ? h
            : double.TryParse(_mode, NumberStyles.Float, CultureInfo.InvariantCulture, out var points) ? Math.Clamp(Px(points), Px(BarHeight), Math.Max(h, Px(BarHeight)))
            : Px(BarHeight);
        var at = new Rectangle(0, 0, w, height);
        if (at != _barAt)
        {
            _barAt = at;
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, w, height, 0x0010 | 0x0004); // no activation, same place in the pile
            ((CoreWebView2Controller)_bar).Bounds = at;
        }
        WinOverlay.Layout(_main, PageArea(w, h), new Rectangle(0, 0, w, h), _pageFull ? 0 : height, Scale);
        if (_side is null) return;
        var side = SideWidth(w);
        var top = Px(BarHeight);
        var sideAt = new Rectangle(w - side, top, Math.Max(1, side - Px(Inset)), Math.Max(1, h - top - Px(Inset)));
        if (side > 0 && sideAt != _sideAt) _side.Bounds = _sideAt = sideAt;
        if (_side.IsVisible != (side > 0 && !_pageFull)) _side.IsVisible = side > 0 && !_pageFull;
    }

    /// <summary>A page entered or left its own fullscreen: the toolbar and the side panel step aside.</summary>
    internal static void PageFullscreen(bool on)
    {
        if (_bar is null || _pageFull == on) return;
        _pageFull = on;
        ((CoreWebView2Controller)_bar).IsVisible = !on;
        ShowWindow(_hwnd, on ? 0 : 8);
        Layout();
        _tabs?.RefitAll();
        if (!on) Raise();
    }

    /// <summary>The main window moved: the views place their own pop-ups (lists, tooltips) by it.</summary>
    internal static void Moved()
    {
        try { ((CoreWebView2Controller?)_bar)?.NotifyParentWindowPositionChanged(); _side?.NotifyParentWindowPositionChanged(); } catch { }
    }

    /// <summary>Back above the page views (and the window they cover), after one of them was shown: the side panel, then the toolbar, whose
    /// menus open over both.</summary>
    internal static void Raise() { Native.Win32.BringToTop(_sideHwnd); Native.Win32.BringToTop(_hwnd); }

    /// <summary>Host → toolbar.</summary>
    internal static void Eval(string js) => _tabs?.Ui(() => { try { if (_bar is not null) _ = _bar.CoreWebView2.ExecuteScriptAsync(js); } catch { } });
    internal static void EvalSide(string js) => _tabs?.Ui(() => { try { if (_side is not null) _ = _side.CoreWebView2.ExecuteScriptAsync(js); } catch { } });

    internal static void FocusBar() { if (_bar is not null) SetFocus(_hwnd); } // WM_SETFOCUS hands it to the view

    // ---------------------------------------------------------------- the side panel

    internal static async Task<bool> CreateSideAsync(string script, string html)
    {
        if (_side is not null) return true;
        if (_bar is null || _tabs is null) return false;
        List<IntPtr> before = [];
        var side = await _tabs.NewChromeAsync(env =>
        {
            before = Native.Win32.DirectChildren(_main);
            return Options(env) is { } o ? env.CreateCoreWebView2ControllerAsync(_main, o) : env.CreateCoreWebView2ControllerAsync(_main);
        });
        _tabs.Ui(() =>
        {
            _sideHwnd = Native.Win32.DirectChildren(_main).FirstOrDefault(h => !before.Contains(h));
            side.IsVisible = false;
            side.DefaultBackgroundColor = Color.FromArgb(255, 0x11, 0x0f, 0x0d);
            Dress(side, _tabs.Env!, SideUrl, html, m => OnSideMessage?.Invoke(m));
        });
        await WinTabs.Run(() => side.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(Only(SideUrl, script)), _tabs.Ui).WaitAsync(TimeSpan.FromSeconds(6));
        _tabs.Ui(() => { _side = side; side.CoreWebView2.Navigate(SideUrl); });
        return true;
    }

    internal static bool SetSideOpen(bool open)
    {
        if (_side is null) return false;
        _sideOpen = open;
        Layout();
        _tabs?.RefitAll();
        Raise();
        if (_side.IsVisible) try { _side.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
        return open;
    }

    // ---------------------------------------------------------------- the window it is drawn in

    private const string ClassName = "BrAInToolbar";

    private static unsafe void NewWindow()
    {
        var instance = GetModuleHandleW(IntPtr.Zero);
        fixed (char* name = ClassName)
        {
            var c = new WindowClass { Size = (uint)sizeof(WindowClass), Style = 0x0008 /*double clicks*/, Proc = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc, Instance = instance, Name = (IntPtr)name };
            RegisterClassExW(ref c); // a second time fails, and the first one still counts
        }
        // child of the main window, clipping its siblings, with no surface of its own: what isn't drawn is see-through
        // (WS_EX_TRANSPARENT: without it Windows cuts the page out wherever this window lies over it, and the desktop shows through)
        _hwnd = CreateWindowExW(0x00200000 | 0x00000020, ClassName, "", 0x40000000 | 0x04000000, 0, 0, 1, 1, _main, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("no window (" + Marshal.GetLastPInvokeError() + ")");
    }

    private static unsafe void NewVisual()
    {
        Check(DCompositionCreateDevice2(IntPtr.Zero, new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), out _device), "device"); // IDCompositionDevice
        var device = *(void***)_device;
        IntPtr target, visual;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)device[6])(_device, _hwnd, 1, &target), "target"); // CreateTargetForHwnd
        _target = target;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)device[7])(_device, &visual), "visual");                       // CreateVisual
        _visual = visual;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(void***)_target)[3])(_target, _visual), "root");              // SetRoot
    }

    private static unsafe void Commit() => Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)_device)[3])(_device), "commit");

    private static void Check(int hr, string what) { if (hr < 0) throw new InvalidOperationException(what + " 0x" + hr.ToString("x8")); }

    [UnmanagedCallersOnly]
    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try { if (hwnd == _hwnd && _bar is not null && Input(msg, w, l) is { } r) return r; }
        catch { /* the view is closing */ }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    private static unsafe IntPtr? Input(uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case 0x0014: return 1;                                                          // WM_ERASEBKGND: nothing to erase
            case 0x0007: HasFocus = true; ((CoreWebView2Controller)_bar!).MoveFocus(CoreWebView2MoveFocusReason.Programmatic); return 0; // WM_SETFOCUS
            case 0x0020 when ((long)l & 0xffff) == 1: SetCursor(_bar!.Cursor); return 1;    // WM_SETCURSOR over the client area
            case 0x0215 when _pressed:                                                      // WM_CAPTURECHANGED: Windows took the press over (the window is being
                _pressed = false;                                                           // dragged), so the toolbar never hears the button go up
                _bar!.SendMouseInput(CoreWebView2MouseEventKind.LeftButtonUp, 0, 0, new Point(-1, -1));
                return 0;
            case 0x02A3: _tracking = false; _bar!.SendMouseInput(CoreWebView2MouseEventKind.Leave, 0, 0, Point.Empty); return 0;
        }
        if (msg is < 0x0200 or > 0x020E) return null;
        var at = new Point((short)((long)l & 0xffff), (short)(((long)l >> 16) & 0xffff));
        uint data = 0;
        if (msg is 0x020A or 0x020E) { ScreenToClient(_hwnd, &at); data = (uint)(short)(((long)w >> 16) & 0xffff); } // wheels: screen coordinates, signed steps
        else if (msg is 0x020B or 0x020C or 0x020D) data = (uint)(((long)w >> 16) & 0xffff);                             // which side button
        if (!_tracking)
        {
            var t = new TrackMouse { Size = (uint)sizeof(TrackMouse), Flags = 2 /*TME_LEAVE*/, Hwnd = _hwnd };
            _tracking = TrackMouseEvent(ref t) != 0;
        }
        if (msg is 0x0201 or 0x0203 or 0x0204 or 0x0207) { SetFocus(_hwnd); SetCapture(_hwnd); _pressed = msg is 0x0201 or 0x0203; } // a drag that leaves the toolbar is still the toolbar's
        else if (msg is 0x0202 or 0x0205 or 0x0208) { _pressed = false; ReleaseCapture(); }
        _bar!.SendMouseInput((CoreWebView2MouseEventKind)msg, (CoreWebView2MouseEventVirtualKeys)((long)w & 0xffff), data, at);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass { public uint Size, Style; public IntPtr Proc; public int ClassExtra, WindowExtra; public IntPtr Instance, Icon, Cursor, Background, Menu, Name, SmallIcon; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouse { public uint Size, Flags; public IntPtr Hwnd; public uint Hover; }

    private const string User = "user32.dll";
    [LibraryImport("kernel32.dll")] private static partial IntPtr GetModuleHandleW(IntPtr name);
    [LibraryImport("dcomp.dll")] private static partial int DCompositionCreateDevice2(IntPtr rendering, in Guid iid, out IntPtr device);
    [LibraryImport(User)] private static partial ushort RegisterClassExW(ref WindowClass c);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [LibraryImport(User)] private static partial int DestroyWindow(IntPtr h);
    [LibraryImport(User)] private static partial IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [LibraryImport(User)] private static partial int ShowWindow(IntPtr h, int how);
    [LibraryImport(User)] private static partial int SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [LibraryImport(User)] private static partial uint GetDpiForWindow(IntPtr h);
    [LibraryImport(User)] private static partial IntPtr SetFocus(IntPtr h);
    [LibraryImport(User)] private static partial IntPtr SetCapture(IntPtr h);
    [LibraryImport(User)] private static partial int ReleaseCapture();
    [LibraryImport(User)] private static partial IntPtr SetCursor(IntPtr cursor);
    [LibraryImport(User)] private static unsafe partial int ScreenToClient(IntPtr h, Point* p);
    [LibraryImport(User)] private static partial int TrackMouseEvent(ref TrackMouse t);
}
