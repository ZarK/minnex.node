using System.Text.Json;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The installed models against the reference setup of Minnex Photos (Pillow, tokenizers and ONNX Runtime on the CPU in
/// Python) on public corpus pictures: the same SigLIP 2 token ids, image and text embeddings with a cosine of at least
/// 0.999, captions that name what the pictures show, and the readings of the sensitivity check, on the CPU and on the
/// graphics adapter. The models come from the pack store (<c>MINNEX_PACKS_DIR</c>, installed with
/// <c>minnex-node packs install</c>), the pictures from the Photos test corpora (<c>MINNEX_PHOTOS_TESTDATA</c>, the
/// <c>testdata</c> folder of minnex.photos after its media setup). Without both, the test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class ModelReferenceTests(ITestOutputHelper output)
{
    public const string TestDataEnvironmentName = "MINNEX_PHOTOS_TESTDATA";
    private const double MinimumCosine = 0.999;
    private const double MaximumScoreDifference = 0.002;
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("embed_image", 10);

    [ReferenceFact]
    public async Task InstalledModelsMatchTheReferenceSetup()
    {
        var testData = Environment.GetEnvironmentVariable(TestDataEnvironmentName)!;
        var packs = Environment.GetEnvironmentVariable(PackStoreRoot.EnvironmentName);

        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        Require(registry.Status(ModelCatalog.SiglipBaseId).State != ModelInstallState.NotInstalled, $"{ModelCatalog.SiglipBaseId} must be installed in {packs}.");
        using var references = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "model-references.json")));
        var root = references.RootElement;
        foreach (var model in registry.Models.Where(model => registry.Status(model.Id).State != ModelInstallState.NotInstalled))
        {
            registry.Verify(model.Id);
            output.WriteLine($"{model.Id}: {model.Files.Count} files, {model.TotalBytes / 1_000_000} MB match their pins.");
        }

        TokenizerMatchesTheReference(registry, root);
        foreach (var device in ModelTestSupport.ReferenceDevices())
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
            {
                ModelTestSupport.NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            foreach (var model in ModelCatalog.ImageModels.Where(model => registry.Status(model.Id).State != ModelInstallState.NotInstalled).Select(model => SiglipModel.Load(registry.Verify(model.Id))))
            {
                await ImageEmbeddingsMatchTheReference(runtime, model, root, testData);
                await TextEmbeddingsMatchTheReference(runtime, model, root, onCpu: device == "cpu");
                if (device == "cpu")
                {
                    await CaptionsNameWhatThePicturesShow(runtime, model, root, testData);
                }
            }

            await SensitivityScoresMatchTheReference(runtime, root, testData);
            if (runtime.DeviceChoice.Device.IsGpu)
            {
                var fallbacks = runtime.Status().CpuFallbacks;
                Require(fallbacks.Count == 0, $"Every model must pass its check on {runtime.DeviceChoice.Device.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
            }
        }
    }

    /// <summary>
    /// Decoding and squeezing public corpus images gives the exact pixels of the reference image processor (Pillow's
    /// bilinear resize), for JPEG, grey JPEG, WebP with alpha and PNG, reduced and enlarged.
    /// </summary>
    [ReferenceFact]
    public void ResizeReproducesTheReferenceFilterOnCorpusImages()
    {
        var testData = Environment.GetEnvironmentVariable(TestDataEnvironmentName)!;
        using var references = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "model-references.json")));
        var root = references.RootElement;
        foreach (var image in root.GetProperty("images").EnumerateArray())
        {
            var relativePath = image.GetProperty("path").GetString()!;
            var path = Path.Combine(testData, relativePath);
            Require(File.Exists(path), $"The public corpus image {relativePath} is missing.");
            Require(ModelTestSupport.Sha256(File.ReadAllBytes(path)) == image.GetProperty("sha256").GetString(), $"The public corpus image {relativePath} changed; the references were made from other bytes.");
        }

        var pictures = 0;
        foreach (var model in root.GetProperty("models").EnumerateObject())
        {
            var size = model.Value.GetProperty("size").GetInt32();
            foreach (var image in model.Value.GetProperty("images").EnumerateArray())
            {
                var relativePath = image.GetProperty("path").GetString()!;
                var squeezed = ModelImageInput.Resize(Decode(Path.Combine(testData, relativePath)), size, size);
                Require(squeezed.Width == size && squeezed.Height == size, "The squeeze must give the model's square input.");
                Require(ModelTestSupport.Sha256(squeezed.Data) == image.GetProperty("pixelsSha256").GetString(), $"The {size} px input of {relativePath} must match the reference pixels exactly.");
                Require(ReferenceEquals(ModelImageInput.Resize(squeezed, size, size), squeezed), "A picture of the input size must not be resampled again.");
                pictures++;
            }
        }

        output.WriteLine($"{pictures} squeezed inputs equal the reference pixels.");
    }

    /// <summary>Decodes a picture to 8-bit RGB with libvips, as Minnex Photos does: alpha dropped, grey repeated.</summary>
    internal static RgbPixels Decode(string path)
    {
        using var image = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        var owned = new List<Image>();
        try
        {
            var current = image;
            if (current.Interpretation == Enums.Interpretation.Cmyk)
            {
                current = Own(owned, current.Colourspace(Enums.Interpretation.Srgb));
            }

            if (current.Format == Enums.BandFormat.Ushort)
            {
                current = Own(owned, current.Cast(Enums.BandFormat.Uchar, shift: true));
            }
            else if (current.Format != Enums.BandFormat.Uchar)
            {
                current = Own(owned, current.Colourspace(Enums.Interpretation.Srgb));
                current = Own(owned, current.Cast(Enums.BandFormat.Uchar));
            }

            if (current.Bands is 1 or 2)
            {
                var grey = current.Bands == 1 ? current : Own(owned, current.ExtractBand(0));
                current = Own(owned, grey.Bandjoin(grey, grey));
            }
            else if (current.Bands > 3)
            {
                current = Own(owned, current.ExtractBand(0, n: 3));
            }

            return new RgbPixels(current.Width, current.Height, current.WriteToMemory<byte>());
        }
        finally
        {
            foreach (var intermediate in owned)
            {
                intermediate.Dispose();
            }
        }

        static Image Own(List<Image> owned, Image image)
        {
            owned.Add(image);
            return image;
        }
    }

    private void TokenizerMatchesTheReference(ModelRegistry registry, JsonElement references)
    {
        var tokenizer = SiglipModel.Load(registry.Verify(ModelCatalog.SiglipBaseId)).Tokenizer;
        Require(tokenizer.PaddedLength == 64 && tokenizer.PadId == 0 && tokenizer.VocabularySize == 256_000, "The SigLIP 2 tokenizer pads to 64 tokens with id 0 over 256,000 tokens.");
        var count = 0;
        foreach (var reference in references.GetProperty("tokenizer").EnumerateArray())
        {
            var text = reference.GetProperty("text").GetString()!;
            var expected = reference.GetProperty("ids").EnumerateArray().Select(id => id.GetInt32()).ToArray();
            var expectedCut = reference.GetProperty("truncated64").EnumerateArray().Select(id => id.GetInt32()).ToArray();
            var ids = tokenizer.Encode(text);
            var cut = tokenizer.Encode(text, 64);
            Require(TrimPadding(ids).SequenceEqual(expected), $"The token ids of {JsonSerializer.Serialize(text)} must match the reference: {string.Join(' ', TrimPadding(ids))} against {string.Join(' ', expected)}.");
            Require(TrimPadding(cut).SequenceEqual(expectedCut) && cut.Length == 64, $"The cut token ids of {JsonSerializer.Serialize(text)} must match the reference and fill 64 places.");
            count++;
        }

        output.WriteLine($"SigLIP 2 tokenizer: {count} of {count} texts give the reference ids.");
    }

    private async Task ImageEmbeddingsMatchTheReference(ModelRuntime runtime, SiglipModel model, JsonElement references, string testData)
    {
        var expected = references.GetProperty("models").GetProperty(model.Id).GetProperty("images").EnumerateArray().ToArray();
        var encoder = new SiglipImageEncoder(runtime, model);
        var paths = expected.Select(image => Path.Combine(testData, image.GetProperty("path").GetString()!)).ToList();
        paths.Add(Path.Combine(testData, "no-such-picture.jpg"));
        var embeddings = await encoder.EmbedFilesAsync(paths, Decode, Stage);
        var lowest = 1.0;
        for (var index = 0; index < expected.Length; index++)
        {
            var vector = embeddings[index].Vector;
            Require(vector is not null && vector.Length == model.Dimension, $"{model.Id} must embed {paths[index]} in {model.Dimension} values: {embeddings[index].Error}");
            Require(Math.Abs(Math.Sqrt(vector!.Sum(value => (double)value * value)) - 1.0) < 1e-4, "Image embeddings must be L2-normalized.");
            var cosine = EmbeddingVectors.Cosine(vector, Float16Vector(expected[index].GetProperty("embedding").GetString()!));
            lowest = Math.Min(lowest, cosine);
            Require(cosine >= MinimumCosine, $"{model.Id} on {runtime.DeviceFor(model.VisionModelPath).Key}: the embedding of {expected[index].GetProperty("path").GetString()} has cosine {cosine:F6} with the reference.");
        }

        Require(embeddings[^1].Vector is null && embeddings[^1].Error!.Contains("could not be decoded", StringComparison.Ordinal), "A picture that cannot be read must get an error, not an embedding, and must not fail the batch.");
        output.WriteLine($"{model.Id} images on {runtime.DeviceFor(model.VisionModelPath).Key}: {expected.Length} pictures, lowest cosine with the reference {lowest:F6}; a missing file gets an error.");
    }

    private async Task TextEmbeddingsMatchTheReference(ModelRuntime runtime, SiglipModel model, JsonElement references, bool onCpu)
    {
        var expected = references.GetProperty("models").GetProperty(model.Id).GetProperty("texts").EnumerateArray().ToArray();
        var encoder = new SiglipTextEncoder(runtime, model);
        var vectors = await encoder.EmbedAsync(expected.Select(text => text.GetProperty("text").GetString()!).ToArray(), ModelWorkPriority.Interactive("reference"), onCpu: onCpu);
        var device = onCpu ? ModelDevice.Cpu.Key : runtime.DeviceFor(model.TextModelPath).Key;
        var lowest = 1.0;
        for (var index = 0; index < expected.Length; index++)
        {
            var cosine = EmbeddingVectors.Cosine(vectors[index], Float16Vector(expected[index].GetProperty("embedding").GetString()!));
            lowest = Math.Min(lowest, cosine);
            Require(cosine >= MinimumCosine, $"{model.Id} on {device}: the embedding of {JsonSerializer.Serialize(expected[index].GetProperty("text").GetString())} has cosine {cosine:F6} with the reference.");
        }

        output.WriteLine($"{model.Id} texts on {device}: {expected.Length} texts, lowest cosine with the reference {lowest:F6}.");
    }

    /// <summary>Text and image together name what public pictures show: each picture matches its own caption best.</summary>
    private async Task CaptionsNameWhatThePicturesShow(ModelRuntime runtime, SiglipModel model, JsonElement references, string testData)
    {
        var captions = new[] { "a living room", "a stop sign", "a clock tower", "a woman singing into a microphone", "a swimming pool" };
        var pictures = references.GetProperty("images").EnumerateArray().Select(image => Path.Combine(testData, image.GetProperty("path").GetString()!)).ToArray();
        var prompts = await new SiglipTextEncoder(runtime, model).EmbedAsync(captions.Select(caption => $"this is a photo of {caption}.").ToArray(), ModelWorkPriority.Interactive("reference"));
        var images = await new SiglipImageEncoder(runtime, model).EmbedFilesAsync(pictures, Decode, Stage);
        for (var index = 0; index < pictures.Length; index++)
        {
            var probabilities = prompts.Select(prompt => 1.0 / (1.0 + Math.Exp(-(model.LogitScale * EmbeddingVectors.Cosine(images[index].Vector!, prompt) + model.LogitBias)))).ToArray();
            var best = Array.IndexOf(probabilities, probabilities.Max());
            Require(best == index, $"{model.Id}: {Path.GetFileName(pictures[index])} must match \"{captions[index]}\" best; it matched \"{captions[best]}\" ({string.Join(", ", probabilities.Select(p => p.ToString("F4")))}).");
        }

        var (scale, bias) = model.Id == ModelCatalog.SiglipBaseId ? (112.67, -16.77) : (109.86, -15.93);
        Require(Math.Abs(model.LogitScale - scale) < 0.01 && Math.Abs(model.LogitBias - bias) < 0.01, $"{model.Id} must carry its logit scale and bias in the catalog; got {model.LogitScale} and {model.LogitBias}.");
        output.WriteLine($"{model.Id}: each of {pictures.Length} pictures matches its own caption best.");
    }

    private async Task SensitivityScoresMatchTheReference(ModelRuntime runtime, JsonElement references, string testData)
    {
        if (runtime.Registry.Status(ModelCatalog.SensitivityDetectorId).State == ModelInstallState.NotInstalled)
        {
            output.WriteLine($"{ModelCatalog.SensitivityDetectorId}: not installed; the sensitivity check is not compared.");
            return;
        }

        var detector = SensitivityDetector.Load(runtime, runtime.Registry.Verify(ModelCatalog.SensitivityDetectorId));
        var expected = references.GetProperty("sensitivity").EnumerateArray().ToArray();
        var readings = await detector.ReadFilesAsync(expected.Select(row => Path.Combine(testData, row.GetProperty("path").GetString()!)).ToArray(), Decode, ModelWorkPriority.Background("sensitivity_check", 12));
        var largest = 0.0;
        for (var index = 0; index < expected.Length; index++)
        {
            Require(readings[index].Score is not null, $"The sensitivity check must read {expected[index].GetProperty("path").GetString()}: {readings[index].Error}");
            var score = readings[index].Score!.Value;
            var reference = expected[index].GetProperty("probability").GetDouble();
            largest = Math.Max(largest, Math.Abs(score - reference));
            Require(Math.Abs(score - reference) <= MaximumScoreDifference, $"The sensitivity score of {expected[index].GetProperty("path").GetString()} is {score:F6}; the reference is {reference:F6}.");
        }

        output.WriteLine($"Sensitivity check on {runtime.DeviceFor(detector.Model.PathOf(ModelFileRole.Model)).Key}: {expected.Length} pictures, largest difference from the reference {largest:E2}.");
    }

    private static void Require(bool condition, string message) => ModelTestSupport.Require(condition, message);

    private static float[] Float16Vector(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var vector = new float[bytes.Length / 2];
        for (var index = 0; index < vector.Length; index++)
        {
            vector[index] = (float)BitConverter.ToHalf(bytes, index * 2);
        }

        return vector;
    }

    private static int[] TrimPadding(int[] ids)
    {
        var length = ids.Length;
        while (length > 0 && ids[length - 1] == 0)
        {
            length--;
        }

        return ids[..length];
    }
}
