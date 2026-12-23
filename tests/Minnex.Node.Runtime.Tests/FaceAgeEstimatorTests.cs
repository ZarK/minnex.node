using System.Numerics.Tensors;
using System.Text;
using System.Text.Json;
using Minnex.Node.Runtime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// Unit tests for Gaussian ordinal age band projection, attribute reading merging, multi-scale embedding
/// feature packing, 1.8x vision crop tensor preparation, and optional real ONNX inference verification when
/// the pinned Face Age v2 packs are installed in <c>MINNEX_PACKS_DIR</c>.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class FaceAgeEstimatorTests(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_faces", 55);

    [Theory]
    [InlineData(0.25f, 0.15f, "baby", 0.99f)]
    [InlineData(1.5f, 0.4f, "toddler", 0.85f)]
    [InlineData(6.0f, 1.0f, "child", 0.99f)]
    [InlineData(16.0f, 1.0f, "teen", 0.90f)]
    [InlineData(28.0f, 4.0f, "adult", 0.90f)]
    [InlineData(48.0f, 5.0f, "middle", 0.99f)]
    [InlineData(78.0f, 5.0f, "senior", 0.99f)]
    public void GaussianBandProjectorMapsLifespanAgesToExpectedCoarseClass(
        float ageEst,
        float ageSd,
        string expectedCoarse,
        float minimumCoarseProb)
    {
        var rawLogits = Enumerable.Range(0, GaussianBandProjector.BandLogitCount).Select(i => (i - 4) * 0.5f).ToArray();
        var reading = GaussianBandProjector.Project(ageEst, ageSd, rawLogits);

        Assert.Equal(expectedCoarse, reading.Age);
        Assert.Equal(FaceAttributeLabels.AgeBands.Count, reading.AgeProbs.Length);
        Assert.Equal(ageEst, reading.AgeEst);
        Assert.Equal(ageSd, reading.AgeSd);
        Assert.True(reading.AgeP >= minimumCoarseProb, $"Expected AgeP >= {minimumCoarseProb} for {ageEst} +/- {ageSd}; got {reading.AgeP}.");
        Assert.InRange(reading.AgeP, 0f, 1f);
        Assert.NotNull(reading.BandLogits);
        Assert.Equal(rawLogits, reading.BandLogits);

        // Defensively copied band logits: mutating the caller array does not affect the reading.
        rawLogits[0] = 999f;
        Assert.NotEqual(999f, reading.BandLogits![0]);

        AssertValidDistribution(reading);
    }

    [Fact]
    public void GaussianBandProjectorHandlesBoundariesClampingAndQuantization()
    {
        // Exact boundary between adult [18, 35) and middle [35, 65): N(35, 5^2) splits ~50/50.
        var boundary = GaussianBandProjector.Project(35.0f, 5.0f);
        AssertValidDistribution(boundary);
        var adultMass = boundary.AgeProbs[6] + boundary.AgeProbs[7];
        var middleMass = boundary.AgeProbs[8] + boundary.AgeProbs[9] + boundary.AgeProbs[10];
        Assert.InRange(adultMass, 0.49f, 0.51f);
        Assert.InRange(middleMass, 0.49f, 0.51f);
        Assert.Equal("middle", boundary.Age);

        // Below-zero and above-100 estimates clamp cleanly to [0, 100]; tiny SD clamps to MinAgeSdYears (0.06).
        var newborn = GaussianBandProjector.Project(-2.0f, 0.01f);
        Assert.Equal(GaussianBandProjector.MinAgeYears, newborn.AgeEst);
        Assert.Equal(GaussianBandProjector.MinAgeSdYears, newborn.AgeSd);
        Assert.Equal("baby", newborn.Age);
        Assert.True(newborn.AgeProbs[0] > 0.9999f);
        AssertValidDistribution(newborn);

        var centenarian = GaussianBandProjector.Project(115.0f, 0.01f);
        Assert.Equal(GaussianBandProjector.MaxAgeYears, centenarian.AgeEst);
        Assert.Equal(GaussianBandProjector.MinAgeSdYears, centenarian.AgeSd);
        Assert.Equal("senior", centenarian.Age);
        Assert.True(centenarian.AgeProbs[^1] > 0.9999f);
        AssertValidDistribution(centenarian);

        // Very wide uncertainty stays finite and normalized across [0, 100].
        var veryUncertain = GaussianBandProjector.Project(50.0f, 500.0f);
        AssertValidDistribution(veryUncertain);

        // Quantized uint8 storage round-trip stays within 1% per band.
        var toddler = GaussianBandProjector.Project(1.5f, 0.4f);
        var quantized = toddler.QuantizedProbs();
        Assert.Equal(13, quantized.Length);
        var restored = FaceAttributeReader.DequantizeAgeProbs(quantized);
        Assert.InRange(restored.Sum(), 0.9999f, 1.0001f);
        for (var i = 0; i < restored.Length; i++)
        {
            Assert.True(Math.Abs(restored[i] - toddler.AgeProbs[i]) < 0.01f);
        }

        // Validation rejects non-finite inputs and malformed band logits.
        Assert.Throws<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(float.NaN, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(float.PositiveInfinity, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(25f, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(25f, float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(25f, -0.5f));
        Assert.Throws<ArgumentException>(() => GaussianBandProjector.Project(25f, 2f, new float[8]));
        Assert.Throws<ArgumentException>(() => GaussianBandProjector.Project(25f, 2f, [0f, 0f, 0f, 0f, float.NaN, 0f, 0f, 0f, 0f]));
    }

    [Fact]
    public void FaceAgeReadingMergesCleanlyIntoAttributeReadingsAndResults()
    {
        var expression = new FaceAttributeReading("expression", "smiling", 0.92);
        var oldAge = new FaceAttributeReading("age", "adult", 0.65, 29f, 6f, new float[13]);
        var eyewear = new FaceAttributeReading("eyewear", "glasses", 0.88);
        var cropEmbedding = new float[] { 0.6f, 0.8f };
        var oldResult = new FaceAttributesResult(
            [expression, oldAge, eyewear],
            new FaceAgeReading("adult", 0.65f, 29f, 6f, new float[13]),
            cropEmbedding);

        var updatedAge = GaussianBandProjector.Project(0.5f, 0.2f, [3f, 1f, -1f, -2f, -3f, -4f, -5f, -6f, -7f]);

        // Single reading merge replaces age and preserves non-age readings unchanged.
        Assert.Same(expression, updatedAge.MergeInto(expression));
        Assert.Same(eyewear, updatedAge.MergeInto(eyewear));
        var mergedAgeOnly = updatedAge.MergeInto(oldAge);
        Assert.Equal("age", mergedAgeOnly.Attribute);
        Assert.Equal("baby", mergedAgeOnly.Value);
        Assert.Equal(updatedAge.AgeP, mergedAgeOnly.Probability, 1e-6);
        Assert.Equal(updatedAge.AgeEst, mergedAgeOnly.AgeEst);
        Assert.Equal(updatedAge.AgeSd, mergedAgeOnly.AgeSd);
        Assert.Equal(updatedAge.AgeProbs, mergedAgeOnly.AgeProbs);
        Assert.NotSame(updatedAge.AgeProbs, mergedAgeOnly.AgeProbs);

        // Full result merge replaces only age and keeps expression, eyewear, and crop embedding intact.
        var mergedResult = updatedAge.MergeInto(oldResult);
        Assert.Equal(3, mergedResult.Readings.Count);
        Assert.Equal(expression, mergedResult.Readings[0]);
        Assert.Equal("baby", mergedResult.Readings[1].Value);
        Assert.Equal(updatedAge.AgeEst, mergedResult.Readings[1].AgeEst);
        Assert.Equal(updatedAge.AgeSd, mergedResult.Readings[1].AgeSd);
        Assert.Equal(eyewear, mergedResult.Readings[2]);
        Assert.Same(updatedAge, mergedResult.AgeReading);
        Assert.Same(cropEmbedding, mergedResult.CropEmbedding);

        // Merging into a reading list without an age entry appends one.
        var appended = updatedAge.MergeInto([expression, eyewear]);
        Assert.Equal(3, appended.Count);
        Assert.Equal("expression", appended[0].Attribute);
        Assert.Equal("eyewear", appended[1].Attribute);
        Assert.Equal("age", appended[2].Attribute);
        Assert.Equal("baby", appended[2].Value);
    }

    [Fact]
    public void FaceAgeHeadFeaturePackingNormalizesAllSlicesAndHandlesMissingAuraFace()
    {
        var tight = Enumerable.Range(0, FaceAgeHeadEstimator.SiglipDimensions).Select(i => (i % 7) - 3f).ToArray();
        var context = Enumerable.Range(0, FaceAgeHeadEstimator.SiglipDimensions).Select(i => (i % 5) - 2f).ToArray();
        var aura = Enumerable.Range(0, FaceAgeHeadEstimator.AuraFaceDimensions).Select(i => (i % 11) - 5f).ToArray();

        var full = FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tight, context, aura));
        Assert.Equal(FaceAgeHeadEstimator.FeatureDimensions, full.Length);
        Assert.InRange(TensorPrimitives.Norm(full.AsSpan(0, 768)), 0.99999f, 1.00001f);
        Assert.InRange(TensorPrimitives.Norm(full.AsSpan(768, 768)), 0.99999f, 1.00001f);
        Assert.InRange(TensorPrimitives.Norm(full.AsSpan(1536, 512)), 0.99999f, 1.00001f);

        var withoutAura = FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tight, context, AuraFaceEmbedding: null));
        Assert.Equal(full.AsSpan(0, 1536).ToArray(), withoutAura.AsSpan(0, 1536).ToArray());
        Assert.All(withoutAura.Skip(1536), value => Assert.Equal(0f, value));

        var zeroAura = FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tight, context, new float[FaceAgeHeadEstimator.AuraFaceDimensions]));
        Assert.Equal(withoutAura, zeroAura);

        // Validation rejects wrong dimensions and non-finite entries.
        Assert.Throws<ArgumentException>(() => FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(new float[10], context, aura)));
        Assert.Throws<ArgumentException>(() => FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tight, new float[10], aura)));
        Assert.Throws<ArgumentException>(() => FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tight, context, new float[10])));
        var badTight = (float[])tight.Clone();
        badTight[42] = float.NaN;
        Assert.Throws<ArgumentException>(() => FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(badTight, context, aura)));
    }

    [Fact]
    public void FaceAgeVisionPreparationProducesUnitPlanarRgbAndUses18xCrop()
    {
        // Solid colour 64x64 picture: R=255, G=128, B=0 -> planar [1.0, 128/255, 0.0] across 224x224.
        const int side = 64;
        var rgb = new byte[side * side * 3];
        for (var i = 0; i < side * side; i++)
        {
            rgb[i * 3] = 255;
            rgb[(i * 3) + 1] = 128;
            rgb[(i * 3) + 2] = 0;
        }

        var tensor = FaceAgeVisionEstimator.Prepare(new FacePicture(side, side, rgb));
        Assert.Equal(FaceAgeVisionEstimator.TensorLength, tensor.Length);
        const int plane = FaceAgeVisionEstimator.InputSize * FaceAgeVisionEstimator.InputSize;
        for (var i = 0; i < plane; i++)
        {
            Assert.Equal(1f, tensor[i], 1e-6f);
            Assert.Equal(128f / 255f, tensor[plane + i], 1e-6f);
            Assert.Equal(0f, tensor[(2 * plane) + i], 1e-6f);
        }

        // CropFace extracts a 1.8x square crop matching FaceAttributeReader.Crop(..., 1.8).
        var portrait = new FacePicture(200, 200, new byte[200 * 200 * 3]);
        var box = new FaceBox(0.5, 0.5, 0.5, 0.5);
        var crop = FaceAgeVisionEstimator.CropFace(portrait, box);
        Assert.Equal(180, crop.Width);
        Assert.Equal(180, crop.Height);
    }

    [Fact]
    public async Task FaceAgeHeadEstimatorRunsSyntheticMultiBatchModelAndValidatesContracts()
    {
        var tempDir = CreateTempDirectory("face-age-head-synth");
        try
        {
            var modelBytes = BuildSyntheticFaceAgeModel(isVision: false, emitNaN: false);
            var badBytes = BuildSyntheticFaceAgeModel(isVision: false, emitNaN: true);
            var (registry, verifiedHead) = CreateSyntheticRegistry(tempDir, ModelCatalog.FaceAgeHeadId, ModelKind.FaceAgeHead, "age-head-v2.onnx", modelBytes);
            var (_, verifiedVision) = CreateSyntheticRegistry(Path.Combine(tempDir, "other"), ModelCatalog.FaceAgeVisionId, ModelKind.FaceAgeVision, "age-vision-v2-fp16.onnx", BuildSyntheticFaceAgeModel(isVision: true, emitNaN: false));
            var (badRegistry, verifiedBadHead) = CreateSyntheticRegistry(Path.Combine(tempDir, "nan"), ModelCatalog.FaceAgeHeadId, ModelKind.FaceAgeHead, "age-head-v2.onnx", badBytes);

            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "cpu" : null);
            using var runtime = new ModelRuntime(options, registry);

            // Constructor validation: bounds and model kind.
            Assert.Throws<ArgumentOutOfRangeException>(() => new FaceAgeHeadEstimator(runtime, verifiedHead, batchSize: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new FaceAgeHeadEstimator(runtime, verifiedHead, batchSize: FaceAgeHeadEstimator.MaxBatchSize + 1));
            Assert.Throws<ArgumentException>(() => new FaceAgeHeadEstimator(runtime, verifiedVision));

            var estimator = new FaceAgeHeadEstimator(runtime, verifiedHead, batchSize: 2);
            Assert.Equal(ModelCatalog.FaceAgeHeadId, estimator.ModelId);
            Assert.Equal(2, estimator.BatchSize);
            Assert.Empty(await estimator.EstimateAsync([], Stage));
            Assert.Empty(await estimator.EstimateFeaturesAsync([], Stage));

            // Multi-batch EstimateFeaturesAsync over 5 rows (batches of 2, 2, 1) decodes exact values in order.
            var expectedAges = new[] { 0.4f, 1.8f, 7.5f, 29.0f, 76.0f };
            var expectedSds = new[] { 0.2f, 0.5f, 1.2f, 3.5f, 4.0f };
            var featureRows = new float[expectedAges.Length][];
            for (var i = 0; i < expectedAges.Length; i++)
            {
                var row = new float[FaceAgeHeadEstimator.FeatureDimensions];
                row[0] = expectedAges[i];
                row[1] = expectedSds[i];
                for (var b = 0; b < 9; b++)
                {
                    row[2 + b] = (i * 0.5f) - b;
                }

                featureRows[i] = row;
            }

            var fromFeatures = await estimator.EstimateFeaturesAsync(featureRows, Stage);
            Assert.Equal(expectedAges.Length, fromFeatures.Length);
            for (var i = 0; i < expectedAges.Length; i++)
            {
                AssertValidDistribution(fromFeatures[i]);
                Assert.Equal(expectedAges[i], fromFeatures[i].AgeEst, 1e-4f);
                Assert.Equal(expectedSds[i], fromFeatures[i].AgeSd, 1e-4f);
                for (var b = 0; b < 9; b++)
                {
                    Assert.Equal((i * 0.5f) - b, fromFeatures[i].BandLogits![b], 1e-4f);
                }
            }

            // Multi-batch EstimateAsync packs normalized slices directly into the pooled buffer with and without AuraFace.
            var headInputs = new FaceAgeHeadInput[3];
            for (var i = 0; i < headInputs.Length; i++)
            {
                var tight = new float[FaceAgeHeadEstimator.SiglipDimensions];
                var context = new float[FaceAgeHeadEstimator.SiglipDimensions];
                tight[0] = 0.6f;
                tight[1] = 0.8f;
                context[0] = 1f;
                headInputs[i] = new FaceAgeHeadInput(tight, context, i == 1 ? null : new float[FaceAgeHeadEstimator.AuraFaceDimensions]);
            }

            var fromInputs = await estimator.EstimateAsync(headInputs, Stage);
            Assert.Equal(3, fromInputs.Length);
            Assert.All(fromInputs, reading =>
            {
                AssertValidDistribution(reading);
                Assert.Equal(0.6f, reading.AgeEst, 1e-4f);
                Assert.Equal(0.8f, reading.AgeSd, 1e-4f);
            });

            // Input validation rejects malformed or non-finite feature rows before inference.
            var badRow = new float[FaceAgeHeadEstimator.FeatureDimensions];
            badRow[10] = float.NaN;
            await Assert.ThrowsAsync<ArgumentException>(() => estimator.EstimateFeaturesAsync([new float[10]], Stage));
            await Assert.ThrowsAsync<ArgumentException>(() => estimator.EstimateFeaturesAsync([badRow], Stage));
            await Assert.ThrowsAsync<ArgumentException>(() => estimator.EstimateAsync([new FaceAgeHeadInput(new float[10], new float[768])], Stage));

            // Negative age_sigma ONNX output raises FaceModelException("model_invalid") instead of clamping silently.
            var negativeSigmaRow = new float[FaceAgeHeadEstimator.FeatureDimensions];
            negativeSigmaRow[0] = 25f;
            negativeSigmaRow[1] = -4f;
            var negativeSigmaError = await Assert.ThrowsAsync<FaceModelException>(() => estimator.EstimateFeaturesAsync([negativeSigmaRow], Stage));
            Assert.Equal("model_invalid", negativeSigmaError.Reason);

            // Non-finite ONNX output raises FaceModelException("model_invalid").
            using var badRuntime = new ModelRuntime(options, badRegistry);
            var badEstimator = new FaceAgeHeadEstimator(badRuntime, verifiedBadHead, batchSize: 2);
            var invalidOutput = await Assert.ThrowsAsync<FaceModelException>(() => badEstimator.EstimateFeaturesAsync([featureRows[0]], Stage));
            Assert.Equal("model_invalid", invalidOutput.Reason);
        }
        finally
        {
            DeleteDirectoryWithRetry(tempDir);
        }
    }

    [Fact]
    public async Task FaceAgeVisionEstimatorRunsSyntheticMultiBatchModelAndValidatesContracts()
    {
        var tempDir = CreateTempDirectory("face-age-vision-synth");
        try
        {
            var modelBytes = BuildSyntheticFaceAgeModel(isVision: true, emitNaN: false);
            var (registry, verifiedVision) = CreateSyntheticRegistry(tempDir, ModelCatalog.FaceAgeVisionId, ModelKind.FaceAgeVision, "age-vision-v2-fp16.onnx", modelBytes);
            var (_, verifiedHead) = CreateSyntheticRegistry(Path.Combine(tempDir, "other"), ModelCatalog.FaceAgeHeadId, ModelKind.FaceAgeHead, "age-head-v2.onnx", BuildSyntheticFaceAgeModel(isVision: false, emitNaN: false));

            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "cpu" : null);
            using var runtime = new ModelRuntime(options, registry);

            // Constructor validation: bounds and model kind.
            Assert.Throws<ArgumentOutOfRangeException>(() => new FaceAgeVisionEstimator(runtime, verifiedVision, batchSize: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new FaceAgeVisionEstimator(runtime, verifiedVision, batchSize: FaceAgeVisionEstimator.MaxBatchSize + 1));
            Assert.Throws<ArgumentException>(() => new FaceAgeVisionEstimator(runtime, verifiedHead));

            var estimator = new FaceAgeVisionEstimator(runtime, verifiedVision, batchSize: 2);
            Assert.Equal(ModelCatalog.FaceAgeVisionId, estimator.ModelId);
            Assert.Equal(2, estimator.BatchSize);
            Assert.Empty(await estimator.EstimateAsync(new FacePicture(100, 100, new byte[100 * 100 * 3]), [], Stage, onCpu: true));
            Assert.Empty(await estimator.EstimateCropsAsync([], Stage, onCpu: true));
            Assert.Empty(await estimator.EstimateInputsAsync([], Stage, onCpu: true));

            // Multi-batch EstimateInputsAsync over 5 tensors (batches of 2, 2, 1) preserves order and values.
            var expectedAges = new[] { 0.5f, 3.0f, 15.0f, 42.0f, 80.0f };
            var tensors = new float[expectedAges.Length][];
            for (var i = 0; i < expectedAges.Length; i++)
            {
                var tensor = new float[FaceAgeVisionEstimator.TensorLength];
                tensor[0] = expectedAges[i];
                tensor[1] = 1.5f + i;
                for (var b = 0; b < 9; b++)
                {
                    tensor[2 + b] = b - i;
                }

                tensors[i] = tensor;
            }

            var fromInputs = await estimator.EstimateInputsAsync(tensors, Stage, onCpu: true);
            Assert.Equal(expectedAges.Length, fromInputs.Length);
            for (var i = 0; i < expectedAges.Length; i++)
            {
                AssertValidDistribution(fromInputs[i]);
                Assert.Equal(expectedAges[i], fromInputs[i].AgeEst, 1e-4f);
                Assert.Equal(1.5f + i, fromInputs[i].AgeSd, 1e-4f);
                for (var b = 0; b < 9; b++)
                {
                    Assert.Equal(b - i, fromInputs[i].BandLogits![b], 1e-4f);
                }
            }

            // Multi-batch EstimateCropsAsync proves FillInput -> ONNX -> Decoder composition on distinct solid crops.
            var cropReds = new byte[] { 51, 128, 255 };
            var crops = cropReds.Select(r => SolidFaceCrop(224, r, 64, 192)).ToArray();
            var fromCrops = await estimator.EstimateCropsAsync(crops, Stage, onCpu: true);
            Assert.Equal(cropReds.Length, fromCrops.Length);
            for (var i = 0; i < cropReds.Length; i++)
            {
                var expected = cropReds[i] / 255f;
                AssertValidDistribution(fromCrops[i]);
                Assert.Equal(expected, fromCrops[i].AgeEst, 1e-4f);
                Assert.Equal(expected, fromCrops[i].AgeSd, 1e-4f);
                Assert.All(fromCrops[i].BandLogits!, logit => Assert.Equal(expected, logit, 1e-4f));
            }

            // Multi-batch EstimateAsync proves CropFace -> FillInput -> ONNX -> Decoder end-to-end across distinct bands.
            var bandReds = new byte[] { 51, 153, 255 };
            var portrait = HorizontalBandPicture(210, 210, bandReds);
            var targets = new[]
            {
                new FaceAttributeTarget(new FaceBox(35.0 / 210.0, 0.5, 0.1, 0.1)),
                new FaceAttributeTarget(new FaceBox(105.0 / 210.0, 0.5, 0.1, 0.1)),
                new FaceAttributeTarget(new FaceBox(175.0 / 210.0, 0.5, 0.1, 0.1)),
            };
            var fromTargets = await estimator.EstimateAsync(portrait, targets, Stage, onCpu: true);
            Assert.Equal(bandReds.Length, fromTargets.Length);
            for (var i = 0; i < bandReds.Length; i++)
            {
                var expected = bandReds[i] / 255f;
                AssertValidDistribution(fromTargets[i]);
                Assert.Equal(expected, fromTargets[i].AgeEst, 1e-4f);
                Assert.Equal(expected, fromTargets[i].AgeSd, 1e-4f);
                Assert.All(fromTargets[i].BandLogits!, logit => Assert.Equal(expected, logit, 1e-4f));
            }

            // Joined GPU batch path handles power-of-2 padding (3 -> 4 rows, sliced back to 3) and concurrent callers.
            var paddedBatcher = new FaceAgeVisionEstimator(runtime, verifiedVision, batchSize: 4);
            var packedThree = new float[3 * FaceAgeVisionEstimator.TensorLength];
            for (var r = 0; r < 3; r++)
            {
                tensors[r].CopyTo(packedThree.AsSpan(r * FaceAgeVisionEstimator.TensorLength, FaceAgeVisionEstimator.TensorLength));
            }

            var paddedResults = await paddedBatcher.RunJoinedBatchAsync(packedThree, count: 3, Stage, CancellationToken.None, padToPowerOfTwo: true);
            Assert.Equal(3, paddedResults.Length);
            for (var r = 0; r < 3; r++)
            {
                AssertValidDistribution(paddedResults[r]);
                Assert.Equal(expectedAges[r], paddedResults[r].AgeEst, 1e-4f);
                Assert.Equal(1.5f + r, paddedResults[r].AgeSd, 1e-4f);
            }

            var concurrent = await Task.WhenAll(
                paddedBatcher.RunJoinedGpuRowsAsync([tensors[0], tensors[1]], Stage, CancellationToken.None),
                paddedBatcher.RunJoinedGpuRowsAsync([tensors[2], tensors[3]], Stage, CancellationToken.None));
            Assert.Equal(expectedAges[0], concurrent[0][0].AgeEst, 1e-4f);
            Assert.Equal(expectedAges[1], concurrent[0][1].AgeEst, 1e-4f);
            Assert.Equal(expectedAges[2], concurrent[1][0].AgeEst, 1e-4f);
            Assert.Equal(expectedAges[3], concurrent[1][1].AgeEst, 1e-4f);

            // Input validation rejects malformed or non-finite inputs before inference.
            var badTensor = new float[FaceAgeVisionEstimator.TensorLength];
            badTensor[100] = float.PositiveInfinity;
            await Assert.ThrowsAsync<ArgumentException>(() => estimator.EstimateInputsAsync([new float[16]], Stage, onCpu: true));
            await Assert.ThrowsAsync<ArgumentException>(() => estimator.EstimateInputsAsync([badTensor], Stage, onCpu: true));
            await Assert.ThrowsAsync<ArgumentNullException>(() => estimator.EstimateCropsAsync([null!], Stage, onCpu: true));
            await Assert.ThrowsAsync<ArgumentNullException>(() => estimator.EstimateAsync(portrait, [null!], Stage, onCpu: true));
        }
        finally
        {
            DeleteDirectoryWithRetry(tempDir);
        }
    }

    [FaceAgePackFact(ModelCatalog.FaceAgeHeadId)]
    public async Task InstalledFaceAgeHeadRunsOnCpuWithAndWithoutAuraFace()
    {
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "cpu" : Environment.GetEnvironmentVariable(name));
        using var runtime = new ModelRuntime(options, registry);
        var estimator = FaceAgeHeadEstimator.Open(runtime);
        Assert.Equal(ModelCatalog.FaceAgeHeadId, estimator.ModelId);

        var random = new Random(17);
        float[] RandomUnit(int dim)
        {
            var v = Enumerable.Range(0, dim).Select(_ => (float)((random.NextDouble() * 2.0) - 1.0)).ToArray();
            var norm = TensorPrimitives.Norm(v);
            TensorPrimitives.Divide(v, norm, v);
            return v;
        }

        var inputs = new[]
        {
            new FaceAgeHeadInput(RandomUnit(768), RandomUnit(768), RandomUnit(512)),
            new FaceAgeHeadInput(RandomUnit(768), RandomUnit(768), AuraFaceEmbedding: null),
            new FaceAgeHeadInput(RandomUnit(768), RandomUnit(768), RandomUnit(512)),
        };

        var readings = await estimator.EstimateAsync(inputs, Stage);
        Assert.Equal(inputs.Length, readings.Length);
        foreach (var reading in readings)
        {
            AssertValidDistribution(reading);
            Assert.InRange(reading.AgeEst, 0f, 100f);
            Assert.True(reading.AgeSd >= GaussianBandProjector.MinAgeSdYears);
            Assert.NotNull(reading.BandLogits);
            Assert.Equal(9, reading.BandLogits!.Length);
            Assert.All(reading.BandLogits, v => Assert.True(float.IsFinite(v)));
        }

        // Single-item batch must match multi-item batch for the same input row.
        var single = await estimator.EstimateAsync([inputs[0]], Stage);
        Assert.Equal(readings[0].AgeEst, single[0].AgeEst, 1e-4f);
        Assert.Equal(readings[0].AgeSd, single[0].AgeSd, 1e-4f);

        output.WriteLine($"FaceAgeHead v2 CPU OK: row0={readings[0].AgeEst:F2}y +/- {readings[0].AgeSd:F2}y ({readings[0].Age}), row1(no AuraFace)={readings[1].AgeEst:F2}y +/- {readings[1].AgeSd:F2}y ({readings[1].Age}).");
    }

    [FaceAgePackFact(ModelCatalog.FaceAgeVisionId)]
    public async Task InstalledFaceAgeVisionRunsOnCpuAndConfiguredGraphicsDevice()
    {
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var crops = new[]
        {
            SyntheticFaceCrop(224, seed: 1),
            SyntheticFaceCrop(180, seed: 2),
            SyntheticFaceCrop(260, seed: 3),
        };

        var configured = Environment.GetEnvironmentVariable(ModelDevices.EnvironmentName)?.Trim().ToLowerInvariant();
        string[] devices = configured switch
        {
            "cpu" => ["cpu"],
            "coreml" or "webgpu" => ["cpu", configured],
            _ => ["cpu", "auto"],
        };

        FaceAgeReading[]? cpuReadings = null;
        foreach (var device in devices)
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            var estimator = FaceAgeVisionEstimator.Open(runtime);
            Assert.Equal(ModelCatalog.FaceAgeVisionId, estimator.ModelId);
            var readings = await estimator.EstimateCropsAsync(crops, Stage);
            Assert.Equal(crops.Length, readings.Length);
            foreach (var reading in readings)
            {
                AssertValidDistribution(reading);
                Assert.InRange(reading.AgeEst, 0f, 100f);
                Assert.True(reading.AgeSd >= GaussianBandProjector.MinAgeSdYears);
                Assert.NotNull(reading.BandLogits);
                Assert.Equal(9, reading.BandLogits!.Length);
                Assert.All(reading.BandLogits, v => Assert.True(float.IsFinite(v)));
            }

            if (device == "cpu")
            {
                cpuReadings = readings;
                var single = await estimator.EstimateCropsAsync([crops[0]], Stage, onCpu: true);
                Assert.Equal(readings[0].AgeEst, single[0].AgeEst, 1e-3f);
            }
            else if (cpuReadings is not null)
            {
                Assert.Empty(runtime.Status().CpuFallbacks);
                for (var i = 0; i < readings.Length; i++)
                {
                    Assert.True(
                        Math.Abs(readings[i].AgeEst - cpuReadings[i].AgeEst) <= 0.1f,
                        $"Vision age on {runtime.DeviceChoice.Device.Key} differed from CPU by {Math.Abs(readings[i].AgeEst - cpuReadings[i].AgeEst):F4}y on crop {i}.");
                }
            }

            output.WriteLine($"FaceAgeVision v2 on {runtime.DeviceChoice.Device.Key}: crop0={readings[0].AgeEst:F2}y +/- {readings[0].AgeSd:F2}y ({readings[0].Age}), fallbacks={runtime.Status().CpuFallbacks.Count}.");
        }
    }

    [FaceAgeParityFact]
    public async Task InstalledFaceAgeV2ModelsMatchReferencePythonOnnxRuntimeOutputs()
    {
        var parityPath = Environment.GetEnvironmentVariable(FaceAgeParityFactAttribute.EnvironmentName)!;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(parityPath));
        var root = doc.RootElement;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var checkedSections = 0;

        // 1. Verify age-head-v2.onnx parity on real multi-scale embeddings (with and without AuraFace).
        if (root.TryGetProperty("head", out var headNode))
        {
            Assert.Equal(JsonValueKind.Array, headNode.ValueKind);
            var inputs = new List<FaceAgeHeadInput>();
            var expectedAge = new List<float>();
            var expectedSd = new List<float>();
            var expectedLogits = new List<float[]>();
            foreach (var item in headNode.EnumerateArray())
            {
                var tight = ReadFloatArray(item.GetProperty("tight"));
                var context = ReadFloatArray(item.GetProperty("context"));
                var aura = item.TryGetProperty("aura", out var auraEl) && auraEl.ValueKind != JsonValueKind.Null
                    ? ReadFloatArray(auraEl)
                    : null;
                inputs.Add(new FaceAgeHeadInput(tight, context, aura));
                expectedAge.Add(item.GetProperty("age_years").GetSingle());
                expectedSd.Add(item.GetProperty("age_sigma").GetSingle());
                expectedLogits.Add(ReadFloatArray(item.GetProperty("age_band_logits")));
            }

            Assert.NotEmpty(inputs);
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "cpu" : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            var estimator = FaceAgeHeadEstimator.Open(runtime);
            var actual = await estimator.EstimateAsync(inputs, Stage);
            Assert.Equal(inputs.Count, actual.Length);

            var maxAgeDiff = 0f;
            var maxSdDiff = 0f;
            var maxLogitDiff = 0f;
            for (var i = 0; i < actual.Length; i++)
            {
                AssertValidDistribution(actual[i]);
                maxAgeDiff = Math.Max(maxAgeDiff, Math.Abs(actual[i].AgeEst - expectedAge[i]));
                maxSdDiff = Math.Max(maxSdDiff, Math.Abs(actual[i].AgeSd - expectedSd[i]));
                for (var b = 0; b < 9; b++)
                {
                    maxLogitDiff = Math.Max(maxLogitDiff, Math.Abs(actual[i].BandLogits![b] - expectedLogits[i][b]));
                }
            }

            output.WriteLine($"PARITY age-head-v2 (CPU, n={actual.Length}): max_diff age_years={maxAgeDiff:E2}, age_sigma={maxSdDiff:E2}, band_logits={maxLogitDiff:E2}.");
            Assert.True(maxAgeDiff <= 1e-4f, $"Head age_years max diff {maxAgeDiff:E2} exceeded 1e-4.");
            Assert.True(maxSdDiff <= 1e-4f, $"Head age_sigma max diff {maxSdDiff:E2} exceeded 1e-4.");
            Assert.True(maxLogitDiff <= 1e-4f, $"Head age_band_logits max diff {maxLogitDiff:E2} exceeded 1e-4.");
            checkedSections++;
        }

        // 2. Verify age-vision-v2-fp16.onnx parity on real 224x224 1.8x face crops across CPU, WebGPU, and Core ML.
        if (root.TryGetProperty("vision", out var visionNode))
        {
            Assert.Equal(JsonValueKind.Array, visionNode.ValueKind);
            var crops = new List<FacePicture>();
            var expectedAge = new List<float>();
            var expectedSd = new List<float>();
            var expectedLogits = new List<float[]>();
            foreach (var item in visionNode.EnumerateArray())
            {
                var rgb = Convert.FromBase64String(item.GetProperty("rgb_224_base64").GetString()!);
                crops.Add(new FacePicture(224, 224, rgb));
                expectedAge.Add(item.GetProperty("age_years").GetSingle());
                expectedSd.Add(item.GetProperty("age_sigma").GetSingle());
                expectedLogits.Add(ReadFloatArray(item.GetProperty("age_band_logits")));
            }

            Assert.NotEmpty(crops);
            var testedDevices = 0;
            var deviceList = OperatingSystem.IsMacOS() ? new[] { "cpu", "webgpu", "coreml" } : new[] { "cpu", "auto" };
            foreach (var device in deviceList)
            {
                var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
                using var runtime = new ModelRuntime(options, registry);
                if (device != "cpu" && !runtime.DeviceChoice.Device.IsGpu)
                {
                    output.WriteLine($"PARITY age-vision-v2-fp16 ({device}): skipped ({runtime.DeviceChoice.Note}).");
                    continue;
                }

                var estimator = FaceAgeVisionEstimator.Open(runtime);
                var actual = await estimator.EstimateCropsAsync(crops, Stage, onCpu: device == "cpu");
                Assert.Equal(crops.Count, actual.Length);

                var maxAgeDiff = 0f;
                var maxSdDiff = 0f;
                var maxLogitDiff = 0f;
                for (var i = 0; i < actual.Length; i++)
                {
                    AssertValidDistribution(actual[i]);
                    maxAgeDiff = Math.Max(maxAgeDiff, Math.Abs(actual[i].AgeEst - expectedAge[i]));
                    maxSdDiff = Math.Max(maxSdDiff, Math.Abs(actual[i].AgeSd - expectedSd[i]));
                    for (var b = 0; b < 9; b++)
                    {
                        maxLogitDiff = Math.Max(maxLogitDiff, Math.Abs(actual[i].BandLogits![b] - expectedLogits[i][b]));
                    }
                }

                var tol = device == "cpu" ? 1e-4f : 5e-2f;
                var logitTol = device == "cpu" ? 1e-4f : 5e-2f;
                output.WriteLine($"PARITY age-vision-v2-fp16 ({runtime.DeviceChoice.Device.Key}, n={actual.Length}, fallbacks={runtime.Status().CpuFallbacks.Count}): max_diff age_years={maxAgeDiff:E2}, age_sigma={maxSdDiff:E2}, band_logits={maxLogitDiff:E2}.");
                Assert.Empty(runtime.Status().CpuFallbacks);
                Assert.True(maxAgeDiff <= tol, $"Vision ({device}) age_years max diff {maxAgeDiff:E2} exceeded {tol:E1}.");
                Assert.True(maxSdDiff <= tol, $"Vision ({device}) age_sigma max diff {maxSdDiff:E2} exceeded {tol:E1}.");
                Assert.True(maxLogitDiff <= logitTol, $"Vision ({device}) age_band_logits max diff {maxLogitDiff:E2} exceeded {logitTol:E1}.");
                testedDevices++;
            }

            Assert.True(testedDevices > 0, "Expected at least one execution device to verify vision parity.");
            checkedSections++;
        }

        Assert.True(checkedSections > 0, "Parity JSON must contain at least one non-empty 'head' or 'vision' section.");
    }

    private static float[] ReadFloatArray(JsonElement element)
    {
        var values = new float[element.GetArrayLength()];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            values[index++] = item.GetSingle();
        }

        return values;
    }

    private static FacePicture SolidFaceCrop(int size, byte r, byte g, byte b)
    {
        var rgb = new byte[size * size * 3];
        for (var i = 0; i < size * size; i++)
        {
            rgb[i * 3] = r;
            rgb[(i * 3) + 1] = g;
            rgb[(i * 3) + 2] = b;
        }

        return new FacePicture(size, size, rgb);
    }

    private static FacePicture HorizontalBandPicture(int width, int height, byte[] bandReds)
    {
        var rgb = new byte[width * height * 3];
        var bandWidth = width / bandReds.Length;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var band = Math.Min(bandReds.Length - 1, x / bandWidth);
                var idx = ((y * width) + x) * 3;
                rgb[idx] = bandReds[band];
                rgb[idx + 1] = 64;
                rgb[idx + 2] = 192;
            }
        }

        return new FacePicture(width, height, rgb);
    }

    private static FacePicture SyntheticFaceCrop(int size, int seed)
    {
        var rgb = new byte[size * size * 3];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var idx = ((y * size) + x) * 3;
                rgb[idx] = (byte)(((x * 3) + (y * 2) + (seed * 41)) % 256);
                rgb[idx + 1] = (byte)(((x * 5) + y + (seed * 29)) % 256);
                rgb[idx + 2] = (byte)((x + (y * 4) + (seed * 67)) % 256);
            }
        }

        return new FacePicture(size, size, rgb);
    }

    private static void AssertValidDistribution(FaceAgeReading reading)
    {
        Assert.Equal(FaceAttributeLabels.AgeBands.Count, reading.AgeProbs.Length);
        Assert.True(float.IsFinite(reading.AgeEst) && reading.AgeEst >= 0f && reading.AgeEst <= 100f);
        Assert.True(float.IsFinite(reading.AgeSd) && reading.AgeSd >= GaussianBandProjector.MinAgeSdYears);
        Assert.True(float.IsFinite(reading.AgeP) && reading.AgeP >= 0f && reading.AgeP <= 1f);
        Assert.Contains(reading.Age, FaceAttributeLabels.CoarseAgeLabels);

        var sum = 0.0;
        var coarseSum = 0.0;
        for (var i = 0; i < reading.AgeProbs.Length; i++)
        {
            var p = reading.AgeProbs[i];
            Assert.True(float.IsFinite(p) && p >= 0f && p <= 1f);
            sum += p;
            if (string.Equals(FaceAttributeLabels.AgeBands[i].CoarseLabel, reading.Age, StringComparison.Ordinal))
            {
                coarseSum += p;
            }
        }

        Assert.InRange(sum, 0.9999, 1.0001);
        Assert.True(Math.Abs(reading.AgeP - coarseSum) <= 1e-4, $"AgeP ({reading.AgeP:F6}) must equal winning coarse sum ({coarseSum:F6}).");
    }

    private static (ModelRegistry Registry, VerifiedModel Verified) CreateSyntheticRegistry(
        string root,
        string modelId,
        ModelKind kind,
        string fileName,
        byte[] modelBytes)
    {
        var sha = Sha256(modelBytes);
        var file = new ModelFileDefinition(fileName, ModelFileRole.Model, modelBytes.Length, sha);
        var definition = new ModelDefinition(
            modelId,
            $"Synthetic {modelId}",
            kind,
            $"{modelId}/test",
            "CC-BY-NC-4.0",
            "Synthetic",
            "test-revision",
            [file],
            InputSize: kind == ModelKind.FaceAgeVision ? FaceAgeVisionEstimator.InputSize : null);
        var folder = Path.Combine(root, definition.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, fileName), modelBytes);
        var registry = new ModelRegistry(root, [definition]);
        return (registry, registry.Verify(modelId));
    }

    /// <summary>
    /// Builds a minimal ONNX opset 13 model exposing the Face Age v2 I/O contract (<c>age_years</c>,
    /// <c>age_sigma</c>, <c>age_band_logits</c>) by gathering columns 0, 1, and 2..10 from each input row.
    /// </summary>
    private static byte[] BuildSyntheticFaceAgeModel(bool isVision, bool emitNaN)
    {
        static byte[] Key(int field, int wireType) => Varint((ulong)((field << 3) | wireType));
        static byte[] Varint(ulong value)
        {
            var bytes = new List<byte>();
            do
            {
                var next = (byte)(value & 0x7F);
                value >>= 7;
                bytes.Add(value == 0 ? next : (byte)(next | 0x80));
            }
            while (value != 0);
            return bytes.ToArray();
        }

        static byte[] Number(int field, long value) => Key(field, 0).Concat(Varint((ulong)value)).ToArray();
        static byte[] Message(int field, params byte[][] parts)
        {
            var payload = parts.SelectMany(part => part).ToArray();
            return Key(field, 2).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();
        }

        static byte[] Text(int field, string value) => Message(field, Encoding.UTF8.GetBytes(value));
        static byte[] DimValue(long value) => Message(1, Number(1, value));
        static byte[] DimParam(string name) => Message(1, Text(2, name));
        static byte[] TensorInfo(int field, string name, params byte[][] dims) =>
            Message(field, Text(1, name), Message(2, Message(1, Number(1, 1), Message(2, dims))));
        static byte[] IntAttr(string name, long value) =>
            Message(5, Text(1, name), Number(3, value), Number(20, 2));
        static byte[] Int64Initializer(string name, long[] dims, long[] values)
        {
            var parts = new List<byte[]>();
            foreach (var d in dims)
            {
                parts.Add(Number(1, d));
            }

            parts.Add(Number(2, 7)); // INT64
            foreach (var v in values)
            {
                parts.Add(Number(7, v));
            }

            parts.Add(Text(8, name));
            return Message(5, parts.ToArray());
        }

        var nodes = new List<byte[]>();
        string flatName;
        byte[] inputInfo;
        if (isVision)
        {
            inputInfo = TensorInfo(11, FaceAgeVisionEstimator.InputName, DimParam("n"), DimValue(3), DimValue(224), DimValue(224));
            flatName = "flat";
            nodes.Add(Message(1, Text(1, FaceAgeVisionEstimator.InputName), Text(2, flatName), Text(4, "Flatten"), IntAttr("axis", 1)));
        }
        else
        {
            inputInfo = TensorInfo(11, FaceAgeHeadEstimator.InputName, DimParam("n"), DimValue(FaceAgeHeadEstimator.FeatureDimensions));
            flatName = FaceAgeHeadEstimator.InputName;
        }

        if (emitNaN)
        {
            nodes.Add(Message(1, Text(1, flatName), Text(1, "idx_age"), Text(2, "age_raw"), Text(4, "Gather"), IntAttr("axis", 1)));
            nodes.Add(Message(1, Text(1, "age_raw"), Text(1, "age_raw"), Text(2, "zero_vec"), Text(4, "Sub")));
            nodes.Add(Message(1, Text(1, "zero_vec"), Text(1, "zero_vec"), Text(2, FaceAgeHeadEstimator.AgeYearsOutputName), Text(4, "Div")));
        }
        else
        {
            nodes.Add(Message(1, Text(1, flatName), Text(1, "idx_age"), Text(2, FaceAgeHeadEstimator.AgeYearsOutputName), Text(4, "Gather"), IntAttr("axis", 1)));
        }

        nodes.Add(Message(1, Text(1, flatName), Text(1, "idx_sigma"), Text(2, FaceAgeHeadEstimator.AgeSigmaOutputName), Text(4, "Gather"), IntAttr("axis", 1)));
        nodes.Add(Message(1, Text(1, flatName), Text(1, "idx_logits"), Text(2, FaceAgeHeadEstimator.AgeBandLogitsOutputName), Text(4, "Gather"), IntAttr("axis", 1)));

        var graphParts = new List<byte[]>();
        graphParts.AddRange(nodes);
        graphParts.Add(Text(2, isVision ? "synth_face_age_vision" : "synth_face_age_head"));
        graphParts.Add(Int64Initializer("idx_age", [], [0]));
        graphParts.Add(Int64Initializer("idx_sigma", [], [1]));
        graphParts.Add(Int64Initializer("idx_logits", [9], [2, 3, 4, 5, 6, 7, 8, 9, 10]));
        graphParts.Add(inputInfo);
        graphParts.Add(TensorInfo(12, FaceAgeHeadEstimator.AgeYearsOutputName, DimParam("n")));
        graphParts.Add(TensorInfo(12, FaceAgeHeadEstimator.AgeSigmaOutputName, DimParam("n")));
        graphParts.Add(TensorInfo(12, FaceAgeHeadEstimator.AgeBandLogitsOutputName, DimParam("n"), DimValue(9)));

        var graph = Message(7, graphParts.ToArray());
        return Number(1, 8).Concat(Message(8, Number(2, 13))).Concat(graph).ToArray();
    }

    private sealed class FaceAgePackFactAttribute : FactAttribute
    {
        public FaceAgePackFactAttribute(string modelId)
        {
            var packsDir = Environment.GetEnvironmentVariable(PackStoreRoot.EnvironmentName);
            if (string.IsNullOrEmpty(packsDir))
            {
                Skip = $"Needs {PackStoreRoot.EnvironmentName} with pinned pack '{modelId}' installed.";
                return;
            }

            var registry = new ModelRegistry(packsDir);
            var status = registry.Status(modelId);
            if (status.State == ModelInstallState.NotInstalled)
            {
                Skip = $"Pack '{modelId}' is not installed in {PackStoreRoot.EnvironmentName}.";
            }
        }
    }

    private sealed class FaceAgeParityFactAttribute : FactAttribute
    {
        public const string EnvironmentName = "MINNEX_FACE_AGE_PARITY_JSON";

        public FaceAgeParityFactAttribute()
        {
            var packsDir = Environment.GetEnvironmentVariable(PackStoreRoot.EnvironmentName);
            var parityPath = Environment.GetEnvironmentVariable(EnvironmentName);
            if (string.IsNullOrEmpty(packsDir) || string.IsNullOrEmpty(parityPath) || !File.Exists(parityPath))
            {
                Skip = $"Needs {PackStoreRoot.EnvironmentName} and {EnvironmentName} pointing to a reference parity JSON.";
            }
        }
    }
}
