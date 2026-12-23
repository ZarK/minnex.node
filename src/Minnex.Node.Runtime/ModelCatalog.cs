using System.Text.Json;

namespace Minnex.Node.Runtime;

/// <summary>What a local model does in the runtime.</summary>
public enum ModelKind
{
    /// <summary>A SigLIP 2 model: an image encoder and a text encoder that share one embedding space.</summary>
    ImageTextEncoder,

    /// <summary>The image classifier of the sensitivity check: it detects sensitive images.</summary>
    SensitivityDetector,
    FaceDetector,
    FaceEmbedder,
    FaceLandmarker,

    /// <summary>An object detector of which pictures show a cat or a dog, and where (YOLOX).</summary>
    AnimalDetector,

    /// <summary>An image encoder that gives one L2-normalized embedding for the crop of an animal (DINOv2).</summary>
    AnimalEmbedder,

    /// <summary>A text detector: a probability map of text over the picture.</summary>
    TextDetector,

    /// <summary>A text recognizer: the characters of one cut-out text line.</summary>
    TextRecognizer,

    /// <summary>A classifier of whether a cut-out text line is upside down.</summary>
    TextLineOrientation,

    /// <summary>A text encoder: one L2-normalized embedding for each text (multilingual-e5-small).</summary>
    TextEncoder,

    /// <summary>CalorieK: energy, mass and macronutrients of a food photo.</summary>
    FoodEstimator,

    /// <summary>Whisper: an encoder and a decoder that turn speech into text.</summary>
    SpeechRecognizer,

    /// <summary>Kokoro: text into speech.</summary>
    SpeechSynthesizer,

    /// <summary>Silero VAD: where in sound somebody speaks.</summary>
    VoiceActivity,

    /// <summary>A copy-detection descriptor: one L2-normalized vector made to find the same picture after a crop, a turn, a recompression or a colour change (CopyNCE).</summary>
    CopyDescriptor,

    /// <summary>A lightweight multi-scale face-age head over frozen SigLIP 2 and AuraFace embeddings.</summary>
    FaceAgeHead,

    /// <summary>A standalone 224 px vision model that estimates continuous face age and uncertainty.</summary>
    FaceAgeVision,
}

/// <summary>The part a file plays in its model: the <c>role</c> of the file in the pack manifest.</summary>
public enum ModelFileRole
{
    VisionModel,
    TextModel,

    /// <summary>Weights that a model file keeps outside the ONNX graph, next to it.</summary>
    ExternalData,
    Tokenizer,
    Preprocessor,
    Config,
    Model,
    Licence,
    Encoder,
    Decoder,

    /// <summary>A file that the engine finds by its path in the pack.</summary>
    Data,
}

/// <param name="RelativePath">The file in the pack's folder, with forward slashes.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of the file's bytes. The file is used only when it matches.</param>
/// <param name="CpuNodes">
/// Nodes of the graph that run on the CPU when the rest of the model runs on the graphics adapter,
/// because the graphics provider cannot run them.
/// </param>
public sealed record ModelFileDefinition(string RelativePath, ModelFileRole Role, long ByteSize, string Sha256, IReadOnlyList<string>? CpuNodes = null);

/// <summary>
/// A model the runtime can run: a pack of the catalog (<see cref="Pack"/>) and what the runtime knows of it that the
/// pack format does not carry, such as its kind and input size.
/// </summary>
/// <param name="Id">The pack id. Readings record it, so it never changes for other bytes.</param>
/// <param name="Folder">The pack version's folder in the pack store, relative to its root.</param>
/// <param name="Licence">SPDX licence expression.</param>
/// <param name="Source">The publisher and where the files come from.</param>
/// <param name="Revision">The pinned upstream revision.</param>
/// <param name="InputSize">The square input side in pixels, for image models.</param>
/// <param name="EmbeddingDimension">The length of the model's embedding, for encoders.</param>
/// <param name="LogitScale">For SigLIP 2: the scale that turns a cosine into a match logit.</param>
/// <param name="LogitBias">For SigLIP 2: the bias of the match logit.</param>
public sealed record ModelDefinition(
    string Id,
    string DisplayName,
    ModelKind Kind,
    string Folder,
    string Licence,
    string Source,
    string Revision,
    IReadOnlyList<ModelFileDefinition> Files,
    int? InputSize = null,
    int? EmbeddingDimension = null,
    double? LogitScale = null,
    double? LogitBias = null)
{
    /// <summary>The pack manifest the model comes from, or null for a model made in code (tests).</summary>
    public PackManifest? Pack { get; init; }

    public string? Version => Pack?.Version;

    public long TotalBytes => Files.Sum(file => file.ByteSize);

    public ModelFileDefinition File(ModelFileRole role) =>
        Files.FirstOrDefault(file => file.Role == role)
            ?? throw new InvalidOperationException($"Model '{Id}' has no {role} file.");

    /// <summary>The model of a pack manifest, with what the runtime knows of the model kind and inputs.</summary>
    public static ModelDefinition FromPack(PackManifest pack, ModelKind kind, int? inputSize = null, int? embeddingDimension = null, double? logitScale = null, double? logitBias = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? cpuNodes = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var files = pack.Files
            .Select(file => new ModelFileDefinition(file.Path, ReadRole(pack.Id, file), file.Bytes, file.Sha256, cpuNodes?.GetValueOrDefault(file.Path)))
            .ToArray();
        return new ModelDefinition(
            pack.Id,
            pack.Title,
            kind,
            pack.Folder,
            pack.License.Spdx,
            $"{pack.Source.Publisher}, {pack.Source.Homepage}",
            pack.Source.Revision,
            files,
            inputSize,
            embeddingDimension,
            logitScale,
            logitBias)
        {
            Pack = pack,
        };
    }

    private static ModelFileRole ReadRole(string packId, PackFile file) => file.Role switch
    {
        "vision-model" => ModelFileRole.VisionModel,
        "text-model" => ModelFileRole.TextModel,
        "external-data" => ModelFileRole.ExternalData,
        "tokenizer" => ModelFileRole.Tokenizer,
        "preprocessor" => ModelFileRole.Preprocessor,
        "config" => ModelFileRole.Config,
        "model" => ModelFileRole.Model,
        "license" => ModelFileRole.Licence,
        "encoder" => ModelFileRole.Encoder,
        "decoder" => ModelFileRole.Decoder,
        "data" => ModelFileRole.Data,
        _ => throw new InvalidDataException($"Pack '{packId}': {file.Path} has no role the runtime knows ('{file.Role}')."),
    };
}

/// <summary>
/// The local models the runtime knows. Each is a minnex.pack/1 manifest embedded in this assembly (Packs/*.json),
/// with every file pinned by size and SHA-256 and every URL pinned to an upstream revision. A file whose bytes differ
/// is never loaded. The runtime never downloads a model; the pack store installs it (W1.15), and a missing file is
/// the state "not installed".
/// </summary>
public static class ModelCatalog
{
    public const string SiglipBaseId = "siglip2-base-patch16-224";
    public const string SensitivityDetectorId = "vit-base-sensitivity-detector";
    public const string YunetFaceDetectorId = "yunet-2023mar";
    public const string AuraFaceId = "auraface-glintr100";
    public const string SfaceId = "sface-2021dec";
    public const string FaceLandmarkerId = "mediapipe-face-landmarker";
    public const string YoloxAnimalDetectorId = "yolox-s-2022nov";
    public const string Dinov2SmallId = "dinov2-small";
    public const string TextDetectorId = "pp-ocrv6-small-det";
    public const string TextRecognizerId = "pp-ocrv6-medium-rec";
    public const string TextLineOrientationId = "pp-lcnet-x1-0-textline-ori";
    public const string E5SmallId = "multilingual-e5-small";
    public const string CalorieKId = "caloriek";
    public const string WhisperTurboId = "whisper-large-v3-turbo";
    public const string WhisperSmallId = "whisper-small";
    public const string SileroId = "silero-vad";
    public const string KokoroId = "kokoro-82m";
    public const string CopyNceId = "copynce-vits-224";
    public const string FaceAgeHeadId = "minnex-face-age-head-v2";
    public const string FaceAgeVisionId = "minnex-face-age-vision-v2";

    /// <summary>The label lists of open-vocabulary image tags: a data pack, not a model.</summary>
    public const string ImageTagLabelsId = "image-tag-labels";

    /// <summary>The image model that reads every item: SigLIP 2 base.</summary>
    public const string DefaultImageModelId = SiglipBaseId;

    /// <summary>
    /// The token embedding of the SigLIP 2 text models: a Gather over a table of 256,000 rows, which
    /// the WebGPU plugin cannot run (it stops the process). The CPU looks the tokens up; the
    /// transformer runs on the graphics adapter.
    /// </summary>
    private static readonly IReadOnlyList<string> TokenEmbedding = ["/text_model/embeddings/token_embedding/Gather"];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> SiglipCpuNodes =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["onnx/text_model.onnx"] = TokenEmbedding };

    /// <summary>
    /// The token lookup of multilingual-e5-small, a Gather over 250,037 rows: on WebGPU it stops the process as the
    /// SigLIP 2 lookup does (spike W1.7 d), so it stays on the CPU.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> E5CpuNodes =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["onnx/model.onnx"] = ["/embeddings/word_embeddings/Gather"] };

    /// <summary>
    /// The batch normalization in the CopyNCE linear head: on WebGPU it disagrees with the CPU output, so it stays on
    /// the CPU while the ViT backbone runs on the graphics adapter.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> CopyNceCpuNodes =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["copynce-vits-224.onnx"] = ["/model/linear_head/bn/BatchNormalization"] };

    /// <summary>Every model of the catalog, in the order of the embedded manifests that it reads.</summary>
    public static IReadOnlyList<ModelDefinition> Models { get; } =
    [
        // The SigLIP 2 logit scale and bias come from the models' logit_scale and logit_bias weights; they turn a
        // cosine into a match probability, and the ONNX exports leave them out of the graphs.
        ModelDefinition.FromPack(Embedded(SiglipBaseId), ModelKind.ImageTextEncoder, inputSize: 224, embeddingDimension: 768,
            logitScale: 112.66890226978423, logitBias: -16.771724700927734, cpuNodes: SiglipCpuNodes),
        ModelDefinition.FromPack(Embedded(SensitivityDetectorId), ModelKind.SensitivityDetector, inputSize: 384),
        ModelDefinition.FromPack(Embedded(YunetFaceDetectorId), ModelKind.FaceDetector),
        ModelDefinition.FromPack(Embedded(AuraFaceId), ModelKind.FaceEmbedder, inputSize: 112, embeddingDimension: 512),
        ModelDefinition.FromPack(Embedded(SfaceId), ModelKind.FaceEmbedder, inputSize: 112, embeddingDimension: 128),
        ModelDefinition.FromPack(Embedded(FaceLandmarkerId), ModelKind.FaceLandmarker),
        ModelDefinition.FromPack(Embedded(YoloxAnimalDetectorId), ModelKind.AnimalDetector, inputSize: 640),
        ModelDefinition.FromPack(Embedded(Dinov2SmallId), ModelKind.AnimalEmbedder, inputSize: 224, embeddingDimension: 384),
        ModelDefinition.FromPack(Embedded(TextDetectorId), ModelKind.TextDetector),
        ModelDefinition.FromPack(Embedded(TextRecognizerId), ModelKind.TextRecognizer),
        ModelDefinition.FromPack(Embedded(TextLineOrientationId), ModelKind.TextLineOrientation),
        ModelDefinition.FromPack(Embedded(E5SmallId), ModelKind.TextEncoder, embeddingDimension: 384, cpuNodes: E5CpuNodes),
        ModelDefinition.FromPack(Embedded(CalorieKId), ModelKind.FoodEstimator, inputSize: 224),
        ModelDefinition.FromPack(Embedded(WhisperTurboId), ModelKind.SpeechRecognizer),
        ModelDefinition.FromPack(Embedded(WhisperSmallId), ModelKind.SpeechRecognizer),
        ModelDefinition.FromPack(Embedded(SileroId), ModelKind.VoiceActivity),
        ModelDefinition.FromPack(Embedded(KokoroId), ModelKind.SpeechSynthesizer),
        ModelDefinition.FromPack(Embedded(CopyNceId), ModelKind.CopyDescriptor, inputSize: 224, embeddingDimension: 512, cpuNodes: CopyNceCpuNodes),
        ModelDefinition.FromPack(Embedded(FaceAgeHeadId), ModelKind.FaceAgeHead),
        ModelDefinition.FromPack(Embedded(FaceAgeVisionId), ModelKind.FaceAgeVision, inputSize: 224),
    ];

    public static ModelDefinition Find(string modelId) =>
        Models.FirstOrDefault(model => string.Equals(model.Id, modelId, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown model '{modelId}'.", nameof(modelId));

    /// <summary>The SigLIP 2 model.</summary>
    public static IReadOnlyList<ModelDefinition> ImageModels { get; } =
        Models.Where(model => model.Kind == ModelKind.ImageTextEncoder).ToArray();

    /// <summary>The ids of the pack manifests embedded in this assembly.</summary>
    public static IReadOnlyList<string> EmbeddedPackIds { get; } = typeof(ModelCatalog).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
        .Select(name => name[ResourcePrefix.Length..^".json".Length])
        .Order(StringComparer.Ordinal)
        .ToArray();

    private const string ResourcePrefix = "Minnex.Node.Runtime.Packs.";

    /// <summary>The embedded manifest of a pack.</summary>
    public static PackManifest Embedded(string packId)
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(ResourcePrefix + packId + ".json")
            ?? throw new ArgumentException($"No pack manifest '{packId}' is embedded.", nameof(packId));
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var manifest = PackManifest.Read(bytes.ToArray());
        return manifest.Id == packId
            ? manifest
            : throw new InvalidDataException($"The embedded manifest '{packId}' has the id '{manifest.Id}'.");
    }
}

/// <summary>
/// Where the pack store is (packs contract, storage contract): <c>MINNEX_PACKS_DIR</c>; else the folder the user moved
/// the store to, <c>packs</c> in locations.json (not read when <c>MINNEX_HOME</c> is set); else
/// %LOCALAPPDATA%/Minnex/Packs on Windows, ~/Library/Application Support/Minnex/Packs on macOS and
/// $XDG_DATA_HOME/minnex/packs (default ~/.local/share/minnex/packs) on Linux. The store is outside ~/Minnex,
/// so that backup and sync do not carry files that can be downloaded again.
/// </summary>
public static class PackStoreRoot
{
    public const string EnvironmentName = "MINNEX_PACKS_DIR";

    /// <summary>The key in locations.json that names the folder the user moved the store to.</summary>
    public const string LocationsKey = "packs";

    public static string Resolve(Func<string, string?>? getEnvironmentVariable = null, Func<string, string?>? readLocations = null) =>
        Describe(getEnvironmentVariable, readLocations).Path;

    /// <summary>
    /// The store folder and where it comes from: <c>variable</c> (<c>MINNEX_PACKS_DIR</c>), <c>locations</c>
    /// (moved by the user) or <c>default</c>. <paramref name="readLocations"/> reads a file and returns null when it
    /// is missing; the default reads the disk. A locations.json that is not valid is ignored here; the Node pack
    /// store reports it.
    /// </summary>
    public static PackStoreFolder Describe(Func<string, string?>? getEnvironmentVariable = null, Func<string, string?>? readLocations = null)
    {
        var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var configured = get(EnvironmentName);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            configured = configured.Trim();
            if (!Path.IsPathFullyQualified(configured))
            {
                throw new ArgumentException($"{EnvironmentName} must be an absolute path: {configured}");
            }

            return new PackStoreFolder(Path.GetFullPath(configured), "variable");
        }

        if (string.IsNullOrWhiteSpace(get("MINNEX_HOME")))
        {
            var chosen = ChosenFolder(LocationsFile(get), readLocations ?? ReadFileOrNull);
            if (chosen is not null)
            {
                return new PackStoreFolder(chosen, "locations");
            }
        }

        return new PackStoreFolder(DefaultFolder(get), "default");
    }

    /// <summary>The OS default of the storage contract.</summary>
    public static string DefaultFolder(Func<string, string?>? getEnvironmentVariable = null)
    {
        var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        if (OperatingSystem.IsWindows())
        {
            var winHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            return Path.Combine(LocalAppData(get, winHome), "Minnex", "Packs");
        }

        var home = UserHome(get);
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "Minnex", "Packs");
        }

        var data = get("XDG_DATA_HOME");
        return Path.Combine(string.IsNullOrWhiteSpace(data) || !Path.IsPathRooted(data) ? Path.Combine(home, ".local", "share") : data, "minnex", "packs");
    }

    /// <summary>
    /// locations.json of the storage contract: %LOCALAPPDATA%\Minnex\locations.json, ~/Library/Application
    /// Support/Minnex/locations.json, or $XDG_CONFIG_HOME/minnex/locations.json (default ~/.config).
    /// </summary>
    public static string LocationsFile(Func<string, string?>? getEnvironmentVariable = null)
    {
        var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        if (OperatingSystem.IsWindows())
        {
            var winHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            return Path.Combine(LocalAppData(get, winHome), "Minnex", "locations.json");
        }

        var home = UserHome(get);
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "Minnex", "locations.json");
        }

        var config = get("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrWhiteSpace(config) || !Path.IsPathRooted(config) ? Path.Combine(home, ".config") : config, "minnex", "locations.json");
    }

    private static string UserHome(Func<string, string?> get)
    {
        var configured = get("HOME");
        return string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify)
            : configured;
    }

    private static string LocalAppData(Func<string, string?> get, string home)
    {
        var local = get("LOCALAPPDATA");
        return string.IsNullOrWhiteSpace(local) || !Path.IsPathFullyQualified(local) ? Path.Combine(home, "AppData", "Local") : local;
    }

    private static string? ChosenFolder(string file, Func<string, string?> read)
    {
        string? text;
        try
        {
            text = read(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (text is null)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(LocationsKey, out var packs)
                && packs.ValueKind == JsonValueKind.String
                && Path.IsPathFullyQualified(packs.GetString()!)
                ? Path.GetFullPath(packs.GetString()!)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadFileOrNull(string file) => File.Exists(file) ? File.ReadAllText(file) : null;
}

/// <param name="Source"><c>variable</c>, <c>locations</c> or <c>default</c>.</param>
public sealed record PackStoreFolder(string Path, string Source);
