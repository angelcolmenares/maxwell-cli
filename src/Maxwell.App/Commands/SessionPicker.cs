using Maxwell.Agents;
using Maxwell.Agents.Models;

namespace Maxwell.App.Commands;

/// <summary>
/// <c>maxwell-cli -r</c> (or a folder whose chats start with "ask"): the recent chats, to continue one.
/// <code>
///   Recent chats in this folder:
///     1. arreglar el buscador de cuerpos celestes      Coder      12 turns  10 min ago
///     2. convertir los PDF de contratos                Maxwell     3 turns  yesterday
///   [1-2, Enter = 1, Esc = new session] ›
/// </code>
/// </summary>
public static class SessionPicker
{
    public const int Listed = 10;

    /// <returns>The session chosen, or null for Esc (a new one).</returns>
    public static string? Choose(IReadOnlyList<SessionSummary> sessions, Func<SessionSummary, int> turns) =>
        Choose(sessions, turns, DateTimeOffset.Now, () => Console.ReadKey(intercept: true), Console.Write);

    internal static string? Choose(IReadOnlyList<SessionSummary> sessions, Func<SessionSummary, int> turns, DateTimeOffset now, Func<ConsoleKeyInfo> readKey, Action<string> write)
    {
        var shown = sessions.Take(Listed).ToList();
        var agentWidth = shown.Max(s => s.Agent.Length);
        write("  Recent chats in this folder:\n");
        for (var i = 0; i < shown.Count; i++)
        {
            var session = shown[i];
            var count = turns(session);
            write($"    {i + 1,2}. {Shorten(session.Title, 48),-48}  {session.Agent.PadRight(agentWidth)}  {count,3} turn{(count == 1 ? " " : "s")}  {When(session.UpdatedAt, now)}\n");
        }

        if (sessions.Count > shown.Count)
        {
            write($"        ({sessions.Count - shown.Count} older: /sessions in the chat lists them all)\n");
        }

        return NumberedChoice.Read(shown.Count, "new session", readKey, write) is { } index ? shown[index].SessionId : null;
    }

    private static string Shorten(string text, int width)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= width ? line : line[..(width - 1)] + "…";
    }

    internal static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var ago = now - at;
        return ago.TotalMinutes < 1 ? "just now"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago"
            : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} h ago"
            : ago.TotalDays < 2 ? "yesterday"
            : ago.TotalDays < 30 ? $"{(int)ago.TotalDays} days ago"
            : at.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}
