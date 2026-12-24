namespace BrAIn.Browser;

/// <summary>
/// Windows: BrAIn stays running in the tray (Win/WinTray.cs). AI apps attach to this one process (Cli/ControlServer.cs), so the
/// window is only its face: closing it hides it, the tabs and their pages stay alive, and it comes back from the tray icon or from
/// starting BrAIn again. An AI app working in it does NOT bring it back: the window stays in the tray until the person asks for
/// it (pages answer and screenshots work while it is hidden, see scripts/windows/attach-test.ps1). Quit in the tray menu (or an
/// update) ends the process.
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
                    Log("tray: window shown");
                }
                if (activate) Native.Win32.Raise(h);
            });
        }
        catch (Exception ex) { Log("tray: showing the window: " + ex.Message); }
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
    /// menu). Turning it on shows the same warning as the toolbar does and is then remembered like "never turn it off" there.</summary>
    internal void TrayFullAccess(bool on)
    {
        if (on && !ConfirmFullControlNatively(0, remember: true)) return;
        SetFullControl(on, 0, remember: on);
    }

    /// <summary>The tray's trusted sites entry: the list (Mcp/Seatbelt.cs) opens in Notepad; BrAIn reads it again when it is saved.</summary>
    internal void TrayEditTrustedSites()
    {
        var file = Belt.EnsureTrustedFile();
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", "\"" + file + "\"") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Log("trusted sites: the list could not be opened (" + ex.Message + "): " + file); }
    }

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
