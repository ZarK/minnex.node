using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Packs;

/// <summary>
/// The <c>.lock</c> of the pack store (packs contract, Store layout): only one program changes the store at a time.
/// The holder makes the file with an exclusive create and writes its process id and start time in it. A lock whose
/// process is gone, whose process id now belongs to another process, or that was made before the last boot is stale;
/// it is taken over by a rename to a unique name first, so that two programs never both take it.
/// </summary>
public sealed class StoreLock : IDisposable
{
    public const string FileName = ".lock";

    readonly string _path;
    bool _released;

    StoreLock(string path) => _path = path;

    public sealed record Holder(int Pid, DateTime StartedAt, string Hostname, string Program);

    /// <summary>Takes the lock of the store in <paramref name="root"/>, waiting up to <paramref name="wait"/>.</summary>
    public static StoreLock Acquire(string root, TimeSpan wait, string program = "minnex-node", Action<string>? markPacksFolder = null)
    {
        if (markPacksFolder is not null) markPacksFolder(root);
        else MinnexStorage.MarkPacksFolder(root);
        var path = Path.Combine(root, FileName);
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            if (TryCreate(path, program)) return new StoreLock(path);
            var holder = Read(path);
            if (holder is null || IsStale(holder, path))
            {
                TakeOver(path, holder);
                continue;
            }
            if (DateTime.UtcNow >= until)
            {
                throw new PackException(409, "store_busy",
                    $"Another program changes the pack store now: {holder.Program} (process {holder.Pid}). Try again when it is done.");
            }
            Thread.Sleep(100);
        }
    }

    static bool TryCreate(string path, string program)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        using (stream)
        {
            using var self = Process.GetCurrentProcess();
            var holder = new Holder(Environment.ProcessId, self.StartTime.ToUniversalTime(), Environment.MachineName, program);
            JsonSerializer.Serialize(stream, holder, NodeJson.Options);
        }
        return true;
    }

    static Holder? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Holder>(File.ReadAllText(path), NodeJson.Options);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            // A lock file that a crash left half written is stale, unless it is new: its writer may be writing it now.
            return File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(5)
                ? new Holder(0, DateTime.UtcNow, Environment.MachineName, "a program")
                : null;
        }
        catch (IOException)
        {
            return new Holder(0, DateTime.UtcNow, Environment.MachineName, "a program");
        }
    }

    static bool IsStale(Holder holder, string path)
    {
        if (holder.Pid == 0) return false;
        if (!string.Equals(holder.Hostname, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (File.GetLastWriteTimeUtc(path) < boot) return true;
        try
        {
            using var process = Process.GetProcessById(holder.Pid);
            // The same process id with another start time is another process.
            return Math.Abs((process.StartTime.ToUniversalTime() - holder.StartedAt).TotalSeconds) > 2;
        }
        catch (ArgumentException)
        {
            return true; // the process is gone
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (Win32Exception)
        {
            // The process id now belongs to a process of another user or of the system (Access is denied). A Minnex
            // program runs as this user, so its start time can always be read: this is not the holder.
            return true;
        }
        catch (NotSupportedException)
        {
            return true;
        }
    }

    static void TakeOver(string path, Holder? stale)
    {
        var aside = $"{path}.stale-{Guid.NewGuid():N}";
        try
        {
            File.Move(path, aside);
        }
        catch (FileNotFoundException)
        {
            return; // another program took it over first
        }
        catch (IOException)
        {
            return;
        }
        // Another program may have taken the stale lock over and made a fresh one between the read and the rename.
        // Then the renamed file is that fresh lock: put it back.
        if (stale is not null && Read(aside) is { } moved && moved != stale)
        {
            try { File.Move(aside, path); } catch (IOException) { }
            return;
        }
        try { File.Delete(aside); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_released) return;
        _released = true;
        try { File.Delete(_path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
