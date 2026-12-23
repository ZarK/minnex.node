using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Minnex.Node.Host.Broker;

/// <summary>The body of <c>POST /v1/sessions/prepare</c> (node-api.md, Sessions and realtime).</summary>
public sealed record SessionRequest(string? App, string? Function, IReadOnlyList<string>? Modalities, string? Instructions, string? Voice);

public sealed record SessionView(
    string Id,
    string Function,
    string Pipeline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Backend,
    DateTime ExpiresAt,
    string Url);

public sealed record SessionBody(SessionView Session);

/// <summary>
/// Live sessions: an app prepares a session, then opens <c>/v1/realtime</c>. With a url route Node relays the WebSocket
/// frames to the realtime backend of the route (W2.4); under auto it serves them with its own pipeline (W2.5). While the
/// socket is open, background and idle work waits on the backend that the session uses, and on the graphics adapter of
/// this computer when that backend runs here.
/// </summary>
public sealed class LiveSessions(NodeBroker broker, TimeProvider time) : IDisposable
{
    static readonly TimeSpan OpenWithin = TimeSpan.FromSeconds(60);
    static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(10);
    static readonly TimeSpan CloseWithin = TimeSpan.FromSeconds(2);

    readonly object _gate = new();
    readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The sessions with an open socket, for <c>/v1/status</c>.</summary>
    public int Active
    {
        get
        {
            lock (_gate) return _sessions.Values.Count(session => session.OpenedAt is not null);
        }
    }

    public SessionView Prepare(SessionRequest? request)
    {
        if (request is null) throw NodeFailure.Invalid("The body must be a session request.");
        if (string.IsNullOrWhiteSpace(request.App)) throw NodeFailure.Invalid("app is required.", "app");
        if (string.IsNullOrWhiteSpace(request.Function)) throw NodeFailure.Invalid("function is required.", "function");
        if (request.Modalities is not { Count: > 0 } modalities || modalities.Any(m => m is not ("audio" or "image")))
            throw NodeFailure.Invalid("modalities must name audio, image, or both.", "modalities");
        var (function, target) = broker.Resolver.Resolve(request.App, request.Function, null, "realtime");
        var backend = target as BackendTarget;
        if (backend is not null && broker.Backends.TryGet(backend.BackendId, out var server) && server.KnownDown && !server.Busy)
            throw new NodeFailure(503, "backend_unavailable", server.DownText(t => t.ToLocalTime().ToString("HH:mm:ss")), "Start the model server or change the route of the function.");
        var session = new Session(Ids.New("ss"), request.App, function.Id, backend?.BackendId, backend?.ModelId ?? "minnex-node", request.Instructions, request.Voice, Now + OpenWithin, modalities, target as LiveTarget);
        lock (_gate)
        {
            Purge();
            _sessions.Add(session.Id, session);
        }
        return new SessionView(session.Id, session.Function, session.Own is null ? "relay" : "node", session.Backend, session.ExpiresAt, $"/v1/realtime?session={session.Id}");
    }

    /// <summary>Ends a session. Returns false when there is no such session.</summary>
    public bool End(string id)
    {
        Session? session;
        lock (_gate)
        {
            Purge();
            if (!_sessions.TryGetValue(id, out session)) return false;
            if (session.OpenedAt is null) _sessions.Remove(id);
        }
        session.Stop.Cancel();
        return true;
    }

    /// <summary>The sessions with an open socket, for <c>/v1/queue</c>.</summary>
    public IReadOnlyList<QueueItem> Queue(string? app)
    {
        lock (_gate)
        {
            return _sessions.Values.Where(s => s.OpenedAt is not null && (app is null || s.App == app))
                .Select(s => new QueueItem(s.Id, "session", s.App, s.Function, "live", new ModelPin(s.Model), null, "running", null, s.OpenedAt!.Value, s.Backend is null ? null : $"backend:{s.Backend}"))
                .ToArray();
        }
    }

    /// <summary>Serves <c>GET /v1/realtime</c>. The backend's socket opens first, so that a failure is still an HTTP status.</summary>
    public async Task<IResult> Relay(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) throw NodeFailure.Invalid("Open /v1/realtime as a WebSocket.");
        var session = Claim(context.Request.Query["session"].ToString());
        try
        {
            if (session.Own is { } own)
            {
                if (broker.Native is not ISpeechEngine speech) throw new NodeFailure(503, "function_unavailable", "This Node has no speech engine.");
                using var holds = HoldChat(session, own);
                var voice = speech.Listen();
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await new LivePipeline(broker, speech, voice, time, socket, session, own).Run(session.Stop.Token);
                return Results.Empty;
            }
            using var backend = await Connect(session);
            using var app = await context.WebSockets.AcceptWebSocketAsync();
            await Run(session, app, backend);
            return Results.Empty;
        }
        finally
        {
            lock (_gate) _sessions.Remove(session.Id);
        }
    }

    public void Dispose()
    {
        Session[] open;
        lock (_gate) open = [.. _sessions.Values];
        foreach (var session in open) session.Stop.Cancel();
    }

    /// <summary>A session opens once, before its time ends.</summary>
    Session Claim(string id)
    {
        lock (_gate)
        {
            Purge();
            if (!_sessions.TryGetValue(id, out var session) || session.OpenedAt is not null)
                throw new NodeFailure(404, "not_found", $"No session {id} waits to open. A session opens once, within 60 seconds.", "Prepare a new session.");
            session.OpenedAt = Now;
            return session;
        }
    }

    void Purge()
    {
        var now = Now;
        foreach (var late in _sessions.Values.Where(s => s.OpenedAt is null && s.ExpiresAt <= now).ToArray()) _sessions.Remove(late.Id);
    }

    /// <summary>Holds the servers that can answer in the pipeline, all those of a route: each call can go to any of them.</summary>
    Holds HoldChat(Session session, LiveTarget own)
    {
        var chat = broker.Resolver.Resolve(session.App, own.Chat, null, "chat").Target as BackendTarget;
        var route = broker.Resolver.Routes.For(own.Chat);
        string[] servers = route.Kind == "url" ? [.. route.Targets.Select(t => t.Backend)] : chat is null ? [] : [chat.BackendId];
        return new Holds(broker, servers, servers.Any(id => broker.Backends.TryGet(id, out var backend) && new Uri(backend.Url).IsLoopback));
    }

    async Task<ClientWebSocket> Connect(Session session)
    {
        if (!broker.Backends.TryGet(session.Backend!, out var backend))
            throw new NodeFailure(503, "function_unavailable", $"Backend {session.Backend} was removed.");
        // As every other call to a backend: audio for a private server stays out of a system proxy.
        var socket = new ClientWebSocket { Options = { Proxy = null } };
        if (broker.Backends.Key(session.Backend!) is { } key) socket.Options.SetRequestHeader("Authorization", $"Bearer {key}");
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token);
        connecting.CancelAfter(ConnectWithin);
        try
        {
            await socket.ConnectAsync(RealtimeUri(backend.Url, session.Model), connecting.Token);
            session.OnThisComputer = new Uri(backend.Url).IsLoopback;
            return socket;
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            socket.Dispose();
            throw new NodeFailure(503, "backend_unavailable", $"{backend.Label} did not open a realtime socket: {e.Message}", "Start the model server or change the route of the function.");
        }
    }

    internal static Uri RealtimeUri(string url, string model)
    {
        var uri = new UriBuilder($"{url}/realtime") { Query = $"model={Uri.EscapeDataString(model)}" };
        uri.Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        return uri.Uri;
    }

    async Task Run(Session session, WebSocket app, WebSocket backend)
    {
        var toApp = new Sender(app);
        var toBackend = new Sender(backend);
        // When one side ends, the other has a moment to answer; a receive that is cancelled then drops its socket.
        using var closing = new CancellationTokenSource();
        void Finished() => closing.CancelAfter(CloseWithin);
        using var holds = new Holds(broker, [session.Backend!], session.OnThisComputer);
        try
        {
            if (FirstUpdate(session) is { } update) await toBackend.Send(update, WebSocketMessageType.Text, true, closing.Token);
            using var stopped = session.Stop.Token.Register(() =>
            {
                _ = toApp.Close(WebSocketCloseStatus.NormalClosure, "The session ended.");
                _ = toBackend.Close(WebSocketCloseStatus.NormalClosure, "The session ended.");
                Finished();
            });
            await Task.WhenAll(Pump(app, toBackend, Finished, closing.Token), Pump(backend, toApp, Finished, closing.Token));
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            await toApp.Close(WebSocketCloseStatus.InternalServerError, "The backend went away.");
        }
    }

    /// <summary>The prepared instructions and voice as a <c>session.update</c>. Nothing goes out when the app gave neither: not every server takes this event.</summary>
    internal static byte[]? FirstUpdate(Session session)
    {
        if (session.Instructions is null && session.Voice is null) return null;
        var settings = new JsonObject { ["type"] = "realtime" };
        if (session.Instructions is not null) settings["instructions"] = session.Instructions;
        if (session.Voice is not null) settings["audio"] = new JsonObject { ["output"] = new JsonObject { ["voice"] = session.Voice } };
        return Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "session.update", ["session"] = settings }.ToJsonString());
    }

    /// <summary>Copies frames as they come, so that nothing gathers in Node and a slow reader slows the sender.</summary>
    static async Task Pump(WebSocket from, Sender to, Action finished, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var part = await from.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    await to.Close(from.CloseStatus ?? WebSocketCloseStatus.NormalClosure, from.CloseStatusDescription);
                    return;
                }
                await to.Send(buffer.AsMemory(0, part.Count), part.MessageType, part.EndOfMessage, cancellationToken);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            await to.Close(WebSocketCloseStatus.InternalServerError, "The other side went away.");
        }
        finally
        {
            finished();
        }
    }

    /// <summary>Background and idle work waits while a session uses a backend.</summary>
    sealed class Holds : IDisposable
    {
        readonly NodeBroker _broker;
        readonly List<IDisposable> _held = [];

        public Holds(NodeBroker broker, IEnumerable<string> backends, bool onThisComputer)
        {
            _broker = broker;
            foreach (var backend in backends) _held.Add(broker.Leases.HoldLive($"backend:{backend}"));
            if (onThisComputer) _held.Add(broker.Leases.HoldLive("gpu:0"));
            broker.Scheduler.Wake();
        }

        public void Dispose()
        {
            foreach (var hold in _held) hold.Dispose();
            _broker.Scheduler.Wake();
        }
    }

    internal sealed class Session(string id, string app, string function, string? backend, string model, string? instructions, string? voice, DateTime expiresAt, IReadOnlyList<string> modalities, LiveTarget? own)
    {
        public string Id { get; } = id;
        public string App { get; } = app;
        public string Function { get; } = function;
        public string? Backend { get; } = backend;
        public IReadOnlyList<string> Modalities { get; } = modalities;
        public LiveTarget? Own { get; } = own;
        public string Model { get; } = model;
        public string? Instructions { get; } = instructions;
        public string? Voice { get; } = voice;
        public DateTime ExpiresAt { get; } = expiresAt;
        public DateTime? OpenedAt { get; set; }
        public bool OnThisComputer { get; set; }
        public CancellationTokenSource Stop { get; } = new();
    }

    /// <summary>A socket takes one send at a time; a close can come from another thread than the frames.</summary>
    sealed class Sender(WebSocket socket)
    {
        readonly SemaphoreSlim _one = new(1);

        public async Task Send(ReadOnlyMemory<byte> data, WebSocketMessageType type, bool end, CancellationToken cancellationToken)
        {
            await _one.WaitAsync(cancellationToken);
            try
            {
                await socket.SendAsync(data, type, end, cancellationToken);
            }
            finally
            {
                _one.Release();
            }
        }

        public async Task Close(WebSocketCloseStatus status, string? description)
        {
            await _one.WaitAsync();
            try
            {
                if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
                using var limit = new CancellationTokenSource(CloseWithin);
                await socket.CloseOutputAsync(status, description, limit.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ArgumentException)
            {
                // The socket is gone already.
            }
            finally
            {
                _one.Release();
            }
        }
    }
}

/// <summary>The session endpoints of node-api.md.</summary>
public static class SessionEndpoints
{
    public static void Map(WebApplication app, NodeBroker broker)
    {
        app.MapPost("/v1/sessions/prepare", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(async () =>
        {
            SessionRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<SessionRequest>(NodeJson.Options, aborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                throw NodeFailure.Invalid($"The body is not a session request: {e.Message}");
            }
            return Results.Json(new SessionBody(broker.Sessions.Prepare(request)), NodeJson.Options, statusCode: 201);
        }));
        // A socket that stays open would hold the stop of the host.
        app.Lifetime.ApplicationStopping.Register(broker.Sessions.Dispose);
        app.MapDelete("/v1/sessions/{id}", (string id) => broker.Sessions.End(id)
            ? Results.NoContent()
            : NodeErrors.Result(404, "not_found", $"No session {id}."));
        app.MapGet("/v1/realtime", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => broker.Sessions.Relay(context)));
    }
}
