using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrAIn.Browser;

/// <summary>
/// Profiles: separate selves in one BrAIn. Each profile has its own sign-ins and site data (cookies, storage, cache), saved passwords,
/// history, bookmarks, session, site scripts, flows, site APIs, site permissions, settings (search engine, toolbar, shortcuts, quick
/// controls) and its own accent colour. A BrAIn process runs exactly one profile (<c>--profile &lt;name|id&gt;</c>, or BRAIN_PROFILE),
/// so every store simply lives in that profile's folder; another profile opens in a window (a process) of its own.
///
/// Layout (everything under BrAIn's data folder, <see cref="Root"/>):
///  - the main profile keeps the folder BrAIn always used, so nothing moves for anyone who had BrAIn before profiles;
///  - every other profile: <c>profiles/&lt;id&gt;/</c> with the same files, its own control socket (`brain --profile X …`) and its own
///    web engine data: macOS a WebKit data store of its own (WKWebsiteDataStore dataStoreForIdentifier, macOS 14+), Linux
///    <c>webkit/</c> in that folder plus a cache folder of its own, Windows <c>webview-data/</c> in that folder;
///  - the list: <c>profiles.json</c> (id, name, hue). Things that belong to the app rather than to a person stay in the root: the
///    updater, the `brain` command link, the AI-app choices (ai-connect.json).
/// Profile ids are UUIDs (WebKit names its stores by them); "main" is the main profile.
/// </summary>
internal static class Profiles
{
    internal const string MainId = "main";

    /// <summary>The accent colours a profile can have (the main profile starts with BrAIn's peach, 24). No violets: that band
    /// belongs to Private and Ghost mode.</summary>
    internal static readonly int[] Hues = [24, 212, 152, 322, 46, 172, 346, 196];

    internal sealed record Profile(string Id, string Name, int Hue)
    {
        public bool IsMain => Id == MainId;
    }

    internal static string Root => Path.Combine(OsPaths.LocalAppData(), "BrAIn");
    private static string ListPath => Path.Combine(Root, "profiles.json");

    private static readonly object _gate = new();
    private static Profile? _current;
    private static List<Profile>? _cache;
    private static DateTime _cacheStamp;

    /// <summary>The profile this process runs. and colour follow profiles.json, which another window may change.</summary>
    internal static Profile Current
    {
        get
        {
            var list = List();
            lock (_gate) return _current ??= list.First(p => p.IsMain);
        }
    }

    /// <summary>Where this process keeps everything.</summary>
    internal static string StoreDir => DirOf(Current.Id);

    internal static string DirOf(string id) => id == MainId ? Root : Path.Combine(Root, "profiles", id);

    /// <summary>Linux: the web engine's cache, outside the data folder like the main profile's always was.</summary>
    internal static string CacheDirOf(string id) => id == MainId
        ? Path.Combine(OsPaths.CacheHome(), "BrAIn", "webkit")
        : Path.Combine(OsPaths.CacheHome(), "BrAIn", "profiles", id, "webkit");

    /// <summary>macOS keeps a profile's sign-ins in a WebKit store of its own, which needs macOS 14.</summary>
    internal static bool Supported => !OperatingSystem.IsMacOS() || OperatingSystem.IsMacOSVersionAtLeast(14);
    internal const string NeedsNewerMac = "Profiles need macOS 14 (Sonoma) or newer: older versions can't keep a second set of sign-ins.";

    // ---------------------------------------------------------------- the list

    /// <summary>Every profile, the main one first. Read again only when profiles.json changed (another window may have changed it).</summary>
    internal static List<Profile> List()
    {
        lock (_gate)
        {
            DateTime stamp;
            try { stamp = File.Exists(ListPath) ? File.GetLastWriteTimeUtc(ListPath) : DateTime.MinValue; }
            catch { stamp = DateTime.MinValue; }
            if (_cache is not null && stamp == _cacheStamp) return [.. _cache];
            var list = new List<Profile>();
            try
            {
                if (File.Exists(ListPath) && JsonNode.Parse(File.ReadAllText(ListPath))?["profiles"] is JsonArray a)
                    foreach (var n in a)
                    {
                        if (n is not JsonObject o) continue;
                        var id = Str(o, "id");
                        if (id is null || !ValidId(id) || list.Any(p => p.Id == id)) continue;
                        var name = Clean(Str(o, "name")) ?? (id == MainId ? "Personal" : "Profile");
                        var hue = o["hue"] is JsonValue hv && hv.TryGetValue<int>(out var h) && h is >= 0 and < 360 ? h : 24;
                        list.Add(new Profile(id, name, hue));
                    }
            }
            catch (Exception ex) { BrowserController.Log("profiles: profiles.json: " + ex.Message); }
            if (!list.Any(p => p.IsMain)) list.Insert(0, new Profile(MainId, "Personal", 24));
            else list = [.. list.Where(p => p.IsMain), .. list.Where(p => !p.IsMain)];
            _cache = list;
            _cacheStamp = stamp;
            if (_current is not null) _current = list.FirstOrDefault(p => p.Id == _current.Id) ?? _current;
            return [.. list];
        }
    }

    internal static Profile? Find(string id) => List().FirstOrDefault(p => p.Id == id);

    private static string? Str(JsonObject o, string k)
    {
        try { return o[k]?.GetValue<string>(); } catch { return null; }
    }

    private static bool ValidId(string id) => id == MainId || (Guid.TryParseExact(id, "D", out var g) && g.ToString("D") == id);

    /// <summary>A name as shown: trimmed, no control characters, at most 40 characters; null when nothing is left.</summary>
    internal static string? Clean(string? name)
    {
        if (name is null) return null;
        var s = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length > 40) s = s[..40].TrimEnd();
        return s.Length == 0 ? null : s;
    }

    private static void Save(List<Profile> list)
    {
        var o = new JsonObject
        {
            ["profiles"] = new JsonArray(list.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["hue"] = p.Hue }).ToArray()),
        };
        Directory.CreateDirectory(Root);
        var tmp = ListPath + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n",
            new UTF8Encoding(false));
        File.Move(tmp, ListPath, overwrite: true);
        _cache = null;
        if (_current is not null) _current = list.FirstOrDefault(p => p.Id == _current.Id) ?? _current;
    }

    // ---------------------------------------------------------------- choosing this process's profile

    /// <summary>Takes <c>--profile &lt;name|id&gt;</c> (or <c>--profile=…</c>) out of the arguments and picks the profile this process runs
    /// (BRAIN_PROFILE when there is no such argument; the main profile when neither is given). error: why it can't run that profile.</summary>
    internal static string[] TakeArgs(string[] args, out string? error)
    {
        error = null;
        string? want = null;
        var rest = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--profile")
            {
                if (i + 1 >= args.Length) { error = "--profile needs a profile's name"; return args; }
                want = args[++i];
                continue;
            }
            if (args[i].StartsWith("--profile=", StringComparison.Ordinal)) { want = args[i]["--profile=".Length..]; continue; }
            rest.Add(args[i]);
        }
        want ??= Environment.GetEnvironmentVariable("BRAIN_PROFILE");
        if (!string.IsNullOrWhiteSpace(want))
        {
            var p = Match(want);
            if (p is null)
            {
                error = $"There is no profile named \"{want}\". Profiles: {string.Join(", ", List().Select(x => x.Name))}.";
                return args;
            }
            if (!p.IsMain && !Supported) { error = NeedsNewerMac; return args; }
            _current = p;
        }
        // whatever this process starts (the background browser `brain` starts) runs the same profile
        Environment.SetEnvironmentVariable("BRAIN_PROFILE", Current.Id);
        return [.. rest];
    }

    /// <summary>A profile by its id, or by its name (case ignored).</summary>
    internal static Profile? Match(string nameOrId)
    {
        var s = nameOrId.Trim();
        var list = List();
        return list.FirstOrDefault(p => p.Id.Equals(s, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(p => p.Name.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- changes (from about:profiles)

    internal static (Profile? Profile, string? Error) Create(string? name, int hue)
    {
        if (!Supported) return (null, NeedsNewerMac);
        var n = Clean(name);
        if (n is null) return (null, "Give the profile a name.");
        lock (_gate)
        {
            var list = List();
            if (list.Count >= 20) return (null, "BrAIn keeps up to 20 profiles. Delete one first.");
            if (list.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) return (null, $"There is already a profile named {n}.");
            var p = new Profile(Guid.NewGuid().ToString("D"), n, hue is >= 0 and < 360 ? hue : 24);
            try
            {
                Directory.CreateDirectory(DirOf(p.Id));
                OsPaths.MakePrivate(DirOf(p.Id));
                // the welcome film is for BrAIn, not for each profile
                File.WriteAllText(Path.Combine(DirOf(p.Id), "prefs.json"), "{\"welcomed\":true}\n");
                Save([.. list, p]);
            }
            catch (Exception ex) { return (null, "The profile could not be made: " + ex.Message); }
            BrowserController.Log($"profiles: created {p.Name} ({p.Id})");
            return (p, null);
        }
    }

    internal static string? Update(string id, string? name, int? hue)
    {
        lock (_gate)
        {
            var list = List();
            var i = list.FindIndex(p => p.Id == id);
            if (i < 0) return "That profile no longer exists.";
            var p = list[i];
            if (name is not null)
            {
                var n = Clean(name);
                if (n is null) return "Give the profile a name.";
                if (list.Any(x => x.Id != id && x.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) return $"There is already a profile named {n}.";
                p = p with { Name = n };
            }
            if (hue is { } h)
            {
                if (h is < 0 or >= 360) return "That colour can't be used.";
                p = p with { Hue = h };
            }
            list[i] = p;
            try { Save(list); }
            catch (Exception ex) { return "The change could not be saved: " + ex.Message; }
            return null;
        }
    }

    /// <summary>Deletes a profile that isn't open, and everything it kept. The main profile can't be deleted. macOS: the caller then
    /// removes its WebKit store (on the main thread, <see cref="Mac.WkProfileStore.Remove"/>).</summary>
    internal static string? Delete(string id)
    {
        if (id == MainId) return "The main profile can't be deleted.";
        if (id == Current.Id) return "This window uses that profile. Open another profile and delete it from there.";
        if (IsRunning(id) is not null) return "That profile is open in another window. Close it first.";
        lock (_gate)
        {
            var list = List();
            var p = list.FirstOrDefault(x => x.Id == id);
            if (p is null) return "That profile no longer exists.";
            try
            {
                var dir = DirOf(id);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                var cache = Path.GetDirectoryName(CacheDirOf(id))!;
                if (OperatingSystem.IsLinux() && Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
            }
            catch (Exception ex) { return "Some of its files could not be deleted (" + ex.Message + "). Try again in a moment."; }
            try { Save([.. list.Where(x => x.Id != id)]); }
            catch (Exception ex) { return "The profile list could not be saved: " + ex.Message; }
            BrowserController.Log($"profiles: deleted {p.Name} ({p.Id})");
            return null;
        }
    }

    // ---------------------------------------------------------------- windows of other profiles

    /// <summary>The process id of the BrAIn running that profile, or null when it isn't open.</summary>
    internal static int? IsRunning(string id)
    {
        if (id == Current.Id) return Environment.ProcessId;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var info = Cli.ControlClient.Ask("info", TimeSpan.FromSeconds(2), Cli.ControlPaths.Socket(DirOf(id)));
                if (info is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("pid", out var pid)) return pid.GetInt32();
            }
            // the process id it noted when it opened: also finds a window too busy (or frozen) to answer
            var pidFile = Path.Combine(DirOf(id), "window.pid");
            if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), out var wpid) || wpid == Environment.ProcessId) return null;
            using var proc = Process.GetProcessById(wpid);
            return !proc.HasExited && proc.ProcessName.Equals("BrAIn", StringComparison.OrdinalIgnoreCase) ? wpid : null;
        }
        catch { return null; }
    }

    /// <summary>Notes this process as the profile's open window. Windows finds it only by this; elsewhere the control socket
    /// answers, and this finds a window that can't.</summary>
    internal static void MarkRunning()
    {
        try { File.WriteAllText(Path.Combine(StoreDir, "window.pid"), Environment.ProcessId.ToString()); } catch { }
    }

    /// <summary>The window closed: its note goes (unless another window of the profile has written its own since).</summary>
    internal static void MarkClosed()
    {
        try
        {
            var f = Path.Combine(StoreDir, "window.pid");
            if (File.Exists(f) && File.ReadAllText(f).Trim() == Environment.ProcessId.ToString()) File.Delete(f);
        }
        catch { }
    }

    /// <summary>Brings the profile's window to the front, opening it first when it isn't open. Returns why it couldn't.</summary>
    internal static string? Open(string id)
    {
        var p = Find(id);
        if (p is null) return "That profile no longer exists.";
        if (!p.IsMain && !Supported) return NeedsNewerMac;
        if (p.Id == Current.Id) return null;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return "BrAIn can't tell where it is installed, so it can't open another window.";
        if (IsRunning(id) is { } pid)
        {
            Front(id, pid);
            return null;
        }
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // through the shell: the new window must not inherit this process's handles (an MCP client's pipes)
                Process.Start(new ProcessStartInfo(exe, "--profile " + p.Id) { UseShellExecute = true })?.Dispose();
            }
            else
            {
                // a window of its own: no stdin (it is not anyone's MCP server), out of this process's session, its log in its folder
                var log = Path.Combine(DirOf(p.Id), "brain-daemon.log");
                Directory.CreateDirectory(DirOf(p.Id));
                var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("exec \"$0\" \"$@\" </dev/null >>\"$BRAIN_DAEMON_LOG\" 2>&1");
                psi.ArgumentList.Add(exe);
                psi.ArgumentList.Add("--daemon");
                psi.ArgumentList.Add("--profile");
                psi.ArgumentList.Add(p.Id);
                psi.Environment["BRAIN_DAEMON_LOG"] = log;
                psi.Environment["BRAIN_PROFILE"] = p.Id;
                Process.Start(psi)?.Dispose();
            }
            BrowserController.Log($"profiles: opening {p.Name}");
            return null;
        }
        catch (Exception ex) { return "The window could not be opened: " + ex.Message; }
    }

    // ---------------------------------------------------------------- updates

    private static string ReopenPath => Path.Combine(Root, "reopen-after-update.json");

    /// <summary>Before an update replaces the app: every other open profile's window closes (the way the user would close it, so
    /// its tabs are kept), and the profiles that were open are noted so the updated app opens them all again. Null when the
    /// update may go ahead; otherwise why not (a window that would not close: the app is never replaced under a running one).</summary>
    internal static string? CloseOthersForUpdate()
    {
        var me = Current.Id;
        var open = new List<(Profile P, int Pid)>();
        foreach (var p in List())
            if (p.Id != me && IsRunning(p.Id) is int pid) open.Add((p, pid));
        WriteReopen([me, .. open.Select(o => o.P.Id)]);
        foreach (var (p, pid) in open)
        {
            BrowserController.Log($"profiles: closing {p.Name} for the update");
            try
            {
                // (Windows: closing the main profile's window would only send it to the tray; quit ends it. A BrAIn older than 1.21
                // has no socket there and gets its window closed, as before.)
                if (Cli.ControlClient.Ask("quit", TimeSpan.FromSeconds(3), Cli.ControlPaths.Socket(DirOf(p.Id))) is null && OperatingSystem.IsWindows())
                {
                    using var proc = Process.GetProcessById(pid);
                    proc.CloseMainWindow();
                }
            }
            catch { /* checked below */ }
        }
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until && open.Any(o => Alive(o.Pid))) Thread.Sleep(200);
        var stuck = open.Where(o => Alive(o.Pid)).Select(o => o.P.Name).ToList();
        if (stuck.Count == 0) return null;
        try { File.Delete(ReopenPath); } catch { }
        return (stuck.Count == 1 ? $"The {stuck[0]} window" : "The windows of " + string.Join(", ", stuck)) +
            " did not close, and BrAIn can't be updated while it runs. Close it, then try again.";
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch { return false; }
    }

    private static void WriteReopen(IEnumerable<string> ids)
    {
        try
        {
            var json = JsonSerializer.Serialize(new { t = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ids = ids.ToArray() });
            File.WriteAllText(ReopenPath, json);
        }
        catch (Exception ex) { BrowserController.Log("profiles: noting the open windows for the update: " + ex.Message); }
    }

    /// <summary>The app relaunched after an update (always as the main profile) opens the other profiles that were open before it.
    /// Returns false when the main profile itself was not open then: this process only reopens the others and does not stay.
    /// A note older than ten minutes is from an update that never finished and is ignored.</summary>
    internal static bool ReopenAfterUpdate()
    {
        if (!Current.IsMain || !File.Exists(ReopenPath)) return true;
        string[] ids = [];
        try
        {
            var o = JsonNode.Parse(File.ReadAllText(ReopenPath));
            var t = o?["t"]?.GetValue<long>() ?? 0;
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t) <= 600 && o?["ids"] is JsonArray a)
                ids = [.. a.Select(n => n?.GetValue<string>()).OfType<string>().Where(id => Find(id) is not null).Distinct()];
        }
        catch { }
        try { File.Delete(ReopenPath); } catch { }
        if (ids.Length == 0) return true;
        foreach (var id in ids)
            if (id != MainId && Open(id) is { } why) BrowserController.Log("profiles: reopening after the update: " + why);
        return ids.Contains(MainId);
    }

    private static void Front(string id, int pid)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // it raises itself, also out of the tray (a hidden window has no handle to find from here)
                if (Cli.ControlClient.Ask("front", TimeSpan.FromSeconds(3), Cli.ControlPaths.Socket(DirOf(id))) is not null) return;
                using var proc = Process.GetProcessById(pid);
                Native.Win32.Raise(proc.MainWindowHandle);
                return;
            }
            // the other BrAIn raises its own window; on macOS this (active) app also hands the activation over to it
            if (OperatingSystem.IsMacOS()) Mac.MacWindow.ActivateApp(pid);
            Cli.ControlClient.Ask("front", TimeSpan.FromSeconds(3), Cli.ControlPaths.Socket(DirOf(id)));
        }
        catch (Exception ex) { BrowserController.Log("profiles: bringing a window to the front: " + ex.Message); }
    }
}
