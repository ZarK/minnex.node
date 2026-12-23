using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Packs;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Pool;

/// <summary>One image item in a batch <c>library.analyze</c> call, carrying 512 px Medium and optional 1024 px Large thumbnail bytes.</summary>
public sealed record LibraryAnalyzeItem(string Id, byte[] Medium512, byte[]? Large1024 = null);

/// <summary>Request payload for batch <c>library.analyze</c>.</summary>
public sealed record LibraryAnalyzeRequest(
    IReadOnlyList<LibraryAnalyzeItem> Items,
    IReadOnlyList<string> Stages,
    IReadOnlyDictionary<string, ModelPin>? ModelPins = null,
    string Lane = "background");

/// <summary>Result for one item from <c>library.analyze</c>.</summary>
public sealed record LibraryAnalyzeItemResult(
    string Id,
    JsonObject Outputs);

/// <summary>Complete batch result of <c>library.analyze</c>, including exact model digests used.</summary>
public sealed record LibraryAnalyzeResponse(
    IReadOnlyList<LibraryAnalyzeItemResult> Results,
    IReadOnlyList<ModelUsed> Models,
    string NodeId,
    string Device);

/// <summary>Executes batch <c>library.analyze</c> over 512 px / 1024 px thumbnails with strict ModelPin SHA-256 verification.</summary>
public interface ILibraryAnalysisEngine
{
    /// <summary>Expected model metadata (id, version, SHA-256 digest) for each requested stage.</summary>
    IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages);

    /// <summary>Runs the requested analysis stages on the decoded thumbnails after pin verification.</summary>
    Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct);
}

/// <summary>
/// Validates <c>library.analyze</c> inputs and enforces exact <see cref="ModelPin"/> SHA-256 digest parity
/// before local execution or remote peer dispatch.
/// </summary>
public static class LibraryAnalyzeContract
{
    public const int MaxBatchItems = 64;
    public const int MaxThumbnailBytes = 8 * 1024 * 1024;

    public static readonly string[] AllStages =
    [
        "visual",       // SigLIP 2 embeddings + tags
        "sensitivity",  // ViT sensitivity check
        "copy",         // CopyNCE copy-detection descriptor
        "faces",        // YuNet + AuraFace + MediaPipe landmarks
        "pets",         // YOLOX + DINOv2 animal detection & embeddings
        "ocr",          // PP-OCRv6 text reading
        "food",         // CalorieK + food check
    ];

    static readonly HashSet<string> ValidStages = new(AllStages, StringComparer.Ordinal);

    /// <summary>Maps each stage to the pinned Minnex.Node.Runtime catalog model ids it uses.</summary>
    public static IReadOnlyList<string> StageModelIds(string stage) => stage switch
    {
        "visual" => [ModelCatalog.DefaultImageModelId],
        "sensitivity" => [ModelCatalog.SensitivityDetectorId],
        "copy" => [ModelCatalog.CopyNceId],
        "faces" => [ModelCatalog.YunetFaceDetectorId, ModelCatalog.AuraFaceId, ModelCatalog.FaceLandmarkerId],
        "pets" => [ModelCatalog.YoloxAnimalDetectorId, ModelCatalog.Dinov2SmallId],
        "ocr" => [ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId],
        "food" => [ModelCatalog.DefaultImageModelId, ModelCatalog.CalorieKId],
        _ => throw NodeFailure.Invalid($"Unknown library.analyze stage '{stage}'.", "stages"),
    };

    public static IReadOnlyList<ModelUsed> CatalogModelsForStages(IReadOnlyList<string> stages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ModelUsed>();
        foreach (var stage in stages)
        {
            foreach (var modelId in StageModelIds(stage))
            {
                if (!seen.Add(modelId)) continue;
                var model = ModelCatalog.Find(modelId);
                var pack = model.Pack!;
                list.Add(new ModelUsed(pack.Id, pack.Version, pack.Digest));
            }
        }
        return list;
    }

    /// <summary>Verifies every caller-supplied ModelPin matches the exact model id and 64-hex SHA-256 digest.</summary>
    public static void VerifyModelPins(
        IReadOnlyDictionary<string, ModelPin>? pins,
        IReadOnlyList<ModelUsed> actualModels)
    {
        if (pins is null || pins.Count == 0) return;
        var byId = actualModels.ToDictionary(m => m.Id, StringComparer.Ordinal);
        foreach (var (key, pin) in pins)
        {
            var modelId = string.IsNullOrWhiteSpace(pin.Id) ? key : pin.Id;
            if (!byId.TryGetValue(modelId, out var actual))
                throw new NodeFailure(409, "model_mismatch", $"Model pin '{modelId}' is not part of the resolved stage models.");
            if (string.IsNullOrWhiteSpace(pin.Sha256) || !Ids.Sha256().IsMatch(pin.Sha256))
                throw NodeFailure.Invalid($"Model pin '{modelId}' requires a 64-character lowercase hex sha256.", "modelPins");
            if (!string.Equals(pin.Sha256, actual.Sha256, StringComparison.Ordinal))
            {
                throw new NodeFailure(
                    409,
                    "model_mismatch",
                    $"Model '{modelId}' digest {actual.Sha256} does not match pinned sha256 {pin.Sha256}.");
            }
        }
    }

    public static LibraryAnalyzeRequest ParseJson(JsonObject? body)
    {
        if (body is null) throw NodeFailure.Invalid("library.analyze payload is required.");
        if (body["items"] is not JsonArray itemsArr || itemsArr.Count < 1 || itemsArr.Count > MaxBatchItems)
            throw NodeFailure.Invalid($"items must contain 1 to {MaxBatchItems} entries.", "items");

        var items = new List<LibraryAnalyzeItem>(itemsArr.Count);
        foreach (var node in itemsArr)
        {
            if (node is not JsonObject obj) throw NodeFailure.Invalid("Each item must be a JSON object.", "items");
            var id = (string?)obj["id"];
            if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
                throw NodeFailure.Invalid("Each item needs an id (1..200 characters).", "items");
            var medium = DecodeThumbnail((string?)obj["medium512"], "medium512");
            var large = obj["large1024"] is JsonValue lv && lv.GetValueKind() == JsonValueKind.String
                ? DecodeThumbnail(lv.GetValue<string>(), "large1024")
                : null;
            items.Add(new LibraryAnalyzeItem(id, medium, large));
        }

        List<string> stages;
        if (body["stages"] is JsonArray stagesArr)
        {
            if (stagesArr.Count == 0) throw NodeFailure.Invalid("stages must not be empty.", "stages");
            stages = [];
            foreach (var s in stagesArr)
            {
                if (s?.GetValueKind() != JsonValueKind.String || !ValidStages.Contains(s.GetValue<string>()))
                    throw NodeFailure.Invalid($"Unknown stage '{s}'. Valid stages: {string.Join(", ", AllStages)}.", "stages");
                var name = s.GetValue<string>();
                if (!stages.Contains(name, StringComparer.Ordinal)) stages.Add(name);
            }
        }
        else
        {
            stages = [.. AllStages];
        }

        Dictionary<string, ModelPin>? pins = null;
        if (body["modelPins"] is JsonObject pinsObj)
        {
            pins = new Dictionary<string, ModelPin>(StringComparer.Ordinal);
            foreach (var (k, v) in pinsObj)
            {
                if (v is not JsonObject pObj) throw NodeFailure.Invalid($"modelPins.{k} must be an object.", "modelPins");
                pins[k] = new ModelPin((string?)pObj["id"] ?? k, (string?)pObj["sha256"], (string?)pObj["fingerprint"]);
            }
        }

        var lane = (string?)body["lane"] ?? "background";
        if (!Ids.Lanes.Contains(lane)) throw NodeFailure.Invalid("lane must be live, interactive, background, or idle.", "lane");

        return new LibraryAnalyzeRequest(items, stages, pins, lane);
    }

    public static JsonObject ToJson(LibraryAnalyzeRequest request)
    {
        var itemsArr = new JsonArray();
        foreach (var item in request.Items)
        {
            var obj = new JsonObject
            {
                ["id"] = item.Id,
                ["medium512"] = Convert.ToBase64String(item.Medium512),
            };
            if (item.Large1024 is not null) obj["large1024"] = Convert.ToBase64String(item.Large1024);
            itemsArr.Add(obj);
        }
        var root = new JsonObject
        {
            ["items"] = itemsArr,
            ["stages"] = new JsonArray(request.Stages.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["lane"] = request.Lane,
        };
        if (request.ModelPins is { Count: > 0 })
        {
            var pinsObj = new JsonObject();
            foreach (var (k, v) in request.ModelPins)
            {
                pinsObj[k] = new JsonObject
                {
                    ["id"] = v.Id ?? k,
                    ["sha256"] = v.Sha256,
                };
            }
            root["modelPins"] = pinsObj;
        }
        return root;
    }

    public static JsonObject ToJson(LibraryAnalyzeResponse response)
    {
        var results = new JsonArray();
        foreach (var item in response.Results)
        {
            results.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["outputs"] = item.Outputs.DeepClone(),
            });
        }

        var models = new JsonArray();
        foreach (var model in response.Models)
        {
            var m = new JsonObject
            {
                ["id"] = model.Id,
                ["version"] = model.Version,
                ["sha256"] = model.Sha256,
            };
            if (model.Fingerprint is not null) m["fingerprint"] = model.Fingerprint;
            models.Add(m);
        }

        return new JsonObject
        {
            ["results"] = results,
            ["models"] = models,
            ["nodeId"] = response.NodeId,
            ["device"] = response.Device,
        };
    }

    public static LibraryAnalyzeResponse ParseResponse(JsonObject? body)
    {
        if (body is null) throw new InvalidOperationException("library.analyze response body is empty.");
        if (body["results"] is not JsonArray resultsArr)
            throw new InvalidOperationException("library.analyze response is missing results.");
        if (body["models"] is not JsonArray modelsArr)
            throw new InvalidOperationException("library.analyze response is missing models.");

        var results = new List<LibraryAnalyzeItemResult>(resultsArr.Count);
        foreach (var entry in resultsArr)
        {
            if (entry is not JsonObject obj) throw new InvalidOperationException("library.analyze result entry must be an object.");
            var id = (string?)obj["id"] ?? throw new InvalidOperationException("library.analyze result entry is missing id.");
            var outputs = obj["outputs"] is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject();
            results.Add(new LibraryAnalyzeItemResult(id, outputs));
        }

        var models = new List<ModelUsed>(modelsArr.Count);
        foreach (var entry in modelsArr)
        {
            if (entry is not JsonObject obj) throw new InvalidOperationException("library.analyze model entry must be an object.");
            models.Add(new ModelUsed(
                (string?)obj["id"] ?? "",
                (string?)obj["version"] ?? "",
                (string?)obj["sha256"] ?? "",
                (string?)obj["fingerprint"]));
        }

        return new LibraryAnalyzeResponse(
            results,
            models,
            (string?)body["nodeId"] ?? "remote",
            (string?)body["device"] ?? "cpu");
    }

    static byte[] DecodeThumbnail(string? base64, string field)
    {
        if (string.IsNullOrWhiteSpace(base64))
            throw NodeFailure.Invalid($"{field} is required.", field);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { throw NodeFailure.Invalid($"{field} must be valid base64.", field); }
        if (bytes.Length == 0 || bytes.Length > MaxThumbnailBytes)
            throw NodeFailure.Invalid($"{field} must be between 1 and {MaxThumbnailBytes} bytes.", field);
        return bytes;
    }
}

/// <summary>
/// Production <see cref="ILibraryAnalysisEngine"/> wired to <see cref="Minnex.Node.Runtime"/> ONNX engines
/// (SigLIP 2, ViT sensitivity, CopyNCE, YuNet/AuraFace/MediaPipe, YOLOX/DINOv2, PP-OCRv6, CalorieK) via <see cref="PackStore"/>.
/// </summary>
public sealed class RuntimeLibraryAnalysisEngine(PackStore packs, OnnxEngine? onnx = null) : ILibraryAnalysisEngine
{
    public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
        LibraryAnalyzeContract.CatalogModelsForStages(stages);

    public async Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
    {
        var models = ModelsForStages(request.Stages);
        LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, models);

        // Verify required packs are installed before executing ONNX sessions.
        foreach (var model in models)
        {
            string state;
            try { state = packs.Get(model.Id).State; }
            catch (PackException) { state = "not-installed"; }
            if (state != "installed")
            {
                throw new NodeFailure(
                    409,
                    state == "needs-acceptance" ? "acceptance_required" : "pack_missing",
                    $"Model pack '{model.Id}' is {state}.",
                    $"Install {model.Id}: minnex-node packs install {model.Id}");
            }
        }

        if (onnx is null)
            throw new NodeFailure(503, "function_unavailable", "ONNX runtime engine is not configured.");

        var itemResults = new List<LibraryAnalyzeItemResult>(request.Items.Count);
        var device = onnx.DeviceFor(models[0].Id);

        foreach (var item in request.Items)
        {
            ct.ThrowIfCancellationRequested();
            var mediumInline = InlineImage(item.Medium512);
            var largeBytes = item.Large1024 ?? item.Medium512;
            var largeInline = InlineImage(largeBytes);
            var outputs = new JsonObject();

            foreach (var stage in request.Stages)
            {
                switch (stage)
                {
                    case "visual":
                    {
                        var imgInput = new JsonObject { ["images"] = new JsonArray(mediumInline.DeepClone()) };
                        var emb = await onnx.RunBatch(ModelCatalog.DefaultImageModelId, "embed.image", [imgInput], request.Lane, ct);
                        var tags = await onnx.RunBatch(ModelCatalog.DefaultImageModelId, "image.tags", [imgInput], request.Lane, ct);
                        outputs["visual"] = new JsonObject
                        {
                            ["embedding"] = emb[0]?.DeepClone(),
                            ["tags"] = tags[0]?.DeepClone(),
                        };
                        break;
                    }
                    case "faces":
                    {
                        var faceInput = new JsonObject { ["images"] = new JsonArray(largeInline.DeepClone()) };
                        var faces = await onnx.RunBatch(ModelCatalog.YunetFaceDetectorId, "faces", [faceInput], request.Lane, ct);
                        outputs["faces"] = faces[0]?.DeepClone();
                        break;
                    }
                    case "ocr":
                    {
                        var ocrInput = new JsonObject { ["images"] = new JsonArray(largeInline.DeepClone()) };
                        var ocr = await onnx.RunBatch(ModelCatalog.TextDetectorId, "ocr", [ocrInput], request.Lane, ct);
                        outputs["ocr"] = ocr[0]?.DeepClone();
                        break;
                    }
                    case "food":
                    {
                        var foodInput = new JsonObject { ["images"] = new JsonArray(mediumInline.DeepClone()) };
                        var food = await onnx.RunBatch(ModelCatalog.DefaultImageModelId, "food.recognize", [foodInput], request.Lane, ct);
                        outputs["food"] = food[0]?.DeepClone();
                        break;
                    }
                    case "sensitivity":
                    {
                        var runtime = onnx.GetRuntime();
                        var detector = SensitivityDetector.Load(runtime, runtime.Registry.Verify(ModelCatalog.SensitivityDetectorId, ct));
                        var decoded = ImageInputs.Decode(item.Medium512, 512);
                        var scores = await detector.ReadAsync([detector.Prepare(new RgbPixels(decoded.Width, decoded.Height, decoded.Rgb))], Priority(request.Lane), ct);
                        outputs["sensitivity"] = new JsonObject { ["score"] = scores[0] };
                        break;
                    }
                    case "copy":
                    {
                        var runtime = onnx.GetRuntime();
                        var encoder = CopyDescriptorEncoder.Open(runtime, ct);
                        var decoded = ImageInputs.Decode(item.Medium512, 512);
                        var vectors = await encoder.DescribeAsync([new RgbPixels(decoded.Width, decoded.Height, decoded.Rgb)], Priority(request.Lane), ct);
                        outputs["copy"] = new JsonObject
                        {
                            ["descriptor"] = new JsonArray(vectors[0].Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                            ["dims"] = vectors[0].Length,
                        };
                        break;
                    }
                    case "pets":
                    {
                        var runtime = onnx.GetRuntime();
                        var analyzer = AnimalLaneAnalyzer.Open(runtime, ct);
                        var decoded = ImageInputs.Decode(item.Large1024 ?? item.Medium512, 1024);
                        var picture = await Task.Run(() => analyzer.Analyze(new RgbPixels(decoded.Width, decoded.Height, decoded.Rgb), Priority(request.Lane), ct), ct);
                        var animalsArr = new JsonArray();
                        foreach (var a in picture.Animals)
                        {
                            animalsArr.Add(new JsonObject
                            {
                                ["species"] = a.Species.ToString().ToLowerInvariant(),
                                ["score"] = a.Score,
                                ["box"] = new JsonObject { ["x"] = a.Box.X, ["y"] = a.Box.Y, ["width"] = a.Box.Width, ["height"] = a.Box.Height },
                                ["embedding"] = new JsonArray(a.Embedding.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                            });
                        }
                        var personsArr = new JsonArray();
                        foreach (var p in picture.Persons)
                        {
                            personsArr.Add(new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["width"] = p.Width, ["height"] = p.Height });
                        }
                        outputs["pets"] = new JsonObject { ["animals"] = animalsArr, ["persons"] = personsArr };
                        break;
                    }
                }
            }

            itemResults.Add(new LibraryAnalyzeItemResult(item.Id, outputs));
        }

        return new LibraryAnalyzeResponse(itemResults, models, nodeId, device);
    }

    static JsonObject InlineImage(byte[] bytes) => new()
    {
        ["base64"] = Convert.ToBase64String(bytes),
        ["mediaType"] = DetectMediaType(bytes),
    };

    static string DetectMediaType(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";
        if (bytes.Length >= 4 && ((bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00)
            || (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A)))
            return "image/tiff";
        return "image/jpeg";
    }

    static ModelWorkPriority Priority(string lane) => lane switch
    {
        "live" or "interactive" => ModelWorkPriority.Interactive("node"),
        _ => ModelWorkPriority.Background("node", 0),
    };
}
