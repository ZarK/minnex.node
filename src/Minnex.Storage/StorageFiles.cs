using System.Security.Cryptography;
using System.Text;

namespace Tjalve.Minnex.Storage;

/// <summary>Writes small files whole, so that a reader never sees half a file.</summary>
internal static class StorageFiles
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Writes to a .partial file next to <paramref name="file"/>, then renames it over the file. Makes the folder.</summary>
    public static void WriteWhole(string file, string text)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(file));
        if (folder is not null) Directory.CreateDirectory(folder);
        var partial = $"{file}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.partial";
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
            {
                var bytes = Utf8.GetBytes(text);
                stream.Write(bytes);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(partial, file, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
                {
                    // Windows refuses the rename while another process has the file open for a moment.
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    /// <summary>Ensures the packs folder exists and applies the macOS Time Machine exclusion attribute on darwin.</summary>
    public static bool EnsurePacksFolder(string folder, string? platform = null, Action<string, string, byte[]>? setXattr = null) =>
        MinnexStorage.MarkPacksFolder(folder, platform, setXattr);
}
