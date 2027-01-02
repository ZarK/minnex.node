using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;

namespace Minnex.Storage.Tests;

/// <summary>
/// Unit tests and cross-language byte-for-byte wire fixture tests proving <c>Tjalve.Minnex.Storage</c>
/// matches <c>@tjalve/minnex-storage</c> across <c>minnex.storage-contract/1</c>,
/// <c>minnex.migration-journal/1</c>, <c>minnex.snapshot-manifest/1</c>, and SQLite header/sampled-block hashes.
/// </summary>
public sealed class MigrationSnapshotTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("mnx-mig-unit-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    MigrationPaths MakePaths(string sub = "app")
    {
        var baseDir = Path.Combine(root, sub);
        return new MigrationPaths(
            Path.Combine(baseDir, "data"),
            Path.Combine(baseDir, "state"),
            Path.Combine(baseDir, "logs"));
    }

    static void CreateSampleWalDb(string dbPath, int userVersion, params (int Id, string Title)[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        using var db = new NativeSqlite.Connection(dbPath);
        db.Execute($"PRAGMA journal_mode = WAL; PRAGMA user_version = {userVersion};");
        db.Execute("CREATE TABLE IF NOT EXISTS notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL);");
        foreach (var (id, title) in rows)
        {
            var escaped = title.Replace("'", "''", StringComparison.Ordinal);
            db.Execute($"INSERT OR REPLACE INTO notes (id, title) VALUES ({id}, '{escaped}');");
        }
    }

    static (int UserVersion, string Integrity, IReadOnlyList<string> Rows) ReadDbState(string dbPath)
    {
        using var db = new NativeSqlite.Connection(dbPath, readOnly: true);
        var uv = db.QueryInt("PRAGMA user_version;");
        var ic = string.Join("; ", db.QueryStrings("PRAGMA integrity_check;"));
        var rows = db.QueryStrings("SELECT id || ':' || title FROM notes ORDER BY id;");
        return (uv, ic, rows);
    }

    static byte[] BuildDeterministicSqliteBytes(int totalSize, ushort rawPageSize, uint changeCounter, uint pageCount, uint userVersion, int mul, int add)
    {
        var buf = new byte[totalSize];
        "SQLite format 3\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), rawPageSize);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), changeCounter);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(28, 4), pageCount);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(60, 4), userVersion);
        for (var i = 100; i < totalSize; i++)
        {
            buf[i] = (byte)((i * mul + add) & 0xFF);
        }

        return buf;
    }

    [Fact]
    public async Task Cross_language_wire_json_and_sqlite_meta_match_minnex_core_byte_for_byte()
    {
        // Golden fixtures generated directly by @tjalve/minnex-storage (minnex.core).
        const string expectedContractJson =
            "{\n"
            + "  \"format\": \"minnex.storage-contract/1\",\n"
            + "  \"app\": \"photos\",\n"
            + "  \"dataSchemaVersion\": 14,\n"
            + "  \"sqliteDatabases\": [\n"
            + "    {\n"
            + "      \"path\": \"photos.sqlite\",\n"
            + "      \"userVersion\": 14\n"
            + "    },\n"
            + "    {\n"
            + "      \"path\": \"db/aux.sqlite\",\n"
            + "      \"userVersion\": 3\n"
            + "    }\n"
            + "  ],\n"
            + "  \"noteFormatVersion\": 2,\n"
            + "  \"backupGlobs\": [\n"
            + "    \"photos.sqlite\",\n"
            + "    \"settings.json\",\n"
            + "    \"notes/**\"\n"
            + "  ],\n"
            + "  \"excludeGlobs\": [\n"
            + "    \".backups/**\"\n"
            + "  ]\n"
            + "}\n";

        var parsedContract = StorageContract.ParseJson(expectedContractJson);
        Assert.Equal(expectedContractJson, parsedContract.ToJsonString());
        Assert.Equal(
            new Dictionary<string, int> { ["photos.sqlite"] = 14, ["db/aux.sqlite"] = 3, ["noteFormatVersion"] = 2 },
            parsedContract.GetSchemaVersions());

        const string expectedFullJournalJson =
            "{\n"
            + "  \"format\": \"minnex.migration-journal/1\",\n"
            + "  \"app\": \"photos\",\n"
            + "  \"phase\": \"rolling_back\",\n"
            + "  \"fromVersion\": \"0.9.7\",\n"
            + "  \"toVersion\": \"0.9.8\",\n"
            + "  \"fromSchemaVersions\": {\n"
            + "    \"photos.sqlite\": 13,\n"
            + "    \"db/aux.sqlite\": 2\n"
            + "  },\n"
            + "  \"toSchemaVersions\": {\n"
            + "    \"photos.sqlite\": 14,\n"
            + "    \"db/aux.sqlite\": 3,\n"
            + "    \"noteFormatVersion\": 2\n"
            + "  },\n"
            + "  \"snapshotDir\": \"pre-v0.9.7-to-v0.9.8-20270115T180000Z\",\n"
            + "  \"startedAt\": \"2027-01-15T18:00:00.000Z\",\n"
            + "  \"updatedAt\": \"2027-01-15T18:00:05.123Z\",\n"
            + "  \"bootFailureCount\": 1,\n"
            + "  \"prevBinaryPath\": \"/Applications/.Minnex Photos.app.prev\",\n"
            + "  \"activeBinaryPath\": \"/Applications/Minnex Photos.app\",\n"
            + "  \"snapshotMode\": \"cow-reflink\",\n"
            + "  \"failureReason\": null,\n"
            + "  \"rollbackLogPath\": null\n"
            + "}\n";

        var parsedFullJournal = MigrationJournal.ParseJson(expectedFullJournalJson);
        Assert.Equal(expectedFullJournalJson, parsedFullJournal.ToJsonString());
        Assert.Equal(MigrationPhase.RollingBack, parsedFullJournal.Phase);
        Assert.Equal(SnapshotMode.CowReflink, parsedFullJournal.SnapshotMode);

        const string expectedMinJournalJson =
            "{\n"
            + "  \"format\": \"minnex.migration-journal/1\",\n"
            + "  \"app\": \"study\",\n"
            + "  \"phase\": \"committed\",\n"
            + "  \"fromVersion\": \"0.9.1\",\n"
            + "  \"toVersion\": \"0.9.2\",\n"
            + "  \"fromSchemaVersions\": {\n"
            + "    \"study.sqlite\": 1\n"
            + "  },\n"
            + "  \"toSchemaVersions\": {\n"
            + "    \"study.sqlite\": 2\n"
            + "  },\n"
            + "  \"snapshotDir\": \"pre-v0.9.1-to-v0.9.2-20270115T180000Z\",\n"
            + "  \"startedAt\": \"2027-01-15T18:00:00.000Z\",\n"
            + "  \"updatedAt\": \"2027-01-15T18:00:02.000Z\",\n"
            + "  \"bootFailureCount\": 0\n"
            + "}\n";

        var parsedMinJournal = MigrationJournal.ParseJson(expectedMinJournalJson);
        Assert.Equal(expectedMinJournalJson, parsedMinJournal.ToJsonString());

        // Verify exact SQLite header & sampledBlocksSha256 against @tjalve/minnex-storage for BOTH small (<64 KiB) and multi-block (>192 KiB) binaries.
        var smallPath = Path.Combine(root, "small.sqlite");
        var largePath = Path.Combine(root, "large.sqlite");
        await File.WriteAllBytesAsync(smallPath, BuildDeterministicSqliteBytes(8192, 4096, 7, 2, 13, 31, 17));
        await File.WriteAllBytesAsync(largePath, BuildDeterministicSqliteBytes(300_000, 1, 42, 5, 99, 73, 9));

        var smallMeta = MigrationSnapshot.ReadSqliteMeta(smallPath);
        var smallSha = await MigrationSnapshot.ComputeFileSha256Async(smallPath);
        Assert.NotNull(smallMeta);
        Assert.Equal(13, smallMeta.UserVersion);
        Assert.Equal(4096, smallMeta.PageSize);
        Assert.Equal(2, smallMeta.PageCount);
        Assert.Equal(7, smallMeta.ChangeCounter);
        Assert.Equal("55141e2d27df304c25c7c1396887edb62121b3b4406cddc444a740354b387b08", smallMeta.HeaderSha256);
        Assert.Equal("6de4515c26f113cd6d28d71a5b121821a15341bdd090880c08a1acee7edf4eb3", smallMeta.SampledBlocksSha256);
        Assert.Equal("53cdde060a48f5f6b11264bf5345dd593d18f5febb25962860c543668a01fad9", smallSha);

        var largeMeta = MigrationSnapshot.ReadSqliteMeta(largePath);
        var largeSha = await MigrationSnapshot.ComputeFileSha256Async(largePath);
        Assert.NotNull(largeMeta);
        Assert.Equal(99, largeMeta.UserVersion);
        Assert.Equal(65536, largeMeta.PageSize);
        Assert.Equal(5, largeMeta.PageCount);
        Assert.Equal(42, largeMeta.ChangeCounter);
        Assert.Equal("f2e8eef11212696888ce7902c4c2b14819771c803f0d0e3c444458782a32e628", largeMeta.HeaderSha256);
        Assert.Equal("42df368ba70cf1bc47c6af5771a1bee622aae543e32b02b1a719322c1d7d675f", largeMeta.SampledBlocksSha256);
        Assert.Equal("03c2f1fe093b3359eade8778fb1929cf9f1692b70e848d534667c6c8e16e6ffe", largeSha);

        const string expectedManifestJson =
            "{\n"
            + "  \"format\": \"minnex.snapshot-manifest/1\",\n"
            + "  \"app\": \"photos\",\n"
            + "  \"fromVersion\": \"0.9.7\",\n"
            + "  \"toVersion\": \"0.9.8\",\n"
            + "  \"createdAt\": \"2027-01-15T18:00:00.000Z\",\n"
            + "  \"mode\": \"cow-reflink\",\n"
            + "  \"totalBytes\": 308224,\n"
            + "  \"files\": [\n"
            + "    {\n"
            + "      \"relativePath\": \"notes/a+b<1>.md\",\n"
            + "      \"kind\": \"plain\",\n"
            + "      \"sizeBytes\": 32,\n"
            + "      \"mode\": 420,\n"
            + "      \"sha256\": \"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\n"
            + "      \"cowReflink\": true\n"
            + "    },\n"
            + "    {\n"
            + "      \"relativePath\": \"photos.sqlite\",\n"
            + "      \"kind\": \"sqlite\",\n"
            + "      \"sizeBytes\": 300000,\n"
            + "      \"mode\": 420,\n"
            + "      \"sha256\": null,\n"
            + "      \"cowReflink\": true,\n"
            + "      \"sqliteMeta\": {\n"
            + "        \"userVersion\": 99,\n"
            + "        \"pageSize\": 65536,\n"
            + "        \"pageCount\": 5,\n"
            + "        \"changeCounter\": 42,\n"
            + "        \"headerSha256\": \"f2e8eef11212696888ce7902c4c2b14819771c803f0d0e3c444458782a32e628\",\n"
            + "        \"sampledBlocksSha256\": \"42df368ba70cf1bc47c6af5771a1bee622aae543e32b02b1a719322c1d7d675f\"\n"
            + "      }\n"
            + "    },\n"
            + "    {\n"
            + "      \"relativePath\": \"small.sqlite\",\n"
            + "      \"kind\": \"sqlite\",\n"
            + "      \"sizeBytes\": 8192,\n"
            + "      \"mode\": 384,\n"
            + "      \"sha256\": \"53cdde060a48f5f6b11264bf5345dd593d18f5febb25962860c543668a01fad9\",\n"
            + "      \"cowReflink\": false,\n"
            + "      \"sqliteMeta\": {\n"
            + "        \"userVersion\": 13,\n"
            + "        \"pageSize\": 4096,\n"
            + "        \"pageCount\": 2,\n"
            + "        \"changeCounter\": 7,\n"
            + "        \"headerSha256\": \"55141e2d27df304c25c7c1396887edb62121b3b4406cddc444a740354b387b08\",\n"
            + "        \"sampledBlocksSha256\": \"6de4515c26f113cd6d28d71a5b121821a15341bdd090880c08a1acee7edf4eb3\"\n"
            + "      }\n"
            + "    }\n"
            + "  ]\n"
            + "}\n";

        var parsedManifest = SnapshotManifest.ParseJson(expectedManifestJson);
        Assert.Equal(expectedManifestJson, parsedManifest.ToJsonString());

        // Also construct the manifest programmatically in C# and verify emitted JSON is byte-identical!
        var builtManifest = new SnapshotManifest
        {
            App = "photos",
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            CreatedAt = "2027-01-15T18:00:00.000Z",
            Mode = SnapshotMode.CowReflink,
            TotalBytes = 308224,
            Files =
            [
                new SnapshotManifestFile
                {
                    RelativePath = "notes/a+b<1>.md",
                    Kind = SnapshotFileKind.Plain,
                    SizeBytes = 32,
                    Mode = 420,
                    Sha256 = new string('a', 64),
                    CowReflink = true,
                },
                new SnapshotManifestFile
                {
                    RelativePath = "photos.sqlite",
                    Kind = SnapshotFileKind.Sqlite,
                    SizeBytes = 300000,
                    Mode = 420,
                    Sha256 = null,
                    CowReflink = true,
                    SqliteMeta = largeMeta,
                },
                new SnapshotManifestFile
                {
                    RelativePath = "small.sqlite",
                    Kind = SnapshotFileKind.Sqlite,
                    SizeBytes = 8192,
                    Mode = 384,
                    Sha256 = smallSha,
                    CowReflink = false,
                    SqliteMeta = smallMeta,
                },
            ],
        };
        Assert.Equal(expectedManifestJson, builtManifest.ToJsonString());
    }

    [Fact]
    public async Task Validates_and_rejects_malformed_storage_contracts_journals_and_manifests()
    {
        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 14,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 14)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite", "settings.json", "notes/**"],
            ExcludeGlobs = [".backups/**"],
        };
        var cFile = Path.Combine(root, "storage-contract.json");
        await StorageContract.WriteAsync(cFile, contract);
        Assert.Equal(contract.ToJsonString(), (await StorageContract.ReadAsync(cFile)).ToJsonString());
        Assert.Equal(contract.ToJsonString(), StorageContract.Read(cFile).ToJsonString());

        void AssertBadContract(Action<JsonObject> mutate)
        {
            var obj = contract.ToJson();
            mutate(obj);
            var ex = Assert.Throws<StorageContractException>(() => StorageContract.Parse(obj));
            Assert.Equal("invalid-storage-contract", ex.Code);
        }

        AssertBadContract(o => o["extra"] = true);
        AssertBadContract(o => o["format"] = "wrong/1");
        AssertBadContract(o => o["app"] = "Photos-Bad");
        AssertBadContract(o => o["dataSchemaVersion"] = -1);
        AssertBadContract(o => o["dataSchemaVersion"] = 1.5);
        AssertBadContract(o => o["sqliteDatabases"] = new JsonArray(new JsonObject { ["path"] = "../escape.sqlite", ["userVersion"] = 1 }));
        AssertBadContract(o => o["sqliteDatabases"] = new JsonArray(new JsonObject { ["path"] = "/abs.sqlite", ["userVersion"] = 1 }));
        AssertBadContract(o => o["sqliteDatabases"] = new JsonArray(new JsonObject { ["path"] = ".backups/a.sqlite", ["userVersion"] = 1 }));
        AssertBadContract(o => o["sqliteDatabases"] = new JsonArray(
            new JsonObject { ["path"] = "dup.sqlite", ["userVersion"] = 1 },
            new JsonObject { ["path"] = "dup.sqlite", ["userVersion"] = 2 }));

        var journal = new MigrationJournal
        {
            App = "study",
            Phase = MigrationPhase.Migrating,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            FromSchemaVersions = new Dictionary<string, int> { ["study.sqlite"] = 4 },
            ToSchemaVersions = new Dictionary<string, int> { ["study.sqlite"] = 5 },
            SnapshotDir = "pre-v0.9.7-to-v0.9.8-20270115T180000Z",
            StartedAt = "2027-01-15T18:00:00.000Z",
            UpdatedAt = "2027-01-15T18:00:01.000Z",
            BootFailureCount = 0,
            SnapshotMode = SnapshotMode.CowReflink,
        };
        var jFile = MigrationSnapshot.JournalPath(Path.Combine(root, "state"));
        Assert.Null(await MigrationJournal.ReadAsync(jFile));
        Assert.Null(MigrationJournal.Read(jFile));
        await MigrationJournal.WriteAsync(jFile, journal);
        Assert.Equal(journal.ToJsonString(), (await MigrationJournal.ReadAsync(jFile))!.ToJsonString());
        MigrationJournal.Delete(jFile);
        Assert.Null(MigrationJournal.Read(jFile));

        void AssertBadJournal(Action<JsonObject> mutate)
        {
            var obj = journal.ToJson();
            mutate(obj);
            var ex = Assert.Throws<MigrationSchemaException>(() => MigrationJournal.Parse(obj));
            Assert.Equal("invalid-migration-journal", ex.Code);
        }

        AssertBadJournal(o => o["extra"] = 1);
        AssertBadJournal(o => o["phase"] = "unknown");
        AssertBadJournal(o => o["snapshotDir"] = "../outside");
        AssertBadJournal(o => o["bootFailureCount"] = -1);
        AssertBadJournal(o => o["startedAt"] = "not-a-date");

        var manifest = new SnapshotManifest
        {
            App = "study",
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            CreatedAt = "2027-01-15T18:00:00.000Z",
            Mode = SnapshotMode.CowReflink,
            TotalBytes = 4096,
            Files =
            [
                new SnapshotManifestFile
                {
                    RelativePath = "study.sqlite",
                    Kind = SnapshotFileKind.Sqlite,
                    SizeBytes = 4096,
                    Mode = 420,
                    Sha256 = new string('a', 64),
                    CowReflink = true,
                },
            ],
        };
        var mFile = MigrationSnapshot.ManifestPath(Path.Combine(root, "snap"));
        await SnapshotManifest.WriteAsync(mFile, manifest);
        Assert.Equal(manifest.ToJsonString(), (await SnapshotManifest.ReadAsync(mFile)).ToJsonString());

        void AssertBadManifest(Action<JsonObject> mutate)
        {
            var obj = manifest.ToJson();
            mutate(obj);
            var ex = Assert.Throws<MigrationSchemaException>(() => SnapshotManifest.Parse(obj));
            Assert.Equal("invalid-snapshot-manifest", ex.Code);
        }

        AssertBadManifest(o => o["bogus"] = 1);
        AssertBadManifest(o => ((JsonObject)((JsonArray)o["files"]!)[0]!)["sha256"] = "NOT_HEX");
        AssertBadManifest(o => ((JsonObject)((JsonArray)o["files"]!)[0]!)["relativePath"] = "../bad.sqlite");
    }

    [Fact]
    public void Matches_relative_globs_and_resolves_targets_excluding_backups_symlinks_and_sidecars()
    {
        Assert.True(StorageContract.MatchRelativeGlob("notes/welcome.md", "notes/**"));
        Assert.True(StorageContract.MatchRelativeGlob("notes/a/b/c.md", "notes/**"));
        Assert.True(StorageContract.MatchRelativeGlob("a.md", "**/*.md"));
        Assert.True(StorageContract.MatchRelativeGlob("dir/a.md", "**/*.md"));
        Assert.True(StorageContract.MatchRelativeGlob("collections/x/meta.json", "collections/*/meta.json"));
        Assert.False(StorageContract.MatchRelativeGlob("collections/x/y/meta.json", "collections/*/meta.json"));
        Assert.True(StorageContract.MatchRelativeGlob("file1.txt", "file?.txt"));
        Assert.True(StorageContract.MatchRelativeGlob("dir/a+b(1).json", "dir/a+b(1).json"));

        var dataDir = Path.Combine(root, "data");
        CreateSampleWalDb(Path.Combine(dataDir, "study.sqlite"), 1, (1, "alpha"));
        File.WriteAllText(Path.Combine(dataDir, "study.sqlite-wal"), "stale-wal");
        File.WriteAllText(Path.Combine(dataDir, "study.sqlite-shm"), "stale-shm");
        File.WriteAllText(Path.Combine(dataDir, "settings.json"), "{\"theme\":\"light\"}\n");
        Directory.CreateDirectory(Path.Combine(dataDir, "notes", "sub"));
        File.WriteAllText(Path.Combine(dataDir, "notes", "sub", "one.md"), "# Note 1\n");
        File.WriteAllText(Path.Combine(dataDir, "notes", "sub", "one.md.restoring"), "temp");
        Directory.CreateDirectory(Path.Combine(dataDir, ".backups", "old"));
        File.WriteAllText(Path.Combine(dataDir, ".backups", "old", "study.sqlite"), "old-backup");

        if (!OperatingSystem.IsWindows())
        {
            var outside = Path.Combine(root, "outside.md");
            File.WriteAllText(outside, "secret");
            File.CreateSymbolicLink(Path.Combine(dataDir, "notes", "escape.md"), outside);
        }

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 1,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 1)],
            NoteFormatVersion = 1,
            BackupGlobs = ["study.sqlite", "settings.json", "notes/**"],
            ExcludeGlobs = [".backups/**"],
        };

        var targets = StorageContract.ResolveBackupTargets(dataDir, contract);
        Assert.Equal(
            [
                ("notes/sub/one.md", SnapshotFileKind.Plain),
                ("notes/sub/one.md.restoring", SnapshotFileKind.Plain),
                ("settings.json", SnapshotFileKind.Plain),
                ("study.sqlite", SnapshotFileKind.Sqlite),
            ],
            targets.Select(t => (t.RelativePath, t.Kind)).ToArray());
    }

    [Fact]
    public void Writes_files_durably_without_leaving_temp_files_and_preserves_target_on_error()
    {
        var target = Path.Combine(root, "durable", "doc.json");
        DurableFileIO.WriteJsonAtomic(target, new JsonObject { ["ok"] = true });
        Assert.Equal("{\n  \"ok\": true\n}\n", File.ReadAllText(target));
        Assert.Equal(["doc.json"], Directory.GetFiles(Path.GetDirectoryName(target)!).Select(f => Path.GetFileName(f)!).ToArray());
        DurableFileIO.FsyncDirectory(Path.GetDirectoryName(target)!);

        var ex = Assert.Throws<IOException>(() => DurableFileIO.WriteTextDurable(
            target,
            "corrupt",
            fsOps: new MigrationFsOps
            {
                OpenHandle = (_, _, _, _) => throw new IOException("ENOSPC: injected", unchecked((int)0x8007001Cu)),
            }));
        Assert.Contains("ENOSPC", ex.Message, StringComparison.Ordinal);
        Assert.Equal("{\n  \"ok\": true\n}\n", File.ReadAllText(target));
        Assert.Equal(["doc.json"], Directory.GetFiles(Path.GetDirectoryName(target)!).Select(f => Path.GetFileName(f)!).ToArray());
    }

    [Fact]
    public async Task Runs_full_guarded_migration_from_v1_to_v2_and_commits_cleanly()
    {
        var paths = MakePaths("happy");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "Intro"), (2, "Chapter 1"));
        Directory.CreateDirectory(Path.Combine(paths.Data, "notes"));
        var notePath = Path.Combine(paths.Data, "notes", "a.md");
        await File.WriteAllTextAsync(notePath, "Hello v1\n");
        var roPath = Path.Combine(paths.Data, "readonly.json");
        await File.WriteAllTextAsync(roPath, "{\"v\":1}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(notePath, (UnixFileMode)0x1A0 /* 0o640 */);
            File.SetUnixFileMode(roPath, (UnixFileMode)0x124 /* 0o444 */);
        }

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 1,
            BackupGlobs = ["study.sqlite", "notes/**", "readonly.json"],
            ExcludeGlobs = [".backups/**"],
        };

        var result = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.1",
            ToVersion = "0.9.2",
            MigrateAsync = async (ctx, ct) =>
            {
                using (var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "study.sqlite")))
                {
                    db.Execute("ALTER TABLE notes ADD COLUMN migrated INTEGER NOT NULL DEFAULT 1;");
                    db.Execute("INSERT INTO notes (id, title, migrated) VALUES (3, 'Added in v2', 1);");
                    db.Execute("PRAGMA user_version = 2;");
                }

                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "notes", "a.md"), "Hello v2\n", ct);
            },
            VerifyAsync = (ctx, _) =>
            {
                var state = ReadDbState(Path.Combine(ctx.DataDir, "study.sqlite"));
                Assert.Equal(2, state.UserVersion);
                Assert.Equal(3, state.Rows.Count);
                return Task.CompletedTask;
            },
        });

        Assert.Equal(GuardedMigrationOutcome.Committed, result.Outcome);
        Assert.Equal(MigrationPhase.Committed, result.Journal.Phase);
        Assert.Equal(new Dictionary<string, int> { ["study.sqlite"] = 1 }, result.Journal.FromSchemaVersions);
        Assert.Equal(new Dictionary<string, int> { ["study.sqlite"] = 2, ["noteFormatVersion"] = 1 }, result.Journal.ToSchemaVersions);
        Assert.Null(result.RollbackLogPath);

        var finalState = ReadDbState(dbPath);
        Assert.Equal(2, finalState.UserVersion);
        Assert.Equal("ok", finalState.Integrity);
        Assert.Equal(["1:Intro", "2:Chapter 1", "3:Added in v2"], finalState.Rows);
        Assert.Equal("Hello v2\n", await File.ReadAllTextAsync(notePath));
    }

    [Fact]
    public async Task Enforces_phase_c_preflight_free_space_check_with_zero_mutations()
    {
        var paths = MakePaths("nospace");
        var dbPath = Path.Combine(paths.Data, "photos.sqlite");
        CreateSampleWalDb(dbPath, 13, (1, "photo-1"));
        var preSha = await MigrationSnapshot.ComputeFileSha256Async(dbPath);

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 14,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 14)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        var ex = await Assert.ThrowsAsync<MigrationInsufficientDiskSpaceException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "photos",
                Paths = paths,
                Contract = contract,
                FromVersion = "0.9.7",
                ToVersion = "0.9.8",
                ForceStreamingFallback = true,
                FsOps = new MigrationFsOps { GetAvailableFreeBytes = _ => 4L * 1024 * 1024 },
                MigrateAsync = (_, _) => throw new InvalidOperationException("migrate must never run"),
            }));

        Assert.Equal("migration_insufficient_disk_space", ex.Code);
        Assert.Equal(4L * 1024 * 1024, ex.AvailableBytes);
        Assert.True(ex.RequiredBytes > MigrationSnapshot.DefaultDiskSpaceSafetyFloorBytes);
        Assert.Equal(ex.RequiredBytes - ex.AvailableBytes, ex.ShortfallBytes);
        Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(paths.State)));
        Assert.Equal(preSha, await MigrationSnapshot.ComputeFileSha256Async(dbPath));
    }

    [Fact]
    public async Task Emits_streaming_progress_and_cancels_cleanly_before_migrating()
    {
        var paths = MakePaths("cancel");
        Directory.CreateDirectory(paths.Data);
        var bigFile = Path.Combine(paths.Data, "notes.bin");
        var payload = new byte[1024 * 1024];
        Array.Fill(payload, (byte)0x33);
        await File.WriteAllBytesAsync(bigFile, payload);
        var preSha = await MigrationSnapshot.ComputeFileSha256Async(bigFile);

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [],
            NoteFormatVersion = 2,
            BackupGlobs = ["notes.bin"],
            ExcludeGlobs = [".backups/**"],
        };

        using var cts = new CancellationTokenSource();
        var events = new List<MigrationSnapshotProgress>();
        var migrateCalled = false;

        var ex = await Assert.ThrowsAsync<MigrationCancelledException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(
                new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = paths,
                    Contract = contract,
                    FromVersion = "0.9.1",
                    ToVersion = "0.9.2",
                    ForceStreamingFallback = true,
                    StreamingChunkBytes = 64 * 1024,
                    ProgressIntervalMs = 0,
                    OnProgress = progress =>
                    {
                        events.Add(progress);
                        if (progress.CopiedBytes >= 256 * 1024) cts.Cancel();
                    },
                    MigrateAsync = (_, _) =>
                    {
                        migrateCalled = true;
                        return Task.CompletedTask;
                    },
                },
                cts.Token));

        Assert.Equal("migration_cancelled", ex.Code);
        Assert.False(migrateCalled);
        Assert.True(events.Count >= 2);
        Assert.Equal("snapshotting", events[0].Phase);
        Assert.Equal("streaming", events[0].Mode);
        Assert.Equal("notes.bin", events[0].CurrentFile);
        Assert.True(events[0].Cancellable);
        Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(paths.State)));
        var backupsDir = MigrationSnapshot.BackupsDir(paths.Data);
        Assert.Empty(Directory.Exists(backupsDir) ? Directory.GetFileSystemEntries(backupsDir) : []);
        Assert.Equal(preSha, await MigrationSnapshot.ComputeFileSha256Async(bigFile));
    }

    [Fact]
    public async Task Rolls_back_atomically_writes_sanitized_logs_and_escalates_to_auto_fallback_prev()
    {
        var paths = MakePaths("rollback");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 3, (1, "My Secret Private Diary"), (2, "Second row"));
        var settingsPath = Path.Combine(paths.Data, "settings.json");
        await File.WriteAllTextAsync(settingsPath, "{\"v\":3}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(settingsPath, (UnixFileMode)0x180 /* 0o600 */);
        }

        var preDbSha = await MigrationSnapshot.ComputeFileSha256Async(dbPath);
        var preSettingsSha = await MigrationSnapshot.ComputeFileSha256Async(settingsPath);

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 4,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 4)],
            NoteFormatVersion = 0,
            BackupGlobs = ["study.sqlite", "settings.json"],
            ExcludeGlobs = [".backups/**"],
        };

        var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.3",
            ToVersion = "0.9.4",
            PrevBinaryPath = "/Applications/.Minnex Study.app.prev",
            ActiveBinaryPath = "/Applications/Minnex Study.app",
            MigrateAsync = async (ctx, ct) =>
            {
                using (var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "study.sqlite")))
                {
                    db.Execute("PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
                    db.Execute("DELETE FROM notes; INSERT INTO notes VALUES (99, 'corrupted'); PRAGMA user_version = 4;");
                }

                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "settings.json"), "{\"v\":4}\n", ct);
                throw new InvalidOperationException($"Simulated failure at {Path.Combine(ctx.DataDir, "study.sqlite")}");
            },
        });

        Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
        Assert.Equal(MigrationPhase.RolledBack, res.Journal.Phase);
        Assert.Equal(1, res.Journal.BootFailureCount);
        Assert.NotNull(res.RollbackLogPath);

        var logText = await File.ReadAllTextAsync(res.RollbackLogPath);
        Assert.Contains("app=study", logText, StringComparison.Ordinal);
        Assert.Contains("failedPhase=migrating", logText, StringComparison.Ordinal);
        Assert.DoesNotContain("My Secret Private Diary", logText, StringComparison.Ordinal);
        Assert.DoesNotContain(root, logText, StringComparison.Ordinal);

        Assert.Equal(preDbSha, await MigrationSnapshot.ComputeFileSha256Async(dbPath));
        Assert.Equal(preSettingsSha, await MigrationSnapshot.ComputeFileSha256Async(settingsPath));
        var restoredState = ReadDbState(dbPath);
        Assert.Equal(3, restoredState.UserVersion);
        Assert.Equal("ok", restoredState.Integrity);
        Assert.Equal(["1:My Secret Private Diary", "2:Second row"], restoredState.Rows);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0x180, (int)File.GetUnixFileMode(settingsPath) & 0x1FF);
        }

        // Second boot without acknowledging rolled_back escalates to AutoFallbackPrev (bootFailureCount >= 2).
        var boot2 = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
        {
            App = "study",
            Paths = paths,
        });
        Assert.Equal(MigrationRecoveryOutcome.AutoFallbackPrev, boot2.Outcome);
        Assert.Equal(2, boot2.Journal!.BootFailureCount);

        Assert.True(MigrationSnapshot.AcknowledgeRolledBackMigration(paths.State));
        Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(paths.State)));
    }

    [Fact]
    public async Task Refuses_rollback_when_snapshot_is_tampered_without_overwriting_target()
    {
        var paths = MakePaths("tamper");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "original"));

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 0,
            BackupGlobs = ["study.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        var snap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "study",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "1.0.0",
            ToVersion = "1.1.0",
            ForceStreamingFallback = true,
        });

        var snapDb = Path.Combine(snap.SnapshotDir, "study.sqlite");
        var bytes = await File.ReadAllBytesAsync(snapDb);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(snapDb, bytes);

        var ex = await Assert.ThrowsAsync<MigrationSnapshotCorruptException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                ForceStreamingFallback = true,
            }));
        Assert.Equal("migration_snapshot_corrupt", ex.Code);
        Assert.Equal("ok", ReadDbState(dbPath).Integrity);
    }

    [Fact]
    public async Task Retains_at_most_2_committed_snapshots_prunes_over_30_days_and_protects_uncommitted_journals()
    {
        var paths = MakePaths("retention");
        var dbPath = Path.Combine(paths.Data, "photos.sqlite");
        CreateSampleWalDb(dbPath, 10, (1, "img"));

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 11,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 11)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        var baseTime = DateTimeOffset.Parse("2027-03-01T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);

        var sOldExpired = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.1",
            ToVersion = "0.9.2",
            Now = () => baseTime.AddDays(-45),
        });
        var s3 = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.2",
            ToVersion = "0.9.3",
            Now = () => baseTime.AddDays(-10),
        });
        var s2 = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.3",
            ToVersion = "0.9.4",
            Now = () => baseTime.AddDays(-5),
        });
        var s1 = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.4",
            ToVersion = "0.9.5",
            Now = () => baseTime.AddDays(-1),
        });

        // Reference sOldExpired from an uncommitted journal to prove protection.
        MigrationJournal.Write(MigrationSnapshot.JournalPath(paths.State), new MigrationJournal
        {
            App = "photos",
            Phase = MigrationPhase.RollingBack,
            FromVersion = "0.9.1",
            ToVersion = "0.9.2",
            FromSchemaVersions = new Dictionary<string, int> { ["photos.sqlite"] = 10 },
            ToSchemaVersions = new Dictionary<string, int> { ["photos.sqlite"] = 11 },
            SnapshotDir = sOldExpired.SnapshotName,
            StartedAt = baseTime.AddDays(-45).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            UpdatedAt = baseTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            BootFailureCount = 1,
        });

        var listed = MigrationSnapshot.ListBackups(paths.Data, paths.State);
        Assert.Equal(4, listed.Count);
        Assert.True(listed.Single(b => b.Name == sOldExpired.SnapshotName).Protected);
        Assert.False(listed.Single(b => b.Name == s1.SnapshotName).Protected);

        // Prune: sOldExpired MUST be kept (protected), s1 & s2 kept (2 newest committed), s3 deleted!
        var pruned = MigrationSnapshot.PruneCommittedBackups(new PruneCommittedBackupsOptions
        {
            DataDir = paths.Data,
            StateDir = paths.State,
            Now = () => baseTime,
        });
        Assert.Equal([s3.SnapshotName], pruned.Deleted);
        Assert.Equal([s1.SnapshotName, s2.SnapshotName, sOldExpired.SnapshotName], pruned.Kept);

        // Settings -> Storage DeleteCommittedBackups deletes s1 & s2, skips protected sOldExpired!
        var manualDel = MigrationSnapshot.DeleteCommittedBackups(new DeleteCommittedBackupsOptions
        {
            DataDir = paths.Data,
            StateDir = paths.State,
        });
        Assert.Equal([s1.SnapshotName, s2.SnapshotName], manualDel.Deleted);
        Assert.Equal([sOldExpired.SnapshotName], manualDel.SkippedProtected);

        // Once committed, sOldExpired (> 30 days) is pruned cleanly!
        MigrationJournal.Write(MigrationSnapshot.JournalPath(paths.State), new MigrationJournal
        {
            App = "photos",
            Phase = MigrationPhase.Committed,
            FromVersion = "0.9.1",
            ToVersion = "0.9.2",
            FromSchemaVersions = new Dictionary<string, int> { ["photos.sqlite"] = 10 },
            ToSchemaVersions = new Dictionary<string, int> { ["photos.sqlite"] = 11 },
            SnapshotDir = sOldExpired.SnapshotName,
            StartedAt = baseTime.AddDays(-45).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            UpdatedAt = baseTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            BootFailureCount = 0,
        });

        var finalPrune = MigrationSnapshot.PruneCommittedBackups(new PruneCommittedBackupsOptions
        {
            DataDir = paths.Data,
            StateDir = paths.State,
            Now = () => baseTime,
        });
        Assert.Equal([sOldExpired.SnapshotName], finalPrune.Deleted);
        Assert.Empty(MigrationSnapshot.ListBackups(paths.Data, paths.State));
    }

    [Fact]
    public void ReadSqliteMeta_returns_null_for_non_sqlite_files()
    {
        var plain = Path.Combine(root, "plain.txt");
        File.WriteAllText(plain, "not sqlite");
        Assert.Null(MigrationSnapshot.ReadSqliteMeta(plain));
    }

    [Fact]
    public async Task Supports_custom_sqlite_delegates_non_wal_checkpoint_and_verification_failure_rollback()
    {
        var paths = new MinnexPaths(
            Path.Combine(root, "delegates", "data"),
            Path.Combine(root, "delegates", "cache"),
            Path.Combine(root, "delegates", "logs"),
            Path.Combine(root, "delegates", "state"),
            Path.Combine(root, "delegates", "packs"),
            Path.Combine(root, "delegates", "apps"),
            Path.Combine(root, "delegates", "archive"));

        var dbPath = Path.Combine(paths.Data, "photos.sqlite");
        CreateSampleWalDb(dbPath, 13, (1, "keep"));
        var preSha = await MigrationSnapshot.ComputeFileSha256Async(dbPath);

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 14,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 14)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        var checkpointCalled = false;
        var verifyCalls = 0;
        var closeCalled = false;

        var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "photos",
            Paths = paths, // Implicit conversion from MinnexPaths -> MigrationPaths.
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            SqliteBusyTimeoutMs = 4321,
            CloseConnectionsAsync = _ =>
            {
                closeCalled = true;
                return Task.CompletedTask;
            },
            CheckpointDatabase = (path, timeoutMs, _) =>
            {
                checkpointCalled = true;
                Assert.Equal(Path.GetFullPath(dbPath), Path.GetFullPath(path));
                Assert.Equal(4321, timeoutMs);
                // First fold via native so -wal is absent, then return non-WAL (0, -1, -1).
                NativeSqlite.CheckpointWalTruncate(path, timeoutMs);
                return Task.FromResult(new SqliteCheckpointResult(0, -1, -1));
            },
            VerifySqliteDatabase = (path, _) =>
            {
                verifyCalls++;
                if (verifyCalls == 1)
                {
                    throw new MigrationVerificationException("simulated quick_check failure", path);
                }

                NativeSqlite.VerifyQuickCheck(path);
                return Task.CompletedTask;
            },
            MigrateAsync = (ctx, _) =>
            {
                using var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "photos.sqlite"));
                db.Execute("UPDATE notes SET title = 'mutated'; PRAGMA user_version = 14;");
                return Task.CompletedTask;
            },
        });

        Assert.True(closeCalled);
        Assert.True(checkpointCalled);
        Assert.Equal(2, verifyCalls);
        Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
        Assert.IsType<MigrationVerificationException>(res.Error);
        Assert.Equal("migration_verification_failed", ((MigrationVerificationException)res.Error!).Code);
        Assert.Equal(preSha, await MigrationSnapshot.ComputeFileSha256Async(dbPath));
        Assert.Equal(13, ReadDbState(dbPath).UserVersion);
    }

    [Fact]
    public async Task Never_overwrites_an_existing_uncommitted_journal_and_recovers_it_first()
    {
        var paths = MakePaths("existing-uncommitted");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "v1-row"));
        var preSha = await MigrationSnapshot.ComputeFileSha256Async(dbPath);

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 0,
            BackupGlobs = ["study.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        // Crash mid-migration so migration-journal.json stays in phase="migrating".
        _ = await Assert.ThrowsAsync<MigrationFailpointException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = paths,
                Contract = contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                OnFailpoint = (fp, _) => fp == FailpointBarrier.DuringMigration
                    ? throw new MigrationFailpointException(fp)
                    : Task.CompletedTask,
                MigrateAsync = (_, _) => Task.CompletedTask,
            }));

        // Corrupt live DB to verify recovery restores from snapshot instead of starting a new migration over corrupted data.
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute("DELETE FROM notes; PRAGMA user_version = 99;");
        }

        var migrateInvoked = false;
        var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = paths,
            Contract = contract,
            FromVersion = "1.0.0",
            ToVersion = "1.1.0",
            MigrateAsync = (_, _) =>
            {
                migrateInvoked = true;
                return Task.CompletedTask;
            },
        });

        Assert.False(migrateInvoked);
        Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
        Assert.Equal(preSha, await MigrationSnapshot.ComputeFileSha256Async(dbPath));
        Assert.Equal(1, ReadDbState(dbPath).UserVersion);
    }

    static void WriteSparseCloneForNonCowHost(string src, string dst)
    {
        const int sampleBytes = 65_536;
        using var srcHandle = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var totalSize = RandomAccess.GetLength(srcHandle);
        using var dstHandle = File.OpenHandle(dst, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (OperatingSystem.IsWindows())
        {
            _ = DurableFileIO.TrySetWindowsSparse(dstHandle, sparse: true);
        }

        if (totalSize == 0) return;

        static void CopyRange(Microsoft.Win32.SafeHandles.SafeFileHandle from, Microsoft.Win32.SafeHandles.SafeFileHandle to, long offset, int len, bool skipIfAllZero)
        {
            if (len <= 0) return;
            var buf = new byte[len];
            var total = 0;
            while (total < len)
            {
                var n = RandomAccess.Read(from, buf.AsSpan(total), offset + total);
                if (n == 0) break;
                total += n;
            }

            if (total == 0) return;
            if (skipIfAllZero && !buf.AsSpan(0, total).ContainsAnyExcept((byte)0)) return;
            RandomAccess.Write(to, buf.AsSpan(0, total), offset);
        }

        var headLen = (int)Math.Min(128 * 1024L, totalSize);
        CopyRange(srcHandle, dstHandle, 0, headLen, skipIfAllZero: false);

        var midOffset = Math.Max(0L, (totalSize - sampleBytes) / 2L);
        if (midOffset >= headLen)
        {
            CopyRange(srcHandle, dstHandle, midOffset, (int)Math.Min(sampleBytes, totalSize - midOffset), skipIfAllZero: true);
        }

        var lastOffset = Math.Max(0L, totalSize - sampleBytes);
        if (lastOffset >= headLen)
        {
            CopyRange(srcHandle, dstHandle, lastOffset, (int)Math.Min(sampleBytes, totalSize - lastOffset), skipIfAllZero: true);
        }

        RandomAccess.SetLength(dstHandle, totalSize);
    }

    static async Task CreateSparseLargeSqliteDbAsync(string dbPath, long totalSizeBytes, int userVersion)
    {
        CreateSampleWalDb(dbPath, userVersion, (1, "sunset.jpg"), (2, "mountain.jpg"));
        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);
        using var handle = File.OpenHandle(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (OperatingSystem.IsWindows())
        {
            _ = DurableFileIO.TrySetWindowsSparse(handle, sparse: true);
        }

        RandomAccess.SetLength(handle, totalSizeBytes);
    }

    static void FlipByteAt(string filePath, long offset, byte? explicitValue = null)
    {
        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Span<byte> b = stackalloc byte[1];
        Assert.Equal(1, RandomAccess.Read(handle, b, offset));
        b[0] = explicitValue ?? (byte)(b[0] ^ 0xFF);
        RandomAccess.Write(handle, b, offset);
    }

    [Fact]
    public async Task Restores_sparse_300MiB_sqlite_db_under_250ms_and_fails_closed_on_header_sample_and_schema_corruption()
    {
        const long sparseSizeBytes = 300L * 1024 * 1024; // > 256 MiB default threshold
        var paths = MakePaths("large-300m");
        var dbPath = Path.Combine(paths.Data, "photos.sqlite");
        await CreateSparseLargeSqliteDbAsync(dbPath, sparseSizeBytes, userVersion: 13);

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 14,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 14)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        var nativeCow = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(paths.Data));
        MigrationFsOps? fsOps = nativeCow.Supported
            ? null
            : new MigrationFsOps
            {
                ProbeCow = _ => new CowProbeResult(true, CowReflinkStrategy.LinuxFiclone),
                CloneFile = (src, dst, _) => WriteSparseCloneForNonCowHost(src, dst),
            };

        var snap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            FsOps = fsOps,
        });

        Assert.Equal(SnapshotMode.CowReflink, snap.Mode);
        Assert.Single(snap.Manifest.Files);
        Assert.Equal(sparseSizeBytes, snap.Manifest.Files[0].SizeBytes);
        Assert.Null(snap.Manifest.Files[0].Sha256);
        Assert.NotNull(snap.Manifest.Files[0].SqliteMeta);
        Assert.Equal(13, snap.Manifest.Files[0].SqliteMeta!.UserVersion);

        // (a) Restore completes in < 250 ms using fast read-only schema check instead of full quick_check.
        var sw = Stopwatch.StartNew();
        var restored = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
        {
            DataDir = paths.Data,
            SnapshotDir = snap.SnapshotDir,
            FsOps = fsOps,
        });
        sw.Stop();

        Assert.Equal(SnapshotMode.CowReflink, restored.Mode);
        Assert.Equal(["photos.sqlite"], restored.RestoredFiles);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected 300 MiB sparse restore < 250 ms, took {sw.ElapsedMilliseconds} ms.");
        Assert.Equal(13, ReadDbState(dbPath).UserVersion);

        // Direct PRAGMA user_version mismatch check fails closed with MigrationVerificationException.
        var mismatchEx = Assert.Throws<MigrationVerificationException>(() => NativeSqlite.VerifyFastSchema(dbPath, expectedUserVersion: 99));
        Assert.Equal("migration_verification_failed", mismatchEx.Code);

        var snapDb = Path.Combine(snap.SnapshotDir, "photos.sqlite");
        var midSampleOffset = (sparseSizeBytes - 65_536L) / 2L + 128L;

        // (b1) Corrupting the 100-byte SQLite header fails closed:
        //      - in snapshot before restore -> MigrationSnapshotCorruptException (target untouched)
        //      - post-copy before rename    -> MigrationVerificationException
        FlipByteAt(snapDb, 0);
        try
        {
            var corruptHeaderSnapEx = await Assert.ThrowsAsync<MigrationSnapshotCorruptException>(() =>
                MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
                {
                    DataDir = paths.Data,
                    SnapshotDir = snap.SnapshotDir,
                    FsOps = fsOps,
                }));
            Assert.Equal("migration_snapshot_corrupt", corruptHeaderSnapEx.Code);
        }
        finally
        {
            FlipByteAt(snapDb, 0);
        }

        var headerVerifyEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                FsOps = fsOps,
                OnFailpoint = (fp, ctx) =>
                {
                    if (fp == FailpointBarrier.DuringRollbackCopy)
                    {
                        Assert.NotNull(ctx.TempPath);
                        Assert.Contains(".tx-restore", ctx.TempPath!, StringComparison.Ordinal);
                        FlipByteAt(ctx.TempPath!, 0);
                    }

                    return Task.CompletedTask;
                },
            }));
        Assert.Equal("migration_verification_failed", headerVerifyEx.Code);

        // (b2) Corrupting a sampled block (middle 64 KiB at ~150 MiB) fails closed:
        //      - in snapshot before restore -> MigrationSnapshotCorruptException
        //      - post-copy before rename    -> MigrationVerificationException
        FlipByteAt(snapDb, midSampleOffset);
        try
        {
            var corruptSampleSnapEx = await Assert.ThrowsAsync<MigrationSnapshotCorruptException>(() =>
                MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
                {
                    DataDir = paths.Data,
                    SnapshotDir = snap.SnapshotDir,
                    FsOps = fsOps,
                }));
            Assert.Equal("migration_snapshot_corrupt", corruptSampleSnapEx.Code);
        }
        finally
        {
            FlipByteAt(snapDb, midSampleOffset);
        }

        var sampleVerifyEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                FsOps = fsOps,
                OnFailpoint = (fp, ctx) =>
                {
                    if (fp == FailpointBarrier.DuringRollbackCopy)
                    {
                        Assert.NotNull(ctx.TempPath);
                        FlipByteAt(ctx.TempPath!, midSampleOffset);
                    }

                    return Task.CompletedTask;
                },
            }));
        Assert.Equal("migration_verification_failed", sampleVerifyEx.Code);

        // (b3) Corrupting sqlite_schema root page (page 1, offset 100 = B-tree page flag byte) fails closed:
        //      even when manifest sqliteMeta matches the corrupted page 1, SELECT count(*) FROM sqlite_schema
        //      catches the corruption and throws MigrationVerificationException.
        var schemaPaths = MakePaths("large-300m-corrupt-schema");
        var schemaDbPath = Path.Combine(schemaPaths.Data, "photos.sqlite");
        await CreateSparseLargeSqliteDbAsync(schemaDbPath, sparseSizeBytes, userVersion: 13);
        var schemaSnap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = schemaPaths.Data,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            FsOps = fsOps,
        });
        var schemaSnapDb = Path.Combine(schemaSnap.SnapshotDir, "photos.sqlite");
        FlipByteAt(schemaSnapDb, 100, explicitValue: 0xFF);
        var updatedMeta = MigrationSnapshot.ReadSqliteMeta(schemaSnapDb, sparseSizeBytes);
        Assert.NotNull(updatedMeta);
        var updatedManifest = schemaSnap.Manifest with
        {
            Files = [schemaSnap.Manifest.Files[0] with { SqliteMeta = updatedMeta }],
        };
        SnapshotManifest.Write(MigrationSnapshot.ManifestPath(schemaSnap.SnapshotDir), updatedManifest);

        var schemaVerifyEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = schemaPaths.Data,
                SnapshotDir = schemaSnap.SnapshotDir,
                FsOps = fsOps,
            }));
        Assert.Equal("migration_verification_failed", schemaVerifyEx.Code);
    }

    [Fact]
    public async Task Runs_full_quick_check_at_or_below_threshold_or_without_sqliteMeta_and_skips_it_above_threshold()
    {
        var paths = MakePaths("threshold-quick-check");
        var dbPath = Path.Combine(paths.Data, "catalog.sqlite");
        Directory.CreateDirectory(paths.Data);

        // Seed ~612 KiB (~153 pages of 4 KiB) with 1,500-byte rows so every leaf page has zero overflow
        // and interior pages [20..50] lie strictly outside the first, middle, and last 64 KiB sampled windows.
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute("PRAGMA page_size = 4096; PRAGMA journal_mode = WAL; PRAGMA user_version = 7;");
            db.Execute("CREATE TABLE blobs (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);");
            var payload = new string('x', 1500);
            var sb = new StringBuilder("BEGIN IMMEDIATE;");
            for (var i = 1; i <= 300; i++)
            {
                sb.Append($"INSERT INTO blobs (id, payload) VALUES ({i}, '{payload}');");
            }

            sb.Append("COMMIT;");
            db.Execute(sb.ToString());
        }

        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);
        var dbSize = new FileInfo(dbPath).Length;
        Assert.True(dbSize > 400_000, $"Expected > 400 KiB multi-page SQLite DB, got {dbSize} bytes.");

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 8,
            SqliteDatabases = [new StorageContractSqliteDatabase("catalog.sqlite", 8)],
            NoteFormatVersion = 0,
            BackupGlobs = ["catalog.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        const long loweredThreshold = 256L * 1024;
        var snap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "1.0.0",
            ToVersion = "1.1.0",
            CowFullHashThresholdBytes = loweredThreshold,
        });

        var snapDb = Path.Combine(snap.SnapshotDir, "catalog.sqlite");
        var raw = await File.ReadAllBytesAsync(snapDb);
        var midOffset = (dbSize - 65_536L) / 2L;
        var targetPageOffset = -1L;
        for (long off = 20L * 4096; off + 4096 <= midOffset; off += 4096)
        {
            if (raw[off] == 0x0D)
            {
                targetPageOffset = off;
                break;
            }
        }

        Assert.True(targetPageOffset > 65_536, "Expected an active B-tree leaf page outside all sampled 64 KiB windows.");

        // Corrupt the unsampled user-table B-tree page header (0x0D -> 0xFF).
        // Header & sampled 64 KiB blocks remain identical, while PRAGMA quick_check detects the page corruption.
        raw[targetPageOffset] = 0xFF;
        await File.WriteAllBytesAsync(snapDb, raw);

        var postCorruptMeta = MigrationSnapshot.ReadSqliteMeta(snapDb, dbSize);
        Assert.Equal(snap.Manifest.Files[0].SqliteMeta, postCorruptMeta);

        var updatedEntry = snap.Manifest.Files[0].Sha256 is not null
            ? snap.Manifest.Files[0] with { Sha256 = await MigrationSnapshot.ComputeFileSha256Async(snapDb) }
            : snap.Manifest.Files[0];
        var manifestWithMeta = snap.Manifest with { Files = [updatedEntry] };
        SnapshotManifest.Write(MigrationSnapshot.ManifestPath(snap.SnapshotDir), manifestWithMeta);

        Assert.Equal(4L * 1024 * 1024 * 1024, MigrationSnapshot.DefaultSqliteFullQuickCheckThresholdBytes);

        // (c) Database <= SqliteFullQuickCheckThresholdBytes STILL runs full PRAGMA quick_check and fails closed!
        var quickCheckEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                SqliteFullQuickCheckThresholdBytes = dbSize, // sizeBytes <= threshold
            }));
        Assert.Equal("migration_verification_failed", quickCheckEx.Code);
        Assert.Contains("quick_check", quickCheckEx.Message, StringComparison.Ordinal);

        // (c2) Streaming-copy ALWAYS runs full PRAGMA quick_check even above SqliteFullQuickCheckThresholdBytes!
        var streamingQuickCheckEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                ForceStreamingFallback = true,
                SqliteFullQuickCheckThresholdBytes = loweredThreshold,
            }));
        Assert.Equal("migration_verification_failed", streamingQuickCheckEx.Code);
        Assert.Contains("quick_check", streamingQuickCheckEx.Message, StringComparison.Ordinal);

        // (a) CoW database > SqliteFullQuickCheckThresholdBytes with verified sqliteMeta uses fast schema check without scanning every page!
        var cowFsOps = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(paths.Data)).Supported
            ? null
            : new MigrationFsOps
            {
                ProbeCow = _ => new CowProbeResult(true, CowReflinkStrategy.LinuxFiclone),
                CloneFile = (src, dst, _) => File.Copy(src, dst, overwrite: true),
            };
        var fastSw = Stopwatch.StartNew();
        var fastRestored = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
        {
            DataDir = paths.Data,
            SnapshotDir = snap.SnapshotDir,
            SqliteFullQuickCheckThresholdBytes = loweredThreshold, // sizeBytes > threshold on CoW
            FsOps = cowFsOps,
        });
        fastSw.Stop();
        Assert.Equal(["catalog.sqlite"], fastRestored.RestoredFiles);
        Assert.True(fastSw.ElapsedMilliseconds < 250, $"Expected fast schema restore < 250 ms, took {fastSw.ElapsedMilliseconds} ms.");

        // Custom caller VerifySqliteDatabase hook still overrides default verification even above threshold.
        var customVerifyCalls = 0;
        _ = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
        {
            DataDir = paths.Data,
            SnapshotDir = snap.SnapshotDir,
            SqliteFullQuickCheckThresholdBytes = loweredThreshold,
            FsOps = cowFsOps,
            VerifySqliteDatabase = (_, _) =>
            {
                customVerifyCalls++;
                return Task.CompletedTask;
            },
        });
        Assert.Equal(1, customVerifyCalls);

        // (c) Even above SqliteFullQuickCheckThresholdBytes, omitting sqliteMeta falls back to full PRAGMA quick_check!
        var manifestWithoutMeta = snap.Manifest with
        {
            Files = [updatedEntry with { SqliteMeta = null, IncludeSqliteMetaWhenNull = false }],
        };
        SnapshotManifest.Write(MigrationSnapshot.ManifestPath(snap.SnapshotDir), manifestWithoutMeta);

        var noMetaEx = await Assert.ThrowsAsync<MigrationVerificationException>(() =>
            MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
            {
                DataDir = paths.Data,
                SnapshotDir = snap.SnapshotDir,
                SqliteFullQuickCheckThresholdBytes = loweredThreshold,
                FsOps = cowFsOps,
            }));
        Assert.Equal("migration_verification_failed", noMetaEx.Code);
        Assert.Contains("quick_check", noMetaEx.Message, StringComparison.Ordinal);
    }

    static async Task<Dictionary<string, string>> SnapshotManagedInventoryAsync(string dataDir, StorageContract contract)
    {
        var targets = StorageContract.ResolveBackupTargets(dataDir, contract);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
        {
            map[t.RelativePath] = await MigrationSnapshot.ComputeFileSha256Async(t.AbsolutePath);
        }

        return map;
    }

    [Fact]
    public async Task Preserves_user_files_with_restoring_tmp_partial_suffixes_and_reverts_new_and_renamed_files_on_rollback()
    {
        var paths = MakePaths("sec5-whole-state");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "Original Note"));
        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);

        Directory.CreateDirectory(Path.Combine(paths.Data, "library"));
        var restoringUserFile = Path.Combine(paths.Data, "library", "personal.restoring");
        var tmpUserFile = Path.Combine(paths.Data, "library", "scratch.tmp");
        var partialUserFile = Path.Combine(paths.Data, "library", "draft.partial");
        var origNote = Path.Combine(paths.Data, "library", "note-a.md");
        await File.WriteAllTextAsync(restoringUserFile, "precious user file ending in .restoring\n");
        await File.WriteAllTextAsync(tmpUserFile, "precious user file ending in .tmp\n");
        await File.WriteAllTextAsync(partialUserFile, "precious user file ending in .partial\n");
        await File.WriteAllTextAsync(origNote, "# Note A original\n");

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 2,
            BackupGlobs = ["study.sqlite", "library/**"],
            ExcludeGlobs = [".backups/**"],
        };

        var preInventory = await SnapshotManagedInventoryAsync(paths.Data, contract);
        Assert.Contains("library/personal.restoring", preInventory.Keys);
        Assert.Contains("library/scratch.tmp", preInventory.Keys);
        Assert.Contains("library/draft.partial", preInventory.Keys);
        Assert.Contains("library/note-a.md", preInventory.Keys);

        var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.1",
            ToVersion = "0.9.2",
            ForceStreamingFallback = true,
            MigrateAsync = async (ctx, ct) =>
            {
                // Modify DB, rename note-a.md -> note-a-v2.md, create a brand-new index & subdir,
                // and leave personal.restoring untouched!
                using (var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "study.sqlite")))
                {
                    db.Execute("UPDATE notes SET title = 'Mutated v2'; PRAGMA user_version = 2;");
                }

                File.Move(Path.Combine(ctx.DataDir, "library", "note-a.md"), Path.Combine(ctx.DataDir, "library", "note-a-v2.md"));
                Directory.CreateDirectory(Path.Combine(ctx.DataDir, "library", "v2-index", "shards"));
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "library", "v2-index", "shards", "index.json"), "{\"v\":2}", ct);
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "library", "extra-new.md"), "new file", ct);
                throw new InvalidOperationException("Simulated forced migration failure");
            },
        });

        Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
        Assert.NotNull(res.Manifest.Contract);

        // Full before/after file inventory and byte-for-byte hash equality!
        var postInventory = await SnapshotManagedInventoryAsync(paths.Data, contract);
        Assert.Equal(preInventory, postInventory);

        // Newly created files, renamed file, and newly created empty subdirectories are completely removed.
        Assert.False(File.Exists(Path.Combine(paths.Data, "library", "note-a-v2.md")));
        Assert.False(File.Exists(Path.Combine(paths.Data, "library", "extra-new.md")));
        Assert.False(Directory.Exists(Path.Combine(paths.Data, "library", "v2-index")));

        // Pre-existing .restoring / .tmp / .partial user files survived untouched!
        Assert.Equal("precious user file ending in .restoring\n", await File.ReadAllTextAsync(restoringUserFile));
        Assert.Equal("precious user file ending in .tmp\n", await File.ReadAllTextAsync(tmpUserFile));
        Assert.Equal("precious user file ending in .partial\n", await File.ReadAllTextAsync(partialUserFile));

        // Transaction restore staging directory was cleaned up completely.
        Assert.False(Directory.Exists(MigrationSnapshot.TxRestoreDir(paths.Data)));
    }

    [Fact]
    public async Task Second_crash_mid_restore_converges_cleanly_with_whole_state_inventory_and_user_restoring_file_intact()
    {
        var paths = MakePaths("sec5-double-crash");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "Intact Row"));
        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);

        Directory.CreateDirectory(Path.Combine(paths.Data, "library"));
        var userRestoring = Path.Combine(paths.Data, "library", "personal.restoring");
        var userDoc = Path.Combine(paths.Data, "library", "doc.md");
        await File.WriteAllTextAsync(userRestoring, "keep me across double crash\n");
        await File.WriteAllTextAsync(userDoc, "original doc\n");

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 2,
            BackupGlobs = ["study.sqlite", "library/**"],
            ExcludeGlobs = [".backups/**"],
        };

        var preInventory = await SnapshotManagedInventoryAsync(paths.Data, contract);

        // Crash 1: fail mid-migration, then crash 2 mid-rollback (DuringRollbackCopy)!
        var crashEx = await Assert.ThrowsAsync<MigrationFailpointException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = paths,
                Contract = contract,
                FromVersion = "0.9.1",
                ToVersion = "0.9.2",
                ForceStreamingFallback = true,
                OnFailpoint = (fp, ctx) =>
                {
                    if (fp == FailpointBarrier.DuringRollbackCopy && ctx.FileIndex == 1)
                    {
                        throw new MigrationFailpointException(fp);
                    }

                    return Task.CompletedTask;
                },
                MigrateAsync = async (ctx, ct) =>
                {
                    File.Move(Path.Combine(ctx.DataDir, "library", "doc.md"), Path.Combine(ctx.DataDir, "library", "doc-renamed.md"));
                    Directory.CreateDirectory(Path.Combine(ctx.DataDir, "library", "new-dir"));
                    await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "library", "new-dir", "index.bin"), "junk", ct);
                    throw new InvalidOperationException("first failure");
                },
            }));

        Assert.Equal(FailpointBarrier.DuringRollbackCopy, crashEx.Failpoint);
        // .tx-restore holds the interrupted transaction temp file (never a sibling inside library/).
        Assert.True(Directory.Exists(MigrationSnapshot.TxRestoreDir(paths.Data)));

        // Boot recovery (without explicitly passing Contract — reads embedded Contract from snapshot-manifest.json!).
        var recovered = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
        {
            App = "study",
            Paths = paths,
            ForceStreamingFallback = true,
        });

        Assert.Equal(MigrationRecoveryOutcome.AutoFallbackPrev, recovered.Outcome);
        Assert.False(Directory.Exists(MigrationSnapshot.TxRestoreDir(paths.Data)));
        Assert.False(File.Exists(Path.Combine(paths.Data, "library", "doc-renamed.md")));
        Assert.False(Directory.Exists(Path.Combine(paths.Data, "library", "new-dir")));

        var postInventory = await SnapshotManagedInventoryAsync(paths.Data, contract);
        Assert.Equal(preInventory, postInventory);
        Assert.Equal("keep me across double crash\n", await File.ReadAllTextAsync(userRestoring));
    }

    [Fact]
    public async Task Streaming_copy_preflight_budgets_2x_plus_headroom_and_tight_quota_restore_evicts_corrupt_target_after_backup_verify()
    {
        // 1. Realistic 100 GiB single-database preflight math check:
        //    Old rule: 120 GiB + 100 MiB passed preflight and starved restore.
        //    New rule: 100 GiB + 100 GiB + max(20 GiB, 100 MiB) = 220 GiB required.
        const long OneHundredGiB = 100L * 1024 * 1024 * 1024;
        const long OneHundredMiB = 100L * 1024 * 1024;
        var requiredFor100GiB = MigrationSnapshot.ComputeStreamingCopyRequiredFreeBytes(
            totalBackupBytes: OneHundredGiB,
            maxSingleFileBytes: OneHundredGiB,
            multiplier: MigrationSnapshot.DefaultDiskSpaceMultiplier,
            hasExplicitMultiplier: false,
            floorBytes: OneHundredMiB);
        Assert.Equal(220L * 1024 * 1024 * 1024, requiredFor100GiB);

        // Explicit caller multiplier override is still honored.
        var explicitZero = MigrationSnapshot.ComputeStreamingCopyRequiredFreeBytes(
            totalBackupBytes: OneHundredGiB,
            maxSingleFileBytes: OneHundredGiB,
            multiplier: 0,
            hasExplicitMultiplier: true,
            floorBytes: 0);
        Assert.Equal(0L, explicitZero);

        // 2. End-to-end tight-quota streaming-copy restore where free space after snapshot is < largestDbSize!
        var paths = MakePaths("sec5-tight-quota");
        var dbPath = Path.Combine(paths.Data, "big.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "Original"));
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute("CREATE TABLE blobs (id INTEGER PRIMARY KEY, data BLOB);");
            for (var i = 1; i <= 16; i++)
            {
                db.Execute($"INSERT INTO blobs VALUES ({i}, zeroblob(65536));");
            }
        }
        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);
        var dbSize = new FileInfo(dbPath).Length;
        var preSha = await MigrationSnapshot.ComputeFileSha256Async(dbPath);
        Assert.True(dbSize >= 1024 * 1024);

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("big.sqlite", 2)],
            NoteFormatVersion = 0,
            BackupGlobs = ["big.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        // Preflight rejects 1.2x + floor (e.g. 1.2 * dbSize + 100 MiB) when default formula requires 2x + floor.
        var insufficientFree = (long)Math.Ceiling(dbSize * 1.2) + OneHundredMiB;
        var preflightEx = await Assert.ThrowsAsync<MigrationInsufficientDiskSpaceException>(() =>
            MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
            {
                App = "photos",
                DataDir = paths.Data,
                Contract = contract,
                FromVersion = "0.9.7",
                ToVersion = "0.9.8",
                ForceStreamingFallback = true,
                FsOps = new MigrationFsOps { GetAvailableFreeBytes = _ => insufficientFree },
            }));
        Assert.Equal(dbSize + dbSize + Math.Max((long)Math.Ceiling(dbSize * 0.2), OneHundredMiB), preflightEx.RequiredBytes);

        // Create the streaming snapshot cleanly.
        var snap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = paths.Data,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            ForceStreamingFallback = true,
        });

        // Corrupt the live DB to simulate a failed migration on a tight volume where remaining free space
        // is ONLY 25% of dbSize (strictly < dbSize!), so a 3x sibling copy without evicting dstPath MUST fail with ENOSPC!
        await File.WriteAllBytesAsync(dbPath, new byte[dbSize]);
        var simulatedFreeBytes = dbSize / 4; // strictly < dbSize!
        var deletedDstBeforeStream = false;

        var quotaFsOps = new MigrationFsOps
        {
            GetAvailableFreeBytes = _ => simulatedFreeBytes,
            DeleteFile = path =>
            {
                if (File.Exists(path))
                {
                    var len = new FileInfo(path).Length;
                    File.Delete(path);
                    simulatedFreeBytes += len;
                    if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(dbPath), StringComparison.Ordinal))
                    {
                        deletedDstBeforeStream = true;
                    }
                }
            },
            BeforeStreamWrite = (_, _, count) =>
            {
                if (simulatedFreeBytes < count)
                {
                    throw new IOException("ENOSPC: simulated tight quota exceeded", unchecked((int)0x8007001Cu));
                }

                simulatedFreeBytes -= count;
            },
        };

        // First verify: if the immutable backup itself is tampered, RestoreAsync MUST fail BEFORE deleting dstPath!
        var snapDb = Path.Combine(snap.SnapshotDir, "big.sqlite");
        FlipByteAt(snapDb, dbSize - 1);
        try
        {
            var corruptEx = await Assert.ThrowsAsync<MigrationSnapshotCorruptException>(() =>
                MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
                {
                    DataDir = paths.Data,
                    SnapshotDir = snap.SnapshotDir,
                    ForceStreamingFallback = true,
                    FsOps = quotaFsOps,
                }));
            Assert.Equal("migration_snapshot_corrupt", corruptEx.Code);
            Assert.False(deletedDstBeforeStream);
            Assert.True(File.Exists(dbPath));
        }
        finally
        {
            FlipByteAt(snapDb, dbSize - 1);
        }

        // With intact immutable backup, bounded-peak 2x restore verifies srcPath, evicts corrupt dstPath,
        // reclaims its blocks, streams into .backups/.tx-restore/, moves atomically into place, and verifies quick_check!
        var restored = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
        {
            DataDir = paths.Data,
            SnapshotDir = snap.SnapshotDir,
            ForceStreamingFallback = true,
            FsOps = quotaFsOps,
        });

        Assert.True(deletedDstBeforeStream);
        Assert.Equal(["big.sqlite"], restored.RestoredFiles);
        Assert.Equal(preSha, await MigrationSnapshot.ComputeFileSha256Async(dbPath));
        Assert.Equal("ok", ReadDbState(dbPath).Integrity);
        Assert.False(Directory.Exists(MigrationSnapshot.TxRestoreDir(paths.Data)));
    }

    [Fact]
    public async Task Rollback_with_stateDir_equal_to_dataDir_and_wildcard_globs_preserves_migration_journal_across_crash()
    {
        var sharedRoot = Path.Combine(root, "sec5-state-equals-data");
        Directory.CreateDirectory(sharedRoot);
        var paths = new MigrationPaths(Data: sharedRoot, State: sharedRoot, Logs: sharedRoot);

        var notePath = Path.Combine(sharedRoot, "note.md");
        var lockPath = Path.Combine(sharedRoot, "migration.lock");
        await File.WriteAllTextAsync(notePath, "ORIGINAL-CLEAN-NOTE\n");
        await File.WriteAllTextAsync(lockPath, "active-lock");

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [],
            NoteFormatVersion = 2,
            BackupGlobs = ["**"],
            ExcludeGlobs = [".backups/**"],
        };

        var journalPath = MigrationSnapshot.JournalPath(paths.State);
        var journalExistedDuringRollback = false;

        var crashEx = await Assert.ThrowsAsync<MigrationFailpointException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = paths,
                Contract = contract,
                FromVersion = "0.9.7",
                ToVersion = "0.9.8",
                ForceStreamingFallback = true,
                OnFailpoint = (fp, _) =>
                {
                    if (fp == FailpointBarrier.DuringRollbackCopy)
                    {
                        journalExistedDuringRollback = File.Exists(journalPath);
                        throw new MigrationFailpointException(fp);
                    }
                    return Task.CompletedTask;
                },
                MigrateAsync = async (ctx, ct) =>
                {
                    await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "CORRUPTED-HALF-MIGRATED-DATA", ct);
                    Directory.CreateDirectory(Path.Combine(ctx.DataDir, "indexes"));
                    await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "indexes", "new.idx"), "junk", ct);
                    throw new InvalidOperationException("simulated migration failure");
                },
            }));

        Assert.Equal(FailpointBarrier.DuringRollbackCopy, crashEx.Failpoint);
        Assert.True(journalExistedDuringRollback, "Rollback cleanup must NEVER delete migration-journal.json when stateDir == dataDir.");
        Assert.True(File.Exists(journalPath), "migration-journal.json must survive crash mid-rollback when stateDir == dataDir.");
        Assert.True(File.Exists(lockPath), "migration.lock must survive rollback cleanup.");

        var recovered = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
        {
            App = "study",
            Paths = paths,
            ForceStreamingFallback = true,
        });

        Assert.NotEqual(MigrationRecoveryOutcome.None, recovered.Outcome);
        Assert.Equal("ORIGINAL-CLEAN-NOTE\n", await File.ReadAllTextAsync(notePath));
        Assert.False(File.Exists(Path.Combine(sharedRoot, "indexes", "new.idx")));
        Assert.False(Directory.Exists(Path.Combine(sharedRoot, "indexes")));
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(lockPath));

        // Also verify nested stateDir/logsDir inside dataDir are protected!
        var nestedRoot = Path.Combine(root, "sec5-nested-state-dir");
        var nestedPaths = new MigrationPaths(
            Data: nestedRoot,
            State: Path.Combine(nestedRoot, "state"),
            Logs: Path.Combine(nestedRoot, "logs"));
        Directory.CreateDirectory(nestedPaths.Data);
        Directory.CreateDirectory(nestedPaths.State);
        Directory.CreateDirectory(nestedPaths.Logs);
        await File.WriteAllTextAsync(Path.Combine(nestedPaths.Data, "note.md"), "NESTED-ORIGINAL\n");

        var nestedRes = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = nestedPaths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            ForceStreamingFallback = true,
            MigrateAsync = async (ctx, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "NESTED-CORRUPT", ct);
                throw new InvalidOperationException("nested failure");
            },
        });
        Assert.Equal(GuardedMigrationOutcome.RolledBack, nestedRes.Outcome);
        Assert.Equal("NESTED-ORIGINAL\n", await File.ReadAllTextAsync(Path.Combine(nestedPaths.Data, "note.md")));
        Assert.True(File.Exists(MigrationSnapshot.JournalPath(nestedPaths.State)));
        Assert.NotNull(nestedRes.RollbackLogPath);
        Assert.True(File.Exists(nestedRes.RollbackLogPath!));

        // Verify consecutive migrations with nested stateDir/logsDir inside dataDir (migration 1 commits,
        // migration 2 fails & rolls back) never capture state/migration-journal.json in manifest.Files!
        var nested2Root = Path.Combine(root, "sec5-nested-consecutive");
        var nested2Paths = new MigrationPaths(
            Data: nested2Root,
            State: Path.Combine(nested2Root, "state"),
            Logs: Path.Combine(nested2Root, "logs"));
        Directory.CreateDirectory(nested2Paths.Data);
        Directory.CreateDirectory(nested2Paths.State);
        Directory.CreateDirectory(nested2Paths.Logs);
        await File.WriteAllTextAsync(Path.Combine(nested2Paths.Data, "note.md"), "V1-DATA\n");

        var mig1 = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = nested2Paths,
            Contract = contract,
            FromVersion = "0.9.6",
            ToVersion = "0.9.7",
            ForceStreamingFallback = true,
            MigrateAsync = async (ctx, ct) =>
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "V2-COMMITTED\n", ct),
        });
        Assert.Equal(GuardedMigrationOutcome.Committed, mig1.Outcome);
        Assert.DoesNotContain(mig1.Manifest.Files, f => f.RelativePath.StartsWith("state/", StringComparison.Ordinal));

        var mig2 = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = nested2Paths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            ForceStreamingFallback = true,
            MigrateAsync = async (ctx, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "V3-CORRUPTED\n", ct);
                throw new InvalidOperationException("migration 2 failed");
            },
        });
        Assert.Equal(GuardedMigrationOutcome.RolledBack, mig2.Outcome);
        Assert.DoesNotContain(mig2.Manifest.Files, f => f.RelativePath.StartsWith("state/", StringComparison.Ordinal));
        Assert.DoesNotContain(mig2.Manifest.Files, f => f.RelativePath.StartsWith("logs/", StringComparison.Ordinal));
        Assert.Equal("V2-COMMITTED\n", await File.ReadAllTextAsync(Path.Combine(nested2Paths.Data, "note.md")));

        // Verify SkipAppLock=false when stateDir == dataDir never snapshots or leaves behind locks/<hash>.lock!
        var lockSharedRoot = Path.Combine(root, "sec5-applock-shared");
        Directory.CreateDirectory(lockSharedRoot);
        var lockSharedPaths = new MigrationPaths(Data: lockSharedRoot, State: lockSharedRoot, Logs: lockSharedRoot);
        await File.WriteAllTextAsync(Path.Combine(lockSharedRoot, "note.md"), "LOCK-SAFE-ORIG\n");

        var lockCrash = await Assert.ThrowsAsync<MigrationFailpointException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = lockSharedPaths,
                Contract = contract,
                FromVersion = "0.9.7",
                ToVersion = "0.9.8",
                SkipAppLock = false,
                ForceStreamingFallback = true,
                OnFailpoint = (fp, _) =>
                {
                    if (fp == FailpointBarrier.DuringRollbackCopy)
                        throw new MigrationFailpointException(fp);
                    return Task.CompletedTask;
                },
                MigrateAsync = async (ctx, ct) =>
                {
                    Assert.DoesNotContain(ctx.Manifest.Files, f => f.RelativePath.StartsWith("locks/", StringComparison.Ordinal));
                    await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "LOCK-CORRUPT\n", ct);
                    throw new InvalidOperationException("fail under live app lock");
                },
            }));
        Assert.Equal(FailpointBarrier.DuringRollbackCopy, lockCrash.Failpoint);

        var lockRecovered = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
        {
            App = "study",
            Paths = lockSharedPaths,
            SkipAppLock = false,
            ForceStreamingFallback = true,
        });
        Assert.NotEqual(MigrationRecoveryOutcome.None, lockRecovered.Outcome);
        Assert.Equal("LOCK-SAFE-ORIG\n", await File.ReadAllTextAsync(Path.Combine(lockSharedRoot, "note.md")));
        var lockFilePath = MinnexStorage.AppLockPath("study", lockSharedPaths.Data, lockSharedPaths.State);
        Assert.False(File.Exists(lockFilePath), "App lock file must be cleanly released without being overwritten by rollback!");

        // Verify symlinked parent path aliasing (e.g. /tmp vs /private/tmp on macOS) still recognizes
        // nested stateDir/logsDir inside dataDir AND RestoreAsync skips protected paths even in a legacy manifest!
        var aliasRealRoot = Path.Combine(root, "sec5-symlink-real");
        var aliasLinkRoot = Path.Combine(root, "sec5-symlink-alias");
        Directory.CreateDirectory(Path.Combine(aliasRealRoot, "state"));
        Directory.CreateDirectory(Path.Combine(aliasRealRoot, "logs"));
        await File.WriteAllTextAsync(Path.Combine(aliasRealRoot, "note.md"), "ALIAS-ORIG\n");

        var symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(aliasLinkRoot, aliasRealRoot);
            symlinkCreated = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }

        if (symlinkCreated)
        {
            var aliasPaths = new MigrationPaths(
                Data: aliasLinkRoot,
                State: Path.Combine(aliasRealRoot, "state"),
                Logs: Path.Combine(aliasRealRoot, "logs"));
            var aliasRes = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = aliasPaths,
                Contract = contract,
                FromVersion = "0.9.7",
                ToVersion = "0.9.8",
                ForceStreamingFallback = true,
                MigrateAsync = async (ctx, ct) =>
                {
                    await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "note.md"), "ALIAS-CORRUPT\n", ct);
                    throw new InvalidOperationException("alias failure");
                },
            });
            Assert.Equal(GuardedMigrationOutcome.RolledBack, aliasRes.Outcome);
            Assert.DoesNotContain(aliasRes.Manifest.Files, f => f.RelativePath.StartsWith("state/", StringComparison.Ordinal));
            Assert.DoesNotContain(aliasRes.Manifest.Files, f => f.RelativePath.StartsWith("logs/", StringComparison.Ordinal));
            Assert.Equal("ALIAS-ORIG\n", await File.ReadAllTextAsync(Path.Combine(aliasRealRoot, "note.md")));
            Assert.True(File.Exists(MigrationSnapshot.JournalPath(aliasPaths.State)));
        }
    }

    [Fact]
    public async Task PreMigrationInventory_removes_new_files_outside_backupGlobs_and_preserves_empty_dirs_and_unmanaged_files()
    {
        var paths = MakePaths("sec5-pre-inventory");
        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        CreateSampleWalDb(dbPath, 1, (1, "Original"));

        Directory.CreateDirectory(Path.Combine(paths.Data, "library"));
        Directory.CreateDirectory(Path.Combine(paths.Data, "notes", "empty-notebook"));
        Directory.CreateDirectory(Path.Combine(paths.Data, "unmanaged"));
        await File.WriteAllTextAsync(Path.Combine(paths.Data, "library", "personal.restoring"), "keep-restoring\n");
        await File.WriteAllTextAsync(Path.Combine(paths.Data, "notes", "note1.md"), "original note\n");
        await File.WriteAllTextAsync(Path.Combine(paths.Data, "unmanaged", "keep.txt"), "pre-existing unmanaged\n");

        var contract = new StorageContract
        {
            App = "study",
            DataSchemaVersion = 2,
            SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", 2)],
            NoteFormatVersion = 2,
            BackupGlobs = ["library/**", "notes/**"],
            ExcludeGlobs = [".backups/**"],
        };

        var result = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "study",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            ForceStreamingFallback = true,
            MigrateAsync = async (ctx, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "notes", "note1.md"), "CORRUPTED", ct);
                Directory.Delete(Path.Combine(ctx.DataDir, "notes", "empty-notebook"));
                Directory.CreateDirectory(Path.Combine(ctx.DataDir, "indexes"));
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "indexes", "new.idx"), "leaked-outside-globs", ct);
                Directory.CreateDirectory(Path.Combine(ctx.DataDir, "new-empty-outside"));
                throw new InvalidOperationException("migration blew up after creating files outside backupGlobs");
            },
        });

        Assert.Equal(GuardedMigrationOutcome.RolledBack, result.Outcome);
        Assert.NotNull(result.Manifest.PreMigrationInventory);
        Assert.Contains("notes/empty-notebook", result.Manifest.PreMigrationInventory!.Dirs);
        Assert.Contains("unmanaged/keep.txt", result.Manifest.PreMigrationInventory.Files);

        // Wire round-trip validation of preMigrationInventory
        var manifestRaw = await File.ReadAllTextAsync(MigrationSnapshot.ManifestPath(result.SnapshotDir));
        var parsedManifest = SnapshotManifest.ParseJson(manifestRaw);
        Assert.Equal(result.Manifest.PreMigrationInventory.Files, parsedManifest.PreMigrationInventory!.Files);
        Assert.Equal(result.Manifest.PreMigrationInventory.Dirs, parsedManifest.PreMigrationInventory.Dirs);

        // Newly created files/dirs OUTSIDE backupGlobs MUST be removed on rollback.
        Assert.False(File.Exists(Path.Combine(paths.Data, "indexes", "new.idx")));
        Assert.False(Directory.Exists(Path.Combine(paths.Data, "indexes")));
        Assert.False(Directory.Exists(Path.Combine(paths.Data, "new-empty-outside")));

        // Pre-existing empty dirs, unmanaged files, and .restoring user files MUST be preserved!
        Assert.True(Directory.Exists(Path.Combine(paths.Data, "notes", "empty-notebook")));
        Assert.Equal("pre-existing unmanaged\n", await File.ReadAllTextAsync(Path.Combine(paths.Data, "unmanaged", "keep.txt")));
        Assert.Equal("keep-restoring\n", await File.ReadAllTextAsync(Path.Combine(paths.Data, "library", "personal.restoring")));
        Assert.Equal("original note\n", await File.ReadAllTextAsync(Path.Combine(paths.Data, "notes", "note1.md")));
    }

    [Fact]
    public async Task RunGuardedMigrationAsync_supersedes_prior_rolled_back_journal_for_different_target_version()
    {
        var paths = MakePaths("sec6-supersede-rolled-back");
        Directory.CreateDirectory(paths.Data);
        await File.WriteAllTextAsync(Path.Combine(paths.Data, "settings.json"), "{\"v\":1}\n");

        var contract = new StorageContract
        {
            App = "node",
            DataSchemaVersion = 2,
            SqliteDatabases = [],
            NoteFormatVersion = 0,
            BackupGlobs = ["settings.json"],
            ExcludeGlobs = [".backups/**"],
        };

        // 0.9.7 -> 0.9.8 fails and rolls back (BootFailureCount = 1).
        var fail098 = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "node",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            MigrateAsync = (_, _) => throw new InvalidOperationException("0.9.8 broken"),
        });
        Assert.Equal(GuardedMigrationOutcome.RolledBack, fail098.Outcome);

        // Retrying the SAME broken 0.9.8 escalates to AutoFallbackPrev (BootFailureCount = 2).
        var retry098 = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "node",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
            MigrateAsync = (_, _) => Task.CompletedTask,
        });
        Assert.Equal(GuardedMigrationOutcome.AutoFallbackPrev, retry098.Outcome);

        // A NEW fixed release 0.9.9 supersedes 0.9.8's rolled_back journal and commits cleanly!
        var migrated099 = false;
        var fix099 = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
        {
            App = "node",
            Paths = paths,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.9",
            MigrateAsync = async (ctx, ct) =>
            {
                migrated099 = true;
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, "settings.json"), "{\"v\":2}\n", ct);
            },
        });
        Assert.True(migrated099);
        Assert.Equal(GuardedMigrationOutcome.Committed, fix099.Outcome);
        Assert.Equal("{\"v\":2}\n", await File.ReadAllTextAsync(Path.Combine(paths.Data, "settings.json")));
    }

    [Fact]
    public void Windows_TrySetWindowsSparse_toggles_sparse_attribute_cleanly()
    {
        if (!OperatingSystem.IsWindows()) return;

        var file = Path.Combine(root, "sparse-toggle.bin");
        using (var handle = File.OpenHandle(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            RandomAccess.Write(handle, new byte[4096], 0);
            Assert.True(DurableFileIO.TrySetWindowsSparse(handle, sparse: true));
            Assert.True((File.GetAttributes(file) & FileAttributes.SparseFile) != 0);

            Assert.True(DurableFileIO.TrySetWindowsSparse(handle, sparse: false));
            Assert.True((File.GetAttributes(file) & FileAttributes.SparseFile) == 0);
        }
    }
}
