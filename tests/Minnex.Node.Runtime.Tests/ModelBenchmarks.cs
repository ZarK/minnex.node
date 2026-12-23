using System.Collections.Concurrent;
using System.Diagnostics;
using Minnex.Node.Runtime;
using Microsoft.ML.OnnxRuntime;
using NetVips;
using Xunit.Abstractions;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// Measures the runtime on public corpus images turned into 512 px medium tiers: images per second of inference alone and
/// with tier decode, for the installed SigLIP 2 models and the sensitivity check on the graphics adapter and the CPU, the
/// latency of a search query's text embedding, idle and beside background batches, text embeddings, pictures per second of
/// face detection and embedding and of text reading on 1024 px large tiers, and single runs of the text reading models.
/// It runs only with <c>MINNEX_RUNTIME_BENCHMARKS=1</c>, the packs and the corpus, and prints what it measures:
/// <code>dotnet test tests/Minnex.Node.Runtime.Tests -c Release --filter "FullyQualifiedName~Benchmark" --logger "console;verbosity=detailed"</code>
/// MINNEX_MODEL_BENCHMARK_DEVICES lists the device settings to measure (default "auto,cpu"), MINNEX_MODEL_BENCHMARK_IMAGE_MODELS
/// the SigLIP 2 models (default every installed one), MINNEX_MODEL_BENCHMARK_IMAGES and MINNEX_MODEL_BENCHMARK_FACE_PICTURES the
/// number of tiers.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class ModelBenchmarks(ITestOutputHelper output)
{
    private const int MediumTier = 512;
    private const int LargeTier = 1024;
    private static readonly ModelWorkPriority EmbedImage = ModelWorkPriority.Background("embed_image", 10);
    private static readonly ModelWorkPriority SensitivityCheck = ModelWorkPriority.Background("sensitivity_check", 12);
    private static readonly ModelWorkPriority DetectFaces = ModelWorkPriority.Background("detect_faces", 14);
    private static readonly ModelWorkPriority ReadText = ModelWorkPriority.Background("read_text", 45);
    private static readonly ModelWorkPriority Search = ModelWorkPriority.Interactive("search.photos");

    [BenchmarkFact]
    public async Task ModelsOnThisMachine()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var tierRoot = ModelTestSupport.CreateTempDirectory("model-benchmarks");
        try
        {
            var tiers = MakeTiers(testData, tierRoot, "medium", MediumTier, ReadCount("MINNEX_MODEL_BENCHMARK_IMAGES", 2048));
            var largeTiers = MakeTiers(testData, tierRoot, "large", LargeTier, ReadCount("MINNEX_MODEL_BENCHMARK_FACE_PICTURES", 512));
            MeasureVerification(registry);
            foreach (var device in ReadList("MINNEX_MODEL_BENCHMARK_DEVICES", string.Join(",", ModelTestSupport.ReferenceDevices().Reverse())))
            {
                var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
                using var runtime = new ModelRuntime(options, registry);
                if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
                {
                    ModelTestSupport.NoAdapter(output, runtime.DeviceChoice.Note);
                    continue;
                }

                var name = runtime.DeviceChoice.Device.IsGpu ? $"{runtime.DeviceChoice.Device.Kind} on {runtime.DeviceChoice.Device.Name}" : $"CPU ({Environment.ProcessorCount} logical cores)";
                var onGpu = runtime.DeviceChoice.Device.IsGpu;
                var imageModels = ReadList("MINNEX_MODEL_BENCHMARK_IMAGE_MODELS", string.Join(',', ModelCatalog.ImageModels.Select(model => model.Id)));
                foreach (var definition in ModelCatalog.ImageModels.Where(model => imageModels.Contains(model.Id) && registry.Status(model.Id).State != ModelInstallState.NotInstalled))
                {
                    var model = SiglipModel.Load(registry.Verify(definition.Id));
                    var small = model.InputSize <= 256;
                    var sizes = onGpu
                            ? small ? new[] { 4, 8, 16, 32, 64 } : new[] { 2, 4, 8, 12, 16 }
                            : small ? new[] { 8, 32 } : new[] { 4, 12 };
                    var images = onGpu ? tiers.Take(small ? 2048 : 768).ToArray() : tiers.Take(small ? 192 : 48).ToArray();
                    await MeasureImageModel(runtime, name, model, images, sizes, onGpu ? new[] { 1, 2, 4 } : new[] { 1, 2 });
                    await MeasureTextQueries(runtime, name, model, tiers);
                }

                await MeasureSensitivityCheck(runtime, name, registry, onGpu ? tiers.Take(1024).ToArray() : tiers.Take(96).ToArray(), onGpu ? new[] { 1, 2, 4 } : new[] { 1 });
                await MeasureTextEmbeddings(runtime, name);
                MeasureFaces(runtime, name, onGpu ? largeTiers : largeTiers.Take(64).ToArray(), onGpu ? new[] { 1, 2, 4, 8 } : new[] { 1, 4 });
                MeasureTextReading(runtime, name, registry, onGpu ? largeTiers.Take(128).ToArray() : largeTiers.Take(16).ToArray(), onGpu ? new[] { 1, 2, 4 } : new[] { 1 });
            }
        }
        finally
        {
            ModelTestSupport.DeleteDirectoryWithRetry(tierRoot);
        }
    }

    private void MeasureVerification(ModelRegistry registry)
    {
        foreach (var model in ModelCatalog.ImageModels.Append(ModelCatalog.Find(ModelCatalog.SensitivityDetectorId)).Where(model => registry.Status(model.Id).State != ModelInstallState.NotInstalled))
        {
            // A fresh registry hashes every file again.
            var fresh = new ModelRegistry(registry.Root);
            var started = Stopwatch.StartNew();
            fresh.Verify(model.Id);
            output.WriteLine($"Verify {model.Id}: {model.TotalBytes / 1_000_000} MB in {started.Elapsed.TotalSeconds:F2} s");
        }

        var tokenizerStarted = Stopwatch.StartNew();
        var tokenizer = SiglipTokenizer.Load(registry.Verify(ModelCatalog.SiglipBaseId).PathOf(ModelFileRole.Tokenizer));
        var loaded = tokenizerStarted.Elapsed;
        var encodeStarted = Stopwatch.StartNew();
        for (var index = 0; index < 1000; index++)
        {
            tokenizer.Encode($"this is a photo of a red car parked by the fjord number {index}.", 64);
        }

        output.WriteLine($"Tokenizer: loaded in {loaded.TotalMilliseconds:F0} ms; {encodeStarted.Elapsed.TotalMilliseconds:F1} µs per query (1,000 queries)");
    }

    private async Task MeasureImageModel(ModelRuntime runtime, string device, SiglipModel model, IReadOnlyList<string> tiers, int[] batchSizes, int[] lanes)
    {
        var decodeStarted = Stopwatch.StartNew();
        var probe = new SiglipImageEncoder(runtime, model);
        var inputs = tiers.Take(Math.Min(tiers.Count, batchSizes.Max() * 8)).Select(tier => probe.Prepare(ModelReferenceTests.Decode(tier))).ToArray();
        var decodePerImage = decodeStarted.Elapsed.TotalMilliseconds / inputs.Length;

        var loadStarted = Stopwatch.StartNew();
        await probe.EmbedAsync(inputs.Take(1).ToArray(), EmbedImage);
        output.WriteLine($"{model.Id} on {device}: session ready in {loadStarted.Elapsed.TotalSeconds:F1} s; tier decode and squeeze {decodePerImage:F2} ms per image on one thread");

        // The machine may be shared, so each rate comes from several short passes: the best one
        // stands for an idle device, the median for the conditions of the run.
        foreach (var batchSize in batchSizes)
        {
            var encoder = new SiglipImageEncoder(runtime, model, batchSize);
            var rows = inputs.Take(Math.Min(inputs.Length, batchSize * 4)).ToArray();

            // The first run of a batch shape prepares it on the device.
            var firstStarted = Stopwatch.StartNew();
            await encoder.EmbedAsync(rows.Take(batchSize).ToArray(), EmbedImage);
            var first = firstStarted.Elapsed;
            var rates = new List<double>();
            for (var pass = 0; pass < 10; pass++)
            {
                var started = Stopwatch.StartNew();
                await encoder.EmbedAsync(rows, EmbedImage);
                rates.Add(rows.Length / started.Elapsed.TotalSeconds);
            }

            output.WriteLine($"{model.Id} on {device}: inference, batch {batchSize}: best {rates.Max():F1}, median {Median(rates):F1} images/s (first run of the shape {first.TotalMilliseconds:F0} ms)");
        }

        var defaultBatch = new SiglipImageEncoder(runtime, model).BatchSize;
        foreach (var laneCount in lanes)
        {
            var encoder = new SiglipImageEncoder(runtime, model, defaultBatch);
            var rates = new List<double>();
            for (var pass = 0; pass < 3; pass++)
            {
                rates.Add(await RunLanes(tiers, laneCount, defaultBatch, batch => encoder.EmbedFilesAsync(batch, ModelReferenceTests.Decode, EmbedImage)));
            }

            output.WriteLine($"{model.Id} on {device}: tier decode and inference, batch {defaultBatch}, {laneCount} stage lanes: best {rates.Max():F1}, median {Median(rates):F1} images/s");
        }
    }

    private async Task MeasureTextQueries(ModelRuntime runtime, string device, SiglipModel model, IReadOnlyList<string> tiers)
    {
        var encoder = new SiglipTextEncoder(runtime, model);
        var loadStarted = Stopwatch.StartNew();
        await encoder.EmbedSearchQueryAsync("warm up");
        var load = loadStarted.Elapsed;
        var queries = new[] { "sunset", "a dog on the beach", "red car in the snow", "birthday cake with candles", "northern lights over the fjord", "children playing football in the park at dusk", "receipt", "old turquoise car" };
        var idle = await QueryLatencies(encoder, queries, 40);

        // The same queries while stage lanes keep the batch device busy with image batches.
        using var stop = new CancellationTokenSource();
        var image = new SiglipImageEncoder(runtime, model);
        var busy = Task.Run(async () =>
        {
            var inputs = tiers.Take(image.BatchSize).Select(tier => image.Prepare(ModelReferenceTests.Decode(tier))).ToArray();
            while (!stop.IsCancellationRequested)
            {
                await image.EmbedAsync(inputs, EmbedImage);
            }
        });
        await Task.Delay(500);
        var loaded = await QueryLatencies(encoder, queries, 40);
        var gpu = runtime.DeviceChoice.Device.IsGpu ? await QueryLatencies(encoder, queries, 40, onCpu: false) : default;
        stop.Cancel();
        await busy;
        output.WriteLine($"{model.Id} text query on the CPU ({device} for images): text session ready in {load.TotalSeconds:F1} s; idle p50 {idle.P50:F1} ms, p95 {idle.P95:F1} ms; beside image batches p50 {loaded.P50:F1} ms, p95 {loaded.P95:F1} ms");
        if (runtime.DeviceChoice.Device.IsGpu)
        {
            output.WriteLine($"{model.Id} text query on the graphics adapter beside image batches (after its first session): p50 {gpu.P50:F1} ms, p95 {gpu.P95:F1} ms");
        }
    }

    private static async Task<(double P50, double P95)> QueryLatencies(SiglipTextEncoder encoder, string[] queries, int count, bool onCpu = true)
    {
        // The first query of a device loads its session; it is not counted.
        await encoder.EmbedAsync(new[] { SiglipTextEncoder.SearchPrompt(queries[0]) }, Search, onCpu: onCpu);
        var latencies = new List<double>(count);
        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.StartNew();
            await encoder.EmbedAsync(new[] { SiglipTextEncoder.SearchPrompt(queries[index % queries.Length]) }, Search, onCpu: onCpu);
            latencies.Add(started.Elapsed.TotalMilliseconds);
        }

        latencies.Sort();
        return (latencies[latencies.Count / 2], latencies[(int)Math.Ceiling(latencies.Count * 0.95) - 1]);
    }

    private async Task MeasureSensitivityCheck(ModelRuntime runtime, string device, ModelRegistry registry, IReadOnlyList<string> tiers, int[] lanes)
    {
        var detector = SensitivityDetector.Load(runtime, registry.Verify(ModelCatalog.SensitivityDetectorId));
        var inputs = tiers.Take(Math.Min(tiers.Count, detector.BatchSize * 4)).Select(tier => detector.Prepare(ModelReferenceTests.Decode(tier))).ToArray();
        var loadStarted = Stopwatch.StartNew();
        await detector.ReadAsync(inputs.Take(detector.BatchSize).ToArray(), SensitivityCheck);
        var load = loadStarted.Elapsed;
        var rates = new List<double>();
        for (var pass = 0; pass < 5; pass++)
        {
            var started = Stopwatch.StartNew();
            await detector.ReadAsync(inputs, SensitivityCheck);
            rates.Add(inputs.Length / started.Elapsed.TotalSeconds);
        }

        output.WriteLine($"Sensitivity check on {device}: ready in {load.TotalSeconds:F1} s; inference, batch {detector.BatchSize}: best {rates.Max():F1}, median {Median(rates):F1} images/s");
        foreach (var laneCount in lanes)
        {
            var laneRates = new List<double>();
            for (var pass = 0; pass < 2; pass++)
            {
                laneRates.Add(await RunLanes(tiers, laneCount, detector.BatchSize, batch => detector.ReadFilesAsync(batch, ModelReferenceTests.Decode, SensitivityCheck)));
            }

            output.WriteLine($"Sensitivity check on {device}: tier decode and inference, {laneCount} stage lanes: best {laneRates.Max():F1}, median {Median(laneRates):F1} images/s");
        }
    }

    /// <summary>Passages of about 20 words a second in full runs, and the latency of one query.</summary>
    private async Task MeasureTextEmbeddings(ModelRuntime runtime, string device)
    {
        var embedder = new TextEmbedder(runtime);
        var passages = Enumerable.Range(0, TextEmbedder.RowsPerRun * 16).Select(index => $"Note number {index} from the walk along the fjord, past the old harbour and the market, where the boats come in early in the morning.").ToArray();
        var loadStarted = Stopwatch.StartNew();
        await embedder.EmbedAsync(new[] { "warm up" }, TextEmbeddingType.Passage, EmbedImage);
        var load = loadStarted.Elapsed;
        var rates = new List<double>();
        for (var pass = 0; pass < 5; pass++)
        {
            var started = Stopwatch.StartNew();
            await embedder.EmbedAsync(passages, TextEmbeddingType.Passage, EmbedImage);
            rates.Add(passages.Length / started.Elapsed.TotalSeconds);
        }

        var latencies = new List<double>();
        for (var query = 0; query < 40; query++)
        {
            var started = Stopwatch.StartNew();
            await embedder.EmbedAsync(new[] { $"where did we park the boat {query}" }, TextEmbeddingType.Query, Search);
            latencies.Add(started.Elapsed.TotalMilliseconds);
        }

        output.WriteLine($"{embedder.Model.Id} on {device} ({embedder.Device.Key}): ready in {load.TotalSeconds:F1} s; passages, {TextEmbedder.RowsPerRun} rows a run: best {rates.Max():F1}, median {Median(rates):F1} texts/s; query median {Median(latencies):F1} ms");
    }

    /// <summary>
    /// detect_faces as its stage lanes run it: each lane decodes a large tier, and the model lane runs the detector over
    /// the tiles and the recognizer over the faces found.
    /// </summary>
    private void MeasureFaces(ModelRuntime runtime, string device, IReadOnlyList<string> tiers, int[] lanes)
    {
        var analyzer = FaceLaneAnalyzer.Open(runtime, DetectFaces, CancellationToken.None);
        var loadStarted = Stopwatch.StartNew();
        analyzer.Analyze(FaceReferenceTests.Load(tiers[0]), 1.0, CancellationToken.None);
        output.WriteLine($"detect_faces on {device}: detector and recognizer ready in {loadStarted.Elapsed.TotalSeconds:F1} s");

        // One model call at a time, on the lane: the detector on one 640 px tile, the recognizer on 1 and 16 faces.
        var registry = runtime.Registry;
        var detector = registry.Verify(ModelCatalog.YunetFaceDetectorId).PathOf(ModelFileRole.Model);
        var recognizer = registry.Verify(ModelCatalog.AuraFaceId).PathOf(ModelFileRole.Model);
        var tiles = FaceDetector.PrepareTiles(FaceReferenceTests.Load(tiers[0]));
        var crops = Enumerable.Range(0, 16).Select(index => new byte[3 * FaceAlignment.CropSize * FaceAlignment.CropSize]).ToList();
        try
        {
            double PerCall(Func<Task> call)
            {
                call().GetAwaiter().GetResult();
                var times = new List<double>();
                for (var pass = 0; pass < 40; pass++)
                {
                    var started = Stopwatch.StartNew();
                    call().GetAwaiter().GetResult();
                    times.Add(started.Elapsed.TotalMilliseconds);
                }

                return Median(times);
            }

            var tile = PerCall(() => runtime.RunAsync(detector, DetectFaces, (session, options) => FaceDetector.RunTiles(session, options, tiles.Take(1).ToArray(), new FaceDetectionOptions())));
            var one = PerCall(() => runtime.RunAsync(recognizer, DetectFaces, (session, options) => FaceEmbedder.RunBatches(session, options, new[] { FaceEmbedder.BatchInput(crops, 0, 1) })));
            var sixteen = PerCall(() => runtime.RunAsync(recognizer, DetectFaces, (session, options) => FaceEmbedder.RunBatches(session, options, new[] { FaceEmbedder.BatchInput(crops, 0, 16) })));
            output.WriteLine($"Face models on {device}, median of 40 calls: detector {tile:F2} ms per 640 px tile; recognizer {one:F2} ms for 1 face, {sixteen:F2} ms for 16 faces");
        }
        finally
        {
            FaceDetector.ReturnTiles(tiles);
        }

        foreach (var laneCount in lanes)
        {
            var rates = new List<double>();
            var faces = 0;
            for (var pass = 0; pass < 3; pass++)
            {
                var queue = new ConcurrentQueue<string>(tiers);
                var found = 0;
                var started = Stopwatch.StartNew();
                var threads = Enumerable.Range(0, laneCount).Select(_ => Task.Factory.StartNew(
                        () =>
                        {
                            while (queue.TryDequeue(out var tier))
                            {
                                var picture = FaceReferenceTests.Load(tier);
                                var scale = FacePixelScale.For(picture.LongEdge, picture.LongEdge, LargeTier);
                                Interlocked.Add(ref found, analyzer.Analyze(picture, scale, CancellationToken.None).Faces.Count);
                            }
                        },
                        TaskCreationOptions.LongRunning)).ToArray();
                Task.WaitAll(threads);
                rates.Add(tiers.Count / started.Elapsed.TotalSeconds);
                faces = found;
            }

            output.WriteLine($"detect_faces on {device}: tier decode, detection and embedding, {laneCount} stage lanes: best {rates.Max():F1}, median {Median(rates):F1} pictures/s ({faces} faces in {tiers.Count} pictures)");
        }
    }

    /// <summary>
    /// Single runs of the text reading models for the input shapes text reading gives them, each shape 10 times after 2
    /// unmeasured runs, and read_text as its stage lanes run it on large tiers.
    /// </summary>
    private void MeasureTextReading(ModelRuntime runtime, string device, ModelRegistry registry, IReadOnlyList<string> tiers, int[] lanes)
    {
        var models = TextReadingModels.Load(registry);
        void Time(string name, string path, long[] shape)
        {
            var values = new float[shape.Aggregate(1L, (product, dimension) => product * dimension)];
            for (var index = 0; index < values.Length; index++)
            {
                values[index] = (index % 17) / 17f;
            }

            double Run() => runtime.RunAsync(path, ReadText, (session, options) =>
            {
                var clock = Stopwatch.StartNew();
                using var input = OrtValue.CreateTensorValueFromMemory(values, shape);
                using var outputs = session.Run(options, new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
                return clock.Elapsed.TotalMilliseconds;
            }).GetAwaiter().GetResult();
            var first = Run();
            Run();
            var times = Enumerable.Range(0, 10).Select(_ => Run()).Order().ToList();
            output.WriteLine($"{name} [{string.Join(" x ", shape)}] on {runtime.DeviceFor(path).Key}: first {first:F1} ms, median {times[5]:F1} ms, fastest {times[0]:F1} ms");
        }

        Time("Text detector", models.Detector.PathOf(ModelFileRole.Model), new long[] { 1, 3, 768, 1024 });
        Time("Text recognizer", models.Recognizer.PathOf(ModelFileRole.Model), new long[] { 6, 3, 48, 320 });
        Time("Text recognizer", models.Recognizer.PathOf(ModelFileRole.Model), new long[] { 6, 3, 48, 960 });
        Time("Line orientation", models.Orientation.PathOf(ModelFileRole.Model), new long[] { 8, 3, 80, 160 });
        using var reader = new PpOcrTextReader(runtime, models, ReadText);
        foreach (var laneCount in lanes)
        {
            var rates = new List<double>();
            var lines = 0;
            for (var pass = 0; pass < 2; pass++)
            {
                var queue = new ConcurrentQueue<string>(tiers);
                var read = 0;
                var started = Stopwatch.StartNew();
                var threads = Enumerable.Range(0, laneCount).Select(_ => Task.Factory.StartNew(
                        () =>
                        {
                            while (queue.TryDequeue(out var tier))
                            {
                                Interlocked.Add(ref read, reader.Recognize(TextReadingReferenceTests.ReadBgr(tier), CancellationToken.None).Lines.Count);
                            }
                        },
                        TaskCreationOptions.LongRunning)).ToArray();
                Task.WaitAll(threads);
                rates.Add(tiers.Count / started.Elapsed.TotalSeconds);
                lines = read;
            }

            output.WriteLine($"read_text on {device}: tier decode and reading, {laneCount} stage lanes: best {rates.Max():F1}, median {Median(rates):F1} pictures/s ({lines} lines in {tiers.Count} pictures)");
        }
    }

    /// <summary>
    /// Images per second when <paramref name="laneCount"/> threads, like model-bound stage lanes, each take a batch of
    /// tiers, decode it and wait for its inference.
    /// </summary>
    private static async Task<double> RunLanes<T>(IReadOnlyList<string> tiers, int laneCount, int batchSize, Func<IReadOnlyList<string>, Task<T>> run)
    {
        var batches = new ConcurrentQueue<string[]>(tiers.Chunk(batchSize));
        var total = tiers.Count;
        var started = Stopwatch.StartNew();
        var threads = Enumerable.Range(0, laneCount).Select(_ => Task.Factory.StartNew(
                () =>
                {
                    while (batches.TryDequeue(out var batch))
                    {
                        run(batch).GetAwaiter().GetResult();
                    }
                },
                TaskCreationOptions.LongRunning)).ToArray();
        await Task.WhenAll(threads);
        return total / started.Elapsed.TotalSeconds;
    }

    /// <summary>
    /// Tiers of public corpus photos with the given long edge, JPEG quality 85. The photos are about 640 px, so a large
    /// tier is scaled up: it has the pixel count, and so the detector tiles, of a large tier the engine stores.
    /// </summary>
    private string[] MakeTiers(string testData, string tierRoot, string tier, int longEdge, int count)
    {
        var sources = Directory.EnumerateFiles(Path.Combine(testData, "corpora", "scale", "photos"), "*.jpg", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .Take(count)
                .ToArray();
        var tiers = new string[sources.Length];
        var started = Stopwatch.StartNew();
        Directory.CreateDirectory(Path.Combine(tierRoot, tier));
        Parallel.For(0, sources.Length, index =>
        {
            using var thumbnail = Image.Thumbnail(sources[index], longEdge, height: longEdge, size: Enums.Size.Both);
            var path = Path.Combine(tierRoot, tier, $"{index:D5}.jpg");
            thumbnail.Jpegsave(path, q: 85);
            tiers[index] = path;
        });
        output.WriteLine($"Made {tiers.Length} {tier} tiers from the public scale corpus in {started.Elapsed.TotalSeconds:F1} s.");
        return tiers;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static int ReadCount(string name, int defaultValue) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : defaultValue;

    private static string[] ReadList(string name, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return (string.IsNullOrWhiteSpace(value) ? defaultValue : value)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
