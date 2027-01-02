using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Tjalve.Minnex.Storage;

/// <summary>All 11 deterministic crash-recovery failpoint barriers in the two-phase migration state machine.</summary>
public enum FailpointBarrier
{
    /// <summary>Before Phase A SQLite <c>PRAGMA wal_checkpoint(TRUNCATE)</c>.</summary>
    BeforeWalTruncate,

    /// <summary>Immediately after Phase A WAL truncate completes.</summary>
    AfterWalTruncate,

    /// <summary>After copying/cloning a file into the staging directory.</summary>
    DuringSnapshotCopy,

    /// <summary>Before writing <c>snapshot-manifest.json</c> inside staging.</summary>
    BeforeManifestCommit,

    /// <summary>Before atomically renaming staging directory into <c>.backups/&lt;snapshot&gt;</c>.</summary>
    BeforeSnapshotRename,

    /// <summary>Immediately after persisting journal <c>phase = "snapshot_ready"</c>.</summary>
    AfterSnapshotReady,

    /// <summary>After persisting journal <c>phase = "migrating"</c>, before invoking the migration callback.</summary>
    DuringMigration,

    /// <summary>After persisting journal <c>phase = "verifying"</c>, before running SQLite &amp; app verification.</summary>
    BeforeVerify,

    /// <summary>During rollback, after populating and verifying the transaction restore temp file inside <c>.backups/.tx-restore/</c>, before atomic replace.</summary>
    DuringRollbackCopy,

    /// <summary>At the end of rollback restore, before persisting <c>phase = "rolled_back"</c>.</summary>
    BeforeRollbackComplete,

    /// <summary>After persisting journal <c>phase = "committed"</c>, before pruning old snapshots.</summary>
    BeforeCommitCleanup,
}

/// <summary>Wire names for <see cref="FailpointBarrier"/> matching <c>@tjalve/minnex-storage</c>.</summary>
public static class FailpointBarrierNames
{
    /// <summary>All 11 barriers in pipeline order.</summary>
    public static IReadOnlyList<FailpointBarrier> All { get; } =
    [
        FailpointBarrier.BeforeWalTruncate,
        FailpointBarrier.AfterWalTruncate,
        FailpointBarrier.DuringSnapshotCopy,
        FailpointBarrier.BeforeManifestCommit,
        FailpointBarrier.BeforeSnapshotRename,
        FailpointBarrier.AfterSnapshotReady,
        FailpointBarrier.DuringMigration,
        FailpointBarrier.BeforeVerify,
        FailpointBarrier.DuringRollbackCopy,
        FailpointBarrier.BeforeRollbackComplete,
        FailpointBarrier.BeforeCommitCleanup,
    ];

    /// <summary>Wire barrier name (for example <c>FP_BEFORE_WAL_TRUNCATE</c>).</summary>
    public static string ContractName(this FailpointBarrier barrier) => barrier switch
    {
        FailpointBarrier.BeforeWalTruncate => "FP_BEFORE_WAL_TRUNCATE",
        FailpointBarrier.AfterWalTruncate => "FP_AFTER_WAL_TRUNCATE",
        FailpointBarrier.DuringSnapshotCopy => "FP_DURING_SNAPSHOT_COPY",
        FailpointBarrier.BeforeManifestCommit => "FP_BEFORE_MANIFEST_COMMIT",
        FailpointBarrier.BeforeSnapshotRename => "FP_BEFORE_SNAPSHOT_RENAME",
        FailpointBarrier.AfterSnapshotReady => "FP_AFTER_SNAPSHOT_READY",
        FailpointBarrier.DuringMigration => "FP_DURING_MIGRATION",
        FailpointBarrier.BeforeVerify => "FP_BEFORE_VERIFY",
        FailpointBarrier.DuringRollbackCopy => "FP_DURING_ROLLBACK_COPY",
        FailpointBarrier.BeforeRollbackComplete => "FP_BEFORE_ROLLBACK_COMPLETE",
        FailpointBarrier.BeforeCommitCleanup => "FP_BEFORE_COMMIT_CLEANUP",
        _ => throw new ArgumentOutOfRangeException(nameof(barrier), barrier, "Unknown failpoint barrier."),
    };
}

/// <summary>Context passed to a <see cref="FailpointHook"/> invocation.</summary>
/// <param name="Phase">Current migration phase.</param>
/// <param name="File">Relative POSIX path of the file being processed, if any.</param>
/// <param name="FileIndex">Zero-based file index, if any.</param>
/// <param name="TotalFiles">Total file count, if any.</param>
/// <param name="TempPath">Absolute path to the transaction-owned temporary file staged inside <c>.backups/.tx-restore/</c>, if applicable.</param>
public sealed record FailpointContext(MigrationPhase? Phase = null, string? File = null, int? FileIndex = null, int? TotalFiles = null, string? TempPath = null);

/// <summary>Callback invoked at each <see cref="FailpointBarrier"/> during migration and recovery.</summary>
public delegate Task FailpointHook(FailpointBarrier barrier, FailpointContext context);

/// <summary>Thrown when exclusive app lock or SQLite WAL truncate lock cannot be acquired.</summary>
public sealed class MigrationLockBusyException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationLockBusyException(string message, int attempts, string? databasePath = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Attempts = attempts;
        DatabasePath = databasePath;
    }

    /// <summary>Always <c>migration_lock_busy</c>.</summary>
    public string Code => "migration_lock_busy";

    /// <summary>Path to the contended SQLite database, if applicable.</summary>
    public string? DatabasePath { get; }

    /// <summary>Number of attempts performed before aborting.</summary>
    public int Attempts { get; }
}

/// <summary>Thrown when a non-CoW volume fails the pre-flight free-space check for snapshot and bounded-peak restore budgeting.</summary>
public sealed class MigrationInsufficientDiskSpaceException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationInsufficientDiskSpaceException(long requiredBytes, long availableBytes, long? shortfallBytes = null)
        : base(
            $"Not enough free disk space for pre-migration snapshot: required {requiredBytes} bytes, "
            + $"available {availableBytes} bytes (short by {shortfallBytes ?? Math.Max(0L, requiredBytes - availableBytes)} bytes).")
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
        ShortfallBytes = shortfallBytes ?? Math.Max(0L, requiredBytes - availableBytes);
    }

    /// <summary>Always <c>migration_insufficient_disk_space</c>.</summary>
    public string Code => "migration_insufficient_disk_space";

    /// <summary>Minimum free bytes required.</summary>
    public long RequiredBytes { get; }

    /// <summary>Free bytes available on the volume.</summary>
    public long AvailableBytes { get; }

    /// <summary>Shortfall in bytes (<c>RequiredBytes - AvailableBytes</c>).</summary>
    public long ShortfallBytes { get; }
}

/// <summary>Thrown when a pre-migration snapshot is cancelled before entering <c>migrating</c>.</summary>
public sealed class MigrationCancelledException : OperationCanceledException
{
    /// <summary>Creates the exception.</summary>
    public MigrationCancelledException(string message = "Pre-migration snapshot was cancelled before migration started.")
        : base(message)
    {
    }

    /// <summary>Always <c>migration_cancelled</c>.</summary>
    public string Code => "migration_cancelled";
}

/// <summary>Thrown when a snapshot file fails size, SHA-256, or SQLite header/sampled-block verification during rollback.</summary>
public sealed class MigrationSnapshotCorruptException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationSnapshotCorruptException(string message, string? relativePath = null) : base(message) =>
        RelativePath = relativePath;

    /// <summary>Always <c>migration_snapshot_corrupt</c>.</summary>
    public string Code => "migration_snapshot_corrupt";

    /// <summary>Relative POSIX path of the corrupted snapshot file, if known.</summary>
    public string? RelativePath { get; }
}

/// <summary>Thrown when post-migration or post-rollback verification (<c>PRAGMA quick_check</c> or app invariants) fails.</summary>
public sealed class MigrationVerificationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationVerificationException(string message, string? databasePath = null) : base(message) =>
        DatabasePath = databasePath;

    /// <summary>Always <c>migration_verification_failed</c>.</summary>
    public string Code => "migration_verification_failed";

    /// <summary>Path to the SQLite database that failed verification, if applicable.</summary>
    public string? DatabasePath { get; }
}

/// <summary>Thrown by a <see cref="FailpointHook"/> to simulate an abrupt process crash (<c>SIGKILL</c> / power loss).</summary>
public sealed class MigrationFailpointException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationFailpointException(FailpointBarrier failpoint, string? message = null)
        : base(message ?? $"Injected failpoint triggered: {failpoint.ContractName()}") => Failpoint = failpoint;

    /// <summary>Always <c>migration_failpoint</c>.</summary>
    public string Code => "migration_failpoint";

    /// <summary>The failpoint barrier that fired.</summary>
    public FailpointBarrier Failpoint { get; }
}

/// <summary>Structured progress payload emitted during non-CoW streaming snapshots.</summary>
public sealed record MigrationSnapshotProgress(
    string Phase,
    string Mode,
    long CopiedBytes,
    long TotalBytes,
    int Percent,
    string CurrentFile,
    bool Cancellable);

/// <summary>Return tuple from SQLite <c>PRAGMA wal_checkpoint(TRUNCATE)</c>.</summary>
public sealed record SqliteCheckpointResult(int Busy, int Log, int Checkpointed);

/// <summary>Delegate executing exclusive SQLite <c>PRAGMA wal_checkpoint(TRUNCATE)</c> on <paramref name="dbPath"/>.</summary>
public delegate Task<SqliteCheckpointResult> SqliteCheckpointDelegate(string dbPath, int busyTimeoutMs, CancellationToken cancellationToken);

/// <summary>Delegate verifying SQLite database integrity (for example <c>PRAGMA quick_check</c>).</summary>
public delegate Task SqliteVerifyDelegate(string dbPath, CancellationToken cancellationToken);

/// <summary>The three directories needed by <see cref="MigrationSnapshot"/> (<c>data</c>, <c>state</c>, <c>logs</c>).</summary>
/// <param name="Data">App user data directory (<c>paths.data</c>).</param>
/// <param name="State">Machine-local app state directory (<c>paths.state</c>).</param>
/// <param name="Logs">App logs directory (<c>paths.logs</c>).</param>
public sealed record MigrationPaths(string Data, string State, string Logs)
{
    /// <summary>Converts a full <see cref="MinnexPaths"/> into <see cref="MigrationPaths"/>.</summary>
    public static MigrationPaths From(MinnexPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new(paths.Data, paths.State, paths.Logs);
    }

    /// <summary>Implicitly converts <see cref="MinnexPaths"/> to <see cref="MigrationPaths"/>.</summary>
    public static implicit operator MigrationPaths(MinnexPaths paths) => From(paths);
}

/// <summary>Options for <see cref="MigrationSnapshot.CheckpointDatabaseAsync"/>.</summary>
public sealed class SqliteCheckpointOptions
{
    /// <summary>Optional custom SQLite checkpoint delegate (defaults to built-in native <c>libsqlite3</c>).</summary>
    public SqliteCheckpointDelegate? CheckpointDatabase { get; init; }

    /// <summary>SQLite <c>PRAGMA busy_timeout</c> in milliseconds (default 10,000).</summary>
    public int BusyTimeoutMs { get; init; } = MigrationSnapshot.DefaultSqliteBusyTimeoutMs;

    /// <summary>Bounded retry backoff delays in milliseconds (default <c>[250, 500, 1000]</c>).</summary>
    public IReadOnlyList<int>? RetryDelaysMs { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }
}

/// <summary>Context passed to the migration callback during <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.</summary>
public sealed record MigrationRunContext(
    string DataDir,
    string StateDir,
    string LogsDir,
    string SnapshotDir,
    SnapshotManifest Manifest);

/// <summary>Context passed to the verification callback during <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.</summary>
public sealed record MigrationVerifyContext(
    string DataDir,
    string StateDir,
    string SnapshotDir,
    SnapshotManifest Manifest);

/// <summary>Options for <see cref="MigrationSnapshot.CreateAsync"/>.</summary>
public sealed class CreateMigrationSnapshotOptions
{
    /// <summary>App identifier.</summary>
    public required string App { get; init; }

    /// <summary>App user data directory (<c>paths.data</c>).</summary>
    public required string DataDir { get; init; }

    /// <summary>Validated storage contract declaring databases and backup globs.</summary>
    public required StorageContract Contract { get; init; }

    /// <summary>Version migrating from.</summary>
    public required string FromVersion { get; init; }

    /// <summary>Version migrating to.</summary>
    public required string ToVersion { get; init; }

    /// <summary>Optional explicit snapshot directory name inside <c>.backups/</c>.</summary>
    public string? SnapshotName { get; init; }

    /// <summary>Optional app state directory (<c>paths.state</c>); protected from snapshots and rollback cleanup when located at or under <see cref="DataDir"/>.</summary>
    public string? StateDir { get; init; }

    /// <summary>Optional app logs directory (<c>paths.logs</c>); protected from snapshots and rollback cleanup when located at or under <see cref="DataDir"/>.</summary>
    public string? LogsDir { get; init; }

    /// <summary>Optional callback invoked in Phase A to close active DB pools and workers before WAL truncate.</summary>
    public Func<CancellationToken, Task>? CloseConnectionsAsync { get; init; }

    /// <summary>Optional custom SQLite checkpoint delegate.</summary>
    public SqliteCheckpointDelegate? CheckpointDatabase { get; init; }

    /// <summary>Optional progress callback invoked at most every <see cref="ProgressIntervalMs"/> during streaming copy.</summary>
    public Action<MigrationSnapshotProgress>? OnProgress { get; init; }

    /// <summary>Optional failpoint hook for deterministic crash testing.</summary>
    public FailpointHook? OnFailpoint { get; init; }

    /// <summary>Forces Phase C non-CoW streaming copy even on CoW filesystems.</summary>
    public bool ForceStreamingFallback { get; init; }

    /// <summary>Threshold above which CoW-cloned SQLite files skip full SHA-256 and use <c>sqliteMeta</c> (default 256 MiB).</summary>
    public long CowFullHashThresholdBytes { get; init; } = MigrationSnapshot.DefaultCowFullHashThresholdBytes;

    /// <summary>Chunk size for streaming copy and hashing (default 4 MiB).</summary>
    public int StreamingChunkBytes { get; init; } = MigrationSnapshot.DefaultStreamingChunkBytes;

    /// <summary>Minimum interval between progress notifications in milliseconds (default 200 ms).</summary>
    public int ProgressIntervalMs { get; init; } = MigrationSnapshot.DefaultProgressIntervalMs;

    double _diskSpaceSafetyMultiplier = MigrationSnapshot.DefaultDiskSpaceMultiplier;

    internal bool HasExplicitDiskSpaceSafetyMultiplier { get; private set; }

    /// <summary>Optional explicit pre-flight free-space multiplier override for Phase C (when unset, default budgeting accounts for snapshot + largest simultaneous restore file + max(20% headroom, floor)).</summary>
    public double DiskSpaceSafetyMultiplier
    {
        get => _diskSpaceSafetyMultiplier;
        init
        {
            _diskSpaceSafetyMultiplier = value;
            HasExplicitDiskSpaceSafetyMultiplier = true;
        }
    }

    /// <summary>Pre-flight free-space safety floor in bytes for Phase C (default 100 MiB).</summary>
    public long DiskSpaceSafetyFloorBytes { get; init; } = MigrationSnapshot.DefaultDiskSpaceSafetyFloorBytes;

    /// <summary>SQLite <c>PRAGMA busy_timeout</c> in milliseconds (default 10,000).</summary>
    public int SqliteBusyTimeoutMs { get; init; } = MigrationSnapshot.DefaultSqliteBusyTimeoutMs;

    /// <summary>Phase A lock retry delays in milliseconds (default <c>[250, 500, 1000]</c>).</summary>
    public IReadOnlyList<int>? LockRetryDelaysMs { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }

    /// <summary>Optional clock provider (defaults to <see cref="DateTimeOffset.UtcNow"/>).</summary>
    public Func<DateTimeOffset>? Now { get; init; }
}

/// <summary>Result of <see cref="MigrationSnapshot.CreateAsync"/>.</summary>
public sealed record CreateMigrationSnapshotResult(
    string SnapshotName,
    string SnapshotDir,
    SnapshotManifest Manifest,
    SnapshotMode Mode);

/// <summary>Options for <see cref="MigrationSnapshot.RestoreAsync"/>.</summary>
public sealed class RestoreMigrationSnapshotOptions
{
    /// <summary>App user data directory (<c>paths.data</c>).</summary>
    public required string DataDir { get; init; }

    /// <summary>Full path to the immutable snapshot directory inside <c>paths.data/.backups/</c>.</summary>
    public required string SnapshotDir { get; init; }

    /// <summary>Optional storage contract used to remove newly created or renamed managed files not present in <c>snapshot-manifest.json</c> (falls back to <see cref="SnapshotManifest.Contract"/>).</summary>
    public StorageContract? Contract { get; init; }

    /// <summary>Optional app state directory (<c>paths.state</c>); protected from rollback cleanup when located at or under <see cref="DataDir"/>.</summary>
    public string? StateDir { get; init; }

    /// <summary>Optional app logs directory (<c>paths.logs</c>); protected from rollback cleanup when located at or under <see cref="DataDir"/>.</summary>
    public string? LogsDir { get; init; }

    /// <summary>Optional custom SQLite verification delegate (defaults to built-in <c>PRAGMA quick_check</c> up to <see cref="SqliteFullQuickCheckThresholdBytes"/> and on streaming-copy, or fast read-only schema check above threshold on CoW clones when <c>sqliteMeta</c> is verified).</summary>
    public SqliteVerifyDelegate? VerifySqliteDatabase { get; init; }

    /// <summary>Optional failpoint hook for mid-rollback crash testing.</summary>
    public FailpointHook? OnFailpoint { get; init; }

    /// <summary>Forces streaming copy during restore even on CoW filesystems.</summary>
    public bool ForceStreamingFallback { get; init; }

    /// <summary>Threshold above which CoW-cloned SQLite files skip full SHA-256 during snapshot creation (default 256 MiB).</summary>
    public long CowFullHashThresholdBytes { get; init; } = MigrationSnapshot.DefaultCowFullHashThresholdBytes;

    /// <summary>Threshold above which CoW-restored SQLite databases with verified <c>sqliteMeta</c> use fast read-only schema verification instead of full <c>PRAGMA quick_check</c> (default 4 GiB; streaming-copy always runs full <c>PRAGMA quick_check</c>).</summary>
    public long SqliteFullQuickCheckThresholdBytes { get; init; } = MigrationSnapshot.DefaultSqliteFullQuickCheckThresholdBytes;

    /// <summary>Chunk size for streaming restore and verification (default 4 MiB).</summary>
    public int StreamingChunkBytes { get; init; } = MigrationSnapshot.DefaultStreamingChunkBytes;

    /// <summary>Pre-probed CoW capability from caller to avoid a write probe on disk-full rollback.</summary>
    public CowProbeResult? CowProbe { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }
}

/// <summary>Result of <see cref="MigrationSnapshot.RestoreAsync"/>.</summary>
public sealed record RestoreMigrationSnapshotResult(
    SnapshotManifest Manifest,
    IReadOnlyList<string> RestoredFiles,
    SnapshotMode Mode);

/// <summary>Terminal outcome of <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.</summary>
public enum GuardedMigrationOutcome
{
    /// <summary>Migration verified and committed.</summary>
    Committed,

    /// <summary>Migration failed and data was atomically restored to pre-migration state.</summary>
    RolledBack,

    /// <summary>Data was restored and <c>bootFailureCount</c> reached the threshold for automatic <c>.prev</c> fallback.</summary>
    AutoFallbackPrev,
}

/// <summary>Options for <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.</summary>
public sealed class RunGuardedMigrationOptions
{
    /// <summary>App identifier.</summary>
    public required string App { get; init; }

    /// <summary>App data, state, and logs directories.</summary>
    public required MigrationPaths Paths { get; init; }

    /// <summary>Validated storage contract.</summary>
    public required StorageContract Contract { get; init; }

    /// <summary>Version migrating from.</summary>
    public required string FromVersion { get; init; }

    /// <summary>Version migrating to.</summary>
    public required string ToVersion { get; init; }

    /// <summary>Optional explicit pre-migration schema version map (detected from SQLite headers when omitted).</summary>
    public IReadOnlyDictionary<string, int>? FromSchemaVersions { get; init; }

    /// <summary>Optional explicit target schema version map (derived from contract when omitted).</summary>
    public IReadOnlyDictionary<string, int>? ToSchemaVersions { get; init; }

    /// <summary>Retained <c>.prev</c> binary path, if applicable.</summary>
    public string? PrevBinaryPath { get; init; }

    /// <summary>Active binary path, if applicable.</summary>
    public string? ActiveBinaryPath { get; init; }

    /// <summary>App schema and data migration callback.</summary>
    public required Func<MigrationRunContext, CancellationToken, Task> MigrateAsync { get; init; }

    /// <summary>Optional app-specific post-migration verification invariants callback.</summary>
    public Func<MigrationVerifyContext, CancellationToken, Task>? VerifyAsync { get; init; }

    /// <summary>Optional callback invoked in Phase A to close active DB connections.</summary>
    public Func<CancellationToken, Task>? CloseConnectionsAsync { get; init; }

    /// <summary>Optional custom SQLite checkpoint delegate.</summary>
    public SqliteCheckpointDelegate? CheckpointDatabase { get; init; }

    /// <summary>Optional custom SQLite verification delegate.</summary>
    public SqliteVerifyDelegate? VerifySqliteDatabase { get; init; }

    /// <summary>Optional streaming progress callback.</summary>
    public Action<MigrationSnapshotProgress>? OnProgress { get; init; }

    /// <summary>Optional failpoint hook.</summary>
    public FailpointHook? OnFailpoint { get; init; }

    /// <summary>Forces Phase C streaming copy.</summary>
    public bool ForceStreamingFallback { get; init; }

    /// <summary>CoW full-hash threshold in bytes (default 256 MiB).</summary>
    public long CowFullHashThresholdBytes { get; init; } = MigrationSnapshot.DefaultCowFullHashThresholdBytes;

    /// <summary>Threshold above which CoW-restored SQLite databases with verified <c>sqliteMeta</c> use fast read-only schema verification instead of full <c>PRAGMA quick_check</c> (default 4 GiB).</summary>
    public long SqliteFullQuickCheckThresholdBytes { get; init; } = MigrationSnapshot.DefaultSqliteFullQuickCheckThresholdBytes;

    /// <summary>Streaming chunk size in bytes (default 4 MiB).</summary>
    public int StreamingChunkBytes { get; init; } = MigrationSnapshot.DefaultStreamingChunkBytes;

    /// <summary>Minimum interval between progress notifications in milliseconds (default 200 ms).</summary>
    public int ProgressIntervalMs { get; init; } = MigrationSnapshot.DefaultProgressIntervalMs;

    double _diskSpaceSafetyMultiplier = MigrationSnapshot.DefaultDiskSpaceMultiplier;

    internal bool HasExplicitDiskSpaceSafetyMultiplier { get; private set; }

    /// <summary>Optional explicit Phase C disk-space multiplier override (when unset, default budgeting accounts for snapshot + largest simultaneous restore file + max(20% headroom, floor)).</summary>
    public double DiskSpaceSafetyMultiplier
    {
        get => _diskSpaceSafetyMultiplier;
        init
        {
            _diskSpaceSafetyMultiplier = value;
            HasExplicitDiskSpaceSafetyMultiplier = true;
        }
    }

    /// <summary>Phase C disk-space safety floor in bytes (default 100 MiB).</summary>
    public long DiskSpaceSafetyFloorBytes { get; init; } = MigrationSnapshot.DefaultDiskSpaceSafetyFloorBytes;

    /// <summary>SQLite <c>PRAGMA busy_timeout</c> in milliseconds (default 10,000).</summary>
    public int SqliteBusyTimeoutMs { get; init; } = MigrationSnapshot.DefaultSqliteBusyTimeoutMs;

    /// <summary>Phase A lock retry delays in milliseconds (default <c>[250, 500, 1000]</c>).</summary>
    public IReadOnlyList<int>? LockRetryDelaysMs { get; init; }

    /// <summary><c>bootFailureCount</c> threshold at which <see cref="GuardedMigrationOutcome.AutoFallbackPrev"/> triggers (default 2).</summary>
    public int AutoFallbackBootFailureThreshold { get; init; } = MigrationSnapshot.DefaultAutoFallbackBootFailures;

    /// <summary>Skips acquiring <see cref="MinnexStorage.AcquireAppLock"/> (for callers that already hold the lock or fuzz tests).</summary>
    public bool SkipAppLock { get; init; }

    /// <summary>Optional boot time override for app lock staleness checks.</summary>
    public DateTimeOffset? AppLockBootTime { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }

    /// <summary>Optional clock provider.</summary>
    public Func<DateTimeOffset>? Now { get; init; }

    /// <summary>Whether to prune old committed backups automatically after committing (default <c>true</c>).</summary>
    public bool AutoPruneOnCommit { get; init; } = true;
}

/// <summary>Result of <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.</summary>
public sealed record RunGuardedMigrationResult(
    GuardedMigrationOutcome Outcome,
    MigrationJournal Journal,
    SnapshotManifest Manifest,
    string SnapshotDir,
    string? RollbackLogPath,
    Exception? Error = null);

/// <summary>Outcome of <see cref="MigrationSnapshot.RecoverPendingMigrationOnBootAsync"/>.</summary>
public enum MigrationRecoveryOutcome
{
    /// <summary>No pending migration journal existed.</summary>
    None,

    /// <summary>Crash occurred before migration began; staging artifacts and journal were cleaned with zero data mutation.</summary>
    AbortedPreMigration,

    /// <summary>Migration had already committed; cleanup/pruning finished.</summary>
    Committed,

    /// <summary>Interrupted migration or rollback converged cleanly to pre-migration state.</summary>
    RolledBack,

    /// <summary>Converged cleanly to pre-migration state and <c>bootFailureCount &gt;= threshold</c> triggers automatic <c>.prev</c> fallback.</summary>
    AutoFallbackPrev,
}

/// <summary>Options for <see cref="MigrationSnapshot.RecoverPendingMigrationOnBootAsync"/>.</summary>
public sealed class RecoverPendingMigrationOptions
{
    /// <summary>App identifier.</summary>
    public required string App { get; init; }

    /// <summary>App data, state, and logs directories.</summary>
    public required MigrationPaths Paths { get; init; }

    /// <summary>Optional storage contract used for whole-state inventory cleanup during boot rollback (falls back to <see cref="SnapshotManifest.Contract"/>).</summary>
    public StorageContract? Contract { get; init; }

    /// <summary>Optional custom SQLite verification delegate.</summary>
    public SqliteVerifyDelegate? VerifySqliteDatabase { get; init; }

    /// <summary>Optional failpoint hook for double-crash testing.</summary>
    public FailpointHook? OnFailpoint { get; init; }

    /// <summary>Forces streaming copy during rollback restore.</summary>
    public bool ForceStreamingFallback { get; init; }

    /// <summary>CoW full-hash threshold in bytes (default 256 MiB).</summary>
    public long CowFullHashThresholdBytes { get; init; } = MigrationSnapshot.DefaultCowFullHashThresholdBytes;

    /// <summary>Threshold above which CoW-restored SQLite databases with verified <c>sqliteMeta</c> use fast read-only schema verification instead of full <c>PRAGMA quick_check</c> (default 4 GiB).</summary>
    public long SqliteFullQuickCheckThresholdBytes { get; init; } = MigrationSnapshot.DefaultSqliteFullQuickCheckThresholdBytes;

    /// <summary>Streaming chunk size in bytes (default 4 MiB).</summary>
    public int StreamingChunkBytes { get; init; } = MigrationSnapshot.DefaultStreamingChunkBytes;

    /// <summary><c>bootFailureCount</c> threshold for <see cref="MigrationRecoveryOutcome.AutoFallbackPrev"/> (default 2).</summary>
    public int AutoFallbackBootFailureThreshold { get; init; } = MigrationSnapshot.DefaultAutoFallbackBootFailures;

    /// <summary>Skips acquiring the exclusive app lock.</summary>
    public bool SkipAppLock { get; init; }

    /// <summary>Optional boot time override for app lock staleness checks.</summary>
    public DateTimeOffset? AppLockBootTime { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }

    /// <summary>Optional clock provider.</summary>
    public Func<DateTimeOffset>? Now { get; init; }

    /// <summary>Whether to prune committed backups automatically when journal is <c>committed</c> (default <c>true</c>).</summary>
    public bool AutoPruneOnCommit { get; init; } = true;
}

/// <summary>Result of <see cref="MigrationSnapshot.RecoverPendingMigrationOnBootAsync"/>.</summary>
public sealed record RecoverPendingMigrationResult(
    MigrationRecoveryOutcome Outcome,
    MigrationJournal? Journal,
    string? RollbackLogPath,
    IReadOnlyList<string> RestoredFiles);

/// <summary>Metadata about one backup snapshot inside <c>paths.data/.backups/</c>.</summary>
public sealed record MigrationBackupInfo(
    string Name,
    string FullPath,
    SnapshotManifest? Manifest,
    bool ManifestValid,
    string? CreatedAt,
    string? FromVersion,
    string? ToVersion,
    SnapshotMode? Mode,
    long TotalBytes,
    bool Protected);

/// <summary>Options for <see cref="MigrationSnapshot.PruneCommittedBackups"/>.</summary>
public sealed class PruneCommittedBackupsOptions
{
    /// <summary>App user data directory (<c>paths.data</c>).</summary>
    public required string DataDir { get; init; }

    /// <summary>App state directory (<c>paths.state</c>).</summary>
    public required string StateDir { get; init; }

    /// <summary>Maximum committed snapshots retained (default 2).</summary>
    public int MaxRetained { get; init; } = MigrationSnapshot.DefaultMaxRetainedCommittedSnapshots;

    /// <summary>Maximum age of committed snapshots in days before expiry pruning (default 30).</summary>
    public int MaxAgeDays { get; init; } = MigrationSnapshot.DefaultMaxCommittedSnapshotAgeDays;

    /// <summary>Optional clock provider.</summary>
    public Func<DateTimeOffset>? Now { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }
}

/// <summary>Result of <see cref="MigrationSnapshot.PruneCommittedBackups"/>.</summary>
public sealed record PruneCommittedBackupsResult(
    IReadOnlyList<string> Deleted,
    IReadOnlyList<string> Kept,
    long FreedBytes);

/// <summary>Options for <see cref="MigrationSnapshot.DeleteCommittedBackups"/>.</summary>
public sealed class DeleteCommittedBackupsOptions
{
    /// <summary>App user data directory (<c>paths.data</c>).</summary>
    public required string DataDir { get; init; }

    /// <summary>App state directory (<c>paths.state</c>).</summary>
    public required string StateDir { get; init; }

    /// <summary>Optional allowlist of snapshot directory names to delete (deletes all unprotected backups when null).</summary>
    public IReadOnlyCollection<string>? SnapshotDirs { get; init; }

    /// <summary>Optional injectable filesystem operations.</summary>
    public MigrationFsOps? FsOps { get; init; }
}

/// <summary>Result of <see cref="MigrationSnapshot.DeleteCommittedBackups"/>.</summary>
public sealed record DeleteCommittedBackupsResult(
    IReadOnlyList<string> Deleted,
    IReadOnlyList<string> SkippedProtected,
    long FreedBytes);

/// <summary>
/// Crash-safe pre-migration snapshot and two-phase rollback engine matching <c>@tjalve/minnex-storage</c>
/// byte-for-byte across <c>minnex.storage-contract/1</c>, <c>minnex.migration-journal/1</c>, and
/// <c>minnex.snapshot-manifest/1</c>.
/// </summary>
public static partial class MigrationSnapshot
{
    /// <summary>Directory name inside <c>paths.data</c> holding immutable pre-migration snapshots (<c>.backups</c>).</summary>
    public const string BackupsDirName = ".backups";

    /// <summary>Transaction-owned directory name inside <c>paths.data/.backups/</c> used to stage temporary restore files (<c>.tx-restore</c>).</summary>
    public const string TxRestoreDirName = ".tx-restore";

    /// <summary>Default threshold above which CoW-cloned SQLite files use <c>sqliteMeta</c> instead of full SHA-256 (256 MiB).</summary>
    public const long DefaultCowFullHashThresholdBytes = 256L * 1024 * 1024;

    /// <summary>Default threshold up to which restored SQLite databases run full <c>PRAGMA quick_check</c> (4 GiB); only CoW-cloned databases strictly larger than this use fast header+sampled+schema verification.</summary>
    public const long DefaultSqliteFullQuickCheckThresholdBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>Free-space headroom below which streaming-copy restore verifies the immutable backup and evicts the corrupt target before streaming, bounding peak disk usage to 2x (64 MiB).</summary>
    public const long StreamingRestoreHeadroomBytes = 64L * 1024 * 1024;

    /// <summary>Default streaming copy &amp; hash chunk size (4 MiB).</summary>
    public const int DefaultStreamingChunkBytes = 4 * 1024 * 1024;

    /// <summary>Default throttle interval for streaming progress notifications (200 ms).</summary>
    public const int DefaultProgressIntervalMs = 200;

    /// <summary>Default Phase C free-space multiplier (<c>1.20</c>).</summary>
    public const double DefaultDiskSpaceMultiplier = 1.2;

    /// <summary>Default Phase C free-space safety floor (100 MiB = 104,857,600 bytes).</summary>
    public const long DefaultDiskSpaceSafetyFloorBytes = 104_857_600L;

    /// <summary>Default SQLite <c>PRAGMA busy_timeout</c> (10,000 ms).</summary>
    public const int DefaultSqliteBusyTimeoutMs = 10_000;

    /// <summary>Default Phase A lock retry delays (<c>[250, 500, 1000]</c> ms).</summary>
    public static IReadOnlyList<int> DefaultLockRetryDelaysMs { get; } = [250, 500, 1000];

    /// <summary>Default consecutive boot failure count triggering automatic <c>.prev</c> fallback (<c>2</c>).</summary>
    public const int DefaultAutoFallbackBootFailures = 2;

    /// <summary>Default maximum retained committed snapshots (<c>2</c>).</summary>
    public const int DefaultMaxRetainedCommittedSnapshots = 2;

    /// <summary>Default maximum committed snapshot retention age in days (<c>30</c>).</summary>
    public const int DefaultMaxCommittedSnapshotAgeDays = 30;

    const int SqliteHeaderBytes = 100;
    const int SampledBlockBytes = 65_536;
    const string StagingPrefix = ".staging-";

    static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    /// <summary>Returns <c>paths.data/.backups</c>.</summary>
    public static string BackupsDir(string dataDir) => Path.Combine(dataDir, BackupsDirName);

    /// <summary>Returns <c>paths.data/.backups/.tx-restore</c>.</summary>
    public static string TxRestoreDir(string dataDir) => Path.Combine(BackupsDir(dataDir), TxRestoreDirName);

    /// <summary>Returns <c>paths.state/migration-journal.json</c>.</summary>
    public static string JournalPath(string stateDir) => MigrationJournal.PathIn(stateDir);

    /// <summary>Returns <c>&lt;snapshotFullPath&gt;/snapshot-manifest.json</c>.</summary>
    public static string ManifestPath(string snapshotFullPath) => SnapshotManifest.PathIn(snapshotFullPath);

    /// <summary>Probes native OS Copy-on-Write reflink support for <paramref name="directoryPath"/>.</summary>
    public static CowProbeResult ProbeCowReflink(string directoryPath, MigrationFsOps? fsOps = null, bool forceStreamingFallback = false) =>
        DurableFileIO.ProbeCowReflink(directoryPath, fsOps, forceStreamingFallback);

    /// <summary>
    /// Reads the 100-byte SQLite header and computes <c>headerSha256</c> and <c>sampledBlocksSha256</c>
    /// (SHA-256 over first 64 KiB + middle 64 KiB + last 64 KiB). Returns null if the file is not a SQLite database.
    /// </summary>
    public static SnapshotSqliteMeta? ReadSqliteMeta(string filePath, long? knownSizeBytes = null, MigrationFsOps? fsOps = null)
    {
        using var handle = DurableFileIO.OpenFileHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, fsOps);
        var sizeBytes = knownSizeBytes ?? RandomAccess.GetLength(handle);
        if (sizeBytes < SqliteHeaderBytes) return null;

        Span<byte> header = stackalloc byte[SqliteHeaderBytes];
        var headerRead = ReadExactRange(handle, 0, header);
        if (headerRead < SqliteHeaderBytes || !header[..16].SequenceEqual(SqliteMagic))
        {
            return null;
        }

        var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(16, 2));
        var pageSize = rawPageSize == 1 ? 65_536 : rawPageSize;
        var changeCounter = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(24, 4));
        var pageCount = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(28, 4));
        var userVersion = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(60, 4));
        var headerSha256 = Convert.ToHexStringLower(SHA256.HashData(header));

        var firstLen = (int)Math.Min(SampledBlockBytes, sizeBytes);
        var midOffset = Math.Max(0L, (sizeBytes - SampledBlockBytes) / 2L);
        var midLen = (int)Math.Min(SampledBlockBytes, Math.Max(0L, sizeBytes - midOffset));
        var lastOffset = Math.Max(0L, sizeBytes - SampledBlockBytes);
        var lastLen = (int)Math.Min(SampledBlockBytes, sizeBytes - lastOffset);

        using var sampleHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[SampledBlockBytes];

        AppendSample(handle, sampleHash, buffer, 0, firstLen);
        AppendSample(handle, sampleHash, buffer, midOffset, midLen);
        AppendSample(handle, sampleHash, buffer, lastOffset, lastLen);

        return new SnapshotSqliteMeta(
            userVersion,
            pageSize,
            pageCount,
            changeCounter,
            headerSha256,
            Convert.ToHexStringLower(sampleHash.GetHashAndReset()));
    }

    static int ReadExactRange(SafeFileHandle handle, long offset, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[total..], offset + total);
            if (read == 0) break;
            total += read;
        }

        return total;
    }

    static void AppendSample(SafeFileHandle handle, IncrementalHash hash, byte[] buffer, long offset, int length)
    {
        if (length <= 0) return;
        var read = ReadExactRange(handle, offset, buffer.AsSpan(0, length));
        if (read > 0)
        {
            hash.AppendData(buffer, 0, read);
        }
    }

    /// <summary>Computes a streaming lowercase hex SHA-256 digest without loading the entire file into memory.</summary>
    public static Task<string> ComputeFileSha256Async(
        string filePath,
        int chunkBytes = DefaultStreamingChunkBytes,
        MigrationFsOps? fsOps = null,
        CancellationToken cancellationToken = default)
    {
        var size = Math.Max(4096, chunkBytes);
        var buffer = new byte[size];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var handle = DurableFileIO.OpenFileHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, fsOps);
        long offset = 0;
        while (true)
        {
            ThrowIfCancelled(cancellationToken);
            var read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
            offset += read;
        }

        return Task.FromResult(Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>
    /// Phase A helper: exclusively folds a SQLite database's WAL file with <c>PRAGMA wal_checkpoint(TRUNCATE)</c>,
    /// verifying <c>(busy == 0, log == 0, checkpointed == 0)</c> (or non-WAL <c>(0, -1, -1)</c>) and
    /// <c>&lt;db&gt;-wal</c> absent or 0 bytes across bounded retries (<c>[250, 500, 1000]</c> ms).
    /// Throws <see cref="MigrationLockBusyException"/> with zero mutations if the lock remains contended.
    /// </summary>
    public static async Task<SqliteCheckpointResult> CheckpointDatabaseAsync(
        string dbPath,
        SqliteCheckpointOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new SqliteCheckpointOptions();
        var checkpoint = opts.CheckpointDatabase ?? DefaultCheckpointDatabaseAsync;
        var retryDelays = opts.RetryDelaysMs ?? DefaultLockRetryDelaysMs;
        var maxAttempts = retryDelays.Count + 1;

        Exception? lastCause = null;
        SqliteCheckpointResult? lastResult = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ThrowIfCancelled(cancellationToken);
            var busyDetected = false;
            try
            {
                var result = await checkpoint(dbPath, opts.BusyTimeoutMs, cancellationToken).ConfigureAwait(false);
                lastResult = result;
                var checkpointClean = result.Busy == 0
                    && ((result.Log == 0 && result.Checkpointed == 0) || (result.Log == -1 && result.Checkpointed == -1));
                if (checkpointClean && WalFileIsEmptyOrAbsent(dbPath))
                {
                    return result;
                }

                busyDetected = true;
            }
            catch (Exception ex) when (IsSqliteLockException(ex))
            {
                lastCause = ex;
                busyDetected = true;
            }

            if (busyDetected && attempt < maxAttempts)
            {
                await Task.Delay(retryDelays[attempt - 1], cancellationToken).ConfigureAwait(false);
            }
        }

        var detail = lastResult is not null
            ? $"checkpoint returned (busy={lastResult.Busy}, log={lastResult.Log}, checkpointed={lastResult.Checkpointed})"
            : lastCause is not null
                ? lastCause.Message
                : "database lock remained held";

        throw new MigrationLockBusyException(
            $"Could not acquire exclusive SQLite lock for WAL truncate on {Path.GetFileName(dbPath)} after {maxAttempts} attempts: {detail}",
            maxAttempts,
            dbPath,
            lastCause);
    }

    static Task<SqliteCheckpointResult> DefaultCheckpointDatabaseAsync(string dbPath, int busyTimeoutMs, CancellationToken cancellationToken)
    {
        ThrowIfCancelled(cancellationToken);
        return Task.FromResult(NativeSqlite.CheckpointWalTruncate(dbPath, busyTimeoutMs));
    }

    static Task DefaultVerifySqliteDatabaseAsync(string dbPath, CancellationToken cancellationToken)
    {
        ThrowIfCancelled(cancellationToken);
        NativeSqlite.VerifyQuickCheck(dbPath);
        return Task.CompletedTask;
    }

    static Task DefaultVerifySqliteFastSchemaAsync(string dbPath, long expectedUserVersion, CancellationToken cancellationToken)
    {
        ThrowIfCancelled(cancellationToken);
        NativeSqlite.VerifyFastSchema(dbPath, expectedUserVersion);
        return Task.CompletedTask;
    }

    static bool IsSqliteLockException(Exception ex)
    {
        if (ex is NativeSqliteBusyException) return true;
        var msg = ex.Message;
        return msg.Contains("SQLITE_BUSY", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("SQLITE_LOCKED", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
    }

    static bool WalFileIsEmptyOrAbsent(string dbPath)
    {
        var wal = $"{dbPath}-wal";
        try
        {
            var info = new FileInfo(wal);
            return !info.Exists || info.Length == 0;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
    }

    /// <summary>Executes Phases A, B/C, and D to produce a verified, immutable snapshot inside <c>dataDir/.backups/</c>.</summary>
    public static async Task<CreateMigrationSnapshotResult> CreateAsync(
        CreateMigrationSnapshotOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var contract = options.Contract.Validate();
        var now = (options.Now ?? (() => DateTimeOffset.UtcNow))();

        ThrowIfCancelled(cancellationToken);

        await RunPhaseAWalFoldAsync(
            options.DataDir,
            contract,
            options.CloseConnectionsAsync,
            options.CheckpointDatabase,
            options.SqliteBusyTimeoutMs,
            options.LockRetryDelaysMs,
            options.OnFailpoint,
            options.FsOps,
            cancellationToken).ConfigureAwait(false);

        ThrowIfCancelled(cancellationToken);

        var targets = StorageContract.ResolveBackupTargets(options.DataDir, contract, options.StateDir, options.LogsDir, options.App);
        var preMigrationInventory = StorageContract.CapturePreMigrationInventory(options.DataDir, contract, options.StateDir, options.LogsDir, options.App);
        var totalBytes = targets.Sum(t => t.SizeBytes);
        var maxSingleFileBytes = targets.Count == 0 ? 0L : targets.Max(t => t.SizeBytes);
        var backupsDir = BackupsDir(options.DataDir);
        DurableFileIO.EnsureDirectory(backupsDir, options.FsOps);

        var cowProbe = ProbeCowReflink(backupsDir, options.FsOps, options.ForceStreamingFallback);
        var mode = cowProbe.Supported ? SnapshotMode.CowReflink : SnapshotMode.StreamingCopy;

        if (mode == SnapshotMode.StreamingCopy)
        {
            CheckPreFlightDiskSpace(
                options.DataDir,
                totalBytes,
                maxSingleFileBytes,
                options.DiskSpaceSafetyMultiplier,
                options.HasExplicitDiskSpaceSafetyMultiplier,
                options.DiskSpaceSafetyFloorBytes,
                options.FsOps);
        }

        var snapshotName = options.SnapshotName ?? BuildSnapshotName(options.FromVersion, options.ToVersion, now, backupsDir);
        var built = await ExecuteSnapshotPhasesBCDAsync(
            options.App,
            options.DataDir,
            contract,
            targets,
            preMigrationInventory,
            options.FromVersion,
            options.ToVersion,
            snapshotName,
            mode,
            cowProbe.Strategy,
            options.OnProgress,
            options.OnFailpoint,
            options.CowFullHashThresholdBytes,
            options.StreamingChunkBytes,
            options.ProgressIntervalMs,
            options.FsOps,
            now,
            cancellationToken).ConfigureAwait(false);

        return new CreateMigrationSnapshotResult(built.SnapshotName, built.SnapshotDir, built.Manifest, built.Mode);
    }

    /// <summary>
    /// Idempotently restores whole-state managed files from an immutable snapshot directory back into <c>dataDir</c>.
    /// When a <see cref="StorageContract"/> is supplied (or embedded in <c>snapshot-manifest.json</c>), deletes any
    /// newly created or renamed managed files not present in the snapshot before restoring. Never moves or mutates
    /// files inside <c>snapshotDir</c>: stages temporaries exclusively inside <c>.backups/.tx-restore/</c>, verifies
    /// digest/SQLite metadata, flushes to disk, atomically renames over <c>&lt;target&gt;</c>, removes stale
    /// <c>-wal</c>/<c>-shm</c>/<c>-journal</c> files, and syncs parent directories.
    /// </summary>
    public static async Task<RestoreMigrationSnapshotResult> RestoreAsync(
        RestoreMigrationSnapshotOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var manifest = await SnapshotManifest.ReadAsync(ManifestPath(options.SnapshotDir), cancellationToken).ConfigureAwait(false);
        var effectiveContract = (options.Contract ?? manifest.Contract)?.Validate();
        var backupsDir = BackupsDir(options.DataDir);
        var txRestoreDir = TxRestoreDir(options.DataDir);
        var chunkBytes = Math.Max(4096, options.StreamingChunkBytes);
        var sqliteFullQuickCheckThresholdBytes = options.SqliteFullQuickCheckThresholdBytes;
        var customVerifySqlite = options.VerifySqliteDatabase;

        CowProbeResult cowProbe;
        if (options.ForceStreamingFallback)
        {
            cowProbe = new CowProbeResult(false, CowReflinkStrategy.None);
        }
        else if (options.CowProbe is not null)
        {
            cowProbe = options.CowProbe;
        }
        else if (manifest.Mode == SnapshotMode.CowReflink && DurableFileIO.TryZeroWriteCowHint(backupsDir) is { } hint)
        {
            cowProbe = hint;
        }
        else
        {
            try
            {
                cowProbe = ProbeCowReflink(backupsDir, options.FsOps, forceStreamingFallback: false);
            }
            catch (Exception ex) when (DurableFileIO.IsNoSpaceException(ex) && manifest.Mode == SnapshotMode.CowReflink)
            {
                cowProbe = OperatingSystem.IsMacOS()
                    ? new CowProbeResult(true, CowReflinkStrategy.DarwinCloneFile)
                    : OperatingSystem.IsLinux()
                        ? new CowProbeResult(true, CowReflinkStrategy.LinuxFiclone)
                        : OperatingSystem.IsWindows()
                            ? new CowProbeResult(true, CowReflinkStrategy.WindowsDuplicateExtents)
                            : new CowProbeResult(false, CowReflinkStrategy.None);
            }
        }

        var restoreMode = cowProbe.Supported ? SnapshotMode.CowReflink : SnapshotMode.StreamingCopy;
        var restoredFiles = new List<string>(manifest.Files.Count);
        var sqliteToVerify = new List<(string DbPath, SnapshotManifestFile Entry)>();

        // Reclaim stale SQLite sidecars (-wal/-shm/-journal) from the aborted migration BEFORE restoring any file.
        // On a 0-free-byte volume (for example after SQLITE_FULL), removing the failed WAL frees blocks immediately.
        foreach (var entry in manifest.Files)
        {
            if (entry.Kind == SnapshotFileKind.Sqlite)
            {
                var dstPath = CombineRelativePosix(options.DataDir, entry.RelativePath);
                TryRemoveSqliteSidecars(dstPath, options.FsOps);
            }
        }

        if (effectiveContract is not null)
        {
            foreach (var db in effectiveContract.SqliteDatabases)
            {
                TryRemoveSqliteSidecars(CombineRelativePosix(options.DataDir, db.Path), options.FsOps);
            }
        }

        // Sweep ONLY transaction-owned staging under .backups/.tx-restore (never touch user files by suffix!).
        TrySweepTxRestoreDirectory(backupsDir, options.FsOps);

        // Whole-state rollback: prefer manifest.PreMigrationInventory (removing newly created non-excluded
        // files and directories even outside backupGlobs while preserving pre-existing empty directories,
        // untouched non-backed-up files, .backups/**, and internal migration-journal/lock paths); fall back
        // to contract-scoped cleanup only for legacy manifests lacking preMigrationInventory.
        var protectedFilter = new StorageContract.ProtectedPathFilter(options.DataDir, options.StateDir, options.LogsDir, manifest.App);
        if (manifest.PreMigrationInventory is { } inventory)
        {
            RemoveExtraneousFromInventory(options.DataDir, inventory, effectiveContract, manifest, protectedFilter, options.FsOps);
        }
        else if (effectiveContract is not null)
        {
            RemoveExtraManagedFilesBeforeRestore(options.DataDir, effectiveContract, manifest, protectedFilter, options.FsOps);
        }

        DurableFileIO.EnsureDirectory(txRestoreDir, options.FsOps);

        for (var i = 0; i < manifest.Files.Count; i++)
        {
            var entry = manifest.Files[i];
            if (protectedFilter.IsProtectedFile(entry.RelativePath))
            {
                continue;
            }
            var srcPath = CombineRelativePosix(options.SnapshotDir, entry.RelativePath);
            var dstPath = CombineRelativePosix(options.DataDir, entry.RelativePath);
            var dstParent = Path.GetDirectoryName(dstPath)!;
            var tempRestorePath = Path.Combine(
                txRestoreDir,
                $"restore-{i:D6}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp");

            DurableFileIO.EnsureDirectory(dstParent, options.FsOps);
            DurableFileIO.TryDeleteFile(tempRestorePath, options.FsOps);

            var renamed = false;
            try
            {
                if (restoreMode == SnapshotMode.CowReflink)
                {
                    DurableFileIO.CloneFileCow(srcPath, tempRestorePath, entry.Mode, cowProbe.Strategy, options.FsOps);
                    await VerifyRestoredFileAsync(tempRestorePath, entry, chunkBytes, options.FsOps, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Bounded-peak 2x restore on tight non-CoW volumes:
                    // When free space is smaller than entry.SizeBytes + 64 MiB and dstPath already exists,
                    // FIRST verify the immutable backup srcPath matches manifest size/SHA-256/sqliteMeta,
                    // then evict corrupt dstPath to reclaim its blocks before streaming into .backups/.tx-restore/.
                    if (File.Exists(dstPath))
                    {
                        long? availableBytes = null;
                        try
                        {
                            availableBytes = DurableFileIO.GetAvailableFreeBytes(options.DataDir, options.FsOps);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                        {
                        }

                        if (availableBytes is { } free && free < entry.SizeBytes + StreamingRestoreHeadroomBytes)
                        {
                            await VerifyRestoredFileAsync(srcPath, entry, chunkBytes, options.FsOps, cancellationToken).ConfigureAwait(false);
                            if (entry.Kind == SnapshotFileKind.Sqlite)
                            {
                                TryRemoveSqliteSidecars(dstPath, options.FsOps);
                            }

                            DurableFileIO.DeleteFileIfExists(dstPath, options.FsOps);
                            TrySyncDirectory(dstParent, options.FsOps);
                        }
                    }

                    var (sha256, bytesCopied) = StreamCopyWithSha256(
                        srcPath,
                        tempRestorePath,
                        entry.Mode,
                        entry.RelativePath,
                        chunkBytes,
                        options.FsOps,
                        onChunk: null,
                        cancellationToken: default);

                    if (bytesCopied != entry.SizeBytes)
                    {
                        throw new MigrationSnapshotCorruptException(
                            $"Restored size mismatch for {entry.RelativePath}: expected {entry.SizeBytes}, got {bytesCopied}",
                            entry.RelativePath);
                    }

                    if (entry.Sha256 is not null && !string.Equals(sha256, entry.Sha256, StringComparison.Ordinal))
                    {
                        throw new MigrationSnapshotCorruptException(
                            $"Restored SHA-256 mismatch for {entry.RelativePath}: expected {entry.Sha256}, got {sha256}",
                            entry.RelativePath);
                    }

                    if (entry.SqliteMeta is not null)
                    {
                        VerifyRestoredSqliteMeta(tempRestorePath, entry, bytesCopied, options.FsOps);
                    }

                    DurableFileIO.SetUnixModeSafe(tempRestorePath, entry.Mode, options.FsOps);
                }

                await InvokeFailpointAsync(
                    options.OnFailpoint,
                    FailpointBarrier.DuringRollbackCopy,
                    new FailpointContext(MigrationPhase.RollingBack, entry.RelativePath, i, manifest.Files.Count, tempRestorePath)).ConfigureAwait(false);

                if (entry.Kind == SnapshotFileKind.Sqlite)
                {
                    RemoveSqliteSidecars(dstPath, options.FsOps);
                }

                DurableFileIO.MoveFileWithRetry(tempRestorePath, dstPath, overwrite: true, options.FsOps);
                renamed = true;

                if (entry.Kind == SnapshotFileKind.Sqlite)
                {
                    RemoveSqliteSidecars(dstPath, options.FsOps);
                    if (entry.SizeBytes >= SqliteHeaderBytes)
                    {
                        sqliteToVerify.Add((dstPath, entry));
                    }
                }

                DurableFileIO.SyncDirectory(dstParent, options.FsOps);
                restoredFiles.Add(entry.RelativePath);
            }
            catch (Exception ex)
            {
                if (!renamed && ex is not MigrationFailpointException)
                {
                    DurableFileIO.TryDeleteFile(tempRestorePath, options.FsOps);
                }

                throw;
            }
        }

        SweepTxRestoreDirectory(backupsDir, options.FsOps);

        foreach (var (dbPath, entry) in sqliteToVerify)
        {
            var info = new FileInfo(dbPath);
            var actualSize = info.Exists ? info.Length : -1;
            var meta = actualSize >= SqliteHeaderBytes ? ReadSqliteMeta(dbPath, actualSize, options.FsOps) : null;
            if (meta is null)
            {
                if (entry.SqliteMeta is not null)
                {
                    throw new MigrationVerificationException(
                        $"Restored SQLite header missing or corrupted for {entry.RelativePath}",
                        dbPath);
                }

                continue;
            }

            if (customVerifySqlite is not null)
            {
                await customVerifySqlite(dbPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (entry.SqliteMeta is not null && (actualSize != entry.SizeBytes || !SqliteMetaMatches(meta, entry.SqliteMeta)))
                {
                    throw new MigrationVerificationException(
                        $"Restored SQLite header/sampled-block mismatch for {entry.RelativePath}",
                        dbPath);
                }

                if (restoreMode == SnapshotMode.CowReflink
                    && entry.SizeBytes > sqliteFullQuickCheckThresholdBytes
                    && entry.SqliteMeta is not null)
                {
                    await DefaultVerifySqliteFastSchemaAsync(dbPath, entry.SqliteMeta.UserVersion, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await DefaultVerifySqliteDatabaseAsync(dbPath, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await InvokeFailpointAsync(
            options.OnFailpoint,
            FailpointBarrier.BeforeRollbackComplete,
            new FailpointContext(MigrationPhase.RollingBack)).ConfigureAwait(false);

        return new RestoreMigrationSnapshotResult(manifest, restoredFiles, restoreMode);
    }

    /// <summary>
    /// Runs a crash-safe guarded Category 4 migration:
    /// Phase A (lock + WAL fold) -&gt; Phase B/C (CoW or streaming snapshot) -&gt; Phase D (atomic commit) -&gt;
    /// <c>migrating</c> -&gt; <c>verifying</c> (<c>PRAGMA quick_check</c> + app invariants) -&gt; <c>committed</c>
    /// (or atomic idempotent rollback from immutable snapshot).
    /// </summary>
    public static async Task<RunGuardedMigrationResult> RunGuardedMigrationAsync(
        RunGuardedMigrationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var contract = options.Contract.Validate();
        var nowFn = options.Now ?? (() => DateTimeOffset.UtcNow);
        var journalFile = JournalPath(options.Paths.State);
        var backupsDir = BackupsDir(options.Paths.Data);
        var verifySqlite = options.VerifySqliteDatabase ?? DefaultVerifySqliteDatabaseAsync;

        using var appLock = AcquireMigrationLockIfNeeded(options.App, options.Paths, options.SkipAppLock, options.AppLockBootTime);
        ThrowIfCancelled(cancellationToken);

        // Never overwrite an active uncommitted migration journal; recover it first.
        // If a prior rolled_back journal belongs to a DIFFERENT target version (e.g. broken 0.9.8 rolled back
        // and now fixed 0.9.9 runs), supersede it so future releases are never permanently bricked.
        var existingJournal = await MigrationJournal.ReadAsync(journalFile, cancellationToken).ConfigureAwait(false);
        if (existingJournal is not null
            && existingJournal.Phase == MigrationPhase.RolledBack
            && !string.Equals(existingJournal.ToVersion, options.ToVersion, StringComparison.Ordinal))
        {
            AcknowledgeRolledBackMigration(options.Paths.State, options.FsOps);
            existingJournal = null;
        }

        if (existingJournal is not null && existingJournal.Phase != MigrationPhase.Committed)
        {
            var recovered = await RecoverPendingMigrationOnBootAsync(
                new RecoverPendingMigrationOptions
                {
                    App = options.App,
                    Paths = options.Paths,
                    Contract = contract,
                    VerifySqliteDatabase = options.VerifySqliteDatabase,
                    OnFailpoint = options.OnFailpoint,
                    ForceStreamingFallback = options.ForceStreamingFallback,
                    CowFullHashThresholdBytes = options.CowFullHashThresholdBytes,
                    SqliteFullQuickCheckThresholdBytes = options.SqliteFullQuickCheckThresholdBytes,
                    StreamingChunkBytes = options.StreamingChunkBytes,
                    AutoFallbackBootFailureThreshold = options.AutoFallbackBootFailureThreshold,
                    SkipAppLock = true,
                    FsOps = options.FsOps,
                    Now = nowFn,
                    AutoPruneOnCommit = options.AutoPruneOnCommit,
                },
                cancellationToken).ConfigureAwait(false);

            if (recovered.Outcome is MigrationRecoveryOutcome.RolledBack or MigrationRecoveryOutcome.AutoFallbackPrev)
            {
                var snapFull = Path.Combine(backupsDir, recovered.Journal!.SnapshotDir);
                var existingManifest = await SnapshotManifest.ReadAsync(ManifestPath(snapFull), cancellationToken).ConfigureAwait(false);
                var mappedOutcome = recovered.Outcome == MigrationRecoveryOutcome.AutoFallbackPrev
                    ? GuardedMigrationOutcome.AutoFallbackPrev
                    : GuardedMigrationOutcome.RolledBack;
                return new RunGuardedMigrationResult(mappedOutcome, recovered.Journal, existingManifest, snapFull, recovered.RollbackLogPath);
            }
        }

        // Phase A: close connections & fold WAL cleanly before touching anything else.
        await RunPhaseAWalFoldAsync(
            options.Paths.Data,
            contract,
            options.CloseConnectionsAsync,
            options.CheckpointDatabase,
            options.SqliteBusyTimeoutMs,
            options.LockRetryDelaysMs,
            options.OnFailpoint,
            options.FsOps,
            cancellationToken).ConfigureAwait(false);

        ThrowIfCancelled(cancellationToken);

        var targets = StorageContract.ResolveBackupTargets(options.Paths.Data, contract, options.Paths.State, options.Paths.Logs, options.App);
        var preMigrationInventory = StorageContract.CapturePreMigrationInventory(options.Paths.Data, contract, options.Paths.State, options.Paths.Logs, options.App);
        var totalBytes = targets.Sum(t => t.SizeBytes);
        var maxSingleFileBytes = targets.Count == 0 ? 0L : targets.Max(t => t.SizeBytes);

        var detectedFromSchemas = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var dbEntry in contract.SqliteDatabases)
        {
            var dbPath = CombineRelativePosix(options.Paths.Data, dbEntry.Path);
            try
            {
                if (File.Exists(dbPath))
                {
                    var meta = ReadSqliteMeta(dbPath, fsOps: options.FsOps);
                    if (meta is not null) detectedFromSchemas[dbEntry.Path] = (int)meta.UserVersion;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Missing or unreadable DB before migration.
            }
        }

        var fromSchemaVersions = options.FromSchemaVersions ?? detectedFromSchemas;
        var toSchemaVersions = options.ToSchemaVersions ?? contract.GetSchemaVersions();

        DurableFileIO.EnsureDirectory(backupsDir, options.FsOps);
        var cowProbe = ProbeCowReflink(backupsDir, options.FsOps, options.ForceStreamingFallback);
        var mode = cowProbe.Supported ? SnapshotMode.CowReflink : SnapshotMode.StreamingCopy;

        if (mode == SnapshotMode.StreamingCopy)
        {
            CheckPreFlightDiskSpace(
                options.Paths.Data,
                totalBytes,
                maxSingleFileBytes,
                options.DiskSpaceSafetyMultiplier,
                options.HasExplicitDiskSpaceSafetyMultiplier,
                options.DiskSpaceSafetyFloorBytes,
                options.FsOps);
        }

        var startTime = nowFn();
        var startIso = FormatIsoUtc(startTime);
        var snapshotName = BuildSnapshotName(options.FromVersion, options.ToVersion, startTime, backupsDir);

        var journal = new MigrationJournal
        {
            Format = MigrationJournal.FormatName,
            App = options.App,
            Phase = MigrationPhase.Snapshotting,
            FromVersion = options.FromVersion,
            ToVersion = options.ToVersion,
            FromSchemaVersions = new Dictionary<string, int>(fromSchemaVersions, StringComparer.Ordinal),
            ToSchemaVersions = new Dictionary<string, int>(toSchemaVersions, StringComparer.Ordinal),
            SnapshotDir = snapshotName,
            StartedAt = startIso,
            UpdatedAt = startIso,
            BootFailureCount = 0,
            PrevBinaryPath = options.PrevBinaryPath,
            ActiveBinaryPath = options.ActiveBinaryPath,
            SnapshotMode = mode,
            FailureReason = null,
            RollbackLogPath = null,
            HasPrevBinaryPath = true,
            HasActiveBinaryPath = true,
            HasFailureReason = true,
            HasRollbackLogPath = true,
        };

        void PersistJournal(MigrationJournal next)
        {
            journal = next with { UpdatedAt = FormatIsoUtc(nowFn()) };
            MigrationJournal.Write(journalFile, journal, options.FsOps);
        }

        MigrationJournal.Write(journalFile, journal, options.FsOps);

        InternalSnapshotBuildResult snapshotBuild;
        try
        {
            snapshotBuild = await ExecuteSnapshotPhasesBCDAsync(
                options.App,
                options.Paths.Data,
                contract,
                targets,
                preMigrationInventory,
                options.FromVersion,
                options.ToVersion,
                snapshotName,
                mode,
                cowProbe.Strategy,
                options.OnProgress,
                options.OnFailpoint,
                options.CowFullHashThresholdBytes,
                options.StreamingChunkBytes,
                options.ProgressIntervalMs,
                options.FsOps,
                startTime,
                cancellationToken).ConfigureAwait(false);

            PersistJournal(journal with { Phase = MigrationPhase.SnapshotReady });
            await InvokeFailpointAsync(
                options.OnFailpoint,
                FailpointBarrier.AfterSnapshotReady,
                new FailpointContext(MigrationPhase.SnapshotReady)).ConfigureAwait(false);

            ThrowIfCancelled(cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is not MigrationFailpointException)
            {
                DurableFileIO.TryDeleteDirectoryRecursive(Path.Combine(backupsDir, snapshotName), options.FsOps);
                TrySweepStagingDirectories(backupsDir, options.FsOps);
                TryDeleteJournal(journalFile, options.FsOps);
            }

            if (ex is OperationCanceledException and not MigrationCancelledException)
            {
                throw new MigrationCancelledException();
            }

            throw;
        }

        // Point of no return for cancellation: enter migrating phase.
        PersistJournal(journal with { Phase = MigrationPhase.Migrating });

        var failedPhase = MigrationPhase.Migrating;
        try
        {
            await InvokeFailpointAsync(
                options.OnFailpoint,
                FailpointBarrier.DuringMigration,
                new FailpointContext(MigrationPhase.Migrating)).ConfigureAwait(false);

            await options.MigrateAsync(
                new MigrationRunContext(
                    options.Paths.Data,
                    options.Paths.State,
                    options.Paths.Logs,
                    snapshotBuild.SnapshotDir,
                    snapshotBuild.Manifest),
                CancellationToken.None).ConfigureAwait(false);

            failedPhase = MigrationPhase.Verifying;
            PersistJournal(journal with { Phase = MigrationPhase.Verifying });

            await InvokeFailpointAsync(
                options.OnFailpoint,
                FailpointBarrier.BeforeVerify,
                new FailpointContext(MigrationPhase.Verifying)).ConfigureAwait(false);

            foreach (var dbEntry in contract.SqliteDatabases)
            {
                var dbPath = CombineRelativePosix(options.Paths.Data, dbEntry.Path);
                var info = new FileInfo(dbPath);
                if (!info.Exists || info.Length < SqliteHeaderBytes) continue;
                var meta = ReadSqliteMeta(dbPath, info.Length, options.FsOps);
                if (meta is not null)
                {
                    await verifySqlite(dbPath, CancellationToken.None).ConfigureAwait(false);
                }
            }

            if (options.VerifyAsync is not null)
            {
                await options.VerifyAsync(
                    new MigrationVerifyContext(
                        options.Paths.Data,
                        options.Paths.State,
                        snapshotBuild.SnapshotDir,
                        snapshotBuild.Manifest),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception migrationError)
        {
            if (migrationError is MigrationFailpointException)
            {
                throw;
            }

            PersistJournal(journal with
            {
                Phase = MigrationPhase.RollingBack,
                BootFailureCount = journal.BootFailureCount + 1,
                FailureReason = SanitizeErrorReason(migrationError),
                HasFailureReason = true,
            });

            var restored = await RestoreAsync(
                new RestoreMigrationSnapshotOptions
                {
                    DataDir = options.Paths.Data,
                    SnapshotDir = snapshotBuild.SnapshotDir,
                    Contract = contract,
                    StateDir = options.Paths.State,
                    LogsDir = options.Paths.Logs,
                    VerifySqliteDatabase = options.VerifySqliteDatabase,
                    OnFailpoint = options.OnFailpoint,
                    ForceStreamingFallback = options.ForceStreamingFallback,
                    CowFullHashThresholdBytes = options.CowFullHashThresholdBytes,
                    SqliteFullQuickCheckThresholdBytes = options.SqliteFullQuickCheckThresholdBytes,
                    StreamingChunkBytes = options.StreamingChunkBytes,
                    CowProbe = cowProbe,
                    FsOps = options.FsOps,
                },
                CancellationToken.None).ConfigureAwait(false);

            var restoredSqlites = snapshotBuild.Manifest.Files
                .Where(f => f.Kind == SnapshotFileKind.Sqlite)
                .Select(f => f.RelativePath)
                .ToArray();

            var rollbackLogPath = WriteSanitizedRollbackLog(
                options.Paths.Logs,
                journal,
                failedPhase,
                migrationError,
                restored.RestoredFiles,
                restoredSqlites,
                nowFn(),
                options.FsOps);

            PersistJournal(journal with
            {
                Phase = MigrationPhase.RolledBack,
                RollbackLogPath = rollbackLogPath,
                HasRollbackLogPath = true,
            });

            var outcome = journal.BootFailureCount >= options.AutoFallbackBootFailureThreshold
                ? GuardedMigrationOutcome.AutoFallbackPrev
                : GuardedMigrationOutcome.RolledBack;

            return new RunGuardedMigrationResult(
                outcome,
                journal,
                snapshotBuild.Manifest,
                snapshotBuild.SnapshotDir,
                rollbackLogPath,
                migrationError);
        }

        // Verification passed: commit migration journal.
        PersistJournal(journal with { Phase = MigrationPhase.Committed, FailureReason = null, HasFailureReason = true });

        await InvokeFailpointAsync(
            options.OnFailpoint,
            FailpointBarrier.BeforeCommitCleanup,
            new FailpointContext(MigrationPhase.Committed)).ConfigureAwait(false);

        if (options.AutoPruneOnCommit)
        {
            PruneCommittedBackups(new PruneCommittedBackupsOptions
            {
                DataDir = options.Paths.Data,
                StateDir = options.Paths.State,
                Now = nowFn,
                FsOps = options.FsOps,
            });
        }

        return new RunGuardedMigrationResult(
            GuardedMigrationOutcome.Committed,
            journal,
            snapshotBuild.Manifest,
            snapshotBuild.SnapshotDir,
            RollbackLogPath: null);
    }

    /// <summary>
    /// Boot-time crash-recovery entry point. Inspects <c>paths.state/migration-journal.json</c> and drives any
    /// interrupted migration or rollback deterministically and idempotently to a clean terminal state.
    /// </summary>
    public static async Task<RecoverPendingMigrationResult> RecoverPendingMigrationOnBootAsync(
        RecoverPendingMigrationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var nowFn = options.Now ?? (() => DateTimeOffset.UtcNow);
        var journalFile = JournalPath(options.Paths.State);
        var backupsDir = BackupsDir(options.Paths.Data);

        using var appLock = AcquireMigrationLockIfNeeded(options.App, options.Paths, options.SkipAppLock, options.AppLockBootTime);

        var existing = await MigrationJournal.ReadAsync(journalFile, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            SweepStagingDirectories(backupsDir, options.FsOps);
            SweepTxRestoreDirectory(backupsDir, options.FsOps);
            return new RecoverPendingMigrationResult(MigrationRecoveryOutcome.None, null, null, []);
        }

        var journal = existing;

        void PersistJournal(MigrationJournal next)
        {
            journal = next with { UpdatedAt = FormatIsoUtc(nowFn()) };
            MigrationJournal.Write(journalFile, journal, options.FsOps);
        }

        if (journal.Phase is MigrationPhase.Snapshotting or MigrationPhase.SnapshotReady)
        {
            SweepStagingDirectories(backupsDir, options.FsOps);
            SweepTxRestoreDirectory(backupsDir, options.FsOps);
            DurableFileIO.TryDeleteDirectoryRecursive(Path.Combine(backupsDir, journal.SnapshotDir), options.FsOps);
            TrySyncDirectory(backupsDir, options.FsOps);
            MigrationJournal.Delete(journalFile, options.FsOps);
            return new RecoverPendingMigrationResult(MigrationRecoveryOutcome.AbortedPreMigration, journal, null, []);
        }

        if (journal.Phase == MigrationPhase.Committed)
        {
            SweepStagingDirectories(backupsDir, options.FsOps);
            SweepTxRestoreDirectory(backupsDir, options.FsOps);
            if (options.AutoPruneOnCommit)
            {
                PruneCommittedBackups(new PruneCommittedBackupsOptions
                {
                    DataDir = options.Paths.Data,
                    StateDir = options.Paths.State,
                    Now = nowFn,
                    FsOps = options.FsOps,
                });
            }

            return new RecoverPendingMigrationResult(MigrationRecoveryOutcome.Committed, journal, null, []);
        }

        if (journal.Phase == MigrationPhase.RolledBack)
        {
            PersistJournal(journal with { BootFailureCount = journal.BootFailureCount + 1 });
            var rolledOutcome = journal.BootFailureCount >= options.AutoFallbackBootFailureThreshold
                ? MigrationRecoveryOutcome.AutoFallbackPrev
                : MigrationRecoveryOutcome.RolledBack;
            return new RecoverPendingMigrationResult(rolledOutcome, journal, journal.RollbackLogPath, []);
        }

        // Phase is Migrating, Verifying, or RollingBack -> idempotent rollback from immutable snapshot.
        var failedPhase = journal.Phase;
        var reason = journal.FailureReason ?? $"Process terminated during {failedPhase.ContractName()}";
        PersistJournal(journal with
        {
            Phase = MigrationPhase.RollingBack,
            BootFailureCount = journal.BootFailureCount + 1,
            FailureReason = reason,
            HasFailureReason = true,
        });

        var snapshotFullPath = Path.Combine(backupsDir, journal.SnapshotDir);
        var restored = await RestoreAsync(
            new RestoreMigrationSnapshotOptions
            {
                DataDir = options.Paths.Data,
                SnapshotDir = snapshotFullPath,
                Contract = options.Contract,
                StateDir = options.Paths.State,
                LogsDir = options.Paths.Logs,
                VerifySqliteDatabase = options.VerifySqliteDatabase,
                OnFailpoint = options.OnFailpoint,
                ForceStreamingFallback = options.ForceStreamingFallback,
                CowFullHashThresholdBytes = options.CowFullHashThresholdBytes,
                SqliteFullQuickCheckThresholdBytes = options.SqliteFullQuickCheckThresholdBytes,
                StreamingChunkBytes = options.StreamingChunkBytes,
                FsOps = options.FsOps,
            },
            cancellationToken).ConfigureAwait(false);

        var restoredSqlites = restored.Manifest.Files
            .Where(f => f.Kind == SnapshotFileKind.Sqlite)
            .Select(f => f.RelativePath)
            .ToArray();

        var rollbackLogPath = WriteSanitizedRollbackLog(
            options.Paths.Logs,
            journal,
            failedPhase,
            new InvalidOperationException(reason),
            restored.RestoredFiles,
            restoredSqlites,
            nowFn(),
            options.FsOps);

        PersistJournal(journal with
        {
            Phase = MigrationPhase.RolledBack,
            RollbackLogPath = rollbackLogPath,
            HasRollbackLogPath = true,
        });

        var finalOutcome = journal.BootFailureCount >= options.AutoFallbackBootFailureThreshold
            ? MigrationRecoveryOutcome.AutoFallbackPrev
            : MigrationRecoveryOutcome.RolledBack;

        return new RecoverPendingMigrationResult(finalOutcome, journal, rollbackLogPath, restored.RestoredFiles);
    }

    /// <summary>Clears a <c>rolled_back</c> journal after the user or launcher has acknowledged rollback / restored <c>.prev</c>.</summary>
    public static bool AcknowledgeRolledBackMigration(string stateDir, MigrationFsOps? fsOps = null)
    {
        var journalFile = JournalPath(stateDir);
        var journal = MigrationJournal.Read(journalFile);
        if (journal is null || journal.Phase != MigrationPhase.RolledBack) return false;
        MigrationJournal.Delete(journalFile, fsOps);
        return true;
    }

    /// <summary>
    /// Lists all migration backup snapshots inside <c>dataDir/.backups/</c> (newest first),
    /// marking any snapshot referenced by an uncommitted <c>migration-journal.json</c> as <c>Protected = true</c>.
    /// </summary>
    public static IReadOnlyList<MigrationBackupInfo> ListBackups(string dataDir, string stateDir)
    {
        var backupsDir = BackupsDir(dataDir);
        if (!Directory.Exists(backupsDir)) return [];

        string? protectedSnapshotDir = null;
        try
        {
            var journal = MigrationJournal.Read(JournalPath(stateDir));
            if (journal is not null && journal.Phase != MigrationPhase.Committed)
            {
                protectedSnapshotDir = journal.SnapshotDir;
            }
        }
        catch (Exception ex) when (ex is MigrationSchemaException or IOException or UnauthorizedAccessException)
        {
            // Conservatively protect all snapshots when the journal cannot be parsed.
            protectedSnapshotDir = "*";
        }

        var results = new List<MigrationBackupInfo>();
        DirectoryInfo[] dirs;
        try
        {
            dirs = new DirectoryInfo(backupsDir).GetDirectories();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        foreach (var dir in dirs)
        {
            if (dir.Name.StartsWith(StagingPrefix, StringComparison.Ordinal)
                || string.Equals(dir.Name, TxRestoreDirName, StringComparison.Ordinal))
            {
                continue;
            }
            SnapshotManifest? manifest = null;
            var manifestValid = false;
            try
            {
                manifest = SnapshotManifest.Read(ManifestPath(dir.FullName));
                manifestValid = true;
            }
            catch (Exception ex) when (ex is MigrationSchemaException or IOException or UnauthorizedAccessException)
            {
            }

            var totalBytes = manifest?.TotalBytes ?? ComputeDirectoryBytes(dir.FullName);
            var isProtected = protectedSnapshotDir == "*" || string.Equals(protectedSnapshotDir, dir.Name, StringComparison.Ordinal);
            results.Add(new MigrationBackupInfo(
                dir.Name,
                dir.FullName,
                manifest,
                manifestValid,
                manifest?.CreatedAt,
                manifest?.FromVersion,
                manifest?.ToVersion,
                manifest?.Mode,
                totalBytes,
                isProtected));
        }

        results.Sort((a, b) =>
        {
            var aTime = TryParseTimestampMs(a.CreatedAt);
            var bTime = TryParseTimestampMs(b.CreatedAt);
            var cmp = bTime.CompareTo(aTime);
            return cmp != 0 ? cmp : string.CompareOrdinal(b.Name, a.Name);
        });

        return results;
    }

    /// <summary>
    /// Retention hygiene: retains at most <c>MaxRetained</c> (default 2) most recent committed snapshots
    /// and prunes committed snapshots older than <c>MaxAgeDays</c> (default 30 days).
    /// Never deletes any snapshot referenced by an active uncommitted migration journal.
    /// </summary>
    public static PruneCommittedBackupsResult PruneCommittedBackups(PruneCommittedBackupsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var backupsDir = BackupsDir(options.DataDir);
        var maxRetained = Math.Max(0, options.MaxRetained);
        var maxAgeDays = Math.Max(0, options.MaxAgeDays);
        var now = (options.Now ?? (() => DateTimeOffset.UtcNow))();
        var maxAge = TimeSpan.FromDays(maxAgeDays);

        bool activeSnapshotting;
        bool activeRollingBack;
        try
        {
            var journal = MigrationJournal.Read(JournalPath(options.StateDir));
            activeSnapshotting = journal is not null && journal.Phase == MigrationPhase.Snapshotting;
            activeRollingBack = journal is not null && journal.Phase == MigrationPhase.RollingBack;
        }
        catch (Exception ex) when (ex is MigrationSchemaException or IOException or UnauthorizedAccessException)
        {
            activeSnapshotting = true;
            activeRollingBack = true;
        }

        if (!activeSnapshotting)
        {
            SweepStagingDirectories(backupsDir, options.FsOps);
        }

        if (!activeRollingBack)
        {
            SweepTxRestoreDirectory(backupsDir, options.FsOps);
        }

        var backups = ListBackups(options.DataDir, options.StateDir);
        var deleted = new List<string>();
        var kept = new List<string>();
        long freedBytes = 0;
        var committedRetained = 0;

        foreach (var backup in backups)
        {
            if (backup.Protected)
            {
                kept.Add(backup.Name);
                continue;
            }

            var expired = backup.CreatedAt is not null
                && DateTimeOffset.TryParse(backup.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt)
                && (now - createdAt) > maxAge;

            if (expired || committedRetained >= maxRetained)
            {
                DurableFileIO.DeleteDirectoryRecursiveIfExists(backup.FullPath, options.FsOps);
                deleted.Add(backup.Name);
                freedBytes += backup.TotalBytes;
            }
            else
            {
                committedRetained++;
                kept.Add(backup.Name);
            }
        }

        if (deleted.Count > 0)
        {
            TrySyncDirectory(backupsDir, options.FsOps);
        }

        return new PruneCommittedBackupsResult(deleted, kept, freedBytes);
    }

    /// <summary>
    /// Deletes committed migration backups for <c>Settings -&gt; Storage</c>.
    /// Never deletes a snapshot referenced by an active uncommitted migration journal.
    /// </summary>
    public static DeleteCommittedBackupsResult DeleteCommittedBackups(DeleteCommittedBackupsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var backupsDir = BackupsDir(options.DataDir);
        var filter = options.SnapshotDirs is not null ? new HashSet<string>(options.SnapshotDirs, StringComparer.Ordinal) : null;
        var backups = ListBackups(options.DataDir, options.StateDir);

        var deleted = new List<string>();
        var skippedProtected = new List<string>();
        long freedBytes = 0;

        foreach (var backup in backups)
        {
            if (filter is not null && !filter.Contains(backup.Name)) continue;
            if (backup.Protected)
            {
                skippedProtected.Add(backup.Name);
                continue;
            }

            DurableFileIO.DeleteDirectoryRecursiveIfExists(backup.FullPath, options.FsOps);
            deleted.Add(backup.Name);
            freedBytes += backup.TotalBytes;
        }

        if (deleted.Count > 0)
        {
            TrySyncDirectory(backupsDir, options.FsOps);
        }

        return new DeleteCommittedBackupsResult(deleted, skippedProtected, freedBytes);
    }

    sealed record InternalSnapshotBuildResult(
        string SnapshotName,
        string SnapshotDir,
        string StagingDir,
        SnapshotManifest Manifest,
        SnapshotMode Mode);

    static async Task RunPhaseAWalFoldAsync(
        string dataDir,
        StorageContract contract,
        Func<CancellationToken, Task>? closeConnections,
        SqliteCheckpointDelegate? checkpointDatabase,
        int sqliteBusyTimeoutMs,
        IReadOnlyList<int>? lockRetryDelaysMs,
        FailpointHook? onFailpoint,
        MigrationFsOps? fsOps,
        CancellationToken cancellationToken)
    {
        if (closeConnections is not null)
        {
            await closeConnections(cancellationToken).ConfigureAwait(false);
        }

        await InvokeFailpointAsync(onFailpoint, FailpointBarrier.BeforeWalTruncate, new FailpointContext(MigrationPhase.Snapshotting)).ConfigureAwait(false);

        var checkpointOpts = new SqliteCheckpointOptions
        {
            CheckpointDatabase = checkpointDatabase,
            BusyTimeoutMs = sqliteBusyTimeoutMs,
            RetryDelaysMs = lockRetryDelaysMs,
            FsOps = fsOps,
        };

        foreach (var dbEntry in contract.SqliteDatabases)
        {
            var dbPath = CombineRelativePosix(dataDir, dbEntry.Path);
            if (!File.Exists(dbPath) && !Directory.Exists(dbPath)) continue;
            var info = new FileInfo(dbPath);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Declared SQLite database {dbEntry.Path} is not a regular file.");
            }

            await CheckpointDatabaseAsync(dbPath, checkpointOpts, cancellationToken).ConfigureAwait(false);
        }

        await InvokeFailpointAsync(onFailpoint, FailpointBarrier.AfterWalTruncate, new FailpointContext(MigrationPhase.Snapshotting)).ConfigureAwait(false);
    }

    static async Task<InternalSnapshotBuildResult> ExecuteSnapshotPhasesBCDAsync(
        string app,
        string dataDir,
        StorageContract contract,
        IReadOnlyList<ResolvedBackupTarget> targets,
        SnapshotPreMigrationInventory preMigrationInventory,
        string fromVersion,
        string toVersion,
        string snapshotName,
        SnapshotMode mode,
        CowReflinkStrategy cowStrategy,
        Action<MigrationSnapshotProgress>? onProgress,
        FailpointHook? onFailpoint,
        long cowFullHashThresholdBytes,
        int streamingChunkBytes,
        int progressIntervalMs,
        MigrationFsOps? fsOps,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var backupsDir = BackupsDir(dataDir);
        var stagingDir = Path.Combine(backupsDir, $"{StagingPrefix}{snapshotName}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}");
        var finalSnapshotDir = Path.Combine(backupsDir, snapshotName);

        DurableFileIO.EnsureDirectory(stagingDir, fsOps);

        var totalBytes = targets.Sum(t => t.SizeBytes);
        long copiedBytes = 0;
        long lastProgressTicks = 0;

        void EmitProgress(string currentFile, bool force)
        {
            if (onProgress is null || mode != SnapshotMode.StreamingCopy) return;
            var nowTicks = Environment.TickCount64;
            if (!force && progressIntervalMs > 0 && (nowTicks - lastProgressTicks) < progressIntervalMs) return;
            lastProgressTicks = nowTicks;
            var percent = totalBytes == 0 ? 100 : (int)Math.Min(100, (copiedBytes * 100) / totalBytes);
            onProgress(new MigrationSnapshotProgress(
                "snapshotting",
                "streaming",
                copiedBytes,
                totalBytes,
                percent,
                currentFile,
                Cancellable: true));
        }

        var stagedSubdirs = new HashSet<string>(StringComparer.Ordinal) { stagingDir };
        var manifestFiles = new List<SnapshotManifestFile>(targets.Count);

        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                ThrowIfCancelled(cancellationToken);
                var target = targets[i];
                var dstPath = CombineRelativePosix(stagingDir, target.RelativePath);
                var dstParent = Path.GetDirectoryName(dstPath)!;
                if (stagedSubdirs.Add(dstParent))
                {
                    DurableFileIO.EnsureDirectory(dstParent, fsOps);
                }

                if (mode == SnapshotMode.CowReflink)
                {
                    DurableFileIO.CloneFileCow(target.AbsolutePath, dstPath, target.Mode, cowStrategy, fsOps);
                    string? sha256;
                    SnapshotSqliteMeta? sqliteMeta = null;

                    if (target.Kind == SnapshotFileKind.Sqlite && target.SizeBytes > cowFullHashThresholdBytes)
                    {
                        sqliteMeta = ReadSqliteMeta(dstPath, target.SizeBytes, fsOps);
                        sha256 = null;
                    }
                    else
                    {
                        sha256 = await ComputeFileSha256Async(dstPath, streamingChunkBytes, fsOps, cancellationToken).ConfigureAwait(false);
                        if (target.Kind == SnapshotFileKind.Sqlite && target.SizeBytes >= SqliteHeaderBytes)
                        {
                            sqliteMeta = ReadSqliteMeta(dstPath, target.SizeBytes, fsOps);
                        }
                    }

                    manifestFiles.Add(new SnapshotManifestFile
                    {
                        RelativePath = target.RelativePath,
                        Kind = target.Kind,
                        SizeBytes = target.SizeBytes,
                        Mode = target.Mode,
                        Sha256 = sha256,
                        IncludeSha256WhenNull = true,
                        CowReflink = true,
                        SqliteMeta = sqliteMeta,
                    });
                }
                else
                {
                    EmitProgress(target.RelativePath, force: i == 0);
                    var (sha256, _) = StreamCopyWithSha256(
                        target.AbsolutePath,
                        dstPath,
                        target.Mode,
                        target.RelativePath,
                        streamingChunkBytes,
                        fsOps,
                        (delta, file) =>
                        {
                            copiedBytes += delta;
                            EmitProgress(file, force: false);
                        },
                        cancellationToken);

                    DurableFileIO.SetUnixModeSafe(dstPath, target.Mode, fsOps);
                    SnapshotSqliteMeta? sqliteMeta = null;
                    if (target.Kind == SnapshotFileKind.Sqlite && target.SizeBytes >= SqliteHeaderBytes)
                    {
                        sqliteMeta = ReadSqliteMeta(dstPath, target.SizeBytes, fsOps);
                    }

                    manifestFiles.Add(new SnapshotManifestFile
                    {
                        RelativePath = target.RelativePath,
                        Kind = target.Kind,
                        SizeBytes = target.SizeBytes,
                        Mode = target.Mode,
                        Sha256 = sha256,
                        IncludeSha256WhenNull = true,
                        CowReflink = false,
                        SqliteMeta = sqliteMeta,
                    });

                    EmitProgress(target.RelativePath, force: i == targets.Count - 1);
                }

                await InvokeFailpointAsync(
                    onFailpoint,
                    FailpointBarrier.DuringSnapshotCopy,
                    new FailpointContext(MigrationPhase.Snapshotting, target.RelativePath, i, targets.Count)).ConfigureAwait(false);
            }

            // Sync every staging subdirectory deepest-first.
            var sortedDirs = stagedSubdirs.OrderByDescending(d => d.Length).ToArray();
            foreach (var dir in sortedDirs)
            {
                DurableFileIO.SyncDirectory(dir, fsOps);
            }

            ThrowIfCancelled(cancellationToken);

            var manifest = new SnapshotManifest
            {
                Format = SnapshotManifest.FormatName,
                App = app,
                FromVersion = fromVersion,
                ToVersion = toVersion,
                CreatedAt = FormatIsoUtc(now),
                Mode = mode,
                TotalBytes = totalBytes,
                Files = manifestFiles,
                Contract = contract,
                PreMigrationInventory = preMigrationInventory,
            };

            await InvokeFailpointAsync(
                onFailpoint,
                FailpointBarrier.BeforeManifestCommit,
                new FailpointContext(MigrationPhase.Snapshotting)).ConfigureAwait(false);

            SnapshotManifest.Write(ManifestPath(stagingDir), manifest, fsOps);
            DurableFileIO.SyncDirectory(stagingDir, fsOps);

            ThrowIfCancelled(cancellationToken);

            await InvokeFailpointAsync(
                onFailpoint,
                FailpointBarrier.BeforeSnapshotRename,
                new FailpointContext(MigrationPhase.Snapshotting)).ConfigureAwait(false);

            DurableFileIO.MoveDirectoryWithRetry(stagingDir, finalSnapshotDir, fsOps);
            DurableFileIO.SyncDirectory(backupsDir, fsOps);

            return new InternalSnapshotBuildResult(snapshotName, finalSnapshotDir, stagingDir, manifest, mode);
        }
        catch (Exception ex)
        {
            // Preserve staging on simulated hard crash (failpoint) so crash recovery sees true on-disk state.
            if (ex is not MigrationFailpointException)
            {
                DurableFileIO.TryDeleteDirectoryRecursive(stagingDir, fsOps);
            }

            throw;
        }
    }

    static (string Sha256, long BytesCopied) StreamCopyWithSha256(
        string sourcePath,
        string destinationPath,
        int unixMode,
        string relativePath,
        int chunkBytes,
        MigrationFsOps? fsOps,
        Action<long, string>? onChunk,
        CancellationToken cancellationToken)
    {
        var bufferSize = Math.Max(4096, chunkBytes);
        var buffer = new byte[bufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var completed = false;
        try
        {
            using (var srcHandle = DurableFileIO.OpenFileHandle(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, fsOps))
            using (var dstHandle = DurableFileIO.OpenFileHandle(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, fsOps))
            {
                long offset = 0;
                while (true)
                {
                    ThrowIfCancelled(cancellationToken);
                    var read = RandomAccess.Read(srcHandle, buffer, offset);
                    if (read == 0) break;

                    var slice = buffer.AsSpan(0, read);
                    hash.AppendData(slice);
                    ThrowIfCancelled(cancellationToken);
                    fsOps?.BeforeStreamWrite?.Invoke(destinationPath, offset, read);
                    RandomAccess.Write(dstHandle, slice, offset);
                    offset += read;
                    onChunk?.Invoke(read, relativePath);
                }

                DurableFileIO.FlushHandle(dstHandle, fsOps);
                completed = true;
                return (Convert.ToHexStringLower(hash.GetHashAndReset()), offset);
            }
        }
        finally
        {
            if (completed)
            {
                DurableFileIO.SetUnixModeSafe(destinationPath, unixMode, fsOps);
            }
            else
            {
                DurableFileIO.TryDeleteFile(destinationPath, fsOps);
            }
        }
    }

    internal static long ComputeStreamingCopyRequiredFreeBytes(
        long totalBackupBytes,
        long maxSingleFileBytes,
        double multiplier,
        bool hasExplicitMultiplier,
        long floorBytes)
    {
        if (hasExplicitMultiplier)
        {
            return (long)Math.Ceiling(totalBackupBytes * multiplier) + floorBytes;
        }

        var headroom = Math.Max((long)Math.Ceiling(totalBackupBytes * 0.2), floorBytes);
        return totalBackupBytes + maxSingleFileBytes + headroom;
    }

    static void CheckPreFlightDiskSpace(
        string dataDir,
        long totalBackupBytes,
        long maxSingleFileBytes,
        double multiplier,
        bool hasExplicitMultiplier,
        long floorBytes,
        MigrationFsOps? fsOps)
    {
        var availableBytes = DurableFileIO.GetAvailableFreeBytes(dataDir, fsOps);
        var requiredBytes = ComputeStreamingCopyRequiredFreeBytes(
            totalBackupBytes,
            maxSingleFileBytes,
            multiplier,
            hasExplicitMultiplier,
            floorBytes);
        if (availableBytes < requiredBytes)
        {
            throw new MigrationInsufficientDiskSpaceException(requiredBytes, availableBytes, requiredBytes - availableBytes);
        }
    }

    static void RemoveExtraneousFromInventory(
        string dataDir,
        SnapshotPreMigrationInventory inventory,
        StorageContract? contract,
        SnapshotManifest manifest,
        StorageContract.ProtectedPathFilter protectedFilter,
        MigrationFsOps? fsOps)
    {
        var excludeMatchers = (contract?.ExcludeGlobs ?? [])
            .Select(StorageContract.CompileRelativeGlob)
            .ToArray();
        var sqliteSet = new HashSet<string>(
            contract?.SqliteDatabases.Select(db => db.Path) ?? [],
            StringComparer.Ordinal);
        foreach (var entry in manifest.Files)
        {
            if (entry.Kind == SnapshotFileKind.Sqlite)
            {
                sqliteSet.Add(entry.RelativePath);
            }
        }

        foreach (var dbRel in sqliteSet)
        {
            TryRemoveSqliteSidecars(CombineRelativePosix(dataDir, dbRel), fsOps);
        }

        var allowedFiles = new HashSet<string>(inventory.Files, StringComparer.Ordinal);
        var allowedDirs = new HashSet<string>(inventory.Dirs, StringComparer.Ordinal);
        foreach (var f in manifest.Files)
        {
            allowedFiles.Add(f.RelativePath);
            var slash = f.RelativePath.LastIndexOf('/');
            while (slash > 0)
            {
                var dir = f.RelativePath[..slash];
                allowedDirs.Add(dir);
                slash = dir.LastIndexOf('/');
            }
        }

        foreach (var f in inventory.Files)
        {
            var slash = f.LastIndexOf('/');
            while (slash > 0)
            {
                var dir = f[..slash];
                allowedDirs.Add(dir);
                slash = dir.LastIndexOf('/');
            }
        }

        var rootFull = Path.GetFullPath(dataDir);
        var dirsToSync = new HashSet<string>(StringComparer.Ordinal);
        var extraneousDirs = new List<(string Rel, string Abs)>();

        void Walk(string absDir, string relPrefix)
        {
            DirectoryInfo dirInfo;
            FileSystemInfo[] entries;
            try
            {
                dirInfo = new DirectoryInfo(absDir);
                if (!dirInfo.Exists) return;
                entries = dirInfo.GetFileSystemInfos();
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var rel = relPrefix.Length == 0 ? entry.Name : $"{relPrefix}/{entry.Name}";

                if (entry is DirectoryInfo subDir)
                {
                    if (protectedFilter.IsProtectedDir(rel)) continue;
                    if (excludeMatchers.Any(m => m.IsMatch(rel) || m.IsMatch($"{rel}/"))) continue;
                    Walk(subDir.FullName, rel);
                    if (!allowedDirs.Contains(rel) && !protectedFilter.ContainsProtectedDescendant(rel))
                    {
                        extraneousDirs.Add((rel, subDir.FullName));
                    }
                    continue;
                }

                if (entry is not FileInfo fileInfo) continue;
                if (protectedFilter.IsProtectedFile(rel)) continue;
                if (StorageContract.IsTransientOrSidecar(rel, sqliteSet))
                {
                    DurableFileIO.DeleteFileIfExists(fileInfo.FullName, fsOps);
                    continue;
                }
                if (excludeMatchers.Any(m => m.IsMatch(rel))) continue;

                if (!allowedFiles.Contains(rel))
                {
                    DurableFileIO.DeleteFileIfExists(fileInfo.FullName, fsOps);
                    var parent = Path.GetDirectoryName(fileInfo.FullName);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        dirsToSync.Add(parent);
                    }
                }
            }
        }

        Walk(rootFull, "");

        // Remove newly created directories deepest-first; pre-existing empty dirs in allowedDirs are preserved.
        extraneousDirs.Sort((a, b) =>
        {
            var depthCmp = b.Rel.Count(c => c == '/').CompareTo(a.Rel.Count(c => c == '/'));
            return depthCmp != 0 ? depthCmp : string.CompareOrdinal(a.Rel, b.Rel);
        });

        foreach (var (_, absDir) in extraneousDirs)
        {
            try
            {
                var dirInfo = new DirectoryInfo(absDir);
                if (!dirInfo.Exists || dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (!Directory.EnumerateFileSystemEntries(absDir).Any())
                {
                    Directory.Delete(absDir, recursive: false);
                    var parent = Path.GetDirectoryName(absDir);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        dirsToSync.Add(parent);
                    }
                    dirsToSync.Remove(absDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // Re-ensure any pre-existing empty directories that the failed migration may have removed.
        foreach (var dirRel in inventory.Dirs)
        {
            var absDir = CombineRelativePosix(dataDir, dirRel);
            if (!Directory.Exists(absDir))
            {
                DurableFileIO.EnsureDirectory(absDir, fsOps);
                var parent = Path.GetDirectoryName(absDir);
                if (!string.IsNullOrEmpty(parent))
                {
                    dirsToSync.Add(parent);
                }
            }
        }

        foreach (var dir in dirsToSync.OrderByDescending(d => d.Length))
        {
            if (Directory.Exists(dir))
            {
                TrySyncDirectory(dir, fsOps);
            }
        }
    }

    static void RemoveExtraManagedFilesBeforeRestore(
        string dataDir,
        StorageContract contract,
        SnapshotManifest manifest,
        StorageContract.ProtectedPathFilter protectedFilter,
        MigrationFsOps? fsOps)
    {
        var manifestPaths = new HashSet<string>(manifest.Files.Select(f => f.RelativePath), StringComparer.Ordinal);
        var snapshotAncestorDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in manifest.Files)
        {
            var slash = f.RelativePath.LastIndexOf('/');
            while (slash > 0)
            {
                var dir = f.RelativePath[..slash];
                snapshotAncestorDirs.Add(dir);
                slash = dir.LastIndexOf('/');
            }
        }

        var currentTargets = StorageContract.ResolveBackupTargets(dataDir, contract);
        var prunableRelDirs = new HashSet<string>(StringComparer.Ordinal);
        var dirsToSync = new HashSet<string>(StringComparer.Ordinal);

        foreach (var target in currentTargets)
        {
            if (manifestPaths.Contains(target.RelativePath)) continue;
            if (protectedFilter.IsProtectedFile(target.RelativePath)) continue;

            if (target.Kind == SnapshotFileKind.Sqlite)
            {
                TryRemoveSqliteSidecars(target.AbsolutePath, fsOps);
            }

            DurableFileIO.DeleteFileIfExists(target.AbsolutePath, fsOps);
            var parent = Path.GetDirectoryName(target.AbsolutePath);
            if (!string.IsNullOrEmpty(parent))
            {
                dirsToSync.Add(parent);
            }

            var slash = target.RelativePath.LastIndexOf('/');
            while (slash > 0)
            {
                var relDir = target.RelativePath[..slash];
                prunableRelDirs.Add(relDir);
                slash = relDir.LastIndexOf('/');
            }
        }

        foreach (var relDir in prunableRelDirs.OrderByDescending(d => d.Length))
        {
            if (snapshotAncestorDirs.Contains(relDir)) continue;
            if (protectedFilter.IsProtectedDir(relDir) || protectedFilter.ContainsProtectedDescendant(relDir)) continue;

            var absDir = CombineRelativePosix(dataDir, relDir);
            try
            {
                var dirInfo = new DirectoryInfo(absDir);
                if (!dirInfo.Exists || dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (!Directory.EnumerateFileSystemEntries(absDir).Any())
                {
                    Directory.Delete(absDir, recursive: false);
                    var parent = Path.GetDirectoryName(absDir);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        dirsToSync.Add(parent);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        foreach (var dir in dirsToSync.OrderByDescending(d => d.Length))
        {
            if (Directory.Exists(dir))
            {
                TrySyncDirectory(dir, fsOps);
            }
        }
    }

    static async Task VerifyRestoredFileAsync(
        string restoringPath,
        SnapshotManifestFile entry,
        int chunkBytes,
        MigrationFsOps? fsOps,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(restoringPath);
        if (!info.Exists || info.Length != entry.SizeBytes)
        {
            var actualSize = info.Exists ? info.Length : -1;
            throw new MigrationSnapshotCorruptException(
                $"Restored size mismatch for {entry.RelativePath}: expected {entry.SizeBytes}, got {actualSize}",
                entry.RelativePath);
        }

        if (entry.Sha256 is not null)
        {
            var actualSha = await ComputeFileSha256Async(restoringPath, chunkBytes, fsOps, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualSha, entry.Sha256, StringComparison.Ordinal))
            {
                throw new MigrationSnapshotCorruptException(
                    $"Restored SHA-256 mismatch for {entry.RelativePath}: expected {entry.Sha256}, got {actualSha}",
                    entry.RelativePath);
            }
        }

        if (entry.SqliteMeta is not null)
        {
            VerifyRestoredSqliteMeta(restoringPath, entry, info.Length, fsOps);
        }
    }

    static bool SqliteMetaMatches(SnapshotSqliteMeta actual, SnapshotSqliteMeta expected) =>
        string.Equals(actual.HeaderSha256, expected.HeaderSha256, StringComparison.Ordinal)
        && string.Equals(actual.SampledBlocksSha256, expected.SampledBlocksSha256, StringComparison.Ordinal)
        && actual.UserVersion == expected.UserVersion
        && actual.PageSize == expected.PageSize
        && actual.PageCount == expected.PageCount
        && actual.ChangeCounter == expected.ChangeCounter;

    static void VerifyRestoredSqliteMeta(string restoringPath, SnapshotManifestFile entry, long sizeBytes, MigrationFsOps? fsOps)
    {
        var actualMeta = ReadSqliteMeta(restoringPath, sizeBytes, fsOps);
        var expected = entry.SqliteMeta!;
        if (actualMeta is null || !SqliteMetaMatches(actualMeta, expected))
        {
            throw new MigrationSnapshotCorruptException(
                $"Restored SQLite header/sampled-block mismatch for {entry.RelativePath}",
                entry.RelativePath);
        }
    }

    static AppLock? AcquireMigrationLockIfNeeded(string app, MigrationPaths paths, bool skipAppLock, DateTimeOffset? bootTime)
    {
        if (skipAppLock) return null;
        try
        {
            return MinnexStorage.AcquireAppLock(app, paths.Data, paths.State, bootTime);
        }
        catch (AppLockedException ex)
        {
            throw new MigrationLockBusyException(ex.Message, attempts: 1, innerException: ex);
        }
    }

    static void ThrowIfCancelled(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            throw new MigrationCancelledException();
        }
    }

    static Task InvokeFailpointAsync(FailpointHook? hook, FailpointBarrier barrier, FailpointContext context) =>
        hook is null ? Task.CompletedTask : hook(barrier, context);

    static string CombineRelativePosix(string baseDir, string relativePosixPath)
    {
        var parts = relativePosixPath.Split('/');
        var all = new string[parts.Length + 1];
        all[0] = baseDir;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return Path.Combine(all);
    }

    static string FormatIsoUtc(DateTimeOffset date) =>
        date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    static string FormatUtcCompact(DateTimeOffset date) =>
        date.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    [GeneratedRegex("[^0-9A-Za-z._-]+")]
    private static partial Regex UnsafeVersionSegmentPattern();

    [GeneratedRegex(@"[A-Za-z]:\\[^\s'""]+")]
    private static partial Regex WindowsPathScrubPattern();

    [GeneratedRegex(@"/(?:Users|home|private|var|tmp|opt|Volumes)/[^\s'""]+")]
    private static partial Regex PosixPathScrubPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceCollapsePattern();

    static string SanitizeVersionSegment(string version) => UnsafeVersionSegmentPattern().Replace(version, "_");

    static string BuildSnapshotName(string fromVersion, string toVersion, DateTimeOffset now, string backupsDir)
    {
        var baseName = $"pre-v{SanitizeVersionSegment(fromVersion)}-to-v{SanitizeVersionSegment(toVersion)}-{FormatUtcCompact(now)}";
        if (!Directory.Exists(Path.Combine(backupsDir, baseName)) && !File.Exists(Path.Combine(backupsDir, baseName)))
        {
            return baseName;
        }

        return $"{baseName}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}";
    }

    static void RemoveSqliteSidecars(string dbPath, MigrationFsOps? fsOps)
    {
        DurableFileIO.DeleteFileIfExists($"{dbPath}-wal", fsOps);
        DurableFileIO.DeleteFileIfExists($"{dbPath}-shm", fsOps);
        DurableFileIO.DeleteFileIfExists($"{dbPath}-journal", fsOps);
    }

    static void TryRemoveSqliteSidecars(string dbPath, MigrationFsOps? fsOps)
    {
        DurableFileIO.TryDeleteFile($"{dbPath}-wal", fsOps);
        DurableFileIO.TryDeleteFile($"{dbPath}-shm", fsOps);
        DurableFileIO.TryDeleteFile($"{dbPath}-journal", fsOps);
    }

    static void SweepTxRestoreDirectory(string backupsDir, MigrationFsOps? fsOps)
    {
        var txRestoreDir = Path.Combine(backupsDir, TxRestoreDirName);
        if (!Directory.Exists(txRestoreDir)) return;
        DurableFileIO.TryDeleteDirectoryRecursive(txRestoreDir, fsOps);
        TrySyncDirectory(backupsDir, fsOps);
    }

    static void TrySweepTxRestoreDirectory(string backupsDir, MigrationFsOps? fsOps)
    {
        try
        {
            SweepTxRestoreDirectory(backupsDir, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void SweepStagingDirectories(string backupsDir, MigrationFsOps? fsOps)
    {
        DirectoryInfo[] dirs;
        try
        {
            if (!Directory.Exists(backupsDir)) return;
            dirs = new DirectoryInfo(backupsDir).GetDirectories();
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        var removedAny = false;
        foreach (var dir in dirs)
        {
            if (dir.Name.StartsWith(StagingPrefix, StringComparison.Ordinal))
            {
                DurableFileIO.TryDeleteDirectoryRecursive(dir.FullName, fsOps);
                removedAny = true;
            }
        }

        if (removedAny) TrySyncDirectory(backupsDir, fsOps);
    }

    static void TrySweepStagingDirectories(string backupsDir, MigrationFsOps? fsOps)
    {
        try
        {
            SweepStagingDirectories(backupsDir, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void TryDeleteJournal(string journalFile, MigrationFsOps? fsOps)
    {
        try
        {
            MigrationJournal.Delete(journalFile, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static void TrySyncDirectory(string dir, MigrationFsOps? fsOps)
    {
        try
        {
            DurableFileIO.SyncDirectory(dir, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    static string SanitizeErrorReason(Exception error)
    {
        var raw = $"{error.GetType().Name}: {error.Message}";
        var singleLine = WhitespaceCollapsePattern().Replace(raw, " ").Trim();
        var scrubbed = WindowsPathScrubPattern().Replace(singleLine, "<path>");
        scrubbed = PosixPathScrubPattern().Replace(scrubbed, "<path>");
        return scrubbed.Length > 240 ? $"{scrubbed[..237]}..." : scrubbed;
    }

    static string ExtractErrorCode(Exception error) => error switch
    {
        MigrationLockBusyException e => e.Code,
        MigrationInsufficientDiskSpaceException e => e.Code,
        MigrationCancelledException e => e.Code,
        MigrationSnapshotCorruptException e => e.Code,
        MigrationVerificationException e => e.Code,
        MigrationFailpointException e => e.Code,
        MigrationSchemaException e => e.Code,
        StorageContractException e => e.Code,
        NativeSqliteBusyException e => $"SQLITE_{e.ErrCode}",
        _ when DurableFileIO.IsNoSpaceException(error) => "ENOSPC",
        _ => error.GetType().Name,
    };

    static string? WriteSanitizedRollbackLog(
        string logsDir,
        MigrationJournal journal,
        MigrationPhase failedPhase,
        Exception error,
        IReadOnlyList<string> restoredFiles,
        IReadOnlyList<string> restoredSqliteDatabases,
        DateTimeOffset now,
        MigrationFsOps? fsOps)
    {
        var baseName = $"migration-rollback-{FormatUtcCompact(now)}";
        var filename = File.Exists(Path.Combine(logsDir, $"{baseName}.log"))
            ? $"{baseName}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}.log"
            : $"{baseName}.log";
        var logPath = Path.Combine(logsDir, filename);

        var fromSchemasJson = new JsonObject();
        foreach (var (k, v) in journal.FromSchemaVersions) fromSchemasJson[k] = v;

        var toSchemasJson = new JsonObject();
        foreach (var (k, v) in journal.ToSchemaVersions) toSchemasJson[k] = v;

        var sqlitesArr = new JsonArray();
        foreach (var s in restoredSqliteDatabases) sqlitesArr.Add((JsonNode?)JsonValue.Create(s));

        var lines = string.Join(
            '\n',
            $"timestamp={FormatIsoUtc(now)}",
            $"app={journal.App}",
            $"fromVersion={journal.FromVersion}",
            $"toVersion={journal.ToVersion}",
            $"fromSchemaVersions={fromSchemasJson.ToJsonString()}",
            $"toSchemaVersions={toSchemasJson.ToJsonString()}",
            $"failedPhase={failedPhase.ContractName()}",
            $"bootFailureCount={journal.BootFailureCount}",
            $"snapshotDir={journal.SnapshotDir}",
            $"snapshotMode={journal.SnapshotMode?.ContractName() ?? "unknown"}",
            $"errorCode={ExtractErrorCode(error)}",
            $"reason={SanitizeErrorReason(error)}",
            $"restoredFileCount={restoredFiles.Count}",
            $"restoredSqliteDatabases={sqlitesArr.ToJsonString()}",
            "");

        try
        {
            DurableFileIO.WriteTextDurable(logPath, lines, fsOps: fsOps);
            return logPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static long ComputeDirectoryBytes(string dir)
    {
        long total = 0;
        FileSystemInfo[] entries;
        try
        {
            entries = new DirectoryInfo(dir).GetFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (var entry in entries)
        {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (entry is DirectoryInfo sub)
            {
                total += ComputeDirectoryBytes(sub.FullName);
            }
            else if (entry is FileInfo file)
            {
                try
                {
                    total += file.Length;
                }
                catch (IOException)
                {
                }
            }
        }

        return total;
    }

    static long TryParseTimestampMs(string? iso)
    {
        if (iso is null) return 0;
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.ToUnixTimeMilliseconds()
            : 0;
    }
}
