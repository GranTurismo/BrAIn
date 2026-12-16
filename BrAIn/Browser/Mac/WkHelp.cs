using System.Runtime.InteropServices;
using BrAIn.Browser.Help;

namespace BrAIn.Browser.Mac;

/// <summary>
/// "Get help" on macOS: the picture of a page for the helper, and what the helper's pointer looks like on the person's own screen.
/// The pointer, its rings and the thin frame that says "this page is being seen" are layers over the web view, like the AI's cursor
/// (<see cref="WkAgentCursor"/>): the page can't see, hide or imitate them, and they are not in the picture.
/// </summary>
internal static partial class WkHelp
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const double RingSize = 64;

    // ---------------------------------------------------------------- the picture

    /// <summary>Main thread. Starts a picture of what the view shows now; the rest happens off this thread.</summary>
    public static async Task<HelpPicture?> Picture(IntPtr view)
    {
        var win = ObjC.Send(view, ObjC.Sel("window"));
        var b = ObjC.SendRect(view, ObjC.Sel("bounds"));
        if (win == IntPtr.Zero || b.W < 2 || b.H < 2) return null;
        var scale = Math.Max(1, MacWindow.BackingScale(win));
        var (w, h) = HelpPicture.Fit(b.W * scale, b.H * scale);
        var shot = MacView.Snapshot(view, w / scale, live: true);
        IntPtr image;
        try { image = await shot.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _ = shot.ContinueWith(t => { if (t.IsCompletedSuccessfully && t.Result != IntPtr.Zero) CFRelease(t.Result); });
            return null;
        }
        if (image == IntPtr.Zero) return null;
        return new(MacView.Compose(w, h, [new(image, new MacWindow.CGRect { W = w, H = h })]), w, h);
    }

    public static unsafe byte[]? Jpeg(HelpPicture p, HelpPicture.Box r, double quality)
    {
        fixed (byte* px = p.Cut(r))
        {
            var space = CGColorSpaceCreateDeviceRGB();
            // 0x2006 = no alpha, 32-bit little-endian: blue, green, red, unused
            var ctx = CGBitmapContextCreate((IntPtr)px, (nuint)r.W, (nuint)r.H, 8, (nuint)(r.W * 4), space, 0x2006);
            CFRelease(space);
            if (ctx == IntPtr.Zero) return null;
            var image = CGBitmapContextCreateImage(ctx);
            CFRelease(ctx);
            if (image == IntPtr.Zero) return null;
            var pool = objc_autoreleasePoolPush();
            try
            {
                var data = ObjC.Send(ObjC.GetClass("NSMutableData"), ObjC.Sel("data"));
                var dest = CGImageDestinationCreateWithData(data, ObjC.NsString("public.jpeg"), 1, IntPtr.Zero);
                if (dest == IntPtr.Zero) return null;
                var options = ObjC.Send(ObjC.GetClass("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"),
                    ObjC.SendDoubleArg(ObjC.GetClass("NSNumber"), ObjC.Sel("numberWithDouble:"), quality), ObjC.NsString("kCGImageDestinationLossyCompressionQuality"));
                CGImageDestinationAddImage(dest, image, options);
                var ok = CGImageDestinationFinalize(dest);
                CFRelease(dest);
                if (ok == 0) return null;
                var bytes = new byte[(int)ObjC.SendNInt(data, ObjC.Sel("length"))];
                Marshal.Copy(ObjC.Send(data, ObjC.Sel("bytes")), bytes, 0, bytes.Length);
                return bytes;
            }
            finally { CFRelease(image); objc_autoreleasePoolPop(pool); }
        }
    }

    // ---------------------------------------------------------------- the helper's pointer (main thread)

    private static IntPtr _overlay, _onView;               // one shared page at a time
    private static IntPtr _frame, _box, _ring, _pointer;   // its layers

    private static bool On(IntPtr view)
    {
        if (view == _onView && _overlay != IntPtr.Zero) return true;
        Off();
        _overlay = WkAgentCursor.NewOverlay(view);
        var root = ObjC.Send(_overlay, ObjC.Sel("layer"));
        var bounds = ObjC.SendRect(view, ObjC.Sel("bounds"));
        _frame = Layer(bounds.W, bounds.H, 2.5);
        ObjC.SendRectArg(_frame, ObjC.Sel("setFrame:"), bounds);
        ObjC.SendNInt(_frame, ObjC.Sel("setAutoresizingMask:"), 2 | 16); // width + height
        ObjC.SendDoubleArg(_frame, ObjC.Sel("setCornerRadius:"), WkFrame.Radius);
        _box = Layer(10, 10, 3);
        ObjC.SendDoubleArg(_box, ObjC.Sel("setCornerRadius:"), 9);
        _ring = Layer(RingSize, RingSize, 3);
        ObjC.SendDoubleArg(_ring, ObjC.Sel("setCornerRadius:"), RingSize / 2);
        _pointer = ObjC.Send(ObjC.GetClass("CALayer"), ObjC.Sel("layer"));
        WkAgentCursor.SetOpacity(_pointer, 0);
        foreach (var l in new[] { _frame, _box, _ring, _pointer }) ObjC.Send(root, ObjC.Sel("addSublayer:"), l);
        _onView = view;
        return true;
    }

    private static IntPtr Layer(double w, double h, double border)
    {
        var layer = ObjC.Send(ObjC.GetClass("CALayer"), ObjC.Sel("layer"));
        ObjC.SendRectArg(layer, ObjC.Sel("setBounds:"), new MacWindow.CGRect { W = w, H = h });
        ObjC.SendDoubleArg(layer, ObjC.Sel("setBorderWidth:"), border);
        ObjC.Send(layer, ObjC.Sel("setBorderColor:"), WkAgentCursor.Colour(0x35 / 255.0, 0xD0 / 255.0, 0xBA / 255.0, 1));
        WkAgentCursor.SetOpacity(layer, 0);
        return layer;
    }

    /// <summary>The frame round the page while someone can see it.</summary>
    public static void Frame(IntPtr view, bool seen)
    {
        if (On(view)) WkAgentCursor.SetOpacity(_frame, seen ? 1 : 0);
        if (!seen) WkAgentCursor.SetOpacity(_pointer, 0);
    }

    /// <summary>The picture of the pointer with the helper's name, 3 pixels to a point, its tip at (x, y) points.</summary>
    public static unsafe void Look(IntPtr view, byte[] png, int w, int h, double tipX, double tipY)
    {
        if (!On(view)) return;
        fixed (byte* p = png)
        {
            var data = ObjC.Send(ObjC.GetClass("NSData"), ObjC.Sel("dataWithBytes:length:"), (IntPtr)p, (IntPtr)png.Length);
            var rep = ObjC.Send(ObjC.GetClass("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), data);
            var image = rep == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(rep, ObjC.Sel("CGImage"));
            if (image == IntPtr.Zero) return;
            ObjC.SendRectArg(_pointer, ObjC.Sel("setBounds:"), new MacWindow.CGRect { W = w / 3.0, H = h / 3.0 });
            ObjC.SendPointArg(_pointer, ObjC.Sel("setAnchorPoint:"), new MacWindow.CGPoint(tipX / (w / 3.0), tipY / (h / 3.0)));
            ObjC.Send(_pointer, ObjC.Sel("setContents:"), image); // the layer keeps it
        }
    }

    public static void Point(IntPtr view, double x, double y, bool ring)
    {
        if (!On(view)) return;
        var transaction = ObjC.GetClass("CATransaction");
        ObjC.Send(transaction, ObjC.Sel("begin"));
        ObjC.SendDoubleArg(transaction, ObjC.Sel("setAnimationDuration:"), 0.12);
        if (x < 0) WkAgentCursor.SetOpacity(_pointer, 0);
        else
        {
            WkAgentCursor.SetOpacity(_pointer, 1);
            ObjC.SendPointArg(_pointer, ObjC.Sel("setPosition:"), new MacWindow.CGPoint(x, y));
        }
        ObjC.Send(transaction, ObjC.Sel("commit"));
        if (!ring || x < 0) return;
        ObjC.Send(transaction, ObjC.Sel("begin"));
        ObjC.SendNInt(transaction, ObjC.Sel("setDisableActions:"), 1);
        ObjC.SendPointArg(_ring, ObjC.Sel("setPosition:"), new MacWindow.CGPoint(x, y));
        ObjC.Send(_ring, ObjC.Sel("removeAllAnimations"));
        WkAgentCursor.Play(_ring, "transform.scale", [0.2, 1], [0, 1], 0.7, 3);
        WkAgentCursor.Play(_ring, "opacity", [1, 0], [0, 1], 0.7, 3);
        ObjC.Send(transaction, ObjC.Sel("commit"));
    }

    /// <summary>Outlines what the helper wanted to press and only the person may.</summary>
    public static void Outline(IntPtr view, double x, double y, double w, double h)
    {
        if (!On(view)) return;
        var transaction = ObjC.GetClass("CATransaction");
        ObjC.Send(transaction, ObjC.Sel("begin"));
        ObjC.SendNInt(transaction, ObjC.Sel("setDisableActions:"), 1);
        ObjC.SendRectArg(_box, ObjC.Sel("setFrame:"), new MacWindow.CGRect { X = x - 5, Y = y - 5, W = w + 10, H = h + 10 });
        ObjC.Send(_box, ObjC.Sel("removeAllAnimations"));
        WkAgentCursor.Play(_box, "opacity", [0, 1, 0.35, 1, 0.35, 1, 0], [0, 0.05, 0.2, 0.35, 0.5, 0.9, 1], 6, 1);
        ObjC.Send(transaction, ObjC.Sel("commit"));
    }

    public static void Off()
    {
        if (_overlay != IntPtr.Zero) ObjC.Send(_overlay, ObjC.Sel("removeFromSuperview"));
        _overlay = _onView = _frame = _box = _ring = _pointer = IntPtr.Zero;
    }

    /// <summary>The tab's view is going away, and the overlay with it: forget both.</summary>
    public static void Gone(IntPtr view) { if (view == _onView) Off(); }

    [LibraryImport(CoreGraphics)] private static partial IntPtr CGColorSpaceCreateDeviceRGB();
    [LibraryImport(CoreGraphics)] private static partial IntPtr CGBitmapContextCreate(IntPtr data, nuint w, nuint h, nuint bits, nuint stride, IntPtr space, uint info);
    [LibraryImport(CoreGraphics)] private static partial IntPtr CGBitmapContextCreateImage(IntPtr ctx);
    [LibraryImport(CoreFoundation)] private static partial void CFRelease(IntPtr obj);
    [LibraryImport(ImageIO)] private static partial IntPtr CGImageDestinationCreateWithData(IntPtr data, IntPtr type, nuint count, IntPtr options);
    [LibraryImport(ImageIO)] private static partial void CGImageDestinationAddImage(IntPtr dest, IntPtr image, IntPtr properties);
    [LibraryImport(ImageIO)] private static partial byte CGImageDestinationFinalize(IntPtr dest);
    [LibraryImport("/usr/lib/libobjc.A.dylib")] private static partial IntPtr objc_autoreleasePoolPush();
    [LibraryImport("/usr/lib/libobjc.A.dylib")] private static partial void objc_autoreleasePoolPop(IntPtr pool);
}
