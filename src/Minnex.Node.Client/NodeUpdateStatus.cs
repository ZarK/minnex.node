using System.Text.Json.Serialization;

namespace Minnex.Node.Client;

/// <summary>
/// Standalone Minnex.Node update availability and safety state forwarded over <c>GET /v1/status</c>
/// and <c>GET /node/v1/status</c> to paired desktop applications (Spec §4.2).
/// </summary>
public sealed partial record NodeUpdateStatus
{
    [JsonPropertyName("availableVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AvailableVersion { get; init; }

    [JsonPropertyName("installedVersion")]
    public required string InstalledVersion { get; init; }

    [JsonPropertyName("category")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }

    [JsonPropertyName("summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }

    [JsonPropertyName("scope")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }

    [JsonPropertyName("advisoryId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AdvisoryId { get; init; }

    [JsonPropertyName("pausePeerListenerUntilUpdated")]
    public bool PausePeerListenerUntilUpdated { get; init; }

    [JsonPropertyName("canSelfUpdate")]
    public bool CanSelfUpdate { get; init; }

    [JsonPropertyName("installKind")]
    public required string InstallKind { get; init; }

    [JsonPropertyName("manualCommand")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ManualCommand { get; init; }

    [JsonPropertyName("checkedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CheckedAt { get; init; }
}

public sealed partial record Status
{
    /// <summary>Signed update status when Minnex.Node checks for standalone updates.</summary>
    [JsonPropertyName("updateStatus")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NodeUpdateStatus? UpdateStatus { get; init; }
}
