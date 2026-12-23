using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

public enum ModelWorkKind
{
    /// <summary>Work a stage submits. It waits its turn.</summary>
    Background,

    /// <summary>Work a person waits on, such as a search query. It never waits behind background work.</summary>
    Interactive,

    /// <summary>
    /// Bounded work that a stage needs once before it can take its first item, such as the text side
    /// of the image readings. It runs ahead of every waiting background request, one at a time.
    /// </summary>
    Preparation,

    /// <summary>
    /// Work of an open live session (voice or vision), the live lane of Node. It runs before interactive work, and
    /// while it waits or runs, or while a live session holds the lane (<see cref="ModelLane.HoldLive"/>), the lane
    /// starts no new background or preparation work.
    /// </summary>
    Live,
}

/// <summary>
/// Where a model request stands in its lane. <paramref name="Priority"/> orders background work,
/// lower first, like stage priorities. <paramref name="Source"/> names who asked, for example a
/// stage id; the lane's status shows it.
/// </summary>
public readonly record struct ModelWorkPriority(ModelWorkKind Kind, int Priority, string Source)
{
    public static ModelWorkPriority Live(string source) => new(ModelWorkKind.Live, 0, source);

    public static ModelWorkPriority Interactive(string source) => new(ModelWorkKind.Interactive, 0, source);

    public static ModelWorkPriority Background(string source, int priority) => new(ModelWorkKind.Background, priority, source);

    public static ModelWorkPriority Preparation(string source) => new(ModelWorkKind.Preparation, int.MinValue, source);
}

/// <summary>A session could not be created on the lane's device; the work may run on another one.</summary>
public class ModelSessionException : Exception
{
    public ModelSessionException(string message)
            : base(message)
    {
    }

    public ModelSessionException(string message, Exception innerException)
            : base(message, innerException)
    {
    }
}

public sealed record ModelLaneStatus(
        string Device,
        int PendingBackground,
        int PendingInteractive,
        string? RunningBackground,
        IReadOnlyList<string> LoadedSessions,
        long CompletedRuns,
        IReadOnlyList<ModelRunTotals>? Runs = null,
        int PendingLive = 0,
        int LiveHolds = 0,
        long DeviceLosses = 0);

/// <summary>
/// What a lane's runs of one model file took since the lane started: how many, how long they waited in the queue,
/// how long they waited for the device's run gate, and how long they held it (the inference and the reading of its
/// outputs in the caller's run callback). <see cref="LongestRunMilliseconds"/> is the longest single run: on Windows the
/// operating system resets a graphics adapter whose work takes about 2 seconds without an answer.
/// </summary>
public sealed record ModelRunTotals(string ModelPath, long Runs, double QueuedMilliseconds, double GateWaitMilliseconds, double RunMilliseconds)
{
    public double LongestRunMilliseconds { get; init; }
}

/// <summary>
/// One queue of model work per device. Stages submit batches; the lane runs one background batch at
/// a time, in priority order, and one interactive or live request beside it, so a search never waits for a
/// batch. Live work (an open voice or vision session) goes before interactive work, and while it waits or runs, or
/// while a session holds the lane (<see cref="HoldLive"/>), no new background batch starts. Preparation work runs before every background batch. A background request that work of a
/// better priority passed over <see cref="MaxPassOvers"/> times runs next, so no stage starves
/// another; while the lane is always busy, the image batches of the readings (the better priority)
/// still run first, and the face batches get their turns between them.
///
/// The lane keeps one ONNX Runtime session per model file while it has work, and closes a session
/// that no request used for the idle timeout. A session is created as soon as the first request for
/// its model file is queued, beside the work the lane runs, so the first batches of several models
/// do not wait for each other's session. Callers prepare their inputs before they submit and read
/// the outputs in the run callback; the lane thread does only the inference.
/// </summary>
public sealed class ModelLane : IDisposable
{
    /// <summary>How many requests of a better priority may run before a waiting background request.</summary>
    public const int MaxPassOvers = 3;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private readonly object gate = new();
    private readonly List<LaneRequest> background = new();
    private readonly List<LaneRequest> interactive = new();
    private readonly List<LaneRequest> live = new();
    private readonly Dictionary<string, SessionEntry> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, InferenceSession> createSession;
    private readonly TimeSpan idleTimeout;
    private readonly Func<DateTime> utcNow;
    private readonly Thread[] backgroundThreads;
    private readonly Thread interactiveThread;
    private long sequence;
    private long completedRuns;
    private readonly List<string> runningBackground = new();
    private readonly Dictionary<string, (long Runs, long Queued, long GateWait, long Run, long Longest)> runTotals = new(StringComparer.OrdinalIgnoreCase);
    private int liveHolds;
    private int liveRunning;
    private long deviceLosses;
    private bool disposed;

    /// <param name="createSession">Creates the session for a model file on this lane's device.</param>
    /// <param name="backgroundWorkers">
    /// Background requests that run at once, each on a thread of its own and in the lane's order. A session serves
    /// several runs at once, so the device works on the next batch while a thread prepares or reads back another.
    /// </param>
    public ModelLane(ModelDevice device, Func<string, InferenceSession> createSession, TimeSpan idleTimeout, Func<DateTime>? utcNow = null, int backgroundWorkers = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(backgroundWorkers, 1);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(createSession);
        Device = device;
        this.createSession = createSession;
        this.idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : TimeSpan.FromMinutes(5);
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        // A graphics lane's thread records every dispatch of an inference for the device. While an
        // import keeps every core busy decoding, a thread of normal priority waits its turn for each
        // of them and the device idles, so the graphics lane's threads come first.
        var priority = device.IsGpu ? ThreadPriority.AboveNormal : ThreadPriority.Normal;
        backgroundThreads = Enumerable.Range(0, backgroundWorkers)
                .Select(index => new Thread(BackgroundLoop) { IsBackground = true, Name = $"minnex-model-{device.Key}-background-{index}", Priority = priority })
                .ToArray();
        interactiveThread = new Thread(InteractiveLoop) { IsBackground = true, Name = $"minnex-model-{device.Key}-interactive", Priority = priority };
        foreach (var thread in backgroundThreads)
        {
            thread.Start();
        }

        interactiveThread.Start();
    }

    public ModelDevice Device { get; }

    /// <summary>
    /// Runs <paramref name="run"/> with the session of <paramref name="modelPath"/> on a lane thread.
    /// A cancelled request that waits leaves the queue; a running one is terminated through its run
    /// options. A session that cannot be created fails the request with
    /// <see cref="ModelSessionException"/>.
    /// </summary>
    public Task<T> Submit<T>(
            string modelPath,
            ModelWorkPriority priority,
            Func<InferenceSession, RunOptions, T> run,
            CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(run);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new LaneRequest(
                Path.GetFullPath(modelPath),
                priority,
                cancellationToken,
                (session, options) => completion.TrySetResult(run(session, options)),
                exception => completion.TrySetException(exception),
                () => completion.TrySetCanceled(cancellationToken));

        // The session starts before the request is queued: a worker that took the request and saw it fail must not find
        // the session's creation still to come.
        PrepareSession(request.ModelPath);

        // Registered before the request is queued. A cancellation after the check below finds the
        // request in the queue, because the callback takes the same lock.
        request.Registration = cancellationToken.Register(() => Cancel(request));
        lock (gate)
        {
            if (disposed)
            {
                request.Registration.Dispose();
                throw new ObjectDisposedException(nameof(ModelLane));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                request.Registration.Dispose();
                return Task.FromCanceled<T>(cancellationToken);
            }

            request.Sequence = sequence++;
            (priority.Kind switch
            {
                ModelWorkKind.Live => live,
                ModelWorkKind.Interactive => interactive,
                _ => background,
            }).Add(request);
            Monitor.PulseAll(gate);
        }

        return completion.Task;
    }

    public ModelLaneStatus Status()
    {
        lock (gate)
        {
            return new ModelLaneStatus(
                    Device.Key,
                    background.Count,
                    interactive.Count,
                    runningBackground.Count == 0 ? null : string.Join(", ", runningBackground),
                    sessions.Values.Where(entry => entry.Session is not null).Select(entry => entry.Path).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    Interlocked.Read(ref completedRuns),
                    runTotals.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(pair => new ModelRunTotals(pair.Key, pair.Value.Runs, Milliseconds(pair.Value.Queued), Milliseconds(pair.Value.GateWait), Milliseconds(pair.Value.Run)) { LongestRunMilliseconds = Milliseconds(pair.Value.Longest) })
                            .ToArray(),
                    live.Count,
                    liveHolds,
                    Interlocked.Read(ref deviceLosses));
        }
    }

    /// <summary>
    /// Holds the lane for an open live session until the result is disposed: the lane starts no new background or
    /// preparation work meanwhile (the batch that runs finishes). Live and interactive work still run.
    /// </summary>
    public IDisposable HoldLive()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            liveHolds++;
        }

        return new LiveHold(this);
    }

    /// <summary>True while live work waits or runs, or a live session holds the lane. The caller holds the gate.</summary>
    private bool LiveHeld => liveHolds > 0 || live.Count > 0 || liveRunning > 0;

    private static double Milliseconds(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 1);

    /// <summary>Closes the sessions that no request used for the idle timeout.</summary>
    public void CloseIdleSessions()
    {
        List<SessionEntry> closing;
        lock (gate)
        {
            var now = utcNow();
            closing = sessions.Values
                    .Where(entry => entry.InUse == 0 && entry.Session is not null && now - entry.LastUsedUtc >= idleTimeout)
                    .ToList();
            foreach (var entry in closing)
            {
                sessions.Remove(entry.Path);
            }
        }

        foreach (var entry in closing)
        {
            ModelSessions.Close(Device, entry.Session!);
        }
    }

    public void Dispose()
    {
        List<LaneRequest> abandoned;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            abandoned = background.Concat(interactive).Concat(live).ToList();
            background.Clear();
            interactive.Clear();
            live.Clear();
            Monitor.PulseAll(gate);
        }

        foreach (var request in abandoned)
        {
            request.Complete(() => request.Fail(new ObjectDisposedException(nameof(ModelLane))));
            request.Registration.Dispose();
        }

        foreach (var thread in backgroundThreads)
        {
            thread.Join();
        }

        interactiveThread.Join();
        lock (gate)
        {
            foreach (var entry in sessions.Values)
            {
                if (entry.Session is not null)
                {
                    ModelSessions.Close(Device, entry.Session);
                }
            }

            sessions.Clear();
        }
    }

    /// <summary>
    /// The next background request: preparation work, oldest first; else one that was passed over
    /// <see cref="MaxPassOvers"/> times, oldest first; otherwise the best priority, oldest first. Every
    /// waiting request of a worse priority than the one that runs is passed over. A request that runs
    /// because it was passed over is its priority's turn: the other requests of that priority wait
    /// for the next <see cref="MaxPassOvers"/> runs of better work, so a lane that is always busy
    /// runs one batch of worse work between every few batches of better work. Preparation work is
    /// bounded, so the requests it passes over run as soon as it is done.
    /// </summary>
    private LaneRequest TakeBackground()
    {
        LaneRequest? next = null;
        var aged = false;
        foreach (var request in background)
        {
            if (request.Priority.Kind == ModelWorkKind.Preparation && (next is null || request.Sequence < next.Sequence))
            {
                next = request;
            }
        }

        if (next is null)
        {
            foreach (var request in background)
            {
                if (request.PassOvers >= MaxPassOvers && (next is null || request.Sequence < next.Sequence))
                {
                    next = request;
                    aged = true;
                }
            }
        }

        if (next is null)
        {
            foreach (var request in background)
            {
                if (next is null
                        || request.Priority.Priority < next.Priority.Priority
                        || (request.Priority.Priority == next.Priority.Priority && request.Sequence < next.Sequence))
                {
                    next = request;
                }
            }
        }

        background.Remove(next!);
        foreach (var request in background)
        {
            if (next!.Priority.Kind == ModelWorkKind.Preparation || next.Priority.Priority < request.Priority.Priority)
            {
                request.PassOvers++;
            }
            else if (aged && request.Priority.Kind == next.Priority.Kind && request.Priority.Priority == next.Priority.Priority)
            {
                request.PassOvers = 0;
            }
        }

        return next!;
    }

    private void BackgroundLoop()
    {
        var lastSweep = utcNow();
        while (true)
        {
            LaneRequest? request = null;
            lock (gate)
            {
                while (!disposed && (background.Count == 0 || LiveHeld) && utcNow() - lastSweep < SweepInterval)
                {
                    Monitor.Wait(gate, SweepInterval);
                }

                if (disposed)
                {
                    return;
                }

                if (background.Count > 0 && !LiveHeld)
                {
                    request = TakeBackground();
                    runningBackground.Add(request.Priority.Source);
                }
            }

            if (request is not null)
            {
                Execute(request);
                lock (gate)
                {
                    runningBackground.Remove(request.Priority.Source);
                }
            }

            if (utcNow() - lastSweep >= SweepInterval)
            {
                lastSweep = utcNow();
                CloseIdleSessions();
            }
        }
    }

    private void InteractiveLoop()
    {
        while (true)
        {
            LaneRequest request;
            bool isLive;
            lock (gate)
            {
                while (!disposed && live.Count == 0 && interactive.Count == 0)
                {
                    Monitor.Wait(gate);
                }

                if (disposed)
                {
                    return;
                }

                // Live work first: an open session does not wait behind a search.
                var queue = live.Count > 0 ? live : interactive;
                isLive = queue == live;
                request = queue[0];
                queue.RemoveAt(0);
                if (isLive)
                {
                    liveRunning++;
                }
            }

            try
            {
                Execute(request);
            }
            finally
            {
                if (isLive)
                {
                    lock (gate)
                    {
                        liveRunning--;
                        Monitor.PulseAll(gate);
                    }
                }
            }
        }
    }

    private void Execute(LaneRequest request)
    {
        if (!request.Start())
        {
            request.Registration.Dispose();
            return;
        }

        try
        {
            // A run that fails because the graphics device was lost is run again once, on a session made again; a second loss
            // fails the request with ModelDeviceLostException, and the caller moves the work to the CPU.
            for (var attempt = 0; ; attempt++)
            {
                SessionEntry entry;
                try
                {
                    entry = AcquireSession(request.ModelPath);
                }
                catch (Exception ex) when (ModelDeviceLoss.Is(ex))
                {
                    // The device was lost while the session was made: the same as a loss while it ran.
                    DiscardSessions(null, ex);
                    ModelDeviceLoss.Log($"Model lane {Device.Name}: the device was lost while a session for {Path.GetFileName(request.ModelPath)} was made; {(attempt > 0 ? "giving up" : "trying again")}.");
                    if (attempt > 0)
                    {
                        var lost = $"The {Device.Name} device was lost again while a session for {Path.GetFileName(request.ModelPath)} was made: {ex.Message}";
                        request.Complete(() => request.Fail(new ModelDeviceLostException(lost, ex)));
                        return;
                    }

                    continue;
                }
                catch (Exception ex)
                {
                    var message = $"No session for {Path.GetFileName(request.ModelPath)} on {Device.Name}: {ex.Message}";
                    request.Complete(() => request.Fail(new ModelSessionException(message, ex)));
                    return;
                }

                using var options = new RunOptions();
                try
                {
                    if (!request.Attach(options))
                    {
                        request.Complete(request.Cancelled);
                        return;
                    }

                    RunOnSession(request, entry, options);
                    return;
                }
                catch (Exception) when (request.CancellationToken.IsCancellationRequested)
                {
                    request.Complete(request.Cancelled);
                    return;
                }
                catch (Exception ex) when (ModelDeviceLoss.Is(ex))
                {
                    DiscardSessions(entry, ex);
                    ModelDeviceLoss.Log($"Model lane {Device.Name}: the device was lost while {Path.GetFileName(request.ModelPath)} ran for {request.Priority.Source}; {(attempt > 0 ? "the new session was lost too" : "making a new session")}.");
                    if (attempt > 0)
                    {
                        var message = $"The {Device.Name} device was lost again while {Path.GetFileName(request.ModelPath)} ran on a new session: {ex.Message}";
                        request.Complete(() => request.Fail(new ModelDeviceLostException(message, ex)));
                        return;
                    }
                }
                catch (Exception ex)
                {
                    request.Complete(() => request.Fail(ex));
                    return;
                }
                finally
                {
                    request.Detach();
                    ReleaseSession(entry);
                }
            }
        }
        finally
        {
            request.Registration.Dispose();
        }
    }

    private void RunOnSession(LaneRequest request, SessionEntry entry, RunOptions options)
    {
        if (DebugDeviceLoss.Due(Device))
        {
            throw new InvalidOperationException(DebugDeviceLoss.Error);
        }

        DebugDeviceLoss.RemoveIfDue(Device);

        // Every session on the process's WebGPU device runs under its one gate; another graphics
        // session (Core ML) runs one inference at a time.
        var gate = ModelSessions.RunGate(Device) ?? (Device.IsGpu ? entry.RunGate : null);
        var waiting = Stopwatch.GetTimestamp();
        long running;
        if (gate is not null)
        {
            lock (gate)
            {
                running = Stopwatch.GetTimestamp();
                request.Run(entry.Session!, options);
            }
        }
        else
        {
            running = waiting;
            request.Run(entry.Session!, options);
        }

        var done = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref completedRuns);
        lock (this.gate)
        {
            var totals = runTotals.GetValueOrDefault(request.ModelPath);
            runTotals[request.ModelPath] = (totals.Runs + 1, totals.Queued + (waiting - request.Enqueued), totals.GateWait + (running - waiting), totals.Run + (done - running), Math.Max(totals.Longest, done - running));
        }
    }

    /// <summary>
    /// The device was lost under <paramref name="failed"/>: every session of the lane is broken with it. They leave the lane
    /// now, and are closed once no request runs on them, so the next request makes a new session. A session that another
    /// request already replaced is not discarded again. A loss while a session was made (<paramref name="failed"/> is null)
    /// discards every session of the lane.
    /// </summary>
    private void DiscardSessions(SessionEntry? failed, Exception cause)
    {
        // The plugin keeps the lost device for new sessions too: it starts again once the broken sessions are closed. A
        // loss while a session was made marks it, as does a loss on a session that is open on the device.
        if (Device.Kind == ModelDeviceKind.WebGpu && (failed is null || ModelSessions.IsOnWebGpu(failed.Session)))
        {
            WebGpuProvider.MarkLost(cause.Message);
        }

        List<SessionEntry> idle;
        lock (gate)
        {
            if (failed is { Discarded: true })
            {
                return;
            }

            Interlocked.Increment(ref deviceLosses);
            var entries = sessions.Values.ToList();
            if (failed is not null && !entries.Contains(failed))
            {
                entries.Add(failed);
            }

            foreach (var entry in entries)
            {
                entry.Discarded = true;
            }

            sessions.Clear();
            idle = entries.Where(entry => entry.InUse == 0 && entry.Session is not null).ToList();
            foreach (var entry in idle)
            {
                entry.ClosedByDiscard = true;
            }
        }

        foreach (var entry in idle)
        {
            CloseBroken(entry);
        }
    }

    private void CloseOrphan(InferenceSession session)
    {
        try
        {
            ModelSessions.Close(Device, session);
        }
        catch (Exception)
        {
            // A session on a lost device may not close cleanly; it is gone either way.
        }
    }

    private void CloseBroken(SessionEntry entry)
    {
        var session = entry.Session;
        entry.Session = null;
        if (session is null)
        {
            return;
        }

        try
        {
            ModelSessions.Close(Device, session);
        }
        catch (Exception)
        {
            // A session on a lost device may not close cleanly; it is gone either way.
        }
    }

    /// <summary>
    /// Starts creating the session of <paramref name="modelPath"/> on a pool thread when the lane has
    /// none and none is being created. The request that needs it waits for it in
    /// <see cref="AcquireSession"/>; a creation that fails leaves no session, and the request's own
    /// attempt reports the failure.
    /// </summary>
    public void PrepareSession(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        modelPath = Path.GetFullPath(modelPath);
        SessionEntry? entry;
        lock (gate)
        {
            if (disposed || sessions.ContainsKey(modelPath))
            {
                return;
            }

            entry = new SessionEntry(modelPath);
            sessions[modelPath] = entry;
            entry.InUse++;
        }

        _ = Task.Run(() =>
        {
            try
            {
                lock (entry.CreateGate)
                {
                    entry.Session ??= createSession(modelPath);
                }
            }
            catch (Exception)
            {
                // The request that needs the session creates it again and fails with the reason.
            }
            finally
            {
                InferenceSession? orphan = null;
                lock (gate)
                {
                    entry.InUse--;
                    entry.LastUsedUtc = utcNow();
                    if (entry.Session is null && entry.InUse == 0 && sessions.TryGetValue(modelPath, out var current) && current == entry)
                    {
                        sessions.Remove(modelPath);
                    }

                    if (entry.Discarded && entry.InUse == 0 && !entry.ClosedByDiscard)
                    {
                        // The device was lost while this session was created: it is broken, and no request will use it.
                        entry.ClosedByDiscard = true;
                        orphan = entry.Session;
                        entry.Session = null;
                    }
                    else if (disposed && !sessions.ContainsKey(modelPath))
                    {
                        // The lane closed its sessions while this one was created.
                        orphan = entry.Session;
                        entry.Session = null;
                    }
                }

                if (orphan is not null)
                {
                    // Through the device's gate, as every close of a graphics session: the WebGPU device is not safe for
                    // a close beside a run.
                    CloseOrphan(orphan);
                }
            }
        });
    }

    private SessionEntry AcquireSession(string modelPath)
    {
        SessionEntry? entry;
        lock (gate)
        {
            if (!sessions.TryGetValue(modelPath, out entry))
            {
                entry = new SessionEntry(modelPath);
                sessions[modelPath] = entry;
            }

            entry.InUse++;
        }

        try
        {
            // One thread creates the session; another request for the same file waits for it.
            lock (entry.CreateGate)
            {
                entry.Session ??= createSession(modelPath);
            }

            return entry;
        }
        catch
        {
            lock (gate)
            {
                entry.InUse--;
                if (entry.Session is null && entry.InUse == 0)
                {
                    sessions.Remove(modelPath);
                }
            }

            throw;
        }
    }

    private void ReleaseSession(SessionEntry entry)
    {
        bool close;
        lock (gate)
        {
            entry.InUse--;
            entry.LastUsedUtc = utcNow();
            close = entry.Discarded && entry.InUse == 0 && !entry.ClosedByDiscard && entry.Session is not null;
            if (close)
            {
                entry.ClosedByDiscard = true;
            }
        }

        if (close)
        {
            CloseBroken(entry);
        }
    }

    private void Cancel(LaneRequest request)
    {
        bool removed;
        lock (gate)
        {
            removed = background.Remove(request) || interactive.Remove(request) || live.Remove(request);
            if (removed)
            {
                Monitor.PulseAll(gate);
            }
        }

        if (removed)
        {
            request.Complete(request.Cancelled);
            return;
        }

        // Running: ONNX Runtime stops the inference at its next check.
        request.Terminate();
    }

    private sealed class LiveHold(ModelLane lane) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 1)
            {
                return;
            }

            lock (lane.gate)
            {
                lane.liveHolds--;
                Monitor.PulseAll(lane.gate);
            }
        }
    }

    private sealed class SessionEntry
    {
        public SessionEntry(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public object CreateGate { get; } = new();

        public object RunGate { get; } = new();

        public InferenceSession? Session { get; set; }

        public int InUse { get; set; }

        public DateTime LastUsedUtc { get; set; }

        /// <summary>The device was lost under this session: it takes no new request and is closed when its last one is done.</summary>
        public bool Discarded { get; set; }

        public bool ClosedByDiscard { get; set; }
    }

    private sealed class LaneRequest
    {
        private const int Queued = 0;
        private const int Running = 1;
        private const int Done = 2;

        private readonly object runGate = new();
        private readonly Action<InferenceSession, RunOptions> run;
        private readonly Action<Exception> fail;
        private readonly Action cancelled;
        private RunOptions? options;
        private int state;

        public LaneRequest(
                string modelPath,
                ModelWorkPriority priority,
                CancellationToken cancellationToken,
                Action<InferenceSession, RunOptions> run,
                Action<Exception> fail,
                Action cancelled)
        {
            ModelPath = modelPath;
            Priority = priority;
            CancellationToken = cancellationToken;
            this.run = run;
            this.fail = fail;
            this.cancelled = cancelled;
        }

        public string ModelPath { get; }

        /// <summary>When the request was queued (<see cref="Stopwatch.GetTimestamp"/>).</summary>
        public long Enqueued { get; } = Stopwatch.GetTimestamp();

        public ModelWorkPriority Priority { get; }

        public CancellationToken CancellationToken { get; }

        public long Sequence { get; set; }

        public int PassOvers { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        /// <summary>Claims the request for a lane thread; false when it was cancelled or completed.</summary>
        public bool Start()
        {
            if (Interlocked.CompareExchange(ref state, Running, Queued) != Queued)
            {
                return false;
            }

            if (CancellationToken.IsCancellationRequested)
            {
                Complete(Cancelled);
                return false;
            }

            return true;
        }

        /// <summary>Gives the running request its run options; false when it was cancelled first.</summary>
        public bool Attach(RunOptions runOptions)
        {
            lock (runGate)
            {
                if (CancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                options = runOptions;
                return true;
            }
        }

        public void Detach()
        {
            lock (runGate)
            {
                options = null;
            }
        }

        /// <summary>Terminates a running inference. The run options are never touched after they were disposed.</summary>
        public void Terminate()
        {
            lock (runGate)
            {
                if (options is not null)
                {
                    options.Terminate = true;
                }
            }
        }

        public void Run(InferenceSession session, RunOptions runOptions) => run(session, runOptions);

        public void Fail(Exception exception) => fail(exception);

        public void Cancelled() => cancelled();

        /// <summary>Completes the request once, whatever completes it first.</summary>
        public void Complete(Action completion)
        {
            if (Interlocked.Exchange(ref state, Done) != Done)
            {
                completion();
            }
        }
    }
}
