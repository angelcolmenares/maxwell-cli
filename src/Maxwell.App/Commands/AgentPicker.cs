using Maxwell.Agents.Models;

namespace Maxwell.App.Commands;

/// <summary>
/// The numbered list to choose a project's default agent from - the first time a chat opens in a folder
/// with none, and on <c>/agent default</c>:
/// <code>
///   This folder has no default agent yet. Which one should Maxwell use here?
///     1. Maxwell          qwen4-35b-a3b-ultra · strata
///     2. ImageAssistant   swift-1.5 · strata
///   [1-2, Enter = 1, Esc = not now] ›
/// </code>
/// </summary>
public static class AgentPicker
{
    /// <returns>The agent chosen, or null for Esc (not now).</returns>
    public static string? Choose(IReadOnlyList<AgentConfig> agents, string question, string? current = null) =>
        Choose(agents, question, current, () => Console.ReadKey(intercept: true), Console.Write);

    /// <summary>The same, reading keys from <paramref name="readKey"/> and writing to <paramref name="write"/> (tests).</summary>
    internal static string? Choose(IReadOnlyList<AgentConfig> agents, string question, string? current, Func<ConsoleKeyInfo> readKey, Action<string> write)
    {
        var width = agents.Max(a => a.Name.Length);
        write($"  {question}\n");
        for (var i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            var marker = string.Equals(agent.Name, current, StringComparison.OrdinalIgnoreCase) ? "  (current default)" : string.Empty;
            write($"    {i + 1}. {agent.Name.PadRight(width)}   {agent.Model} · {agent.Connection}{marker}\n");
        }

        return NumberedChoice.Read(agents.Count, "not now", readKey, write) is { } index ? agents[index].Name : null;
    }
}
