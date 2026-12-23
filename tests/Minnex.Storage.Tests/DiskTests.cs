using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Folders;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Storage.Tests;

/// <summary>The parts that touch the disk, the processes and the network, in a scratch folder of their own.</summary>
[Collection("AppLock")]
public sealed class DiskTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("mxs-").FullName;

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

    /// <summary>The time of a record that this process writes now: a process that started after its record did not write it.</summary>
    static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    string Make(string relative, string text = "x")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        return path;
    }

    [Fact]
    public async Task Lists_scans_and_finds_a_move_on_the_disk()
    {
        Make(Path.Combine("photos", "a.jpg"), "aaaa");
        Make(Path.Combine("photos", "b.jpg"), "bb");
        Make(Path.Combine("photos", "deep", "c.jpg"), "c");
        Make(".hidden.jpg");
        var listing = await FolderLister.ListAsync(root);
        Assert.True(listing.Complete);
        Assert.Equal(["photos/a.jpg", "photos/b.jpg", "photos/deep/c.jpg"], listing.Files.Select(f => f.Path));
        Assert.Equal([".hidden.jpg"], listing.SkippedFiles);
        Assert.All(listing.Files, f => Assert.False(f.OnlineOnly));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Assert.All(listing.Files, f => Assert.NotNull(f.FileId));
        }

        // The files were made a moment ago: a clock a minute ahead lets them settle.
        var later = new ScanOptions { NowMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds() };
        var first = await FolderScanner.ScanAsync(listing, JournalFile.Empty(listing.Root));
        Assert.Equal(3, first.Counts.Settling);
        first = await FolderScanner.ScanAsync(listing, JournalFile.Empty(listing.Root), later);
        Assert.Equal(3, first.Counts.New);
        var journalFile = Path.Combine(root, "..", Path.GetFileName(root) + ".journal.json");
        JournalFile.Write(journalFile, first.Journal);
        try
        {
            File.Move(Path.Combine(root, "photos", "a.jpg"), Path.Combine(root, "photos", "deep", "a2.jpg"));
            var second = await FolderScanner.ScanAsync(await FolderLister.ListAsync(root), JournalFile.Read(journalFile, listing.Root), later);
            if (listing.IdReliability == "strong")
            {
                var moved = Assert.Single(second.Decisions, d => d.Outcome == "moved");
                Assert.Equal(("photos/a.jpg", "photos/deep/a2.jpg"), (moved.From, moved.Path));
            }
            else
            {
                Assert.Equal(1, second.Counts.New);
                Assert.Equal(1, second.Counts.Missing);
            }
        }
        finally
        {
            File.Delete(journalFile);
        }
    }

    [Fact]
    public async Task A_missing_root_is_an_error_not_an_empty_folder()
    {
        var ex = await Assert.ThrowsAsync<FolderListingException>(() => FolderLister.ListAsync(Path.Combine(root, "gone")));
        Assert.Equal("missing", ex.Code);
        Assert.Equal("relative-path", (await Assert.ThrowsAsync<FolderListingException>(() => FolderLister.ListAsync("relative"))).Code);
    }

    [Fact]
    public void Default_and_minnex_home_data_folders_recreate_cleanly_while_custom_sources_fail()
    {
        var state = Path.Combine(root, "state");
        var seenFile = Path.Combine(state, "data-folders.json");

        foreach (var source in new[] { DataSource.Default, DataSource.MinnexHome })
        {
            var data = Path.Combine(root, $"data-{source}", "Photos");
            Assert.True(MinnexStorage.OpenDataFolder("photos", data, source, state));
            Assert.True(Directory.Exists(data));
            Assert.False(MinnexStorage.OpenDataFolder("photos", data, source, state));
            Assert.False(File.Exists(seenFile));

            // Repeated delete/reopen cycles recreate cleanly without creating data-folders.json.
            for (var cycle = 0; cycle < 3; cycle++)
            {
                Directory.Delete(data, recursive: true);
                Assert.True(MinnexStorage.OpenDataFolder("photos", data, source, state));
                Assert.True(Directory.Exists(data));
                Assert.False(MinnexStorage.OpenDataFolder("photos", data, source, state));
                Assert.False(File.Exists(seenFile));
            }
        }

        // Legacy data-folders.json in state is ignored for Default and MinnexHome.
        var legacyData = Path.Combine(root, "legacy-default", "Photos");
        Directory.CreateDirectory(state);
        File.WriteAllText(seenFile, new JsonObject
        {
            ["format"] = "minnex.data-folders/1",
            ["folders"] = new JsonArray(Path.GetFullPath(legacyData)),
        }.ToJsonString() + "\n");
        Assert.True(MinnexStorage.OpenDataFolder("photos", legacyData, DataSource.Default, state));
        Directory.Delete(legacyData, recursive: true);
        Assert.True(MinnexStorage.OpenDataFolder("photos", legacyData, DataSource.MinnexHome, state));

        // Negative cases: missing Locations, Flag, and Variable folders throw missing and do not create the folder.
        var missingLocations = Path.Combine(root, "missing-locations");
        var locEx = Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", missingLocations, DataSource.Locations, state));
        Assert.Equal("missing", locEx.Code);
        Assert.Contains("locations.json", locEx.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(missingLocations));

        var missingFlag = Path.Combine(root, "missing-flag");
        var flagEx = Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", missingFlag, DataSource.Flag, state));
        Assert.Equal("missing", flagEx.Code);
        Assert.Contains("command-line option", flagEx.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(missingFlag));

        var missingVar = Path.Combine(root, "missing-var");
        var varEx = Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", missingVar, DataSource.Variable, state));
        Assert.Equal("missing", varEx.Code);
        Assert.Contains("MINNEX_PHOTOS_HOME", varEx.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(missingVar));

        // Negative cases: a regular file at the data path throws not-a-folder regardless of source.
        var file = Make("a-file");
        Assert.Equal("not-a-folder", Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", file, DataSource.Default, state)).Code);
        Assert.Equal("not-a-folder", Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", file, DataSource.Flag, state)).Code);
        Assert.Equal("not-a-folder", Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder("photos", file, DataSource.Locations, state)).Code);
    }

    [Fact]
    public void App_lock_allows_one_instance_per_data_folder_and_takes_over_a_stale_lock()
    {
        var state = Path.Combine(root, "state");
        var data = Path.Combine(root, "Photos");
        using (var held = MinnexStorage.AcquireAppLock("photos", data, state))
        {
            var ex = Assert.Throws<AppLockedException>(() => MinnexStorage.AcquireAppLock("photos", data, state));
            Assert.Equal(Environment.ProcessId, ex.Holder!.Pid);
            using var other = MinnexStorage.AcquireAppLock("photos", Path.Combine(root, "Other"), state);
            using var otherApp = MinnexStorage.AcquireAppLock("study", data, state);
        }

        // A lock of a process that is gone is taken over.
        var file = MinnexStorage.AppLockPath("photos", data, state);
        var stale = new JsonObject { ["app"] = "photos", ["data"] = data, ["pid"] = int.MaxValue - 7, ["hostname"] = System.Net.Dns.GetHostName(), ["startedAt"] = DateTimeOffset.UtcNow.ToString("O") };
        File.WriteAllText(file, stale.ToJsonString());
        using var taken = MinnexStorage.AcquireAppLock("photos", data, state);
        Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(file)!.Pid);
    }

    [Fact]
    public void Readme_cache_tag_and_locations_file()
    {
        var minnexRoot = Path.Combine(root, "Minnex");
        Assert.True(MinnexStorage.WriteMinnexReadme(minnexRoot));
        Assert.False(MinnexStorage.WriteMinnexReadme(minnexRoot));
        File.WriteAllText(Path.Combine(minnexRoot, "README.txt"), "my own notes");
        Assert.False(MinnexStorage.WriteMinnexReadme(minnexRoot));

        var cache = Path.Combine(root, "cache");
        Assert.Single(MinnexStorage.MarkCacheFolder(cache, "win32"));
        Assert.StartsWith(MinnexStorage.CacheDirSignature, File.ReadAllText(Path.Combine(cache, "CACHEDIR.TAG")), StringComparison.Ordinal);
        Assert.Empty(MinnexStorage.MarkCacheFolder(cache, "win32"));

        var packs = Path.Combine(root, "packs");
        var xattrs = new List<(string Path, string Name, byte[] Value)>();
        Assert.False(MinnexStorage.MarkPacksFolder(packs, "win32", (p, n, v) => xattrs.Add((p, n, v))));
        Assert.False(MinnexStorage.MarkPacksFolder(packs, "linux", (p, n, v) => xattrs.Add((p, n, v))));
        Assert.Empty(xattrs);
        Assert.True(Directory.Exists(packs));

        Assert.True(MinnexStorage.MarkPacksFolder(packs, "darwin", (p, n, v) => xattrs.Add((p, n, v))));
        var applied = Assert.Single(xattrs);
        Assert.Equal(Path.GetFullPath(packs), applied.Path);
        Assert.Equal(MinnexStorage.TimeMachineExcludeAttribute, applied.Name);
        Assert.Equal(MinnexStorage.TimeMachineExcludeValueHex, Convert.ToHexStringLower(applied.Value));

        Assert.True(StorageFiles.EnsurePacksFolder(packs, "darwin", (p, n, v) => xattrs.Add((p, n, v))));
        Assert.Equal(2, xattrs.Count);

        // Negative cases for MarkPacksFolder: empty path, file instead of directory, and failing xattr writer.
        Assert.Throws<ArgumentException>(() => MinnexStorage.MarkPacksFolder(""));
        var notADir = Make("packs-is-a-file");
        Assert.Throws<IOException>(() => MinnexStorage.MarkPacksFolder(notADir, "darwin", (_, _, _) => { }));
        Assert.Throws<IOException>(() => MinnexStorage.MarkPacksFolder(packs, "darwin", (_, _, _) => throw new IOException("xattr failed")));

        // Home app id and MINNEX_HOME_APP_HOME override (unknown workspace app id is rejected).
        Assert.Equal("MINNEX_HOME_APP_HOME", MinnexApps.HomeVariable("home"));
        Assert.False(MinnexApps.IsAppId("workspace"));
        Assert.Equal("unknown-app", Assert.Throws<MinnexPathsException>(() => MinnexStorage.Paths(new MinnexPathsInput
        {
            App = "workspace",
            Platform = "linux",
            Home = "/home/ada",
            Env = new Dictionary<string, string?>(),
        })).Code);
        var homePaths = MinnexStorage.Paths(new MinnexPathsInput
        {
            App = "home",
            Platform = "darwin",
            Home = "/Users/ada",
            Env = new Dictionary<string, string?> { ["MINNEX_WORKSPACE_HOME"] = "/Users/ada/LegacyWorkspace" },
        });
        Assert.Equal("/Users/ada/Minnex/Home", homePaths.Data);

        var locations = Path.Combine(root, "locations.json");
        File.WriteAllText(locations, """{"format":"minnex.locations/1","apps":{"future":{"data":"/x","color":"red"},"photos":{"cache":"/c"}},"newer":true}""");
        var absolute = OperatingSystem.IsWindows() ? @"D:\Minnex\Photos" : "/mnt/disk/Photos";
        var next = LocationsFile.SetAppLocations(locations, "photos", data: absolute);
        Assert.Equal(new AppLocations(absolute, "/c"), next.Apps["photos"]);
        var json = JsonNode.Parse(File.ReadAllText(locations))!;
        Assert.Equal("red", json["apps"]!["future"]!["color"]!.GetValue<string>());
        Assert.True(json["newer"]!.GetValue<bool>());
        LocationsFile.SetAppLocations(locations, "photos", clearData: true, clearCache: true);
        Assert.False(LocationsFile.Read(locations).Apps.ContainsKey("photos"));
        Assert.Equal("relative-path", Assert.Throws<MinnexPathsException>(() => LocationsFile.SetAppLocations(locations, "photos", data: "Photos")).Code);
        File.WriteAllText(locations, """{"format":"minnex.locations/1","apps":{},"packs":null}""");
        Assert.Equal("invalid-locations", Assert.Throws<MinnexPathsException>(() => LocationsFile.Read(locations)).Code);
        File.WriteAllText(locations, "not json");
        Assert.Equal("invalid-locations", Assert.Throws<MinnexPathsException>(() => LocationsFile.Read(locations)).Code);
    }

    [Fact]
    public void Folder_size_counts_until_its_limit()
    {
        Make(Path.Combine("s", "a"), new string('a', 600));
        Make(Path.Combine("s", "sub", "b"), new string('b', 600));
        var full = MinnexStorage.CountFolderSize(Path.Combine(root, "s"));
        Assert.Equal((1200L, 2L, true, (string?)null), (full.Bytes, full.Files, full.Complete, full.StoppedBy));
        var limited = MinnexStorage.CountFolderSize(Path.Combine(root, "s"), limitBytes: 500);
        Assert.Equal("limit", limited.StoppedBy);
        Assert.Equal(0, MinnexStorage.CountFolderSize(Path.Combine(root, "none")).Bytes);
    }

    /// <summary>A one-request HTTP server on 127.0.0.1 that answers /health and records the Authorization header.</summary>
    sealed class TinyServer : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly Task loop;
        readonly CancellationTokenSource stop = new();

        public TinyServer(string app, string? healthBody = null)
        {
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    using var stream = client.GetStream();
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    var requestLine = await reader.ReadLineAsync() ?? "";
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) Authorization = line["Authorization:".Length..].Trim();
                    }

                    var body = requestLine.StartsWith("GET /health ", StringComparison.Ordinal)
                        ? healthBody ?? $$"""{"status":"ok","app":"{{app}}","version":"1.0.0"}"""
                        : """{"error":{"code":"unknown_capability","message":"No such capability.","hint":"List them with GET /api/v1."}}""";
                    var status = requestLine.StartsWith("GET /health ", StringComparison.Ordinal) ? "200 OK" : "404 Not Found";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head);
                    await stream.WriteAsync(bytes);
                }
            });
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public string? Authorization { get; private set; }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try
            {
                await loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    void WriteRecord(string apps, string app, JsonObject? running)
    {
        Directory.CreateDirectory(apps);
        var record = new JsonObject
        {
            ["format"] = "minnex.app/1",
            ["app"] = app,
            ["name"] = "Test",
            ["kind"] = "tool",
            ["version"] = "1.0.0",
            ["executable"] = Path.Combine(root, "test.exe"),
            ["running"] = running,
        };
        File.WriteAllText(Path.Combine(apps, $"{app}.json"), record.ToJsonString());
    }

    [Fact]
    public async Task Discovery_follows_the_reader_rules_and_the_client_sends_the_token()
    {
        var apps = Path.Combine(root, "apps");
        Assert.Equal(AppState.NotInstalled, (await MinnexAppDiscovery.DiscoverAsync("contacts", apps)).State);
        WriteRecord(apps, "contacts", null);
        Assert.Equal(AppState.Stopped, (await MinnexAppDiscovery.DiscoverAsync("contacts", apps)).State);
        WriteRecord(apps, "contacts", new JsonObject { ["pid"] = int.MaxValue - 7, ["startedAt"] = "2026-11-10T08:00:00Z", ["url"] = "http://127.0.0.1:9", ["tokenFile"] = "t" });
        var gone = await MinnexAppDiscovery.DiscoverAsync("contacts", apps);
        Assert.Equal(AppState.Stopped, gone.State);
        Assert.Contains("is gone", gone.Stale, StringComparison.Ordinal);

        // A number that went to another program after the record was written is not the app.
        using (var reusedBy = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = OperatingSystem.IsWindows() ? "ping" : "sleep", Arguments = OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            try
            {
                WriteRecord(apps, "contacts", new JsonObject { ["pid"] = reusedBy.Id, ["startedAt"] = "2020-01-01T00:00:00Z", ["url"] = "http://127.0.0.1:9", ["tokenFile"] = "t" });
                var reused = await MinnexAppDiscovery.DiscoverAsync("contacts", apps);
                Assert.Equal(AppState.Stopped, reused.State);
                Assert.Contains("belongs to another program", reused.Stale, StringComparison.Ordinal);
            }
            finally
            {
                reusedBy.Kill();
                reusedBy.WaitForExit();
            }
        }

        await using var server = new TinyServer("contacts");
        var tokenFile = Path.Combine(root, "token-file");
        File.WriteAllText(tokenFile, "made-up-test-value\n");
        WriteRecord(apps, "contacts", new JsonObject { ["pid"] = Environment.ProcessId, ["startedAt"] = Now(), ["url"] = $"http://127.0.0.1:{server.Port}", ["tokenFile"] = tokenFile });
        Assert.Equal(AppState.Running, (await MinnexAppDiscovery.DiscoverAsync("contacts", apps)).State);
        using var client = await MinnexAppDiscovery.ConnectAsync("contacts", apps);
        var health = await client.HealthAsync();
        Assert.Equal("contacts", health["app"]!.GetValue<string>());
        Assert.Equal("Bearer made-up-test-value", server.Authorization);
        var error = await Assert.ThrowsAsync<SurfaceException>(() => client.CallAsync("contacts.persons.list"));
        Assert.Equal(("unknown_capability", 404, "List them with GET /api/v1."), (error.Code, error.Status, error.Hint));

        // A record whose /health names another app is stale.
        WriteRecord(apps, "calendar", new JsonObject { ["pid"] = Environment.ProcessId, ["startedAt"] = Now(), ["url"] = $"http://127.0.0.1:{server.Port}", ["tokenFile"] = tokenFile });
        var other = await MinnexAppDiscovery.DiscoverAsync("calendar", apps);
        Assert.Equal(AppState.Stopped, other.State);
        Assert.Contains("names the app contacts", other.Stale, StringComparison.Ordinal);
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<SurfaceException>(() => MinnexAppDiscovery.ConnectAsync("calendar", apps))).Code);

        var all = await MinnexAppDiscovery.DiscoverAllAsync(apps);
        Assert.Equal(["calendar", "contacts"], all.Select(d => d.App));
    }

    [Fact]
    public async Task A_health_answer_of_the_wrong_shape_is_a_stopped_app_not_a_crash()
    {
        var apps = Path.Combine(root, "apps");
        var tokenFile = Make("token-file", "made-up-test-value\n");
        foreach (var body in new[] { """{"status":1,"app":"contacts"}""", """{"status":"ok","app":["contacts"]}""", """["ok"]""", "\"ok\"" })
        {
            await using var server = new TinyServer("contacts", body);
            WriteRecord(apps, "contacts", new JsonObject { ["pid"] = Environment.ProcessId, ["startedAt"] = Now(), ["url"] = $"http://127.0.0.1:{server.Port}", ["tokenFile"] = tokenFile });
            var found = await MinnexAppDiscovery.DiscoverAsync("contacts", apps);
            Assert.Equal(AppState.Stopped, found.State);
        }
    }

    [Fact]
    public async Task Only_app_ids_name_records_and_only_paths_are_routes()
    {
        var apps = Path.Combine(root, "apps");
        Make(Path.Combine("secret.json"), "{}");
        foreach (var app in new[] { "../secret", "..\\secret", "Contacts", "" })
        {
            Assert.Equal("invalid_input", Assert.Throws<SurfaceException>(() => AppRecord.Read(app, apps)).Code);
        }

        await using var server = new TinyServer("contacts");
        var tokenFile = Make("token-file", "made-up-test-value\n");
        WriteRecord(apps, "contacts", new JsonObject { ["pid"] = Environment.ProcessId, ["startedAt"] = Now(), ["url"] = $"http://127.0.0.1:{server.Port}", ["tokenFile"] = tokenFile });
        using var client = await MinnexAppDiscovery.ConnectAsync("contacts", apps);
        foreach (var route in new[] { "http://example.com/x", "//example.com/x", "health" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync(HttpMethod.Get, route));
        }
    }

    [Fact]
    public void A_journal_with_a_wrong_entry_is_an_invalid_journal()
    {
        var folder = Path.Combine(root, "lib");
        foreach (var entries in new[] { "[1]", """[{"path":"a"}]""", """[{"id":"f_1","path":"a","size":"big"}]""" })
        {
            var file = Make("journal.json", $$"""{"format":"minnex.folder-journal/1","root":{{JsonValue.Create(folder).ToJsonString()}},"scannedMs":null,"entries":{{entries}}}""");
            Assert.Equal("invalid-journal", Assert.Throws<FolderListingException>(() => JournalFile.Read(file, folder)).Code);
        }

        var badRoot = Make("journal2.json", """{"format":"minnex.folder-journal/1","root":5,"entries":[]}""");
        Assert.Equal("invalid-journal", Assert.Throws<FolderListingException>(() => JournalFile.Read(badRoot, folder)).Code);
    }
}
