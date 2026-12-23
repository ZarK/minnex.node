using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Client;

/// <summary>The options of <see cref="AppLauncher.EnsureAppAsync"/>.</summary>
public sealed record AppLauncherOptions
{
    /// <summary>The apps folder. Default: the apps folder of contracts/storage.md, or MINNEX_APPS_DIR.</summary>
    public string? Apps { get; init; }

    /// <summary>The command that starts the MCP server, when the app record has none (or there is no record).</summary>
    public McpCommand? Command { get; init; }

    /// <summary>Variables to set for the MCP server, on top of the environment of this process.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>How long to wait for the server to start and answer initialize. Default 10 s.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for the answer to a call. Default 120 s.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>The name of the calling app, sent in initialize.</summary>
    public string ClientName { get; init; } = "Minnex.Node.Client";
}

/// <summary>
/// Starts a headless Minnex tool (Contacts, Conversations, Calendar) on demand over its stdio MCP server, so an app reaches
/// it without a server that the user starts (contracts/surfaces.md, Service launcher). The same rules as ensureApp of
/// @tjalve/minnex-node-client.
/// </summary>
public static class AppLauncher
{
    static readonly ConcurrentDictionary<string, Task<McpAppConnection>> Open = new(StringComparer.Ordinal);

    /// <summary>
    /// The command comes from the app record (<c>mcp</c>), else from <see cref="AppLauncherOptions.Command"/>. A second call
    /// in the same process returns the same connection while it is open. The server takes the app lock or sends calls to
    /// the running app itself, as <c>minnex-&lt;app&gt; mcp</c> does.
    /// </summary>
    public static Task<McpAppConnection> EnsureAppAsync(string app, AppLauncherOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new AppLauncherOptions();
        var apps = Path.GetFullPath(options.Apps ?? MinnexFolders.For(app).Apps);
        var key = $"{apps}\n{app}";
        while (true)
        {
            if (Open.TryGetValue(key, out var existing))
            {
                if (!existing.IsCompleted || (existing.IsCompletedSuccessfully && !existing.Result.Closed)) return existing;
                Open.TryRemove(new KeyValuePair<string, Task<McpAppConnection>>(key, existing));
                continue;
            }
            // A closed connection removes only its own entry, never a newer connection under the same key.
            Task<McpAppConnection>? created = null;
            created = ConnectAsync(app, apps, options, () => Open.TryRemove(new KeyValuePair<string, Task<McpAppConnection>>(key, created!)), cancellationToken);
            if (Open.TryAdd(key, created)) return created;
        }
    }

    static async Task<McpAppConnection> ConnectAsync(string app, string apps, AppLauncherOptions options, Action forget, CancellationToken ct)
    {
        try
        {
            var record = ServiceLauncher.ReadAppRecord(apps, app);
            if (record?.Kind == "service") throw new NodeApiException(400, "invalid_input", $"{app} is a service; use its own client.", "app");
            var command = options.Command ?? record?.Mcp
                ?? throw new NodeApiException(503, "unavailable", record is null ? $"{app} is not installed: it has no app record." : $"The app record of {app} names no MCP command.");
            var connection = new McpAppConnection(app, record, command, options, forget);
            try
            {
                await connection.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return connection;
        }
        catch
        {
            forget();
            throw;
        }
    }

    /// <summary>
    /// The program and arguments for a command. A bare name is looked up on PATH (with PATHEXT on Windows). A Windows
    /// command script (.cmd, .bat; npm writes one for each installed command) runs through cmd.exe; its arguments may not
    /// hold characters that cmd.exe reads. For cmd.exe the arguments are one command line (<c>Raw</c>), passed as it is,
    /// because cmd.exe does not read the quoting of other programs.
    /// </summary>
    internal static (string FileName, IReadOnlyList<string> Args, string? Raw) Resolve(string command, IReadOnlyList<string> args)
    {
        var path = command;
        if (!Path.IsPathRooted(command) && command.IndexOfAny(['/', '\\']) < 0)
        {
            var extensions = OperatingSystem.IsWindows()
                ? (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
                : [""];
            var found = (System.Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(dir => (Path.HasExtension(command) ? [""] : extensions).Select(ext => Path.Combine(dir, command + ext)))
                .FirstOrDefault(File.Exists);
            path = found ?? throw new NodeApiException(503, "unavailable", $"{command} is not on PATH.");
        }
        var extension = Path.GetExtension(path);
        if (OperatingSystem.IsWindows() && (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var part in args.Prepend(path))
                if (part.IndexOfAny(['"', '%', '^', '&', '|', '<', '>', '!', '\r', '\n']) >= 0)
                    throw new NodeApiException(400, "invalid_input", $"The command script {path} cannot take the argument {part}.");
            var line = string.Join(' ', args.Prepend(path).Select(a => $"\"{a}\""));
            return (System.Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", [], $"/d /s /c \"{line}\"");
        }
        return (path, args, null);
    }
}

/// <summary>A headless Minnex tool reached over its stdio MCP server (JSON-RPC, one message per line).</summary>
public sealed class McpAppConnection : IAsyncDisposable
{
    const string ProtocolVersion = "2025-06-18";

    readonly AppLauncherOptions _options;
    readonly Action _forget;
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    readonly SemaphoreSlim _write = new(1, 1);
    readonly StringBuilder _stderr = new();
    Process? _process;
    long _nextId;
    int _closed;

    internal McpAppConnection(string app, AppRecord? record, McpCommand command, AppLauncherOptions options, Action forget)
    {
        App = app;
        Record = record;
        Command = command;
        _options = options;
        _forget = forget;
    }

    public string App { get; }

    /// <summary>The app record, when the tool has one.</summary>
    public AppRecord? Record { get; }

    /// <summary>The command that runs the MCP server.</summary>
    public McpCommand Command { get; }

    /// <summary>The process of the MCP server.</summary>
    public int Pid => _process?.Id ?? 0;

    /// <summary>The server's answer to initialize: <c>serverInfo</c>, <c>capabilities</c>, <c>instructions</c>.</summary>
    public JsonObject? Server { get; private set; }

    public bool Closed => Volatile.Read(ref _closed) == 1;

    internal async Task StartAsync(CancellationToken ct)
    {
        var (fileName, args, raw) = AppLauncher.Resolve(Command.Command, Command.Args);
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        if (raw is not null) info.Arguments = raw;
        else foreach (var a in args) info.ArgumentList.Add(a);
        foreach (var (k, v) in _options.Environment ?? new Dictionary<string, string>()) info.Environment[k] = v;
        try
        {
            _process = Process.Start(info) ?? throw new NodeApiException(503, "unavailable", $"minnex-{App} mcp could not start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new NodeApiException(503, "unavailable", $"minnex-{App} mcp could not start ({Command.Command}): {e.Message}");
        }
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr) { if (_stderr.Length < 8000) _stderr.AppendLine(e.Data); }
        };
        _process.BeginErrorReadLine();
        _ = Task.Run(ReadLoopAsync, CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.StartTimeout);
        try
        {
            Server = await RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = _options.ClientName, ["version"] = typeof(McpAppConnection).Assembly.GetName().Version?.ToString(3) ?? "0.9.0" },
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NodeApiException(503, "unavailable", $"minnex-{App} mcp did not answer within {_options.StartTimeout.TotalSeconds:0} s. {StandardError()}".Trim());
        }
        await NotifyAsync("notifications/initialized", ct).ConfigureAwait(false);
    }

    /// <summary>The tools of the server (tools/list, every page).</summary>
    public async Task<IReadOnlyList<JsonObject>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var tools = new List<JsonObject>();
        string? cursor = null;
        do
        {
            var result = await RequestAsync("tools/list", cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }, cancellationToken).ConfigureAwait(false);
            foreach (var tool in result["tools"]?.AsArray() ?? []) if (tool is JsonObject o) tools.Add(o);
            cursor = result["nextCursor"]?.GetValue<string>();
        } while (cursor is not null);
        return tools;
    }

    /// <summary>Calls one tool by its MCP name, for example <c>contacts_people_list</c>. Returns the tool result.</summary>
    public Task<JsonObject> CallToolAsync(string name, JsonObject? arguments = null, CancellationToken cancellationToken = default) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments ?? new JsonObject() }, cancellationToken);

    /// <summary>
    /// Runs a capability by its id (<c>contacts.people.list</c>) and returns its output. A tool error throws
    /// <see cref="NodeApiException"/> with the app's error body.
    /// </summary>
    public async Task<JsonNode?> CallAsync(string capabilityId, JsonObject? input = null, CancellationToken cancellationToken = default)
    {
        var result = await CallToolAsync(capabilityId.Replace('.', '_'), input, cancellationToken).ConfigureAwait(false);
        var text = result["content"]?.AsArray().OfType<JsonObject>().FirstOrDefault(c => c["type"]?.GetValue<string>() == "text")?["text"]?.GetValue<string>() ?? "null";
        JsonNode? value;
        try { value = JsonNode.Parse(text); } catch (JsonException) { value = JsonValue.Create(text); }
        if (result["isError"]?.GetValue<bool>() == true)
        {
            var error = value?["error"];
            throw new NodeApiException(422, error?["code"]?.GetValue<string>() ?? "rejected", error?["message"]?.GetValue<string>() ?? text,
                error?["field"]?.GetValue<string>(), error?["hint"]?.GetValue<string>());
        }
        return value;
    }

    async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        if (Closed) throw new NodeApiException(503, "unavailable", $"The MCP server of {App} has stopped.");
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.CallTimeout);
            var message = await answer.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (message["error"] is JsonObject error)
                throw new NodeApiException(502, "mcp_error", $"{method}: {error["message"]?.GetValue<string>() ?? error.ToJsonString()}");
            return message["result"] as JsonObject ?? new JsonObject();
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    Task NotifyAsync(string method, CancellationToken ct) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, ct);

    async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var input = _process!.StandardInput;
            await input.WriteAsync(message.ToJsonString() + "\n").ConfigureAwait(false);
            await input.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException e)
        {
            throw new NodeApiException(503, "unavailable", $"The MCP server of {App} has stopped: {e.Message} {StandardError()}".Trim());
        }
        finally
        {
            _write.Release();
        }
    }

    async Task ReadLoopAsync()
    {
        var output = _process!.StandardOutput;
        try
        {
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { continue; }
                if (message is null) continue;
                var hasMethod = message["method"] is not null;
                if (message["id"] is JsonValue idValue && !hasMethod)
                {
                    if (idValue.TryGetValue<long>(out var id) && _pending.TryGetValue(id, out var waiter)) waiter.TrySetResult(message);
                    continue;
                }
                if (hasMethod && message["id"] is { } requestId)
                {
                    // A request from the server: answer ping; refuse the others (this client offers no capabilities).
                    var reply = message["method"]!.GetValue<string>() == "ping"
                        ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["result"] = new JsonObject() }
                        : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Not supported by this client." } };
                    try { await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false); } catch (NodeApiException) { }
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            MarkClosed();
            var gone = new NodeApiException(503, "unavailable", $"The MCP server of {App} has stopped. {StandardError()}".Trim());
            foreach (var waiter in _pending.Values) waiter.TrySetException(gone);
        }
    }

    string StandardError()
    {
        lock (_stderr) return _stderr.ToString().Trim();
    }

    void MarkClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _forget();
    }

    /// <summary>Ends the MCP server: closes its input, waits up to 3 s for it to exit, then stops it.</summary>
    public async ValueTask DisposeAsync()
    {
        MarkClosed();
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                try { _process.StandardInput.Close(); } catch (IOException) { }
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { _process.Kill(entireProcessTree: true); }
            }
        }
        catch (InvalidOperationException) { }
        _process.Dispose();
        _write.Dispose();
    }
}
