using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.User.Client.Tests;

/// <summary>
/// Every fixture of the user and contacts contracts is read into its generated type and written back: the same values,
/// and the same bytes in the fixture layout (decision W1.5b: one canonical JSON layout).
/// </summary>
public class FixtureTests
{
    static string Folder(string hub) => Path.Combine(AppContext.BaseDirectory, "Fixtures", hub);

    static readonly Dictionary<string, string> SchemaFiles = new()
    {
        ["record.json"] = "Record",
        ["claim.json"] = "Claim",
        ["correction.json"] = "Correction",
        ["change.json"] = "Change",
    };

    public static TheoryData<string, string, string> Fixtures()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var hub in new[] { Hubs.User, Hubs.Contacts })
        {
            using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(hub), "index.json")));
            foreach (var entry in index.RootElement.GetProperty("fixtures").EnumerateObject())
            {
                var schema = entry.Value.GetString()!;
                var component = schema.Contains("#/components/schemas/") ? schema.Split("#/components/schemas/")[1] : SchemaFiles[Path.GetFileName(schema)];
                data.Add(hub, entry.Name, component);
            }
        }
        return data;
    }

    static Type TypeOf(string hub, string component)
    {
        var types = hub == Hubs.User ? UserContract.Types : ContactsContract.Types;
        Assert.True(types.TryGetValue(component, out var type), $"No generated type for {hub} {component}.");
        return type!;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ReadsAndWritesBackWithoutLoss(string hub, string file, string component)
    {
        var text = File.ReadAllText(Path.Combine(Folder(hub), file)).Replace("\r\n", "\n");
        var type = TypeOf(hub, component);
        var value = JsonSerializer.Deserialize(text, type, UserClientJson.Options);
        Assert.NotNull(value);
        var node = JsonSerializer.SerializeToNode(value, type, UserClientJson.Options);
        var original = JsonNode.Parse(text);
        // The same values, and nothing more or less.
        Assert.True(JsonNode.DeepEquals(original, node), $"{hub}/{file} changed: {node?.ToJsonString()}");
        // The same bytes in the fixture layout, with the keys in the order of the fixture.
        Assert.Equal(text, FixtureJson.Write(InOrderOf(original, node)));
    }

    /// <summary>The kind fields of every record in the fixtures read into the generated fields type of their kind and back.</summary>
    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ReadsTheFieldsOfEachKind(string hub, string file, string component)
    {
        _ = component;
        var kinds = hub == Hubs.User ? UserContract.KindFields : ContactsContract.KindFields;
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder(hub), file)));
        foreach (var record in Records(root))
        {
            var kind = (string)record["kind"]!;
            var fields = record["fields"]!;
            var typed = fields.Deserialize(kinds[kind], UserClientJson.Options);
            Assert.True(JsonNode.DeepEquals(fields, JsonSerializer.SerializeToNode(typed, kinds[kind], UserClientJson.Options)), $"{hub}/{file}: {kind} fields changed.");
        }
    }

    /// <summary>Every object with id, kind, version, and fields: the records of a fixture, at any depth.</summary>
    static IEnumerable<JsonObject> Records(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            if (o.ContainsKey("id") && o.ContainsKey("kind") && o.ContainsKey("version") && o["fields"] is JsonObject) yield return o;
            foreach (var (_, v) in o) foreach (var r in Records(v)) yield return r;
        }
        else if (node is JsonArray a)
        {
            foreach (var v in a) foreach (var r in Records(v)) yield return r;
        }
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
        foreach (var hub in new[] { Hubs.User, Hubs.Contacts })
        {
            var listed = Fixtures().Where(row => (string)row[0] == hub).Select(row => (string)row[1]).Order().ToList();
            var files = Directory.GetFiles(Folder(hub), "*.json").Select(f => Path.GetFileName(f)).Where(f => f != "index.json").Order().ToList();
            Assert.Equal(files, listed);
        }
    }

    [Fact]
    public void GivesTypedValues()
    {
        var output = JsonSerializer.Deserialize<UserCorrectionsWriteOutput>(File.ReadAllText(Path.Combine(Folder(Hubs.User), "corrections-repeat.response.json")), UserClientJson.Options)!;
        Assert.All(output.Results, r => Assert.True(r.Repeat));
        var page = JsonSerializer.Deserialize<UserRecordPage>(File.ReadAllText(Path.Combine(Folder(Hubs.User), "trips-list.response.json")), UserClientJson.Options)!;
        var trip = page.Items[0].Fields.Deserialize<UserTripFields>(UserClientJson.Options)!;
        Assert.False(string.IsNullOrEmpty(trip.FirstDay));
        Assert.Equal(TimeSpan.Zero, page.Items[0].CreatedAt.Offset);
    }

    [Fact]
    public void RefusesARecordWithoutARequiredField()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UserHealth>("""{"status":"ok","app":"user"}""", UserClientJson.Options));
    }
}
