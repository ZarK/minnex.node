using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>
/// The Windows listing backend. Each folder is listed through one handle with GetFileInformationByHandleEx
/// (FILE_ID_EXTD_DIR_INFO, or FILE_ID_BOTH_DIR_INFO and a 64-bit id on file systems without 128-bit ids), which gives
/// every entry's attributes, reparse tag, size, times and file id, and FILE_ID_INFO for the volume serial number: the
/// calls of Minnex Photos <c>FileSystemListing.cs</c> and of the reference implementation, so the ids are the same.
/// Nothing but the folder is opened, so nothing is downloaded, and paths use the <c>\\?\</c> form at any length.
/// </summary>
public sealed partial class WindowsListingBackend : IListingBackend
{
    const uint FileListDirectory = 0x0001;
    const uint ShareAll = 0x0001 | 0x0002 | 0x0004;
    const uint OpenExisting = 3;
    const uint BackupSemantics = 0x02000000;
    const int FileIdBothDirectoryInfo = 10;
    const int FileIdBothDirectoryRestartInfo = 11;
    const int FileIdInfo = 18;
    const int FileIdExtdDirectoryInfo = 19;
    const int FileIdExtdDirectoryRestartInfo = 20;
    const int ErrorNoMoreFiles = 18;
    const int BufferSize = 64 * 1024;

    static readonly HashSet<int> NotFound = [2, 3, 21, 53, 67, 161];

    /// <inheritdoc/>
    public string Platform => "win32";

    /// <summary>The <c>\\?\</c> form of an absolute path: <c>\\?\C:\x</c>, <c>\\?\UNC\server\share\x</c>.</summary>
    internal static string Namespaced(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    /// <inheritdoc/>
    public ValueTask<RawFolder> ReadFolderAsync(string absolutePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadFolder(absolutePath));
    }

    static RawFolder Fail(int error) =>
        RawFolder.Failed(NotFound.Contains(error) ? "missing" : "unreadable", new Win32Exception(error).Message);

    static unsafe RawFolder ReadFolder(string absolutePath)
    {
        using var handle = CreateFileW(Namespaced(absolutePath), FileListDirectory, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return Fail(Marshal.GetLastPInvokeError());
        // The handle follows links, so these are the ids of the folder that is listed.
        var ids = ReadIdInfo(handle);
        var entries = new List<RawEntry>();
        var buffer = new byte[BufferSize];
        var extended = true;
        var first = true;
        fixed (byte* pointer = buffer)
        {
            while (true)
            {
                var informationClass = extended
                    ? (first ? FileIdExtdDirectoryRestartInfo : FileIdExtdDirectoryInfo)
                    : (first ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo);
                if (!GetFileInformationByHandleEx(handle, informationClass, (IntPtr)pointer, BufferSize))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorNoMoreFiles) return RawFolder.Listed(ids?.VolumeId, ids?.FileId, entries);
                    if (extended && first && error is 87 or 50 or 124)
                    {
                        // File systems without 128-bit ids (FAT32, exFAT, some network shares) give 64-bit ids.
                        extended = false;
                        continue;
                    }

                    return Fail(error);
                }

                first = false;
                ReadEntries(buffer, extended, entries);
            }
        }
    }

    static void ReadEntries(byte[] buffer, bool extended, List<RawEntry> entries)
    {
        var offset = 0;
        while (true)
        {
            var span = buffer.AsSpan(offset);
            var next = BinaryPrimitives.ReadInt32LittleEndian(span);
            var created = BinaryPrimitives.ReadInt64LittleEndian(span[8..]);
            var modified = BinaryPrimitives.ReadInt64LittleEndian(span[24..]);
            var size = BinaryPrimitives.ReadInt64LittleEndian(span[40..]);
            var attributes = BinaryPrimitives.ReadUInt32LittleEndian(span[56..]);
            var nameLength = BinaryPrimitives.ReadInt32LittleEndian(span[60..]);
            var eaSizeOrTag = BinaryPrimitives.ReadUInt32LittleEndian(span[64..]);
            uint tag;
            string fileId;
            int nameOffset;
            if (extended)
            {
                tag = BinaryPrimitives.ReadUInt32LittleEndian(span[68..]);
                fileId = Convert.ToHexStringLower(span.Slice(72, 16));
                nameOffset = 88;
            }
            else
            {
                // In FILE_ID_BOTH_DIR_INFO the EaSize field holds the reparse tag of a reparse point.
                tag = (attributes & FileAttributeRules.ReparsePoint) != 0 ? eaSizeOrTag : 0;
                fileId = BinaryPrimitives.ReadUInt64LittleEndian(span[96..]).ToString("x16", CultureInfo.InvariantCulture);
                nameOffset = 104;
            }

            var name = MemoryMarshal.Cast<byte, char>(span.Slice(nameOffset, nameLength)).ToString();
            if (name is not ("." or ".."))
            {
                var directory = (attributes & FileAttributeRules.Directory) != 0;
                var link = (attributes & FileAttributeRules.ReparsePoint) != 0 && FileAttributeRules.IsLinkTag(tag);
                entries.Add(new RawEntry
                {
                    Name = name,
                    Type = link ? EntryType.Link : directory ? EntryType.Folder : EntryType.File,
                    Size = directory ? 0 : size,
                    ModifiedMs = FileTimeToMs(modified) ?? 0,
                    CreatedMs = FileTimeToMs(created),
                    Attributes = attributes,
                    ReparseTag = tag,
                    FileId = fileId,
                    InvalidName = HasLoneSurrogate(name),
                });
            }

            if (next == 0) return;
            offset += next;
        }
    }

    /// <summary>FILETIME (100 ns since 1601) to integer milliseconds since 1970; null for 0 or less.</summary>
    internal static long? FileTimeToMs(long fileTime) => fileTime <= 0 ? null : (fileTime / 10_000) - 11_644_473_600_000;

    static bool HasLoneSurrogate(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }

            if (char.IsLowSurrogate(c)) return true;
        }

        return false;
    }

    static unsafe (string VolumeId, string FileId)? ReadIdInfo(SafeFileHandle handle)
    {
        // FILE_ID_INFO: the 64-bit volume serial number and the 128-bit file id.
        var info = stackalloc byte[24];
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, (IntPtr)info, 24)) return null;
        var span = new ReadOnlySpan<byte>(info, 24);
        return (BinaryPrimitives.ReadUInt64LittleEndian(span).ToString("x16", CultureInfo.InvariantCulture), Convert.ToHexStringLower(span.Slice(8, 16)));
    }

    /// <inheritdoc/>
    public ValueTask<VolumeFacts> VolumeAsync(string root, CancellationToken cancellationToken)
    {
        var fileSystem = "unknown";
        try
        {
            var driveRoot = PlatformPath.Win32.Root(root);
            if (driveRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                fileSystem = "smb";
            }
            else
            {
                var drive = new DriveInfo(driveRoot);
                fileSystem = drive.DriveType == DriveType.Network ? "smb" : FolderKeys.FileSystemName(drive.DriveFormat);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unknown file system: file ids are not used.
        }

        return ValueTask.FromResult(new VolumeFacts(fileSystem, CaseProbe.IgnoresCase(root, "win32")));
    }

    /// <inheritdoc/>
    public ValueTask<bool> ExistsAsync(string absolutePath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Directory.Exists(Namespaced(absolutePath)));

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, IntPtr buffer, uint size);
}

/// <summary>
/// Whether a file system ignores letter case: the root, or an entry of it, is looked up with its case changed.
/// Without a letter to change, the platform's rule applies (Linux does not ignore case).
/// </summary>
internal static class CaseProbe
{
    static string? SwapCase(string name)
    {
        if (!name.Any(char.IsLetter)) return null;
        var swapped = new string(name.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToArray());
        return swapped == name ? null : swapped;
    }

    static bool ExistsAt(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    public static bool IgnoresCase(string root, string platform)
    {
        var p = PlatformPath.For(platform);
        var name = p.Basename(root);
        var swapped = SwapCase(name);
        if (swapped is not null && p.Dirname(root) != root) return ExistsAt(p.Join(p.Dirname(root), swapped));
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                if (SwapCase(Path.GetFileName(entry)) is { } s) return ExistsAt(p.Join(root, s));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall through to the platform's rule.
        }

        return platform != "linux";
    }
}
