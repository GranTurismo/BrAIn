using BrainRelay;

var builder = WebApplication.CreateSlimBuilder(args);
// Nothing about a connection is written down: no request lines, no addresses, no rooms.
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxConcurrentConnections = 2000;
    k.Limits.MaxConcurrentUpgradedConnections = 1200;
    k.Limits.MaxRequestBodySize = 1024;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
});

var app = builder.Build();
var relay = new Relay(new Limits());
// Which pages may open a connection from a browser: the helper's page. BrAIn itself is not a web page and sends no Origin.
var origins = (Environment.GetEnvironmentVariable("RELAY_ORIGINS") ?? "https://brain.gtgroup.dev")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
// Behind the website's proxy the caller's address is in X-Forwarded-For. Only trusted when told so: anyone can send that header.
var proxied = Environment.GetEnvironmentVariable("RELAY_PROXIED") == "1";

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
app.MapGet("/health", () => "ok");
app.Map("/help/ws", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status426UpgradeRequired; return; }
    var origin = ctx.Request.Headers.Origin.ToString();
    if (origin.Length > 0 && !origins.Contains(origin)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    var address = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
    if (proxied && ctx.Request.Headers["X-Forwarded-For"].ToString() is { Length: > 0 and < 400 } via) address = via.Split(',')[0].Trim();
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await relay.RunAsync(ws, address, ctx.RequestAborted);
});

app.Run();
