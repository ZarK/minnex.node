using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Node.Host.Crypto;

namespace Minnex.Node.Host.Updates;

// ---- Wire Schema Models (strictly matching update-schemas.ts) ------------------------------------------

public sealed record HybridPublicKeys(string Ed25519SpkiBase64, string MlDsa65SpkiBase64);

public sealed record HybridSignatures(string Ed25519, string MlDsa65);

public sealed record ReleaseSigningCert(
    string Format,
    string KeyId,
    string IssuerRootKeyId,
    string Purpose,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    HybridPublicKeys PublicKeys,
    HybridSignatures Signatures);

public sealed record RevokedKeyEntry(string KeyId, DateTimeOffset RevokedAt, string Reason);

public sealed record KeyRevocationList(
    string Format,
    string IssuerRootKeyId,
    int Sequence,
    DateTimeOffset PublishedAt,
    IReadOnlyList<RevokedKeyEntry> RevokedKeys,
    HybridSignatures Signatures);

public sealed record ReleaseSecurityMeta(
    string Scope,
    string? AdvisoryId,
    bool PauseSurfaceUntilUpdated);

public sealed record ReleaseMigrationMeta(
    IReadOnlyDictionary<string, int> FromSchemaVersions,
    IReadOnlyDictionary<string, int> ToSchemaVersions,
    int EstimatedDurationSeconds,
    string Description,
    bool DowngradeSupported);

public sealed record ReleaseManifest(
    string Format,
    string App,
    string Version,
    string Channel,
    DateTimeOffset ReleasedAt,
    string Category,
    IReadOnlyList<string> Platforms,
    string Summary,
    ReleaseSecurityMeta? Security,
    ReleaseMigrationMeta? Migration,
    string? ManualInstallBelowVersion,
    string? ManualReason,
    int WireProtocolVersion,
    string? MinCompatibleHostVersion,
    string? MaxCompatibleHostVersion);

public sealed record FeedArtifactEntry(
    string Filename,
    string Url,
    long SizeBytes,
    string Sha256,
    string? Sha512,
    string? BlockmapUrl,
    string? BlockmapSha256,
    string? UpdaterManifestUrl);

public sealed record FeedChannelHead(
    string Version,
    IReadOnlyDictionary<string, FeedArtifactEntry> Artifacts);

public sealed record UpdateFeedDocument(
    string Format,
    string App,
    int FeedSequence,
    DateTimeOffset PublishedAt,
    string RevocationsUrl,
    FeedChannelHead Latest,
    FeedChannelHead? Beta,
    IReadOnlyList<ReleaseManifest> Releases,
    ReleaseSigningCert SigningCert,
    HybridSignatures Signatures);

public sealed record VerifyResult<T>(bool Ok, T? Value, string? Code, string? Reason)
{
    public static VerifyResult<T> Success(T value) => new(true, value, null, null);
    public static VerifyResult<T> Fail(string code, string reason) => new(false, default, code, reason);
}

public sealed record VerifiedFeedBundle(UpdateFeedDocument Feed, KeyRevocationList? Revocations);

public sealed record VerifyFeedOptions(
    string? ExpectedApp = null,
    IReadOnlyList<ColdRootTrustAnchor>? TrustAnchors = null,
    string? RevocationsJson = null,
    IReadOnlySet<string>? CachedRevokedKeyIds = null,
    int? MinFeedSequence = null,
    int? MinRevocationSequence = null,
    PqcBackend PqcBackend = PqcBackend.Auto);

/// <summary>
/// Strict SemVer 2.0.0 parser &amp; comparator matching <c>@tjalve/minnex-desktop</c> (<c>update-schemas.ts</c>).
/// </summary>
public static partial class SemVer
{
    public readonly record struct Parsed(int Major, int Minor, int Patch, string[] Prerelease);

    public static bool TryParse(string? version, out Parsed parsed)
    {
        parsed = default;
        if (string.IsNullOrEmpty(version)) return false;
        var m = SemVerPattern().Match(version);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;

        string[] pre = [];
        if (m.Groups[4].Success)
        {
            pre = m.Groups[4].Value.Split('.');
            foreach (var ident in pre)
            {
                if (ident.Length == 0 || !PrereleaseIdentPattern().IsMatch(ident))
                    return false;
            }
        }
        parsed = new Parsed(major, minor, patch, pre);
        return true;
    }

    public static Parsed Parse(string version) =>
        TryParse(version, out var parsed)
            ? parsed
            : throw new FormatException($"Invalid semantic version \"{version}\".");

    public static int Compare(string a, string b)
    {
        var pa = Parse(a);
        var pb = Parse(b);
        if (pa.Major != pb.Major) return pa.Major.CompareTo(pb.Major);
        if (pa.Minor != pb.Minor) return pa.Minor.CompareTo(pb.Minor);
        if (pa.Patch != pb.Patch) return pa.Patch.CompareTo(pb.Patch);
        if (pa.Prerelease.Length == 0 && pb.Prerelease.Length == 0) return 0;
        if (pa.Prerelease.Length == 0) return 1;
        if (pb.Prerelease.Length == 0) return -1;
        var len = Math.Max(pa.Prerelease.Length, pb.Prerelease.Length);
        for (var i = 0; i < len; i++)
        {
            if (i >= pa.Prerelease.Length) return -1;
            if (i >= pb.Prerelease.Length) return 1;
            var ia = pa.Prerelease[i];
            var ib = pb.Prerelease[i];
            var aNum = DigitsOnlyPattern().IsMatch(ia);
            var bNum = DigitsOnlyPattern().IsMatch(ib);
            if (aNum && bNum)
            {
                var diff = long.Parse(ia, CultureInfo.InvariantCulture).CompareTo(long.Parse(ib, CultureInfo.InvariantCulture));
                if (diff != 0) return diff;
            }
            else if (aNum != bNum)
            {
                return aNum ? -1 : 1;
            }
            else
            {
                var diff = string.CompareOrdinal(ia, ib);
                if (diff != 0) return diff;
            }
        }
        return 0;
    }

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$")]
    private static partial Regex SemVerPattern();

    [GeneratedRegex(@"^[0-9A-Za-z-]+$")]
    private static partial Regex PrereleaseIdentPattern();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyPattern();
}

/// <summary>
/// Dual-signature (<c>Ed25519 AND ML-DSA-65</c>) verifier for <c>minnex.signing-cert/1</c>,
/// <c>minnex.key-revocation/1</c>, and <c>minnex.update-feed/1</c>, matching
/// <c>@tjalve/minnex-desktop</c> (<c>update-crypto.ts</c>) bit-for-bit.
/// </summary>
public static partial class UpdateFeedVerifier
{
    public const string SigningCertFormat = "minnex.signing-cert/1";
    public const string KeyRevocationFormat = "minnex.key-revocation/1";
    public const string ReleaseManifestFormat = "minnex.release-manifest/1";
    public const string UpdateFeedFormat = "minnex.update-feed/1";

    static readonly TimeSpan MaxCertValiditySpan = TimeSpan.FromDays(370);
    static readonly HashSet<string> ValidCategories = ["silent", "recommended", "security", "migration", "manual"];
    static readonly HashSet<string> ValidPlatforms = ["all", "win-x64", "win-arm64", "osx-arm64", "osx-x64", "linux-x64", "linux-arm64"];
    static readonly HashSet<string> ValidSecurityScopes = ["always", "network", "node"];
    static readonly HashSet<string> ValidRevocationReasons = ["scheduled_rotation", "key_compromise", "superseded"];

    public static VerifyResult<bool> VerifyHybridDocument(
        string domainTag,
        JsonElement document,
        HybridPublicKeys publicKeys,
        PqcBackend pqcBackend = PqcBackend.Auto)
    {
        if (document.ValueKind != JsonValueKind.Object)
            return VerifyResult<bool>.Fail("invalid_document", "Signed document must be a JSON object.");
        if (!document.TryGetProperty("signatures", out var sigsEl) || sigsEl.ValueKind != JsonValueKind.Object)
            return VerifyResult<bool>.Fail("missing_signatures", "Document is missing signatures.");
        if (!sigsEl.TryGetProperty("ed25519", out var edSigEl) || edSigEl.ValueKind != JsonValueKind.String
            || !sigsEl.TryGetProperty("mldsa65", out var dsaSigEl) || dsaSigEl.ValueKind != JsonValueKind.String)
            return VerifyResult<bool>.Fail("missing_signature_algorithm", "Both ed25519 and mldsa65 signatures are required.");

        if (!TryDecodeStrictBase64(edSigEl.GetString()!, PqcProvider.Ed25519SignatureBytes, out var edSig))
            return VerifyResult<bool>.Fail("invalid_ed25519_signature", "Ed25519 signature is malformed or has an invalid length.");
        if (!TryDecodeStrictBase64(dsaSigEl.GetString()!, PqcProvider.MlDsa65SignatureBytes, out var dsaSig))
            return VerifyResult<bool>.Fail("invalid_mldsa65_signature", "ML-DSA-65 signature is malformed or has an invalid length.");

        if (!TryDecodeStrictBase64(publicKeys.Ed25519SpkiBase64, PqcProvider.Ed25519SpkiDerBytes, out var edSpki)
            || !PqcProvider.TryExtractEd25519RawPublicKey(edSpki, out _))
            return VerifyResult<bool>.Fail("invalid_ed25519_public_key", "Ed25519 SPKI public key is invalid.");
        if (!TryDecodeStrictBase64(publicKeys.MlDsa65SpkiBase64, PqcProvider.MlDsa65SpkiDerBytes, out var dsaSpki)
            || !PqcProvider.TryExtractMlDsa65RawPublicKey(dsaSpki, out _))
            return VerifyResult<bool>.Fail("invalid_mldsa65_public_key", "ML-DSA-65 SPKI public key is invalid.");

        byte[] signingInput;
        try { signingInput = JcsCanonicalizer.BuildSigningInput(domainTag, document); }
        catch (Exception ex) { return VerifyResult<bool>.Fail("canonicalization_failed", ex.Message); }

        var edValid = PqcProvider.VerifyEd25519(edSpki, signingInput, edSig);
        var dsaValid = PqcProvider.VerifyMlDsa65(dsaSpki, signingInput, dsaSig, pqcBackend);

        if (!edValid)
            return VerifyResult<bool>.Fail("ed25519_verification_failed", "Ed25519 signature verification failed.");
        if (!dsaValid)
            return VerifyResult<bool>.Fail("mldsa65_verification_failed", "ML-DSA-65 signature verification failed.");
        return VerifyResult<bool>.Success(true);
    }

    public static VerifyResult<ReleaseSigningCert> VerifyReleaseCertificate(
        JsonElement certElement,
        IReadOnlyList<ColdRootTrustAnchor>? trustAnchors = null,
        DateTimeOffset? referenceTime = null,
        IReadOnlySet<string>? revokedKeyIds = null,
        PqcBackend pqcBackend = PqcBackend.Auto)
    {
        ReleaseSigningCert cert;
        try { cert = ParseSigningCert(certElement); }
        catch (Exception ex) { return VerifyResult<ReleaseSigningCert>.Fail("invalid_cert_schema", ex.Message); }

        if (revokedKeyIds is not null && revokedKeyIds.Contains(cert.IssuerRootKeyId))
            return VerifyResult<ReleaseSigningCert>.Fail("root_key_revoked", $"Issuer root key \"{cert.IssuerRootKeyId}\" is revoked.");
        if (revokedKeyIds is not null && revokedKeyIds.Contains(cert.KeyId))
            return VerifyResult<ReleaseSigningCert>.Fail("release_key_revoked", $"Release signing key \"{cert.KeyId}\" is revoked.");

        var rootLookup = UpdateTrustAnchors.FindColdRootAnchor(cert.IssuerRootKeyId, trustAnchors);
        if (!rootLookup.Ok || rootLookup.Anchor is null)
            return VerifyResult<ReleaseSigningCert>.Fail(rootLookup.ErrorCode!, rootLookup.ErrorReason!);

        var root = rootLookup.Anchor;
        if (referenceTime is { } refTime)
        {
            if (refTime < root.NotBefore || refTime > root.NotAfter)
                return VerifyResult<ReleaseSigningCert>.Fail("root_key_expired", $"Root key \"{root.KeyId}\" is outside its validity window.");
            if (refTime < cert.NotBefore || refTime > cert.NotAfter)
                return VerifyResult<ReleaseSigningCert>.Fail("cert_outside_validity_window",
                    $"Signing certificate \"{cert.KeyId}\" is outside its validity window.");
        }

        var sigCheck = VerifyHybridDocument(
            SigningCertFormat,
            certElement,
            new HybridPublicKeys(root.Ed25519SpkiBase64, root.MlDsa65SpkiBase64),
            pqcBackend);
        if (!sigCheck.Ok)
            return VerifyResult<ReleaseSigningCert>.Fail($"cert_{sigCheck.Code}", $"Certificate verification failed: {sigCheck.Reason}");

        return VerifyResult<ReleaseSigningCert>.Success(cert);
    }

    public static VerifyResult<KeyRevocationList> VerifyRevocationList(
        string revocationsJson,
        IReadOnlyList<ColdRootTrustAnchor>? trustAnchors = null,
        int? minSequence = null,
        PqcBackend pqcBackend = PqcBackend.Auto)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(revocationsJson); }
        catch (JsonException ex) { return VerifyResult<KeyRevocationList>.Fail("invalid_revocation_schema", ex.Message); }

        using (doc)
        {
            return VerifyRevocationList(doc.RootElement, trustAnchors, minSequence, pqcBackend);
        }
    }

    public static VerifyResult<KeyRevocationList> VerifyRevocationList(
        JsonElement element,
        IReadOnlyList<ColdRootTrustAnchor>? trustAnchors = null,
        int? minSequence = null,
        PqcBackend pqcBackend = PqcBackend.Auto)
    {
        KeyRevocationList parsed;
        try { parsed = ParseKeyRevocationList(element); }
        catch (Exception ex) { return VerifyResult<KeyRevocationList>.Fail("invalid_revocation_schema", ex.Message); }

        if (minSequence is { } floor && parsed.Sequence < floor)
            return VerifyResult<KeyRevocationList>.Fail("revocation_sequence_rollback",
                $"Revocation sequence {parsed.Sequence} is lower than minimum monotonic sequence {floor}.");

        var rootLookup = UpdateTrustAnchors.FindColdRootAnchor(parsed.IssuerRootKeyId, trustAnchors);
        if (!rootLookup.Ok || rootLookup.Anchor is null)
            return VerifyResult<KeyRevocationList>.Fail(rootLookup.ErrorCode!, rootLookup.ErrorReason!);

        var root = rootLookup.Anchor;
        var sigCheck = VerifyHybridDocument(
            KeyRevocationFormat,
            element,
            new HybridPublicKeys(root.Ed25519SpkiBase64, root.MlDsa65SpkiBase64),
            pqcBackend);
        if (!sigCheck.Ok)
            return VerifyResult<KeyRevocationList>.Fail($"revocation_{sigCheck.Code}", $"Revocation list verification failed: {sigCheck.Reason}");

        return VerifyResult<KeyRevocationList>.Success(parsed);
    }

    public static VerifyResult<VerifiedFeedBundle> VerifyFeed(string feedJson, VerifyFeedOptions? options = null)
    {
        options ??= new VerifyFeedOptions();
        JsonDocument feedDoc;
        try { feedDoc = JsonDocument.Parse(feedJson); }
        catch (JsonException ex) { return VerifyResult<VerifiedFeedBundle>.Fail("invalid_feed_schema", ex.Message); }

        using (feedDoc)
        {
            UpdateFeedDocument feed;
            try { feed = ParseUpdateFeedDocument(feedDoc.RootElement); }
            catch (Exception ex) { return VerifyResult<VerifiedFeedBundle>.Fail("invalid_feed_schema", ex.Message); }

            if (options.ExpectedApp is not null && !string.Equals(feed.App, options.ExpectedApp, StringComparison.Ordinal))
                return VerifyResult<VerifiedFeedBundle>.Fail("feed_app_mismatch",
                    $"Feed app \"{feed.App}\" does not match expected app \"{options.ExpectedApp}\".");

            if (options.MinFeedSequence is { } minSeq && feed.FeedSequence < minSeq)
                return VerifyResult<VerifiedFeedBundle>.Fail("feed_sequence_rollback",
                    $"Feed sequence {feed.FeedSequence} is lower than minimum monotonic sequence {minSeq}.");

            var revokedIds = new HashSet<string>(options.CachedRevokedKeyIds ?? (IEnumerable<string>)[], StringComparer.Ordinal);
            KeyRevocationList? verifiedRevocations = null;
            if (!string.IsNullOrEmpty(options.RevocationsJson))
            {
                var revRes = VerifyRevocationList(options.RevocationsJson, options.TrustAnchors, options.MinRevocationSequence, options.PqcBackend);
                if (!revRes.Ok)
                    return VerifyResult<VerifiedFeedBundle>.Fail(revRes.Code!, revRes.Reason!);
                verifiedRevocations = revRes.Value!;
                foreach (var entry in verifiedRevocations.RevokedKeys)
                    revokedIds.Add(entry.KeyId);
            }

            var certElement = feedDoc.RootElement.GetProperty("signingCert");
            var certRes = VerifyReleaseCertificate(
                certElement,
                options.TrustAnchors,
                referenceTime: feed.PublishedAt,
                revokedKeyIds: revokedIds,
                pqcBackend: options.PqcBackend);
            if (!certRes.Ok)
                return VerifyResult<VerifiedFeedBundle>.Fail(certRes.Code!, certRes.Reason!);

            var feedSigRes = VerifyHybridDocument(UpdateFeedFormat, feedDoc.RootElement, certRes.Value!.PublicKeys, options.PqcBackend);
            if (!feedSigRes.Ok)
                return VerifyResult<VerifiedFeedBundle>.Fail($"feed_{feedSigRes.Code}", $"Update feed verification failed: {feedSigRes.Reason}");

            return VerifyResult<VerifiedFeedBundle>.Success(new VerifiedFeedBundle(feed, verifiedRevocations));
        }
    }

    // ---- Strict Parsers (additionalProperties: false) --------------------------------------------------

    static ReleaseSigningCert ParseSigningCert(JsonElement obj, string label = "signingCert")
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["format", "keyId", "issuerRootKeyId", "purpose", "notBefore", "notAfter", "publicKeys", "signatures"], label);

        var format = RequireString(obj, "format", label);
        if (format != SigningCertFormat) throw new FormatException($"{label}.format must be \"{SigningCertFormat}\".");
        var keyId = RequireString(obj, "keyId", label);
        if (!ReleaseKeyIdPattern().IsMatch(keyId)) throw new FormatException($"{label}.keyId must match release-YYYY-vN.");
        var issuer = RequireString(obj, "issuerRootKeyId", label);
        if (!RootKeyIdPattern().IsMatch(issuer)) throw new FormatException($"{label}.issuerRootKeyId must match root-YYYY-vN.");
        var purpose = RequireString(obj, "purpose", label);
        if (purpose != "update-feed-signing") throw new FormatException($"{label}.purpose must be \"update-feed-signing\".");
        var notBefore = RequireIsoDateTime(obj, "notBefore", label);
        var notAfter = RequireIsoDateTime(obj, "notAfter", label);
        var span = notAfter - notBefore;
        if (span <= TimeSpan.Zero) throw new FormatException($"{label}.notAfter must be later than notBefore.");
        if (span > MaxCertValiditySpan) throw new FormatException($"{label} validity window exceeds 370 days.");

        var pubKeys = ParseHybridPublicKeys(RequireProp(obj, "publicKeys", label), $"{label}.publicKeys");
        var sigs = ParseHybridSignatures(RequireProp(obj, "signatures", label), $"{label}.signatures");
        return new ReleaseSigningCert(format, keyId, issuer, purpose, notBefore, notAfter, pubKeys, sigs);
    }

    static KeyRevocationList ParseKeyRevocationList(JsonElement obj, string label = "revocations")
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["format", "issuerRootKeyId", "sequence", "publishedAt", "revokedKeys", "signatures"], label);

        var format = RequireString(obj, "format", label);
        if (format != KeyRevocationFormat) throw new FormatException($"{label}.format must be \"{KeyRevocationFormat}\".");
        var issuer = RequireString(obj, "issuerRootKeyId", label);
        if (!RootKeyIdPattern().IsMatch(issuer)) throw new FormatException($"{label}.issuerRootKeyId must match root-YYYY-vN.");
        var seq = RequireInt(obj, "sequence", label, min: 1);
        var publishedAt = RequireIsoDateTime(obj, "publishedAt", label);

        var arrEl = RequireProp(obj, "revokedKeys", label);
        if (arrEl.ValueKind != JsonValueKind.Array) throw new FormatException($"{label}.revokedKeys must be an array.");
        var revoked = new List<RevokedKeyEntry>();
        var idx = 0;
        foreach (var item in arrEl.EnumerateArray())
        {
            var itemLabel = $"{label}.revokedKeys[{idx++}]";
            EnsureObject(item, itemLabel);
            EnsureAllowedKeys(item, ["keyId", "revokedAt", "reason"], itemLabel);
            var kid = RequireString(item, "keyId", itemLabel);
            if (string.IsNullOrWhiteSpace(kid)) throw new FormatException($"{itemLabel}.keyId must not be empty.");
            var revokedAt = RequireIsoDateTime(item, "revokedAt", itemLabel);
            var reason = RequireString(item, "reason", itemLabel);
            if (!ValidRevocationReasons.Contains(reason)) throw new FormatException($"{itemLabel}.reason is invalid.");
            revoked.Add(new RevokedKeyEntry(kid, revokedAt, reason));
        }

        var sigs = ParseHybridSignatures(RequireProp(obj, "signatures", label), $"{label}.signatures");
        return new KeyRevocationList(format, issuer, seq, publishedAt, revoked, sigs);
    }

    static UpdateFeedDocument ParseUpdateFeedDocument(JsonElement obj, string label = "updateFeed")
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["format", "app", "feedSequence", "publishedAt", "revocationsUrl", "channels", "releases", "signingCert", "signatures"], label);

        var format = RequireString(obj, "format", label);
        if (format != UpdateFeedFormat) throw new FormatException($"{label}.format must be \"{UpdateFeedFormat}\".");
        var app = RequireString(obj, "app", label);
        if (!AppIdPattern().IsMatch(app)) throw new FormatException($"{label}.app must be lowercase letters and digits.");
        var feedSequence = RequireInt(obj, "feedSequence", label, min: 1);
        var publishedAt = RequireIsoDateTime(obj, "publishedAt", label);
        var revocationsUrl = RequireHttpUri(obj, "revocationsUrl", label);

        var channelsEl = RequireProp(obj, "channels", label);
        EnsureObject(channelsEl, $"{label}.channels");
        EnsureAllowedKeys(channelsEl, ["latest", "beta"], $"{label}.channels");
        var latest = ParseChannelHead(RequireProp(channelsEl, "latest", $"{label}.channels"), $"{label}.channels.latest");
        FeedChannelHead? beta = channelsEl.TryGetProperty("beta", out var betaEl)
            ? ParseChannelHead(betaEl, $"{label}.channels.beta")
            : null;

        var releasesEl = RequireProp(obj, "releases", label);
        if (releasesEl.ValueKind != JsonValueKind.Array) throw new FormatException($"{label}.releases must be an array.");
        var releases = new List<ReleaseManifest>();
        var rIdx = 0;
        foreach (var item in releasesEl.EnumerateArray())
        {
            var manifest = ParseReleaseManifest(item, $"{label}.releases[{rIdx++}]");
            if (manifest.App != app)
                throw new FormatException($"{label}.releases[{rIdx - 1}].app \"{manifest.App}\" disagrees with feed app \"{app}\".");
            releases.Add(manifest);
        }
        if (releases.Count == 0) throw new FormatException($"{label}.releases must be a non-empty array.");

        var signingCert = ParseSigningCert(RequireProp(obj, "signingCert", label), $"{label}.signingCert");
        var sigs = ParseHybridSignatures(RequireProp(obj, "signatures", label), $"{label}.signatures");
        return new UpdateFeedDocument(format, app, feedSequence, publishedAt, revocationsUrl, latest, beta, releases, signingCert, sigs);
    }

    static FeedChannelHead ParseChannelHead(JsonElement obj, string label)
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["version", "artifacts"], label);
        var version = RequireString(obj, "version", label);
        if (!SemVer.TryParse(version, out _)) throw new FormatException($"{label}.version must be a valid semantic version.");
        var artifactsEl = RequireProp(obj, "artifacts", label);
        EnsureObject(artifactsEl, $"{label}.artifacts");
        var artifacts = new Dictionary<string, FeedArtifactEntry>(StringComparer.Ordinal);
        foreach (var prop in artifactsEl.EnumerateObject())
            artifacts[prop.Name] = ParseArtifactEntry(prop.Value, $"{label}.artifacts[{prop.Name}]");
        return new FeedChannelHead(version, artifacts);
    }

    static FeedArtifactEntry ParseArtifactEntry(JsonElement obj, string label)
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["filename", "url", "sizeBytes", "sha256", "sha512", "blockmapUrl", "blockmapSha256", "updaterManifestUrl"], label);
        var filename = RequireString(obj, "filename", label);
        if (string.IsNullOrWhiteSpace(filename) || filename.Contains('/') || filename.Contains('\\') || filename.Contains("..", StringComparison.Ordinal))
            throw new FormatException($"{label}.filename must be a safe basename.");
        var url = RequireHttpUri(obj, "url", label);
        var sizeBytes = RequireLong(obj, "sizeBytes", label, min: 1);
        var sha256 = RequireString(obj, "sha256", label);
        if (!Sha256Pattern().IsMatch(sha256)) throw new FormatException($"{label}.sha256 must be 64 lowercase hex characters.");

        string? sha512 = null;
        if (obj.TryGetProperty("sha512", out var s512))
        {
            if (s512.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(s512.GetString()))
                throw new FormatException($"{label}.sha512 must be a non-empty string.");
            sha512 = s512.GetString();
        }
        var blockmapUrl = OptionalHttpUri(obj, "blockmapUrl", label);
        string? blockmapSha256 = null;
        if (obj.TryGetProperty("blockmapSha256", out var bmSha) && bmSha.ValueKind != JsonValueKind.Null)
        {
            if (bmSha.ValueKind != JsonValueKind.String || !Sha256Pattern().IsMatch(bmSha.GetString()!))
                throw new FormatException($"{label}.blockmapSha256 must be 64 lowercase hex characters or null.");
            blockmapSha256 = bmSha.GetString();
        }
        var updaterManifestUrl = OptionalHttpUri(obj, "updaterManifestUrl", label);
        return new FeedArtifactEntry(filename, url, sizeBytes, sha256, sha512, blockmapUrl, blockmapSha256, updaterManifestUrl);
    }

    static ReleaseManifest ParseReleaseManifest(JsonElement obj, string label)
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, [
            "format", "app", "version", "channel", "releasedAt", "category", "platforms", "summary",
            "security", "migration", "manualInstallBelowVersion", "manualReason",
            "wireProtocolVersion", "minCompatibleHostVersion", "maxCompatibleHostVersion",
        ], label);

        var format = RequireString(obj, "format", label);
        if (format != ReleaseManifestFormat) throw new FormatException($"{label}.format must be \"{ReleaseManifestFormat}\".");
        var app = RequireString(obj, "app", label);
        if (!AppIdPattern().IsMatch(app)) throw new FormatException($"{label}.app is invalid.");
        var version = RequireString(obj, "version", label);
        if (!SemVer.TryParse(version, out _)) throw new FormatException($"{label}.version must be valid SemVer.");
        var channel = RequireString(obj, "channel", label);
        if (channel is not ("latest" or "beta")) throw new FormatException($"{label}.channel must be latest or beta.");
        var releasedAt = RequireIsoDateTime(obj, "releasedAt", label);
        var category = RequireString(obj, "category", label);
        if (!ValidCategories.Contains(category)) throw new FormatException($"{label}.category is invalid.");

        var platformsEl = RequireProp(obj, "platforms", label);
        if (platformsEl.ValueKind != JsonValueKind.Array) throw new FormatException($"{label}.platforms must be an array.");
        var platforms = new List<string>();
        foreach (var p in platformsEl.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.String || !ValidPlatforms.Contains(p.GetString()!))
                throw new FormatException($"{label}.platforms contains invalid platform.");
            platforms.Add(p.GetString()!);
        }
        if (platforms.Count == 0) throw new FormatException($"{label}.platforms must not be empty.");

        var summary = RequireString(obj, "summary", label);
        if (summary.Length < 8 || summary.Length > 200)
            throw new FormatException($"{label}.summary must be between 8 and 200 characters.");
        var wireProtocolVersion = RequireInt(obj, "wireProtocolVersion", label, min: 1);

        ReleaseSecurityMeta? security = null;
        if (obj.TryGetProperty("security", out var secEl) && secEl.ValueKind != JsonValueKind.Null)
        {
            EnsureObject(secEl, $"{label}.security");
            EnsureAllowedKeys(secEl, ["scope", "advisoryId", "pauseSurfaceUntilUpdated"], $"{label}.security");
            var scope = RequireString(secEl, "scope", $"{label}.security");
            if (!ValidSecurityScopes.Contains(scope)) throw new FormatException($"{label}.security.scope is invalid.");
            var pause = RequireBool(secEl, "pauseSurfaceUntilUpdated", $"{label}.security");
            string? advisoryId = null;
            if (secEl.TryGetProperty("advisoryId", out var advEl) && advEl.ValueKind != JsonValueKind.Null)
            {
                if (advEl.ValueKind != JsonValueKind.String || !AdvisoryIdPattern().IsMatch(advEl.GetString()!))
                    throw new FormatException($"{label}.security.advisoryId is invalid.");
                advisoryId = advEl.GetString();
            }
            security = new ReleaseSecurityMeta(scope, advisoryId, pause);
        }

        ReleaseMigrationMeta? migration = null;
        if (obj.TryGetProperty("migration", out var migEl) && migEl.ValueKind != JsonValueKind.Null)
        {
            EnsureObject(migEl, $"{label}.migration");
            EnsureAllowedKeys(migEl, ["fromSchemaVersions", "toSchemaVersions", "estimatedDurationSeconds", "description", "downgradeSupported"], $"{label}.migration");
            var fromMap = ParseSchemaVersionMap(RequireProp(migEl, "fromSchemaVersions", $"{label}.migration"), 0, $"{label}.migration.fromSchemaVersions");
            var toMap = ParseSchemaVersionMap(RequireProp(migEl, "toSchemaVersions", $"{label}.migration"), 1, $"{label}.migration.toSchemaVersions");
            var duration = RequireInt(migEl, "estimatedDurationSeconds", $"{label}.migration", min: 1, max: 3600);
            var desc = RequireString(migEl, "description", $"{label}.migration");
            if (desc.Length < 10 || desc.Length > 240) throw new FormatException($"{label}.migration.description length out of bounds.");
            var downgrade = RequireBool(migEl, "downgradeSupported", $"{label}.migration");
            if (downgrade) throw new FormatException($"{label}.migration.downgradeSupported must be false.");
            migration = new ReleaseMigrationMeta(fromMap, toMap, duration, desc, false);
        }

        var manualBelow = OptionalSemVer(obj, "manualInstallBelowVersion", label);
        string? manualReason = null;
        if (obj.TryGetProperty("manualReason", out var mrEl) && mrEl.ValueKind != JsonValueKind.Null)
        {
            if (mrEl.ValueKind != JsonValueKind.String || mrEl.GetString()!.Length > 200)
                throw new FormatException($"{label}.manualReason must be a string <= 200 chars or null.");
            manualReason = mrEl.GetString();
        }
        var minHost = OptionalSemVer(obj, "minCompatibleHostVersion", label);
        var maxHost = OptionalSemVer(obj, "maxCompatibleHostVersion", label);

        if (category == "security" && security is null)
            throw new FormatException($"{label}: category \"security\" requires security metadata.");
        if (category == "migration" && migration is null)
            throw new FormatException($"{label}: category \"migration\" requires migration metadata.");
        if (category == "manual" && (manualBelow is null || manualReason is null || manualReason.Length < 8))
            throw new FormatException($"{label}: category \"manual\" requires manualInstallBelowVersion and manualReason.");

        return new ReleaseManifest(format, app, version, channel, releasedAt, category, platforms, summary,
            security, migration, manualBelow, manualReason, wireProtocolVersion, minHost, maxHost);
    }

    static HybridPublicKeys ParseHybridPublicKeys(JsonElement obj, string label)
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["ed25519SpkiBase64", "mldsa65SpkiBase64"], label);
        var ed = RequireBase64(obj, "ed25519SpkiBase64", label, 56, 64);
        var dsa = RequireBase64(obj, "mldsa65SpkiBase64", label, 2600, 2700);
        return new HybridPublicKeys(ed, dsa);
    }

    static HybridSignatures ParseHybridSignatures(JsonElement obj, string label)
    {
        EnsureObject(obj, label);
        EnsureAllowedKeys(obj, ["ed25519", "mldsa65"], label);
        var ed = RequireBase64(obj, "ed25519", label, 80, 96);
        var dsa = RequireBase64(obj, "mldsa65", label, 4400, 4424);
        return new HybridSignatures(ed, dsa);
    }

    static Dictionary<string, int> ParseSchemaVersionMap(JsonElement obj, int min, string label)
    {
        EnsureObject(obj, label);
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var v) || v < min)
                throw new FormatException($"{label}.{prop.Name} must be an integer >= {min}.");
            map[prop.Name] = v;
        }
        return map;
    }

    static void EnsureObject(JsonElement el, string label)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new FormatException($"{label} must be a JSON object.");
    }

    static void EnsureAllowedKeys(JsonElement obj, string[] allowed, string label)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!set.Contains(prop.Name))
                throw new FormatException($"{label} contains unexpected property \"{prop.Name}\".");
        }
    }

    static JsonElement RequireProp(JsonElement obj, string name, string label) =>
        obj.TryGetProperty(name, out var v) ? v : throw new FormatException($"{label}.{name} is required.");

    static string RequireString(JsonElement obj, string name, string label)
    {
        var el = RequireProp(obj, name, label);
        return el.ValueKind == JsonValueKind.String ? el.GetString()! : throw new FormatException($"{label}.{name} must be a string.");
    }

    static bool RequireBool(JsonElement obj, string name, string label)
    {
        var el = RequireProp(obj, name, label);
        return el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : throw new FormatException($"{label}.{name} must be a boolean.");
    }

    static int RequireInt(JsonElement obj, string name, string label, int min = int.MinValue, int max = int.MaxValue)
    {
        var el = RequireProp(obj, name, label);
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var v) || v < min || v > max)
            throw new FormatException($"{label}.{name} must be an integer in [{min}, {max}].");
        return v;
    }

    static long RequireLong(JsonElement obj, string name, string label, long min = long.MinValue)
    {
        var el = RequireProp(obj, name, label);
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out var v) || v < min)
            throw new FormatException($"{label}.{name} must be an integer >= {min}.");
        return v;
    }

    static DateTimeOffset RequireIsoDateTime(JsonElement obj, string name, string label)
    {
        var raw = RequireString(obj, name, label);
        if (!IsoDateTimePattern().IsMatch(raw)
            || !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new FormatException($"{label}.{name} must be an ISO 8601 date-time.");
        return dto;
    }

    static string RequireHttpUri(JsonElement obj, string name, string label)
    {
        var raw = RequireString(obj, name, label);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new FormatException($"{label}.{name} must be a valid http or https URI.");
        return raw;
    }

    static string? OptionalHttpUri(JsonElement obj, string name, string label)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String || !Uri.TryCreate(el.GetString(), UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new FormatException($"{label}.{name} must be a valid http or https URI or null.");
        return el.GetString();
    }

    static string? OptionalSemVer(JsonElement obj, string name, string label)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String || !SemVer.TryParse(el.GetString(), out _))
            throw new FormatException($"{label}.{name} must be a valid semantic version or null.");
        return el.GetString();
    }

    static string RequireBase64(JsonElement obj, string name, string label, int minLen, int maxLen)
    {
        var raw = RequireString(obj, name, label);
        if (raw.Length < minLen || raw.Length > maxLen || raw.Length % 4 != 0 || !Base64Pattern().IsMatch(raw))
            throw new FormatException($"{label}.{name} must be valid base64.");
        return raw;
    }

    public static bool TryDecodeStrictBase64(string b64, int expectedLength, out byte[] decoded)
    {
        decoded = [];
        if (string.IsNullOrEmpty(b64) || b64.Length % 4 != 0 || !Base64Pattern().IsMatch(b64))
            return false;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            if (bytes.Length != expectedLength) return false;
            // Reject non-canonical base64 padding / non-zero trailing bits.
            if (!string.Equals(Convert.ToBase64String(bytes), b64, StringComparison.Ordinal))
                return false;
            decoded = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*$")]
    private static partial Regex AppIdPattern();

    [GeneratedRegex(@"^release-[0-9]{4}-v[0-9]+$")]
    private static partial Regex ReleaseKeyIdPattern();

    [GeneratedRegex(@"^root-[0-9]{4}-v[0-9]+$")]
    private static partial Regex RootKeyIdPattern();

    [GeneratedRegex(@"^(GHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4}|CVE-[0-9]{4}-[0-9]{4,}|MINNEX-SA-[0-9]{4}-[0-9]{3})$")]
    private static partial Regex AdvisoryIdPattern();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$")]
    private static partial Regex Base64Pattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,9})?(?:Z|[+-]\d{2}:\d{2})$")]
    private static partial Regex IsoDateTimePattern();
}
