namespace Minnex.Node.Host;

/// <summary>
/// The drain of node-api.md: when a newer copy takes over, the service launcher (W1.17) sends <c>POST /v1/drain</c>.
/// Node then gives up its single-instance lock, so the newer copy can start, and never writes the app record again,
/// which then belongs to the newer copy. It refuses new work with 503 <c>draining</c>, serves what it holds (requests,
/// streams, leases), and stops when nothing is held, or after the drain time.
/// </summary>
public sealed class NodeDrain(TimeProvider time, IdleTracker tracker, Action releaseInstance)
{
    readonly object _gate = new();
    DateTimeOffset? _since;
    int _workPauseCount;

    public bool Draining
    {
        get { lock (_gate) return _since is not null; }
    }

    /// <summary>True when either terminal drain has started or new work admission is temporarily paused during update staging.</summary>
    public bool RefusingNewWork
    {
        get { lock (_gate) return _since is not null || _workPauseCount > 0; }
    }

    public DateTimeOffset? Since
    {
        get { lock (_gate) return _since; }
    }

    /// <summary>
    /// Temporarily pauses new work admission (503 <c>draining</c>) without releasing the single-instance lock
    /// or arming <see cref="DrainWatcher"/> shutdown, so pre-update snapshotting/staging can fail cleanly
    /// (e.g. 507 insufficient disk space) while leaving the live Node healthy and serving.
    /// </summary>
    public IDisposable PauseNewWork()
    {
        lock (_gate) _workPauseCount++;
        return new PauseRelease(this);
    }

    void ResumePausedWork()
    {
        lock (_gate)
        {
            if (_workPauseCount > 0) _workPauseCount--;
        }
    }

    sealed class PauseRelease(NodeDrain owner) : IDisposable
    {
        int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ResumePausedWork();
        }
    }

    /// <summary>Starts the drain. A second call changes nothing. Returns the work that Node still holds, without the caller.</summary>
    public int Start()
    {
        var first = false;
        lock (_gate)
        {
            if (_since is null)
            {
                _since = time.GetUtcNow();
                first = true;
            }
        }
        if (first) releaseInstance();
        // The drain request itself is held while it runs.
        return Math.Max(0, tracker.Held - 1);
    }

    /// <summary>
    /// The requests that Node serves while it drains: health and status, the drain itself, and the leases that it gave
    /// out (read, renew, release, events). Every other request is new work.
    /// </summary>
    public static bool AllowedWhileDraining(string method, string path)
    {
        if (HttpMethods.IsGet(method) && (path == "/health" || path == "/v1/status")) return true;
        if (HttpMethods.IsPost(method) && path == "/v1/drain") return true;
        if (!path.StartsWith("/v1/leases/", StringComparison.Ordinal)) return false;
        var rest = path["/v1/leases/".Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return HttpMethods.IsGet(method) || HttpMethods.IsDelete(method);
        var tail = rest[(slash + 1)..];
        return (tail == "renew" && HttpMethods.IsPost(method)) || (tail == "events" && HttpMethods.IsGet(method));
    }
}

/// <summary>Stops the host when a drain has nothing held any more, or when the drain time is over.</summary>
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
