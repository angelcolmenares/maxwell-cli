using Maxwell.Agents;
using Maxwell.Agents.Models;
using Maxwell.App;
using Maxwell.App.Commands;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

/// <summary>What the chat is on right now; session commands replace it.</summary>
internal sealed class ChatState(MaxwellSessionService service, ActiveSession session)
{
    public MaxwellSessionService Service { get; } = service;
    public ActiveSession Session { get; private set; } = session;
    public StreamRenderer Renderer { get; private set; } = null!;

    /// <summary>The prompt's editor: /paste puts the references into the next prompt.</summary>
    public LineEditor? Editor { get; init; }

    public ClipboardPaste? Clipboard { get; init; }

    /// <summary>The last /sessions listing, so /switch 3 means its third line.</summary>
    public List<SessionSummary> Listing { get; set; } = [];

    /// <summary>Points the chat at <paramref name="next"/>: a renderer with its agent's name, and the prompts that use it.</summary>
    public void Use(ActiveSession next)
    {
        var markdown = Renderer?.RenderMarkdown ?? true;
        var toolOutput = Renderer?.ShowToolOutput ?? false;

        Session = next;
        Renderer = new StreamRenderer(next.Record.Agent) { RenderMarkdown = markdown, ShowToolOutput = toolOutput };

        // Project libraries need the user's OK the first time they run; bash/write/edit calls the
        // permission rules don't settle are asked - both through this renderer.
        Service.LibraryApprover = new ConsoleLibraryApprover(Renderer);
        Service.PermissionPrompt = new ConsolePermissionPrompt(Renderer);

        // A protected PDF attached with @ asks for its password - only here, in the interactive chat.
        Service.PasswordPrompt = new ConsolePasswordPrompt(Renderer);
    }
}

/// <summary>
/// The session commands: <c>/sessions</c>, <c>/new</c>, <c>/switch</c>, <c>/fork</c>, <c>/agent</c>, and
/// <c>/help</c>. A session is the conversation: <c>/agent</c> and <c>/switch &lt;id&gt; &lt;agent&gt;</c> move
/// it to another agent under the same id; <c>/fork</c> copies it into a new one.
/// </summary>
internal static class SessionCommands
{
    private const int ListedByDefault = 15;

    /// <summary>Handles <paramref name="input"/> if it's a session command; false otherwise.</summary>
    public static async Task<bool> TryHandleAsync(string input, ChatState chat)
    {
        var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var arguments = words.Skip(1).ToArray();

        try
        {
            switch (words[0].ToLowerInvariant())
            {
                case "/help":
                    Help();
                    return true;

                case "/sessions":
                    if (arguments is ["start", ..])
                    {
                        StartWith(chat, arguments.Length > 1 ? arguments[1] : null);
                        return true;
                    }

                    if (arguments is not ([] or ["all"]))
                    {
                        StreamRenderer.WriteLine("  usage: /sessions [all] | /sessions start [new|last|ask]", ConsoleColor.Yellow);
                        return true;
                    }

                    ListSessions(chat, all: arguments is ["all"]);
                    return true;

                case "/new":
                    await NewAsync(chat, arguments);
                    return true;

                case "/switch":
                    await SwitchAsync(chat, arguments);
                    return true;

                case "/fork":
                    await ForkAsync(chat, arguments);
                    return true;

                case "/agent":
                    await AgentAsync(chat, arguments);
                    return true;

                case "/resize":
                    await ResizeAsync(input.TrimStart()["/resize".Length..]);
                    return true;

                case "/convert":
                    await ConvertAsync(chat, input.TrimStart()["/convert".Length..]);
                    return true;

                case "/paste":
                    await PasteAsync(chat);
                    return true;

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException or IOException)
        {
            StreamRenderer.WriteLine($"  ✗ {ex.Message}", ConsoleColor.Red);
            return true;
        }
    }

    /// <summary>
    /// <c>/resize --max-side 1600 fotos</c>: <c>maxwell-cli image resize</c> right here - same options, same
    /// output - without a turn: the model isn't involved, and no tokens are spent.
    /// </summary>
    private static Task ResizeAsync(string arguments) =>
        RunCommandLineAsync(
            ["image", "resize"],
            arguments,
            (options, cancellationToken) => options.ImageResize is { } request ? ImageConsole.ResizeAsync(request, cancellationToken, indent: "  ") : Task.FromResult(2),
            "/resize (--max-side | --max-pixels | --width | --height) <n> [-o <folder>] [--format jpg|png|webp] [-r] <path>...  (/resize --help)");

    /// <summary>
    /// <c>/convert docs</c>: <c>maxwell-cli convert</c> right here, without a turn. A protected PDF asks for
    /// its password, as an @attachment does.
    /// </summary>
    private static Task ConvertAsync(ChatState chat, string arguments) =>
        RunCommandLineAsync(
            ["convert"],
            arguments,
            (options, cancellationToken) => options.Convert is { } request
                ? DocumentConsole.ConvertAsync(request, new MaxwellPaths(), chat.Service.PasswordPrompt, cancellationToken, indent: "  ")
                : Task.FromResult(2),
            "/convert [-o <folder>] [-r] [--overwrite] <path>...  (/convert --help)");

    /// <summary>
    /// <c>/paste</c>: what Alt+V does, for terminals that keep Alt+V (macOS Terminal types √ unless Option
    /// is Meta). The references start the next prompt, to write the question around them.
    /// </summary>
    private static async Task PasteAsync(ChatState chat)
    {
        if (chat.Clipboard is null)
        {
            return;
        }

        var outcome = await chat.Clipboard.PasteAsync();
        StreamRenderer.WriteLine(outcome.Message, outcome.Color);
        if (outcome.Insert is { } references)
        {
            chat.Editor?.Prefill(references);
        }
    }

    /// <summary>A chat command that is a maxwell-cli command: the same parser, so the same options, errors and help.</summary>
    private static async Task RunCommandLineAsync(string[] command, string arguments, Func<MaxwellOptions, CancellationToken, Task<int>> run, string usage)
    {
        var parsed = MaxwellCommandLine
            .Create("Maxwell", run)
            .Parse([.. command, .. System.CommandLine.Parsing.CommandLineParser.SplitCommandLine(arguments)]);

        // In the chat, a mistake gets its message and a pointer, not the whole help.
        if (parsed.Errors.Count > 0)
        {
            foreach (var error in parsed.Errors)
            {
                StreamRenderer.WriteLine($"  ✗ {error.Message}", ConsoleColor.Red);
            }

            StreamRenderer.WriteLine("  usage: " + usage, ConsoleColor.DarkGray);
            return;
        }

        await parsed.InvokeAsync(MaxwellCommandLine.InvocationConfiguration());
    }

    private static void Help()
    {
        (string Command, string What)[] commands =
        [
            ("/sessions [all]", "your chats here, most recent first (numbered for /switch); all: every one, with work's"),
            ("/sessions start [new|last|ask]", "what maxwell-cli alone opens in this folder: a new chat, the latest, or the list"),
            ("/new [agent]", "start a new, empty session - with this agent or another"),
            ("/switch <n|id> [agent]", "open another session; with an agent, that agent continues it"),
            ("/fork [agent]", "copy this conversation into a new session and continue there"),
            ("/agent [name] | default [name]", "show this session's agent, or let another continue it; default: the agent new chats use in this folder"),
            ("/context", "how full the model's context is"),
            ("/compact", "summarize older turns to free context"),
            ("/permissions [on|off]", "the rules for bash/write/edit, or stop/resume asking"),
            ("/resize <size> <paths>", "resize images into another folder, no model involved (/resize --help)"),
            ("/convert <paths>", "convert documents to Markdown files, no model involved (/convert --help)"),
            ("/paste", "the clipboard's image or files as @references in the next prompt (same as Alt+V)"),
            ("/verbose", "show each tool's output (toggle)"),
            ("/markdown", "format answers as markdown (toggle)"),
            ("/exit", "save and quit (also /quit, /q, exit, Ctrl+D)"),
        ];
        foreach (var (command, what) in commands)
        {
            Console.Write($"  {command,-24}");
            StreamRenderer.WriteLine(what, ConsoleColor.DarkGray);
        }

        StreamRenderer.WriteLine("  Tab completes commands, agent names and session ids.", ConsoleColor.DarkGray);
    }

    /// <summary>
    /// <c>/sessions start [new|last|ask]</c>: what <c>maxwell-cli</c> alone opens in this folder. -c, -r, --new
    /// and --session always win; -t follows only them.
    /// </summary>
    private static void StartWith(ChatState chat, string? mode)
    {
        if (mode is null)
        {
            StreamRenderer.WriteLine($"  maxwell-cli alone opens: {Describe(chat.Service.GetProjectStartWith())}", null);
            StreamRenderer.WriteLine("  /sessions start new | last | ask changes it; -c, -r and --new choose for one run", ConsoleColor.DarkGray);
            return;
        }

        if (!StartModes.All.Contains(mode.ToLowerInvariant()))
        {
            StreamRenderer.WriteLine("  usage: /sessions start new|last|ask", ConsoleColor.Yellow);
            return;
        }

        chat.Service.SetProjectStartWith(mode);
        StreamRenderer.WriteLine($"  ✓ maxwell-cli alone now opens {Describe(mode.ToLowerInvariant())} in this folder", ConsoleColor.Cyan);

        static string Describe(string start) => start switch
        {
            StartModes.Last => "the latest chat (like -c)",
            StartModes.Ask => "the list of recent chats (like -r)",
            _ => "a new chat",
        };
    }

    private static void ListSessions(ChatState chat, bool all)
    {
        // `work` and workflow steps start sessions too; they're listed only with "all".
        var everything = chat.Service.ListSessions();
        var sessions = everything.Where(s => all || !s.IsTask || s.SessionId == chat.Session.Record.SessionId).ToList();
        var tasks = everything.Count(s => s.IsTask && s.SessionId != chat.Session.Record.SessionId);
        if (!sessions.Any(s => s.SessionId == chat.Session.Record.SessionId))
        {
            // The current session hasn't been saved yet (no prompt sent): it's still listed, first.
            sessions.Insert(0, new SessionSummary
            {
                SessionId = chat.Session.Record.SessionId,
                Title = "New session",
                Agent = chat.Session.Record.Agent,
                CreatedAt = chat.Session.Record.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        }

        chat.Listing = all ? sessions : sessions.Take(ListedByDefault).ToList();
        var position = 0;
        foreach (var session in chat.Listing)
        {
            var current = session.SessionId == chat.Session.Record.SessionId;
            var turns = chat.Service.CountTurns(session);
            Console.Write($"  {++position,2}  ");
            StreamRenderer.WriteLine(
                $"{Shorten(session.Title, 50),-50}  {session.Agent,-14} {turns,3} turn{(turns == 1 ? " " : "s")}  {When(session.UpdatedAt)}" +
                (current ? "  ← current" : string.Empty),
                current ? ConsoleColor.Cyan : null);
            StreamRenderer.WriteLine(
                $"      {session.SessionId}" +
                (session.ParentSessionId is { } parent ? $"  (started by an agent of {parent})" : session.IsTask ? "  (work / workflow)" : string.Empty) +
                (session.BranchedFromSessionId is { } from ? $"  (fork of {from})" : string.Empty),
                ConsoleColor.DarkGray);
        }

        if (!all && (sessions.Count > chat.Listing.Count || tasks > 0))
        {
            var more = new[]
            {
                sessions.Count > chat.Listing.Count ? $"{sessions.Count - chat.Listing.Count} older" : null,
                tasks > 0 ? $"{tasks} from work and workflows" : null,
            }.OfType<string>();
            StreamRenderer.WriteLine($"  … and {string.Join(", ", more)}: /sessions all", ConsoleColor.DarkGray);
        }

        StreamRenderer.WriteLine("  /switch <n> opens one; /switch <n> <agent> lets another agent continue it.", ConsoleColor.DarkGray);
    }

    private static async Task NewAsync(ChatState chat, string[] arguments)
    {
        var agent = arguments.Length > 0 ? AgentName(chat, arguments[0]) : chat.Session.Record.Agent;
        var next = await chat.Service.ResolveAsync(new SessionResolutionRequest { AgentName = agent });
        chat.Use(next);
        StreamRenderer.WriteLine($"  new session {next.Record.SessionId} with {next.Record.Agent}", ConsoleColor.Cyan);
    }

    private static async Task SwitchAsync(ChatState chat, string[] arguments)
    {
        if (arguments.Length is 0 or > 2)
        {
            StreamRenderer.WriteLine("  usage: /switch <n|id> [agent]   (/sessions numbers them)", ConsoleColor.Yellow);
            return;
        }

        var target = FindSession(chat, arguments[0]);
        var agent = arguments.Length == 2 ? AgentName(chat, arguments[1]) : null;
        if (target == chat.Session.Record.SessionId && agent is null)
        {
            StreamRenderer.WriteLine("  that's the current session", ConsoleColor.DarkGray);
            return;
        }

        if (target == chat.Session.Record.SessionId)
        {
            await AgentAsync(chat, [agent!]);
            return;
        }

        var next = await chat.Service.ResolveAsync(new SessionResolutionRequest { SessionId = target, AgentName = agent });
        chat.Use(next);
        StreamRenderer.WriteLine($"  switched to {next.Record.SessionId} ({next.Record.Agent}, {Turns(next)})", ConsoleColor.Cyan);
        ReportTransfer(next);
        Recap(next);
    }

    private static async Task ForkAsync(ChatState chat, string[] arguments)
    {
        var agent = arguments.Length > 0 ? AgentName(chat, arguments[0]) : null;
        if (!HasConversation(chat))
        {
            StreamRenderer.WriteLine("  nothing to fork yet - send a prompt first (or /new to start another session)", ConsoleColor.Yellow);
            return;
        }

        var source = chat.Session.Record.SessionId;
        var next = await chat.Service.ResolveAsync(new SessionResolutionRequest { SessionId = source, AgentName = agent, Fork = true });
        chat.Use(next);
        StreamRenderer.WriteLine($"  forked {source} → {next.Record.SessionId} with {next.Record.Agent}; the original is unchanged", ConsoleColor.Cyan);
        ReportTransfer(next);
    }

    private static async Task AgentAsync(ChatState chat, string[] arguments)
    {
        var current = chat.Session.Record;
        if (arguments.Length == 0)
        {
            StreamRenderer.WriteLine($"  agent: {current.Agent} ({current.Model} on {current.Connection})", null);
            StreamRenderer.WriteLine($"  others: {string.Join(", ", chat.Service.LoadAgents().Select(a => a.Name).Where(n => n != current.Agent))}", ConsoleColor.DarkGray);
            StreamRenderer.WriteLine($"  this folder's default: {chat.Service.GetProjectDefaultAgent() ?? "none chosen (Maxwell)"}", ConsoleColor.DarkGray);
            StreamRenderer.WriteLine("  /agent <name> lets one of them continue this session; /agent default [name] sets the folder's default", ConsoleColor.DarkGray);
            return;
        }

        if (string.Equals(arguments[0], "default", StringComparison.OrdinalIgnoreCase))
        {
            DefaultAgent(chat, arguments.Length > 1 ? arguments[1] : null);
            return;
        }

        var agent = AgentName(chat, arguments[0]);
        if (string.Equals(agent, current.Agent, StringComparison.OrdinalIgnoreCase))
        {
            StreamRenderer.WriteLine($"  {agent} already has this session", ConsoleColor.DarkGray);
            return;
        }

        // A session with nothing said yet has nothing to carry over: just start it with that agent.
        var next = HasConversation(chat)
            ? await chat.Service.ResolveAsync(new SessionResolutionRequest { SessionId = current.SessionId, AgentName = agent })
            : await chat.Service.ResolveAsync(new SessionResolutionRequest { AgentName = agent });
        chat.Use(next);
        StreamRenderer.WriteLine($"  {next.Record.Agent} continues this session ({next.Record.SessionId})", ConsoleColor.Cyan);
        ReportTransfer(next);
    }

    /// <summary>
    /// <c>/agent default [name]</c>: the agent new chats (and <c>work</c>, <c>-t</c>) use in this folder. It
    /// changes what comes next, not this session: <c>/agent name</c> does that.
    /// </summary>
    private static void DefaultAgent(ChatState chat, string? name)
    {
        var current = chat.Service.GetProjectDefaultAgent();
        string? chosen;
        if (name is null)
        {
            chosen = AgentPicker.Choose(chat.Service.DefaultAgentChoices(), "Which agent should new chats use in this folder?", current);
            if (chosen is null)
            {
                StreamRenderer.WriteLine("  nothing changed", ConsoleColor.DarkGray);
                return;
            }
        }
        else
        {
            chosen = AgentName(chat, name);
        }

        chosen = chat.Service.SetProjectDefaultAgent(chosen);
        StreamRenderer.WriteLine($"  ✓ {chosen} is this folder's default agent - for new chats; this session stays with {chat.Session.Record.Agent} (/agent {chosen} switches it)", ConsoleColor.Cyan);
    }

    private static void ReportTransfer(ActiveSession session)
    {
        if (session.Transfer is not { } transfer)
        {
            return;
        }

        List<string> parts = [$"{transfer.Messages} message{(transfer.Messages == 1 ? "" : "s")} from {transfer.FromAgent} carried over"];
        if (transfer.RemovedReasoning > 0)
        {
            parts.Add($"{transfer.RemovedReasoning} reasoning block{(transfer.RemovedReasoning == 1 ? "" : "s")} left out");
        }

        if (transfer.RemovedImages > 0)
        {
            parts.Add($"{transfer.RemovedImages} image{(transfer.RemovedImages == 1 ? "" : "s")} replaced by a note (this agent doesn't take images)");
        }

        StreamRenderer.WriteLine($"  {string.Join("; ", parts)}", ConsoleColor.DarkGray);
    }

    /// <summary>The last exchange of a session you switched to, to pick the thread up again.</summary>
    private static void Recap(ActiveSession session)
    {
        var turns = session.Record.Turns;
        var lastUser = turns.LastOrDefault(t => t.Role == "user");
        if (lastUser is null)
        {
            return;
        }

        var reply = turns.Skip(turns.IndexOf(lastUser)).FirstOrDefault(t => t.Role == "assistant");
        StreamRenderer.WriteLine($"  last: you> {Shorten(lastUser.Content, 100)}", ConsoleColor.DarkGray);
        if (reply is not null)
        {
            StreamRenderer.WriteLine($"        {reply.Agent ?? session.Record.Agent}> {Shorten(reply.Content, 100)}", ConsoleColor.DarkGray);
        }
    }

    /// <summary>A number from the last /sessions, a full id, or the end of one (the 6 characters after the time).</summary>
    private static string FindSession(ChatState chat, string reference)
    {
        if (int.TryParse(reference, out var number))
        {
            if (chat.Listing.Count == 0)
            {
                chat.Listing = chat.Service.ListSessions().Where(s => !s.IsTask).Take(ListedByDefault).ToList();
            }

            return number >= 1 && number <= chat.Listing.Count
                ? chat.Listing[number - 1].SessionId
                : throw new ArgumentException($"there's no session {number} in the last /sessions list");
        }

        var sessions = chat.Service.ListSessions();
        var exact = sessions.FirstOrDefault(s => string.Equals(s.SessionId, reference, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.SessionId;
        }

        var matches = sessions.Where(s => s.SessionId.EndsWith(reference, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0].SessionId,
            0 => throw new ArgumentException($"no session '{reference}' in this project (/sessions lists them)"),
            _ => throw new ArgumentException($"'{reference}' matches {matches.Count} sessions; use more of the id or its number"),
        };
    }

    /// <summary>The agent's name as agents.json spells it.</summary>
    private static string AgentName(ChatState chat, string name)
    {
        var agents = chat.Service.LoadAgents();
        return agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))?.Name
               ?? throw new ArgumentException($"no agent named '{name}' (agents: {string.Join(", ", agents.Select(a => a.Name))})");
    }

    private static bool HasConversation(ChatState chat) => chat.Session.Record.Turns.Any(t => t.Role == "user");

    private static string Turns(ActiveSession session)
    {
        var count = session.Record.Turns.Count(t => t.Role == "user");
        return $"{count} turn{(count == 1 ? "" : "s")}";
    }

    private static string When(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today ? $"today {local:HH:mm}"
            : local.Date == DateTime.Today.AddDays(-1) ? $"yesterday {local:HH:mm}"
            : $"{local:yyyy-MM-dd HH:mm}";
    }

    private static string Shorten(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}
