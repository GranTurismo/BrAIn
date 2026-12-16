using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;
using BrAIn.Mcp;

namespace BrAIn.Browser.Help;

/// <summary>
/// One "Get help" session: from the link being made to the last message.
///
///   waiting   the link exists; nobody is here
///   asking    someone opened it: their name and the four digits are on a card, and only the person's own click lets them in
///   on        they see one tab. LOOK: they can point. CONTROL: they can also click, type and scroll, on the site it was given for
///   over
///
/// What leaves this computer is decided here and nowhere else: a picture with private fields painted over (before it is even compared
/// with the last one), the site's name, and short notices. What comes in is a fixed list of small messages, each checked again at the
/// moment it is carried out. The helper's page is not trusted with any of this: it may be replaced, and it would get no further.
/// </summary>
internal sealed class HelpSession
{
    private enum Phase { Waiting, Asking, On, Over }

    private const string World = "brainhelp";
    private const int InFlight = 2;                                        // pictures on their way that the helper hasn't confirmed
    internal static readonly TimeSpan LinkLife = TimeSpan.FromMinutes(10), MaxSession = TimeSpan.FromHours(2);

    private readonly BrowserController _ctl;
    private readonly HelpLink _link;
    private readonly string _url;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _over = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Channel<JsonElement> _in = Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(300) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private Phase _phase = Phase.Waiting;
    private DateTime _until = DateTime.UtcNow + LinkLife;                  // waiting/asking: the link's end; on: the session's
    private string _name = "", _code = "";
    private bool _control, _wantsControl;
    private string _controlSite = "";
    private DateTime _noAskBefore;                                         // a refused request for control can't be repeated at once
    private BrowserTab? _tab;
    private (string Label, string Why, DateTime Until)? _need;             // what the helper wanted to press and only the person may
    private string? _paused;                                               // why the helper sees nothing new right now
    private string _site = "";
    private bool _canControl;
    private volatile Look? _look;                                          // the last look at the page
    private long _seq, _acked;
    private byte[]? _pointer; private (int W, int H, double X, double Y) _pointerAt;

    /// <summary>The state as the toolbar shows it. It names the link, so it goes to the toolbar's own view and nowhere else.</summary>
    public Action<string>? Show;
    /// <summary>Over; what the person is told (null: they ended it themselves).</summary>
    public Action<string?>? Ended;

    private HelpSession(BrowserController ctl, HelpLink link, string url) { _ctl = ctl; _link = link; _url = url; }

    public static async Task<(HelpSession? Session, string? Error)> StartAsync(BrowserController ctl, Uri page, Action<string> show, Action<string?> ended)
    {
        var secret = HelpCrypto.NewSecret();
        var relay = new UriBuilder(page) { Scheme = page.Scheme == "http" ? "ws" : "wss", Path = page.AbsolutePath + "ws" }.Uri;
        var link = new HelpLink(secret, relay);
        var s = new HelpSession(ctl, link, page + "#" + HelpCrypto.Text(secret)) { Show = show, Ended = ended };
        link.Joined = s.OnJoined; link.Left = s.OnLeft; link.Message = s.OnMessage;
        link.Ended = why => s.End(why == "broken" ? "The connection was disturbed, so BrAIn ended it." : "The connection was lost.", "lost");
        if (await link.OpenAsync() is { } no)
        {
            link.Dispose();
            return (null, no == "busy" ? "The help service is full right now. Try again in a few minutes." : "BrAIn couldn't reach the help service. Check your internet connection.");
        }
        _ = Task.Run(s.ClockAsync);
        s.Push();
        return (s, null);
    }

    public string Url => _url;
    private bool Is(Phase p) { lock (_gate) return _phase == p; }
    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

    /// <summary>The helper is in control of this page view right now.</summary>
    public bool Controls(IntPtr view) { lock (_gate) return _phase == Phase.On && _control && view != IntPtr.Zero && _tab?.ViewId == view; }

    /// <summary>The helper is in control of the shared tab.</summary>
    public bool InControl { get { lock (_gate) return _phase == Phase.On && _control; } }

    // ---------------------------------------------------------------- what the toolbar shows

    private void Push()
    {
        object o;
        lock (_gate)
        {
            var left = (int)Math.Max(0, (_until - DateTime.UtcNow).TotalSeconds);
            o = _phase switch
            {
                Phase.Waiting => new { s = "wait", link = _url, left },
                Phase.Asking => new { s = "ask", name = _name, code = _code, left },
                Phase.On => new
                {
                    s = "on", name = _name, control = _control, wants = _wantsControl, can = _canControl, site = _site, why = _paused,
                    need = _need is { } n ? new { label = n.Label, why = n.Why } : null,
                },
                _ => new { s = "off" },
            };
        }
        Show?.Invoke(JsonSerializer.Serialize(o));
    }

    // ---------------------------------------------------------------- someone comes, someone goes

    private void OnJoined(string code)
    {
        lock (_gate) { if (_phase != Phase.Waiting) return; _code = code; _name = ""; }
        // they have twenty seconds to say who they are; the card only appears once they have
        _ = Task.Delay(20_000).ContinueWith(_ => { bool silent; lock (_gate) silent = _phase == Phase.Waiting && _code == code; if (silent) _ = _link.DropAsync(); });
    }

    private void OnLeft()
    {
        lock (_gate)
        {
            if (_phase == Phase.Asking) { _phase = Phase.Waiting; _code = _name = ""; }
            else if (_phase != Phase.On) return;
        }
        if (Is(Phase.On)) End(_name + " left.", null);
        else Push();
    }

    private void OnMessage(byte[] plain)
    {
        JsonElement m;
        string? t;
        try
        {
            using var d = JsonDocument.Parse(plain);
            m = d.RootElement.Clone();
            t = m.GetProperty("t").GetString();
        }
        catch { return; }
        switch (t)
        {
            case "ack":
                if (m.TryGetProperty("s", out var s) && s.TryGetInt64(out var n)) { if (n > Interlocked.Read(ref _acked) && n <= Interlocked.Read(ref _seq)) Interlocked.Exchange(ref _acked, n); Wake(); }
                return;
            case "hi":
                lock (_gate)
                {
                    if (_phase != Phase.Waiting || _code.Length == 0) return;
                    _name = HelpRules.Name(m.TryGetProperty("n", out var name) ? name.GetString() : null);
                    _phase = Phase.Asking;
                }
                _ctl.HelpAttention();
                Push();
                return;
            case "bye":
                if (Is(Phase.On)) End(_name + " left.", null);
                return;
        }
        if (Is(Phase.On)) _in.Writer.TryWrite(m);
    }

    private Task SayAsync(object message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message);
        var plain = new byte[json.Length + 1];
        json.CopyTo(plain, 1);                                             // first byte 0: text, 1: a picture
        return _link.SendAsync(plain);
    }

    // ---------------------------------------------------------------- the person's answers (from the toolbar, each with a real click)

    /// <param name="code">the four digits on the card that was answered: a yes is for that person, not for whoever is there by now</param>
    public async Task AllowAsync(string code)
    {
        lock (_gate)
        {
            if (_phase != Phase.Asking || _code.Length == 0 || code != _code) return;
            if ((_tab = _ctl.Tabs.Active) is null) return;
            _phase = Phase.On;
            _until = DateTime.UtcNow + MaxSession;
        }
        await _link.LockAsync();                                           // the link has done its work: nobody else can use it
        await SayAsync(new { t = "in" });
        _ = Task.Run(StreamAsync);
        _ = Task.Run(ActAsync);
        Push();
    }

    public async Task DenyAsync()
    {
        lock (_gate) if (_phase != Phase.Asking) return;
        await SayAsync(new { t = "end", why = "no" });
        End(null, null);                                                   // a link that reached the wrong person is not worth keeping
    }

    /// <param name="site">the site the card named: if the tab has gone elsewhere since, the yes was not for that</param>
    public async Task ControlAsync(bool give, string site = "")
    {
        lock (_gate)
        {
            if (_phase != Phase.On) return;
            if (give && (!_canControl || _site.Length == 0 || site != _site || _tab is null)) return;
            _control = give;
            _controlSite = give ? _site : "";
            _wantsControl = false;
            if (!give) _noAskBefore = DateTime.UtcNow.AddSeconds(20);
        }
        if (give) _ctl.OnUi(() => { if (_tab is { } tab && tab.ViewId != IntPtr.Zero) NativeShell.HelpGuardApps(tab.ViewId); });
        await SayAsync(new { t = "mode", c = give });
        Push();
    }

    /// <summary>The person moved to another tab and wants the helper there.</summary>
    public async Task TabAsync()
    {
        bool had;
        lock (_gate)
        {
            if (_phase != Phase.On || _ctl.Tabs.Active is not { } now || now.Id == _tab?.Id) return;
            _tab = now;
            had = _control;
            _control = _wantsControl = false;
            _controlSite = "";
            _need = null;
        }
        _ctl.OnUi(NativeShell.HelpOff);
        if (had) await SayAsync(new { t = "mode", c = false });
        Wake();
        Push();
    }

    public void End(string? tell, string? why)
    {
        lock (_gate) { if (_phase == Phase.Over) return; _phase = Phase.Over; _control = false; }
        _ctl.OnUi(NativeShell.HelpOff);
        _ = Task.Run(async () =>
        {
            if (why != "lost") await SayAsync(new { t = "end", why = why ?? "over" });
            await _link.CloseAsync();
            _over.Cancel();
            Wake();
        });
        Ended?.Invoke(tell);
    }

    private async Task ClockAsync()
    {
        while (!_over.IsCancellationRequested)
        {
            try { await Task.Delay(1000, _over.Token); } catch { return; }
            bool late, changed = false, on;
            lock (_gate)
            {
                on = _phase == Phase.On;
                late = DateTime.UtcNow > _until;
                if (_need is { } n && DateTime.UtcNow > n.Until) { _need = null; changed = true; }
            }
            if (late) { End(on ? "Help ended: two hours is the longest it can last." : "Nobody used the link in time, so it no longer works.", "time"); return; }
            if (on && _tab is { IsClosed: true }) { End("Help ended: the tab they could see was closed.", null); return; }
            if (changed) Push();
        }
    }

    // ---------------------------------------------------------------- what they see

    private sealed record Look(string D, double W, double H, bool P, double[][] N, double[][]? U, bool S, bool Card, bool Ed, bool Se, string? Ti);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Asks the page's help script something; null when the page doesn't answer. Only a look puts the script into a new document:
    /// an action that finds none was meant for the page before, and must not reach this one.</summary>
    private async Task<string?> AskAsync(IntPtr view, string call, bool put = false)
    {
        try
        {
            var js = "window.__bh?window.__bh." + call + ":''";
            var r = await _ctl.InvokeOnUi(() => NativeShell.EvalApart(view, js, World)).WaitAsync(TimeSpan.FromSeconds(4));
            if (r is { Length: > 0 }) return r;
            if (!put) return null;
            await _ctl.InvokeOnUi(() => NativeShell.EvalApart(view, Assets.HelpPageJs + "\n;'ok'", World)).WaitAsync(TimeSpan.FromSeconds(4)); // a new document
            r = await _ctl.InvokeOnUi(() => NativeShell.EvalApart(view, js, World)).WaitAsync(TimeSpan.FromSeconds(4));
            return r is { Length: > 0 } ? r : null;
        }
        catch (TimeoutException) { return null; }
    }

    /// <param name="turn">3 before a picture, 4 after it: in between the page script follows the private places</param>
    private async Task<Look?> LookAsync(IntPtr view, int turn = 0) => Read(await AskAsync(view, "look(" + turn + ")", put: true));

    private static Look? Read(string? s)
    {
        if (s is null || s.Contains("\"err\"", StringComparison.Ordinal) && !s.Contains("\"d\"", StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<Look>(s, Json) is { D.Length: > 0, W: > 1, H: > 1, N: not null } l && l.D.All(char.IsAsciiLetterOrDigit) ? l : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The shared tab's view and address, or why the helper can't see it right now.</summary>
    private (IntPtr View, string Url, string? Why) Where()
        => _ctl.InvokeOnUi(() =>
        {
            var tab = _tab;
            if (tab is null || tab.IsClosed || tab.ViewId == IntPtr.Zero) return (IntPtr.Zero, "", "tab");
            if (_ctl.Tabs.Active?.Id != tab.Id) return (tab.ViewId, "", "tab");
            var url = NativeShell.TabsUrl(tab.ViewId) ?? "";
            return (tab.ViewId, url, tab.InternalDoc || !HelpRules.Shareable(url) ? "page" : null);
        });

    /// <summary>The picture and what the page said right before and right after it. Null without a picture; the looks tell whether it can be used.</summary>
    private async Task<(Look? Before, HelpPicture? Picture, Look? After)> PictureAsync(IntPtr view)
    {
        if (OperatingSystem.IsWindows())
        {
            // the browser's process makes it, from what is drawn: some frames pass
            var a = await LookAsync(view, 3);
            if (a is null or { P: true }) return (a, null, null);
            var make = await _ctl.InvokeOnUi(() => NativeShell.HelpPicture(view));
            var b = make is null ? null : await LookAsync(view, 4);
            return (a, b is null ? null : make!(), b);
        }
        // The page's own process makes it, from the page as it is at that moment, and does what it is asked in order. All three in one go:
        // next to nothing can happen in between, and if it did, the second look tells.
        var (one, shot, two) = await _ctl.InvokeOnUi(() => Task.FromResult((Ask(1), NativeShell.HelpPicture(view), Ask(2))));
        Look? before = null, after = null;
        HelpPicture? p = null;
        try
        {
            before = Read(await one.WaitAsync(TimeSpan.FromSeconds(4)));
            p = await shot is { } make ? make() : null;
            after = Read(await two.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        catch (TimeoutException) { }
        if (before is null && _over is { IsCancellationRequested: false }) before = await LookAsync(view); // a new document: the script is put there now, the next picture will do
        return (before, p, after);

        Task<string?> Ask(int turn) => NativeShell.EvalApart(view, "window.__bh?window.__bh.look(" + turn + "):''", World);
    }

    private async Task StreamAsync()
    {
        HelpPicture? before = null;
        int still = 0, again = 0;
        string sent = "";
        while (!_over.IsCancellationRequested)
        {
            try
            {
                if (Interlocked.Read(ref _seq) - Interlocked.Read(ref _acked) >= InFlight)
                {
                    // nothing more to send until they have seen the last pictures, but what the page is now still decides about control
                    if (!await _wake.WaitAsync(400, _over.Token) && _control) await WatchAsync();
                    continue;
                }
                var began = Environment.TickCount64;
                var (view, url, why) = Where();
                Look? a = null, b = null;
                HelpPicture? p = null;
                if (why is null)
                {
                    (a, p, b) = await PictureAsync(view);
                    if (a is { P: true }) why = "zoom";
                    else if (p is not null && Where() != (view, url, null)) p = null; // it went somewhere else meanwhile, perhaps to a page that is never shown
                }
                var site = why is null ? HelpRules.Site(url) : "";
                await SettleAsync(why, site, url, a);
                if (why is not null)
                {
                    before = null;
                    _ctl.OnUi(() => { if (view != IntPtr.Zero && view == _tab?.ViewId) NativeShell.HelpFrame(view, false); });
                    var pause = JsonSerializer.Serialize(new { t = "pause", why });
                    if (pause != sent) { sent = pause; await SayAsync(new { t = "pause", why }); }
                    await _wake.WaitAsync(500, _over.Token);
                    continue;
                }
                // Both looks must be at the same document, and where the private places are in the picture must be certain: nothing changed, or
                // they were followed all the way. Otherwise this picture is thrown away and the next one tried.
                if (p is null || a is null || b is null || b.P || a.D != b.D || a.W != b.W || a.H != b.H || (!b.S && b.U is null))
                {
                    await Task.Delay(p is null || ++again > 4 ? 90 : 8, _over.Token);
                    continue;
                }
                again = 0;
                _look = b;
                var covers = Covers(b, p);
                p.Cover(covers);
                var parts = p.Changed(before);
                before = p;
                var page = JsonSerializer.Serialize(new { t = "page", site, can = _canControl });
                if (page != sent) { sent = page; await SayAsync(new { t = "page", site, can = _canControl }); }
                ShowFrame(view);
                if (parts.Count > 0) { still = 0; await SendAsync(p, parts, covers); }
                else still++;
                // quick while things move, quiet when nothing does
                var pace = still < 12 ? 110 : still < 60 ? 220 : 450;
                var spent = (int)(Environment.TickCount64 - began);
                if (await _wake.WaitAsync(Math.Max(25, pace - spent), _over.Token)) still = Math.Min(still, 5);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                BrowserController.Log("help: no picture this time: " + ex.Message);
                before = null;
                try { await Task.Delay(400, _over.Token); } catch { return; }
            }
        }
    }

    /// <summary>The private places in picture pixels: everywhere each of them may be in it, and a little more.</summary>
    private static List<HelpPicture.Box> Covers(Look look, HelpPicture p)
    {
        double kx = p.W / look.W, ky = p.H / look.H;
        var list = new List<HelpPicture.Box>();
        foreach (var r in look.U ?? look.N)
        {
            int x = (int)Math.Floor(r[0] * kx) - 3, y = (int)Math.Floor(r[1] * ky) - 3;
            list.Add(new(x, y, (int)Math.Ceiling((r[0] + r[2]) * kx) + 3 - x, (int)Math.Ceiling((r[1] + r[3]) * ky) + 3 - y));
        }
        return list;
    }

    private async Task WatchAsync()
    {
        var (view, url, why) = Where();
        var look = why is null ? await LookAsync(view) : null;
        await SettleAsync(look is { P: true } ? "zoom" : why, why is null ? HelpRules.Site(url) : "", url, look);
    }

    /// <summary>Keeps what depends on the page up to date: the site, whether control is possible there, and control itself, which ends
    /// the moment the tab leaves the site it was given for.</summary>
    private async Task SettleAsync(string? why, string site, string url, Look? look)
    {
        bool lost, changed;
        lock (_gate)
        {
            if (_phase != Phase.On) return;
            var can = why is null && look is not null && !look.Card && !HelpRules.Money(url, look.Ti);
            if (why is null && look is null) can = _canControl && site == _site; // the page didn't answer just now: nothing new is known
            changed = can != _canControl || site != _site || why != _paused;
            (_canControl, _site, _paused) = (can, site, why);
            lost = _control && why is null && (!can || !HelpRules.SameSite(_controlSite, site));
            if (lost) { _control = false; _controlSite = ""; }
            if (!can || lost) changed |= _wantsControl && !(_wantsControl = false);
            if (changed) _need = null;
        }
        if (lost) await SayAsync(new { t = "mode", c = false, why = look?.Card == true || HelpRules.Money(url, look?.Ti) ? "money" : "site" });
        if (changed || lost) Push();
    }

    private async Task SendAsync(HelpPicture p, List<HelpPicture.Box> parts, List<HelpPicture.Box> covers)
    {
        const int most = 700_000;                                          // the relay takes one megabyte at a time
        for (var i = 0; i < parts.Count;)
        {
            var take = new List<(HelpPicture.Box Box, byte[] Data)>();
            var size = 0;
            for (; i < parts.Count; i++)
            {
                byte[]? jpeg = null;
                foreach (var q in new[] { 0.72, 0.45, 0.2 }) if ((jpeg = NativeShell.HelpJpeg(p, parts[i], q)) is null || jpeg.Length <= most) break;
                if (jpeg is null || jpeg.Length > most) continue;
                if (take.Count > 0 && size + jpeg.Length > most) break;
                take.Add((parts[i], jpeg));
                size += jpeg.Length;
            }
            var head = JsonSerializer.SerializeToUtf8Bytes(new
            {
                s = Interlocked.Increment(ref _seq), w = p.W, h = p.H,
                r = take.Select(t => new[] { t.Box.X, t.Box.Y, t.Box.W, t.Box.H, t.Data.Length }),
                m = covers.Select(c => new[] { c.X, c.Y, c.W, c.H }),
            });
            var msg = new byte[5 + head.Length + size];
            msg[0] = 1;
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1), head.Length);
            head.CopyTo(msg, 5);
            var at = 5 + head.Length;
            foreach (var (_, data) in take) { data.CopyTo(msg, at); at += data.Length; }
            if (!await _link.SendAsync(msg)) return;
        }
    }

    private IntPtr _framed;
    private void ShowFrame(IntPtr view)
        => _ctl.OnUi(() =>
        {
            if (!Is(Phase.On)) return;
            NativeShell.HelpFrame(view, true);
            if (_framed == view || _pointer is not { } png) return;
            NativeShell.HelpLook(view, png, _pointerAt.W, _pointerAt.H, _pointerAt.X, _pointerAt.Y);
            _framed = view;
        });

    /// <summary>The helper's pointer with their name on it, drawn by the toolbar's view (which has every script's letters at hand).</summary>
    public void Pointer(byte[] png, int w, int h, double tipX, double tipY)
    {
        _pointer = png; _pointerAt = (w, h, tipX, tipY);
        _framed = IntPtr.Zero;
    }

    // ---------------------------------------------------------------- what they do

    private async Task ActAsync()
    {
        try
        {
            await foreach (var m in _in.Reader.ReadAllAsync(_over.Token))
                try { await ActAsync(m, m.GetProperty("t").GetString()!); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { BrowserController.Log("help: a request was not carried out: " + ex.Message); }
        }
        catch (OperationCanceledException) { }
    }

    private static double Num(JsonElement m, string name) => m.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0;

    private Task TellAsync(string k, string? label = null) => SayAsync(new { t = "say", k, label });

    private async Task ActAsync(JsonElement m, string t)
    {
        var (view, url, why) = Where();
        if (why is not null || _look is not { } look) return;
        // places arrive as a share of the picture's width and height
        double x = Math.Clamp(Num(m, "x"), 0, 1) * look.W, y = Math.Clamp(Num(m, "y"), 0, 1) * look.H;
        switch (t)
        {
            case "pt":
                _ctl.OnUi(() => NativeShell.HelpPoint(view, Num(m, "x") < 0 ? -1 : x, y, false));
                return;
            case "look":
                _ctl.OnUi(() => NativeShell.HelpPoint(view, x, y, true));
                return;
            case "ask":
                lock (_gate)
                {
                    if (_control || _wantsControl || !_canControl || DateTime.UtcNow < _noAskBefore) return;
                    _wantsControl = true;
                }
                _ctl.HelpAttention();
                Push();
                return;
        }

        // Everything below changes something on the page: control, on the site it was given for, and never against the person's own hands.
        string? no;
        lock (_gate) no = !_control ? "look" : !HelpRules.SameSite(_controlSite, HelpRules.Site(url)) ? "site" : HelpRules.Money(url, look.Ti) ? "money" : null;
        if (no is null && UserInput.Recent()) no = "busy";
        if (no is not null) { if (t is not "wheel") await TellAsync(no); return; }
        if (t is not "wheel") _ctl.HelpActed();
        var X = x.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var Y = y.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        switch (t)
        {
            case "click":
                _ctl.OnUi(() => NativeShell.HelpPoint(view, x, y, false));
                // The second press of a double click is asked about like the first. (Linux counts clicks by their timing, macOS and Windows are told.)
                if (Num(m, "n") != 2) await PressAsync(view, url, look, X, Y, x, y, 1);
                else if (!OperatingSystem.IsLinux()) await PressAsync(view, url, look, X, Y, x, y, 2);
                else if (await PressAsync(view, url, look, X, Y, x, y, 1)) await PressAsync(view, url, look, X, Y, x, y, 1);
                break;
            case "pick":
                await AnswerAsync(await AskAsync(view, $"pick({(int)Num(m, "i")},'{look.D}')"));
                break;
            case "wheel":
                await AskAsync(view, FormattableString.Invariant($"wheel({x:R},{y:R},{Math.Clamp(Num(m, "dx"), -3000, 3000):R},{Math.Clamp(Num(m, "dy"), -3000, 3000):R},'{look.D}')"));
                break;
            case "text":
            {
                var text = m.TryGetProperty("s", out var v) ? v.GetString() ?? "" : "";
                text = new string(text.Where(c => c is '\n' or '\t' || !char.IsControl(c)).Take(2000).ToArray());
                if (text.Length > 0) await AnswerAsync(await AskAsync(view, "type(" + JsonSerializer.Serialize(text) + ",'" + look.D + "')"));
                break;
            }
            case "key":
            {
                var key = m.TryGetProperty("k", out var v) ? v.GetString() ?? "" : "";
                if (key.Length > 12 || !key.All(char.IsAsciiLetter)) return;
                var yes = "";
                if (key == "Enter")
                {
                    if (await AskAsync(view, "keyFacts()") is not { } s) { await TellAsync("slow"); return; }
                    using var d = JsonDocument.Parse(s);
                    if (d.RootElement.ValueKind == JsonValueKind.Object) // null: it only writes or moves about
                    {
                        if (d.RootElement.TryGetProperty("no", out var never)) { await TellAsync(never.GetString() ?? "slow"); return; }
                        if (!d.RootElement.TryGetProperty("f", out var f) || Yes(d.RootElement) is not { } k) { await TellAsync("slow"); return; }
                        if (await OnlyThePersonAsync(view, url, f)) return;
                        yes = k;
                    }
                }
                await AnswerAsync(await AskAsync(view, $"key('{key}',{(m.TryGetProperty("shift", out var sh) && sh.ValueKind == JsonValueKind.True ? "true" : "false")},'{yes}','{look.D}')"));
                break;
            }
            case "back":
                _ctl.HelpBack(_tab!);
                break;
            default: return;
        }
        Wake();
    }

    /// <summary>The page script's name for what it found, which its yes is tied to.</summary>
    private static string? Yes(JsonElement r) => r.TryGetProperty("k", out var k) && k.GetString() is { Length: > 0 and < 20 } s && s.All(char.IsAsciiLetterOrDigit) ? s : null;

    /// <summary>One press: what is there is looked at, judged, allowed once, and compared again by the page script at the moment it lands
    /// (see help-page.js). False: nothing was pressed, or not here any more.</summary>
    private async Task<bool> PressAsync(IntPtr view, string url, Look look, string X, string Y, double x, double y, int count)
    {
        // The mouse arrives first, as it does with a person: what only shows under it is then there to be judged, not pressed by surprise.
        _ctl.OnUi(() => { if (_tab is { } tab && Controls(view)) NativeShell.RealMove(tab, view, x, y); });
        await Task.Delay(50, _over.Token);
        for (var turn = 0; ; turn++)
        {
            if (await AskAsync(view, $"spot({X},{Y},'{look.D}')") is not { } s) { await TellAsync("changed"); return false; }
            using var d = JsonDocument.Parse(s);
            var r = d.RootElement;
            if (r.TryGetProperty("no", out var refused)) { if (refused.GetString() is { } no and not "none") await TellAsync(no); return false; }
            if (!r.TryGetProperty("f", out var f)) { await TellAsync("slow"); return false; }
            if (await OnlyThePersonAsync(view, url, f)) return false;
            if (r.TryGetProperty("pick", out var list)) { await SayAsync(new { t = "pick", o = list.GetProperty("o"), s = list.GetProperty("s"), b = Share(list.GetProperty("b"), look) }); return false; }
            if (Yes(r) is not { } k) { await TellAsync("slow"); return false; }
            var said = "changed";
            if (await AskAsync(view, $"go('{k}')") is { } g && g.Contains("\"ok\"", StringComparison.Ordinal))
            {
                // the same tab in front, at the same address, with nobody at the mouse: asked in the same moment as the press
                var pressed = _ctl.InvokeOnUi(() =>
                {
                    if (_tab is not { } tab || !Controls(view) || UserInput.Recent() || _ctl.Tabs.Active?.Id != tab.Id || (NativeShell.TabsUrl(view) ?? "") != url) return false;
                    _ctl.HelpActed();
                    NativeShell.RealClick(tab, view, x, y, 0, count, count);
                    return true;
                });
                if (!pressed) { await AskAsync(view, $"off('{k}')"); await TellAsync("changed"); return false; }
                said = "wait";
                for (var i = 0; i < 40 && said == "wait"; i++)
                {
                    await Task.Delay(i < 10 ? 15 : 45, _over.Token);
                    if (await AskAsync(view, $"tell('{k}')") is not { } t) return true; // a link: the page it was on is gone
                    said = t.Contains("\"wait\"", StringComparison.Ordinal) ? "wait" : t.Contains("\"changed\"", StringComparison.Ordinal) ? "changed" : "done";
                }
                if (said == "wait") await AskAsync(view, $"off('{k}')");
            }
            if (said != "changed") return true;
            // often only the mouse arriving changed it (a tooltip, a highlight): look once more
            if (turn == 1) { await TellAsync("changed"); return false; }
        }
    }

    private async Task AnswerAsync(string? s)
    {
        if (s is null) { await TellAsync("slow"); return; }
        using var d = JsonDocument.Parse(s);
        if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("no", out var k)) await TellAsync(k.GetString() ?? "slow");
    }

    /// <summary>A download, or a link to another app, came of something the helper did and was stopped: both sides hear why nothing came.</summary>
    public void Stopped(bool app)
    {
        if (!Is(Phase.On)) return;
        lock (_gate) _need = ("", app ? "app" : "download", DateTime.UtcNow.AddSeconds(8));
        Push();
        _ = TellAsync(app ? "app" : "save");
    }

    private static double[] Share(JsonElement box, Look look)
        => [box[0].GetDouble() / look.W, box[1].GetDouble() / look.H, box[2].GetDouble() / look.W, box[3].GetDouble() / look.H];

    /// <summary>Paying, deleting, sending, agreeing, changing who can get in: the helper may show where, and only the person presses.
    /// There is no "allow" for this on purpose; their own click on the page is the answer.</summary>
    private async Task<bool> OnlyThePersonAsync(IntPtr view, string url, JsonElement f)
    {
        if (HelpRules.Why(f, url) is not { } found) return false;
        var (why, named) = found;
        var label = HelpRules.Name(named.Length > 0 ? named : "this", 48);
        lock (_gate) _need = (label, why, DateTime.UtcNow.AddSeconds(14));
        if (f.TryGetProperty("box", out var b) && b.GetArrayLength() == 4)
        {
            double x = b[0].GetDouble(), y = b[1].GetDouble(), w = b[2].GetDouble(), h = b[3].GetDouble();
            _ctl.OnUi(() => NativeShell.HelpOutline(view, x, y, w, h));
        }
        Push();
        await TellAsync("person", label);
        return true;
    }
}
