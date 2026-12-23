namespace Minnex.Node.Runtime;

/// <summary>
/// A test aid for the loss of the graphics device, compiled into debug builds only. With
/// <c>MINNEX_DEBUG_LOSE_GPU_AFTER=N</c> the graphics lane fails the runs after its first N with the error a lost WebGPU
/// device gives, <c>MINNEX_DEBUG_LOSE_GPU_TIMES=M</c> (default 1) times in a row. One loss is met by a new session; more
/// than one makes the runtime move the work to the CPU. With <c>MINNEX_DEBUG_REMOVE_GPU_AFTER=N</c> the lane removes the
/// process's real Direct3D 12 device before its run N + 1, as an adapter reset does (<see cref="GpuDeviceRemoval"/>, Windows
/// only), and again every <c>MINNEX_DEBUG_REMOVE_GPU_EVERY</c> runs after that when it is set. A release build never reads
/// these variables.
/// </summary>
public static class DebugDeviceLoss
{
    public const string AfterEnvironmentName = "MINNEX_DEBUG_LOSE_GPU_AFTER";
    public const string TimesEnvironmentName = "MINNEX_DEBUG_LOSE_GPU_TIMES";
    public const string RemoveAfterEnvironmentName = "MINNEX_DEBUG_REMOVE_GPU_AFTER";
    public const string RemoveEveryEnvironmentName = "MINNEX_DEBUG_REMOVE_GPU_EVERY";

    /// <summary>The error a lost WebGPU device gives when a session reads its results back.</summary>
    public const string Error = "Non-zero status code returned while running WebGpuExecutionProvider node. Status Message: onnxruntime/core/providers/webgpu/buffer_manager.cc:643 BufferManager::Download map_async_result.status == wgpu::MapAsyncStatus::Success was false. Failed to download data (forced by MINNEX_DEBUG_LOSE_GPU_AFTER)";

    private static long runs;
    private static long losses;
    private static long removalRuns;

    /// <summary>Whether this build has the aid at all (a debug build).</summary>
    public static bool CompiledIn =>
#if DEBUG
            true;
#else
            false;
#endif

    /// <summary>Whether the run that starts now on <paramref name="device"/> is to fail as a lost device. Always false in a release build.</summary>
    public static bool Due(ModelDevice device) => Due(device, Environment.GetEnvironmentVariable);

    /// <summary>The same with the environment given, for tests.</summary>
    public static bool Due(ModelDevice device, Func<string, string?> environment)
    {
#if DEBUG
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(environment);
        if (!device.IsGpu || !long.TryParse(environment(AfterEnvironmentName), out var after) || after < 0)
        {
            return false;
        }

        var times = int.TryParse(environment(TimesEnvironmentName), out var parsed) && parsed > 0 ? parsed : 1;
        if (Interlocked.Increment(ref runs) <= after)
        {
            return false;
        }

        return Interlocked.Increment(ref losses) <= times;
#else
        return false;
#endif
    }

    /// <summary>Whether the run that starts now on <paramref name="device"/> first removes the real device. Always false in a release build.</summary>
    public static bool RemovalDue(ModelDevice device, Func<string, string?> environment)
    {
#if DEBUG
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(environment);
        if (device.Kind != ModelDeviceKind.WebGpu || !long.TryParse(environment(RemoveAfterEnvironmentName), out var after) || after < 0)
        {
            return false;
        }

        var run = Interlocked.Increment(ref removalRuns);
        var every = long.TryParse(environment(RemoveEveryEnvironmentName), out var parsed) && parsed > 0 ? parsed : 0;
        return run == after + 1 || (every > 0 && run > after + 1 && (run - after - 1) % every == 0);
#else
        return false;
#endif
    }

    /// <summary>The most removals the aid makes in one process.</summary>
    public const int MostRemovals = 20;

    private static long removals;

    /// <summary>
    /// Removes the real device of <paramref name="device"/> when <see cref="RemovalDue"/> says so, at most
    /// <see cref="MostRemovals"/> times in the process. A debug build only: a release build has no aid. The removal loses
    /// only this process's own device, as a reset by the system does; the process recovers from it.
    /// </summary>
    public static void RemoveIfDue(ModelDevice device)
    {
        if (OperatingSystem.IsWindows() && RemovalDue(device, Environment.GetEnvironmentVariable) && Interlocked.Increment(ref removals) <= MostRemovals)
        {
            var reason = GpuDeviceRemoval.Remove(device.Adapter!.VendorId);
            ModelDeviceLoss.Log($"Model lane {device.Name}: the Direct3D 12 device was removed ({RemoveAfterEnvironmentName}), reason 0x{reason:X8}.");
        }
    }

    /// <summary>Starts the count again; tests use it.</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref runs, 0);
        Interlocked.Exchange(ref losses, 0);
        Interlocked.Exchange(ref removalRuns, 0);
        Interlocked.Exchange(ref removals, 0);
    }
}
