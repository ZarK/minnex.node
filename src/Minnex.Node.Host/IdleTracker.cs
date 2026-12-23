using Minnex.Node.Host.Network;

namespace Minnex.Node.Host;

/// <summary>
/// Counts the work that keeps Node running: requests now, and jobs, leases, and sessions later.
/// Node stops after the idle timeout with nothing held (node-api.md, Transport).
/// </summary>
public sealed class IdleTracker(TimeProvider time)
{
    int _held;
    long _lastTicks = time.GetUtcNow().UtcTicks;

    public int Held => Volatile.Read(ref _held);

    /// <summary>Holds Node awake until the result is disposed. An open SSE stream or WebSocket holds it for its whole life.</summary>
    public IDisposable Hold()
    {
        Interlocked.Increment(ref _held);
        Touch();
        return new Release(this);
    }

    public void Touch() => Interlocked.Exchange(ref _lastTicks, time.GetUtcNow().UtcTicks);

    /// <summary>How long Node has had nothing held; zero while something is held.</summary>
    public TimeSpan IdleFor() =>
        Held > 0 ? TimeSpan.Zero : time.GetUtcNow() - new DateTimeOffset(Interlocked.Read(ref _lastTicks), TimeSpan.Zero);

    sealed class Release(IdleTracker tracker) : IDisposable
    {
        int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            tracker.Touch();
            Interlocked.Decrement(ref tracker._held);
        }
    }
}

/// <summary>Stops the host when <see cref="IdleTracker"/> reports the idle timeout and network sharing/remote compute are off.</summary>
public sealed class IdleWatcher(
    IdleTracker tracker,
    NodeOptions options,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<IdleWatcher> logger,
    NetworkGatewayService? gateway = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.IdleTimeout <= TimeSpan.Zero) return;
        var interval = TimeSpan.FromTicks(Math.Clamp(options.IdleTimeout.Ticks / 10, TimeSpan.FromMilliseconds(100).Ticks, TimeSpan.FromSeconds(30).Ticks));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, time, stoppingToken);
                if (gateway?.KeepsResident == true)
                {
                    tracker.Touch();
                    continue;
                }
                if (tracker.IdleFor() >= options.IdleTimeout)
                {
                    logger.LogInformation("No requests for {Timeout}; Minnex Node stops.", options.IdleTimeout);
                    lifetime.StopApplication();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
