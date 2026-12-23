using System.Text;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>The type of a folder entry. A link is never followed.</summary>
public enum EntryType
{
    /// <summary>A regular file, also a cloud placeholder.</summary>
    File,

    /// <summary>A folder.</summary>
    Folder,

    /// <summary>A symbolic link, a junction, or another name-surrogate reparse point.</summary>
    Link,

    /// <summary>A device, a pipe, a socket.</summary>
    Other,
}

/// <summary>What a listing backend reports for one entry of a folder. Nothing is opened to read it.</summary>
public sealed record RawEntry
{
    /// <summary>The name.</summary>
    public required string Name { get; init; }

    /// <summary>The type.</summary>
    public EntryType Type { get; init; } = EntryType.File;

    /// <summary>The size in bytes of a file; 0 for other types.</summary>
    public long Size { get; init; }

    /// <summary>UTC milliseconds since 1970.</summary>
    public long ModifiedMs { get; init; }

    /// <summary>UTC milliseconds since 1970, or null when the file system keeps no creation time.</summary>
    public long? CreatedMs { get; init; }

    /// <summary>Windows file attributes; 0 on other systems.</summary>
    public uint Attributes { get; init; }

    /// <summary>The Windows reparse tag of a reparse point; 0 otherwise.</summary>
    public uint ReparseTag { get; init; }

    /// <summary>The BSD file flags on macOS (st_flags); 0 elsewhere.</summary>
    public uint Flags { get; init; }

    /// <summary>The file id on its volume as lowercase hex; null when the platform gives none.</summary>
    public string? FileId { get; init; }

    /// <summary>True when the name is not valid Unicode (a byte name on Linux, a lone surrogate on Windows).</summary>
    public bool InvalidName { get; init; }
}

/// <summary>One folder as a backend lists it: its entries, or why it could not be listed.</summary>
public sealed record RawFolder
{
    /// <summary>True when the folder was listed completely.</summary>
    public required bool Complete { get; init; }

    /// <summary>The volume of the folder after any link at its own path; null when the platform gives none.</summary>
    public string? VolumeId { get; init; }

    /// <summary>The file id of the folder itself, for the loop check; null when the platform gives none.</summary>
    public string? FolderId { get; init; }

    /// <summary>The entries of a complete listing.</summary>
    public IReadOnlyList<RawEntry> Entries { get; init; } = [];

    /// <summary><c>missing</c> or <c>unreadable</c> for an incomplete listing.</summary>
    public string? Code { get; init; }

    /// <summary>Why the folder could not be listed.</summary>
    public string? Error { get; init; }

    /// <summary>A complete listing.</summary>
    public static RawFolder Listed(string? volumeId, string? folderId, IReadOnlyList<RawEntry> entries) =>
        new() { Complete = true, VolumeId = volumeId, FolderId = folderId, Entries = entries };

    /// <summary>A folder that could not be listed: <c>missing</c> or <c>unreadable</c>.</summary>
    public static RawFolder Failed(string code, string error) => new() { Complete = false, Code = code, Error = error };
}

/// <summary>The file system facts of a listing root.</summary>
/// <param name="FileSystem">ntfs, refs, apfs, hfsplus, ext4, xfs, btrfs, zfs, fat32, exfat, smb or unknown.</param>
/// <param name="IgnoresCase">Whether names that differ only in letter case are the same file.</param>
public sealed record VolumeFacts(string FileSystem, bool IgnoresCase);

/// <summary>Lists folders for <see cref="FolderLister.ListAsync"/>. The Windows, POSIX and fixture backends implement it.</summary>
public interface IListingBackend
{
    /// <summary><c>win32</c>, <c>darwin</c>, <c>linux</c> or another platform name. Decides the path forms.</summary>
    string Platform { get; }

    /// <summary>Lists one folder without opening any file.</summary>
    ValueTask<RawFolder> ReadFolderAsync(string absolutePath, CancellationToken cancellationToken);

    /// <summary>The file system of the root and whether it ignores case.</summary>
    ValueTask<VolumeFacts> VolumeAsync(string root, CancellationToken cancellationToken);

    /// <summary>Whether a folder exists (a check after a listing failed).</summary>
    ValueTask<bool> ExistsAsync(string absolutePath, CancellationToken cancellationToken);
}

/// <summary>One file of a listing.</summary>
public sealed record ListedFile
{
    /// <summary>Relative to the root, with <c>/</c> separators.</summary>
    public required string Path { get; init; }

    /// <summary>The size in bytes; 0 for an iCloud stub.</summary>
    public long Size { get; init; }

    /// <summary>UTC milliseconds.</summary>
    public long ModifiedMs { get; init; }

    /// <summary>UTC milliseconds, or null.</summary>
    public long? CreatedMs { get; init; }

    /// <summary>The file id, or null.</summary>
    public string? FileId { get; init; }

    /// <summary>The volume id, or null.</summary>
    public string? VolumeId { get; init; }

    /// <summary>The bytes are not on this device: reading the file makes the sync client download it.</summary>
    public bool OnlineOnly { get; init; }

    /// <summary>False for an iCloud <c>.&lt;name&gt;.icloud</c> stub, whose size is not known without reading it.</summary>
    public bool SizeKnown { get; init; } = true;

    /// <summary>The Windows attributes.</summary>
    public uint Attributes { get; init; }
}

/// <summary>A folder that could not be listed.</summary>
/// <param name="Path">Relative path.</param>
/// <param name="Error">Why.</param>
/// <param name="Gone">True when it went away during the listing.</param>
public sealed record UnlistedFolder(string Path, string Error, bool Gone);

/// <summary>Something the listing left out or could not do.</summary>
/// <param name="Code">name-not-unicode, names-collide-by-case, names-collide-after-normalization, folder-not-listed, folder-gone or folder-loop.</param>
/// <param name="Path">Relative path of the folder or file.</param>
/// <param name="Message">For people.</param>
public sealed record ListingWarning(string Code, string Path, string Message);

/// <summary>A listing of a folder and everything below it (contracts/folder-scan.md, Listing).</summary>
public sealed class FolderListing
{
    /// <summary>The absolute root that was listed.</summary>
    public required string Root { get; init; }

    /// <summary>The platform of the backend.</summary>
    public required string Platform { get; init; }

    /// <summary>The root's file system.</summary>
    public required string FileSystem { get; init; }

    /// <summary>How much a matching file id proves: strong, weak or unusable.</summary>
    public required string IdReliability { get; init; }

    /// <summary>Whether the file system ignores case.</summary>
    public required bool IgnoresCase { get; init; }

    /// <summary>Files in walk order: folders by depth then name, each folder's files by name (ordinal).</summary>
    public List<ListedFile> Files { get; } = [];

    /// <summary>Relative paths of the folders listed completely, "" for the root, in walk order.</summary>
    public List<string> ListedFolders { get; } = [];

    /// <summary>Folders that could not be listed: nothing below them was checked.</summary>
    public List<UnlistedFolder> UnlistedFolders { get; } = [];

    /// <summary>Folders that were not entered: hidden, system, ignored, a name collision or a loop.</summary>
    public List<string> SkippedFolders { get; } = [];

    /// <summary>Files the listing saw but left out (hidden, ignored, a name collision).</summary>
    public List<string> SkippedFiles { get; } = [];

    /// <summary>Links (files and folders) that were not followed.</summary>
    public List<string> Links { get; } = [];

    /// <summary>Warnings in the order they were found.</summary>
    public List<ListingWarning> Warnings { get; } = [];

    /// <summary>True when every folder that was entered was listed completely.</summary>
    public bool Complete { get; internal set; } = true;

    /// <summary>How long the listing took.</summary>
    public TimeSpan Elapsed { get; internal set; }
}

/// <summary>A listing that cannot start or go on. The message says what is wrong and what to do.</summary>
public sealed class FolderListingException : Exception
{
    /// <summary>Makes the exception.</summary>
    public FolderListingException(string code, string message) : base(message) => Code = code;

    /// <summary>relative-path, missing, not-a-folder or invalid-journal.</summary>
    public string Code { get; }
}

/// <summary>Attribute rules of the folder-scan contract.</summary>
public static class FileAttributeRules
{
    /// <summary>FILE_ATTRIBUTE_HIDDEN.</summary>
    public const uint Hidden = 0x2;

    /// <summary>FILE_ATTRIBUTE_SYSTEM.</summary>
    public const uint System = 0x4;

    /// <summary>FILE_ATTRIBUTE_DIRECTORY.</summary>
    public const uint Directory = 0x10;

    /// <summary>FILE_ATTRIBUTE_REPARSE_POINT.</summary>
    public const uint ReparsePoint = 0x400;

    /// <summary>FILE_ATTRIBUTE_OFFLINE.</summary>
    public const uint Offline = 0x1000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN.</summary>
    public const uint RecallOnOpen = 0x40000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.</summary>
    public const uint RecallOnDataAccess = 0x400000;

    /// <summary>The attributes that say a file's bytes are not on this device.</summary>
    public const uint OnlineOnlyAttributes = Offline | RecallOnOpen | RecallOnDataAccess;

    /// <summary>The bit of a reparse tag that says the reparse point names another file: a link.</summary>
    public const uint NameSurrogate = 0x20000000;

    /// <summary>macOS SF_DATALESS.</summary>
    public const uint Dataless = 0x40000000;

    static readonly HashSet<string> SystemFolders = new(StringComparer.Ordinal)
    {
        ".spotlight-v100", ".trashes", ".documentrevisions-v100", ".fseventsd", "system volume information", "$recycle.bin", "lost+found",
        // Synology and QNAP keep their thumbnails, recycle bins and snapshots in the shares.
        "@eadir", "#recycle", "#snapshot", "@recycle", "@recently-snapshot", ".@__thumb", ".@__qini",
    };

    /// <summary>
    /// Whether an entry's bytes are online only. A cloud reparse tag alone does not say so: a file that the sync client
    /// has downloaded keeps its tag but has none of these attributes, and reading it downloads nothing.
    /// </summary>
    public static bool IsOnlineOnly(uint attributes, uint flags) => (attributes & OnlineOnlyAttributes) != 0 || (flags & Dataless) != 0;

    /// <summary>Whether a reparse tag is a link (a symbolic link, a junction, or another name surrogate).</summary>
    public static bool IsLinkTag(uint tag) => (tag & NameSurrogate) != 0;

    /// <summary>Folder names that belong to the operating system. They are never entered.</summary>
    public static bool IsSystemFolderName(string name)
    {
        var lower = name.ToLowerInvariant();
        return SystemFolders.Contains(lower) || lower.StartsWith(".trash-", StringComparison.Ordinal);
    }

    /// <summary>Hidden: a name that starts with ".", or the Windows hidden or system attribute.</summary>
    public static bool IsHidden(string name, uint attributes) => name.StartsWith('.') || (attributes & (Hidden | System)) != 0;

    /// <summary>The name of the file that an iCloud Drive stub <c>.&lt;name&gt;.icloud</c> stands for, or null.</summary>
    public static string? ICloudStubName(string name) =>
        name.Length > ".icloud".Length + 1 && name.StartsWith('.') && name.EndsWith(".icloud", StringComparison.Ordinal)
            ? name[1..^".icloud".Length]
            : null;
}

/// <summary>Path keys and time rules of the folder-scan contract.</summary>
public static class FolderKeys
{
    /// <summary>The key of a relative path or name: Unicode NFC, and upper case where the file system ignores case.</summary>
    public static string PathKey(string relativePath, bool ignoresCase)
    {
        var normalized = relativePath.IsNormalized(NormalizationForm.FormC) ? relativePath : relativePath.Normalize(NormalizationForm.FormC);
        return ignoresCase ? normalized.ToUpperInvariant() : normalized;
    }

    /// <summary>The folder ("" at the root) and the name of a relative path.</summary>
    public static (string Folder, string Name) SplitPath(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? ("", relativePath) : (relativePath[..slash], relativePath[(slash + 1)..]);
    }

    /// <summary>A folder and a name joined with <c>/</c>.</summary>
    public static string JoinPath(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    /// <summary>
    /// Whether two modification times are equal. On FAT32 and exFAT a difference of up to 2 seconds is equal, and so is
    /// one of one hour (within 2 seconds), the shift of a daylight-saving change.
    /// </summary>
    public static bool TimesEqual(long left, long right, string fileSystem)
    {
        if (left == right) return true;
        if (fileSystem is not ("fat32" or "exfat")) return false;
        var difference = Math.Abs(left - right);
        return difference <= 2000 || Math.Abs(difference - 3_600_000) <= 2000;
    }

    /// <summary>How much a matching file id proves on a file system: strong, weak or unusable.</summary>
    public static string IdReliabilityOf(string fileSystem) => fileSystem switch
    {
        "ntfs" or "refs" or "apfs" => "strong",
        "ext4" or "xfs" or "btrfs" or "zfs" or "hfsplus" or "smb" => "weak",
        _ => "unusable",
    };

    /// <summary>A contract file system name from a driver or mount type name.</summary>
    public static string FileSystemName(string type) => type.ToLowerInvariant() switch
    {
        "ntfs" or "ntfs3" => "ntfs",
        "refs" => "refs",
        "apfs" => "apfs",
        "hfs" or "hfs+" or "hfsplus" => "hfsplus",
        "ext4" or "ext3" or "ext2" => "ext4",
        "xfs" => "xfs",
        "btrfs" => "btrfs",
        "zfs" => "zfs",
        "fat32" or "fat" or "fat16" or "fat12" or "msdos" or "vfat" => "fat32",
        "exfat" => "exfat",
        "smbfs" or "cifs" or "smb2" or "smb3" or "nfs" or "nfs4" => "smb",
        _ => "unknown",
    };

    /// <summary>
    /// Whether a file is still settling: its modification or creation time is less than <paramref name="quietMs"/>
    /// before <paramref name="nowMs"/>. A time after <paramref name="nowMs"/> does not count.
    /// </summary>
    public static bool IsSettling(long modifiedMs, long? createdMs, long nowMs, long quietMs = 10_000)
    {
        bool Recent(long? t) => t is { } v && v <= nowMs && nowMs - v < quietMs;
        return Recent(modifiedMs) || Recent(createdMs);
    }
}
