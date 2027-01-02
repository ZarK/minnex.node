using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Dashboard;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Updates;

/// <summary>
/// Persisted upgrade transaction journal (<c>paths.state/pending-node-upgrade.json</c>,
/// format <c>minnex.node.pending-upgrade/1</c>) written durably BEFORE the first directory rename.
/// </summary>
public sealed record PendingNodeUpgradeJournal(
    string Format,
    string TransactionId,
    string FromVersion,
    string TargetVersion,
    int OldPid,
    string InstallDir,
    string PrevDir,
    string StagedDir,
    string? MigrationSnapshotDir,
    string Phase,
    int BaseStartupTimeoutSeconds,
    int MigrationEstimatedSeconds,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    int? SupervisorPid = null,
    string? AppsDir = null,
    string? DataDir = null,
    string? LogsDir = null,
    string? CacheDir = null,
    int? FromSchemaVersion = null,
    int? NewPid = null,
    bool ExternalServiceManager = false,
    IReadOnlyList<string>? LaunchArgs = null,
    string? SupervisorDir = null,
    int ShutdownTimeoutSeconds = 30,
    string? FailureReason = null)
{
    public const string FileName = "pending-node-upgrade.json";
    public const string FormatId = "minnex.node.pending-upgrade/1";

    public const string PhaseStaged = "staged";
    public const string PhaseSwappingOldToPrev = "swapping_old_to_prev";
    public const string PhaseSwappingStagedToInstall = "swapping_staged_to_install";
    public const string PhaseSwapped = "swapped";
    public const string PhaseVerifying = "verifying";
    public const string PhaseRollingBack = "rolling_back";
    public const string PhaseCommitted = "committed";
    public const string PhaseRolledBack = "rolled_back";
    public const string PhaseFailed = "failed";

    public static string PathIn(string stateDir) => Path.Combine(stateDir, FileName);

    public bool IsTerminal => Phase is PhaseCommitted or PhaseRolledBack or PhaseFailed;

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["transactionId"] = TransactionId,
            ["fromVersion"] = FromVersion,
            ["targetVersion"] = TargetVersion,
            ["oldPid"] = OldPid,
            ["installDir"] = InstallDir,
            ["prevDir"] = PrevDir,
            ["stagedDir"] = StagedDir,
            ["migrationSnapshotDir"] = MigrationSnapshotDir,
            ["phase"] = Phase,
            ["baseStartupTimeoutSeconds"] = BaseStartupTimeoutSeconds,
            ["migrationEstimatedSeconds"] = MigrationEstimatedSeconds,
            ["startedAt"] = StartedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["updatedAt"] = UpdatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        };

        if (SupervisorPid is { } spid) obj["supervisorPid"] = spid;
        if (!string.IsNullOrEmpty(AppsDir)) obj["appsDir"] = AppsDir;
        if (!string.IsNullOrEmpty(DataDir)) obj["dataDir"] = DataDir;
        if (!string.IsNullOrEmpty(LogsDir)) obj["logsDir"] = LogsDir;
        if (!string.IsNullOrEmpty(CacheDir)) obj["cacheDir"] = CacheDir;
        if (FromSchemaVersion is { } fsv) obj["fromSchemaVersion"] = fsv;
        if (NewPid is { } npid) obj["newPid"] = npid;
        if (ExternalServiceManager) obj["externalServiceManager"] = true;
        if (LaunchArgs is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var arg in LaunchArgs) arr.Add(arg);
            obj["launchArgs"] = arr;
        }
        if (!string.IsNullOrEmpty(SupervisorDir)) obj["supervisorDir"] = SupervisorDir;
        if (ShutdownTimeoutSeconds != 30) obj["shutdownTimeoutSeconds"] = ShutdownTimeoutSeconds;
        if (!string.IsNullOrEmpty(FailureReason)) obj["failureReason"] = FailureReason;

        return obj;
    }

    public static void Write(string stateDir, PendingNodeUpgradeJournal journal)
    {
        Directory.CreateDirectory(stateDir);
        DurableFileIO.WriteJsonAtomic(PathIn(stateDir), journal.ToJson());
    }

    static readonly int[] ReadRetryBackoffMs = [5, 10, 20, 35, 50];

    public static PendingNodeUpgradeJournal? Read(string stateDir)
    {
        var path = PathIn(stateDir);
        if (!File.Exists(path)) return null;

        string text;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                text = File.ReadAllText(path);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (attempt < ReadRetryBackoffMs.Length && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(ReadRetryBackoffMs[attempt]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            string? Str(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? OptInt(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            bool OptBool(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            var format = Str("format");
            if (format != FormatId) return null;
            var txId = Str("transactionId");
            var fromVersion = Str("fromVersion");
            var targetVersion = Str("targetVersion");
            var oldPid = OptInt("oldPid");
            var installDir = Str("installDir");
            var prevDir = Str("prevDir");
            var stagedDir = Str("stagedDir");
            var phase = Str("phase");
            var baseTimeout = OptInt("baseStartupTimeoutSeconds") ?? 15;
            var migEst = OptInt("migrationEstimatedSeconds") ?? 0;
            var startedStr = Str("startedAt");
            var updatedStr = Str("updatedAt");
            if (txId is null || fromVersion is null || targetVersion is null || oldPid is null
                || installDir is null || prevDir is null || stagedDir is null || phase is null
                || !DateTimeOffset.TryParse(startedStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt)
                || !DateTimeOffset.TryParse(updatedStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updatedAt))
            {
                return null;
            }

            List<string>? launchArgs = null;
            if (r.TryGetProperty("launchArgs", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                launchArgs = [];
                foreach (var item in argsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        launchArgs.Add(item.GetString()!);
                }
            }

            return new PendingNodeUpgradeJournal(
                Format: format,
                TransactionId: txId,
                FromVersion: fromVersion,
                TargetVersion: targetVersion,
                OldPid: oldPid.Value,
                InstallDir: installDir,
                PrevDir: prevDir,
                StagedDir: stagedDir,
                MigrationSnapshotDir: Str("migrationSnapshotDir"),
                Phase: phase,
                BaseStartupTimeoutSeconds: baseTimeout,
                MigrationEstimatedSeconds: migEst,
                StartedAt: startedAt,
                UpdatedAt: updatedAt,
                SupervisorPid: OptInt("supervisorPid"),
                AppsDir: Str("appsDir"),
                DataDir: Str("dataDir"),
                LogsDir: Str("logsDir"),
                CacheDir: Str("cacheDir"),
                FromSchemaVersion: OptInt("fromSchemaVersion"),
                NewPid: OptInt("newPid"),
                ExternalServiceManager: OptBool("externalServiceManager"),
                LaunchArgs: launchArgs,
                SupervisorDir: Str("supervisorDir"),
                ShutdownTimeoutSeconds: OptInt("shutdownTimeoutSeconds") ?? 30,
                FailureReason: Str("failureReason"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>Result of running <see cref="NodeUpgradeSupervisor.RunAsync"/>.</summary>
public sealed record UpgradeSupervisorResult(
    string Outcome,
    PendingNodeUpgradeJournal? Journal,
    int? VerifiedPid = null,
    string? VerifiedVersion = null,
    string? FailureReason = null);

/// <summary>Spawns the independent external upgrade supervisor process and triggers graceful shutdown of the old host.</summary>
public interface INodeUpgradeSupervisorLauncher
{
    Task<int?> LaunchSupervisorAndStopHostAsync(
        NodePaths paths,
        PendingNodeUpgradeJournal journal,
        CancellationToken ct);
}

/// <summary>
/// Production <see cref="INodeUpgradeSupervisorLauncher"/>: stages a copy of the <c>minnex-node</c> runtime
/// outside <c>installDir</c> (in <c>&lt;state&gt;/upgrade-supervisor-&lt;txid&gt;/</c> so Windows holds zero file
/// locks on <c>installDir</c>), launches <c>minnex-node supervise-upgrade</c> as a detached OS process that
/// survives <c>oldPid</c>, and requests graceful host shutdown.
/// </summary>
public sealed class ProcessNodeUpgradeSupervisorLauncher(IHostApplicationLifetime lifetime) : INodeUpgradeSupervisorLauncher
{
    public Task<int?> LaunchSupervisorAndStopHostAsync(
        NodePaths paths,
        PendingNodeUpgradeJournal journal,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var supervisorDir = journal.SupervisorDir
            ?? Path.Combine(paths.State, $"{NodeUpgradeSupervisor.SupervisorDirPrefix}{journal.TransactionId}");

        var (launchFile, prefixArgs) = NodeUpgradeSupervisor.StageSupervisorRuntime(supervisorDir);
        var args = new List<string>(prefixArgs)
        {
            "supervise-upgrade",
            "--state", paths.State,
            "--data", paths.Data,
            "--tx", journal.TransactionId,
            "--apps", paths.Apps,
            "--logs", paths.Logs,
            "--cache", paths.Cache,
        };
        if (journal.ExternalServiceManager)
            args.Add("--external-service-manager");

        var pid = NodeUpgradeSupervisor.SpawnDetachedProcess(launchFile, args, workingDirectory: supervisorDir, extraEnv: null);

        // Trigger graceful shutdown after the supervisor has started so _drain.Start() completes and
        // Kestrel flushes 202 Accepted cleanly before terminating oldPid for the supervisor's Step A wait.
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(100).ConfigureAwait(false); } catch { }
            try { lifetime.StopApplication(); } catch (ObjectDisposedException) { }
        });

        return Task.FromResult<int?>(pid);
    }
}

/// <summary>
/// Independent external process supervisor (<c>minnex-node supervise-upgrade</c>) owning the entire
/// swap -&gt; launch -&gt; migration-aware health verification -&gt; coordinated binary+data rollback lifecycle
/// outside the exiting old <c>minnex-node</c> process.
/// </summary>
public static class NodeUpgradeSupervisor
{
    public const string SupervisorDirPrefix = "upgrade-supervisor-";

    public const string Usage = """
        Usage: minnex-node supervise-upgrade --state <dir> --data <dir> --tx <id> [options]

        Supervises a staged Minnex Node binary upgrade after the old process exits, verifies
        the new process identity and /v1/status health (extending deadlines during active
        schema migrations), and coordinates atomic binary + data rollback on failure.

        Options:
          --state <dir>                 State directory holding pending-node-upgrade.json.
          --data <dir>                  Node data directory.
          --tx <id>                     Transaction ID matching pending-node-upgrade.json.
          --apps <dir>                  Apps directory holding node.json.
          --logs <dir>                  Logs directory.
          --cache <dir>                 Cache directory.
          --external-service-manager    Expect systemd/launchd/Windows Service to launch Node.
          --help                        Show this help.
        """;

    public static async Task<int> RunCliAsync(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        string? stateDir = null;
        string? dataDir = null;
        string? txId = null;
        string? appsDir = null;
        string? logsDir = null;
        string? cacheDir = null;
        var externalServiceManager = false;

        for (var i = 0; i < args.Length; i++)
        {
            string Val() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            try
            {
                switch (args[i])
                {
                    case "--help" or "-h":
                        stdout.WriteLine(Usage);
                        return 0;
                    case "--state": stateDir = Val(); break;
                    case "--data": dataDir = Val(); break;
                    case "--tx": txId = Val(); break;
                    case "--apps": appsDir = Val(); break;
                    case "--logs": logsDir = Val(); break;
                    case "--cache": cacheDir = Val(); break;
                    case "--external-service-manager": externalServiceManager = true; break;
                    default:
                        stderr.WriteLine($"Unknown argument: {args[i]}");
                        stderr.WriteLine(Usage);
                        return 2;
                }
            }
            catch (ArgumentException e)
            {
                stderr.WriteLine(e.Message);
                return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(stateDir) || string.IsNullOrWhiteSpace(dataDir) || string.IsNullOrWhiteSpace(txId))
        {
            stderr.WriteLine("--state, --data, and --tx are required.");
            stderr.WriteLine(Usage);
            return 2;
        }

        var result = await RunAsync(
            stateDir,
            dataDir,
            txId,
            appsDir: appsDir,
            logsDir: logsDir,
            cacheDir: cacheDir,
            externalServiceManagerOverride: externalServiceManager ? true : null,
            log: msg => stderr.WriteLine($"[supervise-upgrade] {msg}")).ConfigureAwait(false);

        return result.Outcome == PendingNodeUpgradeJournal.PhaseCommitted ? 0 : 1;
    }

    public static async Task<UpgradeSupervisorResult> RunAsync(
        string stateDir,
        string dataDir,
        string transactionId,
        string? appsDir = null,
        string? logsDir = null,
        string? cacheDir = null,
        bool? externalServiceManagerOverride = null,
        StorageContract? contractOverride = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var journal = PendingNodeUpgradeJournal.Read(stateDir);
        if (journal is null)
            return new UpgradeSupervisorResult(PendingNodeUpgradeJournal.PhaseFailed, null, FailureReason: "pending-node-upgrade.json is missing or invalid.");
        if (!string.Equals(journal.TransactionId, transactionId, StringComparison.Ordinal))
            return new UpgradeSupervisorResult(PendingNodeUpgradeJournal.PhaseFailed, journal, FailureReason: $"Transaction ID mismatch (expected {transactionId}, found {journal.TransactionId}).");
        if (journal.IsTerminal)
            return new UpgradeSupervisorResult(journal.Phase, journal, VerifiedPid: journal.NewPid, FailureReason: journal.FailureReason);

        var resolvedAppsDir = appsDir ?? journal.AppsDir ?? NodePaths.Resolve(dataDir).Apps;
        var resolvedLogsDir = logsDir ?? journal.LogsDir ?? NodePaths.Resolve(dataDir).Logs;
        var resolvedCacheDir = cacheDir ?? journal.CacheDir ?? NodePaths.Resolve(dataDir).Cache;
        var externalMgr = externalServiceManagerOverride ?? journal.ExternalServiceManager;

        void Persist(PendingNodeUpgradeJournal next)
        {
            journal = next with { UpdatedAt = DateTimeOffset.UtcNow };
            PendingNodeUpgradeJournal.Write(stateDir, journal);
        }

        Persist(journal with
        {
            SupervisorPid = Environment.ProcessId,
            AppsDir = resolvedAppsDir,
            DataDir = dataDir,
            LogsDir = resolvedLogsDir,
            CacheDir = resolvedCacheDir,
            ExternalServiceManager = externalMgr,
        });

        // If a prior supervisor crashed mid-rollback (PhaseRollingBack), resume rollback directly
        // without re-entering swap/verification or re-executing the broken replacement binary!
        if (journal.Phase == PendingNodeUpgradeJournal.PhaseRollingBack)
        {
            log?.Invoke($"Resuming interrupted coordinated rollback for {journal.TargetVersion} -> {journal.FromVersion}...");
            return await ExecuteCoordinatedRollbackAsync(
                stateDir,
                dataDir,
                resolvedAppsDir,
                journal,
                failedChild: null,
                observedFailedPid: journal.NewPid,
                failureReason: journal.FailureReason ?? "Resuming interrupted rollback.",
                externalMgr,
                contractOverride,
                Persist,
                log,
                ct).ConfigureAwait(false);
        }

        // Step A: Wait for oldPid to terminate cleanly BEFORE touching directories or probing health,
        // so an old process still answering /health or /v1/status can NEVER satisfy the new version check!
        if (journal.OldPid > 0 && journal.OldPid != Environment.ProcessId)
        {
            log?.Invoke($"Waiting for old Minnex Node process {journal.OldPid} to exit...");
            var exited = await WaitForProcessExitAsync(
                journal.OldPid,
                TimeSpan.FromSeconds(Math.Max(1, journal.ShutdownTimeoutSeconds)),
                ct).ConfigureAwait(false);
            if (!exited)
            {
                var reason = $"Old Minnex Node process {journal.OldPid} did not exit within {journal.ShutdownTimeoutSeconds}s.";
                log?.Invoke(reason);
                if (journal.Phase == PendingNodeUpgradeJournal.PhaseStaged)
                {
                    TryDeleteDirectory(journal.StagedDir);
                    Persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseFailed, FailureReason = reason });
                    return new UpgradeSupervisorResult(PendingNodeUpgradeJournal.PhaseFailed, journal, FailureReason: reason);
                }
            }
        }

        // Step B: Execute or resume the directory swap (installDir -> prevDir, stagedDir -> installDir),
        // persisting phase transitions so a crash between renames converges deterministically.
        try
        {
            ExecuteOrResumeSwap(journal, Persist);
            journal = PendingNodeUpgradeJournal.Read(stateDir) ?? journal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var reason = $"Directory swap failed: {ex.Message}";
            log?.Invoke(reason);
            RestorePrevDirectoryBestEffort(journal.InstallDir, journal.PrevDir);
            TryDeleteDirectory(journal.StagedDir);
            Persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseFailed, FailureReason = reason });
            return new UpgradeSupervisorResult(PendingNodeUpgradeJournal.PhaseFailed, journal, FailureReason: reason);
        }

        // Step C & D: Launch the replacement binary (unless externally managed) and monitor BOTH child
        // exit code AND apps/node.json (running.pid != oldPid, version == targetVersion) AND authenticated
        // local /v1/status with a migration-progress-aware deadline!
        Persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseVerifying });

        Process? childProc = null;
        string? verificationFailure = null;
        int? observedNewPid = null;

        try
        {
            if (!externalMgr)
            {
                childProc = StartInstalledNode(journal.InstallDir, dataDir, resolvedAppsDir, journal.LaunchArgs, out var launchErr);
                if (childProc is null)
                {
                    verificationFailure = launchErr ?? $"Could not launch replacement binary in {journal.InstallDir}.";
                }
                else
                {
                    Persist(journal with { NewPid = childProc.Id });
                }
            }

            if (verificationFailure is null)
            {
                var verify = await VerifyReplacementWithMigrationAwarenessAsync(
                    stateDir,
                    resolvedAppsDir,
                    journal,
                    childProc,
                    log,
                    ct).ConfigureAwait(false);

                observedNewPid = verify.ObservedPid;
                if (verify.Ok)
                {
                    TryDeleteDirectory(journal.StagedDir);
                    Persist(journal with
                    {
                        Phase = PendingNodeUpgradeJournal.PhaseCommitted,
                        NewPid = verify.ObservedPid ?? childProc?.Id,
                        FailureReason = null,
                    });
                    log?.Invoke($"Committed Minnex Node upgrade {journal.FromVersion} -> {journal.TargetVersion} (pid {journal.NewPid}).");
                    return new UpgradeSupervisorResult(
                        PendingNodeUpgradeJournal.PhaseCommitted,
                        journal,
                        VerifiedPid: journal.NewPid,
                        VerifiedVersion: journal.TargetVersion);
                }

                verificationFailure = verify.FailureReason ?? "Replacement binary failed startup verification.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            verificationFailure = $"Upgrade verification threw {ex.GetType().Name}: {ex.Message}";
        }

        // Step E: Coordinated Binary + Data Recovery on Failure!
        log?.Invoke($"Upgrade {journal.TargetVersion} failed verification ({verificationFailure}); starting coordinated rollback...");
        var rollback = await ExecuteCoordinatedRollbackAsync(
            stateDir,
            dataDir,
            resolvedAppsDir,
            journal,
            childProc,
            observedNewPid,
            verificationFailure!,
            externalMgr,
            contractOverride,
            Persist,
            log,
            ct).ConfigureAwait(false);

        return rollback;
    }

    /// <summary>
    /// Step F: Boot-time convergence executed in <c>Program.cs</c> (<c>ServeAsync</c>) after acquiring
    /// <see cref="SingleInstanceLock"/> if <c>pending-node-upgrade.json</c> was interrupted mid-rename
    /// with no live supervisor PID.
    /// </summary>
    public static async Task ConvergeInterruptedUpgradeOnBootAsync(
        NodePaths paths,
        string currentVersion,
        StorageContract? contractOverride = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var journal = PendingNodeUpgradeJournal.Read(paths.State);
        if (journal is null)
        {
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
            return;
        }

        if (journal.IsTerminal)
        {
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
            return;
        }

        // If a supervisor process is actively alive, let it finish its transaction untouched.
        if (journal.SupervisorPid is { } spid
            && spid > 0
            && spid != Environment.ProcessId
            && MinnexStorage.ProcessCanHaveWritten(spid, journal.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)))
        {
            return;
        }

        log?.Invoke($"Converging interrupted node upgrade transaction {journal.TransactionId} (phase: {journal.Phase}).");

        void Persist(PendingNodeUpgradeJournal next)
        {
            journal = next with { UpdatedAt = DateTimeOffset.UtcNow };
            PendingNodeUpgradeJournal.Write(paths.State, journal);
        }

        if (journal.Phase == PendingNodeUpgradeJournal.PhaseStaged)
        {
            TryDeleteDirectory(journal.StagedDir);
            Persist(journal with
            {
                Phase = PendingNodeUpgradeJournal.PhaseFailed,
                FailureReason = "Upgrade supervisor exited before directory swap.",
            });
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
            return;
        }

        if (journal.Phase == PendingNodeUpgradeJournal.PhaseSwappingOldToPrev)
        {
            // During PhaseSwappingOldToPrev, stagedDir has not been moved into installDir yet:
            // if installDir still exists it is still fromVersion; if missing, restore prevDir -> installDir.
            RestorePrevDirectoryBestEffort(journal.InstallDir, journal.PrevDir);
            TryDeleteDirectory(journal.StagedDir);
            await RestoreMatchingDataSnapshotIfPresentAsync(
                paths.State,
                paths.Data,
                journal,
                "Interrupted mid-upgrade swap converged on boot.",
                contractOverride,
                log,
                ct).ConfigureAwait(false);

            NodeUpdateService.RecordRolledBackVersion(
                paths.State,
                journal.TargetVersion,
                journal.FromVersion,
                "Interrupted mid-upgrade swap converged on boot.",
                DateTimeOffset.UtcNow);

            Persist(journal with
            {
                Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
                FailureReason = "Interrupted mid-upgrade swap converged on boot.",
            });
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
            return;
        }

        if (journal.Phase is PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall
            or PendingNodeUpgradeJournal.PhaseRollingBack)
        {
            // prevDir holds fromVersion while installDir (if present) may hold broken targetVersion:
            // atomically move broken installDir -> .failed, restore prevDir -> installDir, delete .failed.
            RestorePrevOverInstallDir(journal.InstallDir, journal.PrevDir);
            TryDeleteDirectory(journal.StagedDir);
            await RestoreMatchingDataSnapshotIfPresentAsync(
                paths.State,
                paths.Data,
                journal,
                "Interrupted upgrade rollback converged on boot.",
                contractOverride,
                log,
                ct).ConfigureAwait(false);

            NodeUpdateService.RecordRolledBackVersion(
                paths.State,
                journal.TargetVersion,
                journal.FromVersion,
                "Interrupted upgrade rollback converged on boot.",
                DateTimeOffset.UtcNow);

            Persist(journal with
            {
                Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
                FailureReason = "Interrupted upgrade rollback converged on boot.",
            });
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
            return;
        }

        if (journal.Phase is PendingNodeUpgradeJournal.PhaseSwapped or PendingNodeUpgradeJournal.PhaseVerifying)
        {
            if (string.Equals(currentVersion, journal.TargetVersion, StringComparison.Ordinal))
            {
                // Do NOT mark PhaseCommitted here: Program.cs must run startup migrations, load settings,
                // and verify Kestrel startup first, then call CommitPendingUpgradeAfterHealthyBoot (or
                // RollbackInterruptedUpgradeOnBootFailureAsync if any startup step fails).
                return;
            }

            // Booted a non-target version (e.g. restored fromVersion) while journal was stuck in swapped/verifying:
            // ensure broken targetVersion is replaced by prevDir if prevDir still exists, then restore data.
            RestorePrevOverInstallDir(journal.InstallDir, journal.PrevDir);
            TryDeleteDirectory(journal.StagedDir);
            await RestoreMatchingDataSnapshotIfPresentAsync(
                paths.State,
                paths.Data,
                journal,
                "Booted previous version after interrupted upgrade verification.",
                contractOverride,
                log,
                ct).ConfigureAwait(false);
            NodeUpdateService.RecordRolledBackVersion(
                paths.State,
                journal.TargetVersion,
                journal.FromVersion,
                "Booted previous version after interrupted upgrade verification.",
                DateTimeOffset.UtcNow);
            Persist(journal with
            {
                Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
                FailureReason = "Booted previous version after interrupted upgrade verification.",
            });
            CleanupStaleSupervisorDirs(paths.State, keepDir: null);
        }
    }

    /// <summary>
    /// Commits an interrupted <c>swapped</c>/<c>verifying</c> upgrade transaction ONLY AFTER startup migration,
    /// settings load, and Kestrel listener startup have succeeded (and no live supervisor owns the transaction).
    /// </summary>
    public static void CommitPendingUpgradeAfterHealthyBoot(
        NodePaths paths,
        string currentVersion,
        Action<string>? log = null)
    {
        var journal = PendingNodeUpgradeJournal.Read(paths.State);
        if (journal is null || journal.IsTerminal) return;
        if (journal.Phase is not (PendingNodeUpgradeJournal.PhaseSwapped or PendingNodeUpgradeJournal.PhaseVerifying))
            return;
        if (!string.Equals(currentVersion, journal.TargetVersion, StringComparison.Ordinal))
            return;
        if (journal.SupervisorPid is { } spid
            && spid > 0
            && spid != Environment.ProcessId
            && MinnexStorage.ProcessCanHaveWritten(spid, journal.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)))
        {
            return;
        }

        log?.Invoke($"Committing interrupted upgrade {journal.TransactionId} ({journal.FromVersion} -> {journal.TargetVersion}) after healthy boot.");
        TryDeleteDirectory(journal.StagedDir);
        PendingNodeUpgradeJournal.Write(paths.State, journal with
        {
            Phase = PendingNodeUpgradeJournal.PhaseCommitted,
            NewPid = Environment.ProcessId,
            FailureReason = null,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        CleanupStaleSupervisorDirs(paths.State, keepDir: null);
    }

    /// <summary>
    /// Rolls back binary + matching data snapshot when a target version fails startup migration or Kestrel
    /// startup while an interrupted <c>swapped</c>/<c>verifying</c> journal exists with no live supervisor.
    /// </summary>
    public static async Task RollbackInterruptedUpgradeOnBootFailureAsync(
        NodePaths paths,
        string currentVersion,
        string failureReason,
        StorageContract? contractOverride = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var journal = PendingNodeUpgradeJournal.Read(paths.State);
        if (journal is null || journal.IsTerminal) return;
        if (journal.Phase is not (PendingNodeUpgradeJournal.PhaseSwapped or PendingNodeUpgradeJournal.PhaseVerifying))
            return;
        if (!string.Equals(currentVersion, journal.TargetVersion, StringComparison.Ordinal))
            return;
        if (journal.SupervisorPid is { } spid
            && spid > 0
            && spid != Environment.ProcessId
            && MinnexStorage.ProcessCanHaveWritten(spid, journal.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)))
        {
            // Live supervisor owns the coordinated rollback once this process exits non-zero.
            return;
        }

        log?.Invoke($"Rolling back interrupted upgrade {journal.TransactionId} after startup failure: {failureReason}");
        void Persist(PendingNodeUpgradeJournal next)
        {
            journal = next with { UpdatedAt = DateTimeOffset.UtcNow };
            PendingNodeUpgradeJournal.Write(paths.State, journal);
        }

        Persist(journal with
        {
            Phase = PendingNodeUpgradeJournal.PhaseRollingBack,
            FailureReason = failureReason,
        });

        RestorePrevOverInstallDir(journal.InstallDir, journal.PrevDir);
        TryDeleteDirectory(journal.StagedDir);

        await RestoreMatchingDataSnapshotIfPresentAsync(
            paths.State,
            paths.Data,
            journal,
            failureReason,
            contractOverride,
            log,
            ct).ConfigureAwait(false);

        NodeUpdateService.RecordRolledBackVersion(
            paths.State,
            journal.TargetVersion,
            journal.FromVersion,
            failureReason,
            DateTimeOffset.UtcNow);

        Persist(journal with
        {
            Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
            FailureReason = failureReason,
        });
        CleanupStaleSupervisorDirs(paths.State, keepDir: null);
    }

    static void ExecuteOrResumeSwap(PendingNodeUpgradeJournal journal, Action<PendingNodeUpgradeJournal> persist)
    {
        if (journal.Phase == PendingNodeUpgradeJournal.PhaseRollingBack)
            throw new InvalidOperationException("Cannot execute or resume directory swap while upgrade transaction is rolling back.");
        if (journal.Phase is PendingNodeUpgradeJournal.PhaseSwapped or PendingNodeUpgradeJournal.PhaseVerifying)
            return;

        var installExists = Directory.Exists(journal.InstallDir);
        var prevExists = Directory.Exists(journal.PrevDir);
        var stagedExists = Directory.Exists(journal.StagedDir);

        if (journal.Phase == PendingNodeUpgradeJournal.PhaseStaged)
        {
            if (!stagedExists)
                throw new DirectoryNotFoundException($"Staged upgrade directory is missing: {journal.StagedDir}");

            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwappingOldToPrev });
            if (prevExists)
                DeleteDirectoryWithRetry(journal.PrevDir);
            if (installExists)
                MoveDirectoryWithRetry(journal.InstallDir, journal.PrevDir);

            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall });
            MoveDirectoryWithRetry(journal.StagedDir, journal.InstallDir);
            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwapped });
            return;
        }

        if (journal.Phase == PendingNodeUpgradeJournal.PhaseSwappingOldToPrev)
        {
            if (installExists && stagedExists)
            {
                if (prevExists)
                    DeleteDirectoryWithRetry(journal.PrevDir);
                MoveDirectoryWithRetry(journal.InstallDir, journal.PrevDir);
            }

            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall });
            if (!Directory.Exists(journal.InstallDir) && Directory.Exists(journal.StagedDir))
                MoveDirectoryWithRetry(journal.StagedDir, journal.InstallDir);

            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwapped });
            return;
        }

        if (journal.Phase == PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall)
        {
            if (!Directory.Exists(journal.InstallDir) && stagedExists)
                MoveDirectoryWithRetry(journal.StagedDir, journal.InstallDir);
            persist(journal with { Phase = PendingNodeUpgradeJournal.PhaseSwapped });
        }
    }

    sealed record VerificationProbeOutcome(bool Ok, int? ObservedPid, string? FailureReason);

    static async Task<VerificationProbeOutcome> VerifyReplacementWithMigrationAwarenessAsync(
        string stateDir,
        string appsDir,
        PendingNodeUpgradeJournal journal,
        Process? childProc,
        Action<string>? log,
        CancellationToken ct)
    {
        var startUtc = DateTimeOffset.UtcNow;
        var baseTimeout = TimeSpan.FromSeconds(Math.Max(1, journal.BaseStartupTimeoutSeconds));
        var migrationMaxCap = TimeSpan.FromSeconds(Math.Max(journal.MigrationEstimatedSeconds * 3, 120));
        var deadline = startUtc + baseTimeout;
        var absoluteMigrationCeiling = startUtc + migrationMaxCap;
        if (absoluteMigrationCeiling < deadline)
            absoluteMigrationCeiling = deadline;

        string? lastMigrationUpdatedAt = null;
        var migrationProgressSeen = false;
        DateTimeOffset? zeroExitObservedAt = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;

            // 1. Inspect migration-journal.json for active migration progress or explicit rollback!
            MigrationJournal? migJournal = null;
            try
            {
                migJournal = MigrationJournal.Read(MigrationSnapshot.JournalPath(stateDir));
            }
            catch (Exception ex) when (ex is MigrationSchemaException or IOException or UnauthorizedAccessException)
            {
            }

            if (migJournal is not null && IsMigrationForUpgrade(migJournal, journal))
            {
                if (migJournal.Phase == MigrationPhase.RolledBack)
                {
                    return new VerificationProbeOutcome(
                        false,
                        childProc?.Id,
                        $"Replacement binary rolled back migration ({migJournal.FailureReason ?? "migration_rolled_back"}).");
                }

                if (migJournal.Phase is MigrationPhase.Snapshotting
                    or MigrationPhase.SnapshotReady
                    or MigrationPhase.Migrating
                    or MigrationPhase.Verifying)
                {
                    var updatedChanged = !string.Equals(migJournal.UpdatedAt, lastMigrationUpdatedAt, StringComparison.Ordinal);
                    if (updatedChanged)
                    {
                        lastMigrationUpdatedAt = migJournal.UpdatedAt;
                        migrationProgressSeen = true;
                        var extended = now + baseTimeout;
                        if (extended > absoluteMigrationCeiling) extended = absoluteMigrationCeiling;
                        if (extended > deadline)
                        {
                            deadline = extended;
                            log?.Invoke($"Extending startup deadline during active migration phase '{migJournal.Phase.ContractName()}' (updatedAt={migJournal.UpdatedAt}).");
                        }
                    }
                    else if (!migrationProgressSeen && now < absoluteMigrationCeiling)
                    {
                        migrationProgressSeen = true;
                        var initialMigDeadline = startUtc + TimeSpan.FromSeconds(Math.Min(migrationMaxCap.TotalSeconds, Math.Max(baseTimeout.TotalSeconds, journal.MigrationEstimatedSeconds * 3)));
                        if (initialMigDeadline > deadline) deadline = initialMigDeadline;
                    }
                }
            }

            // 2. Check child process exit code!
            if (childProc is not null && childProc.HasExited)
            {
                var exitCode = childProc.ExitCode;
                if (exitCode != 0)
                {
                    return new VerificationProbeOutcome(
                        false,
                        childProc.Id,
                        $"Replacement Minnex Node process exited prematurely with code {exitCode}.");
                }

                // Exit code 0 could occur if a launcher wrapper spawned a background daemon; wait briefly for node.json.
                zeroExitObservedAt ??= now;
            }

            // 3. Probe apps/node.json and authenticated local /v1/status!
            var probe = await ProbeNodeStatusAsync(appsDir, excludedPids: new HashSet<int> { journal.OldPid }, ct).ConfigureAwait(false);
            if (probe.Healthy)
            {
                if (!string.Equals(probe.RecordVersion, journal.TargetVersion, StringComparison.Ordinal)
                    || !string.Equals(probe.StatusVersion, journal.TargetVersion, StringComparison.Ordinal))
                {
                    return new VerificationProbeOutcome(
                        false,
                        probe.Pid,
                        $"Replacement process (pid {probe.Pid}) reported version '{probe.StatusVersion ?? probe.RecordVersion}' instead of expected '{journal.TargetVersion}'.");
                }

                return new VerificationProbeOutcome(true, probe.Pid, null);
            }

            if (zeroExitObservedAt is { } exitedAt && now - exitedAt >= TimeSpan.FromSeconds(2))
            {
                return new VerificationProbeOutcome(
                    false,
                    childProc?.Id,
                    "Replacement Minnex Node process exited with code 0 without serving /v1/status.");
            }

            if (now >= deadline)
            {
                return new VerificationProbeOutcome(
                    false,
                    probe.Pid ?? childProc?.Id,
                    $"Replacement Minnex Node {journal.TargetVersion} did not pass authenticated /v1/status health check before deadline ({(now - startUtc).TotalSeconds:0.0}s).");
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    static bool IsMigrationForUpgrade(MigrationJournal migJournal, PendingNodeUpgradeJournal upgrade) =>
        string.Equals(migJournal.ToVersion, upgrade.TargetVersion, StringComparison.Ordinal);

    static async Task<UpgradeSupervisorResult> ExecuteCoordinatedRollbackAsync(
        string stateDir,
        string dataDir,
        string appsDir,
        PendingNodeUpgradeJournal journal,
        Process? failedChild,
        int? observedFailedPid,
        string failureReason,
        bool externalServiceManager,
        StorageContract? contractOverride,
        Action<PendingNodeUpgradeJournal> persist,
        Action<string>? log,
        CancellationToken ct)
    {
        persist(journal with
        {
            Phase = PendingNodeUpgradeJournal.PhaseRollingBack,
            FailureReason = failureReason,
        });

        // 1. Terminate failed replacement process (if still running) and wait for exit so file locks clear.
        var failedPids = new HashSet<int>();
        if (failedChild is not null)
        {
            failedPids.Add(failedChild.Id);
            await TerminateProcessTreeAsync(failedChild).ConfigureAwait(false);
        }
        if (observedFailedPid is { } fp && fp > 0 && fp != journal.OldPid && fp != Environment.ProcessId)
        {
            failedPids.Add(fp);
            await TerminatePidAsync(fp).ConfigureAwait(false);
        }
        // Also check node.json in case a child spawned a grandchild daemon!
        var currentRecPid = AppRecordReader.RunningPid(Path.Combine(appsDir, $"{NodePaths.AppId}.json"));
        if (currentRecPid is { } recPid && recPid > 0 && recPid != journal.OldPid && recPid != Environment.ProcessId)
        {
            failedPids.Add(recPid);
            await TerminatePidAsync(recPid).ConfigureAwait(false);
        }

        // 2. Restore prevDir -> installDir cleanly (installDir -> installDir.failed, prevDir -> installDir, delete .failed).
        RestorePrevOverInstallDir(journal.InstallDir, journal.PrevDir);
        TryDeleteDirectory(journal.StagedDir);

        // 3. Coordinate matching data restore BEFORE launching restored fromVersion binary!
        await RestoreMatchingDataSnapshotIfPresentAsync(
            stateDir,
            dataDir,
            journal,
            failureReason,
            contractOverride,
            log,
            ct).ConfigureAwait(false);

        // 4. Record RolledBackVersions[targetVersion] in node-updates.json (STRICTLY preserving ActiveSecurityPause!).
        NodeUpdateService.RecordRolledBackVersion(
            stateDir,
            journal.TargetVersion,
            journal.FromVersion,
            failureReason,
            DateTimeOffset.UtcNow);

        persist(journal with
        {
            Phase = PendingNodeUpgradeJournal.PhaseRolledBack,
            FailureReason = failureReason,
        });

        // 5. Launch restored fromVersion binary and verify it reaches healthy /v1/status!
        int? restoredPid = null;
        if (!externalServiceManager)
        {
            var restoredProc = StartInstalledNode(journal.InstallDir, dataDir, appsDir, journal.LaunchArgs, out var restartErr);
            if (restoredProc is null)
            {
                log?.Invoke($"Failed to relaunch restored version {journal.FromVersion}: {restartErr}");
                return new UpgradeSupervisorResult(
                    PendingNodeUpgradeJournal.PhaseRolledBack,
                    journal,
                    VerifiedPid: null,
                    FailureReason: $"{failureReason} (relaunch failed: {restartErr})");
            }

            var excluded = new HashSet<int>(failedPids) { journal.OldPid };
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Max(5, journal.BaseStartupTimeoutSeconds));
            while (DateTimeOffset.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var probe = await ProbeNodeStatusAsync(appsDir, excluded, ct).ConfigureAwait(false);
                if (probe.Healthy && string.Equals(probe.StatusVersion, journal.FromVersion, StringComparison.Ordinal))
                {
                    restoredPid = probe.Pid;
                    log?.Invoke($"Restored Minnex Node {journal.FromVersion} is healthy (pid {restoredPid}).");
                    break;
                }
                if (restoredProc.HasExited && restoredProc.ExitCode != 0)
                {
                    log?.Invoke($"Restored Minnex Node {journal.FromVersion} exited with code {restoredProc.ExitCode}.");
                    break;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }

        return new UpgradeSupervisorResult(
            PendingNodeUpgradeJournal.PhaseRolledBack,
            journal,
            VerifiedPid: restoredPid,
            VerifiedVersion: restoredPid is not null ? journal.FromVersion : null,
            FailureReason: failureReason);
    }

    static async Task RestoreMatchingDataSnapshotIfPresentAsync(
        string stateDir,
        string dataDir,
        PendingNodeUpgradeJournal upgradeJournal,
        string failureReason,
        StorageContract? contractOverride,
        Action<string>? log,
        CancellationToken ct)
    {
        var existingMigJournal = MigrationJournal.Read(MigrationSnapshot.JournalPath(stateDir));
        string? snapshotDir = null;

        if (!string.IsNullOrEmpty(upgradeJournal.MigrationSnapshotDir) && Directory.Exists(upgradeJournal.MigrationSnapshotDir))
        {
            snapshotDir = upgradeJournal.MigrationSnapshotDir;
        }
        else if (existingMigJournal is not null
            && IsMigrationForUpgrade(existingMigJournal, upgradeJournal))
        {
            var candidate = Path.Combine(MigrationSnapshot.BackupsDir(dataDir), existingMigJournal.SnapshotDir);
            if (Directory.Exists(candidate))
                snapshotDir = candidate;
        }

        if (snapshotDir is null || !File.Exists(MigrationSnapshot.ManifestPath(snapshotDir)))
            return;

        var manifest = await SnapshotManifest.ReadAsync(MigrationSnapshot.ManifestPath(snapshotDir), ct).ConfigureAwait(false);
        var contract = (contractOverride ?? manifest.Contract ?? NodeMigrationHook.LoadEmbeddedContract()).Validate();

        log?.Invoke($"Coordinating data snapshot restore from {Path.GetFileName(snapshotDir)}...");
        _ = await MigrationSnapshot.RestoreAsync(
            new RestoreMigrationSnapshotOptions
            {
                DataDir = dataDir,
                SnapshotDir = snapshotDir,
                Contract = contract,
                StateDir = stateDir,
                LogsDir = upgradeJournal.LogsDir,
            },
            ct).ConfigureAwait(false);

        // Reset storage-schema.json back to pre-upgrade schema version and fromVersion.
        var matchingMigJournal = existingMigJournal is not null && IsMigrationForUpgrade(existingMigJournal, upgradeJournal)
            ? existingMigJournal
            : null;
        var restoreSchemaVersion = upgradeJournal.FromSchemaVersion
            ?? (matchingMigJournal?.FromSchemaVersions.TryGetValue("dataSchemaVersion", out var fromSv) == true ? fromSv : (int?)null)
            ?? contract.DataSchemaVersion;
        NodeMigrationHook.WriteSchemaState(stateDir, restoreSchemaVersion, upgradeJournal.FromVersion, DateTimeOffset.UtcNow, fsOps: null);

        // Mark migration-journal.json as rolled_back BEFORE starting restored fromVersion binary!
        var nowIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var snapshotName = Path.GetFileName(snapshotDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var rolledBackMigJournal = matchingMigJournal is not null
            ? matchingMigJournal with
            {
                Phase = MigrationPhase.RolledBack,
                UpdatedAt = nowIso,
                BootFailureCount = Math.Max(1, matchingMigJournal.BootFailureCount),
                FailureReason = failureReason,
            }
            : new MigrationJournal
            {
                Format = MigrationJournal.FormatName,
                App = NodePaths.AppId,
                Phase = MigrationPhase.RolledBack,
                FromVersion = upgradeJournal.FromVersion,
                ToVersion = upgradeJournal.TargetVersion,
                FromSchemaVersions = new Dictionary<string, int>(StringComparer.Ordinal) { ["dataSchemaVersion"] = restoreSchemaVersion },
                ToSchemaVersions = contract.GetSchemaVersions(),
                SnapshotDir = snapshotName,
                StartedAt = upgradeJournal.StartedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                UpdatedAt = nowIso,
                BootFailureCount = 1,
                FailureReason = failureReason,
            };
        MigrationJournal.Write(MigrationSnapshot.JournalPath(stateDir), rolledBackMigJournal);
    }

    internal sealed record NodeStatusProbeResult(bool Healthy, int? Pid, string? RecordVersion, string? StatusVersion);

    internal static async Task<NodeStatusProbeResult> ProbeNodeStatusAsync(
        string appsDir,
        IReadOnlySet<int> excludedPids,
        CancellationToken ct)
    {
        Tjalve.Minnex.Storage.Surfaces.AppRecord? record;
        try { record = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(NodePaths.AppId, appsDir); }
        catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
        {
            return new NodeStatusProbeResult(false, null, null, null);
        }

        if (record?.Running is not { } running)
            return new NodeStatusProbeResult(false, null, record?.Version, null);
        if (excludedPids.Contains(running.Pid))
            return new NodeStatusProbeResult(false, running.Pid, record.Version, null);
        if (!MinnexStorage.ProcessCanHaveWritten(running.Pid, running.StartedAt))
            return new NodeStatusProbeResult(false, running.Pid, record.Version, null);

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var client = OpenCommand.CreateLocalClient(running, out var baseUri, out var bearerToken);
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "/v1/status"))
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            if (!string.IsNullOrEmpty(bearerToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            using var resp = await client.SendAsync(req, probeCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new NodeStatusProbeResult(false, running.Pid, record.Version, null);

            var text = await resp.Content.ReadAsStringAsync(probeCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var statusVersion = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("version", out var verEl)
                && verEl.ValueKind == JsonValueKind.String
                    ? verEl.GetString()
                    : null;

            if (string.IsNullOrWhiteSpace(statusVersion))
                return new NodeStatusProbeResult(false, running.Pid, record.Version, null);

            return new NodeStatusProbeResult(true, running.Pid, record.Version, statusVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or JsonException or OperationCanceledException)
        {
            return new NodeStatusProbeResult(false, running.Pid, record.Version, null);
        }
    }

    internal static (string LaunchFile, IReadOnlyList<string> PrefixArgs) StageSupervisorRuntime(string supervisorDir)
    {
        TryDeleteDirectory(supervisorDir);
        Directory.CreateDirectory(supervisorDir);

        var baseDir = AppContext.BaseDirectory;
        var processPath = Environment.ProcessPath;
        var hasManagedDll = File.Exists(Path.Combine(baseDir, "minnex-node.dll"));

        if (!hasManagedDll && !string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            // Single-file published binary: copy only the standalone executable outside installDir.
            var exeName = Path.GetFileName(processPath);
            var dstExe = Path.Combine(supervisorDir, exeName);
            File.Copy(processPath, dstExe, overwrite: true);
            CopyUnixModeSafe(processPath, dstExe);
            return (dstExe, []);
        }

        // Framework-dependent / test build: copy top-level runtime files (no subdirs/logs/data).
        foreach (var file in Directory.GetFiles(baseDir))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
            var ext = Path.GetExtension(file);
            var name = Path.GetFileName(file);
            if (ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            var dst = Path.Combine(supervisorDir, name);
            File.Copy(file, dst, overwrite: true);
            CopyUnixModeSafe(file, dst);
        }

        var appHostName = OperatingSystem.IsWindows() ? "minnex-node.exe" : "minnex-node";
        var stagedAppHost = Path.Combine(supervisorDir, appHostName);
        if (File.Exists(stagedAppHost))
            return (stagedAppHost, []);

        var stagedDll = Path.Combine(supervisorDir, "minnex-node.dll");
        if (File.Exists(stagedDll))
        {
            var dotnetExe = !string.IsNullOrWhiteSpace(processPath)
                && string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
                    ? processPath
                    : (OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            return (dotnetExe, [stagedDll]);
        }

        throw new IOException($"Could not stage minnex-node supervisor runtime from {baseDir}.");
    }

    internal static int SpawnDetachedProcess(
        string launchFile,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? extraEnv)
    {
        var psi = OpenCommand.BuildDetachedStartInfo(launchFile, args, OperatingSystem.IsWindows());
        psi.WorkingDirectory = workingDirectory;
        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;
        }
        if (OperatingSystem.IsWindows())
            OpenCommand.StopStdHandleInheritance();

        var proc = Process.Start(psi) ?? throw new IOException($"Failed to start detached process {launchFile}.");
        var pid = proc.Id;
        if (OperatingSystem.IsWindows())
            OpenCommand.DetachRedirectedStdio(proc);
        proc.Dispose();
        return pid;
    }

    internal static (string FileName, IReadOnlyList<string> PrefixArgs)? ResolveInstallExecutable(string installDir)
    {
        var fullDir = Path.GetFullPath(installDir);
        if (!Directory.Exists(fullDir)) return null;

        // 1. Optional minnex.service/1 manifest inside installDir (strictly confined inside installDir, no symlinks).
        var serviceManifestPath = Path.Combine(fullDir, "service.json");
        if (File.Exists(serviceManifestPath) && new FileInfo(serviceManifestPath).LinkTarget is null)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(serviceManifestPath));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("format", out var f) && f.GetString() == "minnex.service/1"
                    && root.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
                {
                    var rel = cmdEl.GetString()!;
                    if (!string.IsNullOrWhiteSpace(rel) && !Path.IsPathRooted(rel))
                    {
                        var resolved = Path.GetFullPath(Path.Combine(fullDir, rel));
                        var relCheck = Path.GetRelativePath(fullDir, resolved);
                        if (!relCheck.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relCheck)
                            && File.Exists(resolved) && new FileInfo(resolved).LinkTarget is null)
                        {
                            var prefix = new List<string>();
                            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in a.EnumerateArray())
                                {
                                    if (item.ValueKind == JsonValueKind.String)
                                        prefix.Add(item.GetString()!);
                                }
                            }
                            if (OperatingSystem.IsWindows() && resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                            {
                                var cmdArgs = new List<string> { "/c", resolved };
                                cmdArgs.AddRange(prefix);
                                return ("cmd.exe", cmdArgs);
                            }
                            return (resolved, prefix);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        // 2. Standard platform executables inside installDir.
        if (OperatingSystem.IsWindows())
        {
            var winExe = Path.Combine(fullDir, "minnex-node.exe");
            if (File.Exists(winExe)) return (winExe, []);
            var winCmd = Path.Combine(fullDir, "minnex-node.cmd");
            if (File.Exists(winCmd)) return ("cmd.exe", ["/c", winCmd]);
        }
        else
        {
            var posixExe = Path.Combine(fullDir, "minnex-node");
            if (File.Exists(posixExe)) return (posixExe, []);
            var macBundleExe = Path.Combine(fullDir, "Contents", "MacOS", "minnex-node");
            if (File.Exists(macBundleExe)) return (macBundleExe, []);
        }

        var dll = Path.Combine(fullDir, "minnex-node.dll");
        if (File.Exists(dll))
            return (OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", [dll]);

        return null;
    }

    static Process? StartInstalledNode(
        string installDir,
        string dataDir,
        string appsDir,
        IReadOnlyList<string>? launchArgs,
        out string? error)
    {
        error = null;
        var resolved = ResolveInstallExecutable(installDir);
        if (resolved is null)
        {
            error = $"No launchable minnex-node binary found inside {installDir}.";
            return null;
        }

        var (fileName, prefixArgs) = resolved.Value;
        var allArgs = new List<string>(prefixArgs);
        var hasDataArg = launchArgs is not null && launchArgs.Contains("--data", StringComparer.Ordinal);
        if (!hasDataArg)
        {
            allArgs.Add("--data");
            allArgs.Add(dataDir);
        }
        if (launchArgs is not null)
        {
            allArgs.AddRange(launchArgs);
        }

        // Detach child stdio from the supervisor's own stdout/stderr so any caller piping
        // `minnex-node supervise-upgrade` receives EOF immediately when the supervisor exits,
        // while keeping the child Process handle directly monitorable for exit code and kill.
        // Keep WorkingDirectory on dataDir (not installDir) so Windows never holds a CWD lock on installDir.
        var psi = OpenCommand.BuildDetachedStartInfo(fileName, allArgs, OperatingSystem.IsWindows());
        psi.WorkingDirectory = Directory.Exists(dataDir) ? dataDir : installDir;
        psi.Environment["MINNEX_APPS_DIR"] = appsDir;
        psi.Environment["MINNEX_NODE_HOME"] = dataDir;

        try
        {
            if (OperatingSystem.IsWindows())
                OpenCommand.StopStdHandleInheritance();
            var proc = Process.Start(psi);
            if (proc is null)
            {
                error = $"Process.Start returned null for {fileName}.";
                return null;
            }
            if (OperatingSystem.IsWindows())
            {
                try { proc.StandardInput.Close(); } catch (IOException) { }
                proc.OutputDataReceived += (_, _) => { };
                proc.ErrorDataReceived += (_, _) => { };
                try { proc.BeginOutputReadLine(); } catch (InvalidOperationException) { }
                try { proc.BeginErrorReadLine(); } catch (InvalidOperationException) { }
            }
            return proc;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = $"Could not start {fileName}: {ex.Message}";
            return null;
        }
    }

    internal static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsProcessAlive(pid)) return true;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        return !IsProcessAlive(pid);
    }

    static async Task TerminateProcessTreeAsync(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    static async Task TerminatePidAsync(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
        }
    }

    static void MoveDirectoryWithRetry(string sourceDir, string destinationDir)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(sourceDir, destinationDir);
                return;
            }
            catch (Exception ex) when (attempt < 8 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    static void RestorePrevOverInstallDir(string installDir, string prevDir)
    {
        if (!Directory.Exists(prevDir)) return;
        var failedDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".failed";
        TryDeleteDirectory(failedDir);
        if (Directory.Exists(installDir))
            MoveDirectoryWithRetry(installDir, failedDir);
        MoveDirectoryWithRetry(prevDir, installDir);
        TryDeleteDirectory(failedDir);
    }

    static void RestorePrevDirectoryBestEffort(string installDir, string prevDir)
    {
        try
        {
            if (!Directory.Exists(installDir) && Directory.Exists(prevDir))
                MoveDirectoryWithRetry(prevDir, installDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void CleanupStaleSupervisorDirs(string stateDir, string? keepDir)
    {
        if (!Directory.Exists(stateDir)) return;
        try
        {
            var currentBase = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var dir in Directory.GetDirectories(stateDir, $"{SupervisorDirPrefix}*"))
            {
                var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (keepDir is not null && string.Equals(full, Path.GetFullPath(keepDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(full, currentBase, StringComparison.OrdinalIgnoreCase))
                    continue;
                TryDeleteDirectory(full);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void CopyUnixModeSafe(string src, string dst)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(dst, File.GetUnixFileMode(src)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    static void DeleteDirectoryWithRetry(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException)
            {
                if (OperatingSystem.IsWindows() && Directory.Exists(path))
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                        {
                            var attrs = File.GetAttributes(file);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception) { }
                }
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { DeleteDirectoryWithRetry(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string NewTransactionId() =>
        $"tx-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
}
