using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

/// <summary>A native engine for tests: two text models, batches that the test releases, and a record of each batch.</summary>
sealed class FakeEngine : INativeEngine
{
    public readonly List<(string Model, int Calls, int Items, string Lane)> Batches = [];
    public readonly SemaphoreSlim Gate = new(0);
    public bool Gated { get; set; }
    public long ModelBytes { get; set; } = 1_000;

    public bool Serves(string capability) => capability == "embed.text";

    public NativeModel? Model(string modelId, string capability) =>
        modelId is "fake-a" or "fake-b" ? new NativeModel(modelId, "1", new string(modelId == "fake-a" ? 'a' : 'b', 64), ModelBytes, capability) : null;

    public string? DefaultModel(string capability) => "fake-a";

    public string PackState(string modelId) => "installed";

    public string DeviceFor(string modelId) => "gpu:0";

    public int Items(string capability, JsonObject? input) => input?["texts"]?.AsArray().Count ?? throw NodeFailure.Invalid("texts");

    public async Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct)
    {
        lock (Batches) Batches.Add((modelId, inputs.Count, inputs.Sum(i => i["texts"]!.AsArray().Count), lane));
        if (Gated) await Gate.WaitAsync(ct);
        return inputs.Select(i => (JsonNode?)new JsonObject
        {
            ["vectors"] = new JsonArray(i["texts"]!.AsArray().Select(_ => (JsonNode)new JsonArray(1.0, 0.0)).ToArray()),
            ["dims"] = 2,
        }).ToArray();
    }
}

/// <summary>A small OpenAI-compatible server on loopback for the broker tests; it can stop and start on the same port.</summary>
sealed class FakeBackend : IAsyncDisposable
{
    WebApplication? _app;
    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/v1";
    public readonly List<string> Authorizations = [];
    public readonly List<string> Calls = [];
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    /// <summary>How long GET /v1/models takes.</summary>
    public TimeSpan ModelsDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Optional gate awaited by GET /v1/models so tests can hold the first probe deterministically.</summary>
    public Task? ModelsGate { get; set; }
    /// <summary>The chat models it lists, in its own order.</summary>
    public string[] ChatModels { get; set; } = ["test-chat"];
    /// <summary>The model of each chat call.</summary>
    public readonly List<string> ChatCalls = [];
    /// <summary>The answer of a chat call, and the body of the last one.</summary>
    public string ChatContent { get; set; } = "Hello there";
    /// <summary>The next chat calls that answer 502, as a server with no free GPU does.</summary>
    public int ChatBusy;
    /// <summary>What GET /props says of the slots, as llama.cpp does; null gives 404.</summary>
    public int? Slots { get; set; }
    /// <summary>The calls it takes at once; a further call gets 429.</summary>
    public int? Readers { get; set; }
    /// <summary>The finish_reason of the next chat calls.</summary>
    public Queue<string> ChatFinishes { get; set; } = new();
    /// <summary>A body field that this server refuses with 400.</summary>
    public string? RefusedField { get; set; }
    public string? RefusedMessage { get; set; }
    /// <summary>A chat call for a model that it does not list gets 400, as a server that loads each model by its name answers.</summary>
    public bool RefusesUnlisted { get; set; }
    public JsonNode? LastChat { get; private set; }
    public int Concurrent;
    public int MaxConcurrent;
    /// <summary>The query of the last realtime socket, and the frames that it got.</summary>
    public string? RealtimeQuery { get; private set; }
    public readonly List<string> RealtimeEvents = [];
    /// <summary>The realtime sockets that have ended.</summary>
    public int RealtimeEnded;
    public bool RealtimeRefused { get; set; }

    public async Task Start(int port = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            lock (Calls)
            {
                Authorizations.Add(context.Request.Headers.Authorization.ToString());
                Calls.Add(context.Request.Path);
            }
            var chat = context.Request.Path == "/v1/chat/completions";
            // A probe is no call of the work.
            var counted = chat || Readers is null && context.Request.Path != "/v1/models" && context.Request.Path != "/props";
            var now = counted ? Interlocked.Increment(ref Concurrent) : Concurrent;
            if (chat && Readers is { } readers && now > readers)
            {
                Interlocked.Decrement(ref Concurrent);
                context.Response.StatusCode = 429;
                return;
            }
            lock (Calls) MaxConcurrent = Math.Max(MaxConcurrent, now);
            try
            {
                if (Delay > TimeSpan.Zero && context.Request.Path != "/v1/models") await Task.Delay(Delay);
                await next();
            }
            finally
            {
                if (counted) Interlocked.Decrement(ref Concurrent);
            }
        });
        app.UseWebSockets();
        // An echo of each frame after session.created, as far as the relay can tell a realtime server.
        app.MapGet("/v1/realtime", async (HttpContext context) =>
        {
            RealtimeQuery = context.Request.QueryString.Value;
            if (RealtimeRefused)
            {
                context.Response.StatusCode = 503;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            try
            {
                await socket.SendAsync("""{"type":"session.created"}"""u8.ToArray(), WebSocketMessageType.Text, true, default);
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer, default);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
                        return;
                    }
                    lock (RealtimeEvents) RealtimeEvents.Add(Encoding.UTF8.GetString(buffer, 0, part.Count));
                    await socket.SendAsync(buffer.AsMemory(0, part.Count), part.MessageType, part.EndOfMessage, default);
                }
            }
            catch (WebSocketException)
            {
            }
            finally
            {
                Interlocked.Increment(ref RealtimeEnded);
            }
        });
        // Like llmsnap, vLLM and the llama.cpp server, it puts the time of the request in created.
        app.MapGet("/v1/models", async () =>
        {
            if (ModelsGate is { } gate) await gate;
            if (ModelsDelay > TimeSpan.Zero) await Task.Delay(ModelsDelay);
            var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var data = new List<object> { new { id = "test-embed", @object = "model", created } };
            data.AddRange(ChatModels.Select(id => (object)new { id, @object = "model", created }));
            data.Add(new { id = "test-tts", @object = "model", created });
            return Results.Json(new { @object = "list", data });
        });
        app.MapGet("/props", () => Slots is { } slots ? Results.Json(new { total_slots = slots }) : Results.NotFound());
        app.MapPost("/v1/embeddings", async (HttpContext context) =>
        {
            var body = await JsonNode.ParseAsync(context.Request.Body);
            var input = body!["input"]!.AsArray();
            return Results.Json(new { @object = "list", model = (string?)body["model"], data = input.Select((_, i) => new { @object = "embedding", index = i, embedding = new[] { 3.0, 4.0 } }) });
        });
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            var body = await JsonNode.ParseAsync(context.Request.Body);
            lock (Calls)
            {
                ChatCalls.Add((string?)body!["model"] ?? "");
                LastChat = body;
            }
            if (RefusesUnlisted && !ChatModels.Contains((string?)body!["model"]))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = new { message = "could not find suitable inference handler" } });
                return;
            }
            if (RefusedField is { } field && body!.AsObject().ContainsKey(field))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = new { message = RefusedMessage ?? $"unknown field {field}" } });
                return;
            }
            if (Interlocked.Decrement(ref ChatBusy) >= 0)
            {
                context.Response.StatusCode = 502;
                return;
            }
            if ((bool?)body!["stream"] == true)
            {
                context.Response.ContentType = "text/event-stream";
                foreach (var word in new[] { "Hello", " there" })
                    await context.Response.WriteAsync($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{word}\"}}}}]}}\n\n");
                await context.Response.WriteAsync("data: [DONE]\n\n");
                return;
            }
            await context.Response.WriteAsJsonAsync(new { id = "c1", choices = new[] { new { message = new { role = "assistant", content = ChatContent }, finish_reason = NextFinish() } }, model = (string?)body["model"] });
        });
        app.MapPost("/v1/audio/speech", () => Results.Bytes("RIFF0000WAVE"u8.ToArray(), "audio/wav"));
        await app.StartAsync();
        _app = app;
        Port = new Uri(app.Urls.First()).Port;
    }

    public async Task Stop()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    string NextFinish()
    {
        lock (Calls) return ChatFinishes.TryDequeue(out var finish) ? finish : "stop";
    }

    public async ValueTask DisposeAsync() => await Stop();
}

public class BrokerTests
{
    static Func<NodePaths, INodeTransport> Transport => paths => OperatingSystem.IsWindows()
        ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
        : new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State));

    static Task<TestNode> Start(FakeEngine engine, JsonObject? scheduler = null, MemoryCredentialStore? keys = null) =>
        TestNode.Start(Transport, native: engine, credentials: keys,
            settings: scheduler is null ? null : s => s with { Scheduler = scheduler });

    static async Task Register(HttpClient client, string app, params (string Name, string Capability, string Lane, string[] Packs)[] functions)
    {
        var response = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app,
            version = "1.0.0",
            functions = functions.Select(f => new { name = f.Name, capabilities = new[] { f.Capability }, lane = f.Lane, runsIn = "node", required = false, packs = f.Packs }),
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    static object Texts(int count, string type = "passage") => new { texts = Enumerable.Range(0, count).Select(i => $"text {i}").ToArray(), type };

    static async Task<JsonObject> Json(HttpResponseMessage response) => (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    static async Task<JsonArray> Queue(HttpClient client, string? app = null) =>
        (JsonArray)(await Json(await client.GetAsync(app is null ? "/v1/queue" : $"/v1/queue?app={app}")))["items"]!;

    static async Task Until(Func<Task<bool>> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Registration_lists_functions_with_their_state_and_route()
    {
        var engine = new FakeEngine();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client, "ledger", ("merchant-embeddings", "embed.text", "background", ["fake-a"]), ("chat", "chat", "interactive", []));

        var functions = (JsonArray)(await Json(await client.GetAsync("/v1/functions")))["items"]!;
        var embeddings = functions.Single(f => (string?)f!["id"] == "ledger.merchant-embeddings")!;
        Assert.Equal("ready", (string?)embeddings["state"]);
        Assert.Equal("auto", (string?)embeddings["route"]!["kind"]);
        Assert.Equal("fake-a", (string?)embeddings["models"]![0]!["id"]);
        var chat = functions.Single(f => (string?)f!["id"] == "ledger.chat")!;
        Assert.Equal("needs-backend", (string?)chat["state"]);
        Assert.Contains("Add a model server", (string?)chat["reason"]);
        Assert.True(File.Exists(Path.Combine(node.Paths.State, "registrations", "ledger.json")));

        var unregistered = await client.PostAsJsonAsync("/v1/run", new { app = "notes", function = "notes.search", input = Texts(1) });
        Assert.Equal(HttpStatusCode.Conflict, unregistered.StatusCode);
        Assert.Equal("not_registered", (string?)(await Json(unregistered))["error"]!["code"]);
    }

    [Fact]
    public async Task A_node_route_is_refused_and_the_routes_stay()
    {
        await using var node = await Start(new FakeEngine());
        using var client = node.Client();
        var refused = await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "node", backend = "bk_1" }, functions = new { } });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("route_unavailable", (string?)(await Json(refused))["error"]!["code"]);
        var unknown = await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["ledger.chat"] = new { kind = "url", backend = "bk_none", model = "m" } } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var routes = await Json(await client.GetAsync("/v1/routes"));
        Assert.Equal("auto", (string?)routes["default"]!["kind"]);
        Assert.Empty(routes["functions"]!.AsObject());
    }

    [Fact]
    public async Task Work_of_one_model_from_two_apps_runs_as_one_batch_after_gathering()
    {
        var engine = new FakeEngine();
        await using var node = await Start(engine, new JsonObject { ["coldStartGatherSeconds"] = 1.5 });
        using var client = node.Client();
        await Register(client, "ledger", ("merchant-embeddings", "embed.text", "background", ["fake-a"]));
        await Register(client, "notes", ("search-embeddings", "embed.text", "background", ["fake-a"]));

        var first = client.PostAsJsonAsync("/v1/run", new { app = "ledger", function = "ledger.merchant-embeddings", input = Texts(3) });
        var second = client.PostAsJsonAsync("/v1/run", new { app = "notes", function = "notes.search-embeddings", input = Texts(2) });
        await Until(async () => (await Queue(client)).Count == 2);
        await Until(async () => (await Queue(client)).All(i => (string?)i!["wait"]?["reason"] == "batching"));
        var waiting = await Queue(client);
        Assert.All(waiting, i => Assert.Contains("Collecting work for one batch of fake-a", (string?)i!["wait"]!["detail"]));

        var results = await Task.WhenAll(first, second);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(engine.Batches);
        Assert.Equal(("fake-a", 2, 5, "background"), engine.Batches[0]);
        var record = (await Json(results[0]))["record"]!;
        Assert.Equal("onnx", (string?)record["engine"]);
        Assert.Equal("gpu:0", (string?)record["device"]);
        Assert.True((long)record["queuedMs"]! >= 1000);
    }

    [Fact]
    public async Task Interactive_work_runs_before_background_work_and_a_small_new_job_before_a_long_one()
    {
        var engine = new FakeEngine { Gated = true };
        await using var node = await Start(engine, new JsonObject { ["coldStartGatherSeconds"] = 0, ["batchMaxItems"] = 4 });
        using var client = node.Client();
        await Register(client, "library", ("embed", "embed.text", "background", ["fake-a"]));
        await Register(client, "notes", ("embed", "embed.text", "background", ["fake-a"]));

        // A long job of library: eight calls of 4 texts. The first batch runs and holds the device.
        var long1 = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < 8; i++)
            long1.Add(client.PostAsJsonAsync("/v1/jobs", new { app = "library", function = "library.embed", batchKey = "whole-library", input = Texts(4) }));
        await Task.WhenAll(long1);
        await Until(() => Task.FromResult(engine.Batches.Count == 1));
        engine.Gate.Release();
        await Until(() => Task.FromResult(engine.Batches.Count == 2));

        // library has had service now; notes adds a small import, and a person waits in notes.
        await client.PostAsJsonAsync("/v1/jobs", new { app = "notes", function = "notes.embed", batchKey = "import-18", input = Texts(2) });
        var interactive = client.PostAsJsonAsync("/v1/run", new { app = "notes", function = "notes.embed", lane = "interactive", input = Texts(1, "query") });
        await Until(() => Task.FromResult(engine.Batches.Count == 3));
        Assert.Equal("interactive", engine.Batches[2].Lane);
        engine.Gate.Release();
        engine.Gate.Release();
        Assert.Equal(HttpStatusCode.OK, (await interactive).StatusCode);
        await Until(() => Task.FromResult(engine.Batches.Count == 4));
        // The next background batch is notes' small import, not the next part of the long job.
        Assert.Equal(2, engine.Batches[3].Items);
        var queue = await Queue(client, "library");
        Assert.All(queue.Where(i => (string?)i!["state"] == "waiting"), i => Assert.Equal("queued", (string?)i!["wait"]!["reason"]));
        for (var i = 0; i < 20; i++) engine.Gate.Release();
        await Until(async () => (await Queue(client)).Count == 0);
    }

    [Fact]
    public async Task A_loaded_model_keeps_the_device_while_it_has_work()
    {
        var engine = new FakeEngine { Gated = true, ModelBytes = 600 };
        await using var node = await Start(engine, new JsonObject { ["coldStartGatherSeconds"] = 0, ["batchMaxItems"] = 2, ["gpuModelBytes"] = 1000 });
        using var client = node.Client();
        await Register(client, "alpha", ("embed", "embed.text", "background", ["fake-a"]));
        await Register(client, "beta", ("embed", "embed.text", "background", ["fake-b"]));

        await client.PostAsJsonAsync("/v1/jobs", new { app = "alpha", function = "alpha.embed", input = Texts(2) });
        await Until(() => Task.FromResult(engine.Batches.Count == 1));
        await client.PostAsJsonAsync("/v1/jobs", new { app = "alpha", function = "alpha.embed", input = Texts(2) });
        await client.PostAsJsonAsync("/v1/jobs", new { app = "beta", function = "beta.embed", input = Texts(2) });
        engine.Gate.Release();
        await Until(() => Task.FromResult(engine.Batches.Count == 2));
        // beta has had no service, but fake-a is loaded and has work, and both do not fit: fake-a goes on.
        Assert.Equal("fake-a", engine.Batches[1].Model);
        var beta = (await Queue(client, "beta")).Single()!;
        Assert.Equal("model-swap", (string?)beta["wait"]!["reason"]);
        Assert.Contains("work on fake-a", (string?)beta["wait"]!["detail"]);
        engine.Gate.Release();
        await Until(() => Task.FromResult(engine.Batches.Count == 3));
        Assert.Equal("fake-b", engine.Batches[2].Model);
        engine.Gate.Release();
        var status = await Json(await client.GetAsync("/v1/status"));
        await Until(async () => (await Queue(client)).Count == 0);
        status = await Json(await client.GetAsync("/v1/status"));
        var device = status["scheduler"]!["resources"]!.AsArray().Single(r => (string?)r!["id"] == "device:gpu:0")!;
        Assert.Equal(1, (int)device["swaps"]!);
    }

    [Fact]
    public async Task A_url_route_uses_the_backend_with_its_key_and_limit_and_waits_while_it_is_down()
    {
        await using var backend = new FakeBackend { Delay = TimeSpan.FromMilliseconds(300) };
        await backend.Start();
        var keys = new MemoryCredentialStore();
        await using var node = await Start(new FakeEngine(), keys: keys);
        using var client = node.Client();
        await Register(client, "ledger", ("merchant-embeddings", "embed.text", "background", ["fake-a"]));

        var added = await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url, type = "openai", label = "Test server", apiKey = "test-key-123", concurrency = 3 });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var view = await Json(added);
        var id = (string)view["id"]!;
        Assert.True((bool)view["local"]!);
        Assert.True((bool)view["hasKey"]!);
        Assert.Equal("available", (string?)view["state"]);
        Assert.DoesNotContain("test-key-123", view.ToJsonString());
        Assert.DoesNotContain("test-key-123", File.ReadAllText(Path.Combine(node.Paths.Data, "settings.json")));
        Assert.Contains(view["models"]!.AsArray(), m => (string?)m!["id"] == "test-embed" && m["capabilities"]![0]!.ToString() == "embed.text");

        var put = await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["ledger.merchant-embeddings"] = new { kind = "url", backend = id, model = "test-embed" } } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        // Six background calls on a backend with a limit of 3, and no person has used it: background takes all 3 slots.
        var calls = Enumerable.Range(0, 6).Select(_ => client.PostAsJsonAsync("/v1/run", new { app = "ledger", function = "ledger.merchant-embeddings", input = Texts(2) })).ToArray();
        await Until(async () => (await Queue(client)).Any(i => (string?)i!["wait"]?["reason"] == "backend-limit"));
        var results = await Task.WhenAll(calls);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(3, backend.MaxConcurrent);
        Assert.Contains("Bearer test-key-123", backend.Authorizations);
        var result = await Json(results[0]);
        Assert.Equal(0.6, (double)result["result"]!["vectors"]![0]![0]!, 3);
        Assert.Equal("url", (string?)result["record"]!["route"]);
        Assert.Equal(id, (string?)result["record"]!["backend"]!["id"]);
        Assert.Matches("^[0-9a-f]{64}$", (string?)result["record"]!["models"]![0]!["fingerprint"]);

        // The backend goes down: a background job waits with backend-down and the next try; nothing fails.
        var port = backend.Port;
        await backend.Stop();
        var job = await Json(await client.PostAsJsonAsync("/v1/jobs", new { app = "ledger", function = "ledger.merchant-embeddings", input = Texts(1) }));
        var jobId = (string)job["job"]!["id"]!;
        await Until(async () => (string?)(await Json(await client.GetAsync($"/v1/jobs/{jobId}")))["job"]!["wait"]?["reason"] == "backend-down");
        var waiting = (await Json(await client.GetAsync($"/v1/jobs/{jobId}")))["job"]!;
        Assert.Equal("waiting", (string?)waiting["state"]);
        Assert.NotNull(waiting["wait"]!["retryAt"]);
        Assert.Contains("has not answered since", (string?)waiting["wait"]!["detail"]);
        Assert.Equal("unavailable", (string?)(await Json(await client.GetAsync("/v1/backends")))["items"]![0]!["state"]);

        // It comes back: the next probe finds it, and the job runs.
        await backend.Start(port);
        var broker = node.App.Services.GetRequiredService<NodeBroker>();
        Assert.True(await broker.Backends.Probe(id));
        await Until(async () => (string?)(await Json(await client.GetAsync($"/v1/jobs/{jobId}")))["job"]!["state"] == "succeeded");

        // Remove: refused while a route uses it; then removed with its key.
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/v1/backends/{id}")).StatusCode);
        await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new { } });
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/v1/backends/{id}")).StatusCode);
        Assert.Null(keys.Get(CredentialStores.KeyName(node.Paths.Data, id)));
    }

    [Fact]
    public async Task The_openai_endpoints_stream_with_the_record_and_fail_at_once_for_a_person_when_the_backend_is_down()
    {
        await using var backend = new FakeBackend();
        await backend.Start();
        await using var node = await Start(new FakeEngine());
        using var client = node.Client();
        await Register(client, "notes", ("chat", "chat", "interactive", []), ("speak", "tts", "interactive", []), ("embed", "embed.text", "interactive", ["fake-a"]));
        var id = (string)(await Json(await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url, type = "openai" })))["id"]!;
        await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["notes.speak"] = new { kind = "url", backend = id, model = "test-tts" } } });

        HttpRequestMessage Request(string path, string function, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Minnex-App", "notes");
            request.Headers.Add("Minnex-Function", function);
            return request;
        }

        // Chat under auto goes to the backend that serves chat; a stream ends with the record in its last chunk.
        var stream = await client.SendAsync(Request("/v1/chat/completions", "notes.chat", new { model = "default", stream = true, messages = new[] { new { role = "user", content = "Hi" } } }));
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        var events = (await stream.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("data: [DONE]", events[^1]);
        var last = JsonNode.Parse(events[^2]["data: ".Length..])!;
        Assert.Equal("auto", (string?)last["minnex"]!["route"]);
        Assert.Equal("test-chat", (string?)last["minnex"]!["models"]![0]!["id"]);
        Assert.Null(JsonNode.Parse(events[0]["data: ".Length..])!["minnex"]);

        var plain = await client.SendAsync(Request("/v1/chat/completions", "notes.chat", new { model = "default", messages = new[] { new { role = "user", content = "Hi" } } }));
        Assert.Equal("Hello there", (string?)(await Json(plain))["choices"]![0]!["message"]!["content"]);

        var speech = await client.SendAsync(Request("/v1/audio/speech", "notes.speak", new { model = "default", input = "Hello", voice = "alloy" }));
        Assert.Equal("audio/wav", speech.Content.Headers.ContentType!.MediaType);
        var record = speech.Headers.GetValues("Minnex-Result").Single();
        var padded = record.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        Assert.Equal("url", (string?)JsonNode.Parse(Convert.FromBase64String(padded))!["route"]);

        // Native embeddings through the OpenAI endpoint, with the record in the minnex field.
        var embeddings = await Json(await client.SendAsync(Request("/v1/embeddings", "notes.embed", new { model = "default", input = new[] { "a", "b" } })));
        Assert.Equal(2, embeddings["data"]!.AsArray().Count);
        Assert.Equal("onnx", (string?)embeddings["minnex"]!["engine"]);

        var mismatch = await client.SendAsync(Request("/v1/audio/speech", "notes.speak", new { model = "other-model", input = "Hello" }));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

        // The backend goes down: a person who waits gets a clear error at once.
        await backend.Stop();
        var broker = node.App.Services.GetRequiredService<NodeBroker>();
        Assert.False(await broker.Backends.Probe(id));
        var down = await client.SendAsync(Request("/v1/audio/speech", "notes.speak", new { model = "default", input = "Hello" }));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        var error = (await Json(down))["error"]!;
        Assert.Equal("backend_unavailable", (string?)error["code"]);
        Assert.Contains("tries again at", (string?)error["message"]);
    }

    static HttpRequestMessage ChatRequest(string app, string function, string model, bool stream = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new { model, stream, messages = new[] { new { role = "user", content = "Hi" } } }),
        };
        request.Headers.Add("Minnex-App", app);
        request.Headers.Add("Minnex-Function", function);
        return request;
    }

    [Fact]
    public async Task A_fingerprint_stays_the_same_when_the_server_sets_created_anew()
    {
        await using var backend = new FakeBackend();
        await backend.Start();
        await using var node = await Start(new FakeEngine());
        using var client = node.Client();
        await Register(client, "notes", ("chat", "chat", "interactive", []));
        var id = (string)(await Json(await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url })))["id"]!;
        var broker = node.App.Services.GetRequiredService<NodeBroker>();
        broker.Backends.TryGet(id, out var before);
        await Task.Delay(20);
        Assert.True(await broker.Backends.Probe(id));
        broker.Backends.TryGet(id, out var after);
        Assert.Matches("^[0-9a-f]{64}$", before.Fingerprint("test-chat"));
        Assert.Equal(before.Fingerprint("test-chat"), after.Fingerprint("test-chat"));

        // The function shows the same fingerprint, so a call pinned to it still runs after the next probe.
        var functions = (JsonArray)(await Json(await client.GetAsync("/v1/functions")))["items"]!;
        var pin = functions.Single(f => (string?)f!["id"] == "notes.chat")!["models"]![0]!;
        Assert.Equal(after.Fingerprint("test-chat"), (string?)pin["fingerprint"]);
        Assert.Equal(
            BackendRegistry.Canonical((JsonObject)JsonNode.Parse("""{"id":"m","created":1,"meta":{"b":1,"a":[{"y":1,"x":2}]}}""")!),
            BackendRegistry.Canonical((JsonObject)JsonNode.Parse("""{"meta":{"a":[{"x":2,"y":1}],"b":1},"created":2,"id":"m"}""")!));
    }

    [Fact]
    public async Task Under_auto_chat_goes_only_to_a_local_backend_and_to_a_fixed_or_pinned_model()
    {
        await using var near = new FakeBackend { ChatModels = ["zeta-chat", "alpha-chat"] };
        await near.Start();
        await using var far = new FakeBackend();
        await far.Start();
        await using var node = await Start(new FakeEngine());
        using var client = node.Client();
        var broker = node.App.Services.GetRequiredService<NodeBroker>();
        broker.Backends.LocalCheck = (url, _) => Task.FromResult(url != far.Url);
        await Register(client, "notes", ("chat", "chat", "interactive", []), ("cloud-chat", "chat", "interactive", []));
        var nearId = (string)(await Json(await client.PostAsJsonAsync("/v1/backends", new { url = near.Url })))["id"]!;
        var farView = await Json(await client.PostAsJsonAsync("/v1/backends", new { url = far.Url }));
        var farId = (string)farView["id"]!;
        Assert.False((bool)farView["local"]!);
        Assert.Contains("leaves your network", (string?)farView["warning"]);

        // The default model is the first chat model by id, not the first in the server's list; a listed model pins it.
        var plain = await client.SendAsync(ChatRequest("notes", "notes.chat", "default"));
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Equal("alpha-chat", (string?)(await Json(plain))["minnex"]!["models"]![0]!["id"]);
        var pinned = await client.SendAsync(ChatRequest("notes", "notes.chat", "zeta-chat"));
        Assert.Equal(HttpStatusCode.OK, pinned.StatusCode);
        Assert.Equal(["alpha-chat", "zeta-chat"], near.ChatCalls);
        var unknown = await client.SendAsync(ChatRequest("notes", "notes.chat", "no-such-model"));
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);

        // The local backend is down: a person gets a clear error; nothing goes to the backend outside the network.
        await near.Stop();
        Assert.False(await broker.Backends.Probe(nearId));
        var down = await client.SendAsync(ChatRequest("notes", "notes.chat", "default"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Equal("backend_unavailable", (string?)(await Json(down))["error"]!["code"]);
        Assert.Empty(far.ChatCalls);

        // With only the far backend left, auto refuses and says how to send calls there; a url route does.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/v1/backends/{nearId}")).StatusCode);
        var refused = await client.SendAsync(ChatRequest("notes", "notes.chat", "default"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var error = (await Json(refused))["error"]!;
        Assert.Equal("function_unavailable", (string?)error["code"]);
        Assert.Contains("URL route", (string?)error["hint"]);
        Assert.Empty(far.ChatCalls);
        await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["notes.cloud-chat"] = new { kind = "url", backend = farId, model = "test-chat" } } });
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ChatRequest("notes", "notes.cloud-chat", "default"))).StatusCode);
        Assert.Equal(["test-chat"], far.ChatCalls);
    }

    [Fact]
    public async Task A_chat_sent_as_node_starts_waits_for_the_first_probe_instead_of_failing()
    {
        await using var backend = new FakeBackend();
        await backend.Start();
        string settings;
        await using (var first = await Start(new FakeEngine()))
        {
            using var client = first.Client();
            await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url });
            settings = File.ReadAllText(Path.Combine(first.Paths.Data, "settings.json"));
        }
        // Hold the first model-list probe deterministically until /v1/functions is observed and the chat starts waiting.
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ModelsGate = releaseProbe.Task;
        try
        {
            await using var node = await TestNode.Start(Transport, native: new FakeEngine(),
                before: paths => File.WriteAllText(Path.Combine(paths.Data, "settings.json"), settings));
            using var again = node.Client();
            await Register(again, "notes", ("chat", "chat", "interactive", []));
            var functions = (JsonArray)(await Json(await again.GetAsync("/v1/functions")))["items"]!;
            Assert.Contains("checking whether", (string?)functions.Single()!["reason"]);
            var chatTask = again.SendAsync(ChatRequest("notes", "notes.chat", "default"));
            await Until(async () => (await Queue(again, "notes")).Any(i => (string?)i!["state"] == "waiting"));
            releaseProbe.TrySetResult();
            var chat = await chatTask;
            Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
            Assert.Equal("auto", (string?)(await Json(chat))["minnex"]!["route"]);
        }
        finally
        {
            releaseProbe.TrySetResult();
        }
    }

    [Fact]
    public void Private_and_public_addresses_are_told_apart()
    {
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("127.0.0.1")));
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("192.168.1.20")));
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("10.2.3.4")));
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("172.20.0.1")));
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("100.100.1.1")));
        Assert.True(BackendRegistry.IsPrivate(IPAddress.Parse("fd12::1")));
        Assert.False(BackendRegistry.IsPrivate(IPAddress.Parse("8.8.8.8")));
        Assert.False(BackendRegistry.IsPrivate(IPAddress.Parse("172.32.0.1")));
        Assert.Equal(["embed.text"], Capabilities.Guess("nomic-embed-text"));
        Assert.Equal(["stt"], Capabilities.Guess("whisper-large-v3-turbo"));
        Assert.Equal(["chat", "vision"], Capabilities.Guess("gemma-4-31b-it"));
        Assert.Equal(["chat"], Capabilities.Guess("qwen3-32b"));
        Assert.Empty(Capabilities.Guess("bge-reranker-v2-m3"));
        Assert.Equal(["chat", "vision"], Capabilities.FromModelObject("{\"id\":\"m\",\"meta\":{\"llamaswap\":{\"capabilities\":{\"vision\":true}}}}"));
        Assert.Equal(["chat"], Capabilities.FromModelObject("{\"id\":\"m\",\"meta\":{\"llamaswap\":{\"capabilities\":{\"vision\":false}}}}"));
        Assert.Null(Capabilities.FromModelObject("{\"id\":\"m\"}"));
    }
}
