using Minnex.Node.Runtime;
using Microsoft.ML.OnnxRuntime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// A real loss of the graphics device, as Windows makes it when it resets the adapter after a GPU timeout (TDR): the
/// process's Direct3D 12 device is removed (<see cref="GpuDeviceRemoval"/>). Every WebGPU session then fails to read its
/// results back ("BufferManager::Download ... [Device] is lost"), and the WebGPU plugin keeps the lost device for new
/// sessions too. The runtime must run the work again on a new device, on the graphics adapter, with no item failed and
/// no restart. Needs Windows and a graphics adapter that WebGPU runs on; skipped without one.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class WebGpuDeviceResetTests(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("stage", 10);

    [Fact]
    public async Task WorkRunsOnANewDeviceAfterTheDeviceIsLost()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: the device is removed through Direct3D 12, on Windows only.");
            return;
        }

        var root = CreateTempDirectory("webgpu-reset");
        try
        {
            var model = WriteIdentityModel(root, "doubled.onnx", doubled: true);
            var options = new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0);
            using var runtime = new ModelRuntime(options, new ModelRegistry(root));
            if (runtime.DeviceChoice.Device.Kind != ModelDeviceKind.WebGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                return;
            }

            var adapter = runtime.DeviceChoice.Device.Adapter!;
            var input = new float[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var expected = input.Select(value => value * 2).ToArray();

            long Runs(string device) => runtime.Status().Lanes.Single(lane => lane.Device == device).CompletedRuns;

            async Task RunOnGraphics(string step)
            {
                var graphicsRuns = Runs(runtime.DeviceChoice.Device.Key);
                var cpuRuns = Runs(ModelDevice.Cpu.Key);
                var result = await runtime.RunAsync(model, Stage, (session, runOptions) => Double(session, runOptions, input));
                Require(result.SequenceEqual(expected), $"{step}: the run gives x + x.");
                Require(Runs(runtime.DeviceChoice.Device.Key) == graphicsRuns + 1 && Runs(ModelDevice.Cpu.Key) == cpuRuns, $"{step}: the work runs on {adapter.Name}, not on the CPU.");
            }

            await RunOnGraphics("Before the loss");
            var restarts = WebGpuProvider.Restarts;
            for (var loss = 1; loss <= 3; loss++)
            {
                var reason = GpuDeviceRemoval.Remove(adapter.VendorId);
                Require(reason == unchecked((int)0x887A0005), $"Direct3D says the device is removed (DXGI_ERROR_DEVICE_REMOVED); it said 0x{reason:X8}.");
                await RunOnGraphics($"After loss {loss}");
                await RunOnGraphics($"The run after that, loss {loss}");
                var status = runtime.Status();
                var lane = status.Lanes.Single(item => item.Device == runtime.DeviceChoice.Device.Key);
                output.WriteLine($"Loss {loss}: {lane.DeviceLosses} losses seen by the lane, plugin started again {WebGpuProvider.Restarts - restarts} times, {ModelSessions.OpenWebGpuSessions} sessions open.");
                Require(lane.DeviceLosses == loss, $"The lane saw {loss} losses; it saw {lane.DeviceLosses}.");
                Require(WebGpuProvider.Restarts - restarts == loss, $"The plugin started again once per loss; {WebGpuProvider.Restarts - restarts} times after {loss}.");
                Require(status.GpuLost is null && status.CpuFallbacks.Count == 0 && WebGpuProvider.LostReason is null, "No work moved to the CPU, and the device is no longer lost.");
            }
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// The device is lost while no session is open on it, as when another program's work makes the adapter reset while the
    /// import waits: the next session must still get a working device, not a CPU fallback for the model.
    /// </summary>
    [Fact]
    public async Task ASessionAfterALossWhileIdleRunsOnANewDevice()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: the device is removed through Direct3D 12, on Windows only.");
            return;
        }

        var root = CreateTempDirectory("webgpu-reset");
        try
        {
            var model = WriteIdentityModel(root, "doubled.onnx", doubled: true);
            var options = new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0);
            var input = new float[] { 1, 2, 3, 4 };
            GraphicsAdapter adapter;
            using (var first = new ModelRuntime(options, new ModelRegistry(root)))
            {
                if (first.DeviceChoice.Device.Kind != ModelDeviceKind.WebGpu)
                {
                    NoAdapter(output, first.DeviceChoice.Note);
                    return;
                }

                adapter = first.DeviceChoice.Device.Adapter!;
                await first.RunAsync(model, Stage, (session, runOptions) => Double(session, runOptions, input));
            }

            Require(ModelSessions.OpenWebGpuSessions == 0, "Closing the runtime closes its graphics sessions.");
            GpuDeviceRemoval.Remove(adapter.VendorId);
            using var second = new ModelRuntime(options, new ModelRegistry(root));
            var result = await second.RunAsync(model, Stage, (session, runOptions) => Double(session, runOptions, input));
            var status = second.Status();
            Require(result.SequenceEqual(input.Select(value => value * 2)), "The run gives x + x.");
            Require(status.CpuFallbacks.Count == 0 && status.GpuLost is null && status.Lanes.Single(lane => lane.Device == second.DeviceChoice.Device.Key).CompletedRuns == 1,
                    $"The work runs on {adapter.Name}; on the CPU: {string.Join("; ", status.CpuFallbacks.Values)}.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// The device is lost while another session on it is still open: a request of another lane holds it. The new sessions
    /// of two requests at once wait for that one to be closed; the first starts the plugin again and the second goes on
    /// on the new device at once. It is one loss: nothing goes to the CPU.
    /// </summary>
    [Fact]
    public async Task ALossWhileAnotherSessionIsOpenIsOneLoss()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: the device is removed through Direct3D 12, on Windows only.");
            return;
        }

        var root = CreateTempDirectory("webgpu-reset");
        try
        {
            var model = WriteIdentityModel(root, "doubled.onnx", doubled: true);
            var second = WriteIdentityModel(root, "second.onnx", doubled: true);
            var other = WriteIdentityModel(root, "other.onnx", doubled: true);
            var options = new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0, GpuWorkers: 2);
            using var runtime = new ModelRuntime(options, new ModelRegistry(root));
            if (runtime.DeviceChoice.Device.Kind != ModelDeviceKind.WebGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                return;
            }

            var device = runtime.DeviceChoice.Device;
            var input = new float[] { 1, 2, 3, 4 };
            await runtime.RunAsync(model, Stage, (session, runOptions) => Double(session, runOptions, input));
            await runtime.RunAsync(second, Stage, (session, runOptions) => Double(session, runOptions, input));
            var restarts = WebGpuProvider.Restarts;

            // The session of another lane stays open on the device, and is closed half a second after the loss.
            var held = ModelSessions.Open(device, other, 0);
            GpuDeviceRemoval.Remove(device.Adapter!.VendorId);
            var closing = Task.Run(async () =>
            {
                await Task.Delay(500);
                ModelSessions.Close(device, held);
            });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var results = await Task.WhenAll(
                    runtime.RunAsync(model, Stage, (session, runOptions) => Double(session, runOptions, input)),
                    runtime.RunAsync(second, Stage, (session, runOptions) => Double(session, runOptions, input)));
            await closing;
            var status = runtime.Status();
            Require(results.All(result => result.SequenceEqual(input.Select(value => value * 2))), "Both runs give x + x.");
            Require(watch.Elapsed < TimeSpan.FromSeconds(15), $"Neither request waits out the close wait; they took {watch.Elapsed.TotalSeconds:F1} s.");
            Require(status.GpuLost is null && status.CpuFallbacks.Count == 0, $"No work moved to the CPU; lost: {status.GpuLost}.");
            Require(WebGpuProvider.Restarts - restarts == 1, $"The plugin started again once; {WebGpuProvider.Restarts - restarts} times.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    private static float[] Double(InferenceSession session, RunOptions options, float[] input)
    {
        using var value = OrtValue.CreateTensorValueFromMemory(input, new long[] { input.Length / 4, 4 });
        using var outputs = session.Run(options, new[] { "x" }, new[] { value }, new[] { "y" });
        return outputs[0].GetTensorDataAsSpan<float>().ToArray();
    }
}
