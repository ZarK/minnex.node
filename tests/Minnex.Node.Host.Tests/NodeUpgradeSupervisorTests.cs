using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Updates;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Real multi-process integration tests for Section 6 (<see cref="NodeUpgradeSupervisor"/> /
/// <c>minnex-node supervise-upgrade</c>), spawning genuine independent OS processes (no stubbed
/// <see cref="IUpdateRestartVerifier"/>) across all four pre-release audit scenarios plus
/// boot-time mid-rename convergence.
/// </summary>
public sealed class NodeUpgradeSupervisorTests
{
    sealed class MultiProcScratch : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-sup-").FullName;
        public NodePaths Paths { get; }
        public string InstallDir { get; }
        public string PrevDir { get; }
        public string StagedDir { get; }
        public string SupervisorDir { get; }
        readonly List<Process> _trackedProcesses = [];

        public MultiProcScratch()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"),
                Path.Combine(Root, "cache"),
                Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"),
                Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
            InstallDir = Path.Combine(Root, "install", "node");
            PrevDir = InstallDir + ".prev";
            StagedDir = InstallDir + ".staging-tx1";
            SupervisorDir = Path.Combine(Paths.State, "upgrade-supervisor-tx1");
            Directory.CreateDirectory(InstallDir);
        }

        public void TrackProcess(Process p) => _trackedProcesses.Add(p);

        public async ValueTask DisposeAsync()
        {
            // Terminate any lingering mock Node server named in apps/node.json first.
            var recPid = AppRecordReader.RunningPid(Path.Combine(Paths.Apps, "node.json"));
            if (recPid is { } pid && pid > 0 && pid != Environment.ProcessId)
            {
                await KillPidSafeAsync(pid);
            }

            foreach (var p in _trackedProcesses)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                    }
                }
                catch (Exception) { }
                finally { p.Dispose(); }
            }

            for (var i = 0; i < 5; i++)
            {
                try
                {
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    break;
                }
                catch (Exception) when (i < 4)
                {
                    await Task.Delay(100);
                }
                catch (Exception) { }
            }
        }

        static async Task KillPidSafeAsync(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await proc.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception) { }
        }
    }

    static readonly string NodeExecutable = ResolveNodeExecutable();

    static string ResolveNodeExecutable()
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "node.exe" : "node", ["-e", "process.stdout.write(process.execPath)"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var outPath = p.StandardOutput.ReadToEnd().Trim();
        Assert.True(p.WaitForExit(10_000) && p.ExitCode == 0 && !string.IsNullOrWhiteSpace(outPath));
        return outPath;
    }

    /// <summary>
    /// Writes a cross-platform real executable inside <paramref name="dir"/> (<c>minnex-node</c> on POSIX,
    /// <c>minnex-node.cmd</c> on Windows) backed by Node.js so every scenario runs genuine separate OS processes
    /// on Linux, macOS, and Windows.
    /// </summary>
    static void InstallMockNodeBinary(string dir, string scriptJs)
    {
        Directory.CreateDirectory(dir);
        var jsPath = Path.Combine(dir, "worker.mjs");
        File.WriteAllText(jsPath, scriptJs, new UTF8Encoding(false));

        if (OperatingSystem.IsWindows())
        {
            var cmdPath = Path.Combine(dir, "minnex-node.cmd");
            File.WriteAllText(cmdPath, $"@echo off\r\n\"{NodeExecutable}\" \"%~dp0worker.mjs\" %*\r\n", new UTF8Encoding(false));
        }
        else
        {
            var shPath = Path.Combine(dir, "minnex-node");
            File.WriteAllText(shPath, $"#!/bin/sh\nexec \"{NodeExecutable}\" \"$(dirname \"$0\")/worker.mjs\" \"$@\"\n", new UTF8Encoding(false));
            File.SetUnixFileMode(shPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>Builds a real loopback HTTP worker writing <c>apps/node.json</c> + token file and answering authenticated <c>/v1/status</c>.</summary>
    static string BuildHealthyServerWorkerJs(string version, string stateDir, int? autoExitAfterMs = null, string? assertBeforeListenJs = null)
    {
        var verLit = JsonSerializer.Serialize(version);
        var stateLit = JsonSerializer.Serialize(stateDir);
        var exitBlock = autoExitAfterMs is { } ms
            ? $"setTimeout(() => {{ server.close(() => process.exit(0)); setTimeout(() => process.exit(0), 200); }}, {ms});"
            : "setTimeout(() => process.exit(0), 45000);";
        var preCheck = assertBeforeListenJs ?? "";

        return $$"""
            import crypto from 'node:crypto';
            import fs from 'node:fs';
            import http from 'node:http';
            import path from 'node:path';

            const VERSION = {{verLit}};
            const STATE_DIR = {{stateLit}};
            const APPS_DIR = process.env.MINNEX_APPS_DIR;
            const DATA_DIR = process.env.MINNEX_NODE_HOME;
            process.stdout.on('error', () => {});
            process.stderr.on('error', () => {});
            {{preCheck}}

            const token = crypto.randomBytes(16).toString('hex');
            fs.mkdirSync(STATE_DIR, { recursive: true });
            const tokenFile = path.join(STATE_DIR, `worker-${process.pid}.token`);
            fs.writeFileSync(tokenFile, token, 'utf8');

            const server = http.createServer((req, res) => {
              if (req.url === '/health') {
                res.writeHead(200, { 'content-type': 'application/json' });
                res.end(JSON.stringify({ status: 'ok', app: 'node', version: VERSION }));
                return;
              }
              if (req.url === '/v1/status') {
                if (req.headers.authorization !== `Bearer ${token}`) {
                  res.writeHead(401, { 'content-type': 'application/json' });
                  res.end(JSON.stringify({ error: { code: 'unauthorized' } }));
                  return;
                }
                res.writeHead(200, { 'content-type': 'application/json' });
                res.end(JSON.stringify({ version: VERSION, pid: process.pid }));
                return;
              }
              res.writeHead(404);
              res.end();
            });

            server.listen(0, '127.0.0.1', () => {
              const addr = server.address();
              fs.mkdirSync(APPS_DIR, { recursive: true });
              const rec = {
                format: 'minnex.app/1',
                app: 'node',
                name: 'Minnex Node',
                kind: 'service',
                version: VERSION,
                executable: process.execPath,
                running: {
                  pid: process.pid,
                  startedAt: new Date().toISOString(),
                  url: `http://127.0.0.1:${addr.port}`,
                  tokenFile,
                },
              };
              const tmp = path.join(APPS_DIR, `node.${process.pid}.tmp`);
              fs.writeFileSync(tmp, JSON.stringify(rec, null, 2) + '\n', 'utf8');
              fs.renameSync(tmp, path.join(APPS_DIR, 'node.json'));
              {{exitBlock}}
            });
            """;
    }

    static Process StartMockNodeFromDir(string installDir, NodePaths paths)
    {
        var resolved = NodeUpgradeSupervisor.ResolveInstallExecutable(installDir);
        Assert.NotNull(resolved);
        var (file, prefix) = resolved!.Value;
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = paths.Data,
        };
        foreach (var a in prefix) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--data");
        psi.ArgumentList.Add(paths.Data);
        psi.Environment["MINNEX_APPS_DIR"] = paths.Apps;
        psi.Environment["MINNEX_NODE_HOME"] = paths.Data;
        return Process.Start(psi)!;
    }

    /// <summary>
    /// Spawns the REAL external <c>minnex-node supervise-upgrade</c> CLI process staged inside
    /// <paramref name="scratch"/>.<c>SupervisorDir</c> (outside <c>InstallDir</c>) and awaits completion.
    /// </summary>
    static async Task<(int ExitCode, string Stdout, string Stderr)> RunExternalSupervisorCliAsync(
        MultiProcScratch scratch,
        string txId,
        int timeoutMs = 45_000)
    {
        var (launchFile, prefixArgs) = NodeUpgradeSupervisor.StageSupervisorRuntime(scratch.SupervisorDir);
        var psi = new ProcessStartInfo(launchFile)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = scratch.SupervisorDir,
        };
        foreach (var a in prefixArgs) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("supervise-upgrade");
        psi.ArgumentList.Add("--state");
        psi.ArgumentList.Add(scratch.Paths.State);
        psi.ArgumentList.Add("--data");
        psi.ArgumentList.Add(scratch.Paths.Data);
        psi.ArgumentList.Add("--tx");
        psi.ArgumentList.Add(txId);
        psi.ArgumentList.Add("--apps");
        psi.ArgumentList.Add(scratch.Paths.Apps);
        psi.ArgumentList.Add("--logs");
        psi.ArgumentList.Add(scratch.Paths.Logs);
        psi.ArgumentList.Add("--cache");
        psi.ArgumentList.Add(scratch.Paths.Cache);
        psi.Environment["MINNEX_DISABLE_TRAY"] = "1";

        using var proc = Process.Start(psi)!;
        scratch.TrackProcess(proc);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        await proc.WaitForExitAsync(cts.Token);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    static async Task<int> WaitForAppRecordPidAsync(string appsDir, string expectedVersion, int? excludedPid = null, int timeoutMs = 10_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var probe = await NodeUpgradeSupervisor.ProbeNodeStatusAsync(
                appsDir,
                excludedPid is { } ex ? new HashSet<int> { ex } : new HashSet<int>(),
                CancellationToken.None);
            if (probe.Healthy && probe.Pid is { } pid && string.Equals(probe.StatusVersion, expectedVersion, StringComparison.Ordinal))
                return pid;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Timed out waiting for apps/node.json to report healthy version {expectedVersion}.");
    }

    static void WriteActiveSecurityPause(string stateDir, string requiredVersion, string advisoryId)
    {
        var path = Path.Combine(stateDir, NodeUpdateService.StateFileName);
        var obj = new JsonObject
        {
            ["format"] = NodeUpdateService.StateFormatId,
            ["lastFeedSequence"] = 1,
            ["lastRevocationSequence"] = 1,
            ["lastTimestampSequence"] = 1,
            ["cachedRevokedKeyIds"] = new JsonArray(),
            ["rolledBackVersions"] = new JsonObject(),
            ["activeSecurityPause"] = new JsonObject
            {
                ["requiredVersion"] = requiredVersion,
                ["advisoryId"] = advisoryId,
                ["scope"] = "node",
                ["detectedAt"] = "2027-02-01T12:00:00Z",
            },
        };
        File.WriteAllText(path, obj.ToJsonString(NodeJson.Indented) + "\n");
    }

    // =========================================================================
    // SCENARIO 1: Replacement binary crashes / exits non-zero on startup
    // =========================================================================
    [Fact]
    public async Task Scenario1_crashing_replacement_triggers_binary_and_data_rollback_preserves_security_pause_and_restores_old_version()
    {
        await using var scratch = new MultiProcScratch();
        var settings = NodeSettings.Load(scratch.Paths.Data) with { IdleTimeoutSeconds = 333 };
        settings.Save(scratch.Paths.Data);
        var preSettingsText = File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName));

        // Seed persisted active security pause BEFORE upgrade; it MUST survive rollback!
        WriteActiveSecurityPause(scratch.Paths.State, "0.9.4", "MINNEX-SA-2027-001");

        // Pre-update snapshot of paths.Data.
        var snap = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(scratch.Paths, "0.9.1", "0.9.4");

        // Install v0.9.1 in InstallDir and crashing v0.9.4 in StagedDir.
        InstallMockNodeBinary(scratch.InstallDir, BuildHealthyServerWorkerJs("0.9.1", scratch.Paths.State));
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");

        InstallMockNodeBinary(scratch.StagedDir, "console.error('simulated startup crash'); process.exit(42);\n");
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.4");

        // Launch real old v0.9.1 process that exits cleanly after 300ms.
        var oldProc = StartMockNodeFromDir(scratch.InstallDir, scratch.Paths);
        scratch.TrackProcess(oldProc);
        var oldServerPid = await WaitForAppRecordPidAsync(scratch.Paths.Apps, "0.9.1");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx1",
            FromVersion: "0.9.1",
            TargetVersion: "0.9.4",
            OldPid: oldServerPid,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: snap.SnapshotDir,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 10,
            MigrationEstimatedSeconds: 0,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            FromSchemaVersion: 1,
            SupervisorDir: scratch.SupervisorDir));

        // Terminate old v0.9.1 process asynchronously after 250ms so supervisor observes exit.
        _ = Task.Run(async () =>
        {
            await Task.Delay(250);
            try { oldProc.Kill(entireProcessTree: true); } catch { }
        });

        // Execute REAL external `minnex-node supervise-upgrade` process!
        var (exitCode, _, stderr) = await RunExternalSupervisorCliAsync(scratch, "tx1");
        Assert.True(exitCode != 0, $"Expected rollback exit code != 0, got 0. stderr: {stderr}");

        // 1. Journal records rolled_back.
        var finalJournal = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(finalJournal);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, finalJournal!.Phase);

        // 2. Binary directory restored back to 0.9.1 and data intact!
        Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal(preSettingsText, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));

        // 3. RolledBackVersions["0.9.4"] recorded AND ActiveSecurityPause preserved in node-updates.json!
        var updState = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Paths.State, NodeUpdateService.StateFileName)))!.AsObject();
        Assert.NotNull(updState["rolledBackVersions"]?["0.9.4"]);
        Assert.Equal("0.9.4", updState["activeSecurityPause"]?["requiredVersion"]?.GetValue<string>());
        Assert.Equal("MINNEX-SA-2027-001", updState["activeSecurityPause"]?["advisoryId"]?.GetValue<string>());

        // 4. Restored 0.9.1 process is alive (new PID != oldPid) and answering authenticated /v1/status!
        var restoredProbe = await NodeUpgradeSupervisor.ProbeNodeStatusAsync(
            scratch.Paths.Apps,
            new HashSet<int> { oldServerPid },
            CancellationToken.None);
        Assert.True(restoredProbe.Healthy, $"Restored 0.9.1 should be healthy. stderr: {stderr}");
        Assert.Equal("0.9.1", restoredProbe.StatusVersion);
        Assert.NotEqual(oldServerPid, restoredProbe.Pid);
    }

    // =========================================================================
    // SCENARIO 2: Old process still alive answering /health & /v1/status for several seconds
    // =========================================================================
    [Fact]
    public async Task Scenario2_supervisor_waits_for_lingering_old_process_and_verifies_new_pid_and_target_version()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);

        // Old v0.9.1 stays alive and answers /health + /v1/status for 2.2 seconds before exiting!
        InstallMockNodeBinary(scratch.InstallDir, BuildHealthyServerWorkerJs("0.9.1", scratch.Paths.State, autoExitAfterMs: 2200));
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");

        // New v0.9.4 starts up cleanly and serves version 0.9.4 on a new PID!
        InstallMockNodeBinary(scratch.StagedDir, BuildHealthyServerWorkerJs("0.9.4", scratch.Paths.State));
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.4");

        var oldProc = StartMockNodeFromDir(scratch.InstallDir, scratch.Paths);
        scratch.TrackProcess(oldProc);
        var oldServerPid = await WaitForAppRecordPidAsync(scratch.Paths.Apps, "0.9.1");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx1",
            FromVersion: "0.9.1",
            TargetVersion: "0.9.4",
            OldPid: oldServerPid,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 12,
            MigrationEstimatedSeconds: 0,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            SupervisorDir: scratch.SupervisorDir));

        var sw = Stopwatch.StartNew();
        var (exitCode, _, stderr) = await RunExternalSupervisorCliAsync(scratch, "tx1");
        sw.Stop();

        Assert.True(exitCode == 0, $"Supervisor should commit cleanly (exit 0), got {exitCode}. stderr: {stderr}");
        // Must have waited for old process exit (~2.2s) rather than prematurely accepting old process's /v1/status!
        Assert.True(sw.ElapsedMilliseconds >= 1500, $"Supervisor finished too fast ({sw.ElapsedMilliseconds} ms); did it wait for oldPid?");

        var finalJournal = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(finalJournal);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseCommitted, finalJournal!.Phase);
        Assert.NotNull(finalJournal.NewPid);
        Assert.NotEqual(oldServerPid, finalJournal.NewPid);

        Assert.Equal("0.9.4", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.PrevDir, "version.txt")));

        var liveProbe = await NodeUpgradeSupervisor.ProbeNodeStatusAsync(
            scratch.Paths.Apps,
            new HashSet<int> { oldServerPid },
            CancellationToken.None);
        Assert.True(liveProbe.Healthy);
        Assert.Equal("0.9.4", liveProbe.StatusVersion);
        Assert.NotEqual(oldServerPid, liveProbe.Pid);
    }

    // =========================================================================
    // SCENARIO 3: Slow valid migration exceeding base startup timeout while updating migration-journal.json
    // =========================================================================
    [Fact]
    public async Task Scenario3_slow_valid_migration_updating_migration_journal_extends_deadline_and_commits()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);

        InstallMockNodeBinary(scratch.InstallDir, BuildHealthyServerWorkerJs("0.9.1", scratch.Paths.State));
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");

        // Staged v0.9.5 simulates a slow 5.5-second valid migration exceeding the 3-second baseStartupTimeoutSeconds,
        // advancing migration-journal.json updatedAt across phases before binding /v1/status!
        var stateLit = JsonSerializer.Serialize(scratch.Paths.State);
        var slowMigratingPreCheck = $$"""
            const jFile = path.join({{stateLit}}, 'migration-journal.json');
            const phases = ['snapshotting', 'snapshot_ready', 'migrating', 'migrating', 'migrating', 'verifying'];
            const startedIso = new Date().toISOString();
            function writeMig(phase) {
              const doc = {
                format: 'minnex.migration-journal/1',
                app: 'node',
                phase,
                fromVersion: '0.9.1',
                toVersion: '0.9.5',
                fromSchemaVersions: { dataSchemaVersion: 1 },
                toSchemaVersions: { dataSchemaVersion: 2 },
                snapshotDir: 'pre-v0.9.1-to-v0.9.5-20270201T120000Z',
                startedAt: startedIso,
                updatedAt: new Date().toISOString(),
                bootFailureCount: 0,
              };
              const tmp = jFile + `.${process.pid}.tmp`;
              fs.writeFileSync(tmp, JSON.stringify(doc, null, 2) + '\n', 'utf8');
              fs.renameSync(tmp, jFile);
            }
            for (const p of phases) {
              writeMig(p);
              await new Promise(r => setTimeout(r, 900));
            }
            writeMig('committed');
            """;

        InstallMockNodeBinary(scratch.StagedDir, BuildHealthyServerWorkerJs("0.9.5", scratch.Paths.State, assertBeforeListenJs: slowMigratingPreCheck));
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.5");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx1",
            FromVersion: "0.9.1",
            TargetVersion: "0.9.5",
            OldPid: 0, // already exited
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 3, // strictly shorter than the 5.4s migration!
            MigrationEstimatedSeconds: 10,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            SupervisorDir: scratch.SupervisorDir));

        var sw = Stopwatch.StartNew();
        var (exitCode, _, stderr) = await RunExternalSupervisorCliAsync(scratch, "tx1");
        sw.Stop();

        Assert.True(exitCode == 0, $"Slow valid migration should extend deadline and commit! stderr: {stderr}");
        Assert.True(sw.ElapsedMilliseconds >= 4500, $"Expected migration duration >= 4.5s, got {sw.ElapsedMilliseconds}ms");

        var finalJournal = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(finalJournal);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseCommitted, finalJournal!.Phase);

        var liveProbe = await NodeUpgradeSupervisor.ProbeNodeStatusAsync(scratch.Paths.Apps, new HashSet<int>(), CancellationToken.None);
        Assert.True(liveProbe.Healthy);
        Assert.Equal("0.9.5", liveProbe.StatusVersion);
    }

    // =========================================================================
    // SCENARIO 4: Replacement migration corrupts & adds files in paths.Data then fails
    //             -> supervisor recovers BOTH prevDir binary AND whole-state paths.Data BEFORE work!
    // =========================================================================
    [Fact]
    public async Task Scenario4_corrupting_migration_triggers_coordinated_binary_and_whole_state_data_recovery_before_relaunch()
    {
        await using var scratch = new MultiProcScratch();
        var settings = NodeSettings.Load(scratch.Paths.Data) with { IdleTimeoutSeconds = 777 };
        settings.Save(scratch.Paths.Data);
        var origSettingsJson = File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName));
        var origUserRestoringPath = Path.Combine(scratch.Paths.Data, "personal.restoring");
        File.WriteAllText(origUserRestoringPath, "preserve-me\n");

        var customContract = new StorageContract
        {
            App = "node",
            DataSchemaVersion = 1,
            SqliteDatabases = [],
            NoteFormatVersion = 0,
            BackupGlobs = ["settings.json", "acceptances.json", "*.json", "*.restoring", "v2-index/**"],
            ExcludeGlobs = [".backups/**"],
        };
        NodeMigrationHook.WriteSchemaState(scratch.Paths.State, 1, "0.9.1", DateTimeOffset.UtcNow, fsOps: null);

        // Pre-update snapshot captures settings.json + personal.restoring + embedded StorageContract!
        var snap = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(
            scratch.Paths, "0.9.1", "0.9.5", contract: customContract);

        // Restored v0.9.1 worker ASSERTS BEFORE listening that settings.json is intact v1,
        // extra v2 files are GONE, personal.restoring is intact, and storage-schema.json was reset to 1!
        var stateLit = JsonSerializer.Serialize(scratch.Paths.State);
        var expectedSettingsLit = JsonSerializer.Serialize(origSettingsJson);
        var v1DataGuardJs = $$"""
            const settingsOnDisk = fs.readFileSync(path.join(DATA_DIR, 'settings.json'), 'utf8');
            if (settingsOnDisk !== {{expectedSettingsLit}}) {
              console.error('settings.json was NOT restored before launching v0.9.1!');
              process.exit(91);
            }
            if (fs.existsSync(path.join(DATA_DIR, 'v2-index'))) {
              console.error('extra migration directory v2-index was NOT removed before launching v0.9.1!');
              process.exit(92);
            }
            if (fs.existsSync(path.join(DATA_DIR, 'extra-v2.json'))) {
              console.error('extra-v2.json was NOT removed before launching v0.9.1!');
              process.exit(93);
            }
            if (fs.readFileSync(path.join(DATA_DIR, 'personal.restoring'), 'utf8') !== 'preserve-me\n') {
              console.error('personal.restoring was damaged!');
              process.exit(94);
            }
            const schemaDoc = JSON.parse(fs.readFileSync(path.join({{stateLit}}, 'storage-schema.json'), 'utf8'));
            if (schemaDoc.dataSchemaVersion !== 1) {
              console.error('storage-schema.json was NOT reset to 1 before launching v0.9.1!');
              process.exit(95);
            }
            """;

        InstallMockNodeBinary(scratch.InstallDir, BuildHealthyServerWorkerJs("0.9.1", scratch.Paths.State, assertBeforeListenJs: v1DataGuardJs));
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");

        // Broken v0.9.5 worker corrupts settings.json, creates extra managed files/subdirs, bumps storage-schema.json to 2, and crashes!
        var corruptingV2Js = $$"""
            import fs from 'node:fs';
            import path from 'node:path';
            const dataDir = process.env.MINNEX_NODE_HOME;
            fs.writeFileSync(path.join(dataDir, 'settings.json'), '{"corrupted_by_v2": true}\n', 'utf8');
            fs.writeFileSync(path.join(dataDir, 'extra-v2.json'), '{"extra": true}\n', 'utf8');
            fs.mkdirSync(path.join(dataDir, 'v2-index'), { recursive: true });
            fs.writeFileSync(path.join(dataDir, 'v2-index', 'shard.json'), '{"shard": 1}\n', 'utf8');
            fs.writeFileSync(path.join({{stateLit}}, 'storage-schema.json'), JSON.stringify({
              format: 'minnex.node.storage-schema/1',
              app: 'node',
              dataSchemaVersion: 2,
              appVersion: '0.9.5',
              updatedAt: new Date().toISOString(),
            }, null, 2) + '\n', 'utf8');
            process.exit(17);
            """;
        InstallMockNodeBinary(scratch.StagedDir, corruptingV2Js);
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.5");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx1",
            FromVersion: "0.9.1",
            TargetVersion: "0.9.5",
            OldPid: 0,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: snap.SnapshotDir,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 10,
            MigrationEstimatedSeconds: 5,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            FromSchemaVersion: 1,
            SupervisorDir: scratch.SupervisorDir));

        var (exitCode, _, stderr) = await RunExternalSupervisorCliAsync(scratch, "tx1");
        Assert.True(exitCode != 0, $"Expected rollback exit code != 0, stderr: {stderr}");

        // 1. Both binary AND data were recovered BEFORE v0.9.1 started (proven by v1DataGuardJs passing!).
        Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal(origSettingsJson, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));
        Assert.Equal("preserve-me\n", File.ReadAllText(origUserRestoringPath));
        Assert.False(File.Exists(Path.Combine(scratch.Paths.Data, "extra-v2.json")));
        Assert.False(Directory.Exists(Path.Combine(scratch.Paths.Data, "v2-index")));

        // 2. storage-schema.json was reset to schema 1 and migration-journal.json marked rolled_back!
        var schemaJson = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Paths.State, NodeMigrationHook.SchemaStateFileName)))!.AsObject();
        Assert.Equal(1, schemaJson["dataSchemaVersion"]!.GetValue<int>());
        var migJournal = MigrationJournal.Read(MigrationSnapshot.JournalPath(scratch.Paths.State));
        Assert.NotNull(migJournal);
        Assert.Equal(MigrationPhase.RolledBack, migJournal!.Phase);

        // 3. Restored v0.9.1 process is healthy and serving /v1/status!
        var restoredProbe = await NodeUpgradeSupervisor.ProbeNodeStatusAsync(scratch.Paths.Apps, new HashSet<int>(), CancellationToken.None);
        Assert.True(restoredProbe.Healthy, $"Restored v0.9.1 should pass data guard and serve /v1/status! stderr: {stderr}");
        Assert.Equal("0.9.1", restoredProbe.StatusVersion);
    }

    // =========================================================================
    // SCENARIO 5: Boot-time convergence after mid-rename supervisor crash
    // =========================================================================
    [Fact]
    public async Task Boot_convergence_recovers_interrupted_mid_rename_upgrade_when_supervisor_pid_is_dead()
    {
        await using var scratch = new MultiProcScratch();
        WriteActiveSecurityPause(scratch.Paths.State, "0.9.4", "MINNEX-SA-2027-001");

        // Simulate hard power loss right between Move(installDir, prevDir) and Move(stagedDir, installDir):
        // PrevDir has 0.9.1, StagedDir has 0.9.4, InstallDir does not exist, supervisorPid is dead!
        Directory.Move(scratch.InstallDir, scratch.PrevDir);
        File.WriteAllText(Path.Combine(scratch.PrevDir, "version.txt"), "0.9.1");
        Directory.CreateDirectory(scratch.StagedDir);
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.4");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-crash",
            FromVersion: "0.9.1",
            TargetVersion: "0.9.4",
            OldPid: 999999,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseSwappingStagedToInstall,
            BaseStartupTimeoutSeconds: 15,
            MigrationEstimatedSeconds: 0,
            StartedAt: now.AddMinutes(-1),
            UpdatedAt: now.AddMinutes(-1),
            SupervisorPid: 999999));

        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(scratch.Paths, "0.9.1");

        Assert.True(Directory.Exists(scratch.InstallDir));
        Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.False(Directory.Exists(scratch.StagedDir));

        var converged = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(converged);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, converged!.Phase);

        var updState = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Paths.State, NodeUpdateService.StateFileName)))!.AsObject();
        Assert.NotNull(updState["rolledBackVersions"]?["0.9.4"]);
        Assert.Equal("0.9.4", updState["activeSecurityPause"]?["requiredVersion"]?.GetValue<string>());
    }

    [Fact]
    public void Production_supervisor_runtime_stages_cleanly_outside_installDir_and_executes_cli()
    {
        var tempRoot = Directory.CreateTempSubdirectory("mxn-stage-sup-").FullName;
        try
        {
            var supDir = Path.Combine(tempRoot, "state", "upgrade-supervisor-tx99");
            var (launchFile, prefixArgs) = NodeUpgradeSupervisor.StageSupervisorRuntime(supDir);
            Assert.True(Directory.Exists(supDir));
            Assert.True(File.Exists(launchFile) || prefixArgs.Count > 0);
            if (prefixArgs.Count > 0)
            {
                Assert.StartsWith(supDir, prefixArgs[0], StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(prefixArgs[0]));
            }
            else
            {
                Assert.StartsWith(supDir, launchFile, StringComparison.OrdinalIgnoreCase);
            }

            // Prove the staged supervisor binary runs `supervise-upgrade --help` cleanly outside AppContext.BaseDirectory!
            var psi = new ProcessStartInfo(launchFile)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = supDir,
            };
            foreach (var a in prefixArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("supervise-upgrade");
            psi.ArgumentList.Add("--help");
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            Assert.True(proc.WaitForExit(15_000));
            Assert.Equal(0, proc.ExitCode);
            Assert.Contains("supervise-upgrade", stdout, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // REGRESSION: Finding 3a — PhaseRollingBack boot convergence with broken installDir present
    // =========================================================================
    [Fact]
    public async Task Boot_convergence_in_PhaseRollingBack_replaces_broken_installDir_with_prevDir_and_restores_data()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);
        var origSettings = File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName));

        var snap = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(scratch.Paths, "0.9.7", "0.9.8");
        File.WriteAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName), "{\"broken\":true}\n");
        File.WriteAllText(Path.Combine(scratch.Paths.Data, "leaked-by-098.dat"), "junk");

        // Supervisor crashed in PhaseRollingBack BEFORE moving broken 0.9.8 out of installDir!
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.8-BROKEN");
        Directory.CreateDirectory(scratch.PrevDir);
        File.WriteAllText(Path.Combine(scratch.PrevDir, "version.txt"), "0.9.7");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-rb-crash",
            FromVersion: "0.9.7",
            TargetVersion: "0.9.8",
            OldPid: 999998,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: snap.SnapshotDir,
            Phase: PendingNodeUpgradeJournal.PhaseRollingBack,
            BaseStartupTimeoutSeconds: 15,
            MigrationEstimatedSeconds: 0,
            StartedAt: now.AddMinutes(-1),
            UpdatedAt: now.AddMinutes(-1),
            SupervisorPid: 999999,
            FromSchemaVersion: 1));

        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(scratch.Paths, "0.9.7");

        Assert.Equal("0.9.7", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.False(Directory.Exists(scratch.PrevDir));
        Assert.False(Directory.Exists(scratch.InstallDir + ".failed"));
        Assert.Equal(origSettings, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));
        Assert.False(File.Exists(Path.Combine(scratch.Paths.Data, "leaked-by-098.dat")));

        var converged = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(converged);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, converged!.Phase);
    }

    // =========================================================================
    // REGRESSION: Finding 3b — Re-running supervisor in PhaseRollingBack never re-executes broken binary
    // =========================================================================
    [Fact]
    public async Task Supervisor_RunAsync_from_PhaseRollingBack_resumes_rollback_without_reexecuting_broken_binary()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);

        var sentinelPath = Path.Combine(scratch.Root, "broken-098-executed.txt");
        var sentinelLit = JsonSerializer.Serialize(sentinelPath);
        var broken098Js = $$"""
            const fs = require('fs');
            fs.writeFileSync({{sentinelLit}}, 'RE-EXECUTED!', 'utf8');
            process.exit(42);
            """;

        // Broken 0.9.8 still occupies installDir; healthy 0.9.7 is in prevDir.
        InstallMockNodeBinary(scratch.InstallDir, broken098Js);
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.8-BROKEN");
        Directory.CreateDirectory(scratch.PrevDir);
        InstallMockNodeBinary(scratch.PrevDir, BuildHealthyServerWorkerJs("0.9.7", scratch.Paths.State));
        File.WriteAllText(Path.Combine(scratch.PrevDir, "version.txt"), "0.9.7");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-rb-resume",
            FromVersion: "0.9.7",
            TargetVersion: "0.9.8",
            OldPid: 0,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseRollingBack,
            BaseStartupTimeoutSeconds: 10,
            MigrationEstimatedSeconds: 0,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            FailureReason: "Prior supervisor crashed mid-rollback."));

        var result = await NodeUpgradeSupervisor.RunAsync(
            scratch.Paths.State,
            scratch.Paths.Data,
            "tx-rb-resume",
            appsDir: scratch.Paths.Apps,
            logsDir: scratch.Paths.Logs,
            cacheDir: scratch.Paths.Cache);

        Assert.False(File.Exists(sentinelPath), "Resuming PhaseRollingBack must NEVER re-execute broken 0.9.8!");
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, result.Outcome);
        Assert.Equal("0.9.7", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal("0.9.7", result.VerifiedVersion);
        Assert.NotNull(result.VerifiedPid);
    }

    // =========================================================================
    // REGRESSION: Finding 3c — Deferred commit in PhaseVerifying until migration & Kestrel succeed
    // =========================================================================
    [Fact]
    public async Task Boot_convergence_in_PhaseVerifying_defers_commit_and_rolls_back_binary_and_data_on_failure()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);
        var origSettings = File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName));
        var snap = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(scratch.Paths, "0.9.7", "0.9.8");

        void SeedInterruptedVerifying()
        {
            if (Directory.Exists(scratch.InstallDir)) Directory.Delete(scratch.InstallDir, recursive: true);
            if (Directory.Exists(scratch.PrevDir)) Directory.Delete(scratch.PrevDir, recursive: true);
            Directory.CreateDirectory(scratch.InstallDir);
            Directory.CreateDirectory(scratch.PrevDir);
            File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.8");
            File.WriteAllText(Path.Combine(scratch.PrevDir, "version.txt"), "0.9.7");
            File.WriteAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName), "{\"mutated\":true}\n");
            var now = DateTimeOffset.UtcNow;
            PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
                Format: PendingNodeUpgradeJournal.FormatId,
                TransactionId: "tx-verify-crash",
                FromVersion: "0.9.7",
                TargetVersion: "0.9.8",
                OldPid: 999998,
                InstallDir: scratch.InstallDir,
                PrevDir: scratch.PrevDir,
                StagedDir: scratch.StagedDir,
                MigrationSnapshotDir: snap.SnapshotDir,
                Phase: PendingNodeUpgradeJournal.PhaseVerifying,
                BaseStartupTimeoutSeconds: 15,
                MigrationEstimatedSeconds: 0,
                StartedAt: now.AddMinutes(-1),
                UpdatedAt: now.AddMinutes(-1),
                SupervisorPid: 999999,
                FromSchemaVersion: 1));
        }

        // Branch 1: Target version boots with dead supervisor -> Converge does NOT commit prematurely;
        // startup failure rolls back BOTH binary AND data!
        SeedInterruptedVerifying();
        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(scratch.Paths, "0.9.8");
        var beforeMigration = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseVerifying, beforeMigration!.Phase);

        await NodeUpgradeSupervisor.RollbackInterruptedUpgradeOnBootFailureAsync(
            scratch.Paths, "0.9.8", "Startup migration failed.");
        Assert.Equal("0.9.7", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal(origSettings, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, PendingNodeUpgradeJournal.Read(scratch.Paths.State)!.Phase);

        // Branch 2: Target version boots and completes migration + Kestrel -> CommitPendingUpgradeAfterHealthyBoot commits!
        SeedInterruptedVerifying();
        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(scratch.Paths, "0.9.8");
        Assert.Equal(PendingNodeUpgradeJournal.PhaseVerifying, PendingNodeUpgradeJournal.Read(scratch.Paths.State)!.Phase);
        NodeUpgradeSupervisor.CommitPendingUpgradeAfterHealthyBoot(scratch.Paths, "0.9.8");
        Assert.Equal(PendingNodeUpgradeJournal.PhaseCommitted, PendingNodeUpgradeJournal.Read(scratch.Paths.State)!.Phase);

        // Branch 3: Non-target version (0.9.7) boots while PhaseVerifying still has 0.9.8 in installDir ->
        // replaces installDir with prevDir AND restores data!
        SeedInterruptedVerifying();
        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(scratch.Paths, "0.9.7");
        Assert.Equal("0.9.7", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal(origSettings, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, PendingNodeUpgradeJournal.Read(scratch.Paths.State)!.Phase);
    }

    // =========================================================================
    // REGRESSION: Finding 2 — Full 0.9.7 -> 0.9.8 rollback -> immediate 0.9.9 upgrade succeeds
    // =========================================================================
    [Fact]
    public async Task Full_lifecycle_0_9_7_to_0_9_8_rollback_then_immediate_0_9_9_upgrade_commits_cleanly()
    {
        await using var scratch = new MultiProcScratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);
        var snap098 = await NodeMigrationHook.CreatePreUpdateSnapshotAsync(scratch.Paths, "0.9.7", "0.9.8");

        InstallMockNodeBinary(scratch.InstallDir, BuildHealthyServerWorkerJs("0.9.7", scratch.Paths.State));
        File.WriteAllText(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.7");
        InstallMockNodeBinary(scratch.StagedDir, "process.exit(1);\n");
        File.WriteAllText(Path.Combine(scratch.StagedDir, "version.txt"), "0.9.8");

        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-098",
            FromVersion: "0.9.7",
            TargetVersion: "0.9.8",
            OldPid: 0,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: snap098.SnapshotDir,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 8,
            MigrationEstimatedSeconds: 0,
            StartedAt: now,
            UpdatedAt: now,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache,
            FromSchemaVersion: 1));

        var rbResult = await NodeUpgradeSupervisor.RunAsync(
            scratch.Paths.State, scratch.Paths.Data, "tx-098",
            appsDir: scratch.Paths.Apps, logsDir: scratch.Paths.Logs, cacheDir: scratch.Paths.Cache);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseRolledBack, rbResult.Outcome);
        Assert.Equal("0.9.7", rbResult.VerifiedVersion);
        Assert.NotNull(rbResult.VerifiedPid);

        // migration-journal.json now has Phase=RolledBack, ToVersion="0.9.8", StartedAt within <2s!
        var migAfter098 = MigrationJournal.Read(MigrationSnapshot.JournalPath(scratch.Paths.State));
        Assert.NotNull(migAfter098);
        Assert.Equal(MigrationPhase.RolledBack, migAfter098!.Phase);
        Assert.Equal("0.9.8", migAfter098.ToVersion);

        // Stop restored 0.9.7 cleanly, then immediately upgrade 0.9.7 -> 0.9.9 WITHOUT manually deleting migration-journal.json!
        try { Process.GetProcessById(rbResult.VerifiedPid!.Value).Kill(entireProcessTree: true); } catch { }
        var staged099 = scratch.InstallDir + ".staging-tx099";
        InstallMockNodeBinary(staged099, BuildHealthyServerWorkerJs("0.9.9", scratch.Paths.State));
        File.WriteAllText(Path.Combine(staged099, "version.txt"), "0.9.9");

        var now2 = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-099",
            FromVersion: "0.9.7",
            TargetVersion: "0.9.9",
            OldPid: rbResult.VerifiedPid!.Value,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: staged099,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 10,
            MigrationEstimatedSeconds: 0,
            StartedAt: now2,
            UpdatedAt: now2,
            AppsDir: scratch.Paths.Apps,
            DataDir: scratch.Paths.Data,
            LogsDir: scratch.Paths.Logs,
            CacheDir: scratch.Paths.Cache));

        var ok099 = await NodeUpgradeSupervisor.RunAsync(
            scratch.Paths.State, scratch.Paths.Data, "tx-099",
            appsDir: scratch.Paths.Apps, logsDir: scratch.Paths.Logs, cacheDir: scratch.Paths.Cache);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseCommitted, ok099.Outcome);
        Assert.Equal("0.9.9", ok099.VerifiedVersion);
        Assert.Equal("0.9.9", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
    }

    // =========================================================================
    // REGRESSION: Finding 5 — PendingNodeUpgradeJournal.Read retries transient lock/sharing violations
    // =========================================================================
    [Fact]
    public async Task PendingNodeUpgradeJournal_Read_retries_transient_exclusive_lock_cleanly()
    {
        await using var scratch = new MultiProcScratch();
        var now = DateTimeOffset.UtcNow;
        PendingNodeUpgradeJournal.Write(scratch.Paths.State, new PendingNodeUpgradeJournal(
            Format: PendingNodeUpgradeJournal.FormatId,
            TransactionId: "tx-retry",
            FromVersion: "0.9.7",
            TargetVersion: "0.9.8",
            OldPid: 1,
            InstallDir: scratch.InstallDir,
            PrevDir: scratch.PrevDir,
            StagedDir: scratch.StagedDir,
            MigrationSnapshotDir: null,
            Phase: PendingNodeUpgradeJournal.PhaseStaged,
            BaseStartupTimeoutSeconds: 15,
            MigrationEstimatedSeconds: 0,
            StartedAt: now,
            UpdatedAt: now));

        var path = PendingNodeUpgradeJournal.PathIn(scratch.Paths.State);
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(30);
            exclusive.Dispose();
        });

        var read = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        await releaseTask;

        Assert.NotNull(read);
        Assert.Equal("tx-retry", read!.TransactionId);
    }
}
