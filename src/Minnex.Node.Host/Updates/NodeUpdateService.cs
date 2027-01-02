using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
    string? FeedUrl = null,
    string? RevocationsUrl = null,
    string? TimestampUrl = null)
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

        var feedUrl = ParseOptionalHttpUrl(obj, "feedUrl", sourcePath);
        var revocationsUrl = ParseOptionalHttpUrl(obj, "revocationsUrl", sourcePath);
        var timestampUrl = ParseOptionalHttpUrl(obj, "timestampUrl", sourcePath);

        return new NodeUpdateSettings(enabled, channel, offlineOnly, feedUrl, revocationsUrl, timestampUrl);
    }

    static string? ParseOptionalHttpUrl(JsonObject obj, string propName, string sourcePath)
    {
        if (obj[propName] is not { } node || node.GetValueKind() == JsonValueKind.Null)
            return null;
        if (node.GetValueKind() != JsonValueKind.String)
            throw new NodeSettingsException($"{sourcePath}: \"updates.{propName}\" must be a string.");
        var raw = node.GetValue<string>().Trim();
        if (raw.Length == 0) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new NodeSettingsException($"{sourcePath}: \"updates.{propName}\" must be a valid http or https URI.");
        return raw;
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
        if (!string.IsNullOrEmpty(RevocationsUrl)) obj["revocationsUrl"] = RevocationsUrl;
        if (!string.IsNullOrEmpty(TimestampUrl)) obj["timestampUrl"] = TimestampUrl;
        return obj;
    }
}

/// <summary>Persisted active security pause state surviving rollback, reboot, offline mode, and failed refreshes.</summary>
public sealed record ActiveSecurityPauseRecord(
    string RequiredVersion,
    string? AdvisoryId,
    string Scope,
    DateTimeOffset DetectedAt);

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
    string? MigrationSnapshotDir = null,
    string? TransactionId = null);

/// <summary>Injectable post-swap restart/health verifier reserved for isolated unit tests.</summary>
public interface IUpdateRestartVerifier
{
    Task<bool> RestartAndVerifyHealthAsync(string installDir, string prevDir, string targetVersion, TimeSpan healthTimeout, CancellationToken ct);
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
    MigrationFsOps? MigrationFsOps = null,
    string? RevocationsUrl = null,
    string? TimestampUrl = null,
    bool ExternalServiceManager = false,
    IReadOnlyList<string>? SupervisorLaunchArgs = null,
    TimeSpan? DrainWaitTimeout = null)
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
/// Manages standalone 24-hour signed update feed polling with TUF-style timestamp freshness,
/// pinned revocation ledger enforcement, immediate revocation persistence, anti-equivocation,
/// persisted security pause hydration, <c>/v1/status</c> update forwarding, and authenticated
/// <c>POST /node/v1/admin/update</c> handoff to <see cref="NodeUpgradeSupervisor"/>.
/// </summary>
public sealed class NodeUpdateService : IDisposable
{
    public const string StateFileName = "node-updates.json";
    public const string StateFormatId = "minnex.node.updates/1";
    public const int MaxCheckedRedirects = 5;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan JitterMax = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan HealthVerifyTimeout = TimeSpan.FromSeconds(15);

    static readonly HashSet<string> CanonicalTargetRids = new(
        ["win-x64", "win-arm64", "osx-arm64", "osx-x64", "linux-x64", "linux-arm64"],
        StringComparer.Ordinal);

    static readonly HashSet<string> TrustedArtifactRedirectHosts = new(
        ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"],
        StringComparer.OrdinalIgnoreCase);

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
    readonly INodeUpgradeSupervisorLauncher? _supervisorLauncher;
    readonly Func<NodeUpdateCapabilities> _capabilitiesProvider;
    readonly Lock _gate = new();
    readonly SemaphoreSlim _updateLock = new(1, 1);

    PersistedUpdateState _state;
    NodeUpdateStatusView? _currentStatus;
    PeerListenerPauseState? _pauseState;

    sealed class PersistedUpdateState
    {
        public int LastFeedSequence { get; set; }
        public string? LastFeedSha256 { get; set; }
        public int LastRevocationSequence { get; set; }
        public string? LastRevocationSha256 { get; set; }
        public int LastTimestampSequence { get; set; }
        public string? LastTimestampSha256 { get; set; }
        public DateTimeOffset? LastCheckedAt { get; set; }
        public bool InitialCheckSent { get; set; }
        public HashSet<string> CachedRevokedKeyIds { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, RolledBackVersionRecord> RolledBackVersions { get; set; } = new(StringComparer.Ordinal);
        public ActiveSecurityPauseRecord? ActiveSecurityPause { get; set; }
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
        Func<NodeUpdateCapabilities>? capabilitiesProvider = null,
        INodeUpgradeSupervisorLauncher? supervisorLauncher = null)
    {
        _paths = paths;
        _settings = settings;
        _drain = drain;
        _tracker = tracker;
        _env = environment ?? NodeUpdateEnvironment.DetectDefault();
        _time = time ?? TimeProvider.System;
        _random01 = random01 ?? (() => RandomNumberGenerator.GetInt32(0, int.MaxValue) / (double)int.MaxValue);
        _restartVerifier = restartVerifier;
        _supervisorLauncher = supervisorLauncher;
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
            // Disable unchecked automatic redirects; SendWithCheckedRedirectsAsync validates every hop.
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }

        _state = LoadPersistedState(_paths.State);
        HydratePersistedSecurityPause();
    }

    public NodeUpdateEnvironment EnvironmentInfo => _env;

    public string UserAgent =>
        $"Minnex.Node/{_env.InstalledVersion} ({_env.TargetRid}; {(_env.IsStandalone ? "standalone" : "carried")})";

    /// <summary>Canonical bounded target identifier (<c>&lt;rid&gt;:standalone</c>) sent on initial update origin requests.</summary>
    public string TelemetryTarget =>
        $"{(CanonicalTargetRids.Contains(_env.TargetRid) ? _env.TargetRid : NodeUpdateEnvironment.DetectRid())}:standalone";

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

    public ActiveSecurityPauseRecord? ActiveSecurityPause
    {
        get { lock (_gate) return _state.ActiveSecurityPause; }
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
    /// Resolves the pinned revocation ledger URL strictly from local configuration or the compiled
    /// trust default, NEVER from untrusted remote feed JSON.
    /// </summary>
    public string ResolveRevocationsUrl()
    {
        lock (_settings.Gate)
        {
            if (!string.IsNullOrWhiteSpace(_settings.Updates.RevocationsUrl))
                return _settings.Updates.RevocationsUrl!;
        }
        if (!string.IsNullOrWhiteSpace(_env.RevocationsUrl))
            return _env.RevocationsUrl!;

        var feedUrl = ResolveFeedUrl();
        if (string.Equals(feedUrl, UpdateTrustAnchors.DefaultNodeFeedUrl, StringComparison.OrdinalIgnoreCase))
            return UpdateTrustAnchors.DefaultRevocationsUrl;

        return DerivePinnedUrlFromFeed(feedUrl, isRevocations: true);
    }

    /// <summary>
    /// Resolves the pinned signed timestamp URL strictly from local configuration or the compiled
    /// trust default, NEVER from untrusted remote feed JSON.
    /// </summary>
    public string ResolveTimestampUrl()
    {
        lock (_settings.Gate)
        {
            if (!string.IsNullOrWhiteSpace(_settings.Updates.TimestampUrl))
                return _settings.Updates.TimestampUrl!;
        }
        if (!string.IsNullOrWhiteSpace(_env.TimestampUrl))
            return _env.TimestampUrl!;

        var feedUrl = ResolveFeedUrl();
        if (string.Equals(feedUrl, UpdateTrustAnchors.DefaultNodeFeedUrl, StringComparison.OrdinalIgnoreCase))
            return UpdateTrustAnchors.DefaultNodeTimestampUrl;

        return DerivePinnedUrlFromFeed(feedUrl, isRevocations: false);
    }

    static string DerivePinnedUrlFromFeed(string feedUrl, bool isRevocations)
    {
        if (!Uri.TryCreate(feedUrl, UriKind.Absolute, out var feedUri))
            return isRevocations ? UpdateTrustAnchors.DefaultRevocationsUrl : UpdateTrustAnchors.DefaultNodeTimestampUrl;

        var builder = new UriBuilder(feedUri) { Query = "", Fragment = "" };
        var path = builder.Path;
        if (isRevocations)
        {
            const string nodeFeedSuffix = "/node/minnex-update.json";
            if (path.EndsWith(nodeFeedSuffix, StringComparison.Ordinal))
            {
                builder.Path = path[..^nodeFeedSuffix.Length] + "/revocations.json";
            }
            else
            {
                var lastSlash = path.LastIndexOf('/');
                builder.Path = (lastSlash >= 0 ? path[..(lastSlash + 1)] : "/") + "revocations.json";
            }
        }
        else
        {
            var lastSlash = path.LastIndexOf('/');
            builder.Path = (lastSlash >= 0 ? path[..(lastSlash + 1)] : "/") + "timestamp.json";
        }
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Executes the fail-closed online update check:
    /// 1. Fetches and verifies pinned <c>revocations.json</c> (with anti-equivocation) and IMMEDIATELY persists
    ///    discovered revocations before verifying timestamp or feed.
    /// 2. Fetches and verifies pinned <c>timestamp.json</c> against trusted wall-clock <c>now</c>, binding
    ///    <c>revocations.json</c> raw size, SHA-256, and sequence.
    /// 3. Fetches <c>minnex-update.json</c>, binds raw size and SHA-256 to <c>timestamp.Feed</c>, verifies
    ///    signatures, purpose separation, wall-clock validity, and anti-equivocation.
    /// 4. Resolves the update plan and maintains persisted <c>ActiveSecurityPause</c>.
    /// </summary>
    public async Task<(bool Ok, NodeUpdateStatusView? Status, ResolvedUpdatePlan? Plan, string? ErrorCode, string? ErrorMessage)> CheckForUpdatesAsync(
        CancellationToken ct = default)
    {
        if (!IsPollingEnabled && !IsCheckAllowedBySettings())
            return (false, CurrentStatus, null, "updates_disabled", "Update checks are disabled.");

        var feedUrl = ResolveFeedUrl();
        var revocationsUrl = ResolveRevocationsUrl();
        var timestampUrl = ResolveTimestampUrl();
        if (!IsAllowedFeedUri(feedUrl))
            return (false, CurrentStatus, null, "invalid_feed_url", "Update feed URL must use HTTPS.");
        if (!IsAllowedFeedUri(revocationsUrl))
            return (false, CurrentStatus, null, "invalid_revocations_url", "Revocations URL must use HTTPS.");
        if (!IsAllowedFeedUri(timestampUrl))
            return (false, CurrentStatus, null, "invalid_timestamp_url", "Timestamp URL must use HTTPS.");

        var checkedAt = _time.GetUtcNow();
        var fetched = await FetchAndVerifyBundleAsync(feedUrl, revocationsUrl, timestampUrl, checkedAt, ct).ConfigureAwait(false);
        if (!fetched.Ok || fetched.Feed is null || fetched.Timestamp is null)
            return (false, CurrentStatus, null, fetched.Code, fetched.Reason);

        var feed = fetched.Feed;
        var timestamp = fetched.Timestamp;
        var channel = GetConfiguredChannel();
        var offlineOnly = IsOfflineOnly();

        int previousFeedSequence;
        Dictionary<string, RolledBackVersionRecord> rolledBackSnapshot;
        lock (_gate)
        {
            previousFeedSequence = _state.LastFeedSequence;
            if (feed.FeedSequence >= _state.LastFeedSequence)
            {
                _state.LastFeedSequence = feed.FeedSequence;
                _state.LastFeedSha256 = fetched.FeedSha256;
            }
            if (timestamp.TimestampSequence >= _state.LastTimestampSequence)
            {
                _state.LastTimestampSequence = timestamp.TimestampSequence;
                _state.LastTimestampSha256 = fetched.TimestampSha256;
            }
            _state.LastCheckedAt = checkedAt;
            _state.InitialCheckSent = true;
            rolledBackSnapshot = new Dictionary<string, RolledBackVersionRecord>(_state.RolledBackVersions, StringComparer.Ordinal);
            SavePersistedStateLocked();
        }

        var plan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
            InstalledVersion: _env.InstalledVersion,
            Channel: channel,
            TargetRid: _env.TargetRid,
            InstallKind: _env.InstallKind,
            Capabilities: _capabilitiesProvider(),
            RolledBackVersions: rolledBackSnapshot,
            OfflineOnly: offlineOnly,
            PackageName: _env.PackageName));

        NodeUpdateStatusView status;
        lock (_gate)
        {
            UpdateSecurityPauseLocked(plan, feed.FeedSequence > previousFeedSequence, checkedAt);
            SavePersistedStateLocked();
            status = BuildStatusViewLocked(plan, checkedAt);
            _currentStatus = status;
        }

        return (true, status, plan, null, null);
    }

    /// <summary>
    /// Executes an authenticated <c>POST /node/v1/admin/update</c> request.
    /// Trusts ZERO client URLs: fetches and dual-verifies pinned revocations + timestamp + feed,
    /// verifies artifact SHA-256 and size, drains active work, creates a pre-update data snapshot when
    /// migration/schema increases apply, durably writes <c>pending-node-upgrade.json</c> before any
    /// directory rename, and hands off to the independent external <see cref="NodeUpgradeSupervisor"/>.
    /// </summary>
    public async Task<RemoteUpdateResult> ApplyRemoteUpdateAsync(
        string? requestedTargetVersion,
        CancellationToken ct = default,
        Guid? callerOperationId = null)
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
            using var coordinatorLease = _drain.AcquireHandoverCoordinator(out var coordinatorOpId);
            var excludedOps = callerOperationId is { } callerId
                ? new[] { coordinatorOpId, callerId }
                : new[] { coordinatorOpId };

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
            var txId = NodeUpgradeSupervisor.NewTransactionId();
            var stagingRoot = Path.Combine(_paths.State, "update-staging", $"v{plan.TargetVersion}-{txId}");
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

            var payloadSourceDir = ResolveExtractedPayloadRoot(extractDir);

            // 2. Temporarily pause new work admission on BOTH private and gateway listeners and wait for
            //    all non-excluded active work (jobs, queue waiters, streams, writers) to finish BEFORE
            //    snapshotting and staging — WITHOUT releasing SingleInstanceLock or arming DrainWatcher yet,
            //    so any drain timeout or preflight/snapshot/staging error (503/507/409/500) leaves the live Node healthy!
            using var workPause = _drain.PauseNewWork();
            var drainTimeout = _env.DrainWaitTimeout ?? TimeSpan.FromSeconds(10);
            var drainWait = await _drain.Work.WaitForDrainAsync(drainTimeout, excludedOps, ct).ConfigureAwait(false);
            if (!drainWait.Drained)
            {
                TryDeleteDirectory(stagingRoot);
                return new RemoteUpdateResult(
                    503,
                    "failed",
                    "drain_timeout",
                    $"Timed out waiting for {drainWait.RemainingCount} active work item(s) ({string.Join(", ", drainWait.ActiveKinds)}) to finish before updating.",
                    _env.InstalledVersion,
                    plan.TargetVersion,
                    CanSelfUpdate: true,
                    InstallKind: _env.InstallKind,
                    Drained: false);
            }

            // 2b. When category == "migration" (or migration metadata / schema increase is present),
            //     snapshot ~/Minnex/Node (or MINNEX_HOME/Node) via Minnex.Storage.MigrationSnapshot.
            var contract = (_env.StorageContract ?? NodeMigrationHook.LoadEmbeddedContract()).Validate();
            var fromSchemaVersion = NodeMigrationHook.ReadRecordedSchemaState(_paths.State, _paths.Data, contract).SchemaVersion;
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
                        contract,
                        _env.MigrationFsOps,
                        () => _time.GetUtcNow(),
                        ct).ConfigureAwait(false);
                    migrationSnapshotDir = snap.SnapshotDir;
                }
                catch (MigrationInsufficientDiskSpaceException ex)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(507, "failed", ex.Code, ex.Message,
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: false);
                }
                catch (MigrationLockBusyException ex)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(409, "busy", ex.Code, ex.Message,
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: false);
                }
                catch (Exception ex) when (ex is IOException or StorageContractException or MigrationSnapshotCorruptException or UnauthorizedAccessException)
                {
                    TryDeleteDirectory(stagingRoot);
                    return new RemoteUpdateResult(500, "failed", "migration_snapshot_failed",
                        $"Could not create pre-migration snapshot of {_paths.Data}: {ex.Message}",
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: false);
                }
            }

            // 3. Stage verified payload in <installDir>.staging-<txid> and durably write pending-node-upgrade.json
            //    BEFORE any directory rename!
            var installDir = _env.InstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var prevDir = installDir + ".prev";
            var stagedSibling = installDir + $".staging-{txId}";
            var supervisorDir = Path.Combine(_paths.State, $"{NodeUpgradeSupervisor.SupervisorDirPrefix}{txId}");

            PendingNodeUpgradeJournal upgradeJournal;
            try
            {
                if (Directory.Exists(stagedSibling)) TryDeleteDirectory(stagedSibling);
                CopyDirectoryNoLinks(payloadSourceDir, stagedSibling);
                TryDeleteDirectory(stagingRoot);

                var now = _time.GetUtcNow();
                upgradeJournal = new PendingNodeUpgradeJournal(
                    Format: PendingNodeUpgradeJournal.FormatId,
                    TransactionId: txId,
                    FromVersion: _env.InstalledVersion,
                    TargetVersion: plan.TargetVersion!,
                    OldPid: Environment.ProcessId,
                    InstallDir: installDir,
                    PrevDir: prevDir,
                    StagedDir: stagedSibling,
                    MigrationSnapshotDir: migrationSnapshotDir,
                    Phase: PendingNodeUpgradeJournal.PhaseStaged,
                    BaseStartupTimeoutSeconds: (int)HealthVerifyTimeout.TotalSeconds,
                    MigrationEstimatedSeconds: plan.MigrationMeta?.EstimatedDurationSeconds ?? 0,
                    StartedAt: now,
                    UpdatedAt: now,
                    AppsDir: _paths.Apps,
                    DataDir: _paths.Data,
                    LogsDir: _paths.Logs,
                    CacheDir: _paths.Cache,
                    FromSchemaVersion: fromSchemaVersion,
                    ExternalServiceManager: _env.ExternalServiceManager,
                    LaunchArgs: _env.SupervisorLaunchArgs,
                    SupervisorDir: supervisorDir);
                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDeleteDirectory(stagingRoot);
                TryDeleteDirectory(stagedSibling);
                return new RemoteUpdateResult(500, "failed", "staging_failed",
                    $"Could not stage verified Minnex Node update payload: {ex.Message}",
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind,
                    Drained: false, MigrationSnapshotDir: migrationSnapshotDir, TransactionId: txId);
            }

            // 4a. Production path: hand off to the independent external NodeUpgradeSupervisor process
            //     (surviving oldPid exit, owning directory swap, new PID/version verification, and
            //     coordinated binary + data recovery).
            if (_restartVerifier is null)
            {
                if (_supervisorLauncher is null)
                {
                    TryDeleteDirectory(stagedSibling);
                    PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                    {
                        Phase = PendingNodeUpgradeJournal.PhaseFailed,
                        FailureReason = "No upgrade supervisor launcher is registered.",
                        UpdatedAt = _time.GetUtcNow(),
                    });
                    return new RemoteUpdateResult(500, "failed", "supervisor_unavailable",
                        "No independent upgrade supervisor launcher is registered on this Minnex Node.",
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind,
                        Drained: false, MigrationSnapshotDir: migrationSnapshotDir, TransactionId: txId);
                }

                try
                {
                    // Spawn supervisor; once spawned, the supervisor exclusively owns all subsequent
                    // updates to pending-node-upgrade.json (avoiding concurrent replace/lock races).
                    _ = await _supervisorLauncher.LaunchSupervisorAndStopHostAsync(
                        _paths, upgradeJournal, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    TryDeleteDirectory(stagedSibling);
                    TryDeleteDirectory(supervisorDir);
                    PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                    {
                        Phase = PendingNodeUpgradeJournal.PhaseFailed,
                        FailureReason = $"Could not launch upgrade supervisor: {ex.Message}",
                        UpdatedAt = _time.GetUtcNow(),
                    });
                    return new RemoteUpdateResult(500, "failed", "supervisor_launch_failed",
                        $"Could not launch independent upgrade supervisor: {ex.Message}",
                        _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind,
                        Drained: false, MigrationSnapshotDir: migrationSnapshotDir, TransactionId: txId);
                }

                // Commit terminal drain ONLY after supervisor spawn succeeded so SingleInstanceLock
                // is released and DrainWatcher can cleanly stop the host once this 202 finishes.
                _drain.Start(callerOperationId ?? coordinatorOpId);

                return new RemoteUpdateResult(202, "updating",
                    Message: $"Verified and staged Minnex Node {plan.TargetVersion}; handed off to external upgrade supervisor ({txId}).",
                    InstalledVersion: _env.InstalledVersion,
                    TargetVersion: plan.TargetVersion,
                    CanSelfUpdate: true,
                    InstallKind: _env.InstallKind,
                    PrevBackupPath: prevDir,
                    Drained: true,
                    Swapped: false,
                    MigrationSnapshotDir: migrationSnapshotDir,
                    TransactionId: txId);
            }

            // 4b. Isolated unit-test stub path (explicit IUpdateRestartVerifier injected):
            //     still writes pending-node-upgrade.json before swapping and coordinates data restore on failure.
            _drain.Start(callerOperationId ?? coordinatorOpId);
            var swapped = false;
            try
            {
                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseSwappingOldToPrev,
                    UpdatedAt = _time.GetUtcNow(),
                });
                if (Directory.Exists(prevDir))
                    TryDeleteDirectory(prevDir);

                if (Directory.Exists(installDir))
                    Directory.Move(installDir, prevDir);

                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall,
                    UpdatedAt = _time.GetUtcNow(),
                });
                Directory.Move(stagedSibling, installDir);
                swapped = true;

                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseVerifying,
                    UpdatedAt = _time.GetUtcNow(),
                });
            }
            catch (Exception ex)
            {
                if (!Directory.Exists(installDir) && Directory.Exists(prevDir))
                {
                    try { Directory.Move(prevDir, installDir); } catch (IOException) { }
                }
                TryDeleteDirectory(stagedSibling);
                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseFailed,
                    FailureReason = $"Could not swap update into place: {ex.Message}",
                    UpdatedAt = _time.GetUtcNow(),
                });
                return new RemoteUpdateResult(500, "failed", "swap_failed",
                    $"Could not swap update into place: {ex.Message}",
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind, Drained: true,
                    MigrationSnapshotDir: migrationSnapshotDir, TransactionId: txId);
            }

            var healthy = await _restartVerifier.RestartAndVerifyHealthAsync(
                installDir, prevDir, plan.TargetVersion!, HealthVerifyTimeout, ct).ConfigureAwait(false);

            if (!healthy && swapped && Directory.Exists(prevDir))
            {
                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseRollingBack,
                    FailureReason = "Post-update /health verification failed within 15 seconds.",
                    UpdatedAt = _time.GetUtcNow(),
                });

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

                if (!string.IsNullOrEmpty(migrationSnapshotDir) && Directory.Exists(migrationSnapshotDir))
                {
                    _ = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
                    {
                        DataDir = _paths.Data,
                        SnapshotDir = migrationSnapshotDir,
                        Contract = contract,
                        StateDir = _paths.State,
                        LogsDir = _paths.Logs,
                        FsOps = _env.MigrationFsOps,
                    }, ct).ConfigureAwait(false);
                    NodeMigrationHook.WriteSchemaState(_paths.State, fromSchemaVersion, _env.InstalledVersion, _time.GetUtcNow(), _env.MigrationFsOps);
                }

                // Preserve ActiveSecurityPause while recording RolledBackVersions!
                lock (_gate)
                {
                    _state.RolledBackVersions[plan.TargetVersion!] = new RolledBackVersionRecord(
                        _env.InstalledVersion, _time.GetUtcNow(), "Post-update /health verification failed within 15 seconds.");
                    SavePersistedStateLocked();
                }

                PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
                {
                    Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
                    FailureReason = "Post-update /health verification failed within 15 seconds.",
                    UpdatedAt = _time.GetUtcNow(),
                });

                return new RemoteUpdateResult(500, "rolled_back", "update_health_failed",
                    $"Update {plan.TargetVersion} failed post-swap health verification; restored previous version {_env.InstalledVersion} from .prev.",
                    _env.InstalledVersion, plan.TargetVersion, true, _env.InstallKind,
                    PrevBackupPath: prevDir, Drained: true, Swapped: true, RolledBack: true,
                    MigrationSnapshotDir: migrationSnapshotDir, TransactionId: txId);
            }

            PendingNodeUpgradeJournal.Write(_paths.State, upgradeJournal with
            {
                Phase = PendingNodeUpgradeJournal.PhaseCommitted,
                UpdatedAt = _time.GetUtcNow(),
            });

            return new RemoteUpdateResult(202, "updating",
                Message: $"Verified and staged Minnex Node {plan.TargetVersion}; previous version retained at {prevDir}.",
                InstalledVersion: _env.InstalledVersion,
                TargetVersion: plan.TargetVersion,
                CanSelfUpdate: true,
                InstallKind: _env.InstallKind,
                PrevBackupPath: prevDir,
                Drained: true,
                Swapped: true,
                MigrationSnapshotDir: migrationSnapshotDir,
                TransactionId: txId);
        }
        finally
        {
            _updateLock.Release();
        }
    }

    sealed record VerifiedOnlineBundle(
        bool Ok,
        UpdateFeedDocument? Feed,
        UpdateTimestampDocument? Timestamp,
        string? FeedSha256,
        string? TimestampSha256,
        string? Code,
        string? Reason);

    async Task<VerifiedOnlineBundle> FetchAndVerifyBundleAsync(
        string feedUrl,
        string revocationsUrl,
        string timestampUrl,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // Step 1: Fetch pinned revocations.json raw bytes -> VerifyRevocationList -> anti-equivocation ->
        //         IMMEDIATELY persist LastRevocationSequence, LastRevocationSha256, and CachedRevokedKeyIds
        //         BEFORE fetching or verifying timestamp.json or minnex-update.json!
        var revFetch = await FetchBytesCheckedAsync(revocationsUrl, "revocations_fetch_failed", ct).ConfigureAwait(false);
        if (!revFetch.Ok || revFetch.Bytes is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, revFetch.Code, revFetch.Reason);

        var revBytes = revFetch.Bytes;
        var revSha256 = Convert.ToHexStringLower(SHA256.HashData(revBytes));
        var revJson = Encoding.UTF8.GetString(revBytes);

        int minRevSeq;
        string? lastRevSha256;
        lock (_gate)
        {
            minRevSeq = _state.LastRevocationSequence;
            lastRevSha256 = _state.LastRevocationSha256;
        }

        var revRes = UpdateFeedVerifier.VerifyRevocationList(
            revJson,
            _env.TrustAnchors,
            minSequence: minRevSeq,
            pqcBackend: _env.PqcBackend,
            now: now);
        if (!revRes.Ok || revRes.Value is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, revRes.Code, revRes.Reason);

        var revocations = revRes.Value;
        if (revocations.Sequence == minRevSeq
            && lastRevSha256 is not null
            && !string.Equals(revSha256, lastRevSha256, StringComparison.Ordinal))
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "revocation_equivocation",
                $"Conflicting revocation ledger content detected at sequence {revocations.Sequence}.");
        }

        // Persist newly verified revocations IMMEDIATELY so revocations survive even if timestamp or feed is rejected!
        HashSet<string> cachedRevoked;
        int minTsSeq;
        string? lastTsSha256;
        int minFeedSeq;
        string? lastFeedSha256;
        lock (_gate)
        {
            if (revocations.Sequence >= _state.LastRevocationSequence)
            {
                _state.LastRevocationSequence = revocations.Sequence;
                _state.LastRevocationSha256 = revSha256;
            }
            foreach (var entry in revocations.RevokedKeys)
                _state.CachedRevokedKeyIds.Add(entry.KeyId);
            SavePersistedStateLocked();

            cachedRevoked = new HashSet<string>(_state.CachedRevokedKeyIds, StringComparer.Ordinal);
            minTsSeq = _state.LastTimestampSequence;
            lastTsSha256 = _state.LastTimestampSha256;
            minFeedSeq = _state.LastFeedSequence;
            lastFeedSha256 = _state.LastFeedSha256;
        }

        // Step 2: Fetch pinned timestamp.json raw bytes -> VerifyUpdateTimestamp -> anti-equivocation ->
        //         verify revocations.json raw sizeBytes, sha256, and sequence match timestamp.Revocations!
        var tsFetch = await FetchBytesCheckedAsync(timestampUrl, "timestamp_fetch_failed", ct).ConfigureAwait(false);
        if (!tsFetch.Ok || tsFetch.Bytes is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, tsFetch.Code, tsFetch.Reason);

        var tsBytes = tsFetch.Bytes;
        var tsSha256 = Convert.ToHexStringLower(SHA256.HashData(tsBytes));
        var tsJson = Encoding.UTF8.GetString(tsBytes);

        var tsRes = UpdateFeedVerifier.VerifyUpdateTimestamp(tsJson, new VerifyTimestampOptions(
            ExpectedApp: "node",
            TrustAnchors: _env.TrustAnchors,
            RevokedKeyIds: cachedRevoked,
            MinTimestampSequence: minTsSeq,
            Now: now,
            PqcBackend: _env.PqcBackend));
        if (!tsRes.Ok || tsRes.Value is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, tsRes.Code, tsRes.Reason);

        var timestamp = tsRes.Value;
        if (timestamp.TimestampSequence == minTsSeq
            && lastTsSha256 is not null
            && !string.Equals(tsSha256, lastTsSha256, StringComparison.Ordinal))
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_equivocation",
                $"Conflicting timestamp content detected at sequence {timestamp.TimestampSequence}.");
        }

        if (revBytes.LongLength != timestamp.Revocations.SizeBytes)
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_revocations_size_mismatch",
                $"Revocation ledger size {revBytes.LongLength} does not match signed timestamp descriptor ({timestamp.Revocations.SizeBytes}).");
        }
        if (!string.Equals(revSha256, timestamp.Revocations.Sha256, StringComparison.Ordinal))
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_revocations_digest_mismatch",
                "Revocation ledger SHA-256 does not match the signed update timestamp.");
        }
        if (revocations.Sequence != timestamp.Revocations.Sequence)
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_revocations_sequence_mismatch",
                $"Revocation ledger sequence {revocations.Sequence} does not match signed timestamp ({timestamp.Revocations.Sequence}).");
        }

        // Step 3: Fetch minnex-update.json raw bytes -> bind sizeBytes & sha256 to timestamp.Feed ->
        //         VerifyFeed against now & cachedRevoked -> verify feedSequence & anti-equivocation!
        bool initialCheckSent;
        lock (_gate)
            initialCheckSent = _state.InitialCheckSent;

        var feedFetch = await FetchBytesCheckedAsync(
            feedUrl,
            "feed_fetch_failed",
            ct,
            initialRequestHeaders: BuildInitialFeedCheckHeaders(initialCheckSent)).ConfigureAwait(false);
        if (!feedFetch.Ok || feedFetch.Bytes is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, feedFetch.Code, feedFetch.Reason);

        var feedBytes = feedFetch.Bytes;
        var feedSha256 = Convert.ToHexStringLower(SHA256.HashData(feedBytes));

        if (feedBytes.LongLength != timestamp.Feed.SizeBytes)
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_feed_size_mismatch",
                $"Update feed size {feedBytes.LongLength} does not match signed timestamp descriptor ({timestamp.Feed.SizeBytes}).");
        }
        if (!string.Equals(feedSha256, timestamp.Feed.Sha256, StringComparison.Ordinal))
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_feed_digest_mismatch",
                "Update feed SHA-256 does not match the signed update timestamp.");
        }

        var feedJson = Encoding.UTF8.GetString(feedBytes);
        var feedRes = UpdateFeedVerifier.VerifyFeed(feedJson, new VerifyFeedOptions(
            ExpectedApp: "node",
            TrustAnchors: _env.TrustAnchors,
            RevocationsJson: null,
            CachedRevokedKeyIds: cachedRevoked,
            MinFeedSequence: minFeedSeq,
            MinRevocationSequence: null,
            PqcBackend: _env.PqcBackend,
            Now: now));
        if (!feedRes.Ok || feedRes.Value is null)
            return new VerifiedOnlineBundle(false, null, null, null, null, feedRes.Code, feedRes.Reason);

        var feed = feedRes.Value.Feed;
        if (feed.FeedSequence != timestamp.Feed.Sequence)
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "timestamp_feed_sequence_mismatch",
                $"Update feed sequence {feed.FeedSequence} does not match signed timestamp ({timestamp.Feed.Sequence}).");
        }
        if (feed.FeedSequence == minFeedSeq
            && lastFeedSha256 is not null
            && !string.Equals(feedSha256, lastFeedSha256, StringComparison.Ordinal))
        {
            return new VerifiedOnlineBundle(false, null, null, null, null,
                "feed_equivocation",
                $"Conflicting update feed content detected at sequence {feed.FeedSequence}.");
        }

        return new VerifiedOnlineBundle(true, feed, timestamp, feedSha256, tsSha256, null, null);
    }

    async Task<(bool Ok, byte[]? Bytes, string? Code, string? Reason)> FetchBytesCheckedAsync(
        string initialUrl,
        string fetchFailedCode,
        CancellationToken ct,
        IReadOnlyList<(string Name, string Value)>? initialRequestHeaders = null)
    {
        try
        {
            using var resp = await SendWithCheckedRedirectsAsync(
                initialUrl,
                HttpCompletionOption.ResponseContentRead,
                ct,
                initialRequestHeaders: initialRequestHeaders,
                allowTrustedArtifactRedirectHosts: false).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, fetchFailedCode, $"Request to {initialUrl} returned HTTP {(int)resp.StatusCode}.");
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return (true, bytes, null, null);
        }
        catch (UpdateVerificationException ex)
        {
            return (false, null, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return (false, null, fetchFailedCode, $"Request to {initialUrl} failed: {ex.Message}");
        }
    }

    async Task<HttpResponseMessage> SendWithCheckedRedirectsAsync(
        string initialUrl,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        IReadOnlyList<(string Name, string Value)>? initialRequestHeaders = null,
        bool allowTrustedArtifactRedirectHosts = false)
    {
        if (!IsAllowedFeedUri(initialUrl) || !Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri))
            throw new UpdateVerificationException("invalid_feed_url", "Request URI violates update transport policy.");

        var pinnedUri = currentUri;

        for (var hops = 0; hops <= MaxCheckedRedirects; hops++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (hops == 0 && initialRequestHeaders is not null)
            {
                foreach (var (headerName, headerValue) in initialRequestHeaders)
                    req.Headers.TryAddWithoutValidation(headerName, headerValue);
            }
            var resp = await _http.SendAsync(req, completionOption, ct).ConfigureAwait(false);

            if (!IsRedirectStatus(resp.StatusCode))
                return resp;

            var location = resp.Headers.Location;
            resp.Dispose();

            if (hops >= MaxCheckedRedirects)
                throw new UpdateVerificationException("too_many_redirects", $"Exceeded maximum of {MaxCheckedRedirects} redirects.");
            if (location is null)
                throw new UpdateVerificationException("invalid_redirect", "Redirect response is missing a Location header.");

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

            if (string.Equals(currentUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(nextUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateVerificationException("redirect_protocol_downgrade",
                    "Refusing HTTPS to HTTP downgrade during update redirect.");
            }

            if (!IsAllowedFeedUri(nextUri.AbsoluteUri))
            {
                throw new UpdateVerificationException("invalid_redirect_url",
                    "Redirect target violates update transport policy.");
            }

            if (!IsAllowedRedirectTarget(pinnedUri, nextUri, allowTrustedArtifactRedirectHosts))
            {
                throw new UpdateVerificationException("redirect_cross_host",
                    $"Refusing cross-host redirect from \"{pinnedUri.Host}\" to \"{nextUri.Host}\".");
            }

            currentUri = nextUri;
        }

        throw new UpdateVerificationException("too_many_redirects", $"Exceeded maximum of {MaxCheckedRedirects} redirects.");
    }

    bool IsAllowedRedirectTarget(Uri pinnedUri, Uri nextUri, bool allowTrustedArtifactRedirectHosts)
    {
        if (!string.IsNullOrEmpty(nextUri.UserInfo))
            return false;
        if (string.Equals(nextUri.Host, pinnedUri.Host, StringComparison.OrdinalIgnoreCase)
            && nextUri.Port == pinnedUri.Port)
        {
            return true;
        }
        if (!allowTrustedArtifactRedirectHosts)
            return false;
        if (string.Equals(nextUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            && nextUri.IsDefaultPort
            && TrustedArtifactRedirectHosts.Contains(nextUri.Host))
        {
            return true;
        }
        return _env.AllowLoopbackHttpFeed && pinnedUri.IsLoopback && nextUri.IsLoopback;
    }

    IReadOnlyList<(string Name, string Value)>? BuildInitialFeedCheckHeaders(bool initialCheckSent)
    {
        if (!_env.IsStandalone || !SemVer.TryParse(_env.InstalledVersion, out _))
            return null;
        return
        [
            ("x-minnex-version", _env.InstalledVersion),
            ("x-minnex-target", TelemetryTarget),
            ("x-minnex-initial", initialCheckSent ? "0" : "1"),
        ];
    }

    IReadOnlyList<(string Name, string Value)>? BuildInitialArtifactDownloadHeaders(string artifactUrl)
    {
        if (!_env.IsStandalone || !SemVer.TryParse(_env.InstalledVersion, out _))
            return null;
        if (!IsPinnedUpdateOriginUri(artifactUrl))
            return null;
        return
        [
            ("x-minnex-from-version", _env.InstalledVersion),
            ("x-minnex-target", TelemetryTarget),
        ];
    }

    bool IsPinnedUpdateOriginUri(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var targetUri))
            return false;
        if (Uri.TryCreate(ResolveFeedUrl(), UriKind.Absolute, out var feedUri)
            && string.Equals(targetUri.Scheme, feedUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(targetUri.Host, feedUri.Host, StringComparison.OrdinalIgnoreCase)
            && targetUri.Port == feedUri.Port)
        {
            return true;
        }
        return string.Equals(targetUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            && string.Equals(targetUri.Host, "minnex.app", StringComparison.OrdinalIgnoreCase)
            && targetUri.IsDefaultPort;
    }

    static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    async Task DownloadArtifactAndVerifyAsync(FeedArtifactEntry artifact, string destPath, CancellationToken ct)
    {
        using var resp = await SendWithCheckedRedirectsAsync(
            artifact.Url,
            HttpCompletionOption.ResponseHeadersRead,
            ct,
            initialRequestHeaders: BuildInitialArtifactDownloadHeaders(artifact.Url),
            allowTrustedArtifactRedirectHosts: true).ConfigureAwait(false);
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

    void HydratePersistedSecurityPause()
    {
        lock (_gate)
        {
            if (_state.ActiveSecurityPause is not { } pause)
                return;
            if (!SemVer.TryParse(_env.InstalledVersion, out _) || !SemVer.TryParse(pause.RequiredVersion, out _))
                return;

            if (SemVer.Compare(_env.InstalledVersion, pause.RequiredVersion) < 0)
            {
                _pauseState = new PeerListenerPauseState(
                    pause.RequiredVersion,
                    pause.AdvisoryId,
                    $"Peer access is paused until Minnex Node is updated to {pause.RequiredVersion}.");
            }
            else
            {
                _state.ActiveSecurityPause = null;
                _pauseState = null;
                SavePersistedStateLocked();
            }
        }
    }

    void UpdateSecurityPauseLocked(ResolvedUpdatePlan plan, bool isNewerVerifiedFeed, DateTimeOffset checkedAt)
    {
        if (plan.PausePeerListenerUntilUpdated)
        {
            var requiredVersion = plan.SecurityRequiredVersion ?? plan.TargetVersion;
            if (!string.IsNullOrEmpty(requiredVersion)
                && SemVer.TryParse(_env.InstalledVersion, out _)
                && SemVer.TryParse(requiredVersion, out _)
                && SemVer.Compare(_env.InstalledVersion, requiredVersion) < 0)
            {
                var existing = _state.ActiveSecurityPause;
                var effectiveReq = existing is not null
                    && SemVer.TryParse(existing.RequiredVersion, out _)
                    && SemVer.Compare(existing.RequiredVersion, requiredVersion) > 0
                        ? existing.RequiredVersion
                        : requiredVersion;
                var detectedAt = existing is not null
                    && string.Equals(existing.RequiredVersion, effectiveReq, StringComparison.Ordinal)
                    && string.Equals(existing.AdvisoryId, plan.AdvisoryId, StringComparison.Ordinal)
                        ? existing.DetectedAt
                        : checkedAt;

                _state.ActiveSecurityPause = new ActiveSecurityPauseRecord(
                    effectiveReq,
                    plan.AdvisoryId ?? existing?.AdvisoryId,
                    plan.SecurityScope ?? existing?.Scope ?? "node",
                    detectedAt);
                _pauseState = new PeerListenerPauseState(
                    effectiveReq,
                    _state.ActiveSecurityPause.AdvisoryId,
                    $"Peer access is paused until Minnex Node is updated to {effectiveReq}.");
                return;
            }
        }

        // Never clear an active security pause on rollback suppression or offline mode.
        if (plan.Action is "offline_disabled" or "suppressed_rolled_back")
            return;

        if (_state.ActiveSecurityPause is { } persisted)
        {
            var installedSatisfies = SemVer.TryParse(_env.InstalledVersion, out _)
                && SemVer.TryParse(persisted.RequiredVersion, out _)
                && SemVer.Compare(_env.InstalledVersion, persisted.RequiredVersion) >= 0;

            if (installedSatisfies || isNewerVerifiedFeed)
            {
                _state.ActiveSecurityPause = null;
                _pauseState = null;
            }
        }
    }

    NodeUpdateStatusView BuildStatusViewLocked(ResolvedUpdatePlan plan, DateTimeOffset checkedAt) => new(
        AvailableVersion: plan.Action == "update_available" ? plan.TargetVersion : null,
        InstalledVersion: _env.InstalledVersion,
        Category: plan.Action == "update_available" ? plan.EffectiveCategory : null,
        Summary: plan.Action == "update_available" ? plan.Summary : null,
        Scope: plan.Action == "update_available" ? plan.SecurityScope : (_state.ActiveSecurityPause?.Scope ?? plan.SecurityScope),
        AdvisoryId: plan.Action == "update_available" ? plan.AdvisoryId : (_pauseState?.AdvisoryId ?? plan.AdvisoryId),
        PausePeerListenerUntilUpdated: plan.PausePeerListenerUntilUpdated || _pauseState is not null,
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

    /// <summary>
    /// Durably records a rolled-back target version in <c>node-updates.json</c> from an out-of-process
    /// supervisor while preserving <c>ActiveSecurityPause</c>, monotonic sequences, and cached revocations.
    /// </summary>
    public static void RecordRolledBackVersion(
        string stateDir,
        string targetVersion,
        string fromVersion,
        string reason,
        DateTimeOffset rolledBackAt)
    {
        var state = LoadPersistedState(stateDir);
        state.RolledBackVersions[targetVersion] = new RolledBackVersionRecord(fromVersion, rolledBackAt, reason);
        SavePersistedState(stateDir, state);
    }

    static PersistedUpdateState LoadPersistedState(string stateDir)
    {
        var path = Path.Combine(stateDir, StateFileName);
        if (!File.Exists(path)) return new PersistedUpdateState();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new PersistedUpdateState();
            var state = new PersistedUpdateState();
            if (root.TryGetProperty("lastFeedSequence", out var fs) && fs.TryGetInt32(out var fsVal) && fsVal >= 0)
                state.LastFeedSequence = fsVal;
            if (root.TryGetProperty("lastFeedSha256", out var fsha) && fsha.ValueKind == JsonValueKind.String)
                state.LastFeedSha256 = fsha.GetString();
            if (root.TryGetProperty("lastRevocationSequence", out var rs) && rs.TryGetInt32(out var rsVal) && rsVal >= 0)
                state.LastRevocationSequence = rsVal;
            if (root.TryGetProperty("lastRevocationSha256", out var rsha) && rsha.ValueKind == JsonValueKind.String)
                state.LastRevocationSha256 = rsha.GetString();
            if (root.TryGetProperty("lastTimestampSequence", out var ts) && ts.TryGetInt32(out var tsVal) && tsVal >= 0)
                state.LastTimestampSequence = tsVal;
            if (root.TryGetProperty("lastTimestampSha256", out var tsha) && tsha.ValueKind == JsonValueKind.String)
                state.LastTimestampSha256 = tsha.GetString();
            if (root.TryGetProperty("lastCheckedAt", out var lc) && lc.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lc.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                state.LastCheckedAt = dto;
            if (root.TryGetProperty("initialCheckSent", out var ics) && ics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                state.InitialCheckSent = ics.GetBoolean();
            else if (state.LastCheckedAt is not null || state.LastFeedSequence > 0)
                state.InitialCheckSent = true;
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
                    if (from is not null && reason is not null
                        && DateTimeOffset.TryParse(atStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                    {
                        state.RolledBackVersions[prop.Name] = new RolledBackVersionRecord(from, at, reason);
                    }
                }
            }
            if (root.TryGetProperty("activeSecurityPause", out var asp) && asp.ValueKind == JsonValueKind.Object)
            {
                var reqVer = asp.TryGetProperty("requiredVersion", out var rvEl) && rvEl.ValueKind == JsonValueKind.String ? rvEl.GetString() : null;
                var advId = asp.TryGetProperty("advisoryId", out var advEl) && advEl.ValueKind == JsonValueKind.String ? advEl.GetString() : null;
                var scope = asp.TryGetProperty("scope", out var scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : "node";
                var detStr = asp.TryGetProperty("detectedAt", out var detEl) && detEl.ValueKind == JsonValueKind.String ? detEl.GetString() : null;
                if (reqVer is not null && SemVer.TryParse(reqVer, out _)
                    && DateTimeOffset.TryParse(detStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var detectedAt))
                {
                    state.ActiveSecurityPause = new ActiveSecurityPauseRecord(reqVer, advId, scope ?? "node", detectedAt);
                }
            }
            return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new PersistedUpdateState();
        }
    }

    void SavePersistedStateLocked() => SavePersistedState(_paths.State, _state);

    static void SavePersistedState(string stateDir, PersistedUpdateState state)
    {
        Directory.CreateDirectory(stateDir);
        var path = Path.Combine(stateDir, StateFileName);
        var revokedArr = new JsonArray();
        foreach (var k in state.CachedRevokedKeyIds.Order(StringComparer.Ordinal))
            revokedArr.Add(k);
        var rbObj = new JsonObject();
        foreach (var (ver, rec) in state.RolledBackVersions)
        {
            rbObj[ver] = new JsonObject
            {
                ["fromVersion"] = rec.FromVersion,
                ["rolledBackAt"] = rec.RolledBackAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["reason"] = rec.Reason,
            };
        }
        var root = new JsonObject
        {
            ["format"] = StateFormatId,
            ["lastFeedSequence"] = state.LastFeedSequence,
            ["lastFeedSha256"] = state.LastFeedSha256,
            ["lastRevocationSequence"] = state.LastRevocationSequence,
            ["lastRevocationSha256"] = state.LastRevocationSha256,
            ["lastTimestampSequence"] = state.LastTimestampSequence,
            ["lastTimestampSha256"] = state.LastTimestampSha256,
            ["lastCheckedAt"] = state.LastCheckedAt?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["initialCheckSent"] = state.InitialCheckSent,
            ["cachedRevokedKeyIds"] = revokedArr,
            ["rolledBackVersions"] = rbObj,
        };
        if (state.ActiveSecurityPause is { } pause)
        {
            root["activeSecurityPause"] = new JsonObject
            {
                ["requiredVersion"] = pause.RequiredVersion,
                ["advisoryId"] = pause.AdvisoryId,
                ["scope"] = pause.Scope,
                ["detectedAt"] = pause.DetectedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            };
        }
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
