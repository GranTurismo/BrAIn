using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BrAIn.Browser;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BrAIn.Cli;

/// <summary>Where the running browser listens for the <c>brain</c> command. One per data folder, so a test copy of BrAIn
/// with its own home folder has its own, and so does every profile (Profiles: `brain --profile X …`). BRAIN_SOCKET overrides it.</summary>
internal static class ControlPaths
{
    /// <summary>The data folder of the profile this process runs.</summary>
    internal static string StoreDir() => Profiles.StoreDir;

    internal static string Socket()
    {
        var env = Environment.GetEnvironmentVariable("BRAIN_SOCKET");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Socket(StoreDir());
    }

    /// <summary>The socket of the BrAIn running the profile kept in <paramref name="storeDir"/>.</summary>
    internal static string Socket(string storeDir)
    {
        if (OperatingSystem.IsWindows() && WindowsSocket(storeDir) is { } w) return w;
        var p = Path.Combine(storeDir, "brain.sock");
        if (Encoding.UTF8.GetByteCount(p) < 100) return p; // sun_path holds 104 (macOS) / 108 (Linux) bytes
        // a data folder with a very long path: a short private place, named after that folder so two never share a socket
        var tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(storeDir)))[..12].ToLowerInvariant();
        return Path.Combine(FallbackDir(), tag + ".sock");
    }

    /// <summary>
    /// Windows: the socket is kept out of %LOCALAPPDATA%, in <c>%USERPROFILE%\.brain</c>, named after the data folder it
    /// belongs to. An AI app installed as an app package (MSIX: Claude Desktop) and every program it starts, its
    /// <c>BrAIn.exe mcp</c> included, get the package's own view of AppData, and a Unix socket cannot be connected to through
    /// that view (WSAEINVAL, "An invalid argument was supplied"). Up to 1.21.0 the socket was <c>brain.sock</c> in the data
    /// folder, so such an app never reached the BrAIn that was open. The user's profile folder outside AppData is the same
    /// folder for everybody, and as private: other accounts cannot open it.
    /// </summary>
    private static string? WindowsSocket(string storeDir)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return null;
            var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storeDir)).ToLowerInvariant();
            var tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
            var p = Path.Combine(home, ".brain", tag + ".sock");
            return Encoding.UTF8.GetByteCount(p) < 100 ? p : null; // sun_path holds 108 bytes on Windows
        }
        catch { return null; }
    }

    /// <summary>Windows: where 1.21.0 kept the socket (see <see cref="WindowsSocket"/>).</summary>
    internal static string OldWindowsSocket(string storeDir) => Path.Combine(storeDir, "brain.sock");

    /// <summary>The short folder for the sockets of data folders with long paths (every profile but the main one on macOS).
    /// It can sit where other accounts may create things (TMPDIR may be /tmp), so the browser only listens there once
    /// <see cref="Posix.EnsurePrivateDir"/> has found it to be this user's own 0700 folder.</summary>
    internal static string FallbackDir()
    {
        // Windows: the temporary folder is already the user's own (%LOCALAPPDATA%\Temp)
        if (OperatingSystem.IsWindows()) return Path.Combine(Path.GetTempPath(), "BrAIn-sock");
        var run = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return !string.IsNullOrEmpty(run) && Directory.Exists(run) ? Path.Combine(run, "brain") : Path.Combine(Path.GetTempPath(), $"brain-{Posix.geteuid()}");
    }

    internal static string DaemonLog() => Path.Combine(StoreDir(), "brain-daemon.log");
}

/// <summary>
/// The running browser's end of the <c>brain</c> command: a Unix socket in BrAIn's private data folder (on Windows too, where the
/// same kind of socket exists since Windows 10 1803: %LOCALAPPDATA%\BrAIn\brain.sock). Every connection
/// starts with one line saying what it wants:
///
///   <c>mcp</c>            the MCP protocol, newline-delimited JSON-RPC: the same tools, the same safety checks and the same
///                         activity log as an MCP client on stdio (the CLI and <c>brain mcp</c> use this)
///   <c>info</c>           one JSON line: pid, version, whether it is headless, its display
///   <c>view W H</c>       headless only: size the window to W×H at the screen's top-left corner (the terminal viewer)
///   <c>warm</c>           wait until the page answers evaluations (right after a start)
///   <c>grid K M CSS</c>   headless only: the text layer for a terminal without pictures (TextGridJs)
///   <c>frame</c>          macOS headless: a JSON line {w,h,len} and the window's pixels (BGRx)
///   <c>input JSON</c>     macOS headless: one mouse / key / text event for the invisible window
///   <c>front</c>          bring the window to the front (out of the Windows tray when it is hidden there)
///   <c>open URL</c>       the same, and open the address in a new tab
///   <c>hide</c>           Windows: send the window to the tray, as its close button does
///   <c>quit</c>           close the browser
///
/// Only the account that runs the browser can connect: the folder is private (0700), the socket is 0600 and the peer's uid is
/// checked. That gives nothing a same-user program could not already do by starting BrAIn as an MCP server itself.
/// (Windows: the socket is in %USERPROFILE%\.brain, see <see cref="ControlPaths.Socket(string)"/> for why it is not in AppData.)
/// </summary>
internal sealed class ControlServer : IDisposable
{
    private readonly BrowserController _browser;
    private readonly IServiceProvider _services;
    private readonly McpServerOptions _options;
    private readonly ILoggerFactory _logs;
    private readonly Socket _listen;
    private readonly string _path;
    private readonly CancellationTokenSource _stop = new();

    private ControlServer(BrowserController browser, IServiceProvider services, McpServerOptions options, ILoggerFactory logs,
        Socket listen, string path)
    {
        _browser = browser; _services = services; _options = options; _logs = logs; _listen = listen; _path = path;
    }

    /// <summary>Starts listening, or returns null (logged) when another BrAIn already answers on the socket or it cannot be made.</summary>
    internal static ControlServer? Start(BrowserController browser, IServiceProvider services, McpServerOptions options, ILoggerFactory logs)
    {
        var path = ControlPaths.Socket();
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            // Windows: every place is inside the user's own profile, which other accounts cannot open
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(dir);
                if (Path.GetFileName(dir) == ".brain")
                    try { new DirectoryInfo(dir).Attributes |= FileAttributes.Hidden; } catch { }
            }
            else if (Path.TrimEndingDirectorySeparator(dir) == Path.TrimEndingDirectorySeparator(ControlPaths.FallbackDir()))
            {
                // a shared place: another account could have made this folder first (to read, or answer in our place)
                if (!Posix.EnsurePrivateDir(dir, out var why))
                {
                    BrowserController.Log("brain command: will not listen in " + dir + ": " + why);
                    return null;
                }
            }
            else
            {
                Directory.CreateDirectory(dir);
                try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
            }
            // (Windows: a socket file is a reparse point that not every file call sees, so the question is always asked there)
            if (OperatingSystem.IsWindows() || File.Exists(path))
            {
                // A live BrAIn already owns it (a second window started by hand, or an MCP client's copy): leave it alone.
                if (Answers(path))
                {
                    BrowserController.Log("brain command: another BrAIn already listens on " + path + " - this one does not");
                    return null;
                }
                try { File.Delete(path); } // left behind by a crash
                catch (Exception) when (OperatingSystem.IsWindows()) { /* nothing there, or bind says why below */ }
            }
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Bind(new UnixDomainSocketEndPoint(path));
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            s.Listen(16);
            var server = new ControlServer(browser, services, options, logs, s, path);
            _ = Task.Run(server.AcceptLoop);
            BrowserController.Log("brain command: listening on " + path
                + (WinPackage.Name() is { } pkg ? " (this BrAIn runs inside the app package " + pkg + ")" : ""));
            if (OperatingSystem.IsWindows())
            {
                // the socket file 1.21.0 left in the data folder: nothing listens there any more
                var old = ControlPaths.OldWindowsSocket(ControlPaths.StoreDir());
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(old); } catch { }
            }
            return server;
        }
        catch (Exception ex)
        {
            BrowserController.Log("brain command: cannot listen on " + path + ": " + ControlClient.Describe(ex)
                + (WinPackage.Name() is { } pkg ? " (this BrAIn runs inside the app package " + pkg + ")" : ""));
            return null;
        }
    }

    private static bool Answers(string path)
    {
        try
        {
            using var c = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            c.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch { return false; }
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket c;
            try { c = await _listen.AcceptAsync(_stop.Token); }
            catch { if (_stop.IsCancellationRequested) return; await Task.Delay(50); continue; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(Socket c)
    {
        try
        {
            if (!PeerIsUs(c)) { c.Dispose(); return; }
            await using var ns = new NetworkStream(c, ownsSocket: true);
            var line = await ReadLineAsync(ns, TimeSpan.FromSeconds(10));
            if (line is null) return;
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (parts.FirstOrDefault())
            {
                case "mcp":
                    {
                        var transport = new StreamServerTransport(ns, ns, "brain-cli", _logs);
                        await using var server = McpServer.Create(transport, _options, _logs, _services);
                        await server.RunAsync(_stop.Token);
                        break;
                    }
                case "info":
                    await Reply(ns, Info());
                    break;
                case "view" when parts.Length >= 3 && int.TryParse(parts[1], out var w) && int.TryParse(parts[2], out var h):
                    await Reply(ns, _browser.SetHeadlessViewSize(w, h));
                    break;
                case "grid" when parts.Length >= 4 && int.TryParse(parts[1], out var gk) && int.TryParse(parts[2], out var gm) && int.TryParse(parts[3], out var gc):
                    await Reply(ns, await _browser.TextGridAsync(gk, gm, gc));
                    break;
                case "focusat" when parts.Length >= 3 && int.TryParse(parts[1], out var fx) && int.TryParse(parts[2], out var fy):
                    await Reply(ns, _browser.FocusAt(fx, fy));
                    break;
                case "frame":
                    {
                        // macOS terminal mode: one JSON line {w,h,len}, then the BGRx pixels
                        var (fw, fh, px) = await _browser.MacFrameAsync();
                        await Reply(ns, JsonSerializer.Serialize(new { w = fw, h = fh, len = px?.Length ?? 0 }));
                        if (px is not null) { await ns.WriteAsync(px); await ns.FlushAsync(); }
                        break;
                    }
                case "input" when parts.Length >= 2:
                    {
                        var json = line.Trim()[6..];
                        string res;
                        try { res = await _browser.MacInputAsync(JsonDocument.Parse(json).RootElement); }
                        catch (Exception ex) { res = JsonSerializer.Serialize(new { error = ex.Message }); }
                        await Reply(ns, res);
                        break;
                    }
                case "warm":
                    await Reply(ns, await _browser.WarmUpAsync());
                    break;
                case "reprofile":
                    // another profile's window renamed, recoloured, added or deleted a profile
                    await Reply(ns, _browser.ProfilesChangedElsewhere());
                    break;
                case "front":
                    // another profile's window asked for this one (Profiles.Open)
                    await Reply(ns, _browser.BringToFront());
                    break;
                case "hide":
                    // what the window's close button does on Windows: into the tray, BrAIn runs on (`brain hide`)
                    await Reply(ns, _browser.HideWindow());
                    break;
                case "open" when parts.Length >= 2:
                    {
                        // BrAIn was started again with an address while this one runs (Program.cs): it opens here, in a new tab
                        var address = line.Trim()[5..].Trim();
                        _browser.BringToFront();
                        string res;
                        try { await _browser.NewTabAsync(address); res = "{\"ok\":true}"; }
                        catch (Exception ex) { res = JsonSerializer.Serialize(new { error = ex.Message }); }
                        await Reply(ns, res);
                        break;
                    }
                case "quit":
                    await Reply(ns, "{\"ok\":true}");
                    _ = Task.Run(async () => { await Task.Delay(100); _browser.CloseAllWindows(); });
                    break;
                default:
                    await Reply(ns, "{\"error\":\"unknown request\"}");
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) { BrowserController.Log("brain command: " + ex.Message); }
    }

    private string Info() => JsonSerializer.Serialize(new
    {
        pid = Environment.ProcessId,
        version = typeof(ControlServer).Assembly.GetName().Version?.ToString(3) ?? "",
        os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsWindows() ? "windows" : "other",
        headless = Headless.Active,
        display = Headless.Active ? Headless.Display : null,
        xauthority = Headless.Active ? Headless.XAuthority : null,
        screen = Headless.Active ? new[] { Headless.ScreenW, Headless.ScreenH } : null,
        store = ControlPaths.StoreDir(),
        profile = Profiles.Current.Name,
        title = _browser.Tabs.Active?.LastTitle,
        url = _browser.Tabs.Active?.LastUrl,
        tabs = _browser.Tabs.All.Count(),
        ready = _browser.CliState.Ready,
        failed = _browser.CliState.Error,
    });

    private static async Task Reply(Stream s, string json)
    {
        var b = Encoding.UTF8.GetBytes(json + "\n");
        await s.WriteAsync(b);
        await s.FlushAsync();
    }

    /// <summary>One line, read byte by byte so nothing after it (the MCP stream) is consumed.</summary>
    private static async Task<string?> ReadLineAsync(Stream s, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buf = new List<byte>(64);
        var one = new byte[1];
        while (buf.Count < 1 << 20) // an input line can carry a paste
        {
            int n;
            try { n = await s.ReadAsync(one, cts.Token); }
            catch (OperationCanceledException) { return null; }
            if (n == 0) return null;
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buf.ToArray());
            buf.Add(one[0]);
        }
        return null;
    }

    /// <summary>The connecting process runs as the same user (Linux SO_PEERCRED, macOS LOCAL_PEERCRED). The folder
    /// permissions already keep others out; this is the second lock.</summary>
    private static bool PeerIsUs(Socket c)
    {
        // Windows has no peer credentials on these sockets; the socket file sits in the user's own profile folder
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            var me = Posix.geteuid();
            if (OperatingSystem.IsLinux())
            {
                var cred = new byte[12]; // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
                var n = c.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred);
                return n >= 8 && BitConverter.ToUInt32(cred, 4) == me;
            }
            if (OperatingSystem.IsMacOS())
            {
                var cred = new byte[76]; // struct xucred { u_int cr_version; uid_t cr_uid; short cr_ngroups; gid_t cr_groups[16]; }
                var n = c.GetRawSocketOption(0 /* SOL_LOCAL */, 1 /* LOCAL_PEERCRED */, cred);
                return n >= 8 && BitConverter.ToUInt32(cred, 4) == me;
            }
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException)
        {
            return true; // the private folder still protects it
        }
        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listen.Dispose(); } catch { }
        try { File.Delete(_path); } catch { }
    }
}
