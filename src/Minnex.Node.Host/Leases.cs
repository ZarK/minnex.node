using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Minnex.Node.Host;

/// <summary>A device of this machine as <c>/v1/status</c> lists it, and as a lease names it.</summary>
public sealed record NodeDevice(string Id, string Kind, string Name, string? Provider = null, long? MemoryBytes = null, long? FreeMemoryBytes = null);

/// <summary>The body of <c>POST /v1/leases</c> (node-api.md, Leases).</summary>
public sealed record LeaseRequest(string? App, string? Function, string? Lane, string? Device, long? MemoryBytes, LeaseModel? Model, string? BatchKey);

/// <summary>A pinned native model: <c>{ "id", "sha256" }</c>.</summary>
public sealed record LeaseModel(string? Id, string? Sha256);

/// <summary>Why work waits, with a sentence that an app can show (node-api.md, Scheduling fields).</summary>
public sealed record WaitReason(string Reason, string Detail, DateTime Since, int? Ahead = null);

/// <summary>A device lease for model work that an app runs in its own process.</summary>
public sealed record Lease(
    string Id,
    string App,
    string Function,
    string Lane,
    LeaseModel? Model,
    string? BatchKey,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Device,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WaitReason? Wait,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? YieldBy,
    DateTime ExpiresAt);

public sealed record LeaseBody(Lease Lease);

/// <summary>A request that the broker refuses, with the status and code of the error body.</summary>
public sealed class LeaseException(int status, string code, string message, string? hint = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;
}

/// <summary>
/// Gives apps a device for model work in their own process (node-api.md, Leases; scheduler note, section 4). This is
/// the first policy, until the scheduler (W1.18a) replaces it:
/// <list type="bullet">
/// <item>A CPU lease is granted at once; the CPU is shared.</item>
/// <item>On a graphics adapter, one background or idle lease holds the device at a time. The others wait in order,
/// with the reason <c>lease-held</c>. An interactive lease runs beside it, so a search never waits for a batch.</item>
/// <item>A live lease, or a live session that holds the device (<see cref="HoldLive"/>), runs at once. A granted
/// background or idle lease then yields: it has 5 seconds to release, or it ends. A waiting one waits with the
/// reason <c>live-session</c>.</item>
/// <item>A lease ends 30 seconds after its last renew. A holder renews every 10 seconds.</item>
/// </list>
/// Memory admission, idle detection and fairness between apps come with the scheduler.
/// </summary>
public sealed class LeaseBroker : IDisposable
{
    public static readonly TimeSpan RenewWithin = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan YieldWithin = TimeSpan.FromSeconds(5);

    /// <summary>How long an ended lease can still be read.</summary>
    static readonly TimeSpan KeepEnded = TimeSpan.FromMinutes(1);

    static readonly string[] Lanes = ["live", "interactive", "background", "idle"];
    static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    readonly object _gate = new();
    readonly TimeProvider _time;
    readonly IdleTracker _idle;
    readonly Func<IReadOnlyList<NodeDevice>> _devices;
    readonly List<Entry> _entries = [];
    readonly Dictionary<string, int> _liveHolds = new(StringComparer.Ordinal);

    /// <summary>The changes in the order they were made under the lock, which <see cref="Raise"/> has not delivered.</summary>
    readonly List<Lease> _pending = [];
    bool _raising;
    readonly ITimer _sweeper;

    public LeaseBroker(TimeProvider time, IdleTracker idle, Func<IReadOnlyList<NodeDevice>> devices)
    {
        _time = time;
        _idle = idle;
        _devices = devices;
        _sweeper = time.CreateTimer(_ => Sweep(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Raised outside the lock with the full lease whenever it changes, on one thread at a time and in the order of
    /// the changes. A change made while another thread raises is raised by that thread.
    /// </summary>
    public event Action<Lease>? Changed;

    /// <summary>The leases that have not ended.</summary>
    public int Active
    {
        get
        {
            lock (_gate) return _entries.Count(entry => entry.State != "ended");
        }
    }

    /// <summary>Running and waiting leases in each lane, for <c>/v1/status</c>.</summary>
    public IReadOnlyDictionary<string, (int Running, int Waiting)> CountsByLane()
    {
        lock (_gate)
        {
            return Lanes.ToDictionary(lane => lane, lane => (
                _entries.Count(entry => entry.Lane == lane && entry.State is "granted" or "yielding"),
                _entries.Count(entry => entry.Lane == lane && entry.State == "waiting")));
        }
    }

    /// <summary>True while live work holds the device: a live lease or an open live session (<see cref="HoldLive"/>).</summary>
    public bool LiveOn(string deviceId)
    {
        lock (_gate) return LiveOnLocked(deviceId);
    }

    /// <summary>The app and function of the background or idle lease that holds a graphics adapter, or null.</summary>
    public (string App, string Function)? ExclusiveHolder(string deviceId)
    {
        lock (_gate)
        {
            var holder = _entries.FirstOrDefault(entry => entry.DeviceId == deviceId && Exclusive(entry) && entry.State is "granted" or "yielding");
            return holder is null ? null : (holder.App, holder.Function);
        }
    }

    /// <summary>The leases that have not ended, for <c>/v1/queue</c>.</summary>
    public IReadOnlyList<Lease> Open()
    {
        lock (_gate) return _entries.Where(entry => entry.State != "ended").Select(entry => entry.ToLease()).ToArray();
    }

    public Lease Request(LeaseRequest? request)
    {
        if (request is null) throw Invalid("The body must be a lease request.");
        if (string.IsNullOrWhiteSpace(request.App)) throw Invalid("app is required.", "app");
        if (string.IsNullOrWhiteSpace(request.Function)) throw Invalid("function is required.", "function");
        var lane = request.Lane ?? "background";
        if (!Lanes.Contains(lane)) throw Invalid($"lane must be one of {string.Join(", ", Lanes)}.", "lane");
        if (request.MemoryBytes is < 0) throw Invalid("memoryBytes must not be negative.", "memoryBytes");
        if (request.Model is { } model && (string.IsNullOrWhiteSpace(model.Id) || model.Sha256 is { } sha && !Sha256Pattern.IsMatch(sha)))
            throw Invalid("model needs an id, and its sha256 is 64 lowercase hex.", "model");
        var device = ChooseDevice(request.Device ?? "gpu");

        Lease lease;
        lock (_gate)
        {
            var now = Now;
            var entry = new Entry($"ls_{Guid.NewGuid():N}"[..15], request.App, request.Function, lane, request.Model, request.BatchKey, device.Id, now, _idle.Hold())
            {
                ExpiresAt = now + RenewWithin,
            };
            _entries.Add(entry);
            if (lane == "live") YieldFor(device.Id, now);
            Settle(device.Id, now);
            lease = entry.ToLease();
        }
        Raise();
        return lease;
    }

    public Lease Get(string id)
    {
        Sweep();
        lock (_gate) return Find(id).ToLease();
    }

    public Lease Renew(string id)
    {
        Sweep();
        Lease lease;
        lock (_gate)
        {
            var entry = Find(id);
            if (entry.State == "ended") throw new LeaseException(410, "lease_ended", "The lease ended. Ask for a new one.");
            entry.ExpiresAt = Now + RenewWithin;
            lease = entry.ToLease();
        }
        return lease;
    }

    public Lease Release(string id)
    {
        Lease lease;
        lock (_gate)
        {
            var entry = Find(id);
            var now = Now;
            End(entry, now);
            Settle(entry.DeviceId, now);
            lease = entry.ToLease();
        }
        Raise();
        return lease;
    }

    /// <summary>
    /// Holds a device for an open live session until the result is disposed: background and idle leases on it yield
    /// and wait (node-api.md, Lanes). The sessions of W2.4 use it.
    /// </summary>
    public IDisposable HoldLive(string deviceId)
    {
        lock (_gate)
        {
            _liveHolds[deviceId] = _liveHolds.GetValueOrDefault(deviceId) + 1;
            var now = Now;
            YieldFor(deviceId, now);
            Settle(deviceId, now);
        }
        Raise();
        return new LiveHold(this, deviceId);
    }

    /// <summary>Ends the leases without a renew and the yielding leases past their time, and grants what can run.</summary>
    public void Sweep()
    {
        lock (_gate)
        {
            var now = Now;
            foreach (var entry in _entries.Where(entry => entry.State != "ended").ToArray())
            {
                if (entry.ExpiresAt <= now || entry.State == "yielding" && entry.YieldBy <= now)
                    End(entry, now);
            }
            _entries.RemoveAll(entry => entry.State == "ended" && now - entry.EndedAt >= KeepEnded);
            foreach (var device in _entries.Select(entry => entry.DeviceId).Distinct().ToArray())
                Settle(device, now);
        }
        Raise();
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        lock (_gate)
        {
            foreach (var entry in _entries) entry.Hold.Dispose();
        }
    }

    DateTime Now => _time.GetUtcNow().UtcDateTime;

    NodeDevice ChooseDevice(string device)
    {
        var devices = _devices();
        var kind = device.Split(':')[0];
        if (kind is not ("gpu" or "cpu")) throw Invalid("device must be gpu, cpu, or a device id such as gpu:0.", "device");
        var found = device.Contains(':')
            ? devices.FirstOrDefault(candidate => candidate.Id == device)
            : devices.FirstOrDefault(candidate => candidate.Kind == kind);
        return found ?? throw new LeaseException(503, "function_unavailable",
            $"No usable {(kind == "gpu" ? "graphics adapter" : "device")} '{device}' is available for Minnex Node.",
            kind == "gpu" ? "Run the work on the CPU: ask for a lease with device cpu." : null);
    }

    Entry Find(string id) =>
        _entries.FirstOrDefault(entry => entry.Id == id)
            ?? throw new LeaseException(404, "not_found", $"No lease {id}.");

    static bool Exclusive(Entry entry) => entry.Lane is "background" or "idle";

    bool LiveOnLocked(string deviceId) =>
        _liveHolds.GetValueOrDefault(deviceId) > 0
        || _entries.Any(entry => entry.DeviceId == deviceId && entry.Lane == "live" && entry.State != "ended");

    /// <summary>Asks the granted background and idle leases on a GPU to yield for live work.</summary>
    void YieldFor(string deviceId, DateTime now)
    {
        if (!deviceId.StartsWith("gpu", StringComparison.Ordinal)) return;
        foreach (var entry in _entries.Where(entry => entry.DeviceId == deviceId && entry.State == "granted" && Exclusive(entry)))
        {
            entry.State = "yielding";
            entry.YieldBy = now + YieldWithin;
            _pending.Add(entry.ToLease());
        }
    }

    /// <summary>Grants the waiting leases of a device that can run now, in order, and gives the others their reason.</summary>
    void Settle(string deviceId, DateTime now)
    {
        var onGpu = deviceId.StartsWith("gpu", StringComparison.Ordinal);
        var live = onGpu && LiveOnLocked(deviceId);
        var holder = _entries.FirstOrDefault(entry => entry.DeviceId == deviceId && Exclusive(entry) && entry.State is "granted" or "yielding");
        var ahead = 0;
        foreach (var entry in _entries.Where(entry => entry.DeviceId == deviceId && entry.State == "waiting").ToArray())
        {
            WaitReason? wait = null;
            if (onGpu && Exclusive(entry))
            {
                if (live)
                    wait = new WaitReason("live-session", "An open live session holds the graphics adapter.", entry.WaitingSince(now), ahead);
                else if (holder is not null)
                    wait = new WaitReason("lease-held", $"{holder.App} holds the graphics adapter for {holder.Function}.", entry.WaitingSince(now), ahead);
            }

            if (wait is null)
            {
                entry.State = "granted";
                entry.Wait = null;
                if (onGpu && Exclusive(entry)) holder = entry;
                _pending.Add(entry.ToLease());
                continue;
            }

            ahead++;
            if (entry.Wait?.Reason != wait.Reason || entry.Wait.Ahead != wait.Ahead || entry.Wait.Detail != wait.Detail)
            {
                entry.Wait = wait;
                _pending.Add(entry.ToLease());
            }
        }
    }

    void End(Entry entry, DateTime now)
    {
        if (entry.State == "ended") return;
        entry.State = "ended";
        entry.Wait = null;
        entry.YieldBy = null;
        entry.EndedAt = now;
        entry.Hold.Dispose();
        _pending.Add(entry.ToLease());
    }

    /// <summary>
    /// Delivers the pending changes in order. One thread delivers at a time, so a subscriber never gets an older state
    /// of a lease after a newer one.
    /// </summary>
    void Raise()
    {
        lock (_gate)
        {
            if (_raising) return;
            _raising = true;
        }

        var done = false;
        try
        {
            while (true)
            {
                Lease[] batch;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        _raising = false;
                        done = true;
                        return;
                    }
                    batch = [.. _pending];
                    _pending.Clear();
                }
                foreach (var lease in batch) Changed?.Invoke(lease);
            }
        }
        finally
        {
            if (!done)
            {
                lock (_gate) _raising = false;
            }
        }
    }

    static LeaseException Invalid(string message, string? field = null) =>
        new(400, "invalid_input", field is null ? message : $"{field}: {message}");

    sealed class LiveHold(LeaseBroker broker, string deviceId) : IDisposable
    {
        int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
                lock (broker._gate)
            {
                broker._liveHolds[deviceId]--;
                broker.Settle(deviceId, broker.Now);
            }
            broker.Raise();
        }
    }

    sealed class Entry(string id, string app, string function, string lane, LeaseModel? model, string? batchKey, string deviceId, DateTime createdAt, IDisposable hold)
    {
        public string Id { get; } = id;
        public string App { get; } = app;
        public string Function { get; } = function;
        public string Lane { get; } = lane;
        public string DeviceId { get; } = deviceId;
        public IDisposable Hold { get; } = hold;
        public string State { get; set; } = "waiting";
        public WaitReason? Wait { get; set; }
        public DateTime? YieldBy { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime EndedAt { get; set; }

        public DateTime WaitingSince(DateTime now) => Wait?.Since ?? createdAt;

        public Lease ToLease() => new(
            Id, App, Function, Lane, model, batchKey, State,
            State is "granted" or "yielding" ? DeviceId : null,
            Wait, YieldBy, ExpiresAt);
    }
}
