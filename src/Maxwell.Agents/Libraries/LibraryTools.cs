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
/// The agent-facing library tools: <c>get_library</c> (instructions) and <c>run_library</c>. The
/// catalog itself is in the agent's instructions (see <see cref="LibraryCatalog.BuildInstructionsSection"/>),
/// so there is no separate "list libraries" tool - same reasoning as for skills.
///
/// Trust: home libraries are the user's own and run directly. A project library runs only once
/// the user has approved that exact version (<see cref="LibraryTrustStore"/>); with no way to ask
/// (no approver - e.g. unattended <c>maxwell-cli work</c>), it is refused with instructions.
/// </summary>
public sealed class LibraryTools(
    LibraryCatalog catalog,
    string workingDirectory,
    LibraryTrustStore trust,
    Func<ILibraryApprover?> approver)
{
    [Description(
        "Read a library's instructions: what it does, its arguments and its output. Do this before running a " +
        "library for the first time in a conversation.")]
    public string GetLibrary(
        [Description("The library's name as listed under Libraries, e.g. \"show-current-date.js\".")]
        string name)
    {
        var library = catalog.Find(name, out var problem);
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
        var library = catalog.Find(name, out var problem);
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

        return await LibraryRunner.RunAsync(library, args, workingDirectory, input, timeoutSeconds, cancellationToken);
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
