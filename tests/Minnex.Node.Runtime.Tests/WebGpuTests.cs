using System.Diagnostics;
using Minnex.Node.Runtime;
using Microsoft.ML.OnnxRuntime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The graphics adapter through the WebGPU plugin: the check of a graphics session tells disagreements apart, a model
/// whose results disagree runs on the CPU and the runtime says why, every installed model file's WebGPU session gives the
/// CPU's results on the check input, and no model runs where ONNX Runtime does not load.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class WebGpuTests(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("stage", 10);

    /// <summary>The comparison of the check: agreement passes, and each kind of disagreement is named.</summary>
    [Fact]
    public void CheckTellsDisagreementsApart()
    {
        var profile = new GpuCheckProfile(-1f, 1f, 224, 64, 0.999, 1e-3);
        GpuSessionCheck.Outputs Outputs(params (string Name, long[] Shape, float[] Values)[] tensors) =>
                new(tensors.ToDictionary(tensor => tensor.Name, tensor => (tensor.Shape, tensor.Values), StringComparer.Ordinal));
        var rows = new long[] { 2, 3 };
        var cpu = Outputs(("scores", rows, new[] { 0.5f, -0.25f, 2f, 0f, 0f, 0f }));
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", rows, new[] { 0.5f, -0.2502f, 2.0005f, 0f, 0f, 0f })), profile) is null, "Results within the tolerance agree, and two rows of zeros agree.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", rows, new[] { 0.5f, -0.25f, -2f, 0f, 0f, 0f })), profile) is { } flipped && flipped.Contains("cosine", StringComparison.Ordinal), "A row pointing elsewhere is named by its cosine.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", rows, new[] { 0.5f, -0.25f, 2f, 0f, 0.01f, 0f })), profile) is { } zero && zero.Contains("cosine", StringComparison.Ordinal), "A row of zeros on the CPU must stay zero.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", rows, new[] { 0.5f, -0.25f, 2.01f, 0f, 0f, 0f })), profile) is { } scaled && scaled.Contains("differs", StringComparison.Ordinal), "A value off by more than the tolerance of the scale is named.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", rows, new[] { 0.5f, float.NaN, 2f, 0f, 0f, 0f })), profile) is { } nan && nan.Contains("not numbers", StringComparison.Ordinal), "A value that is not a number is named.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("scores", new long[] { 3, 2 }, new[] { 0.5f, -0.25f, 2f, 0f, 0f, 0f })), profile) is { } shape && shape.Contains("shape", StringComparison.Ordinal), "Another shape is named.");
        Require(GpuSessionCheck.Disagreement(cpu, Outputs(("other", rows, new float[6])), profile) is { } missing && missing.Contains("scores", StringComparison.Ordinal), "A missing output is named.");
    }

    /// <summary>
    /// Where ONNX Runtime does not load, a model request fails at once with the reason, as a session failure the callers
    /// turn into the unavailable state, and no lane is asked.
    /// </summary>
    [Fact]
    public async Task ModelsDoNotRunWithoutTheRuntimeLibrary()
    {
        var root = CreateTempDirectory("webgpu-tests");
        try
        {
            var model = WriteIdentityModel(root);
            const string reason = "Local models cannot run on this platform (osx-x64): ONNX Runtime did not load.";
            var choice = new ModelDeviceChoice(ModelDevice.Cpu, Array.Empty<GraphicsAdapter>(), reason)
            {
                Providers = new[] { new ModelExecutionProviderStatus("cpu", "unavailable", reason) },
            };
            using var runtime = new ModelRuntime(new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0), new ModelRegistry(root), choice);
            Require(runtime.UnavailableReason == reason, "The runtime must say why no model runs.");
            var refused = await RequireThrowsAsync<ModelSessionException>(() => runtime.RunAsync(model, Stage, (session, options) => 0), "A model request must fail where ONNX Runtime does not load.");
            Require(refused.Message == reason && runtime.Status().Lanes.All(lane => lane.CompletedRuns == 0 && lane.LoadedSessions.Count == 0), "The failure must carry the reason, and no session is opened.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// A model whose WebGPU results disagree with the CPU's runs on the CPU from then on, with the same results, and the
    /// runtime's status names the model file and the disagreement.
    /// </summary>
    [Fact]
    public async Task DisagreeingModelsRunOnTheCpu()
    {
        var choice = ModelDevices.Choose(ReferenceDevices()[^1]);
        if (choice.Device.Kind != ModelDeviceKind.WebGpu)
        {
            NoAdapter(output, choice.Note);
            return;
        }

        var root = CreateTempDirectory("webgpu-tests");
        try
        {
            var model = WriteIdentityModel(root);
            var options = new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0);

            // The identity model agrees with the CPU to the bit; a cosine above 1 cannot be met.
            using (var agreeing = new ModelRuntime(options, new ModelRegistry(root), choice))
            {
                var result = await agreeing.RunAsync(model, Stage, (session, runOptions) => RunIdentity(session, runOptions, new float[] { 1, 2, 3, 4 }));
                // A CI runner has a software adapter at most, and it may refuse the session: only a real adapter proves this.
                if (agreeing.DeviceFor(model).Kind != ModelDeviceKind.WebGpu && Environment.GetEnvironmentVariable("CI") == "true")
                {
                    output.WriteLine($"WebGPU model checks: unavailable/skip on this runner: {string.Join("; ", agreeing.Status().CpuFallbacks.Values)}");
                    return;
                }

                Require(result.SequenceEqual(new float[] { 1, 2, 3, 4 }) && agreeing.DeviceFor(model).Kind == ModelDeviceKind.WebGpu && agreeing.Status().CpuFallbacks.Count == 0, "A model that passes its check must run on WebGPU.");
            }

            using var runtime = new ModelRuntime(options, new ModelRegistry(root), choice, _ => new GpuCheckProfile(-1f, 1f, 224, 64, 1.1, 1e-3));
            var fallback = await runtime.RunAsync(model, Stage, (session, runOptions) => RunIdentity(session, runOptions, new float[] { 4, 3, 2, 1 }));
            Require(fallback.SequenceEqual(new float[] { 4, 3, 2, 1 }), "Work on a model whose check fails must run on the CPU.");
            Require(runtime.DeviceFor(model).Kind == ModelDeviceKind.Cpu, "The runtime must keep that model on the CPU.");
            var reason = runtime.Status().CpuFallbacks.GetValueOrDefault(Path.GetFullPath(model));
            Require(reason is not null && reason.Contains("identity.onnx", StringComparison.Ordinal) && reason.Contains("disagree", StringComparison.Ordinal), $"The status must say why the model runs on the CPU; got {reason}.");
            Require(runtime.Status().Lanes.First(lane => lane.Device == "webgpu").LoadedSessions.Count == 0, "The disagreeing WebGPU session must be closed.");
            output.WriteLine($"A model whose WebGPU check fails runs on the CPU: {reason}");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>Each installed model file, opened on WebGPU and on the CPU, agrees on the check input. Prints how closely, and how long the check took.</summary>
    [ReferenceFact]
    public void ChecksAgreeOnEveryInstalledModelFile()
    {
        var choice = ModelDevices.Choose(ReferenceDevices()[^1]);
        if (choice.Device.Kind != ModelDeviceKind.WebGpu)
        {
            NoAdapter(output, choice.Note);
            return;
        }

        var device = choice.Device;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var files = new (string ModelId, ModelFileRole Role)[]
        {
            (ModelCatalog.SiglipBaseId, ModelFileRole.VisionModel),
            (ModelCatalog.SiglipBaseId, ModelFileRole.TextModel),
            (ModelCatalog.SensitivityDetectorId, ModelFileRole.Model),
            (ModelCatalog.YunetFaceDetectorId, ModelFileRole.Model),
            (ModelCatalog.AuraFaceId, ModelFileRole.Model),
        };
        foreach (var (modelId, role) in files)
        {
            if (registry.Status(modelId).State == ModelInstallState.NotInstalled)
            {
                output.WriteLine($"{modelId} {role}: not installed; its check is skipped.");
                continue;
            }

            var path = registry.Verify(modelId).PathOf(role);
            var (model, file) = registry.FindFile(path);
            Require(model?.Id == modelId && file?.Role == role, $"The registry must find {modelId} {role} by its path.");
            var profile = GpuCheckProfile.For(model);
            var watch = Stopwatch.StartNew();
            var session = ModelSessions.Open(device, path, 0, file!.CpuNodes);
            var opened = watch.Elapsed;
            try
            {
                GpuSessionCheck.Outputs cpu;
                using (var cpuSession = ModelSessions.Open(ModelDevice.Cpu, path, 0))
                {
                    cpu = GpuSessionCheck.Run(cpuSession, profile);
                }

                var reference = watch.Elapsed - opened;
                GpuSessionCheck.Outputs gpu;
                lock (ModelSessions.RunGate(device)!)
                {
                    gpu = GpuSessionCheck.Run(session, profile);
                }

                var measured = cpu.Tensors.Select(entry => (Name: entry.Key, Result: GpuSessionCheck.Measure(entry.Value, gpu.Tensors[entry.Key]))).ToArray();
                output.WriteLine($"{modelId} {role} on {device.Name}: WebGPU session {opened.TotalSeconds:F1} s, CPU reference {reference.TotalSeconds:F1} s, whole check {watch.Elapsed.TotalSeconds:F1} s; "
                        + string.Join("; ", measured.Select(entry => $"{entry.Name} [{string.Join('x', cpu.Tensors[entry.Name].Shape)}] lowest cosine {entry.Result.LowestCosine:F7}, difference {entry.Result.RelativeDifference:E2} of scale")));
                var disagreement = GpuSessionCheck.Disagreement(cpu, gpu, profile);
                Require(disagreement is null, $"{modelId} {role} must give the CPU's results on WebGPU: {disagreement}");
            }
            finally
            {
                ModelSessions.Close(device, session);
            }
        }
    }

    private static float[] RunIdentity(InferenceSession session, RunOptions options, float[] values)
    {
        using var input = OrtValue.CreateTensorValueFromMemory(values, new long[] { 1, 4 });
        using var outputs = session.Run(options, new[] { "x" }, new[] { input }, new[] { "y" });
        return outputs[0].GetTensorDataAsSpan<float>().ToArray();
    }
}
