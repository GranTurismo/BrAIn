using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BrainRelay;

/// <summary>What the relay allows. Every number can be set from the environment (RELAY_…) so tests can use small ones.</summary>
internal sealed record Limits
{
    /// <summary>Rooms at the same time, for everyone together, and connections from one address.</summary>
    public int Rooms { get; init; } = Env("RELAY_ROOMS", 400);
    public int PerAddress { get; init; } = Env("RELAY_PER_ADDRESS", 12);
    /// <summary>New connections from one address in ten minutes.</summary>
    public int JoinsPerTenMinutes { get; init; } = Env("RELAY_JOINS", 60);
    /// <summary>How long a room waits for someone to come (seconds), and how long a session lasts at most.</summary>
    public int WaitSeconds { get; init; } = Env("RELAY_WAIT", 12 * 60);
    public int SessionSeconds { get; init; } = Env("RELAY_SESSION", 130 * 60);
    /// <summary>The largest single message: the browser being helped sends pictures, the helper only clicks and keys.</summary>
    public int HostMessage { get; init; } = Env("RELAY_HOST_MSG", 1024 * 1024);
    public int GuestMessage { get; init; } = Env("RELAY_GUEST_MSG", 16 * 1024);
    /// <summary>Bytes a second one side may send on average (with ten seconds' worth in hand).</summary>
    public int HostRate { get; init; } = Env("RELAY_HOST_RATE", 1536 * 1024);
    public int GuestRate { get; init; } = Env("RELAY_GUEST_RATE", 32 * 1024);

    /// <summary>Bytes of half-arrived messages held for everyone together. Past it, whoever asks for more is disconnected.</summary>
    public long Memory { get; init; } = Env("RELAY_MEMORY_MB", 96) * 1024L * 1024L;

    private static int Env(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;
}

/// <summary>
/// The meeting point of BrAIn's "Get help": it pairs the browser that asked for help (the host) with the person who opened the link
/// (the guest) and passes messages between them.
///
/// It never sees what is in them. Both sides derive the room's name and their keys from a secret that only the link carries (after the
/// '#', which browsers don't send to a server), so all the relay learns is that two connections named the same random room, how much
/// they send and when. Nothing is stored, and nothing about a room is logged.
///
///   1. Each side connects and sends one text message: {"r":"host","room":"…"} or {"r":"guest","room":"…"}.
///   2. The host gets {"t":"ok"} and waits. When a guest arrives both get {"t":"peer"}.
///   3. From then on every binary message goes to the other side as it is.
///   4. The host may send {"t":"lock"} (nobody else can join any more: sent once it trusts the guest) or {"t":"drop"} (send this guest
///      away and wait for another). When either side goes, the other gets {"t":"gone"}.
/// </summary>
internal sealed class Relay(Limits limits)
{
    private sealed class Side(WebSocket ws, CancellationTokenSource stop)
    {
        public readonly WebSocket Ws = ws;
        public readonly CancellationTokenSource Stop = stop;
        private readonly SemaphoreSlim _send = new(1, 1); // a WebSocket takes one send at a time

        public async Task<bool> SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type, CancellationToken ct)
        {
            var held = false;
            CancellationTokenSource? slow = null;
            try // it may have left a moment ago, with everything here disposed: then the answer is simply no
            {
                slow = CancellationTokenSource.CreateLinkedTokenSource(ct, Stop.Token);
                slow.CancelAfter(TimeSpan.FromSeconds(20)); // the other side stopped reading: don't hold the room for it
                await _send.WaitAsync(slow.Token);
                held = true;
                if (Ws.State != WebSocketState.Open) return false;
                await Ws.SendAsync(data, type, true, slow.Token);
                return true;
            }
            catch { try { Stop.Cancel(); } catch { } return false; }
            finally { if (held) _send.Release(); slow?.Dispose(); }
        }

        public Task<bool> SayAsync(string json) => SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, CancellationToken.None);
    }

    private sealed class Room(Side host)
    {
        public readonly Side Host = host;
        public Side? Guest;
        public bool Locked;
        public readonly long Born = Environment.TickCount64;
    }

    private readonly Dictionary<string, Room> _rooms = new(StringComparer.Ordinal); // lock on itself
    private sealed class Caller { public int Open; public readonly Queue<long> Recent = new(); }
    private readonly Dictionary<string, Caller> _joins = new();                     // by address: open connections, recent joins. Lock on itself

    public int RoomCount { get { lock (_rooms) return _rooms.Count; } }

    /// <summary>Runs one connection until it ends.</summary>
    public async Task RunAsync(WebSocket ws, string address, CancellationToken aborted)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        var me = new Side(ws, stop);
        var counted = Enter(address);
        try
        {
            var no = "busy";
            if (counted)
                no = await HelloAsync(ws, stop.Token) is var (role, name) ? await (role == "host" ? HostAsync(me, name) : GuestAsync(me, name)) : "hello";
            if (no is null) return;
            await EndAsync(me, no);
            // let the reason arrive: cutting the connection now could throw it away unread
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var buf = new byte[1024];
            while ((await ws.ReceiveAsync(buf.AsMemory(), soon.Token)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { /* it went away */ }
        finally
        {
            if (counted) Leave(address);
            try { ws.Abort(); } catch { }
        }
    }

    // ---------------------------------------------------------------- joining

    /// <summary>Counts the connection in. False: this address has too many open, or opened too many lately.</summary>
    private bool Enter(string address)
    {
        var now = Environment.TickCount64;
        lock (_joins)
        {
            if (_joins.Count > 5000)
                foreach (var k in _joins.Where(j => now - j.Value.Recent.LastOrDefault() > 600_000 && j.Value.Open == 0).Select(j => j.Key).ToList()) _joins.Remove(k);
            if (!_joins.TryGetValue(address, out var a)) _joins[address] = a = new();
            while (a.Recent.Count > 0 && now - a.Recent.Peek() > 600_000) a.Recent.Dequeue();
            if (a.Open >= limits.PerAddress || a.Recent.Count >= limits.JoinsPerTenMinutes) return false;
            a.Open++;
            a.Recent.Enqueue(now);
            return true;
        }
    }

    private void Leave(string address)
    {
        lock (_joins) if (_joins.TryGetValue(address, out var a)) a.Open--;
    }

    private static async Task<(string Role, string Room)?> HelloAsync(WebSocket ws, CancellationToken ct)
    {
        using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        soon.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[256];
        var r = await ws.ReceiveAsync(buf.AsMemory(), soon.Token);
        if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage) return null;
        try
        {
            using var d = JsonDocument.Parse(buf.AsMemory(0, r.Count));
            var role = d.RootElement.GetProperty("r").GetString();
            var room = d.RootElement.GetProperty("room").GetString();
            // 32 bytes as base64url: nothing anyone could guess, and nothing else is accepted as a name
            if (role is not ("host" or "guest") || room is not { Length: 43 } || !room.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
            return (role, room);
        }
        catch { return null; }
    }

    /// <summary>Null when the session ran and is over, otherwise why it couldn't start.</summary>
    private async Task<string?> HostAsync(Side me, string name)
    {
        var room = new Room(me);
        string? no = null;
        lock (_rooms)
        {
            if (_rooms.Count >= limits.Rooms) no = "busy";
            else if (!_rooms.TryAdd(name, room)) no = "taken";
        }
        if (no is not null) return no;
        // a room nobody comes to ends, and so does one that went on too long
        using var clock = new Timer(_ =>
        {
            var age = (Environment.TickCount64 - room.Born) / 1000;
            bool empty;
            lock (_rooms) empty = room.Guest is null;
            if (age > limits.SessionSeconds || (empty && !room.Locked && age > limits.WaitSeconds)) { try { me.Stop.Cancel(); } catch { } }
        }, null, 1000, 1000);
        try
        {
            await me.SayAsync("{\"t\":\"ok\"}");
            await PumpAsync(me, () => room.Guest, limits.HostMessage, limits.HostRate, async text =>
            {
                Side? guest;
                switch (text)
                {
                    case "lock":
                        lock (_rooms) if (room.Guest is not null) room.Locked = true;
                        break;
                    case "drop":
                        lock (_rooms) { guest = room.Locked ? null : room.Guest; if (guest is not null) room.Guest = null; }
                        if (guest is not null) await EndAsync(guest, "drop");
                        break;
                }
            });
        }
        finally
        {
            Side? guest;
            lock (_rooms) { if (_rooms.TryGetValue(name, out var now) && now == room) _rooms.Remove(name); guest = room.Guest; room.Guest = null; }
            if (guest is not null) await EndAsync(guest, "gone");
        }
        return null;
    }

    private async Task<string?> GuestAsync(Side me, string name)
    {
        Room? room;
        string? no = null;
        lock (_rooms)
        {
            if (!_rooms.TryGetValue(name, out room)) no = "none";
            else if (room.Guest is not null || room.Locked) no = "taken";
            else room.Guest = me;
        }
        if (no is not null) return no;
        try
        {
            if (!await me.SayAsync("{\"t\":\"peer\"}") || !await room!.Host.SayAsync("{\"t\":\"peer\"}")) return null;
            await PumpAsync(me, () => room.Guest == me ? room.Host : null, limits.GuestMessage, limits.GuestRate, _ => Task.CompletedTask);
        }
        finally
        {
            bool was;
            lock (_rooms) { was = room!.Guest == me; if (was) room.Guest = null; }
            if (was) await room.Host.SayAsync("{\"t\":\"gone\"}");
        }
        return null;
    }

    // ---------------------------------------------------------------- passing messages on

    /// <summary>Reads one side and hands every binary message to the other, in order. The next message is read only once the last one is
    /// written, so a slow receiver slows the sender down instead of filling the relay's memory.</summary>
    private async Task PumpAsync(Side me, Func<Side?> other, int maxMessage, int rate, Func<string, Task> onText)
    {
        const int small = 8 * 1024;
        var buf = new byte[Math.Min(maxMessage, small)];
        long held = 0;                                                     // what this connection's buffer takes of the common ceiling
        double budget = rate * 10.0;
        var last = Environment.TickCount64;
        try
        {
            while (me.Ws.State == WebSocketState.Open)
            {
                var n = 0;
                ValueWebSocketReceiveResult r;
                using var whole = CancellationTokenSource.CreateLinkedTokenSource(me.Stop.Token);
                do
                {
                    if (n == buf.Length)
                    {
                        if (buf.Length >= maxMessage || other() is null) return; // too big, or a lot of it for nobody: the connection ends
                        var size = Math.Min(maxMessage, buf.Length * 4);
                        if (Interlocked.Add(ref _held, size - held) > limits.Memory) { held = size; return; }
                        held = size;
                        Array.Resize(ref buf, size);
                    }
                    r = await me.Ws.ReceiveAsync(buf.AsMemory(n), whole.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    if (n == 0 && !r.EndOfMessage) whole.CancelAfter(TimeSpan.FromSeconds(30)); // begun: it has to end some time
                    n += r.Count;
                } while (!r.EndOfMessage);

                var now = Environment.TickCount64;
                budget = Math.Min(rate * 10.0, budget + rate * (now - last) / 1000.0) - n - 64; // small messages cost something too
                last = now;
                if (budget < 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, -budget / rate)), me.Stop.Token);

                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    if (other() is { } to) await to.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, me.Stop.Token);
                }
                else if (n <= 64)
                {
                    string? t = null;
                    try { using var d = JsonDocument.Parse(buf.AsMemory(0, n)); t = d.RootElement.GetProperty("t").GetString(); } catch { }
                    if (t is not null) await onText(t);
                }
                if (buf.Length > 256 * 1024 && n < 64 * 1024) // a large picture was an exception
                {
                    buf = new byte[Math.Min(maxMessage, small)];
                    Interlocked.Add(ref _held, -held);
                    held = 0;
                }
            }
        }
        finally { Interlocked.Add(ref _held, -held); }
    }
    private long _held;

    /// <summary>Tells a side why it is over and closes it.</summary>
    private static async Task EndAsync(Side side, string why)
    {
        await side.SayAsync("{\"t\":\"" + (why is "gone" or "drop" ? why : "no\",\"why\":\"" + why) + "\"}");
        try
        {
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (side.Ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await side.Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, why, soon.Token);
        }
        catch { }
        try { side.Stop.CancelAfter(1000); } catch { }
    }
}
