using System.Diagnostics;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Transports;

/// <summary>
/// The files of an endpoint in the <c>state</c> folder (the Unix socket, the loopback token). Each start has its own
/// name, <c>&lt;prefix&gt;-&lt;pid&gt;-&lt;8 hex&gt;</c>, so a draining Node keeps its endpoint while the newer copy
/// listens beside it, and a Node removes only its own file when it stops (node-api.md, Drain).
/// </summary>
public static class EndpointFiles
{
    /// <summary>A new name for this start: <c>&lt;prefix&gt;-&lt;pid&gt;-&lt;8 hex&gt;&lt;extension&gt;</c>.</summary>
    public static string NewName(string prefix, string extension = "") =>
        $"{prefix}-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}{extension}";

    /// <summary>
    /// Removes the files <c>&lt;prefix&gt;-&lt;pid&gt;-…&lt;extension&gt;</c> in <paramref name="folder"/> whose process is
    /// gone: a Node that crashed left them. The file of a live process stays, because it may be a draining Node.
    /// </summary>
    public static void RemoveStale(string folder, string prefix, string extension = "")
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, $"{prefix}-*{extension}"))
        {
            var name = Path.GetFileName(file);
            var rest = name[(prefix.Length + 1)..];
            var dash = rest.IndexOf('-');
            if (dash <= 0 || !int.TryParse(rest[..dash], out var pid)) continue;
            if (pid == Environment.ProcessId || Alive(pid)) continue;
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        // It runs, but this account may not open it (another account's process with that pid): not this Node's file to remove.
        catch (System.ComponentModel.Win32Exception) { return true; }
        catch (InvalidOperationException) { return false; }
    }
}
