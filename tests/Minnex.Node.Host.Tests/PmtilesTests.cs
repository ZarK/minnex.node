using System.Net;
using Minnex.Node.Host.Packs;
using Minnex.Node.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Minnex.Node.Host.Tests;

/// <summary>Maps made on this computer from a build, and the packs that a recipe makes.</summary>
public class PmtilesTests
{
    [Fact]
    public void Tile_ids_follow_the_specification()
    {
        Assert.Equal(0UL, Pmtiles.TileId(0, 0, 0));
        Assert.Equal(1UL, Pmtiles.TileId(1, 0, 0));
        Assert.Equal(2UL, Pmtiles.TileId(1, 0, 1));
        Assert.Equal(3UL, Pmtiles.TileId(1, 1, 1));
        Assert.Equal(4UL, Pmtiles.TileId(1, 1, 0));
        Assert.Equal(5UL, Pmtiles.TileId(2, 0, 0));
        Assert.Equal(19_078_479UL, Pmtiles.TileId(12, 3423, 1763));
    }

    [Fact]
    public void A_directory_reads_back()
    {
        PmtilesEntry[] entries = [new(0, 0, 100, 1), new(5, 100, 50, 3), new(9, 150, 10, 1), new(12, 0, 100, 1)];
        Assert.Equal(entries, Pmtiles.ReadDirectory(Pmtiles.WriteDirectory(entries), 2));
    }

    [Fact]
    public void A_large_directory_goes_into_leaves_and_reads_back()
    {
        var entries = Enumerable.Range(0, 60_000).Select(i => new PmtilesEntry((ulong)(i * 3), (ulong)(i * 7919L), (uint)(i % 500 + 1), 1)).ToArray();
        var (root, leaves) = Pmtiles.BuildDirectories(entries);
        Assert.True(root.Length <= PmtilesHeader.RootMaximum);
        Assert.NotEmpty(leaves);
        var read = Pmtiles.ReadDirectory(root, 2).SelectMany(p => Pmtiles.ReadDirectory(leaves[(int)p.Offset..(int)(p.Offset + p.Length)], 2)).ToArray();
        Assert.Equal(entries, read);
    }

    [Fact]
    public async Task A_box_keeps_its_tiles_with_their_bytes_and_nothing_more()
    {
        var build = MakeBuild(4);
        await using var server = await Server.Start(build);
        var root = Directory.CreateTempSubdirectory("minnex-pmtiles-").FullName;
        var target = Path.Combine(root, "made.pmtiles");

        var bytes = 0L;
        await new PmtilesExtractor(new HttpClient()).Extract(server.Url, 4, 54, 31, 71, 3, target, (done, _) => bytes = done, default);

        var made = File.ReadAllBytes(target);
        var header = PmtilesHeader.Read(made);
        Assert.Equal(3, header.MaxZoom);
        var tiles = Read(made, header);
        var expected = new Dictionary<ulong, string>();
        for (var z = 0; z <= 3; z++)
        {
            var (x0, y0) = Pmtiles.TileOf(4, 71, z);
            var (x1, y1) = Pmtiles.TileOf(31, 54, z);
            for (var x = x0; x <= x1; x++)
            {
                for (var y = y0; y <= y1; y++) expected[Pmtiles.TileId(z, x, y)] = TileText(Pmtiles.TileId(z, x, y));
            }
        }
        Assert.Equal(expected.OrderBy(p => p.Key), tiles.OrderBy(p => p.Key));
        Assert.Equal(expected.Count, (int)header.AddressedTiles);
        Assert.Equal((long)header.DataLength, bytes);
        Assert.True(server.BytesServed < build.Length, "only the box comes over the network");
    }

    [Fact]
    public async Task A_stopped_extract_continues_where_it_stopped()
    {
        var build = MakeBuild(4);
        await using var server = await Server.Start(build);
        var root = Directory.CreateTempSubdirectory("minnex-pmtiles-").FullName;
        var target = Path.Combine(root, "made.pmtiles");
        var extractor = new PmtilesExtractor(new HttpClient());
        await extractor.Extract(server.Url, -180, -85, 180, 85, 4, target, (_, _) => { }, default);
        var whole = File.ReadAllBytes(target);

        File.Delete(target);
        File.WriteAllBytes(target + ".part", whole[..(whole.Length - 100)]);
        var first = long.MaxValue;
        await extractor.Extract(server.Url, -180, -85, 180, 85, 4, target, (done, _) => first = Math.Min(first, done), default);
        Assert.Equal(whole, File.ReadAllBytes(target));
        Assert.True(first > 0, "the bytes on disk stay");
    }

    [Fact]
    public async Task A_part_file_of_another_build_is_not_mixed_in()
    {
        await using var server = await Server.Start(MakeBuild(4));
        var root = Directory.CreateTempSubdirectory("minnex-pmtiles-").FullName;
        var target = Path.Combine(root, "made.pmtiles");
        var extractor = new PmtilesExtractor(new HttpClient());
        await extractor.Extract(server.Url, -180, -85, 180, 85, 4, target, (_, _) => { }, default);
        var whole = File.ReadAllBytes(target);

        File.Delete(target);
        var other = (byte[])whole.Clone();
        other[20]++;
        File.WriteAllBytes(target + ".part", other[..(whole.Length - 100)]);
        await extractor.Extract(server.Url, -180, -85, 180, 85, 4, target, (_, _) => { }, default);
        Assert.Equal(whole, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task A_build_that_is_active_is_not_made_again()
    {
        await using var server = await Server.Start(MakeBuild(2), dated: "20261030");
        var root = Directory.CreateTempSubdirectory("minnex-packs-").FullName;
        var pack = Manifest("map-test", $"{server.Base}/{{date}}.pmtiles", [4, 54, 31, 71], 2, "test.pmtiles");
        var time = new FixedTime(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        var store = new PackStore(root, [pack], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null, time: time);

        await store.Install("map-test", null, null, default);
        var served = server.BytesServed;
        var again = await store.Install("map-test", null, null, default);
        Assert.Equal("installed", again.State);
        Assert.Equal(served, server.BytesServed);
        Assert.False(Directory.Exists(Path.Combine(root, "packs", ".staging")));
    }

    [Fact]
    public async Task A_recipe_takes_no_files_from_a_folder()
    {
        var root = Directory.CreateTempSubdirectory("minnex-packs-").FullName;
        var pack = Manifest("map-test", "https://example.org/x", [4, 54, 31, 71], 2, "test.pmtiles");
        var store = new PackStore(root, [pack], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null);
        var refused = await Assert.ThrowsAsync<PackException>(() => store.Install("map-test", null, null, default, from: root));
        Assert.Equal("local_file_refused", refused.Code);
    }

    [Fact]
    public async Task A_recipe_records_an_ordinary_pinned_manifest_with_the_build_date()
    {
        var build = MakeBuild(3);
        await using var server = await Server.Start(build, dated: "20261030");
        var root = Directory.CreateTempSubdirectory("minnex-packs-").FullName;
        var pack = Manifest("map-test", $"{server.Base}/{{date}}.pmtiles", [4, 54, 31, 71], 2, "test.pmtiles");
        var time = new FixedTime(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        var store = new PackStore(root, [pack], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null, time: time);

        var view = await store.Install("map-test", null, null, default);

        Assert.Equal("installed", view.State);
        Assert.Equal("20261030", view.Active);
        // The store reads this manifest with the rules of any other; here its url is the loopback of the test server.
        var installed = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(view.Path!, "minnex.pack.json")))!;
        Assert.Null(installed["recipe"]);
        Assert.Equal("20261030", (string?)installed["version"]);
        Assert.Matches("^[0-9a-f]{64}$", (string?)installed["files"]![0]!["sha256"]);
        Assert.Equal($"{server.Base}/20261030.pmtiles", (string?)installed["files"]![0]!["url"]);
        Assert.True(File.Exists(Path.Combine(view.Path!, "test.pmtiles")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "packs"), "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_recipe_without_a_box_takes_the_publisher_file_as_it_is_now()
    {
        var file = "the newest file"u8.ToArray();
        await using var server = await Server.Start(file);
        var root = Directory.CreateTempSubdirectory("minnex-packs-").FullName;
        var pack = Manifest("data-test", server.Url, null, null, "data.zip");
        var store = new PackStore(root, [pack], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null);

        var view = await store.Install("data-test", null, null, default);
        Assert.Equal("installed", view.State);
        Assert.Equal(file, File.ReadAllBytes(Path.Combine(view.Path!, "data.zip")));
    }

    [Fact]
    public async Task A_publisher_without_a_recent_build_is_a_failed_install()
    {
        await using var server = await Server.Start(MakeBuild(1), dated: "20200101");
        var root = Directory.CreateTempSubdirectory("minnex-packs-").FullName;
        var pack = Manifest("map-test", $"{server.Base}/{{date}}.pmtiles", [4, 54, 31, 71], 1, "test.pmtiles");
        var store = new PackStore(root, [pack], new HttpClient(), env: name => name == PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null);

        var failed = await Assert.ThrowsAsync<PackException>(() => store.Install("map-test", null, null, default));
        Assert.Equal("download_failed", failed.Code);
        Assert.Equal("failed", store.Get("map-test").Install?.Phase);
    }

    static PackManifest Manifest(string id, string from, double[]? box, int? zoom, string path)
    {
        var read = PackManifest.Read(System.Text.Encoding.UTF8.GetBytes($$"""
            { "format": "minnex.pack/1", "id": "{{id}}", "version": "latest", "title": "Test", "kind": "map", "engine": "files", "capabilities": ["map.tiles"], "origin": "upstream",
              "source": { "publisher": "Test", "homepage": "https://example.org/", "revision": "the newest build" },
              "license": { "spdx": "MIT", "url": "https://example.org/", "commercial": "allowed", "limits": [], "attribution": null, "acceptance": "none" },
              "files": [{ "path": "{{path}}", "bytes": 1000, "url": "https://example.org/x" }], "recipe": { "from": "https://example.org/x" } }
            """));
        // The test server is on loopback, which a manifest of the catalog may not name.
        return read with { Recipe = new PackRecipe(from, box, zoom) };
    }

    static string TileText(ulong id) => $"tile {id} {new string('x', (int)(id % 37))}";

    /// <summary>A build of every tile up to a zoom level, whose bytes name the tile.</summary>
    static byte[] MakeBuild(int maxZoom)
    {
        var ids = new List<ulong>();
        for (var z = 0; z <= maxZoom; z++)
        {
            for (uint x = 0; x < 1u << z; x++)
            {
                for (uint y = 0; y < 1u << z; y++) ids.Add(Pmtiles.TileId(z, x, y));
            }
        }
        ids.Sort();
        using var data = new MemoryStream();
        var entries = new List<PmtilesEntry>();
        foreach (var id in ids)
        {
            var tile = System.Text.Encoding.UTF8.GetBytes(TileText(id));
            entries.Add(new PmtilesEntry(id, (ulong)data.Position, (uint)tile.Length, 1));
            data.Write(tile);
        }
        var (root, leaves) = Pmtiles.BuildDirectories(entries);
        byte[] metadata = [];
        using (var packed = new MemoryStream())
        {
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) gzip.Write("{}"u8);
            metadata = packed.ToArray();
        }
        var header = new PmtilesHeader
        {
            RootOffset = PmtilesHeader.Size, RootLength = (ulong)root.Length,
            MetadataOffset = PmtilesHeader.Size + (ulong)root.Length, MetadataLength = (ulong)metadata.Length,
            LeafOffset = PmtilesHeader.Size + (ulong)root.Length + (ulong)metadata.Length, LeafLength = (ulong)leaves.Length,
            DataOffset = PmtilesHeader.Size + (ulong)root.Length + (ulong)metadata.Length + (ulong)leaves.Length, DataLength = (ulong)data.Length,
            AddressedTiles = (ulong)ids.Count, TileEntries = (ulong)ids.Count, TileContents = (ulong)ids.Count,
            Clustered = 1, InternalCompression = 2, TileCompression = 1, TileType = 1, MinZoom = 0, MaxZoom = (byte)maxZoom,
        };
        return [.. header.ToBytes(), .. root, .. metadata, .. leaves, .. data.ToArray()];
    }

    /// <summary>The tiles of an archive, by a plain reader of the format.</summary>
    static Dictionary<ulong, string> Read(byte[] archive, PmtilesHeader header)
    {
        var tiles = new Dictionary<ulong, string>();
        void Walk(byte[] directory)
        {
            foreach (var entry in Pmtiles.ReadDirectory(directory, 2))
            {
                if (entry.RunLength == 0)
                {
                    Walk(archive[(int)(header.LeafOffset + entry.Offset)..(int)(header.LeafOffset + entry.Offset + entry.Length)]);
                    continue;
                }
                var text = System.Text.Encoding.UTF8.GetString(archive, (int)(header.DataOffset + entry.Offset), (int)entry.Length);
                for (ulong run = 0; run < entry.RunLength; run++) tiles[entry.TileId + run] = text;
            }
        }
        Walk(archive[(int)header.RootOffset..(int)(header.RootOffset + header.RootLength)]);
        return tiles;
    }

    sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>A file on loopback with range requests, optionally at one dated name only.</summary>
    sealed class Server : IAsyncDisposable
    {
        WebApplication _app = null!;
        long _served;
        public string Base { get; private set; } = "";
        public string Url => $"{Base}/build.pmtiles";
        public long BytesServed => Interlocked.Read(ref _served);

        public static async Task<Server> Start(byte[] file, string? dated = null)
        {
            var server = new Server();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.Run(async context =>
            {
                if (dated is not null && !context.Request.Path.Value!.Contains(dated))
                {
                    context.Response.StatusCode = 404;
                    return;
                }
                if (HttpMethods.IsHead(context.Request.Method)) return;
                var range = context.Request.Headers.Range.ToString();
                if (range.Length == 0)
                {
                    await context.Response.Body.WriteAsync(file);
                    return;
                }
                var parts = range["bytes=".Length..].Split('-');
                var first = int.Parse(parts[0]);
                var last = Math.Min(int.Parse(parts[1]), file.Length - 1);
                context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                context.Response.Headers.ContentRange = $"bytes {first}-{last}/{file.Length}";
                Interlocked.Add(ref server._served, last - first + 1);
                await context.Response.Body.WriteAsync(file.AsMemory(first, last - first + 1));
            });
            await app.StartAsync();
            server._app = app;
            server.Base = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
