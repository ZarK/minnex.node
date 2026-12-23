using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Storage.Tests;

/// <summary>contracts/fixtures/folder-scan of minnex.core.</summary>
public class FolderFixtureTests
{
    const string Root = "/fixture";
    const long Now = 1_800_000_000_000;

    static string[] Strings(JsonNode? node) => ((JsonArray?)node ?? []).Select(n => n!.GetValue<string>()).ToArray();

    [Theory]
    [InlineData("@eaDir")]
    [InlineData("#recycle")]
    [InlineData("#snapshot")]
    [InlineData("@Recycle")]
    [InlineData("@Recently-Snapshot")]
    [InlineData(".@__thumb")]
    [InlineData(".@__qini")]
    public void FoldersOfAStorageDeviceAreNotEntered(string name) => Assert.True(FileAttributeRules.IsSystemFolderName(name));

    public static IEnumerable<object[]> ListingCases => CoreFixtures.Cases("folder-scan/listing.json");

    [Theory]
    [MemberData(nameof(ListingCases))]
    public async Task Listing(FixtureCase c)
    {
        var tree = (JsonObject)c["tree"]!;
        var root = CoreFixtures.Text(tree["platform"]) == "win32" ? @"C:\fixture" : Root;
        var listing = await FolderLister.ListAsync(root, new ListFolderOptions
        {
            Backend = CoreFixtures.Backend(tree, root),
            IncludeHidden = c["options"]?["includeHidden"]?.GetValue<bool>() ?? false,
        });
        var expected = c["expected"]!;
        var files = ((JsonArray)expected["files"]!).Select(f => (f![0]!.GetValue<string>(), f[1]!.GetValue<bool>(), f[2]!.GetValue<bool>())).ToArray();
        Assert.Equal(files, listing.Files.Select(f => (f.Path, f.OnlineOnly, f.SizeKnown)).ToArray());
        Assert.Equal(Strings(expected["listedFolders"]), listing.ListedFolders);
        var unlisted = ((JsonArray?)expected["unlistedFolders"] ?? []).Select(u => (u![0]!.GetValue<string>(), u[1]!.GetValue<bool>())).ToArray();
        Assert.Equal(unlisted, listing.UnlistedFolders.Select(u => (u.Path, u.Gone)).ToArray());
        Assert.Equal(Strings(expected["skippedFolders"]), listing.SkippedFolders);
        Assert.Equal(Strings(expected["skippedFiles"]), listing.SkippedFiles);
        Assert.Equal(Strings(expected["links"]), listing.Links);
        var warnings = ((JsonArray)expected["warnings"]!).Select(w => (w![0]!.GetValue<string>(), w[1]!.GetValue<string>())).ToArray();
        Assert.Equal(warnings, listing.Warnings.Select(w => (w.Code, w.Path)).ToArray());
        Assert.Equal(expected["complete"]!.GetValue<bool>(), listing.Complete);
    }

    [Fact]
    public void Fixture_suites_have_their_cases()
    {
        Assert.True(ListingCases.Count() > 8);
        Assert.True(ScanCases.Count() > 15);
        Assert.True(PlanCases.Any());
        Assert.True(StableCases.Any());
    }

    static Func<string> Counter()
    {
        var n = 0;
        return () => $"new-{++n}";
    }

    /// <summary>A decision as the fixtures show it: without the file, and only the fields that are set.</summary>
    static string Shown(ScanDecision d)
    {
        var o = new JsonObject { ["outcome"] = d.Outcome, ["path"] = d.Path, ["entryId"] = d.EntryId };
        if (d.From is not null) o["from"] = d.From;
        if (d.Displaced is not null) o["displaced"] = d.Displaced;
        if (d.FoundAgain) o["foundAgain"] = true;
        if (d.Updated) o["updated"] = true;
        if (d.Settling) o["settling"] = true;
        return Canonical(o);
    }

    /// <summary>JSON with the keys in ordinal order, so that two objects compare by their content.</summary>
    static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"\"{p.Key}\":{Canonical(p.Value)}")) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    public static IEnumerable<object[]> ScanCases => CoreFixtures.Cases("folder-scan/scan.json");

    [Theory]
    [MemberData(nameof(ScanCases))]
    public async Task Scan(FixtureCase c)
    {
        var listing = await FolderLister.ListAsync(Root, new ListFolderOptions { Backend = CoreFixtures.Backend((JsonObject)c["tree"]!, Root) });
        var hashes = c["hashes"] as JsonObject;
        Func<ListedFile, CancellationToken, ValueTask<string?>>? hash = hashes is null
            ? null
            : (f, _) =>
            {
                if (f.OnlineOnly) throw new InvalidOperationException($"hashed an online-only file: {f.Path}");
                return ValueTask.FromResult(CoreFixtures.Text(hashes[f.Path]));
            };
        var result = await FolderScanner.ScanAsync(listing, CoreFixtures.Journal(Root, c["journal"]), new ScanOptions
        {
            NowMs = c["nowMs"]?.GetValue<long>() ?? Now,
            NewId = Counter(),
            Hash = hash,
        });
        var expected = c["expected"]!;
        var decisions = result.Decisions.Where(d => !(d.Outcome == "unchanged" && !d.Updated)).Select(Shown).ToArray();
        Assert.Equal(((JsonArray)expected["decisions"]!).Select(Canonical).ToArray(), decisions);

        if (expected["counts"] is JsonObject counts)
        {
            var actual = new Dictionary<string, int>
            {
                ["listed"] = result.Counts.Listed,
                ["onlineOnly"] = result.Counts.OnlineOnly,
                ["unchanged"] = result.Counts.Unchanged,
                ["new"] = result.Counts.New,
                ["changed"] = result.Counts.Changed,
                ["moved"] = result.Counts.Moved,
                ["missing"] = result.Counts.Missing,
                ["foundAgain"] = result.Counts.FoundAgain,
                ["vanished"] = result.Counts.Vanished,
                ["settling"] = result.Counts.Settling,
            };
            foreach (var (key, value) in counts) Assert.Equal((key, value!.GetValue<int>()), (key, actual[key]));
        }

        if (expected["renameCandidates"] is JsonArray renames)
        {
            Assert.Equal(
                renames.Select(r => (r!["newEntryId"]!.GetValue<string>(), r["missingEntryId"]!.GetValue<string>())).ToArray(),
                result.RenameCandidates.Select(r => (r.NewEntryId, r.MissingEntryId)).ToArray());
        }

        Assert.Equal(expected["complete"]?.GetValue<bool>() ?? true, result.Complete);
        if (expected["journal"] is JsonArray journal)
        {
            var want = journal.Select(j => (j![0]!.GetValue<string>(), j[1]!.GetValue<string>(), j[2]!.GetValue<string>())).OrderBy(t => t.Item1, StringComparer.Ordinal).ToArray();
            var got = result.Journal.Entries.Select(e => (e.Id, e.Path, e.State)).OrderBy(t => t.Id, StringComparer.Ordinal).ToArray();
            Assert.Equal(want, got);
        }
    }

    public static IEnumerable<object[]> PlanCases => CoreFixtures.Cases("folder-scan/plan.json");

    [Theory]
    [MemberData(nameof(PlanCases))]
    public async Task Plan(FixtureCase c)
    {
        var root = c["root"]!.GetValue<string>();
        var listing = await FolderLister.ListAsync(root, new ListFolderOptions { Backend = CoreFixtures.Backend((JsonObject)c["tree"]!, root, 1_700_000_000_000) });
        var scan = await FolderScanner.ScanAsync(listing, CoreFixtures.Journal(listing.Root, c["journal"]), new ScanOptions { NowMs = Now, NewId = Counter() });
        var l = c["location"]!;
        var plan = ImportPlanner.Plan(scan, new DescribeLocationOptions
        {
            Platform = l["platform"]!.GetValue<string>(),
            Env = CoreFixtures.Env(l["env"]),
            Home = l["home"]!.GetValue<string>(),
        });
        var expected = c["expected"]!;
        (long, long) Pair(JsonNode? n) => n is null ? (0, 0) : (n["files"]!.GetValue<long>(), n["bytes"]!.GetValue<long>());
        Assert.Equal(Pair(expected["read"]), (plan.Read.Files, plan.Read.Bytes));
        Assert.Equal(Pair(expected["local"]), (plan.Local.Files, plan.Local.Bytes));
        Assert.Equal(
            (Pair(expected["onlineOnly"]), expected["onlineOnly"]!["unknownSizeFiles"]!.GetValue<long>()),
            ((plan.OnlineOnly.Files, plan.OnlineOnly.Bytes), plan.UnknownSizeFiles));
        Assert.Equal(Pair(expected["settling"]), (plan.Settling.Files, plan.Settling.Bytes));
        var providers = ((JsonArray)expected["providers"]!)
            .Select(p => (CoreFixtures.Text(p![0]), p[1]!.GetValue<string>(), p[2]!.GetValue<long>(), p[3]!.GetValue<long>()))
            .ToArray();
        Assert.Equal(providers, plan.Providers.Select(p => (p.Provider, p.Root, p.Files, p.Bytes)).ToArray());
        Assert.Equal(expected["needsConfirmation"]!.GetValue<bool>(), plan.NeedsConfirmation);
        Assert.Equal(CoreFixtures.Text(expected["text"]), plan.Text);
    }

    public static IEnumerable<object[]> StableCases => CoreFixtures.Cases("folder-scan/stable.json");

    [Theory]
    [MemberData(nameof(StableCases))]
    public void Stable(FixtureCase c)
    {
        var file = c["file"]!;
        Assert.Equal(
            c["settling"]!.GetValue<bool>(),
            FolderKeys.IsSettling(file["modifiedMs"]!.GetValue<long>(), file["createdMs"]?.GetValue<long>(), c["nowMs"]!.GetValue<long>(), c["quietMs"]!.GetValue<long>()));
    }
}
