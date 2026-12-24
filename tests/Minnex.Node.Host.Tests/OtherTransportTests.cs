using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

public class UnixSocketTransportTests
{
    // Kestrel and .NET support AF_UNIX on Windows 10 and later too, so this runs everywhere.
    [Fact]
    public async Task Health_answers_on_the_unix_socket_and_the_socket_goes_away_after_stop()
    {
        var node = await TestNode.Start(paths => new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State)));
        var socketPath = ((UnixSocketTransport)node.Transport).SocketPath;
        using (var client = node.Client())
        {
            var health = await client.GetFromJsonAsync<JsonElement>("/health");
            Assert.Equal("node", health.GetProperty("app").GetString());
            Assert.Equal(NodeHost.Version, health.GetProperty("version").GetString());
        }
        var record = JsonDocument.Parse(node.RecordText()).RootElement;
        Assert.Equal(NodeHost.Version, record.GetProperty("version").GetString());
        Assert.Equal(socketPath, record.GetProperty("running").GetProperty("socket").GetString());

        await node.App.StopAsync();
        Assert.False(File.Exists(socketPath));
        await node.DisposeAsync();
    }

    [UnixFact]
    public async Task Socket_is_0600()
    {
        await using var node = await TestNode.Start(paths => new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State)));
        _ = node.Endpoint;
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(((UnixSocketTransport)node.Transport).SocketPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(node.Paths.State));
        }
    }

    static string PrivateParent()
    {
        var parent = TestNode.NewRoot();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return parent;
    }

    static string LongState()
    {
        var state = Path.Combine(TestNode.NewRoot(), new string('s', 60), new string('t', 60), "Application Support", "Minnex", "Node");
        Directory.CreateDirectory(state);
        return state;
    }

    [UnixFact]
    public void A_socket_path_that_fits_stays_in_the_state_folder()
    {
        var state = TestNode.NewRoot();
        var path = UnixSocketTransport.NewPath(state, () => throw new InvalidOperationException("not asked"));
        Assert.Equal(state, Path.GetDirectoryName(path));
    }

    [UnixFact]
    public async Task A_long_state_folder_puts_the_socket_in_the_short_private_folder_and_Node_answers_there()
    {
        var parent = PrivateParent();
        var state = LongState();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.Combine(state, "node-12345-0123abcd.sock")) > UnixSocketTransport.MaxPathBytes);

        var path = UnixSocketTransport.NewPath(state, () => UnixSocketTransport.PrivateSubfolder(parent));
        var folder = Path.Combine(parent, UnixSocketTransport.ShortFolderName);
        Assert.Equal(folder, Path.GetDirectoryName(path));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(path) <= UnixSocketTransport.MaxPathBytes);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));

        await using var node = await TestNode.Start(_ => new UnixSocketTransport(path));
        using var client = node.Client();
        var health = await client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("node", health.GetProperty("app").GetString());
        Assert.Equal(path, JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running").GetProperty("socket").GetString());
    }

    [UnixFact]
    public void A_short_folder_that_other_accounts_can_open_is_refused()
    {
        var parent = TestNode.NewRoot();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(parent, (UnixFileMode)Convert.ToInt32("1777", 8));
        Assert.Null(UnixSocketTransport.PrivateSubfolder(parent));
        Assert.False(Directory.Exists(Path.Combine(parent, UnixSocketTransport.ShortFolderName)));
        Assert.Null(UnixSocketTransport.PrivateSubfolder("relative/folder"));
        Assert.Null(UnixSocketTransport.PrivateSubfolder(null));

        var state = LongState();
        var e = Assert.Throws<NodePathException>(() => UnixSocketTransport.NewPath(state, () => UnixSocketTransport.PrivateSubfolder(parent)));
        Assert.Contains("longer than", e.Message);
    }

    [Fact]
    public void A_stale_socket_file_is_removed_before_listening()
    {
        var root = TestNode.NewRoot();
        var stale = Path.Combine(root, "node.sock");
        File.WriteAllText(stale, "");

        new UnixSocketTransport(stale).Configure(WebApplication.CreateSlimBuilder());

        Assert.False(File.Exists(stale));
        Directory.Delete(root, true);
    }
}

public class LoopbackTokenTransportTests
{
    static Task<TestNode> Start() => TestNode.Start(paths => new LoopbackTokenTransport(paths.State));

    [Fact]
    public async Task Record_has_url_and_token_file_and_the_token_is_32_bytes()
    {
        await using var node = await Start();
        var running = JsonDocument.Parse(node.RecordText()).RootElement.GetProperty("running");

        Assert.Matches(@"^http://127\.0\.0\.1:[0-9]{1,5}$", running.GetProperty("url").GetString());
        var token = File.ReadAllText(running.GetProperty("tokenFile").GetString()!);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        Assert.False(running.TryGetProperty("socket", out _));
    }

    [Fact]
    public async Task Health_needs_no_token_but_v1_does()
    {
        await using var node = await Start();
        using var client = node.Client();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var refused = await client.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("unauthorized", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ((LoopbackTokenTransport)node.Transport).Token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/status")).StatusCode);
    }

    [Fact]
    public async Task Another_host_header_gives_421_also_on_health()
    {
        await using var node = await Start();
        using var client = node.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = "evil.example";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
    }

    [Fact]
    public async Task Another_origin_gives_403_and_a_non_json_body_415()
    {
        await using var node = await Start();
        using var client = node.Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ((LoopbackTokenTransport)node.Transport).Token);

        using var fromPage = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        fromPage.Headers.Add("Origin", "http://127.0.0.1:1");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(fromPage)).StatusCode);

        var text = await client.PostAsync("/v1/status", new StringContent("hi", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
    }

    [Fact]
    public async Task Token_file_is_removed_after_stop()
    {
        var node = await Start();
        var tokenFile = ((LoopbackTokenTransport)node.Transport).TokenFile;
        Assert.True(File.Exists(tokenFile));

        await node.App.StopAsync();

        Assert.False(File.Exists(tokenFile));
        await node.DisposeAsync();
    }
}
