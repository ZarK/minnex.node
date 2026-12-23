using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Broker;

/// <summary>A model that Node's own engine runs, with the pack digest that results record. <paramref name="With"/> lists the other models of the capability.</summary>
public sealed record NativeModel(string Id, string Version, string Sha256, long Bytes, string Capability, IReadOnlyList<NativeModel>? With = null);

/// <summary>Node's own engines, as the scheduler uses them: one batch of calls for one model at a time.</summary>
public interface INativeEngine
{
    bool Serves(string capability);

    NativeModel? Model(string modelId, string capability);

    string? DefaultModel(string capability);

    /// <summary>The state of the model's pack in the store: <c>installed</c>, <c>needs-acceptance</c>, <c>not-installed</c>, ...</summary>
    string PackState(string modelId);

    /// <summary>The device id (<c>gpu:0</c>, <c>cpu</c>) that the model runs on.</summary>
    string DeviceFor(string modelId);

    /// <summary>Checks one call's input and returns how many items it has (texts, images).</summary>
    int Items(string capability, JsonObject? input);

    /// <summary>Runs the inputs of several calls as one batch on the model and returns one result for each input.</summary>
    Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct);
}

/// <summary>Speech in Node's own engine.</summary>
public interface ISpeechEngine
{
    Task<Transcript> Transcribe(string modelId, float[] samples, int rate, string? language, string lane, CancellationToken ct);

    IAsyncEnumerable<float[]> Speak(string modelId, string text, string? voice, double speed, string lane, CancellationToken ct);

    IReadOnlyList<string> Voices(string modelId);

    /// <summary>A stream of sound for a live session.</summary>
    IVoiceStream Listen();

    /// <summary>Loads the models of a live session before its first turn.</summary>
    Task Load(string hearingModel, string speakingModel, string lane, CancellationToken ct);
}

/// <summary>
/// The ONNX engines of Node, through Minnex.Node.Runtime (W1.14) on the graphics adapter or the CPU: <c>embed.text</c>
/// with multilingual-e5-small, <c>embed.image</c> and <c>image.tags</c> with SigLIP 2, <c>ocr</c> with PP-OCRv6, and
/// <c>faces</c> with YuNet and AuraFace. The other capabilities of the contract get their engines in W2.2 (speech),
/// W2.46 (the sensitivity check). <c>stt</c> and <c>tts</c> run on the CPU with Whisper, Silero VAD, and Kokoro. For <c>food.recognize</c> it runs the food check and CalorieK (<see cref="IFoodEngine"/>);
/// the reading goes to a backend.
/// </summary>
public sealed class OnnxEngine(PackStore packs) : INativeEngine, IFoodEngine, ISpeechEngine, IDisposable
{
    public const int MaxTexts = 256;
    public const int MaxImages = 64;
    public const int MaxLabels = 1000;
    public const int MaxMealImages = 8;

    /// <summary>The largest picture that a SigLIP 2 input is made from; the model takes 224 or 384 pixels.</summary>
    const int ImageEncoderLongEdge = 1024;

    /// <summary>The label embeddings kept in memory.</summary>
    const int MaxCachedLabels = 10_000;

    readonly object _gate = new();
    ModelRuntime? _runtime;
    readonly ConcurrentDictionary<string, Lazy<TextEmbedder>> _embedders = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<(SiglipImageEncoder Image, SiglipTextEncoder Text)>> _encoders = new(StringComparer.Ordinal);
    readonly Dictionary<string, float[]> _labels = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<bool, Lazy<PpOcrTextReader>> _readers = [];
    readonly ConcurrentDictionary<bool, Lazy<FaceLaneAnalyzer>> _faces = [];
    readonly ConcurrentDictionary<string, Lazy<FoodEstimator>> _foodEstimators = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<WhisperTranscriber>> _transcribers = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<KokoroVoice>> _voices = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<SileroVoiceActivity>> _listeners = new(StringComparer.Ordinal);

    /// <summary>A computer with less memory than this runs the small Whisper model.</summary>
    const long TurboMemoryBytes = 12L << 30;

    internal ModelRuntime GetRuntime() => Runtime();

    public bool Serves(string capability) => capability is "embed.text" or "embed.image" or "image.tags" or "ocr" or "faces" or "food.recognize" or "stt" or "tts" or "library.analyze";

    public NativeModel? Model(string modelId, string capability) => capability switch
    {
        "embed.text" => Pinned(modelId, capability, ModelKind.TextEncoder),
        "embed.image" or "image.tags" or "food.recognize" => Pinned(modelId, capability, ModelKind.ImageTextEncoder),
        "ocr" when modelId == ModelCatalog.TextDetectorId => Pinned(modelId, capability, ModelKind.TextDetector, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId),
        "faces" when modelId == ModelCatalog.YunetFaceDetectorId => Pinned(modelId, capability, ModelKind.FaceDetector, ModelCatalog.AuraFaceId),
        "stt" => Pinned(modelId, capability, ModelKind.SpeechRecognizer, ModelCatalog.SileroId),
        "tts" => Pinned(modelId, capability, ModelKind.SpeechSynthesizer),
        "library.analyze" => Pinned(modelId, capability, ModelKind.ImageTextEncoder,
            ModelCatalog.SensitivityDetectorId,
            ModelCatalog.CopyNceId,
            ModelCatalog.YunetFaceDetectorId,
            ModelCatalog.AuraFaceId,
            ModelCatalog.FaceLandmarkerId,
            ModelCatalog.YoloxAnimalDetectorId,
            ModelCatalog.Dinov2SmallId,
            ModelCatalog.TextDetectorId,
            ModelCatalog.TextLineOrientationId,
            ModelCatalog.TextRecognizerId,
            ModelCatalog.CalorieKId),
        _ => null,
    };

    public string? DefaultModel(string capability) => capability switch
    {
        "embed.text" => ModelCatalog.E5SmallId,
        "embed.image" or "image.tags" or "food.recognize" or "library.analyze" => ModelCatalog.DefaultImageModelId,
        "ocr" => ModelCatalog.TextDetectorId,
        "faces" => ModelCatalog.YunetFaceDetectorId,
        "stt" => DefaultWhisper(),
        "tts" => ModelCatalog.KokoroId,
        _ => null,
    };

    /// <summary>The Whisper model for this computer's memory, or the other one when only that is installed.</summary>
    string DefaultWhisper()
    {
        var small = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < TurboMemoryBytes;
        var (best, other) = small ? (ModelCatalog.WhisperSmallId, ModelCatalog.WhisperTurboId) : (ModelCatalog.WhisperTurboId, ModelCatalog.WhisperSmallId);
        return PackState(best) != "installed" && PackState(other) == "installed" ? other : best;
    }

    public string PackState(string modelId)
    {
        try
        {
            return packs.Get(modelId).State;
        }
        catch (PackException)
        {
            return "not-installed";
        }
    }

    public string DeviceFor(string modelId)
    {
        var model = ModelCatalog.Find(modelId);
        if (model.Kind == ModelKind.TextEncoder) return Embedder(modelId).Device.IsGpu ? "gpu:0" : "cpu";
        if (model.Kind is ModelKind.SpeechRecognizer or ModelKind.SpeechSynthesizer or ModelKind.FaceAgeHead) return "cpu";
        // The device of this model: one that failed its check on the graphics adapter runs on the CPU.
        var runtime = Runtime();
        var file = model.Kind == ModelKind.ImageTextEncoder ? model.File(ModelFileRole.VisionModel) : model.File(ModelFileRole.Model);
        return runtime.DeviceFor(Path.Combine(runtime.Registry.Root, model.Folder, file.RelativePath)).IsGpu ? "gpu:0" : "cpu";
    }

    public int Items(string capability, JsonObject? input)
    {
        switch (capability)
        {
            case "embed.text":
                if (input is null) throw NodeFailure.Invalid("input is required.", "input");
                if (input["texts"] is not JsonArray texts || texts.Count is < 1 or > MaxTexts || texts.Any(t => t?.GetValueKind() != JsonValueKind.String))
                    throw NodeFailure.Invalid($"texts must be 1 to {MaxTexts} strings.", "input.texts");
                if (input["type"]?.GetValueKind() != JsonValueKind.String || (string?)input["type"] is not ("query" or "passage"))
                    throw NodeFailure.Invalid("type must be query or passage.", "input.type");
                OnlyFields(input, capability, "texts", "type");
                return texts.Count;
            case "embed.image" or "ocr" or "faces":
                var images = ImageInputs.Read(input, MaxImages);
                OnlyFields(input!, capability, "images");
                return images.Count;
            case "image.tags":
                var tagged = ImageInputs.Read(input, MaxImages);
                OnlyFields(input!, capability, "images", "labels");
                if (input!["labels"] is { } labels
                    && (labels is not JsonArray list || list.Count is < 1 or > MaxLabels || list.Any(l => l?.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace((string?)l))))
                    throw NodeFailure.Invalid($"labels must be 1 to {MaxLabels} strings.", "input.labels");
                return tagged.Count;
            case "food.recognize":
                ImageInputs.Read(input, MaxMealImages);
                OnlyFields(input!, capability, "images", "takenAt");
                if (input!["takenAt"] is { } takenAt && (takenAt.GetValueKind() != JsonValueKind.String || !DateTimeOffset.TryParse((string?)takenAt, out _)))
                    throw NodeFailure.Invalid("takenAt must be a date and time.", "input.takenAt");
                return 1;
            case "library.analyze":
                return LibraryAnalyzeContract.ParseJson(input).Items.Count;
            default:
                throw NodeFailure.Invalid($"Node has no engine for {capability}.");
        }
    }

    public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct)
    {
        var interactive = lane is "live" or "interactive";
        var priority = Priority(lane);
        // Decoding and text reading block their thread; the scheduler's own thread stays free.
        return Task.Run(() => capability switch
        {
            "embed.text" => EmbedTexts(modelId, inputs, priority, ct),
            "embed.image" => EmbedImages(modelId, inputs, priority, ct),
            "image.tags" => TagImages(modelId, inputs, priority, ct),
            "ocr" => ReadText(inputs, priority, interactive, ct),
            "faces" => FindFaces(inputs, priority, interactive, ct),
            "food.recognize" => CheckMeals(inputs, lane, ct),
            "library.analyze" => RunLibraryAnalyzeBatch(inputs, lane, ct),
            _ => throw NodeFailure.Invalid($"Node has no engine for {capability}."),
        }, ct);
    }

    public void Dispose()
    {
        foreach (var reader in _readers.Values.Where(r => r.IsValueCreated)) reader.Value.Dispose();
        foreach (var listener in _listeners.Values.Where(l => l.IsValueCreated)) listener.Value.Dispose();
        lock (_gate) _runtime?.Dispose();
    }

    public (ModelUsed Check, ModelUsed Estimate) FoodModels
    {
        get
        {
            var check = ModelCatalog.Find(ModelCatalog.DefaultImageModelId).Pack!;
            var estimate = ModelCatalog.Find(ModelCatalog.CalorieKId).Pack!;
            return (new ModelUsed(check.Id, check.Version, check.Digest), new ModelUsed(estimate.Id, estimate.Version, estimate.Digest));
        }
    }

    public async Task<FoodCheck> CheckFood(IReadOnlyList<byte[]> files, string lane, CancellationToken ct)
    {
        var priority = Priority(lane);
        var (imageEncoder, textEncoder) = Encoders(ModelCatalog.DefaultImageModelId);
        var labels = await LabelVectors(ModelCatalog.DefaultImageModelId, textEncoder, [.. FoodRecognizer.FoodLabels, .. FoodRecognizer.OtherLabels], priority, ct, label => $"a photo of {label}");
        var prepared = files.Select(file =>
        {
            var picture = ImageInputs.Decode(file, ImageEncoderLongEdge);
            return imageEncoder.Prepare(new RgbPixels(picture.Width, picture.Height, picture.Rgb));
        }).ToArray();
        // On the CPU (about 70 ms a photo): a job at a backend does not go through the device queue, so it must keep off a
        // graphics adapter that another app holds with a lease.
        var vectors = await imageEncoder.EmbedAsync(prepared, priority, ct, onCpu: true);
        var best = (Score: -1.0, Index: 0);
        for (var index = 0; index < vectors.Length; index++)
        {
            var shares = Shares(imageEncoder.Model, vectors[index], labels);
            var score = shares.Take(FoodRecognizer.FoodLabels.Count).Sum();
            if (score > best.Score) best = (score, index);
        }
        return new FoodCheck(best.Score, best.Index);
    }

    public async Task<FoodEstimate> EstimateFood(byte[] file, string lane, CancellationToken ct)
    {
        var (imageEncoder, _) = Encoders(ModelCatalog.DefaultImageModelId);
        var picture = ImageInputs.Decode(file, ImageEncoderLongEdge);
        var estimates = await FoodEstimator().EstimateAsync([imageEncoder.Prepare(new RgbPixels(picture.Width, picture.Height, picture.Rgb))], Priority(lane), ct);
        return estimates[0];
    }

    public Task<Transcript> Transcribe(string modelId, float[] samples, int rate, string? language, string lane, CancellationToken ct) =>
        Transcriber(modelId).TranscribeAsync(samples, rate, language, Priority(lane), ct);

    public Task Load(string hearingModel, string speakingModel, string lane, CancellationToken ct) => Task.Run(async () =>
    {
        await Transcriber(hearingModel).LoadAsync(Priority(lane), ct);
        await Voice(speakingModel).LoadAsync(Priority(lane), ct);
    }, ct);

    WhisperTranscriber Transcriber(string modelId) => Once(_transcribers, modelId, () =>
    {
        var runtime = Runtime();
        return new WhisperTranscriber(runtime, runtime.Registry.Verify(modelId), runtime.Registry.Verify(ModelCatalog.SileroId));
    });

    public IAsyncEnumerable<float[]> Speak(string modelId, string text, string? voice, double speed, string lane, CancellationToken ct) =>
        Voice(modelId).SpeakAsync(text, voice, speed, Priority(lane), ct);

    public IReadOnlyList<string> Voices(string modelId) => Voice(modelId).Voices;

    public IVoiceStream Listen() => Once(_listeners, ModelCatalog.SileroId, () =>
    {
        var runtime = Runtime();
        return new SileroVoiceActivity(runtime, runtime.Registry.Verify(ModelCatalog.SileroId));
    }).Listen();

    KokoroVoice Voice(string modelId) => Once(_voices, modelId, () =>
    {
        var runtime = Runtime();
        return new KokoroVoice(runtime, runtime.Registry.Verify(modelId));
    });

    async Task<JsonNode?[]> RunLibraryAnalyzeBatch(IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct)
    {
        var analyzer = new RuntimeLibraryAnalysisEngine(packs, this);
        var results = new JsonNode?[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            var parsed = LibraryAnalyzeContract.ParseJson(inputs[i]) with { Lane = lane };
            var response = await analyzer.AnalyzeAsync(parsed, ComputePoolManager.LocalNodeId, ct);
            results[i] = LibraryAnalyzeContract.ToJson(response);
        }
        return results;
    }

    /// <summary>Meals without a reader: the food check is the whole result.</summary>
    async Task<JsonNode?[]> CheckMeals(IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct)
    {
        var results = new JsonNode?[inputs.Count];
        for (var index = 0; index < inputs.Count; index++)
        {
            var check = await CheckFood(ImageInputs.Read(inputs[index], MaxMealImages), lane, ct);
            results[index] = FoodRecognizer.Unread(check.Score, check.Score >= FoodRecognizer.MinimumFoodScore ? "off" : "skipped");
        }
        return results;
    }

    async Task<JsonNode?[]> EmbedTexts(string modelId, IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, CancellationToken ct)
    {
        var embedder = Embedder(modelId);
        var results = new JsonNode?[inputs.Count];
        // One run for the queries and one for the passages: the prefix differs, the model is the same.
        foreach (var group in inputs.Select((input, index) => (input, index)).GroupBy(x => (string)x.input["type"]!))
        {
            var members = group.ToArray();
            var texts = members.SelectMany(m => m.input["texts"]!.AsArray().Select(t => (string)t!)).ToArray();
            var type = group.Key == "query" ? TextEmbeddingType.Query : TextEmbeddingType.Passage;
            var vectors = await embedder.EmbedAsync(texts, type, priority, ct);
            var offset = 0;
            foreach (var (input, index) in members)
            {
                var count = input["texts"]!.AsArray().Count;
                results[index] = new JsonObject { ["vectors"] = Vectors(vectors.Skip(offset).Take(count)), ["dims"] = embedder.Dimensions };
                offset += count;
            }
        }
        return results;
    }

    async Task<JsonNode?[]> EmbedImages(string modelId, IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, CancellationToken ct)
    {
        var (encoder, _) = Encoders(modelId);
        var vectors = await EmbedImageFiles(encoder, inputs, priority, ct);
        var results = new JsonNode?[inputs.Count];
        var offset = 0;
        for (var index = 0; index < inputs.Count; index++)
        {
            var count = inputs[index]["images"]!.AsArray().Count;
            results[index] = new JsonObject { ["vectors"] = Vectors(vectors.Skip(offset).Take(count)), ["dims"] = encoder.Model.Dimension };
            offset += count;
        }
        return results;
    }

    async Task<JsonNode?[]> TagImages(string modelId, IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, CancellationToken ct)
    {
        var (imageEncoder, textEncoder) = Encoders(modelId);
        var vectors = await EmbedImageFiles(imageEncoder, inputs, priority, ct);
        var results = new JsonNode?[inputs.Count];
        var offset = 0;
        for (var index = 0; index < inputs.Count; index++)
        {
            var labels = inputs[index]["labels"]?.AsArray().Select(l => (string)l!).Distinct(StringComparer.Ordinal).ToArray();
            var embedded = await LabelVectors(modelId, textEncoder, labels ?? ImageLabels.Default, priority, ct);
            var images = new JsonArray();
            foreach (var vector in vectors.Skip(offset).Take(inputs[index]["images"]!.AsArray().Count))
            {
                var shares = Shares(imageEncoder.Model, vector, embedded);
                var tags = embedded
                    .Select((label, position) => (label.Label, Score: shares[position]))
                    .OrderByDescending(tag => tag.Score)
                    .ThenBy(tag => tag.Label, StringComparer.Ordinal)
                    .AsEnumerable();
                if (labels is null) tags = tags.Where(tag => tag.Score >= ImageLabels.DefaultMinimumScore).Take(ImageLabels.DefaultTop);
                images.Add(new JsonObject
                {
                    ["tags"] = new JsonArray(tags.Select(tag => (JsonNode)new JsonObject { ["label"] = tag.Label, ["score"] = Math.Round(tag.Score, 4) }).ToArray()),
                });
            }
            results[index] = new JsonObject { ["results"] = images };
            offset += inputs[index]["images"]!.AsArray().Count;
        }
        return results;
    }

    async Task<JsonNode?[]> ReadText(IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, bool interactive, CancellationToken ct)
    {
        var reader = Reader(priority, interactive);
        var results = new JsonNode?[inputs.Count];
        for (var index = 0; index < inputs.Count; index++)
        {
            var images = new JsonArray();
            foreach (var file in ImageInputs.Read(inputs[index], MaxImages))
            {
                ct.ThrowIfCancellationRequested();
                var picture = ImageInputs.Decode(file, PpOcrTextReader.MaxDimension);
                var reading = await Task.Run(() => reader.Read(new BgrPixels(picture.Width, picture.Height, SwapRedAndBlue(picture.Rgb)), ct), ct);
                var lines = reading.Lines.Where(reader.IsText).ToArray();
                images.Add(new JsonObject
                {
                    ["text"] = string.Join('\n', lines.Select(line => line.Text)),
                    ["lines"] = new JsonArray(lines.Select(line => (JsonNode)new JsonObject
                    {
                        ["text"] = line.Text,
                        ["box"] = Box(line.Box, picture.Scale),
                        ["score"] = Math.Round(line.Score, 4),
                    }).ToArray()),
                });
            }
            results[index] = new JsonObject { ["results"] = images };
        }
        return results;
    }

    async Task<JsonNode?[]> FindFaces(IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, bool interactive, CancellationToken ct)
    {
        var analyzer = Faces(priority, interactive, ct);
        var results = new JsonNode?[inputs.Count];
        for (var index = 0; index < inputs.Count; index++)
        {
            var images = new JsonArray();
            foreach (var file in ImageInputs.Read(inputs[index], MaxImages))
            {
                ct.ThrowIfCancellationRequested();
                var picture = ImageInputs.Decode(file, FaceDetectionOptions.ReferenceLongEdge);
                var pixelScale = FacePixelScale.For(Math.Max(picture.Width, picture.Height), picture.OriginalLongEdge, FaceDetectionOptions.ReferenceLongEdge);
                // Faces come in fractions of the picture; the contract gives pixels of the input image.
                var (width, height) = (picture.Width * picture.Scale, picture.Height * picture.Scale);
                var found = await Task.Run(() => analyzer.Analyze(new FacePicture(picture.Width, picture.Height, picture.Rgb), pixelScale, ct), ct);
                images.Add(new JsonObject
                {
                    ["faces"] = new JsonArray(found.Faces.Select(face => (JsonNode)new JsonObject
                    {
                        ["box"] = new JsonArray(Pixels(face.Box.Left * width, 1), Pixels(face.Box.Top * height, 1), Pixels(face.Box.Width * width, 1), Pixels(face.Box.Height * height, 1)),
                        ["score"] = Math.Round(face.Score, 4),
                        ["landmarks"] = new JsonArray(face.Landmarks.Chunk(2).Select(p => (JsonNode)new JsonArray(Pixels(p[0] * width, 1), Pixels(p[1] * height, 1))).ToArray()),
                        ["vector"] = new JsonArray(face.Embedding.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()),
                    }).ToArray()),
                });
            }
            results[index] = new JsonObject { ["results"] = images };
        }
        return results;
    }

    static async Task<float[][]> EmbedImageFiles(SiglipImageEncoder encoder, IReadOnlyList<JsonObject> inputs, ModelWorkPriority priority, CancellationToken ct)
    {
        var prepared = new List<float[]>();
        foreach (var input in inputs)
        {
            foreach (var file in ImageInputs.Read(input, MaxImages))
            {
                ct.ThrowIfCancellationRequested();
                var picture = ImageInputs.Decode(file, ImageEncoderLongEdge);
                prepared.Add(encoder.Prepare(new RgbPixels(picture.Width, picture.Height, picture.Rgb)));
            }
        }
        return await encoder.EmbedAsync(prepared, priority, ct);
    }

    /// <summary>
    /// Each label's share among the labels of a picture. The cosines of SigLIP 2 are small on real photos, and its sigmoid
    /// leaves most labels at zero; the food check of the benchmark scores this way too.
    /// </summary>
    static double[] Shares(SiglipModel model, float[] vector, (string Label, float[] Vector)[] labels)
    {
        var logits = labels.Select(label => model.LogitScale * EmbeddingVectors.Cosine(vector, label.Vector)).ToArray();
        var top = logits.Max();
        var total = logits.Sum(logit => Math.Exp(logit - top));
        return logits.Select(logit => Math.Exp(logit - top) / total).ToArray();
    }

    /// <summary>The embedding of each label, as the caption the model was trained on. Known labels come from the cache.</summary>
    async Task<(string Label, float[] Vector)[]> LabelVectors(string modelId, SiglipTextEncoder encoder, IReadOnlyList<string> labels, ModelWorkPriority priority, CancellationToken ct, Func<string, string>? prompt = null)
    {
        prompt ??= SiglipTextEncoder.SearchPrompt;
        string Key(string label) => $"{modelId}\n{prompt(label)}";
        string[] missing;
        lock (_gate) missing = labels.Where(label => !_labels.ContainsKey(Key(label))).ToArray();
        var vectors = missing.Length > 0 ? await encoder.EmbedAsync(missing.Select(prompt).ToArray(), priority, ct) : [];
        lock (_gate)
        {
            var known = labels.Where(label => _labels.ContainsKey(Key(label))).ToDictionary(label => label, label => _labels[Key(label)], StringComparer.Ordinal);
            for (var index = 0; index < missing.Length; index++) known[missing[index]] = vectors[index];
            if (_labels.Count + missing.Length > MaxCachedLabels) _labels.Clear();
            for (var index = 0; index < missing.Length; index++) _labels[Key(missing[index])] = vectors[index];
            return labels.Select(label => (label, known[label])).ToArray();
        }
    }

    static ModelWorkPriority Priority(string lane) =>
        lane is "live" or "interactive" ? ModelWorkPriority.Interactive("node") : ModelWorkPriority.Background("node", 0);

    static JsonArray Vectors(IEnumerable<float[]> vectors) =>
        new(vectors.Select(v => (JsonNode)new JsonArray(v.Select(x => (JsonNode)JsonValue.Create(x)).ToArray())).ToArray());

    static JsonArray Box(TextBox box, double scale)
    {
        var xs = Enumerable.Range(0, 4).Select(corner => (double)box[corner].X).ToArray();
        var ys = Enumerable.Range(0, 4).Select(corner => (double)box[corner].Y).ToArray();
        return new JsonArray(Pixels(xs.Min(), scale), Pixels(ys.Min(), scale), Pixels(xs.Max() - xs.Min(), scale), Pixels(ys.Max() - ys.Min(), scale));
    }

    static JsonNode Pixels(double value, double scale) => JsonValue.Create(Math.Round(value * scale, 1));

    static byte[] SwapRedAndBlue(byte[] rgb)
    {
        var bgr = new byte[rgb.Length];
        for (var offset = 0; offset + 2 < rgb.Length; offset += 3)
        {
            bgr[offset] = rgb[offset + 2];
            bgr[offset + 1] = rgb[offset + 1];
            bgr[offset + 2] = rgb[offset];
        }
        return bgr;
    }

    static void OnlyFields(JsonObject input, string capability, params string[] fields)
    {
        foreach (var (key, _) in input)
        {
            if (!fields.Contains(key)) throw NodeFailure.Invalid($"{capability} takes {string.Join(" and ", fields)}, not {key}.", "input");
        }
    }

    static NativeModel? Pinned(string modelId, string capability, ModelKind kind, params string[] others)
    {
        if (ModelCatalog.Models.FirstOrDefault(m => m.Id == modelId && m.Kind == kind)?.Pack is not { } pack) return null;
        var with = others.Select(id => ModelCatalog.Find(id).Pack!).Select(p => new NativeModel(p.Id, p.Version, p.Digest, p.TotalBytes, capability)).ToArray();
        return new NativeModel(pack.Id, pack.Version, pack.Digest, pack.TotalBytes + with.Sum(m => m.Bytes), capability, with);
    }

    ModelRuntime Runtime()
    {
        lock (_gate)
        {
            _runtime ??= new ModelRuntime(ModelRuntimeOptions.FromEnvironment() with { PacksRoot = packs.Root });
            if (_runtime.UnavailableReason is { } reason)
                throw new NodeFailure(503, "function_unavailable", $"No local model runs on this computer: {reason}");
            return _runtime;
        }
    }

    /// <summary>
    /// One value for each key. Checking a model hashes its files, so this runs outside any lock; other calls of the same
    /// key wait for it, and a failure is tried again by the next call, for example after the pack is installed.
    /// </summary>
    static T Once<TKey, T>(ConcurrentDictionary<TKey, Lazy<T>> values, TKey key, Func<T> make) where TKey : notnull
    {
        var value = values.GetOrAdd(key, _ => new Lazy<T>(make));
        try
        {
            return value.Value;
        }
        catch
        {
            values.TryRemove(new KeyValuePair<TKey, Lazy<T>>(key, value));
            throw;
        }
    }

    TextEmbedder Embedder(string modelId) => Once(_embedders, modelId, () => new TextEmbedder(Runtime(), modelId));

    FoodEstimator FoodEstimator() => Once(_foodEstimators, ModelCatalog.CalorieKId, () =>
    {
        var runtime = Runtime();
        return new FoodEstimator(runtime, runtime.Registry.Verify(ModelCatalog.CalorieKId));
    });

    (SiglipImageEncoder Image, SiglipTextEncoder Text) Encoders(string modelId) => Once(_encoders, modelId, () =>
    {
        var runtime = Runtime();
        var model = SiglipModel.Load(runtime.Registry.Verify(modelId));
        return (new SiglipImageEncoder(runtime, model), new SiglipTextEncoder(runtime, model));
    });

    PpOcrTextReader Reader(ModelWorkPriority priority, bool interactive) => Once(_readers, interactive, () =>
    {
        var runtime = Runtime();
        return new PpOcrTextReader(runtime, TextReadingModels.Load(runtime.Registry), priority);
    });

    FaceLaneAnalyzer Faces(ModelWorkPriority priority, bool interactive, CancellationToken ct) =>
        Once(_faces, interactive, () => FaceLaneAnalyzer.Open(Runtime(), priority, ct));
}
