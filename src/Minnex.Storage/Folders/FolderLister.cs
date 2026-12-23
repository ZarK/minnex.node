using System.Diagnostics;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>Options of <see cref="FolderLister.ListAsync"/>.</summary>
public sealed class ListFolderOptions
{
    /// <summary>The backend; defaults to the one for this OS.</summary>
    public IListingBackend? Backend { get; init; }

    /// <summary>Include hidden files and folders. Default false.</summary>
    public bool IncludeHidden { get; init; }

    /// <summary>Leaves out a relative path. Called for folders before they are entered, and for files.</summary>
    public Func<string, bool, bool>? Ignore { get; init; }

    /// <summary>Folders read at the same time. Default 8.</summary>
    public int Concurrency { get; init; } = 8;

    /// <summary>Called after each folder with the files and folders listed so far.</summary>
    public Action<long, long>? OnProgress { get; init; }
}

/// <summary>
/// Lists the files below a folder without reading or downloading any of them (contracts/folder-scan.md, Listing).
/// Links are never followed. A folder that cannot be listed is reported, and nothing below it is checked.
/// </summary>
public static class FolderLister
{
    /// <summary>The backend for the running OS.</summary>
    public static IListingBackend DefaultBackend() =>
        OperatingSystem.IsWindows() ? new WindowsListingBackend() : new PosixListingBackend();

    sealed record FolderResult(string Relative, List<ListedFile> Files, List<string> Subfolders);

    /// <summary>
    /// Lists <paramref name="root"/>. Throws <see cref="FolderListingException"/> when the root is relative, missing,
    /// or not a folder: a disconnected drive is never an empty folder.
    /// </summary>
    public static async Task<FolderListing> ListAsync(string root, ListFolderOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ListFolderOptions();
        var watch = Stopwatch.StartNew();
        var backend = options.Backend ?? DefaultBackend();
        var p = PlatformPath.For(backend.Platform);
        if (!p.IsAbsolute(root))
        {
            throw new FolderListingException("relative-path", $"The folder must be an absolute path: {root}");
        }

        var absoluteRoot = p.Clean(root);
        var first = await backend.ReadFolderAsync(absoluteRoot, cancellationToken).ConfigureAwait(false);
        if (!first.Complete)
        {
            throw first.Code == "missing"
                ? new FolderListingException("missing", $"The folder {absoluteRoot} was not found. If it is on a drive, connect the drive and try again.")
                : new FolderListingException("not-a-folder", $"The folder {absoluteRoot} could not be listed: {first.Error}");
        }

        var volume = await backend.VolumeAsync(absoluteRoot, cancellationToken).ConfigureAwait(false);
        var listing = new FolderListing
        {
            Root = absoluteRoot,
            Platform = backend.Platform,
            FileSystem = volume.FileSystem,
            IdReliability = FolderKeys.IdReliabilityOf(volume.FileSystem),
            IgnoresCase = volume.IgnoresCase,
        };
        var visited = new HashSet<string>(StringComparer.Ordinal);
        long fileCount = 0, folderCount = 0;

        FolderResult? Handle(string relative, RawFolder folder)
        {
            if (!folder.Complete) return null;
            if (folder.FolderId is not null)
            {
                var key = $"{folder.VolumeId ?? ""}\n{folder.FolderId}";
                if (!visited.Add(key))
                {
                    listing.Warnings.Add(new ListingWarning("folder-loop", relative, "Skipped a folder that this listing already listed (a mount or link loop)."));
                    // Not listed: the scan does not check entries below it (the other view of the folder holds them).
                    listing.SkippedFolders.Add(relative);
                    return null;
                }
            }

            var files = new List<ListedFile>();
            var subfolders = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var seenNormalized = new HashSet<string>(StringComparer.Ordinal);
            var folderKeys = new HashSet<string>(StringComparer.Ordinal);
            var folderNormalized = new HashSet<string>(StringComparer.Ordinal);
            var entries = folder.Entries.ToList();
            entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var entry in entries)
            {
                var relativePath = FolderKeys.JoinPath(relative, entry.Name);
                if (entry.InvalidName)
                {
                    listing.Warnings.Add(new ListingWarning("name-not-unicode", relative, "Skipped a name that is not valid Unicode."));
                    continue;
                }

                if (entry.Type == EntryType.Link)
                {
                    listing.Links.Add(relativePath);
                    continue;
                }

                if (entry.Type == EntryType.Folder)
                {
                    var key = FolderKeys.PathKey(entry.Name, listing.IgnoresCase);
                    var normalized = FolderKeys.PathKey(entry.Name, false);
                    if (folderKeys.Contains(key))
                    {
                        // Two folder names with one key would merge into one folder of the journal: the first in ordinal order is it.
                        listing.Warnings.Add(folderNormalized.Contains(normalized)
                            ? new ListingWarning("names-collide-after-normalization", relativePath, "Skipped a folder whose name equals another after Unicode normalization.")
                            : new ListingWarning("names-collide-by-case", relativePath, "Skipped a folder whose name differs from another only in letter case."));
                        listing.SkippedFolders.Add(relativePath);
                        continue;
                    }

                    folderKeys.Add(key);
                    folderNormalized.Add(normalized);
                    if (FileAttributeRules.IsSystemFolderName(entry.Name)
                        || (!options.IncludeHidden && FileAttributeRules.IsHidden(entry.Name, entry.Attributes))
                        || options.Ignore?.Invoke(relativePath, true) == true)
                    {
                        listing.SkippedFolders.Add(relativePath);
                    }
                    else
                    {
                        subfolders.Add(relativePath);
                    }

                    continue;
                }

                if (entry.Type != EntryType.File) continue;
                // iCloud Drive stubs exist only on macOS; a ".<name>.icloud" file copied elsewhere is an ordinary file.
                var stub = backend.Platform == "darwin" ? FileAttributeRules.ICloudStubName(entry.Name) : null;
                var name = stub ?? entry.Name;
                var filePath = FolderKeys.JoinPath(relative, name);
                var fileKey = FolderKeys.PathKey(name, listing.IgnoresCase);
                var fileNormalized = FolderKeys.PathKey(name, false);
                if (seenKeys.Contains(fileKey))
                {
                    listing.Warnings.Add(seenNormalized.Contains(fileNormalized)
                        ? new ListingWarning("names-collide-after-normalization", filePath, "Skipped a file whose name equals another after Unicode normalization.")
                        : new ListingWarning("names-collide-by-case", filePath, "Skipped a file whose name differs from another only in letter case."));
                    listing.SkippedFiles.Add(filePath);
                    continue;
                }

                seenKeys.Add(fileKey);
                seenNormalized.Add(fileNormalized);
                if ((stub is null && !options.IncludeHidden && FileAttributeRules.IsHidden(entry.Name, entry.Attributes))
                    || options.Ignore?.Invoke(filePath, false) == true)
                {
                    listing.SkippedFiles.Add(filePath);
                    continue;
                }

                files.Add(ToListed(filePath, entry, stub is not null, folder.VolumeId));
            }

            return new FolderResult(relative, files, subfolders);
        }

        var results = new List<FolderResult>();
        var level = new List<string>();
        var rootResult = Handle("", first);
        if (rootResult is not null)
        {
            results.Add(rootResult);
            level = rootResult.Subfolders;
            fileCount += rootResult.Files.Count;
            folderCount++;
        }

        var concurrency = Math.Max(1, options.Concurrency);
        while (level.Count > 0)
        {
            // Read the level in parallel, then handle it in walk order, so that which of two views of one folder is
            // listed and which is skipped as a loop does not depend on timing.
            var raws = new RawFolder[level.Count];
            var current = level;
            await Parallel.ForEachAsync(
                Enumerable.Range(0, current.Count),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
                async (i, ct) => raws[i] = await backend.ReadFolderAsync(Under(p, absoluteRoot, current[i]), ct).ConfigureAwait(false)).ConfigureAwait(false);

            var next = new List<string>();
            for (var i = 0; i < current.Count; i++)
            {
                var relative = current[i];
                var raw = raws[i];
                if (!raw.Complete)
                {
                    var gone = raw.Code == "missing" && !await backend.ExistsAsync(Under(p, absoluteRoot, relative), cancellationToken).ConfigureAwait(false);
                    listing.UnlistedFolders.Add(new UnlistedFolder(relative, raw.Error ?? "The folder could not be listed.", gone));
                    listing.Warnings.Add(gone
                        ? new ListingWarning("folder-gone", relative, "A folder went away during the listing.")
                        : new ListingWarning("folder-not-listed", relative, "A folder could not be listed; nothing below it was checked."));
                    continue;
                }

                var r = Handle(relative, raw);
                if (r is null) continue;
                results.Add(r);
                next.AddRange(r.Subfolders);
                folderCount++;
                fileCount += r.Files.Count;
                options.OnProgress?.Invoke(fileCount, folderCount);
            }

            level = next;
        }

        foreach (var r in results)
        {
            listing.ListedFolders.Add(r.Relative);
            listing.Files.AddRange(r.Files);
        }

        listing.UnlistedFolders.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        listing.Complete = listing.UnlistedFolders.Count == 0;
        listing.Elapsed = watch.Elapsed;
        return listing;
    }

    internal static string Under(PlatformPath p, string root, string relative) =>
        relative.Length == 0 ? root : p.Join([root, .. relative.Split('/')]);

    static ListedFile ToListed(string filePath, RawEntry entry, bool stub, string? volumeId) => new()
    {
        Path = filePath,
        Size = stub ? 0 : entry.Size,
        ModifiedMs = entry.ModifiedMs,
        CreatedMs = entry.CreatedMs,
        FileId = stub ? null : entry.FileId,
        VolumeId = stub || entry.FileId is null ? null : volumeId,
        OnlineOnly = stub || FileAttributeRules.IsOnlineOnly(entry.Attributes, entry.Flags),
        SizeKnown = !stub,
        Attributes = entry.Attributes,
    };
}
