using System.Diagnostics;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;

namespace Minnex.Storage.Tests;

/// <summary>
/// The lock of a data folder names the process that holds it. A killed instance leaves its lock, and the system can give its
/// number to another program: that lock is taken over, while the lock of a live instance is kept.
/// </summary>
[Collection("AppLock")]
public sealed class AppLockHolderTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("mxl-").FullName;
    readonly Func<int, (string Name, DateTimeOffset? Started)?> system = MinnexStorage.ReadProcess;

    string State => Path.Combine(root, "state");

    string Data => Path.Combine(root, "Photos");

    public void Dispose()
    {
        MinnexStorage.ReadProcess = system;
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    string WriteLock(int pid, DateTimeOffset startedAt)
    {
        var file = MinnexStorage.AppLockPath("photos", Data, State);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JsonObject
        {
            ["app"] = "photos",
            ["data"] = Path.GetFullPath(Data),
            ["pid"] = pid,
            ["hostname"] = System.Net.Dns.GetHostName(),
            ["startedAt"] = startedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        }.ToJsonString() + "\n");
        return file;
    }

    static Process OtherProgram() => Process.Start(new ProcessStartInfo
    {
        FileName = OperatingSystem.IsWindows() ? "ping" : "sleep",
        Arguments = OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
    })!;

    [Fact]
    public void A_lock_of_a_process_that_is_gone_is_taken_over()
    {
        using var gone = OtherProgram();
        var pid = gone.Id;
        gone.Kill();
        gone.WaitForExit();
        WriteLock(pid, DateTimeOffset.UtcNow);
        using var taken = MinnexStorage.AcquireAppLock("photos", Data, State);
        Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(taken.Path)!.Pid);
    }

    [Fact]
    public void A_lock_whose_number_is_another_live_program_is_taken_over_and_kept_aside()
    {
        using var other = OtherProgram();
        try
        {
            var file = WriteLock(other.Id, DateTimeOffset.UtcNow);
            using var taken = MinnexStorage.AcquireAppLock("photos", Data, State);
            Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(file)!.Pid);
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.stale-*"), f => MinnexStorage.ReadLock(f)?.Pid == other.Id);
        }
        finally
        {
            other.Kill();
            other.WaitForExit();
        }
    }

    [Fact]
    public void A_lock_of_a_live_instance_that_started_when_it_says_is_kept()
    {
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!;
        var started = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(20);
        MinnexStorage.ReadProcess = _ => (own, started);
        var file = WriteLock(int.MaxValue - 11, started + TimeSpan.FromSeconds(3));
        // The computer started before the instance did, however long it has been up.
        var ex = Assert.Throws<AppLockedException>(() => MinnexStorage.AcquireAppLock("photos", Data, State, bootTime: started - TimeSpan.FromHours(1)));
        Assert.Equal(int.MaxValue - 11, ex.Holder!.Pid);
        Assert.Equal(int.MaxValue - 11, MinnexStorage.ReadLock(file)!.Pid);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.stale-*"));
    }

    [Fact]
    public void A_lock_whose_number_went_to_the_same_program_started_later_is_taken_over()
    {
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!;
        var started = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(20);
        MinnexStorage.ReadProcess = _ => (own, started);
        // The lock was written a day before the program that now has the number started.
        WriteLock(int.MaxValue - 12, started - TimeSpan.FromHours(24));
        using var taken = MinnexStorage.AcquireAppLock("photos", Data, State);
        Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(taken.Path)!.Pid);
    }

    [Fact]
    public void A_lock_another_start_took_meanwhile_is_put_back_not_taken()
    {
        using var other = OtherProgram();
        try
        {
            var file = WriteLock(other.Id, DateTimeOffset.UtcNow);
            var judged = MinnexStorage.ReadLock(file)!;

            // Between the judgement and the move another start took the lock over and wrote its own.
            File.Delete(file);
            using var second = MinnexStorage.AcquireAppLock("photos", Data, State);
            var (retry, holder) = MinnexStorage.ClaimStaleLock(file, judged);

            Assert.False(retry);
            Assert.Equal(Environment.ProcessId, holder!.Pid);
            Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(file)!.Pid);
        }
        finally
        {
            other.Kill();
            other.WaitForExit();
        }
    }

    [Fact]
    public void A_lock_whose_number_is_this_process_but_was_written_long_before_it_started_is_taken_over()
    {
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!;
        var started = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(20);
        MinnexStorage.ReadProcess = pid => (own, started);
        WriteLock(Environment.ProcessId, started - TimeSpan.FromHours(24));
        using var taken = MinnexStorage.AcquireAppLock("photos", Data, State);
        Assert.True(MinnexStorage.ReadLock(taken.Path)!.StartedAt.CompareTo(started.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)) > 0);
    }

    [Fact]
    public void A_lock_whose_process_keeps_its_start_time_back_is_not_the_instance_that_took_it()
    {
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!;
        MinnexStorage.ReadProcess = _ => (own, null);
        WriteLock(int.MaxValue - 13, DateTimeOffset.UtcNow);
        using var taken = MinnexStorage.AcquireAppLock("photos", Data, State);
        Assert.Equal(Environment.ProcessId, MinnexStorage.ReadLock(taken.Path)!.Pid);
    }

    [Fact]
    public void A_lock_an_instance_took_long_after_it_started_is_kept()
    {
        var own = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!;
        var started = DateTimeOffset.UtcNow - TimeSpan.FromHours(3);
        MinnexStorage.ReadProcess = _ => (own, started);
        WriteLock(int.MaxValue - 14, started + TimeSpan.FromHours(2));
        // The computer started before the instance did, so the lock is not from before the last boot.
        Assert.Throws<AppLockedException>(() => MinnexStorage.AcquireAppLock("photos", Data, State, bootTime: started - TimeSpan.FromHours(1)));
    }
}
