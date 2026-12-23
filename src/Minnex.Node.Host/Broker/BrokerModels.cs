using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Minnex.Node.Host.Broker;

/// <summary>A request that Node refuses, with the status, code and hint of the error body (node-api.md, Errors).</summary>
public sealed class NodeFailure(int status, string code, string message, string? hint = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;

    public IResult ToResult() => NodeErrors.Result(Status, Code, Message, Hint);

    public static NodeFailure Invalid(string message, string? field = null) =>
        new(400, "invalid_input", field is null ? message : $"{field}: {message}");
}

public static partial class Ids
{
    public static readonly string[] Lanes = ["live", "interactive", "background", "idle"];

    [GeneratedRegex("^[a-z][a-z0-9]*$", RegexOptions.CultureInvariant)]
    public static partial Regex AppId();

    [GeneratedRegex("^[a-z][a-z0-9]*\\.[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    public static partial Regex FunctionId();

    [GeneratedRegex("^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    public static partial Regex FunctionName();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    public static partial Regex Sha256();

    public static string New(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    public static int LaneRank(string lane) => lane switch
    {
        "live" => 0,
        "interactive" => 1,
        "background" => 2,
        _ => 3,
    };
}

/// <summary>A model pin of a call: <c>{ "id", "sha256" }</c> for a native model, <c>{ "id", "fingerprint" }</c> on a backend.</summary>
public sealed record ModelPin(string? Id, string? Sha256 = null, string? Fingerprint = null);

/// <summary>Why work waits (node-api.md, Scheduling fields). <c>retryAt</c> is set for <c>backend-down</c>.</summary>
public sealed record Wait(string Reason, string Detail, DateTime Since, int? Ahead = null, DateTime? RetryAt = null);

public sealed record FunctionDeclaration(string? Name, IReadOnlyList<string>? Capabilities, string? Lane, string? RunsIn, bool? Required, IReadOnlyList<string>? Packs);

public sealed record Registration(string? App, string? Version, string? MinNodeVersion, IReadOnlyList<FunctionDeclaration>? Functions);

public sealed record FunctionState(
    string Id,
    string App,
    IReadOnlyList<string> Capabilities,
    string Lane,
    string RunsIn,
    JsonObject Route,
    string State,
    string? Reason = null,
    IReadOnlyList<ModelPin>? Models = null);

public sealed record NodeIdentity(string Id, string Version);

public sealed record RegistrationResult(NodeIdentity Node, IReadOnlyList<FunctionState> Functions);

public sealed record CapabilityState(string Name, string Call, string? Engine, IReadOnlyList<ModelPin>? Models, string State, string? Reason = null);

public sealed record RunRequest(string? App, string? Function, string? Lane, ModelPin? Model, string? BatchKey, JsonObject? Input, int? DeadlineMs);

public sealed record ModelUsed(string Id, string? Version = null, string? Sha256 = null, string? Fingerprint = null);

public sealed record BackendRef(string Id, string Type, string Url);

/// <summary>How Node made a result (node-api.md, Result record). Every field is written, also when null.</summary>
public sealed record ResultRecord(
    NodeIdentity Node,
    string App,
    string Function,
    string Capability,
    string Route,
    string Engine,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] BackendRef? Backend,
    IReadOnlyList<ModelUsed> Models,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Device,
    string Lane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BatchKey,
    long QueuedMs,
    long RunMs,
    DateTime FinishedAt);

public sealed record RunResult(JsonNode? Result, ResultRecord Record);

public sealed record Progress(double Done, double Total, string Unit);

public sealed record JobView(
    string Id,
    string App,
    string Function,
    string Lane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ModelPin? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BatchKey,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Wait? Wait,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Progress? Progress,
    DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? FinishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? Result,
    IReadOnlyList<JsonObject> Outputs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ResultRecord? Record,
    // The error body of the surfaces contract, as in an error answer: { "error": { "code", "message" } }.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] NodeErrors.ErrorBody? Error);

public sealed record JobEnvelope(JobView Job);

public sealed record QueueItem(
    string Id,
    string Type,
    string App,
    string Function,
    string Lane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ModelPin? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BatchKey,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Wait? Wait,
    DateTime Since,
    string? Resource = null);

public sealed record ItemList<T>(IReadOnlyList<T> Items);
