using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage;

/// <summary>Crash-safe two-phase migration journal state (<c>minnex.migration-journal/1</c>).</summary>
public enum MigrationPhase
{
    /// <summary>Creating pre-migration backup snapshot in staging.</summary>
    Snapshotting,

    /// <summary>Snapshot atomically committed into <c>.backups/</c>; migration has not started.</summary>
    SnapshotReady,

    /// <summary>Schema and data migration in progress.</summary>
    Migrating,

    /// <summary>Running <c>PRAGMA quick_check</c> and app verification invariants.</summary>
    Verifying,

    /// <summary>Restoring pre-migration state idempotently from immutable snapshot.</summary>
    RollingBack,

    /// <summary>Data restored cleanly; awaiting user acknowledgement or <c>.prev</c> relaunch.</summary>
    RolledBack,

    /// <summary>Migration verified and committed.</summary>
    Committed,
}

/// <summary>How a pre-migration snapshot was captured.</summary>
public enum SnapshotMode
{
    /// <summary>Native OS Copy-on-Write reflink snapshot.</summary>
    CowReflink,

    /// <summary>Non-CoW streaming copy with single-pass SHA-256.</summary>
    StreamingCopy,
}

/// <summary>File category recorded in <c>snapshot-manifest.json</c>.</summary>
public enum SnapshotFileKind
{
    /// <summary>Declared SQLite database file.</summary>
    Sqlite,

    /// <summary>Plain user file.</summary>
    Plain,
}

/// <summary>Extension methods converting migration enums to and from their JSON wire strings.</summary>
public static class MigrationWireNames
{
    /// <summary>Wire string for <see cref="MigrationPhase"/>.</summary>
    public static string ContractName(this MigrationPhase phase) => phase switch
    {
        MigrationPhase.Snapshotting => "snapshotting",
        MigrationPhase.SnapshotReady => "snapshot_ready",
        MigrationPhase.Migrating => "migrating",
        MigrationPhase.Verifying => "verifying",
        MigrationPhase.RollingBack => "rolling_back",
        MigrationPhase.RolledBack => "rolled_back",
        MigrationPhase.Committed => "committed",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "Unknown migration phase."),
    };

    /// <summary>Parses a wire string into <see cref="MigrationPhase"/>.</summary>
    public static bool TryParsePhase(string? value, out MigrationPhase phase)
    {
        switch (value)
        {
            case "snapshotting": phase = MigrationPhase.Snapshotting; return true;
            case "snapshot_ready": phase = MigrationPhase.SnapshotReady; return true;
            case "migrating": phase = MigrationPhase.Migrating; return true;
            case "verifying": phase = MigrationPhase.Verifying; return true;
            case "rolling_back": phase = MigrationPhase.RollingBack; return true;
            case "rolled_back": phase = MigrationPhase.RolledBack; return true;
            case "committed": phase = MigrationPhase.Committed; return true;
            default: phase = default; return false;
        }
    }

    /// <summary>Wire string for <see cref="SnapshotMode"/>.</summary>
    public static string ContractName(this SnapshotMode mode) => mode switch
    {
        SnapshotMode.CowReflink => "cow-reflink",
        SnapshotMode.StreamingCopy => "streaming-copy",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown snapshot mode."),
    };

    /// <summary>Parses a wire string into <see cref="SnapshotMode"/>.</summary>
    public static bool TryParseSnapshotMode(string? value, out SnapshotMode mode)
    {
        switch (value)
        {
            case "cow-reflink": mode = SnapshotMode.CowReflink; return true;
            case "streaming-copy": mode = SnapshotMode.StreamingCopy; return true;
            default: mode = default; return false;
        }
    }

    /// <summary>Wire string for <see cref="SnapshotFileKind"/>.</summary>
    public static string ContractName(this SnapshotFileKind kind) => kind switch
    {
        SnapshotFileKind.Sqlite => "sqlite",
        SnapshotFileKind.Plain => "plain",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown snapshot file kind."),
    };

    /// <summary>Parses a wire string into <see cref="SnapshotFileKind"/>.</summary>
    public static bool TryParseSnapshotFileKind(string? value, out SnapshotFileKind kind)
    {
        switch (value)
        {
            case "sqlite": kind = SnapshotFileKind.Sqlite; return true;
            case "plain": kind = SnapshotFileKind.Plain; return true;
            default: kind = default; return false;
        }
    }
}

/// <summary>Error thrown when <c>migration-journal.json</c> or <c>snapshot-manifest.json</c> violates its wire schema.</summary>
public sealed class MigrationSchemaException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationSchemaException(string code, string message) : base(message) => Code = code;

    /// <summary><c>invalid-migration-journal</c> or <c>invalid-snapshot-manifest</c>.</summary>
    public string Code { get; }
}

/// <summary>
/// Fast SQLite integrity metadata stored in <c>snapshot-manifest.json</c>: 100-byte header fields + SHA-256
/// over the 100-byte header and sampled first/middle/last 64 KiB blocks.
/// </summary>
public sealed record SnapshotSqliteMeta(
    long UserVersion,
    int PageSize,
    long PageCount,
    long ChangeCounter,
    string HeaderSha256,
    string SampledBlocksSha256);

/// <summary>A single file entry inside <c>snapshot-manifest.json</c>.</summary>
public sealed record SnapshotManifestFile
{
    /// <summary>Relative POSIX path inside <c>paths.data</c>.</summary>
    public required string RelativePath { get; init; }

    /// <summary>Whether the file is a declared SQLite database or plain file.</summary>
    public required SnapshotFileKind Kind { get; init; }

    /// <summary>Exact file size in bytes.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>POSIX mode bits masked to <c>0o777</c>.</summary>
    public required int Mode { get; init; }

    /// <summary>Lowercase 64-char hex SHA-256 digest, or null for large (&gt; 256 MiB) CoW-cloned SQLite databases.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Whether <c>sha256</c> property is emitted even when null (matches <c>@tjalve/minnex-storage</c> wire output).</summary>
    public bool IncludeSha256WhenNull { get; init; } = true;

    /// <summary>Whether the file was snapshotted via native Copy-on-Write reflink.</summary>
    public bool? CowReflink { get; init; }

    /// <summary>SQLite header and sampled-block integrity metadata, when applicable.</summary>
    public SnapshotSqliteMeta? SqliteMeta { get; init; }

    /// <summary>Whether <c>sqliteMeta</c> property is explicitly emitted as null.</summary>
    public bool IncludeSqliteMetaWhenNull { get; init; }
}

/// <summary>
/// On-disk migration journal (<c>paths.state/migration-journal.json</c>, format <c>minnex.migration-journal/1</c>),
/// wire-identical to <c>@tjalve/minnex-storage</c>.
/// </summary>
public sealed partial record MigrationJournal
{
    /// <summary>The wire format identifier (<c>minnex.migration-journal/1</c>).</summary>
    public const string FormatName = "minnex.migration-journal/1";

    /// <summary>The canonical filename (<c>migration-journal.json</c>).</summary>
    public const string FileName = "migration-journal.json";

    static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "format",
        "app",
        "phase",
        "fromVersion",
        "toVersion",
        "fromSchemaVersions",
        "toSchemaVersions",
        "snapshotDir",
        "prevBinaryPath",
        "activeBinaryPath",
        "snapshotMode",
        "startedAt",
        "updatedAt",
        "bootFailureCount",
        "failureReason",
        "rollbackLogPath",
    };

    /// <summary>Always <see cref="FormatName"/>.</summary>
    public string Format { get; init; } = FormatName;

    /// <summary>App identifier.</summary>
    public required string App { get; init; }

    /// <summary>Current state machine phase.</summary>
    public required MigrationPhase Phase { get; init; }

    /// <summary>Version migrating from.</summary>
    public required string FromVersion { get; init; }

    /// <summary>Version migrating to.</summary>
    public required string ToVersion { get; init; }

    /// <summary>Pre-migration schema version map.</summary>
    public required IReadOnlyDictionary<string, int> FromSchemaVersions { get; init; }

    /// <summary>Target schema version map.</summary>
    public required IReadOnlyDictionary<string, int> ToSchemaVersions { get; init; }

    /// <summary>Single relative directory name inside <c>paths.data/.backups/</c>.</summary>
    public required string SnapshotDir { get; init; }

    /// <summary>ISO-8601 UTC timestamp when the migration started.</summary>
    public required string StartedAt { get; init; }

    /// <summary>ISO-8601 UTC timestamp of the last journal update.</summary>
    public required string UpdatedAt { get; init; }

    /// <summary>Consecutive failed migration / boot-recovery attempts.</summary>
    public required int BootFailureCount { get; init; }

    /// <summary>Retained previous working binary path (<c>.prev</c>), if any.</summary>
    public string? PrevBinaryPath { get; init; }

    /// <summary>Active application binary path, if any.</summary>
    public string? ActiveBinaryPath { get; init; }

    /// <summary>Snapshot capture mode recorded for this migration.</summary>
    public SnapshotMode? SnapshotMode { get; init; }

    /// <summary>Sanitized single-line failure reason, if any.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Path to the sanitized rollback log in <c>paths.logs</c>, if any.</summary>
    public string? RollbackLogPath { get; init; }

    /// <summary>Whether optional nullable string fields should be serialized when null (matching TS object presence).</summary>
    internal bool HasPrevBinaryPath { get; init; }

    internal bool HasActiveBinaryPath { get; init; }

    internal bool HasFailureReason { get; init; }

    internal bool HasRollbackLogPath { get; init; }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,9})?(?:Z|[+-]\d{2}:\d{2})$")]
    internal static partial Regex IsoDateTimePattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    internal static partial Regex Sha256HexPattern();

    internal static string AssertNonEmptyString(JsonNode? node, string field, Func<string, Exception> invalid)
    {
        var text = StorageContract.TryGetString(node);
        if (string.IsNullOrEmpty(text)) throw invalid($"{field} must be a non-empty string");
        return text;
    }

    internal static string AssertIsoDateTime(JsonNode? node, string field, Func<string, Exception> invalid)
    {
        var text = StorageContract.TryGetString(node);
        if (text is null
            || !IsoDateTimePattern().IsMatch(text)
            || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            throw invalid($"{field} must be an ISO-8601 date-time string");
        }

        return text;
    }

    static (bool Present, string? Value) ReadOptionalNullableString(JsonObject obj, string key, Func<string, Exception> invalid)
    {
        if (!obj.ContainsKey(key)) return (false, null);
        var node = obj[key];
        if (node is null) return (true, null);
        var text = StorageContract.TryGetString(node);
        if (text is null) throw invalid($"{key} must be a string or null");
        return (true, text);
    }

    static Dictionary<string, int> ReadSchemaVersionMap(JsonNode? node, string field, Func<string, Exception> invalid)
    {
        if (node is not JsonObject obj) throw invalid($"{field} must be an object");
        var output = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, val) in obj)
        {
            if (!StorageContract.TryGetStrictInt(val, out var version))
            {
                throw invalid($"{field}.{key} must be an integer");
            }

            output[key] = version;
        }

        return output;
    }

    static string AssertSafeSnapshotDirName(JsonNode? node, string field, Func<string, Exception> invalid)
    {
        var text = StorageContract.TryGetString(node);
        if (string.IsNullOrEmpty(text))
        {
            throw invalid($"{field} must be a non-empty relative directory name");
        }

        if (text.Contains('/') || text.Contains('\\') || text.Contains('\0') || text is "." or "..")
        {
            throw invalid($"{field} must be a single relative directory name inside paths.data/.backups/: {text}");
        }

        return text;
    }

    /// <summary>Returns <c>paths.state/migration-journal.json</c>.</summary>
    public static string PathIn(string stateDir) => Path.Combine(stateDir, FileName);

    /// <summary>Strictly validates a parsed <c>migration-journal.json</c> (<c>minnex.migration-journal/1</c>).</summary>
    /// <exception cref="MigrationSchemaException"><c>invalid-migration-journal</c> on any violation.</exception>
    public static MigrationJournal Parse(JsonNode? value, string file = FileName)
    {
        MigrationSchemaException Invalid(string why) => new("invalid-migration-journal", $"{file} is not valid: {why}");

        if (value is not JsonObject obj) throw Invalid("it is not a JSON object");
        foreach (var (key, _) in obj)
        {
            if (!AllowedKeys.Contains(key)) throw Invalid($"unknown property \"{key}\"");
        }

        if (StorageContract.TryGetString(obj["format"]) != FormatName)
        {
            throw Invalid($"format must be \"{FormatName}\"");
        }

        var app = AssertNonEmptyString(obj["app"], "app", Invalid);
        var phaseText = StorageContract.TryGetString(obj["phase"]);
        if (!MigrationWireNames.TryParsePhase(phaseText, out var phase))
        {
            throw Invalid("phase must be one of: snapshotting, snapshot_ready, migrating, verifying, rolling_back, rolled_back, committed");
        }

        var fromVersion = AssertNonEmptyString(obj["fromVersion"], "fromVersion", Invalid);
        var toVersion = AssertNonEmptyString(obj["toVersion"], "toVersion", Invalid);
        var fromSchemas = ReadSchemaVersionMap(obj["fromSchemaVersions"], "fromSchemaVersions", Invalid);
        var toSchemas = ReadSchemaVersionMap(obj["toSchemaVersions"], "toSchemaVersions", Invalid);
        var snapshotDir = AssertSafeSnapshotDirName(obj["snapshotDir"], "snapshotDir", Invalid);
        var startedAt = AssertIsoDateTime(obj["startedAt"], "startedAt", Invalid);
        var updatedAt = AssertIsoDateTime(obj["updatedAt"], "updatedAt", Invalid);

        if (!StorageContract.TryGetStrictInt(obj["bootFailureCount"], out var bootFailureCount) || bootFailureCount < 0)
        {
            throw Invalid("bootFailureCount must be a non-negative integer");
        }

        var (hasPrev, prevBinaryPath) = ReadOptionalNullableString(obj, "prevBinaryPath", Invalid);
        var (hasActive, activeBinaryPath) = ReadOptionalNullableString(obj, "activeBinaryPath", Invalid);
        var (hasReason, failureReason) = ReadOptionalNullableString(obj, "failureReason", Invalid);
        var (hasLog, rollbackLogPath) = ReadOptionalNullableString(obj, "rollbackLogPath", Invalid);

        SnapshotMode? snapshotMode = null;
        if (obj.ContainsKey("snapshotMode"))
        {
            var modeText = StorageContract.TryGetString(obj["snapshotMode"]);
            if (!MigrationWireNames.TryParseSnapshotMode(modeText, out var parsedMode))
            {
                throw Invalid("snapshotMode must be one of: cow-reflink, streaming-copy");
            }

            snapshotMode = parsedMode;
        }

        return new MigrationJournal
        {
            Format = FormatName,
            App = app,
            Phase = phase,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            FromSchemaVersions = fromSchemas,
            ToSchemaVersions = toSchemas,
            SnapshotDir = snapshotDir,
            StartedAt = startedAt,
            UpdatedAt = updatedAt,
            BootFailureCount = bootFailureCount,
            PrevBinaryPath = prevBinaryPath,
            ActiveBinaryPath = activeBinaryPath,
            SnapshotMode = snapshotMode,
            FailureReason = failureReason,
            RollbackLogPath = rollbackLogPath,
            HasPrevBinaryPath = hasPrev,
            HasActiveBinaryPath = hasActive,
            HasFailureReason = hasReason,
            HasRollbackLogPath = hasLog,
        };
    }

    /// <summary>Parses and strictly validates JSON text as <c>minnex.migration-journal/1</c>.</summary>
    public static MigrationJournal ParseJson(string jsonText, string file = FileName)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new MigrationSchemaException("invalid-migration-journal", $"{file} is not valid: it is not JSON");
        }

        return Parse(parsed, file);
    }

    /// <summary>Reads <c>migration-journal.json</c> synchronously, returning null when the file does not exist.</summary>
    public static MigrationJournal? Read(string file)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        return ParseJson(text, file);
    }

    /// <summary>Reads <c>migration-journal.json</c> asynchronously, returning null when the file does not exist.</summary>
    public static async Task<MigrationJournal?> ReadAsync(string file, CancellationToken cancellationToken = default)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        return ParseJson(text, file);
    }

    /// <summary>Validates and durably writes <c>migration-journal.json</c>.</summary>
    public static void Write(string file, MigrationJournal journal, MigrationFsOps? fsOps = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var json = journal.ToJson(file);
        DurableFileIO.WriteJsonAtomic(file, json, fsOps: fsOps);
    }

    /// <summary>Validates and durably writes <c>migration-journal.json</c> asynchronously.</summary>
    public static Task WriteAsync(string file, MigrationJournal journal, MigrationFsOps? fsOps = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(file, journal, fsOps);
        return Task.CompletedTask;
    }

    /// <summary>Removes <c>migration-journal.json</c> if present and syncs its parent directory.</summary>
    public static void Delete(string file, MigrationFsOps? fsOps = null)
    {
        DurableFileIO.DeleteFileIfExists(file, fsOps);
        var parent = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(parent))
        {
            DurableFileIO.SyncDirectory(parent, fsOps);
        }
    }

    /// <summary>Serializes this validated journal to a <see cref="JsonObject"/> matching <c>@tjalve/minnex-storage</c> key order.</summary>
    public JsonObject ToJson(string file = FileName)
    {
        var fromObj = new JsonObject();
        foreach (var (key, val) in FromSchemaVersions) fromObj[key] = val;

        var toObj = new JsonObject();
        foreach (var (key, val) in ToSchemaVersions) toObj[key] = val;

        var obj = new JsonObject
        {
            ["format"] = Format,
            ["app"] = App,
            ["phase"] = Phase.ContractName(),
            ["fromVersion"] = FromVersion,
            ["toVersion"] = ToVersion,
            ["fromSchemaVersions"] = fromObj,
            ["toSchemaVersions"] = toObj,
            ["snapshotDir"] = SnapshotDir,
            ["startedAt"] = StartedAt,
            ["updatedAt"] = UpdatedAt,
            ["bootFailureCount"] = BootFailureCount,
        };

        if (HasPrevBinaryPath || PrevBinaryPath is not null) obj["prevBinaryPath"] = PrevBinaryPath;
        if (HasActiveBinaryPath || ActiveBinaryPath is not null) obj["activeBinaryPath"] = ActiveBinaryPath;
        if (SnapshotMode is { } mode) obj["snapshotMode"] = mode.ContractName();
        if (HasFailureReason || FailureReason is not null) obj["failureReason"] = FailureReason;
        if (HasRollbackLogPath || RollbackLogPath is not null) obj["rollbackLogPath"] = RollbackLogPath;

        _ = Parse(obj, file);
        return obj;
    }

    /// <summary>Serializes this validated journal to 2-space LF JSON with trailing newline.</summary>
    public string ToJsonString() => DurableFileIO.FormatJson(ToJson());
}

/// <summary>
/// Complete pre-migration non-excluded file and directory inventory of <c>paths.data</c> captured at
/// snapshot creation time (<c>preMigrationInventory</c> in <c>minnex.snapshot-manifest/1</c>),
/// wire-identical to <c>@tjalve/minnex-storage</c>.
/// </summary>
/// <param name="Files">Sorted POSIX relative paths of all non-excluded regular files inside <c>paths.data</c> at snapshot time.</param>
/// <param name="Dirs">Sorted POSIX relative paths of all non-excluded directories inside <c>paths.data</c> at snapshot time.</param>
public sealed record SnapshotPreMigrationInventory(
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Dirs);

/// <summary>
/// Pre-migration snapshot manifest (<c>snapshot-manifest.json</c>, format <c>minnex.snapshot-manifest/1</c>),
/// wire-identical to <c>@tjalve/minnex-storage</c>.
/// </summary>
public sealed record SnapshotManifest
{
    /// <summary>The wire format identifier (<c>minnex.snapshot-manifest/1</c>).</summary>
    public const string FormatName = "minnex.snapshot-manifest/1";

    /// <summary>The canonical filename (<c>snapshot-manifest.json</c>).</summary>
    public const string FileName = "snapshot-manifest.json";

    static readonly HashSet<string> AllowedManifestKeys = new(StringComparer.Ordinal)
    {
        "format",
        "app",
        "fromVersion",
        "toVersion",
        "createdAt",
        "mode",
        "totalBytes",
        "files",
        "contract",
        "preMigrationInventory",
    };

    static readonly HashSet<string> AllowedInventoryKeys = new(StringComparer.Ordinal)
    {
        "files",
        "dirs",
    };

    static readonly HashSet<string> AllowedFileKeys = new(StringComparer.Ordinal)
    {
        "relativePath",
        "kind",
        "sizeBytes",
        "mode",
        "sha256",
        "cowReflink",
        "sqliteMeta",
    };

    static readonly HashSet<string> AllowedSqliteMetaKeys = new(StringComparer.Ordinal)
    {
        "userVersion",
        "pageSize",
        "pageCount",
        "changeCounter",
        "headerSha256",
        "sampledBlocksSha256",
    };

    /// <summary>Always <see cref="FormatName"/>.</summary>
    public string Format { get; init; } = FormatName;

    /// <summary>App identifier.</summary>
    public required string App { get; init; }

    /// <summary>Version migrating from.</summary>
    public required string FromVersion { get; init; }

    /// <summary>Version migrating to.</summary>
    public required string ToVersion { get; init; }

    /// <summary>ISO-8601 UTC creation timestamp.</summary>
    public required string CreatedAt { get; init; }

    /// <summary>Snapshot mode (<c>cow-reflink</c> or <c>streaming-copy</c>).</summary>
    public required SnapshotMode Mode { get; init; }

    /// <summary>Total bytes across all snapshotted files.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>All files recorded in this snapshot.</summary>
    public required IReadOnlyList<SnapshotManifestFile> Files { get; init; }

    /// <summary>Optional validated storage contract captured when the snapshot was created, enabling whole-state inventory cleanup on rollback.</summary>
    public StorageContract? Contract { get; init; }

    /// <summary>
    /// Optional complete pre-migration non-excluded file and directory inventory captured at snapshot time,
    /// enabling whole-state rollback to remove newly created files/dirs outside <c>backupGlobs</c> while
    /// preserving pre-existing empty directories and untouched pre-existing non-backed-up files.
    /// </summary>
    public SnapshotPreMigrationInventory? PreMigrationInventory { get; init; }

    /// <summary>Returns <c>&lt;snapshotFullPath&gt;/snapshot-manifest.json</c>.</summary>
    public static string PathIn(string snapshotFullPath) => Path.Combine(snapshotFullPath, FileName);

    static SnapshotSqliteMeta ParseSqliteMeta(JsonNode? node, string field, Func<string, Exception> invalid)
    {
        if (node is not JsonObject obj) throw invalid($"{field} must be an object");
        foreach (var (key, _) in obj)
        {
            if (!AllowedSqliteMetaKeys.Contains(key)) throw invalid($"{field} has unknown property \"{key}\"");
        }

        if (!StorageContract.TryGetStrictLong(obj["userVersion"], out var userVersion))
        {
            throw invalid($"{field}.userVersion must be an integer");
        }

        if (!StorageContract.TryGetStrictInt(obj["pageSize"], out var pageSize) || pageSize < 0)
        {
            throw invalid($"{field}.pageSize must be a non-negative integer");
        }

        if (!StorageContract.TryGetStrictLong(obj["pageCount"], out var pageCount) || pageCount < 0)
        {
            throw invalid($"{field}.pageCount must be a non-negative integer");
        }

        if (!StorageContract.TryGetStrictLong(obj["changeCounter"], out var changeCounter) || changeCounter < 0)
        {
            throw invalid($"{field}.changeCounter must be a non-negative integer");
        }

        var headerSha = StorageContract.TryGetString(obj["headerSha256"]);
        if (headerSha is null || !MigrationJournal.Sha256HexPattern().IsMatch(headerSha))
        {
            throw invalid($"{field}.headerSha256 must be a 64-char lowercase hex sha256");
        }

        var sampledSha = StorageContract.TryGetString(obj["sampledBlocksSha256"]);
        if (sampledSha is null || !MigrationJournal.Sha256HexPattern().IsMatch(sampledSha))
        {
            throw invalid($"{field}.sampledBlocksSha256 must be a 64-char lowercase hex sha256");
        }

        return new SnapshotSqliteMeta(userVersion, pageSize, pageCount, changeCounter, headerSha, sampledSha);
    }

    /// <summary>Strictly validates a parsed <c>snapshot-manifest.json</c> (<c>minnex.snapshot-manifest/1</c>).</summary>
    /// <exception cref="MigrationSchemaException"><c>invalid-snapshot-manifest</c> on any violation.</exception>
    public static SnapshotManifest Parse(JsonNode? value, string file = FileName)
    {
        MigrationSchemaException Invalid(string why) => new("invalid-snapshot-manifest", $"{file} is not valid: {why}");

        if (value is not JsonObject obj) throw Invalid("it is not a JSON object");
        foreach (var (key, _) in obj)
        {
            if (!AllowedManifestKeys.Contains(key)) throw Invalid($"unknown property \"{key}\"");
        }

        if (StorageContract.TryGetString(obj["format"]) != FormatName)
        {
            throw Invalid($"format must be \"{FormatName}\"");
        }

        var app = MigrationJournal.AssertNonEmptyString(obj["app"], "app", Invalid);
        var fromVersion = MigrationJournal.AssertNonEmptyString(obj["fromVersion"], "fromVersion", Invalid);
        var toVersion = MigrationJournal.AssertNonEmptyString(obj["toVersion"], "toVersion", Invalid);
        var createdAt = MigrationJournal.AssertIsoDateTime(obj["createdAt"], "createdAt", Invalid);

        var modeText = StorageContract.TryGetString(obj["mode"]);
        if (!MigrationWireNames.TryParseSnapshotMode(modeText, out var mode))
        {
            throw Invalid("mode must be one of: cow-reflink, streaming-copy");
        }

        if (!StorageContract.TryGetStrictLong(obj["totalBytes"], out var totalBytes) || totalBytes < 0)
        {
            throw Invalid("totalBytes must be a non-negative integer");
        }

        if (obj["files"] is not JsonArray rawFiles)
        {
            throw Invalid("files must be an array");
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<SnapshotManifestFile>(rawFiles.Count);
        for (var i = 0; i < rawFiles.Count; i++)
        {
            var prefix = $"files[{i}]";
            if (rawFiles[i] is not JsonObject entry) throw Invalid($"{prefix} must be an object");
            foreach (var (key, _) in entry)
            {
                if (!AllowedFileKeys.Contains(key)) throw Invalid($"{prefix} has unknown property \"{key}\"");
            }

            var relativePath = StorageContract.AssertSafeRelativePath(StorageContract.TryGetString(entry["relativePath"]), $"{prefix}.relativePath", Invalid);
            if (!seenPaths.Add(relativePath))
            {
                throw Invalid($"files contains duplicate relativePath \"{relativePath}\"");
            }

            var kindText = StorageContract.TryGetString(entry["kind"]);
            if (!MigrationWireNames.TryParseSnapshotFileKind(kindText, out var kind))
            {
                throw Invalid($"{prefix}.kind must be one of: sqlite, plain");
            }

            if (!StorageContract.TryGetStrictLong(entry["sizeBytes"], out var sizeBytes) || sizeBytes < 0)
            {
                throw Invalid($"{prefix}.sizeBytes must be a non-negative integer");
            }

            if (!StorageContract.TryGetStrictInt(entry["mode"], out var fileMode) || fileMode < 0)
            {
                throw Invalid($"{prefix}.mode must be a non-negative integer");
            }

            var includeShaWhenNull = false;
            string? sha256 = null;
            if (entry.ContainsKey("sha256"))
            {
                var shaNode = entry["sha256"];
                if (shaNode is null)
                {
                    includeShaWhenNull = true;
                }
                else
                {
                    var shaStr = StorageContract.TryGetString(shaNode);
                    if (shaStr is null || !MigrationJournal.Sha256HexPattern().IsMatch(shaStr))
                    {
                        throw Invalid($"{prefix}.sha256 must be a 64-char lowercase hex sha256 or null");
                    }

                    sha256 = shaStr;
                }
            }

            bool? cowReflink = null;
            if (entry.ContainsKey("cowReflink"))
            {
                if (entry["cowReflink"] is not JsonValue cv || cv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw Invalid($"{prefix}.cowReflink must be a boolean");
                }

                cowReflink = cv.GetValue<bool>();
            }

            var includeSqliteMetaWhenNull = false;
            SnapshotSqliteMeta? sqliteMeta = null;
            if (entry.ContainsKey("sqliteMeta"))
            {
                var metaNode = entry["sqliteMeta"];
                if (metaNode is null)
                {
                    includeSqliteMetaWhenNull = true;
                }
                else
                {
                    sqliteMeta = ParseSqliteMeta(metaNode, $"{prefix}.sqliteMeta", Invalid);
                }
            }

            files.Add(new SnapshotManifestFile
            {
                RelativePath = relativePath,
                Kind = kind,
                SizeBytes = sizeBytes,
                Mode = fileMode,
                Sha256 = sha256,
                IncludeSha256WhenNull = includeShaWhenNull,
                CowReflink = cowReflink,
                SqliteMeta = sqliteMeta,
                IncludeSqliteMetaWhenNull = includeSqliteMetaWhenNull,
            });
        }

        StorageContract? contract = null;
        if (obj.ContainsKey("contract") && obj["contract"] is not null)
        {
            try
            {
                contract = StorageContract.Parse(obj["contract"], $"{file}.contract");
            }
            catch (StorageContractException ex)
            {
                throw Invalid($"contract is invalid: {ex.Message}");
            }
        }

        SnapshotPreMigrationInventory? preMigrationInventory = null;
        if (obj.ContainsKey("preMigrationInventory"))
        {
            if (obj["preMigrationInventory"] is not JsonObject invObj)
            {
                throw Invalid("preMigrationInventory must be an object");
            }

            foreach (var (key, _) in invObj)
            {
                if (!AllowedInventoryKeys.Contains(key))
                {
                    throw Invalid($"preMigrationInventory has unknown property \"{key}\"");
                }
            }

            if (invObj["files"] is not JsonArray rawInvFiles)
            {
                throw Invalid("preMigrationInventory.files must be an array");
            }

            if (invObj["dirs"] is not JsonArray rawInvDirs)
            {
                throw Invalid("preMigrationInventory.dirs must be an array");
            }

            var seenInvFiles = new HashSet<string>(StringComparer.Ordinal);
            var invFiles = new List<string>(rawInvFiles.Count);
            for (var i = 0; i < rawInvFiles.Count; i++)
            {
                var rel = StorageContract.AssertSafeRelativePath(StorageContract.TryGetString(rawInvFiles[i]), $"preMigrationInventory.files[{i}]", Invalid);
                if (rel == MigrationSnapshot.BackupsDirName || rel.StartsWith($"{MigrationSnapshot.BackupsDirName}/", StringComparison.Ordinal))
                {
                    throw Invalid($"preMigrationInventory.files[{i}] must not live inside .backups/");
                }

                if (!seenInvFiles.Add(rel))
                {
                    throw Invalid($"preMigrationInventory.files contains duplicate path \"{rel}\"");
                }

                invFiles.Add(rel);
            }

            var seenInvDirs = new HashSet<string>(StringComparer.Ordinal);
            var invDirs = new List<string>(rawInvDirs.Count);
            for (var i = 0; i < rawInvDirs.Count; i++)
            {
                var rel = StorageContract.AssertSafeRelativePath(StorageContract.TryGetString(rawInvDirs[i]), $"preMigrationInventory.dirs[{i}]", Invalid);
                if (rel == MigrationSnapshot.BackupsDirName || rel.StartsWith($"{MigrationSnapshot.BackupsDirName}/", StringComparison.Ordinal))
                {
                    throw Invalid($"preMigrationInventory.dirs[{i}] must not live inside .backups/");
                }

                if (!seenInvDirs.Add(rel))
                {
                    throw Invalid($"preMigrationInventory.dirs contains duplicate path \"{rel}\"");
                }

                invDirs.Add(rel);
            }

            preMigrationInventory = new SnapshotPreMigrationInventory(invFiles, invDirs);
        }

        return new SnapshotManifest
        {
            Format = FormatName,
            App = app,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            CreatedAt = createdAt,
            Mode = mode,
            TotalBytes = totalBytes,
            Files = files,
            Contract = contract,
            PreMigrationInventory = preMigrationInventory,
        };
    }

    /// <summary>Parses and strictly validates JSON text as <c>minnex.snapshot-manifest/1</c>.</summary>
    public static SnapshotManifest ParseJson(string jsonText, string file = FileName)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new MigrationSchemaException("invalid-snapshot-manifest", $"{file} is not valid: it is not JSON");
        }

        return Parse(parsed, file);
    }

    /// <summary>Reads and strictly validates <c>snapshot-manifest.json</c> synchronously.</summary>
    public static SnapshotManifest Read(string file) => ParseJson(File.ReadAllText(file), file);

    /// <summary>Reads and strictly validates <c>snapshot-manifest.json</c> asynchronously.</summary>
    public static async Task<SnapshotManifest> ReadAsync(string file, CancellationToken cancellationToken = default)
    {
        var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        return ParseJson(text, file);
    }

    /// <summary>Validates and durably writes <c>snapshot-manifest.json</c>.</summary>
    public static void Write(string file, SnapshotManifest manifest, MigrationFsOps? fsOps = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        DurableFileIO.WriteJsonAtomic(file, manifest.ToJson(file), fsOps: fsOps);
    }

    /// <summary>Validates and durably writes <c>snapshot-manifest.json</c> asynchronously.</summary>
    public static Task WriteAsync(string file, SnapshotManifest manifest, MigrationFsOps? fsOps = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(file, manifest, fsOps);
        return Task.CompletedTask;
    }

    /// <summary>Serializes this validated manifest to a <see cref="JsonObject"/> matching <c>@tjalve/minnex-storage</c> key order.</summary>
    public JsonObject ToJson(string file = FileName)
    {
        var fileArr = new JsonArray();
        foreach (var f in Files)
        {
            var entry = new JsonObject
            {
                ["relativePath"] = f.RelativePath,
                ["kind"] = f.Kind.ContractName(),
                ["sizeBytes"] = f.SizeBytes,
                ["mode"] = f.Mode,
            };

            if (f.Sha256 is not null)
            {
                entry["sha256"] = f.Sha256;
            }
            else if (f.IncludeSha256WhenNull)
            {
                entry["sha256"] = null;
            }

            if (f.CowReflink is { } cow)
            {
                entry["cowReflink"] = cow;
            }

            if (f.SqliteMeta is { } meta)
            {
                entry["sqliteMeta"] = new JsonObject
                {
                    ["userVersion"] = meta.UserVersion,
                    ["pageSize"] = meta.PageSize,
                    ["pageCount"] = meta.PageCount,
                    ["changeCounter"] = meta.ChangeCounter,
                    ["headerSha256"] = meta.HeaderSha256,
                    ["sampledBlocksSha256"] = meta.SampledBlocksSha256,
                };
            }
            else if (f.IncludeSqliteMetaWhenNull)
            {
                entry["sqliteMeta"] = null;
            }

            fileArr.Add((JsonNode?)entry);
        }

        var obj = new JsonObject
        {
            ["format"] = Format,
            ["app"] = App,
            ["fromVersion"] = FromVersion,
            ["toVersion"] = ToVersion,
            ["createdAt"] = CreatedAt,
            ["mode"] = Mode.ContractName(),
            ["totalBytes"] = TotalBytes,
            ["files"] = fileArr,
        };

        if (Contract is not null)
        {
            obj["contract"] = Contract.ToJson();
        }

        if (PreMigrationInventory is not null)
        {
            var invFilesArr = new JsonArray();
            foreach (var f in PreMigrationInventory.Files) invFilesArr.Add((JsonNode?)JsonValue.Create(f));
            var invDirsArr = new JsonArray();
            foreach (var d in PreMigrationInventory.Dirs) invDirsArr.Add((JsonNode?)JsonValue.Create(d));
            obj["preMigrationInventory"] = new JsonObject
            {
                ["files"] = invFilesArr,
                ["dirs"] = invDirsArr,
            };
        }

        _ = Parse(obj, file);
        return obj;
    }

    /// <summary>Serializes this validated manifest to 2-space LF JSON with trailing newline.</summary>
    public string ToJsonString() => DurableFileIO.FormatJson(ToJson());
}
