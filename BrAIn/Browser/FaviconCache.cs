using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BrAIn.Browser;

/// <summary>
/// Site icons as <c>data:</c> URIs, kept on disk. The start page's "Recent" tiles used to point
/// at the sites' own favicon URLs: WebKit counts those fetches as the page still loading, so every
/// launch showed a loading bar for ~a second and the page needed the network just to open.
/// <see cref="Get"/> never blocks and never touches the network on the caller's thread — a miss
/// returns null (the tile shows its letter) and queues a background fetch that raises
/// <see cref="Changed"/> when the icon arrives.
/// </summary>
internal sealed class FaviconCache
{
    private const int MaxEntries = 200;
    private const int MaxBytes = 32 * 1024;

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _icons = new();        // icon URL -> data URI (insertion order = age)
    private readonly Queue<string> _order = new();
    private readonly ConcurrentDictionary<string, byte> _pending = new();
    private readonly HashSet<string> _failed = new();                   // don't hammer a dead icon this session
    // Built on first use: standing up HttpClient costs startup time and most launches never need it.
    // An icon address comes from the page, and BrAIn itself fetches it, outside the page's own network rules: it never goes into
    // this computer or the local network (router pages, local services), whatever name or redirect leads there. A local page's own
    // icon (a dev server's) is fetched only from that same address, with no redirects.
    private readonly Lazy<HttpClient> _httpLazy = new(() => MakeClient(publicOnly: true));
    private readonly Lazy<HttpClient> _httpLocalLazy = new(() => MakeClient(publicOnly: false));
    private HttpClient _http => _httpLazy.Value;

    private static HttpClient MakeClient(bool publicOnly)
    {
        var h = new SocketsHttpHandler { AllowAutoRedirect = publicOnly, MaxAutomaticRedirections = 3, UseProxy = false };
        if (publicOnly)
            h.ConnectCallback = async (ctx, ct) =>
            {
                var host = ctx.DnsEndPoint.Host;
                var addrs = IPAddress.TryParse(host, out var lit) ? [lit] : await Dns.GetHostAddressesAsync(host, ct);
                foreach (var a in addrs)
                {
                    if (IsLocal(a)) continue;
                    var sock = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await sock.ConnectAsync(new IPEndPoint(a, ctx.DnsEndPoint.Port), ct); return new NetworkStream(sock, ownsSocket: true); }
                    catch { sock.Dispose(); }
                }
                throw new HttpRequestException("favicon: no public address for " + host);
            };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh) BrAIn");
        return c;
    }

    /// <summary>Loopback, private, link-local, carrier-grade NAT, unique-local, unspecified or multicast.</summary>
    internal static bool IsLocal(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || a.Equals(IPAddress.IPv6None)) return true;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] >= 224;
        }
        return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || a.IsIPv6UniqueLocal;
    }

    private static bool IsLocalName(string host)
    {
        host = host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var ip) && IsLocal(ip);
    }
    private int _saveQueued;

    /// <summary>Set false (Ghost mode) to stop fetching new icons; cached ones are still served.</summary>
    public volatile bool FetchEnabled = true;

    /// <summary>An icon was added (any thread).</summary>
    public event Action? Changed;

    public FaviconCache(string storeDir)
    {
        _path = Path.Combine(storeDir, "favicons.json");
        try
        {
            if (!File.Exists(_path)) return;
            var rows = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path));
            if (rows is null) return;
            foreach (var kv in rows)
                if (kv.Value.StartsWith("data:image/", StringComparison.Ordinal)) { _icons[kv.Key] = kv.Value; _order.Enqueue(kv.Key); }
        }
        catch { /* unreadable cache = start empty */ }
    }

    /// <summary>The cached data URI for an icon URL, or null (and a background fetch is queued).</summary>
    /// <param name="pageUrl">The page the icon belongs to: a local page may show its own local icon.</param>
    public string? Get(string? iconUrl, string? pageUrl = null)
    {
        if (string.IsNullOrEmpty(iconUrl)) return null;
        if (iconUrl.StartsWith("data:", StringComparison.Ordinal)) return iconUrl;
        lock (_lock)
        {
            if (_icons.TryGetValue(iconUrl, out var hit)) return hit;
            if (_failed.Contains(iconUrl)) return null;
        }
        if (!FetchEnabled || !iconUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        // a local address only for that same local page's own icon
        var local = false;
        if (Uri.TryCreate(iconUrl, UriKind.Absolute, out var iu) && IsLocalName(iu.Host))
        {
            if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pu) || !pu.Host.Equals(iu.Host, StringComparison.OrdinalIgnoreCase)) return null;
            local = true;
        }
        if (_pending.TryAdd(iconUrl, 0)) _ = Task.Run(() => FetchAsync(iconUrl, local));
        return null;
    }

    private async Task FetchAsync(string url, bool local = false)
    {
        string? dataUri = null;
        try
        {
            using var resp = await (local ? _httpLocalLazy.Value : _http).GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            var type = resp.Content.Headers.ContentType?.MediaType;
            if (resp.IsSuccessStatusCode && type is not null && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && (resp.Content.Headers.ContentLength ?? 0) <= MaxBytes)
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length is > 0 and <= MaxBytes) dataUri = $"data:{type};base64,{Convert.ToBase64String(bytes)}";
            }
        }
        catch { /* offline / blocked / timed out — try again next launch */ }
        finally { _pending.TryRemove(url, out _); }

        lock (_lock)
        {
            if (dataUri is null) { _failed.Add(url); return; }
            _icons[url] = dataUri;
            _order.Enqueue(url);
            while (_order.Count > MaxEntries) _icons.Remove(_order.Dequeue());
        }
        QueueSave();
        try { Changed?.Invoke(); } catch { }
    }

    private void QueueSave()
    {
        if (Interlocked.Exchange(ref _saveQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500); // batch the burst of icons a fresh profile fetches
            Interlocked.Exchange(ref _saveQueued, 0);
            try
            {
                Dictionary<string, string> snap;
                lock (_lock) snap = new Dictionary<string, string>(_icons);
                BrowserController.WriteFileAtomic(_path, JsonSerializer.Serialize(snap));
            }
            catch { /* non-fatal */ }
        });
    }
}
