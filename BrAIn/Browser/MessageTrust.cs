namespace BrAIn.Browser;

/// <summary>
/// Which host commands a message may trigger, depending on who sent it.
///
/// The model, in layers (macOS and Linux; each layer assumes the one above it can fail):
///  1. AUTHENTICATION (ViewAuth, WkTabs.ShimFor): chrome.js and brain.js run inside every web page, in the page's own JavaScript world.
///     Every message they send carries a per-view secret held in a closure the page cannot reach, and the host drops any page-view message
///     without it before this class is asked. So a page's own script cannot send a command at all, however it tries (window.external,
///     the native message handler, an iframe's copy of it). chrome.js also ignores input events a page fabricated (isTrusted).
///  2. FEED (PageFeed): a page can still WATCH what is pushed into its own world (poisoned built-ins), so a web page's view is only ever pushed
///     what a page has business with: no browsing history, bookmarks, other tabs, downloads. The toolbar lives in its own view in split mode.
///  3. COMMANDS (here): for what gets past (1) — the user's real clicks and keys, and BrAIn's own pages — the tiers below. Commands that only
///     BrAIn's own pages (history, passwords, flows, import) ever send are accepted only while one of those pages is showing; the approval and
///     seatbelt commands must come from the separate toolbar view when there is one (no web page runs there).
///  4. EFFECTS: whatever a command does host-side is limited to what a page could do itself (DevTools' edit-and-resend: the inspected site only,
///     never a local-network address; cookies: the inspected site's, HttpOnly values hidden).
/// The non-split modes (--no-split; Windows when a toolbar view can't be made) keep the toolbar INSIDE the page, so layers 1 and 2 cannot
/// separate the page from the toolbar there: only layer 4 applies.
/// </summary>
internal static class MessageTrust
{
    private static readonly HashSet<string> InternalOnly = new(StringComparer.Ordinal)
    {
        "actclear", "actget",
        "flowapprove", "flowdel", "flowdraft", "flowget", "flowreject", "flowrun", "flowsave",
        "histclear", "histdel", "histget",
        "importgo", "importscan",
        "aiget", "aiadd", "aiset",
        "profget", "profadd", "profset", "profdel",
        "wtget", "wtset", "wtdel", "wtnow",
        "keyset", "keyreset",
        "olclear", "olget", "olsend", "olset", "olstop",
        "pwdel", "pwget", "pwreveal", "pwcopy",
        "apiget", "apisave", "apiapprove", "apidel", "apisite", "apisetlearn", "apisitedel", "apicleardrafts", "apiexport",
        "usget", "ussave", "usdel", "ustoggle", "usrun", "ustest", "usexclude", "usclrerr",
    };

    private static readonly HashSet<string> BarOnly = new(StringComparer.Ordinal) { "askok", "beltmode", "uploadreset", "agcancel", "handoff", "olside", "updateapply", "updatecancel", "ghostlogins", "apilearn", "qcset", "qcreset", "qcpop", "permforget", "fullctl", 
        "hpstart", "hpcopy", "hpallow", "hpdeny", "hpgive", "hpkeep", "hptake", "hptab", "hpstop", "hpcur" };

    // The toolbar and BrAIn's own pages: history search (the new-tab search box), opening a profile, and the settings and
    // downloads commands a web page has no business sending (search engine, toolbar layout, agent pause, site-script mute,
    // the downloads list and opening a downloaded file).
    private static readonly HashSet<string> BarOrInternal = new(StringComparer.Ordinal)
    {
        "histq", "profopen", "se", "tbset", "agtoggle", "usmute", "dllist", "dlopen", "dlreveal", "dlcancel", "dlclear", "wtseen", "wtopen",
    };

    /// <summary>Each internal-only command belongs to the BrAIn page that uses it: the passwords page's commands are refused from the
    /// help page, so a script that gets into one of BrAIn's pages (an agent's, say) can't reach another page's data from there.</summary>
    private static readonly (string Prefix, string[] Pages)[] OwnPages =
    {
        ("pw", new[] { "about:passwords" }),
        ("flow", new[] { "about:flows" }), ("act", new[] { "about:flows" }),
        ("hist", new[] { "about:history" }),
        ("import", new[] { "about:import" }),
        ("ai", new[] { "about:newtab" }),
        ("prof", new[] { "about:profiles" }),
        ("key", new[] { "about:shortcuts" }),
        ("ol", new[] { "about:ollama" }),
        ("api", new[] { "about:apis" }),
        ("us", new[] { "about:personality" }),
        ("wt", new[] { "about:watches" }),
    };

    /// <summary>Commands that only a person may trigger, never a page on its own: they are accepted only while there has just been real
    /// keyboard or mouse input (UserInput.Recent). From a web page: reading the clipboard, filling in a remembered e-mail or user name
    /// (other sites' too), Rewind's settings,
    /// starting a recording. (Filling a saved password already waits for Touch ID or the account password.) From BrAIn's own pages:
    /// approving what an agent drafted (flows, site APIs, switching a site script on) and revealing or deleting a saved password. An AI
    /// agent's clicks are synthetic, so an agent can use BrAIn's pages but can't approve its own work.</summary>
    private static readonly HashSet<string> PersonOnlyFromPage = new(StringComparer.Ordinal)
    {
        "clipread", "pwidentpick", "pastego", "rwcfg", "rwtoggle", "rwclear", "recstart", "rwlist", "rwget", "rwsearch", "wtadd",
    };
    private static readonly HashSet<string> PersonOnlyFromInternal = new(StringComparer.Ordinal)
    {
        "flowapprove", "apiapprove", "ustoggle", "pwreveal", "pwcopy", "pwdel",
    };

    /// <summary>...and these even from the toolbar's own view: making a help link, letting someone in, giving them control, taking them
    /// to another tab. Stopping never needs anything.</summary>
    private static readonly HashSet<string> PersonOnlyFromBar = new(StringComparer.Ordinal) { "hpstart", "hpallow", "hpgive", "hptab" };

    public static bool NeedsPerson(string verb, string arg, bool fromBar, bool fromInternal)
    {
        if (fromBar) return PersonOnlyFromBar.Contains(verb);
        if (!fromInternal) return PersonOnlyFromPage.Contains(verb);
        if (verb == "ustoggle") return arg.EndsWith(":1", StringComparison.Ordinal); // switching a script OFF is anyone's call
        // Saving a site script turned on ("Approve & turn on", Save on a script that is on, installing a template) puts code on
        // pages: the person's call. Saving one that stays off is an edit like any other.
        if (verb == "ussave") return SavesEnabled(arg);
        return PersonOnlyFromInternal.Contains(verb);
    }

    private static bool SavesEnabled(string json)
    {
        try
        {
            using var d = System.Text.Json.JsonDocument.Parse(json);
            return d.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !d.RootElement.TryGetProperty("enabled", out var e) || e.ValueKind != System.Text.Json.JsonValueKind.False;
        }
        catch { return true; }
    }

    /// <summary>What the page is told when <see cref="NeedsPerson"/> refused a command, so the click isn't silently lost.</summary>
    public const string PersonRefusal = "This needs your own click (an AI agent or a page script can't do it).";

    private static readonly HashSet<string> InternalUrls = new(StringComparer.Ordinal)
    {
        "about:newtab", "about:help", "about:shortcuts", "about:history", "about:import", "about:passwords", "about:flows", "about:personality", "about:roadmap", "about:ollama", "about:apis", "about:profiles", "about:watches",
    };

    public static bool IsInternalUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        var i = url.IndexOfAny(new[] { '#', '?' });
        return InternalUrls.Contains(i < 0 ? url : url[..i]);
    }

    /// <summary>Is <paramref name="url"/> the page an internal-only command belongs to?</summary>
    private static bool OwnPage(string verb, string? url)
    {
        if (!IsInternalUrl(url)) return false;
        var i = url!.IndexOfAny(new[] { '#', '?' });
        var page = i < 0 ? url : url[..i];
        foreach (var (prefix, pages) in OwnPages)
            if (verb.StartsWith(prefix, StringComparison.Ordinal)) return Array.IndexOf(pages, page) >= 0;
        return true;
    }

    /// <param name="fromBar">The message came from the toolbar view (a BrAIn-only document).</param>
    /// <param name="splitOn">A separate toolbar view exists, so toolbar-only commands can be told apart.</param>
    /// <param name="senderUrl">The address of the document that sent it (the tab's current URL).</param>
    /// <param name="ownDoc">Whether the sending document proved it is one BrAIn rendered itself (it carried the per-launch internal
    /// mark, see BrowserController.InjectBootState); null where the platform can't tell (Windows), and then the address decides alone.</param>
    public static bool Allowed(string verb, bool fromBar, bool splitOn, string? senderUrl, bool? ownDoc = null)
    {
        if (fromBar) return true;
        var internalDoc = ownDoc != false && IsInternalUrl(senderUrl);
        if (InternalOnly.Contains(verb)) return internalDoc && OwnPage(verb, senderUrl);
        if (splitOn && BarOnly.Contains(verb)) return false;
        if (splitOn && BarOrInternal.Contains(verb)) return internalDoc;
        return true;
    }
}
