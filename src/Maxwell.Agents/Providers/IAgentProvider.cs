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
}
