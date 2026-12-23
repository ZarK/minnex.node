using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Client.Tests;

/// <summary>Every fixture of the Node contract is read into its generated type and written back byte for byte.</summary>
public class FixtureTests
{
    static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "node");

    public static TheoryData<string, string> Fixtures()
    {
        var data = new TheoryData<string, string>();
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "index.json")));
        foreach (var entry in index.RootElement.GetProperty("fixtures").EnumerateObject())
            data.Add(entry.Name, entry.Value.GetString()!.Split("#/components/schemas/")[1]);
        return data;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ReadsAndWritesBackWithoutLoss(string file, string schema)
    {
        var text = File.ReadAllText(Path.Combine(Folder, file)).Replace("\r\n", "\n");
        Assert.True(NodeContract.Types.TryGetValue(schema, out var type), $"No generated type for {schema}.");
        var value = JsonSerializer.Deserialize(text, type!, NodeClientJson.Options);
        Assert.NotNull(value);
        var node = JsonSerializer.SerializeToNode(value, type!, NodeClientJson.Options);
        var original = JsonNode.Parse(text);
        // The same values, and nothing more or less.
        Assert.True(JsonNode.DeepEquals(original, node), $"{file} changed: {node?.ToJsonString()}");
        // The same bytes in the fixture layout, with the keys in the order of the fixture (a model of an allOf schema
        // writes the shared fields first).
        Assert.Equal(text, FixtureJson.Write(InOrderOf(original, node)));
    }

    static JsonNode? InOrderOf(JsonNode? template, JsonNode? value) => (template, value) switch
    {
        (JsonObject t, JsonObject v) => new JsonObject(t.Select(e => e.Key).Concat(v.Select(e => e.Key)).Distinct()
            .Where(v.ContainsKey).Select(k => KeyValuePair.Create(k, InOrderOf(t.ContainsKey(k) ? t[k] : null, v[k]?.DeepClone())))),
        (JsonArray t, JsonArray v) => new JsonArray(v.Select((x, i) => InOrderOf(i < t.Count ? t[i] : null, x?.DeepClone())).ToArray()),
        _ => value?.DeepClone(),
    };

    [Fact]
    public void ListsEveryFixtureFile()
    {
        var listed = Fixtures().Select(row => (string)row[0]).Order().ToList();
        var files = Directory.GetFiles(Folder, "*.json").Select(f => Path.GetFileName(f)).Where(f => f != "index.json").Order().ToList();
        Assert.Equal(files, listed);
    }

    [Fact]
    public void GivesTypedValues()
    {
        var job = JsonSerializer.Deserialize<JobEnvelope>(File.ReadAllText(Path.Combine(Folder, "job-food-waiting.json")), NodeClientJson.Options)!;
        Assert.Equal(JobStateValues.Waiting, job.Job.State);
        Assert.Equal("backend-down", job.Job.Wait!.Reason);
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 21, 9, 0, TimeSpan.Zero), job.Job.Wait.RetryAt);
        Assert.True(job.Job.Model.HasValue);
        Assert.Equal("gemma-4-31b-it", job.Job.Model.Value!.Id);
        Assert.Null(job.Job.StartedAt);

        var failed = JsonSerializer.Deserialize<JobEnvelope>(File.ReadAllText(Path.Combine(Folder, "job-food-failed.json")), NodeClientJson.Options)!;
        Assert.Equal(JobStateValues.Failed, failed.Job.State);
        Assert.Equal("function_unavailable", failed.Job.Error!.Error.Code);
        Assert.NotNull(failed.Job.Error.Error.Hint);

        var routes = JsonSerializer.Deserialize<Routes>(File.ReadAllText(Path.Combine(Folder, "routes.json")), NodeClientJson.Options)!;
        Assert.Equal("auto", routes.Default.Kind);
        Assert.Contains(routes.Functions.Values, r => r.Kind == "url" && r.Backend is not null);
    }

    [Fact]
    public void KeepsAbsentAndNullApart()
    {
        var keep = new BackendPatch { Label = "Studio GPU" };
        var remove = new BackendPatch { ApiKey = new Optional<string?>(null) };
        Assert.Equal("""{"label":"Studio GPU"}""", JsonSerializer.Serialize(keep, NodeClientJson.Options));
        Assert.Equal("""{"apiKey":null}""", JsonSerializer.Serialize(remove, NodeClientJson.Options));
        var read = JsonSerializer.Deserialize<BackendPatch>("""{"apiKey":null}""", NodeClientJson.Options)!;
        Assert.True(read.ApiKey.HasValue);
        Assert.Null(read.ApiKey.Value);
        Assert.False(JsonSerializer.Deserialize<BackendPatch>("{}", NodeClientJson.Options)!.ApiKey.HasValue);
    }

    [Fact]
    public void KeepsFieldsThatItDoesNotKnow()
    {
        const string text = """{"status":"ok","app":"node","version":"1.2.0","build":{"commit":"abc"}}""";
        var health = JsonSerializer.Deserialize<Health>(text, NodeClientJson.Options)!;
        Assert.Equal(text, JsonSerializer.Serialize(health, NodeClientJson.Options));
    }

    [Fact]
    public void RefusesAFixtureWithoutARequiredField()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Health>("""{"status":"ok","app":"node"}""", NodeClientJson.Options));
    }

    [Fact]
    public void WritesTimesInUtcWithZ()
    {
        Assert.Equal("2026-11-16T21:04:00Z", UtcTimeConverter.Format(new DateTimeOffset(2026, 11, 16, 22, 4, 0, TimeSpan.FromHours(1))));
        Assert.Equal("2026-11-16T21:04:00.5Z", UtcTimeConverter.Format(new DateTimeOffset(2026, 11, 16, 21, 4, 0, 500, TimeSpan.Zero)));
    }
}
