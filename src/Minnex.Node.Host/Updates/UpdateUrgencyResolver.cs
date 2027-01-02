namespace Minnex.Node.Host.Updates;

/// <summary>Capabilities active on this Minnex.Node host used to scope security updates.</summary>
public sealed record NodeUpdateCapabilities(
    bool NetworkGatewayEnabled = false,
    bool OnlineEnabled = false,
    bool NodePairedOrListening = true);

public sealed record RolledBackVersionRecord(
    string FromVersion,
    DateTimeOffset RolledBackAt,
    string Reason);

public sealed record MergedMigrationMeta(
    IReadOnlyDictionary<string, int> FromSchemaVersions,
    IReadOnlyDictionary<string, int> ToSchemaVersions,
    int EstimatedDurationSeconds,
    IReadOnlyList<string> Descriptions);

public sealed record UpdateResolutionContext(
    string InstalledVersion,
    string Channel,
    string TargetRid,
    string InstallKind,
    NodeUpdateCapabilities Capabilities,
    IReadOnlyDictionary<string, RolledBackVersionRecord>? RolledBackVersions = null,
    bool OfflineOnly = false,
    string PackageName = "minnex-node");

public sealed record ResolvedUpdatePlan(
    string Action,
    string InstalledVersion,
    string? TargetVersion = null,
    string? EffectiveCategory = null,
    int Rank = 0,
    string? Summary = null,
    string? SecurityScope = null,
    string? AdvisoryId = null,
    bool RequiresMigrationSnapshot = false,
    bool RequiresPrevBinaryRetention = false,
    bool AutoInstallAllowed = false,
    bool PausePeerListenerUntilUpdated = false,
    bool CanSelfUpdate = false,
    string? InstallKind = null,
    string? ManualReason = null,
    string? ManualCommand = null,
    MergedMigrationMeta? MigrationMeta = null,
    FeedArtifactEntry? Artifact = null,
    IReadOnlyList<ReleaseManifest>? ApplicableReleases = null,
    string? SecurityRequiredVersion = null,
    IReadOnlyList<string>? PauseSurfaces = null);

/// <summary>
/// Deterministic 5-category effective urgency resolver across skipped releases
/// <c>(installedVersion, targetVersion]</c> (Spec §2.3, §2.4, §4.2), matching
/// <c>@tjalve/minnex-desktop</c> (<c>updates.ts</c>).
/// </summary>
public static class UpdateUrgencyResolver
{
    public static int CategoryRank(string category) => category switch
    {
        "silent" => 1,
        "recommended" => 2,
        "migration" => 3,
        "security" => 4,
        "manual" => 5,
        _ => 1,
    };

    public static string? PackageManagerUpgradeCommand(string installKind, string packageName = "minnex-node") => installKind switch
    {
        "deb" => $"sudo apt update && sudo apt install --only-upgrade {packageName}",
        "rpm" => $"sudo dnf upgrade --refresh {packageName}",
        "pacman" => $"sudo pacman -Syu {packageName}",
        _ => null,
    };

    public static bool IsOsPackageInstall(string installKind) =>
        installKind is "deb" or "rpm" or "pacman";

    public static ResolvedUpdatePlan Resolve(UpdateFeedDocument feed, UpdateResolutionContext ctx)
    {
        if (ctx.OfflineOnly)
            return new ResolvedUpdatePlan("offline_disabled", ctx.InstalledVersion, InstallKind: ctx.InstallKind);

        var channelHead = feed.Latest;
        if (string.Equals(ctx.Channel, "beta", StringComparison.Ordinal) && feed.Beta is not null)
        {
            if (SemVer.Compare(feed.Beta.Version, channelHead.Version) > 0)
                channelHead = feed.Beta;
        }
        var targetVersion = channelHead.Version;

        if (SemVer.Compare(targetVersion, ctx.InstalledVersion) <= 0)
            return new ResolvedUpdatePlan("up_to_date", ctx.InstalledVersion, TargetVersion: targetVersion, InstallKind: ctx.InstallKind, CanSelfUpdate: !IsOsPackageInstall(ctx.InstallKind), PauseSurfaces: []);

        // Collect all releases in (installedVersion, targetVersion] sorted ascending by SemVer.
        // On the stable "latest" channel, exclude prerelease manifests (e.g. 0.9.8-beta.1) so beta-only
        // experiments never alter stable policy or migration classification.
        var isLatestChannel = string.Equals(ctx.Channel, "latest", StringComparison.Ordinal);
        var range = feed.Releases
            .Where(r =>
            {
                if (SemVer.Compare(r.Version, ctx.InstalledVersion) <= 0 || SemVer.Compare(r.Version, targetVersion) > 0)
                    return false;
                if (isLatestChannel && SemVer.TryParse(r.Version, out var sv) && sv.Prerelease.Length > 0)
                    return false;
                return true;
            })
            .OrderBy(r => r.Version, Comparer<string>.Create(SemVer.Compare))
            .ToList();

        var effectiveCategory = "silent";
        var requiresMigrationSnapshot = false;
        var requiresPrevBinaryRetention = false;
        var pausePeerListener = false;
        string? securityScope = null;
        string? advisoryId = null;
        string? securityRequiredVersion = null;
        var pauseSurfaces = new List<string>();
        string? manualReason = null;
        var manualCommand = PackageManagerUpgradeCommand(ctx.InstallKind, ctx.PackageName);
        MergedMigrationMeta? migrationMeta = null;
        var applicable = new List<ReleaseManifest>();

        if (IsOsPackageInstall(ctx.InstallKind))
        {
            effectiveCategory = MaxCategory(effectiveCategory, "manual");
            manualReason ??= $"Managed by the OS package manager ({ctx.InstallKind}).";
        }

        foreach (var r in range)
        {
            // Apply platform filtering BEFORE any release-specific policy (including manualInstallBelowVersion).
            var platformApplies = r.Platforms.Contains("all", StringComparer.Ordinal)
                || r.Platforms.Contains(ctx.TargetRid, StringComparer.Ordinal);
            if (!platformApplies) continue;

            applicable.Add(r);

            if (r.ManualInstallBelowVersion is not null
                && SemVer.Compare(ctx.InstalledVersion, r.ManualInstallBelowVersion) < 0)
            {
                effectiveCategory = MaxCategory(effectiveCategory, "manual");
                manualReason = r.ManualReason ?? manualReason;
            }

            // Any applicable release carrying migration metadata or category == "migration" enforces backup & .prev retention,
            // independent of its UI category (e.g. a "manual" release with a schema migration).
            if (r.Category == "migration" || r.Migration is not null)
            {
                requiresMigrationSnapshot = true;
                requiresPrevBinaryRetention = true;
                if (r.Category == "migration")
                    effectiveCategory = MaxCategory(effectiveCategory, "migration");
                if (r.Migration is not null)
                    migrationMeta = MergeMigration(migrationMeta, r.Migration);
            }

            // Evaluate security metadata independently of UI category so a "manual" or "migration" release
            // carrying security metadata still elevates security urgency and pause surfaces.
            if (r.Security is not null)
            {
                var scope = r.Security.Scope;
                var active = scope == "always"
                    || (scope == "network" && (ctx.Capabilities.NetworkGatewayEnabled || ctx.Capabilities.OnlineEnabled))
                    || (scope == "node" && ctx.Capabilities.NodePairedOrListening);
                if (active)
                {
                    effectiveCategory = MaxCategory(effectiveCategory, "security");
                    securityScope = scope;
                    if (r.Security.AdvisoryId is not null) advisoryId = r.Security.AdvisoryId;
                    if (r.Security.PauseSurfaceUntilUpdated)
                    {
                        if (!pauseSurfaces.Contains(scope, StringComparer.Ordinal))
                            pauseSurfaces.Add(scope);
                        if (securityRequiredVersion is null || SemVer.Compare(r.Version, securityRequiredVersion) > 0)
                            securityRequiredVersion = r.Version;
                        if (scope is "node" or "always")
                            pausePeerListener = true;
                    }
                }
                else
                {
                    effectiveCategory = MaxCategory(effectiveCategory, "recommended");
                }
            }
            else if (r.Category == "recommended")
            {
                effectiveCategory = MaxCategory(effectiveCategory, "recommended");
            }
        }

        // Evaluate rollback suppression AFTER active security pauses so suppression never reopens a paused surface.
        if (ctx.RolledBackVersions is { Count: > 0 })
        {
            var maxRolledBack = ctx.RolledBackVersions.Keys.First();
            foreach (var v in ctx.RolledBackVersions.Keys.Skip(1))
            {
                if (SemVer.Compare(v, maxRolledBack) > 0)
                    maxRolledBack = v;
            }
            if (SemVer.Compare(targetVersion, maxRolledBack) <= 0)
            {
                return new ResolvedUpdatePlan(
                    Action: "suppressed_rolled_back",
                    InstalledVersion: ctx.InstalledVersion,
                    TargetVersion: targetVersion,
                    SecurityScope: securityScope,
                    AdvisoryId: advisoryId,
                    PausePeerListenerUntilUpdated: pausePeerListener,
                    InstallKind: ctx.InstallKind,
                    ApplicableReleases: applicable,
                    SecurityRequiredVersion: securityRequiredVersion,
                    PauseSurfaces: pauseSurfaces);
            }
        }

        // Sticky migration safety invariant (Spec §2.4):
        // migration snapshot + .prev retention disable auto-install even when combined with security.
        if (effectiveCategory == "migration")
        {
            requiresMigrationSnapshot = true;
            requiresPrevBinaryRetention = true;
        }

        var artifactKey = $"{ctx.TargetRid}:{ctx.InstallKind}";
        channelHead.Artifacts.TryGetValue(artifactKey, out var artifact);
        var canSelfUpdate = effectiveCategory != "manual" && !IsOsPackageInstall(ctx.InstallKind) && artifact is not null;
        var autoInstallAllowed = !requiresMigrationSnapshot && effectiveCategory is not ("manual" or "silent");
        var headlineSummary = applicable.LastOrDefault()?.Summary ?? range.LastOrDefault()?.Summary;

        return new ResolvedUpdatePlan(
            Action: "update_available",
            InstalledVersion: ctx.InstalledVersion,
            TargetVersion: targetVersion,
            EffectiveCategory: effectiveCategory,
            Rank: CategoryRank(effectiveCategory),
            Summary: headlineSummary,
            SecurityScope: securityScope,
            AdvisoryId: advisoryId,
            RequiresMigrationSnapshot: requiresMigrationSnapshot,
            RequiresPrevBinaryRetention: requiresPrevBinaryRetention,
            AutoInstallAllowed: autoInstallAllowed,
            PausePeerListenerUntilUpdated: pausePeerListener,
            CanSelfUpdate: canSelfUpdate,
            InstallKind: ctx.InstallKind,
            ManualReason: manualReason,
            ManualCommand: manualCommand,
            MigrationMeta: migrationMeta,
            Artifact: artifact,
            ApplicableReleases: applicable,
            SecurityRequiredVersion: securityRequiredVersion,
            PauseSurfaces: pauseSurfaces);
    }

    static string MaxCategory(string current, string candidate) =>
        CategoryRank(candidate) > CategoryRank(current) ? candidate : current;

    static MergedMigrationMeta MergeMigration(MergedMigrationMeta? current, ReleaseMigrationMeta next)
    {
        if (current is null)
        {
            return new MergedMigrationMeta(
                new Dictionary<string, int>(next.FromSchemaVersions, StringComparer.Ordinal),
                new Dictionary<string, int>(next.ToSchemaVersions, StringComparer.Ordinal),
                next.EstimatedDurationSeconds,
                [next.Description]);
        }

        var fromMap = new Dictionary<string, int>(current.FromSchemaVersions, StringComparer.Ordinal);
        foreach (var (k, v) in next.FromSchemaVersions)
            fromMap.TryAdd(k, v);
        var toMap = new Dictionary<string, int>(current.ToSchemaVersions, StringComparer.Ordinal);
        foreach (var (k, v) in next.ToSchemaVersions)
            toMap[k] = v;
        var descs = new List<string>(current.Descriptions) { next.Description };
        return new MergedMigrationMeta(fromMap, toMap, current.EstimatedDurationSeconds + next.EstimatedDurationSeconds, descs);
    }
}
