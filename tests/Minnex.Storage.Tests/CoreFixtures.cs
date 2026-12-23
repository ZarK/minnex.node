using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Storage.Tests;

/// <summary>The minnex.core contract fixtures, pinned in CoreFixtures/PIN.json.</summary>
static class CoreFixtures
{
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "CoreFixtures");

    public static JsonObject Load(string relative) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, relative)))!;

    public static IEnumerable<object[]> Cases(string relative) =>
        ((JsonArray)Load(relative)["cases"]!).Select(c => new object[] { new FixtureCase((JsonObject)c!) });

    public static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public static IReadOnlyDictionary<string, string?> Env(JsonNode? node) =>
        ((JsonObject?)node ?? []).ToDictionary(p => p.Key, p => Text(p.Value), StringComparer.Ordinal);

    public static string Sha256(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    public static RawEntry Entry(JsonObject e, long defaultModifiedMs = 0) => new()
    {
        Name = e["name"]!.GetValue<string>(),
        Type = Text(e["type"]) switch
        {
            "folder" => EntryType.Folder,
            "link" => EntryType.Link,
            "other" => EntryType.Other,
            _ => EntryType.File,
        },
        Size = e["size"]?.GetValue<long>() ?? 0,
        ModifiedMs = e["modifiedMs"]?.GetValue<long>() ?? defaultModifiedMs,
        CreatedMs = e["createdMs"]?.GetValue<long>(),
        Attributes = e["attributes"]?.GetValue<uint>() ?? 0,
        ReparseTag = e["reparseTag"]?.GetValue<uint>() ?? 0,
        Flags = e["flags"]?.GetValue<uint>() ?? 0,
        FileId = Text(e["fileId"]),
        InvalidName = e["invalidName"]?.GetValue<bool>() ?? false,
    };

    /// <summary>A fixture tree as the backend of the reference implementation's fixtureBackend reads it.</summary>
    public static FixtureListingBackend Backend(JsonObject tree, string root, long defaultModifiedMs = 0)
    {
        var folders = new Dictionary<string, FixtureFolder>(StringComparer.Ordinal);
        foreach (var (key, value) in (JsonObject)tree["folders"]!)
        {
            folders[key] = value is JsonArray entries
                ? new FixtureFolder(entries.Select(e => Entry((JsonObject)e!, defaultModifiedMs)).ToArray())
                : new FixtureFolder(null, Text(value!["error"]));
        }

        var ids = ((JsonObject?)tree["folderIds"] ?? []).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
        return new FixtureListingBackend(
            root,
            folders,
            Text(tree["platform"]) ?? "linux",
            Text(tree["fileSystem"]) ?? "ext4",
            tree["ignoresCase"]?.GetValue<bool>() ?? false,
            Text(tree["volumeId"]),
            ids);
    }

    public static JournalFile Journal(string root, JsonNode? entries) =>
        new(root, null, ((JsonArray?)entries ?? []).Select(e => JournalFile.FromJson((JsonObject)e!)).ToArray());

    public static string ToJson(object? value) => value switch
    {
        null => "null",
        JsonNode node => node.ToJsonString(),
        string s => JsonValue.Create(s)!.ToJsonString(),
        _ => throw new ArgumentException("unsupported"),
    };
}

/// <summary>One fixture case, shown by its name in the test list.</summary>
public sealed class FixtureCase(JsonObject value)
{
    public JsonObject Value { get; } = value;

    public string Name => Value["name"]!.GetValue<string>();

    public JsonNode? this[string key] => Value[key];

    public override string ToString() => Name;
}
