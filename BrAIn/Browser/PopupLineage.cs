namespace BrAIn.Browser;

/// <summary>
/// Which tab a pop-up window (a sized window.open: sign-in, payment) came from. A pop-up is a web view of its own, not a tab,
/// so without this a link it opens became a normal tab and a camera/mic answer given in it was remembered, even when it was
/// opened from a private tab. Pop-ups of pop-ups lead back to the same tab, and "private" is decided when the pop-up is made,
/// so it holds even after that tab has closed. Any thread.
/// </summary>
internal static class PopupLineage
{
    private static readonly Dictionary<IntPtr, (IntPtr Opener, bool Private)> _of = new();

    internal static void Add(IntPtr popup, IntPtr opener, bool openerPrivate)
    {
        if (popup == IntPtr.Zero) return;
        lock (_of) _of[popup] = (opener, openerPrivate || (_of.TryGetValue(opener, out var o) && o.Private));
    }

    internal static void Remove(IntPtr popup) { lock (_of) _of.Remove(popup); }

    internal static bool IsPopup(IntPtr view) { lock (_of) return _of.ContainsKey(view); }

    internal static bool IsPrivate(IntPtr view) { lock (_of) return _of.TryGetValue(view, out var o) && o.Private; }

    /// <summary>The tab's own view the pop-up (or chain of them) came from; the view itself when it isn't a pop-up.</summary>
    internal static IntPtr Root(IntPtr view)
    {
        lock (_of)
            for (var i = 0; i < 16 && _of.TryGetValue(view, out var o) && o.Opener != IntPtr.Zero; i++) view = o.Opener;
        return view;
    }
}
