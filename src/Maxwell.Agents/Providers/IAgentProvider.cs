using Maxwell.Agents.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Providers;

/// <summary>
/// Builds an <see cref="AIAgent"/> for a given connection + agent config. Implement
/// this once per backend (OpenAI-compatible, Anthropic, Azure, Google, ...) and
/// register it in an <see cref="AgentProviderRegistry"/> keyed by
/// <see cref="ConnectionConfig.ClientType"/>; <see cref="MaxwellSessionService"/>
/// never needs to know which implementation it's talking to.
///
/// Built-in providers are registered at startup by <see cref="MaxwellSessionService"/>.
/// Plugins register additional ones via <see cref="Plugins.IMaxwellPlugin.ConfigureProviders"/>.
/// </summary>
public interface IAgentProvider
{
    AIAgent CreateAgent(ConnectionConfig connection, AgentConfig agentConfig, string instructions, IList<AITool>? tools = null);

    /// <summary>
    /// Like <see cref="CreateAgent(ConnectionConfig, AgentConfig, string, IList{AITool}?)"/>, with a decorator
    /// for the agent's chat client: providers that can should put it directly around the client that talks
    /// to the model (below the function-calling loop, so it sees every model call). Maxwell uses it to keep
    /// one long turn from overflowing the context window. Providers that don't override this ignore it.
    /// </summary>
    AIAgent CreateAgent(
        ConnectionConfig connection,
        AgentConfig agentConfig,
        string instructions,
        IList<AITool>? tools,
        Func<IChatClient, IChatClient>? decorateChatClient) =>
        CreateAgent(connection, agentConfig, instructions, tools);

    /// <summary>
    /// What the server says about the model: its context window and largest reply, when it can tell
    /// (llama.cpp's <c>/props</c>, Anthropic's models API). Called before <see cref="CreateAgent(ConnectionConfig, AgentConfig, string, IList{AITool}?, Func{IChatClient, IChatClient}?)"/>.
    /// Null when unknown; then agents.json's <c>contextWindow</c> is the way to tell Maxwell.
    /// </summary>
    Task<ModelLimits?> GetModelLimitsAsync(ConnectionConfig connection, AgentConfig agentConfig, CancellationToken cancellationToken = default) =>
        Task.FromResult<ModelLimits?>(null);
}

/// <summary>A model's limits in tokens; either may be unknown.</summary>
/// <param name="ContextWindow">The most the model can read: instructions, tools, conversation.</param>
/// <param name="MaxOutputTokens">The longest reply it can write.</param>
public sealed record ModelLimits(int? ContextWindow, int? MaxOutputTokens);
