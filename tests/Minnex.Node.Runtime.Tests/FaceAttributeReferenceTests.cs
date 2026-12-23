using System.Globalization;
using System.Text.Json;
using Minnex.Node.Runtime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The attributes of the 2,316 public faces of <see cref="FaceExpressionReferenceTests"/>, read with the installed SigLIP 2
/// base model as Minnex Photos reads them. Photos keeps no reference for them, so there are two checks. MediaPipe's smile
/// (an independent model, from the expression reference) must agree with the smiling attribute on at least 80% of the faces it fitted. And each
/// reading must equal the readings recorded in Fixtures/references/face-attribute-references.json: this runtime's own on
/// the CPU, which tell when a change moves them, on the CPU and on the graphics adapter.
/// Set <c>MINNEX_FACE_ATTRIBUTE_REFERENCE_OUT</c> to a file to write the readings of the CPU to it.
/// Needs <c>MINNEX_PACKS_DIR</c> with the image model and <c>MINNEX_PHOTOS_TESTDATA</c>; without them, the test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class FaceAttributeReferenceTests(ITestOutputHelper output)
{
    private const string ReferenceOutEnvironmentName = "MINNEX_FACE_ATTRIBUTE_REFERENCE_OUT";
    private const double MinimumSmileAgreement = 0.8;
    private const double MinimumGrownShare = 0.85;
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_faces", 55);

    [ReferenceFact]
    public void InstalledImageModelReadsFaceAttributes()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var reference = FaceExpressionReferenceTests.LoadReference();
        var referenceOut = Environment.GetEnvironmentVariable(ReferenceOutEnvironmentName);
        IReadOnlyList<IReadOnlyList<FaceAttributeReading>>? cpuReadings = null;
        foreach (var device in ModelTestSupport.ReferenceDevices())
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            var model = SiglipModel.Load(registry.Verify(ModelCatalog.SiglipBaseId));
            var reader = new FaceAttributeReader(new SiglipAttributeEncoder(runtime, model));
            var readings = Read(testData, reference, reader);
            var deviceKey = runtime.DeviceChoice.Device.Key;
            SmilesAgreeWithMediaPipe(reference, readings, deviceKey);
            AgesFitGrownPeople(reference, readings, deviceKey);
            OrdinalAgeReadingsAreValid(readings, deviceKey);
            if (device == "cpu")
            {
                cpuReadings = readings;
                if (!string.IsNullOrEmpty(referenceOut))
                {
                    WriteReference(referenceOut, reader.ModelVersion, readings);
                    output.WriteLine($"Wrote the attributes of {readings.Count} faces to {referenceOut}.");
                    continue;
                }
            }
            else if (cpuReadings is not null)
            {
                MatchesReadings(readings, cpuReadings, deviceKey, "CPU", 0.02, readings.Count / 100);
            }

            Matches(readings, reader.ModelVersion, deviceKey, device == "cpu" ? 1e-3 : 0.02, device == "cpu" ? 0 : readings.Count / 100);
            if (runtime.DeviceChoice.Device.IsGpu)
            {
                var fallbacks = runtime.Status().CpuFallbacks;
                Require(fallbacks.Count == 0, $"The image model must pass its check on {runtime.DeviceChoice.Device.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
            }
        }
    }

    /// <summary>The readings of every face of the reference, in its order, from the decoded original and the box YuNet found.</summary>
    private static List<IReadOnlyList<FaceAttributeReading>> Read(string testData, IReadOnlyList<FaceExpressionReferenceTests.ReferencePicture> reference, FaceAttributeReader reader)
    {
        var readings = new List<IReadOnlyList<FaceAttributeReading>>();
        foreach (var picture in reference)
        {
            var decoded = FaceReferenceTests.Load(Path.Combine(testData, "corpora", picture.Source));
            var boxes = picture.Faces.Select(face => new FaceBox(
                    (face.Box[0] + (face.Box[2] / 2)) / picture.Width,
                    (face.Box[1] + (face.Box[3] / 2)) / picture.Height,
                    face.Box[2] / picture.Width,
                    face.Box[3] / picture.Height)).ToList();
            readings.AddRange(reader.Read(decoded, boxes, Stage));
        }

        return readings;
    }

    /// <summary>The image model and MediaPipe's blendshapes are separate models: they must tell the same smiles apart on most faces MediaPipe fitted.</summary>
    private void SmilesAgreeWithMediaPipe(IReadOnlyList<FaceExpressionReferenceTests.ReferencePicture> reference, IReadOnlyList<IReadOnlyList<FaceAttributeReading>> readings, string device)
    {
        var mediaPipe = reference.SelectMany(picture => picture.Faces).Select(face => face.MediaPipe).ToArray();
        Require(mediaPipe.Length == readings.Count, "Every face of the reference has its attributes.");
        var fitted = Enumerable.Range(0, mediaPipe.Length).Where(index => mediaPipe[index] is not null).ToArray();
        var same = fitted.Count(index => (mediaPipe[index]![2] >= 45) == (readings[index][0].Value == "smiling"));
        var share = same / (double)fitted.Length;
        output.WriteLine($"Face attributes on {device}: {readings.Count} faces, the smile agrees with MediaPipe's on {share:P2} of the {fitted.Length} faces it fitted ({fitted.Count(index => mediaPipe[index]![2] >= 45)} smiling).");
        Require(share >= MinimumSmileAgreement, $"The smiling attribute must agree with MediaPipe's smile on at least {MinimumSmileAgreement:P0} of the faces; it agrees on {share:P2}.");
    }

    /// <summary>The people of LFW are grown: at least 85% of them are read as adults, middle-aged or seniors.</summary>
    private void AgesFitGrownPeople(IReadOnlyList<FaceExpressionReferenceTests.ReferencePicture> reference, IReadOnlyList<IReadOnlyList<FaceAttributeReading>> readings, string device)
    {
        var sources = reference.SelectMany(picture => picture.Faces.Select(_ => picture.Source)).ToArray();
        var lfw = Enumerable.Range(0, sources.Length).Where(index => sources[index].StartsWith("faces/photos/lfw/", StringComparison.Ordinal)).ToArray();
        var grown = lfw.Count(index => readings[index][1].Value is "adult" or "middle" or "senior");
        var share = grown / (double)lfw.Length;
        output.WriteLine($"Face attributes on {device}: {share:P2} of {lfw.Length} LFW faces read as grown; "
                + string.Join(", ", lfw.GroupBy(index => readings[index][1].Value).OrderByDescending(group => group.Count()).Select(group => $"{group.Key} {group.Count()}")) + ".");
        Require(share >= MinimumGrownShare, $"At least {MinimumGrownShare:P0} of the LFW faces must read as grown; {share:P2} do.");
    }

    private static void OrdinalAgeReadingsAreValid(IReadOnlyList<IReadOnlyList<FaceAttributeReading>> readings, string device)
    {
        var bands = FaceAttributeLabels.AgeBands;
        var coarseLabels = FaceAttributeLabels.CoarseAgeLabels;
        var coarseSums = new double[coarseLabels.Count];
        foreach (var face in readings)
        {
            var age = face[1];
            Require(age.Attribute == "age", $"Expected age reading at index 1 on {device}.");
            Require(age.AgeEst is not null && float.IsFinite(age.AgeEst.Value) && age.AgeEst.Value >= 0f && age.AgeEst.Value <= 90f, $"Expected finite AgeEst in [0, 90] on {device}.");
            Require(age.AgeSd is not null && float.IsFinite(age.AgeSd.Value) && age.AgeSd.Value > 0f, $"Expected positive finite AgeSd on {device}.");
            Require(age.AgeProbs is not null && age.AgeProbs.Length == bands.Count, $"Expected {bands.Count}-band AgeProbs on {device}.");
            var est = age.AgeEst!.Value;
            var sd = age.AgeSd!.Value;
            var probs = age.AgeProbs!;

            var probSum = 0.0;
            var expectedEst = 0.0;
            Array.Clear(coarseSums);
            for (var i = 0; i < bands.Count; i++)
            {
                var p = probs![i];
                Require(float.IsFinite(p) && p >= 0f && p <= 1f, $"Expected finite probability in [0, 1] for band {i} on {device}.");
                probSum += p;
                expectedEst += p * bands[i].MidpointYears;
                for (var c = 0; c < coarseLabels.Count; c++)
                {
                    if (string.Equals(coarseLabels[c], bands[i].CoarseLabel, StringComparison.Ordinal))
                    {
                        coarseSums[c] += p;
                        break;
                    }
                }
            }

            Require(Math.Abs(probSum - 1.0) <= 1e-4, $"Expected normalized {bands.Count}-band AgeProbs summing to 1 on {device}; got {probSum:F6}.");
            Require(Math.Abs(est - expectedEst) <= 1e-2, $"Expected AgeEst ({est:F3}) to match band expectation ({expectedEst:F3}) on {device}.");

            var expectedVariance = 0.0;
            for (var i = 0; i < bands.Count; i++)
            {
                var diff = bands[i].MidpointYears - expectedEst;
                var span = (double)bands[i].SpanYears;
                expectedVariance += probs![i] * ((diff * diff) + (span * span / 12.0));
            }

            var expectedSd = Math.Sqrt(Math.Max(0.0, expectedVariance));
            Require(Math.Abs(sd - expectedSd) <= 1e-2, $"Expected AgeSd ({sd:F3}) to match piecewise-uniform SD ({expectedSd:F3}) on {device}.");

            var bestCoarse = 0;
            for (var c = 1; c < coarseSums.Length; c++)
            {
                if (coarseSums[c] > coarseSums[bestCoarse])
                {
                    bestCoarse = c;
                }
            }

            Require(string.Equals(age.Value, coarseLabels[bestCoarse], StringComparison.Ordinal), $"Expected coarse age '{coarseLabels[bestCoarse]}' from band rollup on {device}; got '{age.Value}'.");
            Require(Math.Abs(age.Probability - coarseSums[bestCoarse]) <= 1e-4, $"Expected coarse age probability {coarseSums[bestCoarse]:F5} on {device}; got {age.Probability:F5}.");
        }
    }

    private void MatchesReadings(
        IReadOnlyList<IReadOnlyList<FaceAttributeReading>> actual,
        IReadOnlyList<IReadOnlyList<FaceAttributeReading>> expected,
        string device,
        string baselineName,
        double probabilityTolerance,
        int mayDiffer)
    {
        Require(expected.Count == actual.Count, $"The {baselineName} baseline holds {expected.Count} faces; {actual.Count} were read.");
        var differ = 0;
        var largest = 0.0;
        var largestAgeEst = 0.0;
        var largestAgeSd = 0.0;
        var largestAgeBandProb = 0.0;
        for (var index = 0; index < expected.Count; index++)
        {
            for (var attribute = 0; attribute < actual[index].Count; attribute++)
            {
                var actualReading = actual[index][attribute];
                var expectedReading = expected[index][attribute];
                if (actualReading.Attribute == "age")
                {
                    Require(
                        actualReading.AgeEst is not null && expectedReading.AgeEst is not null
                        && actualReading.AgeSd is not null && expectedReading.AgeSd is not null
                        && actualReading.AgeProbs is { } actualProbs && expectedReading.AgeProbs is { } expectedProbs
                        && actualProbs.Length == expectedProbs.Length,
                        $"Face {index} is missing ordinal age fields when comparing {device} against {baselineName}.");
                    largestAgeEst = Math.Max(largestAgeEst, Math.Abs(actualReading.AgeEst!.Value - expectedReading.AgeEst!.Value));
                    largestAgeSd = Math.Max(largestAgeSd, Math.Abs(actualReading.AgeSd!.Value - expectedReading.AgeSd!.Value));
                    for (var band = 0; band < actualReading.AgeProbs!.Length; band++)
                    {
                        largestAgeBandProb = Math.Max(largestAgeBandProb, Math.Abs(actualReading.AgeProbs[band] - expectedReading.AgeProbs![band]));
                    }
                }

                if (actualReading.Value != expectedReading.Value)
                {
                    differ++;
                    continue;
                }

                largest = Math.Max(largest, Math.Abs(actualReading.Probability - expectedReading.Probability));
            }
        }

        output.WriteLine($"Face attributes on {device} against {baselineName}: {differ} of {expected.Count * 3} values differ, max prob diff {largest:F5}, max AgeEst diff {largestAgeEst:F3}y, max AgeSd diff {largestAgeSd:F3}y, max band prob diff {largestAgeBandProb:F5}.");
        Require(differ <= mayDiffer, $"At most {mayDiffer} values may differ from {baselineName} on {device}; {differ} do.");
        Require(largest <= probabilityTolerance, $"The probabilities must stay within {probabilityTolerance} of {baselineName} on {device}; the largest difference is {largest:F5}.");
        Require(largestAgeEst <= 1.0, $"Continuous AgeEst must stay within 1.0 years of {baselineName} on {device}; the largest difference is {largestAgeEst:F3}.");
        Require(largestAgeSd <= 1.0, $"Continuous AgeSd must stay within 1.0 years of {baselineName} on {device}; the largest difference is {largestAgeSd:F3}.");
        Require(largestAgeBandProb <= probabilityTolerance, $"Ordinal AgeProbs must stay within {probabilityTolerance} of {baselineName} on {device}; the largest difference is {largestAgeBandProb:F5}.");
    }

    private void Matches(IReadOnlyList<IReadOnlyList<FaceAttributeReading>> readings, string modelVersion, string device, double probabilityTolerance, int mayDiffer)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "face-attribute-references.json")));
        var recordedModel = document.RootElement.GetProperty("model").GetString();
        Require(string.Equals(recordedModel, modelVersion, StringComparison.Ordinal), $"The recorded face attribute reference is for '{recordedModel}', not '{modelVersion}'; re-record on the CPU with {ReferenceOutEnvironmentName}.");

        var faces = document.RootElement.GetProperty("faces").EnumerateArray().ToArray();
        Require(faces.Length == readings.Count, $"The reference holds {faces.Length} faces; {readings.Count} were read.");
        var differ = 0;
        var largest = 0.0;
        var largestAgeEst = 0.0;
        var largestAgeSd = 0.0;
        var largestAgeBandProb = 0.0;
        var ageTolerance = device == "cpu" ? 1e-2 : 1.0;
        for (var index = 0; index < faces.Length; index++)
        {
            var expected = faces[index].EnumerateArray().ToArray();
            for (var attribute = 0; attribute < readings[index].Count; attribute++)
            {
                var value = expected[attribute * 2].GetString();
                var probability = expected[(attribute * 2) + 1].GetDouble();
                var actual = readings[index][attribute];
                if (actual.Value != value)
                {
                    differ++;
                    continue;
                }

                largest = Math.Max(largest, Math.Abs(actual.Probability - probability));
            }

            Require(expected.Length >= 9, $"Face {index} in recorded reference has {expected.Length} entries; expected at least 9 including ordinal ageEst, ageSd, and ageProbs.");
            Require(readings[index][1] is { AgeEst: not null, AgeSd: not null, AgeProbs: not null }, $"Face {index} on {device} is missing ordinal age fields.");
            var age = readings[index][1];
            largestAgeEst = Math.Max(largestAgeEst, Math.Abs(age.AgeEst!.Value - expected[6].GetDouble()));
            largestAgeSd = Math.Max(largestAgeSd, Math.Abs(age.AgeSd!.Value - expected[7].GetDouble()));
            var expectedProbs = expected[8].EnumerateArray().ToArray();
            Require(expectedProbs.Length == age.AgeProbs!.Length, $"Face {index} recorded {expectedProbs.Length} age band probabilities; expected {age.AgeProbs.Length}.");
            for (var band = 0; band < age.AgeProbs.Length; band++)
            {
                largestAgeBandProb = Math.Max(largestAgeBandProb, Math.Abs(age.AgeProbs[band] - expectedProbs[band].GetDouble()));
            }
        }

        output.WriteLine($"Face attributes on {device} against the recorded readings: {differ} of {faces.Length * 3} values differ, max prob diff {largest:F5}, max AgeEst diff {largestAgeEst:F3}y, max AgeSd diff {largestAgeSd:F3}y, max band prob diff {largestAgeBandProb:F5}.");
        Require(differ <= mayDiffer, $"At most {mayDiffer} values may differ from the recorded readings on {device}; {differ} do.");
        Require(largest <= probabilityTolerance, $"The probabilities must stay within {probabilityTolerance} of the recorded readings on {device}; the largest difference is {largest:F5}.");
        Require(largestAgeEst <= ageTolerance, $"Continuous AgeEst must stay within {ageTolerance} years of the recorded readings on {device}; the largest difference is {largestAgeEst:F3}.");
        Require(largestAgeSd <= ageTolerance, $"Continuous AgeSd must stay within {ageTolerance} years of the recorded readings on {device}; the largest difference is {largestAgeSd:F3}.");
        Require(largestAgeBandProb <= probabilityTolerance, $"Ordinal AgeProbs must stay within {probabilityTolerance} of the recorded readings on {device}; the largest difference is {largestAgeBandProb:F5}.");
    }

    private static void WriteReference(string path, string model, IReadOnlyList<IReadOnlyList<FaceAttributeReading>> readings)
    {
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("description", "The attributes of the faces of face-expression-references.json, in its order: expression, age and eyewear, each value with its probability, plus ordinal ageEst, ageSd, and ageProbs, to five decimals. Recorded by this runtime on the CPU with FaceAttributeReferenceTests, because Minnex Photos keeps no reference for them; they tell when a change moves the readings, not that the readings are right.");
        writer.WriteString("model", model);
        writer.WriteStartArray("faces");
        foreach (var face in readings)
        {
            writer.WriteStartArray();
            foreach (var reading in face)
            {
                writer.WriteStringValue(reading.Value);
                writer.WriteRawValue(reading.Probability.ToString("F5", CultureInfo.InvariantCulture));
            }

            var age = face[1];
            writer.WriteRawValue((age.AgeEst ?? 0f).ToString("F5", CultureInfo.InvariantCulture));
            writer.WriteRawValue((age.AgeSd ?? 0f).ToString("F5", CultureInfo.InvariantCulture));
            writer.WriteStartArray();
            if (age.AgeProbs is { } probs)
            {
                foreach (var prob in probs)
                {
                    writer.WriteRawValue(prob.ToString("F5", CultureInfo.InvariantCulture));
                }
            }

            writer.WriteEndArray();
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>The image model as the face attribute reader of Minnex Photos uses it: crops squeezed to its input on the lane, prompts on the CPU.</summary>
    private sealed class SiglipAttributeEncoder(ModelRuntime runtime, SiglipModel model) : IFaceAttributeEncoder
    {
        private readonly SiglipImageEncoder images = new(runtime, model);
        private readonly SiglipTextEncoder texts = new(runtime, model);

        public string ModelVersion { get; } = model.Id;

        public float LogitScale { get; } = (float)model.LogitScale;

        public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority) =>
                images.EmbedAsync(crops.Select(crop => images.Prepare(new RgbPixels(crop.Width, crop.Height, crop.Rgb))).ToList(), priority).GetAwaiter().GetResult();

        public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> prompts) =>
                texts.EmbedAsync(prompts, ModelWorkPriority.Preparation("read_faces"), onCpu: true).GetAwaiter().GetResult();
    }
}
