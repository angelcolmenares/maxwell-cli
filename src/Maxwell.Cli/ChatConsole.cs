using Maxwell.Agents;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Context;
using Microsoft.Extensions.AI;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

internal static class ChatConsole
{
    /// <param name="firstPrompt">Sent as if typed before the first "you>" (--prompt / --file); then the chat goes on.</param>
    public static async Task<int> RunAsync(MaxwellSessionService service, ActiveSession session, string workingRoot, string? firstPrompt = null)
    {
        PrintBanner(session);

        // Tab completes /commands (with agent names and session ids) and @file references relative to
        // the working directory; Up/Down recall earlier prompts.
        var editor = new LineEditor((line, cursor) =>
            ChatCommandCompleter.Complete(line, cursor,
                () => service.LoadAgents().Select(a => a.Name),
                () => service.ListSessions().Select(s => s.SessionId))
            ?? AttachmentPathCompleter.Complete(line, cursor, workingRoot));

        // Alt+V and /paste: images and files from the clipboard, as @references at the cursor.
        var clipboard = new ClipboardPaste(workingRoot);
        editor.Paste = () => clipboard.PasteAsync().GetAwaiter().GetResult();
        clipboard.OfferCleanup();

        // The session and its renderer can change mid-chat (/new, /switch, /fork, /agent).
        var chat = new ChatState(service, session) { Editor = editor, Clipboard = clipboard };
        chat.Use(session);

        while (true)
        {
            session = chat.Session;
            var renderer = chat.Renderer;
            var input = firstPrompt is { } given ? EchoFirstPrompt(given) : editor.ReadLine("you> ");
            firstPrompt = null;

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

            if (trimmed.StartsWith('/') && await SessionCommands.TryHandleAsync(trimmed, chat))
            {
                Console.WriteLine();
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

            if (trimmed is "/context")
            {
                PrintContextReport(service.GetContextReport(session));
                continue;
            }

            if (trimmed is "/compact")
            {
                if (await RunTurnAsync(token => service.CompactAsync(session, token), renderer, editor))
                {
                    PrintContextLine(session);
                }

                Console.WriteLine();
                continue;
            }

            if (IsUnknownCommand(trimmed))
            {
                StreamRenderer.WriteLine($"  unknown command {trimmed.Split(' ')[0]} - /help lists them", ConsoleColor.Yellow);
                continue;
            }

            if (!await RunTurnAsync(token => service.StreamAsync(session, trimmed, token), renderer, editor))
            {
                continue; // interrupted: no usage line
            }

            PrintUsage(session);
            PrintContextLine(session);
            Console.WriteLine();
        }

        Console.WriteLine();
        Console.WriteLine($"Saved. Resume with: maxwell-cli --session {chat.Session.Record.SessionId}");
        return 0;
    }

    /// <summary><c>/permissions</c> shows the rules in effect; <c>/permissions off|on</c> stops/resumes asking for this session.</summary>
    private static void PermissionsCommand(ActiveSession session, string argument)
    {
        var policy = session.Permissions;
        var words = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0 && words[0].ToLowerInvariant() is "add-dir" or "remove-dir")
        {
            var folder = words.Length > 1 ? words[1].Trim().Trim('"') : string.Empty;
            if (folder.Length == 0)
            {
                StreamRenderer.WriteLine($"  usage: /permissions {words[0].ToLowerInvariant()} <folder>", ConsoleColor.Yellow);
            }
            else if (words[0].Equals("add-dir", StringComparison.OrdinalIgnoreCase))
            {
                var added = policy.AddDirectory(folder);
                StreamRenderer.WriteLine(added is not null
                    ? $"  {added} is now also a place to work: edits there are covered like the project's, and bash rules for it are scoped to it (saved for this project)."
                    : $"  {folder} isn't an existing folder", added is null ? ConsoleColor.Yellow : ConsoleColor.DarkGray);
            }
            else
            {
                StreamRenderer.WriteLine(policy.RemoveDirectory(folder)
                    ? $"  removed {folder} from the folders to work in"
                    : $"  {folder} isn't one of the folders to work in", ConsoleColor.DarkGray);
            }

            return;
        }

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
                StreamRenderer.WriteLine("  usage: /permissions [on|off] | add-dir <folder> | remove-dir <folder>", ConsoleColor.Yellow);
                return;
        }

        var mode = policy.AllowAll ? "off - nothing is asked (deny rules still apply)"
            : policy.AcceptEdits ? "on - edits inside the project accepted for this session"
            : "on";
        StreamRenderer.WriteLine($"  asking: {mode}", null);
        StreamRenderer.WriteLine("  always allowed: read-only commands (ls, cat, grep, git status/log/diff, ...)", ConsoleColor.DarkGray);
        foreach (var directory in policy.Directories)
        {
            StreamRenderer.WriteLine($"  folder {directory} (also a place to work)", ConsoleColor.Cyan);
        }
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

        foreach (var ignored in policy.IgnoredProjectDirectories)
        {
            StreamRenderer.WriteLine($"  ignored folder {ignored} (\"directories\" in the project's .maxwell/permissions.json don't count)", ConsoleColor.Yellow);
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

    /// <summary>Shows a --prompt/--file prompt as if it had been typed (long ones shortened).</summary>
    private static string EchoFirstPrompt(string prompt)
    {
        var lines = prompt.ReplaceLineEndings("\n").Split('\n');
        Console.WriteLine($"you> {lines[0]}");
        if (lines.Length > 1)
        {
            StreamRenderer.WriteLine($"     … {lines.Length - 1} more line{(lines.Length == 2 ? "" : "s")}", ConsoleColor.DarkGray);
        }

        return prompt;
    }

    /// <summary>
    /// --single-turn: send <paramref name="prompt"/>, show the work, print the answer, exit.
    /// When stdout is redirected (a file, a pipe), it gets only the answer, as plain text - tool lines,
    /// token counts and the session id go to stderr - so <c>maxwell-cli -t -p "…" &gt; out.md</c> is just
    /// the answer. Without a keyboard (stdin piped), nothing is asked: bash/write/edit run only where
    /// your rules (or --allow-all) allow, as in `work`.
    /// </summary>
    /// <returns>0 answered; 1 the turn failed; 130 canceled (Ctrl+C).</returns>
    public static async Task<int> RunSingleTurnAsync(MaxwellSessionService service, ActiveSession session, string prompt)
    {
        var answerOut = Console.Out;
        var redirected = Console.IsOutputRedirected;
        if (redirected)
        {
            Console.SetOut(Console.Error);
        }

        var renderer = new StreamRenderer(session.Record.Agent) { RenderMarkdown = !Console.IsErrorRedirected || !redirected };
        if (!Console.IsInputRedirected)
        {
            service.LibraryApprover = new ConsoleLibraryApprover(renderer);
            service.PermissionPrompt = new ConsolePermissionPrompt(renderer);
        }

        using var turn = new CancellationTokenSource();
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            e.Cancel = true;
            turn.Cancel();
        };
        Console.CancelKeyPress += onCtrlC;

        try
        {
            if (!redirected)
            {
                EchoFirstPrompt(prompt);
            }

            await foreach (var streamEvent in service.StreamAsync(session, prompt, turn.Token))
            {
                renderer.Handle(streamEvent);
            }

            renderer.EndTurn();
            PrintUsage(session);
            StreamRenderer.WriteLine($"[session] {session.Record.SessionId} - continue with: maxwell-cli --session {session.Record.SessionId}", ConsoleColor.DarkGray);

            if (redirected)
            {
                var answer = session.Record.Turns.LastOrDefault(t => t.Role == "assistant")?.Content ?? string.Empty;
                answerOut.WriteLine(answer.TrimEnd());
                answerOut.Flush();
            }

            return 0;
        }
        catch (Exception) when (turn.IsCancellationRequested)
        {
            renderer.EndTurn(interrupted: true);
            return 130;
        }
        catch (Exception ex)
        {
            renderer.EndTurn();
            StreamRenderer.WriteLine($"error> {ex.Message}", ConsoleColor.Red);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
            if (redirected)
            {
                Console.SetOut(answerOut);
            }
        }
    }

    /// <summary>
    /// "/word" that isn't a command - a typo, not a prompt. A path ("/home/me/x.txt is broken") or
    /// anything with a second "/" in its first word is a prompt.
    /// </summary>
    internal static bool IsUnknownCommand(string input)
    {
        var first = input.Split(' ')[0];
        return first.Length > 1 && first[0] == '/' && first.IndexOf('/', 1) < 0 && first[1..].All(char.IsAsciiLetter) &&
               !ChatCommandCompleter.Commands.Contains(first[1..].ToLowerInvariant());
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
        Func<CancellationToken, IAsyncEnumerable<StreamEvent>> run, StreamRenderer renderer, LineEditor editor)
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
            await foreach (var streamEvent in run(turn.Token))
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
        if (session.Transfer is { } transfer)
        {
            Console.WriteLine($"  continues: {transfer.FromAgent}'s conversation ({transfer.Messages} messages carried over)");
        }
        else if (session.Record.BranchedFromSessionId is { } from && session.IsNewSession)
        {
            Console.WriteLine($"  forked from: {from}");
        }
        Console.WriteLine("Type /exit (or /quit, /q, exit) to end the chat - or Ctrl+C on an empty prompt.");
        Console.WriteLine("Esc or Ctrl+C stops the agent mid-answer. Attach files with @path (Tab completes, or @\"path with spaces\").");
        Console.WriteLine("/verbose shows each tool's output; /markdown switches answer formatting off/on.");
        Console.WriteLine("/context shows how full the model's context is; /compact summarizes older turns to free it.");
        Console.WriteLine("/sessions, /new, /switch, /fork and /agent move between sessions and agents; /help lists every command.");
        Console.WriteLine(session.Permissions.AllowAll
            ? "Permissions: off (--allow-all) - bash/write/edit run without asking."
            : "bash/write/edit and launching workflows ask first unless your rules allow them; /permissions shows them.");
        Console.WriteLine();

        var turns = session.Record.Turns;
        for (var index = 0; index < turns.Count; index++)
        {
            var turn = turns[index];
            foreach (var call in turn.ToolCalls ?? [])
            {
                var (toolLine, toolColor) = StreamRenderer.FormatToolCall(call);
                StreamRenderer.WriteLine(toolLine, toolColor);
            }

            if (turn.Role == Maxwell.Agents.Models.ChatTurnRecord.CompactionRole)
            {
                StreamRenderer.WriteLine($"  ── {turn.Content} ──", ConsoleColor.DarkGray);
            }
            else if (turn.Role == Maxwell.Agents.Models.ChatTurnRecord.HandoffRole)
            {
                StreamRenderer.WriteLine($"  ── {turn.Content}: another agent continues ──", ConsoleColor.DarkGray);
            }
            else if (turn.Role == "user")
            {
                Console.WriteLine($"you> {turn.Content}");
            }
            else
            {
                StreamRenderer.PrintAnswer(AnsweredBy(turns, index, session.Record.Agent), turn.Content, markdown: !Console.IsOutputRedirected);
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
    /// Who wrote an assistant turn: its own record, or - for turns saved before turns recorded it - the
    /// agent the next handoff marker says the session moved away from; otherwise the session's agent.
    /// </summary>
    internal static string AnsweredBy(IReadOnlyList<Maxwell.Agents.Models.ChatTurnRecord> turns, int index, string sessionAgent)
    {
        if (turns[index].Agent is { } agent)
        {
            return agent;
        }

        var handoff = turns.Skip(index + 1).FirstOrDefault(t => t.Role == Maxwell.Agents.Models.ChatTurnRecord.HandoffRole);
        return handoff?.Content.Split(" → ")[0] ?? sessionAgent;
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
            $"total: {Format(turnUsage.TotalTokenCount)}");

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

    /// <summary>
    /// "[context] 23.4k / 32k (73%)" after each turn - yellow once it reaches the compaction threshold,
    /// with what happens next.
    /// </summary>
    private static void PrintContextLine(ActiveSession session)
    {
        if (session.Record.ContextTokens is not { } used)
        {
            return;
        }

        var settings = session.Context;
        var line = $"[context] {ContextFormat.Usage(used, settings.ContextWindow)}";
        if (settings.ContextWindow is null)
        {
            StreamRenderer.WriteLine($"{line}  (window size unknown - set \"contextWindow\" in agents.json)", ConsoleColor.DarkGray);
        }
        else if (settings.IsNearlyFull(used))
        {
            StreamRenderer.WriteLine(
                settings.AutoCompact
                    ? $"{line} - nearly full: older turns will be compacted before your next message"
                    : $"{line} - nearly full: /compact summarizes older turns",
                ConsoleColor.Yellow);
        }
        else
        {
            StreamRenderer.WriteLine(line, ConsoleColor.DarkGray);
        }
    }

    private static void PrintContextReport(ContextReport report)
    {
        var settings = report.Settings;
        var window = settings.ContextWindow is { } size
            ? $"{ContextFormat.Tokens(size)} tokens"
            : "unknown (the server didn't say; set \"contextWindow\" in agents.json)";
        StreamRenderer.WriteLine($"  window:   {window}", null);
        StreamRenderer.WriteLine(
            report.TokensInUse is { } used
                ? $"  in use:   {ContextFormat.Usage(used, settings.ContextWindow)}  (last reply, as counted by the server)"
                : "  in use:   not known yet (after the first reply)",
            null);
        StreamRenderer.WriteLine(
            $"  history:  {report.Messages} messages, {report.UserTurns} turns{(report.HasSummary ? ", starting with a summary of earlier turns" : "")}",
            null);
        StreamRenderer.WriteLine(
            $"            ≈{ContextFormat.Tokens(report.ConversationTokens)} conversation, ≈{ContextFormat.Tokens(report.ToolTokens)} tool calls and results, ≈{ContextFormat.Tokens(report.AttachmentTokens)} attachments",
            ConsoleColor.DarkGray);
        StreamRenderer.WriteLine(
            "            (the rest is the agent's instructions and tool definitions)",
            ConsoleColor.DarkGray);
        var threshold = $"{settings.CompactAt * 100:0}%";
        StreamRenderer.WriteLine(
            settings.AutoCompact
                ? $"  compacts automatically at {threshold}, keeping the last {settings.KeepTurns} turns; /compact does it now"
                : $"  automatic compaction is off (warns at {threshold}); /compact summarizes older turns",
            ConsoleColor.DarkGray);
    }
}
