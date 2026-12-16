using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BrAIn.Browser.Linux;

/// <summary>
/// The agent's cursor on Linux, with the same picture, path and timing as <c>Mac/WkAgentCursor.cs</c>. It is painted as
/// the last step of the page view's own drawing (a handler after WebKit's on "draw"), so it takes no events at all and the
/// page under it is repainted with it. A separate overlay widget did neither: it swallowed the person's clicks, and the
/// page went blank wherever only the overlay was redrawn. Frames are drawn only while something moves; between the action
/// and the fade nothing runs. Each frame repaints the whole view: redrawing only the changed rectangle left a WebKit page
/// blank there once it was being composited. GTK main thread only.
/// </summary>
internal static unsafe partial class LinuxAgentCursor
{
    private const double W = 76, H = 68, TipX = 16.6, TipY = 14.4, RingRadius = 20;
    private const string LibGtk = "libgtk-3.so.0", LibGdk = "libgdk-3.so.0", LibCairo = "libcairo.so.2";

    private static IntPtr _view, _image;                        // the page view the cursor is on (referenced while set)
    private static readonly Stopwatch _clock = new();
    private static (double X, double Y) _from, _to;
    private static (double X, double Y, double W, double H)? _box;
    private static CursorAct _act;
    private static double _glide, _fromAlpha;
    private static bool _ticking;
    private static int _run;                                    // which Show a pending timer belongs to

    public static bool CanShow(IntPtr view) => !LinuxPopup.Headless && gtk_widget_get_mapped(view) != 0;

    public static int Show(IntPtr view, double x, double y, CursorAct act, (double X, double Y, double W, double H)? box)
    {
        Use(view);
        var (seenX, seenY, alpha) = Now();
        _from = _clock.IsRunning ? (seenX, seenY) : (x + 70, y + 54);
        _fromAlpha = alpha;
        _to = (x, y);
        _box = box;
        _act = act;
        var still = gtk_enable_animations() == 0;
        _glide = still ? 0 : CursorTiming.Glide(Math.Sqrt(Math.Pow(_to.X - _from.X, 2) + Math.Pow(_to.Y - _from.Y, 2)));
        _run++;
        _clock.Restart();
        Tick();
        return (int)(_glide * 1000) + (act == CursorAct.Move ? 0 : 40);
    }

    public static void Hide()
    {
        if (_view == IntPtr.Zero || !_clock.IsRunning) return;
        _run++;
        _clock.Reset();
        gtk_widget_queue_draw(_view);
    }

    /// <summary>The cursor is on one page at a time. Moving to another takes it off the last one.</summary>
    private static void Use(IntPtr view)
    {
        if (view == _view) return;
        EnsureImage();
        if (_view != IntPtr.Zero)
        {
            gtk_widget_queue_draw(_view);
            GLib.g_object_unref(_view);
        }
        _view = GLib.g_object_ref(view);
        _clock.Reset();
        _run++;
        _ticking = false;
        if (g_object_get_data(view, Mark) != IntPtr.Zero) return;
        g_object_set_data(view, Mark, 1);
        GLib.g_signal_connect_data(view, "draw", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDraw,
            IntPtr.Zero, IntPtr.Zero, 1 /* G_CONNECT_AFTER: on top of what WebKit has painted */);
    }

    // ---------------------------------------------------------------- timeline

    /// <summary>How long after the start something is still moving: the glide and what is drawn on arrival.</summary>
    private static double Busy => _glide + (_act == CursorAct.Type ? 1.1 : CursorTiming.Effect + 0.1);

    private static double Ease(double k) => k < 0.5 ? 4 * k * k * k : 1 - Math.Pow(-2 * k + 2, 3) / 2;

    /// <summary>Where the pointer is at this moment and how visible.</summary>
    private static (double X, double Y, double Alpha) Now()
    {
        if (!_clock.IsRunning) return (_to.X, _to.Y, 0);
        var t = _clock.Elapsed.TotalSeconds;
        var (x, y) = _to;
        if (t < _glide)
        {
            var k = Ease(t / _glide);
            var cx = (_from.X + _to.X) / 2 + (_to.Y - _from.Y) * 0.12;
            var cy = (_from.Y + _to.Y) / 2 - (_to.X - _from.X) * 0.12;
            x = (1 - k) * (1 - k) * _from.X + 2 * (1 - k) * k * cx + k * k * _to.X;
            y = (1 - k) * (1 - k) * _from.Y + 2 * (1 - k) * k * cy + k * k * _to.Y;
        }
        var alpha = Math.Min(1, _fromAlpha + (1 - _fromAlpha) * t / Math.Clamp(_glide, 0.06, 0.15));
        var fading = t - _glide - CursorTiming.Hold;
        if (fading > 0) alpha = Math.Max(0, 1 - fading / CursorTiming.Fade);
        return (x, y, alpha);
    }

    private static void Tick()
    {
        gtk_widget_queue_draw(_view);
        if (_ticking) return;
        _ticking = true;
        gtk_widget_add_tick_callback(_view, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnTick, IntPtr.Zero, IntPtr.Zero);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnTick(IntPtr widget, IntPtr clock, IntPtr data)
    {
        try
        {
            if (widget != _view) return 0; // the cursor moved to another page: that one has its own callback
            gtk_widget_queue_draw(_view);
            var t = _clock.Elapsed.TotalSeconds;
            var fade = _glide + CursorTiming.Hold;
            if (_clock.IsRunning && (t < Busy || t >= fade) && t < fade + CursorTiming.Fade) return 1;
            _ticking = false;
            if (!_clock.IsRunning) return 0;
            if (t >= fade) { _clock.Reset(); gtk_widget_queue_draw(_view); return 0; }
            // sitting still until the fade: no frames at all, just one timer
            var run = _run;
            GLib.Every((uint)Math.Max(1, (fade - t) * 1000), () => { if (run == _run) Tick(); return false; });
        }
        catch { _ticking = false; }
        return 0;
    }

    // ---------------------------------------------------------------- drawing

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnDraw(IntPtr widget, IntPtr cr, IntPtr data)
    {
        try
        {
            if (widget != _view) return 0;
            var (x, y, alpha) = Now();
            if (alpha <= 0) return 0;
            var t = _clock.Elapsed.TotalSeconds - _glide;
            var press = 1.0;
            // blend over the page. The page's own painting leaves the mode at "replace", under which the see-through
            // parts of the picture wiped the page to the window's background.
            cairo_save(cr);
            cairo_set_operator(cr, 2 /* CAIRO_OPERATOR_OVER */);

            if (_act == CursorAct.Type && _box is { } box)
            {
                var k = (_clock.Elapsed.TotalSeconds - _glide * 0.7) / 1.1;
                var a = k <= 0 || k >= 1 ? 0 : k < 0.12 ? k / 0.12 : k > 0.7 ? (1 - k) / 0.3 : 1;
                if (a > 0)
                {
                    RoundedRectangle(cr, box.X - 2, box.Y - 2, box.W + 4, box.H + 4, 7);
                    cairo_set_source_rgba(cr, 1, 138 / 255.0, 76 / 255.0, 0.1 * a);
                    cairo_fill_preserve(cr);
                    cairo_set_source_rgba(cr, 1, 138 / 255.0, 76 / 255.0, a);
                    cairo_set_line_width(cr, 2);
                    cairo_stroke(cr);
                }
            }
            else if (_act is CursorAct.Click or CursorAct.DoubleClick && t >= 0)
            {
                var length = _act == CursorAct.DoubleClick ? 0.28 : 0.45;
                var times = _act == CursorAct.DoubleClick ? 2 : 1;
                if (t < length * times)
                {
                    var k = t % length / length;
                    cairo_new_sub_path(cr);
                    cairo_arc(cr, _to.X, _to.Y, RingRadius * (0.25 + 0.75 * (1 - (1 - k) * (1 - k))), 0, Math.PI * 2);
                    cairo_set_source_rgba(cr, 1, 138 / 255.0, 76 / 255.0, 0.95 * (1 - k * k));
                    cairo_set_line_width(cr, 2.5);
                    cairo_stroke(cr);
                }
                if (t < 0.24) press = 1 - 0.2 * Math.Sin(Math.PI * t / 0.24);
            }

            cairo_save(cr);
            cairo_translate(cr, x, y);
            cairo_scale(cr, press / 3, press / 3); // the picture is stored at 3×
            gdk_cairo_set_source_pixbuf(cr, _image, -TipX * 3, -TipY * 3);
            cairo_paint_with_alpha(cr, alpha);
            cairo_restore(cr);
            cairo_restore(cr);
        }
        catch { /* decoration only */ }
        return 0;
    }

    private static void RoundedRectangle(IntPtr cr, double x, double y, double w, double h, double r)
    {
        r = Math.Min(r, Math.Min(w, h) / 2);
        cairo_new_sub_path(cr);
        cairo_arc(cr, x + w - r, y + r, r, -Math.PI / 2, 0);
        cairo_arc(cr, x + w - r, y + h - r, r, 0, Math.PI / 2);
        cairo_arc(cr, x + r, y + h - r, r, Math.PI / 2, Math.PI);
        cairo_arc(cr, x + r, y + r, r, Math.PI, Math.PI * 1.5);
        cairo_close_path(cr);
    }

    private static void EnsureImage()
    {
        if (_image != IntPtr.Zero) return;
        var png = Assets.AgentCursorPng();
        var loader = Pixbuf.gdk_pixbuf_loader_new();
        fixed (byte* p = png) Pixbuf.gdk_pixbuf_loader_write(loader, p, (nuint)png.Length, out _);
        Pixbuf.gdk_pixbuf_loader_close(loader, out _);
        _image = GLib.g_object_ref(Pixbuf.gdk_pixbuf_loader_get_pixbuf(loader));
        GLib.g_object_unref(loader);
    }

    private static int gtk_enable_animations()
    {
        var settings = gtk_settings_get_default();
        if (settings == IntPtr.Zero) return 1;
        g_object_get(settings, "gtk-enable-animations", out var on, IntPtr.Zero);
        return on;
    }

    private const string Mark = "brain-cursor";
    [LibraryImport(LibGtk)] private static partial void gtk_widget_queue_draw(IntPtr widget);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr g_object_get_data(IntPtr obj, string key);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void g_object_set_data(IntPtr obj, string key, nint data);
    [LibraryImport(LibGtk)] private static partial int gtk_widget_get_mapped(IntPtr widget);
    [LibraryImport(LibGtk)] private static partial uint gtk_widget_add_tick_callback(IntPtr widget, IntPtr callback, IntPtr data, IntPtr notify);
    [LibraryImport(LibGtk)] private static partial IntPtr gtk_settings_get_default();
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void g_object_get(IntPtr obj, string name, out int value, IntPtr end);
    [LibraryImport(LibGdk)] private static partial void gdk_cairo_set_source_pixbuf(IntPtr cr, IntPtr pixbuf, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_save(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_set_operator(IntPtr cr, int op);
    [LibraryImport(LibCairo)] private static partial void cairo_restore(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_translate(IntPtr cr, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_scale(IntPtr cr, double x, double y);
    [LibraryImport(LibCairo)] private static partial void cairo_arc(IntPtr cr, double x, double y, double r, double from, double to);
    [LibraryImport(LibCairo)] private static partial void cairo_new_sub_path(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_close_path(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_stroke(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_fill_preserve(IntPtr cr);
    [LibraryImport(LibCairo)] private static partial void cairo_set_line_width(IntPtr cr, double width);
    [LibraryImport(LibCairo)] private static partial void cairo_set_source_rgba(IntPtr cr, double r, double g, double b, double a);
    [LibraryImport(LibCairo)] private static partial void cairo_paint_with_alpha(IntPtr cr, double alpha);
}
