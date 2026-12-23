using System.Text.Json.Nodes;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Broker;

/// <summary>What a caller asks the scheduler to run: one call of a function.</summary>
public sealed record WorkSpec(
    string Type,
    string App,
    RegisteredFunction Function,
    string Capability,
    string Lane,
    string? BatchKey,
    ModelPin? Pin,
    Target Target,
    int Items,
    JsonObject? Input,
    Func<BackendCall, CancellationToken, Task<JsonNode?>>? BackendCall,
    DateTime? WaitDeadline,
    Func<BackendTarget?>? Retarget = null,
    Func<Func<ResultRecord>, CancellationToken, Task<JsonNode?>>? NativeWork = null);

/// <summary>What a call to a backend gets: the backend now, the model, the shared handler, and the record so far.</summary>
public sealed class BackendCall(BackendSnapshot backend, string model, BackendRegistry registry, HttpClient client, Func<ResultRecord> record, Action<IReadOnlyList<ModelUsed>>? useModels = null, string? function = null)
{
    bool _listRead;

    /// <summary>True when the backend refused the model of the call and does not list it.</summary>
    public bool NotServed { get; private set; }

    /// <summary>
    /// After a call that the backend refused with a 4xx: reads the list of the backend again, once for each item of work,
    /// and throws 503 <c>function_unavailable</c> when the list does not hold the model of a url route. The backend
    /// then takes no calls for that model until its list holds it, or for <see cref="BackendRegistry.RefusedFor"/>.
    /// </summary>
    public async Task EnsureServed(CancellationToken ct)
    {
        if (function is null || _listRead) return;
        _listRead = true;
        if (!await registry.Probe(Backend.Id, ct) || !registry.MarkRefused(Backend.Id, Model)) return;
        NotServed = true;
        throw FunctionResolver.NotServed(function, Model, Backend.Label);
    }

    public BackendSnapshot Backend { get; } = backend;
    public string Model { get; } = model;
    public HttpClient Client { get; } = client;

    /// <summary>True when the backend answered a call. Work that needed no call says nothing about the backend.</summary>
    public bool Reached { get; private set; }

    /// <summary>The result record as it would be if the call ended now (for a stream, which sends it in its last chunk).</summary>
    public ResultRecord Record() => record();

    /// <summary>Sets the models of the result record, for a call that runs more than the model of the backend.</summary>
    public void UseModels(IReadOnlyList<ModelUsed> models) => useModels?.Invoke(models);

    public string Url(string path) => $"{Backend.Url}/{path}";

    public void Authorize(HttpRequestMessage request) => registry.Authorize(request, Backend.Id);

    /// <summary>
    /// Sends a request and returns the response when the backend answered. A refused connection, a timeout, a 5xx
    /// or a 429 throws <see cref="BackendDownException"/>: the scheduler marks the backend unavailable and puts the
    /// item back in the queue.
    /// </summary>
    public async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        Authorize(request);
        HttpResponseMessage response;
        try
        {
            response = await Client.SendAsync(request, completion, ct);
        }
        catch (HttpRequestException e)
        {
            throw new BackendDownException($"{Backend.Label} did not answer: {e.Message}", null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BackendDownException($"{Backend.Label} did not answer in time.", null);
        }
        if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429)
        {
            var retryAt = BackendRegistry.RetryAfter(response);
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new BackendDownException($"{Backend.Label} answered {status}.", retryAt, answered: true);
        }
        Reached = true;
        if (response.IsSuccessStatusCode) registry.MarkServed(Backend.Id, Model);
        return response;
    }
}

/// <summary>The backend failed as an unavailable backend fails (node-api.md, Route kinds).</summary>
/// <param name="answered">The backend answered with a status: it runs and is busy, for example with no free GPU for the model.</param>
public sealed class BackendDownException(string message, DateTime? retryAt, bool answered = false) : Exception(message)
{
    public DateTime? RetryAt { get; } = retryAt;
    public bool Answered { get; } = answered;
}

/// <summary>One call in the scheduler. Changed only under the scheduler's lock.</summary>
public sealed class WorkItem
{
    internal WorkItem(string id, WorkSpec spec, DateTime createdAt, IDisposable hold)
    {
        Id = id;
        Spec = spec;
        CreatedAt = createdAt;
        Hold = hold;
    }

    public string Id { get; }
    public WorkSpec Spec { get; internal set; }
    public DateTime CreatedAt { get; }
    public string State { get; internal set; } = "waiting";
    public Wait? Wait { get; internal set; }

    /// <summary>The models of the result record, when a backend call ran more than the model of the backend.</summary>
    internal IReadOnlyList<ModelUsed>? RecordModels { get; set; }
    public DateTime? StartedAt { get; internal set; }
    public DateTime? FinishedAt { get; internal set; }
    public JsonNode? Result { get; internal set; }
    public ResultRecord? Record { get; internal set; }
    public NodeFailure? Error { get; internal set; }
    public int Tries { get; internal set; }
    public int Done { get; internal set; }
    internal IDisposable Hold { get; }
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string? Blocked { get; set; }
    internal string? BlockedDetail { get; set; }
    internal bool CancelRequested { get; set; }

    /// <summary>Stops native work that runs when its caller leaves.</summary>
    internal CancellationTokenSource Stopping { get; } = new();

    public string ModelKey => Spec.Target switch
    {
        NativeTarget n => n.ModelId,
        BackendTarget b => b.ModelId,
        _ => "",
    };

    public string JobKey => Spec.BatchKey ?? Id;

    public bool Ended => State is "succeeded" or "failed" or "cancelled";

    /// <summary>Waits until the item ends.</summary>
    public Task Completion => Finished.Task;
}

/// <summary>
/// The scheduler of Minnex Node (decision 37; scheduler note, sections 3 and 5): one queue across Node's own engines
/// and the backends at URLs. Each resource (a device of this machine, or one backend) has its own queue.
/// <list type="bullet">
/// <item>Lanes: live and interactive work starts before background and idle work. On a device an interactive batch
/// runs beside the running background batch; on a backend with a limit of N ≥ 2, background takes at most N − 1
/// slots. Idle work runs only when the machine has had no input for 10 minutes.</item>
/// <item>Background order: least recent service, first between apps and then between the jobs (batch keys) of an
/// app, with a half-life of 10 minutes. So a small new import goes next, and long jobs share.</item>
/// <item>Batches by model: when a device is free, one batch takes the ready work of one model from every app and job.
/// A model that is not loaded starts when its ready work is worth its load time, or when its oldest item has waited
/// the gather time (cold start). A loaded model keeps its swap group while it has work, until another model has
/// waited max(10 min, 10 × its load time) (campaigns).</item>
/// <item>Backends: a refused connection, a timeout, a 5xx or a 429 marks the backend unavailable; calls in flight go
/// back to the queue (an item fails after 3 tries), waiting items say <c>backend-down</c> with the next try, and
/// nothing fails while the backend is down except a run whose deadline passes.</item>
/// <item>Every waiting item has its reason (node-api.md, Scheduling fields).</item>
/// </list>
/// Node keeps no durable queue (decision 28).
/// </summary>
public sealed class Scheduler : IDisposable
{
    const int DeviceSlots = 2;
    static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    static readonly TimeSpan KeepEnded = TimeSpan.FromHours(1);
    static readonly TimeSpan KeepSlotForPeople = TimeSpan.FromMinutes(10);

    readonly object _gate = new();
    readonly SchedulerOptions _options;
    readonly TimeProvider _time;
    readonly IdleTracker _idle;
    readonly INativeEngine _native;
    readonly BackendRegistry _backends;
    readonly LeaseBroker _leases;
    readonly Func<TimeSpan?> _inputIdle;
    readonly NodeIdentity _node;
    readonly Func<string, long?> _deviceMemory;
    readonly Dictionary<string, Resource> _resources = new(StringComparer.Ordinal);
    readonly Dictionary<string, WorkItem> _items = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<double>> _interactiveMs = new(StringComparer.Ordinal);
    readonly Dictionary<string, double> _waitMsByReason = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _wake = new(0);
    readonly CancellationTokenSource _stop = new();
    readonly HttpClient _backendClient;
    readonly Task _loop;
    readonly List<WorkItem> _changed = [];
    bool _raising;

    public Scheduler(
        SchedulerOptions options,
        TimeProvider time,
        IdleTracker idle,
        INativeEngine native,
        BackendRegistry backends,
        LeaseBroker leases,
        NodeIdentity node,
        Func<TimeSpan?>? inputIdle = null,
        Func<string, long?>? deviceMemory = null)
    {
        _options = options;
        _time = time;
        _idle = idle;
        _native = native;
        _backends = backends;
        _leases = leases;
        _node = node;
        _inputIdle = inputIdle ?? MachineInput.IdleFor;
        _deviceMemory = deviceMemory ?? (_ => null);
        _backendClient = new HttpClient(backends.Handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(10) };
        backends.Changed += _ => Wake();
        leases.Changed += _ => Wake();
        _loop = Task.Run(Loop);
    }

    /// <summary>Raised outside the lock when an item changes (state, wait reason, progress), in the order of the changes.</summary>
    public event Action<WorkItem>? Changed;

    public NodeIdentity Node => _node;

    public WorkItem Enqueue(WorkSpec spec)
    {
        WorkItem item;
        lock (_gate)
        {
            var now = Now;
            // A route of several servers chooses here, under the lock, so that a burst of calls sees the calls before it.
            if (spec.Retarget?.Invoke() is { } target) spec = spec with { Target = target };
            item = new WorkItem(Ids.New(spec.Type == "job" ? "jb" : "rn"), spec, now, _idle.Hold());
            _items[item.Id] = item;
            ResourceOf(spec.Target).Waiting.Add(item);
            item.Wait = new Wait("queued", "Waiting for its turn.", now);
            _changed.Add(item);
        }
        Raise();
        Wake();
        return item;
    }

    public WorkItem? Get(string id)
    {
        lock (_gate) return _items.GetValueOrDefault(id);
    }

    public IReadOnlyList<WorkItem> Items(Func<WorkItem, bool> where)
    {
        lock (_gate) return _items.Values.Where(where).OrderBy(i => i.CreatedAt).ToArray();
    }

    /// <summary>Cancels a waiting item, or marks a running one so that its result is dropped and its native work stops. Removes an ended item.</summary>
    public WorkItem? CancelOrRemove(string id)
    {
        WorkItem? item;
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out item)) return null;
            if (item.Ended)
            {
                _items.Remove(id);
                return item;
            }
            if (item.State == "waiting")
            {
                ResourceOf(item.Spec.Target).Waiting.Remove(item);
                End(item, "cancelled", null, null, null, Now);
            }
            else
            {
                item.CancelRequested = true;
            }
        }
        if (item.CancelRequested) item.Stopping.Cancel();
        Raise();
        Wake();
        return item;
    }

    /// <summary>Waiting and running work on a resource, for routing by expected wait.</summary>
    public (int Waiting, int Running) Load(string resource)
    {
        lock (_gate)
        {
            return _resources.TryGetValue(resource, out var r) ? (r.Waiting.Count, r.Running.Sum(b => b.Items.Count)) : (0, 0);
        }
    }

    /// <summary>The measured time of one call on a resource (any model), or null before the first.</summary>
    public double? MeasuredMs(string resource)
    {
        lock (_gate)
        {
            return _resources.TryGetValue(resource, out var r) && r.Stats.Values.Where(s => s.WarmItemMs is not null).Select(s => s.WarmItemMs!.Value).DefaultIfEmpty().Max() is var ms && ms > 0 ? ms : null;
        }
    }

    public IReadOnlyDictionary<string, (int Running, int Waiting)> CountsByLane()
    {
        lock (_gate)
        {
            var active = _items.Values.Where(i => !i.Ended).ToArray();
            return Ids.Lanes.ToDictionary(lane => lane, lane => (active.Count(i => i.Spec.Lane == lane && i.State == "running"), active.Count(i => i.Spec.Lane == lane && i.State == "waiting")));
        }
    }

    public IReadOnlyList<QueueItem> Queue(string? app)
    {
        lock (_gate)
        {
            return _items.Values
                .Where(i => !i.Ended && (app is null || i.Spec.App == app))
                .OrderBy(i => i.CreatedAt)
                .Select(i => new QueueItem(i.Id, i.Spec.Type == "job" ? "job" : "run", i.Spec.App, i.Spec.Function.Id, i.Spec.Lane, Pin(i), i.Spec.BatchKey,
                    i.State, i.State == "waiting" ? i.Wait : null, i.State == "running" ? i.StartedAt!.Value : i.Wait?.Since ?? i.CreatedAt, i.Spec.Target.Resource))
                .ToArray();
        }
    }

    /// <summary>The measurements of the scheduler for <c>/v1/status</c> (scheduler note, 3.6). They stay on the machine.</summary>
    public SchedulerStatus Status()
    {
        lock (_gate)
        {
            var now = Now;
            return new SchedulerStatus(
                _resources.Values.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => new ResourceStatus(
                    r.Id, r.Kind, r.Running.Sum(b => b.Items.Count), r.Waiting.Count,
                    r.Loaded.Keys.Order(StringComparer.Ordinal).ToArray(),
                    r.Swaps,
                    r.BusyMs,
                    r.Stats.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new ModelStats(s.Key, s.Value.Batches, s.Value.Items, s.Value.ColdBatches,
                        Round(s.Value.WarmItemMs), Round(s.Value.LoadMs), Round(s.Value.CallMs))).ToArray(),
                    r.Service.Where(e => !e.Key.Contains('|')).OrderBy(e => e.Key, StringComparer.Ordinal)
                        .ToDictionary(e => e.Key, e => Math.Round(Decayed(e.Value, now), 1)))).ToArray(),
                _interactiveMs.OrderBy(e => e.Key, StringComparer.Ordinal).ToDictionary(e => e.Key, e => new Latency(e.Value.Count, Percentile(e.Value, 0.5), Percentile(e.Value, 0.95))),
                _waitMsByReason.OrderBy(e => e.Key, StringComparer.Ordinal).ToDictionary(e => e.Key, e => Math.Round(e.Value)));
        }
    }

    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public void Dispose()
    {
        _stop.Cancel();
        Wake();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _backendClient.Dispose();
    }

    DateTime Now => _time.GetUtcNow().UtcDateTime;

    async Task Loop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(Tick, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                Dispatch();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Minnex Node scheduler: {e}");
            }
        }
    }

    /// <summary>One pass: ends late runs, starts what can run on each resource, and gives every waiting item its reason.</summary>
    internal void Dispatch()
    {
        var starts = new List<Batch>();
        lock (_gate)
        {
            var now = Now;
            foreach (var item in _items.Values.Where(i => i.Ended && i.FinishedAt is { } at && now - at > KeepEnded).ToArray())
                _items.Remove(item.Id);
            foreach (var r in _resources.Values.ToArray())
            {
                ForgetIdleModels(r, now);
                foreach (var item in r.Waiting) item.Blocked = item.BlockedDetail = null;
                if (r.Kind == "device") DispatchDevice(r, now, starts);
                else DispatchBackend(r, now, starts);
                Explain(r, now);
                foreach (var late in r.Waiting.Where(i => i.Spec.WaitDeadline is { } deadline && deadline <= now).ToArray())
                {
                    r.Waiting.Remove(late);
                    var down = late.Wait?.Reason == "backend-down";
                    End(late, "failed", null, null, new NodeFailure(503, down ? "backend_unavailable" : "deadline_exceeded",
                        $"The call did not start before its deadline: {late.Wait?.Detail}",
                        down ? "Start the model server or change the route of the function." : null), now);
                }
            }
        }
        foreach (var batch in starts) _ = Run(batch);
        Raise();
    }

    // ------------------------------------------------------------------------------------------ devices

    void DispatchDevice(Resource r, DateTime now, List<Batch> starts)
    {
        var device = r.Id["device:".Length..];
        var gpu = device.StartsWith("gpu", StringComparison.Ordinal);
        var live = gpu && _leases.LiveOn(device);
        var holder = gpu ? _leases.ExclusiveHolder(device) : null;

        // Live and interactive work: up to the free slots, beside a running background batch when memory permits.
        while (r.Running.Count < DeviceSlots)
        {
            var first = r.Waiting.Where(i => i.Spec.Lane is "live" or "interactive" && i.Blocked is null)
                .OrderBy(i => Ids.LaneRank(i.Spec.Lane)).ThenBy(i => i.CreatedAt).FirstOrDefault();
            if (first is null) break;
            var model = first.ModelKey;
            if (!Fits(r, model, out var evict) && evict is null)
            {
                foreach (var blocked in r.Waiting.Where(i => i.ModelKey == model && i.Spec.Lane is "live" or "interactive"))
                    Block(blocked, "model-swap", $"Waiting for the running batch on {RunningModel(r)} to end before {model} loads.");
                continue;
            }
            var items = Take(r.Waiting.Where(i => i.Spec.Lane is "live" or "interactive" && i.ModelKey == model && i.Blocked is null)
                .OrderBy(i => Ids.LaneRank(i.Spec.Lane)).ThenBy(i => i.CreatedAt), _options.InteractiveMaxItems);
            if (evict is { Count: > 0 }) r.LastInteractiveSwap = (model, now);
            Start(r, model, items, "interactive", evict, now, starts);
            if (r.LastInteractiveSwap?.Model == model) r.LastInteractiveSwap = (model, now);
        }

        // Background and idle work: one batch at a time, within the device's slots.
        if (r.Running.Count >= DeviceSlots || r.Running.Any(b => b.Lane != "interactive")) return;
        if (live)
        {
            foreach (var item in r.Waiting.Where(i => i.Spec.Lane is "background" or "idle"))
                Block(item, "live-session", "An open live session holds the graphics adapter.");
            return;
        }
        if (holder is { } h)
        {
            foreach (var item in r.Waiting.Where(i => i.Spec.Lane is "background" or "idle"))
                Block(item, "lease-held", $"{h.App} holds the graphics adapter for {h.Function}.");
            return;
        }

        var candidates = r.Waiting.Where(i => i.Spec.Lane == "background" && i.Blocked is null).ToList();
        if (candidates.Count == 0 && MachineIdle(now))
            candidates = r.Waiting.Where(i => i.Spec.Lane == "idle" && i.Blocked is null).ToList();
        while (candidates.Count > 0)
        {
            var pick = PickByService(r, candidates, now);
            var model = pick.ModelKey;
            var ofModel = candidates.Where(i => i.ModelKey == model).ToList();

            // Campaigns: a loaded model with work keeps the swap group; another model waits until it has waited long.
            if (!Fits(r, model, out var evict))
            {
                var keep = evict is null ? null : KeptModel(r, evict, candidates, now);
                var waited = now - ofModel.Min(i => i.CreatedAt);
                if (evict is null || keep is not null && waited < CampaignWait(r, model))
                {
                    var detail = evict is null
                        ? $"Waiting for the running batch on {RunningModel(r)} to end before {model} loads."
                        : $"Waiting for the work on {keep} to finish before the model changes, at the latest {Clock(ofModel.Min(i => i.CreatedAt) + CampaignWait(r, model))}.";
                    foreach (var item in ofModel) Block(item, "model-swap", detail);
                    candidates.RemoveAll(i => i.ModelKey == model);
                    continue;
                }
            }

            // Cold start: a model that is not loaded gathers work for one batch, up to its load time's worth.
            if (!r.Loaded.ContainsKey(model))
            {
                var need = ColdItems(r, model);
                var ready = ofModel.Sum(i => i.Spec.Items);
                var oldest = ofModel.Min(i => i.CreatedAt);
                var gatherUntil = ofModel.Min(i => GatherUntil(i));
                if (ready < need && now < gatherUntil)
                {
                    foreach (var item in ofModel)
                        Block(item, "batching", $"Collecting work for one batch of {model}: {ready} of {need} items, until {Clock(gatherUntil)} at the latest.");
                    candidates.RemoveAll(i => i.ModelKey == model);
                    _ = oldest;
                    continue;
                }
            }

            var items = Take(ofModel.OrderBy(i => ServiceOf(r, i.Spec.App, now)).ThenBy(i => ServiceOf(r, $"{i.Spec.App}|{i.JobKey}", now)).ThenBy(i => i.CreatedAt), _options.BatchMaxItems);
            Start(r, model, items, pick.Spec.Lane, evict, now, starts);
            return;
        }
    }

    /// <summary>Whether the model fits beside the loaded ones; when it does not, <paramref name="evict"/> lists the models to unload, or null when they are in use.</summary>
    bool Fits(Resource r, string model, out List<string>? evict)
    {
        evict = null;
        if (r.Loaded.ContainsKey(model)) return true;
        var bytes = ModelBytes(r, model);
        var budget = Budget(r);
        var used = r.Loaded.Values.Sum(m => m.Bytes);
        if (used + bytes <= budget) return true;
        var inUse = r.Running.Select(b => b.Model).ToHashSet(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var (id, loaded) in r.Loaded.OrderBy(m => m.Value.LastUsed))
        {
            if (inUse.Contains(id)) continue;
            list.Add(id);
            used -= loaded.Bytes;
            if (used + bytes <= budget)
            {
                evict = list;
                return false;
            }
        }
        return false;
    }

    /// <summary>A model that would be unloaded and should stay: it has ready work, or an interactive call swapped to it within 2 minutes.</summary>
    string? KeptModel(Resource r, List<string> evict, List<WorkItem> candidates, DateTime now)
    {
        foreach (var id in evict)
        {
            if (candidates.Any(i => i.ModelKey == id)) return id;
            if (r.LastInteractiveSwap is { } swap && swap.Model == id && now - swap.At < _options.InteractiveStay) return id;
        }
        return null;
    }

    TimeSpan CampaignWait(Resource r, string model)
    {
        var load = Stats(r, model).LoadMs is { } ms ? TimeSpan.FromMilliseconds(ms) : _options.DefaultLoad;
        var scaled = TimeSpan.FromTicks((long)(load.Ticks * _options.CampaignLoadFactor));
        return scaled > _options.CampaignMinWait ? scaled : _options.CampaignMinWait;
    }

    int ColdItems(Resource r, string model)
    {
        var stats = Stats(r, model);
        var load = stats.LoadMs ?? _options.DefaultLoad.TotalMilliseconds;
        var item = stats.WarmItemMs ?? _options.DefaultItem.TotalMilliseconds;
        return (int)Math.Clamp(Math.Ceiling(load / Math.Max(item, 0.001)), 1, _options.BatchMaxItems);
    }

    /// <summary>The latest time an item gathers: the gather time, or half the time to a run's deadline.</summary>
    DateTime GatherUntil(WorkItem item)
    {
        var until = item.CreatedAt + _options.ColdStartGatherMax;
        if (item.Spec.WaitDeadline is { } deadline)
        {
            var half = item.CreatedAt + (deadline - item.CreatedAt) / 2;
            if (half < until) until = half;
        }
        return until;
    }

    long ModelBytes(Resource r, string model) =>
        _native.Model(model, "embed.text")?.Bytes ?? r.Waiting.Concat(r.Running.SelectMany(b => b.Items)).Select(i => i.Spec.Target).OfType<NativeTarget>().FirstOrDefault(t => t.ModelId == model)?.ModelBytes ?? 0;

    long Budget(Resource r)
    {
        var device = r.Id["device:".Length..];
        if (device == "cpu") return _options.CpuModelBytes;
        return _deviceMemory(device) is { } memory && memory > 0 ? Math.Min(memory, _options.GpuModelBytes) : _options.GpuModelBytes;
    }

    void ForgetIdleModels(Resource r, DateTime now)
    {
        if (r.Kind != "device") return;
        var inUse = r.Running.Select(b => b.Model).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, loaded) in r.Loaded.ToArray())
        {
            if (!inUse.Contains(id) && now - loaded.LastUsed > _options.ModelIdleUnload) r.Loaded.Remove(id);
        }
    }

    static string RunningModel(Resource r) => r.Running.Select(b => b.Model).FirstOrDefault() ?? "another model";

    // ------------------------------------------------------------------------------------------ backends

    void DispatchBackend(Resource r, DateTime now, List<Batch> starts)
    {
        var id = r.Id["backend:".Length..];
        if (!_backends.TryGet(id, out var backend))
        {
            MoveWaiting(r);
            foreach (var item in r.Waiting.ToArray())
            {
                r.Waiting.Remove(item);
                End(item, "failed", null, null, new NodeFailure(503, "function_unavailable", $"Backend {id} was removed."), now);
            }
            return;
        }
        if (!backend.Available)
        {
            var retry = backend.RetryAt;
            var detail = backend.DownText(Clock);
            // A person who waits gets a clear error at once when the backend is known down; background work waits and
            // resumes (scheduler note, 3.5). A backend that is not checked yet (Node just started) makes no one fail.
            MoveWaiting(r);
            // A backend that answered with a status is busy: a run waits until its deadline.
            if (backend.KnownDown && !backend.Busy)
            {
                foreach (var item in r.Waiting.Where(i => i.Spec.Type == "run" && i.Spec.Lane is "interactive" or "live").ToArray())
                {
                    r.Waiting.Remove(item);
                    End(item, "failed", null, null, new NodeFailure(503, "backend_unavailable", detail,
                        "Start the model server or change the route of the function."), now);
                }
            }
            foreach (var item in r.Waiting)
                Block(item, "backend-down", detail, backend.KnownDown ? retry : null);
            return;
        }
        // The backend refused the model of a url route and does not list it: the work moves to another server of the
        // route that did not refuse the model; else it fails at once.
        foreach (var item in r.Waiting.Where(i => i.Spec.Target is BackendTarget { Route: "url" } t && backend.Refuses(t.ModelId)).ToArray())
        {
            if (OtherServer(item, r, next => model => !next.Refuses(model)) is { } other)
            {
                r.Waiting.Remove(item);
                WaitAt(item, other);
                continue;
            }
            r.Waiting.Remove(item);
            End(item, "failed", null, null, FunctionResolver.NotServed(item.Spec.Function.Id, ((BackendTarget)item.Spec.Target).ModelId, backend.Label), now);
        }
        var limit = backend.Concurrency;
        // A slot stays free for a person only while people use this backend: a server that reads food all night uses all its readers.
        var backgroundLimit = limit >= 2 && now - r.LastPerson < KeepSlotForPeople ? limit - 1 : limit;
        // A route can hold a function to fewer calls than the backend takes.
        // An open live session holds the backend: work that no one waits for stays behind it.
        var live = _leases.LiveOn(r.Id);
        if (live) MoveWaiting(r);
        bool Open(WorkItem item) => item.Blocked is null
            && (item.Spec.Target is not BackendTarget { RouteLimit: { } most } || r.Running.Count(b => b.Items[0].Spec.Function.Id == item.Spec.Function.Id) < most);
        while (r.Running.Count < limit)
        {
            var interactive = r.Waiting.Where(i => i.Spec.Lane is "live" or "interactive" && Open(i))
                .OrderBy(i => Ids.LaneRank(i.Spec.Lane)).ThenBy(i => i.CreatedAt).FirstOrDefault();
            if (interactive is not null)
            {
                r.LastPerson = now;
                Start(r, interactive.ModelKey, [interactive], "interactive", null, now, starts);
                continue;
            }
            if (live || r.Running.Count(b => b.Lane != "interactive") >= backgroundLimit) break;
            var candidates = r.Waiting.Where(i => i.Spec.Lane == "background" && Open(i)).ToList();
            if (candidates.Count == 0 && MachineIdle(now))
                candidates = r.Waiting.Where(i => i.Spec.Lane == "idle" && Open(i)).ToList();
            if (candidates.Count == 0) break;
            var pick = PickByService(r, candidates, now);
            Start(r, pick.ModelKey, [pick], pick.Spec.Lane, null, now, starts);
        }
        var label = backend.Label;
        var full = r.Running.Count >= limit;
        var backgroundFull = r.Running.Count(b => b.Lane != "interactive") >= backgroundLimit;
        foreach (var item in r.Waiting.Where(i => i.Blocked is null))
        {
            if (!Open(item))
                Block(item, "backend-limit", $"The route holds {item.Spec.Function.Id} to fewer calls at {label}.");
            else if (live && item.Spec.Lane is "background" or "idle")
                Block(item, "live-session", $"An open live session holds {label}.");
            else if (full || item.Spec.Lane is "background" or "idle" && backgroundFull)
                Block(item, "backend-limit", full
                    ? $"{label} has {r.Running.Count} calls from Minnex Node, its limit."
                    : $"{label} keeps a slot for work that a person waits for; background work uses {backgroundLimit} of {limit}.");
        }
    }

    /// <summary>The route of a function can name another server that takes calls: the waiting work goes on there.</summary>
    void MoveWaiting(Resource r)
    {
        foreach (var item in r.Waiting.Where(i => i.Spec.Retarget is not null).ToArray())
        {
            if (OtherServer(item, r, next => _ => next.Available) is not { } other) continue;
            r.Waiting.Remove(item);
            WaitAt(item, other);
        }
    }

    /// <summary>
    /// Another server of the item's url route to send it to now: the one that the route chooses, when it is not
    /// <paramref name="r"/> and <paramref name="takes"/> holds for its backend and model. Else null.
    /// </summary>
    BackendTarget? OtherServer(WorkItem item, Resource r, Func<BackendSnapshot, Func<string, bool>> takes) =>
        item.Spec.Retarget?.Invoke() is { } other && other.Resource != r.Id && _backends.TryGet(other.BackendId, out var next) && takes(next)(other.ModelId) ? other : null;

    /// <summary>Puts an item, which is in no list now, in the waiting list of another server of its route.</summary>
    void WaitAt(WorkItem item, BackendTarget other)
    {
        item.Spec = item.Spec with { Target = other };
        item.Blocked = item.BlockedDetail = null;
        ResourceOf(other).Waiting.Add(item);
        Wake();
    }

    // ------------------------------------------------------------------------------------------ choosing and starting

    /// <summary>Least recent service: the app with the least resource time recently, then its job with the least.</summary>
    WorkItem PickByService(Resource r, List<WorkItem> candidates, DateTime now)
    {
        var app = candidates.GroupBy(i => i.Spec.App)
            .OrderBy(g => ServiceOf(r, g.Key, now)).ThenBy(g => g.Min(i => i.CreatedAt)).First();
        return app.GroupBy(i => i.JobKey)
            .OrderBy(g => ServiceOf(r, $"{app.Key}|{g.Key}", now)).ThenBy(g => g.Min(i => i.CreatedAt)).First()
            .OrderBy(i => i.CreatedAt).First();
    }

    static List<WorkItem> Take(IEnumerable<WorkItem> ordered, int maxItems)
    {
        var taken = new List<WorkItem>();
        var count = 0;
        foreach (var item in ordered)
        {
            // A call that writes its own answer as it goes (speech) must not wait for the calls beside it.
            if (item.Spec.NativeWork is not null) return [item];
            if (taken.Count > 0 && count + item.Spec.Items > maxItems) continue;
            taken.Add(item);
            count += item.Spec.Items;
            if (count >= maxItems) break;
        }
        return taken;
    }

    void Start(Resource r, string model, List<WorkItem> items, string lane, List<string>? evict, DateTime now, List<Batch> starts)
    {
        if (evict is { Count: > 0 })
        {
            foreach (var id in evict) r.Loaded.Remove(id);
            r.Swaps++;
        }
        var cold = r.Kind == "device" && !r.Loaded.ContainsKey(model);
        if (r.Kind == "device")
            r.Loaded[model] = new LoadedModel(ModelBytes(r, model), now);
        var batch = new Batch(r, model, items, lane == "live" ? "interactive" : lane, cold, now);
        foreach (var item in items)
        {
            r.Waiting.Remove(item);
            AccountWait(item, now);
            item.State = "running";
            item.StartedAt = now;
            item.Wait = null;
            item.Blocked = null;
            _changed.Add(item);
        }
        r.Running.Add(batch);
        starts.Add(batch);
    }

    async Task Run(Batch batch)
    {
        var r = batch.Resource;
        var started = Now;
        try
        {
            if (batch.Items[0].Spec.Target is NativeTarget)
            {
                var results = new JsonNode?[batch.Items.Count];
                var failures = new NodeFailure?[batch.Items.Count];
                // A batch holds one model, and two capabilities can share a model: each capability gets its own run.
                foreach (var group in batch.Items.Select((item, index) => (item, index)).GroupBy(x => x.item.Spec.Capability))
                    await RunCapability(batch, started, group.Key, group.Select(x => x.index).ToArray(), results, failures);
                Finish(batch, started, results, null, failures);
            }
            else
            {
                var item = batch.Items[0];
                var target = (BackendTarget)item.Spec.Target;
                if (!_backends.TryGet(target.BackendId, out var backend))
                {
                    Finish(batch, started, null, new NodeFailure(503, "function_unavailable", $"Backend {target.BackendId} was removed."));
                    return;
                }
                var call = new BackendCall(backend, target.ModelId, _backends, _backendClient, () => MakeRecord(item, batch, started, Now), models => item.RecordModels = models,
                    target.Route == "url" ? item.Spec.Function.Id : null);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, item.Stopping.Token);
                try
                {
                    var result = await item.Spec.BackendCall!(call, stop.Token);
                    if (call.Reached) _backends.Answered(target.BackendId, batch.Resource.Running.Count);
                    Finish(batch, started, [result], null, measured: call.Reached);
                }
                catch (BackendDownException down)
                {
                    _backends.MarkDown(target.BackendId, down.RetryAt, down.Answered);
                    Requeue(batch, started, down);
                }
                catch (NodeFailure failure)
                {
                    var known = await NotServedOr(failure, call, stop.Token);
                    if (!call.NotServed || !MoveToOtherServer(batch)) Finish(batch, started, null, known);
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
                {
                    Finish(batch, started, null, new NodeFailure(503, "backend_unavailable", $"{backend.Label} broke off the call: {e.Message}"));
                }
            }
        }
        catch (Exception e)
        {
            Finish(batch, started, null, new NodeFailure(500, "internal", e.Message));
        }
        finally
        {
            Wake();
        }
    }

    /// <summary>
    /// A backend that refuses a call for a model it does not have answers 400 or 404, like for a wrong input. The list
    /// of the backend tells the two apart: without the model, the failure is 503 <c>function_unavailable</c>.
    /// </summary>
    static async Task<NodeFailure> NotServedOr(NodeFailure failure, BackendCall call, CancellationToken ct)
    {
        if (!call.Reached || failure.Status is not (400 or 503) || failure.Code is not ("invalid_input" or "function_unavailable")) return failure;
        try
        {
            await call.EnsureServed(ct);
            return failure;
        }
        catch (NodeFailure notServed)
        {
            return notServed;
        }
        catch (OperationCanceledException)
        {
            return failure;
        }
    }

    /// <summary>The backend refused the model: the item waits at another server of the route that did not refuse its model, when there is one.</summary>
    bool MoveToOtherServer(Batch batch)
    {
        lock (_gate)
        {
            var item = batch.Items[0];
            if (item.CancelRequested || OtherServer(item, batch.Resource, next => model => !next.Refuses(model)) is not { } other) return false;
            batch.Resource.Running.Remove(batch);
            item.State = "waiting";
            item.StartedAt = null;
            WaitAt(item, other);
            _changed.Add(item);
        }
        Raise();
        return true;
    }

    void Requeue(Batch batch, DateTime started, BackendDownException down)
    {
        lock (_gate)
        {
            var now = Now;
            batch.Resource.Running.Remove(batch);
            foreach (var item in batch.Items)
            {
                // A job waits while a backend is busy, as long as that takes; only broken calls count as tries.
                if (!down.Answered || item.Spec.Type != "job") item.Tries++;
                if (item.Tries >= _options.EndpointTries || item.CancelRequested)
                {
                    End(item, item.CancelRequested ? "cancelled" : "failed", null, null, item.CancelRequested ? null
                        : new NodeFailure(503, "backend_unavailable", $"{down.Message} The call was tried {item.Tries} times."), now);
                    continue;
                }
                item.State = "waiting";
                item.StartedAt = null;
                item.Wait = new Wait("backend-down", down.Message, now);
                batch.Resource.Waiting.Add(item);
                _changed.Add(item);
            }
        }
        Raise();
    }

    /// <summary>
    /// Runs the calls of one capability. When the engine refuses an input, each call runs alone, so that one caller's
    /// bad file fails only that caller.
    /// </summary>
    async Task RunCapability(Batch batch, DateTime started, string capability, int[] positions, JsonNode?[] results, NodeFailure?[] failures)
    {
        try
        {
            if (batch.Items[positions[0]].Spec.NativeWork is { } work)
            {
                var item = batch.Items[positions[0]];
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, item.Stopping.Token);
                try
                {
                    // Loading a model blocks its thread; the scheduler's own thread stays free.
                    results[positions[0]] = await Task.Run(() => work(() => MakeRecord(item, batch, started, Now), stop.Token), stop.Token);
                }
                catch (Exception e) when (e is ArgumentException or InvalidDataException)
                {
                    failures[positions[0]] = NodeFailure.Invalid(e.Message);
                }
                return;
            }
            var answers = await _native.RunBatch(batch.Model, capability, positions.Select(p => batch.Items[p].Spec.Input!).ToArray(), batch.Lane, _stop.Token);
            for (var index = 0; index < positions.Length; index++) results[positions[index]] = answers[index];
        }
        catch (NodeFailure refused) when (refused.Status == 400 && positions.Length > 1)
        {
            foreach (var position in positions) await RunCapability(batch, started, capability, [position], results, failures);
        }
        catch (Exception e)
        {
            var failure = e switch
            {
                NodeFailure f => f,
                ModelUnavailableException m => new NodeFailure(409, "pack_missing", m.Message, $"Install it again: minnex-node packs install {batch.Model}"),
                _ => new NodeFailure(500, "internal", $"The engine failed on {batch.Model}: {e.Message}"),
            };
            foreach (var position in positions) failures[position] = failure;
        }
    }

    void Finish(Batch batch, DateTime started, JsonNode?[]? results, NodeFailure? failure, NodeFailure?[]? failures = null, bool measured = true)
    {
        lock (_gate)
        {
            var now = Now;
            var r = batch.Resource;
            r.Running.Remove(batch);
            var ms = (now - started).TotalMilliseconds;
            r.BusyMs += Math.Round(ms);
            var units = batch.Items.Sum(i => i.Spec.Items);
            if (failure is null)
            {
                var stats = Stats(r, batch.Model);
                stats.Batches++;
                stats.Items += units;
                if (r.Kind == "backend" && !measured)
                {
                    // A call that never reached the backend says nothing of its speed.
                }
                else if (r.Kind == "backend")
                {
                    stats.CallMs = Ewma(stats.CallMs, ms);
                    stats.WarmItemMs = Ewma(stats.WarmItemMs, ms);
                }
                else if (batch.Cold)
                {
                    stats.ColdBatches++;
                    var warm = (stats.WarmItemMs ?? _options.DefaultItem.TotalMilliseconds) * units;
                    stats.LoadMs = Ewma(stats.LoadMs, Math.Max(0, ms - warm));
                }
                else
                {
                    stats.WarmItemMs = Ewma(stats.WarmItemMs, ms / Math.Max(1, units));
                }
                if (r.Loaded.TryGetValue(batch.Model, out var loaded)) r.Loaded[batch.Model] = loaded with { LastUsed = now };
            }
            else if (r.Kind == "device" && batch.Cold)
            {
                r.Loaded.Remove(batch.Model);
            }
            // Charge each app and job for its share of the batch's time (least recent service).
            foreach (var item in batch.Items)
            {
                var share = ms * item.Spec.Items / Math.Max(1, units);
                Charge(r, item.Spec.App, share, now);
                Charge(r, $"{item.Spec.App}|{item.JobKey}", share, now);
            }
            for (var index = 0; index < batch.Items.Count; index++)
            {
                var item = batch.Items[index];
                if (item.CancelRequested)
                {
                    End(item, "cancelled", null, null, null, now);
                    continue;
                }
                if ((failure ?? failures?[index]) is { } failed)
                {
                    End(item, "failed", null, null, failed, now);
                    continue;
                }
                item.Done = item.Spec.Items;
                var record = MakeRecord(item, batch, started, now);
                End(item, "succeeded", results![index], record, null, now);
                if (item.Spec.Lane is "interactive" or "live")
                {
                    var list = _interactiveMs.TryGetValue(item.Spec.Function.Id, out var found) ? found : _interactiveMs[item.Spec.Function.Id] = [];
                    list.Add(record.QueuedMs + record.RunMs);
                    if (list.Count > 200) list.RemoveAt(0);
                }
            }
        }
        Raise();
    }

    ResultRecord MakeRecord(WorkItem item, Batch batch, DateTime started, DateTime now)
    {
        var queued = (long)Math.Max(0, (started - item.CreatedAt).TotalMilliseconds);
        var run = (long)Math.Max(0, (now - started).TotalMilliseconds);
        switch (item.Spec.Target)
        {
            case NativeTarget n:
                return new ResultRecord(_node, item.Spec.App, item.Spec.Function.Id, item.Spec.Capability, "auto", "onnx", null,
                    [new ModelUsed(n.ModelId, n.ModelVersion, n.ModelSha256), .. n.Others ?? []], item.Spec.Capability == "food.recognize" ? "cpu" : n.Device, item.Spec.Lane, item.Spec.BatchKey, queued, run, now);
            case BackendTarget b:
                _backends.TryGet(b.BackendId, out var backend);
                var fingerprint = backend?.Fingerprint(b.ModelId) ?? BackendRegistry.Fingerprint(backend?.Url ?? "", b.ModelId, "");
                return new ResultRecord(_node, item.Spec.App, item.Spec.Function.Id, item.Spec.Capability, b.Route, "backend",
                    new BackendRef(b.BackendId, backend?.Type ?? "openai", backend?.Url ?? ""), item.RecordModels ?? [new ModelUsed(b.ModelId, Fingerprint: fingerprint)],
                    null, item.Spec.Lane, item.Spec.BatchKey, queued, run, now);
            default:
                throw new InvalidOperationException("Unknown target.");
        }
    }

    void End(WorkItem item, string state, JsonNode? result, ResultRecord? record, NodeFailure? error, DateTime now)
    {
        if (item.State == "waiting") AccountWait(item, now);
        item.State = state;
        item.Wait = null;
        item.Result = result;
        item.Record = record;
        item.Error = error;
        item.FinishedAt = now;
        // An ended item stays for an hour for its caller; its input, up to hundreds of MB of pictures or sound, does not.
        item.Spec = item.Spec with { Input = null, BackendCall = null, NativeWork = null, Retarget = null };
        item.Hold.Dispose();
        _changed.Add(item);
        item.Finished.TrySetResult();
    }

    // ------------------------------------------------------------------------------------------ wait reasons

    void Block(WorkItem item, string reason, string detail, DateTime? retryAt = null)
    {
        item.Blocked = reason;
        item.BlockedDetail = detail;
        if (retryAt is not null) item.Wait = item.Wait is { } w && w.Reason == reason ? w with { RetryAt = retryAt } : item.Wait;
    }

    /// <summary>Gives every waiting item of a resource its reason and the number of items that start before it.</summary>
    void Explain(Resource r, DateTime now)
    {
        var ordered = r.Waiting
            .OrderBy(i => Ids.LaneRank(i.Spec.Lane))
            .ThenBy(i => ServiceOf(r, i.Spec.App, now))
            .ThenBy(i => i.CreatedAt)
            .ToList();
        var backend = r.Kind == "backend" && _backends.TryGet(r.Id["backend:".Length..], out var b) ? b : null;
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            string reason;
            string detail;
            DateTime? retryAt = null;
            if (item.Blocked is { } blocked)
            {
                reason = blocked;
                detail = item.BlockedDetail!;
                if (blocked == "backend-down") retryAt = backend?.RetryAt;
            }
            else if (item.Spec.Lane == "idle" && !MachineIdle(now))
            {
                reason = "idle-only";
                detail = "Idle work waits until the computer has had no input for a while.";
            }
            else if (r.Running.Any(batch => batch.Model == item.ModelKey && batch.Cold))
            {
                reason = "model-loading";
                detail = $"Minnex Node loads {item.ModelKey}.";
            }
            else if (item.Spec.Lane is "background" or "idle" && (r.Running.Any(batch => batch.Lane == "interactive") || ordered.Take(index).Any(o => o.Spec.Lane is "live" or "interactive")))
            {
                reason = "higher-lane";
                detail = "Work that a person waits for runs first.";
            }
            else
            {
                reason = "queued";
                var running = r.Running.Count;
                detail = running > 0 && index == 0
                    ? $"Starts when the running {(r.Kind == "device" ? "batch" : "call")} ends."
                    : $"{index} other calls start first.";
            }
            var ahead = index;
            var wait = item.Wait;
            if (wait is null || wait.Reason != reason)
            {
                if (wait is not null) Account(wait, now);
                item.Wait = new Wait(reason, detail, now, ahead, retryAt);
                _changed.Add(item);
            }
            else if (wait.Detail != detail || wait.Ahead != ahead || wait.RetryAt != retryAt)
            {
                item.Wait = wait with { Detail = detail, Ahead = ahead, RetryAt = retryAt };
                _changed.Add(item);
            }
        }
    }

    void AccountWait(WorkItem item, DateTime now)
    {
        if (item.Wait is { } wait) Account(wait, now);
    }

    void Account(Wait wait, DateTime now) =>
        _waitMsByReason[wait.Reason] = _waitMsByReason.GetValueOrDefault(wait.Reason) + Math.Max(0, (now - wait.Since).TotalMilliseconds);

    // ------------------------------------------------------------------------------------------ bookkeeping

    bool MachineIdle(DateTime now)
    {
        var idle = _inputIdle();
        return idle is { } span && span >= _options.MachineIdleAfter;
    }

    Resource ResourceOf(Target target)
    {
        if (!_resources.TryGetValue(target.Resource, out var r))
        {
            r = new Resource(target.Resource, target is NativeTarget ? "device" : "backend");
            _resources[target.Resource] = r;
        }
        return r;
    }

    ModelMeasure Stats(Resource r, string model) =>
        r.Stats.TryGetValue(model, out var stats) ? stats : r.Stats[model] = new ModelMeasure();

    double ServiceOf(Resource r, string key, DateTime now) =>
        r.Service.TryGetValue(key, out var entry) ? Decayed(entry, now) : 0;

    void Charge(Resource r, string key, double ms, DateTime now) =>
        r.Service[key] = new ServiceEntry(ServiceOf(r, key, now) + ms, now);

    double Decayed(ServiceEntry entry, DateTime now) =>
        entry.Ms * Math.Pow(0.5, Math.Max(0, (now - entry.At).TotalMilliseconds) / _options.ServiceHalfLife.TotalMilliseconds);

    static double Ewma(double? old, double sample) => old is { } value ? (0.7 * value) + (0.3 * sample) : sample;

    static double? Round(double? value) => value is { } v ? Math.Round(v, 1) : null;

    static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToArray();
        return Math.Round(sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(p * sorted.Length))]);
    }

    static string Clock(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss");

    static ModelPin? Pin(WorkItem item) => item.Spec.Pin ?? item.Spec.Target switch
    {
        NativeTarget n => new ModelPin(n.ModelId, Sha256: n.ModelSha256),
        BackendTarget b => new ModelPin(b.ModelId),
        _ => null,
    };

    /// <summary>Delivers the changes in order, on one thread at a time.</summary>
    void Raise()
    {
        lock (_gate)
        {
            if (_raising) return;
            _raising = true;
        }
        try
        {
            while (true)
            {
                WorkItem[] batch;
                lock (_gate)
                {
                    if (_changed.Count == 0)
                    {
                        _raising = false;
                        return;
                    }
                    batch = _changed.Distinct().ToArray();
                    _changed.Clear();
                }
                foreach (var item in batch) Changed?.Invoke(item);
            }
        }
        catch
        {
            lock (_gate) _raising = false;
            throw;
        }
    }

    sealed record ServiceEntry(double Ms, DateTime At);

    sealed record LoadedModel(long Bytes, DateTime LastUsed);

    sealed class ModelMeasure
    {
        public int Batches { get; set; }
        public int Items { get; set; }
        public int ColdBatches { get; set; }
        public double? WarmItemMs { get; set; }
        public double? LoadMs { get; set; }
        public double? CallMs { get; set; }
    }

    sealed class Resource(string id, string kind)
    {
        /// <summary>When a person last had a call here.</summary>
        public DateTime LastPerson { get; set; } = DateTime.MinValue;

        public string Id { get; } = id;
        public string Kind { get; } = kind;
        public List<WorkItem> Waiting { get; } = [];
        public List<Batch> Running { get; } = [];
        public Dictionary<string, LoadedModel> Loaded { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ServiceEntry> Service { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ModelMeasure> Stats { get; } = new(StringComparer.Ordinal);
        public (string Model, DateTime At)? LastInteractiveSwap { get; set; }
        public int Swaps { get; set; }
        public double BusyMs { get; set; }
    }

    sealed record Batch(Resource Resource, string Model, List<WorkItem> Items, string Lane, bool Cold, DateTime StartedAt);
}

public sealed record SchedulerStatus(IReadOnlyList<ResourceStatus> Resources, IReadOnlyDictionary<string, Latency> Interactive, IReadOnlyDictionary<string, double> WaitMsByReason);

public sealed record ResourceStatus(
    string Id,
    string Kind,
    int Running,
    int Waiting,
    IReadOnlyList<string> Loaded,
    int Swaps,
    double BusyMs,
    IReadOnlyList<ModelStats> Models,
    IReadOnlyDictionary<string, double> RecentServiceMs);

public sealed record ModelStats(string Model, int Batches, int Items, int ColdBatches, double? WarmItemMs, double? LoadMs, double? CallMs);

public sealed record Latency(int Count, double P50Ms, double P95Ms);
