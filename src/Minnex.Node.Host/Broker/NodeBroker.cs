using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Packs;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// The broker of Minnex Node (W1.18) with its scheduler (W1.18a): app registrations, routes, backends, and the calls
/// that go through the scheduler to Node's own engines or to backends.
/// </summary>
public sealed class NodeBroker : IDisposable
{
    public NodeBroker(
        NodePaths paths,
        NodeSettings settings,
        PackStore packs,
        LeaseBroker leases,
        IdleTracker idle,
        TimeProvider time,
        string version,
        INativeEngine? native = null,
        ICredentialStore? keys = null,
        HttpMessageHandler? backendHandler = null,
        Func<TimeSpan?>? inputIdle = null,
        Func<string, long?>? deviceMemory = null)
    {
        _packs = packs;
        Settings = new SettingsStore(settings, paths.Data);
        Apps = new AppRegistry(paths.State);
        Backends = new BackendRegistry(Settings, keys ?? CredentialStores.ForThisMachine(), time, backendHandler);
        Native = native ?? new OnnxEngine(packs);
        Identity = new NodeIdentity(NodeId(paths.State), version);
        Leases = leases;
        Scheduler = new Scheduler(Settings.Scheduler, time, idle, Native, Backends, leases, Identity, inputIdle, deviceMemory);
        Resolver = new FunctionResolver(Apps, Settings, Backends, Native, packs, Scheduler.Load, Scheduler.MeasuredMs, leases.LiveOn);
        Sessions = new LiveSessions(this, time);
    }

    public SettingsStore Settings { get; }
    public AppRegistry Apps { get; }
    public BackendRegistry Backends { get; }
    public INativeEngine Native { get; }
    public NodeIdentity Identity { get; }
    public LeaseBroker Leases { get; }
    public Scheduler Scheduler { get; }
    public FunctionResolver Resolver { get; }
    public LiveSessions Sessions { get; }

    /// <summary>Capabilities that are called as jobs (node-api.md, Capabilities).</summary>
    public static readonly string[] JobCapabilities = ["food.recognize", "image.upscale", "image.denoise", "image.colorize"];

    /// <summary>Capabilities that are called through the OpenAI-compatible endpoints.</summary>
    public static readonly string[] OpenAiCapabilities = ["chat", "vision", "stt", "tts"];

    /// <summary>
    /// Checks a run or job request, finds where it goes, and queues it. The caller waits on the item's completion.
    /// </summary>
    public WorkItem Submit(string type, RunRequest? request, DateTime now)
    {
        if (request is null) throw NodeFailure.Invalid("The body must be a run request.");
        if (request.App is not { } app || !Ids.AppId().IsMatch(app)) throw NodeFailure.Invalid("app must be an app id such as photos.", "app");
        if (request.Function is not { } functionId) throw NodeFailure.Invalid("function is required.", "function");
        if (request.Lane is { } lane && !Ids.Lanes.Contains(lane)) throw NodeFailure.Invalid("lane must be live, interactive, background, or idle.", "lane");
        if (request.BatchKey is { Length: < 1 or > 200 }) throw NodeFailure.Invalid("batchKey must be 1 to 200 characters.", "batchKey");
        if (request.DeadlineMs is < 100) throw NodeFailure.Invalid("deadlineMs must be 100 or more.", "deadlineMs");
        if (request.Model is { } pin && (string.IsNullOrWhiteSpace(pin.Id) || pin.Sha256 is { } s && !Ids.Sha256().IsMatch(s) || pin.Fingerprint is { } f && !Ids.Sha256().IsMatch(f)))
            throw NodeFailure.Invalid("model needs an id, and its sha256 or fingerprint is 64 lowercase hex.", "model");
        var (function, target) = Resolver.Resolve(app, functionId, request.Model);
        var capability = function.Capability;
        if (type == "run" && JobCapabilities.Contains(capability))
            throw new NodeFailure(400, "use_jobs", $"{capability} runs as a job: POST /v1/jobs.");
        if (OpenAiCapabilities.Contains(capability))
            throw NodeFailure.Invalid($"{capability} is called through the OpenAI-compatible endpoints, for example POST /v1/chat/completions.", "function");
        var items = Native.Items(capability, request.Input);
        var useLane = request.Lane ?? function.Lane;
        // A person waits for at most about 100 items; a larger call runs as background work (scheduler note, 3.2).
        if (useLane == "interactive" && items > Settings.Scheduler.InteractiveMaxItems) useLane = "background";
        var call = target is not BackendTarget ? null
            : capability != "food.recognize" ? EmbeddingsCall(request.Input!)
            : Native is IFoodEngine food ? FoodRecognizer.Call(food, request.Input!, useLane, FoodBlend.Default)
            : throw new NodeFailure(503, "function_unavailable", "This Node has no food engine.");
        DateTime? deadline = type == "run" ? now.AddMilliseconds(request.DeadlineMs ?? 60_000) : null;
        return Scheduler.Enqueue(new WorkSpec(type, app, function, capability, useLane, request.BatchKey, request.Model, target, items, request.Input, call, deadline,
            target is BackendTarget ? () => Resolver.UrlTarget(function.Id, request.Model) : null));
    }

    /// <summary>embed.text on a backend: <c>POST {url}/embeddings</c>, the vectors L2-normalized as the contract says.</summary>
    public static Func<BackendCall, CancellationToken, Task<JsonNode?>> EmbeddingsCall(JsonObject input) => async (call, ct) =>
    {
        var texts = input["texts"]!.AsArray().Select(t => (JsonNode?)JsonValue.Create((string)t!)).ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, call.Url("embeddings"))
        {
            Content = JsonContent(new JsonObject { ["model"] = call.Model, ["input"] = new JsonArray(texts) }),
        };
        using var response = await call.Send(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        ThrowForStatus(response, body, call);
        if (JsonNode.Parse(body)?["data"] is not JsonArray data || data.Count != texts.Length)
            throw new NodeFailure(503, "backend_unavailable", $"{call.Backend.Label} gave no embeddings for the texts.");
        var vectors = new JsonArray();
        var dims = 0;
        foreach (var entry in data.OrderBy(d => (int?)d?["index"] ?? 0))
        {
            var values = entry!["embedding"]!.AsArray().Select(v => (double)v!).ToArray();
            var norm = Math.Sqrt(values.Sum(v => v * v));
            dims = values.Length;
            vectors.Add(new JsonArray(values.Select(v => (JsonNode)JsonValue.Create((float)(norm > 0 ? v / norm : v))).ToArray()));
        }
        return new JsonObject { ["vectors"] = vectors, ["dims"] = dims };
    };

    public static StringContent JsonContent(JsonNode body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// <summary>A 4xx of a backend: 404 is a model it does not have ("not set up"); others are the caller's input.</summary>
    public static void ThrowForStatus(HttpResponseMessage response, string body, BackendCall call)
    {
        if (response.IsSuccessStatusCode) return;
        var message = TryMessage(body) ?? body[..Math.Min(body.Length, 300)];
        if ((int)response.StatusCode == 404)
            throw new NodeFailure(503, "function_unavailable", $"{call.Backend.Label} does not serve {call.Model}: {message}",
                "Choose a model that the backend lists in the Node settings.");
        throw new NodeFailure(400, "invalid_input", $"{call.Backend.Label} refused the call ({(int)response.StatusCode}): {message}");
    }

    static string? TryMessage(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["error"] switch
            {
                JsonObject error => (string?)error["message"],
                JsonValue value when value.GetValueKind() == JsonValueKind.String => (string?)value,
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The capabilities of Node now (node-api.md, Capabilities).</summary>
    public IReadOnlyList<CapabilityState> Capabilities()
    {
        var list = new List<CapabilityState>();
        var backends = Backends.Snapshots();
        string State(bool ready, bool needsPack) => ready ? "ready" : needsPack ? "needs-pack" : "unavailable";
        foreach (var name in new[] { "embed.text", "embed.image", "image.tags", "ocr", "faces", "food.recognize" })
        {
            var model = Native.DefaultModel(name) is { } id ? Native.Model(id, name) : null;
            var missing = model is null ? null : (model.With?.Select(m => m.Id) ?? []).Prepend(model.Id).FirstOrDefault(pack => !PackInstalled(pack));
            var installed = model is not null && missing is null;
            list.Add(new CapabilityState(name, JobCapabilities.Contains(name) ? "job" : "run", "onnx", model is null ? null : [new ModelPin(model.Id, Sha256: model.Sha256)],
                State(installed, !installed), installed ? null : $"Install {missing}: minnex-node packs install {missing}"));
        }
        foreach (var name in new[] { "chat", "vision", "stt", "tts" })
        {
            if (Native.DefaultModel(name) is { } own && Native.Model(own, name) is { } speech && (speech.With?.Select(m => m.Id) ?? []).Prepend(speech.Id).All(PackInstalled))
            {
                list.Add(new CapabilityState(name, "openai", "onnx", [new ModelPin(speech.Id, Sha256: speech.Sha256)], "ready"));
                continue;
            }
            var serving = backends.Where(b => b.Serves(name)).ToArray();
            var ready = serving.Any(b => b.Available);
            list.Add(new CapabilityState(name, "openai", "backend",
                serving.SelectMany(b => b.Models.Where(m => m.Capabilities.Contains(name)).Select(m => new ModelPin(m.Id, Fingerprint: b.Fingerprint(m.Id)))).ToArray(),
                ready ? "ready" : serving.Length > 0 ? "unavailable" : "needs-backend",
                ready ? null : serving.Length > 0 ? "No backend that serves it answers now."
                    : Native.DefaultModel(name) is { } missing ? $"Install it: minnex-node packs install {missing}" : "Add a model server that serves it in the Node settings."));
        }
        foreach (var (name, call, step) in new[]
        {
            ("sensitivity.check", "run", "W2.46"), ("image.upscale", "job", "W2.6"),
            ("image.denoise", "job", "W2.6"), ("image.colorize", "job", "W2.6"),
        })
        {
            list.Add(new CapabilityState(name, call, null, null, "unavailable", $"Node runs {name} from step {step}."));
        }
        var realtime = backends.Where(b => b.Serves("realtime")).ToArray();
        var relays = realtime.Any(b => b.Available);
        // Node's own pipeline needs no realtime server: speech here, and any server that chats.
        var pipeline = new[] { "stt", "tts", "chat" }.All(name => list.Any(c => c.Name == name && c.State == "ready")) && list.First(c => c.Name == "stt").Engine == "onnx" && list.First(c => c.Name == "tts").Engine == "onnx";
        list.Add(new CapabilityState("realtime", "session", pipeline ? "onnx" : "backend",
            realtime.SelectMany(b => b.Models.Where(m => m.Capabilities.Contains("realtime")).Select(m => new ModelPin(m.Id, Fingerprint: b.Fingerprint(m.Id)))).ToArray(),
            pipeline || relays ? "ready" : realtime.Length > 0 ? "unavailable" : "needs-backend",
            pipeline || relays ? null : realtime.Length > 0 ? "No backend that serves it answers now."
                : "Install the speech packs and add a model server for chat, or add a realtime server and give the function a URL route to it."));
        list.Add(new CapabilityState("library.analyze", "lease", null, null, "ready", "The app runs it in its own process with a lease."));
        return list;
    }

    readonly PackStore _packs;

    bool PackInstalled(string id)
    {
        try
        {
            return _packs.Get(id).State == "installed";
        }
        catch (PackException)
        {
            return false;
        }
    }

    public bool Routed(string backendId)
    {
        var routes = Settings.Routes;
        return routes.Functions.Values.Append(routes.Default).SelectMany(r => r.Targets).Any(t => t.Backend == backendId);
    }

    public void Dispose()
    {
        Sessions.Dispose();
        Scheduler.Dispose();
        Backends.Dispose();
        (Native as IDisposable)?.Dispose();
    }

    /// <summary>A stable id of this Node for result records, kept in the state folder.</summary>
    static string NodeId(string stateDir)
    {
        var path = Path.Combine(stateDir, "node-id");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 3 } id && id.StartsWith("nd_", StringComparison.Ordinal)) return id;
            var made = $"nd_{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}";
            Directory.CreateDirectory(stateDir);
            File.WriteAllText(path, made);
            return made;
        }
        catch (IOException)
        {
            return "nd_00000000";
        }
    }
}
