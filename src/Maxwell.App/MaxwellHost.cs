using Maxwell.Agents;
using Maxwell.App.Commands;

namespace Maxwell.App;

/// <summary>
/// Startup shared by the front ends: parse the command line, create the session service, run
/// work/tasks/libraries (the same everywhere), and hand chat to the front end.
///
/// <code>
/// // maxwell-cli's Program.cs
/// return await MaxwellHost.RunAsync(args, "maxwell-cli", "…", ChatConsole.RunAsync);
/// </code>
/// </summary>
public static class MaxwellHost
{
    /// <summary>
    /// A front end's chat: given the resolved session and how it starts (a first prompt, maybe a single
    /// turn), run until the user leaves - or the one turn is answered. Returns the exit code.
    /// </summary>
    public delegate Task<int> ChatFrontEnd(MaxwellSessionService service, ActiveSession session, MaxwellPaths paths, ChatStart start, CancellationToken cancellationToken);

    public static async Task<int> RunAsync(string[] args, string toolName, string description, ChatFrontEnd chat)
    {
        // UTF-8 while Maxwell runs (✓, →, emoji, accented answers through libraries), whatever code page the
        // console had; put back when it exits.
        var restoreEncoding = ConsoleEncoding.UseUtf8();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => restoreEncoding?.Invoke();
        try
        {
            var root = MaxwellCommandLine.Create(description, (options, cancellationToken) => DispatchAsync(options, toolName, chat, cancellationToken));
            var parsed = root.Parse(args);
            var exitCode = await parsed.InvokeAsync(MaxwellCommandLine.InvocationConfiguration());

            // Bad arguments are exit code 2, like Maxwell's own usage errors (System.CommandLine says 1).
            return parsed.Errors.Count > 0 ? 2 : exitCode;
        }
        finally
        {
            restoreEncoding?.Invoke();
            restoreEncoding = null;
        }
    }

    /// <summary>Chat, work and workflow run/resume start agents; listing commands don't.</summary>
    internal static bool RunsAgents(MaxwellOptions options) => options.Command switch
    {
        MaxwellCommand.Chat or MaxwellCommand.Work => true,
        MaxwellCommand.Workflow => options.WorkflowAction is WorkflowAction.Run or WorkflowAction.Resume,
        _ => false,
    };

    private static async Task<int> DispatchAsync(MaxwellOptions options, string toolName, ChatFrontEnd chat, CancellationToken cancellationToken)
    {
        // Started by one of Maxwell's own agents? Then only one level deep, for anything that runs agents.
        // Before anything can start a process: children (an agent's bash) mustn't inherit the PDF password.
        Maxwell.Agents.Attachments.DocumentPasswords.CaptureEnvironment();
        var nesting = NestedRun.Current;
        if (RunsAgents(options) && nesting.Refusal() is { } refusal)
        {
            Console.Error.WriteLine($"{toolName}: {refusal}");
            return 2;
        }

        nesting.PrepareChildren();

        // HomeDirectory = the user's home; WorkingDirectory = wherever the tool was launched from.
        var paths = new MaxwellPaths();
        var service = new MaxwellSessionService(paths) { AllowAllTools = options.AllowAll };

        try
        {
            switch (options.Command)
            {
                case MaxwellCommand.Work:
                    return await WorkConsole.RunWorkAsync(service, options);

                case MaxwellCommand.Tasks:
                    return WorkConsole.ListTasks(service);

                case MaxwellCommand.Libraries:
                    return LibrariesConsole.Run(service, options.TrustLibrary);

                case MaxwellCommand.Workflow:
                    return await WorkflowConsole.RunAsync(service, options);

                case MaxwellCommand.Image:
                    return await ImageConsole.ResizeAsync(options.ImageResize!, cancellationToken);

                case MaxwellCommand.Convert:
                    return await DocumentConsole.ConvertAsync(options.Convert!, paths, passwordPrompt: null, cancellationToken);

                default:
                    // Read the prompt (and stdin, for -t) before anything else: a bad --file is a usage error.
                    var (start, error) = ChatStart.Compose(options, Console.IsInputRedirected ? Console.In.ReadToEnd : null);
                    if (start is null)
                    {
                        Console.Error.WriteLine($"{toolName}: {error}");
                        return 2;
                    }

                    // Which session: --session, -c/-r/--new, else what this folder opens (/sessions start) - that
                    // setting only for the interactive chat: a script's -t starts a new one unless told otherwise.
                    var interactive = !start.SingleTurn && !Console.IsInputRedirected && !Console.IsOutputRedirected && !NestedRun.Current.IsNested;
                    var sessionId = options.SessionId ?? ChooseSession(service, options.Start, interactive);

                    // The first chat in a folder with no default agent: which one, from now on (asked only
                    // where someone can answer, only for a new session, and only with more than one to choose from).
                    if (options.AgentName is null && sessionId is null && interactive
                        && service.GetProjectDefaultAgent() is null && service.DefaultAgentChoices() is { Count: > 1 } choices)
                    {
                        if (AgentPicker.Choose(choices, "This folder has no default agent yet. Which one should Maxwell use here?") is { } chosen)
                        {
                            service.SetProjectDefaultAgent(chosen);
                            WriteLine($"  ✓ {chosen} is this folder's default agent (/agent default changes it)", ConsoleColor.Cyan);
                        }
                        else
                        {
                            WriteLine("  using Maxwell this time - asked again next time", ConsoleColor.DarkGray);
                        }

                        Console.WriteLine();
                    }

                    var session = await service.ResolveAsync(new SessionResolutionRequest
                    {
                        SessionId = sessionId,
                        AgentName = options.AgentName,
                    });

                    if (service.MissingDefaultAgent is { } missing)
                    {
                        // On stderr: with -t, stdout is the answer alone.
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.Error.WriteLine($"  this folder's default agent, {missing}, isn't in agents.json any more: using {session.Record.Agent} (/agent default chooses another)");
                        Console.ResetColor();
                    }

                    return await chat(service, session, paths, start, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"{toolName}: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    /// <summary>The session to open for -c, -r, --new or the folder's /sessions start; null: a new one.</summary>
    private static string? ChooseSession(MaxwellSessionService service, SessionStart? asked, bool interactive)
    {
        var mode = asked ?? (interactive
            ? service.GetProjectStartWith() switch
            {
                Maxwell.Agents.Models.StartModes.Last => SessionStart.Last,
                Maxwell.Agents.Models.StartModes.Ask => SessionStart.Ask,
                _ => SessionStart.New,
            }
            : SessionStart.New);
        if (mode == SessionStart.New)
        {
            return null;
        }

        var recent = service.RecentChats();
        if (recent.Count == 0)
        {
            // On stderr: with -c -t, stdout is the answer alone.
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Error.WriteLine("  no chat to continue in this folder yet: starting a new one");
            Console.ResetColor();
            return null;
        }

        if (mode == SessionStart.Last || !interactive)
        {
            return recent[0].SessionId;
        }

        var chosen = SessionPicker.Choose(recent, service.CountTurns);
        Console.WriteLine();
        return chosen;
    }

    private static void WriteLine(string text, ConsoleColor color)
    {
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ResetColor();
    }
}
