using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

/// <summary>Sessions over the transport of Node, relayed to a server on loopback.</summary>
public class LiveSessionTests
{
    static Func<NodePaths, INodeTransport> Transport => paths => OperatingSystem.IsWindows()
        ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
        : new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State));

    sealed class Rig : IAsyncDisposable
    {
        public required FakeBackend Backend { get; init; }
        public required TestNode Node { get; init; }
        public required HttpClient Client { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Node.DisposeAsync();
            await Backend.DisposeAsync();
        }
    }

    static async Task<Rig> Start(bool route = true, TimeProvider? time = null)
    {
        var backend = new FakeBackend();
        await backend.Start();
        var node = await TestNode.Start(Transport, native: new FakeEngine(), time: time);
        var client = node.Client();
        var registered = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "workspace",
            version = "1.0.0",
            functions = new object[]
            {
                new { name = "live-voice", capabilities = new[] { "realtime" }, lane = "live", runsIn = "node", required = false, packs = Array.Empty<string>() },
                new { name = "index", capabilities = new[] { "embed.text" }, lane = "background", runsIn = "node", required = false, packs = Array.Empty<string>() },
                new { name = "chat", capabilities = new[] { "chat" }, lane = "interactive", runsIn = "node", required = false, packs = Array.Empty<string>() },
            },
        });
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var added = (JsonObject)JsonNode.Parse(await (await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url, type = "openai", apiKey = "test-key" })).Content.ReadAsStringAsync())!;
        if (route)
        {
            var id = (string)added["id"]!;
            var routes = await client.PutAsJsonAsync("/v1/routes", new
            {
                @default = new { kind = "auto" },
                functions = new Dictionary<string, object>
                {
                    ["workspace.live-voice"] = new { kind = "url", backend = id, model = "test-realtime" },
                    ["workspace.index"] = new { kind = "url", backend = id, model = "test-embed" },
                    ["workspace.chat"] = new { kind = "url", backend = id, model = "test-chat" },
                },
            });
            Assert.Equal(HttpStatusCode.OK, routes.StatusCode);
        }
        return new Rig { Backend = backend, Node = node, Client = client };
    }

    static async Task<JsonObject> Prepare(Rig rig, string? instructions = null, string? voice = null)
    {
        var response = await rig.Client.PostAsJsonAsync("/v1/sessions/prepare", new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" }, instructions, voice });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["session"]!;
    }

    static async Task<ClientWebSocket> Open(Rig rig, JsonObject session)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://localhost{(string)session["url"]!}"), new HttpMessageInvoker(rig.Node.Handler()), CancellationToken.None);
        return socket;
    }

    static async Task<(WebSocketMessageType Type, byte[] Data)> Receive(WebSocket socket)
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, limit.Token);
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return (part.MessageType, message.ToArray());
        }
    }

    static async Task<string> Text(WebSocket socket) => Encoding.UTF8.GetString((await Receive(socket)).Data);

    static Task Send(WebSocket socket, string text) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    static async Task<JsonObject> Status(Rig rig) => (JsonObject)JsonNode.Parse(await rig.Client.GetStringAsync("/v1/status"))!;

    static async Task<JsonArray> Queue(Rig rig) => (JsonArray)JsonNode.Parse(await rig.Client.GetStringAsync("/v1/queue"))!["items"]!;

    static async Task Until(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(30);
        }
    }

    [Fact]
    public async Task Frames_pass_both_ways_with_the_key_of_the_backend()
    {
        await using var rig = await Start();
        var session = await Prepare(rig);
        Assert.Equal("relay", (string?)session["pipeline"]);
        Assert.NotNull(session["backend"]);
        Assert.StartsWith("ss_", (string?)session["id"]);

        using var socket = await Open(rig, session);
        Assert.Contains("session.created", await Text(socket));
        Assert.Equal("?model=test-realtime", rig.Backend.RealtimeQuery);
        lock (rig.Backend.Calls) Assert.Contains("Bearer test-key", rig.Backend.Authorizations);
        Assert.Empty(rig.Backend.RealtimeEvents);

        var longEvent = $$"""{"type":"input_audio_buffer.append","audio":"{{new string('a', 200_000)}}"}""";
        await Send(socket, longEvent);
        Assert.Equal(longEvent, await Text(socket));
        var binary = new byte[100_000];
        await socket.SendAsync(binary, WebSocketMessageType.Binary, true, CancellationToken.None);
        var (type, echoed) = await Receive(socket);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(binary.Length, echoed.Length);

        var status = await Status(rig);
        Assert.Equal(1, (int)status["sessions"]!);
        Assert.Equal(1, (int)status["lanes"]!["live"]!["running"]!);
        var queued = Assert.Single(await Queue(rig));
        Assert.Equal("session", (string?)queued!["type"]);
        Assert.Equal("live", (string?)queued["lane"]);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        await Until(() => Task.FromResult(Volatile.Read(ref rig.Backend.RealtimeEnded) == 1));
        await Until(async () => (int)(await Status(rig))["sessions"]! == 0);
    }

    [Fact]
    public async Task The_prepared_instructions_and_voice_go_first()
    {
        await using var rig = await Start();
        using var socket = await Open(rig, await Prepare(rig, "Speak Norwegian.", "marin"));
        await Text(socket);
        var update = JsonNode.Parse(await Text(socket))!;
        Assert.Equal("session.update", (string?)update["type"]);
        Assert.Equal("realtime", (string?)update["session"]!["type"]);
        Assert.Equal("Speak Norwegian.", (string?)update["session"]!["instructions"]);
        Assert.Equal("marin", (string?)update["session"]!["audio"]!["output"]!["voice"]);
    }

    [Fact]
    public async Task Background_work_waits_behind_an_open_session_and_a_person_does_not()
    {
        await using var rig = await Start();
        using var socket = await Open(rig, await Prepare(rig));
        await Text(socket);

        HttpRequestMessage Call(string path, string function, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Minnex-App", "workspace");
            request.Headers.Add("Minnex-Function", function);
            return request;
        }

        var index = rig.Client.SendAsync(Call("/v1/embeddings", "workspace.index", new { model = "default", input = new[] { "text" } }));
        JsonNode? waiting = null;
        await Until(async () =>
        {
            waiting = (await Queue(rig)).FirstOrDefault(i => (string?)i!["function"] == "workspace.index");
            return (string?)waiting?["wait"]?["reason"] == "live-session";
        });
        Assert.False(index.IsCompleted);

        var chat = await rig.Client.SendAsync(Call("/v1/chat/completions", "workspace.chat", new { model = "default", messages = new[] { new { role = "user", content = "Hello" } } }));
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        Assert.False(index.IsCompleted);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await index).StatusCode);
    }

    [Fact]
    public async Task A_route_with_two_servers_goes_around_an_open_session()
    {
        await using var rig = await Start();
        await using var other = new FakeBackend();
        await other.Start();
        var first = (string)JsonNode.Parse(await (await rig.Client.GetAsync("/v1/backends")).Content.ReadAsStringAsync())!["items"]![0]!["id"]!;
        var second = (string)JsonNode.Parse(await (await rig.Client.PostAsJsonAsync("/v1/backends", new { url = other.Url, type = "openai" })).Content.ReadAsStringAsync())!["id"]!;
        var routes = await rig.Client.PutAsJsonAsync("/v1/routes", new
        {
            @default = new { kind = "auto" },
            functions = new Dictionary<string, object>
            {
                ["workspace.live-voice"] = new { kind = "url", backend = first, model = "test-realtime", also = new[] { new { backend = second, model = "test-realtime" } } },
                ["workspace.index"] = new { kind = "url", backend = first, model = "test-embed", also = new[] { new { backend = second, model = "test-embed" } } },
            },
        });
        Assert.Equal(HttpStatusCode.OK, routes.StatusCode);

        var opened = await Prepare(rig);
        using var socket = await Open(rig, opened);
        await Text(socket);
        var next = await Prepare(rig);
        Assert.NotEqual((string?)opened["backend"], (string?)next["backend"]);

        var held = (string)opened["backend"]! == first ? rig.Backend : other;
        var free = held == other ? rig.Backend : other;
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/embeddings") { Content = JsonContent.Create(new { model = "default", input = new[] { "text" } }) };
        request.Headers.Add("Minnex-App", "workspace");
        request.Headers.Add("Minnex-Function", "workspace.index");
        Assert.Equal(HttpStatusCode.OK, (await rig.Client.SendAsync(request)).StatusCode);
        lock (free.Calls) Assert.Contains("/v1/embeddings", free.Calls);
        lock (held.Calls) Assert.DoesNotContain("/v1/embeddings", held.Calls);
    }

    [Fact]
    public async Task Ending_a_session_closes_both_sockets()
    {
        await using var rig = await Start();
        var session = await Prepare(rig);
        using var socket = await Open(rig, session);
        await Text(socket);

        var ended = await rig.Client.DeleteAsync($"/v1/sessions/{(string)session["id"]!}");
        Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        var (type, _) = await Receive(socket);
        Assert.Equal(WebSocketMessageType.Close, type);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        await Until(() => Task.FromResult(Volatile.Read(ref rig.Backend.RealtimeEnded) == 1));
        await Until(async () => (await rig.Client.DeleteAsync($"/v1/sessions/{(string)session["id"]!}")).StatusCode == HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_app_that_vanishes_ends_the_backend_socket()
    {
        await using var rig = await Start();
        var socket = await Open(rig, await Prepare(rig));
        await Text(socket);
        socket.Abort();
        socket.Dispose();
        await Until(() => Task.FromResult(Volatile.Read(ref rig.Backend.RealtimeEnded) == 1));
        await Until(async () => (int)(await Status(rig))["sessions"]! == 0);
    }

    [Fact]
    public async Task A_backend_that_vanishes_ends_the_app_socket()
    {
        await using var rig = await Start();
        using var socket = await Open(rig, await Prepare(rig));
        await Text(socket);
        await rig.Backend.Stop();
        var ended = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            while (true)
            {
                if ((await Receive(socket)).Type == WebSocketMessageType.Close) throw new WebSocketException("closed");
            }
        });
        Assert.IsType<WebSocketException>(ended);
        await Until(async () => (int)(await Status(rig))["sessions"]! == 0);
    }

    [Fact]
    public async Task A_session_opens_once()
    {
        await using var rig = await Start();
        var session = await Prepare(rig);
        using var first = await Open(rig, session);
        await Text(first);
        using var second = new ClientWebSocket();
        second.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => second.ConnectAsync(new Uri($"ws://localhost{(string)session["url"]!}"), new HttpMessageInvoker(rig.Node.Handler()), CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotFound, second.HttpStatusCode);
    }

    [Fact]
    public async Task A_session_that_stays_closed_runs_out()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        await using var rig = await Start(time: time);
        var session = await Prepare(rig);
        time.Advance(TimeSpan.FromSeconds(61));
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://localhost{(string)session["url"]!}"), new HttpMessageInvoker(rig.Node.Handler()), CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotFound, socket.HttpStatusCode);
    }

    [Fact]
    public async Task A_backend_that_refuses_the_socket_is_a_status()
    {
        await using var rig = await Start();
        rig.Backend.RealtimeRefused = true;
        var session = await Prepare(rig);
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://localhost{(string)session["url"]!}"), new HttpMessageInvoker(rig.Node.Handler()), CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, socket.HttpStatusCode);
        Assert.Equal(0, (int)(await Status(rig))["sessions"]!);
    }

    [Fact]
    public async Task Without_speech_in_Node_a_session_is_refused_with_the_way_to_a_relay()
    {
        await using var rig = await Start(route: false);
        var response = await rig.Client.PostAsJsonAsync("/v1/sessions/prepare", new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("URL route", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("""{"function":"workspace.live-voice","modalities":["audio"]}""")]
    [InlineData("""{"app":"workspace","modalities":["audio"]}""")]
    [InlineData("""{"app":"workspace","function":"workspace.live-voice"}""")]
    [InlineData("""{"app":"workspace","function":"workspace.live-voice","modalities":["video"]}""")]
    [InlineData("not json")]
    public async Task A_wrong_request_is_refused(string body)
    {
        await using var rig = await Start();
        var response = await rig.Client.PostAsync("/v1/sessions/prepare", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_realtime_address_is_a_websocket()
    {
        await using var rig = await Start();
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.GetAsync("/v1/realtime?session=ss_x")).StatusCode);
    }

    [Fact]
    public async Task The_capability_says_when_a_backend_can_serve_it()
    {
        await using var rig = await Start();
        var capabilities = (JsonArray)JsonNode.Parse(await rig.Client.GetStringAsync("/v1/capabilities"))!["items"]!;
        var realtime = capabilities.Single(c => (string?)c!["name"] == "realtime")!;
        Assert.Equal("session", (string?)realtime["call"]);
        Assert.Equal("needs-backend", (string?)realtime["state"]);
    }
}
