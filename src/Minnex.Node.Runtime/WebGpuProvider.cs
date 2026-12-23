using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.EP.WebGpu;

namespace Minnex.Node.Runtime;

/// <summary>
/// Whether the WebGPU plugin loaded, where from, and the graphics adapters it can run on; the
/// reason when it cannot run.
/// </summary>
public sealed record WebGpuStatus(bool Available, string? LibraryPath, IReadOnlyList<GraphicsAdapter> Adapters, string? Reason);

/// <summary>
/// The WebGPU execution provider: a plugin library beside ONNX Runtime that runs models on the
/// graphics adapter through Direct3D 12 on Windows (with the DirectX shader compiler it ships),
/// Vulkan on Linux and Metal on macOS. It is registered with ONNX Runtime when it is first used.
///
/// One WebGPU device serves every session of the process, and the plugin records the work of all
/// of them in one queue that is not safe for concurrent use: a session on it is created, run and
/// closed only under <see cref="Gate"/>.
///
/// When the operating system resets the graphics adapter (on Windows after a GPU timeout, TDR), the
/// device is lost for good: every session on it fails, and the plugin keeps the lost device for every
/// new session too, even after all sessions are closed. A model lane that sees the loss marks the
/// device lost (<see cref="MarkLost"/>). The next session then registers the plugin again, which makes
/// a new device, once no session on the lost device is open (<see cref="StartAgainIfLost"/>).
/// </summary>
public static class WebGpuProvider
{
    private const string RegistrationName = "webgpu";

    private static Probe? loaded;

    /// <summary>Held while the process's WebGPU device creates, runs or closes a session.</summary>
    public static object Gate { get; } = new();

    private static string? lostReason;
    private static bool registered;

    /// <summary>The plugin's state, probed when it is first used and again after a lost device.</summary>
    public static WebGpuStatus Status => Current.Status;

    /// <summary>How many times the plugin was registered again after a lost device.</summary>
    public static int Restarts { get; private set; }

    /// <summary>Why the device is lost, or null while it works. Set by <see cref="MarkLost"/> until the plugin starts again.</summary>
    public static string? LostReason
    {
        get
        {
            lock (Gate)
            {
                return lostReason;
            }
        }
    }

    /// <summary>The loaded plugin; read without the gate, which every graphics run holds, once it is loaded.</summary>
    private static Probe Current
    {
        get
        {
            if (Volatile.Read(ref loaded) is { } probe)
            {
                return probe;
            }

            lock (Gate)
            {
                if (loaded is null)
                {
                    Volatile.Write(ref loaded, Load());
                }

                return loaded!;
            }
        }
    }

    /// <summary>Called under <see cref="Gate"/> when a session on the device closed: a session waiting in <see cref="StartAgainIfLost"/> looks again.</summary>
    internal static void SessionClosed() => Monitor.PulseAll(Gate);

    /// <summary>The device of the process is lost: no session on it can run again, and the next session needs a new device.</summary>
    public static void MarkLost(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (Gate)
        {
            lostReason ??= reason;
        }
    }

    /// <summary>How long a new session waits for the other sessions on a lost device to close before it gives up.</summary>
    internal static TimeSpan CloseWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Called under <see cref="Gate"/> before a session is made on the device. When the device is lost, waits, with the
    /// gate released, until <paramref name="openSessions"/> is 0: the requests that hold the other sessions fail on the
    /// lost device too and close them (<see cref="SessionClosed"/>). Then registers the plugin again, which makes a new
    /// device. Throws when sessions are still open after <see cref="CloseWait"/>, and when the plugin does not come back;
    /// both errors say that the device was lost (<see cref="ModelDeviceLoss.Is(Exception?)"/>), so the lane treats them
    /// as a loss.
    /// </summary>
    internal static void StartAgainIfLost(Func<int> openSessions)
    {
        ArgumentNullException.ThrowIfNull(openSessions);
        lock (Gate)
        {
            if (lostReason is null)
            {
                return;
            }

            // The wait ends when another waiting session started the plugin again: the sessions open then are on the new device.
            var until = DateTime.UtcNow + CloseWait;
            for (var left = until - DateTime.UtcNow; lostReason is not null && openSessions() > 0 && left > TimeSpan.Zero; left = until - DateTime.UtcNow)
            {
                Monitor.Wait(Gate, left);
            }

            if (lostReason is null)
            {
                return;
            }

            if (openSessions() is var open and > 0)
            {
                throw new InvalidOperationException($"The graphics device was lost; WebGPU starts again when its {open} open sessions are closed.");
            }

            if (registered)
            {
                try
                {
                    OrtEnv.Instance().UnregisterExecutionProviderLibrary(RegistrationName);
                }
                catch (OnnxRuntimeException ex)
                {
                    // The next session tries again.
                    throw new InvalidOperationException($"The graphics device was lost, and the WebGPU plugin did not unload: {ex.Message}", ex);
                }

                registered = false;
            }

            Volatile.Write(ref loaded, null);
            var probe = Current;
            if (!probe.Status.Available)
            {
                // The next session tries again.
                Volatile.Write(ref loaded, null);
                throw new InvalidOperationException($"The graphics device was lost, and WebGPU did not start again: {probe.Status.Reason}");
            }

            Restarts++;
            lostReason = null;
        }
    }

    /// <summary>
    /// Adds the WebGPU execution provider on <paramref name="adapter"/> to the session options,
    /// ahead of the CPU provider, which takes the parts of a model WebGPU does not run and the
    /// <paramref name="cpuNodes"/>. Throws when the plugin is not loaded or has no such adapter.
    /// </summary>
    public static void Append(Microsoft.ML.OnnxRuntime.SessionOptions options, GraphicsAdapter adapter, IReadOnlyList<string> cpuNodes)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(cpuNodes);
        var probe = Current;
        if (!probe.Status.Available)
        {
            throw new InvalidOperationException(probe.Status.Reason);
        }

        if (adapter.Index < 0 || adapter.Index >= probe.Devices.Count)
        {
            throw new InvalidOperationException($"WebGPU has no graphics adapter {adapter.Index} ({adapter.Name}).");
        }

        // The plugin opens one device for the process on the adapter this preference picks.
        var providerOptions = new Dictionary<string, string>(StringComparer.Ordinal) { ["powerPreference"] = "high-performance" };
        if (cpuNodes.Count > 0)
        {
            providerOptions["forceCpuNodeNames"] = string.Join('\n', cpuNodes);
        }

        options.AppendExecutionProvider(OrtEnv.Instance(), new[] { probe.Devices[adapter.Index] }, providerOptions);
    }

    private static Probe Load()
    {
        var library = ModelRuntimeLibrary.Status;
        if (!library.Available)
        {
            return Probe.Unavailable(null, library.Reason!);
        }

        // The plugin's own package finds its library beside the application or in the runtime folder
        // of a portable build, and refuses a platform it has no library for.
        string path;
        try
        {
            path = WebGpuEp.GetLibraryPath();
        }
        catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException)
        {
            return Probe.Unavailable(null, $"The WebGPU plugin is not available here: {ex.Message}");
        }

        var environment = OrtEnv.Instance();
        try
        {
            lock (Gate)
            {
                environment.RegisterExecutionProviderLibrary(RegistrationName, path);
                registered = true;
            }
        }
        catch (OnnxRuntimeException ex)
        {
            return Probe.Unavailable(path, $"The WebGPU plugin did not load from {path}: {ex.Message}");
        }

        var providerName = WebGpuEp.GetEpName();
        try
        {
            var devices = environment.GetEpDevices()
                    .Where(device => device.EpName == providerName && device.HardwareDevice.Type == OrtHardwareDeviceType.GPU)
                    .ToArray();
            if (devices.Length == 0)
            {
                return Probe.Unavailable(path, "WebGPU found no graphics adapter.");
            }

            var adapters = devices.Select((device, index) => Describe(index, device.HardwareDevice)).ToArray();
            return new Probe(new WebGpuStatus(true, path, adapters, null), devices);
        }
        catch (OnnxRuntimeException ex)
        {
            return Probe.Unavailable(path, $"ONNX Runtime could not list the graphics adapters for WebGPU: {ex.Message}");
        }
    }

    /// <summary>
    /// An adapter as ONNX Runtime's device discovery describes it. The discovery names the adapter and
    /// tells a discrete one from an integrated one only on some platforms.
    /// </summary>
    private static GraphicsAdapter Describe(int index, OrtHardwareDevice device)
    {
        IReadOnlyDictionary<string, string> metadata;
        using (var pairs = device.Metadata)
        {
            metadata = new Dictionary<string, string>(pairs.Entries, StringComparer.OrdinalIgnoreCase);
        }

        var name = metadata.TryGetValue("Description", out var description) && !string.IsNullOrWhiteSpace(description)
                ? description.Trim()
                : $"{device.Vendor} graphics {device.DeviceId:X4}".Trim();
        bool? discrete = metadata.TryGetValue("Discrete", out var flag) ? flag == "1" : null;
        return new GraphicsAdapter(index, name, device.VendorId, device.DeviceId, discrete);
    }

    private sealed record Probe(WebGpuStatus Status, IReadOnlyList<OrtEpDevice> Devices)
    {
        public static Probe Unavailable(string? path, string reason) =>
                new(new WebGpuStatus(false, path, Array.Empty<GraphicsAdapter>(), reason), Array.Empty<OrtEpDevice>());
    }
}
