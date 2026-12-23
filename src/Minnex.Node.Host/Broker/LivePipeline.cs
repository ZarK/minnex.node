using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// Node's own live pipeline (W2.5), with the events of the relay (node-api.md, Sessions and realtime). Silero finds the
/// turns in the app's audio, Whisper reads a turn when it ends, the chat route of the app answers as a stream, and Kokoro
/// speaks the answer sentence by sentence. Speech that starts during an answer cancels it at once. It needs no realtime
/// backend: any chat backend works.
/// </summary>
sealed partial class LivePipeline
{
    const int InputRate = 24000;
    const int HearingRate = 16000;
    const int WindowMs = SileroVoiceActivity.Window * 1000 / HearingRate;

    /// <summary>Windows of speech before a turn starts, so that a click does not stop an answer.</summary>
    const int WindowsToStart = 2;

    /// <summary>A turn ends when the voice falls this far under the threshold for the time of silence.</summary>
    const float Release = 0.15f;

    const int MostTurnSeconds = 120;
    const int MostHistory = 40;
    const int MostMessageBytes = 32 << 20;

    /// <summary>200 ms of sound in each audio event.</summary>
    const int DeltaSamples = InputRate / 5;

    const string Lane = "live";
    static readonly TimeSpan ChatWait = TimeSpan.FromSeconds(60);
    static readonly TimeSpan CloseWithin = TimeSpan.FromSeconds(2);

    readonly NodeBroker _broker;
    readonly ISpeechEngine _speech;
    readonly TimeProvider _time;
    readonly WebSocket _socket;
    readonly LiveSessions.Session _session;
    readonly LiveTarget _target;
    readonly IVoiceStream _voice;

    readonly Channel<Outgoing> _out = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    readonly CancellationTokenSource _ended = new();
    readonly CancellationTokenSource _broken = new();
    readonly object _gate = new();
    readonly List<JsonObject> _history = [];
    string? _frame;

    string? _instructions;
    string? _voiceName;
    string? _language;
    bool _speaks = true;
    bool _detects = true;
    float _threshold = 0.55f;
    int _prefixMs = 300;
    int _silenceMs = 700;
    bool _createsResponse = true;
    bool _interrupts = true;

    // The hearing state belongs to the read loop.
    readonly List<float> _heard = [];
    readonly List<float> _toResample = [];
    double _resampleAt;
    readonly float[] _window = new float[SileroVoiceActivity.Window];
    int _windowFill;
    long _windows;
    int _rising;
    int _quietMs;
    bool _speaking;
    string _item = Ids.New("it");

    Task<bool> _hearing = Task.FromResult(false);
    CancellationTokenSource? _answer;
    Task _answering = Task.CompletedTask;

    public LivePipeline(NodeBroker broker, ISpeechEngine speech, IVoiceStream voice, TimeProvider time, WebSocket socket, LiveSessions.Session session, LiveTarget target)
    {
        _broker = broker;
        _speech = speech;
        _time = time;
        _socket = socket;
        _session = session;
        _target = target;
        _instructions = session.Instructions;
        _voiceName = session.Voice;
        _voice = voice;
    }

    /// <summary>A frame for the app; a response drops its frames when it is cancelled.</summary>
    readonly record struct Outgoing(byte[]? Data, CancellationToken Drop);

    public async Task Run(CancellationToken stop)
    {
        var writing = Write();
        using var stopped = stop.Register(Close);
        Emit("session.created", new JsonObject { ["session"] = Settings() });
        // A failure here comes back in the first turn that needs the model.
        _ = _speech.Load(_target.Hearing.ModelId, _target.Speaking.ModelId, Lane, _ended.Token).ContinueWith(load => load.Exception, TaskScheduler.Default);
        try
        {
            await Read();
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            // The app went away.
        }
        catch (Exception e)
        {
            // The turn finder failed: the session cannot go on, and the app hears why before the socket closes.
            EmitError("session_failed", e.Message);
        }
        _ended.Cancel();
        CancelAnswer();
        await Task.WhenAll(_answering, _hearing);
        Close();
        await writing;
    }

    /// <summary>Sends the close frame after what is queued. A side that does not answer loses its socket soon after.</summary>
    void Close()
    {
        _out.Writer.TryWrite(new Outgoing(null, default));
        _broken.CancelAfter(CloseWithin);
    }

    async Task Write()
    {
        try
        {
            await foreach (var frame in _out.Reader.ReadAllAsync(_broken.Token))
            {
                if (frame.Drop.IsCancellationRequested) continue;
                if (frame.Data is null)
                {
                    if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "The session ended.", _broken.Token);
                    return;
                }
                await _socket.SendAsync(frame.Data, WebSocketMessageType.Text, true, _broken.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            // The app went away; the read loop ends too.
            _broken.Cancel();
        }
    }

    void Emit(string type, JsonObject? fields = null, CancellationToken drop = default)
    {
        var message = fields ?? [];
        message["type"] = type;
        message["event_id"] = Ids.New("ev");
        _out.Writer.TryWrite(new Outgoing(Encoding.UTF8.GetBytes(message.ToJsonString()), drop));
    }

    void EmitError(string code, string message) =>
        Emit("error", new JsonObject { ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["code"] = code, ["message"] = message } });

    JsonObject Settings() => new()
    {
        ["id"] = _session.Id,
        ["type"] = "realtime",
        ["model"] = "minnex-node",
        ["instructions"] = _instructions,
        ["output_modalities"] = new JsonArray(_speaks ? "audio" : "text"),
        ["audio"] = new JsonObject
        {
            ["input"] = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = InputRate },
                ["transcription"] = new JsonObject { ["model"] = _target.Hearing.ModelId, ["language"] = _language },
                ["turn_detection"] = _detects ? new JsonObject
                {
                    ["type"] = "server_vad",
                    ["threshold"] = _threshold,
                    ["prefix_padding_ms"] = _prefixMs,
                    ["silence_duration_ms"] = _silenceMs,
                    ["create_response"] = _createsResponse,
                    ["interrupt_response"] = _interrupts,
                } : null,
            },
            ["output"] = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = InputRate },
                ["voice"] = _voiceName ?? KokoroVoice.DefaultVoice,
            },
        },
    };

    async Task Read()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await _socket.ReceiveAsync(buffer.AsMemory(), _broken.Token);
            if (part.MessageType == WebSocketMessageType.Close) return;
            if (message.Length + part.Count > MostMessageBytes)
            {
                EmitError("message_too_large", $"An event must be at most {MostMessageBytes >> 20} MB.");
                message.SetLength(0);
                while (!part.EndOfMessage) part = await _socket.ReceiveAsync(buffer.AsMemory(), _broken.Token);
                continue;
            }
            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage) continue;
            var text = part.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length) : null;
            message.SetLength(0);
            await Handle(text);
        }
    }

    async Task Handle(string? text)
    {
        try
        {
            if ((text is null ? null : JsonNode.Parse(text) as JsonObject) is not { } message)
            {
                EmitError("invalid_event", "An event is a JSON object in a text frame.");
                return;
            }
            var type = (message["type"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null;
            switch (type)
            {
                case "session.update":
                    Update(message["session"] as JsonObject);
                    Emit("session.updated", new JsonObject { ["session"] = Settings() });
                    break;
                case "input_audio_buffer.append":
                    Hear(Samples((string?)message["audio"]));
                    break;
                case "input_audio_buffer.commit":
                    if (_heard.Count == 0) throw new ArgumentException("The audio buffer is empty.");
                    EndTurn(respond: false);
                    break;
                case "input_audio_buffer.clear":
                    ClearAudio();
                    break;
                case "conversation.item.create":
                    AddItem(message["item"] as JsonObject);
                    break;
                case "response.create":
                    StartAnswer(needsWords: false);
                    break;
                case "response.cancel":
                    CancelAnswer();
                    break;
                default:
                    EmitError("unknown_event", $"Minnex Node does not take the event {type}.");
                    break;
            }
        }
        catch (JsonException)
        {
            EmitError("invalid_event", "An event is a JSON object in a text frame.");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or InvalidCastException)
        {
            EmitError("invalid_event", e.Message);
        }
    }

    void Update(JsonObject? session)
    {
        if (session is null) throw new ArgumentException("session.update needs a session.");
        if (session.ContainsKey("instructions")) _instructions = (string?)session["instructions"];
        if (session["output_modalities"] is JsonArray modalities) _speaks = modalities.Any(m => (string?)m == "audio");
        if (session["audio"] is not JsonObject audio) return;
        if (audio["output"]?["voice"] is JsonValue voice) _voiceName = (string?)voice;
        if (audio["input"] is not JsonObject input) return;
        if (input["transcription"] is JsonObject transcription && transcription.ContainsKey("language")) _language = (string?)transcription["language"];
        if (!input.ContainsKey("turn_detection")) return;
        if (input["turn_detection"] is not JsonObject turns)
        {
            _detects = false;
            return;
        }
        _detects = true;
        if (turns["threshold"] is JsonValue threshold) _threshold = Math.Clamp((float)threshold, 0.05f, 1f);
        if (turns["prefix_padding_ms"] is JsonValue prefix) _prefixMs = Math.Clamp((int)prefix, 0, 5000);
        if (turns["silence_duration_ms"] is JsonValue silence) _silenceMs = Math.Clamp((int)silence, 100, 10000);
        if (turns["create_response"] is JsonValue creates) _createsResponse = (bool)creates;
        if (turns["interrupt_response"] is JsonValue interrupts) _interrupts = (bool)interrupts;
    }

    /// <summary>16-bit PCM in base64 as samples from -1 to 1.</summary>
    static float[] Samples(string? audio)
    {
        var bytes = Convert.FromBase64String(audio ?? throw new ArgumentException("audio is required."));
        var samples = new float[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
        return samples;
    }

    /// <summary>Takes a long append in parts of about a window, so that the turn buffer stays with the window that the turn finder is at.</summary>
    void Hear(float[] samples)
    {
        const int Part = SileroVoiceActivity.Window * InputRate / HearingRate;
        for (var at = 0; at < samples.Length; at += Part) HearPart(samples[at..Math.Min(at + Part, samples.Length)]);
    }

    void HearPart(float[] samples)
    {
        _heard.AddRange(samples);
        if (_heard.Count > MostTurnSeconds * InputRate)
        {
            if (_detects) EndTurn(_createsResponse);
            else _heard.RemoveRange(0, _heard.Count - MostTurnSeconds * InputRate);
        }
        if (!_detects) return;
        _toResample.AddRange(samples);
        while (_resampleAt + 1 < _toResample.Count)
        {
            var low = (int)_resampleAt;
            var part = (float)(_resampleAt - low);
            _window[_windowFill++] = _toResample[low] * (1 - part) + _toResample[low + 1] * part;
            _resampleAt += (double)InputRate / HearingRate;
            if (_windowFill < _window.Length) continue;
            _windowFill = 0;
            Step(_voice.Probability(_window));
        }
        var done = Math.Min((int)_resampleAt, _toResample.Count);
        _toResample.RemoveRange(0, done);
        _resampleAt -= done;
    }

    /// <summary>One window of the voice: a turn starts, goes on, or ends.</summary>
    void Step(float probability)
    {
        _windows++;
        if (_speaking)
        {
            _quietMs = probability < Math.Max(_threshold - Release, _threshold / 2) ? _quietMs + WindowMs : 0;
            if (_quietMs >= _silenceMs) EndTurn(_createsResponse);
            return;
        }
        _rising = probability >= _threshold ? _rising + 1 : 0;
        if (_rising < WindowsToStart)
        {
            // Outside a turn only the prefix stays.
            var keep = (_prefixMs + WindowsToStart * WindowMs) * InputRate / 1000;
            if (_heard.Count > keep) _heard.RemoveRange(0, _heard.Count - keep);
            return;
        }
        _speaking = true;
        _rising = 0;
        _quietMs = 0;
        Emit("input_audio_buffer.speech_started", new JsonObject { ["audio_start_ms"] = _windows * WindowMs, ["item_id"] = _item });
        if (_interrupts) CancelAnswer();
    }

    void EndTurn(bool respond)
    {
        var samples = _heard.ToArray();
        _heard.Clear();
        if (_speaking) Emit("input_audio_buffer.speech_stopped", new JsonObject { ["audio_end_ms"] = _windows * WindowMs, ["item_id"] = _item });
        _speaking = false;
        _quietMs = 0;
        var item = _item;
        _item = Ids.New("it");
        var before = _hearing;
        // Turns are read in order, also when a person speaks again before the last one is read.
        _hearing = Task.Run(() => Read(before, samples, item));
        if (respond) StartAnswer(needsWords: true);
    }

    async Task<bool> Read(Task before, float[] samples, string item)
    {
        await before;
        try
        {
            var heard = await _speech.Transcribe(_target.Hearing.ModelId, samples, InputRate, _language, Lane, _ended.Token);
            Emit("conversation.item.input_audio_transcription.completed", new JsonObject { ["item_id"] = item, ["content_index"] = 0, ["transcript"] = heard.Text });
            if (heard.Text.Length == 0) return false;
            Remember(new JsonObject { ["role"] = "user", ["content"] = heard.Text });
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            EmitError("transcription_failed", e.Message);
            return false;
        }
    }

    void ClearAudio()
    {
        _heard.Clear();
        _speaking = false;
        _rising = 0;
        _quietMs = 0;
    }

    void Remember(JsonObject message)
    {
        lock (_gate)
        {
            _history.Add(message);
            if (_history.Count > MostHistory) _history.RemoveRange(0, _history.Count - MostHistory);
        }
    }

    /// <summary>A message of text, or a camera frame, which the next answer sees until a newer frame comes.</summary>
    void AddItem(JsonObject? item)
    {
        if (item?["content"] is not JsonArray content) throw new ArgumentException("item needs content.");
        var role = (string?)item["role"] ?? "user";
        if (role is not ("user" or "system" or "assistant")) throw new ArgumentException($"The role {role} is not taken.");
        var text = new StringBuilder();
        foreach (var part in content.OfType<JsonObject>())
        {
            switch ((string?)part["type"])
            {
                case "input_text" or "text" or "output_text":
                    text.Append((string?)part["text"]);
                    break;
                case "input_image":
                    if (!_session.Modalities.Contains("image")) throw new ArgumentException("The session was prepared without the modality image.");
                    var url = (string?)part["image_url"];
                    if (url?.StartsWith("data:image/", StringComparison.Ordinal) != true) throw new ArgumentException("image_url must be a data URL of an image.");
                    lock (_gate) _frame = url;
                    break;
                default:
                    throw new ArgumentException($"Content of the type {(string?)part["type"]} is not taken.");
            }
        }
        if (text.Length > 0) Remember(new JsonObject { ["role"] = role, ["content"] = text.ToString() });
    }

    void StartAnswer(bool needsWords)
    {
        CancelAnswer();
        var answer = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token);
        var hearing = _hearing;
        _answer = answer;
        var before = _answering;
        _answering = Task.Run(async () =>
        {
            await before;
            await Answer(hearing, needsWords, answer.Token);
        });
    }

    /// <summary>True when the last words of the conversation are the user's. A cough can stop an answer and say nothing itself.</summary>
    bool Unanswered()
    {
        lock (_gate) return _history.Count > 0 && (string?)_history[^1]["role"] == "user";
    }

    void CancelAnswer() => _answer?.Cancel();

    async Task Answer(Task<bool> hearing, bool needsWords, CancellationToken cancel)
    {
        var id = Ids.New("rs");
        var created = false;
        var status = "completed";
        var said = new StringBuilder();
        var pending = new StringBuilder();
        var sentences = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        var speaking = Task.CompletedTask;
        try
        {
            await hearing.WaitAsync(cancel);
            if (needsWords && !Unanswered()) return;
            Emit("response.created", new JsonObject { ["response"] = new JsonObject { ["id"] = id, ["status"] = "in_progress" } }, cancel);
            created = true;
            if (_speaks) speaking = Speak(sentences.Reader, id, cancel);
            await Chat(delta =>
            {
                lock (said) said.Append(delta);
                Emit(_speaks ? "response.output_audio_transcript.delta" : "response.output_text.delta", new JsonObject { ["response_id"] = id, ["delta"] = delta }, cancel);
                pending.Append(delta);
                if (LastSentenceEnd(pending) is var end and > 0)
                {
                    sentences.Writer.TryWrite(pending.ToString(0, end));
                    pending.Remove(0, end);
                }
            }, cancel);
            if (pending.Length > 0) sentences.Writer.TryWrite(pending.ToString());
            sentences.Writer.TryComplete();
            await speaking;
        }
        catch (OperationCanceledException)
        {
            status = "cancelled";
        }
        catch (Exception e)
        {
            status = "failed";
            EmitError(e is NodeFailure failure ? failure.Code : "response_failed", e.Message);
        }
        finally
        {
            sentences.Writer.TryComplete();
            try
            {
                await speaking;
            }
            catch (Exception e) when (status != "completed" || e is OperationCanceledException)
            {
                // The answer has ended already.
            }
            string words;
            lock (said) words = said.ToString();
            if (words.Length > 0) Remember(new JsonObject { ["role"] = "assistant", ["content"] = words });
            if (created) Emit("response.done", new JsonObject { ["response"] = new JsonObject { ["id"] = id, ["status"] = status } });
        }
    }

    [GeneratedRegex(@"(?<=[.!?…:;])\s|\n", RegexOptions.CultureInvariant | RegexOptions.RightToLeft)]
    private static partial Regex SentenceEnd();

    static int LastSentenceEnd(StringBuilder text)
    {
        var match = SentenceEnd().Match(text.ToString());
        return match.Success ? match.Index + match.Length : 0;
    }

    async Task Speak(ChannelReader<string> sentences, string id, CancellationToken cancel)
    {
        await foreach (var sentence in sentences.ReadAllAsync(cancel))
        {
            if (string.IsNullOrWhiteSpace(sentence)) continue;
            await foreach (var sound in _speech.Speak(_target.Speaking.ModelId, sentence, _voiceName, 1, Lane, cancel).WithCancellation(cancel))
            {
                for (var at = 0; at < sound.Length; at += DeltaSamples)
                {
                    var part = sound.AsSpan(at, Math.Min(DeltaSamples, sound.Length - at));
                    Emit("response.output_audio.delta", new JsonObject { ["response_id"] = id, ["delta"] = Convert.ToBase64String(AudioSamples.Pcm16(part)) }, cancel);
                }
            }
        }
    }

    /// <summary>The conversation so far as chat messages, with the last camera frame on the last message of the user.</summary>
    (JsonArray Messages, bool HasImage) Conversation()
    {
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(_instructions)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = _instructions });
        lock (_gate)
        {
            foreach (var message in _history) messages.Add(message.DeepClone());
            if (_frame is not { } frame) return (messages, false);
            var last = messages.LastOrDefault(m => (string?)m!["role"] == "user") as JsonObject;
            if (last is null) messages.Add(last = new JsonObject { ["role"] = "user", ["content"] = "What do you see?" });
            last["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = (string?)last["content"] },
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = frame } });
            return (messages, true);
        }
    }

    /// <summary>One chat call on the app's chat route, in the live lane, with the text as it comes.</summary>
    async Task Chat(Action<string> text, CancellationToken cancel)
    {
        var (messages, hasImage) = Conversation();
        RegisteredFunction function;
        Target target;
        try
        {
            (function, target) = _broker.Resolver.Resolve(_session.App, _target.Chat, null, hasImage ? "vision" : "chat");
        }
        catch (NodeFailure failure) when (hasImage)
        {
            // Without a server that sees, the conversation goes on without the frame.
            lock (_gate) _frame = null;
            EmitError("frame_dropped", $"The camera frame was not used: {failure.Message}");
            (messages, hasImage) = Conversation();
            (function, target) = _broker.Resolver.Resolve(_session.App, _target.Chat, null, "chat");
        }
        var capability = hasImage ? "vision" : "chat";
        if (target is not BackendTarget backend) throw new NodeFailure(503, "function_unavailable", $"{_target.Chat} has no chat backend.");
        var body = new JsonObject { ["messages"] = messages, ["stream"] = true };
        var pin = new ModelPin(backend.ModelId);
        var item = _broker.Scheduler.Enqueue(new WorkSpec("run", _session.App, function, capability, Lane, null, null, target, 1, null, async (call, ct) =>
        {
            body["model"] = call.Model;
            using var request = new HttpRequestMessage(HttpMethod.Post, call.Url("chat/completions")) { Content = NodeBroker.JsonContent(body) };
            using var response = await call.Send(request, ct, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                NodeBroker.ThrowForStatus(response, await response.Content.ReadAsStringAsync(ct), call);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") break;
                ct.ThrowIfCancellationRequested();
                if (TextOf(data) is { Length: > 0 } delta) text(delta);
            }
            return null;
        }, _time.GetUtcNow().UtcDateTime + ChatWait, () => _broker.Resolver.UrlTarget(function.Id, pin)));
        try
        {
            await item.Completion.WaitAsync(cancel);
        }
        finally
        {
            // Ends a running call when the answer is cancelled, and removes an ended one.
            _broker.Scheduler.CancelOrRemove(item.Id);
        }
        if (item.State != "succeeded") throw item.Error ?? new NodeFailure(500, "internal", "The chat call ended without a result.");
    }

    static string? TextOf(string data)
    {
        try
        {
            return JsonNode.Parse(data)?["choices"]?[0]?["delta"]?["content"] is JsonValue content && content.TryGetValue<string>(out var text) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
