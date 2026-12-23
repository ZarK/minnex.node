namespace Tjalve.Minnex.Storage.Folders;

/// <summary>One folder of a fixture tree: its entries, or the error it gives (<c>missing</c>, <c>unreadable</c>).</summary>
public sealed record FixtureFolder(IReadOnlyList<RawEntry>? Entries, string? Error = null);

/// <summary>
/// A listing backend over a fixture tree, for tests and the contract fixtures of minnex.core. Folders are keyed by
/// their path relative to the root ("" is the root). A folder entry whose folder is not in the tree is an empty folder.
/// </summary>
public sealed class FixtureListingBackend : IListingBackend
{
    readonly string root;
    readonly IReadOnlyDictionary<string, FixtureFolder> folders;
    readonly IReadOnlyDictionary<string, string> folderIds;
    readonly string? volumeId;
    readonly VolumeFacts volume;

    /// <summary>Makes the backend.</summary>
    public FixtureListingBackend(
        string root,
        IReadOnlyDictionary<string, FixtureFolder> folders,
        string platform = "linux",
        string fileSystem = "ext4",
        bool ignoresCase = false,
        string? volumeId = null,
        IReadOnlyDictionary<string, string>? folderIds = null)
    {
        this.root = root;
        this.folders = folders;
        this.folderIds = folderIds ?? new Dictionary<string, string>();
        this.volumeId = volumeId;
        Platform = platform;
        volume = new VolumeFacts(fileSystem, ignoresCase);
    }

    /// <inheritdoc/>
    public string Platform { get; }

    string Relative(string absolutePath) => absolutePath == root ? "" : absolutePath[(root.Length + 1)..].Replace('\\', '/');

    /// <inheritdoc/>
    public ValueTask<RawFolder> ReadFolderAsync(string absolutePath, CancellationToken cancellationToken)
    {
        var rel = Relative(absolutePath);
        folders.TryGetValue(rel, out var folder);
        if (folder?.Error is { } error) return ValueTask.FromResult(RawFolder.Failed(error, $"fixture: {error}"));
        var id = folderIds.TryGetValue(rel, out var given) ? given : $"folder:{rel}";
        return ValueTask.FromResult(RawFolder.Listed(volumeId, id, folder?.Entries ?? []));
    }

    /// <inheritdoc/>
    public ValueTask<VolumeFacts> VolumeAsync(string root, CancellationToken cancellationToken) => ValueTask.FromResult(volume);

    /// <inheritdoc/>
    public ValueTask<bool> ExistsAsync(string absolutePath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(folders.TryGetValue(Relative(absolutePath), out var folder) && folder.Error != "missing");
}
