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

        var typed = string.Empty;
        write($"  [1-{agents.Count}, Enter = 1, Esc = not now] › ");
        while (true)
        {
            var key = readKey();
            switch (key.Key)
            {
                case ConsoleKey.Escape:
                    write("\n");
                    return null;

                case ConsoleKey.Enter:
                    var choice = typed.Length == 0 ? 1 : int.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);
                    if (choice >= 1 && choice <= agents.Count)
                    {
                        write("\n");
                        return agents[choice - 1].Name;
                    }

                    // Out of range: start over.
                    write(new string('\b', typed.Length) + new string(' ', typed.Length) + new string('\b', typed.Length));
                    typed = string.Empty;
                    break;

                case ConsoleKey.Backspace when typed.Length > 0:
                    typed = typed[..^1];
                    write("\b \b");
                    break;

                default:
                    if (char.IsAsciiDigit(key.KeyChar) && typed.Length < 3)
                    {
                        typed += key.KeyChar;
                        write(key.KeyChar.ToString());
                    }

                    break;
            }
        }
    }
}
