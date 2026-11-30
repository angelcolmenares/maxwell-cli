using System.Text;

namespace Maxwell.Agents.Permissions;

/// <summary>One simple command inside a shell command line.</summary>
/// <param name="Text">The command as written, trimmed (e.g. <c>git status --short</c>).</param>
/// <param name="WritesFile">True when it redirects output into a file (<c>&gt; out.txt</c>, <c>&gt;&gt; log</c>) - not for <c>2&gt;&amp;1</c> or <c>&gt;/dev/null</c>.</param>
public sealed record ShellSegment(string Text, bool WritesFile);

/// <summary>
/// Just enough shell parsing to judge a command line by its parts: <c>git status &amp;&amp; rm -rf x</c>
/// is two commands, and both must be allowed. Splits on <c>&amp;&amp; || ; | &amp;</c> and newlines
/// outside quotes, and treats the insides of <c>$(...)</c> and backticks as commands of their own.
///
/// This is a guard against mistakes and injected instructions, not a sandbox: shell is too rich to
/// judge completely (an allowed <c>dotnet test</c> still runs the project's code). When in doubt
/// it errs towards "ask".
/// </summary>
public static class ShellCommand
{
    public static IReadOnlyList<ShellSegment> Split(string commandLine)
    {
        var segments = new List<ShellSegment>();
        SplitInto(commandLine, segments);
        return segments;
    }

    private static void SplitInto(string text, List<ShellSegment> segments)
    {
        var current = new StringBuilder();
        var writesFile = false;
        var quote = '\0';

        void Flush()
        {
            var segment = current.ToString().Trim();
            if (segment.Length > 0)
            {
                segments.Add(new ShellSegment(segment, writesFile));
            }

            current.Clear();
            writesFile = false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (quote == '\'')
            {
                current.Append(c);
                if (c == '\'') quote = '\0';
                continue;
            }

            if (c == '\\' && i + 1 < text.Length)
            {
                current.Append(c).Append(text[++i]);
                continue;
            }

            // Command substitution runs a command too (also inside double quotes): judge it separately.
            if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
            {
                var end = FindClosingParen(text, i + 2);
                SplitInto(text[(i + 2)..end], segments);
                current.Append("$()");
                i = end;
                continue;
            }

            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                end = end < 0 ? text.Length : end;
                SplitInto(text[(i + 1)..end], segments);
                current.Append("``");
                i = end;
                continue;
            }

            if (quote == '"')
            {
                current.Append(c);
                if (c == '"') quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    current.Append(c);
                    break;

                case '>':
                    i = ReadRedirect(text, i, current, ref writesFile);
                    break;

                case '\n' or ';':
                    Flush();
                    break;

                case '&' or '|':
                    Flush();
                    if (i + 1 < text.Length && text[i + 1] == c)
                    {
                        i++; // && or ||
                    }

                    break;

                default:
                    current.Append(c);
                    break;
            }
        }

        Flush();
    }

    /// <summary>Consumes a redirection starting at the '&gt;' at <paramref name="index"/>; returns the index of its last character.</summary>
    private static int ReadRedirect(string text, int index, StringBuilder current, ref bool writesFile)
    {
        var start = index;
        var i = index + 1;
        if (i < text.Length && text[i] is '>' or '|')
        {
            i++; // >> or >|
        }

        // >&2, 2>&1: duplicating a stream, no file involved.
        if (i < text.Length && text[i] == '&')
        {
            i++;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            current.Append(text, start, i - start);
            return i - 1;
        }

        while (i < text.Length && text[i] == ' ') i++;
        var targetStart = i;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not (';' or '|' or '&' or '>')) i++;
        var target = text[targetStart..i].Trim('"', '\'');

        if (!target.Equals("/dev/null", StringComparison.Ordinal) && !target.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            writesFile = true;
        }

        current.Append(text, start, i - start);
        return i - 1;
    }

    private static int FindClosingParen(string text, int start)
    {
        var depth = 1;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }

        return text.Length;
    }

    // ---- Read-only commands ----------------------------------------------------------------

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        "ls", "pwd", "cat", "head", "tail", "wc", "grep", "egrep", "fgrep", "rg", "echo", "printf",
        "which", "whereis", "type", "file", "stat", "du", "df", "tree", "whoami", "date", "uname",
        "basename", "dirname", "realpath", "readlink", "cut", "tr", "diff", "cmp", "true", "false",
        "test", "[", "cd", "hostname", "id", "nproc", "column", "jq",
    };

    private static readonly HashSet<string> ReadOnlyGitCommands = new(StringComparer.Ordinal)
    {
        "status", "diff", "log", "show", "blame", "rev-parse", "ls-files", "describe", "shortlog", "grep", "whatchanged",
    };

    private static readonly HashSet<string> VersionFlags = new(StringComparer.Ordinal)
    {
        "--version", "-v", "-V", "--info", "--list-sdks", "--list-runtimes", "version",
    };

    /// <summary>
    /// Commands that only look - listing, reading, searching, git status/log/diff - and so run
    /// without asking. Anything that writes a file through a redirection never counts.
    /// </summary>
    public static bool IsReadOnly(ShellSegment segment)
    {
        if (segment.WritesFile)
        {
            return false;
        }

        var words = Words(segment.Text);

        // Skip leading VAR=value assignments.
        var start = 0;
        while (start < words.Count && words[start].Contains('=') && !words[start].StartsWith('-') && !words[start].StartsWith('='))
        {
            start++;
        }

        if (start >= words.Count)
        {
            return true; // only assignments
        }

        var command = Path.GetFileName(words[start]);
        var args = words.Skip(start + 1).ToList();

        if (ReadOnlyCommands.Contains(command))
        {
            return true;
        }

        switch (command)
        {
            case "find":
                return !args.Any(a => a is "-delete" or "-exec" or "-execdir" or "-ok" or "-okdir" || a.StartsWith("-fprint", StringComparison.Ordinal) || a == "-fls");

            case "sort":
                return !args.Any(a => a.StartsWith("-o", StringComparison.Ordinal) || a.StartsWith("--output", StringComparison.Ordinal));

            case "git" when args.Count > 0:
                var sub = args[0];
                var rest = args.Skip(1).ToList();
                return ReadOnlyGitCommands.Contains(sub)
                       || sub == "branch" && rest.All(a => a is "-a" or "-r" or "-v" or "-vv" or "--all" or "--list" or "--show-current" or "--remotes")
                       || sub == "remote" && rest.All(a => a is "-v" or "--verbose")
                       || sub == "tag" && rest.All(a => a is "-l" or "--list")
                       || sub == "stash" && rest.Count >= 1 && rest[0] is "list" or "show"
                       || sub == "config" && rest.Count >= 1 && rest[0] is "--get" or "--list" or "-l" or "--get-all";

            case "git":
                return false;

            default:
                // "dotnet --version", "node -v", "python --version", "dotnet --list-sdks".
                return args.Count == 1 && VersionFlags.Contains(args[0]);
        }
    }

    /// <summary>Splits a simple command into words, honouring quotes (enough for judging, not for running).</summary>
    public static List<string> Words(string command)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        foreach (var c in command)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    private static readonly HashSet<string> RiskyCommands = new(StringComparer.Ordinal)
    {
        "rm", "rmdir", "mv", "dd", "mkfs", "chmod", "chown", "sudo", "su", "curl", "wget", "kill", "killall",
        "shutdown", "reboot", "format", "del", "eval", "sh", "bash", "zsh", "pwsh", "powershell", "ssh", "scp",
    };

    /// <summary>
    /// The rule "[a] always" saves for a command: its first word, plus the subcommand when there is
    /// one (<c>dotnet publish -c Release</c> → <c>dotnet publish*</c>, <c>npm run build</c> → <c>npm run build*</c>).
    /// For destructive or catch-all commands (rm, sudo, curl, bash, ...) only the exact command.
    /// </summary>
    public static string SuggestPattern(ShellSegment segment)
    {
        var words = Words(segment.Text);
        if (words.Count == 0 || segment.WritesFile || RiskyCommands.Contains(Path.GetFileName(words[0])))
        {
            return segment.Text;
        }

        var prefix = new List<string> { words[0] };
        foreach (var word in words.Skip(1).Take(2))
        {
            if (word.Length == 0 || !word.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or ':') || word.StartsWith('-'))
            {
                break;
            }

            prefix.Add(word);
            if (prefix[0] is not ("npm" or "pnpm" or "yarn" or "dotnet" or "uv"))
            {
                break; // most tools: one subcommand; package managers: "npm run build"
            }
        }

        return string.Join(' ', prefix) + "*";
    }
}
