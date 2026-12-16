using System.Collections.Concurrent;
using Photino.NET;

namespace BrAIn.Browser;

/// <summary>
/// One browser tab. In per-tab mode (macOS split mode, Windows WebView2) it owns a
/// live view and switching tabs just shows another view; otherwise it is a logical
/// entry and all tabs share the single main window's webview (Photino embeds exactly
/// one webview per window) — switching tabs then navigates the window to that URL.
/// </summary>
public sealed class BrowserTab
{
    public required Guid Id { get; init; }
    public required PhotinoWindow Window { get; set; }
    public bool IsMain { get; init; }

    /// <summary>Driver once the platform channel is attached; null until ready.</summary>
    public IBrowserDriver? Driver { get; set; }

    /// <summary>Windows/CDP: the DevTools target id this tab is bound to.</summary>
    public string? TargetId { get; set; }

    /// <summary>macOS: NSWindow windowNumber used to relocate the WKWebView.</summary>
    public long MacWindowNumber { get; set; }

    /// <summary>macOS per-tab mode: this tab's own WKWebView (never shared).
    /// Zero until the view is created; zero again once the tab is closed.</summary>
    public IntPtr NativeView { get; set; }

    /// <summary>The view is showing a page BrAIn rendered itself (about:history, about:passwords...), as far as the host knows: set when
    /// the host loads one, cleared the moment that document reports it is going away (brain.js pagehide beacon) or anything else loads.
    /// Pushes meant for BrAIn's pages (whole history, bookmarks) need it, so a document that replaced one of them can't receive them.</summary>
    public bool InternalDoc { get; set; }

    /// <summary>The page view as one number, whatever the system: the web view (macOS, Linux) or the window it is in (Windows per-tab views).
    /// Zero: there is none of its own. For what is drawn over a page and for "Get help".</summary>
    internal IntPtr ViewId => NativeView != IntPtr.Zero ? NativeView : WinView is Win.WinTabs.View { Closed: false } v ? v.Hwnd : IntPtr.Zero;

    /// <summary>DevTools network recorder: the newest document of this tab it has reported (older ones are history).</summary>
    public string? NetDoc { get; set; }

    /// <summary>Windows per-tab mode: this tab's own WebView2 view (Browser/Win/WinTabs.cs).
    /// Null until created, and again after the view is evicted to save memory.</summary>
    public object? WinView { get; set; }

    /// <summary>Windows per-tab mode: unique marker put in the view's first URL so the
    /// CDP driver can bind to exactly this page target.</summary>
    public string? BindMarker { get; set; }

    /// <summary>Windows per-tab mode: the view was destroyed to cap memory; it is rebuilt
    /// and reloaded to <see cref="LastUrl"/> the next time the tab is shown or driven.</summary>
    public bool Evicted { get; set; }

    /// <summary>Windows per-tab mode: last time the tab was shown (LRU eviction order).</summary>
    public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Per-tab mode: the tab currently has a live view (macOS WKWebView or Windows WebView2).</summary>
    public bool HasView => NativeView != IntPtr.Zero || WinView is not null;

    /// <summary>Per-tab mode: a page load is in flight in this tab's view.</summary>
    public volatile bool Loading;
    /// <summary>Second loading stage: the server has answered and content is arriving
    /// (false while still connecting / waiting for the first response).</summary>
    public volatile bool Receiving;

    /// <summary>Per-tab mode: this tab's view can go back / forward.</summary>
    public bool CanBack { get; set; }
    public bool CanFwd { get; set; }

    /// <summary>Set while a child window is being created; used to bind it to
    /// the automation channel (CDP target / WKWebView) once it appears.</summary>
    public TaskCompletionSource Bound { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string LastUrl { get; set; } = "about:blank";
    public string? LastTitle { get; set; }
    public string? LastIcon { get; set; }

    /// <summary>Last reported window scroll position — logical tabs reload on
    /// switch, so we restore it after load like a real browser's reload does.</summary>
    public int? ScrollX { get; set; }
    public int? ScrollY { get; set; }

    /// <summary>Private tab: no history, never joins the reopen stack or the
    /// persisted session, and its site data is wiped on close.</summary>
    public bool IsPrivate { get; set; }

    /// <summary>Opened in Ghost mode with "Keep my cookies &amp; logins": still a private tab (no history,
    /// nothing saved), but its ephemeral site data starts as a copy of the user's cookies, so signed-in
    /// sites open signed in, and saved passwords may be autofilled. Nothing flows back to the real profile.</summary>
    public bool GhostLogins { get; set; }

    /// <summary>Belongs to the Ghost session: opened while Ghost mode was on, or a tab that was already
    /// open and got moved into it. While Ghost mode is on its site data follows the "Stay logged in"
    /// switch (empty and logged out, or a copy of the user's cookies). Tabs the user opened as Private
    /// themselves are not part of it.</summary>
    public bool InGhost { get; set; }

    /// <summary>Picture-in-picture, as the tab's own page reports it: 0 no video, 1 a video that can float,
    /// 2 floating now. macOS split mode draws the PiP button in the toolbar view, which cannot see the page's
    /// videos itself.</summary>
    public volatile int PipState;

    /// <summary>A normal tab that was open when Ghost mode went on: where it was. It is logged out
    /// (moved to an empty private store) the first time it is shown or driven; turning Ghost mode off
    /// puts it back exactly here, so nothing browsed in between reaches history or the session file.</summary>
    public GhostOrigin? GhostFrom { get; set; }

    public sealed class GhostOrigin
    {
        public string Url = "";
        public string? Title, Icon;
        public int? ScrollX, ScrollY;
        /// <summary>The tab already has its ghost view (the original view is gone).</summary>
        public bool Moved;
    }

    /// <summary>Pinned tab: compact icon-only pill pinned to the strip's left
    /// edge; immune to close/middle-click until unpinned.</summary>
    public bool IsPinned { get; set; }

    /// <summary>User muted this tab. Applies whenever the tab owns the live
    /// document, so it survives navigation and tab switches.</summary>
    public bool IsMuted { get; set; }

    /// <summary>Tab's document is currently producing sound (only ever true
    /// for the document owner — logical tabs unload when switched away).</summary>
    public bool IsAudible { get; set; }

    /// <summary>Quick controls set for this tab only (id → on/off). They win over the
    /// site and everywhere values and go away with the tab. Guarded by the controller's lock.</summary>
    public Dictionary<string, bool> Qc { get; } = new();

    /// <summary>Pop-ups blocked in the current document, and the last one's address
    /// (the quick-controls panel offers to open it).</summary>
    public int PopupsBlocked { get; set; }
    public string? LastBlockedPopup { get; set; }
    /// <summary>Opener address and time of the last blocked pop-up (tells which document it belongs to).</summary>
    public string? PopupOpener { get; set; }
    public long PopupAt { get; set; }

    public bool IsClosed { get; set; }

    public override string ToString() => $"{Id.ToString()[..8]} {(IsMain ? "(main) " : "")}{LastTitle ?? "?"} <{LastUrl}>";
}

/// <summary>Tracks all tabs and which one tool calls target.</summary>
public sealed class BrowserTabRegistry
{
    private readonly ConcurrentDictionary<Guid, BrowserTab> _tabs = new();
    // ConcurrentDictionary enumeration order isn't guaranteed — keep an
    // explicit strip order so tabs render where the user put them.
    private readonly List<Guid> _order = new();
    private readonly object _orderLock = new();
    private Guid _activeId;

    public IReadOnlyList<BrowserTab> All
    {
        get
        {
            var list = new List<BrowserTab>(_tabs.Count);
            lock (_orderLock)
                foreach (var id in _order)
                    if (_tabs.TryGetValue(id, out var t)) list.Add(t);
            if (list.Count != _tabs.Count) // anything untracked goes last
                foreach (var t in _tabs.Values)
                    if (!list.Contains(t)) list.Add(t);
            return list;
        }
    }

    /// <summary>Move a tab to a new position in the strip order.</summary>
    public bool Move(Guid id, int index)
    {
        lock (_orderLock)
        {
            var cur = _order.IndexOf(id);
            if (cur < 0) return false;
            index = Math.Clamp(index, 0, _order.Count - 1);
            if (index == cur) return false;
            _order.RemoveAt(cur);
            _order.Insert(index, id);
            return true;
        }
    }

    public int IndexOf(Guid id)
    {
        lock (_orderLock) return _order.IndexOf(id);
    }

    /// <summary>Pinned tabs cluster at the strip's left edge.</summary>
    public int PinnedCount
    {
        get
        {
            lock (_orderLock)
                return _order.Count(id => _tabs.TryGetValue(id, out var t) && t.IsPinned);
        }
    }

    public BrowserTab? Active =>
        _tabs.TryGetValue(_activeId, out var t) ? t : All.FirstOrDefault();

    /// <summary>The explicitly activated tab — no first-tab fallback (that
    /// fallback made a just-closed active tab look like tab 0 was active).</summary>
    public BrowserTab? ActiveExact => _tabs.TryGetValue(_activeId, out var t) ? t : null;

    public BrowserTab? Main => _tabs.Values.FirstOrDefault(t => t.IsMain);

    /// <summary>New tabs slot in right after the active one, like a real browser.</summary>
    public void Add(BrowserTab tab)
    {
        _tabs[tab.Id] = tab;
        lock (_orderLock)
        {
            var ai = _order.IndexOf(_activeId);
            _order.Insert(ai < 0 ? _order.Count : ai + 1, tab.Id);
        }
        if (_tabs.Count == 1) _activeId = tab.Id;
    }

    public bool Activate(Guid id)
    {
        if (!_tabs.TryGetValue(id, out var tab) || tab.IsClosed) return false;
        _activeId = id;
        return true;
    }

    public bool Remove(Guid id)
    {
        lock (_orderLock) _order.Remove(id);
        if (_activeId == id) _activeId = Guid.Empty;
        return _tabs.TryRemove(id, out _);
    }

    public BrowserTab? Find(Guid id) => _tabs.TryGetValue(id, out var t) ? t : null;

    public BrowserTab? FindByPrefix(string idOrPrefix)
    {
        if (string.IsNullOrEmpty(idOrPrefix)) return null;
        return Guid.TryParse(idOrPrefix, out var g) ? Find(g)
            : All.FirstOrDefault(t => t.Id.ToString().StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase));
    }
}
