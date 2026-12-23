// A small program on Minnex.Node.Client: it makes sure that Minnex Node runs and reads its status, or starts a headless
// Minnex tool over MCP and lists its tools. It uses the folders of this user, or those that the environment names
// (LOCALAPPDATA, MINNEX_HOME, MINNEX_APPS_DIR, MINNEX_SERVICES_DIR).
//
//   ensure-node                     ensureNode, then GET /v1/status
//   ensure-node --hold-lease <s>    also hold a GPU lease for s seconds (renewed), to show a drain
//   ensure-node --app contacts      ensureApp, then tools/list
//   ensure-node --app contacts --call contacts.sources.list    and run one capability
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;

var log = (string line) => Console.WriteLine($"  launcher: {line}");
var app = Arg("--app");
try
{
    if (app is not null)
    {
        var watch = Stopwatch.StartNew();
        await using var tool = await AppLauncher.EnsureAppAsync(app);
        Console.WriteLine($"ensureApp {app}: started {tool.Command.Command} {string.Join(' ', tool.Command.Args)} (process {tool.Pid}) in {watch.ElapsedMilliseconds} ms");
        Console.WriteLine($"server: {tool.Server?["serverInfo"]?.ToJsonString()}");
        var tools = await tool.ListToolsAsync();
        Console.WriteLine($"tools/list: {tools.Count} tools");
        foreach (var t in tools) Console.WriteLine($"  {t["name"]}");
        if (Arg("--call") is { } capability)
            Console.WriteLine($"{capability}: {(await tool.CallAsync(capability))?.ToJsonString()}");
        return 0;
    }

    var started = Stopwatch.StartNew();
    using var node = await NodeApi.EnsureNodeAsync(new LauncherOptions { Log = log });
    var launch = node.Launch!;
    Console.WriteLine($"ensureNode: {launch.Action} in {started.ElapsedMilliseconds} ms; Node {launch.Record.Version}, process {launch.Record.Running!.Pid}" +
        (launch.Started is { } copy ? $"; started {copy.Command}" : "") +
        (launch.DrainedPid is { } old ? $"; process {old} ({launch.DrainedVersion}) drains" : ""));
    var status = await node.GetStatusAsync();
    Console.WriteLine($"GET /v1/status: {JsonSerializer.Serialize(status, NodeClientJson.Options)}");

    if (Arg("--hold-lease") is { } seconds)
    {
        var lease = await node.CreateLeaseAsync(new LeaseRequest { App = "photos", Function = "photos.library-analysis", Lane = LaneValues.Background, Device = "gpu", MemoryBytes = 1_000_000 });
        Console.WriteLine($"lease {lease.Lease.Id}: {lease.Lease.State} on {lease.Lease.Device}");
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(int.Parse(seconds));
        // The same client renews the lease (it stays at the Node that gave it) and asks for new work each round: a short
        // CPU lease, which a draining Node refuses, so the client follows the newer copy.
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            var renewed = await node.RenewLeaseAsync(lease.Lease.Id);
            var work = await node.CreateLeaseAsync(new LeaseRequest { App = "photos", Function = "photos.thumbnail", Lane = LaneValues.Interactive, Device = "cpu", MemoryBytes = 1000 });
            var now = await node.GetStatusAsync();
            await node.ReleaseLeaseAsync(work.Lease.Id);
            Console.WriteLine($"lease {lease.Lease.Id} renewed: {renewed.Lease.State}; new work {work.Lease.Id} granted by Node {now.Version} (leases there {now.Leases}), released");
        }
        var ended = await node.ReleaseLeaseAsync(lease.Lease.Id);
        Console.WriteLine($"lease {lease.Lease.Id} released: {ended.Lease.State}");
    }
    return 0;
}
catch (NodeApiException e)
{
    Console.Error.WriteLine($"{e.Code}: {e.Message}{(e.Hint is null ? "" : $" {e.Hint}")}");
    return 1;
}

string? Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
