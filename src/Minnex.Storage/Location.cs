using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage;

/// <summary>What kind of place a folder is in (contracts/storage.md, Location kinds).</summary>
public enum LocationKind
{
    /// <summary>A folder on this computer that nothing copies.</summary>
    Local,

    /// <summary>A folder that a sync client copies to other devices.</summary>
    Sync,

    /// <summary>A network share.</summary>
    Network,

    /// <summary>A removable or external drive.</summary>
    Removable,

    /// <summary>A folder that Windows redirects into an MSIX package.</summary>
    Virtualized,
}

/// <summary>Which check found the kind of a location.</summary>
public enum LocationEvidence
{
    /// <summary>No check matched.</summary>
    None,

    /// <summary>The OneDrive, OneDriveConsumer or OneDriveCommercial variable (Windows).</summary>
    Variable,

    /// <summary><c>~/Library/CloudStorage/&lt;name&gt;</c> (macOS).</summary>
    CloudStorage,

    /// <summary>A path segment that is a known sync root.</summary>
    Segment,

    /// <summary>A marker file in the folder or a parent (<c>.stfolder</c>, <c>.dropbox</c>).</summary>
    Marker,

    /// <summary>A UNC path (Windows).</summary>
    Unc,

    /// <summary>The real path of a mapped drive letter is a UNC path (Windows).</summary>
    RealPath,

    /// <summary>The file system type in <c>/proc/self/mounts</c> (Linux).</summary>
    MountTable,

    /// <summary>A mount folder: <c>/media</c>, <c>/run/media</c> (Linux), <c>/Volumes</c>, <c>/Network</c>, <c>/net</c> (macOS).</summary>
    MountPath,

    /// <summary>A folder in <c>%LOCALAPPDATA%\Packages\&lt;package family&gt;</c>.</summary>
    MsixPackage,

    /// <summary>A folder in <c>%LOCALAPPDATA%</c> or <c>%APPDATA%</c> while the app runs as an MSIX package.</summary>
    MsixRedirect,
}

/// <summary>The kind of place a folder is in.</summary>
/// <param name="Path">The folder, cleaned.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Provider">The sync client, <c>MSIX</c> for a virtualized folder, or null.</param>
/// <param name="Root">The folder that the provider, share, drive or package covers; null for a local folder.</param>
/// <param name="Evidence">The check that found it.</param>
public sealed record LocationDescription(string Path, LocationKind Kind, string? Provider, string? Root, LocationEvidence Evidence);

/// <summary>The input of <see cref="MinnexStorage.DescribeLocation"/>.</summary>
public sealed class DescribeLocationOptions
{
    /// <summary>A Node.js platform name: <c>win32</c>, <c>darwin</c>, <c>linux</c>.</summary>
    public required string Platform { get; init; }

    /// <summary>The environment variables.</summary>
    public required IReadOnlyDictionary<string, string?> Env { get; init; }

    /// <summary>The user's home folder.</summary>
    public required string Home { get; init; }

    /// <summary>The package family name when the app runs as an MSIX package.</summary>
    public string? MsixPackageFamily { get; init; }

    /// <summary>Whether a path exists. Defaults to the disk when the platform is the running one.</summary>
    public Func<string, bool>? Exists { get; init; }

    /// <summary>Whether a path is a regular file. Defaults to the disk when the platform is the running one.</summary>
    public Func<string, bool>? IsFile { get; init; }

    /// <summary>The real path of an existing path; throws when it does not resolve. Defaults to the OS on the running platform.</summary>
    public Func<string, string>? RealPath { get; init; }

    /// <summary>The text of <c>/proc/self/mounts</c>, or null. Defaults to reading it on Linux.</summary>
    public Func<string?>? Mounts { get; init; }

    /// <summary>Options for the running process.</summary>
    public static DescribeLocationOptions Current(string? msixPackageFamily = null) => new()
    {
        Platform = MinnexStorage.CurrentPlatform,
        Env = MinnexStorage.CurrentEnvironment(),
        Home = MinnexStorage.CurrentHome(),
        MsixPackageFamily = msixPackageFamily,
    };
}

public static partial class MinnexStorage
{
    static readonly Dictionary<string, string> CloudStorageProviders = new(StringComparer.Ordinal)
    {
        ["onedrive"] = "OneDrive",
        ["googledrive"] = "Google Drive",
        ["protondrive"] = "Proton Drive",
        ["dropbox"] = "Dropbox",
        ["box"] = "Box",
        ["nextcloud"] = "Nextcloud",
        ["pclouddrive"] = "pCloud",
    };

    static readonly (string Name, string Provider, bool FileOnly)[] Markers =
    [
        (".stfolder", "Syncthing", false),
        (".dropbox", "Dropbox", true),
    ];

    static readonly HashSet<string> NetworkFileSystems = new(StringComparer.Ordinal)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "afs", "ceph", "glusterfs", "9p", "davfs", "fuse.sshfs", "fuse.rclone", "fuse.davfs2", "fuse.glusterfs",
    };

    sealed record Found(LocationKind Kind, string? Provider, string? Root, LocationEvidence Evidence);

    static string PrefixOf(PlatformPath p, string value, int index)
    {
        var root = p.Root(value);
        var rest = p.Segments(value[root.Length..]);
        return p.Clean(p.Join([root, .. rest.Take(index + 1)]));
    }

    [GeneratedRegex(@"^[\\/]{2}\?[\\/]UNC[\\/]([^\\/]+)[\\/]([^\\/]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LongUncPattern();

    [GeneratedRegex(@"^[\\/]{2}([^\\/?.][^\\/]*)[\\/]([^\\/]+)")]
    private static partial Regex UncPattern();

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscape();

    static string? UncShare(string value)
    {
        var m = LongUncPattern().Match(value);
        if (!m.Success) m = UncPattern().Match(value);
        return m.Success ? $@"\\{m.Groups[1].Value}\{m.Groups[2].Value}" : null;
    }

    static string? RealOfNearest(PlatformPath p, string value, Func<string, string> realpath)
    {
        var rest = new List<string>();
        var current = value;
        while (true)
        {
            string? real;
            try
            {
                real = realpath(current);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                real = null;
            }

            if (real is not null) return p.Clean(rest.Count > 0 ? p.Join([real, .. rest]) : real);
            var parent = p.Dirname(current);
            if (parent == current) return null;
            rest.Insert(0, p.Basename(current));
            current = parent;
        }
    }

    static (string Point, string Type)? MountFor(string text, string value)
    {
        (string Point, string Type)? best = null;
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3) continue;
            var point = OctalEscape().Replace(fields[1], m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());
            if (!PlatformPath.Posix.IsInside(value, point) && point != "/") continue;
            // A later mount at the same point shadows an earlier one, such as an NFS mount on an autofs trigger.
            if (best is null || point.Length >= best.Value.Point.Length) best = (point, fields[2]);
        }

        return best;
    }

    static Found? SyncBySegments(PlatformPath p, string value)
    {
        var root = p.Root(value);
        var parts = p.Segments(value[root.Length..]);
        for (var i = 0; i < parts.Length; i++)
        {
            if (SegmentClient(parts[i]) is not { } provider) continue;
            var end = i;
            // iCloud Drive's root on macOS is Mobile Documents/com~apple~CloudDocs.
            if (parts[i].Equals("mobile documents", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length
                && parts[i + 1].Equals("com~apple~clouddocs", StringComparison.OrdinalIgnoreCase))
            {
                end = i + 1;
            }

            return new Found(LocationKind.Sync, provider, PrefixOf(p, value, end), LocationEvidence.Segment);
        }

        return null;
    }

    static Found? SyncByMarker(PlatformPath p, string value, Func<string, bool> exists, Func<string, bool> isFile)
    {
        var current = value;
        while (true)
        {
            foreach (var (name, provider, fileOnly) in Markers)
            {
                var full = p.Join(current, name);
                if (fileOnly ? isFile(full) : exists(full)) return new Found(LocationKind.Sync, provider, current, LocationEvidence.Marker);
            }

            var parent = p.Dirname(current);
            if (parent == current) return null;
            current = parent;
        }
    }

    static string AbsoluteOr(PlatformPath p, string? value, string fallback)
    {
        var v = NonEmpty(value);
        return v is not null && p.IsAbsolute(v) ? p.Clean(v) : fallback;
    }

    /// <summary>
    /// What kind of place a folder is in: local, a sync client's folder, a network share, a removable or external drive,
    /// or an MSIX-virtualized folder. It reads the path and the environment, and makes cheap checks only: marker files
    /// in the folder and its parents, the real path, and <c>/proc/self/mounts</c> on Linux. The folder need not exist.
    /// Throws <see cref="MinnexPathsException"/> <c>relative-path</c> for a relative path.
    /// </summary>
    public static LocationDescription DescribeLocation(string value, DescribeLocationOptions options)
    {
        var platform = options.Platform;
        var env = options.Env;
        var home = options.Home;
        var p = PlatformPath.For(platform);
        if (!p.IsAbsolute(value)) throw new MinnexPathsException("relative-path", $"The folder must be an absolute path: {value}");
        var target = p.Clean(value);
        var same = platform == CurrentPlatform || (platform != "win32" && CurrentPlatform != "win32");
        var exists = options.Exists ?? (same ? DiskExists : _ => false);
        var isFile = options.IsFile ?? (same ? File.Exists : _ => false);
        var realpath = options.RealPath ?? (same ? RealPaths.Resolve : x => x);
        var real = RealOfNearest(p, target, realpath) ?? target;
        LocationDescription Make(Found f) => new(target, f.Kind, f.Provider, f.Root, f.Evidence);

        if (platform == "win32")
        {
            var local = AbsoluteOr(p, Get(env, "LOCALAPPDATA"), p.Join(home, "AppData", "Local"));
            var packages = p.Join(local, "Packages");
            foreach (var candidate in new[] { target, real })
            {
                if (p.IsInside(candidate, packages) && p.Segments(candidate).Length > p.Segments(packages).Length)
                {
                    var name = p.Segments(candidate)[p.Segments(packages).Length];
                    return Make(new Found(LocationKind.Virtualized, "MSIX", p.Join(p.Clean(packages), name), LocationEvidence.MsixPackage));
                }
            }

            if (NonEmpty(options.MsixPackageFamily) is { } family)
            {
                var roaming = AbsoluteOr(p, Get(env, "APPDATA"), p.Join(home, "AppData", "Roaming"));
                var cache = p.Join(packages, family, "LocalCache");
                if (p.IsInside(target, local)) return Make(new Found(LocationKind.Virtualized, "MSIX", p.Join(cache, "Local"), LocationEvidence.MsixRedirect));
                if (p.IsInside(target, roaming)) return Make(new Found(LocationKind.Virtualized, "MSIX", p.Join(cache, "Roaming"), LocationEvidence.MsixRedirect));
            }

            foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                var v = Get(env, name);
                if (v is null || !p.IsAbsolute(v)) continue;
                var root = p.Clean(v);
                if (p.IsInside(target, root)) return Make(new Found(LocationKind.Sync, "OneDrive", root, LocationEvidence.Variable));
            }
        }

        if (platform == "darwin")
        {
            var storage = p.Join(home, "Library", "CloudStorage");
            foreach (var candidate in new[] { target, real })
            {
                if (p.IsInside(candidate, storage) && p.Segments(candidate).Length > p.Segments(storage).Length)
                {
                    var name = p.Segments(candidate)[p.Segments(storage).Length];
                    var dash = name.IndexOf('-', StringComparison.Ordinal);
                    var prefix = dash > 0 ? name[..dash] : name;
                    var provider = CloudStorageProviders.GetValueOrDefault(prefix.ToLowerInvariant()) ?? prefix;
                    return Make(new Found(LocationKind.Sync, provider, p.Join(storage, name), LocationEvidence.CloudStorage));
                }
            }
        }

        var bySegment = SyncBySegments(p, target) ?? (real != target ? SyncBySegments(p, real) : null);
        if (bySegment is not null) return Make(bySegment);
        var byMarker = SyncByMarker(p, target, exists, isFile);
        if (byMarker is not null) return Make(byMarker);

        if (platform == "win32")
        {
            if (UncShare(target) is { } share) return Make(new Found(LocationKind.Network, null, share, LocationEvidence.Unc));
            if (UncShare(real) is not null) return Make(new Found(LocationKind.Network, null, p.Root(target), LocationEvidence.RealPath));
            // A removable drive on Windows needs GetDriveType; like the reference implementation, it is reported as local.
            return Make(new Found(LocationKind.Local, null, null, LocationEvidence.None));
        }

        if (platform == "darwin")
        {
            var parts = p.Segments(real);
            if (parts.Length > 0 && parts[0] is "Network" or "net")
            {
                return Make(new Found(LocationKind.Network, null, p.Join(["/", .. parts.Take(Math.Min(parts.Length, 3))]), LocationEvidence.MountPath));
            }

            // /Volumes/<name> is an external drive or a mounted share; the start-up disk resolves to "/".
            if (parts.Length >= 2 && parts[0] == "Volumes")
            {
                return Make(new Found(LocationKind.Removable, null, p.Join("/", "Volumes", parts[1]), LocationEvidence.MountPath));
            }

            return Make(new Found(LocationKind.Local, null, null, LocationEvidence.None));
        }

        var mounts = (options.Mounts ?? (platform == "linux" && same ? ReadProcMounts : () => null))();
        if (mounts is not null && MountFor(mounts, real) is { } mount && NetworkFileSystems.Contains(mount.Type))
        {
            return Make(new Found(LocationKind.Network, null, mount.Point, LocationEvidence.MountTable));
        }

        var segments = p.Segments(real);
        if (segments.Length >= 3 && segments[0] == "media")
        {
            return Make(new Found(LocationKind.Removable, null, p.Join(["/", .. segments.Take(3)]), LocationEvidence.MountPath));
        }

        if (segments.Length >= 4 && segments[0] == "run" && segments[1] == "media")
        {
            return Make(new Found(LocationKind.Removable, null, p.Join(["/", .. segments.Take(4)]), LocationEvidence.MountPath));
        }

        return Make(new Found(LocationKind.Local, null, null, LocationEvidence.None));
    }

    static bool DiskExists(string path) => File.Exists(path) || Directory.Exists(path);

    static string? ReadProcMounts()
    {
        try
        {
            return File.ReadAllText("/proc/self/mounts");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The contract name of a location kind: local, sync, network, removable, virtualized.</summary>
    public static string ContractName(this LocationKind kind) => kind switch
    {
        LocationKind.Sync => "sync",
        LocationKind.Network => "network",
        LocationKind.Removable => "removable",
        LocationKind.Virtualized => "virtualized",
        _ => "local",
    };

    /// <summary>The contract name of a location evidence, for example <c>cloud-storage</c> or <c>msix-redirect</c>.</summary>
    public static string ContractName(this LocationEvidence evidence) => evidence switch
    {
        LocationEvidence.Variable => "variable",
        LocationEvidence.CloudStorage => "cloud-storage",
        LocationEvidence.Segment => "segment",
        LocationEvidence.Marker => "marker",
        LocationEvidence.Unc => "unc",
        LocationEvidence.RealPath => "realpath",
        LocationEvidence.MountTable => "mount-table",
        LocationEvidence.MountPath => "mount-path",
        LocationEvidence.MsixPackage => "msix-package",
        LocationEvidence.MsixRedirect => "msix-redirect",
        _ => "none",
    };
}
