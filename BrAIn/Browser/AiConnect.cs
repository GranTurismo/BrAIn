using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BrAIn.Browser;

/// <summary>
/// "Connect your AI" on the new tab page: one click adds BrAIn's MCP server to every AI app on this computer that can run one, and a
/// switch per app adds or removes it again. The apps and where each keeps its MCP servers (checked against their docs, December 2026):
///  - Claude Desktop: claude_desktop_config.json ("mcpServers"). Reads it when it starts.
///  - Claude Code: `claude mcp add --scope user` (its own command keeps its busy ~/.claude.json in order), else ~/.claude.json.
///  - Codex: ~/.codex/config.toml ([mcp_servers.brain], $CODEX_HOME moves it); the ChatGPT desktop app and the Codex IDE extension
///    share this file.
///  - Gemini CLI: ~/.gemini/settings.json ("mcpServers"); `gemini mcp add -s user` when the file has comments.
///  - Antigravity CLI (`agy`, Google's successor to the Gemini CLI): ~/.gemini/config/mcp_config.json ("mcpServers"); `agy mcp add`
///    when the file isn't plain JSON. Google's docs give the same file for the Antigravity IDE.
///  - Cursor: ~/.cursor/mcp.json ("mcpServers"; Grok Build reads the same file).
///  - GitHub Copilot: ~/.copilot/mcp-config.json ("mcpServers", $COPILOT_HOME moves it), shared by VS Code's Copilot and Copilot CLI.
///  - Devin Desktop (formerly Windsurf): ~/.config/devin/mcp_config.json (%APPDATA%\devin on Windows); an older Windsurf install
///    keeps ~/.codeium/windsurf/mcp_config.json.
/// The entry runs `&lt;BrAIn&gt; mcp` on every system: that attaches to the BrAIn that is open (and starts one when none is), so the AI
/// works in the user's own window, with their tabs and sign-ins. (Up to 1.20 a Windows entry ran the program itself and got a
/// second BrAIn with an empty profile. Such an entry still counts as ours and now attaches too: Program.cs sees the AI app's pipe.)
/// An installed Windows copy adds itself to Claude Desktop and Claude Code once, on its first run (<see cref="FirstRunAsync"/>).
/// Rules:
///  - An entry that works is never replaced or removed: a "brain" server the user set up (any command) counts as connected and is
///    shown as theirs. Only a "brain" entry whose program no longer exists is replaced. Turning an app off removes only entries that
///    run this BrAIn.
///  - A file that isn't plain JSON (or a config.toml laid out in a way this doesn't edit) is left alone, unless the app's own command
///    can make the change.
///  - An app the user switches off is remembered (ai-connect.json in BrAIn's store): the one-click button leaves it out and the page
///    stops offering it; its switch still turns it back on.
///  - Files are replaced in one step with their old permissions (new ones are private to the user), through a symlink to the real
///    file; each app's file except ~/.claude.json keeps a one-time backup (&lt;file&gt;.before-brain).
/// Only BrAIn's own pages may ask for this (MessageTrust.InternalOnly: aiget, aiadd, aiset); what is written never comes from a page.
/// </summary>
internal static partial class AiConnect
{
    internal const string ServerName = "brain";

    internal sealed class AppState
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        /// <summary>Who else uses the same settings (shown under the name), or null.</summary>
        public string? Also { get; init; }
        /// <summary>What to do after adding it: "reopen Claude Desktop" …</summary>
        public string After { get; init; } = "";
        /// <summary>An app the user has to reopen (not a command line that picks it up in its next session).</summary>
        public bool Reopen { get; init; }
        public bool Found { get; set; }
        /// <summary>BrAIn is in its settings.</summary>
        public bool On { get; set; }
        /// <summary>Through an entry the user set up: shown as theirs, never changed.</summary>
        public bool Theirs { get; set; }
        /// <summary>What the last change did wrong, or why it can't be made (null: nothing to say).</summary>
        public string? Msg { get; set; }
        /// <summary>The last change added it.</summary>
        public bool Added { get; set; }
        /// <summary>The user switched it off: one click leaves it out.</summary>
        public bool Skip { get; set; }
        internal bool TrustCli { get; set; }
    }

    private enum Shape { Plain, ClaudeCode, Copilot, CodexToml }

    private sealed record App(string Id, string Name, Shape Shape, string After, bool Reopen, string? Also, string? Cli,
        Func<(bool Installed, List<string> Files)> Locate);

    private enum Entry { None, Ours, Theirs, Stale, Unreadable }

    private static readonly SemaphoreSlim _gate = new(1, 1);

    // ---------------------------------------------------------------- apps the user switched off

    private static string? _offPath;
    private static readonly HashSet<string> _off = new(StringComparer.Ordinal);

    internal static void Init(string storeDir)
    {
        _offPath = Path.Combine(storeDir, "ai-connect.json");
        try
        {
            if (File.Exists(_offPath) && JsonNode.Parse(File.ReadAllText(_offPath))?["off"] is JsonArray a)
                lock (_off)
                    foreach (var v in a)
                        if (v?.GetValue<string>() is { } id && Apps.Any(x => x.Id == id)) _off.Add(id);
        }
        catch (Exception ex) { BrowserController.Log("ai connect: ai-connect.json: " + ex.Message); }
    }

    private static void SetOff(string id, bool off)
    {
        lock (_off)
        {
            if (!(off ? _off.Add(id) : _off.Remove(id)) || _offPath is null) return;
            try
            {
                var o = new JsonObject { ["off"] = new JsonArray(_off.Order().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
                Write(_offPath, o.ToJsonString(Pretty));
            }
            catch (Exception ex) { BrowserController.Log("ai connect: ai-connect.json: " + ex.Message); }
        }
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string LocalApp => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string XdgConfig => Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config");
    private static string EnvDir(string var, string fallback) => Environment.GetEnvironmentVariable(var) is { Length: > 0 } d ? d : fallback;

    private static bool MacApp(params string[] names) =>
        OperatingSystem.IsMacOS() && names.Any(n => Directory.Exists("/Applications/" + n + ".app") || Directory.Exists(Path.Combine(Home, "Applications", n + ".app")));

    private static bool Dir(string path) { try { return Directory.Exists(path); } catch { return false; } }

    private static readonly App[] Apps =
    [
        new("claude-desktop", "Claude Desktop", Shape.Plain, "reopen Claude Desktop to start", true, null, null, () =>
        {
            const string file = "claude_desktop_config.json";
            var list = new List<string>();
            bool installed;
            if (OperatingSystem.IsMacOS())
            {
                var dir = Path.Combine(Home, "Library", "Application Support", "Claude");
                installed = Dir(dir) || MacApp("Claude");
                list.Add(Path.Combine(dir, file));
            }
            else if (OperatingSystem.IsWindows())
            {
                var dir = Path.Combine(Roaming, "Claude");
                installed = Dir(dir) || Dir(Path.Combine(LocalApp, "AnthropicClaude"));
                list.Add(Path.Combine(dir, file));
                try
                {
                    // the Microsoft Store package keeps a copy of AppData of its own
                    var packages = Path.Combine(LocalApp, "Packages");
                    if (Dir(packages))
                        foreach (var p in Directory.EnumerateDirectories(packages, "Claude_*"))
                        {
                            installed = true;
                            list.Add(Path.Combine(p, "LocalCache", "Roaming", "Claude", file));
                        }
                }
                catch { }
            }
            else
            {
                // no official Claude Desktop for Linux; the community builds keep its layout under ~/.config/Claude
                var dir = Path.Combine(XdgConfig, "Claude");
                installed = Dir(dir);
                list.Add(Path.Combine(dir, file));
            }
            return (installed, list);
        }),
        new("claude-code", "Claude Code", Shape.ClaudeCode, "new Claude Code sessions have it", false, null, "claude", () =>
        {
            var file = Path.Combine(EnvDir("CLAUDE_CONFIG_DIR", Home), ".claude.json");
            return (File.Exists(file) || Dir(Path.Combine(Home, ".claude")) || FindCli("claude", deep: false) is not null, [file]);
        }),
        new("codex", "Codex", Shape.CodexToml, "restart Codex or the ChatGPT app to start", true, "and the ChatGPT desktop app", "codex", () =>
        {
            var dir = EnvDir("CODEX_HOME", Path.Combine(Home, ".codex"));
            return (Dir(dir) || FindCli("codex", deep: false) is not null || MacApp("ChatGPT", "Codex"), [Path.Combine(dir, "config.toml")]);
        }),
        new("gemini", "Gemini CLI", Shape.Plain, "new Gemini CLI sessions have it", false, null, "gemini", () =>
        {
            var dir = Path.Combine(Home, ".gemini");
            return (Dir(dir) || FindCli("gemini", deep: false) is not null, [Path.Combine(dir, "settings.json")]);
        }),
        new("antigravity", "Antigravity CLI", Shape.Plain, "new Antigravity CLI sessions have it", false, null, "agy", () =>
        {
            // ~/.gemini is the Gemini CLI's folder too: only the config/ and antigravity-cli/ folders (or the agy command) mean Antigravity
            var gemini = Path.Combine(Home, ".gemini");
            var config = Path.Combine(gemini, "config");
            return (Dir(config) || Dir(Path.Combine(gemini, "antigravity-cli")) || FindCli("agy", deep: false) is not null,
                [Path.Combine(config, "mcp_config.json")]);
        }),
        new("cursor", "Cursor", Shape.Plain, "restart Cursor to start", true, "and Grok Build", null, () =>
        {
            var dir = Path.Combine(Home, ".cursor");
            return (Dir(dir) || MacApp("Cursor") || (OperatingSystem.IsWindows() && Dir(Path.Combine(LocalApp, "Programs", "cursor"))),
                [Path.Combine(dir, "mcp.json")]);
        }),
        new("copilot", "GitHub Copilot", Shape.Copilot, "reload VS Code or start a new Copilot CLI session", true, "in VS Code and Copilot CLI", null, () =>
        {
            var dir = EnvDir("COPILOT_HOME", Path.Combine(Home, ".copilot"));
            return (Dir(dir) || FindCli("copilot", deep: false) is not null, [Path.Combine(dir, "mcp-config.json")]);
        }),
        new("devin", "Devin Desktop", Shape.Plain, "restart Devin Desktop to start", true, "formerly Windsurf", null, () =>
        {
            var dir = OperatingSystem.IsWindows() ? Path.Combine(Roaming, "devin") : Path.Combine(XdgConfig, "devin");
            return (Dir(dir) || MacApp("Devin", "Devin Desktop"), [Path.Combine(dir, "mcp_config.json")]);
        }),
        new("windsurf", "Windsurf", Shape.Plain, "restart Windsurf to start", true, null, null, () =>
        {
            var dir = Path.Combine(Home, ".codeium", "windsurf");
            return (Dir(dir) || MacApp("Windsurf"), [Path.Combine(dir, "mcp_config.json")]);
        }),
    ];

    // ---------------------------------------------------------------- what the apps should run

    /// <summary>The command an app should run for this BrAIn, or null with the reason it can't be pointed at.</summary>
    internal static (string Command, string[] Args)? Launch(out string? problem)
    {
        problem = null;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            problem = "BrAIn can't tell where it is installed, so no app could start it.";
            return null;
        }
        if (OperatingSystem.IsMacOS() &&
            (exe.Contains("/AppTranslocation/", StringComparison.Ordinal) || exe.StartsWith("/Volumes/", StringComparison.Ordinal)))
        {
            problem = "Move BrAIn to your Applications folder and open it from there first: AI apps can't use the copy on the disk image.";
            return null;
        }
        return (exe, new[] { "mcp" });
    }

    // ---------------------------------------------------------------- first run (Windows)

    /// <summary>The Claude apps: what an installed copy connects by itself, once.</summary>
    private static readonly string[] FirstRunApps = ["claude-desktop", "claude-code"];

    /// <summary>
    /// Once per computer account, for an installed copy (<paramref name="installed"/>): adds BrAIn to Claude Desktop and Claude Code
    /// when they are here, don't have it yet and were not switched off. Returns what to tell the person, or null when nothing was
    /// done. A copy run from a build folder never does this: the entry would point at wherever it was built.
    /// </summary>
    internal static async Task<string?> FirstRunAsync(bool installed)
    {
        if (!installed || _offPath is null) return null;
        if (Environment.GetEnvironmentVariable("BRAIN_AUTOCONNECT") is "0" or "false") return null;
        var marker = Path.Combine(Path.GetDirectoryName(_offPath)!, "ai-connect.first-run");
        if (File.Exists(marker)) return null;
        var added = new List<AppState>();
        foreach (var id in FirstRunApps)
        {
            bool skip;
            lock (_off) skip = _off.Contains(id);
            var before = Status().FirstOrDefault(x => x.Id == id);
            if (skip || before is not { Found: true, On: false }) continue;
            var (apps, _) = await ConnectAsync(id);
            if (apps.FirstOrDefault(x => x.Id == id) is { On: true } now) added.Add(now);
        }
        try { File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O")); } catch { }
        if (added.Count == 0) return null;
        BrowserController.Log("ai connect: first run: added to " + string.Join(", ", added.Select(a => a.Name)));
        return "Added to " + string.Join(" and ", added.Select(a => a.Name)) + "."
            + (added.Any(a => a.Reopen) ? " Quit and reopen " + string.Join(" and ", added.Where(a => a.Reopen).Select(a => a.Name)) + " to use it." : "");
    }

    /// <summary>One or two sentences on what a connect did, for a notification.</summary>
    internal static string Summary(List<AppState> apps, string? problem)
    {
        if (problem is not null) return problem;
        var found = apps.Where(a => a.Found).ToList();
        if (found.Count == 0) return "No AI app was found on this computer. Install Claude Desktop or Claude Code, then try again.";
        var on = found.Where(a => a.On).Select(a => a.Name).ToList();
        var failed = found.Where(a => !a.On && !a.Skip).Select(a => a.Name + (a.Msg is null ? "" : " " + a.Msg)).ToList();
        var text = on.Count > 0 ? "Connected: " + string.Join(", ", on) + "." : "";
        if (failed.Count > 0) text += (text.Length > 0 ? " " : "") + "Not connected: " + string.Join("; ", failed) + ".";
        if (found.Any(a => a.Added && a.Reopen)) text += " Reopen the apps that were added.";
        return text.Length > 0 ? text : "Nothing to change.";
    }

    // ---------------------------------------------------------------- status

    /// <summary>Every supported app, whether it is here and whether BrAIn is in its settings. Reads files only (starts no program).</summary>
    internal static List<AppState> Status()
    {
        var exe = Environment.ProcessPath ?? "";
        var list = new List<AppState>();
        foreach (var app in Apps)
        {
            bool skip;
            lock (_off) skip = _off.Contains(app.Id);
            var s = new AppState { Id = app.Id, Name = app.Name, Also = app.Also, After = app.After, Reopen = app.Reopen, Skip = skip };
            try
            {
                var (installed, files) = app.Locate();
                s.Found = installed;
                if (installed)
                {
                    var e = StateOf(app, files, exe, out _);
                    s.On = e is Entry.Ours or Entry.Theirs;
                    s.Theirs = e == Entry.Theirs;
                }
            }
            catch (Exception ex) { BrowserController.Log($"ai connect: {app.Name}: {ex.Message}"); }
            list.Add(s);
        }
        return list;
    }

    private static Entry StateOf(App app, List<string> files, string exe, out string? ourName)
    {
        ourName = null;
        var best = Entry.None;
        foreach (var f in files)
        {
            var e = app.Shape == Shape.CodexToml ? TomlState(f, exe, out var n) : JsonState(f, exe, out n);
            if (e == Entry.Ours) { ourName = n; return e; }
            if (e == Entry.Theirs || (e == Entry.Stale && best != Entry.Theirs) || (e == Entry.Unreadable && best == Entry.None)) best = e;
        }
        return best;
    }

    // ---------------------------------------------------------------- changes

    /// <summary>Adds BrAIn to every app found that doesn't have it (id null), or to one app. Returns the new status.</summary>
    internal static Task<(List<AppState> Apps, string? Problem)> ConnectAsync(string? id = null) => ChangeAsync(id, on: true);

    /// <summary>Takes BrAIn out of one app's settings (only entries that run this BrAIn).</summary>
    internal static Task<(List<AppState> Apps, string? Problem)> DisconnectAsync(string id) => ChangeAsync(id, on: false);

    private static async Task<(List<AppState>, string?)> ChangeAsync(string? id, bool on)
    {
        await _gate.WaitAsync();
        try
        {
            var launch = Launch(out var problem);
            var states = Status();
            // a switch is the user's choice: remembered, so one click leaves the app out (or takes it in again)
            if (id is not null && states.FirstOrDefault(x => x.Id == id) is { Found: true, Theirs: false } chosen)
            {
                SetOff(id, !on);
                chosen.Skip = !on;
            }
            if (on && launch is null) return (states, problem);
            var exe = launch?.Command ?? Environment.ProcessPath ?? "";
            foreach (var s in states)
            {
                if (!s.Found || (id is not null ? s.Id != id : s.Skip)) continue;
                if (on ? s.On : !s.On || s.Theirs) continue;
                var app = Apps.First(a => a.Id == s.Id);
                try
                {
                    if (on) await AddAsync(app, s, launch!.Value);
                    else await RemoveAsync(app, s, exe);
                }
                catch (Exception ex)
                {
                    s.Msg = "could not be changed (" + ex.Message + ")";
                    BrowserController.Log($"ai connect: {app.Name}: {ex.Message}");
                }
            }
            // what is on disk now is the answer
            var after = Status();
            foreach (var s in states)
            {
                var a = after.First(x => x.Id == s.Id);
                s.On = a.On || (on && s.TrustCli);
                s.Theirs = a.Theirs;
                if (on && s.Added && !s.On) s.Msg ??= "was changed, but its settings don't show BrAIn";
                if (!on && s.Id == id && s.On && !s.Theirs) s.Msg ??= "still has BrAIn in its settings";
            }
            return (states, null);
        }
        finally
        {
            _loginPath = null;
            _gate.Release();
        }
    }

    private static async Task AddAsync(App app, AppState s, (string Command, string[] Args) l)
    {
        var (_, files) = app.Locate();
        if (app.Shape == Shape.ClaudeCode)
        {
            // Claude Code rewrites ~/.claude.json all the time: its own command does the change under its own lock
            var cli = FindCli("claude", deep: true);
            if (cli is not null)
            {
                if (StateOf(app, files, l.Command, out _) == Entry.Stale) await RunCliAsync(cli, ["mcp", "remove", "--scope", "user", ServerName]);
                var (code, output) = await RunCliAsync(cli, ["mcp", "add", "--scope", "user", ServerName, "--", l.Command, .. l.Args]);
                if (code == 0)
                {
                    s.Added = true;
                    // it may have written to another config folder (CLAUDE_CONFIG_DIR in the login shell): trust it
                    s.TrustCli = StateOf(app, files, l.Command, out _) is not (Entry.Ours or Entry.Theirs);
                    BrowserController.Log("ai connect: added BrAIn to Claude Code (claude mcp add)");
                    return;
                }
                BrowserController.Log($"ai connect: `claude mcp add` failed ({code}): {output.Trim()}");
                if (!File.Exists(files[0])) { s.Msg = "could not be changed: " + Short(output.Trim()); return; }
            }
            else if (!File.Exists(files[0])) { s.Msg = "was found, but not its settings file"; return; }
        }

        string? failed = null;
        var wrote = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var path = files[i];
            // the first file is the app's own; another (the Microsoft Store package's copy) only when its folder exists already
            if (i > 0 && !Dir(Path.GetDirectoryName(path)!)) continue;
            var ok = app.Shape == Shape.CodexToml ? TomlAdd(path, l, app.Shape != Shape.ClaudeCode, out var why) : JsonAdd(app, path, l, out why);
            if (ok) wrote++;
            else if (why is not null) failed = why;
        }
        if (wrote > 0)
        {
            s.Added = true;
            BrowserController.Log($"ai connect: added BrAIn to {app.Name}");
            return;
        }
        if (failed is null) return;
        // a file this doesn't edit: the app's own command can still make the change
        if (app.Cli is { } name && FindCli(name, deep: true) is { } c && CliAdd(name, l) is { } args)
        {
            var (code, output) = await RunCliAsync(c, args);
            if (code == 0)
            {
                s.Added = true;
                s.TrustCli = true;
                BrowserController.Log($"ai connect: added BrAIn to {app.Name} ({name} mcp add)");
                return;
            }
            failed += "; `" + name + " mcp add` failed too: " + Short(output.Trim());
        }
        s.Msg = failed;
    }

    private static string[]? CliAdd(string cli, (string Command, string[] Args) l) => cli switch
    {
        "codex" => ["mcp", "add", ServerName, "--", l.Command, .. l.Args],
        "gemini" => ["mcp", "add", "-s", "user", ServerName, l.Command, .. l.Args],
        "agy" => ["mcp", "add", ServerName, "--", l.Command, .. l.Args], // flags before the name; `--` keeps the server's own arguments out of agy's
        _ => null,
    };

    private static async Task RemoveAsync(App app, AppState s, string exe)
    {
        var (_, files) = app.Locate();
        if (StateOf(app, files, exe, out var name) != Entry.Ours || name is null) return;
        if (app.Shape == Shape.ClaudeCode && FindCli("claude", deep: true) is { } cli)
        {
            var (code, output) = await RunCliAsync(cli, ["mcp", "remove", "--scope", "user", name]);
            if (code == 0) { BrowserController.Log("ai connect: removed BrAIn from Claude Code"); return; }
            BrowserController.Log($"ai connect: `claude mcp remove` failed ({code}): {output.Trim()}");
        }
        foreach (var path in files.Where(File.Exists))
        {
            var ok = app.Shape == Shape.CodexToml ? TomlRemove(path, exe, out var why) : JsonRemove(path, exe, out why);
            if (!ok && why is not null) s.Msg = why;
        }
        BrowserController.Log($"ai connect: removed BrAIn from {app.Name}");
    }

    private static string Short(string s) => s.Length > 160 ? s[..160] + "…" : s;

    // ---------------------------------------------------------------- JSON settings ("mcpServers")

    private static JsonObject EntryFor(Shape shape, (string Command, string[] Args) l)
    {
        var o = new JsonObject();
        if (shape is Shape.ClaudeCode or Shape.Copilot) o["type"] = "stdio";
        o["command"] = l.Command;
        o["args"] = new JsonArray(l.Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        if (shape == Shape.ClaudeCode) o["env"] = new JsonObject(); // the shape `claude mcp add` writes
        if (shape == Shape.Copilot) o["tools"] = new JsonArray(JsonValue.Create("*")); // Copilot CLI offers only the tools listed here
        return o;
    }

    private static Entry JsonState(string path, string exe, out string? ourName)
    {
        ourName = null;
        if (!File.Exists(path)) return Entry.None;
        var root = ReadObject(path, out _);
        return root is null ? Entry.Unreadable : JsonCheck(root, exe, out ourName);
    }

    /// <summary>Ours: a server already runs this BrAIn (its name in ourName). Theirs: a "brain" server the user set up. Stale: a
    /// "brain" server whose program is gone.</summary>
    private static Entry JsonCheck(JsonObject root, string exe, out string? ourName)
    {
        ourName = null;
        if (root["mcpServers"] is not JsonObject servers) return Entry.None;
        foreach (var (name, v) in servers)
            if (v is JsonObject o && CommandOf(o) is { } c && SamePath(c, exe)) { ourName = name; return Entry.Ours; }
        if (!servers.ContainsKey(ServerName)) return Entry.None;
        if (servers[ServerName] is not JsonObject mine) return Entry.Stale;
        var cmd = CommandOf(mine);
        if (cmd is null) return mine["url"] is not null || mine["httpUrl"] is not null || mine["serverUrl"] is not null ? Entry.Theirs : Entry.Stale;
        return Path.IsPathFullyQualified(cmd) && !File.Exists(cmd) ? Entry.Stale : Entry.Theirs;
    }

    private static string? CommandOf(JsonObject o)
    {
        try { return o["command"]?.GetValue<string>(); } catch { return null; }
    }

    private static bool JsonAdd(App app, string path, (string Command, string[] Args) l, out string? why)
    {
        var root = ReadObject(path, out var bad);
        if (root is null) { why = $"settings file isn't plain JSON ({bad}), so BrAIn left it alone"; return false; }
        why = null;
        if (JsonCheck(root, l.Command, out _) is Entry.Ours or Entry.Theirs) return false;
        if (root["mcpServers"] is not JsonObject servers)
        {
            if (root.ContainsKey("mcpServers")) { why = "settings file has an \"mcpServers\" that isn't a list of servers, so BrAIn left it alone"; return false; }
            root["mcpServers"] = servers = new JsonObject();
        }
        servers[ServerName] = EntryFor(app.Shape, l);
        Backup(path, app.Shape != Shape.ClaudeCode);
        Write(path, root.ToJsonString(Pretty));
        return true;
    }

    private static bool JsonRemove(string path, string exe, out string? why)
    {
        why = null;
        var root = ReadObject(path, out var bad);
        if (root is null) { why = $"settings file isn't plain JSON ({bad}), so BrAIn left it alone"; return false; }
        if (root["mcpServers"] is not JsonObject servers) return false;
        var ours = servers.Where(kv => kv.Value is JsonObject o && CommandOf(o) is { } c && SamePath(c, exe)).Select(kv => kv.Key).ToList();
        if (ours.Count == 0) return false;
        foreach (var k in ours) servers.Remove(k);
        Write(path, root.ToJsonString(Pretty));
        return true;
    }

    // ---------------------------------------------------------------- Codex's config.toml ([mcp_servers.<name>] tables)

    private sealed record TomlServer(string Name, int Start, int End, string? Command, bool HasUrl);

    [GeneratedRegex(@"^\s*\[(\[)?\s*([A-Za-z0-9_\-]+|""[^""]*""|'[^']*')((\s*\.\s*([A-Za-z0-9_\-]+|""[^""]*""|'[^']*'))*)\s*\](\])?\s*(#.*)?$")]
    private static partial Regex TomlHeader();

    [GeneratedRegex(@"^\s*command\s*=\s*(""(?<b>(?:[^""\\]|\\.)*)""|'(?<l>[^']*)')\s*(#.*)?$")]
    private static partial Regex TomlCommand();

    // a server that isn't run by a command, or a command written in a form not read here (a multi-line string): kept as the user's
    [GeneratedRegex(@"^\s*(url|bearer_token_env_var|command)\s*=")]
    private static partial Regex TomlUrl();

    [GeneratedRegex(@"^\s*""?mcp_servers""?\s*[.=]")]
    private static partial Regex TomlDotted();

    /// <summary>The [mcp_servers.&lt;name&gt;] tables (with their [mcp_servers.&lt;name&gt;.*] sub-tables), or null when servers are
    /// written some other way (an inline table, dotted keys, a bare [mcp_servers] table): such a file is not edited.</summary>
    private static List<TomlServer>? TomlServers(string[] lines)
    {
        var list = new List<TomlServer>();
        string? cur = null; var start = 0; string? cmd = null; var url = false; var inServerMain = false;
        void Close(int end) { if (cur is not null) list.Add(new TomlServer(cur, start, end, cmd, url)); cur = null; cmd = null; url = false; }
        for (var i = 0; i < lines.Length; i++)
        {
            var m = TomlHeader().Match(lines[i]);
            if (m.Success)
            {
                var path = SplitKey(m.Groups[2].Value + m.Groups[3].Value);
                var array = m.Groups[1].Success;
                if (path.Count >= 1 && path[0] == "mcp_servers")
                {
                    if (path.Count == 1 || array) return null; // [mcp_servers] / [[mcp_servers…]]: not a layout this edits
                    if (cur == path[1]) { inServerMain = path.Count == 2; continue; } // a sub-table of the same server
                    Close(i);
                    cur = path[1]; start = i; inServerMain = path.Count == 2;
                    continue;
                }
                Close(i);
                inServerMain = false;
                continue;
            }
            if (cur is null)
            {
                if (TomlDotted().IsMatch(lines[i])) return null; // mcp_servers = { … } / mcp_servers.x.command = …
                continue;
            }
            if (!inServerMain) continue;
            var c = TomlCommand().Match(lines[i]);
            if (c.Success) cmd = c.Groups["b"].Success ? Unescape(c.Groups["b"].Value) : c.Groups["l"].Value;
            else if (TomlUrl().IsMatch(lines[i])) url = true;
        }
        Close(lines.Length);
        return list;
    }

    private static List<string> SplitKey(string key)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char q = '\0';
        foreach (var ch in key)
        {
            if (q != '\0') { if (ch == q) q = '\0'; else sb.Append(ch); continue; }
            if (ch is '"' or '\'') { q = ch; continue; }
            if (ch == '.') { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        parts.Add(sb.ToString().Trim());
        return parts;
    }

    private static string Unescape(string s)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + s + "\"") ?? s; } catch { return s; }
    }

    private static string TomlString(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
            sb.Append(ch switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                < ' ' => $"\\u{(int)ch:X4}",
                _ => ch.ToString(),
            });
        return sb.Append('"').ToString();
    }

    private static Entry TomlState(string path, string exe, out string? ourName)
    {
        ourName = null;
        if (!File.Exists(path)) return Entry.None;
        string[] lines;
        try { lines = File.ReadAllLines(path); } catch { return Entry.Unreadable; }
        var servers = TomlServers(lines);
        if (servers is null) return Entry.Unreadable;
        var ours = servers.FirstOrDefault(s => s.Command is { } c && SamePath(c, exe));
        if (ours is not null) { ourName = ours.Name; return Entry.Ours; }
        var mine = servers.FirstOrDefault(s => s.Name == ServerName);
        if (mine is null) return Entry.None;
        if (mine.Command is null) return mine.HasUrl ? Entry.Theirs : Entry.Stale;
        return Path.IsPathFullyQualified(mine.Command) && !File.Exists(mine.Command) ? Entry.Stale : Entry.Theirs;
    }

    private static bool TomlAdd(string path, (string Command, string[] Args) l, bool backup, out string? why)
    {
        why = null;
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var servers = TomlServers(lines.ToArray());
        if (servers is null) { why = "config.toml lists its MCP servers in a way BrAIn doesn't edit, so BrAIn left it alone"; return false; }
        if (servers.Any(s => s.Command is { } c && SamePath(c, l.Command))) return false;
        var mine = servers.FirstOrDefault(s => s.Name == ServerName);
        if (mine is not null)
        {
            if (TomlState(path, l.Command, out _) == Entry.Theirs) return false;
            RemoveBlocks(lines, servers.Where(s => s.Name == ServerName));
        }
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count > 0) lines.Add("");
        lines.Add($"[mcp_servers.{ServerName}]");
        lines.Add("command = " + TomlString(l.Command));
        lines.Add("args = [" + string.Join(", ", l.Args.Select(TomlString)) + "]");
        // room for `brain mcp` on a slow machine: more than Codex's default 10 s
        lines.Add("startup_timeout_sec = 30");
        if (File.Exists(path)) Backup(path, backup);
        Write(path, string.Join("\n", lines));
        return true;
    }

    private static bool TomlRemove(string path, string exe, out string? why)
    {
        why = null;
        var lines = File.ReadAllLines(path).ToList();
        var servers = TomlServers(lines.ToArray());
        if (servers is null) { why = "config.toml lists its MCP servers in a way BrAIn doesn't edit, so BrAIn left it alone"; return false; }
        var names = servers.Where(s => s.Command is { } c && SamePath(c, exe)).Select(s => s.Name).ToHashSet();
        if (names.Count == 0) return false;
        RemoveBlocks(lines, servers.Where(s => names.Contains(s.Name)));
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        Write(path, string.Join("\n", lines));
        return true;
    }

    private static void RemoveBlocks(List<string> lines, IEnumerable<TomlServer> blocks)
    {
        foreach (var b in blocks.OrderByDescending(b => b.Start))
        {
            var end = b.End;
            // keep the next table's leading comment lines with it
            while (end > b.Start + 1 && lines[end - 1].TrimStart().StartsWith('#')) end--;
            lines.RemoveRange(b.Start, end - b.Start);
            if (b.Start > 0 && b.Start < lines.Count && lines[b.Start - 1].Trim().Length == 0 && lines[b.Start].Trim().Length == 0)
                lines.RemoveAt(b.Start);
        }
    }

    // ---------------------------------------------------------------- the apps' commands

    /// <summary>An app's command (claude, codex, gemini, agy, copilot). deep: also the directories the login shell's PATH adds (a
    /// Finder-started app has a short one).</summary>
    private static string? FindCli(string name, bool deep)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name + ".exe", name + ".cmd" } : new[] { name };
        var dirs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            dirs.Add(Path.Combine(Home, ".local", "bin"));
            dirs.Add(Path.Combine(Roaming, "npm"));
            dirs.Add(Path.Combine(LocalApp, "agy", "bin")); // Antigravity CLI's installer
        }
        else
        {
            dirs.Add(Path.Combine(Home, ".local", "bin"));        // native installers
            dirs.Add(Path.Combine(Home, ".claude", "local"));     // Claude Code's older local install
            dirs.Add("/opt/homebrew/bin");
            dirs.Add("/usr/local/bin");
            dirs.Add(Path.Combine(Home, ".npm-global", "bin"));
            dirs.Add(Path.Combine(Home, ".bun", "bin"));
            dirs.Add(Path.Combine(Home, ".volta", "bin"));
        }
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (deep && !OperatingSystem.IsWindows()) dirs.AddRange(LoginPath());
        foreach (var d in dirs)
            foreach (var n in names)
            {
                try
                {
                    var p = Path.Combine(d, n);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        return null;
    }

    // the login shell takes a moment to start: asked once per change
    private static string[]? _loginPath;
    private static string[] LoginPath() => _loginPath ??= Cli.CommandLink.LoginPath();

    private static async Task<(int Code, string Output)> RunCliAsync(string cli, IEnumerable<string> args)
    {
        ProcessStartInfo psi;
        if (cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi = new ProcessStartInfo("cmd.exe");
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(cli);
        }
        else psi = new ProcessStartInfo(cli);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        // an npm install starts with `#!/usr/bin/env node`: it needs the login shell's PATH to find node
        if (!OperatingSystem.IsWindows())
            psi.Environment["PATH"] = string.Join(':', LoginPath().Append(Path.GetDirectoryName(cli)!)
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)).Distinct());
        using var p = Process.Start(psi);
        if (p is null) return (-1, "could not start " + cli);
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return (-1, $"`{Path.GetFileName(cli)}` did not answer within 30 seconds");
        }
        return (p.ExitCode, (await outTask) + (await errTask));
    }

    // ---------------------------------------------------------------- files

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool SamePath(string a, string b)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), cmp); }
        catch { return string.Equals(a, b, cmp); }
    }

    /// <summary>The file as a JSON object (an empty one when it doesn't exist or is empty), or null (with why) when it can't be read
    /// as one: such a file is never written.</summary>
    private static JsonObject? ReadObject(string path, out string? why)
    {
        why = null;
        try
        {
            if (!File.Exists(path)) return new JsonObject();
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            if (JsonNode.Parse(text) is JsonObject o) return o;
            why = "not an object";
        }
        catch (JsonException ex) { why = "line " + (ex.LineNumber + 1); }
        catch (Exception ex) { why = ex.Message; }
        return null;
    }

    private static string RealPath(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.LinkTarget is not null && fi.ResolveLinkTarget(returnFinalTarget: true) is { } t) return t.FullName;
        }
        catch { }
        return path;
    }

    /// <summary>A one-time copy of the file as it was before BrAIn first changed it.</summary>
    private static void Backup(string path, bool wanted)
    {
        if (!wanted || !File.Exists(path)) return;
        var backup = path + ".before-brain";
        // These files can hold API keys: the copy is the user's alone (0600) whatever the original's mode, made new (never
        // written through something already at that name). One left by an earlier version is tightened the same way.
        if (File.Exists(backup))
        {
            try { if (!OperatingSystem.IsWindows() && new FileInfo(backup).LinkTarget is null) File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { }
            return;
        }
        try
        {
            var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var src = new FileStream(RealPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var dst = new FileStream(backup, opts);
            try { src.CopyTo(dst); dst.Dispose(); }
            catch
            {
                dst.Dispose();
                try { File.Delete(backup); } catch { }   // a half-made copy must not count as the one-time backup
                throw;
            }
        }
        catch (Exception ex) { BrowserController.Log($"ai connect: backup of {path}: {ex.Message}"); }
    }

    /// <summary>Replaces the file in one step, keeping its permissions (a new file is private to the user) and writing through a
    /// symlink to the file it points at.</summary>
    private static void Write(string path, string text)
    {
        var target = RealPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + "." + Environment.ProcessId + ".brain-tmp";
        var opts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            opts.UnixCreateMode = File.Exists(target) ? File.GetUnixFileMode(target) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var fs = new FileStream(tmp, opts))
            {
                fs.Write(new UTF8Encoding(false).GetBytes(text + "\n"));
                fs.Flush(true);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }
}
