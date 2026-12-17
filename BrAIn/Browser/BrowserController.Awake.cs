namespace BrAIn.Browser;

/// <summary>
/// Pages keep running while an AI agent works. To save power, a page whose window nobody can see (covered by other windows,
/// on another Space, BrAIn behind a full-screen app) is treated as hidden: its animations stop at the first frame and its
/// timers slow down. An agent mostly works exactly there, while the person does something else, and then sees half a page:
/// a pop-up or puzzle that fades in never shows up in its screenshots, and a page waiting for a frame never gets on.
/// So every agent tool call keeps pages running, until <see cref="AwakeAfterAgent"/> after the last one; then the usual
/// saving is back. A minimized window still sleeps. macOS only: there the saving is WebKit's own (Mac/WkAwake.cs).
/// </summary>
public sealed partial class BrowserController
{
    /// <summary>How long pages keep running after an agent's last tool call: long enough for the model to think between calls.</summary>
    internal static readonly TimeSpan AwakeAfterAgent = TimeSpan.FromSeconds(90);

    private long _awakeUntil;
    private int _awake;
    private Timer? _awakeTimer;
    private readonly object _awakeLock = new();

    /// <summary>Whether pages are being kept running for an agent right now (new web views take it up when they are set up).</summary>
    internal bool PagesAwake => Volatile.Read(ref _awake) == 1;

    /// <summary>From <see cref="AgentBegin"/>: an agent is at work.</summary>
    private void KeepPagesAwake()
    {
        if (!IsMac) return;
        AwakeFromNow();
        if (Interlocked.Exchange(ref _awake, 1) == 1) return;
        lock (_awakeLock)
        {
            _awakeTimer ??= new Timer(_ => AwakeTick());
            _awakeTimer.Change(5000, 5000);
        }
        // off the tool call's way; the UI thread applies whatever the state is by the time it gets there
        _ = Task.Run(ApplyAwake);
    }

    /// <summary>The quiet time starts again now (every call's start and end).</summary>
    private void AwakeFromNow()
    {
        if (IsMac) Interlocked.Exchange(ref _awakeUntil, Environment.TickCount64 + (long)AwakeAfterAgent.TotalMilliseconds);
    }

    private void AwakeTick()
    {
        if (Volatile.Read(ref _awake) == 0 || Volatile.Read(ref _agBusy) > 0) return;
        if (Environment.TickCount64 < Interlocked.Read(ref _awakeUntil)) return;
        if (Interlocked.CompareExchange(ref _awake, 0, 1) != 1) return;
        lock (_awakeLock) _awakeTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        ApplyAwake();
    }

    private void ApplyAwake()
    {
        try
        {
            InvokeOnUi(() => NativeShell.PagesAwake(PagesAwake,
                Tabs.All.Select(t => t.NativeView).Where(v => v != IntPtr.Zero).ToArray()));
        }
        catch (Exception ex) { Log("pages awake: " + ex.Message); }
    }
}
