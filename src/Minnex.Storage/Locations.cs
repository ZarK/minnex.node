using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tjalve.Minnex.Storage;

/// <summary>The folders the user chose for one app in <c>locations.json</c>. Absolute paths, or null.</summary>
public sealed record AppLocations(string? Data, string? Cache);

/// <summary>
/// <c>locations.json</c> (<c>minnex.locations/1</c>): the data and cache folders the user chose, per app, on this
/// computer (contracts/storage.md, Chosen locations). Entries and keys that this version does not know are kept, so
/// that an older app does not remove what a newer one wrote.
/// </summary>
public sealed class LocationsFile
{
    /// <summary>The format name.</summary>
    public const string FormatName = "minnex.locations/1";

    readonly JsonObject raw;

    LocationsFile(JsonObject raw, IReadOnlyDictionary<string, AppLocations> apps, string? packs)
    {
        this.raw = raw;
        Apps = apps;
        Packs = packs;
    }

    /// <summary>The folder the user moved the pack store to (storage contract 1.1), as written, or null.</summary>
    public string? Packs { get; }

    /// <summary>The chosen folders by app id. Unknown app ids are kept as they are.</summary>
    public IReadOnlyDictionary<string, AppLocations> Apps { get; }

    /// <summary>An empty file: no folder chosen.</summary>
    public static LocationsFile Empty() => Parse(new JsonObject { ["format"] = FormatName, ["apps"] = new JsonObject() });

    /// <summary>Checks a parsed file. Throws <see cref="MinnexPathsException"/> <c>invalid-locations</c> for a wrong shape.</summary>
    public static LocationsFile Parse(JsonNode? value, string file = "locations.json")
    {
        MinnexPathsException Invalid(string why) => new("invalid-locations", $"{file} is not valid: {why}");
        if (value is not JsonObject obj) throw Invalid("it is not a JSON object");
        if (obj["format"] is not JsonValue format || format.GetValueKind() != JsonValueKind.String || format.GetValue<string>() != FormatName)
        {
            throw Invalid($"format must be \"{FormatName}\"");
        }

        var apps = new Dictionary<string, AppLocations>(StringComparer.Ordinal);
        var appsNode = obj["apps"];
        if (appsNode is not null && appsNode is not JsonObject) throw Invalid("apps must be an object");
        foreach (var (app, entry) in (JsonObject?)appsNode ?? [])
        {
            if (entry is not JsonObject e) throw Invalid($"apps.{app} must be an object");
            string? Folder(string key)
            {
                var node = e[key];
                if (node is null && !e.ContainsKey(key)) return null;
                if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String) return v.GetValue<string>();
                throw Invalid($"apps.{app}.{key} must be a string");
            }

            apps[app] = new AppLocations(Folder("data"), Folder("cache"));
        }

        string? packs = null;
        if (obj.ContainsKey("packs") && obj["packs"] is var packsNode)
        {
            if (packsNode is JsonValue pv && pv.GetValueKind() == JsonValueKind.String) packs = pv.GetValue<string>();
            else throw Invalid("packs must be a string");
        }

        var copy = (JsonObject)obj.DeepClone();
        copy["format"] = FormatName;
        if (!copy.ContainsKey("apps")) copy["apps"] = new JsonObject();
        return new LocationsFile(copy, apps, packs);
    }

    /// <summary>Reads <c>locations.json</c>. A missing file is an empty one.</summary>
    public static LocationsFile Read(string file)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Empty();
        }

        JsonNode? value;
        try
        {
            value = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new MinnexPathsException("invalid-locations", $"{file} is not valid: it is not JSON");
        }

        return Parse(value, file);
    }

    /// <summary>The file as JSON, with the keys this version does not know.</summary>
    public JsonObject ToJson() => (JsonObject)raw.DeepClone();

    /// <summary>Writes the file whole: a temporary file in the same folder, renamed over it.</summary>
    public static void Write(string file, LocationsFile locations)
    {
        var text = locations.raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        StorageFiles.WriteWhole(file, text);
    }

    /// <summary>
    /// Sets or clears the folders the user chose for one app and keeps everything else in the file. A folder that is
    /// cleared goes back to the default. Returns the new file.
    /// </summary>
    public static LocationsFile SetAppLocations(
        string file,
        string app,
        string? data = null,
        string? cache = null,
        bool clearData = false,
        bool clearCache = false,
        string? platform = null)
    {
        if (!MinnexApps.IsAppId(app)) throw new MinnexPathsException("unknown-app", $"Unknown Minnex app id: {app}");
        var p = PlatformPath.For(platform ?? MinnexStorage.CurrentPlatform);
        foreach (var (key, value) in new[] { ("data", data), ("cache", cache) })
        {
            if (value is not null && !p.IsAbsolute(value)) throw new MinnexPathsException("relative-path", $"The {key} folder must be an absolute path: {value}");
        }

        var json = Read(file).ToJson();
        var apps = (JsonObject)json["apps"]!;
        var existing = apps[app] as JsonObject;
        var entry = existing ?? new JsonObject();
        if (clearData) entry.Remove("data");
        else if (data is not null) entry["data"] = data;
        if (clearCache) entry.Remove("cache");
        else if (cache is not null) entry["cache"] = cache;
        if (entry.Count == 0) apps.Remove(app);
        else if (existing is null) apps[app] = entry;
        var next = Parse(json, file);
        Write(file, next);
        return next;
    }
}
