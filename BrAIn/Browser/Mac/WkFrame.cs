using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// The floating page (macOS split mode). Page views sit in the window as a rounded card, <see cref="Inset"/> from the
/// window's sides and bottom, on the toolbar's colour; the side panel is a second card beside it.
///
/// The rounding is the web view's own layer (cornerRadius + masksToBounds), so every page view, including the one a tab
/// switch paints under, is a card without extra views to keep in order. WebKit takes the view into its own window for
/// element fullscreen: a key-value observer on fullscreenState squares it while it is there, so a fullscreen video is
/// never clipped at the screen corners.
/// </summary>
internal static partial class WkFrame
{
    internal const double Inset = 8;
    internal const double Radius = 12;

    /// <summary>Window colour around the cards: the toolbar's #161412.</summary>
    internal static readonly (double R, double G, double B) Chrome = (0x16 / 255.0, 0x14 / 255.0, 0x12 / 255.0);

    /// <summary>The page card inside the content view's <paramref name="b"/>ounds: under the strip, left of the side panel.</summary>
    internal static MacWindow.CGRect PageRect(MacWindow.CGRect b, double sideW) => new()
    {
        X = Inset, Y = Inset,
        W = Math.Max(1, b.W - sideW - 2 * Inset),
        H = Math.Max(1, b.H - WkBar.BarHeight - Inset),
    };

    /// <summary>The side panel card: the right <paramref name="sideW"/> of the window, keeping the same margin.</summary>
    internal static MacWindow.CGRect SideRect(MacWindow.CGRect b, double sideW) => new()
    {
        X = b.W - sideW, Y = Inset,
        W = Math.Max(0, sideW - Inset),
        H = Math.Max(1, b.H - WkBar.BarHeight - Inset),
    };

    /// <summary>Rounds a view's corners (0 squares them again). Main thread.</summary>
    internal static void Round(IntPtr view, double radius = Radius)
    {
        if (view == IntPtr.Zero) return;
        try
        {
            ObjC.SendNInt(view, ObjC.Sel("setWantsLayer:"), 1);
            var layer = ObjC.Send(view, ObjC.Sel("layer"));
            if (layer == IntPtr.Zero) return;
            ObjC.SendDoubleArg(layer, ObjC.Sel("setCornerRadius:"), radius);
            ObjC.SendNInt(layer, ObjC.Sel("setMasksToBounds:"), radius > 0 ? 1 : 0);
            var curve = ObjC.Sel("setCornerCurve:"); // macOS 10.15+: the squircle macOS uses for its own windows
            if (ObjC.SendBool(layer, ObjC.Sel("respondsToSelector:"), curve) != 0)
                ObjC.Send(layer, curve, ObjC.NsString("continuous"));
        }
        catch { }
    }

    // ------------------------------------------------------------------ element fullscreen

    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(LibObjC)]
    private static partial IntPtr objc_allocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);
    [LibraryImport(LibObjC)]
    private static partial void objc_registerClassPair(IntPtr cls);
    [LibraryImport(LibObjC, EntryPoint = "class_addMethod")]
    private static partial byte ClassAddMethod(IntPtr cls, IntPtr sel, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObserveImp(IntPtr self, IntPtr sel, IntPtr keyPath, IntPtr obj, IntPtr change, IntPtr ctx);
    private static readonly ObserveImp _observe = OnObserve;
    private static IntPtr _observer;
    private static readonly HashSet<IntPtr> _watched = new();
    private const string FsKey = "fullscreenState";

    private static IntPtr Observer()
    {
        if (_observer != IntPtr.Zero) return _observer;
        var cls = objc_allocateClassPair(ObjC.GetClass("NSObject"), "BrAInFrameObserver", 0);
        if (cls == IntPtr.Zero) return IntPtr.Zero;
        ClassAddMethod(cls, ObjC.Sel("observeValueForKeyPath:ofObject:change:context:"),
            Marshal.GetFunctionPointerForDelegate(_observe), "v@:@@@^v");
        objc_registerClassPair(cls);
        _observer = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init")); // lives as long as the app
        return _observer;
    }

    /// <summary>Makes a tab's page view a card and keeps it square while it is in element fullscreen. Main thread.</summary>
    internal static void Attach(IntPtr view)
    {
        Round(view);
        try
        {
            // fullscreenState is key-value observable where it exists (macOS 13+); older systems keep the rounding
            if (view == IntPtr.Zero || _watched.Contains(view)) return;
            if (ObjC.SendBool(view, ObjC.Sel("respondsToSelector:"), ObjC.Sel(FsKey)) == 0) return;
            var obs = Observer();
            if (obs == IntPtr.Zero) return;
            ObjC.Send(view, ObjC.Sel("addObserver:forKeyPath:options:context:"), obs, ObjC.NsString(FsKey), (IntPtr)1 /* New */, IntPtr.Zero);
            _watched.Add(view);
        }
        catch { }
    }

    /// <summary>Stops observing a page view before it is released. Main thread.</summary>
    internal static void Detach(IntPtr view)
    {
        try
        {
            if (!_watched.Remove(view)) return;
            ObjC.Send(view, ObjC.Sel("removeObserver:forKeyPath:"), _observer, ObjC.NsString(FsKey));
        }
        catch { }
    }

    private static void OnObserve(IntPtr self, IntPtr sel, IntPtr keyPath, IntPtr obj, IntPtr change, IntPtr ctx)
    {
        try
        {
            if (obj == IntPtr.Zero || !_watched.Contains(obj)) return;
            // 0 = in the window: a card again; entering / fullscreen / leaving: square, it fills the screen
            Round(obj, WkTabs.FullscreenState(obj) == 0 ? Radius : 0);
        }
        catch { }
    }
}
