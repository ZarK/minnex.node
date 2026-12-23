using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Node.Host.Packs;

/// <summary>An error of the pack store, with the HTTP status and the error code of the Node contract.</summary>
public sealed class PackException(int status, string code, string message, string? hint = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;
}

/// <summary>
/// The license texts that the user accepted: <c>acceptances.json</c> in the data folder of Node (~/Minnex/Node), in
/// the format <c>minnex.acceptances/1</c> (minnex.core schemas/packs/acceptances.json). An acceptance is a decision of
/// the user, so it lives with the user's data, not in the pack store. It is for one pack and one text hash: a new
/// version with the same text needs no new acceptance, a changed text needs a new one.
/// </summary>
public sealed class Acceptances(string dataFolder)
{
    public const string FileName = "acceptances.json";
    public const string FormatId = "minnex.acceptances/1";

    static readonly Regex AppPattern = new("^[a-z][a-z0-9]*$", RegexOptions.CultureInvariant);
    static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    static readonly Lock Gate = new();

    public string FilePath { get; } = Path.Combine(dataFolder, FileName);

    public sealed record Entry(string Pack, string Version, string TextSha256, DateTime AcceptedAt, string App);

    sealed record FileBody(string Format, List<Entry> Acceptances);

    public bool IsAccepted(string pack, string textSha256) =>
        Read().Any(entry => entry.Pack == pack && entry.TextSha256 == textSha256);

    public IReadOnlyList<Entry> Read()
    {
        lock (Gate)
        {
            return ReadFile().Acceptances;
        }
    }

    /// <summary>Records an acceptance. Accepting the same text again keeps the first record.</summary>
    public Entry Add(string pack, string version, string? textSha256, string? app, DateTime now)
    {
        if (!AppPattern.IsMatch(app ?? "")) throw new PackException(400, "invalid_input", $"app must be an app id: '{app}'.");
        if (!Sha256Pattern.IsMatch(textSha256 ?? "")) throw new PackException(400, "invalid_input", "textSha256 must be 64 lowercase hex characters.");
        lock (Gate)
        {
            var body = ReadFile();
            var existing = body.Acceptances.FirstOrDefault(entry => entry.Pack == pack && entry.TextSha256 == textSha256);
            if (existing is not null) return existing;
            var entry = new Entry(pack, version, textSha256!, DateTime.SpecifyKind(now.ToUniversalTime(), DateTimeKind.Utc), app!);
            body.Acceptances.Add(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = $"{FilePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(body, NodeJson.Indented) + "\n");
            File.Move(temp, FilePath, overwrite: true);
            return entry;
        }
    }

    FileBody ReadFile()
    {
        if (!File.Exists(FilePath)) return new FileBody(FormatId, []);
        FileBody? body;
        try
        {
            body = JsonSerializer.Deserialize<FileBody>(File.ReadAllText(FilePath), NodeJson.Options);
        }
        catch (JsonException e)
        {
            throw new PackException(500, "invalid_acceptances", $"{FilePath} is not valid {FormatId} JSON: {e.Message}");
        }
        if (body is null || body.Format != FormatId || body.Acceptances is null)
            throw new PackException(500, "invalid_acceptances", $"{FilePath} must have \"format\": \"{FormatId}\" and a list \"acceptances\".");
        return body;
    }
}
