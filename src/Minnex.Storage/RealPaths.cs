using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tjalve.Minnex.Storage;

/// <summary>
/// The real path of an existing path, after every link, junction and mapped drive: GetFinalPathNameByHandle on
/// Windows (a mapped network drive gives its UNC path), realpath(3) elsewhere. Throws when the path does not resolve.
/// Nothing but the path's metadata is opened, so an online-only file is not downloaded.
/// </summary>
internal static partial class RealPaths
{
    public static string Resolve(string path)
    {
        if (OperatingSystem.IsWindows()) return ResolveWindows(path);
        return ResolveUnix(path);
    }

    const uint FileReadAttributes = 0x0080;
    const uint ShareAll = 0x0001 | 0x0002 | 0x0004;
    const uint OpenExisting = 3;
    const uint BackupSemantics = 0x02000000;

    static string ResolveWindows(string path)
    {
        using var handle = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"{path} does not resolve.", Marshal.GetHRForLastWin32Error());
        var buffer = new char[1024];
        while (true)
        {
            uint length;
            unsafe
            {
                fixed (char* pointer = buffer)
                {
                    length = GetFinalPathNameByHandleW(handle, pointer, (uint)buffer.Length, 0);
                }
            }

            if (length == 0) throw new IOException($"{path} does not resolve.", Marshal.GetHRForLastWin32Error());
            if (length < buffer.Length)
            {
                var full = new string(buffer, 0, (int)length);
                if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + full[8..];
                if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length >= 6 && full[5] == ':') return full[4..];
                return full;
            }

            buffer = new char[length + 1];
        }
    }

    static string ResolveUnix(string path)
    {
        var result = realpath(path, IntPtr.Zero);
        if (result == IntPtr.Zero) throw new IOException($"{path} does not resolve.");
        try
        {
            return Marshal.PtrToStringUTF8(result) ?? throw new IOException($"{path} does not resolve.");
        }
        finally
        {
            free(result);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* buffer, uint length, uint flags);

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr realpath(string path, IntPtr resolved);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void free(IntPtr pointer);
}
