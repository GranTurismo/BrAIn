namespace BrAIn.Browser;

/// <summary>
/// Windows: BrAIn stays running in the tray (Win/WinTray.cs). AI apps attach to this one process (Cli/ControlServer.cs), so the
/// window is only its face: closing it hides it, the tabs and their pages stay alive, and it comes back from the tray icon, from
/// starting BrAIn again, or when an AI app starts working in it. Quit in the tray menu (or an update) ends the process.
///
/// Only the main profile's window lives in the tray; another profile's window closes as before. A run with --selftest-tabs,
/// --standalone or BRAIN_TRAY=0 has no tray either.
/// </summary>
public sealed partial class BrowserController
{
    /// <summary>--background: start in the tray, without showing the window (how BrAIn starts with Windows).</summary>
    private bool _startHidden;
    /// <summary>The tray icon belongs to this window.</summary>
    private volatile bool _trayOn;
    /// <summary>The window is hidden and BrAIn runs on.</summary>
    private volatile bool _inTray;
    /// <summary>BrAIn is really closing: the window may go.</summary>
    private volatile bool _quitting;
    /// <summary>When the person last sent the window to the tray (Environment.TickCount64); 0: it started there.</summary>
    private long _hiddenAt;
    private int _trayToldOnce;

    /// <summary>Program.cs: no tray for this run (a self-test, an AI app's own private copy).</summary>
    public bool NoTray { get; init; }

    private bool TrayWanted => IsWindows && !NoTray && !Headless && Profiles.Current.IsMain && Win.WinTray.Wanted;

    /// <summary>Closing the window hides it instead.</summary>
    private bool ClosingHides => _trayOn && !_quitting && OperatingSystem.IsWindows() && Win.WinTray.KeepRunning && Win.WinTray.Active;

    /// <summary>After the window exists (UI thread).</summary>
    private void StartTray()
    {
        if (!TrayWanted || !OperatingSystem.IsWindows()) return;
        _trayOn = true;
        Win.WinTray.Start(this);
        // An installed copy connects itself to Claude once, the first time it runs: afterwards the switches on the new tab page
        // (Connect your AI) and the tray menu are the person's.
        _ = Task.Run(async () =>
        {
            await Task.Delay(6000);
            try
            {
                if (await AiConnect.FirstRunAsync(Win.WinTray.Installed) is { Length: > 0 } said)
                    Win.WinTray.Notify("BrAIn is connected", said);
            }
            catch (Exception ex) { Log("ai connect: first run: " + ex.Message); }
        });
    }

    /// <summary>The window's close button, Alt+F4, the last tab closing (UI thread). True: it was hidden, and must not close.</summary>
    private bool HideToTray()
    {
        if (!ClosingHides) return false;
        var win = _mainWindow;
        if (win is null || win.WindowHandle == IntPtr.Zero) return false;
        try { FlushSession(freeze: false); } catch { }
        try { if (Native.Win32.IsFullScreen) Native.Win32.SetFullScreen(win.WindowHandle, false); } catch { }
        Native.Win32.ShowWindow(win.WindowHandle, 0 /*SW_HIDE*/);
        _inTray = true;
        Interlocked.Exchange(ref _hiddenAt, Environment.TickCount64);
        Log("tray: window hidden, BrAIn keeps running");
        if (Interlocked.Exchange(ref _trayToldOnce, 1) == 0 && !File.Exists(Path.Combine(Profiles.Root, "tray-told")))
        {
            try { File.WriteAllText(Path.Combine(Profiles.Root, "tray-told"), ""); } catch { }
            if (OperatingSystem.IsWindows())
                Win.WinTray.Notify("BrAIn is still running", "It stays in the tray so your AI apps can use it. Click the icon to open it, right-click to quit.");
        }
        return true;
    }

    /// <summary>`brain hide` (control socket): exactly what the window's close button does while the tray keeps BrAIn running.
    /// Refused when closing would end BrAIn instead.</summary>
    internal string HideWindow()
    {
        if (!ClosingHides) return "{\"error\":\"The window can only be hidden where BrAIn stays in the tray (Windows, with the tray icon on).\"}";
        try { InvokeOnUi(() => _mainWindow?.Close()); }
        catch (Exception ex) { return System.Text.Json.JsonSerializer.Serialize(new { error = ex.Message }); }
        return "{\"ok\":true}";
    }

    /// <summary>Brings the window back from the tray; with <paramref name="activate"/> also to the front (any thread).</summary>
    internal void ShowFromTray(bool activate)
    {
        if (!IsWindows) return;
        var win = _mainWindow;
        if (win is null) return;
        try
        {
            InvokeOnUi(() =>
            {
                var h = win.WindowHandle;
                if (h == IntPtr.Zero) return;
                if (_inTray)
                {
                    _inTray = false;
                    Native.Win32.ShowWindow(h, activate ? 5 /*SW_SHOW*/ : 8 /*SW_SHOWNA*/);
                    try { _winTabs?.RefitAll(); } catch { }
                    Log("tray: window shown" + (activate ? "" : " (an AI app is using it)"));
                }
                if (activate) Native.Win32.Raise(h);
            });
        }
        catch (Exception ex) { Log("tray: showing the window: " + ex.Message); }
    }

    /// <summary>An AI app started a tool call while the window is in the tray: it comes back, without taking the keyboard from what the
    /// person is doing, so they see what is done in their browser. (Nothing technical needs it: pages answer and screenshots work
    /// while the window is hidden, see scripts/windows/attach-test.ps1.) A window the person has just sent away stays away for two
    /// minutes.</summary>
    private void ShowForAgent()
    {
        if (!_inTray || !_trayOn) return;
        var hidden = Interlocked.Read(ref _hiddenAt);
        if (hidden != 0 && Environment.TickCount64 - hidden < 120_000) return;
        ShowFromTray(activate: false);
    }

    /// <summary>Ends BrAIn for real: the tray's Quit, the control socket's quit, an update.</summary>
    public void Quit()
    {
        _quitting = true;
        CloseAllWindows();
    }

    internal void TrayNewTab()
    {
        ShowFromTray(activate: true);
        _ = NewTabAsync(null);
    }

    /// <summary>The tray's full access switch. It is the person's own click on the tray menu (no web page and no AI tool reaches that
    /// menu); on, it is remembered like "never turn it off" in the toolbar's warning.</summary>
    internal void TrayFullAccess(bool on) => SetFullControl(on, 0, remember: on);

    internal void TrayConnectAi()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var (apps, problem) = AiConnect.ConnectAsync().GetAwaiter().GetResult();
            Win.WinTray.Notify("Connect your AI", AiConnect.Summary(apps, problem));
        }
        catch (Exception ex) { Log("ai connect: " + ex.Message); }
    }
}
