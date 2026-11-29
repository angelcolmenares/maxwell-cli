using System.Text;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// Reads a library's frontmatter and instructions from the comment block at the top of its script.
///
/// Layout (with the comment marker of the script's language, <c>#</c> or <c>//</c>):
/// <list type="number">
///   <item>optionally a shebang (<c>#!</c>), C# file-based-app directives (<c>#:package ...</c>) and blank lines;</item>
///   <item>a comment line that is exactly <c>---</c>, then <c>key: value</c> lines, then another <c>---</c>
///   (a value of <c>&gt;</c> or <c>|</c> folds/keeps the indented lines that follow, as in YAML);</item>
///   <item>the comment lines right after it are the instructions, up to the first non-comment line.</item>
/// </list>
/// </summary>
public static class LibraryParser
{
    /// <summary>Script types that can be libraries, with their comment marker.</summary>
    public static IReadOnlyDictionary<string, string> CommentMarkers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".sh"] = "#",
        [".bash"] = "#",
        [".py"] = "#",
        [".ps1"] = "#",
        [".js"] = "//",
        [".mjs"] = "//",
        [".cjs"] = "//",
        [".cs"] = "//",
    };

    public static bool IsLibraryFile(string path) => CommentMarkers.ContainsKey(Path.GetExtension(path));

    /// <summary>Parses <paramref name="content"/> (the script's text); returns the library or the reason it isn't one.</summary>
    public static (LibraryDefinition? Library, string? Problem) Parse(string fullPath, string content, LibraryScope scope)
    {
        if (!CommentMarkers.TryGetValue(Path.GetExtension(fullPath), out var marker))
        {
            return (null, "not a supported script type");
        }

        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var i = 0;

        // Shebang, C# directives and blank lines may come before the frontmatter.
        while (i < lines.Length && (lines[i].StartsWith("#!", StringComparison.Ordinal) ||
                                    lines[i].StartsWith("#:", StringComparison.Ordinal) ||
                                    lines[i].Trim().Length == 0))
        {
            i++;
        }

        if (i >= lines.Length || CommentText(lines[i], marker)?.Trim() != "---")
        {
            return (null, $"no frontmatter: the first comment line must be '{marker} ---'");
        }

        i++;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;
        var block = '\0'; // '>' folded, '|' literal, '\0' plain value
        var closed = false;

        for (; i < lines.Length; i++)
        {
            var text = CommentText(lines[i], marker);
            if (text is null)
            {
                break; // the frontmatter ran into code without a closing ---
            }

            if (text.Trim() == "---")
            {
                closed = true;
                i++;
                break;
            }

            var isContinuation = currentKey is not null && text.Length > 0 && char.IsWhiteSpace(text[0]);
            if (isContinuation)
            {
                var piece = text.Trim();
                var existing = fields[currentKey!];
                fields[currentKey!] = existing.Length == 0 ? piece : existing + (block == '|' ? "\n" : " ") + piece;
                continue;
            }

            var colon = text.IndexOf(':');
            if (colon <= 0)
            {
                continue; // not "key: value" - ignore rather than reject the whole library
            }

            currentKey = text[..colon].Trim();
            var value = text[(colon + 1)..].Trim();
            block = value is ">" or "|" or ">-" or "|-" ? value[0] : '\0';
            fields[currentKey] = block != '\0' ? string.Empty : Unquote(value);
        }

        if (!closed)
        {
            return (null, $"frontmatter is not closed: add a '{marker} ---' line after it");
        }

        // Instructions: the comment lines that follow, up to the first line that isn't a comment.
        var instructions = new StringBuilder();
        for (; i < lines.Length; i++)
        {
            var text = CommentText(lines[i], marker);
            if (text is null)
            {
                break;
            }

            instructions.AppendLine(text.TrimEnd());
        }

        if (!fields.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description))
        {
            return (null, "frontmatter has no 'description:' - the agent needs it to know when to use the library");
        }

        int? timeout = fields.TryGetValue("timeout", out var rawTimeout) && int.TryParse(rawTimeout, out var seconds) && seconds > 0
            ? seconds
            : null;

        var metadata = fields
            .Where(pair => !pair.Key.Equals("description", StringComparison.OrdinalIgnoreCase) &&
                           !pair.Key.Equals("interpreter", StringComparison.OrdinalIgnoreCase) &&
                           !pair.Key.Equals("timeout", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        return (new LibraryDefinition
        {
            Name = Path.GetFileName(fullPath),
            FullPath = fullPath,
            Scope = scope,
            Description = description.Trim(),
            Instructions = instructions.ToString().Trim('\n', '\r', ' '),
            Interpreter = fields.TryGetValue("interpreter", out var interpreter) && interpreter.Trim().Length > 0 ? interpreter.Trim() : null,
            TimeoutSeconds = timeout,
            Metadata = metadata,
        }, null);
    }

    /// <summary>The text of a comment line without its marker and one following space; null if it isn't a comment.</summary>
    private static string? CommentText(string line, string marker)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith(marker, StringComparison.Ordinal) || trimmed.StartsWith("#!", StringComparison.Ordinal))
        {
            return null;
        }

        var text = trimmed[marker.Length..];
        return text.StartsWith(' ') ? text[1..] : text;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1]
            : value;
}
