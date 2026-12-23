using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Transports;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

/// <summary>Speech for the pipeline tests: loud sound is speech, every turn is heard as <see cref="Heard"/>, and each sentence gives sound.</summary>
sealed class FakeVoices : INativeEngine, ISpeechEngine
{
    public string Heard { get; set; } = "Hello there";
    public int Turns;
    public readonly List<string> Spoken = [];
    public readonly SemaphoreSlim SpeechGate = new(int.MaxValue);
    public bool HoldsSpeech { get; set; }
    public bool Installed { get; set; } = true;
    public string? LastLanguage { get; private set; }
    public float[] LastSamples { get; private set; } = [];
    public bool VoiceFails { get; set; }

    public bool Serves(string capability) => capability is "stt" or "tts";

    public NativeModel? Model(string modelId, string capability) => modelId is "fake-ear" or "fake-voice" ? new NativeModel(modelId, "1", new string('c', 64), 1_000, capability) : null;

    public string? DefaultModel(string capability) => capability == "stt" ? "fake-ear" : "fake-voice";

    public string PackState(string modelId) => Installed ? "installed" : "not-installed";

    public string DeviceFor(string modelId) => "cpu";

    public int Items(string capability, JsonObject? input) => 1;

    public Task<JsonNode?[]> RunBatch(string modelId, string capability, IReadOnlyList<JsonObject> inputs, string lane, CancellationToken ct) => throw new InvalidOperationException();

    public Task<Transcript> Transcribe(string modelId, float[] samples, int rate, string? language, string lane, CancellationToken ct)
    {
        Interlocked.Increment(ref Turns);
        LastLanguage = language;
        LastSamples = samples;
        return Task.FromResult(new Transcript(Heard, "en", samples.Length / (double)rate));
    }

    public IReadOnlyList<string> Voices(string modelId) => ["fake"];

    public async IAsyncEnumerable<float[]> Speak(string modelId, string text, string? voice, double speed, string lane, [EnumeratorCancellation] CancellationToken ct)
    {
        if (voice == "broken") throw new ArgumentException("There is no voice broken.");
        lock (Spoken) Spoken.Add(text);
        yield return new float[7200];
        if (HoldsSpeech) await Task.Delay(Timeout.Infinite, ct);
    }

    public IVoiceStream Listen() => new Loudness(this);

    public Task Load(string hearingModel, string speakingModel, string lane, CancellationToken ct) => Task.CompletedTask;

    sealed class Loudness(FakeVoices voices) : IVoiceStream
    {
        public float Probability(float[] window) =>
            voices.VoiceFails ? throw new DllNotFoundException("The model broke.") : window.Max(Math.Abs) > 0.1f ? 0.9f : 0.02f;
    }
}

public class LivePipelineTests
{
    static Func<NodePaths, INodeTransport> Transport => paths => OperatingSystem.IsWindows()
        ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
        : new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State));

    sealed class Rig : IAsyncDisposable
    {
        public required FakeBackend Backend { get; init; }
        public required TestNode Node { get; init; }
        public required HttpClient Client { get; init; }
        public required FakeVoices Voices { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Node.DisposeAsync();
            await Backend.DisposeAsync();
        }
    }

    static async Task<Rig> Start(bool chat = true, bool vision = true)
    {
        var backend = new FakeBackend { ChatModels = vision ? ["test-chat", "test-vision"] : ["test-chat"] };
        await backend.Start();
        var voices = new FakeVoices();
        var node = await TestNode.Start(Transport, native: voices);
        var client = node.Client();
        var functions = new List<object>
        {
            new { name = "live-voice", capabilities = new[] { "realtime" }, lane = "live", runsIn = "node", required = false, packs = Array.Empty<string>() },
            new { name = "index", capabilities = new[] { "embed.text" }, lane = "background", runsIn = "node", required = false, packs = Array.Empty<string>() },
        };
        if (chat) functions.Add(new { name = "chat", capabilities = new[] { "chat", "vision" }, lane = "interactive", runsIn = "node", required = false, packs = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/v1/apps/register", new { app = "workspace", version = "1.0.0", functions })).StatusCode);
        var added = (JsonObject)JsonNode.Parse(await (await client.PostAsJsonAsync("/v1/backends", new { url = backend.Url, type = "openai" })).Content.ReadAsStringAsync())!;
        await client.PutAsJsonAsync("/v1/routes", new
        {
            @default = new { kind = "auto" },
            functions = new Dictionary<string, object> { ["workspace.index"] = new { kind = "url", backend = (string)added["id"]!, model = "test-embed" } },
        });
        return new Rig { Backend = backend, Node = node, Client = client, Voices = voices };
    }

    sealed class Live(ClientWebSocket socket) : IDisposable
    {
        public readonly List<JsonObject> Events = [];

        public async Task<JsonObject> Next(string type)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[256 * 1024];
            while (true)
            {
                using var message = new MemoryStream();
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer, limit.Token);
                    if (part.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException($"The socket closed before {type}.");
                    message.Write(buffer, 0, part.Count);
                    if (part.EndOfMessage) break;
                }
                var parsed = (JsonObject)JsonNode.Parse(message.ToArray())!;
                Events.Add(parsed);
                if ((string?)parsed["type"] == type) return parsed;
            }
        }

        public Task Send(object message) => socket.SendAsync(JsonContent.Create(message).ReadAsByteArrayAsync().Result, WebSocketMessageType.Text, true, CancellationToken.None);

        public Task Audio(float level, int ms) => Audio((level, ms));

        public Task Audio(params (float Level, int Ms)[] parts)
        {
            var samples = parts.SelectMany(p => Enumerable.Repeat((short)(p.Level * 32767), 24 * p.Ms)).ToArray();
            var bytes = new byte[samples.Length * 2];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            return Send(new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(bytes) });
        }

        public ClientWebSocket Socket => socket;

        public void Dispose() => socket.Dispose();
    }

    static async Task<(Live Live, JsonObject Session)> Open(Rig rig, object? extra = null)
    {
        var response = await rig.Client.PostAsJsonAsync("/v1/sessions/prepare", extra ?? new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio", "image" }, instructions = "Be brief." });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var session = (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["session"]!;
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://localhost{(string)session["url"]!}"), new HttpMessageInvoker(rig.Node.Handler()), CancellationToken.None);
        var live = new Live(socket);
        await live.Next("session.created");
        return (live, session);
    }

    /// <summary>A turn: speech, then more silence than the turn settings ask for.</summary>
    static async Task Say(Live live)
    {
        await live.Audio(0.5f, 500);
        await live.Next("input_audio_buffer.speech_started");
        await live.Audio(0f, 900);
        await live.Next("input_audio_buffer.speech_stopped");
    }

    [Fact]
    public async Task A_turn_is_heard_answered_and_spoken()
    {
        await using var rig = await Start();
        var (live, session) = await Open(rig);
        using (live)
        {
            Assert.Equal("node", (string?)session["pipeline"]);
            Assert.Null(session["backend"]);
            await Say(live);
            var heard = await live.Next("conversation.item.input_audio_transcription.completed");
            Assert.Equal("Hello there", (string?)heard["transcript"]);
            await live.Next("response.created");
            var done = await live.Next("response.done");
            Assert.Equal("completed", (string?)done["response"]!["status"]);

            var words = string.Concat(live.Events.Where(e => (string?)e["type"] == "response.output_audio_transcript.delta").Select(e => (string?)e["delta"]));
            Assert.Equal("Hello there", words);
            var audio = live.Events.Where(e => (string?)e["type"] == "response.output_audio.delta").Sum(e => Convert.FromBase64String((string)e["delta"]!).Length);
            Assert.Equal(14400, audio);
            lock (rig.Voices.Spoken) Assert.Equal("Hello there", string.Concat(rig.Voices.Spoken));

            var messages = rig.Backend.LastChat!["messages"]!.AsArray();
            Assert.Equal("Be brief.", (string?)messages[0]!["content"]);
            Assert.Equal("Hello there", (string?)messages[1]!["content"]);
            Assert.Equal(true, (bool?)rig.Backend.LastChat["stream"]);
        }
    }

    [Fact]
    public async Task The_next_turn_remembers_the_answer()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("response.done");
            await Say(live);
            await live.Next("response.done");
            var roles = rig.Backend.LastChat!["messages"]!.AsArray().Select(m => (string)m!["role"]!).ToArray();
            Assert.Equal(["system", "user", "assistant", "user"], roles);
        }
    }

    [Fact]
    public async Task Speech_during_an_answer_cancels_it_and_its_sound_stops()
    {
        await using var rig = await Start();
        rig.Voices.HoldsSpeech = true;
        var (live, _) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("response.output_audio.delta");
            await live.Audio(0.5f, 200);
            await live.Next("input_audio_buffer.speech_started");
            var done = await live.Next("response.done");
            Assert.Equal("cancelled", (string?)done["response"]!["status"]);
        }
    }

    [Fact]
    public async Task Without_interruption_the_answer_goes_on()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "session.update", session = new { audio = new { input = new { turn_detection = new { type = "server_vad", interrupt_response = false, silence_duration_ms = 200 } } } } });
            var updated = await live.Next("session.updated");
            Assert.Equal(200, (int)updated["session"]!["audio"]!["input"]!["turn_detection"]!["silence_duration_ms"]!);
            await Say(live);
            await live.Next("response.done");
            Assert.DoesNotContain(live.Events, e => (string?)e["response"]?["status"] == "cancelled");
        }
    }

    [Fact]
    public async Task A_cough_that_stops_an_answer_does_not_lose_the_question()
    {
        await using var rig = await Start();
        rig.Backend.Delay = TimeSpan.FromSeconds(2);
        var (live, _) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("response.created");
            rig.Voices.Heard = "";
            await Say(live);
            // The cancelled answer ends between speech_started and speech_stopped, so it can be behind us already.
            while (live.Events.Count(e => (string?)e["type"] == "response.done") < 2) await live.Next("response.done");
            string[] ends = [.. live.Events.Where(e => (string?)e["type"] == "response.done").Select(e => (string)e["response"]!["status"]!)];
            Assert.Equal(["cancelled", "completed"], ends);
            Assert.Equal("Hello there", (string?)rig.Backend.LastChat!["messages"]!.AsArray().Last()!["content"]);
        }
    }

    [Fact]
    public async Task A_long_append_keeps_the_start_of_a_turn()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Audio((0f, 1000), (0.5f, 500), (0f, 900));
            await live.Next("conversation.item.input_audio_transcription.completed");
            Assert.Equal(24 * 500, rig.Voices.LastSamples.Count(s => s > 0.1f));
        }
    }

    [Fact]
    public async Task A_low_threshold_still_ends_a_turn()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "session.update", session = new { audio = new { input = new { turn_detection = new { type = "server_vad", threshold = 0.05 } } } } });
            await live.Next("session.updated");
            await Say(live);
        }
    }

    [Fact]
    public async Task A_broken_turn_finder_says_so_and_closes()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            rig.Voices.VoiceFails = true;
            await live.Audio(0.5f, 500);
            Assert.Contains("The model broke.", (string?)(await live.Next("error"))["error"]!["message"]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => live.Next("nothing"));
        }
    }

    [Fact]
    public async Task A_frame_that_no_server_can_see_is_dropped_and_the_talk_goes_on()
    {
        await using var rig = await Start(vision: false);
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "conversation.item.create", item = new { role = "user", content = new object[] { new { type = "input_text", text = "Look" }, new { type = "input_image", image_url = "data:image/jpeg;base64,AAAA" } } } });
            await live.Send(new { type = "response.create" });
            Assert.Equal("frame_dropped", (string?)(await live.Next("error"))["error"]!["code"]);
            Assert.Equal("completed", (string?)(await live.Next("response.done"))["response"]!["status"]);
            Assert.Equal("Look", (string?)rig.Backend.LastChat!["messages"]!.AsArray().Last()!["content"]);
        }
    }

    [Fact]
    public async Task A_cancel_ends_an_answer()
    {
        await using var rig = await Start();
        rig.Voices.HoldsSpeech = true;
        var (live, _) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("response.output_audio.delta");
            await live.Send(new { type = "response.cancel" });
            Assert.Equal("cancelled", (string?)(await live.Next("response.done"))["response"]!["status"]);
        }
    }

    [Fact]
    public async Task Noise_that_is_heard_as_nothing_gets_no_answer()
    {
        await using var rig = await Start();
        rig.Voices.Heard = "";
        var (live, _) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("conversation.item.input_audio_transcription.completed");
            await live.Send(new { type = "unknown.thing" });
            await live.Next("error");
            Assert.DoesNotContain(live.Events, e => (string?)e["type"] == "response.created");
        }
    }

    [Fact]
    public async Task Without_turn_detection_the_app_commits_and_asks()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "session.update", session = new { audio = new { input = new Dictionary<string, object?> { ["turn_detection"] = null, ["transcription"] = new { language = "nb" } } } } });
            await live.Next("session.updated");
            await live.Audio(0.5f, 500);
            await live.Send(new { type = "input_audio_buffer.commit" });
            await live.Next("conversation.item.input_audio_transcription.completed");
            Assert.Equal("nb", rig.Voices.LastLanguage);
            await live.Send(new { type = "response.create" });
            await live.Next("response.done");
            Assert.DoesNotContain(live.Events, e => (string?)e["type"] == "input_audio_buffer.speech_started");
        }
    }

    [Fact]
    public async Task Cleared_audio_is_not_read()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "session.update", session = new { audio = new { input = new Dictionary<string, object?> { ["turn_detection"] = null } } } });
            await live.Next("session.updated");
            await live.Audio(0.5f, 500);
            await live.Send(new { type = "input_audio_buffer.clear" });
            await live.Send(new { type = "input_audio_buffer.commit" });
            await live.Next("error");
            Assert.Equal(0, rig.Voices.Turns);
        }
    }

    [Fact]
    public async Task A_typed_message_and_a_camera_frame_reach_the_chat()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new
            {
                type = "conversation.item.create",
                item = new
                {
                    type = "message",
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_text", text = "What is this?" },
                        new { type = "input_image", image_url = "data:image/jpeg;base64,AAAA" },
                    },
                },
            });
            await live.Send(new { type = "response.create" });
            await live.Next("response.done");
            var content = rig.Backend.LastChat!["messages"]!.AsArray().Last()!["content"]!.AsArray();
            Assert.Equal("What is this?", (string?)content[0]!["text"]);
            Assert.Equal("data:image/jpeg;base64,AAAA", (string?)content[1]!["image_url"]!["url"]);
        }
    }

    [Fact]
    public async Task A_frame_needs_the_modality()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig, new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" } });
        using (live)
        {
            await live.Send(new { type = "conversation.item.create", item = new { role = "user", content = new object[] { new { type = "input_image", image_url = "data:image/jpeg;base64,AAAA" } } } });
            Assert.Contains("image", (string?)(await live.Next("error"))["error"]!["message"]);
        }
    }

    [Fact]
    public async Task Text_only_answers_have_no_sound()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Send(new { type = "session.update", session = new { output_modalities = new[] { "text" } } });
            await live.Next("session.updated");
            await live.Send(new { type = "conversation.item.create", item = new { role = "user", content = new object[] { new { type = "input_text", text = "Hi" } } } });
            await live.Send(new { type = "response.create" });
            await live.Next("response.done");
            Assert.Contains(live.Events, e => (string?)e["type"] == "response.output_text.delta");
            Assert.DoesNotContain(live.Events, e => (string?)e["type"] == "response.output_audio.delta");
        }
    }

    [Fact]
    public async Task A_failed_voice_is_an_error_and_ends_the_answer()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig, new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" }, voice = "broken" });
        using (live)
        {
            await Say(live);
            await live.Next("error");
            Assert.Equal("failed", (string?)(await live.Next("response.done"))["response"]!["status"]);
        }
    }

    [Fact]
    public async Task A_wrong_event_leaves_the_session_open()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            await live.Socket.SendAsync("not json"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            await live.Next("error");
            await live.Send(new { type = "input_audio_buffer.append", audio = "***" });
            await live.Next("error");
            await live.Send(new { type = "session.update", session = new { instructions = "Still here." } });
            Assert.Equal("Still here.", (string?)(await live.Next("session.updated"))["session"]!["instructions"]);
        }
    }

    [Fact]
    public async Task Ending_the_session_closes_the_socket_during_an_answer()
    {
        await using var rig = await Start();
        rig.Voices.HoldsSpeech = true;
        var (live, session) = await Open(rig);
        using (live)
        {
            await Say(live);
            await live.Next("response.output_audio.delta");
            Assert.Equal(HttpStatusCode.NoContent, (await rig.Client.DeleteAsync($"/v1/sessions/{(string)session["id"]!}")).StatusCode);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                while (true) await live.Next("nothing");
            });
            Assert.Equal(WebSocketCloseStatus.NormalClosure, live.Socket.CloseStatus);
        }
    }

    [Fact]
    public async Task Without_a_chat_function_a_session_says_what_is_missing()
    {
        await using var rig = await Start(chat: false);
        var response = await rig.Client.PostAsJsonAsync("/v1/sessions/prepare", new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("chat function", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_missing_pack_is_named()
    {
        await using var rig = await Start();
        rig.Voices.Installed = false;
        var response = await rig.Client.PostAsJsonAsync("/v1/sessions/prepare", new { app = "workspace", function = "workspace.live-voice", modalities = new[] { "audio" } });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("pack_missing", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Background_work_waits_behind_a_session_on_the_chat_backend()
    {
        await using var rig = await Start();
        var (live, _) = await Open(rig);
        using (live)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/embeddings") { Content = JsonContent.Create(new { model = "default", input = new[] { "text" } }) };
            request.Headers.Add("Minnex-App", "workspace");
            request.Headers.Add("Minnex-Function", "workspace.index");
            var index = rig.Client.SendAsync(request);
            var until = DateTime.UtcNow.AddSeconds(10);
            string? reason = null;
            while (reason != "live-session" && DateTime.UtcNow < until)
            {
                await Task.Delay(30);
                var items = JsonNode.Parse(await rig.Client.GetStringAsync("/v1/queue"))!["items"]!.AsArray();
                reason = (string?)items.FirstOrDefault(i => (string?)i!["function"] == "workspace.index")?["wait"]?["reason"];
            }
            Assert.Equal("live-session", reason);
            await live.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, (await index).StatusCode);
        }
    }
}
