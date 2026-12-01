using System.ComponentModel;
using System.Text;
using Maxwell.Agents.Permissions;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// LibrarySmith's tools: write, edit, validate and test libraries in the home scripts folder
/// (<c>~/.maxwell/scripts</c>, the default) or the project's (<c>.maxwell/scripts</c>).
///
/// Home libraries run from any agent without asking, so nothing an agent writes there should be a
/// surprise: every write and edit is shown to the user and needs a "yes" (no "always"), and so does
/// every test run, since it executes code the model just wrote. A project library the user approved
/// on write is trusted for its first run. With nobody to ask (<c>maxwell-cli work</c>) these refuse,
/// unless the session was started with <c>--allow-all</c>.
/// </summary>
public sealed class LibraryAuthoringTools(
    MaxwellPaths paths,
    LibraryTrustStore trust,
    Func<IPermissionPrompt?> prompt,
    Func<bool> allowAll,
    Func<string, bool>? commandExists = null)
{
    private const string ScopeDescription = "\"home\" (the user's own libraries, ~/.maxwell/scripts - the default) or \"project\" (this project's .maxwell/scripts).";

    [Description(
        "Read a library's full source, to review or edit it. Libraries are single files in a scripts folder.")]
    public string ReadLibrary(
        [Description("The library's file name, e.g. \"show-current-date.sh\".")] string fileName,
        [Description(ScopeDescription)] string scope = "home")
    {
        if (Resolve(fileName, scope, out var path) is { } error)
        {
            return error;
        }

        if (!File.Exists(path))
        {
            return $"Error: {Display(path)} doesn't exist. list_libraries shows the libraries there are.";
        }

        return $"{Display(path)}:\n{File.ReadAllText(path)}";
    }

    [Description(
        "Create or overwrite a library: one script file whose first comment block is its frontmatter and " +
        "instructions. The user sees the whole script and must approve it. It's validated first; fix any " +
        "error it reports and try again.")]
    public async Task<string> WriteLibrary(
        [Description("File name with the script's extension (.sh .py .js .mjs .cs .ps1 ...), lowercase-with-hyphens, e.g. \"convert-currency.py\". No folders.")]
        string fileName,
        [Description("The complete script, starting with the frontmatter comment block.")]
        string content,
        [Description(ScopeDescription)] string scope = "home",
        CancellationToken cancellationToken = default)
    {
        if (Resolve(fileName, scope, out var path) is { } error)
        {
            return error;
        }

        var report = LibraryValidator.Validate(path, content, ScopeOf(scope), commandExists);
        if (!report.Ok)
        {
            return $"Not written: {report}";
        }

        var approval = await ApproveAsync(
            new PermissionRequest("write", path, new Dictionary<string, object?> { ["content"] = content }, [], OutsideProject: false, OfferAlways: false),
            "write", cancellationToken);
        if (approval is not null)
        {
            return approval;
        }

        Save(path, content, scope);
        return $"Wrote {Display(path)}.\n{report}";
    }

    [Description(
        "Change part of a library: replaces oldText (which must appear exactly once) with newText. The user " +
        "sees the change and must approve it. The result is validated first.")]
    public async Task<string> EditLibrary(
        [Description("The library's file name.")] string fileName,
        [Description("The exact text to replace; it must appear exactly once in the file.")] string oldText,
        [Description("The new text.")] string newText,
        [Description(ScopeDescription)] string scope = "home",
        CancellationToken cancellationToken = default)
    {
        if (Resolve(fileName, scope, out var path) is { } error)
        {
            return error;
        }

        if (!File.Exists(path))
        {
            return $"Error: {Display(path)} doesn't exist; use write_library to create it.";
        }

        var original = File.ReadAllText(path);
        var at = original.IndexOf(oldText, StringComparison.Ordinal);
        if (oldText.Length == 0 || at < 0)
        {
            return "Error: oldText wasn't found in the file. read_library shows its current text; copy the part to change exactly.";
        }

        if (original.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0)
        {
            return "Error: oldText appears more than once; include more of the surrounding text so it's unique.";
        }

        var content = original[..at] + newText + original[(at + oldText.Length)..];
        var report = LibraryValidator.Validate(path, content, ScopeOf(scope), commandExists);
        if (!report.Ok)
        {
            return $"Not changed - the result wouldn't load: {report}";
        }

        var approval = await ApproveAsync(
            new PermissionRequest("edit", path, new Dictionary<string, object?> { ["oldText"] = oldText, ["newText"] = newText }, [], OutsideProject: false, OfferAlways: false),
            "change", cancellationToken);
        if (approval is not null)
        {
            return approval;
        }

        Save(path, content, scope);
        return $"Changed {Display(path)}.\n{report}";
    }

    [Description(
        "Check a library the way Maxwell loads it: frontmatter, description, instructions, and whether its " +
        "interpreter is installed. Run it after writing or editing; don't call a library ready until it's OK.")]
    public string ValidateLibrary(
        [Description("The library's file name.")] string fileName,
        [Description(ScopeDescription)] string scope = "home")
    {
        if (Resolve(fileName, scope, out var path) is { } error)
        {
            return error;
        }

        return File.Exists(path)
            ? LibraryValidator.Validate(path, File.ReadAllText(path), ScopeOf(scope), commandExists).ToString()
            : $"Error: {Display(path)} doesn't exist.";
    }

    [Description(
        "Run a library to test it, as an agent would run it, and get its exit code, stdout and stderr. The " +
        "user is asked first (it runs code). Runs in the project's working directory.")]
    public async Task<string> TestLibrary(
        [Description("The library's file name.")] string fileName,
        [Description("Command-line arguments, one string per argument.")] string[]? arguments = null,
        [Description("Optional text for the script's standard input.")] string? input = null,
        [Description(ScopeDescription)] string scope = "home",
        [Description("Seconds to let it run (default: the library's own timeout, or 120).")] int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (Resolve(fileName, scope, out var path) is { } error)
        {
            return error;
        }

        if (!File.Exists(path))
        {
            return $"Error: {Display(path)} doesn't exist.";
        }

        var report = LibraryValidator.Validate(path, File.ReadAllText(path), ScopeOf(scope), commandExists);
        if (!report.Ok)
        {
            return $"Not run - it doesn't load as a library: {report}";
        }

        IReadOnlyList<string> args = arguments ?? [];
        var (program, commandArguments) = LibraryRunner.BuildCommand(report.Library!, args);
        var commandLine = string.Join(' ', new[] { program }.Concat(commandArguments).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var approval = await ApproveAsync(new PermissionRequest("bash", commandLine, new Dictionary<string, object?>(), [], OutsideProject: false), "run", cancellationToken);
        if (approval is not null)
        {
            return approval;
        }

        return await LibraryRunner.RunAsync(report.Library!, args, paths.WorkingRoot, input, timeoutSeconds, cancellationToken);
    }

    /// <summary>Null when the user approved (or --allow-all); otherwise the message for the model.</summary>
    private async Task<string?> ApproveAsync(PermissionRequest request, string verb, CancellationToken cancellationToken)
    {
        if (allowAll())
        {
            return null;
        }

        if (prompt() is not { } ask)
        {
            return $"Not done: there's no user here to approve it (each library {verb} needs their OK). " +
                   "Tell them; they can do this from the chat with LibrarySmith.";
        }

        var answer = await ask.AskAsync(request, cancellationToken);
        return answer == PermissionAnswer.No
            ? $"Not done: the user said no to this {verb}. Ask them what to change rather than retrying the same thing."
            : null;
    }

    private void Save(string path, string content, string scope)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            // Runnable directly too (./script.sh), not only through the library runner.
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }

        // The user has just seen and approved this exact version: no second prompt on its first run.
        if (ScopeOf(scope) == LibraryScope.Project)
        {
            trust.Trust(path, LibraryTrustStore.HashFile(path));
        }
    }

    /// <summary>The library's full path in the scope's folder; an error message for bad names or scopes.</summary>
    private string? Resolve(string fileName, string scope, out string path)
    {
        path = string.Empty;
        if (scope is not ("home" or "project"))
        {
            return $"Error: scope must be \"home\" or \"project\", not \"{scope}\".";
        }

        fileName = fileName.Trim();
        if (fileName.Length == 0 || fileName != Path.GetFileName(fileName) || fileName is "." or ".." || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return $"Error: '{fileName}' must be a plain file name (libraries are single files, no folders).";
        }

        if (!LibraryParser.IsLibraryFile(fileName))
        {
            return $"Error: '{Path.GetExtension(fileName)}' isn't a library type; use one of {string.Join(" ", LibraryParser.CommentMarkers.Keys)}.";
        }

        path = Path.Combine(ScopeOf(scope) == LibraryScope.Home ? paths.HomeScriptsDir : paths.WorkingScriptsDir, fileName);
        return null;
    }

    private static LibraryScope ScopeOf(string scope) => scope == "project" ? LibraryScope.Project : LibraryScope.Home;

    private string Display(string path) =>
        path.StartsWith(paths.WorkingRoot, StringComparison.Ordinal) ? Path.GetRelativePath(paths.WorkingRoot, path) : path;
}
