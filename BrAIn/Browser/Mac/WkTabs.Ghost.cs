using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// Ghost mode with "Keep my cookies &amp; logins": the tabs get their own ephemeral website data
/// store (like a private tab), but it is first filled with a copy of the cookies in the normal
/// store, so the user's signed-in sites open signed in. The copy only goes one way — whatever the
/// ghost tabs set afterwards (new logins, trackers, logouts) lives in memory and is dropped with
/// the last ghost tab; the real store is never written to. Only cookies are copied; sites that
/// keep their sign-in in localStorage / IndexedDB open signed out.
///
/// getAllCookies: / setCookie:completionHandler: take ObjC blocks (see <see cref="ObjC.ContextBlock"/>). Each copy has its own
/// state: the caller only waits a few seconds for a copy, so a new one may start while the last one's completions are still
/// arriving. The copy retains the ghost store (and its cookie store) until its last completion has run: closing the last ghost
/// tab mid-copy releases the store, and the remaining setCookie calls must not write into freed memory.
/// </summary>
internal static partial class WkTabs
{
    private static IntPtr _ghostStore;          // the seeded ephemeral store; zero until the first ghost tab asks

    private sealed class Seed
    {
        public IntPtr Ds, Dst;                  // the ghost data store and its cookie store, retained for the whole copy
        public IntPtr Block;                    // the setCookie completion block shared by every cookie of this copy
        public int Left;                        // setCookie calls still to complete
        public readonly TaskCompletionSource Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Main thread. Ends a copy: lets go of the stores, finishes the task.</summary>
    private static void SeedDone(Seed st)
    {
        if (st.Block != IntPtr.Zero) { ObjC.RecycleBlock(st.Block); st.Block = IntPtr.Zero; }
        if (st.Dst != IntPtr.Zero) { ObjC.Send(st.Dst, ObjC.Sel("release")); st.Dst = IntPtr.Zero; }
        if (st.Ds != IntPtr.Zero) { ObjC.Send(st.Ds, ObjC.Sel("release")); st.Ds = IntPtr.Zero; }
        st.Tcs.TrySetResult();
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe void GotCookiesImp(IntPtr block, IntPtr cookies)
    {
        var h = GCHandle.FromIntPtr(ObjC.BlockContext(block));
        ObjC.RecycleBlock(block);
        if (h.Target is not Seed st) return;
        int n;
        try { n = cookies == IntPtr.Zero ? 0 : (int)ObjC.ArrayCount(cookies); }
        catch { n = 0; }
        if (n == 0) { h.Free(); SeedDone(st); return; }
        st.Left = n;
        // the handle now belongs to the setCookie completions: the last one frees it
        st.Block = ObjC.ContextBlock((delegate* unmanaged[Cdecl]<IntPtr, void>)&CookieSetImp, GCHandle.ToIntPtr(h));
        for (var i = 0; i < n; i++)
            ObjC.Send(st.Dst, ObjC.Sel("setCookie:completionHandler:"), ObjC.ArrayAt(cookies, i), st.Block);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CookieSetImp(IntPtr block)
    {
        try
        {
            var h = GCHandle.FromIntPtr(ObjC.BlockContext(block));
            if (h.Target is not Seed st || --st.Left > 0) return; // completions arrive on the main thread, one at a time
            h.Free();
            SeedDone(st);
        }
        catch { }
    }

    private const int BlockIsGlobal = 1 << 28;

    /// <summary>A context-free global block literal that lives forever (WkLaunch keeps one).</summary>
    internal static unsafe IntPtr GlobalBlock(void* invoke)
    {
        var lib = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
        var isa = NativeLibrary.GetExport(lib, "_NSConcreteGlobalBlock");
        var desc = Marshal.AllocHGlobal(16);
        Marshal.WriteInt64(desc, 0, 0);   // reserved
        Marshal.WriteInt64(desc, 8, 32);  // sizeof literal
        var blk = Marshal.AllocHGlobal(32);
        Marshal.WriteIntPtr(blk, 0, isa);
        Marshal.WriteInt32(blk, 8, BlockIsGlobal);
        Marshal.WriteInt32(blk, 12, 0);
        Marshal.WriteIntPtr(blk, 16, (IntPtr)invoke);
        Marshal.WriteIntPtr(blk, 24, desc);
        return blk;
    }

    /// <summary>True while the seeded ghost store exists (it lives until the last ghost tab closes).</summary>
    internal static bool HasGhostStore => _ghostStore != IntPtr.Zero;

    /// <summary>Main thread. The data store normal tabs use: the bootstrap view's (every tab copies its configuration), or
    /// WebKit's default persistent store. Cookie imports always go here, never into a private tab's store.</summary>
    internal static IntPtr NormalDataStore()
    {
        var cfg = _boot == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(_boot, ObjC.Sel("configuration"));
        var ds = cfg == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(cfg, ObjC.Sel("websiteDataStore"));
        if (ds != IntPtr.Zero && ObjC.SendBoolRet(ds, ObjC.Sel("isPersistent")) != 0) return ds;
        return ObjC.Send(ObjC.GetClass("WKWebsiteDataStore"), ObjC.Sel("defaultDataStore"));
    }

    /// <summary>Main thread. Creates the ghost store and starts copying the normal store's cookies
    /// into it; the task completes once they are all in (or at once when there is nothing to copy,
    /// or the store already exists). The caller serializes calls and bounds the wait.</summary>
    internal static unsafe Task SeedGhostStore()
    {
        if (_ghostStore != IntPtr.Zero || _boot == IntPtr.Zero) return Task.CompletedTask;
        var ds = ObjC.Send(ObjC.GetClass("WKWebsiteDataStore"), ObjC.Sel("nonPersistentDataStore"));
        if (ds == IntPtr.Zero) return Task.CompletedTask;
        ObjC.Send(ds, ObjC.Sel("retain"));
        _ghostStore = ds;

        var cfg = ObjC.Send(_boot, ObjC.Sel("configuration"));
        var real = cfg == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(cfg, ObjC.Sel("websiteDataStore"));
        var src = real == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(real, ObjC.Sel("httpCookieStore"));
        var dst = ObjC.Send(ds, ObjC.Sel("httpCookieStore"));
        if (src == IntPtr.Zero || dst == IntPtr.Zero) return Task.CompletedTask; // the store works, it just starts empty

        var st = new Seed { Ds = ObjC.Send(ds, ObjC.Sel("retain")), Dst = ObjC.Send(dst, ObjC.Sel("retain")) };
        var got = ObjC.ContextBlock((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&GotCookiesImp, GCHandle.ToIntPtr(GCHandle.Alloc(st)));
        ObjC.Send(src, ObjC.Sel("getAllCookies:"), got);
        return st.Tcs.Task;
    }
}
