using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Minnex.User.Client;

/// <summary>What one correction is about: a record and the fields that it changes (null fields: the whole record).</summary>
public sealed record CorrectionTarget(string Record, IReadOnlyList<string>? Fields);

/// <summary>Ids, times, and the targets of corrections (contracts/facts.md, Corrections and The outbox).</summary>
public static partial class Corrections
{
    [GeneratedRegex("^local_[0-9a-f]{32}$")]
    private static partial Regex LocalIdPattern();

    [GeneratedRegex("^cor_[0-9a-f]{32}$")]
    private static partial Regex CorrectionIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9]*$")]
    private static partial Regex AppIdPattern();

    /// <summary>The app's id for a record that a create in the outbox will make: local_ and 32 lowercase hex digits.</summary>
    public static bool IsLocalId(string? value) => value is not null && LocalIdPattern().IsMatch(value);

    /// <summary>A new correction id: cor_ and the 32 hex digits of a UUID v7, so ids made later sort later.</summary>
    public static string NewCorrectionId(DateTimeOffset? now = null) => "cor_" + UuidV7Hex(now ?? DateTimeOffset.UtcNow);

    /// <summary>A new local id for a record that a create will make.</summary>
    public static string NewLocalId(DateTimeOffset? now = null) => "local_" + UuidV7Hex(now ?? DateTimeOffset.UtcNow);

    static string UuidV7Hex(DateTimeOffset now)
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        var ms = (ulong)Math.Max(0, now.ToUnixTimeMilliseconds());
        for (var i = 0; i < 6; i++) bytes[i] = (byte)(ms >> (8 * (5 - i)));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>A UTC time as the contracts write it: ISO 8601 with milliseconds and Z.</summary>
    public static string UtcText(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>createdAt in milliseconds, for ordering. A text that is not a UTC time with Z is refused.</summary>
    public static long CreatedMs(string createdAt)
    {
        if (!createdAt.EndsWith('Z') || !DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
            throw new ArgumentException($"createdAt must be a UTC time with Z, not '{createdAt}'.");
        return time.ToUnixTimeMilliseconds();
    }

    static string? Text(JsonObject c, string name) => c[name]?.GetValueKind() == JsonValueKind.String ? (string?)c[name] : null;

    static IEnumerable<string> Strings(JsonObject c, string name) =>
        c[name] is JsonArray a ? a.Where(x => x?.GetValueKind() == JsonValueKind.String).Select(x => (string)x!) : [];

    /// <summary>
    /// The records and fields that a correction changes. These fields are protected in the local copy while the
    /// correction waits in the outbox or has a mark (user-records.md, Reading back). "state" is the state of a record.
    /// </summary>
    public static IReadOnlyList<CorrectionTarget> TargetsOf(JsonObject c, string? localId = null)
    {
        var record = Text(c, "record");
        switch (Text(c, "op"))
        {
            case "set":
                return record is null ? [] : [new CorrectionTarget(record, (c["fields"] as JsonObject)?.Select(e => e.Key).ToList() ?? [])];
            case "clear":
                return record is null ? [] : [new CorrectionTarget(record, Strings(c, "names").ToList())];
            case "reject":
            case "restore":
                return record is null ? [] : [new CorrectionTarget(record, ["state"])];
            case "merge":
                return Strings(c, "records").Select(r => new CorrectionTarget(r, null)).ToList();
            case "create":
                return localId is not null ? [new CorrectionTarget(localId, null)] : record is not null ? [new CorrectionTarget(record, null)] : [];
            case "unmerge":
                // contacts-records.md: unmerge takes record, the merged person; the whole person comes back.
                return record is null ? [] : [new CorrectionTarget(record, null)];
            default:
                // pin and unpin keep two persons apart; they change no field.
                return [];
        }
    }

    /// <summary>The local ids that a correction refers to (record, records, person, other).</summary>
    public static IReadOnlyList<string> LocalRefs(JsonObject c)
    {
        var refs = new List<string?> { Text(c, "record"), Text(c, "person"), Text(c, "other") };
        refs.AddRange(Strings(c, "records"));
        return refs.Where(IsLocalId).Select(r => r!).Distinct().ToList();
    }

    /// <summary>A copy of the correction with each local id replaced by the record id that the hub gave its create.</summary>
    public static JsonObject WithRecordIds(JsonObject c, Func<string, string?> ids)
    {
        var copy = (JsonObject)c.DeepClone();
        string Map(string v) => IsLocalId(v) ? ids(v) ?? v : v;
        foreach (var name in new[] { "record", "person", "other" })
            if (Text(copy, name) is { } v) copy[name] = Map(v);
        if (copy["records"] is JsonArray records)
            copy["records"] = new JsonArray(records.Select(r => (JsonNode?)JsonValue.Create(Map((string)r!))).ToArray());
        return copy;
    }

    /// <summary>
    /// Checks the shape that the outbox needs: an id, a time, an op, and the record fields of the op. The hub checks the
    /// rest; a correction that it refuses stays in the outbox with a mark.
    /// </summary>
    public static void Check(string hub, JsonObject c)
    {
        void Fail(string message) => throw new ArgumentException($"The correction {Text(c, "id")} cannot be saved: {message}");
        if (Text(c, "id") is not { } id || !CorrectionIdPattern().IsMatch(id)) Fail("id must be cor_ and 32 lowercase hex digits.");
        if (Text(c, "createdAt") is not { } createdAt) Fail("createdAt is missing.");
        else CreatedMs(createdAt);
        if (Text(c, "app") is not { } app || !AppIdPattern().IsMatch(app)) Fail("app must be an app id.");
        var op = Text(c, "op");
        string[] ops = hub == Hubs.User
            ? ["set", "clear", "reject", "restore", "merge", "create"]
            : ["set", "clear", "reject", "restore", "merge", "create", "unmerge", "pin", "unpin"];
        if (op is null || !ops.Contains(op)) Fail($"{hub} takes no op '{op}'.");
        if (op is "set" or "clear" or "reject" or "restore" or "unmerge" && Text(c, "record") is null) Fail($"{op} needs record.");
        if (op == "set" && (c["fields"] as JsonObject)?.Count is not > 0) Fail("set needs fields.");
        if (op == "clear" && (c["names"] as JsonArray)?.Count is not > 0) Fail("clear needs names.");
        if (op == "merge" && (c["records"] as JsonArray)?.Count is not >= 2) Fail("merge needs two or more records.");
        if (op == "create" && (Text(c, "kind") is null || c["fields"] is not JsonObject)) Fail("create needs kind and fields.");
        if (op == "create" && c.ContainsKey("record")) Fail("a create has no record; the hub gives it.");
        // contacts-records.md, Corrections, merges, and pins: pin and unpin take records, two persons.
        if (op is "pin" or "unpin" && (c["records"] is not JsonArray pair || pair.Count != 2 || pair.Any(x => x?.GetValueKind() != JsonValueKind.String)))
            Fail($"{op} needs records with two persons.");
    }
}
