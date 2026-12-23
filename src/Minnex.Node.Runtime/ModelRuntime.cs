using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <param name="PacksRoot">The pack store (<see cref="PackStoreRoot"/>).</param>
/// <param name="DeviceSetting">"auto", "cpu", "webgpu" or "coreml" (<see cref="ModelDevices"/>).</param>
/// <param name="ImageModelId">The SigLIP 2 model of the fast path.</param>
/// <param name="SessionIdleTimeout">How long a lane keeps a session that no request uses.</param>
/// <param name="CpuThreads">Threads of one CPU inference; 0 shares the physical cores among the CPU lane's workers.</param>
/// <param name="GpuWorkers">Batches the graphics adapter's lane runs at once.</param>
/// <param name="CpuWorkers">Batches the CPU lane runs at once.</param>
public sealed record ModelRuntimeOptions(
        string PacksRoot,
        string? DeviceSetting,
        string ImageModelId,
        TimeSpan SessionIdleTimeout,
        int CpuThreads,
        int GpuWorkers = 1,
        int CpuWorkers = ModelRuntimeOptions.DefaultCpuWorkers)
{
    public const string SessionIdleSecondsEnvironmentName = "MINNEX_MODEL_SESSION_IDLE_SECONDS";
    public const string CpuThreadsEnvironmentName = "MINNEX_MODEL_CPU_THREADS";
    public const string GpuWorkersEnvironmentName = "MINNEX_MODEL_GPU_WORKERS";
    public const string CpuWorkersEnvironmentName = "MINNEX_MODEL_CPU_WORKERS";

    public static TimeSpan DefaultSessionIdleTimeout { get; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// CPU batches that run at once: the small models kept on the CPU (the face detectors) gain from several small runs
    /// side by side more than from many threads in one.
    /// </summary>
    public const int DefaultCpuWorkers = 4;

    /// <summary>The threads of one CPU inference: the configured count, else the physical cores shared by the workers.</summary>
    public int ThreadsPerCpuRun => CpuThreads > 0 ? CpuThreads : Math.Max(1, Environment.ProcessorCount / 2 / CpuWorkers);

    /// <summary>
    /// The threads of a speech model on the CPU. A person waits for its sound or its words, so it takes more of the cores
    /// than the batches of an import; 8 threads gave the first sound in about 600 ms on 32 threads, 4 in about 900 ms.
    /// </summary>
    public int ThreadsPerSpeechRun => CpuThreads > 0 ? CpuThreads : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>
    /// Reads MINNEX_PACKS_DIR, MINNEX_MODEL_DEVICE (default auto), MINNEX_MODEL_SESSION_IDLE_SECONDS (default
    /// 300, at least 1), MINNEX_MODEL_CPU_THREADS (default 0), MINNEX_MODEL_GPU_WORKERS (default 1) and
    /// MINNEX_MODEL_CPU_WORKERS (default <see cref="DefaultCpuWorkers"/>).
    /// </summary>
    public static ModelRuntimeOptions FromEnvironment(Func<string, string?>? getEnvironmentVariable = null)
    {
        var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        return new ModelRuntimeOptions(
                PackStoreRoot.Resolve(get),
                get(ModelDevices.EnvironmentName),
                ModelCatalog.DefaultImageModelId,
                TimeSpan.FromSeconds(ReadWholeNumber(get, SessionIdleSecondsEnvironmentName, (int)DefaultSessionIdleTimeout.TotalSeconds, minimum: 1)),
                ReadWholeNumber(get, CpuThreadsEnvironmentName, 0, minimum: 0),
                ReadWholeNumber(get, GpuWorkersEnvironmentName, 1, minimum: 1),
                ReadWholeNumber(get, CpuWorkersEnvironmentName, DefaultCpuWorkers, minimum: 1));
    }

    private static int ReadWholeNumber(Func<string, string?> get, string name, int defaultValue, int minimum)
    {
        var value = get(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= minimum
                ? parsed
                : throw new ArgumentException($"{name} must be a whole number of {minimum} or more; got '{value}'.");
    }
}

public sealed record ModelRuntimeStatus(
        ModelDevice BatchDevice,
        IReadOnlyList<GraphicsAdapter> Adapters,
        string? DeviceNote,
        IReadOnlyList<ModelLaneStatus> Lanes,
        IReadOnlyDictionary<string, string> CpuFallbacks)
{
    /// <summary>
    /// Why the batch work runs on the CPU for now: the graphics device was lost and a new session on it was lost too.
    /// Null while the graphics device takes the work. The graphics device is tried again after <see cref="ModelRuntime.GpuLostPause"/>.
    /// </summary>
    public string? GpuLost { get; init; }

    /// <summary>What each execution provider does on this machine (<see cref="ModelDeviceChoice.Providers"/>).</summary>
    public IReadOnlyList<ModelExecutionProviderStatus> Providers { get; init; } = Array.Empty<ModelExecutionProviderStatus>();
}

/// <summary>
/// Runs local models: the registry of pinned model files, a lane on the graphics adapter (WebGPU,
/// or Core ML when asked for on macOS) when there is one, and a lane on the CPU. Batch work runs on
/// the graphics adapter. Each graphics session is checked against the CPU on one fixed input as it
/// opens (<see cref="GpuSessionCheck"/>); a model whose session cannot be created there, or
/// whose results disagree, runs on the CPU, and <see cref="Status"/> says why. Interactive work
/// that asks for the CPU runs there. Sessions come from <see cref="ModelSessions"/>.
/// </summary>
public sealed class ModelRuntime : IDisposable
{
    private readonly ModelLane cpuLane;
    private readonly ConcurrentDictionary<string, object> rowBatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ModelLane? gpuLane;
    private readonly Func<ModelDefinition?, GpuCheckProfile> checkProfile;
    private readonly ConcurrentDictionary<string, string> cpuFallbacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<ModelRuntimeLibraryStatus?> library;
    private readonly ConcurrentDictionary<string, byte[]> graphs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object lostGate = new();
    private DateTime gpuLostUntilUtc = DateTime.MinValue;
    private string? gpuLostReason;

    /// <summary>How long batch work stays on the CPU after the graphics device was lost twice in a row, before the device is tried again.</summary>
    public static TimeSpan GpuLostPause { get; } = TimeSpan.FromMinutes(5);

    /// <summary>The clock of the pause after a lost graphics device; tests set it.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <param name="library">
    /// The ONNX Runtime library status; by default the one of this process. When the library did not
    /// load (as on a Mac with an Intel processor), no model runs.
    /// </param>
    public ModelRuntime(ModelRuntimeOptions options, ModelRegistry? registry = null, ModelDeviceChoice? deviceChoice = null, Func<ModelRuntimeLibraryStatus?>? library = null)
            : this(options, registry, deviceChoice, GpuCheckProfile.For, library)
    {
    }

    /// <param name="checkProfile">The check of a model's graphics session (<see cref="GpuCheckProfile.For"/>).</param>
    /// <param name="graphicsSessions">Opens the sessions of the graphics lane; tests give their own. By default a checked graphics session (<see cref="OpenCheckedSession"/>).</param>
    internal ModelRuntime(ModelRuntimeOptions options, ModelRegistry? registry, ModelDeviceChoice? deviceChoice, Func<ModelDefinition?, GpuCheckProfile> checkProfile, Func<ModelRuntimeLibraryStatus?>? library = null, Func<string, InferenceSession>? graphicsSessions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(checkProfile);
        this.library = library ?? (() => ModelRuntimeLibrary.Status);
        Options = options;
        Registry = registry ?? new ModelRegistry(options.PacksRoot);
        DeviceChoice = deviceChoice ?? ModelDevices.Choose(options.DeviceSetting);
        this.checkProfile = checkProfile;
        cpuLane = new ModelLane(ModelDevice.Cpu, path => ModelSessions.Open(ModelDevice.Cpu, path, IsSpeech(path) ? options.ThreadsPerSpeechRun : options.ThreadsPerCpuRun, graph: GraphOf(path)), options.SessionIdleTimeout, backgroundWorkers: options.CpuWorkers);
        if (DeviceChoice.Device.IsGpu)
        {
            gpuLane = new ModelLane(DeviceChoice.Device, graphicsSessions ?? OpenCheckedSession, options.SessionIdleTimeout, backgroundWorkers: options.GpuWorkers);
        }
    }

    public ModelRuntimeOptions Options { get; }

    public ModelRegistry Registry { get; }

    public ModelDeviceChoice DeviceChoice { get; }

    /// <summary>
    /// Why no local model can run in this process (ONNX Runtime did not load, as on a Mac with an
    /// Intel processor), or null when models can run. Callers that run a model outside a stage, such
    /// as a search query, check it and report it instead of failing.
    /// </summary>
    public string? UnavailableReason =>
            library() is { Available: false } status ? status.Reason
            : DeviceChoice.Providers.FirstOrDefault(provider => provider.Name == "cpu") is { State: "unavailable" } cpu ? cpu.Reason
            : null;

    /// <summary>
    /// Makes a model graph that the engine derived in memory from a pinned model file runnable under
    /// <paramref name="path"/>, a name that no file has: sessions of that path are created from these
    /// bytes on every lane. Returns the full path to run it by.
    /// </summary>
    public string AddGraph(string path, byte[] graph)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(graph);
        var full = Path.GetFullPath(path);
        graphs[full] = graph;
        return full;
    }

    /// <summary>
    /// The one row batcher of a model input in this runtime, named by <paramref name="key"/> (the model file's full path and
    /// what else tells its inputs apart): the first call makes it with <paramref name="run"/>, later calls share it, so the
    /// rows of every caller of the model join the same runs. Each caller gives its own priority with its rows
    /// (<see cref="ModelRowBatcher{TOutput}.RunAsync"/>); <paramref name="run"/> asks the model lane with the priority it
    /// is given, so it never keeps the priority of the caller that made the batcher.
    /// </summary>
    internal ModelRowBatcher<TOutput> Rows<TOutput>(string key, int rowLength, int maxRows, Func<float[], int, ModelWorkPriority, CancellationToken, Task<TOutput[]>> run) =>
            (ModelRowBatcher<TOutput>)rowBatchers.GetOrAdd(key, _ => new ModelRowBatcher<TOutput>(rowLength, maxRows, run));

    /// <summary>The device that batch work on <paramref name="modelPath"/> runs on.</summary>
    public ModelDevice DeviceFor(string modelPath) =>
            GpuTakesWork(Path.GetFullPath(modelPath)) ? gpuLane!.Device : ModelDevice.Cpu;

    /// <summary>Whether the graphics lane takes the work on <paramref name="fullPath"/>: it has no CPU fallback, and the device is not lost.</summary>
    private bool GpuTakesWork(string fullPath)
    {
        if (gpuLane is null || cpuFallbacks.ContainsKey(fullPath))
        {
            return false;
        }

        lock (lostGate)
        {
            if (gpuLostReason is not null && UtcNow() >= gpuLostUntilUtc)
            {
                gpuLostReason = null;
                ModelDeviceLoss.Log("Model runtime: the graphics device takes batch work again.");
            }

            return gpuLostReason is null;
        }
    }

    /// <summary>
    /// Runs <paramref name="run"/> with the session of <paramref name="modelPath"/>: on the graphics
    /// adapter, unless <paramref name="onCpu"/> asks for the CPU or the file has no session there.
    /// Throws <see cref="ModelSessionException"/> when no model can run in this process.
    /// </summary>
    public async Task<T> RunAsync<T>(
            string modelPath,
            ModelWorkPriority priority,
            Func<InferenceSession, RunOptions, T> run,
            CancellationToken cancellationToken = default,
            bool onCpu = false)
    {
        if (UnavailableReason is { } reason)
        {
            throw new ModelSessionException(reason);
        }

        var path = Path.GetFullPath(modelPath);
        if (!onCpu && GpuTakesWork(path))
        {
            try
            {
                return await gpuLane!.Submit(path, priority, run, cancellationToken).ConfigureAwait(false);
            }
            catch (ModelDeviceLostException ex)
            {
                // The lane made a new session after the loss, and that one was lost too: the device is gone for now. All
                // batch work goes to the CPU for a while, and the graphics device is tried again after that.
                lock (lostGate)
                {
                    gpuLostReason = ex.Message;
                    gpuLostUntilUtc = UtcNow() + GpuLostPause;
                }

                ModelDeviceLoss.Log($"Model runtime: the graphics device stays lost; batch work runs on the CPU until {gpuLostUntilUtc:HH:mm:ss} UTC.");
            }
            catch (ModelSessionException ex)
            {
                cpuFallbacks[path] = ex.Message;
            }
        }

        return await cpuLane.Submit(path, priority, run, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts creating the session of <paramref name="modelPath"/> on the lane its work runs on, so
    /// that the first request for it does not wait for the session; does nothing when it has one.
    /// </summary>
    public void PrepareSession(string modelPath, bool onCpu = false)
    {
        var path = Path.GetFullPath(modelPath);
        (!onCpu && GpuTakesWork(path) ? gpuLane! : cpuLane).PrepareSession(path);
    }

    /// <summary>
    /// Holds every lane for an open live session until the result is disposed: no new background batch starts on the
    /// graphics adapter or the CPU meanwhile (<see cref="ModelLane.HoldLive"/>).
    /// </summary>
    public IDisposable HoldLive()
    {
        var cpuHold = cpuLane.HoldLive();
        var gpuHold = gpuLane?.HoldLive();
        return new LiveHolds(gpuHold, cpuHold);
    }

    private sealed class LiveHolds(IDisposable? gpuHold, IDisposable cpuHold) : IDisposable
    {
        public void Dispose()
        {
            gpuHold?.Dispose();
            cpuHold.Dispose();
        }
    }

    public ModelRuntimeStatus Status() => new(
            gpuLane?.Device ?? ModelDevice.Cpu,
            DeviceChoice.Adapters,
            DeviceChoice.Note,
            gpuLane is null ? new[] { cpuLane.Status() } : new[] { gpuLane.Status(), cpuLane.Status() },
            new Dictionary<string, string>(cpuFallbacks, StringComparer.OrdinalIgnoreCase))
    {
        Providers = DeviceChoice.Providers,
        GpuLost = GpuLostNow(),
    };

    private string? GpuLostNow()
    {
        lock (lostGate)
        {
            return gpuLostReason is not null && UtcNow() < gpuLostUntilUtc ? gpuLostReason : null;
        }
    }

    public void Dispose()
    {
        gpuLane?.Dispose();
        cpuLane.Dispose();
    }

    private bool IsSpeech(string modelPath) => Registry.FindFile(modelPath).Model?.Kind is ModelKind.SpeechRecognizer or ModelKind.SpeechSynthesizer;

    /// <summary>The in-memory graph added under <paramref name="modelPath"/>, or null for a model file.</summary>
    private byte[]? GraphOf(string modelPath) => graphs.TryGetValue(Path.GetFullPath(modelPath), out var graph) ? graph : null;

    /// <summary>
    /// A graphics session that gave the CPU's results on the check input. The CPU side of the check
    /// runs beside the graphics session's creation and outside the device's gate, so other graphics
    /// work goes on meanwhile.
    /// </summary>
    private InferenceSession OpenCheckedSession(string modelPath)
    {
        var device = DeviceChoice.Device;
        var (model, file) = Registry.FindFile(modelPath);
        var profile = checkProfile(model);
        var graph = GraphOf(modelPath);
        var reference = Task.Run(() =>
        {
            using var cpu = ModelSessions.Open(ModelDevice.Cpu, modelPath, Options.CpuThreads, graph: graph);
            return GpuSessionCheck.Run(cpu, profile);
        });
        InferenceSession session;
        try
        {
            session = ModelSessions.Open(device, modelPath, Options.CpuThreads, file?.CpuNodes, graph);
        }
        catch
        {
            // The graphics session's failure is the one to report; the reference is not needed.
            reference.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }

        try
        {
            var expected = reference.GetAwaiter().GetResult();
            GpuSessionCheck.Outputs actual;
            var gate = ModelSessions.RunGate(device);
            if (gate is null)
            {
                actual = GpuSessionCheck.Run(session, profile);
            }
            else
            {
                lock (gate)
                {
                    actual = GpuSessionCheck.Run(session, profile);
                }
            }

            if (GpuSessionCheck.Disagreement(expected, actual, profile) is { } disagreement)
            {
                throw new InvalidDataException($"its results disagree with the CPU's: {disagreement}");
            }

            return session;
        }
        catch
        {
            try
            {
                ModelSessions.Close(device, session);
            }
            catch (Exception)
            {
                // A session on a lost device may not close cleanly. The failure of the check is the one to report: a lost
                // device must stay a loss, so the lane makes its session again instead of moving the model to the CPU.
            }

            throw;
        }
    }
}
