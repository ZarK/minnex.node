using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

/// <summary>Tests that change process environment variables run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentCollection
{
    public const string Name = "environment";
}

[Collection(EnvironmentCollection.Name)]
public class OnlyListenerTests
{
    // A Kestrel endpoint from configuration would open TCP beside the pipe, with no token and no checks.
    static async Task AssertOneAddress(Func<NodePaths, INodeTransport> transport)
    {
        Environment.SetEnvironmentVariable("Kestrel__Endpoints__Extra__Url", "http://127.0.0.1:0");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://127.0.0.1:0");
        try
        {
            await using var node = await TestNode.Start(transport);
            Assert.Single(node.Addresses);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Kestrel__Endpoints__Extra__Url", null);
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
        }
    }

    [WindowsFact]
    public Task Pipe_is_the_only_listener() =>
        AssertOneAddress(_ => OperatingSystem.IsWindows()
            ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
            : throw new PlatformNotSupportedException());

    [Fact]
    public Task Unix_socket_is_the_only_listener() =>
        AssertOneAddress(paths => new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State)));

    [Fact]
    public Task Loopback_is_the_only_listener() =>
        AssertOneAddress(paths => new LoopbackTokenTransport(paths.State));
}

public class AppRecordRetryTests
{
    static readonly NodeEndpoint Endpoint = new(Socket: @"\\.\pipe\x");

    /// <summary>Opens the record as File.ReadAllText does: read sharing only, so a replace fails on Windows.</summary>
    static FileStream Hold(NodePaths paths)
    {
        var path = TestNode.RecordPath(paths);
        if (!File.Exists(path)) File.WriteAllText(path, "{}");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    [WindowsFact]
    public async Task Record_is_written_when_a_reader_closes_it_during_start()
    {
        FileStream? held = null;
        await using var node = await TestNode.StartOnPipe(before: paths =>
        {
            held = Hold(paths);
            var reader = held;
            _ = Task.Delay(300).ContinueWith(_ => reader.Dispose());
        });

        var running = JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running");
        Assert.Equal(JsonValueKind.Object, running.ValueKind);
        Assert.False(node.App.Services.GetRequiredService<NodeHost.NodeRun>().Failed);
        Assert.False(node.App.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [WindowsFact]
    public async Task Node_stops_and_fails_when_the_record_cannot_be_written_at_start()
    {
        FileStream? held = null;
        var node = await TestNode.StartOnPipe(before: paths => held = Hold(paths));
        try
        {
            Assert.True(node.App.Services.GetRequiredService<NodeHost.NodeRun>().Failed);
            Assert.True(node.App.Lifetime.ApplicationStopping.IsCancellationRequested);
        }
        finally
        {
            held!.Dispose();
            await node.DisposeAsync();
        }
    }

    [WindowsFact]
    public async Task Transport_cleans_up_when_the_record_cannot_be_written_at_stop()
    {
        var node = await TestNode.Start(paths => new LoopbackTokenTransport(paths.State));
        var tokenFile = ((LoopbackTokenTransport)node.Transport).TokenFile;
        using (Hold(node.Paths))
            await node.App.StopAsync();

        Assert.False(File.Exists(tokenFile));
        await node.DisposeAsync();
    }

    [WindowsFact]
    public void Writer_gives_up_after_the_retry_time_and_leaves_no_temporary_file()
    {
        var root = TestNode.NewRoot();
        var paths = TestNode.PathsIn(root);
        paths.EnsureCreated();
        var writer = new AppRecordWriter(paths.Apps, "1.0.0", "minnex-node") { RetryFor = TimeSpan.FromMilliseconds(200) };

        using (Hold(paths))
            Assert.ThrowsAny<Exception>(() => writer.WriteRunning(Endpoint, DateTime.UtcNow));

        Assert.Empty(Directory.GetFiles(paths.Apps, "*.tmp"));
        writer.WriteRunning(Endpoint, DateTime.UtcNow);
        Assert.Contains(@"\\\\.\\pipe\\x", File.ReadAllText(TestNode.RecordPath(paths)));
        Directory.Delete(root, true);
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_leftover_temporary_file_does_not_give_the_record_its_access_list()
    {
        var root = TestNode.NewRoot();
        var paths = TestNode.PathsIn(root);
        paths.EnsureCreated();
        var writer = new AppRecordWriter(paths.Apps, "1.0.0", "minnex-node");
        var leftover = $"{writer.RecordPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(leftover, "{}");
        var everyone = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null);
        var open = new FileInfo(leftover).GetAccessControl();
        open.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            everyone, System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(leftover).SetAccessControl(open);

        writer.WriteRunning(Endpoint, DateTime.UtcNow);

        var security = new FileInfo(writer.RecordPath).GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.Single(rules);
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.False(File.Exists(leftover));
        Directory.Delete(root, true);
    }
}

public class TestInstanceTests
{
    [Fact]
    public void The_Node_of_the_user_keeps_the_plain_names()
    {
        Assert.Equal("node.lock", NodePaths.InstanceFile("node.lock", null));
        Assert.Equal("token", NodePaths.InstanceFile("token", ""));
    }

    [Fact]
    public void A_socket_gives_names_of_its_own()
    {
        var a = NodePaths.InstanceFile("node.lock", "minnex-node-test-a");

        Assert.Matches("^node-[0-9a-f]{12}\\.lock$", a);
        Assert.Equal(a, NodePaths.InstanceFile("node.lock", "minnex-node-test-a"));
        Assert.NotEqual(a, NodePaths.InstanceFile("node.lock", "minnex-node-test-b"));
        Assert.Matches("^token-[0-9a-f]{12}$", NodePaths.InstanceFile("token", "minnex-node-test-a"));
    }

    [Fact]
    public void A_test_Node_and_the_Node_of_the_user_take_separate_locks_in_one_state_folder()
    {
        var root = TestNode.NewRoot();
        using (var user = SingleInstanceLock.TryAcquire(root))
        using (var test = SingleInstanceLock.TryAcquire(root, "minnex-node-test"))
        {
            Assert.NotNull(user);
            Assert.NotNull(test);
            Assert.Null(SingleInstanceLock.TryAcquire(root, "minnex-node-test"));
        }
        Directory.Delete(root, true);
    }

    [Fact]
    public void The_lock_file_of_a_test_Node_goes_with_its_lock()
    {
        var root = TestNode.NewRoot();
        var name = NodePaths.InstanceFile(SingleInstanceLock.FileName, "minnex-node-test");
        using (var test = SingleInstanceLock.TryAcquire(root, "minnex-node-test"))
        {
            Assert.NotNull(test);
            Assert.True(File.Exists(Path.Combine(root, name)));
        }
        Assert.False(File.Exists(Path.Combine(root, name)));
        Directory.Delete(root, true);
    }

    [Fact]
    public void The_files_of_test_Nodes_that_are_gone_are_removed_at_the_next_start_and_the_files_of_a_live_one_stay()
    {
        var root = TestNode.NewRoot();
        File.WriteAllText(Path.Combine(root, "node-0123456789ab.lock"), "99999");
        File.WriteAllText(Path.Combine(root, "token-0123456789ab"), "t");
        File.WriteAllText(Path.Combine(root, "token-31156-804390ff-0123456789ab"), "t");
        File.WriteAllText(Path.Combine(root, "token-31156-804390ff-aaaaaaaaaaaa"), "t");
        File.WriteAllText(Path.Combine(root, "notes.lock"), "x");
        var live = SingleInstanceLock.TryAcquire(root, "minnex-node-live");
        var liveLock = Path.Combine(root, NodePaths.InstanceFile(SingleInstanceLock.FileName, "minnex-node-live"));
        var other = SingleInstanceLock.TryAcquire(root, "minnex-node-other");
        other!.Dispose();

        var user = SingleInstanceLock.TryAcquire(root);

        Assert.False(File.Exists(Path.Combine(root, "node-0123456789ab.lock")));
        Assert.False(File.Exists(Path.Combine(root, "token-0123456789ab")));
        Assert.False(File.Exists(Path.Combine(root, "token-31156-804390ff-0123456789ab")));
        Assert.True(File.Exists(Path.Combine(root, "token-31156-804390ff-aaaaaaaaaaaa")));
        Assert.True(File.Exists(Path.Combine(root, "notes.lock")));
        Assert.True(File.Exists(liveLock));
        Assert.True(File.Exists(Path.Combine(root, SingleInstanceLock.FileName)));
        user!.Dispose();
        live!.Dispose();
        Directory.Delete(root, true);
    }

    [Fact]
    public void A_test_Node_on_loopback_has_its_own_token_file()
    {
        var root = TestNode.NewRoot();

        Assert.Matches(@"^token-\d+-[0-9a-f]{8}$", Path.GetFileName(new LoopbackTokenTransport(root).TokenFile));
        Assert.Matches(@"^token-\d+-[0-9a-f]{8}-[0-9a-f]{12}$", Path.GetFileName(new LoopbackTokenTransport(root, "minnex-node-test").TokenFile));
        Directory.Delete(root, true);
    }

    [Fact]
    public void A_drained_Node_removes_only_its_own_endpoint_files_and_a_new_start_removes_those_of_gone_processes()
    {
        var root = TestNode.NewRoot();
        // The draining Node and the newer copy each have their own token file and socket in the same state folder.
        var old = new LoopbackTokenTransport(root);
        var newer = new LoopbackTokenTransport(root);
        Assert.NotEqual(old.TokenFile, newer.TokenFile);
        old.Configure(WebApplication.CreateSlimBuilder());
        newer.Configure(WebApplication.CreateSlimBuilder());
        old.Stopped();
        Assert.False(File.Exists(old.TokenFile));
        Assert.Equal(newer.Token, File.ReadAllText(newer.TokenFile));

        var oldSocket = UnixSocketTransport.NewPath(root);
        var newSocket = UnixSocketTransport.NewPath(root);
        Assert.NotEqual(oldSocket, newSocket);
        File.WriteAllText(newSocket, "");
        new UnixSocketTransport(oldSocket).Stopped();
        Assert.True(File.Exists(newSocket));

        // Files of a process that is gone are stale; files of a live process stay (it may drain).
        var liveStart = new System.Diagnostics.ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "ping.exe" : "sleep",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (OperatingSystem.IsWindows())
        {
            liveStart.ArgumentList.Add("-n");
            liveStart.ArgumentList.Add("30");
            liveStart.ArgumentList.Add("127.0.0.1");
        }
        else
        {
            liveStart.ArgumentList.Add("30");
        }
        using var liveProcess = System.Diagnostics.Process.Start(liveStart)!;
        try
        {
            var live = liveProcess.Id;
            const int gone = (1 << 22) + 7;
            File.WriteAllText(Path.Combine(root, $"token-{gone}-0a0b0c0d"), "x");
            File.WriteAllText(Path.Combine(root, $"token-{live}-0a0b0c0d"), "x");
            File.WriteAllText(Path.Combine(root, $"node-{gone}-0a0b0c0d.sock"), "");
            File.WriteAllText(Path.Combine(root, $"node-{live}-0a0b0c0d.sock"), "");
            EndpointFiles.RemoveStale(root, LoopbackTokenTransport.Prefix);
            EndpointFiles.RemoveStale(root, UnixSocketTransport.Prefix, UnixSocketTransport.Extension);
            Assert.False(File.Exists(Path.Combine(root, $"token-{gone}-0a0b0c0d")));
            Assert.True(File.Exists(Path.Combine(root, $"token-{live}-0a0b0c0d")));
            Assert.False(File.Exists(Path.Combine(root, $"node-{gone}-0a0b0c0d.sock")));
            Assert.True(File.Exists(Path.Combine(root, $"node-{live}-0a0b0c0d.sock")));
            Assert.True(File.Exists(newer.TokenFile));
        }
        finally
        {
            try { liveProcess.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            liveProcess.WaitForExit(2000);
            Directory.Delete(root, true);
        }
    }
}
