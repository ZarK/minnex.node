using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// The GPU lease of node-api.md. The fixtures are copied from minnex.core contracts/fixtures/node on branch
/// w1/contracts (5dc34de).
/// </summary>
public class LeaseTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 16, 20, 0, 0, TimeSpan.Zero);

    static (LeaseBroker Broker, ManualTime Time, IdleTracker Idle) NewBroker(IReadOnlyList<NodeDevice>? devices = null)
    {
        var time = new ManualTime(Start);
        var idle = new IdleTracker(time);
        return (new LeaseBroker(time, idle, () => devices ?? TestNode.Devices), time, idle);
    }

    static LeaseRequest Background(string app = "photos", string device = "gpu") =>
        new(app, $"{app}.library-analysis", "background", device, 3_000_000_000, new LeaseModel("siglip2-base-patch16-224", new string('a', 64)), "import-1");

    static LeaseRequest Of(string lane, string app = "photos") => Background(app) with { Lane = lane };

    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "node", name));

    [Fact]
    public void A_background_lease_gets_the_graphics_adapter()
    {
        var (broker, _, idle) = NewBroker();
        using var _ = broker;

        var lease = broker.Request(Background());

        Assert.Equal("granted", lease.State);
        Assert.Equal("gpu:0", lease.Device);
        Assert.Null(lease.Wait);
        Assert.Null(lease.YieldBy);
        Assert.Equal(Start.UtcDateTime + LeaseBroker.RenewWithin, lease.ExpiresAt);
        Assert.StartsWith("ls_", lease.Id);
        Assert.Equal(1, broker.Active);
        Assert.Equal(1, idle.Held);
    }

    [Fact]
    public void A_second_background_lease_waits_with_its_reason_until_the_first_is_released()
    {
        var (broker, _, idle) = NewBroker();
        using var _ = broker;
        var changes = new List<Lease>();
        broker.Changed += changes.Add;

        var first = broker.Request(Background("photos"));
        var second = broker.Request(Background("studio"));
        var third = broker.Request(Background("finance"));

        Assert.Equal("waiting", second.State);
        Assert.Null(second.Device);
        Assert.Equal("lease-held", second.Wait!.Reason);
        Assert.Equal("photos holds the graphics adapter for photos.library-analysis.", second.Wait.Detail);
        Assert.Equal(0, second.Wait.Ahead);
        Assert.Equal(1, third.Wait!.Ahead);
        Assert.Equal((1, 2), broker.CountsByLane()["background"]);

        var released = broker.Release(first.Id);

        Assert.Equal("ended", released.State);
        Assert.Null(released.Device);
        Assert.Equal("granted", broker.Get(second.Id).State);
        Assert.Equal("gpu:0", broker.Get(second.Id).Device);
        Assert.Equal("studio holds the graphics adapter for studio.library-analysis.", broker.Get(third.Id).Wait!.Detail);
        Assert.Equal(0, broker.Get(third.Id).Wait!.Ahead);
        Assert.Contains(changes, lease => lease.Id == second.Id && lease.State == "granted");
        Assert.Equal(2, idle.Held);
    }

    [Fact]
    public void An_interactive_lease_runs_beside_a_background_lease()
    {
        var (broker, _, _) = NewBroker();
        using var _ = broker;
        broker.Request(Background());

        var search = broker.Request(Of("interactive", "photos"));

        Assert.Equal("granted", search.State);
        Assert.Equal("gpu:0", search.Device);
    }

    [Fact]
    public void Live_work_makes_a_background_lease_yield_and_then_end()
    {
        var (broker, time, _) = NewBroker();
        using var _ = broker;
        var background = broker.Request(Background());
        var waiting = broker.Request(Background("studio"));

        var live = broker.Request(Of("live", "workspace"));

        Assert.Equal("granted", live.State);
        var yielding = broker.Get(background.Id);
        Assert.Equal("yielding", yielding.State);
        Assert.Equal(Start.UtcDateTime + LeaseBroker.YieldWithin, yielding.YieldBy);
        Assert.Equal("live-session", broker.Get(waiting.Id).Wait!.Reason);

        time.Advance(LeaseBroker.YieldWithin);
        broker.Sweep();
        Assert.Equal("ended", broker.Get(background.Id).State);
        Assert.Equal("waiting", broker.Get(waiting.Id).State);

        broker.Release(live.Id);
        Assert.Equal("granted", broker.Get(waiting.Id).State);
    }

    [Fact]
    public async Task Changes_reach_a_subscriber_in_the_order_they_were_made()
    {
        // Thread 1 releases A, which grants B, and stops in a subscriber. Thread 2 then asks for a live lease, which
        // makes B yield. B's subscribers must get granted before yielding, or the app keeps the device.
        var (broker, _, _) = NewBroker();
        using var _ = broker;
        var a = broker.Request(Background("photos"));
        var b = broker.Request(Background("studio"));
        var stopped = new ManualResetEventSlim();
        var go = new ManualResetEventSlim();
        var seen = new List<string>();
        broker.Changed += lease =>
        {
            if (lease.Id == a.Id && lease.State == "ended")
            {
                stopped.Set();
                go.Wait(TimeSpan.FromSeconds(10));
            }
            if (lease.Id == b.Id) lock (seen) seen.Add(lease.State);
        };

        var release = Task.Run(() => broker.Release(a.Id));
        Assert.True(stopped.Wait(TimeSpan.FromSeconds(10)));
        broker.Request(Of("live", "workspace"));
        go.Set();
        await release;

        Assert.Equal(["granted", "yielding"], seen);
        Assert.Equal("yielding", broker.Get(b.Id).State);
    }

    [Fact]
    public void A_live_session_holds_the_device_until_it_closes()
    {
        var (broker, _, _) = NewBroker();
        using var _ = broker;
        var background = broker.Request(Background());

        var hold = broker.HoldLive("gpu:0");
        Assert.Equal("yielding", broker.Get(background.Id).State);
        broker.Release(background.Id);
        var next = broker.Request(Background());
        Assert.Equal("live-session", next.Wait!.Reason);
        Assert.Equal("granted", broker.Request(Of("interactive")).State);

        hold.Dispose();
        hold.Dispose();
        Assert.Equal("granted", broker.Get(next.Id).State);
    }

    [Fact]
    public void A_lease_without_a_renew_for_30_seconds_ends()
    {
        var (broker, time, idle) = NewBroker();
        using var _ = broker;
        var lease = broker.Request(Background());

        time.Advance(TimeSpan.FromSeconds(10));
        var renewed = broker.Renew(lease.Id);
        Assert.Equal(Start.UtcDateTime + TimeSpan.FromSeconds(40), renewed.ExpiresAt);

        time.Advance(TimeSpan.FromSeconds(29));
        broker.Sweep();
        Assert.Equal("granted", broker.Get(lease.Id).State);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("ended", broker.Get(lease.Id).State);
        Assert.Equal(0, idle.Held);
        var gone = Assert.Throws<LeaseException>(() => broker.Renew(lease.Id));
        Assert.Equal((410, "lease_ended"), (gone.Status, gone.Code));
    }

    [Fact]
    public void A_cpu_lease_is_granted_at_once()
    {
        var (broker, _, _) = NewBroker();
        using var _ = broker;
        broker.Request(Background());

        var first = broker.Request(Background("studio", "cpu"));
        var second = broker.Request(Background("finance", "cpu"));

        Assert.Equal(("granted", "cpu"), (first.State, first.Device));
        Assert.Equal(("granted", "cpu"), (second.State, second.Device));
    }

    [Fact]
    public void A_gpu_lease_on_a_machine_without_one_is_refused_with_a_hint()
    {
        var (broker, _, _) = NewBroker([NodeDevices.Cpu]);
        using var _ = broker;

        var refused = Assert.Throws<LeaseException>(() => broker.Request(Background()));

        Assert.Equal((503, "function_unavailable"), (refused.Status, refused.Code));
        Assert.Contains("device cpu", refused.Hint);
    }

    [Theory]
    [InlineData(null, "photos.library-analysis", "background", "gpu")]
    [InlineData("photos", "", "background", "gpu")]
    [InlineData("photos", "photos.library-analysis", "soon", "gpu")]
    [InlineData("photos", "photos.library-analysis", "background", "npu")]
    public void A_wrong_request_is_invalid_input(string? app, string function, string lane, string device)
    {
        var (broker, _, _) = NewBroker();
        using var _ = broker;

        var refused = Assert.Throws<LeaseException>(() => broker.Request(new LeaseRequest(app, function, lane, device, null, null, null)));

        Assert.Equal((400, "invalid_input"), (refused.Status, refused.Code));
    }

    [Fact]
    public void A_pinned_model_needs_a_lowercase_sha256()
    {
        var (broker, _, _) = NewBroker();
        using var _ = broker;

        Assert.Throws<LeaseException>(() => broker.Request(Background() with { Model = new LeaseModel("siglip2-base-patch16-224", "ABC") }));
        Assert.Throws<LeaseException>(() => broker.Request(Background() with { Model = new LeaseModel("", null) }));
        Assert.Equal(404, Assert.Throws<LeaseException>(() => broker.Get("ls_nothing")).Status);
    }

    [Fact]
    public void A_lease_has_the_fields_of_the_contract_fixtures()
    {
        var (broker, time, _) = NewBroker();
        using var _ = broker;
        var request = JsonSerializer.Deserialize<LeaseRequest>(Fixture("lease.request.json"), NodeJson.Options)!;

        var granted = broker.Request(request);
        var grantedJson = JsonNode.Parse(JsonSerializer.Serialize(new LeaseBody(granted), NodeJson.Options))!;
        var fixture = JsonNode.Parse(Fixture("lease-granted.json"))!;
        Assert.Equal(Keys(fixture["lease"]!), Keys(grantedJson["lease"]!));
        Assert.True(JsonNode.DeepEquals(fixture["lease"]!["model"], grantedJson["lease"]!["model"]));

        broker.HoldLive("gpu:0");
        var yielding = JsonNode.Parse(JsonSerializer.Serialize(new LeaseBody(broker.Get(granted.Id)), NodeJson.Options))!;
        Assert.Equal(Keys(JsonNode.Parse(Fixture("lease-yielding.json"))!["lease"]!), Keys(yielding["lease"]!));
        Assert.Equal("yielding", yielding["lease"]!["state"]!.GetValue<string>());

        static string[] Keys(JsonNode lease) => lease.AsObject().Select(pair => pair.Key).ToArray();
    }
}

[SupportedOSPlatform("windows")]
public class LeaseEndpointTests
{
    [WindowsFact]
    public async Task A_lease_is_asked_for_renewed_watched_and_released_over_the_pipe()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();
        var request = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "node", "lease.request.json"));

        var created = await client.PostAsync("/v1/leases", new StringContent(request, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var lease = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lease");
        var id = lease.GetProperty("id").GetString()!;
        Assert.Equal("granted", lease.GetProperty("state").GetString());
        Assert.Equal("gpu:0", lease.GetProperty("device").GetString());
        Assert.Equal(JsonValueKind.Null, lease.GetProperty("wait").ValueKind);

        var status = await client.GetFromJsonAsync<JsonElement>("/v1/status");
        Assert.Equal(1, status.GetProperty("leases").GetInt32());
        Assert.Equal(1, status.GetProperty("lanes").GetProperty("background").GetProperty("running").GetInt32());
        Assert.Equal(["cpu", "gpu:0"], status.GetProperty("devices").EnumerateArray().Select(device => device.GetProperty("id").GetString()));

        var renewed = await client.PostAsync($"/v1/leases/{id}/renew", null);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);

        using var events = await client.GetAsync($"/v1/leases/{id}/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", events.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await events.Content.ReadAsStreamAsync());
        Assert.Equal("event: lease", await reader.ReadLineAsync());
        Assert.Contains("\"granted\"", await reader.ReadLineAsync());
        await reader.ReadLineAsync();

        var released = await client.DeleteAsync($"/v1/leases/{id}");
        Assert.Equal("ended", (await released.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lease").GetProperty("state").GetString());
        Assert.Equal("event: lease", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("\"ended\"", await reader.ReadLineAsync());

        var gone = await client.PostAsync($"/v1/leases/{id}/renew", null);
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
        Assert.Equal("lease_ended", (await gone.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>("/v1/status")).GetProperty("leases").GetInt32());
    }

    [WindowsFact]
    public async Task A_wrong_lease_request_gets_the_error_body()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();

        var wrong = await client.PostAsync("/v1/leases", new StringContent("{\"app\":\"photos\"}", Encoding.UTF8, "application/json"));
        var notJson = await client.PostAsync("/v1/leases", new StringContent("{", Encoding.UTF8, "application/json"));
        var missing = await client.GetAsync("/v1/leases/ls_nothing");

        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("invalid_input", (await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, notJson.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
