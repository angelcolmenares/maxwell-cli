using System.Text;

namespace Maxwell.Agents.Permissions;

/// <summary>One simple command inside a shell command line.</summary>
/// <param name="Text">The command as written, trimmed (e.g. <c>git status --short</c>).</param>
/// <param name="WritesFile">True when it redirects output into a file (<c>&gt; out.txt</c>, <c>&gt;&gt; log</c>) - not for <c>2&gt;&amp;1</c> or <c>&gt;/dev/null</c>.</param>
/// <param name="ReadsHeredoc">True when it takes a heredoc (<c>python3 - &lt;&lt;'EOF'</c>): its input isn't in <see cref="Text"/>.</param>
/// <param name="Depth">0 for the line's own commands; 1+ inside <c>$(...)</c> or backticks, which run in a subshell
/// (a <c>cd</c> there doesn't move the rest of the line).</param>
public sealed record ShellSegment(string Text, bool WritesFile, bool ReadsHeredoc = false, int Depth = 0);

/// <summary>
/// Just enough shell parsing to judge a command line by its parts: <c>git status &amp;&amp; rm -rf x</c>
/// is two commands, and both must be allowed. Splits on <c>&amp;&amp; || ; | &amp;</c> and newlines
/// outside quotes, and treats the insides of <c>$(...)</c> and backticks as commands of their own.
/// A heredoc's body (<c>python - &lt;&lt;'EOF'</c> ... <c>EOF</c>) is the command's input, not commands -
/// except for <c>$(...)</c>/backticks in it when the delimiter is unquoted, which the shell runs.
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
        SplitInto(commandLine, segments, 0);
        return segments;
    }

    private static void SplitInto(string text, List<ShellSegment> segments, int depth)
    {
        var current = new StringBuilder();
        var writesFile = false;
        var readsHeredoc = false;
        var quote = '\0';

        // Heredocs started on the current line; their bodies begin after its newline, in order.
        var heredocs = new List<(string Delimiter, bool StripTabs, bool Literal)>();

        void Flush()
        {
            var segment = current.ToString().Trim();
            if (segment.Length > 0)
            {
                segments.Add(new ShellSegment(segment, writesFile, readsHeredoc, depth));
            }

            current.Clear();
            writesFile = false;
            readsHeredoc = false;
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
                SplitInto(text[(i + 2)..end], segments, depth + 1);
                current.Append("$()");
                i = end;
                continue;
            }

            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                end = end < 0 ? text.Length : end;
                SplitInto(text[(i + 1)..end], segments, depth + 1);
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

                case '<' when i + 1 < text.Length && text[i + 1] == '<' && (i + 2 >= text.Length || text[i + 2] != '<'):
                    i = ReadHeredocStart(text, i, current, heredocs);
                    readsHeredoc = true;
                    break;

                case '\n':
                    Flush();
                    if (heredocs.Count > 0)
                    {
                        i = SkipHeredocBodies(text, i + 1, heredocs, segments, depth) - 1;
                        heredocs.Clear();
                    }

                    break;

                case ';':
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

    /// <summary>
    /// Reads <c>&lt;&lt;DELIM</c>, <c>&lt;&lt;-DELIM</c>, <c>&lt;&lt; 'DELIM'</c> or <c>&lt;&lt;"DELIM"</c> starting at
    /// <paramref name="index"/>, keeps it in the command's text, and remembers the delimiter. Returns the
    /// index of its last character.
    /// </summary>
    private static int ReadHeredocStart(string text, int index, StringBuilder current, List<(string, bool, bool)> heredocs)
    {
        var i = index + 2;
        var stripTabs = i < text.Length && text[i] == '-';
        if (stripTabs)
        {
            i++;
        }

        while (i < text.Length && text[i] is ' ' or '\t') i++;

        // The delimiter word; any quoting in it ('EOF', "EOF", \EOF, E"O"F) makes the body literal.
        var delimiter = new StringBuilder();
        var literal = false;
        var quote = '\0';
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else delimiter.Append(c);
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                literal = true;
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                literal = true;
                delimiter.Append(text[++i]);
            }
            else if (char.IsWhiteSpace(c) || c is ';' or '|' or '&' or '<' or '>' or ')')
            {
                break;
            }
            else
            {
                delimiter.Append(c);
            }
        }

        current.Append(text, index, i - index);
        if (delimiter.Length > 0)
        {
            heredocs.Add((delimiter.ToString(), stripTabs, literal));
        }

        return i - 1;
    }

    /// <summary>
    /// Skips the bodies of <paramref name="heredocs"/>, which start at <paramref name="start"/> (the line after
    /// the command). Returns where the shell continues reading commands. An unterminated body runs to the end.
    /// </summary>
    private static int SkipHeredocBodies(string text, int start, List<(string Delimiter, bool StripTabs, bool Literal)> heredocs, List<ShellSegment> segments, int depth)
    {
        var position = start;
        foreach (var (delimiter, stripTabs, literal) in heredocs)
        {
            var body = new StringBuilder();
            while (position < text.Length)
            {
                var newline = text.IndexOf('\n', position);
                var lineEnd = newline < 0 ? text.Length : newline;
                var line = text[position..lineEnd];
                position = newline < 0 ? text.Length : newline + 1;

                var candidate = (stripTabs ? line.TrimStart('\t') : line).TrimEnd('\r');
                if (candidate == delimiter)
                {
                    break;
                }

                body.Append(line).Append('\n');
            }

            // Unquoted delimiter: the shell still runs $(...) and `...` inside the body.
            if (!literal)
            {
                foreach (var substitution in Substitutions(body.ToString()))
                {
                    SplitInto(substitution, segments, depth + 1);
                }
            }
        }

        return position;
    }

    /// <summary>The commands inside <c>$(...)</c> and backticks in <paramref name="text"/> (not <c>$((...))</c> arithmetic).</summary>
    private static IEnumerable<string> Substitutions(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
            }
            else if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '(' && (i + 2 >= text.Length || text[i + 2] != '('))
            {
                var end = FindClosingParen(text, i + 2);
                yield return text[(i + 2)..end];
                i = end;
            }
            else if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                end = end < 0 ? text.Length : end;
                yield return text[(i + 1)..end];
                i = end;
            }
        }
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
    /// <summary>
    /// The folder each segment runs in: <paramref name="start"/> (the bash tool's workingDirectory), moved
    /// by every <c>cd</c>/<c>pushd</c> of the line itself, in order (<c>cd C:/x &amp;&amp; npm test</c>: npm test
    /// runs in C:/x). A <c>cd</c> inside <c>$(...)</c> or backticks moves nothing - it's a subshell. Null
    /// from where the folder can't be known from the text (<c>cd "$DIR"</c>, <c>cd -</c>, <c>popd</c>,
    /// a plain <c>cd</c>... ) - rules that need a folder don't match there.
    /// </summary>
    public static IReadOnlyList<string?> Directories(IReadOnlyList<ShellSegment> segments, string? start, bool windows)
    {
        var directories = new List<string?>(segments.Count);
        var current = start;
        foreach (var segment in segments)
        {
            directories.Add(current);
            if (segment.Depth > 0)
            {
                continue;
            }

            var words = Words(segment.Text);
            if (words.Count == 0 || words[0] is not ("cd" or "pushd" or "popd"))
            {
                continue;
            }

            var targets = words.Skip(1).Where(w => w is not ("-P" or "-L" or "-e" or "--")).ToList();
            current = words[0] != "popd" && targets is [var target] && target != "-" &&
                      target.IndexOfAny(['$', '`', '*', '?', '[', '{']) < 0
                ? PermissionPaths.Normalize(target, current, windows) // null for a relative target from an unknown folder
                : null;
        }

        return directories;
    }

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

    // Programs that run whatever code they're given: "always" for "python3*" would allow any script.
    private static readonly HashSet<string> Interpreters = new(StringComparer.Ordinal)
    {
        "python", "python3", "python2", "py", "pypy3", "node", "deno", "bun", "tsx", "ts-node", "ruby", "perl",
        "php", "lua", "Rscript", "julia", "osascript",
    };

    // Interpreter options followed by the code to run (python3 -c "...", node -e "...").
    private static readonly HashSet<string> InlineCodeOptions = new(StringComparer.Ordinal)
    {
        "-c", "-e", "--eval", "-p", "--print", "-r", "-E",
    };

    /// <summary>
    /// The rule "[a] always" saves for a command: its first word, plus the subcommand when there is
    /// one (<c>dotnet publish -c Release</c> → <c>dotnet publish*</c>, <c>npm run build</c> → <c>npm run build*</c>).
    /// For destructive or catch-all commands (rm, sudo, curl, bash, ...) only the exact command; for an
    /// interpreter, the script or module it runs (<c>python3 tools/report.py*</c>, <c>python3 -m pytest*</c>).
    /// Null when no rule would be safe: code passed inline or on stdin (<c>python3 -c ...</c>,
    /// <c>python3 - &lt;&lt;'EOF'</c>) - a rule can't see the code, so it would approve any code - and
    /// any command that reads a heredoc.
    /// </summary>
    public static string? SuggestPattern(ShellSegment segment)
    {
        var words = Words(segment.Text);
        if (words.Count == 0 || segment.ReadsHeredoc)
        {
            return null;
        }

        var program = Path.GetFileNameWithoutExtension(words[0]);
        if (Interpreters.Contains(program))
        {
            return InterpreterPattern(words);
        }

        if (segment.WritesFile || RiskyCommands.Contains(Path.GetFileName(words[0])))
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

    /// <summary>"python3 -u tools/report.py --x" → "python3 -u tools/report.py*"; "python3 -m pytest -q" → "python3 -m pytest*"; inline code or stdin → null.</summary>
    private static string? InterpreterPattern(List<string> words)
    {
        for (var i = 1; i < words.Count; i++)
        {
            var word = words[i];
            if (word == "-" || InlineCodeOptions.Contains(word))
            {
                return null; // the code is on stdin or right here: nothing stable to allow
            }

            if (word == "-m" && i + 1 < words.Count)
            {
                return string.Join(' ', words.Take(i + 2)) + "*";
            }

            if (!word.StartsWith('-'))
            {
                return string.Join(' ', words.Take(i + 1)) + "*"; // the script file
            }
        }

        return null; // just "python3": a REPL, or code piped in
    }
}
