using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Maxwell.Agents.Models;
using Maxwell.Agents.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>The Anthropic provider's settings, unit by unit.</summary>
public sealed class AnthropicSettingsTests
{
    [Theory]
    [InlineData(null, null, 8192)]     // models API unavailable: a safe default, never the SDK's 1024
    [InlineData(null, 64000, 32000)]  // the model's maximum, capped
    [InlineData(null, 16000, 16000)]
    [InlineData(4000, 64000, 4000)]   // agents.json wins
    public void MaxOutputTokens(int? configured, int? modelMax, int expected) =>
        Assert.Equal(expected, AnthropicAgentProvider.MaxOutputTokens(
            new AgentConfig { MaxOutputTokens = configured },
            modelMax is null ? null : new ModelLimits(200_000, modelMax)));

    [Fact]
    public void PromptCache_ThinkingAndEffort()
    {
        Assert.Equal(Ttl.Ttl5m, (Ttl)AnthropicAgentProvider.PromptCache(null)!.Ttl!);
        Assert.Equal(Ttl.Ttl1h, (Ttl)AnthropicAgentProvider.PromptCache("1h")!.Ttl!);
        Assert.Null(AnthropicAgentProvider.PromptCache("off"));

        Assert.True(AnthropicAgentProvider.Thinking(null).TryPickAdaptive(out _));
        Assert.True(AnthropicAgentProvider.Thinking("off").TryPickDisabled(out _));

        Assert.Null(AnthropicAgentProvider.Effort(null));
        Assert.Equal(Effort.Xhigh, AnthropicAgentProvider.Effort("XHigh"));

        Assert.Contains("promptCache must be", Assert.Throws<InvalidOperationException>(() => AnthropicAgentProvider.PromptCache("forever")).Message);
        Assert.Contains("thinking must be", Assert.Throws<InvalidOperationException>(() => AnthropicAgentProvider.Thinking("lots")).Message);
        Assert.Contains("effort must be", Assert.Throws<InvalidOperationException>(() => AnthropicAgentProvider.Effort("ultra")).Message);
    }

    [Fact]
    public void TheApiKeyComesFromTheConnection_OrTheEnvironment()
    {
        var withKey = new ConnectionConfig { Name = "c", Options = new ConnectionOptions { ApiKey = "sk-ant-1" } };
        Assert.Equal("sk-ant-1", AnthropicAgentProvider.ApiKey(withKey));

        var without = new ConnectionConfig { Name = "claude", Options = new ConnectionOptions { ApiKey = "" } };
        var previous = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
            Assert.Contains("connection 'claude' has no apiKey", Assert.Throws<InvalidOperationException>(() => AnthropicAgentProvider.ApiKey(without)).Message);

            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-ant-env");
            Assert.Equal("sk-ant-env", AnthropicAgentProvider.ApiKey(without));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", previous);
        }
    }

    [Fact]
    public void ToolResultsGoAsText_NotAsQuotedJson()
    {
        var json = JsonSerializer.SerializeToElement("line one\nline two");
        List<ChatMessage> history =
        [
            new(ChatRole.User, "read it"),
            new(ChatRole.Tool, [new FunctionResultContent("c1", json)]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", JsonSerializer.SerializeToElement(new { a = 1 }))]),
        ];

        var request = AnthropicAgentProvider.ToolResultTextChatClient.Unwrap(history).ToList();

        Assert.Same(history[0], request[0]);
        Assert.Equal("line one\nline two", ((FunctionResultContent)request[1].Contents[0]).Result);
        Assert.Same(history[2], request[2]); // structured results stay JSON
        Assert.IsType<JsonElement>(((FunctionResultContent)history[1].Contents[0]).Result); // the history isn't changed
    }
}

/// <summary>
/// The Anthropic provider through Maxwell's session service, against a fake Messages API: the model's
/// limits, what each request carries, a tool round trip, and the context count with cached tokens.
/// </summary>
public sealed class AnthropicSessionTests : IAsyncDisposable
{
    private const string Key = "sk-ant-test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-anthropic-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAnthropic _server = FakeAnthropic.Start();

    private MaxwellSessionService CreateService(string model = "claude-test", object? extra = null)
    {
        var home = Path.Combine(_root, "home");
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(home, ".maxwell"));
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "notes.txt"), "line one\nline two\n");

        File.WriteAllText(Path.Combine(home, ".maxwell", "connections.json"), JsonSerializer.Serialize(new[]
        {
            new { name = "claude", clientType = "Anthropic", options = new { apiKey = Key, endpoint = _server.Endpoint } },
        }));
        var agent = JsonSerializer.SerializeToNode(new { name = "Maxwell", connection = "claude", model, libraries = false })!.AsObject();
        if (extra is not null)
        {
            foreach (var (name, value) in JsonSerializer.SerializeToNode(extra)!.AsObject())
            {
                agent[name] = value?.DeepClone();
            }
        }

        File.WriteAllText(Path.Combine(home, ".maxwell", "agents.json"), new JsonArray(agent).ToJsonString());
        return new MaxwellSessionService(new MaxwellPaths(homeRoot: home, workingRoot: work)) { AllowAllTools = true };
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
    public async Task TheModelsLimits_SetTheWindowAndTheReplyLimit_AndEachRequestCarriesCacheAndThinking()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        Assert.Equal(200_000, session.Context.ContextWindow);

        await Send(service, session, "hello");

        var request = Assert.Single(_server.Requests);
        Assert.Equal(Key, request.ApiKey);
        Assert.Equal(32_000, (int)request.Body["max_tokens"]!);           // 64k model max, capped
        Assert.Equal("ephemeral", (string)request.Body["cache_control"]!["type"]!);
        Assert.Equal("5m", (string)request.Body["cache_control"]!["ttl"]!);
        Assert.Equal("adaptive", (string)request.Body["thinking"]!["type"]!);
        Assert.True(request.Body["stream"]!.GetValue<bool>());
        Assert.NotNull(request.Body["system"]);
    }

    [Fact]
    public async Task SettingsInAgentsJson_ReachTheRequest()
    {
        var service = CreateService(extra: new { maxOutputTokens = 4000, promptCache = "off", thinking = "off", effort = "low" });
        var session = await service.ResolveAsync(new SessionResolutionRequest());

        await Send(service, session, "hello");

        var body = Assert.Single(_server.Requests).Body;
        Assert.Equal(4000, (int)body["max_tokens"]!);
        Assert.Null(body["cache_control"]);
        Assert.Equal("disabled", (string)body["thinking"]!["type"]!);
        Assert.Equal("low", (string)body["output_config"]!["effort"]!);
    }

    [Fact]
    public async Task AToolRoundTrip_WithThinkingKept_AndTheResultAsText()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());

        var events = await Send(service, session, "please read the notes");

        Assert.Contains(events, e => e is ToolCallCompleted { ToolName: "read", Succeeded: true });
        Assert.Equal("The file has notes.", string.Concat(events.OfType<StreamChunk>().Where(c => !c.IsReasoning).Select(c => c.Text)).Trim());
        Assert.Contains(events, e => e is StreamChunk { IsReasoning: true });

        var second = _server.Requests.Last().Body;
        var messages = second["messages"]!.AsArray();
        var assistant = messages[1]!["content"]!.AsArray();
        Assert.Contains(assistant, block => (string?)block!["type"] == "thinking" && (string?)block["signature"] == "c2ln"); // signed thinking sent back
        var result = messages[2]!["content"]!.AsArray().Single(b => (string?)b!["type"] == "tool_result")!;
        Assert.StartsWith("notes.txt (2 lines):\n1\tline one", (string)result["content"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheContextCount_IncludesCachedTokens()
    {
        var service = CreateService();
        var session = await service.ResolveAsync(new SessionResolutionRequest());

        await Send(service, session, "hello");

        // input 150 + cache read 1800 + cache write 100 + output 25
        Assert.Equal(2075, session.Record.ContextTokens);
    }

    [Fact]
    public async Task AnUnknownModel_LeavesTheWindowUnknown()
    {
        var service = CreateService(model: "no-such-model");
        var session = await service.ResolveAsync(new SessionResolutionRequest());
        Assert.Null(session.Context.ContextWindow);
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

    /// <summary>Enough of Anthropic's Messages API: GET /v1/models/{id}, and streamed POST /v1/messages.</summary>
    private sealed class FakeAnthropic : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        private FakeAnthropic(int port)
        {
            Endpoint = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string Endpoint { get; }
        public ConcurrentQueue<(string? ApiKey, JsonNode Body)> Requests { get; } = new();

        public static FakeAnthropic Start()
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
                    return new FakeAnthropic(port);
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
            if (context.Request.HttpMethod == "GET")
            {
                var model = context.Request.Url!.AbsolutePath.Split('/')[^1];
                if (model == "no-such-model")
                {
                    response.StatusCode = 404;
                    await WriteAsync(response, "application/json", """{"type":"error","error":{"type":"not_found_error","message":"model"}}""");
                    return;
                }

                await WriteAsync(response, "application/json",
                    $$"""{"type":"model","id":"{{model}}","display_name":"Fake","created_at":"2026-01-01T00:00:00Z","max_input_tokens":200000,"max_tokens":64000}""");
                return;
            }

            string text;
            using (var reader = new StreamReader(context.Request.InputStream))
            {
                text = await reader.ReadToEndAsync();
            }

            var body = JsonNode.Parse(text)!;
            Requests.Enqueue((context.Request.Headers["x-api-key"], body));
            var messages = body["messages"]!.AsArray();
            var last = messages[^1]!["content"];
            var afterTool = last is JsonArray blocks && blocks.Any(b => (string?)b!["type"] == "tool_result");
            var asksToRead = !afterTool && last!.ToJsonString().Contains("read", StringComparison.Ordinal);

            var events = new StringBuilder();
            void Event(string name, object data) => events.Append($"event: {name}\ndata: {JsonSerializer.Serialize(data)}\n\n");

            Event("message_start", new
            {
                type = "message_start",
                message = new
                {
                    id = "msg_1", type = "message", role = "assistant", model = (string?)body["model"], content = Array.Empty<object>(),
                    stop_reason = (string?)null, stop_sequence = (string?)null,
                    usage = new { input_tokens = 150, cache_creation_input_tokens = 100, cache_read_input_tokens = 1800, output_tokens = 1 },
                },
            });

            var index = 0;
            if ((string?)body["thinking"]?["type"] != "disabled")
            {
                Event("content_block_start", new { type = "content_block_start", index, content_block = new { type = "thinking", thinking = "", signature = "" } });
                Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "thinking_delta", thinking = "Let me think." } });
                Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "signature_delta", signature = "c2ln" } });
                Event("content_block_stop", new { type = "content_block_stop", index });
                index++;
            }

            if (asksToRead)
            {
                Event("content_block_start", new { type = "content_block_start", index, content_block = new { type = "tool_use", id = "toolu_1", name = "read", input = new { } } });
                Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "input_json_delta", partial_json = """{"path":"notes.txt"}""" } });
                Event("content_block_stop", new { type = "content_block_stop", index });
                Event("message_delta", new { type = "message_delta", delta = new { stop_reason = "tool_use", stop_sequence = (string?)null }, usage = new { output_tokens = 25 } });
            }
            else
            {
                Event("content_block_start", new { type = "content_block_start", index, content_block = new { type = "text", text = "" } });
                Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "text_delta", text = afterTool ? "The file has notes." : "Hello." } });
                Event("content_block_stop", new { type = "content_block_stop", index });
                Event("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn", stop_sequence = (string?)null }, usage = new { output_tokens = 25 } });
            }

            Event("message_stop", new { type = "message_stop" });
            await WriteAsync(response, "text/event-stream", events.ToString());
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
