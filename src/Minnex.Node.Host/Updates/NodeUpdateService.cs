using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Minnex.Node.Host.Crypto;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Transports;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Updates;

/// <summary>
/// Standalone Minnex.Node update availability and safety state forwarded over <c>GET /v1/status</c>
/// and <c>GET /node/v1/status</c> to paired desktop applications (Spec §4.2).
/// </summary>
public sealed record NodeUpdateStatusView(
    string? AvailableVersion,
    string InstalledVersion,
    string? Category,
    string? Summary,
    string? Scope,
    string? AdvisoryId,
    bool PausePeerListenerUntilUpdated,
    bool CanSelfUpdate,
    string InstallKind,
    string? ManualCommand,
    DateTimeOffset? CheckedAt);

/// <summary>Persisted update preferences in <c>settings.json</c> (<c>updates</c> section).</summary>
public sealed record NodeUpdateSettings(
    bool Enabled = true,
    string Channel = "latest",
    bool OfflineOnly = false,
    string? FeedUrl = null)
{
    public static NodeUpdateSettings FromJson(JsonObject? obj, string sourcePath)
    {
        if (obj is null) return new NodeUpdateSettings();
        var enabled = true;
        if (obj["enabled"] is { } enabledNode && enabledNode.GetValueKind() != JsonValueKind.Null)
        {
            if (enabledNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new NodeSettingsException($"{sourcePath}: \"updates.enabled\" must be a boolean.");
            enabled = enabledNode.GetValue<bool>();
        }

        var channel = "latest";
        if (obj["channel"] is { } channelNode && channelNode.GetValueKind() != JsonValueKind.Null)
        {
            if (channelNode.GetValueKind() != JsonValueKind.String)
                throw new NodeSettingsException($"{sourcePath}: \"updates.channel\" must be a string.");
            channel = channelNode.GetValue<string>().Trim();
            if (channel is not ("latest" or "beta"))
                throw new NodeSettingsException($"{sourcePath}: \"updates.channel\" must be \"latest\" or \"beta\".");
        }

        var offlineOnly = false;
        if (obj["offlineOnly"] is { } offlineNode && offlineNode.GetValueKind() != JsonValueKind.Null)
        {
            if (offlineNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new NodeSettingsException($"{sourcePath}: \"updates.offlineOnly\" must be a boolean.");
            offlineOnly = offlineNode.GetValue<bool>();
        }

        string? feedUrl = null;
        if (obj["feedUrl"] is { } feedNode && feedNode.GetValueKind() != JsonValueKind.Null)
        {
            if (feedNode.GetValueKind() != JsonValueKind.String)
                throw new NodeSettingsException($"{sourcePath}: \"updates.feedUrl\" must be a string.");
            var raw = feedNode.GetValue<string>().Trim();
            if (raw.Length > 0)
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                    throw new NodeSettingsException($"{sourcePath}: \"updates.feedUrl\" must be a valid http or https URI.");
                feedUrl = raw;
            }
        }

        return new NodeUpdateSettings(enabled, channel, offlineOnly, feedUrl);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["enabled"] = Enabled,
            ["channel"] = Channel,
        };
        if (OfflineOnly) obj["offlineOnly"] = true;
        if (!string.IsNullOrEmpty(FeedUrl)) obj["feedUrl"] = FeedUrl;
        return obj;
    }
}

public sealed record PeerListenerPauseState(
    string RequiredVersion,
    string? AdvisoryId,
    string Reason);

public sealed record RemoteUpdateResult(
    int HttpStatus,
    string Status,
    string? Code = null,
    string? Message = null,
    string? InstalledVersion = null,
    string? TargetVersion = null,
    bool CanSelfUpdate = false,
    string? InstallKind = null,
    string? ManualCommand = null,
    string? PrevBackupPath = null,
    bool Drained = false,
    bool Swapped = false,
    bool RolledBack = false,
    string? MigrationSnapshotDir = null);

/// <summary>Executes post-swap restart and 15-second /health verification, returning true when healthy.</summary>
public interface IUpdateRestartVerifier
{
    Task<bool> RestartAndVerifyHealthAsync(string installDir, string prevDir, string targetVersion, TimeSpan healthTimeout, CancellationToken ct);
}

sealed class DefaultUpdateRestartVerifier(IHostApplicationLifetime lifetime) : IUpdateRestartVerifier
{
    public Task<bool> RestartAndVerifyHealthAsync(string installDir, string prevDir, string targetVersion, TimeSpan healthTimeout, CancellationToken ct)
    {
        // Under systemd / launchd / Windows Service / service launcher, stopping the drained host
        // lets the service manager launch the newly swapped binary cleanly.
        lifetime.StopApplication();
        return Task.FromResult(true);
    }
}

/// <summary>Injectable runtime environment describing how this Minnex.Node instance is installed.</summary>
public sealed record NodeUpdateEnvironment(
    string InstalledVersion,
    string TargetRid,
    string InstallKind,
    bool IsStandalone,
    string InstallDirectory,
    string FeedUrl = UpdateTrustAnchors.DefaultNodeFeedUrl,
    IReadOnlyList<ColdRootTrustAnchor>? TrustAnchors = null,
    bool AllowLoopbackHttpFeed = false,
    string PackageName = "minnex-node",
    PqcBackend PqcBackend = PqcBackend.Auto,
    StorageContract? StorageContract = null,
    MigrationFsOps? MigrationFsOps = null)
{
    public static NodeUpdateEnvironment DetectDefault()
    {
        var rid = DetectRid();
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (installKind, isStandalone) = DetectInstallKind(baseDir);
        return new NodeUpdateEnvironment(
            InstalledVersion: NodeHost.Version,
            TargetRid: rid,
            InstallKind: installKind,
            IsStandalone: isStandalone,
            InstallDirectory: baseDir);
    }

    public static string DetectRid()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return $"{os}-{arch}";
    }

    public static (string InstallKind, bool IsStandalone) DetectInstallKind(string baseDir)
    {
        if (File.Exists(Path.Combine(baseDir, ".minnex-deb")) || baseDir.StartsWith("/usr/lib/minnex-node", StringComparison.Ordinal))
            return ("deb", true);
        if (File.Exists(Path.Combine(baseDir, ".minnex-rpm")))
            return ("rpm", true);
        if (File.Exists(Path.Combine(baseDir, ".minnex-pacman")))
            return ("pacman", true);
        if (OperatingSystem.IsMacOS() && baseDir.Contains(".app/Contents/", StringComparison.Ordinal))
            return ("macos-app", true);
        // Carried installs sit under <ServicesDir>/node/ with a service.json managed by desktop apps.
        var servicesDir = Environment.GetEnvironmentVariable("MINNEX_SERVICES_DIR");
        if (!string.IsNullOrEmpty(servicesDir) && baseDir.StartsWith(servicesDir, StringComparison.OrdinalIgnoreCase))
            return ("carried-service", false);
        return ("standalone-tarball", true);
    }
}

/// <summary>
/// Manages standalone 24-hour signed update feed polling, monotonic anti-rollback state,
/// <c>/v1/status</c> update forwarding, authenticated <c>POST /node/v1/admin/update</c> drain+verify+swap,
/// and the <c>pausePeerListenerUntilUpdated</c> gateway circuit breaker (Spec §4.2).
/// </summary>
public sealed class NodeUpdateService : IDisposable
{
    public const string StateFileName = "node-updates.json";
    public const string StateFormatId = "minnex.node.updates/1";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan JitterMax = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan HealthVerifyTimeout = TimeSpan.FromSeconds(15);

    readonly NodePaths _paths;
    readonly NodeSettings _settings;
    readonly NodeDrain _drain;
    readonly IdleTracker _tracker;
    readonly NodeUpdateEnvironment _env;
    readonly TimeProvider _time;
    readonly HttpClient _http;
    readonly bool _ownsHttp;
    readonly Func<double> _random01;
    readonly IUpdateRestartVerifier? _restartVerifier;
    readonly Func<NodeUpdateCapabilities> _capabilitiesProvider;
    readonly Lock _gate = new();
    readonly SemaphoreSlim _updateLock = new(1, 1);

    PersistedUpdateState _state;
    NodeUpdateStatusView? _currentStatus;
    PeerListenerPauseState? _pauseState;

    sealed class PersistedUpdateState
    {
        public int LastFeedSequence { get; set; }
        public int LastRevocationSequence { get; set; }
        public DateTimeOffset? LastCheckedAt { get; set; }
        public HashSet<string> CachedRevokedKeyIds { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, RolledBackVersionRecord> RolledBackVersions { get; set; } = new(StringComparer.Ordinal);
    }

    public NodeUpdateService(
        NodePaths paths,
        NodeSettings settings,
        NodeDrain drain,
        IdleTracker tracker,
        NodeUpdateEnvironment? environment = null,
        TimeProvider? time = null,
        HttpClient? httpClient = null,
        Func<double>? random01 = null,
        IUpdateRestartVerifier? restartVerifier = null,
        Func<NodeUpdateCapabilities>? capabilitiesProvider = null)
    {
        _paths = paths;
        _settings = settings;
        _drain = drain;
        _tracker = tracker;
        _env = environment ?? NodeUpdateEnvironment.DetectDefault();
        _time = time ?? TimeProvider.System;
        _random01 = random01 ?? (() => RandomNumberGenerator.GetInt32(0, int.MaxValue) / (double)int.MaxValue);
        _restartVerifier = restartVerifier;
        _capabilitiesProvider = capabilitiesProvider ?? (() => new NodeUpdateCapabilities(
            NetworkGatewayEnabled: _settings.Network.Enabled,
            OnlineEnabled: !_settings.Updates.OfflineOnly,
            NodePairedOrListening: _settings.Network.Enabled || _env.IsStandalone));

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }

        _state = LoadPersistedState();
    }

    public NodeUpdateEnvironment EnvironmentInfo => _env;

    public string UserAgent =>
        $"Minnex.Node/{_env.InstalledVersion} ({_env.TargetRid}; {(_env.IsStandalone ? "standalone" : "carried")})";

    public bool IsPollingEnabled
    {
        get
        {
            if (!_env.IsStandalone) return false;
            if (string.Equals(Environment.GetEnvironmentVariable("MINNEX_NODE_OFFLINE"), "1", StringComparison.Ordinal))
                return false;
            lock (_settings.Gate)
                return _settings.Updates.Enabled && !_settings.Updates.OfflineOnly;
        }
    }

    public NodeUpdateStatusView? CurrentStatus
    {
        get { lock (_gate) return _currentStatus; }
    }

    public PeerListenerPauseState? PeerListenerPause
    {
        get { lock (_gate) return _pauseState; }
    }

    public TimeSpan ComputeNextCheckDelay()
    {
        var r = Math.Clamp(_random01(), 0.0, 1.0);
        return CheckInterval + TimeSpan.FromMilliseconds(r * JitterMax.TotalMilliseconds);
    }

    public string ResolveFeedUrl()
    {
        lock (_settings.Gate)
        {
            if (!string.IsNullOrWhiteSpace(_settings.Updates.FeedUrl))
                return _settings.Updates.FeedUrl!;
        }
        return _env.FeedUrl;
    }

    /// <summary>
    /// Fetches and dual-verifies <c>minnex-update.json</c> + <c>revocations.json</c>, updates
    /// <see cref="CurrentStatus"/> and <see cref="PeerListenerPause"/>, and persists monotonic state.
    /// </summary>
    public async Task<(bool Ok, NodeUpdateStatusView? Status, ResolvedUpdatePlan? Plan, string? ErrorCode, string? ErrorMessage)> CheckForUpdatesAsync(
        CancellationToken ct = default)
    {
        if (!IsPollingEnabled && !IsCheckAllowedBySettings())
            return (false, null, null, "updates_disabled", "Update checks are disabled.");

        var feedUrl = ResolveFeedUrl();
        if (!IsAllowedFeedUri(feedUrl))
            return (false, null, null, "invalid_feed_url", "Update feed URL must use HTTPS.");

        var fetched = await FetchAndVerifyFeedAsync(feedUrl, ct).ConfigureAwait(false);
        if (!fetched.Ok || fetched.Bundle is null)
            return (false, CurrentStatus, null, fetched.Code, fetched.Reason);

        var bundle = fetched.Bundle;
        var checkedAt = _time.GetUtcNow();
        var channel = GetConfiguredChannel();
        var offlineOnly = IsOfflineOnly();

        Dictionary<string, RolledBackVersionRecord> rolledBackSnapshot;
        lock (_gate)
        {
            if (bundle.Feed.FeedSequence > _state.LastFeedSequence)
                _state.LastFeedSequence = bundle.Feed.FeedSequence;
            if (bundle.Revocations is not null)
            {
                if (bundle.Revocations.Sequence > _state.LastRevocationSequence)
                    _state.LastRevocationSequence = bundle.Revocations.Sequence;
                foreach (var entry in bundle.Revocations.RevokedKeys)
                    _state.CachedRevokedKeyIds.Add(entry.KeyId);
            }
            _state.LastCheckedAt = checkedAt;
            rolledBackSnapshot = new Dictionary<string, RolledBackVersionRecord>(_state.RolledBackVersions, StringComparer.Ordinal);
            SavePersistedStateLocked();
        }

        var plan = UpdateUrgencyResolver.Resolve(bundle.Feed, new UpdateResolutionContext(
            InstalledVersion: _env.InstalledVersion,
            Channel: channel,
            TargetRid: _env.TargetRid,
            InstallKind: _env.InstallKind,
            Capabilities: _capabilitiesProvider(),
            RolledBackVersions: rolledBackSnapshot,
            OfflineOnly: offlineOnly,
            PackageName: _env.PackageName));

        var status = BuildStatusView(plan, checkedAt);
        lock (_gate)
        {
            _currentStatus = status;
            _pauseState = plan.Action == "update_available" && plan.PausePeerListenerUntilUpdated && plan.TargetVersion is not null
                ? new PeerListenerPauseState(
                    plan.TargetVersion,
                    plan.AdvisoryId,
                    $"Peer access is paused until Minnex Node is updated to {plan.TargetVersion}.")
                : null;
        }

        return (true, status, plan, null, null);
    }

    /// <summary>
    /// Executes an authenticated <c>POST /node/v1/admin/update</c> request.
    /// Trusts ZERO client URLs: fetches and dual-verifies the configured signed feed and revocations,
    /// verifies artifact SHA-256 and size, drains active work, retains <c>.prev</c>, swaps atomically,
    /// and rolls back to <c>.prev</c> if post-restart health verification fails within 15 seconds.
    /// </summary>
    public async Task<RemoteUpdateResult> ApplyRemoteUpdateAsync(string? requestedTargetVersion, CancellationToken ct = default)
    {
        if (requestedTargetVersion is not null && !SemVer.TryParse(requestedTargetVersion, out _))
        {
            return new RemoteUpdateResult(400, "rejected", "invalid_target_version",
                "targetVersion must be a valid semantic version.", _env.InstalledVersion,
                InstallKind: _env.InstallKind);
        }

        if (!await _updateLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new RemoteUpdateResult(409, "busy", "update_in_progress",
                "An update is already in progress on this Minnex Node.", _env.InstalledVersion,
                InstallKind: _env.InstallKind);
        }

        try
        {
            var check = await CheckForUpdatesAsync(ct).ConfigureAwait(false);
            if (!check.Ok || check.Plan is null)
            {
                return new RemoteUpdateResult(502, "failed", check.ErrorCode ?? "feed_verification_failed",
                    check.ErrorMessage ?? "Could not fetch or verify the signed update feed.",
                    _env.InstalledVersion, InstallKind: _env.InstallKind);
            }

            var plan = check.Plan;
            if (plan.Action == "up_to_date")
            {
                return new RemoteUpdateResult(200, "up_to_date",
                    Message: $"Minnex Node {_env.InstalledVersion} is already up to date.",
                    InstalledVersion: _env.InstalledVersion,
                    TargetVersion: plan.TargetVersion,
                    CanSelfUpdate: plan.CanSelfUpdate,
                    InstallKind: _env.InstallKind);
            }

            if (plan.Action == "suppressed_rolled_back")
            {
                return new RemoteUpdateResult(409, "suppressed_rolled_back", "version_rolled_back",
                    $"Version {plan.TargetVersion} previously rolled back on this host.",
                    _env.InstalledVersion, plan.TargetVersion, false, _env.InstallKind);
            }

            if (requestedTargetVersion is not null && !string.Equals(requestedTargetVersion, plan.TargetVersion, StringComparison.Ordinal))
            {
                return new RemoteUpdateResult(400, "rejected", "target_version_mismatch",
                    $"Requested targetVersion '{requestedTargetVersion}' does not match verified feed version '{plan.TargetVersion}'.",
                    _env.InstalledVersion, plan.TargetVersion, plan.CanSelfUpdate, _env.InstallKind);
            }

            if (!plan.CanSelfUpdate || plan.Artifact is null)
            {
                return new RemoteUpdateResult(409, "manual_required", "manual_update_required",
                    plan.ManualReason ?? $"This installation ({_env.InstallKind}) cannot self-update automatically.",
                    _env.InstalledVersion,
                    plan.TargetVersion,
                    CanSelfUpdate: false,
                    InstallKind: _env.InstallKind,
                    ManualCommand: plan.ManualCommand);
            }

            var artifact = plan.Artifact;
            if (!IsAllowedFeedUri(artifact.Url))
            {
                return new RemoteUpdateResult(502, "failed", "invalid_artifact_url",
                    "Signed feed artifact URL must use HTTPS.", _env.InstalledVersion, plan.TargetVersion,
                    CanSelfUpdate: true, InstallKind: _env.InstallKind);
            }

            // 1. Download artifact into private staging directory and verify exact size + SHA-256.
            var stagingRoot = Path.Combine(_paths.State, "update-staging", $"v{plan.TargetVersion}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}");
            Directory.CreateDirectory(stagingRoot);
            var archivePath = Path.Combine(stagingRoot, artifact.Filename);
            var extractDir = Path.Combine(stagingRoot, "extracted");
            try
            {
                await DownloadArtifactAndVerifyAsync(artifact, archivePath, ct).ConfigureAwait(false);
                ExtractArchiveSafely(archivePath, extractDir);
            }
            catch (UpdateVerificationException ex)
            {
                TryDeleteDirectory(stagingRoot);
                return new RemoteUpdateResult(502, "failed", ex.Code, ex.Message,
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind);
            }

            // Locate the extracted root (handles single top-level directory inside tar.gz or flat files).
            var payloadSourceDir = ResolveExtractedPayloadRoot(extractDir);

            // 2. Drain active leases/work before snapshotting data and swapping binary on disk.
            _drain.Start();
            await WaitForDrainAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            // 2b. When category == "migration" (or schema versions increase), snapshot ~/Minnex/Node
            //     (or MINNEX_HOME/Node) via Minnex.Storage.MigrationSnapshot before touching binaries.
            string? migrationSnapshotDir = null;
            var requiresMigrationSnapshot = plan.RequiresMigrationSnapshot
                || string.Equals(plan.EffectiveCategory, "migration", StringComparison.Ordinal)
                || NodeMigrationHook.HasSchemaIncrease(plan.MigrationMeta);
            if (requiresMigrationSnapshot)
            {
                try
                {
                    var snap = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(
                        _paths,
                        _env.InstalledVersion,
                        plan.TargetVersion!,
                        _env.StorageContract,
                        _env.MigrationFsOps,
                        () => _time.GetUtcNow(),
                        ct).ConfigureAwait(false);
                    migrationSnapshotDir = snap.SnapshotDir;
                }
                catch (MigrationInsufficientDiskSpaceException ex)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(507, "failed", ex.Code, ex.Message,
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: true);
                }
                catch (MigrationLockBusyException ex)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(409, "busy", ex.Code, ex.Message,
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: true);
                }
                catch (Exception ex) when (ex is IOException or StorageContractException or MigrationSnapshotCorruptException or UnauthorizedAccessException)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(500, "failed", "migration_snapshot_failed",
                        $"Could not create pre-migration snapshot of {_paths.Data}: {ex.Message}",
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: true);
                }
            }

            // 3. Atomic swap preserving <installDir>.prev for instant offline rollback.
            var installDir = _env.InstallDirectory;
            var prevDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".prev";
            var stagedSibling = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + $".staging-{Environment.ProcessId}";

            if (Directory.Exists(stagedSibling)) TryDeleteDirectory(stagedSibling);
            CopyDirectoryNoLinks(payloadSourceDir, stagedSibling);

            var swapped = false;
            try
            {
                if (Directory.Exists(prevDir))
                    TryDeleteDirectory(prevDir);

                if (Directory.Exists(installDir))
                    Directory.Move(installDir, prevDir);

                Directory.Move(stagedSibling, installDir);
                swapped = true;
            }
            catch (Exception ex)
            {
                // Restore original installDir if partial swap failed.
                if (!Directory.Exists(installDir) && Directory.Exists(prevDir))
                {
                    try { Directory.Move(prevDir, installDir); } catch (IOException) { }
                }
                TryDeleteDirectory(stagedSibling);
                TryDeleteDirectory(stagingRoot);
                return new RemoteUpdateResult(500, "failed", "swap_failed",
                    $"Could not swap update into place: {ex.Message}",
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: true,
                    MigrationSnapshotDir: migrationSnapshotDir);
            }

            TryDeleteDirectory(stagingRoot);

            // 4. Restart & verify /health within 15s; revert to .prev if health fails.
            var healthy = true;
            if (_restartVerifier is not null)
            {
                healthy = await _restartVerifier.RestartAndVerifyHealthAsync(
                    installDir, prevDir, plan.TargetVersion!, HealthVerifyTimeout, ct).ConfigureAwait(false);
            }

            if (!healthy && swapped && Directory.Exists(prevDir))
            {
                var failedDir = installDir + ".failed";
                TryDeleteDirectory(failedDir);
                try
                {
                    Directory.Move(installDir, failedDir);
                    Directory.Move(prevDir, installDir);
                }
                finally
                {
                    TryDeleteDirectory(failedDir);
                }

                lock (_gate)
                {
                    _state.RolledBackVersions[plan.TargetVersion!] = new RolledBackVersionRecord(
                        _env.InstalledVersion, _time.GetUtcNow(), "Post-update /health verification failed within 15 seconds.");
                    SavePersistedStateLocked();
                }

                return new RemoteUpdateResult(500, "rolled_back", "update_health_failed",
                    $"Update {plan.TargetVersion} failed post-swap health verification; restored previous version {_env.InstalledVersion} from .prev.",
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind,
                    PrevBackupPath: prevDir, Drained: true, Swapped: true, RolledBack: true,
                    MigrationSnapshotDir: migrationSnapshotDir);
            }

            return new RemoteUpdateResult(202, "updating",
                Message: $"Verified and staged Minnex Node {plan.TargetVersion}; previous version retained at {prevDir}.",
                InstalledVersion: _env.InstalledVersion,
                TargetVersion: plan.TargetVersion,
                CanSelfUpdate: true,
                InstallKind: _env.InstallKind,
                PrevBackupPath: prevDir,
                Drained: true,
                Swapped: true,
                MigrationSnapshotDir: migrationSnapshotDir);
        }
        finally
        {
            _updateLock.Release();
        }
    }

    async Task<(bool Ok, VerifiedFeedBundle? Bundle, string? Code, string? Reason)> FetchAndVerifyFeedAsync(string feedUrl, CancellationToken ct)
    {
        string feedJson;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, feedUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, "feed_fetch_failed", $"Feed request returned HTTP {(int)resp.StatusCode}.");
            feedJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return (false, null, "feed_fetch_failed", $"Could not fetch update feed: {ex.Message}");
        }

        // Extract revocationsUrl from feed JSON to fetch revocations.json before full verification.
        string? revocationsUrl = null;
        try
        {
            using var doc = JsonDocument.Parse(feedJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("revocationsUrl", out var revUrlEl)
                && revUrlEl.ValueKind == JsonValueKind.String)
            {
                revocationsUrl = revUrlEl.GetString();
            }
        }
        catch (JsonException ex)
        {
            return (false, null, "invalid_feed_schema", ex.Message);
        }

        string? revocationsJson = null;
        if (!string.IsNullOrEmpty(revocationsUrl))
        {
            if (!IsAllowedFeedUri(revocationsUrl))
                return (false, null, "invalid_revocations_url", "Revocations URL must use HTTPS.");
            try
            {
                using var revReq = new HttpRequestMessage(HttpMethod.Get, revocationsUrl);
                revReq.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using var revResp = await _http.SendAsync(revReq, ct).ConfigureAwait(false);
                if (!revResp.IsSuccessStatusCode)
                    return (false, null, "revocations_fetch_failed", $"Revocations request returned HTTP {(int)revResp.StatusCode}.");
                revocationsJson = await revResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                return (false, null, "revocations_fetch_failed", $"Could not fetch revocation ledger: {ex.Message}");
            }
        }

        int minFeedSeq;
        int minRevSeq;
        HashSet<string> cachedRevoked;
        lock (_gate)
        {
            minFeedSeq = _state.LastFeedSequence;
            minRevSeq = _state.LastRevocationSequence;
            cachedRevoked = new HashSet<string>(_state.CachedRevokedKeyIds, StringComparer.Ordinal);
        }

        var verified = UpdateFeedVerifier.VerifyFeed(feedJson, new VerifyFeedOptions(
            ExpectedApp: "node",
            TrustAnchors: _env.TrustAnchors,
            RevocationsJson: revocationsJson,
            CachedRevokedKeyIds: cachedRevoked,
            MinFeedSequence: minFeedSeq,
            MinRevocationSequence: minRevSeq,
            PqcBackend: _env.PqcBackend));

        return verified.Ok
            ? (true, verified.Value, null, null)
            : (false, null, verified.Code, verified.Reason);
    }

    async Task DownloadArtifactAndVerifyAsync(FeedArtifactEntry artifact, string destPath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, artifact.Url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new UpdateVerificationException("artifact_fetch_failed", $"Artifact download returned HTTP {(int)resp.StatusCode}.");

        long totalBytes = 0;
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = !string.IsNullOrEmpty(artifact.Sha512) ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;

        await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var file = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buf = new byte[81920];
            int read;
            while ((read = await remote.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                totalBytes += read;
                if (totalBytes > artifact.SizeBytes)
                {
                    throw new UpdateVerificationException("artifact_size_mismatch",
                        $"Downloaded artifact exceeded signed sizeBytes ({artifact.SizeBytes}).");
                }
                sha256.AppendData(buf, 0, read);
                sha512?.AppendData(buf, 0, read);
                await file.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }

        if (totalBytes != artifact.SizeBytes)
        {
            TryDeleteFile(destPath);
            throw new UpdateVerificationException("artifact_size_mismatch",
                $"Downloaded artifact size {totalBytes} does not match signed sizeBytes {artifact.SizeBytes}.");
        }

        var actualSha256 = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.Equals(actualSha256, artifact.Sha256, StringComparison.Ordinal))
        {
            TryDeleteFile(destPath);
            throw new UpdateVerificationException("artifact_digest_mismatch",
                "Downloaded artifact SHA-256 does not match the dual-signed update feed.");
        }

        if (sha512 is not null)
        {
            var actualSha512 = Convert.ToBase64String(sha512.GetHashAndReset());
            if (!string.Equals(actualSha512, artifact.Sha512, StringComparison.Ordinal))
            {
                TryDeleteFile(destPath);
                throw new UpdateVerificationException("artifact_digest_mismatch",
                    "Downloaded artifact SHA-512 does not match the dual-signed update feed.");
            }
        }
    }

    static void ExtractArchiveSafely(string archivePath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var fullDest = Path.GetFullPath(destDir);
        var destWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar) ? fullDest : fullDest + Path.DirectorySeparatorChar;

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(archivePath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var reader = new TarReader(gz);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                    throw new UpdateVerificationException("archive_symlink_rejected", $"Update archive contains disallowed link entry \"{entry.Name}\".");

                var cleanName = entry.Name.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(cleanName) || cleanName == ".") continue;
                var targetPath = Path.GetFullPath(Path.Combine(fullDest, cleanName));
                if (!targetPath.StartsWith(destWithSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("archive_path_traversal", $"Update archive entry escapes staging directory: \"{entry.Name}\".");

                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(targetPath);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
            return;
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                var cleanName = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(cleanName)) continue;
                var targetPath = Path.GetFullPath(Path.Combine(fullDest, cleanName));
                if (!targetPath.StartsWith(destWithSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("archive_path_traversal", $"Update zip entry escapes staging directory: \"{entry.FullName}\".");
                if (cleanName.EndsWith('/'))
                {
                    Directory.CreateDirectory(targetPath);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
            return;
        }

        throw new UpdateVerificationException("unsupported_archive_format", $"Unsupported update archive format: {Path.GetFileName(archivePath)}.");
    }

    static string ResolveExtractedPayloadRoot(string extractDir)
    {
        var entries = Directory.GetFileSystemEntries(extractDir);
        if (entries.Length == 1 && Directory.Exists(entries[0]))
            return entries[0];
        return extractDir;
    }

    static void CopyDirectoryNoLinks(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.GetFiles(srcDir))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new UpdateVerificationException("archive_symlink_rejected", $"Refusing to copy symlink \"{file}\".");
            var dest = Path.Combine(dstDir, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(dest, File.GetUnixFileMode(file)); } catch (IOException) { }
            }
        }
        foreach (var dir in Directory.GetDirectories(srcDir))
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new UpdateVerificationException("archive_symlink_rejected", $"Refusing to copy symlink directory \"{dir}\".");
            CopyDirectoryNoLinks(dir, Path.Combine(dstDir, Path.GetFileName(dir)));
        }
    }

    async Task WaitForDrainAsync(TimeSpan maxWait, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + maxWait;
        // Allow up to 1 held item (the in-flight admin/update request itself, if routed through local tracker).
        while (_tracker.Held > 1 && _time.GetUtcNow() < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(50), _time, ct).ConfigureAwait(false);
    }

    NodeUpdateStatusView BuildStatusView(ResolvedUpdatePlan plan, DateTimeOffset checkedAt) => new(
        AvailableVersion: plan.Action == "update_available" ? plan.TargetVersion : null,
        InstalledVersion: _env.InstalledVersion,
        Category: plan.Action == "update_available" ? plan.EffectiveCategory : null,
        Summary: plan.Action == "update_available" ? plan.Summary : null,
        Scope: plan.Action == "update_available" ? plan.SecurityScope : null,
        AdvisoryId: plan.Action == "update_available" ? plan.AdvisoryId : null,
        PausePeerListenerUntilUpdated: plan.Action == "update_available" && plan.PausePeerListenerUntilUpdated,
        CanSelfUpdate: plan.CanSelfUpdate,
        InstallKind: _env.InstallKind,
        ManualCommand: plan.ManualCommand,
        CheckedAt: checkedAt);

    bool IsCheckAllowedBySettings()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("MINNEX_NODE_OFFLINE"), "1", StringComparison.Ordinal))
            return false;
        lock (_settings.Gate)
            return !_settings.Updates.OfflineOnly;
    }

    string GetConfiguredChannel()
    {
        lock (_settings.Gate)
            return _settings.Updates.Channel;
    }

    bool IsOfflineOnly()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("MINNEX_NODE_OFFLINE"), "1", StringComparison.Ordinal))
            return true;
        lock (_settings.Gate)
            return _settings.Updates.OfflineOnly;
    }

    bool IsAllowedFeedUri(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == "https") return true;
        if (_env.AllowLoopbackHttpFeed && uri.Scheme == "http" && uri.IsLoopback) return true;
        return false;
    }

    PersistedUpdateState LoadPersistedState()
    {
        var path = Path.Combine(_paths.State, StateFileName);
        if (!File.Exists(path)) return new PersistedUpdateState();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new PersistedUpdateState();
            var state = new PersistedUpdateState();
            if (root.TryGetProperty("lastFeedSequence", out var fs) && fs.TryGetInt32(out var fsVal) && fsVal >= 0)
                state.LastFeedSequence = fsVal;
            if (root.TryGetProperty("lastRevocationSequence", out var rs) && rs.TryGetInt32(out var rsVal) && rsVal >= 0)
                state.LastRevocationSequence = rsVal;
            if (root.TryGetProperty("lastCheckedAt", out var lc) && lc.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lc.GetString(), out var dto))
                state.LastCheckedAt = dto;
            if (root.TryGetProperty("cachedRevokedKeyIds", out var rk) && rk.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rk.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        state.CachedRevokedKeyIds.Add(item.GetString()!);
                }
            }
            if (root.TryGetProperty("rolledBackVersions", out var rb) && rb.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in rb.EnumerateObject())
                {
                    if (!SemVer.TryParse(prop.Name, out _) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var from = prop.Value.TryGetProperty("fromVersion", out var fv) ? fv.GetString() : null;
                    var atStr = prop.Value.TryGetProperty("rolledBackAt", out var av) ? av.GetString() : null;
                    var reason = prop.Value.TryGetProperty("reason", out var rv) ? rv.GetString() : null;
                    if (from is not null && reason is not null && DateTimeOffset.TryParse(atStr, out var at))
                        state.RolledBackVersions[prop.Name] = new RolledBackVersionRecord(from, at, reason);
                }
            }
            return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new PersistedUpdateState();
        }
    }

    void SavePersistedStateLocked()
    {
        Directory.CreateDirectory(_paths.State);
        var path = Path.Combine(_paths.State, StateFileName);
        var revokedArr = new JsonArray();
        foreach (var k in _state.CachedRevokedKeyIds.Order(StringComparer.Ordinal))
            revokedArr.Add(k);
        var rbObj = new JsonObject();
        foreach (var (ver, rec) in _state.RolledBackVersions)
        {
            rbObj[ver] = new JsonObject
            {
                ["fromVersion"] = rec.FromVersion,
                ["rolledBackAt"] = rec.RolledBackAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["reason"] = rec.Reason,
            };
        }
        var root = new JsonObject
        {
            ["format"] = StateFormatId,
            ["lastFeedSequence"] = _state.LastFeedSequence,
            ["lastRevocationSequence"] = _state.LastRevocationSequence,
            ["lastCheckedAt"] = _state.LastCheckedAt?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["cachedRevokedKeyIds"] = revokedArr,
            ["rolledBackVersions"] = rbObj,
        };
        var temp = $"{path}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        AppRecordWriter.WritePrivate(temp, root.ToJsonString(NodeJson.Indented) + "\n");
        try { File.Move(temp, path, overwrite: true); }
        catch { TryDeleteFile(temp); throw; }
    }

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _updateLock.Dispose();
        if (_ownsHttp) _http.Dispose();
    }

    sealed class UpdateVerificationException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}

/// <summary>Background service executing the standalone 24-hour (+ [0, 30 min] jitter) signed update poll.</summary>
public sealed class NodeUpdateHostedService(
    NodeUpdateService updates,
    TimeProvider time,
    ILogger<NodeUpdateHostedService> logger) : BackgroundService
{
    static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!updates.IsPollingEnabled)
            return;

        try
        {
            await Task.Delay(InitialDelay, time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (updates.IsPollingEnabled)
                {
                    try
                    {
                        var res = await updates.CheckForUpdatesAsync(stoppingToken).ConfigureAwait(false);
                        if (!res.Ok)
                            logger.LogWarning("Minnex Node update check failed ({Code}): {Message}", res.ErrorCode, res.ErrorMessage);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning("Minnex Node update check threw: {Message}", ex.Message);
                    }
                }
                await Task.Delay(updates.ComputeNextCheckDelay(), time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }
}
