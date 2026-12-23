using System.Text;

namespace Minnex.Node.Host;

/// <summary>
/// One Node for each user: an exclusive lock on <c>node.lock</c> in the <c>state</c> folder.
/// The OS releases it when the process ends, also after a crash. A test Node with <c>--socket</c>
/// takes a lock of its own (<see cref="NodePaths.InstanceFile"/>), so it does not meet the Node of the user;
/// the file of a test Node goes when the lock is released, and the files of test Nodes that were killed go at
/// the next start (<see cref="RemoveAbandoned"/>).
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    public const string FileName = "node.lock";

    readonly FileStream _file;

    SingleInstanceLock(FileStream file) => _file = file;

    /// <summary>The lock, or null when another Node of this user holds it.</summary>
    public static SingleInstanceLock? TryAcquire(string stateDir, string? socket = null)
    {
        FileStream file;
        try
        {
            var options = string.IsNullOrEmpty(socket) ? FileOptions.None : FileOptions.DeleteOnClose;
            file = new FileStream(Path.Combine(stateDir, NodePaths.InstanceFile(FileName, socket)), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, options);
        }
        catch (IOException)
        {
            return null;
        }
        RemoveAbandoned(stateDir);
        file.SetLength(0);
        file.Write(Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n"));
        file.Flush();
        return new SingleInstanceLock(file);
    }

    /// <summary>
    /// Removes the lock and token files of test Nodes that are gone: <c>node-&lt;12 hex&gt;.lock</c> that no process
    /// holds, and the <c>token-…-&lt;12 hex&gt;</c> files of the same hash. A Node that was killed cannot remove them.
    /// The lock of the Node of the user (<see cref="FileName"/>) is never touched.
    /// </summary>
    public static void RemoveAbandoned(string stateDir)
    {
        if (!Directory.Exists(stateDir)) return;
        foreach (var path in Directory.EnumerateFiles(stateDir, "node-*.lock"))
        {
            var hash = Path.GetFileNameWithoutExtension(path)["node-".Length..];
            if (hash.Length != 12 || !hash.All(char.IsAsciiHexDigitLower)) continue;
            try
            {
                // Held by a live test Node: the open fails and the file stays.
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var token in Directory.EnumerateFiles(stateDir, $"token-*{hash}"))
            {
                try { File.Delete(token); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    public void Dispose() => _file.Dispose();
}
