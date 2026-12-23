using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Minnex.Node.Host.Tests;

[SupportedOSPlatform("windows")]
public class DrainTests
{
    static readonly object LeaseBody = new { app = "photos", function = "photos.library-analysis", lane = "background", device = "gpu", memoryBytes = 1000 };

    static Task WhenStopped(TestNode node)
    {
        var stopped = new TaskCompletionSource();
        node.App.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopped.TrySetResult());
        return stopped.Task;
    }

    [WindowsFact]
    public async Task A_drain_gives_up_the_lock_refuses_new_work_serves_its_lease_and_stops_when_nothing_is_held()
    {
        var released = 0;
        await using var node = await TestNode.StartOnPipe(releaseInstance: () => Interlocked.Increment(ref released));
        var stopped = WhenStopped(node);
        using var client = node.Client();
        var lease = await (await client.PostAsJsonAsync("/v1/leases", LeaseBody)).Content.ReadFromJsonAsync<JsonElement>();
        var leaseId = lease.GetProperty("lease").GetProperty("id").GetString();

        var drain = await client.PostAsync("/v1/drain", null);
        var body = await drain.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.Accepted, drain.StatusCode);
        Assert.True(body.GetProperty("draining").GetBoolean());
        Assert.Equal(Environment.ProcessId, body.GetProperty("pid").GetInt32());
        Assert.Equal(NodeHost.Version, body.GetProperty("version").GetString());
        Assert.Equal(1, body.GetProperty("held").GetInt32());
        Assert.Equal(1, released);

        Assert.Equal("draining", (await client.GetFromJsonAsync<JsonElement>("/health")).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync("/v1/drain", null)).StatusCode);
        Assert.Equal(1, released);

        var refused = await client.PostAsJsonAsync("/v1/leases", LeaseBody);
        var error = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("draining", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("node.json", error.GetProperty("error").GetProperty("hint").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/v1/nothing")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/v1/leases/{leaseId}/renew", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/v1/leases/{leaseId}")).StatusCode);
        Assert.False(stopped.IsCompleted);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/v1/leases/{leaseId}")).StatusCode);

        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [WindowsFact]
    public async Task A_drain_stops_after_the_drain_time_with_work_held_and_never_writes_the_record_again()
    {
        await using var node = await TestNode.StartOnPipe(new NodeOptions { DrainTimeout = TimeSpan.FromMilliseconds(500) });
        var stopped = WhenStopped(node);
        using var client = node.Client();
        await client.PostAsJsonAsync("/v1/leases", LeaseBody);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync("/v1/drain", null)).StatusCode);
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        await node.App.StopAsync();

        // The record belongs to the newer copy now: this Node does not set running to null.
        var record = JsonNode.Parse(node.RecordText())!;
        Assert.Equal(Environment.ProcessId, record["running"]!["pid"]!.GetValue<int>());
    }

    [WindowsFact]
    public async Task A_stopping_node_leaves_a_record_alone_that_names_another_process()
    {
        await using var node = await TestNode.StartOnPipe();
        var path = TestNode.RecordPath(node.Paths);
        var other = JsonNode.Parse(node.RecordText())!;
        other["running"]!["pid"] = 4242;
        File.WriteAllText(path, other.ToJsonString());
        await node.App.StopAsync();
        Assert.Equal(4242, JsonNode.Parse(node.RecordText())!["running"]!["pid"]!.GetValue<int>());
    }

    [WindowsFact]
    public async Task A_stopping_node_sets_its_own_record_to_stopped()
    {
        await using var node = await TestNode.StartOnPipe();
        await node.App.StopAsync();
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running").ValueKind);
    }
}

public class DrainRulesTests
{
    [Theory]
    [InlineData("GET", "/health", true)]
    [InlineData("GET", "/v1/status", true)]
    [InlineData("POST", "/v1/drain", true)]
    [InlineData("GET", "/v1/leases/ls_1", true)]
    [InlineData("DELETE", "/v1/leases/ls_1", true)]
    [InlineData("POST", "/v1/leases/ls_1/renew", true)]
    [InlineData("GET", "/v1/leases/ls_1/events", true)]
    [InlineData("POST", "/v1/leases", false)]
    [InlineData("POST", "/v1/leases/ls_1", false)]
    [InlineData("GET", "/v1/leases/ls_1/other", false)]
    [InlineData("POST", "/v1/run", false)]
    [InlineData("POST", "/v1/health", false)]
    [InlineData("GET", "/v1/capabilities", false)]
    public void Serves_only_health_status_the_drain_and_its_leases(string method, string path, bool allowed) =>
        Assert.Equal(allowed, NodeDrain.AllowedWhileDraining(method, path));

    [Fact]
    public void Parses_the_drain_time()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), NodeOptions.Parse([]).DrainTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), NodeOptions.Parse(["--drain-timeout-seconds", "5"]).DrainTimeout);
        Assert.Throws<ArgumentException>(() => NodeOptions.Parse(["--drain-timeout-seconds", "x"]));
    }
}
