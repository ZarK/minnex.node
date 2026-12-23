using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tjalve.Minnex.Storage;

/// <summary>A data folder that is missing or is a file. The app stops and shows the message.</summary>
public sealed class DataFolderException : Exception
{
    /// <summary>Makes the exception.</summary>
    public DataFolderException(string code, string folder, string message) : base(message)
    {
        Code = code;
        Folder = folder;
    }

    /// <summary><c>missing</c> or <c>not-a-folder</c>.</summary>
    public string Code { get; }

    /// <summary>The data folder.</summary>
    public string Folder { get; }
}

/// <summary>Who holds an app lock.</summary>
public sealed record AppLockInfo(string App, string Data, int Pid, string Hostname, string StartedAt);

/// <summary>Another live instance of the app holds the lock of this data folder.</summary>
public sealed class AppLockedException : Exception
{
    /// <summary>Makes the exception.</summary>
    public AppLockedException(string app, string data, AppLockInfo? holder)
        : base($"Another {app} is already running with the data folder {data}"
            + (holder is not null ? $" (process {holder.Pid}, started {holder.StartedAt})." : ".")
            + " Close it first, or switch to it.") => Holder = holder;

    /// <summary>Always <c>locked</c>.</summary>
    public string Code => "locked";

    /// <summary>The holder, when its lock file could be read.</summary>
    public AppLockInfo? Holder { get; }
}

/// <summary>A held app lock. Dispose releases it.</summary>
public sealed class AppLock : IDisposable
{
    readonly AppLockInfo info;
    bool released;

    internal AppLock(string path, AppLockInfo info)
    {
        Path = path;
        this.info = info;
    }

    /// <summary>The lock file.</summary>
    public string Path { get; }

    /// <summary>Removes the lock file when it is still this lock.</summary>
    public void Dispose()
    {
        if (released) return;
        released = true;
        var current = MinnexStorage.ReadLock(Path);
        if (current is not null && MinnexStorage.SameLock(current, info)) File.Delete(Path);
    }
}

/// <summary>The folders an Electron app sets before it is ready (contracts/storage.md, Electron apps).</summary>
public sealed record ElectronPaths(string Data, string UserData, string SessionData, string Logs, string CrashDumps, string DiskCache);

public static partial class MinnexStorage
{
    static string ChosenBy(string app, DataSource source) => source switch
    {
        DataSource.Flag => "a command-line option",
        DataSource.Variable => MinnexApps.IsAppId(app) ? $"the {MinnexApps.HomeVariable(app)} variable" : "a variable",
        DataSource.MinnexHome => "the MINNEX_HOME variable",
        DataSource.Locations => "you, in the app's settings (locations.json)",
        _ => "default",
    };

    /// <summary>
    /// Opens the data folder of an app at start-up. A missing custom data folder (<see cref="DataSource.Locations"/>,
    /// <see cref="DataSource.Flag"/>, or <see cref="DataSource.Variable"/>) stops the app with
    /// <see cref="DataFolderException"/> <c>missing</c> instead of making an empty one: the drive may be disconnected
    /// or the folder moved, and an empty folder would split the user's data. When the source is
    /// <see cref="DataSource.Default"/> or <see cref="DataSource.MinnexHome"/> and the folder is missing,
    /// <see cref="OpenDataFolder"/> creates it cleanly so deleting <c>~/Minnex/&lt;App&gt;</c> always starts fresh.
    /// <paramref name="state"/> is accepted for caller compatibility and is not read or written.
    /// Returns whether it made the folder.
    /// </summary>
    public static bool OpenDataFolder(string app, string data, DataSource source, string? state = null)
    {
        _ = state;
        var name = MinnexApps.Folders.GetValueOrDefault(app) ?? app;
        if (File.Exists(data) && !Directory.Exists(data))
        {
            throw new DataFolderException("not-a-folder", data, $"The {name} data folder {data} is a file, not a folder. Move the file, or choose another folder.");
        }

        if (Directory.Exists(data))
        {
            return false;
        }

        var mayCreate = source is DataSource.Default or DataSource.MinnexHome;
        if (!mayCreate)
        {
            var why = $"The folder was chosen by {ChosenBy(app, source)}.";
            throw new DataFolderException(
                "missing",
                data,
                $"The {name} data folder {data} is missing. {why} If it is on a drive that is not connected, connect the drive "
                + $"and start {name} again. If you moved the folder, choose its new place. {name} does not make an empty folder "
                + "in its place, so that your data does not split in two.");
        }

        Directory.CreateDirectory(data);
        return true;
    }

    /// <summary>The lock file of an app and data folder: <c>&lt;state&gt;/locks/&lt;first 16 hex of sha256(app + "\n" + data)&gt;.lock</c>.</summary>
    public static string AppLockPath(string app, string data, string state, string? platform = null)
    {
        var full = Path.GetFullPath(data);
        var key = $"{app}\n{((platform ?? CurrentPlatform) == "win32" ? full.ToLowerInvariant() : full)}";
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        return Path.Combine(state, "locks", $"{name}.lock");
    }

    internal static AppLockInfo? ReadLock(string file)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(file));
            if (node?["pid"] is not JsonValue pid || pid.GetValueKind() != JsonValueKind.Number) return null;
            return new AppLockInfo(
                node["app"]?.GetValue<string>() ?? "",
                node["data"]?.GetValue<string>() ?? "",
                pid.GetValue<int>(),
                node["hostname"]?.GetValue<string>() ?? "",
                node["startedAt"]?.GetValue<string>() ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    internal static bool SameLock(AppLockInfo a, AppLockInfo b) => a.Pid == b.Pid && a.Hostname == b.Hostname && a.StartedAt == b.StartedAt;

    static bool UnreadableAndOld(string file)
    {
        try
        {
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// The program name and start time of a process, or null when there is no such process. The start time is null when the
    /// system does not tell it (another account's process). A test replaces it.
    /// </summary>
    internal static Func<int, (string Name, DateTimeOffset? Started)?> ReadProcess { get; set; } = ReadSystemProcess;

    static (string Name, DateTimeOffset? Started)? ReadSystemProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return null;
            DateTimeOffset? started = null;
            try
            {
                started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }

            return (process.ProcessName, started);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the process a lock names is still the instance that took it: the number is alive, its program is the one this
    /// instance runs, and the lock was not written before the process started. A killed instance leaves its lock, and the system can give its number to
    /// another program, which must not keep the lock for ever.
    /// </summary>
    static bool HolderIsLive(AppLockInfo holder)
    {
        if (ReadProcess(holder.Pid) is not { } found) return false;
        // The program is named by its path; a host that has none is named by its process.
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        if (string.IsNullOrEmpty(own))
        {
            using var self = Process.GetCurrentProcess();
            own = self.ProcessName;
        }

        if (!string.Equals(found.Name, own, StringComparison.OrdinalIgnoreCase)) return false;

        // The lock lives in the state folder of one account, and an instance of that account tells its start time. A process whose
        // start time the system keeps back is another account's, so it is not the instance that took this lock.
        if (found.Started is not { } started) return false;

        // A lock that says no start time cannot be told from the instance it names: the instance is taken to be live.
        if (!DateTimeOffset.TryParse(holder.StartedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var lockStarted)) return true;

        // A process that got a number after the instance that held it ended started after that instance wrote its lock. An instance
        // that takes its lock late, long after it started, is the same instance, so there is no upper bound.
        return lockStarted >= started - TimeSpan.FromSeconds(5);
    }

    /// <summary>How long after a process started a record of it may be dated before the process counts as another: clocks and seconds round.</summary>
    static readonly TimeSpan RecordMargin = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether the process that a record or lock names (<paramref name="pid"/>, written at <paramref name="recordedAt"/>) can still be the
    /// one that wrote it: the number is alive and its process started no later than the record. A process that started after the
    /// record was written has the number from another process that ended, because a killed owner leaves its record behind and the
    /// system hands out its number again. A start time that the system keeps back, or a record time that does not parse, counts as
    /// the owner, as before.
    /// </summary>
    public static bool ProcessCanHaveWritten(int pid, string? recordedAt)
    {
        if (ReadProcess(pid) is not { } found) return false;
        if (found.Started is not { } started
            || !DateTimeOffset.TryParse(recordedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var recorded))
        {
            return true;
        }

        return started <= recorded + RecordMargin;
    }

    static bool StaleHolder(AppLockInfo holder, DateTimeOffset bootTime)
    {
        if (DateTimeOffset.TryParse(holder.StartedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var started)
            && started < bootTime - TimeSpan.FromSeconds(10))
        {
            return true;
        }

        return !HolderIsLive(holder);
    }

    /// <summary>Moves a stale lock to a unique name, so that of two instances that both judged it stale only one takes it over.</summary>
    internal static (bool Retry, AppLockInfo? Holder) ClaimStaleLock(string file, AppLockInfo? judged)
    {
        var quarantine = $"{file}.stale-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        try
        {
            File.Move(file, quarantine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (true, null);
        }

        var moved = ReadLock(quarantine);
        var same = judged is null ? moved is null && UnreadableAndOld(quarantine) : moved is not null && SameLock(moved, judged);
        if (!same)
        {
            // A fresh lock that another instance took in between: put it back unless a newer one is there.
            try
            {
                File.Move(quarantine, file, overwrite: false);
            }
            catch (IOException)
            {
            }
        }

        // The lock stays under its new name: the record of what was taken over, or the copy of a lock that another instance had
        // already replaced and that could not be put back. Nothing is deleted.
        return same ? (true, null) : (false, moved);
    }

    /// <summary>
    /// Takes the lock that lets one instance of an app run per data folder. The lock lives in the app's state folder,
    /// which is machine-local, so a sync client does not copy it. A lock whose process is gone, or that was taken
    /// before the last boot, is taken over. Throws <see cref="AppLockedException"/> when another live instance holds it.
    /// </summary>
    public static AppLock AcquireAppLock(string app, string data, string state, DateTimeOffset? bootTime = null)
    {
        var file = AppLockPath(app, data, state);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var info = new AppLockInfo(app, Path.GetFullPath(data), Environment.ProcessId, System.Net.Dns.GetHostName(), DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        var boot = bootTime ?? DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        AppLockInfo? holder = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    var json = new JsonObject
                    {
                        ["app"] = info.App,
                        ["data"] = info.Data,
                        ["pid"] = info.Pid,
                        ["hostname"] = info.Hostname,
                        ["startedAt"] = info.StartedAt,
                    };
                    stream.Write(Encoding.UTF8.GetBytes(json.ToJsonString() + "\n"));
                }

                return new AppLock(file, info);
            }
            catch (IOException) when (File.Exists(file))
            {
                holder = ReadLock(file);
                var stale = holder is null ? UnreadableAndOld(file) : holder.Hostname == info.Hostname && StaleHolder(holder, boot);
                if (!stale) throw new AppLockedException(app, info.Data, holder);
                var (retry, claimed) = ClaimStaleLock(file, holder);
                if (!retry) throw new AppLockedException(app, info.Data, claimed);
            }
        }

        throw new AppLockedException(app, info.Data, holder);
    }

    /// <summary>The signature that starts every cache directory tag (https://bford.info/cachedir/).</summary>
    public const string CacheDirSignature = "Signature: 8a477f597d28d172789f06886806bc55";

    /// <summary>The text of <c>CACHEDIR.TAG</c>.</summary>
    public const string CacheDirTagText =
        CacheDirSignature + "\n"
        + "# This file is a cache directory tag created by Minnex.\n"
        + "# The files in this folder can be made again. Backup tools can leave this folder out.\n"
        + "# For information about cache directory tags, see https://bford.info/cachedir/\n";

    /// <summary>
    /// Marks a folder as a cache, so that backup tools and indexers leave it out. Makes the folder. Writes
    /// <c>CACHEDIR.TAG</c> and, on macOS, <c>.metadata_never_index</c>. Returns the files it wrote.
    /// </summary>
    public static IReadOnlyList<string> MarkCacheFolder(string folder, string? platform = null)
    {
        Directory.CreateDirectory(folder);
        var written = new List<string>();
        var tag = Path.Combine(folder, "CACHEDIR.TAG");
        if (!(File.Exists(tag) && File.ReadAllText(tag).StartsWith(CacheDirSignature, StringComparison.Ordinal)))
        {
            File.WriteAllText(tag, CacheDirTagText);
            written.Add(tag);
        }

        if ((platform ?? CurrentPlatform) == "darwin")
        {
            var marker = Path.Combine(folder, ".metadata_never_index");
            if (!File.Exists(marker))
            {
                File.WriteAllText(marker, "");
                written.Add(marker);
            }
        }

        return written;
    }

    /// <summary>The macOS extended attribute that excludes a folder from Time Machine backups.</summary>
    public const string TimeMachineExcludeAttribute = "com.apple.metadata:com_apple_backup_excludeItem";

    /// <summary>
    /// The binary property list (<c>bplist00</c>) encoding the ASCII string <c>com.apple.backupd</c>, as lowercase hex,
    /// written to <see cref="TimeMachineExcludeAttribute"/> on macOS.
    /// </summary>
    public const string TimeMachineExcludeValueHex =
        "62706c69737430305f1011636f6d2e6170706c652e6261636b75706408000000000000010100000000000000010000000000000000000000000000001c";

    static readonly byte[] TimeMachineExcludeBytes = Convert.FromHexString(TimeMachineExcludeValueHex);

    /// <summary>The binary property list bytes written to <see cref="TimeMachineExcludeAttribute"/> on macOS.</summary>
    public static ReadOnlySpan<byte> TimeMachineExcludeValue => TimeMachineExcludeBytes;

    /// <summary>Sets an extended attribute on macOS. Replaced in tests so darwin behavior can be checked on any OS.</summary>
    internal static Action<string, string, byte[]> SetDarwinXattr { get; set; } = WriteDarwinXattr;

    /// <summary>
    /// Ensures the <c>packs</c> folder exists and, on macOS (<c>darwin</c>), sets
    /// <see cref="TimeMachineExcludeAttribute"/> to <see cref="TimeMachineExcludeValue"/> so Time Machine skips
    /// re-downloadable model and map packs. On Windows and Linux this ensures the folder exists and sets no attribute.
    /// Returns whether the Time Machine exclusion attribute was applied.
    /// </summary>
    public static bool MarkPacksFolder(string folder, string? platform = null, Action<string, string, byte[]>? setXattr = null)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Packs folder path must not be empty.", nameof(folder));
        var target = Path.GetFullPath(folder);
        if (File.Exists(target) && !Directory.Exists(target)) throw new IOException($"Packs path is not a directory: {target}");
        Directory.CreateDirectory(target);
        if ((platform ?? CurrentPlatform) == "darwin")
        {
            var writer = setXattr ?? SetDarwinXattr;
            writer(target, TimeMachineExcludeAttribute, (byte[])TimeMachineExcludeBytes.Clone());
            return true;
        }

        return false;
    }

    static unsafe void WriteDarwinXattr(string path, string name, byte[] value)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Setting macOS extended attributes requires macOS.");
        fixed (byte* ptr = value)
        {
            var result = DarwinSetXattr(path, name, ptr, (nuint)value.Length, 0, 0);
            if (result != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                throw new IOException($"setxattr({name}) failed for {path} with errno {errno}.");
            }
        }
    }

    [LibraryImport("libSystem.dylib", EntryPoint = "setxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int DarwinSetXattr(string path, string name, byte* value, nuint size, uint position, int options);

    /// <summary>The version of the README text. Raised when the text changes, so apps write it again.</summary>
    public const int MinnexReadmeVersion = 1;

    /// <summary>The README.txt of the Minnex root.</summary>
    public static readonly string MinnexReadmeText =
        "This is your Minnex folder.\n"
        + "\n"
        + "Each Minnex app keeps your data in its own folder here: Photos, Study, Finance, Health, and the others.\n"
        + "This is everything you would lose: databases, settings, corrections, and the files you made.\n"
        + "\n"
        + "Back up this folder with your own tool. Minnex does not make, schedule, or check backups.\n"
        + "Close the Minnex apps before you copy this folder, so that no database is copied in the middle of a write.\n"
        + "\n"
        + "Caches, logs, and downloaded models live in your system's cache and app folders,\n"
        + "and the apps can make or download them again.\n"
        + "\n"
        + "Keep this folder out of OneDrive, Dropbox, iCloud Drive, and other sync clients: a sync client can copy\n"
        + "a database while an app writes to it. The archive folder is the exception; it is made to be synchronized.\n"
        + "\n"
        + "Your photos, documents, and other source files stay where they are.\n"
        + "\n"
        + $"minnex-readme {MinnexReadmeVersion}\n";

    [GeneratedRegex(@"minnex-readme (\d+)")]
    private static partial Regex ReadmeMarker();

    /// <summary>
    /// Writes README.txt in the Minnex root when it is missing or has an older <c>minnex-readme</c> line. A README.txt
    /// without that line is the user's own file and stays as it is. Makes the root. Returns whether it wrote the file.
    /// </summary>
    public static bool WriteMinnexReadme(string root, string? platform = null)
    {
        var file = Path.Combine(root, "README.txt");
        if (File.Exists(file))
        {
            var match = ReadmeMarker().Match(File.ReadAllText(file));
            if (!match.Success || int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= MinnexReadmeVersion) return false;
        }

        var text = (platform ?? CurrentPlatform) == "win32" ? MinnexReadmeText.Replace("\n", "\r\n", StringComparison.Ordinal) : MinnexReadmeText;
        StorageFiles.WriteWhole(file, text);
        return true;
    }

    /// <summary>
    /// The folders an Electron app sets before it is ready, so that Chromium writes nothing in <c>%APPDATA%</c> or
    /// <c>~/.config</c> and nothing in the user's data folder. Pure.
    /// </summary>
    public static ElectronPaths ElectronPathsOf(MinnexPaths paths, string? platform = null)
    {
        var p = PlatformPath.For(platform ?? CurrentPlatform);
        return new ElectronPaths(
            paths.Data,
            p.Join(paths.State, "Electron"),
            p.Join(paths.State, "Electron"),
            paths.Logs,
            p.Join(paths.Logs, "Crashes"),
            p.Join(paths.Cache, "Chromium"));
    }
}
