using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Minnex.Node.Client;

namespace Minnex.User.Client;

/// <summary>A facts hub: Minnex.User for facts about the owner, Minnex.Contacts for facts about other people (decision 46).</summary>
public static class Hubs
{
    public const string User = "user";
    public const string Contacts = "contacts";

    public static bool IsHub(string? value) => value is User or Contacts;

    /// <summary>The client of a hub by its name: EnsureUserAsync or EnsureContactsAsync.</summary>
    public static async Task<HubApi> EnsureAsync(string hub, EnsureHubOptions? options = null, CancellationToken cancellationToken = default) => hub switch
    {
        User => await UserApi.EnsureUserAsync(options, cancellationToken).ConfigureAwait(false),
        Contacts => await ContactsApi.EnsureContactsAsync(options, cancellationToken).ConfigureAwait(false),
        _ => throw new ArgumentException($"{hub} is not a facts hub.", nameof(hub)),
    };
}

/// <summary>A failed call: the one error body of contracts/surfaces.md and the HTTP status.</summary>
public sealed class HubApiException(int status, string code, string message, string? field = null, string? hint = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
    public string? Hint { get; } = hint;
}

/// <summary>The JSON options of the client: names from the generated attributes, times in UTC with Z.</summary>
public static class UserClientJson
{
    public static readonly JsonSerializerOptions Options = Create();

    static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            NumberHandling = JsonNumberHandling.Strict,
        };
        options.Converters.Add(new UtcTimeConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

public sealed record HubApiOptions
{
    /// <summary>
    /// Finds the endpoint again after a connection fails: the hub stopped (idle exit) or started on a new port.
    /// EnsureUserAsync passes itself here, so a client follows the hub across restarts.
    /// </summary>
    public Func<CancellationToken, Task<NodeEndpoint>>? Reconnect { get; init; }

    /// <summary>Gives up when no answer comes in this time. Default 30 s.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>What the launcher did to reach the hub.</summary>
    public Launch? Launch { get; init; }
}

/// <summary>The options of EnsureUserAsync and EnsureContactsAsync.</summary>
public sealed record EnsureHubOptions
{
    /// <summary>The launcher options (folders, copies, log). Default: the folders of this user.</summary>
    public LauncherOptions Launcher { get; init; } = new();

    /// <summary>false: use the hub when it runs, never start it.</summary>
    public bool Start { get; init; } = true;

    /// <summary>Gives up on a call when no answer comes in this time. Default 30 s.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The transport that both hub clients share: loopback HTTP on <c>running.url</c> of the app record, with the token of
/// <c>running.tokenFile</c> (contracts/surfaces.md). A request is sent once more, after reading the record again, only
/// when the connection certainly did not reach the hub.
/// </summary>
public abstract class HubApi : IDisposable
{
    readonly HubApiOptions _options;
    readonly object _gate = new();
    HttpClient _http;

    protected HubApi(string hub, NodeEndpoint endpoint, HubApiOptions? options)
    {
        if (endpoint.Url is null) throw new ArgumentException("A hub listens on a loopback URL with a token.", nameof(endpoint));
        Hub = hub;
        Endpoint = endpoint;
        _options = options ?? new HubApiOptions();
        _http = Create(endpoint, _options.Timeout);
    }

    /// <summary><c>user</c> or <c>contacts</c>.</summary>
    public string Hub { get; }

    public NodeEndpoint Endpoint { get; private set; }

    public Launch? Launch => _options.Launch;

    public void Dispose()
    {
        lock (_gate) _http.Dispose();
        GC.SuppressFinalize(this);
    }

    static HttpClient Create(NodeEndpoint endpoint, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            EnableMultipleHttp2Connections = true,
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = endpoint.Url,
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    /// <summary>
    /// Makes sure that a hub runs and returns its launch (contracts/surfaces.md, Service launcher): reads the app record,
    /// checks the process and GET /health, and when none runs, starts the newest installed copy detached and waits until
    /// it answers, at most 10 s. A copy that runs is used as it is: the hubs have no drain in version 1.
    /// </summary>
    public static async Task<Launch> EnsureHubServiceAsync(string hub, EnsureHubOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!Hubs.IsHub(hub)) throw new ArgumentException($"{hub} is not a facts hub.", nameof(hub));
        options ??= new EnsureHubOptions();
        var apps = options.Launcher.Apps ?? MinnexFolders.For(hub).Apps;
        var found = await ServiceLauncher.ProbeAsync(apps, hub, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (found.State == "running") return new Launch(hub, "found", found.Record!, found.Endpoint!);
        if (!options.Start)
            throw new HubApiException(503, "unavailable", $"Minnex {hub} does not run ({found.Reason ?? found.State}), and this client does not start it.",
                hint: "Edits wait in the outbox until it runs.");
        return await ServiceLauncher.EnsureServiceAsync(hub, options.Launcher with { Apps = apps }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends one call of the contract and reads its JSON answer into T.</summary>
    protected async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body, bool auth, CancellationToken cancellationToken)
    {
        var node = await SendAsync(method, path, body is null ? null : JsonSerializer.SerializeToNode(body, body.GetType(), UserClientJson.Options), cancellationToken)
            .ConfigureAwait(false);
        return node.Deserialize<T>(UserClientJson.Options) ?? throw new HubApiException(200, "rejected", $"Minnex {Hub} answered {path} with null.");
    }

    /// <summary>Sends one call with a JSON body and returns the JSON answer. A status other than 200 throws HubApiException.</summary>
    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken = default)
    {
        HttpRequestMessage Build(HttpClient client)
        {
            var request = new HttpRequestMessage(method, path)
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            if (body is not null) request.Content = new StringContent(body.ToJsonString(UserClientJson.Options), Encoding.UTF8, "application/json");
            return request;
        }
        HttpClient http;
        lock (_gate) http = _http;
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(Build(http), cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (_options.Reconnect is not null && e.HttpRequestError == HttpRequestError.ConnectionError)
        {
            http = await ReconnectAsync(http, cancellationToken).ConfigureAwait(false);
            response = await http.SendAsync(Build(http), cancellationToken).ConfigureAwait(false);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            JsonNode? value;
            try
            {
                value = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                throw new HubApiException(status, status >= 500 ? "internal" : "rejected", $"Minnex {Hub} answered with status {status} and a body that is not JSON.");
            }
            if (response.StatusCode == HttpStatusCode.OK) return value;
            var error = value?["error"];
            if (error?["code"]?.GetValueKind() == JsonValueKind.String && error["message"]?.GetValueKind() == JsonValueKind.String)
                throw new HubApiException(status, (string)error["code"]!, (string)error["message"]!, (string?)error["field"], (string?)error["hint"]);
            throw new HubApiException(status, status >= 500 ? "internal" : "rejected", $"Minnex {Hub} answered with status {status}.");
        }
    }

    async Task<HttpClient> ReconnectAsync(HttpClient failed, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(failed, _http)) return _http;
        }
        var endpoint = await _options.Reconnect!(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (!ReferenceEquals(failed, _http)) return _http;
            _http.Dispose();
            _http = Create(endpoint, _options.Timeout);
            Endpoint = endpoint;
            return _http;
        }
    }

    /// <summary>A corrections write with the corrections as JSON (the sync uses it for both hubs).</summary>
    public async Task<JsonObject> CorrectionsWriteJsonAsync(JsonArray corrections, CancellationToken cancellationToken = default) =>
        (await SendAsync(HttpMethod.Post, $"/api/v1/{Hub}.corrections.write", new JsonObject { ["corrections"] = corrections }, cancellationToken).ConfigureAwait(false))
            as JsonObject ?? throw new HubApiException(200, "rejected", "The corrections write answered with no object.");

    /// <summary>One page of the change feed as JSON.</summary>
    public async Task<JsonObject> ChangesListJsonAsync(string? since, int limit = 500, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["limit"] = limit };
        if (since is not null) body["since"] = since;
        return (await SendAsync(HttpMethod.Post, $"/api/v1/{Hub}.changes.list", body, cancellationToken).ConfigureAwait(false)) as JsonObject
            ?? throw new HubApiException(200, "rejected", "The change feed answered with no object.");
    }

    /// <summary>One record by its id as JSON, with <c>&lt;hub&gt;.&lt;kinds&gt;.get</c>; null when the hub does not know it.</summary>
    public async Task<JsonObject?> GetRecordJsonAsync(string id, CancellationToken cancellationToken = default)
    {
        var kind = id[..Math.Max(0, id.IndexOf('_'))];
        try
        {
            var answer = await SendAsync(HttpMethod.Post, $"/api/v1/{Hub}.{Plural(kind)}.get", new JsonObject { ["id"] = id }, cancellationToken).ConfigureAwait(false);
            return answer?["record"] as JsonObject;
        }
        catch (HubApiException e) when (e.Status == 404)
        {
            return null;
        }
    }

    internal static string Plural(string kind) => kind switch
    {
        "person" => "persons",
        "identity" => "identities",
        _ => kind + "s",
    };
}

/// <summary>The Minnex.User API over the loopback URL and token of the app record user.json.</summary>
public sealed partial class UserApi : HubApi
{
    public UserApi(NodeEndpoint endpoint, HubApiOptions? options = null) : base(Hubs.User, endpoint, options) { }

    /// <summary>ensureUser: Minnex.User runs, and a client for it that finds User again when it stopped or moved.</summary>
    public static async Task<UserApi> EnsureUserAsync(EnsureHubOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new EnsureHubOptions();
        var launch = await EnsureHubServiceAsync(Hubs.User, options, cancellationToken).ConfigureAwait(false);
        return new UserApi(launch.Endpoint, new HubApiOptions
        {
            Launch = launch,
            Timeout = options.CallTimeout,
            Reconnect = async ct => (await EnsureHubServiceAsync(Hubs.User, options, ct).ConfigureAwait(false)).Endpoint,
        });
    }
}

/// <summary>The facts API of Minnex.Contacts over the loopback URL and token of the app record contacts.json.</summary>
public sealed partial class ContactsApi : HubApi
{
    public ContactsApi(NodeEndpoint endpoint, HubApiOptions? options = null) : base(Hubs.Contacts, endpoint, options) { }

    /// <summary>ensureContacts: the facts API of Minnex.Contacts, started on demand the same way.</summary>
    public static async Task<ContactsApi> EnsureContactsAsync(EnsureHubOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new EnsureHubOptions();
        var launch = await EnsureHubServiceAsync(Hubs.Contacts, options, cancellationToken).ConfigureAwait(false);
        return new ContactsApi(launch.Endpoint, new HubApiOptions
        {
            Launch = launch,
            Timeout = options.CallTimeout,
            Reconnect = async ct => (await EnsureHubServiceAsync(Hubs.Contacts, options, ct).ConfigureAwait(false)).Endpoint,
        });
    }

}
