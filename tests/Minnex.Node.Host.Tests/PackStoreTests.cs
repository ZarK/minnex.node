using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Transports;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// The pack store of the packs contract, against an upstream in memory: install, resume, checksums, licenses, the
/// store lock, the move, and the HTTP endpoints with their events. The proof with real downloads is in the step report.
/// </summary>
public class PackStoreTests
{
    const string Commit = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>Files at https://huggingface.co/test/pack/resolve/&lt;commit&gt;/&lt;path&gt;, served with range requests.</summary>
    sealed class Upstream : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public List<string?> Ranges { get; } = [];
        /// <summary>When set, the next response for <see cref="BreakName"/> breaks after this many bytes.</summary>
        public long? BreakAfter { get; set; }
        public string? BreakName { get; set; }
        /// <summary>When set, called once when the response for <see cref="BreakName"/> has sent this many bytes.</summary>
        public long? SignalAfter { get; set; }
        public Action? Signal { get; set; }
        /// <summary>When set, the response bodies are these bytes instead (a changed upstream file).</summary>
        public byte[]? Replace { get; set; }
        /// <summary>When true, ignore Range headers and always respond 200 OK with the full body.</summary>
        public bool IgnoreRange { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var name = path[(path.IndexOf(Commit, StringComparison.Ordinal) + Commit.Length + 1)..];
            if (!Files.TryGetValue(name, out var bytes)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            bytes = Replace ?? bytes;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            lock (Ranges) Ranges.Add(range is null ? null : $"{range.From}-{(range.To is { } t ? t.ToString() : "")}");
            var useRange = !IgnoreRange && range is not null;
            var from = useRange ? (int)(range!.From ?? 0) : 0;
            var toInclusive = useRange && range!.To is { } to ? (int)Math.Min(to, bytes.Length - 1) : bytes.Length - 1;
            var length = toInclusive - from + 1;
            var body = bytes[from..(from + length)];
            Stream stream = new MemoryStream(body);
            if (BreakAfter is { } limit && name == BreakName)
            {
                BreakAfter = null;
                stream = new BreakingStream(body, limit, null);
            }
            else if (SignalAfter is { } at && name == BreakName)
            {
                SignalAfter = null;
                stream = new BreakingStream(body, at, Signal);
            }
            var response = new HttpResponseMessage(useRange ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentLength = body.Length;
            if (useRange)
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, toInclusive, bytes.Length);
            return Task.FromResult(response);
        }
    }

    /// <summary>Breaks the connection after <paramref name="limit"/> bytes, or with <paramref name="signal"/> calls it there once and goes on.</summary>
    sealed class BreakingStream(byte[] bytes, long limit, Action? signal) : Stream
    {
        long _position;
        bool _signalled;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= limit && signal is null) throw new IOException("The connection was reset.");
            if (_position >= limit && !_signalled)
            {
                _signalled = true;
                signal!();
            }
            var end = signal is null || _position < limit ? Math.Min(limit, bytes.Length) : bytes.Length;
            var n = (int)Math.Min(count, end - _position);
            Array.Copy(bytes, _position, buffer, offset, n);
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxp-").FullName;
        public string Packs => Path.Combine(Root, "packs");
        public string Data => Path.Combine(Root, "data");
        public string Local => Path.Combine(Root, "local");
        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static byte[] Bytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static PackManifest Manifest(Upstream upstream, string id = "test-model", string version = "1.0", string spdx = "MIT",
        string commercial = "allowed", string acceptance = "none", int modelBytes = 3_000_000)
    {
        var model = Bytes(modelBytes, 7);
        var license = Encoding.UTF8.GetBytes("The license of the test pack.\n");
        upstream.Files["model.onnx"] = model;
        upstream.Files["LICENSE"] = license;
        string Url(string path) => $"https://huggingface.co/test/pack/resolve/{Commit}/{path}";
        var json = new JsonObject
        {
            ["format"] = "minnex.pack/1",
            ["id"] = id,
            ["version"] = version,
            ["title"] = "Test model",
            ["kind"] = "model",
            ["engine"] = "onnx",
            ["capabilities"] = new JsonArray("embed.text"),
            ["origin"] = "upstream",
            ["source"] = new JsonObject { ["publisher"] = "test", ["homepage"] = "https://huggingface.co/test/pack", ["revision"] = Commit },
            ["license"] = new JsonObject
            {
                ["spdx"] = spdx, ["url"] = "https://huggingface.co/test/pack", ["file"] = "LICENSE", ["commercial"] = commercial,
                ["limits"] = new JsonArray(), ["attribution"] = null, ["acceptance"] = acceptance,
            },
            ["files"] = new JsonArray(
                new JsonObject { ["path"] = "model.onnx", ["bytes"] = model.Length, ["sha256"] = Sha(model), ["url"] = Url("model.onnx") },
                new JsonObject { ["path"] = "LICENSE", ["bytes"] = license.Length, ["sha256"] = Sha(license), ["url"] = Url("LICENSE") }),
        };
        return PackManifest.Read(Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    static PackStore Store(Scratch scratch, Upstream upstream, IReadOnlyList<PackManifest> catalog, bool packsVariable = true) =>
        new(scratch.Data, catalog, new HttpClient(upstream), env: name => name switch
        {
            "MINNEX_PACKS_DIR" => packsVariable ? scratch.Packs : null,
            "HOME" => scratch.Local,
            "LOCALAPPDATA" => scratch.Local,
            "XDG_DATA_HOME" => scratch.Local,
            "XDG_CONFIG_HOME" => scratch.Local,
            _ => null,
        });

    [Fact]
    public async Task An_install_downloads_checks_and_activates_the_version()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream);
        var store = Store(scratch, upstream, [manifest]);
        Assert.Equal("not-installed", store.Get("test-model").State);

        var phases = new List<string>();
        var view = await store.Install("test-model", null, p => phases.Add(p.Phase), CancellationToken.None);

        Assert.Equal("installed", view.State);
        Assert.Equal("1.0", view.Active);
        Assert.Equal(Path.Combine(scratch.Packs, "test-model", $"1.0-{manifest.Digest[..8]}"), view.Path);
        Assert.Equal(upstream.Files["model.onnx"], File.ReadAllBytes(Path.Combine(view.Path!, "model.onnx")));
        Assert.Equal(manifest.Write(), PackManifest.Read(File.ReadAllBytes(Path.Combine(view.Path!, "minnex.pack.json"))).Write());
        Assert.False(Directory.Exists(Path.Combine(scratch.Packs, ".staging")));
        Assert.False(File.Exists(Path.Combine(scratch.Packs, ".lock")));
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Packs, "packs.json")))!;
        Assert.Equal("minnex.packs/1", (string?)index["format"]);
        Assert.Equal(manifest.Digest, (string?)index["packs"]!["test-model"]!["digest"]);
        Assert.Equal(manifest.Folder, (string?)index["packs"]!["test-model"]!["folder"]);
        Assert.Contains("downloading", phases);
        Assert.Equal(["verifying", "verifying", "activating", "done"], phases.Where(p => p != "downloading"));
    }

    [Fact]
    public async Task A_stopped_install_continues_with_a_range_request_on_the_next_run()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, modelBytes: 12_000_000);
        var store = Store(scratch, upstream, [manifest]);
        using var stop = new CancellationTokenSource();

        upstream.BreakName = "model.onnx";
        upstream.SignalAfter = 5_000_000;
        upstream.Signal = stop.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.Install("test-model", null, null, stop.Token));
        var part = Path.Combine(scratch.Packs, ".staging", manifest.Folder, "model.onnx.part");
        var have = new FileInfo(part).Length;
        Assert.InRange(have, 1, 11_999_999);
        Assert.Equal("cancelled", store.Get("test-model").Install!.Error!.Code);

        var resumed = new List<long>();
        var view = await store.Install("test-model", null, p => resumed.Add(p.ResumedAt), CancellationToken.None);

        Assert.Equal("installed", view.State);
        Assert.Contains($"{have}-", upstream.Ranges);
        Assert.Contains(have + upstream.Files["LICENSE"].Length, resumed);
        Assert.Equal(Sha(upstream.Files["model.onnx"]), Sha(File.ReadAllBytes(Path.Combine(view.Path!, "model.onnx"))));
    }

    [Fact]
    public async Task A_broken_connection_is_tried_again_from_the_bytes_on_disk()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var store = Store(scratch, upstream, [Manifest(upstream)]);
        var log = new List<string>();
        store.DownloadLog = log.Add;
        upstream.BreakName = "model.onnx";
        upstream.BreakAfter = 1_200_000;

        var view = await store.Install("test-model", null, null, CancellationToken.None);

        Assert.Equal("installed", view.State);
        Assert.Contains("1200000-", upstream.Ranges);
        Assert.Contains(log, line => line.Contains("the connection to huggingface.co broke", StringComparison.Ordinal));
        Assert.Contains(log, line => line.Contains("206 Partial Content", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_that_does_not_match_its_pin_is_downloaded_once_more_and_then_refused()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream);
        var store = Store(scratch, upstream, [manifest]);
        upstream.Replace = Bytes(3_000_000, 99);

        var error = await Assert.ThrowsAsync<PackException>(() => store.Install("test-model", null, null, CancellationToken.None));

        Assert.Equal("checksum_mismatch", error.Code);
        Assert.Equal(2, upstream.Ranges.Count);
        Assert.False(File.Exists(Path.Combine(scratch.Packs, "packs.json")));
        Assert.Equal("not-installed", store.Get("test-model").State);
    }

    [Fact]
    public async Task A_license_marked_unknown_is_refused_before_any_download()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var store = Store(scratch, upstream, [Manifest(upstream, spdx: "unknown"), Manifest(upstream, id: "other", commercial: "unknown")]);

        Assert.Equal("refused", store.Get("test-model").State);
        Assert.Equal("refused", store.Get("other").State);
        var error = await Assert.ThrowsAsync<PackException>(() => store.Install("test-model", null, null, CancellationToken.None));
        Assert.Equal("license_unknown", error.Code);
        Assert.Equal(409, error.Status);
        Assert.Equal("license_unknown", Assert.Throws<PackException>(() => store.StartInstall("other", null)).Code);
        Assert.Empty(upstream.Ranges);
    }

    [Fact]
    public async Task A_license_that_needs_acceptance_is_refused_until_its_text_is_accepted()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, acceptance: "required");
        var store = Store(scratch, upstream, [manifest]);

        Assert.Equal("needs-acceptance", store.Get("test-model").State);
        Assert.Equal("acceptance_required", (await Assert.ThrowsAsync<PackException>(() => store.Install("test-model", null, null, CancellationToken.None))).Code);

        var (text, sha, _) = await store.LicenseText("test-model", null, CancellationToken.None);
        Assert.Equal("The license of the test pack.\n", Encoding.UTF8.GetString(text));
        Assert.Equal("license_changed", Assert.Throws<PackException>(() => store.Accept("test-model", "photos", "1.0", new string('0', 64))).Code);
        Assert.Equal("invalid_input", Assert.Throws<PackException>(() => store.Accept("test-model", "Photos!", "1.0", sha)).Code);

        store.Accept("test-model", "photos", "1.0", sha);

        Assert.Equal("not-installed", store.Get("test-model").State);
        var acceptances = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Data, "acceptances.json")))!;
        Assert.Equal("minnex.acceptances/1", (string?)acceptances["format"]);
        Assert.Equal(sha, (string?)acceptances["acceptances"]![0]!["textSha256"]);
        Assert.Equal("photos", (string?)acceptances["acceptances"]![0]!["app"]);
        Assert.Equal("installed", (await store.Install("test-model", null, null, CancellationToken.None)).State);

        // A new version with the same text needs no new acceptance.
        var next = Manifest(upstream, version: "1.1", acceptance: "required");
        Store(scratch, upstream, [next]).CheckInstall("test-model", "1.1");
    }

    [Fact]
    public void A_held_store_lock_stops_a_second_writer_and_a_stale_one_is_taken_over()
    {
        using var scratch = new Scratch();
        Directory.CreateDirectory(scratch.Packs);
        using (StoreLock.Acquire(scratch.Packs, TimeSpan.Zero))
        {
            Assert.Equal("store_busy", Assert.Throws<PackException>(() => StoreLock.Acquire(scratch.Packs, TimeSpan.FromMilliseconds(200))).Code);
        }

        // A lock of a process that is gone.
        using var gone = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
        gone.WaitForExit();
        File.WriteAllText(Path.Combine(scratch.Packs, ".lock"),
            JsonSerializer.Serialize(new StoreLock.Holder(gone.Id, DateTime.UtcNow.AddMinutes(-1), Environment.MachineName, "minnex-study"), NodeJson.Options));
        using (StoreLock.Acquire(scratch.Packs, TimeSpan.Zero))
        {
            var holder = JsonSerializer.Deserialize<StoreLock.Holder>(File.ReadAllText(Path.Combine(scratch.Packs, ".lock")), NodeJson.Options)!;
            Assert.Equal(Environment.ProcessId, holder.Pid);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch.Packs));
    }

    [Fact]
    public async Task Remove_takes_every_version_and_the_entry_in_packs_json()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var store = Store(scratch, upstream, [Manifest(upstream)]);
        await store.Install("test-model", null, null, CancellationToken.None);

        var (removed, view) = store.Remove("test-model");

        Assert.Single(removed);
        Assert.Equal("not-installed", view.State);
        Assert.Equal("not-installed", store.Get("test-model").State);
        Assert.False(Directory.Exists(Path.Combine(scratch.Packs, "test-model")));
        Assert.Empty(PackStore.ReadIndex(scratch.Packs));
    }

    [Fact]
    public async Task A_move_copies_and_checks_the_store_records_it_in_locations_json_and_removes_the_old_copy()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var store = Store(scratch, upstream, [Manifest(upstream)], packsVariable: false);
        var before = store.Folder;
        Assert.Equal("default", before.Source);
        await store.Install("test-model", null, null, CancellationToken.None);
        var locations = PackStoreRoot.LocationsFile(name => name is "HOME" or "LOCALAPPDATA" or "XDG_CONFIG_HOME" ? scratch.Local : null);
        Directory.CreateDirectory(Path.GetDirectoryName(locations)!);
        File.WriteAllText(locations, """{ "format": "minnex.locations/1", "apps": { "photos": { "data": "/somewhere" } }, "future": 1 }""");

        var target = Path.Combine(scratch.Root, "moved", "Packs");
        var phases = new List<string>();
        store.Move(target, p => phases.Add(p.Phase), CancellationToken.None);

        Assert.Equal(new PackStoreFolder(target, "locations"), store.Folder);
        Assert.Equal("installed", store.Get("test-model").State);
        Assert.StartsWith(target, store.Get("test-model").Path);
        Assert.False(Directory.Exists(before.Path));
        var file = JsonNode.Parse(File.ReadAllText(locations))!;
        Assert.Equal(target, (string?)file["packs"]);
        Assert.Equal("/somewhere", (string?)file["apps"]!["photos"]!["data"]);
        Assert.Equal(1, (int?)file["future"]);
        Assert.Equal(["copying", "checking", "removing", "done"], phases.Distinct());
    }

    [Fact]
    public void A_move_is_refused_while_MINNEX_PACKS_DIR_sets_the_store_and_into_a_folder_that_is_not_empty()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        Assert.Equal("location_fixed", Assert.Throws<PackException>(() => Store(scratch, upstream, []).CheckMove(Path.Combine(scratch.Root, "x"))).Code);

        var store = Store(scratch, upstream, [], packsVariable: false);
        var full = Path.Combine(scratch.Root, "full");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "a.txt"), "a");
        Assert.Equal("location_not_empty", Assert.Throws<PackException>(() => store.CheckMove(full)).Code);
        Assert.Equal("invalid_input", Assert.Throws<PackException>(() => store.CheckMove("relative")).Code);
    }

    [Fact]
    public async Task A_move_into_a_folder_that_a_sync_client_covers_warns_with_the_size()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var store = Store(scratch, upstream, [Manifest(upstream)], packsVariable: false);
        await store.Install("test-model", null, null, CancellationToken.None);

        var check = store.CheckMove(Path.Combine(scratch.Root, "Dropbox", "Packs"));

        Assert.Equal("sync", check.Location.Kind);
        Assert.Equal("Dropbox", check.Warning!.Client);
        Assert.Equal(
            $"The pack folder {Path.Combine(scratch.Root, "Dropbox", "Packs")} is in {Path.Combine(scratch.Root, "Dropbox")}, which Dropbox synchronizes. " +
            "Dropbox will upload about 3 MB now, and every change after that. The app can make or download these files again, so synchronizing them uses space and bandwidth for nothing. Minnex keeps working.",
            check.Warning.Text);
    }

    [Theory]
    [InlineData(3_240_000_000, "3.2 GB")]
    [InlineData(100_000_000_000, "100 GB")]
    [InlineData(45_600_000, "46 MB")]
    [InlineData(999, "999 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(999_960, "1 MB")]
    public void Sizes_use_units_of_1000_as_the_storage_contract(long bytes, string text) =>
        Assert.Equal(text, LocationCheck.FormatBytes(bytes));

    [Fact]
    public void The_sync_segments_and_markers_name_the_client()
    {
        using var scratch = new Scratch();
        Assert.Equal("Proton Drive", LocationCheck.Describe(Path.Combine(scratch.Root, "Proton Drive", "x"), _ => null).Provider);
        Assert.Equal("OneDrive", LocationCheck.Describe(Path.Combine(scratch.Root, "OneDrive - Contoso", "x"), _ => null).Provider);
        var synced = Path.Combine(scratch.Root, "Sync");
        Directory.CreateDirectory(Path.Combine(synced, ".stfolder"));
        var location = LocationCheck.Describe(Path.Combine(synced, "Packs"), _ => null);
        Assert.Equal(("sync", "Syncthing", synced, "marker"), (location.Kind, location.Provider, location.Root, location.Evidence));
        Assert.Equal("local", LocationCheck.Describe(Path.Combine(scratch.Root, "plain"), _ => null).Kind);
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task The_endpoints_install_with_server_sent_events_and_take_acceptances()
    {
        var upstream = new Upstream();
        var model = Manifest(upstream);
        var gated = Manifest(upstream, id: "gated-model", acceptance: "required");
        await using var node = await TestNode.Start(_ => new NamedPipeTransport(NamedPipeTransport.NewPipeName()),
            packs: (paths, idle) => new PackStore(paths.Data, [model, gated], new HttpClient(upstream),
                env: name => name == "MINNEX_PACKS_DIR" ? Path.Combine(paths.Data, "..", "packs") : null, idle: idle));
        using var client = node.Client();

        var list = await client.GetFromJsonAsync<JsonObject>("/v1/packs");
        Assert.Equal(["gated-model", "test-model"], list!["items"]!.AsArray().Select(p => (string?)p!["id"]));
        Assert.Equal("needs-acceptance", (string?)list["items"]![0]!["state"]);
        Assert.True((bool?)list["items"]![0]!["acceptance"]!["needed"]);

        var refused = await client.PostAsync("/v1/packs/gated-model/install", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("acceptance_required", (string?)(await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]);

        var license = await client.GetAsync("/v1/packs/gated-model/license");
        Assert.Equal("text/plain; charset=utf-8", license.Content.Headers.ContentType!.ToString());
        var sha = Sha(await license.Content.ReadAsByteArrayAsync());
        var accepted = await client.PostAsJsonAsync("/v1/packs/gated-model/accept", new { app = "photos", version = "1.0", textSha256 = sha });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("not-installed", (string?)(await accepted.Content.ReadFromJsonAsync<JsonObject>())!["state"]);

        var started = await client.PostAsJsonAsync("/v1/packs/test-model/install", new { version = "1.0" });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var events = await client.GetStringAsync("/v1/packs/test-model/events");
        var packs = events.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Split('\n'))
            .Select(lines => { Assert.Equal("event: pack", lines[0]); return JsonNode.Parse(lines[1]["data: ".Length..])!; })
            .ToArray();
        Assert.Equal("installed", (string?)packs[^1]["state"]);
        Assert.Equal("done", (string?)packs[^1]["install"]!["phase"]);
        Assert.All(packs[..^1], p => Assert.Equal("installing", (string?)p["state"]));

        var one = await client.GetFromJsonAsync<JsonObject>("/v1/packs/test-model");
        Assert.Equal(model.Digest, (string?)one!["versions"]![0]!["digest"]);
        Assert.Equal("minnex.pack/1", (string?)one["manifest"]!["format"]);

        var location = await client.GetFromJsonAsync<JsonObject>("/v1/packs/location");
        Assert.Equal("variable", (string?)location!["source"]);
        Assert.Null(location["warning"]);
        var move = await client.PutAsJsonAsync("/v1/packs/location", new { path = Path.Combine(node.Root, "elsewhere") });
        Assert.Equal("location_fixed", (string?)(await move.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]);

        var missing = await client.GetAsync("/v1/packs/nothing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Theory]
    [InlineData("C:/outside/victim.txt")]
    [InlineData("../victim.txt")]
    [InlineData("/outside/victim.txt")]
    public void A_file_path_outside_the_pack_folder_is_never_written(string path)
    {
        using var scratch = new Scratch();
        var file = new PackFile(path, 1, new string('0', 64), "https://huggingface.co/x/y/resolve/" + Commit + "/z", null, null);
        Assert.Equal("invalid_manifest", Assert.Throws<PackException>(() => PackStore.FileTarget(scratch.Packs, file)).Code);
        Assert.Equal(Path.Combine(scratch.Packs, "onnx", "model.onnx"),
            PackStore.FileTarget(scratch.Packs, file with { Path = "onnx/model.onnx" }));
    }

    [Fact]
    public void A_stale_lock_whose_process_id_belongs_to_a_protected_process_is_taken_over()
    {
        if (!OperatingSystem.IsWindows()) return;
        int? protectedPid = null;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (protectedPid is not null || process.Id <= 4) continue; // 0 is the idle process, which a lock never names
                try { _ = process.StartTime; }
                catch (System.ComponentModel.Win32Exception) { protectedPid = process.Id; }
                catch (InvalidOperationException) { }
            }
        }
        if (protectedPid is null) return; // the tests run with rights to every process

        using var scratch = new Scratch();
        Directory.CreateDirectory(scratch.Packs);
        File.WriteAllText(Path.Combine(scratch.Packs, ".lock"),
            JsonSerializer.Serialize(new StoreLock.Holder(protectedPid.Value, DateTime.UtcNow.AddMinutes(-1), Environment.MachineName, "minnex-node"), NodeJson.Options));
        using (StoreLock.Acquire(scratch.Packs, TimeSpan.Zero))
        {
            var holder = JsonSerializer.Deserialize<StoreLock.Holder>(File.ReadAllText(Path.Combine(scratch.Packs, ".lock")), NodeJson.Options)!;
            Assert.Equal(Environment.ProcessId, holder.Pid);
        }
    }

    [Fact]
    public void A_download_lock_that_no_process_holds_is_not_busy_and_goes()
    {
        using var scratch = new Scratch();
        var folder = Path.Combine(scratch.Packs, ".staging", "test-model", "1.0-abcdef12");
        Directory.CreateDirectory(folder);
        var lockPath = Path.Combine(folder, PackStore.DownloadLockName);

        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(PackStore.DownloadLockHeld(lockPath));
        }
        // What a killed download leaves on macOS and Linux: the file, with no process holding it.
        File.WriteAllBytes(lockPath, []);
        Assert.False(PackStore.DownloadLockHeld(lockPath));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void A_move_is_refused_while_MINNEX_HOME_is_set()
    {
        using var scratch = new Scratch();
        var store = new PackStore(scratch.Data, [], new HttpClient(new Upstream()), env: name => name switch
        {
            "MINNEX_HOME" => Path.Combine(scratch.Root, "home"),
            "LOCALAPPDATA" => scratch.Local,
            "XDG_DATA_HOME" => scratch.Local,
            "XDG_CONFIG_HOME" => scratch.Local,
            _ => null,
        });
        Assert.Equal("location_fixed", Assert.Throws<PackException>(() => store.CheckMove(Path.Combine(scratch.Root, "moved"))).Code);
    }

    [Fact]
    public async Task Removing_a_pack_outside_the_catalog_answers_with_the_pack_as_not_installed()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, id: "outside-pack");
        var store = Store(scratch, upstream, []);
        await store.Install("outside-pack", null, null, CancellationToken.None, manifest);
        var events = new List<PackView>();
        store.Changed += events.Add;

        var (removed, view) = store.Remove("outside-pack");

        Assert.Single(removed);
        Assert.Equal("not-installed", view.State);
        Assert.Null(view.Active);
        Assert.Null(view.Path);
        Assert.Equal("not-installed", Assert.Single(events).State);
        Assert.Equal("not_found", Assert.Throws<PackException>(() => store.Get("outside-pack")).Code);
    }

    [Fact]
    public async Task Corrupt_download_cleans_up_part_file_and_never_activates()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, modelBytes: 64_000);
        var store = Store(scratch, upstream, [manifest]);
        upstream.Replace = Bytes(64_000, 123);

        var error = await Assert.ThrowsAsync<PackException>(() => store.Install("test-model", null, null, CancellationToken.None));

        Assert.Equal("checksum_mismatch", error.Code);
        var stagingFile = Path.Combine(scratch.Packs, PackStore.StagingFolderName, manifest.Folder, "model.onnx");
        Assert.False(File.Exists(stagingFile));
        Assert.False(File.Exists(stagingFile + ".part"));
        Assert.False(Directory.Exists(Path.Combine(scratch.Packs, manifest.Folder)));
        Assert.False(File.Exists(Path.Combine(scratch.Packs, PackStore.IndexFileName)));
        Assert.Equal("failed", store.Get("test-model").Install!.Phase);
        Assert.Equal("checksum_mismatch", store.Get("test-model").Install!.Error!.Code);
    }

    [Fact]
    public async Task Oversized_download_is_refused_with_checksum_mismatch_and_part_cleaned()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, modelBytes: 16_000);
        var store = Store(scratch, upstream, [manifest]);
        upstream.Replace = Bytes(32_000, 77);

        var error = await Assert.ThrowsAsync<PackException>(() => store.Install("test-model", null, null, CancellationToken.None));

        Assert.Equal("checksum_mismatch", error.Code);
        var stagingFile = Path.Combine(scratch.Packs, PackStore.StagingFolderName, manifest.Folder, "model.onnx");
        Assert.False(File.Exists(stagingFile + ".part"));
        Assert.Equal("not-installed", store.Get("test-model").State);
    }

    [Fact]
    public async Task Corrupt_preexisting_target_is_replaced_and_multipart_mismatch_is_rejected()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var part1 = Bytes(8_000, 11);
        var part2 = Bytes(8_000, 22);
        var whole = part1.Concat(part2).ToArray();
        upstream.Files["p1"] = part1;
        upstream.Files["p2"] = part2;
        var file = new PackFile(
            "archive.bin",
            whole.Length,
            Sha(whole),
            $"https://huggingface.co/test/pack/resolve/{Commit}/p1",
            Parts:
            [
                new PackFilePart($"https://huggingface.co/test/pack/resolve/{Commit}/p1", part1.Length, Sha(part1)),
                new PackFilePart($"https://huggingface.co/test/pack/resolve/{Commit}/p2", part2.Length, Sha(part2)),
            ]);
        var downloader = new PackDownloader(new HttpClient(upstream));
        var target = Path.Combine(scratch.Root, "archive.bin");

        // Pre-existing file of exact byte length but corrupt content must be detected and replaced.
        await File.WriteAllBytesAsync(target, Bytes(whole.Length, 99));
        Assert.True(await downloader.EnsureFile(file, target, (_, _, _) => { }, CancellationToken.None));
        Assert.Equal(whole, await File.ReadAllBytesAsync(target));
        Assert.False(await downloader.EnsureFile(file, target, (_, _, _) => { }, CancellationToken.None));

        // Corrupt part 2 digest must be rejected by Check and EnsureFile.
        var badPart2File = file with
        {
            Parts =
            [
                file.Parts![0],
                file.Parts[1] with { Sha256 = new string('0', 64) },
            ],
        };
        Assert.Contains("part 2", await PackDownloader.Check(badPart2File, target, CancellationToken.None), StringComparison.Ordinal);

        // Missing SHA-256 pin must never pass Check.
        var unpinned = file with { Sha256 = "" };
        Assert.Contains("no SHA-256 pin", await PackDownloader.Check(unpinned, target, CancellationToken.None), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackStore_marks_packs_folder_when_installing_and_locking()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var manifest = Manifest(upstream, modelBytes: 4_096);
        var marked = new List<string>();
        var store = new PackStore(
            scratch.Data,
            [manifest],
            new HttpClient(upstream),
            env: name => name == "MINNEX_PACKS_DIR" ? scratch.Packs : null,
            markPacksFolder: folder =>
            {
                marked.Add(folder);
                Directory.CreateDirectory(folder);
            });

        var view = await store.Install("test-model", null, null, CancellationToken.None);

        Assert.Equal("installed", view.State);
        Assert.Contains(scratch.Packs, marked);

        var lockMarked = new List<string>();
        var otherRoot = Path.Combine(scratch.Root, "other-packs");
        using (StoreLock.Acquire(otherRoot, TimeSpan.Zero, markPacksFolder: folder =>
        {
            lockMarked.Add(folder);
            Directory.CreateDirectory(folder);
        }))
        {
            Assert.Equal([otherRoot], lockMarked);
        }
    }

    [Theory]
    [InlineData("../escape.onnx")]
    [InlineData("/abs.onnx")]
    [InlineData("sub\\file.onnx")]
    [InlineData("C:stream.onnx")]
    public void FileTarget_rejects_traversal_and_rooted_paths(string badPath)
    {
        using var scratch = new Scratch();
        var file = new PackFile(badPath, 1, new string('a', 64), $"https://huggingface.co/test/pack/resolve/{Commit}/a");
        var error = Assert.Throws<PackException>(() => PackStore.FileTarget(scratch.Packs, file));
        Assert.Equal("invalid_manifest", error.Code);
    }

    [Fact]
    public async Task Large_file_downloads_in_four_parallel_ranges_and_verifies_sha256()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var size = (int)PackDownloader.ParallelThresholdBytes; // 16 MB
        var model = Bytes(size, 42);
        upstream.Files["big.onnx"] = model;
        var file = new PackFile("big.onnx", size, Sha(model), $"https://huggingface.co/test/pack/resolve/{Commit}/big.onnx");
        var target = Path.Combine(scratch.Packs, "big.onnx");
        var downloader = new PackDownloader(new HttpClient(upstream));

        var downloaded = await downloader.EnsureFile(file, target, (_, _, _) => { }, CancellationToken.None);

        Assert.True(downloaded);
        Assert.Equal(size, new FileInfo(target).Length);
        Assert.Equal(model, await File.ReadAllBytesAsync(target));
        var chunkSize = size / PackDownloader.ParallelConnections;
        lock (upstream.Ranges)
        {
            Assert.Equal(PackDownloader.ParallelConnections, upstream.Ranges.Count);
            for (var i = 0; i < PackDownloader.ParallelConnections; i++)
            {
                var from = i * chunkSize;
                var to = i == PackDownloader.ParallelConnections - 1 ? size - 1 : from + chunkSize - 1;
                Assert.Contains($"{from}-{to}", upstream.Ranges);
            }
        }
        for (var i = 0; i < PackDownloader.ParallelConnections; i++)
            Assert.False(File.Exists($"{target}.part.c{i}"));
    }

    [Fact]
    public async Task Large_file_falls_back_to_single_stream_when_server_ignores_range()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream { IgnoreRange = true };
        var size = (int)PackDownloader.ParallelThresholdBytes; // 16 MB
        var model = Bytes(size, 99);
        upstream.Files["big.onnx"] = model;
        var file = new PackFile("big.onnx", size, Sha(model), $"https://huggingface.co/test/pack/resolve/{Commit}/big.onnx");
        var target = Path.Combine(scratch.Packs, "big.onnx");
        var logs = new List<string>();
        var downloader = new PackDownloader(new HttpClient(upstream)) { Log = logs.Add };

        var downloaded = await downloader.EnsureFile(file, target, (_, _, _) => { }, CancellationToken.None);

        Assert.True(downloaded);
        Assert.Equal(size, new FileInfo(target).Length);
        Assert.Equal(model, await File.ReadAllBytesAsync(target));
        lock (upstream.Ranges)
        {
            // Only the initial chunk-0 probe was sent before falling back cleanly.
            Assert.Single(upstream.Ranges);
        }
        Assert.Contains(logs, line => line.Contains("falling back to single-stream", StringComparison.OrdinalIgnoreCase));
        for (var i = 0; i < PackDownloader.ParallelConnections; i++)
            Assert.False(File.Exists($"{target}.part.c{i}"));
    }

    [Fact]
    public async Task Large_file_resumes_partial_parallel_chunks_and_verifies_sha256()
    {
        using var scratch = new Scratch();
        var upstream = new Upstream();
        var size = (int)PackDownloader.ParallelThresholdBytes; // 16 MB
        var model = Bytes(size, 123);
        upstream.Files["big.onnx"] = model;
        var file = new PackFile("big.onnx", size, Sha(model), $"https://huggingface.co/test/pack/resolve/{Commit}/big.onnx");
        var target = Path.Combine(scratch.Packs, "big.onnx");
        Directory.CreateDirectory(scratch.Packs);

        var chunkSize = size / PackDownloader.ParallelConnections;
        var partialBytes = 1_000_000;
        await File.WriteAllBytesAsync($"{target}.part.c0", model[..partialBytes]);
        await File.WriteAllBytesAsync($"{target}.part.c1", model[chunkSize..(chunkSize + partialBytes)]);

        var downloader = new PackDownloader(new HttpClient(upstream));
        var downloaded = await downloader.EnsureFile(file, target, (_, _, _) => { }, CancellationToken.None);

        Assert.True(downloaded);
        Assert.Equal(size, new FileInfo(target).Length);
        Assert.Equal(model, await File.ReadAllBytesAsync(target));
        lock (upstream.Ranges)
        {
            Assert.Equal(PackDownloader.ParallelConnections, upstream.Ranges.Count);
            Assert.Contains($"{partialBytes}-{chunkSize - 1}", upstream.Ranges);
            Assert.Contains($"{chunkSize + partialBytes}-{2 * chunkSize - 1}", upstream.Ranges);
            Assert.Contains($"{2 * chunkSize}-{3 * chunkSize - 1}", upstream.Ranges);
            Assert.Contains($"{3 * chunkSize}-{size - 1}", upstream.Ranges);
        }
        for (var i = 0; i < PackDownloader.ParallelConnections; i++)
            Assert.False(File.Exists($"{target}.part.c{i}"));
    }
}
