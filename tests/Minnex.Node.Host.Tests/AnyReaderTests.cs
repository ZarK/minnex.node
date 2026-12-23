using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Runtime;
using NetVips;

namespace Minnex.Node.Host.Tests;

/// <summary>food.recognize with whatever server the user runs: any number of readers, any model id, any server's rules.</summary>
public class AnyReaderTests
{
    const string Reading = """{"items":[{"name":"Pasta","grams":300,"kcal":450,"protein_g":15,"carbohydrate_g":80,"fat_g":8}],"total":{"kcal":450,"protein_g":15,"carbohydrate_g":80,"fat_g":8}}""";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task All_the_readers_that_a_server_reports_are_used_and_no_more(int slots)
    {
        await using var server = new FakeBackend { ChatContent = Reading, Slots = slots, Delay = TimeSpan.FromMilliseconds(150) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        await AllSucceed(client, 8);
        Assert.Equal(slots, server.MaxConcurrent);
        Assert.Equal("reported", await From(client));
    }

    [Fact]
    public async Task A_server_that_reports_nothing_is_learned_from_its_answers()
    {
        // Two readers, and 429 for a third call: the server says no number, so Node finds it.
        await using var server = new FakeBackend { ChatContent = Reading, Readers = 2, Delay = TimeSpan.FromMilliseconds(100) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        await AllSucceed(client, 12, seconds: 60);
        Assert.Equal(2, server.MaxConcurrent);
        Assert.Equal("learned", await From(client));
    }

    [Fact]
    public async Task The_user_limit_of_a_route_holds_a_function_below_the_server()
    {
        await using var server = new FakeBackend { ChatContent = Reading, Slots = 4, Delay = TimeSpan.FromMilliseconds(100) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat", concurrency = 1 });

        await AllSucceed(client, 4);
        Assert.Equal(1, server.MaxConcurrent);
    }

    [Fact]
    public async Task A_slot_stays_free_for_people_while_they_use_the_backend()
    {
        await using var server = new FakeBackend { ChatContent = Reading, Slots = 2, Delay = TimeSpan.FromMilliseconds(100) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        var person = await client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", lane = "interactive", input = Input() });
        await Finished(client, person);
        server.MaxConcurrent = 0;
        await AllSucceed(client, 4);
        Assert.Equal(1, server.MaxConcurrent);
    }

    [Fact]
    public async Task A_function_can_share_its_calls_between_servers()
    {
        await using var first = new FakeBackend { ChatContent = Reading, Slots = 1, Delay = TimeSpan.FromMilliseconds(100) };
        await using var second = new FakeBackend { ChatContent = Reading, Slots = 2, Delay = TimeSpan.FromMilliseconds(100) };
        await first.Start();
        await second.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, first), model = "test-chat", also = new[] { new { backend = await Add(client, second), model = "own-name" } } });

        await AllSucceed(client, 9);
        Assert.NotEmpty(first.ChatCalls);
        Assert.Contains("own-name", second.ChatCalls);
    }

    [Fact]
    public async Task Work_moves_to_the_other_server_when_one_stops()
    {
        await using var first = new FakeBackend { ChatContent = Reading, Slots = 1 };
        await using var second = new FakeBackend { ChatContent = Reading, Slots = 1 };
        await first.Start();
        await second.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, first), model = "test-chat", also = new[] { new { backend = await Add(client, second), model = "test-chat" } } });

        await first.Stop();
        await AllSucceed(client, 3, seconds: 30);
        Assert.Equal(3, second.ChatCalls.Count);
    }

    [Fact]
    public async Task The_user_own_model_id_works_also_when_the_server_does_not_list_it()
    {
        await using var server = new FakeBackend { ChatContent = Reading };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "my-kitchen-reader" });

        var job = await Finished(client, await Submit(client));
        Assert.Equal("succeeded", (string?)job["state"]);
        var model = job["record"]!["models"]![1]!;
        Assert.Equal("my-kitchen-reader", (string?)model["id"]);
        Assert.Matches("^[0-9a-f]{64}$", (string?)model["fingerprint"]);
        Assert.Equal("my-kitchen-reader", Assert.Single(server.ChatCalls));
    }

    [Theory]
    [InlineData("gemma-4-31b-it")]
    [InlineData("gemma4:31b-it-qat")]
    [InlineData("Gemma_4_31B-Q4_0.gguf")]
    [InlineData("ggml-org/gemma-4-31B-it-GGUF:Q4_0")]
    public void A_gemma_id_counts_as_vision_however_it_is_spelled(string id) => Assert.Contains("vision", Capabilities.Guess(id));

    [Fact]
    public void A_server_that_states_multimodal_is_vision_with_any_id()
    {
        Assert.Contains("vision", Capabilities.FromModelObject("""{"id":"reader.gguf","capabilities":["completion","multimodal"]}""")!);
        Assert.Null(Capabilities.FromModelObject("""{"id":"reader.gguf","capabilities":["completion"]}"""));
    }

    [Fact]
    public async Task A_reply_cut_off_at_the_token_limit_is_asked_for_again_with_more_tokens()
    {
        // The cut text ends after a closing brace, so only the reason of the end shows that it is not whole.
        await using var server = new FakeBackend { ChatContent = Reading, ChatFinishes = new(["length"]) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        var job = await Finished(client, await Submit(client));
        Assert.Equal("succeeded", (string?)job["state"]);
        Assert.Equal(2, server.ChatCalls.Count);
        Assert.Equal(3000, (int)server.LastChat!["max_tokens"]!);
    }

    [Fact]
    public async Task A_reply_that_stays_cut_off_is_a_failed_read_never_data()
    {
        await using var server = new FakeBackend { ChatContent = Reading, ChatFinishes = new(["length", "length", "length"]) };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        var job = await Finished(client, await Submit(client));
        Assert.Equal("failed", (string?)job["state"]);
        Assert.Contains("cut off", (string?)job["error"]!["error"]!["message"]);
        Assert.Null(job["result"]);
    }

    [Fact]
    public async Task Thinking_left_in_a_reply_is_not_read_as_the_answer()
    {
        var reading = FoodRecognizer.Parse("<think>{\"total\":{\"kcal\":9999}} maybe more</think>" + Reading);
        Assert.Equal(450, reading!.Kcal);
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("chat_template_kwargs", false)]
    [InlineData("reasoning_effort", false)]
    [InlineData("response_format", true)]
    public async Task A_server_that_refuses_a_field_gets_the_request_without_only_that_field_and_once(string field, bool shapeInPrompt)
    {
        await using var server = new FakeBackend { ChatContent = Reading, RefusedField = field };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        var job = await Finished(client, await Submit(client));
        Assert.Equal("succeeded", (string?)job["state"]);
        Assert.Equal(2, server.ChatCalls.Count);
        var text = (string?)server.LastChat!["messages"]![0]!["content"]![1]!["text"];
        Assert.Equal(shapeInPrompt, text!.Contains("exactly this shape"));
        var sent = server.LastChat!.AsObject();
        foreach (var kept in new[] { "chat_template_kwargs", "reasoning_effort", "response_format" }.Where(f => f != field)) Assert.True(sent.ContainsKey(kept), kept);

        await Finished(client, await Submit(client));
        Assert.Equal(3, server.ChatCalls.Count);
    }

    [Fact]
    public async Task A_refused_picture_is_not_sent_again_and_again()
    {
        await using var server = new FakeBackend { ChatContent = Reading, RefusedField = "messages", RefusedMessage = "image too large" };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        var job = await Finished(client, await Submit(client));
        Assert.Equal("failed", (string?)job["state"]);
        Assert.Equal("invalid_input", (string?)job["error"]!["error"]!["code"]);
        Assert.Single(server.ChatCalls);
    }

    [Fact]
    public async Task A_meal_without_food_teaches_nothing_about_the_server()
    {
        await using var server = new FakeBackend { ChatContent = Reading };
        await server.Start();
        await using var node = await Start(new LocalSteps(Score: 0.1));
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, server), model = "test-chat" });

        await AllSucceed(client, 8);
        Assert.Equal(("learned", 1), await Limit(client));
        Assert.Empty(server.ChatCalls);
    }

    [Fact]
    public async Task A_pin_holds_when_a_route_has_two_servers()
    {
        await using var first = new FakeBackend { ChatContent = Reading, Slots = 1 };
        await using var second = new FakeBackend { ChatContent = Reading, Slots = 4 };
        await first.Start();
        await second.Start();
        await using var node = await Start();
        using var client = node.Client();
        await Register(client);
        await Route(client, new { backend = await Add(client, first), model = "one-model", also = new[] { new { backend = await Add(client, second), model = "other-model" } } });

        var submit = () => client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", batchKey = "meals", model = new { id = "one-model" }, input = Input() });
        for (var i = 0; i < 3; i++)
        {
            var job = await Finished(client, await submit());
            Assert.Equal("succeeded", (string?)job["state"]);
            Assert.Equal("one-model", (string?)job["record"]!["models"]![1]!["id"]);
        }
        Assert.Empty(second.ChatCalls);
        var unknown = await client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", model = new { id = "no-model" }, input = Input() });
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
    }

    [Fact]
    public async Task A_chat_of_a_person_moves_to_the_other_server_when_one_stops()
    {
        await using var first = new FakeBackend { ChatContent = "from the first" };
        await using var second = new FakeBackend { ChatContent = "from the second" };
        await first.Start();
        await second.Start();
        await using var node = await Start();
        using var client = node.Client();
        var register = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "notes",
            version = "1.0.0",
            functions = new[] { new { name = "chat", capabilities = new[] { "chat" }, lane = "interactive", runsIn = "node", required = false, packs = Array.Empty<string>() } },
        });
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        var body = new JsonObject
        {
            ["default"] = new JsonObject { ["kind"] = "auto" },
            ["functions"] = new JsonObject { ["notes.chat"] = Merged(new { backend = await Add(client, first), model = "test-chat", also = new[] { new { backend = await Add(client, second), model = "test-chat" } } }) },
        };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/v1/routes", body)).StatusCode);

        await first.Stop();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(new { model = "default", messages = new[] { new { role = "user", content = "hello" } } }) };
        request.Headers.Add("Minnex-App", "notes");
        request.Headers.Add("Minnex-Function", "notes.chat");
        // Two calls: the first finds the server gone, and the next call and any waiting work go to the other one.
        await client.SendAsync(request);
        using var again = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(new { model = "default", messages = new[] { new { role = "user", content = "hello" } } }) };
        again.Headers.Add("Minnex-App", "notes");
        again.Headers.Add("Minnex-Function", "notes.chat");
        var answer = await client.SendAsync(again);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("from the second", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_limit_can_be_set_and_taken_away_again()
    {
        await using var server = new FakeBackend { ChatContent = Reading, Slots = 3 };
        await server.Start();
        await using var node = await Start();
        using var client = node.Client();
        var id = await Add(client, server);
        Assert.Equal(("reported", 3), await Limit(client));

        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/v1/backends/{id}", new { concurrency = 2 })).StatusCode);
        Assert.Equal(("set", 2), await Limit(client));

        var cleared = new StringContent("""{"concurrency":null}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/v1/backends/{id}", cleared)).StatusCode);
        Assert.Equal(("reported", 3), await Limit(client));
    }

    static Task<TestNode> Start() => Start(new LocalSteps());

    static Task<TestNode> Start(LocalSteps steps) =>
        TestNode.Start(paths => OperatingSystem.IsWindows()
            ? new Transports.NamedPipeTransport(Transports.NamedPipeTransport.NewPipeName())
            : new Transports.UnixSocketTransport(Transports.UnixSocketTransport.NewPath(paths.State)), native: steps);

    static async Task Register(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "photos",
            version = "1.0.0",
            functions = new[] { new { name = "food-reading", capabilities = new[] { "food.recognize" }, lane = "background", runsIn = "node", required = false, packs = new[] { "food-check" } } },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    static async Task<string> Add(HttpClient client, FakeBackend server)
    {
        var added = JsonNode.Parse(await (await client.PostAsJsonAsync("/v1/backends", new { type = "openai", url = server.Url, label = $"Reader {server.Port}" })).Content.ReadAsStringAsync())!;
        return (string)(added["backend"] ?? added)["id"]!;
    }

    static async Task Route(HttpClient client, object route)
    {
        var body = new JsonObject
        {
            ["default"] = new JsonObject { ["kind"] = "auto" },
            ["functions"] = new JsonObject { ["photos.food-reading"] = Merged(route) },
        };
        var routed = await client.PutAsJsonAsync("/v1/routes", body);
        Assert.Equal(HttpStatusCode.OK, routed.StatusCode);
    }

    static JsonObject Merged(object route)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(route)!.AsObject();
        json["kind"] = "url";
        return json;
    }

    static async Task<string?> From(HttpClient client) => (await Limit(client)).From;

    static async Task<(string? From, int Concurrency)> Limit(HttpClient client)
    {
        var backend = JsonNode.Parse(await client.GetStringAsync("/v1/backends"))!["items"]![0]!;
        return ((string?)backend["concurrencyFrom"], (int)backend["concurrency"]!);
    }

    static object Input()
    {
        using var black = Image.Black(32, 32, bands: 3);
        return new { images = new[] { new { base64 = Convert.ToBase64String(black.JpegsaveBuffer()), mediaType = "image/jpeg" } } };
    }

    static Task<HttpResponseMessage> Submit(HttpClient client) =>
        client.PostAsJsonAsync("/v1/jobs", new { app = "photos", function = "photos.food-reading", batchKey = "meals", input = Input() });

    static async Task AllSucceed(HttpClient client, int jobs, int seconds = 30)
    {
        var submitted = await Task.WhenAll(Enumerable.Range(0, jobs).Select(_ => Submit(client)));
        foreach (var job in await Task.WhenAll(submitted.Select(s => Finished(client, s, seconds))))
            Assert.Equal("succeeded", (string?)job["state"]);
    }

    static async Task<JsonNode> Finished(HttpClient client, HttpResponseMessage submitted, int seconds = 30)
    {
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var id = (string?)JsonNode.Parse(await submitted.Content.ReadAsStringAsync())!["job"]!["id"];
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var job = JsonNode.Parse(await client.GetStringAsync($"/v1/jobs/{id}"))!["job"]!;
            if ((string?)job["state"] is "succeeded" or "failed") return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("The job did not end.");
    }

    /// <summary>The steps in Node, without a model.</summary>
    sealed record LocalSteps(double Score = 0.9) : INativeEngine, IFoodEngine
    {
        public bool Serves(string capability) => capability == "food.recognize";

        public NativeModel? Model(string modelId, string capability) =>
            modelId == "food-check" ? new NativeModel("food-check", "1", new string('a', 64), 1_000, capability) : null;

        public string? DefaultModel(string capability) => "food-check";

        public string PackState(string modelId) => "installed";

        public string DeviceFor(string modelId) => "cpu";

        public int Items(string capability, JsonObject? input)
        {
            ImageInputs.Read(input, OnnxEngine.MaxMealImages);
            return 1;
        }

        public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct) =>
            Task.FromResult(inputs.Select(_ => (JsonNode?)FoodRecognizer.Unread(0.9, "off")).ToArray());

        public Task<FoodCheck> CheckFood(IReadOnlyList<byte[]> files, string lane, CancellationToken ct) => Task.FromResult(new FoodCheck(Score, 0));

        public Task<FoodEstimate> EstimateFood(byte[] file, string lane, CancellationToken ct) => Task.FromResult(new FoodEstimate(700, 400, 20, 90, 12));

        public (ModelUsed Check, ModelUsed Estimate) FoodModels =>
            (new ModelUsed("food-check", "1", new string('a', 64)), new ModelUsed("food-estimate", "1", new string('b', 64)));
    }
}
