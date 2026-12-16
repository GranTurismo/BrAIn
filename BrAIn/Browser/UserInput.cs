using System.Runtime.InteropServices;

namespace BrAIn.Browser;

/// <summary>
/// Was there real keyboard or mouse input just now — a person's, not a page script's and not an AI agent's?
///
/// A few commands are a person's alone (MessageTrust.NeedsPerson): reading the clipboard into a page, approving what an agent drafted.
/// A page's script can make BrAIn's in-page scripts send any command, and an agent's clicks are real enough for the page (WebKit
/// counts them as user gestures), so neither can be told apart by the message itself. What they can't produce is input from the
/// hardware: on macOS the HID system's own record of the last key or button press (agent clicks are NSEvents handed straight to the
/// window, never HID events); on Linux the events GDK reads from the display server (agent clicks are handed to gtk_main_do_event and
/// never pass the GDK event handler installed here; input typed through `brain view` arrives over XTEST, which is a person at a terminal).
/// On Windows "raw input", which the keyboard and mouse drivers deliver past every window (agent clicks are handed to the page over the
/// DevTools protocol and never become input). Without a toolbar view of its own (see MessageTrust) it always answers yes there.
/// </summary>
internal static unsafe partial class UserInput
{
    /// <summary>How long after a key or button press a command still counts as the person's.</summary>
    private const double WindowSeconds = 2.0;

    /// <summary>Seconds since the person last pressed a key or button (in BrAIn); very large when that is long ago or unknown.</summary>
    public static double SecondsSince()
    {
#if BRAIN_TEST
        if (Environment.GetEnvironmentVariable("BRAIN_TEST_PERSON") is { Length: > 0 } present) return System.IO.File.Exists(present) ? 0 : 1e9;
#endif
        try
        {
            if (OperatingSystem.IsMacOS()) return MacSince();
            if (OperatingSystem.IsLinux() && _linuxHooked) return (Environment.TickCount64 - Interlocked.Read(ref _linuxLast)) / 1000.0;
            if (_winHooked) return (Environment.TickCount64 - Interlocked.Read(ref _winLast)) / 1000.0;
        }
        catch { }
        return 1e9;
    }

    public static bool Recent()
    {
#if BRAIN_TEST // only in a build made for the macOS tests (-p:DefineConstants=BRAIN_TEST), never in a release: they can't press real keys
        if (Environment.GetEnvironmentVariable("BRAIN_TEST_PERSON") is { Length: > 0 } present) return System.IO.File.Exists(present);
#endif
        try
        {
            if (OperatingSystem.IsMacOS()) return MacRecent();
            if (OperatingSystem.IsLinux()) return !_linuxHooked || Environment.TickCount64 - Interlocked.Read(ref _linuxLast) < WindowSeconds * 1000;
            if (_winHooked) return Environment.TickCount64 - Interlocked.Read(ref _winLast) < WindowSeconds * 1000;
        }
        catch { }
        return true;
    }

    // ---------------- macOS ----------------

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(CoreGraphics)]
    private static partial double CGEventSourceSecondsSinceLastEventType(int stateId, uint eventType);

    private const int HidSystemState = 1;
    // kCGEventLeftMouseDown, kCGEventRightMouseDown, kCGEventKeyDown, kCGEventOtherMouseDown
    private static readonly uint[] PressTypes = { 1, 3, 10, 25 };

    private static double MacSince()
    {
        // only while BrAIn is the app the person is using: a key press in another app is not a click in BrAIn
        var app = Mac.ObjC.Send(Mac.ObjC.GetClass("NSApplication"), Mac.ObjC.Sel("sharedApplication"));
        if (app == IntPtr.Zero || Mac.ObjC.SendBoolRet(app, Mac.ObjC.Sel("isActive")) == 0) return 1e9;
        var since = 1e9;
        foreach (var t in PressTypes) since = Math.Min(since, CGEventSourceSecondsSinceLastEventType(HidSystemState, t));
        return since;
    }

    private static bool MacRecent() => MacSince() <= WindowSeconds;

    // ---------------- Linux ----------------

    private static long _linuxLast;
    private static bool _linuxHooked;

    [LibraryImport("libgdk-3.so.0")]
    private static partial void gdk_event_handler_set(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> func, IntPtr data, IntPtr notify);

    [LibraryImport("libgtk-3.so.0")]
    private static partial void gtk_main_do_event(IntPtr ev);

    // GdkEventType: GDK_BUTTON_PRESS 4, GDK_2BUTTON_PRESS 5, GDK_3BUTTON_PRESS 6, GDK_KEY_PRESS 8, GDK_TOUCH_BEGIN 37
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnGdkEvent(IntPtr ev, IntPtr data)
    {
        try
        {
            var type = ev == IntPtr.Zero ? -1 : Marshal.ReadInt32(ev);
            if (type is 4 or 5 or 6 or 8 or 37) Interlocked.Exchange(ref _linuxLast, Environment.TickCount64);
        }
        catch { }
        gtk_main_do_event(ev); // what GTK's own handler does: every event still reaches its widget
    }

    /// <summary>Linux: start watching the display server's input (GTK main thread, after GTK is up). Idempotent.</summary>
    public static void InstallLinux()
    {
        if (!OperatingSystem.IsLinux() || _linuxHooked) return;
        try
        {
            gdk_event_handler_set(&OnGdkEvent, IntPtr.Zero, IntPtr.Zero);
            _linuxHooked = true;
        }
        catch (Exception ex) { Console.Error.WriteLine("[BrAIn] input watch unavailable: " + ex.Message); }
    }

    // ---------------- Windows ----------------

    private static long _winLast;
    private static bool _winHooked;
    private static IntPtr _winMain, _winNext;

    [StructLayout(LayoutKind.Sequential)] private struct RawDevice { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)] private struct RawHeader { public uint Type, Size; public IntPtr Device, Param; }

    [LibraryImport("user32.dll", SetLastError = true)] private static partial int RegisterRawInputDevices(RawDevice* devices, uint count, uint size);
    [LibraryImport("user32.dll")] private static partial uint GetRawInputData(IntPtr raw, uint command, void* data, uint* size, uint headerSize);
    [LibraryImport("user32.dll")] private static partial IntPtr GetForegroundWindow();
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static partial IntPtr SetWindowLongPtr(IntPtr h, int index, IntPtr value);
    [LibraryImport("user32.dll")] private static partial IntPtr CallWindowProcW(IntPtr proc, IntPtr h, uint msg, IntPtr w, IntPtr l);

    /// <summary>Windows: BrAIn's window is the one in front.</summary>
    internal static bool InFront => _winMain == IntPtr.Zero || GetForegroundWindow() == _winMain;

    /// <summary>Windows, UI thread: start noticing presses while BrAIn is the window in front. Only that there was one is kept, never which key.</summary>
    public static void InstallWindows(IntPtr main)
    {
        if (!OperatingSystem.IsWindows() || _winHooked || main == IntPtr.Zero) return;
        _winMain = main;
        _winNext = SetWindowLongPtr(main, -4 /*GWLP_WNDPROC*/, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&OnWinMessage);
        if (_winNext == IntPtr.Zero) return;
        // the pages are windows of WebView2's own processes: without INPUTSINK the presses in them are not reported here
        var d = stackalloc RawDevice[2];
        d[0] = new RawDevice { Page = 1, Usage = 2 /*mouse*/, Flags = 0x100 /*RIDEV_INPUTSINK*/, Target = main };
        d[1] = new RawDevice { Page = 1, Usage = 6 /*keyboard*/, Flags = 0x100, Target = main };
        _winHooked = RegisterRawInputDevices(d, 2, (uint)sizeof(RawDevice)) != 0;
        if (!_winHooked) Console.Error.WriteLine("[BrAIn] input watch unavailable: " + Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly]
    private static IntPtr OnWinMessage(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (msg == 0x00FF /*WM_INPUT*/ && GetForegroundWindow() == _winMain && IsPress(l)) Interlocked.Exchange(ref _winLast, Environment.TickCount64);
            // Alt on its own asks for the window's menu. This window has none, and Windows then waits for a choice: until Esc or a click the
            // pages (and every agent tool) stood still.
            if (msg == 0x0112 /*WM_SYSCOMMAND*/ && ((long)w & 0xFFF0) == 0xF100 /*SC_KEYMENU*/ && l == IntPtr.Zero) return IntPtr.Zero;
        }
        catch { }
        return CallWindowProcW(_winNext, h, msg, w, l);
    }

    private static bool IsPress(IntPtr raw)
    {
        var buf = stackalloc byte[128];
        uint size = 128;
        var head = (uint)sizeof(RawHeader);
        if (GetRawInputData(raw, 0x10000003 /*RID_INPUT*/, buf, &size, head) is 0 or uint.MaxValue) return false;
        var data = buf + head;
        return ((RawHeader*)buf)->Type switch
        {
            0 => (*(ushort*)(data + 4) & 0x0155) != 0,  // mouse: left, right, middle or a side button went down (RI_MOUSE_*_DOWN)
            1 => (*(ushort*)(data + 2) & 1) == 0,       // keyboard: not a release (RI_KEY_BREAK)
            _ => false,
        };
    }
}
