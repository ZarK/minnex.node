using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Client;

/// <summary>
/// Where a running service listens: the named pipe or Unix socket of Minnex.Node (node-api.md, Transport), or a
/// loopback URL with its token (contracts/surfaces.md).
/// </summary>
public sealed record NodeEndpoint
{
    NodeEndpoint(string? socket, Uri? url, string? token)
    {
        Socket = socket;
        Url = url;
        Token = token;
    }

    /// <summary><c>\\.\pipe\&lt;name&gt;</c> on Windows, or the absolute path of a Unix socket.</summary>
    public string? Socket { get; }

    /// <summary>A loopback URL, for example <c>http://127.0.0.1:53124</c>.</summary>
    public Uri? Url { get; }

    /// <summary>The token of a loopback URL.</summary>
    public string? Token { get; }

    public static NodeEndpoint ForSocket(string socket) => new(socket, null, null);

    public static NodeEndpoint ForUrl(Uri url, string token) => new(null, url, token);

    public override string ToString() => Socket is not null ? "pipe or socket of the app record" : $"{Url}";
}

/// <summary>A failed call: the HTTP status and the one error body of contracts/surfaces.md.</summary>
public sealed class NodeApiException(int status, string code, string message, string? field = null, string? hint = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
    public string? Hint { get; } = hint;
}

/// <summary>A server-sent event. <see cref="Data"/> is the parsed JSON when the data is JSON.</summary>
public sealed record NodeEvent(string Event, string Text, JsonNode? Data);

/// <summary>A binary response: the bytes, their media type, and the response headers.</summary>
public sealed record NodeBinary(string MediaType, byte[] Bytes, IReadOnlyDictionary<string, string> Headers);

/// <summary>The options of <see cref="NodeApi"/>.</summary>
public sealed record NodeApiOptions
{
    /// <summary>
    /// Finds the endpoint again: after a connection fails, or when Node answers 503 draining (a newer copy takes over).
    /// <see cref="NodeApi.EnsureNodeAsync"/> sets it, so the client follows Node across restarts.
    /// </summary>
    public Func<CancellationToken, Task<NodeEndpoint>>? Reconnect { get; init; }

    /// <summary>Gives up on a call when no answer comes in this time. Default 60 s.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>What the launcher did to reach Node.</summary>
    public Launch? Launch { get; init; }
}

/// <summary>
/// The Minnex.Node API over the pipe or socket of the app record. Every operation of openapi/node.v1.yaml is a method
/// (generated). A failed call throws <see cref="NodeApiException"/>.
/// </summary>
public sealed partial class NodeApi : IDisposable
{
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    readonly NodeApiOptions _options;
    readonly object _gate = new();
    HttpClient _http;
    // Every client this NodeApi made. A reconnect keeps the old one, so the calls that it still runs at a draining Node
    // finish there; Dispose ends them all.
    readonly List<HttpClient> _clients = [];
    // The client of the Node that granted each lease. A lease lives in that Node only, and a draining Node still serves
    // it (node-api.md, Drain), so the calls on a lease stay there after this NodeApi follows a newer copy.
    readonly Dictionary<string, HttpClient> _leases = new(StringComparer.Ordinal);

    public NodeApi(NodeEndpoint endpoint, NodeApiOptions? options = null)
    {
        _options = options ?? new NodeApiOptions();
        Endpoint = endpoint;
        _http = CreateHttp(endpoint, _options.Timeout);
        _clients.Add(_http);
    }

    /// <summary>The endpoint that the client uses now.</summary>
    public NodeEndpoint Endpoint { get; private set; }

    /// <summary>What the launcher did to reach Node, when <see cref="EnsureNodeAsync"/> made this client.</summary>
    public Launch? Launch => _options.Launch;

    /// <summary>
    /// Makes sure that Minnex.Node runs and returns a client for it (contracts/surfaces.md, Service launcher): reads the
    /// app record node.json, checks the process and GET /health over the pipe or socket that it names, starts the
    /// newest installed copy when none runs, and lets a newer copy take over while the older one drains. It waits at most
    /// 10 s for a start.
    /// </summary>
    public static async Task<NodeApi> EnsureNodeAsync(LauncherOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new LauncherOptions();
        var launch = await ServiceLauncher.EnsureServiceAsync("node", options, cancellationToken).ConfigureAwait(false);
        return new NodeApi(launch.Endpoint, new NodeApiOptions
        {
            Launch = launch,
            Reconnect = async ct => (await ServiceLauncher.EnsureServiceAsync("node", options, ct).ConfigureAwait(false)).Endpoint,
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var client in _clients) client.Dispose();
            _clients.Clear();
            _leases.Clear();
        }
    }

    internal static HttpClient CreateHttp(NodeEndpoint endpoint, TimeSpan timeout)
    {
        if (endpoint.Socket is { } socket)
        {
            var handler = new SocketsHttpHandler
            {
                ConnectCallback = (_, ct) => ConnectAsync(socket, ct),
                UseProxy = false,
                AllowAutoRedirect = false,
            };
            // The Host header is localhost on the pipe or socket (node-api.md, Transport).
            return new HttpClient(handler) { BaseAddress = new Uri("http://localhost"), Timeout = timeout };
        }
        var tcpHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            EnableMultipleHttp2Connections = true,
        };
        var http = new HttpClient(tcpHandler)
        {
            BaseAddress = endpoint.Url,
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        return http;
    }

    /// <summary>Opens the named pipe (Windows) or the Unix socket that the app record names.</summary>
    internal static async ValueTask<Stream> ConnectAsync(string socket, CancellationToken cancellationToken)
    {
        const string pipePrefix = @"\\.\pipe\";
        if (socket.StartsWith(pipePrefix, StringComparison.Ordinal))
        {
            var pipe = new NamedPipeClientStream(".", socket[pipePrefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(ConnectTimeout, cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch (TimeoutException e)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw new IOException("The pipe of the app record does not answer.", e);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(unix, ownsSocket: true);
        }
        catch
        {
            unix.Dispose();
            throw;
        }
    }

    // ---------- the helpers that the generated operations call ----------

    static string? Query(params (string Name, string? Value)[] values)
    {
        var parts = values.Where(v => v.Value is not null).Select(v => $"{Uri.EscapeDataString(v.Name)}={Uri.EscapeDataString(v.Value!)}").ToList();
        return parts.Count == 0 ? null : string.Join('&', parts);
    }

    static IReadOnlyList<(string Name, string Value)>? Headers(params (string Name, string? Value)[] values) =>
        values.Where(v => v.Value is not null).Select(v => (v.Name, v.Value!)).ToList();

    static HttpContent Json<T>(T body) =>
        new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, NodeClientJson.Options))
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
        };

    async Task<T> SendJsonAsync<T>(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, query, headers, content, status, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, NodeClientJson.Options)
            ?? throw new NodeApiException(status, "internal", $"Minnex Node answered {path} with null.");
    }

    async Task<string> SendTextAsync(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, query, headers, content, status, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    async Task<NodeBinary> SendBinaryAsync(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, query, headers, content, status, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var all = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        return new NodeBinary(response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream", bytes, all);
    }

    async Task SendEmptyAsync(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, query, headers, content, status, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }

    async IAsyncEnumerable<NodeEvent> ReadEventsAsync(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await SendAsync(method, path, query, headers, content, status, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var name = "message";
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    var text = data.ToString();
                    JsonNode? parsed = null;
                    try { parsed = JsonNode.Parse(text); } catch (JsonException) { }
                    yield return new NodeEvent(name, text, parsed);
                }
                name = "message";
                data.Clear();
                continue;
            }
            if (line.StartsWith(':')) continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            if (field == "event") name = value;
            else if (field == "data")
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
            }
        }
    }

    /// <summary>
    /// Sends one request. When the connection certainly did not reach Node (it could not be opened), or Node answers 503
    /// draining, it finds Node again through <see cref="NodeApiOptions.Reconnect"/> and sends the request once more. A
    /// draining Node refuses the work before it starts it, and a failure after the request was sent is not retried, so
    /// nothing runs twice. The calls on a lease go to the Node that granted it, without a retry.
    /// </summary>
    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? query, IReadOnlyList<(string, string)>? headers, HttpContent? content, int status, HttpCompletionOption completion, CancellationToken ct)
    {
        if (content is not null && _options.Reconnect is not null) await content.LoadIntoBufferAsync(ct).ConfigureAwait(false);
        HttpRequestMessage Build(HttpClient client)
        {
            var request = new HttpRequestMessage(method, query is null ? path : $"{path}?{query}")
            {
                Content = content,
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            request.Headers.Accept.ParseAdd(completion == HttpCompletionOption.ResponseHeadersRead ? "text/event-stream" : "application/json");
            foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
            return request;
        }
        var leaseId = LeaseIdOf(path);
        HttpClient? pinned = null;
        HttpClient http;
        lock (_gate)
        {
            if (leaseId is not null) _leases.TryGetValue(leaseId, out pinned);
            http = pinned ?? _http;
        }
        var retry = _options.Reconnect is not null && pinned is null;
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(Build(http), completion, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (retry && !ct.IsCancellationRequested && e.HttpRequestError == HttpRequestError.ConnectionError)
        {
            http = await ReconnectAsync(http, ct).ConfigureAwait(false);
            response = await http.SendAsync(Build(http), completion, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (pinned is not null && e.HttpRequestError == HttpRequestError.ConnectionError)
        {
            // The Node that held the lease is gone, and the lease with it.
            lock (_gate) _leases.Remove(leaseId!);
            throw;
        }
        if ((int)response.StatusCode != status)
        {
            var error = await ReadErrorAsync(response, ct).ConfigureAwait(false);
            response.Dispose();
            if (error.Code != "draining" || !retry) throw Failed(error);
            http = await ReconnectAsync(http, ct).ConfigureAwait(false);
            response = await http.SendAsync(Build(http), completion, ct).ConfigureAwait(false);
            if ((int)response.StatusCode != status)
            {
                error = await ReadErrorAsync(response, ct).ConfigureAwait(false);
                response.Dispose();
                throw Failed(error);
            }
        }
        if (method == HttpMethod.Post && path == "/v1/leases")
        {
            await response.Content.LoadIntoBufferAsync(ct).ConfigureAwait(false);
            try
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (JsonNode.Parse(bytes)?["lease"]?["id"]?.GetValue<string>() is { } id)
                    lock (_gate) _leases[id] = http;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        else if (method == HttpMethod.Delete && leaseId is not null)
        {
            lock (_gate) _leases.Remove(leaseId);
        }
        return response;

        NodeApiException Failed(NodeApiException error)
        {
            if (leaseId is not null && error.Status == 404) lock (_gate) _leases.Remove(leaseId);
            return error;
        }
    }

    /// <summary>The lease id of a call on one lease: <c>/v1/leases/{id}</c> and the paths under it.</summary>
    static string? LeaseIdOf(string path)
    {
        const string prefix = "/v1/leases/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        var id = slash < 0 ? rest : rest[..slash];
        return id.Length == 0 ? null : Uri.UnescapeDataString(id);
    }

    /// <summary>
    /// Finds Node again and uses the new endpoint for the next calls. The old client stays open, so the calls and leases
    /// that it still has at a draining Node go on; a second caller that failed on the same client shares the new one.
    /// </summary>
    async Task<HttpClient> ReconnectAsync(HttpClient failed, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(failed, _http)) return _http;
        }
        var endpoint = await _options.Reconnect!(ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (!ReferenceEquals(failed, _http)) return _http;
            _http = CreateHttp(endpoint, _options.Timeout);
            _clients.Add(_http);
            Endpoint = endpoint;
            return _http;
        }
    }

    static async Task<NodeApiException> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            var body = JsonSerializer.Deserialize<ErrorBody>(text, NodeClientJson.Options);
            if (body is not null) return new NodeApiException(status, body.Error.Code, body.Error.Message, body.Error.Field, body.Error.Hint);
        }
        catch (JsonException) { }
        return new NodeApiException(status, status >= 500 ? "internal" : "rejected",
            $"Minnex Node answered with status {status} ({(response.StatusCode == HttpStatusCode.OK ? "OK" : response.ReasonPhrase)}).");
    }
}
