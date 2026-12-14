using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BrAIn.Browser;

/// <summary>
/// "Watch this": a piece of a web page (a price, a stock label, an exam result) that BrAIn checks in the background and
/// reports when it changes. This class only stores and compares; BrowserController.Watches.cs schedules the checks and shows
/// the changes, and the platform's hidden view (WatchView) does the loading.
///
/// Kept in <c>watches.json</c> next to the other stores of the profile, so every profile watches its own pages with its own
/// sign-ins. Nothing here comes from a web page without the host's say: the address is the tab's own (or an agent's tool
/// call), the selector and the text only describe what to read.
/// </summary>
internal static partial class Watches
{
    internal const int MaxWatches = 100;
    internal const int MaxHistory = 30;
    /// <summary>The intervals offered, in minutes. Anything else is snapped to the nearest one.</summary>
    internal static readonly int[] Intervals = { 5, 15, 60, 360, 1440 };
    internal const int DefaultEvery = 60;

    internal sealed class Point
    {
        [JsonPropertyName("t")] public long T { get; set; }
        [JsonPropertyName("v")] public string V { get; set; } = "";
        [JsonPropertyName("n")] public double? N { get; set; }
    }

    internal sealed class Watch
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("icon")] public string? Icon { get; set; }
        /// <summary>CSS selector of the element, and a looser one tried when the page moved things around.</summary>
        [JsonPropertyName("sel")] public string Sel { get; set; } = "";
        [JsonPropertyName("alt")] public string? Alt { get; set; }
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("num")] public double? Num { get; set; }
        /// <summary>The value before the last change (what the change card animates from).</summary>
        [JsonPropertyName("prev")] public string? Prev { get; set; }
        [JsonPropertyName("prevNum")] public double? PrevNum { get; set; }
        [JsonPropertyName("hist")] public List<Point> Hist { get; set; } = new();
        [JsonPropertyName("every")] public int Every { get; set; } = DefaultEvery;
        [JsonPropertyName("paused")] public bool Paused { get; set; }
        [JsonPropertyName("created")] public long Created { get; set; }
        [JsonPropertyName("checked")] public long Checked { get; set; }
        [JsonPropertyName("changed")] public long Changed { get; set; }
        [JsonPropertyName("unseen")] public bool Unseen { get; set; }
        /// <summary>ok | missing (the element is gone) | error (the page did not load).</summary>
        [JsonPropertyName("status")] public string Status { get; set; } = "new";
        [JsonPropertyName("err")] public string? Err { get; set; }
        [JsonPropertyName("misses")] public int Misses { get; set; }
        [JsonPropertyName("by")] public string By { get; set; } = "you";

        internal Watch Copy()
        {
            var c = (Watch)MemberwiseClone();
            c.Hist = Hist.Select(p => new Point { T = p.T, V = p.V, N = p.N }).ToList();
            return c;
        }
    }

    /// <summary>What one check found.</summary>
    internal readonly record struct Outcome(bool Loaded, bool Found, string Text, string? Title, string? Error);

    /// <summary>A change worth telling the user about.</summary>
    internal sealed record Change(Watch Watch, string From, string To, double? FromNum, double? ToNum);

    private static readonly object _lock = new();
    private static readonly List<Watch> _list = new();
    private static string? _path;

    /// <summary>Called whenever anything changed (any thread): pages and the toolbar refresh.</summary>
    internal static Action? Changed;

    internal static void Init(string storeDir)
    {
        lock (_lock)
        {
            _path = Path.Combine(storeDir, "watches.json");
            _list.Clear();
            try
            {
                if (!File.Exists(_path)) return;
                var items = JsonSerializer.Deserialize<List<Watch>>(File.ReadAllText(_path));
                if (items is null) return;
                foreach (var w in items)
                    if (!string.IsNullOrEmpty(w.Id) && IsWebUrl(w.Url) && w.Sel.Length > 0 && _list.Count < MaxWatches)
                    {
                        w.Every = Snap(w.Every);
                        _list.Add(w);
                    }
            }
            catch { /* unreadable: start empty, the next change rewrites it */ }
        }
    }

    internal static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    internal static int Snap(int minutes)
    {
        var best = DefaultEvery;
        var d = int.MaxValue;
        foreach (var i in Intervals)
            if (Math.Abs(i - minutes) < d) { d = Math.Abs(i - minutes); best = i; }
        return best;
    }

    internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static List<Watch> List()
    {
        lock (_lock) return _list.Select(w => w.Copy()).ToList();
    }

    internal static Watch? Get(string id)
    {
        lock (_lock) return _list.FirstOrDefault(w => w.Id == id)?.Copy();
    }

    internal static int UnseenCount()
    {
        lock (_lock) return _list.Count(w => w.Unseen);
    }

    /// <summary>Adds a watch, or refreshes the one already on the same element of the same page. Returns it, or an error.</summary>
    internal static (Watch? Watch, string? Error, bool Existed) Add(string url, string sel, string? alt, string text, string? title, string? icon, int every, string by)
    {
        if (!IsWebUrl(url)) return (null, "Only web pages (http or https) can be watched.", false);
        sel = sel.Trim();
        if (sel.Length == 0 || sel.Length > 2000) return (null, "That part of the page can't be found again.", false);
        text = Clean(text, 600);
        Watch w;
        bool existed;
        lock (_lock)
        {
            if (_path is null) return (null, "Watching isn't available here.", false);
            var same = _list.FirstOrDefault(x => x.Url == url && x.Sel == sel);
            existed = same is not null;
            if (same is null)
            {
                if (_list.Count >= MaxWatches) return (null, $"BrAIn already watches {MaxWatches} things; remove some in Watching first.", false);
                same = new Watch { Id = Guid.NewGuid().ToString("N")[..12], Url = url, Sel = sel, Created = Now, By = by };
                _list.Add(same);
            }
            same.Alt = string.IsNullOrWhiteSpace(alt) || alt.Length > 2000 ? null : alt.Trim();
            same.Title = Clean(title, 160);
            if (!string.IsNullOrEmpty(icon) && icon.Length < 2048 && icon.StartsWith("http", StringComparison.OrdinalIgnoreCase)) same.Icon = icon;
            same.Every = Snap(every);
            same.Paused = false;
            if (text.Length > 0 && !existed)
            {
                same.Text = text;
                same.Num = NumberIn(text);
                same.Checked = Now; // what the user saw is the first reading: the next check compares against it
                same.Status = "ok";
                same.Hist.Add(new Point { T = Now, V = Short(text), N = same.Num });
            }
            Save();
            w = same.Copy();
        }
        Changed?.Invoke();
        return (w, null, existed);
    }

    internal static bool Remove(string id)
    {
        bool removed;
        lock (_lock) { removed = _list.RemoveAll(w => w.Id == id) > 0; if (removed) Save(); }
        if (removed) Changed?.Invoke();
        return removed;
    }

    internal static void Set(string id, int? every, bool? paused)
    {
        lock (_lock)
        {
            var w = _list.FirstOrDefault(x => x.Id == id);
            if (w is null) return;
            if (every is int e) w.Every = Snap(e);
            if (paused is bool p) w.Paused = p;
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Marks one change (or, with null, every change) as seen.</summary>
    internal static void Seen(string? id)
    {
        var any = false;
        lock (_lock)
        {
            foreach (var w in _list)
                if (w.Unseen && (id is null || w.Id == id)) { w.Unseen = false; any = true; }
            if (any) Save();
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>The watch whose turn it is, if any: the most overdue one that isn't paused.</summary>
    internal static Watch? Due(long now)
    {
        lock (_lock)
        {
            Watch? best = null;
            long bestAt = long.MaxValue;
            foreach (var w in _list)
            {
                if (w.Paused) continue;
                var at = NextAt(w);
                if (at <= now && at < bestAt) { best = w; bestAt = at; }
            }
            return best?.Copy();
        }
    }

    /// <summary>When the watch is next checked (unix seconds). A page that didn't load is tried again sooner.</summary>
    internal static long NextAt(Watch w)
    {
        if (w.Checked == 0) return 0;
        var every = (long)w.Every * 60;
        if (w.Status == "error" && every > 300) every = 300;
        // a few seconds' spread per watch, so a dozen hourly watches don't all load at the same moment
        var spread = (long)(uint)StringComparer.Ordinal.GetHashCode(w.Id) % 45;
        return w.Checked + every + spread;
    }

    /// <summary>Records what a check found. Returns the change to report, or null. Quiet (the first look right after adding): a
    /// different reading quietly becomes the starting point.</summary>
    internal static Change? Record(string id, Outcome o, bool quiet = false)
    {
        Change? change = null;
        lock (_lock)
        {
            var w = _list.FirstOrDefault(x => x.Id == id);
            if (w is null) return null;
            w.Checked = Now;
            if (!string.IsNullOrWhiteSpace(o.Title) && w.Title.Length == 0) w.Title = Clean(o.Title, 160);
            if (!o.Loaded)
            {
                w.Status = "error";
                w.Err = string.IsNullOrEmpty(o.Error) ? "The page didn't load." : o.Error;
            }
            else if (!o.Found)
            {
                // one miss can be a slow page or a passing pop-up; two in a row and the user is told
                w.Misses++;
                w.Status = w.Misses >= 2 ? "missing" : w.Status == "new" ? "new" : "ok";
                // the probe's own reason (the page now opens another site, the selector is not valid CSS) says more than "gone"
                w.Err = !string.IsNullOrEmpty(o.Error) ? o.Error : w.Misses >= 2 ? "It isn't on the page any more." : null;
            }
            else
            {
                w.Misses = 0;
                w.Err = null;
                var text = Clean(o.Text, 600);
                var first = w.Text.Length == 0 || (quiet && w.Prev is null);
                w.Status = "ok";
                if (first)
                {
                    if (!Same(w.Text, text) || w.Hist.Count == 0)
                    {
                        w.Text = text;
                        w.Num = NumberIn(text);
                        w.Hist.Clear();
                        w.Hist.Add(new Point { T = Now, V = Short(text), N = w.Num });
                    }
                }
                else if (Same(w.Text, text) is false)
                {
                    var num = NumberIn(text);
                    var from = w.Text;
                    var fromNum = w.Num;
                    w.Prev = w.Text;
                    w.PrevNum = w.Num;
                    w.Text = text;
                    w.Num = num;
                    w.Changed = Now;
                    w.Unseen = true;
                    w.Hist.Add(new Point { T = Now, V = Short(text), N = num });
                    if (w.Hist.Count > MaxHistory) w.Hist.RemoveRange(0, w.Hist.Count - MaxHistory);
                    change = new Change(w.Copy(), from, text, fromNum, num);
                }
            }
            Save();
        }
        Changed?.Invoke();
        return change;
    }

    /// <summary>Whether two readings say the same thing (spacing and letter case aside).</summary>
    /// <summary>Same reading: spacing (including no-break and thin spaces) and letter case do not count, so "$ 99.00" is "$99.00".</summary>
    internal static bool Same(string a, string b) =>
        string.Equals(Spaces().Replace(a ?? "", ""), Spaces().Replace(b ?? "", ""), StringComparison.OrdinalIgnoreCase);

    internal static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = Spaces().Replace(s, " ").Trim();
        return s.Length > max ? s[..(max - 1)].TrimEnd() + "…" : s;
    }

    private static string Short(string s) => s.Length > 140 ? s[..139] + "…" : s;

    /// <summary>The number a short reading is about ("$1,299.99" → 1299.99, "12,50 €" → 12.5, "3 left" → 3), or null.</summary>
    internal static double? NumberIn(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 60) return null;
        // the number beside a currency sign wins ("-17% $329.99" is about 329.99); a percentage only when there is nothing else
        Match? m = null;
        var best = int.MinValue;
        foreach (Match c in NumberToken().Matches(text))
        {
            var before = text[..c.Index].TrimEnd();
            var after = text[(c.Index + c.Length)..].TrimStart();
            var score = 1;
            if ((before.Length > 0 && Currency.Contains(before[^1])) || (after.Length > 0 && Currency.Contains(after[0]))
                || CurrencyWord().IsMatch(before.Length > 4 ? before[^4..] : before) || CurrencyWord().IsMatch(after.Length > 4 ? after[..4] : after)) score = 3;
            else if (after.StartsWith('%')) score = 0;
            if (score > best) { best = score; m = c; }
        }
        if (m is null) return null;
        var t = m.Value.Replace(" ", " ").Replace(" ", " ").Replace("'", " ").Replace(" ", "");
        var neg = t.StartsWith('-') || t.StartsWith('−');
        t = t.TrimStart('-', '+', '−');
        var lastDot = t.LastIndexOf('.');
        var lastComma = t.LastIndexOf(',');
        string norm;
        if (lastDot >= 0 && lastComma >= 0)
        {
            // both: the later one is the decimal point
            var dec = lastDot > lastComma ? '.' : ',';
            var grp = dec == '.' ? ',' : '.';
            norm = t.Replace(grp.ToString(), "").Replace(dec, '.');
        }
        else if (lastDot >= 0 || lastComma >= 0)
        {
            var sep = lastDot >= 0 ? '.' : ',';
            var count = t.Count(c => c == sep);
            var after = t.Length - t.LastIndexOf(sep) - 1;
            // one separator followed by exactly three digits groups thousands ("1,299"); anything else is a decimal point ("12,99")
            norm = count > 1 || after == 3 ? t.Replace(sep.ToString(), "") : t.Replace(sep, '.');
        }
        else norm = t;
        if (!double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
        return neg ? -v : v;
    }

    private static void Save()
    {
        try { if (_path is not null) BrowserController.WriteFileAtomic(_path, JsonSerializer.Serialize(_list)); }
        catch { /* disk full / locked: it still holds for this run */ }
    }

    private const string Currency = "$€£¥₾₽₹¢₺₩₴₪₫฿";

    [GeneratedRegex(@"\b(?:USD|EUR|GBP|GEL|RUB|INR|JPY|CHF|CAD|AUD|PLN|TRY|UAH|lari|kr)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CurrencyWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[-+−]?\d{1,3}(?:[   ',.]\d{3})+(?:[.,]\d+)?|[-+−]?\d+(?:[.,]\d+)?")]
    private static partial Regex NumberToken();
}
