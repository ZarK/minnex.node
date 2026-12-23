using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;

namespace Tjalve.Minnex.Storage;

/// <summary>The size of a folder, counted until a byte limit or a time budget stopped it.</summary>
/// <param name="Bytes">The bytes counted. When <paramref name="Complete"/> is false, the folder holds at least this much.</param>
/// <param name="Files">The files counted.</param>
/// <param name="Complete">True when every file was counted.</param>
/// <param name="StoppedBy">Why the count stopped early: <c>limit</c>, <c>time</c>, or null.</param>
/// <param name="Skipped">Folders and files that could not be read, and were left out.</param>
public sealed record FolderSize(long Bytes, long Files, bool Complete, string? StoppedBy, long Skipped);

/// <summary>A warning for one folder that is not a plain local folder.</summary>
/// <param name="Key">data, cache, logs, state, packs or apps.</param>
/// <param name="Path">The folder.</param>
/// <param name="Location">What kind of place it is in.</param>
/// <param name="Size">The size now, for a folder that a sync client covers; null for the other kinds.</param>
/// <param name="Text">The warning to show.</param>
public sealed record LocationWarning(string Key, string Path, LocationDescription Location, FolderSize? Size, string Text);

public static partial class MinnexStorage
{
    /// <summary>The default byte limit of <see cref="CountFolderSize"/>: 100 GB.</summary>
    public const long DefaultSizeLimitBytes = 100L * 1000 * 1000 * 1000;

    /// <summary>The default time budget of <see cref="CountFolderSize"/>: 2 seconds.</summary>
    public static readonly TimeSpan DefaultSizeTimeBudget = TimeSpan.FromSeconds(2);

    static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["data"] = "data",
        ["cache"] = "cache",
        ["logs"] = "log",
        ["state"] = "state",
        ["packs"] = "pack",
        ["apps"] = "app registration",
    };

    /// <summary>
    /// The size of a folder and everything in it, counted until <paramref name="limitBytes"/> or
    /// <paramref name="timeBudget"/> stops it. When the folder itself is a link or junction, it counts the folder the
    /// link points to; it does not follow links inside the folder. It reads only file metadata, so it never downloads
    /// an online-only file. A missing folder has size 0.
    /// </summary>
    public static FolderSize CountFolderSize(string folder, long? limitBytes = null, TimeSpan? timeBudget = null, Func<TimeSpan>? clock = null)
    {
        var limit = limitBytes ?? DefaultSizeLimitBytes;
        var watch = Stopwatch.StartNew();
        var now = clock ?? (() => watch.Elapsed);
        var deadline = now() + (timeBudget ?? DefaultSizeTimeBudget);
        long bytes = 0, files = 0, skipped = 0;
        FolderSize Stop(string why) => new(bytes, files, false, why, skipped);

        try
        {
            if (File.Exists(folder) && !Directory.Exists(folder)) return new FolderSize(new FileInfo(folder).Length, 1, true, null, 0);
            if (!Directory.Exists(folder)) return new FolderSize(0, 0, true, null, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FolderSize(0, 0, false, null, 1);
        }

        var stack = new Stack<string>();
        stack.Push(folder);
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false };
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            List<(string Path, bool Folder, bool File, long Length)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string, bool, bool, long)>(current, Describe, options).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
                continue;
            }

            foreach (var entry in entries)
            {
                if (now() > deadline) return Stop("time");
                if (entry.Folder)
                {
                    stack.Push(entry.Path);
                }
                else if (entry.File)
                {
                    bytes += entry.Length;
                    files++;
                    if (bytes >= limit) return Stop("limit");
                }
            }
        }

        return new FolderSize(bytes, files, skipped == 0, null, skipped);
    }

    static (string, bool, bool, long) Describe(ref FileSystemEntry entry)
    {
        var path = entry.ToFullPath();
        var attributes = entry.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 && IsLink(path, entry.IsDirectory))
        {
            // A link inside the folder is not followed and not counted.
            return (path, false, false, 0);
        }

        return entry.IsDirectory ? (path, true, false, 0) : (path, false, true, entry.Length);
    }

    /// <summary>A symbolic link or a junction. A cloud placeholder is a reparse point too, but an ordinary file or folder.</summary>
    static bool IsLink(string path, bool folder)
    {
        try
        {
            FileSystemInfo info = folder ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>A byte count for people: "0 bytes", "512 bytes", "3.2 MB", "38 GB". Units of 1000.</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1000) return $"{bytes} {(bytes == 1 ? "byte" : "bytes")}";
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        var rounded = value < 10 ? Math.Floor(value * 10 + 0.5) / 10 : Math.Floor(value + 0.5);
        if (rounded >= 1000 && unit < units.Length - 1) return $"1 {units[unit + 1]}";
        return $"{rounded.ToString(CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>A size estimate for people: "about 3.2 GB", "more than 100 GB" (limit), "at least 3.2 GB" (time).</summary>
    public static string DescribeSize(FolderSize size)
    {
        if (size.StoppedBy == "limit") return $"more than {FormatBytes(size.Bytes)}";
        if (!size.Complete) return $"at least {FormatBytes(size.Bytes)}";
        return $"about {FormatBytes(size.Bytes)}";
    }

    /// <summary>
    /// The warning for one folder that is not a plain local folder; null for a local folder. The app shows it and keeps
    /// working: the user decides. The texts are part of the contract.
    /// </summary>
    public static string? LocationWarningText(string key, string path, LocationDescription location, FolderSize? size = null)
    {
        var folder = $"The {Labels[key]} folder {path}";
        var root = location.Root ?? path;
        switch (location.Kind)
        {
            case LocationKind.Local:
                return null;
            case LocationKind.Sync:
                {
                    var client = location.Provider ?? "a sync client";
                    var upload = size is null || (size.Complete && size.Bytes == 0)
                        ? $"{client} uploads every change in it."
                        : $"{client} will upload {DescribeSize(size)} now, and every change after that.";
                    var risk = key == "data"
                        ? $"{client} can copy a database while the app writes to it, and that copy can be damaged. "
                          + $"To be safe, move the folder out of {root}, or stop {client} from synchronizing it."
                        : key is "state" or "logs"
                            ? "The files in it belong to this computer only, so other devices do not need them."
                            : "The app can make or download these files again, so synchronizing them uses space and bandwidth for nothing.";
                    return $"{folder} is in {root}, which {client} synchronizes. {upload} {risk} Minnex keeps working.";
                }

            case LocationKind.Network:
                return $"{folder} is on a network share ({root}). A database on a network share can be damaged when two computers "
                    + "write to it, and the app stops when the share is not available. A folder on this computer is safer. Minnex keeps working.";
            case LocationKind.Removable:
                return $"{folder} is on a removable or external drive ({root}). When the drive is not connected, the app stops and "
                    + "tells you; it does not make an empty folder in its place. Minnex keeps working.";
            default:
                return $"{folder} is in a folder that Windows keeps for this app package only ({root}). Other apps and your backup "
                    + "tool may not find it there, and Windows deletes it when you uninstall the app. Minnex keeps working.";
        }
    }

    /// <summary>
    /// One warning for each checked folder (data, cache, logs, state, packs, apps) that is not a plain local folder, with
    /// a size estimate for the folders that a sync client covers. The archive is exempt: it is made to be synchronized.
    /// </summary>
    public static IReadOnlyList<LocationWarning> LocationWarnings(
        IReadOnlyDictionary<string, string> paths,
        DescribeLocationOptions options,
        long? limitBytes = null,
        TimeSpan? timeBudget = null)
    {
        var output = new List<LocationWarning>();
        foreach (var key in CheckedKeys)
        {
            if (!paths.TryGetValue(key, out var value)) continue;
            var location = DescribeLocation(value, options);
            if (location.Kind == LocationKind.Local) continue;
            var size = location.Kind == LocationKind.Sync ? CountFolderSize(value, limitBytes, timeBudget) : null;
            output.Add(new LocationWarning(key, location.Path, location, size, LocationWarningText(key, location.Path, location, size)!));
        }

        return output;
    }
}
