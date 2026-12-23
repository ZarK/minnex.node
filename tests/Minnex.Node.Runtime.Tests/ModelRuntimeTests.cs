using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;
using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

public sealed class ModelRuntimeTests
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("stage", 10);

    // The priorities of the caller's stages that the lane tests play: image embeddings, the sensitivity check and
    // the image readings, and the text side of the readings, which is preparation work.
    private const int EmbedImagePriority = 30;
    private const int SensitivityPriority = 31;
    private const int ReadImagePriority = 32;
    private static readonly ModelWorkPriority TextPreparation = ModelWorkPriority.Preparation("read_image");

    private static void Require(bool condition, string message) =>
                    ModelTestSupport.Require(condition, message);

    [Fact]
    public void CatalogPinsEveryFileBySizeAndChecksum()
    {
        var models = ModelCatalog.Models;
        Require(models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() == models.Count, "Model ids must be unique.");
        foreach (var model in models)
        {
            Require(model.Files.Count > 0, $"{model.Id} must name its files.");
            Require(model.Files.Select(file => file.RelativePath).Distinct(StringComparer.Ordinal).Count() == model.Files.Count, $"{model.Id} must name each file once.");
            var isFirstPartyNonCommercial = model.Id is ModelCatalog.FaceAgeHeadId or ModelCatalog.FaceAgeVisionId;
            Require(
                isFirstPartyNonCommercial ? model.Licence == "CC-BY-NC-4.0" : model.Licence is "Apache-2.0" or "MIT",
                $"{model.Id} must carry a licence that fits the product; got {model.Licence}.");
            Require(!string.IsNullOrWhiteSpace(model.Source) && !string.IsNullOrWhiteSpace(model.DisplayName), $"{model.Id} must record its source and name.");
            foreach (var file in model.Files)
            {
                Require(file.ByteSize > 0, $"{model.Id}/{file.RelativePath} must pin its size.");
                Require(file.Sha256.Length == 64 && file.Sha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'), $"{model.Id}/{file.RelativePath} must pin a lowercase SHA-256.");
                Require(!file.RelativePath.Contains('\\') && !Path.IsPathRooted(file.RelativePath) && !file.RelativePath.Contains(".."), $"{model.Id}/{file.RelativePath} must be a relative path with forward slashes.");
            }
        }

        foreach (var model in ModelCatalog.ImageModels)
        {
            Require(model.InputSize is > 0 && model.EmbeddingDimension is > 0, $"{model.Id} must record its input size and embedding dimension.");
            Require(model.LogitScale is > 0 && model.LogitBias is < 0, $"{model.Id} must record its logit scale and bias.");
            Require(model.Revision.Length == 40 && model.Pack!.Files.All(file => file.Url.Contains($"/resolve/{model.Revision}/", StringComparison.Ordinal)), $"{model.Id} must pin its files to one upstream commit.");
            foreach (var role in new[] { ModelFileRole.VisionModel, ModelFileRole.TextModel, ModelFileRole.Tokenizer, ModelFileRole.Preprocessor })
            {
                Require(model.Files.Count(file => file.Role == role) == 1, $"{model.Id} must have one {role} file.");
            }
        }

        Require(ModelCatalog.ImageModels.Any(model => model.Id == ModelCatalog.DefaultImageModelId), "The default image model must be a SigLIP 2 model of the catalog.");
        Require(ModelCatalog.Find(ModelCatalog.SensitivityDetectorId).Revision.StartsWith("8587de9", StringComparison.Ordinal), "The sensitivity check classifier must be pinned to its reviewed revision.");
        RequireThrows<ArgumentException>(() => ModelCatalog.Find("no-such-model"), "An unknown model id must be rejected.");
    }

    [Fact]
    public void StoreRootAndRuntimeOptionsComeFromConfiguration()
    {
        var configured = Path.Combine(Path.GetTempPath(), "minnex-packs");
        Require(PackStoreRoot.Resolve(name => name == PackStoreRoot.EnvironmentName ? $"  {configured}  " : null) == Path.GetFullPath(configured), "MINNEX_PACKS_DIR must name the pack store.");
        var fallback = PackStoreRoot.Resolve(_ => null);
        var expected = OperatingSystem.IsWindows() ? Path.Combine("Minnex", "Packs")
            : OperatingSystem.IsMacOS() ? Path.Combine("Application Support", "Minnex", "Packs")
            : Path.Combine("minnex", "packs");
        Require(fallback.EndsWith(expected, StringComparison.Ordinal), $"Without configuration the pack store must be the OS default of the storage contract; got {fallback}.");
        if (OperatingSystem.IsWindows())
        {
            var local = Path.Combine(Path.GetTempPath(), "local-app-data");
            Require(PackStoreRoot.Resolve(name => name == "LOCALAPPDATA" ? local : null) == Path.Combine(local, "Minnex", "Packs"), "On Windows the pack store is in %LOCALAPPDATA%.");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var local = Path.Combine(Path.GetTempPath(), "mac-home");
            Require(PackStoreRoot.Resolve(name => name == "HOME" ? local : null) == Path.Combine(local, "Library", "Application Support", "Minnex", "Packs"), "On macOS the pack store follows HOME.");
            Require(PackStoreRoot.LocationsFile(name => name == "HOME" ? local : null) == Path.Combine(local, "Library", "Application Support", "Minnex", "locations.json"), "On macOS locations.json follows HOME.");
        }

        var defaults = ModelRuntimeOptions.FromEnvironment(_ => null);
        Require(defaults.ImageModelId == ModelCatalog.SiglipBaseId, "Imports read with the SigLIP 2 base model.");
        Require(defaults.SessionIdleTimeout == TimeSpan.FromMinutes(5) && defaults.CpuThreads == 0 && defaults.DeviceSetting is null, "The runtime defaults must be five idle minutes, ONNX Runtime's CPU threads and automatic device choice.");

        var values = new Dictionary<string, string>
        {
            [ModelRuntimeOptions.SessionIdleSecondsEnvironmentName] = "45",
            [ModelRuntimeOptions.CpuThreadsEnvironmentName] = "6",
            [ModelDevices.EnvironmentName] = "cpu",
        };
        var configuredOptions = ModelRuntimeOptions.FromEnvironment(name => values.GetValueOrDefault(name));
        Require(configuredOptions.SessionIdleTimeout == TimeSpan.FromSeconds(45) && configuredOptions.CpuThreads == 6 && configuredOptions.DeviceSetting == "cpu", "The runtime options must follow the environment.");
        RequireThrows<ArgumentException>(() => ModelRuntimeOptions.FromEnvironment(name => name == ModelRuntimeOptions.CpuThreadsEnvironmentName ? "-2" : null), "A negative thread count must be rejected.");
        RequireThrows<ArgumentException>(() => ModelRuntimeOptions.FromEnvironment(name => name == ModelRuntimeOptions.SessionIdleSecondsEnvironmentName ? "0" : null), "A session idle timeout of zero must be rejected, not replaced by the default.");
    }

    [Fact]
    public void RegistryReportsEachInstallState()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var weights = Encoding.UTF8.GetBytes("weights of a test model");
            var settings = Encoding.UTF8.GetBytes("{\"scale\": 1}");
            var definition = new ModelDefinition(
                    "test-model",
                    "Test model",
                    ModelKind.SensitivityDetector,
                    "test-model",
                    "MIT",
                    "test",
                    "test-revision",
                    new[]
                    {
                        new ModelFileDefinition("model.onnx", ModelFileRole.Model, weights.Length, Sha256(weights)),
                        new ModelFileDefinition("nested/config.json", ModelFileRole.Config, settings.Length, Sha256(settings)),
                    });
            var registry = new ModelRegistry(root, new[] { definition });
            var missing = registry.Status("test-model");
            Require(missing.State == ModelInstallState.NotInstalled && missing.Reason!.Contains("model.onnx", StringComparison.Ordinal) && missing.Reason.Contains("nested/config.json", StringComparison.Ordinal), $"A model without its files must be not installed, naming them; got {missing.State}: {missing.Reason}.");
            var notInstalled = RequireThrows<ModelUnavailableException>(() => registry.Verify("test-model"), "Loading a missing model must fail.");
            Require(notInstalled.State == ModelInstallState.NotInstalled && notInstalled.ModelId == "test-model", "The failure must carry the not-installed state.");

            var directory = Path.Combine(root, "test-model");
            Directory.CreateDirectory(Path.Combine(directory, "nested"));
            File.WriteAllBytes(Path.Combine(directory, "model.onnx"), weights);
            File.WriteAllBytes(Path.Combine(directory, "nested", "config.json"), settings);
            Require(registry.Status("test-model").State == ModelInstallState.Installed, "Present files with their pinned sizes must read as installed before they are checked.");

            var verified = registry.Verify("test-model");
            Require(verified.PathOf(ModelFileRole.Config) == Path.Combine(directory, "nested", "config.json"), "A verified model must resolve its files in its folder of the pack store.");
            Require(registry.Status("test-model").State == ModelInstallState.Ready, "A checked model must be ready.");

            // Same size, other bytes: found when the file changed on disk.
            var tampered = (byte[])weights.Clone();
            tampered[0] ^= 0x20;
            File.WriteAllBytes(Path.Combine(directory, "model.onnx"), tampered);
            File.SetLastWriteTimeUtc(Path.Combine(directory, "model.onnx"), DateTime.UtcNow.AddMinutes(1));
            Require(registry.Status("test-model").State == ModelInstallState.Installed, "A changed file must be checked again.");
            var failed = RequireThrows<ModelUnavailableException>(() => registry.Verify("test-model"), "A file with other bytes must not load.");
            Require(failed.State == ModelInstallState.Failed && failed.Message.Contains("SHA-256", StringComparison.Ordinal), $"A checksum mismatch must fail the model; got {failed.State}: {failed.Message}.");
            Require(registry.Status("test-model").State == ModelInstallState.Failed, "A model whose file failed its check must read as failed.");

            File.WriteAllBytes(Path.Combine(directory, "model.onnx"), weights);
            File.SetLastWriteTimeUtc(Path.Combine(directory, "model.onnx"), DateTime.UtcNow.AddMinutes(2));
            Require(registry.Verify("test-model").Id == "test-model" && registry.Status("test-model").State == ModelInstallState.Ready, "A repaired file must load again.");

            File.WriteAllBytes(Path.Combine(directory, "nested", "config.json"), Encoding.UTF8.GetBytes("{}"));
            var wrongSize = registry.Status("test-model");
            Require(wrongSize.State == ModelInstallState.Failed && wrongSize.Reason!.Contains("bytes", StringComparison.Ordinal), $"A file of another size must fail without hashing; got {wrongSize.State}: {wrongSize.Reason}.");
            Require(RequireThrows<ModelUnavailableException>(() => registry.Verify("test-model"), "A file of another size must not load.").State == ModelInstallState.Failed, "The size failure must carry the failed state.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void ConcurrentVerificationsShareOneCheck()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var bytes = new byte[8 << 20];
            new Random(7).NextBytes(bytes);
            var definition = new ModelDefinition("large-model", "Large model", ModelKind.FaceDetector, "large", "MIT", "test", "test-revision", new[] { new ModelFileDefinition("model.onnx", ModelFileRole.Model, bytes.Length, Sha256(bytes)) });
            Directory.CreateDirectory(Path.Combine(root, "large"));
            File.WriteAllBytes(Path.Combine(root, "large", "model.onnx"), bytes);
            var registry = new ModelRegistry(root, new[] { definition });
            var loaded = Enumerable.Range(0, 8).AsParallel().Select(_ => registry.Verify("large-model")).ToArray();
            Require(loaded.All(model => model.Id == "large-model") && registry.Status("large-model").State == ModelInstallState.Ready, "Concurrent loads must all get the verified model.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void DeviceChoicePrefersTheDiscreteAdapter()
    {
        var adapters = new[]
        {
            new GraphicsAdapter(0, "Integrated graphics", 0x1002, 0x164E, IsDiscrete: false),
            new GraphicsAdapter(1, "Discrete graphics", 0x10DE, 0x2684, IsDiscrete: true),
        };
        var library = new ModelRuntimeLibraryStatus(true, new[] { ModelRuntimeLibrary.CpuProvider }, null);
        var loads = 0;
        WebGpuStatus Plugin(IReadOnlyList<GraphicsAdapter> found)
        {
            loads++;
            return new WebGpuStatus(true, "plugin", found, null);
        }

        var platform = ModelDevices.CurrentPlatform;
        var automatic = ModelDevices.Choose(platform, null, () => Plugin(adapters), () => library);
        Require(automatic.Device is { Kind: ModelDeviceKind.WebGpu, Adapter.Index: 1, Name: "Discrete graphics" } && automatic.Adapters.Count == 2, $"Automatic choice must take the discrete adapter through WebGPU; got {automatic.Device.Key} ({automatic.Note}).");
        Require(ModelDevices.Choose(platform, "webgpu", () => Plugin(adapters), () => library).Device.Adapter!.Index == 1, "The webgpu setting must take the same adapter.");
        var untold = ModelDevices.Choose(platform, "auto", () => Plugin(adapters.Select(adapter => adapter with { IsDiscrete = null }).ToArray()), () => library);
        Require(untold.Device.Adapter!.Index == 0, "Where the platform does not tell adapters apart, the first one must run the work.");
        var before = loads;
        var cpu = ModelDevices.Choose(platform, "cpu", () => Plugin(adapters), () => library);
        Require(cpu.Device.Kind == ModelDeviceKind.Cpu && loads == before, "The cpu setting must keep model work on the CPU without loading the WebGPU plugin.");
        Require(cpu.Providers.Single(provider => provider.Name == "webgpu") is { State: "unavailable", Reason: { Length: > 0 } }, "Without the plugin loaded, WebGPU must say why it does not run.");
        var none = ModelDevices.Choose(platform, null, () => new WebGpuStatus(false, "plugin", Array.Empty<GraphicsAdapter>(), "WebGPU found no graphics adapter."), () => library);
        Require(none.Device.Kind == ModelDeviceKind.Cpu && none.Note == "WebGPU found no graphics adapter." && none.Providers.Single(provider => provider.Name == "webgpu") is { State: "unavailable", Reason: "WebGPU found no graphics adapter." }, "Without an adapter the work must stay on the CPU, with WebGPU's reason.");
        RequireThrows<ArgumentException>(() => ModelDevices.Choose("gpu-please"), "An unknown device setting must be rejected.");
        RequireThrows<ArgumentException>(() => ModelDevices.Choose("directml:0"), "A DirectML setting must be rejected: WebGPU runs the graphics adapter.");
    }

    /// <summary>The WebGPU plugin of this build loads from beside the application and lists its adapters in order.</summary>
    [Fact]
    public void WebGpuPluginListsTheAdapters()
    {
        var status = WebGpuProvider.Status;
        if (!status.Available)
        {
            Console.WriteLine($"WebGPU plugin: unavailable/skip ({status.Reason}).");
            return;
        }

        Require(status.LibraryPath is not null && Path.GetFullPath(status.LibraryPath).StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase), $"The WebGPU plugin must load from beside the application; got {status.LibraryPath}.");
        Require(status.Adapters.Count > 0 && status.Adapters.Select(adapter => adapter.Index).SequenceEqual(Enumerable.Range(0, status.Adapters.Count)), "Adapters must carry their place in the plugin's list.");
        Require(status.Adapters.All(adapter => !string.IsNullOrWhiteSpace(adapter.Name)), "Each adapter must have a name.");
        Console.WriteLine("WebGPU adapters: " + string.Join("; ", status.Adapters.Select(adapter => $"{adapter.Index} {adapter.Name} {adapter.VendorId:X4}:{adapter.DeviceId:X4}{(adapter.IsDiscrete is { } discrete ? discrete ? " discrete" : " integrated" : string.Empty)}")));
    }

    [Fact]
    public async Task LaneRunsBackgroundWorkInPriorityOrder()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var order = new ConcurrentQueue<string>();
            var work = new[] { ("face", 20), ("embed", 10), ("detector", 10) }
                    .Select(entry => lane.Submit(model, ModelWorkPriority.Background(entry.Item1, entry.Item2), (session, options) =>
                    {
                        order.Enqueue(entry.Item1);
                        return RunIdentity(session, options, new float[] { 1, 2, 3, 4 });
                    }))
                    .ToArray();
            Require(lane.Status().PendingBackground == 3 && lane.Status().RunningBackground == "blocker", "Queued work must wait while the lane runs a batch.");
            hold.Release();
            await hold.Blocker;
            var outputs = await Task.WhenAll(work);
            Require(order.SequenceEqual(new[] { "embed", "detector", "face" }), $"The lane must run the better priority first and equal priorities in arrival order; got {string.Join(", ", order)}.");
            Require(outputs.All(output => output.SequenceEqual(new float[] { 1, 2, 3, 4 })), "Each request must get its own inference result.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task LaneBoundsHowLongBackgroundWorkWaits()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var order = new ConcurrentQueue<string>();
            var remaining = 12;
            var urgent = new List<Task<int>>();
            Task<int> SubmitUrgent()
            {
                // Each urgent run queues the next one, so urgent work always waits beside the slow stage.
                return lane.Submit(model, ModelWorkPriority.Background("urgent", 0), (session, options) =>
                {
                    order.Enqueue("urgent");
                    if (Interlocked.Decrement(ref remaining) > 0)
                    {
                        lock (urgent)
                        {
                            urgent.Add(SubmitUrgent());
                        }
                    }

                    return 0;
                });
            }

            var slow = lane.Submit(model, ModelWorkPriority.Background("slow", 50), (session, options) =>
            {
                order.Enqueue("slow");
                return 0;
            });
            lock (urgent)
            {
                urgent.Add(SubmitUrgent());
                urgent.Add(SubmitUrgent());
            }

            hold.Release();
            await hold.Blocker;
            await slow;
            while (true)
            {
                Task<int>[] pending;
                lock (urgent)
                {
                    pending = urgent.ToArray();
                }

                await Task.WhenAll(pending);
                lock (urgent)
                {
                    if (urgent.Count == pending.Length)
                    {
                        break;
                    }
                }
            }

            var ran = order.ToArray();
            var before = Array.IndexOf(ran, "slow");
            Require(before == ModelLane.MaxPassOvers, $"A stage must wait at most {ModelLane.MaxPassOvers} runs of better-priority work; it waited {before}: {string.Join(", ", ran)}.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// A lane with more work than it can run gives the better priority (the image batches of the
    /// readings) its batches first, and the worse priority (faces) one batch after every
    /// <see cref="ModelLane.MaxPassOvers"/> batches of better work: waiting face batches do not all
    /// run at once, and they never wait longer.
    /// </summary>
    [Fact]
    public async Task ABusyLaneRunsReadingsFirstAndFacesBetweenThem()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var order = new ConcurrentQueue<string>();
            Task<int> Run(string name, int priority) => lane.Submit(model, ModelWorkPriority.Background(name, priority), (session, options) =>
            {
                order.Enqueue(name);
                return 0;
            });

            var work = new List<Task<int>> { Run("faces1", 50), Run("faces2", 50) };
            work.AddRange(Enumerable.Range(1, 6).Select(index => Run($"embed{index}", EmbedImagePriority)));
            hold.Release();
            await hold.Blocker;
            await Task.WhenAll(work);
            var ran = order.ToArray();
            Require(
                    ran.SequenceEqual(new[] { "embed1", "embed2", "embed3", "faces1", "embed4", "embed5", "embed6", "faces2" }),
                    $"The readings run first and each face batch gets its turn after {ModelLane.MaxPassOvers} of them; got {string.Join(", ", ran)}.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// The session of a model file starts to open when its first request is queued, not when the lane
    /// gets to that request, so the first batches of several models do not wait for each other's session.
    /// </summary>
    [Fact]
    public async Task SessionsOpenWhileTheirFirstRequestWaits()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            var other = WriteIdentityModel(root, "other.onnx");
            var opened = new ConcurrentQueue<string>();
            using var lane = new ModelLane(
                    ModelDevice.Cpu,
                    path =>
                    {
                        opened.Enqueue(Path.GetFileName(path));
                        return new InferenceSession(path);
                    },
                    TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var waiting = lane.Submit(other, ModelWorkPriority.Background("sensitivity_check", SensitivityPriority), (session, options) => RunIdentity(session, options, new float[] { 2, 7, 1, 8 }));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!opened.Contains("other.onnx") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Require(opened.Contains("other.onnx") && !waiting.IsCompleted, "The session of a queued request's model opens while the lane still runs other work.");
            hold.Release();
            await hold.Blocker;
            Require((await waiting).SequenceEqual(new float[] { 2, 7, 1, 8 }), "The request runs on the session that was opened for it.");
            Require(opened.Count(name => name == "other.onnx") == 1, "The session opened ahead is the one the request uses.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// Preparation work, such as the text side of the readings, runs before every waiting stage batch,
    /// even one that was passed over as often as the lane allows; the passed-over batches run right
    /// after it, in arrival order.
    /// </summary>
    [Fact]
    public async Task PreparationWorkRunsBeforeStageBatches()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var order = new ConcurrentQueue<string>();
            var preparation = new List<Task<int>>();
            Task<int> Run(string name, ModelWorkPriority priority) => lane.Submit(model, priority, (session, options) =>
            {
                order.Enqueue(name);
                return 0;
            });

            var embed = Run("embed", ModelWorkPriority.Background("embed_image", EmbedImagePriority));
            var faces = Run("faces", ModelWorkPriority.Background("detect_faces", 50));
            var urgent = new List<Task<int>> { Run("urgent", ModelWorkPriority.Background("urgent", 0)), Run("urgent", ModelWorkPriority.Background("urgent", 0)) };
            urgent.Add(lane.Submit(model, ModelWorkPriority.Background("urgent", 0), (session, options) =>
            {
                // The stage batches have now been passed over as often as the lane allows.
                order.Enqueue("urgent");
                lock (preparation)
                {
                    preparation.Add(Run("text", TextPreparation));
                    preparation.Add(Run("text", TextPreparation));
                }

                return 0;
            }));
            hold.Release();
            await Task.WhenAll(urgent.Append(embed).Append(faces).Append(hold.Blocker));
            Task<int>[] queued;
            lock (preparation)
            {
                queued = preparation.ToArray();
            }

            await Task.WhenAll(queued);
            var ran = order.ToArray();
            Require(TextPreparation.Kind == ModelWorkKind.Preparation, "The text side of the readings is preparation work.");
            Require(
                    ran.SequenceEqual(new[] { "urgent", "urgent", "urgent", "text", "text", "embed", "faces" }),
                    $"Preparation work must run before passed-over stage batches, which then run in arrival order; got {string.Join(", ", ran)}.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// The batches of preparation work are queued together, so a stage batch that waits beside them
    /// runs only after the last one; a stage's own batches still wait their turn one by one.
    /// </summary>
    [Fact]
    public async Task PreparationWorkQueuesAllItsBatchesAtOnce()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            // One CPU worker: the order in which a lane takes its requests shows only when they all wait for one worker.
            var options = new ModelRuntimeOptions(root, "cpu", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0, CpuWorkers: 1);
            using var runtime = new ModelRuntime(options, new ModelRegistry(root));
            long CompletedCpuRuns() => runtime.Status().Lanes.Single(lane => lane.Device == ModelDevice.Cpu.Key).CompletedRuns;
            async Task<long> RunsBeforeStageBatch(ModelWorkPriority priority)
            {
                var release = new ManualResetEventSlim();
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = runtime.RunAsync(model, Stage, (session, runOptions) =>
                {
                    started.SetResult();
                    release.Wait();
                    return 0;
                }, onCpu: true);
                await started.Task;
                var before = CompletedCpuRuns();
                var stage = runtime.RunAsync(model, ModelWorkPriority.Background("embed_image", EmbedImagePriority), (session, runOptions) => CompletedCpuRuns(), onCpu: true);
                var rows = Enumerable.Range(0, 4).Select(row => new float[] { row, 1, 2, 3 }).ToArray();
                var batches = ModelBatchRunner.RunAsync(runtime, model, "x", "y", rows, 4, new long[] { 4 }, batchSize: 1, outputWidth: 4, priority, CancellationToken.None, normalize: false, onCpu: true);
                release.Set();
                var runsBeforeStage = await stage - before;
                var outputs = await batches;
                await hold;
                Require(outputs.Select(output => output[0]).SequenceEqual(new float[] { 0, 1, 2, 3 }), "Each row must get its own output, in order.");
                return runsBeforeStage;
            }

            var preparation = await RunsBeforeStageBatch(TextPreparation);
            Require(preparation == 5, $"The held run and all four preparation batches must run before the stage batch; {preparation} ran.");
            var background = await RunsBeforeStageBatch(ModelWorkPriority.Background("read_image", ReadImagePriority));
            Require(background < 5, $"A stage's batches are submitted one by one; {background} runs came before the other stage's batch.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task InteractiveWorkNeverWaitsForBackgroundWork()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            var queued = lane.Submit(model, Stage, (session, options) => 0);
            var query = lane.Submit(model, ModelWorkPriority.Interactive("search.photos"), (session, options) => RunIdentity(session, options, new float[] { 5, 6, 7, 8 }));
            var finished = await Task.WhenAny(query, Task.Delay(TimeSpan.FromSeconds(20)));
            Require(ReferenceEquals(finished, query), "An interactive request must run while a background batch holds the lane.");
            Require((await query).SequenceEqual(new float[] { 5, 6, 7, 8 }) && !hold.Blocker.IsCompleted && !queued.IsCompleted, "The interactive result must arrive before the background work.");
            hold.Release();
            await Task.WhenAll(hold.Blocker, queued);
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task CancelledWorkLeavesTheQueueAndStopsARun()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            using var hold = await HoldBackgroundAsync(lane, model);
            using var waitingSource = new CancellationTokenSource();
            var ran = false;
            var waiting = lane.Submit(model, Stage, (session, options) => ran = true, waitingSource.Token);
            waitingSource.Cancel();
            await RequireThrowsAsync<OperationCanceledException>(() => waiting, "A cancelled waiting request must end cancelled.");
            Require(lane.Status().PendingBackground == 0, "A cancelled request must leave the queue.");

            // Work cancelled before it was submitted ends at once, not when the running batch ends.
            var cancelledBefore = lane.Submit(model, Stage, (session, options) => ran = true, waitingSource.Token);
            Require(cancelledBefore.IsCanceled && lane.Status().PendingBackground == 0 && !hold.Blocker.IsCompleted, "Work submitted with a cancelled token must end cancelled without waiting in the queue.");
            hold.Release();
            await hold.Blocker;
            await RequireThrowsAsync<OperationCanceledException>(() => cancelledBefore, "Work submitted with a cancelled token must end cancelled.");
            Require(!ran, "A cancelled request must never run.");

            // A running inference sees the cancellation through its run options.
            using var runningSource = new CancellationTokenSource();
            using var started = new ManualResetEventSlim();
            var running = lane.Submit(model, Stage, (session, options) =>
            {
                started.Set();

                // Stands for a long inference: it runs once the cancellation reached the run options.
                SpinWait.SpinUntil(() => options.Terminate, TimeSpan.FromSeconds(10));
                return RunIdentity(session, options, new float[] { 1, 1, 1, 1 });
            }, runningSource.Token);
            started.Wait();
            runningSource.Cancel();
            await RequireThrowsAsync<OperationCanceledException>(() => running, "A cancelled running inference must be terminated and end cancelled.");
            var after = await lane.Submit(model, Stage, (session, options) => RunIdentity(session, options, new float[] { 2, 2, 2, 2 }));
            Require(after.SequenceEqual(new float[] { 2, 2, 2, 2 }), "The session must run again after a terminated inference.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task LaneKeepsOneSessionPerModelUntilIdle()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            var other = WriteIdentityModel(root, "other.onnx");
            var now = new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);
            var created = 0;
            using var lane = new ModelLane(
                    ModelDevice.Cpu,
                    path =>
                    {
                        Interlocked.Increment(ref created);
                        return new InferenceSession(path);
                    },
                    TimeSpan.FromMinutes(1),
                    () => now);
            var first = await lane.Submit(model, Stage, (session, options) => session);
            var second = await lane.Submit(model, ModelWorkPriority.Interactive("query"), (session, options) => session);
            var third = await lane.Submit(other, Stage, (session, options) => session);
            Require(ReferenceEquals(first, second) && !ReferenceEquals(first, third) && created == 2, "The lane must keep one session per model file for all its requests.");
            Require(lane.Status().LoadedSessions.Count == 2, "Both sessions must stay loaded while they have work.");

            now = now.AddSeconds(30);
            await lane.Submit(other, Stage, (session, options) => 0);
            now = now.AddSeconds(40);
            lane.CloseIdleSessions();
            var loaded = lane.Status().LoadedSessions;
            Require(loaded.Count == 1 && loaded[0] == Path.GetFullPath(other), $"Only the session idle for the timeout must close; got {string.Join(", ", loaded)}.");

            var reopened = await lane.Submit(model, Stage, (session, options) => session);
            Require(!ReferenceEquals(reopened, first) && created == 3, "A closed session must be created again when work comes back.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task SessionFailuresFailTheRequestAndLeaveTheLaneUsable()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            var broken = Path.Combine(root, "broken.onnx");
            File.WriteAllBytes(broken, Encoding.UTF8.GetBytes("not an onnx model"));
            using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
            var failure = await RequireThrowsAsync<ModelSessionException>(() => lane.Submit(broken, Stage, (session, options) => 0), "A model file that does not load must fail its request with a session failure.");
            Require(failure.Message.Contains("broken.onnx", StringComparison.Ordinal), "The session failure must name the file.");
            var output = await lane.Submit(model, Stage, (session, options) => RunIdentity(session, options, new float[] { 3, 1, 4, 1 }));
            Require(output.SequenceEqual(new float[] { 3, 1, 4, 1 }) && lane.Status().LoadedSessions.Count == 1, "The lane must keep serving other models after a session failure.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task RuntimeFallsBackToTheCpuWhenTheGpuSessionFails()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            var model = WriteIdentityModel(root);
            var missingAdapter = new GraphicsAdapter(999, "Missing adapter", 0x10DE, 0, true);
            var choice = new ModelDeviceChoice(new ModelDevice(ModelDeviceKind.WebGpu, missingAdapter.Name, missingAdapter), new[] { missingAdapter }, null);
            var options = new ModelRuntimeOptions(root, "auto", ModelCatalog.SiglipBaseId, TimeSpan.FromMinutes(5), 0);
            using var runtime = new ModelRuntime(options, new ModelRegistry(root), choice);
            Require(runtime.DeviceFor(model).IsGpu, "Batch work must go to the graphics adapter first.");
            var output = await runtime.RunAsync(model, Stage, (session, runOptions) => RunIdentity(session, runOptions, new float[] { 9, 8, 7, 6 }));
            Require(output.SequenceEqual(new float[] { 9, 8, 7, 6 }), "Work whose graphics session fails must run on the CPU.");
            Require(!runtime.DeviceFor(model).IsGpu && runtime.Status().CpuFallbacks.ContainsKey(Path.GetFullPath(model)), "The runtime must remember the CPU fallback of that model file.");
            var cpuOnly = await runtime.RunAsync(model, ModelWorkPriority.Interactive("query"), (session, runOptions) => RunIdentity(session, runOptions, new float[] { 1, 0, 0, 1 }), onCpu: true);
            Require(cpuOnly.SequenceEqual(new float[] { 1, 0, 0, 1 }), "Work that asks for the CPU must run there.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void SearchPromptFollowsTheQueryRule()
    {
        Require(SiglipTextEncoder.SearchPrompt("  Sunset  ") == "this is a photo of sunset.", "A short query must be read as a lower-cased caption.");
        Require(SiglipTextEncoder.SearchPrompt("Red car in the snow") == "this is a photo of red car in the snow.", "Five words must still be read as a caption.");
        Require(SiglipTextEncoder.SearchPrompt("our old turquoise car parked by the fjord") == "our old turquoise car parked by the fjord", "More than six words must be used as written, lower-cased.");
        var longQuery = string.Join(' ', Enumerable.Repeat("word", 60));
        Require(SiglipTextEncoder.SearchPrompt(longQuery) == longQuery[..SiglipTextEncoder.MaxQueryCharacters], "A long query must be cut to 200 characters.");
        var emoji = new string('a', 199) + "\U0001F436\U0001F436";
        var cut = SiglipTextEncoder.SearchPrompt(emoji);
        Require(cut == $"this is a photo of {new string('a', 199)}\U0001F436.", "The cut must count characters, never splitting one in two.");
    }

    /// <summary>
    /// A small tokenizer.json of the SigLIP 2 kind, with both forms of merges, gives the ids that
    /// the reference tokenizers library gives: merges by rank, byte fallback, fused unknown
    /// characters, added tokens, the end token, padding and the cut to a fixed length.
    /// </summary>
    [Fact]
    public void TokenizerMatchesTheReferenceOnASmallVocabulary()
    {
        var expected = new (string Text, int[] Ids, int[] Cut)[]
        {
            ("abc", new[] { 264, 1 }, new[] { 264, 1 }),
            ("ab abc", new[] { 263, 257, 264, 1 }, new[] { 263, 257, 264, 1 }),
            ("a  b", new[] { 258, 271, 259, 1 }, new[] { 258, 271, 259, 1 }),
            ("abcd", new[] { 270, 1 }, new[] { 270, 1 }),
            ("abcde", new[] { 270, 262, 1 }, new[] { 270, 262, 1 }),
            ("xy", new[] { 122, 123, 1 }, new[] { 122, 123, 1 }),
            ("zz top", new[] { 2, 257, 118, 113, 114, 1 }, new[] { 2, 257, 118, 113, 114, 1 }),
            ("aZzb", new[] { 258, 2, 259, 1 }, new[] { 258, 2, 259, 1 }),
            ("ab\n\ncd<b>a\n", new[] { 263, 274, 267, 272, 258, 273, 1 }, new[] { 263, 274, 267, 272, 258, 273, 1 }),
            (string.Empty, new[] { 1 }, new[] { 1 }),
            ("é ø å", new[] { 275, 257, 276, 257, 196, 166, 1 }, new[] { 275, 257, 276, 257, 196, 166, 1 }),
            ("bcd abcd abcd abcd abcd abcd", new[] { 268, 261, 257, 270, 257, 270, 257, 270, 257, 270, 257, 270, 1 }, new[] { 268, 261, 257, 270, 257, 270, 257, 270, 257, 270, 257, 270, 1 }),
            ("a b c d e a b c d e", new[] { 258, 257, 259, 257, 260, 257, 261, 257, 262, 265, 257, 259, 257, 260, 257, 261, 257, 262, 1 }, new[] { 258, 257, 259, 257, 260, 257, 261, 257, 262, 265, 257, 259, 257, 260, 257, 1 }),
        };
        var root = CreateTempDirectory("model-tests");
        try
        {
            foreach (var mergesAsPairs in new[] { true, false })
            {
                var path = Path.Combine(root, mergesAsPairs ? "pairs.json" : "strings.json");
                File.WriteAllText(path, SmallTokenizerJson(mergesAsPairs), new UTF8Encoding(false));
                var tokenizer = SiglipTokenizer.Load(path);
                Require(tokenizer.PaddedLength == 16 && tokenizer.PadId == 0, "The tokenizer must pad as its file says.");
                foreach (var (text, ids, cut) in expected)
                {
                    var encoded = tokenizer.Encode(text);
                    var padded = ids.Length < 16 ? ids.Concat(Enumerable.Repeat(0, 16 - ids.Length)).ToArray() : ids;
                    Require(encoded.SequenceEqual(padded), $"Token ids of {JsonSerializer.Serialize(text)} must match the reference: {string.Join(' ', encoded)}.");
                    var cutPadded = cut.Concat(Enumerable.Repeat(0, 16 - cut.Length)).ToArray();
                    Require(tokenizer.Encode(text, 16).SequenceEqual(cutPadded), $"Cut token ids of {JsonSerializer.Serialize(text)} must match the reference.");
                }
            }

            var unsupported = Path.Combine(root, "unsupported.json");
            File.WriteAllText(unsupported, SmallTokenizerJson(true).Replace("\"MergedWithPrevious\"", "\"Isolated\"", StringComparison.Ordinal), new UTF8Encoding(false));
            RequireThrows<NotSupportedException>(() => SiglipTokenizer.Load(unsupported), "A tokenizer component this class does not reproduce must be rejected.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>The small tokenizer.json of <see cref="TokenizerMatchesTheReferenceOnASmallVocabulary"/>.</summary>
    private static string SmallTokenizerJson(bool mergesAsPairs)
    {
        var vocabulary = new Dictionary<string, int> { ["<pad>"] = 0, ["<eos>"] = 1, ["<unk>"] = 2 };
        for (var value = 0; value < 256; value++)
        {
            // 'Z' and 'z' have no byte token, so they become the unknown token.
            if (value is not (0x5A or 0x7A))
            {
                vocabulary[$"<0x{value:X2}>"] = vocabulary.Count;
            }
        }

        foreach (var token in new[] { "▁", "a", "b", "c", "d", "e", "ab", "abc", "▁a", "▁ab", "cd", "bc", "de", "abcd", "▁▁", "<b>", "\n", "\n\n", "é", "ø" })
        {
            vocabulary[token] = vocabulary.Count;
        }

        var merges = new[] { ("a", "b"), ("b", "c"), ("ab", "c"), ("▁", "a"), ("▁a", "b"), ("c", "d"), ("abc", "d"), ("d", "e"), ("▁", "▁") };
        var added = new[] { "<pad>", "<eos>", "<unk>", "<b>", "\n", "\n\n" }.Select(token => new Dictionary<string, object>
        {
            ["id"] = vocabulary[token],
            ["content"] = token,
            ["single_word"] = false,
            ["lstrip"] = false,
            ["rstrip"] = false,
            ["normalized"] = false,
            ["special"] = token is "<pad>" or "<eos>" or "<unk>",
        });
        var document = new Dictionary<string, object?>
        {
            ["version"] = "1.0",
            ["truncation"] = null,
            ["padding"] = new { strategy = new { Fixed = 16 }, direction = "Right", pad_to_multiple_of = (int?)null, pad_id = 0, pad_type_id = 0, pad_token = "<pad>" },
            ["added_tokens"] = added,
            ["normalizer"] = new { type = "Replace", pattern = new { String = " " }, content = "▁" },
            ["pre_tokenizer"] = new { type = "Split", pattern = new { String = " " }, behavior = "MergedWithPrevious", invert = false },
            ["post_processor"] = new Dictionary<string, object>
            {
                ["type"] = "TemplateProcessing",
                ["single"] = new object[] { new { Sequence = new { id = "A", type_id = 0 } }, new { SpecialToken = new { id = "<eos>", type_id = 0 } } },
                ["special_tokens"] = new Dictionary<string, object> { ["<eos>"] = new { id = "<eos>", ids = new[] { 1 }, tokens = new[] { "<eos>" } } },
            },
            ["decoder"] = null,
            ["model"] = new Dictionary<string, object?>
            {
                ["type"] = "BPE",
                ["dropout"] = null,
                ["unk_token"] = "<unk>",
                ["continuing_subword_prefix"] = null,
                ["end_of_word_suffix"] = null,
                ["fuse_unk"] = true,
                ["byte_fallback"] = true,
                ["ignore_merges"] = false,
                ["vocab"] = vocabulary,
                ["merges"] = mergesAsPairs
                        ? merges.Select(merge => new[] { merge.Item1, merge.Item2 }).ToArray()
                        : merges.Select(merge => $"{merge.Item1} {merge.Item2}").ToArray(),
            },
        };
        return JsonSerializer.Serialize(document);
    }

    [Fact]
    public void QuantizationScalesRoundsAndClips()
    {
        var quantized = EmbeddingVectors.Quantize(new[] { 1f, -1f, 0.1f, -0.1f, 0f, 0.5f, 1.25f, -3f });
        Require(quantized.SequenceEqual(new sbyte[] { 127, -127, 13, -13, 0, 64, 127, -127 }), $"Stored embeddings must be value × 127, rounded and clipped; got {string.Join(", ", quantized)}.");
        var vector = new[] { 3f, 4f };
        EmbeddingVectors.Normalize(vector);
        Require(Math.Abs(vector[0] - 0.6f) < 1e-6 && Math.Abs(vector[1] - 0.8f) < 1e-6, "Normalizing must give a unit vector.");
        Require(Math.Abs(EmbeddingVectors.Cosine(new sbyte[] { 127, 0 }, new[] { 0.6f, 0.8f }) - 0.6f) < 1e-6, "The cosine of a stored embedding must be its dot product over 127.");
    }

    [Fact]
    public void PreprocessorConfigIsReadAndApplied()
    {
        var root = CreateTempDirectory("model-tests");
        try
        {
            ImagePreprocessor Load(string json)
            {
                var path = Path.Combine(root, $"{Guid.NewGuid():N}.json");
                File.WriteAllText(path, json);
                return ImagePreprocessor.Load(path);
            }

            var siglip = Load("""{"do_resize": true, "size": {"height": 2, "width": 2}, "resample": 2, "do_rescale": true, "rescale_factor": 0.00392156862745098, "do_normalize": true, "image_mean": [0.5, 0.5, 0.5], "image_std": [0.5, 0.5, 0.5], "image_processor_type": "SiglipImageProcessor"}""");
            var pixels = new RgbPixels(2, 2, new byte[] { 0, 255, 128, 255, 0, 128, 64, 64, 64, 191, 191, 191 });
            var tensor = new float[siglip.TensorLength];
            siglip.Write(pixels, tensor);
            static float Expected(byte value) => (((float)(value * 0.00392156862745098)) - 0.5f) / 0.5f;
            var expected = new[]
            {
                Expected(0), Expected(255), Expected(64), Expected(191),
                Expected(255), Expected(0), Expected(64), Expected(191),
                Expected(128), Expected(128), Expected(64), Expected(191),
            };
            Require(tensor.SequenceEqual(expected), "A picture of the input size must pass unchanged into channel planes, rescaled to −1..1.");
            Require(tensor[0] == -1f && tensor[1] == 1f, "0 and 255 must map to −1 and 1.");

            var vit = Load("""{"do_normalize": true, "do_resize": true, "image_mean": [0.5, 0.5, 0.5], "image_processor_type": "ViTImageProcessor", "image_std": [0.5, 0.5, 0.5], "size": {"height": 384, "width": 384}}""");
            Require(vit.Width == 384 && vit.Height == 384, "A ViT processor without a resample value must read with its bilinear default.");
            RequireThrows<NotSupportedException>(() => Load("""{"size": {"height": 224, "width": 224}, "image_processor_type": "SiglipImageProcessor", "image_mean": [0.5, 0.5, 0.5], "image_std": [0.5, 0.5, 0.5]}"""), "A SigLIP processor without a resample value defaults to bicubic, which must be rejected.");
            RequireThrows<NotSupportedException>(() => Load("""{"size": {"height": 224, "width": 224}, "resample": 3, "image_mean": [0.5, 0.5, 0.5], "image_std": [0.5, 0.5, 0.5]}"""), "A bicubic resample must be rejected.");
            RequireThrows<NotSupportedException>(() => Load("""{"size": {"height": 224, "width": 224}, "resample": 2, "do_center_crop": true, "image_mean": [0.5, 0.5, 0.5], "image_std": [0.5, 0.5, 0.5]}"""), "A center crop must be rejected.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    /// <summary>
    /// Starts a background request that holds the lane until the hold is released. Disposing the
    /// hold releases it, so a failed check ends the test instead of leaving the lane thread waiting.
    /// </summary>
    private static async Task<LaneHold> HoldBackgroundAsync(ModelLane lane, string model)
    {
        var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = lane.Submit(model, ModelWorkPriority.Background("blocker", 0), (session, options) =>
        {
            started.SetResult();
            release.Wait();
            return 0;
        });
        await started.Task;
        return new LaneHold(blocker, release);
    }

    private sealed class LaneHold : IDisposable
    {
        private readonly ManualResetEventSlim release;

        public LaneHold(Task<int> blocker, ManualResetEventSlim release)
        {
            Blocker = blocker;
            this.release = release;
        }

        public Task<int> Blocker { get; }

        public void Release() => release.Set();

        public void Dispose() => release.Set();
    }

    private static float[] RunIdentity(InferenceSession session, RunOptions options, float[] input)
    {
        using var value = OrtValue.CreateTensorValueFromMemory(input, new long[] { input.Length / 4, 4 });
        using var outputs = session.Run(options, new[] { "x" }, new[] { value }, new[] { "y" });
        return outputs[0].GetTensorDataAsSpan<float>().ToArray();
    }
}
