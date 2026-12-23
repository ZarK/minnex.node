using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tjalve.Minnex.Storage.Surfaces;

/// <summary>Whether an app is installed and runs.</summary>
public enum AppState
{
    /// <summary>No app record.</summary>
    NotInstalled,

    /// <summary>The record says it is stopped, or the record is stale.</summary>
    Stopped,

    /// <summary>It runs.</summary>
    Running,
}

/// <summary>What <see cref="MinnexAppDiscovery.DiscoverAsync"/> found.</summary>
/// <param name="App">The app id.</param>
/// <param name="State">The state.</param>
/// <param name="Record">The record, when the app is installed.</param>
/// <param name="Stale">Why a record with <c>running</c> set counts as stopped.</param>
/// <param name="Unresponsive">
/// True when the process of the record runs but <c>GET /health</c> did not answer in time. The app may be busy rather
/// than gone, so a caller must not act as if it were stopped, for example by writing its database.
/// </param>
public sealed record Discovery(string App, AppState State, AppRecord? Record, string? Stale = null, bool Unresponsive = false);

/// <summary>Finds installed Minnex apps through their app records (contracts/surfaces.md, App record, reader rules).</summary>
public static class MinnexAppDiscovery
{
    /// <summary>
    /// Finds an app by the reader rules: a missing record is not installed; <c>running</c> null, a gone process, or a
    /// <c>/health</c> that fails or names another app is stopped. A socket endpoint (Minnex.Node) is checked by its
    /// process; <see cref="MinnexAppClient.HealthAsync"/> calls its <c>/health</c>.
    /// </summary>
    public static async Task<Discovery> DiscoverAsync(string app, string? apps = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var record = AppRecord.Read(app, apps);
        if (record is null) return new Discovery(app, AppState.NotInstalled, null);
        if (record.Running is not { } running) return new Discovery(app, AppState.Stopped, record);
        Discovery Stopped(string why, bool unresponsive = false) => new(app, AppState.Stopped, record, why, unresponsive);
        if (!MinnexStorage.ProcessCanHaveWritten(running.Pid, running.StartedAt)) return Stopped($"The process {running.Pid} is gone, or the number belongs to another program now.");
        if (running.Url is not null)
        {
            using var client = MinnexAppClient.HttpFor(record, timeout ?? TimeSpan.FromSeconds(2), out var baseAddress);
            try
            {
                using var answer = await client.GetAsync(new Uri(baseAddress, "/health"), cancellationToken).ConfigureAwait(false);
                var text = await answer.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var health = TryParse(text) as JsonObject;
                if ((int)answer.StatusCode != 200 || TextOf(health?["status"]) != "ok") return Stopped($"GET /health answered {(int)answer.StatusCode}.");
                var named = TextOf(health?["app"]);
                if (named != app) return Stopped($"GET /health names the app {named ?? "null"}.");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Connected or not, no answer came in time: the process runs, so it may be busy.
                return Stopped("GET /health did not answer in time.", unresponsive: true);
            }
            catch (HttpRequestException ex)
            {
                return Stopped($"GET /health failed: {ex.Message}");
            }
        }

        return new Discovery(app, AppState.Running, record);
    }

    /// <summary>All app records in the apps folder, each with its state. A record that cannot be read is left out.</summary>
    public static async Task<IReadOnlyList<Discovery>> DiscoverAllAsync(string? apps = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var folder = apps ?? AppRecord.AppsFolder();
        if (!Directory.Exists(folder)) return [];
        var names = Directory.EnumerateFiles(folder, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n is not null && System.Text.RegularExpressions.Regex.IsMatch(n, "^[a-z][a-z0-9]*$"))
            .Order(StringComparer.Ordinal)
            .ToList();
        var found = new List<Discovery>();
        foreach (var name in names)
        {
            try
            {
                found.Add(await DiscoverAsync(name!, folder, timeout, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
            {
                // A record that cannot be read is left out.
            }
        }

        return found;
    }

    /// <summary>Connects to a running app through its record. Throws <see cref="SurfaceException"/> <c>unavailable</c> when it does not run.</summary>
    public static async Task<MinnexAppClient> ConnectAsync(string app, string? apps = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var found = await DiscoverAsync(app, apps, null, cancellationToken).ConfigureAwait(false);
        if (found.State != AppState.Running)
        {
            throw new SurfaceException(
                "unavailable",
                $"{app} {(found.State == AppState.NotInstalled ? "is not installed" : "does not run")}." + (found.Stale is null ? "" : $" {found.Stale}"),
                hint: found.State == AppState.Stopped ? $"Start it with minnex-{app} open." : null);
        }

        return new MinnexAppClient(found.Record!, timeout ?? TimeSpan.FromMinutes(2));
    }

    /// <summary>The string of a JSON value, or null when it is missing or not a string.</summary>
    internal static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    internal static JsonNode? TryParse(string text)
    {
        try
        {
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// A small client for one running Minnex app or service, made from its app record. Over HTTP it sends the Bearer token
/// from the record's token file; over Minnex.Node's pipe or socket it needs no token, because the OS lets only the current
/// account open it (contracts/node-api.md, Transport). The token is read once and never put in a URL.
/// </summary>
public sealed class MinnexAppClient : IDisposable
{
    readonly HttpClient http;

    internal MinnexAppClient(AppRecord record, TimeSpan timeout)
    {
        Record = record;
        http = HttpFor(record, timeout, out var baseAddress);
        BaseAddress = baseAddress;
        if (record.Running?.TokenFile is { } tokenFile)
        {
            var token = File.ReadAllText(tokenFile).Trim();
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
    }

    /// <summary>The app id.</summary>
    public string App => Record.App;

    /// <summary>The record the client was made from.</summary>
    public AppRecord Record { get; }

    /// <summary><c>http://127.0.0.1:&lt;port&gt;</c>, or <c>http://localhost</c> over a pipe or socket.</summary>
    public Uri BaseAddress { get; }

    /// <summary>An HttpClient for the endpoint of a record: TCP for a URL, the named pipe or Unix socket for a socket.</summary>
    internal static HttpClient HttpFor(AppRecord record, TimeSpan timeout, out Uri baseAddress)
    {
        var running = record.Running ?? throw new SurfaceException("unavailable", $"{record.App} does not run.");
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = timeout };
        if (running.Socket is { } socket)
        {
            if (socket.StartsWith(@"\\.\pipe\", StringComparison.Ordinal))
            {
                var pipeName = socket[@"\\.\pipe\".Length..];
                handler.ConnectCallback = async (_, ct) =>
                {
                    var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try
                    {
                        await stream.ConnectAsync(ct).ConfigureAwait(false);
                        return stream;
                    }
                    catch
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                };
            }
            else
            {
                handler.ConnectCallback = async (_, ct) =>
                {
                    var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct).ConfigureAwait(false);
                        return new NetworkStream(unix, ownsSocket: true);
                    }
                    catch
                    {
                        unix.Dispose();
                        throw;
                    }
                };
            }

            // The Host header over the pipe or socket is localhost (contracts/node-api.md).
            baseAddress = new Uri("http://localhost");
            return new HttpClient(handler) { BaseAddress = baseAddress, Timeout = timeout };
        }
        else
        {
            handler.EnableMultipleHttp2Connections = true;
            baseAddress = new Uri(running.Url!);
            return new HttpClient(handler)
            {
                BaseAddress = baseAddress,
                Timeout = timeout,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
        }
    }

    /// <summary>Sends a request and returns the JSON answer. A status that is not 2xx throws <see cref="SurfaceException"/> with the app's error body.</summary>
    public async Task<JsonNode?> SendAsync(HttpMethod method, string route, JsonNode? body = null, CancellationToken cancellationToken = default)
    {
        // Only a path on the app itself: an absolute URL would send the Bearer token to another host.
        if (!route.StartsWith('/') || route.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"The route must be a path that starts with one /: {route}", nameof(route));
        }

        using var request = new HttpRequestMessage(method, new Uri(route, UriKind.Relative))
        {
            Version = http.DefaultRequestVersion,
            VersionPolicy = http.DefaultVersionPolicy,
        };
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage answer;
        try
        {
            answer = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SurfaceException("unavailable", $"{App} could not be reached: {ex.Message}", hint: "Read the app record again; the app may have stopped or restarted.");
        }

        using (answer)
        {
            var text = await answer.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? value = null;
            if (text.Length > 0)
            {
                try
                {
                    value = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    throw new SurfaceException("internal", $"{App} answered {route} with status {(int)answer.StatusCode} and a body that is not JSON.");
                }
            }

            if (!answer.IsSuccessStatusCode) throw SurfaceException.FromBody(value, (int)answer.StatusCode);
            return value;
        }
    }

    /// <summary><c>GET /health</c>: <c>{ "status": "ok", "app", "version" }</c>. Throws when it fails or names another app.</summary>
    public async Task<JsonObject> HealthAsync(CancellationToken cancellationToken = default)
    {
        var health = await SendAsync(HttpMethod.Get, "/health", cancellationToken: cancellationToken).ConfigureAwait(false) as JsonObject
            ?? throw new SurfaceException("internal", $"{App} answered /health without a JSON object.");
        if (MinnexAppDiscovery.TextOf(health["status"]) != "ok") throw new SurfaceException("unavailable", $"{App} is not healthy: {health.ToJsonString()}");
        var named = MinnexAppDiscovery.TextOf(health["app"]);
        if (named != App) throw new SurfaceException("unavailable", $"/health names the app {named ?? "null"}, not {App}: the record is stale.");
        return health;
    }

    /// <summary>Runs a capability through <c>POST /api/v1/&lt;id&gt;</c>.</summary>
    public Task<JsonNode?> CallAsync(string id, JsonNode? input = null, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"/api/v1/{Uri.EscapeDataString(id)}", input ?? new JsonObject(), cancellationToken);

    /// <summary><c>GET /api/v1</c>: the app's capabilities.</summary>
    public Task<JsonNode?> CapabilitiesAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "/api/v1", cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public void Dispose() => http.Dispose();
}
