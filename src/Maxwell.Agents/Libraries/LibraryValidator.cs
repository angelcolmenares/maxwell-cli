using System.Text;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// Checks a library the way Maxwell will load it (<see cref="LibraryParser"/>), plus what makes one
/// usable by an agent: a description that says when to use it, instructions with its arguments, and
/// an interpreter that's installed. Used by LibrarySmith's validate_library, write_library and edit_library.
/// </summary>
public static class LibraryValidator
{
    /// <summary>The result: <see cref="Library"/> is null when it won't load (see <see cref="Errors"/>).</summary>
    public sealed record Report(LibraryDefinition? Library, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, string? CommandLine)
    {
        public bool Ok => Library is not null && Errors.Count == 0;

        public override string ToString()
        {
            var text = new StringBuilder();
            if (!Ok)
            {
                text.AppendLine("FAILED - it won't load as a library:");
                foreach (var error in Errors)
                {
                    text.AppendLine($"- {error}");
                }
            }
            else
            {
                text.AppendLine($"OK - {Library!.Name} loads as a library.");
                text.AppendLine($"- description: {Library.Description.ReplaceLineEndings(" ")}");
                text.AppendLine($"- instructions: {(Library.Instructions.Length == 0 ? "(none)" : $"{Library.Instructions.Split('\n').Length} lines")}");
                if (CommandLine is not null)
                {
                    text.AppendLine($"- runs as: {CommandLine}");
                }
            }

            if (Warnings.Count > 0)
            {
                text.AppendLine("Warnings (it loads, but worth fixing):");
                foreach (var warning in Warnings)
                {
                    text.AppendLine($"- {warning}");
                }
            }

            return text.ToString().TrimEnd();
        }
    }

    public static Report Validate(string fullPath, string content, LibraryScope scope, Func<string, bool>? commandExists = null)
    {
        commandExists ??= CommandExists;
        var errors = new List<string>();
        var warnings = new List<string>();

        if (!LibraryParser.IsLibraryFile(fullPath))
        {
            errors.Add($"'{Path.GetExtension(fullPath)}' isn't a library type; use one of {string.Join(" ", LibraryParser.CommentMarkers.Keys)}");
            return new Report(null, errors, warnings, null);
        }

        var (library, problem) = LibraryParser.Parse(fullPath, content, scope);
        if (library is null)
        {
            errors.Add(problem!);
            return new Report(null, errors, warnings, null);
        }

        var stem = Path.GetFileNameWithoutExtension(fullPath);
        if (stem.Any(c => char.IsWhiteSpace(c) || char.IsUpper(c)))
        {
            warnings.Add($"name '{stem}': prefer lowercase words joined by hyphens (e.g. 'show-current-date'), easier for agents to type");
        }

        if (library.Description.Length < 25)
        {
            warnings.Add("the description is very short: say what it does AND when to use it - it's all an agent sees before choosing it");
        }
        else if (library.Description.Length > 400)
        {
            warnings.Add("the description is long: keep it to one or two sentences; put details in the instructions");
        }

        if (library.Instructions.Length == 0)
        {
            warnings.Add("no instructions: after the frontmatter, say how to call it (arguments, input), what it prints, and its limits");
        }

        string? commandLine = null;
        try
        {
            var (program, arguments) = LibraryRunner.BuildCommand(library, ["<arguments>"]);
            commandLine = string.Join(' ', new[] { program }.Concat(arguments).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
            if (!commandExists(program))
            {
                warnings.Add($"'{program}' wasn't found on this machine, so it can't run here (install it, or set 'interpreter:')");
            }
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
        }

        return new Report(errors.Count == 0 ? library : null, errors, warnings, commandLine);
    }

    /// <summary>Whether <paramref name="program"/> is a path that exists or a command on PATH (with PATHEXT on Windows).</summary>
    public static bool CommandExists(string program)
    {
        if (Path.IsPathRooted(program))
        {
            return File.Exists(program);
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries).Prepend(string.Empty)
            : [string.Empty];

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                try
                {
                    if (File.Exists(Path.Combine(directory.Trim('"'), program + extension)))
                    {
                        return true;
                    }
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry.
                }
            }
        }

        return false;
    }
}
