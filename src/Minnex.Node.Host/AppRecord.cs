using System.Text.Json;
using System.Text.Json.Serialization;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host;

/// <summary>The app record <c>&lt;apps&gt;/node.json</c> (minnex.app/1, surfaces contract).</summary>
public sealed record AppRecord(
    string Format,
    string App,
    string Name,
    string Kind,
    string Version,
    string Executable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] AppRecordRunning? Running)
{
    public const string FormatId = "minnex.app/1";
}

public sealed record AppRecordRunning(int Pid, DateTime StartedAt, string? Url = null, string? TokenFile = null, string? Socket = null);

/// <summary>
/// Writes the app record. Every write is a full replace through a temporary file in the same folder.
/// On Windows the replace fails while a reader has the record open without delete sharing (as
/// <c>File.ReadAllText</c> does), so the writer tries again for <see cref="RetryFor"/>.
/// </summary>
public sealed class AppRecordWriter(string appsDir, string version, string executable)
{
    public static readonly TimeSpan DefaultRetryFor = TimeSpan.FromSeconds(2);

    public TimeSpan RetryFor { get; init; } = DefaultRetryFor;

    public string RecordPath { get; } = Path.Combine(appsDir, $"{NodePaths.AppId}.json");

    public AppRecord Record(AppRecordRunning? running) =>
        new(AppRecord.FormatId, NodePaths.AppId, "Minnex Node", "service", version, executable, running);

    public void WriteRunning(NodeEndpoint endpoint, DateTime startedAt) =>
        Write(Record(new AppRecordRunning(Environment.ProcessId, startedAt, endpoint.Url, endpoint.TokenFile, endpoint.Socket)));

    public void WriteStopped() => Write(Record(null));

    void Write(AppRecord record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
        var temp = $"{RecordPath}.{Environment.ProcessId}.tmp";
        WritePrivate(temp, JsonSerializer.Serialize(record, NodeJson.Indented) + "\n");
        var until = DateTime.UtcNow + RetryFor;
        var wait = TimeSpan.FromMilliseconds(20);
        try
        {
            while (true)
            {
                try
                {
                    File.Move(temp, RecordPath, overwrite: true);
                    return;
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && DateTime.UtcNow + wait < until)
                {
                    Thread.Sleep(wait);
                    wait = TimeSpan.FromMilliseconds(Math.Min(wait.TotalMilliseconds * 2, 250));
                }
            }
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Ensures <paramref name="directory"/> exists with owner-only permissions: mode <c>0700</c> on POSIX,
    /// or a protected current-user-only ACL on Windows.
    /// </summary>
    internal static void EnsurePrivateDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(directory))
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var user = identity.User ?? throw new InvalidOperationException("The current account has no SID.");
                var security = new System.Security.AccessControl.DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.SetOwner(user);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    user,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                FileSystemAclExtensions.CreateDirectory(security, directory);
            }
        }
        else
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(directory))
                Directory.CreateDirectory(directory, dirMode);
            try { File.SetUnixFileMode(directory, dirMode); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Writes a new file that only the current account can read (node-api.md, Transport): on Windows an access
    /// list with one allow entry for the account and nothing inherited, elsewhere mode 0600 inside a 0700 directory.
    /// Flushes data to disk (<c>fsync</c>) before closing so an atomic rename over the target is crash-safe.
    /// </summary>
    internal static void WritePrivate(string path, string text)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
            EnsurePrivateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("The current account has no SID.");
            var security = new System.Security.AccessControl.FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(user);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                user, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            // A leftover file of the same name (from a process with the same id that stopped mid-write) would keep
            // its own access list under FileMode.Create, so it is removed and the file is made new.
            if (File.Exists(path)) File.Delete(path);
            using var file = new FileInfo(path).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.None, security);
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        else
        {
            if (File.Exists(path)) File.Delete(path);
            using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
    }
}

/// <summary>Reads app records from the shared Apps folder.</summary>
public static class AppRecordReader
{
    /// <summary>The <c>running.pid</c> of the record, or null when the record is missing, stopped, or unreadable.</summary>
    public static int? RunningPid(string recordPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(recordPath));
            return doc.RootElement.TryGetProperty("running", out var running)
                && running.ValueKind == JsonValueKind.Object
                && running.TryGetProperty("pid", out var pid)
                && pid.TryGetInt32(out var value) ? value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists locally installed user app ids discovered in <paramref name="appsDir"/> (<c>minnex.app/1</c>
    /// records with <c>kind == "app"</c>, excluding services such as <c>node</c> and <c>user</c>).
    /// Corrupt, partial, or unreadable records are skipped cleanly.
    /// </summary>
    public static IReadOnlyList<string> InstalledApps(string? appsDir)
    {
        if (string.IsNullOrWhiteSpace(appsDir) || !Directory.Exists(appsDir))
            return [];

        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(appsDir, "*.json"))
            {
                var appId = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(appId)
                    || string.Equals(appId, NodePaths.AppId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(appId, "user", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var record = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(appId, appsDir);
                    if (record is not null && string.Equals(record.Kind, "app", StringComparison.Ordinal))
                        installed.Add(record.App);
                }
                catch (Exception e) when (e is Tjalve.Minnex.Storage.Surfaces.SurfaceException or IOException or UnauthorizedAccessException)
                {
                    // Ignore invalid, temporary, or locked app records.
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return installed.Order(StringComparer.Ordinal).ToArray();
    }
}
