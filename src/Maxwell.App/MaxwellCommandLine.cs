using System.CommandLine;

namespace Maxwell.App;

/// <summary>Which command was run.</summary>
public enum MaxwellCommand
{
    /// <summary>No subcommand: the front end's chat (console in maxwell-cli, full screen in maxwell-tui).</summary>
    Chat,
    Work,
    Tasks,
    Libraries,
}

/// <summary>What the command line asked for, whatever front end parsed it.</summary>
public sealed record MaxwellOptions
{
    public const int DefaultMaxTasks = 20;

    public MaxwellCommand Command { get; init; } = MaxwellCommand.Chat;

    /// <summary>Chat: continue (or branch from) this session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Chat: agent for a new or branched session. Work: only run this agent's tasks.</summary>
    public string? AgentName { get; init; }

    /// <summary>Work: stop after this many tasks.</summary>
    public int MaxTasks { get; init; } = DefaultMaxTasks;

    /// <summary>Libraries: <c>libraries trust &lt;name&gt;</c> approves this library; null lists them.</summary>
    public string? TrustLibrary { get; init; }

    /// <summary>Chat and work: bash/write/edit run without asking (deny rules still apply).</summary>
    public bool AllowAll { get; init; }
}

/// <summary>
/// The command line shared by maxwell-cli and maxwell-tui (System.CommandLine):
///
/// <code>
///   {tool} [--session &lt;id&gt;] [--agent &lt;name&gt;] [--allow-all]
///   {tool} work [--agent &lt;name&gt;] [--max-tasks &lt;n&gt;] [--allow-all]
///   {tool} tasks
///   {tool} libraries [trust &lt;name&gt;]
/// </code>
///
/// Each option exists only on the commands it means something for, so "--session with work"
/// or "--allow-all with tasks" are parse errors with a clear message. --help is generated.
/// </summary>
public static class MaxwellCommandLine
{
    /// <summary>
    /// Builds the commands. <paramref name="run"/> gets the parsed options for whichever command was
    /// chosen and returns the exit code.
    /// </summary>
    public static RootCommand Create(string description, Func<MaxwellOptions, CancellationToken, Task<int>> run)
    {
        // ---- chat (the root command) ----
        var session = new Option<string?>("--session", "-s")
        {
            Description = "Continue session <id> with the agent it was created with. With --agent <name>: continue it " +
                          "if <name> is its agent, otherwise branch a new session from it using <name>.",
            HelpName = "id",
        };
        var chatAgent = AgentOption("Start a new session with agent <name> (default: Maxwell).");
        var chatAllowAll = AllowAllOption("Let bash/write/edit run without asking. Deny rules still apply.");

        var root = new RootCommand(description) { session, chatAgent, chatAllowAll };
        root.SetAction((result, cancellationToken) => run(
            new MaxwellOptions
            {
                Command = MaxwellCommand.Chat,
                SessionId = result.GetValue(session),
                AgentName = result.GetValue(chatAgent),
                AllowAll = result.GetValue(chatAllowAll),
            },
            cancellationToken));

        // ---- work ----
        var workAgent = AgentOption("Only run tasks assigned to <name>.");
        var maxTasks = new Option<int>("--max-tasks", "-n")
        {
            Description = "Stop after <n> tasks - a guard against agents creating tasks for each other forever.",
            HelpName = "n",
            DefaultValueFactory = _ => MaxwellOptions.DefaultMaxTasks,
        };
        maxTasks.Validators.Add(option =>
        {
            // Runs even when the value isn't a number (System.CommandLine reports that one itself),
            // so read the token rather than the converted value, which would throw.
            if (option.Tokens is [var token] && int.TryParse(token.Value, out var value) && value <= 0)
            {
                option.AddError("--max-tasks must be a positive whole number.");
            }
        });
        var workAllowAll = AllowAllOption("Let bash/write/edit run without allow rules (nobody can be asked during work). Deny rules still apply.");

        var work = new Command(
            "work",
            "Run this project's pending tasks unattended, oldest first, one fresh session per task, then print a summary. Exits 1 if any task failed.")
        {
            workAgent, maxTasks, workAllowAll,
        };
        work.SetAction((result, cancellationToken) => run(
            new MaxwellOptions
            {
                Command = MaxwellCommand.Work,
                AgentName = result.GetValue(workAgent),
                MaxTasks = result.GetValue(maxTasks),
                AllowAll = result.GetValue(workAllowAll),
            },
            cancellationToken));

        // ---- tasks ----
        var tasks = new Command("tasks", "List this project's task board.");
        tasks.SetAction((_, cancellationToken) => run(new MaxwellOptions { Command = MaxwellCommand.Tasks }, cancellationToken));

        // ---- libraries [trust <name>] ----
        var libraries = new Command(
            "libraries",
            "List the libraries (scripts in ~/.maxwell/scripts and ./.maxwell/scripts), whether project ones are approved, and any script that couldn't be read.");
        libraries.SetAction((_, cancellationToken) => run(new MaxwellOptions { Command = MaxwellCommand.Libraries }, cancellationToken));

        var libraryName = new Argument<string>("name") { Description = "The library's file name, e.g. deploy.sh." };
        var trust = new Command("trust", "Approve a project library so agents can run it without asking - needed for 'work', which can't ask.")
        {
            libraryName,
        };
        trust.SetAction((result, cancellationToken) => run(
            new MaxwellOptions { Command = MaxwellCommand.Libraries, TrustLibrary = result.GetValue(libraryName) },
            cancellationToken));
        libraries.Subcommands.Add(trust);

        root.Subcommands.Add(work);
        root.Subcommands.Add(tasks);
        root.Subcommands.Add(libraries);
        return root;
    }

    /// <summary>
    /// How Maxwell invokes the command line. Above all: System.CommandLine must not handle Ctrl+C -
    /// by default it cancels the action and kills the process after 2 s, while the chat uses Ctrl+C
    /// to stop a turn and keep running (see ChatConsole).
    /// </summary>
    public static InvocationConfiguration InvocationConfiguration() => new() { ProcessTerminationTimeout = null };

    private static Option<string?> AgentOption(string description) => new("--agent", "-a")
    {
        Description = description,
        HelpName = "name",
    };

    private static Option<bool> AllowAllOption(string description) => new("--allow-all") { Description = description };
}
