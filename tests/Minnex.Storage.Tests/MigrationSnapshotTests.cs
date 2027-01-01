using System.Buffers.Binary;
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
}
