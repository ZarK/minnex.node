using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Packs;

/// <summary>The Node catalog: the pack manifests that ship with Minnex.Node.Runtime.</summary>
public static class PackCatalog
{
    public static IReadOnlyList<PackManifest> Embedded() =>
        ModelCatalog.EmbeddedPackIds.Select(ModelCatalog.Embedded).ToArray();
}

/// <summary>
/// <c>minnex-node packs</c> (packs contract, The minnex-node packs CLI). It works on the store directly, under the same
/// locks as Node, so it needs no running Node. Exit codes: 0 success, 1 failure, 2 usage error.
/// </summary>
public static class PacksCommand
{
    public const string Usage = """
        Usage: minnex-node packs <command> [options]

        Commands:
          list [--json]                     The packs, their versions and their state.
          install <id> [--version <v>]      Installs a pack from its publisher and shows the progress.
                                            An interrupted install continues where it stopped.
          accept <id> [--version <v>]       Shows the license text and records your acceptance.
                    [--yes]                 Accept without the question (you have read the text).
          remove <id>                       Removes every version that no registered app pins.
          prune [--dry-run] [--include-unused] [--json]
                                            Removes superseded model versions (and optionally unused packs).
          location [--json]                 Where the store is, and a warning when a sync client covers it.
          move <folder> [--yes]             Moves the store. Warns when a sync client covers the folder.

        Options for install and accept:
          --manifest <file>                 A minnex.pack/1 manifest for a pack that is not in the Node catalog.
          --from <folder>                   install: take the files from this folder instead of the pack's URLs.
          --data <dir>                      The data folder of Node (acceptances.json). Default ~/Minnex/Node.

        The store is MINNEX_PACKS_DIR, else the folder you moved it to, else %LOCALAPPDATA%\Minnex\Packs
        (Windows), ~/Library/Application Support/Minnex/Packs (macOS) or $XDG_DATA_HOME/minnex/packs (Linux).
        """;

    sealed record Options(string Command, string? Argument, string? Version, string? Manifest, string? Data, bool Json, bool Yes, string? From, bool DryRun, bool IncludeUnused);

    public static async Task<int> Run(IReadOnlyList<string> args, TextWriter? stdout = null, TextWriter? stderr = null, TextReader? stdin = null, bool? interactive = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        stdin ??= Console.In;
        var tty = interactive ?? (!Console.IsInputRedirected && !Console.IsOutputRedirected);
        Options options;
        try
        {
            options = Parse(args);
        }
        catch (ArgumentException e)
        {
            await stderr.WriteLineAsync(e.Message);
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        if (options.Command == "help")
        {
            await stdout.WriteLineAsync(Usage);
            return 0;
        }

        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            var paths = NodePaths.Resolve(options.Data);
            using var http = PackDownloader.CreateClient(NodeHost.Version);
            var store = new PackStore(paths.Data, PackCatalog.Embedded(), http);
            var manifest = options.Manifest is null ? null : ReadManifest(options.Manifest, options.Argument);
            return options.Command switch
            {
                "list" => await List(store, options, stdout),
                "install" => await Install(store, options, manifest, stdout, stderr, cancel.Token),
                "accept" => await Accept(store, options, manifest, stdout, stderr, stdin, tty, cancel.Token),
                "remove" => await Remove(store, options, stdout),
                "prune" => await Prune(store, options, stdout),
                "location" => await Location(store, options, stdout),
                "move" => await Move(store, options, stdout, stderr, stdin, tty, cancel.Token),
                _ => 2,
            };
        }
        catch (PackException e)
        {
            await stderr.WriteLineAsync($"minnex-node packs: {e.Message}");
            if (e.Hint is not null) await stderr.WriteLineAsync(e.Hint);
            return 1;
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("minnex-node packs: stopped. The next install continues where this one stopped.");
            return 1;
        }
        catch (Exception e) when (e is NodePathException or ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            await stderr.WriteLineAsync($"minnex-node packs: {e.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    static Options Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help") return new Options("help", null, null, null, null, false, false, null, false, false);
        var command = args[0];
        if (command is not ("list" or "install" or "accept" or "remove" or "prune" or "location" or "move"))
            throw new ArgumentException($"Unknown packs command: {command}");
        string? argument = null, version = null, manifest = null, data = null, from = null;
        bool json = false, yes = false, dryRun = false, includeUnused = false;
        for (var i = 1; i < args.Count; i++)
        {
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--yes": yes = true; break;
                case "--dry-run": dryRun = true; break;
                case "--include-unused": includeUnused = true; break;
                case "--version": version = Value(); break;
                case "--manifest": manifest = Value(); break;
                case "--from": from = Value(); break;
                case "--data": data = Value(); break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal) || argument is not null)
                        throw new ArgumentException($"Unknown argument: {args[i]}");
                    argument = args[i];
                    break;
            }
        }
        var needsArgument = command is "install" or "accept" or "remove" or "move";
        if (needsArgument && argument is null) throw new ArgumentException($"packs {command} needs {(command == "move" ? "a folder" : "a pack id")}.");
        if (!needsArgument && argument is not null) throw new ArgumentException($"Unknown argument: {argument}");
        if (manifest is not null && command is not ("install" or "accept")) throw new ArgumentException("--manifest is for install and accept.");
        if (from is not null && command != "install") throw new ArgumentException("--from is for install.");
        if ((dryRun || includeUnused) && command != "prune") throw new ArgumentException("--dry-run and --include-unused are for prune.");
        return new Options(command, argument, version, manifest, data, json, yes, from, dryRun, includeUnused);
    }

    static PackManifest ReadManifest(string file, string? id)
    {
        var manifest = PackManifest.Read(File.ReadAllBytes(file));
        if (manifest.Id != id) throw new ArgumentException($"The manifest {file} is for the pack {manifest.Id}, not {id}.");
        return manifest;
    }

    static async Task<int> List(PackStore store, Options options, TextWriter stdout)
    {
        var packs = store.List();
        if (options.Json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new PackEndpoints.PackList(packs), NodeJson.Indented));
            return 0;
        }
        await stdout.WriteLineAsync($"Pack store: {store.Root}");
        var rows = packs.Select(p => new[]
        {
            p.Id,
            p.State,
            p.Active ?? "-",
            LocationCheck.FormatBytes(p.Versions.FirstOrDefault(v => v.Version == (p.Active ?? p.Manifest.Version))?.Bytes ?? p.Manifest.TotalBytes),
            p.License.Spdx + (p.License.Acceptance == "required" ? " (accept first)" : ""),
        }).Prepend(["ID", "STATE", "ACTIVE", "SIZE", "LICENSE"]).ToArray();
        var widths = Enumerable.Range(0, 5).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var row in rows)
            await stdout.WriteLineAsync(string.Join("  ", row.Select((cell, c) => c == 4 ? cell : cell.PadRight(widths[c]))).TrimEnd());
        return 0;
    }

    static async Task<int> Install(PackStore store, Options options, PackManifest? manifest, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var id = options.Argument!;
        manifest = store.CheckInstall(id, options.Version, manifest);
        await stdout.WriteLineAsync($"Installing {id} {manifest.Version} ({LocationCheck.FormatBytes(manifest.TotalBytes)}, {manifest.Files.Count} files) from {manifest.Source.Publisher}, revision {manifest.Source.Revision}, into {store.Root}");
        var lastTenth = -1L;
        string? lastPhase = null;
        var printedResume = false;
        store.DownloadLog = line => stdout.WriteLine($"  {line}");
        var view = await store.Install(id, options.Version, progress =>
        {
            if (progress.ResumedAt > 0 && !printedResume && progress.Phase == "downloading")
            {
                printedResume = true;
                stdout.WriteLine($"  continuing an interrupted download: {LocationCheck.FormatBytes(progress.ResumedAt)} of {LocationCheck.FormatBytes(progress.BytesTotal)} are on disk already");
            }
            var tenth = progress.BytesTotal == 0 ? 10 : progress.BytesDone * 10 / progress.BytesTotal;
            if (progress.Phase == "downloading" && tenth != lastTenth)
            {
                lastTenth = tenth;
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  downloading {tenth * 10,3}%  {LocationCheck.FormatBytes(progress.BytesDone)} of {LocationCheck.FormatBytes(progress.BytesTotal)}{(progress.File is null ? "" : "  " + progress.File)}"));
            }
            else if (progress.Phase == "verifying")
            {
                stdout.WriteLine($"  checked SHA-256 of {progress.File}");
            }
            else if (progress.Phase != lastPhase && progress.Phase is "activating")
            {
                stdout.WriteLine("  activating");
            }
            lastPhase = progress.Phase;
        }, ct, manifest, from: options.From);
        await stdout.WriteLineAsync($"Installed {view.Id} {view.Active} in {view.Path}");
        return 0;
    }

    static async Task<int> Accept(PackStore store, Options options, PackManifest? manifest, TextWriter stdout, TextWriter stderr, TextReader stdin, bool tty, CancellationToken ct)
    {
        var id = options.Argument!;
        var (text, sha, chosen) = await store.LicenseText(id, options.Version, ct, manifest);
        await stdout.WriteLineAsync($"The license of {id} {chosen.Version}: {chosen.License.Spdx}, from {chosen.License.Url}");
        await stdout.WriteLineAsync(new string('-', 72));
        await stdout.WriteLineAsync(Encoding.UTF8.GetString(text).TrimEnd());
        await stdout.WriteLineAsync(new string('-', 72));
        await stdout.WriteLineAsync($"Text SHA-256: {sha}");
        if (!options.Yes)
        {
            if (!tty)
            {
                await stderr.WriteLineAsync("minnex-node packs: not accepted. Read the text above, then run this again with --yes to accept it.");
                return 1;
            }
            await stdout.WriteAsync("Do you accept this license? Type yes to accept: ");
            if (!string.Equals((await stdin.ReadLineAsync(ct))?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
            {
                await stdout.WriteLineAsync("Not accepted.");
                return 1;
            }
        }
        var entry = store.Accept(id, "node", chosen.Version, sha, chosen);
        await stdout.WriteLineAsync($"Accepted on {entry.AcceptedAt:yyyy-MM-ddTHH:mm:ssZ}; recorded in {store.Acceptances.FilePath}");
        return 0;
    }

    static async Task<int> Remove(PackStore store, Options options, TextWriter stdout)
    {
        var (removed, _) = store.Remove(options.Argument!);
        await stdout.WriteLineAsync(removed.Count == 0
            ? $"{options.Argument} has no installed version."
            : $"Removed {options.Argument}: {string.Join(", ", removed)}");
        return 0;
    }

    static async Task<int> Prune(PackStore store, Options options, TextWriter stdout)
    {
        var result = store.Prune(includeUnusedPacks: options.IncludeUnused, dryRun: options.DryRun);
        if (options.Json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(result, NodeJson.Indented));
            return 0;
        }

        var entries = options.DryRun
            ? (options.IncludeUnused
                ? result.SupersededVersions.Concat(result.UnusedPacks).ToArray()
                : result.SupersededVersions.ToArray())
            : result.Removed.ToArray();

        if (entries.Length == 0)
        {
            await stdout.WriteLineAsync("No superseded or unused model versions to remove.");
            if (!options.IncludeUnused && result.UnusedPacks.Count > 0)
            {
                var unusedBytes = result.UnusedPacks.Sum(e => e.Bytes);
                await stdout.WriteLineAsync($"Found {result.UnusedPacks.Count} unused pack(s) ({LocationCheck.FormatBytes(unusedBytes)}). Pass --include-unused to remove them.");
            }
            return 0;
        }

        var rows = entries.Select(e => new[]
        {
            e.Id,
            e.Version,
            e.Reason,
            LocationCheck.FormatBytes(e.Bytes),
        }).Prepend(["ID", "VERSION", "REASON", "SIZE"]).ToArray();
        var widths = Enumerable.Range(0, 4).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var row in rows)
            await stdout.WriteLineAsync(string.Join("  ", row.Select((cell, c) => c == 3 ? cell : cell.PadRight(widths[c]))).TrimEnd());

        var totalBytes = entries.Sum(e => e.Bytes);
        await stdout.WriteLineAsync(options.DryRun
            ? $"Dry run: would reclaim {LocationCheck.FormatBytes(totalBytes)} from {entries.Length} model {(entries.Length == 1 ? "version" : "versions")}."
            : $"Reclaimed {LocationCheck.FormatBytes(result.ReclaimedBytes)} from {result.Removed.Count} model {(result.Removed.Count == 1 ? "version" : "versions")}.");
        return 0;
    }

    static async Task<int> Location(PackStore store, Options options, TextWriter stdout)
    {
        var location = store.Location();
        if (options.Json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(location, NodeJson.Indented));
            return 0;
        }
        var source = location.Source switch
        {
            "variable" => "set by MINNEX_PACKS_DIR",
            "locations" => $"moved here (locations.json: {PackStoreRoot.LocationsFile()})",
            _ => "the default folder",
        };
        await stdout.WriteLineAsync($"Pack store: {location.Path} ({source}; {location.Kind} folder)");
        if (location.Warning is not null) await stdout.WriteLineAsync($"Warning: {location.Warning.Text}");
        return 0;
    }

    static async Task<int> Move(PackStore store, Options options, TextWriter stdout, TextWriter stderr, TextReader stdin, bool tty, CancellationToken ct)
    {
        var check = store.CheckMove(options.Argument!);
        await stdout.WriteLineAsync($"Moving the pack store ({LocationCheck.FormatBytes(check.Bytes)}) from {check.From} to {check.To}");
        if (check.Warning is not null)
        {
            await stdout.WriteLineAsync($"Warning: {check.Warning.Text}");
            if (!options.Yes)
            {
                if (!tty)
                {
                    await stderr.WriteLineAsync("minnex-node packs: not moved. Run this again with --yes to move the store there anyway.");
                    return 1;
                }
                await stdout.WriteAsync("Move it there anyway? Type yes to move: ");
                if (!string.Equals((await stdin.ReadLineAsync(ct))?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                {
                    await stdout.WriteLineAsync("Not moved.");
                    return 1;
                }
            }
        }
        string? lastPhase = null;
        store.Move(options.Argument!, progress =>
        {
            if (progress.Phase == lastPhase) return;
            lastPhase = progress.Phase;
            stdout.WriteLine($"  {progress.Phase} {progress.Files} of {progress.TotalFiles} files, {LocationCheck.FormatBytes(progress.BytesDone)} of {LocationCheck.FormatBytes(progress.BytesTotal)}");
        }, ct);
        await stdout.WriteLineAsync($"The pack store is now in {check.To}; recorded in {PackStoreRoot.LocationsFile()}");
        return 0;
    }
}
