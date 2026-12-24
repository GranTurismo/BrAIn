using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrAIn.Browser;
using BrAIn.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace BrAIn.Cli;

/// <summary>
/// <c>brain mcp</c> while no BrAIn is open. AI apps start it with every session, so starting it must not open a browser:
/// it answers the handshake and the tool list itself (the same tools, saved flows and site APIs included) and opens BrAIn
/// the first time a tool is actually used. From then on it is a plain pipe to that BrAIn.
/// On Windows it is every AI app's way in (also while BrAIn is open), and it outlives the BrAIn it talks to: when that one
/// closes (Quit in the tray, an update) the bridge answers the handshake itself again and the next tool call finds or starts
/// BrAIn anew, so the AI app's session never has to be restarted.
/// </summary>
internal static class LazyMcp
{
    private const string InitId = "brain-mcp-init";
    private const string InitIdJson = "\"" + InitId + "\"";

    internal static int Run()
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var writing = new object();
        // whole messages only: the server here, BrAIn and this class all write to the client
        void Emit(byte[] line)
        {
            lock (writing)
            {
                try { stdout.Write(line); stdout.Flush(); }
                catch (IOException) { } // the client went away
            }
        }

        var gate = new object();
        var queue = new List<byte[]>();          // calls waiting for BrAIn to open
        Socket? live = null;                     // set once BrAIn is open and knows the client
        var opening = false;
        byte[]? initialize = null;               // what the client said first, to be repeated to BrAIn
        var settled = new ManualResetEventSlim(true); // no start is under way
        var hungUp = new ManualResetEventSlim();      // BrAIn closed its end
        var done = new ManualResetEventSlim();
        var owed = new HashSet<string>();             // the calls that waited for the start, not yet answered
        var answered = new ManualResetEventSlim(true);
        var reconnects = OperatingSystem.IsWindows(); // BrAIn closing does not end the bridge: the next call opens it again
        HashSet<string>? flying = null;               // reconnects: the calls the BrAIn connected now has not answered yet
        var clientGone = false;

        void Settle(string? id)
        {
            if (id is null) return;
            lock (gate)
                if (owed.Remove(id) && owed.Count == 0) answered.Set();
        }

        // Windows keeps a log (brain.log): what this bridge could and could not reach is the first thing to look at when an AI
        // app says BrAIn could not be opened
        static void Note(string what)
        {
            if (OperatingSystem.IsWindows()) BrowserController.Log($"bridge {Environment.ProcessId}: {what}");
        }
        Note($"started for an AI app, {WinPackage.Describe()}; BrAIn is reached on {ControlPaths.Socket()}");

        var (options, services) = Listing();
        var feed = new Pipe();
        var server = McpServer.Create(new StreamServerTransport(feed.Reader.AsStream(), new LineSink(Emit), "brain-mcp", NullLoggerFactory.Instance),
            options, NullLoggerFactory.Instance, services);
        var local = Task.Run(() => server.RunAsync());

        void Open()
        {
            IEnumerator<byte[]> fromBrain;
            Socket? s = null;
            try
            {
                var socket = ControlPaths.Socket();
                if (ControlClient.GetInfo() is null)
                    Note($"a tool was called and no BrAIn answers on {socket} ({ControlClient.LastError ?? "no reply"}): starting BrAIn");
                if (!ControlClient.EnsureRunning(quiet: true) || (s = ControlClient.TryConnect()) is null)
                    throw new IOException($"BrAIn is not answering on {socket} ({ControlClient.LastError ?? "no reply"})");
                s.Send("mcp\n"u8);
                fromBrain = ReadLines(new NetworkStream(s)).GetEnumerator();
                if (initialize is not null)
                {
                    // introduce the client to BrAIn exactly as it introduced itself here, and keep BrAIn's answer to ourselves
                    var hello = JsonNode.Parse(initialize)!.AsObject();
                    hello["id"] = InitId;
                    s.Send(Line(hello));
                    s.ReceiveTimeout = 30_000;
                    while (true)
                    {
                        if (!fromBrain.MoveNext()) throw new IOException("BrAIn closed the connection");
                        if (Peek(fromBrain.Current).Id == InitIdJson) break;
                        Emit(fromBrain.Current);
                    }
                    s.ReceiveTimeout = 0;
                    s.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n"u8);
                }
                lock (gate)
                {
                    var mine = reconnects ? new HashSet<string>() : null;
                    foreach (var q in queue)
                    {
                        if (Peek(q) is { Method: "tools/call", Id: { } id }) { owed.Add(id); answered.Reset(); mine?.Add(id); }
                        s.Send(q);
                    }
                    queue.Clear();
                    hungUp.Reset();
                    flying = mine;
                    live = s;
                }
                Note("attached to the BrAIn that answers on " + socket);
            }
            catch (Exception ex) // whatever it was: the calls get an answer, and the next one tries again
            {
                Console.Error.WriteLine("brain mcp: " + ex.Message);
                Note("could not reach BrAIn: " + ex.Message);
                s?.Dispose();
                lock (gate)
                {
                    foreach (var q in queue)
                        if (Failed(q, ex.Message) is { } answer) Emit(answer);
                    queue.Clear();
                    opening = false; // the next call tries again
                    settled.Set();
                }
                return;
            }
            settled.Set();
            // BrAIn itself lists the tools from here on: let the client ask again, in case anything differs
            if (initialize is not null) Emit("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n"u8.ToArray());
            HashSet<string>? sent;
            lock (gate) sent = ReferenceEquals(live, s) ? flying : null;
            try
            {
                while (fromBrain.MoveNext())
                {
                    Emit(fromBrain.Current);
                    if (sent is null && answered.IsSet) continue;
                    if (Peek(fromBrain.Current) is not { Method: null, Id: var id }) continue;
                    if (!answered.IsSet) Settle(id);
                    if (sent is not null && id is not null) lock (gate) sent.Remove(id);
                }
            }
            catch { } // the connection broke: the same as BrAIn closing it
            answered.Set();
            hungUp.Set();
            if (reconnects && !Volatile.Read(ref clientGone))
            {
                // BrAIn was closed but the AI app is still there: the calls it never answered get an answer now, the handshake
                // and the tool list are answered here again, and the next tool call finds BrAIn or starts it
                string[] lost;
                lock (gate)
                {
                    lost = sent is null ? Array.Empty<string>() : sent.ToArray();
                    sent?.Clear();
                    if (ReferenceEquals(live, s)) { live = null; flying = null; opening = false; }
                    owed.Clear();
                }
                try { s.Dispose(); } catch { }
                foreach (var id in lost) Emit(Lost(id));
                Note("BrAIn closed the connection; the next tool call finds it or starts it again");
                return;
            }
            // BrAIn was closed: end like a plain pipe does
            done.Set();
        }

        void Listen()
        {
            try
            {
                foreach (var line in ReadLines(stdin))
                {
                    var method = Peek(line).Method;
                    if (method == "notifications/cancelled") Settle(Cancelled(line)); // no answer will come for that one
                    lock (gate)
                    {
                        if (live is not null)
                        {
                            if (!reconnects) { live.Send(line); continue; }
                            try
                            {
                                live.Send(line);
                                if (method == "tools/call" && Peek(line).Id is { } sentId) flying?.Add(sentId);
                                continue;
                            }
                            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                            {
                                // BrAIn went away between two messages: this one is handled as if it had never been open
                                live = null; flying = null; opening = false;
                            }
                        }
                        if (method == "tools/call" || (opening && method == "notifications/cancelled"))
                        {
                            queue.Add(line);
                            if (!opening)
                            {
                                opening = true;
                                settled.Reset();
                                new Thread(Open) { IsBackground = true }.Start();
                            }
                            continue;
                        }
                    }
                    if (method == "initialize") initialize = line;
                    feed.Writer.WriteAsync(line).AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or ObjectDisposedException) { }

            // the client went away (stdin closed): a call that had to wait for BrAIn still gets there and is answered (a script
            // that pipes everything in at once), then the last answers have a moment to arrive
            Volatile.Write(ref clientGone, true);
            settled.Wait(TimeSpan.FromSeconds(75));
            Socket? s;
            lock (gate) s = live;
            if (s is not null)
            {
                answered.Wait(TimeSpan.FromSeconds(30));
                try { s.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
                hungUp.Wait(TimeSpan.FromSeconds(2));
            }
            feed.Writer.Complete();
            try { local.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
            done.Set();
        }

        new Thread(Listen) { IsBackground = true }.Start();
        done.Wait();
        return 0;
    }

    /// <summary>The tool list as a running BrAIn would give it, with nothing behind the tools: they are never run here.</summary>
    private static (McpServerOptions, IServiceProvider) Listing()
    {
        var services = new ServiceCollection();
        // registered so that the tools' schemas come out as in the browser; nothing here ever asks for one of them
        static T Never<T>(IServiceProvider _) => throw new InvalidOperationException("BrAIn is not open");
        services.AddSingleton(Never<BrowserController>);
        services.AddSingleton(Never<BrowserTabRegistry>);
        services.AddSingleton(Never<ActivityLog>);
        services.AddSingleton(Never<FlowService>);
        services.AddSingleton(Never<ApiService>);
        services.AddSingleton(Never<UserScriptStore>);
        services.AddMcpServer(ToolSet.Configure).WithBrainTools();
        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        options.ToolCollection ??= new McpServerPrimitiveCollection<McpServerTool>();
        // the user's saved flows and approved site APIs are tools too; both are read from this profile's folder
        try
        {
            new FlowService(ControlPaths.StoreDir()).Attach(options.ToolCollection);
            new ApiService(ControlPaths.StoreDir()).Attach(options.ToolCollection);
        }
        catch (Exception ex) { Console.Error.WriteLine($"brain mcp: saved flows unavailable: {ex.Message}"); }
        return (options, provider);
    }

    /// <summary>The method of a message and its id as written (quotes and all), as far as it has them.</summary>
    private static (string? Method, string? Id) Peek(byte[] line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return default;
            return (o.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null,
                o.TryGetProperty("id", out var id) ? id.GetRawText() : null);
        }
        catch (JsonException) { return default; } // not ours to judge: the server answers it
    }

    /// <summary>The id of the request a <c>notifications/cancelled</c> message gives up on.</summary>
    private static string? Cancelled(byte[] line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                   && p.TryGetProperty("requestId", out var id) ? id.GetRawText() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The answer to a tool call that never reached BrAIn, with what went wrong (<paramref name="why"/>) so that the
    /// AI app can pass it on.</summary>
    private static byte[]? Failed(byte[] call, string? why = null)
    {
        if (JsonNode.Parse(call) is not JsonObject o || o["id"] is not { } id) return null;
        return Line(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "BrAIn could not be opened, so this tool did not run. Ask the user to open BrAIn, then try again."
                        + (string.IsNullOrWhiteSpace(why) ? "" : " (What went wrong: " + why + (OperatingSystem.IsWindows() ? ". More in %LOCALAPPDATA%\\BrAIn\\brain.log" : "") + ")"),
                }),
                ["isError"] = true,
            },
        });
    }

    /// <summary>The answer to a tool call that BrAIn had taken but did not answer before it closed. <paramref name="id"/> is the
    /// call's id as it was written (JSON).</summary>
    private static byte[] Lost(string id) => Line(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = JsonNode.Parse(id),
        ["result"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = "BrAIn was closed before this finished, so it may not have happened. Call the tool again: BrAIn opens again by itself.",
            }),
            ["isError"] = true,
        },
    });

    private static byte[] Line(JsonNode message) => Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");

    /// <summary>The newline-ended messages of a stream, newline included.</summary>
    private static IEnumerable<byte[]> ReadLines(Stream from)
    {
        var buffer = new byte[65536];
        var line = new MemoryStream();
        int n;
        while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = 0;
            int end;
            while ((end = Array.IndexOf(buffer, (byte)'\n', start, n - start)) >= 0)
            {
                line.Write(buffer, start, end - start + 1);
                yield return line.ToArray();
                line.SetLength(0);
                start = end + 1;
            }
            line.Write(buffer, start, n - start);
        }
        if (line.Length == 0) yield break;
        line.WriteByte((byte)'\n');
        yield return line.ToArray();
    }

    /// <summary>A write-only stream that hands on what is written to it one whole line at a time.</summary>
    private sealed class LineSink(Action<byte[]> emit) : Stream
    {
        private readonly MemoryStream _line = new();

        public override void Write(ReadOnlySpan<byte> data)
        {
            lock (_line)
            {
                int end;
                while ((end = data.IndexOf((byte)'\n')) >= 0)
                {
                    _line.Write(data[..(end + 1)]);
                    emit(_line.ToArray());
                    _line.SetLength(0);
                    data = data[(end + 1)..];
                }
                _line.Write(data);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer.AsSpan(offset, count)); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Write(buffer.Span); return default; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
