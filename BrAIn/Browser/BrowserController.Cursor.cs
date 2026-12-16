namespace BrAIn.Browser;

/// <summary>What the agent is about to do where the cursor goes: it decides what is drawn when it gets there.</summary>
internal enum CursorAct { Move, Click, DoubleClick, Type }

/// <summary>
/// The agent's visible cursor: before an agent acts on a page, an "AI" pointer glides to the spot, and a ring (a click)
/// or an outline (typing) shows what was done. BrAIn draws it on top of the page view (macOS: a layer over the web view,
/// Linux: a click-through layer over the window, Windows: a layer over the window's children), never inside the page: a website
/// cannot see, hide or fake it, and it is not in the agent's screenshots.
/// </summary>
public sealed partial class BrowserController
{
    private bool AgentCursorPossible(BrowserTab tab) => !Headless && (NativeTabs || (WinPerTab && SplitOn)) && tab.ViewId != IntPtr.Zero;

    /// <summary>Where the cursor is drawn, on a screen someone could be looking at. A background tab, a covered or
    /// minimized window and a headless BrAIn get none, and so no waiting either.</summary>
    internal bool AgentCursorVisible(BrowserTab tab)
    {
        if (!AgentCursorPossible(tab)) return false;
        try { return InvokeOnUi(() => NativeShell.AgentCursorCanShow(tab.ViewId)); }
        catch { return false; }
    }

    /// <summary>Sends the cursor to a point (CSS pixels of the page) and returns once it has arrived, so that the action
    /// which follows happens under it. It is decoration: nothing here ever fails an agent's action.</summary>
    internal async Task AgentCursorAsync(BrowserTab tab, double x, double y, CursorAct act,
        (double X, double Y, double W, double H)? box, CancellationToken ct)
    {
        if (!AgentCursorVisible(tab)) return;
        int ms;
        try { ms = InvokeOnUi(() => NativeShell.AgentCursorShow(tab.ViewId, x, y, act, box)); }
        catch (Exception ex) { Log("agent cursor: " + ex.Message); return; }
        if (ms > 0) await Task.Delay(ms, ct);
    }

    internal void HideAgentCursor(BrowserTab tab)
    {
        if (!AgentCursorPossible(tab)) return;
        try { InvokeOnUi(() => NativeShell.AgentCursorHide(tab.ViewId)); }
        catch { }
    }
}

/// <summary>The cursor's timing, the same everywhere (seconds).</summary>
internal static class CursorTiming
{
    /// <summary>The ring or outline after arriving, then how long the cursor stays, then its fade.</summary>
    public const double Effect = 0.5, Hold = 2.2, Fade = 0.45;

    /// <summary>A longer way takes a little longer, never long enough to slow an agent down noticeably.</summary>
    public static double Glide(double distance) => distance < 4 ? 0.06 : Math.Clamp(0.17 + distance / 2600, 0.18, 0.42);
}
