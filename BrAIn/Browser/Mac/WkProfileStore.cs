using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BrAIn.Browser.Mac;

/// <summary>
/// macOS: the sign-ins and site data of a profile other than the main one (<see cref="Profiles"/>). WebKit keeps them in a persistent
/// store named by the profile's UUID (WKWebsiteDataStore dataStoreForIdentifier:, macOS 14+); every normal tab of that profile's
/// window uses it (<see cref="WkTabs.ProfileStore"/>), and so do cookie imports and the cookie tools (<see cref="WkTabs.NormalDataStore"/>).
/// The main profile keeps WebKit's default store, so nobody who used BrAIn before profiles loses a sign-in. All calls: main thread.
/// </summary>
internal static class WkProfileStore
{
    /// <summary>The profile's store, retained for the life of the process; zero on macOS 13 or when the id isn't a UUID.</summary>
    internal static IntPtr Open(string id)
    {
        var cls = ObjC.GetClass("WKWebsiteDataStore");
        if (cls == IntPtr.Zero || ObjC.SendBool(cls, ObjC.Sel("respondsToSelector:"), ObjC.Sel("dataStoreForIdentifier:")) == 0) return IntPtr.Zero;
        var uuid = NewUuid(id);
        if (uuid == IntPtr.Zero) return IntPtr.Zero;
        var ds = ObjC.Send(cls, ObjC.Sel("dataStoreForIdentifier:"), uuid);
        ObjC.Send(uuid, ObjC.Sel("release"));
        if (ds != IntPtr.Zero) ObjC.Send(ds, ObjC.Sel("retain"));
        return ds;
    }

    /// <summary>Deletes a profile's store (it must not be in use: its window is closed). done gets null, or why it could not.</summary>
    internal static unsafe void Remove(string id, Action<string?> done)
    {
        var cls = ObjC.GetClass("WKWebsiteDataStore");
        var sel = ObjC.Sel("removeDataStoreForIdentifier:completionHandler:");
        if (cls == IntPtr.Zero || ObjC.SendBool(cls, ObjC.Sel("respondsToSelector:"), sel) == 0) { done(null); return; }
        var uuid = NewUuid(id);
        if (uuid == IntPtr.Zero) { done(null); return; }
        var blk = ObjC.ContextBlock((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&RemovedImp, GCHandle.ToIntPtr(GCHandle.Alloc(done)));
        ObjC.Send(cls, sel, uuid, blk);
        ObjC.Send(uuid, ObjC.Sel("release"));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void RemovedImp(IntPtr block, IntPtr error)
    {
        try
        {
            var h = GCHandle.FromIntPtr(ObjC.BlockContext(block));
            ObjC.RecycleBlock(block);
            var done = h.Target as Action<string?>;
            h.Free();
            string? why = null;
            if (error != IntPtr.Zero)
                why = ObjC.NsStringToString(ObjC.Send(error, ObjC.Sel("localizedDescription"))) ?? "unknown error";
            done?.Invoke(why);
        }
        catch { }
    }

    private static IntPtr NewUuid(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) return IntPtr.Zero;
        var alloc = ObjC.Send(ObjC.GetClass("NSUUID"), ObjC.Sel("alloc"));
        return ObjC.Send(alloc, ObjC.Sel("initWithUUIDString:"), ObjC.NsString(id)); // +1, nil for a malformed string
    }
}
