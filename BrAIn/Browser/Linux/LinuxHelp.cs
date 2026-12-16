using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BrAIn.Browser.Help;

namespace BrAIn.Browser.Linux;

/// <summary>
/// "Get help" on Linux, the same as <c>Mac/WkHelp.cs</c>: the picture of a page for the helper, and on the person's own screen the
/// helper's pointer, its rings and the thin frame that says "this page is being seen". Those are painted after the page's own drawing
/// (like the AI's cursor, <see cref="LinuxAgentCursor"/>), so the page can't see or imitate them and they are not in the picture.
/// </summary>
internal static partial class LinuxHelp
{
    private const string LibGtk = "libgtk-3.so.0", LibGdk = "libgdk-3.so.0", LibCairo = "libcairo.so.2", LibPix = "libgdk_pixbuf-2.0.so.0", LibObj = "libgobject-2.0.so.0";
    private const string Mark = "brain-help";
    private const double R = 0x35 / 255.0, G = 0xD0 / 255.0, B = 0xBA / 255.0, RingRadius = 32;

    // ---------------------------------------------------------------- the picture

    /// <summary>Main thread. Starts a picture of what the view shows now; the rest happens off this thread.</summary>
    public static async Task<HelpPicture?> Picture(IntPtr view)
    {
        var shot = LinuxShot.BeginSnapshot(view);
        IntPtr image;
        try { image = await shot.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _ = shot.ContinueWith(t => { if (t.IsCompletedSuccessfully) LinuxShot.ReleaseImage(t.Result); });
            return null;
        }
        if (image == IntPtr.Zero) return null;
        try { return Scaled(image); }
        finally { LinuxShot.ReleaseImage(image); }
    }

    private static HelpPicture? Scaled(IntPtr image)
    {
        int iw = LinuxShot.ImageWidth(image), ih = LinuxShot.ImageHeight(image);
        if (iw < 2 || ih < 2) return null;
        var (w, h) = HelpPicture.Fit(iw, ih);
        var to = Cairo.cairo_image_surface_create(Cairo.FormatArgb32, w, h);
        try
        {
            if (Cairo.cairo_surface_status(to) != 0) return null;
            var cr = Cairo.cairo_create(to);
            Cairo.cairo_set_source_rgb(cr, 1, 1, 1);
            Cairo.cairo_paint(cr);
            Cairo.cairo_surface_get_device_scale(image, out var dx, out var dy);
            cairo_scale(cr, w / (iw / Math.Max(dx, 0.1)), h / (ih / Math.Max(dy, 0.1)));
            Cairo.cairo_set_source_surface(cr, image, 0, 0);
            Cairo.cairo_paint(cr);
            Cairo.cairo_destroy(cr);
            Cairo.cairo_surface_flush(to);
            var stride = cairo_image_surface_get_stride(to);
            var data = cairo_image_surface_get_data(to);
            if (data == IntPtr.Zero) return null;
            var px = new byte[w * h * 4];
            for (var y = 0; y < h; y++) Marshal.Copy(data + y * stride, px, y * w * 4, w * 4);
            return new(px, w, h);
        }
        finally { Cairo.cairo_surface_destroy(to); }
    }

    public static unsafe byte[]? Jpeg(HelpPicture p, HelpPicture.Box r, double quality)
    {
        var rgb = new byte[r.W * r.H * 3];
        for (int y = 0, o = 0; y < r.H; y++)
            for (int x = 0, i = ((r.Y + y) * p.W + r.X) * 4; x < r.W; x++, i += 4, o += 3)
                (rgb[o], rgb[o + 1], rgb[o + 2]) = (p.Px[i + 2], p.Px[i + 1], p.Px[i]);
        fixed (byte* d = rgb)
        {
            var pb = gdk_pixbuf_new_from_data(d, 0, 0, 8, r.W, r.H, r.W * 3, IntPtr.Zero, IntPtr.Zero);
            if (pb == IntPtr.Zero) return null;
            try { return Pixbuf.ToJpeg(pb, (int)(quality * 100)); }
            finally { GLib.g_object_unref(pb); }
        }
    }

    // ---------------------------------------------------------------- the helper's pointer (GTK main thread)

    private static IntPtr _view, _image;
    private static (double X, double Y) _tip, _from, _to, _ringAt;
    private static bool _seen, _shown, _ticking;
    private static (double X, double Y, double W, double H) _box;
    private static readonly Stopwatch _move = new(), _ring = new(), _outline = new();

    private static unsafe void Use(IntPtr view)
    {
        if (view == _view) return;
        Off();
        _view = GLib.g_object_ref(view);
        if (g_object_get_data(view, Mark) != IntPtr.Zero) return;
        g_object_set_data(view, Mark, 1);
        GLib.g_signal_connect_data(view, "draw", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDraw,
            IntPtr.Zero, IntPtr.Zero, 1 /* G_CONNECT_AFTER */);
    }

    public static void Frame(IntPtr view, bool seen)
    {
        Use(view);
        _seen = seen;
        if (!seen) _shown = false;
        gtk_widget_queue_draw(_view);
    }

    public static unsafe void Look(IntPtr view, byte[] png, int w, int h, double tipX, double tipY)
    {
        Use(view);
        var loader = Pixbuf.gdk_pixbuf_loader_new();
        fixed (byte* p = png) Pixbuf.gdk_pixbuf_loader_write(loader, p, (nuint)png.Length, out _);
        Pixbuf.gdk_pixbuf_loader_close(loader, out _);
        var image = Pixbuf.gdk_pixbuf_loader_get_pixbuf(loader);
        if (image != IntPtr.Zero)
        {
            if (_image != IntPtr.Zero) GLib.g_object_unref(_image);
            _image = GLib.g_object_ref(image);
            _tip = (tipX, tipY);
        }
        GLib.g_object_unref(loader);
    }

    public static void Point(IntPtr view, double x, double y, bool ring)
    {
        Use(view);
        if (x < 0) { _shown = false; gtk_widget_queue_draw(_view); return; }
        _from = _shown ? Now() : (x, y);
        _to = (x, y);
        _shown = true;
        _move.Restart();
        if (ring) { _ringAt = (x, y); _ring.Restart(); }
        Tick();
    }

    public static void Outline(IntPtr view, double x, double y, double w, double h)
    {
        Use(view);
        _box = (x - 4, y - 4, w + 8, h + 8);
        _outline.Restart();
        Tick();
    }

    public static void Off()
    {
        if (_view == IntPtr.Zero) return;
        _seen = _shown = _ticking = false;
        _move.Reset(); _ring.Reset(); _outline.Reset();
        gtk_widget_queue_draw(_view);
        GLib.g_object_unref(_view);
        _view = IntPtr.Zero;
    }

    public static void Gone(IntPtr view) { if (view == _view) Off(); }

    private static (double X, double Y) Now()
    {
        var k = _move.IsRunning ? Math.Min(1, _move.Elapsed.TotalSeconds / 0.12) : 1;
        return (_from.X + (_to.X - _from.X) * k, _from.Y + (_to.Y - _from.Y) * k);
    }

    private static unsafe void Tick()
    {
        gtk_widget_queue_draw(_view);
        if (_ticking) return;
        _ticking = true;
        gtk_widget_add_tick_callback(_view, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnTick, IntPtr.Zero, IntPtr.Zero);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnTick(IntPtr widget, IntPtr clock, IntPtr data)
    {
        if (widget != _view) return 0;
        gtk_widget_queue_draw(widget);
        if (_move.Elapsed.TotalSeconds > 0.15) _move.Stop();
        if (_ring.Elapsed.TotalSeconds > 2.1) _ring.Reset();
        if (_outline.Elapsed.TotalSeconds > 6) _outline.Reset();
        if (_move.IsRunning || _ring.IsRunning || _outline.IsRunning) return 1;
        _ticking = false;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnDraw(IntPtr widget, IntPtr cr, IntPtr data)
    {
        try
        {
            if (widget != _view || !_seen) return 0;
            cairo_save(cr);
            cairo_set_operator(cr, 2 /* CAIRO_OPERATOR_OVER */);
            double w = gtk_widget_get_allocated_width(widget), h = gtk_widget_get_allocated_height(widget);
            Rounded(cr, 1.25, 1.25, w - 2.5, h - 2.5, 11);
            Stroke(cr, 1, 2.5);
            if (_outline.IsRunning)
            {
                var t = _outline.Elapsed.TotalSeconds / 6;
                Rounded(cr, _box.X, _box.Y, _box.W, _box.H, 8);
                Stroke(cr, t < 0.5 ? 0.675 + 0.325 * Math.Cos(t * 2 * Math.PI * 4) : t < 0.9 ? 1 : Math.Max(0, (1 - t) / 0.1), 3);
            }
            if (_ring.IsRunning)
            {
                var k = _ring.Elapsed.TotalSeconds % 0.7 / 0.7;
                cairo_new_sub_path(cr);
                cairo_arc(cr, _ringAt.X, _ringAt.Y, RingRadius * (0.2 + 0.8 * k), 0, Math.PI * 2);
                Stroke(cr, 1 - k, 3);
            }
            if (_shown && _image != IntPtr.Zero)
            {
                var (x, y) = Now();
                cairo_translate(cr, x - _tip.X, y - _tip.Y);
                cairo_scale(cr, 1 / 3.0, 1 / 3.0);
                gdk_cairo_set_source_pixbuf(cr, _image, 0, 0);
                Cairo.cairo_paint(cr);
            }
            cairo_restore(cr);
        }
        catch { /* decoration only */ }
        return 0;
    }

    private static void Stroke(IntPtr cr, double alpha, double width)
    {
        cairo_set_source_rgba(cr, R, G, B, alpha);
        cairo_set_line_width(cr, width);
        cairo_stroke(cr);
    }

    private static void Rounded(IntPtr cr, double x, double y, double w, double h, double r)
    {
        r = Math.Max(0, Math.Min(r, Math.Min(w, h) / 2));
        cairo_new_sub_path(cr);
        cairo_arc(cr, x + w - r, y + r, r, -Math.PI / 2, 0);
        cairo_arc(cr, x + w - r, y + h - r, r, 0, Math.PI / 2);
        cairo_arc(cr, x + r, y + h - r, r, Math.PI / 2, Math.PI);
        cairo_arc(cr, x + r, y + r, r, Math.PI, Math.PI * 1.5);
        cairo_close_path(cr);
    }

    [LibraryImport(LibPix)] private static unsafe partial IntPtr gdk_pixbuf_new_from_data(byte* data, int colorspace, int alpha, int bits, int w, int h, int stride, IntPtr destroy, IntPtr user);
    [LibraryImport(LibCairo)] private static partial IntPtr cairo_image_surface_get_data(IntPtr s);
    [LibraryImport(LibCairo)] private static partial int cairo_image_surface_get_stride(IntPtr s);
    [LibraryImport(LibObj, StringMarshalling = StringMarshalling.Utf8)] private static partial IntPtr g_object_get_data(IntPtr obj, string key);
    [LibraryImport(LibObj, StringMarshalling = StringMarshalling.Utf8)] private static partial void g_object_set_data(IntPtr obj, string key, nint data);
    [LibraryImport(LibGtk)] private static partial void gtk_widget_queue_draw(IntPtr widget);
    [LibraryImport(LibGtk)] private static partial int gtk_widget_get_allocated_width(IntPtr widget);
    [LibraryImport(LibGtk)] private static partial int gtk_widget_get_allocated_height(IntPtr widget);
    [LibraryImport(LibGtk)] private static partial uint gtk_widget_add_tick_callback(IntPtr widget, IntPtr callback, IntPtr data, IntPtr notify);
    [LibraryImport(LibGdk)] private static partial void gdk_cairo_set_source_pixbuf(IntPtr cr, IntPtr pixbuf, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_save(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_restore(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_set_operator(IntPtr cr, int op);
    [LibraryImport(LibCairo)] private static partial void cairo_translate(IntPtr cr, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_scale(IntPtr cr, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_arc(IntPtr cr, double x, double y, double r, double from, double to);
    [LibraryImport(LibCairo)] private static partial void cairo_new_sub_path(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_close_path(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_stroke(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_set_line_width(IntPtr cr, double width);
    [LibraryImport(LibCairo)] private static partial void cairo_set_source_rgba(IntPtr cr, double r, double g, double b, double a);
}
