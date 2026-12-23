using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Runtime;
using Microsoft.Extensions.DependencyInjection;
using NetVips;

namespace Minnex.Node.Host.Tests;

/// <summary>food.recognize through the scheduler, with the local models faked and a test server as the reader.</summary>
public class FoodRecognitionTests
{
    const string Reading = """{"items":[{"name":"Pasta","grams":300,"kcal":450,"protein_g":15,"carbohydrate_g":80,"fat_g":8}],"total":{"kcal":450,"protein_g":15,"carbohydrate_g":80,"fat_g":8}}""";

    static readonly FoodBlend Fitted = new("fitted-test", new Dictionary<string, NutrientBlend>
    {
        ["kcal"] = new(0.1, 0.6, 6.0, 0.3, 6.5, -0.2, 0.3),
        ["protein"] = new(0, 1, 0, 0, 0, -0.5, 0.5),
        ["carbs"] = new(0, 1, 0, 0, 0, -0.5, 0.5),
        ["fat"] = new(0, 1, 0, 0, 0, -0.5, 0.5),
    });

    [Fact]
    public void Parse_reads_an_answer_also_inside_other_text()
    {
        var reading = FoodRecognizer.Parse($"Here it is:\n```json\n{Reading}\n```");
        Assert.NotNull(reading);
        Assert.Equal(("Pasta", 300.0), Assert.Single(reading.Items));
        Assert.Equal((450.0, 15.0, 80.0, 8.0), (reading.Kcal, reading.Protein, reading.Carbs, reading.Fat));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("I see a plate.")]
    [InlineData("{broken")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[],"total":{"kcal":"many","protein_g":1,"carbohydrate_g":1,"fat_g":1}}""")]
    [InlineData("""{"items":[],"total":{"kcal":-5,"protein_g":1,"carbohydrate_g":1,"fat_g":1}}""")]
    public void Parse_refuses_what_is_no_reading(string? answer) => Assert.Null(FoodRecognizer.Parse(answer));

    [Fact]
    public void Parse_leaves_out_items_that_are_not_objects()
    {
        var reading = FoodRecognizer.Parse("""{"items":[1,{"name":"Soup","grams":200}],"total":{"kcal":100,"protein_g":1,"carbohydrate_g":1,"fat_g":1}}""");
        Assert.Equal(("Soup", 200.0), Assert.Single(reading!.Items));
    }

    [Fact]
    public void The_blend_combines_both_estimates_in_log_space_and_gives_a_range()
    {
        var reading = new FoodRecognizer.Reading([("Pasta", 300)], 450, 15, 80, 8);
        var result = FoodRecognizer.Result(new FoodCheck(0.9, 0), reading, new FoodEstimate(700, 400, 20, 90, 12), Fitted);
        var mean = 0.1 + 0.6 * (Math.Log(451) - 6.0) + 0.3 * (Math.Log(701) - 6.5);
        var kcal = result["nutrients"]!["kcal"]!;
        Assert.Equal(Math.Round(Math.Exp(mean) - 1, 1), (double)kcal["value"]!, 1);
        Assert.Equal(Math.Round(Math.Exp(mean - 0.2) - 1, 1), (double)kcal["low"]!, 1);
        Assert.Equal(Math.Round(Math.Exp(mean + 0.3) - 1, 1), (double)kcal["high"]!, 1);
        Assert.Equal("fitted-test", (string?)result["blend"]);
        var grams = result["items"]![0]!["grams"]!;
        Assert.Equal(300, (double)grams["value"]!);
        Assert.True((double)grams["low"]! < 300 && (double)grams["high"]! > 300);
    }

    [Fact]
    public void The_shipped_blend_is_learned_and_gives_each_value_in_its_range()
    {
        Assert.StartsWith("fitted-", FoodBlend.Default.Id);
        var reading = new FoodRecognizer.Reading([], 450, 15, 80, 8);
        var nutrients = FoodRecognizer.Result(new FoodCheck(0.9, 0), reading, new FoodEstimate(700, 400, 20, 90, 12), FoodBlend.Default)["nutrients"]!;
        foreach (var nutrient in new[] { "kcal", "protein", "fat", "carbs" })
        {
            var estimate = nutrients[nutrient]!;
            Assert.True((double)estimate["low"]! < (double)estimate["value"]! && (double)estimate["value"]! < (double)estimate["high"]!, nutrient);
        }
        Assert.InRange((double)nutrients["kcal"]!["value"]!, 225, 700);
    }

    [Fact]
    public async Task Without_a_route_the_food_check_runs_and_reading_is_off()
    {
        var engine = new FoodEngine { Score = 0.9 };
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);

        var job = await Finished(client, await Submit(client));
        Assert.Equal("succeeded", (string?)job["state"]);
        Assert.True((bool)job["result"]!["food"]!);
        Assert.Equal("off", (string?)job["result"]!["reading"]);
        Assert.Null(job["result"]!["nutrients"]);
        Assert.Equal(["food-check"], job["record"]!["models"]!.AsArray().Select(m => (string?)m!["id"]));
    }

    [Fact]
    public async Task A_url_route_reads_the_best_photo_and_blends()
    {
        var engine = new FoodEngine { Score = 0.9, Best = 1 };
        await using var backend = new FakeBackend { ChatContent = Reading };
        await backend.Start();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var job = await Finished(client, await Submit(client, images: 2));
        Assert.Equal("succeeded", (string?)job["state"]);
        var result = job["result"]!;
        Assert.Equal("done", (string?)result["reading"]);
        Assert.Equal(0.9, (double)result["foodScore"]!);
        Assert.Equal(FoodBlend.Default.Id, (string?)result["blend"]);
        Assert.Equal("Pasta", (string?)result["items"]![0]!["name"]);
        Assert.Equal(1, engine.EstimatedBest);
        var models = job["record"]!["models"]!.AsArray();
        Assert.Equal(["food-check", "test-chat", "food-estimate"], models.Select(m => (string?)m!["id"]));
        Assert.NotNull(models[1]!["fingerprint"]);
        Assert.NotNull(models[2]!["sha256"]);
        Assert.Equal("url", (string?)job["record"]!["route"]);

        var sent = backend.LastChat!;
        Assert.Equal("json_schema", (string?)sent["response_format"]!["type"]);
        Assert.False((bool)sent["chat_template_kwargs"]!["enable_thinking"]!);
        Assert.Equal(0, (int)sent["temperature"]!);
        var content = sent["messages"]![0]!["content"]!.AsArray();
        Assert.StartsWith("data:image/jpeg;base64,", (string?)content[0]!["image_url"]!["url"]);
        Assert.Contains("eaten or drunk", (string?)content[1]!["text"]);
    }

    [Fact]
    public async Task No_food_never_reaches_the_reader()
    {
        var engine = new FoodEngine { Score = 0.1 };
        await using var backend = new FakeBackend { ChatContent = Reading };
        await backend.Start();
        await using var node = await Start(engine);
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var job = await Finished(client, await Submit(client));
        Assert.False((bool)job["result"]!["food"]!);
        Assert.Equal("skipped", (string?)job["result"]!["reading"]);
        Assert.Empty(backend.ChatCalls);
        Assert.Equal("food-check", (string?)Assert.Single(job["record"]!["models"]!.AsArray())!["id"]);
    }

    [Fact]
    public async Task An_answer_that_is_no_reading_is_asked_for_three_times_and_then_fails()
    {
        await using var backend = new FakeBackend { ChatContent = "I see a plate." };
        await backend.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var job = await Finished(client, await Submit(client));
        Assert.Equal("failed", (string?)job["state"]);
        Assert.Equal("backend_unavailable", (string?)job["error"]!["error"]!["code"]);
        Assert.Equal(3, backend.ChatCalls.Count);
    }

    [Fact]
    public async Task A_failed_job_is_read_by_the_client()
    {
        await using var backend = new FakeBackend { ChatContent = "I see a plate." };
        await backend.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var job = await Finished(client, await Submit(client));
        Assert.Equal("failed", (string?)job["state"]);

        // The client of the contract, over the pipe or socket of this Node.
        using var api = new Client.NodeApi(Client.NodeEndpoint.ForSocket(node.Endpoint.Socket!));
        var read = (await api.GetJobAsync((string)job["id"]!)).Job;
        Assert.Equal(Client.JobStateValues.Failed, read.State);
        Assert.Null(read.Result);
        Assert.Equal("backend_unavailable", read.Error!.Error.Code);
        Assert.Contains("Reader gave 3 answers", read.Error.Error.Message);
        Assert.NotNull(read.Error.Error.Hint);
        var listed = Assert.Single((await api.ListJobsAsync(app: "photos", state: "failed")).Items);
        Assert.Equal("backend_unavailable", listed.Error!.Error.Code);
    }

    [Fact]
    public async Task A_model_that_the_backend_refuses_and_does_not_list_fails_with_one_code_and_the_function_is_unavailable()
    {
        await using var backend = new FakeBackend { ChatContent = Reading, RefusesUnlisted = true };
        await backend.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        var id = await Route(client, backend, model: "absent-chat");

        // The first job finds it out: the backend refuses the call, and its list does not hold the model.
        var job = await Finished(client, await Submit(client));
        Assert.Equal("failed", (string?)job["state"]);
        var failure = job["error"]!["error"]!;
        Assert.Equal("function_unavailable", (string?)failure["code"]);
        Assert.Equal("The route of photos.food-reading names the model absent-chat. Reader does not list that model and refused a call for it.", (string?)failure["message"]);
        Assert.NotNull(failure["hint"]);
        var calls = backend.ChatCalls.Count;

        var function = await Function(client);
        Assert.Equal("unavailable", (string?)function["state"]);
        Assert.Contains("Reader does not list that model and refused a call for it.", (string?)function["reason"]);
        Assert.Null(function["models"]);

        // The next job is refused at once, with the same code and no call to the backend.
        var refused = await Submit(client);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var error = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!;
        Assert.Equal("function_unavailable", (string?)error["code"]);
        Assert.Contains("absent-chat", (string?)error["message"]);
        Assert.Equal(calls, backend.ChatCalls.Count);

        // The fields that were given up on the way are asked for again: the server refused the model, not the fields.
        await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["photos.food-reading"] = new { kind = "url", backend = id, model = "test-chat" } } });
        Assert.Equal("ready", (string?)(await Function(client))["state"]);
        Assert.Equal("succeeded", (string?)(await Finished(client, await Submit(client)))["state"]);
        Assert.Equal("json_schema", (string?)backend.LastChat!["response_format"]!["type"]);

        // The backend gets the model: its next list ends the refusal.
        backend.ChatModels = ["test-chat", "absent-chat"];
        await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["photos.food-reading"] = new { kind = "url", backend = id, model = "absent-chat" } } });
        Assert.Equal("unavailable", (string?)(await Function(client))["state"]);
        Assert.True(await node.App.Services.GetRequiredService<NodeBroker>().Backends.Probe(id));
        Assert.Equal("ready", (string?)(await Function(client))["state"]);
        Assert.Equal("succeeded", (string?)(await Finished(client, await Submit(client)))["state"]);
    }

    [Fact]
    public async Task A_job_moves_to_the_other_server_of_the_route_when_one_refuses_the_model()
    {
        await using var without = new FakeBackend { ChatContent = Reading, ChatModels = [], RefusesUnlisted = true };
        await without.Start();
        await using var with = new FakeBackend { ChatContent = Reading };
        await with.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        await Route(client, without, also: with);

        // The first server of the route gets the call and refuses the model: the job moves, and does not fail.
        Assert.Equal("succeeded", (string?)(await Finished(client, await Submit(client)))["state"]);
        Assert.Single(with.ChatCalls);
        var refusedCalls = without.ChatCalls.Count;
        Assert.NotEqual(0, refusedCalls);

        // The function stays ready, and the next job goes to the other server at once.
        Assert.Equal("ready", (string?)(await Function(client))["state"]);
        Assert.Equal("succeeded", (string?)(await Finished(client, await Submit(client)))["state"]);
        Assert.Equal(refusedCalls, without.ChatCalls.Count);
        Assert.Equal(2, with.ChatCalls.Count);
    }

    [Fact]
    public async Task Jobs_that_wait_fail_at_once_when_the_backend_comes_back_without_the_model()
    {
        await using var backend = new FakeBackend { ChatContent = Reading, RefusesUnlisted = true };
        await backend.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        var id = await Route(client, backend, model: "later-chat");
        var broker = node.App.Services.GetRequiredService<NodeBroker>();

        // Two jobs wait for a server that is down.
        var port = backend.Port;
        await backend.Stop();
        var ids = new List<string>();
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var submitted = await client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", lane = "background", input = Input(1) });
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            ids.Add((string)JsonNode.Parse(await submitted.Content.ReadAsStringAsync())!["job"]!["id"]!);
        }
        for (var tries = 0; tries < 400 && (string?)JsonNode.Parse(await client.GetStringAsync($"/v1/jobs/{ids[0]}"))!["job"]!["wait"]?["reason"] != "backend-down"; tries++)
            await Task.Delay(25);

        // It comes back and refuses the model: one job asks, and the other fails with the same code without a call.
        await backend.Start(port);
        Assert.True(await broker.Backends.Probe(id));
        foreach (var jobId in ids)
        {
            var ended = await Ended(client, jobId);
            Assert.Equal("failed", (string?)ended["state"]);
            Assert.Equal("function_unavailable", (string?)ended["error"]!["error"]!["code"]);
            Assert.Contains("does not list that model and refused a call for it", (string?)ended["error"]!["error"]!["message"]);
        }
        // One job met the refusal: its first call, and one for each optional field that it gave up.
        Assert.Equal(4, backend.ChatCalls.Count);
    }

    [Fact]
    public async Task A_job_waits_while_the_reader_is_busy_and_the_tries_do_not_count()
    {
        await using var backend = new FakeBackend { ChatContent = Reading, ChatBusy = 1 };
        await backend.Start();
        var engine = new FoodEngine { Score = 0.9 };
        // One try: a busy answer that counted would fail the job.
        await using var node = await TestNode.Start(paths => OperatingSystem.IsWindows()
                ? new Transports.NamedPipeTransport(Transports.NamedPipeTransport.NewPipeName())
                : new Transports.UnixSocketTransport(Transports.UnixSocketTransport.NewPath(paths.State)),
            native: engine, settings: s => s with { Scheduler = new JsonObject { ["endpointTries"] = 1 } });
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var job = await Finished(client, await Submit(client));
        Assert.Equal("succeeded", (string?)job["state"]);
        Assert.Equal(2, backend.ChatCalls.Count);
        Assert.Equal(1, engine.Checks);
    }

    [Fact]
    public async Task A_url_route_needs_the_second_estimate_installed()
    {
        await using var backend = new FakeBackend { ChatContent = Reading };
        await backend.Start();
        await using var node = await Start(new FoodEngine { Score = 0.9, Missing = ModelCatalog.CalorieKId });
        using var client = node.Client();
        await Register(client);
        await Route(client, backend);

        var refused = await Submit(client);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("pack_missing", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!["code"]);
    }

    [Fact]
    public async Task A_run_of_food_recognize_is_told_to_use_a_job()
    {
        await using var node = await Start(new FoodEngine { Score = 0.9 });
        using var client = node.Client();
        await Register(client);
        var response = await client.PostAsJsonAsync("/v1/run", new { app = "photos", function = "photos.food-reading", input = Input(1) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("use_jobs", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["code"]);
    }

    static Task<TestNode> Start(FoodEngine engine) =>
        TestNode.Start(paths => OperatingSystem.IsWindows()
            ? new Transports.NamedPipeTransport(Transports.NamedPipeTransport.NewPipeName())
            : new Transports.UnixSocketTransport(Transports.UnixSocketTransport.NewPath(paths.State)), native: engine);

    static async Task Register(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "photos",
            version = "1.0.0",
            functions = new[] { new { name = "food-reading", capabilities = new[] { "food.recognize" }, lane = "background", runsIn = "node", required = false, packs = new[] { "food-check", "gemma-4-31b-it", "food-estimate" } } },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    static async Task<string> Route(HttpClient client, FakeBackend backend, string model = "test-chat", FakeBackend? also = null)
    {
        var id = await Add(client, backend, "Reader");
        object route = also is null
            ? new { kind = "url", backend = id, model }
            : new { kind = "url", backend = id, model, also = new[] { new { backend = await Add(client, also, "Second reader"), model } } };
        var routed = await client.PutAsJsonAsync("/v1/routes", new { @default = new { kind = "auto" }, functions = new Dictionary<string, object> { ["photos.food-reading"] = route } });
        Assert.Equal(HttpStatusCode.OK, routed.StatusCode);
        return id;
    }

    static async Task<string> Add(HttpClient client, FakeBackend backend, string label)
    {
        var added = JsonNode.Parse(await (await client.PostAsJsonAsync("/v1/backends", new { type = "openai", url = backend.Url, label })).Content.ReadAsStringAsync())!;
        return (string)(added["backend"] ?? added)["id"]!;
    }

    static async Task<JsonNode> Function(HttpClient client) =>
        JsonNode.Parse(await client.GetStringAsync("/v1/functions"))!["items"]!.AsArray().Single(f => (string?)f!["id"] == "photos.food-reading")!;

    static object Input(int images)
    {
        using var black = Image.Black(32, 32, bands: 3);
        var file = new { base64 = Convert.ToBase64String(black.JpegsaveBuffer()), mediaType = "image/jpeg" };
        return new { images = Enumerable.Repeat(file, images).ToArray(), takenAt = "2026-10-30T12:00:00Z" };
    }

    static Task<HttpResponseMessage> Submit(HttpClient client, int images = 1) =>
        client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", lane = "interactive", input = Input(images) });

    static async Task<JsonNode> Finished(HttpClient client, HttpResponseMessage submitted)
    {
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        return await Ended(client, (string)JsonNode.Parse(await submitted.Content.ReadAsStringAsync())!["job"]!["id"]!);
    }

    static async Task<JsonNode> Ended(HttpClient client, string id)
    {
        for (var tries = 0; tries < 800; tries++)
        {
            var job = JsonNode.Parse(await client.GetStringAsync($"/v1/jobs/{id}"))!["job"]!;
            if ((string?)job["state"] is "succeeded" or "failed") return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("The job did not end.");
    }

    sealed class FoodEngine : INativeEngine, IFoodEngine
    {
        public double Score { get; init; }
        public int Best { get; init; }
        public string? Missing { get; init; }
        public int EstimatedBest { get; private set; } = -1;
        public int Checks;

        public bool Serves(string capability) => capability == "food.recognize";

        public NativeModel? Model(string modelId, string capability) =>
            modelId == "food-check" ? new NativeModel("food-check", "1", new string('a', 64), 1_000, capability) : null;

        public string? DefaultModel(string capability) => "food-check";

        public string PackState(string modelId) => modelId == Missing ? "not-installed" : "installed";

        public string DeviceFor(string modelId) => "cpu";

        public int Items(string capability, JsonObject? input)
        {
            ImageInputs.Read(input, OnnxEngine.MaxMealImages);
            return 1;
        }

        public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct) =>
            Task.FromResult(inputs.Select(_ => (JsonNode?)FoodRecognizer.Unread(Score, Score >= FoodRecognizer.MinimumFoodScore ? "off" : "skipped")).ToArray());

        public Task<FoodCheck> CheckFood(IReadOnlyList<byte[]> files, string lane, CancellationToken ct)
        {
            Interlocked.Increment(ref Checks);
            return Task.FromResult(new FoodCheck(Score, Best));
        }

        public Task<FoodEstimate> EstimateFood(byte[] file, string lane, CancellationToken ct)
        {
            EstimatedBest = Best;
            return Task.FromResult(new FoodEstimate(700, 400, 20, 90, 12));
        }

        public (ModelUsed Check, ModelUsed Estimate) FoodModels =>
            (new ModelUsed("food-check", "1", new string('a', 64)), new ModelUsed("food-estimate", "1", new string('b', 64)));
    }
}
