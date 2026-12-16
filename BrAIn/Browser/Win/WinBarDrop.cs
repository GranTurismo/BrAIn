using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace BrAIn.Browser.Win;

/// <summary>
/// Drag and drop in the toolbar on Windows: putting tabs in another order, dropping text in the address field. Windows tells the window
/// below the pointer about a drag, and this view has no window of its own, so <see cref="WinBar"/>'s window takes it and hands it on.
/// The .NET library has these calls but doesn't show them, so they are made on the COM interface itself. Without it the toolbar works
/// as before, only without drag and drop.
/// </summary>
internal static unsafe partial class WinBarDrop
{
    private static readonly Guid Wanted = new("9570570e-4d76-4361-9ee1-f04d0dbdfb1e"); // ICoreWebView2CompositionController3
    private static readonly Guid Unknown = new("00000000-0000-0000-C000-000000000046"), DropTarget = new("00000122-0000-0000-C000-000000000046");
    private const int Enter = 12, Leave = 13, Over = 14, Dropped = 15;
    private static IntPtr _view, _hwnd;
    private static IntPtr* _target; // the COM object: one pointer to its table of functions. Made once, never freed: OLE may still hold it

    /// <summary>UI thread. Null when it works, else why it doesn't.</summary>
    internal static string? Attach(IntPtr hwnd, CoreWebView2CompositionController bar)
    {
        Detach();
        var raw = typeof(CoreWebView2CompositionController).GetProperty("_nativeICoreWebView2CompositionController3", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(bar);
        if (raw is null) return "this WebView2 has no drag and drop for composed views";
        var unknown = Marshal.GetIUnknownForObject(raw);
        try { if (Marshal.QueryInterface(unknown, in Wanted, out _view) < 0) { _view = IntPtr.Zero; return "no drag and drop interface"; } }
        finally { Marshal.Release(unknown); }
        OleInitialize(IntPtr.Zero); // once per thread; again is harmless
        if (_target is null)
        {
            var table = (IntPtr*)NativeMemory.Alloc(7, (nuint)sizeof(IntPtr));
            table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&QueryInterface;
            table[1] = table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&Count;
            table[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, long, uint*, int>)&DragEnter;
            table[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, long, uint*, int>)&DragOver;
            table[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&DragLeave;
            table[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, long, uint*, int>)&Drop;
            _target = (IntPtr*)NativeMemory.Alloc((nuint)sizeof(IntPtr));
            *_target = (IntPtr)table;
        }
        _hwnd = hwnd;
        var hr = RegisterDragDrop(hwnd, (IntPtr)_target);
        if (hr >= 0) return null;
        Detach();
        return "RegisterDragDrop 0x" + hr.ToString("x8");
    }

    internal static void Detach()
    {
        if (_hwnd != IntPtr.Zero) RevokeDragDrop(_hwnd);
        if (_view != IntPtr.Zero) Marshal.Release(_view);
        _hwnd = _view = IntPtr.Zero;
    }

    private static void** View => *(void***)_view;

    /// <summary>Windows gives the place on the screen (two 32-bit numbers in one); the view wants it in its own pixels.</summary>
    private static long Local(long screen)
    {
        var p = new Point((int)(screen & 0xffffffff), (int)(screen >> 32));
        ScreenToClient(_hwnd, &p);
        return ((long)p.Y << 32) | (uint)p.X;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int QueryInterface(IntPtr self, Guid* iid, IntPtr* result)
    {
        var known = *iid == Unknown || *iid == DropTarget;
        *result = known ? self : IntPtr.Zero;
        return known ? 0 : unchecked((int)0x80004002);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint Count(IntPtr self) => 1; // lives as long as the app

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int DragEnter(IntPtr self, IntPtr data, uint keys, long at, uint* effect) => Data(Enter, data, keys, at, effect);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int Drop(IntPtr self, IntPtr data, uint keys, long at, uint* effect) => Data(Dropped, data, keys, at, effect);

    private static int Data(int call, IntPtr data, uint keys, long at, uint* effect)
    {
        if (_view == IntPtr.Zero) { *effect = 0; return 0; }
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, long, uint*, int>)View[call])(_view, data, keys, Local(at), effect);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int DragOver(IntPtr self, uint keys, long at, uint* effect)
    {
        if (_view == IntPtr.Zero) { *effect = 0; return 0; }
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, long, uint*, int>)View[Over])(_view, keys, Local(at), effect);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int DragLeave(IntPtr self) => _view == IntPtr.Zero ? 0 : ((delegate* unmanaged[Stdcall]<IntPtr, int>)View[Leave])(_view);

    [LibraryImport("ole32.dll")] private static partial int OleInitialize(IntPtr reserved);
    [LibraryImport("ole32.dll")] private static partial int RegisterDragDrop(IntPtr hwnd, IntPtr target);
    [LibraryImport("ole32.dll")] private static partial int RevokeDragDrop(IntPtr hwnd);
    [LibraryImport("user32.dll")] private static partial int ScreenToClient(IntPtr h, Point* p);
}
