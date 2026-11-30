using Maxwell.Agents;
using Maxwell.Agents.Libraries;

using Maxwell.App.Rendering;

namespace Maxwell.App.Commands;

/// <summary><c>maxwell-cli libraries</c> and <c>maxwell-cli libraries trust &lt;name&gt;</c>.</summary>
internal static class LibrariesConsole
{
    public static int Run(MaxwellSessionService service, string? trustName)
    {
        var catalog = service.LoadLibraries();
        return trustName is null ? List(service, catalog) : Trust(service, catalog, trustName);
    }

    private static int List(MaxwellSessionService service, LibraryCatalog catalog)
    {
        if (catalog.Libraries.Count == 0 && catalog.Problems.Count == 0)
        {
            Console.WriteLine("No libraries. Put scripts with frontmatter in ~/.maxwell/scripts/ or ./.maxwell/scripts/ (see the README).");
            return 0;
        }

        var trust = service.LibraryTrust;
        foreach (var library in catalog.Libraries)
        {
            var (label, color) = library.Scope == LibraryScope.Home
                ? ("home", ConsoleColor.DarkGray)
                : trust.GetStatus(library.FullPath, LibraryTrustStore.HashFile(library.FullPath)) switch
                {
                    LibraryTrustStore.Status.Trusted => ("project, approved", ConsoleColor.Green),
                    LibraryTrustStore.Status.Changed => ("project, changed since approved", ConsoleColor.Yellow),
                    _ => ("project, not approved yet", ConsoleColor.Yellow),
                };

            Console.Write($"{library.Name}  ");
            StreamRenderer.WriteLine($"({label})", color);
            StreamRenderer.WriteLine($"    {library.Description.ReplaceLineEndings(" ")}", ConsoleColor.DarkGray);
        }

        foreach (var problem in catalog.Problems)
        {
            StreamRenderer.WriteLine($"✗ {problem.FullPath}: {problem.Reason}", ConsoleColor.Yellow);
        }

        return catalog.Problems.Count == 0 ? 0 : 1;
    }

    private static int Trust(MaxwellSessionService service, LibraryCatalog catalog, string name)
    {
        var library = catalog.Find(name, out var problem);
        if (library is null)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }

        if (library.Scope == LibraryScope.Home)
        {
            Console.WriteLine($"{library.Name} is in your home folder: home libraries always run without asking.");
            return 0;
        }

        service.LibraryTrust.Trust(library.FullPath, LibraryTrustStore.HashFile(library.FullPath));
        StreamRenderer.WriteLine($"✓ {library.Name} approved (this version - you'll be asked again if it changes).", ConsoleColor.Green);
        return 0;
    }
}
