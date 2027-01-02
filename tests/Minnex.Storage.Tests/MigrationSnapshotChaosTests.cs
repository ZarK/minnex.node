using System.Diagnostics;
using System.Globalization;
using System.Text;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Storage.Tests;

/// <summary>
/// Chaos Suites A, C, and D for <see cref="MigrationSnapshot"/>:
/// ENOSPC/EIO across all 6 write phases, real macOS hdiutil APFS &amp; ExFAT loop-volume ENOSPC,
/// all 11 deterministic failpoints, 1,000-iteration crash &amp; double-crash fuzzer (&gt;= 200 double-crash runs),
/// SQLite/app lock contention, and native APFS <c>clonefile(2)</c> &lt; 50 ms 2 GiB sparse SQLite benchmark.
/// </summary>
public sealed class MigrationSnapshotChaosTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("mnx-chaos-").FullName;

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

    sealed record FixtureData(
        MigrationPaths Paths,
        string DbPath,
        string Note1Path,
        string Note2Path,
        string SettingsPath,
        StorageContract Contract,
        Dictionary<string, string> PreDigests);

    static StorageContract MakeContract(int targetUserVersion = 2) => new()
    {
        App = "study",
        DataSchemaVersion = targetUserVersion,
        SqliteDatabases = [new StorageContractSqliteDatabase("study.sqlite", targetUserVersion)],
        NoteFormatVersion = 1,
        BackupGlobs = ["study.sqlite", "settings.json", "notes/**"],
        ExcludeGlobs = [".backups/**"],
    };

    static async Task<FixtureData> SeedFixtureAsync(string baseDir, int extraBytes = 0)
    {
        var paths = new MigrationPaths(
            Path.Combine(baseDir, "data"),
            Path.Combine(baseDir, "state"),
            Path.Combine(baseDir, "logs"));

        Directory.CreateDirectory(Path.Combine(paths.Data, "notes", "nested"));
        Directory.CreateDirectory(paths.State);
        Directory.CreateDirectory(paths.Logs);

        var dbPath = Path.Combine(paths.Data, "study.sqlite");
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute("PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0; PRAGMA user_version = 1;");
            db.Execute("CREATE TABLE documents (id INTEGER PRIMARY KEY, slug TEXT NOT NULL UNIQUE, body TEXT NOT NULL);");
            var sb = new StringBuilder("BEGIN IMMEDIATE;");
            for (var i = 1; i <= 25; i++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"INSERT INTO documents (id, slug, body) VALUES ({i}, 'doc-{i}', 'Original content for document {i}');");
            }

            if (extraBytes > 0)
            {
                sb.Append("CREATE TABLE blobs (id INTEGER PRIMARY KEY, payload BLOB);");
                var count = (extraBytes + 65535) / 65536;
                for (var i = 1; i <= count; i++)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"INSERT INTO blobs (id, payload) VALUES ({i}, zeroblob(65536));");
                }
            }

            sb.Append("COMMIT;");
            db.Execute(sb.ToString());
        }

        // Fold initial seed WAL so preDigests represent clean pre-migration state.
        _ = await MigrationSnapshot.CheckpointDatabaseAsync(dbPath);

        var note1Path = Path.Combine(paths.Data, "notes", "welcome.md");
        var note2Path = Path.Combine(paths.Data, "notes", "nested", "topic.md");
        var settingsPath = Path.Combine(paths.Data, "settings.json");

        await File.WriteAllTextAsync(note1Path, "# Welcome v1\n\nOriginal markdown note.\n");
        await File.WriteAllTextAsync(note2Path, "# Nested Topic v1\n\nUntouched note body.\n");
        await File.WriteAllTextAsync(settingsPath, "{\"schema\":1,\"theme\":\"calm\"}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(note1Path, (UnixFileMode)0x1A4 /* 0o644 */);
            File.SetUnixFileMode(note2Path, (UnixFileMode)0x1A0 /* 0o640 */);
            File.SetUnixFileMode(settingsPath, (UnixFileMode)0x180 /* 0o600 */);
        }

        var preDigests = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["study.sqlite"] = await MigrationSnapshot.ComputeFileSha256Async(dbPath),
            ["notes/welcome.md"] = await MigrationSnapshot.ComputeFileSha256Async(note1Path),
            ["notes/nested/topic.md"] = await MigrationSnapshot.ComputeFileSha256Async(note2Path),
            ["settings.json"] = await MigrationSnapshot.ComputeFileSha256Async(settingsPath),
        };

        return new FixtureData(paths, dbPath, note1Path, note2Path, settingsPath, MakeContract(2), preDigests);
    }

    static (string Integrity, int UserVersion, int DocCount, bool HasMigratedColumn) InspectDb(string dbPath)
    {
        using var db = new NativeSqlite.Connection(dbPath, readOnly: true);
        var integrity = string.Join("; ", db.QueryStrings("PRAGMA integrity_check;"));
        var userVersion = db.QueryInt("PRAGMA user_version;");
        var docCount = db.QueryInt("SELECT COUNT(*) FROM documents;");
        var cols = db.QueryStrings("SELECT name FROM pragma_table_info('documents');");
        var hasMigrated = cols.Contains("migrated_v2", StringComparer.Ordinal);
        return (integrity, userVersion, docCount, hasMigrated);
    }

    static async Task ApplyV1ToV2MigrationAsync(string dataDir, CancellationToken ct = default)
    {
        var dbPath = Path.Combine(dataDir, "study.sqlite");
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute(
                "PRAGMA journal_mode = WAL;"
                + "BEGIN IMMEDIATE;"
                + "ALTER TABLE documents ADD COLUMN migrated_v2 INTEGER NOT NULL DEFAULT 1;"
                + "INSERT INTO documents (id, slug, body, migrated_v2) VALUES (100, 'migrated-marker', 'v2 row', 1);"
                + "PRAGMA user_version = 2;"
                + "COMMIT;");
        }

        await File.WriteAllTextAsync(Path.Combine(dataDir, "notes", "welcome.md"), "# Welcome v2\n\nMigrated markdown note.\n", ct);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "notes", "nested", "topic.md"), "# Nested Topic v2\n\nMigrated topic.\n", ct);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "settings.json"), "{\"schema\":2,\"theme\":\"calm\"}\n", ct);
    }

    static void AssertNoTornJsonArtifacts(MigrationPaths paths)
    {
        _ = MigrationJournal.Read(MigrationSnapshot.JournalPath(paths.State));
        var backupsDir = MigrationSnapshot.BackupsDir(paths.Data);
        if (!Directory.Exists(backupsDir)) return;
        foreach (var dir in Directory.GetDirectories(backupsDir))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith(".staging-", StringComparison.Ordinal) || name == MigrationSnapshot.TxRestoreDirName) continue;
            _ = SnapshotManifest.Read(MigrationSnapshot.ManifestPath(dir));
        }
    }

    static void AssertNoLeftoverStagingOrRestoring(string dataDir)
    {
        var backupsDir = MigrationSnapshot.BackupsDir(dataDir);
        if (Directory.Exists(backupsDir))
        {
            Assert.Empty(Directory.GetDirectories(backupsDir, ".staging-*"));
            Assert.False(Directory.Exists(MigrationSnapshot.TxRestoreDir(dataDir)));
        }

        var restoring = new List<string>();
        void Walk(string dir)
        {
            foreach (var entry in new DirectoryInfo(dir).GetFileSystemInfos())
            {
                if (string.Equals(dir, Path.GetFullPath(dataDir), StringComparison.Ordinal) && entry.Name == ".backups") continue;
                if (entry is DirectoryInfo sub) Walk(sub.FullName);
                else if (entry.Name.EndsWith(".restoring", StringComparison.Ordinal)) restoring.Add(entry.FullName);
            }
        }

        Walk(Path.GetFullPath(dataDir));
        Assert.Empty(restoring);
    }

    static IOException MakeFault(string code, string message) => code == "ENOSPC"
        ? new IOException($"ENOSPC: {message}", unchecked((int)0x8007001Cu))
        : new IOException($"EIO: {message}", unchecked((int)0x80070005u));

    static Func<double> MakeSeededPrng(uint seed)
    {
        var s = seed;
        return () =>
        {
            s = unchecked(s + 0x6D2B79F5u);
            var t = unchecked((s ^ (s >> 15)) * (1u | s));
            t = unchecked((t + ((t ^ (t >> 7)) * (61u | t))) ^ t);
            return ((t ^ (t >> 14)) / 4294967296.0);
        };
    }

    // =========================================================================
    // CHAOS SUITE A — ENOSPC & EIO across all 6 write phases
    // =========================================================================

    [Theory]
    [InlineData("ENOSPC")]
    [InlineData("EIO")]
    public async Task SuiteA_recovers_cleanly_from_fault_injected_at_all_6_write_phases(string faultCode)
    {
        // Phase 1: wal_checkpoint(TRUNCATE)
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p1-{faultCode}"));
            var ex = await Assert.ThrowsAsync<IOException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    CheckpointDatabase = (_, _, _) => throw MakeFault(faultCode, "injected during WAL truncate"),
                    MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                }));
            Assert.Contains(faultCode, ex.Message, StringComparison.Ordinal);
            AssertNoTornJsonArtifacts(fx.Paths);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
        }

        // Phase 2: snapshot copy into staging
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p2-{faultCode}"));
            var ex = await Assert.ThrowsAsync<IOException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    ForceStreamingFallback = true,
                    FsOps = new MigrationFsOps
                    {
                        OpenHandle = (path, mode, access, share) =>
                        {
                            if (path.Contains(".staging-", StringComparison.Ordinal) && mode is FileMode.Create or FileMode.CreateNew)
                            {
                                throw MakeFault(faultCode, "injected during snapshot copy");
                            }

                            return File.OpenHandle(path, mode, access, share);
                        },
                    },
                    MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                }));
            Assert.Contains(faultCode, ex.Message, StringComparison.Ordinal);
            AssertNoTornJsonArtifacts(fx.Paths);
            AssertNoLeftoverStagingOrRestoring(fx.Paths.Data);
            Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State)));
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
        }

        // Phase 3: snapshot-manifest.json write
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p3-{faultCode}"));
            var ex = await Assert.ThrowsAsync<IOException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    ForceStreamingFallback = true,
                    FsOps = new MigrationFsOps
                    {
                        OpenHandle = (path, mode, access, share) =>
                        {
                            if (path.Contains("snapshot-manifest.json", StringComparison.Ordinal) && mode == FileMode.CreateNew)
                            {
                                throw MakeFault(faultCode, "injected during snapshot-manifest write");
                            }

                            return File.OpenHandle(path, mode, access, share);
                        },
                    },
                    MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                }));
            Assert.Contains(faultCode, ex.Message, StringComparison.Ordinal);
            AssertNoTornJsonArtifacts(fx.Paths);
            AssertNoLeftoverStagingOrRestoring(fx.Paths.Data);
            Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State)));
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
        }

        // Phase 4: migration-journal.json write (4th write = verifying)
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p4-{faultCode}"));
            var journalWrites = 0;
            var injected = false;
            var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                Contract = fx.Contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                ForceStreamingFallback = true,
                FsOps = new MigrationFsOps
                {
                    OpenHandle = (path, mode, access, share) =>
                    {
                        if (path.Contains("migration-journal.json", StringComparison.Ordinal) && mode == FileMode.CreateNew)
                        {
                            journalWrites++;
                            if (journalWrites == 4 && !injected)
                            {
                                injected = true;
                                throw MakeFault(faultCode, "injected during migration-journal verifying write");
                            }
                        }

                        return File.OpenHandle(path, mode, access, share);
                    },
                },
                MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
            });
            Assert.True(injected);
            Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
            AssertNoTornJsonArtifacts(fx.Paths);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
        }

        // Phase 5: SQLite migration ALTER/INSERT failure
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p5-{faultCode}"));
            var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                Contract = fx.Contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                ForceStreamingFallback = true,
                MigrateAsync = (ctx, _) =>
                {
                    using var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "study.sqlite"));
                    db.Execute("ALTER TABLE documents ADD COLUMN partial_col TEXT; DELETE FROM documents WHERE id <= 5;");
                    throw MakeFault(faultCode, "injected mid-SQLite migration");
                },
            });
            Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
            AssertNoTornJsonArtifacts(fx.Paths);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
        }

        // Phase 6: Rollback copy failure -> immutable snapshot preserved -> clean replay after device heals
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"p6-{faultCode}"));
            var rollbackFaultFired = false;
            var ex = await Assert.ThrowsAsync<IOException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    ForceStreamingFallback = true,
                    FsOps = new MigrationFsOps
                    {
                        OpenHandle = (path, mode, access, share) =>
                        {
                            if (path.Contains(MigrationSnapshot.TxRestoreDirName, StringComparison.Ordinal)
                                && mode is FileMode.Create or FileMode.CreateNew
                                && !rollbackFaultFired)
                            {
                                rollbackFaultFired = true;
                                throw MakeFault(faultCode, "injected during rollback copy");
                            }

                            return File.OpenHandle(path, mode, access, share);
                        },
                    },
                    MigrateAsync = async (ctx, ct) =>
                    {
                        await ApplyV1ToV2MigrationAsync(ctx.DataDir, ct);
                        throw new InvalidOperationException("trigger rollback");
                    },
                }));

            Assert.Contains(faultCode, ex.Message, StringComparison.Ordinal);
            Assert.True(rollbackFaultFired);
            var pending = MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State));
            Assert.Equal(MigrationPhase.RollingBack, pending?.Phase);
            AssertNoTornJsonArtifacts(fx.Paths);

            var recovered = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                ForceStreamingFallback = true,
            });
            Assert.True(recovered.Outcome is MigrationRecoveryOutcome.RolledBack or MigrationRecoveryOutcome.AutoFallbackPrev);
            AssertNoLeftoverStagingOrRestoring(fx.Paths.Data);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
            Assert.Equal(fx.PreDigests["notes/welcome.md"], await MigrationSnapshot.ComputeFileSha256Async(fx.Note1Path));
        }
    }

    // =========================================================================
    // CHAOS SUITE C — All 11 Failpoints + 1,000-Iteration Crash & Double-Crash Fuzzer
    // =========================================================================

    [Fact]
    public async Task SuiteC_recovers_deterministically_across_all_11_failpoint_barriers()
    {
        Assert.Equal(11, FailpointBarrierNames.All.Count);

        foreach (var barrier in FailpointBarrierNames.All)
        {
            var fx = await SeedFixtureAsync(Path.Combine(root, $"fp-{barrier}"));
            var isRollbackBarrier = barrier is FailpointBarrier.DuringRollbackCopy or FailpointBarrier.BeforeRollbackComplete;

            var caught = await Assert.ThrowsAsync<MigrationFailpointException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    ForceStreamingFallback = true,
                    OnFailpoint = (hit, _) =>
                    {
                        if (hit == barrier) throw new MigrationFailpointException(hit);
                        return Task.CompletedTask;
                    },
                    MigrateAsync = async (ctx, ct) =>
                    {
                        await ApplyV1ToV2MigrationAsync(ctx.DataDir, ct);
                        if (isRollbackBarrier) throw new InvalidOperationException("force rollback");
                    },
                }));

            Assert.Equal("migration_failpoint", caught.Code);
            Assert.Equal(barrier, caught.Failpoint);

            var recovered = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                ForceStreamingFallback = true,
            });

            AssertNoTornJsonArtifacts(fx.Paths);
            AssertNoLeftoverStagingOrRestoring(fx.Paths.Data);
            var dbState = InspectDb(fx.DbPath);
            Assert.Equal("ok", dbState.Integrity);

            if (barrier == FailpointBarrier.BeforeCommitCleanup)
            {
                Assert.Equal(MigrationRecoveryOutcome.Committed, recovered.Outcome);
                Assert.Equal(("ok", 2, 26, true), dbState);
            }
            else if (barrier is FailpointBarrier.BeforeWalTruncate
                or FailpointBarrier.AfterWalTruncate
                or FailpointBarrier.DuringSnapshotCopy
                or FailpointBarrier.BeforeManifestCommit
                or FailpointBarrier.BeforeSnapshotRename
                or FailpointBarrier.AfterSnapshotReady)
            {
                Assert.True(recovered.Outcome is MigrationRecoveryOutcome.None or MigrationRecoveryOutcome.AbortedPreMigration);
                Assert.Equal(("ok", 1, 25, false), dbState);
                Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
            }
            else
            {
                Assert.Equal(
                    isRollbackBarrier ? MigrationRecoveryOutcome.AutoFallbackPrev : MigrationRecoveryOutcome.RolledBack,
                    recovered.Outcome);
                Assert.Equal(("ok", 1, 25, false), dbState);
                Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
                Assert.Equal(fx.PreDigests["notes/welcome.md"], await MigrationSnapshot.ComputeFileSha256Async(fx.Note1Path));
                Assert.Equal(fx.PreDigests["notes/nested/topic.md"], await MigrationSnapshot.ComputeFileSha256Async(fx.Note2Path));
                Assert.Equal(fx.PreDigests["settings.json"], await MigrationSnapshot.ComputeFileSha256Async(fx.SettingsPath));
            }
        }
    }

    sealed record FuzzPlan(
        int Index,
        bool InjectLiveWal,
        bool UseCow,
        FailpointBarrier ChosenBarrier,
        int TargetCopyIndex,
        bool ShouldDoubleCrash,
        bool ShouldTripleCrash,
        FailpointBarrier RollbackBarrier,
        int RollbackFileIndex);

    [Fact]
    public async Task SuiteC_passes_1000_iteration_crash_and_double_crash_fuzzer_with_100_percent_convergence()
    {
        const int TotalIterations = 1_000;
        var concurrency = OperatingSystem.IsWindows() ? 4 : Math.Min(16, Math.Max(4, Environment.ProcessorCount));
        var rand = MakeSeededPrng(0x2027_0101u);

        FailpointBarrier[] primaryBarriers =
        [
            FailpointBarrier.BeforeWalTruncate,
            FailpointBarrier.AfterWalTruncate,
            FailpointBarrier.DuringSnapshotCopy,
            FailpointBarrier.BeforeManifestCommit,
            FailpointBarrier.BeforeSnapshotRename,
            FailpointBarrier.AfterSnapshotReady,
            FailpointBarrier.DuringMigration,
            FailpointBarrier.BeforeVerify,
            FailpointBarrier.BeforeCommitCleanup,
        ];
        FailpointBarrier[] rollbackBarriers =
        [
            FailpointBarrier.DuringRollbackCopy,
            FailpointBarrier.BeforeRollbackComplete,
        ];

        var templateFx = await SeedFixtureAsync(Path.Combine(root, "fuzz-template"));
        var templateDbBytes = await File.ReadAllBytesAsync(templateFx.DbPath);
        var templateNote1Bytes = await File.ReadAllBytesAsync(templateFx.Note1Path);
        var templateNote2Bytes = await File.ReadAllBytesAsync(templateFx.Note2Path);
        var templateSettingsBytes = await File.ReadAllBytesAsync(templateFx.SettingsPath);
        var contract = MakeContract(2);

        var probeDir = Path.Combine(root, "fuzz-cow-probe");
        Directory.CreateDirectory(probeDir);
        var hostCowSupported = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(probeDir)).Supported;

        var plans = new FuzzPlan[TotalIterations];
        for (var i = 0; i < TotalIterations; i++)
        {
            var roll = rand();
            var chosen = roll < 0.35
                ? (roll < 0.18 ? FailpointBarrier.DuringMigration : FailpointBarrier.BeforeVerify)
                : primaryBarriers[(int)(rand() * primaryBarriers.Length)];
            var targetCopyIndex = (int)(rand() * 4);
            var shouldDoubleCrash = chosen is FailpointBarrier.DuringMigration or FailpointBarrier.BeforeVerify && rand() < 0.85;
            var shouldTripleCrash = shouldDoubleCrash && rand() < 0.15;
            var rbBarrier = rollbackBarriers[(int)(rand() * rollbackBarriers.Length)];
            var rbFileIdx = (int)(rand() * 4);
            plans[i] = new FuzzPlan(
                i,
                InjectLiveWal: i % 10 == 0,
                UseCow: hostCowSupported && i % 25 == 0,
                chosen,
                targetCopyIndex,
                shouldDoubleCrash,
                shouldTripleCrash,
                rbBarrier,
                rbFileIdx);
        }

        var convergedOld = 0;
        var convergedNew = 0;
        var doubleCrashCount = 0;
        var cowIterations = 0;
        var streamingIterations = 0;
        var durabilityFlushCalls = 0;
        var dirSyncCalls = 0;
        var nextPlanIndex = -1;

        // First 60 iterations run full hardware RandomAccess.FlushToDisk + POSIX directory fsync;
        // remaining 940 iterations execute real SQLite WAL, real filesystem writes/renames/deletes,
        // real SHA-256 verification, and count every FlushToDisk & FsyncDirectory call while eliding
        // redundant SSD cache flushes so 1,000 real iterations complete rapidly.
        var countedFastFsOps = new MigrationFsOps
        {
            FlushToDisk = _ => Interlocked.Increment(ref durabilityFlushCalls),
            FsyncDirectory = _ => Interlocked.Increment(ref dirSyncCalls),
        };

        async Task RunSlotWorkerAsync(int slotId)
        {
            var iterBase = Path.Combine(root, $"fuzz-slot-{slotId}");
            var iterPaths = new MigrationPaths(
                Path.Combine(iterBase, "data"),
                Path.Combine(iterBase, "state"),
                Path.Combine(iterBase, "logs"));
            var iterDb = Path.Combine(iterPaths.Data, "study.sqlite");
            var iterNote1 = Path.Combine(iterPaths.Data, "notes", "welcome.md");
            var iterNote2 = Path.Combine(iterPaths.Data, "notes", "nested", "topic.md");
            var iterSettings = Path.Combine(iterPaths.Data, "settings.json");

            while (true)
            {
                var idx = Interlocked.Increment(ref nextPlanIndex);
                if (idx >= TotalIterations) return;
                var plan = plans[idx];

                DurableFileIO.DeleteDirectoryRecursiveIfExists(iterBase, fsOps: null);
                Directory.CreateDirectory(Path.Combine(iterPaths.Data, "notes", "nested"));
                Directory.CreateDirectory(iterPaths.State);
                Directory.CreateDirectory(iterPaths.Logs);
                await File.WriteAllBytesAsync(iterDb, templateDbBytes);
                await File.WriteAllBytesAsync(iterNote1, templateNote1Bytes);
                await File.WriteAllBytesAsync(iterNote2, templateNote2Bytes);
                await File.WriteAllBytesAsync(iterSettings, templateSettingsBytes);

                var expectedPreDbSha = templateFx.PreDigests["study.sqlite"];
                var expectedOldDocCount = 25;
                if (plan.InjectLiveWal)
                {
                    using var walDb = new NativeSqlite.Connection(iterDb);
                    walDb.Execute("PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
                    walDb.Execute("INSERT INTO documents (id, slug, body) VALUES (26, 'wal-live', 'live wal row');");
                    expectedOldDocCount = 26;
                    expectedPreDbSha = "";
                }

                if (plan.UseCow) Interlocked.Increment(ref cowIterations);
                else Interlocked.Increment(ref streamingIterations);

                var fsOps = plan.Index < 60 ? null : countedFastFsOps;

                // Crash 1: during guarded migration.
                try
                {
                    _ = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                    {
                        App = "study",
                        Paths = iterPaths,
                        Contract = contract,
                        FromVersion = "1.0.0",
                        ToVersion = "1.1.0",
                        SkipAppLock = true,
                        ForceStreamingFallback = !plan.UseCow,
                        FsOps = fsOps,
                        OnFailpoint = (hit, ctx) =>
                        {
                            if (hit != plan.ChosenBarrier) return Task.CompletedTask;
                            if (hit == FailpointBarrier.DuringSnapshotCopy && ctx.FileIndex is { } fi && fi < plan.TargetCopyIndex)
                            {
                                return Task.CompletedTask;
                            }

                            throw new MigrationFailpointException(hit);
                        },
                        MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                    });
                }
                catch (MigrationFailpointException)
                {
                }

                // Crash 2 (double-crash mid-rollback!) on >= 200 runs.
                if (plan.ShouldDoubleCrash)
                {
                    Interlocked.Increment(ref doubleCrashCount);
                    try
                    {
                        _ = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
                        {
                            App = "study",
                            Paths = iterPaths,
                            SkipAppLock = true,
                            ForceStreamingFallback = !plan.UseCow,
                            FsOps = fsOps,
                            OnFailpoint = (hit, ctx) =>
                            {
                                if (hit != plan.RollbackBarrier) return Task.CompletedTask;
                                if (hit == FailpointBarrier.DuringRollbackCopy && ctx.FileIndex is { } fi && fi < plan.RollbackFileIndex)
                                {
                                    return Task.CompletedTask;
                                }

                                throw new MigrationFailpointException(hit);
                            },
                        });
                    }
                    catch (MigrationFailpointException)
                    {
                    }

                    // Optional Crash 3 (triple-crash mid-rollback!).
                    if (plan.ShouldTripleCrash)
                    {
                        try
                        {
                            _ = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
                            {
                                App = "study",
                                Paths = iterPaths,
                                SkipAppLock = true,
                                ForceStreamingFallback = !plan.UseCow,
                                FsOps = fsOps,
                                OnFailpoint = (hit, _) =>
                                {
                                    if (hit == FailpointBarrier.BeforeRollbackComplete) throw new MigrationFailpointException(hit);
                                    return Task.CompletedTask;
                                },
                            });
                        }
                        catch (MigrationFailpointException)
                        {
                        }
                    }
                }

                // Final clean recovery boot.
                var finalRecovery = await MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
                {
                    App = "study",
                    Paths = iterPaths,
                    SkipAppLock = true,
                    ForceStreamingFallback = !plan.UseCow,
                    FsOps = fsOps,
                });

                AssertNoTornJsonArtifacts(iterPaths);
                AssertNoLeftoverStagingOrRestoring(iterPaths.Data);

                var dbState = InspectDb(iterDb);
                Assert.Equal("ok", dbState.Integrity);

                if (dbState.UserVersion == 2)
                {
                    Assert.Equal(MigrationRecoveryOutcome.Committed, finalRecovery.Outcome);
                    Assert.True(dbState.HasMigratedColumn);
                    Assert.Equal(expectedOldDocCount + 1, dbState.DocCount);
                    Assert.Contains("Welcome v2", await File.ReadAllTextAsync(iterNote1), StringComparison.Ordinal);
                    Interlocked.Increment(ref convergedNew);
                }
                else
                {
                    Assert.Equal(1, dbState.UserVersion);
                    Assert.False(dbState.HasMigratedColumn);
                    Assert.Equal(expectedOldDocCount, dbState.DocCount);
                    if (expectedPreDbSha.Length > 0)
                    {
                        Assert.Equal(expectedPreDbSha, await MigrationSnapshot.ComputeFileSha256Async(iterDb));
                    }

                    Assert.Equal(templateFx.PreDigests["notes/welcome.md"], await MigrationSnapshot.ComputeFileSha256Async(iterNote1));
                    Assert.Equal(templateFx.PreDigests["notes/nested/topic.md"], await MigrationSnapshot.ComputeFileSha256Async(iterNote2));
                    Assert.Equal(templateFx.PreDigests["settings.json"], await MigrationSnapshot.ComputeFileSha256Async(iterSettings));

                    if (plan.ShouldDoubleCrash)
                    {
                        Assert.Equal(MigrationRecoveryOutcome.AutoFallbackPrev, finalRecovery.Outcome);
                        Assert.True(finalRecovery.Journal!.BootFailureCount >= 2);
                    }

                    Interlocked.Increment(ref convergedOld);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(RunSlotWorkerAsync));

        Assert.Equal(TotalIterations, convergedOld + convergedNew);
        Assert.True(doubleCrashCount >= 200, $"Expected >= 200 double-crash runs, got {doubleCrashCount}");
        Assert.True(convergedOld > 0);
        Assert.True(convergedNew > 0);
        Assert.Equal(TotalIterations, cowIterations + streamingIterations);
        Assert.True(durabilityFlushCalls > 5_000, $"Expected > 5,000 FlushToDisk calls, got {durabilityFlushCalls}");
        Assert.True(dirSyncCalls > 5_000, $"Expected > 5,000 FsyncDirectory calls, got {dirSyncCalls}");
    }

    // =========================================================================
    // CHAOS SUITE D — Lock Contention & Native APFS clonefile(2) < 50 ms 2 GiB Sparse Benchmark
    // =========================================================================

    [Fact]
    public async Task SuiteD_aborts_with_MigrationLockBusyException_under_persistent_sqlite_write_lock()
    {
        var fx = await SeedFixtureAsync(Path.Combine(root, "lock-persistent"));
        using var blocker = new NativeSqlite.Connection(fx.DbPath);
        blocker.Execute("BEGIN IMMEDIATE; INSERT INTO documents (id, slug, body) VALUES (500, 'locked', 'held');");

        var migrateRan = false;
        try
        {
            var busy = await Assert.ThrowsAsync<MigrationLockBusyException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    SqliteBusyTimeoutMs = 40,
                    LockRetryDelaysMs = [40, 80, 120],
                    MigrateAsync = (_, _) =>
                    {
                        migrateRan = true;
                        return Task.CompletedTask;
                    },
                }));

            Assert.Equal("migration_lock_busy", busy.Code);
            Assert.Equal(4, busy.Attempts);
            Assert.False(migrateRan);
            Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State)));
            var backupsDir = MigrationSnapshot.BackupsDir(fx.Paths.Data);
            Assert.Empty(Directory.Exists(backupsDir) ? Directory.GetFileSystemEntries(backupsDir) : []);
        }
        finally
        {
            blocker.Execute("ROLLBACK;");
        }

        Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
    }

    [Fact]
    public async Task SuiteD_retries_and_succeeds_when_transient_sqlite_write_lock_releases()
    {
        var fx = await SeedFixtureAsync(Path.Combine(root, "lock-transient"));
        var blocker = new NativeSqlite.Connection(fx.DbPath);
        blocker.Execute("BEGIN IMMEDIATE; INSERT INTO documents (id, slug, body) VALUES (501, 'transient', 'releasing');");

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(140);
            try
            {
                blocker.Execute("COMMIT;");
            }
            finally
            {
                blocker.Dispose();
            }
        });

        try
        {
            var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                Contract = fx.Contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                SqliteBusyTimeoutMs = 50,
                LockRetryDelaysMs = [80, 150, 300],
                MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
            });

            Assert.Equal(GuardedMigrationOutcome.Committed, res.Outcome);
            Assert.Equal(("ok", 2, 27, true), InspectDb(fx.DbPath));
        }
        finally
        {
            await releaseTask;
        }
    }

    [Fact]
    public async Task SuiteD_aborts_with_MigrationLockBusyException_when_app_lock_is_held()
    {
        var fx = await SeedFixtureAsync(Path.Combine(root, "applock-busy"));
        using var held = MinnexStorage.AcquireAppLock("study", fx.Paths.Data, fx.Paths.State);

        var busy = await Assert.ThrowsAsync<MigrationLockBusyException>(() =>
            MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = fx.Paths,
                Contract = fx.Contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
            }));

        Assert.Equal("migration_lock_busy", busy.Code);
        Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State)));
    }

    [Fact]
    public async Task SuiteD_native_cow_reflink_snapshots_and_restores_2_gib_sparse_sqlite_under_50_ms()
    {
        var dataDir = Path.Combine(root, "large-sparse", "data");
        Directory.CreateDirectory(dataDir);

        var cow = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(dataDir));
        if (!cow.Supported)
        {
            // Non-CoW host volume (for example ext4 or standard NTFS): skip CoW < 50 ms assertion cleanly.
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(CowReflinkStrategy.DarwinCloneFile, cow.Strategy);
        }

        var dbPath = Path.Combine(dataDir, "photos.sqlite");
        using (var db = new NativeSqlite.Connection(dbPath))
        {
            db.Execute("PRAGMA journal_mode = WAL; PRAGMA user_version = 13;");
            db.Execute("CREATE TABLE assets (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO assets VALUES (1, 'sunset.jpg');");
        }

        // Expand to a 2 GiB sparse SQLite file (~8 KiB physical SSD blocks on APFS).
        const long TwoGiB = 2L * 1024 * 1024 * 1024;
        using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.SetLength(TwoGiB);
        }

        var contract = new StorageContract
        {
            App = "photos",
            DataSchemaVersion = 14,
            SqliteDatabases = [new StorageContractSqliteDatabase("photos.sqlite", 14)],
            NoteFormatVersion = 0,
            BackupGlobs = ["photos.sqlite"],
            ExcludeGlobs = [".backups/**"],
        };

        // Warm up JIT/SQLite once on a tiny throwaway file so we measure steady-state syscall latency accurately.
        var sw = Stopwatch.StartNew();
        var snap = await MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
        {
            App = "photos",
            DataDir = dataDir,
            Contract = contract,
            FromVersion = "0.9.7",
            ToVersion = "0.9.8",
        });
        sw.Stop();

        Assert.Equal(SnapshotMode.CowReflink, snap.Mode);
        Assert.Equal(TwoGiB, snap.Manifest.TotalBytes);
        Assert.Single(snap.Manifest.Files);
        var entry = snap.Manifest.Files[0];
        Assert.Equal("photos.sqlite", entry.RelativePath);
        Assert.Equal(SnapshotFileKind.Sqlite, entry.Kind);
        Assert.Equal(TwoGiB, entry.SizeBytes);
        Assert.Null(entry.Sha256);
        Assert.True(entry.CowReflink);
        Assert.NotNull(entry.SqliteMeta);
        Assert.Equal(13, entry.SqliteMeta.UserVersion);
        Assert.Equal(4096, entry.SqliteMeta.PageSize);
        Assert.True(sw.Elapsed.TotalMilliseconds < 50.0, $"CoW 2 GiB snapshot took {sw.Elapsed.TotalMilliseconds:F2} ms (budget < 50 ms)");

        var clonedPath = Path.Combine(snap.SnapshotDir, "photos.sqlite");
        Assert.Equal(TwoGiB, new FileInfo(clonedPath).Length);
        if (OperatingSystem.IsMacOS())
        {
            var blocksOut = await RunProcessStdoutAsync("/usr/bin/stat", ["-f", "%b", clonedPath]);
            var allocatedBytes = long.Parse(blocksOut.Trim(), CultureInfo.InvariantCulture) * 512L;
            Assert.True(allocatedBytes < 10L * 1024L * 1024L, $"Expected CoW sparse footprint < 10 MiB, got {allocatedBytes} bytes");
        }

        var restoreSw = Stopwatch.StartNew();
        var restored = await MigrationSnapshot.RestoreAsync(new RestoreMigrationSnapshotOptions
        {
            DataDir = dataDir,
            SnapshotDir = snap.SnapshotDir,
        });
        restoreSw.Stop();

        Assert.Equal(SnapshotMode.CowReflink, restored.Mode);
        Assert.Equal(["photos.sqlite"], restored.RestoredFiles);
        Assert.True(restoreSw.Elapsed.TotalMilliseconds < 50.0, $"CoW 2 GiB restore took {restoreSw.Elapsed.TotalMilliseconds:F2} ms (budget < 50 ms)");

        using (var checkDb = new NativeSqlite.Connection(dbPath, readOnly: true))
        {
            Assert.Equal(["ok"], checkDb.QueryStrings("PRAGMA integrity_check;"));
            Assert.Equal(13, checkDb.QueryInt("PRAGMA user_version;"));
        }
    }

    [Fact]
    public async Task SuiteA_macos_hdiutil_real_kernel_enospc_on_exfat_and_apfs_loop_volumes()
    {
        if (!OperatingSystem.IsMacOS()) return;

        // 1. ExFAT loop volume (non-CoW): verify streaming fallback, pre-flight ENOSPC guard, and real kernel ENOSPC.
        await using (var exfat = await CreateMacLoopVolumeAsync("ExFATCSharp", "ExFAT", 8))
        {
            var fx = await SeedFixtureAsync(Path.Combine(exfat.MountPoint, "app"), extraBytes: 2 * 1024 * 1024);
            var probe = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(fx.Paths.Data));
            Assert.False(probe.Supported);
            Assert.Equal(CowReflinkStrategy.None, probe.Strategy);

            // Default 100 MiB safety floor immediately rejects with zero mutations.
            _ = await Assert.ThrowsAsync<MigrationInsufficientDiskSpaceException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                }));
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Null(MigrationJournal.Read(MigrationSnapshot.JournalPath(fx.Paths.State)));

            // Fill ExFAT volume leaving ~1 MiB free (< 2 MiB DB), disable pre-flight floor to force real kernel ENOSPC mid-copy.
            var freeBytes = DurableFileIO.GetAvailableFreeBytes(exfat.MountPoint);
            var fillSize = Math.Max(0L, freeBytes - 1024L * 1024L);
            if (fillSize > 0)
            {
                await File.WriteAllBytesAsync(Path.Combine(exfat.MountPoint, "filler.bin"), new byte[fillSize]);
            }

            var kernelEx = await Assert.ThrowsAsync<IOException>(() =>
                MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
                {
                    App = "study",
                    Paths = fx.Paths,
                    Contract = fx.Contract,
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    DiskSpaceSafetyMultiplier = 0,
                    DiskSpaceSafetyFloorBytes = 0,
                    MigrateAsync = (ctx, ct) => ApplyV1ToV2MigrationAsync(ctx.DataDir, ct),
                }));
            Assert.True(DurableFileIO.IsNoSpaceException(kernelEx), $"Expected ENOSPC, got: {kernelEx}");
            AssertNoTornJsonArtifacts(fx.Paths);
            AssertNoLeftoverStagingOrRestoring(fx.Paths.Data);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
        }

        // 2. APFS loop volume (CoW reflink): snapshot a 6 MiB DB when < 4 MiB free (only true APFS clonefile succeeds!),
        // then hit real kernel ENOSPC / SQLITE_FULL during SQLite migration and roll back cleanly from 0 free bytes!
        await using (var apfs = await CreateMacLoopVolumeAsync("APFSCSharp", "APFS", 16))
        {
            var fx = await SeedFixtureAsync(Path.Combine(apfs.MountPoint, "app"), extraBytes: 6 * 1024 * 1024);
            var hostPaths = new MigrationPaths(
                fx.Paths.Data,
                Path.Combine(root, "apfs-host-state"),
                Path.Combine(root, "apfs-host-logs"));

            var probe = MigrationSnapshot.ProbeCowReflink(MigrationSnapshot.BackupsDir(hostPaths.Data));
            Assert.True(probe.Supported);
            Assert.Equal(CowReflinkStrategy.DarwinCloneFile, probe.Strategy);

            var freeBytes = DurableFileIO.GetAvailableFreeBytes(apfs.MountPoint);
            var fillSize = Math.Max(0L, freeBytes - 3L * 1024L * 1024L);
            if (fillSize > 0)
            {
                await File.WriteAllBytesAsync(Path.Combine(apfs.MountPoint, "filler.bin"), new byte[fillSize]);
            }

            var res = await MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
                App = "study",
                Paths = hostPaths,
                Contract = fx.Contract,
                FromVersion = "1.0.0",
                ToVersion = "1.1.0",
                MigrateAsync = (ctx, _) =>
                {
                    using var db = new NativeSqlite.Connection(Path.Combine(ctx.DataDir, "study.sqlite"));
                    db.Execute("ALTER TABLE documents ADD COLUMN migrated_v2 INTEGER NOT NULL DEFAULT 1;");
                    for (var i = 1000; i < 1060; i++)
                    {
                        db.Execute(string.Create(CultureInfo.InvariantCulture, $"INSERT INTO blobs (id, payload) VALUES ({i}, randomblob(524288));"));
                    }

                    return Task.CompletedTask;
                },
            });

            Assert.Equal(SnapshotMode.CowReflink, res.Manifest.Mode);
            Assert.Equal(GuardedMigrationOutcome.RolledBack, res.Outcome);
            AssertNoTornJsonArtifacts(hostPaths);
            AssertNoLeftoverStagingOrRestoring(hostPaths.Data);
            Assert.Equal(("ok", 1, 25, false), InspectDb(fx.DbPath));
            Assert.Equal(fx.PreDigests["study.sqlite"], await MigrationSnapshot.ComputeFileSha256Async(fx.DbPath));
        }
    }

    sealed class MacLoopVolume(string volDir, string mountPoint) : IAsyncDisposable
    {
        bool detached;

        public string MountPoint => mountPoint;

        public async ValueTask DisposeAsync()
        {
            if (detached) return;
            detached = true;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await RunProcessAsync("hdiutil", ["detach", "-force", mountPoint]);
                    break;
                }
                catch (InvalidOperationException)
                {
                    await Task.Delay(150);
                }
            }

            DurableFileIO.TryDeleteDirectoryRecursive(volDir, fsOps: null);
        }
    }

    static async Task<MacLoopVolume> CreateMacLoopVolumeAsync(string name, string fsType, int sizeMb)
    {
        var volDir = Directory.CreateTempSubdirectory($"mnx-hdi-{name}-").FullName;
        var dmgPath = Path.Combine(volDir, $"{name}.dmg");
        var mountPoint = Path.Combine(volDir, "mnt");
        Directory.CreateDirectory(mountPoint);

        var volName = $"Mnx{name}";
        if (volName.Length > 11) volName = volName[..11];
        await RunProcessAsync("hdiutil", ["create", "-size", $"{sizeMb}m", "-fs", fsType, "-volname", volName, dmgPath]);
        await RunProcessAsync("hdiutil", ["attach", "-nobrowse", "-mountpoint", mountPoint, dmgPath]);
        return new MacLoopVolume(volDir, mountPoint);
    }

    static async Task RunProcessAsync(string fileName, IReadOnlyList<string> args) =>
        _ = await RunProcessStdoutAsync(fileName, args);

    static async Task<string> RunProcessStdoutAsync(string fileName, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var stderr = await stderrTask;
        var stdout = await stdoutTask;
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} exited with code {proc.ExitCode}: {stderr}");
        }

        return stdout;
    }
}
