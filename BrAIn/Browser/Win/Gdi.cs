using System.Runtime.InteropServices;

namespace BrAIn.Browser.Win;

/// <summary>The little drawing BrAIn does itself on Windows (GDI+, part of every Windows): round shapes with soft edges for
/// <see cref="WinOverlay"/>, reading and scaling a picture, writing a JPEG. Pixels are blue, green, red, alpha, rows top to bottom.</summary>
internal static unsafe partial class Gdi
{
    private const int Premultiplied = 0x000E200B, Opaque = 0x00022009; // PixelFormat32bppPARGB, PixelFormat32bppRGB
    private static readonly bool _ready = Start();

    private static bool Start()
    {
        var input = new StartupInput { Version = 1 };
        return GdiplusStartup(out _, ref input, IntPtr.Zero) == 0;
    }

    /// <summary>A see-through picture (premultiplied alpha) with whatever <paramref name="draw"/> puts in it.</summary>
    internal static byte[] Draw(int w, int h, Action<Canvas> draw)
    {
        var px = new byte[w * h * 4];
        if (!_ready) return px;
        fixed (byte* p = px)
        {
            if (GdipCreateBitmapFromScan0(w, h, w * 4, Premultiplied, p, out var bmp) != 0) return px;
            try { using var c = new Canvas(bmp); draw(c); }
            finally { GdipDisposeImage(bmp); }
        }
        return px;
    }

    internal sealed class Canvas : IDisposable
    {
        private readonly IntPtr _g;

        internal Canvas(IntPtr bitmap)
        {
            GdipGetImageGraphicsContext(bitmap, out _g);
            GdipSetSmoothingMode(_g, 4);      // soft edges
            GdipSetInterpolationMode(_g, 7);  // the good scaling
            GdipSetPixelOffsetMode(_g, 4);    // a pixel's middle is at .5
        }

        public void Dispose() => GdipDeleteGraphics(_g);

        internal void Image(Picture p, float x, float y, float w, float h) => GdipDrawImageRect(_g, p.Handle, x, y, w, h);

        internal void Ring(uint argb, float width, float x, float y, float size)
        {
            GdipCreatePen1(argb, width, 2, out var pen);
            GdipDrawEllipse(_g, pen, x, y, size, size);
            GdipDeletePen(pen);
        }

        internal void Rounded(float x, float y, float w, float h, float r, uint line, float width, uint fill = 0)
        {
            r = Math.Max(0.5f, Math.Min(r, Math.Min(w, h) / 2));
            GdipCreatePath(0, out var path);
            GdipAddPathArc(path, x, y, 2 * r, 2 * r, 180, 90);
            GdipAddPathArc(path, x + w - 2 * r, y, 2 * r, 2 * r, 270, 90);
            GdipAddPathArc(path, x + w - 2 * r, y + h - 2 * r, 2 * r, 2 * r, 0, 90);
            GdipAddPathArc(path, x, y + h - 2 * r, 2 * r, 2 * r, 90, 90);
            GdipClosePathFigure(path);
            if (fill != 0) { GdipCreateSolidFill(fill, out var brush); GdipFillPath(_g, brush, path); GdipDeleteBrush(brush); }
            if (width > 0) { GdipCreatePen1(line, width, 2, out var pen); GdipDrawPath(_g, pen, path); GdipDeletePen(pen); }
            GdipDeletePath(path);
        }

        /// <summary>What a rounded corner leaves over: a square of <paramref name="size"/> minus the quarter circle inside it.</summary>
        internal void Cap(float size, bool right, bool bottom, uint argb)
        {
            GdipCreatePath(0, out var path); // alternate: where square and circle overlap nothing is filled
            float cx = right ? 0 : size, cy = bottom ? 0 : size;
            GdipAddPathRectangle(path, 0, 0, size, size);
            GdipAddPathEllipse(path, cx - size, cy - size, 2 * size, 2 * size);
            GdipCreateSolidFill(argb, out var brush);
            GdipSetClipRect(_g, 0, 0, size, size, 0);
            GdipFillPath(_g, brush, path);
            GdipDeleteBrush(brush);
            GdipDeletePath(path);
        }
    }

    /// <summary>A PNG or JPEG that has been read.</summary>
    internal sealed class Picture : IDisposable
    {
        internal IntPtr Handle { get; private set; }
        internal int W { get; }
        internal int H { get; }
        private readonly IntPtr _stream; // the picture reads from it for as long as it lives

        private Picture(IntPtr handle, IntPtr stream)
        {
            (Handle, _stream) = (handle, stream);
            GdipGetImageWidth(handle, out var w);
            GdipGetImageHeight(handle, out var h);
            (W, H) = ((int)w, (int)h);
        }

        internal static Picture? Read(byte[] data)
        {
            if (!_ready || data.Length == 0) return null;
            IntPtr stream;
            fixed (byte* p = data) stream = SHCreateMemStream(p, (uint)data.Length);
            if (stream == IntPtr.Zero) return null;
            if (GdipCreateBitmapFromStream(stream, out var bmp) == 0 && bmp != IntPtr.Zero) return new(bmp, stream);
            Marshal.Release(stream);
            return null;
        }

        /// <summary>The picture at another size, without its alpha.</summary>
        internal byte[] Scaled(int w, int h)
        {
            var px = new byte[w * h * 4];
            fixed (byte* p = px)
            {
                if (GdipCreateBitmapFromScan0(w, h, w * 4, Opaque, p, out var bmp) != 0) return px;
                GdipGetImageGraphicsContext(bmp, out var g);
                GdipSetCompositingMode(g, 1);                   // copy: nothing behind it
                GdipSetInterpolationMode(g, w == W && h == H ? 5 : 6); // as it is, or a smooth average
                GdipSetPixelOffsetMode(g, 4);
                GdipDrawImageRect(g, Handle, 0, 0, w, h);
                GdipDeleteGraphics(g);
                GdipDisposeImage(bmp);
            }
            return px;
        }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero) return;
            GdipDisposeImage(Handle);
            Handle = IntPtr.Zero;
            Marshal.Release(_stream);
        }
    }

    /// <summary>A picture (4 bytes a pixel, rows without gaps) as a JPEG; quality 0 to 1.</summary>
    internal static byte[]? Jpeg(byte[] px, int w, int h, double quality)
    {
        if (!_ready || w < 1 || h < 1 || px.Length < w * h * 4) return null;
        fixed (byte* p = px)
        {
            if (GdipCreateBitmapFromScan0(w, h, w * 4, Opaque, p, out var bmp) != 0) return null;
            var stream = SHCreateMemStream(null, 0);
            try
            {
                var value = (int)Math.Clamp(quality * 100, 1, 100);
                var options = new EncoderParameters { Count = 1, Id = new("1d5be4b5-fa4a-452d-9cdd-5db35105e7eb"), Values = 1, Type = 4, Value = (IntPtr)(&value) };
                var jpeg = new Guid("557cf401-1a04-11d3-9a73-0000f81ef32e");
                if (stream == IntPtr.Zero || GdipSaveImageToStream(bmp, stream, ref jpeg, ref options) != 0) return null;
                var v = *(void***)stream;
                long size;
                if (((delegate* unmanaged[Stdcall]<IntPtr, long, uint, long*, int>)v[5])(stream, 0, 2 /*from the end*/, &size) < 0) return null; // IStream::Seek
                ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, long*, int>)v[5])(stream, 0, 0, null);
                var bytes = new byte[size];
                uint got;
                fixed (byte* b = bytes) ((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, uint*, int>)v[3])(stream, b, (uint)size, &got);  // IStream::Read
                return got == size ? bytes : null;
            }
            finally
            {
                GdipDisposeImage(bmp);
                if (stream != IntPtr.Zero) Marshal.Release(stream);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct StartupInput { public uint Version; public IntPtr Debug; public int NoThread, NoCodecs; }
    [StructLayout(LayoutKind.Sequential)] private struct EncoderParameters { public ulong Count; public Guid Id; public uint Values, Type; public IntPtr Value; }

    private const string Lib = "gdiplus.dll";
    [LibraryImport("shlwapi.dll")] private static partial IntPtr SHCreateMemStream(byte* data, uint size);
    [LibraryImport(Lib)] private static partial int GdiplusStartup(out IntPtr token, ref StartupInput input, IntPtr output);
    [LibraryImport(Lib)] private static partial int GdipCreateBitmapFromScan0(int w, int h, int stride, int format, byte* px, out IntPtr bmp);
    [LibraryImport(Lib)] private static partial int GdipCreateBitmapFromStream(IntPtr stream, out IntPtr bmp);
    [LibraryImport(Lib)] private static partial int GdipSaveImageToStream(IntPtr img, IntPtr stream, ref Guid encoder, ref EncoderParameters options);
    [LibraryImport(Lib)] private static partial int GdipDisposeImage(IntPtr img);
    [LibraryImport(Lib)] private static partial int GdipGetImageWidth(IntPtr img, out uint w);
    [LibraryImport(Lib)] private static partial int GdipGetImageHeight(IntPtr img, out uint h);
    [LibraryImport(Lib)] private static partial int GdipGetImageGraphicsContext(IntPtr img, out IntPtr g);
    [LibraryImport(Lib)] private static partial int GdipDeleteGraphics(IntPtr g);
    [LibraryImport(Lib)] private static partial int GdipSetSmoothingMode(IntPtr g, int mode);
    [LibraryImport(Lib)] private static partial int GdipSetInterpolationMode(IntPtr g, int mode);
    [LibraryImport(Lib)] private static partial int GdipSetPixelOffsetMode(IntPtr g, int mode);
    [LibraryImport(Lib)] private static partial int GdipSetCompositingMode(IntPtr g, int mode);
    [LibraryImport(Lib)] private static partial int GdipSetClipRect(IntPtr g, float x, float y, float w, float h, int mode);
    [LibraryImport(Lib)] private static partial int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [LibraryImport(Lib)] private static partial int GdipCreatePen1(uint argb, float width, int unit, out IntPtr pen);
    [LibraryImport(Lib)] private static partial int GdipDeletePen(IntPtr pen);
    [LibraryImport(Lib)] private static partial int GdipDrawEllipse(IntPtr g, IntPtr pen, float x, float y, float w, float h);
    [LibraryImport(Lib)] private static partial int GdipCreatePath(int mode, out IntPtr path);
    [LibraryImport(Lib)] private static partial int GdipDeletePath(IntPtr path);
    [LibraryImport(Lib)] private static partial int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float start, float sweep);
    [LibraryImport(Lib)] private static partial int GdipAddPathRectangle(IntPtr path, float x, float y, float w, float h);
    [LibraryImport(Lib)] private static partial int GdipAddPathEllipse(IntPtr path, float x, float y, float w, float h);
    [LibraryImport(Lib)] private static partial int GdipClosePathFigure(IntPtr path);
    [LibraryImport(Lib)] private static partial int GdipDrawPath(IntPtr g, IntPtr pen, IntPtr path);
    [LibraryImport(Lib)] private static partial int GdipFillPath(IntPtr g, IntPtr brush, IntPtr path);
    [LibraryImport(Lib)] private static partial int GdipCreateSolidFill(uint argb, out IntPtr brush);
    [LibraryImport(Lib)] private static partial int GdipDeleteBrush(IntPtr brush);
}
