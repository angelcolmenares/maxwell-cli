namespace Maxwell.Agents.Libraries;

/// <summary>Where a library lives, which decides whether running it needs the user's OK.</summary>
public enum LibraryScope
{
    /// <summary>{HomeDirectory}/.maxwell/scripts/ - the user's own scripts; trusted.</summary>
    Home,

    /// <summary>
    /// {WorkingDirectory}/.maxwell/scripts/ - came with the project (possibly a repo someone else
    /// wrote), so the first run of each version needs the user's confirmation.
    /// </summary>
    Project,
}

/// <summary>
/// A library: a single script file (<c>show-current-date.js</c>, <c>deploy.sh</c>, <c>report.py</c>,
/// <c>call-my-api.cs</c>, ...) that an agent can discover, read instructions for, and run - like a
/// skill, but one runnable file. Its frontmatter and instructions are a comment block at the top
/// of the script itself, so the file still runs as-is:
///
/// <code>
/// #!/usr/bin/env bash
/// # ---
/// # description: Show the current date and time in one or more time zones.
/// # timeout: 30
/// # ---
/// # Pass IANA time zone names as arguments (e.g. America/Bogota Europe/Madrid).
/// # With no arguments, prints the local time.
/// </code>
/// </summary>
public sealed record LibraryDefinition
{
    /// <summary>The file name, extension included - what the agent passes to run_library.</summary>
    public required string Name { get; init; }

    public required string FullPath { get; init; }
    public required LibraryScope Scope { get; init; }

    /// <summary>One or two sentences: what it does and when to use it. Shown in the agent's catalog.</summary>
    public required string Description { get; init; }

    /// <summary>The comment lines after the frontmatter: how to call it, arguments, output, caveats.</summary>
    public string Instructions { get; init; } = string.Empty;

    /// <summary>
    /// Command line that runs the script, from the frontmatter's <c>interpreter:</c> (e.g. <c>uv run</c>,
    /// <c>python3.12</c>); null = the default for its extension (see <see cref="LibraryRunner"/>).
    /// </summary>
    public string? Interpreter { get; init; }

    /// <summary>From the frontmatter's <c>timeout:</c> (seconds); null = the runner's default.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Any other frontmatter keys, kept for display.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>A script in a scripts folder that couldn't be read as a library, and why.</summary>
public sealed record LibraryProblem(string FullPath, string Reason);
