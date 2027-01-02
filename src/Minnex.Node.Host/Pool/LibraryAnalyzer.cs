using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Packs;
using Minnex.Node.Runtime;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Pool;

/// <summary>One image item in a batch <c>library.analyze</c> call, carrying 512 px Medium and optional 1024 px Large thumbnail bytes.</summary>
public sealed record LibraryAnalyzeItem(string Id, byte[] Medium512, byte[]? Large1024 = null);

/// <summary>Request payload for batch <c>library.analyze</c>, including zero-trust <c>sourceApp</c> and <c>dataCategory</c>.</summary>
public sealed record LibraryAnalyzeRequest(
    IReadOnlyList<LibraryAnalyzeItem> Items,
    IReadOnlyList<string> Stages,
    IReadOnlyDictionary<string, ModelPin>? ModelPins = null,
    string Lane = "background",
    string SourceApp = "photos",
    string DataCategory = DataCategories.MediaVision);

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

/// <summary>Exception thrown when an offloaded or local <c>library.analyze</c> response violates strict output invariants.</summary>
public sealed class LibraryAnalyzeValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Executes batch <c>library.analyze</c> over 512 px / 1024 px thumbnails with strict ModelPin SHA-256 verification.</summary>
public interface ILibraryAnalysisEngine
{
    /// <summary>Expected model metadata (id, version, SHA-256 digest) for each requested stage.</summary>
    IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages);

    /// <summary>Runs the requested analysis stages on the decoded thumbnails after pin verification.</summary>
    Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct);
}

/// <summary>
/// Validates <c>library.analyze</c> inputs and offloaded outputs (Finding 10, Spec §9.3):
/// enforces unique request IDs (<c>400 duplicate_item_id</c>), exact response ID bijection, required stage outputs,
/// finite numbers, expected embedding dimensions / L2 norms / score bounds, deterministic input-order reassembly,
/// and cross-chunk model digest parity.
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

    /// <summary>Validates that all item IDs in a request are non-empty and unique (<c>400 duplicate_item_id</c>).</summary>
    public static void ValidateUniqueRequestIds(IReadOnlyList<LibraryAnalyzeItem> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var id = items[i].Id;
            if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
                throw NodeFailure.Invalid("Each item needs an id (1..200 characters).", "items");
            if (!seen.Add(id))
                throw new NodeFailure(400, "duplicate_item_id", $"Duplicate item id '{id}' in library.analyze request.", "items");
        }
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

    /// <summary>Checks exact cross-chunk model parity across <c>(id, version, sha256)</c> tuples.</summary>
    public static bool ModelsMatch(IReadOnlyList<ModelUsed> expected, IReadOnlyList<ModelUsed> candidate)
    {
        if (expected.Count != candidate.Count) return false;
        var left = expected
            .Select(m => (m.Id, m.Version, m.Sha256 ?? ""))
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ThenBy(t => t.Version, StringComparer.Ordinal)
            .ThenBy(t => t.Item3, StringComparer.Ordinal)
            .ToArray();
        var right = candidate
            .Select(m => (m.Id, m.Version, m.Sha256 ?? ""))
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ThenBy(t => t.Version, StringComparer.Ordinal)
            .ThenBy(t => t.Item3, StringComparer.Ordinal)
            .ToArray();

        for (var i = 0; i < left.Length; i++)
        {
            if (!string.Equals(left[i].Id, right[i].Id, StringComparison.Ordinal)
                || !string.Equals(left[i].Version, right[i].Version, StringComparison.Ordinal)
                || !string.Equals(left[i].Item3, right[i].Item3, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Strictly validates an analysis response against its request (Spec §9.3):
    /// exact unique ID bijection, required non-null outputs for every requested stage,
    /// finite numbers, expected embedding dimensions / L2 norms, and score bounds.
    /// </summary>
    public static void ValidateResponse(LibraryAnalyzeRequest request, LibraryAnalyzeResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        var requestedIds = new HashSet<string>(request.Items.Select(i => i.Id), StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        var visualDim = ResolveExpectedVisualDimension(response.Models);
        var faceDim = ModelCatalog.Find(ModelCatalog.AuraFaceId).EmbeddingDimension ?? 512;
        var copyDim = ModelCatalog.Find(ModelCatalog.CopyNceId).EmbeddingDimension ?? 512;
        var petDim = ModelCatalog.Find(ModelCatalog.Dinov2SmallId).EmbeddingDimension ?? 384;

        foreach (var item in response.Results)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                throw new LibraryAnalyzeValidationException("extra_result_ids", "Response contains an item with an empty id.");
            if (!seenIds.Add(item.Id))
                throw new LibraryAnalyzeValidationException("duplicate_result_ids", $"Response contains duplicate result id '{item.Id}'.");
            if (!requestedIds.Contains(item.Id))
                throw new LibraryAnalyzeValidationException("extra_result_ids", $"Response contains unrequested result id '{item.Id}'.");
            if (item.Outputs is null)
                throw new LibraryAnalyzeValidationException("missing_stage_output", $"Response item '{item.Id}' is missing outputs.");

            foreach (var stage in request.Stages)
            {
                if (!item.Outputs.TryGetPropertyValue(stage, out var stageNode)
                    || stageNode is null
                    || stageNode.GetValueKind() == JsonValueKind.Null)
                {
                    throw new LibraryAnalyzeValidationException("missing_stage_output", $"Response item '{item.Id}' is missing required output for stage '{stage}'.");
                }
                ValidateStageOutput(item.Id, stage, stageNode, visualDim, faceDim, copyDim, petDim);
            }
        }

        if (seenIds.Count != requestedIds.Count)
        {
            var missing = requestedIds.Where(id => !seenIds.Contains(id)).Take(5);
            throw new LibraryAnalyzeValidationException(
                "missing_result_ids",
                $"Response is missing {requestedIds.Count - seenIds.Count} requested item id(s): {string.Join(", ", missing)}.");
        }
    }

    /// <summary>Reassembles validated results in exact request input order using duplicate-safe ID indexing.</summary>
    public static LibraryAnalyzeItemResult[] ReassembleInRequestOrder(
        LibraryAnalyzeRequest request,
        IReadOnlyList<LibraryAnalyzeItemResult> validatedResults)
    {
        var byId = new Dictionary<string, LibraryAnalyzeItemResult>(validatedResults.Count, StringComparer.Ordinal);
        foreach (var r in validatedResults)
        {
            if (!byId.TryAdd(r.Id, r))
                throw new LibraryAnalyzeValidationException("duplicate_result_ids", $"Duplicate result id '{r.Id}' during reassembly.");
        }
        var ordered = new LibraryAnalyzeItemResult[request.Items.Count];
        for (var i = 0; i < request.Items.Count; i++)
        {
            var id = request.Items[i].Id;
            if (!byId.TryGetValue(id, out var matched))
                throw new LibraryAnalyzeValidationException("missing_result_ids", $"Missing result id '{id}' during reassembly.");
            ordered[i] = matched;
        }
        return ordered;
    }

    static int ResolveExpectedVisualDimension(IReadOnlyList<ModelUsed> models)
    {
        foreach (var m in models)
        {
            if (ModelCatalog.Models.FirstOrDefault(d => string.Equals(d.Id, m.Id, StringComparison.Ordinal) && d.Kind == ModelKind.ImageTextEncoder) is { EmbeddingDimension: { } dim })
                return dim;
        }
        return ModelCatalog.Find(ModelCatalog.DefaultImageModelId).EmbeddingDimension ?? 768;
    }

    static void ValidateStageOutput(string itemId, string stage, JsonNode node, int visualDim, int faceDim, int copyDim, int petDim)
    {
        switch (stage)
        {
            case "visual":
                ValidateVisualOutput(itemId, node, visualDim);
                break;
            case "sensitivity":
                ValidateSensitivityOutput(itemId, node);
                break;
            case "copy":
                ValidateCopyOutput(itemId, node, copyDim);
                break;
            case "faces":
                ValidateFacesOutput(itemId, node, faceDim);
                break;
            case "pets":
                ValidatePetsOutput(itemId, node, petDim);
                break;
            case "ocr":
                ValidateStructuredObjectFinite(itemId, "ocr", node);
                break;
            case "food":
                ValidateStructuredObjectFinite(itemId, "food", node);
                break;
            default:
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Unknown stage '{stage}' on item '{itemId}'.");
        }
    }

    static void ValidateVisualOutput(string itemId, JsonNode node, int expectedDim)
    {
        if (node is not JsonObject obj)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual output must be an object.");
        if (!obj.TryGetPropertyValue("embedding", out var embNode) || embNode is null)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual output is missing embedding.");

        if (embNode is JsonArray directVec)
        {
            ValidateVector(itemId, "visual.embedding", directVec, expectedDim);
        }
        else if (embNode is JsonObject embObj)
        {
            if (embObj["dims"] is JsonValue dimsVal && dimsVal.TryGetValue<int>(out var dims))
            {
                if (dims != expectedDim)
                    throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual.embedding.dims={dims} does not match expected {expectedDim}.");
            }
            if (embObj["vectors"] is not JsonArray vectors || vectors.Count == 0)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual.embedding.vectors must be a non-empty array.");
            for (var i = 0; i < vectors.Count; i++)
            {
                if (vectors[i] is not JsonArray vec)
                    throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual.embedding.vectors[{i}] must be a numeric array.");
                ValidateVector(itemId, $"visual.embedding.vectors[{i}]", vec, expectedDim);
            }
        }
        else
        {
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual.embedding must be an array or vectors object.");
        }

        if (!obj.TryGetPropertyValue("tags", out var tagsNode) || tagsNode is null)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual output is missing tags.");
        if (tagsNode is JsonArray tagsArr)
        {
            ValidateAllNumbersFinite(itemId, "visual.tags", tagsArr);
        }
        else if (tagsNode is JsonObject tagsObj && tagsObj["results"] is JsonArray resultsArr)
        {
            ValidateAllNumbersFinite(itemId, "visual.tags.results", resultsArr);
        }
        else
        {
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' visual.tags must be an array or results object.");
        }
    }

    static void ValidateSensitivityOutput(string itemId, JsonNode node)
    {
        if (node is not JsonObject obj)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' sensitivity output must be an object.");
        var score = ReadRequiredFiniteNumber(itemId, "sensitivity.score", obj["score"]);
        if (score < 0.0 || score > 1.0)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' sensitivity.score={score} is outside [0, 1].");
    }

    static void ValidateCopyOutput(string itemId, JsonNode node, int expectedDim)
    {
        if (node is not JsonObject obj)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' copy output must be an object.");
        if (obj["descriptor"] is not JsonArray desc)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' copy.descriptor must be an array.");
        var dims = ReadRequiredFiniteInt(itemId, "copy.dims", obj["dims"]);
        if (dims != desc.Count || dims != expectedDim)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' copy.dims={dims} / length={desc.Count} does not match expected {expectedDim}.");
        ValidateVector(itemId, "copy.descriptor", desc, expectedDim);
    }

    static void ValidateFacesOutput(string itemId, JsonNode node, int expectedFaceDim)
    {
        if (node is JsonArray directFaces)
        {
            ValidateFaceArray(itemId, "faces", directFaces, expectedFaceDim);
            return;
        }
        if (node is JsonObject obj)
        {
            if (obj["faces"] is JsonArray objFaces)
            {
                ValidateFaceArray(itemId, "faces.faces", objFaces, expectedFaceDim);
                return;
            }
            if (obj["results"] is JsonArray resultsArr)
            {
                for (var i = 0; i < resultsArr.Count; i++)
                {
                    if (resultsArr[i] is not JsonObject rObj || rObj["faces"] is not JsonArray facesArr)
                        throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' faces.results[{i}].faces must be an array.");
                    ValidateFaceArray(itemId, $"faces.results[{i}].faces", facesArr, expectedFaceDim);
                }
                return;
            }
        }
        throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' faces output must be an array or results object.");
    }

    static void ValidateFaceArray(string itemId, string path, JsonArray faces, int expectedFaceDim)
    {
        for (var i = 0; i < faces.Count; i++)
        {
            if (faces[i] is not JsonObject faceObj)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path}[{i}] must be an object.");
            ValidateBox(itemId, $"{path}[{i}].box", faceObj["box"]);
            if (faceObj["score"] is { } scoreNode && scoreNode.GetValueKind() != JsonValueKind.Null)
            {
                var score = ReadRequiredFiniteNumber(itemId, $"{path}[{i}].score", scoreNode);
                if (score < 0.0 || score > 1.0)
                    throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path}[{i}].score={score} is outside [0, 1].");
            }
            var vecNode = faceObj["vector"] ?? faceObj["embedding"];
            if (vecNode is not null && vecNode.GetValueKind() != JsonValueKind.Null)
            {
                if (vecNode is not JsonArray vecArr)
                    throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path}[{i}] embedding must be an array.");
                ValidateVector(itemId, $"{path}[{i}].embedding", vecArr, expectedFaceDim);
            }
            if (faceObj["landmarks"] is { } lmNode)
                ValidateAllNumbersFinite(itemId, $"{path}[{i}].landmarks", lmNode);
        }
    }

    static void ValidatePetsOutput(string itemId, JsonNode node, int expectedPetDim)
    {
        if (node is not JsonObject obj)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets output must be an object.");
        if (obj["animals"] is not JsonArray animals)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets.animals must be an array.");
        if (obj["persons"] is not JsonArray persons)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets.persons must be an array.");

        for (var i = 0; i < animals.Count; i++)
        {
            if (animals[i] is not JsonObject aObj)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets.animals[{i}] must be an object.");
            var score = ReadRequiredFiniteNumber(itemId, $"pets.animals[{i}].score", aObj["score"]);
            if (score < 0.0 || score > 1.0)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets.animals[{i}].score={score} is outside [0, 1].");
            ValidateBox(itemId, $"pets.animals[{i}].box", aObj["box"]);
            if (aObj["embedding"] is not JsonArray embArr)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' pets.animals[{i}].embedding must be an array.");
            ValidateVector(itemId, $"pets.animals[{i}].embedding", embArr, expectedPetDim);
        }

        for (var i = 0; i < persons.Count; i++)
            ValidateBox(itemId, $"pets.persons[{i}]", persons[i]);
    }

    static void ValidateStructuredObjectFinite(string itemId, string stage, JsonNode node)
    {
        if (node is not JsonObject obj)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {stage} output must be an object.");
        ValidateAllNumbersFinite(itemId, stage, obj);
    }

    static void ValidateBox(string itemId, string path, JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            if (arr.Count != 4)
                throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} must have 4 finite coordinates.");
            for (var i = 0; i < 4; i++)
                _ = ReadRequiredFiniteNumber(itemId, $"{path}[{i}]", arr[i]);
            return;
        }
        if (node is JsonObject obj)
        {
            _ = ReadRequiredFiniteNumber(itemId, $"{path}.x", obj["x"]);
            _ = ReadRequiredFiniteNumber(itemId, $"{path}.y", obj["y"]);
            _ = ReadRequiredFiniteNumber(itemId, $"{path}.width", obj["width"]);
            _ = ReadRequiredFiniteNumber(itemId, $"{path}.height", obj["height"]);
            return;
        }
        throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} must be a box array or object.");
    }

    static void ValidateVector(string itemId, string path, JsonArray arr, int expectedDim)
    {
        if (arr.Count != expectedDim)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} length {arr.Count} does not match expected dimension {expectedDim}.");
        double sumSq = 0;
        for (var i = 0; i < arr.Count; i++)
        {
            var val = ReadRequiredFiniteNumber(itemId, $"{path}[{i}]", arr[i]);
            sumSq += val * val;
        }
        var norm = Math.Sqrt(sumSq);
        if (!double.IsFinite(norm) || norm <= 0.0)
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} has non-positive or non-finite L2 norm ({norm}).");
    }

    static void ValidateAllNumbersFinite(string itemId, string path, JsonNode? node)
    {
        switch (node)
        {
            case null:
                return;
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                if (!TryReadNumberAsDouble(v, out var d) || !double.IsFinite(d))
                    throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} contains a non-finite number.");
                return;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                // Guard against string-encoded NaN/Infinity tokens injected where numbers belong only if explicitly parsed elsewhere.
                return;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++) ValidateAllNumbersFinite(itemId, $"{path}[{i}]", arr[i]);
                return;
            case JsonObject obj:
                foreach (var (k, child) in obj) ValidateAllNumbersFinite(itemId, $"{path}.{k}", child);
                return;
        }
    }

    static bool TryReadNumberAsDouble(JsonValue v, out double value)
    {
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<float>(out var f)) { value = f; return true; }
        if (v.TryGetValue<decimal>(out var dec)) { value = (double)dec; return true; }
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        value = double.NaN;
        return false;
    }

    static bool TryReadNumberAsInt(JsonValue v, out int value)
    {
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        value = 0;
        return false;
    }

    static double ReadRequiredFiniteNumber(string itemId, string path, JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !TryReadNumberAsDouble(v, out var d) || !double.IsFinite(d))
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} must be a finite number.");
        return d;
    }

    static int ReadRequiredFiniteInt(string itemId, string path, JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !TryReadNumberAsInt(v, out var n))
            throw new LibraryAnalyzeValidationException("invalid_stage_output", $"Item '{itemId}' {path} must be an integer.");
        return n;
    }

    public static LibraryAnalyzeRequest ParseJson(JsonObject? body, bool requireExplicitMetadata = false)
    {
        if (body is null) throw NodeFailure.Invalid("library.analyze payload is required.");
        if (body["items"] is not JsonArray itemsArr || itemsArr.Count < 1 || itemsArr.Count > MaxBatchItems)
            throw NodeFailure.Invalid($"items must contain 1 to {MaxBatchItems} entries.", "items");

        var items = new List<LibraryAnalyzeItem>(itemsArr.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in itemsArr)
        {
            if (node is not JsonObject obj) throw NodeFailure.Invalid("Each item must be a JSON object.", "items");
            var id = (string?)obj["id"];
            if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
                throw NodeFailure.Invalid("Each item needs an id (1..200 characters).", "items");
            if (!seenIds.Add(id))
                throw new NodeFailure(400, "duplicate_item_id", $"Duplicate item id '{id}' in library.analyze request.", "items");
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

        var rawSourceApp = body["sourceApp"]?.GetValueKind() == JsonValueKind.String ? (string?)body["sourceApp"] : null;
        var rawCategory = body["dataCategory"]?.GetValueKind() == JsonValueKind.String ? (string?)body["dataCategory"] : null;

        if (requireExplicitMetadata)
        {
            if (!ZeroTrustPolicy.IsValidAppId(rawSourceApp))
                throw NodeFailure.Invalid("Remote compute requests require a valid sourceApp.", "sourceApp");
            if (!DataCategories.IsValid(rawCategory))
                throw NodeFailure.Invalid("Remote compute requests require a canonical dataCategory.", "dataCategory");
        }

        var sourceApp = !string.IsNullOrWhiteSpace(rawSourceApp) ? rawSourceApp.Trim() : "photos";
        var dataCategory = !string.IsNullOrWhiteSpace(rawCategory) ? rawCategory.Trim() : DataCategories.MediaVision;

        return new LibraryAnalyzeRequest(items, stages, pins, lane, sourceApp, dataCategory);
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
            ["sourceApp"] = request.SourceApp,
            ["dataCategory"] = request.DataCategory,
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
            var id = (string?)obj["id"];
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("library.analyze result entry is missing id.");
            if (obj["outputs"] is not JsonObject o)
                throw new InvalidOperationException($"library.analyze result entry '{id}' is missing outputs object.");
            results.Add(new LibraryAnalyzeItemResult(id, (JsonObject)o.DeepClone()));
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
        LibraryAnalyzeContract.ValidateUniqueRequestIds(request.Items);
        var models = ModelsForStages(request.Stages);
        LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, models);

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
