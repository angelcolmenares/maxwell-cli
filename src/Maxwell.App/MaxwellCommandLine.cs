using Maxwell.Agents.Attachments;
using Maxwell.Agents.Images;
using System.CommandLine;

namespace Maxwell.App;

/// <summary>Which command was run.</summary>
/// <summary>Which session a chat opens when --session isn't given.</summary>
public enum SessionStart
{
    /// <summary>A new one (--new).</summary>
    New,

    /// <summary>The folder's latest chat (--continue).</summary>
    Last,

    /// <summary>Choose from the recent chats (--resume).</summary>
    Ask,
}

public enum MaxwellCommand
{
    /// <summary>No subcommand: the front end's chat (console in maxwell-cli, full screen in maxwell-tui).</summary>
    Chat,
    Work,
    Tasks,
    Libraries,
    Workflow,

    /// <summary><c>image resize</c>: images into another folder, without any model.</summary>
    Image,

    /// <summary><c>convert</c>: documents to Markdown files, without any model.</summary>
    Convert,
}

/// <summary>What <c>maxwell-cli workflow ...</c> does.</summary>
public enum WorkflowAction
{
    List,
    Trust,
    Run,
    Resume,
    Runs,
    Show,
}

/// <summary>What the command line asked for, whatever front end parsed it.</summary>
public sealed record MaxwellOptions
{
    public const int DefaultMaxTasks = 20;

    public MaxwellCommand Command { get; init; } = MaxwellCommand.Chat;

    /// <summary>Chat: continue (or branch from) this session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Chat: which session to open when <see cref="SessionId"/> isn't given (--continue, --resume, --new); null: the folder's setting.</summary>
    public SessionStart? Start { get; init; }

    /// <summary>Chat: the agent for a new session, or - with --session - the agent that continues it. Work: only run this agent's tasks.</summary>
    public string? AgentName { get; init; }

    /// <summary>Work: stop after this many tasks.</summary>
    public int MaxTasks { get; init; } = DefaultMaxTasks;

    /// <summary>Libraries: <c>libraries trust &lt;name&gt;</c> approves this library; null lists them.</summary>
    public string? TrustLibrary { get; init; }

    /// <summary>Chat, work and workflow run/resume: bash/write/edit run without asking (deny rules still apply).</summary>
    public bool AllowAll { get; init; }

    public WorkflowAction WorkflowAction { get; init; }

    /// <summary>Workflow run/trust: the workflow's name.</summary>
    public string? WorkflowName { get; init; }

    /// <summary>Workflow resume/show: the run id.</summary>
    public string? RunId { get; init; }

    /// <summary>Workflow resume: start again at this step.</summary>
    public string? FromStep { get; init; }

    /// <summary>Chat: the first prompt (-p). With <see cref="SingleTurn"/>, the only one.</summary>
    public string? Prompt { get; init; }

    /// <summary>Chat: a file whose text is the prompt (-f; "-" = stdin). After <see cref="Prompt"/> when both are given.</summary>
    public string? PromptFile { get; init; }

    /// <summary>Chat: answer one prompt and exit (-t) - for scripts; the answer goes to stdout.</summary>
    public bool SingleTurn { get; init; }

    /// <summary>Workflow run/resume: <c>-i name=value</c> inputs.</summary>
    public IReadOnlyDictionary<string, string> Inputs { get; init; } = NoInputs;

    /// <summary>Image resize: what to resize, how, and where.</summary>
    public Maxwell.Agents.Images.ImageBatchRequest? ImageResize { get; init; }

    /// <summary>Convert: which documents, and where their Markdown goes.</summary>
    public Maxwell.Agents.Documents.DocumentBatchRequest? Convert { get; init; }

    // Shared, so two options without inputs are equal (records compare members by reference).
    private static readonly IReadOnlyDictionary<string, string> NoInputs = new Dictionary<string, string>();
}

/// <summary>
/// The command line shared by maxwell-cli and maxwell-tui (System.CommandLine):
///
/// <code>
///   {tool} [--session &lt;id&gt;] [--agent &lt;name&gt;] [--allow-all]
///   {tool} work [--agent &lt;name&gt;] [--max-tasks &lt;n&gt;] [--allow-all]
///   {tool} tasks
///   {tool} libraries [trust &lt;name&gt;]
///   {tool} workflow list | trust &lt;name&gt; | run &lt;name&gt; [-i k=v]... | resume &lt;run-id&gt; [--from &lt;step&gt;] | runs | show &lt;run-id&gt;
///   {tool} convert [-o &lt;folder&gt;] [-r] [--overwrite] &lt;path&gt;...
///   {tool} image resize (--max-side | --max-pixels | --width | --height) &lt;n&gt; [-o &lt;folder&gt;] [--format jpg|png|webp] [-q &lt;1-100&gt;] [-r] [--overwrite] &lt;path&gt;...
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
            Description = "Continue session <id>. With --agent <name>, <name> continues it (the conversation is handed over).",
            HelpName = "id",
        };
        var prompt = new Option<string?>("--prompt", "-p")
        {
            Description = "Send <text> as the first prompt (@file references work). With --single-turn, the only one.",
            HelpName = "text",
        };
        var promptFile = new Option<string?>("--file", "-f")
        {
            Description = "Send the text of <path> as the prompt (after --prompt's, when both are given); \"-\" reads stdin.",
            HelpName = "path",
        };
        var singleTurn = new Option<bool>("--single-turn", "-t")
        {
            Description = "Answer one prompt and exit: from --prompt/--file, plus whatever is piped in. The answer goes to " +
                          "stdout (only the answer, when it's redirected); tool lines and token counts to stderr.",
        };
        var continueLast = new Option<bool>("--continue", "-c")
        {
            Description = "Continue this folder's latest chat (not work's or workflows' sessions). With --agent, <name> continues it.",
        };
        var resume = new Option<bool>("--resume", "-r")
        {
            Description = "Choose one of this folder's recent chats to continue (Enter: the latest; Esc: a new session).",
        };
        var startNew = new Option<bool>("--new")
        {
            Description = "Start a new session, whatever this folder opens by default (/sessions start).",
        };
        var chatAgent = AgentOption("Start a new session with agent <name> (default: this folder's default agent, else Maxwell); with --session, -c or -r, <name> continues that session.");
        var chatAllowAll = AllowAllOption("Let bash/write/edit run without asking. Deny rules still apply.");

        var root = new RootCommand(description) { session, continueLast, resume, startNew, chatAgent, chatAllowAll, prompt, promptFile, singleTurn };
        root.Validators.Add(result =>
        {
            var given = new Option[] { session, continueLast, resume, startNew }.Where(o => result.GetResult(o) is { Implicit: false } r && (o is not Option<bool> || r.GetValueOrDefault<bool>())).ToList();
            if (given.Count > 1)
            {
                result.AddError($"Give only one of {string.Join(", ", given.Select(o => o.Name))}.");
            }

            if (result.GetValue(resume) && result.GetValue(singleTurn))
            {
                result.AddError("--resume asks which session: use --continue or --session with --single-turn.");
            }
        });
        root.SetAction((result, cancellationToken) => run(
            new MaxwellOptions
            {
                Command = MaxwellCommand.Chat,
                SessionId = result.GetValue(session),
                Start = result.GetValue(continueLast) ? SessionStart.Last : result.GetValue(resume) ? SessionStart.Ask : result.GetValue(startNew) ? SessionStart.New : null,
                AgentName = result.GetValue(chatAgent),
                AllowAll = result.GetValue(chatAllowAll),
                Prompt = result.GetValue(prompt),
                PromptFile = result.GetValue(promptFile),
                SingleTurn = result.GetValue(singleTurn),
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
        root.Subcommands.Add(CreateWorkflowCommand(run));
        root.Subcommands.Add(CreateImageCommand(run));
        root.Subcommands.Add(CreateConvertCommand(run));
        return root;
    }

    // ---- convert ----
    private static Command CreateConvertCommand(Func<MaxwellOptions, CancellationToken, Task<int>> run)
    {
        var paths = new Argument<string[]>("path")
        {
            Description = "Documents, and folders of them (the ones directly inside; with --recursive, all below).",
            Arity = ArgumentArity.OneOrMore,
        };
        var output = new Option<string?>("--out", "-o")
        {
            Description = "The folder for the Markdown files (created if needed). Default: <folder>-md next to a single folder; next to each document for files.",
            HelpName = "folder",
        };
        var recursive = new Option<bool>("--recursive", "-r") { Description = "Folders' subfolders too, keeping their structure in the output." };
        var overwrite = new Option<bool>("--overwrite") { Description = "Convert again what's up to date (a .md newer than its document)." };

        var convert = new Command(
            "convert",
            "Convert documents to Markdown files - PDF, Word, PowerPoint, Excel, HTML, EPUB, notebooks, zip (.msg, audio and scanned PDFs " +
            "with markitdown) - in full: informe.pdf → informe.pdf.md. Only what changed since the last run is converted again. The documents aren't touched.")
        {
            paths, output, recursive, overwrite,
        };
        convert.SetAction((result, cancellationToken) => run(
            new MaxwellOptions
            {
                Command = MaxwellCommand.Convert,
                Convert = new Maxwell.Agents.Documents.DocumentBatchRequest
                {
                    Sources = result.GetValue(paths) ?? [],
                    OutputDirectory = result.GetValue(output),
                    Recursive = result.GetValue(recursive),
                    Overwrite = result.GetValue(overwrite),
                },
            },
            cancellationToken));
        return convert;
    }

    // ---- image resize ----
    private static Command CreateImageCommand(Func<MaxwellOptions, CancellationToken, Task<int>> run)
    {
        var paths = new Argument<string[]>("path")
        {
            Description = "Images, and folders of images (the ones directly inside; with --recursive, all below).",
            Arity = ArgumentArity.OneOrMore,
        };
        Option<long> Size(string name, string description) => new(name) { Description = description, HelpName = "n" };
        var maxSide = Size("--max-side", "The longer side at most <n> pixels.");
        var maxPixels = Size("--max-pixels", "At most <n> pixels in all (like agents.json \"maxImagePixels\").");
        var width = Size("--width", "At most <n> pixels wide (as displayed: phone photos turned upright).");
        var height = Size("--height", "At most <n> pixels high.");
        var output = new Option<string?>("--out", "-o")
        {
            Description = "The folder for the new images (created if needed). Default, for a single folder: <folder>-resized next to it.",
            HelpName = "folder",
        };
        var format = new Option<string?>("--format")
        {
            Description = "Write every image as jpg, png or webp (transparency over white for jpg). Default: keep each one's format.",
            HelpName = "jpg|png|webp",
        };
        format.AcceptOnlyFromAmong("jpg", "jpeg", "png", "webp");
        var quality = new Option<int>("--quality", "-q")
        {
            Description = "JPEG and WebP quality, 1-100.",
            HelpName = "1-100",
            DefaultValueFactory = _ => 90,
        };
        var recursive = new Option<bool>("--recursive", "-r") { Description = "Folders' subfolders too, keeping their structure in the output." };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace files already in the output folder (never a source image)." };

        var resize = new Command(
            "resize",
            "Resize images into another folder - keeping their proportions, never enlarging; images that already fit are copied. " +
            "The originals aren't touched. Uses Python with Pillow, or ImageMagick.")
        {
            paths, maxSide, maxPixels, width, height, output, format, quality, recursive, overwrite,
        };
        var sizes = new[] { (maxSide, ResizeLimit.MaxSide), (maxPixels, ResizeLimit.MaxPixels), (width, ResizeLimit.Width), (height, ResizeLimit.Height) };
        resize.Validators.Add(result =>
        {
            var given = sizes.Where(s => result.GetResult(s.Item1) is not null).ToList();
            if (given.Count != 1)
            {
                result.AddError("Give one size: --max-side, --max-pixels, --width or --height.");
            }
        });
        foreach (var (option, _) in sizes)
        {
            option.Validators.Add(o =>
            {
                if (o.Tokens is [var token] && long.TryParse(token.Value, out var value) && value <= 0)
                {
                    o.AddError($"{option.Name} must be a positive number of pixels.");
                }
            });
        }

        quality.Validators.Add(o =>
        {
            if (o.Tokens is [var token] && int.TryParse(token.Value, out var value) && value is < 1 or > 100)
            {
                o.AddError("--quality must be from 1 to 100.");
            }
        });

        resize.SetAction((result, cancellationToken) =>
        {
            var (option, limit) = sizes.First(s => result.GetResult(s.Item1) is not null);
            return run(
                new MaxwellOptions
                {
                    Command = MaxwellCommand.Image,
                    ImageResize = new ImageBatchRequest
                    {
                        Sources = result.GetValue(paths) ?? [],
                        Limit = limit,
                        Size = result.GetValue(option),
                        OutputDirectory = result.GetValue(output),
                        Format = result.GetValue(format) switch
                        {
                            "jpg" or "jpeg" => ImageFormat.Jpeg,
                            "png" => ImageFormat.Png,
                            "webp" => ImageFormat.Webp,
                            _ => null,
                        },
                        Quality = result.GetValue(quality),
                        Recursive = result.GetValue(recursive),
                        Overwrite = result.GetValue(overwrite),
                    },
                },
                cancellationToken);
        });

        var image = new Command("image", "Work with image files - no model involved.") { resize };
        return image;
    }

    // ---- workflow list | trust | run | resume | runs | show ----
    private static Command CreateWorkflowCommand(Func<MaxwellOptions, CancellationToken, Task<int>> run)
    {
        var workflow = new Command(
            "workflow",
            "Workflows: steps (agents, libraries, commands) that Maxwell runs in order, stopping at the first failure. " +
            "Defined in ~/.maxwell/workflows/<name>.yaml or ./.maxwell/workflows/<name>.yaml.");

        Task<int> Run(WorkflowAction action, CancellationToken cancellationToken, MaxwellOptions? options = null) =>
            run((options ?? new MaxwellOptions()) with { Command = MaxwellCommand.Workflow, WorkflowAction = action }, cancellationToken);

        var list = new Command("list", "List the workflows, whether project ones are approved, and any file that can't be loaded.");
        list.SetAction((_, cancellationToken) => Run(WorkflowAction.List, cancellationToken));

        var trustName = WorkflowNameArgument();
        var trust = new Command("trust", "Approve a project workflow (this version of the file) so it can run.") { trustName };
        trust.SetAction((result, cancellationToken) => Run(WorkflowAction.Trust, cancellationToken, new MaxwellOptions { WorkflowName = result.GetValue(trustName) }));

        var runName = WorkflowNameArgument();
        var runInputs = InputsOption();
        var runAllowAll = AllowAllOption("Let the agent steps' bash/write/edit run without allow rules (deny rules still apply).");
        var start = new Command("run", "Run a workflow now. Exits 1 if a step fails (after the diagnosis and the alert, when configured).")
        {
            runName, runInputs, runAllowAll,
        };
        start.SetAction((result, cancellationToken) => Run(WorkflowAction.Run, cancellationToken, new MaxwellOptions
        {
            WorkflowName = result.GetValue(runName),
            Inputs = ParseInputs(result.GetValue(runInputs)),
            AllowAll = result.GetValue(runAllowAll),
        }));

        var resumeId = RunIdArgument();
        var from = new Option<string?>("--from") { Description = "Start again at this step (and run every step after it).", HelpName = "step" };
        var resumeInputs = InputsOption();
        var resumeAllowAll = AllowAllOption("Let the agent steps' bash/write/edit run without allow rules (deny rules still apply).");
        var resume = new Command("resume", "Continue a failed or canceled run from the step that didn't finish; steps already done aren't repeated.")
        {
            resumeId, from, resumeInputs, resumeAllowAll,
        };
        resume.SetAction((result, cancellationToken) => Run(WorkflowAction.Resume, cancellationToken, new MaxwellOptions
        {
            RunId = result.GetValue(resumeId),
            FromStep = result.GetValue(from),
            Inputs = ParseInputs(result.GetValue(resumeInputs)),
            AllowAll = result.GetValue(resumeAllowAll),
        }));

        var runs = new Command("runs", "List this project's workflow runs, newest first.");
        runs.SetAction((_, cancellationToken) => Run(WorkflowAction.Runs, cancellationToken));

        var showId = RunIdArgument();
        var show = new Command("show", "Show a run: each step's status and result, and the failure with its diagnosis.") { showId };
        show.SetAction((result, cancellationToken) => Run(WorkflowAction.Show, cancellationToken, new MaxwellOptions { RunId = result.GetValue(showId) }));

        foreach (var command in new[] { list, trust, start, resume, runs, show })
        {
            workflow.Subcommands.Add(command);
        }

        return workflow;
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

    private static Argument<string> WorkflowNameArgument() => new("name") { Description = "The workflow's name (its file name without .yaml)." };

    private static Argument<string> RunIdArgument() => new("run-id") { Description = "The run's id, e.g. wf-20261202-143000-a1b2 (see `workflow runs`)." };

    private static Option<string[]> InputsOption()
    {
        var option = new Option<string[]>("--input", "-i")
        {
            Description = "A workflow input as name=value; repeat for several.",
            HelpName = "name=value",
            AllowMultipleArgumentsPerToken = false,
        };
        option.Validators.Add(result =>
        {
            foreach (var token in result.Tokens)
            {
                if (token.Value.IndexOf('=') <= 0)
                {
                    result.AddError($"--input expects name=value, got '{token.Value}'.");
                }
            }
        });
        return option;
    }

    private static IReadOnlyDictionary<string, string> ParseInputs(string[]? values)
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values ?? [])
        {
            var equals = value.IndexOf('=');
            inputs[value[..equals].Trim()] = value[(equals + 1)..];
        }

        return inputs;
    }
}
