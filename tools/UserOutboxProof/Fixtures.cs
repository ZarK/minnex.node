using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.User.Client;

namespace Minnex.Node.Tools.UserOutboxProof;

/// <summary>
/// Reads every fixture of minnex.core contracts/fixtures/user/ and contracts/fixtures/contacts/ into the generated type
/// that its index names, writes it back, and compares the values and the bytes in the one fixture layout.
/// </summary>
static class Fixtures
{
    static readonly Dictionary<string, string> SchemaFiles = new()
    {
        ["record.json"] = "Record",
        ["claim.json"] = "Claim",
        ["correction.json"] = "Correction",
        ["change.json"] = "Change",
    };

    public static int Run(string folder)
    {
        var failed = 0;
        var total = 0;
        foreach (var hub in new[] { Hubs.User, Hubs.Contacts })
        {
            var types = hub == Hubs.User ? UserContract.Types : ContactsContract.Types;
            var dir = Path.Combine(folder, hub);
            using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "index.json")));
            var listed = index.RootElement.GetProperty("fixtures").EnumerateObject().ToList();
            var files = Directory.GetFiles(dir, "*.json").Select(Path.GetFileName).Where(f => f != "index.json").ToHashSet();
            var bytes = 0;
            foreach (var entry in listed)
            {
                total++;
                files.Remove(entry.Name);
                var schema = entry.Value.GetString()!;
                var component = schema.Contains("#/components/schemas/") ? schema.Split("#/components/schemas/")[1] : SchemaFiles[Path.GetFileName(schema)];
                var type = types[component];
                var text = File.ReadAllText(Path.Combine(dir, entry.Name)).Replace("\r\n", "\n");
                var value = JsonSerializer.Deserialize(text, type, UserClientJson.Options);
                var node = JsonSerializer.SerializeToNode(value, type, UserClientJson.Options);
                var original = JsonNode.Parse(text);
                var same = JsonNode.DeepEquals(original, node);
                var written = FixtureJson.Write(InOrderOf(original, node));
                var exact = written == text;
                if (same && exact) bytes += text.Length;
                else failed++;
                Console.WriteLine($"  {(same && exact ? "ok  " : "FAIL")} {hub}/{entry.Name} as {type.Name}: values {(same ? "equal" : "differ")}, bytes {(exact ? "equal" : "differ")} ({text.Length} bytes)");
            }
            foreach (var unlisted in files)
            {
                failed++;
                Console.WriteLine($"  FAIL {hub}/{unlisted} is not in index.json");
            }
            Console.WriteLine($"{hub}: {listed.Count} fixtures, {bytes} bytes written back byte for byte");
        }
        Console.WriteLine(failed == 0 ? $"All {total} fixtures round-trip." : $"{failed} of {total} fixtures failed.");
        return failed == 0 ? 0 : 1;
    }

    static JsonNode? InOrderOf(JsonNode? template, JsonNode? value) => (template, value) switch
    {
        (JsonObject t, JsonObject v) => new JsonObject(t.Select(e => e.Key).Concat(v.Select(e => e.Key)).Distinct()
            .Where(v.ContainsKey).Select(k => KeyValuePair.Create(k, InOrderOf(t.ContainsKey(k) ? t[k] : null, v[k]?.DeepClone())))),
        (JsonArray t, JsonArray v) => new JsonArray(v.Select((x, i) => InOrderOf(i < t.Count ? t[i] : null, x?.DeepClone())).ToArray()),
        _ => value?.DeepClone(),
    };
}
