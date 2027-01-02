using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Updates;

/// <summary>Outcome of running the Minnex.Node startup crash-recovery and schema migration hook.</summary>
public sealed record StartupMigrationResult(
    MigrationRecoveryOutcome RecoveryOutcome,
    bool MigrationRan,
    GuardedMigrationOutcome? MigrationOutcome,
    string? SnapshotDir,
    string? RollbackLogPath,
    int PreviousSchemaVersion,
    int TargetSchemaVersion,
    bool IsRestoredPreviousVersion = false);

/// <summary>
/// Wires <see cref="MigrationSnapshot"/> and <c>storage-contract.json</c> (<c>minnex.storage-contract/1</c>,
/// <c>"app": "node"</c>) into both <c>POST /node/v1/admin/update</c> (pre-update snapshots when
/// <c>category == "migration"</c> or schema versions increase) and Minnex.Node startup (crash recovery
/// plus guarded schema migrations on <c>~/Minnex/Node</c> or <c>MINNEX_HOME/Node</c>).
/// </summary>
public static class NodeMigrationHook
{
    public const string EmbeddedContractResourceName = "Minnex.Node.Host.storage-contract.json";
    public const string SchemaStateFileName = "storage-schema.json";
    public const string SchemaStateFormatId = "minnex.node.storage-schema/1";

    static readonly Lazy<StorageContract> EmbeddedContract = new(ReadEmbeddedContract, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Loads and validates the committed <c>storage-contract.json</c> embedded in <c>minnex-node</c>.</summary>
    public static StorageContract LoadEmbeddedContract() => EmbeddedContract.Value;

    static StorageContract ReadEmbeddedContract()
    {
        using var stream = typeof(NodeMigrationHook).Assembly.GetManifestResourceStream(EmbeddedContractResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{EmbeddedContractResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return StorageContract.ParseJson(reader.ReadToEnd(), StorageContract.FileName);
    }

    /// <summary>Returns true when <paramref name="meta"/> declares any schema version increase.</summary>
    public static bool HasSchemaIncrease(MergedMigrationMeta? meta)
    {
        if (meta is null) return false;
        foreach (var (key, toVersion) in meta.ToSchemaVersions)
        {
            if (meta.FromSchemaVersions.TryGetValue(key, out var fromVersion))
            {
                if (toVersion > fromVersion) return true;
            }
            else if (toVersion > 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Creates an immutable pre-migration snapshot of <c>paths.Data</c> (<c>~/Minnex/Node</c> or <c>MINNEX_HOME/Node</c>)
    /// before swapping the Minnex.Node binary during <c>POST /node/v1/admin/update</c>.
    /// </summary>
    public static Task<CreateMigrationSnapshotResult> CreatePreUpdateSnapshotAsync(
        NodePaths paths,
        string fromVersion,
        string toVersion,
        StorageContract? contract = null,
        MigrationFsOps? fsOps = null,
        Func<DateTimeOffset>? now = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var resolvedContract = (contract ?? LoadEmbeddedContract()).Validate();
        return MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = NodePaths.AppId,
            DataDir = paths.Data,
            StateDir = paths.State,
            LogsDir = paths.Logs,
            Contract = resolvedContract,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            FsOps = fsOps,
            Now = now,
        }, ct);
    }

    /// <summary>
    /// Startup hook executed after acquiring <see cref="SingleInstanceLock"/> and before loading <c>settings.json</c>:
    /// <list type="number">
    /// <item>Runs <see cref="MigrationSnapshot.RecoverPendingMigrationOnBootAsync"/> to converge any interrupted migration/rollback.</item>
    /// <item>When <c>contract.DataSchemaVersion</c> exceeds the recorded schema version for <c>paths.Data</c>, runs
    /// <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/> with automatic atomic rollback on failure.</item>
    /// </list>
    /// </summary>
    public static async Task<StartupMigrationResult> RunStartupMigrationHookAsync(
        NodePaths paths,
        string currentAppVersion,
        StorageContract? contract = null,
        Func<MigrationRunContext, CancellationToken, Task>? migrateAsync = null,
        Func<MigrationVerifyContext, CancellationToken, Task>? verifyAsync = null,
        MigrationFsOps? fsOps = null,
        Func<DateTimeOffset>? now = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var resolvedContract = (contract ?? LoadEmbeddedContract()).Validate();
        var migrationPaths = new MigrationPaths(paths.Data, paths.State, paths.Logs);
        var nowFn = now ?? (() => DateTimeOffset.UtcNow);

        // 0. Inspect any pre-existing rolled_back migration journal:
        //    - If this process IS the restored previous version (FromVersion), let it boot cleanly without
        //      escalating BootFailureCount.
        //    - If this process IS a newer/different release than the rolled-back ToVersion (e.g. fixed 0.9.9
        //      after broken 0.9.8 rolled back), acknowledge and clear the superseded rolled_back journal so
        //      the new release runs a fresh guarded migration cleanly instead of bricking all future upgrades.
        //    - Only repeated boots of the SAME broken ToVersion escalate to AutoFallbackPrev.
        var preExistingJournal = await MigrationJournal.ReadAsync(MigrationSnapshot.JournalPath(paths.State), ct).ConfigureAwait(false);
        if (preExistingJournal is not null && preExistingJournal.Phase == MigrationPhase.RolledBack)
        {
            if (string.Equals(currentAppVersion, preExistingJournal.FromVersion, StringComparison.Ordinal))
            {
                var currentSchema = ReadRecordedSchemaState(paths.State, paths.Data, resolvedContract).SchemaVersion;
                return new StartupMigrationResult(
                    MigrationRecoveryOutcome.RolledBack,
                    MigrationRan: false,
                    MigrationOutcome: null,
                    SnapshotDir: preExistingJournal.SnapshotDir,
                    RollbackLogPath: preExistingJournal.RollbackLogPath,
                    PreviousSchemaVersion: currentSchema,
                    TargetSchemaVersion: resolvedContract.DataSchemaVersion,
                    IsRestoredPreviousVersion: true);
            }

            if (!string.Equals(currentAppVersion, preExistingJournal.ToVersion, StringComparison.Ordinal))
            {
                log?.Invoke($"Superseding prior rolled-back migration journal for {preExistingJournal.ToVersion} before starting {currentAppVersion}.");
                MigrationSnapshot.AcknowledgeRolledBackMigration(paths.State, fsOps);
            }
        }

        // 1. Recover any pending interrupted migration or rollback from a prior crash.
        var recovery = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(
            new RecoverPendingMigrationOptions
            {
                App = NodePaths.AppId,
                Paths = migrationPaths,
                Contract = resolvedContract,
                SkipAppLock = true,
                FsOps = fsOps,
                Now = nowFn,
            },
            ct).ConfigureAwait(false);

        if (recovery.Outcome == MigrationRecoveryOutcome.RolledBack)
        {
            log?.Invoke($"Minnex Node recovered interrupted migration by restoring pre-migration data (log: {recovery.RollbackLogPath ?? "none"}).");
            return new StartupMigrationResult(
                recovery.Outcome,
                MigrationRan: false,
                MigrationOutcome: null,
                SnapshotDir: recovery.Journal?.SnapshotDir,
                RollbackLogPath: recovery.RollbackLogPath,
                PreviousSchemaVersion: ReadRecordedSchemaState(paths.State, paths.Data, resolvedContract).SchemaVersion,
                TargetSchemaVersion: resolvedContract.DataSchemaVersion);
        }

        if (recovery.Outcome == MigrationRecoveryOutcome.AutoFallbackPrev)
        {
            log?.Invoke($"Minnex Node migration failed repeatedly and requires fallback to previous binary (log: {recovery.RollbackLogPath ?? "none"}).");
            return new StartupMigrationResult(
                recovery.Outcome,
                MigrationRan: false,
                MigrationOutcome: null,
                SnapshotDir: recovery.Journal?.SnapshotDir,
                RollbackLogPath: recovery.RollbackLogPath,
                PreviousSchemaVersion: ReadRecordedSchemaState(paths.State, paths.Data, resolvedContract).SchemaVersion,
                TargetSchemaVersion: resolvedContract.DataSchemaVersion);
        }

        // 2. Check whether the storage contract schema version increased beyond what is on disk.
        var (recordedSchema, previousAppVersion, hasExistingData) = ReadRecordedSchemaState(paths.State, paths.Data, resolvedContract);
        if (!hasExistingData || recordedSchema >= resolvedContract.DataSchemaVersion)
        {
            WriteSchemaState(paths.State, resolvedContract.DataSchemaVersion, currentAppVersion, nowFn(), fsOps);
            return new StartupMigrationResult(
                recovery.Outcome,
                MigrationRan: false,
                MigrationOutcome: null,
                SnapshotDir: null,
                RollbackLogPath: null,
                PreviousSchemaVersion: recordedSchema,
                TargetSchemaVersion: resolvedContract.DataSchemaVersion);
        }

        // 3. Schema increased with existing user data -> run guarded snapshot + migration + verification!
        var guarded = await MigrationSnapshot.RunGuardedMigrationAsync(
            new RunGuardedMigrationOptions
            {
                App = NodePaths.AppId,
                Paths = migrationPaths,
                Contract = resolvedContract,
                FromVersion = previousAppVersion ?? currentAppVersion,
                ToVersion = currentAppVersion,
                FromSchemaVersions = new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["dataSchemaVersion"] = recordedSchema,
                },
                ToSchemaVersions = resolvedContract.GetSchemaVersions(),
                SkipAppLock = true,
                FsOps = fsOps,
                Now = nowFn,
                MigrateAsync = migrateAsync ?? ((_, _) => Task.CompletedTask),
                VerifyAsync = verifyAsync ?? DefaultVerifySettingsAsync,
            },
            ct).ConfigureAwait(false);

        if (guarded.Outcome == GuardedMigrationOutcome.Committed)
        {
            WriteSchemaState(paths.State, resolvedContract.DataSchemaVersion, currentAppVersion, nowFn(), fsOps);
        }
        else
        {
            log?.Invoke($"Minnex Node schema migration {recordedSchema}->{resolvedContract.DataSchemaVersion} rolled back ({guarded.Outcome}); log: {guarded.RollbackLogPath ?? "none"}.");
        }

        return new StartupMigrationResult(
            recovery.Outcome,
            MigrationRan: true,
            MigrationOutcome: guarded.Outcome,
            SnapshotDir: guarded.SnapshotDir,
            RollbackLogPath: guarded.RollbackLogPath,
            PreviousSchemaVersion: recordedSchema,
            TargetSchemaVersion: resolvedContract.DataSchemaVersion);
    }

    static Task DefaultVerifySettingsAsync(MigrationVerifyContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settingsPath = Path.Combine(ctx.DataDir, NodeSettings.FileName);
        if (File.Exists(settingsPath))
        {
            _ = NodeSettings.Load(ctx.DataDir);
        }
        return Task.CompletedTask;
    }

    internal static (int SchemaVersion, string? AppVersion, bool HasExistingData) ReadRecordedSchemaState(
        string stateDir,
        string dataDir,
        StorageContract contract)
    {
        var hasExistingData = StorageContract.ResolveBackupTargets(dataDir, contract).Count > 0;
        var statePath = Path.Combine(stateDir, SchemaStateFileName);
        if (File.Exists(statePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("dataSchemaVersion", out var verEl)
                    && verEl.TryGetInt32(out var ver)
                    && ver >= 0)
                {
                    var appVer = root.TryGetProperty("appVersion", out var appEl) && appEl.ValueKind == JsonValueKind.String
                        ? appEl.GetString()
                        : null;
                    return (ver, appVer, hasExistingData);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Fall through to inspect data files.
            }
        }

        if (!hasExistingData)
            return (contract.DataSchemaVersion, null, false);

        // Existing pre-hook data folder: infer version from settings.json format suffix (e.g. minnex.node.settings/1 -> 1).
        var inferred = InferSettingsSchemaVersion(Path.Combine(dataDir, NodeSettings.FileName)) ?? 1;
        return (inferred, null, true);
    }

    static int? InferSettingsSchemaVersion(string settingsPath)
    {
        if (!File.Exists(settingsPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("format", out var fmtEl)
                && fmtEl.ValueKind == JsonValueKind.String)
            {
                var fmt = fmtEl.GetString();
                if (!string.IsNullOrEmpty(fmt))
                {
                    var slash = fmt.LastIndexOf('/');
                    if (slash > 0 && int.TryParse(fmt[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                        return parsed;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    internal static void WriteSchemaState(
        string stateDir,
        int dataSchemaVersion,
        string appVersion,
        DateTimeOffset now,
        MigrationFsOps? fsOps)
    {
        var path = Path.Combine(stateDir, SchemaStateFileName);
        var json = new JsonObject
        {
            ["format"] = SchemaStateFormatId,
            ["app"] = NodePaths.AppId,
            ["dataSchemaVersion"] = dataSchemaVersion,
            ["appVersion"] = appVersion,
            ["updatedAt"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        DurableFileIO.WriteJsonAtomic(path, json, fsOps: fsOps);
    }
}
