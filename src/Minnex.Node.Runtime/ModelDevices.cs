using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

public enum ModelDeviceKind
{
    Cpu,
    WebGpu,
    CoreML,
}

/// <summary>
/// A graphics adapter as ONNX Runtime's device discovery lists it for the WebGPU execution
/// provider. <see cref="Index"/> is its place in that list; <see cref="IsDiscrete"/> is null where
/// the platform does not say.
/// </summary>
public sealed record GraphicsAdapter(int Index, string Name, uint VendorId, uint DeviceId, bool? IsDiscrete);

/// <summary>
/// A device that runs models: the CPU, the graphics adapter through WebGPU (Direct3D 12 on
/// Windows, Vulkan on Linux, Metal on macOS), or Core ML (macOS), which places each part of a
/// model on the Neural Engine, the GPU or the CPU.
/// </summary>
public sealed record ModelDevice(ModelDeviceKind Kind, string Name, GraphicsAdapter? Adapter = null)
{
    public static ModelDevice Cpu { get; } = new(ModelDeviceKind.Cpu, "CPU");

    public static ModelDevice CoreML { get; } = new(ModelDeviceKind.CoreML, "Core ML");

    public bool IsGpu => Kind != ModelDeviceKind.Cpu;

    public string Key => Kind.ToString().ToLowerInvariant();
}

/// <summary>
/// What one execution provider does on this machine. <see cref="State"/> is <c>batch</c> (it runs
/// the batch model work), <c>available</c>, <c>unavailable</c> (with the reason) or
/// <c>notOnThisPlatform</c>.
/// </summary>
public sealed record ModelExecutionProviderStatus(string Name, string State, string? Reason = null);

/// <summary>Which device the runtime uses for batch model work, and what each execution provider does here.</summary>
public sealed record ModelDeviceChoice(ModelDevice Device, IReadOnlyList<GraphicsAdapter> Adapters, string? Note)
{
    public IReadOnlyList<ModelExecutionProviderStatus> Providers { get; init; } = Array.Empty<ModelExecutionProviderStatus>();
}

/// <summary>The operating system as the model runtime sees it.</summary>
public enum ModelPlatform
{
    Windows,
    MacOS,
    Linux,
    Other,
}

/// <summary>Whether ONNX Runtime's native library loads in this process, and the execution providers it offers.</summary>
public sealed record ModelRuntimeLibraryStatus(bool Available, IReadOnlyList<string> Providers, string? Reason)
{
    public bool Offers(string provider) => Providers.Contains(provider, StringComparer.Ordinal);
}

/// <summary>
/// The ONNX Runtime native library of this build: the CPU provider on every platform, and on
/// macOS (both Apple silicon and Intel when packaged with libonnxruntime.dylib) also Core ML.
/// The graphics adapter is served by the WebGPU plugin (<see cref="WebGpuProvider"/>).
/// </summary>
public static class ModelRuntimeLibrary
{
    public const string CpuProvider = "CPUExecutionProvider";
    public const string CoreMLProvider = "CoreMLExecutionProvider";

    private static readonly Lazy<ModelRuntimeLibraryStatus> Current = new(Probe);

    /// <summary>The library status, probed once per process.</summary>
    public static ModelRuntimeLibraryStatus Status => Current.Value;

    private static ModelRuntimeLibraryStatus Probe()
    {
        try
        {
            var environment = OrtEnv.Instance();

            // The parent process starts the engine with ORT_DISABLE_TELEMETRY=1, which ONNX Runtime
            // reads before any call can be made; this switches off the remaining trace events.
            environment.DisableTelemetryEvents();
            return new ModelRuntimeLibraryStatus(true, environment.GetAvailableProviders(), null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException or BadImageFormatException or OnnxRuntimeException)
        {
            return new ModelRuntimeLibraryStatus(
                    false,
                    Array.Empty<string>(),
                    $"Local models cannot run on this platform ({RuntimeInformation.RuntimeIdentifier}): ONNX Runtime did not load. {ex.GetBaseException().Message}");
        }
    }
}

/// <summary>
/// Finds the device for batch model work: the graphics adapter through WebGPU on every platform
/// when the WebGPU plugin loads and finds an adapter, else the CPU. Core ML runs only when it is
/// asked for, on macOS.
/// </summary>
public static class ModelDevices
{
    public const string EnvironmentName = "MINNEX_MODEL_DEVICE";

    public static ModelPlatform CurrentPlatform =>
            OperatingSystem.IsWindows() ? ModelPlatform.Windows
            : OperatingSystem.IsMacOS() ? ModelPlatform.MacOS
            : OperatingSystem.IsLinux() ? ModelPlatform.Linux
            : ModelPlatform.Other;

    /// <summary>
    /// The device for batch model work. <paramref name="setting"/> is "auto" (or empty) or "webgpu"
    /// for the graphics adapter with a CPU fallback, "cpu" for the CPU only, or "coreml" for Core
    /// ML on macOS. Neither "cpu" nor "coreml" loads the WebGPU plugin.
    /// </summary>
    public static ModelDeviceChoice Choose(string? setting) =>
            Choose(CurrentPlatform, setting, () => WebGpuProvider.Status, () => ModelRuntimeLibrary.Status);

    /// <summary>The choice on <paramref name="platform"/>, with the WebGPU plugin and the runtime library given.</summary>
    public static ModelDeviceChoice Choose(
            ModelPlatform platform,
            string? setting,
            Func<WebGpuStatus> webGpu,
            Func<ModelRuntimeLibraryStatus> library)
    {
        ArgumentNullException.ThrowIfNull(webGpu);
        ArgumentNullException.ThrowIfNull(library);
        var value = string.IsNullOrWhiteSpace(setting) ? "auto" : setting.Trim().ToLowerInvariant();
        if (value is not ("auto" or "cpu" or "webgpu" or "coreml"))
        {
            throw new ArgumentException($"{EnvironmentName} must be 'auto', 'cpu', 'webgpu' or 'coreml'; got '{setting}'.");
        }

        var probed = library();
        WebGpuStatus? graphics = null;
        ModelDeviceChoice choice;
        if (!probed.Available)
        {
            choice = Cpu(Array.Empty<GraphicsAdapter>(), probed.Reason);
        }
        else if (value == "cpu")
        {
            choice = Cpu(Array.Empty<GraphicsAdapter>(), $"{EnvironmentName}=cpu");
        }
        else if (value == "coreml")
        {
            choice = platform != ModelPlatform.MacOS
                    ? Cpu(Array.Empty<GraphicsAdapter>(), "Core ML runs on macOS only.")
                    : probed.Offers(ModelRuntimeLibrary.CoreMLProvider)
                            ? new ModelDeviceChoice(ModelDevice.CoreML, Array.Empty<GraphicsAdapter>(), null)
                            : Cpu(Array.Empty<GraphicsAdapter>(), "This ONNX Runtime library has no Core ML execution provider; models run on the CPU.");
        }
        else
        {
            graphics = webGpu();
            choice = ChooseWebGpu(graphics);
        }

        return choice with { Providers = DescribeProviders(platform, value, choice, probed, graphics) };
    }

    /// <summary>
    /// The WebGPU device on the adapter the plugin would pick: a discrete adapter when the platform
    /// tells them apart, else the first one. The plugin opens its device with the high-performance
    /// preference, which picks the same adapter.
    /// </summary>
    private static ModelDeviceChoice ChooseWebGpu(WebGpuStatus graphics)
    {
        if (!graphics.Available)
        {
            return Cpu(graphics.Adapters, graphics.Reason);
        }

        var adapter = graphics.Adapters
                .OrderByDescending(candidate => candidate.IsDiscrete == true)
                .ThenBy(candidate => candidate.Index)
                .First();
        return new ModelDeviceChoice(new ModelDevice(ModelDeviceKind.WebGpu, adapter.Name, adapter), graphics.Adapters, null);
    }

    private static ModelDeviceChoice Cpu(IReadOnlyList<GraphicsAdapter> adapters, string? note) =>
            new(ModelDevice.Cpu, adapters, note);

    private static IReadOnlyList<ModelExecutionProviderStatus> DescribeProviders(
            ModelPlatform platform,
            string setting,
            ModelDeviceChoice choice,
            ModelRuntimeLibraryStatus library,
            WebGpuStatus? graphics)
    {
        ModelExecutionProviderStatus Status(string name, ModelDeviceKind kind, string? reason) =>
                reason is not null ? new ModelExecutionProviderStatus(name, "unavailable", reason)
                : choice.Device.Kind == kind ? new ModelExecutionProviderStatus(name, "batch")
                : new ModelExecutionProviderStatus(name, "available");

        var webGpuReason = !library.Available ? library.Reason
                : graphics is null ? $"{EnvironmentName}={setting} leaves the WebGPU plugin unloaded."
                : graphics.Reason;
        var coreMLReason = !library.Available ? library.Reason
                : library.Offers(ModelRuntimeLibrary.CoreMLProvider) ? null
                : "This ONNX Runtime library has no Core ML execution provider.";
        return new[]
        {
            Status("cpu", ModelDeviceKind.Cpu, library.Available ? null : library.Reason),
            Status("webgpu", ModelDeviceKind.WebGpu, webGpuReason),
            platform == ModelPlatform.MacOS
                    ? Status("coreml", ModelDeviceKind.CoreML, coreMLReason)
                    : new ModelExecutionProviderStatus("coreml", "notOnThisPlatform"),
        };
    }
}
