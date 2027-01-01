namespace Minnex.Node.Host.Updates;

/// <summary>
/// Compiled Tier-1 Cold Root trust anchors and canonical update feed URLs for Minnex.Node,
/// matching <c>@tjalve/minnex-desktop</c> (<c>update-keys.ts</c>).
/// Private signing keys NEVER exist in source code or CI; only Cold Root public keys are compiled in.
/// </summary>
public sealed record ColdRootTrustAnchor(
    string KeyId,
    string Ed25519SpkiBase64,
    string MlDsa65SpkiBase64,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    bool Provisioned);

public static class UpdateTrustAnchors
{
    public const string DefaultUpdatesBaseUrl = "https://minnex.app/updates";
    public const string DefaultNodeFeedUrl = $"{DefaultUpdatesBaseUrl}/node/minnex-update.json";
    public const string DefaultRevocationsUrl = $"{DefaultUpdatesBaseUrl}/revocations.json";

    /// <summary>
    /// Compiled Tier-1 Cold Root trust anchors.
    /// <c>root-2027-v1</c> is reserved as an unprovisioned slot until the Phase 0 owner key ceremony
    /// populates its Cold Root public keys; verification fails closed against unprovisioned slots.
    /// </summary>
    public static readonly IReadOnlyList<ColdRootTrustAnchor> CompiledColdRootKeys =
    [
        new ColdRootTrustAnchor(
            KeyId: "root-2027-v1",
            Ed25519SpkiBase64: "",
            MlDsa65SpkiBase64: "",
            NotBefore: DateTimeOffset.Parse("2027-01-01T00:00:00Z"),
            NotAfter: DateTimeOffset.Parse("2037-01-01T00:00:00Z"),
            Provisioned: false),
    ];

    public static (bool Ok, ColdRootTrustAnchor? Anchor, string? ErrorCode, string? ErrorReason) FindColdRootAnchor(
        string keyId,
        IReadOnlyList<ColdRootTrustAnchor>? trustAnchors = null)
    {
        var anchors = trustAnchors ?? CompiledColdRootKeys;
        foreach (var entry in anchors)
        {
            if (string.Equals(entry.KeyId, keyId, StringComparison.Ordinal))
            {
                if (!entry.Provisioned
                    || string.IsNullOrEmpty(entry.Ed25519SpkiBase64)
                    || string.IsNullOrEmpty(entry.MlDsa65SpkiBase64))
                {
                    return (false, null, "unprovisioned_root_key",
                        $"Cold Root trust anchor \"{keyId}\" is not provisioned yet (Phase 0 key ceremony required).");
                }
                return (true, entry, null, null);
            }
        }
        return (false, null, "unknown_root_key", $"Unknown Cold Root trust anchor \"{keyId}\".");
    }
}
