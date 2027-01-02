using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Client;

/// <summary>Request payload for opening a scoped pairing invite via <c>POST /v1/network/pair</c>.</summary>
public sealed record ScopedPairRequest(
    IReadOnlyList<ApprovedGrantTemplate> ApprovedGrants,
    string UsageMode = InviteUsageModes.SingleUse,
    int? TtlSeconds = null,
    string? App = null,
    string? LibraryId = null,
    bool EnableRemoteCompute = false)
{
    /// <summary>Serializes this request to JSON.</summary>
    public JsonObject ToJson()
    {
        var grants = new JsonArray();
        foreach (var g in ApprovedGrants) grants.Add((JsonNode)g.ToJson());
        var obj = new JsonObject
        {
            ["usageMode"] = UsageMode,
            ["approvedGrants"] = grants,
        };
        if (TtlSeconds is { } ttl) obj["ttlSeconds"] = ttl;
        if (!string.IsNullOrWhiteSpace(App)) obj["app"] = App;
        if (!string.IsNullOrWhiteSpace(LibraryId)) obj["libraryId"] = LibraryId;
        if (EnableRemoteCompute) obj["enableRemoteCompute"] = true;
        return obj;
    }
}

/// <summary>Response from <c>POST /v1/network/pair/{inviteId}/close</c>.</summary>
public sealed record CloseInviteResponse
{
    /// <summary>True when the invite was closed.</summary>
    [JsonPropertyName("closed")]
    public bool Closed { get; init; }

    /// <summary>Closed invite identifier.</summary>
    [JsonPropertyName("inviteId")]
    public required string InviteId { get; init; }

    /// <summary>True if other invites remain active.</summary>
    [JsonPropertyName("active")]
    public bool Active { get; init; }
}

/// <summary>Bound socket endpoint reported by <c>GET /v1/network/status</c>.</summary>
public sealed record BoundEndpointInfo
{
    /// <summary>Bound IP address.</summary>
    [JsonPropertyName("address")]
    public required string Address { get; init; }

    /// <summary>Bound TCP port.</summary>
    [JsonPropertyName("port")]
    public int Port { get; init; }

    /// <summary>Address family (<c>ipv4</c> or <c>ipv6</c>).</summary>
    [JsonPropertyName("family")]
    public required string Family { get; init; }

    /// <summary>Interface kind (<c>tailscale</c>, <c>lan</c>, <c>loopback</c>, <c>wildcard</c>, <c>other</c>).</summary>
    [JsonPropertyName("interfaceKind")]
    public required string InterfaceKind { get; init; }
}

/// <summary>Optional scoped transport fields for <c>PATCH /v1/network/policy</c>.</summary>
public sealed record SecurityTransportPatch(
    bool? TailscaleEnabled = null,
    bool? TailscaleOnly = null,
    string? BindAddress = null,
    bool ClearBindAddress = false,
    int? Port = null,
    bool ClearPort = false,
    string? TlsCertPath = null,
    string? TlsKeyPath = null,
    bool ClearTls = false)
{
    /// <summary>Serializes the explicitly specified transport patch fields to JSON.</summary>
    public JsonObject ToJson()
    {
        if (ClearBindAddress && BindAddress is not null)
            throw new ArgumentException("Cannot specify both BindAddress and ClearBindAddress.");
        if (ClearPort && Port is not null)
            throw new ArgumentException("Cannot specify both Port and ClearPort.");
        if (ClearTls && (TlsCertPath is not null || TlsKeyPath is not null))
            throw new ArgumentException("Cannot specify both TlsCertPath/TlsKeyPath and ClearTls.");

        var obj = new JsonObject();
        if (TailscaleEnabled is { } tsEnabled) obj["tailscaleEnabled"] = tsEnabled;
        if (TailscaleOnly is { } tsOnly) obj["tailscaleOnly"] = tsOnly;
        if (ClearBindAddress) obj["bindAddress"] = null;
        else if (BindAddress is not null) obj["bindAddress"] = BindAddress;
        if (ClearPort) obj["port"] = null;
        else if (Port is { } port) obj["port"] = port;
        if (ClearTls)
        {
            obj["tlsCertPath"] = null;
            obj["tlsKeyPath"] = null;
        }
        else
        {
            if (TlsCertPath is not null) obj["tlsCertPath"] = TlsCertPath;
            if (TlsKeyPath is not null) obj["tlsKeyPath"] = TlsKeyPath;
        }
        return obj;
    }
}

public sealed partial class NodeApi
{
    /// <summary>Reads the host's canonical zero-trust policy (<c>GET /v1/network/policy</c>).</summary>
    public async Task<SecurityPolicy> GetNetworkPolicyAsync(CancellationToken ct = default)
    {
        var json = await SendJsonAsync<JsonObject>(HttpMethod.Get, "/v1/network/policy", null, null, null, 200, ct).ConfigureAwait(false);
        return SecurityPolicy.FromJson(json);
    }

    /// <summary>Replaces the host's zero-trust policy transactionally (<c>PUT /v1/network/policy</c>).</summary>
    public async Task<SecurityPolicy> PutNetworkPolicyAsync(SecurityPolicy policy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var json = await SendJsonAsync<JsonObject>(HttpMethod.Put, "/v1/network/policy", null, null, Json(policy.ToJson()), 200, ct).ConfigureAwait(false);
        return SecurityPolicy.FromJson(json);
    }

    /// <summary>Atomically merges a scoped partial patch onto the host's zero-trust policy (<c>PATCH /v1/network/policy</c>).</summary>
    public async Task<SecurityPolicy> PatchPolicyAsync(JsonObject patch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var json = await SendJsonAsync<JsonObject>(HttpMethod.Patch, "/v1/network/policy", null, null, Json(patch), 200, ct).ConfigureAwait(false);
        return SecurityPolicy.FromJson(json);
    }

    /// <summary>Atomically merges a scoped partial patch onto the host's zero-trust policy (<c>PATCH /v1/network/policy</c>).</summary>
    public Task<SecurityPolicy> PatchNetworkPolicyAsync(JsonObject patch, CancellationToken ct = default) =>
        PatchPolicyAsync(patch, ct);

    /// <summary>
    /// Atomically updates or removes a single <c>capabilities.shareApps[shareKey]</c> entry (and optional transport
    /// or computerName fields) via <c>PATCH /v1/network/policy</c> without touching any other app shares or capabilities.
    /// Pass <c>entry: null</c> to remove <paramref name="shareKey"/> from <c>capabilities.shareApps</c>.
    /// </summary>
    public Task<SecurityPolicy> PatchAppShareAsync(
        string shareKey,
        ShareAppEntry? entry,
        SecurityTransportPatch? transport = null,
        string? computerName = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shareKey);

        JsonNode? entryNode = null;
        if (entry is not null)
        {
            var entryObj = new JsonObject
            {
                ["enabled"] = entry.Enabled,
                ["app"] = entry.App,
                ["libraryId"] = entry.LibraryId,
                ["allowEdits"] = entry.AllowEdits,
                ["shareGeneration"] = entry.ShareGeneration,
            };
            entryNode = entryObj;
        }

        var patch = new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                ["shareApps"] = new JsonObject
                {
                    [shareKey] = entryNode,
                },
            },
        };

        if (transport is not null)
        {
            var transportJson = transport.ToJson();
            if (transportJson.Count > 0)
                patch["transport"] = transportJson;
        }

        if (computerName is not null)
            patch["computerName"] = computerName;

        return PatchPolicyAsync(patch, ct);
    }

    /// <summary>Opens a scoped pairing invite via <c>POST /v1/network/pair</c>.</summary>
    public Task<JsonObject> OpenScopedPairingAsync(ScopedPairRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendJsonAsync<JsonObject>(HttpMethod.Post, "/v1/network/pair", null, null, Json(request.ToJson()), 200, ct);
    }

    /// <summary>Closes a specific active invite via <c>POST /v1/network/pair/{inviteId}/close</c>.</summary>
    public Task<CloseInviteResponse> ClosePairingInviteAsync(string inviteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inviteId);
        return SendJsonAsync<CloseInviteResponse>(
            HttpMethod.Post,
            $"/v1/network/pair/{Uri.EscapeDataString(inviteId)}/close",
            null,
            null,
            null,
            200,
            ct);
    }

    /// <summary>Revokes one grant from a paired device via <c>DELETE /v1/network/devices/{id}/grants/{grantId}</c>.</summary>
    public Task<JsonObject> RevokeDeviceGrantAsync(string deviceId, string grantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        return SendJsonAsync<JsonObject>(
            HttpMethod.Delete,
            $"/v1/network/devices/{Uri.EscapeDataString(deviceId)}/grants/{Uri.EscapeDataString(grantId)}",
            null,
            null,
            null,
            200,
            ct);
    }

    /// <summary>Explicitly confirms a legacy paired device's grants via <c>POST /v1/network/devices/{id}/confirm</c>.</summary>
    public Task<JsonObject> ConfirmLegacyDeviceAsync(
        string deviceId,
        IReadOnlyList<ApprovedGrantTemplate> approvedGrants,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(approvedGrants);
        var arr = new JsonArray();
        foreach (var g in approvedGrants) arr.Add((JsonNode)g.ToJson());
        var payload = new JsonObject { ["approvedGrants"] = arr };
        return SendJsonAsync<JsonObject>(
            HttpMethod.Post,
            $"/v1/network/devices/{Uri.EscapeDataString(deviceId)}/confirm",
            null,
            null,
            Json(payload),
            200,
            ct);
    }

    /// <summary>Enables or disables the local Scope 2 AI worker via <c>PATCH /v1/pool/nodes/local</c>.</summary>
    public Task<JsonObject> SetLocalWorkerEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        var payload = new JsonObject { ["enabled"] = enabled };
        return SendJsonAsync<JsonObject>(HttpMethod.Patch, "/v1/pool/nodes/local", null, null, Json(payload), 200, ct);
    }
}
