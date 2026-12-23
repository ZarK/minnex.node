using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Transports;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

/// <summary>A speech engine for tests: it gives one piece of sound, then waits for the test.</summary>
sealed class FakeSpeech : INativeEngine, ISpeechEngine
{
    public readonly SemaphoreSlim Gate = new(0);
    public bool Fails { get; set; }
    public int Running;
    public int Stopped;

    public bool Serves(string capability) => capability == "tts";

    public NativeModel? Model(string modelId, string capability) => modelId == "fake-voice" ? new NativeModel(modelId, "1", new string('c', 64), 1_000, capability) : null;

    public string? DefaultModel(string capability) => "fake-voice";

    public string PackState(string modelId) => "installed";

    public string DeviceFor(string modelId) => "cpu";

    public int Items(string capability, JsonObject? input) => 1;

    public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct) => throw new InvalidOperationException();

    public Task<Transcript> Transcribe(string modelId, float[] samples, int rate, string? language, string lane, CancellationToken ct) => throw new InvalidOperationException();

    public IReadOnlyList<string> Voices(string modelId) => ["fake"];

    public IVoiceStream Listen() => throw new InvalidOperationException();

    public Task Load(string hearingModel, string speakingModel, string lane, CancellationToken ct) => Task.CompletedTask;

    public async IAsyncEnumerable<float[]> Speak(string modelId, string text, string? voice, double speed, string lane, [EnumeratorCancellation] CancellationToken ct)
    {
        Interlocked.Increment(ref Running);
        yield return new float[100];
        try
        {
            await Gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref Stopped);
            throw;
        }
        if (Fails) throw new InvalidOperationException("The voice broke.");
        yield return new float[100];
    }
}

public class SpeechEndpointTests
{
    static Func<NodePaths, INodeTransport> Transport => paths => OperatingSystem.IsWindows()
        ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
        : new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State));

    static async Task<(TestNode Node, HttpClient Client)> Start(FakeSpeech engine)
    {
        var node = await TestNode.Start(Transport, native: engine);
        var client = node.Client();
        var registered = await client.PostAsJsonAsync("/v1/apps/register", new
        {
            app = "notes",
            version = "1.0.0",
            functions = new[] { new { name = "speak", capabilities = new[] { "tts" }, lane = "interactive", runsIn = "node", required = false, packs = new[] { "fake-voice" } } },
        });
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        return (node, client);
    }

    static Task<HttpResponseMessage> Speak(HttpClient client, string text = "Hello", CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/speech") { Content = JsonContent.Create(new { model = "default", input = text }) };
        request.Headers.Add("Minnex-App", "notes");
        request.Headers.Add("Minnex-Function", "notes.speak");
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Two_calls_speak_at_the_same_time()
    {
        var engine = new FakeSpeech();
        var (node, client) = await Start(engine);
        await using (node)
        using (client)
        {
            var calls = new[] { Speak(client), Speak(client) };
            await Until(() => Volatile.Read(ref engine.Running) == 2);
            engine.Gate.Release(2);
            foreach (var response in await Task.WhenAll(calls))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(44 + 400, (await response.Content.ReadAsByteArrayAsync()).Length);
            }
        }
    }

    [Fact]
    public async Task A_client_that_leaves_stops_the_work()
    {
        var engine = new FakeSpeech();
        var (node, client) = await Start(engine);
        await using (node)
        using (client)
        {
            (await Speak(client)).Dispose();
            await Until(() => Volatile.Read(ref engine.Stopped) == 1);
        }
    }

    [Fact]
    public async Task Sound_that_stops_half_way_breaks_the_stream()
    {
        var engine = new FakeSpeech { Fails = true };
        var (node, client) = await Start(engine);
        await using (node)
        using (client)
        {
            using var response = await Speak(client);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            engine.Gate.Release();
            await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Text_of_many_hours_is_refused()
    {
        var engine = new FakeSpeech();
        var (node, client) = await Start(engine);
        await using (node)
        using (client)
        {
            using var response = await Speak(client, new string('a', 50_001));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(0, engine.Running);
        }
    }
}
