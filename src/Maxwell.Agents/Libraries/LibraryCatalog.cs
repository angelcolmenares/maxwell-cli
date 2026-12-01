using System.Text;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// The libraries available in a session: every supported script in
/// <c>{HomeDirectory}/.maxwell/scripts/</c> and <c>{WorkingDirectory}/.maxwell/scripts/</c> (top level only)
/// that has valid frontmatter. When both folders have a file with the same name, the project's wins -
/// the same "working directory overrides home" rule as skills and instructions.
/// </summary>
public sealed class LibraryCatalog
{
    /// <summary>Catalog entries listed in the agent's instructions; beyond this, get_library still finds them.</summary>
    public const int MaxListedInPrompt = 100;

    public IReadOnlyList<LibraryDefinition> Libraries { get; }
    public IReadOnlyList<LibraryProblem> Problems { get; }

    public LibraryCatalog(IReadOnlyList<LibraryDefinition> libraries, IReadOnlyList<LibraryProblem> problems)
    {
        Libraries = libraries;
        Problems = problems;
    }

    public static LibraryCatalog Load(string homeScriptsDir, string projectScriptsDir)
    {
        var byName = new Dictionary<string, LibraryDefinition>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<LibraryProblem>();

        // Home first, then project: a project script replaces a home one with the same name.
        foreach (var (dir, scope) in new[] { (homeScriptsDir, LibraryScope.Home), (projectScriptsDir, LibraryScope.Project) })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir).Where(LibraryParser.IsLibraryFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                problems.Add(new LibraryProblem(dir, $"can't list the folder: {ex.Message}"));
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var (library, problem) = LibraryParser.Parse(file, File.ReadAllText(file), scope);
                    if (library is not null)
                    {
                        byName[library.Name] = library;
                    }
                    else
                    {
                        problems.Add(new LibraryProblem(file, problem!));
                    }
                }
                catch (Exception ex)
                {
                    problems.Add(new LibraryProblem(file, $"can't read it: {ex.Message}"));
                }
            }
        }

        return new LibraryCatalog(
            byName.Values.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            problems);
    }

    public static LibraryCatalog Load(MaxwellPaths paths) => Load(paths.HomeScriptsDir, paths.WorkingScriptsDir);

    /// <summary>
    /// Finds a library by name: exact file name first ("report.py"), then the name without its
    /// extension ("report") when that is unambiguous - models often drop the extension.
    /// </summary>
    public LibraryDefinition? Find(string name, out string? problem)
    {
        problem = null;
        name = name.Trim();

        var exact = Libraries.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var byStem = Libraries.Where(l => Path.GetFileNameWithoutExtension(l.Name).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStem.Count == 1)
        {
            return byStem[0];
        }

        problem = byStem.Count > 1
            ? $"'{name}' is ambiguous: {string.Join(", ", byStem.Select(l => l.Name))}. Use the full file name."
            : $"No library named '{name}'. Available: {(Libraries.Count == 0 ? "(none)" : string.Join(", ", Libraries.Select(l => l.Name)))}.";
        return null;
    }

    /// <summary>The section appended to an agent's instructions: what libraries exist and how to use them.</summary>
    public string? BuildInstructionsSection()
    {
        if (Libraries.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.AppendLine("## Libraries");
        builder.AppendLine();
        builder.AppendLine("Ready-made scripts you can run. When one fits the task, prefer it over writing your own commands:");
        builder.AppendLine("call get_library with its name to read how to use it (arguments, output) before running it the");
        builder.AppendLine("first time in a conversation, then run it with run_library.");
        builder.AppendLine();

        foreach (var library in Libraries.Take(MaxListedInPrompt))
        {
            builder.AppendLine($"- {library.Name}: {library.Description.ReplaceLineEndings(" ")}");
        }

        if (Libraries.Count > MaxListedInPrompt)
        {
            builder.AppendLine($"- ... and {Libraries.Count - MaxListedInPrompt} more; list_libraries searches them all.");
        }

        builder.AppendLine();
        builder.AppendLine("list_libraries shows them all again (with any added since this conversation started).");

        return builder.ToString().TrimEnd();
    }
}
