using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace BrAIn.Browser.Win;

/// <summary>
/// BrAIn in the Windows notification area (the tray). BrAIn is one program that AI apps attach to (Cli/ControlServer.cs), so it has to
/// be there when they need it: closing its window only hides it, it starts with Windows, and this icon is how the person gets the
/// window back, sees that it is running, and quits it for real.
///
/// The icon has a small hidden window and a message loop of its own, on its own thread: the browser's window belongs to Photino, and
/// a menu that waits for a click must not hold that one up. Everything the menu does is handed to the browser (BrowserController.Tray.cs).
///
/// Two choices are kept in tray.json in BrAIn's data folder (they belong to the app, not to a profile):
///   keep       closing the window keeps BrAIn running (default: yes)
///   autostart  start with Windows (default: yes, for an installed copy). The entry itself is the usual one,
///              HKCU\Software\Microsoft\Windows\CurrentVersion\Run, so Windows' own Startup apps page shows and switches it too.
/// BRAIN_TRAY=0 runs BrAIn without any of this (closing the window closes BrAIn, as before 1.21).
/// </summary>
internal static unsafe partial class WinTray
{
    private const string ClassName = "BrAInTray";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "BrAIn";
    private const uint CallbackMessage = 0x8000 + 41; // WM_APP + 41
    private const uint IconId = 1;

    private static BrowserController? _browser;
    private static IntPtr _hwnd, _icon;
    private static uint _taskbarCreated;
    private static Thread? _thread;
    private static uint _threadId;
    private static bool _added;
    private static string? _settingsPath;
    private static bool? _autostartChoice; // what the person chose; null: never asked, the default applies
    private static readonly object _gate = new();

    /// <summary>Closing the window hides it and BrAIn keeps running.</summary>
    internal static bool KeepRunning { get; private set; } = true;

    /// <summary>The icon is in the tray.</summary>
    internal static bool Active => _added;

    /// <summary>False: this run has no tray at all (BRAIN_TRAY=0).</summary>
    internal static bool Wanted => Environment.GetEnvironmentVariable("BRAIN_TRAY") is not ("0" or "false");

    // ---------------------------------------------------------------- start / stop

    internal static void Start(BrowserController browser)
    {
        lock (_gate)
        {
            if (_thread is not null || !Wanted) return;
            _browser = browser;
            LoadSettings();
            _thread = new Thread(Run) { IsBackground = true, Name = "BrAIn tray" };
            if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        // An installed copy starts with Windows unless the person said no. A build run from a developer's folder never
        // registers itself: it would start again at every sign-in from wherever it happened to be built.
        try
        {
            if (_autostartChoice ?? Installed) SetAutostart(true, remember: false);
        }
        catch (Exception ex) { BrowserController.Log("tray: start with Windows: " + ex.Message); }
    }

    /// <summary>Takes the icon away. Called when BrAIn really ends.</summary>
    internal static void Stop()
    {
        try
        {
            if (_added) Remove();
            if (_threadId != 0) PostThreadMessageW(_threadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
        }
        catch { /* ending anyway */ }
    }

    /// <summary>A copy put there by the installer (it has its uninstaller next to it).</summary>
    internal static bool Installed
    {
        get
        {
            try
            {
                var exe = Environment.ProcessPath;
                return exe is not null && File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? "", "Uninstall.exe"));
            }
            catch { return false; }
        }
    }

    // ---------------------------------------------------------------- settings

    private static void LoadSettings()
    {
        _settingsPath = Path.Combine(Profiles.Root, "tray.json");
        try
        {
            if (!File.Exists(_settingsPath) || JsonNode.Parse(File.ReadAllText(_settingsPath)) is not JsonObject o) return;
            if (o["keep"] is JsonValue k && k.TryGetValue<bool>(out var keep)) KeepRunning = keep;
            if (o["autostart"] is JsonValue a && a.TryGetValue<bool>(out var auto)) _autostartChoice = auto;
        }
        catch (Exception ex) { BrowserController.Log("tray: tray.json: " + ex.Message); }
    }

    private static void SaveSettings()
    {
        if (_settingsPath is null) return;
        try
        {
            var o = new JsonObject { ["keep"] = KeepRunning };
            if (_autostartChoice is { } a) o["autostart"] = a;
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, o.ToJsonString());
        }
        catch (Exception ex) { BrowserController.Log("tray: tray.json: " + ex.Message); }
    }

    /// <summary>What Windows runs at sign-in for BrAIn, or null when it has no entry.</summary>
    private static string? AutostartCommand()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) as string;
        }
        catch { return null; }
    }

    internal static bool AutostartOn => AutostartCommand() is { Length: > 0 };

    private static void SetAutostart(bool on, bool remember)
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = Environment.ProcessPath;
        if (remember) { _autostartChoice = on; SaveSettings(); }
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (key is null) return;
        if (!on) { key.DeleteValue(RunName, throwOnMissingValue: false); return; }
        if (string.IsNullOrEmpty(exe) || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return;
        // --background: at sign-in BrAIn goes straight to the tray, without opening its window
        var want = "\"" + exe + "\" --background";
        if (key.GetValue(RunName) as string != want) key.SetValue(RunName, want);
    }

    // ---------------------------------------------------------------- the icon

    private static void Run()
    {
        try
        {
            _threadId = GetCurrentThreadId();
            var instance = GetModuleHandleW(IntPtr.Zero);
            fixed (char* name = ClassName)
            {
                var c = new WindowClass { Size = (uint)sizeof(WindowClass), Proc = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc, Instance = instance, Name = (IntPtr)name };
                RegisterClassExW(ref c);
            }
            // a plain window that is never shown (not a message-only one: those don't hear that the taskbar was made anew)
            _hwnd = CreateWindowExW(0, ClassName, "BrAIn", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("no window (" + Marshal.GetLastPInvokeError() + ")");
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            _icon = LoadTrayIcon();
            // Explorer may not be up yet when BrAIn starts with Windows: it says "TaskbarCreated" when it is, and until then this is retried
            for (var i = 0; i < 20 && !Add(); i++) Thread.Sleep(500);
            BrowserController.Log(_added ? "tray: icon added" : "tray: the icon could not be added (no taskbar yet?); it is added when the taskbar appears");
            while (GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref m);
                DispatchMessageW(ref m);
            }
        }
        catch (Exception ex) { BrowserController.Log("tray: " + ex.Message); }
        finally
        {
            try { if (_added) Remove(); } catch { }
        }
    }

    private static IntPtr LoadTrayIcon()
    {
        try
        {
            // the program's own icon (the one in the taskbar)
            var exe = Environment.ProcessPath;
            if (exe is not null)
            {
                IntPtr small = IntPtr.Zero;
                if (ExtractIconExW(exe, 0, IntPtr.Zero, &small, 1) > 0 && small != IntPtr.Zero) return small;
            }
            var file = BrowserController.ResolveIconPath();
            if (File.Exists(file))
            {
                var size = GetSystemMetrics(49 /*SM_CXSMICON*/);
                var h = LoadImageW(IntPtr.Zero, file, 1 /*IMAGE_ICON*/, size, size, 0x0010 /*LR_LOADFROMFILE*/);
                if (h != IntPtr.Zero) return h;
            }
        }
        catch { /* the stock icon below */ }
        return LoadIconW(IntPtr.Zero, 32512 /*IDI_APPLICATION*/);
    }

    private static NotifyIcon Data(uint flags)
    {
        var d = new NotifyIcon { Size = (uint)sizeof(NotifyIcon), Hwnd = _hwnd, Id = IconId, Flags = flags, CallbackMessage = CallbackMessage, Icon = _icon };
        return d;
    }

    private static void Copy(string text, char* to, int room)
    {
        var n = Math.Min(text.Length, room - 1);
        text.AsSpan(0, n).CopyTo(new Span<char>(to, room));
        to[n] = '\0';
    }

    private static bool Add()
    {
        var d = Data(0x1 /*NIF_MESSAGE*/ | 0x2 /*NIF_ICON*/ | 0x4 /*NIF_TIP*/);
        Copy(Tip(), d.Tip, 128);
        _added = Shell_NotifyIconW(0 /*NIM_ADD*/, &d) != 0;
        return _added;
    }

    private static void Remove()
    {
        var d = Data(0);
        Shell_NotifyIconW(2 /*NIM_DELETE*/, &d);
        _added = false;
    }

    private static string Tip()
    {
        var name = Profiles.Current.IsMain ? "BrAIn" : "BrAIn · " + Profiles.Current.Name;
        return name + " is running. Your AI apps can use this browser.";
    }

    /// <summary>A notification from the tray icon (Windows shows it as a toast). Nothing happens when there is no icon.</summary>
    internal static void Notify(string title, string text)
    {
        try
        {
            if (!_added) return;
            var d = Data(0x10 /*NIF_INFO*/);
            Copy(title, d.InfoTitle, 64);
            Copy(text, d.Info, 256);
            d.InfoFlags = 0x1 /*NIIF_INFO*/ | 0x20 /*NIIF_LARGE_ICON*/;
            Shell_NotifyIconW(1 /*NIM_MODIFY*/, &d);
        }
        catch { /* only a notification */ }
    }

    // ---------------------------------------------------------------- clicks and the menu

    [UnmanagedCallersOnly]
    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (hwnd == _hwnd)
            {
                if (msg == CallbackMessage)
                {
                    switch ((uint)((long)l & 0xffff))
                    {
                        case 0x0202: // WM_LBUTTONUP
                        case 0x0203: // WM_LBUTTONDBLCLK
                            Do(b => b.ShowFromTray(activate: true));
                            break;
                        case 0x0205: // WM_RBUTTONUP
                        case 0x007B: // WM_CONTEXTMENU (the keyboard)
                            Menu();
                            break;
                    }
                    return IntPtr.Zero;
                }
                if (msg == _taskbarCreated && _taskbarCreated != 0) { Add(); return IntPtr.Zero; } // Explorer restarted: its icons are gone
            }
        }
        catch (Exception ex) { BrowserController.Log("tray: " + ex.Message); }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    /// <summary>Off the tray's thread: the browser's own work (its window, its tabs) must never wait for a menu, or the other way round.</summary>
    private static void Do(Action<BrowserController> what)
    {
        var b = _browser;
        if (b is null) return;
        _ = Task.Run(() =>
        {
            try { what(b); }
            catch (Exception ex) { BrowserController.Log("tray: " + ex.Message); }
        });
    }

    private const int CmdOpen = 1, CmdNewTab = 2, CmdConnect = 3, CmdFull = 4, CmdAutostart = 5, CmdKeep = 6, CmdQuit = 7, CmdTrusted = 8;

    private static void Menu()
    {
        var b = _browser;
        if (b is null) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            const uint Text = 0x0, Checked = 0x8, Separator = 0x800;
            void AppendMenuW(IntPtr to, uint flags, int id, string? text) => WinTray.AppendMenuW(to, flags, (nuint)id, text);
            AppendMenuW(menu, Text, CmdOpen, "Open BrAIn");
            AppendMenuW(menu, Text, CmdNewTab, "New tab");
            AppendMenuW(menu, Separator, 0, null);
            AppendMenuW(menu, Text, CmdConnect, "Connect Claude and my other AI apps");
            var trusted = 0;
            try { trusted = b.Belt.TrustedSites.Count; } catch { }
            AppendMenuW(menu, Text, CmdTrusted, "Sites where AI doesn't ask me first" + (trusted > 0 ? " (" + trusted + ")" : "") + "…");
            AppendMenuW(menu, Text | (b.FullControl ? Checked : 0), CmdFull, "AI never asks me, on any site (full access)");
            AppendMenuW(menu, Separator, 0, null);
            AppendMenuW(menu, Text | (AutostartOn ? Checked : 0), CmdAutostart, "Start with Windows");
            AppendMenuW(menu, Text | (KeepRunning ? Checked : 0), CmdKeep, "Keep running when I close the window");
            AppendMenuW(menu, Separator, 0, null);
            AppendMenuW(menu, Text, CmdQuit, "Quit BrAIn");
            SetMenuDefaultItem(menu, (uint)CmdOpen, 0);
            GetCursorPos(out var at);
            SetForegroundWindow(_hwnd); // or the menu stays open when the person clicks elsewhere
            var cmd = TrackPopupMenu(menu, 0x0100 /*TPM_RETURNCMD*/ | 0x0080 /*TPM_NONOTIFY*/ | 0x0002 /*TPM_RIGHTBUTTON*/ | 0x0020 /*TPM_BOTTOMALIGN*/, at.X, at.Y, 0, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero);
            switch (cmd)
            {
                case CmdOpen: Do(x => x.ShowFromTray(activate: true)); break;
                case CmdNewTab: Do(x => x.TrayNewTab()); break;
                case CmdConnect: Do(x => x.TrayConnectAi()); break;
                case CmdFull: Do(x => x.TrayFullAccess(!x.FullControl)); break;
                case CmdTrusted: Do(x => x.TrayEditTrustedSites()); break;
                case CmdAutostart:
                    try { SetAutostart(!AutostartOn, remember: true); }
                    catch (Exception ex) { BrowserController.Log("tray: start with Windows: " + ex.Message); }
                    break;
                case CmdKeep:
                    KeepRunning = !KeepRunning;
                    SaveSettings();
                    break;
                case CmdQuit: Do(x => x.Quit()); break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    // ---------------------------------------------------------------- Windows

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass { public uint Size, Style; public IntPtr Proc; public int ClassExtra, WindowExtra; public IntPtr Instance, Icon, Cursor, Background, Menu, Name, SmallIcon; }

    /// <summary>NOTIFYICONDATAW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIcon
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Id, Flags, CallbackMessage;
        public IntPtr Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version; // (a union with the old timeout)
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Hwnd; public uint Msg; public IntPtr W, L; public uint Time; public Point At; public uint Private; }

    private const string User = "user32.dll";
    [LibraryImport("kernel32.dll")] private static partial IntPtr GetModuleHandleW(IntPtr name);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("shell32.dll")] private static partial int Shell_NotifyIconW(uint message, NotifyIcon* data);
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string file, int index, IntPtr large, IntPtr* small, uint count);
    [LibraryImport(User)] private static partial ushort RegisterClassExW(ref WindowClass c);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [LibraryImport(User)] private static partial IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterWindowMessageW(string name);
    [LibraryImport(User)] private static partial int GetMessageW(out Message m, IntPtr h, uint min, uint max);
    [LibraryImport(User)] private static partial int TranslateMessage(ref Message m);
    [LibraryImport(User)] private static partial IntPtr DispatchMessageW(ref Message m);
    [LibraryImport(User)] private static partial int PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [LibraryImport(User)] private static partial int PostThreadMessageW(uint thread, uint msg, IntPtr w, IntPtr l);
    [LibraryImport(User)] private static partial IntPtr CreatePopupMenu();
    [LibraryImport(User)] private static partial int DestroyMenu(IntPtr menu);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] private static partial int AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);
    [LibraryImport(User)] private static partial int SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);
    [LibraryImport(User)] private static partial int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr h, IntPtr rect);
    [LibraryImport(User)] private static partial int GetCursorPos(out Point p);
    [LibraryImport(User)] private static partial int SetForegroundWindow(IntPtr h);
    [LibraryImport(User)] private static partial int GetSystemMetrics(int which);
    [LibraryImport(User)] private static partial IntPtr LoadIconW(IntPtr instance, nint name);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] private static partial IntPtr LoadImageW(IntPtr instance, string name, uint type, int cx, int cy, uint load);
}
