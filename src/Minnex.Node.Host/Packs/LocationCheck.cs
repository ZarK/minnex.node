using System.Diagnostics;
using System.Globalization;

namespace Minnex.Node.Host.Packs;

/// <summary>
/// The location check of the storage contract (Location kinds, Location warnings) for the pack store: what kind of
/// place a folder is in, and the warning that Node shows for a store there. The texts are those of
/// <c>locationWarningText()</c> in @tjalve/minnex-storage for the key <c>packs</c>.
/// <para>
/// This is the part of <c>describeLocation</c> that the pack store needs: the OneDrive variables on Windows, the
/// macOS CloudStorage folders, the known sync segments, the Syncthing and Dropbox marker files, and UNC paths. The
/// MSIX, mount-table and removable-drive checks come with Tjalve.Minnex.Storage (W1.16), which replaces this class.
/// </para>
/// </summary>
public static class LocationCheck
{
    /// <param name="Kind"><c>local</c>, <c>sync</c> or <c>network</c>.</param>
    /// <param name="Evidence"><c>variable</c>, <c>cloud-storage</c>, <c>segment</c>, <c>marker</c>, <c>unc</c> or <c>none</c>.</param>
    public sealed record Location(string Path, string Kind, string? Provider, string? Root, string Evidence);

    public sealed record Size(long Bytes, long Files, bool Complete, string? StoppedBy);

    static readonly (string Segment, string Provider)[] Segments =
    [
        ("OneDrive", "OneDrive"), ("Dropbox", "Dropbox"), ("iCloudDrive", "iCloud Drive"), ("iCloud Drive", "iCloud Drive"),
        ("Mobile Documents", "iCloud Drive"), ("Google Drive", "Google Drive"), ("My Drive", "Google Drive"),
        ("Proton Drive", "Proton Drive"), ("Nextcloud", "Nextcloud"), ("pCloud Drive", "pCloud"),
    ];

    static readonly Dictionary<string, string> CloudStorageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OneDrive"] = "OneDrive", ["GoogleDrive"] = "Google Drive", ["ProtonDrive"] = "Proton Drive", ["Dropbox"] = "Dropbox",
        ["Box"] = "Box", ["Nextcloud"] = "Nextcloud", ["pCloudDrive"] = "pCloud",
    };

    public static Location Describe(string path, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        path = System.IO.Path.GetFullPath(path);
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                var root = env(name);
                if (string.IsNullOrWhiteSpace(root) || !System.IO.Path.IsPathFullyQualified(root)) continue;
                root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return new(path, "sync", "OneDrive", root, "variable");
            }
        }

        var separator = System.IO.Path.DirectorySeparatorChar;
        var rootPart = System.IO.Path.GetPathRoot(path) ?? "";
        var segments = path[rootPart.Length..].Split(separator, StringSplitOptions.RemoveEmptyEntries);
        string Prefix(int count) => rootPart + string.Join(separator, segments.Take(count));

        if (OperatingSystem.IsMacOS())
        {
            for (var i = 0; i + 2 < segments.Length; i++)
            {
                if (segments[i] == "Library" && segments[i + 1] == "CloudStorage")
                {
                    var name = segments[i + 2];
                    var dash = name.IndexOf('-');
                    var head = dash < 0 ? name : name[..dash];
                    return new(path, "sync", CloudStorageNames.GetValueOrDefault(head, head), Prefix(i + 3), "cloud-storage");
                }
            }
        }

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            string? provider = null;
            if (segment.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase)) provider = "OneDrive";
            else if (segment.StartsWith("Dropbox (", StringComparison.OrdinalIgnoreCase)) provider = "Dropbox";
            else
            {
                foreach (var (known, name) in Segments)
                {
                    if (segment.Equals(known, StringComparison.OrdinalIgnoreCase)) { provider = name; break; }
                }
            }
            if (provider is null) continue;
            var count = i + 1;
            if (segment.Equals("Mobile Documents", StringComparison.OrdinalIgnoreCase) && i + 1 < segments.Length
                && segments[i + 1].Equals("com~apple~CloudDocs", StringComparison.OrdinalIgnoreCase)) count++;
            return new(path, "sync", provider, Prefix(count), "segment");
        }

        // Marker files in the folder or a parent. The folder does not need to exist.
        for (var count = segments.Length; count >= 0; count--)
        {
            var folder = Prefix(count);
            if (folder.Length == 0) continue;
            var syncthing = System.IO.Path.Combine(folder, ".stfolder");
            if (File.Exists(syncthing) || Directory.Exists(syncthing)) return new(path, "sync", "Syncthing", folder, "marker");
            if (File.Exists(System.IO.Path.Combine(folder, ".dropbox"))) return new(path, "sync", "Dropbox", folder, "marker");
        }

        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\", cmp) && !path.StartsWith(@"\\?\", cmp) && !path.StartsWith(@"\\.\", cmp))
        {
            var parts = path.TrimStart('\\').Split('\\');
            if (parts.Length >= 2) return new(path, "network", null, $@"\\{parts[0]}\{parts[1]}", "unc");
        }

        return new(path, "local", null, null, "none");
    }

    /// <summary>
    /// The bytes and files of a folder, counted from metadata only. It stops at <paramref name="limitBytes"/> or after
    /// <paramref name="timeBudget"/>. It does not follow links inside the folder. A missing folder has size 0.
    /// </summary>
    public static Size FolderSize(string dir, long limitBytes = 100_000_000_000, TimeSpan? timeBudget = null)
    {
        var budget = timeBudget ?? TimeSpan.FromSeconds(2);
        var clock = Stopwatch.StartNew();
        long bytes = 0, files = 0;
        if (!Directory.Exists(dir)) return new(0, 0, true, null);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(dir));
        while (pending.Count > 0)
        {
            IEnumerable<FileSystemInfo> entries;
            try { entries = pending.Pop().EnumerateFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null) continue;
                if (entry is DirectoryInfo sub) { pending.Push(sub); continue; }
                bytes += ((FileInfo)entry).Length;
                files++;
                if (bytes >= limitBytes) return new(bytes, files, false, "limit");
                if (clock.Elapsed > budget) return new(bytes, files, false, "time");
            }
        }
        return new(bytes, files, true, null);
    }

    /// <summary>The warning for a pack store in <paramref name="location"/>, or null for a local folder.</summary>
    public static string? WarningText(Location location, Size? size)
    {
        var folder = $"The pack folder {location.Path}";
        var root = location.Root ?? location.Path;
        switch (location.Kind)
        {
            case "sync":
                var client = location.Provider ?? "a sync client";
                var upload = size is null || (size.Complete && size.Bytes == 0)
                    ? $"{client} uploads every change in it."
                    : $"{client} will upload {DescribeSize(size)} now, and every change after that.";
                return $"{folder} is in {root}, which {client} synchronizes. {upload} The app can make or download these files again, so synchronizing them uses space and bandwidth for nothing. Minnex keeps working.";
            case "network":
                return $"{folder} is on a network share ({root}). A database on a network share can be damaged when two computers write to it, and the app stops when the share is not available. A folder on this computer is safer. Minnex keeps working.";
            default:
                return null;
        }
    }

    public static string DescribeSize(Size size) =>
        size.StoppedBy == "limit" ? $"more than {FormatBytes(size.Bytes)}"
        : !size.Complete ? $"at least {FormatBytes(size.Bytes)}"
        : $"about {FormatBytes(size.Bytes)}";

    /// <summary>Units of 1000, as in the storage contract: 3.2 GB, 38 GB.</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1000) return bytes == 1 ? "1 byte" : $"{bytes} bytes";
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        var rounded = value < 10 ? Math.Round(value * 10, MidpointRounding.AwayFromZero) / 10 : Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded >= 1000 && unit < units.Length - 1) return $"1 {units[unit + 1]}";
        return string.Create(CultureInfo.InvariantCulture, $"{rounded} {units[unit]}");
    }
}
