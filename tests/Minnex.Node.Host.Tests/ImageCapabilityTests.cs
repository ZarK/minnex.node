using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Runtime;
using Microsoft.Extensions.DependencyInjection;
using NetVips;

namespace Minnex.Node.Host.Tests;

/// <summary>The image inputs of /v1/run and what the ONNX engine says of its capabilities, without loading a model.</summary>
public class ImageCapabilityTests
{
    static byte[] Jpeg(int width, int height, int? orientation = null)
    {
        using var black = Image.Black(width, height, bands: 3);
        using var image = orientation is { } value ? black.Mutate(m => m.Set(GValue.GIntType, "orientation", value)) : black.Copy();
        return image.JpegsaveBuffer();
    }

    static JsonObject Input(params JsonNode[] images) => new() { ["images"] = new JsonArray(images) };

    static JsonObject Inline(byte[] file, string mediaType = "image/jpeg") =>
        new() { ["base64"] = Convert.ToBase64String(file), ["mediaType"] = mediaType };

    [Fact]
    public void Read_gives_the_bytes_of_inline_images()
    {
        var file = Jpeg(16, 16);
        var files = ImageInputs.Read(Input(Inline(file), Inline(file)), 8);
        Assert.Equal(2, files.Count);
        Assert.Equal(file, files[1]);
    }

    [Fact]
    public void Read_refuses_what_the_contract_does_not_allow()
    {
        var file = Jpeg(16, 16);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(null, 8)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(), 8)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(Inline(file), Inline(file)), 1)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(new JsonObject { ["upload"] = "up_1" }), 8)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(Inline(file, "image/gif")), 8)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(new JsonObject { ["base64"] = "***", ["mediaType"] = "image/jpeg" }), 8)).Code);
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(Inline("not a picture"u8.ToArray())), 8)).Code);
        var large = Assert.Throws<NodeFailure>(() => ImageInputs.Read(Input(Inline(new byte[ImageInputs.MaxBytes + 1])), 8));
        Assert.Equal(413, large.Status);
        Assert.Equal("too_large", large.Code);
    }

    [Fact]
    public void Decode_keeps_a_small_picture_and_shrinks_a_large_one()
    {
        var small = ImageInputs.Decode(Jpeg(64, 32), 128);
        Assert.Equal((64, 32, 1.0), (small.Width, small.Height, small.Scale));
        Assert.Equal(64 * 32 * 3, small.Rgb.Length);

        var large = ImageInputs.Decode(Jpeg(400, 200), 100);
        Assert.Equal((100, 50, 4.0, 400), (large.Width, large.Height, large.Scale, large.OriginalLongEdge));
    }

    [Fact]
    public void Decode_turns_a_picture_upright()
    {
        // Orientation 6: the camera was turned, so the upright picture is taller than wide.
        var picture = ImageInputs.Decode(Jpeg(64, 32, orientation: 6), 128);
        Assert.Equal((32, 64), (picture.Width, picture.Height));
    }

    [Fact]
    public void Decode_refuses_a_broken_file()
    {
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => ImageInputs.Decode("not a picture"u8.ToArray(), 64)).Code);
    }

    [Fact]
    public void The_engine_names_every_model_of_a_capability()
    {
        using var node = TestNodeEngine();
        var ocr = node.Model(ModelCatalog.TextDetectorId, "ocr")!;
        Assert.Equal([ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId], ocr.With!.Select(m => m.Id));
        var faces = node.Model(ModelCatalog.YunetFaceDetectorId, "faces")!;
        Assert.Equal(ModelCatalog.AuraFaceId, Assert.Single(faces.With!).Id);
        Assert.Null(node.Model(ModelCatalog.AuraFaceId, "faces"));
        Assert.Null(node.Model(ModelCatalog.SiglipBaseId, "ocr"));
        Assert.Equal(ModelCatalog.SiglipBaseId, node.DefaultModel("image.tags"));
    }

    [Fact]
    public void The_engine_checks_the_fields_of_a_call()
    {
        using var engine = TestNodeEngine();
        var file = Inline(Jpeg(16, 16));
        Assert.Equal(1, engine.Items("faces", Input(file.DeepClone())));
        var withLabels = Input(file.DeepClone());
        withLabels["labels"] = new JsonArray("a dog");
        Assert.Equal(1, engine.Items("image.tags", withLabels));
        var noLabels = Input(file.DeepClone());
        noLabels["labels"] = new JsonArray();
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => engine.Items("image.tags", noLabels)).Code);
        var extra = Input(file.DeepClone());
        extra["labels"] = new JsonArray("a dog");
        Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => engine.Items("ocr", extra)).Code);
    }

    [Fact]
    public async Task A_missing_pack_of_a_capability_is_named()
    {
        await using var node = await TestNode.Start(paths => OperatingSystem.IsWindows()
            ? new Transports.NamedPipeTransport(Transports.NamedPipeTransport.NewPipeName())
            : new Transports.UnixSocketTransport(Transports.UnixSocketTransport.NewPath(paths.State)));
        using var client = node.Client();
        var capabilities = JsonNode.Parse(await client.GetStringAsync("/v1/capabilities"));
        var ocr = capabilities!["items"]!.AsArray().First(c => (string?)c!["name"] == "ocr")!;
        Assert.Equal("needs-pack", (string?)ocr["state"]);
        Assert.Contains(ModelCatalog.TextDetectorId, (string?)ocr["reason"]);
        Assert.Equal("run", (string?)ocr["call"]);
    }

    [Fact]
    public async Task Two_capabilities_of_one_model_keep_their_own_answers_in_a_batch()
    {
        var engine = new SharedModelEngine();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);

        var vectors = client.PostAsJsonAsync("/v1/run", Call("vectors", "one"));
        var tags = client.PostAsJsonAsync("/v1/run", Call("tags", "two"));
        Assert.Equal("embed.image", (string?)(await Result(await vectors))["result"]!["capability"]);
        Assert.Equal("image.tags", (string?)(await Result(await tags))["result"]!["capability"]);
        Assert.Equal(["embed.image", "image.tags"], engine.Runs.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_bad_file_fails_only_its_own_call()
    {
        var engine = new SharedModelEngine();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);

        var good = client.PostAsJsonAsync("/v1/run", Call("tags", "one"));
        var bad = client.PostAsJsonAsync("/v1/run", Call("tags", "bad"));
        Assert.Equal(HttpStatusCode.OK, (await good).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await bad).StatusCode);
    }

    [Fact]
    public async Task A_pin_may_name_any_model_of_the_capability()
    {
        var engine = new SharedModelEngine();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);

        var other = new string('b', 64);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/v1/run", Call("tags", "one", new { id = "shared-other", sha256 = other }))).StatusCode);
        var changed = await client.PostAsJsonAsync("/v1/run", Call("tags", "one", new { id = "shared-other", sha256 = new string('c', 64) }));
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
    }

    /// <summary>The input of a call becomes unreachable when the call ends, so an ended item holds no pictures.</summary>
    [Fact]
    public async Task An_ended_item_keeps_no_input()
    {
        await using var node = await Start(new SharedModelEngine());
        using var client = node.Client();
        await Register(client);
        var response = await client.PostAsJsonAsync("/v1/jobs", new { app = "proof", function = "proof.tags", input = new { name = "one" } });
        var id = (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["job"]!["id"];
        var broker = node.App.Services.GetRequiredService<NodeBroker>();
        WorkItem? item = null;
        for (var tries = 0; tries < 200 && item?.Ended != true; tries++)
        {
            await Task.Delay(25);
            item = broker.Scheduler.Get(id!);
        }
        Assert.True(item!.Ended);
        Assert.Null(item.Spec.Input);
    }

    static object Call(string function, string name, object? model = null) =>
        new { app = "proof", function = $"proof.{function}", input = new { name }, model };

    static async Task<JsonNode> Result(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    static Task<TestNode> Start(SharedModelEngine engine) =>
        TestNode.Start(paths => OperatingSystem.IsWindows()
                ? new Transports.NamedPipeTransport(Transports.NamedPipeTransport.NewPipeName())
                : new Transports.UnixSocketTransport(Transports.UnixSocketTransport.NewPath(paths.State)),
            native: engine, settings: s => s with { Scheduler = new JsonObject { ["coldStartGatherSeconds"] = 0.5 } });

    static async Task Register(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "proof",
            version = "1.0.0",
            functions = new[]
            {
                new { name = "vectors", capabilities = new[] { "embed.image" }, lane = "background", runsIn = "node", required = false, packs = new[] { "shared" } },
                new { name = "tags", capabilities = new[] { "image.tags" }, lane = "background", runsIn = "node", required = false, packs = new[] { "shared" } },
            },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Two capabilities on one model, with a second model, as SigLIP 2 and the face models run.</summary>
    sealed class SharedModelEngine : INativeEngine
    {
        public readonly ConcurrentQueue<string> Runs = new();

        public bool Serves(string capability) => capability is "embed.image" or "image.tags";

        public NativeModel? Model(string modelId, string capability) => modelId == "shared"
            ? new NativeModel("shared", "1", new string('a', 64), 1_000, capability, [new NativeModel("shared-other", "1", new string('b', 64), 1_000, capability)])
            : null;

        public string? DefaultModel(string capability) => "shared";

        public string PackState(string modelId) => "installed";

        public string DeviceFor(string modelId) => "gpu:0";

        public int Items(string capability, JsonObject? input) => 1;

        public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct)
        {
            Runs.Enqueue(capability);
            if (inputs.Any(input => (string?)input["name"] == "bad")) throw NodeFailure.Invalid("The image could not be decoded.");
            return Task.FromResult(inputs.Select(_ => (JsonNode?)new JsonObject { ["capability"] = capability }).ToArray());
        }
    }

    static OnnxEngine TestNodeEngine()
    {
        var root = Path.Combine(Path.GetTempPath(), "minnex-node-tests", Path.GetRandomFileName());
        return new OnnxEngine(new Packs.PackStore(root, [], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null));
    }
}
