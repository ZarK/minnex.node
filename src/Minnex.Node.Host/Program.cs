using Microsoft.AspNetCore.Connections;
using Minnex.Node.Host;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Updates;
using Tjalve.Minnex.Storage;

// Apply platform TLS defaults (keeps UseNetworkFramework disabled on .NET 10 macOS; see TlsDefaults).
TlsDefaults.ConfigurePlatformTls();

// Exit codes as for the Minnex CLIs: 0 success, 1 failure, 2 usage error.
if (args.Length > 0 && args[0] == "open")
{
    return await OpenCommand.Run(args[1..]);
}
if (args.Length > 0 && args[0] == "packs")
{
    return await PacksCommand.Run(args[1..]);
}
if (args.Length > 0 && args[0] == "pair")
{
    return await PairCommand.Run(args[1..]);
}
if (args.Length > 0 && args[0] == "supervise-upgrade")
{
    return await NodeUpgradeSupervisor.RunCliAsync(args[1..]);
}
if (args.Length > 0 && args[0] == "serve")
{
    args = args[1..];
}

// AppKit needs the main thread, so on macOS the main thread runs the menu-bar loop and the Node runs on a worker thread.
if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("MINNEX_DISABLE_TRAY") != "1" && !args.Any(a => a is "--help" or "-h" or "--version"))
{
    var serveArgs = args;
    var exitCode = 0;
    var loopEnded = false;
    var worker = Task.Run(async () =>
    {
        try { exitCode = await ServeAsync(serveArgs); }
        finally
        {
            // A stop before the loop runs is lost, so the stop repeats until the loop has ended.
            while (!Volatile.Read(ref loopEnded))
            {
                Minnex.Node.Host.Tray.MacOs.MacOsMainLoop.Stop();
                await Task.Delay(100);
            }
        }
    });
    Minnex.Node.Host.Tray.MacOs.MacOsMainLoop.Run();
    Volatile.Write(ref loopEnded, true);
    worker.GetAwaiter().GetResult();
    return exitCode;
}

return await ServeAsync(args);

async Task<int> ServeAsync(string[] args)
{
    NodeOptions options;
    try
    {
        options = NodeOptions.Parse(args);
    }
    catch (ArgumentException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine(NodeOptions.Usage);
        return 2;
    }
    if (options.Help)
    {
        Console.WriteLine(NodeOptions.Usage);
        return 0;
    }
    if (options.Version)
    {
        Console.WriteLine(NodeHost.Version);
        return 0;
    }

    NodePaths paths;
    try
    {
        paths = NodePaths.Resolve(options.Data);
        paths.EnsureCreated();
    }
    catch (NodePathException e)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }

    using var instance = SingleInstanceLock.TryAcquire(paths.State, options.Socket);
    if (instance is null)
    {
        // ensureNode (W1.17) may start Node while one runs; that is not a failure.
        var record = Path.Combine(paths.Apps, $"{NodePaths.AppId}.json");
        var pid = AppRecordReader.RunningPid(record);
        Console.WriteLine(pid is { } p
            ? $"Minnex Node already runs for this user (process {p}). Clients find it through {record}."
            : $"Minnex Node already runs for this user. Clients find it through {record}.");
        return 0;
    }

    // Boot-time convergence if an earlier external upgrade supervisor was interrupted mid-rename
    // with no live supervisor PID.
    try
    {
        await NodeUpgradeSupervisor.ConvergeInterruptedUpgradeOnBootAsync(
            paths,
            NodeHost.Version,
            log: Console.Error.WriteLine);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or StorageContractException or MigrationSnapshotCorruptException)
    {
        Console.Error.WriteLine($"Minnex Node boot upgrade convergence failed: {e.Message}");
        return 1;
    }

    async Task TryRollbackInterruptedUpgradeAsync(string reason)
    {
        try
        {
            await NodeUpgradeSupervisor.RollbackInterruptedUpgradeOnBootFailureAsync(
                paths,
                NodeHost.Version,
                reason,
                log: Console.Error.WriteLine);
        }
        catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException or StorageContractException or MigrationSnapshotCorruptException)
        {
            Console.Error.WriteLine($"Minnex Node interrupted upgrade rollback failed: {rollbackEx.Message}");
        }
    }

    // Boot crash-recovery & guarded schema migration on ~/Minnex/Node (or MINNEX_HOME/Node)
    // before loading settings.json.
    try
    {
        var migration = await NodeMigrationHook.RunStartupMigrationHookAsync(
            paths,
            NodeHost.Version,
            log: Console.Error.WriteLine);
        if (migration.RecoveryOutcome == MigrationRecoveryOutcome.AutoFallbackPrev
            || (migration.RecoveryOutcome == MigrationRecoveryOutcome.RolledBack && !migration.IsRestoredPreviousVersion)
            || migration.MigrationOutcome is GuardedMigrationOutcome.RolledBack or GuardedMigrationOutcome.AutoFallbackPrev)
        {
            await TryRollbackInterruptedUpgradeAsync(
                $"Startup schema migration did not commit ({migration.MigrationOutcome?.ToString() ?? migration.RecoveryOutcome.ToString()}).");
            return 1;
        }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or StorageContractException or MigrationSnapshotCorruptException or MigrationInsufficientDiskSpaceException or MigrationLockBusyException)
    {
        Console.Error.WriteLine($"Minnex Node startup migration failed: {e.Message}");
        await TryRollbackInterruptedUpgradeAsync($"Startup schema migration failed: {e.Message}");
        return 1;
    }

    NodeSettings settings;
    try
    {
        settings = NodeSettings.Load(paths.Data);
    }
    catch (NodeSettingsException e)
    {
        Console.Error.WriteLine(e.Message);
        await TryRollbackInterruptedUpgradeAsync($"Startup settings load failed: {e.Message}");
        return 1;
    }
    options = options.WithSettings(settings);

    using var appStarter = new AppOnDemandStarter(paths.Apps);
    NodeLauncher.Started started;
    try
    {
        started = await NodeLauncher.StartAsync(
            () => NodeTransports.Create(options, paths),
            // A drain (POST /v1/drain) gives up the lock, so the newer copy that takes over can start.
            transport => NodeHost.Build(
                options,
                paths,
                transport,
                settings,
                releaseInstance: instance.Dispose,
                startAppOnDemand: appStarter.StartAsync),
            // A fixed name (--socket) or a Unix socket path gives the same address again.
            canRetry: OperatingSystem.IsWindows() && !options.DevLoopback && options.Socket is null,
            log: Console.Error.WriteLine);
    }
    catch (AddressInUseException e)
    {
        Console.Error.WriteLine($"Minnex Node cannot listen: {e.Message}");
        await TryRollbackInterruptedUpgradeAsync($"Minnex Node failed to start listener: {e.Message}");
        return 1;
    }
    catch (NodePathException e)
    {
        Console.Error.WriteLine($"Minnex Node cannot listen: {e.Message}");
        await TryRollbackInterruptedUpgradeAsync($"Minnex Node failed to start listener: {e.Message}");
        return 1;
    }
    var app = started.App;
    var run = app.Services.GetRequiredService<NodeHost.NodeRun>();
    if (run.Failed)
    {
        await TryRollbackInterruptedUpgradeAsync("Minnex Node failed to register running app record after Kestrel start.");
    }
    else
    {
        // Defer committing an interrupted swapped/verifying upgrade until AFTER migration,
        // settings load, and Kestrel listener startup all succeeded cleanly!
        NodeUpgradeSupervisor.CommitPendingUpgradeAfterHealthyBoot(
            paths,
            NodeHost.Version,
            log: Console.Error.WriteLine);
    }
    // Waits for the stop (idle exit, Ctrl+C, a failed record) and then stops the host, which sets running to null.
    await app.WaitForShutdownAsync();
    await app.DisposeAsync();
    return run.Failed ? 1 : 0;
}
