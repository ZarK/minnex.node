using System.Collections.Concurrent;
using System.Diagnostics;

namespace Minnex.Node.Host;

/// <summary>Category of tracked active work across both private and gateway listeners (Spec §9.1).</summary>
public enum WorkKind
{
    HttpRequest,
    ComputeJob,
    GatewayStream,
    BackgroundWrite,
}

/// <summary>Structured outcome of waiting for active work to drain before snapshotting or binary swap.</summary>
public sealed record DrainWaitResult(
    bool Drained,
    bool TimedOut,
    int RemainingCount,
    IReadOnlyList<string> ActiveKinds);

/// <summary>
/// Shared work-admission tracker across BOTH <see cref="NodeHost"/> (private pipe/socket) and
/// <see cref="Network.GatewayServer"/> (HTTPS network gateway). Tracks every real unit of active work
/// by explicit <see cref="Guid"/> identity so drain checks never rely on a <c>Held &lt;= 1</c> heuristic.
/// </summary>
public sealed class WorkAdmissionTracker(TimeProvider time)
{
    public const string OperationIdItemKey = "Minnex.WorkOperationId";

    readonly ConcurrentDictionary<Guid, WorkKind> _active = new();
    long _lastTicks = time.GetUtcNow().UtcTicks;

    public int Count => _active.Count;

    public void Touch() => Interlocked.Exchange(ref _lastTicks, time.GetUtcNow().UtcTicks);

    public TimeSpan IdleFor() =>
        _active.IsEmpty ? time.GetUtcNow() - new DateTimeOffset(Interlocked.Read(ref _lastTicks), TimeSpan.Zero) : TimeSpan.Zero;

    public IDisposable Track(WorkKind kind, out Guid operationId)
    {
        operationId = Guid.NewGuid();
        return Track(kind, operationId);
    }

    public IDisposable Track(WorkKind kind, Guid operationId)
    {
        _active[operationId] = kind;
        Touch();
        return new Release(this, operationId);
    }

    public int CountExcluding(Guid? excludedOperationId)
    {
        if (excludedOperationId is null) return _active.Count;
        var count = 0;
        foreach (var kv in _active)
        {
            if (kv.Key != excludedOperationId.Value) count++;
        }
        return count;
    }

    public (int Count, IReadOnlyList<string> ActiveKinds) SnapshotExcluding(IReadOnlyCollection<Guid>? excludedOperationIds)
    {
        var count = 0;
        HashSet<string>? kinds = null;
        foreach (var kv in _active)
        {
            if (excludedOperationIds is not null && excludedOperationIds.Contains(kv.Key))
                continue;
            count++;
            kinds ??= new HashSet<string>(StringComparer.Ordinal);
            kinds.Add(kv.Value.ToString());
        }
        return (count, kinds is null ? [] : kinds.Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for all tracked work except <paramref name="excludedOperationIds"/>
    /// to finish, returning an explicit <see cref="DrainWaitResult"/> (never silently continuing on timeout).
    /// </summary>
    public async Task<DrainWaitResult> WaitForDrainAsync(
        TimeSpan timeout,
        IReadOnlyCollection<Guid>? excludedOperationIds = null,
        CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var (remaining, kinds) = SnapshotExcluding(excludedOperationIds);
            if (remaining == 0)
                return new DrainWaitResult(Drained: true, TimedOut: false, RemainingCount: 0, ActiveKinds: []);

            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed >= timeout)
                return new DrainWaitResult(Drained: false, TimedOut: true, RemainingCount: remaining, ActiveKinds: kinds);

            var remainingWait = timeout - elapsed;
            var step = remainingWait < TimeSpan.FromMilliseconds(25) ? remainingWait : TimeSpan.FromMilliseconds(25);
            if (step > TimeSpan.Zero)
                await Task.Delay(step, ct).ConfigureAwait(false);
        }
    }

    public Task<DrainWaitResult> WaitForDrainAsync(TimeSpan timeout, Guid? excludedOperationId, CancellationToken ct = default) =>
        WaitForDrainAsync(timeout, excludedOperationId is { } id ? [id] : null, ct);

    sealed class Release(WorkAdmissionTracker owner, Guid operationId) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            owner.Touch();
            owner._active.TryRemove(operationId, out _);
        }
    }
}

/// <summary>
/// Unified drain and handover coordinator shared across both private and gateway listeners (Spec §9.1).
/// Tracks explicit handover coordinator leases so <see cref="DrainWatcher"/> never stops the host prematurely
/// while update staging or supervisor launch is still running.
/// </summary>
public sealed class NodeDrain
{
    readonly TimeProvider _time;
    readonly WorkAdmissionTracker _work;
    readonly Action _releaseInstance;
    readonly object _gate = new();
    DateTimeOffset? _since;
    int _workPauseCount;
    int _handoverCoordinatorCount;

    public NodeDrain(TimeProvider time, IdleTracker tracker, Action releaseInstance)
        : this(time, tracker.Work, releaseInstance)
    {
    }

    public NodeDrain(TimeProvider time, WorkAdmissionTracker work, Action releaseInstance)
    {
        _time = time;
        _work = work;
        _releaseInstance = releaseInstance;
    }

    public WorkAdmissionTracker Work => _work;

    public bool Draining
    {
        get { lock (_gate) return _since is not null; }
    }

    /// <summary>True when either terminal drain has started or new work admission is temporarily paused during update staging.</summary>
    public bool RefusingNewWork
    {
        get { lock (_gate) return _since is not null || _workPauseCount > 0; }
    }

    public bool HasActiveHandoverCoordinator
    {
        get { lock (_gate) return _handoverCoordinatorCount > 0; }
    }

    public DateTimeOffset? Since
    {
        get { lock (_gate) return _since; }
    }

    /// <summary>
    /// Temporarily pauses new work admission (503 <c>draining</c>) on BOTH private and gateway listeners
    /// without releasing the single-instance lock or arming <see cref="DrainWatcher"/> shutdown, so
    /// pre-update drain timeout / snapshotting / staging failures leave the live Node healthy and serving.
    /// </summary>
    public IDisposable PauseNewWork()
    {
        lock (_gate) _workPauseCount++;
        return new CounterRelease(() =>
        {
            lock (_gate)
            {
                if (_workPauseCount > 0) _workPauseCount--;
            }
        });
    }

    /// <summary>
    /// Holds a handover coordinator lease while staging/snapshotting/launching the external upgrade supervisor
    /// so <see cref="DrainWatcher"/> never terminates the process before the coordinator finishes cleanly.
    /// </summary>
    public IDisposable AcquireHandoverCoordinator(out Guid coordinatorOperationId)
    {
        var workHandle = _work.Track(WorkKind.BackgroundWrite, out coordinatorOperationId);
        lock (_gate) _handoverCoordinatorCount++;
        return new CounterRelease(() =>
        {
            lock (_gate)
            {
                if (_handoverCoordinatorCount > 0) _handoverCoordinatorCount--;
            }
            workHandle.Dispose();
        });
    }

    /// <summary>Starts terminal drain. A second call changes nothing. Returns non-excluded held work count.</summary>
    public int Start(Guid? excludedOperationId = null)
    {
        var first = false;
        lock (_gate)
        {
            if (_since is null)
            {
                _since = _time.GetUtcNow();
                first = true;
            }
        }
        if (first) _releaseInstance();
        return _work.CountExcluding(excludedOperationId);
    }

    /// <summary>
    /// Requests allowed while draining across both private and gateway listeners: health and status
    /// (<c>/health</c>, <c>/node/health</c>, <c>/v1/status</c>, <c>/node/v1/status</c>), <c>POST /v1/drain</c>,
    /// and existing lease lifecycle operations (<c>/v1/leases/{id}</c>). Everything else is refused with <c>503 draining</c>.
    /// </summary>
    public static bool AllowedWhileDraining(string method, string path)
    {
        if (HttpMethods.IsGet(method)
            && (path == "/health" || path == "/v1/status" || path == "/node/health" || path == "/node/v1/status"))
        {
            return true;
        }
        if (HttpMethods.IsPost(method) && path == "/v1/drain") return true;
        if (!path.StartsWith("/v1/leases/", StringComparison.Ordinal)) return false;
        var rest = path["/v1/leases/".Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return HttpMethods.IsGet(method) || HttpMethods.IsDelete(method);
        var tail = rest[(slash + 1)..];
        return (tail == "renew" && HttpMethods.IsPost(method)) || (tail == "events" && HttpMethods.IsGet(method));
    }

    sealed class CounterRelease(Action onRelease) : IDisposable
    {
        int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onRelease();
        }
    }
}

/// <summary>Stops the host when a drain has nothing held any more (and no active handover coordinator), or when the drain time is over.</summary>
public sealed class DrainWatcher(
    NodeDrain drain,
    IdleTracker tracker,
    NodeOptions options,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<DrainWatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), time, stoppingToken);
                if (drain.Since is not { } since) continue;
                if (drain.HasActiveHandoverCoordinator) continue;
                if (tracker.Held == 0)
                {
                    logger.LogInformation("Minnex Node drained: nothing is held; it stops.");
                    lifetime.StopApplication();
                    return;
                }
                if (time.GetUtcNow() - since >= options.DrainTimeout)
                {
                    logger.LogInformation("Minnex Node stops after the drain time of {Timeout} with {Held} held.", options.DrainTimeout, tracker.Held);
                    lifetime.StopApplication();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
