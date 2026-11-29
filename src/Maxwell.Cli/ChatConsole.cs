using Maxwell.Agents;
using Maxwell.Agents.Attachments;
using Microsoft.Extensions.AI;

namespace Maxwell.Cli;

internal static class ChatConsole
{
    public static async Task RunAsync(MaxwellSessionService service, ActiveSession session, string workingRoot)
    {
        PrintBanner(session);

        // Tab completes @file references relative to the working directory; Up/Down recall earlier prompts.
        var editor = new LineEditor(workingRoot);
        var renderer = new StreamRenderer(session.Record.Agent);

        // Project libraries need the user's OK the first time they run; the chat can ask.
        service.LibraryApprover = new ConsoleLibraryApprover(renderer);

        while (true)
        {
            var input = editor.ReadLine("you> ");

            if (input is null)
            {
                // Ctrl+D / stdin closed.
                break;
            }

            var trimmed = input.Trim();
            if (trimmed is "exit" or "quit" or ":q")
            {
                break;
            }

            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed is "/markdown")
            {
                renderer.RenderMarkdown = !renderer.RenderMarkdown;
                StreamRenderer.WriteLine($"  markdown rendering {(renderer.RenderMarkdown ? "on" : "off")}", ConsoleColor.DarkGray);
                continue;
            }

            if (trimmed is "/verbose")
            {
                renderer.ShowToolOutput = !renderer.ShowToolOutput;
                StreamRenderer.WriteLine($"  tool output {(renderer.ShowToolOutput ? "on" : "off")}", ConsoleColor.DarkGray);
                continue;
            }

            try
            {
                await foreach (var streamEvent in service.StreamAsync(session, trimmed))
                {
                    renderer.Handle(streamEvent);
                }
            }
            catch (Exception ex)
            {
                renderer.EndTurn();
                StreamRenderer.WriteLine($"error> {ex.Message}", ConsoleColor.Red);
            }
            finally
            {
                renderer.EndTurn();
            }

            PrintUsage(session);
            Console.WriteLine();
        }

        Console.WriteLine();
        Console.WriteLine($"Saved. Resume with: maxwell-cli --session {session.Record.SessionId}");
    }

    private static void PrintBanner(ActiveSession session)
    {
        Console.WriteLine("Maxwell CLI");
        Console.WriteLine($"  agent:   {session.Record.Agent}");
        Console.WriteLine($"  session: {session.Record.SessionId}{(session.IsNewSession ? " (new)" : "")}");
        if (session.Record.BranchedFromSessionId is { } from)
        {
            Console.WriteLine($"  branched from: {from}");
        }
        Console.WriteLine("Type 'exit' to end the chat. Attach files with @path (Tab completes, or @\"path with spaces\").");
        Console.WriteLine("/verbose shows each tool's output; /markdown switches answer formatting off/on.");
        Console.WriteLine();

        foreach (var turn in session.Record.Turns)
        {
            foreach (var call in turn.ToolCalls ?? [])
            {
                var (toolLine, toolColor) = StreamRenderer.FormatToolCall(call);
                StreamRenderer.WriteLine(toolLine, toolColor);
            }

            if (turn.Role == "user")
            {
                Console.WriteLine($"you> {turn.Content}");
            }
            else
            {
                StreamRenderer.PrintAnswer(session.Record.Agent, turn.Content, markdown: !Console.IsOutputRedirected);
            }
            foreach (var attachment in turn.Attachments ?? [])
            {
                var (attachLine, attachColor) = StreamRenderer.FormatAttachment(attachment);
                StreamRenderer.WriteLine(attachLine, attachColor);
            }
        }

        if (session.Record.Turns.Count > 0)
        {
            Console.WriteLine();
        }
    }

    /// <summary>
    /// Prints token usage for the reply that was just streamed, plus a running
    /// session total. StreamAsync appends the assistant's ChatTurnRecord (with its
    /// Usage) before it finishes, so by the time the `await foreach` in the caller
    /// completes, session.Record.Turns[^1] is that turn.
    /// </summary>
    private static void PrintUsage(ActiveSession session)
    {
        if (session.Record.Turns.Count == 0 || session.Record.Turns[^1].Role != "assistant")
        {
            return;
        }

        var turnUsage = session.Record.Turns[^1].Usage;
        if (turnUsage is null)
        {
            return;
        }

        var cumulative = session.Record.CumulativeUsage;

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(
            $"[tokens] this turn — in: {Format(turnUsage.InputTokenCount)}, " +
            $"out: {Format(turnUsage.OutputTokenCount)}, " +
            $"total: {Format(turnUsage.TotalTokenCount)}" +
            // For a stateful chat, this turn's input already includes the whole
            // prior conversation, so it's a reasonable stand-in for "how full is
            // the context window right now" (exact only if the model doesn't
            // trim/summarize older turns itself).
            $"  |  context so far (≈): {Format(turnUsage.InputTokenCount)}");

        if (cumulative is not null)
        {
            Console.WriteLine(
                $"[tokens] session total — in: {Format(cumulative.InputTokenCount)}, " +
                $"out: {Format(cumulative.OutputTokenCount)}, " +
                $"total: {Format(cumulative.TotalTokenCount)}");
        }

        var speed = session.Record.Turns[^1].Speed;
        if (speed is not null)
        {
            var ttft = speed.TimeToFirstTokenSeconds is { } t ? $"{t:0.00}s" : "n/a";
            Console.WriteLine(
                $"[speed] {speed.OutputTokenCount} tokens in {speed.TotalDurationSeconds:0.00}s " +
                $"→ {speed.TokensPerSecond:0.0} tok/s (first token: {ttft})");
        }

        Console.ResetColor();
    }

    private static string Format(long? value) => value?.ToString() ?? "?";
}
