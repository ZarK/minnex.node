using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;

namespace Minnex.Storage.Tests;

/// <summary>contracts/fixtures/storage of minnex.core.</summary>
public class StorageFixtureTests
{
    [Fact]
    public void Fixtures_match_the_pinned_minnex_core_commit()
    {
        var pin = CoreFixtures.Load("PIN.json");
        var files = (JsonObject)pin["files"]!;
        Assert.Equal(40, pin["commit"]!.GetValue<string>().Length);
        Assert.True(files.Count >= 18);
        foreach (var (relative, hash) in files)
        {
            Assert.Equal(hash!.GetValue<string>(), CoreFixtures.Sha256(Path.Combine(CoreFixtures.Folder, relative)));
        }
    }

    static MinnexPathsInput Input(JsonNode input) => new()
    {
        App = input["app"]!.GetValue<string>(),
        Platform = input["platform"]!.GetValue<string>(),
        Home = input["home"]!.GetValue<string>(),
        Env = CoreFixtures.Env(input["env"]),
        Flag = CoreFixtures.Text(input["flag"]),
        Locations = input["locations"] is { } l ? LocationsFile.Parse(l) : null,
    };

    public static IEnumerable<object[]> PathCases => CoreFixtures.Cases("storage/paths.json");

    [Theory]
    [MemberData(nameof(PathCases))]
    public void Paths(FixtureCase c)
    {
        if (c["error"] is { } error)
        {
            var ex = Assert.Throws<MinnexPathsException>(() => MinnexStorage.Paths(Input(c["input"]!)));
            Assert.Equal(error.GetValue<string>(), ex.Code);
            return;
        }

        var paths = MinnexStorage.Paths(Input(c["input"]!));
        var expected = c["expected"]!;
        Assert.Equal(expected["data"]!.GetValue<string>(), paths.Data);
        Assert.Equal(expected["cache"]!.GetValue<string>(), paths.Cache);
        Assert.Equal(expected["logs"]!.GetValue<string>(), paths.Logs);
        Assert.Equal(expected["state"]!.GetValue<string>(), paths.State);
        Assert.Equal(expected["packs"]!.GetValue<string>(), paths.Packs);
        Assert.Equal(expected["apps"]!.GetValue<string>(), paths.Apps);
        Assert.Equal(expected["archive"]!.GetValue<string>(), paths.Archive);
        if (c["source"] is { } source) Assert.Equal(source.GetValue<string>(), MinnexStorage.DataSourceOf(Input(c["input"]!)).ContractName());
    }

    public static IEnumerable<object[]> ElectronCases => CoreFixtures.Cases("storage/electron.json");

    [Theory]
    [MemberData(nameof(ElectronCases))]
    public void Electron(FixtureCase c)
    {
        var input = Input(c["input"]!);
        var e = MinnexStorage.ElectronPathsOf(MinnexStorage.Paths(input), input.Platform);
        var expected = c["expected"]!;
        Assert.Equal(expected["data"]!.GetValue<string>(), e.Data);
        Assert.Equal(expected["userData"]!.GetValue<string>(), e.UserData);
        Assert.Equal(expected["sessionData"]!.GetValue<string>(), e.SessionData);
        Assert.Equal(expected["logs"]!.GetValue<string>(), e.Logs);
        Assert.Equal(expected["crashDumps"]!.GetValue<string>(), e.CrashDumps);
        Assert.Equal(expected["diskCache"]!.GetValue<string>(), e.DiskCache);
    }

    public static IEnumerable<object[]> LocationsFileCases => CoreFixtures.Cases("storage/locations-file.json");

    [Theory]
    [MemberData(nameof(LocationsFileCases))]
    public void LocationsFilePath(FixtureCase c) =>
        Assert.Equal(
            c["expected"]!.GetValue<string>(),
            MinnexStorage.LocationsFilePath(c["platform"]!.GetValue<string>(), CoreFixtures.Env(c["env"]), c["home"]!.GetValue<string>()));

    public static IEnumerable<object[]> SyncCases => CoreFixtures.Cases("storage/sync.json");

    [Theory]
    [MemberData(nameof(SyncCases))]
    public void Sync(FixtureCase c)
    {
        var paths = ((JsonObject)c["paths"]!).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
        var actual = MinnexStorage.SyncWarnings(paths, c["platform"]!.GetValue<string>(), CoreFixtures.Env(c["env"]), c["home"]!.GetValue<string>());
        var expected = ((JsonArray)c["expected"]!).Select(e => (e!["key"]!.GetValue<string>(), e["path"]!.GetValue<string>(), e["client"]!.GetValue<string>())).ToArray();
        Assert.Equal(expected, actual.Select(w => (w.Key, w.Path, w.Client)).ToArray());
    }

    public static IEnumerable<object[]> LocationCases => CoreFixtures.Cases("storage/location.json");

    [Theory]
    [MemberData(nameof(LocationCases))]
    public void Location(FixtureCase c)
    {
        var files = ((JsonArray?)c["files"] ?? []).Select(f => f!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var exists = ((JsonArray?)c["exists"] ?? []).Select(f => f!.GetValue<string>()).Concat(files).ToHashSet(StringComparer.Ordinal);
        var realpaths = ((JsonObject?)c["realpath"] ?? []).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
        var mounts = CoreFixtures.Text(c["mounts"]);
        var options = new DescribeLocationOptions
        {
            Platform = c["platform"]!.GetValue<string>(),
            Env = CoreFixtures.Env(c["env"]),
            Home = c["home"]!.GetValue<string>(),
            MsixPackageFamily = CoreFixtures.Text(c["msixPackageFamily"]),
            Exists = exists.Contains,
            IsFile = files.Contains,
            RealPath = p => realpaths.TryGetValue(p, out var real) ? real : throw new IOException($"ENOENT: {p}"),
            Mounts = () => mounts,
        };
        var path = c["path"]!.GetValue<string>();
        if (c["error"] is { } error)
        {
            Assert.Equal(error.GetValue<string>(), Assert.Throws<MinnexPathsException>(() => MinnexStorage.DescribeLocation(path, options)).Code);
            return;
        }

        var d = MinnexStorage.DescribeLocation(path, options);
        var expected = c["expected"]!;
        Assert.Equal(
            (expected["path"]!.GetValue<string>(), expected["kind"]!.GetValue<string>(), CoreFixtures.Text(expected["provider"]), CoreFixtures.Text(expected["root"]), expected["evidence"]!.GetValue<string>()),
            (d.Path, d.Kind.ContractName(), d.Provider, d.Root, d.Evidence.ContractName()));
    }

    [Fact]
    public void Location_fixtures_cover_every_kind_on_each_platform()
    {
        var cases = CoreFixtures.Cases("storage/location.json").Select(o => (FixtureCase)o[0]).Where(c => c["expected"] is not null).ToList();
        var seen = cases.Select(c => $"{c["platform"]}:{c["expected"]!["kind"]}").ToHashSet();
        foreach (var kind in new[] { "local", "sync", "network", "virtualized" }) Assert.Contains($"win32:{kind}", seen);
        foreach (var kind in new[] { "local", "sync", "network", "removable" })
        {
            Assert.Contains($"darwin:{kind}", seen);
            Assert.Contains($"linux:{kind}", seen);
        }
    }

    public static IEnumerable<object[]> WarningCases => CoreFixtures.Cases("storage/warning-text.json");

    [Theory]
    [MemberData(nameof(WarningCases))]
    public void WarningText(FixtureCase c)
    {
        var l = c["location"]!;
        var location = new LocationDescription(
            l["path"]!.GetValue<string>(),
            Enum.GetValues<LocationKind>().Single(k => k.ContractName() == l["kind"]!.GetValue<string>()),
            CoreFixtures.Text(l["provider"]),
            CoreFixtures.Text(l["root"]),
            Enum.GetValues<LocationEvidence>().Single(k => k.ContractName() == l["evidence"]!.GetValue<string>()));
        FolderSize? size = c["size"] is JsonObject s
            ? new FolderSize(s["bytes"]!.GetValue<long>(), s["files"]!.GetValue<long>(), s["complete"]!.GetValue<bool>(), CoreFixtures.Text(s["stoppedBy"]), s["skipped"]!.GetValue<long>())
            : null;
        Assert.Equal(CoreFixtures.Text(c["expected"]), MinnexStorage.LocationWarningText(c["key"]!.GetValue<string>(), c["path"]!.GetValue<string>(), location, size));
    }

    public static IEnumerable<object[]> OpenDataFolderCases => CoreFixtures.Cases("storage/open-data-folder.json");

    [Theory]
    [MemberData(nameof(OpenDataFolderCases))]
    public void OpenDataFolder(FixtureCase c)
    {
        var root = Directory.CreateTempSubdirectory("mxs-open-").FullName;
        try
        {
            var app = c["app"]!.GetValue<string>();
            var source = Enum.GetValues<DataSource>().Single(s => s.ContractName() == c["source"]!.GetValue<string>());
            var initial = c["initial"]!.GetValue<string>();
            var legacyDataFolders = c["legacyDataFolders"]?.GetValue<bool>() ?? false;
            var data = Path.Combine(root, "Minnex", "Photos");
            var state = Path.Combine(root, "State");
            if (initial == "directory")
            {
                Directory.CreateDirectory(data);
            }
            else if (initial == "file")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(data)!);
                File.WriteAllText(data, "not a directory");
            }

            var legacyFile = Path.Combine(state, "data-folders.json");
            if (legacyDataFolders)
            {
                Directory.CreateDirectory(state);
                var legacyJson = new JsonObject
                {
                    ["format"] = "minnex.data-folders/1",
                    ["folders"] = new JsonArray(Path.GetFullPath(data)),
                };
                File.WriteAllText(legacyFile, legacyJson.ToJsonString() + "\n");
            }

            if (c["error"] is { } error)
            {
                var ex = Assert.Throws<DataFolderException>(() => MinnexStorage.OpenDataFolder(app, data, source, state));
                Assert.Equal(error.GetValue<string>(), ex.Code);
                if (initial == "missing") Assert.False(Directory.Exists(data));
            }
            else
            {
                var expected = c["expected"]!;
                var created = MinnexStorage.OpenDataFolder(app, data, source, state);
                Assert.Equal(expected["created"]!.GetValue<bool>(), created);
                Assert.Equal(expected["exists"]!.GetValue<bool>(), Directory.Exists(data));
            }

            if (!legacyDataFolders)
            {
                Assert.False(File.Exists(legacyFile));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
