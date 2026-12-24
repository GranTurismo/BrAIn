using BrAIn.Browser;
using BrAIn.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace BrAIn;

public static class Program
{
    // STA is mandatory: WebView2's CreateCoreWebView2EnvironmentWithOptions
    // fails with RPC_E_CHANGED_MODE on the default MTA main thread.
    // Must be a synchronous entry point — the attribute is ignored on
    // async Main because the compiler synthesizes the real entry point.
    [STAThread]
    public static int Main(string[] args)
    {
        // macOS without TMPDIR (started by an AI app, over ssh, by launchd): temporary files go to the user's private
        // temporary folder, not the shared /tmp (Cli/Posix.cs). First, before anything asks where temporary files go.
        if (OperatingSystem.IsMacOS()) Cli.Posix.UsePrivateTempDir();
        // --profile <name|id>: which profile this process runs (Browser/Profiles.cs); everything below keeps its data in that profile's folder
        args = Profiles.TakeArgs(args, out var profileError);
        if (profileError is null && !Profiles.Current.IsMain && OperatingSystem.IsMacOS() && args.Contains("--no-toolbar"))
            profileError = "--no-toolbar can't be used with a profile other than the main one on macOS: pages would use the main profile's sign-ins.";
        if (profileError is not null)
        {
            if (OperatingSystem.IsWindows()) AttachConsole(-1);
            Console.Error.WriteLine("BrAIn: " + profileError);
            return 2;
        }
        // `brain open …`, `brain view`, …: the command line talks to the running browser (starting one when needed) and
        // never opens a window of its own.
        // Plain `brain` typed in a terminal on a machine with no display: there is no window to open here, so say how it is
        // used instead of starting an invisible browser in the foreground (`BrAIn --headless` still does that on purpose).
        if (OperatingSystem.IsLinux() && args.Length == 0 && !Cli.Headless.HasDisplay() && Cli.Posix.IsTty(0) && Cli.Posix.IsTty(1))
            args = ["help"];
        if (Cli.CliMain.IsCommand(args))
        {
            // (`mcp` is started by an AI app with pipes of its own: no console to attach to, and nothing may be printed to one)
            if (OperatingSystem.IsWindows() && args[0] != "mcp") AttachConsole(-1);
            var rc = Cli.CliMain.Run(args);
            Environment.Exit(rc);
            return rc;
        }
        // Windows: one BrAIn per profile. Whoever else starts the program becomes a way into that one (see WindowsRole).
        if (OperatingSystem.IsWindows() && WindowsRole(args) is { } done)
        {
            Environment.Exit(done);
            return done;
        }
        var code = MainAsync(args).GetAwaiter().GetResult();
        Profiles.MarkClosed();
        // Whatever is still parked (the MCP reader on stdin, WebKit helper threads) must not keep a closed browser alive.
        Environment.Exit(code);
        return code;
    }

    private static async Task<int> MainAsync(string[] args)
    {
        // A GUI-subsystem exe gets no console on Windows; when the user asks
        // for CLI output, reattach to the console they launched us from so
        // the text actually reaches their terminal. No-op elsewhere — MCP
        // clients give us pipes, not consoles.
        if (OperatingSystem.IsWindows() &&
            (args.Contains("--help") || args.Contains("-h") ||
             args.Contains("--version") || args.Contains("--verbose")))
            AttachConsole(-1); // ATTACH_PARENT_PROCESS

        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.Error.WriteLine("""
                BrAIn - AI-controllable browser (Photino.NET + MCP server)

                Usage: BrAIn [options] [url]

                  url                 Initial URL to open (default: built-in new tab page)
                  --cdp-port <port>   Force a fixed CDP debugging port (Windows)
                  --no-toolbar        Do not inject the BrAIn toolbar into pages
                  --grant-permissions Auto-allow camera/mic/location/etc. without asking
                                      (default: sites show a permission prompt)
                  --no-fullscreen     Do not open in full screen
                  --background        (Windows) start in the tray without showing the window; this is
                                      how BrAIn starts with Windows
                  --window            (Windows) be the browser even when started with a pipe on stdin
                  --standalone        (Windows) the pre-1.21 way: a BrAIn of its own for the MCP client
                                      that started it, closed when that client disconnects; no tray,
                                      and a temporary profile while another BrAIn is open
                  --profile <name>    Run this profile: its own sign-ins, passwords, history, bookmarks,
                                      site scripts and settings (default: the main profile; also
                                      BRAIN_PROFILE). Works for the command line too: brain --profile Work open …
                  --no-split          Keep the toolbar inside the page instead of in
                                      its own native view above it (also BRAIN_SPLIT=0)
                  --selftest-tabs     Run the tab-switching self-test, write selftest-tabs.txt, exit
                                      (--selftest-quiet skips the result dialog on Windows;
                                      --selftest-evict also exercises the opt-in live-view cap)
                  --headless          (Linux) run on an invisible screen of its own: automatic when
                                      there is no display (a server, a container, an SSH login)
                  --version           Print version

                  Windows, PC joined to a company: Microsoft's sign-in pages may use the Windows account, as in Edge.
                  BRAIN_WORK_SIGNIN=0 turns that off.

                Command line (talks to the running BrAIn, starts one when needed):
                  BrAIn help          every command: open, read, snap, click, type, shot, tabs,
                                      view (the browser live in your terminal), mcp, …

                MCP: point your MCP client at `BrAIn mcp`. It attaches to the BrAIn
                that is open (your tabs, your sign-ins) and starts it when it is
                not. On macOS and Linux, pointing a client at the executable itself
                gives that client a BrAIn of its own. All diagnostics go to stderr.
                """);
            return 0;
        }

        if (args.Contains("--version"))
        {
            Console.Error.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0");
            return 0;
        }

        // Linux: without a usable OpenSSL the .NET runtime abort()s the whole process the first time anything needs crypto or TLS
        // (the update check, a favicon hash, the vault) — a few seconds in, uncatchable. Say what is missing instead.
        if (OperatingSystem.IsLinux() && !Browser.Linux.LinuxPreflight.Ok()) return 1;

        // --daemon: started in the background by `brain start` (or any brain command that found no browser running). It has no
        // MCP client on stdio, leaves the terminal's session and outlives the login that started it.
        var daemon = args.Contains("--daemon") && !OperatingSystem.IsWindows();
        // first leave the terminal's session, so nothing started below (the X server!) gets its hang-up at logout
        if (daemon) Cli.Headless.Detach();
        // Linux with no display: bring an invisible screen (Xvfb) before anything touches GTK.
        var headless = false;
        if (OperatingSystem.IsLinux() && (args.Contains("--headless") || !Cli.Headless.HasDisplay()))
        {
            if (!Cli.Headless.Start(Cli.ControlPaths.StoreDir(), daemon, out var why))
            {
                Console.Error.WriteLine("[BrAIn] " + why);
                return 1;
            }
            headless = true;
            BrowserController.Log($"headless: invisible screen {Cli.Headless.Display}");
        }
        // macOS: there is always a screen, but `brain view` wants BrAIn without a window (an invisible one, Mac/MacView.cs)
        if (OperatingSystem.IsMacOS() && args.Contains("--headless"))
        {
            headless = true;
            Cli.Headless.MarkActive();
            BrowserController.Log("headless: no visible window (terminal mode)");
        }

        // Relaunched after an update: the other profiles that were open come back too (Browser/Profiles.cs)
        if (!headless && !daemon && !args.Contains("--selftest-tabs") && !Profiles.ReopenAfterUpdate()) return 0;

        var selfTest = args.Contains("--selftest-tabs");
        var standalone = OperatingSystem.IsWindows() && Standalone(args);
        if (selfTest && args.Contains("--selftest-evict")) Environment.SetEnvironmentVariable("BRAIN_MAXLIVE", "3"); // opt-in cap to exercise eviction
        BrowserController.Mark("main");
        // fullscreen needs a window manager, which the invisible screen does not have
        var controller = new BrowserController(headless && !args.Contains("--no-fullscreen") ? [.. args, "--no-fullscreen"] : args)
        {
            Headless = headless,
            NoTray = selfTest || standalone,
        };
        BrowserController.Mark("controller ready");
        // macOS: an updated or dragged-in app has no installer step, so it links its own `brain` command (Cli/CommandLink.cs)
        if (!selfTest) Cli.CommandLink.EnsureLater();
        var selfTestFails = 0;
        if (selfTest)
            _ = Task.Run(async () =>
            {
                var run = SelfTest.RunTabsAsync(controller);
                if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromMinutes(4))) == run) selfTestFails = await run;
                else
                {
                    selfTestFails = 99;
                    BrowserController.Log("selftest: timed out after 4 minutes");
                    controller.CloseAllWindows();
                }
            });

        // MCP host on a background thread; stdio transport must keep stdout
        // clean, so all logging is pushed to stderr.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = Array.Empty<string>(),
            DisableDefaults = true,
        });
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(args.Contains("--verbose") ? LogLevel.Information : LogLevel.Warning);
        builder.Services.AddSingleton(controller);
        builder.Services.AddSingleton(controller.Tabs);
        builder.Services.AddSingleton(controller.Activity);
        builder.Services.AddSingleton(controller.Flows);
        builder.Services.AddSingleton(controller.Apis);
        builder.Services.AddSingleton(controller.Scripts);
        // stdio MCP only when an MCP client is really on the other end (a pipe or socket). A desktop launch hands us /dev/null or
        // a terminal: a stdio session would end at once, and stopping the host would dispose the services the `brain` command's
        // sessions run on. On Windows the browser itself only speaks stdio with --standalone: an AI app that starts the program
        // gets the bridge to the one running BrAIn instead (WindowsRole), and never reaches this point.
        var clientPipe = StdinIsClientPipe();
        var useStdio = !daemon && clientPipe && (!OperatingSystem.IsWindows() || standalone);
        var mcp = builder.Services.AddMcpServer(ToolSet.Configure);
        // stdin wrapped so the moment the client goes away (EOF) is known: the SDK waits for running calls before the session
        // ends, so an approval card or a "your turn" request still open kept a disconnected browser alive for its full 90 s.
        if (useStdio)
            mcp.WithStreamServerTransport(new EofSignalStream(Console.OpenStandardInput(), () =>
            {
                // Only a real client hanging up ends the questions
                if (!clientPipe) return;
                try { controller.Belt.Close(); } catch { }
                try { controller.Handoff.CancelAll(); } catch { }
            }), Console.OpenStandardOutput());
        mcp
            .WithBrainTools()
            // Record every tool call (primitives and flow_* alike) in calls.jsonl.
            .WithRequestFilters(f => f.AddCallToolFilter(ActivityRecorder.Create(controller, controller.Activity)));

        var host = builder.Build();

        // Saved flows become real MCP tools: hand the live tool list to the
        // flow service, which adds/removes flow_* entries (the SDK announces
        // each change to the client via tools/list_changed).
        ModelContextProtocol.Server.McpServerOptions? mcpOptions = null;
        try
        {
            mcpOptions = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ModelContextProtocol.Server.McpServerOptions>>().Value;
            mcpOptions.ToolCollection ??= new ModelContextProtocol.Server.McpServerPrimitiveCollection<ModelContextProtocol.Server.McpServerTool>();
            controller.Flows.Attach(mcpOptions.ToolCollection);
            controller.Apis.Attach(mcpOptions.ToolCollection);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[BrAIn] flows unavailable: {ex.Message}"); }

        // The way in for the `brain` command and, through `BrAIn mcp`, for every AI app: the same tools and checks over a private
        // Unix socket. (Not for a --standalone copy: that one belongs to the client on its stdio alone.)
        Cli.ControlServer? control = null;
        if (mcpOptions is not null && !selfTest && !standalone)
            control = Cli.ControlServer.Start(controller, host.Services, mcpOptions, host.Services.GetRequiredService<ILoggerFactory>());
        if (daemon && control is null)
        {
            // a background browser nobody can reach would only be in the way (the reason is logged above)
            Console.Error.WriteLine("[BrAIn] the control socket could not be opened, so this background browser could not be used: exiting");
            Cli.Headless.Stop();
            return 1;
        }

        // SIGTERM (kill, systemctl stop, shutdown) and SIGINT (Ctrl+C in the terminal that started it) close the browser
        // properly. Without this the hosting layer takes them: it stops the services the brain command's sessions run on and
        // leaves the window running.
        PosixSignalRegistration? sigTerm = null, sigInt = null;
        if (!OperatingSystem.IsWindows())
        {
            void Close(PosixSignalContext c) { c.Cancel = true; controller.CloseAllWindows(); }
            try
            {
                sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Close);
                sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Close);
            }
            catch { /* not supported: keep the defaults */ }
        }

        // stdio MCP servers exit when the client closes stdin — the transport
        // stops the host, and we close the windows so the process doesn't
        // linger as a zombie with no server attached. But only when stdin is
        // actually a client pipe: Finder/Dock launches hand us /dev/null (a
        // character device), which EOFs instantly and would otherwise kill
        // the window the moment the app opens.
        if (useStdio && clientPipe)
            host.Services.GetRequiredService<IHostApplicationLifetime>()
                .ApplicationStopped.Register(controller.CloseAllWindows);
        // The host is stopping (the client went away, SIGTERM, the window closed): an approval card or a "your turn" request
        // still open belongs to a call nobody will read. Answer them now — the host waits for running calls before it stops,
        // so an open card kept a disconnected browser alive for the card's full 90 s, still clickable for a gone agent.
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
        {
            try { controller.Belt.Close(); } catch { }
            try { controller.Handoff.CancelAll(); } catch { }
        });

        var hostTask = Task.Run(() => host.RunAsync());

        int exitCode = 0;
        try
        {
            // Blocks until the browser window closes (runs the OS message loop).
            controller.RunWindow();
            BrowserController.Mark("window loop ended");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[BrAIn] fatal: {ex}");
            exitCode = 1;
        }
        finally
        {
            // The window is gone, so the app is done. The MCP host gets a short moment to say goodbye, but it is never
            // waited for: its stdin reader cannot be cancelled, so while the client keeps the pipe open StopAsync can
            // take its full timeout or never return at all — which used to leave a windowless process lingering for
            // seconds, or for good. It stops on its own thread; the process ends right after (see Main).
            var stopped = Task.Run(async () =>
            {
                try { await host.StopAsync(TimeSpan.FromSeconds(1)); }
                catch { /* shutting down anyway */ }
            });
            await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(1.5)));
            control?.Dispose();
            Cli.Headless.Stop();
            sigTerm?.Dispose(); // (also keeps both registrations alive until here)
            sigInt?.Dispose();
            BrowserController.Mark("exiting");
        }
        return selfTest ? Math.Max(exitCode, selfTestFails) : exitCode;
    }

    private static bool Standalone(string[] args)
        => args.Contains("--standalone") || Environment.GetEnvironmentVariable("BRAIN_STANDALONE") is "1" or "true";

    /// <summary>Held for the life of the process by the BrAIn that runs a profile (Windows).</summary>
    private static Mutex? s_single;

    /// <summary>
    /// Windows: what this start of the program is. Null: it is the browser (the one BrAIn of its profile). Otherwise the exit code
    /// of what it did instead:
    ///  - started by an AI app (stdin is the app's pipe) without the `mcp` word, as entries written before 1.21 are: the same bridge
    ///    as `BrAIn mcp`. Up to 1.20 this opened a second BrAIn, which could not share the saved profile and so started signed out
    ///    of everything with none of the person's tabs.
    ///  - started while this profile's BrAIn already runs (the desktop shortcut while it sits in the tray, a second double click):
    ///    that one comes to the front, opens the address given here in a new tab, and this process ends.
    /// --selftest-tabs, --standalone and --help / --version keep out of it.
    /// </summary>
    private static int? WindowsRole(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (args.Contains("--selftest-tabs") || args.Contains("--help") || args.Contains("-h") || args.Contains("--version")) return null;
        if (Standalone(args)) return null;
        if (!args.Contains("--window") && StdinIsClientPipe())
        {
            BrowserController.Log("started by an AI app without `mcp`: attaching it to the running BrAIn (this process is the bridge)");
            return Cli.LazyMcp.Run();
        }
        try
        {
            var store = Cli.ControlPaths.StoreDir();
            var tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(store.ToLowerInvariant())))[..16];
            s_single = new Mutex(true, "Local\\BrAIn-" + tag, out var first);
            // The address to open, if one was given (--cdp-port takes the next word)
            string? url = null;
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--cdp-port") { i++; continue; }
                if (!args[i].StartsWith('-')) { url = args[i]; break; }
            }
            // Another BrAIn holds the profile (or is just starting: it listens a moment after it took the mutex)
            var until = DateTime.UtcNow.AddSeconds(first ? 0 : 20);
            do
            {
                if (Cli.ControlClient.GetInfo() is { } running)
                {
                    try { AllowSetForegroundWindow(running.Pid); } catch { }
                    // started for the tray while it is already running (the entry Windows runs at sign-in): nothing to bring up
                    if (!args.Contains("--background") || url is not null)
                        Cli.ControlClient.Ask(url is null ? "front" : "open " + url, TimeSpan.FromSeconds(15));
                    return 0;
                }
                if (!first)
                {
                    // the one that held the profile may have been closing: once it is gone, this start is the browser
                    try { first = s_single.WaitOne(250); }
                    catch (AbandonedMutexException) { first = true; }
                }
            } while (!first && DateTime.UtcNow < until);
            if (!first)
            {
                var why = $"nothing answers on {Cli.ControlPaths.Socket()} ({Cli.ControlClient.LastError ?? "no reply"}); this start is {Cli.WinPackage.Describe()}";
                if (args.Contains("--background"))
                {
                    // Started for the tray (by an AI app's bridge, or by Windows at sign-in). A second BrAIn next to the one that
                    // holds the profile gets a temporary profile and no socket: hidden, signed out, and out of everybody's reach.
                    // Up to 1.21.0 every failed tool call left one of those behind.
                    BrowserController.Log("another BrAIn holds this profile but does not answer: " + why + ". Started for the tray, so no second BrAIn is started next to it");
                    return 3;
                }
                // The other one never answered (older than 1.21, or stuck): start anyway, as before
                BrowserController.Log("another BrAIn holds this profile but does not answer: " + why + ". Starting next to it");
                s_single.Dispose();
                s_single = null;
            }
        }
        catch (Exception ex) { BrowserController.Log("single instance check: " + ex.Message); }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("user32")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>
    /// True when stdin is a pipe/socket — i.e. an MCP client spawned us and
    /// its disconnect should end the process. Character devices (/dev/null on
    /// Finder launch, a TTY on terminal launch) and unreadable stdin mean
    /// "standalone": the window outlives stdin.
    /// </summary>
    private static bool StdinIsClientPipe()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // FILE_TYPE_PIPE; consoles and NUL report FILE_TYPE_CHAR.
                return GetFileType(GetStdHandle(-10)) == 3;
            }
            if (OperatingSystem.IsLinux())
            {
                // struct stat is laid out differently here, so ask /proc what fd 0 is: "pipe:[n]" / "socket:[n]" is a
                // client; /dev/null (desktop launch), a tty or a file is "standalone".
                var target = new FileInfo("/proc/self/fd/0").LinkTarget ?? "";
                return target.StartsWith("pipe:", StringComparison.Ordinal) || target.StartsWith("socket:", StringComparison.Ordinal);
            }
            var buf = new byte[256];
            if (fstat(0, buf) != 0) return true; // can't tell → assume client
            // struct stat: st_mode is a uint16 at offset 4 (st_dev then mode).
            var fmt = BitConverter.ToUInt16(buf, 4) & 0xF000;
            return fmt is 0x1000 or 0xC000; // S_IFIFO | S_IFSOCK
        }
        catch { return true; }
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fstat(int fd, [System.Runtime.InteropServices.Out] byte[] buf);

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern bool AttachConsole(int dwProcessId);

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern uint GetFileType(IntPtr hFile);
}

/// <summary>A read-only stream over the MCP client's stdin that reports, once, when the client has closed it (end of file).</summary>
internal sealed class EofSignalStream(Stream inner, Action onEof) : Stream
{
    private int _signalled;

    private int Seen(int n)
    {
        if (n == 0 && Interlocked.Exchange(ref _signalled, 1) == 0)
            _ = Task.Run(() => { try { onEof(); } catch { } });
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Seen(inner.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Seen(inner.Read(buffer));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => Seen(await inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => Seen(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
