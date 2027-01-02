using Minnex.Node.Host.Network;

namespace Minnex.Node.Host;

/// <summary>
/// Counts the work that keeps Node running across both listeners via a shared <see cref="WorkAdmissionTracker"/>.
/// Node stops after the idle timeout with nothing held and no inbound network capability enabled.
/// </summary>
public sealed class IdleTracker
{
    readonly WorkAdmissionTracker _work;

    public IdleTracker(TimeProvider time, WorkAdmissionTracker? work = null)
    {
        _work = work ?? new WorkAdmissionTracker(time);
    }

    public WorkAdmissionTracker Work => _work;

    public int Held => _work.Count;

    /// <summary>Holds Node awake until the result is disposed. An open SSE stream or WebSocket holds it for its whole life.</summary>
    public IDisposable Hold() => _work.Track(WorkKind.HttpRequest, out _);

    /// <summary>Tracks a typed work item and outputs its explicit operation identifier.</summary>
    public IDisposable Track(WorkKind kind, out Guid operationId) => _work.Track(kind, out operationId);

    public void Touch() => _work.Touch();

    /// <summary>How long Node has had nothing held; zero while something is held.</summary>
    public TimeSpan IdleFor() => _work.IdleFor();
}

/// <summary>Stops the host when <see cref="IdleTracker"/> reports the idle timeout and all inbound capabilities are off.</summary>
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
