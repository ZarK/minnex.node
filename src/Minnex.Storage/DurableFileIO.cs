using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Tjalve.Minnex.Storage;

/// <summary>Native Copy-on-Write reflink strategy detected for a directory.</summary>
public enum CowReflinkStrategy
{
    /// <summary>Volume does not support native Copy-on-Write reflinks.</summary>
    None,

    /// <summary>macOS APFS direct <c>clonefile(2)</c> syscall.</summary>
    DarwinCloneFile,

    /// <summary>Linux Btrfs / XFS / bcachefs <c>ioctl(FICLONE)</c> syscall.</summary>
    LinuxFiclone,

    /// <summary>Windows ReFS / Dev Drive <c>FSCTL_DUPLICATE_EXTENTS_TO_FILE</c>.</summary>
    WindowsDuplicateExtents,
}

/// <summary>Result of probing Copy-on-Write reflink support on a directory.</summary>
/// <param name="Supported">Whether native Copy-on-Write reflinks are supported.</param>
/// <param name="Strategy">The detected native CoW strategy.</param>
public sealed record CowProbeResult(bool Supported, CowReflinkStrategy Strategy);

/// <summary>
/// Injectable filesystem operations used by durable JSON writes and <see cref="MigrationSnapshot"/> so tests
/// and chaos suites can deterministically inject <c>ENOSPC</c>, <c>EIO</c>, lock contention, and custom sync hooks.
/// </summary>
public sealed class MigrationFsOps
{
    /// <summary>Creates a directory and any missing parents.</summary>
    public Action<string>? CreateDirectory { get; init; }

    /// <summary>Opens a file handle for durable read/write operations.</summary>
    public Func<string, FileMode, FileAccess, FileShare, SafeFileHandle>? OpenHandle { get; init; }

    /// <summary>Flushes a file handle to stable storage (<c>RandomAccess.FlushToDisk</c>).</summary>
    public Action<SafeFileHandle>? FlushToDisk { get; init; }

    /// <summary>Atomically renames a file or directory, replacing the destination if it is a file.</summary>
    public Action<string, string, bool>? MoveFile { get; init; }

    /// <summary>Atomically moves a directory.</summary>
    public Action<string, string>? MoveDirectory { get; init; }

    /// <summary>Deletes a file if it exists.</summary>
    public Action<string>? DeleteFile { get; init; }

    /// <summary>Recursively deletes a directory if it exists.</summary>
    public Action<string>? DeleteDirectory { get; init; }

    /// <summary>Fsyncs a directory on POSIX so renames and unlinks survive power loss.</summary>
    public Action<string>? FsyncDirectory { get; init; }

    /// <summary>Clones a file using native OS Copy-on-Write reflinks.</summary>
    public Action<string, string, CowReflinkStrategy>? CloneFile { get; init; }

    /// <summary>Probes native OS Copy-on-Write reflink support for a directory.</summary>
    public Func<string, CowProbeResult>? ProbeCow { get; init; }

    /// <summary>Returns available free bytes for the volume containing the given path.</summary>
    public Func<string, long>? GetAvailableFreeBytes { get; init; }

    /// <summary>Applies POSIX mode bits (masked to <c>0o777</c>) on non-Windows systems.</summary>
    public Action<string, int>? SetUnixMode { get; init; }

    /// <summary>Called before reading/writing a streaming chunk to allow test fault injection.</summary>
    public Action<string, long, int>? BeforeStreamWrite { get; init; }
}

/// <summary>
/// Durable atomic file &amp; JSON writer, POSIX directory fsync, native CoW reflink syscalls
/// (macOS APFS <c>clonefile</c>, Linux <c>ioctl(FICLONE)</c>, Windows ReFS <c>FSCTL_DUPLICATE_EXTENTS_TO_FILE</c>),
/// and volume free-space queries with zero third-party dependencies.
/// </summary>
public static partial class DurableFileIO
{
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // POSIX errno values shared across macOS & Linux.
    const int ErrnoPerm = 1;
    const int ErrnoNoEnt = 2;
    const int ErrnoIntr = 4;
    const int ErrnoIo = 5;
    const int ErrnoBadf = 9;
    const int ErrnoAcces = 13;
    const int ErrnoBusy = 16;
    const int ErrnoExist = 17;
    const int ErrnoXdev = 18;
    const int ErrnoIsDir = 21;
    const int ErrnoInval = 22;
    const int ErrnoNotTy = 25;
    const int ErrnoNoSpc = 28;
    const int ErrnoRoFs = 30;
    const int ErrnoMacNotSup = 45;
    const int ErrnoMacOpNotSupp = 102;
    const int ErrnoMacNoSys = 78;
    const int ErrnoLinuxOpNotSupp = 95;
    const int ErrnoLinuxNoSys = 38;

    // Linux ioctl FICLONE: _IOW(0x94, 9, int)
    const nuint LinuxFiClone = 0x40049409;

    // Windows ReFS / volume constants.
    const uint FileSupportsBlockRefcounting = 0x08000000;
    const uint FsctlDuplicateExtentsToFile = 0x00098344;
    const uint FsctlGetIntegrityInformation = 0x0009027C;
    const uint FsctlSetSparse = 0x000900C4;
    const int FileEndOfFileInfoClass = 6;
    const uint WinGenericRead = 0x80000000;
    const uint WinShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    const uint WinOpenExisting = 3;
    const uint WinBackupSemantics = 0x02000000;
    const int WinErrorInvalidFunction = 1;
    const int WinErrorNotSameDevice = 17;
    const int WinErrorNotSupported = 50;
    const int WinErrorInvalidParameter = 87;
    const int WinErrorDiskFull = 112;
    const long MaxWindowsExtentChunkBytes = 2L * 1024 * 1024 * 1024; // 2 GiB (< 4 GiB ReFS single-call limit)

    /// <summary>Serializes a <see cref="JsonNode"/> using wire-compatible 2-space LF formatting with trailing newline.</summary>
    public static string FormatJson(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.ToJsonString(WireJsonOptions) + "\n";
    }

    /// <summary>
    /// Syncs a directory entry to stable storage on POSIX so renames and unlinks survive power loss.
    /// Retries <c>EINTR</c> and safely ignores OS/filesystem-unsupported directory fsync errors
    /// while always surfacing <c>EIO</c> and <c>ENOSPC</c>.
    /// </summary>
    public static void FsyncDirectory(string directoryPath)
    {
        if (OperatingSystem.IsWindows()) return;
        if (string.IsNullOrEmpty(directoryPath)) return;

        var fd = PosixOpen(directoryPath, 0 /* O_RDONLY */, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (IsIgnoredDirFsyncErrno(errno) || errno == ErrnoNoEnt) return;
            throw CreateErrnoIOException($"open({directoryPath}) for fsync failed", errno);
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (PosixFsync(fd) == 0) return;
                var errno = Marshal.GetLastPInvokeError();
                if (errno == ErrnoIntr && attempt < 3) continue;
                if (IsIgnoredDirFsyncErrno(errno)) return;
                throw CreateErrnoIOException($"fsync({directoryPath}) failed", errno);
            }
        }
        finally
        {
            _ = PosixClose(fd);
        }
    }

    /// <summary>
    /// Writes bytes durably and atomically:
    /// temp file (<c>CreateNew</c>) -&gt; write -&gt; <see cref="RandomAccess.FlushToDisk"/> -&gt; close -&gt;
    /// atomic <see cref="File.Move(string, string, bool)"/> -&gt; POSIX directory fsync.
    /// On failure, cleans up the temporary file so the destination is never torn.
    /// </summary>
    public static void WriteBytesDurable(string filePath, ReadOnlySpan<byte> bytes, int? unixMode = null, MigrationFsOps? fsOps = null)
    {
        var fullPath = Path.GetFullPath(filePath);
        var parent = Path.GetDirectoryName(fullPath)!;
        EnsureDirectory(parent, fsOps);

        var temp = $"{fullPath}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}.tmp";
        var renamed = false;
        try
        {
            using (var handle = OpenFileHandle(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, fsOps))
            {
                if (bytes.Length > 0)
                {
                    RandomAccess.Write(handle, bytes, 0);
                }

                FlushHandle(handle, fsOps);
            }

            if (unixMode is { } mode)
            {
                SetUnixModeSafe(temp, mode, fsOps);
            }

            MoveFileWithRetry(temp, fullPath, overwrite: true, fsOps);
            renamed = true;
            SyncDirectory(parent, fsOps);
        }
        finally
        {
            if (!renamed)
            {
                TryDeleteFile(temp, fsOps);
            }
        }
    }

    /// <summary>Writes UTF-8 text (without BOM) durably and atomically.</summary>
    public static void WriteTextDurable(string filePath, string content, int? unixMode = null, MigrationFsOps? fsOps = null) =>
        WriteBytesDurable(filePath, Utf8NoBom.GetBytes(content), unixMode, fsOps);

    /// <summary>Writes formatted JSON durably and atomically (2-space indent, LF, trailing newline).</summary>
    public static void WriteJsonAtomic(string filePath, JsonNode value, int? unixMode = null, MigrationFsOps? fsOps = null) =>
        WriteTextDurable(filePath, FormatJson(value), unixMode, fsOps);

    /// <summary>
    /// Probes native Copy-on-Write reflink support on the volume containing <paramref name="directoryPath"/>
    /// using a 4 KiB probe file inside the directory. Surfaces real <c>ENOSPC</c> and <c>EIO</c> errors.
    /// </summary>
    public static CowProbeResult ProbeCowReflink(string directoryPath, MigrationFsOps? fsOps = null, bool forceStreamingFallback = false)
    {
        if (forceStreamingFallback)
        {
            return new CowProbeResult(false, CowReflinkStrategy.None);
        }

        if (fsOps?.ProbeCow is { } customProbe)
        {
            return customProbe(directoryPath);
        }

        EnsureDirectory(directoryPath, fsOps);

        if (OperatingSystem.IsWindows())
        {
            if (!WindowsVolumeSupportsBlockRefcounting(directoryPath))
            {
                return new CowProbeResult(false, CowReflinkStrategy.None);
            }
        }

        var suffix = $"{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        var probeSrc = Path.Combine(directoryPath, $".cow-probe-src-{suffix}");
        var probeDst = Path.Combine(directoryPath, $".cow-probe-dst-{suffix}");

        try
        {
            var payload = new byte[4096];
            Array.Fill(payload, (byte)0x4D);
            using (var handle = OpenFileHandle(probeSrc, FileMode.CreateNew, FileAccess.Write, FileShare.None, fsOps))
            {
                RandomAccess.Write(handle, payload, 0);
            }

            if (OperatingSystem.IsMacOS())
            {
                if (TryDarwinCloneFile(probeSrc, probeDst, out var errno))
                {
                    return new CowProbeResult(true, CowReflinkStrategy.DarwinCloneFile);
                }

                if (IsCowUnsupportedPosixErrno(errno))
                {
                    return new CowProbeResult(false, CowReflinkStrategy.None);
                }

                throw CreateErrnoIOException($"clonefile probe failed in {directoryPath}", errno);
            }

            if (OperatingSystem.IsLinux())
            {
                if (TryLinuxFiclone(probeSrc, probeDst, fsOps, out var errno))
                {
                    return new CowProbeResult(true, CowReflinkStrategy.LinuxFiclone);
                }

                if (IsCowUnsupportedPosixErrno(errno))
                {
                    return new CowProbeResult(false, CowReflinkStrategy.None);
                }

                throw CreateErrnoIOException($"ioctl(FICLONE) probe failed in {directoryPath}", errno);
            }

            if (OperatingSystem.IsWindows())
            {
                if (TryWindowsDuplicateExtents(probeSrc, probeDst, fsOps, out var winError))
                {
                    return new CowProbeResult(true, CowReflinkStrategy.WindowsDuplicateExtents);
                }

                if (IsCowUnsupportedWinError(winError))
                {
                    return new CowProbeResult(false, CowReflinkStrategy.None);
                }

                throw CreateWin32IOException($"FSCTL_DUPLICATE_EXTENTS_TO_FILE probe failed in {directoryPath}", winError);
            }

            return new CowProbeResult(false, CowReflinkStrategy.None);
        }
        finally
        {
            TryDeleteFile(probeSrc, fsOps);
            TryDeleteFile(probeDst, fsOps);
        }
    }

    /// <summary>
    /// Zero-write CoW capability hint used during tight-disk rollback when a manifest already recorded <c>cow-reflink</c>.
    /// </summary>
    internal static CowProbeResult? TryZeroWriteCowHint(string directoryPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var format = new DriveInfo(RealPaths.Resolve(directoryPath)).DriveFormat;
                if (format.Equals("apfs", StringComparison.OrdinalIgnoreCase))
                {
                    return new CowProbeResult(true, CowReflinkStrategy.DarwinCloneFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            if (WindowsVolumeSupportsBlockRefcounting(directoryPath))
            {
                return new CowProbeResult(true, CowReflinkStrategy.WindowsDuplicateExtents);
            }
        }

        return null;
    }

    /// <summary>Clones a file using the detected native CoW strategy, applies mode bits, and flushes to disk.</summary>
    internal static void CloneFileCow(string sourcePath, string destinationPath, int unixMode, CowReflinkStrategy strategy, MigrationFsOps? fsOps)
    {
        if (fsOps?.CloneFile is { } customClone)
        {
            customClone(sourcePath, destinationPath, strategy);
            SetUnixModeSafe(destinationPath, unixMode, fsOps);
            FsyncFile(destinationPath, fsOps);
            return;
        }

        switch (strategy)
        {
            case CowReflinkStrategy.DarwinCloneFile:
                if (!TryDarwinCloneFile(sourcePath, destinationPath, out var macErrno))
                {
                    throw CreateErrnoIOException($"clonefile({sourcePath}, {destinationPath}) failed", macErrno);
                }

                SetUnixModeSafe(destinationPath, unixMode, fsOps);
                FsyncFile(destinationPath, fsOps);
                break;

            case CowReflinkStrategy.LinuxFiclone:
                if (!TryLinuxFiclone(sourcePath, destinationPath, fsOps, out var linuxErrno))
                {
                    throw CreateErrnoIOException($"ioctl(FICLONE)({sourcePath}, {destinationPath}) failed", linuxErrno);
                }

                SetUnixModeSafe(destinationPath, unixMode, fsOps);
                FsyncFile(destinationPath, fsOps);
                break;

            case CowReflinkStrategy.WindowsDuplicateExtents:
                if (!TryWindowsDuplicateExtents(sourcePath, destinationPath, fsOps, out var winError))
                {
                    throw CreateWin32IOException($"FSCTL_DUPLICATE_EXTENTS_TO_FILE({sourcePath}, {destinationPath}) failed", winError);
                }

                break;

            default:
                throw new InvalidOperationException($"Cannot CoW-clone with strategy {strategy}.");
        }
    }

    /// <summary>Returns available free bytes on the volume containing <paramref name="directoryPath"/>.</summary>
    public static long GetAvailableFreeBytes(string directoryPath, MigrationFsOps? fsOps = null)
    {
        if (fsOps?.GetAvailableFreeBytes is { } custom)
        {
            return custom(directoryPath);
        }

        var full = Path.GetFullPath(directoryPath);
        if (OperatingSystem.IsWindows())
        {
            if (GetDiskFreeSpaceExW(full, out var freeAvailable, out _, out _))
            {
                return freeAvailable > long.MaxValue ? long.MaxValue : (long)freeAvailable;
            }

            var winError = Marshal.GetLastPInvokeError();
            throw CreateWin32IOException($"GetDiskFreeSpaceExW({full}) failed", winError);
        }

        var resolved = Directory.Exists(full) || File.Exists(full) ? TryResolveRealPath(full) : full;
        return new DriveInfo(resolved).AvailableFreeSpace;
    }

    internal static void FsyncFile(string filePath, MigrationFsOps? fsOps = null)
    {
        SafeFileHandle handle;
        try
        {
            handle = OpenFileHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, fsOps);
        }
        catch (UnauthorizedAccessException)
        {
            handle = OpenFileHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, fsOps);
        }

        using (handle)
        {
            FlushHandle(handle, fsOps);
        }
    }

    internal static void EnsureDirectory(string dir, MigrationFsOps? fsOps)
    {
        if (fsOps?.CreateDirectory is { } custom)
        {
            custom(dir);
            return;
        }

        Directory.CreateDirectory(dir);
    }

    internal static SafeFileHandle OpenFileHandle(string path, FileMode mode, FileAccess access, FileShare share, MigrationFsOps? fsOps)
    {
        if (fsOps?.OpenHandle is { } custom)
        {
            return custom(path, mode, access, share);
        }

        return File.OpenHandle(path, mode, access, share);
    }

    internal static void FlushHandle(SafeFileHandle handle, MigrationFsOps? fsOps)
    {
        if (fsOps?.FlushToDisk is { } custom)
        {
            custom(handle);
            return;
        }

        RandomAccess.FlushToDisk(handle);
    }

    internal static void SyncDirectory(string dir, MigrationFsOps? fsOps)
    {
        if (fsOps?.FsyncDirectory is { } custom)
        {
            custom(dir);
            return;
        }

        FsyncDirectory(dir);
    }

    internal static void MoveFileWithRetry(string sourcePath, string destinationPath, bool overwrite, MigrationFsOps? fsOps)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (fsOps?.MoveFile is { } custom)
                {
                    custom(sourcePath, destinationPath, overwrite);
                }
                else
                {
                    if (OperatingSystem.IsWindows() && overwrite && File.Exists(destinationPath))
                    {
                        var attrs = File.GetAttributes(destinationPath);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(destinationPath, attrs & ~FileAttributes.ReadOnly);
                        }
                    }

                    File.Move(sourcePath, destinationPath, overwrite);
                }

                return;
            }
            catch (Exception ex) when (attempt < 4 && IsTransientRenameException(ex))
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    internal static void MoveDirectoryWithRetry(string sourceDir, string destinationDir, MigrationFsOps? fsOps)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (fsOps?.MoveDirectory is { } custom)
                {
                    custom(sourceDir, destinationDir);
                }
                else
                {
                    Directory.Move(sourceDir, destinationDir);
                }

                return;
            }
            catch (Exception ex) when (attempt < 4 && IsTransientRenameException(ex))
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    internal static void DeleteFileIfExists(string path, MigrationFsOps? fsOps)
    {
        if (fsOps?.DeleteFile is { } custom)
        {
            custom(path);
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    internal static void TryDeleteFile(string path, MigrationFsOps? fsOps)
    {
        try
        {
            DeleteFileIfExists(path, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void DeleteDirectoryRecursiveIfExists(string path, MigrationFsOps? fsOps)
    {
        if (fsOps?.DeleteDirectory is { } custom)
        {
            custom(path);
            return;
        }

        if (!Directory.Exists(path)) return;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
            {
                if (OperatingSystem.IsWindows() && Directory.Exists(path))
                {
                    ClearReadOnlyAttributes(path);
                }

                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    static void ClearReadOnlyAttributes(string rootDir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void TryDeleteDirectoryRecursive(string path, MigrationFsOps? fsOps)
    {
        try
        {
            DeleteDirectoryRecursiveIfExists(path, fsOps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static int ReadUnixMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReadOnly) != 0 ? 0x124 /* 0o444 */ : 0x1B6 /* 0o666 */;
        }

        return (int)File.GetUnixFileMode(path) & 0x1FF;
    }

    internal static void SetUnixModeSafe(string path, int mode, MigrationFsOps? fsOps)
    {
        if (OperatingSystem.IsWindows()) return;
        var masked = mode & 0x1FF;
        if (fsOps?.SetUnixMode is { } custom)
        {
            custom(path, masked);
            return;
        }

        try
        {
            File.SetUnixFileMode(path, (UnixFileMode)masked);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Filesystems without POSIX mode support (for example ExFAT/FAT) return ENOTSUP/EINVAL/EPERM.
        }
    }

    internal static bool IsNoSpaceException(Exception ex)
    {
        if (ex is IOException io)
        {
            // Check POSIX ENOSPC (28) and Windows ERROR_DISK_FULL (112) / ERROR_HANDLE_DISK_FULL (39).
            var hr = io.HResult & 0xFFFF;
            if (hr is ErrnoNoSpc or WinErrorDiskFull or 39) return true;
            if (io.Message.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase)
                || io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
                || io.Message.Contains("not enough space", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    static bool IsTransientRenameException(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is IOException io)
        {
            if (IsNoSpaceException(io)) return false;
            if (io.Message.Contains("EIO", StringComparison.Ordinal)) return false;
            var code = io.HResult & 0xFFFF;
            if (code is ErrnoIo or ErrnoNoSpc or WinErrorDiskFull) return false;
            return true;
        }

        return false;
    }

    static string TryResolveRealPath(string path)
    {
        try
        {
            return RealPaths.Resolve(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    static bool IsIgnoredDirFsyncErrno(int errno) =>
        errno is ErrnoInval or ErrnoPerm or ErrnoIsDir or ErrnoBadf or ErrnoRoFs or ErrnoAcces
            or ErrnoMacNotSup or ErrnoMacOpNotSupp or ErrnoLinuxOpNotSupp;

    static bool IsCowUnsupportedPosixErrno(int errno) =>
        errno is ErrnoXdev or ErrnoInval or ErrnoNotTy
            or ErrnoMacNotSup or ErrnoMacOpNotSupp or ErrnoMacNoSys
            or ErrnoLinuxOpNotSupp or ErrnoLinuxNoSys;

    static bool IsCowUnsupportedWinError(int error) =>
        error is WinErrorInvalidFunction or WinErrorNotSameDevice or WinErrorNotSupported or WinErrorInvalidParameter;

    static IOException CreateErrnoIOException(string context, int errno)
    {
        var code = errno switch
        {
            ErrnoNoSpc => "ENOSPC",
            ErrnoIo => "EIO",
            ErrnoBusy => "EBUSY",
            ErrnoAcces => "EACCES",
            ErrnoPerm => "EPERM",
            ErrnoExist => "EEXIST",
            _ => $"errno={errno}",
        };
        var msg = $"{context} ({code}: {Marshal.GetPInvokeErrorMessage(errno)})";
        // Preserve errno in HResult so IsNoSpaceException / callers can inspect it reliably.
        return new IOException(msg, unchecked((int)(0x80070000u | (uint)(errno & 0xFFFF))));
    }

    static IOException CreateWin32IOException(string context, int winError)
    {
        var detail = new Win32Exception(winError).Message;
        var tag = winError == WinErrorDiskFull ? "ENOSPC" : $"win32={winError}";
        return new IOException($"{context} ({tag}: {detail})", unchecked((int)(0x80070000u | (uint)(winError & 0xFFFF))));
    }

    static bool TryDarwinCloneFile(string src, string dst, out int errno)
    {
        if (DarwinCloneFile(src, dst, 0) == 0)
        {
            errno = 0;
            return true;
        }

        errno = Marshal.GetLastPInvokeError();
        return false;
    }

    static bool TryLinuxFiclone(string src, string dst, MigrationFsOps? fsOps, out int errno)
    {
        var succeeded = false;
        try
        {
            using var srcHandle = OpenFileHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, fsOps);
            using var dstHandle = OpenFileHandle(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, fsOps);
            var srcRef = false;
            var dstRef = false;
            try
            {
                srcHandle.DangerousAddRef(ref srcRef);
                dstHandle.DangerousAddRef(ref dstRef);
                var srcFd = (int)srcHandle.DangerousGetHandle();
                var dstFd = (int)dstHandle.DangerousGetHandle();
                if (LinuxIoctlInt(dstFd, LinuxFiClone, srcFd) == 0)
                {
                    succeeded = true;
                    errno = 0;
                    return true;
                }

                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            finally
            {
                if (dstRef) dstHandle.DangerousRelease();
                if (srcRef) srcHandle.DangerousRelease();
            }
        }
        finally
        {
            if (!succeeded)
            {
                TryDeleteFile(dst, fsOps);
            }
        }
    }

    static bool WindowsVolumeSupportsBlockRefcounting(string directoryPath)
    {
        using var handle = WinCreateFileW(directoryPath, WinGenericRead, WinShareAll, IntPtr.Zero, WinOpenExisting, WinBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var fsFlags, IntPtr.Zero, 0))
        {
            return false;
        }

        return (fsFlags & FileSupportsBlockRefcounting) != 0;
    }

    static unsafe long GetWindowsClusterAlignment(SafeFileHandle fileHandle, string path)
    {
        IntegrityInfoBuffer info = default;
        if (DeviceIoControl(fileHandle, FsctlGetIntegrityInformation, IntPtr.Zero, 0, (IntPtr)(&info), (uint)sizeof(IntegrityInfoBuffer), out _, IntPtr.Zero))
        {
            var align = Math.Max(info.ClusterSizeInBytes, info.ChecksumChunkSizeInBytes);
            if (align >= 4096) return align;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(root) && GetDiskFreeSpaceW(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
        {
            var cluster = (long)sectorsPerCluster * bytesPerSector;
            if (cluster >= 512) return cluster;
        }

        return 64 * 1024;
    }

    static unsafe bool TryWindowsDuplicateExtents(string src, string dst, MigrationFsOps? fsOps, out int winError)
    {
        var succeeded = false;
        try
        {
            using var srcHandle = OpenFileHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, fsOps);
            var fileSize = RandomAccess.GetLength(srcHandle);
            using var dstHandle = OpenFileHandle(dst, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, fsOps);

            if (fileSize == 0)
            {
                FlushHandle(dstHandle, fsOps);
                succeeded = true;
                winError = 0;
                return true;
            }

            var srcIsSparse = (File.GetAttributes(src) & FileAttributes.SparseFile) != 0;

            // Unconditionally mark destination sparse before extending EOF to alignedSize:
            // on Windows ReFS, extending EOF on a non-sparse file eagerly reserves alignedSize
            // unallocated clusters and fails with ERROR_DISK_FULL (112) whenever freeBytes < fileSize
            // (for example cloning a 100+ GiB DB on a volume with < 100 GiB free).
            var dstMarkedSparse = TrySetWindowsSparse(dstHandle, sparse: true);

            var alignment = GetWindowsClusterAlignment(srcHandle, src);
            var alignedSize = ((fileSize + alignment - 1) / alignment) * alignment;

            var eofAligned = new FileEndOfFileInfo { EndOfFile = alignedSize };
            if (!SetFileInformationByHandle(dstHandle, FileEndOfFileInfoClass, (IntPtr)(&eofAligned), (uint)sizeof(FileEndOfFileInfo)))
            {
                winError = Marshal.GetLastPInvokeError();
                return false;
            }

            var maxChunk = (MaxWindowsExtentChunkBytes / alignment) * alignment;
            if (maxChunk < alignment) maxChunk = alignment;

            var srcRef = false;
            try
            {
                srcHandle.DangerousAddRef(ref srcRef);
                var rawSrcHandle = srcHandle.DangerousGetHandle();
                for (long offset = 0; offset < alignedSize; offset += maxChunk)
                {
                    var chunk = Math.Min(maxChunk, alignedSize - offset);
                    var data = new DuplicateExtentsData
                    {
                        FileHandle = rawSrcHandle,
                        SourceFileOffset = offset,
                        TargetFileOffset = offset,
                        ByteCount = chunk,
                    };
                    if (!DeviceIoControl(dstHandle, FsctlDuplicateExtentsToFile, (IntPtr)(&data), (uint)sizeof(DuplicateExtentsData), IntPtr.Zero, 0, out _, IntPtr.Zero))
                    {
                        winError = Marshal.GetLastPInvokeError();
                        return false;
                    }
                }
            }
            finally
            {
                if (srcRef) srcHandle.DangerousRelease();
            }

            if (alignedSize != fileSize)
            {
                var eofExact = new FileEndOfFileInfo { EndOfFile = fileSize };
                if (!SetFileInformationByHandle(dstHandle, FileEndOfFileInfoClass, (IntPtr)(&eofExact), (uint)sizeof(FileEndOfFileInfo)))
                {
                    winError = Marshal.GetLastPInvokeError();
                    return false;
                }
            }

            if (!srcIsSparse && dstMarkedSparse)
            {
                _ = TrySetWindowsSparse(dstHandle, sparse: false);
            }

            FlushHandle(dstHandle, fsOps);
            succeeded = true;
            winError = 0;
            return true;
        }
        finally
        {
            if (!succeeded)
            {
                TryDeleteFile(dst, fsOps);
            }
        }
    }

    internal static unsafe bool TrySetWindowsSparse(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var buffer = new FileSetSparseBuffer { SetSparse = sparse ? (byte)1 : (byte)0 };
        return DeviceIoControl(
            handle,
            FsctlSetSparse,
            (IntPtr)(&buffer),
            (uint)sizeof(FileSetSparseBuffer),
            IntPtr.Zero,
            0,
            out _,
            IntPtr.Zero);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileSetSparseBuffer
    {
        public byte SetSparse;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IntegrityInfoBuffer
    {
        public ushort ChecksumAlgorithm;
        public ushort Reserved;
        public uint Flags;
        public uint ChecksumChunkSizeInBytes;
        public uint ClusterSizeInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DuplicateExtentsData
    {
        public IntPtr FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileEndOfFileInfo
    {
        public long EndOfFile;
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int PosixOpen(string path, int flags, int mode);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int PosixFsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int PosixClose(int fd);

    [LibraryImport("libSystem.dylib", EntryPoint = "clonefile", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int DarwinCloneFile(string src, string dst, uint flags);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int LinuxIoctlInt(int fd, nuint request, int arg);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle WinCreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationByHandleW(
        SafeFileHandle file,
        IntPtr volumeNameBuffer,
        uint volumeNameSize,
        IntPtr volumeSerialNumber,
        IntPtr maximumComponentLength,
        out uint fileSystemFlags,
        IntPtr fileSystemNameBuffer,
        uint fileSystemNameSize);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, IntPtr fileInformation, uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailableToCaller, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceW(string rootPathName, out uint sectorsPerCluster, out uint bytesPerSector, out uint numberOfFreeClusters, out uint totalNumberOfClusters);
}
