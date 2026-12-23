using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The minnex.pack/1 manifests: the fixtures of the packs contract (copied from minnex.core contracts/fixtures/packs on
/// branch w1/contracts, 5dc34de) read and write back without loss, the digest is the contract's, and every manifest
/// of the catalog follows the contract.
/// </summary>
public sealed class PackManifestTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "packs", name);

    [Theory]
    [InlineData("pack-e5-small.json")]
    [InlineData("pack-minnex-made.json")]
    public void ContractFixturesReadAndWriteBackWithoutLoss(string name)
    {
        var json = File.ReadAllBytes(Fixture(name));
        var manifest = PackManifest.Read(json);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(manifest.Write())), $"{name} must write back as it was read.");
    }

    [Fact]
    public void TheDigestAndFolderAreTheContracts()
    {
        var manifest = PackManifest.Read(File.ReadAllBytes(Fixture("pack-e5-small.json")));
        using var store = JsonDocument.Parse(File.ReadAllBytes(Fixture("store.json")));
        var entry = store.RootElement.GetProperty("packs").GetProperty(manifest.Id);
        Assert.Equal(entry.GetProperty("digest").GetString(), manifest.Digest);
        Assert.Equal(entry.GetProperty("folder").GetString(), manifest.Folder);
    }

    [Theory]
    [InlineData("format", "\"minnex.pack/2\"")]
    [InlineData("id", "\"Not An Id\"")]
    [InlineData("id", "\"location\"")]
    [InlineData("version", "\"-1\"")]
    [InlineData("kind", "\"weights\"")]
    [InlineData("engine", "\"tensorflow\"")]
    [InlineData("origin", "\"minnex\"")]
    [InlineData("capabilities", "[\"Embed Text\"]")]
    [InlineData("files", "[]")]
    [InlineData("extra", "1")]
    public void AManifestThatBreaksTheSchemaIsRefused(string field, string value)
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        json[field] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(json)));
    }

    [Theory]
    [InlineData("path", "\"../LICENSE\"")]
    [InlineData("path", "\"/LICENSE\"")]
    [InlineData("path", "\"onnx\\\\model.onnx\"")]
    [InlineData("path", "\"C:/Users/someone/victim.txt\"")]
    [InlineData("path", "\"c:victim.txt\"")]
    [InlineData("path", "\"onnx/model.onnx:stream\"")]
    [InlineData("path", "\"//server/share/x\"")]
    [InlineData("path", "\"onnx//model.onnx\"")]
    [InlineData("path", "\"onnx/CON.txt\"")]
    [InlineData("path", "\"onnx/lpt1\"")]
    [InlineData("path", "\"onnx/model.onnx.\"")]
    [InlineData("path", "\"onnx/model.onnx \"")]
    [InlineData("path", "\"onnx/mo?del.onnx\"")]
    [InlineData("sha256", "\"ABC\"")]
    [InlineData("url", "\"http://huggingface.co/intfloat/multilingual-e5-small/resolve/bbefb2844c2f51f8472aa61ca319ae929be9daf0/LICENSE\"")]
    [InlineData("url", "\"https://huggingface.co/intfloat/multilingual-e5-small/resolve/main/LICENSE\"")]
    public void AFileThatBreaksTheSchemaIsRefused(string field, string value)
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        json["files"]![0]![field] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(json)));
    }

    [Theory]
    [InlineData("parts", "[\"not a uri\", null]")]
    [InlineData("parts", "[null, null]")]
    [InlineData("parts", "[{ \"url\": \"not a uri\", \"bytes\": 1, \"sha256\": \"" + Sha + "\" }, { \"url\": \"also not\", \"bytes\": 1, \"sha256\": \"" + Sha + "\" }]")]
    [InlineData("url", "\"not a uri\"")]
    [InlineData("url", "\"https://hf.co/intfloat/multilingual-e5-small/resolve/main/LICENSE\"")]
    public void AMalformedFileOrPartIsRefusedAsInvalidData(string field, string value)
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        json["files"]![0]![field] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(json)));
    }

    [Theory]
    [InlineData("files", "bytes")]
    [InlineData("files", "sha256")]
    [InlineData("files", "url")]
    [InlineData("license", "attribution")]
    [InlineData("license", "limits")]
    [InlineData("source", "revision")]
    [InlineData(null, "title")]
    [InlineData(null, "source")]
    public void AManifestWithoutAPropertyTheSchemaRequiresIsRefused(string? parent, string property)
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        var owner = parent switch
        {
            null => json,
            "files" => json["files"]![0]!.AsObject(),
            _ => json[parent]!.AsObject(),
        };
        Assert.True(owner.Remove(property), $"the fixture has {property}");
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(json)));
    }

    [Fact]
    public void NamesAreCaseSensitiveAndNumbersAreNotStrings()
    {
        var renamed = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        var id = renamed["id"]!.DeepClone();
        renamed.Remove("id");
        renamed["ID"] = id;
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(renamed)));

        var quoted = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        quoted["files"]![0]!["bytes"] = quoted["files"]![0]!["bytes"]!.ToString();
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(quoted)));
    }

    [Fact]
    public void ALicenseThatNeedsAcceptanceNamesItsFile()
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Fixture("pack-e5-small.json")))!.AsObject();
        json["license"]!["acceptance"] = "required";
        json["license"]!.AsObject().Remove("file");
        Assert.Throws<InvalidDataException>(() => PackManifest.Read(JsonSerializer.SerializeToUtf8Bytes(json)));
    }

    [Fact]
    public void EveryManifestOfTheCatalogIsAModelOfTheCatalog()
    {
        var ids = ModelCatalog.Models.Select(model => model.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(ids, ModelCatalog.EmbeddedPackIds.Where(id => ModelCatalog.Embedded(id).Kind == "model"));
        foreach (var model in ModelCatalog.Models)
        {
            var pack = model.Pack!;
            Assert.Equal(PackManifest.FormatName, pack.Format);
            Assert.Equal("model", pack.Kind);
            Assert.Equal("onnx", pack.Engine);
            // CalorieK, CopyNCE, and the Minnex Face Age v2 packs are built by Minnex; every other pack comes unchanged from its publisher.
            Assert.Equal(
                model.Id is ModelCatalog.CalorieKId or ModelCatalog.CopyNceId or ModelCatalog.FaceAgeHeadId or ModelCatalog.FaceAgeVisionId
                    ? "minnex"
                    : "upstream",
                pack.Origin);
            Assert.Equal(pack.Origin == "minnex", pack.DerivedFrom is not null);
            var isFirstPartyNonCommercial = model.Id is ModelCatalog.FaceAgeHeadId or ModelCatalog.FaceAgeVisionId;
            Assert.Equal(isFirstPartyNonCommercial ? "restricted" : "allowed", pack.License.Commercial);
            Assert.Equal("none", pack.License.Acceptance);
            Assert.False(string.IsNullOrWhiteSpace(pack.License.Attribution), $"{pack.Id} needs a credit line.");
            if (isFirstPartyNonCommercial)
            {
                Assert.Equal("CC-BY-NC-4.0", pack.License.Spdx);
                Assert.Equal("https://creativecommons.org/licenses/by-nc/4.0/", pack.License.Url);
            }
            else
            {
                Assert.Contains(pack.License.Spdx, new[] { "Apache-2.0", "MIT" });
            }
            Assert.NotEmpty(pack.Capabilities);
            Assert.All(pack.Files, file => Assert.False(string.IsNullOrEmpty(file.Role), $"{pack.Id}/{file.Path} needs a role."));
            Assert.Equal(pack.Folder, model.Folder);
            Assert.Equal(pack.TotalBytes, model.TotalBytes);
        }
    }

    [Fact]
    public void TheCatalogHasNoCopyThatNoCodeLoadsAndNoDirectMlVariant()
    {
        foreach (var model in ModelCatalog.Models)
        {
            Assert.DoesNotContain("directml", model.Id, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fp16", model.Id, StringComparison.OrdinalIgnoreCase);
            Assert.All(model.Files, file => Assert.DoesNotContain("dml", file.RelativePath, StringComparison.OrdinalIgnoreCase));
            if (model.Id == ModelCatalog.FaceAgeVisionId)
            {
                // Minnex Face Age Vision v2 ships only its single weight-compressed FP16 ONNX model file.
                var single = Assert.Single(model.Files);
                Assert.Equal(ModelFileRole.Model, single.Role);
                Assert.Equal("age-vision-v2-fp16.onnx", single.RelativePath);
            }
            else
            {
                Assert.All(model.Files, file => Assert.DoesNotContain("fp16", file.RelativePath, StringComparison.OrdinalIgnoreCase));
            }
        }

        Assert.Single(ModelCatalog.Models, model => model.Kind == ModelKind.SensitivityDetector);
        Assert.Equal(2, ModelCatalog.Models.Count(model => model.Kind == ModelKind.FaceEmbedder));
        Assert.Single(ModelCatalog.Models, model => model.Kind == ModelKind.FaceAgeHead);
        Assert.Single(ModelCatalog.Models, model => model.Kind == ModelKind.FaceAgeVision);
    }

    [Fact]
    public void FaceAgeV2PacksArePinnedSingleModelManifestsWithGpuCheckProfile()
    {
        var head = ModelCatalog.Find(ModelCatalog.FaceAgeHeadId);
        Assert.Equal(ModelKind.FaceAgeHead, head.Kind);
        Assert.Equal("2.0.0-minnex.1", head.Version);
        Assert.Equal("minnex", head.Pack!.Origin);
        Assert.Equal(["face.age", "face.age.pediatric"], head.Pack.Capabilities);
        Assert.Equal("minnex-face-age-head-v2-2.0.0-minnex.1", head.Revision);
        Assert.Equal("CC-BY-NC-4.0", head.Pack.License.Spdx);
        Assert.Equal("https://creativecommons.org/licenses/by-nc/4.0/", head.Pack.License.Url);
        Assert.Equal("restricted", head.Pack.License.Commercial);
        Assert.Equal("none", head.Pack.License.Acceptance);
        Assert.Equal("Apache-2.0", head.Pack.DerivedFrom?.License);
        Assert.Equal(["cpu"], head.Pack.Hardware?.Providers);
        Assert.NotNull(head.Pack.DerivedFrom?.TrainingData);
        Assert.NotEmpty(head.Pack.DerivedFrom!.TrainingData!);
        Assert.NotEmpty(head.Pack.License.Limits);
        var headFile = Assert.Single(head.Files);
        Assert.Equal(ModelFileRole.Model, headFile.Role);
        Assert.Equal("age-head-v2.onnx", headFile.RelativePath);
        Assert.Equal(2856734L, headFile.ByteSize);
        Assert.Equal("d48f515d204f73bfae7873a83273d9e8bb035c73f451040d8463d04a99cc2b7b", headFile.Sha256);
        Assert.Equal(headFile, head.File(ModelFileRole.Model));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(head.Pack.Write()), JsonNode.Parse(PackManifest.Read(System.Text.Encoding.UTF8.GetBytes(head.Pack.Write())).Write())));

        var vision = ModelCatalog.Find(ModelCatalog.FaceAgeVisionId);
        Assert.Equal(ModelKind.FaceAgeVision, vision.Kind);
        Assert.Equal("2.0.0-minnex.1", vision.Version);
        Assert.Equal(224, vision.InputSize);
        Assert.Equal("minnex", vision.Pack!.Origin);
        Assert.Equal(["face.age", "face.age.pediatric"], vision.Pack.Capabilities);
        Assert.Equal("minnex-face-age-vision-v2-2.0.0-minnex.1", vision.Revision);
        Assert.Equal("CC-BY-NC-4.0", vision.Pack.License.Spdx);
        Assert.Equal("https://creativecommons.org/licenses/by-nc/4.0/", vision.Pack.License.Url);
        Assert.Equal("restricted", vision.Pack.License.Commercial);
        Assert.Equal("none", vision.Pack.License.Acceptance);
        Assert.Equal("Apache-2.0", vision.Pack.DerivedFrom?.License);
        Assert.Equal(["coreml", "cpu", "webgpu"], vision.Pack.Hardware?.Providers);
        Assert.NotNull(vision.Pack.DerivedFrom?.TrainingData);
        Assert.NotEmpty(vision.Pack.DerivedFrom!.TrainingData!);
        Assert.NotEmpty(vision.Pack.License.Limits);
        var visionFile = Assert.Single(vision.Files);
        Assert.Equal(ModelFileRole.Model, visionFile.Role);
        Assert.Equal("age-vision-v2-fp16.onnx", visionFile.RelativePath);
        Assert.Equal(175654842L, visionFile.ByteSize);
        Assert.Equal("e8d0edf9f87e411a97b2f583173c7b011f085d461048a5da93afe43e40c08920", visionFile.Sha256);
        Assert.Equal(visionFile, vision.File(ModelFileRole.Model));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(vision.Pack.Write()), JsonNode.Parse(PackManifest.Read(System.Text.Encoding.UTF8.GetBytes(vision.Pack.Write())).Write())));

        var profile = GpuCheckProfile.For(vision);
        Assert.Equal(new GpuCheckProfile(0f, 1f, 224, 64, 0.999, 1e-2), profile);
    }

    [Fact]
    public void TheSensitivityCheckIsNamedForWhatItDoes()
    {
        var model = ModelCatalog.Find(ModelCatalog.SensitivityDetectorId);
        Assert.Equal(ModelKind.SensitivityDetector, model.Kind);
        Assert.Equal(["sensitivity.check"], model.Pack!.Capabilities);
        foreach (var word in new[] { "nudity", "nsfw" })
        {
            Assert.DoesNotContain(word, model.Id, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(word, model.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(word, model.Pack.License.Attribution!, StringComparison.OrdinalIgnoreCase);
            Assert.All(model.Files, file => Assert.DoesNotContain(word, file.RelativePath, StringComparison.OrdinalIgnoreCase));
        }
    }
}
