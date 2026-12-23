using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// The OpenAI-compatible subset of node-api.md: <c>/v1/models</c>, <c>/v1/chat/completions</c> (with streaming and
/// image input), <c>/v1/embeddings</c>, <c>/v1/audio/transcriptions</c>, <c>/v1/audio/speech</c>, and the Minnex
/// addition <c>/v1/audio/voices</c>. Every call goes through the scheduler with the scheduling fields from the
/// headers <c>Minnex-App</c>, <c>Minnex-Function</c>, <c>Minnex-Lane</c> and <c>Minnex-Batch-Key</c>, and carries its
/// result record: the <c>minnex</c> field of a JSON answer, the last chunk of a stream, or the header
/// <c>Minnex-Result</c> (base64url JSON) of a binary answer.
/// </summary>
public static class OpenAiEndpoints
{
    /// <summary>How long an interactive call through these endpoints waits to start before it fails.</summary>
    static readonly TimeSpan InteractiveWait = TimeSpan.FromSeconds(60);

    /// <summary>About an hour of speech.</summary>
    const int MostSpeechCharacters = 50_000;

    public static void Map(WebApplication app, NodeBroker broker, TimeProvider time)
    {
        app.MapGet("/v1/models", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() =>
        {
            Header(context, "Minnex-App", required: true, Ids.AppId());
            var data = new JsonArray();
            foreach (var (capability, kind) in new[] { ("stt", Runtime.ModelKind.SpeechRecognizer), ("tts", Runtime.ModelKind.SpeechSynthesizer) })
            {
                foreach (var model in Runtime.ModelCatalog.Models.Where(m => m.Kind == kind))
                {
                    if (broker.Native.Model(model.Id, capability) is { } own && (own.With ?? []).Prepend(own).All(m => broker.Native.PackState(m.Id) == "installed"))
                        data.Add(ModelObject(own.Id, "minnex-node", new JsonObject { ["engine"] = "onnx", ["capabilities"] = new JsonArray(capability), ["sha256"] = own.Sha256 }));
                }
            }
            foreach (var model in Runtime.ModelCatalog.Models.Where(m => m.Kind == Runtime.ModelKind.TextEncoder))
            {
                if (broker.Native.Model(model.Id, "embed.text") is { } native && PackInstalled(broker, native.Id))
                    data.Add(ModelObject(native.Id, "minnex-node", new JsonObject { ["engine"] = "onnx", ["capabilities"] = new JsonArray("embed.text"), ["sha256"] = native.Sha256 }));
            }
            foreach (var backend in broker.Backends.Snapshots())
            {
                foreach (var model in backend.Models)
                {
                    data.Add(ModelObject(model.Id, backend.Label, new JsonObject
                    {
                        ["engine"] = "backend",
                        ["backend"] = backend.Id,
                        ["available"] = backend.Available,
                        ["capabilities"] = new JsonArray(model.Capabilities.Select(c => (JsonNode)JsonValue.Create(c)).ToArray()),
                        ["fingerprint"] = backend.Fingerprint(model.Id),
                    }));
                }
            }
            return Task.FromResult(Results.Json(new JsonObject { ["object"] = "list", ["data"] = data }, NodeJson.Options));
        }));

        app.MapPost("/v1/embeddings", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => Embeddings(context, broker, time)));
        app.MapPost("/v1/chat/completions", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => Chat(context, broker, time)));
        app.MapPost("/v1/audio/transcriptions", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => Transcribe(context, broker, time)));
        app.MapPost("/v1/audio/speech", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => Speech(context, broker, time)));
        app.MapGet("/v1/audio/voices", (HttpContext context, CancellationToken aborted) => WorkEndpoints.Answer(() => Voices(context, broker, time)));
    }

    static async Task<IResult> Embeddings(HttpContext context, NodeBroker broker, TimeProvider time)
    {
        var fields = Fields(context);
        var body = await WorkEndpoints.Read<JsonObject>(context, "an embeddings request") ?? throw NodeFailure.Invalid("The body must be JSON.");
        var (function, target) = Resolve(broker, fields, body, "embed.text");
        if (target is NativeTarget)
        {
            var texts = body["input"] switch
            {
                JsonValue value when value.GetValueKind() == JsonValueKind.String => new JsonArray((string)value!),
                JsonArray array when array.Count > 0 && array.All(t => t?.GetValueKind() == JsonValueKind.String) => array.DeepClone().AsArray(),
                _ => throw NodeFailure.Invalid("input must be a text or a list of texts.", "input"),
            };
            // E5 models mark each text as a query or a passage; input_type is the field that other embedding APIs use for it.
            var type = body["input_type"] is null ? "passage" : body["input_type"]!.GetValueKind() == JsonValueKind.String ? (string)body["input_type"]! : throw NodeFailure.Invalid("input_type must be query or passage.", "input_type");
            var input = new JsonObject { ["texts"] = texts, ["type"] = type };
            var item = Enqueue(broker, time, fields, function, target, "embed.text", broker.Native.Items("embed.text", input), input, null);
            var done = await Wait(context, broker, item);
            if (done is not null) return done;
            var result = item.Result!;
            var data = new JsonArray(result["vectors"]!.AsArray().Select((v, i) => (JsonNode)new JsonObject
            {
                ["object"] = "embedding",
                ["index"] = i,
                ["embedding"] = v!.DeepClone(),
            }).ToArray());
            return Json(new JsonObject
            {
                ["object"] = "list",
                ["data"] = data,
                ["model"] = ((NativeTarget)target).ModelId,
                ["usage"] = new JsonObject { ["prompt_tokens"] = 0, ["total_tokens"] = 0 },
            }, item.Record!);
        }
        var call = Forward("embeddings", body);
        var forwarded = Enqueue(broker, time, fields, function, target, "embed.text", 1, null, call);
        return await WaitJson(context, broker, forwarded);
    }

    static async Task<IResult> Chat(HttpContext context, NodeBroker broker, TimeProvider time)
    {
        var fields = Fields(context);
        var body = await WorkEndpoints.Read<JsonObject>(context, "a chat request") ?? throw NodeFailure.Invalid("The body must be JSON.");
        if (body["messages"] is not JsonArray { Count: > 0 }) throw NodeFailure.Invalid("messages is required.", "messages");
        var capability = HasImage(body) ? "vision" : "chat";
        var (function, target) = Resolve(broker, fields, body, capability);
        var stream = body["stream"]?.GetValueKind() == JsonValueKind.True;
        if (!stream)
        {
            var item = Enqueue(broker, time, fields, function, target, capability, 1, null, Forward("chat/completions", body));
            return await WaitJson(context, broker, item);
        }

        var streamed = Enqueue(broker, time, fields, function, target, capability, 1, null, async (call, ct) =>
        {
            body["model"] = call.Model;
            using var request = new HttpRequestMessage(HttpMethod.Post, call.Url("chat/completions")) { Content = NodeBroker.JsonContent(body) };
            using var response = await call.Send(request, ct, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                NodeBroker.ThrowForStatus(response, await response.Content.ReadAsStringAsync(ct), call);
            await Relay(context, response, call);
            return null;
        });
        var failed = await Wait(context, broker, streamed);
        return failed ?? Results.Empty;
    }

    /// <summary>
    /// Passes the backend's events through as they come and adds the result record to the last chunk before
    /// <c>data: [DONE]</c>. Once the first byte is sent, a broken stream can only end.
    /// </summary>
    static async Task Relay(HttpContext context, HttpResponseMessage response, BackendCall call)
    {
        var output = context.Response;
        output.ContentType = "text/event-stream";
        output.Headers.CacheControl = "no-cache";
        await using var input = await response.Content.ReadAsStreamAsync(context.RequestAborted);
        using var reader = new StreamReader(input, Encoding.UTF8);
        string? held = null;
        var lines = new List<string>();
        async Task Write(string data) =>
            await output.WriteAsync($"data: {data}\n\n", context.RequestAborted);
        async Task Flush(bool last)
        {
            if (held is null) return;
            var data = held;
            held = null;
            if (last && JsonNode.Parse(data) is JsonObject chunk)
            {
                chunk["minnex"] = JsonSerializer.SerializeToNode(call.Record(), NodeJson.Options);
                data = chunk.ToJsonString();
            }
            await Write(data);
        }
        while (await reader.ReadLineAsync(context.RequestAborted) is { } line)
        {
            if (line.Length > 0)
            {
                lines.Add(line);
                continue;
            }
            var data = string.Join("\n", lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].TrimStart()));
            lines.Clear();
            if (data.Length == 0) continue;
            if (data == "[DONE]")
            {
                await Flush(last: true);
                await Write("[DONE]");
                await output.Body.FlushAsync(context.RequestAborted);
                return;
            }
            await Flush(last: false);
            held = data;
            await output.Body.FlushAsync(context.RequestAborted);
        }
        await Flush(last: true);
        await output.Body.FlushAsync(context.RequestAborted);
    }

    static async Task<IResult> Transcribe(HttpContext context, NodeBroker broker, TimeProvider time)
    {
        var fields = Fields(context);
        if (!context.Request.HasFormContentType) throw NodeFailure.Invalid("The body must be multipart/form-data with file and model.");
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var file = form.Files.GetFile("file") ?? throw NodeFailure.Invalid("file is required.", "file");
        var model = form["model"].ToString();
        var bytes = new byte[file.Length];
        await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, context.RequestAborted);
        var (function, target) = Resolve(broker, fields, new JsonObject { ["model"] = string.IsNullOrEmpty(model) ? "default" : model }, "stt");
        if (target is NativeTarget own) return await TranscribeHere(context, broker, time, fields, function, own, form, bytes);
        var item = Enqueue(broker, time, fields, function, target, "stt", 1, null, async (call, ct) =>
        {
            using var content = new MultipartFormDataContent();
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
            content.Add(part, "file", string.IsNullOrEmpty(file.FileName) ? "audio" : file.FileName);
            content.Add(new StringContent(call.Model), "model");
            foreach (var (key, values) in form)
            {
                if (key is "model" or "file") continue;
                foreach (var value in values) content.Add(new StringContent(value ?? ""), key);
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, call.Url("audio/transcriptions")) { Content = content };
            using var response = await call.Send(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            NodeBroker.ThrowForStatus(response, text, call);
            return response.Content.Headers.ContentType?.MediaType == "application/json" && TryParse(text) is JsonObject json
                ? json
                : new JsonObject { ["text"] = text, ["_raw"] = true };
        });
        var failed = await Wait(context, broker, item);
        if (failed is not null) return failed;
        var result = (JsonObject)item.Result!;
        if (result.Remove("_raw"))
        {
            context.Response.Headers["Minnex-Result"] = Base64Url(item.Record!);
            return Results.Text((string)result["text"]!, "text/plain");
        }
        return Json(result, item.Record!);
    }

    static async Task<IResult> Speech(HttpContext context, NodeBroker broker, TimeProvider time)
    {
        var fields = Fields(context);
        var body = await WorkEndpoints.Read<JsonObject>(context, "a speech request") ?? throw NodeFailure.Invalid("The body must be JSON.");
        if (body["input"]?.GetValueKind() != JsonValueKind.String) throw NodeFailure.Invalid("input is required.", "input");
        var (function, target) = Resolve(broker, fields, body, "tts");
        if (target is NativeTarget own) return await SpeakHere(context, broker, time, fields, function, own, body);
        byte[]? audio = null;
        string? mediaType = null;
        var item = Enqueue(broker, time, fields, function, target, "tts", 1, null, async (call, ct) =>
        {
            body["model"] = call.Model;
            using var request = new HttpRequestMessage(HttpMethod.Post, call.Url("audio/speech")) { Content = NodeBroker.JsonContent(body) };
            using var response = await call.Send(request, ct);
            if (!response.IsSuccessStatusCode)
                NodeBroker.ThrowForStatus(response, await response.Content.ReadAsStringAsync(ct), call);
            audio = await response.Content.ReadAsByteArrayAsync(ct);
            mediaType = response.Content.Headers.ContentType?.ToString() ?? "audio/mpeg";
            return null;
        });
        var failed = await Wait(context, broker, item);
        if (failed is not null) return failed;
        context.Response.Headers["Minnex-Result"] = Base64Url(item.Record!);
        return Results.Bytes(audio!, mediaType);
    }

    static async Task<IResult> Voices(HttpContext context, NodeBroker broker, TimeProvider time)
    {
        var fields = Fields(context);
        var (function, target) = Resolve(broker, fields, new JsonObject { ["model"] = "default" }, "tts");
        if (target is NativeTarget own && broker.Native is ISpeechEngine speech)
            return Results.Json(new JsonObject
            {
                ["voices"] = new JsonArray(speech.Voices(own.ModelId).Select(id => (JsonNode)new JsonObject { ["id"] = id, ["name"] = id, ["language"] = id[0] == 'b' ? "en-GB" : "en-US" }).ToArray()),
            }, NodeJson.Options);
        var item = Enqueue(broker, time, fields with { Lane = "interactive" }, function, target, "tts", 1, null, async (call, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, call.Url("audio/voices"));
            using var response = await call.Send(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode == 404)
                throw new NodeFailure(503, "function_unavailable", $"{call.Backend.Label} does not list its voices.", "Give a voice that the model server documents.");
            NodeBroker.ThrowForStatus(response, text, call);
            return TryParse(text) is JsonObject { } json && json["voices"] is JsonArray ? json : new JsonObject { ["voices"] = new JsonArray() };
        });
        var failed = await Wait(context, broker, item);
        return failed ?? Results.Json(item.Result, NodeJson.Options);
    }

    /// <summary>Speech to text in Node. Node reads WAV; other formats need a decoder that it does not carry.</summary>
    static async Task<IResult> TranscribeHere(HttpContext context, NodeBroker broker, TimeProvider time, CallFields fields, RegisteredFunction function, NativeTarget target, IFormCollection form, byte[] file)
    {
        if (broker.Native is not ISpeechEngine speech) throw new NodeFailure(503, "function_unavailable", "This Node has no speech engine.");
        (float[] Samples, int Rate) sound;
        try
        {
            sound = Runtime.AudioSamples.ReadWav(file);
        }
        catch (InvalidDataException e)
        {
            throw NodeFailure.Invalid($"{e.Message} Minnex Node reads WAV.", "file");
        }
        var language = form["language"].ToString() is { Length: > 0 } code ? code : null;
        var format = form["response_format"].ToString() is { Length: > 0 } asked ? asked : "json";
        if (format is not ("json" or "text")) throw NodeFailure.Invalid("response_format must be json or text.", "response_format");
        var lane = fields.Lane ?? function.Lane;
        var item = Enqueue(broker, time, fields, function, target, "stt", 1, null, null, async (_, ct) =>
        {
            var heard = await speech.Transcribe(target.ModelId, sound.Samples, sound.Rate, language, lane, ct);
            return new JsonObject { ["text"] = heard.Text, ["language"] = heard.Language, ["duration"] = heard.Seconds };
        });
        var failed = await Wait(context, broker, item);
        if (failed is not null) return failed;
        var result = (JsonObject)item.Result!;
        if (format == "text")
        {
            context.Response.Headers["Minnex-Result"] = Base64Url(item.Record!);
            return Results.Text((string)result["text"]!, "text/plain");
        }
        return Json(result, item.Record!);
    }

    /// <summary>Text to speech in Node: WAV or PCM, written sentence by sentence, so that the first sound comes as soon as it is made.</summary>
    static async Task<IResult> SpeakHere(HttpContext context, NodeBroker broker, TimeProvider time, CallFields fields, RegisteredFunction function, NativeTarget target, JsonObject body)
    {
        if (broker.Native is not ISpeechEngine speech) throw new NodeFailure(503, "function_unavailable", "This Node has no speech engine.");
        var text = (string)body["input"]!;
        if (string.IsNullOrWhiteSpace(text)) throw NodeFailure.Invalid("input is empty.", "input");
        if (text.Length > MostSpeechCharacters) throw NodeFailure.Invalid($"input must be at most {MostSpeechCharacters} characters.", "input");
        var format = body["response_format"]?.GetValueKind() == JsonValueKind.String ? (string?)body["response_format"] : "wav";
        if (format is not ("wav" or "pcm")) throw NodeFailure.Invalid("response_format must be wav or pcm.", "response_format");
        var voice = body["voice"]?.GetValueKind() == JsonValueKind.String ? (string?)body["voice"] : null;
        var speed = body["speed"] is JsonValue pace && pace.TryGetValue<double>(out var value) ? value : 1;
        if (speed is < 0.25 or > 4) throw NodeFailure.Invalid("speed must be 0.25 to 4.", "speed");
        var lane = fields.Lane ?? function.Lane;
        var response = context.Response;
        var item = Enqueue(broker, time, fields, function, target, "tts", 1, null, null, async (record, ct) =>
        {
            await foreach (var sentence in speech.Speak(target.ModelId, text, voice, speed, lane, ct).WithCancellation(ct))
            {
                if (!response.HasStarted)
                {
                    response.ContentType = format == "wav" ? "audio/wav" : "audio/pcm";
                    response.Headers["Minnex-Result"] = Base64Url(record());
                    if (format == "wav") await response.Body.WriteAsync(Runtime.AudioSamples.WavHeader(Runtime.KokoroVoice.SampleRate), ct);
                }
                await response.Body.WriteAsync(Runtime.AudioSamples.Pcm16(sentence), ct);
                await response.Body.FlushAsync(ct);
            }
            return null;
        });
        var failed = await Wait(context, broker, item);
        // The work writes to this response, so it ends before the response does.
        await item.Completion;
        broker.Scheduler.CancelOrRemove(item.Id);
        if (failed is not null && !response.HasStarted) return failed;
        // Sound that stops half way must not look complete to the client.
        if (item.State != "succeeded") context.Abort();
        return Results.Empty;
    }

    // ------------------------------------------------------------------------------------------ helpers

    sealed record CallFields(string App, string Function, string? Lane, string? BatchKey);

    static CallFields Fields(HttpContext context)
    {
        var app = Header(context, "Minnex-App", required: true, Ids.AppId())!;
        var function = Header(context, "Minnex-Function", required: true, Ids.FunctionId())!;
        var lane = Header(context, "Minnex-Lane", required: false, null);
        if (lane is not null && !Ids.Lanes.Contains(lane)) throw NodeFailure.Invalid("Minnex-Lane must be live, interactive, background, or idle.");
        var batchKey = Header(context, "Minnex-Batch-Key", required: false, null);
        if (batchKey is { Length: > 200 }) throw NodeFailure.Invalid("Minnex-Batch-Key must be at most 200 characters.");
        return new CallFields(app, function, lane, batchKey);
    }

    static string? Header(HttpContext context, string name, bool required, System.Text.RegularExpressions.Regex? pattern)
    {
        var value = context.Request.Headers[name].ToString();
        if (string.IsNullOrEmpty(value))
            return required ? throw NodeFailure.Invalid($"The header {name} is required.") : null;
        if (pattern is not null && !pattern.IsMatch(value)) throw NodeFailure.Invalid($"The header {name} has a wrong value: {value}.");
        return value;
    }

    /// <summary>The function's route for the capability. <c>model</c> is <c>default</c> or the id of the route's model, which pins it.</summary>
    static (RegisteredFunction, Target) Resolve(NodeBroker broker, CallFields fields, JsonObject body, string capability)
    {
        var model = body["model"]?.GetValueKind() == JsonValueKind.String ? (string?)body["model"] : null;
        var pin = model is null or "default" ? null : new ModelPin(model);
        try
        {
            return broker.Resolver.Resolve(fields.App, fields.Function, pin, capability);
        }
        catch (NodeFailure failure) when (failure.Code == "model_mismatch" && pin is not null)
        {
            throw new NodeFailure(409, "model_mismatch", $"{failure.Message} Use \"model\": \"default\" for the model of the route.");
        }
    }

    static WorkItem Enqueue(NodeBroker broker, TimeProvider time, CallFields fields, RegisteredFunction function, Target target, string capability, int items, JsonObject? input,
        Func<BackendCall, CancellationToken, Task<JsonNode?>>? call, Func<Func<ResultRecord>, CancellationToken, Task<JsonNode?>>? native = null)
    {
        var lane = fields.Lane ?? function.Lane;
        var now = time.GetUtcNow().UtcDateTime;
        // A person waits: when the backend is known to be down, say so at once instead of holding the call (scheduler note, 3.5).
        if (lane is "interactive" or "live" && target is BackendTarget b && broker.Backends.TryGet(b.BackendId, out var backend) && backend.KnownDown && !backend.Busy)
            throw new NodeFailure(503, "backend_unavailable", backend.DownText(t => t.ToLocalTime().ToString("HH:mm:ss")),
                "Start the model server or change the route of the function.");
        // A call stays with the model that it resolved to, also when it moves to another server of the route.
        var pin = target is BackendTarget { ModelId: var model } ? new ModelPin(model) : null;
        return broker.Scheduler.Enqueue(new WorkSpec("run", fields.App, function, capability, lane, fields.BatchKey, null, target, items, input, call,
            lane is "interactive" or "live" ? now + InteractiveWait : null,
            pin is null ? null : () => broker.Resolver.UrlTarget(function.Id, pin), native));
    }

    /// <summary>Waits for the item; returns an error result when it failed, or null when it succeeded.</summary>
    static async Task<IResult?> Wait(HttpContext context, NodeBroker broker, WorkItem item)
    {
        try
        {
            await item.Completion.WaitAsync(context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            broker.Scheduler.CancelOrRemove(item.Id);
            return Results.Empty;
        }
        broker.Scheduler.CancelOrRemove(item.Id);
        if (item.State == "succeeded") return null;
        if (context.Response.HasStarted) return Results.Empty;
        return (item.Error ?? new NodeFailure(500, "internal", "The call ended without a result.")).ToResult();
    }

    static async Task<IResult> WaitJson(HttpContext context, NodeBroker broker, WorkItem item)
    {
        var failed = await Wait(context, broker, item);
        return failed ?? (item.Result is JsonObject json ? Json(json, item.Record!) : Results.Json(item.Result, NodeJson.Options));
    }

    /// <summary>A call that sends the body to the backend with the route's model and returns its JSON answer.</summary>
    static Func<BackendCall, CancellationToken, Task<JsonNode?>> Forward(string path, JsonObject body) => async (call, ct) =>
    {
        var copy = body.DeepClone().AsObject();
        copy["model"] = call.Model;
        using var request = new HttpRequestMessage(HttpMethod.Post, call.Url(path)) { Content = NodeBroker.JsonContent(copy) };
        using var response = await call.Send(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        NodeBroker.ThrowForStatus(response, text, call);
        return TryParse(text) ?? throw new NodeFailure(503, "backend_unavailable", $"{call.Backend.Label} gave an answer that is not JSON.");
    };

    static IResult Json(JsonObject body, ResultRecord record)
    {
        body["minnex"] = JsonSerializer.SerializeToNode(record, NodeJson.Options);
        return Results.Json(body, NodeJson.Options);
    }

    static JsonObject ModelObject(string id, string owner, JsonObject minnex) => new()
    {
        ["id"] = id,
        ["object"] = "model",
        ["created"] = 0,
        ["owned_by"] = owner,
        ["minnex"] = minnex,
    };

    static bool HasImage(JsonObject body) =>
        body["messages"]!.AsArray().Any(m => m?["content"] is JsonArray parts && parts.Any(p => (string?)p?["type"] is "image_url" or "input_image"));

    static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static string Base64Url(ResultRecord record) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(record, NodeJson.Options)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static bool PackInstalled(NodeBroker broker, string id) =>
        broker.Capabilities().Any(c => c.Name == "embed.text" && c.State == "ready" && c.Models?.Any(m => m.Id == id) == true);
}
