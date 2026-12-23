using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>What the journal remembers of one file: the facts it was last seen with (contracts/folder-scan.md, Journal).</summary>
public sealed record JournalEntry
{
    /// <summary>Stable for the life of the file in this folder, also across moves and renames.</summary>
    public required string Id { get; init; }

    /// <summary>Relative to the root, <c>/</c> separators, as last seen.</summary>
    public required string Path { get; init; }

    /// <summary>The size in bytes.</summary>
    public long Size { get; init; }

    /// <summary>UTC milliseconds.</summary>
    public long ModifiedMs { get; init; }

    /// <summary>The file id, or null.</summary>
    public string? FileId { get; init; }

    /// <summary>The volume id, or null.</summary>
    public string? VolumeId { get; init; }

    /// <summary><c>local</c> or <c>online-only</c>.</summary>
    public string Availability { get; init; } = "local";

    /// <summary><c>present</c>, or <c>missing</c>: not at its path in the last complete listing of its folder.</summary>
    public string State { get; init; } = "present";

    /// <summary>The content hash the app recorded (lowercase hex), or null. The scan never computes it itself.</summary>
    public string? ContentHash { get; init; }

    /// <summary>When the file was first seen.</summary>
    public long FirstSeenMs { get; init; }

    /// <summary>When the scan first saw the current size and modification time.</summary>
    public long ChangedMs { get; init; }

    /// <summary>When a scan last saw the file at its path.</summary>
    public long SeenMs { get; init; }

    /// <summary>When the state last changed.</summary>
    public long StateChangedMs { get; init; }
}

/// <summary>The journal of one root (<c>minnex.folder-journal/1</c>). An app can keep the same entries in its own database.</summary>
public sealed record JournalFile(string Root, long? ScannedMs, IReadOnlyList<JournalEntry> Entries)
{
    /// <summary>The format name.</summary>
    public const string FormatName = "minnex.folder-journal/1";

    /// <summary>An empty journal for a root.</summary>
    public static JournalFile Empty(string root) => new(root, null, []);

    /// <summary>A new entry id: <c>f_</c> and a random UUID without dashes.</summary>
    public static string NewEntryId() => $"f_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";

    /// <summary>Reads a journal file. A missing file is an empty journal; another format or root is an error.</summary>
    public static JournalFile Read(string file, string root)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Empty(root);
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new FolderListingException("invalid-journal", $"The journal {file} is not JSON.");
        }

        static string? Text(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        if (node is not JsonObject obj || Text(obj["format"]) != FormatName || obj["entries"] is not JsonArray entries || Text(obj["root"]) is not { } journalRoot)
        {
            throw new FolderListingException("invalid-journal", $"The journal {file} is not a {FormatName} file.");
        }

        if (journalRoot != root) throw new FolderListingException("invalid-journal", $"The journal {file} belongs to {journalRoot}, not {root}.");
        try
        {
            return new JournalFile(journalRoot, obj["scannedMs"]?.GetValue<long>(), entries.Select(e => FromJson((JsonObject)e!)).ToArray());
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException or NullReferenceException or FormatException)
        {
            // A wrong field type, an entry that is not an object, or an entry without id or path.
            throw new FolderListingException("invalid-journal", $"The journal {file} has an entry that is not valid: {ex.Message}");
        }
    }

    /// <summary>Writes the journal whole: a temporary file in the same folder, then a rename.</summary>
    public static void Write(string file, JournalFile journal)
    {
        var json = new JsonObject
        {
            ["format"] = FormatName,
            ["root"] = journal.Root,
            ["scannedMs"] = journal.ScannedMs,
            ["entries"] = new JsonArray([.. journal.Entries.Select(e => (JsonNode)ToJson(e))]),
        };
        StorageFiles.WriteWhole(file, json.ToJsonString() + "\n");
    }

    /// <summary>One entry as JSON, with the contract's camelCase field names.</summary>
    public static JsonObject ToJson(JournalEntry e) => new()
    {
        ["id"] = e.Id,
        ["path"] = e.Path,
        ["size"] = e.Size,
        ["modifiedMs"] = e.ModifiedMs,
        ["fileId"] = e.FileId,
        ["volumeId"] = e.VolumeId,
        ["availability"] = e.Availability,
        ["state"] = e.State,
        ["contentHash"] = e.ContentHash,
        ["firstSeenMs"] = e.FirstSeenMs,
        ["changedMs"] = e.ChangedMs,
        ["seenMs"] = e.SeenMs,
        ["stateChangedMs"] = e.StateChangedMs,
    };

    /// <summary>One entry from JSON. Missing fields take the defaults of the contract fixtures.</summary>
    public static JournalEntry FromJson(JsonObject o) => new()
    {
        Id = o["id"]!.GetValue<string>(),
        Path = o["path"]!.GetValue<string>(),
        Size = o["size"]?.GetValue<long>() ?? 0,
        ModifiedMs = o["modifiedMs"]?.GetValue<long>() ?? 0,
        FileId = o["fileId"]?.GetValue<string>(),
        VolumeId = o["volumeId"]?.GetValue<string>(),
        Availability = o["availability"]?.GetValue<string>() ?? "local",
        State = o["state"]?.GetValue<string>() ?? "present",
        ContentHash = o["contentHash"]?.GetValue<string>(),
        FirstSeenMs = o["firstSeenMs"]?.GetValue<long>() ?? 0,
        ChangedMs = o["changedMs"]?.GetValue<long>() ?? 0,
        SeenMs = o["seenMs"]?.GetValue<long>() ?? 0,
        StateChangedMs = o["stateChangedMs"]?.GetValue<long>() ?? 0,
    };
}
