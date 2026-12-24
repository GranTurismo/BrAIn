using System.Text.Json;

namespace BrAIn.Browser;

/// <summary>
/// Profiles in the window (see <see cref="Profiles"/>): about:profiles (create, rename, recolour, open, delete), the ⋮ menu's profile
/// list, the accent colour and the window title. Commands: profget / profadd / profset / profdel are internal-only (MessageTrust);
/// profopen also comes from the toolbar's menu. The page gets b:104 {cur, list:[{id, name, hue, main, cur, open}], err, msg, ok}; that
/// push is not in PageFeed's list, and the profile fields of the chrome state (pf, pfs) are dropped for web pages.
/// </summary>
public sealed partial class BrowserController
{
    /// <summary>Another profile's window asked this one to come to the front (control socket "front").</summary>
    internal string BringToFront()
    {
        var t = Tabs.Active ?? Tabs.All.FirstOrDefault(x => !x.IsClosed);
        if (t is null) return "{\"ok\":false}";
        // Windows: it may be in the tray (BrowserController.Tray.cs); that also raises it
        if (IsWindows) { _ = Task.Run(() => ShowFromTray(activate: true)); return "{\"ok\":true}"; }
        _ = RaiseWindowAsync(t);
        return "{\"ok\":true}";
    }

    /// <summary>macOS, at startup on the main thread: a profile other than the main one gets its own sign-in store, and its Dock icon
    /// says which profile it is. Without the store its pages would use the main profile's sign-ins, so it does not run at all.</summary>
    private void InitMacProfile()
    {
        if (Profiles.Current.IsMain) return;
        Mac.WkTabs.ProfileStore = Mac.WkProfileStore.Open(Profiles.Current.Id);
        if (Mac.WkTabs.ProfileStore == IntPtr.Zero)
        {
            Log("profiles: the sign-in store of " + Profiles.Current.Name + " could not be opened; this window closes instead of using the main profile's");
            Environment.Exit(3);
        }
        Log("profiles: " + Profiles.Current.Name + " uses its own sign-in store");
        try
        {
            var app = Mac.ObjC.Send(Mac.ObjC.GetClass("NSApplication"), Mac.ObjC.Sel("sharedApplication"));
            var tile = Mac.ObjC.Send(app, Mac.ObjC.Sel("dockTile"));
            var label = Profiles.Current.Name.Length > 14 ? Profiles.Current.Name[..13] + "…" : Profiles.Current.Name;
            Mac.ObjC.Send(tile, Mac.ObjC.Sel("setBadgeLabel:"), Mac.ObjC.NsString(label));
        }
        catch { }
    }

    /// <summary>"Title — BrAIn", with the profile's name once there is more than one profile.</summary>
    private static string AppTitle => Profiles.List().Count > 1 ? "BrAIn · " + Profiles.Current.Name : "BrAIn";

    // ---------------- about:profiles ----------------

    private string BuildProfilesHtml() => Assets.ProfilesHtml.Replace("__BRAIN_PROF_JSON__", ProfilesJson(null, null, false).Replace("<", "\\u003c"));

    private static string ProfilesJson(string? err, string? msg, bool ok)
    {
        var cur = Profiles.Current.Id;
        var list = Profiles.List();
        return JsonSerializer.Serialize(new
        {
            b = 104,
            cur,
            supported = Profiles.Supported,
            hues = Profiles.Hues,
            err,
            msg,
            ok,
            list = list.Select(p => new
            {
                id = p.Id, name = p.Name, hue = p.Hue, main = p.IsMain, cur = p.Id == cur,
                open = p.Id == cur || Profiles.IsRunning(p.Id) is not null,
            }).ToArray(),
        });
    }

    private void PushProfiles(BrowserTab tab, string? err = null, string? msg = null, bool ok = false)
    {
        var json = ProfilesJson(err, msg, ok);
        try { InvokeOnUi(() => { if (!tab.IsClosed) SendUi(tab, json); }); }
        catch { /* window mid-close */ }
    }

    /// <summary>One command from about:profiles or the ⋮ menu. Runs off the UI thread: opening a window and asking the others
    /// whether they are open can take a moment.</summary>
    private void ProfileVerb(BrowserTab tab, string verb, string arg) => _ = Task.Run(() =>
    {
        try
        {
            switch (verb)
            {
                case "profget":
                    PushProfiles(tab);
                    break;
                case "profopen":
                    {
                        var err = Profiles.Open(arg);
                        if (err is not null) Log("profiles: " + err);
                        if (tab.LastUrl?.StartsWith("about:profiles", StringComparison.Ordinal) == true)
                            PushProfiles(tab, err, err is null && arg != Profiles.Current.Id ? "Opening " + Profiles.Find(arg)?.Name + "…" : null);
                        break;
                    }
                case "profadd":
                    {
                        var (name, hue, _) = ReadProfileArg(arg);
                        var (p, err) = Profiles.Create(name, hue ?? Profiles.Hues[Profiles.List().Count % Profiles.Hues.Length]);
                        if (p is not null) err = Profiles.Open(p.Id);
                        PushProfiles(tab, err, p is null ? null : $"{p.Name} is ready and opens in its own window.", ok: p is not null);
                        AfterProfilesChanged();
                        TellOtherWindows();
                        break;
                    }
                case "profset":
                    {
                        var (name, hue, id) = ReadProfileArg(arg);
                        var err = id is null ? "Which profile?" : Profiles.Update(id, name, hue);
                        PushProfiles(tab, err);
                        AfterProfilesChanged();
                        TellOtherWindows();
                        break;
                    }
                case "profdel":
                    {
                        var name = Profiles.Find(arg)?.Name;
                        var err = Profiles.Delete(arg);
                        if (err is null && IsMac)
                            InvokeOnUi(() => Mac.WkProfileStore.Remove(arg, why => { if (why is not null) Log("profiles: removing the sign-in store: " + why); }));
                        PushProfiles(tab, err, err is null ? $"{name} and everything it kept were deleted." : null);
                        AfterProfilesChanged();
                        TellOtherWindows();
                        break;
                    }
            }
        }
        catch (Exception ex)
        {
            Log("profiles: " + ex.Message);
            PushProfiles(tab, "Something went wrong: " + ex.Message);
        }
    });

    private static (string? Name, int? Hue, string? Id) ReadProfileArg(string arg)
    {
        try
        {
            var root = JsonDocument.Parse(arg).RootElement;
            string? S(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? hue = root.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var hv) ? hv : null;
            return (S("n"), hue, S("i"));
        }
        catch { return (null, null, null); }
    }

    /// <summary>The control socket's "reprofile": another profile's window changed the list (a name, a colour, one added or
    /// deleted). This window's toolbar, title and about:profiles follow at once instead of at their next refresh.</summary>
    internal string ProfilesChangedElsewhere()
    {
        AfterProfilesChanged();
        // about:profiles asks every other window whether it is open: not while the asking window waits for this reply
        _ = Task.Run(() =>
        {
            foreach (var t in Tabs.All.ToArray())
                if (!t.IsClosed && t.LastUrl?.StartsWith("about:profiles", StringComparison.Ordinal) == true) PushProfiles(t);
        });
        return "{\"ok\":true}";
    }

    /// <summary>Tell the other open profiles' windows that the list changed. Windows has no control socket: there the other
    /// windows catch up at their next toolbar refresh, and about:profiles asks again whenever it is shown.</summary>
    private static void TellOtherWindows()
    {
        if (OperatingSystem.IsWindows()) return;
        var me = Profiles.Current.Id;
        foreach (var p in Profiles.List())
        {
            if (p.Id == me) continue;
            try { Cli.ControlClient.Ask("reprofile", TimeSpan.FromSeconds(2), Cli.ControlPaths.Socket(Profiles.DirOf(p.Id))); }
            catch { /* not open */ }
        }
    }

    /// <summary>A name or colour changed: the toolbar, the window title and the open about:pages follow.</summary>
    private void AfterProfilesChanged()
    {
        PushChromeStateAll();
        if (Tabs.Active is { IsClosed: false } t) SetWindowTitleFor(t);
    }

    /// <summary>The chrome state's profile fields: ph (this profile's accent hue), pf (this profile), pfs (all of them, for the menu).</summary>
    private static (int Hue, object Current, object All) ProfileState()
    {
        var cur = Profiles.Current;
        return (cur.Hue, new { i = cur.Id, n = cur.Name, h = cur.Hue },
            Profiles.List().Select(p => new { i = p.Id, n = p.Name, h = p.Hue }).ToArray());
    }
}
