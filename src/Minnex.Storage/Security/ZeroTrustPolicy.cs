using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage.Security;

/// <summary>Canonical schema format identifiers for the Minnex zero-trust security layer.</summary>
public static class ZeroTrustFormats
{
    /// <summary>Canonical host security policy format (<c>minnex.security-policy/1</c>).</summary>
    public const string SecurityPolicy = "minnex.security-policy/1";

    /// <summary>Canonical paired device grants format (<c>minnex.device-grants/1</c>).</summary>
    public const string DeviceGrants = "minnex.device-grants/1";

    /// <summary>Canonical conformance fixture format (<c>minnex.zero-trust-conformance/1</c>).</summary>
    public const string ConformanceSuite = "minnex.zero-trust-conformance/1";
}

/// <summary>Canonical data category taxonomy governing inbound and outbound compute privacy gates.</summary>
public static class DataCategories
{
    /// <summary>Standard media thumbnails for vision stages (faces, SigLIP, OCR, pets, copy, food, sensitivity).</summary>
    public const string MediaVision = "media_vision";

    /// <summary>Geographic reverse geocoding and place/gazetteer enrichment.</summary>
    public const string MapsPlaces = "maps_places";

    /// <summary>Public reference corpus processing.</summary>
    public const string PublicCorpus = "public_corpus";

    /// <summary>Sensitive personal notes, annotations, and research journals.</summary>
    public const string PersonalNotes = "personal_notes";

    /// <summary>High-sensitivity private correspondence and conversations.</summary>
    public const string Correspondence = "correspondence";

    /// <summary>High-sensitivity financial records, receipts, and statements.</summary>
    public const string Financial = "financial";

    /// <summary>Critical-sensitivity health and medical data (local-only by default).</summary>
    public const string HealthMedical = "health_medical";

    /// <summary>All seven canonical <c>DataCategory</c> values in normative order.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        MediaVision,
        MapsPlaces,
        PublicCorpus,
        PersonalNotes,
        Correspondence,
        Financial,
        HealthMedical,
    ];

    /// <summary>Default categories that remain strictly local-only unless explicitly relaxed by the owner.</summary>
    public static readonly IReadOnlyList<string> DefaultLocalOnly = [HealthMedical];

    static readonly HashSet<string> ValidSet = new(All, StringComparer.Ordinal);

    /// <summary>Returns true iff <paramref name="category"/> is one of the seven canonical categories.</summary>
    public static bool IsValid(string? category) =>
        !string.IsNullOrEmpty(category) && ValidSet.Contains(category);
}

/// <summary>Canonical device grant types in <c>minnex.device-grants/1</c>.</summary>
public static class GrantTypes
{
    /// <summary>Read-only access to an app/library or suite.</summary>
    public const string AppView = "app:view";

    /// <summary>Non-admin edit access to an app/library or suite (requires host <c>allowEdits</c>).</summary>
    public const string AppEdit = "app:edit";

    /// <summary>Inbound compute job submission scoped by apps and data categories.</summary>
    public const string ComputeSubmit = "compute:submit";

    /// <summary>Remote Node update administration (Bearer + desktop/node kind + host <c>allowRemoteAdmin</c>).</summary>
    public const string AdminUpdate = "admin:update";

    /// <summary>All canonical grant type identifiers.</summary>
    public static readonly IReadOnlyList<string> All = [AppView, AppEdit, ComputeSubmit, AdminUpdate];
}

/// <summary>Canonical device kinds in <c>minnex.device-grants/1</c>.</summary>
public static class DeviceKinds
{
    /// <summary>Desktop web browser viewer.</summary>
    public const string Browser = "browser";

    /// <summary>Mobile web browser viewer.</summary>
    public const string MobileBrowser = "mobile-browser";

    /// <summary>Native desktop Minnex shell.</summary>
    public const string Desktop = "desktop";

    /// <summary>Paired Minnex.Node peer.</summary>
    public const string Node = "node";

    static readonly HashSet<string> ValidSet = new([Browser, MobileBrowser, Desktop, Node], StringComparer.Ordinal);

    /// <summary>Returns true iff <paramref name="kind"/> is a valid canonical device kind.</summary>
    public static bool IsValid(string? kind) => !string.IsNullOrEmpty(kind) && ValidSet.Contains(kind);
}

/// <summary>Canonical device migration states in <c>minnex.device-grants/1</c>.</summary>
public static class MigrationStates
{
    /// <summary>Device was paired or confirmed with explicit grants.</summary>
    public const string Explicit = "explicit";

    /// <summary>Legacy <c>node</c> record migrated deterministically to narrow compute-only access.</summary>
    public const string LegacyMigrated = "legacy-migrated";

    /// <summary>Legacy viewer/desktop record awaiting explicit owner confirmation; fails closed.</summary>
    public const string LegacyPendingConfirmation = "legacy-pending-confirmation";

    static readonly HashSet<string> ValidSet = new([Explicit, LegacyMigrated, LegacyPendingConfirmation], StringComparer.Ordinal);

    /// <summary>Returns true iff <paramref name="state"/> is a valid canonical migration state.</summary>
    public static bool IsValid(string? state) => !string.IsNullOrEmpty(state) && ValidSet.Contains(state);
}

/// <summary>Canonical invite usage modes enforced by <c>Minnex.Node</c>.</summary>
public static class InviteUsageModes
{
    /// <summary>Default single-device mode; closes automatically on first successful redemption.</summary>
    public const string SingleUse = "single_use";

    /// <summary>Explicit multi-device window; stays open until closed, expired, or locked out.</summary>
    public const string MultiDeviceWindow = "multi_device_window";

    /// <summary>Returns true iff <paramref name="mode"/> is a valid canonical invite usage mode.</summary>
    public static bool IsValid(string? mode) => mode is SingleUse or MultiDeviceWindow;
}

/// <summary>Exception thrown when a zero-trust policy or device grant document violates strict schema rules.</summary>
public sealed class ZeroTrustPolicyException : Exception
{
    /// <summary>Creates a policy validation exception.</summary>
    public ZeroTrustPolicyException(string message, string? field = null, string code = "invalid_policy", int status = 400)
        : base(message)
    {
        Field = field;
        Code = code;
        Status = status;
    }

    /// <summary>Creates a policy validation or concurrency conflict exception with explicit HTTP status and code.</summary>
    public ZeroTrustPolicyException(string message, string? field, int status, string code)
        : this(message, field, code, status)
    {
    }

    /// <summary>Optional failing schema field path.</summary>
    public string? Field { get; }

    /// <summary>Machine-readable snake_case error code.</summary>
    public string Code { get; }

    /// <summary>Associated HTTP status code.</summary>
    public int Status { get; }
}

/// <summary>
/// Represents an allowlist that is either the explicit wildcard <c>"*"</c> or a deduplicated list of allowed items.
/// </summary>
[JsonConverter(typeof(ScopeAllowListJsonConverter))]
public sealed class ScopeAllowList : IEquatable<ScopeAllowList>
{
    /// <summary>Wildcard allowlist permitting any valid item.</summary>
    public static readonly ScopeAllowList Wildcard = new(true, []);

    /// <summary>Empty allowlist permitting nothing (default deny).</summary>
    public static readonly ScopeAllowList Empty = new(false, []);

    ScopeAllowList(bool isWildcard, IReadOnlyList<string> values)
    {
        IsWildcard = isWildcard;
        Values = values;
    }

    /// <summary>True when this allowlist is the wildcard <c>"*"</c>.</summary>
    public bool IsWildcard { get; }

    /// <summary>The explicit allowed values when <see cref="IsWildcard"/> is false.</summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>Creates an explicit allowlist from unique values.</summary>
    public static ScopeAllowList Of(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (seen.Add(value)) list.Add(value);
        }
        return list.Count == 0 ? Empty : new ScopeAllowList(false, list);
    }

    /// <summary>Returns true iff <paramref name="value"/> is permitted by this allowlist.</summary>
    public bool Allows(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (IsWildcard) return true;
        for (var i = 0; i < Values.Count; i++)
        {
            if (string.Equals(Values[i], value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Serializes this allowlist to JSON (<c>"*"</c> or JSON array of strings).</summary>
    public JsonNode ToJson() =>
        IsWildcard
            ? JsonValue.Create("*")!
            : new JsonArray(Values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    /// <summary>Parses a strict allowlist from JSON (<c>"*"</c> or unique array of validated strings).</summary>
    public static ScopeAllowList FromJson(
        JsonNode? node,
        string field,
        Func<string, bool> validator,
        string invalidItemMessage)
    {
        if (node is null)
            throw new ZeroTrustPolicyException($"{field} is required.", field);

        if (node.GetValueKind() == JsonValueKind.String)
        {
            var str = node.GetValue<string>();
            if (string.Equals(str, "*", StringComparison.Ordinal))
                return Wildcard;
            throw new ZeroTrustPolicyException($"{field} must be \"*\" or an array of valid identifiers.", field);
        }

        if (node is not JsonArray arr)
            throw new ZeroTrustPolicyException($"{field} must be \"*\" or an array.", field);

        var items = new List<string>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < arr.Count; i++)
        {
            var elem = arr[i];
            if (elem?.GetValueKind() != JsonValueKind.String)
                throw new ZeroTrustPolicyException($"{field}[{i}] must be a string.", $"{field}[{i}]");
            var val = elem.GetValue<string>();
            if (!validator(val))
                throw new ZeroTrustPolicyException($"{field}[{i}]: {invalidItemMessage} (got '{val}').", $"{field}[{i}]");
            if (!seen.Add(val))
                throw new ZeroTrustPolicyException($"{field} must not contain duplicate item '{val}'.", field);
            items.Add(val);
        }

        return items.Count == 0 ? Empty : new ScopeAllowList(false, items);
    }

    /// <inheritdoc />
    public bool Equals(ScopeAllowList? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (IsWildcard != other.IsWildcard) return false;
        if (IsWildcard) return true;
        if (Values.Count != other.Values.Count) return false;
        for (var i = 0; i < Values.Count; i++)
        {
            if (!string.Equals(Values[i], other.Values[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ScopeAllowList other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        if (IsWildcard) return 1;
        var hash = new HashCode();
        for (var i = 0; i < Values.Count; i++) hash.Add(Values[i], StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>AOT-compatible JSON converter serializing <see cref="ScopeAllowList"/> as <c>"*"</c> or a JSON array of strings.</summary>
public sealed class ScopeAllowListJsonConverter : JsonConverter<ScopeAllowList>
{
    /// <inheritdoc />
    public override ScopeAllowList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString();
            if (string.Equals(s, "*", StringComparison.Ordinal))
                return ScopeAllowList.Wildcard;
            throw new JsonException($"Expected \"*\" or array for ScopeAllowList, got '{s}'.");
        }
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var items = new List<string>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    return ScopeAllowList.Of(items);
                if (reader.TokenType != JsonTokenType.String)
                    throw new JsonException("ScopeAllowList array elements must be strings.");
                var val = reader.GetString();
                if (val is not null)
                    items.Add(val);
            }
            throw new JsonException("Unterminated ScopeAllowList array.");
        }
        throw new JsonException($"Unexpected token {reader.TokenType} for ScopeAllowList.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ScopeAllowList value, JsonSerializerOptions options)
    {
        if (value.IsWildcard)
        {
            writer.WriteStringValue("*");
            return;
        }
        writer.WriteStartArray();
        for (var i = 0; i < value.Values.Count; i++)
            writer.WriteStringValue(value.Values[i]);
        writer.WriteEndArray();
    }
}

/// <summary>Host-local execution capability (<c>runLocal</c>); invariant <c>enabled: true</c>.</summary>
public sealed record RunLocalCapability(bool Enabled = true);

/// <summary>Outbound compute capability (<c>sendCompute</c>); opens zero inbound TCP ports.</summary>
public sealed record SendComputeCapability(
    bool Enabled,
    IReadOnlyList<string> LocalOnlyCategories)
{
    /// <summary>Default outbound compute policy (disabled, <c>health_medical</c> local-only).</summary>
    public static SendComputeCapability Default() => new(false, [DataCategories.HealthMedical]);
}

/// <summary>Inbound compute capability (<c>acceptCompute</c>) scoped by allowed apps and data categories.</summary>
public sealed record AcceptComputeCapability(
    bool Enabled,
    ScopeAllowList AllowedApps,
    ScopeAllowList AllowedDataCategories)
{
    /// <summary>Default inbound compute policy (disabled, empty allowlists).</summary>
    public static AcceptComputeCapability Default() => new(false, ScopeAllowList.Empty, ScopeAllowList.Empty);
}

/// <summary>One per-app or per-library sharing entry in <c>capabilities.shareApps</c>.</summary>
public sealed record ShareAppEntry(
    bool Enabled,
    string App,
    string? LibraryId,
    bool AllowEdits,
    long ShareGeneration)
{
    /// <summary>Canonical map key (<c>&lt;app&gt;</c> or <c>&lt;app&gt;:&lt;libraryId&gt;</c>).</summary>
    public string Key => string.IsNullOrEmpty(LibraryId) ? App : $"{App}:{LibraryId}";
}

/// <summary>Explicit remote administration toggle (<c>allowRemoteAdmin</c>).</summary>
public sealed record AllowRemoteAdminCapability(bool Enabled = false);

/// <summary>The five strictly independent host capabilities in <c>minnex.security-policy/1</c>.</summary>
public sealed record SecurityCapabilities(
    RunLocalCapability RunLocal,
    SendComputeCapability SendCompute,
    AcceptComputeCapability AcceptCompute,
    IReadOnlyDictionary<string, ShareAppEntry> ShareApps,
    AllowRemoteAdminCapability AllowRemoteAdmin)
{
    /// <summary>Default host capabilities: only <c>runLocal</c> is enabled; all four network capabilities are off.</summary>
    public static SecurityCapabilities Default() => new(
        new RunLocalCapability(true),
        SendComputeCapability.Default(),
        AcceptComputeCapability.Default(),
        new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal),
        new AllowRemoteAdminCapability(false));
}

/// <summary>Transport configuration in <c>minnex.security-policy/1</c> (HTTPS mandatory).</summary>
public sealed record SecurityTransportPolicy(
    bool RequireHttps = true,
    bool TailscaleEnabled = false,
    bool TailscaleOnly = false,
    string? BindAddress = null,
    int? Port = null,
    string? TlsCertPath = null,
    string? TlsKeyPath = null);

/// <summary>Per-peer outbound compute privacy policy in <c>minnex.security-policy/1</c>.</summary>
public sealed record OutboundPeerPolicy(
    string PeerId,
    string Label,
    bool Enabled,
    ScopeAllowList AllowedApps,
    ScopeAllowList AllowedDataCategories,
    IReadOnlyList<string>? DeniedDataCategories,
    long PeerGeneration);

/// <summary>Canonical host security policy document (<c>minnex.security-policy/1</c>).</summary>
public sealed record SecurityPolicy(
    string Format,
    int PolicyVersion,
    SecurityCapabilities Capabilities,
    SecurityTransportPolicy Transport,
    IReadOnlyDictionary<string, OutboundPeerPolicy> OutboundPeers)
{
    /// <summary>Returns the secure default policy (all four network capabilities off, HTTPS required).</summary>
    public static SecurityPolicy CreateDefault() => new(
        ZeroTrustFormats.SecurityPolicy,
        1,
        SecurityCapabilities.Default(),
        new SecurityTransportPolicy(RequireHttps: true),
        new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal));

    /// <summary>Validates all schema invariants, throwing <see cref="ZeroTrustPolicyException"/> on any violation.</summary>
    public void Validate() => ZeroTrustPolicy.ValidateSecurityPolicy(this);

    /// <summary>Serializes this policy to canonical <c>minnex.security-policy/1</c> JSON.</summary>
    public JsonObject ToJson() => ZeroTrustPolicy.SerializeSecurityPolicy(this);

    /// <summary>Parses and strictly validates a <c>minnex.security-policy/1</c> JSON object.</summary>
    public static SecurityPolicy FromJson(JsonObject? obj, bool allowPartialForEvaluation = false) =>
        ZeroTrustPolicy.ParseSecurityPolicy(obj, allowPartialForEvaluation);
}

/// <summary>Target of an <c>app:view</c> or <c>app:edit</c> grant (<c>kind: "app"</c> or <c>kind: "suite"</c>).</summary>
public sealed record AppGrantTarget(
    string Kind,
    string? App = null,
    string? LibraryId = null,
    bool IncludeFutureApps = false,
    IReadOnlyList<string>? GrantedAppsSnapshot = null)
{
    /// <summary>Creates a single-app or single-library grant target.</summary>
    public static AppGrantTarget ForApp(string app, string? libraryId = null) =>
        new("app", app, libraryId, false, null);

    /// <summary>Creates an explicit whole-suite grant target.</summary>
    public static AppGrantTarget ForSuite(bool includeFutureApps, IReadOnlyList<string>? grantedAppsSnapshot = null) =>
        new("suite", null, null, includeFutureApps, grantedAppsSnapshot);

    /// <summary>Serializes this grant target to JSON.</summary>
    public JsonObject ToJson()
    {
        if (string.Equals(Kind, "suite", StringComparison.Ordinal))
        {
            var suite = new JsonObject
            {
                ["kind"] = "suite",
                ["includeFutureApps"] = IncludeFutureApps,
            };
            if (GrantedAppsSnapshot is not null)
                suite["grantedAppsSnapshot"] = new JsonArray(GrantedAppsSnapshot.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            return suite;
        }

        var obj = new JsonObject
        {
            ["kind"] = "app",
            ["app"] = App,
        };
        if (LibraryId is not null) obj["libraryId"] = LibraryId;
        return obj;
    }
}

/// <summary>One concrete typed grant held by a paired device in <c>minnex.device-grants/1</c>.</summary>
public sealed record DeviceGrant(
    string GrantId,
    string Type,
    long Generation,
    DateTimeOffset GrantedAt,
    AppGrantTarget? Target = null,
    ScopeAllowList? AllowedApps = null,
    ScopeAllowList? AllowedDataCategories = null,
    string? Scope = null,
    string? GrantedByInviteId = null,
    DateTimeOffset? ExpiresAt = null)
{
    /// <summary>Returns true when this grant is not expired at <paramref name="now"/>.</summary>
    public bool IsActiveAt(DateTimeOffset now) => ExpiresAt is null || ExpiresAt.Value > now;

    /// <summary>Serializes this grant to canonical JSON.</summary>
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["grantId"] = GrantId,
            ["type"] = Type,
        };
        switch (Type)
        {
            case GrantTypes.AppView:
            case GrantTypes.AppEdit:
                obj["target"] = Target!.ToJson();
                break;
            case GrantTypes.ComputeSubmit:
                obj["allowedApps"] = (AllowedApps ?? ScopeAllowList.Empty).ToJson();
                obj["allowedDataCategories"] = (AllowedDataCategories ?? ScopeAllowList.Empty).ToJson();
                break;
            case GrantTypes.AdminUpdate:
                obj["scope"] = Scope ?? "node";
                break;
        }
        obj["generation"] = Generation;
        obj["grantedAt"] = GrantedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        if (GrantedByInviteId is not null) obj["grantedByInviteId"] = GrantedByInviteId;
        if (ExpiresAt is { } exp) obj["expiresAt"] = exp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        return obj;
    }
}

/// <summary>Template describing an owner-approved grant submitted when creating an invite or confirming a legacy device.</summary>
public sealed record ApprovedGrantTemplate(
    string Type,
    AppGrantTarget? Target = null,
    ScopeAllowList? AllowedApps = null,
    ScopeAllowList? AllowedDataCategories = null,
    string? Scope = null,
    DateTimeOffset? ExpiresAt = null)
{
    /// <summary>Creates an <c>app:view</c> template for a single app or library.</summary>
    public static ApprovedGrantTemplate AppView(string app, string? libraryId = null, DateTimeOffset? expiresAt = null) =>
        new(GrantTypes.AppView, AppGrantTarget.ForApp(app, libraryId), ExpiresAt: expiresAt);

    /// <summary>Creates an <c>app:edit</c> template for a single app or library.</summary>
    public static ApprovedGrantTemplate AppEdit(string app, string? libraryId = null, DateTimeOffset? expiresAt = null) =>
        new(GrantTypes.AppEdit, AppGrantTarget.ForApp(app, libraryId), ExpiresAt: expiresAt);

    /// <summary>Creates a suite <c>app:view</c> template.</summary>
    public static ApprovedGrantTemplate SuiteView(bool includeFutureApps, IReadOnlyList<string>? grantedAppsSnapshot = null, DateTimeOffset? expiresAt = null) =>
        new(GrantTypes.AppView, AppGrantTarget.ForSuite(includeFutureApps, grantedAppsSnapshot), ExpiresAt: expiresAt);

    /// <summary>Creates a <c>compute:submit</c> template.</summary>
    public static ApprovedGrantTemplate ComputeSubmit(ScopeAllowList allowedApps, ScopeAllowList allowedDataCategories, DateTimeOffset? expiresAt = null) =>
        new(GrantTypes.ComputeSubmit, AllowedApps: allowedApps, AllowedDataCategories: allowedDataCategories, ExpiresAt: expiresAt);

    /// <summary>Creates an <c>admin:update</c> template.</summary>
    public static ApprovedGrantTemplate AdminUpdate(DateTimeOffset? expiresAt = null) =>
        new(GrantTypes.AdminUpdate, Scope: "node", ExpiresAt: expiresAt);

    /// <summary>Serializes this grant template to JSON.</summary>
    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["type"] = Type };
        switch (Type)
        {
            case GrantTypes.AppView:
            case GrantTypes.AppEdit:
                obj["target"] = Target!.ToJson();
                break;
            case GrantTypes.ComputeSubmit:
                obj["allowedApps"] = (AllowedApps ?? ScopeAllowList.Empty).ToJson();
                obj["allowedDataCategories"] = (AllowedDataCategories ?? ScopeAllowList.Empty).ToJson();
                break;
            case GrantTypes.AdminUpdate:
                obj["scope"] = Scope ?? "node";
                break;
        }
        if (ExpiresAt is { } exp)
            obj["expiresAt"] = exp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        return obj;
    }

    /// <summary>Mints a concrete <see cref="DeviceGrant"/> with a new <c>grt_&lt;16 hex&gt;</c> identifier.</summary>
    public DeviceGrant Mint(DateTimeOffset grantedAt, string? inviteId = null, string? grantId = null)
    {
        var id = grantId ?? "grt_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return new DeviceGrant(
            GrantId: id,
            Type: Type,
            Generation: 1,
            GrantedAt: grantedAt,
            Target: Target,
            AllowedApps: AllowedApps,
            AllowedDataCategories: AllowedDataCategories,
            Scope: Type == GrantTypes.AdminUpdate ? (Scope ?? "node") : null,
            GrantedByInviteId: inviteId,
            ExpiresAt: ExpiresAt);
    }
}

/// <summary>One paired device record in <c>minnex.device-grants/1</c>.</summary>
public sealed record DeviceRecord(
    string Id,
    string Label,
    string Kind,
    string TokenSha256,
    long Generation,
    string MigrationState,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActiveAt,
    IReadOnlyList<DeviceGrant> Grants)
{
    /// <summary>Serializes this device record to canonical JSON (including <c>tokenSha256</c> for persistence).</summary>
    public JsonObject ToJson(bool includeTokenSha256 = true)
    {
        var grantsArr = new JsonArray();
        foreach (var grant in Grants) grantsArr.Add((JsonNode)grant.ToJson());

        var obj = new JsonObject
        {
            ["id"] = Id,
            ["label"] = Label,
            ["kind"] = Kind,
        };
        if (includeTokenSha256) obj["tokenSha256"] = TokenSha256;
        obj["generation"] = Generation;
        obj["migrationState"] = MigrationState;
        obj["createdAt"] = CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        obj["lastActiveAt"] = LastActiveAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        obj["grants"] = grantsArr;
        return obj;
    }
}

/// <summary>Canonical <c>minnex.device-grants/1</c> container document.</summary>
public sealed record DeviceGrantsDocument(
    string Format,
    IReadOnlyList<DeviceRecord> Devices)
{
    /// <summary>Creates an empty <c>minnex.device-grants/1</c> document.</summary>
    public static DeviceGrantsDocument Empty() => new(ZeroTrustFormats.DeviceGrants, []);

    /// <summary>Serializes this document to canonical JSON.</summary>
    public JsonObject ToJson() => ZeroTrustPolicy.SerializeDeviceGrants(this);

    /// <summary>Parses and strictly validates a <c>minnex.device-grants/1</c> JSON object.</summary>
    public static DeviceGrantsDocument FromJson(JsonObject? obj) => ZeroTrustPolicy.ParseDeviceGrants(obj);
}

/// <summary>Enforcement boundary evaluating an inbound request.</summary>
public enum AuthBoundary
{
    /// <summary>Boundary 1: <c>Minnex.Node</c> HTTPS gateway.</summary>
    Gateway,

    /// <summary>Boundary 2: Local application server (<c>RequestGuard.cs</c> / <c>request-boundary.mjs</c>).</summary>
    App,
}

/// <summary>Input context for <see cref="ZeroTrustPolicy.AuthorizeInboundRequest"/>.</summary>
public sealed record InboundAuthRequest(
    AuthBoundary Boundary,
    bool IsLoopback,
    bool IsHttps,
    string? ForwardedProto,
    bool HasGatewayDeviceHeader,
    bool HasValidLocalLaunchCredential,
    string? AuthMethod,
    string Method,
    string App,
    string? LibraryId,
    string SubPath,
    string? SourceApp = null,
    string? DataCategory = null,
    bool IsDraining = false,
    bool PeerListenerPaused = false,
    long? ExpectedDeviceGeneration = null);

/// <summary>Outcome of <see cref="ZeroTrustPolicy.AuthorizeInboundRequest"/>.</summary>
public sealed record InboundAuthDecision(
    bool Allowed,
    int Status,
    string? Code,
    string? Message = null,
    string? Scope = null,
    string? GrantId = null,
    long? GrantGeneration = null,
    string? GrantMode = null,
    string? ShareKey = null,
    long? ShareGeneration = null)
{
    /// <summary>Creates an allow decision.</summary>
    public static InboundAuthDecision Allow(
        string? scope = null,
        string? grantId = null,
        long? grantGeneration = null,
        string? grantMode = null,
        string? shareKey = null,
        long? shareGeneration = null) =>
        new(true, 200, null, null, scope, grantId, grantGeneration, grantMode, shareKey, shareGeneration);

    /// <summary>Creates a deny decision with exact HTTP status and machine-readable error code.</summary>
    public static InboundAuthDecision Deny(int status, string code, string message) =>
        new(false, status, code, message);
}

/// <summary>Outcome of <see cref="ZeroTrustPolicy.AuthorizeOutboundCompute"/>.</summary>
public sealed record OutboundComputeDecision(bool Allowed, string? Code = null, string? Message = null)
{
    /// <summary>Creates an allow decision.</summary>
    public static readonly OutboundComputeDecision AllowDecision = new(true);

    /// <summary>Creates a deny decision.</summary>
    public static OutboundComputeDecision Deny(string code, string message) => new(false, code, message);
}

/// <summary>Legacy <c>minnex.node.network-state/1</c> device entry for deterministic v1 -> v2 migration.</summary>
public sealed record LegacyDeviceV1(
    string Id,
    string Label,
    string Kind,
    string TokenSha256,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActiveAt);

/// <summary>Legacy <c>settings.json</c> <c>network</c> object for deterministic v1 -> <c>minnex.security-policy/1</c> migration.</summary>
public sealed record LegacyNetworkSettingsV1(
    bool Enabled = false,
    bool RemoteCompute = false,
    bool RequireHttps = false,
    int? HttpGatewayPort = null,
    bool TailscaleEnabled = false,
    bool TailscaleOnly = false,
    string? BindAddress = null,
    int? Port = null,
    string? TlsCertPath = null,
    string? TlsKeyPath = null);

/// <summary>Represents one active OS network interface address used for strict bind resolution.</summary>
public sealed record NetworkInterfaceAddress(string Address, string Kind);

/// <summary>Result of strict pre-bind address resolution.</summary>
public sealed record BindResolutionResult(
    bool Ok,
    int Status,
    string? Code,
    string? Message,
    string? BoundAddress,
    bool AdvertisesLan);

/// <summary>Describes one HTTP Set-Cookie directive computed for a paired browser/desktop session.</summary>
public sealed record GatewayCookieSpec(
    string Name,
    string Path,
    bool Secure,
    bool HttpOnly,
    string SameSite);

/// <summary>Result of validating a browser pairing QR URL for transport and secret-hygiene compliance.</summary>
public sealed record PairUrlCheckResult(
    bool Valid,
    string Scheme,
    bool QueryContainsCode,
    bool FragmentContainsCode);

/// <summary>
/// Pure, side-effect-free zero-trust policy engine shared across <c>Minnex.Node.Host</c>,
/// <c>Tjalve.Minnex.Storage</c>, and .NET app sidecars. Matches <c>zero-trust-policy-conformance.json</c> bit-for-bit.
/// </summary>
public static partial class ZeroTrustPolicy
{
    const int MinUnprivilegedPort = 1024;
    const int MaxPort = 65535;

    /// <summary>
    /// Upper bound for persisted <c>shareGeneration</c> and <c>peerGeneration</c> values so subsequent
    /// permission-narrowing or revocation transitions can always increment monotonically without 64-bit overflow.
    /// </summary>
    public const long MaxPolicyGeneration = long.MaxValue / 2;

    [GeneratedRegex("^[a-z][a-z0-9]*$")]
    private static partial Regex AppIdRegex();

    [GeneratedRegex("^[a-z][a-z0-9]*(?::[A-Za-z0-9._-]{1,120})?$")]
    private static partial Regex ShareKeyRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex PeerIdRegex();

    [GeneratedRegex("^dev_[0-9a-f]{16}$")]
    private static partial Regex DeviceIdRegex();

    [GeneratedRegex("^grt_[0-9a-f]{16}$")]
    private static partial Regex GrantIdRegex();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256HexRegex();

    static readonly HashSet<string> PolicyRootKeys = new(
        ["format", "policyVersion", "capabilities", "transport", "outboundPeers"], StringComparer.Ordinal);

    static readonly HashSet<string> PolicyPatchRootKeys = new(
        ["expectedPolicyVersion", "capabilities", "transport", "outboundPeers", "computerName"], StringComparer.Ordinal);

    static readonly HashSet<string> CapabilityKeys = new(
        ["runLocal", "sendCompute", "acceptCompute", "shareApps", "allowRemoteAdmin"], StringComparer.Ordinal);

    static readonly HashSet<string> PolicyPatchCapabilityKeys = new(
        ["sendCompute", "acceptCompute", "shareApps", "allowRemoteAdmin"], StringComparer.Ordinal);

    static readonly HashSet<string> SendComputeKeys = new(
        ["enabled", "localOnlyCategories"], StringComparer.Ordinal);

    static readonly HashSet<string> AcceptComputeKeys = new(
        ["enabled", "allowedApps", "allowedDataCategories"], StringComparer.Ordinal);

    static readonly HashSet<string> ShareAppEntryKeys = new(
        ["enabled", "app", "libraryId", "allowEdits", "shareGeneration"], StringComparer.Ordinal);

    static readonly HashSet<string> TransportKeys = new(
        ["requireHttps", "tailscaleEnabled", "tailscaleOnly", "bindAddress", "port", "tlsCertPath", "tlsKeyPath"], StringComparer.Ordinal);

    static readonly HashSet<string> OutboundPeerKeys = new(
        ["peerId", "label", "enabled", "allowedApps", "allowedDataCategories", "deniedDataCategories", "peerGeneration"], StringComparer.Ordinal);

    static readonly HashSet<string> DeviceGrantsRootKeys = new(["format", "devices"], StringComparer.Ordinal);

    static readonly HashSet<string> DeviceRecordKeys = new(
        ["id", "label", "kind", "tokenSha256", "generation", "migrationState", "createdAt", "lastActiveAt", "grants"], StringComparer.Ordinal);

    static readonly HashSet<string> AppTargetKeys = new(["kind", "app", "libraryId"], StringComparer.Ordinal);
    static readonly HashSet<string> SuiteTargetKeys = new(["kind", "includeFutureApps", "grantedAppsSnapshot"], StringComparer.Ordinal);

    static readonly HashSet<string> AppGrantKeys = new(
        ["grantId", "type", "target", "generation", "grantedAt", "grantedByInviteId", "expiresAt"], StringComparer.Ordinal);

    static readonly HashSet<string> ComputeGrantKeys = new(
        ["grantId", "type", "allowedApps", "allowedDataCategories", "generation", "grantedAt", "grantedByInviteId", "expiresAt"], StringComparer.Ordinal);

    static readonly HashSet<string> AdminGrantKeys = new(
        ["grantId", "type", "scope", "generation", "grantedAt", "grantedByInviteId", "expiresAt"], StringComparer.Ordinal);

    static readonly HashSet<string> ReservedObjectKeys = new(
        ["__proto__", "constructor", "prototype"], StringComparer.Ordinal);

    /// <summary>Returns true iff <paramref name="appId"/> matches the canonical Minnex app identifier grammar.</summary>
    public static bool IsValidAppId(string? appId) =>
        !string.IsNullOrEmpty(appId) && !ReservedObjectKeys.Contains(appId) && AppIdRegex().IsMatch(appId);

    /// <summary>Returns true iff <paramref name="shareKey"/> matches <c>&lt;app&gt;</c> or <c>&lt;app&gt;:&lt;libraryId&gt;</c>.</summary>
    public static bool IsValidShareKey(string? shareKey) =>
        !string.IsNullOrEmpty(shareKey) && !ReservedObjectKeys.Contains(shareKey) && ShareKeyRegex().IsMatch(shareKey);

    /// <summary>Returns true iff <paramref name="peerId"/> matches the canonical outbound peer ID grammar.</summary>
    public static bool IsValidPeerId(string? peerId) =>
        !string.IsNullOrEmpty(peerId) && !ReservedObjectKeys.Contains(peerId) && PeerIdRegex().IsMatch(peerId);

    /// <summary>Returns true iff <paramref name="deviceId"/> matches <c>^dev_[0-9a-f]{16}$</c>.</summary>
    public static bool IsValidDeviceId(string? deviceId) =>
        !string.IsNullOrEmpty(deviceId) && DeviceIdRegex().IsMatch(deviceId);

    /// <summary>Returns true iff <paramref name="grantId"/> matches <c>^grt_[0-9a-f]{16}$</c>.</summary>
    public static bool IsValidGrantId(string? grantId) =>
        !string.IsNullOrEmpty(grantId) && GrantIdRegex().IsMatch(grantId);

    /// <summary>Returns true iff <paramref name="hex"/> is a 64-character lowercase SHA-256 hex digest.</summary>
    public static bool IsSha256Hex(string? hex) =>
        !string.IsNullOrEmpty(hex) && Sha256HexRegex().IsMatch(hex);

    /// <summary>
    /// Derived listener invariant (Decision Z2): the shared HTTPS listener runs iff at least one inbound capability
    /// (<c>acceptCompute</c>, any <c>shareApps[*]</c>, or <c>allowRemoteAdmin</c>) is enabled.
    /// Enabling <c>sendCompute</c> or configuring outbound peers/Ollama opens zero inbound ports.
    /// </summary>
    public static bool ShouldRunHttpsListener(SecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Capabilities.AcceptCompute.Enabled) return true;
        if (policy.Capabilities.AllowRemoteAdmin.Enabled) return true;
        foreach (var entry in policy.Capabilities.ShareApps.Values)
        {
            if (entry.Enabled) return true;
        }
        return false;
    }

    /// <summary>Derived Node network residency invariant (Decision Z2): strictly equals <see cref="ShouldRunHttpsListener"/>.</summary>
    public static bool KeepsNodeResidentForNetwork(SecurityPolicy policy) => ShouldRunHttpsListener(policy);

    /// <summary>
    /// Deterministic dual-boundary request authorization evaluated identically at the Node HTTPS gateway
    /// and each app boundary (Spec §3.5).
    /// </summary>
    public static InboundAuthDecision AuthorizeInboundRequest(
        InboundAuthRequest ctx,
        SecurityPolicy hostPolicy,
        DeviceRecord? device,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(hostPolicy);

        // Step 0: Local desktop bypass (App Boundary only — never applies when proxied by gateway).
        if (ctx.Boundary == AuthBoundary.App
            && ctx.IsLoopback
            && !ctx.HasGatewayDeviceHeader
            && ctx.HasValidLocalLaunchCredential)
        {
            return InboundAuthDecision.Allow(scope: "runLocal");
        }

        // Step 1: Mandatory end-to-end HTTPS check.
        if (ctx.Boundary == AuthBoundary.Gateway)
        {
            if (!ctx.IsHttps)
                return InboundAuthDecision.Deny(403, "https_required", "Authenticated HTTPS is required.");
        }
        else
        {
            if (!string.Equals(ctx.ForwardedProto, "https", StringComparison.OrdinalIgnoreCase))
                return InboundAuthDecision.Deny(403, "https_required", "Gateway requests require HTTPS.");
        }

        // Step 1b: Strictly canonicalize subPath (fail closed on malformed % escapes, NUL/control chars, or backslashes).
        if (!TryNormalizeSubPath(ctx.SubPath, out var canonicalSubPath))
            return InboundAuthDecision.Deny(400, "invalid_input", "Request path contains malformed encoding or disallowed characters.");

        var normalizedCtx = string.Equals(ctx.SubPath, canonicalSubPath, StringComparison.Ordinal)
            ? ctx
            : ctx with { SubPath = canonicalSubPath };

        // Step 2: Drain check.
        if (normalizedCtx.IsDraining && !IsAllowedWhileDraining(normalizedCtx.Method, normalizedCtx.App, canonicalSubPath))
            return InboundAuthDecision.Deny(503, "draining", "This Minnex Node is draining for shutdown or update.");

        // Step 3: Circuit breaker check (Gateway).
        if (normalizedCtx.Boundary == AuthBoundary.Gateway
            && normalizedCtx.PeerListenerPaused
            && !IsAllowedWhilePeerListenerPaused(normalizedCtx.Method, normalizedCtx.App, canonicalSubPath))
        {
            return InboundAuthDecision.Deny(503, "node_update_required", "Peer access is paused until Minnex Node is updated.");
        }

        // Step 4: Identity and monotonic device generation check.
        if (device is null
            || device.Generation < 1
            || (normalizedCtx.ExpectedDeviceGeneration is { } expectedGen && expectedGen != device.Generation))
        {
            return InboundAuthDecision.Deny(401, "unauthorized", "A valid paired device credential is required.");
        }

        // Step 5: Fail-closed legacy confirmation gate (strict allowlist of active migration states).
        if (!string.Equals(device.MigrationState, MigrationStates.Explicit, StringComparison.Ordinal)
            && !string.Equals(device.MigrationState, MigrationStates.LegacyMigrated, StringComparison.Ordinal))
        {
            return InboundAuthDecision.Deny(
                403,
                "legacy_confirmation_required",
                "This legacy paired device must be confirmed in host Settings before it can access Minnex.");
        }

        // Step 6: Route-class authorization against LIVE host capabilities and LIVE unexpired grants.
        if (string.Equals(normalizedCtx.App, "node", StringComparison.Ordinal))
        {
            return AuthorizeNodeRoute(normalizedCtx, hostPolicy, device, now);
        }

        return AuthorizeAppRoute(normalizedCtx, hostPolicy, device, now);
    }

    static InboundAuthDecision AuthorizeNodeRoute(
        InboundAuthRequest ctx,
        SecurityPolicy hostPolicy,
        DeviceRecord device,
        DateTimeOffset now)
    {
        var subPath = ctx.SubPath ?? "/";
        var isBearer = string.Equals(ctx.AuthMethod, "bearer", StringComparison.OrdinalIgnoreCase);

        // Case A: Remote Admin (POST /node/v1/admin/update or /node/v1/admin/*)
        if (string.Equals(subPath, "/v1/admin/update", StringComparison.Ordinal)
            || subPath.StartsWith("/v1/admin/", StringComparison.Ordinal))
        {
            if (!isBearer || device.Kind is not (DeviceKinds.Desktop or DeviceKinds.Node))
            {
                return InboundAuthDecision.Deny(
                    403,
                    "device_scope_forbidden",
                    "Remote administration requires a paired desktop or node Bearer token.");
            }
            if (!hostPolicy.Capabilities.AllowRemoteAdmin.Enabled)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "admin_remote_disabled",
                    "Remote administration is disabled on this computer.");
            }
            var adminGrant = FindActiveGrant(device, now, g =>
                string.Equals(g.Type, GrantTypes.AdminUpdate, StringComparison.Ordinal)
                && string.Equals(g.Scope, "node", StringComparison.Ordinal));
            if (adminGrant is null)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "grant_missing",
                    "This device does not hold an active admin:update grant.");
            }
            return InboundAuthDecision.Allow(grantId: adminGrant.GrantId, grantGeneration: adminGrant.Generation);
        }

        // Case B: Compute submission (/node/v1/library/analyze, /node/v1/packs*, /node/v1/compute/*)
        var isAnalyzeOrCompute = string.Equals(subPath, "/v1/library/analyze", StringComparison.Ordinal)
            || subPath.StartsWith("/v1/compute/", StringComparison.Ordinal);
        var isPacks = string.Equals(subPath, "/v1/packs", StringComparison.Ordinal)
            || subPath.StartsWith("/v1/packs/", StringComparison.Ordinal);

        if (isAnalyzeOrCompute || isPacks)
        {
            if (!isBearer)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "device_scope_forbidden",
                    "Compute routes require Authorization: Bearer authentication.");
            }
            if (!hostPolicy.Capabilities.AcceptCompute.Enabled)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "capability_disabled",
                    "Inbound compute is disabled on this computer.");
            }

            if (isAnalyzeOrCompute || !string.IsNullOrEmpty(ctx.SourceApp) || !string.IsNullOrEmpty(ctx.DataCategory))
            {
                if (!IsValidAppId(ctx.SourceApp) || !DataCategories.IsValid(ctx.DataCategory))
                {
                    return InboundAuthDecision.Deny(
                        400,
                        "invalid_input",
                        "Compute requests require a valid sourceApp and canonical dataCategory.");
                }

                if (!hostPolicy.Capabilities.AcceptCompute.AllowedApps.Allows(ctx.SourceApp!))
                {
                    return InboundAuthDecision.Deny(
                        403,
                        "compute_app_forbidden",
                        $"This computer does not accept compute jobs for app '{ctx.SourceApp}'.");
                }
                if (!hostPolicy.Capabilities.AcceptCompute.AllowedDataCategories.Allows(ctx.DataCategory!))
                {
                    return InboundAuthDecision.Deny(
                        403,
                        "compute_category_forbidden",
                        $"This computer does not accept compute jobs for data category '{ctx.DataCategory}'.");
                }

                var computeGrants = GetActiveGrants(device, now, g =>
                    string.Equals(g.Type, GrantTypes.ComputeSubmit, StringComparison.Ordinal));
                if (computeGrants.Count == 0)
                {
                    return InboundAuthDecision.Deny(
                        403,
                        "grant_missing",
                        "This device does not hold an active compute:submit grant.");
                }

                var exactMatch = computeGrants.FirstOrDefault(g =>
                    (g.AllowedApps?.Allows(ctx.SourceApp!) == true)
                    && (g.AllowedDataCategories?.Allows(ctx.DataCategory!) == true));
                if (exactMatch is not null)
                    return InboundAuthDecision.Allow(grantId: exactMatch.GrantId, grantGeneration: exactMatch.Generation);

                var appMatched = computeGrants.Any(g => g.AllowedApps?.Allows(ctx.SourceApp!) == true);
                if (appMatched)
                {
                    return InboundAuthDecision.Deny(
                        403,
                        "compute_category_forbidden",
                        $"This device is not authorized to submit '{ctx.DataCategory}' compute jobs.");
                }

                return InboundAuthDecision.Deny(
                    403,
                    "compute_app_forbidden",
                    $"This device is not authorized to submit compute jobs for '{ctx.SourceApp}'.");
            }

            // Pack inspection/ensure without explicit app/category requires at least one active compute:submit grant.
            var packGrant = FindActiveGrant(device, now, g =>
                string.Equals(g.Type, GrantTypes.ComputeSubmit, StringComparison.Ordinal));
            if (packGrant is null)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "grant_missing",
                    "This device does not hold an active compute:submit grant.");
            }
            return InboundAuthDecision.Allow(grantId: packGrant.GrantId, grantGeneration: packGrant.Generation);
        }

        // Case C: Node Status / Health (GET/HEAD /node/health, GET/HEAD /node/v1/status)
        if ((string.Equals(ctx.Method, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ctx.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            && (string.Equals(subPath, "/health", StringComparison.Ordinal)
                || string.Equals(subPath, "/v1/status", StringComparison.Ordinal)))
        {
            if (!isBearer)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "device_scope_forbidden",
                    "Node status and health routes require Authorization: Bearer authentication.");
            }

            if (hostPolicy.Capabilities.AcceptCompute.Enabled)
            {
                var computeGrant = FindActiveGrant(device, now, g =>
                    string.Equals(g.Type, GrantTypes.ComputeSubmit, StringComparison.Ordinal));
                if (computeGrant is not null)
                    return InboundAuthDecision.Allow(grantId: computeGrant.GrantId, grantGeneration: computeGrant.Generation);
            }

            if (hostPolicy.Capabilities.AllowRemoteAdmin.Enabled)
            {
                var adminGrant = FindActiveGrant(device, now, g =>
                    string.Equals(g.Type, GrantTypes.AdminUpdate, StringComparison.Ordinal)
                    && string.Equals(g.Scope, "node", StringComparison.Ordinal));
                if (adminGrant is not null)
                    return InboundAuthDecision.Allow(grantId: adminGrant.GrantId, grantGeneration: adminGrant.Generation);
            }

            return InboundAuthDecision.Deny(
                403,
                "grant_missing",
                "Node status requires an active compute:submit or admin:update grant with the matching host capability enabled.");
        }

        return InboundAuthDecision.Deny(403, "device_scope_forbidden", "Unknown or unauthorized node route.");
    }

    static InboundAuthDecision AuthorizeAppRoute(
        InboundAuthRequest ctx,
        SecurityPolicy hostPolicy,
        DeviceRecord device,
        DateTimeOffset now)
    {
        if (!IsValidAppId(ctx.App))
            return InboundAuthDecision.Deny(400, "invalid_input", $"Unknown app id '{ctx.App}'.");

        var shareKey = !string.IsNullOrEmpty(ctx.LibraryId) ? $"{ctx.App}:{ctx.LibraryId}" : ctx.App;
        if (!hostPolicy.Capabilities.ShareApps.TryGetValue(shareKey, out var shareEntry) || !shareEntry.Enabled)
        {
            return InboundAuthDecision.Deny(
                403,
                !string.IsNullOrEmpty(ctx.LibraryId) ? "library_sharing_disabled" : "app_sharing_disabled",
                !string.IsNullOrEmpty(ctx.LibraryId)
                    ? $"Sharing is disabled for library '{ctx.LibraryId}'."
                    : $"Sharing is disabled for app '{ctx.App}'.");
        }

        if (IsHostAdminCanonicalPath(ctx.App, ctx.Method, ctx.SubPath ?? "/"))
        {
            return InboundAuthDecision.Deny(
                403,
                "device_scope_forbidden",
                "Remote viewers cannot access host administration routes.");
        }

        var isMutation = !IsSafeHttpMethod(ctx.Method);
        var editGrant = FindActiveGrant(device, now, g =>
            string.Equals(g.Type, GrantTypes.AppEdit, StringComparison.Ordinal)
            && GrantMatchesAppTarget(g.Target, ctx.App, ctx.LibraryId));
        var viewGrant = FindActiveGrant(device, now, g =>
            string.Equals(g.Type, GrantTypes.AppView, StringComparison.Ordinal)
            && GrantMatchesAppTarget(g.Target, ctx.App, ctx.LibraryId))
            ?? editGrant;

        if (viewGrant is null && editGrant is null)
        {
            return InboundAuthDecision.Deny(
                403,
                "grant_missing",
                $"This device is not authorized to open '{shareKey}'.");
        }

        if (isMutation)
        {
            if (!shareEntry.AllowEdits)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "app_edit_disabled",
                    "Remote edits are disabled for this shared app or library.");
            }
            if (editGrant is null)
            {
                return InboundAuthDecision.Deny(
                    403,
                    "edit_grant_required",
                    "This device has view-only access and cannot make changes.");
            }
            return InboundAuthDecision.Allow(
                grantId: editGrant.GrantId,
                grantGeneration: editGrant.Generation,
                grantMode: "edit",
                shareKey: shareKey,
                shareGeneration: shareEntry.ShareGeneration);
        }

        var effectiveMode = editGrant is not null && shareEntry.AllowEdits ? "edit" : "view";
        return InboundAuthDecision.Allow(
            grantId: viewGrant!.GrantId,
            grantGeneration: viewGrant.Generation,
            grantMode: effectiveMode,
            shareKey: shareKey,
            shareGeneration: shareEntry.ShareGeneration);
    }

    /// <summary>
    /// Pre-serialization outbound compute privacy gate (Decision Z4, Spec §4.3).
    /// Must run before encoding any payload bytes or opening an outbound connection.
    /// </summary>
    public static OutboundComputeDecision AuthorizeOutboundCompute(
        SecurityPolicy hostPolicy,
        OutboundPeerPolicy? peerPolicy,
        string? jobApp,
        string? jobDataCategory)
    {
        ArgumentNullException.ThrowIfNull(hostPolicy);

        if (!hostPolicy.Capabilities.SendCompute.Enabled)
            return OutboundComputeDecision.Deny("send_compute_disabled", "Outbound compute offload is disabled on this computer.");

        if (!IsValidAppId(jobApp))
            return OutboundComputeDecision.Deny("invalid_app_id", $"Invalid job app id '{jobApp}'.");

        if (!DataCategories.IsValid(jobDataCategory))
            return OutboundComputeDecision.Deny("unknown_data_category", $"Unknown or unstandardized data category '{jobDataCategory}'.");

        if (hostPolicy.Capabilities.SendCompute.LocalOnlyCategories.Contains(jobDataCategory!, StringComparer.Ordinal))
            return OutboundComputeDecision.Deny("category_local_only", $"Data category '{jobDataCategory}' is configured as local-only.");

        if (peerPolicy is null || !peerPolicy.Enabled)
            return OutboundComputeDecision.Deny("peer_disabled", "Target outbound compute peer is missing or disabled.");

        if (peerPolicy.DeniedDataCategories is not null
            && peerPolicy.DeniedDataCategories.Contains(jobDataCategory!, StringComparer.Ordinal))
        {
            return OutboundComputeDecision.Deny("peer_category_denied", $"Peer '{peerPolicy.PeerId}' explicitly denies data category '{jobDataCategory}'.");
        }

        if (!peerPolicy.AllowedApps.Allows(jobApp!))
            return OutboundComputeDecision.Deny("peer_app_not_allowed", $"Peer '{peerPolicy.PeerId}' is not allowed to process jobs from app '{jobApp}'.");

        if (!peerPolicy.AllowedDataCategories.Allows(jobDataCategory!))
            return OutboundComputeDecision.Deny("peer_category_not_allowed", $"Peer '{peerPolicy.PeerId}' is not allowed to process data category '{jobDataCategory}'.");

        return OutboundComputeDecision.AllowDecision;
    }

    /// <summary>Deterministically migrates a legacy <c>network-state/1</c> device record with zero privilege escalation.</summary>
    public static DeviceRecord MigrateLegacyDeviceV1(LegacyDeviceV1 legacy)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        if (string.Equals(legacy.Kind, DeviceKinds.Node, StringComparison.Ordinal))
        {
            var grantId = DeterministicLegacyGrantId(legacy.Id);
            return new DeviceRecord(
                Id: legacy.Id,
                Label: legacy.Label,
                Kind: DeviceKinds.Node,
                TokenSha256: legacy.TokenSha256,
                Generation: 1,
                MigrationState: MigrationStates.LegacyMigrated,
                CreatedAt: legacy.CreatedAt,
                LastActiveAt: legacy.LastActiveAt,
                Grants:
                [
                    new DeviceGrant(
                        GrantId: grantId,
                        Type: GrantTypes.ComputeSubmit,
                        Generation: 1,
                        GrantedAt: legacy.CreatedAt,
                        AllowedApps: ScopeAllowList.Of(["photos"]),
                        AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision])),
                ]);
        }

        var normalizedKind = DeviceKinds.IsValid(legacy.Kind) ? legacy.Kind : DeviceKinds.Browser;
        return new DeviceRecord(
            Id: legacy.Id,
            Label: legacy.Label,
            Kind: normalizedKind,
            TokenSha256: legacy.TokenSha256,
            Generation: 1,
            MigrationState: MigrationStates.LegacyPendingConfirmation,
            CreatedAt: legacy.CreatedAt,
            LastActiveAt: legacy.LastActiveAt,
            Grants: []);
    }

    /// <summary>Deterministically migrates legacy <c>settings.json</c> <c>network</c> fields to <c>minnex.security-policy/1</c>.</summary>
    public static SecurityPolicy MigrateLegacyNetworkSettings(LegacyNetworkSettingsV1 legacy)
    {
        ArgumentNullException.ThrowIfNull(legacy);

        string? bindAddress = string.IsNullOrWhiteSpace(legacy.BindAddress) ? null : legacy.BindAddress.Trim();
        if (legacy.TailscaleOnly && bindAddress is not null)
        {
            if (!IPAddress.TryParse(bindAddress, out var parsed) || !IsTailscaleIp(parsed))
                bindAddress = null;
        }

        var acceptCompute = legacy.RemoteCompute
            ? new AcceptComputeCapability(
                Enabled: true,
                AllowedApps: ScopeAllowList.Of(["photos"]),
                AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision]))
            : AcceptComputeCapability.Default();

        return new SecurityPolicy(
            Format: ZeroTrustFormats.SecurityPolicy,
            PolicyVersion: 1,
            Capabilities: new SecurityCapabilities(
                RunLocal: new RunLocalCapability(true),
                SendCompute: SendComputeCapability.Default(),
                AcceptCompute: acceptCompute,
                ShareApps: new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal),
                AllowRemoteAdmin: new AllowRemoteAdminCapability(false)),
            Transport: new SecurityTransportPolicy(
                RequireHttps: true,
                TailscaleEnabled: legacy.TailscaleEnabled,
                TailscaleOnly: legacy.TailscaleOnly,
                BindAddress: bindAddress,
                Port: legacy.Port,
                TlsCertPath: legacy.TlsCertPath,
                TlsKeyPath: legacy.TlsKeyPath),
            OutboundPeers: new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal));
    }

    /// <summary>Resolves and strictly validates the listener socket bind address before starting Kestrel (Spec §5.2).</summary>
    public static BindResolutionResult ResolveBindAddress(
        SecurityTransportPolicy transport,
        IReadOnlyList<NetworkInterfaceAddress> activeInterfaces)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(activeInterfaces);

        if (!transport.RequireHttps)
        {
            return new BindResolutionResult(false, 400, "https_required", "Authenticated HTTPS is mandatory.", null, false);
        }

        if (transport.TailscaleOnly)
        {
            if (!string.IsNullOrWhiteSpace(transport.BindAddress))
            {
                if (!IPAddress.TryParse(transport.BindAddress.Trim(), out var explicitIp)
                    || explicitIp.Equals(IPAddress.Any)
                    || explicitIp.Equals(IPAddress.IPv6Any)
                    || !IsTailscaleIp(explicitIp))
                {
                    return new BindResolutionResult(
                        false,
                        400,
                        "invalid_bind_conflict",
                        "Tailscale-only mode cannot bind to a non-Tailscale or wildcard address.",
                        null,
                        false);
                }

                var hasMatchingActive = activeInterfaces.Any(iface =>
                    IPAddress.TryParse(iface.Address, out var activeIp) && activeIp.Equals(explicitIp));
                if (!hasMatchingActive)
                {
                    return new BindResolutionResult(
                        false,
                        503,
                        "tailscale_interface_unavailable",
                        $"Configured Tailscale bind address {explicitIp} is not currently active on this host.",
                        null,
                        false);
                }

                return new BindResolutionResult(true, 200, null, null, explicitIp.ToString(), AdvertisesLan: false);
            }

            // Resolve active Tailscale IPv4 (100.64.0.0/10) first, then Tailscale IPv6 (fd7a:115c:a1e0::/48).
            IPAddress? firstV4 = null;
            IPAddress? firstV6 = null;
            foreach (var iface in activeInterfaces)
            {
                if (!IPAddress.TryParse(iface.Address, out var ip)) continue;
                if (!IsTailscaleIp(ip)) continue;
                if (ip.AddressFamily == AddressFamily.InterNetwork && firstV4 is null)
                    firstV4 = ip;
                else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && firstV6 is null)
                    firstV6 = ip;
            }

            var chosen = firstV4 ?? firstV6;
            if (chosen is null)
            {
                return new BindResolutionResult(
                    false,
                    503,
                    "tailscale_interface_unavailable",
                    "Tailscale-only mode requires an active Tailscale interface, but none was detected.",
                    null,
                    false);
            }

            return new BindResolutionResult(true, 200, null, null, chosen.ToString(), AdvertisesLan: false);
        }

        if (!string.IsNullOrWhiteSpace(transport.BindAddress))
        {
            if (!IPAddress.TryParse(transport.BindAddress.Trim(), out var ip))
                return new BindResolutionResult(false, 400, "invalid_input", $"Invalid bindAddress '{transport.BindAddress}'.", null, false);
            var isWildcard = ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);
            var isLan = !IsTailscaleIp(ip) && !IPAddress.IsLoopback(ip);
            return new BindResolutionResult(true, 200, null, null, ip.ToString(), AdvertisesLan: isWildcard || isLan);
        }

        return new BindResolutionResult(true, 200, null, null, "0.0.0.0", AdvertisesLan: true);
    }

    /// <summary>
    /// Classifies whether transitioning from <paramref name="previous"/> to <paramref name="next"/> is a security restriction
    /// (Spec §9.4 — failed restriction requests must NEVER silently restart a broader previous listener).
    /// </summary>
    public static bool IsRestrictionTransition(SecurityPolicy previous, SecurityPolicy next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);

        if (ShouldRunHttpsListener(previous) && !ShouldRunHttpsListener(next)) return true;
        if (previous.Capabilities.AcceptCompute.Enabled && !next.Capabilities.AcceptCompute.Enabled) return true;
        if (previous.Capabilities.AllowRemoteAdmin.Enabled && !next.Capabilities.AllowRemoteAdmin.Enabled) return true;
        if (previous.Capabilities.SendCompute.Enabled && !next.Capabilities.SendCompute.Enabled) return true;
        if (next.Capabilities.SendCompute.LocalOnlyCategories.Any(cat =>
            !previous.Capabilities.SendCompute.LocalOnlyCategories.Contains(cat, StringComparer.Ordinal)))
        {
            return true;
        }

        foreach (var (key, prevEntry) in previous.Capabilities.ShareApps)
        {
            if (!prevEntry.Enabled) continue;
            if (!next.Capabilities.ShareApps.TryGetValue(key, out var nextEntry) || !nextEntry.Enabled)
                return true;
            if (prevEntry.AllowEdits && !nextEntry.AllowEdits)
                return true;
        }

        foreach (var (peerId, prevPeer) in previous.OutboundPeers)
        {
            if (!prevPeer.Enabled) continue;
            if (!next.OutboundPeers.TryGetValue(peerId, out var nextPeer) || !nextPeer.Enabled)
                return true;
            if (nextPeer.DeniedDataCategories is { Count: > 0 }
                && nextPeer.DeniedDataCategories.Any(c =>
                    prevPeer.DeniedDataCategories is null
                    || !prevPeer.DeniedDataCategories.Contains(c, StringComparer.Ordinal)))
            {
                return true;
            }
        }

        if (!previous.Transport.TailscaleOnly && next.Transport.TailscaleOnly) return true;

        var prevWildcard = IsWildcardBind(previous.Transport.BindAddress);
        var nextWildcard = IsWildcardBind(next.Transport.BindAddress);
        if (prevWildcard && !nextWildcard) return true;

        return false;
    }

    /// <summary>
    /// Computes the exact <c>Set-Cookie</c> directives to issue on <c>POST /pair/redeem</c> and <c>POST /pair/session</c>
    /// (Spec §3.6: single-app grant issues ONLY <c>minnex_&lt;app&gt;_gw</c>; <c>minnex_gw</c> is issued ONLY for explicit <c>suite</c> grants).
    /// </summary>
    public static IReadOnlyList<GatewayCookieSpec> ComputeCookiesForDevice(
        DeviceRecord device,
        string landingApp,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!IsValidAppId(landingApp) || string.Equals(landingApp, "node", StringComparison.Ordinal))
            return [];

        if (device.Generation < 1)
            return [];

        if (!string.Equals(device.MigrationState, MigrationStates.Explicit, StringComparison.Ordinal)
            && !string.Equals(device.MigrationState, MigrationStates.LegacyMigrated, StringComparison.Ordinal))
        {
            return [];
        }

        var hasSuiteGrant = false;
        var hasMatchingAppGrant = false;
        foreach (var grant in device.Grants)
        {
            if (!grant.IsActiveAt(now)) continue;
            if (grant.Type is not (GrantTypes.AppView or GrantTypes.AppEdit)) continue;
            if (grant.Target is null) continue;

            if (string.Equals(grant.Target.Kind, "suite", StringComparison.Ordinal))
            {
                if (grant.Target.IncludeFutureApps
                    || (grant.Target.GrantedAppsSnapshot is not null
                        && grant.Target.GrantedAppsSnapshot.Contains(landingApp, StringComparer.Ordinal)))
                {
                    hasSuiteGrant = true;
                    hasMatchingAppGrant = true;
                }
            }
            else if (string.Equals(grant.Target.Kind, "app", StringComparison.Ordinal)
                && string.Equals(grant.Target.App, landingApp, StringComparison.Ordinal))
            {
                hasMatchingAppGrant = true;
            }
        }

        if (!hasMatchingAppGrant) return [];

        var appPath = string.Equals(landingApp, "home", StringComparison.Ordinal) ? "/" : $"/{landingApp}/";
        var cookies = new List<GatewayCookieSpec>(hasSuiteGrant ? 2 : 1)
        {
            new($"minnex_{landingApp}_gw", appPath, Secure: true, HttpOnly: true, SameSite: "Lax"),
        };

        if (hasSuiteGrant)
            cookies.Add(new GatewayCookieSpec("minnex_gw", "/", Secure: true, HttpOnly: true, SameSite: "Lax"));

        return cookies;
    }

    /// <summary>Builds a secret-safe HTTPS browser pairing URL using a URL fragment (<c>#code=</c>, never <c>?code=</c>).</summary>
    public static string BuildBrowserPairUrl(string gatewayUrl, string? app, string? inviteId, string? code)
    {
        var baseUrl = (gatewayUrl ?? "").TrimEnd('/');
        var queryParts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(app) && IsValidAppId(app) && !string.Equals(app, "node", StringComparison.Ordinal))
            queryParts.Add($"app={Uri.EscapeDataString(app)}");
        if (!string.IsNullOrWhiteSpace(inviteId))
            queryParts.Add($"invite={Uri.EscapeDataString(inviteId)}");

        var query = queryParts.Count > 0 ? "?" + string.Join('&', queryParts) : "";
        var fragment = !string.IsNullOrWhiteSpace(code) ? $"#code={Uri.EscapeDataString(code)}" : "";
        return $"{baseUrl}/pair{query}{fragment}";
    }

    /// <summary>Inspects a browser QR pairing URL for HTTPS and fragment-only secret hygiene (CI-004).</summary>
    public static PairUrlCheckResult InspectPairUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return new PairUrlCheckResult(false, "", false, false);

        var queryHasCode = ContainsKeyInFormString(uri.Query.TrimStart('?'), "code");
        var fragmentHasCode = ContainsKeyInFormString(uri.Fragment.TrimStart('#'), "code");
        var isHttps = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        return new PairUrlCheckResult(isHttps && !queryHasCode, uri.Scheme.ToLowerInvariant(), queryHasCode, fragmentHasCode);
    }

    /// <summary>Returns true iff <paramref name="ip"/> belongs to Tailscale IPv4 (<c>100.64.0.0/10</c>) or IPv6 (<c>fd7a:115c:a1e0::/48</c>).</summary>
    public static bool IsTailscaleIp(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
            return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && b.Length == 16)
            return b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
        return false;
    }

    /// <summary>
    /// Strictly canonicalizes a request sub-path with exact 1:1 parity to <c>@tjalve/minnex-desktop</c>:
    /// rejects raw NUL/control characters before stripping <c>#fragment</c>/<c>?query</c>, rejects backslashes,
    /// validates wire percent-encoding strictly on Pass 0, decodes contiguous <c>%XX</c> runs on Passes 1–2
    /// (preserving benign literal <c>%</c> from <c>%25</c> while failing closed on invalid UTF-8, decoded control/backslash,
    /// or residual <c>%XX</c> after 3 passes), collapses slashes, resolves <c>.</c>/<c>..</c> clamped at <c>/</c>,
    /// and strips trailing slashes.
    /// </summary>
    public static bool TryNormalizeSubPath(string? rawSubPath, out string normalized)
    {
        normalized = "/";
        if (rawSubPath is null)
            return true;

        // Reject raw NUL or ASCII control characters anywhere in the input BEFORE stripping #fragment / ?query.
        if (ContainsControlChar(rawSubPath))
            return false;

        var trimmed = rawSubPath.Trim();
        var hash = trimmed.IndexOf('#');
        if (hash >= 0) trimmed = trimmed[..hash];
        var query = trimmed.IndexOf('?');
        var rawPath = query >= 0 ? trimmed[..query] : trimmed;

        if (ContainsControlOrBackslash(rawPath))
            return false;
        if (rawPath.Length == 0)
            return true;

        // Pass 0: validate wire percent-encoding strictly before decoding once.
        if (HasMalformedPercent(rawPath))
            return false;

        var decoded = rawPath;
        if (HasPercentEscape(decoded))
        {
            if (!TryDecodeAllPercentStrict(decoded, out decoded))
                return false;
            if (ContainsControlOrBackslash(decoded))
                return false;
        }

        // Passes 1..2: decode only contiguous %[0-9a-fA-F]{2} runs as strict UTF-8 so benign decoded
        // literal "%" characters (e.g. "100%25-complete.md" -> "100%-complete.md") remain valid while
        // multi-encoded bypasses (%2561, %2500, %255c, %25c0%25af) are caught and fail closed.
        const int maxDecodePasses = 3;
        for (var pass = 1; pass < maxDecodePasses; pass++)
        {
            if (!HasPercentEscape(decoded))
                break;
            if (!TryDecodePercentRunsStrict(decoded, out var next))
                return false;
            if (ContainsControlOrBackslash(next))
                return false;
            if (string.Equals(next, decoded, StringComparison.Ordinal))
                break;
            decoded = next;
        }

        if (HasPercentEscape(decoded) || ContainsControlOrBackslash(decoded))
            return false;

        var segments = new List<string>();
        foreach (var rawSeg in decoded.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg == ".")
                continue;
            if (rawSeg == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(rawSeg);
        }

        normalized = segments.Count == 0 ? "/" : "/" + string.Join('/', segments);
        return true;
    }

    static bool ContainsControlChar(string value)
    {
        foreach (var ch in value)
        {
            if (ch <= 0x1F || ch == 0x7F)
                return true;
        }
        return false;
    }

    static bool ContainsControlOrBackslash(string value)
    {
        foreach (var ch in value)
        {
            if (ch <= 0x1F || ch == 0x7F || ch == '\\')
                return true;
        }
        return false;
    }

    static bool HasMalformedPercent(string input)
    {
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '%')
            {
                if (i + 2 >= input.Length || HexDigit(input[i + 1]) < 0 || HexDigit(input[i + 2]) < 0)
                    return true;
                i += 2;
            }
        }
        return false;
    }

    static bool HasPercentEscape(string input)
    {
        for (var i = 0; i + 2 < input.Length; i++)
        {
            if (input[i] == '%' && HexDigit(input[i + 1]) >= 0 && HexDigit(input[i + 2]) >= 0)
                return true;
        }
        return false;
    }

    static bool TryDecodeAllPercentStrict(string input, out string decoded)
    {
        decoded = input;
        if (!input.Contains('%', StringComparison.Ordinal))
            return true;

        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var sb = new StringBuilder(input.Length);
        var runBytes = new List<byte>();

        for (var i = 0; i < input.Length;)
        {
            if (input[i] == '%')
            {
                runBytes.Clear();
                while (i + 2 < input.Length && input[i] == '%')
                {
                    var hi = HexDigit(input[i + 1]);
                    var lo = HexDigit(input[i + 2]);
                    if (hi < 0 || lo < 0)
                        return false;
                    runBytes.Add((byte)((hi << 4) | lo));
                    i += 3;
                }
                if (i < input.Length && input[i] == '%')
                    return false;
                try { sb.Append(utf8Strict.GetString(runBytes.ToArray())); }
                catch (DecoderFallbackException) { return false; }
            }
            else
            {
                sb.Append(input[i++]);
            }
        }

        decoded = sb.ToString();
        return true;
    }

    static bool TryDecodePercentRunsStrict(string input, out string decoded)
    {
        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var sb = new StringBuilder(input.Length);
        var runBytes = new List<byte>();

        for (var i = 0; i < input.Length;)
        {
            if (input[i] == '%' && i + 2 < input.Length && HexDigit(input[i + 1]) >= 0 && HexDigit(input[i + 2]) >= 0)
            {
                runBytes.Clear();
                while (i + 2 < input.Length && input[i] == '%' && HexDigit(input[i + 1]) >= 0 && HexDigit(input[i + 2]) >= 0)
                {
                    var hi = HexDigit(input[i + 1]);
                    var lo = HexDigit(input[i + 2]);
                    runBytes.Add((byte)((hi << 4) | lo));
                    i += 3;
                }
                try { sb.Append(utf8Strict.GetString(runBytes.ToArray())); }
                catch (DecoderFallbackException)
                {
                    decoded = input;
                    return false;
                }
            }
            else
            {
                sb.Append(input[i++]);
            }
        }

        decoded = sb.ToString();
        return true;
    }

    static int HexDigit(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1,
    };

    static bool PathStartsWithSegment(string lowerPath, string lowerSegment) =>
        string.Equals(lowerPath, lowerSegment, StringComparison.Ordinal)
        || lowerPath.StartsWith(lowerSegment + "/", StringComparison.Ordinal);

    /// <summary>
    /// Returns true when <c>(app, method, subPath)</c> is a host-only administrative route forbidden to remote viewers
    /// even with an <c>app:edit</c> grant (1:1 parity with <c>@tjalve/minnex-desktop</c>).
    /// Fails closed (<c>true</c>) on malformed percent-encoding, control chars, or backslashes.
    /// </summary>
    public static bool IsHostAdminPath(string app, string method, string? subPath)
    {
        if (!TryNormalizeSubPath(subPath, out var normalized))
            return true;
        return IsHostAdminCanonicalPath(app, method, normalized);
    }

    static bool IsHostAdminCanonicalPath(string app, string method, string normalized)
    {
        var lower = normalized.ToLowerInvariant();
        var safe = IsSafeHttpMethod(method);

        if (string.Equals(app, "photos", StringComparison.Ordinal))
        {
            return lower == "/api/app/runtime/shutdown"
                || PathStartsWithSegment(lower, "/api/app/host")
                || (PathStartsWithSegment(lower, "/api/app/apps") && (!safe || lower != "/api/app/apps"))
                || (PathStartsWithSegment(lower, "/api/app/library-folders") && (!safe || lower != "/api/app/library-folders"))
                || lower == "/api/app/setup/locations"
                || PathStartsWithSegment(lower, "/api/app/setup/backends")
                || PathStartsWithSegment(lower, "/api/app/setup/functions")
                || PathStartsWithSegment(lower, "/api/app/setup/routes")
                || lower == "/api/app/network/access"
                || lower == "/api/app/network/computer-name"
                || lower == "/api/app/network/pair"
                || PathStartsWithSegment(lower, "/api/app/network/devices")
                || PathStartsWithSegment(lower, "/api/app/network/nodes")
                || PathStartsWithSegment(lower, "/api/app/network/compute")
                || PathStartsWithSegment(lower, "/api/app/about/updates");
        }

        if (string.Equals(app, "study", StringComparison.Ordinal))
        {
            if (safe) return false;
            return lower == "/api/network/settings"
                || lower == "/api/network/computer-name"
                || lower == "/api/network/pair"
                || PathStartsWithSegment(lower, "/api/network/devices")
                || lower == "/api/storage/clear-tile-cache"
                || lower == "/api/storage/delete-migration-backups"
                || lower == "/api/storage/locations"
                || PathStartsWithSegment(lower, "/api/app-updates")
                || StudyAppOpenRegex().IsMatch(normalized);
        }

        // Generic host-admin guard for all future Minnex apps.
        if (lower == "/api/app/runtime/shutdown"
            || PathStartsWithSegment(lower, "/api/app/host")
            || lower == "/api/app/network/access"
            || lower == "/api/app/network/computer-name"
            || lower == "/api/app/network/pair"
            || PathStartsWithSegment(lower, "/api/app/network/devices")
            || PathStartsWithSegment(lower, "/api/app/network/nodes")
            || PathStartsWithSegment(lower, "/api/app/network/compute")
            || PathStartsWithSegment(lower, "/api/app/about/updates"))
        {
            return true;
        }

        if (!safe
            && (lower == "/api/network/settings"
                || lower == "/api/network/computer-name"
                || lower == "/api/network/pair"
                || PathStartsWithSegment(lower, "/api/network/devices")
                || lower == "/api/storage/locations"
                || PathStartsWithSegment(lower, "/api/app-updates")))
        {
            return true;
        }

        return false;
    }

    /// <summary>Returns true if the request is allowed while Minnex.Node is draining.</summary>
    public static bool IsAllowedWhileDraining(string method, string app, string? subPath)
    {
        var path = subPath ?? "/";
        if (string.Equals(app, "node", StringComparison.Ordinal))
        {
            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(path, "/health", StringComparison.Ordinal) || string.Equals(path, "/v1/status", StringComparison.Ordinal)))
            {
                return true;
            }
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && string.Equals(path, "/v1/drain", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Returns true if the request is allowed while the peer listener security circuit breaker is active.</summary>
    public static bool IsAllowedWhilePeerListenerPaused(string method, string app, string? subPath) =>
        string.Equals(app, "node", StringComparison.Ordinal)
        && ((string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(subPath, "/health", StringComparison.Ordinal) || string.Equals(subPath, "/v1/status", StringComparison.Ordinal)))
            || (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(subPath, "/v1/admin/update", StringComparison.Ordinal)));

    /// <summary>Returns true when <paramref name="grant"/> references the specified <paramref name="shareKey"/>.</summary>
    public static bool GrantMatchesShareKey(ApprovedGrantTemplate grant, string shareKey)
    {
        if (grant.Type is not (GrantTypes.AppView or GrantTypes.AppEdit) || grant.Target is null)
            return false;
        if (string.Equals(grant.Target.Kind, "suite", StringComparison.Ordinal))
        {
            var colon = shareKey.IndexOf(':');
            var app = colon >= 0 ? shareKey[..colon] : shareKey;
            return grant.Target.IncludeFutureApps
                || (grant.Target.GrantedAppsSnapshot?.Contains(app, StringComparer.Ordinal) == true);
        }
        var targetKey = string.IsNullOrEmpty(grant.Target.LibraryId)
            ? grant.Target.App
            : $"{grant.Target.App}:{grant.Target.LibraryId}";
        return string.Equals(targetKey, shareKey, StringComparison.Ordinal);
    }

    /// <summary>Strictly validates a <see cref="SecurityPolicy"/> instance.</summary>
    public static void ValidateSecurityPolicy(SecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!string.Equals(policy.Format, ZeroTrustFormats.SecurityPolicy, StringComparison.Ordinal))
            throw new ZeroTrustPolicyException($"format must be \"{ZeroTrustFormats.SecurityPolicy}\".", "format");
        if (policy.PolicyVersion < 1)
            throw new ZeroTrustPolicyException("policyVersion must be >= 1.", "policyVersion");

        if (!policy.Capabilities.RunLocal.Enabled)
            throw new ZeroTrustPolicyException("capabilities.runLocal.enabled must be true.", "capabilities.runLocal.enabled");

        var seenLocalOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cat in policy.Capabilities.SendCompute.LocalOnlyCategories)
        {
            if (!DataCategories.IsValid(cat))
                throw new ZeroTrustPolicyException($"Unknown data category '{cat}' in sendCompute.localOnlyCategories.", "capabilities.sendCompute.localOnlyCategories");
            if (!seenLocalOnly.Add(cat))
                throw new ZeroTrustPolicyException($"Duplicate data category '{cat}' in sendCompute.localOnlyCategories.", "capabilities.sendCompute.localOnlyCategories");
        }

        ValidateAllowList(policy.Capabilities.AcceptCompute.AllowedApps, "capabilities.acceptCompute.allowedApps", IsValidAppId, "must be a valid app id");
        ValidateAllowList(policy.Capabilities.AcceptCompute.AllowedDataCategories, "capabilities.acceptCompute.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");

        foreach (var (key, entry) in policy.Capabilities.ShareApps)
        {
            if (!IsValidShareKey(key))
                throw new ZeroTrustPolicyException($"Invalid shareApps key '{key}'.", $"capabilities.shareApps.{key}");
            if (!IsValidAppId(entry.App))
                throw new ZeroTrustPolicyException($"Invalid app id '{entry.App}' in shareApps['{key}'].", $"capabilities.shareApps.{key}.app");
            if (entry.LibraryId is not null && (entry.LibraryId.Length < 1 || entry.LibraryId.Length > 120))
                throw new ZeroTrustPolicyException($"Invalid libraryId in shareApps['{key}'].", $"capabilities.shareApps.{key}.libraryId");
            if (!string.Equals(entry.Key, key, StringComparison.Ordinal))
                throw new ZeroTrustPolicyException($"shareApps key '{key}' does not match entry app/libraryId '{entry.Key}'.", $"capabilities.shareApps.{key}");
            if (entry.ShareGeneration < 1 || entry.ShareGeneration > MaxPolicyGeneration)
                throw new ZeroTrustPolicyException($"shareGeneration must be between 1 and {MaxPolicyGeneration} in shareApps['{key}'].", $"capabilities.shareApps.{key}.shareGeneration");
        }

        if (!policy.Transport.RequireHttps)
            throw new ZeroTrustPolicyException("transport.requireHttps must be true.", "transport.requireHttps", "https_required");
        if (policy.Transport.Port is { } port)
        {
            if (port is 80 or 443 || port < MinUnprivilegedPort || port > MaxPort)
                throw new ZeroTrustPolicyException($"transport.port must be between {MinUnprivilegedPort} and {MaxPort} and never 80 or 443.", "transport.port");
        }
        if (policy.Transport.BindAddress is not null && !IPAddress.TryParse(policy.Transport.BindAddress, out _))
            throw new ZeroTrustPolicyException($"transport.bindAddress must be a valid IP address: '{policy.Transport.BindAddress}'.", "transport.bindAddress");
        if ((policy.Transport.TlsCertPath is null) != (policy.Transport.TlsKeyPath is null))
            throw new ZeroTrustPolicyException("transport.tlsCertPath and transport.tlsKeyPath must be set together.", "transport.tlsCertPath");

        foreach (var (peerKey, peer) in policy.OutboundPeers)
        {
            if (!IsValidPeerId(peerKey) || !string.Equals(peerKey, peer.PeerId, StringComparison.Ordinal))
                throw new ZeroTrustPolicyException($"Invalid outboundPeer key/peerId '{peerKey}'.", $"outboundPeers.{peerKey}");
            if (string.IsNullOrWhiteSpace(peer.Label) || peer.Label.Length > 120)
                throw new ZeroTrustPolicyException($"Invalid label on outboundPeer '{peerKey}'.", $"outboundPeers.{peerKey}.label");
            ValidateAllowList(peer.AllowedApps, $"outboundPeers.{peerKey}.allowedApps", IsValidAppId, "must be a valid app id");
            ValidateAllowList(peer.AllowedDataCategories, $"outboundPeers.{peerKey}.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");
            if (peer.DeniedDataCategories is not null)
            {
                var seenDenied = new HashSet<string>(StringComparer.Ordinal);
                foreach (var denied in peer.DeniedDataCategories)
                {
                    if (!DataCategories.IsValid(denied))
                        throw new ZeroTrustPolicyException($"Unknown data category '{denied}' in outboundPeers.{peerKey}.deniedDataCategories.", $"outboundPeers.{peerKey}.deniedDataCategories");
                    if (!seenDenied.Add(denied))
                        throw new ZeroTrustPolicyException($"Duplicate data category '{denied}' in outboundPeers.{peerKey}.deniedDataCategories.", $"outboundPeers.{peerKey}.deniedDataCategories");
                }
            }
            if (peer.PeerGeneration < 1 || peer.PeerGeneration > MaxPolicyGeneration)
                throw new ZeroTrustPolicyException($"peerGeneration must be between 1 and {MaxPolicyGeneration} on outboundPeer '{peerKey}'.", $"outboundPeers.{peerKey}.peerGeneration");
        }
    }

    /// <summary>Serializes a <see cref="SecurityPolicy"/> to canonical <c>minnex.security-policy/1</c> JSON.</summary>
    public static JsonObject SerializeSecurityPolicy(SecurityPolicy policy)
    {
        ValidateSecurityPolicy(policy);

        var shareAppsObj = new JsonObject();
        foreach (var (key, entry) in policy.Capabilities.ShareApps.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var eObj = new JsonObject
            {
                ["enabled"] = entry.Enabled,
                ["app"] = entry.App,
                ["libraryId"] = entry.LibraryId,
                ["allowEdits"] = entry.AllowEdits,
                ["shareGeneration"] = entry.ShareGeneration,
            };
            shareAppsObj[key] = eObj;
        }

        var transportObj = new JsonObject
        {
            ["requireHttps"] = true,
            ["tailscaleEnabled"] = policy.Transport.TailscaleEnabled,
            ["tailscaleOnly"] = policy.Transport.TailscaleOnly,
        };
        if (policy.Transport.BindAddress is not null) transportObj["bindAddress"] = policy.Transport.BindAddress;
        if (policy.Transport.Port is { } port) transportObj["port"] = port;
        if (policy.Transport.TlsCertPath is not null) transportObj["tlsCertPath"] = policy.Transport.TlsCertPath;
        if (policy.Transport.TlsKeyPath is not null) transportObj["tlsKeyPath"] = policy.Transport.TlsKeyPath;

        var outboundObj = new JsonObject();
        foreach (var (key, peer) in policy.OutboundPeers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var pObj = new JsonObject
            {
                ["peerId"] = peer.PeerId,
                ["label"] = peer.Label,
                ["enabled"] = peer.Enabled,
                ["allowedApps"] = peer.AllowedApps.ToJson(),
                ["allowedDataCategories"] = peer.AllowedDataCategories.ToJson(),
            };
            if (peer.DeniedDataCategories is { Count: > 0 })
            {
                pObj["deniedDataCategories"] = new JsonArray(peer.DeniedDataCategories.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
            }
            pObj["peerGeneration"] = peer.PeerGeneration;
            outboundObj[key] = pObj;
        }

        return new JsonObject
        {
            ["format"] = ZeroTrustFormats.SecurityPolicy,
            ["policyVersion"] = policy.PolicyVersion,
            ["capabilities"] = new JsonObject
            {
                ["runLocal"] = new JsonObject { ["enabled"] = true },
                ["sendCompute"] = new JsonObject
                {
                    ["enabled"] = policy.Capabilities.SendCompute.Enabled,
                    ["localOnlyCategories"] = new JsonArray(policy.Capabilities.SendCompute.LocalOnlyCategories.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                },
                ["acceptCompute"] = new JsonObject
                {
                    ["enabled"] = policy.Capabilities.AcceptCompute.Enabled,
                    ["allowedApps"] = policy.Capabilities.AcceptCompute.AllowedApps.ToJson(),
                    ["allowedDataCategories"] = policy.Capabilities.AcceptCompute.AllowedDataCategories.ToJson(),
                },
                ["shareApps"] = shareAppsObj,
                ["allowRemoteAdmin"] = new JsonObject { ["enabled"] = policy.Capabilities.AllowRemoteAdmin.Enabled },
            },
            ["transport"] = transportObj,
            ["outboundPeers"] = outboundObj,
        };
    }

    /// <summary>Parses a <c>minnex.security-policy/1</c> JSON object with strict schema checks.</summary>
    public static SecurityPolicy ParseSecurityPolicy(JsonObject? obj, bool allowPartialForEvaluation = false)
    {
        if (obj is null)
            throw new ZeroTrustPolicyException("Security policy object is required.");

        if (!allowPartialForEvaluation)
            RejectUnknownKeys(obj, PolicyRootKeys, "policy");

        string format;
        int policyVersion;
        if (allowPartialForEvaluation)
        {
            format = (string?)obj["format"] ?? ZeroTrustFormats.SecurityPolicy;
            policyVersion = obj["policyVersion"] is JsonValue pv && pv.TryGetValue<int>(out var v) ? v : 1;
        }
        else
        {
            format = ReadRequiredString(obj, "format", "policy");
            policyVersion = ReadRequiredInt(obj, "policyVersion", "policy");
        }

        var capsObj = obj["capabilities"] as JsonObject
            ?? throw new ZeroTrustPolicyException("capabilities must be an object.", "capabilities");
        if (!allowPartialForEvaluation)
            RejectUnknownKeys(capsObj, CapabilityKeys, "capabilities");

        // runLocal
        var runLocal = new RunLocalCapability(true);
        if (capsObj["runLocal"] is JsonObject runLocalObj)
        {
            if (!allowPartialForEvaluation) RejectUnknownKeys(runLocalObj, ["enabled"], "capabilities.runLocal");
            var runEnabled = ReadRequiredBool(runLocalObj, "enabled", "capabilities.runLocal");
            if (!runEnabled)
                throw new ZeroTrustPolicyException("capabilities.runLocal.enabled must be true.", "capabilities.runLocal.enabled");
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("capabilities.runLocal must be an object.", "capabilities.runLocal");
        }

        // sendCompute
        var sendCompute = SendComputeCapability.Default();
        if (capsObj["sendCompute"] is JsonObject sendObj)
        {
            if (!allowPartialForEvaluation) RejectUnknownKeys(sendObj, SendComputeKeys, "capabilities.sendCompute");
            var enabled = ReadRequiredBool(sendObj, "enabled", "capabilities.sendCompute");
            var localOnly = ReadUniqueStringArray(sendObj, "localOnlyCategories", "capabilities.sendCompute", DataCategories.IsValid, "must be a canonical data category");
            sendCompute = new SendComputeCapability(enabled, localOnly);
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("capabilities.sendCompute must be an object.", "capabilities.sendCompute");
        }

        // acceptCompute
        var acceptCompute = AcceptComputeCapability.Default();
        if (capsObj["acceptCompute"] is JsonObject acceptObj)
        {
            if (!allowPartialForEvaluation) RejectUnknownKeys(acceptObj, AcceptComputeKeys, "capabilities.acceptCompute");
            var enabled = ReadRequiredBool(acceptObj, "enabled", "capabilities.acceptCompute");
            var allowedApps = ScopeAllowList.FromJson(acceptObj["allowedApps"], "capabilities.acceptCompute.allowedApps", IsValidAppId, "must be a valid app id");
            var allowedCats = ScopeAllowList.FromJson(acceptObj["allowedDataCategories"], "capabilities.acceptCompute.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");
            acceptCompute = new AcceptComputeCapability(enabled, allowedApps, allowedCats);
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("capabilities.acceptCompute must be an object.", "capabilities.acceptCompute");
        }

        // shareApps
        var shareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
        if (capsObj["shareApps"] is JsonObject shareObj)
        {
            foreach (var (key, value) in shareObj)
            {
                if (value is not JsonObject entryObj)
                    throw new ZeroTrustPolicyException($"capabilities.shareApps.{key} must be an object.", $"capabilities.shareApps.{key}");
                RejectUnknownKeys(entryObj, ShareAppEntryKeys, $"capabilities.shareApps.{key}");
                var enabled = ReadRequiredBool(entryObj, "enabled", $"capabilities.shareApps.{key}");
                var app = ReadRequiredString(entryObj, "app", $"capabilities.shareApps.{key}");
                var libraryId = ReadOptionalString(entryObj, "libraryId", $"capabilities.shareApps.{key}");
                var allowEdits = ReadRequiredBool(entryObj, "allowEdits", $"capabilities.shareApps.{key}");
                var shareGen = ReadRequiredLong(entryObj, "shareGeneration", $"capabilities.shareApps.{key}");
                shareApps[key] = new ShareAppEntry(enabled, app, libraryId, allowEdits, shareGen);
            }
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("capabilities.shareApps must be an object.", "capabilities.shareApps");
        }

        // allowRemoteAdmin
        var allowRemoteAdmin = new AllowRemoteAdminCapability(false);
        if (capsObj["allowRemoteAdmin"] is JsonObject adminObj)
        {
            if (!allowPartialForEvaluation) RejectUnknownKeys(adminObj, ["enabled"], "capabilities.allowRemoteAdmin");
            allowRemoteAdmin = new AllowRemoteAdminCapability(ReadRequiredBool(adminObj, "enabled", "capabilities.allowRemoteAdmin"));
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("capabilities.allowRemoteAdmin must be an object.", "capabilities.allowRemoteAdmin");
        }

        // transport
        var transport = new SecurityTransportPolicy(RequireHttps: true);
        if (obj["transport"] is JsonObject transportObj)
        {
            RejectUnknownKeys(transportObj, TransportKeys, "transport");
            var reqHttps = ReadRequiredBool(transportObj, "requireHttps", "transport");
            if (!reqHttps)
                throw new ZeroTrustPolicyException("transport.requireHttps must be true.", "transport.requireHttps", "https_required");
            var tsEnabled = ReadRequiredBool(transportObj, "tailscaleEnabled", "transport");
            var tsOnly = ReadRequiredBool(transportObj, "tailscaleOnly", "transport");
            var bindAddr = ReadOptionalString(transportObj, "bindAddress", "transport");
            var port = ReadOptionalInt(transportObj, "port", "transport");
            var certPath = ReadOptionalString(transportObj, "tlsCertPath", "transport");
            var keyPath = ReadOptionalString(transportObj, "tlsKeyPath", "transport");
            transport = new SecurityTransportPolicy(reqHttps, tsEnabled, tsOnly, bindAddr, port, certPath, keyPath);
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("transport must be an object.", "transport");
        }

        // outboundPeers
        var outboundPeers = new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal);
        if (obj["outboundPeers"] is JsonObject peersObj)
        {
            foreach (var (peerKey, peerVal) in peersObj)
            {
                if (peerVal is not JsonObject peerObj)
                    throw new ZeroTrustPolicyException($"outboundPeers.{peerKey} must be an object.", $"outboundPeers.{peerKey}");
                outboundPeers[peerKey] = ParseOutboundPeerPolicy(peerObj, $"outboundPeers.{peerKey}");
            }
        }
        else if (!allowPartialForEvaluation)
        {
            throw new ZeroTrustPolicyException("outboundPeers must be an object.", "outboundPeers");
        }

        var policy = new SecurityPolicy(
            format,
            policyVersion,
            new SecurityCapabilities(runLocal, sendCompute, acceptCompute, shareApps, allowRemoteAdmin),
            transport,
            outboundPeers);
        ValidateSecurityPolicy(policy);
        return policy;
    }

    /// <summary>
    /// Parses a single <see cref="OutboundPeerPolicy"/> from JSON. When <paramref name="defaultPeerGeneration"/>
    /// is provided (for <c>PATCH</c> entries), an omitted or null <c>peerGeneration</c> defaults to that value.
    /// </summary>
    public static OutboundPeerPolicy ParseOutboundPeerPolicy(
        JsonObject obj,
        string prefix = "peer",
        long? defaultPeerGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(obj);
        RejectUnknownKeys(obj, OutboundPeerKeys, prefix);
        var peerId = ReadRequiredString(obj, "peerId", prefix);
        var label = ReadRequiredString(obj, "label", prefix);
        var enabled = ReadRequiredBool(obj, "enabled", prefix);
        var allowedApps = ScopeAllowList.FromJson(obj["allowedApps"], $"{prefix}.allowedApps", IsValidAppId, "must be a valid app id");
        var allowedCats = ScopeAllowList.FromJson(obj["allowedDataCategories"], $"{prefix}.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");
        IReadOnlyList<string>? deniedCats = null;
        if (obj["deniedDataCategories"] is not null && obj["deniedDataCategories"]!.GetValueKind() != JsonValueKind.Null)
        {
            deniedCats = ReadUniqueStringArray(obj, "deniedDataCategories", prefix, DataCategories.IsValid, "must be a canonical data category");
        }

        long peerGen;
        if (defaultPeerGeneration is { } fallbackGen
            && (!obj.TryGetPropertyValue("peerGeneration", out var pgNode) || pgNode is null || pgNode.GetValueKind() == JsonValueKind.Null))
        {
            peerGen = fallbackGen;
        }
        else
        {
            peerGen = ReadRequiredLong(obj, "peerGeneration", prefix);
        }

        if (peerGen < 1 || peerGen > MaxPolicyGeneration)
        {
            throw new ZeroTrustPolicyException(
                $"peerGeneration must be between 1 and {MaxPolicyGeneration} on {prefix}.",
                $"{prefix}.peerGeneration");
        }

        return new OutboundPeerPolicy(peerId, label, enabled, allowedApps, allowedCats, deniedCats, peerGen);
    }

    /// <summary>
    /// Normalizes <c>PolicyVersion</c> (<c>previous.PolicyVersion + 1</c>), <c>ShareGeneration</c>, and
    /// <c>PeerGeneration</c> monotonically across a policy transition from <paramref name="previous"/> to
    /// <paramref name="requested"/>. Optional <paramref name="shareGenerationFloors"/> and
    /// <paramref name="peerGenerationFloors"/> retain high-water marks for keys removed and later re-added.
    /// </summary>
    public static SecurityPolicy NormalizeGenerations(
        SecurityPolicy previous,
        SecurityPolicy requested,
        IReadOnlyDictionary<string, long>? shareGenerationFloors = null,
        IReadOnlyDictionary<string, long>? peerGenerationFloors = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(requested);

        var shares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
        foreach (var (key, entry) in requested.Capabilities.ShareApps)
        {
            long minGen = 1;
            if (previous.Capabilities.ShareApps.TryGetValue(key, out var prev))
            {
                minGen = (prev.Enabled != entry.Enabled || prev.AllowEdits != entry.AllowEdits)
                    ? IncrementGeneration(prev.ShareGeneration, $"capabilities.shareApps.{key}.shareGeneration")
                    : prev.ShareGeneration;
                if (shareGenerationFloors is not null && shareGenerationFloors.TryGetValue(key, out var floor) && floor > minGen)
                    minGen = floor;
            }
            else if (shareGenerationFloors is not null && shareGenerationFloors.TryGetValue(key, out var removedFloor))
            {
                minGen = IncrementGeneration(removedFloor, $"capabilities.shareApps.{key}.shareGeneration");
            }

            shares[key] = entry.ShareGeneration < minGen
                ? entry with { ShareGeneration = minGen }
                : entry;
        }

        var peers = new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal);
        foreach (var (peerId, entry) in requested.OutboundPeers)
        {
            long minGen = 1;
            if (previous.OutboundPeers.TryGetValue(peerId, out var prev))
            {
                var permsChanged = prev.Enabled != entry.Enabled
                    || !prev.AllowedApps.Equals(entry.AllowedApps)
                    || !prev.AllowedDataCategories.Equals(entry.AllowedDataCategories)
                    || !SameStringSet(prev.DeniedDataCategories, entry.DeniedDataCategories);
                minGen = permsChanged
                    ? IncrementGeneration(prev.PeerGeneration, $"outboundPeers.{peerId}.peerGeneration")
                    : prev.PeerGeneration;
                if (peerGenerationFloors is not null && peerGenerationFloors.TryGetValue(peerId, out var floor) && floor > minGen)
                    minGen = floor;
            }
            else if (peerGenerationFloors is not null && peerGenerationFloors.TryGetValue(peerId, out var removedFloor))
            {
                minGen = IncrementGeneration(removedFloor, $"outboundPeers.{peerId}.peerGeneration");
            }

            peers[peerId] = entry.PeerGeneration < minGen
                ? entry with { PeerGeneration = minGen }
                : entry;
        }

        var nextVersion = previous.PolicyVersion < int.MaxValue
            ? previous.PolicyVersion + 1
            : throw new ZeroTrustPolicyException("policyVersion overflow.", "policyVersion");

        return requested with
        {
            PolicyVersion = nextVersion,
            Capabilities = requested.Capabilities with { ShareApps = shares },
            OutboundPeers = peers,
        };
    }

    static long IncrementGeneration(long generation, string field)
    {
        if (generation >= long.MaxValue)
            throw new ZeroTrustPolicyException($"{field} overflow.", field);
        return generation + 1;
    }

    /// <summary>
    /// Atomically merges a scoped partial patch object onto <paramref name="current"/> with fail-closed
    /// unknown-key rejection at every level, optional <c>expectedPolicyVersion</c> optimistic concurrency checking
    /// (<c>409 policy_version_conflict</c>), generation normalization via <see cref="NormalizeGenerations"/>
    /// (monotonic relative to entries in <paramref name="current"/> and any supplied per-key floor maps for
    /// previously removed entries), and full <see cref="ValidateSecurityPolicy"/> verification.
    /// </summary>
    public static SecurityPolicy ApplyPatch(
        SecurityPolicy current,
        JsonObject? patchObj,
        IReadOnlyDictionary<string, long>? shareGenerationFloors = null,
        IReadOnlyDictionary<string, long>? peerGenerationFloors = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (patchObj is null)
            throw new ZeroTrustPolicyException("Security policy patch object is required.");

        RejectUnknownKeys(patchObj, PolicyPatchRootKeys, "patch");

        if (patchObj.TryGetPropertyValue("computerName", out var cnNode)
            && cnNode is not null
            && cnNode.GetValueKind() != JsonValueKind.Null)
        {
            if (cnNode is not JsonValue cnVal || cnVal.GetValueKind() != JsonValueKind.String)
                throw new ZeroTrustPolicyException("computerName must be a string or null.", "computerName");
            var trimmedName = cnVal.GetValue<string>().Trim();
            if (trimmedName.Length == 0 || trimmedName.Length > 120 || trimmedName.Any(char.IsControl))
            {
                throw new ZeroTrustPolicyException(
                    "computerName must be between 1 and 120 characters and must not contain control characters.",
                    "computerName");
            }
        }

        int? expectedPolicyVersion = null;
        if (patchObj.TryGetPropertyValue("expectedPolicyVersion", out var expectedNode))
        {
            if (expectedNode is not JsonValue ev || ev.GetValueKind() != JsonValueKind.Number || !ev.TryGetValue<int>(out var parsedExpected))
                throw new ZeroTrustPolicyException("expectedPolicyVersion must be an integer.", "expectedPolicyVersion");
            if (parsedExpected < 1)
                throw new ZeroTrustPolicyException("expectedPolicyVersion must be >= 1.", "expectedPolicyVersion");
            expectedPolicyVersion = parsedExpected;
        }

        var sendCompute = current.Capabilities.SendCompute;
        var acceptCompute = current.Capabilities.AcceptCompute;
        IReadOnlyDictionary<string, ShareAppEntry> shareApps = current.Capabilities.ShareApps;
        var allowRemoteAdmin = current.Capabilities.AllowRemoteAdmin;

        if (patchObj.TryGetPropertyValue("capabilities", out var rawCaps))
        {
            if (rawCaps is not JsonObject capsObj)
                throw new ZeroTrustPolicyException("capabilities must be an object.", "capabilities");
            RejectUnknownKeys(capsObj, PolicyPatchCapabilityKeys, "capabilities");

            if (capsObj.TryGetPropertyValue("sendCompute", out var rawSend))
            {
                if (rawSend is not JsonObject sendObj)
                    throw new ZeroTrustPolicyException("capabilities.sendCompute must be an object.", "capabilities.sendCompute");
                RejectUnknownKeys(sendObj, SendComputeKeys, "capabilities.sendCompute");
                var enabled = sendObj.ContainsKey("enabled")
                    ? ReadRequiredBool(sendObj, "enabled", "capabilities.sendCompute")
                    : sendCompute.Enabled;
                var localOnly = sendObj.ContainsKey("localOnlyCategories")
                    ? ReadUniqueStringArray(sendObj, "localOnlyCategories", "capabilities.sendCompute", DataCategories.IsValid, "must be a canonical data category")
                    : sendCompute.LocalOnlyCategories;
                sendCompute = new SendComputeCapability(enabled, localOnly);
            }

            if (capsObj.TryGetPropertyValue("acceptCompute", out var rawAccept))
            {
                if (rawAccept is not JsonObject acceptObj)
                    throw new ZeroTrustPolicyException("capabilities.acceptCompute must be an object.", "capabilities.acceptCompute");
                RejectUnknownKeys(acceptObj, AcceptComputeKeys, "capabilities.acceptCompute");
                var enabled = acceptObj.ContainsKey("enabled")
                    ? ReadRequiredBool(acceptObj, "enabled", "capabilities.acceptCompute")
                    : acceptCompute.Enabled;
                var allowedApps = acceptObj.ContainsKey("allowedApps")
                    ? ScopeAllowList.FromJson(acceptObj["allowedApps"], "capabilities.acceptCompute.allowedApps", IsValidAppId, "must be a valid app id")
                    : acceptCompute.AllowedApps;
                var allowedCats = acceptObj.ContainsKey("allowedDataCategories")
                    ? ScopeAllowList.FromJson(acceptObj["allowedDataCategories"], "capabilities.acceptCompute.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category")
                    : acceptCompute.AllowedDataCategories;
                acceptCompute = new AcceptComputeCapability(enabled, allowedApps, allowedCats);
            }

            if (capsObj.TryGetPropertyValue("shareApps", out var rawShares))
            {
                if (rawShares is not JsonObject shareObj)
                    throw new ZeroTrustPolicyException("capabilities.shareApps must be an object.", "capabilities.shareApps");
                var nextShares = new Dictionary<string, ShareAppEntry>(current.Capabilities.ShareApps, StringComparer.Ordinal);
                foreach (var (key, value) in shareObj)
                {
                    if (!IsValidShareKey(key))
                        throw new ZeroTrustPolicyException($"Invalid shareApps key '{key}'.", $"capabilities.shareApps.{key}");

                    if (value is null || value.GetValueKind() == JsonValueKind.Null)
                    {
                        nextShares.Remove(key);
                        continue;
                    }

                    if (value is not JsonObject entryObj)
                        throw new ZeroTrustPolicyException($"capabilities.shareApps.{key} must be an object or null.", $"capabilities.shareApps.{key}");

                    RejectUnknownKeys(entryObj, ShareAppEntryKeys, $"capabilities.shareApps.{key}");
                    var enabled = ReadRequiredBool(entryObj, "enabled", $"capabilities.shareApps.{key}");
                    var app = ReadRequiredString(entryObj, "app", $"capabilities.shareApps.{key}");
                    var libraryId = ReadOptionalString(entryObj, "libraryId", $"capabilities.shareApps.{key}");
                    var allowEdits = ReadRequiredBool(entryObj, "allowEdits", $"capabilities.shareApps.{key}");

                    current.Capabilities.ShareApps.TryGetValue(key, out var prevEntry);
                    long shareGen;
                    if (entryObj.TryGetPropertyValue("shareGeneration", out var sgNode) && sgNode is not null && sgNode.GetValueKind() != JsonValueKind.Null)
                    {
                        shareGen = ReadRequiredLong(entryObj, "shareGeneration", $"capabilities.shareApps.{key}");
                        if (shareGen < 1 || shareGen > MaxPolicyGeneration)
                        {
                            throw new ZeroTrustPolicyException(
                                $"shareGeneration must be between 1 and {MaxPolicyGeneration} in shareApps['{key}'].",
                                $"capabilities.shareApps.{key}.shareGeneration");
                        }
                    }
                    else
                    {
                        shareGen = prevEntry?.ShareGeneration ?? 1;
                    }

                    nextShares[key] = new ShareAppEntry(enabled, app, libraryId, allowEdits, shareGen);
                }
                shareApps = nextShares;
            }

            if (capsObj.TryGetPropertyValue("allowRemoteAdmin", out var rawAdmin))
            {
                if (rawAdmin is not JsonObject adminObj)
                    throw new ZeroTrustPolicyException("capabilities.allowRemoteAdmin must be an object.", "capabilities.allowRemoteAdmin");
                RejectUnknownKeys(adminObj, ["enabled"], "capabilities.allowRemoteAdmin");
                allowRemoteAdmin = new AllowRemoteAdminCapability(ReadRequiredBool(adminObj, "enabled", "capabilities.allowRemoteAdmin"));
            }
        }

        var transport = current.Transport;
        if (patchObj.TryGetPropertyValue("transport", out var rawTransport))
        {
            if (rawTransport is not JsonObject transportObj)
                throw new ZeroTrustPolicyException("transport must be an object.", "transport");
            RejectUnknownKeys(transportObj, TransportKeys, "transport");

            var reqHttps = transport.RequireHttps;
            if (transportObj.ContainsKey("requireHttps"))
            {
                reqHttps = ReadRequiredBool(transportObj, "requireHttps", "transport");
                if (!reqHttps)
                    throw new ZeroTrustPolicyException("transport.requireHttps must be true.", "transport.requireHttps", "https_required");
            }

            var tsEnabled = transportObj.ContainsKey("tailscaleEnabled")
                ? ReadRequiredBool(transportObj, "tailscaleEnabled", "transport")
                : transport.TailscaleEnabled;
            var tsOnly = transportObj.ContainsKey("tailscaleOnly")
                ? ReadRequiredBool(transportObj, "tailscaleOnly", "transport")
                : transport.TailscaleOnly;
            var bindAddr = transportObj.ContainsKey("bindAddress")
                ? ReadOptionalString(transportObj, "bindAddress", "transport")
                : transport.BindAddress;
            var port = transportObj.ContainsKey("port")
                ? ReadOptionalInt(transportObj, "port", "transport")
                : transport.Port;
            var certPath = transportObj.ContainsKey("tlsCertPath")
                ? ReadOptionalString(transportObj, "tlsCertPath", "transport")
                : transport.TlsCertPath;
            var keyPath = transportObj.ContainsKey("tlsKeyPath")
                ? ReadOptionalString(transportObj, "tlsKeyPath", "transport")
                : transport.TlsKeyPath;

            transport = new SecurityTransportPolicy(reqHttps, tsEnabled, tsOnly, bindAddr, port, certPath, keyPath);
        }

        IReadOnlyDictionary<string, OutboundPeerPolicy> outboundPeers = current.OutboundPeers;
        if (patchObj.TryGetPropertyValue("outboundPeers", out var rawPeers))
        {
            if (rawPeers is not JsonObject peersObj)
                throw new ZeroTrustPolicyException("outboundPeers must be an object.", "outboundPeers");
            var nextPeers = new Dictionary<string, OutboundPeerPolicy>(current.OutboundPeers, StringComparer.Ordinal);
            foreach (var (peerKey, peerVal) in peersObj)
            {
                if (!IsValidPeerId(peerKey))
                    throw new ZeroTrustPolicyException($"Invalid outboundPeer key '{peerKey}'.", $"outboundPeers.{peerKey}");

                if (peerVal is null || peerVal.GetValueKind() == JsonValueKind.Null)
                {
                    nextPeers.Remove(peerKey);
                    continue;
                }

                if (peerVal is not JsonObject peerObj)
                    throw new ZeroTrustPolicyException($"outboundPeers.{peerKey} must be an object or null.", $"outboundPeers.{peerKey}");

                current.OutboundPeers.TryGetValue(peerKey, out var prevPeer);
                nextPeers[peerKey] = ParseOutboundPeerPolicy(
                    peerObj,
                    $"outboundPeers.{peerKey}",
                    defaultPeerGeneration: prevPeer?.PeerGeneration ?? 1);
            }
            outboundPeers = nextPeers;
        }

        // Check expectedPolicyVersion BEFORE cross-field candidate validation so stale patches against a modified
        // policy snapshot deterministically report 409 policy_version_conflict rather than 400 invalid_policy.
        if (expectedPolicyVersion is { } expected && expected != current.PolicyVersion)
        {
            throw new ZeroTrustPolicyException(
                $"Stale security policy version {expected}; current policyVersion is {current.PolicyVersion}.",
                "expectedPolicyVersion",
                409,
                "policy_version_conflict");
        }

        var rawCandidate = new SecurityPolicy(
            Format: current.Format,
            PolicyVersion: current.PolicyVersion,
            Capabilities: new SecurityCapabilities(
                RunLocal: current.Capabilities.RunLocal,
                SendCompute: sendCompute,
                AcceptCompute: acceptCompute,
                ShareApps: shareApps,
                AllowRemoteAdmin: allowRemoteAdmin),
            Transport: transport,
            OutboundPeers: outboundPeers);

        var normalized = NormalizeGenerations(current, rawCandidate, shareGenerationFloors, peerGenerationFloors);
        normalized.Validate();
        return normalized;
    }

    /// <summary>Returns true iff <paramref name="a"/> and <paramref name="b"/> contain the exact same ordinal string set.</summary>
    public static bool SameStringSet(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        var setA = new HashSet<string>(a!, StringComparer.Ordinal);
        return setA.SetEquals(b!);
    }

    /// <summary>Serializes a <see cref="DeviceGrantsDocument"/> to canonical <c>minnex.device-grants/1</c> JSON.</summary>
    public static JsonObject SerializeDeviceGrants(DeviceGrantsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!string.Equals(document.Format, ZeroTrustFormats.DeviceGrants, StringComparison.Ordinal))
            throw new ZeroTrustPolicyException($"format must be \"{ZeroTrustFormats.DeviceGrants}\".", "format");
        var arr = new JsonArray();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in document.Devices)
        {
            ValidateDeviceRecord(device, requirePersistenceFields: true);
            if (!seenIds.Add(device.Id))
                throw new ZeroTrustPolicyException($"Duplicate device id '{device.Id}' in device-grants.", "devices");
            arr.Add((JsonNode)device.ToJson(includeTokenSha256: true));
        }
        return new JsonObject
        {
            ["format"] = ZeroTrustFormats.DeviceGrants,
            ["devices"] = arr,
        };
    }

    /// <summary>Parses a <c>minnex.device-grants/1</c> JSON object with strict schema checks.</summary>
    public static DeviceGrantsDocument ParseDeviceGrants(JsonObject? obj)
    {
        if (obj is null)
            throw new ZeroTrustPolicyException("device-grants object is required.");
        RejectUnknownKeys(obj, DeviceGrantsRootKeys, "deviceGrants");
        var format = ReadRequiredString(obj, "format", "deviceGrants");
        if (!string.Equals(format, ZeroTrustFormats.DeviceGrants, StringComparison.Ordinal))
            throw new ZeroTrustPolicyException($"format must be \"{ZeroTrustFormats.DeviceGrants}\".", "format");
        if (obj["devices"] is not JsonArray arr)
            throw new ZeroTrustPolicyException("devices must be an array.", "devices");
        var devices = new List<DeviceRecord>(arr.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject devObj)
                throw new ZeroTrustPolicyException($"devices[{i}] must be an object.", $"devices[{i}]");
            var parsed = ParseDeviceRecord(devObj, requirePersistenceFields: true, $"devices[{i}]");
            if (!seenIds.Add(parsed.Id))
                throw new ZeroTrustPolicyException($"Duplicate device id '{parsed.Id}' at devices[{i}].", $"devices[{i}].id");
            devices.Add(parsed);
        }
        return new DeviceGrantsDocument(format, devices);
    }

    /// <summary>Parses a single <see cref="DeviceRecord"/> from JSON.</summary>
    public static DeviceRecord ParseDeviceRecord(JsonObject obj, bool requirePersistenceFields = true, string prefix = "device")
    {
        RejectUnknownKeys(obj, DeviceRecordKeys, prefix);
        var id = ReadRequiredString(obj, "id", prefix);
        var label = ReadRequiredString(obj, "label", prefix);
        var kind = ReadRequiredString(obj, "kind", prefix);
        var tokenSha = requirePersistenceFields
            ? ReadRequiredString(obj, "tokenSha256", prefix)
            : (ReadOptionalString(obj, "tokenSha256", prefix) ?? new string('0', 64));
        var generation = ReadRequiredLong(obj, "generation", prefix);
        var migrationState = ReadRequiredString(obj, "migrationState", prefix);
        var createdAt = requirePersistenceFields
            ? ReadRequiredDateTime(obj, "createdAt", prefix)
            : (ReadOptionalDateTime(obj, "createdAt", prefix) ?? DateTimeOffset.UnixEpoch);
        var lastActiveAt = requirePersistenceFields
            ? ReadRequiredDateTime(obj, "lastActiveAt", prefix)
            : (ReadOptionalDateTime(obj, "lastActiveAt", prefix) ?? createdAt);

        if (obj["grants"] is not JsonArray grantsArr)
            throw new ZeroTrustPolicyException($"{prefix}.grants must be an array.", $"{prefix}.grants");
        var grants = new List<DeviceGrant>(grantsArr.Count);
        for (var i = 0; i < grantsArr.Count; i++)
        {
            if (grantsArr[i] is not JsonObject gObj)
                throw new ZeroTrustPolicyException($"{prefix}.grants[{i}] must be an object.", $"{prefix}.grants[{i}]");
            grants.Add(ParseDeviceGrant(gObj, $"{prefix}.grants[{i}]"));
        }

        var record = new DeviceRecord(id, label, kind, tokenSha, generation, migrationState, createdAt, lastActiveAt, grants);
        ValidateDeviceRecord(record, requirePersistenceFields);
        return record;
    }

    /// <summary>Parses a single concrete <see cref="DeviceGrant"/> from JSON.</summary>
    public static DeviceGrant ParseDeviceGrant(JsonObject obj, string prefix = "grant")
    {
        var type = ReadRequiredString(obj, "type", prefix);
        var grantId = ReadRequiredString(obj, "grantId", prefix);
        var generation = ReadRequiredLong(obj, "generation", prefix);
        var grantedAt = ReadRequiredDateTime(obj, "grantedAt", prefix);
        var grantedByInviteId = ReadOptionalString(obj, "grantedByInviteId", prefix);
        var expiresAt = ReadOptionalDateTime(obj, "expiresAt", prefix);

        switch (type)
        {
            case GrantTypes.AppView:
            case GrantTypes.AppEdit:
            {
                RejectUnknownKeys(obj, AppGrantKeys, prefix);
                var targetObj = obj["target"] as JsonObject
                    ?? throw new ZeroTrustPolicyException($"{prefix}.target must be an object.", $"{prefix}.target");
                var target = ParseAppTarget(targetObj, $"{prefix}.target");
                return new DeviceGrant(grantId, type, generation, grantedAt, Target: target, GrantedByInviteId: grantedByInviteId, ExpiresAt: expiresAt);
            }
            case GrantTypes.ComputeSubmit:
            {
                RejectUnknownKeys(obj, ComputeGrantKeys, prefix);
                var apps = ScopeAllowList.FromJson(obj["allowedApps"], $"{prefix}.allowedApps", IsValidAppId, "must be a valid app id");
                var cats = ScopeAllowList.FromJson(obj["allowedDataCategories"], $"{prefix}.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");
                return new DeviceGrant(grantId, type, generation, grantedAt, AllowedApps: apps, AllowedDataCategories: cats, GrantedByInviteId: grantedByInviteId, ExpiresAt: expiresAt);
            }
            case GrantTypes.AdminUpdate:
            {
                RejectUnknownKeys(obj, AdminGrantKeys, prefix);
                var scope = ReadRequiredString(obj, "scope", prefix);
                if (!string.Equals(scope, "node", StringComparison.Ordinal))
                    throw new ZeroTrustPolicyException($"{prefix}.scope must be \"node\".", $"{prefix}.scope");
                return new DeviceGrant(grantId, type, generation, grantedAt, Scope: scope, GrantedByInviteId: grantedByInviteId, ExpiresAt: expiresAt);
            }
            default:
                throw new ZeroTrustPolicyException($"Unknown grant type '{type}'.", $"{prefix}.type");
        }
    }

    /// <summary>Parses a grant template submitted in <c>POST /v1/network/pair</c> or <c>POST /v1/network/devices/{id}/confirm</c>.</summary>
    public static ApprovedGrantTemplate ParseGrantTemplate(JsonObject obj, string prefix = "approvedGrant")
    {
        var type = ReadRequiredString(obj, "type", prefix);
        var expiresAt = ReadOptionalDateTime(obj, "expiresAt", prefix);
        switch (type)
        {
            case GrantTypes.AppView:
            case GrantTypes.AppEdit:
            {
                var targetObj = obj["target"] as JsonObject
                    ?? throw new ZeroTrustPolicyException($"{prefix}.target must be an object.", $"{prefix}.target");
                var target = ParseAppTarget(targetObj, $"{prefix}.target");
                return new ApprovedGrantTemplate(type, Target: target, ExpiresAt: expiresAt);
            }
            case GrantTypes.ComputeSubmit:
            {
                var apps = ScopeAllowList.FromJson(obj["allowedApps"], $"{prefix}.allowedApps", IsValidAppId, "must be a valid app id");
                var cats = ScopeAllowList.FromJson(obj["allowedDataCategories"], $"{prefix}.allowedDataCategories", DataCategories.IsValid, "must be a canonical data category");
                return new ApprovedGrantTemplate(type, AllowedApps: apps, AllowedDataCategories: cats, ExpiresAt: expiresAt);
            }
            case GrantTypes.AdminUpdate:
            {
                var scope = ReadOptionalString(obj, "scope", prefix) ?? "node";
                if (!string.Equals(scope, "node", StringComparison.Ordinal))
                    throw new ZeroTrustPolicyException($"{prefix}.scope must be \"node\".", $"{prefix}.scope");
                return new ApprovedGrantTemplate(type, Scope: scope, ExpiresAt: expiresAt);
            }
            default:
                throw new ZeroTrustPolicyException($"Unknown grant type '{type}'.", $"{prefix}.type");
        }
    }

    /// <summary>Validates a <see cref="DeviceRecord"/>.</summary>
    public static void ValidateDeviceRecord(DeviceRecord record, bool requirePersistenceFields = true)
    {
        if (!IsValidDeviceId(record.Id))
            throw new ZeroTrustPolicyException($"Invalid device id '{record.Id}'.", "id");
        if (string.IsNullOrWhiteSpace(record.Label) || record.Label.Length > 64)
            throw new ZeroTrustPolicyException("Device label must be 1..64 characters.", "label");
        if (!DeviceKinds.IsValid(record.Kind))
            throw new ZeroTrustPolicyException($"Invalid device kind '{record.Kind}'.", "kind");
        if (requirePersistenceFields && !IsSha256Hex(record.TokenSha256))
            throw new ZeroTrustPolicyException("tokenSha256 must be a 64-character lowercase hex SHA-256.", "tokenSha256");
        if (record.Generation < 1)
            throw new ZeroTrustPolicyException("Device generation must be >= 1.", "generation");
        if (!MigrationStates.IsValid(record.MigrationState))
            throw new ZeroTrustPolicyException($"Invalid migrationState '{record.MigrationState}'.", "migrationState");

        foreach (var grant in record.Grants)
        {
            if (!IsValidGrantId(grant.GrantId))
                throw new ZeroTrustPolicyException($"Invalid grantId '{grant.GrantId}'.", "grants.grantId");
            if (grant.Generation < 1)
                throw new ZeroTrustPolicyException("Grant generation must be >= 1.", "grants.generation");
        }
    }

    static AppGrantTarget ParseAppTarget(JsonObject obj, string prefix)
    {
        var kind = ReadRequiredString(obj, "kind", prefix);
        if (string.Equals(kind, "app", StringComparison.Ordinal))
        {
            RejectUnknownKeys(obj, AppTargetKeys, prefix);
            var app = ReadRequiredString(obj, "app", prefix);
            if (!IsValidAppId(app))
                throw new ZeroTrustPolicyException($"{prefix}.app must be a valid app id.", $"{prefix}.app");
            var libraryId = ReadOptionalString(obj, "libraryId", prefix);
            if (libraryId is not null && (libraryId.Length < 1 || libraryId.Length > 120))
                throw new ZeroTrustPolicyException($"{prefix}.libraryId must be 1..120 characters.", $"{prefix}.libraryId");
            return AppGrantTarget.ForApp(app, libraryId);
        }

        if (string.Equals(kind, "suite", StringComparison.Ordinal))
        {
            RejectUnknownKeys(obj, SuiteTargetKeys, prefix);
            var includeFuture = ReadRequiredBool(obj, "includeFutureApps", prefix);
            IReadOnlyList<string>? snapshot = null;
            if (obj["grantedAppsSnapshot"] is not null && obj["grantedAppsSnapshot"]!.GetValueKind() != JsonValueKind.Null)
            {
                snapshot = ReadUniqueStringArray(obj, "grantedAppsSnapshot", prefix, IsValidAppId, "must be a valid app id");
            }
            if (!includeFuture && snapshot is null)
                throw new ZeroTrustPolicyException($"{prefix}.grantedAppsSnapshot is required when includeFutureApps is false.", $"{prefix}.grantedAppsSnapshot");
            return AppGrantTarget.ForSuite(includeFuture, snapshot);
        }

        throw new ZeroTrustPolicyException($"{prefix}.kind must be \"app\" or \"suite\".", $"{prefix}.kind");
    }

    static bool GrantMatchesAppTarget(AppGrantTarget? target, string app, string? libraryId)
    {
        if (target is null) return false;
        if (string.Equals(target.Kind, "app", StringComparison.Ordinal))
        {
            if (!string.Equals(target.App, app, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(libraryId))
                return string.Equals(target.LibraryId, libraryId, StringComparison.Ordinal);
            return string.IsNullOrEmpty(target.LibraryId);
        }

        if (string.Equals(target.Kind, "suite", StringComparison.Ordinal))
        {
            if (target.IncludeFutureApps) return true;
            return target.GrantedAppsSnapshot is not null
                && target.GrantedAppsSnapshot.Contains(app, StringComparer.Ordinal);
        }

        return false;
    }

    static DeviceGrant? FindActiveGrant(DeviceRecord device, DateTimeOffset now, Func<DeviceGrant, bool> predicate)
    {
        for (var i = 0; i < device.Grants.Count; i++)
        {
            var g = device.Grants[i];
            if (g.IsActiveAt(now) && predicate(g)) return g;
        }
        return null;
    }

    static List<DeviceGrant> GetActiveGrants(DeviceRecord device, DateTimeOffset now, Func<DeviceGrant, bool> predicate)
    {
        var matches = new List<DeviceGrant>();
        for (var i = 0; i < device.Grants.Count; i++)
        {
            var g = device.Grants[i];
            if (g.IsActiveAt(now) && predicate(g)) matches.Add(g);
        }
        return matches;
    }

    static bool IsSafeHttpMethod(string method) =>
        string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase);

    static bool IsWildcardBind(string? bindAddress) =>
        string.IsNullOrWhiteSpace(bindAddress)
        || string.Equals(bindAddress.Trim(), "0.0.0.0", StringComparison.Ordinal)
        || string.Equals(bindAddress.Trim(), "::", StringComparison.Ordinal);

    static bool ContainsKeyInFormString(string form, string key)
    {
        if (string.IsNullOrEmpty(form)) return false;
        foreach (var part in form.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var name = eq >= 0 ? part[..eq] : part;
            if (string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static string DeterministicLegacyGrantId(string deviceId, string grantType = GrantTypes.ComputeSubmit)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"minnex-legacy-migrate:{deviceId}:{grantType}"));
        return "grt_" + Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }

    [GeneratedRegex("^/api/apps/[^/]+/open$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StudyAppOpenRegex();

    static void ValidateAllowList(ScopeAllowList list, string field, Func<string, bool> validator, string message)
    {
        if (list.IsWildcard) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var val in list.Values)
        {
            if (!validator(val))
                throw new ZeroTrustPolicyException($"{field}: {message} (got '{val}').", field);
            if (!seen.Add(val))
                throw new ZeroTrustPolicyException($"{field} must not contain duplicate item '{val}'.", field);
        }
    }

    static void RejectUnknownKeys(JsonObject obj, IReadOnlySet<string> allowed, string prefix)
    {
        foreach (var (key, _) in obj)
        {
            if (!allowed.Contains(key))
                throw new ZeroTrustPolicyException($"Unexpected property '{key}' in {prefix}.", $"{prefix}.{key}");
        }
    }

    static void RejectUnknownKeys(JsonObject obj, string[] allowed, string prefix)
    {
        foreach (var (key, _) in obj)
        {
            if (!allowed.Contains(key, StringComparer.Ordinal))
                throw new ZeroTrustPolicyException($"Unexpected property '{key}' in {prefix}.", $"{prefix}.{key}");
        }
    }

    static string ReadRequiredString(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be a string.", $"{prefix}.{key}");
        return v.GetValue<string>();
    }

    static string? ReadOptionalString(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not { } node || node.GetValueKind() == JsonValueKind.Null) return null;
        if (node.GetValueKind() != JsonValueKind.String)
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be a string or null.", $"{prefix}.{key}");
        return node.GetValue<string>();
    }

    static bool ReadRequiredBool(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not JsonValue v || v.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be a boolean.", $"{prefix}.{key}");
        return v.GetValue<bool>();
    }

    static int ReadRequiredInt(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !v.TryGetValue<int>(out var result))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an integer.", $"{prefix}.{key}");
        return result;
    }

    static int? ReadOptionalInt(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not { } node || node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !v.TryGetValue<int>(out var result))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an integer or null.", $"{prefix}.{key}");
        return result;
    }

    static long ReadRequiredLong(JsonObject obj, string key, string prefix)
    {
        if (obj[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !v.TryGetValue<long>(out var result))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an integer.", $"{prefix}.{key}");
        return result;
    }

    static DateTimeOffset ReadRequiredDateTime(JsonObject obj, string key, string prefix)
    {
        var raw = ReadRequiredString(obj, key, prefix);
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an ISO-8601 date-time.", $"{prefix}.{key}");
        return dto;
    }

    static DateTimeOffset? ReadOptionalDateTime(JsonObject obj, string key, string prefix)
    {
        var raw = ReadOptionalString(obj, key, prefix);
        if (raw is null) return null;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an ISO-8601 date-time.", $"{prefix}.{key}");
        return dto;
    }

    static IReadOnlyList<string> ReadUniqueStringArray(
        JsonObject obj,
        string key,
        string prefix,
        Func<string, bool> validator,
        string invalidItemMessage)
    {
        if (obj[key] is not JsonArray arr)
            throw new ZeroTrustPolicyException($"{prefix}.{key} must be an array.", $"{prefix}.{key}");
        var list = new List<string>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < arr.Count; i++)
        {
            var elem = arr[i];
            if (elem?.GetValueKind() != JsonValueKind.String)
                throw new ZeroTrustPolicyException($"{prefix}.{key}[{i}] must be a string.", $"{prefix}.{key}[{i}]");
            var val = elem.GetValue<string>();
            if (!validator(val))
                throw new ZeroTrustPolicyException($"{prefix}.{key}[{i}]: {invalidItemMessage} (got '{val}').", $"{prefix}.{key}[{i}]");
            if (!seen.Add(val))
                throw new ZeroTrustPolicyException($"{prefix}.{key} must not contain duplicate item '{val}'.", $"{prefix}.{key}");
            list.Add(val);
        }
        return list;
    }
}
