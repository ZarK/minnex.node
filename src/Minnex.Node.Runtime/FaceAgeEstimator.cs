using System.Buffers;
using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Minnex.Node.Runtime;

/// <summary>
/// Projects a continuous age estimate and standard deviation onto the 13 ordinal bands of
/// <see cref="FaceAttributeLabels.AgeBands"/> over <c>[0, 100]</c> years and rolls the band
/// probabilities up onto the 7 canonical <see cref="FaceAttributeLabels.CoarseAgeLabels"/>.
/// </summary>
public static class GaussianBandProjector
{
    public const float MinAgeYears = 0f;
    public const float MaxAgeYears = 100f;
    public const float MinAgeSdYears = 0.06f;
    public const int BandLogitCount = 9;

    private static readonly double InvSqrt2 = 1.0 / Math.Sqrt(2.0);

    /// <summary>
    /// Integrates <c>N(ageEst, ageSd^2)</c> truncated to <c>[0, 100]</c> across all 13 ordinal age bands,
    /// normalizes the band distribution to sum to 1, and rolls probabilities up onto the 7 canonical coarse
    /// age labels using the same rollup mapping as <see cref="FaceAttributeReader"/>.
    /// </summary>
    public static FaceAgeReading Project(float ageEst, float ageSd, float[]? bandLogits = null)
    {
        if (!float.IsFinite(ageEst))
        {
            throw new ArgumentOutOfRangeException(nameof(ageEst), "The age estimate must be finite.");
        }

        if (!float.IsFinite(ageSd) || ageSd < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(ageSd), "The age standard deviation must be finite and non-negative.");
        }

        float[]? logitsCopy = null;
        if (bandLogits is not null)
        {
            if (bandLogits.Length != BandLogitCount)
            {
                throw new ArgumentException($"Expected {BandLogitCount} band logits; got {bandLogits.Length}.", nameof(bandLogits));
            }

            logitsCopy = new float[BandLogitCount];
            for (var i = 0; i < BandLogitCount; i++)
            {
                if (!float.IsFinite(bandLogits[i]))
                {
                    throw new ArgumentException($"Band logit {i} must be finite.", nameof(bandLogits));
                }

                logitsCopy[i] = bandLogits[i];
            }
        }

        var clampedEst = Math.Clamp(ageEst, MinAgeYears, MaxAgeYears);
        var clampedSd = Math.Max(MinAgeSdYears, ageSd);
        var bands = FaceAttributeLabels.AgeBands;
        var bandCount = bands.Count;
        Span<double> weights = stackalloc double[bandCount];
        var sum = 0.0;

        for (var i = 0; i < bandCount; i++)
        {
            var lo = i == 0 ? (double)MinAgeYears : bands[i].MinYears;
            var hi = i == bandCount - 1 ? (double)MaxAgeYears : bands[i].MaxYears;
            var mass = NormalIntervalProbability(lo, hi, clampedEst, clampedSd);
            weights[i] = mass;
            sum += mass;
        }

        if (!(sum > 0.0) || !double.IsFinite(sum))
        {
            weights.Clear();
            weights[BandIndexForAge(clampedEst)] = 1.0;
            sum = 1.0;
        }

        var probs = new float[bandCount];
        Span<double> coarseProbs = stackalloc double[FaceAttributeLabels.CoarseAgeLabels.Count];
        coarseProbs.Clear();
        var bandCoarseIndices = FaceAttributeReader.BandCoarseIndices;

        for (var i = 0; i < bandCount; i++)
        {
            var normalized = weights[i] / sum;
            probs[i] = (float)normalized;
            coarseProbs[bandCoarseIndices[i]] += normalized;
        }

        var bestCoarse = 0;
        for (var c = 1; c < coarseProbs.Length; c++)
        {
            if (coarseProbs[c] > coarseProbs[bestCoarse])
            {
                bestCoarse = c;
            }
        }

        var coarseProbability = (float)Math.Clamp(coarseProbs[bestCoarse], 0.0, 1.0);
        return new FaceAgeReading(
            FaceAttributeLabels.CoarseAgeLabels[bestCoarse],
            coarseProbability,
            clampedEst,
            clampedSd,
            probs,
            logitsCopy);
    }

    /// <summary>
    /// Computes <c>Phi((hi - mean) / sd) - Phi((lo - mean) / sd)</c> using tail-symmetric complementary
    /// error evaluation so far-tail intervals stay accurate and non-negative.
    /// </summary>
    internal static double NormalIntervalProbability(double lo, double hi, double mean, double sd)
    {
        if (hi <= lo)
        {
            return 0.0;
        }

        var zLo = (lo - mean) / sd;
        var zHi = (hi - mean) / sd;
        if (zLo >= 0.0)
        {
            return Math.Max(0.0, 0.5 * (Erfc(zLo * InvSqrt2) - Erfc(zHi * InvSqrt2)));
        }

        if (zHi <= 0.0)
        {
            return Math.Max(0.0, 0.5 * (Erfc(-zHi * InvSqrt2) - Erfc(-zLo * InvSqrt2)));
        }

        return Math.Max(0.0, 1.0 - (0.5 * Erfc(-zLo * InvSqrt2)) - (0.5 * Erfc(zHi * InvSqrt2)));
    }

    /// <summary>
    /// Complementary error function <c>erfc(x)</c> for <c>x &gt;= 0</c> (Abramowitz and Stegun 7.1.26,
    /// maximum absolute error 1.5e-7).
    /// </summary>
    internal static double Erfc(double x)
    {
        if (x <= 0.0)
        {
            return 1.0;
        }

        if (x >= 27.0)
        {
            return 0.0;
        }

        const double p = 0.3275911;
        const double a1 = 0.254829592;
        const double a2 = -0.284496736;
        const double a3 = 1.421413741;
        const double a4 = -1.453152027;
        const double a5 = 1.061405429;

        var t = 1.0 / (1.0 + (p * x));
        var poly = (((((a5 * t) + a4) * t) + a3) * t + a2) * t + a1;
        return Math.Clamp(poly * t * Math.Exp(-(x * x)), 0.0, 1.0);
    }

    private static int BandIndexForAge(float ageYears)
    {
        var bands = FaceAttributeLabels.AgeBands;
        for (var i = 0; i < bands.Count - 1; i++)
        {
            if (ageYears < bands[i].MaxYears)
            {
                return i;
            }
        }

        return bands.Count - 1;
    }
}

/// <summary>
/// Frozen multi-scale embeddings for one face: SigLIP 2 tight (1.25x) and context (2.20x) crop
/// embeddings (768 values each), plus an optional AuraFace embedding (512 values).
/// </summary>
public sealed record FaceAgeHeadInput(
    float[] TightSiglipEmbedding,
    float[] ContextSiglipEmbedding,
    float[]? AuraFaceEmbedding = null);

/// <summary>
/// Multi-scale embedding head for continuous face age and uncertainty (<c>age-head-v2.onnx</c>).
/// Packs L2-normalized <c>[siglip2_1.25x (768), siglip2_2.20x (768), auraface (512)]</c> into a
/// 2048-value feature vector (zero-filling the AuraFace slice when unavailable) and runs on the CPU lane.
/// </summary>
public sealed class FaceAgeHeadEstimator
{
    public const string InputName = "features";
    public const string AgeYearsOutputName = "age_years";
    public const string AgeSigmaOutputName = "age_sigma";
    public const string AgeBandLogitsOutputName = "age_band_logits";
    public const int SiglipDimensions = 768;
    public const int AuraFaceDimensions = 512;
    public const int FeatureDimensions = (SiglipDimensions * 2) + AuraFaceDimensions;
    public const int BandLogitCount = GaussianBandProjector.BandLogitCount;
    public const int DefaultBatchSize = 64;
    public const int MaxBatchSize = 1024;
    public const double TightCropScale = 1.25;
    public const double ContextCropScale = 2.20;

    private static readonly string[] OutputNames = [AgeYearsOutputName, AgeSigmaOutputName, AgeBandLogitsOutputName];

    private readonly ModelRuntime runtime;
    private readonly string modelPath;

    public FaceAgeHeadEstimator(ModelRuntime runtime, VerifiedModel model, int batchSize = DefaultBatchSize)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxBatchSize);
        if (model.Definition.Kind != ModelKind.FaceAgeHead)
        {
            throw new ArgumentException($"Expected a {ModelKind.FaceAgeHead} model; got {model.Definition.Kind} ({model.Id}).", nameof(model));
        }

        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
        ModelId = model.Id;
        BatchSize = batchSize;
    }

    public string ModelId { get; }

    public int BatchSize { get; }

    /// <summary>
    /// Verifies the pinned face-age head model and opens an estimator on it. Throws
    /// <see cref="ModelUnavailableException"/> when the model is not installed or does not match its pin.
    /// </summary>
    public static FaceAgeHeadEstimator Open(ModelRuntime runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new FaceAgeHeadEstimator(runtime, runtime.Registry.Verify(ModelCatalog.FaceAgeHeadId, cancellationToken));
    }

    /// <summary>Starts creating the CPU session so the first batch does not wait for it.</summary>
    public void PrepareSession() => runtime.PrepareSession(modelPath, onCpu: true);

    /// <summary>Builds one 2048-value normalized feature vector from <paramref name="input"/>.</summary>
    public static float[] BuildFeatures(FaceAgeHeadInput input)
    {
        var features = new float[FeatureDimensions];
        FillFeatures(input, features);
        return features;
    }

    /// <summary>
    /// Writes L2-normalized tight SigLIP 2, context SigLIP 2, and optional AuraFace embeddings into
    /// <paramref name="destination"/> (2048 values). Zero-fills the AuraFace slice when absent.
    /// </summary>
    public static void FillFeatures(FaceAgeHeadInput input, Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (destination.Length < FeatureDimensions)
        {
            throw new ArgumentException($"The destination holds {destination.Length} floats; face-age features need {FeatureDimensions}.", nameof(destination));
        }

        CopyNormalized(input.TightSiglipEmbedding, SiglipDimensions, destination[..SiglipDimensions], nameof(input.TightSiglipEmbedding));
        CopyNormalized(input.ContextSiglipEmbedding, SiglipDimensions, destination.Slice(SiglipDimensions, SiglipDimensions), nameof(input.ContextSiglipEmbedding));

        var auraDestination = destination.Slice(SiglipDimensions * 2, AuraFaceDimensions);
        if (input.AuraFaceEmbedding is null)
        {
            auraDestination.Clear();
        }
        else
        {
            CopyNormalized(input.AuraFaceEmbedding, AuraFaceDimensions, auraDestination, nameof(input.AuraFaceEmbedding));
        }
    }

    /// <summary>Estimates face age and uncertainty for each embedding tuple in <paramref name="inputs"/>, in order.</summary>
    public async Task<FaceAgeReading[]> EstimateAsync(IReadOnlyList<FaceAgeHeadInput> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            return Array.Empty<FaceAgeReading>();
        }

        for (var i = 0; i < inputs.Count; i++)
        {
            ValidateInput(inputs[i]);
        }

        var results = new FaceAgeReading[inputs.Count];
        for (var start = 0; start < inputs.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, inputs.Count - start);
            var batchResults = await RunBatchAsync(
                count,
                buffer =>
                {
                    for (var row = 0; row < count; row++)
                    {
                        FillFeatures(inputs[start + row], buffer.Slice(row * FeatureDimensions, FeatureDimensions));
                    }
                },
                priority,
                cancellationToken).ConfigureAwait(false);
            Array.Copy(batchResults, 0, results, start, count);
        }

        return results;
    }

    /// <summary>Estimates face age and uncertainty for pre-packed 2048-value feature rows, in order.</summary>
    public async Task<FaceAgeReading[]> EstimateFeaturesAsync(IReadOnlyList<float[]> featureRows, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(featureRows);
        if (featureRows.Count == 0)
        {
            return Array.Empty<FaceAgeReading>();
        }

        for (var i = 0; i < featureRows.Count; i++)
        {
            var row = featureRows[i];
            if (row is null || row.Length != FeatureDimensions)
            {
                throw new ArgumentException($"Feature row {i} must have {FeatureDimensions} values.", nameof(featureRows));
            }

            for (var j = 0; j < row.Length; j++)
            {
                if (!float.IsFinite(row[j]))
                {
                    throw new ArgumentException($"Feature row {i} contains a non-finite value at index {j}.", nameof(featureRows));
                }
            }
        }

        var results = new FaceAgeReading[featureRows.Count];
        for (var start = 0; start < featureRows.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, featureRows.Count - start);
            var batchResults = await RunBatchAsync(
                count,
                buffer =>
                {
                    for (var row = 0; row < count; row++)
                    {
                        featureRows[start + row].CopyTo(buffer.Slice(row * FeatureDimensions, FeatureDimensions));
                    }
                },
                priority,
                cancellationToken).ConfigureAwait(false);
            Array.Copy(batchResults, 0, results, start, count);
        }

        return results;
    }

    private async Task<FaceAgeReading[]> RunBatchAsync(int count, Action<Span<float>> fillRows, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        var length = checked(count * FeatureDimensions);
        var buffer = ArrayPool<float>.Shared.Rent(length);
        try
        {
            fillRows(buffer.AsSpan(0, length));
            var shape = new long[] { count, FeatureDimensions };
            return await runtime.RunAsync(
                modelPath,
                priority,
                (session, options) => FaceAgeOutputDecoder.RunAndDecode(session, options, modelPath, InputName, OutputNames, buffer.AsMemory(0, length), shape, count),
                cancellationToken,
                onCpu: true).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static void ValidateInput(FaceAgeHeadInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateEmbedding(input.TightSiglipEmbedding, SiglipDimensions, nameof(input.TightSiglipEmbedding));
        ValidateEmbedding(input.ContextSiglipEmbedding, SiglipDimensions, nameof(input.ContextSiglipEmbedding));
        if (input.AuraFaceEmbedding is not null)
        {
            ValidateEmbedding(input.AuraFaceEmbedding, AuraFaceDimensions, nameof(input.AuraFaceEmbedding));
        }
    }

    private static void ValidateEmbedding(float[]? source, int expectedLength, string parameterName)
    {
        if (source is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        if (source.Length != expectedLength)
        {
            throw new ArgumentException($"{parameterName} must have {expectedLength} values; got {source.Length}.", parameterName);
        }

        for (var i = 0; i < expectedLength; i++)
        {
            if (!float.IsFinite(source[i]))
            {
                throw new ArgumentException($"{parameterName} contains a non-finite value at index {i}.", parameterName);
            }
        }
    }

    /// <summary>Synchronous wrapper over <see cref="EstimateAsync"/>.</summary>
    public FaceAgeReading[] Estimate(IReadOnlyList<FaceAgeHeadInput> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default) =>
        EstimateAsync(inputs, priority, cancellationToken).GetAwaiter().GetResult();

    private static void CopyNormalized(float[]? source, int expectedLength, Span<float> destination, string parameterName)
    {
        if (source is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        if (source.Length != expectedLength)
        {
            throw new ArgumentException($"{parameterName} must have {expectedLength} values; got {source.Length}.", parameterName);
        }

        var sumSquares = 0.0;
        for (var i = 0; i < expectedLength; i++)
        {
            var value = source[i];
            if (!float.IsFinite(value))
            {
                throw new ArgumentException($"{parameterName} contains a non-finite value at index {i}.", parameterName);
            }

            sumSquares += (double)value * value;
        }

        var norm = Math.Sqrt(sumSquares);
        if (!(norm > 0.0) || !double.IsFinite(norm))
        {
            destination.Clear();
            return;
        }

        if (Math.Abs(norm - 1.0) <= 1e-6)
        {
            source.AsSpan().CopyTo(destination);
            return;
        }

        var invNorm = 1.0 / norm;
        for (var i = 0; i < expectedLength; i++)
        {
            destination[i] = (float)(source[i] * invNorm);
        }
    }
}

/// <summary>
/// Standalone vision estimator for continuous face age and uncertainty (<c>age-vision-v2-fp16.onnx</c>).
/// Crops each face at 1.8x with landmark roll deskewing and edge replication, resizes bilinearly to
/// 224 x 224 planar RGB in <c>[0.0, 1.0]</c>, and runs on the graphics/Core ML lane with CPU fallback.
/// </summary>
public sealed class FaceAgeVisionEstimator
{
    public const string InputName = "image";
    public const string AgeYearsOutputName = "age_years";
    public const string AgeSigmaOutputName = "age_sigma";
    public const string AgeBandLogitsOutputName = "age_band_logits";
    public const int InputSize = 224;
    public const int TensorLength = 3 * InputSize * InputSize;
    public const int BandLogitCount = GaussianBandProjector.BandLogitCount;
    public const int DefaultBatchSize = 16;
    public const int MaxBatchSize = 256;
    public const double DefaultCropScale = 1.8;

    private static readonly string[] OutputNames = [AgeYearsOutputName, AgeSigmaOutputName, AgeBandLogitsOutputName];
    private static readonly float[] PixelLookup = Enumerable.Range(0, 256).Select(value => value / 255f).ToArray();

    private readonly ModelRuntime runtime;
    private readonly string modelPath;
    private readonly string gpuBatcherKey;

    public FaceAgeVisionEstimator(ModelRuntime runtime, VerifiedModel model, int batchSize = DefaultBatchSize)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxBatchSize);
        if (model.Definition.Kind != ModelKind.FaceAgeVision)
        {
            throw new ArgumentException($"Expected a {ModelKind.FaceAgeVision} model; got {model.Definition.Kind} ({model.Id}).", nameof(model));
        }

        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
        gpuBatcherKey = $"{Path.GetFullPath(modelPath)}|{InputName}|face-age-vision|{batchSize}";
        ModelId = model.Id;
        BatchSize = batchSize;
    }

    public string ModelId { get; }

    public int BatchSize { get; }

    /// <summary>
    /// Verifies the pinned face-age vision model and opens an estimator on it. Throws
    /// <see cref="ModelUnavailableException"/> when the model is not installed or does not match its pin.
    /// </summary>
    public static FaceAgeVisionEstimator Open(ModelRuntime runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new FaceAgeVisionEstimator(runtime, runtime.Registry.Verify(ModelCatalog.FaceAgeVisionId, cancellationToken));
    }

    /// <summary>Starts creating the model session so the first batch does not wait for it.</summary>
    public void PrepareSession(bool onCpu = false) => runtime.PrepareSession(modelPath, onCpu);

    /// <summary>Extracts a deskewed, edge-replicated 1.8x head-and-shoulders crop around <paramref name="box"/>.</summary>
    public static FacePicture CropFace(FacePicture picture, FaceBox box, float[]? landmarks = null) =>
        FaceAttributeReader.Crop(picture, box, landmarks, DefaultCropScale);

    /// <summary>Extracts a deskewed, edge-replicated 1.8x head-and-shoulders crop for <paramref name="target"/>.</summary>
    public static FacePicture CropFace(FacePicture picture, FaceAttributeTarget target) =>
        FaceAttributeReader.Crop(picture, target, DefaultCropScale);

    /// <summary>Prepares one <see cref="FacePicture"/> crop as planar RGB floats in <c>[0.0, 1.0]</c>.</summary>
    public static float[] Prepare(FacePicture crop)
    {
        ArgumentNullException.ThrowIfNull(crop);
        return Prepare(new RgbPixels(crop.Width, crop.Height, crop.Rgb));
    }

    /// <summary>Prepares decoded 8-bit RGB pixels as planar RGB floats in <c>[0.0, 1.0]</c>.</summary>
    public static float[] Prepare(RgbPixels pixels)
    {
        var input = new float[TensorLength];
        FillInput(pixels, input);
        return input;
    }

    /// <summary>
    /// Bilinearly resizes <paramref name="pixels"/> to 224 x 224 and writes planar RGB values in
    /// <c>[0.0, 1.0]</c> into <paramref name="destination"/>.
    /// </summary>
    public static void FillInput(RgbPixels pixels, Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Width, 1, nameof(pixels));
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Height, 1, nameof(pixels));
        ArgumentNullException.ThrowIfNull(pixels.Data);
        var expectedBytes = checked(pixels.Width * pixels.Height * 3);
        if (pixels.Data.Length < expectedBytes)
        {
            throw new ArgumentException($"The picture holds {pixels.Data.Length} bytes; {pixels.Width} x {pixels.Height} RGB needs {expectedBytes}.", nameof(pixels));
        }

        if (destination.Length < TensorLength)
        {
            throw new ArgumentException($"The destination holds {destination.Length} floats; the input needs {TensorLength}.", nameof(destination));
        }

        var resized = ModelImageInput.Resize(pixels, InputSize, InputSize);
        const int plane = InputSize * InputSize;
        var data = resized.Data;
        for (var index = 0; index < plane; index++)
        {
            var offset = index * 3;
            destination[index] = PixelLookup[data[offset]];
            destination[plane + index] = PixelLookup[data[offset + 1]];
            destination[(2 * plane) + index] = PixelLookup[data[offset + 2]];
        }
    }

    /// <summary>Crops each target face at 1.8x and estimates continuous age and uncertainty, in order.</summary>
    public async Task<FaceAgeReading[]> EstimateAsync(
        FacePicture picture,
        IReadOnlyList<FaceAttributeTarget> faces,
        ModelWorkPriority priority,
        CancellationToken cancellationToken = default,
        bool onCpu = false)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(faces);
        if (faces.Count == 0)
        {
            return Array.Empty<FaceAgeReading>();
        }

        var maxAllowedSide = FaceAttributeReader.MaxAllowedCropSide(picture);
        for (var i = 0; i < faces.Count; i++)
        {
            var target = faces[i] ?? throw new ArgumentNullException(nameof(faces), $"Face target {i} must not be null.");
            var rectangle = FaceAttributeReader.CropOf(target.Box, picture.Width, picture.Height, DefaultCropScale);
            if (rectangle.Width > maxAllowedSide || rectangle.Height > maxAllowedSide)
            {
                throw new ArgumentOutOfRangeException(nameof(faces), $"Face target {i} crop side exceeds {maxAllowedSide} pixels for a {picture.Width}x{picture.Height} picture.");
            }
        }

        var results = new FaceAgeReading[faces.Count];
        for (var start = 0; start < faces.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, faces.Count - start);
            FaceAgeReading[] batchResults;
            if (UseGpuRowBatcher(priority, onCpu))
            {
                var rows = new float[count][];
                for (var row = 0; row < count; row++)
                {
                    rows[row] = Prepare(CropFace(picture, faces[start + row]));
                }

                batchResults = await RunJoinedGpuRowsAsync(rows, priority, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                batchResults = await RunBatchAsync(
                    count,
                    buffer =>
                    {
                        for (var row = 0; row < count; row++)
                        {
                            var crop = CropFace(picture, faces[start + row]);
                            FillInput(new RgbPixels(crop.Width, crop.Height, crop.Rgb), buffer.Slice(row * TensorLength, TensorLength));
                        }
                    },
                    priority,
                    cancellationToken,
                    onCpu).ConfigureAwait(false);
            }

            Array.Copy(batchResults, 0, results, start, count);
        }

        return results;
    }

    /// <summary>Estimates face age and uncertainty for pre-cropped face pictures, in order.</summary>
    public async Task<FaceAgeReading[]> EstimateCropsAsync(
        IReadOnlyList<FacePicture> crops,
        ModelWorkPriority priority,
        CancellationToken cancellationToken = default,
        bool onCpu = false)
    {
        ArgumentNullException.ThrowIfNull(crops);
        if (crops.Count == 0)
        {
            return Array.Empty<FaceAgeReading>();
        }

        for (var i = 0; i < crops.Count; i++)
        {
            var crop = crops[i] ?? throw new ArgumentNullException(nameof(crops), $"Face crop {i} must not be null.");
            if (crop.Width < 1 || crop.Height < 1 || crop.Rgb is null || crop.Rgb.Length < checked(crop.Width * crop.Height * 3))
            {
                throw new ArgumentException($"Face crop {i} does not contain valid RGB pixel data.", nameof(crops));
            }
        }

        var results = new FaceAgeReading[crops.Count];
        for (var start = 0; start < crops.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, crops.Count - start);
            FaceAgeReading[] batchResults;
            if (UseGpuRowBatcher(priority, onCpu))
            {
                var rows = new float[count][];
                for (var row = 0; row < count; row++)
                {
                    rows[row] = Prepare(crops[start + row]);
                }

                batchResults = await RunJoinedGpuRowsAsync(rows, priority, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                batchResults = await RunBatchAsync(
                    count,
                    buffer =>
                    {
                        for (var row = 0; row < count; row++)
                        {
                            var crop = crops[start + row];
                            FillInput(new RgbPixels(crop.Width, crop.Height, crop.Rgb), buffer.Slice(row * TensorLength, TensorLength));
                        }
                    },
                    priority,
                    cancellationToken,
                    onCpu).ConfigureAwait(false);
            }

            Array.Copy(batchResults, 0, results, start, count);
        }

        return results;
    }

    /// <summary>Estimates face age and uncertainty for prepared 224 x 224 planar RGB tensors in <c>[0.0, 1.0]</c>, in order.</summary>
    public async Task<FaceAgeReading[]> EstimateInputsAsync(
        IReadOnlyList<float[]> inputs,
        ModelWorkPriority priority,
        CancellationToken cancellationToken = default,
        bool onCpu = false)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            return Array.Empty<FaceAgeReading>();
        }

        for (var i = 0; i < inputs.Count; i++)
        {
            var row = inputs[i];
            if (row is null || row.Length != TensorLength)
            {
                throw new ArgumentException($"Input tensor {i} must have {TensorLength} values.", nameof(inputs));
            }

            for (var j = 0; j < row.Length; j++)
            {
                if (!float.IsFinite(row[j]))
                {
                    throw new ArgumentException($"Input tensor {i} contains a non-finite value at index {j}.", nameof(inputs));
                }
            }
        }

        if (UseGpuRowBatcher(priority, onCpu))
        {
            return await RunJoinedGpuRowsAsync(inputs, priority, cancellationToken).ConfigureAwait(false);
        }

        var results = new FaceAgeReading[inputs.Count];
        for (var start = 0; start < inputs.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, inputs.Count - start);
            var batchResults = await RunBatchAsync(
                count,
                buffer =>
                {
                    for (var row = 0; row < count; row++)
                    {
                        inputs[start + row].CopyTo(buffer.Slice(row * TensorLength, TensorLength));
                    }
                },
                priority,
                cancellationToken,
                onCpu).ConfigureAwait(false);
            Array.Copy(batchResults, 0, results, start, count);
        }

        return results;
    }

    private bool UseGpuRowBatcher(ModelWorkPriority priority, bool onCpu) =>
        priority.Kind != ModelWorkKind.Preparation && !onCpu && runtime.DeviceFor(modelPath).IsGpu;

    internal Task<FaceAgeReading[]> RunJoinedGpuRowsAsync(
        IReadOnlyList<float[]> rows,
        ModelWorkPriority priority,
        CancellationToken cancellationToken) =>
        runtime.Rows<FaceAgeReading>(
                gpuBatcherKey,
                TensorLength,
                BatchSize,
                (input, count, runPriority, token) => RunJoinedBatchAsync(input, count, runPriority, token, padToPowerOfTwo: runtime.DeviceFor(modelPath).IsGpu))
            .RunAsync(rows, priority, cancellationToken);

    internal async Task<FaceAgeReading[]> RunJoinedBatchAsync(
        float[] input,
        int count,
        ModelWorkPriority runPriority,
        CancellationToken token,
        bool padToPowerOfTwo)
    {
        var tensorRows = padToPowerOfTwo ? Math.Min(BatchSize, (int)BitOperations.RoundUpToPowerOf2((uint)count)) : count;
        var validLength = checked(count * TensorLength);
        if (tensorRows == count)
        {
            var shape = new long[] { count, 3, InputSize, InputSize };
            return await runtime.RunAsync(
                modelPath,
                runPriority,
                (session, options) => FaceAgeOutputDecoder.RunAndDecode(session, options, modelPath, InputName, OutputNames, input.AsMemory(0, validLength), shape, count),
                token,
                onCpu: false).ConfigureAwait(false);
        }

        var paddedLength = checked(tensorRows * TensorLength);
        var buffer = ArrayPool<float>.Shared.Rent(paddedLength);
        try
        {
            input.AsSpan(0, validLength).CopyTo(buffer.AsSpan(0, validLength));
            buffer.AsSpan(validLength, paddedLength - validLength).Clear();
            var shape = new long[] { tensorRows, 3, InputSize, InputSize };
            return await runtime.RunAsync(
                modelPath,
                runPriority,
                (session, options) => FaceAgeOutputDecoder.RunAndDecode(session, options, modelPath, InputName, OutputNames, buffer.AsMemory(0, paddedLength), shape, count),
                token,
                onCpu: false).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private async Task<FaceAgeReading[]> RunBatchAsync(
        int count,
        Action<Span<float>> fillRows,
        ModelWorkPriority priority,
        CancellationToken cancellationToken,
        bool onCpu)
    {
        var device = onCpu ? ModelDevice.Cpu : runtime.DeviceFor(modelPath);
        var tensorRows = device.IsGpu ? Math.Min(BatchSize, (int)BitOperations.RoundUpToPowerOf2((uint)count)) : count;
        var length = checked(tensorRows * TensorLength);
        var buffer = ArrayPool<float>.Shared.Rent(length);
        try
        {
            fillRows(buffer.AsSpan(0, checked(count * TensorLength)));
            if (tensorRows > count)
            {
                buffer.AsSpan(count * TensorLength, length - (count * TensorLength)).Clear();
            }

            var shape = new long[] { tensorRows, 3, InputSize, InputSize };
            return await runtime.RunAsync(
                modelPath,
                priority,
                (session, options) => FaceAgeOutputDecoder.RunAndDecode(session, options, modelPath, InputName, OutputNames, buffer.AsMemory(0, length), shape, count),
                cancellationToken,
                onCpu).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    /// <summary>Synchronous wrapper over <see cref="EstimateAsync"/>.</summary>
    public FaceAgeReading[] Estimate(
        FacePicture picture,
        IReadOnlyList<FaceAttributeTarget> faces,
        ModelWorkPriority priority,
        CancellationToken cancellationToken = default,
        bool onCpu = false) =>
        EstimateAsync(picture, faces, priority, cancellationToken, onCpu).GetAwaiter().GetResult();

    /// <summary>Synchronous wrapper over <see cref="EstimateCropsAsync"/>.</summary>
    public FaceAgeReading[] EstimateCrops(
        IReadOnlyList<FacePicture> crops,
        ModelWorkPriority priority,
        CancellationToken cancellationToken = default,
        bool onCpu = false) =>
        EstimateCropsAsync(crops, priority, cancellationToken, onCpu).GetAwaiter().GetResult();
}

internal static class FaceAgeOutputDecoder
{
    public static FaceAgeReading[] RunAndDecode(
        InferenceSession session,
        RunOptions options,
        string modelPath,
        string inputName,
        string[] outputNames,
        Memory<float> tensorBuffer,
        long[] inputShape,
        int validRows)
    {
        var batchRows = checked((int)inputShape[0]);
        if (validRows < 0 || validRows > batchRows)
        {
            throw new ArgumentOutOfRangeException(nameof(validRows), $"Valid row count {validRows} must be between 0 and {batchRows}.");
        }

        using var inputTensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, tensorBuffer, inputShape);
        using var outputs = session.Run(options, [inputName], [inputTensor], outputNames);
        if (outputs.Count != outputNames.Length)
        {
            throw new FaceModelException("model_invalid", $"{Path.GetFileName(modelPath)} returned {outputs.Count} outputs; expected {outputNames.Length}.");
        }

        for (var i = 0; i < outputs.Count; i++)
        {
            var elementType = outputs[i].GetTensorTypeAndShape().ElementDataType;
            if (elementType != TensorElementType.Float)
            {
                throw new FaceModelException("model_invalid", $"{Path.GetFileName(modelPath)} output '{outputNames[i]}' has element type {elementType}; expected Float.");
            }
        }

        var ageYears = outputs[0].GetTensorDataAsSpan<float>();
        var ageSigma = outputs[1].GetTensorDataAsSpan<float>();
        var bandLogits = outputs[2].GetTensorDataAsSpan<float>();
        var expectedLogits = checked(batchRows * GaussianBandProjector.BandLogitCount);

        if (ageYears.Length != batchRows || ageSigma.Length != batchRows || bandLogits.Length != expectedLogits)
        {
            throw new FaceModelException(
                "model_invalid",
                $"{Path.GetFileName(modelPath)} returned ({ageYears.Length}, {ageSigma.Length}, {bandLogits.Length}) values for {batchRows} faces; expected ({batchRows}, {batchRows}, {expectedLogits}).");
        }

        var readings = new FaceAgeReading[validRows];
        for (var row = 0; row < validRows; row++)
        {
            var est = ageYears[row];
            var sd = ageSigma[row];
            if (!float.IsFinite(est) || !float.IsFinite(sd) || sd < 0f)
            {
                throw new FaceModelException("model_invalid", $"{Path.GetFileName(modelPath)} returned invalid age values ({est}, {sd}) for row {row}.");
            }

            var logits = bandLogits.Slice(row * GaussianBandProjector.BandLogitCount, GaussianBandProjector.BandLogitCount).ToArray();
            for (var b = 0; b < logits.Length; b++)
            {
                if (!float.IsFinite(logits[b]))
                {
                    throw new FaceModelException("model_invalid", $"{Path.GetFileName(modelPath)} returned a non-finite band logit for row {row}.");
                }
            }

            readings[row] = GaussianBandProjector.Project(est, sd, logits);
        }

        return readings;
    }
}
