using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Client;

/// <summary>One installed copy of a service.</summary>
/// <param name="Source"><c>services</c>: the stable folder in the services folder; <c>record</c>: the copy that wrote the app record; <c>given</c>: passed by the caller.</param>
public sealed record ServiceCopy(string App, string Version, string Command, IReadOnlyList<string> Args, string Source);

/// <summary>What the launcher did.</summary>
/// <param name="Action"><c>found</c>: a current copy ran; <c>started</c>: no copy ran; <c>took-over</c>: a newer copy started while an older one drains.</param>
public sealed record Launch(string App, string Action, AppRecord Record, NodeEndpoint Endpoint, ServiceCopy? Started = null, int? DrainedPid = null, string? DrainedVersion = null);

/// <summary>The options of the launcher.</summary>
public sealed record LauncherOptions
{
    /// <summary>The apps folder. Default: the apps folder of contracts/storage.md, or MINNEX_APPS_DIR.</summary>
    public string? Apps { get; init; }

    /// <summary>The state folder of the service, for the launch lock. Default: its state folder of contracts/storage.md.</summary>
    public string? State { get; init; }

    /// <summary>The services folder. Default: <see cref="MinnexFolders.Services"/> (MINNEX_SERVICES_DIR overrides it).</summary>
    public string? Services { get; init; }

    /// <summary>More copies, for example one that an app carries with it.</summary>
    public IReadOnlyList<ServiceCopy> Copies { get; init; } = [];

    /// <summary>How long to wait for a start. Default 10 s.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for the launch lock that another launcher holds. Default 30 s.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The path that asks an older copy to drain. Default /v1/drain (Minnex.Node).</summary>
    public string DrainPath { get; init; } = "/v1/drain";

    /// <summary>Lines for a log.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// The service launcher of contracts/surfaces.md (Service launcher), the same rules as the TypeScript launcher of
/// @tjalve/minnex-node-client: it finds a running service through its app record, starts the newest installed copy when
/// none runs, and lets a newer copy take over from an older one, which drains. Minnex.Node uses it through
/// <see cref="NodeApi.EnsureNodeAsync"/>; Minnex.User will use it the same way.
/// </summary>
public static partial class ServiceLauncher
{
    public const string ServiceManifestFormat = "minnex.service/1";
    public const string LaunchLockFile = "launch.lock";
    static readonly TimeSpan StaleLock = TimeSpan.FromSeconds(60);

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVer();

    public static bool IsVersion(string value) => SemVer().IsMatch(value);

    /// <summary>Compares two semantic versions: negative when <paramref name="a"/> is older. A pre-release is older than its release.</summary>
    public static int CompareVersions(string a, string b)
    {
        var x = SemVer().Match(a);
        var y = SemVer().Match(b);
        if (!x.Success || !y.Success) throw new ArgumentException($"Not a version: {(x.Success ? b : a)}");
        for (var i = 1; i <= 3; i++)
        {
            var d = decimal.Parse(x.Groups[i].Value).CompareTo(decimal.Parse(y.Groups[i].Value));
            if (d != 0) return d;
        }
        var px = x.Groups[4].Success ? x.Groups[4].Value : null;
        var py = y.Groups[4].Success ? y.Groups[4].Value : null;
        if (px == py) return 0;
        if (px is null) return 1;
        if (py is null) return -1;
        var ax = px.Split('.');
        var ay = py.Split('.');
        for (var i = 0; i < Math.Max(ax.Length, ay.Length); i++)
        {
            if (i >= ax.Length) return -1;
            if (i >= ay.Length) return 1;
            var ns = ax[i].All(char.IsAsciiDigit);
            var nt = ay[i].All(char.IsAsciiDigit);
            if (ns && nt)
            {
                var c = decimal.Parse(ax[i]).CompareTo(decimal.Parse(ay[i]));
                if (c != 0) return c;
                continue;
            }
            if (ns != nt) return ns ? -1 : 1;
            var o = string.CompareOrdinal(ax[i], ay[i]);
            if (o != 0) return o < 0 ? -1 : 1;
        }
        return 0;
    }

    // ---------- app records ----------

    /// <summary>
    /// Reads <c>&lt;apps&gt;/&lt;app&gt;.json</c> with the reader of Tjalve.Minnex.Storage. Null when it is missing (the app is
    /// not installed). A record that breaks the contract throws <see cref="SurfaceException"/>.
    /// </summary>
    public static AppRecord? ReadAppRecord(string apps, string app) => AppRecord.Read(app, apps);

    /// <summary>The endpoint of a running record: the pipe or socket, or the URL with the token of its token file.</summary>
    public static NodeEndpoint EndpointOf(RunningInfo running)
    {
        if (running.Socket is { } socket) return NodeEndpoint.ForSocket(socket);
        if (running.Url is { } url && running.TokenFile is { } tokenFile) return NodeEndpoint.ForUrl(new Uri(url), File.ReadAllText(tokenFile).Trim());
        throw new InvalidDataException("The record names no endpoint.");
    }

    /// <summary>The state of a service by the reader rules of contracts/surfaces.md, with GET /health over the pipe or socket.</summary>
    /// <param name="State"><c>running</c>, <c>draining</c>, <c>unresponsive</c>, or <c>stopped</c>.</param>
    public sealed record Probe(string State, AppRecord? Record, NodeEndpoint? Endpoint = null, string? Version = null, string? Reason = null);

    public static async Task<Probe> ProbeAsync(string apps, string app, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var record = ReadAppRecord(apps, app);
        if (record is null) return new Probe("stopped", null, Reason: "not installed");
        if (record.Running is not { } running) return new Probe("stopped", record, Reason: "running is null");
        if (!MinnexStorage.ProcessCanHaveWritten(running.Pid, running.StartedAt)) return new Probe("stopped", record, Reason: $"the process {running.Pid} is gone, or the number belongs to another program now");
        NodeEndpoint endpoint;
        try
        {
            endpoint = EndpointOf(running);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or UriFormatException)
        {
            return new Probe("stopped", record, Reason: $"the endpoint cannot be read: {e.Message}");
        }
        using var http = NodeApi.CreateHttp(endpoint, timeout ?? TimeSpan.FromSeconds(2));
        try
        {
            using var response = await http.GetAsync("/health", cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            string? Field(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var status = Field("status");
            if ((int)response.StatusCode == 200 && Field("app") == app && status == "draining") return new Probe("draining", record);
            if ((int)response.StatusCode != 200 || status != "ok") return new Probe("stopped", record, Reason: $"GET /health answered {(int)response.StatusCode}");
            if (Field("app") != app) return new Probe("stopped", record, Reason: $"GET /health names the app {Field("app")}");
            return new Probe("running", record, endpoint, Field("version") ?? record.Version);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Probe("unresponsive", record, Reason: "GET /health did not answer in time");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException)
        {
            return new Probe("stopped", record, Reason: $"GET /health failed: {e.Message}");
        }
    }

    // ---------- installed copies ----------

    /// <summary>
    /// The installed copy in <c>&lt;services&gt;/&lt;app&gt;/</c> with <c>service.json</c> (minnex.service/1).
    /// Only the single stable folder is read; version subfolders are ignored. A folder that does not follow
    /// the rules, a link, or a missing command is left out, and the log says why.
    /// </summary>
    public static IReadOnlyList<ServiceCopy> InstalledCopies(string services, string app, Action<string>? log = null)
    {
        var root = Path.Combine(services, app);
        if (!Directory.Exists(root)
            && !File.Exists(root)
            && new DirectoryInfo(root).LinkTarget is null
            && new FileInfo(root).LinkTarget is null)
        {
            return [];
        }

        return ReadCopy(app, expectedVersion: null, root, "services", log) is { } copy ? [copy] : [];
    }

    static ServiceCopy? ReadCopy(string app, string? expectedVersion, string folder, string source, Action<string>? log = null)
    {
        void Skip(string why) => log?.Invoke($"The services folder {folder} is left out: {why}");
        var info = new DirectoryInfo(folder);
        if (info.LinkTarget is not null) { Skip("it is a link."); return null; }
        if (!info.Exists) { Skip("it is not a folder."); return null; }
        var manifestPath = Path.Combine(folder, "service.json");
        var manifestInfo = new FileInfo(manifestPath);
        if (manifestInfo.LinkTarget is not null) { Skip("service.json is a link."); return null; }
        JsonElement manifest;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            manifest = doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Skip($"service.json cannot be read ({e.Message}).");
            return null;
        }
        if (manifest.ValueKind != JsonValueKind.Object) { Skip("service.json must be a JSON object."); return null; }
        string? Str(string field) => manifest.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Str("format") != ServiceManifestFormat) { Skip($"service.json is not {ServiceManifestFormat}."); return null; }
        var manifestApp = Str("app");
        var manifestVersion = Str("version");
        string version;
        if (expectedVersion is not null)
        {
            if (manifestApp != app || manifestVersion != expectedVersion)
            {
                Skip($"service.json names {manifestApp} {manifestVersion}, not {app} {expectedVersion}.");
                return null;
            }
            version = expectedVersion;
        }
        else
        {
            if (manifestApp != app)
            {
                Skip($"service.json names {manifestApp}, not {app}.");
                return null;
            }
            if (manifestVersion is null || !IsVersion(manifestVersion))
            {
                Skip($"service.json version {manifestVersion ?? "(missing)"} is not a semantic version.");
                return null;
            }
            version = manifestVersion;
        }
        var args = new List<string>();
        if (manifest.TryGetProperty("args", out var a))
        {
            if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) { Skip("args must be strings."); return null; }
            args.AddRange(a.EnumerateArray().Select(x => x.GetString()!));
        }
        if (Str("command") is not { Length: > 0 } relative || Path.IsPathRooted(relative)) { Skip("service.json needs command, a path inside the folder."); return null; }
        var fullFolder = Path.GetFullPath(folder);
        var command = Path.GetFullPath(Path.Combine(fullFolder, relative));
        var inside = Path.GetRelativePath(fullFolder, command);
        if (inside == "."
            || inside == ".."
            || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || inside.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(inside))
        {
            Skip("the command is not inside the service folder.");
            return null;
        }
        if (HasLinkSegmentInside(fullFolder, command)) { Skip("the command path traverses a link."); return null; }
        var file = new FileInfo(command);
        if (!file.Exists) { Skip($"the command {relative} is missing."); return null; }
        if (file.LinkTarget is not null) { Skip("the command is a link."); return null; }
        return new ServiceCopy(app, version, command, args, source);
    }

    static bool HasLinkSegmentInside(string fullFolder, string command)
    {
        var relative = Path.GetRelativePath(fullFolder, command);
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = fullFolder;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            var dir = new DirectoryInfo(current);
            if (!dir.Exists || dir.LinkTarget is not null) return true;
        }
        return false;
    }

    /// <summary>The newest copy: the highest version; of equal versions, a copy in the services folder first, then the record's.</summary>
    public static ServiceCopy? NewestCopy(IEnumerable<ServiceCopy> copies)
    {
        static int Rank(string source) => source switch { "services" => 0, "given" => 1, _ => 2 };
        return copies.OrderByDescending(c => c, Comparer<ServiceCopy>.Create((a, b) => CompareVersions(a.Version, b.Version)))
            .ThenBy(c => Rank(c.Source)).FirstOrDefault();
    }

    static readonly HashSet<string> BareRuntimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "dotnet", "python", "python3", "pwsh", "powershell", "cmd", "sh", "bash",
    };

    static bool IsBareRuntimeExecutable(string executable)
    {
        var slash = executable.LastIndexOfAny(['/', '\\']);
        var baseName = slash >= 0 ? executable[(slash + 1)..] : executable;
        if (string.IsNullOrEmpty(baseName)) return false;
        var stem = baseName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? baseName[..^4] : baseName;
        return BareRuntimes.Contains(stem);
    }

    /// <summary>
    /// Resolves a launchable <see cref="ServiceCopy"/> from an app record. Uses a sibling <c>service.json</c>
    /// (<c>minnex.service/1</c>) next to <see cref="AppRecord.Executable"/> when present and valid for the same
    /// <c>app</c>, <c>version</c>, and <c>command</c>; otherwise falls back to <see cref="AppRecord.Args"/> when
    /// provided. Returns <c>null</c> for bare runtime interpreters without arguments so the launcher never starts
    /// an interactive runtime REPL.
    /// </summary>
    public static ServiceCopy? RecordCopy(AppRecord? record)
    {
        if (record is null || !IsVersion(record.Version) || string.IsNullOrWhiteSpace(record.Executable) || !Path.IsPathFullyQualified(record.Executable))
        {
            return null;
        }

        FileInfo file;
        try
        {
            file = new FileInfo(record.Executable);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!file.Exists || file.LinkTarget is not null) return null;
        var folder = Path.GetDirectoryName(record.Executable);
        if (string.IsNullOrEmpty(folder)) return null;

        var manifestInfo = new FileInfo(Path.Combine(folder, "service.json"));
        if (manifestInfo.LinkTarget is not null) return null;
        if (manifestInfo.Exists)
        {
            var copy = ReadCopy(record.App, record.Version, folder, "record");
            var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (copy is null || !comparer.Equals(Path.GetFullPath(copy.Command), Path.GetFullPath(record.Executable)))
            {
                return null;
            }
            if (copy.Args.Count == 0 && IsBareRuntimeExecutable(record.Executable)) return null;
            return copy;
        }

        if (record.Args is { Count: > 0 })
        {
            if (record.Args.Any(a => a is null)) return null;
            return new ServiceCopy(record.App, record.Version, record.Executable, record.Args.ToArray(), "record");
        }

        if (IsBareRuntimeExecutable(record.Executable)) return null;
        return new ServiceCopy(record.App, record.Version, record.Executable, [], "record");
    }

    // ---------- the launch lock ----------

    sealed record LockInfo(int Pid, string Hostname, string StartedAt);

    /// <summary>
    /// Holds <c>&lt;state&gt;/launch.lock</c> while <paramref name="action"/> runs, so that two launchers never start or drain
    /// at the same time. The same file and rules as the TypeScript launcher: created exclusively with
    /// <c>{ pid, hostname, startedAt }</c>; a lock whose process is gone, or older than a minute, is taken over.
    /// </summary>
    public static async Task<T> WithLaunchLockAsync<T>(string state, TimeSpan timeout, Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        // 0700 as Node makes it (node-api.md, Transport), because the launcher may be the first to create it.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(state);
        else Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Combine(state, LaunchLockFile);
        var info = new LockInfo(Environment.ProcessId, Environment.MachineName, DateTime.UtcNow.ToString("O"));
        var json = JsonSerializer.Serialize(info, NodeClientJson.Options) + "\n";
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(file, create))
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(json));
                break;
            }
            catch (IOException) when (File.Exists(file)) { }
            if (IsStale(file))
            {
                var aside = $"{file}.stale-{Environment.ProcessId}-{Guid.NewGuid():N}";
                try
                {
                    File.Move(file, aside);
                    File.Delete(aside);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                continue;
            }
            if (DateTime.UtcNow >= until) throw new NodeApiException(503, "unavailable", $"Another launcher holds {file}.", hint: "Try again in a moment.");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                var current = JsonSerializer.Deserialize<LockInfo>(File.ReadAllText(file), NodeClientJson.Options);
                if (current == info) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
    }

    static bool IsStale(string file)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > StaleLock) return true;
            var holder = JsonSerializer.Deserialize<LockInfo>(File.ReadAllText(file), NodeClientJson.Options);
            return holder is not null && string.Equals(holder.Hostname, Environment.MachineName, StringComparison.OrdinalIgnoreCase) && !MinnexStorage.ProcessCanHaveWritten(holder.Pid, holder.StartedAt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    // ---------- ensure ----------

    /// <summary>
    /// Makes sure that the newest installed copy of a service runs and returns its endpoint. A copy that runs and is not
    /// older than the newest installed copy is used. Otherwise, under the launch lock, an older copy that runs is asked to
    /// drain (<c>POST /v1/drain</c>), and the newest copy is started detached; the launcher waits until its record names
    /// a process that answers GET /health, at most <see cref="LauncherOptions.StartTimeout"/> (10 s).
    /// </summary>
    public static async Task<Launch> EnsureServiceAsync(string app, LauncherOptions options, CancellationToken cancellationToken = default)
    {
        var folders = MinnexFolders.For(app);
        var apps = options.Apps ?? folders.Apps;
        var state = options.State ?? folders.State;
        var services = options.Services ?? folders.Services;
        var log = options.Log ?? (_ => { });

        async Task<(Probe Found, ServiceCopy? Newest)> Decide()
        {
            var found = await ProbeAsync(apps, app, cancellationToken: cancellationToken).ConfigureAwait(false);
            var copies = InstalledCopies(services, app, log).Concat(options.Copies).ToList();
            if (RecordCopy(found.Record) is { } fromRecord) copies.Add(fromRecord);
            return (found, NewestCopy(copies));
        }

        var first = await Decide().ConfigureAwait(false);
        if (first.Found.State == "running" && (first.Newest is null || CompareVersions(first.Found.Version!, first.Newest.Version) >= 0))
            return new Launch(app, "found", first.Found.Record!, first.Found.Endpoint!);

        return await WithLaunchLockAsync(state, options.LockTimeout, async () =>
        {
            var (found, newest) = await Decide().ConfigureAwait(false);
            int? drainedPid = null;
            string? drainedVersion = null;
            if (found.State == "running")
            {
                if (newest is null || CompareVersions(found.Version!, newest.Version) >= 0)
                    return new Launch(app, "found", found.Record!, found.Endpoint!);
                log($"{app} {found.Version} runs, and {newest.Version} is installed: the older copy drains.");
                using var http = NodeApi.CreateHttp(found.Endpoint!, TimeSpan.FromSeconds(5));
                using var answer = await http.PostAsync(options.DrainPath, null, cancellationToken).ConfigureAwait(false);
                if ((int)answer.StatusCode != 202)
                    throw new NodeApiException(503, "unavailable", $"{app} {found.Version} did not drain: POST {options.DrainPath} answered {(int)answer.StatusCode}.");
                drainedPid = found.Record!.Running!.Pid;
                drainedVersion = found.Version;
            }
            else if (found.State == "unresponsive")
            {
                throw new NodeApiException(503, "unavailable", $"{app} runs (process {found.Record!.Running!.Pid}) but does not answer: {found.Reason}", hint: "Wait a moment and try again.");
            }
            if (newest is null)
                throw new NodeApiException(503, "unavailable", $"{app} is not installed: no copy in {Path.Combine(services, app)} and no app record with a program.", hint: "Install a Minnex app that carries it.");
            var (record, endpoint) = await StartAsync(app, newest, apps, state, options.StartTimeout, drainedPid, log, cancellationToken).ConfigureAwait(false);
            return new Launch(app, drainedPid is null ? "started" : "took-over", record, endpoint, newest, drainedPid, drainedVersion);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The file in the state folder that takes the standard output and error of the last start (macOS and Linux).</summary>
    public const string StartOutputFile = "start.log";

    static async Task<(AppRecord, NodeEndpoint)> StartAsync(string app, ServiceCopy copy, string apps, string state, TimeSpan timeout, int? olderPid, Action<string> log, CancellationToken ct)
    {
        log($"Starting {app} {copy.Version}: {copy.Command}");
        var started = Started.Start(copy, state);
        try
        {
            var until = DateTime.UtcNow + timeout;
            var last = "";
            while (DateTime.UtcNow < until)
            {
                var left = until - DateTime.UtcNow;
                var found = await ProbeAsync(apps, app, left < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : left > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : left, ct).ConfigureAwait(false);
                if (found.State == "running" && found.Record!.Running!.Pid != olderPid && CompareVersions(found.Version!, copy.Version) >= 0)
                    return (found.Record, found.Endpoint!);
                last = found.State == "running" ? $"{found.Version} answers" : found.Reason ?? found.State;
                // Exit code 0 at the start means that another copy runs (a second start exits 0); the probe finds it.
                if (started.ExitedWith() is { } code && code != 0)
                    throw new NodeApiException(503, "unavailable", $"{app} {copy.Version} stopped at its start with exit code {code}.{started.OutputTail()}", hint: started.OutputHint());
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            throw new NodeApiException(503, "unavailable", $"{app} {copy.Version} did not answer within {timeout.TotalSeconds:0} s ({last}).");
        }
        finally
        {
            started.Release();
        }
    }

    /// <summary>
    /// A detached start. On Windows through the shell, so the service inherits no handle of this process (a pipe that a
    /// caller reads would otherwise stay open while the service runs) and gets no window. On macOS and Linux with
    /// <c>posix_spawn</c> in a new session (<see cref="DetachedProcess"/>): it leaves this process's group and terminal and
    /// holds none of its streams, and the launcher still sees an early exit. It inherits the environment of this process.
    /// On macOS and Linux its standard output and error go to <c>&lt;state&gt;/start.log</c> (0600, emptied at each start),
    /// so the reason of a start that fails reaches the caller.
    /// </summary>
    sealed class Started
    {
        Process? _windows;
        DetachedProcess? _unix;
        string? _output;
        string _command = "";

        public static Started Start(ServiceCopy copy, string state)
        {
            var folder = Path.GetDirectoryName(copy.Command)!;
            if (!OperatingSystem.IsWindows())
            {
                var output = OutputFile(state);
                try
                {
                    return new Started { _unix = DetachedProcess.Start(copy.Command, copy.Args, folder, output), _output = output, _command = copy.Command };
                }
                catch (Exception e) when (e is IOException or EntryPointNotFoundException or DllNotFoundException)
                {
                    throw new NodeApiException(503, "unavailable", $"{copy.App} {copy.Version} could not start: {e.Message}");
                }
            }
            var info = new ProcessStartInfo(copy.Command) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = folder };
            foreach (var arg in copy.Args) info.ArgumentList.Add(arg);
            return new Started { _windows = Process.Start(info) ?? throw new NodeApiException(503, "unavailable", $"{copy.App} {copy.Version} could not start."), _command = copy.Command };
        }

        /// <summary>
        /// A new, empty <c>start.log</c> (0600) in the state folder, or null when it cannot be made. It is a new file that
        /// replaces the old one by a rename, not the old file emptied: an older copy that still runs (and drains) keeps
        /// writing to its own file, so its lines never mix with the output of this start.
        /// </summary>
        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        static string? OutputFile(string state)
        {
            var file = Path.Combine(state, StartOutputFile);
            var fresh = $"{file}.{Environment.ProcessId}-{Guid.NewGuid():N}";
            try
            {
                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
                using (new FileStream(fresh, create)) { }
                // rename(2) replaces a link at the target name itself and never follows it.
                File.Move(fresh, file, overwrite: true);
                return file;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The last lines of the start output (at most 8 lines of the last 4 KB), as " Its output: ...", or "".</summary>
        public string OutputTail()
        {
            if (_output is null) return "";
            try
            {
                using var stream = new FileStream(_output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var start = Math.Max(0, stream.Length - 4096);
                stream.Seek(start, SeekOrigin.Begin);
                var text = new StreamReader(stream, System.Text.Encoding.UTF8).ReadToEnd();
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).TakeLast(8).ToArray();
                return lines.Length == 0 ? "" : $" Its output: {string.Join(" | ", lines)}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }

        public string OutputHint() => _output is not null
            ? $"Its whole output is in {_output}."
            : $"Start {_command} in a terminal to see why.";

        /// <summary>The exit code when the process has ended, else null.</summary>
        public int? ExitedWith()
        {
            // An unknown code (the runtime collected the status first) counts as 0: the probe decides.
            if (_unix is { } u) return u.HasExited ? u.ExitCode ?? 0 : null;
            return _windows!.HasExited ? _windows.ExitCode : null;
        }

        public void Release()
        {
            _unix?.ReapInBackground();
            _windows?.Dispose();
        }
    }
}
