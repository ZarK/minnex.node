using System.Globalization;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>The online-only files of one provider that an import would read.</summary>
/// <param name="Provider">"Proton Drive", "iCloud Drive", ...; null when the files are in a folder of no known sync client.</param>
/// <param name="Root">The folder the provider covers, or the scanned root when there is no provider.</param>
/// <param name="Files">Files.</param>
/// <param name="Bytes">Bytes; a lower bound when <paramref name="UnknownSizeFiles"/> is not 0.</param>
/// <param name="UnknownSizeFiles">iCloud stubs, whose size is not known.</param>
public sealed record ProviderTotal(string? Provider, string Root, long Files, long Bytes, long UnknownSizeFiles);

/// <summary>A count of files and bytes.</summary>
public sealed record FileTotal(long Files, long Bytes);

/// <summary>What an import of a scan would read, and how much of it would be downloaded (Q14).</summary>
public sealed class ImportPlan
{
    /// <summary>The scanned root.</summary>
    public required string Root { get; init; }

    /// <summary>Files the import would read now: new, changed and moved-changed files that are not settling.</summary>
    public required FileTotal Read { get; init; }

    /// <summary>The local part of <see cref="Read"/>: nothing is downloaded.</summary>
    public required FileTotal Local { get; init; }

    /// <summary>The online-only part of <see cref="Read"/>: reading downloads them.</summary>
    public required FileTotal OnlineOnly { get; init; }

    /// <summary>iCloud stubs among the online-only files.</summary>
    public required long UnknownSizeFiles { get; init; }

    /// <summary>The online-only files by provider, largest first.</summary>
    public required IReadOnlyList<ProviderTotal> Providers { get; init; }

    /// <summary>Files left for a later scan because they are still being written.</summary>
    public required FileTotal Settling { get; init; }

    /// <summary>True when the app must ask before it reads: the import would download files.</summary>
    public bool NeedsConfirmation => OnlineOnly.Files > 0;

    /// <summary>"1,240 files, 38 GB, from iCloud Drive", or null when nothing is downloaded.</summary>
    public string? Text => NeedsConfirmation ? string.Join("; ", Providers.Select(ImportPlanner.ProviderText)) : null;
}

/// <summary>
/// What an import of a scan would read and how much of it would be downloaded, by provider (contracts/folder-scan.md,
/// Import plan and the online-only confirmation). Listing never downloads; reading an online-only file does.
/// </summary>
public static class ImportPlanner
{
    static string Count(long n, string one, string many) => $"{n.ToString("N0", CultureInfo.InvariantCulture)} {(n == 1 ? one : many)}";

    /// <summary>The confirmation text of one provider: "1,240 files, 38 GB, from iCloud Drive".</summary>
    public static string ProviderText(ProviderTotal total)
    {
        var size = total.UnknownSizeFiles > 0 ? $"at least {MinnexStorage.FormatBytes(total.Bytes)}" : MinnexStorage.FormatBytes(total.Bytes);
        return $"{Count(total.Files, "file", "files")}, {size}, from {total.Provider ?? total.Root}";
    }

    /// <summary>The import plan of a scan. <paramref name="location"/> defaults to the running process.</summary>
    public static ImportPlan Plan(ScanResult scan, DescribeLocationOptions? location = null)
    {
        var options = location ?? DescribeLocationOptions.Current();
        var p = PlatformPath.For(options.Platform);
        var rootLocation = MinnexStorage.DescribeLocation(scan.Root, options);
        var cache = new Dictionary<string, LocationDescription>(StringComparer.Ordinal);
        LocationDescription Locate(string relativeFolder)
        {
            // A sync client covers its whole folder, so every file below a synchronized root has the root's provider.
            if (rootLocation.Kind == LocationKind.Sync || relativeFolder.Length == 0) return rootLocation;
            if (!cache.TryGetValue(relativeFolder, out var found))
            {
                cache[relativeFolder] = found = MinnexStorage.DescribeLocation(FolderLister.Under(p, scan.Root, relativeFolder), options);
            }

            return found;
        }

        long readFiles = 0, readBytes = 0, localFiles = 0, localBytes = 0, onlineFiles = 0, onlineBytes = 0, unknown = 0, settlingFiles = 0, settlingBytes = 0;
        var providers = new List<(string Key, string? Provider, string Root, long Files, long Bytes, long Unknown)>();
        foreach (var d in scan.Decisions)
        {
            if (d.Outcome is not ("new" or "changed" or "moved-changed") || d.File is null) continue;
            var f = d.File;
            if (d.Settling)
            {
                settlingFiles++;
                settlingBytes += f.Size;
                continue;
            }

            readFiles++;
            readBytes += f.Size;
            if (!f.OnlineOnly)
            {
                localFiles++;
                localBytes += f.Size;
                continue;
            }

            onlineFiles++;
            onlineBytes += f.Size;
            if (!f.SizeKnown) unknown++;
            var where = Locate(FolderKeys.SplitPath(f.Path).Folder);
            var provider = where.Kind == LocationKind.Sync ? where.Provider : null;
            var root = provider is not null && where.Root is not null ? where.Root : scan.Root;
            var key = $"{provider ?? ""}\n{root}";
            var index = providers.FindIndex(t => t.Key == key);
            if (index < 0)
            {
                providers.Add((key, provider, root, 0, 0, 0));
                index = providers.Count - 1;
            }

            var t = providers[index];
            providers[index] = t with { Files = t.Files + 1, Bytes = t.Bytes + f.Size, Unknown = t.Unknown + (f.SizeKnown ? 0 : 1) };
        }

        var totals = providers
            .Select(t => new ProviderTotal(t.Provider, t.Root, t.Files, t.Bytes, t.Unknown))
            .OrderByDescending(t => t.Bytes)
            .ThenByDescending(t => t.Files)
            .ToList();
        return new ImportPlan
        {
            Root = scan.Root,
            Read = new FileTotal(readFiles, readBytes),
            Local = new FileTotal(localFiles, localBytes),
            OnlineOnly = new FileTotal(onlineFiles, onlineBytes),
            UnknownSizeFiles = unknown,
            Providers = totals,
            Settling = new FileTotal(settlingFiles, settlingBytes),
        };
    }
}
