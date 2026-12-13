using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// Minimal Objective-C runtime interop for driving WKWebView directly.
/// Only usable on macOS — every call site must be guarded by an OS check.
/// All UI-object calls must run on the main thread (Photino's Invoke does that).
/// </summary>
internal static partial class ObjC
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(LibObjC)]
    internal static partial IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [LibraryImport(LibObjC)]
    internal static partial IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr Send(IntPtr recv, IntPtr sel);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr Send(IntPtr recv, IntPtr sel, IntPtr a);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr Send(IntPtr recv, IntPtr sel, IntPtr a, IntPtr b);

    /// Three object args (-[WKWebsiteDataStore removeDataOfTypes:forDataRecords:completionHandler:]).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr Send(IntPtr recv, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);

    /// Four object args (-[NSNotificationCenter addObserverForName:object:queue:usingBlock:]).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr Send(IntPtr recv, IntPtr sel, IntPtr a, IntPtr b, IntPtr c, IntPtr d);

    /// NSString* + NSInteger + BOOL args (WKUserScript init).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendStrIntBool(IntPtr recv, IntPtr sel, IntPtr a, nint b, byte c);

    /// NSInteger + two object args (LAContext evaluatePolicy:localizedReason:reply:).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendNIntObj2(IntPtr recv, IntPtr sel, nint a, IntPtr b, IntPtr c);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial nint SendNInt(IntPtr recv, IntPtr sel);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial nint SendNInt(IntPtr recv, IntPtr sel, nint a);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial byte SendBool(IntPtr recv, IntPtr sel, IntPtr a);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial double SendDouble(IntPtr recv, IntPtr sel);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendDoubleArg(IntPtr recv, IntPtr sel, double a);

    /// +[NSColor colorWithSRGBRed:green:blue:alpha:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendDouble4(IntPtr recv, IntPtr sel, double a, double b, double c, double d);

    /// -[NSView addSubview:positioned:relativeTo:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial void SendViewPosView(IntPtr recv, IntPtr sel, IntPtr view, nint pos, IntPtr rel);

    /// -[WKWebView initWithFrame:configuration:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendRectObj(IntPtr recv, IntPtr sel, MacWindow.CGRect rect, IntPtr obj);

    /// CGRect-returning send (frame/bounds). arm64 returns large structs via
    /// the normal objc_msgSend path; x86_64 requires the stret variant.
    internal static MacWindow.CGRect SendRect(IntPtr recv, IntPtr sel)
        => RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? SendRectStret(recv, sel)
            : SendRectArm64(recv, sel);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial MacWindow.CGRect SendRectArm64(IntPtr recv, IntPtr sel);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend_stret")]
    private static partial MacWindow.CGRect SendRectStret(IntPtr recv, IntPtr sel);

    /// CGRect-by-value send (setFrame: and friends).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial void SendRectArg(IntPtr recv, IntPtr sel, MacWindow.CGRect rect);

    /// CGPoint-returning send (NSEvent.mouseLocation etc). 16-byte struct —
    /// register-returned on both arm64 and x86_64, no stret needed.
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial MacWindow.CGPoint SendPoint(IntPtr recv, IntPtr sel);

    /// CGPoint arg → CGPoint return (convertPointFromScreen:).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial MacWindow.CGPoint SendPointRet(IntPtr recv, IntPtr sel, MacWindow.CGPoint p);

    /// CGPoint-by-value send, void return (setFrameOrigin:).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial void SendPointArg(IntPtr recv, IntPtr sel, MacWindow.CGPoint p);

    /// CGPoint + NSView args → CGPoint return (convertPoint:fromView:).
    /// Pass IntPtr.Zero for the view to use window-base coordinates.
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial MacWindow.CGPoint SendPointFromView(IntPtr recv, IntPtr sel,
        MacWindow.CGPoint p, IntPtr view);

    /// CGRect + NSUInteger + NSUInteger + BOOL args
    /// (-[NSWindow initWithContentRect:styleMask:backing:defer:]).
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendRectNIntNIntBool(IntPtr recv, IntPtr sel,
        MacWindow.CGRect rect, nint a, nint b, byte c);

    /// +[NSEvent mouseEventWithType:location:modifierFlags:timestamp:
    /// windowNumber:context:eventNumber:clickCount:pressure:]
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial IntPtr SendMouseEvent(IntPtr recv, IntPtr sel,
        nint type, MacWindow.CGPoint location, nuint modifierFlags, double timestamp,
        nint windowNumber, IntPtr context, nint eventNumber, nint clickCount, float pressure);

    private static readonly Dictionary<string, IntPtr> _classes = new();
    private static readonly Dictionary<string, IntPtr> _sels = new();

    internal static IntPtr GetClass(string name)
    {
        lock (_classes)
        {
            if (!_classes.TryGetValue(name, out var c))
                _classes[name] = c = objc_getClass(name);
            return c;
        }
    }

    internal static IntPtr Sel(string name)
    {
        lock (_sels)
        {
            if (!_sels.TryGetValue(name, out var s))
                _sels[name] = s = sel_registerName(name);
            return s;
        }
    }

    /// <summary>Autoreleased NSString from a UTF-8 literal. Call on a thread
    /// with an autorelease pool (the main thread always has one).</summary>
    internal static IntPtr NsString(string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value + '\0');
        unsafe
        {
            fixed (byte* p = bytes)
            {
                return Send(GetClass("NSString"), Sel("stringWithUTF8String:"), (IntPtr)p);
            }
        }
    }

    /// <summary>NSArray count.</summary>
    internal static nint ArrayCount(IntPtr nsArray) => SendNInt(nsArray, Sel("count"));

    /// <summary>NSArray objectAtIndex:.</summary>
    internal static IntPtr ArrayAt(IntPtr nsArray, nint i) => Send(nsArray, Sel("objectAtIndex:"), i);

    internal static bool IsKindOf(IntPtr obj, string className)
    {
        var cls = GetClass(className);
        if (cls == IntPtr.Zero) return false;
        return SendBool(obj, Sel("isKindOfClass:"), cls) != 0;
    }

    /// <summary>Converts an NSString pointer to a C# string via UTF8String.</summary>
    internal static string? NsStringToString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero) return null;
        var p = Send(nsString, Sel("UTF8String"));
        return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
    }

    /// BOOL-returning send without arguments (isHTTPOnly, isSecure, isProxy ...): only the low byte is meaningful.
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    internal static partial byte SendBoolRet(IntPtr recv, IntPtr sel);

    // ------------------------------------------------------------------ one-shot completion blocks

    // Block literal ABI (64-bit): isa@0, flags@8, reserved@12, invoke@16, descriptor@24 — plus our context word @32.
    private const int BlockIsGlobal = 1 << 28;
    private static readonly Stack<IntPtr> _freeBlocks = new();
    private static IntPtr _globalBlockIsa, _ctxBlockDesc;

    /// <summary>A block literal for ONE native call, carrying <paramref name="ctx"/> at +32 for its callback (read it back with
    /// <see cref="BlockContext"/>). Flagged global, so the runtime never copies or frees it (Block_copy hands back the same pointer);
    /// once its callback has run it goes back to a free list with <see cref="RecycleBlock"/> — never freed, so a late _Block_release
    /// on it still reads valid memory.</summary>
    internal static unsafe IntPtr ContextBlock(void* invoke, IntPtr ctx)
    {
        IntPtr blk;
        lock (_freeBlocks)
        {
            if (_globalBlockIsa == IntPtr.Zero)
            {
                _globalBlockIsa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
                _ctxBlockDesc = Marshal.AllocHGlobal(16);
                Marshal.WriteInt64(_ctxBlockDesc, 0, 0);  // reserved
                Marshal.WriteInt64(_ctxBlockDesc, 8, 40); // sizeof literal
            }
            blk = _freeBlocks.Count > 0 ? _freeBlocks.Pop() : Marshal.AllocHGlobal(40);
        }
        Marshal.WriteIntPtr(blk, 0, _globalBlockIsa);
        Marshal.WriteInt32(blk, 8, BlockIsGlobal);
        Marshal.WriteInt32(blk, 12, 0);
        Marshal.WriteIntPtr(blk, 16, (IntPtr)invoke);
        Marshal.WriteIntPtr(blk, 24, _ctxBlockDesc);
        Marshal.WriteIntPtr(blk, 32, ctx);
        return blk;
    }

    internal static IntPtr BlockContext(IntPtr block) => Marshal.ReadIntPtr(block, 32);

    internal static void RecycleBlock(IntPtr block)
    {
        lock (_freeBlocks) _freeBlocks.Push(block);
    }

    private sealed class BlockCall
    {
        public readonly TaskCompletionSource<IntPtr> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IntPtr[] Keep = [];
    }

    /// <summary>Main thread. Starts a native call that takes a completion block (<paramref name="start"/> is handed the block) and completes
    /// with the block's object argument — retained, the caller releases it — or zero for a block without one (<paramref name="objectArg"/>
    /// false). The <paramref name="keepAlive"/> objects (the store the call works on, ...) are retained until the block has run, so
    /// closing a tab mid-call cannot free them under it. The block must be called exactly once, as completion handlers are.</summary>
    internal static unsafe Task<IntPtr> CallWithBlock(bool objectArg, Action<IntPtr> start, params IntPtr[] keepAlive)
    {
        var st = new BlockCall { Keep = keepAlive.Where(k => k != IntPtr.Zero).ToArray() };
        foreach (var k in st.Keep) Send(k, Sel("retain"));
        var block = objectArg
            ? ContextBlock((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&ObjBlockDone, GCHandle.ToIntPtr(GCHandle.Alloc(st)))
            : ContextBlock((delegate* unmanaged[Cdecl]<IntPtr, void>)&VoidBlockDone, GCHandle.ToIntPtr(GCHandle.Alloc(st)));
        start(block);
        return st.Tcs.Task;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void ObjBlockDone(IntPtr block, IntPtr obj) => BlockDone(block, obj);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void VoidBlockDone(IntPtr block) => BlockDone(block, IntPtr.Zero);

    private static void BlockDone(IntPtr block, IntPtr obj)
    {
        try
        {
            var h = GCHandle.FromIntPtr(BlockContext(block));
            var st = (BlockCall)h.Target!;
            h.Free();
            RecycleBlock(block);
            if (obj != IntPtr.Zero) Send(obj, Sel("retain"));
            foreach (var k in st.Keep) Send(k, Sel("release"));
            st.Tcs.TrySetResult(obj);
        }
        catch { /* never let an exception unwind into the caller's native frames */ }
    }
}

