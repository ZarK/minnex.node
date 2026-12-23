using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Broker;

public sealed record BackendModel(string Id, IReadOnlyList<string> Capabilities);

/// <summary>A backend as the API shows it (node-api.md, Backends). The key is never returned.</summary>
public sealed record BackendView(
    string Id,
    string Type,
    string Url,
    string Label,
    bool Local,
    string State,
    IReadOnlyList<BackendModel> Models,
    int Concurrency,
    string ConcurrencyFrom,
    bool HasKey,
    DateTime? LastProbeAt,
    string? Warning = null,
    DateTime? DownSince = null,
    DateTime? RetryAt = null);

public sealed record BackendCreate(string? Url, string? Type, string? Label, string? ApiKey, int? Concurrency);

public sealed record DiscoveredBackend(string Url, string Type, IReadOnlyList<BackendModel> Models);

/// <summary>
/// The backends that the user adds: model servers at a URL with an OpenAI-compatible API (llama.cpp, Ollama,
/// LM Studio, vLLM, a llmsnap proxy). Their settings live in settings.json, their keys in the OS credential store.
/// Node probes each one (<c>GET {url}/models</c>) when it is added, at an interval, and after a failed call; a
/// backend that does not answer is <c>unavailable</c> and is tried again after 5 seconds, doubling up to 5 minutes
/// (node-api.md, Route kinds), or at the time of its <c>Retry-After</c>. How many calls a backend takes at once is the
/// user's limit, or else what the server reports, or else what Node learns: it starts at one, adds one while calls
/// succeed at the limit, and halves on 429 and 5xx.
/// </summary>
public sealed class BackendRegistry : IDisposable
{
    /// <summary>The most calls Node tries on a server that reports nothing and that the user set no limit for.</summary>
    public const int MostLearned = 8;
    public static readonly int[] DiscoverPorts = [11434, 1234, 8080, 8000];
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(60);
    /// <summary>How long a model that a backend refused and does not list takes no calls there, before one call tries it again.</summary>
    public static readonly TimeSpan RefusedFor = TimeSpan.FromMinutes(5);

    readonly object _gate = new();
    readonly SettingsStore _settings;
    readonly ICredentialStore _keys;
    readonly TimeProvider _time;
    readonly HttpClient _probeClient;
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    readonly ITimer _prober;
    int _probing;

    public BackendRegistry(SettingsStore settings, ICredentialStore keys, TimeProvider time, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _keys = keys;
        _time = time;
        Handler = handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            UseProxy = false,
        };
        _probeClient = new HttpClient(Handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
        foreach (var node in settings.Backends())
        {
            if (node is JsonObject obj && Entry.FromJson(obj) is { } entry) _entries[entry.Id] = entry;
        }
        // The first tick comes at once: a backend kept in settings.json is checked as Node starts, before calls need it.
        _prober = time.CreateTimer(_ => _ = ProbeDue(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    /// <summary>Tells whether a backend URL is on this computer or its private network; <see cref="IsLocal"/> unless a test gives another.</summary>
    public Func<string, CancellationToken, Task<bool>> LocalCheck { get; set; } = IsLocal;

    /// <summary>The handler that every call to a backend goes through (one connection pool).</summary>
    public HttpMessageHandler Handler { get; }

    /// <summary>Raised outside the lock when a backend changes state, is added, changed, or removed.</summary>
    public event Action<string>? Changed;

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public IReadOnlyList<BackendView> List()
    {
        lock (_gate) return _entries.Values.OrderBy(entry => entry.CreatedOrder).Select(View).ToArray();
    }

    public BackendView Get(string id)
    {
        lock (_gate) return View(Find(id));
    }

    public bool TryGet(string id, out BackendSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry))
            {
                snapshot = Snapshot(entry);
                return true;
            }
        }
        snapshot = default!;
        return false;
    }

    public IReadOnlyList<BackendSnapshot> Snapshots()
    {
        lock (_gate) return _entries.Values.OrderBy(entry => entry.CreatedOrder).Select(Snapshot).ToArray();
    }

    public async Task<BackendView> Add(BackendCreate? create, CancellationToken ct)
    {
        if (create is null) throw NodeFailure.Invalid("The body must be a backend.");
        var type = create.Type ?? "openai";
        if (type == "node")
            throw new NodeFailure(409, "route_unavailable", "Sending work to another Minnex Node requires a paired peer.");
        if (type != "openai") throw NodeFailure.Invalid("type must be openai.", "type");
        var url = NormalizeUrl(create.Url);
        if (create.Concurrency is < 1) throw NodeFailure.Invalid("concurrency must be 1 or more.", "concurrency");
        var local = await LocalCheck(url, ct);
        Entry entry;
        lock (_gate)
        {
            if (_entries.Values.Any(other => other.Url == url))
                throw new NodeFailure(409, "backend_exists", $"A backend with the URL {url} is already added.");
            entry = new Entry(Ids.New("bk"), type, url, string.IsNullOrWhiteSpace(create.Label) ? new Uri(url).Authority : create.Label.Trim(),
                create.Concurrency, [], hasKey: false, local, _entries.Count == 0 ? 0 : _entries.Values.Max(e => e.CreatedOrder) + 1);
        }
        if (!string.IsNullOrEmpty(create.ApiKey))
        {
            _keys.Set(KeyName(entry.Id), create.ApiKey);
            entry.HasKey = true;
        }
        lock (_gate)
        {
            _entries[entry.Id] = entry;
            Save();
        }
        await Probe(entry.Id, ct);
        Raise(entry.Id);
        lock (_gate)
        {
            var view = View(entry);
            return local ? view : view with
            {
                Warning = $"{url} is not on this computer or its private network. Every call that goes to it leaves your network, with the texts, images and audio in it.",
            };
        }
    }

    public BackendView Patch(string id, JsonObject? patch)
    {
        if (patch is null) throw NodeFailure.Invalid("The body must be a backend change.");
        foreach (var (key, _) in patch)
        {
            if (key is not ("label" or "apiKey" or "concurrency" or "models"))
                throw NodeFailure.Invalid($"{key} cannot be changed; change label, apiKey, concurrency, or models.");
        }
        Entry entry;
        lock (_gate) entry = Find(id);
        if (patch.ContainsKey("apiKey"))
        {
            var key = patch["apiKey"];
            if (key is null)
            {
                _keys.Delete(KeyName(id));
                lock (_gate) entry.HasKey = false;
            }
            else if (key.GetValueKind() == JsonValueKind.String && (string?)key is { Length: > 0 } secret)
            {
                _keys.Set(KeyName(id), secret);
                lock (_gate) entry.HasKey = true;
            }
            else throw NodeFailure.Invalid("apiKey must be a string, or null to remove the key.", "apiKey");
        }
        lock (_gate)
        {
            if (patch["label"] is { } label)
            {
                if (label.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace((string?)label)) throw NodeFailure.Invalid("label must be a text.", "label");
                entry.Label = ((string)label!).Trim();
            }
            if (patch["concurrency"] is { } concurrency)
            {
                if (concurrency.GetValueKind() != JsonValueKind.Number || !concurrency.AsValue().TryGetValue<int>(out var limit) || limit < 1)
                    throw NodeFailure.Invalid("concurrency must be a whole number, 1 or more.", "concurrency");
                entry.SetLimit(limit);
            }
            else if (patch.ContainsKey("concurrency")) entry.SetLimit(null);
            if (patch["models"] is { } models)
            {
                List<BackendModel> set;
                try
                {
                    set = models.Deserialize<List<BackendModel>>(NodeJson.Options) ?? [];
                }
                catch (JsonException e)
                {
                    throw NodeFailure.Invalid($"models must be a list of {{ id, capabilities }}: {e.Message}", "models");
                }
                foreach (var model in set)
                {
                    if (string.IsNullOrWhiteSpace(model.Id) || model.Capabilities is null || model.Capabilities.Any(c => !Capabilities.BackendLabels.Contains(c)))
                        throw NodeFailure.Invalid($"each model needs an id and capabilities from {string.Join(", ", Capabilities.BackendLabels)}.", "models");
                    entry.UserCapabilities[model.Id] = model.Capabilities.Distinct().ToArray();
                }
                entry.ApplyCapabilities();
            }
            Save();
        }
        Raise(id);
        lock (_gate) return View(entry);
    }

    public void Remove(string id, Func<string, bool> routed)
    {
        lock (_gate) Find(id);
        if (routed(id))
            throw new NodeFailure(409, "backend_in_use", $"A route sends calls to backend {id}. Change the route first.");
        lock (_gate)
        {
            _entries.Remove(id);
            Save();
        }
        _keys.Delete(KeyName(id));
        Raise(id);
    }

    /// <summary>Looks on 127.0.0.1 at the usual ports of local model servers. Adds nothing.</summary>
    public async Task<IReadOnlyList<DiscoveredBackend>> Discover(CancellationToken ct, IReadOnlyList<int>? ports = null)
    {
        var found = await Task.WhenAll((ports ?? DiscoverPorts).Select(async port =>
        {
            var url = $"http://127.0.0.1:{port}/v1";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await _probeClient.GetAsync($"{url}/models", timeout.Token);
                if (!response.IsSuccessStatusCode) return null;
                var models = ReadModels(await response.Content.ReadAsStringAsync(timeout.Token));
                return models is null ? null : new DiscoveredBackend(url, "openai", models.Select(m => new BackendModel(m.Id, Capabilities.Guess(m.Id))).ToArray());
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
            {
                return null;
            }
        }));
        return found.OfType<DiscoveredBackend>().ToArray();
    }

    /// <summary>Probes one backend now: <c>GET {url}/models</c>. Returns true when it answered.</summary>
    public async Task<bool> Probe(string id, CancellationToken ct = default)
    {
        string url;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var found)) return false;
            url = found.Url;
        }
        IReadOnlyList<(string Id, string Raw)>? models = null;
        DateTime? retryAt = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}/models");
            Authorize(request, id);
            using var response = await _probeClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                models = ReadModels(await response.Content.ReadAsStringAsync(ct));
            else
                retryAt = RetryAfter(response);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException && !ct.IsCancellationRequested)
        {
        }
        // A name can resolve to another address later (a changed record, another network): check where it points on each answer.
        bool? local = models is null ? null : await LocalCheck(url, ct);
        var slots = models is null ? null : await ReportedSlots(url, id, ct);

        var changed = false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return false;
            var now = Now;
            entry.LastProbeAt = now;
            if (models is not null)
            {
                changed = !entry.Available || entry.Local != local;
                entry.Report(slots);
                entry.Available = true;
                entry.DownSince = null;
                entry.RetryAt = null;
                // A busy server still lists its models: only a good call ends the wait that grows.
                if (!entry.Busy) entry.Backoff = TimeSpan.Zero;
                entry.NextProbeAt = now + ProbeInterval;
                var before = entry.ToJson().ToJsonString();
                entry.Local = local!.Value;
                entry.SetModels(models);
                foreach (var listed in entry.Refused.Keys.Where(entry.RawModels.ContainsKey).ToArray()) entry.Refused.Remove(listed);
                // settings.json changes only when the models, their labels or the local mark changed.
                if (entry.ToJson().ToJsonString() != before) Save();
            }
            else
            {
                changed = entry.Available;
                MarkDownLocked(entry, now, retryAt);
            }
        }
        if (changed || models is not null) Raise(id);
        return models is not null;
    }

    /// <summary>A call failed as an unavailable backend fails: connection refused, timeout, 5xx, 429 (node-api.md, Route kinds).</summary>
    /// <param name="busy">The backend answered with a status, so a list of its models says nothing about its next call.</param>
    public void MarkDown(string id, DateTime? retryAt = null, bool busy = false)
    {
        bool changed;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            entry.Busy = busy;
            // One bad moment halves once, however many calls were out.
            if (busy && entry.Available) entry.Overloaded();
            changed = entry.Available;
            if (!changed && entry.RetryAt is not null) return;
            MarkDownLocked(entry, Now, retryAt);
        }
        if (changed) Raise(id);
    }

    /// <summary>The backend answered a call for the model with a 2xx: it serves the model, also under an id that it does not list.</summary>
    public void MarkServed(string id, string modelId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry)) entry.Served.Add(modelId);
        }
    }

    /// <summary>
    /// The backend refused a call for the model, and the list that it gave after that does not hold the model. Returns
    /// false, and marks nothing, when the list holds the model, the backend gave no list, or it answered a call for the
    /// model before.
    /// </summary>
    public bool MarkRefused(string id, string modelId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry) || !entry.Available || !entry.ListRead || entry.RawModels.ContainsKey(modelId) || entry.Served.Contains(modelId)) return false;
            entry.Refused[modelId] = Now + RefusedFor;
        }
        Raise(id);
        return true;
    }

    /// <summary>A call succeeded with <paramref name="running"/> calls at the backend: it is no longer busy, and it may take more.</summary>
    public void Answered(string id, int running)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            entry.Succeeded(running);
            if (!entry.Busy) return;
            entry.Busy = false;
            entry.Backoff = TimeSpan.Zero;
        }
    }

    /// <summary>The slots of a server that reports them: llama.cpp gives <c>total_slots</c> at <c>/props</c>, beside <c>/v1</c>.</summary>
    async Task<int?> ReportedSlots(string url, string id, CancellationToken ct)
    {
        var root = url.EndsWith("/v1", StringComparison.Ordinal) ? url[..^3] : url;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{root}/props");
            Authorize(request, id);
            using var response = await _probeClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["total_slots"] is JsonValue slots && slots.TryGetValue<int>(out var count) && count >= 1 ? count : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Authorize(HttpRequestMessage request, string id)
    {
        if (Key(id) is { } key) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>The API key of a backend, or null.</summary>
    public string? Key(string id)
    {
        bool hasKey;
        lock (_gate) hasKey = _entries.TryGetValue(id, out var entry) && entry.HasKey;
        return hasKey && _keys.Get(KeyName(id)) is { Length: > 0 } key ? key : null;
    }

    public static DateTime? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } retry) return null;
        if (retry.Date is { } date) return date.UtcDateTime;
        if (retry.Delta is { } delta) return DateTime.UtcNow + delta;
        return null;
    }

    /// <summary>
    /// The fingerprint of a model on a backend: SHA-256 of the URL, the model id, and the model object as Node read it,
    /// without the fields that change on each answer and with sorted keys (<see cref="Canonical"/>).
    /// </summary>
    public static string Fingerprint(string url, string modelId, string modelObject) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{url}\n{modelId}\n{modelObject}")));

    public void Dispose()
    {
        _prober.Dispose();
        _probeClient.Dispose();
    }

    string KeyName(string id) => CredentialStores.KeyName(_settings.DataDir, id);

    DateTime Now => _time.GetUtcNow().UtcDateTime;

    void MarkDownLocked(Entry entry, DateTime now, DateTime? retryAt)
    {
        entry.Available = false;
        entry.DownSince ??= now;
        entry.Backoff = entry.Backoff == TimeSpan.Zero ? FirstRetry : TimeSpan.FromTicks(Math.Min(entry.Backoff.Ticks * 2, LongestRetry.Ticks));
        entry.RetryAt = retryAt is { } at && at > now ? at : now + entry.Backoff;
        entry.NextProbeAt = entry.RetryAt.Value;
    }

    async Task ProbeDue()
    {
        if (Interlocked.Exchange(ref _probing, 1) == 1) return;
        try
        {
            string[] due;
            lock (_gate)
            {
                var now = Now;
                due = _entries.Values.Where(entry => entry.NextProbeAt <= now).Select(entry => entry.Id).ToArray();
            }
            foreach (var id in due) await Probe(id);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Volatile.Write(ref _probing, 0);
        }
    }

    void Raise(string id) => Changed?.Invoke(id);

    Entry Find(string id) => _entries.GetValueOrDefault(id) ?? throw new NodeFailure(404, "not_found", $"No backend {id}.");

    void Save() => _settings.SaveBackends(_entries.Values.OrderBy(entry => entry.CreatedOrder).Select(entry => entry.ToJson()));

    static BackendView View(Entry entry) => new(
        entry.Id, entry.Type, entry.Url, entry.Label, entry.Local, entry.Available ? "available" : "unavailable",
        entry.Models, entry.Concurrency, entry.ConcurrencyFrom, entry.HasKey, entry.LastProbeAt, DownSince: entry.DownSince, RetryAt: entry.Available ? null : entry.RetryAt);

    BackendSnapshot Snapshot(Entry entry)
    {
        var now = Now;
        return new(
            entry.Id, entry.Type, entry.Url, entry.Label, entry.Available, entry.Concurrency, entry.Models,
            new Dictionary<string, string>(entry.RawModels, StringComparer.Ordinal), entry.DownSince, entry.RetryAt, entry.Local, entry.LastProbeAt is not null, entry.Busy,
            entry.Refused.Where(refused => refused.Value > now).Select(refused => refused.Key).ToHashSet(StringComparer.Ordinal));
    }

    static string NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw NodeFailure.Invalid("url must be an http or https URL, for example http://127.0.0.1:8000/v1.", "url");
        if (!string.IsNullOrEmpty(uri.UserInfo)) throw NodeFailure.Invalid("url must not carry a user name or password; give the key as apiKey.", "url");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) throw NodeFailure.Invalid("url must have no query or fragment.", "url");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>True for a loopback or private address (RFC 1918, link-local, CGNAT, unique local IPv6), or a name that resolves only to such.</summary>
    public static async Task<bool> IsLocal(string url, CancellationToken ct)
    {
        var host = new Uri(url).Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var address)) return IsPrivate(address);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token);
            return addresses.Length > 0 && addresses.All(IsPrivate);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 169 && b[1] == 254
                || b[0] == 100 && b[1] is >= 64 and <= 127;
        }
        return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
    }

    /// <summary>The models of an OpenAI <c>GET /models</c> answer, each with its object as JSON text; null when it is not one.</summary>
    static IReadOnlyList<(string Id, string Raw)>? ReadModels(string body)
    {
        if (JsonNode.Parse(body) is not JsonObject root || root["data"] is not JsonArray data) return null;
        var models = new List<(string, string)>();
        foreach (var item in data)
        {
            if (item is JsonObject model && model["id"]?.GetValueKind() == JsonValueKind.String)
                models.Add(((string)model["id"]!, Canonical(model)));
        }
        return models;
    }

    /// <summary>
    /// Fields of a model object that a server sets anew on each answer: llmsnap, llama-swap, vLLM and the llama.cpp
    /// server put the time of the request in <c>created</c>. They say nothing about the model, so the fingerprint leaves them out.
    /// </summary>
    static readonly string[] VolatileFields = ["created"];

    /// <summary>The model object as Node keeps it: without its volatile fields and with its keys sorted, so the same model gives the same text.</summary>
    internal static string Canonical(JsonObject model)
    {
        var copy = model.DeepClone().AsObject();
        foreach (var field in VolatileFields) copy.Remove(field);
        return Sorted(copy)!.ToJsonString();
    }

    static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    sealed class Entry(string id, string type, string url, string label, int? limit, IReadOnlyList<BackendModel> models, bool hasKey, bool local, int createdOrder)
    {
        public string Id { get; } = id;
        public string Type { get; } = type;
        public string Url { get; } = url;
        public string Label { get; set; } = label;
        /// <summary>The calls that Node sends at once now.</summary>
        public int Concurrency => Math.Min(_limit ?? _reported ?? MostLearned, _learned);

        /// <summary>Where the most calls comes from: <c>set</c> by the user, <c>reported</c> by the server, or <c>learned</c> by Node.</summary>
        public string ConcurrencyFrom => _limit is not null ? "set" : _reported is not null ? "reported" : "learned";

        public int? Limit => _limit;

        int? _limit = limit;
        int? _reported;
        int _learned = limit ?? 1;
        int _successes;

        public void SetLimit(int? value)
        {
            _limit = value;
            _learned = value ?? _reported ?? 1;
            _successes = 0;
        }

        public void Report(int? slots)
        {
            if (slots is null || slots == _reported) return;
            _reported = slots;
            if (_limit is null) _learned = slots.Value;
        }

        public void Overloaded()
        {
            _learned = Math.Max(1, _learned / 2);
            _successes = 0;
        }

        /// <summary>One more call at once after as many successes at the limit as the limit.</summary>
        public void Succeeded(int running)
        {
            var most = _limit ?? _reported ?? MostLearned;
            if (running < _learned || _learned >= most) return;
            if (++_successes < _learned) return;
            _successes = 0;
            _learned++;
        }

        public bool HasKey { get; set; } = hasKey;
        public bool Local { get; set; } = local;
        public int CreatedOrder { get; } = createdOrder;
        public IReadOnlyList<BackendModel> Models { get; private set; } = models;
        public Dictionary<string, string> RawModels { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<string>> UserCapabilities { get; } = new(StringComparer.Ordinal);
        public bool Available { get; set; }
        public DateTime? LastProbeAt { get; set; }
        public DateTime? DownSince { get; set; }
        public DateTime? RetryAt { get; set; }
        public TimeSpan Backoff { get; set; }
        public bool Busy { get; set; }
        public DateTime NextProbeAt { get; set; } = DateTime.MinValue;

        /// <summary>True when the backend gave its list of models since Node started.</summary>
        public bool ListRead { get; private set; }

        /// <summary>The models that the backend refused a call for and does not list, each with the time until which it takes no calls.</summary>
        public Dictionary<string, DateTime> Refused { get; } = new(StringComparer.Ordinal);

        /// <summary>The models that the backend answered a call for since Node started.</summary>
        public HashSet<string> Served { get; } = new(StringComparer.Ordinal);

        public void SetModels(IReadOnlyList<(string Id, string Raw)> models)
        {
            ListRead = true;
            RawModels.Clear();
            foreach (var (modelId, raw) in models) RawModels[modelId] = raw;
            ApplyCapabilities();
        }

        public void ApplyCapabilities()
        {
            var ids = RawModels.Count > 0 ? RawModels.Keys.ToList() : Models.Select(m => m.Id).ToList();
            foreach (var userSet in UserCapabilities.Keys.Where(k => !ids.Contains(k))) ids.Add(userSet);
            Models = ids.Select(modelId => new BackendModel(modelId,
                UserCapabilities.GetValueOrDefault(modelId) ?? LabelsOf(modelId))).ToArray();
        }

        /// <summary>The guess from the id; for a chat model, what the model object states about vision wins.</summary>
        IReadOnlyList<string> LabelsOf(string modelId)
        {
            var guess = Capabilities.Guess(modelId);
            return guess.Contains("chat") ? Capabilities.FromModelObject(RawModels.GetValueOrDefault(modelId)) ?? guess : guess;
        }

        public JsonObject ToJson()
        {
            var json = new JsonObject
            {
                ["id"] = Id,
                ["type"] = Type,
                ["url"] = Url,
                ["label"] = Label,
                ["local"] = Local,
                ["hasKey"] = HasKey,
                ["order"] = CreatedOrder,
                ["models"] = new JsonArray(Models.Select(m => (JsonNode)new JsonObject
                {
                    ["id"] = m.Id,
                    ["capabilities"] = new JsonArray(m.Capabilities.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
                }).ToArray()),
            };
            if (Limit is not null) json["limit"] = Limit;
            if (UserCapabilities.Count > 0)
                json["userCapabilities"] = JsonSerializer.SerializeToNode(UserCapabilities);
            return json;
        }

        public static Entry? FromJson(JsonObject json)
        {
            try
            {
                var entry = new Entry(
                    (string)json["id"]!, (string?)json["type"] ?? "openai", (string)json["url"]!, (string?)json["label"] ?? (string)json["url"]!,
                    // Settings of an earlier Node hold "concurrency", which was 4 unless the user changed it.
                    (int?)json["limit"] ?? ((int?)json["concurrency"] is { } old and not 4 ? old : null),
                    json["models"]?.Deserialize<List<BackendModel>>(NodeJson.Options) ?? [],
                    (bool?)json["hasKey"] ?? false, (bool?)json["local"] ?? false, (int?)json["order"] ?? 0);
                if (json["userCapabilities"]?.Deserialize<Dictionary<string, string[]>>() is { } user)
                {
                    foreach (var (model, capabilities) in user) entry.UserCapabilities[model] = capabilities;
                }
                return entry;
            }
            catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException)
            {
                return null;
            }
        }
    }
}

/// <summary>A backend as the scheduler and the callers see it at one moment.</summary>
public sealed record BackendSnapshot(
    string Id,
    string Type,
    string Url,
    string Label,
    bool Available,
    int Concurrency,
    IReadOnlyList<BackendModel> Models,
    IReadOnlyDictionary<string, string> RawModels,
    DateTime? DownSince,
    DateTime? RetryAt,
    bool Local,
    bool Probed = true,
    bool Busy = false,
    IReadOnlySet<string>? Refused = null)
{
    /// <summary>
    /// True when the backend refused a call for the model and its list does not hold the model. A list without the
    /// model alone says nothing: a server may answer to an id that it does not list.
    /// </summary>
    public bool Refuses(string modelId) => Refused?.Contains(modelId) == true;

    /// <summary>True when a probe or a call failed and the backend has not answered since; false while it is not yet checked.</summary>
    public bool KnownDown => !Available && DownSince is not null;

    /// <summary>Why the backend takes no calls now, with no empty times.</summary>
    public string DownText(Func<DateTime, string> clock)
    {
        if (!Probed || DownSince is not { } since) return $"Minnex Node is checking whether {Label} answers.";
        return RetryAt is { } next
            ? $"{Label} has not answered since {clock(since)}. Minnex Node tries again at {clock(next)}."
            : $"{Label} has not answered since {clock(since)}.";
    }

    public string? Fingerprint(string modelId) =>
        RawModels.TryGetValue(modelId, out var raw) ? BackendRegistry.Fingerprint(Url, modelId, raw) : null;

    public bool Serves(string capability) => Models.Any(m => m.Capabilities.Contains(capability));
}

public static class Capabilities
{
    /// <summary>The capability labels of a backend model (node-api.md, BackendModel).</summary>
    public static readonly string[] BackendLabels = ["chat", "vision", "embed.text", "stt", "tts", "realtime"];

    /// <summary>The capabilities that an OpenAI-compatible backend serves, and its path for each.</summary>
    public static string? BackendPath(string capability) => capability switch
    {
        "embed.text" => "embeddings",
        "chat" or "vision" or "food.recognize" => "chat/completions",
        "stt" => "audio/transcriptions",
        "tts" => "audio/speech",
        "realtime" => "realtime",
        _ => null,
    };

    /// <summary>
    /// The labels that a model object states itself: llama-swap and llmsnap list
    /// <c>meta.llamaswap.capabilities.vision</c> for each chat model. Null when the object says nothing.
    /// </summary>
    public static IReadOnlyList<string>? FromModelObject(string? raw)
    {
        if (raw is null) return null;
        try
        {
            if (JsonNode.Parse(raw)?["meta"]?["llamaswap"]?["capabilities"] is JsonObject stated && stated["vision"] is { } vision
                && vision.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                return vision.GetValueKind() == JsonValueKind.True ? ["chat", "vision"] : ["chat"];
            // llama.cpp lists "multimodal" when it runs with a projector.
            if (JsonNode.Parse(raw)?["capabilities"] is JsonArray listed && listed.Any(c => c?.GetValueKind() == JsonValueKind.String && (string?)c is "multimodal" or "vision"))
                return ["chat", "vision"];
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>
    /// The first labels of a model from its id. The probe has nothing better: <c>/v1/models</c> names models but not
    /// what they do. The user corrects them with <c>PATCH /v1/backends/{id}</c>.
    /// </summary>
    public static IReadOnlyList<string> Guess(string modelId)
    {
        var id = modelId.ToLowerInvariant();
        // Servers spell a family in many ways: gemma-4-31b-it, gemma4:31b, Gemma_4_31B-Q4_0.gguf.
        var family = id.Replace("-", "").Replace("_", "").Replace(" ", "");
        if (id.Contains("rerank")) return [];
        if (id.Contains("embed") || id.Contains("e5-") || id.Contains("bge-") || id.Contains("gte-") || id.Contains("minilm") || id.Contains("nomic"))
            return ["embed.text"];
        if (id.Contains("whisper") || id.Contains("transcrib") || id.Contains("parakeet") || id.Contains("stt"))
            return ["stt"];
        if (id.Contains("tts") || id.Contains("kokoro") || id.Contains("speech") || id.Contains("piper"))
            return ["tts"];
        if (id.Contains("realtime"))
            return ["realtime", "chat"];
        if (id.Contains("-vl") || id.Contains("vision") || id.Contains("llava") || family.Contains("gemma3") || family.Contains("gemma4")
            || id.Contains("pixtral") || id.Contains("gpt-4o") || id.Contains("minicpm-v") || id.Contains("moondream"))
            return ["chat", "vision"];
        return ["chat"];
    }
}
