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
    public const string DefaultNodeTimestampUrl = $"{DefaultUpdatesBaseUrl}/node/timestamp.json";

    /// <summary>
    /// Compiled Tier-1 Cold Root trust anchors.
    /// <c>root-2027-v1</c> carries the provisioned Phase 0 hybrid Ed25519 + ML-DSA-65 public keys;
    /// verification fails closed against unknown or unprovisioned slots.
    /// </summary>
    public static readonly IReadOnlyList<ColdRootTrustAnchor> CompiledColdRootKeys =
    [
        new ColdRootTrustAnchor(
            KeyId: "root-2027-v1",
            Ed25519SpkiBase64: "MCowBQYDK2VwAyEA2Gj4zHt/QxVDdQ2gmNComAn6ftJrlRJF8G/XsRIJrok=",
            MlDsa65SpkiBase64: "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",
            NotBefore: DateTimeOffset.Parse("2027-01-01T00:00:00.000Z"),
            NotAfter: DateTimeOffset.Parse("2036-12-29T00:00:00.000Z"),
            Provisioned: true),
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
                        $"Cold Root trust anchor \"{keyId}\" is not provisioned yet.");
                }
                return (true, entry, null, null);
            }
        }
        return (false, null, "unknown_root_key", $"Unknown Cold Root trust anchor \"{keyId}\".");
    }
}
