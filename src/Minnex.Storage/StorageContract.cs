using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage;

/// <summary>Error thrown when a <c>storage-contract.json</c> document violates <c>minnex.storage-contract/1</c>.</summary>
public sealed class StorageContractException : Exception
{
    /// <summary>Creates the exception.</summary>
    public StorageContractException(string code, string message) : base(message) => Code = code;

    /// <summary>Always <c>invalid-storage-contract</c>.</summary>
    public string Code { get; }
}

/// <summary>A SQLite database declared inside <c>storage-contract.json</c>.</summary>
/// <param name="Path">Relative POSIX path inside <c>paths.data</c> (for example <c>photos.sqlite</c> or <c>db/library.sqlite</c>).</param>
/// <param name="UserVersion">Expected SQLite <c>PRAGMA user_version</c> for this contract.</param>
public sealed record StorageContractSqliteDatabase(string Path, int UserVersion);

/// <summary>A concrete file resolved inside <c>paths.data</c> for inclusion in a pre-migration snapshot.</summary>
/// <param name="RelativePath">Relative POSIX path inside <c>paths.data</c>.</param>
/// <param name="AbsolutePath">Absolute path on the local OS.</param>
/// <param name="Kind">Whether the file is a declared SQLite database or a plain user file.</param>
/// <param name="SizeBytes">File size in bytes.</param>
/// <param name="Mode">POSIX mode bits masked to <c>0o777</c>.</param>
public sealed record ResolvedBackupTarget(string RelativePath, string AbsolutePath, SnapshotFileKind Kind, long SizeBytes, int Mode);

/// <summary>
/// Committed per-app storage contract (<c>storage-contract.json</c>, format <c>minnex.storage-contract/1</c>),
/// wire-identical to <c>@tjalve/minnex-storage</c>.
/// </summary>
public sealed partial record StorageContract
{
    /// <summary>The wire format identifier (<c>minnex.storage-contract/1</c>).</summary>
    public const string FormatName = "minnex.storage-contract/1";

    /// <summary>The canonical filename (<c>storage-contract.json</c>).</summary>
    public const string FileName = "storage-contract.json";

    static readonly HashSet<string> AllowedContractKeys = new(StringComparer.Ordinal)
    {
        "format",
        "app",
        "dataSchemaVersion",
        "sqliteDatabases",
        "noteFormatVersion",
        "backupGlobs",
        "excludeGlobs",
    };

    static readonly HashSet<string> AllowedSqliteDbKeys = new(StringComparer.Ordinal)
    {
        "path",
        "userVersion",
    };

    /// <summary>Always <see cref="FormatName"/>.</summary>
    public string Format { get; init; } = FormatName;

    /// <summary>Lowercase app identifier (<c>^[a-z][a-z0-9]*$</c>).</summary>
    public required string App { get; init; }

    /// <summary>Monotonic app-level data schema version (&gt;= 0).</summary>
    public required int DataSchemaVersion { get; init; }

    /// <summary>SQLite databases stored under <c>paths.data</c>.</summary>
    public required IReadOnlyList<StorageContractSqliteDatabase> SqliteDatabases { get; init; }

    /// <summary>Note/document format version (&gt;= 0).</summary>
    public required int NoteFormatVersion { get; init; }

    /// <summary>Relative POSIX glob patterns included in pre-migration snapshots.</summary>
    public required IReadOnlyList<string> BackupGlobs { get; init; }

    /// <summary>Relative POSIX glob patterns excluded from pre-migration snapshots.</summary>
    public required IReadOnlyList<string> ExcludeGlobs { get; init; }

    [GeneratedRegex("^[a-z][a-z0-9]*$")]
    private static partial Regex AppIdPattern();

    [GeneratedRegex("^[A-Za-z]:")]
    private static partial Regex DrivePrefixPattern();

    [GeneratedRegex(@"^migration-rollback-[0-9]{8}T[0-9]{6}Z(?:-[0-9a-f]{4})?\.log$")]
    private static partial Regex RollbackLogFilePattern();

    [GeneratedRegex(@"^locks/[0-9a-f]{16}\.lock$")]
    private static partial Regex AppLockRelFilePattern();

    /// <summary>
    /// Validates a relative POSIX path inside <c>paths.data</c> (no leading/trailing slash, no backslashes,
    /// no drive prefix, no <c>.</c> or <c>..</c> segments, no NUL bytes).
    /// </summary>
    internal static string AssertSafeRelativePath(string? value, string field, Func<string, Exception> errorFactory)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw errorFactory($"{field} must be a non-empty string");
        }

        if (value.Contains('\0')) throw errorFactory($"{field} must not contain NUL bytes");
        if (value.Contains('\\')) throw errorFactory($"{field} must use POSIX forward slashes");
        if (value.StartsWith('/') || value.EndsWith('/') || DrivePrefixPattern().IsMatch(value))
        {
            throw errorFactory($"{field} must be a relative path inside paths.data: {value}");
        }

        foreach (var part in value.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..")
            {
                throw errorFactory($"{field} contains an invalid path segment: {value}");
            }
        }

        return value;
    }

    static string AssertSafeGlob(string? value, string field, Func<string, Exception> errorFactory)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw errorFactory($"{field} must be a non-empty string");
        }

        if (value.Contains('\0')) throw errorFactory($"{field} must not contain NUL bytes");
        if (value.Contains('\\')) throw errorFactory($"{field} must use POSIX forward slashes");
        if (value.StartsWith('/') || DrivePrefixPattern().IsMatch(value))
        {
            throw errorFactory($"{field} must be a relative glob pattern: {value}");
        }

        foreach (var part in value.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..")
            {
                throw errorFactory($"{field} contains an invalid segment: {value}");
            }
        }

        return value;
    }

    internal static bool TryGetStrictInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }

        if (v.TryGetValue<decimal>(out var d) && decimal.Truncate(d) == d && d >= int.MinValue && d <= int.MaxValue)
        {
            value = (int)d;
            return true;
        }

        return false;
    }

    internal static bool TryGetStrictLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue<long>(out var l))
        {
            value = l;
            return true;
        }

        if (v.TryGetValue<decimal>(out var d) && decimal.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue)
        {
            value = (long)d;
            return true;
        }

        return false;
    }

    internal static string? TryGetString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Validates this contract instance and returns a normalized copy.</summary>
    /// <exception cref="StorageContractException"><c>invalid-storage-contract</c> on any violation.</exception>
    public StorageContract Validate(string file = FileName) => Parse(ToUnvalidatedJson(), file);

    /// <summary>Strictly validates a parsed <c>storage-contract.json</c> (<c>minnex.storage-contract/1</c>).</summary>
    /// <exception cref="StorageContractException"><c>invalid-storage-contract</c> on any violation.</exception>
    public static StorageContract Parse(JsonNode? value, string file = FileName)
    {
        StorageContractException Invalid(string why) => new("invalid-storage-contract", $"{file} is not valid: {why}");

        if (value is not JsonObject obj) throw Invalid("it is not a JSON object");
        foreach (var (key, _) in obj)
        {
            if (!AllowedContractKeys.Contains(key)) throw Invalid($"unknown property \"{key}\"");
        }

        if (TryGetString(obj["format"]) != FormatName)
        {
            throw Invalid($"format must be \"{FormatName}\"");
        }

        var app = TryGetString(obj["app"]);
        if (app is null || !AppIdPattern().IsMatch(app))
        {
            throw Invalid("app must match ^[a-z][a-z0-9]*$");
        }

        if (!TryGetStrictInt(obj["dataSchemaVersion"], out var dataSchemaVersion) || dataSchemaVersion < 0)
        {
            throw Invalid("dataSchemaVersion must be a non-negative integer");
        }

        if (!TryGetStrictInt(obj["noteFormatVersion"], out var noteFormatVersion) || noteFormatVersion < 0)
        {
            throw Invalid("noteFormatVersion must be a non-negative integer");
        }

        if (obj["sqliteDatabases"] is not JsonArray rawDbs)
        {
            throw Invalid("sqliteDatabases must be an array");
        }

        var seenDbPaths = new HashSet<string>(StringComparer.Ordinal);
        var sqliteDatabases = new List<StorageContractSqliteDatabase>(rawDbs.Count);
        for (var i = 0; i < rawDbs.Count; i++)
        {
            if (rawDbs[i] is not JsonObject entry) throw Invalid($"sqliteDatabases[{i}] must be an object");
            foreach (var (key, _) in entry)
            {
                if (!AllowedSqliteDbKeys.Contains(key)) throw Invalid($"sqliteDatabases[{i}] has unknown property \"{key}\"");
            }

            var dbPath = AssertSafeRelativePath(TryGetString(entry["path"]), $"sqliteDatabases[{i}].path", Invalid);
            if (dbPath == MigrationSnapshot.BackupsDirName || dbPath.StartsWith($"{MigrationSnapshot.BackupsDirName}/", StringComparison.Ordinal))
            {
                throw Invalid($"sqliteDatabases[{i}].path must not live inside .backups/");
            }

            if (!seenDbPaths.Add(dbPath))
            {
                throw Invalid($"sqliteDatabases contains duplicate path \"{dbPath}\"");
            }

            if (!TryGetStrictInt(entry["userVersion"], out var userVersion) || userVersion < 0)
            {
                throw Invalid($"sqliteDatabases[{i}].userVersion must be a non-negative integer");
            }

            sqliteDatabases.Add(new StorageContractSqliteDatabase(dbPath, userVersion));
        }

        if (obj["backupGlobs"] is not JsonArray rawBackupGlobs)
        {
            throw Invalid("backupGlobs must be an array");
        }

        var backupGlobs = new List<string>(rawBackupGlobs.Count);
        for (var i = 0; i < rawBackupGlobs.Count; i++)
        {
            backupGlobs.Add(AssertSafeGlob(TryGetString(rawBackupGlobs[i]), $"backupGlobs[{i}]", Invalid));
        }

        if (obj["excludeGlobs"] is not JsonArray rawExcludeGlobs)
        {
            throw Invalid("excludeGlobs must be an array");
        }

        var excludeGlobs = new List<string>(rawExcludeGlobs.Count);
        for (var i = 0; i < rawExcludeGlobs.Count; i++)
        {
            excludeGlobs.Add(AssertSafeGlob(TryGetString(rawExcludeGlobs[i]), $"excludeGlobs[{i}]", Invalid));
        }

        return new StorageContract
        {
            Format = FormatName,
            App = app,
            DataSchemaVersion = dataSchemaVersion,
            SqliteDatabases = sqliteDatabases,
            NoteFormatVersion = noteFormatVersion,
            BackupGlobs = backupGlobs,
            ExcludeGlobs = excludeGlobs,
        };
    }

    /// <summary>Parses and strictly validates JSON text as <c>minnex.storage-contract/1</c>.</summary>
    public static StorageContract ParseJson(string jsonText, string file = FileName)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new StorageContractException("invalid-storage-contract", $"{file} is not valid: it is not JSON");
        }

        return Parse(parsed, file);
    }

    /// <summary>Reads and strictly validates <c>storage-contract.json</c> synchronously.</summary>
    public static StorageContract Read(string file) => ParseJson(File.ReadAllText(file), file);

    /// <summary>Reads and strictly validates <c>storage-contract.json</c> asynchronously.</summary>
    public static async Task<StorageContract> ReadAsync(string file, CancellationToken cancellationToken = default)
    {
        var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        return ParseJson(text, file);
    }

    /// <summary>Validates and durably writes <c>storage-contract.json</c>.</summary>
    public static void Write(string file, StorageContract contract, MigrationFsOps? fsOps = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var validated = contract.Validate(file);
        DurableFileIO.WriteJsonAtomic(file, validated.ToJson(), fsOps: fsOps);
    }

    /// <summary>Validates and durably writes <c>storage-contract.json</c> asynchronously.</summary>
    public static Task WriteAsync(string file, StorageContract contract, MigrationFsOps? fsOps = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(file, contract, fsOps);
        return Task.CompletedTask;
    }

    JsonObject ToUnvalidatedJson()
    {
        var dbs = new JsonArray();
        if (SqliteDatabases is not null)
        {
            foreach (var db in SqliteDatabases)
            {
                dbs.Add((JsonNode?)new JsonObject
                {
                    ["path"] = db.Path,
                    ["userVersion"] = db.UserVersion,
                });
            }
        }

        var backups = new JsonArray();
        if (BackupGlobs is not null)
        {
            foreach (var glob in BackupGlobs) backups.Add((JsonNode?)JsonValue.Create(glob));
        }

        var excludes = new JsonArray();
        if (ExcludeGlobs is not null)
        {
            foreach (var glob in ExcludeGlobs) excludes.Add((JsonNode?)JsonValue.Create(glob));
        }

        return new JsonObject
        {
            ["format"] = Format,
            ["app"] = App,
            ["dataSchemaVersion"] = DataSchemaVersion,
            ["sqliteDatabases"] = dbs,
            ["noteFormatVersion"] = NoteFormatVersion,
            ["backupGlobs"] = backups,
            ["excludeGlobs"] = excludes,
        };
    }

    /// <summary>Serializes this validated contract to a <see cref="JsonObject"/> matching the wire schema.</summary>
    public JsonObject ToJson()
    {
        var json = ToUnvalidatedJson();
        _ = Parse(json);
        return json;
    }

    /// <summary>Serializes this validated contract to 2-space LF JSON with trailing newline.</summary>
    public string ToJsonString() => DurableFileIO.FormatJson(ToJson());

    /// <summary>Extracts the schema-version map for migration journals from this storage contract.</summary>
    public Dictionary<string, int> GetSchemaVersions()
    {
        var output = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var db in SqliteDatabases)
        {
            output[db.Path] = db.UserVersion;
        }

        if (NoteFormatVersion > 0)
        {
            output["noteFormatVersion"] = NoteFormatVersion;
        }

        if (output.Count == 0)
        {
            output["dataSchemaVersion"] = DataSchemaVersion;
        }

        return output;
    }

    static Regex CompileGlob(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2 + 2);
        sb.Append('^');
        var i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                {
                    sb.Append("(?:.*/)?");
                    i += 3;
                }
                else
                {
                    sb.Append(".*");
                    i += 2;
                }

                continue;
            }

            var ch = pattern[i];
            if (ch == '*')
            {
                sb.Append("[^/]*");
            }
            else if (ch == '?')
            {
                sb.Append("[^/]");
            }
            else if ("\\^$.|+()[]{}".Contains(ch, StringComparison.Ordinal))
            {
                sb.Append('\\');
                sb.Append(ch);
            }
            else
            {
                sb.Append(ch);
            }

            i++;
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>Matches a POSIX relative path against a relative glob pattern supporting <c>*</c>, <c>?</c>, and <c>**</c>.</summary>
    public static bool MatchRelativeGlob(string relativePath, string pattern)
    {
        var normalized = relativePath.Replace('\\', '/');
        return CompileGlob(pattern).IsMatch(normalized);
    }

    internal static bool IsTransientOrSidecar(string relativePath, HashSet<string> sqlitePaths)
    {
        foreach (var dbPath in sqlitePaths)
        {
            if (relativePath == $"{dbPath}-wal"
                || relativePath == $"{dbPath}-shm"
                || relativePath == $"{dbPath}-journal")
            {
                return true;
            }
        }

        return false;
    }

    static bool IsSymbolicLinkOrReparse(FileSystemInfo info) =>
        info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;

    internal static Regex CompileRelativeGlob(string pattern) => CompileGlob(pattern);

    /// <summary>
    /// Identifies storage/migration control files and directories that must NEVER be snapshotted or deleted
    /// during rollback (even when <c>stateDir == dataDir</c> or <c>stateDir</c>/<c>logsDir</c> sit inside
    /// <c>dataDir</c> with <c>backupGlobs: ["**"]</c>).
    /// </summary>
    internal sealed class ProtectedPathFilter
    {
        readonly List<string> _protectedDirPrefixes = [];
        readonly HashSet<string> _protectedExactFiles = new(StringComparer.Ordinal)
        {
            MigrationJournal.FileName,
            "migration.lock",
        };
        readonly HashSet<string> _protectedAncestors = new(StringComparer.Ordinal);
        readonly bool _protectRootLocks;
        readonly bool _protectRootRollbackLogs;

        public ProtectedPathFilter(string dataDir, string? stateDir = null, string? logsDir = null, string? app = null)
        {
            var dataFull = NormalizeFullDir(dataDir);
            var comp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            // Always protect app lock paths at <dataDir>/locks/<16hex>.lock when stateDir is absent or equals dataDir.
            var stateSameAsData = stateDir is null || string.Equals(dataFull, NormalizeFullDir(stateDir), comp);
            if (stateSameAsData)
            {
                _protectRootLocks = true;
                _protectedAncestors.Add("locks");
                if (!string.IsNullOrEmpty(app))
                {
                    AddExactFile(ToRelativePosixIfInside(dataFull, MinnexStorage.AppLockPath(app, dataFull, dataFull), comp));
                }
            }
            else if (stateDir is not null)
            {
                var relState = TryGetStrictSubdirPosix(dataFull, stateDir, comp);
                if (relState is not null)
                {
                    AddProtectedSubtree(relState);
                }
            }

            if (logsDir is null || string.Equals(dataFull, NormalizeFullDir(logsDir), comp))
            {
                _protectRootRollbackLogs = true;
            }
            else
            {
                var relLogs = TryGetStrictSubdirPosix(dataFull, logsDir, comp);
                if (relLogs is not null)
                {
                    AddProtectedSubtree(relLogs);
                }
            }
        }

        void AddExactFile(string? relFile)
        {
            if (string.IsNullOrEmpty(relFile)) return;
            _protectedExactFiles.Add(relFile);
            AddAncestors(relFile);
        }

        void AddProtectedSubtree(string relDir)
        {
            if (string.IsNullOrEmpty(relDir)) return;
            _protectedDirPrefixes.Add(relDir);
            AddAncestors(relDir);
        }

        void AddAncestors(string relPath)
        {
            var slash = relPath.LastIndexOf('/');
            while (slash > 0)
            {
                var parent = relPath[..slash];
                _protectedAncestors.Add(parent);
                slash = parent.LastIndexOf('/');
            }
        }

        static string NormalizeFullDir(string dir)
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(full)) return Path.GetFullPath(dir);

            var tail = new List<string>();
            var cursor = full;
            while (!string.IsNullOrEmpty(cursor))
            {
                if (Directory.Exists(cursor) || File.Exists(cursor))
                {
                    try
                    {
                        var resolved = RealPaths.Resolve(cursor).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        for (var i = tail.Count - 1; i >= 0; i--)
                        {
                            resolved = Path.Combine(resolved, tail[i]);
                        }
                        return resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return full;
                    }
                }

                var parent = Path.GetDirectoryName(cursor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.Ordinal))
                    break;
                tail.Add(Path.GetFileName(cursor));
                cursor = parent;
            }

            return full;
        }

        static string? TryGetStrictSubdirPosix(string dataFull, string candidateDir, StringComparison comp)
        {
            var candFull = NormalizeFullDir(candidateDir);
            if (string.Equals(dataFull, candFull, comp)) return null;
            var rel = Path.GetRelativePath(dataFull, candFull).Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel))
                return null;
            return rel;
        }

        static string? ToRelativePosixIfInside(string dataFull, string candidateFile, StringComparison comp)
        {
            var fileFull = Path.GetFullPath(candidateFile);
            var parentFull = Path.GetDirectoryName(fileFull);
            if (string.IsNullOrEmpty(parentFull)) return null;
            var rel = Path.GetRelativePath(dataFull, fileFull).Replace('\\', '/');
            if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel))
                return null;
            _ = comp;
            return rel;
        }

        public bool IsProtectedDir(string relDir)
        {
            if (relDir == MigrationSnapshot.BackupsDirName || relDir.StartsWith($"{MigrationSnapshot.BackupsDirName}/", StringComparison.Ordinal))
                return true;
            foreach (var prefix in _protectedDirPrefixes)
            {
                if (string.Equals(relDir, prefix, StringComparison.Ordinal)
                    || relDir.StartsWith($"{prefix}/", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public bool ContainsProtectedDescendant(string relDir) =>
            _protectedAncestors.Contains(relDir);

        public bool IsProtectedFile(string relFile)
        {
            if (relFile == MigrationSnapshot.BackupsDirName || relFile.StartsWith($"{MigrationSnapshot.BackupsDirName}/", StringComparison.Ordinal))
                return true;
            if (_protectedExactFiles.Contains(relFile))
                return true;
            if (relFile.StartsWith($"{MigrationJournal.FileName}.", StringComparison.Ordinal)
                && !relFile.Contains('/'))
                return true;
            if (_protectRootLocks && AppLockRelFilePattern().IsMatch(relFile))
                return true;
            if (_protectRootRollbackLogs && !relFile.Contains('/') && RollbackLogFilePattern().IsMatch(relFile))
                return true;
            foreach (var prefix in _protectedDirPrefixes)
            {
                if (relFile.StartsWith($"{prefix}/", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Resolves every regular file inside <paramref name="dataDir"/> that belongs in a pre-migration snapshot
    /// according to <paramref name="contract"/>. Strictly excludes <c>.backups/**</c>, symlinks/junctions,
    /// internal migration journal/lock state files, and declared SQLite WAL/SHM/journal sidecars while preserving
    /// all regular user files regardless of suffix.
    /// </summary>
    public static IReadOnlyList<ResolvedBackupTarget> ResolveBackupTargets(string dataDir, StorageContract contract) =>
        ResolveBackupTargets(dataDir, contract, stateDir: null, logsDir: null, app: null);

    internal static IReadOnlyList<ResolvedBackupTarget> ResolveBackupTargets(
        string dataDir,
        StorageContract contract,
        string? stateDir,
        string? logsDir,
        string? app)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var validated = contract.Validate();
        var sqliteSet = new HashSet<string>(validated.SqliteDatabases.Select(db => db.Path), StringComparer.Ordinal);
        var includeMatchers = validated.BackupGlobs.Select(CompileGlob).ToArray();
        var excludeMatchers = validated.ExcludeGlobs.Select(CompileGlob).ToArray();
        var protectedFilter = new ProtectedPathFilter(dataDir, stateDir, logsDir, app ?? validated.App);

        var results = new List<ResolvedBackupTarget>();
        var rootFull = Path.GetFullPath(dataDir);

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

            Array.Sort(entries, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var entry in entries)
            {
                var rel = relPrefix.Length == 0 ? entry.Name : $"{relPrefix}/{entry.Name}";
                if (IsSymbolicLinkOrReparse(entry)) continue;

                if (entry is DirectoryInfo subDir)
                {
                    if (protectedFilter.IsProtectedDir(rel)) continue;
                    if (excludeMatchers.Any(m => m.IsMatch(rel) || m.IsMatch($"{rel}/"))) continue;
                    Walk(subDir.FullName, rel);
                    continue;
                }

                if (entry is not FileInfo fileInfo) continue;
                if (protectedFilter.IsProtectedFile(rel)) continue;
                if (IsTransientOrSidecar(rel, sqliteSet)) continue;
                if (excludeMatchers.Any(m => m.IsMatch(rel))) continue;

                var isSqlite = sqliteSet.Contains(rel);
                var matched = isSqlite || includeMatchers.Any(m => m.IsMatch(rel));
                if (!matched) continue;

                fileInfo.Refresh();
                if (!fileInfo.Exists || IsSymbolicLinkOrReparse(fileInfo)) continue;
                results.Add(new ResolvedBackupTarget(
                    rel,
                    fileInfo.FullName,
                    isSqlite ? SnapshotFileKind.Sqlite : SnapshotFileKind.Plain,
                    fileInfo.Length,
                    DurableFileIO.ReadUnixMode(fileInfo.FullName)));
            }
        }

        Walk(rootFull, "");
        results.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return results;
    }

    /// <summary>
    /// Captures the complete non-excluded regular-file and directory inventory inside <paramref name="dataDir"/>
    /// at snapshot creation time (excluding <c>.backups/**</c>, symlinks/junctions, protected migration state/log
    /// paths, <c>contract.ExcludeGlobs</c>, and declared SQLite sidecars). Matches <c>@tjalve/minnex-storage</c>.
    /// </summary>
    internal static SnapshotPreMigrationInventory CapturePreMigrationInventory(
        string dataDir,
        StorageContract contract,
        string? stateDir = null,
        string? logsDir = null,
        string? app = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var validated = contract.Validate();
        var sqliteSet = new HashSet<string>(validated.SqliteDatabases.Select(db => db.Path), StringComparer.Ordinal);
        var excludeMatchers = validated.ExcludeGlobs.Select(CompileGlob).ToArray();
        var protectedFilter = new ProtectedPathFilter(dataDir, stateDir, logsDir, app ?? validated.App);

        var files = new List<string>();
        var dirs = new List<string>();
        var rootFull = Path.GetFullPath(dataDir);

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

            Array.Sort(entries, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var entry in entries)
            {
                var rel = relPrefix.Length == 0 ? entry.Name : $"{relPrefix}/{entry.Name}";
                if (IsSymbolicLinkOrReparse(entry)) continue;

                if (entry is DirectoryInfo subDir)
                {
                    if (protectedFilter.IsProtectedDir(rel)) continue;
                    if (excludeMatchers.Any(m => m.IsMatch(rel) || m.IsMatch($"{rel}/"))) continue;
                    dirs.Add(rel);
                    Walk(subDir.FullName, rel);
                    continue;
                }

                if (entry is not FileInfo) continue;
                if (protectedFilter.IsProtectedFile(rel)) continue;
                if (IsTransientOrSidecar(rel, sqliteSet)) continue;
                if (excludeMatchers.Any(m => m.IsMatch(rel))) continue;
                files.Add(rel);
            }
        }

        Walk(rootFull, "");
        files.Sort(StringComparer.Ordinal);
        dirs.Sort(StringComparer.Ordinal);
        return new SnapshotPreMigrationInventory(files, dirs);
    }
}
