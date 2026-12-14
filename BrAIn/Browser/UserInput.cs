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
/// Windows has no separation between page and host yet (see MessageTrust): there it always answers yes.
/// </summary>
internal static unsafe partial class UserInput
{
    /// <summary>How long after a key or button press a command still counts as the person's.</summary>
    private const double WindowSeconds = 2.0;

    public static bool Recent()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) return MacRecent();
            if (OperatingSystem.IsLinux()) return !_linuxHooked || Environment.TickCount64 - Interlocked.Read(ref _linuxLast) < WindowSeconds * 1000;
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

    private static bool MacRecent()
    {
        var since = double.MaxValue;
        foreach (var t in PressTypes) since = Math.Min(since, CGEventSourceSecondsSinceLastEventType(HidSystemState, t));
        if (since > WindowSeconds) return false;
        // ...and BrAIn is the app the person is using: a key press in another app is not a click in BrAIn.
        var app = Mac.ObjC.Send(Mac.ObjC.GetClass("NSApplication"), Mac.ObjC.Sel("sharedApplication"));
        return app != IntPtr.Zero && Mac.ObjC.SendBoolRet(app, Mac.ObjC.Sel("isActive")) != 0;
    }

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
}
