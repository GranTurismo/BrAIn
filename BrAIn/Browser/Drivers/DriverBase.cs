using System.Text.Json;

namespace BrAIn.Browser.Drivers;

/// <summary>
/// Shared driver behavior: navigation via Photino load + readyState polling,
/// input via JS event dispatch (works on every platform), cookies via
/// document.cookie. Concrete drivers override what their platform can do
/// natively (CDP on Windows, evaluateJavaScript on macOS).
/// </summary>
public abstract class DriverBase : IBrowserDriver
{
    protected readonly BrowserTab Tab;
    protected readonly BrowserController Controller;

    protected DriverBase(BrowserTab tab, BrowserController controller)
    {
        Tab = tab;
        Controller = controller;
    }

    public abstract string Name { get; }
    public abstract bool SupportsEval { get; }
    public virtual bool SupportsScreenshot => false;
    public virtual bool SupportsRealInput => false;
    public virtual bool SupportsConsoleLog => false;
    public virtual bool SupportsNetworkLog => false;
    public virtual bool SupportsCookies => SupportsEval;
    public virtual bool SupportsViewportEmulation => false;

    public event EventHandler<ConsoleEntry>? ConsoleMessage;
    public event EventHandler<NetworkEntry>? NetworkEvent;
    public event EventHandler? LoadStarted;
    public event EventHandler? LoadCompleted;

    protected void RaiseConsole(ConsoleEntry e) => ConsoleMessage?.Invoke(this, e);
    protected void RaiseNetwork(NetworkEntry e) => NetworkEvent?.Invoke(this, e);
    protected virtual void RaiseLoadStarted() => LoadStarted?.Invoke(this, EventArgs.Empty);
    protected virtual void RaiseLoadCompleted() => LoadCompleted?.Invoke(this, EventArgs.Empty);

    /// <summary>The engine's own "a page load is in flight" flag, when it has one.</summary>
    protected virtual bool PageLoading => false;

    public virtual Task InitializeAsync(BrowserController controller, CancellationToken ct)
        => Task.CompletedTask;

    public abstract Task<JsonElement?> EvaluateAsync(string expression, bool awaitPromise, CancellationToken ct);

    /// <summary>Whole-program eval — Runtime.evaluate accepts statement
    /// lists natively, so the default shares the expression path. WebKit
    /// overrides this because its envelope needs a different shape.</summary>
    public virtual Task<JsonElement?> EvalScriptAsync(string script, bool awaitPromise, CancellationToken ct)
        => EvaluateAsync(script, awaitPromise, ct);

    // ---------------- navigation ----------------

    public virtual async Task<NavigateResult> NavigateAsync(string url, CancellationToken ct)
    {
        RaiseLoadStarted();
        Controller.InvokeOnUi(() => Tab.Window.Load(new Uri(url)));
        await WaitForLoadAsync(ct);
        return NavigateResult.Success(url, await GetTitleSafeAsync(ct));
    }

    public virtual async Task<NavigateResult> GoBackAsync(CancellationToken ct)
    {
        RaiseLoadStarted();
        await EvalVoidAsync("history.back()", ct);
        await WaitForLoadAsync(ct);
        return NavigateResult.Success(await GetUrlSafeAsync(ct), await GetTitleSafeAsync(ct));
    }

    public virtual async Task<NavigateResult> GoForwardAsync(CancellationToken ct)
    {
        RaiseLoadStarted();
        await EvalVoidAsync("history.forward()", ct);
        await WaitForLoadAsync(ct);
        return NavigateResult.Success(await GetUrlSafeAsync(ct), await GetTitleSafeAsync(ct));
    }

    public virtual async Task<NavigateResult> ReloadAsync(bool ignoreCache, CancellationToken ct)
    {
        RaiseLoadStarted();
        await EvalVoidAsync($"location.reload({(ignoreCache ? "true" : "false")})", ct);
        await WaitForLoadAsync(ct);
        return NavigateResult.Success(await GetUrlSafeAsync(ct), await GetTitleSafeAsync(ct));
    }

    /// <summary>Approximation via the Navigation API (same-document entries).
    /// CDP overrides this with the real cross-document history state.</summary>
    public virtual async Task<(bool CanBack, bool CanFwd)> GetNavStateAsync(CancellationToken ct)
    {
        try
        {
            var el = await EvaluateAsync(
                "JSON.stringify(typeof navigation==='undefined'?{b:history.length>1,f:false}:{b:navigation.canGoBack,f:navigation.canGoForward})",
                false, ct);
            if (el?.ValueKind == JsonValueKind.String)
            {
                using var d = JsonDocument.Parse(el.Value.GetString()!);
                return (d.RootElement.GetProperty("b").GetBoolean(),
                        d.RootElement.GetProperty("f").GetBoolean());
            }
        }
        catch { }
        return (false, false);
    }

    /// <summary>Poll document.readyState until interactive/complete or ~15s.</summary>
    protected async Task WaitForLoadAsync(CancellationToken ct, int timeoutMs = 15000)
    {
        if (!SupportsEval) { await Task.Delay(400, ct); return; }
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        // Let the navigation commit first.
        await Task.Delay(120, ct);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rs = await EvaluateAsync("document.readyState", false, ct);
                if (rs?.ValueKind == JsonValueKind.String &&
                    (rs.Value.GetString() is "complete" or "interactive") && !PageLoading)
                {
                    // Small settle delay so SPA hydration/late scripts run.
                    await Task.Delay(150, ct);
                    RaiseLoadCompleted();
                    return;
                }
            }
            catch { /* navigating — context may be gone */ }
            await Task.Delay(200, ct);
        }
        RaiseLoadCompleted(); // timeout — still signal so helpers get injected
    }

    protected async Task<string> GetUrlSafeAsync(CancellationToken ct)
    {
        try { return (await EvaluateAsync("location.href", false, ct))?.GetString() ?? Tab.LastUrl; }
        catch { return Tab.LastUrl; }
    }

    protected async Task<string?> GetTitleSafeAsync(CancellationToken ct)
    {
        try { return (await EvaluateAsync("document.title", false, ct))?.GetString(); }
        catch { return null; }
    }

    protected async Task EvalVoidAsync(string js, CancellationToken ct)
        => _ = await EvaluateAsync(js, false, ct);

    // ---------------- screenshots ----------------

    public virtual Task<byte[]> ScreenshotAsync(RectD? clip, bool fullPage, CancellationToken ct)
        => throw new NotSupportedException($"Screenshots are not supported by the {Name} driver");

    // ---------------- input (JS-dispatch fallback) ----------------

    public virtual async Task ClickAtAsync(double x, double y, MouseButton button, int clickCount, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvalVoidAsync(
            $"window.__brain.clickAt({Json(x)},{Json(y)},'{button.ToString().ToLower()}',{clickCount})", ct);
    }

    public virtual async Task MouseMoveAsync(double x, double y, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvalVoidAsync($"window.__brain.hover({Json(x)},{Json(y)})", ct);
    }

    /// <summary>Script-made fallback: pointer and mouse events (not trusted) along the same path.</summary>
    public virtual async Task DragAsync(double x1, double y1, double x2, double y2, int steps, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvaluateAsync($"window.__brain.dragAt({Json(x1)},{Json(y1)},{Json(x2)},{Json(y2)},{steps})", true, ct);
    }

    public virtual async Task MouseWheelAsync(double deltaX, double deltaY, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvalVoidAsync($"window.__brain.wheel({Json(deltaX)},{Json(deltaY)})", ct);
    }

    public virtual async Task KeyPressAsync(string key, KeyModifiers modifiers, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvalVoidAsync($"window.__brain.pressKey({Json(key)},{Json(modifiers.ToCdpMask())})", ct);
    }

    public virtual async Task InsertTextAsync(string text, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        await EvalVoidAsync($"window.__brain.insertText({Json(text)})", ct);
    }

    // ---------------- cookies (document.cookie fallback) ----------------
    // Only what page scripts can see: no HttpOnly cookies, no domain/path/expiry. WebKitDriver and CdpDriver override all of
    // this with the engine's real cookie store; the fallback stays honest about what it could do.

    public virtual async Task<IReadOnlyList<CookieInfo>> GetCookiesAsync(CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        var el = await EvaluateAsync("window.__brain.getCookies()", false, ct);
        if (el is null || el.Value.ValueKind != JsonValueKind.Array) return Array.Empty<CookieInfo>();
        var list = new List<CookieInfo>();
        foreach (var c in el.Value.EnumerateArray())
        {
            list.Add(new CookieInfo(
                c.GetProperty("name").GetString() ?? "",
                c.GetProperty("value").GetString() ?? "",
                null, null, null, false, false));
        }
        return list;
    }

    public virtual async Task<bool> SetCookieAsync(CookieInfo cookie, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        var exp = cookie.Expires is { } e ? Json(e) : "null";
        var el = await EvaluateAsync(
            $"window.__brain.setCookie({Json(cookie.Name)},{Json(cookie.Value)},{Json(cookie.Path ?? "/")},{Json(cookie.Domain)},{exp},{(cookie.Secure ? "true" : "false")})",
            false, ct);
        return el?.ValueKind == JsonValueKind.True;
    }

    /// <summary>name null = every cookie the page can see. True only when none of them is visible any more.</summary>
    public virtual async Task<bool> DeleteCookiesAsync(string? name, string? url, CancellationToken ct)
    {
        await EnsureLibAsync(ct);
        string? path = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u)) path = u.AbsolutePath;
        var el = await EvaluateAsync($"window.__brain.deleteCookie({Json(name)},{Json(path)})", false, ct);
        return el?.ValueKind == JsonValueKind.True;
    }

    /// <summary>No origin-scoped wipe on this transport — CDP and WebKit override it.</summary>
    public virtual Task ClearSiteDataAsync(string origin, CancellationToken ct) => Task.CompletedTask;

    // ---------------- cookie matching (RFC 6265), shared by the drivers that read a real cookie store ----------------
    // Domains as the engines store them: a leading dot = set with Domain= (the host and its subdomains), none = host-only.

    /// <summary>Would <paramref name="c"/> be sent with a request to <paramref name="url"/>? Domain, path and the Secure flag.</summary>
    internal static bool CookieSentTo(CookieInfo c, Uri url) =>
        CookieDomainMatches(c.Domain, url.IdnHost)
        && CookiePathMatches(c.Path, url.AbsolutePath)
        && (!c.Secure || url.Scheme == Uri.UriSchemeHttps);

    /// <summary>Does a cookie stored under <paramref name="domain"/> go to <paramref name="host"/> (any path)?</summary>
    internal static bool CookieDomainMatches(string? domain, string host)
    {
        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(host)) return false;
        var d = domain.TrimStart('.');
        if (host.Equals(d, StringComparison.OrdinalIgnoreCase)) return true;
        return domain.StartsWith('.') && host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase) && !IsIpHost(host);
    }

    internal static bool CookiePathMatches(string? cookiePath, string requestPath)
    {
        var cp = string.IsNullOrEmpty(cookiePath) ? "/" : cookiePath;
        var rp = string.IsNullOrEmpty(requestPath) ? "/" : requestPath;
        if (rp == cp) return true;
        return rp.StartsWith(cp, StringComparison.Ordinal) && (cp.EndsWith('/') || rp[cp.Length] == '/');
    }

    /// <summary>The domain to store a new cookie for a page on <paramref name="host"/> under: none, or the host itself → host-only
    /// (no dot); a parent of the host (example.com on www.example.com, or ".host") → a Domain= cookie (".example.com"). Null when it is
    /// not the page's to set: another site, a bare top-level name, a parent of an IP address.</summary>
    internal static string? CookieDomainFor(string? requested, string host)
    {
        var r = requested?.Trim() ?? "";
        var d = r.TrimStart('.').ToLowerInvariant();
        if (d.Length == 0) return host;
        if (host.Equals(d, StringComparison.OrdinalIgnoreCase)) return r.StartsWith('.') && !IsIpHost(host) ? "." + d : host;
        if (!host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase) || !d.Contains('.') || IsIpHost(host)) return null;
        return "." + d;
    }

    private static bool IsIpHost(string host) => System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _);

    /// <summary>-1 = no bulk cookie-store write on this transport
    /// (WebKitDriver overrides with WKHTTPCookieStore injection).</summary>
    public virtual Task<int> ImportCookiesAsync(
        IReadOnlyList<Import.ImportedCookie> cookies, CancellationToken ct)
        => Task.FromResult(-1);

    public virtual Task SetBootStateAsync(string stateJson, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Pull any buffered network entries into NetworkEvent. CDP
    /// drivers stream events live (no-op); WebKit polls resource timing.</summary>
    public virtual Task PullNetworkAsync(CancellationToken ct) => Task.CompletedTask;

    public virtual void SetPageMuted(bool muted) { }

    // ---------------- viewport ----------------

    public virtual Task SetViewportAsync(int width, int height, double deviceScaleFactor, bool mobile, CancellationToken ct)
    {
        Controller.SetWindowSize(Tab, width, height);
        return Task.CompletedTask;
    }

    public virtual Task<string> EmulateAsync(Emulation e, CancellationToken ct)
        => Task.FromResult("emulation is not supported by this driver");

    // ---------------- helpers ----------------

    protected Task EnsureLibAsync(CancellationToken ct) => Controller.EnsurePageHelpersAsync(Tab);

    internal static string Json(string? s) => s is null ? "null" : JsonSerializer.Serialize(s);
    internal static string Json(double d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal static string Json(int d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
