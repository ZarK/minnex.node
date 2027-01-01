namespace Minnex.Node.Host;

/// <summary>
/// The folders of Minnex Node, by the storage contract (minnex.core contracts/storage.md).
/// <c>data</c> holds the settings, <c>state</c> the lock, the token, and the Unix socket,
/// and <c>apps</c> the app records of every installed app.
/// </summary>
public sealed record NodePaths(string Data, string Cache, string Logs, string State, string Apps)
{
    public const string AppId = "node";
    public const string FolderName = "Node";

    public enum Platform { Windows, MacOS, Linux }

    public static Platform CurrentPlatform =>
        OperatingSystem.IsWindows() ? Platform.Windows
        : OperatingSystem.IsMacOS() ? Platform.MacOS
        : Platform.Linux;

    /// <summary>The paths for this process: real environment, home folder, and platform.</summary>
    public static NodePaths Resolve(string? dataFlag = null) =>
        Resolve(
            CurrentPlatform,
            name => Environment.GetEnvironmentVariable(name),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
            dataFlag);

    /// <summary>
    /// The paths for a given platform, environment, and home folder. A flag or <c>MINNEX_*</c>
    /// value that is not absolute is an error, as the storage contract says.
    /// </summary>
    public static NodePaths Resolve(Platform platform, Func<string, string?> env, string home, string? dataFlag = null)
    {
        string? Var(string name)
        {
            var value = env(name);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        string Absolute(string value, string name)
        {
            if (!IsAbsolute(value, platform))
                throw new NodePathException($"{name} must be an absolute path: {value}");
            return value;
        }

        string Join(params string[] parts) => Normalize(string.Join(Separator(platform), parts), platform);

        string data;
        if (dataFlag is { Length: > 0 }) data = Absolute(dataFlag, "--data");
        else if (Var("MINNEX_NODE_HOME") is { } nodeHome) data = Absolute(nodeHome, "MINNEX_NODE_HOME");
        else if (Var("MINNEX_HOME") is { } minnexHome) data = Join(Absolute(minnexHome, "MINNEX_HOME"), FolderName);
        else data = Join(home, "Minnex", FolderName);

        string cache, logs, state, apps;
        switch (platform)
        {
            case Platform.Windows:
            {
                var local = Var("LOCALAPPDATA") is { } la && IsAbsolute(la, platform) ? la : Join(home, "AppData", "Local");
                cache = Join(local, "Minnex", FolderName, "Cache");
                logs = Join(local, "Minnex", FolderName, "Logs");
                state = Join(local, "Minnex", FolderName, "State");
                apps = Join(local, "Minnex", "Apps");
                break;
            }
            case Platform.MacOS:
                cache = Join(home, "Library", "Caches", "Minnex", FolderName);
                logs = Join(home, "Library", "Logs", "Minnex", FolderName);
                state = Join(home, "Library", "Application Support", "Minnex", FolderName);
                apps = Join(home, "Library", "Application Support", "Minnex", "Apps");
                break;
            default:
            {
                string Xdg(string name, params string[] fallback) =>
                    Var(name) is { } v && IsAbsolute(v, platform) ? v : Join([home, .. fallback]);
                cache = Join(Xdg("XDG_CACHE_HOME", ".cache"), "minnex", AppId);
                var xdgState = Xdg("XDG_STATE_HOME", ".local", "state");
                logs = Join(xdgState, "minnex", AppId, "logs");
                state = Join(xdgState, "minnex", AppId, "state");
                apps = Join(Xdg("XDG_DATA_HOME", ".local", "share"), "minnex", "apps");
                break;
            }
        }

        // MINNEX_LOCAL_ROOT moves the machine-local folders (cache, logs, state), on every platform; the data folder and
        // the apps folder have their own variables (storage contract 1.2).
        if (Var("MINNEX_LOCAL_ROOT") is { } localRoot)
        {
            var root = Absolute(localRoot, "MINNEX_LOCAL_ROOT");
            cache = Join(root, FolderName, "Cache");
            logs = Join(root, FolderName, "Logs");
            state = Join(root, FolderName, "State");
        }

        if (Var("MINNEX_APPS_DIR") is { } appsDir) apps = Normalize(Absolute(appsDir, "MINNEX_APPS_DIR"), platform);

        return new NodePaths(Normalize(data, platform), cache, logs, state, apps);
    }

    /// <summary>Creates the folders that Node writes to. On macOS and Linux, <c>state</c> is 0700.</summary>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Apps);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(State);
        else
        {
            Directory.CreateDirectory(State, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // A launcher may have created the folder first, with the default mode.
            File.SetUnixFileMode(State, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The name of a file in <c>state</c> that belongs to one Node: <paramref name="name"/> for the Node
    /// of the user, and the name with a short hash of <c>--socket</c> for a test Node, for example
    /// <c>node-3f2a9c1b7d4e.lock</c>. The state folder is the OS default only (storage contract),
    /// so this keeps the lock and the token of a test Node apart from those of the user.
    /// </summary>
    public static string InstanceFile(string name, string? socket)
    {
        if (string.IsNullOrEmpty(socket)) return name;
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(socket)))[..12];
        var extension = Path.GetExtension(name);
        return $"{Path.GetFileNameWithoutExtension(name)}-{hash}{extension}";
    }

    static string Separator(Platform platform) => platform == Platform.Windows ? "\\" : "/";

    static bool IsAbsolute(string path, Platform platform) =>
        platform == Platform.Windows
            ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/')
              || path.StartsWith(@"\\", StringComparison.Ordinal)
            : path.StartsWith('/');

    static string Normalize(string path, Platform platform)
    {
        var sep = Separator(platform);
        if (platform == Platform.Windows) path = path.Replace('/', '\\');
        var unc = platform == Platform.Windows && path.StartsWith(@"\\", StringComparison.Ordinal);
        var root = unc ? @"\\" : platform == Platform.Windows ? "" : "/";
        var keep = platform == Platform.Windows && !unc ? 1 : 0; // the drive letter stays
        var segments = new List<string>();
        foreach (var part in path.Split(sep[0], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." && segments.Count > keep) { segments.RemoveAt(segments.Count - 1); continue; }
            segments.Add(part);
        }
        return root + string.Join(sep, segments);
    }
}

public sealed class NodePathException(string message) : Exception(message);
