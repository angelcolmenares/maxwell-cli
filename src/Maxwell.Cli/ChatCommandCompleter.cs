using Maxwell.Agents.Attachments;

namespace Maxwell.Cli;

/// <summary>
/// Tab completion for chat commands: the command after "/" (<c>/sw</c> → <c>/switch </c>), and its
/// arguments - agent names for /agent, /new and /fork; session ids then agent names for /switch;
/// <c>all</c> for /sessions; <c>on</c>/<c>off</c> for /permissions. Anything else is left to the
/// @file completer. Pure, so it can be tested.
/// </summary>
internal static class ChatCommandCompleter
{
    public static readonly IReadOnlyList<string> Commands =
    [
        "agent", "compact", "context", "convert", "exit", "fork", "help", "markdown", "new", "paste", "permissions", "quit", "resize", "sessions", "switch", "verbose",
    ];

    // /resize's options; its paths complete like @ paths (the attachment completer takes over).
    private static readonly string[] ResizeOptions =
        ["--max-side", "--max-pixels", "--width", "--height", "--out", "--format", "--quality", "--recursive", "--overwrite", "--help"];

    public static PathCompletion? Complete(string line, int cursor, Func<IEnumerable<string>> agents, Func<IEnumerable<string>> sessionIds)
    {
        if (!line.StartsWith('/') || cursor > line.Length)
        {
            return null;
        }

        var before = line[..cursor];
        var words = before.Split(' ');
        var typed = words[^1];
        var start = cursor - typed.Length;

        IEnumerable<string> options;
        var sigil = string.Empty;
        if (words.Length == 1)
        {
            typed = typed[1..]; // after the "/"
            sigil = "/";
            options = Commands;
        }
        else
        {
            var argumentIndex = words.Skip(1).Count(w => w.Length > 0) - (typed.Length > 0 ? 1 : 0);
            options = (words[0].ToLowerInvariant(), argumentIndex) switch
            {
                ("/agent", 0) => ["default", .. agents()],
                ("/agent", 1) when string.Equals(words[1], "default", StringComparison.OrdinalIgnoreCase) => agents(),
                ("/new" or "/fork", 0) => agents(),
                ("/switch", 0) => sessionIds(),
                ("/switch", 1) => agents(),
                ("/sessions", 0) => ["all", "start"],
                ("/sessions", 1) when string.Equals(words[1], "start", StringComparison.OrdinalIgnoreCase) => ["new", "last", "ask"],
                ("/permissions", 0) => ["on", "off", "add-dir", "remove-dir"],
                ("/resize", _) when typed.StartsWith('-') => ResizeOptions,
                ("/convert", _) when typed.StartsWith('-') => ["--out", "--recursive", "--overwrite", "--help"],
                _ => [],
            };
        }

        var candidates = options
            .Where(o => o.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(o => o, StringComparer.OrdinalIgnoreCase)
            .Select(o => new PathCandidate(o, IsDirectory: false))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        return new PathCompletion
        {
            ReplaceStart = start,
            ReplaceLength = cursor - start,
            Candidates = candidates,
            DirectoryPart = string.Empty,
            Quoted = false,
            Separator = '/',
            CommonPrefix = CommonPrefix(candidates.Select(c => c.Name).ToList(), typed),
            TypedPrefix = typed,
            Sigil = sigil,
            Quotable = false,
        };
    }

    private static string CommonPrefix(IReadOnlyList<string> names, string typed)
    {
        var prefix = names[0];
        foreach (var name in names.Skip(1))
        {
            var length = 0;
            while (length < prefix.Length && length < name.Length && char.ToLowerInvariant(prefix[length]) == char.ToLowerInvariant(name[length]))
            {
                length++;
            }

            prefix = prefix[..length];
        }

        return prefix.Length >= typed.Length ? prefix : typed;
    }
}
