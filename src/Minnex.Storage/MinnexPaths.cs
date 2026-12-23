using System.Collections;
using System.Collections.ObjectModel;

namespace Tjalve.Minnex.Storage;

/// <summary>The folders of one Minnex app (contracts/storage.md, Folders).</summary>
/// <param name="Data">User data: databases, settings, corrections, files the user made. <c>~/Minnex/&lt;App&gt;</c> by default.</param>
/// <param name="Cache">Files the app can make again, in the OS cache folder.</param>
/// <param name="Logs">Logs, in the OS log folder.</param>
/// <param name="State">Machine-local app state that is not user data, such as run locks and the token file.</param>
/// <param name="Packs">The Minnex.Node pack store, outside <c>~/Minnex</c>.</param>
/// <param name="Apps">Where installed apps and services write their app records.</param>
/// <param name="Archive">The archive root.</param>
public sealed record MinnexPaths(string Data, string Cache, string Logs, string State, string Packs, string Apps, string Archive);

/// <summary>Which step of the precedence gave the data folder (contracts/storage.md, Precedence).</summary>
public enum DataSource
{
    /// <summary>A flag that the app accepts, for example <c>--data</c>.</summary>
    Flag,

    /// <summary>The app's <c>MINNEX_&lt;APP&gt;_HOME</c> variable.</summary>
    Variable,

    /// <summary><c>MINNEX_HOME</c>, joined with the app's folder name.</summary>
    MinnexHome,

    /// <summary>The folder the user chose, in <c>locations.json</c>.</summary>
    Locations,

    /// <summary>The OS default, <c>~/Minnex/&lt;App&gt;</c>.</summary>
    Default,
}

/// <summary>The input of <see cref="MinnexStorage.Paths"/>. Pure: nothing is read from the process or the disk.</summary>
public sealed class MinnexPathsInput
{
    /// <summary>The app id, for example <c>photos</c>.</summary>
    public required string App { get; init; }

    /// <summary>A Node.js platform name: <c>win32</c>, <c>darwin</c>, <c>linux</c>. Others use the Linux rules.</summary>
    public required string Platform { get; init; }

    /// <summary>The environment variables. On Windows pass a dictionary that ignores case, as the OS does.</summary>
    public required IReadOnlyDictionary<string, string?> Env { get; init; }

    /// <summary>The user's home folder, absolute.</summary>
    public required string Home { get; init; }

    /// <summary>The app's data folder flag, for example <c>--data</c>. Absolute.</summary>
    public string? Flag { get; init; }

    /// <summary>The parsed <c>locations.json</c>. Not read when <c>MINNEX_HOME</c> is set.</summary>
    public LocationsFile? Locations { get; init; }
}

/// <summary>A value that breaks the storage contract. The message names the value and says what is wrong.</summary>
public sealed class MinnexPathsException : Exception
{
    /// <summary>Makes the exception.</summary>
    public MinnexPathsException(string code, string message) : base(message) => Code = code;

    /// <summary><c>unknown-app</c>, <c>relative-path</c> or <c>invalid-locations</c>.</summary>
    public string Code { get; }
}

/// <summary>A checked folder that a sync client covers (the 0.1 check of contracts/storage.md).</summary>
public sealed record SyncWarning(string Key, string Path, string Client);

/// <summary>The app ids of contracts/storage.md and their folder names.</summary>
public static class MinnexApps
{
    static readonly (string Id, string Folder)[] Table =
    [
        ("photos", "Photos"),
        ("study", "Study"),
        ("finance", "Finance"),
        ("health", "Health"),
        ("home", "Home"),
        ("studio", "Studio"),
        ("contacts", "Contacts"),
        ("conversations", "Conversations"),
        ("calendar", "Calendar"),
        ("node", "Node"),
        ("user", "User"),
        ("archive", "Archive"),
        ("capture", "Capture"),
        ("codesessions", "CodeSessions"),
    ];

    /// <summary>The folder name of each app id, in the order of the contract table.</summary>
    public static IReadOnlyDictionary<string, string> Folders { get; } =
        new ReadOnlyDictionary<string, string>(Table.ToDictionary(t => t.Id, t => t.Folder, StringComparer.Ordinal));

    /// <summary>The app ids in the order of the contract table.</summary>
    public static IReadOnlyList<string> Ids { get; } = Table.Select(t => t.Id).ToArray();

    /// <summary>Whether a string is an app id of the contract.</summary>
    public static bool IsAppId(string value) => Folders.ContainsKey(value);

    /// <summary>The variable that sets an app's data folder, for example <c>MINNEX_PHOTOS_HOME</c> (<c>MINNEX_HOME_APP_HOME</c> for <c>home</c>).</summary>
    public static string HomeVariable(string app) => app == "home" ? "MINNEX_HOME_APP_HOME" : $"MINNEX_{app.ToUpperInvariant()}_HOME";
}

/// <summary>
/// Where Minnex apps keep their files: contracts/storage.md of minnex.core. The functions with an explicit platform,
/// environment and home folder are pure, so that every platform's rules can be checked on any OS; the
/// <c>Current</c> functions use the running process.
/// </summary>
public static partial class MinnexStorage
{
    /// <summary>The folders that the sync and location checks cover, in the order of their warnings.</summary>
    public static IReadOnlyList<string> CheckedKeys { get; } = ["data", "cache", "logs", "state", "packs", "apps"];

    /// <summary>The platform name of the running OS: <c>win32</c>, <c>darwin</c>, <c>linux</c> or <c>freebsd</c>.</summary>
    public static string CurrentPlatform { get; } =
        OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "freebsd";

    /// <summary>The environment of the running process. On Windows the names ignore case.</summary>
    public static IReadOnlyDictionary<string, string?> CurrentEnvironment()
    {
        var env = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            env[(string)entry.Key] = entry.Value as string;
        }

        return env;
    }

    /// <summary>The home folder of the running user.</summary>
    public static string CurrentHome()
    {
        if (!OperatingSystem.IsWindows())
        {
            var configured = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            {
                return configured;
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
    }

    internal static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    internal static string? Get(IReadOnlyDictionary<string, string?> env, string name) =>
        env.TryGetValue(name, out var value) ? NonEmpty(value) : null;

    static string? Required(PlatformPath p, string name, string? value)
    {
        var v = NonEmpty(value);
        if (v is null) return null;
        if (!p.IsAbsolute(v)) throw new MinnexPathsException("relative-path", $"{name} must be an absolute path: {v}");
        return p.Clean(v);
    }

    internal static string? Optional(PlatformPath p, string? value)
    {
        var v = NonEmpty(value);
        return v is null || !p.IsAbsolute(v) ? null : p.Clean(v);
    }

    static string? ChosenFolder(PlatformPath p, string app, string key, string? value)
    {
        var v = NonEmpty(value);
        if (v is null) return null;
        if (!p.IsAbsolute(v)) throw new MinnexPathsException("relative-path", $"locations.json: {app}.{key} must be an absolute path: {v}");
        return p.Clean(v);
    }

    sealed record Resolved(PlatformPath P, string Home, string Folder, string Data, DataSource Source, string? ChosenCache, string Archive);

    static Resolved Resolve(MinnexPathsInput input)
    {
        var app = input.App;
        if (!MinnexApps.IsAppId(app)) throw new MinnexPathsException("unknown-app", $"Unknown Minnex app id: {app}");
        var p = PlatformPath.For(input.Platform);
        var home = Required(p, "home", input.Home) ?? throw new MinnexPathsException("relative-path", "home must be an absolute path");
        var folder = MinnexApps.Folders[app];
        var env = input.Env;

        var flag = Required(p, "flag", input.Flag);
        var appHome = Required(p, MinnexApps.HomeVariable(app), Get(env, MinnexApps.HomeVariable(app)));
        var minnexHome = Required(p, "MINNEX_HOME", Get(env, "MINNEX_HOME"));
        var archiveHome = Required(p, "MINNEX_ARCHIVE_HOME", Get(env, "MINNEX_ARCHIVE_HOME"));

        // MINNEX_HOME is for development and test runs: they never read the user's chosen folders.
        var apps = minnexHome is null && input.Locations is not null ? input.Locations.Apps : new Dictionary<string, AppLocations>();
        apps.TryGetValue(app, out var own);
        var chosenData = ChosenFolder(p, app, "data", own?.Data);
        var chosenCache = ChosenFolder(p, app, "cache", own?.Cache);
        apps.TryGetValue("archive", out var archiveEntry);
        var chosenArchive = app == "archive" ? chosenData : ChosenFolder(p, "archive", "data", archiveEntry?.Data);

        var userRoot = minnexHome ?? p.Join(home, "Minnex");
        string data;
        DataSource source;
        if (flag is not null) (data, source) = (flag, DataSource.Flag);
        else if (appHome is not null) (data, source) = (appHome, DataSource.Variable);
        else if (minnexHome is not null) (data, source) = (p.Join(minnexHome, folder), DataSource.MinnexHome);
        else if (chosenData is not null) (data, source) = (chosenData, DataSource.Locations);
        else (data, source) = (p.Join(userRoot, folder), DataSource.Default);

        var archive = app == "archive"
            ? data
            : archiveHome ?? (minnexHome is not null ? p.Join(minnexHome, "Archive") : chosenArchive ?? p.Join(userRoot, "Archive"));
        return new Resolved(p, home, folder, data, source, chosenCache, archive);
    }

    /// <summary>
    /// The folders of one Minnex app. Pure: it reads only its input. Throws <see cref="MinnexPathsException"/> for an
    /// unknown app id or a relative flag, variable, home or chosen folder.
    /// </summary>
    public static MinnexPaths Paths(MinnexPathsInput input)
    {
        var r = Resolve(input);
        var p = r.P;
        var env = input.Env;
        var packsDir = Required(p, "MINNEX_PACKS_DIR", Get(env, "MINNEX_PACKS_DIR"));
        if (packsDir is null && Get(env, "MINNEX_HOME") is null && NonEmpty(input.Locations?.Packs) is { } movedPacks)
        {
            if (!p.IsAbsolute(movedPacks)) throw new MinnexPathsException("relative-path", $"locations.json: packs must be an absolute path: {movedPacks}");
            packsDir = p.Clean(movedPacks);
        }
        var appsDir = Required(p, "MINNEX_APPS_DIR", Get(env, "MINNEX_APPS_DIR"));

        string cache, logs, state, packsDefault, appsDefault;
        if (input.Platform == "win32")
        {
            var local = Optional(p, Get(env, "LOCALAPPDATA")) ?? p.Join(r.Home, "AppData", "Local");
            var root = p.Join(local, "Minnex");
            cache = p.Join(root, r.Folder, "Cache");
            logs = p.Join(root, r.Folder, "Logs");
            state = p.Join(root, r.Folder, "State");
            packsDefault = p.Join(root, "Packs");
            appsDefault = p.Join(root, "Apps");
        }
        else if (input.Platform == "darwin")
        {
            var support = p.Join(r.Home, "Library", "Application Support", "Minnex");
            cache = p.Join(r.Home, "Library", "Caches", "Minnex", r.Folder);
            logs = p.Join(r.Home, "Library", "Logs", "Minnex", r.Folder);
            state = p.Join(support, r.Folder);
            packsDefault = p.Join(support, "Packs");
            appsDefault = p.Join(support, "Apps");
        }
        else
        {
            var xdgCache = Optional(p, Get(env, "XDG_CACHE_HOME")) ?? p.Join(r.Home, ".cache");
            var xdgState = Optional(p, Get(env, "XDG_STATE_HOME")) ?? p.Join(r.Home, ".local", "state");
            var xdgData = Optional(p, Get(env, "XDG_DATA_HOME")) ?? p.Join(r.Home, ".local", "share");
            cache = p.Join(xdgCache, "minnex", input.App);
            logs = p.Join(xdgState, "minnex", input.App, "logs");
            state = p.Join(xdgState, "minnex", input.App, "state");
            packsDefault = p.Join(xdgData, "minnex", "packs");
            appsDefault = p.Join(xdgData, "minnex", "apps");
        }

        // MINNEX_LOCAL_ROOT moves the machine-local folders (cache, logs, state); MINNEX_HOME does not (storage contract 1.2).
        var localRoot = Required(p, "MINNEX_LOCAL_ROOT", Get(env, "MINNEX_LOCAL_ROOT"));
        if (localRoot is not null)
        {
            cache = p.Join(localRoot, r.Folder, "Cache");
            logs = p.Join(localRoot, r.Folder, "Logs");
            state = p.Join(localRoot, r.Folder, "State");
        }

        return new MinnexPaths(r.Data, r.ChosenCache ?? cache, logs, state, packsDir ?? packsDefault, appsDir ?? appsDefault, r.Archive);
    }

    /// <summary>
    /// Where the data folder comes from. An app may make a missing data folder only for <see cref="DataSource.Default"/>
    /// and <see cref="DataSource.MinnexHome"/> (see <see cref="OpenDataFolder"/>).
    /// </summary>
    public static DataSource DataSourceOf(MinnexPathsInput input) => Resolve(input).Source;

    /// <summary>The Minnex root that holds README.txt: <c>MINNEX_HOME</c>, else <c>~/Minnex</c>.</summary>
    public static string MinnexRoot(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var p = PlatformPath.For(platform);
        var h = Required(p, "home", home) ?? throw new MinnexPathsException("relative-path", "home must be an absolute path");
        return Required(p, "MINNEX_HOME", Get(env, "MINNEX_HOME")) ?? p.Join(h, "Minnex");
    }

    /// <summary>
    /// Where <c>locations.json</c> lives: <c>%LOCALAPPDATA%\Minnex</c>, <c>~/Library/Application Support/Minnex</c>, or
    /// <c>$XDG_CONFIG_HOME/minnex</c>. It is outside <c>~/Minnex</c>, because it says where the parts of <c>~/Minnex</c> are.
    /// </summary>
    public static string LocationsFilePath(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var p = PlatformPath.For(platform);
        var h = Required(p, "home", home) ?? throw new MinnexPathsException("relative-path", "home must be an absolute path");
        if (platform == "win32") return p.Join(Optional(p, Get(env, "LOCALAPPDATA")) ?? p.Join(h, "AppData", "Local"), "Minnex", "locations.json");
        if (platform == "darwin") return p.Join(h, "Library", "Application Support", "Minnex", "locations.json");
        return p.Join(Optional(p, Get(env, "XDG_CONFIG_HOME")) ?? p.Join(h, ".config"), "minnex", "locations.json");
    }

    static readonly (Func<string, bool> Test, string Client)[] SegmentClients =
    [
        (s => s == "onedrive" || s.StartsWith("onedrive - ", StringComparison.Ordinal), "OneDrive"),
        (s => s == "dropbox" || s.StartsWith("dropbox (", StringComparison.Ordinal), "Dropbox"),
        (s => s is "iclouddrive" or "icloud drive" or "mobile documents", "iCloud Drive"),
        (s => s is "google drive" or "my drive", "Google Drive"),
        (s => s == "proton drive", "Proton Drive"),
        (s => s == "nextcloud", "Nextcloud"),
        (s => s == "pcloud drive", "pCloud"),
    ];

    internal static string? SegmentClient(string segment)
    {
        var s = segment.ToLowerInvariant();
        foreach (var (test, client) in SegmentClients)
        {
            if (test(s)) return client;
        }

        return null;
    }

    /// <summary>The sync client that covers a path, or null. Reads only the path (the 0.1 check).</summary>
    public static string? SyncClientFor(string value, string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var p = PlatformPath.For(platform);
        if (platform == "win32")
        {
            foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                var root = Optional(p, Get(env, name));
                if (root is not null && p.IsInside(value, root)) return "OneDrive";
            }
        }

        if (platform == "darwin")
        {
            var storage = p.Join(home, "Library", "CloudStorage");
            if (p.IsInside(value, storage))
            {
                var rest = p.Segments(value).Skip(p.Segments(storage).Length).ToArray();
                if (rest.Length > 0)
                {
                    var name = rest[0];
                    var dash = name.IndexOf('-', StringComparison.Ordinal);
                    return dash > 0 ? name[..dash] : name;
                }
            }
        }

        foreach (var segment in p.Segments(value))
        {
            if (SegmentClient(segment) is { } client) return client;
        }

        return null;
    }

    /// <summary>
    /// One warning for each checked folder (<see cref="CheckedKeys"/>) that a sync client covers. The archive is exempt.
    /// Apps use <see cref="LocationWarnings"/>, which also finds Syncthing, shares, removable drives and MSIX folders.
    /// </summary>
    public static IReadOnlyList<SyncWarning> SyncWarnings(IReadOnlyDictionary<string, string> paths, string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var output = new List<SyncWarning>();
        foreach (var key in CheckedKeys)
        {
            if (!paths.TryGetValue(key, out var value)) continue;
            if (SyncClientFor(value, platform, env, home) is { } client) output.Add(new SyncWarning(key, value, client));
        }

        return output;
    }

    /// <summary>The checked folders of a <see cref="MinnexPaths"/> by key: data, cache, logs, state, packs, apps.</summary>
    public static IReadOnlyDictionary<string, string> CheckedFolders(MinnexPaths paths) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["data"] = paths.Data,
        ["cache"] = paths.Cache,
        ["logs"] = paths.Logs,
        ["state"] = paths.State,
        ["packs"] = paths.Packs,
        ["apps"] = paths.Apps,
    };

    static MinnexPathsInput CurrentInput(string app, string? flag)
    {
        var env = CurrentEnvironment();
        var home = CurrentHome();
        var locations = Get(env, "MINNEX_HOME") is null ? LocationsFile.Read(LocationsFilePath(CurrentPlatform, env, home)) : null;
        return new MinnexPathsInput { App = app, Platform = CurrentPlatform, Env = env, Home = home, Flag = flag, Locations = locations };
    }

    /// <summary><see cref="Paths"/> for the running process. Reads <c>locations.json</c> unless <c>MINNEX_HOME</c> is set.</summary>
    public static MinnexPaths CurrentPaths(string app, string? flag = null) => Paths(CurrentInput(app, flag));

    /// <summary><see cref="DataSourceOf"/> for the running process, with the same inputs as <see cref="CurrentPaths"/>.</summary>
    public static DataSource CurrentDataSource(string app, string? flag = null) => DataSourceOf(CurrentInput(app, flag));

    /// <summary>The name of a data source in the contract: flag, variable, minnex-home, locations, default.</summary>
    public static string ContractName(this DataSource source) => source switch
    {
        DataSource.Flag => "flag",
        DataSource.Variable => "variable",
        DataSource.MinnexHome => "minnex-home",
        DataSource.Locations => "locations",
        _ => "default",
    };
}
