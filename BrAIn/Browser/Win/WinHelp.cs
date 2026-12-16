using System.Text.Json;
using BrAIn.Browser.Help;

namespace BrAIn.Browser.Win;

/// <summary>
/// "Get help" on Windows: the picture of the page, scripts beside the page and the helper's mouse (what is drawn over the page is
/// <see cref="WinOverlay"/>). Everything goes through the page view's own DevTools connection, inside this process: not through the
/// debugging port, which other programs on the computer could reach.
/// </summary>
internal static class WinHelp
{
    /// <summary>One DevTools call; the answer comes on a pool thread.</summary>
    private static Task<string> Call(WinTabs.View v, string method, object args)
    {
        var tabs = WinTabs.Current ?? throw new InvalidOperationException("no tabs");
        var json = JsonSerializer.Serialize(args);
        return WinTabs.Run(() => v.Closed ? throw new InvalidOperationException("the tab is gone") : v.Core.CallDevToolsProtocolMethodAsync(method, json), tabs.Ui);
    }

    /// <summary>Runs a script in the page's main document, in a world of its own that the page's scripts can't see into or change; its string
    /// result, or null. The world (and what was left in it) lasts as long as the document; in a new document it is empty.</summary>
    internal static async Task<string?> Eval(IntPtr view, string js, string world, bool wait = false)
    {
        if (WinTabs.Of(view) is not { } v) return null;
        try
        {
            int context;
            try { context = await World(v, world); }
            catch when (v.MainFrame is not null) { v.MainFrame = null; context = await World(v, world); }
            // The number names a world only within one renderer process. If the page is replaced by one in another process between the two calls,
            // it could be that page's own world: there (and in a frame) nothing runs, since only there the bridge's mark is defined.
            js = "if(window===window.top&&!window.__brainShim){" + js + "\n}else{null}";
            using var d = JsonDocument.Parse(await Call(v, "Runtime.evaluate", new { expression = js, contextId = context, returnByValue = true, awaitPromise = wait }));
            return !d.RootElement.TryGetProperty("exceptionDetails", out _) && d.RootElement.GetProperty("result") is var r
                && r.TryGetProperty("value", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch { return null; } // between two documents
    }

    private static async Task<int> World(WinTabs.View v, string world)
    {
        if (v.MainFrame is null)
        {
            using var t = JsonDocument.Parse(await Call(v, "Page.getFrameTree", new { }));
            v.MainFrame = t.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        }
        using var d = JsonDocument.Parse(await Call(v, "Page.createIsolatedWorld", new { frameId = v.MainFrame, worldName = world })); // the same one again for the same document
        return d.RootElement.GetProperty("executionContextId").GetInt32();
    }

    /// <summary>What the page shows now; the function makes it the size it is sent in. Null when it isn't on screen.</summary>
    internal static async Task<Func<HelpPicture?>?> Picture(IntPtr view)
    {
        if (WinTabs.Of(view) is not { Visible: true } v || !WinOverlay.Open) return null; // a minimized window draws nothing, the call would wait until it does
        var json = await Call(v, "Page.captureScreenshot", new { format = "png", optimizeForSpeed = true }).WaitAsync(TimeSpan.FromSeconds(4));
        // Chromium scrolls and animates ahead of what the page's scripts know: one frame later they know where everything was in the picture.
        await Eval(view, "new Promise(function(r){requestAnimationFrame(function(){r('')});setTimeout(r,150,'')})", "brain-help-frame", wait: true);
        return () =>
        {
            using var d = JsonDocument.Parse(json);
            using var shot = Gdi.Picture.Read(d.RootElement.GetProperty("data").GetBytesFromBase64());
            if (shot is null || shot.W < 2 || shot.H < 2) return null;
            var (w, h) = Help.HelpPicture.Fit(shot.W, shot.H);
            return new(shot.Scaled(w, h), w, h);
        };
    }

    internal static byte[]? Jpeg(HelpPicture p, HelpPicture.Box b, double quality) => Gdi.Jpeg(p.Cut(b), b.W, b.H, quality);

    /// <summary>UI thread. A press and release at a point of the page (CSS pixels), the <paramref name="count"/>th in a row. It goes to the page's
    /// engine: the person's mouse stays where it is and no other program can get it.</summary>
    internal static void Click(IntPtr view, double x, double y, int button, int count)
    {
        if (WinTabs.Of(view) is not { } v) return;
        foreach (var type in new[] { "mousePressed", "mouseReleased" })
            _ = Quiet(Call(v, "Input.dispatchMouseEvent", new { type, x, y, button = button == 1 ? "right" : button == 2 ? "middle" : "left", clickCount = count }));
    }

    internal static void Move(IntPtr view, double x, double y)
    {
        if (WinTabs.Of(view) is { } v) _ = Quiet(Call(v, "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }));
    }

    private static async Task Quiet(Task<string> call) { try { await call; } catch { /* the page went away */ } }
}
