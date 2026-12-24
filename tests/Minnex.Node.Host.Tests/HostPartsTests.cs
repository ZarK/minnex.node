using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Minnex.Node.Host.Tests;

public class NodePathsTests
{
    static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void Windows_defaults()
    {
        var paths = NodePaths.Resolve(NodePaths.Platform.Windows, Env(("LOCALAPPDATA", @"C:\Users\alex\AppData\Local")), @"C:\Users\alex");

        Assert.Equal(@"C:\Users\alex\Minnex\Node", paths.Data);
        Assert.Equal(@"C:\Users\alex\AppData\Local\Minnex\Node\State", paths.State);
        Assert.Equal(@"C:\Users\alex\AppData\Local\Minnex\Node\Logs", paths.Logs);
        Assert.Equal(@"C:\Users\alex\AppData\Local\Minnex\Apps", paths.Apps);
    }

    [Fact]
    public void Windows_without_an_absolute_LOCALAPPDATA_uses_AppData_Local()
    {
        var paths = NodePaths.Resolve(NodePaths.Platform.Windows, Env(("LOCALAPPDATA", "relative")), @"C:\Users\alex");

        Assert.Equal(@"C:\Users\alex\AppData\Local\Minnex\Node\State", paths.State);
    }

    [Fact]
    public void MacOS_defaults()
    {
        var paths = NodePaths.Resolve(NodePaths.Platform.MacOS, Env(), "/Users/alex");

        Assert.Equal("/Users/alex/Minnex/Node", paths.Data);
        Assert.Equal("/Users/alex/Library/Application Support/Minnex/Node", paths.State);
        Assert.Equal("/Users/alex/Library/Logs/Minnex/Node", paths.Logs);
        Assert.Equal("/Users/alex/Library/Application Support/Minnex/Apps", paths.Apps);
    }

    [Fact]
    public void Linux_uses_XDG_and_ignores_relative_values()
    {
        var paths = NodePaths.Resolve(NodePaths.Platform.Linux, Env(("XDG_STATE_HOME", "/var/st"), ("XDG_DATA_HOME", "rel")), "/home/alex");

        Assert.Equal("/var/st/minnex/node/state", paths.State);
        Assert.Equal("/var/st/minnex/node/logs", paths.Logs);
        Assert.Equal("/home/alex/.local/share/minnex/apps", paths.Apps);
        Assert.Equal("/home/alex/.cache/minnex/node", paths.Cache);
    }

    [Theory]
    [InlineData(NodePaths.Platform.Windows, @"C:\Users\alex", @"D:\scratch", @"D:\scratch\Node\State", @"D:\scratch\Node\Logs", @"D:\scratch\Node\Cache")]
    [InlineData(NodePaths.Platform.MacOS, "/Users/alex", "/scratch", "/scratch/Node/State", "/scratch/Node/Logs", "/scratch/Node/Cache")]
    [InlineData(NodePaths.Platform.Linux, "/home/alex", "/scratch", "/scratch/Node/State", "/scratch/Node/Logs", "/scratch/Node/Cache")]
    public void MINNEX_LOCAL_ROOT_moves_state_logs_and_cache_and_nothing_else(NodePaths.Platform platform, string home, string root, string state, string logs, string cache)
    {
        var without = NodePaths.Resolve(platform, Env(), home);
        var paths = NodePaths.Resolve(platform, Env(("MINNEX_LOCAL_ROOT", root)), home);

        Assert.Equal(state, paths.State);
        Assert.Equal(logs, paths.Logs);
        Assert.Equal(cache, paths.Cache);
        Assert.Equal(without.Data, paths.Data);
        Assert.Equal(without.Apps, paths.Apps);
    }

    [Fact]
    public void Data_precedence_is_flag_then_MINNEX_NODE_HOME_then_MINNEX_HOME()
    {
        var env = Env(("MINNEX_NODE_HOME", "/n"), ("MINNEX_HOME", "/m"));

        Assert.Equal("/f", NodePaths.Resolve(NodePaths.Platform.Linux, env, "/home/alex", "/f").Data);
        Assert.Equal("/n", NodePaths.Resolve(NodePaths.Platform.Linux, env, "/home/alex").Data);
        Assert.Equal("/m/Node", NodePaths.Resolve(NodePaths.Platform.Linux, Env(("MINNEX_HOME", "/m/")), "/home/alex").Data);
        Assert.Equal("/home/alex/Minnex/Node", NodePaths.Resolve(NodePaths.Platform.Linux, Env(("MINNEX_HOME", "")), "/home/alex").Data);
    }

    [Fact]
    public void MINNEX_APPS_DIR_sets_the_apps_folder()
    {
        var paths = NodePaths.Resolve(NodePaths.Platform.Windows, Env(("MINNEX_APPS_DIR", "D:/apps/")), @"C:\Users\alex");

        Assert.Equal(@"D:\apps", paths.Apps);
    }

    [Theory]
    [InlineData("MINNEX_HOME")]
    [InlineData("MINNEX_NODE_HOME")]
    [InlineData("MINNEX_APPS_DIR")]
    [InlineData("MINNEX_LOCAL_ROOT")]
    public void A_relative_MINNEX_value_is_an_error_that_names_it(string name)
    {
        var error = Assert.Throws<NodePathException>(() => NodePaths.Resolve(NodePaths.Platform.Linux, Env((name, "rel")), "/home/alex"));

        Assert.Contains(name, error.Message);
    }
}

public class NodeOptionsTests
{
    [Fact]
    public void Defaults_are_the_pipe_and_ten_minutes()
    {
        var options = NodeOptions.Parse([]);

        Assert.False(options.DevLoopback);
        Assert.False(options.Spike);
        Assert.Equal(TimeSpan.FromMinutes(10), options.IdleTimeout);
    }

    [Fact]
    public void Flags_are_read()
    {
        var options = NodeOptions.Parse(["--dev-loopback", "--spike", "--idle-timeout-seconds", "0", "--data", "/d", "--socket", "x"]);

        Assert.True(options.DevLoopback);
        Assert.True(options.Spike);
        Assert.Equal(TimeSpan.Zero, options.IdleTimeout);
        Assert.Equal("/d", options.Data);
        Assert.Equal("x", options.Socket);
        Assert.False(options.Version);
        Assert.True(NodeOptions.Parse(["--version"]).Version);
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("--data")]
    [InlineData("--idle-timeout-seconds", "-1")]
    public void Wrong_arguments_throw(params string[] args) =>
        Assert.Throws<ArgumentException>(() => NodeOptions.Parse(args));
}

public class IdleTrackerTests
{
    [Fact]
    public void Idle_time_counts_from_the_last_release()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-10-28T08:00:00Z"));
        var tracker = new IdleTracker(time);

        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromMinutes(3), tracker.IdleFor());

        var hold = tracker.Hold();
        time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(TimeSpan.Zero, tracker.IdleFor());

        hold.Dispose();
        hold.Dispose();
        Assert.Equal(0, tracker.Held);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(1), tracker.IdleFor());
    }
}

public class SingleInstanceLockTests
{
    [Fact]
    public void A_second_lock_fails_until_the_first_is_released()
    {
        var root = TestNode.NewRoot();

        using (var first = SingleInstanceLock.TryAcquire(root))
        {
            Assert.NotNull(first);
            Assert.Null(SingleInstanceLock.TryAcquire(root));
        }
        using var again = SingleInstanceLock.TryAcquire(root);
        Assert.NotNull(again);
    }
}

public class NodeSettingsTests
{
    [Fact]
    public void Missing_settings_are_written_with_the_auto_route()
    {
        var root = TestNode.NewRoot();

        var settings = NodeSettings.Load(root);

        Assert.Equal("auto", (string?)settings.Routes["default"]!["kind"]);
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(root, NodeSettings.FileName)))!;
        Assert.Equal(NodeSettings.FormatId, (string?)file["format"]);
        Assert.Empty(file["backends"]!.AsArray());
    }

    [Fact]
    public void Saved_settings_are_read_back()
    {
        var root = TestNode.NewRoot();
        var settings = NodeSettings.Default();
        settings.Backends.Add(new JsonObject { ["id"] = "bk_1", ["type"] = "openai", ["url"] = "http://127.0.0.1:8000/v1" });
        settings.Save(root);

        var read = NodeSettings.Load(root);

        Assert.Single(read.Backends);
        Assert.Equal("bk_1", (string?)read.Backends[0]!["id"]);
    }

    [Fact]
    public void Idle_timeout_is_read_saved_and_lost_to_the_flag()
    {
        var root = TestNode.NewRoot();
        (NodeSettings.Default() with { IdleTimeoutSeconds = 20 }).Save(root);

        var read = NodeSettings.Load(root);

        Assert.Equal(20, read.IdleTimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(20), NodeOptions.Parse([]).WithSettings(read).IdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), NodeOptions.Parse(["--idle-timeout-seconds", "5"]).WithSettings(read).IdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(10), NodeOptions.Parse([]).WithSettings(NodeSettings.Default()).IdleTimeout);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"format\":\"minnex.node.settings/2\"}")]
    [InlineData("[]")]
    [InlineData("{\"format\":\"minnex.node.settings/1\",\"idleTimeoutSeconds\":-1}")]
    [InlineData("{\"format\":\"minnex.node.settings/1\",\"idleTimeoutSeconds\":1.5}")]
    [InlineData("{\"format\":\"minnex.node.settings/1\",\"idleTimeoutSeconds\":\"60\"}")]
    public void A_wrong_file_is_an_error(string text)
    {
        var root = TestNode.NewRoot();
        File.WriteAllText(Path.Combine(root, NodeSettings.FileName), text);

        Assert.Throws<NodeSettingsException>(() => NodeSettings.Load(root));
    }
}

public class ReleaseVersionTests
{
    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not find Directory.Build.props from test base directory.");
    }

    [Fact]
    public async Task Directory_build_props_and_host_assemblies_report_matching_release_version()
    {
        var propsPath = Path.Combine(FindRepoRoot(), "Directory.Build.props");
        var doc = System.Xml.Linq.XDocument.Load(propsPath);
        var declared = doc.Root?.Elements("PropertyGroup").Elements("Version").Select(e => e.Value).SingleOrDefault();
        Assert.NotNull(declared);
        Assert.Matches(@"^\d+\.\d+\.\d+$", declared!);

        Assert.Equal(declared, NodeHost.Version);
        var parsed = Version.Parse(declared);
        var expected = new Version(parsed.Major, parsed.Minor, parsed.Build, 0);
        Assert.Equal(expected, typeof(NodeHost).Assembly.GetName().Version);
        Assert.Equal(expected, typeof(Minnex.Node.Runtime.ModelCatalog).Assembly.GetName().Version);
        Assert.Equal(expected, typeof(Minnex.Node.Client.NodeApi).Assembly.GetName().Version);
        Assert.Equal(expected, typeof(Tjalve.Minnex.Storage.MinnexPaths).Assembly.GetName().Version);

        // Production CLI --version check and negative CLI flag rejection using isolated scratch folders.
        var scratch = TestNode.NewRoot();
        try
        {
            System.Diagnostics.ProcessStartInfo MakeHostProcess(string flag)
            {
                var info = new System.Diagnostics.ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                info.ArgumentList.Add(typeof(NodeHost).Assembly.Location);
                info.ArgumentList.Add(flag);
                info.Environment["MINNEX_HOME"] = Path.Combine(scratch, "home");
                info.Environment["MINNEX_APPS_DIR"] = Path.Combine(scratch, "apps");
                info.Environment["MINNEX_ARCHIVE_HOME"] = Path.Combine(scratch, "archive");
                info.Environment["MINNEX_SERVICES_DIR"] = Path.Combine(scratch, "services");
                info.Environment["MINNEX_PACKS_DIR"] = Path.Combine(scratch, "packs");
                info.Environment["MINNEX_LOCAL_ROOT"] = Path.Combine(scratch, "local");
                info.Environment.Remove("MINNEX_NODE_HOME");
                return info;
            }

            using var ok = System.Diagnostics.Process.Start(MakeHostProcess("--version"))!;
            var stdout = (await ok.StandardOutput.ReadToEndAsync()).Trim();
            await ok.WaitForExitAsync();
            Assert.Equal(0, ok.ExitCode);
            Assert.Equal(declared, stdout);

            using var bad = System.Diagnostics.Process.Start(MakeHostProcess("--unknown-flag"))!;
            await bad.StandardError.ReadToEndAsync();
            await bad.WaitForExitAsync();
            Assert.Equal(2, bad.ExitCode);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }
}
