using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maxwell.Agents.Context;
using Maxwell.Agents.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>
/// Context management through the real session service, against a small fake llama.cpp server:
/// the window comes from /props, the count from the last model call, compaction runs before a message.
/// </summary>
public sealed class ContextSessionTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-context-" + Guid.NewGuid().ToString("N"));
    private FakeLlamaServer _server = FakeLlamaServer.Start(contextSize: 4096);

    private MaxwellSessionService CreateService(int? contextWindow = null, string apiKey = "no-key")
    {
        var home = Path.Combine(_root, "home");
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(home, ".maxwell"));
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "notes.txt"), string.Join('\n', Enumerable.Range(1, 300).Select(i => $"note line {i}")));

        File.WriteAllText(Path.Combine(home, ".maxwell", "connections.json"), JsonSerializer.Serialize(new[]
        {
            new { name = "fake", clientType = "OpenAI", options = new { apiKey, endpoint = _server.Endpoint } },
        }));
        File.WriteAllText(Path.Combine(home, ".maxwell", "agents.json"), JsonSerializer.Serialize(new[]
        {
            new { name = "Maxwell", connection = "fake", model = "fake", contextWindow, libraries = false },
        }));

        return new MaxwellSessionService(new MaxwellPaths(homeRoot: home, workingRoot: work));
    }

    private static async Task<List<StreamEvent>> Send(MaxwellSessionService service, ActiveSession session, string prompt)
    {
        List<StreamEvent> events = [];
        await foreach (var streamEvent in service.StreamAsync(session, prompt))
        {
            events.Add(streamEvent);
        }

        return events;
    }

    [Fact]
    public async Task TheWindowComesFromTheServer_AndTheCountFromTheLastModelCall()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());

        Assert.Equal(4096, session.Context.ContextWindow);

        await Send(service, session, "please read the notes");

        // Two model calls (tool call, then the answer); the count is the second call's, not their sum.
        var calls = _server.Requests.Where(r => r["tools"] is not null).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(_server.LastUsageTotal, session.Record.ContextTokens);
        Assert.True(session.Record.CumulativeUsage!.InputTokenCount > session.Record.ContextTokens);
    }

    [Fact]
    public async Task TheProbeSendsTheApiKey_ForServersStartedWithApiKey()
    {
        await _server.DisposeAsync();
        _server = FakeLlamaServer.Start(contextSize: 8192, requiredApiKey: "s3cret");

        var withoutKey = await CreateService().ResolveAsync(new SessionResolutionRequest());
        Assert.Null(withoutKey.Context.ContextWindow);

        // The 401 wasn't remembered: with the right key, the same endpoint answers.
        var withKey = await CreateService(apiKey: "s3cret").ResolveAsync(new SessionResolutionRequest());
        Assert.Equal(8192, withKey.Context.ContextWindow);
    }

    [Fact]
    public async Task ContextWindowInAgentsJson_WinsOverTheServer()
    {
        var service = CreateService(contextWindow: 2000);
        var session = await service.ResolveAsync(new SessionResolutionRequest());

        Assert.Equal(2000, session.Context.ContextWindow);
    }

    [Fact]
    public async Task ANearlyFullContext_IsCompactedBeforeTheNextMessage()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        for (var i = 1; i <= 6; i++)
        {
            await Send(service, session, $"question {i}");
        }

        // Pretend the last reply left the window 90% full.
        session.Record.ContextTokens = 3700;

        var events = await Send(service, session, "question 7");

        Assert.IsType<ContextCompacting>(events[0]);
        var compacted = Assert.IsType<ContextCompacted>(events[1]);
        Assert.True(compacted.Automatic);
        Assert.Equal(2, compacted.Outcome.SummarizedTurns); // 6 turns, the last 4 kept
        Assert.Contains(_server.Requests, r => r["tools"] is null); // the summary request

        Assert.True(session.Session.TryGetInMemoryChatHistory(out var history));
        Assert.StartsWith(ContextCompactor.SummaryHeader, history![0].Text, StringComparison.Ordinal);
        Assert.Equal("question 7", history[^2].Text);

        // The transcript keeps every turn, with a marker where the model's view was compacted.
        var marker = Assert.Single(session.Record.Turns, t => t.Role == ChatTurnRecord.CompactionRole);
        Assert.Equal(12, session.Record.Turns.IndexOf(marker));
        Assert.Equal(15, session.Record.Turns.Count);
    }

    [Fact]
    public async Task CompactAsync_SummarizesOnRequest_AndSavesTheSession()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        for (var i = 1; i <= 3; i++)
        {
            await Send(service, session, $"question {i}");
        }

        List<StreamEvent> events = [];
        await foreach (var streamEvent in service.CompactAsync(session))
        {
            events.Add(streamEvent);
        }

        var compacted = Assert.IsType<ContextCompacted>(events[^1]);
        Assert.False(compacted.Automatic);
        Assert.Equal(1, compacted.Outcome.SummarizedTurns);

        var report = service.GetContextReport(session);
        Assert.True(report.HasSummary);
        Assert.Equal(2, report.UserTurns);

        // Resuming sees the compacted history.
        var resumed = await CreateService().ResolveAsync(new SessionResolutionRequest { SessionId = session.Record.SessionId });
        Assert.True(service.GetContextReport(resumed).HasSummary);
    }

    [Fact]
    public async Task AutoCompactOff_OnlyWarns()
    {
        var service = CreateService();
        File.WriteAllText(
            Path.Combine(_root, "home", ".maxwell", "agents.json"),
            JsonSerializer.Serialize(new[] { new { name = "Maxwell", connection = "fake", model = "fake", autoCompact = false, libraries = false } }));
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        await Send(service, session, "question 1");
        await Send(service, session, "question 2");
        session.Record.ContextTokens = 4000;

        var events = await Send(service, session, "question 3");

        Assert.DoesNotContain(events, e => e is ContextCompacting);
    }

    [Fact]
    public async Task APathReference_ReachesTheModelAsAPath_AndTheTranscriptKeepsWhatWasTyped()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        Directory.CreateDirectory(Path.Combine(_root, "work", "images"));

        List<StreamEvent> events = [];
        await foreach (var e in service.StreamAsync(session, "send everything in @@images/ to me@mail.com"))
        {
            events.Add(e);
        }

        var sent = (string)_server.Requests.Last(r => r["tools"] is not null)["messages"]!.AsArray()
            .Last(m => (string?)m!["role"] == "user")!["content"]!;
        Assert.Equal($"send everything in {Path.Combine(_root, "work", "images")}{Path.DirectorySeparatorChar} to me@mail.com", sent);
        Assert.Equal("send everything in @@images/ to me@mail.com", session.Record.Turns.First(t => t.Role == "user").Content);
        Assert.True(Assert.Single(Assert.Single(events.OfType<PathsReferenced>()).References).IsDirectory);
        Assert.DoesNotContain(events, e => e is AttachmentsMissing or AttachmentLoaded);
    }

    [Fact]
    public async Task WorkAttachesTheTasksAtFiles_AndTheSystemPromptDescribesTheEnvironment()
    {
        var service = CreateService();
        var work = Path.Combine(_root, "work");
        var image = Path.Combine(work, "ciudad.png");
        File.WriteAllBytes(image, [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3, 4]);
        var output = Path.Combine(work, "ciudad.md");

        // What create_task's instructions ask for: @ on the input, a plain path for the output.
        service.Tasks.Create(service.GetProjectId(), "Maxwell", "Maxwell", $"Describe @{image} and save the description to {output}");

        List<StreamEvent> events = [];
        await new Work.WorkRunner(service).RunAsync(new Work.WorkOptions(), new CollectingObserver(events));

        var first = _server.Requests.First(r => r["tools"] is not null);
        var messages = first["messages"]!.AsArray();

        var system = (string)messages.First(m => (string?)m!["role"] == "system")!["content"]!;
        Assert.Contains("## Environment", system);
        Assert.Contains($"- Working directory: {work}", system);

        var parts = messages.Last(m => (string?)m!["role"] == "user")!["content"]!.AsArray();
        var imagePart = Assert.Single(parts, p => (string?)p!["type"] == "image_url");
        Assert.StartsWith("data:image/png;base64,", (string)imagePart!["image_url"]!["url"]!);

        // The output path has no @, so it isn't reported as a missing attachment.
        Assert.DoesNotContain(events, e => e is AttachmentsMissing);
        Assert.Contains(events, e => e is AttachmentLoaded);
    }

    private sealed class CollectingObserver(List<StreamEvent> events) : Work.IWorkObserver
    {
        public void OnEvent(WorkItem task, StreamEvent streamEvent) => events.Add(streamEvent);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Enough of llama.cpp's server for these tests: GET /props, and streamed chat completions that call
    /// <c>read</c> when asked to read, answer a summary request (no tools) with a summary, and otherwise
    /// answer briefly - each ending with a usage chunk (prompt tokens ≈ request bytes / 4).
    /// </summary>
    private sealed class FakeLlamaServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly int _contextSize;
        private readonly string? _requiredApiKey;
        private readonly Task _loop;

        private FakeLlamaServer(int contextSize, string? requiredApiKey, int port)
        {
            _contextSize = contextSize;
            _requiredApiKey = requiredApiKey;
            Endpoint = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string Endpoint { get; }
        public ConcurrentQueue<JsonNode> Requests { get; } = new();
        public long LastUsageTotal { get; private set; }

        /// <param name="requiredApiKey">Like llama.cpp's <c>--api-key</c>: requests without this Bearer token get 401.</param>
        public static FakeLlamaServer Start(int contextSize, string? requiredApiKey = null)
        {
            // Another test can take the port between the probe and the bind: try another one.
            for (var attempt = 1; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                try
                {
                    return new FakeLlamaServer(contextSize, requiredApiKey, port);
                }
                catch (HttpListenerException) when (attempt < 10)
                {
                }
            }
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                try
                {
                    await HandleAsync(context);
                }
                catch (Exception)
                {
                    // The client went away.
                }
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            var response = context.Response;
            if (_requiredApiKey is not null && context.Request.Headers["Authorization"] != $"Bearer {_requiredApiKey}")
            {
                response.StatusCode = 401;
                await WriteAsync(response, "application/json", "{\"error\":{\"code\":401,\"message\":\"Invalid API Key\",\"type\":\"authentication_error\"}}");
                return;
            }

            if (context.Request.HttpMethod == "GET")
            {
                await WriteAsync(response, "application/json", $$"""{"default_generation_settings":{"n_ctx":{{_contextSize}}},"total_slots":1}""");
                return;
            }

            string body;
            using (var reader = new StreamReader(context.Request.InputStream))
            {
                body = await reader.ReadToEndAsync();
            }

            var request = JsonNode.Parse(body)!;
            Requests.Enqueue(request);
            var messages = request["messages"]!.AsArray();
            var last = messages[^1]!;
            var lastUser = messages.Last(m => (string?)m!["role"] == "user")!;
            var promptTokens = body.Length / 4;

            var chunks = new StringBuilder();
            void Chunk(object choiceDelta, string? finish) => chunks.Append("data: ").Append(JsonSerializer.Serialize(new
            {
                id = "x", @object = "chat.completion.chunk", created = 0, model = "fake",
                choices = new[] { new { index = 0, delta = choiceDelta, finish_reason = finish } },
            })).Append("\n\n");

            if (request["tools"] is null)
            {
                Chunk(new { role = "assistant", content = "- the user asked several questions" }, "stop");
            }
            else if ((string?)last["role"] != "tool" && lastUser["content"]!.ToJsonString().Contains("read", StringComparison.Ordinal))
            {
                Chunk(new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "call_1", type = "function", function = new { name = "read", arguments = """{"path":"notes.txt"}""" } } },
                }, "tool_calls");
            }
            else
            {
                Chunk(new { role = "assistant", content = "a short answer" }, "stop");
            }

            const int completionTokens = 5;
            LastUsageTotal = promptTokens + completionTokens;
            chunks.Append("data: ").Append(JsonSerializer.Serialize(new
            {
                id = "x", @object = "chat.completion.chunk", created = 0, model = "fake", choices = Array.Empty<object>(),
                usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens, total_tokens = promptTokens + completionTokens },
            })).Append("\n\ndata: [DONE]\n\n");

            await WriteAsync(response, "text/event-stream", chunks.ToString());
        }

        private static async Task WriteAsync(HttpListenerResponse response, string contentType, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            response.ContentType = contentType;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
            response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            await _loop;
        }
    }
}
