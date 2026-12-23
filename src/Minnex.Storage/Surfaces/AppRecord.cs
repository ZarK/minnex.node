using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// An error with the code, status, field and hint of the one error body of contracts/surfaces.md
/// (<c>{ "error": { "code", "message", "field", "hint" } }</c>).
/// </summary>
public sealed class SurfaceException : Exception
{
    static readonly Dictionary<string, int> Statuses = new(StringComparer.Ordinal)
    {
        ["invalid_input"] = 400,
        ["invalid_json"] = 400,
        ["unauthorized"] = 401,
        ["invalid_origin"] = 403,
        ["forbidden"] = 403,
        ["not_found"] = 404,
        ["unknown_capability"] = 404,
        ["method_not_allowed"] = 405,
        ["conflict"] = 409,
        ["too_large"] = 413,
        ["unsupported_media_type"] = 415,
        ["invalid_host"] = 421,
        ["rejected"] = 422,
        ["internal"] = 500,
        ["unavailable"] = 503,
    };

    /// <summary>Makes the exception. The status defaults to the status of the code, or 422 for a code of the app's own.</summary>
    public SurfaceException(string code, string message, string? field = null, string? hint = null, int? status = null) : base(message)
    {
        Code = code;
        Field = field;
        Hint = hint;
        Status = status ?? Statuses.GetValueOrDefault(code, 422);
    }

    /// <summary>The snake_case error code.</summary>
    public string Code { get; }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The input field that is wrong, or null.</summary>
    public string? Field { get; }

    /// <summary>How to fix the call, or null.</summary>
    public string? Hint { get; }

    /// <summary>The error body.</summary>
    public JsonObject Body()
    {
        var error = new JsonObject { ["code"] = Code, ["message"] = Message };
        if (!string.IsNullOrEmpty(Field)) error["field"] = Field;
        if (!string.IsNullOrEmpty(Hint)) error["hint"] = Hint;
        return new JsonObject { ["error"] = error };
    }

    /// <summary>The exception for an error body that a client received with <paramref name="status"/>.</summary>
    public static SurfaceException FromBody(JsonNode? body, int status)
    {
        if (body?["error"] is JsonObject error && error["code"] is JsonValue code && error["message"] is JsonValue message
            && code.GetValueKind() == JsonValueKind.String && message.GetValueKind() == JsonValueKind.String)
        {
            return new SurfaceException(code.GetValue<string>(), message.GetValue<string>(), Text(error["field"]), Text(error["hint"]), status);
        }

        return new SurfaceException(status >= 500 ? "internal" : "rejected", $"The app answered with status {status} and no error body.", status: status);
    }

    static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}

/// <summary>The command that starts an app's stdio MCP server.</summary>
public sealed record McpCommand(string Command, IReadOnlyList<string> Args);

/// <summary>
/// Where a running app listens: <see cref="Url"/> and <see cref="TokenFile"/> for HTTP on 127.0.0.1, or
/// <see cref="Socket"/> for Minnex.Node (a named pipe on Windows, a Unix socket elsewhere).
/// </summary>
public sealed record RunningInfo(int Pid, string StartedAt, string? Url, string? TokenFile, string? Socket);

/// <summary>The app record <c>&lt;apps&gt;/&lt;app&gt;.json</c> (<c>minnex.app/1</c>, schemas/surfaces/app.json).</summary>
public sealed partial record AppRecord(
    string App,
    string Name,
    string Kind,
    string Version,
    string Executable,
    McpCommand? Mcp,
    RunningInfo? Running,
    IReadOnlyList<string>? Args = null)
{
    /// <summary>The format name.</summary>
    public const string FormatName = "minnex.app/1";

    [GeneratedRegex("^[a-z][a-z0-9]*$")]
    private static partial Regex AppIdPattern();

    [GeneratedRegex(@"^http://127\.0\.0\.1:[0-9]{1,5}$")]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"^(\\\\\.\\pipe\\[^\\/]+|/.+)$")]
    private static partial Regex SocketPattern();

    static SurfaceException Invalid(string field, string why) =>
        new("invalid_input", $"The app record is not valid: {field}: {why}", field);

    static string RequiredText(JsonObject obj, string key, string prefix, bool nonEmpty = true)
    {
        var field = prefix + key;
        if (obj[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.String) throw Invalid(field, "must be a string");
        var text = v.GetValue<string>();
        if (nonEmpty && text.Length == 0) throw Invalid(field, "must not be empty");
        return text;
    }

    static string? OptionalText(JsonObject obj, string key, string prefix)
    {
        if (!obj.ContainsKey(key)) return null;
        return RequiredText(obj, key, prefix);
    }

    static void OnlyKeys(JsonObject obj, string prefix, params string[] keys)
    {
        foreach (var (key, _) in obj)
        {
            if (Array.IndexOf(keys, key) < 0) throw Invalid(prefix + key, "is not a field of the record");
        }
    }

    /// <summary>Checks a parsed record. Throws <see cref="SurfaceException"/> <c>invalid_input</c> naming the first wrong field.</summary>
    public static AppRecord Parse(JsonNode? value)
    {
        var obj = value as JsonObject;
        var format = obj?["format"] is JsonValue f && f.GetValueKind() == JsonValueKind.String ? f.GetValue<string>() : null;
        if (obj is null || format != FormatName)
        {
            throw new SurfaceException("invalid_input", $"The app record format is {(format is null ? "missing" : $"\"{format}\"")}, not {FormatName}.", "format");
        }

        OnlyKeys(obj, "", "format", "app", "name", "kind", "version", "executable", "args", "mcp", "running");
        var app = RequiredText(obj, "app", "");
        if (!AppIdPattern().IsMatch(app)) throw Invalid("app", "must be an app id ([a-z][a-z0-9]*)");
        var name = RequiredText(obj, "name", "");
        var kind = RequiredText(obj, "kind", "");
        if (kind is not ("app" or "service" or "tool")) throw Invalid("kind", "must be app, service or tool");
        var version = RequiredText(obj, "version", "");
        var executable = RequiredText(obj, "executable", "");

        IReadOnlyList<string>? recordArgs = null;
        if (obj.ContainsKey("args"))
        {
            if (obj["args"] is not JsonArray rawArgs || rawArgs.Any(a => a is not JsonValue av || av.GetValueKind() != JsonValueKind.String))
            {
                throw Invalid("args", "must be a list of strings");
            }

            recordArgs = rawArgs.Select(a => a!.GetValue<string>()).ToArray();
        }

        McpCommand? mcp = null;
        if (obj.ContainsKey("mcp"))
        {
            if (obj["mcp"] is not JsonObject m) throw Invalid("mcp", "must be an object");
            OnlyKeys(m, "mcp.", "command", "args");
            var command = RequiredText(m, "command", "mcp.");
            if (m["args"] is not JsonArray args || args.Any(a => a is not JsonValue av || av.GetValueKind() != JsonValueKind.String))
            {
                throw Invalid("mcp.args", "must be a list of strings");
            }

            mcp = new McpCommand(command, args.Select(a => a!.GetValue<string>()).ToArray());
        }

        if (!obj.ContainsKey("running")) throw Invalid("running", "is required (null when the app is stopped)");
        RunningInfo? running = null;
        if (obj["running"] is not null)
        {
            if (obj["running"] is not JsonObject r) throw Invalid("running", "must be an object or null");
            OnlyKeys(r, "running.", "pid", "startedAt", "url", "tokenFile", "socket");
            if (r["pid"] is not JsonValue pidValue || pidValue.GetValueKind() != JsonValueKind.Number || !pidValue.TryGetValue<int>(out var pid) || pid < 1)
            {
                throw Invalid("running.pid", "must be a whole number of 1 or more");
            }

            var startedAt = RequiredText(r, "startedAt", "running.");
            if (!DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) || !startedAt.Contains('T', StringComparison.Ordinal))
            {
                throw Invalid("running.startedAt", "must be an ISO 8601 time");
            }

            var url = OptionalText(r, "url", "running.");
            if (url is not null && !UrlPattern().IsMatch(url)) throw Invalid("running.url", "must be http://127.0.0.1:<port>");
            var tokenFile = OptionalText(r, "tokenFile", "running.");
            var socket = OptionalText(r, "socket", "running.");
            if (socket is not null && !SocketPattern().IsMatch(socket))
            {
                throw Invalid("running.socket", @"must be a Windows named pipe (\\.\pipe\<name>) or an absolute Unix socket path");
            }

            var http = url is not null && tokenFile is not null && socket is null;
            var pipe = socket is not null && url is null;
            if (!http && !pipe) throw Invalid("running", "needs url and tokenFile, or socket alone");
            running = new RunningInfo(pid, startedAt, url, tokenFile, socket);
        }

        return new AppRecord(app, name, kind, version, executable, mcp, running, recordArgs);
    }

    /// <summary>Serializes this record as a validated <c>minnex.app/1</c> JSON object.</summary>
    /// <exception cref="SurfaceException"><c>invalid_input</c> when any field breaks the contract.</exception>
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = FormatName,
            ["app"] = App,
            ["name"] = Name,
            ["kind"] = Kind,
            ["version"] = Version,
            ["executable"] = Executable,
        };
        if (Args is not null)
        {
            if (Args.Any(a => a is null)) throw Invalid("args", "must be a list of strings");
            var arr = new JsonArray();
            foreach (var arg in Args) arr.Add((JsonNode?)JsonValue.Create(arg));
            obj["args"] = arr;
        }

        if (Mcp is not null)
        {
            if (Mcp.Args is null || Mcp.Args.Any(a => a is null)) throw Invalid("mcp.args", "must be a list of strings");
            var mcpArgs = new JsonArray();
            foreach (var arg in Mcp.Args) mcpArgs.Add((JsonNode?)JsonValue.Create(arg));
            obj["mcp"] = new JsonObject
            {
                ["command"] = Mcp.Command,
                ["args"] = mcpArgs,
            };
        }

        if (Running is null)
        {
            obj["running"] = null;
        }
        else
        {
            var running = new JsonObject
            {
                ["pid"] = Running.Pid,
                ["startedAt"] = Running.StartedAt,
            };
            if (Running.Url is not null) running["url"] = Running.Url;
            if (Running.TokenFile is not null) running["tokenFile"] = Running.TokenFile;
            if (Running.Socket is not null) running["socket"] = Running.Socket;
            obj["running"] = running;
        }

        _ = Parse(obj);
        return obj;
    }

    /// <summary>Writes <c>&lt;apps&gt;/&lt;app&gt;.json</c> atomically through a temporary file in the same folder.</summary>
    public static void Write(AppRecord record, string? apps = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var obj = record.ToJson();
        StorageFiles.WriteWhole(PathOf(record.App, apps), obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>The apps folder of this user (contracts/storage.md; <c>MINNEX_APPS_DIR</c> overrides it).</summary>
    public static string AppsFolder() => MinnexStorage.Paths(new MinnexPathsInput
    {
        App = "node",
        Platform = MinnexStorage.CurrentPlatform,
        Env = MinnexStorage.CurrentEnvironment(),
        Home = MinnexStorage.CurrentHome(),
    }).Apps;

    /// <summary><c>&lt;apps&gt;/&lt;app&gt;.json</c>.</summary>
    /// <exception cref="SurfaceException"><c>invalid_input</c> when <paramref name="app"/> is not an app id, so that no other file is read.</exception>
    public static string PathOf(string app, string? apps = null)
    {
        if (!AppIdPattern().IsMatch(app)) throw new SurfaceException("invalid_input", $"Not an app id ([a-z][a-z0-9]*): {app}", "app");
        return Path.Combine(apps ?? AppsFolder(), $"{app}.json");
    }

    /// <summary>Reads <c>&lt;apps&gt;/&lt;app&gt;.json</c>; null when it is missing, because the app is not installed.</summary>
    public static AppRecord? Read(string app, string? apps = null)
    {
        string text;
        try
        {
            text = File.ReadAllText(PathOf(app, apps));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new SurfaceException("invalid_input", $"The app record {app}.json is not JSON.");
        }

        var record = Parse(node);
        if (record.App != app) throw new SurfaceException("invalid_input", $"The record {app}.json names the app {record.App}.", "app");
        return record;
    }
}
