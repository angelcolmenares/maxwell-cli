using System.ComponentModel;
using System.Text;

namespace Maxwell.Agents.Libraries;

/// <summary>What the user is asked before a project library's first run.</summary>
/// <param name="Library">The library about to run.</param>
/// <param name="Arguments">The arguments the agent passed.</param>
/// <param name="CommandLine">What will actually be executed, for display.</param>
/// <param name="Changed">True when an earlier version was trusted and the file has changed since.</param>
public sealed record LibraryApprovalRequest(
    LibraryDefinition Library,
    IReadOnlyList<string> Arguments,
    string CommandLine,
    bool Changed);

/// <summary>
/// Asks the user whether an untrusted project library may run (the CLI prompts on the console).
/// Return true to trust this version of the script and run it; false to refuse.
/// </summary>
public interface ILibraryApprover
{
    Task<bool> ApproveAsync(LibraryApprovalRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The agent-facing library tools: <c>list_libraries</c>, <c>get_library</c> (instructions) and
/// <c>run_library</c>. The catalog is also in the agent's instructions (see
/// <see cref="LibraryCatalog.BuildInstructionsSection"/>), up to <see cref="LibraryCatalog.MaxListedInPrompt"/>
/// entries; <c>list_libraries</c> searches all of them, and sees scripts added since the session started
/// (it reads the folders again, and so do the others when a name isn't found).
///
/// Trust: home libraries are the user's own and run directly. A project library runs only once
/// the user has approved that exact version (<see cref="LibraryTrustStore"/>); with no way to ask
/// (no approver - e.g. unattended <c>maxwell-cli work</c>), it is refused with instructions.
/// </summary>
public sealed class LibraryTools(
    LibraryCatalog catalog,
    string workingDirectory,
    LibraryTrustStore trust,
    Func<ILibraryApprover?> approver,
    Func<LibraryCatalog>? reload = null,
    Action<StreamEvent>? publish = null)
{
    private LibraryCatalog _catalog = catalog;

    [Description(
        "List the libraries (ready-made scripts) you can run, with what each does - all of them, including " +
        "any added since this conversation started. Optionally filter by words in the name or description.")]
    public string ListLibraries(
        [Description("Optional words to look for in the name or description, e.g. \"date\" or \"deploy api\". Omit to list all.")]
        string? query = null)
    {
        Reload();
        var words = (query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _catalog.Libraries
            .Where(l => words.All(w => l.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                                       l.Description.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var builder = new StringBuilder();
        if (matches.Count == 0)
        {
            builder.AppendLine(_catalog.Libraries.Count == 0
                ? "There are no libraries yet."
                : $"No library matches \"{query}\" ({_catalog.Libraries.Count} in all; call list_libraries without a query to see them).");
        }
        else
        {
            builder.AppendLine(words.Length == 0 ? $"{matches.Count} libraries:" : $"{matches.Count} of {_catalog.Libraries.Count} libraries match:");
            foreach (var library in matches)
            {
                var scope = library.Scope == LibraryScope.Home ? "home" : "project";
                builder.AppendLine($"- {library.Name} ({scope}): {library.Description.ReplaceLineEndings(" ")}");
            }
        }

        // Scripts that are in a scripts folder but couldn't be read as libraries: say why, so they can be fixed.
        if (words.Length == 0 && _catalog.Problems.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Not loaded:");
            foreach (var problem in _catalog.Problems)
            {
                builder.AppendLine($"- {Path.GetFileName(problem.FullPath)}: {problem.Reason}");
            }
        }

        return builder.ToString().TrimEnd();
    }

    private void Reload()
    {
        if (reload is not null)
        {
            _catalog = reload();
        }
    }

    /// <summary>Finds a library, reading the folders again if it isn't in the catalog yet (added since).</summary>
    private LibraryDefinition? Find(string name, out string? problem)
    {
        var library = _catalog.Find(name, out problem);
        if (library is null && reload is not null)
        {
            Reload();
            library = _catalog.Find(name, out problem);
        }

        return library;
    }

    [Description(
        "Read a library's instructions: what it does, its arguments and its output. Do this before running a " +
        "library for the first time in a conversation.")]
    public string GetLibrary(
        [Description("The library's name as listed under Libraries, e.g. \"show-current-date.js\".")]
        string name)
    {
        var library = Find(name, out var problem);
        if (library is null)
        {
            return problem!;
        }

        var builder = new StringBuilder();
        builder.AppendLine($"# {library.Name}");
        builder.AppendLine();
        builder.AppendLine(library.Description);
        foreach (var (key, value) in library.Metadata)
        {
            builder.AppendLine($"{key}: {value}");
        }

        builder.AppendLine();
        builder.AppendLine(library.Instructions.Length > 0 ? library.Instructions : "(no further instructions)");
        builder.AppendLine();
        builder.AppendLine($"Run it with run_library(\"{library.Name}\", [arguments...]).");
        return builder.ToString().TrimEnd();
    }

    [Description(
        "Run a library script and get its exit code, stdout and stderr. Runs in the project's working " +
        "directory. Read its instructions with get_library first.")]
    public async Task<string> RunLibrary(
        [Description("The library's name as listed under Libraries.")]
        string name,
        [Description("Command-line arguments, one string per argument (no shell quoting needed).")]
        string[]? arguments = null,
        [Description("Optional text to send to the script's standard input.")]
        string? input = null,
        [Description("Maximum seconds to let it run. Defaults to the library's own timeout, or 120; capped at 600.")]
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var library = Find(name, out var problem);
        if (library is null)
        {
            return problem!;
        }

        if (!File.Exists(library.FullPath))
        {
            return $"Error: {library.Name} no longer exists at {library.FullPath}.";
        }

        IReadOnlyList<string> args = arguments ?? [];

        if (library.Scope == LibraryScope.Project)
        {
            var refusal = await EnsureTrustedAsync(library, args, cancellationToken);
            if (refusal is not null)
            {
                return refusal;
            }
        }

        // The library's ::progress:: lines, live under the running call - what vision.sh is looking at.
        Action<string, ToolProgressKind>? progress = publish is null ? null : (message, kind) => publish(new ToolProgress("run_library", message, kind));
        return await LibraryRunner.RunAsync(library, args, workingDirectory, input, timeoutSeconds, cancellationToken, progress);
    }

    /// <summary>Null when the library may run; otherwise the message for the model.</summary>
    private async Task<string?> EnsureTrustedAsync(LibraryDefinition library, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var hash = LibraryTrustStore.HashFile(library.FullPath);
        var status = trust.GetStatus(library.FullPath, hash);
        if (status == LibraryTrustStore.Status.Trusted)
        {
            return null;
        }

        var ask = approver();
        if (ask is null)
        {
            return $"Not run: {library.Name} is a project library that hasn't been approved" +
                   (status == LibraryTrustStore.Status.Changed ? " since it last changed" : string.Empty) +
                   ", and there is no user here to approve it. The user can approve it with " +
                   $"`maxwell-cli libraries trust {library.Name}`, or by running it once from the chat. " +
                   "Tell them that, and do the task another way if you can.";
        }

        var (fileName, commandArguments) = LibraryRunner.BuildCommand(library, arguments);
        var commandLine = string.Join(' ', new[] { fileName }.Concat(commandArguments).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var approved = await ask.ApproveAsync(
            new LibraryApprovalRequest(library, arguments, commandLine, status == LibraryTrustStore.Status.Changed),
            cancellationToken);

        if (!approved)
        {
            return $"Not run: the user declined to run {library.Name}. Don't retry it; ask them or do the task another way.";
        }

        trust.Trust(library.FullPath, hash);
        return null;
    }
}
