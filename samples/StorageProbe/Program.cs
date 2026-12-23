// storage-probe: uses Tjalve.Minnex.Storage as a package.
//
//   storage-probe node                  find Minnex Node through its app record and call GET /health and GET /v1/status
//   storage-probe apps                  every app record in the apps folder, with its state
//   storage-probe paths <app>           the folders of an app, where its data folder comes from, and the location warnings
//   storage-probe scan <folder> --journal <file> [--hash] [--show]
//                                       list a folder without downloading anything, compare it with the journal, print the
//                                       counts and the import plan, and write the journal; --show prints each decision
//                                       that is not "unchanged" (use it only on folders of test files)
//
// Exit code 0 on success, 1 on a failure, 2 on a usage error.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Folders;
using Tjalve.Minnex.Storage.Surfaces;

var json = new JsonSerializerOptions { WriteIndented = true };

// The pipe name of Minnex Node is private to the app record: never print it.
static string Redact(string? text) => text is null ? "null" : Regex.Replace(text, "minnex-node-[0-9a-f]{32}", "minnex-node-<32 hex, private>");

string? Flag(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

try
{
    switch (args.FirstOrDefault())
    {
        case "node":
            {
                var apps = AppRecord.AppsFolder();
                Console.WriteLine($"apps folder: {apps}");
                Console.WriteLine($"record: {AppRecord.PathOf("node", apps)}");
                var record = AppRecord.Read("node", apps);
                if (record is null)
                {
                    Console.WriteLine("Minnex Node is not installed: there is no app record.");
                    return 1;
                }

                Console.WriteLine($"record: app={record.App} kind={record.Kind} version={record.Version} executable={record.Executable}");
                Console.WriteLine($"running: {(record.Running is { } r ? $"pid={r.Pid} startedAt={r.StartedAt} socket={Redact(r.Socket)} url={r.Url ?? "none"}" : "null")}");
                var found = await MinnexAppDiscovery.DiscoverAsync("node", apps);
                Console.WriteLine($"discover: {found.State}{(found.Stale is null ? "" : $" ({found.Stale})")}");
                if (found.State != AppState.Running) return 1;
                using var node = await MinnexAppDiscovery.ConnectAsync("node", apps);
                Console.WriteLine($"endpoint: {node.BaseAddress} over {(record.Running!.Socket is { } s && s.StartsWith(@"\\.\pipe\", StringComparison.Ordinal) ? "a named pipe" : record.Running.Socket is not null ? "a Unix socket" : "HTTP with the Bearer token")}");
                var watch = Stopwatch.StartNew();
                var health = await node.HealthAsync();
                Console.WriteLine($"GET /health ({watch.ElapsedMilliseconds} ms): {health.ToJsonString()}");
                var status = await node.SendAsync(HttpMethod.Get, "/v1/status");
                Console.WriteLine($"GET /v1/status: version={status?["version"]} devices={status?["devices"]?.AsArray().Count}");
                return 0;
            }

        case "apps":
            {
                foreach (var d in await MinnexAppDiscovery.DiscoverAllAsync())
                {
                    Console.WriteLine($"{d.App,-14} {d.State,-12} {d.Record?.Kind,-8} {d.Record?.Version,-8} {(d.Stale is null ? "" : Redact(d.Stale))}");
                }

                return 0;
            }

        case "paths" when args.Length >= 2:
            {
                var app = args[1];
                var paths = MinnexStorage.CurrentPaths(app);
                Console.WriteLine(JsonSerializer.Serialize(new JsonObject
                {
                    ["data"] = paths.Data,
                    ["dataSource"] = MinnexStorage.CurrentDataSource(app).ContractName(),
                    ["cache"] = paths.Cache,
                    ["logs"] = paths.Logs,
                    ["state"] = paths.State,
                    ["packs"] = paths.Packs,
                    ["apps"] = paths.Apps,
                    ["archive"] = paths.Archive,
                }, json));

                var warnings = MinnexStorage.LocationWarnings(MinnexStorage.CheckedFolders(paths), DescribeLocationOptions.Current());
                Console.WriteLine(warnings.Count == 0 ? "location warnings: none" : string.Join(Environment.NewLine, warnings.Select(w => $"warning: {w.Text}")));
                return 0;
            }

        case "scan" when args.Length >= 2 && Flag("--journal") is { } journalFile:
            {
                var folder = Path.GetFullPath(args[1]);
                var watch = Stopwatch.StartNew();
                var listing = await FolderLister.ListAsync(folder);
                var listed = watch.Elapsed;
                var journal = JournalFile.Read(journalFile, listing.Root);
                Func<ListedFile, CancellationToken, ValueTask<string?>>? hash = args.Contains("--hash")
                    ? async (f, ct) =>
                    {
                        try
                        {
                            await using var stream = File.OpenRead(Path.Combine(listing.Root, f.Path));
                            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                        }
                        catch (FileNotFoundException)
                        {
                            return null;
                        }
                    }
                    : null;
                var scan = await FolderScanner.ScanAsync(listing, journal, new ScanOptions { Hash = hash });
                var plan = ImportPlanner.Plan(scan);
                JournalFile.Write(journalFile, scan.Journal);
                var c = scan.Counts;
                Console.WriteLine($"listing: {listing.Files.Count} files in {listing.ListedFolders.Count} folders, {listing.FileSystem} (ids {listing.IdReliability}, ignores case: {listing.IgnoresCase}), complete: {listing.Complete}, {listed.TotalMilliseconds:0} ms");
                Console.WriteLine($"left out: {listing.SkippedFiles.Count} files, {listing.SkippedFolders.Count} folders, {listing.Links.Count} links, {listing.UnlistedFolders.Count} unlisted; warnings: {string.Join(", ", listing.Warnings.GroupBy(w => w.Code).Select(g => $"{g.Key} {g.Count()}"))}");
                Console.WriteLine($"journal before: {journal.Entries.Count} entries; after: {scan.Journal.Entries.Count} ({scan.Journal.Entries.Count(e => e.State == "present")} present, {scan.Journal.Entries.Count(e => e.State == "missing")} missing)");
                Console.WriteLine($"scan: listed {c.Listed}, unchanged {c.Unchanged}, new {c.New}, changed {c.Changed}, moved {c.Moved}, missing {c.Missing}, found again {c.FoundAgain}, online-only {c.OnlineOnly}, settling {c.Settling}, vanished {c.Vanished}; rename candidates {scan.RenameCandidates.Count}");
                Console.WriteLine($"plan: read {plan.Read.Files} files ({MinnexStorage.FormatBytes(plan.Read.Bytes)}), local {plan.Local.Files}, online-only {plan.OnlineOnly.Files}, settling {plan.Settling.Files}; confirmation: {plan.Text ?? "not needed"}");
                if (args.Contains("--show"))
                {
                    foreach (var d in scan.Decisions.Where(d => d.Outcome != "unchanged" || d.Updated))
                    {
                        Console.WriteLine($"  {d.Outcome,-13} {d.Path}{(d.From is null ? "" : $" (from {d.From})")}{(d.Displaced is null ? "" : $" displaces {d.Displaced}")}{(d.Settling ? " settling" : "")}");
                    }
                }

                return 0;
            }

        default:
            Console.Error.WriteLine("Usage: storage-probe node | apps | paths <app> | scan <folder> --journal <file> [--hash] [--show]");
            return 2;
    }
}
catch (Exception ex) when (ex is SurfaceException or MinnexPathsException or FolderListingException or DataFolderException or IOException)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {Redact(ex.Message)}");
    return 1;
}
