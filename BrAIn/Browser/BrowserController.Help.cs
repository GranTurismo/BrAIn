using System.Text.Json;
using BrAIn.Browser.Help;

namespace BrAIn.Browser;

/// <summary>
/// "Get help": someone the person trusts opens a link in any browser, sees one tab and points at things in it; with a second yes they
/// can also click and type there. The session itself is <see cref="HelpSession"/>; here are the ways in and out of it.
///
/// Commands (hp…) come from the toolbar's own view only, and the ones that let somebody in or give them more (hpstart, hpallow, hpgive,
/// hptab) also need a real click or key press just now: no web page, no AI agent and no MCP tool can start, approve or widen a session.
/// The toolbar is told with b:130, which goes to its view alone (it carries the link). Nothing listens and nothing connects until the
/// person asks for help. Not in --no-split or headless: there the toolbar shares its document with the page, or nobody is there.
/// </summary>
public sealed partial class BrowserController
{
    private HelpSession? _help;
    private int _helpStarting;

    internal bool HelpAvailable => SplitOn && !Headless && NativeShell.HelpSupported;

    /// <summary>Where helpers go; the relay is "ws" below it. Another address only over https, or on this computer (tests).</summary>
    private static Uri HelpPage()
    {
        if (Environment.GetEnvironmentVariable("BRAIN_HELP_URL") is { Length: > 0 } own && Uri.TryCreate(own, UriKind.Absolute, out var u)
            && own.EndsWith('/') && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback))) return u;
        return new Uri("https://brain.gtgroup.dev/help/");
    }

    /// <summary>Runs something on the UI thread when the window is still there.</summary>
    internal void OnUi(Action act) { try { InvokeOnUi(act); } catch { /* window mid-close */ } }

    private void HelpShow(string json)
    {
        if (!HelpAvailable || !NativeShell.BarExists) return;
        OnUi(() => NativeShell.BarEval("window.__brainBarPush&&window.__brainBarPush({\"b\":130,\"hp\":" + json + "})"));
    }

    private void HelpShow(object state) => HelpShow(JsonSerializer.Serialize(state));

    /// <summary>The toolbar's view has just loaded.</summary>
    private void HelpBarReady()
    {
        if (_help is null) HelpShow(new { s = "off" });
#if BRAIN_TEST // test builds only: scripts dropped in a folder run in the toolbar's view, so a test can press its buttons on macOS
        if (Environment.GetEnvironmentVariable("BRAIN_TEST_BAR") is { Length: > 0 } dir && IsMac)
            _ = Task.Run(async () =>
            {
                for (var i = 0; ; i++)
                {
                    var f = Path.Combine(dir, i + ".js");
                    while (!File.Exists(f)) await Task.Delay(30);
                    var js = File.ReadAllText(f);
                    string? r = null;
                    try
                    {
                        // "click <selector>": a real mouse event in the middle of that element, as the cards only take real clicks
                        var sel = js.StartsWith("click ", StringComparison.Ordinal) ? js[6..].Trim() : null;
                        if (sel is not null) js = "(function(){var e=document.getElementById('__brain-chrome-host').shadowRoot.querySelector(" + JsonSerializer.Serialize(sel) +
                            "),r=e&&e.getBoundingClientRect();return r&&r.width?JSON.stringify([r.x+r.width/2,r.y+r.height/2]):''})()";
                        r = await InvokeOnUi(() => Mac.MacView.Eval(Mac.WkBar.BarView, js, null));
                        if (sel is not null && r is { Length: > 0 })
                        {
                            var at = JsonSerializer.Deserialize<double[]>(r)!;
                            InvokeOnUi(() => Mac.MacInput.Click(SplitWindow(), Mac.WkBar.BarView, at[0], at[1], 0, 1));
                        }
                    }
                    catch (Exception ex) { r = "ERR " + ex.Message; }
                    File.WriteAllText(f + ".tmp", r ?? "null");
                    File.Move(f + ".tmp", f + ".out");
                }
            });
#endif
    }

    // When the helper last did something that could have set anything off.
    private long _helpActed;
    internal void HelpActed() => Interlocked.Exchange(ref _helpActed, Environment.TickCount64);

    /// <summary>Whether something that starts now came of the helper rather than of the person: the helper is in control, or was moments
    /// ago, and the person has pressed nothing since. It counts for every tab, because a page can open another one, and for a while after
    /// control has ended, because leaving the site is what ends it.</summary>
    private bool HelpersDoing()
    {
        var acted = Interlocked.Read(ref _helpActed);
        if (acted == 0) return false;
        var ago = Environment.TickCount64 - acted;
        return (ago < 45_000 || _help?.InControl == true) && UserInput.SecondsSince() * 1000 > ago;
    }

    internal bool HelpBlocksDownload(IntPtr view) => _help?.Controls(view) == true || HelpersDoing();
    internal void HelpStoppedDownload() { _help?.Stopped(app: false); Log("help: a download that came of the helper's actions was stopped"); }

    /// <summary>A link to another app (mailto:, a meeting, a remote-control program).</summary>
    internal bool HelpBlocksApp() => HelpersDoing();
    internal void HelpStoppedApp() { _help?.Stopped(app: true); Log("help: a link to another app that came of the helper's actions was stopped"); }

    /// <summary>The tab's view is about to go: what is drawn over it goes first.</summary>
    internal static void HelpViewGone(IntPtr view)
    {
        if (OperatingSystem.IsMacOS()) Mac.WkHelp.Gone(view);
        else if (OperatingSystem.IsLinux()) Linux.LinuxHelp.Gone(view);
        else Win.WinOverlay.Gone(view);
    }

    internal void HelpAttention() => OnUi(AskAttention);

    internal void HelpBack(BrowserTab tab) => _ = Task.Run(async () => { try { await GoBackAsync(tab); } catch (Exception ex) { Log("help: back failed: " + ex.Message); } });

    private async Task HelpVerbAsync(string verb, string arg, bool fromBar)
    {
        if (!fromBar || !HelpAvailable) return;
        switch (verb)
        {
            case "hpstart":
            {
                if (_help is not null || Interlocked.Exchange(ref _helpStarting, 1) == 1) return;
                try
                {
                    HelpShow(new { s = "making" });
                    var (session, error) = await HelpSession.StartAsync(this, HelpPage(), HelpShow, tell =>
                    {
                        _help = null;
                        HelpShow(tell is null ? new { s = "off" } : (object)new { s = "end", text = tell });
                        Log("help: ended");
                    });
                    _help = session;
                    if (error is not null) HelpShow(new { s = "end", text = error });
                    else Log("help: a link was made");
                }
                finally { Interlocked.Exchange(ref _helpStarting, 0); }
                break;
            }
            case "hpcopy": if (_help is { } c) { var ok = InvokeOnUi(() => NativeShell.SetClipboardText(c.Url)); HelpShow(new { s = "copied", ok }); } break;
            case "hpallow": if (_help is { } a) { await a.AllowAsync(arg); Log("help: someone was let in (looking)"); } break;
            case "hpdeny": if (_help is { } d) await d.DenyAsync(); break;
            case "hpgive": if (_help is { } g) { await g.ControlAsync(true, arg); if (g.InControl) Log("help: control was given"); } break;
            case "hpkeep" or "hptake": if (_help is { } k) await k.ControlAsync(false); break;
            case "hptab": if (_help is { } t) await t.TabAsync(); break;
            case "hpstop": _help?.End(null, null); break;
            case "hpcur":
            {
                // width,height,tipX,tipY,base64 of a PNG the toolbar drew (3 pixels to a point)
                var p = arg.Split(',', 5);
                if (_help is not { } h || p.Length != 5 || p[4].Length > 400_000 || !int.TryParse(p[0], out var w) || !int.TryParse(p[1], out var hh)
                    || !double.TryParse(p[2], System.Globalization.CultureInfo.InvariantCulture, out var tx) || !double.TryParse(p[3], System.Globalization.CultureInfo.InvariantCulture, out var ty)) return;
                var png = Convert.FromBase64String(p[4]);
                if (ImageIo.Sniff(png) is not { Ext: "png" } kind || kind.Width != w || kind.Height != hh || w > 2000 || hh > 400) return;
                h.Pointer(png, w, hh, tx, ty);
                break;
            }
        }
    }
}
