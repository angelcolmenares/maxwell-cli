using Maxwell.Agents;
using Maxwell.Agents.Attachments;
using Microsoft.Extensions.AI;
using Maxwell.App.Rendering;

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

        // bash/write/edit calls the permission rules don't settle are asked here.
        service.PermissionPrompt = new ConsolePermissionPrompt(renderer);

        while (true)
        {
            var input = editor.ReadLine("you> ");

            if (input is null)
            {
                // Ctrl+D / stdin closed.
                break;
            }

            var trimmed = input.Trim();
            if (IsExitCommand(trimmed))
            {
                break;
            }

            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("/permissions", StringComparison.OrdinalIgnoreCase))
            {
                PermissionsCommand(session, trimmed["/permissions".Length..].Trim());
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

            if (!await RunTurnAsync(service, session, trimmed, renderer, editor))
            {
                continue; // interrupted: no usage line
            }

            PrintUsage(session);
            Console.WriteLine();
        }

        Console.WriteLine();
        Console.WriteLine($"Saved. Resume with: maxwell-cli --session {session.Record.SessionId}");
    }

    /// <summary><c>/permissions</c> shows the rules in effect; <c>/permissions off|on</c> stops/resumes asking for this session.</summary>
    private static void PermissionsCommand(ActiveSession session, string argument)
    {
        var policy = session.Permissions;
        switch (argument.ToLowerInvariant())
        {
            case "off":
                policy.AllowAll = true;
                StreamRenderer.WriteLine("  bash/write/edit will run without asking for the rest of this session (deny rules still apply).", ConsoleColor.Yellow);
                return;

            case "on":
                policy.AllowAll = false;
                policy.AcceptEdits = false;
                StreamRenderer.WriteLine("  asking again before bash/write/edit that your rules don't allow.", ConsoleColor.DarkGray);
                return;

            case "":
                break;

            default:
                StreamRenderer.WriteLine("  usage: /permissions [on|off]", ConsoleColor.Yellow);
                return;
        }

        var mode = policy.AllowAll ? "off - nothing is asked (deny rules still apply)"
            : policy.AcceptEdits ? "on - edits inside the project accepted for this session"
            : "on";
        StreamRenderer.WriteLine($"  asking: {mode}", null);
        StreamRenderer.WriteLine("  always allowed: read-only commands (ls, cat, grep, git status/log/diff, ...)", ConsoleColor.DarkGray);
        foreach (var rule in policy.AllowRules)
        {
            StreamRenderer.WriteLine($"  allow  {rule.Text}", ConsoleColor.Green);
        }

        foreach (var rule in policy.DenyRules)
        {
            StreamRenderer.WriteLine($"  deny   {rule.Text}", ConsoleColor.Red);
        }

        foreach (var ignored in policy.IgnoredProjectAllowRules)
        {
            StreamRenderer.WriteLine($"  ignored {ignored} (allow rules in the project's .maxwell/permissions.json don't count)", ConsoleColor.Yellow);
        }

        foreach (var problem in policy.Problems)
        {
            StreamRenderer.WriteLine($"  ✗ {problem}", ConsoleColor.Yellow);
        }

        if (policy.UserProjectFile is { } file)
        {
            StreamRenderer.WriteLine($"  \"[a] always\" saves to {file}", ConsoleColor.DarkGray);
        }
    }

    /// <summary>exit, quit, :q, /exit, /quit, /q - any case.</summary>
    internal static bool IsExitCommand(string input) =>
        input.ToLowerInvariant() is "exit" or "quit" or ":q" or "/exit" or "/quit" or "/q";

    /// <summary>
    /// Runs one turn. Ctrl+C or Esc stops it (the model call, a running tool or script, a markitdown
    /// conversion) and returns to the prompt; a second Ctrl+C while it is still stopping exits for
    /// real, as an escape hatch. Returns false when the turn was interrupted.
    /// </summary>
    private static async Task<bool> RunTurnAsync(
        MaxwellSessionService service, ActiveSession session, string prompt, StreamRenderer renderer, LineEditor editor)
    {
        using var turn = new CancellationTokenSource();

        void Interrupt()
        {
            try
            {
                turn.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The turn already finished.
            }
        }

        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            if (!turn.IsCancellationRequested)
            {
                e.Cancel = true; // first Ctrl+C: stop the turn, keep Maxwell running
                Interrupt();
            }
        };

        Console.CancelKeyPress += onCtrlC;
        var watcher = TurnKeyWatcher.Start(editor, onEscape: Interrupt);
        try
        {
            await foreach (var streamEvent in service.StreamAsync(session, prompt, turn.Token))
            {
                renderer.Handle(streamEvent);
            }

            renderer.EndTurn();
            return true;
        }
        catch (Exception) when (turn.IsCancellationRequested)
        {
            renderer.EndTurn(interrupted: true);
            return false;
        }
        catch (Exception ex)
        {
            renderer.EndTurn();
            StreamRenderer.WriteLine($"error> {ex.Message}", ConsoleColor.Red);
            return true;
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
            if (watcher is not null)
            {
                await watcher.DisposeAsync();
            }
        }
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
        Console.WriteLine("Type /exit (or /quit, /q, exit) to end the chat - or Ctrl+C on an empty prompt.");
        Console.WriteLine("Esc or Ctrl+C stops the agent mid-answer. Attach files with @path (Tab completes, or @\"path with spaces\").");
        Console.WriteLine("/verbose shows each tool's output; /markdown switches answer formatting off/on.");
        Console.WriteLine(session.Permissions.AllowAll
            ? "Permissions: off (--allow-all) - bash/write/edit run without asking."
            : "bash/write/edit ask first unless your rules allow them; /permissions shows them.");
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
