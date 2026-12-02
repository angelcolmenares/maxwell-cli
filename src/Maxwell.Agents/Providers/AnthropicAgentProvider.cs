using System.Collections.Concurrent;
using System.Text.Json;
using AgentFrameworkToolkit.Anthropic;
using Anthropic;
using Anthropic.Models.Messages;
using Maxwell.Agents.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Providers;

/// <summary>
/// Claude, through Anthropic's Messages API (the official C# SDK). A connection with
/// <c>"clientType": "Anthropic"</c>; its <c>apiKey</c> (or the ANTHROPIC_API_KEY environment variable when
/// that's empty), and optionally an <c>endpoint</c> for a proxy or another host of the API.
///
/// Built the way AgentFrameworkToolkit.Anthropic builds its agents - the SDK's chat client inside a
/// ChatClientAgent, the request details (max_tokens, caching, thinking, effort) in the SDK's own
/// MessageCreateParams - but with Maxwell's chat-client decorator in between, which the toolkit has no
/// hook for: it keeps one long turn from overflowing the context window.
///
/// What differs from the OpenAI-compatible provider, per agent (agents.json):
/// <list type="bullet">
///   <item><c>maxOutputTokens</c>: the API requires one. Default: the model's maximum (from the models
///   API), capped at <see cref="DefaultMaxOutputCap"/> - not the SDK's 1024, which would cut off most replies.</item>
///   <item><c>promptCache</c>: "5m" (default), "1h" or "off". An agent resends the conversation on every
///   call; cached, the repeated part costs about a tenth.</item>
///   <item><c>thinking</c>: "adaptive" (default) or "off"; <c>effort</c>: low … max.</item>
/// </list>
/// The context window comes from the models API (<c>max_input_tokens</c>).
/// </summary>
public sealed class AnthropicAgentProvider : IAgentProvider
{
    /// <summary>Default reply limit when the model allows more: long enough for any answer, without reserving huge outputs.</summary>
    public const int DefaultMaxOutputCap = 32_000;

    /// <summary>When the models API can't be asked (offline, a proxy without it).</summary>
    public const int FallbackMaxOutputTokens = 8_192;

    // Model limits by (endpoint, model), fetched once per process.
    private readonly ConcurrentDictionary<(string, string), ModelLimits?> _limits = new();

    public AIAgent CreateAgent(ConnectionConfig connection, AgentConfig agentConfig, string instructions, IList<AITool>? tools = null) =>
        CreateAgent(connection, agentConfig, instructions, tools, decorateChatClient: null);

    public AIAgent CreateAgent(
        ConnectionConfig connection,
        AgentConfig agentConfig,
        string instructions,
        IList<AITool>? tools,
        Func<IChatClient, IChatClient>? decorateChatClient)
    {
        var maxOutputTokens = MaxOutputTokens(agentConfig, _limits.GetValueOrDefault(Key(connection, agentConfig)));
        IChatClient chatClient = new ToolResultTextChatClient(Client(connection).AsIChatClient(agentConfig.Model, maxOutputTokens));
        if (decorateChatClient is not null)
        {
            chatClient = decorateChatClient(chatClient);
        }

        var options = new ChatClientAgentOptions
        {
            Name = agentConfig.Name,
            ChatOptions = BuildChatOptions(agentConfig, instructions, tools, maxOutputTokens),
        };

        // ChatClientAgent adds the function-calling loop on top, so the decorator sees every model call.
        return new ChatClientAgent(chatClient, options);
    }

    /// <summary>The model's context window and largest reply, from <c>GET /v1/models/{model}</c>.</summary>
    public async Task<ModelLimits?> GetModelLimitsAsync(ConnectionConfig connection, AgentConfig agentConfig, CancellationToken cancellationToken = default)
    {
        var key = Key(connection, agentConfig);
        if (_limits.TryGetValue(key, out var cached))
        {
            return cached;
        }

        ModelLimits? limits = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var model = await Client(connection).Models.Retrieve(agentConfig.Model, cancellationToken: timeout.Token);
            limits = new ModelLimits(ToInt(model.MaxInputTokens), ToInt(model.MaxTokens));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Unknown model name, no key yet, offline: the first message will say what's wrong; until
            // then the window is unknown (contextWindow in agents.json can say it).
        }

        _limits[key] = limits;
        return limits;
    }

    internal static int MaxOutputTokens(AgentConfig agentConfig, ModelLimits? limits) =>
        agentConfig.MaxOutputTokens is { } configured and > 0
            ? configured
            : limits?.MaxOutputTokens is { } modelMax and > 0
                ? Math.Min(modelMax, DefaultMaxOutputCap)
                : FallbackMaxOutputTokens;

    /// <summary>
    /// The agent's ChatOptions: model, reply limit, instructions, tools, and - through the SDK's
    /// MessageCreateParams, which the chat client fills in from them - caching, thinking and effort.
    /// </summary>
    internal static ChatOptions BuildChatOptions(AgentConfig agentConfig, string instructions, IList<AITool>? tools, int maxOutputTokens)
    {
        var cache = PromptCache(agentConfig.PromptCache);
        var thinking = Thinking(agentConfig.Thinking);
        var effort = Effort(agentConfig.Effort);
        var model = agentConfig.Model;

        return new ChatOptions
        {
            ModelId = model,
            MaxOutputTokens = maxOutputTokens,
            Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions,
            Tools = tools,
            RawRepresentationFactory = _ => new MessageCreateParams
            {
                Model = model,
                MaxTokens = maxOutputTokens,
                Messages = [],
                Thinking = thinking,
                CacheControl = cache,
                OutputConfig = effort is null ? null : new OutputConfig { Effort = effort.Value },
            },
        };
    }

    /// <summary>Top-level cache_control: the API caches the conversation so far and reads it back on the next call.</summary>
    internal static CacheControlEphemeral? PromptCache(string? setting) => (setting ?? "5m").Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "false" or "" => null,
        "1h" => new CacheControlEphemeral { Ttl = Ttl.Ttl1h },
        "5m" => new CacheControlEphemeral { Ttl = Ttl.Ttl5m },
        var other => throw new InvalidOperationException($"promptCache must be \"5m\", \"1h\" or \"off\", not \"{other}\""),
    };

    internal static ThinkingConfigParam Thinking(string? setting) => (setting ?? "adaptive").Trim().ToLowerInvariant() switch
    {
        "adaptive" or "on" or "true" => new ThinkingConfigParam(new ThinkingConfigAdaptive()),
        "off" or "none" or "false" => new ThinkingConfigParam(new ThinkingConfigDisabled()),
        var other => throw new InvalidOperationException($"thinking must be \"adaptive\" or \"off\", not \"{other}\""),
    };

    internal static Effort? Effort(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "low" => Anthropic.Models.Messages.Effort.Low,
        "medium" => Anthropic.Models.Messages.Effort.Medium,
        "high" => Anthropic.Models.Messages.Effort.High,
        "xhigh" => Anthropic.Models.Messages.Effort.Xhigh,
        "max" => Anthropic.Models.Messages.Effort.Max,
        var other => throw new InvalidOperationException($"effort must be low, medium, high, xhigh or max, not \"{other}\""),
    };

    /// <summary>The connection's key, or ANTHROPIC_API_KEY when it's empty (or the "no-key" placeholder).</summary>
    internal static string ApiKey(ConnectionConfig connection) =>
        connection.Options.ApiKey is { Length: > 0 } key && key != "no-key"
            ? key
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
              ?? throw new InvalidOperationException(
                  $"connection '{connection.Name}' has no apiKey, and ANTHROPIC_API_KEY isn't set. " +
                  "Put the key in connections.json (options.apiKey) or in that environment variable.");

    private static AnthropicClient Client(ConnectionConfig connection) =>
        new AnthropicConnection
        {
            ApiKey = ApiKey(connection),
            Endpoint = string.IsNullOrWhiteSpace(connection.Options.Endpoint) ? null : connection.Options.Endpoint.Trim(),
        }.GetClient();

    private static (string, string) Key(ConnectionConfig connection, AgentConfig agentConfig) =>
        (connection.Options.Endpoint ?? string.Empty, agentConfig.Model);

    private static int? ToInt(long? value) => value is > 0 ? (int)Math.Min(value.Value, int.MaxValue) : null;

    /// <summary>
    /// Tool results reach the chat client as JSON values; the SDK sends a plain string as text but
    /// serializes anything else - so a tool's text output (a JSON string) would arrive quoted, with
    /// its newlines as \n: harder to read and longer. This hands the SDK the string itself. The
    /// stored history isn't touched; only the request's copy.
    /// </summary>
    internal sealed class ToolResultTextChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetResponseAsync(Unwrap(messages), options, cancellationToken);

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetStreamingResponseAsync(Unwrap(messages), options, cancellationToken);

        internal static IEnumerable<ChatMessage> Unwrap(IEnumerable<ChatMessage> messages) =>
            messages.Select(message =>
            {
                if (!message.Contents.Any(c => c is FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.String } }))
                {
                    return message;
                }

                var contents = message.Contents
                    .Select(c => c is FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.String } text } result
                        ? new FunctionResultContent(result.CallId, text.GetString()) { Exception = result.Exception }
                        : c)
                    .ToList();
                return new ChatMessage(message.Role, contents)
                {
                    AuthorName = message.AuthorName,
                    MessageId = message.MessageId,
                    AdditionalProperties = message.AdditionalProperties,
                };
            });
    }
}
