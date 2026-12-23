using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;
using System.Diagnostics;
using System.Text.Json;

namespace Minnex.Node.Client.Tests;

public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("minnex-node-client-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public class LauncherTests
{
    [Fact]
    public void OrdersSemanticVersions()
    {
        string[] versions = ["1.0.0", "1.0.0-rc.1", "0.9.10", "1.0.0-alpha", "0.10.0", "1.0.0-rc.10", "1.0.0-rc.2"];
        Assert.Equal(["0.9.10", "0.10.0", "1.0.0-alpha", "1.0.0-rc.1", "1.0.0-rc.2", "1.0.0-rc.10", "1.0.0"],
            versions.Order(Comparer<string>.Create(ServiceLauncher.CompareVersions)));
        Assert.Equal(0, ServiceLauncher.CompareVersions("1.2.3+build.5", "1.2.3"));
        Assert.Throws<ArgumentException>(() => ServiceLauncher.CompareVersions("1.2", "1.2.0"));
    }

    [Fact]
    public void PicksTheNewestCopyAndAServicesCopyFirst()
    {
        var a = new ServiceCopy("node", "0.2.0", "a", [], "record");
        var b = new ServiceCopy("node", "0.2.0", "b", [], "services");
        var c = new ServiceCopy("node", "0.1.9", "c", [], "services");
        Assert.Equal("b", ServiceLauncher.NewestCopy([a, c, b])!.Command);
        Assert.Null(ServiceLauncher.NewestCopy([]));
    }

    [Fact]
    public void FindsTheServicesFolderOfEachOs()
    {
        Assert.Equal(@"E:\Local\Minnex\Services",
            MinnexFolders.ServicesFolder("win32", n => n == "LOCALAPPDATA" ? @"E:\Local" : null, @"C:\Users\alex"));
        Assert.Equal(@"C:\Users\alex\AppData\Local\Minnex\Services", MinnexFolders.ServicesFolder("win32", _ => null, @"C:\Users\alex"));
        Assert.DoesNotContain("Programs", MinnexFolders.ServicesFolder("win32", _ => null, @"C:\Users\alex"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/Users/alex/Library/Application Support/Minnex/Services", MinnexFolders.ServicesFolder("darwin", _ => null, "/Users/alex"));
        Assert.Equal("/home/alex/.local/share/minnex/services", MinnexFolders.ServicesFolder("linux", n => n == "XDG_DATA_HOME" ? "relative" : null, "/home/alex"));
        Assert.Equal("/opt/minnex", MinnexFolders.ServicesFolder("linux", n => n == "MINNEX_SERVICES_DIR" ? "/opt/minnex" : null, "/home/alex"));
        Assert.Throws<ArgumentException>(() => MinnexFolders.ServicesFolder("linux", n => n == "MINNEX_SERVICES_DIR" ? "opt" : null, "/home/alex"));
        // The apps and state folders come from Tjalve.Minnex.Storage.
        // The environment is given, not read: a MINNEX_LOCAL_ROOT or MINNEX_*_HOME of the process cannot move the result.
        var home = OperatingSystem.IsWindows() ? @"C:\Users\alex" : "/home/alex";
        var folders = MinnexFolders.For("node", MinnexStorage.CurrentPlatform, new Dictionary<string, string?>(), home);
        Assert.StartsWith(home, folders.State, StringComparison.OrdinalIgnoreCase);
        // The state folder of storage.md: Minnex\Node\State in the local app data on Windows, Application Support/Minnex/Node
        // on macOS, minnex/node/state in $XDG_STATE_HOME on Linux.
        var state = OperatingSystem.IsWindows() ? Path.Combine("Minnex", "Node", "State")
            : OperatingSystem.IsMacOS() ? Path.Combine("Application Support", "Minnex", "Node")
            : Path.Combine("minnex", "node", "state");
        Assert.EndsWith(state, folders.State, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadsStableServiceFolderAndRejectsLegacyVersionSubfoldersAndInvalidManifests()
    {
        using var temp = new TempFolder();
        var services = Path.Combine(temp.Path, "services");
        var nodeDir = Path.Combine(services, "node");
        Directory.CreateDirectory(nodeDir);

        // Legacy <services>/node/<semver>/service.json layout is ignored when stable service.json is absent.
        var legacyDir = Path.Combine(nodeDir, "1.2.3");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "minnex-node.exe"), "");
        File.WriteAllText(Path.Combine(legacyDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "node",
            version = "1.2.3",
            command = "minnex-node.exe",
            args = Array.Empty<string>(),
        }));
        var legacyLog = new List<string>();
        Assert.Empty(ServiceLauncher.InstalledCopies(services, "node", legacyLog.Add));
        Assert.Contains(legacyLog, l => l.Contains("service.json cannot be read", StringComparison.Ordinal));

        // Positive: stable <services>/node/service.json is discovered; legacy subfolder is ignored.
        File.WriteAllText(Path.Combine(nodeDir, "minnex-node.exe"), "");
        File.WriteAllText(Path.Combine(nodeDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "node",
            version = "0.1.0",
            command = "minnex-node.exe",
            args = new[] { "serve" },
        }));
        var copy = Assert.Single(ServiceLauncher.InstalledCopies(services, "node"));
        Assert.Equal("node", copy.App);
        Assert.Equal("0.1.0", copy.Version);
        Assert.Equal(Path.Combine(nodeDir, "minnex-node.exe"), copy.Command);
        Assert.Equal(["serve"], copy.Args);
        Assert.Equal("services", copy.Source);
        Assert.Empty(ServiceLauncher.InstalledCopies(services, "user"));

        // Negative cases for stable service.json: invalid JSON, wrong format, wrong app, bad semver,
        // parent traversal, rooted command, missing command, and non-string args.
        var outsideExe = Path.Combine(temp.Path, "outside.exe");
        File.WriteAllText(outsideExe, "");
        var badCases = new (string Json, string ExpectedReason)[]
        {
            ("{not-json", "service.json cannot be read"),
            ("[]", "JSON object"),
            (JsonSerializer.Serialize(new { format = "minnex.service/2", app = "node", version = "0.1.0", command = "minnex-node.exe", args = Array.Empty<string>() }), "minnex.service/1"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "user", version = "0.1.0", command = "minnex-node.exe", args = Array.Empty<string>() }), "not node"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "not-a-semver", command = "minnex-node.exe", args = Array.Empty<string>() }), "not a semantic version"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "0.1.0", command = "../outside.exe", args = Array.Empty<string>() }), "not inside the service folder"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "0.1.0", command = outsideExe, args = Array.Empty<string>() }), "path inside the folder"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "0.1.0", command = "missing.exe", args = Array.Empty<string>() }), "missing"),
            (JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "0.1.0", command = "minnex-node.exe", args = new object[] { 123 } }), "args must be strings"),
        };

        foreach (var (json, expectedReason) in badCases)
        {
            File.WriteAllText(Path.Combine(nodeDir, "service.json"), json);
            var log = new List<string>();
            Assert.Empty(ServiceLauncher.InstalledCopies(services, "node", log.Add));
            Assert.Contains(log, l => l.Contains(expectedReason, StringComparison.Ordinal));
        }

        // Negative: <services>/<app> itself as a symlink/junction is rejected.
        var linkServices = Path.Combine(temp.Path, "link-services");
        Directory.CreateDirectory(linkServices);
        var linkedAppDir = Path.Combine(linkServices, "node");
        var createdAppLink = false;
        if (OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", linkedAppDir, nodeDir])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            mklink?.WaitForExit(5000);
            createdAppLink = mklink?.ExitCode == 0;
        }
        else
        {
            Directory.CreateSymbolicLink(linkedAppDir, nodeDir);
            createdAppLink = true;
        }

        Assert.True(createdAppLink);
        var linkLog = new List<string>();
        Assert.Empty(ServiceLauncher.InstalledCopies(linkServices, "node", linkLog.Add));
        Assert.Contains(linkLog, l => l.Contains("it is a link", StringComparison.Ordinal));
    }

    [Fact]
    public void DiscoversStandaloneLayoutCoexistingWithDesktopAppClients()
    {
        using var temp = new TempFolder();
        var services = Path.Combine(temp.Path, "Services");
        var nodeDir = Path.Combine(services, "node");
        var clientsDir = Path.Combine(services, "clients");
        Directory.CreateDirectory(nodeDir);
        Directory.CreateDirectory(clientsDir);
        File.WriteAllText(Path.Combine(services, "minnex-services.json"), """{"format":"minnex.services-folder/1"}""");
        var command = OperatingSystem.IsWindows() ? "minnex-node.exe" : "minnex-node";
        File.WriteAllText(Path.Combine(nodeDir, command), "");
        File.WriteAllText(Path.Combine(nodeDir, "service.json"),
            JsonSerializer.Serialize(new { format = "minnex.service/1", app = "node", version = "0.1.0", command, args = Array.Empty<string>() }));
        File.WriteAllText(Path.Combine(clientsDir, "standalone.json"),
            JsonSerializer.Serialize(new { format = "minnex.services-client/1", app = "standalone", productName = "Minnex Node", version = "0.1.0", program = Path.Combine(nodeDir, command), services = new { node = "0.1.0" } }));
        File.WriteAllText(Path.Combine(clientsDir, "photos.json"),
            JsonSerializer.Serialize(new { format = "minnex.services-client/1", app = "photos", productName = "Minnex Photos", version = "0.1.0", program = Path.Combine(temp.Path, "Minnex.Photos"), services = new { node = "0.1.0" } }));

        var copy = Assert.Single(ServiceLauncher.InstalledCopies(services, "node"));
        Assert.Equal("0.1.0", copy.Version);
        Assert.Equal(Path.Combine(nodeDir, command), copy.Command);
    }

    [Fact]
    public async Task LetsOneLauncherInAtATimeAndTakesOverAStaleLock()
    {
        using var temp = new TempFolder();
        var order = new List<string>();
        var slow = ServiceLauncher.WithLaunchLockAsync(temp.Path, TimeSpan.FromSeconds(5), async () =>
        {
            lock (order) order.Add("a in");
            await Task.Delay(300);
            lock (order) order.Add("a out");
            return 0;
        });
        await Task.Delay(50);
        await ServiceLauncher.WithLaunchLockAsync(temp.Path, TimeSpan.FromSeconds(5), () => { lock (order) order.Add("b in"); return Task.FromResult(0); });
        await slow;
        Assert.Equal(["a in", "a out", "b in"], order);
        Assert.False(File.Exists(Path.Combine(temp.Path, "launch.lock")));

        // A lock of a process that is gone is taken over; the TypeScript launcher writes the same file.
        var gone = JsonSerializer.Serialize(new { pid = int.MaxValue - 7, hostname = Environment.MachineName, startedAt = "2026-10-25T00:00:00.000Z" });
        File.WriteAllText(Path.Combine(temp.Path, "launch.lock"), gone);
        Assert.Equal(1, await ServiceLauncher.WithLaunchLockAsync(temp.Path, TimeSpan.FromSeconds(1), () => Task.FromResult(1)));
        var live = JsonSerializer.Serialize(new { pid = Environment.ProcessId, hostname = Environment.MachineName, startedAt = "x" });
        File.WriteAllText(Path.Combine(temp.Path, "launch.lock"), live);
        await Assert.ThrowsAsync<NodeApiException>(() => ServiceLauncher.WithLaunchLockAsync(temp.Path, TimeSpan.FromMilliseconds(300), () => Task.FromResult(1)));
        File.Delete(Path.Combine(temp.Path, "launch.lock"));

        // A lock whose number went to another program after the lock was written is taken over too.
        using var other = Process.Start(new ProcessStartInfo { FileName = OperatingSystem.IsWindows() ? "ping" : "sleep", Arguments = OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            File.WriteAllText(Path.Combine(temp.Path, "launch.lock"), JsonSerializer.Serialize(new { pid = other.Id, hostname = Environment.MachineName, startedAt = "2020-01-01T00:00:00.000Z" }));
            Assert.Equal(1, await ServiceLauncher.WithLaunchLockAsync(temp.Path, TimeSpan.FromSeconds(1), () => Task.FromResult(1)));
        }
        finally
        {
            other.Kill();
            other.WaitForExit();
        }
    }

    [Fact]
    public async Task AServiceWhoseNumberWentToAnotherProgramIsStopped()
    {
        using var temp = new TempFolder();
        using var other = Process.Start(new ProcessStartInfo { FileName = OperatingSystem.IsWindows() ? "ping" : "sleep", Arguments = OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var record = new System.Text.Json.Nodes.JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = "node",
                ["name"] = "Minnex Node",
                ["kind"] = "service",
                ["version"] = "0.1.0",
                ["executable"] = Path.Combine(temp.Path, "minnex-node"),
                ["running"] = new System.Text.Json.Nodes.JsonObject { ["pid"] = other.Id, ["startedAt"] = "2020-01-01T00:00:00Z", ["socket"] = OperatingSystem.IsWindows() ? @"\\.\pipe\minnex-node-test-reused" : Path.Combine(temp.Path, "node.sock") },
            };
            File.WriteAllText(Path.Combine(temp.Path, "node.json"), record.ToJsonString());
            var probe = await ServiceLauncher.ProbeAsync(temp.Path, "node");
            Assert.Equal("stopped", probe.State);
            Assert.Contains("another program", probe.Reason, StringComparison.Ordinal);
        }
        finally
        {
            other.Kill();
            other.WaitForExit();
        }
    }

    [Fact]
    public async Task FindsNodeAgainOnlyWhenTheConnectionCouldNotBeOpened()
    {
        var gone = OperatingSystem.IsWindows() ? $@"\\.\pipe\minnex-node-test-{Guid.NewGuid():N}" : Path.Combine(Path.GetTempPath(), $"minnex-{Guid.NewGuid():N}.sock");
        var reconnects = 0;
        using var api = new NodeApi(NodeEndpoint.ForSocket(gone), new NodeApiOptions
        {
            Reconnect = _ => { reconnects++; return Task.FromResult(NodeEndpoint.ForSocket(gone)); },
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetHealthAsync());
        Assert.Equal(HttpRequestError.ConnectionError, error.HttpRequestError);
        Assert.Equal(1, reconnects);
    }

    [Fact]
    public void RunsACommandScriptThroughCmdAndRefusesWhatCmdReads()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempFolder();
        var script = Path.Combine(temp.Path, "minnex-contacts.cmd");
        File.WriteAllText(script, "@echo off\r\n");
        var (file, args, raw) = AppLauncher.Resolve(script, ["mcp"]);
        Assert.EndsWith("cmd.exe", file, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(args);
        Assert.Equal($"/d /s /c \"\"{script}\" \"mcp\"\"", raw);
        Assert.Throws<NodeApiException>(() => AppLauncher.Resolve(script, ["a&b"]));
        var exe = Path.Combine(temp.Path, "tool.exe");
        var (exeFile, exeArgs, exeRaw) = AppLauncher.Resolve(exe, ["x"]);
        Assert.Equal(exe, exeFile);
        Assert.Equal(["x"], exeArgs);
        Assert.Null(exeRaw);
    }

    [Fact]
    public void RecordCopyUsesSiblingServiceJsonAndRejectsMismatchedOrEscapingManifests()
    {
        using var temp = new TempFolder();
        var dir = Path.Combine(temp.Path, "copy", "0.3.0");
        Directory.CreateDirectory(dir);
        var program = Path.Combine(dir, "minnex-user.exe");
        File.WriteAllText(program, "");
        static AppRecord MakeRecord(string executable, string version = "0.3.0", IReadOnlyList<string>? args = null) =>
            new("user", "Minnex User", "service", version, executable, new McpCommand(executable, []), null, args);

        // Standalone non-bare binary without service.json starts with empty args.
        var standalone = ServiceLauncher.RecordCopy(MakeRecord(program));
        Assert.NotNull(standalone);
        Assert.Equal(program, standalone!.Command);
        Assert.Empty(standalone.Args);
        Assert.Equal("record", standalone.Source);

        // Sibling service.json provides args and takes precedence over record.Args.
        File.WriteAllText(Path.Combine(dir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "user",
            version = "0.3.0",
            command = "minnex-user.exe",
            args = new[] { "app/dist/bin.js", "serve" },
        }));
        var packaged = ServiceLauncher.RecordCopy(MakeRecord(program, args: ["override.js"]));
        Assert.NotNull(packaged);
        Assert.Equal("0.3.0", packaged!.Version);
        Assert.Equal(program, packaged.Command);
        Assert.Equal(["app/dist/bin.js", "serve"], packaged.Args);
        Assert.Equal("record", packaged.Source);

        // Negative: service.json with mismatched version, app, or command rejects the record copy.
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(program, version: "0.4.0")));
        var otherExe = Path.Combine(dir, "node.exe");
        File.WriteAllText(otherExe, "");
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(otherExe)));

        // Negative: malformed service.json, non-string args, absolute command, and parent traversal are rejected.
        var badDir = Path.Combine(temp.Path, "bad-manifests");
        Directory.CreateDirectory(badDir);
        var badExe = Path.Combine(badDir, "minnex-user.exe");
        File.WriteAllText(badExe, "");
        foreach (var badJson in new[]
        {
            "not json",
            "[]",
            JsonSerializer.Serialize(new { format = "minnex.service/2", app = "user", version = "0.3.0", command = "minnex-user.exe", args = new[] { "serve" } }),
            JsonSerializer.Serialize(new { format = "minnex.service/1", app = "other", version = "0.3.0", command = "minnex-user.exe", args = new[] { "serve" } }),
            JsonSerializer.Serialize(new { format = "minnex.service/1", app = "user", version = "0.3.0", command = "minnex-user.exe", args = new object[] { 42 } }),
            JsonSerializer.Serialize(new { format = "minnex.service/1", app = "user", version = "0.3.0", command = badExe, args = new[] { "serve" } }),
            JsonSerializer.Serialize(new { format = "minnex.service/1", app = "user", version = "0.3.0", command = "../copy/0.3.0/minnex-user.exe", args = new[] { "serve" } }),
        })
        {
            File.WriteAllText(Path.Combine(badDir, "service.json"), badJson);
            Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(badExe)));
        }

        // Negative: bare runtime in service.json with empty args returns null.
        var emptyBareDir = Path.Combine(temp.Path, "bare-empty-manifest");
        Directory.CreateDirectory(emptyBareDir);
        var emptyBareNode = Path.Combine(emptyBareDir, "node");
        File.WriteAllText(emptyBareNode, "");
        File.WriteAllText(Path.Combine(emptyBareDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "user",
            version = "0.3.0",
            command = "node",
            args = Array.Empty<string>(),
        }));
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(emptyBareNode)));

        // Negative: symlink/junction escape via intermediate directory segment in service.json command.
        var escapeOutside = Path.Combine(temp.Path, "outside-target");
        Directory.CreateDirectory(escapeOutside);
        var outsideExe = Path.Combine(escapeOutside, "escaped.exe");
        File.WriteAllText(outsideExe, "");
        var escapeServices = Path.Combine(temp.Path, "escape-services");
        var escapeAppDir = Path.Combine(escapeServices, "user");
        Directory.CreateDirectory(escapeAppDir);
        var linkSubDir = Path.Combine(escapeAppDir, "sub");
        var createdDirLink = false;
        if (OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", linkSubDir, escapeOutside])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            mklink?.WaitForExit(5000);
            createdDirLink = mklink?.ExitCode == 0;
        }
        else
        {
            Directory.CreateSymbolicLink(linkSubDir, escapeOutside);
            createdDirLink = true;
        }

        Assert.True(createdDirLink);
        File.WriteAllText(Path.Combine(escapeAppDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "user",
            version = "0.3.0",
            command = Path.Combine("sub", "escaped.exe"),
            args = new[] { "serve" },
        }));
        var escapeLog = new List<string>();
        Assert.Empty(ServiceLauncher.InstalledCopies(escapeServices, "user", escapeLog.Add));
        Assert.Contains(escapeLog, l => l.Contains("traverses a link", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(escapeOutside, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "user",
            version = "0.3.0",
            command = "escaped.exe",
            args = new[] { "serve" },
        }));
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(Path.Combine(linkSubDir, "escaped.exe"))));

        // Negative: symlinked executable or symlinked service.json (when OS permits creating symlinks).
        var linkDir = Path.Combine(temp.Path, "symlink-check");
        Directory.CreateDirectory(linkDir);
        var realBin = Path.Combine(temp.Path, "real-service.exe");
        File.WriteAllText(realBin, "");
        var linkedBin = Path.Combine(linkDir, "linked-service.exe");
        var linkedManifest = Path.Combine(linkDir, "service.json");
        var realManifest = Path.Combine(temp.Path, "real-service.json");
        File.WriteAllText(realManifest, JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "user",
            version = "0.3.0",
            command = "direct.exe",
            args = new[] { "serve" },
        }));
        var directExe = Path.Combine(linkDir, "direct.exe");
        File.WriteAllText(directExe, "");
        try
        {
            File.CreateSymbolicLink(linkedBin, realBin);
            Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(linkedBin)));
            File.CreateSymbolicLink(linkedManifest, realManifest);
            Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(directExe)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Creating file symlinks on Windows requires Developer Mode or elevation.
        }
    }

    [Fact]
    public void RecordCopyFallsBackToRecordArgsAndRejectsBareRuntimesWithoutArgs()
    {
        using var temp = new TempFolder();
        var binDir = Path.Combine(temp.Path, "runtimes");
        Directory.CreateDirectory(binDir);
        static AppRecord MakeRecord(string executable, IReadOnlyList<string>? args = null) =>
            new("user", "Minnex User", "service", "0.4.0", executable, null, null, args);

        // Positive: bare runtime with non-empty record.Args returns a launchable copy.
        var nodeBin = Path.Combine(binDir, "node.exe");
        File.WriteAllText(nodeBin, "");
        var withArgs = ServiceLauncher.RecordCopy(MakeRecord(nodeBin, ["app/dist/bin.js", "serve"]));
        Assert.NotNull(withArgs);
        Assert.Equal("user", withArgs!.App);
        Assert.Equal("0.4.0", withArgs.Version);
        Assert.Equal(nodeBin, withArgs.Command);
        Assert.Equal(["app/dist/bin.js", "serve"], withArgs.Args);
        Assert.Equal("record", withArgs.Source);

        // Negative: relative path, missing file, non-semver version, or null element in record.Args returns null.
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord("node.exe", ["serve"])));
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(Path.Combine(binDir, "missing.exe"), ["serve"])));
        Assert.Null(ServiceLauncher.RecordCopy(new AppRecord("user", "Minnex User", "service", "not-semver", nodeBin, null, null, ["serve"])));
        Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(nodeBin, ["serve", null!])));

        // Negative: every bare runtime binary lacking arguments returns null.
        foreach (var runtimeName in new[]
        {
            "node",
            "node.exe",
            "NODE.EXE",
            "dotnet",
            "dotnet.exe",
            "python",
            "python.exe",
            "python3",
            "pwsh",
            "pwsh.exe",
            "powershell",
            "powershell.exe",
            "cmd",
            "cmd.exe",
            "sh",
            "bash",
        })
        {
            var runtimePath = Path.Combine(binDir, runtimeName);
            File.WriteAllText(runtimePath, "");
            Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(runtimePath)));
            Assert.Null(ServiceLauncher.RecordCopy(MakeRecord(runtimePath, [])));
        }
    }
}

/// <summary>
/// The launcher against the real Minnex.Node host of this repository. The host reads its folders from the environment, so
/// these tests set LOCALAPPDATA, MINNEX_HOME and MINNEX_APPS_DIR of this process to a scratch folder.
/// </summary>
[CollectionDefinition("process environment", DisableParallelization = true)]
public sealed class ProcessEnvironment;

[Collection("process environment")]
public sealed class RealNodeTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly Dictionary<string, string?> _saved = new();
    readonly List<int> _pids = [];

    public RealNodeTests()
    {
        // HOME and the XDG folders too: the state folder of Node on macOS and Linux comes from them (storage.md), so no
        // test reaches the folders of the account that runs it.
        foreach (var (name, value) in new[]
        {
            ("LOCALAPPDATA", "local"), ("MINNEX_HOME", "home"), ("MINNEX_APPS_DIR", "apps"), ("HOME", "h"),
            ("XDG_STATE_HOME", "xdg-state"), ("XDG_DATA_HOME", "xdg-data"), ("XDG_CACHE_HOME", "xdg-cache"),
        })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, Path.Combine(_temp.Path, value));
        }
    }

    public void Dispose()
    {
        foreach (var pid in _pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                p.WaitForExit(5000);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        _temp.Dispose();
    }

    static string HostProgram => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "minnex-node.exe" : "minnex-node");

    [Fact]
    public async Task StartsTheHostFindsItAgainReadsTheStatusAndDrainsIt()
    {
        Assert.True(File.Exists(HostProgram), HostProgram);
        Assert.Null(ServiceLauncher.ReadAppRecord(Path.Combine(_temp.Path, "apps"), "node"));
        var hostVersion = FileVersionInfo.GetVersionInfo(Path.Combine(AppContext.BaseDirectory, "minnex-node.dll")).ProductVersion!.Split('+')[0];
        var options = new LauncherOptions { Copies = [new ServiceCopy("node", hostVersion, HostProgram, [], "given")] };

        using var node = await NodeApi.EnsureNodeAsync(options);
        Assert.Equal("started", node.Launch!.Action);
        var pid = node.Launch.Record.Running!.Pid;
        _pids.Add(pid);
        if (OperatingSystem.IsWindows()) Assert.StartsWith(@"\\.\pipe\minnex-node-", node.Endpoint.Socket);
        else
        {
            Assert.EndsWith(".sock", node.Endpoint.Socket);
            // A new session: Node leads its own process group, apart from this test's, so Ctrl+C here does not reach it.
            Assert.Equal(pid, ProcessGroup(pid));
            Assert.NotEqual(ProcessGroup(Environment.ProcessId), ProcessGroup(pid));
        }
        var status = await node.GetStatusAsync();
        Assert.Equal(hostVersion, status.Version);
        Assert.Contains("background", status.Lanes.Keys);
        Assert.Equal("ok", (await node.GetHealthAsync()).Status);

        using var again = await NodeApi.EnsureNodeAsync(options);
        Assert.Equal("found", again.Launch!.Action);
        Assert.Equal(pid, again.Launch.Record.Running!.Pid);

        var drain = await node.DrainAsync();
        Assert.True(drain.Draining);
        Assert.Equal(pid, drain.Pid);
        using var process = Process.GetProcessById(pid);
        Assert.True(process.WaitForExit(10_000));
    }

    static int ProcessGroup(int pid)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps", ["-o", "pgid=", "-p", pid.ToString()]) { RedirectStandardOutput = true })!;
        var text = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return int.Parse(text.Trim());
    }

    [Fact]
    public async Task ReportsAServiceThatStopsAtItsStartAtOnce()
    {
        if (OperatingSystem.IsWindows()) return; // The Windows start goes through the shell, as before.
        var folder = Path.Combine(_temp.Path, "broken");
        Directory.CreateDirectory(folder);
        var program = Path.Combine(folder, "minnex-node");
        File.WriteAllText(program, "#!/bin/sh\necho started >&2\nexit 3\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new LauncherOptions { Copies = [new ServiceCopy("node", "9.9.9", program, [], "given")] };

        var watch = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<NodeApiException>(() => NodeApi.EnsureNodeAsync(options));
        Assert.Contains("exit code 3", e.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        // What it wrote at its start reaches the caller, and the whole output stays in start.log (0600) in the state folder.
        Assert.Contains("Its output: started", e.Message);
        var log = Path.Combine(MinnexFolders.For("node").State, ServiceLauncher.StartOutputFile);
        Assert.Contains(log, e.Hint);
        Assert.Equal("started\n", File.ReadAllText(log));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(log));
    }

    [Fact]
    public async Task ReportsWhyTheRealNodeCannotStartInAHomeTooLongForItsSocket()
    {
        if (OperatingSystem.IsWindows()) return; // Named pipes have no path limit.
        // A state folder whose socket path is longer than the OS allows, and no short private folder of the OS.
        var longHome = Path.Combine(_temp.Path, new string('l', 60), new string('o', 60));
        var variable = OperatingSystem.IsMacOS() ? "TMPDIR" : "XDG_RUNTIME_DIR";
        foreach (var (name, value) in new[] { ("HOME", longHome), ("XDG_STATE_HOME", Path.Combine(longHome, "state")), (variable, (string?)null) })
        {
            if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        var hostVersion = FileVersionInfo.GetVersionInfo(Path.Combine(AppContext.BaseDirectory, "minnex-node.dll")).ProductVersion!.Split('+')[0];
        var options = new LauncherOptions { Copies = [new ServiceCopy("node", hostVersion, HostProgram, [], "given")] };

        var e = await Assert.ThrowsAsync<NodeApiException>(() => NodeApi.EnsureNodeAsync(options));
        Assert.Contains("exit code 1", e.Message);
        Assert.Contains("longer than", e.Message);
        Assert.Contains($"({variable} is unset, too long, or open to other accounts)", e.Message);
        Assert.Contains(ServiceLauncher.StartOutputFile, e.Hint);
    }

    [Fact]
    public async Task KeepsTheCallsOnALeaseAtTheDrainingHostAndMovesOtherCallsToTheNewOne()
    {
        var hostVersion = FileVersionInfo.GetVersionInfo(Path.Combine(AppContext.BaseDirectory, "minnex-node.dll")).ProductVersion!.Split('+')[0];
        var options = new LauncherOptions { Copies = [new ServiceCopy("node", hostVersion, HostProgram, [], "given")] };
        using var node = await NodeApi.EnsureNodeAsync(options);
        var oldPid = node.Launch!.Record.Running!.Pid;
        _pids.Add(oldPid);
        var oldPipe = node.Endpoint.Socket;
        var lease = await node.CreateLeaseAsync(new LeaseRequest { App = "photos", Function = "photos.library-analysis", Lane = LaneValues.Background, Device = "cpu", MemoryBytes = 1000 });

        // Another app drains the old host and starts a new one.
        using var other = new NodeApi(node.Endpoint);
        Assert.Equal(1, (await other.DrainAsync()).Held);
        using var newer = await NodeApi.EnsureNodeAsync(options);
        Assert.Equal("started", newer.Launch!.Action);
        var newPid = newer.Launch.Record.Running!.Pid;
        _pids.Add(newPid);

        // New work gets 503 draining from the old host, and is sent again to the new one.
        var second = await node.CreateLeaseAsync(new LeaseRequest { App = "photos", Function = "photos.library-analysis", Lane = LaneValues.Background, Device = "cpu", MemoryBytes = 1000 });
        Assert.Equal(newer.Endpoint.Socket, node.Endpoint.Socket);
        Assert.NotEqual(oldPipe, node.Endpoint.Socket);
        Assert.Equal(1, (await newer.GetStatusAsync()).Leases);
        Assert.Equal("ended", (await node.ReleaseLeaseAsync(second.Lease.Id)).Lease.State);
        Assert.Equal(0, (await newer.GetStatusAsync()).Leases);

        // The lease stays at the old host, which still serves it.
        Assert.Equal("granted", (await node.RenewLeaseAsync(lease.Lease.Id)).Lease.State);
        Assert.Equal("ended", (await node.ReleaseLeaseAsync(lease.Lease.Id)).Lease.State);
        using var old = Process.GetProcessById(oldPid);
        Assert.True(old.WaitForExit(10_000));
        Assert.Equal("ok", (await node.GetHealthAsync()).Status);
        var gone = await Assert.ThrowsAnyAsync<Exception>(() => node.RenewLeaseAsync(lease.Lease.Id));
        Assert.True(gone is NodeApiException { Status: 404 } or HttpRequestException, gone.ToString());
    }

    static string FindDotnetExecutable()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
        {
            var candidate = Path.Combine(root, name);
            if (File.Exists(candidate)) return candidate;
        }

        if (Environment.ProcessPath is { Length: > 0 } self
            && string.Equals(Path.GetFileName(self), name, StringComparison.OrdinalIgnoreCase)
            && File.Exists(self))
        {
            return self;
        }

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }

        throw new InvalidOperationException("Could not locate the dotnet executable.");
    }

    [Fact]
    public async Task RefusesBareRuntimeRecordAndLaunchesViaRecordArgsAndSiblingServiceJson()
    {
        var apps = Path.Combine(_temp.Path, "apps");
        var state = Path.Combine(_temp.Path, "state");
        var services = Path.Combine(_temp.Path, "services");
        var hostDll = Path.Combine(AppContext.BaseDirectory, "minnex-node.dll");
        Assert.True(File.Exists(hostDll), hostDll);
        var hostVersion = FileVersionInfo.GetVersionInfo(hostDll).ProductVersion!.Split('+')[0];
        var dotnet = FindDotnetExecutable();

        // Negative: bare node.exe and bare dotnet records without args fail fast instead of spawning an idle REPL.
        var bareDir = Path.Combine(_temp.Path, "bare-bin");
        Directory.CreateDirectory(bareDir);
        var fakeNodeExe = Path.Combine(bareDir, OperatingSystem.IsWindows() ? "node.exe" : "node");
        File.WriteAllText(fakeNodeExe, "");
        foreach (var bareExe in new[] { fakeNodeExe, dotnet })
        {
            AppRecord.Write(new AppRecord("node", "Minnex Node", "service", hostVersion, bareExe, null, null), apps);
            var ex = await Assert.ThrowsAsync<NodeApiException>(() => ServiceLauncher.EnsureServiceAsync("node", new LauncherOptions
            {
                Apps = apps,
                State = state,
                Services = services,
                StartTimeout = TimeSpan.FromSeconds(2),
            }));
            Assert.Contains("node is not installed", ex.Message, StringComparison.Ordinal);
        }

        // Positive 1: AppRecord.Args launches the script/dll-backed service via the bare dotnet runtime.
        AppRecord.Write(new AppRecord("node", "Minnex Node", "service", hostVersion, dotnet, null, null, [hostDll]), apps);
        var launchedByArgs = await ServiceLauncher.EnsureServiceAsync("node", new LauncherOptions
        {
            Apps = apps,
            State = state,
            Services = services,
        });
        Assert.Equal("started", launchedByArgs.Action);
        Assert.NotNull(launchedByArgs.Started);
        Assert.Equal("record", launchedByArgs.Started!.Source);
        Assert.Equal(dotnet, launchedByArgs.Started.Command);
        Assert.Equal([hostDll], launchedByArgs.Started.Args);
        var argsPid = launchedByArgs.Record.Running!.Pid;
        _pids.Add(argsPid);
        using (var api = new NodeApi(launchedByArgs.Endpoint))
        {
            Assert.Equal("ok", (await api.GetHealthAsync()).Status);
            Assert.True((await api.DrainAsync()).Draining);
        }
        using (var proc = Process.GetProcessById(argsPid))
        {
            Assert.True(proc.WaitForExit(10_000));
        }

        // Positive 2: Sibling service.json beside record.Executable supplies args even when AppRecord.Args is absent.
        var pkgDir = Path.Combine(_temp.Path, "packaged-node");
        Directory.CreateDirectory(pkgDir);
        var wrapperName = OperatingSystem.IsWindows() ? "launch-node.cmd" : "launch-node.sh";
        var wrapperPath = Path.Combine(pkgDir, wrapperName);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(wrapperPath, $"@echo off\r\n\"{dotnet}\" %*\r\n");
        }
        else
        {
            File.WriteAllText(wrapperPath, $"#!/bin/sh\nexec \"{dotnet}\" \"$@\"\n");
            File.SetUnixFileMode(wrapperPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(pkgDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "node",
            version = hostVersion,
            command = wrapperName,
            args = new[] { hostDll },
        }));
        AppRecord.Write(new AppRecord("node", "Minnex Node", "service", hostVersion, wrapperPath, null, null), apps);
        var launchedByManifest = await ServiceLauncher.EnsureServiceAsync("node", new LauncherOptions
        {
            Apps = apps,
            State = state,
            Services = services,
        });
        Assert.Equal("started", launchedByManifest.Action);
        Assert.NotNull(launchedByManifest.Started);
        Assert.Equal("record", launchedByManifest.Started!.Source);
        Assert.Equal(wrapperPath, launchedByManifest.Started.Command);
        Assert.Equal([hostDll], launchedByManifest.Started.Args);
        var manifestPid = launchedByManifest.Record.Running!.Pid;
        _pids.Add(manifestPid);
        using (var api = new NodeApi(launchedByManifest.Endpoint))
        {
            Assert.Equal("ok", (await api.GetHealthAsync()).Status);
            Assert.True((await api.DrainAsync()).Draining);
        }
        using (var proc = Process.GetProcessById(manifestPid))
        {
            Assert.True(proc.WaitForExit(10_000));
        }

        // Positive 3: Stable <services>/node/service.json launches directly through InstalledCopies (ignoring legacy version subfolders).
        var stableServices = Path.Combine(_temp.Path, "stable-services");
        var stableNodeDir = Path.Combine(stableServices, "node");
        var legacyVersionDir = Path.Combine(stableNodeDir, "9.9.9");
        Directory.CreateDirectory(legacyVersionDir);
        File.WriteAllText(Path.Combine(legacyVersionDir, wrapperName), "legacy");
        File.WriteAllText(Path.Combine(legacyVersionDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "node",
            version = "9.9.9",
            command = wrapperName,
            args = new[] { hostDll },
        }));
        var stableWrapper = Path.Combine(stableNodeDir, wrapperName);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(stableWrapper, $"@echo off\r\n\"{dotnet}\" %*\r\n");
        }
        else
        {
            File.WriteAllText(stableWrapper, $"#!/bin/sh\nexec \"{dotnet}\" \"$@\"\n");
            File.SetUnixFileMode(stableWrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(stableNodeDir, "service.json"), JsonSerializer.Serialize(new
        {
            format = "minnex.service/1",
            app = "node",
            version = hostVersion,
            command = wrapperName,
            args = new[] { hostDll },
        }));
        // Remove the previous app record so EnsureServiceAsync must discover and launch from <services>/node/service.json.
        File.Delete(Path.Combine(apps, "node.json"));
        var launchedStable = await ServiceLauncher.EnsureServiceAsync("node", new LauncherOptions
        {
            Apps = apps,
            State = state,
            Services = stableServices,
        });
        Assert.Equal("started", launchedStable.Action);
        Assert.NotNull(launchedStable.Started);
        Assert.Equal("services", launchedStable.Started!.Source);
        Assert.Equal(hostVersion, launchedStable.Started.Version);
        Assert.Equal(stableWrapper, launchedStable.Started.Command);
        var stablePid = launchedStable.Record.Running!.Pid;
        _pids.Add(stablePid);
        using (var api = new NodeApi(launchedStable.Endpoint))
        {
            Assert.Equal("ok", (await api.GetHealthAsync()).Status);
            Assert.True((await api.DrainAsync()).Draining);
        }
        using (var proc = Process.GetProcessById(stablePid))
        {
            Assert.True(proc.WaitForExit(10_000));
        }
    }
}
