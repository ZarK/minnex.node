using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using NetVips;

namespace Minnex.Node.Host.Broker;

/// <summary>What the food check found in the photos of one meal: the best score and its photo.</summary>
public sealed record FoodCheck(double Score, int Best);

/// <summary>The local steps of food recognition: the food check and the second estimate.</summary>
public interface IFoodEngine
{
    Task<FoodCheck> CheckFood(IReadOnlyList<byte[]> files, string lane, CancellationToken ct);

    Task<FoodEstimate> EstimateFood(byte[] file, string lane, CancellationToken ct);

    /// <summary>The model of the food check and CalorieK, as result records name them.</summary>
    (ModelUsed Check, ModelUsed Estimate) FoodModels { get; }
}

/// <summary>One nutrient of a blend, in log(1 + x). <c>Low</c> and <c>High</c> are the 10th and 90th percentiles of the held-out error.</summary>
public sealed record NutrientBlend(double Intercept, double GemmaWeight, double GemmaCentre, double CalorieKWeight, double CalorieKCentre, double Low, double High)
{
    public double Mean(double gemma, double calorieK) =>
        Intercept + GemmaWeight * (Math.Log(1 + gemma) - GemmaCentre) + CalorieKWeight * (Math.Log(1 + calorieK) - CalorieKCentre);
}

/// <summary>The learned weights of the blend. They belong to the prompt and the model they were fitted on.</summary>
public sealed record FoodBlend(string Id, IReadOnlyDictionary<string, NutrientBlend> Nutrients)
{
    public static FoodBlend Default { get; } = Load();

    static FoodBlend Load()
    {
        using var stream = typeof(FoodBlend).Assembly.GetManifestResourceStream("Minnex.Node.Host.food-blend.json")
            ?? throw new InvalidOperationException("The blend weights are not in this build.");
        return JsonSerializer.Deserialize<FoodBlend>(stream, NodeJson.Options)!;
    }
}

/// <summary>
/// food.recognize with the reading at a backend (node-api.md, Food recognition): the food check, Gemma 4 through the
/// chat endpoint of the route, CalorieK, and the blend.
/// </summary>
public static class FoodRecognizer
{
    /// <summary>A meal has food when the food labels hold at least this share of the photo's labels.</summary>
    public const double MinimumFoodScore = 0.5;

    /// <summary>The long edge of the photo that the reader sees, and its JPEG quality, as in the benchmark.</summary>
    const int ReadingLongEdge = 768;
    const int ReadingQuality = 90;

    /// <summary>An answer that cannot be read is asked for again, at most this many times in all.</summary>
    const int ReadingTries = 3;

    /// <summary>The tokens of an answer, and the most after answers that were cut off at the limit.</summary>
    const int ReadingTokens = 1500;
    const int MostReadingTokens = 6000;

    /// <summary>The prompt of the benchmark. The blend weights were learned on the answers to this text: change them together.</summary>
    const string Prompt =
        "This photo was taken in Norway by a person who photographs what they eat or drink. "
        + "List every item in the photo that is being eaten or drunk, with its estimated weight in grams (for drinks, millilitres count as grams), "
        + "and its energy and macronutrients. Then give the totals. Count only what one person consumes from what is shown. Reply as JSON.";

    /// <summary>The shape of the answer, for a server that takes no schema.</summary>
    const string Shape = """ Reply with JSON only, in exactly this shape: {"items":[{"name":"...","grams":0,"kcal":0,"protein_g":0,"carbohydrate_g":0,"fat_g":0}],"total":{"kcal":0,"protein_g":0,"carbohydrate_g":0,"fat_g":0}}""";

    public static readonly IReadOnlyList<string> FoodLabels =
    [
        "a plate of food", "a meal", "a bowl of food", "a sandwich", "a slice of bread with topping", "a breakfast", "a snack", "fruit", "a dessert",
        "a cup of coffee", "a glass of wine", "a glass of beer", "a drink", "a protein shake", "a smoothie", "a glass of juice", "a cake", "a pizza",
        "food on a table", "a packaged food item", "a nutrition label",
    ];

    public static readonly IReadOnlyList<string> OtherLabels =
    [
        "a person", "a selfie", "a group of people", "a child", "a landscape", "a city street", "a building", "a room", "a pet", "a car", "a document",
        "a computer screen", "a screenshot", "a sign", "a receipt", "a whiteboard", "an object", "a shop shelf", "a restaurant interior", "nature",
        "the sky", "a garden", "flowers", "a sports activity",
    ];

    static JsonObject Schema()
    {
        JsonObject Number() => new() { ["type"] = "number" };
        JsonObject Totals() => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["kcal"] = Number(), ["protein_g"] = Number(), ["carbohydrate_g"] = Number(), ["fat_g"] = Number() },
            ["required"] = new JsonArray("kcal", "protein_g", "carbohydrate_g", "fat_g"),
        };
        var item = Totals();
        item["properties"]!["name"] = new JsonObject { ["type"] = "string" };
        item["properties"]!["grams"] = Number();
        item["required"]!.AsArray().Add("name");
        item["required"]!.AsArray().Add("grams");
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["items"] = new JsonObject { ["type"] = "array", ["items"] = item }, ["total"] = Totals() },
            ["required"] = new JsonArray("items", "total"),
        };
    }

    /// <summary>The result of a meal that needs no reading.</summary>
    public static JsonObject Unread(double score, string reading) => new()
    {
        ["food"] = reading != "skipped",
        ["foodScore"] = Math.Round(score, 4),
        ["reading"] = reading,
        ["items"] = new JsonArray(),
        ["nutrients"] = null,
    };

    /// <summary>The whole recognition of one meal, as the call of a backend.</summary>
    public static Func<BackendCall, CancellationToken, Task<JsonNode?>> Call(IFoodEngine engine, JsonObject input, string lane, FoodBlend blend)
    {
        var done = new LocalSteps();
        return (call, ct) => Recognize(call, engine, input, lane, blend, done, ct);
    }

    static async Task<JsonNode?> Recognize(BackendCall call, IFoodEngine engine, JsonObject input, string lane, FoodBlend blend, LocalSteps done, CancellationToken ct)
    {
        var files = ImageInputs.Read(input, OnnxEngine.MaxMealImages);
        var (checkModel, estimateModel) = engine.FoodModels;
        // The local steps are kept for the next try: a busy reader can send the job back many times.
        var check = done.Check ??= await engine.CheckFood(files, lane, ct);
        if (check.Score < MinimumFoodScore)
        {
            call.UseModels([checkModel]);
            return Unread(check.Score, "skipped");
        }
        var estimate = done.Estimate ??= await engine.EstimateFood(files[check.Best], lane, ct);
        var image = done.Image ??= await Task.Run(() => ReadingImage(files[check.Best]), ct);
        var reading = await Read(call, image, ct);
        // The user's own model id may be one that the server does not list.
        var fingerprint = call.Backend.Fingerprint(call.Model) ?? BackendRegistry.Fingerprint(call.Backend.Url, call.Model, "");
        call.UseModels([checkModel, new ModelUsed(call.Model, Fingerprint: fingerprint), estimateModel]);
        return Result(check, reading, estimate, blend);
    }

    sealed class LocalSteps
    {
        public FoodCheck? Check { get; set; }
        public FoodEstimate? Estimate { get; set; }
        public string? Image { get; set; }
    }

    /// <summary>A meal as Gemma 4 read it: its items and its totals.</summary>
    public sealed record Reading(IReadOnlyList<(string Name, double Grams)> Items, double Kcal, double Protein, double Carbs, double Fat);

    public static JsonObject Result(FoodCheck check, Reading reading, FoodEstimate estimate, FoodBlend blend)
    {
        var kcal = Blended(blend, "kcal", reading.Kcal, estimate.Kcal);
        var range = kcal.Value > 0 ? (kcal.Low / kcal.Value, kcal.High / kcal.Value) : (1, 1);
        return new JsonObject
        {
            ["food"] = true,
            ["foodScore"] = Math.Round(check.Score, 4),
            ["blend"] = blend.Id,
            ["reading"] = "done",
            ["items"] = new JsonArray(reading.Items.Select(item => (JsonNode)new JsonObject
            {
                ["name"] = item.Name,
                ["grams"] = Estimate(item.Grams, item.Grams * range.Item1, item.Grams * range.Item2),
            }).ToArray()),
            ["nutrients"] = new JsonObject
            {
                ["kcal"] = Estimate(kcal),
                ["protein"] = Estimate(Blended(blend, "protein", reading.Protein, estimate.Protein)),
                ["fat"] = Estimate(Blended(blend, "fat", reading.Fat, estimate.Fat)),
                ["carbs"] = Estimate(Blended(blend, "carbs", reading.Carbs, estimate.Carbs)),
            },
        };
    }

    /// <summary>Parses the answer of the model: JSON with items and total, possibly inside other text.</summary>
    public static Reading? Parse(string? content)
    {
        // Some servers leave the thinking of a model in the answer.
        foreach (var close in new[] { "</think>", "<channel|>" })
        {
            if (content?.LastIndexOf(close, StringComparison.Ordinal) is >= 0 and var after) content = content[(after + close.Length)..];
        }
        if (content is null || content.IndexOf('{') is var start && start < 0 || content.LastIndexOf('}') is var end && end < start) return null;
        try
        {
            if (JsonNode.Parse(content[start..(end + 1)]) is not JsonObject answer || answer["total"] is not JsonObject total) return null;
            if (Number(total["kcal"]) is not { } kcal || Number(total["protein_g"]) is not { } protein
                || Number(total["carbohydrate_g"]) is not { } carbs || Number(total["fat_g"]) is not { } fat) return null;
            var items = new List<(string, double)>();
            foreach (var item in answer["items"] as JsonArray ?? [])
            {
                if (item is JsonObject && item["name"]?.GetValueKind() == JsonValueKind.String && Number(item["grams"]) is { } grams) items.Add(((string)item["name"]!, grams));
            }
            return new Reading(items, kcal, protein, carbs, fat);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The optional fields of a request, in the order to give up on them when a refusal names none.</summary>
    static readonly string[] OptionalFields = ["reasoning_effort", "chat_template_kwargs", "response_format"];

    /// <summary>What each backend refused, so that its next meals cost no extra calls.</summary>
    static readonly ConcurrentDictionary<string, ImmutableHashSet<string>> Refused = new(StringComparer.Ordinal);

    /// <summary>
    /// The field that a 400 refuses, the next optional field when it names none, or null when it is about the call itself:
    /// the picture or its size. Servers differ in what they accept.
    /// </summary>
    static string? RefusedField(string error, ImmutableHashSet<string> refused)
    {
        var open = OptionalFields.Where(field => !refused.Contains(field)).ToArray();
        if (open.FirstOrDefault(field => error.Contains(field, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        if (error.Contains("json_schema", StringComparison.OrdinalIgnoreCase) && open.Contains("response_format")) return "response_format";
        if (new[] { "image", "context", "too long", "too large", "exceed", "token" }.Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase))) return null;
        return open.FirstOrDefault();
    }

    /// <summary>
    /// Asks for the reading. An answer that was cut off at the token limit is a failed read, never data, and is asked for
    /// again with more tokens. A server that refuses a field gets the request without that field.
    /// </summary>
    static async Task<Reading> Read(BackendCall call, string jpegBase64, CancellationToken ct)
    {
        var tokens = ReadingTokens;
        var refused = Refused.GetValueOrDefault(call.Backend.Id, []);
        var refusedBefore = refused;
        var unread = "no food reading";
        for (var tries = 0; tries < ReadingTries;)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, call.Url("chat/completions")) { Content = NodeBroker.JsonContent(Body(call.Model, jpegBase64, tokens, tries, refused)) };
            using var response = await call.Send(message, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode == 400 && RefusedField(text, refused) is { } field)
            {
                refused = refused.Add(field);
                Refused[call.Backend.Id] = refused;
                continue;
            }
            if ((int)response.StatusCode is >= 400 and < 500)
            {
                try
                {
                    await call.EnsureServed(ct);
                }
                catch (NodeFailure)
                {
                    // The server refused the model, not the fields that were given up on the way.
                    Refused[call.Backend.Id] = refusedBefore;
                    throw;
                }
            }
            NodeBroker.ThrowForStatus(response, text, call);
            tries++;
            var (content, finish) = Answer(text);
            if (finish == "length")
            {
                unread = $"an answer cut off at {tokens} tokens";
                tokens = Math.Min(tokens * 2, MostReadingTokens);
            }
            else if (Parse(content) is { } reading) return reading;
        }
        throw new NodeFailure(503, "backend_unavailable", $"{call.Backend.Label} gave {ReadingTries} answers for {call.Model} and the last was {unread}.",
            "Check that the model of the route reads images and writes JSON, and that its context holds a whole answer.");
    }

    static JsonObject Body(string model, string jpegBase64, int tokens, int seed, ImmutableHashSet<string> refused)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["max_tokens"] = tokens,
            ["seed"] = seed,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:image/jpeg;base64,{jpegBase64}" } },
                    new JsonObject { ["type"] = "text", ["text"] = refused.Contains("response_format") ? Prompt + Shape : Prompt }),
            }),
        };
        if (!refused.Contains("response_format"))
            body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "food", ["schema"] = Schema() } };
        // Thinking off, as in the benchmark: llama.cpp and vLLM read the first field, Ollama and others the second.
        if (!refused.Contains("chat_template_kwargs")) body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        if (!refused.Contains("reasoning_effort")) body["reasoning_effort"] = "none";
        return body;
    }

    /// <summary>The text of an OpenAI-compatible answer and why it ended.</summary>
    static (string? Content, string? Finish) Answer(string body)
    {
        try
        {
            var choice = JsonNode.Parse(body)?["choices"]?[0];
            return ((string?)choice?["message"]?["content"], (string?)choice?["finish_reason"]);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return (null, null);
        }
    }

    static double? Number(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.Number && node.GetValue<double>() is >= 0 and var value && double.IsFinite(value) ? value : null;

    static (double Value, double Low, double High) Blended(FoodBlend blend, string nutrient, double gemma, double calorieK)
    {
        var weights = blend.Nutrients[nutrient];
        var mean = weights.Mean(gemma, calorieK);
        return (Math.Max(0, Math.Exp(mean) - 1), Math.Max(0, Math.Exp(mean + weights.Low) - 1), Math.Max(0, Math.Exp(mean + weights.High) - 1));
    }

    static JsonObject Estimate((double Value, double Low, double High) estimate) => Estimate(estimate.Value, estimate.Low, estimate.High);

    static JsonObject Estimate(double value, double low, double high) => new()
    {
        ["value"] = Math.Round(value, 1),
        ["low"] = Math.Round(low, 1),
        ["high"] = Math.Round(high, 1),
    };

    static string ReadingImage(byte[] file)
    {
        var picture = ImageInputs.Decode(file, ReadingLongEdge);
        using var image = Image.NewFromMemory(picture.Rgb, picture.Width, picture.Height, 3, Enums.BandFormat.Uchar);
        return Convert.ToBase64String(image.JpegsaveBuffer(q: ReadingQuality));
    }
}
