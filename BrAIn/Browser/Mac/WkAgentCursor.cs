using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// The agent's cursor on macOS: a see-through view on top of the page's web view that takes no events (hitTest returns
/// nil, so both the person's clicks and the agent's go to the page). It holds three layers: the outline of a field being
/// typed into, the ring of a click, and the pointer. Core Animation runs all of it; model values stay "invisible", so
/// when an animation ends nothing is left to draw and nothing keeps running. Main thread only.
/// </summary>
internal static unsafe partial class WkAgentCursor
{
    // the picture: 76×68 points (stored at 3×) with the pointer's tip at (16.6, 14.4)
    private const double W = 76, H = 68, TipX = 16.6, TipY = 14.4, RingSize = 40;
    private const string ObjCLib = "/usr/lib/libobjc.dylib";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    private static IntPtr _class, _helpClass, _image;

    public static bool CanShow(IntPtr view)
    {
        if (MacView.Headless) return false;
        var win = ObjC.Send(view, ObjC.Sel("window"));
        if (win == IntPtr.Zero || (ObjC.SendNInt(view, ObjC.Sel("isHiddenOrHasHiddenAncestor")) & 0xFF) != 0) return false;
#if BRAIN_TEST // the test window is behind whatever the person at this Mac is doing
        if (Environment.GetEnvironmentVariable("BRAIN_TEST_BAR") is not null) return true;
#endif
        // NSWindowOcclusionStateVisible: not minimised, not wholly behind other windows, not on another Space
        return (ObjC.SendNInt(win, ObjC.Sel("occlusionState")) & (1 << 1)) != 0;
    }

    public static void Hide(IntPtr view)
    {
        var overlay = Find(view);
        if (overlay == IntPtr.Zero) return;
        foreach (var layer in Layers(overlay)) ObjC.Send(layer, ObjC.Sel("removeAllAnimations"));
        ObjC.Send(ObjC.GetClass("CATransaction"), ObjC.Sel("flush"));
    }

    public static int Show(IntPtr view, double x, double y, CursorAct act, (double X, double Y, double W, double H)? box)
    {
        var overlay = Find(view);
        if (overlay == IntPtr.Zero) overlay = Create(view);
        // back on top, if WebKit has added something above it since
        else if (ObjC.Send(ObjC.Send(view, ObjC.Sel("subviews")), ObjC.Sel("lastObject")) != overlay)
            ObjC.Send(view, ObjC.Sel("addSubview:"), overlay);
        var layers = Layers(overlay);
        if (layers is not [var field, var ring, var pointer]) return 0;

        // where the pointer is right now (mid-way counts) and how visible: the next move starts from there
        var shown = ObjC.Send(pointer, ObjC.Sel("presentationLayer"));
        if (shown == IntPtr.Zero) shown = pointer;
        var from = ObjC.SendPoint(shown, ObjC.Sel("position"));
        var alpha = SendFloat(shown, ObjC.Sel("opacity"));
        if (from.X == 0 && from.Y == 0) from = new MacWindow.CGPoint(x + 70, y + 54);
        var to = new MacWindow.CGPoint(x, y);

        var workspace = ObjC.Send(ObjC.GetClass("NSWorkspace"), ObjC.Sel("sharedWorkspace"));
        var still = (ObjC.SendNInt(workspace, ObjC.Sel("accessibilityDisplayShouldReduceMotion")) & 0xFF) != 0;
        var glide = still ? 0 : CursorTiming.Glide(Math.Sqrt((x - from.X) * (x - from.X) + (y - from.Y) * (y - from.Y)));
        var total = glide + CursorTiming.Hold + CursorTiming.Fade;
        var now = CACurrentMediaTime();

        var transaction = ObjC.GetClass("CATransaction");
        ObjC.Send(transaction, ObjC.Sel("begin"));
        ObjC.SendNInt(transaction, ObjC.Sel("setDisableActions:"), 1);
        foreach (var layer in layers) ObjC.Send(layer, ObjC.Sel("removeAllAnimations"));
        ObjC.SendPointArg(pointer, ObjC.Sel("setPosition:"), to);

        if (glide > 0) Add(pointer, Travel(from, to, glide));
        Add(pointer, Frames("opacity", [alpha, 1, 1, 0],
            [0, Math.Clamp(glide, 0.06, 0.15) / total, (total - CursorTiming.Fade) / total, 1], total, 0));

        if (act is CursorAct.Click or CursorAct.DoubleClick)
        {
            var twice = act == CursorAct.DoubleClick;
            var length = twice ? 0.28 : 0.45;
            ObjC.SendPointArg(ring, ObjC.Sel("setPosition:"), to);
            var grow = Frames("transform.scale", [0.25, 1], [0, 1], length, now + glide, "easeOut");
            var vanish = Frames("opacity", [0.95, 0], [0, 1], length, now + glide, "easeIn");
            if (twice) { SendFloatArg(grow, ObjC.Sel("setRepeatCount:"), 2); SendFloatArg(vanish, ObjC.Sel("setRepeatCount:"), 2); }
            Add(ring, grow);
            Add(ring, vanish);
            Add(pointer, Frames("transform.scale", [1, 0.8, 1], [0, 0.4, 1], 0.24, now + glide));
        }
        else if (act == CursorAct.Type && box is { } b)
        {
            ObjC.SendRectArg(field, ObjC.Sel("setFrame:"), new MacWindow.CGRect { X = b.X - 3, Y = b.Y - 3, W = b.W + 6, H = b.H + 6 });
            Add(field, Frames("opacity", [0, 1, 1, 0], [0, 0.12, 0.7, 1], 1.1, now + glide * 0.7));
        }
        ObjC.Send(transaction, ObjC.Sel("commit"));
        return (int)(glide * 1000) + (act == CursorAct.Move ? 0 : 40);
    }

    // ---------------------------------------------------------------- the view and its layers

    private static IntPtr Find(IntPtr view)
    {
        if (_class == IntPtr.Zero) return IntPtr.Zero;
        var subviews = ObjC.Send(view, ObjC.Sel("subviews"));
        for (nint i = 0, n = ObjC.SendNInt(subviews, ObjC.Sel("count")); i < n; i++)
        {
            var v = ObjC.Send(subviews, ObjC.Sel("objectAtIndex:"), (IntPtr)i);
            if (ObjC.SendBool(v, ObjC.Sel("isKindOfClass:"), _class) != 0) return v;
        }
        return IntPtr.Zero;
    }

    private static IntPtr[] Layers(IntPtr overlay)
    {
        var sublayers = ObjC.Send(ObjC.Send(overlay, ObjC.Sel("layer")), ObjC.Sel("sublayers"));
        var list = new IntPtr[sublayers == IntPtr.Zero ? 0 : ObjC.SendNInt(sublayers, ObjC.Sel("count"))];
        for (var i = 0; i < list.Length; i++) list[i] = ObjC.Send(sublayers, ObjC.Sel("objectAtIndex:"), i);
        return list;
    }

    private static IntPtr Create(IntPtr view)
    {
        if (_class == IntPtr.Zero) _class = NewClass("BrAInAgentCursor");
        var overlay = NewOverlay(view, _class);
        var root = ObjC.Send(overlay, ObjC.Sel("layer"));

        var field = NewLayer(0, 0);
        ObjC.SendDoubleArg(field, ObjC.Sel("setCornerRadius:"), 8);
        ObjC.SendDoubleArg(field, ObjC.Sel("setBorderWidth:"), 2);
        ObjC.Send(field, ObjC.Sel("setBorderColor:"), Orange(1));
        ObjC.Send(field, ObjC.Sel("setBackgroundColor:"), Orange(0.1));
        var ring = NewLayer(RingSize, RingSize);
        ObjC.SendDoubleArg(ring, ObjC.Sel("setCornerRadius:"), RingSize / 2);
        ObjC.SendDoubleArg(ring, ObjC.Sel("setBorderWidth:"), 2.5);
        ObjC.Send(ring, ObjC.Sel("setBorderColor:"), Orange(1));
        var pointer = NewLayer(W, H);
        ObjC.SendPointArg(pointer, ObjC.Sel("setAnchorPoint:"), new MacWindow.CGPoint(TipX / W, TipY / H));
        ObjC.Send(pointer, ObjC.Sel("setContents:"), Image());
        foreach (var layer in new[] { field, ring, pointer }) ObjC.Send(root, ObjC.Sel("addSublayer:"), layer);

        return overlay;
    }

    /// <summary>The see-through view the layers go in, on top of the web view. The helper's pointer (<see cref="WkHelp"/>) has its own.</summary>
    internal static IntPtr NewOverlay(IntPtr view)
    {
        if (_helpClass == IntPtr.Zero) _helpClass = NewClass("BrAInHelpOverlay");
        return NewOverlay(view, _helpClass);
    }

    private static IntPtr NewOverlay(IntPtr view, IntPtr cls)
    {
        var overlay = SendRectInit(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("initWithFrame:"), ObjC.SendRect(view, ObjC.Sel("bounds")));
        // The view hosts its own layer. A layer AppKit makes for a view can be replaced when the view moves, taking the
        // sublayers with it. No geometryFlipped here: the web view above is flipped already, so top-left is inherited.
        var root = ObjC.Send(ObjC.GetClass("CALayer"), ObjC.Sel("layer"));
        ObjC.Send(overlay, ObjC.Sel("setLayer:"), root);
        ObjC.SendNInt(overlay, ObjC.Sel("setWantsLayer:"), 1);
        ObjC.SendNInt(overlay, ObjC.Sel("setAutoresizingMask:"), 2 | 16); // width + height
        ObjC.Send(view, ObjC.Sel("addSubview:"), overlay);
        ObjC.Send(overlay, ObjC.Sel("release")); // the web view owns it, and it goes when the tab's view goes
        return overlay;
    }

    // what WkHelp draws with
    internal static void SetOpacity(IntPtr layer, float alpha) => SendFloatArg(layer, ObjC.Sel("setOpacity:"), alpha);
    internal static IntPtr Colour(double r, double g, double b, double alpha)
        => ObjC.Send(ObjC.SendDouble4(ObjC.GetClass("NSColor"), ObjC.Sel("colorWithSRGBRed:green:blue:alpha:"), r, g, b, alpha), ObjC.Sel("CGColor"));
    internal static void Play(IntPtr layer, string keyPath, double[] values, double[] times, double duration, float repeat)
    {
        var a = Frames(keyPath, values, times, duration, 0);
        SendFloatArg(a, ObjC.Sel("setRepeatCount:"), repeat);
        Add(layer, a);
    }

    private static IntPtr NewLayer(double w, double h)
    {
        var layer = ObjC.Send(ObjC.GetClass("CALayer"), ObjC.Sel("layer"));
        ObjC.SendRectArg(layer, ObjC.Sel("setBounds:"), new MacWindow.CGRect { W = w, H = h });
        SendFloatArg(layer, ObjC.Sel("setOpacity:"), 0);
        return layer;
    }

    private static IntPtr Orange(double alpha) => Colour(1.0, 138 / 255.0, 76 / 255.0, alpha);

    private static IntPtr Image()
    {
        if (_image != IntPtr.Zero) return _image;
        var png = Assets.AgentCursorPng();
        fixed (byte* p = png)
        {
            var data = ObjC.Send(ObjC.GetClass("NSData"), ObjC.Sel("dataWithBytes:length:"), (IntPtr)p, (IntPtr)png.Length);
            var rep = ObjC.Send(ObjC.GetClass("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), data);
            _image = ObjC.Send(rep, ObjC.Sel("CGImage"));
            if (_image != IntPtr.Zero) CFRetain(_image);
        }
        return _image;
    }

    private static IntPtr NewClass(string name)
    {
        var cls = objc_allocateClassPair(ObjC.GetClass("NSView"), name, 0);
        ClassAddMethod(cls, ObjC.Sel("hitTest:"),
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, MacWindow.CGPoint, IntPtr>)&HitTest, "@@:{CGPoint=dd}");
        ClassAddMethod(cls, ObjC.Sel("isFlipped"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, byte>)&IsFlipped, "c@:");
        objc_registerClassPair(cls);
        return cls;
    }

    [UnmanagedCallersOnly]
    private static IntPtr HitTest(IntPtr self, IntPtr sel, MacWindow.CGPoint point) => IntPtr.Zero; // never takes an event

    [UnmanagedCallersOnly]
    private static byte IsFlipped(IntPtr self, IntPtr sel) => 1;

    // ---------------------------------------------------------------- animations

    /// <summary>Under its own key path, never without a key: an unnamed animation added while the same layer's earlier ones
    /// are being removed is not drawn (the pointer vanished whenever a move interrupted the one before).</summary>
    private static void Add(IntPtr layer, IntPtr animation)
        => ObjC.Send(layer, ObjC.Sel("addAnimation:forKey:"), animation, ObjC.Send(animation, ObjC.Sel("keyPath")));

    private static IntPtr Number(double v) => ObjC.SendDoubleArg(ObjC.GetClass("NSNumber"), ObjC.Sel("numberWithDouble:"), v);

    private static IntPtr Numbers(double[] values)
    {
        var array = ObjC.Send(ObjC.GetClass("NSMutableArray"), ObjC.Sel("array"));
        foreach (var v in values) ObjC.Send(array, ObjC.Sel("addObject:"), Number(v));
        return array;
    }

    private static IntPtr Frames(string keyPath, double[] values, double[] times, double duration, double begin, string? timing = null)
    {
        var a = ObjC.Send(ObjC.GetClass("CAKeyframeAnimation"), ObjC.Sel("animationWithKeyPath:"), ObjC.NsString(keyPath));
        ObjC.Send(a, ObjC.Sel("setValues:"), Numbers(values));
        ObjC.Send(a, ObjC.Sel("setKeyTimes:"), Numbers(times));
        ObjC.SendDoubleArg(a, ObjC.Sel("setDuration:"), duration);
        if (begin > 0) ObjC.SendDoubleArg(a, ObjC.Sel("setBeginTime:"), begin);
        if (timing is not null)
            ObjC.Send(a, ObjC.Sel("setTimingFunction:"),
                ObjC.Send(ObjC.GetClass("CAMediaTimingFunction"), ObjC.Sel("functionWithName:"), ObjC.NsString(timing)));
        return a;
    }

    /// <summary>A gently curved way from here to there, quick off the mark and soft on arrival.</summary>
    private static IntPtr Travel(MacWindow.CGPoint from, MacWindow.CGPoint to, double duration)
    {
        var path = CGPathCreateMutable();
        CGPathMoveToPoint(path, IntPtr.Zero, from.X, from.Y);
        CGPathAddQuadCurveToPoint(path, IntPtr.Zero,
            (from.X + to.X) / 2 + (to.Y - from.Y) * 0.12, (from.Y + to.Y) / 2 - (to.X - from.X) * 0.12, to.X, to.Y);
        var a = ObjC.Send(ObjC.GetClass("CAKeyframeAnimation"), ObjC.Sel("animationWithKeyPath:"), ObjC.NsString("position"));
        ObjC.Send(a, ObjC.Sel("setPath:"), path);
        CFRelease(path); // the animation keeps its own reference
        ObjC.SendDoubleArg(a, ObjC.Sel("setDuration:"), duration);
        ObjC.Send(a, ObjC.Sel("setTimingFunction:"), SendFloat4(ObjC.GetClass("CAMediaTimingFunction"),
            ObjC.Sel("functionWithControlPoints::::"), 0.4f, 0f, 0.2f, 1f));
        return a;
    }

    [LibraryImport(ObjCLib)]
    private static partial IntPtr objc_allocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    [LibraryImport(ObjCLib)]
    private static partial void objc_registerClassPair(IntPtr cls);

    [LibraryImport(ObjCLib, EntryPoint = "class_addMethod")]
    private static partial byte ClassAddMethod(IntPtr cls, IntPtr sel, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendRectInit(IntPtr recv, IntPtr sel, MacWindow.CGRect rect);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial float SendFloat(IntPtr recv, IntPtr sel);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void SendFloatArg(IntPtr recv, IntPtr sel, float a);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendFloat4(IntPtr recv, IntPtr sel, float a, float b, float c, float d);

    [LibraryImport("/System/Library/Frameworks/QuartzCore.framework/QuartzCore")]
    private static partial double CACurrentMediaTime();

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGPathCreateMutable();

    [LibraryImport(CoreGraphics)]
    private static partial void CGPathMoveToPoint(IntPtr path, IntPtr transform, double x, double y);

    [LibraryImport(CoreGraphics)]
    private static partial void CGPathAddQuadCurveToPoint(IntPtr path, IntPtr transform, double cpx, double cpy, double x, double y);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial IntPtr CFRetain(IntPtr obj);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(IntPtr obj);
}
