using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace BrAIn.Browser.Win;

/// <summary>
/// What BrAIn draws over a page on Windows: the AI agent's cursor, a helper's pointer with its rings, frame and outline ("Get help"), and
/// the page's rounded corners. The counterpart of Mac/WkAgentCursor.cs + WkHelp.cs and Linux/LinuxAgentCursor.cs + LinuxHelp.cs.
///
/// It is a DirectComposition tree on the main window, marked to lie over that window's children. There is no window involved, so it can't
/// take a click or a key, the page can't see, hide or imitate it, and it is in no picture of the page. While one of the toolbar's
/// menus is open over the page, everything but the corners is cut off there: a helper's pointer never moves over BrAIn's own cards.
///
/// UI thread only. A timer runs while something moves and stops with it. It is decoration: whatever goes wrong here ends the drawing, never
/// the window (see <see cref="Try"/>).
/// </summary>
internal static unsafe partial class WinOverlay
{
    private const uint Orange = 0xFFFF8A4C, Teal = 0xFF35D0BA, Strip = 0xFF110F0D; // the agent, the helper, the window around the page
    private const double CornerRadius = 12;

    internal static Action<string>? Log;

    private static IntPtr _main, _d3d, _context, _device, _target, _root, _pages;
    private static bool _broken;
    private static double _scale = 1;
    private static Rectangle _page;                 // the page's card in the window, pixels
    private static int _top;                        // how far down the toolbar (with an open menu) reaches, pixels
    private static Sprite? _pointer, _ring, _field, _helper, _helpRing, _outline;
    private static readonly Sprite?[] _caps = new Sprite?[4], _frame = new Sprite?[4];
    private static (Rectangle Page, double Scale) _drawnCaps, _drawnFrame;

    // ---------------------------------------------------------------- the agent's cursor

    private static IntPtr _agentView, _helpView, _shownView;
    private static (double X, double Y) _from, _to;
    private static double _glide, _alpha;
    private static CursorAct _act;
    private static readonly Stopwatch _agent = new();

    /// <summary>Whether the window is open on the screen at all.</summary>
    internal static bool Open => _main != IntPtr.Zero && IsWindowVisible(_main) != 0 && IsIconic(_main) == 0;

    /// <summary>Whether the page view is in front of someone: shown, in a window that is not minimized, on this desktop, and not wholly behind others.</summary>
    internal static bool CanShow(IntPtr view)
    {
        if (view == IntPtr.Zero || view != _shownView || !Open) return false;
        int cloaked = 0;
        if (DwmGetWindowAttribute(_main, 14 /*DWMWA_CLOAKED*/, &cloaked, 4) == 0 && cloaked != 0) return false; // another virtual desktop
        for (var i = 0; i < 9; i++)
        {
            var p = new Point(_page.X + _page.Width * (1 + i % 3 * 2) / 6, _page.Y + _page.Height * (1 + i / 3 * 2) / 6);
            ClientToScreen(_main, &p);
            if (GetAncestor(WindowFromPoint((uint)p.X | (long)p.Y << 32), 2 /*GA_ROOT*/) == _main) return true;
        }
        return false;
    }

    /// <summary>Sends the cursor to a point of the view (points) and returns how long it takes, in milliseconds.</summary>
    internal static int Show(IntPtr view, double x, double y, CursorAct act, (double X, double Y, double W, double H)? box) { var r = 0; Try(() => r = ShowNow(view, x, y, act, box)); return r; }
    private static int ShowNow(IntPtr view, double x, double y, CursorAct act, (double X, double Y, double W, double H)? box)
    {
        if (!Ready()) return 0;
        var at = _agent.IsRunning && _agentView == view ? Place(_agent.Elapsed.TotalSeconds) : (x + 70, y + 54);
        _alpha = _agent.IsRunning && _agentView == view ? Visible(_agent.Elapsed.TotalSeconds) : 0;
        (_agentView, _from, _to, _act) = (view, at, (x, y), act);
        _glide = Still() ? 0 : CursorTiming.Glide(Math.Sqrt((x - at.Item1) * (x - at.Item1) + (y - at.Item2) * (y - at.Item2)));
        if (act == CursorAct.Type && box is { } b) _field = Outlined(_field, b.X - 3, b.Y - 3, b.W + 6, b.H + 6, 8, 2, Orange, 0x1AFF8A4C);
        else if (_act == CursorAct.Type) _act = CursorAct.Move;
        _agent.Restart();
        Tick();
        return (int)(_glide * 1000) + (act == CursorAct.Move ? 0 : 40);
    }

    internal static void Hide(IntPtr view) => Try(() => HideNow(view));
    private static void HideNow(IntPtr view)
    {
        if (view != _agentView || !_agent.IsRunning) return;
        _agent.Reset();
        Paint();
    }

    /// <summary>A gently curved way from here to there, quick off the mark and soft on arrival (as on macOS).</summary>
    private static (double X, double Y) Place(double t)
    {
        var k = _glide <= 0 ? 1 : Ease(Math.Clamp(t / _glide, 0, 1));
        double cx = (_from.X + _to.X) / 2 + (_to.Y - _from.Y) * 0.12, cy = (_from.Y + _to.Y) / 2 - (_to.X - _from.X) * 0.12, u = 1 - k;
        return (u * u * _from.X + 2 * u * k * cx + k * k * _to.X, u * u * _from.Y + 2 * u * k * cy + k * k * _to.Y);
    }

    /// <summary>The curve (0.4, 0, 0.2, 1).</summary>
    private static double Ease(double x)
    {
        double lo = 0, hi = 1, s = x;
        for (var i = 0; i < 14; i++)
        {
            s = (lo + hi) / 2;
            if (3 * (1 - s) * (1 - s) * s * 0.4 + 3 * (1 - s) * s * s * 0.2 + s * s * s < x) lo = s; else hi = s;
        }
        return 3 * (1 - s) * s * s + s * s * s;
    }

    private static double Visible(double t)
    {
        var arrive = Math.Clamp(_glide, 0.06, 0.15);
        var end = _glide + CursorTiming.Hold + CursorTiming.Fade;
        return t < arrive ? _alpha + (1 - _alpha) * t / arrive : t < end - CursorTiming.Fade ? 1 : Math.Max(0, (end - t) / CursorTiming.Fade);
    }

    private static bool PaintAgent()
    {
        var t = _agent.Elapsed.TotalSeconds;
        var on = _agent.IsRunning && _agentView == _shownView && t < _glide + CursorTiming.Hold + CursorTiming.Fade;
        if (!on) { _agent.Reset(); _pointer?.Gone(); _ring?.Gone(); _field?.Gone(); return false; }
        var (x, y) = Place(t);
        var since = t - _glide;
        var press = _act is CursorAct.Click or CursorAct.DoubleClick && since is > 0 and < 0.24 ? since < 0.096 ? 1 - 0.2 * since / 0.096 : 0.8 + 0.2 * (since - 0.096) / 0.144 : 1;
        _pointer ??= Pointer();
        _pointer?.Put(x, y, press, Visible(t));
        var length = _act == CursorAct.DoubleClick ? 0.28 : 0.45;
        if (_act is CursorAct.Click or CursorAct.DoubleClick && since >= 0 && since < length * (_act == CursorAct.DoubleClick ? 2 : 1))
        {
            var k = since % length / length;
            _ring ??= Ringed(40, 2.5f, Orange);
            _ring?.Put(_to.X, _to.Y, 0.25 + 0.75 * (1 - (1 - k) * (1 - k)), 0.95 * (1 - k * k));
        }
        else _ring?.Gone();
        var shown = (t - _glide * 0.7) / 1.1;
        if (_act == CursorAct.Type && shown is > 0 and < 1) _field?.Put(_field.X, _field.Y, 1, shown < 0.12 ? shown / 0.12 : shown < 0.7 ? 1 : (1 - shown) / 0.3);
        else _field?.Gone();
        return true;
    }

    // ---------------------------------------------------------------- the helper's pointer

    private static (double X, double Y) _hFrom, _hTo, _hRingAt;
    private static bool _seen, _hShown;
    private static readonly Stopwatch _hMove = new(), _hRing = new(), _hOutline = new();

    private static bool Use(IntPtr view)
    {
        if (!Ready()) return false;
        if (view != _helpView) { HelpOff(); _helpView = view; }
        return true;
    }

    internal static void HelpFrame(IntPtr view, bool seen) => Try(() => HelpFrameNow(view, seen));
    private static void HelpFrameNow(IntPtr view, bool seen)
    {
        if (!Use(view) || _seen == seen) return;
        _seen = seen;
        if (!seen) _hShown = false;
        Paint();
    }

    internal static void HelpLook(IntPtr view, byte[] png, int w, int h, double tipX, double tipY) => Try(() => HelpLookNow(view, png, w, h, tipX, tipY));
    private static void HelpLookNow(IntPtr view, byte[] png, int w, int h, double tipX, double tipY)
    {
        if (!Use(view)) return;
        using var p = Gdi.Picture.Read(png);
        if (p is null) return;
        _helper?.Free();
        _helper = Drawn((int)Math.Ceiling(w / 3.0 * _scale), (int)Math.Ceiling(h / 3.0 * _scale), tipX, tipY, c => c.Image(p, 0, 0, (float)(w / 3.0 * _scale), (float)(h / 3.0 * _scale)));
        Paint();
    }

    internal static void HelpPoint(IntPtr view, double x, double y, bool ring) => Try(() => HelpPointNow(view, x, y, ring));
    private static void HelpPointNow(IntPtr view, double x, double y, bool ring)
    {
        if (!Use(view)) return;
        if (x < 0) { _hShown = false; Paint(); return; }
        _hFrom = _hShown ? HelperNow() : (x, y);
        _hTo = (x, y);
        _hShown = true;
        _hMove.Restart();
        if (ring) { _hRingAt = (x, y); _hRing.Restart(); }
        Tick();
    }

    internal static void HelpOutline(IntPtr view, double x, double y, double w, double h) => Try(() => HelpOutlineNow(view, x, y, w, h));
    private static void HelpOutlineNow(IntPtr view, double x, double y, double w, double h)
    {
        if (!Use(view)) return;
        _outline = Outlined(_outline, x - 4, y - 4, w + 8, h + 8, 8, 3, Teal, 0);
        _hOutline.Restart();
        Tick();
    }

    internal static void HelpOff() => Try(() => HelpOffNow());
    private static void HelpOffNow()
    {
        if (_helpView == IntPtr.Zero) return;
        _helpView = IntPtr.Zero;
        _seen = _hShown = false;
        _hMove.Reset(); _hRing.Reset(); _hOutline.Reset();
        Paint();
    }

    /// <summary>The view is about to go.</summary>
    internal static void Gone(IntPtr view)
    {
        if (view == _helpView) HelpOff();
        Hide(view);
        if (view == _shownView) _shownView = IntPtr.Zero;
    }

    private static (double X, double Y) HelperNow()
    {
        var k = _hMove.IsRunning ? Math.Min(1, _hMove.Elapsed.TotalSeconds / 0.12) : 1;
        return (_hFrom.X + (_hTo.X - _hFrom.X) * k, _hFrom.Y + (_hTo.Y - _hFrom.Y) * k);
    }

    private static bool PaintHelper()
    {
        if (_hMove.Elapsed.TotalSeconds > 0.15) _hMove.Stop();
        if (_hRing.Elapsed.TotalSeconds > 2.1) _hRing.Reset();
        if (_hOutline.Elapsed.TotalSeconds > 6) _hOutline.Reset();
        var on = _seen && _helpView == _shownView && _helpView != IntPtr.Zero;
        PaintFrame(on);
        if (on && _hShown && _helper is not null) { var (x, y) = HelperNow(); _helper.Put(x, y, 1, 1); } else _helper?.Gone();
        if (on && _hRing.IsRunning)
        {
            var k = _hRing.Elapsed.TotalSeconds % 0.7 / 0.7;
            _helpRing ??= Ringed(64, 3, Teal);
            _helpRing?.Put(_hRingAt.X, _hRingAt.Y, 0.2 + 0.8 * k, 1 - k);
        }
        else _helpRing?.Gone();
        if (on && _hOutline.IsRunning && _outline is not null)
        {
            var t = _hOutline.Elapsed.TotalSeconds / 6;
            _outline.Put(_outline.X, _outline.Y, 1, t < 0.5 ? 0.675 + 0.325 * Math.Cos(t * 2 * Math.PI * 4) : t < 0.9 ? 1 : Math.Max(0, (1 - t) / 0.1));
        }
        else _outline?.Gone();
        return on && (_hMove.IsRunning || _hRing.IsRunning || _hOutline.IsRunning);
    }

    /// <summary>The thin frame round a page that is being seen: four strips with the corners in the upper and lower one.</summary>
    private static void PaintFrame(bool on)
    {
        if (!on) { foreach (var s in _frame) s?.Gone(); return; }
        double w = _page.Width / _scale, h = _page.Height / _scale, deep = CornerRadius + 4;
        if (_drawnFrame != (_page, _scale))
        {
            foreach (var s in _frame) s?.Free();
            void Line(Gdi.Canvas c, double dx, double dy)
            {
                var k = (float)_scale;
                c.Rounded((float)(1.25 - dx) * k, (float)(1.25 - dy) * k, (float)(w - 2.5) * k, (float)(h - 2.5) * k, (float)(CornerRadius - 1) * k, Teal, 2.5f * k);
            }
            int full = Px(w), side = Px(3), tall = Px(Math.Max(1, h - 2 * deep)), band = Px(deep);
            _frame[0] = Drawn(full, band, 0, 0, c => Line(c, 0, 0));
            _frame[1] = Drawn(full, band, 0, 0, c => Line(c, 0, h - deep));
            _frame[2] = Drawn(side, tall, 0, 0, c => Line(c, 0, deep));
            _frame[3] = Drawn(side, tall, 0, 0, c => Line(c, w - 3, deep));
            _drawnFrame = (_page, _scale);
        }
        _frame[0]?.Put(0, 0, 1, 1);
        _frame[1]?.Put(0, h - deep, 1, 1);
        _frame[2]?.Put(0, deep, 1, 1);
        _frame[3]?.Put(w - 3, deep, 1, 1);
    }

    // ---------------------------------------------------------------- where the page is

    /// <summary>The page's card moved or the toolbar's view changed height. Null: the page fills the window, with nothing round.</summary>
    internal static void Layout(IntPtr main, Rectangle? page, Rectangle window, int toolbar, double scale) => Try(() => LayoutNow(main, page, window, toolbar, scale));
    private static void LayoutNow(IntPtr main, Rectangle? page, Rectangle window, int toolbar, double scale)
    {
        if (_main == IntPtr.Zero) _main = main;
        var fresh = _page != (page ?? window) || _top != toolbar || _scale != scale;
        if (!fresh && _root != IntPtr.Zero) return;
        if (_scale != scale) foreach (var s in new[] { _pointer, _ring, _field, _helpRing, _outline }) s?.Free();
        if (_scale != scale) _pointer = _ring = _field = _helpRing = _outline = null; // drawn again when next needed
        (_page, _top, _scale) = (page ?? window, toolbar, scale);
        if (!Ready()) return;
        Offset(_pages, _page.X, _page.Y);
        Clip(_pages, 0, Math.Max(0, _top - _page.Y), _page.Width, _page.Height);
        PaintCorners(page is not null);
        Paint();
    }

    /// <summary>Which view is the one on show.</summary>
    internal static void Shown(IntPtr view) => Try(() => ShownNow(view));
    private static void ShownNow(IntPtr view)
    {
        if (_shownView == view) return;
        _shownView = view;
        if (_root != IntPtr.Zero) Paint();
    }

    private static void PaintCorners(bool round)
    {
        if (!round) { foreach (var s in _caps) s?.Gone(); return; }
        if (_drawnCaps.Scale != _scale)
        {
            foreach (var s in _caps) s?.Free();
            for (var i = 0; i < 4; i++) _caps[i] = Drawn(Px(CornerRadius), Px(CornerRadius), 0, 0, c => c.Cap(Px(CornerRadius), i % 2 == 1, i > 1, Strip), _root);
            _drawnCaps = (_page, _scale);
        }
        double x = _page.X / _scale, y = _page.Y / _scale, r = _page.Right / _scale - CornerRadius, b = _page.Bottom / _scale - CornerRadius;
        _caps[0]?.Put(x, y, 1, 1);
        _caps[1]?.Put(r, y, 1, 1);
        _caps[2]?.Put(x, b, 1, 1);
        _caps[3]?.Put(r, b, 1, 1);
    }

    private static int Px(double points) => Math.Max(1, (int)Math.Round(points * _scale));

    private static bool Still() { int on = 1; SystemParametersInfoW(0x1042 /*SPI_GETCLIENTAREAANIMATION*/, 0, &on, 0); return on == 0; }

    // ---------------------------------------------------------------- drawing

    private static nuint _timer;

    private static void Tick()
    {
        if (_timer == 0) _timer = SetTimer(IntPtr.Zero, 0, 10, &OnTimer);
        Paint();
    }

    [UnmanagedCallersOnly]
    private static void OnTimer(IntPtr hwnd, uint msg, nuint id, uint time) { try { Paint(); } catch (Exception ex) { Fail(ex); } }

    private static void Paint()
    {
        if (_root == IntPtr.Zero) return;
        var moving = PaintAgent();
        moving |= PaintHelper();
        if (!moving && _timer != 0) { KillTimer(IntPtr.Zero, _timer); _timer = 0; }
        Commit();
    }

    /// <summary>A picture in the tree, its tip (the point that goes to a place) in points.</summary>
    private sealed class Sprite
    {
        internal IntPtr Visual, Effect;
        internal double TipX, TipY, X, Y;
        private bool _gone = true;

        internal void Put(double x, double y, double size, double alpha)
        {
            (X, Y) = (x, y);
            var v = *(void***)Visual;
            var m = stackalloc float[6] { (float)size, 0, 0, (float)size, (float)((x - TipX * size) * _scale), (float)((y - TipY * size) * _scale) };
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)v[8])(Visual, m), "move");                                  // SetTransform(matrix)
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)(*(void***)Effect)[4])(Effect, (float)alpha), "opacity");     // SetOpacity(float)
            _gone = false;
        }

        internal void Gone()
        {
            if (_gone) return;
            _gone = true;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)(*(void***)Effect)[4])(Effect, 0), "opacity");
        }

        internal IntPtr Parent;
        internal void Free()
        {
            if (Visual == IntPtr.Zero) return;
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(void***)Parent)[17])(Parent, Visual); // RemoveVisual
            Marshal.Release(Visual);
            Marshal.Release(Effect);
            Visual = Effect = IntPtr.Zero;
        }
    }

    private static Sprite? Pointer()
    {
        using var p = Gdi.Picture.Read(Assets.AgentCursorPng());
        // 76×68 points (stored at 3×) with the pointer's tip at (16.6, 14.4), as on macOS
        return p is null ? null : Drawn(Px(76), Px(68), 16.6, 14.4, c => c.Image(p, 0, 0, (float)(76 * _scale), (float)(68 * _scale)));
    }

    private static Sprite Ringed(double size, float line, uint colour)
    {
        float k = (float)_scale, s = (float)size * k, w = line * k;
        return Drawn(Px(size), Px(size), size / 2, size / 2, c => c.Ring(colour, w, w / 2, w / 2, s - w));
    }

    private static Sprite Outlined(Sprite? old, double x, double y, double w, double h, double r, double line, uint colour, uint fill)
    {
        old?.Free();
        w = Math.Clamp(w, 8, 6000);
        h = Math.Clamp(h, 8, 6000);
        var k = (float)_scale;
        var s = Drawn(Math.Min(Px(w), 4096), Math.Min(Px(h), 4096), 0, 0, c =>
            c.Rounded((float)line / 2 * k, (float)line / 2 * k, (float)(w - line) * k, (float)(h - line) * k, (float)r * k, colour, (float)line * k, fill));
        (s.X, s.Y) = (x, y);
        return s;
    }

    private static Sprite Drawn(int w, int h, double tipX, double tipY, Action<Gdi.Canvas> draw, IntPtr parent = default)
    {
        var px = Gdi.Draw(w, h, draw);
        if (parent == IntPtr.Zero) parent = _pages;
        var device = *(void***)_device;
        IntPtr visual, effect, surface, texture;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int, int, IntPtr*, int>)device[8])(_device, (uint)w, (uint)h, 87 /*BGRA*/, 1 /*premultiplied*/, &surface), "surface");
        Point at;
        var id = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
        Check(((delegate* unmanaged[Stdcall]<IntPtr, void*, Guid*, IntPtr*, Point*, int>)(*(void***)surface)[3])(surface, null, &id, &texture, &at), "draw");
        var part = stackalloc uint[6] { (uint)at.X, (uint)at.Y, 0, (uint)(at.X + w), (uint)(at.Y + h), 1 };
        fixed (byte* p = px)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, byte*, uint, uint, void>)(*(void***)_context)[48])(_context, texture, 0, part, p, (uint)w * 4, 0); // UpdateSubresource
        Marshal.Release(texture);
        Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)surface)[4])(surface), "end"); // EndDraw
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)device[7])(_device, &visual), "visual");
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)device[23])(_device, &effect), "effect"); // CreateEffectGroup
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)(*(void***)effect)[4])(effect, 0), "opacity");
        var v = *(void***)visual;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)v[10])(visual, effect), "set effect");
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)v[15])(visual, surface), "content");
        Marshal.Release(surface); // the visual keeps it
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr, int>)(*(void***)parent)[16])(parent, visual, 0 /*over the others*/, IntPtr.Zero), "add");
        return new Sprite { Visual = visual, Effect = effect, TipX = tipX, TipY = tipY, Parent = parent };
    }

    // ---------------------------------------------------------------- the tree

    private static bool Ready()
    {
        if (_root != IntPtr.Zero)
        {
            int ok = 0;
            if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)(*(void***)_device)[26])(_device, &ok) >= 0 && ok != 0) return true; // CheckDeviceState
            Destroy();                                                                                                              // the graphics driver restarted
        }
        if (_broken || _main == IntPtr.Zero) return false;
        try { Create(); return true; }
        catch (Exception ex) { Fail(ex); return false; }
    }

    private static void Try(Action draw) { try { draw(); } catch (Exception ex) { Fail(ex); } }

    private static void Fail(Exception ex)
    {
        Log?.Invoke("drawing over the page isn't possible: " + ex.Message);
        Destroy();
        _broken = true;
    }

    private static void Create()
    {
        IntPtr d3d = IntPtr.Zero, context = IntPtr.Zero, dxgi, device, target, root, pages;
        var hr = D3D11CreateDevice(IntPtr.Zero, 1 /*the graphics card*/, IntPtr.Zero, 0x20 /*BGRA*/, null, 0, 7, &d3d, null, &context);
        if (hr < 0) hr = D3D11CreateDevice(IntPtr.Zero, 5 /*without one*/, IntPtr.Zero, 0x20, null, 0, 7, &d3d, null, &context);
        Check(hr, "graphics");
        (_d3d, _context) = (d3d, context);
        var id = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
        Check(Marshal.QueryInterface(d3d, in id, out dxgi), "dxgi");
        var comp = new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"); // IDCompositionDevice
        hr = DCompositionCreateDevice(dxgi, &comp, &device);
        Marshal.Release(dxgi);
        Check(hr, "composition");
        _device = device;
        var d = *(void***)device;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)d[6])(device, _main, 1 /*over the child windows*/, &target), "target");
        _target = target;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)d[7])(device, &root), "root");
        _root = root;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)d[7])(device, &pages), "pages");
        _pages = pages;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr, int>)(*(void***)root)[16])(root, pages, 1, IntPtr.Zero), "add");
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(void***)target)[3])(target, root), "set root");
    }

    internal static void Destroy()
    {
        if (_timer != 0) { KillTimer(IntPtr.Zero, _timer); _timer = 0; }
        foreach (var s in new[] { _pointer, _ring, _field, _helper, _helpRing, _outline }.Concat(_caps).Concat(_frame))
            if (s is { Visual: not 0 }) { Marshal.Release(s.Visual); Marshal.Release(s.Effect); s.Visual = s.Effect = IntPtr.Zero; }
        _pointer = _ring = _field = _helper = _helpRing = _outline = null;
        Array.Clear(_caps);
        Array.Clear(_frame);
        _drawnCaps = _drawnFrame = default;
        _page = default; // the next layout draws everything again
        foreach (var p in new[] { _pages, _root, _target, _device, _context, _d3d }) if (p != IntPtr.Zero) Marshal.Release(p);
        _pages = _root = _target = _device = _context = _d3d = IntPtr.Zero;
    }

    private static void Offset(IntPtr visual, int x, int y)
    {
        var v = *(void***)visual;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)v[4])(visual, x), "x");   // SetOffsetX(float)
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)v[6])(visual, y), "y");   // SetOffsetY(float)
    }

    private static void Clip(IntPtr visual, int left, int top, int right, int bottom)
    {
        var r = stackalloc float[4] { left, top, Math.Max(left, right), Math.Max(top, bottom) };
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)(*(void***)visual)[14])(visual, r), "clip"); // SetClip(rectangle)
    }

    private static void Commit() => Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)_device)[3])(_device), "commit");

    private static void Check(int hr, string what) { if (hr < 0) throw new InvalidOperationException(what + " 0x" + hr.ToString("x8")); }

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(IntPtr adapter, int type, IntPtr software, uint flags, int* levels, uint count, uint sdk, IntPtr* device, int* level, IntPtr* context);
    [LibraryImport("dcomp.dll")] private static partial int DCompositionCreateDevice(IntPtr dxgi, Guid* iid, IntPtr* device);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(IntPtr h, int what, int* value, int size);
    private const string User = "user32.dll";
    [LibraryImport(User)] private static partial int IsWindowVisible(IntPtr h);
    [LibraryImport(User)] private static partial int IsIconic(IntPtr h);
    [LibraryImport(User)] private static partial int ClientToScreen(IntPtr h, Point* p);
    [LibraryImport(User)] private static partial IntPtr WindowFromPoint(long point); // x in the lower half, y in the upper
    [LibraryImport(User)] private static partial IntPtr GetAncestor(IntPtr h, uint which);
    [LibraryImport(User)] private static partial nuint SetTimer(IntPtr h, nuint id, uint ms, delegate* unmanaged<IntPtr, uint, nuint, uint, void> proc);
    [LibraryImport(User)] private static partial int KillTimer(IntPtr h, nuint id);
    [LibraryImport(User)] private static partial int SystemParametersInfoW(uint action, uint param, int* value, uint flags);
}
