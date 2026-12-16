using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BrAIn.Browser.Help;

/// <summary>
/// BrAIn's end of a help session's connection: waits in a room on the relay, checks that whoever comes has the link, then passes
/// encrypted messages. One guest at a time; a guest who can't prove they have the link is sent away and the wait goes on.
/// </summary>
internal sealed class HelpLink : IDisposable
{
    private readonly byte[] _secret;
    private readonly Uri _relay;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private ClientWebSocket? _ws;
    private HelpCrypto? _crypto;
    private volatile bool _locked;

    /// <summary>Someone with the link is here (the four digits both screens show).</summary>
    public Action<string>? Joined;
    /// <summary>A decrypted message from them.</summary>
    public Action<byte[]>? Message;
    /// <summary>They left, or were sent away. Before <see cref="Lock"/> the link still works and someone else may come.</summary>
    public Action? Left;
    /// <summary>The connection is over: "lost", "busy", "unreachable" or "broken".</summary>
    public Action<string>? Ended;

    public HelpLink(byte[] secret, Uri relay) { _secret = secret; _relay = relay; }

    /// <summary>Connects and returns once the relay is holding the room, or with the reason it isn't.</summary>
    public async Task<string?> OpenAsync()
    {
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        try
        {
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            soon.CancelAfter(TimeSpan.FromSeconds(12));
            await _ws.ConnectAsync(_relay, soon.Token);
            await _ws.SendAsync(Encoding.ASCII.GetBytes("{\"r\":\"host\",\"room\":\"" + HelpCrypto.Room(_secret) + "\"}"), WebSocketMessageType.Text, true, soon.Token);
            var first = await ReadAsync(soon.Token);
            if (first is not { Text: true } m || Say(m.Data).T != "ok") return "busy";
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException or IOException) { return "unreachable"; }
        _ = Task.Run(RunAsync);
        return null;
    }

    private static (string? T, string? Why) Say(byte[] data)
    {
        try
        {
            using var d = JsonDocument.Parse(data);
            return (d.RootElement.GetProperty("t").GetString(), d.RootElement.TryGetProperty("why", out var w) ? w.GetString() : null);
        }
        catch { return default; }
    }

    private async Task<(bool Text, byte[] Data)?> ReadAsync(CancellationToken ct)
    {
        var buf = new byte[4096];
        using var all = new MemoryStream();
        while (true)
        {
            var r = await _ws!.ReceiveAsync(buf.AsMemory(), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            all.Write(buf, 0, r.Count);
            if (all.Length > 64 * 1024) return null; // the helper's page never sends anything near this
            if (r.EndOfMessage) return (r.MessageType == WebSocketMessageType.Text, all.ToArray());
        }
    }

    private async Task RunAsync()
    {
        var why = "lost";
        var here = false; // a guest who proved they have the link
        try
        {
            while (await ReadAsync(_stop.Token) is { } m)
            {
                if (m.Text)
                {
                    switch (Say(m.Data).T)
                    {
                        case "peer":
                            // The relay pairs one guest at a time and says when they go. Another one while somebody is here, or after the
                            // door was closed, means it is putting someone in their place.
                            if (here || _locked) { why = "broken"; return; }
                            _crypto?.Dispose();
                            _crypto = new HelpCrypto(_secret); // fresh keys for every guest
                            break;
                        case "gone":
                            if (here) { here = false; Left?.Invoke(); }
                            break;
                    }
                    continue;
                }
                if (_crypto is not { } c) continue;
                if (!c.Ready)
                {
                    if (c.OnCommit(m.Data) is { } answer) { await RawAsync(answer, WebSocketMessageType.Binary); continue; }
                    if (c.OnReveal(m.Data)) { here = true; Joined?.Invoke(c.Code); continue; }
                    await DropAsync();
                    continue;
                }
                if (c.Open(m.Data) is not { } plain) { why = "broken"; break; } // changed or repeated on the way: trust nothing more
                Message?.Invoke(plain);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
        catch (Exception ex) { BrowserController.Log("help: the connection stopped: " + ex.Message); why = "broken"; }
        finally
        {
            if (!_stop.IsCancellationRequested) { _stop.Cancel(); Ended?.Invoke(why); }
            try { _ws?.Abort(); } catch { }
        }
    }

    private async Task RawAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type)
    {
        await _send.WaitAsync(_stop.Token);
        try { await _ws!.SendAsync(data, type, true, _stop.Token); }
        finally { _send.Release(); }
    }

    /// <summary>Encrypts and sends one message. False once the connection is over.</summary>
    public async Task<bool> SendAsync(ReadOnlyMemory<byte> plain)
    {
        try
        {
            await _send.WaitAsync(_stop.Token);
            try
            {
                if (_crypto is not { Ready: true } c) return false;
                await _ws!.SendAsync(c.Seal(plain.Span), WebSocketMessageType.Binary, true, _stop.Token); // sealed in the order it is sent
                return true;
            }
            finally { _send.Release(); }
        }
        catch { return false; }
    }

    /// <summary>Nobody else can join any more, also not after this guest has left.</summary>
    public Task LockAsync() { _locked = true; return QuietAsync("{\"t\":\"lock\"}"); }
    /// <summary>Sends the guest away; the link keeps working for someone else.</summary>
    public Task DropAsync() => QuietAsync("{\"t\":\"drop\"}");

    private async Task QuietAsync(string json) { try { await RawAsync(Encoding.ASCII.GetBytes(json), WebSocketMessageType.Text); } catch { } }

    /// <summary>Ends it from this side, letting what was already sent go out first.</summary>
    public async Task CloseAsync()
    {
        try
        {
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (_ws is { State: WebSocketState.Open } ws)
            {
                await _send.WaitAsync(soon.Token);
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, soon.Token); }
                finally { _send.Release(); }
            }
        }
        catch { }
        Dispose();
    }

    public void Dispose()
    {
        try { _stop.Cancel(); } catch { }
        try { _ws?.Abort(); } catch { }
    }
}
