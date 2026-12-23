using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

[SupportedOSPlatform("windows")]
public class PipeHostTests
{
    [WindowsFact]
    public async Task Health_answers_on_the_pipe()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();

        var health = await client.GetFromJsonAsync<JsonElement>("/health");

        Assert.Equal("ok", health.GetProperty("status").GetString());
        Assert.Equal("node", health.GetProperty("app").GetString());
        Assert.Equal(NodeHost.Version, health.GetProperty("version").GetString());
        Assert.Equal(3, health.EnumerateObject().Count());
    }

    [WindowsFact]
    public async Task Status_has_the_fields_of_the_contract()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();

        var status = await client.GetFromJsonAsync<JsonElement>("/v1/status");

        foreach (var field in new[] { "version", "startedAt", "devices", "lanes", "leases", "sessions", "backends" })
            Assert.True(status.TryGetProperty(field, out _), $"missing {field}");
        Assert.EndsWith("Z", status.GetProperty("startedAt").GetString());
        Assert.Equal(["live", "interactive", "background", "idle"], status.GetProperty("lanes").EnumerateObject().Select(p => p.Name));
        Assert.Equal(0, status.GetProperty("lanes").GetProperty("interactive").GetProperty("waiting").GetInt32());
        Assert.Equal("cpu", status.GetProperty("devices")[0].GetProperty("id").GetString());
    }

    [WindowsFact]
    public async Task Unknown_route_gives_the_error_body()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();

        var response = await client.GetAsync("/v1/nothing");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", body.GetProperty("error").GetProperty("code").GetString());
    }

    [WindowsFact]
    public async Task App_record_names_the_pipe_while_running_and_null_after_stop()
    {
        var node = await TestNode.StartOnPipe();
        var pipe = (NamedPipeTransport)node.Transport;

        var running = JsonDocument.Parse(node.RecordText()).RootElement;
        Assert.Equal("minnex.app/1", running.GetProperty("format").GetString());
        Assert.Equal("node", running.GetProperty("app").GetString());
        Assert.Equal("service", running.GetProperty("kind").GetString());
        Assert.Equal(pipe.PipePath, running.GetProperty("running").GetProperty("socket").GetString());
        Assert.Equal(Environment.ProcessId, running.GetProperty("running").GetProperty("pid").GetInt32());
        Assert.False(running.GetProperty("running").TryGetProperty("url", out _));

        await node.App.StopAsync();
        var stopped = JsonDocument.Parse(node.RecordText()).RootElement;
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("running").ValueKind);
        Assert.Empty(Directory.GetFiles(node.Paths.Apps, "*.tmp"));
        await node.DisposeAsync();
    }

    [WindowsFact]
    public async Task Pipe_access_list_denies_network_sign_ins_and_allows_only_the_current_user()
    {
        await using var node = await TestNode.StartOnPipe();
        var pipe = (NamedPipeTransport)node.Transport;
        using var client = new NamedPipeClientStream(".", pipe.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000);

        var security = client.GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        using var me = WindowsIdentity.GetCurrent();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(me.User, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(2, rules.Count);
        Assert.Equal(AccessControlType.Deny, rules[0].AccessControlType);
        Assert.Equal(NamedPipeTransport.NetworkSid, rules[0].IdentityReference);
        Assert.Equal(AccessControlType.Allow, rules[1].AccessControlType);
        Assert.Equal(me.User, rules[1].IdentityReference);
        Assert.Equal(PipeAccessRights.FullControl, rules[1].PipeAccessRights);
    }

    [WindowsFact]
    public async Task Each_start_has_a_new_random_pipe_name_in_the_record()
    {
        var names = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            await using var node = await TestNode.StartOnPipe();
            var socket = JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running").GetProperty("socket").GetString()!;
            Assert.Matches(@"^\\\\\.\\pipe\\minnex-node-[0-9a-f]{32}$", socket);
            names.Add(socket);
        }
        Assert.NotEqual(names[0], names[1]);
    }

    [WindowsFact]
    public async Task App_record_is_readable_only_by_the_current_user()
    {
        await using var node = await TestNode.StartOnPipe();
        var security = new FileInfo(TestNode.RecordPath(node.Paths)).GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();

        using var me = WindowsIdentity.GetCurrent();
        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.Single(rules);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(me.User, rule.IdentityReference);
    }

    [WindowsFact]
    public async Task Launcher_tries_a_new_name_when_the_pipe_exists()
    {
        var root = TestNode.NewRoot();
        var paths = TestNode.PathsIn(root);
        paths.EnsureCreated();
        var taken = NamedPipeTransport.NewPipeName();
        using var squatter = new NamedPipeServerStream(taken, PipeDirection.InOut, 1);
        var names = new Queue<string>([taken, NamedPipeTransport.NewPipeName()]);

        var started = await NodeLauncher.StartAsync(
            () => new NamedPipeTransport(names.Dequeue()),
            t => NodeHost.Build(new NodeOptions(), paths, t, NodeSettings.Load(paths.Data), devices: () => TestNode.Devices, mdnsPacketSink: _ => { }));
        try
        {
            Assert.Empty(names);
            Assert.NotEqual(taken, ((NamedPipeTransport)started.Transport).PipeName);
            var socket = JsonDocument.Parse(File.ReadAllText(TestNode.RecordPath(paths))).RootElement.GetProperty("running").GetProperty("socket").GetString();
            Assert.Equal(((NamedPipeTransport)started.Transport).PipePath, socket);
        }
        finally
        {
            await started.App.StopAsync();
            await started.App.DisposeAsync();
        }
    }

    [WindowsFact]
    public async Task Launcher_stops_after_three_names_in_use()
    {
        var root = TestNode.NewRoot();
        var paths = TestNode.PathsIn(root);
        paths.EnsureCreated();
        var taken = NamedPipeTransport.NewPipeName();
        using var squatter = new NamedPipeServerStream(taken, PipeDirection.InOut, 1);
        var tries = 0;

        await Assert.ThrowsAsync<Microsoft.AspNetCore.Connections.AddressInUseException>(() => NodeLauncher.StartAsync(
            () => { tries++; return new NamedPipeTransport(taken); },
            t => NodeHost.Build(new NodeOptions(), paths, t, NodeSettings.Load(paths.Data), devices: () => TestNode.Devices, mdnsPacketSink: _ => { })));
        Assert.Equal(NodeLauncher.Attempts, tries);
    }

    [WindowsFact]
    public async Task Server_sent_events_arrive_one_by_one()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();

        using var response = await client.GetAsync("/spike/sse?count=3&intervalMs=150", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        var first = await reader.ReadLineAsync();
        var firstAt = DateTime.UtcNow;
        var rest = await reader.ReadToEndAsync();

        Assert.Equal("event: tick", first);
        Assert.True(DateTime.UtcNow - firstAt >= TimeSpan.FromMilliseconds(250), "the events came in one piece");
        Assert.Equal(2, rest.Split("event: tick").Length - 1);
        Assert.Contains("event: done", rest);
    }

    [WindowsFact]
    public async Task WebSocket_echoes_text_and_binary()
    {
        await using var node = await TestNode.StartOnPipe();
        using var invoker = new HttpMessageInvoker(node.Handler());
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://localhost/spike/echo"), invoker, CancellationToken.None);

        var text = Encoding.UTF8.GetBytes("hello over the pipe");
        await socket.SendAsync(text, WebSocketMessageType.Text, true, CancellationToken.None);
        var (type, echoed) = await Receive(socket);
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal(text, echoed);

        var binary = new byte[200_000];
        Random.Shared.NextBytes(binary);
        await socket.SendAsync(binary, WebSocketMessageType.Binary, true, CancellationToken.None);
        (type, echoed) = await Receive(socket);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(binary, echoed);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [WindowsFact]
    public async Task Body_over_32_MiB_is_read_whole()
    {
        await using var node = await TestNode.StartOnPipe();
        using var client = node.Client();
        var body = new byte[40 * 1024 * 1024];

        var response = await client.PostAsync("/spike/body", new ByteArrayContent(body));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body.Length, result.GetProperty("bytes").GetInt64());
    }

    [WindowsFact]
    public async Task Node_stops_by_itself_after_the_idle_timeout()
    {
        await using var node = await TestNode.StartOnPipe(new NodeOptions { IdleTimeout = TimeSpan.FromSeconds(1) });
        using var client = node.Client();
        Assert.True((await client.GetAsync("/health")).IsSuccessStatusCode);

        // The watcher asks the host to stop; RunAsync in Program then stops it, as StopAsync does here.
        var stopping = new TaskCompletionSource();
        node.App.Lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await node.App.StopAsync();

        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running").ValueKind);
    }

    [WindowsFact]
    public async Task An_open_event_stream_keeps_Node_running()
    {
        await using var node = await TestNode.StartOnPipe(new NodeOptions { Spike = true, IdleTimeout = TimeSpan.FromMilliseconds(500) });
        using var client = node.Client();

        // The stream lasts about 2 seconds, four times the idle timeout.
        var events = await client.GetStringAsync("/spike/sse?count=5&intervalMs=500");

        Assert.Contains("event: done", events);
        Assert.False(node.App.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    static async Task<(WebSocketMessageType, byte[])> Receive(ClientWebSocket socket)
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return (result.MessageType, message.ToArray());
        }
    }
}
