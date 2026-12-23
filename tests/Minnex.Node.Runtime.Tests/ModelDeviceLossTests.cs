using Minnex.Node.Runtime;
using Microsoft.ML.OnnxRuntime;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// A lost graphics device, with sessions on the CPU that throw the error a lost WebGPU device gives: the model lanes make
/// their sessions again and run the work again, and the runtime moves the work to the CPU while the device stays lost.
/// <see cref="WebGpuDeviceResetTests"/> loses a real device.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class ModelDeviceLossTests
{
    private const string DownloadError = "[ErrorCode:Fail] onnxruntime/core/providers/webgpu/buffer_manager.cc:643 onnxruntime::webgpu::BufferManager::Download map_async_result.status == wgpu::MapAsyncStatus::Success was false. Failed to download data from buffer. wgpu::MapAsyncStatus value: 4, message: [Device] is lost.";

    private const string NoDeviceError = "Failed to get a WebGPU device: D3D12 create command queue failed with DXGI_ERROR_DEVICE_REMOVED (0x887A0005)";

    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("test", 0);

    [Fact]
    public void TheErrorsOfALostDeviceAreADeviceLoss()
    {
        Require(ModelDeviceLoss.Is(new InvalidOperationException(DownloadError)), "The WebGPU download error is a device loss.");
        Require(ModelDeviceLoss.Is(new InvalidOperationException(NoDeviceError)), "A new session that gets no device is a device loss.");
        Require(ModelDeviceLoss.Is(new InvalidOperationException("The run failed.", new InvalidOperationException(DownloadError))), "A device loss inside another exception is found.");
        Require(!ModelDeviceLoss.Is("Truncated file: the file is cut short."), "A message about a file is not a device loss.");
    }

    /// <summary>An inference session that throws the WebGPU download error once: the lane makes a new session and the item runs again.</summary>
    [Fact]
    public async Task ALostDeviceGetsANewSessionAndTheItemRunsAgain()
    {
        var directory = CreateTempDirectory("device-loss");
        try
        {
            var model = WriteIdentityModel(directory);
            var created = new List<InferenceSession>();
            using var lane = new ModelLane(ModelDevice.Cpu, path => Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)), TimeSpan.FromMinutes(1));
            var attempts = 0;
            var result = await lane.Submit(model, Stage, (session, options) => ++attempts == 1 ? throw new InvalidOperationException(DownloadError) : Identity(session, options, 3f));
            Require(result == 3f && attempts == 2, $"The item runs again and gets its result; ran {attempts} times.");
            Require(created.Count == 2 && lane.Status().DeviceLosses == 1, $"The lane makes one new session after the loss and counts the loss; made {created.Count}.");
            var next = await lane.Submit(model, Stage, (session, options) => Identity(session, options, 5f));
            Require(next == 5f && created.Count == 2, "Later items run on the new session.");
        }
        finally
        {
            DeleteDirectoryWithRetry(directory);
        }
    }

    /// <summary>A session that keeps failing, or a new session that gets no device: the request fails as a device loss, so the caller can move the work.</summary>
    [Fact]
    public async Task ADeviceThatStaysLostFailsTheRunAsALoss()
    {
        var directory = CreateTempDirectory("device-loss");
        try
        {
            var model = WriteIdentityModel(directory);
            var created = new List<InferenceSession>();
            using (var lane = new ModelLane(ModelDevice.Cpu, path => Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)), TimeSpan.FromMinutes(1)))
            {
                var thrown = await RequireThrowsAsync<ModelDeviceLostException>(
                        () => lane.Submit<float>(model, Stage, (_, _) => throw new InvalidOperationException(DownloadError)),
                        "A session that is lost again fails the request as a device loss.");
                Require(ModelDeviceLoss.Is(thrown) && created.Count == 2, $"The failure keeps the device's error, and the lane tried one new session; made {created.Count}.");
            }

            var attempts = 0;
            using (var lane = new ModelLane(ModelDevice.Cpu, path => ++attempts == 1 ? ModelSessions.Open(ModelDevice.Cpu, path, 1) : throw new InvalidOperationException(NoDeviceError), TimeSpan.FromMinutes(1)))
            {
                var thrown = await RequireThrowsAsync<ModelDeviceLostException>(
                        () => lane.Submit<float>(model, Stage, (_, _) => throw new InvalidOperationException(DownloadError)),
                        "A loss while the new session is made fails the run as a device loss.");
                Require(ModelDeviceLoss.Is(thrown) && attempts == 2, $"The lane made one new session and no more; tried {attempts}.");
            }

            var plain = 0;
            using (var lane = new ModelLane(ModelDevice.Cpu, path => { plain++; return ModelSessions.Open(ModelDevice.Cpu, path, 1); }, TimeSpan.FromMinutes(1)))
            {
                await RequireThrowsAsync<InvalidDataException>(
                        () => lane.Submit<float>(model, Stage, (_, _) => throw new InvalidDataException("The picture is cut short.")),
                        "An error of the item fails the item.");
                Require(plain == 1 && lane.Status().DeviceLosses == 0, "An error of the item makes no new session.");
            }
        }
        finally
        {
            DeleteDirectoryWithRetry(directory);
        }
    }

    /// <summary>A device that stays lost: the batch work runs on the CPU, says why, and goes back to the graphics device after the pause.</summary>
    [Fact]
    public async Task TheRuntimeMovesTheWorkToTheCpuWhileTheDeviceStaysLost()
    {
        var directory = CreateTempDirectory("device-loss");
        try
        {
            var model = WriteIdentityModel(directory);
            var graphics = new List<InferenceSession>();
            var now = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
            using var runtime = GraphicsRuntime(directory, graphics);
            runtime.UtcNow = () => now;
            var deviceLost = true;
            var onGraphics = 0;
            var onCpu = 0;

            float Work(InferenceSession session, RunOptions options)
            {
                bool isGraphics;
                lock (graphics)
                {
                    isGraphics = graphics.Contains(session);
                }

                if (isGraphics)
                {
                    onGraphics++;
                    if (deviceLost)
                    {
                        throw new InvalidOperationException(DownloadError);
                    }
                }
                else
                {
                    onCpu++;
                }

                return Identity(session, options, 9f);
            }

            Require(await runtime.RunAsync(model, Stage, Work) == 9f, "The item is not failed: it runs on the CPU.");
            Require(onGraphics == 2 && onCpu == 1, $"The item ran on the graphics device twice and then on the CPU; ran {onGraphics} and {onCpu}.");
            Require(runtime.Status().GpuLost is not null && !runtime.DeviceFor(model).IsGpu, "The status says the graphics device is lost, and the batch work is on the CPU.");

            var made = graphics.Count;
            Require(await runtime.RunAsync(model, Stage, Work) == 9f && graphics.Count == made && onCpu == 2, "Later items run on the CPU at once.");

            deviceLost = false;
            now += ModelRuntime.GpuLostPause + TimeSpan.FromSeconds(1);
            Require(await runtime.RunAsync(model, Stage, Work) == 9f && onGraphics == 3, "After the pause the graphics device takes the work again, without a restart.");
            Require(runtime.Status().GpuLost is null && runtime.DeviceFor(model).IsGpu, "The status no longer says the device is lost.");
        }
        finally
        {
            DeleteDirectoryWithRetry(directory);
        }
    }

    /// <summary>The debug aid that removes the real device: before run N + 1 on a graphics device, and every M runs after that.</summary>
    [Fact]
    public void TheDebugAidRemovesTheDeviceAfterTheFirstRuns()
    {
        var graphics = new ModelDevice(ModelDeviceKind.WebGpu, "Test adapter", new GraphicsAdapter(0, "Test adapter", 0, 0, true));
        string? Environment(string name, string? after, string? every) =>
                name == DebugDeviceLoss.RemoveAfterEnvironmentName ? after : name == DebugDeviceLoss.RemoveEveryEnvironmentName ? every : null;
        try
        {
            if (!DebugDeviceLoss.CompiledIn)
            {
                // A release build has no aid: it never removes the device, whatever the variables say.
                Require(Enumerable.Range(0, 5).All(_ => !DebugDeviceLoss.RemovalDue(graphics, name => Environment(name, "0", "1"))), "A release build never removes the device.");
                return;
            }

            DebugDeviceLoss.Reset();
            var once = Enumerable.Range(0, 5).Select(_ => DebugDeviceLoss.RemovalDue(graphics, name => Environment(name, "2", null))).ToArray();
            Require(once.SequenceEqual(new[] { false, false, true, false, false }), $"One removal after two runs; got {string.Join(", ", once)}.");

            DebugDeviceLoss.Reset();
            var repeated = Enumerable.Range(0, 8).Select(_ => DebugDeviceLoss.RemovalDue(graphics, name => Environment(name, "1", "3"))).ToArray();
            Require(repeated.SequenceEqual(new[] { false, true, false, false, true, false, false, true }), $"A removal after one run and every third run after it; got {string.Join(", ", repeated)}.");

            DebugDeviceLoss.Reset();
            Require(!DebugDeviceLoss.RemovalDue(ModelDevice.Cpu, name => Environment(name, "0", "1")), "A run on the CPU removes nothing.");
            Require(!DebugDeviceLoss.RemovalDue(graphics, _ => null), "Without the variable nothing is removed.");
        }
        finally
        {
            DebugDeviceLoss.Reset();
        }
    }

    /// <summary>A graphics lane whose sessions are CPU sessions, so a test can make them fail as a lost device does.</summary>
    private static ModelRuntime GraphicsRuntime(string directory, List<InferenceSession> graphics)
    {
        var options = new ModelRuntimeOptions(directory, "webgpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(1), 1, CpuWorkers: 1);
        var choice = new ModelDeviceChoice(new ModelDevice(ModelDeviceKind.WebGpu, "Test adapter", new GraphicsAdapter(0, "Test adapter", 0, 0, true)), Array.Empty<GraphicsAdapter>(), null);
        return new ModelRuntime(options, null, choice, GpuCheckProfile.For, null, path => Created(graphics, ModelSessions.Open(ModelDevice.Cpu, path, 1)));
    }

    private static InferenceSession Created(List<InferenceSession> sessions, InferenceSession session)
    {
        lock (sessions)
        {
            sessions.Add(session);
        }

        return session;
    }

    private static float Identity(InferenceSession session, RunOptions options, float value)
    {
        using var input = OrtValue.CreateTensorValueFromMemory(new[] { value, 0f, 0f, 0f }, new long[] { 1, 4 });
        using var outputs = session.Run(options, new[] { "x" }, new[] { input }, new[] { "y" });
        return outputs[0].GetTensorDataAsSpan<float>()[0];
    }
}
