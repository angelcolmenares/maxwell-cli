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
    /// <summary>A front end's chat: given the resolved session, run until the user leaves.</summary>
    public delegate Task ChatFrontEnd(MaxwellSessionService service, ActiveSession session, MaxwellPaths paths, CancellationToken cancellationToken);

    public static Task<int> RunAsync(string[] args, string toolName, string description, ChatFrontEnd chat)
    {
        var root = MaxwellCommandLine.Create(description, (options, cancellationToken) => DispatchAsync(options, toolName, chat, cancellationToken));
        return root.Parse(args).InvokeAsync(MaxwellCommandLine.InvocationConfiguration());
    }

    private static async Task<int> DispatchAsync(MaxwellOptions options, string toolName, ChatFrontEnd chat, CancellationToken cancellationToken)
    {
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

                default:
                    var session = await service.ResolveAsync(new SessionResolutionRequest
                    {
                        SessionId = options.SessionId,
                        AgentName = options.AgentName,
                    });

                    await chat(service, session, paths, cancellationToken);
                    return 0;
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
}
