using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Tjalve.Minnex.Storage.Folders;

/// <summary>
/// The listing backend for Linux, macOS and other POSIX systems. Each entry's device, inode, type, size, times and
/// (macOS) file flags come from the stat calls of the C library (statx on Linux, stat/lstat on macOS), as in Minnex Photos
/// <c>UnixFileStatus.cs</c>. Ids follow the contract: the file id is the inode and the volume id the device number, as 16
/// hex digits, the same as the reference implementation; a file on another device than its folder has no id. On macOS the
/// flags come with the stat call, so a dataless file is found without running another program.
/// </summary>
public sealed class PosixListingBackend : IListingBackend
{
    /// <summary>Makes the backend for this OS, or for another POSIX platform name.</summary>
    public PosixListingBackend(string? platform = null) => Platform = platform ?? MinnexStorage.CurrentPlatform;

    /// <inheritdoc/>
    public string Platform { get; }

    static string Hex16(ulong value) => value.ToString("x16", CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ValueTask<RawFolder> ReadFolderAsync(string absolutePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadFolder(absolutePath));
    }

    static RawFolder ReadFolder(string absolutePath)
    {
        if (!UnixStat.TryGet(absolutePath, followLinks: true, out var folder, out var error))
        {
            return RawFolder.Failed(error == UnixStat.NoSuchEntry ? "missing" : "unreadable", $"{absolutePath} could not be read: {Marshal.GetPInvokeErrorMessage(error)}");
        }

        if (!folder.IsDirectory) return RawFolder.Failed("unreadable", $"{absolutePath} is not a folder.");
        IEnumerable<string> names;
        try
        {
            names = Directory.EnumerateFileSystemEntries(absolutePath).Select(Path.GetFileName).ToList()!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RawFolder.Failed(ex is DirectoryNotFoundException ? "missing" : "unreadable", ex.Message);
        }

        var entries = new List<RawEntry>();
        foreach (var name in names)
        {
            var path = absolutePath.EndsWith('/') ? absolutePath + name : $"{absolutePath}/{name}";
            if (!UnixStat.TryGet(path, followLinks: false, out var status, out var entryError))
            {
                // A name that is not valid UTF-8 reaches .NET with U+FFFD, a name that is not on the disk.
                if (name.Contains('�', StringComparison.Ordinal) && entryError == UnixStat.NoSuchEntry)
                {
                    entries.Add(new RawEntry { Name = name, InvalidName = true });
                }

                // Otherwise gone since the folder was read.
                continue;
            }

            var type = status.IsSymbolicLink ? EntryType.Link : status.IsDirectory ? EntryType.Folder : status.IsRegular ? EntryType.File : EntryType.Other;
            entries.Add(new RawEntry
            {
                Name = name,
                Type = type,
                Size = type == EntryType.File ? status.Size : 0,
                ModifiedMs = status.ModifiedMs,
                CreatedMs = status.BirthMs,
                Flags = status.Flags,
                FileId = status.Device == folder.Device && status.Inode > 0 ? Hex16(status.Inode) : null,
            });
        }

        return RawFolder.Listed(Hex16(folder.Device), Hex16(folder.Inode), entries);
    }

    /// <inheritdoc/>
    public ValueTask<VolumeFacts> VolumeAsync(string root, CancellationToken cancellationToken)
    {
        var fileSystem = "unknown";
        try
        {
            var real = RealPaths.Resolve(root);
            // On Linux and macOS the drive of a path is the mount that holds it.
            fileSystem = FolderKeys.FileSystemName(new DriveInfo(real).DriveFormat);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unknown file system: file ids are not used.
        }

        return ValueTask.FromResult(new VolumeFacts(fileSystem, CaseProbe.IgnoresCase(root, Platform)));
    }

    /// <inheritdoc/>
    public ValueTask<bool> ExistsAsync(string absolutePath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Directory.Exists(absolutePath));
}

/// <summary>The stat calls of the C library on Linux and macOS (from Minnex Photos <c>UnixFileStatus.cs</c>).</summary>
internal static class UnixStat
{
    public const int NoSuchEntry = 2;

    public readonly record struct Status(ulong Device, ulong Inode, uint Mode, long Size, long ModifiedMs, long? BirthMs, uint Flags)
    {
        public bool IsDirectory => (Mode & 0xF000) == 0x4000;

        public bool IsSymbolicLink => (Mode & 0xF000) == 0xA000;

        public bool IsRegular => (Mode & 0xF000) == 0x8000;
    }

    const int CurrentDirectory = -100;
    const int NoFollow = 0x100;
    const int NoAutomount = 0x800;
    const int LinuxStatxSize = 256;
    const int MacStatSize = 144;
    const uint StatxInode = 0x00000100;
    const uint StatxBirthTime = 0x00000800;
    const uint StatxRequest = 0x000007FF | StatxBirthTime;

    static bool IsMacX64 => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    /// <summary>The status of a path, of the link itself unless <paramref name="followLinks"/>. On failure, the errno.</summary>
    public static unsafe bool TryGet(string path, bool followLinks, out Status status, out int error)
    {
        status = default;
        if (OperatingSystem.IsLinux())
        {
            var buffer = stackalloc byte[LinuxStatxSize];
            if (LinuxStatx(CurrentDirectory, path, NoAutomount | (followLinks ? 0 : NoFollow), StatxRequest, buffer) != 0)
            {
                error = Marshal.GetLastPInvokeError();
                return false;
            }

            status = ParseLinuxStatx(new ReadOnlySpan<byte>(buffer, LinuxStatxSize));
        }
        else if (OperatingSystem.IsMacOS())
        {
            var buffer = stackalloc byte[MacStatSize];
            var result = (IsMacX64, followLinks) switch
            {
                (true, true) => MacStatX64(path, buffer),
                (true, false) => MacLstatX64(path, buffer),
                (false, true) => MacStat(path, buffer),
                (false, false) => MacLstat(path, buffer),
            };
            if (result != 0)
            {
                error = Marshal.GetLastPInvokeError();
                return false;
            }

            status = ParseMacStat(new ReadOnlySpan<byte>(buffer, MacStatSize));
        }
        else
        {
            error = 38; // ENOSYS: no stat layout for this platform.
            return false;
        }

        error = 0;
        return true;
    }

    /// <summary>A Linux device number as glibc's makedev encodes it, which is st_dev in Node.js.</summary>
    public static ulong LinuxDevice(uint major, uint minor) =>
        (((ulong)major & 0xfffff000) << 32) | (((ulong)major & 0xfff) << 8) | (((ulong)minor & 0xffffff00) << 12) | ((ulong)minor & 0xff);

    public static Status ParseLinuxStatx(ReadOnlySpan<byte> statx)
    {
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(statx);
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(statx[28..]);
        var inode = (mask & StatxInode) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(statx[32..]) : 0;
        var size = BinaryPrimitives.ReadInt64LittleEndian(statx[40..]);
        long? birth = (mask & StatxBirthTime) != 0 ? ToMs(BinaryPrimitives.ReadInt64LittleEndian(statx[80..]), BinaryPrimitives.ReadUInt32LittleEndian(statx[88..])) : null;
        var modified = ToMs(BinaryPrimitives.ReadInt64LittleEndian(statx[112..]), BinaryPrimitives.ReadUInt32LittleEndian(statx[120..]));
        var major = BinaryPrimitives.ReadUInt32LittleEndian(statx[136..]);
        var minor = BinaryPrimitives.ReadUInt32LittleEndian(statx[140..]);
        return new Status(LinuxDevice(major, minor), inode, mode, size, modified, birth is > 0 ? birth : null, 0);
    }

    public static Status ParseMacStat(ReadOnlySpan<byte> stat)
    {
        // dev_t st_dev; mode_t st_mode; nlink_t; ino64_t st_ino; uid, gid, rdev; four timespecs from offset 32
        // (access, modification, change, birth); off_t st_size; blkcnt_t; blksize_t; uint32_t st_flags.
        var device = BinaryPrimitives.ReadUInt32LittleEndian(stat);
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(stat[4..]);
        var inode = BinaryPrimitives.ReadUInt64LittleEndian(stat[8..]);
        var modified = ToMs(BinaryPrimitives.ReadInt64LittleEndian(stat[48..]), BinaryPrimitives.ReadInt64LittleEndian(stat[56..]));
        var birthSeconds = BinaryPrimitives.ReadInt64LittleEndian(stat[80..]);
        var birthNanoseconds = BinaryPrimitives.ReadInt64LittleEndian(stat[88..]);
        var size = BinaryPrimitives.ReadInt64LittleEndian(stat[96..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(stat[116..]);
        long? birth = birthSeconds > 0 || (birthSeconds == 0 && birthNanoseconds > 0) ? ToMs(birthSeconds, birthNanoseconds) : null;
        return new Status(device, inode, mode, size, modified, birth, flags);
    }

    /// <summary>Integer UTC milliseconds of a Unix time, rounded down.</summary>
    static long ToMs(long seconds, long nanoseconds) => (seconds * 1000) + (nanoseconds / 1_000_000);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern unsafe int LinuxStatx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* buffer);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern unsafe int MacStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern unsafe int MacLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern unsafe int MacStatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern unsafe int MacLstatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);
}
